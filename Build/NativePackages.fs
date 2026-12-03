module Ranvier.View.Build.NativePackages

open System
open System.IO
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Ranvier.Build
open AnalyzerQualification

let internal same (a: string) b =
    String.Equals (a, b, StringComparison.OrdinalIgnoreCase)

let internal read path =
    JsonNode.Parse (File.ReadAllText path)

let internal field (node: JsonNode) (key: string) =
    node[key].GetValue<string>()

let private fold (s: string) =
    s.ToLowerInvariant ()

let internal macBase =
    [
        "libRanvierWebCoreHost.dylib"
        "libWebCore.dylib"
        "libJavaScriptCore.dylib"
        "libWebGPU.dylib"
    ]

let internal macGpu = Set.ofList (macBase @ [ "libEGL.dylib"; "libGLESv2.dylib" ])

let internal relative (name: string) =
    check
        (not (
            String.IsNullOrEmpty name
            || name.Contains ('\\')
            || Path.IsPathRooted name
         )
         && name.Split ('/')
            |> Array.forall (fun n ->
                n <> ""
                && n <> "."
                && n <> ".."
                && not (
                    n.Contains (':')
                    || n.EndsWith (".", StringComparison.Ordinal)
                    || n.EndsWith (" ", StringComparison.Ordinal)
                )))
        ("Unsafe manifest/package path: " + name)

    name

let private contained root name =
    let path = Path.Combine (root, relative name)
    check (File.Exists path && inside root path) ("File missing or outside the package: " + path)
    path

let private entry (entries: JsonNode) id ver =
    let matches =
        entries.AsObject ()
        |> Seq.filter (fun kv -> same (kv.Key.Split('/')[0]) id)
        |> Seq.toList

    match matches with
    | [ kv ] when same (kv.Key.Split ('/') |> Array.last) ver -> kv.Value
    | _ -> invalidOp ("Expected exactly " + id + " version " + ver)

let private assets (item: JsonNode) =
    [
        for section in
            [
                "native"
                "runtime"
                "runtimeTargets"
                "resource"
                "build"
                "buildTransitive"
                "buildMultiTargeting"
            ] do
            if not (isNull item[section]) then
                for e in item[section].AsObject() do
                    if e.Key.Split ('/') |> Array.last <> "_._" then
                        e.Key
    ]

let private bytes root (record: JsonNode) =
    let path = contained root (field record "name")
    check (FileInfo(path).Length = record["bytes"].GetValue<int64>()) ("Runtime file size mismatch: " + path)
    check (same (digest path) (field record "sha256")) ("Runtime file hash mismatch: " + path)

let private tree root =
    if Directory.Exists root then
        Directory.EnumerateFiles (root, "*", SearchOption.AllDirectories)
        |> Seq.map (fun path ->
            Path.GetRelativePath(root, path).Replace('\\', '/')
            |> fold)
        |> Set.ofSeq
    else
        Set.empty

let private records (manifest: JsonNode) =
    manifest["files"].AsArray()

let private names items =
    items
    |> Seq.map (fun r -> field r "name" |> fold)
    |> Set.ofSeq

let private manifest (doc: JsonNode) package version flavor rid abi =
    let folder =
        field (entry doc["libraries"] package version) "path"
        |> relative

    let found =
        doc["packageFolders"].AsObject()
        |> Seq.map (fun kv -> Path.Combine (kv.Key, folder))
        |> Seq.filter (fun path -> File.Exists (Path.Combine (path, "manifest.json")))
        |> Seq.toList

    check
        (found.Length = 1)
        ("Missing or ambiguous restored package manifest: "
         + package)

    let root = found.Head
    let metadata = read (contained root ".nupkg.metadata")
    check (same ((field metadata "source").TrimEnd('/')) "https://api.nuget.org/v3/index.json") "Package must come from official NuGet."
    let m = read (contained root "manifest.json")

    check
        (field m "version" = version
         && field m "rid" = rid
         && field m "flavor" = flavor)
        "Unexpected manifest version/RID/flavor."

    check (m["abi"].GetValue<int>() = abi) ("Manifest ABI must be " + string abi + ".")

    let git (value: string) =
        Regex.IsMatch (value, @"\A[0-9a-fA-F]{40}\z")

    check
        (not ((m["source"]["dirty"]).GetValue<bool>())
         && git (field m["source"] "commit"))
        "Manifest must identify a clean source commit."

    check (git (field m "webkit")) "Manifest must identify its WebKit commit."
    let files = records m
    check (files.Count > 0) "Empty runtime manifest."
    let expected = names files
    check (expected.Count = files.Count) "Runtime manifest has duplicate paths."

    for file in files do
        relative (field file "name") |> ignore

        check
            (file["bytes"].GetValue<int64>() >= 0L
             && Regex.IsMatch (field file "sha256", @"\A[a-fA-F0-9]{64}\z"))
            "Invalid manifest size/hash record."

    let required =
        if rid = "osx-arm64" then
            if flavor = "gpu" then macGpu else Set.ofList macBase
        else
            Set.ofList
                [
                    "RanvierWebCoreHost.dll"
                    "WebCore.dll"
                    if flavor = "gpu" then
                        "libEGL.dll"

                        if flavor = "gpu" then
                            "libGLESv2.dll"
                ]

    check (required |> Seq.forall (fold >> expected.Contains)) "Manifest is missing required native libraries."

    check
        (m["total_bytes"].GetValue<int64>() =
            (files
             |> Seq.sumBy (fun r -> r["bytes"].GetValue<int64>())))
        "Unexpected manifest total size."

    let native = Path.Combine (root, "runtimes", rid, "native")
    check (tree native = expected) "Package native files differ from the complete manifest."

    for file in files do
        bytes native file

    m

let internal verify path out nativeVersion view viewVersion flavor abi rid =
    check
        (List.contains flavor [ "gpu"; "slim" ]
         && abi > 0
         && List.contains rid [ "win-x64"; "osx-arm64" ])
        "Invalid flavor, ABI or RID."

    let doc = read path
    let libs = doc["libraries"].AsObject()
    let targets = doc["targets"].AsObject()

    for e in libs do
        check (field e.Value "type" <> "project") "Published acceptance cannot use a project reference."

        check
            (not (
                (fold e.Key).StartsWith("xantham.", StringComparison.Ordinal)
                || (fold e.Key).StartsWith("fable.ranvier", StringComparison.Ordinal)
            ))
            "Native acceptance cannot reference browser packages."

    let traced = (fold view).EndsWith(".traced", StringComparison.Ordinal)

    let opposing =
        [
            "ranvier.view"
            "ranvier.view.dom"
            "ranvier.view.webcore"
            "ranvier.view.webcore.sdl"
            "ranvier.dom"
        ]
        |> List.map (fun id -> if traced then id else id + ".traced")
        |> Set.ofList

    for group in
        seq {
            yield libs

            for t in targets do
                yield t.Value.AsObject ()
        } do
        check
            (group
             |> Seq.forall (fun e -> not (opposing.Contains (fold (e.Key.Split('/')[0])))))
            "Restore contains opposing normal/traced View or DOM packages."

    let selected =
        targets
        |> Seq.filter (fun t -> t.Key.EndsWith ("/" + rid, StringComparison.Ordinal))
        |> Seq.map (fun t -> t.Value)
        |> Seq.exactlyOne

    entry selected view viewVersion |> ignore
    let dom = if traced then "ranvier.dom.traced" else "ranvier.dom"

    check
        ((selected.AsObject ()
          |> Seq.filter (fun e -> same (e.Key.Split('/')[0]) dom)
          |> Seq.length)
            =
            1)
        "Native contracts must resolve the matching DOM package."

    entry selected "Ranvier.WebCore" nativeVersion
    |> ignore

    let meta = entry selected "Ranvier.WebCore.Native" nativeVersion

    let deps =
        meta["dependencies"].AsObject()
        |> Seq.map (fun kv -> fold kv.Key)
        |> Set.ofSeq

    // The immutable shared-API profiles predate the switch of the default RID package to GPU.
    let legacySlim =
        List.contains
            nativeVersion
            [
                "0.1.0-preview.10"
                "0.1.0-preview.11"
                "0.1.0-preview.14"
                "0.1.0-preview.15"
                "0.1.0-preview.16"
                "0.1.0-preview.17"
            ]

    for target in
        [
            "linux-x64"
            "linux-arm64"
            "osx-arm64"
            "win-x64"
            if legacySlim then "win-arm64" else "Cpu.win-arm64"
        ] do
        let id = "Ranvier.WebCore.Native." + target
        check (deps.Contains (fold id)) "The native meta-package must preserve all five RID dependencies."
        entry selected id nativeVersion |> ignore

    let defaultId = "Ranvier.WebCore.Native." + rid

    let gpu, slim =
        if legacySlim then
            "Ranvier.WebCore.Native.Gpu." + rid, defaultId
        else
            defaultId, "Ranvier.WebCore.Native.Cpu." + rid

    let id = if flavor = "gpu" then gpu else slim
    let selectedPackage = entry selected id nativeVersion

    let defaultSelected = (flavor = "slim") = legacySlim
    let opposingId = if flavor = "slim" then gpu else slim

    for t in targets do
        if not defaultSelected then
            check
                (assets (entry t.Value opposingId nativeVersion)
                 |> List.isEmpty)
                ("Default runtime assets must be suppressed: "
                 + opposingId)
        else
            for kv in t.Value.AsObject () do
                check
                    (not (same (kv.Key.Split('/')[0]) opposingId)
                     || List.isEmpty (assets kv.Value))
                    ((if flavor = "gpu" then
                          "GPU restore selected CPU assets: "
                      else
                          "CPU restore selected GPU assets: ")
                     + opposingId)

    let selectedManifest = manifest doc id nativeVersion flavor rid abi

    if not defaultSelected then
        let otherId, otherFlavor = if flavor = "slim" then gpu, "gpu" else slim, "slim"
        let otherManifest = manifest doc otherId nativeVersion otherFlavor rid abi

        check
            (same (field selectedManifest "webkit") (field otherManifest "webkit")
             && same (field selectedManifest["source"] "commit") (field otherManifest["source"] "commit"))
            "GPU and slim manifests belong to different cohorts."

    let files = records selectedManifest
    let expected = names files
    let prefix = "runtimes/" + rid + "/native/"

    let payload =
        assets selectedPackage
        |> Seq.filter (fun n -> n.StartsWith (prefix, StringComparison.Ordinal))
        |> Seq.map (fun n -> fold (n.Substring prefix.Length))
        |> Set.ofSeq

    check (payload = expected) "The selected native assets do not match the manifest."

    for r in files do
        bytes out r

    let resources =
        tree (Path.Combine (out, "WebKit.resources"))
        |> Set.map (fun p -> "webkit.resources/" + p)

    check
        (resources = Set.filter (fun (n: string) -> n.StartsWith ("webkit.resources/", StringComparison.Ordinal)) expected)
        "Output WebKit resources differ from manifest."

    for lib in [ "libEGL.dll"; "libGLESv2.dll"; "libEGL.dylib"; "libGLESv2.dylib" ] do
        check
            (not (File.Exists (Path.Combine (out, lib)))
             || expected.Contains (fold lib))
            ("Unexpected GPU native library: " + lib)

    obj
        [
            "package", str id
            "version", str nativeVersion
            "flavor", str flavor
            "rid", str rid
            "abi", number abi
            "files", number files.Count
            "output", str out
        ]

let controls =
    command "native-package-controls" {
        description "Exercise the published runtime verifier and Windows GPU package staging"

        stage "exercise package controls" {
            let! suite = Opt.string "--suite" |> Opt.def "all"

            let files =
                [
                    "runtime", "tests/native-packages/test_verify_published_native_runtime.py"
                    "gpu", "tests/native-window/test_gpu_runtime.py"
                ]

            if
                suite <> "all"
                && not (
                    files
                    |> List.exists (fun (name, _) -> name = suite)
                )
            then
                invalidArg "--suite" "Choose all, runtime or gpu."

            let python = if OperatingSystem.IsWindows () then "python" else "python3"

            for name, path in files do
                if suite = "all" || suite = name then
                    Cmd.exec python [ "-I"; path ]
        }
    }

let command =
    command "verify-published-native-runtime" {
        description "Check the exact public native restore graph, package manifests and runtime output"

        stage "verify published native runtime" {
            let! opts =
                [
                    "--assets"
                    "--output"
                    "--native-version"
                    "--view-package"
                    "--view-version"
                    "--flavor"
                ]
                |> Input.traverse (fun k ->
                    Opt.string k
                    |> Opt.required
                    |> Input.map (fun v -> k, v))
                |> Input.map Map.ofList

            and! abi = Opt.int "--abi" |> Opt.required
            and! rid = Opt.string "--rid" |> Opt.def "win-x64"

            Proc.ofAsync (
                async {
                    try
                        let report =
                            verify
                                opts["--assets"]
                                opts["--output"]
                                opts["--native-version"]
                                opts["--view-package"]
                                opts["--view-version"]
                                opts["--flavor"]
                                abi
                                rid

                        Console.WriteLine (report.ToJsonString ())
                    with e ->
                        Console.Error.WriteLine e.Message
                        return raise e
                }
            )
        }
    }
