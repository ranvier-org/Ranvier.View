module Ranvier.View.Checks.DomGenerator

// Asserts deterministic full HTML and SVG output and coverage, typed native members and events, policy exclusions
// and corrupt-catalogue rejection over the generator's output.
// Usage: ./build.sh check-dom-generator
open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

exception CheckFailed of string

let check (condition: bool) (message: string) =
    if not condition then
        raise (CheckFailed message)

let root =
    (Path.GetFullPath (Path.Combine (__SOURCE_DIRECTORY__, "../../../tools/Ranvier.Dom.Generate")))

let repositoryRoot = Path.GetFullPath (Path.Combine (root, "..", ".."))
let generatorProject = Path.Combine (root, "Ranvier.Dom.Generate.fsproj")

/// Reads a file as text with LF line endings.
let readText (path: string) =
    File.ReadAllText(path).Replace("\r\n", "\n")

let flatten (text: string) =
    Regex.Replace (text, @"\s+", " ")

/// The number of non-overlapping occurrences of the substring.
let count (part: string) (text: string) =
    let rec go (from: int) acc =
        match text.IndexOf (part, from, StringComparison.Ordinal) with
        | -1 -> acc
        | at -> go (at + part.Length) (acc + 1)

    go 0 0

let matches (pattern: string) (text: string) =
    [ for m in Regex.Matches (text, pattern) -> m ]

let group (index: int) (m: Match) =
    m.Groups[index].Value

let sameBytes (a: string) (b: string) =
    File.ReadAllBytes a = File.ReadAllBytes b

/// Runs the generator; returns its exit code, standard output and standard error.
let generate (args: string list) =
    let info =
        ProcessStartInfo (
            "dotnet",
            [ "run"; "--project"; generatorProject; "-c"; "Release" ]
            @ args,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    use proc = Process.Start info
    let stderr = proc.StandardError.ReadToEndAsync ()
    let stdout = proc.StandardOutput.ReadToEnd ()
    proc.WaitForExit ()
    proc.ExitCode, stdout, stderr.Result

let rec copyDirectory (source: string) (target: string) =
    Directory.CreateDirectory target |> ignore

    for file in Directory.GetFiles source do
        File.Copy (file, Path.Combine (target, Path.GetFileName file))

    for directory in Directory.GetDirectories source do
        copyDirectory directory (Path.Combine (target, Path.GetFileName directory))

let jsonArray (node: JsonNode) =
    node.AsArray () |> Seq.toList

let run (folder: string) =
    let first = Path.Combine (folder, "first.fs")
    let second = Path.Combine (folder, "second.fs")

    for target in [ first; second ] do
        let code, stdout, stderr = generate [ "--"; target ]
        check (code = 0) (stdout + stderr)

    check (sameBytes first second) "regeneration must be byte-identical"

    check
        (sameBytes (Path.ChangeExtension (first, ".TagTypes.fs")) (Path.ChangeExtension (second, ".TagTypes.fs")))
        "tag interface regeneration must be byte-identical"

    for output, committed in
        [
            first, "src/Ranvier.View.Dom/Generated/Html.fs"
            Path.Combine (folder, "firstTemplate.fs"), "src/Ranvier.View/Generated/HtmlTemplate.fs"
            Path.Combine (folder, "firstTemplateSugar.fs"), "src/Ranvier.View/Generated/HtmlTemplateSugar.fs"
            Path.Combine (folder, "firstDsl.fs"), "src/Ranvier.View/Generated/HtmlDsl.fs"
            Path.Combine (folder, "firstSvgDsl.fs"), "src/Ranvier.View/Generated/SvgDsl.fs"
            Path.ChangeExtension (first, ".TagTypes.fs"), "experiments/Ranvier.View.Twin/Generated/TagTypes.fs"
        ] do
        check (readText output = readText (Path.Combine (repositoryRoot, committed))) (committed + " must equal the generator's output")

    let text = readText first
    let tagTypes = readText (Path.ChangeExtension (first, ".TagTypes.fs"))
    check (tagTypes.Contains "\"input\", \"HTMLInputElement\"") "tag dispatch preserves the concrete input interface"
    check (tagTypes.Contains "\"svg\", \"SVGSVGElement\"") "tag dispatch preserves the concrete SVG root interface"
    check (not (tagTypes.Contains "Fable.Core.TS")) "tag dispatch must not retain runtime browser binding references"
    check (text.Contains "[<RequireQualifiedAccess>]\nmodule Ranvier.View.Dom.Generated.Html\n") "Generated.Html requires qualified access"
    check (text.Contains "module Authoring =") "generate overloaded authoring helpers"
    check (text.Contains "static member inline") "static member inline in text"
    check (text.Contains "module Program =") "generate the bound Program element authoring surface"

    let program =
        text.Substring (
            text.IndexOf "module Program ="
            + "module Program =".Length
        )

    check (count "let inline " program = 112) "every HTML tag needs one inline Program constructor"
    check (count "Typed.programElement " program = 112) "bound constructors must inline the typed Program path"
    check (text.Contains "Typed.Modifier<Dom.HTMLDivElement> array") "Typed.Modifier<Dom.HTMLDivElement> array in text"
    check (program.Contains "Representation.Program.View array") "Representation.Program.View array in program"

    check (not (text.Contains "Typed.Modifier<Dom.HTMLDivElement> list")) "Typed.Modifier<Dom.HTMLDivElement> list not in text"

    check (not (program.Contains "Representation.Program.View list")) "Representation.Program.View list not in program"

    check (program.Contains "Typed.programElement (HtmlTag \"br\") modifiers [||]") "Typed.programElement (HtmlTag \"br\") modifiers [||] in program"

    check (text.Contains "Dom.HTMLInputElement") "Dom.HTMLInputElement in text"
    check (text.Contains "Dom.InputEvent -> unit") "Dom.InputEvent -> unit in text"

    for widened in [ "Abort"; "Error"; "Input"; "Progress"; "Resize" ] do
        check
            (text.Contains $"let on{widened}<'native when 'native :> Dom.HTMLElement> (handler: Dom.Event -> unit)")
            $"on{widened} takes a plain Event, which every dispatch of it satisfies"

    check (text.Contains "Dom.FileList") "the file list uses the shared contract"

    check
        (not (text.Contains "BrowserDom")
         && not (text.Contains "Fable.Core.TS"))
        "generated helpers must compile without browser binding dependencies"

    check (text.Contains "let ``files`` (") "let ``files`` ( in text"
    check (not (text.Contains "let filesStatic")) "let filesStatic not in text"
    check (not (text.Contains "let formStatic")) "let formStatic not in text"
    let coverageFile = Path.ChangeExtension (first, ".coverage.json")
    use coverageDocument = JsonDocument.Parse (readText coverageFile)
    let coverage = coverageDocument.RootElement

    let tags =
        coverage.GetProperty("tags").EnumerateArray()
        |> Seq.toList

    check (tags.Length > 100) "full HTML tag map must be generated"

    check
        (tags
         |> List.exists (fun tag ->
             tag.GetProperty("tag").GetString() = "br"
             && tag.GetProperty("isVoid").GetBoolean()))
        "br is a void tag in coverage"

    check
        ([
            "div"
            "button"
            "input"
            "select"
            "option"
            "textarea"
            "img"
            "br"
            "article"
         ]
         |> List.forall (fun tag -> text.Contains ("let ``" + tag + "`` ")))
        "every listed tag has a constructor"

    check
        (text.Contains "let onClick "
         && text.Contains "Dom.MouseEvent -> unit")
        "let onClick and Dom.MouseEvent -> unit in text"

    check (sameBytes coverageFile (Path.ChangeExtension (second, ".coverage.json"))) "coverage must be byte-identical"

    check
        (coverage.GetProperty("omissions").EnumerateArray()
         |> Seq.exists (fun item -> item.GetProperty("reason").GetString().Contains "unsupported type"))
        "an omission names an unsupported type"

    check (coverage.GetProperty("attributeCount").GetInt32() = 34) "attributeCount = 34"
    check (coverage.GetProperty("authoringHelperCount").GetInt32() = 14) "authoringHelperCount = 14"

    check (not (String.IsNullOrEmpty (coverage.GetProperty("authoringPolicySha256").GetString()))) "authoringPolicySha256 is set"

    check (not (String.IsNullOrEmpty (coverage.GetProperty("attributePolicySha256").GetString()))) "attributePolicySha256 is set"

    check
        (text.Contains "module Attrs ="
         && text.Contains "let classReactive")
        "module Attrs and let classReactive in text"

    check (text.Contains "Typed.reactiveBooleanAttribute \"disabled\"") "Typed.reactiveBooleanAttribute \"disabled\" in text"

    check (text.Contains "Typed.reactiveAriaBooleanAttribute \"aria-expanded\"") "Typed.reactiveAriaBooleanAttribute \"aria-expanded\" in text"

    check
        (not (text.Contains "let innerHTMLStatic")
         && not (text.Contains "let outerHTMLStatic"))
        "innerHTMLStatic and outerHTMLStatic not in text"

    let tampered = Path.Combine (folder, "tampered")
    copyDirectory (Path.Combine (root, "bin/Release/net10.0/xantham")) (Path.Combine (tampered, "xantham"))
    let payload = Path.Combine (tampered, "xantham/declarations.json.br")
    let data = File.ReadAllBytes payload
    data[data.Length - 1] <- data[data.Length - 1] ^^^ 1uy
    File.WriteAllBytes (payload, data)
    let code, stdout, stderr = generate [ "--no-build"; "--"; first; tampered ]

    check
        (code <> 0
         && stderr.Contains "Catalogue hash mismatch")
        (stdout + stderr)

    check (sameBytes first second) "rejection must preserve existing output"
    let policyPath = Path.Combine (root, "attributes.json")
    let originalPolicy = File.ReadAllBytes policyPath

    try
        for invalidName in [ ""; "1title"; "-title"; "title١" ] do
            let policy = JsonNode.Parse (Text.Encoding.UTF8.GetString originalPolicy)
            policy.["groups"].[0].["entries"].[0].["name"] <- JsonValue.Create invalidName
            File.WriteAllText (policyPath, policy.ToJsonString ())
            let code, stdout, stderr = generate [ "--no-build"; "--"; first ]

            check
                (code <> 0
                 && stderr.Contains "Invalid attribute policy name")
                (stdout + stderr)

            check (sameBytes first second) "invalid policy must preserve existing output"
    finally
        File.WriteAllBytes (policyPath, originalPolicy)

    let authoringPath = Path.Combine (root, "authoring.json")
    let originalAuthoring = File.ReadAllBytes authoringPath

    try
        for name in [ "files"; "form"; "missingMember" ] do
            let policy = JsonNode.Parse (Text.Encoding.UTF8.GetString originalAuthoring)
            policy.["properties"].[1].["members"] <- JsonArray (JsonValue.Create name)
            File.WriteAllText (authoringPath, policy.ToJsonString ())
            let code, _, _ = generate [ "--no-build"; "--"; first ]
            check (code <> 0) "unsafe, readonly and missing properties must be rejected"
            check (sameBytes first second) "invalid authoring policy must preserve existing output"
    finally
        File.WriteAllBytes (authoringPath, originalAuthoring)

    let definitionsPath = Path.Combine (root, "svg/definitions.xml")
    let originalDefinitions = File.ReadAllBytes definitionsPath

    try
        let tamperedDefinitions = Array.copy originalDefinitions

        tamperedDefinitions[tamperedDefinitions.Length / 2] <-
            tamperedDefinitions[tamperedDefinitions.Length / 2]
            ^^^ 1uy

        File.WriteAllBytes (definitionsPath, tamperedDefinitions)
        let code, stdout, stderr = generate [ "--no-build"; "--"; first ]

        check
            (code <> 0
             && stderr.Contains "SVG definitions hash mismatch: master/definitions.xml")
            (stdout + stderr)

        check (sameBytes first second) "tampered SVG definitions must preserve existing output"
    finally
        File.WriteAllBytes (definitionsPath, originalDefinitions)

    let template = Path.Combine (folder, "firstTemplate.fs")
    let templateSecond = Path.Combine (folder, "secondTemplate.fs")
    check (sameBytes template templateSecond) "template catalogue must be byte-identical"
    let ttext = readText template
    check (ttext.StartsWith "// <auto-generated>") "template output starts with // <auto-generated>"

    check (ttext.Contains "[<AutoOpen>]\nmodule Ranvier.View.HtmlTemplate\n") "template output declares the AutoOpen HtmlTemplate module"

    check (coverage.GetProperty("templateTagCount").GetInt32() = 112) "templateTagCount = 112"

    let entries =
        jsonArray (JsonNode.Parse(readText policyPath).["groups"])
        |> List.collect (fun group -> jsonArray group["entries"])

    check (coverage.GetProperty("templateAttributeCount").GetInt32() = entries.Length) "templateAttributeCount = policy entries"
    let overloads = Map [ "string", 6; "boolean", 3; "ariaBoolean", 6 ]
    let dataAria = 2 * 3

    let attributeParts =
        (matches @"TemplateParts\.(?:attribute|optionalAttribute|readAttribute|sourceAttribute)\b" ttext).Length

    check
        (attributeParts =
            (entries
             |> List.sumBy (fun entry -> overloads[entry["kind"].GetValue<string>()]))
            + dataAria)
        "string and ARIA attributes need six overloads, booleans three"

    let childReplacing =
        set
            [
                "HTMLAnchorElement", "text"
                "HTMLOptionElement", "text"
                "HTMLTitleElement", "text"
                "HTMLScriptElement", "text"
                "HTMLOutputElement", "value"
                "HTMLOutputElement", "defaultValue"
                "HTMLTextAreaElement", "defaultValue"
            ]

    let templateOmissions =
        coverage.GetProperty("templateOmissions").EnumerateArray()
        |> Seq.filter (fun item -> item.GetProperty("reason").GetString() = "setter replaces child nodes")
        |> Seq.map (fun item -> item.GetProperty("owner").GetString(), item.GetProperty("memberName").GetString())
        |> set

    check (templateOmissions = childReplacing) "child-replacing setters are template coverage omissions"

    for owner, name in childReplacing do
        check
            (not (
                ttext.Contains (
                    "member _.``"
                    + name
                    + "``<'native when 'native :> Dom."
                    + owner
                    + ">"
                )
            ))
            ("template omits child-replacing setter "
             + owner
             + "."
             + name)

        check
            (text.Contains ("node.``" + name + "`` <- value")
             || text.Contains (
                 "Native.setExpando (box node) \""
                 + name
                 + "\" value"
             ))
            ("Html.fs keeps setter " + owner + "." + name)

    check (not (ttext.Contains "type Groups.TitleProperties<'inst> with")) "no TitleProperties group"

    check
        (ttext.Contains "member _.``value``<'native when 'native :> Dom.HTMLTextAreaElement>(value: string)")
        "value stays on owners whose setter keeps child nodes"

    let templatePropertyCount = coverage.GetProperty("templatePropertyCount").GetInt32()

    check
        (templatePropertyCount =
            (matches @"Typed\.staticProperty\s+\(fun\s+\(node: 'native\)" text).Length
            - childReplacing.Count)
        "every shared settable property, except child-replacing setters, needs a template part"

    for fn in [ "property"; "readProperty"; "sourceProperty" ] do
        check
            ((matches (@"TemplateParts\." + fn + @"\b") ttext).Length = templatePropertyCount)
            "every property needs value, reader and source overloads"

    check
        (coverage.GetProperty("templateEventCount").GetInt32() = (matches @"TemplateParts\.event\b" ttext).Length)
        "templateEventCount = TemplateParts.event calls"

    check
        (ttext.Contains "type Groups.TextAreaAttributes<'inst> with"
         && ttext.Contains "member _.TextArea: Groups.TextAreaAttributes<'inst>")
        "TextAreaAttributes group and its member"

    check (not (ttext.Contains "Textarea")) "template attribute groups take the native type's group name"
    check (text.Contains "    module Textarea =") "Html.Attrs keeps the policy module names"

    check
        (ttext.Contains "member _.``div`` (parts: Part<Dom.HTMLDivElement, 'inst> array) (children: TemplateView<'inst> array)")
        "template div member"

    check (ttext.Contains "member _.``br``(parts: Part<Dom.HTMLBRElement, 'inst> array) : TemplateView<'inst>") "template br member"

    check (ttext.Contains "type Groups.InputProperties<'inst> with") "InputProperties group"

    check
        (ttext.Contains "member _.onClick<'native when 'native :> Dom.Element>(handler: 'inst -> Dom.PointerEvent -> unit)")
        "template onClick member"

    check
        (ttext.Contains "TemplateParts.readAttribute \"aria-expanded\" (fun instance -> Some (TemplateParts.ariaText (read instance)))")
        "template aria-expanded reader"

    // The formatter wraps a property call over 150 columns onto one line per argument.
    let flat = flatten ttext

    check
        (flat.Contains "TemplateParts.readProperty (PropertyHtml.text \"class\")")
        "TemplateParts.readProperty (PropertyHtml.text \"class\") in flat"

    check
        (flat.Contains "TemplateParts.readProperty PropertyHtml.childText (fun (node: 'native) (value: string) -> node.``value`` <- value) read")
        "textarea value childText reader in flat"

    let sugar = Path.Combine (folder, "firstTemplateSugar.fs")
    let sugarSecond = Path.Combine (folder, "secondTemplateSugar.fs")
    check (sameBytes sugar sugarSecond) "template sugar must be byte-identical"
    let stext = readText sugar
    check (stext.StartsWith "// <auto-generated>") "sugar output starts with // <auto-generated>"

    check
        (stext.Contains "namespace Ranvier.View.Sugar\n"
         && stext.Contains "module Elements ="
         && stext.Contains "Obsolete(\"Use Ranvier.View.Dsl instead.\")")
        "sugar namespace, Elements module, and Obsolete marker"

    let sflat = flatten stext

    let explicitElements =
        matches
            @"member _\.``([a-z0-9]+)`` ?\(parts: Part<(Dom\.\w+), 'inst> array\)( \(children: TemplateView<'inst> array\))? : TemplateView<'inst>"
            flat
        |> List.map (fun m -> group 1 m, (group 2 m, group 3 m = ""))
        |> Map.ofList

    check (coverage.GetProperty("templateTagClassCount").GetInt32() = 112) "templateTagClassCount = 112"

    let classes =
        matches
            @"type (\w+'?)<'i> private \(ps: Part<(Dom\.\w+), 'i> array, primary: unit\) = inherit (Element<(Dom\.\w+), 'i>|VoidElement<'i>)"
            sflat
        |> List.map (fun m -> group 1 m, group 2 m, group 3 m, group 4 m)

    check (classes.Length = 112) "every HTML tag needs one tag class"
    check (count "new([<ParamArray>] ps: Part<" sflat = 112) "every tag class needs a public ParamArray constructor"

    check
        ((classes
          |> List.map (fun (name, _, _, _) -> name)
          |> List.filter _.EndsWith("'")
          |> set)
            =
            set [ "base'"; "option'" ])
        "exactly base and option take an apostrophe"

    let sugaredElements =
        classes
        |> List.map (fun (name, native, baseClass, _) -> name.TrimEnd '\'', (native, baseClass = "VoidElement<'i>"))
        |> Map.ofList

    check
        (sugaredElements = explicitElements)
        $"tag classes must match HtmlTemplate.fs in native type and void form: %A{Set.difference
                                                                                      (set (Map.toList sugaredElements)
                                                                                       + set (Map.toList explicitElements))
                                                                                      (Set.intersect (set (Map.toList sugaredElements)) (set (Map.toList explicitElements)))}"

    check
        (explicitElements.Count = 112
         && sugaredElements.Count = 112)
        "112 explicit elements and 112 tag classes"

    for name, native, _, elementNative in classes do
        if elementNative <> "" then
            check
                (elementNative = native)
                (name
                 + ": Element's native type must equal the parts'")

    // Compares with whitespace removed.
    let squeeze (text: string) =
        Regex.Replace (text, @"\s+", "")

    let squeezed = squeeze stext

    check
        (squeezed.Contains (
            squeeze "type div<'i> private (ps: Part<Dom.HTMLDivElement, 'i> array, primary: unit) = inherit Element<Dom.HTMLDivElement, 'i>(Div, ps)"
        ))
        "div tag class"

    check
        (squeezed.Contains (
            squeeze
                "type br<'i> private (ps: Part<Dom.HTMLBRElement, 'i> array, primary: unit) = inherit VoidElement<'i>(TemplateParts.element (HtmlTag \"br\") ps [||])"
        ))
        "br tag class"

    let handwrittenSugar =
        readText (Path.Combine (root, "../../src/Ranvier.View/TemplateSugar.fs"))

    let names pattern =
        [
            for m in Regex.Matches (handwrittenSugar, pattern, RegexOptions.Multiline) -> m.Groups[1].Value
        ]
        |> set

    let freeNames =
        names @"^    let (?:inline )?(?:internal )?(\w+)"
        + names @"^    type (?:private )?(\w+)"
        + names @"^    module (\w+)"

    let collidingClasses =
        Set.intersect
            (classes
             |> List.map (fun (name, _, _, _) -> name)
             |> set)
            freeNames

    check collidingClasses.IsEmpty $"a tag class would collide with a Builders name %A{Set.toList collidingClasses}"

    let dsl = Path.Combine (folder, "firstDsl.fs")
    let dslSecond = Path.Combine (folder, "secondDsl.fs")
    check (sameBytes dsl dslSecond) "dsl output must be byte-identical"
    let dtext = readText dsl
    check (dtext.StartsWith "// <auto-generated>") "dsl output starts with // <auto-generated>"

    check
        (dtext.Contains "namespace Ranvier.View.Dsl\n"
         && dtext.Contains "module Props ="
         && dtext.Contains "module Elements ="
         && dtext.Contains "DslProps.setExpando")
        "dsl namespace, Props/Elements modules, and DslProps.setExpando"

    let dflat = flatten dtext

    let dslClasses =
        matches
            @"type (\w+'?)<'i> private \(ps: Part<(Dom\.\w+), 'i> array, primary: unit\) = inherit (HtmlElement<(Dom\.\w+), 'i>|HtmlVoidElement<(Dom\.\w+), 'i>)"
            dflat
        |> List.map (fun m -> group 1 m, group 2 m, group 3 m, group 4 m, group 5 m)

    check (dslClasses.Length = 112) "every HTML tag needs one DSL tag class"
    check (count "new([<ParamArray>] ps: Part<" dflat = 112) "every DSL tag class needs a public ParamArray constructor"

    check
        ((dslClasses
          |> List.map (fun (name, _, _, _, _) -> name)
          |> List.filter _.EndsWith("'")
          |> set)
            =
            set [ "base'"; "option'" ])
        "exactly base and option take an apostrophe in HtmlDsl"

    let dslElements =
        dslClasses
        |> List.map (fun (name, native, baseClass, _, _) -> name.TrimEnd '\'', (native, baseClass.StartsWith "HtmlVoidElement<"))
        |> Map.ofList

    check
        (dslElements = explicitElements
         && dslElements.Count = 112)
        "DSL tag classes must match HtmlTemplate.fs in native type and void form"

    for name, native, _, htmlElNative, voidElNative in dslClasses do
        let elementNative = if htmlElNative <> "" then htmlElNative else voidElNative

        check
            (elementNative = native)
            (name
             + ": DSL base class native type must equal the parts'")

    let dsqueezed = squeeze dtext

    check
        (dsqueezed.Contains (
            squeeze
                "type div<'i> private (ps: Part<Dom.HTMLDivElement, 'i> array, primary: unit) = inherit HtmlElement<Dom.HTMLDivElement, 'i>(Div, ps)"
        ))
        "DSL div tag class"

    check
        (dsqueezed.Contains (
            squeeze
                "type br<'i> private (ps: Part<Dom.HTMLBRElement, 'i> array, primary: unit) = inherit HtmlVoidElement<Dom.HTMLBRElement, 'i>(TemplateParts.element (HtmlTag \"br\") ps [||])"
        ))
        "DSL br tag class"

    let handwrittenDsl = readText (Path.Combine (root, "../../src/Ranvier.View/Dsl.fs"))

    let dslNames pattern =
        [
            for m in Regex.Matches (handwrittenDsl, pattern, RegexOptions.Multiline) -> m.Groups[1].Value
        ]
        |> set

    let dslFreeNames =
        dslNames @"^    let (?:inline )?(?:internal )?(\w+)"
        + dslNames @"^    type (?:private )?(\w+)"
        + dslNames @"^    module (\w+)"

    let collidingDslClasses =
        Set.intersect
            (dslClasses
             |> List.map (fun (name, _, _, _, _) -> name)
             |> set)
            dslFreeNames

    check collidingDslClasses.IsEmpty $"a DSL tag class would collide with a Builders name %A{Set.toList collidingDslClasses}"

    let svgDsl = Path.Combine (folder, "firstSvgDsl.fs")
    check (sameBytes svgDsl (Path.Combine (folder, "secondSvgDsl.fs"))) "SVG DSL output must be byte-identical"
    let svgText = readText svgDsl

    check
        (svgText.StartsWith "// <auto-generated>"
         && svgText.Contains "namespace Ranvier.View.Dsl\n"
         && svgText.Contains "[<AutoOpen>]\nmodule SvgElements =\n#if FABLE_COMPILER\n    do Ranvier.View.Representation.acceptSvgNames ()\n")
        "the SVG DSL module accepts the case-sensitive SVG names when it loads under Fable"

    let svgFlat = flatten svgText

    let svgClassMatches =
        matches
            @"type (\w+'?)<'i> private \(ps: Part<(Dom\.\w+), 'i> array, primary: unit\) = inherit (SvgElement|SvgPresentationElement)<(Dom\.\w+), 'i>\(\(HtmlTag ""(\w+)""\), ps\) do Ranvier\.View\.Departures\.enableSvg \(\) new\(\[<ParamArray>\] ps: Part<(Dom\.\w+), 'i> array\) = \1<'i> ?\(ps, \(\)\)"
            svgFlat

    let svgClasses =
        svgClassMatches
        |> List.map (fun m -> group 1 m, (group 5 m, group 2 m), [ group 4 m; group 6 m ])

    let svgBases =
        svgClassMatches
        |> List.map (fun m -> group 1 m, group 3 m)
        |> Map.ofList

    check (coverage.GetProperty("svgTagCount").GetInt32() = 63) "svgTagCount = 63"

    check
        (svgClasses.Length = 63
         && count "type " svgFlat = 64)
        "every SVG tag needs one DSL tag class over SvgElement or SvgPresentationElement, beside SvgPresentationElement"

    for name, (_, native), natives in svgClasses do
        check
            (natives |> List.forall ((=) native))
            (name
             + ": the SVG base class and constructor take the parts' native type")

    // SVG attribute members: each class's member names, mapped to the attribute written and the overload arguments.
    let svgBlocks =
        Regex.Split (svgText, @"(?=^    (?:\[<AbstractClass>\]\n    )?type )", RegexOptions.Multiline)
        |> Array.choose (fun block ->
            let name = Regex.Match (block, @"^    (?:\[<AbstractClass>\]\n    )?type (\w+'?)<")

            if name.Success then
                Some (name.Groups[1].Value, block)
            else
                None)
        |> Map.ofArray

    let svgMembers (className: string) =
        check (svgBlocks.ContainsKey className) $"SvgDsl.fs declares {className}"

        matches @"static member ``(\w+'?)``\((\w+: [^)]*)\) : Part<[^>]*> =\s+TemplateParts\.(\w+) ""([^""]+)""" svgBlocks[className]
        |> List.groupBy (group 1)
        |> List.map (fun (memberName, overloads) ->
            let attributes = overloads |> List.map (group 4) |> List.distinct
            check (attributes.Length = 1) $"{className}.{memberName} writes one attribute: %A{attributes}"
            memberName, (attributes.Head, overloads |> List.map (group 2)))
        |> Map.ofList

    check
        ((squeeze svgText)
            .Contains(
                squeeze
                    "type SvgPresentationElement<'native, 'inst when 'native :> Dom.SVGElement> internal (tag: Tag, parts: Part<'native, 'inst> array) = inherit SvgElement<'native, 'inst>(tag, parts)"
            ))
        "SvgPresentationElement extends SvgElement"

    check
        (not (svgText.Contains "Property")
         && not (svgText.Contains "DslProps"))
        "SVG attribute members write attributes, never DOM properties"

    let presentation = svgMembers "SvgPresentationElement"

    check
        (presentation.Count = coverage.GetProperty("svgPresentationAttributeCount").GetInt32()
         && presentation.Count = 60)
        "SvgPresentationElement has one member per SVG 2 presentation attribute"

    let stringOverloads (inst: string) =
        [
            "value: string"
            "value: string option"
            $"read: {inst} -> string"
            $"read: {inst} -> string option"
            $"source: Source<{inst}, string>"
            $"source: Source<{inst}, string option>"
        ]

    for memberName, (_, overloads) in Map.toList presentation do
        check (overloads = stringOverloads "'inst") $"SvgPresentationElement.{memberName} has TagScope's string overloads: %A{overloads}"

    let camel (attribute: string) =
        Regex.Replace (attribute, "-([a-z])", fun m -> m.Groups[1].Value.ToUpperInvariant())

    let expectAttribute (className: string) (memberName: string) (attribute: string) =
        check
            ((svgMembers className).TryFind memberName
             |> Option.map fst
                =
                Some attribute)
            $"{className}.{memberName} writes the {attribute} attribute"

    for memberName, attribute in
        [
            "textAnchor", "text-anchor"
            "markerEnd", "marker-end"
            "strokeWidth", "stroke-width"
            "transform", "transform"
            "fill", "fill"
            "clipPath", "clip-path"
            "colorInterpolationFilters", "color-interpolation-filters"
        ] do
        expectAttribute "SvgPresentationElement" memberName attribute

    for className, memberName, attribute in
        [
            "path", "d", "d"
            "path", "pathLength", "pathLength"
            "rect", "width", "width"
            "rect", "height", "height"
            "rect", "rx", "rx"
            "ellipse", "rx", "rx"
            "svg", "width", "width"
            "svg", "height", "height"
            "svg", "viewBox", "viewBox"
            "svg", "preserveAspectRatio", "preserveAspectRatio"
            "marker", "viewBox", "viewBox"
            "symbol", "viewBox", "viewBox"
            "pattern", "viewBox", "viewBox"
            "view'", "viewBox", "viewBox"
            "marker", "refX", "refX"
            "marker", "refY", "refY"
            "marker", "markerWidth", "markerWidth"
            "marker", "markerHeight", "markerHeight"
            "marker", "orient", "orient"
            "text'", "x", "x"
            "text'", "y", "y"
            "feBlend", "in", "in"
            "feBlend", "in'", "in"
            "feColorMatrix", "type'", "type"
            "set'", "to'", "to"
            "set'", "fill", "fill"
            "animate", "begin'", "begin"
            "a'", "href", "href"
        ] do
        expectAttribute className memberName attribute

    for className, memberName in
        [
            "rect", "d"
            "path", "viewBox"
            "g", "viewBox"
            "circle", "rx"
            "animate", "fill" // inherited from SvgPresentationElement
            "svg", "transform" // inherited from SvgPresentationElement
            "rect", "id" // inherited from TagScope
            "rect", "style" // inherited from TagBase
            "rect", "tabindex" // .props.tabIndex
            "rect", "onclick"
            "rect", "ariaHidden"
            "a'", "xlinkHref"
        ] do
        check (not ((svgMembers className).ContainsKey memberName)) $"{className} has no {memberName} member of its own"

    for className, baseClass in
        [
            "path", "SvgPresentationElement"
            "g", "SvgPresentationElement"
            "text'", "SvgPresentationElement"
            "feBlend", "SvgPresentationElement"
            "title'", "SvgElement"
            "desc", "SvgElement"
            "script'", "SvgElement"
            "view'", "SvgElement"
            "set'", "SvgElement"
            "feFuncR", "SvgElement"
        ] do
        check (svgBases.TryFind className = Some baseClass) $"{className} inherits {baseClass}"

    check
        (svgBases
         |> Map.filter (fun _ baseClass -> baseClass = "SvgPresentationElement")
         |> Map.count
            =
            coverage.GetProperty("svgPresentationTagCount").GetInt32())
        "svgPresentationTagCount counts the tags over SvgPresentationElement"

    let tagMembers =
        svgClasses
        |> List.map (fun (className, _, _) -> className, svgMembers className)

    check
        (tagMembers
         |> List.sumBy (fun (_, members) ->
             members
             |> Map.filter (fun name _ -> not (name.EndsWith "'"))
             |> Map.count)
            =
            coverage.GetProperty("svgElementAttributeCount").GetInt32())
        "svgElementAttributeCount counts the tag classes' own attributes"

    let handwrittenTagBase =
        Regex.Match(handwrittenDsl, @"^    type TagBase<.*?(?=^    \S)", RegexOptions.Multiline ||| RegexOptions.Singleline).Value

    check (handwrittenTagBase <> "") "Dsl.fs declares TagBase"

    // The generator leaves style to TagBase.style, which writes the style attribute.
    check
        (Regex.Matches(handwrittenTagBase, @"static member inline style\(.*?\) : Part<'native, 'inst> =\s+TemplateParts\.\w+ ""style""").Count = 6)
        "TagBase.style writes the style attribute"

    let tagBaseMembers =
        [
            for m in Regex.Matches (handwrittenTagBase, @"static member (?:inline )?(\w+)") -> m.Groups[1].Value
        ]
        |> set

    let tagScopeMembers =
        let block =
            Regex.Match(dtext, @"^    type TagScope<.*?(?=^    \S)", RegexOptions.Multiline ||| RegexOptions.Singleline).Value

        check (block <> "") "HtmlDsl.fs declares TagScope"

        [
            for m in Regex.Matches (block, @"static member (?:inline )?``?(\w+)") -> m.Groups[1].Value
        ]
        |> set

    for className, members in
        ("SvgPresentationElement", presentation)
        :: tagMembers do
        for memberName, (attribute, overloads) in Map.toList members do
            check (memberName.TrimEnd '\'' = camel attribute) $"{className}.{memberName} is the camel-case name of {attribute}"
            check (not (attribute.StartsWith "on")) $"{className}.{memberName} writes an event handler attribute"

            check
                (not (tagBaseMembers.Contains memberName)
                 && not (tagScopeMembers.Contains memberName))
                $"{className}.{memberName} hides an inherited TagBase or TagScope member"

            if className <> "SvgPresentationElement" then
                check (overloads = stringOverloads "'i") $"{className}.{memberName} has TagScope's string overloads: %A{overloads}"

                if svgBases[className] = "SvgPresentationElement" then
                    check (not (presentation.ContainsKey memberName)) $"{className}.{memberName} hides a presentation member"

    let sources =
        JsonDocument.Parse (File.ReadAllText (Path.Combine (root, "svg/sources.json")))

    check
        (coverage.GetProperty("svgDefinitionsCommit").GetString() = sources.RootElement.GetProperty("commit").GetString())
        "svgDefinitionsCommit is the pinned svgwg commit"

    check
        ([
            for file in coverage.GetProperty("svgDefinitions").EnumerateArray() -> file.GetProperty("path").GetString()
        ]
            =
            [
                "master/definitions.xml"
                "master/definitions-filters.xml"
                "master/definitions-masking.xml"
                "master/definitions-compositing.xml"
                "specs/animations/master/definitions.xml"
            ])
        "svgDefinitions lists the SVG 2 build's definitions files in its order"

    let omitted =
        [
            for omission in coverage.GetProperty("svgAttributeOmissions").EnumerateArray() do
                for attribute in omission.GetProperty("attributes").EnumerateArray() ->
                    attribute.GetString (), omission.GetProperty("reason").GetString()
        ]
        |> Map.ofList

    for attribute, reason in
        [
            "onclick", "event handler"
            "xlink:href", "namespaced"
            "xml:space", "namespaced"
            "aria-hidden", "ARIA"
            "tabindex", ".props.tabIndex"
            "autofocus", ".props.autofocus"
            "class", "className"
            "style", "style"
        ] do
        check
            (omitted.TryFind attribute
             |> Option.exists (fun text -> text.Contains reason))
            $"coverage records why {attribute} has no SVG member ({reason})"

    // The pinned definitions reference these without a definition; the SVG 2 build skips them too.
    check
        ([
            for unresolved in coverage.GetProperty("svgUnresolved").EnumerateArray() ->
                unresolved.GetProperty("kind").GetString(), unresolved.GetProperty("name").GetString()
        ]
            =
            [
                "attribute", "externalResourcesRequired"
                "attribute", "transform"
                "category", "document element event"
                "category", "style"
            ])
        "svgUnresolved lists the names the pinned definitions leave undefined"

    let svgElements =
        svgClasses
        |> List.map (fun (name, element, _) -> name, element)
        |> Map.ofList

    let expectSvg (name: string) (tag: string) (native: string) =
        check (svgElements.TryFind name = Some (tag, "Dom." + native)) $"SVG tag class {name} creates {tag} over Dom.{native}"

    // The 20 tags of the hand-written SvgDsl.fs keep their names and native types.
    for name, native in
        [
            "svg", "SVGSVGElement"
            "g", "SVGGElement"
            "path", "SVGPathElement"
            "circle", "SVGCircleElement"
            "ellipse", "SVGEllipseElement"
            "line", "SVGLineElement"
            "polyline", "SVGPolylineElement"
            "polygon", "SVGPolygonElement"
            "rect", "SVGRectElement"
            "text'", "SVGTextElement"
            "tspan", "SVGTSpanElement"
            "use'", "SVGUseElement"
            "defs", "SVGDefsElement"
            "linearGradient", "SVGLinearGradientElement"
            "radialGradient", "SVGRadialGradientElement"
            "stop", "SVGStopElement"
            "clipPath", "SVGClipPathElement"
            "mask", "SVGMaskElement"
            "foreignObject", "SVGForeignObjectElement"
            "title'", "SVGTitleElement"
        ] do
        expectSvg name (name.TrimEnd '\'') native

    for name, native in
        [
            "filter", "SVGFilterElement"
            "feGaussianBlur", "SVGFEGaussianBlurElement"
            "feTurbulence", "SVGFETurbulenceElement"
            "feColorMatrix", "SVGFEColorMatrixElement"
            "feBlend", "SVGFEBlendElement"
            "feMerge", "SVGFEMergeElement"
            "feMergeNode", "SVGFEMergeNodeElement"
            "feOffset", "SVGFEOffsetElement"
            "feComposite", "SVGFECompositeElement"
            "feFlood", "SVGFEFloodElement"
            "feDropShadow", "SVGFEDropShadowElement"
        ] do
        expectSvg name name native

    let svgClassNames =
        svgClasses
        |> List.map (fun (name, _, _) -> name)
        |> set

    check
        ((svgClassNames |> Set.filter _.EndsWith("'")) = set [ "a'"; "script'"; "set'"; "style'"; "text'"; "title'"; "use'"; "view'" ])
        "exactly a, script, set, style, text, title, use and view take an apostrophe in SvgDsl"

    // The FSharp.Core functions and values in scope without an open: the members of its AutoOpen modules.
    let fsharpCoreNames =
        typeof<option<int>>.Assembly.GetExportedTypes()
        |> Array.filter (fun t ->
            t.IsDefined (typeof<AutoOpenAttribute>, false)
            && t.IsAbstract
            && t.IsSealed)
        |> Array.collect (fun t -> t.GetMembers (BindingFlags.Public ||| BindingFlags.Static))
        |> Array.map (fun m ->
            match Option.ofObj (m.GetCustomAttribute<CompilationSourceNameAttribute>()) with
            | Some source -> source.SourceName
            | None -> m.Name)
        |> set

    check (fsharpCoreNames.Contains "set") "FSharp.Core's set is found among its AutoOpen members"

    let collidingSvgClasses =
        Set.intersect
            svgClassNames
            (dslFreeNames
             + fsharpCoreNames
             + (dslClasses
                |> List.map (fun (name, _, _, _, _) -> name)
                |> set))

    check
        collidingSvgClasses.IsEmpty
        $"an SVG tag class would collide with an HTML tag class, a Dsl function or an FSharp.Core function %A{Set.toList collidingSvgClasses}"

    let svgTags = svgElements.Values |> Seq.map fst |> set
    let htmlTags = dslElements.Keys |> set

    // Departures creates and parses these as SVG wherever they appear; shared names follow their parent's namespace.
    let svgOnlyNames = svgTags - htmlTags |> Set.map _.ToLowerInvariant()

    let departures =
        readText (Path.Combine (repositoryRoot, "src/Ranvier.View/Departures.fs"))

    let nameLists =
        [
            for pattern in
                [
                    @"new Set\('([a-z ]+)'\.split\(' '\)\)"
                    @"let private svgNameList =\s*""([a-z ]+)"""
                ] do
                let found = Regex.Match (departures, pattern)
                check found.Success $"Departures.fs declares an SVG name list matching {pattern}"
                found.Groups[1].Value.Split ' ' |> set
        ]

    for names in nameLists do
        check
            (names = svgOnlyNames)
            $"Departures.fs SVG names must equal the SVG-only tags: missing %A{Set.toList (svgOnlyNames - names)}, extra %A{Set.toList (names - svgOnlyNames)}"

    let representation =
        readText (Path.Combine (repositoryRoot, "src/Ranvier.View/Representation.fs"))

    let caseNames =
        let found =
            Regex.Match (representation, @"let private SvgCaseNames =\s*""([A-Za-z ]+)""")

        check found.Success "Representation.fs declares SvgCaseNames"
        found.Groups[1].Value.Split ' ' |> set

    let camelTags =
        svgTags
        |> Set.filter (fun tag -> tag <> tag.ToLowerInvariant ())

    check
        (Set.isSubset camelTags caseNames)
        $"Representation.SvgCaseNames must accept every camel-case SVG tag: missing %A{Set.toList (camelTags - caseNames)}"

    let handwritten =
        readText (Path.Combine (root, "../../src/Ranvier.View/Template.fs"))

    let builderMembers =
        [
            for builder in [ "TemplateBuilder"; "AttributeBuilder"; "PropertyBuilder"; "EventBuilder" ] do
                let body =
                    Regex.Match (handwritten, "^type " + builder + @"<'inst>.*?(?=^[^\s#])", RegexOptions.Multiline ||| RegexOptions.Singleline)

                check body.Success (builder + " must be declared in Template.fs")

                builder,
                [
                    for m in Regex.Matches (body.Value, @"^    member (?:_|this)\.(\w+)", RegexOptions.Multiline) -> m.Groups[1].Value
                ]
                |> set
        ]
        |> Map.ofList

    let generator = readText (Path.Combine (root, "Program.fs"))

    let reservedBlock =
        let after =
            generator.Substring (
                generator.IndexOf "    let reserved ="
                + "    let reserved =".Length
            )

        let stop = after.IndexOf "    let authoringRenames"
        if stop < 0 then after else after.Substring (0, stop)

    let reserved =
        [
            for m in Regex.Matches (reservedBlock, @"""(\w+Builder)"",\s*set\s*\[(.*?)\]", RegexOptions.Singleline) ->
                m.Groups[1].Value,
                matches @"""(\w+)""" m.Groups[2].Value
                |> List.map (group 1)
                |> set
        ]
        |> Map.ofList

    let exempt =
        Map.empty
        |> Map.add "AttributeBuilder" (set [ "data"; "aria" ])

    let keys (map: Map<string, _>) =
        map |> Map.keys |> set

    check (keys reserved = keys builderMembers) $"%A{reserved}"

    for KeyValue (builder, members) in builderMembers do
        check (not members.IsEmpty) (builder + " must declare handwritten members")

        let expected =
            reserved[builder]
            - (exempt
               |> Map.tryFind builder
               |> Option.defaultValue Set.empty)

        check
            (expected = members)
            $"{builder}: reserved names must equal handwritten members %A{Set.toList (Set.difference (members + expected) (Set.intersect members expected))}"

    let policyRoot = Path.Combine (folder, "policy")
    Directory.CreateDirectory policyRoot |> ignore
    File.Copy (Path.Combine (root, "authoring.json"), Path.Combine (policyRoot, "authoring.json"))

    let entry (helper: string) (name: string) (kind: string) (memberName: string) =
        JsonObject (
            [
                Collections.Generic.KeyValuePair<string, JsonNode>("helper", JsonValue.Create helper)
                Collections.Generic.KeyValuePair<string, JsonNode>("name", JsonValue.Create name)
                Collections.Generic.KeyValuePair<string, JsonNode>("kind", JsonValue.Create kind)
                Collections.Generic.KeyValuePair<string, JsonNode>("member", JsonValue.Create memberName)
            ]
        )

    let firstEntries (groups: JsonArray) =
        groups.[0].["entries"].AsArray()

    let collisions: (string * (JsonArray -> unit) * string) list =
        [
            "reserved flat member",
            (fun groups -> (firstEntries groups).Add(entry "attribute" "data" "string" "id")),
            "Template member takes a reserved name: AttributeBuilder.attribute"
            "reserved prefix member",
            (fun groups -> (firstEntries groups).Add(entry "data" "data" "string" "id")),
            "Template member takes a reserved name: AttributeBuilder.data"
            "merged group member",
            (fun (groups: JsonArray) ->
                let extra = JsonObject ()
                extra["module"] <- JsonValue.Create "TextAreaExtra"
                extra["native"] <- JsonValue.Create "HTMLTextAreaElement"
                extra["entries"] <- JsonArray (entry "disabled" "disabled" "boolean" "disabled")
                groups.Add extra),
            "Duplicate template member: Groups.TextAreaAttributes.disabled"
        ]

    for name, mutate, message in collisions do
        let policy = JsonNode.Parse (readText policyPath)
        mutate (policy["groups"].AsArray())
        File.WriteAllText (Path.Combine (policyRoot, "attributes.json"), policy.ToJsonString ())

        let code, stdout, stderr =
            generate
                [
                    "--no-build"
                    "--"
                    first
                    Path.Combine (root, "bin/Release/net10.0")
                    policyRoot
                ]

        check (code <> 0 && stderr.Contains message) (name + ": " + stdout + stderr)

        check
            (sameBytes first second
             && sameBytes template templateSecond)
            (name + " must preserve existing output")

let folder =
    Directory.CreateDirectory (
        Path.Combine (
            Path.GetTempPath (),
            "ranvier-generator-tests-"
            + Path.GetRandomFileName ()
        )
    )

let outcome =
    try
        try
            run folder.FullName
            None
        with
        | CheckFailed message -> Some message
        | error -> Some (string error)
    finally
        try
            folder.Delete true
        with _ ->
            ()

match outcome with
| None ->
    printfn "PASS: deterministic full HTML and SVG output and coverage, typed native members/events, policy exclusions, corrupt catalogue rejection"
| Some message ->
    eprintfn "FAIL %s" message
    exit 1
