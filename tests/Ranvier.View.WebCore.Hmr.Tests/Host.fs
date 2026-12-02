/// Runs the fixture app or the preview harness under the hot reload host and reads the outcome of each scenario step.
module Ranvier.View.WebCore.Hmr.Tests.Host

open System
open System.Diagnostics
open System.IO
open System.Text.Json

type Step =
    {
        Name: string
        Ok: bool
        Detail: string
    }

type Run =
    {
        Steps: Step list
        /// The host's standard output and standard error.
        Log: string
        /// The scratch copy of the fixture the run edited.
        Scratch: string
        /// The host's exit code; -1 for a host killed after the timeout.
        ExitCode: int
    }

let private timeout = TimeSpan.FromMinutes 4.0

let private scratchFolder () =
    Path.Combine (Path.GetTempPath (), "ranvier-hmr-tests", Guid.NewGuid().ToString "N")

/// Copies the files of `from` beside the tests, and its subfolders, into `into`, a new folder.
let private copyFiles (from: string) (into: string) =
    let source = Path.Combine (AppContext.BaseDirectory, from)

    for file in Directory.GetFiles (source, "*", SearchOption.AllDirectories) do
        let target = Path.Combine (into, Path.GetRelativePath (source, file))

        Directory.CreateDirectory (Path.GetDirectoryName target)
        |> ignore

        File.Copy (file, target)

/// Copies `scenarios/<scenario>.json` into `scratch` and returns the copy's path.
let private copyScenario (scratch: string) (scenario: string) =
    let script = Path.Combine (scratch, scenario + ".json")
    File.Copy (Path.Combine (AppContext.BaseDirectory, "scenarios", scenario + ".json"), script)
    script

/// Runs `dotnet <arguments>` in `scratch`, with the variables `env` added to its environment, and reads the results the
/// bench writes under `scratch/results`. A host that prints no results within four minutes is killed and yields no
/// steps.
let private launch (scratch: string) (env: (string * string) list) (arguments: string list) : Run =
    let info =
        ProcessStartInfo (
            "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = scratch
        )

    for argument in arguments do
        info.ArgumentList.Add argument

    for name, value in env do
        info.Environment[name] <- value

    use host = Process.Start info
    let output = host.StandardOutput.ReadToEndAsync ()
    let errors = host.StandardError.ReadToEndAsync ()

    let exited = host.WaitForExit timeout

    if not exited then
        host.Kill true
        host.WaitForExit ()

    let log = output.Result + errors.Result
    let results = Path.Combine (scratch, "results")

    let steps =
        if Directory.Exists results then
            [
                for file in Directory.GetFiles (results, "*.json") do
                    use rows = JsonDocument.Parse (File.ReadAllText file)

                    for row in rows.RootElement.EnumerateArray () do
                        yield
                            {
                                Name = row.GetProperty("step").GetString()
                                Ok = row.GetProperty("ok").GetBoolean()
                                Detail = row.GetProperty("detail").GetString()
                            }
            ]
        else
            []

    {
        Steps = steps
        Log = log
        Scratch = scratch
        ExitCode = if exited then host.ExitCode else -1
    }

/// Plays `scenarios/<scenario>.json` against a scratch copy of the fixture, in a hidden window on the software
/// renderer.
let run (scenario: string) : Run =
    let scratch = scratchFolder ()
    let sources = Path.Combine (scratch, "fixture")
    copyFiles "fixture" sources
    let script = copyScenario scratch scenario

    launch
        scratch
        []
        [
            Path.Combine (AppContext.BaseDirectory, "HmrFixture.dll")
            "dev"
            "-hidden"
            "-software"
            "-sources"
            sources
            "-bench"
            script
        ]

/// A project a preview harness references, and its props files: folders of `preview` beside the tests, the project
/// file's name, and the harness that runs it.
type Previewed =
    {
        Sources: string
        Project: string
        PropsFiles: string
        /// The harness's assembly beside the tests.
        Harness: string
    }

/// The library `preview/lib` with the props files of `preview/props`.
let previewLib =
    {
        Sources = "lib"
        Project = "PreviewLib.fsproj"
        PropsFiles = "props"
        Harness = "PreviewHarness.dll"
    }

/// The app `preview/app`, an exe with an entry file, with the props files of `preview/appprops`.
let previewApp =
    {
        Sources = "app"
        Project = "PreviewApp.fsproj"
        PropsFiles = "appprops"
        Harness = "PreviewHarness.dll"
    }

/// The library `preview/styled`, whose template applies a class through the Ranvier.Css.View stand-in, with the props
/// files of `preview/styledprops`. Its harness is the only one that holds a Ranvier.Css.View.
let previewStyled =
    {
        Sources = "styled"
        Project = "PreviewStyled.fsproj"
        PropsFiles = "styledprops"
        Harness = "StyledHarness.dll"
    }

/// The library `preview/fields`, controls at fixed places for the panel's input, with the props files of
/// `preview/fieldsprops`.
let previewFields =
    {
        Sources = "fields"
        Project = "PreviewFields.fsproj"
        PropsFiles = "fieldsprops"
        Harness = "PreviewHarness.dll"
    }

/// Plays `scenarios/<scenario>.json` against the harness of `previewed` with the component `key` open, over a scratch
/// copy of the project's sources in `lib` and of its props files in `props`, in a hidden window on the software
/// renderer. The host also takes the arguments `extra` and the variables `env scratch`, for the scratch folder
/// `scratch`, which `prepare` receives first.
let runPreviewOf
    (previewed: Previewed)
    (extra: string list)
    (env: string -> (string * string) list)
    (prepare: string -> unit)
    (scenario: string)
    (key: string)
    : Run =
    let scratch = scratchFolder ()
    let lib = Path.Combine (scratch, "lib")
    let props = Path.Combine (scratch, "props")
    copyFiles (Path.Combine ("preview", previewed.Sources)) lib
    copyFiles (Path.Combine ("preview", previewed.PropsFiles)) props
    let script = copyScenario scratch scenario
    prepare scratch

    launch
        scratch
        (env scratch)
        [
            Path.Combine (AppContext.BaseDirectory, previewed.Harness)
            "-project"
            Path.Combine (lib, previewed.Project)
            "-props"
            props
            "-open"
            key
            "-hidden"
            "-software"
            "-bench"
            script
            yield! extra
        ]

/// Plays `scenarios/<scenario>.json` against the preview harness with the component `key` open, over a scratch copy
/// of `preview/lib` and `preview/props`, in a hidden window on the software renderer. The host also takes the
/// arguments `extra` and the variables `env scratch`, for the scratch folder `scratch`, which `prepare` receives first.
let runPreviewWith (extra: string list) (env: string -> (string * string) list) (prepare: string -> unit) (scenario: string) (key: string) : Run =
    runPreviewOf previewLib extra env prepare scenario key

/// Plays `scenarios/<scenario>.json` against the preview harness with the component `key` open, over a scratch copy
/// of `preview/lib` and `preview/props`, in a hidden window on the software renderer.
let runPreview (scenario: string) (key: string) : Run =
    runPreviewWith [] (fun _ -> []) ignore scenario key

/// Runs the preview harness with the arguments `arguments lib props` gives for a scratch copy of `preview/lib` and
/// `preview/props`, and returns its exit code with its standard output and standard error, read as UTF-8. For
/// arguments the host refuses before it opens a window: a host still running after a minute is killed, and yields -1.
let runRefused (arguments: string -> string -> string list) : int * string =
    let scratch = scratchFolder ()
    let lib = Path.Combine (scratch, "lib")
    let props = Path.Combine (scratch, "props")
    copyFiles (Path.Combine ("preview", "lib")) lib
    copyFiles (Path.Combine ("preview", "props")) props

    let info =
        ProcessStartInfo (
            "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Text.Encoding.UTF8,
            StandardErrorEncoding = Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = scratch
        )

    info.ArgumentList.Add (Path.Combine (AppContext.BaseDirectory, "PreviewHarness.dll"))

    for argument in arguments lib props do
        info.ArgumentList.Add argument

    use host = Process.Start info
    let output = host.StandardOutput.ReadToEndAsync ()
    let errors = host.StandardError.ReadToEndAsync ()
    let exited = host.WaitForExit (TimeSpan.FromMinutes 1.0)

    if not exited then
        host.Kill true
        host.WaitForExit ()

    let code = if exited then host.ExitCode else -1

    try
        Directory.Delete (scratch, true)
    with _ ->
        ()

    code, output.Result + errors.Result

/// A preview harness running in the background over a scratch copy of `preview/lib` and `preview/props`.
type Running =
    {
        Process: Process
        /// The scratch copy of `preview/lib`.
        Lib: string
        /// The scratch copy of `preview/props`.
        Props: string
        Scratch: string
        /// The name of the host's pipe.
        Pipe: string
        Output: Text.StringBuilder
    }

    /// The host's standard output and standard error so far.
    member r.Log = lock r.Output (fun () -> r.Output.ToString ())

/// Starts the harness of `previewed` with the component `key` open (none for the empty key), the pipe `pipe` and the
/// arguments `surface`, which choose what it draws on, over a scratch copy of the project's sources in `lib` and of its
/// props files in `props`. The host also takes the arguments `extra` and the variables `env scratch`, for the scratch
/// folder `scratch`, which `prepare` receives first. The caller stops it with `stop`.
let private startHarness
    (previewed: Previewed)
    (surface: string list)
    (extra: string list)
    (env: string -> (string * string) list)
    (prepare: string -> unit)
    (key: string)
    (pipe: string)
    : Running =
    let scratch = scratchFolder ()
    let lib = Path.Combine (scratch, "lib")
    let props = Path.Combine (scratch, "props")
    copyFiles (Path.Combine ("preview", previewed.Sources)) lib
    copyFiles (Path.Combine ("preview", previewed.PropsFiles)) props
    prepare scratch

    let info =
        ProcessStartInfo (
            "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = scratch
        )

    for argument in
        [
            Path.Combine (AppContext.BaseDirectory, previewed.Harness)
            "-project"
            Path.Combine (lib, previewed.Project)
            "-props"
            props
            if key <> "" then
                "-open"
                key
            "-pipe"
            pipe
            yield! surface
            yield! extra
        ] do
        info.ArgumentList.Add argument

    for name, value in env scratch do
        info.Environment[name] <- value

    let output = Text.StringBuilder ()

    let append (line: string) =
        if not (isNull line) then
            lock output (fun () -> output.AppendLine line |> ignore)

    let host = new Process (StartInfo = info)
    host.OutputDataReceived.Add (fun e -> append e.Data)
    host.ErrorDataReceived.Add (fun e -> append e.Data)
    host.Start () |> ignore
    host.BeginOutputReadLine ()
    host.BeginErrorReadLine ()

    {
        Process = host
        Lib = lib
        Props = props
        Scratch = scratch
        Pipe = pipe
        Output = output
    }

/// Starts the harness of `previewed` with the component `key` open (none for the empty key), the pipe `pipe`, a
/// hidden window and the software renderer, over a scratch copy of the project's sources in `lib` and of its props files
/// in `props`. The host also takes the arguments `extra` and the variables `env scratch`, for the scratch folder
/// `scratch`, which `prepare` receives first. The caller stops it with `stop`.
let startPreviewOf
    (previewed: Previewed)
    (extra: string list)
    (env: string -> (string * string) list)
    (prepare: string -> unit)
    (key: string)
    (pipe: string)
    : Running =
    startHarness previewed [ "-hidden"; "-software" ] extra env prepare key pipe

/// Starts the harness of `previewed` with `-panel`, which streams the page through the pipe `pipe` and opens no window,
/// with the component `key` open and the arguments `extra`, over a scratch copy of the project's sources in `lib` and
/// of its props files in `props`. The caller stops it with `stop`.
let startPanelOf (previewed: Previewed) (extra: string list) (key: string) (pipe: string) : Running =
    startHarness previewed [ "-panel" ] extra (fun _ -> []) ignore key pipe

/// Starts the preview harness with `-panel`, which streams the page through the pipe `pipe` and opens no window, with
/// the component `key` open and the arguments `extra`, over a scratch copy of `preview/lib` and `preview/props`. The
/// caller stops it with `stop`.
let startPanel (extra: string list) (key: string) (pipe: string) : Running =
    startPanelOf previewLib extra key pipe

/// Starts the preview harness with the component `key` open, the pipe `pipe`, a hidden window and the software
/// renderer, over a scratch copy of `preview/lib` and `preview/props`. The host also takes the arguments `extra` and
/// the variables `env scratch`, for the scratch folder `scratch`, which `prepare` receives first. The caller stops it
/// with `stop`.
let startPreviewWith (extra: string list) (env: string -> (string * string) list) (prepare: string -> unit) (key: string) (pipe: string) : Running =
    startPreviewOf previewLib extra env prepare key pipe

/// Starts the preview harness with the component `key` open, the pipe `pipe`, a hidden window and the software
/// renderer, over a scratch copy of `preview/lib` and `preview/props`. The caller stops it with `stop`.
let startPreview (key: string) (pipe: string) : Running =
    startPreviewWith [] (fun _ -> []) ignore key pipe

/// Kills the host when it still runs, and deletes the scratch copy when `passed`.
let stop (passed: bool) (running: Running) =
    if not running.Process.HasExited then
        running.Process.Kill true
        running.Process.WaitForExit ()

    running.Process.Dispose ()

    if passed then
        try
            Directory.Delete (running.Scratch, true)
        with _ ->
            ()

/// Fails with the host's log unless it exited with `code`.
let expectExit (code: int) (run: Run) =
    if run.ExitCode <> code then
        failwith $"The host exited with {run.ExitCode}, not {code}.\nHost log:\n{run.Log}\nScratch copy: {run.Scratch}"

/// Fails with every failed step and the host's log, or deletes the scratch copy when all steps passed.
let expectAllPassed (run: Run) =
    let failed = run.Steps |> List.filter (fun step -> not step.Ok)

    if run.Steps.IsEmpty || not failed.IsEmpty then
        let lines =
            failed
            |> List.map (fun step -> $"  FAILED {step.Name}: {step.Detail}")

        let summary =
            if run.Steps.IsEmpty then
                "The host wrote no results."
            else
                $"{failed.Length} of {run.Steps.Length} steps failed:"

        failwith (
            String.Join (
                "\n",
                summary :: lines
                @ [ "Host log:"; run.Log; $"Scratch copy: {run.Scratch}" ]
            )
        )
    else
        // RANVIER_HMR_TEST_LOG=1 prints the host's log of a passing run: the line of each reload.
        if Environment.GetEnvironmentVariable "RANVIER_HMR_TEST_LOG" = "1" then
            Console.WriteLine run.Log

        try
            Directory.Delete (run.Scratch, true)
        with _ ->
            ()
