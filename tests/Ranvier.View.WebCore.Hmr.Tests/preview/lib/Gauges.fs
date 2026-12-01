/// A type beside a module of its name: the module compiles as `GaugeModule`, the name its components' keys carry.
module PreviewLib.Gauges

open Ranvier
open Ranvier.View
open Ranvier.View.Dsl

type GaugeProps = { Start: int }

type Gauge = { Caption: string; Level: Signal<int> }

module Gauge =
    /// Shows its level, which starts at the props' `Start`; `#up` raises it.
    let gauge: Component<GaugeProps> =
        Component.template
            (fun _ (props: GaugeProps) ->
                {
                    Caption = "Gauge"
                    Level = Api.createSignal props.Start
                })
            (div () {
                span (span.id "level") { fun (g: Gauge) -> "Level: " + string g.Level.Value }
                button (button.id "up", button.onClick (fun (g: Gauge) _ -> g.Level.Value <- g.Level.Value + 1)) { "+" }
            })

    /// A gauge that shows `caption` ("Gauge" for an empty one) above its level; `#up` raises the level.
    let dial (caption: string) : Component<GaugeProps> =
        Component.template
            (fun _ (props: GaugeProps) ->
                {
                    Caption = (if caption = "" then "Gauge" else caption)
                    Level = Api.createSignal props.Start
                })
            (div () {
                h2 (h2.id "caption") { fun (g: Gauge) -> g.Caption }
                span (span.id "level") { fun (g: Gauge) -> "Level: " + string g.Level.Value }
                button (button.id "up", button.onClick (fun (g: Gauge) _ -> g.Level.Value <- g.Level.Value + 1)) { "+" }
            })
