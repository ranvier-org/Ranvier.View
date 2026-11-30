module Ranvier.View.WebCore.Tests.HostBenchmarks

open System
open System.Diagnostics
open Ranvier.View.WebCore

let private measure name batches iterations prepare action =
    for _ in 1..iterations do
        action ()

    let samples =
        Array.init 7 (fun _ ->
            let mutable ticks = 0L
            let mutable bytes = 0L

            for _ in 1..batches do
                prepare ()
                let allocated = GC.GetAllocatedBytesForCurrentThread ()
                let start = Stopwatch.GetTimestamp ()

                for _ in 1..iterations do
                    action ()

                ticks <- ticks + (Stopwatch.GetTimestamp () - start)

                bytes <-
                    bytes
                    + (GC.GetAllocatedBytesForCurrentThread ()
                       - allocated)

            let ops = float (batches * iterations)

            float ticks * 1e9
            / float Stopwatch.Frequency
            / ops,
            float bytes / ops)

    let ns, bytes = (Array.sort samples)[3]
    printfn "measured here | %s | %.1f ns/op | %.1f B/op" name ns bytes

let run () =
    for name, value in
        [
            "empty", ""
            "8 B", String ('a', 8)
            "16 B", String ('a', 16)
            "128 B", String ('a', 128)
            "UTF-8", "漢é🌍"
        ] do
        for count in [ 1; 4 ] do
            measure $"TextSpan {count} x {name}" 1 100000 ignore (fun () ->
                use scope = new InputScope ()

                for _ in 1..count do
                    scope.TextSpan value |> ignore)

    use host = WebCoreHost.Create (320, 240)
    let mutable calls = 0

    let callback () =
        calls <- calls + 1

    for traced in [ false; true ] do
        host.SetSchedulingTrace traced

        for count in [ 0; 1; 64 ] do
            calls <- 0

            measure $"Cycle {count} trace={traced}" 32 16 (fun () -> host.DrainSchedulingTrace () |> ignore) (fun () ->
                for _ in 1..count do
                    host.PostToOwner callback

                host.Cycle ())

            if calls <> (1 + 7 * 32) * 16 * count then
                failwith "Callback count mismatch"
