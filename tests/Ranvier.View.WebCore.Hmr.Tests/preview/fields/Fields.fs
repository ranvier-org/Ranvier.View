/// Controls at fixed places, in CSS pixels, for the input the panel passes to the page.
module PreviewFields.Fields

open Ranvier
open Ranvier.View
open Ranvier.View.Dsl

type FieldsProps =
    {
        Count: Signal<int>
        Text: Signal<string>
    }

/// `#inc`, 60 by 30 at 10,10 with a pointer cursor, shows the count and adds one to it, and its background alternates
/// with the count. `#field`, 200 by 24 at 10,50, writes its value to the text. `#list`, 120 by 60 at 10,90, scrolls a
/// gradient 600 high.
let fields: Component<FieldsProps> =
    Component.template
        (fun _ (props: FieldsProps) -> props)
        (div () {
            button (
                button.id "inc",
                button.attribute (
                    "style",
                    fun (p: FieldsProps) ->
                        Some (
                            "position:absolute;left:10px;top:10px;width:60px;height:30px;margin:0;cursor:pointer;background:"
                            + (if p.Count.Value % 2 = 0 then "#dddddd" else "#88bbff")
                        )
                ),
                button.onClick (fun (p: FieldsProps) _ -> p.Count.Value <- p.Count.Value + 1)
            ) {
                fun (p: FieldsProps) -> string p.Count.Value
            }

            input (
                input.id "field",
                input.attribute ("style", "position:absolute;left:10px;top:50px;width:200px;height:24px;margin:0;box-sizing:border-box"),
                input.onInput (fun (p: FieldsProps) (event: Dom.Event) -> p.Text.Value <- (event.currentTarget :?> Dom.HTMLInputElement).value)
            )

            div (div.id "list", div.attribute ("style", "position:absolute;left:10px;top:90px;width:120px;height:60px;overflow:auto")) {
                div (div.attribute ("style", "height:600px;background:linear-gradient(#ff0000,#0000ff)")) { }
            }
        })
