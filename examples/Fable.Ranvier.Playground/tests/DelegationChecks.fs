module DelegationChecks

open global.Ranvier
open Fable.Core
open Ranvier.Dom
open Ranvier.View.Testing
open Ranvier.View
open Ranvier.View.Dom

module H = Ranvier.View.Dom.Generated.Html

#if FABLE_COMPILER
[<Global>]
let private globalThis: TS.Es.GlobalThis = jsNative
#endif

let private equal expected actual =
    if expected <> actual then
        failwithf "Expected %A; got %A" expected actual

let private element (tag: string) =
    (Conformance.document ()).createElement tag
    |> unbox<HTMLElement>

let private mount graph host view =
    Mounting.mount graph None (fun errors -> failwithf "%A" errors) host None (fun context -> Program.run view context.Backend)

// Counts the click listeners added to and removed from the host.
let private spyClickListeners (host: HTMLElement) : int ref * int ref =
    let added, removed = ref 0, ref 0

    let counting (counter: int ref) (original: obj array -> obj) (args: obj array) =
        if unbox<string> args[0] = "click" then
            counter.Value <- counter.Value + 1

        original args

    Conformance.intercept host "addEventListener" (counting added)
    |> ignore

    Conformance.intercept host "removeEventListener" (counting removed)
    |> ignore

    added, removed

let private listenerCounts (added: int ref, removed: int ref) : int array =
    [| added.Value; removed.Value |]

#if FABLE_COMPILER
[<Emit("$0.dispatchEvent(new FocusEvent('focus'))")>]
let private dispatchFocus (node: HTMLElement) : unit = jsNative
#else
let private dispatchFocus (node: HTMLElement) : unit =
    node.dispatchEvent (
        EventSpec.create
            (Conformance.document ())
            {
                Type = "focus"
                Kind = Focus
                Bubbles = false
                Cancelable = false
                Init = []
            }
    )
    |> ignore
#endif

let private detachedHost () =
    use graph = new Graph ()
    let host = element "main"
    let mutable current: obj = null

    let view =
        H.Program.button [| H.Events.onClick (fun event -> current <- box event.currentTarget) |] [||]

    let mounted = mount graph host view

    let button =
        host.querySelector "button"
        |> (Option.ofObj >> Option.get)
        |> unbox<HTMLButtonElement>

    button.click ()
    equal true (obj.ReferenceEquals (current, button))
    mounted.Dispose ()

let private nested stop =
    use graph = new Graph ()
    let host = element "main"
    let rows = graph.Run (fun () -> Api.createSignal [ 1; 2 ])
    let rowClicks, outerClicks = ResizeArray<int>(), ResizeArray<int>()

    let view =
        H.Program.div
            [| H.Events.onClick (fun _ -> outerClicks.Add 0) |]
            [|
                Keyed.list Program.ops id (fun () -> rows.Value) (fun current ->
                    H.Program.button
                        [|
                            H.Events.onClick (fun event ->
                                rowClicks.Add (current ())

                                if stop then
                                    event.stopPropagation ())
                        |]
                        [||])
            |]

    let mounted = mount graph host view

    let second =
        host.querySelectorAll("button").item 1u
        |> unbox<HTMLButtonElement>

    second.click ()

    Conformance.recordIfRunning
        "handlers run by the second row's click"
        ("rows "
         + String.concat "," [ for id in rowClicks -> string id ]
         + "; outer "
         + string outerClicks.Count)

    equal [ 2 ] (List.ofSeq rowClicks)
    equal (if stop then 0 else 1) outerClicks.Count
    mounted.Dispose ()

let private nonBubbling () =
    use graph = new Graph ()
    let host = element "main"
    let mutable focused = 0
    let view = H.Program.input [| H.Events.onFocus (fun _ -> focused <- focused + 1) |]
    let mounted = mount graph host view

    let input =
        host.querySelector "input"
        |> (Option.ofObj >> Option.get)
        |> unbox<HTMLInputElement>

    dispatchFocus input
    equal 1 focused
    mounted.Dispose ()
    dispatchFocus input
    equal 1 focused

let private directRemoval () =
    let input = element "input"
    let mutable focused = 0

    let remove =
        DomEvents.listenDirect (box input) "focus" (fun _ -> focused <- focused + 1)

    dispatchFocus input
    equal 1 focused
    remove ()
    dispatchFocus input
    equal 1 focused

let private moved () =
    use graph = new Graph ()
    let first, second = element "main", element "main"
    let counts = spyClickListeners first
    let mutable clicks = 0

    let view =
        H.Program.button [| H.Events.onClick (fun _ -> clicks <- clicks + 1) |] [||]

    let mounted = mount graph first view

    let button =
        first.querySelector "button"
        |> (Option.ofObj >> Option.get)
        |> unbox<HTMLButtonElement>

    mounted.MoveBefore (second, None)
    equal [| 1; 1 |] (listenerCounts counts)
    button.click ()
    equal 1 clicks
    mounted.Dispose ()

let private sharedHost () =
    use graph = new Graph ()
    let host = element "main"
    let counts = spyClickListeners host
    let view = H.Program.button [| H.Events.onClick ignore |] [||]
    let first, second = mount graph host view, mount graph host view
    equal [| 1; 0 |] (listenerCounts counts)
    first.Dispose ()
    equal [| 1; 0 |] (listenerCounts counts)
    second.Dispose ()
    equal [| 1; 1 |] (listenerCounts counts)

let private button (host: Node) index =
    (host :?> HTMLElement).querySelectorAll("button").item index
    |> unbox<HTMLButtonElement>

let private independentHosts () =
    use graph = new Graph ()
    let first, second = element "main", element "main"
    let counts = spyClickListeners second
    let mutable clicks = 0
    let a = mount graph first (H.Program.button [| H.Events.onClick ignore |] [||])

    let b =
        mount graph second (H.Program.button [| H.Events.onClick (fun _ -> clicks <- clicks + 1) |] [||])

    a.Dispose ()
    (button second 0u).click()
    equal 1 clicks
    equal [| 1; 0 |] (listenerCounts counts)
    b.Dispose ()
    equal [| 1; 1 |] (listenerCounts counts)

let private selfDisposal () =
    use graph = new Graph ()
    let host = element "main"
    let counts = spyClickListeners host
    let mutable mounted: Mounting.Mounted = Unchecked.defaultof<_>
    let mutable clicks = 0

    mounted <-
        mount
            graph
            host
            (H.Program.button
                [|
                    H.Events.onClick (fun _ ->
                        clicks <- clicks + 1
                        mounted.Dispose ())
                |]
                [||])

    let target = button host 0u
    target.click ()
    equal 1 clicks
    equal Disposed mounted.Phase
    equal [| 1; 1 |] (listenerCounts counts)
    target.click ()
    equal 1 clicks

let private remountDuringDispatch () =
    use graph = new Graph ()
    let host = element "main"
    let counts = spyClickListeners host
    let mutable outer, inner = 0, 0
    let mounts = ResizeArray<Mounting.Mounted>()

    let fresh =
        H.Program.button [| H.Events.onClick (fun _ -> inner <- inner + 1) |] [||]

    let view =
        H.Program.button
            [|
                H.Events.onClick (fun _ ->
                    outer <- outer + 1

                    if mounts.Count = 1 then
                        mounts.Add (mount graph host fresh))
            |]
            [||]

    mounts.Add (mount graph host view)
    (button host 0u).click()
    equal 1 outer
    equal 0 inner
    (button host 1u).click()
    equal 1 outer
    equal 1 inner
    (button host 0u).click()
    equal 2 outer
    equal 1 inner
    equal [| 1; 0 |] (listenerCounts counts)

    for mounted in mounts do
        mounted.Dispose ()

    equal [| 1; 1 |] (listenerCounts counts)

let private nestedHosts stop =
    use graph = new Graph ()
    let host = element "main"
    let mutable outer, inner = 0, 0

    let a =
        mount graph host (H.Program.div [| H.Events.onClick (fun _ -> outer <- outer + 1) |] [| H.Program.section [||] [||] |])

    let innerHost =
        host.querySelector "section"
        |> (Option.ofObj >> Option.get)
        |> unbox<HTMLElement>

    let b =
        mount
            graph
            innerHost
            (H.Program.button
                [|
                    H.Events.onClick (fun event ->
                        inner <- inner + 1

                        if stop then
                            event.stopPropagation ())
                |]
                [||])

    (button innerHost 0u).click()

    Conformance.recordIfRunning
        "handlers run by the inner host's click"
        ("inner "
         + string inner
         + "; outer "
         + string outer)

    equal 1 inner
    equal (if stop then 0 else 1) outer
    b.Dispose ()
    a.Dispose ()

let private clickEvent () =
    EventSpec.create
        (Conformance.document ())
        {
            Type = "click"
            Kind = Pointer
            Bubbles = true
            Cancelable = false
            Init = []
        }

#if FABLE_COMPILER
[<Emit("(() => { const get = Object.getOwnPropertyDescriptor(Event.prototype, 'currentTarget').get.bind($0); Object.defineProperty($0, 'currentTarget', { configurable: true, enumerable: true, get }); return () => { const descriptor = Object.getOwnPropertyDescriptor($0, 'currentTarget'); return descriptor?.get === get && descriptor.enumerable && descriptor.configurable; }; })()")>]
let private installCurrentTarget (event: Event) : unit -> bool = jsNative
#endif

let private redispatch throwFirst =
    use graph = new Graph ()
    let host = element "main"
    let calls = ResizeArray<string>()

    let outer =
        mount graph host (H.Program.div [| H.Events.onClick (fun _ -> calls.Add "outer") |] [| H.Program.section [||] [||] |])

    let innerHost = host.querySelector "section" |> unbox<HTMLElement>

    let inner =
        mount
            graph
            innerHost
            (H.Program.button
                [|
                    H.Events.onClick (fun _ ->
                        calls.Add "inner"

                        if throwFirst && calls.Count = 1 then
                            failwith "delegated click")
                |]
                [||])

    let ordinaryTargets = ResizeArray<obj>()

    let remove =
        DomEvents.listenDirect innerHost "click" (fun value ->
            calls.Add "ordinary"
            ordinaryTargets.Add (box (unbox<Event> value).currentTarget))

    let event = clickEvent ()
    let target = button innerHost 0u

    try
        target.dispatchEvent event |> ignore
        equal true (isNull (box event.currentTarget))
#if FABLE_COMPILER
        equal false (JsInterop.emitJsExpr event "Object.hasOwn($0, 'currentTarget')")
        let hasOriginalDescriptor = installCurrentTarget event
#endif
        target.dispatchEvent event |> ignore
        equal true (isNull (box event.currentTarget))
#if FABLE_COMPILER
        equal true (hasOriginalDescriptor ())
#endif

        equal (if throwFirst then [ "delegated click" ] else []) ((Conformance.harness ()).ListenerErrors())
        equal 2 ordinaryTargets.Count

        equal
            true
            (ordinaryTargets
             |> Seq.forall (fun seen -> obj.ReferenceEquals (seen, innerHost)))

        equal [ "inner"; "ordinary"; "outer"; "inner"; "ordinary"; "outer" ] (List.ofSeq calls)
    finally
        remove ()
        inner.Dispose ()
        outer.Dispose ()

let private moveDuringDispatch stopFirst =
    use graph = new Graph ()
    let host, elsewhere = element "main", element "main"
    let calls = ResizeArray<string>()

    let outer =
        mount
            graph
            host
            (H.Program.div
                [| H.Events.onClick (fun _ -> calls.Add "outer") |]
                [|
                    H.Program.section [||] [||]
                    H.Program.button [| H.Events.onClick (fun _ -> calls.Add "sibling") |] [||]
                |])

    let innerHost = host.querySelector "section" |> unbox<HTMLElement>
    let mutable inner: Mounting.Mounted = Unchecked.defaultof<_>

    inner <-
        mount
            graph
            innerHost
            (H.Program.button
                [|
                    H.Events.onClick (fun _ ->
                        calls.Add "inner"
                        inner.MoveBefore (elsewhere, None))
                |]
                [||])

    let remove =
        DomEvents.listenDirect innerHost "click" (fun value ->
            if stopFirst then
                (unbox<Event> value).stopPropagation())

    try
        let event = clickEvent ()

        (button innerHost 0u).dispatchEvent event
        |> ignore

        equal (if stopFirst then [ "inner" ] else [ "inner"; "outer" ]) (List.ofSeq calls)
        calls.Clear ()
        (button host 0u).dispatchEvent event |> ignore
        equal [ "sibling"; "outer" ] (List.ofSeq calls)
    finally
        remove ()
        inner.Dispose ()
        outer.Dispose ()

let private directOnlyMove () =
    use graph = new Graph ()
    let first, second = element "main", element "main"
    let mutable clicks, focused = 0, 0

    let direct =
        mount graph first (H.Program.input [| H.Events.onFocus (fun _ -> focused <- focused + 1) |])

    let delegated =
        mount graph first (H.Program.button [| H.Events.onClick (fun _ -> clicks <- clicks + 1) |] [||])

    direct.MoveBefore (second, None)
    direct.Dispose ()
    (button first 0u).click()
    equal 1 clicks
    equal 0 focused
    delegated.Dispose ()

let private topLevelList () =
    use graph = new Graph ()
    let first, second = element "main", element "main"
    let rows = graph.Run (fun () -> Api.createSignal [ 1; 2 ])
    let clicks = ResizeArray<int>()

    let view =
        Keyed.list Program.ops id (fun () -> rows.Value) (fun current ->
            H.Program.button [| H.Events.onClick (fun _ -> clicks.Add (current ())) |] [||])

    let mounted = mount graph first view
    (button first 1u).click()
    equal [ 2 ] (List.ofSeq clicks)
    graph.Run (fun () -> rows.Value <- [ 3; 1; 2 ])
    (button first 0u).click()
    equal [ 2; 3 ] (List.ofSeq clicks)
    mounted.MoveBefore (second, None)
    equal (0u, 3u) (first.childNodes.length, (second.querySelectorAll "button").length)
    (button second 1u).click()
    (button second 2u).click()
    equal [ 2; 3; 1; 2 ] (List.ofSeq clicks)
    mounted.Dispose ()
    equal 0u second.childNodes.length

/// <summary>Adds a native click listener that stops propagation.</summary>
#if FABLE_COMPILER
[<Emit("$0.addEventListener('click', event => event.stopPropagation())")>]
let private stopClicks (node: HTMLElement) : unit = jsNative
#else
let private stopClicks (node: HTMLElement) : unit =
    Ranvier.View.Native.listen node "click" (fun event -> (unbox<Event> event).stopPropagation())
    |> ignore
#endif

let private nativeStopBetween () =
    use graph = new Graph ()
    let host = element "main"
    let clicks = ResizeArray<int>()

    let view =
        H.Program.div [||] [| H.Program.button [| H.Events.onClick (fun _ -> clicks.Add 1) |] [||] |]

    let mounted = mount graph host view

    let wrapper =
        host.querySelector "div"
        |> (Option.ofObj >> Option.get)
        |> unbox<HTMLElement>

    stopClicks wrapper

    (host.querySelector "button"
     |> (Option.ofObj >> Option.get)
     |> unbox<HTMLButtonElement>)
        .click()

    Conformance.recordIfRunning "handlers run by the click stopped between target and host" ("clicks " + string clicks.Count)
    equal 0 clicks.Count
    mounted.Dispose ()

/// <summary>Checks delegated event dispatch from mount hosts.</summary>
let cases: Conformance.Case array =
    Conformance.ofChecks
        [|
            "delegated clicks reach handlers in a detached host with the element as currentTarget", detachedHost
            "nested keyed mounts dispatch a click once per handler", fun () -> nested false
            "stopPropagation stops delegated ancestors", fun () -> nested true
            "non-bubbling events use direct listeners removed on disposal", nonBubbling
            "a direct listener's removal detaches the listener it added", directRemoval
            "moved mounts dispatch from their new host", moved
            "a shared host keeps one listener until its last mount is disposed", sharedHost
            "disposing a mount on one host leaves another host's dispatch and listener unchanged", independentHosts
            "a handler disposing its own sole mount removes the delegated listener", selfDisposal
            "a handler mounting a fresh view on its host leaves later clicks dispatching once", remountDuringDispatch
            "an inner host's handler resumes dispatch in the outer mount", fun () -> nestedHosts false
            "stopPropagation in an inner host's handler stops the outer mount's handler", fun () -> nestedHosts true
            "a re-dispatched event visits each nested host once and restores currentTarget", fun () -> redispatch false
            "a throwing delegated handler restores currentTarget before ordinary listeners and re-dispatch", fun () -> redispatch true
            "moving the inner mount during its handler preserves the outer dispatch", fun () -> moveDuringDispatch false
            "re-dispatch after a native stop starts at the new target", fun () -> moveDuringDispatch true
            "moving and disposing a mount with only direct listeners leaves the host's delegated dispatch once", directOnlyMove
            "rows of a top-level keyed list dispatch clicks after attach, an update and a move", topLevelList
            "a native listener that stops propagation between target and host keeps the delegated handler from running", nativeStopBetween
        |]
