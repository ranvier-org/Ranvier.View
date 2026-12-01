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

type Row = { Id: int; Hits: Signal<int> }

/// A row of `framed` with its own hit count; `#hit` adds one to it.
let row: Component<unit -> int> =
    Component.template
        (fun _ (current: unit -> int) ->
            {
                Id = current ()
                Hits = Api.createSignal 0
            })
        (div () {
            span (span.id "hits") { fun (r: Row) -> "Hits: " + string r.Hits.Value }
            button (button.id "hit", button.onClick (fun (r: Row) _ -> r.Hits.Value <- r.Hits.Value + 1)) { "hit" }
        })

type Frame = { Rows: Signal<int array> }

/// A frame that shows `tag` ("none" for `None`) through a reader that closes over it, and one row, whose id is the
/// props' `Start`; `#clear` removes the row, and `#add` mounts a new one.
let framed (tag: string option) : Component<CardProps> =
    Component.template
        (fun _ (props: CardProps) ->
            {
                Rows = Api.createSignal [| props.Start |]
            })
        (div () {
            span (span.id "tag") { fun (_: Frame) -> "Tag: " + defaultArg tag "none" }
            button (button.id "clear", button.onClick (fun (f: Frame) _ -> f.Rows.Value <- [||])) { "clear" }
            button (button.id "add", button.onClick (fun (f: Frame) _ -> f.Rows.Value <- [| 1 |])) { "add" }
            each id (fun (f: Frame) -> f.Rows.Value) row
        })
