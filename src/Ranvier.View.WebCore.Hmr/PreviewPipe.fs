namespace Ranvier.View.WebCore.Hmr

// The preview host's end of the pipe to the editor: the messages of `Ranvier.View.Preview.Protocol` as JSON, the
// requests the editor sends, and the server stream they travel on.

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.IO.Pipes
open System.Reflection
open System.Text.Json
open System.Threading
open Microsoft.FSharp.NativeInterop
open SDL
open Ranvier.View.Preview
open Ranvier.View.WebCore.Sdl

#nowarn "9"

/// <summary>A request of the editor.</summary>
[<RequireQualifiedAccess>]
type internal Request =
    /// <summary>Preview the component <c>key</c>, in place of the open one.</summary>
    | Open of key: string
    /// <summary>Set the knob at <c>path</c> to the JSON text <c>value</c>.</summary>
    | Set of path: string * value: string
    /// <summary>Set the knobs of the component <c>key</c> to the JSON texts saved for them, by path.</summary>
    | Restore of key: string * values: (string * string)[]
    /// <summary>Drop the component's state and the knob values, then mount it again.</summary>
    | Reset
    /// <summary>
    /// Size the page to <c>width</c> by <c>height</c> CSS pixels. <c>scale</c> is the device scale of the editor's
    /// surface; the native window keeps its display's scale.
    /// </summary>
    | Resize of width: int * height: int * scale: float
    /// <summary>Raise the window.</summary>
    | Front
    /// <summary>Close the host.</summary>
    | Close
    /// <summary>A message the host leaves unserved, and why.</summary>
    | Ignored of why: string

/// <summary>The JSON messages of the pipe, as <c>Protocol</c> defines them.</summary>
[<RequireQualifiedAccess>]
module internal PreviewMessage =
    /// <summary>The frame holding <c>message</c> as JSON, with the message's field names.</summary>
    let frame (message: 'T) : Protocol.Frame =
        Protocol.Json (JsonSerializer.Serialize message)

    /// <summary>The version of Ranvier.View the host runs on, without build metadata.</summary>
    let ranvierView () : string =
        let assembly = typeof<Ranvier.View.Template.TemplateComponent>.Assembly

        match assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
        | null -> string (assembly.GetName().Version)
        | attribute ->
            let version = attribute.InformationalVersion

            match version.IndexOf '+' with
            | -1 -> version
            | i -> version.Substring (0, i)

    /// <summary>The first message of a connection, for the host previewing the project file <c>project</c>.</summary>
    let hello (project: string) : Protocol.Hello =
        {|
            t = "hello"
            protocol = Protocol.version
            pid = Environment.ProcessId
            project = project
            ranvierView = ranvierView ()
        |}

    /// <summary>
    /// The status of a published reload report: <c>waiting</c> for the path <c>waiting</c>, <c>failed</c> for
    /// <c>error</c>, <c>restarting</c> for <c>restart</c>, and <c>applied</c> for any other path, whose detail starts
    /// with the path. The path <c>ready</c> is the end of the host's warm-up.
    /// </summary>
    /// <param name="path">How the reload went: the report's path.</param>
    /// <param name="detail">The report's detail.</param>
    /// <param name="ms">The time from the first change seen to the report.</param>
    /// <param name="diagnostics">The errors that refused the change.</param>
    let status (path: string) (detail: string) (ms: float) (diagnostics: string list) : Protocol.Status =
        let detail = if isNull detail then "" else detail

        let state =
            match path with
            | "ready" -> "ready"
            | "waiting" -> "waiting"
            | "error" -> "failed"
            | "restart" -> "restarting"
            | _ -> "applied"

        {|
            t = "status"
            state = state
            ms = (if Double.IsFinite ms then ms else 0.0)
            diagnostics = Array.ofList diagnostics
            detail =
                if state <> "applied" then detail
                elif detail = "" then path
                else $"{path}: {detail}"
        |}

    /// <summary>The knobs of the open component <c>key</c>, and the names of its stylesheets.</summary>
    let knobs (key: string) (items: Protocol.KnobInfo[]) (stylesheets: string[]) : Protocol.Knobs =
        {|
            t = "knobs"
            key = key
            items = items
            stylesheets = stylesheets
        |}

    /// <summary>A knob signal the component wrote: its path and its JSON text.</summary>
    let knob (path: string) (value: string) : Protocol.Knob =
        {|
            t = "knob"
            path = path
            value = value
        |}

    /// <summary>An exception the component raised in its setup, its mount or a binding, with its stack trace.</summary>
    let fault (error: exn) : Protocol.Fault =
        {|
            t = "fault"
            message = error.ToString ()
        |}

    /// <summary>
    /// <c>diagnostic</c> with the full path of a file of <c>files</c> in place of the bare file name it starts with,
    /// when a position follows the name; any other diagnostic as it is.
    /// </summary>
    let fullPath (files: string list) (diagnostic: string) : string =
        match diagnostic.IndexOf '(' with
        | i when i > 0 ->
            let name = diagnostic.Substring (0, i)

            match
                files
                |> List.tryFind (fun f -> Path.GetFileName f = name)
            with
            | Some file when name.IndexOfAny [| '/'; '\\' |] < 0 -> file + diagnostic.Substring i
            | _ -> diagnostic
        | _ -> diagnostic

    /// <summary>
    /// The request a JSON message of the editor holds. A knob value is the text of a JSON string, or the JSON text of
    /// any other value; a missing field is its default, and a request without the fields it needs is ignored.
    /// </summary>
    let decode (json: string) : Request =
        try
            use document = JsonDocument.Parse json
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                Request.Ignored "a message that is not a JSON object"
            else
                let text (element: JsonElement) (name: string) =
                    match element.TryGetProperty name with
                    | true, value when value.ValueKind = JsonValueKind.String -> value.GetString ()
                    | _ -> null

                let knobValue (element: JsonElement) =
                    match element.TryGetProperty "value" with
                    | true, value -> PreviewMode.knobText value
                    | _ -> null

                let number (name: string) =
                    match root.TryGetProperty name with
                    | true, value when value.ValueKind = JsonValueKind.Number -> value.GetDouble ()
                    | _ -> 0.0

                let given (name: string) =
                    not (String.IsNullOrEmpty (text root name))

                match text root "t" with
                | "open" when given "key" -> Request.Open (text root "key")
                | "set" when given "path" && not (isNull (knobValue root)) -> Request.Set (text root "path", knobValue root)
                | "restore" when given "key" ->
                    let values =
                        match root.TryGetProperty "values" with
                        | true, items when items.ValueKind = JsonValueKind.Array ->
                            [|
                                for item in items.EnumerateArray () do
                                    if item.ValueKind = JsonValueKind.Object then
                                        let path = text item "path"
                                        let value = knobValue item

                                        if
                                            not (String.IsNullOrEmpty path)
                                            && not (isNull value)
                                        then
                                            yield path, value
                            |]
                        | _ -> [||]

                    Request.Restore (text root "key", values)
                | "reset" -> Request.Reset
                | "resize" -> Request.Resize (int (number "width"), int (number "height"), number "scale")
                | "front" -> Request.Front
                | "close" -> Request.Close
                | null -> Request.Ignored "a message without t"
                | ("open" | "set" | "restore") as t -> Request.Ignored $"{t} without the fields it needs"
                | t -> Request.Ignored $"the message {t}"
        with :? JsonException as e ->
            Request.Ignored $"a message that is not JSON: {e.Message}"

/// <summary>The preview window, as the editor sizes it.</summary>
module internal PreviewWindow =
    /// <summary>
    /// Sizes <c>window</c> so that its page measures <c>width</c> by <c>height</c> CSS pixels at the window's device
    /// scale. A size under 1 is ignored.
    /// </summary>
    let resize (window: Window) (width: int) (height: int) =
        if width > 0 && height > 0 then
            let handle = NativePtr.ofNativeInt<SDL_Window> window.SdlWindow

            let density =
                match SDL3.SDL_GetWindowPixelDensity handle with
                | density when density > 0.0f -> float density
                | _ -> 1.0

            let units (css: int) =
                max 1 (int (Math.Round (float css * window.DeviceScale / density)))

            SDL3.SDL_SetWindowSize (handle, units width, units height)
            |> ignore

/// <summary>
/// The host's end of the editor's pipe: one server stream, created with <c>PipeOptions.CurrentUserOnly</c>, that serves
/// one client at a time and accepts the next client after a disconnect. A client first receives the frames of
/// <c>greet</c>; <c>onMessage</c> receives each frame the client sends, in order, on the pipe's reading thread.
/// </summary>
type internal PreviewPipe(name: string, greet: unit -> Protocol.Frame list, onMessage: Protocol.Frame -> unit) =
    let server =
        new NamedPipeServerStream (
            name,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly
            ||| PipeOptions.Asynchronous
        )

    let stopping = new CancellationTokenSource ()
    let gate = obj ()
    /// The encoded frames for the connected client, oldest first.
    let outgoing = Queue<byte[]>()
    let mutable connected = false
    let mutable writing = false
    let mutable stopped = false

    let log (s: string) =
        Console.WriteLine ("[hmr] pipe: " + s)

    /// Drops the client's frames, once the frame being written is out.
    let hangUp () =
        lock gate (fun () ->
            connected <- false
            outgoing.Clear ()

            while writing do
                Monitor.Wait gate |> ignore)

    let writeLoop () =
        let mutable running = true

        while running do
            let bytes =
                lock gate (fun () ->
                    while outgoing.Count = 0 && not stopped do
                        Monitor.Wait gate |> ignore

                    if outgoing.Count = 0 then
                        null
                    else
                        writing <- true
                        outgoing.Dequeue ())

            if isNull bytes then
                running <- false
            else
                try
                    try
                        server.Write (bytes, 0, bytes.Length)
                        server.Flush ()
                    with
                    | :? IOException
                    | :? ObjectDisposedException
                    | :? InvalidOperationException ->
                        // The client is gone: its other frames go with it.
                        lock gate (fun () ->
                            connected <- false
                            outgoing.Clear ())
                finally
                    lock gate (fun () ->
                        writing <- false
                        Monitor.PulseAll gate)

    let serveLoop () =
        let buffer: byte[] = Array.zeroCreate 65536

        while not stopping.IsCancellationRequested do
            try
                try
                    server.WaitForConnectionAsync(stopping.Token).GetAwaiter().GetResult()

                    lock gate (fun () ->
                        outgoing.Clear ()

                        for frame in greet () do
                            outgoing.Enqueue (Protocol.Frame.encode frame)

                        connected <- true
                        Monitor.PulseAll gate)

                    let frames = Protocol.FrameReader ()
                    let mutable reading = true

                    while reading do
                        let count =
                            server.ReadAsync(buffer, 0, buffer.Length, stopping.Token).GetAwaiter().GetResult()

                        if count = 0 then
                            reading <- false
                        else
                            for frame in frames.Push (buffer, 0, count) do
                                try
                                    onMessage frame
                                with e ->
                                    log $"a message failed: {e}"
                with
                | :? OperationCanceledException
                | :? ObjectDisposedException -> ()
                | :? InvalidDataException as e -> log $"the editor sent a frame the protocol refuses, so it is disconnected: {e.Message}"
                | :? IOException -> ()
                | e ->
                    log $"the connection failed: {e.Message}"
                    Thread.Sleep 100
            finally
                hangUp ()

                if not stopping.IsCancellationRequested then
                    try
                        server.Disconnect ()
                    with _ ->
                        ()

    let writer =
        Thread ((fun () -> writeLoop ()), IsBackground = true, Name = "preview-pipe-writer")

    let reader =
        Thread ((fun () -> serveLoop ()), IsBackground = true, Name = "preview-pipe-reader")

    do
        writer.Start ()
        reader.Start ()

    /// <summary>
    /// Queues <c>frame</c> for the connected client, after the frames queued before it; with no client connected, the
    /// frame is dropped. Thread-safe.
    /// </summary>
    member _.Send(frame: Protocol.Frame) : unit =
        match
            (try
                Ok (Protocol.Frame.encode frame)
             with :? InvalidDataException as e ->
                 Error e.Message)
        with
        | Ok bytes ->
            lock gate (fun () ->
                if connected && not stopped then
                    outgoing.Enqueue bytes
                    Monitor.PulseAll gate)
        | Error reason -> log $"a frame was dropped: {reason}"

    /// <summary>Whether a client is connected.</summary>
    member _.Connected: bool = lock gate (fun () -> connected)

    /// <summary>Writes the frames queued for the connected client, for up to 2 seconds, then closes the pipe.</summary>
    member _.Dispose() =
        let flushing = Stopwatch.StartNew ()

        lock gate (fun () ->
            while connected
                  && (outgoing.Count > 0 || writing)
                  && flushing.ElapsedMilliseconds < 2000L do
                Monitor.Wait (gate, 50) |> ignore

            stopped <- true
            Monitor.PulseAll gate)

        stopping.Cancel ()
        server.Dispose ()
        writer.Join 1000 |> ignore
        reader.Join 1000 |> ignore

    interface IDisposable with
        member this.Dispose() =
            this.Dispose ()
