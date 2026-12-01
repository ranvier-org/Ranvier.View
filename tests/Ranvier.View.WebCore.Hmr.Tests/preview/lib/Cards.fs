/// A function whose result is a component, a shape `Reflect.componentsOf` cannot name: its preview reloads with its state reset.
module PreviewLib.Cards

open Ranvier
open Ranvier.View
open Ranvier.View.Dsl
open PreviewLib.Later

type Card =
    { Caption: string; Clicks: Signal<int> }

/// A card that shows `caption` ("Card" for an empty one) through its instance, through a reader that closes over it, and
/// as static text, with its own click count, which starts at the props' `Start`.
let card (caption: string) : Component<CardProps> =
    Component.template
        (fun _ (props: CardProps) ->
            {
                Caption = (if caption = "" then "Card" else caption)
                Clicks = Api.createSignal props.Start
            })
        (div () {
            h2 (h2.id "title") { fun (c: Card) -> c.Caption }
            span (span.id "said") { fun (_: Card) -> "Said: " + caption }
            span (span.id "plain") { "Plain: " + caption }
            span (span.id "label") { fun (c: Card) -> "Clicks: " + string c.Clicks.Value }
            button (button.id "inc", button.onClick (fun (c: Card) _ -> c.Clicks.Value <- c.Clicks.Value + 1)) { "+" }
        })

/// A tagged card that shows `tag` ("none" for `None`) through a reader that closes over it, with its own click count.
let tagged (tag: string option) : Component<CardProps> =
    Component.template
        (fun _ (props: CardProps) ->
            {
                Caption = ""
                Clicks = Api.createSignal props.Start
            })
        (div () {
            span (span.id "tag") { fun (_: Card) -> "Tag: " + defaultArg tag "none" }
            span (span.id "label") { fun (c: Card) -> "Clicks: " + string c.Clicks.Value }
            button (button.id "inc", button.onClick (fun (c: Card) _ -> c.Clicks.Value <- c.Clicks.Value + 1)) { "+" }
        })
