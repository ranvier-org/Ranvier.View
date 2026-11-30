module Ranvier.View.WebCore.Tests.SvgTests

open Expecto
open Ranvier.Dom
open Ranvier
open Ranvier.View
open Ranvier.View.Dom
open Ranvier.View.Dom.Scheduling
open Ranvier.View.Dsl
open Ranvier.View.WebCore
open Ranvier.View.WebCore.Tests.Support

let private svgNamespace = "http://www.w3.org/2000/svg"

type Chart =
    {
        On: Signal<bool>
        Points: Signal<int array>
        Paths: ResizeArray<SVGPathElement>
    }

let private chart () =
    {
        On = Api.createSignal true
        Points = Api.createSignal [| 1; 2; 3 |]
        Paths = ResizeArray ()
    }

let private shown =
    Component.template
        (fun _ (state: Chart) -> state)
        (svg () {
            show
                (fun s -> s.On.Value)
                (path (
                    path.attribute ("d", "M0 0L1 1"),
                    path.mounted (fun (s: Chart) (node: SVGPathElement) ->
                        s.Paths.Add node
                        ignore)
                ) {
                    ()
                })
        })

let private listed =
    Component.template
        (fun _ (state: Chart) -> state)
        (svg () {
            g () {
                forEach
                    id
                    (fun (s: Chart) -> s.Points.Value)
                    (circle (circle.attribute ("r", fun (point: unit -> int) -> Some (string (point ())))) { () })
            }
        })

let private glowLayers = [| "blur"; "SourceGraphic" |]

let private glowing =
    Component.template
        (fun _ (layers: string array) -> layers)
        (svg () {
            defs () {
                filter (filter.attribute ("id", "glow")) {
                    feGaussianBlur (feGaussianBlur.attribute ("stdDeviation", "4"), feGaussianBlur.attribute ("result", "blur")) { () }

                    feMerge () {
                        forEach
                            id
                            (fun (layers: string array) -> layers)
                            (feMergeNode (feMergeNode.attribute ("in", fun (layer: unit -> string) -> Some (layer ()))) { () })
                    }
                }
            }
        })

type Labelled = { Width: Signal<int> }

let private labelled =
    Component.template
        (fun _ (state: Labelled) -> state)
        (svg (svg.width "120", svg.height "40", svg.viewBox "0 0 120 40") {
            defs () {
                marker (
                    marker.id "arrow",
                    marker.viewBox "0 0 10 10",
                    marker.refX "9",
                    marker.refY "5",
                    marker.markerWidth "6",
                    marker.markerHeight "6",
                    marker.orient "auto"
                ) {
                    path (path.d "M0 0L10 5L0 10z") { () }
                }
            }

            g (g.transform "translate(4 4)") {
                rect (rect.width (fun (s: Labelled) -> string s.Width.Value), rect.height "20", rect.rx "3") { () }
                text' (text'.x "20", text'.y "14", text'.textAnchor "middle") { "label" }
                path (path.d "M40 10H100", path.markerEnd "url(#arrow)") { () }
            }
        })

// The value of an attribute on the first element matching the selector.
let private attributeOf (mount: Mount) (selector: string) (name: string) =
    (mount.Container.querySelector selector).getAttribute name

let private glowElements =
    [ "filter"; "feGaussianBlur"; "feMerge"; "feMergeNode"; "feMergeNode" ]
    |> List.map (fun name -> svgNamespace, name)

// The namespace and local name of each element matching the selector, in document order.
let private names (mount: Mount) (selector: string) =
    let found = mount.Container.querySelectorAll selector

    [
        for i in 0 .. int found.length - 1 ->
            let element = found.item (uint32 i) :?> Element
            element.namespaceURI, element.localName
    ]

// A mount under queued commits, whose posted flushes run at the end of each Act.
let private mountQueued (host: WebCoreHost) (graph: Graph) (definition: Component<'props>) (props: 'props) =
    let posted = ResizeArray<unit -> unit>()
    let container = host.Document.createElement "div" :?> HTMLElement
    host.Document.body.appendChild container |> ignore

    let mounted =
        Mounting.mountWith
            (QueuedCommits (CollectAndContinue, posted.Add))
            graph
            None
            (fun errors -> failwithf "The mount reported %A" errors)
            container
            None
            (fun context -> Program.run (Component.render definition props) context.Backend)

    let mount =
        {
            Graph = graph
            Mounted = mounted
            Container = container
        }

    let drain () =
        while posted.Count > 0 do
            let flush = posted[0]
            posted.RemoveAt 0
            graph.Run flush

    drain ()
    mount, drain

[<Tests>]
let tests =
    testList
        "Svg"
        [
            hostCase "a show inside svg creates its elements in the SVG namespace"
            <| fun host ->
                use graph = new Graph ()
                let state = graph.Run chart
                use mounted = mount host graph shown state
                Expect.equal (names mounted "path") [ svgNamespace, "path" ] "the first arm"
                Expect.equal state.Paths.Count 1 "the mounted hook received an SVGPathElement"
                mounted.Act (host, fun () -> state.On.Value <- false)
                Expect.isEmpty (names mounted "path") "the hidden arm"
                mounted.Act (host, fun () -> state.On.Value <- true)
                Expect.equal (names mounted "path") [ svgNamespace, "path" ] "the arm shown again"
                Expect.equal state.Paths.Count 2 "the remounted arm's hook"

            hostCase "keyed rows inside svg are SVG elements"
            <| fun host ->
                use graph = new Graph ()
                let state = graph.Run chart
                use mounted = mount host graph listed state
                Expect.equal (names mounted "circle") (List.replicate 3 (svgNamespace, "circle")) "the first rows"
                mounted.Act (host, fun () -> state.Points.Value <- [| 3; 4; 1; 5 |])
                Expect.equal (names mounted "circle") (List.replicate 4 (svgNamespace, "circle")) "after a move and inserts"

            hostCase "a show inside svg under queued commits creates SVG elements"
            <| fun host ->
                use graph = new Graph ()
                let state = graph.Run chart
                let mounted, drain = mountQueued host graph shown state
                use _ = mounted
                Expect.equal (names mounted "svg") [ svgNamespace, "svg" ] "the svg element"
                Expect.equal (names mounted "path") [ svgNamespace, "path" ] "the first arm"
                Expect.equal state.Paths.Count 1 "the mounted hook received an SVGPathElement"
                graph.Run (fun () -> state.On.Value <- false)
                drain ()
                host.Cycle ()
                Expect.isEmpty (names mounted "path") "the hidden arm"
                graph.Run (fun () -> state.On.Value <- true)
                drain ()
                host.Cycle ()
                Expect.equal (names mounted "path") [ svgNamespace, "path" ] "the arm shown again"
                Expect.equal state.Paths.Count 2 "the remounted arm's hook"

            hostCase "keyed rows inside svg under queued commits are SVG elements"
            <| fun host ->
                use graph = new Graph ()
                let state = graph.Run chart
                let mounted, drain = mountQueued host graph listed state
                use _ = mounted
                Expect.equal (names mounted "circle") (List.replicate 3 (svgNamespace, "circle")) "the first rows"
                graph.Run (fun () -> state.Points.Value <- [| 3; 4; 1; 5 |])
                drain ()
                host.Cycle ()
                Expect.equal (names mounted "circle") (List.replicate 4 (svgNamespace, "circle")) "after a move and inserts"

            testCase "a filter with fe primitives renders through Server.render"
            <| fun () ->
                Expect.equal
                    (Server.render Server.Options.defaults glowing glowLayers)
                    """<!--[r--><svg><defs><filter id="glow"><feGaussianBlur stdDeviation="4" result="blur"></feGaussianBlur><feMerge><!--[--><feMergeNode in="blur"></feMergeNode><feMergeNode in="SourceGraphic"></feMergeNode><!--]--></feMerge></filter></defs></svg><!--]-->"""
                    "the server markup keeps the camel-case names"

            testCase "typed SVG attributes render their case-sensitive and hyphenated names through Server.render"
            <| fun () ->
                use graph = new Graph ()
                let state = graph.Run (fun () -> { Width = Api.createSignal 40 })

                Expect.equal
                    (Server.render Server.Options.defaults labelled state)
                    """<!--[r--><svg width="120" height="40" viewBox="0 0 120 40"><defs><marker id="arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto"><path d="M0 0L10 5L0 10z"></path></marker></defs><g transform="translate(4 4)"><rect height="20" rx="3" width="40"></rect><text x="20" y="14" text-anchor="middle">label</text><path d="M40 10H100" marker-end="url(#arrow)"></path></g></svg><!--]-->"""
                    "each member writes the SVG 2 attribute name; the reader's width follows the static attributes"

            hostCase "typed SVG attributes are attributes of the SVG elements, and a reader updates its attribute"
            <| fun host ->
                use graph = new Graph ()
                let state = graph.Run (fun () -> { Width = Api.createSignal 40 })
                use mounted = mount host graph labelled state
                Expect.equal (attributeOf mounted "svg" "viewBox") "0 0 120 40" "svg viewBox"
                Expect.equal (attributeOf mounted "marker" "refX") "9" "marker refX"
                Expect.equal (attributeOf mounted "marker" "markerWidth") "6" "marker markerWidth"
                Expect.equal (attributeOf mounted "g" "transform") "translate(4 4)" "g transform"
                Expect.equal (attributeOf mounted "text" "text-anchor") "middle" "text text-anchor"
                Expect.equal (attributeOf mounted "g > path" "marker-end") "url(#arrow)" "path marker-end"
                Expect.equal (attributeOf mounted "rect" "width") "40" "the reader's first value"
                mounted.Act (host, fun () -> state.Width.Value <- 64)
                Expect.equal (attributeOf mounted "rect" "width") "64" "the reader's next value"

            hostCase "a filter, its fe primitives and their rows are SVG elements"
            <| fun host ->
                use graph = new Graph ()
                use mounted = mount host graph glowing glowLayers
                Expect.equal (names mounted "defs *") glowElements "the filter's elements"

            hostCase "a filter, its fe primitives and their rows under queued commits are SVG elements"
            <| fun host ->
                use graph = new Graph ()
                let mounted, _ = mountQueued host graph glowing glowLayers
                use _ = mounted
                Expect.equal (names mounted "defs *") glowElements "the filter's elements"
        ]
