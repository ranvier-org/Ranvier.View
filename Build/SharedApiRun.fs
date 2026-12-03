module Ranvier.View.Build.SharedApiRun

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Ranvier.Build
open AnalyzerQualification
open SharedApi

let private official = "https://api.nuget.org/v3/index.json"
let private fixtures = "tests/NativeApi.Conformance/"

let private field (j: JsonNode) (k: string) =
    j[k].GetValue<string>()

let internal environment output traced =
    [
        "NUGET_PACKAGES", Path.Combine (output, "packages")
        "NUGET_HTTP_CACHE_PATH", Path.Combine (output, "http-cache")
        "NATIVE_API_BROWSER_PACKAGE", Path.Combine (output, "package.json")
        "FICKL_SERVER", "0"
        "DOTNET_CLI_USE_MSBUILD_SERVER", "0"
        "MSBUILDDISABLENODEREUSE", "1"
        "COHORT_EXPECT_TRACE", (if traced then "true" else "false")
        if OperatingSystem.IsWindows () then
            "OS", "Windows_NT"
    ]

let internal runLogged cwd env (seconds: int) (stop: CancellationToken) (steps: JsonArray) label executable args raw =
    check (seconds > 0 && seconds <= Int32.MaxValue / 1000) "Specify a positive per-command deadline."
    let log = Path.Combine (cwd, label + ".log")

    let receipt =
        obj
            [
                "label", str label
                "command", strings (executable :: args)
                "log", str log
                "timeout_seconds", number seconds
            ]

    steps.Add receipt
    let timer = Stopwatch.StartNew ()
    let mutable status = "failed"

    try
        try
            let cmd, argv =
                if
                    OperatingSystem.IsWindows ()
                    && (executable = "npm" || executable = "npx")
                then
                    "cmd.exe", [ "/d"; "/c"; executable + ".cmd" ] @ args
                else
                    executable, args

            let info =
                ProcessStartInfo (cmd, WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

            for arg in argv do
                info.ArgumentList.Add arg

            for k, v in env do
                info.Environment[k] <- v

            use proc = new Process (StartInfo = info)

            let run () =
                use logStream =
                    new FileStream (log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)

                use errors =
                    if raw then
                        new FileStream (log + ".stderr.log", FileMode.Create, FileAccess.Write, FileShare.ReadWrite)
                    else
                        null

                if raw then
                    receipt["stderr_log"] <- str (log + ".stderr.log")

                use logLines =
                    if raw then
                        null
                    else
                        new StreamWriter (logStream, UTF8Encoding (false), 1024, true, AutoFlush = true)

                if not raw then
                    let line (e: DataReceivedEventArgs) =
                        if not (isNull e.Data) then
                            lock logLines (fun () -> logLines.WriteLine (e.Data))

                    proc.OutputDataReceived.Add line
                    proc.ErrorDataReceived.Add line

                stop.ThrowIfCancellationRequested ()
                check (proc.Start ()) ("Could not start " + cmd)
                receipt["pid"] <- number proc.Id
                use timeout = new CancellationTokenSource (TimeSpan.FromSeconds (float seconds))
                use linked = CancellationTokenSource.CreateLinkedTokenSource (stop, timeout.Token)

                try
                    let streams =
                        if raw then
                            Task.WhenAll (proc.StandardOutput.BaseStream.CopyToAsync (logStream), proc.StandardError.BaseStream.CopyToAsync (errors))
                        else
                            proc.BeginOutputReadLine ()
                            proc.BeginErrorReadLine ()
                            Task.CompletedTask

                    Task.WhenAll(proc.WaitForExitAsync (linked.Token), streams).WaitAsync(linked.Token).GetAwaiter().GetResult()
                    receipt["exit_code"] <- number proc.ExitCode
                    check (proc.ExitCode = 0) ("Command failed. See " + log)
                with error ->
                    let interrupted = stop.IsCancellationRequested
                    let expired = timeout.IsCancellationRequested

                    if interrupted || expired then
                        status <- if interrupted then "interrupted" else "timed_out"

                        receipt[(if interrupted then
                                     "interruption_reason"
                                 else
                                     "timeout_reason")] <-
                            str (
                                if interrupted then
                                    error.Message
                                else
                                    "Exceeded the "
                                    + seconds.ToString (Globalization.CultureInfo.InvariantCulture)
                                    + "-second per-command deadline."
                            )

                    if not proc.HasExited then
                        try
                            proc.Kill (true)
                            check (proc.WaitForExit (10000)) "Owned process tree did not exit."
                        with cleanup ->
                            receipt["process_tree_termination_error"] <- str cleanup.Message

                            if not proc.HasExited then
                                proc.Kill ()

                    if proc.HasExited then
                        receipt["exit_code"] <- number proc.ExitCode

                    reraise ()

            run ()
            status <- "passed"
            File.ReadAllBytes log
        with e ->
            receipt["failure_reason"] <- str e.Message
            reraise ()
    finally
        receipt["duration_seconds"] <- JsonValue.Create timer.Elapsed.TotalSeconds
        receipt["status"] <- str status

let internal executeNative run verify project filename variant profile =
    run "build" "dotnet" [ "build"; project; "-c"; "Release"; "--no-restore" ]
    |> ignore

    verify (filename "bin/Release/net10.0/win-x64")

    verifyAssertions (run "jit" "dotnet" [ "run"; "--project"; project; "-c"; "Release"; "--no-build"; "--no-restore" ]) "native" variant profile

    let dir = filename "published-aot"

    let log =
        run "publish" "dotnet" [ "publish"; project; "-c"; "Release"; "--no-restore"; "-o"; dir ]

    verify dir
    let exe = Path.Combine (dir, "OfficialViewConsumer.exe")
    let receipt = verifyAot log exe
    verifyAssertions (run "aot" exe []) "native" variant profile
    receipt

let private execute root (profile: JsonNode) target variant output seconds stop =
    let suffix = if variant = "traced" then ".Traced" else ""
    let native = target = "native"
    let env = environment output (variant = "traced")
    let sourceHashes, steps = JsonObject (), JsonArray ()

    let evidence =
        obj
            [
                "profile", profile
                "variant", str variant
                "target", str target
                "sources", sourceHashes
                "steps", steps
            ]

    let run label exe args =
        let text =
            Encoding.UTF8.GetString (runLogged output env seconds stop steps label exe args false)

        Console.Write (text)
        text

    let commit = field profile "source_commit"

    let source path =
        let label =
            "source-"
            + (hash (Encoding.UTF8.GetBytes (path: string))).Substring(0, 12)

        let content =
            runLogged output env seconds stop steps label "git" [ "-C"; root; "show"; commit + ":" + path ] true

        sourceHashes[path] <- str (hash content)
        content

    let fromBytes (data: byte[]) =
        use stream = new MemoryStream (data)
        XDocument.Load stream

    let filename path =
        Path.Combine (output, path)

    try
        let config = filename "NuGet.Config"

        File.WriteAllText (
            config,
            "<configuration><packageSources><clear/><add key=\"official\" value=\""
            + official
            + "\"/></packageSources><packageSourceMapping><clear/><packageSource key=\"official\"><package pattern=\"*\"/></packageSource></packageSourceMapping></configuration>"
        )

        File.WriteAllBytes (filename "global.json", source "global.json")

        let projectXml =
            fromBytes (
                source (
                    fixtures
                    + (if native then "Native.fsproj" else "Browser.fsproj")
                )
            )

        let compiled = sources projectXml

        let content =
            contents (
                if native then
                    projectXml
                else
                    fromBytes (source (fixtures + "Native.fsproj"))
            )

        for path, name in compiled do
            File.WriteAllBytes (filename name, source path)

        for name, _ in content do
            Directory.CreateDirectory (Path.GetDirectoryName (filename name))
            |> ignore

            File.WriteAllBytes (filename name, source (fixtures + name))

        if native then
            File.Copy (Path.Combine (root, "tests/native-packages/SharedTraceProbe.fs"), filename "SharedTraceProbe.fs")
            let runner = filename "Native.fs"
            File.WriteAllText (runner, instrument ((File.ReadAllText runner).Replace("\r\n", "\n")))
            evidence["native_runner_precheck"] <- str "OfficialTraceProbe.verify () before original entry point"

        let clauses =
            [
                if native then
                    yield "<Compile Include=\"SharedTraceProbe.fs\"/>"
                for _, name in compiled do
                    yield "<Compile Include=\"" + name + "\"/>"
                for name, copy in content do
                    yield
                        "<None Include=\""
                        + name
                        + "\" CopyToOutputDirectory=\""
                        + copy
                        + "\" CopyToPublishDirectory=\""
                        + copy
                        + "\"/>"
                yield! packageItems profile target suffix
            ]

        let project = filename "Consumer.fsproj"

        let props =
            if native then
                "<OutputType>Exe</OutputType><RuntimeIdentifier>win-x64</RuntimeIdentifier><PublishAot>true</PublishAot>"
            else
                ""

        let name = if native then "OfficialViewConsumer" else "Browser"

        File.WriteAllText (
            project,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>"
            + name
            + "</AssemblyName><GenerateDocumentationFile>false</GenerateDocumentationFile><DefineConstants>"
            + (if variant = "traced" then "RANVIER_TRACE" else "")
            + "</DefineConstants>"
            + props
            + "</PropertyGroup><ItemGroup>"
            + String.concat "\n" clauses
            + "</ItemGroup></Project>"
        )

        run "restore" "dotnet" [ "restore"; project; "--configfile"; config ]
        |> ignore

        let assets = filename "obj/project.assets.json"
        verifyRestore output variant suffix target commit (NativePackages.read assets)

        if native then
            let verify directory =
                let label = "payload-" + Path.GetFileName (directory: string)
                let log = filename (label + ".log")
                let step = obj [ "label", str label; "log", str log; "status", str "failed" ]
                steps.Add step
                let timer = Stopwatch.StartNew ()

                try
                    try
                        let report =
                            NativePackages.verify
                                assets
                                directory
                                (field profile "native_version")
                                ("Ranvier.View.WebCore" + suffix)
                                (field profile "backend_version")
                                "slim"
                                (profile["native_abi"].GetValue<int>())
                                "win-x64"

                        File.WriteAllText (log, report.ToJsonString ())
                        step["status"] <- str "passed"
                    with e ->
                        step["failure_reason"] <- str e.Message
                        File.WriteAllText (log, e.Message)
                        reraise ()
                finally
                    step["duration_seconds"] <- JsonValue.Create timer.Elapsed.TotalSeconds

            evidence["native_aot"] <- executeNative run verify project filename variant profile
        else
            let tools = JsonNode.Parse (ReadOnlySpan<byte>(source ".config/dotnet-tools.json"))
            let fickl = (tools["tools"]["fickl"]).DeepClone()
            tools["tools"] <- obj [ "fickl", fickl ]

            Directory.CreateDirectory (filename ".config")
            |> ignore

            File.WriteAllText (filename ".config/dotnet-tools.json", tools.ToJsonString ())

            run "tools" "dotnet" [ "tool"; "restore"; "--configfile"; config ]
            |> ignore

            browserRuntime source output
            run "npm" "npm" [ "ci" ] |> ignore

            run "chromium-install" "npx" [ "playwright"; "install"; "chromium" ]
            |> ignore

            let args =
                [
                    "fickl"
                    project
                    "--outDir"
                    filename "generated"
                    "--configuration"
                    "Release"
                    "--extension"
                    ".js"
                    "--noRestore"
                    "--noPackageCache"
                    if suffix <> "" then
                        "--define"

                        "RANVIER_TRACE"
                ]

            run "fable" "dotnet" args |> ignore
            verifyAssertions (run "browser" "node" [ filename "browser.mjs" ]) target variant profile

        evidence["passed"] <- flag true

        Console.WriteLine (
            "OFFICIAL_SHARED_API PASS "
            + variant
            + " "
            + target
            + " assertions="
            + (counts profile target).ToString()
        )
    finally
        File.WriteAllText (filename "evidence.json", evidence.ToJsonString ())

let commandFor root =
    command "check-published-shared-api" {
        description "Execute pinned shared fixtures against official normal or traced packages"

        stage "qualify the released shared API" {
            let! args =
                [ "--profile"; "--output"; "--target"; "--variant" ]
                |> Input.traverse (fun k ->
                    Opt.string k
                    |> Opt.required
                    |> Input.map (fun v -> k, v))
                |> Input.map Map.ofList

            and! seconds =
                Opt.int "--command-timeout-seconds"
                |> Opt.def 1200

            Proc.ofAsync (
                async {
                    let profile = NativePackages.read args["--profile"]
                    validate profile
                    let target, variant = args["--target"], args["--variant"]
                    let output = physicalPath args["--output"]
                    check (seconds > 0 && seconds <= Int32.MaxValue / 1000) "Specify a positive per-command deadline."

                    check
                        (List.contains target [ "native"; "browser" ]
                         && List.contains variant [ "normal"; "traced" ])
                        "Unknown published fixture target or variant."

                    check
                        (target <> "native"
                         || (OperatingSystem.IsWindows ()
                             && RuntimeInformation.OSArchitecture = Architecture.X64))
                        "Native qualification requires Windows x64."

                    check
                        (not (
                            inside root output
                            || File.Exists output
                            || Directory.Exists output
                        ))
                        "The output directory must be new and outside the repository."

                    Directory.CreateDirectory output |> ignore
                    use stop = new CancellationTokenSource ()

                    let cancel =
                        ConsoleCancelEventHandler (fun _ e ->
                            e.Cancel <- true
                            stop.Cancel ())

                    Console.CancelKeyPress.AddHandler cancel

                    try
                        use term =
                            if OperatingSystem.IsWindows () then
                                null
                            else
                                PosixSignalRegistration.Create (
                                    PosixSignal.SIGTERM,
                                    fun ctx ->
                                        ctx.Cancel <- true
                                        stop.Cancel ()
                                )

                        execute root profile target variant output seconds stop.Token
                    finally
                        Console.CancelKeyPress.RemoveHandler cancel
                }
            )
        }
    }
