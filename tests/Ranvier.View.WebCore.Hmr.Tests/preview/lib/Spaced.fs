/// A file that starts with a namespace: its component is a value of a module inside it.
namespace PreviewLib.Spaced

open Ranvier
open Ranvier.View
open Ranvier.View.Dsl

type BadgeProps = { Text: string; Start: int }

module Badges =
    type Badge = { Text: string; Clicks: Signal<int> }

    /// Shows its text ("Badge" for an empty one) and its own click count, which starts at the props' `Start`.
    let badge: Component<BadgeProps> =
        Component.template
            (fun _ (props: BadgeProps) ->
                {
                    Text = (if props.Text = "" then "Badge" else props.Text)
                    Clicks = Api.createSignal props.Start
                })
            (div () {
                h2 (h2.id "title") { fun (b: Badge) -> b.Text }
                span (span.id "label") { fun (b: Badge) -> "Clicks: " + string b.Clicks.Value }
                button (button.id "inc", button.onClick (fun (b: Badge) _ -> b.Clicks.Value <- b.Clicks.Value + 1)) { "+" }
            })
