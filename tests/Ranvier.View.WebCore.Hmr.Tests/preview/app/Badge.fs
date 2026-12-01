/// The one component of the app.
module PreviewApp.Badge

open Ranvier.View
open Ranvier.View.Dsl

type BadgeProps = { Text: string }

/// Shows "Badge: <text>".
let badge: Component<BadgeProps> =
    Component.template (fun _ (props: BadgeProps) -> props) (div () { span (span.id "badge") { fun (p: BadgeProps) -> "Badge: " + p.Text } })
