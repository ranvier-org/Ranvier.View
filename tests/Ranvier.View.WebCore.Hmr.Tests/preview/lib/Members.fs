/// A record type of the `ofMembers` shape: a static `Create` and a static `View`.
module PreviewLib.Members

open Ranvier
open Ranvier.View
open Ranvier.View.Dsl

type BoardProps = { Title: string; Start: int }

/// Shows its title ("Board" for an empty one) and its own click count, which starts at the props' `Start`.
type Board =
    {
        Title: string
        Clicks: Signal<int>
    }

    static member Create(_: Setup, props: BoardProps) =
        {
            Title = (if props.Title = "" then "Board" else props.Title)
            Clicks = Api.createSignal props.Start
        }

    static member View: TemplateView<Board> =
        div () {
            h2 (h2.id "title") { fun (b: Board) -> b.Title }
            span (span.id "label") { fun (b: Board) -> "Clicks: " + string b.Clicks.Value }
            button (button.id "inc", button.onClick (fun (b: Board) _ -> b.Clicks.Value <- b.Clicks.Value + 1)) { "+" }
        }
