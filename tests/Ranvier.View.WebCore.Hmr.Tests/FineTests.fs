module Ranvier.View.WebCore.Hmr.Tests.FineTests

open System
open Expecto
open Ranvier
open Ranvier.View
open Ranvier.View.Dsl
open Ranvier.View.WebCore.Hmr

type Props = { Start: int }

/// Stands in for `Props` after a reload evaluates its declaration again: same field, another CLR type.
type RedefinedProps = { Start: int }

type Counter = { Count: Signal<int>; Started: int }

let private counterOf (start: int) =
    {
        Count = Api.createSignal 0
        Started = start
    }

let private face = text (fun (c: Counter) -> $"{c.Started}:{c.Count.Value}")

let private counter: Component<Props> =
    Component.template (fun _ (p: Props) -> counterOf p.Start) face

let private redefined: Component<RedefinedProps> =
    Component.template (fun _ (p: RedefinedProps) -> counterOf p.Start) face

// `__hmr<n>` is the suffix of a declaration-scoped reload's shadow module, and fingerprints drop it: the two
// `counter`s share a setup fingerprint, as one source evaluated twice does, while their `Props` are distinct types.
module Shadow__hmr1 =
    type Props = { Start: int }

    let counter: Component<Props> =
        Component.template (fun _ (p: Props) -> counterOf p.Start) face

module Shadow__hmr2 =
    type Props = { Start: int }

    let counter: Component<Props> =
        Component.template (fun _ (p: Props) -> counterOf p.Start) face

let private key = "Tests.counter"

let private inGraph (body: unit -> unit) () =
    use graph = new Graph ()
    use _ = graph.Activate ()
    body ()

let private instrumentOf (definition: Component<'props>) =
    let registry = Remount.Registry ()
    registry.Register (key, definition)
    let engine = Fine.Engine registry
    engine, engine.Instrument (definition, key)

let private instrument () =
    instrumentOf counter

/// Runs the instrumented setup in a root, as a backend does when it mounts the definition.
let private mount (definition: TemplateComponent) (props: obj) =
    let context =
        {
            OnCleanup = ignore
            CreateId = fun () -> "test"
        }

    Api.createRoot (fun _ -> definition.Setup.Invoke (context, props))

/// Runs the instrumented setup as `mount` does; the second result unmounts the instance.
let private mountOwned (definition: TemplateComponent) (props: obj) =
    let cleanups = ResizeArray<unit -> unit>()

    let context =
        {
            OnCleanup = cleanups.Add
            CreateId = fun () -> "test"
        }

    let inst = Api.createRoot (fun _ -> definition.Setup.Invoke (context, props))

    inst,
    fun () ->
        for cleanup in cleanups do
            cleanup ()

/// The text the template shows for `inst`, read through the engine's bridge.
let private shown (definition: TemplateComponent) (inst: obj) =
    match definition.Root with
    | TextSlotNode s -> unbox<string>(s.Read.Invoke inst)
    | other -> failtest $"unexpected root %A{other}"

/// The text the template shows for `inst`, as a binding of a mounted template holds it: an effect runs the reader, and
/// runs it again when what it read changes.
let private bound (definition: TemplateComponent) (inst: obj) : string ref =
    let seen = ref ""

    match definition.Root with
    | TextSlotNode s ->
        Api.createRoot (fun _ -> Api.createEffect (fun () -> seen.Value <- unbox<string>(s.Read.Invoke inst)))
        |> ignore
    | other -> failtest $"unexpected root %A{other}"

    Api.flush ()
    seen

[<Tests>]
let tests =
    testList
        "Fine"
        [
            testCase "Rebridge re-runs setup with the new props, and the instance keeps its signals"
            <| inGraph (fun () ->
                let engine, d = instrument ()
                let first = mount d (box { Props.Start = 1 })
                (unbox<Counter> first).Count.Value <- 4

                let result = engine.Rebridge (key, box { Props.Start = 10 })

                Expect.equal result (Fine.Patched (0, 0, 0, 0, 1)) "one instance bridged"
                Expect.equal (shown d first) "10:4" "setup read Start = 10, and Count is still 4")

            testCase "Rebridge of a key with no live instance bridges nothing"
            <| inGraph (fun () ->
                let engine, _ = instrument ()
                Expect.equal (engine.Rebridge ("Tests.unknown", box { Props.Start = 1 })) (Fine.Patched (0, 0, 0, 0, 0)) "unknown key"
                Expect.equal (engine.Rebridge (key, box { Props.Start = 1 })) (Fine.Patched (0, 0, 0, 0, 0)) "nothing mounted")

            testCase "Patch with a redefined props type gives the bridge the new props, and Count is kept"
            <| inGraph (fun () ->
                let engine, d = instrument ()
                let first = mount d (box { Props.Start = 1 })
                (unbox<Counter> first).Count.Value <- 4

                let result =
                    try
                        Ok (engine.Patch (key, redefined, true, ValueSome (box { RedefinedProps.Start = 20 })))
                    with :? InvalidCastException as e ->
                        Error e.Message

                match result with
                | Ok (Fine.Patched (_, _, _, _, bridged)) -> Expect.equal bridged 1 "one instance bridged"
                | other -> failtest $"expected Patched, got %A{other}"

                Expect.equal (shown d first) "20:4" "setup read the redefined props, and Count is still 4")

            testCase "Patch with a new props object and the same code bridges the instance"
            <| inGraph (fun () ->
                let engine, d = instrument ()
                let first = mount d (box { Props.Start = 1 })
                (unbox<Counter> first).Count.Value <- 4

                let result =
                    engine.Patch (key, counter, false, ValueSome (box { Props.Start = 30 }))

                Expect.equal result (Fine.Patched (0, 0, 0, 0, 1)) "one instance bridged"
                Expect.equal (shown d first) "30:4" "setup read Start = 30, and Count is still 4")

            testCase "Patch with the instance's own props object and the same code is unchanged"
            <| inGraph (fun () ->
                let engine, d = instrument ()
                let props = box { Props.Start = 1 }
                let first = mount d props

                Expect.equal (engine.Patch (key, counter, false, ValueSome props)) Fine.Unchanged "same reference"
                Expect.equal (shown d first) "1:0" "the first setup run is still current")

            testCase "a reader edit under the three-argument Patch re-runs that reader and leaves the other slot alone"
            <| inGraph (fun () ->
                let otherRuns = ref 0

                let make (first: Counter -> string) : Component<Props> =
                    Component.template
                        (fun _ (p: Props) -> counterOf p.Start)
                        (fragment
                            [|
                                text first
                                text (fun (c: Counter) ->
                                    otherRuns.Value <- otherRuns.Value + 1
                                    string c.Count.Value)
                            |])

                let before = make (fun _ -> "a")
                let after = make (fun _ -> "b")
                let engine, d = instrumentOf before
                let inst = mount d (box { Props.Start = 1 })

                let edited, other =
                    match d.Root with
                    | FragmentNode [| TextSlotNode a; TextSlotNode b |] -> a, b
                    | root -> failtest $"unexpected root %A{root}"

                // One effect per slot, as an isolated slot gets in a mounted template.
                let editedText = ref ""

                Api.createRoot (fun _ ->
                    Api.createEffect (fun () -> editedText.Value <- unbox<string>(edited.Read.Invoke inst))
                    Api.createEffect (fun () -> other.Read.Invoke inst |> ignore))

                let runsBefore = otherRuns.Value
                let result = engine.Patch (key, after, false)
                Api.flush ()

                Expect.equal result (Fine.Patched (0, 1, 0, 1, 0)) "one reader rebound, nothing bridged"
                Expect.equal editedText.Value "b" "the edited reader re-ran"
                Expect.equal otherRuns.Value runsBefore "the other slot's reader did not re-run")

            testCase "after new props of a same-named redefined type, Rebridge and a new mount run the new setup"
            <| inGraph (fun () ->
                Expect.equal
                    (Fingerprint.ofObject Shadow__hmr2.counter.Setup)
                    (Fingerprint.ofObject Shadow__hmr1.counter.Setup)
                    "the setups share a fingerprint"

                let engine, d = instrumentOf Shadow__hmr1.counter
                let first = mount d (box { Shadow__hmr1.Props.Start = 1 })
                (unbox<Counter> first).Count.Value <- 4

                let patched =
                    engine.Patch (key, Shadow__hmr2.counter, false, ValueSome (box { Shadow__hmr2.Props.Start = 20 }))

                Expect.equal patched (Fine.Patched (0, 0, 0, 0, 1)) "the new props bridge the instance"
                Expect.equal (shown d first) "20:4" "the instance runs the new setup"

                let rebridged = engine.Rebridge (key, box { Shadow__hmr2.Props.Start = 30 })
                Expect.equal rebridged (Fine.Patched (0, 0, 0, 0, 1)) "Rebridge runs the setup the instance runs"
                Expect.equal (shown d first) "30:4" "Rebridge took the new props"

                let second = mount d (box { Shadow__hmr2.Props.Start = 40 })
                Expect.equal (shown d second) "40:0" "a new instance runs the new setup")

            testCase "a Patch whose bridge failed bridges every instance when retried with the same props"
            <| inGraph (fun () ->
                let failures = ref 0

                let flaky: Component<Props> =
                    Component.template
                        (fun _ (p: Props) ->
                            if failures.Value > 0 then
                                failures.Value <- failures.Value - 1
                                failwith "setup failed"

                            counterOf p.Start)
                        face

                let engine, d = instrumentOf flaky
                let a = mount d (box { Props.Start = 1 })
                let b = mount d (box { Props.Start = 2 })
                let props = box { Props.Start = 5 }

                failures.Value <- 1

                Expect.throws
                    (fun () ->
                        engine.Patch (key, flaky, false, ValueSome props)
                        |> ignore)
                    "the first bridge fails"

                Expect.equal (engine.Patch (key, flaky, false, ValueSome props)) (Fine.Patched (0, 0, 0, 0, 2)) "the retry bridges both"
                Expect.equal (shown d a) "5:0" "the instance whose bridge failed took the props"
                Expect.equal (shown d b) "5:0" "the instance after it took the props")

            testCase "Props is the props the first live instance last ran its setup with"
            <| inGraph (fun () ->
                let engine, d = instrument ()
                Expect.equal (engine.Props key) ValueNone "nothing mounted"

                let mounted = box { Props.Start = 1 }
                mount d mounted |> ignore
                Expect.isTrue (obj.ReferenceEquals ((engine.Props key).Value, mounted)) "the props of the mount"

                let patched = box { Props.Start = 2 }

                engine.Patch (key, counter, false, ValueSome patched)
                |> ignore

                Expect.isTrue (obj.ReferenceEquals ((engine.Props key).Value, patched)) "the props of the patch")

            testCase "after Reset and Forget every later instance starts from its setup, and Restore brings the saved state back"
            <| inGraph (fun () ->
                let engine, d = instrument ()
                let first, unmountFirst = mountOwned d (box { Props.Start = 1 })
                (unbox<Counter> first).Count.Value <- 4

                let saved = engine.Save ()
                engine.Reset ()
                engine.Forget ()
                unmountFirst ()

                let fresh = engine.Instrument (counter, key)
                let second, unmountSecond = mountOwned fresh (box { Props.Start = 2 })
                Expect.equal (shown fresh second) "2:0" "the fresh mount's instance"
                unmountSecond ()

                let later, unmountLater = mountOwned fresh (box { Props.Start = 3 })
                Expect.equal (shown fresh later) "3:0" "an instance mounted after the fresh mount"
                unmountLater ()

                engine.Restore saved
                let restored = engine.Instrument (counter, key)
                Expect.isTrue (obj.ReferenceEquals (restored, d)) "the saved instrumented definition"
                let back, _ = mountOwned restored (box { Props.Start = 5 })
                Expect.equal (shown restored back) "5:4" "the saved instance's Count")
        ]

[<Tests>]
let bridgeTests =
    testList
        "FineBridge"
        [
            testCase "a Rebridge whose setup throws leaves the instance on a live run of its setup with the props it had"
            <| inGraph (fun () ->
                let effects = ref 0
                let failing = ref false
                // The instance of the setup run that last returned.
                let latest = ref Unchecked.defaultof<Counter>

                let watched: Component<Props> =
                    Component.template
                        (fun _ (p: Props) ->
                            if failing.Value && p.Start < 0 then
                                failwith "setup refused the props"

                            let c = counterOf p.Start

                            Api.createEffect (fun () ->
                                c.Count.Value |> ignore
                                effects.Value <- effects.Value + 1)

                            latest.Value <- c
                            c)
                        face

                let engine, d = instrumentOf watched
                let first = mount d (box { Props.Start = 1 })
                Api.flush ()
                failing.Value <- true

                Expect.throws
                    (fun () ->
                        engine.Rebridge (key, box { Props.Start = -1 })
                        |> ignore)
                    "the setup refuses the props"

                let before = effects.Value
                latest.Value.Count.Value <- 9
                Api.flush ()
                Expect.equal (shown d first) "1:9" "the instance keeps the props it had, and its signal"
                Expect.isGreaterThan effects.Value before "an effect of its setup still follows the signal")

            testCase "a Patch whose setup throws leaves a binding of the instance following the state of its live run"
            <| inGraph (fun () ->
                let failing = ref false
                // The instance of the setup run that last returned.
                let latest = ref Unchecked.defaultof<Counter>

                let watched: Component<Props> =
                    Component.template
                        (fun _ (p: Props) ->
                            if failing.Value && p.Start < 0 then
                                failwith "setup refused the props"

                            let c = counterOf p.Start
                            latest.Value <- c
                            c)
                        face

                let engine, d = instrumentOf watched
                let first = mount d (box { Props.Start = 1 })
                let read = bound d first
                latest.Value.Count.Value <- 3
                Api.flush ()
                Expect.equal read.Value "1:3" "the binding before the patch"
                failing.Value <- true

                Expect.throws
                    (fun () ->
                        engine.Patch (key, watched, false, ValueSome (box { Props.Start = -1 }))
                        |> ignore)
                    "the setup refuses the props"

                latest.Value.Count.Value <- 9
                Api.flush ()
                Expect.equal read.Value "1:9" "the binding reads the instance's live run, with the props it had")

            testCase "a Patch whose setup throws for a later instance runs the instances bridged before it on their setup and props"
            <| inGraph (fun () ->
                let runs = ref 0
                let throwAt = ref 0
                // The instance of the setup run that last returned, by the props' Start.
                let latest = Collections.Generic.Dictionary<int, Counter>()

                let flaky: Component<Props> =
                    Component.template
                        (fun _ (p: Props) ->
                            runs.Value <- runs.Value + 1

                            if runs.Value = throwAt.Value then
                                failwith "setup failed"

                            let c = counterOf p.Start
                            latest[p.Start] <- c
                            c)
                        face

                let engine, d = instrumentOf flaky
                let a = mount d (box { Props.Start = 1 })
                let b = mount d (box { Props.Start = 2 })
                let readA = bound d a
                let readB = bound d b
                // The bridge of `a` is the next run, and the bridge of `b` the one after it, which throws.
                throwAt.Value <- runs.Value + 2

                Expect.throws
                    (fun () ->
                        engine.Patch (key, flaky, false, ValueSome (box { Props.Start = 5 }))
                        |> ignore)
                    "the second bridge fails"

                Api.flush ()
                Expect.equal (shown d a) "1:0" "the instance bridged first runs its setup again with the props it had"
                Expect.equal (shown d b) "2:0" "the instance whose setup threw keeps the props it had"
                latest[1].Count.Value <- 3
                latest[2].Count.Value <- 4
                Api.flush ()
                Expect.equal readA.Value "1:3" "the binding of the instance bridged first follows its live run"
                Expect.equal readB.Value "2:4" "the binding of the instance whose setup threw follows its live run")
        ]

/// The text of a declaration key as interpolation formats it, its kind through `%+A`.
let private formattedKey (k: FSharp.Compiler.Declarations.DeclarationKey) =
    let path = String.Join (".", k.ModulePath)
    let ordinal = if k.Ordinal > 0 then $"#{k.Ordinal}" else ""
    $"{path}.{k.Name}:{k.Kind}{ordinal}"

/// The declaration keys of the sources of `project`, a folder beside the tests, as shipped and after each edit that
/// the scenarios `scenarios` make to them.
let private scenarioKeys (project: string) (fsproj: string) (scenarios: string -> bool) =
    let dir = IO.Path.Combine (AppContext.BaseDirectory, project)
    let loaded = Delivery.loadProjectFile (IO.Path.Combine (dir, fsproj))

    let context =
        Stamps.context loaded.Fsproj (Array.ofList (Delivery.compilerArgs loaded @ loaded.Sources))

    let texts = Collections.Generic.Dictionary<string, string>()

    for f in loaded.Sources do
        texts[f] <- IO.File.ReadAllText f

    let keysOf (f: string) (text: string) =
        FSharp.Compiler.Declarations.DeclarationChecker.Parse (context, f, text)
        |> FSharp.Compiler.Declarations.DeclarationChecker.Split
        |> Array.map _.Key

    let keys = ResizeArray<FSharp.Compiler.Declarations.DeclarationKey>()

    for KeyValue (f, text) in texts do
        keys.AddRange (keysOf f text)

    for script in IO.Directory.GetFiles (IO.Path.Combine (AppContext.BaseDirectory, "scenarios"), "*.json") do
        if scenarios (IO.Path.GetFileNameWithoutExtension script) then
            let edited = Collections.Generic.Dictionary<string, string>(texts)
            use steps = Text.Json.JsonDocument.Parse (IO.File.ReadAllText script)

            let edit (name: string) (find: string) (replace: string) =
                let f = IO.Path.GetFullPath (IO.Path.Combine (dir, name))

                match edited.TryGetValue f with
                | true, text ->
                    let fit (s: string) =
                        if text.Contains "\r\n" then
                            s.Replace("\r\n", "\n").Replace("\n", "\r\n")
                        else
                            s

                    edited[f] <- text.Replace (fit find, fit replace)
                    keys.AddRange (keysOf f edited[f])
                | _ -> ()

            for step in steps.RootElement.EnumerateArray () do
                let part (e: Text.Json.JsonElement) (n: string) =
                    match e.TryGetProperty n with
                    | true, v when v.ValueKind = Text.Json.JsonValueKind.String -> v.GetString ()
                    | _ -> null

                if part step "op" = "edit" then
                    edit (part step "file") (part step "find") (part step "replace")

                    if not (isNull (part step "find2")) then
                        edit (part step "file") (part step "find2") (part step "replace2")

                    match step.TryGetProperty "more" with
                    | true, items when items.ValueKind = Text.Json.JsonValueKind.Array ->
                        for item in items.EnumerateArray () do
                            edit (part item "file") (part item "find") (part item "replace")
                    | _ -> ()

    List.ofSeq keys |> List.distinct

[<Tests>]
let stampTests =
    testList
        "Stamps"
        [
            testCase "the text of a key is the text interpolation gives, for every kind of declaration"
            <| fun () ->
                let kinds =
                    Reflection.FSharpType.GetUnionCases typeof<FSharp.Compiler.Declarations.DeclarationKind>
                    |> Array.map (fun case -> Reflection.FSharpValue.MakeUnion (case, [||]) :?> FSharp.Compiler.Declarations.DeclarationKind)

                Expect.isGreaterThan kinds.Length 0 "the kinds"

                for kind in kinds do
                    Expect.equal (Stamps.kindText kind) (sprintf "%+A" kind) "the kind, as %+A formats it"

                    for path in [ []; [ "App" ]; [ "App"; "Inner" ] ] do
                        for name in [ "counter"; ""; null ] do
                            for ordinal in [ 0; 1; 12 ] do
                                let key: FSharp.Compiler.Declarations.DeclarationKey =
                                    {
                                        ModulePath = path
                                        Name = name
                                        Kind = kind
                                        Ordinal = ordinal
                                    }

                                Expect.equal (Stamps.keyText key) (formattedKey key) $"the key {formattedKey key}"

            testCase "the text of each key of the fixtures' sources, as shipped and as the scenarios edit them, is unchanged"
            <| fun () ->
                let keys =
                    scenarioKeys "fixture" "HmrFixture.fsproj" (fun name -> not (name.StartsWith "preview-"))
                    @ scenarioKeys (IO.Path.Combine ("preview", "lib")) "PreviewLib.fsproj" (fun name -> name.StartsWith "preview-")
                    @ scenarioKeys (IO.Path.Combine ("preview", "app")) "PreviewApp.fsproj" (fun _ -> false)

                Expect.isGreaterThan keys.Length 50 "the keys of three projects and their edits"

                Expect.isGreaterThan
                    (keys
                     |> List.map _.Kind
                     |> List.distinct
                     |> List.length)
                    2
                    "several kinds of declaration"

                for key in keys do
                    Expect.equal (Stamps.keyText key) (formattedKey key) $"the key {formattedKey key}"
        ]

/// The walk the checker gate ran before it kept an index: every declaration scanned again until none is added.
let private scanned
    (entries: (struct (string * string) * (string * string option) list) list)
    (changed: Collections.Generic.HashSet<struct (string * string)>)
    (stops: string -> bool)
    (wholeFiles: Collections.Generic.HashSet<string>)
    =
    let found = Collections.Generic.HashSet<struct (string * string)>()

    let frontier =
        Collections.Generic.HashSet<struct (string * string)>(
            changed
            |> Seq.filter (fun (struct (_, k)) -> not (stops k))
        )

    let mutable grew = true

    while grew do
        grew <- false

        for (me, uses) in entries do
            if
                not (changed.Contains me)
                && not (found.Contains me)
            then
                let used =
                    uses
                    |> List.exists (fun (file, key) ->
                        match key with
                        | Some k -> frontier.Contains (struct (IO.Path.GetFileName file, k))
                        | None -> wholeFiles.Contains (IO.Path.GetFileName file))

                if used then
                    found.Add me |> ignore
                    let struct (_, k) = me

                    if not (stops k) then
                        frontier.Add me |> ignore

                    grew <- true

    found

[<Tests>]
let dependentsTests =
    testList
        "Dependents"
        [
            // The test swaps the console's writer and sets a variable, which every test of the process shares.
            testSequenced
            <| testCase "with RANVIER_HMR_DEBUG_DEPS, a walk prints the changed declarations it starts from" (fun () ->
                let before = Environment.GetEnvironmentVariable "RANVIER_HMR_DEBUG_DEPS"
                let out = Console.Out
                let printed = new IO.StringWriter ()

                try
                    Environment.SetEnvironmentVariable ("RANVIER_HMR_DEBUG_DEPS", "1")
                    Console.SetOut printed

                    let changed =
                        Collections.Generic.HashSet<struct (string * string)>([ struct ("Lib.fs", "Lib.helper:Value") ])

                    Delivery.DependentsIndex(Seq.empty).Walk(changed, (fun _ -> false), Collections.Generic.HashSet ()).Extend()
                    |> ignore
                finally
                    Console.SetOut out
                    Environment.SetEnvironmentVariable ("RANVIER_HMR_DEBUG_DEPS", before)

                Expect.stringContains (printed.ToString ()) "[deps] changed: Lib.fs:Lib.helper:Value" "the changed set")

            testCase "a walk extended as the changed set grows finds what a scan of every declaration finds"
            <| fun () ->
                let random = Random 20261202

                for round in 1..300 do
                    let files = 2 + random.Next 6
                    let perFile = 1 + random.Next 5

                    let keyOf (file: int) (d: int) =
                        struct ($"F{file}.fs", $"M{file}.d{d}:Value")

                    // A declaration uses declarations above it: earlier in its file, or in an earlier file.
                    let entries =
                        [
                            for file in 0 .. files - 1 do
                                for d in 0 .. perFile - 1 do
                                    let uses =
                                        [
                                            for _ in 1 .. random.Next 4 do
                                                let usedFile = random.Next (file + 1)
                                                let folder = if random.Next 2 = 0 then "" else "C:/src/"

                                                if random.Next 6 = 0 then
                                                    yield $"{folder}F{usedFile}.fs", None
                                                elif usedFile < file || d > 0 then
                                                    let used = random.Next (if usedFile < file then perFile else d)
                                                    let struct (_, key) = keyOf usedFile used
                                                    yield $"{folder}F{usedFile}.fs", Some key
                                        ]

                                    yield keyOf file d, uses
                        ]

                    let stopped =
                        Collections.Generic.HashSet<string>(
                            entries
                            |> List.map (fun (struct (_, k), _) -> k)
                            |> List.filter (fun _ -> random.Next 4 = 0)
                        )

                    let changed = Collections.Generic.HashSet<struct (string * string)>()
                    let wholeFiles = Collections.Generic.HashSet<string>()

                    let walk =
                        Delivery
                            .DependentsIndex(
                                entries
                                |> Seq.map (fun (me, uses) -> me, Seq.ofList uses)
                            )
                            .Walk(changed, stopped.Contains, wholeFiles)

                    for step in 1..4 do
                        // Each step changes a declaration or two, and may take a whole file, as the preview's plan does.
                        for _ in 1 .. 1 + random.Next 2 do
                            changed.Add (keyOf (random.Next files) (random.Next perFile))
                            |> ignore

                        if random.Next 2 = 0 then
                            let file = random.Next files
                            wholeFiles.Add $"F{file}.fs" |> ignore

                            for d in 0 .. perFile - 1 do
                                changed.Add (keyOf file d) |> ignore

                        let expected = scanned entries changed stopped.Contains wholeFiles
                        let actual = walk.Extend ()

                        Expect.equal (actual |> Seq.sort |> List.ofSeq) (expected |> Seq.sort |> List.ofSeq) $"round {round}, step {step}"
        ]
