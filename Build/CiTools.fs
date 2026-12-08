module Ranvier.View.Build.CiTools

open System
open System.IO
open System.Diagnostics
open System.IO.Compression
open System.Security.Cryptography
open System.Text.Json.Nodes
open System.Xml.Linq
open System.Net.Http
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open Ranvier.Build

let private env = Environment.GetEnvironmentVariable

let private full (path: string) =
    Path.GetFullPath path

let private dotnet args =
    Cmd.exec "dotnet" args

let private release = [ "-c"; "Release" ]
let private counter = "examples/Ranvier.NativeCounter"
let private backend = "tests/Ranvier.View.WebCore.Tests"
let private testDll = "Ranvier.View.WebCore.Tests.dll"
let private smoke = "Ranvier.View.WebCore.AotSmoke"

let private nativeDir path =
    "-p:RanvierWebCoreNativeDir=" + path

let private startInfo (invocation: Cmd) =
    let info = ProcessStartInfo (invocation.Executable, UseShellExecute = false)

    for arg in invocation.Args do
        info.ArgumentList.Add arg

    match invocation.WorkDir with
    | ValueSome directory -> info.WorkingDirectory <- directory
    | ValueNone -> ()

    info

let private finish (child: Process) =
    child.WaitForExit ()

    if child.ExitCode <> 0 then
        Environment.Exit child.ExitCode

let private coreGit args =
    let info =
        startInfo (
            Cmd.exec "git" args
            |> Cmd.workdir (full ".ci/ranvier")
        )

    info.RedirectStandardOutput <- true
    use child = Process.Start info
    let output = child.StandardOutput.ReadToEnd ()
    finish child
    output

let private execute invocation =
    proc {
        use child = Process.Start (startInfo invocation)
        finish child
    }

let private logOutput invocation path =
    proc {
        let info = startInfo invocation
        info.RedirectStandardOutput <- true
        use log = File.Create (path)
        use child = Process.Start (info)
        use stdout = Console.OpenStandardOutput ()
        let source = child.StandardOutput.BaseStream
        let buffer = Array.zeroCreate<byte> 8192
        let mutable count = source.Read (buffer)

        while count > 0 do
            stdout.Write (buffer, 0, count)
            log.Write (buffer, 0, count)
            count <- source.Read (buffer)

        finish child
    }

let private publishedCounter () =
    let directory = full "artifacts/published-native/aot/Counter"

    let info =
        ProcessStartInfo (
            Path.Combine (directory, "Ranvier.NativeCounter.exe"),
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Normal,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    let stdout, stderr =
        Path.Combine (directory, "counter.stdout.log"), Path.Combine (directory, "counter.stderr.log")

    use child = Process.Start (info)

    let capture (source: Stream) path =
        task {
            use target = File.Create (path)
            do! source.CopyToAsync (target)
        }

    let output = capture child.StandardOutput.BaseStream stdout
    let errors = capture child.StandardError.BaseStream stderr
    System.Threading.Tasks.Task.WaitAll (output, errors)

    for path in [ stdout; stderr ] do
        File.ReadLines (path)
        |> Seq.iter Console.WriteLine

    finish child

let private packageManifest () =
    let directory = "artifacts/core-feed"

    let expected =
        set
            [
                "Ranvier.Dom"
                "Fable.Ranvier.Dom"
                "Ranvier.Dom.Traced"
                "Fable.Ranvier.Dom.Traced"
            ]

    let version =
        XDocument.Load("Directory.Build.props").Descendants(XName.Get "RanvierDomVersion")
        |> Seq.head
        |> _.Value

    let packages = JsonArray ()
    let mutable ids = Set.empty

    let order =
        if OperatingSystem.IsWindows () then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    for path in
        Directory.GetFiles (directory, "*.nupkg")
        |> Array.sortWith (fun a b -> order.Compare (a, b)) do
        use archive = ZipFile.OpenRead (path)

        let specs =
            archive.Entries
            |> Seq.filter (fun e -> e.FullName.EndsWith (".nuspec", StringComparison.Ordinal))
            |> Seq.toList

        if specs.Length <> 1 then
            invalidOp "Expected one dependency nuspec"

        use stream = specs.Head.Open ()
        let spec = XDocument.Load (stream)

        let value key =
            spec.Descendants ()
            |> Seq.filter (fun e -> e.Name.LocalName = key)
            |> Seq.last
            |> _.Value

        let id = value "id"

        if
            not (expected.Contains id)
            || value "version" <> version
        then
            invalidOp "Unexpected private dependency package identity"

        use file = File.OpenRead (path)
        let row = JsonObject ()
        row["id"] <- JsonValue.Create (id)
        row["version"] <- JsonValue.Create (version)
        row["file"] <- JsonValue.Create (Path.GetFileName (path))
        row["sha256"] <- JsonValue.Create (Convert.ToHexStringLower (SHA256.HashData (file)))
        packages.Add (row)
        ids <- Set.add id ids

    if packages.Count <> 4 || ids <> expected then
        invalidOp "The four-package private DOM closure is incomplete"

    let manifest = JsonObject ()
    manifest["source"] <- JsonValue.Create (env "CORE_COMMIT")
    manifest["publicQualification"] <- JsonValue.Create (false)
    manifest["packages"] <- packages

    use output = File.Create (Path.Combine (directory, "manifest.json"))
    use writer = new Utf8JsonWriter (output, JsonWriterOptions (Indented = true))
    manifest.WriteTo writer

let private run name (make: unit -> Cmd list) =
    command name {
        stage name {
            for invocation in make () do
                execute invocation
        }
    }

let private analyzerPack host bootstrap input =
    let project, property =
        if host then
            "tools/Ranvier.Analyzers.Host/Ranvier.Analyzers.Host.csproj", "RanvierPatchedCompilerPath"
        else
            "tools/Ranvier.Analyzers/Ranvier.Analyzers.fsproj", "RestoreConfigFile"

    let feed =
        if bootstrap then
            "artifacts/analyzer-bootstrap/feed"
        else
            "artifacts/feed"

    dotnet (
        [ "pack"; project ]
        @ release
        @ [ "--nologo"; "-o"; feed; "-p:" + property + "=" + full input ]
        @ (if bootstrap then
               [ "-p:RepositoryCommit=" + env "GITHUB_SHA" ]
           else
               [])
    )

let private analyzer name host =
    command name {
        stage name {
            let! input = Arg.string "INPUT"
            and! bootstrap = Opt.flag "--bootstrap"
            analyzerPack host bootstrap input |> execute
        }
    }

let private publishNative rid =
    [
        for project, output, options in
            [
                "tests/" + smoke, "smoke", []
                counter, "counter", []
                "tests/NativeApi.Conformance/Native.fsproj", "api", [ "-f"; "net10.0" ]
            ] ->
            dotnet (
                [ "publish"; project ]
                @ options
                @ release
                @ [ "-r"; rid ]
                @ (if output = "api" then [ "-p:PublishAot=true" ] else [])
                @ [ "-o"; "artifacts/native-aot/" + output ]
            )
    ]

let private gpu action =
    let props =
        [
            "-p:RanvierWebCoreNativeVersion="
            + env "GPU_RUNTIME_VERSION"
            nativeDir (env "GITHUB_WORKSPACE" + "/artifacts/gpu-runtime")
        ]

    let rid = [ "-r"; "win-x64" ]

    match action with
    | "restore" ->
        dotnet (
            [ action; counter ]
            @ rid
            @ [
                "--source"
                env "GPU_RUNTIME_SOURCE"
                "--source"
                "https://api.nuget.org/v3/index.json"
            ]
            @ props
        )
    | "build" ->
        dotnet (
            [ action; counter ]
            @ release
            @ rid
            @ [ "--no-restore" ]
            @ props
        )
    | "publish" ->
        dotnet (
            [ action; counter ]
            @ release
            @ rid
            @ [ "--no-restore"; "-o"; "artifacts/native-aot/gpu-counter" ]
            @ props
        )
    | _ -> invalidArg "action" "Choose restore, build or publish."

let private metal action =
    let temp = env "RUNNER_TEMP"
    let props = [ "-p:RanvierTrace=" + env "TRACE"; nativeDir (temp + "/gpu") ]
    let dll = temp + "/tests/" + testDll

    match action with
    | "build" ->
        dotnet (
            [ "build"; backend ]
            @ release
            @ props
            @ [ "-o"; temp + "/tests" ]
        )
    | "summary" -> dotnet [ dll; "--summary" ]
    | "transport" -> dotnet [ dll; "--filter-test-list"; "IOSurface transport" ]
    | "publish" ->
        dotnet (
            [ "publish"; "tests/Ranvier.View.WebCore.AotIOSurface" ]
            @ release
            @ [ "-r"; "osx-arm64" ]
            @ props
            @ [ "-o"; temp + "/aot" ]
        )
    | _ -> invalidArg "action" "Choose build, summary, transport or publish."

let private fixture action name =
    let rid =
        match name with
        | "Smoke"
        | "Counter" -> "win-x64"
        | "IOSurface" -> "osx-arm64"
        | _ -> invalidArg "fixture" "Choose Smoke, Counter or IOSurface."

    let project = $"tests/native-packages/{name}/{name}.fsproj"

    match action with
    | "restore" ->
        dotnet
            [
                action
                project
                "--configfile"
                "tests/native-packages/NuGet.Config"
                "-r"
                rid
            ]
    | "build"
    | "publish" ->
        let mode = if action = "build" then "jit" else "aot"

        dotnet (
            [ action; project ]
            @ release
            @ [ "-r"; rid; "--no-restore"; "-o"; $"artifacts/published-native/{mode}/{name}" ]
        )
    | _ -> invalidArg "action" "Choose restore, build or publish."

let private responsivenessBuild project output property =
    dotnet (
        [ "build"; project ]
        @ release
        @ [ property; "-o"; "artifacts/" + output ]
    )

let private verifySamples () =
    for scenario in [ "typing"; "ime" ] do
        let path = $"artifacts/qualification/{scenario}-1.json"
        use doc = JsonDocument.Parse (File.ReadAllText path)
        let sample = doc.RootElement

        if
            sample.GetProperty("nativeAbi").GetInt64() < 69L
            || not (sample.GetProperty("gpuPipelineSupported").GetBoolean())
            || not (sample.GetProperty("imeWindowSupported").GetBoolean())
            || sample.GetProperty("gpuFrames").GetInt64() <= 0L
            || sample.GetProperty("cpuFrames").GetInt64() <> 0L
        then
            invalidOp (
                "Invalid GPU qualification sample: "
                + sample.GetRawText ()
            )

let internal waitForIndex fetch pause =
    let view, sdl = env "VIEW_VERSION", env "SDL_VERSION"

    let mutable pending =
        set
            [
                "ranvier.view.webcore", view
                "ranvier.view.webcore.traced", view
                "ranvier.view.webcore.sdl", sdl
                "ranvier.view.webcore.sdl.traced", sdl
            ]

    let mutable listed = Set.empty

    let dependency =
        Regex ("""<dependency\s+id="(Ranvier\.[^"]+)"\s+version="\[?([^",\]]+)""")

    let mutable attempt = 0

    while attempt < 40 && not pending.IsEmpty do
        attempt <- attempt + 1
        let mutable progress = true

        while progress do
            progress <- false

            for id, version in pending do
                match fetch id version with
                | None -> ()
                | Some (spec: string) ->
                    Console.WriteLine ("listed: " + id + " " + version)
                    progress <- true
                    listed <- Set.add (id, version) listed
                    pending <- Set.remove (id, version) pending

                    for m in dependency.Matches spec do
                        let row =
                            m.Groups[1].Value.ToLowerInvariant(),
                            (m.Groups[2].Value.ToLowerInvariant().Split('+')
                             |> Array.head)

                        if not (Set.contains row listed) then
                            pending <- Set.add row pending

        if pending.IsEmpty then
            Console.WriteLine ("Indexed after " + string attempt + " checks")
        else
            pending
            |> Seq.map (fun (id, v) -> id + " " + v)
            |> String.concat ", "
            |> (fun names -> Console.WriteLine ("waiting for " + names))

            pause ()

    if not pending.IsEmpty then
        invalidOp "NuGet did not index the packages in time"

let private index () =
    use client = new HttpClient (Timeout = TimeSpan.FromSeconds 30.)

    let fetch id version =
        try
            Some (client.GetStringAsync($"https://api.nuget.org/v3-flatcontainer/{id}/{version}/{id}.nuspec").GetAwaiter().GetResult())
        with
        | :? HttpRequestException
        | :? OperationCanceledException -> None

    waitForIndex fetch (fun () -> Thread.Sleep 60000)

let commands =
    command "ci-tools" {
        command "core-manifest" { stage "record private DOM identities" { proc { packageManifest () } } }

        run "download-runtime" (fun () ->
            [
                Cmd.exec
                    "gh"
                    [
                        "run"
                        "download"
                        env "NATIVE_RUN"
                        "--repo"
                        "ranvier-org/Ranvier.WebCore.NET"
                        "--name"
                        "package-" + env "RID" + "-gpu"
                        "--dir"
                        "artifacts/packages"
                    ]
            ])

        for folder, binary in
            [
                "smoke", smoke
                "api", "Native"
                "counter", "Ranvier.NativeCounter"
                "gpu-counter", "Ranvier.NativeCounter"
            ] do
            run ("aot-" + folder) (fun () ->
                let suffix = if OperatingSystem.IsWindows () then ".exe" else ""

                [
                    Cmd.exec
                        (full (
                            "artifacts/native-aot/"
                            + folder
                            + "/"
                            + binary
                            + suffix
                        ))
                        []
                ])

        command "fixture-aot" {
            stage "run published smoke and counter" {
                execute (
                    Cmd.exec
                        (full (
                            "artifacts/published-native/aot/Smoke/"
                            + smoke
                            + ".exe"
                        ))
                        []
                )

                proc { publishedCounter () }
            }
        }

        analyzer "pack-host" true
        analyzer "pack-analyzers" false

        command "pack-core" {
            stage "pack traced and normal DOM dependencies" {
                let! commit = Arg.string "COMMIT"

                proc {
                    if not (String.Equals ((coreGit [ "rev-parse"; "HEAD" ]).Trim(), commit, StringComparison.OrdinalIgnoreCase)) then
                        invalidOp "Unexpected Core source revision"
                }

                for traced in [ "false"; "true" ] do
                    for project in [ "Ranvier.Dom"; "Fable.Ranvier.Dom" ] do
                        dotnet (
                            [ "pack"; $"src/{project}/{project}.fsproj" ]
                            @ release
                            @ [
                                "--nologo"
                                "-p:RanvierTrace=" + traced
                                "--artifacts-path"
                                full ("artifacts/core-build-" + traced)
                                "-o"
                                full "artifacts/core-feed"
                            ]
                        )
                        |> Cmd.workdir (full ".ci/ranvier")
                        |> execute

                proc {
                    if
                        (coreGit [ "status"; "--porcelain"; "--untracked-files=no" ]).TrimEnd()
                        <> ""
                    then
                        invalidOp "Core packing changed tracked source files"
                }
            }
        }

        run "provider-build" (fun () ->
            [
                dotnet (
                    [ "build"; "tools/Ranvier.Analyzers.Tests/Ranvier.Analyzers.Tests.fsproj" ]
                    @ release
                    @ [ "--nologo"; "-v"; "q" ]
                )
            ])

        run "sdk-info" (fun () -> [ dotnet [ "--info" ] ])
        run "backend-test" (fun () -> [ dotnet ([ "test"; backend ] @ release) ])

        run "hmr-test" (fun () ->
            [
                dotnet (
                    [ "test"; "tests/Ranvier.View.WebCore.Hmr.Tests" ]
                    @ release
                )
            ])

        run "backend-run" (fun () -> [ dotnet ([ "run"; "--project"; backend ] @ release) ])

        run "generator-build" (fun () ->
            [
                dotnet (
                    [ "build"; "tools/Ranvier.View.WebCore.Generate" ]
                    @ release
                )
            ])

        run "counter-build" (fun () -> [ dotnet ([ "build"; counter ] @ release) ])

        run "counter-run" (fun () ->
            [
                dotnet (
                    [ "run"; "--project"; counter ]
                    @ release
                    @ [ "--no-build" ]
                )
            ])

        command "publish-native" {
            stage "publish smoke, counter and conformance" {
                let! rid = Arg.string "RID"

                for invocation in publishNative rid do
                    execute invocation
            }
        }

        run "gpu-run" (fun () ->
            [
                dotnet
                    [
                        counter
                        + "/bin/Release/net10.0/win-x64/Ranvier.NativeCounter.dll"
                    ]
            ])

        for action in [ "restore"; "build"; "publish" ] do
            run ("gpu-" + action) (fun () -> [ gpu action ])

            command ("fixture-" + action) {
                stage action {
                    let! name = Arg.string "FIXTURE"
                    fixture action name |> execute
                }
            }

        for action in [ "build"; "summary"; "publish" ] do
            run ("metal-" + action) (fun () -> [ metal action ])

        run "user-timing" (fun () ->
            [
                dotnet
                    [
                        "fickl"
                        "tests/UserTiming/Browser.fsproj"
                        "--outDir"
                        "tests/UserTiming/generated"
                        "--extension"
                        ".js"
                        "--configuration"
                        "Release"
                    ]
                Cmd.exec "node" [ "tests/UserTiming/browser.mjs" ]
            ])

        run "fixture-jit" (fun () ->
            [
                dotnet
                    [
                        "artifacts/published-native/jit/Smoke/"
                        + smoke
                        + ".dll"
                    ]
                dotnet [ "artifacts/published-native/jit/Counter/Ranvier.NativeCounter.dll" ]
            ])

        command "wait-for-index" { stage "wait for NuGet dependency closure" { proc { index () } } }

        run "responsiveness-build" (fun () ->
            let native = nativeDir (full "artifacts/native")

            [
                responsivenessBuild backend "tests" native
                responsivenessBuild "tests/Responsiveness" "fixture" native
                responsivenessBuild "tests/SnapshotPerformance" "snapshot-baseline" "-p:BaselineManaged=true"
                responsivenessBuild "tests/SnapshotPerformance" "snapshot-candidate" native
            ])

        run "responsiveness-baseline" (fun () ->
            [
                responsivenessBuild "artifacts/baseline-source/tests/Responsiveness" "baseline-fixture" (nativeDir (full "artifacts/native"))
            ])

        command "portable-tests" {
            stage "portable GPU readiness" {
                logOutput
                    (dotnet
                        [
                            "artifacts/tests/" + testDll
                            "--filter"
                            "portable GPU readiness"
                            "--summary"
                        ])
                    "artifacts/portable.log"
            }
        }

        command "integration-tests" {
            stage "integration" { logOutput (dotnet [ "artifacts/tests/" + testDll; "--summary" ]) "artifacts/integration.log" }
        }

        command "metal-transport" { stage "IOSurface transport" { logOutput (metal "transport") (env "RUNNER_TEMP" + "/iosurface.log") } }

        for name, executable, log in
            [
                "metal-aot",
                (fun () ->
                    env "RUNNER_TEMP"
                    + "/aot/Ranvier.View.WebCore.Tests"),
                (fun () -> env "RUNNER_TEMP" + "/aot.log")
                "fixture-iosurface",
                (fun () -> full "artifacts/published-native/aot/IOSurface/Ranvier.View.WebCore.Tests"),
                (fun () -> "artifacts/published-native/aot/IOSurface/iosurface.log")
            ] do
            command name { stage name { logOutput (Cmd.exec (executable ()) []) (log ()) } }

        run "responsiveness-traces" (fun () ->
            [
                for scenario in [ "typing"; "ime" ] ->
                    dotnet
                        [
                            "artifacts/fixture/Responsiveness.dll"
                            "--scenario"
                            scenario
                            "--seconds"
                            "5"
                            "--repetitions"
                            "1"
                            "--lines"
                            "1000000"
                            "--bounded-ime"
                            "--gpu-pipeline"
                            "--output"
                            "artifacts/qualification"
                        ]
            ])

        command "verify-samples" { stage "verify GPU samples" { proc { verifySamples () } } }
    }
