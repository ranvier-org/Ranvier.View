module Ranvier.View.Build.GpuRuntime

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Xml.Linq
open AnalyzerQualification
open NativePackages
open Ranvier.Build

let private macId = "ranvier.webcore.native.osx-arm64"

let private sha (bytes: byte[]) =
    Convert.ToHexStringLower (SHA256.HashData bytes)

let private fetch (http: HttpClient) (url: string) =
    let result = http.GetByteArrayAsync(url).GetAwaiter().GetResult()

    if
        result.Length >= 2
        && result[0] = 31uy
        && result[1] = 139uy
    then
        use input = new MemoryStream (result)
        use gzip = new GZipStream (input, CompressionMode.Decompress)
        use output = new MemoryStream ()
        gzip.CopyTo output
        output.ToArray ()
    else
        result

let private bytes (entry: ZipArchiveEntry) =
    use input = entry.Open ()
    use memory = new MemoryStream ()
    input.CopyTo memory
    memory.ToArray ()

let private save output name (data: byte[]) =
    let target = Path.Combine (output, relative name)
    check (inside output target) ("Unexpected GPU archive member: " + name)

    Directory.CreateDirectory (Path.GetDirectoryName target)
    |> ignore

    File.WriteAllBytes (target, data)

let private expectedHash get (version: string) =
    let url =
        "https://api.nuget.org/v3/registration5-gz-semver2/"
        + macId
        + "/"
        + version.ToLowerInvariant ()
        + ".json"

    let read url =
        JsonNode.Parse (ReadOnlySpan<byte>(get url: byte[]))

    let entry = (read url)["catalogEntry"]

    let spec =
        if entry.GetValueKind () = System.Text.Json.JsonValueKind.String then
            read (entry.GetValue<string>())
        else
            entry

    check (field spec "packageHashAlgorithm" = "SHA512") "Expected a SHA512 algorithm from the NuGet catalog."
    Convert.FromBase64String (field spec "packageHash")

let private projectVersion path =
    let m =
        Regex.Match (File.ReadAllText path, "<RanvierWebCoreNativeVersion[^>]*>([^<]+)<")

    check m.Success "Missing RanvierWebCoreNativeVersion."
    m.Groups[1].Value.Trim()

let private macStage get ver pinned output =
    let version = (ver: string).ToLowerInvariant()

    let url =
        "https://api.nuget.org/v3-flatcontainer/"
        + macId
        + "/"
        + version
        + "/"
        + macId
        + "."
        + version
        + ".nupkg"

    let data = get url
    let published = expectedHash get version
    check (SHA512.HashData (data: byte[]) = published) "Public GPU package differs from NuGet's published SHA512."
    let packageSha = sha data

    pinned
    |> Option.iter (fun pin -> check (same pin packageSha) "Public GPU package differs from its SHA256 pin.")

    use mem = new MemoryStream (data)
    use zip = new ZipArchive (mem)
    check (not (isNull (zip.GetEntry ".signature.p7s"))) "Public GPU package lacks the repository signature."
    let prefix = "runtimes/osx-arm64/native/"
    let members = JsonObject ()

    let files =
        zip.Entries
        |> Seq.filter (fun e ->
            e.Name <> ""
            && e.FullName.StartsWith (prefix, StringComparison.Ordinal))
        |> Seq.map (fun e -> relative e.FullName, bytes e)
        |> List.ofSeq

    check
        (files.Length = macGpu.Count
         && (files
             |> Seq.map (fst >> Path.GetFileName)
             |> Set.ofSeq)
             =
             macGpu)
        "Unexpected macOS GPU dylib closure."

    for name, content in files do
        check (inside output (Path.Combine (output, name))) "Unsafe package member."
        members[name] <- str (sha content)

    for name, content in files do
        save output name content

    let receipt =
        obj
            [
                "package", str macId
                "version", str ver
                "url", str url
                "sha256", str packageSha
                "sha512", str (Convert.ToHexStringLower published)
                "members", members
            ]

    File.WriteAllText (Path.Combine (output, "public-gpu-runtime.json"), receipt.ToJsonString () + "\n")
    Console.WriteLine (receipt.ToJsonString ())

let private windowsStage data package version destination =
    check
        (not (
            File.Exists destination
            || Directory.Exists destination
        ))
        "Choose a fresh GPU output directory."

    use mem = new MemoryStream (data: byte[])
    use zip = new ZipArchive (mem)

    let paths =
        zip.Entries
        |> Seq.map (fun e -> relative (e.FullName.TrimEnd ('/')))
        |> List.ofSeq

    check
        ((paths
          |> Seq.map (fun p -> p.ToLowerInvariant ())
          |> Set.ofSeq)
            .Count
            =
            paths.Length)
        "Duplicate GPU package entries."

    let nuspec =
        zip.Entries
        |> Seq.filter (fun e -> e.FullName.EndsWith (".nuspec", StringComparison.Ordinal))
        |> Seq.exactlyOne

    use ns = nuspec.Open ()

    let meta =
        XDocument.Load(ns).Root.Elements()
        |> Seq.find (fun e -> e.Name.LocalName = "metadata")

    let value k =
        (meta.Elements ()
         |> Seq.find (fun e -> e.Name.LocalName = k))
            .Value

    check
        (same (value "id") package
         && same (value "version") version)
        "Incorrect NuGet GPU identity/version."

    let raw = bytes (zip.GetEntry "manifest.json")
    let m = JsonNode.Parse (ReadOnlySpan<byte>(raw))
    let source = m["source"]

    check
        (field m "flavor" = "gpu"
         && field m "rid" = "win-x64"
         && field m "version" = version
         && m["abi"].GetValue<int>() > 0
         && not (source["dirty"].GetValue<bool>())
         && Regex.IsMatch (field source "commit", @"\A[0-9a-fA-F]{40}\z"))
        "Invalid GPU manifest identity."

    let prefix = "runtimes/win-x64/native/"
    let files = m["files"].AsArray()

    let names =
        files
        |> Seq.map (fun r -> relative (field r "name"))
        |> Set.ofSeq

    let actual =
        zip.Entries
        |> Seq.filter (fun e ->
            e.Name <> ""
            && e.FullName.StartsWith (prefix, StringComparison.Ordinal))
        |> Seq.map (fun e -> e.FullName.Substring (prefix.Length))
        |> Set.ofSeq

    check
        (names.Count = files.Count
         && names = actual
         && [ "RanvierWebCoreHost.dll"; "WebCore.dll"; "libEGL.dll"; "libGLESv2.dll" ]
            |> List.forall names.Contains)
        "Invalid native GPU package closure."

    let payload =
        [
            for file in files do
                let name = prefix + field file "name"
                let content = bytes (zip.GetEntry name)

                check
                    (content.LongLength = file["bytes"].GetValue<int64>()
                     && sha content = field file "sha256")
                    ("Invalid GPU package size/hash: " + name)

                yield name, content
        ]

    check ((payload |> List.sumBy (fun (_, b) -> b.LongLength)) = m["total_bytes"].GetValue<int64>()) "GPU package manifest size mismatch."
    let absolute = Path.GetFullPath destination
    let parent = Directory.CreateDirectory (Path.GetDirectoryName absolute)
    let temp = parent.CreateSubdirectory (".gpu-" + Guid.NewGuid().ToString("N"))

    try
        for name, content in payload do
            save temp.FullName name content

        save temp.FullName "manifest.json" raw
        Directory.Move (temp.FullName, absolute)
    finally
        if Directory.Exists temp.FullName then
            temp.Delete (true)

let private client () =
    new HttpClient (new HttpClientHandler (AutomaticDecompression = DecompressionMethods.All), Timeout = TimeSpan.FromMinutes 5.)

let windows =
    command "fetch-gpu-runtime" {
        description "Stage and verify the exact Windows GPU NuGet runtime"

        stage "verify Windows GPU payload" {
            let! opts =
                [
                    "--package", "Ranvier.WebCore.Native.win-x64"
                    "--source", "https://api.nuget.org/v3/index.json"
                    "--out", "artifacts/gpu-runtime"
                ]
                |> Input.traverse (fun (k, v) ->
                    Opt.string k
                    |> Opt.def v
                    |> Input.map (fun x -> k, x))
                |> Input.map Map.ofList

            and! version = Opt.string "--version" |> Opt.required
            and! archive = Opt.stringOption "--archive"

            Proc.ofAsync (
                async {
                    let package = opts["--package"]

                    check
                        (Regex.IsMatch (package, @"\A[A-Za-z0-9_.-]+\z")
                         && Regex.IsMatch (version, @"\A\d+\.\d+\.\d+(?:\.\d+)?(?:-[A-Za-z0-9.-]+)?\z"))
                        "Invalid NuGet package identity."

                    let data =
                        match archive with
                        | Some nupkg -> File.ReadAllBytes nupkg
                        | None ->
                            let uri = Uri opts["--source"]
                            check (uri.Scheme = "https" && uri.UserInfo = "") "Expected a public HTTPS NuGet service index."
                            use http = client ()
                            let index = JsonNode.Parse (ReadOnlySpan<byte>(fetch http uri.AbsoluteUri))

                            let resource =
                                index["resources"].AsArray()
                                |> Seq.find (fun r -> field r "@type" = "PackageBaseAddress/3.0.0")

                            let baseUri = Uri (field resource "@id")
                            check (baseUri.Scheme = "https" && baseUri.UserInfo = "") "Expected an HTTPS package endpoint."
                            let id, ver = package.ToLowerInvariant (), version.ToLowerInvariant ()

                            fetch
                                http
                                (baseUri.AbsoluteUri.TrimEnd ('/')
                                 + "/"
                                 + id
                                 + "/"
                                 + ver
                                 + "/"
                                 + id
                                 + "."
                                 + ver
                                 + ".nupkg")

                    windowsStage data package version opts["--out"]
                }
            )

        }
    }

let private capture program arguments environment timeout =
    let info =
        ProcessStartInfo ((program: string), UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

    for arg in arguments do
        info.ArgumentList.Add arg

    for k, v in environment do
        info.Environment[k] <- v

    use proc = Process.Start info

    let stdout, stderr =
        proc.StandardOutput.ReadToEndAsync (), proc.StandardError.ReadToEndAsync ()

    if not (proc.WaitForExit (timeout: int)) then
        proc.Kill (true)
        proc.WaitForExit ()
        invalidOp (program + " exceeded its time limit.")

    check (proc.ExitCode = 0) (program + " failed. " + stderr.Result)
    stdout.Result

let metal root =
    command "metal-input" {
        description "Build the native Metal/IOSurface input fixture on supported macOS ARM64 hosts"

        stage "compile the Metal input helper" {
            let! output = Opt.string "--output" |> Opt.required
            and! githubEnv = Opt.stringOption "--github-env"

            Proc.ofAsync (
                async {
                    check
                        (OperatingSystem.IsMacOSVersionAtLeast (26)
                         && RuntimeInformation.OSArchitecture = Architecture.Arm64)
                        "Metal qualification requires macOS 26 or newer on ARM64."

                    let sdk =
                        (capture "xcrun" [ "--sdk"; "macosx"; "--show-sdk-version" ] [] 120000).Trim()

                    check (Version.Parse(sdk).Major >= 26) "Metal qualification requires the macOS 26 SDK or newer."
                    let source = Path.Combine (root, "tests/mac/metal_input.mm")

                    let library =
                        Path.Combine (Directory.CreateDirectory(output).FullName, "libRanvierMacInputFixture.dylib")

                    let args =
                        [
                            "--sdk"
                            "macosx"
                            "clang++"
                            "-std=c++20"
                            "-O2"
                            "-fobjc-arc"
                            "-dynamiclib"
                            source
                            "-framework"
                            "Foundation"
                            "-framework"
                            "Metal"
                            "-framework"
                            "IOSurface"
                            "-o"
                            library
                        ]

                    capture "xcrun" args [] 120000 |> ignore

                    let receipt =
                        obj
                            [
                                "command", strings ("xcrun" :: args)
                                "sourceSha256", str (digest source)
                                "librarySha256", str (digest library)
                                "platform", str RuntimeInformation.OSDescription
                                "machine", str "arm64"
                                "sdk", str sdk
                            ]

                    File.WriteAllText (Path.Combine (output, "metal-input-build.json"), receipt.ToJsonString () + "\n")

                    githubEnv
                    |> Option.iter (fun file -> File.AppendAllText (file, "RANVIER_MAC_INPUT_HELPER=" + library + "\n"))

                    Console.WriteLine library
                }
            )
        }
    }

let linux =
    command "linux-gpu" {
        description "Qualify EGL rollback, GPU rendering, disposal and window reopen behavior"

        stage "qualify Linux SDL GPU frames" {
            let! paths =
                [ "--app"; "--runtime" ]
                |> Input.traverse (fun k ->
                    Opt.string k
                    |> Opt.required
                    |> Input.map (fun v -> k, Path.GetFullPath v))
                |> Input.map Map.ofList

            and! mode =
                input {
                    let! dotnet = Opt.string "--dotnet" |> Opt.def "dotnet"
                    and! native = Opt.flag "--native"
                    return dotnet, native
                }

            and! cycles = Opt.int "--cycles" |> Opt.def 3

            Proc.ofAsync (
                async {
                    let dotnet, native = mode
                    let app = paths["--app"]
                    let receipts = JsonArray ()

                    for phase in [ "before-registration"; "after-registration" ] do
                        let env =
                            [
                                "LIBGL_ALWAYS_SOFTWARE", "1"
                                "RANVIER_SMOKE", "1"
                                "RANVIER_SMOKE_GPU", "1"
                                "RANVIER_SMOKE_REOPEN", cycles.ToString (CultureInfo.InvariantCulture)
                                "RANVIER_SMOKE_EGL_RELEASE_RETRY", "1"
                                "RANVIER_SMOKE_EGL_PAIR", "1"
                                "RANVIER_SMOKE_EGL_FAILURE", phase
                                "LD_LIBRARY_PATH",
                                String.Join (
                                    Path.PathSeparator,
                                    [|
                                        paths["--runtime"]
                                        Path.GetDirectoryName app
                                        Environment.GetEnvironmentVariable ("LD_LIBRARY_PATH")
                                    |]
                                )
                            ]

                        let result =
                            if native then
                                capture app [] env 120000
                            else
                                capture dotnet [ app ] env 120000

                        Console.Write result

                        let has (text: string) =
                            result.Contains (text, StringComparison.Ordinal)

                        check
                            (has "EGL cohort failure smoke passed:"
                             && has "EGL construction cleanup retry smoke passed")
                            "Missing EGL cohort or cleanup acceptance."

                        let frames =
                            Regex.Matches (result, @"GPU frames (\d+)")
                            |> Seq.map (fun m -> Int32.Parse (m.Groups[1].Value, CultureInfo.InvariantCulture))
                            |> List.ofSeq

                        if phase = "before-registration" then
                            check (has "owner retained false" && frames.IsEmpty) "Unexpected pre-registration frames or ownership."
                        else
                            check
                                (has "owner retained true"
                                 && has "EGL window disposal retry smoke passed"
                                 && has "Two simultaneous GPU windows smoke passed")
                                "Post-registration disposal or window acceptance failed."

                            check
                                (frames.Length = cycles + 2
                                 && List.forall ((<) 0) frames
                                 && Regex.Matches(result, "EGL release retry smoke passed").Count = cycles + 2)
                                "Incorrect GPU frame or release retry count."

                        let counts = JsonArray ()

                        for n in frames do
                            counts.Add (number n)

                        receipts.Add (obj [ "phase", str phase; "gpu_frames", counts; "result", str "PASS" ])

                    Console.WriteLine ((obj [ "result", str "PASS"; "checks", receipts ]).ToJsonString())
                }
            )
        }
    }

let mac =
    command "mac-gpu" {
        description "Qualify the signed public macOS GPU runtime"

        command "stage" {
            stage "stage the public GPU dylibs" {
                let! version = Opt.stringOption "--version"
                and! project = Opt.stringOption "--version-from-project"
                and! pin = Opt.stringOption "--sha256"
                and! output = Opt.string "--output" |> Opt.required

                Proc.ofAsync (
                    async {
                        let ver =
                            match version, project with
                            | Some v, None -> v
                            | None, Some p -> projectVersion p
                            | _ -> invalidArg "--version" "Specify either a version or a project."

                        use http = client ()
                        macStage (fetch http) ver pin output
                    }
                )
            }
        }

        command "expecto" {
            stage "check the IOSurface test counts" {
                let! path = Opt.string "--log" |> Opt.required
                and! passed = Opt.int "--passed" |> Opt.required
                and! ignored = Opt.int "--ignored" |> Opt.required

                Proc.ofAsync (
                    async {
                        let clean = Regex.Replace (File.ReadAllText path, @"\x1b\[[0-9;?]*[A-Za-z]", "")

                        let matches =
                            Regex.Matches (clean, @"(\d+) passed, (\d+) ignored, (\d+) failed, (\d+) errored")

                        check (matches.Count = 1) "Expected exactly one Expecto summary."

                        let counts =
                            [
                                for i in 1..4 -> Int32.Parse (matches[0].Groups[i].Value, CultureInfo.InvariantCulture)
                            ]

                        check (counts = [ passed; ignored; 0; 0 ]) "Incorrect IOSurface qualification counts."
                    }
                )
            }
        }

        command "output" {
            stage "compare output dylibs to the qualified payload" {
                let! stageRoot = Opt.string "--stage" |> Opt.required
                and! output = Opt.string "--output" |> Opt.required

                Proc.ofAsync (
                    async {
                        let receipt = read (Path.Combine (stageRoot, "public-gpu-runtime.json"))

                        let expected =
                            receipt["members"].AsObject()
                            |> Seq.map (fun kv -> Path.GetFileName kv.Key, kv.Value.GetValue<string>())
                            |> Map.ofSeq

                        let found =
                            Directory.EnumerateFiles (output, "*.dylib", SearchOption.AllDirectories)
                            |> Seq.filter (Path.GetFileName >> macGpu.Contains)
                            |> List.ofSeq

                        let actual =
                            found
                            |> Seq.map (fun p -> Path.GetFileName p, digest p)
                            |> Map.ofSeq

                        check
                            (found.Length = actual.Count
                             && actual = expected
                             && Set.ofSeq expected.Keys = macGpu)
                            "GPU dylibs differ from the qualified public package."
                    }
                )
            }
        }

        command "controls" {
            stage "verify catalog hash resolution and project version defaults" {
                Proc.ofAsync (
                    async {
                        let sample = "9.8.7-sample.3"
                        let expected = Array.create 64 1uy

                        let spec =
                            obj
                                [
                                    "packageHashAlgorithm", str "SHA512"
                                    "packageHash", str (Convert.ToBase64String expected)
                                ]

                        let checkPage inlineEntry =
                            let get (url: string) =
                                let entry: JsonNode =
                                    if inlineEntry then
                                        spec.DeepClone ()
                                    else
                                        str "https://catalog/entry.json"

                                let page =
                                    if url.EndsWith ("/" + sample + ".json", StringComparison.Ordinal) then
                                        obj [ "catalogEntry", entry ]
                                    elif url = "https://catalog/entry.json" then
                                        spec
                                    else
                                        invalidOp "Unexpected catalog URL."

                                Text.Encoding.UTF8.GetBytes (page.ToJsonString ())

                            expectedHash get (sample.ToUpperInvariant ()) = expected

                        check (checkPage true && checkPage false) "Hash lookup failed."
                        spec["packageHashAlgorithm"] <- str "SHA256"

                        check
                            (try
                                checkPage false |> ignore
                                false
                             with :? InvalidOperationException ->
                                 true)
                            "Accepted an unqualified hash algorithm."

                        let tmp = Path.GetTempFileName ()

                        try
                            File.WriteAllText (
                                tmp,
                                "<Project><RanvierWebCoreNativeVersion Condition=\"x\">"
                                + sample
                                + "</RanvierWebCoreNativeVersion></Project>"
                            )

                            check (projectVersion tmp = sample) "Incorrect package version from project."
                        finally
                            File.Delete tmp
                    }
                )
            }
        }
    }
