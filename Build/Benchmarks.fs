module Ranvier.View.Build.Benchmarks

open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Ranvier.Build

let private playground root =
    Path.GetFullPath ("examples/Fable.Ranvier.Playground", root)

let private info cwd file args =
    let start =
        ProcessStartInfo (file, WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true)

    for arg in args do
        start.ArgumentList.Add arg

    start

let private capture cwd file args env =
    let start = info cwd file args
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true

    for key, value in env do
        start.Environment[key] <- value

    use child = Process.Start start

    let errors =
        child.StandardError.BaseStream.CopyToAsync (Console.OpenStandardError ())

    let output = child.StandardOutput.ReadToEnd ()
    child.WaitForExit ()
    errors.GetAwaiter().GetResult()

    if child.ExitCode <> 0 then
        failwith (
            file
            + " exited "
            + string child.ExitCode
            + "\n"
            + output
        )

    output

let private jsonOptions =
    JsonSerializerOptions (WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

let private snapshot root =
    let bench =
        Path.Combine (root, "experiments/Ranvier.View.Checks/SnapshotBench/SnapshotBench.fsproj")

    let samples = JsonArray ()
    let mutable runtime = null

    for replicate in 0..2 do
        let raw =
            capture root "dotnet" [ "run"; "--project"; bench; "--configuration"; "Release" ] [ "DOTNET_TieredCompilation", "0" ]

        let payload =
            raw.Split ('\n')
            |> Array.tryFind (fun line -> line.StartsWith ("{\"configuration\"", StringComparison.Ordinal))
            |> Option.defaultWith (fun () -> failwith "Snapshot benchmark returned no JSON")
            |> JsonNode.Parse

        runtime <- payload["runtime"].DeepClone()

        for sample in payload["samples"].AsArray() do
            let row = sample.DeepClone().AsObject()
            row.Add ("replicate", JsonValue.Create replicate)
            samples.Add row

        Console.WriteLine (
            "Completed .NET replicate "
            + string (replicate + 1)
        )

    let result = JsonObject ()
    result["runtime"] <- runtime
    result["configuration"] <- JsonValue.Create "Release"
    result["tieredCompilation"] <- JsonValue.Create false
    result["measuredAt"] <- JsonValue.Create (DateTime.UtcNow.ToString ("O"))
    result["baseCommit"] <- JsonValue.Create ((capture root "git" [ "rev-parse"; "HEAD" ] []).Trim())
    result["dirtyExperiment"] <- JsonValue.Create true
    result["independentProcesses"] <- JsonValue.Create 3
    result["warmups"] <- JsonValue.Create 3
    result["rounds"] <- JsonValue.Create 11
    result["samples"] <- samples

    let dir =
        Directory.CreateDirectory (Path.Combine (root, "docs/research/branch-snapshots"))

    File.WriteAllText (Path.Combine (dir.FullName, "dotnet-results.json"), result.ToJsonString (jsonOptions))

let private hmr root name strategy scenario seconds extra =
    let project = Path.Combine (root, "examples", name)

    let bin = Path.Combine (project, "bin/Debug/net10.0")

    let exe =
        (if Directory.Exists bin then
             Directory.EnumerateFiles bin
         else
             Seq.empty)
        |> Seq.tryFind (fun path ->
            let file = Path.GetFileName path

            String.Equals (file, name, StringComparison.OrdinalIgnoreCase)
            || String.Equals (file, name + ".exe", StringComparison.OrdinalIgnoreCase))
        |> Option.defaultWith (fun () -> failwith ("Build examples/" + name + " first."))

    let path = Path.GetFullPath (scenario, project)

    if not (File.Exists path) then
        failwith ("Scenario does not exist: " + path)

    let tag =
        strategy
        + Regex.Replace (String.concat "" extra, "[^a-z]", "", RegexOptions.IgnoreCase)

    if tag.IndexOfAny ([| '/'; '\\' |]) >= 0 then
        invalidArg "strategy" "Invalid log filename."

    if seconds < 0 || seconds > Int32.MaxValue / 1000 then
        invalidArg "seconds" "Invalid timeout."

    let log = Path.Combine (project, "bench", "log-" + tag + ".txt")

    let sources =
        Directory.GetFiles (project, "*.fs")
        |> Array.map (fun p -> p, File.ReadAllBytes p)

    try
        let start =
            info
                project
                exe
                ([ "dev"; "-hmr"; strategy; "-bench"; path ]
                 @ extra)

        start.RedirectStandardOutput <- true
        start.RedirectStandardError <- true
        use stdout = File.Create log
        use stderr = File.Create (log + ".err")
        use child = Process.Start start
        use interrupted = new Threading.CancellationTokenSource ()

        let cancel =
            ConsoleCancelEventHandler (fun _ e ->
                e.Cancel <- true
                interrupted.Cancel ())

        Console.CancelKeyPress.AddHandler cancel

        try
            let output = child.StandardOutput.BaseStream.CopyToAsync stdout
            let errors = child.StandardError.BaseStream.CopyToAsync stderr

            use deadline =
                new Threading.CancellationTokenSource (TimeSpan.FromSeconds (float seconds))

            use stop =
                Threading.CancellationTokenSource.CreateLinkedTokenSource (deadline.Token, interrupted.Token)

            try
                child.WaitForExitAsync(stop.Token).GetAwaiter().GetResult()
            with :? OperationCanceledException ->
                if not interrupted.IsCancellationRequested then
                    Console.WriteLine (
                        "TIMEOUT after "
                        + string seconds
                        + " s; killing "
                        + string child.Id
                    )

                if not child.HasExited then
                    child.Kill (true)

                child.WaitForExit ()

            System.Threading.Tasks.Task.WaitAll (output, errors)
            interrupted.Token.ThrowIfCancellationRequested ()
        finally
            Console.CancelKeyPress.RemoveHandler cancel

            if not child.HasExited then
                child.Kill (true)
                child.WaitForExit ()
    finally
        for path, bytes in sources do
            File.WriteAllBytes (path, bytes)

    for line in File.ReadLines log do
        Console.WriteLine (line)

    if FileInfo(log + ".err").Length > 0L then
        Console.WriteLine ("--- stderr ---")

        File.ReadLines (log + ".err")
        |> Seq.truncate 30
        |> Seq.iter Console.WriteLine

let private summarize root =
    let dir = Path.Combine (root, "examples/Ranvier.HmrCounter/bench/results")
    let first = Dictionary<string * string, ResizeArray<float>>()
    let data = Dictionary<string * string * string, ResizeArray<float * float>>()

    let add (table: Dictionary<_, ResizeArray<_>>) key value =
        if not (table.ContainsKey key) then
            table.Add (key, ResizeArray ())

        table[key].Add value

    for path in
        (if Directory.Exists dir then
             Directory.GetFiles (dir, "*.json")
         else
             [||]) do
        let m =
            Regex.Match (Path.GetFileName path, @"^(scenarios|scale-\d+rows|edge|shared)-(fine-stamped|fine-nochecker|fine|fsi|alc)-")

        if m.Success && not (path.Contains "run1") then
            let scenario, strategy = m.Groups[1].Value, m.Groups[2].Value
            let mutable cold = true

            for row in (JsonNode.Parse (File.ReadAllText path)).AsArray() do
                if not (isNull row["totalMs"]) then
                    let total = row["totalMs"].GetValue<float>()

                    if cold then
                        add first (scenario, strategy) total
                        cold <- false
                    else
                        if not (row.AsObject().ContainsKey "step") then
                            failwith "Missing step"

                        let step = row["step"]

                        let label =
                            Regex.Match((if isNull step then "" else step.GetValue<string>()), @"^(S6a|S\d)").Value

                        add data (scenario, strategy, label) (total, row["applyMs"].GetValue<float>())

    let median (values: float seq) =
        let sorted = Seq.sort values |> Seq.toArray

        if sorted.Length = 0 then
            "-"
        else
            let n = sorted.Length
            ((sorted[(n - 1) / 2] + sorted[n / 2]) / 2.).ToString("F0", CultureInfo.InvariantCulture)

    let strategies = [ "fine"; "fine-stamped"; "fine-nochecker"; "fsi"; "alc" ]

    let table scenario =
        Console.WriteLine (
            "| edit | "
            + (String.concat " | " strategies)
            + " |"
        )

        Console.WriteLine (
            "|---|"
            + (String.replicate strategies.Length "---|")
        )

        for key, label in
            [
                "S1", "static text"
                "S2", "static attribute"
                "S3", "reader logic"
                "S4", "handler logic"
                "S5", "structure (new element)"
                "S6a", "compile error (gated)"
                "S6", "state type change"
                "S7", "comment only"
                "S8", "list row reader"
            ] do
            let cells =
                strategies
                |> List.map (fun s ->
                    match data.TryGetValue ((scenario, s, key)) with
                    | true, xs ->
                        ((median (Seq.map fst xs))
                         + " ("
                         + (median (Seq.map snd xs))
                         + ")")
                    | _ -> "-")

            if
                scenario = "scenarios"
                || List.exists ((<>) "-") cells
            then
                Console.WriteLine (
                    "| "
                    + label
                    + " | "
                    + (String.concat " | " cells)
                    + " |"
                )

        Console.WriteLine ("")

    Console.WriteLine ("## Main scenario: median save-to-presented ms (apply ms), first reload excluded\n")
    table "scenarios"

    strategies
    |> List.map (fun s ->
        s
        + " "
        + (match first.TryGetValue (("scenarios", s)) with
           | true, xs -> median xs
           | _ -> "-"))
    |> String.concat ", "
    |> fun cells ->
        Console.WriteLine (
            "First reload of a session (cold JIT), median ms: "
            + cells
            + "\n"
        )

    for scenario in
        data.Keys
        |> Seq.map (fun (s, _, _) -> s)
        |> Set.ofSeq
        |> Set.remove "scenarios" do
        Console.WriteLine (
            "## "
            + scenario
            + ": median total ms (apply ms)\n"
        )

        table scenario

type private Change =
    {
        Name: string
        Hunks: (string * string) list
    }

let private parseChange path =
    let lines = (File.ReadAllText path).Replace("\r", "").TrimEnd().Split('\n')

    if
        lines.Length < 2
        || not (lines[0].StartsWith("--- a/"))
        || lines[1] <> "+++ b/" + lines[0].Substring(6)
    then
        failwith "Expected a single-file unified diff with matching paths"

    let hunks = ResizeArray<ResizeArray<string> * ResizeArray<string>>()

    for line in lines[2..] do
        if line.StartsWith ("@@ ") then
            hunks.Add (ResizeArray (), ResizeArray ())
        elif
            hunks.Count = 0
            || line.Length = 0
            || not (" +-".Contains line[0])
        then
            failwith "Invalid expected hunk line"
        else
            let before, after = hunks[hunks.Count - 1]

            if line[0] <> '+' then
                before.Add (line.Substring 1)

            if line[0] <> '-' then
                after.Add (line.Substring 1)

    let changes =
        hunks
        |> Seq.map (fun (a, b) -> String.concat "\n" a, String.concat "\n" b)
        |> List.ofSeq

    if
        changes.IsEmpty
        || changes
           |> List.exists (fun (a, b) -> a = "" || a = b)
    then
        failwith "Expected a nonempty change"

    {
        Name = lines[0].Substring(6)
        Hunks = changes
    }

let private generatedDiff root left right pattern patches =
    let argv = Array.append (Environment.GetCommandLineArgs ()) [| "--" |]

    if
        argv
        |> Array.pairwise
        |> Array.exists (fun (name, value) ->
            name = "--expected-hunk"
            && (value = "" || value.StartsWith ("--")))
    then
        failwith "--expected-hunk requires a file"

    let paths =
        if List.isEmpty patches then
            let dir = Path.Combine (root, "docs/research/2026-10-21-dom-twin")

            let manifest =
                JsonNode.Parse (File.ReadAllText (Path.Combine (dir, "production-changes.json")))

            [
                for path in manifest["patches"].AsArray() -> Path.Combine (dir, path.GetValue<string>())
            ]
        else
            patches

    let changes = paths |> List.map parseChange

    let expected =
        changes
        |> Seq.map (fun c -> c.Name, c.Hunks)
        |> Map.ofSeq

    if expected.Count <> changes.Length then
        failwith "Expected changes must name distinct files"

    let allow =
        Regex (
            pattern,
            RegexOptions.ECMAScript
            ||| RegexOptions.CultureInvariant
        )

    let files dir =
        let rec walk sub =
            seq {
                for entry in Directory.EnumerateFileSystemEntries sub do
                    if Directory.Exists entry then
                        if Path.GetFileName entry <> "fable_modules" then
                            yield! walk entry
                    elif entry.EndsWith (".js", StringComparison.Ordinal) then
                        yield Path.GetRelativePath(dir, entry).Replace('\\', '/')
            }

        walk dir

    let body dir name =
        let path = Path.Combine (dir, name)

        if not (File.Exists path) then
            None
        else
            (File.ReadAllText path).Replace("\r", "").Split('\n')
            |> Seq.filter (fun line -> not (line.StartsWith ("import ", StringComparison.Ordinal)))
            |> String.concat "\n"
            |> Some

    let mutable failed = false

    for name in
        Seq.concat [ files left; files right; Map.keys expected ]
        |> Set.ofSeq do
        let a, b = body left name, body right name

        let allowed =
            match Map.tryFind name expected with
            | None -> allow.IsMatch name
            | Some hunks ->
                let replace input (before: string, after: string) =
                    input
                    |> Option.bind (fun (s: string) ->
                        let at = s.IndexOf (before, StringComparison.Ordinal)

                        if
                            at < 0
                            || s.IndexOf (before, at + before.Length, StringComparison.Ordinal)
                               >= 0
                        then
                            None
                        else
                            Some (s.Remove(at, before.Length).Insert(at, after)))

                let patched = List.fold replace a hunks
                patched.IsSome && patched = b

        if
            a <> b
            || (expected.ContainsKey name && not allowed)
        then
            Console.WriteLine (
                (if allowed then "allowed" else "DIFFERS")
                + " "
                + name
            )

            if not allowed then
                failed <- true

    if failed then 1 else 0

let private save path (content: string) =
    let absolute = Path.GetFullPath path

    Directory.CreateDirectory (Path.GetDirectoryName absolute)
    |> ignore

    File.WriteAllText (absolute, content)

let private declarations (source: string) =
    let literal =
        @"/\*[\s\S]*?\*/|//[^\n]*|""(?:\\.|[^""\\\n])*""|'(?:\\.|[^'\\\n])*'|`(?:\\.|[^`\\])*`"

    let stripped =
        Regex.Replace (
            source,
            literal,
            MatchEvaluator (fun m ->
                (if m.Value[0] = '/' then "" else "\"\"")
                + Regex.Replace (m.Value, @"[^\n]", ""))
        )

    let pattern =
        @"\b(?:function\*?|class)\s+(?!extends\b)([A-Za-z_$][\w$]*)|\b(?:var|let|const)\s+([A-Za-z_$][\w$]*)\s*=\s*(?:class\b|function\b|async\b|\([^()]*\)\s*=>|[A-Za-z_$][\w$]*\s*=>)"

    let mutable line, scanned = 0, 0

    [
        for m in Regex.Matches (stripped, pattern, RegexOptions.ECMAScript) do
            for i in scanned .. m.Index - 1 do
                if stripped[i] = '\n' then
                    line <- line + 1

            scanned <- m.Index

            (if m.Groups[1].Success then
                 m.Groups[1].Value
             else
                 m.Groups[2].Value),
            line
    ]

let private isSugarModule (path: string) =
    [
        "src/Ranvier.View/Dsl.js"
        "src/Ranvier.View/Generated/HtmlDsl.js"
        "src/Ranvier.View/Generated/SvgDsl.js"
    ]
    |> List.exists (fun suffix -> path.EndsWith (suffix, StringComparison.Ordinal))

let private sugarNames root =
    let emitted name =
        File.ReadAllText (Path.Combine (playground root, "generated-tests/src/Ranvier.View", name))

    let tags = emitted "Generated/HtmlDsl.js"

    let matches (pattern: string) (text: string) =
        [
            for m in Regex.Matches (text, pattern, RegexOptions.Multiline) -> m.Groups[1].Value
        ]

    let source =
        File.ReadAllText (Path.Combine (root, "src/Ranvier.View/Generated/HtmlDsl.fs"))

    let expected =
        matches @"^\s*type ([a-z][a-z0-9']*)<'i> private \(ps:" source
        |> List.map (fun s -> s.Replace ("'", "$0027"))

    let actual =
        matches @"^export class Elements_([a-z][a-z0-9$]*)\$1 extends (?:Elements_HtmlElement\$2|Elements_HtmlVoidElement\$2) " tags

    if expected <> actual then
        failwith (
            "Tag classes differ: "
            + string expected.Length
            + " in HtmlDsl.fs, "
            + string actual.Length
            + " emitted in HtmlDsl.js"
        )

    let names =
        [ emitted "Dsl.js"; tags; emitted "Generated/SvgDsl.js" ]
        |> List.collect declarations
        |> List.map fst
        |> Set.ofList

    let rec contains name =
        names.Contains name
        || (let m = Regex.Match (name, @"^(.+)\$\d+$") in m.Success && contains m.Groups[1].Value)

    contains

let private sizeBundle cwd entry minify =
    let args =
        [
            "node_modules/vite/bin/vite.js"
            "build"
            "--config"
            "benchmarks/frameworks/sugar-size.config.mjs"
        ]

    capture
        cwd
        "node"
        args
        [
            "SUGAR_SIZE_ENTRY", entry
            "SUGAR_SIZE_MINIFY", (if minify then "true" else "false")
        ]
    |> Console.Error.Write

    Path.Combine (cwd, "generated-sugar-size", entry + (if minify then "" else "-unminified"), "bundle.js")

let private compressedSizes cwd path =
    let raw =
        capture cwd "node" [ "benchmarks/frameworks/compressed-sizes.mjs"; path ] []

    [ for size in (JsonNode.Parse raw).AsArray() -> size.GetValue<int>() ]

let private stringArray (values: string seq) =
    let array = JsonArray ()

    for v in values do
        array.Add (JsonValue.Create v)

    array

let private sugarSize root output =
    let cwd = playground root
    let isName = lazy (sugarNames root)

    let inspect entry =
        let bundle = File.ReadAllText (sizeBundle cwd entry false)
        let mutable current = None

        let regions =
            bundle.Split ('\n')
            |> Array.map (fun s ->
                let line = s.Trim ()

                if line.StartsWith ("//#region ") then
                    current <- Some (line.Substring 10)

                let region = current

                if line = "//#endregion" then
                    current <- None

                region)

        let marked, collisions = ResizeArray (), ResizeArray ()

        for name, line in declarations bundle do
            let region = regions[line]

            if Option.exists isSugarModule region then
                marked.Add name
            elif isName.Value name then
                collisions.Add (
                    (name
                     + " ("
                     + (defaultArg region "no module")
                     + ")")
                )

        List.ofSeq marked, List.ofSeq collisions

    let twins =
        [
            "sugared", "explicit"
            "members", "explicit"
            "class", "explicit"
            "combined", "explicit-combined"
        ]

    let result, baselines, delta, check =
        JsonObject (), JsonObject (), JsonObject (), JsonObject ()

    let row (values: int list) =
        let obj = JsonObject ()

        for key, v in List.zip [ "raw"; "gzip"; "brotli" ] values do
            obj[key] <- JsonValue.Create v

        obj

    let sizes =
        [
            for entry in
                [ "explicit"; "explicit-combined" ]
                @ List.map fst twins do
                let sz = compressedSizes cwd (sizeBundle cwd entry true)
                result[entry] <- row sz
                yield entry, sz
        ]
        |> Map.ofList

    let difference a b =
        List.map2 (-) sizes[a] sizes[b]

    for name, twin in twins do
        baselines[name] <- JsonValue.Create twin
        delta[name] <- row (difference name twin)

    let within =
        twins
        |> List.forall (fun (a, b) -> (difference a b)[1] <= 1024)

    result["twins"] <- baselines
    result["delta"] <- delta
    result["combinedOverOneRowExplicit"] <- row (difference "combined" "explicit")
    result["budgetGzip"] <- JsonValue.Create 1024
    result["withinBudget"] <- JsonValue.Create within
    let explicit, collisions = inspect "explicit"
    let combinedExplicit, _ = inspect "explicit-combined"

    result["explicitHoldsSugar"] <-
        JsonValue.Create (
            not explicit.IsEmpty
            || not combinedExplicit.IsEmpty
        )

    let sugar, _ = inspect "sugared"
    result["sugaredHoldsSugar"] <- JsonValue.Create (not sugar.IsEmpty)
    let combined, _ = inspect "combined"
    let uncovered = combined |> List.filter (isName.Value >> not)

    let violations =
        [
            if combined.IsEmpty then
                "the combined bundle holds no sugar-module declaration"
            for name in uncovered do
                name
                + " is declared in a sugar module but is no sugar name"
            for name, decls in [ "explicit", explicit; "explicit-combined", combinedExplicit ] do
                if not decls.IsEmpty then
                    ("the "
                     + name
                     + " bundle declares "
                     + (decls |> List.truncate 5 |> String.concat ", ")
                     + " in a sugar module")
        ]

    check["sugarDeclarations"] <- JsonValue.Create combined.Length
    check["uncovered"] <- stringArray uncovered
    check["nameCollisions"] <- stringArray collisions
    check["violations"] <- stringArray violations
    result["frameCheck"] <- check
    let json = result.ToJsonString (jsonOptions)
    save (defaultArg output (Path.Combine (root, "docs/research/framework-performance/investigation/view-sugar-v2/bundle.json"))) (json + "\n")
    Console.WriteLine (json)
    if within && violations.IsEmpty then 0 else 1

let private compareSugar root kind paths =
    let prop (row: JsonNode) (name: string) = row[name]

    let text row name =
        match prop row name with
        | null -> "undefined"
        | n -> n.ToString ()

    let num row name =
        (prop row name).GetValue<float>()

    let rows row name =
        (prop row name).AsArray() |> Seq.toList

    let nums row name =
        rows row name
        |> List.map (fun n -> n.GetValue<float>())

    let median (xs: float list) =
        let a = List.sort xs |> Array.ofList

        if a.Length = 0 then
            nan
        else
            (a[(a.Length - 1) / 2] + a[a.Length / 2]) / 2.

    let fixedNumber digits (v: float) =
        if not (Double.IsFinite v) || abs v >= 1e21 then
            v.ToString ("R", CultureInfo.InvariantCulture)
        else
            let bits = BitConverter.DoubleToUInt64Bits (abs v)
            let exponent = int (bits >>> 52)
            let fraction = bits &&& 0x000fffffffffffffUL
            let significand = if exponent = 0 then fraction else fraction ||| (1UL <<< 52)
            let shift = max 1 exponent - 1023 - 52
            let scaled = bigint significand * pown 10I digits

            let rounded =
                if shift >= 0 then
                    scaled <<< shift
                else
                    (scaled + (1I <<< (-shift - 1))) >>> -shift

            let raw = rounded.ToString(CultureInfo.InvariantCulture).PadLeft(digits + 1, '0')

            (if v < 0. then "-" else "")
            + (if digits = 0 then
                   raw
               else
                   raw.Insert (raw.Length - digits, "."))

    let join fn xs =
        xs |> List.map fn |> String.concat ", "

    let mode row =
        text row "mode"

    let distinct values =
        List.distinct values

    let mutable failed = false
    let names = lazy (sugarNames root)

    let sugarFrame (row: JsonNode) =
        if row.AsObject().ContainsKey "module" then
            isSugarModule (text row "module")
        else
            names.Value ((text row "name").Split(' ') |> Array.head)

    let twinModules =
        Map [ "ranvier-template", "FrameworkPerf.js"; "ranvier", "KeyedRowsPerf.js" ]

    let rowModules =
        Map
            [
                "ranvier-template-sugar", "FrameworkSugarPerf.js"
                "ranvier-template-members", "FrameworkMembersPerf.js"
                "ranvier-template-class", "FrameworkClassPerf.js"
                "ranvier-sugar", "KeyedRowsSugarPerf.js"
            ]

    for path in paths do
        let data = JsonNode.Parse (File.ReadAllText path)

        match kind with
        | "template"
        | "keyed" ->
            let template = kind = "template"

            let modes =
                if template then
                    [
                        "ranvier-template-sugar"
                        "ranvier-template-members"
                        "ranvier-template-class"
                    ]
                else
                    [ "ranvier-sugar" ]

            let summaries = rows data "summaries"
            let twin = if template then "ranvier-template" else "ranvier"
            let unit = if template then "byProcessUs" else "byProcessMs"

            let range row =
                let xs = nums row unit

                if xs.IsEmpty then
                    infinity, -infinity
                else
                    List.min xs, List.max xs

            for m in modes do
                for row in summaries |> List.filter (fun s -> mode s = m) do
                    let keys = if template then [ "width"; "phase" ] else [ "operation" ]

                    let peer =
                        summaries
                        |> List.find (fun s ->
                            mode s = twin
                            && keys
                               |> List.forall (fun k -> JsonNode.DeepEquals (s[k], row[k])))

                    let a, b = range peer
                    let c, d = range row
                    let ok = a <= d && c <= b

                    let name =
                        if template then
                            (m
                             + " "
                             + (text row "phase")
                             + "@"
                             + (text row "width"))
                        else
                            text row "operation"

                    Console.WriteLine (
                        (if ok then "overlap " else "DISJOINT")
                        + " "
                        + name
                        + " explicit=["
                        + (fixedNumber 3 a)
                        + ","
                        + (fixedNumber 3 b)
                        + "] sugar=["
                        + (fixedNumber 3 c)
                        + ","
                        + (fixedNumber 3 d)
                        + "]"
                    )

                    if not ok then
                        failed <- true
        | "heap" ->
            let results = rows data "results"

            for size in
                results
                |> List.map (fun row -> text row "rows")
                |> distinct do
                let values m =
                    results
                    |> List.filter (fun row -> mode row = m && text row "rows" = size)
                    |> List.map (fun row -> num row "jsBytesPerRow")

                let a, b = values "ranvier", values "ranvier-sugar"
                let med = median a
                let higher = b |> List.exists (fun n -> n - med > 0.005 * med)
                let lower = b |> List.exists (fun n -> med - n > 0.005 * med)

                if higher then
                    failed <- true

                let label =
                    if higher then "DIFFER  "
                    elif lower then "LOWER   "
                    else "same    "

                let js (v: float) =
                    v.ToString ("R", CultureInfo.InvariantCulture)

                Console.WriteLine (
                    label
                    + " heap "
                    + size
                    + " rows: explicit "
                    + (join js a)
                    + " B/row, sugar "
                    + (join js b)
                    + " B/row"
                )
        | "alloc" ->
            let samples = rows data "allocations"
            let sugared = Regex ("-(sugar|members|class)$")

            let measured =
                samples
                |> List.filter (fun row -> sugared.IsMatch (mode row))

            let frames sample =
                rows sample "self"

            let hasModules row =
                frames row
                |> List.forall (fun frame -> frame.AsObject().ContainsKey "module")

            let peerName row =
                sugared.Replace (mode row, "")

            let peers row =
                samples
                |> List.filter (fun s ->
                    mode s = peerName row
                    && JsonNode.DeepEquals (s["operation"], row["operation"])
                    && JsonNode.DeepEquals (s["width"], row["width"]))

            let location row =
                if isNull (prop row "operation") then
                    "width " + text row "width"
                else
                    text row "operation"

            let index row =
                if isNull (prop row "process") then
                    "NaN"
                else
                    string (num row "process" + 1.)

            if List.exists (hasModules >> not) measured then
                Console.WriteLine ("note     frames without a recorded module are classified by name")

            for row in measured do
                let named =
                    frames row
                    |> List.filter (fun f ->
                        sugarFrame f
                        && not (Regex.IsMatch (text f "name", "^mountTemplate(Sugar|Members|Class) ")))

                if not named.IsEmpty then
                    failed <- true

                let peer =
                    peers row
                    |> List.tryFind (fun p -> JsonNode.DeepEquals (p["process"], row["process"]))

                let sizes =
                    peer
                    |> Option.map (fun p ->
                        (", "
                         + (text row "totalBytes")
                         + " B against "
                         + (text p "totalBytes")
                         + " B explicit"))
                    |> Option.defaultValue ""

                let suffix =
                    if named.IsEmpty then
                        ""
                    else
                        ", " + join (fun f -> text f "name") named

                Console.WriteLine (
                    (if named.IsEmpty then "clean   " else "SUGAR   ")
                    + " "
                    + (mode row)
                    + " "
                    + (location row)
                    + (if isNull row["process"] then
                           ""
                       else
                           " process " + index row)
                    + ": "
                    + string (frames row).Length
                    + " functions"
                    + sizes
                    + suffix
                )

            let recorded = List.forall hasModules samples

            if recorded then
                let processes =
                    samples
                    |> List.distinctBy (fun s -> text s "process")

                let controls =
                    samples
                    |> List.filter (fun s -> mode s = "sugar-alloc-control")

                let positive =
                    controls
                    |> List.filter (fun s -> List.exists sugarFrame (frames s))
                    |> List.map (fun s -> text s "process")
                    |> Set.ofList

                let missing =
                    processes
                    |> List.filter (fun s -> not (positive.Contains (text s "process")))

                if not missing.IsEmpty then
                    failed <- true

                let totals =
                    controls
                    |> join (fun s ->
                        ("process "
                         + (index s)
                         + ": "
                         + string (
                             frames s
                             |> List.filter sugarFrame
                             |> List.sumBy (fun f -> num f "bytes")
                         )
                         + " B in sugar modules"))

                Console.WriteLine (
                    (if missing.IsEmpty then "control " else "CONTROL ")
                    + " "
                    + (if controls.IsEmpty then "no control sample" else totals)
                    + (if missing.IsEmpty then
                           ""
                       else
                           "; no sugar-module allocation in process "
                           + join index missing)
                )

            for (name, _), group in
                measured
                |> List.groupBy (fun row -> mode row, location row) do
                let row = group.Head
                let twins = peers row
                let twin = peerName row
                let at = location row
                let width = if isNull row["width"] then 0. else num row "width"

                let mounts =
                    if isNull row["mounts"] then
                        data["mounts"]
                    else
                        row["mounts"]

                let count =
                    if
                        width = 0.
                        || isNull mounts
                        || mounts.GetValue<float>() = 0.
                    then
                        1.
                    else
                        width * mounts.GetValue<float>()

                let unit = if count = 1. then "B" else "B/row"
                let fmt = fixedNumber (if count = 1. then 0 else 1)

                if twins.Length < 2 || not recorded then
                    if not (isNull row["operation"]) then
                        Console.WriteLine (
                            "UNTESTED bytes "
                            + name
                            + " "
                            + at
                            + ": keyed-rows.mjs profiles record one sample per mode and operation without modules; no twin tolerance"
                        )
                    else
                        failed <- true

                        Console.WriteLine (
                            "UNTESTED bytes "
                            + name
                            + " "
                            + at
                            + ": "
                            + string twins.Length
                            + " "
                            + twin
                            + " sample(s)"
                            + (if recorded then "" else ", frames without modules")
                            + "; sugar-alloc.mjs data needs 2 or more twin samples with modules"
                        )
                else
                    let bytes predicate s =
                        (frames s
                         |> List.filter (fun f -> predicate (text f "module"))
                         |> List.sumBy (fun f -> num f "bytes"))
                        / count

                    let twinMod, ownMod = twinModules[twin], rowModules[name]

                    let fixture files =
                        bytes (fun m ->
                            files
                            |> List.exists (fun f -> m.EndsWith ("/" + f, StringComparison.Ordinal)))

                    let explicit = twins |> List.map (fixture [ twinMod ])
                    let own = group |> List.map (fixture [ twinMod; ownMod ])

                    let spread xs =
                        List.max xs - List.min xs

                    let excess = median own - median explicit
                    let over = excess > spread explicit

                    if over then
                        failed <- true

                    Console.WriteLine (
                        (if over then "BYTES   " else "bytes ok")
                        + " "
                        + name
                        + " "
                        + at
                        + ": "
                        + twinMod
                        + " + "
                        + ownMod
                        + " allocate "
                        + (join fmt own)
                        + " "
                        + unit
                        + " (median "
                        + (fmt (median own))
                        + ") against "
                        + twinMod
                        + " "
                        + (join fmt explicit)
                        + " "
                        + unit
                        + " (median "
                        + (fmt (median explicit))
                        + "); excess "
                        + (fmt excess)
                        + " "
                        + unit
                        + ", tolerance "
                        + (fmt (spread explicit))
                        + " "
                        + unit
                    )

                    let total s =
                        num s "totalBytes" / count

                    let totals = List.map total twins

                    Console.WriteLine (
                        "info     "
                        + name
                        + " "
                        + at
                        + ": total heap median "
                        + (fmt (median (List.map total group)))
                        + " against "
                        + (fmt (median totals))
                        + " "
                        + unit
                        + " explicit; detects excess above "
                        + (fmt (spread totals))
                        + " "
                        + unit
                        + " only"
                    )

                    for m in
                        group @ twins
                        |> List.collect frames
                        |> List.map (fun f -> text f "module")
                        |> distinct do
                        let a = List.map (bytes ((=) m)) twins
                        let b = List.map (bytes ((=) m)) group |> median
                        let diff = b - median a

                        if
                            diff > spread a
                            && m <> "generated-tests/" + ownMod
                        then
                            Console.WriteLine (
                                "info     "
                                + name
                                + " "
                                + at
                                + ": "
                                + m
                                + " median "
                                + (fmt b)
                                + " against "
                                + (fmt (median a))
                                + " "
                                + unit
                                + " explicit, excess "
                                + (fmt diff)
                                + " above its explicit range "
                                + (fmt (spread a))
                                + " "
                                + unit
                            )
        | _ -> invalidArg "kind" kind

    if failed then 1 else 0

let private bundles root cost absence present output compare =
    let cwd = playground root
    let build = sizeBundle cwd
    let mutable failed = false

    if cost then
        capture
            cwd
            "dotnet"
            [
                "fickl"
                "tests/DomTests.fsproj"
                "--outDir"
                "generated-inspect"
                "--configuration"
                "Release"
                "--define"
                "RANVIER_VIEW_INSPECT"
            ]
            []
        |> Console.Error.Write

        let sizes entry =
            compressedSizes cwd (build entry true)

        let combined, inspect = sizes "combined", sizes "inspect"
        let result = JsonObject ()

        for label, values in
            [
                "combined", combined
                "inspect", inspect
                "delta", List.map2 (-) inspect combined
            ] do
            let row = JsonObject ()

            for name, value in List.zip [ "raw"; "gzip"; "brotli" ] values do
                row[name] <- JsonValue.Create value

            result[label] <- row

        Console.WriteLine ((result.ToJsonString jsonOptions))
    elif absence then
        for entry in
            (if present then
                 [ "inspect" ]
             else
                 [ "explicit"; "combined" ]) do
            let text = File.ReadAllText (build entry false)

            for pattern, marker, message in
                [
                    @"//#region [^\n]*src/Ranvier\.View\.Dom/(Inspect|Debug)\.js",
                    "an Inspect or Debug module",
                    "the bundle holds an Inspect or Debug module"
                    @"\b(ListProbe|ArmProbe|BoundaryProbe|HoleProbe|InstanceProbe|MountProbe)\b", "a probe case", "the bundle names a probe case"
                ] do
                if
                    Regex.IsMatch (text, pattern, RegexOptions.ECMAScript)
                    <> present
                then
                    Console.Error.WriteLine (
                        entry
                        + ": "
                        + (if present then
                               "positive control is missing " + marker
                           else
                               message)
                    )

                    failed <- true
    else
        let hashes = JsonObject ()

        for name in [ "explicit"; "explicit-combined"; "sugared"; "members"; "class"; "combined" ] do
            let hash =
                File.ReadAllBytes (build name true)
                |> Security.Cryptography.SHA256.HashData
                |> Convert.ToHexStringLower

            hashes[name] <- JsonValue.Create hash

        let json = hashes.ToJsonString (jsonOptions)

        output
        |> Option.iter (fun path -> save path (json + "\n"))

        compare
        |> Option.iter (fun path ->
            let expected = JsonNode.Parse (File.ReadAllText path)

            for pair in hashes do
                let old =
                    if expected.AsObject().ContainsKey pair.Key then
                        string expected[pair.Key]
                    else
                        "undefined"

                if old <> string pair.Value then
                    Console.Error.WriteLine (
                        pair.Key
                        + ": "
                        + old
                        + " at the base, "
                        + (string pair.Value)
                        + " on the branch"
                    )

                    failed <- true)

        Console.WriteLine (json)

    if failed then 1 else 0

let private hmrCommand root commandName name scenarioPath =
    command commandName {
        let! strategy = Opt.string "--strategy" |> Opt.def "fine"
        and! scenario = Opt.string "--scenario" |> Opt.def scenarioPath
        and! seconds = Opt.int "--timeout-sec" |> Opt.def 240
        and! extra = Opt.strings "--extra"
        fun (_: CommandContext) -> hmr root name strategy scenario seconds extra
    }

let private numberArray (xs: float array) =
    let arr = JsonArray ()

    for value in xs do
        arr.Add (JsonValue.Create value)

    arr

let private loopTime root loop runs output =
    if runs < 1 then
        failwith "--runs must be a positive integer"

    let cwd = playground root
    let twin = loop = "twin-test"

    let fixture =
        Path.GetFullPath (
            (if twin then
                 "../../tests/Ranvier.View.Twin.Tests/Fixtures.fs"
             else
                 "tests/DelegationChecks.fs"),
            cwd
        )

    let emitted = Path.Combine (cwd, "generated-tests/DelegationChecks.js")
    let original = File.ReadAllBytes fixture

    let edit i =
        use stream = File.Create fixture
        stream.Write original
        stream.Write (Text.Encoding.UTF8.GetBytes (("\nlet loopTimeEdit = " + string i + "\n")))

    let run exe args =
        capture cwd exe args []

    let timed f =
        let start = Stopwatch.GetTimestamp ()
        f ()
        (Stopwatch.GetElapsedTime start).TotalMilliseconds

    let ensure (pattern: string) message (text: string) =
        if not (Regex.IsMatch (text, pattern)) then
            failwith (message + ":\n" + text)

    let compile, node, watch, test =
        ResizeArray (), ResizeArray (), ResizeArray (), ResizeArray ()

    let fickl =
        [
            "tests/DomTests.fsproj"
            "--outDir"
            "generated-tests"
            "--configuration"
            "Release"
        ]

    use cancel = new Threading.CancellationTokenSource ()

    let handler =
        ConsoleCancelEventHandler (fun _ e ->
            e.Cancel <- true
            cancel.Cancel ())

    Console.CancelKeyPress.AddHandler handler

    try
        if twin then
            run "dotnet" [ "build-server"; "shutdown" ]
            |> ignore
        else
            run
                "dotnet"
                [
                    "build"
                    "../../experiments/Ranvier.View.Arms.FablePlugin/Ranvier.View.Arms.FablePlugin.fsproj"
                    "-c"
                    "Release"
                    "-v"
                    "q"
                ]
            |> ignore

        for i in 0 .. runs - 1 do
            cancel.Token.ThrowIfCancellationRequested ()
            edit i

            if twin then
                test.Add (
                    timed (fun () ->
                        run
                            "dotnet"
                            [
                                "test"
                                "../../tests/Ranvier.View.Twin.Tests"
                                "-c"
                                "Release"
                                "--filter"
                                "FullyQualifiedName~Session"
                            ]
                        |> ensure @"Passed!.*Total:\s*[1-9]\d*" "Session filter did not report passing tests")
                )
            else
                compile.Add (
                    timed (fun () ->
                        run
                            "dotnet"
                            ([ "fickl" ]
                             @ fickl
                             @ (if i = 0 then [ "--noCache" ] else []))
                        |> ignore)
                )

                node.Add (
                    timed (fun () ->
                        run
                            "node"
                            [
                                "--test"
                                "--test-name-pattern=^DelegationChecks: "
                                "tests/conformance.test.mjs"
                            ]
                        |> ensure @"(?:^|\n)(?:#|\u2139)\s*pass\s+[1-9]\d*" "Delegation filter did not report passing tests")
                )

        if not twin then
            let start = info cwd "dotnet" ([ "fickl"; "watch" ] @ fickl)
            start.RedirectStandardOutput <- true
            start.RedirectStandardError <- true
            use watcher = new Process (StartInfo = start)
            use ready = new Threading.ManualResetEventSlim ()
            let output, errors = Text.StringBuilder (), Text.StringBuilder ()

            let tail (buffer: Text.StringBuilder) =
                lock buffer (fun () -> buffer.ToString ())

            let drain (reader: StreamReader) (buffer: Text.StringBuilder) signal =
                task {
                    let chunk = Array.zeroCreate<char> 1024
                    let mutable reading = true

                    while reading do
                        let! count = reader.ReadAsync (chunk.AsMemory ())

                        if count = 0 then
                            reading <- false
                        else
                            lock buffer (fun () ->
                                buffer.Append (chunk, 0, count) |> ignore

                                if buffer.Length > 4000 then
                                    buffer.Remove (0, buffer.Length - 4000) |> ignore

                                if signal && buffer.ToString().Contains("Watching") then
                                    ready.Set ())
                }

            watcher.EnableRaisingEvents <- true
            watcher.Exited.Add (fun _ -> ready.Set ())
            watcher.Start () |> ignore

            let stdout, stderr =
                drain watcher.StandardOutput output true, drain watcher.StandardError errors false

            try
                if not (ready.Wait (120000, cancel.Token)) then
                    failwith (
                        "fickl watch did not become ready:\n"
                        + tail output
                        + "\n"
                        + tail errors
                    )

                if watcher.HasExited then
                    failwith (
                        "fickl watch exited "
                        + string watcher.ExitCode
                        + ":\n"
                        + tail errors
                    )

                for i in 0 .. runs - 1 do
                    if not (File.Exists emitted) then
                        failwith ("Missing " + emitted)

                    let since = File.GetLastWriteTimeUtc emitted
                    edit (1000 + i)

                    watch.Add (
                        timed (fun () ->
                            let timer = Stopwatch.StartNew ()

                            while File.GetLastWriteTimeUtc emitted <= since do
                                cancel.Token.ThrowIfCancellationRequested ()

                                if
                                    timer.ElapsedMilliseconds >= 120000L
                                    || watcher.HasExited
                                then
                                    failwith (
                                        "generated-tests/DelegationChecks.js was not rewritten within 120000 ms; fickl watch stderr:\n"
                                        + string errors
                                    )

                                Threading.Thread.Sleep 20)
                    )
            finally
                if not watcher.HasExited then
                    watcher.Kill (true)

                watcher.WaitForExit ()
                System.Threading.Tasks.Task.WaitAll (stdout, stderr)
    finally
        File.WriteAllBytes (fixture, original)
        Console.CancelKeyPress.RemoveHandler handler

    let steps = JsonObject ()

    let step (name: string) (xs: ResizeArray<float>) primed =
        let all = xs.ToArray ()
        let row, warm = JsonObject (), JsonObject ()
        row["cold"] <- numberArray all[..0]

        if primed then
            row["primed"] <- numberArray all[1..1]

        let rest = all[(if primed then 2 else 1) ..]
        let sorted = Array.sort rest
        warm["samples"] <- numberArray rest

        for k, i in [ "median", (rest.Length - 1) / 2; "min", 0; "max", rest.Length - 1 ] do
            warm[k] <- if rest.Length = 0 then null else JsonValue.Create sorted[i]

        row["warm"] <- warm
        steps[name] <- row

    if twin then
        step "test" test false
    else
        step "compile" compile true
        step "watch" watch false
        step "node" node false

    let result = JsonObject ()
    result["loop"] <- JsonValue.Create loop
    result["runs"] <- JsonValue.Create runs
    result["steps"] <- steps
    let json = result.ToJsonString (jsonOptions)

    output
    |> Option.iter (fun p -> save p (json + "\n"))

    Console.WriteLine (json)

type private BrowserBench =
    {
        Name: string
        Script: string
        Port: int
        Page: string
        Dist: string option
    }

let private vite = "node_modules/vite/bin/vite.js"
let private frameworkConfig = "benchmarks/frameworks/vite.config.mjs"

let private finishAuthoring root draft =
    let result = JsonNode.Parse (File.ReadAllText draft)
    let processes = JsonArray ()

    let dll =
        Path.Combine (root, "experiments/Ranvier.View.Checks/AuthoringPerf/bin/Release/net10.0/AuthoringPerf.dll")

    for replicate in 0..2 do
        let raw =
            capture (playground root) "dotnet" [ dll ] [ "DOTNET_TieredCompilation", "0" ]

        let payload =
            raw.Trim().Split('\n')
            |> Array.find (fun line -> line.StartsWith ("{"))
            |> JsonNode.Parse

        let item = JsonObject ()
        item["replicate"] <- JsonValue.Create replicate
        item["tieredCompilation"] <- JsonValue.Create false

        for pair in payload.AsObject () do
            item[pair.Key] <- if isNull pair.Value then null else pair.Value.DeepClone ()

        let rows = item["samples"].AsArray()

        for row in rows do
            if row["mode"].GetValue<string>() = "explicit" then
                let other =
                    rows
                    |> Seq.find (fun s ->
                        s["mode"].GetValue<string>() = "overloaded"
                        && JsonNode.DeepEquals (s["width"], row["width"])
                        && JsonNode.DeepEquals (s["round"], row["round"]))

                if not (JsonNode.DeepEquals (row["bytes"], other["bytes"])) then
                    failwith "Authoring changed .NET definition allocation"

                let collections =
                    Seq.append (row["collections"].AsArray()) (other["collections"].AsArray())

                if
                    not (item["noGcRegion"].GetValue<bool>())
                    || collections
                       |> Seq.exists (fun n -> n.GetValue<int>() <> 0)
                then
                    failwith ".NET timing has GC interference"

        processes.Add item

    result["dotnet"] <- processes
    save (Path.Combine (root, "docs/research/authoring-performance/browser-results.json")) (result.ToJsonString (jsonOptions) + "\n")

let private sha (bytes: byte[]) =
    Security.Cryptography.SHA256.HashData bytes
    |> Convert.ToHexStringLower

let private browserRun root bench build port dist runtimeArgs =
    let cwd = playground root
    let preview = bench.Script.StartsWith ("frameworks/")

    let config =
        if preview then [ "--config"; frameworkConfig ]
        elif bench.Name = "dom" then []
        else [ "--config"; "benchmarks/view-vite.config.mjs" ]

    let env =
        [
            if
                preview
                && bench.Name <> "frameworks"
                && bench.Name <> "keyed-heap"
            then
                "RanvierCounters", "false"
            match dist with
            | Some dir -> "RANVIER_PERF_OUTPUT", dir
            | None -> ()
            if
                bench.Name = "sugar-alloc"
                || bench.Name = "keyed-heap"
            then
                "RANVIER_PERF_PROFILE", "true"
        ]

    let compile file args overrides =
        capture cwd file args (env @ overrides)
        |> Console.Write

    let fickl project target noCache overrides =
        compile
            "dotnet"
            ([ "fickl"; project; "--outDir"; target; "--configuration"; "Release" ]
             @ (if noCache then [ "--noCache" ] else []))
            overrides

    let prepare () =
        if build && bench.Name <> "keyed-heap" then
            if bench.Name = "authoring" then
                compile
                    "dotnet"
                    [
                        "build"
                        "../../experiments/Ranvier.View.Checks/AuthoringPerf/AuthoringPerf.fsproj"
                        "-c"
                        "Release"
                        "-p:RanvierCounters=false"
                        "--nologo"
                    ]
                    [ "RanvierCounters", "false" ]

                fickl "tests/DomTests.fsproj" "generated-authoring-counters" true [ "RanvierCounters", "true" ]
                fickl "tests/DomTests.fsproj" "generated-tests" true [ "RanvierCounters", "false" ]
            elif preview then
                fickl "tests/DomTests.fsproj" "generated-tests" true [ "RanvierCounters", "false" ]
                fickl "benchmarks/ripple/RipplePerf.fsproj" "generated-ripple" true [ "RanvierCounters", "false" ]
            else
                compile
                    "dotnet"
                    [
                        "build"
                        "../../experiments/Ranvier.View.Arms.FablePlugin/Ranvier.View.Arms.FablePlugin.fsproj"
                        "-c"
                        "Release"
                        "-v"
                        "q"
                    ]
                    []

                let emitted =
                    Path.Combine (cwd, "generated-tests/experiments/Ranvier.View.Arms/Arms.js")

                let stale =
                    [ "Cells.fs"; "Site.fs"; "Errors.fs"; "Diagnostics.fs" ]
                    |> List.exists (fun name ->
                        let source = FileInfo (Path.Combine (root, "experiments/Ranvier.View.Arms", name))

                        if not source.Exists then
                            failwith ("Missing Arms input " + source.FullName)

                        source.LastWriteTimeUtc > File.GetLastWriteTimeUtc emitted)

                fickl "tests/DomTests.fsproj" "generated-tests" stale []

                if stale && File.Exists emitted then
                    File.SetLastWriteTimeUtc (emitted, DateTime.UtcNow)

        if
            preview
            && (build
                || bench.Name = "sugar-alloc"
                || List.contains "--bundle" runtimeArgs
                || (bench.Name = "keyed-heap"
                    && not (List.contains "--no-bundle" runtimeArgs)))
        then
            compile
                "node"
                ([ vite; "build" ] @ config)
                (if bench.Name = "keyed-heap" then
                     []
                 else
                     [ "RanvierCounters", "false" ])

    prepare ()

    let args =
        [ vite ]
        @ (if preview then [ "preview" ] else [])
        @ config
        @ [ "--host"; "127.0.0.1"; "--port"; string port; "--strictPort" ]

    let start = info cwd "node" args

    for key, value in env do
        start.Environment[key] <- value

    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true
    use server = new Process (StartInfo = start)
    let serverLog = Text.StringBuilder ()

    let log (e: DataReceivedEventArgs) =
        if not (isNull e.Data) then
            lock serverLog (fun () -> serverLog.AppendLine (e.Data) |> ignore)

    server.OutputDataReceived.Add log
    server.ErrorDataReceived.Add log
    server.Start () |> ignore
    server.BeginOutputReadLine ()
    server.BeginErrorReadLine ()

    try
        use client = new Net.Http.HttpClient ()

        let url =
            ("http://127.0.0.1:"
             + string port
             + "/"
             + bench.Page)

        let mutable ready = false

        for _ in 1..100 do
            if not ready then
                if server.HasExited then
                    failwith (
                        "Vite exited "
                        + string server.ExitCode
                        + " while starting "
                        + url
                        + "\n"
                        + lock serverLog (fun () -> serverLog.ToString ())
                    )

                try
                    use response = client.GetAsync(url).GetAwaiter().GetResult()
                    ready <- response.IsSuccessStatusCode
                with :? Net.Http.HttpRequestException ->
                    ()

                if not ready then
                    Threading.Thread.Sleep 100

        if not ready || server.HasExited then
            failwith (
                "Vite startup failed: "
                + url
                + "\n"
                + lock serverLog (fun () -> serverLog.ToString ())
            )

        let run =
            info
                cwd
                "node"
                (("benchmarks/" + bench.Script + ".mjs")
                 :: runtimeArgs)

        run.Environment["RANVIER_BENCH_SERVER"] <- "external"
        run.RedirectStandardOutput <- true
        run.RedirectStandardError <- true

        for key, value in env do
            run.Environment[key] <- value

        let draft =
            if bench.Name = "authoring" then
                Some (Path.GetTempFileName ())
            else
                None

        try
            draft
            |> Option.iter (fun path -> run.Environment["RANVIER_AUTHORING_DRAFT"] <- path)

            use child = Process.Start run

            try
                let stdout =
                    child.StandardOutput.BaseStream.CopyToAsync (Console.OpenStandardOutput ())

                let stderr =
                    child.StandardError.BaseStream.CopyToAsync (Console.OpenStandardError ())

                child.WaitForExit ()
                System.Threading.Tasks.Task.WaitAll (stdout, stderr)
            finally
                if not child.HasExited then
                    child.Kill (true)

            if child.ExitCode = 0 then
                draft |> Option.iter (finishAuthoring root)

            child.ExitCode
        finally
            draft |> Option.iter File.Delete
    finally
        if not server.HasExited then
            server.Kill (true)
            server.WaitForExit ()

let private browserCommand root bench flags strings numbers =
    command bench.Name {
        let! build = Opt.flag "--build"

        and! enabled =
            flags
            |> Input.traverse (fun name ->
                Opt.flag ("--" + name)
                |> Input.map (fun b -> name, b))

        and! values =
            strings
            |> Input.traverse (fun name ->
                Opt.stringOption ("--" + name)
                |> Input.map (fun v -> name, v))

        and! counts =
            numbers
            |> Input.traverse (fun (name, value) ->
                Opt.int ("--" + name)
                |> Opt.def value
                |> Input.map (fun n -> name, n))

        fun (_: CommandContext) ->
            let options =
                values
                |> List.choose (fun (name, v) -> Option.map (fun x -> name, x) v)
                |> Map.ofList

            if
                bench.Name = "frameworks"
                && (enabled
                    |> List.filter (fun (k, on) -> k <> "verify-only" && on)
                    |> List.length)
                    >
                    1
            then
                failwith "Choose one diagnostic adapter set per run"

            if bench.Name = "hydration" then
                let rotation = defaultArg (options.TryFind "rotation") "balanced"

                if rotation <> "balanced" && rotation <> "cyclic" then
                    failwith ("Unknown rotation " + rotation)

                match rotation, options.TryFind "rounds" with
                | "balanced", Some rounds ->
                    match Double.TryParse (rounds, NumberStyles.Float, CultureInfo.InvariantCulture) with
                    | true, n when n % 3. = 0. -> ()
                    | _ -> failwith "Balanced rounds must be a multiple of 3"
                | _ -> ()

            let port =
                counts
                |> Map.ofList
                |> Map.tryFind "port"
                |> Option.defaultValue bench.Port

            let args =
                [
                    if build && bench.Name = "keyed-rows" then
                        "--build"
                    for name, b in enabled do
                        if b then
                            "--" + name
                    for KeyValue (name, value) in options do
                        "--" + name + "=" + value
                    for name, n in counts do
                        "--" + name + "=" + string n
                ]

            if bench.Name = "keyed-rows" then
                // The committed Arms gate verifies this browser driver byte for byte.
                use child =
                    Process.Start (info (playground root) "node" ("benchmarks/frameworks/keyed-rows.mjs" :: args))

                child.WaitForExit ()
                child.ExitCode
            else
                let dist =
                    options
                    |> Map.tryFind "dist"
                    |> Option.orElse bench.Dist

                browserRun root bench build port dist args
    }

let private serverRender root build label output =
    let cwd = playground root
    let script = "benchmarks/frameworks/server-render.mjs"

    if build then
        capture
            cwd
            "dotnet"
            [
                "fickl"
                "tests/DomTests.fsproj"
                "--outDir"
                "generated-tests"
                "--configuration"
                "Release"
                "--noCache"
            ]
            [ "RanvierCounters", "false" ]
        |> Console.Write

    capture cwd "node" [ script; "--prepare" ] []
    |> Console.Write

    let samples = JsonArray ()
    let mutable verified = null

    for replicate in 0..2 do
        let result =
            JsonNode.Parse (capture cwd "node" [ "--expose-gc"; script; "--worker=" + string replicate ] [])

        if
            replicate > 0
            && not (JsonNode.DeepEquals (verified, result["verified"]))
        then
            failwith (
                "Process "
                + string (replicate + 1)
                + " rendered different output"
            )

        verified <- result["verified"].DeepClone()

        for row in result["samples"].AsArray() do
            samples.Add (row.DeepClone ())

        Console.WriteLine ("Measured process " + string (replicate + 1))

    let payload = JsonObject ()
    payload["verified"] <- verified
    payload["samples"] <- samples

    let args =
        [ script; "--report"; "--label=" + label ]
        @ (output
           |> Option.toList
           |> List.map (fun path -> "--out=" + path))

    let start = info cwd "node" args
    start.RedirectStandardInput <- true
    use child = Process.Start start
    child.StandardInput.Write (payload.ToJsonString ())
    child.StandardInput.Close ()
    child.WaitForExit ()
    child.ExitCode

let group root =
    command "benchmarks" {
        let bench name script port page dist =
            {
                Name = name
                Script = script
                Port = port
                Page = page
                Dist = dist
            }

        let framework name script port dir =
            bench name ("frameworks/" + script) port "benchmarks/frameworks/index.html" dir

        browserCommand root (bench "dom" "dom-scheduling" 5179 "tests/scheduled.html" None) [] [] []
        browserCommand root (bench "view" "view-representation" 5181 "tests/representation.html" None) [] [] []
        browserCommand root (bench "binding" "binding-minimal" 5183 "tests/binding-bench.html" None) [] [] []
        browserCommand root (bench "branch" "branch-snapshots" 5184 "tests/branch-bench.html" None) [] [] []
        browserCommand root (bench "authoring" "authoring-perf" 5185 "tests/authoring-perf.html" None) [] [] []

        browserCommand
            root
            (framework "frameworks" "run" 5186 None)
            [
                "verify-only"
                "native-diagnostic"
                "direct-diagnostic"
                "cleanup-comparison"
                "binding-comparison"
                "prepared-comparison"
                "template-comparison"
            ]
            []
            []

        browserCommand
            root
            (framework "boundary-reveal" "boundary-reveal" 5188 (Some "generated-boundary-dist"))
            []
            [ "dist"; "label"; "out" ]
            [ "port", 5188 ]

        browserCommand
            root
            (framework "hydration" "hydration-bench" 5189 (Some "generated-hydration-dist"))
            [ "verify-only" ]
            [ "dist"; "label"; "out"; "rotation"; "rounds" ]
            [ "port", 5189 ]

        browserCommand
            root
            (framework "sugar-alloc" "sugar-alloc" 5188 (Some "generated-keyed-profile"))
            []
            [ "label"; "out" ]
            [ "port", 5188; "processes", 3; "mounts", 10; "width", 128; "warmups", 3 ]

        browserCommand
            root
            (framework "keyed-rows" "keyed-rows" 5187 None)
            [ "bundle"; "profile"; "shuffle"; "pin"; "no-alloc" ]
            [
                "dist"
                "out"
                "save-cpu"
                "label"
                "processes"
                "ops"
                "modes"
                "pairs"
                "protocol"
                "note"
            ]
            [ "port", 5187; "rounds", 15; "repeats", 40 ]

        browserCommand
            root
            (framework "keyed-heap" "keyed-heap" 5188 (Some "generated-keyed-heap"))
            [ "no-bundle" ]
            [ "out"; "label"; "counts"; "modes"; "fixture"; "after" ]
            [ "processes", 2 ]

        command "server-render" {
            let! build = Opt.flag "--build"

            and! label =
                Opt.string "--label"
                |> Opt.def "node-first-content"

            and! output = Opt.stringOption "--out"
            fun (_: CommandContext) -> serverRender root build label output
        }

        command "loop-time" {
            let! loop =
                Opt.choices "--loop" [ "jsdom", "jsdom"; "twin-test", "twin-test" ]
                |> Opt.def "jsdom"

            and! runs = Opt.int "--runs" |> Opt.def 10
            and! output = Opt.stringOption "--out"
            fun (_: CommandContext) -> loopTime root loop runs output
        }

        command "twin-cases" {
            let! view = Opt.flag "--view-dom"
            and! paired = Opt.flag "--paired"
            and! output = Opt.stringOption "--out"

            let args =
                [
                    "run"
                    "--project"
                    Path.Combine (playground root, "benchmarks/frameworks/TwinCases.fsproj")
                    "-c"
                    "Release"
                    "--"
                    if view then
                        "--view-dom"
                    if paired then
                        "--paired"
                    match output with
                    | Some path ->
                        "--out"
                        path
                    | None -> ()
                ]

            fun (_: CommandContext) ->
                let start = info (Directory.GetCurrentDirectory ()) "dotnet" args
                start.RedirectStandardInput <- true
                start.RedirectStandardOutput <- true
                start.RedirectStandardError <- true
                use runner = Process.Start start

                let errors =
                    runner.StandardError.BaseStream.CopyToAsync (Console.OpenStandardError ())

                try
                    let mutable line = runner.StandardOutput.ReadLine ()

                    while not (isNull line) do
                        Console.WriteLine (line)

                        if
                            view
                            && paired
                            && line.StartsWith ("ready ", StringComparison.Ordinal)
                        then
                            Console.Out.Flush ()

                            match Console.ReadLine () with
                            | null -> runner.StandardInput.Close ()
                            | reply ->
                                runner.StandardInput.WriteLine (reply)
                                runner.StandardInput.Flush ()

                        line <- runner.StandardOutput.ReadLine ()

                    runner.WaitForExit ()
                    errors.GetAwaiter().GetResult()
                    runner.ExitCode
                finally
                    if not runner.HasExited then
                        runner.Kill (true)
        }

        command "jsdom-cases" {
            let! output = Opt.stringOption "--out"

            fun (_: CommandContext) ->
                let raw =
                    capture (playground root) "node" [ "benchmarks/frameworks/twin-cases.mjs" ] []

                let payload = JsonNode.Parse raw

                if
                    payload["host"].GetValue<string>() <> "jsdom"
                    || payload["samples"].AsArray().Count <> 10
                then
                    failwith "Incomplete jsdom timing samples"

                output |> Option.iter (fun path -> save path raw)
                Console.Write raw
        }

        hmrCommand root "hmr-counter" "Ranvier.HmrCounter" "bench/scenarios.json"
        hmrCommand root "hmr-wgpu" "Ranvier.HmrWgpu" "bench/wgpu.json"
        command "hmr-summary" { fun (_: CommandContext) -> summarize root }
        command "snapshot-dotnet" { fun (_: CommandContext) -> snapshot root }

        command "generated-diff" {
            let! left = Arg.string "BASE"
            and! right = Arg.string "BRANCH"

            and! pattern =
                Opt.string "--allow"
                |> Opt.def @"^src/Ranvier\.View/Native\.js$"

            and! patches = Opt.strings "--expected-hunk"
            fun (_: CommandContext) -> generatedDiff root left right pattern patches
        }

        command "sugar-compare" {
            let! kind = Arg.string "KIND"
            and! paths = Arg.strings "FILES"
            fun (_: CommandContext) -> compareSugar root kind paths
        }

        command "sugar-size" {
            let! output = Opt.stringOption "--out"
            fun (_: CommandContext) -> sugarSize root output
        }

        command "bundle-hashes" {
            let! cost = Opt.flag "--inspect-cost"
            and! absence = Opt.flag "--absence"
            and! present = Opt.flag "--expect-present"
            and! output = Opt.stringOption "--out"
            and! compare = Opt.stringOption "--compare"
            fun (_: CommandContext) -> bundles root cost absence present output compare
        }
    }
