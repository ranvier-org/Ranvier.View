module Ranvier.View.Build.AnalyzerEvidence

open System
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Xml.Linq
open Ranvier.Build
open AnalyzerQualification

let private read path =
    JsonNode.Parse (File.ReadAllText path)

let private field (n: JsonNode) (k: string) =
    n[k].GetValue<string>()

let private same (a: string) b =
    String.Equals (a, b, StringComparison.OrdinalIgnoreCase)

let private save path (value: JsonNode) =
    Directory.CreateDirectory (Path.GetDirectoryName (Path.GetFullPath (path: string)))
    |> ignore

    File.WriteAllText (path, value.ToJsonString () + "\n")

type private Package =
    {
        Id: string
        Version: string
        Path: string
        Metadata: XElement
    }

let private package path =
    let metadata = AnalyzerFeeds.metadata path

    let item k =
        (metadata.Elements ()
         |> Seq.filter (fun e -> e.Name.LocalName = k)
         |> Seq.exactlyOne)
            .Value.Trim()

    {
        Id = item "id"
        Version = item "version"
        Path = path
        Metadata = metadata
    }

let private pair feed =
    let packages =
        Directory.EnumerateFiles (feed, "*.nupkg")
        |> Seq.map package
        |> Seq.toArray

    let pick id =
        packages
        |> Seq.filter (fun p -> same p.Id id)
        |> Seq.exactlyOne

    let analyzers, host = pick "Ranvier.Analyzers", pick "Ranvier.Analyzers.Host"

    let dep =
        analyzers.Metadata.Descendants ()
        |> Seq.filter (fun node ->
            node.Name.LocalName = "dependency"
            && not (isNull (node.Attribute (XName.Get "id")))
            && same (node.Attribute(XName.Get "id").Value) host.Id)
        |> Seq.exactlyOne

    check (dep.Attribute(XName.Get "version").Value.Trim('[', ']') = host.Version) "Analyzer dependency differs from the host version."
    use zip = ZipFile.OpenRead host.Path
    use payload = zip.GetEntry("tools/net10.0/any/FSharp.Compiler.Service.dll").Open()
    use vendor = zip.GetEntry("tools/net10.0/any/vendor-manifest.json").Open()
    let manifest = JsonNode.Parse vendor

    check
        (Convert.ToHexStringLower (SHA256.HashData payload) = field manifest "compilerSha256"
         && field manifest "compilerVersion" = "43.12.402.0"
         && field manifest "compilerPublicKeyToken" = "")
        "Host package compiler identity differs from its manifest."

    analyzers, host, manifest

let private platforms = [ "ubuntu-latest"; "windows-latest" ]

let private jobs =
    [
        "compiler"
        "core-dependencies"
        for os in platforms do
            for name in [ "host"; "candidate-consumers"; "providers" ] do
                name + " (" + os + ")"

            for group in [ "library"; "view"; "examples" ] do
                "analyze (" + os + ", " + group + ")"
    ]
    |> List.sort

let private verifyRun (run: JsonNode) (page: JsonNode) (sha: string) =
    check (Regex.IsMatch (sha, @"\A[0-9a-f]{40}\z")) "Expected a complete source commit."

    for k, v in
        [
            "name", "Analyzer host qualification"
            "path", ".github/workflows/analyzer-host.yml"
            "event", "push"
            "head_sha", sha
            "status", "completed"
            "conclusion", "success"
        ] do
        check (field run k = v) ("Qualification run has unexpected " + k)

    check (field run["head_repository"] "full_name" = "ranvier-org/Ranvier.View.NET") "Unexpected qualification repository."
    check (List.contains (field run "head_branch") [ "main"; "master" ]) "Qualification must originate on the release branch."
    let message = field run["head_commit"] "message"

    check
        ([ "chore: release "; "chore(release): " ]
         |> List.exists (fun s -> message.StartsWith (s, StringComparison.Ordinal)))
        "Expected a release commit."

    let id = run["id"].GetValue<int64>()
    check (id > 0L) "Missing qualification run ID."
    let actual = page["jobs"].AsArray()

    check
        (page["total_count"].GetValue<int>() = actual.Count
         && (actual
             |> Seq.map (fun j -> field j "name")
             |> Seq.sort
             |> Seq.toList)
             =
             jobs)
        "Qualification jobs are missing, unexpected or duplicated."

    for job in actual do
        check
            (field job "status" = "completed"
             && field job "conclusion" = "success")
            "A qualification job did not pass."

    obj [ "runId", JsonValue.Create id; "source", str sha; "jobs", strings jobs ]

let private verifyPair root feed (spec: JsonNode) proofs (result: JsonObject) =
    let analyzers, host, manifest = pair feed
    check (Directory.GetFiles(feed, "*.nupkg").Length = 2) "Publication feed must contain exactly the qualified pair."
    check (JsonNode.DeepEquals (manifest, spec)) "Host manifest differs from the qualified source specification."
    let packages = JsonArray ()

    for p, project in
        [
            analyzers, "tools/Ranvier.Analyzers/Ranvier.Analyzers.fsproj"
            host, "tools/Ranvier.Analyzers.Host/Ranvier.Analyzers.Host.csproj"
        ] do
        let expected =
            Regex.Match(File.ReadAllText (Path.Combine (root, project)), "<Version>([^<]+)</Version>").Groups[1].Value

        check (expected = p.Version) "Unexpected publication package version."

        packages.Add (
            obj
                [
                    "id", str p.Id
                    "version", str p.Version
                    "file", str (Path.GetFileName p.Path)
                    "sha256", str (digest p.Path)
                ]
        )

    use h = IncrementalHash.CreateHash HashAlgorithmName.SHA256

    for path in
        [ analyzers.Path; host.Path ]
        |> List.sortBy (fun p -> (Path.GetFileName p).ToLowerInvariant()) do
        h.AppendData (
            Encoding.UTF8.GetBytes (
                (Path.GetFileName path).ToLowerInvariant()
                + "\000"
            )
        )

        h.AppendData (Convert.FromHexString (digest path))

    let fingerprint = Convert.ToHexStringLower (h.GetHashAndReset ())

    let expected =
        Map
            [
                "positive-default-4g", 0
                "positive-override-2g", 0
                "invalid-heap-zero", 1
                "negative-ran010", 1
            ]

    for platform in platforms do
        let proof = read (Path.Combine (proofs, platform, "external-consumer-proof.json"))

        check
            (proof["passed"].GetValue<bool>()
             && field proof "feedFingerprintSha256" = fingerprint
             && JsonNode.DeepEquals (proof["privatePackages"], packages)
             && field proof "sdkVersion" = "10.0.403"
             && field proof["restoredHostPayload"] "compilerSha256" = field spec "compilerSha256")
            ("Candidate package identity mismatch on "
             + platform)

        let cases = proof["scenarios"].AsArray()

        check
            ((cases
              |> Seq.map (fun c -> field c "name")
              |> Seq.sort
              |> Seq.toList)
                =
                List.ofSeq expected.Keys)
            "Unexpected or incomplete candidate scenarios."

        for case in cases do
            check
                (case["passed"].GetValue<bool>()
                 && case["restoreExit"].GetValue<int>() = 0
                 && not (case["timedOut"].GetValue<bool>())
                 && isNull case["error"]
                 && case["buildExit"].GetValue<int>() = expected[field case "name"])
                "Candidate scenario failed."

    result["packages"] <- packages
    result["feedFingerprintSha256"] <- str fingerprint
    result["compilerSha256"] <- spec["compilerSha256"].DeepClone()
    result["candidatePlatforms"] <- strings platforms

let private settings names =
    names
    |> Input.traverse (fun name ->
        Opt.string name
        |> Opt.required
        |> Input.map (fun s -> name, s))
    |> Input.map Map.ofList

let publication root =
    command "analyzer-verify-publication" {
        description "Verify the release commit, exact jobs and package bytes against both candidate proofs"

        stage "verify analyzer publication evidence" {
            let! opts =
                settings
                    [
                        "--run-json"
                        "--jobs-json"
                        "--source"
                        "--feed"
                        "--vendor-spec"
                        "--candidate-proofs"
                        "--output"
                    ]

            Proc.ofAsync (
                async {
                    let result =
                        verifyRun (read opts["--run-json"]) (read opts["--jobs-json"]) opts["--source"]

                    verifyPair root opts["--feed"] (read opts["--vendor-spec"]) opts["--candidate-proofs"] result
                    save opts["--output"] result
                    Console.WriteLine (result.ToJsonString ())
                }
            )
        }
    }

let private names (values: JsonNode) =
    values.AsArray ()
    |> Seq.map (fun v -> v.GetValue<string>())
    |> Seq.toList

let private optionValues (args: string[]) (key: string) =
    let values = ResizeArray<string>()
    let mutable i = 0

    while i < args.Length do
        let arg = args[i]
        i <- i + 1

        if arg.StartsWith (key + "=", StringComparison.Ordinal) then
            values.Add (arg.Substring (key.Length + 1))
        elif arg = key then
            let start = i

            while i < args.Length
                  && not (args[i].StartsWith("-", StringComparison.Ordinal)) do
                values.Add args[i]
                i <- i + 1

            check (start < i) ("No value for analyzer option " + key)

    List.ofSeq values

let private verifyGroup (options: Map<string, string>) =
    let group = options["--group"]
    let root = physicalPath options["--project-root"]

    let resolve p =
        physicalPath (Path.Combine (root, p))

    let pathKey (p: string) =
        if OperatingSystem.IsWindows () then
            p.ToUpperInvariant ()
        else
            p

    let report = resolve options["--report"]
    let manifest = read options["--project-manifest"]

    check
        (List.contains group [ "library"; "view"; "examples" ]
         && field manifest "group" = group)
        "Unexpected analyzer project group."

    let projects = names manifest["projects"] |> List.map resolve
    let keys = projects |> Seq.map pathKey |> Set.ofSeq

    check
        (not projects.IsEmpty
         && keys.Count = projects.Length)
        "Project manifest is empty or contains duplicates."

    for path in projects do
        check
            (inside root path
             && File.Exists path
             && same (Path.GetExtension path) ".fsproj")
            ("Invalid manifest project: " + path)

    let sarif = read report
    let runs = sarif["runs"].AsArray()
    check (field sarif "version" = "2.1.0" && runs.Count > 0) "Expected SARIF 2.1.0 with at least one run."

    for run in runs do
        check (field (run["tool"]["driver"]) "name" = "Ionide.Analyzers.Cli") "Unexpected SARIF driver."
        let invocations = run["invocations"].AsArray()

        check
            (invocations.Count > 0
             && invocations
                |> Seq.forall (fun inv -> inv["executionSuccessful"].GetValue<bool>()))
            "Failed or missing SARIF invocation."

    let _, host, source = pair options["--feed"]

    let payload =
        physicalPath (Path.Combine (options["--cache"], host.Id.ToLowerInvariant (), host.Version, "tools/net10.0/any"))

    let vendor = read (Path.Combine (payload, "vendor-manifest.json"))
    let compiler = Path.Combine (payload, "FSharp.Compiler.Service.dll")
    let hostFile = Path.Combine (payload, "Ranvier.Analyzers.Host.dll")
    let hash = digest compiler

    check
        (File.Exists hostFile
         && hash = field vendor "compilerSha256"
         && hash = field source "compilerSha256")
        "Incorrect compiler in the restored host package."

    let evidence = Directory.CreateDirectory(options["--evidence-dir"]).FullName

    let forbidden =
        [
            "--filter"
            "--filter-test-case"
            "--list-tests"
            "--exclude-project"
            "--exclude-projects"
            "--only-project"
            "--only-projects"
            "--project-filter"
        ]

    let fullInvocation workdir (args: string[]) =
        let pair key value =
            Array.contains (key + value) args
            || (Array.pairwise args |> Array.contains (key, value))

        let paths k =
            optionValues args k
            |> List.map (resolve >> pathKey)

        let actual = paths "--project"

        pathKey (physicalPath workdir) = pathKey root
        && actual.Length = keys.Count
        && Set.ofList actual = keys
        && optionValues args "--exclude-files" = names manifest["excludeFiles"]
        && not (
            args
            |> Array.exists (fun arg ->
                forbidden
                |> List.exists (fun f ->
                    same arg f
                    || arg.StartsWith (f + "=", StringComparison.OrdinalIgnoreCase)))
        )
        && pair "-c" "Release"
        && Array.contains "--fail-on-type-errors" args
        && pair "--treat-as-error" "RAN*"
        && paths "--code-root" = [ pathKey root ]
        && paths "--report" = [ pathKey report ]

    let matches = ResizeArray<string>()
    let receipts, invocations = JsonArray (), JsonArray ()

    for path in
        Directory.GetFiles (options["--provenance-dir"], "host-*.json")
        |> Array.map physicalPath
        |> Array.sort do
        let item = read path

        check
            (item["matched"].GetValue<bool>()
             && pathKey (physicalPath (field item "compilerAssemblyPath")) = pathKey compiler
             && pathKey (physicalPath (field item "hostAssemblyPath")) = pathKey hostFile)
            "Host assembly provenance mismatch."

        for key in
            [
                "compilerVersion"
                "compilerPublicKeyToken"
                "compilerSha256"
                "compilerSourceCommit"
                "sourceGuardSha256"
                "cliSourceCommit"
            ] do
            check
                (not (isNull vendor[key])
                 && JsonNode.DeepEquals (vendor[key], item[key]))
                ("Host receipt identity mismatch: " + key)

        check
            (item["gcTotalAvailableMemoryBytes"].GetValue<int64>() = 4294967296L
             && not (item["gcIsServer"].GetValue<bool>())
             && (isNull item["gcHeapHardLimitEnvironment"]
                 || field item "gcHeapHardLimitEnvironment" = ""))
            "Unexpected host GC configuration."

        let copy = Path.Combine (evidence, Path.GetFileName path)
        File.Copy (path, copy, true)
        let digest = str (digest path)
        let summary = obj [ "path", str copy; "sha256", digest.DeepClone () ]

        for key in
            [
                "processId"
                "compilerAssemblyPath"
                "compilerSha256"
                "gcTotalAvailableMemoryBytes"
            ] do
            summary[key] <- if isNull item[key] then null else item[key].DeepClone()

        receipts.Add summary
        let args = names item["arguments"] |> Array.ofList
        let cwd = item["workingDirectory"]

        let qualifies =
            try
                not (isNull cwd)
                && fullInvocation (cwd.GetValue<string>()) args
            with :? InvalidOperationException ->
                false

        if qualifies then
            matches.Add path

        invocations.Add (
            obj
                [
                    "path", str path
                    "sha256", digest
                    "workingDirectory", (if isNull cwd then null else cwd.DeepClone ())
                    "arguments", item["arguments"].DeepClone()
                ]
        )

    check (matches.Count = 1) "Expected exactly one full-group CLI invocation receipt."

    obj
        [
            "group", str group
            "expectedProjects", strings (List.sort projects)
            "groupInvocationReceipt", str matches[0]
            "hostReceipts", receipts
            "hostInvocationEvidence", invocations
            "sarifPath", str report
            "sarifSha256", str (digest report)
            "sarifRunCount", number runs.Count
            "compilerSha256", str hash
        ]

let group =
    command "analyzer-verify-group" {
        description "Validate the complete group invocation, SARIF and restored analyzer host"

        stage "verify analyzer group qualification" {
            let! opts =
                settings
                    [
                        "--group"
                        "--project-manifest"
                        "--project-root"
                        "--report"
                        "--feed"
                        "--cache"
                        "--provenance-dir"
                        "--evidence-dir"
                        "--output"
                    ]

            Proc.ofAsync (
                async {
                    try
                        save opts["--output"] (verifyGroup opts)
                    with e ->
                        save
                            opts["--output"]
                            (obj
                                [
                                    "group", str opts["--group"]
                                    "passed", flag false
                                    "errorType", str (e.GetType().Name)
                                    "error", str e.Message
                                ])

                        Console.Error.WriteLine e.Message
                        return raise e
                }
            )
        }
    }
