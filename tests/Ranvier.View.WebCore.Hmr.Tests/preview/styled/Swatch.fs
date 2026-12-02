/// A `Component.template` value whose template applies a class, as a `styles { }` application does.
module PreviewStyled.Swatch

open Ranvier.View
open Ranvier.View.Dsl
open Ranvier.Css
open Ranvier.Css.View

type SwatchProps = { Label: string }

/// The class of the swatch's text, named by a hash of its declarations.
let fill = Style.create [ "color", "rgb(47, 111, 223)" ]

/// Shows "<label>" in the colour of `fill`, with "Swatch" for an empty label.
let swatch: Component<SwatchProps> =
    Component.template
        (fun _ (props: SwatchProps) -> props)
        (div () {
            span (span.id "swatch", CssView.className fill) { fun (p: SwatchProps) -> if p.Label = "" then "Swatch" else p.Label }

            span (span.id "caption") { "Plain" }
        })
