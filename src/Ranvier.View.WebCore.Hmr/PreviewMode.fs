/// <summary>
/// The preview mode of the dev host, <c>Dev.Preview</c>: its arguments, its props files, the type resolver they reflect
/// through, and knob writes.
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

/// <summary>The arguments of <c>Dev.Preview</c>, or why they are invalid.</summary>
/// <remarks>The project file and the props folder must exist. <c>-size</c> defaults to 480x640.</remarks>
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
        let project = Path.GetFullPath (required "-project")
        let props = Path.TrimEndingDirectorySeparator (Path.GetFullPath (required "-props"))

        if not (File.Exists project) then
            failwith $"-project: there is no file at {project}"

        if not (Directory.Exists props) then
            failwith $"-props: there is no folder at {props}"

        let width, height =
            match value "-size" with
            | None -> 480, 640
            | Some size ->
                match size.Split 'x' with
                | [| w; h |] ->
                    match Int32.TryParse w, Int32.TryParse h with
                    | (true, w), (true, h) when w > 0 && h > 0 -> w, h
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

/// <summary>
/// The project the preview reloads, with Ranvier.View.Preview among the references the props files are evaluated
/// against.
/// </summary>
let loadProject (args: PreviewArgs) : Delivery.Project =
    let project = Delivery.loadProjectFile args.Project

    { project with
        References =
            project.References
            @ [ typeof<Preview>.Assembly.Location ]
            |> List.distinct
    }

/// <summary>The props files of the folder <c>dir</c>, in name order.</summary>
let propsFiles (dir: string) : string list =
    Directory.GetFiles (dir, "*.fs")
    |> Array.sort
    |> List.ofArray

/// <summary>Whether the full path <c>path</c> is a props file of the folder <c>dir</c>.</summary>
let isPropsFile (dir: string) (path: string) : bool =
    String.Equals (Path.GetDirectoryName path, dir, StringComparison.OrdinalIgnoreCase)
    && path.EndsWith (".fs", StringComparison.OrdinalIgnoreCase)

/// <summary>The preview the props file <c>file</c> defines, from its evaluation.</summary>
/// <returns>An error unless the file defines exactly one module-level value of type <c>Preview</c>.</returns>
let previewOf (file: string) (evaluated: Delivery.Evaluated) : Result<Preview, string list> =
    match evaluated.Previews with
    | [ preview ] -> Ok preview
    | [] -> Error [ $"{Path.GetFileName file} defines no value of type Preview" ]
    | many -> Error [ $"{Path.GetFileName file} defines {many.Length} values of type Preview" ]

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
/// value knob is stored, and <c>rebuild</c> runs the preview again with it.
/// </summary>
/// <returns>"written", what <c>rebuild</c> returns, or the reason the session rejected the value.</returns>
let setKnob (session: PreviewSession) (rebuild: unit -> string) (path: string) (value: string) : Result<string, string> =
    match session.Set (path, value) with
    | Written -> Ok "written"
    | Rebuild -> Ok (rebuild ())
    | Rejected reason -> Error reason
