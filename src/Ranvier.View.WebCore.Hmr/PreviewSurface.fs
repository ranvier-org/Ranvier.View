namespace Ranvier.View.WebCore.Hmr

// What the preview host draws on: an SDL window, or a page with no window that streams its frames to the editor.

open System
open System.Diagnostics
open Microsoft.FSharp.NativeInterop
open SDL
open Ranvier.View.Preview
open Ranvier.View.WebCore
open Ranvier.View.WebCore.Sdl

#nowarn "9"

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

/// <summary>The sizes of the panel's frames of pixels.</summary>
module internal PanelFrame =
    /// <summary>The most bytes of pixels a full frame carries: a frame payload less the pixels header.</summary>
    [<Literal>]
    let MaxPixelBytes = Protocol.MaxPayload - Protocol.Pixels.HeaderSize

    /// <summary>
    /// Whether a full frame of a page of <c>width</c> by <c>height</c> CSS pixels at the device scale <c>scale</c> fits
    /// in <c>MaxPixelBytes</c>, with each side at most <c>PreviewMode.MaxSide</c> device pixels.
    /// </summary>
    let fits (width: int) (height: int) (scale: float) : bool =
        let side (css: int) =
            Math.Ceiling (float css * scale)

        side width <= float PreviewMode.MaxSide
        && side height <= float PreviewMode.MaxSide
        && side width * side height * 4.0
           <= float MaxPixelBytes

    /// <summary>
    /// <c>scale</c> when a full frame of a page of <c>width</c> by <c>height</c> CSS pixels <c>fits</c> at it; otherwise
    /// the largest multiple of 1/64 below it at which the frame fits, and 0.25 at the least.
    /// </summary>
    let scaleFor (width: int) (height: int) (scale: float) : float =
        if fits width height scale then
            scale
        else
            let mutable lowered = Math.Floor (scale * 64.0) / 64.0

            while lowered > 0.25 && not (fits width height lowered) do
                lowered <- lowered - 1.0 / 64.0

            max 0.25 lowered

    /// <summary>
    /// The edges, left, top, right and bottom, of the device pixels the CSS rectangle <c>x</c>, <c>y</c>, <c>width</c>,
    /// <c>height</c> covers at the device scale <c>scale</c>, within an image of <c>fullWidth</c> by <c>fullHeight</c>
    /// device pixels.
    /// </summary>
    let deviceRect (scale: float) (fullWidth: int) (fullHeight: int) (struct (x: int, y: int, width: int, height: int)) =
        let start (css: int) (limit: int) =
            Math.Clamp (int (Math.Floor (float css * scale)), 0, limit)

        let finish (css: int) (limit: int) =
            Math.Clamp (int (Math.Ceiling (float css * scale)), 0, limit)

        struct (start x fullWidth, start y fullHeight, finish (x + width) fullWidth, finish (y + height) fullHeight)

/// <summary>The panel's input, as the page host takes it.</summary>
module internal PanelInput =
    /// <summary>
    /// The CSS cursor name of an <c>RV_CURSOR_*</c> value, as the SDL window's cursors show them; <c>default</c> for a
    /// value outside the table, an image cursor among them.
    /// </summary>
    let cursorName (value: int) : string =
        match value with
        | 1 -> "pointer"
        | 2 -> "text"
        | 3 -> "vertical-text"
        | 4 -> "crosshair"
        | 5 -> "move"
        | 6 -> "all-scroll"
        | 7 -> "wait"
        | 8 -> "progress"
        | 9 -> "help"
        | 10 -> "context-menu"
        | 11 -> "cell"
        | 12 -> "alias"
        | 13 -> "copy"
        | 14 -> "no-drop"
        | 15 -> "not-allowed"
        | 16 -> "grab"
        | 17 -> "grabbing"
        | 18 -> "zoom-in"
        | 19 -> "zoom-out"
        | 20 -> "none"
        | 21 -> "col-resize"
        | 22 -> "row-resize"
        | 23 -> "n-resize"
        | 24 -> "e-resize"
        | 25 -> "s-resize"
        | 26 -> "w-resize"
        | 27 -> "ne-resize"
        | 28 -> "nw-resize"
        | 29 -> "se-resize"
        | 30 -> "sw-resize"
        | 31 -> "ew-resize"
        | 32 -> "ns-resize"
        | 33 -> "nesw-resize"
        | 34 -> "nwse-resize"
        | _ -> "default"

    /// <summary>
    /// The CSS pixel a request's coordinate falls in, as the SDL window rounds its pointer down; held to the int range.
    /// </summary>
    let pixel (value: float) : int =
        int (Math.Floor (Math.Clamp (value, float Int32.MinValue, float Int32.MaxValue)))

    /// <summary>The modifier bit of the paste shortcut: Meta on macOS, Control elsewhere.</summary>
    let pasteModifier: int = if OperatingSystem.IsMacOS () then 8 else 2

/// <summary>
/// The surface the dev host mounts its page on and steps each turn. Every member except <c>Dispose</c> belongs to the
/// surface's thread.
/// </summary>
[<AbstractClass>]
type internal PreviewSurface() =
    /// <summary>The page host.</summary>
    abstract Host: WebCoreHost

    /// <summary>Runs one turn of the surface's loop, waiting up to <c>timeout</c> milliseconds; false once it is closed.</summary>
    abstract Step: timeout: int -> bool

    /// <summary>The title shown to the user.</summary>
    abstract Title: string with get, set

    /// <summary>Closes the surface, which ends <c>Step</c>.</summary>
    abstract Close: unit -> unit

    /// <summary>Brings the surface to the user's attention.</summary>
    abstract Raise: unit -> unit

    /// <summary>
    /// Sizes the page to <c>width</c> by <c>height</c> CSS pixels at the device scale <c>scale</c>. A window ignores
    /// <c>scale</c>: it takes its scale from the display.
    /// </summary>
    abstract Resize: width: int * height: int * scale: float -> unit

    /// <summary>Device pixels per CSS pixel.</summary>
    abstract DeviceScale: float

    /// <summary>The rendered pixels: width and height in device pixels, and RGBA bytes.</summary>
    abstract ReadPixels: unit -> struct (int * int * byte array)

    /// <summary>
    /// The editor drew the frame numbered <c>seq</c> of its connection numbered <c>connection</c>, and the frames
    /// before it. A window ignores it.
    /// </summary>
    abstract Drawn: connection: int * seq: int -> unit

    /// <summary>Makes the next paint full, and sends it without waiting for <c>drawn</c>. A window ignores it.</summary>
    abstract Repaint: unit -> unit

    /// <summary>
    /// Passes an input request of the editor's panel (<c>Mouse</c>, <c>Wheel</c>, <c>Key</c>, <c>Focus</c>,
    /// <c>Compose</c> or <c>Paste</c>) to the page. A window ignores it.
    /// </summary>
    abstract Input: request: Request -> unit

    /// <summary><c>"window"</c> or <c>"panel"</c>, as the hello reports it.</summary>
    abstract Surface: string

    /// <summary>Releases the surface and what it owns.</summary>
    abstract Dispose: unit -> unit

    interface IDisposable with
        member this.Dispose() =
            this.Dispose ()

/// <summary>The surface that is an SDL window. Disposing it disposes the window.</summary>
type internal WindowSurface(window: Window) =
    inherit PreviewSurface()
    override _.Host = window.Host

    override _.Step timeout =
        window.Step (timeout = timeout)

    override _.Title
        with get () = window.Title
        and set value = window.Title <- value

    override _.Close() =
        window.Close ()

    override _.Raise() =
        window.Raise ()

    override _.Resize(width, height, _) =
        PreviewWindow.resize window width height

    override _.DeviceScale = window.DeviceScale

    override _.ReadPixels() =
        window.ReadPixels ()

    override _.Drawn(_, _) = ()

    override _.Repaint() = ()

    override _.Input _ = ()

    override _.Surface = "window"

    override _.Dispose() =
        (window :> IDisposable).Dispose()

/// <summary>
/// The surface that streams the page to the editor: a page host with no window, painted into an RGBA image whose
/// changed rectangles go to the editor as frames of pixels. The host runs a frame at most every 16 ms, and at most 2
/// frames of pixels wait for the editor's <c>drawn</c>; the rectangles painted meanwhile join into the next frame.
/// </summary>
/// <remarks>
/// <para>
/// <c>send connection frame</c> queues a frame for the editor's connection numbered <c>connection</c>, and drops it for
/// any other. <c>listener</c> gives the number of the editor's connection while the editor takes frames, and 0
/// otherwise, when nothing is painted. A new number makes the next paint full and numbers the frames from 1 again.
/// <c>pending</c> tells whether work outside the host waits for the surface's thread; it ends a step's wait. The page
/// starts at the device scale 1, and unfocused.
/// </para>
/// <para>
/// The editor's connection gets the page's cursor as <c>cursor</c> when it changes after input or a frame, and once
/// after its first frame; and the text the page copies as <c>clipboard</c>. A paste reads the text of the editor's last
/// <c>paste</c>. The surface belongs to the thread that creates it.
/// </para>
/// </remarks>
type internal PanelSurface(width: int, height: int, send: int -> Protocol.Frame -> unit, listener: unit -> int, pending: unit -> bool) =
    inherit PreviewSurface()

    let host = WebCoreHost.Create (width, height)
    let clock = Stopwatch.StartNew ()
    let mutable title = ""
    let mutable closed = false
    let mutable scale = 1.0

    /// The image the frames copy their pixels from, its size in device pixels and the device scale of its last full
    /// paint.
    let mutable image: byte[] = null
    let mutable imageWidth = 0
    let mutable imageHeight = 0
    let mutable imageScale = 1.0
    /// Whether the next paint is full.
    let mutable full = true

    /// The edges of the union of the rectangles painted and not yet sent, in device pixels; empty while
    /// <c>right</c> is 0.
    let mutable left = 0
    let mutable top = 0
    let mutable right = 0
    let mutable bottom = 0

    /// The connection the frames go to, whether it took frames when last asked, and the numbers of the last frame sent
    /// to it and of the last frame it drew.
    let mutable connection = 0
    let mutable live = false
    let mutable sent = 0
    let mutable answered = 0
    /// The clock's milliseconds at the last host frame.
    let mutable lastFrame = -1000.0
    /// The <c>RV_CURSOR_*</c> value last sent to the connection; -1 until one is.
    let mutable cursorSent = -1
    /// The text of the editor's last paste, which the page's pastes read; null before the first.
    let mutable pasted: string = null

    let log (s: string) =
        Console.WriteLine ("[hmr] panel: " + s)

    let forget () =
        left <- 0
        top <- 0
        right <- 0
        bottom <- 0

    /// Asks <c>listener</c> for the editor's connection. A connection the frames have not gone to numbers them from 1
    /// again, with a full paint, and gets the cursor after it.
    let follow () =
        let current = listener ()

        if current <> 0 && current <> connection then
            connection <- current
            sent <- 0
            answered <- 0
            full <- true
            cursorSent <- -1
            forget ()

        live <- current <> 0

    /// Sends the page's cursor while the editor takes frames, when it is not the one last sent.
    let sendCursor () =
        if live then
            let current = host.Cursor

            if current <> cursorSent then
                cursorSent <- current
                send connection (PreviewMessage.frame (PreviewMessage.cursor (PanelInput.cursorName current)))

    /// Sends the union as a frame while the editor takes frames and fewer than 2 frames are unanswered.
    let sendUnion () =
        if live && right > 0 && sent - answered < 2 then
            sent <- sent + 1

            let header: Protocol.PixelsHeader =
                {
                    Seq = sent
                    FullWidth = imageWidth
                    FullHeight = imageHeight
                    X = left
                    Y = top
                    Width = right - left
                    Height = bottom - top
                    ScaleMilli = int (Math.Round (imageScale * 1000.0))
                }

            send connection (Protocol.Binary (Protocol.Pixels.encode header image))
            forget ()

    let widen (struct (x0, y0, x1, y1)) =
        if x1 > x0 && y1 > y0 then
            if right = 0 then
                left <- x0
                top <- y0
                right <- x1
                bottom <- y1
            else
                left <- min left x0
                top <- min top y0
                right <- max right x1
                bottom <- max bottom y1

    /// Paints the page into the image, whole when the next paint is full or the image's size changed, else its dirty
    /// rectangle, and sends what the editor may take.
    let paint () =
        let struct (w, h) = host.PaintSize

        if w > 0 && h > 0 then
            if w <> imageWidth || h <> imageHeight then
                image <- Array.zeroCreate (w * h * 4)
                imageWidth <- w
                imageHeight <- h
                full <- true

            if full then
                host.Paint image
                full <- false
                imageScale <- scale
                left <- 0
                top <- 0
                right <- w
                bottom <- h
            else
                match host.PaintDirty image with
                | ValueSome rect -> widen (PanelFrame.deviceRect imageScale w h rect)
                | ValueNone -> ()

            sendUnion ()

    /// Sizes the page and sets its device scale, lowered as <c>PanelFrame.scaleFor</c> gives it; the next paint is
    /// full.
    let resize (width: int) (height: int) (requested: float) =
        let fitted = PanelFrame.scaleFor width height requested

        if fitted <> requested then
            log
                $"a full frame of {width}x{height} CSS pixels at the scale {requested} is over {PanelFrame.MaxPixelBytes} bytes or {PreviewMode.MaxSide} device pixels a side, so the scale is {fitted}"

        host.SetDeviceScale (float32 fitted)
        host.Resize (width, height)
        scale <- float (float32 fitted)
        full <- true
        forget ()

    do
        if not (PanelFrame.fits width height 1.0) then
            resize width height 1.0

        if WebCoreHost.Has "clipboard" then
            host.SetClipboard (
                (fun kind data _ ->
                    if kind = "text/plain" && live then
                        send connection (PreviewMessage.frame (PreviewMessage.clipboard data))),
                (fun () ->
                    if isNull pasted then
                        Seq.empty
                    else
                        Seq.singleton (struct ("text/plain", pasted)))
            )

    override _.Host = host

    /// <summary>
    /// Waits up to the time until the host's next timer, its next frame or <c>timeout</c>, whichever is first, and less
    /// once work is posted to the host or <c>pending</c> holds; cycles the host; then runs a frame and paints when the
    /// page asked for one or a full paint is due, at most every 16 ms.
    /// </summary>
    override _.Step timeout =
        if closed then
            false
        else
            follow ()

            let due () =
                host.FrameRequested || (live && full)

            let since () =
                clock.Elapsed.TotalMilliseconds - lastFrame

            let waiting () =
                host.PendingPostedWork > 0 || pending ()

            let wait =
                if waiting () then
                    0
                else
                    let timer =
                        match host.NextTimerDelay with
                        | ValueSome delay -> int (Math.Ceiling (min delay (float timeout)))
                        | ValueNone -> timeout

                    if due () then
                        min timer (max 0 (int (Math.Ceiling (16.0 - since ()))))
                    else
                        timer

            // The thread sleeps through the wait in slices of at most a millisecond, on SDL's high-resolution timer, and
            // the host cycles once after it: `Cycle` given a wait polls the native run loop until the wait ends, which
            // holds a core busy on Windows. Work for the thread ends the wait at the next slice.
            let until = clock.Elapsed.TotalMilliseconds + float wait

            while clock.Elapsed.TotalMilliseconds < until
                  && not (waiting ()) do
                let rest = until - clock.Elapsed.TotalMilliseconds
                SDL3.SDL_DelayNS (uint64 (Math.Min (rest, 1.0) * 1e6))

            host.Cycle ()

            // The editor may have gone, or another may have connected, during the wait.
            follow ()

            if due () && since () >= 16.0 then
                host.Frame ()
                lastFrame <- clock.Elapsed.TotalMilliseconds

                if live then
                    paint ()
                    sendCursor ()

            true

    /// <summary>The title, which the panel shows nowhere.</summary>
    override _.Title
        with get () = title
        and set value = title <- value

    override _.Close() =
        closed <- true

    override _.Raise() = ()

    override _.Resize(width, height, scale) =
        if width > 0 && height > 0 then
            resize width height scale

    override _.DeviceScale = scale

    /// <summary>A full paint into a new image; the next paint for the editor is full too.</summary>
    override _.ReadPixels() =
        let struct (w, h) = host.PaintSize
        let pixels: byte[] = Array.zeroCreate (w * h * 4)
        host.Paint pixels
        full <- true
        struct (w, h, pixels)

    override _.Drawn(from, seq) =
        if from = connection && seq > answered && seq <= sent then
            answered <- seq
            sendUnion ()

    override _.Repaint() =
        answered <- sent
        full <- true
        forget ()

    /// <summary>
    /// Makes one host call of the request, at the CSS pixel its coordinates fall in, then sends the cursor when it
    /// changed. A paste stores its text for the page's paste to read, then presses the paste shortcut.
    /// </summary>
    override _.Input request =
        match request with
        | Request.Mouse (action, x, y, button, clicks, modifiers) ->
            host.Mouse (action, PanelInput.pixel x, PanelInput.pixel y, button, clicks, modifiers)
            |> ignore
        | Request.Wheel (x, y, dx, dy, modifiers) ->
            host.Wheel (PanelInput.pixel x, PanelInput.pixel y, float32 dx, float32 dy, modifiers)
            |> ignore
        | Request.Key (action, key, code, text, modifiers, repeat) ->
            // Only a char carries its text, as the SDL window sends keys.
            host.Key (action, key, code, (if action = 2 then text else null), modifiers, repeat)
            |> ignore
        | Request.Focus focused -> host.SetFocused focused
        | Request.Compose ("update", text, start, finish) -> host.SetComposition (text, start, finish)
        | Request.Compose ("commit", text, _, _) -> host.CommitComposition text
        | Request.Compose _ -> host.CancelComposition ()
        | Request.Paste text ->
            pasted <- text

            host.Key (0, "v", "KeyV", null, PanelInput.pasteModifier, false)
            |> ignore

            host.Key (1, "v", "KeyV", null, PanelInput.pasteModifier, false)
            |> ignore
        | _ -> ()

        sendCursor ()

    override _.Surface = "panel"

    override _.Dispose() =
        (host :> IDisposable).Dispose()
