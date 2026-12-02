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
    /// <summary>
    /// Preview the component <c>key</c>, in place of the open one, from the props file <c>file</c>; an empty
    /// <c>file</c> leaves the choice to the host.
    /// </summary>
    | Open of key: string * file: string
    /// <summary>Set the knob at <c>path</c> to the JSON text <c>value</c>.</summary>
    | Set of path: string * value: string
    /// <summary>Set the knobs of the component <c>key</c> to the JSON texts saved for them, by path.</summary>
    | Restore of key: string * values: (string * string)[]
    /// <summary>Drop the component's state and the knob values, then mount it again.</summary>
    | Reset
    /// <summary>
    /// Size the page to <c>width</c> by <c>height</c> CSS pixels, each within 16..8192. <c>scale</c> is the device scale
    /// of the editor's surface, within 0.25..8; the native window keeps its display's scale.
    /// </summary>
    | Resize of width: int * height: int * scale: float
    /// <summary>Raise the window.</summary>
    | Front
    /// <summary>Close the host.</summary>
    | Close
    /// <summary>
    /// A mouse event at <c>x</c>, <c>y</c> CSS pixels: <c>action</c> 0 move, 1 down or 2 up; <c>button</c> -1 none, 0
    /// left, 1 middle or 2 right. A <c>leave</c> is the move to -1, -1 with no button.
    /// </summary>
    | Mouse of action: int * x: float * y: float * button: int * clicks: int * modifiers: int
    /// <summary>A wheel turn at <c>x</c>, <c>y</c> by <c>dx</c>, <c>dy</c> CSS pixels, positive right and down.</summary>
    | Wheel of x: float * y: float * dx: float * dy: float * modifiers: int
    /// <summary>A key event: <c>action</c> 0 down, 1 up or 2 char.</summary>
    | Key of action: int * key: string * code: string * text: string * modifiers: int * repeat: bool
    /// <summary>The surface gained or lost the focus.</summary>
    | Focus of bool
    /// <summary>
    /// An input method composition: <c>action</c> is <c>update</c>, <c>commit</c> or <c>cancel</c>, and <c>start</c> and
    /// <c>finish</c> are the selection inside <c>text</c>.
    /// </summary>
    | Compose of action: string * text: string * start: int * finish: int
    /// <summary>Paste the text.</summary>
    | Paste of string
    /// <summary>The editor drew the frame numbered so.</summary>
    | Drawn of int
    /// <summary>Make the next paint full.</summary>
    | Repaint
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

    /// <summary>
    /// The first message of a connection, for the host previewing the project file <c>project</c> on the surface
    /// <c>surface</c>, <c>panel</c> or <c>window</c>.
    /// </summary>
    let hello (project: string) (surface: string) : Protocol.Hello =
        {|
            t = "hello"
            protocol = Protocol.version
            pid = Environment.ProcessId
            project = project
            ranvierView = ranvierView ()
            surface = surface
        |}

    /// <summary>The cursor the page shows, as a CSS cursor name.</summary>
    let cursor (name: string) : Protocol.Cursor =
        {| t = "cursor"; cursor = name |}

    /// <summary>Text the page wrote to the clipboard.</summary>
    let clipboard (text: string) : Protocol.Clipboard =
        {| t = "clipboard"; text = text |}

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

    /// <summary>
    /// The status of notes on what happened while the preview goes on, such as styles that failed or a knob value the
    /// session rejected: the host's last status <c>last</c>, its state and diagnostics kept, with the notes its detail
    /// lacks after that detail; <c>applied</c> with the notes alone before any status.
    /// </summary>
    let styles (last: Protocol.Status option) (notes: string list) : Protocol.Status =
        let notes = notes |> List.map PreviewMode.oneLine

        match last with
        | None ->
            {|
                t = "status"
                state = "applied"
                ms = 0.0
                diagnostics = [||]
                detail = String.Join ("; ", notes)
            |}
        | Some status ->
            let detail = if isNull status.detail then "" else status.detail

            match
                notes
                |> List.filter (fun note -> not (detail.Contains note))
            with
            | [] -> status
            | fresh ->
                let added = String.Join ("; ", fresh)

                {| status with
                    detail = if detail = "" then added else $"{detail}; {added}"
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
    /// any other value; a missing field is its default, and a request without the fields it needs is ignored, as is a
    /// resize without a width and a height of at least 1. So is any text that is not a message: the function raises no
    /// exception. A resize's sides and scale are brought into the ranges the window takes.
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

                // A number field as an int, saturating at the int range; `missing` when absent or not a number.
                let whole (name: string) (missing: int) =
                    match root.TryGetProperty name with
                    | true, value when value.ValueKind = JsonValueKind.Number ->
                        let n = value.GetDouble ()

                        if Double.IsNaN n then 0
                        elif n >= 2147483647.0 then Int32.MaxValue
                        elif n <= -2147483648.0 then Int32.MinValue
                        else int n
                    | _ -> missing

                let flag (name: string) =
                    match root.TryGetProperty name with
                    | true, value -> value.ValueKind = JsonValueKind.True
                    | _ -> false

                let orEmpty (value: string) =
                    if isNull value then "" else value

                match text root "t" with
                | "open" when given "key" -> Request.Open (text root "key", (if given "file" then text root "file" else ""))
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
                | "resize" when number "width" >= 1.0 && number "height" >= 1.0 ->
                    Request.Resize (
                        PreviewMode.clampSide (number "width"),
                        PreviewMode.clampSide (number "height"),
                        PreviewMode.clampScale (number "scale")
                    )
                | "front" -> Request.Front
                | "close" -> Request.Close
                | "mouse" ->
                    let modifiers = whole "modifiers" 0

                    match text root "action" with
                    | "move" -> Request.Mouse (0, number "x", number "y", whole "button" (-1), whole "clicks" 0, modifiers)
                    | "down" -> Request.Mouse (1, number "x", number "y", whole "button" (-1), whole "clicks" 0, modifiers)
                    | "up" -> Request.Mouse (2, number "x", number "y", whole "button" (-1), whole "clicks" 0, modifiers)
                    | "leave" -> Request.Mouse (0, -1.0, -1.0, -1, 0, modifiers)
                    | null -> Request.Ignored "mouse without the fields it needs"
                    | action -> Request.Ignored $"the mouse action {action}"
                | "wheel" -> Request.Wheel (number "x", number "y", number "dx", number "dy", whole "modifiers" 0)
                | "key" ->
                    let key action =
                        Request.Key (
                            action,
                            orEmpty (text root "key"),
                            orEmpty (text root "code"),
                            orEmpty (text root "text"),
                            whole "modifiers" 0,
                            flag "repeat"
                        )

                    match text root "action" with
                    | "down" -> key 0
                    | "up" -> key 1
                    | "char" -> key 2
                    | null -> Request.Ignored "key without the fields it needs"
                    | action -> Request.Ignored $"the key action {action}"
                | "focus" -> Request.Focus (flag "focused")
                | "compose" ->
                    match text root "action" with
                    | ("update" | "commit" | "cancel") as action ->
                        Request.Compose (action, orEmpty (text root "text"), whole "start" 0, whole "end" 0)
                    | null -> Request.Ignored "compose without the fields it needs"
                    | action -> Request.Ignored $"the compose action {action}"
                | "paste" when not (isNull (text root "text")) -> Request.Paste (text root "text")
                | "drawn" when whole "seq" (-1) >= 0 -> Request.Drawn (whole "seq" 0)
                | "repaint" -> Request.Repaint
                | null -> Request.Ignored "a message without t"
                | ("open" | "set" | "restore" | "resize" | "paste" | "drawn") as t -> Request.Ignored $"{t} without the fields it needs"
                | t -> Request.Ignored $"the message {t}"
        with
        | :? JsonException as e -> Request.Ignored $"a message that is not JSON: {e.Message}"
        // A string that is JSON to the parser and fails when read, such as a lone surrogate escape; a null text.
        | e -> Request.Ignored $"a message that cannot be read: {e.Message}"

/// <summary>The preview window, as the editor sizes it.</summary>
module internal PreviewWindow =
    /// <summary>
    /// Sizes <c>window</c> so that its page measures <c>width</c> by <c>height</c> CSS pixels at the window's device
    /// scale. A size under 1 is ignored, and each side is brought into 16..8192 CSS pixels and to at most 8192 device
    /// pixels.
    /// </summary>
    let resize (window: Window) (width: int) (height: int) =
        if width > 0 && height > 0 then
            let width = PreviewMode.clampDeviceSide window.DeviceScale (float width)
            let height = PreviewMode.clampDeviceSide window.DeviceScale (float height)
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
/// The host's end of the editor's pipe, created with <c>PipeOptions.CurrentUserOnly</c>. It serves one client at a time,
/// each on a server stream of its own, and accepts the next client after a disconnect. A client first receives the
/// frames of <c>greet</c>; <c>onMessage</c> receives each frame the client sends, in order, on the pipe's reading thread.
/// A test passes <c>serverOf</c> in place of the function that creates each server stream.
/// </summary>
/// <exception cref="T:System.IO.IOException">Another server holds the pipe <c>name</c>.</exception>
type internal PreviewPipe
    (name: string, greet: unit -> Protocol.Frame list, onMessage: Protocol.Frame -> unit, ?serverOf: string -> NamedPipeServerStream) =
    let create () =
        match serverOf with
        | Some serverOf -> serverOf name
        | None ->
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
    /// The stream of the connection being served or awaited; the first is created here, so a name in use fails at once.
    let mutable current: NamedPipeServerStream = create ()
    let mutable connected = false
    let mutable writing = false
    let mutable stopped = false
    let mutable disposed = false

    // The pipe's threads log from their exception handlers, so a log line that fails is dropped.
    let log (s: string) =
        try
            Console.WriteLine ("[hmr] pipe: " + s)
        with _ ->
            ()

    let writeLoop () =
        let mutable running = true

        while running do
            let struct (stream, bytes) =
                lock gate (fun () ->
                    while outgoing.Count = 0 && not stopped do
                        Monitor.Wait gate |> ignore

                    if outgoing.Count = 0 then
                        struct (null, null)
                    else
                        writing <- true
                        struct (current, outgoing.Dequeue ()))

            if isNull bytes then
                running <- false
            else
                try
                    try
                        stream.Write (bytes, 0, bytes.Length)
                        stream.Flush ()
                    with _ ->
                        // The client is gone, or its stream was closed under a write it never read: the client's other
                        // frames go with it, and the writer serves the next client.
                        lock gate (fun () ->
                            if obj.ReferenceEquals (stream, current) then
                                connected <- false
                                outgoing.Clear ())
                finally
                    lock gate (fun () ->
                        writing <- false
                        Monitor.PulseAll gate)

    /// Serves one client on `stream`, from the wait for its connection to its end.
    let serve (stream: NamedPipeServerStream) (buffer: byte[]) =
        stream.WaitForConnectionAsync(stopping.Token).GetAwaiter().GetResult()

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
                stream.ReadAsync(buffer, 0, buffer.Length, stopping.Token).GetAwaiter().GetResult()

            if count = 0 then
                reading <- false
            else
                for frame in frames.Push (buffer, 0, count) do
                    try
                        onMessage frame
                    with e ->
                        log $"a message failed: {e}"

    /// Ends the connection on `stream`. Closing the stream first fails a write the client left unread, so the wait for the
    /// writer ends.
    let hangUp (stream: NamedPipeServerStream) =
        lock gate (fun () ->
            connected <- false
            outgoing.Clear ())

        try
            stream.Dispose ()
        with e ->
            log $"the last client's stream failed to close: {e.Message}"

        lock gate (fun () ->
            let waited = Stopwatch.StartNew ()

            while writing && waited.ElapsedMilliseconds < 2000L do
                Monitor.Wait (gate, 50) |> ignore

            if writing then
                log "a write to the last client is still pending")

    let serveLoop () =
        let buffer: byte[] = Array.zeroCreate 65536
        let mutable stream = lock gate (fun () -> current)
        // The attempts in a row that failed to create the next stream.
        let mutable failures = 0

        while not stopping.IsCancellationRequested do
            if isNull stream then
                // Each client gets a new stream: a stream whose wait or disconnect failed never accepts another client.
                // While the last instance is still open, Windows refuses the next one, as IOException or as
                // UnauthorizedAccessException, so every failure is retried, at most a second apart.
                match
                    (try
                        Ok (create ())
                     with e ->
                         Error e)
                with
                | Ok fresh ->
                    if failures > 0 then
                        log $"the pipe is created again after {failures} failed attempts"

                    failures <- 0
                    lock gate (fun () -> current <- fresh)
                    stream <- fresh
                | Error e ->
                    if failures = 0 then
                        log $"the pipe waits to be created again: {e.GetType().Name}: {e.Message}"

                    failures <- failures + 1
                    Thread.Sleep (min 1000 (100 * failures))

            if not (isNull stream) then
                try
                    try
                        serve stream buffer
                    with
                    | :? OperationCanceledException
                    | :? ObjectDisposedException -> ()
                    | :? InvalidDataException as e -> log $"the editor sent a frame the protocol refuses, so it is disconnected: {e.Message}"
                    | :? IOException ->
                        // A client that left before the wait, or broke the pipe.
                        Thread.Sleep 50
                    | e ->
                        log $"the connection failed: {e.Message}"
                        Thread.Sleep 100
                finally
                    hangUp stream
                    stream <- null

    /// Runs `loop` on its own thread. The loops handle their own failures; an exception that still escapes ends the
    /// thread with a log line, where it would otherwise end the process.
    let thread (threadName: string) (loop: unit -> unit) =
        Thread (
            (fun () ->
                try
                    loop ()
                with e ->
                    log $"{threadName} stopped: {e}"),
            IsBackground = true,
            Name = threadName
        )

    let writer = thread "preview-pipe-writer" writeLoop
    let reader = thread "preview-pipe-reader" serveLoop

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

    /// <summary>
    /// Writes the frames queued for the connected client, for up to 2 seconds, then closes the pipe. A second call does
    /// nothing.
    /// </summary>
    member _.Dispose() =
        let first =
            lock gate (fun () ->
                let first = not disposed
                disposed <- true
                first)

        if first then
            let flushing = Stopwatch.StartNew ()

            let stream =
                lock gate (fun () ->
                    while connected
                          && (outgoing.Count > 0 || writing)
                          && flushing.ElapsedMilliseconds < 2000L do
                        Monitor.Wait (gate, 50) |> ignore

                    stopped <- true
                    Monitor.PulseAll gate
                    current)

            stopping.Cancel ()

            if not (isNull stream) then
                stream.Dispose ()

            writer.Join 1000 |> ignore
            reader.Join 1000 |> ignore

    interface IDisposable with
        member this.Dispose() =
            this.Dispose ()
