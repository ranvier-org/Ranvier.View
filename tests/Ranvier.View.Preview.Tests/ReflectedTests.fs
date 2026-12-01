module Ranvier.View.Preview.Tests.ReflectedTests

open System
open System.Reflection
open System.Reflection.Emit
open Expecto
open Ranvier
open Ranvier.View
open Ranvier.View.Template
open Ranvier.View.Dsl
open Ranvier.View.Preview

module Fixtures =
    type Props = { Name: string; Count: int }

    type private Shape =
        | Dot
        | Box of width: int * label: string

    type Card =
        {
            Held: Props
        }

        static member Create(_: Setup, props: Props) =
            { Held = props }

        static member View: TemplateView<_> =
            div () { text (fun (c: Card) -> sprintf "%s:%d" c.Held.Name c.Held.Count) }

    let private card = Component.ofMembers<Card, Props>()

    let private greet (name: string) (times: int) =
        String.replicate times name

    let private shapeLabel (shape: Shape) =
        match shape with
        | Dot -> "dot"
        | Box (w, label) -> sprintf "%s/%d" label w

module internal Hidden =
    type HProps = { Label: string }

    let mutable created = 0

    type HCard =
        {
            Held: HProps
        }

        static member Create(_: Setup, props: HProps) =
            created <- created + 1
            { Held = props }

        static member View: TemplateView<_> = div () { text (fun (c: HCard) -> c.Held.Label) }

    type HPill(_setup: Setup, props: HProps) =
        member _.Label = props.Label

        static member View: TemplateView<_> = span () { text (fun (p: HPill) -> p.Label) }

[<Literal>]
let private Hid = "Ranvier.View.Preview.Tests.ReflectedTests.Hidden"

[<Literal>]
let private Fx = "Ranvier.View.Preview.Tests.ReflectedTests.Fixtures"

[<Sealed; AbstractClass>]
type private Mount<'props> =
    static member Html(definition: TemplateComponent, props: obj) : string =
        Server.render Server.Options.defaults (definition :?> Component<'props>) (unbox<'props> props)

let private html (definition: TemplateComponent) (props: obj) =
    let propsType = definition.GetType().GetGenericArguments().[0]
    let mount = typedefof<Mount<_>>.MakeGenericType propsType

    mount
        .GetMethod(
            "Html",
            BindingFlags.Static
            ||| BindingFlags.Public
            ||| BindingFlags.NonPublic
        )
        .Invoke(null, [| box definition; props |])
    :?> string

let private props (name: string) (count: int) =
    Reflected.record (Fx + ".Props") [| box name; box count |]

let private dynamicTypes (assemblyName: string) (typeNames: string list) =
    let assembly =
        AssemblyBuilder.DefineDynamicAssembly (AssemblyName assemblyName, AssemblyBuilderAccess.Run)

    let module' = assembly.DefineDynamicModule assemblyName

    [
        for typeName in typeNames -> module'.DefineType(typeName, TypeAttributes.Public).CreateType()
    ]

let private dynamicType assemblyName typeName =
    List.head (dynamicTypes assemblyName [ typeName ])

[<Tests>]
let tests =
    // One test replaces the global resolver, so the list runs in sequence.
    testSequenced
    <| testList
        "reflected"
        [
            testCase "value reads a private component and mounts it" (fun () ->
                let card = Reflected.value Fx "card"
                Expect.isTrue (card :? TemplateComponent) "a TemplateComponent"
                let text = html (card :?> TemplateComponent) (props "ada" 3)
                Expect.stringContains text "ada:3" "the props reached the view")

            testCase "record builds a private record from its fields" (fun () ->
                let p = props "ada" 3
                Expect.equal (p.GetType().Name) "Props" "the type"

                Expect.equal
                    (Microsoft.FSharp.Reflection.FSharpValue.GetRecordFields (p, BindingFlags.Public ||| BindingFlags.NonPublic))
                    [| box "ada"; box 3 |]
                    "the fields")

            testCase "union builds a private case with and without fields" (fun () ->
                let box' = Reflected.union (Fx + ".Shape") "Box" [| box 4; box "wide" |]
                let dot = Reflected.union (Fx + ".Shape") "Dot" [||]
                Expect.equal (Reflected.call Fx "shapeLabel" [| box' |] :?> string) "wide/4" "Box"
                Expect.equal (Reflected.call Fx "shapeLabel" [| dot |] :?> string) "dot" "Dot")

            testCase "union refuses an unknown case" (fun () ->
                Expect.throws
                    (fun () ->
                        Reflected.union (Fx + ".Shape") "Circle" [||]
                        |> ignore)
                    "no such case")

            testCase "call runs a private module function" (fun () ->
                Expect.equal (Reflected.call Fx "greet" [| box "ab"; box 2 |] :?> string) "abab" "greet")

            testCase "call raises the function's own exception" (fun () ->
                Expect.throwsT<ArgumentException>
                    (fun () ->
                        Reflected.call Fx "greet" [| box "ab"; box -1 |]
                        |> ignore)
                    "not a TargetInvocationException")

            testCase "an unknown type names the type" (fun () ->
                try
                    Reflected.value "No.Such.Type" "x" |> ignore
                    failwith "expected InvalidOperationException"
                with :? InvalidOperationException as e ->
                    Expect.stringContains e.Message "No.Such.Type" "the message names it")

            testCase "ofMembers mounts a non-public record and runs Create once per mount" (fun () ->
                let before = Reflected.value Hid "created" :?> int
                let definition = Reflected.ofMembers (Hid + ".HCard")
                Expect.equal (Reflected.value Hid "created" :?> int) before "defining does not create"
                let text = html definition (Reflected.record (Hid + ".HProps") [| box "ada" |])
                Expect.stringContains text "ada" "the view"
                Expect.equal (Reflected.value Hid "created" :?> int) (before + 1) "Create ran once")

            testCase "ofClass mounts a non-public class through its constructor" (fun () ->
                let definition = Reflected.ofClass (Hid + ".HPill")
                let text = html definition (Reflected.record (Hid + ".HProps") [| box "bob" |])
                Expect.stringContains text "bob" "the view")

            testCase "signal creates a signal of the named type" (fun () ->
                use graph = new Graph ()

                let made =
                    graph.Run (fun () -> createRoot (fun _ -> Reflected.signal "System.Int32" (box 7)))

                match made with
                | :? Signal<int> as s -> Expect.equal s.Value 7 "initial"
                | other -> failwithf "expected Signal<int>, got %A" other)

            testCase "normalizeTypeName strips the FSI prefix, the shadow suffix and nesting" (fun () ->
                for input, expected in
                    [
                        "FSI_0004.Foo+Bar", "Foo.Bar"
                        "Foo__hmr3.Bar", "Foo.Bar"
                        "FSI_0004.Foo__hmr12+Bar", "Foo.Bar"
                        "Foo.Bar", "Foo.Bar"
                        "FSI_0004", "FSI_0004"
                    ] do
                    Expect.equal (Reflected.normalizeTypeName input) expected input)

            testCase "the default resolver prefers the newest assembly's type" (fun () ->
                let id = Guid.NewGuid().ToString "N"
                let plain = dynamicType ("Plain" + id) ("N" + id + ".M.T")
                let shadow = dynamicType ("Shadow" + id) ("FSI_0002.N" + id + ".M.T")
                Expect.equal (Reflected.resolver ("N" + id + ".M.T")) shadow "FSI_0002 copy wins"
                Expect.notEqual (Reflected.resolver ("N" + id + ".M.T")) plain "not the older one"
                Expect.equal (Reflected.resolver ("FSI_0009.N" + id + ".M.T")) shadow "a prefixed request normalises too")

            testCase "the default resolver ranks a higher interaction above a newer assembly" (fun () ->
                let id = Guid.NewGuid().ToString "N"
                let n = "N" + id + ".M.T"
                let high = dynamicType ("High" + id) ("FSI_0003." + n)

                dynamicType ("Low" + id) ("FSI_0002." + n)
                |> ignore

                Expect.equal (Reflected.resolver n) high "FSI_0003 in the older assembly")

            testCase "the default resolver ranks an interaction above a compiled type loaded later" (fun () ->
                let id = Guid.NewGuid().ToString "N"
                let n = "N" + id + ".M.T"
                let fsi = dynamicType ("Fsi" + id) ("FSI_0002." + n)
                dynamicType ("Compiled" + id) n |> ignore
                Expect.equal (Reflected.resolver n) fsi "the FSI type")

            testCase "the default resolver ranks interactions within one assembly" (fun () ->
                let id = Guid.NewGuid().ToString "N"
                let n = "N" + id + ".M.T"

                match dynamicTypes ("One" + id) [ "FSI_0003." + n; "FSI_0002." + n ] with
                | [ high; _ ] -> Expect.equal (Reflected.resolver n) high "FSI_0003"
                | _ -> failwith "unreachable")

            testCase "the default resolver ranks a higher shadow above a lower one at the same interaction" (fun () ->
                let id = Guid.NewGuid().ToString "N"

                match dynamicTypes ("Shadows" + id) [ "FSI_0002.N" + id + "__hmr2.T"; "FSI_0002.N" + id + "__hmr1.T" ] with
                | [ high; _ ] -> Expect.equal (Reflected.resolver ("N" + id + ".T")) high "__hmr2"
                | _ -> failwith "unreachable")

            testCase "a replaced resolver is used" (fun () ->
                let old = Reflected.resolver

                try
                    Reflected.resolver <- fun _ -> typeof<Version>
                    Expect.equal (Reflected.call "anything" "Parse" [| box "1.2" |] :?> Version) (System.Version (1, 2)) "custom"
                finally
                    Reflected.resolver <- old)
        ]
