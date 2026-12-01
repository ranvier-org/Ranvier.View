/// A `Component.template` value whose props type is in its own file.
module PreviewLib.Counter

open Ranvier
open Ranvier.View
open Ranvier.View.Dsl

type CounterProps = { Count: Signal<int>; Label: string }

/// Shows "<label>: <count>", with "Clicks" for an empty label; `#inc` adds one to the count.
let counter: Component<CounterProps> =
    Component.template
        (fun _ (props: CounterProps) -> props)
        (div () {
            span (span.id "label") {
                fun (p: CounterProps) ->
                    (if p.Label = "" then "Clicks" else p.Label)
                    + ": "
                    + string p.Count.Value
            }

            button (button.id "inc", button.onClick (fun (p: CounterProps) _ -> p.Count.Value <- p.Count.Value + 1)) { "+" }
        })
