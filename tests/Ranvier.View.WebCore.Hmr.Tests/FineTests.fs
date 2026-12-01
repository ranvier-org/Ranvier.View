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
    { Count = Api.createSignal 0; Started = start }

let private face = text (fun (c: Counter) -> $"{c.Started}:{c.Count.Value}")

let private counter: Component<Props> =
    Component.template (fun _ (p: Props) -> counterOf p.Start) face

let private redefined: Component<RedefinedProps> =
    Component.template (fun _ (p: RedefinedProps) -> counterOf p.Start) face

let private key = "Tests.counter"

let private inGraph (body: unit -> unit) () =
    use graph = new Graph ()
    use _ = graph.Activate ()
    body ()

let private instrument () =
    let registry = Remount.Registry ()
    registry.Register (key, counter)
    let engine = Fine.Engine registry
    engine, engine.Instrument (counter, key)

/// Runs the instrumented setup in a root, as a backend does when it mounts the definition.
let private mount (definition: TemplateComponent) (props: obj) =
    let context = { OnCleanup = ignore; CreateId = fun () -> "test" }
    Api.createRoot (fun _ -> definition.Setup.Invoke (context, props))

/// The text the template shows for `inst`, read through the engine's bridge.
let private shown (definition: TemplateComponent) (inst: obj) =
    match definition.Root with
    | TextSlotNode s -> unbox<string> (s.Read.Invoke inst)
    | other -> failtest $"unexpected root %A{other}"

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

                let result = engine.Patch (key, counter, false, ValueSome (box { Props.Start = 30 }))

                Expect.equal result (Fine.Patched (0, 0, 0, 0, 1)) "one instance bridged"
                Expect.equal (shown d first) "30:4" "setup read Start = 30, and Count is still 4")

            testCase "Patch with the instance's own props object and the same code is unchanged"
            <| inGraph (fun () ->
                let engine, d = instrument ()
                let props = box { Props.Start = 1 }
                let first = mount d props

                Expect.equal (engine.Patch (key, counter, false, ValueSome props)) Fine.Unchanged "same reference"
                Expect.equal (shown d first) "1:0" "the first setup run is still current")
        ]
