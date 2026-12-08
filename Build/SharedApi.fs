module Ranvier.View.Build.SharedApi

open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Ranvier.Build
open AnalyzerQualification

let private fixtures = "tests/NativeApi.Conformance/"
let private official = "https://api.nuget.org/v3/index.json"

let private field (j: JsonNode) (k: string) =
    j[k].GetValue<string>()

let internal hash (data: byte[]) =
    Convert.ToHexStringLower (SHA256.HashData data)

let internal counts (p: JsonNode) (target: string) =
    match p["shared_assertions"] with
    | :? JsonObject as o -> o[target].GetValue<int>()
    | v -> v.GetValue<int>()

let private exact (value: string) pattern =
    Regex.IsMatch (value, "\\A(?:" + pattern + ")\\z")

let internal validate (p: JsonNode) =
    check (exact (field p "source_commit") "[0-9a-f]{40}") "Fixture source must be an immutable full commit."

    for key in
        [
            "view_version"
            "backend_version"
            "dom_version"
            "native_version"
            "css_dom_version"
            "css_bindings_version"
            "fsharp_core_version"
            "fable_core_version"
        ] do
        check (exact (field p key) @"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.]+)?") ("Invalid exact package version: " + key)

    for key in
        [
            "native_abi"
            "native_lifetime_assertions"
            "browser_context_assertions"
            "css_escape_oracle"
        ] do
        check (p[key].GetValue<int>() > 0) ("Expected a positive integer for " + key)

    let two (o: JsonObject) =
        o.Count = 2
        && o.ContainsKey ("native")
        && o.ContainsKey ("browser")

    match p["shared_assertions"] with
    | :? JsonObject as s -> check (two s) "Shared counts must name both targets."
    | _ -> ()

    for target in [ "native"; "browser" ] do
        let total = counts p target
        check (total > 0) "Shared assertion counts must be positive."

        if not (isNull p["module_assertions"]) then
            let groups = p["module_assertions"].AsObject()
            check (two groups) "Module counts must name both targets."
            let modules = groups[target].AsObject()

            check
                (modules.Count > 0
                 && modules
                    |> Seq.forall (fun kv ->
                        exact kv.Key "[A-Z0-9_]+(?:[ /][A-Z0-9_]+)*"
                        && kv.Value.GetValue<int>() > 0))
                "Invalid module assertion labels or counts."

            check
                ((modules
                  |> Seq.sumBy (fun kv -> kv.Value.GetValue<int>()))
                    =
                    total)
                "Module assertions differ from the target total."

let internal instrument (src: string) =
    let entries =
        [ for m in Regex.Matches (src, @"let main (?:_|args) =\n") -> m.Value ]

    check
        (not (src.Contains ("OfficialTraceProbe.verify ()"))
         && entries.Length = 1)
        "Expected exactly one original runner entry point."

    src.Replace (
        entries.Head,
        entries.Head
        + "    OfficialTraceProbe.verify ()\n"
    )

let internal sources (project: XDocument) =
    let result =
        [
            for item in project.Descendants (XName.Get "Compile") do
                let name = item.Attribute(XName.Get "Include").Value
                let link = item.Attribute (XName.Get "Link")

                if
                    isNull link
                    && exact name @"[A-Za-z][A-Za-z0-9]*\.fs"
                then
                    yield fixtures + name, name
                else
                    let m =
                        Regex.Match (name, @"\A\.\./([A-Za-z][A-Za-z0-9.]*)/([A-Za-z][A-Za-z0-9]*\.fs)\z")

                    check
                        (m.Success
                         && not (isNull link)
                         && exact link.Value @"[A-Za-z][A-Za-z0-9]*\.fs")
                        "Invalid linked fixture source path."

                    yield
                        "tests/"
                        + m.Groups[1].Value
                        + "/"
                        + m.Groups[2].Value,
                        link.Value
        ]

    check
        (not result.IsEmpty
         && (result |> Seq.map snd |> Set.ofSeq).Count = result.Length)
        "Fixture sources must be nonempty and unique."

    result

let internal contents (project: XDocument) =
    [
        for item in project.Descendants (XName.Get "None") do
            let copy = item.Attribute (XName.Get "CopyToOutputDirectory")

            if
                not (isNull copy)
                && List.contains copy.Value [ "Always"; "PreserveNewest"; "IfDifferent" ]
            then
                let name = item.Attribute(XName.Get "Include").Value

                check
                    (exact name "[A-Za-z0-9_./-]+"
                     && name.Split ('/')
                        |> Array.forall (fun s -> s <> "" && s <> ".." && s <> "."))
                    "Invalid fixture content path."

                yield name, copy.Value
    ]

let internal browserRuntime source output =
    let queue = Queue<string>([ "package.json"; "package-lock.json"; "browser.mjs" ])
    let seen = HashSet<string>(StringComparer.Ordinal)

    while queue.Count > 0 do
        let name = queue.Dequeue ()

        if seen.Add name then
            check (exact name @"[A-Za-z0-9][A-Za-z0-9_.-]*\.(?:mjs|json)") "Invalid browser helper name."
            let bytes: byte[] = source (fixtures + name)
            File.WriteAllBytes (Path.Combine (output, name), bytes)

            if name.EndsWith (".mjs", StringComparison.Ordinal) then
                for m in Regex.Matches (Encoding.UTF8.GetString bytes, """(?:\bfrom\s*|\bimport\s*)['"](\.[^'"\r\n]+)['"]""") do
                    let imported = m.Groups[1].Value

                    check
                        (imported.StartsWith ("./", StringComparison.Ordinal)
                         && imported.EndsWith (".mjs", StringComparison.Ordinal))
                        "Browser import escapes its fixture directory."

                    queue.Enqueue (imported.Substring (2))

let internal verifyAssertions output target variant (profile: JsonNode) =
    let kind = if target = "native" then "NATIVE" else "BROWSER"

    let results =
        Regex.Matches (output, kind + @"_API (.+?) PASS assertions=(\d+)")
        |> Seq.map (fun m -> m.Groups[1].Value, Int32.Parse (m.Groups[2].Value, CultureInfo.InvariantCulture))
        |> List.ofSeq

    let shared =
        results
        |> List.filter (fun (name, _) ->
            not (
                name.Contains ("LIFETIME")
                || name.Contains ("CONTEXT")
            ))

    check
        ((shared |> List.sumBy snd) = counts profile target
         && List.contains ("D11_VIEW_HYPERLINKS", 50) results)
        "Incomplete shared assertions."

    if not (isNull profile["module_assertions"]) then
        let expected = (profile["module_assertions"][target]).AsObject()

        check
            (shared.Length = expected.Count
             && (Map.ofList shared).Count = expected.Count
             && shared
                |> List.forall (fun (k, v) ->
                    expected.ContainsKey (k)
                    && expected[k].GetValue<int>() = v))
            "Incomplete or duplicate module assertions."

    check (output.Contains (kind + "_API D09 TAB PASS")) "Tab traversal did not run."

    let total (part: string) =
        results
        |> List.filter (fun (k, _) -> k.Contains (part))
        |> List.sumBy snd

    if target = "native" then
        let marker =
            "OFFICIAL_TRACE_METADATA PASS expected="
            + (if variant = "traced" then "True" else "False")
            + " assemblies=5"

        check
            (total "LIFETIME" = profile["native_lifetime_assertions"].GetValue<int>()
             && output.Contains ("NATIVE_API TEARDOWN PASS")
             && output.Contains marker)
            "Incomplete native lifetime, teardown or trace checks."
    else
        check
            (total "CONTEXT" = profile["browser_context_assertions"].GetValue<int>()
             && output.Contains (
                 "oracle="
                 + profile["css_escape_oracle"].ToString()
             ))
            "Incomplete browser context/oracle checks."

let internal verifyAot (log: string) path =
    check (Regex.IsMatch (log, @"^\s*Generating native code\s*$", RegexOptions.Multiline)) "Missing native code generation evidence."
    let image = File.ReadAllBytes path

    check
        (image.Length >= 64
         && image[0] = 77uy
         && image[1] = 90uy)
        "Expected a Windows PE executable."

    let offset = int64 (BitConverter.ToUInt32 (image, 60))
    check (offset <= int64 image.Length - 264L) "Invalid PE header offset."
    let i = int offset

    check
        (BitConverter.ToUInt32 (image, i) = 0x4550u
         && BitConverter.ToUInt16 (image, i + 4) = 0x8664us
         && BitConverter.ToUInt16 (image, i + 20) >= 232us
         && BitConverter.ToUInt16 (image, i + 24) = 0x20bus
         && BitConverter.ToUInt32 (image, i + 132) >= 15u)
        "Expected an x64 PE32+ image."

    check (BitConverter.ToUInt64 (image, i + 248) = 0UL) "Claimed native executable has a managed CLR directory."
    let clr = JsonArray ()
    clr.Add (number 0)
    clr.Add (number 0)

    obj
        [
            "sha256", str (hash image)
            "bytes", number image.Length
            "machine", str "x64"
            "clr_directory", clr
            "code_generation", str "Generating native code"
            "publish_log_lf_sha256", str (hash (Encoding.UTF8.GetBytes (log.Replace ("\r\n", "\n"))))
            "publish_log_normalization", str "UTF-8 text with CRLF normalized to LF"
        ]

let internal packageItems (profile: JsonNode) target suffix =
    let items =
        [
            "Ranvier.View" + suffix, "view_version"
            "Ranvier.View.Dom" + suffix, "view_version"
            "Ranvier.Css.Bindings" + suffix, "css_bindings_version"
            if target = "native" then
                "Ranvier.View.WebCore" + suffix, "backend_version"
                "Ranvier.Dom" + suffix, "dom_version"
                "Ranvier.WebCore", "native_version"
                "Ranvier.WebCore.Native", "native_version"
                "Ranvier.Css.Dom" + suffix, "css_dom_version"
            else
                "Fable.Ranvier.Dom" + suffix, "dom_version"
                "Fable.Ranvier.Css.Dom" + suffix, "css_dom_version"
                "Fable.Core", "fable_core_version"
        ]

    [
        for id, k in items do
            yield
                "<PackageReference Include=\""
                + id
                + "\" Version=\"["
                + field profile k
                + "]\"/>"
        if target = "browser" then
            yield
                "<PackageReference Include=\"Ranvier.Dom"
                + suffix
                + "\" Version=\"["
                + field profile "dom_version"
                + "]\" ExcludeAssets=\"all\"/>"
        yield
            "<PackageReference Update=\"FSharp.Core\" Version=\""
            + field profile "fsharp_core_version"
            + "\"/>"
    ]

let internal verifyRestore output variant suffix target commit (doc: JsonNode) =
    for kv in doc["libraries"].AsObject() do
        let id = kv.Key.Split('/')[0]
        let lower = id.ToLowerInvariant ()

        if
            (lower.StartsWith ("ranvier", StringComparison.Ordinal)
             || lower.StartsWith ("fable.ranvier", StringComparison.Ordinal))
            && not (id.StartsWith ("Ranvier.WebCore", StringComparison.Ordinal))
        then
            check (id.EndsWith (".Traced", StringComparison.Ordinal) = (variant = "traced")) "Mixed trace package graph."

        check (field kv.Value "type" = "package") "Published consumer requires packages only."

        let folder =
            Path.Combine (output, "packages", NativePackages.relative (field kv.Value "path"))

        let metadata = NativePackages.read (Path.Combine (folder, ".nupkg.metadata"))
        check (NativePackages.same ((field metadata "source").TrimEnd('/')) official) "Unexpected NuGet package source."

        if
            List.contains
                id
                [
                    "Ranvier.View"
                    "Ranvier.View.Traced"
                    "Ranvier.View.Dom"
                    "Ranvier.View.Dom.Traced"
                    "Ranvier.View.WebCore"
                    "Ranvier.View.WebCore.Traced"
                ]
        then
            let xml =
                XDocument.Load (
                    Directory.EnumerateFiles (folder, "*.nuspec")
                    |> Seq.head
                )

            let origin =
                xml.Descendants ()
                |> Seq.find (fun e -> e.Name.LocalName = "repository")

            let url = origin.Attribute(XName.Get "url").Value.TrimEnd('/')

            let clean =
                if url.EndsWith (".git", StringComparison.Ordinal) then
                    url.Substring (0, url.Length - 4)
                else
                    url

            // Packages released before the repository was renamed to Ranvier.View.NET carry the old URL.
            check
                (origin.Attribute(XName.Get "commit").Value = commit
                 && (NativePackages.same clean "https://github.com/ranvier-org/Ranvier.View.NET"
                     || NativePackages.same clean "https://github.com/ranvier-org/Ranvier.View"))
                "View package commit differs from fixture source."

    if target = "browser" then
        for t in doc["targets"].AsObject() do
            let files id =
                [
                    for item in t.Value.AsObject () do
                        if
                            item.Key.StartsWith (id + suffix + "/", StringComparison.Ordinal)
                            && not (isNull item.Value["compile"])
                        then
                            for f in item.Value["compile"].AsObject() do
                                yield f.Key
                ]

            check
                ((files "Ranvier.Dom"
                  |> List.forall (fun p -> p.EndsWith ("/_._", StringComparison.Ordinal)))
                 && (files "Fable.Ranvier.Dom"
                     |> List.filter (fun p -> p.EndsWith ("/Ranvier.Dom.dll", StringComparison.Ordinal))
                     |> List.length)
                     =
                     1)
                "Native or missing browser DOM assets."
