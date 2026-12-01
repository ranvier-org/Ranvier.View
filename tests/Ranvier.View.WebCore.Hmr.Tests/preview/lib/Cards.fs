/// A function whose result is a component, a shape `Reflect.componentsOf` cannot name: its preview reloads with its state reset.
module PreviewLib.Cards

open Ranvier
open Ranvier.View
open Ranvier.View.Dsl

type CardProps = { Start: int }

type Card =
    { Caption: string; Clicks: Signal<int> }

/// A card that shows `caption` ("Card" for an empty one) and its own click count, which starts at the props' `Start`.
let card (caption: string) : Component<CardProps> =
    Component.template
        (fun _ (props: CardProps) ->
            {
                Caption = (if caption = "" then "Card" else caption)
                Clicks = Api.createSignal props.Start
            })
        (div () {
            h2 (h2.id "title") { fun (c: Card) -> c.Caption }
            span (span.id "label") { fun (c: Card) -> "Clicks: " + string c.Clicks.Value }
            button (button.id "inc", button.onClick (fun (c: Card) _ -> c.Clicks.Value <- c.Clicks.Value + 1)) { "+" }
        })
