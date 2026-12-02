namespace Ranvier.View.Preview

open System
open System.Collections.Generic
open Ranvier

/// <summary>What <see cref="M:Ranvier.View.Preview.PreviewSession.Set"/> did with a value.</summary>
type SetResult =
    /// <summary>A signal knob was written.</summary>
    | Written
    /// <summary>A value knob was stored. The caller runs the preview again and remounts.</summary>
    | Rebuild
    /// <summary>The knob does not exist, or the value is not valid for it.</summary>
    | Rejected of reason: string

module internal Clr =
    /// <summary>The CLR type of <c>'T</c>, or null under Fable, which compares knobs by codec name alone.</summary>
    let typeOf<'T> () : obj =
#if FABLE_COMPILER
        null
#else
        box typeof<'T>
#endif

/// <summary>One registered knob. Signal knobs own a scope that holds the signal and the effect watching it.</summary>
type internal Entry =
    {
        Path: string
        IsSignal: bool
        Compat: string
        ClrType: obj
        mutable Kind: string
        mutable Item: string
        mutable Choices: string[]
        mutable Codec: obj
        mutable Read: unit -> string
        mutable Write: string -> Result<unit, string>
        mutable Known: string
        mutable Stored: string
        Instance: obj
        Scope: Owner
    }

/// <summary>
/// The knobs, logs and stylesheets of one previewed component, over a graph the host owns.
/// </summary>
/// <remarks>
/// The session holds a root scope of the graph. Signal knobs and the effects that watch them live under it, and
/// <c>Reset</c> disposes the knobs. All members run on the thread of the graph.
/// </remarks>
type PreviewSession(graph: Graph) =
    let logCap = 5000
    let root: Owner = graph.Run (fun () -> createRoot id)
    let entries = Dictionary<string, Entry>()
    let order = ResizeArray<string>()
    let sheets = Dictionary<string, unit -> string>()
    let sheetOrder = ResizeArray<string>()
    let mutable published: (string * (unit -> string))[] = [||]
    let log = ResizeArray<Protocol.Log>()
    let changed = Event<string * string>()
    // Values a Restore kept for paths no Run had registered yet.
    let pending = Dictionary<string, string>()
    // The paths the Run in progress has registered.
    let seen = HashSet<string>()
    let mutable key = ""
    let mutable runOwner: Owner = Unchecked.defaultof<Owner>
    // The run before a staged one, with the stylesheets it registered, until Commit or Rollback.
    let mutable heldOwner: Owner = Unchecked.defaultof<Owner>
    let mutable heldPublished: (string * (unit -> string))[] = [||]
    let mutable staged = false
    // The knobs, their order and the kept restores of the run before one that StageReset staged, until Commit or Rollback.
    let mutable heldKnobs: (Entry[] * string[] * (string * string)[]) option = None

    let takePending (knob: Knob<'T>) (path: string) : 'T voption =
        match pending.TryGetValue path with
        | true, text ->
            pending.Remove path |> ignore

            match knob.Codec.Decode text with
            | Result.Ok value -> ValueSome value
            | Result.Error _ -> ValueNone
        | _ -> ValueNone

    let labelOf (path: string) =
        let afterSlash = path.Substring (path.LastIndexOf '/' + 1)
        let afterDot = afterSlash.Substring (afterSlash.LastIndexOf '.' + 1)

        if afterDot.StartsWith "arg:" then
            afterDot.Substring 4
        else
            afterDot

    let compatible (entry: Entry) (isSignal: bool) (knob: Knob<'T>) =
        entry.IsSignal = isSignal
        && entry.Compat = knob.Codec.Name
        && Object.Equals (entry.ClrType, Clr.typeOf<'T>())

    let refresh (entry: Entry) (knob: Knob<'T>) =
        entry.Kind <- knob.Kind
        entry.Item <- knob.Item
        entry.Choices <- knob.Choices
        entry.Codec <- box knob.Codec

    let drop (path: string) =
        match entries.TryGetValue path with
        | true, old ->
            if not (isNull (box old.Scope)) then
                old.Scope.Dispose ()

            entries.Remove path |> ignore
        | _ -> ()

    let register (entry: Entry) =
        if
            not (entries.ContainsKey entry.Path)
            && not (order.Contains entry.Path)
        then
            order.Add entry.Path

        entries.[entry.Path] <- entry

    let decodeStored (knob: Knob<'T>) (text: string) =
        match knob.Codec.Decode text with
        | Result.Ok value -> ValueSome value
        | Result.Error _ -> ValueNone

    member internal _.RegisterSignal<'T>(path: string, knob: Knob<'T>, initial: 'T) : Signal<'T> =
        seen.Add path |> ignore

        match entries.TryGetValue path with
        | true, entry when compatible entry true knob ->
            refresh entry knob
            unbox<Signal<'T>> entry.Instance
        | existing ->
            if fst existing then
                drop path

            let initial =
                match takePending knob path with
                | ValueSome restored -> restored
                | ValueNone -> initial

            let owner, signal =
                graph.Run (fun () -> runWithOwner root (fun () -> createRoot (fun scope -> scope, createSignal initial)))

            let cell = ref Unchecked.defaultof<Entry>

            let entry =
                {
                    Path = path
                    IsSignal = true
                    Compat = knob.Codec.Name
                    ClrType = Clr.typeOf<'T>()
                    Kind = knob.Kind
                    Item = knob.Item
                    Choices = knob.Choices
                    Codec = box knob.Codec
                    Read = fun () -> (unbox<JournalCodec<'T>> cell.Value.Codec).Encode signal.Value
                    Write =
                        fun text ->
                            let codec = unbox<JournalCodec<'T>> cell.Value.Codec

                            match codec.Decode text with
                            | Result.Ok value ->
                                // Known moves first, so the effect that sees this write finds nothing new to report.
                                cell.Value.Known <- codec.Encode value
                                signal.Value <- value
                                Result.Ok ()
                            | Result.Error reason -> Result.Error reason
                    Known = knob.Codec.Encode initial
                    Stored = null
                    Instance = box signal
                    Scope = owner
                }

            cell.Value <- entry

            graph.Run (fun () ->
                runWithOwner owner (fun () ->
                    createEffect (fun () ->
                        let text = (unbox<JournalCodec<'T>> entry.Codec).Encode signal.Value

                        if text <> entry.Known then
                            entry.Known <- text
                            untrack (fun () -> changed.Trigger (path, text)))))

            register entry
            signal

    member internal _.RegisterValue<'T>(path: string, knob: Knob<'T>, initial: 'T) : 'T =
        seen.Add path |> ignore

        match entries.TryGetValue path with
        | true, entry when compatible entry false knob ->
            refresh entry knob

            entry.Read <-
                fun () ->
                    if isNull entry.Stored then
                        knob.Codec.Encode initial
                    else
                        entry.Stored

            entry.Write <- fun text -> knob.Codec.Decode text |> Result.map ignore

            if isNull entry.Stored then
                initial
            else
                match decodeStored knob entry.Stored with
                | ValueSome value -> value
                | ValueNone -> initial
        | existing ->
            if fst existing then
                drop path

            let restored = takePending knob path

            let initial =
                match restored with
                | ValueSome value -> value
                | ValueNone -> initial

            let entry =
                {
                    Path = path
                    IsSignal = false
                    Compat = knob.Codec.Name
                    ClrType = Clr.typeOf<'T>()
                    Kind = knob.Kind
                    Item = knob.Item
                    Choices = knob.Choices
                    Codec = box knob.Codec
                    Read = fun () -> knob.Codec.Encode initial
                    Write = fun text -> knob.Codec.Decode text |> Result.map ignore
                    Known = null
                    Stored = null
                    Instance = null
                    Scope = Unchecked.defaultof<Owner>
                }

            // A Set or Restore stores text, and the knob list shows it before the run that rebuilds.
            entry.Read <-
                fun () ->
                    if isNull entry.Stored then
                        knob.Codec.Encode initial
                    else
                        entry.Stored

            if restored.IsSome then
                entry.Stored <- knob.Codec.Encode initial

            register entry
            initial

    member internal _.AddLog(path: string, args: obj[]) =
        if log.Count >= logCap then
            log.RemoveAt 0

        log.Add
            {|
                t = "log"
                path = path
                args = args |> Array.map (fun arg -> sprintf "%A" arg)
                at = float (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ())
            |}

    member internal _.AddStylesheet(name: string, css: unit -> string) =
        if not (sheets.ContainsKey name) then
            sheetOrder.Add name

        sheets.[name] <- css

    /// <summary>The key of the preview last run, or the empty string.</summary>
    member _.Key: string = key

    /// <summary>The knobs in the order they were first registered.</summary>
    member _.Knobs: Protocol.KnobInfo[] =
        order.ToArray ()
        |> Array.map (fun path ->
            let entry = entries.[path]

            {|
                path = path
                label = labelOf path
                kind = entry.Kind
                item = entry.Item
                choices = entry.Choices
                value = entry.Read ()
                readOnly = (entry.Kind = "readonly")
                signal = entry.IsSignal
            |})

    /// <summary>The stylesheets the last successful run registered, in the order it first registered them.</summary>
    member _.Stylesheets: (string * (unit -> string))[] = published

    /// <summary>Fires with the path and the JSON text of a knob signal that code other than <c>Set</c> wrote.</summary>
    [<CLIEvent>]
    member _.KnobChanged: IEvent<string * string> = changed.Publish

    /// <summary>The calls logged since the last drain, oldest first.</summary>
    member _.DrainLog() : Protocol.Log[] =
        let items = log.ToArray ()
        log.Clear ()
        items

    /// <summary>
    /// Builds <c>preview</c> under a new scope of the session's root, and disposes the scope of the previous run once the
    /// build succeeds. A knob path registered earlier keeps its signal and value when its type is the same; a different
    /// type creates it again from the initial value. A path registered for the first time starts from a value
    /// <c>Restore</c> kept for it, when that value decodes. After the build, the knobs that it did not register are
    /// dropped. A preview with another key than the last one starts without knobs.
    /// </summary>
    member this.Run(preview: Preview) : PreviewView =
        let view = this.Stage preview
        this.Commit ()
        view

    /// <summary>
    /// Builds <c>preview</c> as <c>Run</c> does, and keeps the previous run until <c>Commit</c> disposes it or
    /// <c>Rollback</c> brings it back: a host stages a run, mounts its view, and rolls back when the mount fails, so
    /// the view it mounts again still has the live props of the previous run.
    /// </summary>
    /// <remarks>
    /// A previous run that was itself staged is committed first. A preview with another key than the last one starts
    /// without knobs and with no previous run to bring back.
    /// </remarks>
    member this.Stage(preview: Preview) : PreviewView =
        this.Commit ()

        // The first run keeps the restores that arrived before it.
        if key <> "" && preview.Key <> key then
            this.Reset ()

        this.Build preview

    /// <summary>
    /// Builds <c>preview</c> as <c>Stage</c> does, with every knob at its first value as after <c>Reset</c>. The run
    /// before, its knobs, their values and the kept restores stay until <c>Commit</c> disposes them or <c>Rollback</c>
    /// brings them back: a host resets the preview, mounts its view, and rolls back when the mount fails.
    /// </summary>
    /// <remarks>A build that throws leaves the run and the knobs as they were.</remarks>
    member this.StageReset(preview: Preview) : PreviewView =
        this.Commit ()
        let held = [| for entry in entries.Values -> entry |]
        let heldOrder = order.ToArray ()
        let heldPending = [| for KeyValue (path, value) in pending -> path, value |]
        entries.Clear ()
        order.Clear ()
        pending.Clear ()

        try
            let view = this.Build preview
            heldKnobs <- Some (held, heldOrder, heldPending)
            view
        with _ ->
            this.Restored (held, heldOrder, heldPending)
            reraise ()

    /// Puts back the knobs `held` in the order `heldOrder`, and the restores `heldPending`, in place of the knobs
    /// registered since they were taken out, which are disposed.
    member private _.Restored(held: Entry[], heldOrder: string[], heldPending: (string * string)[]) =
        graph.Run (fun () ->
            for path in order.ToArray () do
                drop path)

        entries.Clear ()
        order.Clear ()
        pending.Clear ()

        for entry in held do
            entries.[entry.Path] <- entry

        order.AddRange heldOrder

        for path, value in heldPending do
            pending.[path] <- value

    member private this.Build(preview: Preview) : PreviewView =
        key <- preview.Key
        seen.Clear ()
        sheets.Clear ()
        sheetOrder.Clear ()
        let context = SessionContext this :> PreviewContext
        let owner = graph.Run (fun () -> runWithOwner root (fun () -> createRoot id))

        let view =
            try
                graph.Run (fun () -> runWithOwner owner (fun () -> preview.Build context))
            with _ ->
                graph.Run (fun () -> owner.Dispose ())
                reraise ()

        heldOwner <- runOwner
        heldPublished <- published
        staged <- true
        runOwner <- owner

        published <-
            sheetOrder.ToArray ()
            |> Array.map (fun name -> name, sheets.[name])

        graph.Run (fun () ->
            for path in order.ToArray () do
                if not (seen.Contains path) then
                    drop path
                    order.Remove path |> ignore)

        view

    /// <summary>
    /// Sets the knob at <c>path</c> to the JSON text <c>value</c>. A signal knob is written in a batch. A value knob is
    /// stored, and the caller runs the preview again.
    /// </summary>
    member _.Set(path: string, value: string) : SetResult =
        match entries.TryGetValue path with
        | false, _ -> Rejected ("There is no knob at " + path + ".")
        | true, entry ->
            if entry.IsSignal then
                let mutable outcome = Result.Ok ()

                graph.Run (fun () ->
                    batch (fun () ->
                        // The write decodes before it touches the signal, so Known follows only a value that lands.
                        outcome <- entry.Write value)

                    flush ())

                match outcome with
                | Result.Ok () -> Written
                | Result.Error reason -> Rejected reason
            else
                match entry.Write value with
                | Result.Ok () ->
                    entry.Stored <- value
                    Rebuild
                | Result.Error reason -> Rejected reason

    /// <summary>
    /// Applies each pair as <c>Set</c> does and skips the rejected ones. A pair for a path no run has
    /// registered is kept, and the run that registers the path starts it from the value when it decodes.
    /// </summary>
    member this.Restore(values: (string * string)[]) : unit =
        for path, value in values do
            if entries.ContainsKey path then
                this.Set (path, value) |> ignore
            else
                pending.[path] <- value

    /// <summary>
    /// Disposes the run before a staged one, and the knobs <c>StageReset</c> held with it. Without a staged run, it does
    /// nothing.
    /// </summary>
    member _.Commit() : unit =
        if staged then
            staged <- false
            heldPublished <- [||]

            if not (isNull (box heldOwner)) then
                let old = heldOwner
                heldOwner <- Unchecked.defaultof<Owner>
                graph.Run (fun () -> old.Dispose ())

            match heldKnobs with
            | Some (held, _, _) ->
                heldKnobs <- None

                graph.Run (fun () ->
                    for entry in held do
                        if not (isNull (box entry.Scope)) then
                            entry.Scope.Dispose ())
            | None -> ()

    /// <summary>
    /// Disposes a staged run and brings back the run before it, with the stylesheets it registered. The knobs keep the
    /// values and the paths of the staged run, except after <c>StageReset</c>, whose held knobs come back.
    /// </summary>
    /// <returns>
    /// True when the run before the staged one is the current run again; false, with nothing changed, without a staged
    /// run and when no run came before it.
    /// </returns>
    member this.Rollback() : bool =
        if staged && not (isNull (box heldOwner)) then
            let failed = runOwner
            runOwner <- heldOwner
            published <- heldPublished
            heldOwner <- Unchecked.defaultof<Owner>
            heldPublished <- [||]
            staged <- false
            graph.Run (fun () -> failed.Dispose ())

            match heldKnobs with
            | Some (held, heldOrder, heldPending) ->
                heldKnobs <- None
                this.Restored (held, heldOrder, heldPending)
            | None -> ()

            true
        else
            false

    member private this.DisposeRun() =
        this.Commit ()

        if not (isNull (box runOwner)) then
            let old = runOwner
            runOwner <- Unchecked.defaultof<Owner>
            graph.Run (fun () -> old.Dispose ())

    /// <summary>Drops every knob, its value and the restores kept for later runs.</summary>
    member this.Reset() : unit =
        pending.Clear ()
        this.DisposeRun ()

        graph.Run (fun () ->
            for path in order.ToArray () do
                drop path)

        entries.Clear ()
        order.Clear ()
        sheets.Clear ()
        sheetOrder.Clear ()
        published <- [||]

    interface IDisposable with
        member _.Dispose() =
            root.Dispose ()

and private SessionContext(session: PreviewSession) =
    inherit PreviewContext()

    override _.Signal<'T>(path: string, knob: Knob<'T>, initial: 'T) : Signal<'T> =
        session.RegisterSignal (path, knob, initial)

    override _.Value<'T>(path: string, knob: Knob<'T>, initial: 'T) : 'T =
        session.RegisterValue (path, knob, initial)

    override _.Log(path, args) =
        session.AddLog (path, args)

    override _.Stylesheet(name, css) =
        session.AddStylesheet (name, css)
