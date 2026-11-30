module Ranvier.Analyzers.Tests.Ran013

open Expecto
open Ranvier.Analyzers
open Ranvier.Analyzers.Tests.Options

let private findings (body: string) =
    let source =
        "module Fixture\nopen System.Threading\nopen System.Threading.Tasks\nopen Ranvier\n"
        + body

    run Analyzers.ran013Cli (context (ranvier.Force ()) source)

let private codes body =
    findings body |> List.map _.Code

[<Tests>]
let tests =
    testList
        "RAN013"
        [
            test "a write in Task.Run, with its exact message" {
                Expect.equal
                    (findings "let f (temperature: Signal<int>) = Task.Run (fun () -> temperature.Value <- 25)\n"
                     |> List.map _.Message)
                    [
                        "`temperature.Value <- 25` runs on a thread-pool thread; a write off the graph's owning thread raises under `ThreadAffinity.Guarded`. Hand the write to `graph.Dispatch (fun () -> ...)`."
                    ]
                    "one message"
            }

            test "Pump in ThreadPool.QueueUserWorkItem" {
                Expect.equal (codes "let f (graph: Graph) = ThreadPool.QueueUserWorkItem (fun _ -> graph.Pump () |> ignore)\n") [ "RAN013" ] "Pump"
            }

            test "Signal.update in Parallel.For" {
                Expect.equal
                    (codes "let f (s: Signal<int>) = Parallel.For (0, 4, fun _ -> Signal.update ((+) 1) s) |> ignore\n")
                    [ "RAN013" ]
                    "update"
            }

            test "a write in a new Thread" { Expect.equal (codes "let f (s: Signal<int>) = Thread (fun () -> s.Value <- 1)\n") [ "RAN013" ] "Thread" }

            test "a write inside graph.Dispatch inside Task.Run" {
                let cleanSrc =
                    "open Ranvier.CE\nlet f (graph: Graph) (s: Signal<int>) (ct: CancellationToken) (work: JournalWork) =\n    Task.Run (fun () ->\n        graph.Dispatch (fun () -> s.Value <- 1)\n        graph.DispatchAsync (fun () -> s.Value <- 2) |> ignore\n        dispatch graph { batched { s.Value <- 3; s.Value <- 4 } }\n        dispatch graph { s.Value <- 5; return s.Value } |> ignore\n        dispatch graph { cancellation ct; s.Value <- 6 } |> ignore\n        dispatch graph { cancellation ct; s.Value <- 7; return s.Value } |> ignore\n        Journal.produce work (fun () -> s.Value <- 42)) |> ignore\nlet ownThread () =\n    Thread (fun () ->\n        use g = new Graph ()\n        let sOut = g { return! signal { return 0 } }\n        sOut.Value <- 1\n        g {\n            let s = signal { return 0 }\n            s.Value <- 1\n        })\n"

                Expect.isEmpty (codes cleanSrc) "dispatched via Dispatch, DispatchAsync, dispatch CE, Journal.produce, and thread-owned g { ... }"

                let optFindings =
                    run
                        Analyzers.ran013Cli
                        (context
                            (ranvierOptimized.Force ())
                            ("module Fixture\nopen System.Threading\nopen System.Threading.Tasks\nopen Ranvier\n"
                             + cleanSrc))

                Expect.isEmpty optFindings "inlined DispatchBuilder under --optimize+ also reports zero RAN013 findings"

                Expect.equal
                    (codes "open Ranvier.CE\nlet bad (s: Signal<int>) = Task.Run (fun () -> batched { s.Value <- 1 })\n")
                    [ "RAN013" ]
                    "batched without dispatch on pool thread still reports RAN013"
            }

            test "Settle inside Task.Run" {
                Expect.isEmpty (codes "let f (source: AsyncSource<int>) = Task.Run (fun () -> source.Settle 1)\n") "settle waits in the inbox"
            }

            test "Signal.Post, SignalPort.Post, bindSignalTo, and bridge CE on pool threads stay clean" {
                let portSrc =
                    "open Ranvier.CE\nlet f (target: Signal<int>) (port: SignalPort<int>) =\n    Task.Run (fun () ->\n        target.Post 1\n        port.Post 2\n        Signal.post 3 target\n        SignalPort.post 4 port\n        use worker = new Graph ()\n        let local = Signal (worker, 10)\n        bindSignalTo local target\n        SignalPort.bindSignal local port\n        bridge target {\n            let! x = local\n            return x + 1\n        }\n        bridge port {\n            let! x = local\n            return x + 2\n        }) |> ignore\n"

                Expect.isEmpty (codes portSrc) "Post and worker-graph bridges coalesce into target inbox safely"

                let optFindings =
                    run
                        Analyzers.ran013Cli
                        (context
                            (ranvierOptimized.Force ())
                            ("module Fixture\nopen System.Threading\nopen System.Threading.Tasks\nopen Ranvier\n"
                             + portSrc))

                Expect.isEmpty optFindings "Post and inlined bridge CE under --optimize+ also report zero RAN013 findings"
            }

            test "a write to each signal of a collection in Parallel.ForEach" {
                Expect.equal
                    (codes
                        "let f (signals: Signal<int> list) = Parallel.ForEach (signals, fun (s: Signal<int>) -> s.Value <- 0) |> ignore
")
                    [ "RAN013" ]
                    "lambda parameter"
            }

            test "Signal.update of each signal in Parallel.ForEach" {
                Expect.equal
                    (codes
                        "let f (signals: Signal<int> list) = Parallel.ForEach (signals, fun s -> Signal.update ((+) 1) s) |> ignore
")
                    [ "RAN013" ]
                    "update target"
            }

            test "a write to a loop variable in Task.Run" {
                Expect.equal
                    (codes
                        "let f (signals: Signal<int> list) = Task.Run (fun () -> for s in signals do s.Value <- 1)
")
                    [ "RAN013" ]
                    "loop variable"
            }

            test "a write to an alias of an outer signal in Task.Run" {
                Expect.equal
                    (codes
                        "let f (shared: Signal<int>) = Task.Run (fun () -> let s = shared in s.Value <- 1)
")
                    [ "RAN013" ]
                    "alias"
            }

            test "a write in a pool task nested in the thread that owns the graph" {
                let body =
                    "let f () =
    Thread (fun () ->
        use g = new Graph ()
        let s = Signal (g, 0)
        Task.Run (fun () -> s.Value <- 1) |> ignore)
"

                Expect.equal (codes body) [ "RAN013" ] "the pool runs the write"
            }

            test "a write in Parallel.Invoke and in ContinueWith" {
                let body =
                    "let f (s: Signal<int>) (t: Task) =
    Parallel.Invoke (fun () -> s.Value <- 1)
    t.ContinueWith (fun (_: Task) -> s.Value <- 2) |> ignore
"

                Expect.equal (codes body) [ "RAN013"; "RAN013" ] "both starters"
            }

            test "the finding's range is the write" {
                let range =
                    (findings "let f (temperature: Signal<int>) = Task.Run (fun () -> temperature.Value <- 25)\n").Head.Range

                Expect.equal (range.StartLine, range.StartColumn, range.EndColumn) (5, 55, 78) "the assignment"
            }

            test "a write to a graph the thread creates" {
                Expect.isEmpty
                    (codes
                        "let f () = Thread (fun () -> let g = new Graph () in let s = Signal (g, 0) in s.Value <- 1; g.Pump () |> ignore)
")
                    "the thread owns the graph"
            }

            test "a write to a signal created through the thread's own graph's Run" {
                Expect.isEmpty
                    (codes
                        "let f () =\n    Thread (fun () ->\n        use g = new Graph ()\n        let s = g.Run (fun () -> createSignal 0)\n        s.Value <- 1)\n")
                    "g.Run on the owning thread"
            }

            test "a write inside the thread's own graph's Run" {
                Expect.isEmpty
                    (codes
                        "let f () =\n    Thread (fun () ->\n        use g = new Graph ()\n        g.Run (fun () -> let s = createSignal 0 in s.Value <- 1))\n")
                    "the owning thread"
            }

            test "a write in an ordinary lambda" {
                Expect.isEmpty (codes "let f (s: Signal<int>) = List.iter (fun x -> s.Value <- x) [ 1 ]\n") "same thread"
            }
        ]
