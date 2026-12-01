/// A later file: a type that uses the counter's props type, a component over it, and the props type of `Cards.card`,
/// which uses neither.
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

/// Shows both labels, joined by "/".
let pair: Component<Pair> =
    Component.template (fun _ (props: Pair) -> props) (div () { span (span.id "pair") { fun (p: Pair) -> "Pair: " + labels p } })

type CardProps = { Start: int }
