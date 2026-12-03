module Ranvier.View.Build.PerformanceFixtures

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Ranvier.Build

let private require condition message =
    if not condition then
        invalidOp message

let private read path =
    let text = File.ReadAllText path

    try
        JsonNode.Parse text
    with :? JsonException ->
        // Python's benchmark reader accepts bare NaN and infinities as numeric evidence.
        let marker = Guid.NewGuid().ToString("N")
        let pattern = """("(?:\\.|[^"\\])*")|(-?Infinity|NaN)"""

        let tagged =
            Regex.Replace (
                text,
                pattern,
                fun (m: Match) ->
                    if m.Groups[2].Success then
                        "\"" + marker + m.Value + "\""
                    else
                        m.Value
            )

        let rec restore (node: JsonNode) =
            match node with
            | :? JsonArray as children -> children |> Seq.toArray |> Array.iter restore
            | :? JsonObject as fields ->
                fields
                |> Seq.map _.Value
                |> Seq.toArray
                |> Array.iter restore
            | :? JsonValue as value when value.GetValueKind () = JsonValueKind.String ->
                let s = value.GetValue<string>()

                if s.StartsWith (marker, StringComparison.Ordinal) then
                    let replacement =
                        JsonValue.Create (Double.Parse (s.Substring (marker.Length), CultureInfo.InvariantCulture))

                    match node.Parent with
                    | :? JsonObject as parent -> parent[node.GetPropertyName ()] <- replacement
                    | :? JsonArray as parent -> parent[node.GetElementIndex ()] <- replacement
                    | _ -> invalidOp "Expected a benchmark record"
            | _ -> ()

        let result = JsonNode.Parse tagged
        restore result
        result

let private prop (name: string) (node: JsonNode) =
    if node.AsObject().ContainsKey name then
        node[name]
    else
        invalidOp $"'{name}'"

let private items (node: JsonNode) =
    node.AsArray () |> Seq.toArray

let private str (node: JsonNode) =
    node.GetValue<string>()

let private num (node: JsonNode) =
    node.GetValue<double>()

let private number key row =
    prop key row |> num

let private jsonText (value: string) =
    JsonValue.Create (value) :> JsonNode

let private jsonNumber (value: float) =
    JsonValue.Create (value) :> JsonNode

let private obj fields =
    let result = JsonObject ()

    for key, (value: JsonNode) in fields do
        result.Add (key, value)

    result

let private floatLiteral (value: float) =
    let text = value.ToString ("R", CultureInfo.InvariantCulture)

    if not (Double.IsFinite value) then
        text
    elif text.Contains ('E') then
        text.ToLowerInvariant ()
    elif abs value >= 1e16 then
        let digits = text.TrimStart ('-')
        let tail = digits.Substring(1).TrimEnd('0')
        let fraction = if tail = "" then "" else "." + tail

        (if value < 0. then "-" else "")
        + string digits[0]
        + fraction
        + "e+"
        + string (digits.Length - 1)
    elif text.Contains ('.') then
        text
    else
        text + ".0"

let private quote asciiOnly (value: string) =
    let buffer = StringBuilder ("\"")

    for c in value do
        match c with
        | '"' -> buffer.Append ("\\\"")
        | '\\' -> buffer.Append ("\\\\")
        | '\b' -> buffer.Append ("\\b")
        | '\u000C' -> buffer.Append ("\\f")
        | '\n' -> buffer.Append ("\\n")
        | '\r' -> buffer.Append ("\\r")
        | '\t' -> buffer.Append ("\\t")
        | _ when int c < 32 || (asciiOnly && int c >= 127) -> buffer.Append("\\u").Append((int c).ToString("x4", CultureInfo.InvariantCulture))
        | _ -> buffer.Append c
        |> ignore

    buffer.Append('"').ToString()

let private report (root: JsonNode) =
    let rec render depth (node: JsonNode) =
        let collection left right values =
            let lines = Seq.toArray values

            if lines.Length = 0 then
                left + right
            else
                let indent n =
                    Environment.NewLine + System.String (' ', 2 * n)

                left
                + indent (depth + 1)
                + String.concat ("," + indent (depth + 1)) lines
                + indent depth
                + right

        match node with
        | null -> "null"
        | :? JsonArray as rows -> collection "[" "]" (Seq.map (render (depth + 1)) rows)
        | :? JsonObject as fields ->
            fields
            |> Seq.map (fun kv ->
                quote true kv.Key
                + ": "
                + render (depth + 1) kv.Value)
            |> collection "{" "}"
        | :? JsonValue as value ->
            match value.TryGetValue<JsonElement>() with
            | true, element ->
                match element.ValueKind with
                | JsonValueKind.String -> quote true (element.GetString ())
                | JsonValueKind.Number ->
                    let raw = element.GetRawText ()

                    if raw.IndexOfAny ([| '.'; 'E'; 'e' |]) >= 0 then
                        floatLiteral (element.GetDouble ())
                    elif raw = "-0" then
                        "0"
                    else
                        raw
                | _ -> element.GetRawText ()
            | _ ->
                match value.TryGetValue<double>() with
                | true, d -> floatLiteral d
                | _ -> quote true (str value)
        | _ -> invalidOp "Unknown JSON value"

    render 0 root

let private median values =
    let sorted = Seq.sort values |> Seq.toArray
    let i = sorted.Length / 2

    if sorted.Length % 2 = 1 then
        sorted[i]
    else
        (sorted[i - 1] + sorted[i]) / 2.

let private bytesPerOperation row =
    let iterations = number "iterations" row
    require (iterations <> 0.) "division by zero"
    number "allocatedBytes" row / iterations

let private middleSample values =
    let sorted = values |> Seq.sortBy num |> Seq.toArray
    sorted[sorted.Length / 2].DeepClone()

let private matchFields =
    [
        "schemaVersion"
        "benchmarkProtocol"
        "scenario"
        "logicalLines"
        "requestedRenderer"
        "hidden"
        "tracing"
        "interactive"
        "gpuFramePipeline"
        "boundedImeContext"
        "os"
        "machineId"
        "liveLines"
    ]

let private failures (before: JsonNode array) (after: JsonNode array) =
    let errors = ResizeArray<string>()

    if before.Length < 5 || before.Length <> after.Length then
        errors.Add "at least five matched repetitions required"
    else
        try
            let identity row =
                matchFields
                |> List.map (fun field -> prop field row)

            let expected = identity before[0]

            let frames row =
                number "cpuFrames" row + number "gpuFrames" row

            for row in Array.append before after do
                let optionalZero key =
                    not (row.AsObject().ContainsKey key)
                    || JsonNode.DeepEquals (row[key], jsonNumber 0.)

                if not (optionalZero "analysisFailures") then
                    errors.Add "analysis failures cannot qualify"

                if not (optionalZero "pendingAtMeasurementEnd") then
                    errors.Add "work deferred beyond measured interval"

                if not (List.forall2 (fun a b -> JsonNode.DeepEquals (a, b)) expected (identity row)) then
                    errors.Add "workload/environment mismatch"

                if
                    not (JsonNode.DeepEquals (prop "schemaVersion" row, jsonNumber 1.))
                    || not (JsonNode.DeepEquals (prop "benchmarkProtocol" row, jsonText "owner-turn-v1"))
                then
                    errors.Add "unsupported protocol"

                for field in
                    [
                        "turnP95Ms"
                        "allocatedBytes"
                        "iterations"
                        "pendingWork"
                        "cpuFrames"
                        "gpuFrames"
                    ] do
                    let value = number field row

                    if not (Double.IsFinite value) || value < 0. then
                        errors.Add $"invalid {field}"

                let iterations = number "iterations" row

                if
                    iterations <= 0.
                    || iterations <> number "iterations" before[0]
                then
                    errors.Add "completed operation count mismatch"

                if number "pendingWork" row <> 0. then
                    errors.Add "unfinished work cannot qualify"

                if
                    frames row <= 0.
                    || frames row < frames before[0] * 0.95
                then
                    errors.Add "presentation coverage decreased"

            if errors.Count = 0 then
                let med f =
                    Array.map f >> median

                let latency = med (number "turnP95Ms")
                let baseline, current = latency before, latency after

                if current > max (baseline * 1.15) (baseline + 0.5) then
                    errors.Add (FormattableString.Invariant ($"p95 regression: {baseline:F3} -> {current:F3} ms"))

                let baseline, current = med bytesPerOperation before, med bytesPerOperation after

                if current > max (baseline * 1.20) (baseline + 256.) then
                    errors.Add (FormattableString.Invariant ($"allocation regression: {baseline:F1} -> {current:F1} bytes/op"))
        with ex ->
            errors.Add ("invalid evidence: " + ex.Message)

    errors.ToArray ()

let private verdict (pass: string) errors =
    if Array.isEmpty errors then
        Console.WriteLine pass
    else
        invalidOp (String.concat Environment.NewLine errors)

let compareDirectories before after scenario =
    let load dir =
        if not (Directory.Exists dir) then
            [||]
        else
            Directory.GetFiles (dir, scenario + "-*.json")
            |> Array.filter (fun path ->
                let stem = Path.GetFileNameWithoutExtension path
                let suffix = stem.Substring (stem.LastIndexOf ('-') + 1)

                suffix.Length > 0
                && Seq.forall Char.IsDigit suffix)
            |> Array.sort
            |> Array.map read

    failures (load before) (load after)
    |> verdict "PASS: latency, allocation and completed-work gates"

type private Output =
    | Inherit
    | DiscardStdout
    | ProcessLog of string

let private runFixture (seconds: int) output (arguments: string list) =
    let info =
        ProcessStartInfo (
            "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = (output <> Inherit),
            RedirectStandardError =
                (match output with
                 | ProcessLog _ -> true
                 | _ -> false)
        )

    for arg in arguments do
        info.ArgumentList.Add arg

    use child = Process.Start info

    let stdout =
        match output with
        | ProcessLog _ -> Some (child.StandardOutput.ReadToEndAsync ())
        | _ -> None

    let discard =
        if output = DiscardStdout then
            Some (child.StandardOutput.BaseStream.CopyToAsync Stream.Null)
        else
            None

    let stderr =
        if info.RedirectStandardError then
            Some (child.StandardError.ReadToEndAsync ())
        else
            None

    if not (child.WaitForExit (seconds * 1000)) then
        child.Kill (true)
        child.WaitForExit ()
        invalidOp $"Fixture exceeded {seconds}s: {arguments.Head}"

    match output, stdout, stderr with
    | ProcessLog path, Some a, Some b -> File.WriteAllText (path, (a.Result + b.Result).ReplaceLineEndings(Environment.NewLine))
    | _ -> ()

    discard
    |> Option.iter (fun task -> task.GetAwaiter().GetResult())

    require (child.ExitCode = 0) $"Fixture exited {child.ExitCode}: {arguments.Head}"

let runComparison baseline candidate root scenario iterations =
    let before, after = JsonArray (), JsonArray ()
    let pair = [ "baseline", baseline, before; "candidate", candidate, after ]

    for repetition in 0..4 do
        // random.Random(1701).shuffle on each fresh pair reverses only the fifth pair.
        let order = if repetition = 4 then List.rev pair else pair

        for label, fixture, rows in order do
            let dir =
                Directory.CreateDirectory(Path.Combine (root, label, string repetition)).FullName

            runFixture
                180
                (ProcessLog (Path.Combine (dir, "process.log")))
                [
                    Path.GetFullPath fixture
                    "--scenario"
                    scenario
                    "--iterations"
                    string iterations
                    "--repetitions"
                    "1"
                    "--lines"
                    "1000"
                    "--renderer"
                    "software"
                    "--no-trace"
                    "--interactive"
                    "--bounded-ime"
                    "--output"
                    dir
                ]

            rows.Add (read (Path.Combine (dir, scenario + "-1.json")))

    let errors = failures (items before) (items after)
    let results = obj [ "baseline", before; "candidate", after ]

    let comparison =
        obj [ "results", results; "failures", JsonArray (Array.map jsonText errors) ]

    File.WriteAllText (Path.Combine (root, "comparison.json"), report comparison)
    verdict "PASS: five interleaved matched runs" errors

let private saveCase root (results: JsonObject) name (summary: JsonObject) =
    results.Add (name, summary)
    File.WriteAllText (Path.Combine (root, "summary.json"), report results)

let runExtreme fixture root =
    Directory.CreateDirectory root |> ignore
    let results = JsonObject ()

    for scenario in [ "extreme-line"; "extreme-edit" ] do
        let before, after = ResizeArray<JsonNode>(), ResizeArray<JsonNode>()

        for repetition in 0..4 do
            for mode, rows, flags in [ "baseline", before, []; "optimized", after, [ "--horizontal-culling" ] ] do
                let dir = Path.Combine (root, $"{mode}-{repetition}")

                runFixture
                    120
                    DiscardStdout
                    ([
                        fixture
                        "--scenario"
                        scenario
                        "--lines"
                        "1"
                        "--iterations"
                        "100"
                        "--repetitions"
                        "1"
                        "--no-trace"
                        "--renderer"
                        "software"
                        "--output"
                        dir
                     ]
                     @ flags)

                rows.Add (read (Path.Combine (dir, scenario + "-1.json")))

        let summarize rows =
            obj
                [
                    "p95Ms", rows |> Seq.map (prop "turnP95Ms") |> middleSample
                    "bytesPerOperation",
                    rows
                    |> Seq.map bytesPerOperation
                    |> median
                    |> jsonNumber
                ]

        let baseline, optimized = summarize before, summarize after
        let summary = obj [ "baseline", baseline; "optimized", optimized ]
        saveCase root results scenario summary
        require (not (number "p95Ms" optimized > number "p95Ms" baseline * 1.25 + 0.5)) $"{scenario}: latency regression: {report summary}"

        require
            (not (number "bytesPerOperation" optimized > number "bytesPerOperation" baseline + 8192.))
            $"{scenario}: allocation regression: {report summary}"

    Console.WriteLine (report results)

let runSnapshot baseline candidate root =
    Directory.CreateDirectory root |> ignore
    let results = JsonObject ()

    for width, height in [ 800, 600; 1600, 1200 ] do
        for freshness in [ "fresh"; "reuse" ] do
            let name = $"{width}x{height}-{freshness}"
            let before, after = ResizeArray<JsonNode array>(), ResizeArray<JsonNode array>()
            let hashes = Collections.Generic.HashSet<string>()

            for repetition in 0..4 do
                for label, fixture, rows in [ "baseline", baseline, before; "candidate", candidate, after ] do
                    let path = Path.Combine (root, $"{name}-{label}-{repetition}.json")
                    runFixture 180 Inherit [ fixture; string width; string height; freshness; path ]
                    let row = read path

                    if label = "candidate" then
                        require ((prop "nativePixels" row).GetValue<bool>()) "Candidate requires snapshot-pixels-v1"

                    hashes.Add (str (prop "pngSha256" row)) |> ignore
                    rows.Add (items (prop "samples" row))

            let hashList = String.concat ", " hashes
            require (hashes.Count = 1) $"{name}: baseline and candidate PNG output differ: {hashList}"

            let summarize runs =
                [ "captureCallMs"; "ownerWorkMs"; "completionMs"; "allocatedBytes" ]
                |> List.map (fun field ->
                    let p95 run =
                        (run |> Array.map (prop field) |> Array.sortBy num)[28]

                    field, runs |> Seq.map p95 |> middleSample)
                |> obj

            let b, a = summarize before, summarize after
            let summary = obj [ "baseline", b; "candidate", a ]
            saveCase root results name summary

            let gate field limit message =
                require (not (number field a > limit)) $"{name}: {message}: {report summary}"

            gate "ownerWorkMs" (number "ownerWorkMs" b * 1.35 + 0.5) "owner latency regression"
            gate "completionMs" (number "completionMs" b * 1.35 + 2.) "completion latency regression"

            gate
                "allocatedBytes"
                (number "allocatedBytes" b
                 - float (width * height * 3))
                "intermediate RGBA allocation persists"

    Console.WriteLine (report results)


let private hash (bytes: byte[]) =
    Convert.ToHexStringLower (SHA256.HashData bytes)

let private arrayLiteral parts =
    "[| " + String.concat "; " parts + " |]"

let private stringLiteral (node: JsonNode) =
    if isNull node then "null" else quote false (str node)

let generateResize casesPath oraclePath nativePath output =
    let input path =
        let bytes = File.ReadAllBytes path
        use stream = new MemoryStream (bytes)
        use reader = new StreamReader (stream, Encoding.UTF8, true)
        JsonNode.Parse (reader.ReadToEnd ()), hash bytes

    let cases, casesHash = input casesPath
    let oracle, oracleHash = input oraclePath
    let native, nativeHash = input nativePath
    require (nativeHash = "23ef0c171e763e689a5192a8dabc5c33ec10a04993b0fd41512ac4f60eb68d7b") "Native CSS snapshot hash mismatch"

    for key, expected in
        [
            "source", "81da36620969e3bc268de4e78bc1659696cf12e9"
            "packageSha256", "9200a671148d39ccdb83c880aa8358dc348633152936fec2acdaf21e4446798b"
            "hostSha256", "c59c46d4bee89db84665793fd3bb9e899b2600b2ef2da17eeb0a7159899dd7cf"
        ] do
        require (str (prop key native) = expected) $"Native CSS {key} mismatch"

    let selected =
        items (prop "scenarios" cases)
        |> Array.filter (fun row -> (str (prop "name" row)).StartsWith("devicePixel", StringComparison.Ordinal))

    require (selected.Length = 8) "Expected eight device-pixel cases"
    let lines = ResizeArray<string>()

    lines.AddRange
        [
            "module internal NativeApiConformance.ResizeDevicePixelData"
            ""
            "/// <summary>A measured delivery, including CSS geometry and its device-pixel box.</summary>"
            "type Entry = string * string * float array"
            ""
            "/// <summary>Ordered mutations, Chromium device sizes and per-engine CSS measurements.</summary>"
            "type Case = { Name: string; Steps: string array array; Log: string array; Entries: Entry array; NativeCss: Entry array }"
            ""
            "// Generated by generate-resize-device-fixture.py; Chromium "
            + str (prop "browser" oracle)
            + "."
            "// Input SHA256: cases=" + casesHash
            "// Input SHA256: oracle=" + oracleHash
            ""
            "// Native CSS snapshot SHA256: " + nativeHash
            "/// <summary>The complete measured page used by the device-pixel cases.</summary>"
            "let markup = "
            + stringLiteral (prop "markup" cases)
            ""
            "/// <summary>Returns all eight device-pixel cases measured at scale 1, 1.5 or 2.</summary>"
            "let cases scale : Case array ="
            "    match scale with"
        ]

    let literals node =
        items node
        |> Array.map stringLiteral
        |> arrayLiteral

    let entryLine fields row =
        let values =
            fields
            |> Array.collect (fun key -> items (prop key row))

        let numbers =
            values
            |> Array.map (num >> floatLiteral)
            |> arrayLiteral

        let observer, target = stringLiteral (prop "o" row), stringLiteral (prop "t" row)
        lines.Add $"              {observer}, {target}, {numbers}"
        values.Length

    let mutable count = 0

    for scale in [ "1"; "1.5"; "2" ] do
        lines.Add ("    | " + floatLiteral (float scale) + " -> [|")

        for case in selected do
            let name = str (prop "name" case)
            let measured = oracle |> prop "scales" |> prop scale |> prop name

            let retained =
                native
                |> prop "results"
                |> prop scale
                |> prop name

            let statuses = items (prop "statuses" measured)

            require
                (statuses.Length > 0
                 && statuses |> Array.forall (fun s -> str s = "ok"))
                $"{scale}/{name}: invalid status"

            let same key a b =
                JsonNode.DeepEquals (prop key a, prop key b)

            for key in [ "log"; "statuses" ] do
                require (same key measured retained) $"{scale}/{name}: {key} differs"

            let entries, css = items (prop "entries" measured), items (prop "entries" retained)
            require (entries.Length = css.Length) $"{scale}/{name}: entry count differs"

            lines.Add (
                "        { Name = "
                + stringLiteral (prop "name" case)
            )

            lines.Add (
                "          Steps = "
                + (items (prop "steps" case)
                   |> Array.map literals
                   |> arrayLiteral)
            )

            lines.Add (
                "          Log = "
                + literals (prop "log" measured)
            )

            lines.Add "          Entries = [|"

            for row in entries do
                entryLine [| "rect"; "content"; "border"; "device" |] row
                |> ignore

            lines.Add "          |]"
            lines.Add "          NativeCss = [|"

            for i in 0 .. css.Length - 1 do
                for key in [ "o"; "t"; "device" ] do
                    require (same key entries[i] css[i]) $"{scale}/{name}/{i}: {key} differs"

                require (entryLine [| "rect"; "content"; "border" |] css[i] = 8) $"{scale}/{name}/{i}: expected eight CSS values"
                count <- count + 1

            lines.Add "          |] }"

        lines.Add "        |]"

    require (count = 105) "Expected 105 native entries"
    lines.Add "    | _ -> invalidArg (nameof scale) \"The resize oracle measures scales 1, 1.5 and 2.\""
    lines.Add ""
    File.WriteAllText (output, String.concat "\n" lines)

let checkComparison () =
    let sample =
        JsonNode.Parse (
            """{"schemaVersion":1,"scenario":"typing","logicalLines":1000,"requestedRenderer":"software","hidden":true,"tracing":false,"interactive":true,"gpuFramePipeline":false,"boundedImeContext":true,"iterations":600,"pendingWork":0,"turnP95Ms":10,"allocatedBytes":60000,"os":"test","machineId":"machine","runtimeHash":"host","benchmarkProtocol":"owner-turn-v1","liveLines":125,"cpuFrames":602,"gpuFrames":0}"""
        )

    let baseline = Array.create 5 sample

    let changed (key: string) value =
        let row = sample.DeepClone ()
        row.AsObject()[key] <- jsonNumber value
        row

    let check shouldPass rows label =
        require (Array.isEmpty (failures baseline rows) = shouldPass) ("Comparator control failed: " + label)

    check true (Array.create 5 (changed "turnP95Ms" 11.)) "small variance"
    check false baseline[0..3] "missing repetitions"

    for key, value in
        [
            "turnP95Ms", 13.
            "iterations", 300.
            "pendingWork", 1.
            "turnP95Ms", Double.NaN
            "turnP95Ms", infinity
            "turnP95Ms", -1.
            "logicalLines", 10.
            "liveLines", 0.
            "cpuFrames", 0.
            "cpuFrames", 300.
            "analysisFailures", 1.
            "pendingAtMeasurementEnd", 1.
            "allocatedBytes", 300000.
        ] do
        check false (Array.create 5 (changed key value)) key

    check false (Array.append baseline[0..3] [| changed "pendingWork" 10. |]) "last repetition"
    Console.WriteLine "PASS: responsiveness comparator controls"

let private perform f =
    Proc.ofAsync (async { return f () })

let private outputOpt = Opt.string "--output" |> Opt.required
let private scenarioOpt = Opt.string "--scenario" |> Opt.def "typing"

let compareCommand =
    command "compare-responsiveness" {
        stage "compare cohorts" {
            let! before = Arg.string "BASELINE"
            and! after = Arg.string "CANDIDATE"
            and! scenario = scenarioOpt
            perform (fun () -> compareDirectories before after scenario)
        }
    }

let controlsCommand =
    command "check-responsiveness-comparator" { stage "check comparator" { perform checkComparison } }

let runCommand =
    command "run-responsiveness-comparison" {
        stage "run matched fixtures" {
            let! before = Arg.string "BASELINE"
            and! after = Arg.string "CANDIDATE"
            and! output = outputOpt
            and! scenario = scenarioOpt
            and! iterations = Opt.int "--iterations" |> Opt.def 600
            perform (fun () -> runComparison before after output scenario iterations)
        }
    }

let extremeCommand =
    command "run-extreme-comparison" {
        stage "compare shaping" {
            let! fixture = Arg.string "FIXTURE"
            and! output = outputOpt
            perform (fun () -> runExtreme fixture output)
        }
    }

let snapshotCommand =
    command "compare-snapshot-performance" {
        stage "compare PNG capture" {
            let! before = Arg.string "BASELINE"
            and! after = Arg.string "CANDIDATE"
            and! output = outputOpt
            perform (fun () -> runSnapshot before after output)
        }
    }

let resizeCommand =
    command "generate-resize-device-fixture" {
        stage "generate measured fixture" {
            let! cases = Opt.string "--cases" |> Opt.required
            and! oracle = Opt.string "--oracle" |> Opt.required
            and! native = Opt.string "--native-css" |> Opt.required
            and! output = outputOpt
            perform (fun () -> generateResize cases oracle native output)
        }
    }
