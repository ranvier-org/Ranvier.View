module Ranvier.View.Build.ViewOracles

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Ranvier.Build

let private field (key: string) (value: JsonElement) =
    value.GetProperty key

let private items (value: JsonElement) =
    value.EnumerateArray () |> Seq.toArray

let private str (value: JsonElement) =
    value.GetString ()

let private name key value =
    field key value |> str

let private load (path: string) =
    JsonDocument.Parse (File.ReadAllBytes path)

let private hash path =
    SHA256.HashData (File.ReadAllBytes path)
    |> Convert.ToHexStringLower
    |> fun s -> s[..15]

let private inv = CultureInfo.InvariantCulture

let private quote (s: string) =
    let b = StringBuilder ("\"")

    for c in s do
        match c with
        | '"' -> b.Append ("\\\"")
        | '\\' -> b.Append ("\\\\")
        | '\b' -> b.Append ("\\b")
        | '\t' -> b.Append ("\\t")
        | '\n' -> b.Append ("\\n")
        | '\f' -> b.Append ("\\f")
        | '\r' -> b.Append ("\\r")
        | _ when c < ' ' || c > '~' -> b.Append("\\u").Append((int c).ToString("x4", inv))
        | _ -> b.Append (c)
        |> ignore

    b.Append('"').ToString()

let private number (v: JsonElement) =
    let x = v.GetDouble ()

    if Math.Truncate x = x then
        (bigint x).ToString(inv)
    else
        x.ToString ("F2", inv)

let private literal (v: JsonElement) =
    match v.ValueKind with
    | JsonValueKind.String ->
        match str v with
        | "NaN" -> "nan"
        | "Infinity" -> "infinity"
        | "-Infinity" -> "-infinity"
        | other -> invalidOp $"Unknown coordinate: {other}"
    | _ ->
        let x = v.GetDouble ()

        number v
        + (if Math.Truncate x = x then ".0" else "")

let private rect value =
    [ "x"; "y"; "width"; "height" ]
    |> List.map (fun k -> field k value |> number)
    |> String.concat ","
    |> fun coordinates -> "[" + coordinates + "]"

let private outcome withRect (v: JsonElement) =
    if v.ValueKind = JsonValueKind.Null then
        "null"
    else
        match v.TryGetProperty ("error") with
        | true, e -> "throws " + str e
        | _ ->
            let node = field "node" v

            let prefix =
                if name "kind" node = "text" then
                    "text:"
                    + name "parent" node
                    + "#"
                    + (field "index" node).GetRawText()
                else
                    name "name" node
                    + "#"
                    + (name "id" node
                       |> Option.ofObj
                       |> Option.defaultValue "")

            let hit =
                prefix
                + "@"
                + name "scope" node
                + ":"
                + (field "offset" v).GetRawText()

            if not withRect then
                hit
            else
                match v.TryGetProperty ("rect") with
                | true, r when r.ValueKind <> JsonValueKind.Null -> hit + " " + rect r
                | _ -> hit + " [null]"

let private platforms =
    [
        "nativeQualified", "Windows", ""
        "nativeQualifiedLinux", "Linux", ".linux"
        "nativeQualifiedDarwin", "macOS", ".darwin"
    ]

let private pair key value =
    quote key + ", " + quote value

let private sortKey (s: string) =
    s.EnumerateRunes ()
    |> Seq.map _.Value
    |> Seq.toList

let private qualifications (add: string -> unit) path binding platform =
    use doc = load path
    let seen = Dictionary<string * string * string, string>()

    for d in field "differences" doc.RootElement |> items do
        let scroll, point, memberName = name "scroll" d, name "point" d, name "member" d
        let native = field "native" d

        let value =
            if scroll = "held" then
                rect native
            else
                outcome (memberName <> "range") native

        let key = scroll, point, memberName

        match seen.TryGetValue key with
        | true, other when other <> value -> invalidOp $"a qualified difference depends on the scale: ('{scroll}', '{point}', '{memberName}')"
        | _ -> seen[key] <- value

    add ""
    add $"/// <summary>The native engine's measured differences on {platform}: \"scroll|point|member\" to the native outcome.</summary>"
    add $"let {binding} ="
    add "    Map.ofList"
    add "        ["

    let keys =
        seen.Keys
        |> Seq.sortBy (fun (s, p, m) -> sortKey s, sortKey p, sortKey m)

    for scroll, point, memberName in keys do
        add (
            "            "
            + pair (String.concat "|" [ scroll; point; memberName ]) seen[(scroll, point, memberName)]
        )

    add "        ]"
    $"{seen.Count} {platform}"

let generateCaret root webcore =
    let fixtures = Path.Combine (webcore, "tests", "fixtures")
    let oraclePath = Path.Combine (fixtures, "caret-hit-oracle.json")

    let qualified suffix =
        Path.Combine (fixtures, $"caret-hit-qualified{suffix}.json")

    let target = Path.Combine (root, "tests", "NativeApi.Conformance")
    use doc = load oraclePath
    let oracle = doc.RootElement
    let browser = name "browser" oracle
    let scales = field "scales" oracle |> items
    let firstScale = scales[0]
    let allCases = field "cases" oracle |> items

    let cases =
        allCases
        |> Array.filter (fun c -> JsonElement.DeepEquals (firstScale, field "scale" c))

    let hits = field "hits" >> items

    for c in allCases do
        let scroll = name "scroll" c

        let twin =
            cases
            |> Array.find (fun t -> name "scroll" t = scroll)

        let same a b =
            [ "position"; "shadowRoots"; "range" ]
            |> List.forall (fun k -> JsonElement.DeepEquals (field k a, field k b))

        let a, b = hits c, hits twin

        if
            a.Length <> b.Length
            || not (Array.forall2 same a b)
        then
            invalidOp ("Chromium differs by scale: " + scroll)

    let lines = ResizeArray<string>()
    let add = lines.Add
    add "// Generated by tools/generate-caret-oracle.py from Ranvier.WebCore tests/fixtures/caret-hit-oracle.json"
    add $"// (sha256 {hash oraclePath}) and the qualified differences"

    for _, _, suffix in platforms do
        let path = qualified suffix
        add $"// {Path.GetFileName path} (sha256 {hash path})"

    add "// Do not edit."
    add "module internal NativeApiConformance.CaretOracle"
    add ""
    add "/// <summary>The Chromium browser version that recorded the oracle.</summary>"
    add $"let browser = {quote browser}"
    add ""
    add "/// <summary>Device scales; Chromium gives the same outcomes at each.</summary>"

    let scale (v: JsonElement) =
        let x = v.GetDouble ()

        if Math.Truncate x = x then
            number v + ".0"
        else
            x.ToString("R", inv).ToLowerInvariant()

    add (
        "let scales = [ "
        + (scales |> Array.map scale |> String.concat "; ")
        + " ]"
    )

    let triples section summary =
        add ""
        add ("/// <summary>" + summary + "</summary>")
        add $"let {section} ="
        add "    ["

        for v in field section oracle |> items do
            let row = items v

            if row.Length <> 3 then
                invalidOp $"Expected three values in {section}"

            add $"        {quote (str row[0])}, {literal row[1]}, {literal row[2]}"

        add "    ]"

    triples "points" "Hit points: name, x and y in CSS pixels of the viewport; NaN and infinities are non-finite cases."
    triples "scrolls" "Requested scrolls: name, left and top."
    add ""

    add
        "/// <summary>Chromium outcomes keyed by the actual scroll offset (\"x,y\"), then point name: position, with shadowRoots, and caretRangeFromPoint.</summary>"

    add "let expected ="
    add "    Map.ofList"
    add "        ["

    for c in cases do
        let key =
            number (field "scrollX" c)
            + ","
            + number (field "scrollY" c)

        add $"            {quote key},"
        add "            Map.ofList"
        add "                ["

        for h in hits c do
            let hit key =
                outcome (key <> "range") (field key h) |> quote

            let values =
                [ "position"; "shadowRoots"; "range" ]
                |> List.map hit
                |> String.concat ", "

            let point = name "name" h |> quote
            add $"                    {point}, ({values})"

        add "                ]"

    add "        ]"
    add ""

    add
        "/// <summary>A held CaretPosition per Chromium: offset, isConnected, data and rectangle, before and after the text shrinks and is removed.</summary>"

    add "let lifetime ="
    add "    ["
    let life = (field "lifetime" oracle)[0]

    for step in [ "before"; "shortened"; "removed" ] do
        let s = field step life
        let offset = (field "offset" s).GetRawText()
        let connected = (field "connected" s).GetBoolean().ToString().ToLowerInvariant()
        let data = name "data" s |> quote
        let rectangle = field "rect" s |> rect |> quote
        add $"        {quote step}, ({offset}u, {connected}, {data}, {rectangle})"

    add "    ]"

    let counts =
        platforms
        |> List.map (fun (binding, platform, suffix) -> qualifications add (qualified suffix) binding platform)

    let chromiumPath = Path.Combine (target, "caret-hit-qualified.chromium-linux.json")
    use chromium = load chromiumPath

    if name "browser" chromium.RootElement <> browser then
        invalidOp "the Chromium Linux differences were measured on another browser"

    let differences =
        (field "differences" chromium.RootElement).EnumerateObject()
        |> Seq.sortBy (fun p -> sortKey p.Name)
        |> Seq.toArray

    add ""

    add
        $"/// <summary>Chromium's measured differences on Linux from the oracle, recorded on Windows (caret-hit-qualified.chromium-linux.json, sha256 {hash chromiumPath}).</summary>"

    add "let chromiumQualifiedLinux ="
    add "    Map.ofList"
    add "        ["

    for p in differences do
        add ("            " + pair p.Name (str p.Value))

    add "        ]"
    add ""
    File.WriteAllText (Path.Combine (target, "CaretOracle.fs"), String.concat "\n" lines)

    let summary =
        String.concat
            ", "
            (counts
             @ [ $"{differences.Length} Chromium on Linux" ])

    let points = (field "points" oracle).GetArrayLength()
    Console.WriteLine ($"CaretOracle.fs: {points} points, {cases.Length} scroll offsets, native qualifications: {summary}")

let private tags =
    [
        "HTMLBaseElement", [ "base" ]
        "HTMLBRElement", [ "br" ]
        "HTMLDataElement", [ "data" ]
        "HTMLDataListElement", [ "datalist" ]
        "HTMLDirectoryElement", [ "dir" ]
        "HTMLDListElement", [ "dl" ]
        "HTMLFontElement", [ "font" ]
        "HTMLHeadingElement", [ "h1"; "h6" ]
        "HTMLHRElement", [ "hr" ]
        "HTMLHtmlElement", [ "html" ]
        "HTMLMapElement", [ "map" ]
        "HTMLMarqueeElement", [ "marquee" ]
        "HTMLMenuElement", [ "menu" ]
        "HTMLMetaElement", [ "meta" ]
        "HTMLModElement", [ "del"; "ins" ]
        "HTMLParamElement", [ "param" ]
        "HTMLPictureElement", [ "picture" ]
        "HTMLPreElement", [ "pre"; "listing"; "xmp" ]
        "HTMLQuoteElement", [ "blockquote"; "q" ]
        "HTMLSelectedContentElement", [ "selectedcontent" ]
        "HTMLSourceElement", [ "source" ]
        "HTMLTimeElement", [ "time" ]
        "HTMLTitleElement", [ "title" ]
    ]

let private emitSetter (emit: string -> unit) iface element tag setter =
    let memberName = name "member" setter
    let prop = element + ".``" + memberName + "``"
    let label = tag + "." + memberName

    let attr =
        if memberName = "httpEquiv" then
            "http-equiv"
        else
            memberName.ToLowerInvariant ()

    let get = $"({element}.getAttribute(\"{attr}\"))"

    let equal check expected actual =
        emit $"equal \"{label} {check}\" {expected} {actual}"

    let assign value =
        emit $"{prop} <- {value}"
        equal "property" value prop

    let reverse first second expected =
        equal "attribute" first get
        emit $"{element}.setAttribute(\"{attr}\", {second})"
        equal "reverse attribute" expected prop

    let kind =
        (field "arguments" setter)[0]
        |> field "idl"
        |> name "name"

    if kind = "boolean" then
        assign "true"
        equal "attribute" "\"\"" get
        emit $"{element}.removeAttribute(\"{attr}\")"
        equal "removal" "false" prop
    else
        let ctype = (field "parameters" setter)[1] |> name "ctype"

        if ctype = "const char*" then
            let first, second =
                match memberName with
                | "href"
                | "src"
                | "cite" -> "\"https://example.invalid/reflection\"", "\"https://example.invalid/reverse\""
                | _ -> "\"native-api-λ\"", "\"reverse-api-β\""

            assign first

            if iface = "HTMLTitleElement" && memberName = "text" then
                equal "text" first (element + ".textContent")
                emit $"{element}.textContent <- {second}"
                equal "reverse text" second prop
            else
                reverse first second second
        else
            let suffix = if ctype = "uint32_t" then "u" else ""
            assign ("3" + suffix)
            reverse "\"3\"" "\"7\"" ("7" + suffix)

let generateReflection model output =
    use doc = load model
    let functions = field "functions" doc.RootElement |> items
    let lines = ResizeArray<string>()

    lines.AddRange
        [
            "// <auto-generated> Static engine conformance from the selected D11 contract. </auto-generated>"
            "module internal NativeApiConformance.Reflection"
            ""
            "open Ranvier.Dom"
            ""
            "let run (document: Document) ="
        ]

    let emit line =
        lines.Add ("    " + line)

    emit "let mutable checks = 0"
    emit "let equal label expected actual ="
    emit "    checks <- checks + 1"
    emit "    if expected <> actual then failwith $\"{label}: expected {expected}, got {actual}\""
    let mutable index = 0

    for iface, elements in tags do
        let setters =
            functions
            |> Array.filter (fun f ->
                name "interface" f = iface
                && name "kind" f = "setter")

        for tag in elements do
            let element = $"element{index}"
            index <- index + 1
            emit $"let {element} = document.createElement(\"{tag}\") :?> {iface}"
            emit $"equal \"{tag} tag\" \"{tag.ToUpperInvariant ()}\" {element}.tagName"

            for setter in setters do
                emitSetter emit iface element tag setter

    for iface, tag, memberName, child in
        [
            "HTMLDataListElement", "datalist", "options", "option"
            "HTMLMapElement", "map", "areas", "area"
        ] do
        emit $"let parent{index} = document.createElement(\"{tag}\") :?> {iface}"
        emit $"let collection{index} = parent{index}.{memberName}"
        emit $"equal \"{tag} initial collection\" 0u collection{index}.length"
        emit $"let child{index} = document.createElement(\"{child}\")"
        emit $"parent{index}.appendChild(child{index}) |> ignore"
        emit $"equal \"{tag} live append\" 1u collection{index}.length"
        emit $"parent{index}.removeChild(child{index}) |> ignore"
        emit $"equal \"{tag} live removal\" 0u collection{index}.length"
        index <- index + 1

    emit "checks"

    Directory.CreateDirectory (Path.GetDirectoryName (Path.GetFullPath output))
    |> ignore

    File.WriteAllText (output, String.concat "\r\n" lines + "\r\n")

let caretCommand root =
    command "generate-caret-oracle" {
        stage "generate caret oracle" {
            let! webcore = Arg.string "WEBCORE"
            Proc.ofAsync (async { generateCaret root webcore })
        }
    }

let reflectionCommand =
    command "generate-native-api-reflection-tests" {
        stage "generate reflection tests" {
            let! model = Arg.string "MODEL"
            and! output = Arg.string "OUTPUT"
            Proc.ofAsync (async { generateReflection model output })
        }
    }
