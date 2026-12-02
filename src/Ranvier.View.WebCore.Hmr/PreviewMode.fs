/// <summary>
/// The preview mode of the dev host, <c>Dev.Preview</c>: its arguments, its props files, the type resolver they reflect
/// through, knob writes, the rules that decide which files a reload of the open component evaluates, and the command
/// that extracts the project's CSS.
/// </summary>
module internal Ranvier.View.WebCore.Hmr.PreviewMode

open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Text.Json
open System.Text.RegularExpressions
open Ranvier.View.Preview

/// <summary>
/// The arguments of <c>Dev.Preview</c>. The host reads <c>-hidden</c>, <c>-software</c>, <c>-bench</c> and
/// <c>-nochecker</c> from the argument array itself, as <c>Dev.Run</c> does.
/// </summary>
type PreviewArgs =
    {
        /// The project file to reload, full path.
        Project: string
        /// The folder of props files, full path.
        Props: string
        /// The key of the component to mount first.
        Open: string option
        /// The name of the pipe to the editor.
        Pipe: string option
        /// Whether the host extracts the project's CSS.
        Css: bool
        Width: int
        Height: int
    }

/// <summary>The flags of <c>Dev.Preview</c>, for an error message.</summary>
let usage =
    "Dev.Preview -project <fsproj> -props <dir> [-open <key>] [-pipe <name>] [-css] [-size <w>x<h>] [-hidden] [-software] "
    + "[-bench <json>] [-nochecker]"

/// <summary>The smallest and the largest side of the window, in CSS pixels.</summary>
[<Literal>]
let MinSide = 16

[<Literal>]
let MaxSide = 8192

/// <summary>A side of the window in CSS pixels, brought into <c>MinSide</c>..<c>MaxSide</c>.</summary>
let clampSide (side: float) : int =
    if Double.IsNaN side then
        MinSide
    else
        int (Math.Clamp (side, float MinSide, float MaxSide))

/// <summary>
/// A side of the window in CSS pixels, brought into <c>MinSide</c>..<c>MaxSide</c> and to at most <c>MaxSide</c> device
/// pixels at the device scale <c>scale</c>; a scale that is not finite or not positive counts as 1.
/// </summary>
let clampDeviceSide (scale: float) (side: float) : int =
    let scale = if Double.IsFinite scale && scale > 0.0 then scale else 1.0

    min (clampSide side) (max MinSide (int (Math.Floor (float MaxSide / scale))))

/// <summary>A device scale brought into 0.25..8; 1 for a scale that is missing, not finite or not positive.</summary>
let clampScale (scale: float) : float =
    if Double.IsFinite scale && scale > 0.0 then
        Math.Clamp (scale, 0.25, 8.0)
    else
        1.0

let private valueFlags =
    set [ "-project"; "-props"; "-open"; "-pipe"; "-size"; "-bench" ]

// The last three choose how the host takes its FSI baseline, for its own tests.
let private switches =
    set
        [
            "-css"
            "-hidden"
            "-software"
            "-nochecker"
            "-baseline"
            "-nobaseline"
            "-nolazybaseline"
        ]

/// The first argument that is neither a flag nor a flag's value, or the value flag that ends the arguments.
let private misplaced (argv: string array) : string option =
    let rec scan (i: int) =
        if i >= argv.Length then
            None
        elif valueFlags.Contains argv[i] then
            if i + 1 < argv.Length then
                scan (i + 2)
            else
                Some $"{argv[i]} needs a value"
        elif switches.Contains argv[i] then
            scan (i + 1)
        else
            Some $"{argv[i]} is not a flag of Dev.Preview"

    scan 0

/// <summary>The arguments of <c>Dev.Preview</c>, or why they are invalid.</summary>
/// <remarks>
/// The project file and the props folder must exist, and the props folder is neither the project's folder nor a
/// folder that holds it. An argument that is not a flag, or not a flag's value, is refused. <c>-size</c> defaults to
/// 480x640, and each side is brought into 16..8192.
/// </remarks>
let parse (argv: string array) : Result<PreviewArgs, string> =
    let value (name: string) =
        match Array.tryFindIndex ((=) name) argv with
        | Some i when i + 1 < argv.Length -> Some argv[i + 1]
        | Some _ -> failwith $"{name} needs a value"
        | None -> None

    let required (name: string) =
        match value name with
        | Some v -> v
        | None -> failwith $"{name} is required"

    try
        misplaced argv |> Option.iter failwith
        let project = Path.GetFullPath (required "-project")
        let props = Path.TrimEndingDirectorySeparator (Path.GetFullPath (required "-props"))

        if not (File.Exists project) then
            failwith $"-project: there is no file at {project}"

        if not (Directory.Exists props) then
            failwith $"-props: there is no folder at {props}"

        let projectDir = Path.GetDirectoryName project

        // The root of a drive keeps its separator.
        let folder (path: string) =
            if Path.EndsInDirectorySeparator path then
                path
            else
                path + string Path.DirectorySeparatorChar

        if (folder projectDir).StartsWith(folder props, StringComparison.OrdinalIgnoreCase) then
            failwith $"-props: {props} holds the project's folder; a props folder holds props files alone, apart from the project's sources"

        let width, height =
            match value "-size" with
            | None -> 480, 640
            | Some size ->
                match size.Split 'x' with
                | [| w; h |] ->
                    match Int32.TryParse w, Int32.TryParse h with
                    | (true, w), (true, h) when w > 0 && h > 0 -> clampSide (float w), clampSide (float h)
                    | _ -> failwith $"-size: {size} is not <width>x<height>"
                | _ -> failwith $"-size: {size} is not <width>x<height>"

        Ok
            {
                Project = project
                Props = props
                Open = value "-open"
                Pipe = value "-pipe"
                Css = Array.contains "-css" argv
                Width = width
                Height = height
            }
    with e ->
        Error e.Message

/// <summary>The last segment of a key: the name of a module value or of a type.</summary>
let label (key: string) =
    key.Substring (key.LastIndexOf '.' + 1)

/// <summary>The window title while the component <c>key</c> is open; the empty key is no component.</summary>
let title (key: string) =
    if key = "" then "Preview" else $"Preview · {label key}"

/// <summary>Whether the full path <c>path</c> is a props file of the folder <c>dir</c>.</summary>
let isPropsFile (dir: string) (path: string) : bool =
    String.Equals (Path.GetDirectoryName path, dir, StringComparison.OrdinalIgnoreCase)
    && path.EndsWith (".fs", StringComparison.OrdinalIgnoreCase)

/// <summary>
/// The project the preview reloads, with Ranvier.View.Preview among the references the props files are evaluated
/// against.
/// </summary>
/// <exception cref="T:System.InvalidOperationException">
/// The project file is not one the host loads (<c>Delivery.loadProjectFile</c>), or one of its sources is in the props
/// folder, where the host would evaluate it as a props file.
/// </exception>
let loadProject (args: PreviewArgs) : Delivery.Project =
    let project = Delivery.loadProjectFile args.Project

    match
        project.Sources
        |> List.filter (isPropsFile args.Props)
    with
    | [] -> ()
    | inside ->
        let names = String.Join (", ", inside |> List.map Path.GetFileName)

        raise (
            InvalidOperationException (
                $"-props: {args.Props} holds sources of {Path.GetFileName args.Project} ({names}); "
                + "a props folder holds props files alone, apart from the project's sources"
            )
        )

    { project with
        References =
            project.References
            @ [ typeof<Preview>.Assembly.Location ]
            |> List.distinct
    }

/// <summary>The props files of the folder <c>dir</c>, in name order; none while the folder is not on disk.</summary>
let propsFiles (dir: string) : string list =
    try
        Directory.GetFiles (dir, "*.fs")
        |> Array.sort
        |> List.ofArray
    with
    | :? DirectoryNotFoundException
    | :? UnauthorizedAccessException -> []

/// <summary>
/// The props file of the folder <c>dir</c> at the path <c>file</c>, as the folder lists it: matched exactly, else
/// ignoring case. None for a path outside the folder, and for a file that does not exist.
/// </summary>
let propsFileNamed (dir: string) (file: string) : string option =
    let full = Path.GetFullPath file

    if not (isPropsFile dir full) then
        None
    else
        let files = propsFiles dir

        files
        |> List.tryFind (fun f -> f = full)
        |> Option.orElse (
            files
            |> List.tryFind (fun f -> String.Equals (f, full, StringComparison.OrdinalIgnoreCase))
        )

/// <summary>
/// The props file an <c>open</c> names with <c>file</c>, a full path or a path from the props folder <c>dir</c>, as
/// <c>propsFileNamed</c> gives it; or why the open is refused: the path is outside the folder, or no file is there.
/// </summary>
let resolveProps (dir: string) (file: string) : Result<string, string> =
    match
        (try
            Some (Path.GetFullPath (file, dir))
         with :? ArgumentException ->
             None)
    with
    | Some full when isPropsFile dir full ->
        match propsFileNamed dir full with
        | Some named -> Ok named
        | None -> Error $"{full} does not exist"
    | _ -> Error $"{file} is not a props file of {dir}: an open names a .fs file of that folder"

/// <summary>The preview the props file <c>file</c> defines, from its evaluation.</summary>
/// <returns>An error unless the file defines exactly one module-level value of type <c>Preview</c>.</returns>
let previewOf (file: string) (evaluated: Delivery.Evaluated) : Result<Preview, string list> =
    match evaluated.Previews with
    | [ preview ] -> Ok preview
    | [] -> Error [ $"{Path.GetFileName file} defines no value of type Preview" ]
    | many -> Error [ $"{Path.GetFileName file} defines {many.Length} values of type Preview" ]

/// <summary>The exit code of a preview host that needs a restart to apply an edit: <c>Dev.RestartExitCode</c>.</summary>
[<Literal>]
let RestartExitCode = 3

/// <summary>
/// The exit code of a preview host that cannot start, or cannot go on: <c>Dev.StartFailedExitCode</c>.
/// </summary>
[<Literal>]
let StartFailedExitCode = 2

/// <summary>Where the project declares the component of a key.</summary>
type Declared =
    {
        /// The source file, full path.
        File: string
        /// Whether the key is the full name of a type there: an <c>ofMembers</c> or <c>ofClass</c> component.
        IsType: bool
    }

/// <summary>
/// The first of <c>sources</c>, in compile order, that declares a type of the full name <c>key</c> or the module holding
/// the value or function that <c>key</c> names.
/// </summary>
/// <param name="namesOf">The full names of the modules and types a source declares.</param>
/// <param name="sources">The project's sources in compile order.</param>
/// <param name="key">A component key.</param>
let declaredAt (namesOf: string -> string list) (sources: string list) (key: string) : Declared option =
    let holder =
        match key.LastIndexOf '.' with
        | -1 -> ""
        | i -> key.Substring (0, i)

    sources
    |> List.tryPick (fun f ->
        let names = namesOf f

        if List.contains key names then
            Some { File = f; IsType = true }
        elif holder <> "" && List.contains holder names then
            Some { File = f; IsType = false }
        else
            None)

/// <summary>
/// The part of a reload plan that the open preview reaches: the entries of the files at or before its component's file
/// and of the files <c>also</c> holds, with an empty entry for each file of <c>stale</c> reached now, in compile order.
/// Every file is reached while the component's file is unknown.
/// </summary>
/// <param name="sources">The project's sources in compile order.</param>
/// <param name="componentFile">The file that declares the open component.</param>
/// <param name="also">The files reached through the open props file's stylesheets.</param>
/// <param name="stale">The files that earlier reloads left stale.</param>
/// <param name="plan">The reload plan: each file with its changed declarations and the declarations that use a change.</param>
/// <returns>The entries kept, the files dropped from the plan, and the files of <c>stale</c> reached now.</returns>
let reach
    (sources: string list)
    (componentFile: string option)
    (also: string seq)
    (stale: string seq)
    (plan: (string * string list * string list) list)
    : (string * string list * string list) list * string list * string list =
    let index (f: string) =
        List.findIndex ((=) f) sources

    let last =
        match componentFile with
        | Some f -> index f
        | None -> Int32.MaxValue

    let alsoReached = HashSet<string>(also)

    let reached (f: string) =
        index f <= last || alsoReached.Contains f

    let planned (f: string) =
        plan |> List.exists (fun (g, _, _) -> g = f)

    let kept = plan |> List.filter (fun (f, _, _) -> reached f)

    let dropped =
        [
            for (f, _, _) in plan do
                if not (reached f) then
                    yield f
        ]

    let revived = stale |> Seq.filter reached |> List.ofSeq

    let entries =
        kept
        @ [
            for f in revived do
                if not (planned f) then
                    yield f, [], []
        ]
        |> List.sortBy (fun (f, _, _) -> index f)

    entries, dropped, revived

/// <summary>
/// The files <c>roots</c> reach: the roots, and the sources their declarations use, transitively. A file whose uses are
/// unknown reaches itself alone.
/// </summary>
/// <param name="sources">The project's sources in compile order.</param>
/// <param name="usesOf">The sources a file's declarations use, or None when they are unknown.</param>
/// <param name="roots">The files to start from.</param>
/// <returns>The files reached, in compile order.</returns>
let through (sources: string list) (usesOf: string -> string list option) (roots: string list) : string list =
    let found = HashSet<string>()

    let rec visit (f: string) =
        if found.Add f then
            match usesOf f with
            | Some used ->
                for g in used do
                    visit g
            | None -> ()

    for f in roots do
        if List.contains f sources then
            visit f

    sources |> List.filter found.Contains

let private stylesheetCall = Regex @"\.Stylesheet\s*\(\s*""((?:[^""\\]|\\.)*)"""

/// <summary>The names of the stylesheets a props file registers, in order, from its text.</summary>
let stylesheetNames (propsText: string) : string list =
    [
        for m in stylesheetCall.Matches propsText -> Regex.Unescape m.Groups[1].Value
    ]
    |> List.distinct

/// <summary>
/// The declaration keys of <c>after</c> missing from <c>before</c>, opens left out: the top-level names an edit of a
/// file adds, from the file's stamps before and after the edit.
/// </summary>
let addedNames (before: string seq) (after: string seq) : string list =
    let known = HashSet<string>(before)

    [
        for key in after do
            if
                not (known.Contains key)
                && not (key.EndsWith ":Open")
            then
                yield key
    ]

/// <summary>The variable whose command line runs in place of ranvier-css-compile.</summary>
[<Literal>]
let CssToolVariable = "RANVIER_PREVIEW_CSS_TOOL"

/// <summary>The name of the stylesheet ranvier-css-compile writes for the preview.</summary>
[<Literal>]
let CssFile = "app.css"

/// <summary>The variable that holds a folder in place of <c>cssOutput</c>'s default, for tests.</summary>
[<Literal>]
let CssOutputVariable = "RANVIER_PREVIEW_CSS_OUTPUT"

/// <summary>The variable that holds a time in milliseconds in place of <c>cssTimeout</c>'s default, for tests.</summary>
[<Literal>]
let CssTimeoutVariable = "RANVIER_PREVIEW_CSS_TIMEOUT_MS"

/// <summary>
/// The folder ranvier-css-compile writes the preview's stylesheet to: <c>preview-css</c> in the host's folder, or the
/// folder <c>RANVIER_PREVIEW_CSS_OUTPUT</c> holds.
/// </summary>
let cssOutput () : string =
    match Environment.GetEnvironmentVariable CssOutputVariable with
    | null
    | "" -> Path.Combine (AppContext.BaseDirectory, "preview-css")
    | folder -> Path.GetFullPath folder

/// <summary>
/// How long an extraction may run before the host kills it: 120 s, or the milliseconds
/// <c>RANVIER_PREVIEW_CSS_TIMEOUT_MS</c> holds.
/// </summary>
let cssTimeout () : TimeSpan =
    match Int32.TryParse (Environment.GetEnvironmentVariable CssTimeoutVariable) with
    | true, ms when ms > 0 -> TimeSpan.FromMilliseconds (float ms)
    | _ -> TimeSpan.FromSeconds 120.0

/// The first line of `text` that holds more than white space, cut to 200 characters; empty when there is none.
let private firstLine (text: string) : string =
    let line =
        (if isNull text then "" else text).Split [| '\r'; '\n' |]
        |> Array.map _.Trim()
        |> Array.tryFind (fun line -> line <> "")
        |> Option.defaultValue ""

    if line.Length > 200 then
        line.Substring (0, 200) + "..."
    else
        line

/// <summary>
/// The note on an extraction whose tool exited with <c>code</c>: the code, then the first line the tool wrote to its
/// standard error, or else to its standard output.
/// </summary>
let cssExited (code: int) (errors: string) (printed: string) : string =
    let said =
        match firstLine errors with
        | "" -> firstLine printed
        | line -> line

    if said = "" then
        $"ranvier-css-compile exited with {code}"
    else
        $"ranvier-css-compile exited with {code}: {said}"

/// <summary>The note on an extraction whose tool did not start, for the reason <c>reason</c>, with what to do.</summary>
let cssNotStarted (reason: string) : string =
    $"ranvier-css-compile did not start: {reason}; install the ranvier-css-compile dotnet tool, or set {CssToolVariable} to its command line"

/// <summary>Whether the text of a source holds a Ranvier.Css <c>styles { }</c> application.</summary>
let hasStyles (text: string) : bool =
    text.Contains "styles {"
    || text.Contains "styles{"

/// <summary>The words of a command line: split at white space outside double quotes, with the quotes removed.</summary>
let commandLine (line: string) : string list =
    let words = ResizeArray<string>()
    let word = Text.StringBuilder ()
    let mutable quoted = false
    let mutable started = false

    for c in (if isNull line then "" else line) do
        if c = '"' then
            quoted <- not quoted
            started <- true
        elif Char.IsWhiteSpace c && not quoted then
            if started then
                words.Add (word.ToString ())
                word.Clear () |> ignore
                started <- false
        else
            word.Append c |> ignore
            started <- true

    if started then
        words.Add (word.ToString ())

    List.ofSeq words

/// <summary>
/// Whether a dotnet tool manifest at or above the folder <c>dir</c> lists the command <c>command</c>. The search goes up
/// through <c>.config/dotnet-tools.json</c> and <c>dotnet-tools.json</c> of each folder, and ends at a manifest marked
/// <c>isRoot</c>.
/// </summary>
let manifestLists (command: string) (dir: string) : bool =
    let options =
        JsonDocumentOptions (CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)

    // Whether the manifest lists the command, and whether it is a root.
    let read (manifest: string) =
        try
            use doc = JsonDocument.Parse (File.ReadAllText manifest, options)
            let root = doc.RootElement

            let lists =
                match root.TryGetProperty "tools" with
                | true, tools when tools.ValueKind = JsonValueKind.Object ->
                    tools.EnumerateObject ()
                    |> Seq.exists (fun tool ->
                        match tool.Value.TryGetProperty "commands" with
                        | true, commands when commands.ValueKind = JsonValueKind.Array ->
                            commands.EnumerateArray ()
                            |> Seq.exists (fun c ->
                                c.ValueKind = JsonValueKind.String
                                && c.GetString () = command)
                        | _ -> false)
                | _ -> false

            let isRoot =
                match root.TryGetProperty "isRoot" with
                | true, value -> value.ValueKind = JsonValueKind.True
                | _ -> false

            Some (lists, isRoot)
        with _ ->
            None

    let rec search (folder: DirectoryInfo) =
        if isNull folder then
            false
        else
            let found =
                [
                    Path.Combine (folder.FullName, ".config", "dotnet-tools.json")
                    Path.Combine (folder.FullName, "dotnet-tools.json")
                ]
                |> List.filter File.Exists
                |> List.choose read

            if found |> List.exists fst then true
            elif found |> List.exists snd then false
            else search folder.Parent

    search (DirectoryInfo dir)

/// <summary>
/// The program and arguments that extract the CSS of the project file <c>project</c> into the folder <c>output</c>:
/// <c>tool</c>'s command line when it is set, <c>dotnet tool run ranvier-css-compile</c> when a tool manifest at or
/// above the project's folder lists the tool, and the global tool <c>ranvier-css-compile</c> otherwise.
/// </summary>
/// <param name="tool">The command line of <c>RANVIER_PREVIEW_CSS_TOOL</c>, or null.</param>
/// <param name="project">The project file, full path.</param>
/// <param name="output">The folder the stylesheet goes to.</param>
let cssCommand (tool: string) (project: string) (output: string) : string * string list =
    let arguments =
        [
            "--project"
            project
            "--output"
            output
            "--single"
            CssFile
            "--no-content-hash"
            "--configuration"
            "Debug"
        ]

    match commandLine tool with
    | program :: rest -> program, rest @ arguments
    | [] when manifestLists "ranvier-css-compile" (Path.GetDirectoryName project) ->
        "dotnet",
        [ "tool"; "run"; "ranvier-css-compile" ]
        @ arguments
    | [] -> "ranvier-css-compile", arguments

/// <summary>The detail of a remount that resets the state of a function's result.</summary>
[<Literal>]
let FunctionReset = "state reset: a function's result"

let private scalarKinds = set [ "string"; "int"; "float"; "bool"; "char" ]

/// <summary>
/// Whether a new value of the knob at <c>path</c>, of the kind <c>kind</c>, remounts a function's result fresh: an
/// argument of the function (<c>arg:</c>) that is not a string or a primitive, or a part of such an argument.
/// </summary>
/// <remarks>
/// A code fingerprint holds the value of a string, a primitive or an enum that a reader closes over, and only the type
/// of any other value. A <c>choice</c> knob serves an enum and a union case alike, so a <c>choice</c> argument remounts.
/// </remarks>
let argumentResets (path: string) (kind: string) : bool =
    path.StartsWith "arg:"
    && (path.IndexOfAny [| '.'; '/' |] >= 0
        || not (scalarKinds.Contains kind))

/// <summary>
/// The note on a restore for the key <c>key</c> that the host leaves out, while the component <c>openKey</c> is open,
/// or none when <c>openKey</c> is empty.
/// </summary>
let restoreLeftOut (key: string) (openKey: string) : string =
    let why =
        if openKey = "" then
            "no component is open"
        else
            $"{openKey} is open"

    $"restore: the values of {key} are left out, since {why}"

/// <summary>How the props files evaluated together fared.</summary>
type PropsStatus =
    /// <summary>Every file loaded.</summary>
    | Loaded
    /// <summary>A file failed with <c>errors</c>, and is evaluated again after the next applied reload.</summary>
    | Waiting of errors: string list
    /// <summary>A file failed after an applied reload while the project had no pending edit.</summary>
    | Failed of errors: string list

/// <summary>The detail of a report whose props file waits for the project.</summary>
[<Literal>]
let WaitingDetail = "waiting for the project to reload"

/// <summary>The props files evaluated together: the previews that loaded, and how the others fared.</summary>
type PropsOutcome =
    {
        Previews: Preview list
        /// Whether the props file of the open component failed.
        OpenFailed: bool
        /// The errors of the open component's props file, when it failed.
        OpenErrors: string list
        Status: PropsStatus
        EvalMs: float
    }

/// <summary>
/// The path and detail of a report whose props files did not all load: <c>waiting</c>, or <c>error</c> with the errors.
/// </summary>
let verdict (status: PropsStatus) : (string * string) option =
    match status with
    | Loaded -> None
    | Waiting _ -> Some ("waiting", WaitingDetail)
    | Failed errors -> Some ("error", String.Join (" | ", errors |> List.truncate 3))

/// <summary>The errors of a status that waits or failed for good; empty for <c>Loaded</c>.</summary>
let failures (status: PropsStatus) : string list =
    match status with
    | Failed errors
    | Waiting errors -> errors
    | Loaded -> []

/// <summary>
/// The status of props files evaluated together, given the errors of those that failed: a failure waits for the next
/// applied reload, and fails for good only after an applied reload while the project has no pending edit.
/// </summary>
let propsStatus (failures: string list list) (afterReload: bool) (pendingEdit: unit -> bool) : PropsStatus =
    if failures.IsEmpty then
        Loaded
    elif afterReload && not (pendingEdit ()) then
        Failed (List.concat failures)
    else
        Waiting (List.concat failures)

/// <summary>
/// The message of an exception on one line, for a status detail: the message of the exception a reflection call or a
/// task wrapped, in place of the wrapper's.
/// </summary>
let rec messageOf (error: exn) : string =
    match error with
    | :? TargetInvocationException
    | :? AggregateException when not (isNull error.InnerException) -> messageOf error.InnerException
    | _ ->
        String.Join (
            " ",
            error.Message.Split ([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map _.Trim()
        )

/// <summary><c>text</c> on one line: each run of white space, line breaks included, is one space.</summary>
let oneLine (text: string) : string =
    if isNull text then
        ""
    else
        String.Join (" ", text.Split ([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries))

/// <summary>
/// The detail of a status for a report whose detail is <c>detail</c> and whose diagnostics are <c>diagnostics</c>, on one
/// line: each diagnostic with a position that the detail holds is named by its file and position alone
/// (<c>Counter.fs(25,15)</c>), since the status carries its text among its diagnostics.
/// </summary>
let statusDetail (detail: string) (diagnostics: string list) : string =
    let mutable text = if isNull detail then "" else detail

    for diagnostic in diagnostics |> List.sortByDescending String.length do
        match diagnostic.IndexOf "): " with
        | at when
            at > 0
            && diagnostic.IndexOf '(' > 0
            && text.Contains diagnostic
            ->
            text <- text.Replace (diagnostic, diagnostic.Substring (0, at + 1))
        | _ -> ()

    oneLine text

/// <summary>
/// The diagnostic of a props file <c>file</c> (full path) whose preview threw <c>error</c> as it built: the position of the
/// first frame of the exception's trace in that file, or <c>(1,0)</c>, and the exception's message.
/// </summary>
let buildDiagnostic (file: string) (error: exn) : string =
    let frame = Regex (Regex.Escape file + @":line (\d+)", RegexOptions.IgnoreCase)

    let line =
        match frame.Match (string error) with
        | m when m.Success -> m.Groups[1].Value
        | _ -> "1"

    $"{file}({line},0): {messageOf error}"

/// <summary>
/// The reason a reload or an open does not run while the sources <c>missing</c> of the project file <c>fsproj</c> are not
/// on disk.
/// </summary>
let missingSources (fsproj: string) (missing: string list) : string =
    let names = String.Join (", ", missing |> List.map Path.GetFileName)
    $"{names}: listed in {Path.GetFileName fsproj} and not on disk; nothing reloads until the file is back or the project file changes"

/// <summary>
/// The detail of a restart report for an evaluation that FSI failed after the check passed. An error about a name that
/// is not defined adds that FSI reaches only the public declarations of the built assembly.
/// </summary>
let restartReason (failure: string list) : string =
    let hint =
        if
            failure
            |> List.exists (fun m -> m.Contains "is not defined")
        then
            "; FSI cannot reach a private or internal declaration of the built assembly, so the edit applies after a restart"
        else
            ""

    "restart needed: "
    + String.Join (" | ", failure |> List.truncate 3)
    + hint

let private interaction = Regex @"^FSI_(\d+)\."

let private shadow = Regex @"__hmr(\d+)"

/// The FSI interaction number, then the shadow number; -1 for a part the name lacks.
let private rank (t: Type) =
    let number (m: Match) =
        if m.Success then int m.Groups[1].Value else -1

    number (interaction.Match t.FullName), number (shadow.Match t.FullName)

/// <summary>
/// A resolver for <c>Reflected.resolver</c>: the type of the newest FSI evaluation in <c>emitted</c> whose normalised
/// name is the name asked for, and otherwise the type of that name in an assembly loaded from a file, or null.
/// </summary>
/// <remarks>
/// <c>emitted</c> lists the evaluations' assemblies newest first. Each assembly's types are read once. Thread-safe.
/// </remarks>
let resolver (emitted: unit -> Assembly list) : string -> Type =
    let types = Dictionary<Assembly, Type[]>(HashIdentity.Reference)

    let typesOf (assembly: Assembly) =
        lock types (fun () ->
            match types.TryGetValue assembly with
            | true, found -> found
            | _ ->
                let found = Seq.toArray (Reflect.safeTypes assembly)
                types[assembly] <- found
                found)

    let find (wanted: string) (assembly: Assembly) =
        let tail = wanted.Substring (wanted.LastIndexOf '.' + 1)

        match
            typesOf assembly
            |> Array.filter (fun t ->
                not (isNull t.FullName)
                && t.FullName.Contains tail
                && Reflect.normalizeTypeName t.FullName = wanted)
        with
        | [||] -> None
        | found -> Some (Array.maxBy rank found)

    fun name ->
        let wanted = Reflect.normalizeTypeName name

        match emitted () |> List.tryPick (find wanted) with
        | Some t -> t
        | None ->
            AppDomain.CurrentDomain.GetAssemblies ()
            |> Array.filter (fun a ->
                not a.IsDynamic
                && not (String.IsNullOrEmpty a.Location))
            |> Array.tryPick (find wanted)
            |> Option.toObj

/// <summary>
/// Sets <c>Reflected.resolver</c>, which the props files reach private components and types through, to resolve a
/// name to the newest evaluation of <c>fsi</c> that defines it, and otherwise to the compiled type.
/// </summary>
/// <remarks>
/// Only the session's own evaluations rank above compiled types; the default resolver ranks the FSI-named types of
/// every loaded assembly, and reads every assembly's types on each lookup.
/// </remarks>
let resolveThrough (fsi: Delivery.FsiDelivery) : unit =
    Reflected.resolver <- resolver (fun () -> fsi.Emitted)

/// <summary>
/// The JSON text of a knob value in a bench step: a JSON string holds the text, and any other JSON value is the text.
/// </summary>
let knobText (value: JsonElement) : string =
    match value.ValueKind with
    | JsonValueKind.String -> value.GetString ()
    | JsonValueKind.Undefined -> null
    | _ -> value.GetRawText ()

/// <summary>
/// Sets the knob at <c>path</c> of the session to the JSON text <c>value</c>. A signal knob is written in place; a
/// value knob is stored, and <c>rebuild</c> runs the preview again with it, given the knob's path.
/// </summary>
/// <returns>"written", what <c>rebuild</c> returns, or the reason the session rejected the value.</returns>
let setKnob (session: PreviewSession) (rebuild: string -> string) (path: string) (value: string) : Result<string, string> =
    match session.Set (path, value) with
    | Written -> Ok "written"
    | Rebuild -> Ok (rebuild path)
    | Rejected reason -> Error reason
