/// The preview host's panel surface, driven as the editor extension drives it: the harness starts with `-panel` and
/// `-pipe`, opens no window, and streams its page through the pipe as frames of pixels.
module Ranvier.View.WebCore.Hmr.Tests.PanelTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Globalization
open System.IO.Pipes
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Threading
open Expecto
open Ranvier.View.Preview
open Ranvier.View.WebCore.Hmr

[<Literal>]
let private Counter = "PreviewLib.Counter.counter"

/// A button, a text field and a scrolled box at fixed places, in `preview/fields`.
[<Literal>]
let private Fields = "PreviewFields.Fields.fields"

/// A pipe name as the extension makes one.
let private pipeName () =
    "ranvier-preview-"
    + Guid.NewGuid().ToString("N").Substring(0, 16)

/// A message of the host: JSON, a frame of pixels with its header, or a binary payload of that length that is not a
/// frame of pixels.
type private Message =
    | Json of JsonElement
    | Pixels of Protocol.PixelsHeader * byte[]
    | Unreadable of int

let private text (message: JsonElement) (name: string) =
    match message.TryGetProperty name with
    | true, value when value.ValueKind = JsonValueKind.String -> value.GetString ()
    | _ -> null

let private describe (message: Message) =
    match message with
    | Json json -> json.GetRawText ()
    | Pixels (h, _) -> $"pixels {h.Seq}: {h.Width}x{h.Height} at {h.X},{h.Y} of {h.FullWidth}x{h.FullHeight}, scale {h.ScaleMilli}"
    | Unreadable length -> $"a binary payload of {length} bytes that is not a frame of pixels"

/// Whether the frame's rectangle is its whole image.
let private isFull (header: Protocol.PixelsHeader) =
    header.X = 0
    && header.Y = 0
    && header.Width = header.FullWidth
    && header.Height = header.FullHeight

/// The extension's end of the pipe: it sends JSON requests and collects the host's messages, in order. It draws each
/// frame of pixels it takes, matched or passed over, on a canvas of the frame's image size, as the webview does.
type private Panel(name: string) =
    let stream =
        new NamedPipeClientStream (
            ".",
            name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous
            ||| PipeOptions.CurrentUserOnly
        )

    let received = new BlockingCollection<Message> ()
    let seen = ResizeArray<string>()
    let mutable lastFrame = 0
    let mutable canvas: byte[] = [||]
    let mutable canvasWidth = 0
    let mutable canvasHeight = 0
    /// The pixels that differed between the canvas and the last full frame of its size, before that frame was drawn,
    /// -1 after a frame of another size; the first of them as "x,y", or "" when none did.
    let mutable fullDiffered = 0
    let mutable firstDiffering = ""

    let draw (header: Protocol.PixelsHeader) (payload: byte[]) =
        if
            header.FullWidth <> canvasWidth
            || header.FullHeight <> canvasHeight
        then
            canvas <- Array.zeroCreate (header.FullWidth * header.FullHeight * 4)
            canvasWidth <- header.FullWidth
            canvasHeight <- header.FullHeight
            fullDiffered <- -1
            firstDiffering <- "a canvas of another size"
        elif isFull header then
            fullDiffered <- 0
            firstDiffering <- ""

            for i in 0 .. header.Width * header.Height - 1 do
                let at = Protocol.Pixels.HeaderSize + i * 4

                if
                    canvas[i * 4] <> payload[at]
                    || canvas[i * 4 + 1] <> payload[at + 1]
                    || canvas[i * 4 + 2] <> payload[at + 2]
                    || canvas[i * 4 + 3] <> payload[at + 3]
                then
                    if fullDiffered = 0 then
                        firstDiffering <- $"{i % header.Width},{i / header.Width}"

                    fullDiffered <- fullDiffered + 1

        for row in 0 .. header.Height - 1 do
            Array.blit
                payload
                (Protocol.Pixels.HeaderSize
                 + row * header.Width * 4)
                canvas
                (((header.Y + row) * header.FullWidth + header.X)
                 * 4)
                (header.Width * 4)

    do stream.Connect 30000

    let reader =
        Thread (
            (fun () ->
                let frames = Protocol.FrameReader ()
                let buffer: byte[] = Array.zeroCreate 65536

                try
                    try
                        let mutable count = stream.Read (buffer, 0, buffer.Length)

                        while count > 0 do
                            for frame in frames.Push (buffer, 0, count) do
                                match frame with
                                | Protocol.Json json ->
                                    use document = JsonDocument.Parse json
                                    received.Add (Json (document.RootElement.Clone ()))
                                | Protocol.Binary payload ->
                                    match Protocol.Pixels.header payload with
                                    | Some header -> received.Add (Pixels (header, payload))
                                    | None -> received.Add (Unreadable payload.Length)

                            count <- stream.Read (buffer, 0, buffer.Length)
                    with _ ->
                        ()
                finally
                    received.CompleteAdding ()),
            IsBackground = true,
            Name = "panel-reader"
        )

    do reader.Start ()

    /// Sends a JSON message.
    member _.Send(message: string) =
        let bytes = Protocol.Frame.encode (Protocol.Json message)
        stream.Write (bytes, 0, bytes.Length)
        stream.Flush ()

    /// The next message that `matches`, passing over the others, within `seconds`; None when none comes.
    member _.TryNext (seconds: float) (matches: Message -> bool) : Message option =
        let deadline = DateTime.UtcNow.AddSeconds seconds
        let mutable found = None
        let mutable ended = false

        while found.IsNone && not ended do
            let left = int (max 0.0 (deadline - DateTime.UtcNow).TotalMilliseconds)
            let mutable message = Unchecked.defaultof<Message>

            if left > 0 && received.TryTake (&message, left) then
                seen.Add (describe message)

                match message with
                | Pixels (header, payload) ->
                    lastFrame <- header.Seq
                    draw header payload
                | _ -> ()

                if matches message then
                    found <- Some message
            else
                ended <- true

        found

    /// The number of the last frame of pixels taken, matched or passed over; 0 before the first.
    member _.LastFrame = lastFrame

    /// The canvas's pixel at `x`, `y` device pixels, as R, G, B and A.
    member _.Pixel (x: int) (y: int) =
        let at = (y * canvasWidth + x) * 4
        struct (canvas[at], canvas[at + 1], canvas[at + 2], canvas[at + 3])

    /// The pixels that differed between the canvas and the last full frame of the canvas's size, before that frame was
    /// drawn, and the first of them as "x,y".
    member _.FullDiffered = struct (fullDiffered, firstDiffering)

    /// The next message that `matches`, passing over the others, within `seconds`.
    member this.Next (what: string) (seconds: float) (matches: Message -> bool) : Message =
        match this.TryNext seconds matches with
        | Some message -> message
        | None ->
            let why =
                if received.IsCompleted then
                    "the pipe closed"
                else
                    $"{seconds} s passed"

            failwith $"{what}: not received; {why}. Received so far:{Environment.NewLine}{String.Join (Environment.NewLine, seen)}"

    interface IDisposable with
        member _.Dispose() =
            stream.Dispose ()

/// Starts the harness of `previewed` with `-panel`, the component `key` open, a new pipe and the arguments `extra`, and
/// runs `body` with the pipe's name. The host is killed when it still runs afterwards; a failure carries the host's
/// log, and keeps the scratch copy.
let private withPanelOn (previewed: Host.Previewed) (key: string) (extra: string list) (body: string -> unit) =
    let name = pipeName ()
    let host = Host.startPanelOf previewed extra key name
    let mutable passed = false

    try
        try
            body name
            passed <- true

            // RANVIER_HMR_TEST_LOG=1 prints the host's log of a passing run.
            if Environment.GetEnvironmentVariable "RANVIER_HMR_TEST_LOG" = "1" then
                Console.WriteLine host.Log
        with e ->
            failwith $"{e.Message}{Environment.NewLine}Host log:{Environment.NewLine}{host.Log}{Environment.NewLine}Scratch copy: {host.Scratch}"
    finally
        Host.stop passed host

/// Runs `body` as `withPanelOn` does, with the counter of `preview/lib` open.
let private withPanel (extra: string list) (body: string -> unit) =
    withPanelOn Host.previewLib Counter extra body

/// Runs `body` as `withPanelOn` does, with the controls of `preview/fields` open.
let private withFields (extra: string list) (body: string -> unit) =
    withPanelOn Host.previewFields Fields extra body

let private isJson (t: string) (message: Message) =
    match message with
    | Json json -> text json "t" = t
    | _ -> false

let private isPixels (message: Message) =
    match message with
    | Pixels _ -> true
    | _ -> false

/// The status that ends the host's warm-up.
let private isReady (message: Message) =
    match message with
    | Json json ->
        text json "t" = "status"
        && text json "state" = "ready"
    | _ -> false

/// The status of the component `key`, which `-open` names.
let private isOpenedOf (key: string) (message: Message) =
    match message with
    | Json json ->
        text json "t" = "status"
        && (text json "detail").StartsWith $"open: opened {key}"
    | _ -> false

/// The status of the counter, which `-open` names.
let private isOpened (message: Message) =
    isOpenedOf Counter message

/// The next frame of pixels, within 30 s.
let private nextFrame (panel: Panel) (what: string) : Protocol.PixelsHeader * byte[] =
    match panel.Next what 30.0 isPixels with
    | Pixels (header, payload) -> header, payload
    | other -> failwith $"{what}: {describe other}"

/// Fails when a frame of pixels comes within `seconds`.
let private expectNoFrame (panel: Panel) (what: string) (seconds: float) =
    match panel.TryNext seconds isPixels with
    | Some frame -> failwith $"{what}: {describe frame}"
    | None -> ()

/// Fails unless `header` is a full frame of `width` by `height` device pixels at `scaleMilli` thousandths.
let private expectFull (width: int) (height: int) (scaleMilli: int) (what: string) (header: Protocol.PixelsHeader) =
    Expect.equal
        (header.X, header.Y, header.Width, header.Height, header.FullWidth, header.FullHeight, header.ScaleMilli)
        (0, 0, width, height, width, height, scaleMilli)
        $"{what}: a full frame of {width}x{height} at {scaleMilli}"

/// Whether the frame's rectangle holds more than one colour.
let private varied (header: Protocol.PixelsHeader) (payload: byte[]) =
    let start = Protocol.Pixels.HeaderSize
    let length = header.Width * header.Height * 4
    let mutable i = start + 4
    let mutable other = false

    while not other && i < start + length do
        other <-
            payload[i] <> payload[start]
            || payload[i + 1] <> payload[start + 1]
            || payload[i + 2] <> payload[start + 2]
            || payload[i + 3] <> payload[start + 3]

        i <- i + 4

    other

let private drawn (seq: int) =
    $$"""{"t":"drawn","seq":{{seq}}}"""

let private resize (width: int) (height: int) (scale: float) =
    let scale = scale.ToString CultureInfo.InvariantCulture
    $$"""{"t":"resize","width":{{width}},"height":{{height}},"scale":{{scale}}}"""

/// Answers the frames taken so far, then each frame that comes, with `drawn`, until none comes for half a second; fails
/// when frames still come after 10 s.
let private settle (panel: Panel) =
    if panel.LastFrame > 0 then
        panel.Send (drawn panel.LastFrame)

    let settling = Stopwatch.StartNew ()
    let mutable going = true

    while going do
        if settling.Elapsed.TotalSeconds > 10.0 then
            failwith "frames still come 10 s on: the page does not settle"

        match panel.TryNext 0.5 isPixels with
        | Some (Pixels (header, _)) -> panel.Send (drawn header.Seq)
        | _ -> going <- false

let private setCount (count: int) =
    $$"""{"t":"set","path":"count","value":"{{count}}"}"""

/// Fails unless `header` is a frame of part of an image of `width` by `height` device pixels at `scaleMilli`.
let private expectPartial (width: int) (height: int) (scaleMilli: int) (what: string) (header: Protocol.PixelsHeader) =
    Expect.equal (header.FullWidth, header.FullHeight, header.ScaleMilli) (width, height, scaleMilli) $"{what}: the image and the scale"
    Expect.isGreaterThan (header.Width * header.Height) 0 $"{what}: a rectangle with pixels"
    Expect.isLessThan (header.Width * header.Height) (width * height) $"{what}: a rectangle smaller than the image"

    Expect.isTrue
        (header.X + header.Width <= width
         && header.Y + header.Height <= height)
        $"{what}: a rectangle inside the image"

/// Asks for a repaint and fails unless the full frame it brings, of the canvas's size, equals the canvas the frames
/// before it drew; answers it.
let private expectRepaint (panel: Panel) (what: string) =
    panel.Send """{"t":"repaint"}"""

    match
        panel.Next $"the frame of the repaint after {what}" 30.0 (fun m ->
            match m with
            | Pixels (header, _) -> isFull header
            | _ -> false)
    with
    | Pixels (header, _) ->
        let struct (differed, first) = panel.FullDiffered
        Expect.equal differed 0 $"{what}: the pixels the frames drew that differ from a repaint, the first at {first}"
        panel.Send (drawn header.Seq)
    | other -> failwith $"{what}: {describe other}"

/// The next message that `matches`, within `seconds`, answering with `drawn` each frame of pixels passed over.
let private nextAnswering (panel: Panel) (what: string) (seconds: float) (matches: Message -> bool) : Message =
    panel.Next what seconds (fun message ->
        match message with
        | _ when matches message -> true
        | Pixels (header, _) ->
            panel.Send (drawn header.Seq)
            false
        | _ -> false)

/// The modifier bit of the editing shortcuts: Meta on macOS, Control elsewhere.
let private command = if OperatingSystem.IsMacOS () then 8 else 2

let private mouse (action: string) (x: float) (y: float) (button: int) (clicks: int) =
    JsonSerializer.Serialize
        {|
            t = "mouse"
            action = action
            x = x
            y = y
            button = button
            clicks = clicks
        |}

/// A left button's press and release at `x`, `y`.
let private click (panel: Panel) (x: float) (y: float) =
    panel.Send (mouse "down" x y 0 1)
    panel.Send (mouse "up" x y 0 1)

let private key (action: string) (name: string) (code: string) (typed: string) (modifiers: int) =
    JsonSerializer.Serialize
        {|
            t = "key"
            action = action
            key = name
            code = code
            text = typed
            modifiers = modifiers
        |}

/// A key's press and release with the modifier bits `modifiers`.
let private press (panel: Panel) (name: string) (code: string) (modifiers: int) =
    panel.Send (key "down" name code "" modifiers)
    panel.Send (key "up" name code "" modifiers)

/// A key that types `typed`: down, char and up.
let private typeKey (panel: Panel) (name: string) (code: string) (typed: string) =
    panel.Send (key "down" name code "" 0)
    panel.Send (key "char" name code typed 0)
    panel.Send (key "up" name code "" 0)

let private isCursor (name: string) (message: Message) =
    match message with
    | Json json ->
        text json "t" = "cursor"
        && text json "cursor" = name
    | _ -> false

let private isKnob (path: string) (value: string) (message: Message) =
    match message with
    | Json json ->
        text json "t" = "knob"
        && text json "path" = path
        && text json "value" = value
    | _ -> false

/// The knob `text` of the controls, whose JSON text is the string `value`.
let private isText (value: string) (message: Message) =
    match message with
    | Json json when
        text json "t" = "knob"
        && text json "path" = "text"
        ->
        use document = JsonDocument.Parse (text json "value")

        document.RootElement.ValueKind = JsonValueKind.String
        && document.RootElement.GetString () = value
    | _ -> false

/// Runs `body` on a thread of its own with the stack WebKit needs, the page host's thread, and rethrows its failure.
let private onHostThread (body: unit -> unit) =
    let mutable failure: ExceptionDispatchInfo = null

    let thread =
        Thread (
            (fun () ->
                try
                    body ()
                with e ->
                    failure <- ExceptionDispatchInfo.Capture e),
            64 * 1024 * 1024
        )

    thread.Start ()
    thread.Join ()

    if not (isNull failure) then
        failure.Throw ()

/// Whether the frame's rectangle holds the device pixels from `x0`, `y0` to `x1`, `y1`.
let private covers (x0: int, y0: int, x1: int, y1: int) (message: Message) =
    match message with
    | Pixels (header, _) ->
        header.X <= x0
        && header.Y <= y0
        && header.X + header.Width >= x1
        && header.Y + header.Height >= y1
    | _ -> false

[<Tests>]
let tests =
    testSequenced
    <| testList
        "PreviewPanel"
        [
            testCase "a full frame stays under the payload limit and 8192 device pixels a side, by a lower scale"
            <| fun () ->
                let limit = float (Protocol.MaxPayload - Protocol.Pixels.HeaderSize)

                let bytes (width: int) (height: int) (scale: float) =
                    Math.Ceiling (float width * scale)
                    * Math.Ceiling (float height * scale)
                    * 4.0

                Expect.equal (PanelFrame.scaleFor 480 640 2.0) 2.0 "a frame that fits keeps its scale"
                Expect.equal (PanelFrame.scaleFor 300 200 1.5) 1.5 "a scale between steps, when it fits"

                let large = PanelFrame.scaleFor 8192 8192 1.0
                Expect.isLessThan large 1.0 "8192x8192 at 1 is over 64 MiB"
                Expect.isLessThanOrEqual (bytes 8192 8192 large) limit "the lowered scale fits"
                Expect.isFalse (PanelFrame.fits 8192 8192 (large + 1.0 / 64.0)) "the largest step of 1/64 that fits"
                Expect.equal (PanelFrame.scaleFor 8192 8192 8.0) large "from the largest scale too"
                Expect.equal (PanelFrame.scaleFor 16 8192 8.0) 1.0 "a side of at most 8192 device pixels"
                Expect.equal (PanelFrame.scaleFor 8192 8192 0.25) 0.25 "the smallest scale"

            testCase "a dirty rectangle in device pixels is the CSS one times the scale, rounded outward and clipped to the image"
            <| fun () ->
                Expect.equal (PanelFrame.deviceRect 1.5 600 400 (struct (2, 4, 10, 6))) (struct (3, 6, 18, 15)) "times 1.5"
                Expect.equal (PanelFrame.deviceRect 1.25 600 400 (struct (1, 1, 1, 1))) (struct (1, 1, 3, 3)) "rounded outward"
                Expect.equal (PanelFrame.deviceRect 2.0 600 400 (struct (290, 190, 20, 20))) (struct (580, 380, 600, 400)) "clipped"

            testCase "a cursor of the page is its CSS name, and default outside the table; a coordinate is the pixel it falls in"
            <| fun () ->
                let names =
                    [ 0; 1; 2; 3; 4; 13; 20; 34; 35; -1; 99 ]
                    |> List.map PanelInput.cursorName

                Expect.equal
                    names
                    [
                        "default"
                        "pointer"
                        "text"
                        "vertical-text"
                        "crosshair"
                        "copy"
                        "none"
                        "nwse-resize"
                        "default"
                        "default"
                        "default"
                    ]
                    "the names"

                Expect.equal
                    (List.map PanelInput.pixel [ 40.7; 40.0; -1.0; -0.5; 1e12; -1e12 ])
                    [ 40; 40; -1; -1; Int32.MaxValue; Int32.MinValue ]
                    "rounded down, and held to the int range"

            testCase "a paste's text reaches a focused field within the paste, and a Control+V after it pastes nothing"
            <| fun () ->
                onHostThread (fun () ->
                    use surface =
                        new PanelSurface (240, 180, (fun _ _ -> ()), (fun () -> 0), (fun () -> false))

                    let host = surface.Host

                    let field =
                        unbox<Ranvier.Dom.HTMLTextAreaElement>(host.Document.createElement "textarea")

                    host.Document.body.appendChild field |> ignore
                    host.SetFocused true
                    field.focus ()

                    surface.Input (Request.Paste "xy")
                    Expect.equal field.value "xy" "the text, read while the paste shortcut's keys run"

                    surface.Input (Request.Key (0, "v", "KeyV", "", PanelInput.pasteModifier, false))
                    surface.Input (Request.Key (1, "v", "KeyV", "", PanelInput.pasteModifier, false))
                    Expect.equal field.value "xy" "the field after a Control+V that follows the paste")

            testCase
                "with -panel, hello says panel, the first frame after ready is full at -size and scale 1, a resize gives a full frame at its size and scale, and a reconnect starts again at 1"
            <| fun () ->
                withPanel [ "-size"; "240x180" ] (fun name ->
                    using (new Panel (name)) (fun panel ->
                        match panel.Next "the greeting" 30.0 (fun _ -> true) with
                        | Json hello ->
                            Expect.equal (text hello "t") "hello" "the first message is hello"
                            Expect.equal (text hello "surface") "panel" "the surface"
                        | other -> failwith $"the first message: {describe other}"

                        match panel.Next "the status that ends the warm-up" 90.0 (fun m -> isReady m || isPixels m) with
                        | Pixels _ as frame -> failwith $"a frame came before ready: {describe frame}"
                        | _ -> ()

                        let first, payload = nextFrame panel "the first frame"
                        Expect.equal first.Seq 1 "the first frame's number"
                        expectFull 240 180 1000 "the first frame" first
                        Expect.isTrue (varied first payload) "the first frame shows the counter: more than one colour"

                        panel.Send (drawn first.Seq)
                        panel.Send (resize 300 200 2.0)
                        let resized, _ = nextFrame panel "the frame of the resize"
                        expectFull 600 400 2000 "the frame of the resize" resized
                        Expect.equal resized.Seq (first.Seq + 1) "the next number")

                    using (new Panel (name)) (fun panel ->
                        panel.Next "the greeting of the second connection" 30.0 (isJson "hello")
                        |> ignore

                        let again, _ = nextFrame panel "the first frame of the second connection"
                        Expect.equal again.Seq 1 "a connection's frames start at 1"
                        expectFull 600 400 2000 "the first frame of the second connection" again))

            testCase
                "with -panel, a knob sends a partial frame at scale 1 and at scale 2, changes held by two unanswered frames go in one frame, and the frames draw what a repaint shows"
            <| fun () ->
                withPanel [ "-size"; "240x180" ] (fun name ->
                    use panel = new Panel (name)

                    panel.Next "the status of -open" 90.0 isOpened
                    |> ignore

                    settle panel

                    panel.Send (setCount 5)
                    let changed, _ = nextFrame panel "the frame of count 5"
                    expectPartial 240 180 1000 "the frame of count 5" changed
                    panel.Send (drawn changed.Seq)
                    expectRepaint panel "count 5"

                    panel.Send (resize 300 200 2.0)
                    let resized, _ = nextFrame panel "the frame of the resize"
                    expectFull 600 400 2000 "the frame of the resize" resized
                    panel.Send (drawn resized.Seq)

                    panel.Send (setCount 6)
                    let doubled, _ = nextFrame panel "the frame of count 6 at scale 2"
                    expectPartial 600 400 2000 "the frame of count 6 at scale 2" doubled

                    Expect.equal
                        (doubled.X % 2, doubled.Y % 2, doubled.Width % 2, doubled.Height % 2)
                        (0, 0, 0, 0)
                        $"a CSS rectangle times 2: {doubled}"

                    panel.Send (drawn doubled.Seq)
                    expectRepaint panel "count 6 at scale 2"

                    panel.Send (setCount 7)
                    let first, _ = nextFrame panel "the frame of count 7"
                    panel.Send (setCount 8)
                    let second, _ = nextFrame panel "the frame of count 8"
                    Expect.equal second.Seq (first.Seq + 1) "the frame of count 8 goes with one unanswered"

                    panel.Send (setCount 9)
                    panel.Send """{"t":"set","path":"label","value":"\"Taps\""}"""
                    expectNoFrame panel "a frame while two are unanswered" 1.0

                    panel.Send (drawn second.Seq)
                    let joined, _ = nextFrame panel "the frame of the count and the label"
                    Expect.equal joined.Seq (second.Seq + 1) "the frame after the drawn"
                    Expect.equal (joined.FullWidth, joined.FullHeight, joined.ScaleMilli) (600, 400, 2000) "the image and the scale"
                    expectNoFrame panel "a second frame for the count and the label" 0.5
                    expectRepaint panel "the count and the label")

            testCase "the pipe numbers its clients, and a frame sent on a connection reaches that client alone"
            <| fun () ->
                let name = pipeName ()

                use server =
                    new PreviewPipe (name, (fun () -> [ Protocol.Json """{"t":"hello"}""" ]), ignore)

                Expect.equal server.Connection 0 "no client yet"

                let connection (what: string) (expected: int) =
                    let waited = Stopwatch.StartNew ()

                    while server.Connection <> expected
                          && waited.Elapsed.TotalSeconds < 10.0 do
                        Thread.Sleep 10

                    Expect.equal server.Connection expected what

                let knobTo (panel: Panel) =
                    match panel.Next "a frame sent on a connection" 10.0 (isJson "knob") with
                    | Json knob -> knob.GetProperty("to").GetInt32()
                    | other -> failwith (describe other)

                using (new Panel (name)) (fun first ->
                    first.Next "the greeting" 10.0 (isJson "hello")
                    |> ignore

                    connection "the first client" 1
                    server.SendOn (2, Protocol.Json """{"t":"knob","to":2}""")
                    server.SendOn (1, Protocol.Json """{"t":"knob","to":1}""")
                    Expect.equal (knobTo first) 1 "the first client takes the frame of its connection alone")

                connection "no client once the first has gone" 0

                using (new Panel (name)) (fun second ->
                    second.Next "the greeting" 10.0 (isJson "hello")
                    |> ignore

                    connection "the second client" 2
                    server.SendOn (1, Protocol.Json """{"t":"knob","to":1}""")
                    server.SendOn (2, Protocol.Json """{"t":"knob","to":2}""")
                    Expect.equal (knobTo second) 2 "the second client takes the frame of its connection alone")

            testCase "with -panel, two unanswered frames hold the next until a drawn, and a repaint sends a full frame at once"
            <| fun () ->
                withPanel [ "-size"; "240x180" ] (fun name ->
                    use panel = new Panel (name)

                    panel.Next "the status of -open" 90.0 isOpened
                    |> ignore

                    settle panel

                    panel.Send (resize 300 200 2.0)
                    let first, _ = nextFrame panel "the frame of the first resize"
                    expectFull 600 400 2000 "the frame of the first resize" first

                    panel.Send (resize 320 240 1.0)
                    let second, _ = nextFrame panel "the frame of the second resize"
                    expectFull 320 240 1000 "the frame of the second resize" second
                    Expect.equal second.Seq (first.Seq + 1) "the second frame's number"

                    panel.Send (resize 200 160 1.0)
                    expectNoFrame panel "a third frame while two are unanswered" 1.0

                    panel.Send (drawn second.Seq)
                    let third, _ = nextFrame panel "the frame a drawn lets through"
                    Expect.equal third.Seq (second.Seq + 1) "the third frame's number"
                    expectFull 200 160 1000 "the frame a drawn lets through" third

                    panel.Send (resize 220 170 1.0)
                    let fourth, _ = nextFrame panel "the frame of the fourth resize"
                    expectFull 220 170 1000 "the frame of the fourth resize" fourth

                    panel.Send (resize 240 180 1.0)
                    expectNoFrame panel "a frame while two are unanswered again" 1.0

                    panel.Send """{"t":"repaint"}"""
                    let repainted, _ = nextFrame panel "the frame of the repaint"
                    Expect.equal repainted.Seq (fourth.Seq + 1) "a repaint keeps the numbers going"
                    expectFull 240 180 1000 "the frame of the repaint" repainted
                    expectNoFrame panel "a second frame for the repaint" 0.5)

            testCase
                "with -panel, the cursor follows the page over a button and off it, a click counts and sends a frame over the button, a wheel scrolls a box, and a new connection gets the cursor"
            <| fun () ->
                withFields [ "-size"; "240x180" ] (fun name ->
                    using (new Panel (name)) (fun panel ->
                        panel.Next "the status of -open" 90.0 (isOpenedOf Fields)
                        |> ignore

                        settle panel

                        panel.Send (mouse "move" 40.5 25.5 -1 0)

                        nextAnswering panel "the cursor over the button" 30.0 (isCursor "pointer")
                        |> ignore

                        click panel 40.5 25.5

                        nextAnswering panel "count 1" 30.0 (isKnob "count" "1")
                        |> ignore

                        match nextAnswering panel "a frame over the button" 30.0 (covers (10, 10, 70, 40)) with
                        | Pixels (header, _) -> panel.Send (drawn header.Seq)
                        | other -> failwith (describe other)

                        panel.Send (mouse "move" 200.0 170.0 -1 0)

                        nextAnswering panel "the cursor off the button" 30.0 (isCursor "default")
                        |> ignore

                        settle panel
                        let before = panel.Pixel 60 120

                        panel.Send """{"t":"wheel","x":60,"y":120,"dx":0,"dy":40}"""

                        let scrolling = Stopwatch.StartNew ()

                        while panel.Pixel 60 120 = before do
                            if scrolling.Elapsed.TotalSeconds > 10.0 then
                                failwith $"the box shows %A{before} at 60,120 10 s after a wheel over it"

                            match panel.TryNext 0.5 isPixels with
                            | Some (Pixels (header, _)) -> panel.Send (drawn header.Seq)
                            | _ -> ()

                        panel.Send (mouse "move" 40.0 25.0 -1 0)

                        nextAnswering panel "the cursor over the button again" 30.0 (isCursor "pointer")
                        |> ignore)

                    using (new Panel (name)) (fun panel ->
                        nextAnswering panel "the cursor of the second connection" 30.0 (isCursor "pointer")
                        |> ignore))

            testCase "with -panel, keys, a paste and a composition edit a focused field, and a copy of its text reaches the editor"
            <| fun () ->
                withFields [ "-size"; "240x180" ] (fun name ->
                    use panel = new Panel (name)

                    panel.Next "the status of -open" 90.0 (isOpenedOf Fields)
                    |> ignore

                    settle panel
                    panel.Send """{"t":"focus","focused":true}"""
                    click panel 100.0 62.0
                    typeKey panel "a" "KeyA" "a"

                    nextAnswering panel "the text a" 30.0 (isText "a")
                    |> ignore

                    panel.Send """{"t":"paste","text":"xy"}"""

                    nextAnswering panel "the text axy" 30.0 (isText "axy")
                    |> ignore

                    panel.Send """{"t":"compose","action":"update","text":"ka","start":2,"end":2}"""
                    panel.Send """{"t":"compose","action":"commit","text":"か"}"""

                    nextAnswering panel "the text axyか" 30.0 (isText "axyか")
                    |> ignore

                    press panel "a" "KeyA" command
                    press panel "c" "KeyC" command

                    nextAnswering panel "the copy" 30.0 (fun m ->
                        match m with
                        | Json json ->
                            text json "t" = "clipboard"
                            && text json "text" = "axyか"
                        | _ -> false)
                    |> ignore)
        ]
