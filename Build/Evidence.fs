module Ranvier.View.Build.Evidence

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Runtime.InteropServices

// Receipt hashes include Python's ASCII escaping, separators and platform line endings.
[<NoEquality; NoComparison>]
type private Json =
    | Str of string
    | Num of string
    | Bool of bool
    | Null
    | Arr of Json list
    | Obj of (string * Json) list

let private number (n: int) =
    Num (string n)

let private strings xs =
    xs |> Seq.map Str |> List.ofSeq |> Arr

let private field key =
    function
    | Obj xs -> List.find (fst >> (=) key) xs |> snd
    | _ -> failwith key

let private count result =
    match field "passLines" result with
    | Num n -> int n
    | _ -> failwith "passLines"

let private quote (s: string) =
    let b = StringBuilder ("\"")

    for c in s do
        match c with
        | '"' -> b.Append ("\\\"")
        | '\\' -> b.Append ("\\\\")
        | '\n' -> b.Append ("\\n")
        | '\r' -> b.Append ("\\r")
        | '\t' -> b.Append ("\\t")
        | '\b' -> b.Append ("\\b")
        | '\u000c' -> b.Append ("\\f")
        | c when c < ' ' || c > '~' -> b.Append("\\u").Append((int c).ToString("x4"))
        | c -> b.Append (c)
        |> ignore

    b.Append('"').ToString()

let private format indent value =
    let rec render level json =
        let collection left right items =
            match items with
            | [] -> left + right
            | _ when indent = 0 -> left + String.concat ", " items + right
            | _ ->
                let pad n =
                    "\n" + String (' ', n * indent)

                left
                + pad (level + 1)
                + String.concat ("," + pad (level + 1)) items
                + pad level
                + right

        match json with
        | Str s -> quote s
        | Bool b -> if b then "true" else "false"
        | Num n -> n
        | Null -> "null"
        | Arr xs ->
            xs
            |> List.map (render (level + 1))
            |> collection "[" "]"
        | Obj xs ->
            xs
            |> List.map (fun (k, v) -> quote k + ": " + render (level + 1) v)
            |> collection "{" "}"

    render 0 value

[<DllImport("kernel32.dll")>]
extern uint32 private GetACP()

let private readText (encoding: Encoding) file =
    encoding.GetString(File.ReadAllBytes (file)).Replace("\r\n", "\n").Replace('\r', '\n')

let private localeText file =
    Encoding.RegisterProvider (CodePagesEncodingProvider.Instance)

    let codePage =
        if OperatingSystem.IsWindows () then
            int (GetACP ())
        else
            65001

    readText (Encoding.GetEncoding (codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)) file

let private readJson path =
    use doc = JsonDocument.Parse (localeText path)

    let rec read (el: JsonElement) =
        match el.ValueKind with
        | JsonValueKind.Object -> Obj [ for p in el.EnumerateObject () -> p.Name, read p.Value ]
        | JsonValueKind.Array -> Arr [ for v in el.EnumerateArray () -> read v ]
        | JsonValueKind.String -> Str (el.GetString ())
        | JsonValueKind.Number -> Num (el.GetRawText ())
        | JsonValueKind.True -> Bool true
        | JsonValueKind.False -> Bool false
        | _ -> Null

    read doc.RootElement

let private path (s: string) =
    let separator = Path.DirectorySeparatorChar
    let native = s.Replace ('/', separator)
    let root = Path.GetPathRoot native

    let parts =
        native.Substring(root.Length).Split(separator, StringSplitOptions.RemoveEmptyEntries)
        |> Array.filter ((<>) ".")

    let normalized = root + String.Join (string separator, parts)
    if normalized = "" then "." else normalized

let private (</>) a b =
    Path.Combine (a, path b)

let private legacyRoot () =
    match Environment.GetEnvironmentVariable ("RANVIER_EVIDENCE_WORKSPACE") with
    | null
    | "" -> path "C:/wk"
    | dir -> dir

let private sha file =
    use stream = File.OpenRead (file)

    SHA256.HashData (stream)
    |> Convert.ToHexStringLower

let private head strict repo revision =
    let start =
        ProcessStartInfo ("git", UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

    for arg in [ "-C"; repo; "rev-parse"; revision ] do
        start.ArgumentList.Add (arg)

    use child = Process.Start (start)
    let errors = child.StandardError.ReadToEndAsync ()
    let output = child.StandardOutput.ReadToEnd().Trim()
    child.WaitForExit ()

    if strict && child.ExitCode <> 0 then
        failwith (errors.Result.Trim ())

    Str output

let private hashes dir pattern required exactDll =
    let files =
        if required || Directory.Exists (dir) then
            (if required then
                 Directory.GetFiles (dir, pattern)
             else
                 Directory.GetFileSystemEntries (dir, pattern))
        else
            [||]

    Obj
        [
            for f in
                files
                |> Array.sortWith (fun a b ->
                    (if OperatingSystem.IsWindows () then
                         StringComparer.OrdinalIgnoreCase
                     else
                         StringComparer.Ordinal)
                        .Compare(a, b)) do
                if not exactDll || Path.GetExtension (f) = ".dll" then
                    yield Path.GetFileName (f), Str (sha f)
        ]

let private text file =
    readText Encoding.UTF8 file

let private utf8Text = readText (UTF8Encoding (false, true))

let private splitLines (s: string) =
    if s = "" then
        []
    else
        let items =
            Regex.Split (s, @"[\n\v\f\x1c-\x1e\x85\u2028\u2029]")
            |> Array.toList

        if List.last items = "" then
            List.take (items.Length - 1) items
        else
            items

let private modes =
    [ "jit", "NATIVE_API"; "aot", "NATIVE_API"; "chromium", "BROWSER_API" ]

let private log dir name =
    dir </> (name + ".log")

let private matching prefix marker =
    List.filter (fun (s: string) ->
        s.StartsWith (prefix, StringComparison.Ordinal)
        && s.Contains (marker: string))

let private passes dir name prefix =
    text (log dir name)
    |> splitLines
    |> matching prefix "PASS"

let private exitCode file =
    let m = Regex.Match (text file, @"_EXIT=(\d+)")

    if not m.Success then
        raise (InvalidDataException ("Missing _EXIT marker in " + file))

    m.Groups[1].Value

let private difference xs ys =
    xs
    |> List.filter (fun x -> not (List.contains x ys))

let private archiveRun group dir name prefix =
    let file = log dir name
    let lines = (text file).Split('\n') |> List.ofArray

    let passed =
        matching prefix "PASS" lines
        |> List.distinct
        |> List.sort

    Obj
        [
            "exitCode", number (int (exitCode file))
            "logSha256", Str (sha file)
            "passLines", number passed.Length
            "failLines", strings (matching prefix "FAIL" lines)
            group,
            strings (
                passed
                |> List.filter (fun l -> l.Contains (" " + group.ToUpperInvariant () + " "))
            )
        ],
    passed

type private BaselineMode =
    | Coordinate
    | Pointer
    | StringInputs

let private baselineRun mode dir baseline name prefix =
    let read dir =
        let file = log dir name

        let lines =
            if mode = StringInputs then
                splitLines (text file)
            else
                (text file).Split('\n') |> List.ofArray

        matching prefix "PASS" lines
        |> List.map (fun l -> l.Trim ())

    let current, previous = read dir, read baseline
    let file = log dir name

    Obj
        [
            if mode <> StringInputs then
                "exitCode", number (int (exitCode file))
                "logSha256", Str (sha file)
            "passLines", number current.Length
            if mode = Coordinate then
                "failLines",
                strings (
                    (text file).Split('\n')
                    |> List.ofArray
                    |> matching prefix "FAIL"
                )
            "baselinePassLines", number previous.Length
            "missingFromBaseline", strings (difference previous current)
            "added", strings (difference current previous)
            if mode = StringInputs then
                "exit", Str (exitCode file)
        ],
    current

let private repeats file =
    let lines = splitLines (utf8Text file)

    Obj
        [
            "runs", number lines.Length
            "distinct", strings (lines |> List.distinct |> List.sort)
        ]

let private write views name lf receipt =
    let out =
        views
        </> "docs/research/native-api-delivery"
        </> (name + "-runtime-evidence.json")

    let content = format 2 receipt + "\n"

    File.WriteAllText (
        out,
        if lf then
            content
        else
            content.Replace ("\n", Environment.NewLine)
    )

    out

let private canvas views name group repeatName qualifications managed native baselines =
    let code = (group: string).Substring(0, 3)

    let read dir engine prefix =
        passes dir engine prefix
        |> List.map (fun line -> Regex.Replace (line, " engine=.*", ""))
        |> List.sort

    let results =
        [
            for engine, prefix in modes do
                let current = read managed engine prefix

                let previous =
                    baselines
                    |> List.collect (fun dir -> read dir engine prefix)

                let before =
                    if code = "R05" then
                        previous |> List.distinct |> List.sort
                    else
                        previous

                let added, rest =
                    current
                    |> List.partition (fun l -> l.Contains (" " + code + " "))

                yield
                    engine,
                    Obj
                        [
                            "passLines", number current.Length
                            "baselinePassLines", number before.Length
                            code.ToLowerInvariant (), strings added
                            "baselineLinesUnchanged", Bool (rest = before)
                            "logSha256", Str (sha (log managed engine))
                        ]
        ]

    let evidence =
        Obj
            [
                yield "group", Str group
                yield "status", Str "green (private Windows x64; not accepted)"
                yield "viewsHead", head false views "HEAD"
                yield "nativeEvidence", Obj [ "file", Str native; "sha256", Str (sha native) ]
                yield! results
                for engine in [ "aot"; "chromium" ] do
                    let file = engine + "-" + repeatName + "-repeat30.txt"

                    yield
                        file,
                        strings (
                            splitLines (localeText (managed </> file))
                            |> List.map (fun l -> l.Trim ())
                        )
                yield "qualifications", strings qualifications
            ]

    write views name false evidence |> ignore
    format 1 (Obj results)

let private canvasGroups =
    Map
        [
            "canvas-context",
            ("R01 #90",
             "canvas",
             [
                 "The shared fixture checks context identity, profile, attributes, fillStyle and reset; pixels are asserted by the native runner (host paint) and the native canvas_context probe."
                 "Release kinds 99-101 are placeholders; root assigns kinds at integration."
             ])
            "canvas-export",
            ("R07 #96",
             "export",
             [
                 "The shared fixture checks export bytes, data URLs, Blobs, RGBA8 and zero-size canvases, createImageBitmap with crop, flipY, resize, a Blob and failure names, close, cancel and the bitmaprenderer transfer; <img>, SVG <image>, WEBP and tainting are asserted by the native canvas_export probe."
                 "An unsupported encoding raises NotSupportedException on both providers; Chromium itself substitutes PNG."
                 "Kind 121 (ImageBitmapRenderingContext) is a placeholder; root assigns kinds at integration."
                 "The first NativeAOT full run stopped in the D16 dialog fixture (\"second showModal: expected [()], got []\", aot-first-run-dialog-flake.log), which runs before R07; --dialogs-only then failed 1 of 5 and 0 of 10 on this runtime and 0 of 10 on the R06 runtime, and the full rerun (aot.log) passed: a timing-dependent dialog check."
                 "Views is deliberately not merged with R12 (rv-snapshot 40fe831): its snapshot provider needs native R12 exports this native branch lacks; it reaches R07 at batch-5 integration."
             ])
            "canvas-paints",
            ("R04 #93",
             "canvas",
             [
                 "The shared fixture checks paint parameters, their validation, gradient and pattern creation and errors; pixels are asserted by the native canvas_paints probe."
                 "Release kind 103 (ImageBitmap, shared with R06) is a placeholder; ImageBitmap has no producer yet."
                 "The baseline is the R03 run, so baselineLinesUnchanged compares every non-R04 line with R03."
             ])
            "canvas-paths",
            ("R02 #91",
             "canvas",
             [
                 "The shared fixture checks hit testing, Path2D construction and reuse, fill rules, curves, rounded rectangles and argument errors; pixels are asserted by the native canvas_paths probe."
                 "Release kind 102 (Path2D) is a placeholder; root assigns kinds at integration."
             ])
            "canvas-pixels",
            ("R06 #95",
             "pixels",
             [
                 "The shared fixture checks ImageData construction, layout, byte ranges, createImageData, getImageData/putImageData round trips with a dirty rectangle and drawImage from a canvas; <img>, SVG <image> and tainting are asserted by the native canvas_pixels probe."
                 "Kind 120 (ImageData) is a placeholder and 103 (ImageBitmap) is shared with R04; root assigns kinds at integration."
             ])
            "canvas-state",
            ("R03 #92",
             "canvas",
             [
                 "The shared fixture checks transforms, getTransform, setTransform, save/restore, reset, globalAlpha, composite names and filter strings; pixels, layers (RV_ERR_UNSUPPORTED) and WebKit-only composite names are asserted by the native canvas_state probe."
                 "The baseline is the R02 run, so baselineLinesUnchanged compares every non-R03 line with R02."
             ])
            "canvas-text",
            ("R05 #94",
             "canvas",
             [
                 "The shared CanvasTextChecks fixture checks text styles, their validation and Ahem metrics after the font set loads the face; pixels are asserted by the native canvas_text probe."
                 "Engine differences are expected per engine: WebKit reports emHeight members, the hanging baseline at the ascent and a resolved direction; Chromium has no emHeight members (TextMeasurement None), 0.8 of the ascent and inherit."
                 "Actual bounding boxes are compared within 1px (Chromium inflates glyph bounds by 1px)."
                 "Release kind 130 (TextMetrics) is a placeholder; root assigns the integrated number."
                 "fontKerning, fontStretch, fontVariantCaps and textRendering are Unsupported on the native engine and not in the shared contract."
             ])
        ]

let private mediaQueries views managed baseline native =
    let results =
        [
            for mode, prefix in modes do
                let read dir =
                    text (log dir mode)
                    |> splitLines
                    |> matching prefix " PASS"
                    |> List.map (fun l -> l.Trim ())

                let current, before = read managed, read baseline
                let now, previous = Set.ofList current, Set.ofList before

                yield
                    mode,
                    Obj
                        [
                            "passLines", number current.Length
                            "baselinePassLines", number before.Length
                            "supersetOfBaseline", Bool (Set.isSubset previous now)
                            "added", strings (Set.difference now previous)
                            "logSha256", Str (sha (log managed mode))
                        ]
        ]

    let repeated =
        [
            for engine in [ "aot"; "chromium" ] do
                let file = engine + "-media-repeat30.txt"

                yield
                    file,
                    strings (
                        (utf8Text (managed </> file)).Split('\n')
                        |> Seq.map (fun s -> s.Trim ())
                        |> Seq.filter ((<>) "")
                    )
        ]

    let receipt =
        Obj
            [
                "groups",
                Obj
                    [
                        "G01 #46", Str "lane-green (private, not accepted)"
                        "G15 #59", Str "lane-green (private, not accepted)"
                    ]
                "viewsHead", head true views "HEAD"
                "nativeEvidence", Obj [ "file", Str native; "sha256", Str (sha native) ]
                "feed",
                Str
                    "local-only Ranvier.Dom/Fable.Ranvier.Dom 0.1.0-alpha.49 and Ranvier.WebCore 0.1.0-preview.46 packed from the lane heads; root renumbers at batch integration"
                "modes", Obj results
                "repeats30", Obj repeated
            ]

    write views "media-queries" true receipt |> ignore

    Obj
        [
            for mode, result in results -> mode, Arr [ field "passLines" result; field "supersetOfBaseline" result ]
        ]
    |> format 0

let private lineKey (line: string) =
    line.Split('=')[0]

let private runSummary jit aot chromium evidence output =
    let identical =
        match field "jitAotPassLinesIdentical" evidence with
        | Bool true -> "True"
        | _ -> "False"

    $"{count jit} {count aot} {count chromium} {identical} {sha output}"

let private blobUrls wk (args: string array) =
    let views = wk </> "rv-blob"
    let managed = wk </> "blob-artifacts/managed" </> args[0]
    let feed = wk </> "blob-local-feed"

    let runtime =
        wk
        </> "native-blob/artifacts"
        </> (args[1] + "-frozen")
        </> "runtimes/win-x64/native"

    let jit, jitLines = archiveRun "b144" managed "jit" "NATIVE_API"
    let aot, aotLines = archiveRun "b144" managed "aot" "NATIVE_API"
    let chromium, _ = archiveRun "b144" managed "chromium" "BROWSER_API"

    let evidence =
        Obj
            [
                "schemaVersion", number 1
                "group", Str "#144 blob URLs, blob: loading and FileReader"
                "status", Str "green (private integration; not accepted)"
                "route", Str "Engine object URLs, blob: loads in WebCore, engine blob reads and FileReader (Native44 / ABI52)"
                "issue", Str "https://github.com/ranvier-org/Ranvier.WebCore/issues/144"
                "coreSourceCommit", head true (wk </> "rv-blob-core") "HEAD"
                "viewsSourceCommit", head true views "HEAD"
                "stackedOn", Obj [ "core", Str args[2]; "views", Str args[3] ]
                "nativeProducer",
                Obj
                    [
                        "branch", Str "codex/native-api-blob-urls"
                        "head", head true (wk </> "native-blob") "HEAD"
                        "abi", number 52
                        "runtime", Str ("native-blob artifacts/" + args[1] + "-frozen")
                        "evidence", Str "Ranvier.WebCore docs/blob-urls-evidence/final-evidence.json"
                        "runtimeSourceHead",
                        readJson (runtime </> "../../../runtime-receipt.json")
                        |> field "sourceHead"
                    ]
                "versions",
                Obj
                    [
                        "native", Str "0.1.0-preview.44"
                        "dom", Str "0.1.0-alpha.47"
                        "views", Str "0.1.37"
                        "webcoreBackend", Str "0.1.0-alpha.37"
                    ]
                "allocationReceipt", Str "Ranvier docs/research/native-api-delivery/blob-managed47-allocation.json"
                "privatePackages", hashes feed "*.nupkg" false false
                "executedNative", hashes runtime "*" true false
                "nativeAotExecutable",
                Obj
                    [
                        "path", Str (managed </> "aot/Native.exe")
                        "sha256", Str (sha (managed </> "aot/Native.exe"))
                    ]
                "runs", Obj [ "native-jit-full", jit; "native-aot-full", aot; "chromium-full", chromium ]
                "jitAotPassLinesIdentical", Bool (List.map lineKey jitLines = List.map lineKey aotLines)
                "repeats",
                Obj
                    [
                        "aotBlobUrlsOnly", Str ((localeText (managed </> "aot-blob-urls-repeat30.txt")).Trim())
                        "chromiumBlobUrlsOnly", Str ((localeText (managed </> "chromium-blob-urls-repeat30.txt")).Trim())
                    ]
                "wrapperRegeneration",
                Obj
                    [
                        "objectsFs",
                        Str (
                            sha (
                                views
                                </> "src/Ranvier.View.WebCore/Generated/Objects.fs"
                            )
                        )
                        "reportTxt",
                        Str (
                            sha (
                                views
                                </> "src/Ranvier.View.WebCore/Generated/report.txt"
                            )
                        )
                        "result", Str "identical to the generator output from preview.44 and alpha.47 (FileReaderObject, Kind 98)"
                    ]
                "fixture",
                Obj
                    [
                        "shared", Str "tests/NativeApi.Conformance/BlobUrlChecks.fs"
                        "nativeChecks", number 42
                        "chromiumChecks", number 42
                        "nativeLifetimeChecks", number 11
                    ]
                "qualifications",
                strings
                    [
                        "readAsText without an encoding decodes with the blob type charset in WebKit (File API) and UTF-8 in Chromium; the fixture asserts each engine."
                        "A read in flight at document replacement is Invalidated natively (H05); Chromium leaves the removed document promise pending."
                        "Object URLs carry the document origin: blob:null for the native opaque documents, blob:http://127.0.0.1:<port> in the Chromium fixture page."
                        "An iframe loading a blob URL is browser-only: the native host has no subframes."
                        "BlobUrls.createFile (file-backed File from an app-supplied absolute path) is native-only."
                    ]
            ]

    let output = write views "blob-urls" false evidence
    runSummary jit aot chromium evidence output

let private cascadeDiagnostics wk (args: string array) =
    let views = wk </> "rv-cascade"
    let managed = wk </> "cascade-artifacts/managed-c25" </> args[0]
    let feed = wk </> "c25-local-feed"

    let runtime =
        wk
        </> "native-cascade/artifacts"
        </> (args[3] + "-frozen")
        </> "runtimes/win-x64/native"

    let jit, jitLines = archiveRun "c25" managed "jit" "NATIVE_API"
    let aot, aotLines = archiveRun "c25" managed "aot" "NATIVE_API"
    let chromium, _ = archiveRun "c25" managed "chromium" "BROWSER_API"

    let evidence =
        Obj
            [
                "schemaVersion", number 1
                "group", Str "C25 matched-rule and cascade diagnostics"
                "status", Str "green (private integration; not accepted)"
                "route",
                Str "Engine rule collector MatchResult and PropertyCascade selection (Native46 / ABI54), opt-in per host; browsers Unsupported"
                "issue", Str "https://github.com/ranvier-org/Ranvier.WebCore/issues/45"
                "coreSourceCommit", head true (wk </> "rv-cascade-core") "HEAD"
                "viewsSourceCommit", head true views "HEAD"
                "stackedOn", Obj [ "core", Str args[1]; "views", Str args[2] ]
                "nativeProducer",
                Obj
                    [
                        "branch", Str "codex/native-api-cascade-diagnostics"
                        "head", head true (wk </> "native-cascade") "HEAD"
                        "abi", number 54
                        "runtime", Str ("native-cascade artifacts/" + args[3] + "-frozen")
                        "evidence", Str "Ranvier.WebCore docs/cascade-evidence/final-evidence.json"
                    ]
                "versions",
                Obj
                    [
                        "native", Str "0.1.0-preview.46"
                        "dom", Str "0.1.0-alpha.49"
                        "views", Str "0.1.39"
                        "webcoreBackend", Str "0.1.0-alpha.39"
                    ]
                "allocationReceipt", Str "Ranvier docs/research/native-api-delivery/casc1-managed49-allocation.json"
                "privatePackages", hashes feed "*.nupkg" false false
                "executedNative", hashes runtime "*" true false
                "nativeAotExecutable",
                Obj
                    [
                        "path", Str (managed </> "aot/Native.exe")
                        "sha256", Str (sha (managed </> "aot/Native.exe"))
                    ]
                "runs",
                Obj
                    [
                        "native-jit-full", jit
                        "native-aot-full", aot
                        "chromium-full", chromium
                        "baselinePassLines",
                        Obj
                            [
                                "jitAot", number (int args[4])
                                "chromium", number (int args[5])
                                "source", Str args[6]
                                "added",
                                Obj
                                    [
                                        "jitAot", number (count jit - int args[4])
                                        "chromium", number (count chromium - int args[5])
                                    ]
                            ]
                    ]
                "jitAotPassLinesIdentical", Bool (List.map lineKey jitLines = List.map lineKey aotLines)
                "repeats",
                Obj
                    [
                        "aotCascadeOnly", Str ((localeText (managed </> "aot-cascade-repeat30.txt")).Trim())
                        "chromiumCascadeOnly", Str ((localeText (managed </> "chromium-cascade-repeat30.txt")).Trim())
                    ]
                "wrapperRegeneration",
                Obj
                    [
                        "objectsFs",
                        Str (
                            sha (
                                views
                                </> "src/Ranvier.View.WebCore/Generated/Objects.fs"
                            )
                        )
                        "reportTxt",
                        Str (
                            sha (
                                views
                                </> "src/Ranvier.View.WebCore/Generated/report.txt"
                            )
                        )
                        "result", Str "identical: preview.46 adds no generated DOM members"
                    ]
                "fixture",
                Obj
                    [
                        "shared", Str "tests/NativeApi.Conformance/CascadeChecks.fs"
                        "cases", number 22
                        "nativeChecks", number 609
                        "chromiumChecks", number 51
                        "nativeLifetimeChecks", number 7
                    ]
                "qualifications",
                strings
                    [
                        "Chromium exposes no cascade provenance to pages: the browser provider reads the cascade as Unsupported and derives none from getComputedStyle; its computed values are compared with the fixture only."
                        "Declared values, selectors and condition texts are engine-serialised: the fixture compares them with its own expectations on the native engine, never across engines."
                        "Declared limits: a winning revert or revert-layer is reported as that keyword; :visited, @starting-style and animations are absent; var() resolution is the computed value."
                    ]
            ]

    let output = write views "cascade-diagnostics" false evidence
    runSummary jit aot chromium evidence output

let private coordinateSpaces wk (args: string array) =
    let views = wk </> "rv-coords"
    let managed = wk </> "coords-artifacts/managed" </> args[0]
    let feed = wk </> "coords-local-feed"

    let runtime =
        wk
        </> "coords-private/native45-stage/runtimes/win-x64/native"

    let baseline = wk </> "blob-artifacts/managed/final-1"
    let jit, jitLines = baselineRun Coordinate managed baseline "jit" "NATIVE_API"
    let aot, aotLines = baselineRun Coordinate managed baseline "aot" "NATIVE_API"
    let chromium, _ = baselineRun Coordinate managed baseline "chromium" "BROWSER_API"

    let evidence =
        Obj
            [
                "schemaVersion", number 1
                "group", Str "G14 coordinate-space conversion"
                "status", Str "green (private integration; not accepted)"
                "route",
                Str
                    "rv_node_convert_points and rv_node_box_quad (Native45 / ABI53): WebCore localToAbsolute/absoluteToLocal, scroll, page scale and device scale; browser: computed transforms placed by getBoundingClientRect"
                "issue", Str "https://github.com/ranvier-org/Ranvier.WebCore/issues/58"
                "coreSourceCommit", head true (wk </> "rv-coords-core") "HEAD"
                "corePackedCommit", head true (wk </> "rv-coords-core") "HEAD~1"
                "viewsSourceCommit", head true views "HEAD"
                "viewsRunCommit", Str "1457594 (the run tree; 841493e changes .github/workflows/ci.yml only)"
                "stackedOn", Str args[1]
                "nativeProducer",
                Obj
                    [
                        "branch", Str "codex/native-api-coordinate-conversion"
                        "head", head true (wk </> "native-coords") "HEAD"
                        "abi", number 53
                        "runtime", Str "native-coords artifacts/coords-candidate-5"
                        "evidence", Str "Ranvier.WebCore docs/coordinate-evidence/final-evidence.json"
                    ]
                "versions",
                Obj
                    [
                        "native", Str "0.1.0-preview.45"
                        "dom", Str "0.1.0-alpha.48"
                        "views", Str "0.1.38"
                        "webcoreBackend", Str "0.1.0-alpha.38"
                    ]
                "allocationReceipt", Str "Ranvier.WebCore docs/coordinate-evidence/allocation-absence.json"
                "privatePackages", hashes feed "*.nupkg" false false
                "executedNative", hashes runtime "*" true false
                "nativeAotExecutable",
                Obj
                    [
                        "path", Str (managed </> "aot/Native.exe")
                        "sha256", Str (sha (managed </> "aot/Native.exe"))
                    ]
                "runs",
                Obj
                    [
                        "native-jit-full", jit
                        "native-aot-full", aot
                        "chromium-full", chromium
                        "baseline", Str "#144 final managed run C:/wk/blob-artifacts/managed/final-1 (JIT/AOT 115, Chromium 84)"
                    ]
                "jitAotPassLinesIdentical", Bool (jitLines = aotLines)
                "repeats",
                Obj
                    [
                        "aotCoordinatesOnly", repeats (managed </> "aot-coordinates-repeat30.txt")
                        "chromiumCoordinatesOnly", repeats (managed </> "chromium-coordinates-repeat30.txt")
                    ]
                "wrapperRegeneration",
                Obj
                    [
                        "objectsFs",
                        Str (
                            sha (
                                views
                                </> "src/Ranvier.View.WebCore/Generated/Objects.fs"
                            )
                        )
                        "reportTxt",
                        Str (
                            sha (
                                views
                                </> "src/Ranvier.View.WebCore/Generated/report.txt"
                            )
                        )
                        "result", Str "identical: preview.45 adds no generated DOM members"
                    ]
                "fixture",
                Obj
                    [
                        "shared", Str "tests/NativeApi.Conformance/CoordinateChecks.fs"
                        "nativeChecks", number 304
                        "chromiumChecks", number 304
                        "nativeLifetimeChecks", number 11
                    ]
                "coreAndViewState", Str "docs/superpowers/plans/2026-10-31-coordinate-spaces.md: no core primitives; no view-owned state"
                "qualifications",
                strings
                    [
                        "Chromium element spaces are the affine product of the computed transforms placed by getBoundingClientRect; perspective, perspective() and preserve-3d chains, the translate/rotate/scale properties and CSS zoom read Unsupported."
                        "The native slim software path paints without 3D compositing: perspective chains convert as the engine paints and hit-tests them, 2.3 to 26.5 px from Chromium (native evidence)."
                        "Host is the page-scaled surface space: a page cannot set its page scale in Chromium, so Host equals Client there; the native runner asserts Host = Client x 2 at page scale 2, origin 40, 60, in both directions."
                    ]
            ]

    let output = write views "coordinate-spaces" false evidence
    runSummary jit aot chromium evidence output

let private hostStrings wk (args: string array) =
    let views = wk </> "rv-strings2"
    let managed = wk </> "str2-artifacts/managed" </> args[0]
    let feed = wk </> "str2-local-feed"

    let runtime =
        wk
        </> "native-strings2/artifacts"
        </> (args[1] + "-frozen")
        </> "runtimes/win-x64/native"

    let jit, jitLines = archiveRun "wc145" managed "jit" "NATIVE_API"
    let aot, aotLines = archiveRun "wc145" managed "aot" "NATIVE_API"
    let chromium, _ = archiveRun "wc145" managed "chromium" "BROWSER_API"

    let evidence =
        Obj
            [
                "schemaVersion", number 1
                "group", Str "#145 hand-written native string inputs with byte lengths"
                "status", Str "green (private integration; not accepted)"
                "route",
                Str
                    "Every free-text input of the hand-written native header and RvClipboardWrite data carry a UTF-8 byte count (Native47 / ABI55 placeholders; root renumbers at batch integration)"
                "issue", Str "https://github.com/ranvier-org/Ranvier.WebCore/issues/145"
                "coreSourceCommit", head true (wk </> "rv-strings2-core") "HEAD"
                "viewsSourceCommit", head true views "HEAD"
                "stackedOn", Obj [ "core", Str args[2]; "views", Str args[3] ]
                "nativeProducer",
                Obj
                    [
                        "branch", Str "codex/native-api-host-string-inputs"
                        "head", head true (wk </> "native-strings2") "HEAD"
                        "abi", number 55
                        "runtime", Str ("native-strings2 artifacts/" + args[1] + "-frozen")
                        "evidence", Str "Ranvier.WebCore docs/host-string-input-evidence/final-evidence.json"
                        "runtimeSourceHead",
                        readJson (runtime </> "../../../runtime-receipt.json")
                        |> field "sourceHead"
                    ]
                "versions",
                Obj
                    [
                        "native", Str "0.1.0-preview.47"
                        "dom", Str "0.1.0-alpha.50"
                        "views", Str "0.1.40"
                        "webcoreBackend", Str "0.1.0-alpha.40"
                        "note", Str "placeholders under pipeline v2"
                    ]
                "allocationReceipt", Str "Ranvier docs/research/native-api-delivery/str2-managed50-allocation.json (released reservation)"
                "privatePackages", hashes feed "*.nupkg" false false
                "executedNative", hashes runtime "*" true false
                "nativeAotExecutable",
                Obj
                    [
                        "path", Str (managed </> "aot/Native.exe")
                        "sha256", Str (sha (managed </> "aot/Native.exe"))
                    ]
                "runs", Obj [ "native-jit-full", jit; "native-aot-full", aot; "chromium-full", chromium ]
                "baseline",
                Obj
                    [
                        "run", Str "C:/wk/cascade-artifacts/managed-c25/final-1 (C25 f06cb30)"
                        "jit", number 119
                        "aot", number 119
                        "chromium", number 86
                        "superset", readJson (managed </> "superset.json")
                    ]
                "jitAotPassLinesIdentical", Bool (List.map lineKey jitLines = List.map lineKey aotLines)
                "repeats",
                Obj
                    [
                        "jitHostStringsOnly", Str ((localeText (managed </> "jit-wc145-repeat30.txt")).Trim())
                        "aotHostStringsOnly", Str ((localeText (managed </> "aot-wc145-repeat30.txt")).Trim())
                        "chromiumHostStringsOnly", Str ((localeText (managed </> "chromium-wc145-repeat30.txt")).Trim())
                    ]
                "wrapperRegeneration",
                Obj
                    [
                        "objectsFs",
                        Str (
                            sha (
                                views
                                </> "src/Ranvier.View.WebCore/Generated/Objects.fs"
                            )
                        )
                        "result", Str "not regenerated: the native generated DOM (gen/, RanvierWebCoreDom.h) equals C25 f13cdbb"
                    ]
                "fixture",
                Obj
                    [
                        "shared", Str "tests/NativeApi.Conformance/HostStringChecks.fs"
                        "nativeChecks", number 5
                        "chromiumChecks", number 5
                        "nativeHostChecks", number 5
                        "nativeLifetimeChecks", number 1
                    ]
                "qualifications",
                strings
                    [
                        "Key text, composition commit, clipboard paste and copy, and SVG markup are native host inputs without a browser equivalent (WC145 HOST)."
                        "Copied data carries no U+0000: WebKit drops it from the selected text and markup, and page-supplied data needs ClipboardEvent.clipboardData and DataTransfer from the clipboard and drag groups; the copy check uses multi-byte text."
                    ]
            ]

    let output = write views "host-strings" false evidence
    runSummary jit aot chromium evidence output

let private inspectorDiagnostics wk (args: string array) =
    let views = wk </> "rv-inspect"
    let managed = wk </> "inspect-artifacts/managed-h08" </> args[0]
    let feed = wk </> "h08-local-feed"

    let runtime =
        wk
        </> "native-inspect/artifacts/native42-candidate-3-frozen/runtimes/win-x64/native"

    let jit, jitLines = archiveRun "h08" managed "jit" "NATIVE_API"
    let aot, aotLines = archiveRun "h08" managed "aot" "NATIVE_API"
    let chromium, _ = archiveRun "h08" managed "chromium" "BROWSER_API"

    let evidence =
        Obj
            [
                "schemaVersion", number 1
                "group", Str "H08 native inspector hooks"
                "status", Str "green (private integration; not accepted)"
                "route", Str "Engine render tree, style rule collector and box geometry (Native42 / ABI50), opt-in per host, no inspector frontend"
                "issue", Str "https://github.com/ranvier-org/Ranvier.WebCore/issues/113"
                "coreSourceCommit", head true (wk </> "rv-inspect-core") "HEAD"
                "viewsSourceCommit", head true views "HEAD"
                "stackedOn", Obj [ "core", Str args[1]; "views", Str args[2] ]
                "nativeProducer",
                Obj
                    [
                        "branch", Str "codex/native-api-inspector-hooks"
                        "head", head true (wk </> "native-inspect") "HEAD"
                        "abi", number 50
                        "runtime", Str "native-inspect artifacts/native42-candidate-3-frozen"
                        "evidence", Str "Ranvier.WebCore docs/inspector-evidence/final-evidence.json"
                    ]
                "versions",
                Obj
                    [
                        "native", Str "0.1.0-preview.42"
                        "dom", Str "0.1.0-alpha.45"
                        "views", Str "0.1.35"
                        "webcoreBackend", Str "0.1.0-alpha.35"
                    ]
                "allocationReceipt", Str "Ranvier docs/research/native-api-delivery/h08-managed45-allocation.json"
                "privatePackages", hashes feed "*.nupkg" false false
                "executedNative", hashes runtime "*" true false
                "nativeAotExecutable",
                Obj
                    [
                        "path", Str (managed </> "aot/Native.exe")
                        "sha256", Str (sha (managed </> "aot/Native.exe"))
                    ]
                "runs",
                Obj
                    [
                        "native-jit-full", jit
                        "native-aot-full", aot
                        "chromium-full", chromium
                        "i11BaselinePassLines",
                        Obj
                            [
                                "jitAot", number 109
                                "chromium", number 81
                                "logs", Str "C:/wk/ei-artifacts/runs (sha 6ebc1fbe, b31a3b6f)"
                                "missing", Arr []
                                "added", Obj [ "jitAot", number 2; "chromium", number 1 ]
                            ]
                    ]
                "jitAotPassLinesIdentical", Bool (List.map lineKey jitLines = List.map lineKey aotLines)
                "repeats",
                Obj
                    [
                        "aotDiagnosticsOnly", Str ((localeText (managed </> "aot-diagnostics-repeat30.txt")).Trim())
                        "chromiumDiagnosticsOnly", Str ((localeText (managed </> "chromium-diagnostics-repeat30.txt")).Trim())
                    ]
                "wrapperRegeneration",
                Obj
                    [
                        "objectsFs",
                        Str (
                            sha (
                                views
                                </> "src/Ranvier.View.WebCore/Generated/Objects.fs"
                            )
                        )
                        "reportTxt",
                        Str (
                            sha (
                                views
                                </> "src/Ranvier.View.WebCore/Generated/report.txt"
                            )
                        )
                        "result", Str "identical: preview.42 adds no generated DOM members"
                    ]
                "fixture",
                Obj
                    [
                        "shared", Str "tests/NativeApi.Conformance/DiagnosticsChecks.fs"
                        "nativeChecks", number 73
                        "chromiumChecks", number 46
                        "nativeLifetimeChecks", number 8
                    ]
                "qualifications",
                strings
                    [
                        "Chromium exposes no render tree or matched-rule list to pages: the browser provider reads both, and a developer-tools frontend, as Unsupported."
                        "The browser box model is derived from getBoundingClientRect and the computed widths, and reads Unsupported for a transformed element or ancestor."
                        "Render-tree text is engine-specific: the fixture asserts structure, never text equality with another engine."
                    ]
            ]

    let output = write views "inspector-diagnostics" false evidence
    runSummary jit aot chromium evidence output

let private pointerInput views wk (args: string array) =
    let managed = wk </> "pointer-artifacts/managed" </> args[0]
    let feed = wk </> "pointer-local-feed"

    let runtime =
        wk
        </> "pointer-artifacts/stage/runtimes/win-x64/native"

    let baseline = wk </> "int1-tools/runs/final-1"
    let jit, _ = baselineRun Pointer managed baseline "jit" "NATIVE_API"
    let aot, _ = baselineRun Pointer managed baseline "aot" "NATIVE_API"
    let chromium, _ = baselineRun Pointer managed baseline "chromium" "BROWSER_API"

    let evidence =
        Obj
            [
                "schemaVersion", number 1
                "groups", Str "I03 touch payloads and injection, I04 pen/pointer fidelity, I06 relative pointer capture/lock"
                "status", Str "green (private integration; not accepted)"
                "issues",
                strings
                    [
                        "https://github.com/ranvier-org/Ranvier.WebCore/issues/101"
                        "https://github.com/ranvier-org/Ranvier.WebCore/issues/102"
                        "https://github.com/ranvier-org/Ranvier.WebCore/issues/103"
                    ]
                "viewsSourceCommit", head true views "HEAD"
                "coreSourceCommit", head true (wk </> "rv-pointer-core") "HEAD"
                "nativeProducer",
                Obj
                    [
                        "branch", Str "codex/native-api-pointer-input"
                        "head", head true (wk </> "native-pointer") "HEAD"
                        "abi", Str "54 (placeholder)"
                        "runtime", Str "C:/wk/pointer-artifacts/pointer-candidate-4 (full rebuild, ENABLE_TOUCH_EVENTS and ENABLE_POINTER_LOCK)"
                        "evidence", Str "Ranvier.WebCore docs/pointer-input-evidence/final-evidence.json"
                    ]
                "versions",
                Obj
                    [
                        "native", Str "0.1.0-preview.46 (private)"
                        "dom", Str "0.1.0-alpha.49 (private)"
                    ]
                "privatePackages", hashes feed "*.nupkg" false false
                "executedNative", hashes runtime "*.dll" false false
                "jit", jit
                "aot", aot
                "chromium", chromium
                "fixture", Obj [ "shared", number 61; "nativeOnly", number 13 ]
                "repeat30", Str ((localeText (managed </> "repeat30/summary.txt")).Trim())
                "qualifications",
                strings
                    [
                        "Chromium may dispatch pointerlockchange more than once for one grant; the fixture checks the distinct lock targets."
                        "Headless Chromium grants pointer lock without a gesture or embedder; the native host waits for resolveLock, and the gesture refusal and denial are native-only checks."
                        "Touch pointer ids are engine-assigned: native 2 + contact id (native-only check), Chromium its own; the shared fixture checks identity per contact."
                        "Kind.Touch 140 and Kind.TouchList 141 are placeholder release kinds for root renumbering."
                    ]
            ]

    let output = write views "pointer-input" false evidence

    let counts =
        Obj [ for name, _ in modes -> name, field "passLines" (field name evidence) ]

    String.concat
        " "
        [
            format 0 counts
            (localeText (managed </> "repeat30/summary.txt")).Trim()
            sha output
        ]

let private stringInputs views wk (args: string array) =
    let managed, baseline, feed, stage =
        path args[0], path args[1], path args[2], path args[3]

    let runs =
        Obj
            [
                for name, prefix in modes ->
                    name,
                    baselineRun StringInputs managed baseline name prefix
                    |> fst
            ]

    let evidence =
        Obj
            [
                "schemaVersion", number 1
                "group", Str "WebCore #142 length-delimited generated string inputs"
                "status", Str "green (private integration; not accepted)"
                "issue", Str "https://github.com/ranvier-org/Ranvier.WebCore/issues/142"
                "coreSourceCommit", head true (wk </> "rv-strings-core") "HEAD"
                "viewsSourceCommit", head true views "HEAD"
                "nativeProducer",
                Obj
                    [
                        "head", head true (wk </> "native-strings") "HEAD"
                        "abi", number 51
                        "runtime", Str "native-strings artifacts/native43-candidate-3-frozen"
                        "evidence", Str "Ranvier.WebCore docs/string-input-evidence/final-evidence.json"
                    ]
                "versions",
                Obj
                    [
                        "native", Str "0.1.0-preview.43"
                        "dom", Str "0.1.0-alpha.46"
                        "views", Str "0.1.36"
                        "webcoreBackend", Str "0.1.0-alpha.36"
                    ]
                "allocationReceipt", Str "Ranvier docs/research/native-api-delivery/str1-managed46-allocation.json"
                "baseline",
                Obj
                    [
                        "runs", Str baseline
                        "note", Str "H08 final managed runs (JIT/AOT 111, Chromium 82)"
                    ]
                "privatePackages", hashes feed "*.nupkg" false false
                "executedNative", hashes stage "*" true true
                "runs", runs
                "stringChecks",
                Obj
                    [
                        "assertions", number 18
                        "lifetime", number 1
                        "repeats", Str ((localeText (managed </> "strings-repeat30.txt")).Trim())
                    ]
            ]

    let output = write views "string-inputs" true evidence

    let repr (line: string) =
        let delimiter =
            if line.Contains ("'") && not (line.Contains ('"')) then
                "\""
            else
                "'"

        delimiter
        + line.Replace("\\", "\\\\").Replace(delimiter, "\\" + delimiter).Replace("\t", "\\t")
        + delimiter

    let summaries =
        [
            for name, _ in modes do
                let run = field name runs

                let missing =
                    match field "missingFromBaseline" run with
                    | Arr xs ->
                        xs
                        |> List.choose (function
                            | Str s -> Some (repr s)
                            | _ -> None)
                    | _ -> []

                let lines = String.concat ", " missing
                yield $"'{name}': ({count run}, [{lines}])"
        ]

    String.concat " " [ output; sha output; "{" + String.concat ", " summaries + "}" ]


module private MemoryCache =
    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Create = delegate of int * int -> nativeint

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Drop = delegate of nativeint -> unit

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Load = delegate of nativeint * string -> int

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Element = delegate of nativeint * string -> nativeint

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Attribute = delegate of nativeint * string * string -> int

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Cycle = delegate of int -> int

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Collect = delegate of unit -> unit

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Handler = delegate of nativeint * nativeint * nativeint -> unit

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type SetHandler = delegate of nativeint * nativeint * nativeint -> int

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Finish = delegate of nativeint * nativeint * int * string -> int

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Completion = delegate of nativeint * int * int * int -> unit

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Decode = delegate of nativeint * nativeint * nativeint * nativeint * byref<uint64> -> int

    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Release = delegate of uint64 -> int

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)>]
    extern nativeint LoadLibraryExW(string file, nativeint reserved, uint32 flags)

    let private bind<'T when 'T :> Delegate> library name =
        Marshal.GetDelegateForFunctionPointer<'T>(NativeLibrary.GetExport (library, name))

    let run dir rounds =
        let file = Path.GetFullPath (dir </> "RanvierWebCoreHost.dll")
        let library = LoadLibraryExW (file, 0n, 0x1100u)

        if library = 0n then
            raise (ComponentModel.Win32Exception (Marshal.GetLastWin32Error (), "Cannot load " + file))

        let create = bind<Create> library "rv_host_create"
        let destroy = bind<Drop> library "rv_host_destroy"
        let load = bind<Load> library "rv_host_load_html"
        let element = bind<Element> library "rv_document_create_element"
        let attribute = bind<Attribute> library "rv_element_set_attribute"
        let drop = bind<Drop> library "rv_node_release"
        let cycle = bind<Cycle> library "rv_run_loop_cycle"
        let collect = bind<Collect> library "rv_collect_garbage"
        let purge = bind<Collect> library "rv_release_memory"
        let setHandler = bind<SetHandler> library "rv_host_set_resource_handler"
        let finish = bind<Finish> library "rv_resource_load_finish"
        let decode = bind<Decode> library "rv_image_decode"
        let release = bind<Release> library "rv_resource_release"
        // The original probe serves this exact 3 x 2 opaque red RGBA PNG on every request.
        let image =
            Convert.FromBase64String ("iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAYAAACddGYaAAAAEUlEQVR4nGP4z8DwH4YZkDkAm34L9XKwuTwAAAAASUVORK5CYII=")

        let requests = Collections.Generic.List<string>()
        let outcomes = Collections.Generic.Dictionary<nativeint, string>()

        let handler =
            Handler (fun _ resource address ->
                requests.Add (Marshal.PtrToStringUTF8 (address))
                let pinned = GCHandle.Alloc (image, GCHandleType.Pinned)

                try
                    finish.Invoke (resource, pinned.AddrOfPinnedObject (), image.Length, "image/png")
                    |> ignore
                finally
                    pinned.Free ())

        let completion =
            Completion (fun context outcome width height -> outcomes[context] <- $"({outcome}, {width}, {height})")

        let host = create.Invoke (100, 100)
        let mutable tag = 0n

        let navigate () =
            load.Invoke (host, "<!DOCTYPE html><html><body></body></html>")
            |> ignore

            cycle.Invoke (5) |> ignore

        let decodeUrl url =
            let node = element.Invoke (host, "img")
            attribute.Invoke (node, "src", url) |> ignore
            tag <- tag + 1n
            let mutable operation = 0UL

            decode.Invoke (host, node, Marshal.GetFunctionPointerForDelegate<Completion>(completion), tag, &operation)
            |> ignore

            let mutable attempts = 0

            while attempts < 200 && not (outcomes.ContainsKey (tag)) do
                cycle.Invoke (5) |> ignore
                attempts <- attempts + 1

            release.Invoke (operation) |> ignore

            node,
            (match outcomes.TryGetValue (tag) with
             | true, value -> value
             | _ -> "None")

        try
            setHandler.Invoke (host, Marshal.GetFunctionPointerForDelegate<Handler>(handler), 0n)
            |> ignore

            navigate ()

            let results =
                [
                    for mode in [ "retained"; "released"; "purged"; "evicted"; "navigated" ] do
                        let rows =
                            [
                                for n in 0 .. rounds - 1 do
                                    let url = $"https://cache-probe.invalid/{mode}/{n}.png"

                                    let countRequests () =
                                        requests |> Seq.filter ((=) url) |> Seq.length

                                    let first, _ = decodeUrl url
                                    let before = countRequests ()

                                    if mode <> "retained" then
                                        drop.Invoke (first)

                                    match mode with
                                    | "purged" ->
                                        collect.Invoke ()
                                        cycle.Invoke (5) |> ignore
                                        purge.Invoke ()
                                    | "evicted" ->
                                        for _ in 1..3 do
                                            cycle.Invoke (50) |> ignore
                                            collect.Invoke ()

                                        purge.Invoke ()
                                        cycle.Invoke (5) |> ignore
                                    | "navigated" -> navigate ()
                                    | _ -> ()

                                    let again, outcome = decodeUrl url
                                    let delta = countRequests () - before
                                    drop.Invoke (again)

                                    if mode = "retained" && first <> 0n then
                                        drop.Invoke (first)

                                    yield number delta, outcome
                            ]

                        yield
                            mode,
                            Obj
                                [
                                    "reloadRequests", Arr (List.map fst rows)
                                    "reloadOutcomes", strings (List.map snd rows |> Set.ofList)
                                ]
                ]

            Obj results |> format 2
        finally
            destroy.Invoke (host)
            GC.KeepAlive (handler)
            GC.KeepAlive (completion)

open Ranvier.Build

let private output (ctx: CommandContext) (collect: unit -> string) =
    try
        ctx.Out.WriteLine ((collect ()).Replace("\n", Environment.NewLine))
        0
    with
    | :? IOException as error ->
        ctx.Err.WriteLine error.Message
        1
    | :? InvalidDataException as error ->
        ctx.Err.WriteLine error.Message
        1
    | :? FormatException as error ->
        ctx.Err.WriteLine error.Message
        1
    | :? ComponentModel.Win32Exception as error ->
        ctx.Err.WriteLine error.Message
        1

let private collector name names (collect: string array -> string) =
    command name {
        let! arguments = Input.traverse Arg.string names
        let! ctx = Command.context
        return output ctx (fun () -> collect (List.toArray arguments))
    }

let commandFor views =
    let wk = legacyRoot ()

    let canvasCommand name =
        let group, repeatName, qualifications = canvasGroups[name]

        collector name [ "RUN"; "BASELINE"; "NATIVE" ] (fun args ->
            canvas views name group repeatName qualifications (path args[0]) (path args[2]) [ path args[1] ])

    command "evidence" {
        canvasCommand "canvas-context"
        canvasCommand "canvas-paths"
        canvasCommand "canvas-state"
        canvasCommand "canvas-paints"
        canvasCommand "canvas-pixels"
        canvasCommand "canvas-export"

        command "canvas-text" {
            let! managed = Arg.string "RUN"
            and! native = Arg.string "NATIVE"
            and! baselines = Arg.strings "BASELINES"
            let! ctx = Command.context
            let group, repeatName, qualifications = canvasGroups["canvas-text"]

            return
                output ctx (fun () ->
                    canvas views "canvas-text" group repeatName qualifications (path managed) (path native) (List.map path baselines))
        }

        collector "media-queries" [ "RUN"; "BASELINE"; "NATIVE" ] (fun args -> mediaQueries views (path args[0]) (path args[1]) (path args[2]))
        collector "string-inputs" [ "RUN"; "BASELINE"; "FEED"; "STAGE" ] (stringInputs views wk)
        collector "pointer-input" [ "RUN-LABEL" ] (pointerInput views wk)
        collector "coordinate-spaces" [ "RUN-LABEL"; "STACK-NOTE" ] (coordinateSpaces wk)
        collector "blob-urls" [ "RUN-LABEL"; "CANDIDATE"; "CORE-NOTE"; "VIEWS-NOTE" ] (blobUrls wk)
        collector "host-strings" [ "RUN-LABEL"; "CANDIDATE"; "CORE-NOTE"; "VIEWS-NOTE" ] (hostStrings wk)
        collector "inspector-diagnostics" [ "RUN-LABEL"; "CORE-NOTE"; "VIEWS-NOTE" ] (inspectorDiagnostics wk)

        collector
            "cascade-diagnostics"
            [
                "RUN-LABEL"
                "CORE-NOTE"
                "VIEWS-NOTE"
                "CANDIDATE"
                "BASELINE-NATIVE"
                "BASELINE-CHROMIUM"
                "NOTE"
            ]
            (cascadeDiagnostics wk)

        command "memory-cache-probe" {
            let! dir = Arg.string "RUNTIME"
            and! rounds = Arg.stringOption "ROUNDS"
            let! ctx = Command.context
            return output ctx (fun () -> MemoryCache.run dir (rounds |> Option.map int |> Option.defaultValue 10))
        }
    }
