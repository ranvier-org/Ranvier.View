/// A private component over a private props record: its props file reaches both through `Reflected`.
module PreviewLib.Secret

open Ranvier.View
open Ranvier.View.Dsl

type private SecretProps = { Word: string }

/// Shows "Secret: <word>", with "whisper" for an empty word.
let private secret: Component<SecretProps> =
    Component.template
        (fun _ (props: SecretProps) -> props)
        (div () {
            span (span.id "secret") {
                fun (p: SecretProps) ->
                    "Secret: "
                    + (if p.Word = "" then "whisper" else p.Word)
            }
        })
