module Ranvier.View.Build.AnalyzerFeeds

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Xml.Linq
open Ranvier.Build

let private check c message =
    if not c then
        invalidOp message

let private children (node: XElement) name =
    node.Elements ()
    |> Seq.filter (fun e -> e.Name.LocalName = name)

let private attr (node: XElement) name =
    match node.Attribute (XName.Get name) with
    | null -> ""
    | item -> item.Value

let private add (node: XElement) name entries =
    let item = XElement (node.Name.Namespace + name)

    for key, (value: string) in entries do
        item.SetAttributeValue (XName.Get key, value)

    node.Add item
    item

let internal metadata path =
    use zip = ZipFile.OpenRead path

    let entry =
        zip.Entries
        |> Seq.filter (fun item ->
            item.FullName = item.Name
            && item.Name.EndsWith (".nuspec", StringComparison.OrdinalIgnoreCase))
        |> Seq.exactlyOne

    use stream = entry.Open ()
    let root = XDocument.Load(stream).Root
    children root "metadata" |> Seq.exactlyOne

let private packageId path =
    let metadata = metadata path
    (children metadata "id" |> Seq.exactlyOne).Value.Trim()

let private cfg rootConfig output (specs: JsonArray) =
    let same (a: string) b =
        String.Equals (a, b, StringComparison.OrdinalIgnoreCase)

    let fold (s: string) =
        s.ToUpperInvariant ()

    let required = [ "Ranvier.Analyzers"; "Ranvier.Analyzers.Host" ]
    let ids = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let keys = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let owned = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    let location = Ranvier.View.Build.AnalyzerQualification.physicalPath
    let contains = Ranvier.View.Build.AnalyzerQualification.inside
    let output = location output
    let rootConfig = location rootConfig
    check (rootConfig <> output && not (File.Exists output)) "Destination config already exists."
    let doc = XDocument.Load (rootConfig)
    let root = doc.Root
    check (root.Name.LocalName = "configuration") "Expected a NuGet configuration."
    let sources = children root "packageSources" |> Seq.exactlyOne

    let mapping =
        children root "packageSourceMapping"
        |> Seq.exactlyOne

    let existing = children mapping "packageSource" |> Seq.toList

    check
        (existing.Length =
            (existing
             |> Seq.distinctBy (fun n -> fold (attr n "key"))
             |> Seq.length))
        "Duplicate package source mapping."

    for source in existing do
        let key = attr source "key"

        for item in children source "package" do
            let id = attr item "pattern"

            if id <> "" && id.IndexOfAny ([| '*'; '?' |]) < 0 then
                match owned.TryGetValue id with
                | true, prev when not (same prev key) -> invalidOp ("Ambiguous exact package mapping: " + id)
                | _ -> owned[id] <- key

    let packages = JsonObject ()

    for spec in specs do
        let key = spec["key"].GetValue<string>()
        let path = spec["path"].GetValue<string>()

        check
            (not (
                String.IsNullOrWhiteSpace key
                || String.IsNullOrWhiteSpace path
            ))
            "Missing private source name or directory."

        check (keys.Add key) ("Duplicate private feed key: " + key)
        let feed = location path

        for cache in
            [
                Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.UserProfile), ".nuget/packages")
                Environment.GetEnvironmentVariable ("NUGET_PACKAGES")
            ] do
            check
                (String.IsNullOrEmpty cache
                 || not (contains cache feed))
                "Private source cannot point into a NuGet machine/package cache."

        let actual =
            HashSet<string>(
                Directory.EnumerateFiles (feed, "*.nupkg")
                |> Seq.map packageId,
                StringComparer.OrdinalIgnoreCase
            )

        let privateIds = spec["packageIds"].AsArray()
        check (privateIds.Count > 0) "Expected at least one private package ID."

        match
            children sources "add"
            |> Seq.tryFind (fun s -> same (attr s "key") key)
        with
        | Some item -> check (location (attr item "value") = feed) "Private source key already names a different source."
        | None ->
            add sources "add" [ "key", key; "value", feed ]
            |> ignore

        let owner =
            children mapping "packageSource"
            |> Seq.tryFind (fun s -> same (attr s "key") key)
            |> Option.defaultWith (fun () -> add mapping "packageSource" [ "key", key ])

        for value in privateIds do
            let id = value.GetValue<string>()
            check (Regex.IsMatch (id, @"\A[A-Za-z0-9_.-]+\z")) "Private package IDs must be exact IDs."
            check (ids.Add id) ("Duplicate private package ID: " + id)
            check (actual.Contains id) ("Private feed does not contain " + id)

            match owned.TryGetValue id with
            | true, prev ->
                check
                    (same prev key)
                    ("Package is already mapped to another source: "
                     + id)
            | _ ->
                add owner "package" [ "pattern", id ] |> ignore
                owned[id] <- key

            let route = JsonObject ()
            route["source"] <- JsonValue.Create key
            route["path"] <- JsonValue.Create feed
            packages[id] <- route

    check (required |> List.forall ids.Contains) "Private feeds must own the exact analyzer package IDs."

    Directory.CreateDirectory (Path.GetDirectoryName output)
    |> ignore

    use stream =
        new FileStream (output, FileMode.CreateNew, FileAccess.Write, FileShare.None)

    doc.Save stream
    let result = JsonObject ()
    result["path"] <- JsonValue.Create output
    result["privatePackages"] <- packages
    Console.WriteLine (result.ToJsonString ())

let repository =
    command "analyzer-repository-feed" {
        description "Preserve repository feeds and map exact package IDs to qualified local packages"

        stage "write private NuGet config" {
            let! root =
                Opt.string "--root-config"
                |> Opt.def "nuget.config"

            and! output = Opt.string "--output" |> Opt.required
            and! specs = Opt.stringOption "--private-feeds"

            Proc.ofAsync (
                async {
                    let json =
                        match specs with
                        | Some path -> File.ReadAllText path
                        | None ->
                            """[{"key":"private-analyzers","path":"artifacts/feed","packageIds":["Ranvier.Analyzers","Ranvier.Analyzers.Host"]},{"key":"private-dom","path":"artifacts/core-feed","packageIds":["Ranvier.Dom","Fable.Ranvier.Dom","Ranvier.Dom.Traced","Fable.Ranvier.Dom.Traced"]}]"""

                    try
                        cfg root output (JsonNode.Parse(json).AsArray())
                    with error ->
                        Console.Error.WriteLine error.Message
                        return raise error
                }
            )
        }
    }

let producer =
    command "analyzer-producer-feed" {
        description "Write the isolated NuGet configuration for building the analyzer pair"

        stage "write the analyzer producer feed" {
            let! feed = Opt.string "--feed" |> Opt.required
            and! destination = Opt.string "--output" |> Opt.required

            Proc.ofAsync (
                async {
                    let root = XElement (XName.Get "configuration")
                    let sources = add root "packageSources" []
                    add sources "clear" [] |> ignore
                    let privateSource = "ranvier-analyzer-feed"

                    add sources "add" [ "key", privateSource; "value", Path.GetFullPath feed ]
                    |> ignore

                    add sources "add" [ "key", "nuget.org"; "value", "https://api.nuget.org/v3/index.json" ]
                    |> ignore

                    let mappings = add root "packageSourceMapping" []
                    add mappings "clear" [] |> ignore
                    let privateMapping = add mappings "packageSource" [ "key", privateSource ]

                    for id in [ "Ranvier.Analyzers"; "Ranvier.Analyzers.Host" ] do
                        add privateMapping "package" [ "pattern", id ]
                        |> ignore

                    let fallback = add mappings "packageSource" [ "key", "nuget.org" ]

                    add fallback "package" [ "pattern", "*" ]
                    |> ignore

                    Directory.CreateDirectory (Path.GetDirectoryName (Path.GetFullPath destination))
                    |> ignore

                    root.Save (destination: string)
                }
            )
        }
    }
