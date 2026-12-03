module TwinCases

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Reflection
open System.Collections
open System.Collections.Generic
open Ranvier.View.Twin
open Ranvier.View.Twin.Tests

let now () =
    float (Stopwatch.GetTimestamp ())
    / float Stopwatch.Frequency
    * 1000.0

let private run argv =
    if Array.contains "--view-dom" argv then
        let host = TwinHost.Create ()

        let inspect =
            typeof<Ranvier.View.Dom.Mounting.Mounted>.Assembly.GetType "Ranvier.View.Dom.Inspect"

        let setter =
            inspect.GetMethod (
                "set_enabled",
                BindingFlags.Static
                ||| BindingFlags.Public
                ||| BindingFlags.NonPublic
            )

        setter.Invoke (null, [| box false |]) |> ignore
        let document = host.Document
        let native = document.Native :?> Ranvier.Dom.Document
        let container = native.createElement "div" :?> Ranvier.Dom.HTMLElement
        native.body.appendChild container |> ignore

        let measure name iterations run =
            for _ in 1..5 do
                run ()

            for _ in 1..11 do
                if Array.contains "--paired" argv then
                    printfn "ready %s" name

                    if isNull (Console.ReadLine ()) then
                        failwith "Benchmark controller closed"

                let before = GC.GetAllocatedBytesForCurrentThread ()
                let start = Stopwatch.GetTimestamp ()

                for _ in 1..iterations do
                    run ()

                let elapsed = Stopwatch.GetElapsedTime start
                let bytes = GC.GetAllocatedBytesForCurrentThread () - before
                printfn "%s %.3f ms/op %.0f B/op" name (elapsed.TotalMilliseconds / float iterations) (float bytes / float iterations)

        try
            for size in [ 1000; 10000 ] do
                let list = KeyedRowsPerf.mountKeyed container

                try
                    list.Create size
                    measure $"swap{size}" 64 list.Swap
                finally
                    list.Dispose ()

                let replace, dispose = LoopBench.sparseReplacements container size

                try
                    measure $"replace{size}" 32 replace
                finally
                    dispose ()

            let keys = Array.init 10000 id
            measure "leaf10000" 1 (fun () -> LoopBench.mountLeaves container keys)
        finally
            (document :> IDisposable).Dispose()

        Environment.Exit 0

    let samples =
        Array.init 10 (fun _ ->
            let host = TwinHost.Create ()
            use document = host.Document
            let harness = TwinHarness.create host (Path.GetTempPath ())
            let keyed = LoopBench.keyed (document.Native :?> Ranvier.Dom.Document) now
            let hydration = LoopBench.boardHydration harness now

            {|
                mount = keyed[0]
                reorder = keyed[1]
                hydration = hydration
            |})

    let bridgeAssembly = typeof<NodeProxy>.Assembly
    let bridgeCore = bridgeAssembly.GetType "Ranvier.View.Twin.BridgeCore"
    let entryType = bridgeAssembly.GetType "Ranvier.View.Twin.Entry"
    let flags = BindingFlags.NonPublic ||| BindingFlags.Public

    let table =
        bridgeCore.GetField("table", flags ||| BindingFlags.Static).GetValue null :?> IDictionary

    let runField = entryType.GetField ("Run@", flags ||| BindingFlags.Instance)
    let acceptsField = entryType.GetField ("Accepts@", flags ||| BindingFlags.Instance)

    let countMountCalls () =
        let counts = Dictionary<string, int>()
        let restores = ResizeArray<unit -> unit>()
        let mutable recording = false

        try
            for item in table do
                let item = unbox<DictionaryEntry> item
                let key = string item.Key

                for entry in item.Value :?> IEnumerable do
                    let original =
                        runField.GetValue entry
                        |> unbox<TwinNode -> obj array -> obj>

                    let wrap node args =
                        if recording then
                            counts[key] <-
                                (match counts.TryGetValue key with
                                 | true, n -> n
                                 | _ -> 0)
                                + 1

                        original node args

                    restores.Add (fun () -> runField.SetValue (entry, original))
                    runField.SetValue (entry, wrap)

            let host = TwinHost.Create ()
            use document = host.Document
            let mutable clockCalls = 0

            LoopBench.keyed (document.Native :?> Ranvier.Dom.Document) (fun () ->
                clockCalls <- clockCalls + 1
                recording <- clockCalls = 1
                now ())
            |> ignore

            counts
        finally
            for restore in restores do
                restore ()

    let calls = countMountCalls ()

    let bridgeCosts () =
        let host = TwinHost.Create ()
        use document = host.Document
        let element = document.CreateElement "li"
        let text = document.CreateText "x"
        element.AppendChild text |> ignore
        let native = element.Native
        let nativeText = text.Native :?> Ranvier.Dom.Text

        let implementation key interfaceType =
            table[key] :?> IEnumerable
            |> Seq.cast<obj>
            |> Seq.find (fun entry -> (acceptsField.GetValue entry |> unbox<Type -> bool>) interfaceType)
            |> runField.GetValue
            |> unbox<TwinNode -> obj array -> obj>

        let pairs =
            [|
                "get_firstChild/0", typeof<Ranvier.Dom.Node>, element :> TwinNode, [||], (fun () -> box native.firstChild)
                "get_nodeType/0", typeof<Ranvier.Dom.Node>, element :> TwinNode, [||], (fun () -> box native.nodeType)
                "cloneNode/1", typeof<Ranvier.Dom.Node>, element :> TwinNode, [| box true |], (fun () -> box (native.cloneNode true))
                "appendChild/1", typeof<Ranvier.Dom.Node>, element :> TwinNode, [| box text |], (fun () -> box (native.appendChild nativeText))
                "set_data/1",
                typeof<Ranvier.Dom.CharacterData>,
                text :> TwinNode,
                [| box "x" |],
                (fun () ->
                    nativeText.data <- "x"
                    null)
            |]

        let iterations = 1000

        let measure action =
            let started = now ()

            for _ in 1..iterations do
                action () |> ignore

            (now () - started) * 1000000.0 / float iterations

        pairs
        |> Array.map (fun (name, interfaceType, node, args, proxy) ->
            let run = implementation name interfaceType

            let direct () =
                run node args

            for _ in 1..100 do
                direct () |> ignore
                proxy () |> ignore

            let measured =
                Array.init 10 (fun round ->
                    if round % 2 = 0 then
                        let proxyNs = measure proxy
                        let directNs = measure direct
                        proxyNs, directNs
                    else
                        let directNs = measure direct
                        let proxyNs = measure proxy
                        proxyNs, directNs)

            {|
                memberName = name
                calls = calls[name]
                iterations = iterations
                proxyNs = measured |> Array.map fst
                directNs = measured |> Array.map snd
                overheadNs =
                    measured
                    |> Array.map (fun (proxy, direct) -> proxy - direct)
            |})

    let result =
        {|
            host = "twin"
            configuration = "Release"
            unit = "milliseconds"
            samples = samples
            nodeBridgeCalls = calls
            bridgeCosts = bridgeCosts ()
        |}

    let json =
        JsonSerializer.Serialize (result, JsonSerializerOptions (WriteIndented = true))

    let arguments = argv

    match arguments |> Array.tryFindIndex ((=) "--out") with
    | Some index when index + 1 < arguments.Length ->
        let path = Path.GetFullPath arguments[index + 1]

        Directory.CreateDirectory (Path.GetDirectoryName path)
        |> ignore

        File.WriteAllText (path, json + "\n")
    | _ -> ()

    printfn "%s" json
    0

[<EntryPoint>]
let main argv =
    try
        run argv
    with e ->
        Console.Error.WriteLine e.Message
        1
