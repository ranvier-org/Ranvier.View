module LoopBench

open global.Ranvier
open Ranvier.Dom
open Ranvier.View
open Ranvier.View.Dom
open Ranvier.View.Testing

let private row =
    Component.define (fun _ (item: unit -> int) -> item) (fun t -> t.li [||] [| t.text (fun item -> string (item ())) |])

let private rows =
    Component.define (fun _ (items: Signal<int array>) -> items) (fun t ->
        t.ul [||] [| t.each id (fun (items: Signal<int array>) -> items.Value) row |])

let keyed (document: Document) (now: unit -> float) =
    use graph = new Graph ()
    let items = graph.Run (fun () -> Api.createSignal (Array.init 1000 id))
    let host = document.createElement "div"
    document.body.appendChild host |> ignore
    let started = now ()

    let mounted =
        Mounting.mount graph None (fun errors -> failwithf "%A" errors) host None (fun context ->
            Program.run (Component.render rows items) context.Backend)

    let mountMs = now () - started

    try
        if host.querySelectorAll("li").length <> 1000u then
            failwith "Expected 1000 rows"

        let next = Array.rev items.Peek
        let started = now ()
        graph.Run (fun () -> items.Value <- next)
        let reorderMs = now () - started

        if host.querySelector("li").textContent <> "999" then
            failwith "Reorder failed"

        [| mountMs; reorderMs |]
    finally
        mounted.Dispose ()
        document.body.removeChild host |> ignore

let sparseReplacements (host: HTMLElement) size =
    let graph = new Graph ()
    let items = graph.Run (fun () -> Api.createSignal (Array.init size id))

    let mounted =
        Mounting.mount graph None (fun errors -> failwithf "%A" errors) host None (fun context ->
            Program.run (Component.render rows items) context.Backend)

    let mutable key = size

    let update () =
        graph.Run (fun () ->
            let next = Array.copy items.Value
            next[1] <- key
            next[size - 2] <- key + 1
            key <- key + 2
            items.Value <- next)

    update,
    (fun () ->
        mounted.Dispose ()
        graph.Dispose ())

let private leaf =
    Component.define (fun _ (_: unit -> int) -> ()) (fun t -> t.span [||] [| t.text "leaf" |])

let private leaves =
    Component.define (fun _ (keys: int array) -> keys) (fun t -> t.div [||] [| t.each id id leaf |])

let mountLeaves (host: HTMLElement) (keys: int array) =
    use graph = new Graph ()

    let mounted =
        Mounting.mount graph None (fun errors -> failwithf "%A" errors) host None (fun context ->
            Program.run (Component.render leaves keys) context.Backend)

    mounted.Dispose ()

let eventTargets count =
    let mutable calls = 0

    let buttons =
        Component.define (fun _ () -> ()) (fun t ->
            t.div [||] (Array.init count (fun _ -> t.button [| t.Events.onClick (fun _ _ -> calls <- calls + 1) |] [||])))

    fun (host: HTMLElement) ->
        let graph = new Graph ()

        let mounted =
            Mounting.mount graph None (fun errors -> failwithf "%A" errors) host None (fun context ->
                Program.run (Component.render buttons ()) context.Backend)

        (fun () -> calls),
        (fun () ->
            mounted.Dispose ()
            graph.Dispose ())

let eventRows count =
    let row =
        Component.define (fun _ (key: unit -> int) -> key) (fun t ->
            t.div [||] (Array.init count (fun _ -> t.button [| t.Events.onClick (fun _ _ -> ()) |] [||])))

    let list =
        Component.define (fun _ (keys: int array) -> keys) (fun t -> t.div [||] [| t.each id id row |])

    fun (host: HTMLElement, keys: int array) ->
        let graph = new Graph ()

        let mounted =
            Mounting.mount graph None (fun errors -> failwithf "%A" errors) host None (fun context ->
                Program.run (Component.render list keys) context.Backend)

        fun () ->
            mounted.Dispose ()
            graph.Dispose ()

#if RANVIER_VIEW_INSPECT || !FABLE_COMPILER
let boardHydration (harness: Conformance.Harness) (now: unit -> float) =
    let mutable elapsed = 0.0

    let _, run =
        Conformance.ofChecks
            [|
                "Board hydration timing", (fun () -> elapsed <- DumpChecks.benchmarkBoardHydration now)
            |]
        |> Array.head

    run harness
    elapsed
#endif
