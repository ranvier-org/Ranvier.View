namespace Ranvier.View.WebCore

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Runtime.InteropServices
open System.Threading
open Ranvier.Dom
open Ranvier.View
open RanvierWebCoreAbi

/// <summary>Reserves the process-lifetime native host thread.</summary>
[<Sealed>]
type internal NativeOwner() =
    let mutable thread = 0
    let mutable depth = 0
    let mutable committed = false

    /// <summary>Rejects a different owner before a native operation starts.</summary>
    member _.Ensure() =
        let current = Environment.CurrentManagedThreadId
        let previous = Interlocked.CompareExchange (&thread, current, 0)

        if previous <> 0 && previous <> current then
            invalidOp "Native hosts and SDL windows use the same native thread throughout the process"

    /// <summary>Reserves the owner for a creation attempt.</summary>
    member this.Enter() =
        this.Ensure ()
        depth <- depth + 1

    /// <summary>Retains the owner after native host initialization begins.</summary>
    member _.Commit() =
        committed <- true

    /// <summary>Ends an attempt and releases an uncommitted reservation.</summary>
    member _.Exit() =
        depth <- depth - 1

        if depth = 0 && not committed then
            Interlocked.Exchange (&thread, 0) |> ignore

/// <summary>One sample of a mouse, pen or touch contact, laid out as <c>RvPointerSample</c>.</summary>
/// <remarks>
/// <c>PointerType</c> is 0 for a mouse, 1 for a pen and 2 for touch; <c>Action</c> is 0 move, 1 down, 2 up, 3 cancel
/// (pen and touch) and 4 stationary (touch). A NaN <c>Pressure</c> takes the engine's value for a device without
/// pressure. <c>PointerSample.Create</c> fills <c>Size</c>.
/// </remarks>
[<Struct; StructLayout(LayoutKind.Sequential)>]
type PointerSample =
    val mutable Size: int
    val mutable PointerType: int
    val mutable Id: int
    val mutable Action: int
    val mutable X: float
    val mutable Y: float
    val mutable Button: int
    val mutable Buttons: int
    val mutable Modifiers: int
    val mutable ClickCount: int
    val mutable Pressure: float32
    val mutable TangentialPressure: float32
    val mutable TiltX: int
    val mutable TiltY: int
    val mutable Twist: int
    val mutable Width: float32
    val mutable Height: float32
    val mutable MovementX: float
    val mutable MovementY: float

    /// <summary>A sample at <c>x</c>, <c>y</c> CSS pixels with no button, the engine's pressure and a 1-pixel
    /// contact.</summary>
    static member Create(pointerType: int, id: int, action: int, x: float, y: float) =
        let mutable sample = PointerSample ()
        sample.Size <- Marshal.SizeOf<PointerSample>()
        sample.PointerType <- pointerType
        sample.Id <- id
        sample.Action <- action
        sample.X <- x
        sample.Y <- y
        sample.Button <- -1
        sample.Pressure <- Single.NaN
        sample.Width <- 1.0f
        sample.Height <- 1.0f
        sample

/// <summary>The wrapper classes of new node and event handles.</summary>
module internal Factories =
    let node (session: Session) (handle: nativeint) : NativeObject =
        match Native.rv_node_type handle with
        | 1 -> Classes.Element (session, handle, Interop.text "Node.nodeName" (fun b c l -> Native.rv_node_get_string (handle, 0, b, c, l)))
        | 3 -> TextObject (session, handle)
        | 4 -> CharacterDataObject (session, handle)
        | 7 -> CharacterDataObject (session, handle)
        | 10 -> NodeObject (session, handle)
        | 8 -> CommentObject (session, handle)
        | 9 -> HTMLDocumentObject (session, handle)
        | 11 ->
            let mutable mode = 0

            if NativeDom.rv_dom_shadow_root_get_mode (handle, &mode) = 0 then
                ShadowRootObject (session, handle)
            else
                DocumentFragmentObject (session, handle)
        | 2 -> AttrObject (session, handle)
        | _ -> NodeObject (session, handle)

    /// <summary>The wrapper of the event's exposed interface, from the native Event type query.</summary>
    let event (session: Session) (handle: nativeint) : NativeObject =
        Classes.Event (session, handle)

/// <summary>Posts work to a host's loop, which runs it on the host thread during <c>WebCoreHost.Cycle</c>.</summary>
[<Sealed>]
type internal HostContext(posted: OwnerWorkQueue, thread: int) =
    inherit SynchronizationContext()

    override _.Post(callback, state) =
        posted.Enqueue (callback, state) |> ignore

    member _.Stop() =
        posted.Stop ()

    override this.Send(callback, state) =
        if Environment.CurrentManagedThreadId = thread then
            if not posted.IsStopped then
                callback.Invoke state
        else
            raise (NotSupportedException "A WebCore host runs sent work only on its own thread")

    override this.CreateCopy() = this

/// <summary>
/// A WebCore page installed as the thread's DOM host: Ranvier's view runs against its shared DOM interfaces.
/// It owns the page's loop (native run-loop cycles, microtasks, timers and animation frames) and takes the app's window
/// input, paints the page and reports its dirty rectangle.
/// </summary>
/// <remarks>
/// Every member runs on the creating thread. A graph created on that thread after the host posts its drains to the
/// host's loop. Disposal removes the installation, releases every native reference and destroys the page.
/// </remarks>
[<Sealed>]
type WebCoreHost private (handle: nativeint, session: Session, width: int, height: int) =
    static let nativeOwner = NativeOwner ()
    let thread = Environment.CurrentManagedThreadId
    let microtasks = Queue<unit -> unit>()
    let schedulingTrace = HostSchedulingTrace ()

    let posted =
        OwnerWorkQueue (
            timestamp = schedulingTrace.Start,
            dequeued = (fun started -> schedulingTrace.Finish (SchedulingPhase.QueueDelay, started, 0))
        )

    let timers = SortedDictionary<struct (float * int), unit -> unit>()
    let timerKeys = Dictionary<int, struct (float * int)>()
    let frames = Dictionary<int, float -> unit>()
    let idles = List<struct (int * (IdleDeadline -> unit))>()
    let idleTimeouts = Dictionary<int, struct (float * int)>()
    // The document's performance.now() when the host is constructed: the clock continues the engine's, so frame
    // times, user timing and intersection entry times share one origin.
    let engineNow =
        let mutable value = 0.0

        if
            Native.rv_abi_has "intersection-entries" = 1
            && Native.rv_host_now (handle, &value) = 0
        then
            value
        else
            0.0

    let timeOrigin =
        float (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ())
        - engineNow

    let clock = Stopwatch.StartNew ()
    let mutable advanced = engineNow
    let mutable manual = false

    let context = HostContext (posted, thread)
    let disposedEvent = Event<unit>()
    let screenEvent = Event<unit>()
    let documentEvent = Event<unit>()
    let previousContext = SynchronizationContext.Current
    let mutable nextId = 1
    let mutable inInput = 0
    let mutable frameRequested = 0
    let mutable installed: IDisposable list = []
    let mutable frameCallback: Native.FrameCallback = null
    let mutable clipboardWrite: Native.ClipboardWrite = null
    let mutable clipboardRead: Native.ClipboardRead = null
    let mutable document: Document = Unchecked.defaultof<_>
    let mutable disposed = false
    let mutable destroyNative = Native.rv_host_destroy
    let mutable viewportWidth = width
    let mutable viewportHeight = height
    let mutable deviceScale = 1.0f

    let record (error: exn) =
        session.Report error

    let repaintBounds x y width height =
        // A partial canvas must start on the full canvas's device-pixel grid.
        let scale = float deviceScale
        let mutable candidate = 1
        let mutable foundStep = 0

        while candidate <= 64 && foundStep = 0 do
            let pixels = scale * float candidate

            if pixels = Math.Round pixels then
                foundStep <- candidate
            else
                candidate <- candidate + 1

        if foundStep = 0 then
            struct (0, 0, viewportWidth, viewportHeight)
        else
            // WPE's glyph damage can omit its outer antialias pixel.
            let step = foundStep
            let margin = if OperatingSystem.IsLinux () then 1 else 0
            let left = max 0 ((x - margin) / step * step)
            let top = max 0 ((y - margin) / step * step)
            let right = min viewportWidth ((x + width + margin + step - 1) / step * step)
            let bottom = min viewportHeight ((y + height + margin + step - 1) / step * step)
            struct (left, top, right - left, bottom - top)

    let runMicrotasks () =
        let started = schedulingTrace.Start ()

        while not disposed && microtasks.Count > 0 do
            let task = microtasks.Dequeue ()

            try
                task ()
            with error ->
                record error

        schedulingTrace.Finish (SchedulingPhase.Microtasks, started, microtasks.Count)

    let now () =
        if manual then
            advanced
        else
            clock.Elapsed.TotalMilliseconds + advanced

    let setNow (time: float) =
        advanced <-
            if manual then
                time
            else
                time - clock.Elapsed.TotalMilliseconds

    let runDueTimers () =
        let mutable processed = 0
        let mutable going = true

        while not disposed && going && timers.Count > 0 do
            let first =
                let mutable enumerator = timers.GetEnumerator ()
                enumerator.MoveNext () |> ignore
                enumerator.Current

            let struct (due, id) = first.Key

            if due <= now () then
                timers.Remove first.Key |> ignore
                timerKeys.Remove id |> ignore
                processed <- processed + 1

                try
                    first.Value ()
                with error ->
                    record error

                runMicrotasks ()
            else
                going <- false

        processed

    let removeIdle (id: int) =
        let index = idles.FindIndex (fun struct (entry, _) -> entry = id)

        if index >= 0 then
            idles.RemoveAt index

        match idleTimeouts.TryGetValue id with
        | true, key ->
            timers.Remove key |> ignore
            idleTimeouts.Remove id |> ignore
        | _ -> ()

        index >= 0

    let nextTimer () =
        timers.Keys
        |> Seq.filter (fun key -> not (idleTimeouts.ContainsValue key))
        |> Seq.tryHead
        |> Option.map (fun struct (due, _) -> due)
        |> Option.defaultValue Double.PositiveInfinity

    let runIdle () =
        if idles.Count > 0 then
            let start = now ()

            let period =
                IdleDeadline.until now (min (start + IdleDeadline.MaxPeriod) (nextTimer ()))

            let pending = idles.ToArray ()
            let mutable index = 0

            while not disposed
                  && index < pending.Length
                  && period.TimeRemaining () > 0.0 do
                let struct (id, callback) = pending[index]
                index <- index + 1

                if removeIdle id then
                    try
                        callback period
                    with error ->
                        record error

                    runMicrotasks ()

    // Runs a host operation as the DOM member it stands for, through the member's interceptions.
    let through (target: obj) (name: string) (args: obj array) (original: obj array -> obj) : obj =
        if session.Intercepting then
            Interop.intercept (target :?> NativeObject) name args original
        else
            original args

    /// <summary>The shared thread admission for native hosts and their windows.</summary>
    static member internal Owner = nativeOwner

    static member private CreateCore(width: int, height: int) : WebCoreHost =
        if
            Native.rv_abi_version () < 29
            || Native.rv_abi_has "dom-generated" <> 1
        then
            raise (
                InvalidOperationException (
                    "RanvierWebCoreHost ABI "
                    + (Native.rv_abi_version ()).ToString(Globalization.CultureInfo.CurrentCulture)
                    + " lacks this backend's SVG paint, filter and resource transport (ABI 29)"
                )
            )

        nativeOwner.Commit ()
        let handle = Native.rv_host_create (width, height)

        if handle = 0n then
            raise (InvalidOperationException "rv_host_create returned NULL")

        let initial = "<!DOCTYPE html><html><head></head><body></body></html>"

        Native.rv_host_load_html (handle, Native.utf8 initial, Native.utf8Length initial)
        |> Interop.check "rv_host_load_html"

        let session = Session.Create handle
        session.NodeFactory <- Func<_, _, _>(Factories.node)
        session.EventFactory <- Func<_, _, _>(Factories.event)
        session.TargetFactory <- Func<_, _, _>(fun session handle -> StandaloneEventTarget (session, handle) :> NativeObject)
        let host = new WebCoreHost (handle, session, width, height)
        host.Install ()
        host

    /// <summary>Creates a page of <c>width</c> by <c>height</c> CSS pixels and installs it on the current thread.</summary>
    /// <exception cref="T:System.InvalidOperationException">
    /// The native library lacks generated DOM support or the SVG transport required by ABI 29.
    /// </exception>
    static member Create(width: int, height: int) : WebCoreHost =
        nativeOwner.Enter ()

        try
            WebCoreHost.CreateCore (width, height)
        finally
            nativeOwner.Exit ()

    member private this.Install() =
        document <- unbox<Document>(session.Node (Native.rv_host_document handle))

        session.AfterListener <-
            Action (fun () ->
                if inInput > 0 then
                    runMicrotasks ())

        frameCallback <-
            Native.FrameCallback (fun _ ->
                Interlocked.Exchange (&frameRequested, 1)
                |> ignore)

        Native.rv_host_set_frame_callback (handle, Marshal.GetFunctionPointerForDelegate<Native.FrameCallback> frameCallback, 0n)
        |> Interop.check "rv_host_set_frame_callback"

        SynchronizationContext.SetSynchronizationContext context
        installed <- [ Native.installPeer this ]

    /// <summary>The <c>RvHost</c> handle, for ABI calls the host does not wrap.</summary>
    member _.Handle = handle

    /// <summary>The managed objects of the page: its node and event table and the release queue.</summary>
    member _.Session = session

    /// <summary>Rejects calls after disposal or from another thread.</summary>
    member internal _.EnsureActive() =
        if Environment.CurrentManagedThreadId <> thread then
            raise (InvalidOperationException "A WebCore operation requires the thread that created the host")

        if disposed then
            raise (ObjectDisposedException (nameof WebCoreHost))

    /// <summary>The clock shared by frame callbacks, timers and user timing, with its fixed Unix-millisecond origin.</summary>
    member internal this.TimingClock: TimingClock =
        this.EnsureActive ()

        { new TimingClock with
            member _.TimeOrigin = timeOrigin

            member _.Now() =
                this.EnsureActive ()
                now ()
        }

    /// <summary>Enables a bounded scheduling trace; changing the setting clears buffered events.</summary>
    member this.SetSchedulingTrace(enabled: bool) =
        this.EnsureActive ()
        schedulingTrace.SetEnabled enabled

    /// <summary>Returns buffered Stopwatch-tick events and the number dropped since the previous drain.</summary>
    member this.DrainSchedulingTrace() =
        this.EnsureActive ()
        schedulingTrace.Drain ()

    member internal _.SchedulingTrace = schedulingTrace

    /// <summary>Posts a callback to the host's thread-safe work queue.</summary>
    member internal _.PostToOwner(action: unit -> unit) =
        context.Post (SendOrPostCallback (fun _ -> action ()), null)

    /// <summary>Runs after owned DOM references have been detached at host disposal.</summary>
    member internal _.Disposed = disposedEvent.Publish

    member internal _.TryPostToOwner(action: unit -> unit) =
        posted.Enqueue (SendOrPostCallback (fun _ -> action ()), null)

    /// <summary>Attempts thread-safe FIFO admission below the supplied pending-callback limit.</summary>
    /// <remarks>Full and Closed leave ownership with the caller. Accepted work runs on the owner; host shutdown cancels queued callbacks. Existing Post callers remain unbounded.</remarks>
    member _.TryPost(action: unit -> unit, maximumPending: int) =
        if isNull (box action) then
            nullArg "action"

        posted.TryEnqueue (SendOrPostCallback (fun _ -> action ()), null, maximumPending)

    /// <summary>Number of callbacks currently waiting on the owner.</summary>
    member _.PendingPostedWork = posted.Count

    /// <summary>Number of callback admissions rejected because the queue was full.</summary>
    member _.RejectedPostedWork = posted.Rejected

    /// <summary>Number of queued callbacks cancelled by host shutdown.</summary>
    member _.DiscardedPostedWork = posted.Discarded

    /// <summary>Largest observed pending callback count.</summary>
    member _.PeakPostedWork = posted.Peak

    member internal _.SnapshotDeviceScale = deviceScale

    member internal _.SnapshotViewportSize = struct (viewportWidth, viewportHeight)
    member internal _.HasPendingWork = posted.Count > 0

    member internal _.SetOwnerWake(callback) =
        posted.SetWakeCallback callback

    /// <summary>Number of failed owner wake signals. Work remains queued for the next turn.</summary>
    member _.OwnerWakeFailures = posted.WakeFailures

    /// <summary>Runs after <c>SetScreen</c> or <c>Resize</c>, which can change the screen the document reports.</summary>
    member internal _.ScreenMayHaveChanged = screenEvent.Publish

    /// <summary>Runs after <c>LoadSvg</c> replaced the page document.</summary>
    member internal _.DocumentReplaced = documentEvent.Publish

    /// <summary>The current page document; creation starts with an empty HTML head and body.</summary>
    member _.Document = document

    /// <summary>Replaces the page with a scripts-disabled SVG XML document and refreshes <c>Document</c>.</summary>
    /// <param name="svg">Nonnull SVG XML text parsed as <c>image/svg+xml</c>.</param>
    /// <remarks>
    /// Malformed XML completes with the engine's parser-error document. Acquired objects retain their existing host/session lifetime.
    /// </remarks>
    /// <exception cref="T:System.ArgumentNullException">The SVG text is null.</exception>
    /// <exception cref="T:System.InvalidOperationException">The call uses a thread other than the host's creating thread.</exception>
    /// <exception cref="T:System.ObjectDisposedException">The host is disposed.</exception>
    /// <exception cref="T:System.NotSupportedException">The native provider does not expose SVG document loading.</exception>
    member this.LoadSvg(svg: string) : unit =
        this.EnsureActive ()

        if isNull svg then
            nullArg (nameof svg)

        if not (WebCoreHost.Has "svg-document") then
            Interop.unsupported<unit> "svg-document"

        Native.rv_host_load_svg (handle, Native.utf8 svg, Native.utf8Length svg)
        |> Interop.check "rv_host_load_svg"

        document <- unbox<Document>(session.Node (Native.rv_host_document handle))
        documentEvent.Trigger ()

    /// <summary>Selects a view in the current main SVG document without changing its URL, history or <c>:target</c>.</summary>
    /// <param name="fragment">SVG fragment text, not a full URL; an empty value resets the current view.</param>
    /// <returns>The engine's actual selected-view flag. Reset, missing and malformed selections return false.</returns>
    /// <remarks>A false result can reset a previous selection; it does not promise preservation of that selection.</remarks>
    /// <exception cref="T:System.ArgumentNullException">The fragment is null.</exception>
    /// <exception cref="T:System.InvalidOperationException">The call uses a thread other than the host's creating thread.</exception>
    /// <exception cref="T:System.ObjectDisposedException">The host is disposed.</exception>
    /// <exception cref="T:System.NotSupportedException">The native provider lacks SVG view selection, or the current document is not SVG.</exception>
    member this.SelectSvgView(fragment: string) : bool =
        this.EnsureActive ()

        if isNull fragment then
            nullArg (nameof fragment)

        if not (WebCoreHost.Has "svg-view-selection") then
            Interop.unsupported<unit> "svg-view-selection"

        let mutable selected = 0

        let status = Native.rv_host_select_svg_view (handle, fragment, &selected)

        if status = -9 then
            raise (NotSupportedException "SVG view selection requires an SVG main document.")

        Interop.check "rv_host_select_svg_view" status

        selected <> 0

    /// <summary>Exceptions raised by event listeners, microtasks, timers and animation frames, in raise order.</summary>
    /// <remarks>The host writes each one to standard error as <c>Report</c> does.</remarks>
    member _.Errors = session.ListenerErrors

    /// <summary>Appends <c>error</c> to <c>Errors</c> and writes it with its stack trace to standard error.</summary>
    /// <remarks>
    /// An exception whose text matches one already written is appended without a second write. A mount reports its
    /// binding failures here with <c>List.iter host.Report</c> as its <c>report</c> argument. An exception raised
    /// inside <c>report</c> is held by the failed binding's effect.
    /// </remarks>
    member _.Report(error: exn) =
        session.Report error

    // Loop

    /// <summary>Queues <c>callback</c> to run at the next microtask checkpoint.</summary>
    member this.QueueMicrotask(callback: unit -> unit) =
        this.EnsureActive ()
        microtasks.Enqueue callback

    /// <summary>Runs the queued microtasks, and those they queue, until none remain.</summary>
    member this.RunMicrotasks() =
        this.EnsureActive ()
        runMicrotasks ()

    /// <summary>Calls <c>action</c> after <c>milliseconds</c>, on a later <c>Cycle</c>; returns the timer's id.</summary>
    member this.SetTimeout(action: unit -> unit, milliseconds: float) : int =
        this.EnsureActive ()
        let id = nextId
        nextId <- nextId + 1

        let key = struct (now () + max 0.0 milliseconds, id)

        timers[key] <- action
        timerKeys[id] <- key
        id

    /// <summary>Cancels a timer; an unknown or finished id does nothing.</summary>
    member this.ClearTimeout(id: int) =
        this.EnsureActive ()

        match timerKeys.TryGetValue id with
        | true, key ->
            timers.Remove key |> ignore
            timerKeys.Remove id |> ignore
        | _ -> ()

    /// <summary>Runs <c>callback</c> with the frame time in milliseconds at the next <c>Frame</c>; returns its id.</summary>
    member this.RequestAnimationFrame(callback: float -> unit) : int =
        this.EnsureActive ()
        let id = nextId
        nextId <- nextId + 1
        frames[id] <- callback

        Interlocked.Exchange (&frameRequested, 1)
        |> ignore

        id

    /// <summary>Cancels an animation frame callback that has not run.</summary>
    member this.CancelAnimationFrame(id: int) =
        this.EnsureActive ()
        frames.Remove id |> ignore

    /// <summary>Runs <c>callback</c> in a later idle period of <c>Cycle</c>; returns its id. With <c>timeout</c>, the
    /// callback runs no later than the first <c>Cycle</c> after <c>timeout</c> milliseconds, with <c>DidTimeout</c>
    /// true.</summary>
    /// <remarks>An idle period starts in a <c>Cycle</c> with no frame requested, after its posted work, timers and
    /// microtasks. Its deadline is the earlier of 50 ms on the timing clock and the next timer's due time.</remarks>
    member this.RequestIdleCallback(callback: IdleDeadline -> unit, ?timeout: float) : int =
        this.EnsureActive ()
        let id = nextId
        nextId <- nextId + 1
        idles.Add (struct (id, callback))

        match timeout with
        | Some milliseconds ->
            let timer = nextId
            nextId <- nextId + 1
            let key = struct (now () + max 0.0 milliseconds, timer)

            timers[key] <-
                fun () ->
                    idleTimeouts.Remove id |> ignore

                    if removeIdle id then
                        callback IdleDeadline.timedOut

            idleTimeouts[id] <- key
        | None -> ()

        id

    /// <summary>Cancels an idle callback that has not run.</summary>
    member this.CancelIdleCallback(id: int) =
        this.EnsureActive ()
        removeIdle id |> ignore

    /// <summary>True when the page wants a frame: a rendering update, an invalidation or an animation frame callback.</summary>
    member this.FrameRequested =
        this.EnsureActive ()
        Volatile.Read &frameRequested = 1

    /// <summary>
    /// One turn of the loop: cycles the native run loop for up to <c>milliseconds</c>, releases the references of collected
    /// objects, runs posted work and due timers, each followed by the microtasks it queued, then an idle period when
    /// no frame is requested.
    /// </summary>
    member this.Cycle(?milliseconds: int) =
        this.CycleCore (defaultArg milliseconds 0, None)
        |> ignore

    member internal this.CycleInteractive(budget: OwnerTurnBudget) =
        budget.Validate ()
        this.CycleCore (0, Some budget)

    member private this.CycleCore(milliseconds: int, budget: OwnerTurnBudget option) =
        this.EnsureActive ()

        Native.withHost this (fun () ->
            let nativeStarted = schedulingTrace.Start ()
            Native.rv_run_loop_cycle milliseconds |> ignore

            if nativeStarted <> 0L && schedulingTrace.Enabled then
                schedulingTrace.Finish (SchedulingPhase.NativeCycle, nativeStarted, posted.Count)

            let limit =
                budget
                |> Option.map (fun value -> TurnLimit (value, Stopwatch.GetTimestamp, Stopwatch.Frequency))

            let mutable executed = 0

            let exceeded () =
                limit
                |> Option.exists (fun value -> value.Exceeded)

            if not disposed then
                let releaseStarted = schedulingTrace.Start ()
                let releasedBefore = session.Released
                session.Drain ()
                schedulingTrace.Finish (SchedulingPhase.Releases, releaseStarted, 0, processed = session.Released - releasedBefore)
                let mutable item = Unchecked.defaultof<_>

                while not disposed
                      && (executed = 0 || not (exceeded ()))
                      && posted.TryDequeue (&item) do
                    let struct (callback, state) = item
                    let callbackStarted = schedulingTrace.Start ()

                    try
                        callback.Invoke state
                    with error ->
                        record error


                    if callbackStarted <> 0L && schedulingTrace.Enabled then
                        schedulingTrace.Finish (SchedulingPhase.Posted, callbackStarted, posted.Count)

                    runMicrotasks ()
                    executed <- executed + 1

                    limit
                    |> Option.iter (fun value -> value.Complete ())

                let timersStarted = schedulingTrace.Start ()
                let timersProcessed = runDueTimers ()
                schedulingTrace.Finish (SchedulingPhase.Timers, timersStarted, timers.Count, processed = timersProcessed)
                runMicrotasks ()

                if
                    not disposed
                    && posted.Count = 0
                    && Volatile.Read &frameRequested = 0
                then
                    runIdle ()

            let overBudget = exceeded ()

            if overBudget && schedulingTrace.Enabled then
                schedulingTrace.Record (SchedulingPhase.BudgetExceeded, Stopwatch.GetTimestamp (), 0L, posted.Count, processed = executed)

            {
                Executed = executed
                Remaining = posted.Count > 0
                BudgetExceeded = overBudget
            })

    /// <summary>Moves the timer clock forward by <c>milliseconds</c> and runs the timers then due, as a test clock does.</summary>
    member internal this.AdvanceBy(milliseconds: float) =
        let target = now () + milliseconds
        let mutable going = true

        while going do
            let timer =
                if timers.Count = 0 then
                    ValueNone
                else
                    let struct (due, _) = (Seq.head timers).Key
                    if due <= target then ValueSome due else ValueNone

            // Animation frames fall on multiples of 16 ms, as the twin's clock runs them.
            let frame =
                if frames.Count = 0 then
                    ValueNone
                else
                    let boundary = (floor (now () / 16.0) + 1.0) * 16.0
                    if boundary <= target then ValueSome boundary else ValueNone

            match timer, frame with
            | ValueSome due, ValueSome boundary when boundary < due ->
                setNow boundary
                this.Frame ()
            | ValueSome due, _ ->
                setNow (max due (now ()))
                let first = Seq.head timers
                let struct (_, id) = first.Key
                timers.Remove first.Key |> ignore
                timerKeys.Remove id |> ignore

                try
                    first.Value ()
                with error ->
                    record error

                runMicrotasks ()
            | ValueNone, ValueSome boundary ->
                setNow boundary
                this.Frame ()
            | ValueNone, ValueNone -> going <- false

        setNow target

    /// <summary>Runs timers and animation frames only on <c>AdvanceBy</c>, from time zero, as a test clock does.</summary>
    member internal _.UseManualClock() =
        manual <- true
        advanced <- 0.0

    /// <summary>
    /// Makes calls of the DOM member <c>name</c> (a method name, or <c>get_</c>/<c>set_</c> and a property name) on the
    /// node <c>target</c>, or on any node for null, run through <c>wrap</c> until the returned function is called.
    /// <c>wrap</c> receives the inner call, the node and the arguments.
    /// </summary>
    /// <summary>Called with the parent of each node <c>DeleteBetween</c> removes, for a test's mutation records.</summary>
    member val internal DeletedFrom: Action<obj> = null with get, set

    member internal _.Intercept(target: obj, name: string, wrap: Func<Func<obj array, obj>, obj, obj array, obj>) : unit -> unit =
        let entry = struct (target, name, wrap)
        session.Interceptions.Add entry
        fun () -> session.Interceptions.Remove entry |> ignore

    /// <summary>
    /// Runs a frame: the animation frame callbacks queued before it, then WebCore's rendering update. The app paints
    /// afterwards.
    /// </summary>
    member this.Frame() =
        this.EnsureActive ()

        Native.withHost this (fun () ->
            schedulingTrace.NextFrame ()
            let frameStarted = schedulingTrace.Start ()
            Volatile.Write (&frameRequested, 0)
            let now = now ()
            let callbacks = Seq.toArray frames.Keys

            for id in callbacks do
                if not disposed then
                    match frames.TryGetValue id with
                    | true, callback ->
                        frames.Remove id |> ignore

                        try
                            callback now
                        with error ->
                            record error

                        runMicrotasks ()
                    | _ -> ()

            if not disposed then
                Native.rv_host_update handle
                |> Interop.check "rv_host_update"

            schedulingTrace.Finish (SchedulingPhase.Frame, frameStarted, 0))

    // Window

    /// <summary>Sets the viewport to <c>width</c> by <c>height</c> CSS pixels.</summary>
    member this.Resize(width: int, height: int) =
        this.EnsureActive ()

        Native.rv_host_resize (handle, width, height)
        |> Interop.check "rv_host_resize"

        viewportWidth <- width
        viewportHeight <- height
        screenEvent.Trigger ()

    /// <summary>
    /// Sets the screen the document reports, from the app's display integration, in CSS pixels: its size, its
    /// available work area, its color depth and its orientation.
    /// </summary>
    /// <remarks>
    /// Until the first call the screen is the viewport, all of it available, 24 bits deep, landscape-primary unless
    /// taller than wide. The orientation angle follows from the orientation on the natural landscape orientation.
    /// Raises NotSupportedException for values outside the native contract.
    /// </remarks>
    member this.SetScreen
        (
            width: int,
            height: int,
            availLeft: int,
            availTop: int,
            availWidth: int,
            availHeight: int,
            colorDepth: int,
            orientation: ScreenOrientationType
        ) =
        this.EnsureActive ()

        let values =
            [|
                36
                width
                height
                availLeft
                availTop
                availWidth
                availHeight
                colorDepth
                int orientation
            |]

        let metrics = Marshal.AllocHGlobal (values.Length * 4)

        try
            Marshal.Copy (values, 0, metrics, values.Length)

            Native.rv_host_set_screen (handle, metrics)
            |> Interop.check "rv_host_set_screen"
        finally
            Marshal.FreeHGlobal metrics

        screenEvent.Trigger ()

    /// <summary>Sets the device pixels per CSS pixel, from 0.25 to 8; <c>PaintSize</c> scales with it.</summary>
    member this.SetDeviceScale(scale: float32) =
        this.EnsureActive ()

        Native.rv_host_set_device_scale (handle, scale)
        |> Interop.check "rv_host_set_device_scale"

        deviceScale <- scale

    /// <summary>The size in device pixels of the image <c>Paint</c> writes.</summary>
    member this.PaintSize =
        this.EnsureActive ()
        let mutable width = 0
        let mutable height = 0

        Native.rv_host_paint_size (handle, &width, &height)
        |> Interop.check "rv_host_paint_size"

        struct (width, height)

    /// <summary>Binds a native D3D11 texture to an element's composited content.</summary>
    /// <param name="target">A composited element in the host's current document, such as one with <c>will-change:transform</c>.</param>
    /// <param name="texture">An RGBA8 UNORM, single-mip, single-sample NT-shared keyed-mutex texture; zero unbinds.</param>
    /// <remarks>
    /// Call on the host thread. Input bytes are premultiplied sRGB. The producer acquires key 0, renders and flushes,
    /// then releases key 1 before each frame; composition returns key 0. The host retains the texture until unbound or the element/document ends.
    /// </remarks>
    /// <exception cref="T:System.NotSupportedException">The runtime has no D3D11 texture input, or the texture cannot be shared.</exception>
    member this.BindD3D11Texture(target: Element, texture: nativeint) =
        this.EnsureActive ()

        if not (WebCoreHost.Has "texture-input-d3d11") then
            raise (NotSupportedException "The native library has no D3D11 texture input")

        Native.rv_host_bind_d3d11_texture (handle, Interop.handle target, texture)
        |> Interop.check "rv_host_bind_d3d11_texture"

    /// <summary>Binds an EGLImage to an element's composited content on the Linux GPU backend.</summary>
    /// <param name="target">A composited element in the host's current document, such as one with <c>will-change:transform</c>.</param>
    /// <param name="image">An RGBA8 premultiplied sRGB image from the configured EGL display; zero unbinds.</param>
    /// <param name="flipY">True for GL bottom-row-first content; false for top-row-first content.</param>
    /// <remarks>
    /// Call on the host thread with the producer context current. After a successful bind the caller may destroy the image handle.
    /// Finish producer writes with <c>glFinish</c> before each host frame and keep the image storage unchanged during composition.
    /// </remarks>
    /// <exception cref="T:System.NotSupportedException">The runtime has no EGL image input, or the image cannot be imported.</exception>
    member this.BindEglImage(target: Element, image: nativeint, flipY: bool) =
        this.EnsureActive ()

        if not (WebCoreHost.Has "texture-input-egl") then
            raise (NotSupportedException "The native library has no EGL image input")

        Native.rv_host_bind_egl_image (handle, Interop.handle target, image, (if flipY then 1 else 0))
        |> Interop.check "rv_host_bind_egl_image"

    /// <summary>Binds a macOS IOSurface to an element's composited content.</summary>
    /// <param name="target">A connected composited element in this host's current document.</param>
    /// <param name="surface">A nonplanar premultiplied BGRA8 sRGB IOSurfaceRef; zero unbinds.</param>
    /// <param name="flipY">True for bottom-row-first content; false for top-row-first content.</param>
    /// <remarks>
    /// Call on the host thread after producer GPU writes complete. The host retains the surface until replacement, unbind or document teardown,
    /// or the next frame after target removal. Complete later writes before notifying the host; keep storage unchanged during frame acquisition.
    /// </remarks>
    /// <exception cref="T:System.NotSupportedException">The runtime has no IOSurface input, or the surface cannot be imported.</exception>
    member this.BindIOSurface(target: Element, surface: nativeint, flipY: bool) =
        this.EnsureActive ()

        if not (WebCoreHost.Has "iosurface-input") then
            raise (NotSupportedException "The native library has no IOSurface input")

        Native.rv_host_bind_iosurface (handle, Interop.handle target, surface, (if flipY then 1 else 0))
        |> Interop.check "rv_host_bind_iosurface"

    /// <summary>Requests a frame after the producer publishes new pixels to the element's bound native texture.</summary>
    /// <remarks>Call on the host thread after producer synchronization. The base DOM backing is retained.</remarks>
    /// <exception cref="T:System.NotSupportedException">Native texture input is unavailable, or the target has no bound texture.</exception>
    member this.NativeTextureChanged(target: Element) =
        this.EnsureActive ()

        if
            not (
                WebCoreHost.Has "texture-input-d3d11"
                || WebCoreHost.Has "texture-input-egl"
                || WebCoreHost.Has "iosurface-input"
            )
        then
            raise (NotSupportedException "The native library has no native texture input")

        Native.rv_host_native_texture_changed (handle, Interop.handle target)
        |> Interop.check "rv_host_native_texture_changed"

    /// <summary>Lays out and paints the page into <c>rgba</c>, unpremultiplied RGBA8 of <c>PaintSize</c>.</summary>
    member this.Paint(rgba: byte array) =
        this.EnsureActive ()

        Native.rv_host_paint_rgba (handle, rgba, rgba.Length)
        |> Interop.check "rv_host_paint_rgba"

    /// <summary>The conservative repaint area since the last paint, in CSS pixels, or None.</summary>
    member this.DirtyRect: struct (int * int * int * int) voption =
        this.EnsureActive ()
        let mutable x = 0
        let mutable y = 0
        let mutable width = 0
        let mutable height = 0

        match Native.rv_host_dirty_rect (handle, &x, &y, &width, &height) with
        | 1 -> ValueSome (repaintBounds x y width height)
        | 0 -> ValueNone
        | status -> raise (Interop.failure "rv_host_dirty_rect" status)

    /// <summary>
    /// Paints the dirty rectangle into its place in <c>rgba</c>, an image a full <c>Paint</c> wrote, and returns it, or
    /// None when nothing was invalidated.
    /// </summary>
    member this.PaintDirty(rgba: byte array) =
        this.EnsureActive ()

        match this.DirtyRect with
        | ValueSome (struct (x, y, width, height)) as dirty ->
            Native.rv_host_paint_rgba_rect (handle, rgba, rgba.Length, x, y, width, height)
            |> Interop.check "rv_host_paint_rgba_rect"

            dirty
        | ValueNone -> ValueNone

    member private this.Input(name: string, call: unit -> int) : bool =
        this.EnsureActive ()

        Native.withHost this (fun () ->
            let inputStarted = schedulingTrace.Start ()
            inInput <- inInput + 1

            let status =
                try
                    call ()
                finally
                    inInput <- inInput - 1
                    schedulingTrace.Finish (SchedulingPhase.Input, inputStarted, posted.Count)

            runMicrotasks ()

            if status < 0 then
                raise (Interop.failure name status)

            status = 1)

    /// <summary>
    /// Native mouse input at <c>x</c>, <c>y</c> CSS pixels: an <c>RV_MOUSE_*</c> action, an <c>RV_BUTTON_*</c> button, the
    /// click count and <c>RV_MODIFIER_*</c> bits. Returns whether the page or WebCore handled it.
    /// </summary>
    member this.Mouse(action: int, x: int, y: int, button: int, clickCount: int, modifiers: int) =
        this.Input ("rv_host_mouse", fun () -> Native.rv_host_mouse (handle, action, x, y, button, clickCount, modifiers))

    /// <summary>A left-button press and release at <c>x</c>, <c>y</c>, as a user's click.</summary>
    member this.Click(x: int, y: int) =
        this.Mouse (0, x, y, -1, 0, 0) |> ignore
        this.Mouse (1, x, y, 0, 1, 0) |> ignore
        this.Mouse (2, x, y, 0, 1, 0)

    /// <summary>A wheel event at <c>x</c>, <c>y</c> that scrolls by the deltas in CSS pixels, positive right and down.</summary>
    member this.Wheel(x: int, y: int, deltaX: float32, deltaY: float32, modifiers: int) =
        this.Input ("rv_host_wheel", fun () -> Native.rv_host_wheel (handle, x, y, deltaX, deltaY, modifiers))

    /// <summary>Native key input: an <c>RV_KEY_*</c> action with <c>KeyboardEvent.key</c> and <c>code</c> values.</summary>
    member this.Key(action: int, key: string, code: string, text: string, modifiers: int, repeat: bool) =
        this.Input (
            "rv_host_key",
            fun () -> Native.rv_host_key (handle, action, key, code, Native.utf8 text, Native.utf8Length text, modifiers, (if repeat then 1 else 0))
        )

    /// <summary>Presses and releases a key that types <c>text</c>.</summary>
    member this.Type(key: string, code: string, text: string) =
        this.Key (0, key, code, null, 0, false) |> ignore
        this.Key (2, key, code, text, 0, false) |> ignore
        this.Key (1, key, code, null, 0, false) |> ignore

    /// <summary>
    /// Native pointer input: one mouse or pen sample, or one sample per active contact of a touch frame, handled as the
    /// user's. Returns whether the page or WebCore handled it.
    /// </summary>
    member this.Pointer(samples: PointerSample array) =
        if isNull samples then
            nullArg (nameof samples)

        this.Input (
            "rv_host_pointer",
            fun () ->
                use pinned = fixed samples
                Native.rv_host_pointer (handle, NativeInterop.NativePtr.toNativeInt pinned, samples.Length)
        )

    /// <summary>Sets <c>Navigator.maxTouchPoints</c> of the host's documents, 0 for no touch screen.</summary>
    member this.SetMaxTouchPoints(value: int) =
        this.EnsureActive ()

        Native.rv_host_set_max_touch_points (handle, value)
        |> Interop.check "rv_host_set_max_touch_points"

    /// <summary>Sets whether the app's window has keyboard focus; a page starts unfocused.</summary>
    member this.SetFocused(focused: bool) =
        this.EnsureActive ()

        Native.rv_host_set_focused (handle, (if focused then 1 else 0))
        |> Interop.check "rv_host_set_focused"

    /// <summary>Sets whether the page is visible, as the app's window is shown, or minimized, hidden or occluded.</summary>
    /// <remarks>A page starts visible. A change queues <c>visibilitychange</c>; a hidden page defers <c>resize</c>.</remarks>
    member this.SetVisible(visible: bool) =
        this.EnsureActive ()

        Native.rv_host_set_visible (handle, (if visible then 1 else 0))
        |> Interop.check "rv_host_set_visible"

    /// <summary>The <c>RV_CURSOR_*</c> value for the mouse's position.</summary>
    member this.Cursor =
        this.EnsureActive ()
        Native.rv_host_cursor handle

    /// <summary>The milliseconds until the next timer is due, zero when one is overdue, or None when none is set.</summary>
    member this.NextTimerDelay: float voption =
        this.EnsureActive ()

        if timers.Count = 0 then
            ValueNone
        else
            let struct (due, _) = (Seq.head timers).Key
            ValueSome (max 0.0 (due - now ()))

    // Input method

    /// <summary>Whether the native library has <c>feature</c>, a name <c>rv_abi_has</c> takes, such as "ime".</summary>
    static member Has(feature: string) =
        Native.rv_abi_has feature = 1

    member private this.DiagnosticStatus(feature: string, operation: string, action: unit -> int) =
        this.EnsureActive ()

        if not (WebCoreHost.Has feature) then
            raise (NotSupportedException $"The native library does not provide {feature}")

        action () |> Interop.check operation

    /// <summary>Samples completed main-frame layout passes without flushing pending work.</summary>
    /// <remarks>Call on the host thread. None means the runtime lacks host-layout-metrics.
    /// The counter includes subtree layouts, wraps at 32 bits and resets with the frame view.
    /// Compare samples only within one document lifetime; child frames and style-only updates are excluded.</remarks>
    member this.LayoutPassCount: uint32 voption =
        this.EnsureActive ()

        if WebCoreHost.Has "host-layout-metrics" then
            let mutable count = 0u

            OptionalNative.rv_host_layout_count (handle, &count)
            |> Interop.check "rv_host_layout_count"

            ValueSome count
        else
            ValueNone

    /// <summary>Enables or disables the host's bounded rendering trace.</summary>
    /// <remarks>Call on the host thread. A change of state clears queued events.</remarks>
    /// <exception cref="T:System.NotSupportedException">The native provider has no host tracing.</exception>
    member this.SetRenderingTrace(enabled: bool) =
        this.DiagnosticStatus ("host-tracing", "rv_host_trace_enable", fun () -> Native.rv_host_trace_enable (handle, if enabled then 1 else 0))

    /// <summary>Removes the queued rendering events and returns them with the dropped count.</summary>
    /// <remarks>Times are monotonic nanoseconds; intervals can overlap. Call on the host thread.</remarks>
    /// <exception cref="T:System.NotSupportedException">The native provider has no host tracing.</exception>
    member this.DrainRenderingTrace() : Native.HostTraceEvent array * uint64 =
        let events = Array.zeroCreate<Native.HostTraceEvent> 256
        let pinned = GCHandle.Alloc (events, GCHandleType.Pinned)

        try
            let mutable written = 0
            let mutable dropped = 0UL

            this.DiagnosticStatus (
                "host-tracing",
                "rv_host_trace_drain",
                fun () -> Native.rv_host_trace_drain (handle, pinned.AddrOfPinnedObject (), events.Length, &written, &dropped)
            )

            Array.truncate written events, dropped
        finally
            pinned.Free ()

    /// <summary>Enables or disables recording of native presentation failures.</summary>
    /// <remarks>Call on the host thread. A change of state clears the last record.</remarks>
    /// <exception cref="T:System.NotSupportedException">The native provider has no host error records.</exception>
    member this.SetErrorRecording(enabled: bool) =
        this.DiagnosticStatus ("host-errors", "rv_host_error_enable", fun () -> Native.rv_host_error_enable (handle, if enabled then 1 else 0))

    /// <summary>Removes and returns the latest native presentation failure, if any.</summary>
    /// <remarks>Only the latest failure is retained. Call on the host thread.</remarks>
    /// <exception cref="T:System.NotSupportedException">The native provider has no host error records.</exception>
    member this.TakeHostError() : Native.HostErrorRecord voption =
        let records = Array.zeroCreate<Native.HostErrorRecord> 1
        let pinned = GCHandle.Alloc (records, GCHandleType.Pinned)

        try
            let mutable present = 0

            this.DiagnosticStatus (
                "host-errors",
                "rv_host_error_take",
                fun () -> Native.rv_host_error_take (handle, pinned.AddrOfPinnedObject (), &present)
            )

            if present = 0 then ValueNone else ValueSome records[0]
        finally
            pinned.Free ()

    member private this.EditHistory(command: int) : bool =
        this.EnsureActive ()

        if not (WebCoreHost.Has "editing-undo") then
            raise (NotSupportedException "The native library has no editor undo history")

        this.Input ("rv_host_edit", fun () -> Native.rv_host_edit (handle, command))

    /// <summary>Requests undo of the focused native editor's latest transaction.</summary>
    /// <returns>True when the editor handled the command; false when its history is empty.</returns>
    /// <remarks>
    /// Call on the host thread. A canceled beforeinput still counts as handled. Document replacement resets editor history.
    /// Application history stays separate.
    /// </remarks>
    /// <exception cref="T:System.NotSupportedException">Native undo is unavailable, or history replay is already active.</exception>
    member this.Undo() : bool =
        this.EditHistory 6

    /// <summary>Requests redo of the focused native editor's latest undone transaction.</summary>
    /// <returns>True when the editor handled the command; false when its redo history is empty.</returns>
    /// <remarks>Call on the host thread. A canceled beforeinput still counts as handled. New edits clear redo history.</remarks>
    /// <exception cref="T:System.NotSupportedException">Native redo is unavailable, or history replay is already active.</exception>
    member this.Redo() : bool =
        this.EditHistory 7

    /// <summary>
    /// Sets the input method's composition in the focused editable element: the text being composed, with the selection
    /// within it in UTF-16 offsets. Empty text removes it.
    /// </summary>
    member this.SetComposition(text: string, selectionStart: int, selectionEnd: int) =
        this.Input (
            "rv_host_ime_set_composition",
            fun () -> Native.rv_host_ime_set_composition (handle, Native.utf8 text, Native.utf8Length text, selectionStart, selectionEnd)
        )
        |> ignore

    /// <summary>Replaces the composition, or the selection when there is none, with <c>text</c>, as typed text.</summary>
    member this.CommitComposition(text: string) =
        this.Input ("rv_host_ime_commit", fun () -> Native.rv_host_ime_commit (handle, Native.utf8 text, Native.utf8Length text))
        |> ignore

    /// <summary>Removes the composition without committing it.</summary>
    member this.CancelComposition() =
        this.Input ("rv_host_ime_cancel", fun () -> Native.rv_host_ime_cancel handle)
        |> ignore

    /// <summary>
    /// The bounds of the composition's first line, or of the caret, in CSS pixels, where an input method places its
    /// candidate window, or None when there is neither.
    /// </summary>
    member this.CompositionRect: struct (int * int * int * int) voption =
        this.EnsureActive ()
        let mutable x = 0
        let mutable y = 0
        let mutable width = 0
        let mutable height = 0

        match Native.rv_host_ime_rect (handle, &x, &y, &width, &height) with
        | 1 -> ValueSome (struct (x, y, width, height))
        | 0 -> ValueNone
        | status -> raise (Interop.failure "rv_host_ime_rect" status)

    // Clipboard

    /// <summary>
    /// Moves the page's clipboard data through the app: <c>write</c> takes each copied type and its data, with
    /// <c>true</c> for the first type of a copy, and <c>read</c> returns the types and data a paste takes.
    /// </summary>
    member this.SetClipboard(write: string -> string -> bool -> unit, read: unit -> struct (string * string) seq) =
        this.EnsureActive ()

        clipboardWrite <-
            Native.ClipboardWrite (fun _ kind data dataLength first ->
                try
                    write (Marshal.PtrToStringUTF8 kind) (Marshal.PtrToStringUTF8 (data, dataLength)) (first <> 0)
                with error ->
                    record error)

        clipboardRead <-
            Native.ClipboardRead (fun _ request ->
                try
                    for struct (kind, data) in read () do
                        Native.rv_clipboard_offer (request, kind, Native.utf8 data, Native.utf8Length data)
                        |> Interop.check "rv_clipboard_offer"
                with error ->
                    record error)

        Native.rv_host_set_clipboard (
            handle,
            0,
            Marshal.GetFunctionPointerForDelegate<Native.ClipboardWrite> clipboardWrite,
            Marshal.GetFunctionPointerForDelegate<Native.ClipboardRead> clipboardRead,
            0n
        )
        |> Interop.check "rv_host_set_clipboard"

    interface Native.IHost with
        member _.Document = document

        member this.QueueMicrotask callback =
            this.QueueMicrotask callback

        member this.SetTimeout(action, milliseconds) =
            box (this.SetTimeout (action, float milliseconds))

        member this.ClearTimeout timer =
            match timer with
            | :? int as id -> this.ClearTimeout id
            | _ -> ()

        member this.RequestAnimationFrame callback =
            box (this.RequestAnimationFrame callback)

        member this.CancelAnimationFrame frame =
            match frame with
            | :? int as id -> this.CancelAnimationFrame id
            | _ -> ()

        member this.DeleteBetween(first, last) =
            let parent =
                if isNull this.DeletedFrom then
                    null
                else
                    box first.parentNode

            let last = Interop.handle last
            let mutable cursor = Native.rv_node_relative (Interop.handle first, 3)

            while cursor <> 0n && cursor <> last do
                let next = Native.rv_node_relative (cursor, 3)

                Native.rv_node_remove cursor
                |> Interop.check "Range.deleteContents"

                if not (isNull parent) then
                    this.DeletedFrom.Invoke parent

                Native.rv_node_release cursor
                cursor <- next

            if cursor <> 0n then
                Native.rv_node_release cursor

        member _.Listen(target, eventName, listener) =
            let registration =
                through target "addEventListener" [| eventName; box listener |] (fun args ->
                    box (Events.Listen (target :?> NativeObject, unbox<string> args[0], false, null, listener)))
                |> unbox<Registration>

            fun () ->
                through target "removeEventListener" [| eventName; box listener |] (fun _ ->
                    Events.Unlisten (session, registration)
                    null)
                |> ignore

        member _.OverrideCurrentTarget(event, read) =
            let target = event :?> NativeObject
            let previous = target.CurrentTargetOverride
            target.CurrentTargetOverride <- read
            fun () -> target.CurrentTargetOverride <- previous

    interface Native.IExpandoHost with
        member _.ExpandoSlots(target, create) =
            match target with
            | :? NativeObject as native when obj.ReferenceEquals (native.Session, session) ->
                if create && isNull native.Expandos then
                    native.Expandos <- Native.ExpandoSlots ()
                    session.Pin native

                ValueSome native.Expandos
            | _ -> ValueNone

    /// <summary>Wraps native destruction for per-host forwarding and ownership controls.</summary>
    member internal _.SetNativeDestroy(destroy: nativeint -> unit) =
        destroyNative <- destroy

    /// <summary>Adds an installation to the host's normal cleanup ownership.</summary>
    member internal _.AddCleanupInstallation(installation: IDisposable) =
        installed <- installation :: installed

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                if Environment.CurrentManagedThreadId <> thread then
                    raise (InvalidOperationException "A WebCore host is disposed on the thread that created it")

                disposed <- true
                let cleanup = Cleanup ()

                try
                    context.Stop ()
                    microtasks.Clear ()
                    timers.Clear ()
                    timerKeys.Clear ()
                    frames.Clear ()
                    idles.Clear ()
                    idleTimeouts.Clear ()
                    let installations = installed
                    installed <- []

                    for item in installations do
                        cleanup.Attempt item.Dispose

                    cleanup.Attempt (fun () ->
                        if obj.ReferenceEquals (SynchronizationContext.Current, context) then
                            SynchronizationContext.SetSynchronizationContext previousContext)

                    cleanup.Attempt (fun () ->
                        Native.rv_host_set_frame_callback (handle, 0n, 0n)
                        |> ignore)

                    cleanup.Attempt (fun () -> Events.RemoveAll session)
                    cleanup.Attempt session.Dispose

                    try
                        disposedEvent.Trigger ()
                    with error ->
                        record error
                finally
                    try
                        cleanup.Attempt (fun () -> destroyNative handle)
                    finally
                        GC.KeepAlive frameCallback

                cleanup.Finish ()
