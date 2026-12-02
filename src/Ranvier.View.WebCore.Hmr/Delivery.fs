/// Getting new code into the running process: an in-process compile into a collectible load context,
/// an FSI session, the declaration splitter for shadow modules, and the Ranvier.FSharp.Checker gate.
module Ranvier.View.WebCore.Hmr.Delivery

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Reflection
open System.Runtime.InteropServices
open System.Runtime.Loader
open System.Text
open System.Xml.Linq
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Interactive.Shell
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open Ranvier.View

// ---------------------------------------------------------------------------------------------------------------
// Project

type Project =
    {
        Fsproj: string
        Dir: string
        /// Compile order, full paths.
        Sources: string list
        /// The file holding [<EntryPoint>], never reloaded; empty for a library.
        Entry: string
        /// Managed, non-framework assemblies the app is built from (its own assembly first).
        References: string list
        /// The running runtime's implementation assemblies.
        Framework: string list
        Name: string
    }

let private excluded (name: string) =
    [
        "FSharp.Compiler"
        "Rfs."
        "Ionide"
        "Microsoft.Build"
        "NuGet"
        "FSharp.DependencyManager"
        "Microsoft.CodeAnalysis"
        "Fantomas"
    ]
    |> List.exists name.StartsWith

let private isManaged (path: string) =
    try
        AssemblyName.GetAssemblyName path |> ignore
        true
    with _ ->
        false

/// The name of the assembly a project file builds: the last literal `AssemblyName` of an unconditional property
/// group, or the file's name.
let private assemblyNameOf (fsproj: string) (doc: XDocument) : string =
    let unconditional (e: XElement) =
        isNull (e.Attribute (XName.Get "Condition"))

    doc.Root.Elements ()
    |> Seq.filter (fun group ->
        group.Name.LocalName = "PropertyGroup"
        && unconditional group)
    |> Seq.collect (fun group -> group.Elements ())
    |> Seq.filter (fun e ->
        e.Name.LocalName = "AssemblyName"
        && unconditional e
        && not (e.Value.Contains "$("))
    |> Seq.tryLast
    |> Option.map (fun e -> e.Value.Trim ())
    |> Option.defaultValue (Path.GetFileNameWithoutExtension fsproj)

/// The `Include` of each Compile item of a project file, in order.
let private compileIncludes (doc: XDocument) : string list =
    doc.Descendants ()
    |> Seq.filter (fun e ->
        e.Name.LocalName = "Compile"
        && not (isNull (e.Attribute (XName.Get "Include"))))
    |> Seq.map (fun e -> e.Attribute(XName.Get "Include").Value)
    |> Seq.toList

/// Whether a Compile item's `Include` is more than a path: a property, an item list, a wildcard or several paths.
let private isExpression (item: string) =
    item.Contains "$("
    || item.Contains "@("
    || item.IndexOfAny [| '*'; '?'; ';' |] >= 0

/// The full path of a Compile item of a project file in the folder `dir`.
let private sourcePath (dir: string) (item: string) =
    // MSBuild reads either separator on every system.
    Path.GetFullPath (Path.Combine (dir, item.Replace ('\\', '/')))

/// <summary>
/// The Compile items of the project file <c>fsproj</c>, in order: the full path of each <c>Include</c> that is a path,
/// and any other <c>Include</c> as written. None for a file that cannot be read or is not XML, as a project file is
/// while an editor saves it.
/// </summary>
let compileItems (fsproj: string) : string list option =
    try
        let dir = Path.GetDirectoryName fsproj

        compileIncludes (XDocument.Parse (Files.readText fsproj))
        |> List.map (fun item -> if isExpression item then item else sourcePath dir item)
        |> Some
    with
    | :? IOException
    | :? UnauthorizedAccessException
    | :? Xml.XmlException -> None

/// The path, checksum algorithm and checksum of each source document of the portable PDB of the assembly at `assembly`,
/// embedded in it or beside it, with `/` between folders; None without such a PDB, or for a PDB of another build.
let private compiledDocuments (assembly: string) : (string * Guid * byte[]) list option =
    let read (reader: System.Reflection.Metadata.MetadataReader) =
        [
            for handle in reader.Documents do
                let document = reader.GetDocument handle

                yield (reader.GetString document.Name).Replace('\\', '/'), reader.GetGuid document.HashAlgorithm, reader.GetBlobBytes document.Hash
        ]

    try
        use pe = new System.Reflection.PortableExecutable.PEReader (File.OpenRead assembly)

        let entries = pe.ReadDebugDirectory ()

        let ofType (kind: System.Reflection.PortableExecutable.DebugDirectoryEntryType) =
            entries
            |> Seq.tryFind (fun entry -> entry.Type = kind)

        match ofType System.Reflection.PortableExecutable.DebugDirectoryEntryType.EmbeddedPortablePdb with
        | Some entry ->
            use provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData entry
            Some (read (provider.GetMetadataReader ()))
        | None ->
            let pdb = Path.ChangeExtension (assembly, ".pdb")

            match ofType System.Reflection.PortableExecutable.DebugDirectoryEntryType.CodeView with
            | Some entry when File.Exists pdb ->
                let codeView = pe.ReadCodeViewDebugDirectoryData entry

                use provider =
                    System.Reflection.Metadata.MetadataReaderProvider.FromPortablePdbStream (File.OpenRead pdb)

                let reader = provider.GetMetadataReader ()
                // A portable PDB's id starts with the GUID that the assembly's CodeView entry holds.
                let id = Seq.toArray reader.DebugMetadataHeader.Id

                if
                    id.Length >= 16
                    && Guid (Array.sub id 0 16) = codeView.Guid
                then
                    Some (read reader)
                else
                    None
            | _ -> None
    with _ ->
        None

let private sha256Algorithm = Guid "8829d00f-11b8-4213-878b-770e8597ac16"
let private sha1Algorithm = Guid "ff1816ec-aa5e-4d10-87f7-6f4963833460"

/// <summary>
/// Whether a source of the project in the folder <c>dir</c> changed after the build of the assembly at
/// <c>assembly</c>: its checksum differs from the one the build's portable PDB holds for it, or, without such a PDB, it
/// was written after the assembly. The compiler takes the checksums when it writes the PDB, so a source saved while it
/// compiled matches. False for a source the PDB does not list, and for a file that cannot be read.
/// </summary>
let internal differsFromBuild (assembly: string) (dir: string) : string -> bool =
    let documents =
        lazy
            (if String.IsNullOrEmpty assembly then
                 Some []
             else
                 compiledDocuments assembly)

    let builtAt =
        lazy
            (try
                File.GetLastWriteTimeUtc assembly
             with _ ->
                 DateTime.MaxValue)

    fun (source: string) ->
        try
            match documents.Value with
            | Some listed ->
                // The build may have compiled the project in another folder: a source is matched by its path in the project.
                let inProject =
                    "/"
                    + (Path.GetRelativePath (dir, source)).Replace('\\', '/').Replace("../", "")

                match
                    listed
                    |> List.tryFind (fun (name, _, _) -> name.EndsWith (inProject, StringComparison.OrdinalIgnoreCase))
                with
                | Some (_, algorithm, hash) when algorithm = sha256Algorithm ->
                    Security.Cryptography.SHA256.HashData (File.ReadAllBytes source)
                    <> hash
                | Some (_, algorithm, hash) when algorithm = sha1Algorithm ->
                    Security.Cryptography.SHA1.HashData (File.ReadAllBytes source)
                    <> hash
                | _ -> false
            | None -> File.GetLastWriteTimeUtc source > builtAt.Value
        with _ ->
            false

/// The sources of the project file `fsproj`, in compile order. Raises InvalidOperationException, with the items, when
/// a Compile item is not a file on disk.
let private sourcesOf (fsproj: string) (doc: XDocument) : string list =
    let dir = Path.GetDirectoryName fsproj
    let items = compileIncludes doc

    match
        items
        |> List.filter (fun item ->
            isExpression item
            || not (File.Exists (sourcePath dir item)))
    with
    | [] -> items |> List.map (sourcePath dir)
    | unread ->
        let listed = String.Join (", ", unread)

        raise (
            InvalidOperationException (
                $"{Path.GetFileName fsproj} lists Compile items that are not files on disk: {listed}. "
                + "The host reads each Include as a path: it evaluates no $(...) property, wildcard or condition."
            )
        )

/// The project of `fsproj`, reloaded from `sources` against `own`, the assembly it builds.
let private load (fsproj: string) (sources: string list) (own: Assembly) : Project =
    let dir = Path.GetDirectoryName fsproj

    let entry =
        if isNull own.EntryPoint then
            ""
        else
            sources
            |> List.tryFindBack (fun f -> (Files.readText f).Contains "EntryPoint")
            |> Option.defaultValue (List.last sources)

    let runtimeDir = RuntimeEnvironment.GetRuntimeDirectory ()
    let seen = HashSet<string>()
    let refs = ResizeArray<string> [ own.Location ]

    let rec visit (a: Assembly) =
        for r in a.GetReferencedAssemblies () do
            if seen.Add r.Name && not (excluded r.Name) then
                match
                    (try
                        Assembly.Load r
                     with _ ->
                         null)
                with
                | null -> ()
                | ra when String.IsNullOrEmpty ra.Location -> ()
                | ra when ra.Location.StartsWith (runtimeDir, StringComparison.OrdinalIgnoreCase) -> ()
                | ra ->
                    refs.Add ra.Location

                    if not (r.Name.StartsWith "Ranvier.View.WebCore.Hmr") then
                        visit ra

    visit own

    let framework =
        Directory.GetFiles (runtimeDir, "*.dll")
        |> Array.filter (fun f ->
            let n = Path.GetFileName f

            (n.StartsWith "System."
             || n.StartsWith "Microsoft."
             || n = "netstandard.dll"
             || n = "mscorlib.dll")
            && not (n.Contains "Native")
            && isManaged f)
        |> Array.toList

    {
        Fsproj = fsproj
        Dir = dir
        Sources = sources
        Entry = entry
        References = List.ofSeq refs |> List.distinct
        Framework = framework
        Name = own.GetName().Name
    }

/// <summary>
/// The project of the project file <c>fsproj</c>: its sources, and the assembly it builds with that assembly's
/// references. The host loads the assembly by name, from beside its entry assembly.
/// </summary>
/// <remarks>A library's <c>Entry</c> is empty, so each of its sources reloads.</remarks>
/// <exception cref="T:System.InvalidOperationException">
/// The project file is not XML, one of its Compile items is not a file on disk, or the host cannot load the assembly
/// the project builds.
/// </exception>
let loadProjectFile (fsproj: string) : Project =
    let fsproj = Path.GetFullPath fsproj

    let doc =
        try
            XDocument.Load fsproj
        with :? Xml.XmlException as e ->
            raise (InvalidOperationException ($"{Path.GetFileName fsproj} is not a project file the host can read: {e.Message}", e))

    let sources = sourcesOf fsproj doc
    let name = assemblyNameOf fsproj doc

    let own =
        try
            Assembly.Load (AssemblyName name)
        with e ->
            raise (
                InvalidOperationException (
                    $"The host does not load assembly {name}, which {Path.GetFileName fsproj} builds: "
                    + "the host's own project must reference that project.",
                    e
                )
            )

    load fsproj sources own

/// <summary>The project of the nearest project file above <c>callerFile</c>, which builds the entry assembly.</summary>
let loadProject (callerFile: string) : Project =
    let rec findProject (dir: DirectoryInfo) =
        if isNull dir then
            failwith "No .fsproj found above the entry file"
        else
            match dir.GetFiles "*.fsproj" with
            | [||] -> findProject dir.Parent
            | files -> files[0].FullName

    let fsproj = findProject (FileInfo(callerFile).Directory)
    load fsproj (sourcesOf fsproj (XDocument.Load fsproj)) (Assembly.GetEntryAssembly ())

let private errorsOf (diagnostics: FSharpDiagnostic array) =
    diagnostics
    |> Array.filter (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
    |> Array.map (fun d -> $"{Path.GetFileName d.FileName}({d.StartLine},{d.StartColumn}): {d.Message}")
    |> Array.toList

// ---------------------------------------------------------------------------------------------------------------
// P1: in-process compile of the whole project into a collectible AssemblyLoadContext

type private ReloadContext(name: string) =
    inherit AssemblyLoadContext(name, isCollectible = true)
    // Everything except the reloaded assembly itself resolves from the default context, so Ranvier types are shared.
    override _.Load(_: AssemblyName) = null

type Compiled =
    {
        Components: (string * TemplateComponent) list
        CompileMs: float
        LoadMs: float
    }

type AlcDelivery(project: Project) =
    let checker = FSharpChecker.Create ()
    let outDir = Path.Combine (project.Dir, "obj", "hmr", "alc")
    let mutable generation = 0
    let mutable current: AssemblyLoadContext = null

    do Directory.CreateDirectory outDir |> ignore

    member _.Compile() : Result<Compiled, string list> =
        generation <- generation + 1
        let out = Path.Combine (outDir, $"{project.Name}.g{generation}.dll")
        let sw = Stopwatch.StartNew ()

        let argv =
            [|
                yield "fsc.exe"
                yield "-o:" + out
                yield "--target:library"
                yield "--noframework"
                yield "--targetprofile:netcore"
                yield "--optimize-"
                yield "--debug:portable"
                yield "--nowin32manifest"
                yield "--nocopyfsharpcore"
                yield "--nowarn:3370"
                yield "--define:DEBUG"
                for r in project.Framework do
                    yield "-r:" + r
                for r in project.References do
                    yield "-r:" + r
                for s in project.Sources do
                    if s <> project.Entry then
                        yield s
            |]

        let diagnostics, failure = checker.Compile argv |> Async.RunSynchronously
        let compileMs = sw.Elapsed.TotalMilliseconds

        match failure, errorsOf diagnostics with
        | None, [] ->
            sw.Restart ()
            let context = new ReloadContext $"hmr-g{generation}"
            use stream = new MemoryStream (File.ReadAllBytes out)
            let assembly = context.LoadFromStream stream
            let components = Reflect.componentsOf (Reflect.safeTypes assembly)

            if not (isNull current) then
                current.Unload ()

            current <- context

            Ok
                {
                    Components = components
                    CompileMs = compileMs
                    LoadMs = sw.Elapsed.TotalMilliseconds
                }
        | Some e, errors -> Error (e.Message :: errors)
        | None, errors -> Error errors

// ---------------------------------------------------------------------------------------------------------------
// P2/P3: an FSI session that references the running app

type Evaluated =
    {
        Components: (string * TemplateComponent) list
        /// The module-level Preview values of the evaluated file: the `preview` of a props file.
        Previews: Ranvier.View.Preview.Preview list
        EvalMs: float
    }

type FsiDelivery(project: Project) =
    let out = StringBuilder ()
    let err = StringBuilder ()
    let mutable emitted: Assembly list = []

    let session =
        lazy
            (let config = FsiEvaluationSession.GetDefaultConfiguration ()

             let argv =
                 [|
                     yield "fsi.exe"
                     yield "--noninteractive"
                     yield "--nologo"
                     yield "--gui-"
                     yield "--multiemit+"
                     yield "--optimize-"
                     yield "--define:DEBUG"
                     yield "--nowarn:3370"
                     for r in project.References do
                         yield "-r:" + r
                 |]

             FsiEvaluationSession.Create (config, argv, new StringReader "", new StringWriter (out), new StringWriter (err), collectible = false))

    let gate = obj ()

    /// The first evaluation compiles FSI itself; do it before the first edit.
    member _.Warm() =
        lock gate (fun () ->
            let sw = Stopwatch.StartNew ()

            session.Value.EvalInteractionNonThrowing "let __hmrWarm = 1 + 1"
            |> ignore

            sw.Elapsed.TotalMilliseconds)

    member this.Load(path: string) : Result<Evaluated, string list> =
        this.LoadAll [ path ]

    /// <summary>
    /// Evaluates the files as one FSI interaction, in order: each file reaches the names of the files before it. The
    /// result holds the components of every file, and an error in any file fails the interaction as a whole.
    /// </summary>
    member _.LoadAll(paths: string list) : Result<Evaluated, string list> =
        lock gate (fun () ->
            let sw = Stopwatch.StartNew ()

            let before =
                HashSet<Assembly>(AppDomain.CurrentDomain.GetAssemblies (), HashIdentity.Reference)

            let quoted =
                paths
                |> List.map (fun p -> $"@\"{p}\"")
                |> String.concat " "

            let result, diagnostics =
                session.Value.EvalInteractionNonThrowing ($"#load {quoted}")

            let ms = sw.Elapsed.TotalMilliseconds

            match result, errorsOf diagnostics with
            | Choice1Of2 _, [] ->
                let fresh =
                    AppDomain.CurrentDomain.GetAssemblies ()
                    |> Array.filter (fun a -> not (before.Contains a))

                // An assembly with no file is the evaluation's own; one with a file is a reference it loaded.
                emitted <-
                    (fresh
                     |> Array.filter (fun a -> a.IsDynamic || String.IsNullOrEmpty a.Location)
                     |> Array.rev
                     |> List.ofArray)
                    @ emitted

                let types =
                    fresh
                    |> Array.collect (Reflect.safeTypes >> Seq.toArray)

                Ok
                    {
                        Components = Reflect.componentsOf types
                        Previews = Reflect.previewsOf types
                        EvalMs = ms
                    }
            | Choice2Of2 e, errors -> Error (e.Message :: errors)
            | _, errors -> Error errors)

    /// <summary>The assemblies of the evaluations that succeeded, newest first.</summary>
    member _.Emitted: Assembly list = emitted

// ---------------------------------------------------------------------------------------------------------------
// P3: declaration-scoped evaluation

type Declaration =
    {
        /// "let", "open", "directive", "module" (a nested module) or "type" (anything else).
        Kind: string
        StartLine: int
        EndLine: int
        Text: string
        /// The bound name of a single-binding let, or the name of a nested module; null otherwise.
        Name: string
        /// `let name = expr` (a value), as opposed to `let name args = ...` (a function).
        IsValue: bool
        IsPublic: bool
        IsMutable: bool
        /// The declarations of a nested module; empty for any other kind.
        Inner: Declaration list
    }

/// How a shadow module carries a nested module of its file.
type Nested =
    /// The module's text is evaluated again.
    | Reevaluate
    /// An abbreviation of the module in `definedIn`, the module that last evaluated it.
    | Abbreviate of definedIn: string
    /// Left out of the shadow module.
    | Omit

/// Whether a nested module holds only lets, opens and nested modules of the same kind. Such a module can be
/// evaluated again as text, against the types already in use.
let rec isLetsOnly (d: Declaration) : bool =
    d.Inner
    |> List.forall (fun inner ->
        match inner.Kind with
        | "let"
        | "open" -> true
        | "module" -> isLetsOnly inner
        | _ -> false)

/// The full names ("Module.Sub.name") of the module-level values among `decls`, nested modules included.
let rec valueNames (moduleName: string) (decls: Declaration list) : string list =
    decls
    |> List.collect (fun d ->
        match d.Kind with
        | "let" when d.IsValue && not (isNull d.Name) -> [ moduleName + "." + d.Name ]
        | "module" -> valueNames (moduleName + "." + d.Name) d.Inner
        | _ -> [])

let rec private headOf (p: SynPat) =
    match p with
    | SynPat.Named (ident = SynIdent (id, _); accessibility = access) -> Some (id.idText, access.IsNone, true)
    | SynPat.Typed (pat = inner)
    | SynPat.Paren (pat = inner)
    | SynPat.Attrib (pat = inner) -> headOf inner
    | SynPat.LongIdent (longDotId = SynLongIdent (id = ids); argPats = SynArgPats.Pats []; accessibility = access) ->
        Some ((List.last ids).idText, access.IsNone, true)
    | SynPat.LongIdent (longDotId = SynLongIdent (id = ids); accessibility = access) -> Some ((List.last ids).idText, access.IsNone, false)
    | _ -> None

let private parser = lazy (FSharpChecker.Create ())

/// The head of a nested module in its source text: its access modifier, if any, and its name. Read from the text
/// because the shape of SynComponentInfo differs between compiler versions.
let private nestedHead =
    RegularExpressions.Regex @"\bmodule\s+(private\s+|internal\s+)?(?:public\s+)?(?:rec\s+)?([A-Za-z_][A-Za-z0-9_']*)\s*="

/// Top-level declarations of a file with a single top-level module, or None for any other shape.
let declarations (path: string) (text: string) : (string * Declaration list) option =
    let options =
        { FSharpParsingOptions.Default with
            SourceFiles = [| path |]
        }

    let parsed =
        parser.Value.ParseFile (path, SourceText.ofString text, options)
        |> Async.RunSynchronously

    let lines = text.Replace("\r\n", "\n").Split '\n'

    match parsed.ParseTree with
    | ParsedInput.ImplFile (ParsedImplFileInput (
        contents = [ SynModuleOrNamespace (longId = lid; kind = SynModuleOrNamespaceKind.NamedModule; decls = decls) ])) when
        not parsed.ParseHadErrors
        ->
        let name =
            lid
            |> List.map (fun i -> i.idText)
            |> String.concat "."

        let rec convert (d: SynModuleDecl) : Declaration =
            let r = d.Range
            let source = String.Join ("\n", lines[r.StartLine - 1 .. r.EndLine - 1])
            let head = nestedHead.Match source

            let kind =
                match d with
                | SynModuleDecl.Let _ -> "let"
                | SynModuleDecl.Open _ -> "open"
                | SynModuleDecl.HashDirective _ -> "directive"
                // A nested module whose name the text does not give counts as a type: its file is evaluated whole.
                | SynModuleDecl.NestedModule _ when head.Success -> "module"
                | _ -> "type"

            let name, isPublic, isValue, isMutable =
                match d with
                | SynModuleDecl.Let (bindings = [ SynBinding (accessibility = access; isMutable = m; headPat = pat) ]) ->
                    match headOf pat with
                    | Some (n, pub, value) -> n, pub && access.IsNone, value, m
                    | None -> null, false, false, m
                | SynModuleDecl.NestedModule _ when head.Success -> head.Groups[2].Value, not head.Groups[1].Success, false, false
                | _ -> null, false, false, false

            let inner =
                match d with
                | SynModuleDecl.NestedModule (decls = inner) when head.Success -> inner |> List.map convert
                | _ -> []

            {
                Kind = kind
                StartLine = r.StartLine
                EndLine = r.EndLine
                Text = source
                Name = name
                IsValue = isValue
                IsPublic = isPublic
                IsMutable = isMutable
                Inner = inner
            }

        Some (name, decls |> List.map convert)
    | _ -> None

/// <summary>
/// The full names of the modules and types a file declares, nested ones included: <c>Ns.Module</c>,
/// <c>Ns.Module.Type</c>. Namespaces are left out. A module compiled with the <c>Module</c> suffix (beside a type of its
/// name in the same scope, or under <c>CompilationRepresentationFlags.ModuleSuffix</c>) is listed under its source name
/// and its compiled name, and so is everything inside it.
/// </summary>
let declaredNames (path: string) (text: string) : string list =
    let options =
        { FSharpParsingOptions.Default with
            SourceFiles = [| path |]
        }

    let parsed =
        parser.Value.ParseFile (path, SourceText.ofString text, options)
        |> Async.RunSynchronously

    let textOf (lid: LongIdent) =
        lid
        |> List.map (fun i -> i.idText)
        |> String.concat "."

    let under (prefix: string) (name: string) =
        if prefix = "" then name else prefix + "." + name

    let named (name: string) (attribute: SynAttribute) =
        let (SynLongIdent (id = ids)) = attribute.TypeName

        match List.tryLast ids with
        | Some i -> i.idText = name || i.idText = name + "Attribute"
        | None -> false

    let carries (name: string) (attributes: SynAttributes) =
        attributes
        |> List.exists (fun list -> list.Attributes |> List.exists (named name))

    let rec mentions (name: string) (e: SynExpr) =
        match e with
        | SynExpr.Ident i -> i.idText = name
        | SynExpr.LongIdent (longDotId = SynLongIdent (id = ids)) -> ids |> List.exists (fun i -> i.idText = name)
        | SynExpr.Paren (expr = inner) -> mentions name inner
        | SynExpr.App (funcExpr = f; argExpr = a) -> mentions name f || mentions name a
        | _ -> false

    let suffixedByAttribute (attributes: SynAttributes) =
        attributes
        |> List.exists (fun list ->
            list.Attributes
            |> List.exists (fun a ->
                named "CompilationRepresentation" a
                && mentions "ModuleSuffix" a.ArgExpr))

    // The types that give a module of their name the suffix: those without type parameters other than units of measure.
    // A type extension does not count.
    let typeNames (decls: SynModuleDecl list) =
        set
            [
                for d in decls do
                    match d with
                    | SynModuleDecl.Types (typeDefns = types) ->
                        for SynTypeDefn (typeInfo = SynComponentInfo (typeParams = typars) as info; typeRepr = repr) in types do
                            let generic =
                                typars
                                |> Option.exists (fun t ->
                                    t.TyparDecls
                                    |> List.exists (fun (SynTyparDecl (attributes = attributes)) -> not (carries "Measure" attributes)))

                            match repr with
                            | SynTypeDefnRepr.ObjectModel (kind = SynTypeDefnKind.Augmentation _) -> ()
                            | _ when generic -> ()
                            | _ -> yield (List.last info.LongIdent).idText
                    | _ -> ()
            ]

    // A module's full names under each spelling of its parent: the source name, then the compiled name when it differs.
    let spellings (parents: string list) (name: string) (suffixed: bool) =
        [
            for parent in parents do
                yield under parent name

                if suffixed then
                    yield under parent (name + "Module")
        ]

    let rec walk (parents: string list) (decls: SynModuleDecl list) =
        let besideTypes = typeNames decls

        [
            for d in decls do
                match d with
                | SynModuleDecl.NestedModule (moduleInfo = SynComponentInfo (attributes = attributes) as info; decls = inner) ->
                    let name = textOf info.LongIdent

                    let names =
                        spellings
                            parents
                            name
                            (suffixedByAttribute attributes
                             || besideTypes.Contains name)

                    yield! names
                    yield! walk names inner
                | SynModuleDecl.Types (typeDefns = types) ->
                    for SynTypeDefn (typeInfo = info) in types do
                        for parent in parents do
                            yield under parent (textOf info.LongIdent)
                | _ -> ()
        ]

    match parsed.ParseTree with
    | ParsedInput.ImplFile (ParsedImplFileInput (contents = contents)) ->
        [
            for SynModuleOrNamespace (longId = lid; kind = kind; decls = decls; attribs = attributes) in contents do
                let name = textOf lid

                if kind = SynModuleOrNamespaceKind.NamedModule then
                    // A top-level module takes the suffix from its attribute alone.
                    let names = spellings [ "" ] name (suffixedByAttribute attributes)
                    yield! names
                    yield! walk names decls
                else
                    yield! walk [ name ] decls
        ]
        |> List.distinct
    | _ -> []

/// A shadow module holding a file's opens, let declarations and nested modules, opening the existing module so
/// the new closures bind to the types already in use. Line directives keep closure names and diagnostics on the
/// original lines.
let shadowModule
    (path: string)
    (moduleName: string)
    (generation: int)
    (decls: Declaration list)
    (aliasOf: Declaration -> string option)
    (nestedOf: Declaration -> Nested)
    (abbreviations: (string * string) list)
    =
    let sb = StringBuilder ()
    let source = path.Replace ('\\', '/')

    sb.Append ($"module {moduleName}__hmr{generation}\n")
    |> ignore

    for d in decls |> List.filter (fun d -> d.Kind = "open") do
        sb.Append($"# {d.StartLine} \"{source}\"\n").Append(d.Text).Append('\n')
        |> ignore

    sb.Append ($"open {moduleName}\n") |> ignore

    // A dependent re-evaluated after a module it uses was reloaded: its names for that module mean the latest
    // generation. Qualified uses go through the abbreviation; an `open` of it is repeated for the latest one.
    for (original, latest) in abbreviations do
        let short = original.Substring (original.LastIndexOf '.' + 1)

        sb.Append ($"module {short} = {latest}\n")
        |> ignore

        if
            decls
            |> List.exists (fun d ->
                d.Kind = "open"
                && (d.Text.Trim () = $"open {original}"
                    || d.Text.Trim () = $"open {short}"))
        then
            sb.Append ($"open {latest}\n") |> ignore

    // Lets and nested modules stay in source order: each may use the ones above it.
    for d in decls do
        match d.Kind with
        | "let" ->
            match aliasOf d with
            | Some definedIn ->
                // An unchanged module-level value keeps its identity (a store, a cache): bind the live one.
                sb.Append($"# {d.StartLine} \"{source}\"\n").Append($"let {d.Name} = {definedIn}.{d.Name}\n")
                |> ignore
            | None ->
                sb.Append($"# {d.StartLine} \"{source}\"\n").Append(d.Text).Append('\n')
                |> ignore
        | "module" ->
            match nestedOf d with
            | Reevaluate ->
                sb.Append($"# {d.StartLine} \"{source}\"\n").Append(d.Text).Append('\n')
                |> ignore
            | Abbreviate definedIn ->
                sb.Append ($"module {d.Name} = {definedIn}.{d.Name}\n")
                |> ignore

                if d.Text.Contains "AutoOpen" then
                    sb.Append ($"open {d.Name}\n") |> ignore
            | Omit -> ()
        | _ -> ()

    sb.ToString ()

// ---------------------------------------------------------------------------------------------------------------
// P3: the Ranvier.FSharp.Checker gate (declaration-incremental type checking)

/// The compiler command line the checker and the stamp context share: options, then sources.
let compilerArgs (project: Project) : string list =
    [
        yield "--noframework"
        yield "--targetprofile:netcore"
        yield "--target:exe"
        yield "--define:DEBUG"
        yield
            "-o:"
            + Path.Combine (project.Dir, "obj", "hmr", "checker", project.Name + ".dll")
        for r in project.Framework do
            yield "-r:" + r
        for r in project.References |> List.skip 1 do
            yield "-r:" + r
    ]

type GateResult =
    {
        Errors: string list
        /// Declarations whose check re-ran, as the checker describes them.
        Rechecked: string list
        /// Whether the file was checked by declaration. A file-level check publishes no declarations, so an empty
        /// Rechecked then says nothing.
        DeclarationMode: bool
        CheckMs: float
    }

/// What a declaration's check marked it as using: TypedUses (public; uses through types) and References (internal
/// in the fickle FCS: the module values it names), read reflectively here.
let private referencesProperty =
    typeof<FSharp.Compiler.Declarations.DeclarationResult>
        .GetProperty(
            "References",
            BindingFlags.Instance
            ||| BindingFlags.Public
            ||| BindingFlags.NonPublic
        )

/// (file, declaration key) of each use. A use in another file has no key on its DeclarationRef; References then
/// gives the value's module path and name, which is its key.
let usesOf (r: FSharp.Compiler.Declarations.DeclarationResult) : (string * string option) seq =
    seq {
        for u in r.TypedUses do
            yield u.File, u.Key |> Option.map Stamps.keyText

        if not (isNull referencesProperty) then
            match referencesProperty.GetValue r with
            | :? Array as items ->
                for item in items do
                    match item with
                    | :? (FSharp.Compiler.Declarations.DeclarationRef * string list * string) as entry ->
                        let (d, path, name) = entry

                        match d.Key with
                        | Some k -> yield d.File, Some (Stamps.keyText k)
                        | None -> yield d.File, Some (String.Join (".", path) + "." + name + ":Value")
                    | _ -> ()
            | _ -> ()
    }

/// <summary>
/// The declarations of a project's sources with their uses, as the checker gave them for one reload. A walk over it
/// costs the uses it follows.
/// </summary>
/// <param name="entries">
/// (file name, stamp key) of each declaration, with (file, stamp key) of each of its uses; a use without a declaration
/// key has None.
/// </param>
[<Sealed>]
type internal DependentsIndex(entries: (struct (string * string) * (string * string option) seq) seq) =
    let declarations = ResizeArray<struct (string * string)>()
    let users = Dictionary<struct (string * string), ResizeArray<int>>()
    let keyless = Dictionary<string, ResizeArray<int>>()

    let add (table: Dictionary<'K, ResizeArray<int>>) (key: 'K) (index: int) =
        match table.TryGetValue key with
        | true, indexes -> indexes.Add index
        | _ -> table[key] <- ResizeArray [ index ]

    do
        for (me, uses) in entries do
            let index = declarations.Count
            declarations.Add me

            for (file, key) in uses do
                let used =
                    match Path.GetFileName file with
                    | null -> ""
                    | used -> used

                match key with
                | Some key -> add users (struct (used, key)) index
                | None -> add keyless used index

    /// (file name, stamp key) of each declaration.
    member _.Declarations = declarations

    /// The indexes of the declarations that use a declaration.
    member _.Users = users

    /// The indexes of the declarations with a use into a file (by name) that has no declaration key.
    member _.Keyless = keyless

    /// <summary>
    /// A walk from the declarations <c>changed</c>, which the caller may add to between two calls of
    /// <c>Extend</c>, as it may to <c>wholeFiles</c>.
    /// </summary>
    /// <param name="changed">(file name, stamp key) of each changed declaration.</param>
    /// <param name="stops">Whether a stamp key is a component's: a use of one does not propagate.</param>
    /// <param name="wholeFiles">The names of the files whose every declaration is among <c>changed</c>.</param>
    member this.Walk(changed: HashSet<struct (string * string)>, stops: string -> bool, wholeFiles: HashSet<string>) : DependentsWalk =
        DependentsWalk (this, changed, stops, wholeFiles)

/// The declarations that use a growing set of changed declarations, to a fixpoint.
and [<Sealed>] internal DependentsWalk
    (index: DependentsIndex, changed: HashSet<struct (string * string)>, stops: string -> bool, wholeFiles: HashSet<string>) =
    let found = HashSet<struct (string * string)>()
    let frontier = HashSet<struct (string * string)>()
    let seenChanged = HashSet<struct (string * string)>()
    let seenWhole = HashSet<string>()
    let queue = Queue<struct (string * string)>()
    let debug = Environment.GetEnvironmentVariable "RANVIER_HMR_DEBUG_DEPS" = "1"

    let propagate (item: struct (string * string)) =
        let struct (_, key) = item

        if not (stops key) && frontier.Add item then
            queue.Enqueue item

    let visit (declaration: int) =
        let me = index.Declarations[declaration]

        if not (changed.Contains me) && found.Add me then
            propagate me

    /// <summary>
    /// Follows what <c>changed</c> and <c>wholeFiles</c> gained since the last call. Returns (file name, stamp key) of
    /// every declaration outside <c>changed</c> that uses one of them, directly or through other declarations: the
    /// same set on each call, which the next call updates.
    /// </summary>
    member _.Extend() : HashSet<struct (string * string)> =
        if debug then
            Console.WriteLine (
                "[deps] changed: "
                + String.Join (
                    ", ",
                    changed
                    |> Seq.map (fun (struct (f, k)) -> f + ":" + k)
                )
            )

        for item in changed do
            if seenChanged.Add item then
                found.Remove item |> ignore
                propagate item

        for file in wholeFiles do
            if seenWhole.Add file then
                match index.Keyless.TryGetValue file with
                | true, declarations ->
                    for declaration in declarations do
                        visit declaration
                | _ -> ()

        while queue.Count > 0 do
            match index.Users.TryGetValue (queue.Dequeue ()) with
            | true, declarations ->
                for declaration in declarations do
                    visit declaration
            | _ -> ()

        found

type CheckerGate(project: Project) =
    let rechecked = ConcurrentQueue<string * string>()
    let mutable graph: Rfs.Checker.ProjectGraph = Unchecked.defaultof<_>
    let mutable host: Rfs.Checker.GraphHost = null

    member _.Start() : float =
        let sw = Stopwatch.StartNew ()

        let spec: Rfs.Projects.ProjectSpec =
            {
                ProjectFile = project.Fsproj
                SourceFiles = project.Sources
                OtherOptions = compilerArgs project
                ReferencedProjects = []
                ReferencedFrameworks = []
                TargetFramework = "net10.0"
                GeneratedFiles = []
                Items = []
            }

        host <- Rfs.Checker.GraphHost.Start "ranvier-hmr"
        graph <- Rfs.Checker.ProjectGraph.Create(host, spec).GetAwaiter().GetResult()

        graph.Checked.Subscribe (fun (key, file) -> rechecked.Enqueue (Rfs.Checker.ProjectGraph.DescribeKey key, file))
        |> ignore

        for f in project.Sources do
            graph.Promote f

        // Promotion builds each file by declaration in the background; until it finishes, the file is checked whole.
        for f in project.Sources do
            graph.WhenPromoted(f, Threading.CancellationToken.None).GetAwaiter().GetResult()
            |> ignore

            graph.Diagnostics(f).GetAwaiter().GetResult()
            |> ignore

        sw.Elapsed.TotalMilliseconds

    /// The declarations of every source with their uses, once the checker has built them again after an edit.
    /// `unread` receives each file checked whole, whose uses are unknown.
    member internal _.Index(unread: HashSet<string>) : DependentsIndex =
        let byFile =
            project.Sources
            |> List.map (fun f ->
                f,
                (try
                    // An edit above a file sends it back to a whole-file check until its declarations are built again.
                    graph.WhenPromoted(f, Threading.CancellationToken.None).Wait(TimeSpan.FromSeconds 10.0)
                    |> ignore

                    graph.Results(f).GetAwaiter().GetResult()
                 with _ ->
                     unread.Add f |> ignore
                     null))

        if Environment.GetEnvironmentVariable "RANVIER_HMR_DEBUG_DEPS" = "1" then
            for (f, results) in byFile do
                if isNull results then
                    Console.WriteLine $"[deps] {Path.GetFileName f}: no results"
                else
                    for KeyValue (k, r) in results do
                        let uses =
                            usesOf r
                            |> Seq.map (fun (file, key) -> Path.GetFileName file + ":" + defaultArg key "?")
                            |> Seq.truncate 8

                        Console.WriteLine (
                            $"[deps] {Path.GetFileName f}:{Stamps.keyText k} uses "
                            + String.Join (", ", uses)
                        )

        DependentsIndex (
            seq {
                for (f, results) in byFile do
                    if not (isNull results) then
                        let name = Path.GetFileName f

                        for KeyValue (k, r) in results do
                            yield struct (name, Stamps.keyText k), usesOf r
            }
        )

    /// Declarations (file name, stamp key) that use any of `changed` through their checked contents, to a
    /// fixpoint. A use of a declaration `stops` says is a component does not propagate: components are found by key
    /// at mount, so what uses one needs no re-evaluation. `unread` receives each file checked whole, whose uses are
    /// unknown.
    member this.Dependents
        (changed: HashSet<struct (string * string)>, stops: string -> bool, unread: HashSet<string>)
        : HashSet<struct (string * string)> =
        this.Dependents (changed, stops, unread, HashSet ())

    /// <summary>
    /// As the three-argument <c>Dependents</c>, where a use with no declaration key into one of <c>wholeFiles</c> (file
    /// names) also counts: each declaration of a file evaluated whole is among <c>changed</c>.
    /// </summary>
    member this.Dependents
        (changed: HashSet<struct (string * string)>, stops: string -> bool, unread: HashSet<string>, wholeFiles: HashSet<string>)
        : HashSet<struct (string * string)> =
        this.Index(unread).Walk(changed, stops, wholeFiles).Extend()

    /// <summary>
    /// The other sources that declare what the declarations of <c>file</c> use, by their checked contents; None for a
    /// file checked whole, whose uses are unknown.
    /// </summary>
    member _.Uses(file: string) : string list option =
        try
            graph.WhenPromoted(file, Threading.CancellationToken.None).Wait(TimeSpan.FromSeconds 10.0)
            |> ignore

            let results = graph.Results(file).GetAwaiter().GetResult()

            let names =
                HashSet<string>(
                    seq {
                        for KeyValue (_, r) in results do
                            for (used, _) in usesOf r do
                                if not (String.IsNullOrEmpty used) then
                                    yield Path.GetFileName used
                    }
                )

            Some (
                project.Sources
                |> List.filter (fun f -> f <> file && names.Contains (Path.GetFileName f))
            )
        with _ ->
            None

    /// Gives the checker a file's text without waiting for its check.
    member _.SetText(file: string, text: string) : unit =
        graph.SetText (file, text) |> ignore

    /// The errors of a file as the checker last received it, once the files it depends on are settled.
    member _.Errors(file: string) : string list =
        let struct (_, diagnostics) =
            graph.SettledDiagnostics(file).GetAwaiter().GetResult()

        errorsOf diagnostics

    member _.Check(file: string, text: string) : GateResult =
        let sw = Stopwatch.StartNew ()
        rechecked.Clear ()
        graph.SetText (file, text) |> ignore

        let struct (_, diagnostics) =
            graph.SettledDiagnostics(file).GetAwaiter().GetResult()

        let mode = graph.Mode(file).GetAwaiter().GetResult()

        {
            Errors = errorsOf diagnostics
            Rechecked =
                rechecked
                |> Seq.map fst
                |> Seq.distinct
                |> Seq.toList
            DeclarationMode = (mode = Rfs.Checker.FileMode.Declarations)
            CheckMs = sw.Elapsed.TotalMilliseconds
        }
