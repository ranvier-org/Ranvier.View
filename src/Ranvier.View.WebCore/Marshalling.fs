namespace Ranvier.View.WebCore

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open RanvierWebCoreAbi

/// <summary>Keeps pinned container arrays and UTF-8 buffers alive until the native call returns.</summary>
/// <remarks>Each list is created with its first entry.</remarks>
[<Sealed>]
type internal InputScope() =
    let mutable pins: List<GCHandle> = null
    let mutable strings: List<nativeint> = null
    let mutable transitionCallbacks: List<nativeint> = null

    /// <summary>Keeps a native update callback reference through the call; a started transition retains its own.</summary>
    member _.ViewTransitionCallback(session: Session, update: unit -> unit) =
        let callback = ViewTransitionCallbacks.create session update

        if isNull transitionCallbacks then
            transitionCallbacks <- List<nativeint>()

        transitionCallbacks.Add callback
        callback

    member _.Pin<'T when 'T: struct>(values: 'T array) =
        if isNull values || values.Length = 0 then
            0n
        else
            let pin = GCHandle.Alloc (values, GCHandleType.Pinned)

            if isNull pins then
                pins <- List<GCHandle>()

            pins.Add pin
            pin.AddrOfPinnedObject ()

    member _.Text(value: string) =
        if isNull value then
            0n
        else
            let pointer = Marshal.StringToCoTaskMemUTF8 value

            if isNull strings then
                strings <- List<nativeint>()

            strings.Add pointer
            pointer

    /// <summary>Encodes a WebIDL USVString, retaining embedded NUL bytes.</summary>
    member _.Bytes(value: string) =
        Text.Encoding.UTF8.GetBytes (if isNull value then "null" else value)

    /// <summary>Pins a length-delimited string for the duration of this scope.</summary>
    member this.TextSpan(value: string) =
        let bytes = this.Bytes value
        let mutable span = Unchecked.defaultof<NativeDom.RvDomUtf8StringSpan>
        span.data <- this.Pin (if bytes.Length = 0 then [| 0uy |] else bytes)
        span.length <- bytes.Length
        span

    /// <summary>Pins a length-delimited string with its presence; <c>None</c> is absent.</summary>
    member this.TextInput(value: string option) =
        let mutable input = Unchecked.defaultof<NativeDom.RvDomUtf8StringInput>

        match value with
        | Some text ->
            let span = this.TextSpan text
            input.present <- 1
            input.data <- span.data
            input.length <- span.length
        | None -> ()

        input

    interface IDisposable with
        member _.Dispose() =
            if not (isNull pins) then
                for index in 0 .. pins.Count - 1 do
                    pins[index].Free ()

                pins.Clear ()

            if not (isNull strings) then
                for index in 0 .. strings.Count - 1 do
                    Marshal.FreeCoTaskMem strings[index]

                strings.Clear ()

            if not (isNull transitionCallbacks) then
                for index in 0 .. transitionCallbacks.Count - 1 do
                    NativeDom.rv_dom_view_transition_update_callback_release transitionCallbacks[index]

                transitionCallbacks.Clear ()
