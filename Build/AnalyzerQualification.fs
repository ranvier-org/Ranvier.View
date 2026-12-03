module Ranvier.View.Build.AnalyzerQualification

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Ranvier.Build

[<Literal>]
let EXPECTED_TESTS = 275

let internal check condition message =
    if not condition then
        invalidOp message

let internal digest path =
    use stream = File.OpenRead path
    Convert.ToHexStringLower (SHA256.HashData stream)

let internal str (value: string) : JsonNode =
    JsonValue.Create value

let internal number (value: int) : JsonNode =
    JsonValue.Create value

let internal flag (value: bool) : JsonNode =
    JsonValue.Create value

let private real (value: float) : JsonNode =
    JsonValue.Create value

let internal obj (fields: (string * JsonNode) list) =
    let value = JsonObject ()

    for key, item in fields do
        value.Add (key, item)

    value

let internal strings values =
    let array = JsonArray ()

    for value in values do
        array.Add (str value)

    array

let internal physicalPath (path: string) =
    let rec resolve (full: string) =
        let parent = Path.GetDirectoryName full

        if String.IsNullOrEmpty parent then
            full
        else
            let resolved = Path.Combine (resolve parent, Path.GetFileName full)

            let entry: FileSystemInfo =
                if Directory.Exists resolved then
                    DirectoryInfo resolved
                else
                    FileInfo resolved

            if isNull entry.LinkTarget then
                resolved
            else
                entry.ResolveLinkTarget(true).FullName

    resolve (Path.GetFullPath path)

let internal inside parent path =
    let relative = Path.GetRelativePath (physicalPath parent, physicalPath path)

    relative <> ".."
    && not (
        Path.IsPathRooted relative
        || relative.StartsWith (".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal)
    )

let internal expecto text =
    let clean = Regex.Replace(text, @"\x1b\[[0-?]*[ -/]*[@-~]", "").Replace("\r", "")

    let matches =
        Regex.Matches (
            clean,
            @"EXPECTO!\s*(\d+)\s+tests?\s+run\b.*?(\d+)\s+passed,\s*(\d+)\s+ignored,\s*(\d+)\s+failed,\s*(\d+)\s+errored",
            RegexOptions.IgnoreCase
            ||| RegexOptions.Singleline
        )

    check (matches.Count = 1) "Expected exactly one Expecto summary."

    [ "run"; "passed"; "ignored"; "failed"; "errored" ]
    |> List.mapi (fun i key -> key, number (Int32.Parse (matches[0].Groups[i + 1].Value, CultureInfo.InvariantCulture)))
    |> obj

let private fullRun (summary: JsonObject) =
    for key, expected in
        [
            "run", EXPECTED_TESTS
            "passed", EXPECTED_TESTS
            "ignored", 0
            "failed", 0
            "errored", 0
        ] do
        check (summary[key].GetValue<int>() = expected) $"Unexpected Expecto {key} count."

let internal receipt provenance expected project =
    let files = Directory.GetFiles (provenance, "provider-*.json")
    check (files.Length = 1) "Expected exactly one fresh provider receipt."
    let item = JsonNode.Parse(File.ReadAllText files[0]).AsObject()

    let field (key: string) =
        item[key].GetValue<string>()

    check
        (String.Equals (field "compilerSha256", expected, StringComparison.OrdinalIgnoreCase)
         && String.Equals (field "expectedCompilerSha256", expected, StringComparison.OrdinalIgnoreCase)
         && item["matches"].GetValue<bool>())
        "Provider compiler identity gate failed."

    check
        (field "compilerVersion" = "43.12.402.0"
         && field "compilerPublicKeyToken" = "")
        "Unexpected compiler assembly identity."

    check (JsonNode.DeepEquals (item["arguments"], strings [ "--sequenced" ])) "Expected the complete sequenced suite."

    check
        (item["gcTotalAvailableMemoryBytes"].GetValue<int64>() = 4L * 1024L * 1024L * 1024L
         && not (item["gcIsServer"].GetValue<bool>())
         && field "gcHeapHardLimitEnvironment" = "0x100000000")
        "Expected the child-only 4 GiB heap limit and workstation GC."

    let compiler = physicalPath (field "compilerPath")

    check
        (inside (Path.Combine (Path.GetDirectoryName (project: string), "bin/Release/net10.0")) compiler
         && String.Equals (Path.GetFileName compiler, "FSharp.Compiler.Service.dll", StringComparison.OrdinalIgnoreCase)
         && digest compiler = expected)
        "Loaded compiler bytes differ from the project's Release output."

    obj [ "path", str files[0]; "sha256", str (digest files[0]); "value", item ]

let private childProcess (command: string list) cwd expected provenance logPath timeout =
    let info =
        ProcessStartInfo (command.Head, WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true)

    for arg in command.Tail do
        info.ArgumentList.Add arg

    let unwanted =
        [
            "DOTNET_GCHeapHardLimit"
            "COMPlus_GCHeapHardLimit"
            "DOTNET_GCHeapHardLimitPercent"
            "COMPlus_GCHeapHardLimitPercent"
            "RanvierAnalyzerHeapHardLimitBytes"
            "RANVIER_ANALYZER_HOST_PROVENANCE_DIR"
            "RestoreConfigFile"
            "RestorePackagesPath"
            "NuGetPackageRoot"
            "NUGET_PACKAGES"
            "NUGET_HTTP_CACHE_PATH"
            "UseLocalRanvier"
            "RanvierRoot"
            "RanvierNativeApiContractRoot"
        ]

    for name in info.Environment.Keys |> Seq.toArray do
        if
            unwanted
            |> List.exists (fun key -> String.Equals (key, name, StringComparison.OrdinalIgnoreCase))
        then
            info.Environment.Remove name |> ignore

    for key, value in
        [
            "DOTNET_GCHeapHardLimit", "0x100000000"
            "DOTNET_CLI_USE_MSBUILD_SERVER", "0"
            "MSBUILDDISABLENODEREUSE", "1"
            "DOTNET_CLI_TELEMETRY_OPTOUT", "1"
            "DOTNET_NOLOGO", "1"
            "RANVIER_ANALYZER_TEST_COMPILER_SHA256", expected
            "RANVIER_ANALYZER_TEST_PROVENANCE_DIR", provenance
        ] do
        info.Environment[key] <- value

    use log = new StreamWriter (logPath: string)
    use proc = new Process (StartInfo = info)

    let append (data: DataReceivedEventArgs) =
        if not (isNull data.Data) then
            lock log (fun () -> log.WriteLine data.Data)

    proc.OutputDataReceived.Add append
    proc.ErrorDataReceived.Add append
    let timer = Stopwatch.StartNew ()
    check (proc.Start ()) "Unable to start the provider test process."

    try
        proc.BeginOutputReadLine ()
        proc.BeginErrorReadLine ()
        let timedOut = not (proc.WaitForExit (int (Math.Ceiling (timeout * 1000.))))

        if timedOut then
            proc.Kill (true)

        proc.WaitForExit ()
        log.Close ()

        obj
            [
                "command", strings command
                "cwd", str cwd
                "exitCode", number proc.ExitCode
                "timedOut", flag timedOut
                "timeoutReason",
                (if timedOut then
                     str "provider process exceeded its deadline"
                 else
                     null)
                "timeoutSeconds", (if timedOut then real timeout else null)
                "durationSeconds", real timer.Elapsed.TotalSeconds
                "logPath", str logPath
                "logSha256", str (digest logPath)
                "processId", number proc.Id
                "treeKill",
                (if timedOut then
                     obj [ "verified", flag proc.HasExited ] :> JsonNode
                 else
                     null)
            ]
    finally
        if not proc.HasExited then
            proc.Kill (true)

let private qualify root dotnet project evidence expected timeout =
    let project, evidence = Path.GetFullPath (project: string), physicalPath evidence
    let expected = (expected: string).ToLowerInvariant()
    check (Regex.IsMatch (expected, @"\A[0-9a-f]{64}\z")) "Expected a complete compiler SHA256."

    check
        (timeout > 0.
         && timeout <= float Int32.MaxValue / 1000.)
        "Invalid provider deadline."

    check (File.Exists project) "The provider test project does not exist."
    check (not (inside root evidence)) "Qualification evidence must be outside the checkout."

    check
        (not (Directory.Exists evidence)
         || Directory.GetFileSystemEntries(evidence).Length = 0)
        "Evidence directory must be new or empty."

    let provenance =
        Directory.CreateDirectory(Path.Combine (evidence, "provider-provenance")).FullName

    let log = Path.Combine (evidence, "provider-tests.log")

    let command =
        [
            dotnet
            "run"
            "--project"
            project
            "-c"
            "Release"
            "--no-build"
            "--"
            "--sequenced"
        ]

    let cwd = Path.GetDirectoryName project

    let result =
        obj
            [
                "command", strings command
                "workingDirectory", str cwd
                "expectedCompilerSha256", str expected
                "logPath", str log
            ]

    let failures = ResizeArray<string>()

    let record (key: string) operation =
        try
            operation ()
        with ex ->
            result[key] <- str ex.Message
            failures.Add ex.Message

    let timer = Stopwatch.StartNew ()

    record "processError" (fun () ->
        let proc = childProcess command cwd expected provenance log timeout
        result["process"] <- proc

        for k in [ "exitCode"; "timedOut"; "timeoutReason" ] do
            result[k] <- if isNull proc[k] then null else proc[k].DeepClone()

        check
            (not (proc["timedOut"].GetValue<bool>())
             && proc["exitCode"].GetValue<int>() = 0)
            "Provider timed out or exited unsuccessfully.")

    record "expectoError" (fun () ->
        let summary = expecto (File.ReadAllText log)
        result["expecto"] <- summary
        fullRun summary)

    record "providerReceiptError" (fun () -> result["providerReceipt"] <- receipt provenance expected project)
    result["logSha256"] <- if File.Exists log then str (digest log) else null
    result["durationSeconds"] <- real timer.Elapsed.TotalSeconds
    result["passed"] <- flag (failures.Count = 0)
    result["failures"] <- strings failures
    let path = Path.Combine (evidence, "provider-qualification.json")
    File.WriteAllText (path, result.ToJsonString () + "\n")
    check (failures.Count = 0) ("Provider qualification failed. See " + path)

let provider root =
    command "analyzer-provider" {
        description "Run the unfiltered provider suite and verify its compiler and GC evidence"

        stage "qualify the analyzer provider" {
            let! settings =
                [
                    "--dotnet", "dotnet"
                    "--project", "tools/Ranvier.Analyzers.Tests/Ranvier.Analyzers.Tests.fsproj"
                    "--evidence-dir", ""
                    "--compiler-sha256", ""
                    "--timeout-seconds", "540"
                    "--validate-retained-log", ""
                ]
                |> Input.traverse (fun (name, fallback) ->
                    Opt.string name
                    |> Opt.def fallback
                    |> Input.map (fun value -> name, value))
                |> Input.map Map.ofList

            let retained = settings["--validate-retained-log"]
            let evidence = settings["--evidence-dir"]

            Proc.ofAsync (
                async {
                    if retained <> "" then
                        let summary = expecto (File.ReadAllText retained)
                        Console.WriteLine (summary.ToJsonString ())
                        fullRun summary
                    else
                        check (evidence <> "") "Specify --evidence-dir outside the checkout."

                        qualify
                            root
                            settings["--dotnet"]
                            settings["--project"]
                            evidence
                            settings["--compiler-sha256"]
                            (Double.Parse (settings["--timeout-seconds"], CultureInfo.InvariantCulture))
                }
            )
        }
    }

let prepareVendor root =
    command "analyzer-prepare-vendor" {
        description "Stage the pinned analyzer CLI and reviewed compiler for the host package"

        stage "stage analyzer host payload" {
            let! packages = Opt.string "--package-root" |> Opt.required
            and! compiler = Opt.string "--compiler" |> Opt.required
            and! output = Opt.string "--output" |> Opt.required

            Proc.ofAsync (
                async {
                    let source = Path.Combine (root, "tools/Ranvier.Analyzers.Host")
                    let manifest = Path.Combine (source, "vendor-spec.json")
                    let spec = JsonNode.Parse (File.ReadAllText manifest)
                    let guard = Path.Combine (source, "compiler.patch")

                    let verify field file =
                        check (digest file = spec[(field: string)].GetValue<string>()) ("File differs from the vendor pin: " + file)

                    verify "sourceGuardSha256" guard
                    verify "compilerSha256" compiler

                    let nupkg =
                        Path.Combine (packages, "fsharp-analyzers/0.41.0/fsharp-analyzers.0.41.0.nupkg")

                    verify "cliPackageSha256" nupkg
                    let output = Directory.CreateDirectory(output).FullName

                    let notices =
                        Directory.CreateDirectory(Path.Combine (output, "vendor-notices")).FullName

                    use zip = ZipFile.OpenRead nupkg
                    let prefix = "tools/net10.0/any/"

                    for item in zip.Entries do
                        if
                            item.Name <> ""
                            && item.FullName.StartsWith (prefix, StringComparison.Ordinal)
                        then
                            let target = Path.Combine (output, item.FullName.Substring (prefix.Length))
                            check (inside output target) "Unexpected analyzer CLI archive path."

                            Directory.CreateDirectory (Path.GetDirectoryName target)
                            |> ignore

                            item.ExtractToFile (target, true)

                    for name in [ "fsharp-analyzers.nuspec"; "README.md" ] do
                        let entry = zip.GetEntry name

                        if not (isNull entry) then
                            entry.ExtractToFile (Path.Combine (notices, name), true)

                    File.Copy (compiler, Path.Combine (output, "FSharp.Compiler.Service.dll"), true)

                    for path in Directory.EnumerateFiles (Path.Combine (source, "licenses")) do
                        File.Copy (path, Path.Combine (notices, Path.GetFileName path), true)

                    File.Copy (guard, Path.Combine (notices, "compiler.patch"), true)
                    File.Copy (manifest, Path.Combine (output, "vendor-manifest.json"), true)
                }
            )
        }
    }
