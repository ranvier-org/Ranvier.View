module ServerBench

open Ranvier.View
open BenchmarkDotNet.Attributes
open BenchmarkDotNet.Running

[<MemoryDiagnoser>]
type ComponentPage() =
    [<Params(1, 16, 128)>]
    member val Rows = 0 with get, set

    [<Benchmark>]
    member this.Render() =
        ServerFixtures.renderComponentPage this.Rows

[<MemoryDiagnoser>]
type KeyedPage() =
    [<Params(1000, 10000)>]
    member val Rows = 0 with get, set

    [<Benchmark>]
    member this.Render() =
        ServerFixtures.renderKeyedPage this.Rows

let private measureEscaping () =
    let render value =
        let props: ServerFixtures.GreetingProps = { Title = value; Name = value }
        fun () -> Ranvier.View.Server.render Ranvier.View.Server.Options.defaults ServerFixtures.named props

    for label, value in
        [
            "clean", String.replicate 64 "x"
            "sparse", String.replicate 63 "x" + "&"
            "dense", String.replicate 16 "<>&\""
        ] do
        let run = render value

        for _ in 1..1000 do
            run () |> ignore

        for _ in 1..7 do
            let count = 10000
            let start = System.Diagnostics.Stopwatch.GetTimestamp ()
            let allocated = System.GC.GetAllocatedBytesForCurrentThread ()

            for _ in 1..count do
                run () |> ignore

            let bytes =
                System.GC.GetAllocatedBytesForCurrentThread ()
                - allocated

            let elapsed = System.Diagnostics.Stopwatch.GetElapsedTime start
            printfn "%s %.0f rows/s %.0f B/op" label (float count / elapsed.TotalSeconds) (float bytes / float count)

let private measureClass () =
    let row =
        Component.define (fun _ (selected: bool) -> selected) (fun t ->
            t.div
                [|
                    t.Attrs.composableClass (t.Attrs.className "base-row")
                    t.Attrs.className (fun selected -> if selected then "selected" else "")
                |]
                [||])

    let run selected =
        Ranvier.View.Server.render Ranvier.View.Server.Options.defaults row selected

    for _ in 1..1000 do
        run true |> ignore

    for _ in 1..7 do
        let count = 100000
        let before = System.GC.GetAllocatedBytesForCurrentThread ()
        let start = System.Diagnostics.Stopwatch.GetTimestamp ()

        for i in 1..count do
            run (i % 2 = 0) |> ignore

        let elapsed = System.Diagnostics.Stopwatch.GetElapsedTime start

        printfn
            "class %.1f ns/op %.0f B/op"
            (elapsed.TotalNanoseconds / float count)
            (float (
                System.GC.GetAllocatedBytesForCurrentThread ()
                - before
             )
             / float count)

[<EntryPoint>]
let main args =
    if Array.contains "--class" args then
        measureClass ()
    elif Array.contains "--escaping" args then
        measureEscaping ()
    elif Array.contains "--bytes" args then
        for fixture, render, rows in
            [
                "component", ServerFixtures.renderComponentPage, [ 1; 16; 128 ]
                "keyed", ServerFixtures.renderKeyedPage, [ 1000; 10000 ]
            ] do
            for count in rows do
                let bytes = System.Text.Encoding.UTF8.GetByteCount (render count)

                printfn "{\"fixture\":\"%s\",\"rows\":%d,\"bytes\":%d,\"bytesPerRow\":%f}" fixture count bytes (float bytes / float count)
    else
        BenchmarkSwitcher.FromTypes([| typeof<ComponentPage>; typeof<KeyedPage> |]).Run args
        |> ignore

    0
