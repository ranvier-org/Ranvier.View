/// <summary>The knob and session checks that run on .NET through SessionTests and under Node through Fable.</summary>
module Ranvier.View.Preview.Tests.SessionChecks

open Ranvier
open Ranvier.View.Preview

let private expect (condition: bool) (message: string) =
    if not condition then
        failwith message

let private expectEqual (actual: 'a) (expected: 'a) (what: string) =
    if actual <> expected then
        failwithf "%s: expected %A, got %A" what expected actual

let private roundTrip (knob: Knob<'T>) (value: 'T) =
    match knob.Codec.Decode (knob.Codec.Encode value) with
    | Result.Ok back -> expectEqual back value ("round trip of " + knob.Codec.Encode value)
    | Result.Error reason -> failwith reason

let private decodes (knob: Knob<'T>) (text: string) (expected: 'T) =
    match knob.Codec.Decode text with
    | Result.Ok value -> expectEqual value expected ("decode of " + text)
    | Result.Error reason -> failwith reason

let private rejects (knob: Knob<'T>) (text: string) =
    match knob.Codec.Decode text with
    | Result.Ok value -> failwithf "%s decoded as %A" text value
    | Result.Error _ -> ()

let private dummy (key: string) (build: PreviewContext -> unit) : Preview =
    Preview.create key (fun context ->
        build context
        Unchecked.defaultof<PreviewView>)

let private withSession (body: Graph -> PreviewSession -> unit) =
    use graph = new Graph ()
    let session = new PreviewSession (graph)

    try
        body graph session
    finally
        (session :> System.IDisposable).Dispose()

let private find (session: PreviewSession) (path: string) =
    session.Knobs
    |> Array.find (fun k -> k.path = path)

let private expectRejected (result: SetResult) =
    match result with
    | Rejected _ -> ()
    | other -> failwithf "expected Rejected, got %A" other

let cases: (string * (unit -> unit)) list =
    [
        "two runs give the same signal",
        fun () ->
            withSession (fun _ session ->
                let seen = ResizeArray<Signal<int>>()
                let preview = dummy "k" (fun p -> seen.Add (p.Signal ("count", Knob.int, 0)))
                session.Run preview |> ignore
                session.Run preview |> ignore

                expect
                    (seen.Count = 2
                     && obj.ReferenceEquals (seen.[0], seen.[1]))
                    "the signal was created twice")

        "set writes a signal knob",
        fun () ->
            withSession (fun _ session ->
                let seen = ResizeArray<Signal<int>>()

                session.Run (dummy "k" (fun p -> seen.Add (p.Signal ("count", Knob.int, 0))))
                |> ignore

                expectEqual (session.Set ("count", "5")) Written "Set"
                expectEqual seen.[0].Value 5 "signal"
                expectEqual (find session "count").value "5" "knob value")

        "set on a value knob rebuilds with the new value",
        fun () ->
            withSession (fun _ session ->
                let seen = ResizeArray<string>()
                let preview = dummy "k" (fun p -> seen.Add (p.Value ("label", Knob.string, "a")))
                session.Run preview |> ignore
                expectEqual (session.Set ("label", "\"x\"")) Rebuild "Set"
                session.Run preview |> ignore
                expectEqual (List.ofSeq seen) [ "a"; "x" ] "values seen")

        "a value knob lists its new value as soon as it is set",
        fun () ->
            withSession (fun _ session ->
                let preview = dummy "k" (fun p -> p.Value ("label", Knob.string, "a") |> ignore)
                session.Run preview |> ignore
                expectEqual (session.Set ("label", "\"b\"")) Rebuild "Set"
                expectEqual (find session "label").value "\"b\"" "listed value before the next run")

        "set rejects text of the wrong kind and unknown paths",
        fun () ->
            withSession (fun _ session ->
                session.Run (dummy "k" (fun p -> p.Signal ("count", Knob.int, 0) |> ignore))
                |> ignore

                expectRejected (session.Set ("count", "\"x\""))
                expectRejected (session.Set ("nothing", "1")))

        "restore skips a rejected pair and applies the others",
        fun () ->
            withSession (fun _ session ->
                let counts = ResizeArray<Signal<int>>()
                let labels = ResizeArray<string>()

                let preview =
                    dummy "k" (fun p ->
                        counts.Add (p.Signal ("count", Knob.int, 3))
                        labels.Add (p.Value ("label", Knob.string, "a")))

                session.Run preview |> ignore
                session.Restore [| "count", "\"x\""; "label", "\"y\"" |]
                session.Run preview |> ignore
                expectEqual counts.[0].Value 3 "count"
                expectEqual labels.[1] "y" "label")

        "a restore before the first run starts the knob from its value",
        fun () ->
            withSession (fun _ session ->
                let counts = ResizeArray<Signal<int>>()
                let labels = ResizeArray<string>()
                session.Restore [| "count", "5"; "label", "\"z\"" |]

                session.Run (
                    dummy "k" (fun p ->
                        counts.Add (p.Signal ("count", Knob.int, 0))
                        labels.Add (p.Value ("label", Knob.string, "a")))
                )
                |> ignore

                expectEqual counts.[0].Value 5 "count"
                expectEqual labels.[0] "z" "label"

                // A value knob keeps the restored value over later runs.
                session.Run (dummy "k" (fun p -> labels.Add (p.Value ("label", Knob.string, "a"))))
                |> ignore

                expectEqual labels.[1] "z" "label after a second run")

        "a restore before the first run that does not decode falls back to the initial value",
        fun () ->
            withSession (fun _ session ->
                let counts = ResizeArray<Signal<int>>()
                session.Restore [| "count", "\"x\"" |]

                session.Run (dummy "k" (fun p -> counts.Add (p.Signal ("count", Knob.int, 2))))
                |> ignore

                expectEqual counts.[0].Value 2 "count"

                // The pending value is dropped, not retried.
                session.Reset ()

                session.Run (dummy "k" (fun p -> counts.Add (p.Signal ("count", Knob.int, 2))))
                |> ignore

                expectEqual counts.[1].Value 2 "count after a reset")

        "reset clears the restores kept for later runs",
        fun () ->
            withSession (fun _ session ->
                let counts = ResizeArray<Signal<int>>()
                session.Restore [| "count", "5" |]
                session.Reset ()

                session.Run (dummy "k" (fun p -> counts.Add (p.Signal ("count", Knob.int, 1))))
                |> ignore

                expectEqual counts.[0].Value 1 "count")

        "a run drops the knobs it did not register",
        fun () ->
            withSession (fun _ session ->
                session.Run (
                    dummy "k" (fun p ->
                        p.Signal ("a", Knob.int, 1) |> ignore
                        p.Value ("b", Knob.int, 2) |> ignore)
                )
                |> ignore

                expectEqual (session.Knobs |> Array.map (fun k -> k.path)) [| "a"; "b" |] "first run"

                session.Run (dummy "k" (fun p -> p.Signal ("a", Knob.int, 1) |> ignore))
                |> ignore

                expectEqual (session.Knobs |> Array.map (fun k -> k.path)) [| "a" |] "second run"
                expectRejected (session.Set ("b", "3")))

        "a refreshed signal knob decodes with its new choices",
        fun () ->
            withSession (fun _ session ->
                session.Run (
                    dummy "k" (fun p ->
                        p.Signal ("pick", Knob.cases [| "a" |], "a")
                        |> ignore)
                )
                |> ignore

                expectRejected (session.Set ("pick", "\"b\""))

                session.Run (
                    dummy "k" (fun p ->
                        p.Signal ("pick", Knob.cases [| "a"; "b" |], "a")
                        |> ignore)
                )
                |> ignore

                expectEqual (session.Set ("pick", "\"b\"")) Written "Set after the choices grew"
                expectEqual (find session "pick").value "\"b\"" "value")

        "a run disposes what the previous run built",
        fun () ->
            withSession (fun graph session ->
                let signals = ResizeArray<Signal<int>>()
                let runs = [| 0; 0 |]
                let builds = ref 0

                let preview =
                    dummy "k" (fun p ->
                        let signal = p.Signal ("count", Knob.int, 0)
                        signals.Add signal
                        let index = builds.Value
                        builds.Value <- index + 1

                        createEffect (fun () ->
                            signal.Value |> ignore
                            runs.[index] <- runs.[index] + 1))

                session.Run preview |> ignore
                session.Run preview |> ignore
                expect (obj.ReferenceEquals (signals.[0], signals.[1])) "the signal changed"
                let before = Array.copy runs
                graph.Run (fun () -> signals.[0].Value <- 7)
                graph.Run (fun () -> flush ())
                expectEqual runs.[0] before.[0] "the first build's effect ran again"
                expect (runs.[1] > before.[1]) "the second build's effect did not run")

        "a staged run keeps the previous run until it is committed",
        fun () ->
            withSession (fun graph session ->
                let signals = ResizeArray<Signal<int>>()
                let runs = [| 0; 0 |]
                let builds = ref 0

                let preview =
                    dummy "k" (fun p ->
                        let signal = p.Signal ("count", Knob.int, 0)
                        signals.Add signal
                        let index = builds.Value
                        builds.Value <- index + 1

                        createEffect (fun () ->
                            signal.Value |> ignore
                            runs.[index] <- runs.[index] + 1))

                let write (value: int) =
                    graph.Run (fun () -> signals.[0].Value <- value)
                    graph.Run (fun () -> flush ())

                session.Stage preview |> ignore
                expect (not (session.Rollback ())) "the first run had a run before it"
                session.Commit ()
                session.Stage preview |> ignore
                let staged = Array.copy runs
                write 7
                expect (runs.[0] > staged.[0]) "the previous run's effect was disposed before the commit"
                expect (runs.[1] > staged.[1]) "the staged run's effect did not run"

                session.Commit ()
                let committed = Array.copy runs
                write 8
                expectEqual runs.[0] committed.[0] "the previous run's effect ran after the commit"
                expect (runs.[1] > committed.[1]) "the committed run's effect did not run"

                // A commit with no staged run leaves the current run.
                session.Commit ()
                let again = runs.[1]
                write 9
                expect (runs.[1] > again) "a second commit disposed the current run")

        "a rollback disposes the staged run and brings back the previous one, with its stylesheets",
        fun () ->
            withSession (fun graph session ->
                let signals = ResizeArray<Signal<int>>()
                let runs = [| 0; 0; 0 |]
                let builds = ref 0

                let preview =
                    dummy "k" (fun p ->
                        let signal = p.Signal ("count", Knob.int, 0)
                        signals.Add signal
                        let index = builds.Value
                        builds.Value <- index + 1
                        p.Stylesheet ((if index = 0 then "First.sheet" else "Second.sheet"), (fun () -> ""))

                        createEffect (fun () ->
                            signal.Value |> ignore
                            runs.[index] <- runs.[index] + 1))

                let write (value: int) =
                    graph.Run (fun () -> signals.[0].Value <- value)
                    graph.Run (fun () -> flush ())

                session.Run preview |> ignore
                session.Stage preview |> ignore
                expectEqual (session.Stylesheets |> Array.map fst) [| "Second.sheet" |] "the staged run's stylesheets"

                expect (session.Rollback ()) "the rollback found no run to bring back"
                expectEqual (session.Stylesheets |> Array.map fst) [| "First.sheet" |] "the previous run's stylesheets"
                expect (not (session.Rollback ())) "a second rollback had a run to bring back"
                let before = Array.copy runs
                write 7
                expect (runs.[0] > before.[0]) "the previous run's effect was disposed"
                expectEqual runs.[1] before.[1] "the staged run's effect ran after the rollback"

                // The run brought back is the current one: the next run disposes it.
                session.Run preview |> ignore
                let after = runs.[0]
                write 8
                expectEqual runs.[0] after "the run brought back outlived the next run")

        "a build that throws keeps the previous run",
        fun () ->
            withSession (fun graph session ->
                let seen = ResizeArray<Signal<int>>()
                let runs = [| 0 |]

                session.Run (
                    dummy "k" (fun p ->
                        let signal = p.Signal ("count", Knob.int, 0)
                        seen.Add signal

                        createEffect (fun () ->
                            signal.Value |> ignore
                            runs.[0] <- runs.[0] + 1))
                )
                |> ignore

                let failed =
                    try
                        session.Run (dummy "k" (fun _ -> failwith "boom"))
                        |> ignore

                        false
                    with _ ->
                        true

                expect failed "the build did not throw"
                let before = runs.[0]
                graph.Run (fun () -> seen.[0].Value <- 3)
                graph.Run (fun () -> flush ())
                expect (runs.[0] > before) "the previous run's effect was disposed")

        "a reset run holds the knobs of the run before until the commit, and a rollback brings them back",
        fun () ->
            withSession (fun graph session ->
                let counts = ResizeArray<Signal<int>>()

                let preview =
                    dummy "k" (fun p ->
                        counts.Add (p.Signal ("count", Knob.int, 0))
                        p.Value ("label", Knob.string, "a") |> ignore)

                session.Run preview |> ignore
                graph.Run (fun () -> counts.[0].Value <- 5)
                graph.Run (fun () -> flush ())
                session.Set ("label", "\"b\"") |> ignore
                session.Restore [| "later", "1" |]

                session.StageReset preview |> ignore
                expectEqual (find session "count").value "0" "the reset run's count"
                expectEqual (find session "label").value "\"a\"" "the reset run's label"
                expect (not (obj.ReferenceEquals (counts.[1], counts.[0]))) "the reset run made its own signal"

                expect (session.Rollback ()) "the rollback found the run before"
                expectEqual (find session "count").value "5" "the count brought back"
                expectEqual (find session "label").value "\"b\"" "the label brought back"
                session.Run preview |> ignore
                expect (obj.ReferenceEquals (counts.[2], counts.[0])) "the next run takes the signal brought back"

                // A build that throws leaves the knobs as they were.
                let failed =
                    try
                        session.StageReset (dummy "k" (fun _ -> failwith "boom"))
                        |> ignore

                        false
                    with _ ->
                        true

                expect failed "the build did not throw"
                expectEqual (find session "count").value "5" "the count after a reset whose build threw"
                expectEqual (find session "label").value "\"b\"" "the label after a reset whose build threw"

                // A commit drops the knobs of the run before.
                session.StageReset preview |> ignore
                session.Commit ()
                expectEqual (find session "count").value "0" "the count after the commit"
                expectEqual (find session "label").value "\"a\"" "the label after the commit"
                session.Run preview |> ignore
                expect (obj.ReferenceEquals (counts.[4], counts.[3])) "the committed reset run keeps its signal")

        "a path whose type changed is created again from the new initial value",
        fun () ->
            withSession (fun _ session ->
                let ints = ResizeArray<Signal<int>>()
                let strings = ResizeArray<Signal<string>>()

                session.Run (dummy "k" (fun p -> ints.Add (p.Signal ("count", Knob.int, 1))))
                |> ignore

                session.Set ("count", "9") |> ignore

                session.Run (dummy "k" (fun p -> strings.Add (p.Signal ("count", Knob.string, "fresh"))))
                |> ignore

                expectEqual strings.[0].Value "fresh" "new signal"
                expectEqual (find session "count").kind "string" "kind"
                expectEqual session.Knobs.Length 1 "knob count")

        "log drains as text",
        fun () ->
            withSession (fun _ session ->
                session.Run (dummy "k" (fun p -> p.Log ("onIncrement", [| box 1 |])))
                |> ignore

                let drained = session.DrainLog ()
                expectEqual drained.Length 1 "entries"
                expectEqual drained.[0].path "onIncrement" "path"
                expectEqual drained.[0].args [| "1" |] "args"
                expectEqual (session.DrainLog ()).Length 0 "second drain")

        "a direct write fires KnobChanged and Set does not",
        fun () ->
            withSession (fun graph session ->
                let seen = ResizeArray<Signal<int>>()
                let fired = ResizeArray<string * string>()
                session.KnobChanged.Add fired.Add

                session.Run (dummy "k" (fun p -> seen.Add (p.Signal ("count", Knob.int, 0))))
                |> ignore

                session.Set ("count", "4") |> ignore
                expectEqual fired.Count 0 "fired after Set"
                graph.Run (fun () -> seen.[0].Value <- 7)
                graph.Run (fun () -> flush ())
                expectEqual (List.ofSeq fired) [ ("count", "7") ] "fired after a direct write")

        "stylesheets keep their registration order",
        fun () ->
            withSession (fun _ session ->
                session.Run (
                    dummy "k" (fun p ->
                        p.Stylesheet ("a", fun () -> "1")
                        p.Stylesheet ("b", fun () -> "2")
                        p.Stylesheet ("a", fun () -> "3"))
                )
                |> ignore

                expectEqual
                    (session.Stylesheets
                     |> Array.map (fun (n, css) -> n, css ()))
                    [| "a", "3"; "b", "2" |]
                    "sheets")

        "a run lists only the stylesheets it registered",
        fun () ->
            withSession (fun _ session ->
                session.Run (
                    dummy "k" (fun p ->
                        p.Stylesheet ("a", fun () -> "1")
                        p.Stylesheet ("b", fun () -> "2"))
                )
                |> ignore

                session.Run (dummy "k" (fun p -> p.Stylesheet ("a", fun () -> "1")))
                |> ignore

                expectEqual
                    (session.Stylesheets
                     |> Array.map (fun (n, css) -> n, css ()))
                    [| "a", "1" |]
                    "sheets")

        "a run calls the function it registered for a stylesheet",
        fun () ->
            withSession (fun _ session ->
                session.Run (dummy "k" (fun p -> p.Stylesheet ("a", fun () -> "old")))
                |> ignore

                session.Run (dummy "k" (fun p -> p.Stylesheet ("a", fun () -> "new")))
                |> ignore

                expectEqual
                    (session.Stylesheets
                     |> Array.map (fun (n, css) -> n, css ()))
                    [| "a", "new" |]
                    "sheets")

        "a build that throws keeps the previous stylesheets",
        fun () ->
            withSession (fun _ session ->
                session.Run (
                    dummy "k" (fun p ->
                        p.Stylesheet ("a", fun () -> "1")
                        p.Stylesheet ("b", fun () -> "2"))
                )
                |> ignore

                let failed =
                    try
                        session.Run (
                            dummy "k" (fun p ->
                                p.Stylesheet ("c", fun () -> "3")
                                failwith "boom")
                        )
                        |> ignore

                        false
                    with _ ->
                        true

                expect failed "the build did not throw"

                expectEqual
                    (session.Stylesheets
                     |> Array.map (fun (n, css) -> n, css ()))
                    [| "a", "1"; "b", "2" |]
                    "sheets")

        "knobs report kind, item and choices",
        fun () ->
            withSession (fun _ session ->
                session.Run (
                    dummy "k" (fun p ->
                        p.Value ("opt", Knob.option Knob.int, None)
                        |> ignore

                        p.Value ("pick", Knob.cases [| "a"; "b" |], "a")
                        |> ignore

                        p.Value ("ro", Knob.readOnly<int>(), 1) |> ignore)
                )
                |> ignore

                let opt = find session "opt"
                expectEqual (opt.kind, opt.item, opt.value, opt.signal) ("option", "int", "null", false) "opt"
                expectEqual (find session "pick").choices [| "a"; "b" |] "choices"
                expect (find session "ro").readOnly "readOnly"
                expectRejected (session.Set ("ro", "1")))

        "reset drops the knobs",
        fun () ->
            withSession (fun _ session ->
                session.Run (dummy "k" (fun p -> p.Signal ("count", Knob.int, 1) |> ignore))
                |> ignore

                session.Reset ()
                expectEqual session.Knobs.Length 0 "knobs")

        "codecs round-trip",
        fun () ->
            roundTrip (Knob.option Knob.int) (Some 3)
            roundTrip (Knob.option Knob.int) None
            roundTrip (Knob.list Knob.int) [ 1; 2 ]
            roundTrip (Knob.list Knob.int) []
            roundTrip (Knob.array Knob.string) [| "a,b"; "[x]"; "q\"" |]
            roundTrip (Knob.list (Knob.list Knob.int)) [ [ 1 ]; []; [ 2; 3 ] ]
            roundTrip Knob.string "é"
            roundTrip Knob.string "line\nbreak \"q\" back\\slash \t\u0001"
            roundTrip Knob.string "😀"
            roundTrip Knob.string ("lone " + string (char 0xD83D) + " surrogate")
            roundTrip Knob.char 'x'
            roundTrip Knob.bool true
            roundTrip Knob.int -42
            roundTrip Knob.int System.Int32.MinValue
            roundTrip Knob.float (0.1 + 0.2)
            roundTrip Knob.float 1e-7
            roundTrip Knob.float 1.7976931348623157e308
            roundTrip Knob.float infinity
            roundTrip Knob.decimal 12345678.123456789M
            roundTrip Knob.decimal 0.1M
            expectEqual (Knob.int.Codec.Encode 3) "3" "int text"
            expectEqual (Knob.option Knob.int).Codec.Name "option<int>" "codec name"
            expectEqual (Knob.option Knob.int).Codec.Version 1 "codec version"

        "codecs read JSON text",
        fun () ->
            decodes Knob.string "\"a\\u00e9\\ud83d\\ude00\\n\"" "aé😀\n"
            decodes (Knob.list Knob.int) " [ 1 , 2 ] " [ 1; 2 ]
            decodes (Knob.option Knob.string) "null" None
            decodes Knob.float "2" 2.0

            expect
                (match Knob.float.Codec.Decode "\"NaN\"" with
                 | Result.Ok v -> System.Double.IsNaN v
                 | _ -> false)
                "NaN"

        "codecs reject text of another kind",
        fun () ->
            rejects Knob.int "1.5"
            rejects Knob.int "\"1\""
            rejects Knob.int "01"
            rejects Knob.int "99999999999"
            rejects Knob.bool "1"
            rejects Knob.string "abc"
            rejects Knob.char "\"ab\""
            rejects (Knob.cases [| "a" |]) "\"b\""
            rejects (Knob.list Knob.int) "[1,]"
            rejects (Knob.list Knob.int) "[1 2]"
            rejects (Knob.list Knob.int) "1"
            rejects (Knob.readOnly<int>()) "1"

        "a refusal says which text was refused, and what a knob's value is",
        fun () ->
            let reason (knob: Knob<'T>) (text: string) =
                match knob.Codec.Decode text with
                | Result.Ok value -> failwithf "%s decoded as %A" text value
                | Result.Error reason -> reason

            let bare = reason Knob.string "red"
            expect (bare.Contains "red") ("the text: " + bare)
            expect (bare.Contains "JSON text") ("what a value is: " + bare)
            expect (bare.Contains "\"red\"") ("the text that would fit: " + bare)

            let objects = reason (Knob.list Knob.int) "[{\"a\":1,\"b\":2}]"
            expect (objects.Contains "object") ("an object is named as one: " + objects)
            expect (not (objects.Contains "commas")) ("no word of commas: " + objects)
    ]
