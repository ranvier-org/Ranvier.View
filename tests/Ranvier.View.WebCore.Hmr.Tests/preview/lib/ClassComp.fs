/// A class of the `ofClass` shape: a constructor from a setup and props, and a static `View`.
module PreviewLib.ClassComp

open Ranvier
open Ranvier.View
open Ranvier.View.Dsl

type TallyProps = { Name: string; Start: int }

/// Shows its name ("Tally" for an empty one) and its own click count, which starts at the props' `Start`.
type Tally(_setup: Setup, props: TallyProps) =
    member val Clicks = Api.createSignal props.Start
    member _.Name = if props.Name = "" then "Tally" else props.Name

    static member View: TemplateView<Tally> =
        div () {
            h2 (h2.id "title") { fun (t: Tally) -> t.Name }
            span (span.id "label") { fun (t: Tally) -> "Clicks: " + string t.Clicks.Value }
            button (button.id "inc", button.onClick (fun (t: Tally) _ -> t.Clicks.Value <- t.Clicks.Value + 1)) { "+" }
        }
