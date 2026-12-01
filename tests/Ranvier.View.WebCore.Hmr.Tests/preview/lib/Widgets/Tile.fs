/// A source in a subfolder of the project.
module PreviewLib.Widgets.Tile

open Ranvier
open Ranvier.View
open Ranvier.View.Dsl

type TileProps = { Start: int }

type Tile = { Taps: Signal<int> }

/// Shows its tap count, which starts at the props' `Start`; `#tap` adds one to it.
let tile: Component<TileProps> =
    Component.template
        (fun _ (props: TileProps) -> { Taps = Api.createSignal props.Start })
        (div () {
            span (span.id "taps") { fun (t: Tile) -> "Taps: " + string t.Taps.Value }
            button (button.id "tap", button.onClick (fun (t: Tile) _ -> t.Taps.Value <- t.Taps.Value + 1)) { "+" }
        })
