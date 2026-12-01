/// A later file: a type that uses the counter's props type, a component over it that renders the counter as a child,
/// and the props type of `Cards.card`, which uses neither.
module PreviewLib.Later

open Ranvier.View
open Ranvier.View.Dsl
open PreviewLib.Counter

type Pair =
    {
        Left: CounterProps
        Right: CounterProps
    }

let labels (pair: Pair) =
    pair.Left.Label + "/" + pair.Right.Label

/// Shows both labels, joined by "/", and the counter of the left side.
let pair: Component<Pair> =
    Component.template
        (fun _ (props: Pair) -> props)
        (div () {
            span (span.id "pair") { fun (p: Pair) -> "Pair: " + labels p }
            render counter (fun (p: Pair) -> p.Left)
        })

type CardProps = { Start: int }
