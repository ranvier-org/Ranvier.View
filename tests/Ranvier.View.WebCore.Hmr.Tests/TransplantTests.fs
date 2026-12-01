module Ranvier.View.WebCore.Hmr.Tests.TransplantTests

open Expecto
open Ranvier
open Ranvier.View.WebCore.Hmr

type Counter() =
    let count = Api.createSignal 0
    member _.Count = count

type CapturedCounter() =
    let count = Api.createSignal 0
    let bump = fun () -> count.Value <- count.Value + 1
    member _.Count = count
    member _.Bump() = bump ()

type OldShape() =
    let count = Api.createSignal 0
    member _.Count = count

type NewShape() =
    let count = Api.createSignal "x"
    member _.Count = count

type PropertyHolder() =
    member val Total = Api.createSignal 0 with get, set

type ThrowingGetter() =
    let other = Api.createSignal 0
    member _.Other = other
    member _.Broken: Signal<int> = failwith "getter threw"

/// Two types whose signal field carries the suffix F# gives a captured `let`: `count@12` here, `count@15` after an edit.
let private suffixedType (suffix: int) =
    let asm =
        System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly (
            System.Reflection.AssemblyName $"Suffixed{suffix}",
            System.Reflection.Emit.AssemblyBuilderAccess.Run
        )

    let tb =
        asm.DefineDynamicModule("m").DefineType("Suffixed", System.Reflection.TypeAttributes.Public)

    tb.DefineField ($"count@{suffix}", typeof<Signal<int>>, System.Reflection.FieldAttributes.Private)
    |> ignore

    tb.DefineDefaultConstructor System.Reflection.MethodAttributes.Public
    |> ignore

    tb.CreateType ()

type Rec = { Count: Signal<int>; Label: string }

let private inGraph (body: unit -> unit) () =
    use graph = new Graph ()
    use _ = graph.Activate ()
    body ()

[<Tests>]
let tests =
    testList
        "Transplant"
        [
            testCase "a class's let-bound signal is copied into the fresh instance"
            <| inGraph (fun () ->
                let o, f = Counter (), Counter ()
                o.Count.Value <- 7
                let outcome = Transplant.Outcome.Create ()
                Transplant.copyInto outcome o f
                Expect.equal f.Count.Value 7 "value carried"
                Expect.equal outcome.Copied 1 "one signal copied"
                Expect.isEmpty outcome.Skipped "nothing skipped")

            testCase "fields named count@12 and count@15 pair by the name without the suffix"
            <| inGraph (fun () ->
                let ot, nt = suffixedType 12, suffixedType 15

                let field (ty: System.Type) =
                    ty.GetField (
                        $"count@{(if ty = ot then 12 else 15)}",
                        System.Reflection.BindingFlags.Instance
                        ||| System.Reflection.BindingFlags.NonPublic
                    )

                let o, f = System.Activator.CreateInstance ot, System.Activator.CreateInstance nt
                let os, fs = Api.createSignal 9, Api.createSignal 0
                (field ot).SetValue(o, os)
                (field nt).SetValue(f, fs)
                let outcome = Transplant.Outcome.Create ()
                Transplant.copyInto outcome o f
                Expect.equal fs.Value 9 "value carried"
                Expect.equal outcome.Copied 1 "one signal copied")

            testCase "a captured let-bound signal is copied"
            <| inGraph (fun () ->
                let o, f = CapturedCounter (), CapturedCounter ()
                o.Bump ()
                o.Bump ()
                let outcome = Transplant.Outcome.Create ()
                Transplant.copyInto outcome o f
                Expect.equal f.Count.Value 2 "value carried"
                Expect.equal outcome.Copied 1 "one signal copied")

            testCase "a signal held in an auto property is copied once"
            <| inGraph (fun () ->
                let o, f = PropertyHolder (), PropertyHolder ()
                o.Total.Value <- 3
                let outcome = Transplant.Outcome.Create ()
                Transplant.copyInto outcome o f
                Expect.equal f.Total.Value 3 "value carried"
                Expect.equal outcome.Copied 1 "backing field and property are one signal")

            testCase "a getter that throws is skipped and the other signals still copy"
            <| inGraph (fun () ->
                let o, f = ThrowingGetter (), ThrowingGetter ()
                o.Other.Value <- 6
                let outcome = Transplant.Outcome.Create ()
                Transplant.copyInto outcome o f
                Expect.equal f.Other.Value 6 "other signal copied"
                Expect.equal outcome.Copied 1 "only the readable one"
                Expect.contains outcome.Skipped "ThrowingGetter.Broken" "the getter is reported")

            testCase "records behave as before"
            <| inGraph (fun () ->
                let o =
                    {
                        Count = Api.createSignal 5
                        Label = "a"
                    }

                let f =
                    {
                        Count = Api.createSignal 0
                        Label = "b"
                    }

                let outcome = Transplant.Outcome.Create ()
                Transplant.copyInto outcome o f
                Expect.equal f.Count.Value 5 "value carried"
                Expect.equal f.Label "b" "non-signal fields untouched"
                Expect.equal outcome.Copied 1 "one signal copied")

            testCase "a field whose type changed is skipped, and the rest still copies"
            <| inGraph (fun () ->
                let o, f = OldShape (), NewShape ()
                o.Count.Value <- 4
                let outcome = Transplant.Outcome.Create ()
                Transplant.copyInto outcome o f
                Expect.equal f.Count.Value "x" "fresh value kept"
                Expect.equal outcome.Copied 0 "nothing copied"
                Expect.isNonEmpty outcome.Skipped "the field is reported"
                Expect.stringContains outcome.Skipped[0] "count" "names the field")

            testCase "a name present on one side only is skipped silently"
            <| inGraph (fun () ->
                let outcome = Transplant.Outcome.Create ()
                Transplant.copyInto outcome (Counter ()) (PropertyHolder ())
                Expect.equal outcome.Copied 0 "nothing copied"
                Expect.isEmpty outcome.Skipped "no report")
        ]
