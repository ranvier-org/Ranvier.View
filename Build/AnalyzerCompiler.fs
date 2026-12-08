module Ranvier.View.Build.AnalyzerCompiler

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading.Tasks
open Ranvier.Build

[<Literal>]
let SDK = "10.0.403"

/// The CI checkout of `ranvier-org/Ranvier.View` that built the reviewed compiler, before the repository's
/// rename to `Ranvier.View.NET`.
let private reviewedCheckout = "/home/runner/work/Ranvier.View/Ranvier.View"

/// Source root of the reviewed compiler build. A Linux build reproduces the reviewed DLL when it builds in
/// this directory inside a Git repository at `reviewedCheckout` that ignores `artifacts/`: the PDB then embeds
/// every compiled source file.
let private reviewedSourceRoot =
    reviewedCheckout
    + "/artifacts/analyzer-compiler/source"

let internal patched =
    Map
        [
            "src/Compiler/Symbols/Exprs.fs", "fdd4a841175a87f2ec4ea4e849a79f333f97fb155af1e76ecde7a9229fe407f2"
            "src/Compiler/Utilities/Caches.fs", "5194d70d7b535e94c38c981d4fe8416d707f7f8886c64ec1816502f38635308e"
            "src/Compiler/Utilities/Caches.fsi", "33cc2a99a3fcb2f8ed5b19dc88f4334d86a72615ea95d73798affbe5b4657a78"
        ]

let private check ok msg =
    if not ok then
        invalidOp msg

let private sha (data: byte[]) =
    Convert.ToHexStringLower (SHA256.HashData data)

let internal gitBlob (data: byte[]) =
    use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA1

    hash.AppendData (
        Encoding.ASCII.GetBytes (
            "blob "
            + data.Length.ToString (CultureInfo.InvariantCulture)
            + "\000"
        )
    )

    hash.AppendData data
    Convert.ToHexStringLower (hash.GetHashAndReset ())

let private safePath root (name: string) =
    check
        (not (
            name.Contains ('\\')
            || name.Contains (':')
            || name.Split ('/') |> Array.contains ".."
            || Path.IsPathRooted name
        ))
        ("Invalid pinned source path: " + name)

    let path = Path.Combine (root, name)
    check (AnalyzerQualification.inside root path) ("Source path escapes its directory: " + name)
    path

let internal patchFiles (text: string) =
    let lines =
        Regex.Matches (text, "[^\n]+\n|\n|[^\n]+$")
        |> Seq.map (fun m -> m.Value)
        |> Seq.toArray

    let header = Regex (@"\A@@ -\d+(?:,(\d+))? \+\d+(?:,(\d+))? @@\n\z")
    let mutable index = 0
    let mutable result = Map.empty

    let next () =
        check (index < lines.Length) "Truncated compiler patch."
        let line = lines[index]
        index <- index + 1
        line

    while index < lines.Length do
        let oldName = next ()
        check (oldName.StartsWith ("--- a/", StringComparison.Ordinal)) "Invalid compiler patch file header."
        let name = oldName.Substring(6).TrimEnd('\n')

        check
            (next () = "+++ b/" + name + "\n"
             && not (Map.containsKey name result))
            "Duplicate or mismatched compiler patch file header."

        let hunks = ResizeArray<string * string>()

        while index < lines.Length
              && not (lines[index].StartsWith("--- a/", StringComparison.Ordinal)) do
            let h = header.Match (next ())
            check h.Success "Invalid compiler patch hunk header."

            let size (i: int) =
                if h.Groups[i].Success then
                    Int32.Parse (h.Groups[i].Value, CultureInfo.InvariantCulture)
                else
                    1

            let before, after = size 1, size 2
            let old, fresh = ResizeArray<string>(), ResizeArray<string>()

            while old.Count < before || fresh.Count < after do
                let line = next ()
                check (line.Length > 0 && " +-".Contains(line[0])) "Truncated compiler patch hunk."

                if line[0] <> '+' then
                    old.Add (line.Substring 1)

                if line[0] <> '-' then
                    fresh.Add (line.Substring 1)

            check (before = old.Count && after = fresh.Count) "Compiler patch hunk body differs from its header counts."
            hunks.Add (String.Concat old, String.Concat fresh)

        result <- Map.add name (List.ofSeq hunks) result

    result

let internal apply source (blobs: JsonObject) patch hash approved =
    check (sha patch = hash) "Compiler patch differs from its reviewed pin."
    let patches = patchFiles (Encoding.UTF8.GetString patch)
    check (Set.ofSeq patches.Keys = Set.ofSeq (Map.keys approved)) "Compiler patch files differ from the reviewed patched sources."

    for KeyValue (name, hunks) in patches do
        let path = safePath source name
        let original = File.ReadAllBytes path

        if sha original <> approved[name] then
            check
                (gitBlob original = blobs[name].GetValue<string>())
                ("Compiler source differs from its original Git blob: "
                 + name)

            let mutable result = Encoding.UTF8.GetString original

            for old, fresh in hunks do
                let offset = result.IndexOf (old, StringComparison.Ordinal)

                check
                    (old <> ""
                     && offset >= 0
                     && result.IndexOf (old, offset + old.Length, StringComparison.Ordinal) < 0)
                    ("Compiler patch context is not unique: " + name)

                result <- result.Remove(offset, old.Length).Insert(offset, fresh)

            let data = Encoding.UTF8.GetBytes result

            check
                (sha data = approved[name])
                ("Patched compiler source differs from its reviewed bytes: "
                 + name)

            File.WriteAllBytes (path, data)

let private fetch source pin (blobs: JsonObject) =
    use http =
        new HttpClient (Timeout = TimeSpan.FromSeconds 60., MaxResponseContentBufferSize = 32L * 1024L * 1024L)

    http.DefaultRequestHeaders.UserAgent.ParseAdd ("Ranvier.Analyzers.Host/1.0")

    Parallel.ForEach (
        blobs,
        ParallelOptions (MaxDegreeOfParallelism = 4),
        fun (entry: Collections.Generic.KeyValuePair<string, JsonNode>) ->
            let name = entry.Key
            let expected = entry.Value.GetValue<string>()
            let path = safePath source name

            if File.Exists path then
                let bytes = File.ReadAllBytes path

                check
                    (gitBlob bytes = expected
                     || (Map.tryFind name patched = Some (sha bytes)))
                    ("Existing source differs from its pin: " + name)
            else
                let url =
                    "https://raw.githubusercontent.com/dotnet/dotnet/"
                    + pin
                    + "/src/fsharp/"
                    + name

                let bytes = http.GetByteArrayAsync(url).GetAwaiter().GetResult()

                check
                    (gitBlob bytes = expected)
                    ("Downloaded source differs from its Git blob: "
                     + name)

                Directory.CreateDirectory (Path.GetDirectoryName path)
                |> ignore

                File.WriteAllBytes (path, bytes)
    )
    |> ignore

let private read path =
    JsonNode.Parse (File.ReadAllText path)

let private save path (item: JsonNode) =
    File.WriteAllText (path, item.ToJsonString () + "\n")

let private sdkPath dotnet =
    use proc =
        new Process (StartInfo = ProcessStartInfo (dotnet, "--list-sdks", UseShellExecute = false, RedirectStandardOutput = true))

    check (proc.Start ()) "Could not list installed SDKs."
    let text = proc.StandardOutput.ReadToEnd ()
    proc.WaitForExit ()
    let target = Regex.Match (text, "(?m)^" + Regex.Escape SDK + @" \[(.+?)\]\r?$")
    check (proc.ExitCode = 0 && target.Success) ("The compiler producer requires .NET SDK " + SDK)
    Path.Combine (target.Groups[1].Value, SDK)

let internal supervise work info timeout killTree (receipt: JsonObject) =
    use log = new StreamWriter (Path.Combine (work, "compiler-build.log"))
    use proc = new Process (StartInfo = info)

    let append (event: DataReceivedEventArgs) =
        if not (isNull event.Data) then
            lock log (fun () -> log.WriteLine event.Data)

    proc.OutputDataReceived.Add append
    proc.ErrorDataReceived.Add append
    check (proc.Start ()) "Could not start the pinned compiler build."

    try
        proc.BeginOutputReadLine ()
        proc.BeginErrorReadLine ()
        check (proc.WaitForExit (timeout: int)) "Compiler build exceeded its deadline."
        proc.WaitForExit ()
        receipt["exit"] <- JsonValue.Create proc.ExitCode

        check
            (proc.ExitCode = 0)
            ("Compiler build failed. See "
             + Path.Combine (work, "compiler-build.log"))
    finally
        if not proc.HasExited then
            try
                killTree proc
                check (proc.WaitForExit (10000)) "Compiler process tree did not exit."
            with e ->
                receipt["processTreeTerminationError"] <- JsonValue.Create e.Message

                if not proc.HasExited then
                    proc.Kill ()
                    proc.WaitForExit (10000) |> ignore

                invalidOp "The compiler process-tree termination failed. Descendant cleanup is unproven."

let private build work source dotnet (spec: JsonNode) (receipt: JsonObject) =
    let sdk = sdkPath dotnet
    let config = Path.Combine (work, "NuGet.Config")

    File.WriteAllText (
        config,
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<configuration><packageSources><clear/><add key=\"official\" value=\"https://api.nuget.org/v3/index.json\" protocolVersion=\"3\"/></packageSources><packageSourceMapping><clear/><packageSource key=\"official\"><package pattern=\"*\"/></packageSource></packageSourceMapping></configuration>\n"
    )

    let info =
        ProcessStartInfo (dotnet, WorkingDirectory = source, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

    let env =
        [
            "MSBuildSDKsPath", Path.Combine (sdk, "Sdks")
            "DOTNET_HOST_PATH", dotnet
            "DOTNET_CLI_USE_MSBUILD_SERVER", "0"
            "MSBUILDDISABLENODEREUSE", "1"
            "DOTNET_GCHeapHardLimit", "100000000"
            "NUGET_PACKAGES", Path.Combine (work, "packages")
            "NUGET_HTTP_CACHE_PATH", Path.Combine (work, "http-cache")
        ]

    for k, v in env do
        info.Environment[k] <- v

    let properties =
        [
            "Configuration=Release"
            "BUILDING_USING_DOTNET=true"
            "DISABLE_ARCADE=true"
            "FSHARPCORE_USE_PACKAGE=true"
            "FSharpCoreShippedPackageVersionValue=10.1.402"
            "SKIP_NETCURRENT_FSC_BUILD=true"
            "EnablePublishReadyToRun=false"
            "IgnoreMibc=true"
            "GenerateDocumentationFile=false"
            "UseSharedCompilation=false"
            "EnableSourceLink=false"
            "RestoreConfigFile=" + config
            "SourceRevisionId="
            + spec["compilerSourceCommit"].GetValue<string>()
            "EnableXlfLocalization=false"
            "UpdateXlfOnBuild=false"
        ]

    let args =
        [
            Path.Combine (sdk, "MSBuild.dll")
            "src/Compiler/FSharp.Compiler.Service.fsproj"
            "-restore"
            "-t:Build"
            "-m:1"
            "-nodeReuse:false"
            "-v:minimal"
        ]
        @ (properties |> List.map (fun s -> "-p:" + s))

    for arg in args do
        info.ArgumentList.Add arg

    let command = JsonArray ()

    for arg in dotnet :: args do
        command.Add (JsonValue.Create arg)

    receipt["command"] <- command
    receipt["sdk"] <- JsonValue.Create SDK
    receipt["restoreConfigSha256"] <- JsonValue.Create (sha (File.ReadAllBytes config))
    receipt["packageCache"] <- JsonValue.Create info.Environment["NUGET_PACKAGES"]
    let timer = Stopwatch.StartNew ()

    try
        supervise work info 540000 (fun proc -> proc.Kill (true)) receipt

        let path =
            Path.Combine (source, "artifacts/bin/FSharp.Compiler.Service/Release/netstandard2.0/FSharp.Compiler.Service.dll")

        let hash = sha (File.ReadAllBytes path)
        receipt["compilerPath"] <- JsonValue.Create path
        receipt["compilerSha256"] <- JsonValue.Create hash
        let matches = hash = spec["compilerSha256"].GetValue<string>()
        receipt["matchesReviewedCompiler"] <- JsonValue.Create matches
        check matches "Fresh compiler output differs from the reviewed DLL."
        Console.WriteLine path
    finally
        receipt["seconds"] <- JsonValue.Create timer.Elapsed.TotalSeconds
        save (Path.Combine (work, "compiler-build.json")) receipt

/// Makes `reviewedCheckout` a Git repository that ignores `artifacts/`, as the reviewed build's checkout did.
let private ignoreArtifacts () =
    if not (Directory.Exists (Path.Combine (reviewedCheckout, ".git"))) then
        let info = ProcessStartInfo ("git", UseShellExecute = false)

        for arg in [ "init"; "--quiet"; reviewedCheckout ] do
            info.ArgumentList.Add arg

        use git = new Process (StartInfo = info)
        check (git.Start ()) "Could not start git."
        git.WaitForExit ()
        check (git.ExitCode = 0) ("git init failed in " + reviewedCheckout)

    File.WriteAllText (Path.Combine (reviewedCheckout, ".gitignore"), "artifacts/\n")

/// The directory holding the fetched compiler source. On Linux it is `reviewedSourceRoot`, linked from
/// `work/source`; elsewhere it is `work/source`.
let private sourceDirectory work =
    let local = Path.Combine (work, "source")

    if
        not (OperatingSystem.IsLinux ())
        || local = reviewedSourceRoot
    then
        Directory.CreateDirectory(local).FullName
    else
        Directory.CreateDirectory work |> ignore

        Directory.CreateDirectory reviewedSourceRoot
        |> ignore

        ignoreArtifacts ()
        let info = DirectoryInfo local

        if isNull info.LinkTarget then
            check
                (not info.Exists)
                ("Remove "
                 + local
                 + ": the compiler source builds in "
                 + reviewedSourceRoot)

            Directory.CreateSymbolicLink (local, reviewedSourceRoot)
            |> ignore
        else
            check
                (info.LinkTarget = reviewedSourceRoot)
                (local
                 + " links somewhere other than "
                 + reviewedSourceRoot)

        reviewedSourceRoot

let commandFor root =
    command "analyzer-compiler" {
        description "Build and verify the analyzer host's pinned source-patched compiler"

        stage "produce the reviewed compiler" {
            let! location = Opt.string "--work" |> Opt.required
            and! dotnet = Opt.string "--dotnet" |> Opt.def "dotnet"
            and! prepare = Opt.flag "--prepare-only"

            Proc.ofAsync (
                async {
                    let host = Path.Combine (root, "tools/Ranvier.Analyzers.Host")
                    let work = Path.GetFullPath location
                    let source = sourceDirectory work
                    let manifestPath = Path.Combine (host, "compiler-sources.json")
                    let manifest = read manifestPath
                    let spec = read (Path.Combine (host, "vendor-spec.json"))
                    let blobs = manifest["gitBlobs"].AsObject()
                    let pin = manifest["pin"].GetValue<string>()

                    check
                        (pin = spec["compilerSourceCommit"].GetValue<string>()
                         && blobs.Count = 754
                         && manifest["sourceBytes"].GetValue<int>() = 24333291)
                        "Source manifest differs from reviewed export."

                    fetch source pin blobs
                    let patch = File.ReadAllBytes (Path.Combine (host, "compiler.patch"))
                    apply source blobs patch (spec["sourceGuardSha256"].GetValue<string>()) patched
                    let receipt, hashes = JsonObject (), JsonObject ()

                    for KeyValue (k, v) in patched do
                        hashes[k] <- JsonValue.Create v

                    receipt["sourceCommit"] <- JsonValue.Create pin
                    receipt["sourceManifestSha256"] <- JsonValue.Create (sha (File.ReadAllBytes manifestPath))
                    receipt["files"] <- JsonValue.Create blobs.Count
                    receipt["sourceBytes"] <- manifest["sourceBytes"].DeepClone()
                    receipt["patchSha256"] <- spec["sourceGuardSha256"].DeepClone()
                    receipt["patchedSources"] <- hashes
                    save (Path.Combine (work, "compiler-source-receipt.json")) receipt

                    if not prepare then
                        let exe =
                            if File.Exists dotnet then
                                Path.GetFullPath dotnet
                            else
                                let name =
                                    if
                                        OperatingSystem.IsWindows ()
                                        && Path.GetExtension (dotnet) = ""
                                    then
                                        dotnet + ".exe"
                                    else
                                        dotnet

                                Environment.GetEnvironmentVariable("PATH").Split(Path.PathSeparator)
                                |> Array.map (fun dir -> Path.Combine (dir, name))
                                |> Array.find File.Exists

                        build work source exe spec receipt
                }
            )
        }
    }
