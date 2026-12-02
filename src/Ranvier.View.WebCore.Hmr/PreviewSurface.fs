namespace Ranvier.View.WebCore.Hmr

// What the preview host draws on: an SDL window now, and a surface that streams frames to the editor later.

open System
open Microsoft.FSharp.NativeInterop
open SDL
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
    /// Sizes the page to <c>width</c> by <c>height</c> CSS pixels. A window ignores <c>scale</c>: it takes its scale
    /// from the display.
    /// </summary>
    abstract Resize: width: int * height: int * scale: float -> unit

    /// <summary>Device pixels per CSS pixel.</summary>
    abstract DeviceScale: float

    /// <summary>The rendered pixels: width, height and BGRA bytes.</summary>
    abstract ReadPixels: unit -> struct (int * int * byte array)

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

    override _.Surface = "window"

    override _.Dispose() =
        (window :> IDisposable).Dispose()
