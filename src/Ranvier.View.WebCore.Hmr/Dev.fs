namespace Ranvier.View.WebCore.Hmr

// The dev host: `dotnet run -- dev [-hmr alc|fsi|fine] [-nochecker] [-bench scenario.json]`.
// Owns the SDL window and WebCore page for the whole session; reloads swap code underneath them.
// For tests: `-hidden` keeps the window off screen, `-software` uses the software renderer, and `-sources <dir>`
// reads the project from a copy in another folder.
// The preview mode (`Dev.Preview`, flags in PreviewMode.fs) reloads a named project and mounts one of its components
// at a time from a props file. With `-panel` it opens no window: its page streams to the editor through the pipe, and
// the editor's input comes back through it.

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Text.Json
open System.Threading
open Ranvier
open Ranvier.Dom
open Ranvier.View
open Ranvier.View.Dom
open Ranvier.View.WebCore
open Ranvier.View.WebCore.Sdl
open Ranvier.View.Preview

type Strategy =
    | Alc
    | Fsi
    | Fine

type Report =
    {
        Seq: int
        Strategy: string
        Files: string
        /// How the change was applied: remount, patch, unchanged, fallback, error, skipped.
        Path: string
        Detail: string
        /// Every error of the check, the evaluation or the props file that refused the change.
        Diagnostics: string list
        DetectMs: float
        CheckMs: float
        DeliverMs: float
        mutable ApplyMs: float
        mutable TotalMs: float
        /// Stopwatch timestamp of the first change seen in this batch.
        Started: int64
    }

module private Time =
    let ms (from: int64) (until: int64) =
        float (until - from) * 1000.0
        / float Stopwatch.Frequency

    let now () =
        Stopwatch.GetTimestamp ()

/// The host process's memory, cheap enough to read at every reload.
module private Memory =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private Counters =
        val mutable Cb: uint32
        val mutable PageFaultCount: uint32
        val mutable PeakWorkingSetSize: unativeint
        val mutable WorkingSetSize: unativeint
        val mutable QuotaPeakPagedPoolUsage: unativeint
        val mutable QuotaPagedPoolUsage: unativeint
        val mutable QuotaPeakNonPagedPoolUsage: unativeint
        val mutable QuotaNonPagedPoolUsage: unativeint
        val mutable PagefileUsage: unativeint
        val mutable PeakPagefileUsage: unativeint
        val mutable PrivateUsage: unativeint

    [<DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")>]
    extern bool private getProcessMemoryInfo(nativeint proc, Counters& counters, uint32 cb)

    /// The process's private bytes on Windows, as `private <n> MiB`, and its working set elsewhere, as
    /// `working set <n> MiB`.
    let note () =
        let mib (bytes: int64) =
            bytes / 1048576L

        if OperatingSystem.IsWindows () then
            let mutable counters = Counters ()
            counters.Cb <- uint32 (Marshal.SizeOf<Counters>())

            // -1 is the pseudo-handle of the current process.
            if getProcessMemoryInfo (nativeint -1, &counters, counters.Cb) then
                $"private {mib (int64 counters.PrivateUsage)} MiB"
            else
                $"working set {mib Environment.WorkingSet} MiB"
        else
            $"working set {mib Environment.WorkingSet} MiB"

/// A file's shadow module to evaluate: the file, its module and declarations, and how each declaration binds.
type private Shadow =
    {
        File: string
        Module: string
        Decls: Delivery.Declaration list
        AliasOf: Delivery.Declaration -> string option
        NestedOf: Delivery.Declaration -> Delivery.Nested
    }

type private Step =
    {
        op: string
        name: string
        selector: string
        text: string
        contains: string
        attr: string
        /// The CSS property whose computed value an `expect` reads.
        style: string
        /// An `expect` looks once, at the step's start, without waiting.
        once: bool
        /// The number of elements an `expect` wants its selector to match; -1 when the step does not count.
        count: int
        file: string
        find: string
        replace: string
        find2: string
        replace2: string
        times: int
        value: int
        error: bool
        /// An edit sets the file's write time back to its time before the save, as a tool that restores it does.
        keepTime: bool
        /// Further files an edit writes or a revert restores with `file`: (file, find, replace).
        more: (string * string * string) list
        /// The component an `open` mounts.
        key: string
        /// The knob a `knob` sets.
        path: string
        /// The JSON text a `knob` sets.
        json: string
    }

/// How a reload batch ended.
type private Delivered =
    /// It applied, with the outcome of the props files evaluated after it.
    | Applied of props: PreviewMode.PropsOutcome option
    /// The check or FSI refused it, and it reported an error.
    | Refused
    /// It reported a restart; the preview host then exits.
    | Restarting

/// An item of the reload worker's queue.
type private Work =
    /// Files saved together, and when the first of them was seen.
    | Batch of files: string list * startedAt: int64
    /// Opens the preview of a key from a props file, or from the key's own when the file is empty, and passes the
    /// outcome on.
    | Open of key: string * file: string * reply: (Result<string, string> -> unit)
    /// The project file was saved: its Compile items are compared with the sources the host loaded.
    | ProjectSaved

type private StepResult =
    {
        Name: string
        Ok: bool
        Detail: string
        Report: Report option
    }

/// A folder the dev host watches for saves of the files that match a filter.
type private Watched =
    {
        Dir: string
        Filter: string
        /// Called with the full path of a file that was saved or created, or renamed to its name.
        Saved: string -> unit
        /// Called with the full path of a file that was deleted or renamed away.
        Gone: string -> unit
        /// The folder's watcher; null while the folder is not on disk.
        mutable Watcher: FileSystemWatcher
    }

/// What the dev host runs.
[<RequireQualifiedAccess>]
type internal DevMode =
    /// An app: its root, its props built from the window, whether the host disposes them, and the file that called
    /// `Dev.Run`, above which the project file is.
    | App of root: TemplateComponent * propsOf: (Window -> obj) * ownsProps: bool * callerFile: string
    /// One component of a named project at a time, mounted from the props file that defines its preview.
    | Preview of PreviewMode.PreviewArgs

type internal DevHost(argv: string array, title: string, width: int, height: int, mode: DevMode) =
    let arg name =
        match Array.tryFindIndex ((=) name) argv with
        | Some i when i + 1 < argv.Length -> Some argv[i + 1]
        | _ -> None

    let isPreview =
        match mode with
        | DevMode.Preview _ -> true
        | DevMode.App _ -> false

    /// Whether the preview streams its page to the editor (`-panel`) in place of opening a window.
    let panel = isPreview && Array.contains "-panel" argv

    // The preview reloads through fine alone, the strategy that mounts its root from a props file.
    let strategy =
        if isPreview then
            Fine
        else
            match arg "-hmr" with
            | Some "alc" -> Alc
            | Some "fsi" -> Fsi
            | _ -> Fine

    let useChecker = not (Array.contains "-nochecker" argv)

    let started = Time.now ()

    let project =
        match mode with
        | DevMode.Preview args -> PreviewMode.loadProject args
        | DevMode.App (callerFile = callerFile) ->
            // `-sources <dir>` reads the project from another folder than the one it was built in: a test runs the host
            // against a copy of its fixture.
            match arg "-sources" with
            | Some dir -> Delivery.loadProject (Path.Combine (Path.GetFullPath dir, "Program.fs"))
            | None -> Delivery.loadProject callerFile

    /// The assembly the reloaded project builds: the app itself, or the previewed project's assembly.
    let built =
        match mode with
        | DevMode.App _ -> Reflection.Assembly.GetEntryAssembly ()
        | DevMode.Preview _ -> Reflection.Assembly.Load (Reflection.AssemblyName project.Name)

    /// Declaration stamps the fingerprinting dev compiler embedded: file name -> stamps. Empty for an fsc build.
    let embedded =
        built.GetCustomAttributes (typeof<Reflection.AssemblyMetadataAttribute>, false)
        |> Seq.cast<Reflection.AssemblyMetadataAttribute>
        |> Seq.filter (fun a -> a.Key.StartsWith Stamps.prefix)
        |> Seq.map (fun a ->
            let rest = a.Key.Substring Stamps.prefix.Length
            let i = rest.IndexOf ':'
            let parts = a.Value.Split '|'

            rest.Substring (0, i),
            {
                Stamps.Key = rest.Substring (i + 1)
                Stamps.Hash = parts[0]
                Stamps.StartLine = int parts[1]
                Stamps.EndLine = int parts[2]
            })
        |> Seq.groupBy fst
        |> Seq.map (fun (file, xs) -> file, xs |> Seq.map snd |> Seq.toArray)
        |> dict

    let stampedBuild =
        built.GetCustomAttributes (typeof<Reflection.AssemblyMetadataAttribute>, false)
        |> Seq.cast<Reflection.AssemblyMetadataAttribute>
        |> Seq.exists (fun a -> a.Key = Stamps.compilerKey && a.Value = "fickle")

    // A build compiled by the same compiler as FSI needs no FSI baseline; `-baseline` forces one anyway.
    let skipBaseline =
        (stampedBuild
         && not (Array.contains "-baseline" argv))
        || Array.contains "-nobaseline" argv

    let registry = Remount.Registry ()
    let remounter = Remount.Remounter registry
    let engine = Fine.Engine registry
    let ui = ConcurrentQueue<unit -> unit>()
    let work = new BlockingCollection<Work> ()
    let pending = ConcurrentDictionary<string, int64>()
    let lastText = Dictionary<string, string>()
    /// The text of each file as last applied successfully: type-change decisions compare against it.
    let applied = Dictionary<string, string>()
    let mutable gateReady = false
    let mutable driftFiles: string list = []
    /// Worker thread: component keys seen, and the module that last evaluated each module-level value.
    let componentKeys = HashSet<string>()
    let definedIn = Dictionary<struct (string * string), string>()
    /// Worker thread: the stamps of each file as last applied, the module each module name last evaluated into,
    /// and the files whose FSI baseline exists.
    let appliedStamps = Dictionary<string, Stamps.Stamp array>()
    let latestModule = Dictionary<string, string>()
    let baselined = HashSet<string>()
    let lazyBaseline = not (Array.contains "-nolazybaseline" argv)
    /// Whether the shadow modules of a save, and its first-touch baselines, share FSI evaluations (see `maxBatch`).
    let batching = not (Array.contains "-nobatch" argv)
    /// The most files one FSI evaluation takes. FSI's later evaluations in the session slow down with the size of
    /// the largest evaluations, faster than in proportion to their files: after evaluations of 60 files, a one-file
    /// evaluation took about 9 times as long.
    let maxBatch = 4
    let reports = ResizeArray<Report>()
    let reportArrived = new AutoResetEvent false
    let mutable seq = 0
    let mutable ready = false
    let mutable window: Window = Unchecked.defaultof<_>
    let mutable surface: PreviewSurface = Unchecked.defaultof<_>
    let mutable graph: Graph = Unchecked.defaultof<_>
    let mutable mounted: Mounting.Mounted option = None
    let mutable container: Element = Unchecked.defaultof<_>
    /// Window thread: the reports to publish at the next frame step, oldest first.
    let presenting = ResizeArray<Report>()
    /// The key of the mounted root: the app's root, or the open preview's component; empty while no preview is open.
    let mutable rootKey = ""
    /// The root's props, built from the window once it exists (a GPU context lives as long as the window), or by the
    /// open preview.
    let mutable props: obj = null
    let mutable generation = 0
    let mutable title = title
    /// Preview mode, window thread: the latest preview of each key, and the session the open one runs in.
    let previews = Dictionary<string, Preview>()
    let mutable session: PreviewSession = Unchecked.defaultof<_>
    /// Preview mode, window thread: the key the cells of the open root are instrumented under, the root definition last
    /// registered under the preview's key, whether the root missed a reload while its props file failed, whether a
    /// structural change waits for the root's next props to remount, and the exit code.
    let mutable rootCells = ""
    let mutable unkeyedRoot: TemplateComponent = Unchecked.defaultof<_>
    let mutable rootBehind = false
    let mutable remountPending = false
    /// Preview mode, window thread: the instrumented root of the last mount that succeeded, the key of its cells and
    /// the props it mounted with, and the reason the next mount owes a state reset: a function's argument set while a
    /// remount was pending, or a reload's reset that came while the root had no props to mount with.
    let mutable mountedRoot: TemplateComponent = Unchecked.defaultof<_>
    let mutable mountedCells = ""
    let mutable mountedProps: obj = null
    let mutable resetOwed: string option = None
    let mutable exitCode = 0
    /// Preview mode, worker thread: the props files that wait for the next applied reload, the props file of each key,
    /// the files left stale after the open component's file, and each source's text with the names it declares.
    let waitingProps = HashSet<string>()
    let propsFileOf = Dictionary<string, string>()
    /// Preview mode, worker thread: how each props file that failed its last evaluation fared, and the files noted as
    /// not checked by declaration. Window thread: the key of an open that failed for its props file while no component
    /// was open, which mounts once that file loads.
    let propsState = Dictionary<string, PreviewMode.PropsStatus>()
    /// Preview mode, worker thread: the preview each props file defined at its last evaluation, with the file's text
    /// then and the count of whole-file evaluations then.
    let propsLoaded = Dictionary<string, struct (string * int * Preview)>()
    /// Worker thread: the number of sources evaluated whole so far. Such an evaluation defines the names of the
    /// source's module again in FSI, which a props file evaluated afterwards binds to.
    let mutable wholeEvals = 0
    let unreadNoted = HashSet<string>()
    /// Preview mode, worker thread: the props files of the folder that the warm-up left unevaluated. An open evaluates
    /// its own; the others are evaluated when an open finds no file that defines its component.
    let unevaluatedProps = HashSet<string>()
    let mutable wanted: string option = None
    /// Preview mode, worker thread: the key of an open that failed for its props file while no component was open. Its
    /// props file stands for the open one in the statuses of later reloads, until a component is open.
    let mutable asked: string option = None

    /// Preview mode: the key of the open preview, or of the key an open asked for while none was open, whose last build
    /// for a reload, a props file or an open threw; empty when it built. Written on the window thread, read by the worker,
    /// so a save that evaluates nothing repeats the failure.
    [<VolatileField>]
    let mutable brokenBuild = ""

    /// The reports the worker posted whose apply closures have not run on the window thread yet.
    let mutable postsPending = 0

    /// 1 while the reload worker runs an item of its queue: a batch, an open or a save of the project file.
    let mutable workerBusy = 0

    /// Preview mode, window thread: the diagnostics the apply closure of the report being applied adds to the report.
    let mutable applyDiagnostics: string list = []
    /// Preview mode, worker thread: queues the report of the open that `-open` asked for, once the warm-up has ended.
    let mutable openAtStart: (unit -> unit) option = None
    /// Preview mode: 1 while a save of the project file waits in the worker's queue.
    let mutable projectSaved = 0
    let leftStale = HashSet<string>()
    let declared = Dictionary<string, struct (DateTime * int64) * string list>()
    let benching = (arg "-bench").IsSome
    /// Preview mode: the pipe to the editor, the status that ends the warm-up once it ends, and the latest status sent
    /// after it. Window thread: whether the open preview's knobs are due to the editor, the exceptions sent as faults,
    /// how many of the page's errors were read, and the key of a restore that came before the first mount.
    let mutable pipe: PreviewPipe option = None
    let mutable readyStatus: Protocol.Frame option = None
    let mutable readyState: Protocol.Status option = None
    let mutable lastStatus: Protocol.Frame option = None

    /// Preview mode, window thread: whether the worker has sent the status that ends the warm-up, and the window thread
    /// has the report of `-open` among the reports it publishes. The knobs and the notes wait for it, so `ready` is the
    /// first message after `hello`, and the status of `-open` comes before any note.
    let mutable warmed = false

    /// Window thread: the last status of a reload, an open or a knob, which the notes on the styles repeat.
    let mutable lastState: Protocol.Status option = None
    let mutable knobsDue = false
    /// Window thread: the frames and the notes that wait for the status that ends the warm-up.
    let heldFrames = ResizeArray<Protocol.Frame>()
    let heldNotes = ResizeArray<string>()
    let faultsSent = HashSet<exn>(HashIdentity.Reference)
    let mutable errorsRead = 0
    let mutable restoredFor: string option = None
    /// Preview mode, window thread: the page's style elements, the text of the named stylesheets last set, and the
    /// pending notes on the styles: a stylesheet that threw, a Ranvier.Css.View without its log of applied classes.
    let mutable namedStyle: Element = Unchecked.defaultof<_>
    let mutable extractedStyle: Element = Unchecked.defaultof<_>
    let mutable namedText = ""
    let styleNotes = ResizeArray<string>()

    /// Preview mode: whether the host puts the CSS of the classes the project's templates apply on the page (`-css`).
    let cssEnabled =
        match mode with
        | DevMode.Preview args -> args.Css
        | DevMode.App _ -> false

    /// Preview mode with `-css`, window thread: Ranvier.Css.View's log of applied classes, while it reads; the number of
    /// its classes taken, and of those on the page; and their CSS text, in the log's order.
    let mutable appliedStyles: PreviewMode.AppliedStyles option = None
    let mutable stylesTaken = 0
    let mutable stylesShown = 0
    let appliedText = Text.StringBuilder ()

    /// Preview mode, window thread: the notes on the log of applied classes that wait for the report of the work that
    /// applied those classes, so the note comes with that report or after it.
    let heldStyleNotes = ResizeArray<string>()

    let alc = lazy (Delivery.AlcDelivery project)
    let fsi = lazy (Delivery.FsiDelivery project)
    let gate = lazy (Delivery.CheckerGate project)

    let stampContext =
        lazy (Stamps.context project.Fsproj (Array.ofList (Delivery.compilerArgs project @ project.Sources)))

    let log (s: string) =
        Console.WriteLine ("[hmr] " + s)

    /// The text of a file, read without holding off an editor's save.
    let readText (f: string) =
        Files.readText f

    /// Worker thread: the text of each file on disk, read again once the file's write time or length moves. Two seconds
    /// cover the coarsest clock of a file system (FAT's).
    let fileTexts = Files.ReadCache (TimeSpan.FromSeconds 2.0)

    /// Runs `f` on the window thread and waits for its result.
    let onUi (f: unit -> 'T) : 'T =
        let result = TaskCompletionSourceSlim<'T>()

        ui.Enqueue (fun () ->
            try
                result.Set (Ok (f ()))
            with e ->
                result.Set (Error e))

        result.Wait ()

    /// Sends `frame` to the editor; with no pipe or no editor connected, it is dropped. Thread-safe.
    let send (frame: Protocol.Frame) =
        match pipe with
        | Some p -> p.Send frame
        | None -> ()

    /// Window thread: sends a status frame to the editor, unless it repeats the latest one. An editor that connects later
    /// receives the latest one in its greeting.
    let sendStatusFrame (frame: Protocol.Frame) =
        if pipe.IsSome && Some frame <> lastStatus then
            lastStatus <- Some frame
            send frame

    /// Window thread: sends a status of a reload, an open or a knob to the editor; the notes on the styles repeat the
    /// last one.
    let sendStatus (status: Protocol.Status) =
        if pipe.IsSome then
            lastState <- Some status
            let frame = PreviewMessage.frame status
            lastStatus <- Some frame
            send frame

    /// Window thread: sends `frame` to the editor once the status that ends the warm-up has gone; until then the frame
    /// is held, in order, so `ready` is the first message after `hello`.
    let sendAfterReady (frame: Protocol.Frame) =
        if pipe.IsSome then
            if warmed && heldFrames.Count = 0 then
                send frame
            else
                heldFrames.Add frame

    /// Window thread: sends an exception of the previewed component's setup, mount or bindings to the editor, once.
    let faulted (error: exn) =
        if pipe.IsSome && faultsSent.Add error then
            sendAfterReady (PreviewMessage.frame (PreviewMessage.fault error))

    /// Window thread: tells the editor what a request of its own came to, in the last status it got, which keeps its
    /// state and diagnostics: a rejected knob value leaves a failed reload failed. A note on a request that came
    /// during the warm-up is held until the status that ends it has gone.
    let sendNote (note: string) =
        log $"pipe: {note}"

        if pipe.IsSome then
            if warmed && heldNotes.Count = 0 then
                sendStatusFrame (PreviewMessage.frame (PreviewMessage.styles lastState [ note ]))
            else
                heldNotes.Add note

    /// Window thread: sends the frames and the notes held during the warm-up, the notes once the reports due are
    /// published, since a note repeats the last status.
    let sendHeld (reportsDue: bool) =
        if warmed then
            if heldFrames.Count > 0 then
                let frames = heldFrames.ToArray ()
                heldFrames.Clear ()

                for frame in frames do
                    send frame

            if heldNotes.Count > 0 && not reportsDue then
                let notes = heldNotes.ToArray ()
                heldNotes.Clear ()

                for note in notes do
                    sendStatusFrame (PreviewMessage.frame (PreviewMessage.styles lastState [ note ]))

    /// Window thread: sends the last status of a reload or an open again when a note followed it, so the note goes once
    /// the request it was about succeeds.
    let clearNote () =
        match lastState with
        | Some status when pipe.IsSome -> sendStatusFrame (PreviewMessage.frame status)
        | _ -> ()

    // -----------------------------------------------------------------------------------------------------------
    // Styles (preview mode)

    /// Window thread: puts the CSS text of the session's stylesheets, in order, in the named style element. A
    /// stylesheet that throws is left out, with a note.
    let applyNamed () =
        if not (isNull (box namedStyle)) then
            let texts = ResizeArray<string>()

            for name, css in session.Stylesheets do
                try
                    texts.Add (css ())
                with e ->
                    let e =
                        match e with
                        | :? Reflection.TargetInvocationException as t when not (isNull t.InnerException) -> t.InnerException
                        | _ -> e

                    styleNotes.Add $"stylesheet {name}: {e.Message}"

            let text = String.Join ("\n", texts)

            if text <> namedText then
                namedText <- text
                namedStyle.textContent <- text

    /// Preview mode, window thread: disposes the run before the one the mounted view now runs on, and puts that one's
    /// stylesheets on the page.
    let commitRun () =
        session.Commit ()
        applyNamed ()

    /// Window thread: logs the pending notes on the styles, and sends them to the editor in the last status it got, which
    /// keeps its state and diagnostics: a failed reload stays failed.
    let publishStyleNotes () =
        if styleNotes.Count > 0 then
            let notes = List.ofSeq styleNotes
            styleNotes.Clear ()
            log $"""noted: {String.Join ("; ", notes)}"""
            sendStatusFrame (PreviewMessage.frame (PreviewMessage.styles lastState notes))

    /// Window thread: appends the CSS text of the classes Ranvier.Css.View logged since the last call to the extracted
    /// style element, and logs the change. The text of each class taken before stays. A class whose rules fail to render
    /// stays off the page, with a note. A log that fails to read gives the note of a project without one, once, and the
    /// host reads it no more. The notes wait in `heldStyleNotes`.
    let takeAppliedStyles () =
        match appliedStyles with
        | Some styles ->
            let classes (n: int) =
                if n = 1 then "1 class" else $"{n} classes"

            try
                if styles.Count () > stylesTaken then
                    let added = styles.After stylesTaken
                    // The classes recorded after `After` read the log are taken at the next call.
                    stylesTaken <- stylesTaken + added.Length
                    let failed = ResizeArray<string * string>()
                    let mutable shown = 0

                    for name, css in added do
                        match css with
                        | Ok css ->
                            appliedText.Append(css).Append('\n') |> ignore
                            shown <- shown + 1
                        | Error why ->
                            log $"styles: the rules of {name} did not render: {why}"
                            failed.Add (name, why)

                    if shown > 0 then
                        stylesShown <- stylesShown + shown
                        extractedStyle.textContent <- appliedText.ToString ()
                        log $"styles: {classes stylesShown}, {shown} added"

                    if failed.Count > 0 then
                        heldStyleNotes.Add (PreviewMode.renderFailed (List.ofSeq failed))
            with e ->
                appliedStyles <- None
                log $"styles: Ranvier.Css.View's log could not be read, so the host reads it no more: {e}"
                heldStyleNotes.Add PreviewMode.StylesNotReported
        | None -> ()

    /// Window thread: passes the held notes on the log of applied classes to the notes on the styles.
    let releaseStyleNotes () =
        if heldStyleNotes.Count > 0 then
            styleNotes.AddRange heldStyleNotes
            heldStyleNotes.Clear ()

    // -----------------------------------------------------------------------------------------------------------
    // Mounting

    let unmount () =
        match mounted with
        | Some m ->
            graph.Run (fun () -> m.Dispose ())

            surface.Host.Document.body.removeChild container
            |> ignore

            mounted <- None
        | None -> ()

    let mountDefinition (definition: TemplateComponent) =
        let doc = surface.Host.Document
        container <- doc.createElement "div"
        doc.body.appendChild container |> ignore

        let m =
            try
                Mounting.mount graph None (List.iter surface.Host.Report) container None (fun context ->
                    Program.run (Reflect.view definition props) context.Backend)
            with _ ->
                doc.body.removeChild container |> ignore
                reraise ()

        mounted <- Some m

    /// Preview mode, window thread: the key that the cells of a root definition take. A definition with no key, such as
    /// the component of a type or a function's result that the props file builds on each run, registers under the
    /// preview's key in place of the one registered before it.
    let keyRoot (definition: TemplateComponent) : string =
        let key =
            match registry.KeyOf definition with
            | ValueSome key -> key
            | ValueNone ->
                if not (isNull (box unkeyedRoot)) then
                    registry.Forget unkeyedRoot

                unkeyedRoot <- definition
                registry.Register (rootKey, definition)
                rootKey

        if key <> rootKey && key <> rootCells then
            log $"the preview {rootKey} renders the component {key}, so reloads patch its root under {key}"

        rootCells <- key
        key

    /// Preview mode, window thread: runs `preview` in the session, after which its knobs are due to the editor. A restore that came before the first mount for another key than `preview`'s is dropped first.
    let runPreview (preview: Preview) : PreviewView =
        match restoredFor with
        | Some key when key <> preview.Key && session.Key = "" ->
            log $"pipe: the restore for {key} is dropped, since {preview.Key} runs first"
            session.Reset ()
        | _ -> ()

        restoredFor <- None
        knobsDue <- true
        // The run before this one lives until a mount or a patch takes this one's view (`commitRun`), so a mount that
        // fails goes back to props that are still live (`session.Rollback`). The page takes the run's stylesheets with
        // the commit: a run whose view never mounts leaves the page's styles as they were.
        session.Stage preview

    /// The root to mount and its props: the app's latest root, or what the open preview renders, run again with the
    /// knob values the session holds.
    let rootView () : TemplateComponent * obj =
        match mode with
        | DevMode.App _ -> (registry.Latest rootKey).Value, props
        | DevMode.Preview _ ->
            let view = runPreview previews[rootKey]
            keyRoot view.Definition |> ignore
            view.Definition, view.Props

    /// Mounts `root` with `rootProps` in place of the mounted tree, carrying its state over unless `fresh`, or unless a
    /// reset is owed. alc and fsi mount the registry's latest root. In preview mode, a mount that throws leaves the
    /// window on the last good mount, mounted again with its state and the props its root last ran on, and the exception
    /// goes on to the caller, which reports it; the exception says so when the last good mount fails as well.
    let remountAs (fresh: bool) (root: TemplateComponent) (rootProps: obj) =
        let sw = Stopwatch.StartNew ()
        let owed = if fresh then None else resetOwed

        // Read while the root's instance is live: a patch since the mount may have given it newer props.
        let saved =
            if
                isPreview
                && strategy = Fine
                && not (isNull (box mountedRoot))
            then
                let lastProps =
                    engine.Props mountedCells
                    |> ValueOption.defaultValue mountedProps

                Some (engine.Save (), lastProps)
            else
                None

        props <- rootProps

        try
            let definition =
                match strategy with
                | Fine ->
                    engine.Reset ()

                    if fresh || owed.IsSome then
                        engine.Forget ()

                    graph.Run (fun () -> engine.Instrument (root, rootKey))
                | _ -> remounter.Prepare rootKey

            unmount ()
            mountDefinition definition
            mountedRoot <- definition
        with e when saved.IsSome ->
            let state, lastProps = saved.Value
            engine.Restore state
            props <- lastProps
            rootCells <- mountedCells
            // The last good view mounts again on the props of the run before the one that failed to mount. An open of
            // another key has no such run: its session started over, and the caller runs the last good preview again.
            if not (session.Rollback ()) then
                log "the run that failed to mount has no run before it to go back to"

            if mounted.IsNone then
                try
                    mountDefinition mountedRoot
                with again ->
                    let failure =
                        $"the last good view failed to mount again, so the window is empty: {again.Message}"

                    log failure
                    raise (InvalidOperationException ($"{e.Message}; {failure}", e))

            reraise ()

        mountedCells <- rootCells
        mountedProps <- rootProps
        rootBehind <- false
        remountPending <- false
        resetOwed <- None

        if isPreview then
            commitRun ()

        let outcome =
            if strategy = Fine then
                engine.Outcome
            else
                remounter.Outcome

        let state =
            $"state: {outcome.Copied} signals kept ({outcome.Converted} via JSON, {outcome.Skipped.Count} lost)"

        sw.Elapsed.TotalMilliseconds,
        (match owed with
         | Some why -> $"{why}; {state}"
         | None -> state)

    let remountWith (root: TemplateComponent) (rootProps: obj) =
        remountAs false root rootProps

    let remount () =
        let root, rootProps = rootView ()
        remountWith root rootProps

    /// Gives the open root new props of its preview: a patch with the newest definition of its key, a rebridge for a root
    /// behind a reload, a remount when no instance was bridged, and a fresh mount when `fresh`.
    let applyProps (fresh: bool) (root: TemplateComponent) (rootProps: obj) : string =
        props <- rootProps

        if fresh then
            let ms, state = remountAs true root rootProps
            $"rebuilt, remounted fresh in {ms:F1} ms; {PreviewMode.FunctionReset}; {state}"
        else
            let outcome =
                graph.Run (fun () ->
                    if rootBehind then
                        engine.Rebridge (rootCells, rootProps)
                    else
                        let definition =
                            registry.Latest rootCells
                            |> ValueOption.defaultValue root

                        engine.Patch (rootCells, definition, false, ValueSome rootProps))

            match outcome with
            | Fine.Patched (_, _, _, _, bridged) when bridged > 0 ->
                commitRun ()
                $"rebuilt, {bridged} bridged"
            | _ ->
                let ms, state = remountWith root rootProps
                $"rebuilt, remounted in {ms:F1} ms; {state}"

    /// Runs the open preview again with the knob values stored after a change to the knob at `path`, and patches its root
    /// with the new props and the newest definition of its key: each live instance keeps its signals, and a function's
    /// new scalar argument reaches the setup and the readers. A root behind a reload keeps the setup its instances run. A
    /// root with no live instance, or a new template structure, mounts again instead; any other argument of a function
    /// mounts it fresh, with its state reset. While a structural change waits for the root's props file, the value is
    /// stored and the outcome is the waiting detail; the pending remount then mounts fresh when the value is such an
    /// argument.
    let rebuild (path: string) : string =
        let kind =
            session.Knobs
            |> Array.tryFind (fun knob -> knob.path = path)
            |> Option.map _.kind
            |> Option.defaultValue ""

        if remountPending then
            // The root waits for its props file; the pending remount runs with the value the session stored.
            if
                resetOwed.IsNone
                && PreviewMode.argumentResets path kind
            then
                resetOwed <- Some PreviewMode.FunctionReset

            PreviewMode.WaitingDetail
        else
            let root, rootProps = rootView ()
            applyProps (PreviewMode.argumentResets path kind) root rootProps

    /// Sets a knob of the open preview: the bench's `knob` step and the pipe's `set` both come here. A failure comes
    /// back as the error; a props build that throws leaves the mounted tree as it was.
    let setKnob (path: string) (value: string) : Result<string, string> =
        if not isPreview then
            Error "knobs belong to Dev.Preview"
        elif rootKey = "" then
            Error "no component is open"
        else
            let rebuilding = ref false

            let rebuild (path: string) =
                rebuilding.Value <- true
                rebuild path

            try
                PreviewMode.setKnob session rebuild path value
            with e ->
                faulted e
                // The instances keep the props of the run before the one they refused.
                session.Rollback () |> ignore

                // A signal knob's write runs the effects that read it; a value knob runs the preview and its setup again.
                if rebuilding.Value then
                    Error $"the preview did not take the value: {PreviewMode.messageOf e}"
                else
                    Error $"an effect of the knob's signal threw: {PreviewMode.messageOf e}"

    /// Mounts the preview of `key`, defined by the props file `propsFile`, in place of the open one. Its knobs start over,
    /// and so does its state: a component that the tree of another key also rendered mounts fresh. The open key mounted
    /// again keeps its state. When `key` fails to build or mount, the previous component stays mounted, its knobs start
    /// over unless it is `key`, and the error reports both outcomes, with a diagnostic of the props file when the preview
    /// failed to build. While no component is open, a key whose preview failed to build mounts once its props file loads.
    let openPreview (key: string) (propsFile: string option) : Result<string, string * string list> =
        if not (previews.ContainsKey key) then
            Error ($"no props file defines {key}", [])
        else
            let previous = rootKey
            let previousCells = rootCells
            let built = ref false
            rootKey <- key

            try
                let root, rootProps = rootView ()
                built.Value <- true
                let ms, _ = remountAs (key <> previous) root rootProps
                brokenBuild <- ""
                title <- PreviewMode.title key
                surface.Title <- title
                Ok $"opened {key}, mounted in {ms:F1} ms"
            with e ->
                faulted e
                rootKey <- previous
                rootCells <- previousCells

                let diagnostics =
                    match propsFile with
                    | Some file when not built.Value -> [ PreviewMode.buildDiagnostic file e ]
                    | _ -> []

                if
                    not built.Value
                    && (key = previous || previous = "")
                then
                    brokenBuild <- key

                    if previous = "" then
                        wanted <- Some key

                let restored =
                    if previous = "" then
                        "no component is open"
                    elif key = previous && mounted.IsSome then
                        $"{previous} stays mounted as it was"
                    elif mounted.IsSome then
                        // The session started over for `key`: the mounted view takes the props of a new run of its own
                        // preview, and with them its knobs. A patch cannot tell that an argument of a function went back
                        // to its first value unless the argument is a scalar, so such an argument mounts fresh.
                        let argumentKnob () =
                            session.Knobs
                            |> Array.exists (fun knob -> PreviewMode.argumentResets knob.path knob.kind)

                        try
                            if remountPending then
                                runPreview previews[previous] |> ignore

                                if resetOwed.IsNone && argumentKnob () then
                                    resetOwed <- Some PreviewMode.FunctionReset
                            else
                                let root, rootProps = rootView ()

                                applyProps (argumentKnob ()) root rootProps
                                |> ignore

                            $"{previous} stays mounted, with fresh knobs"
                        with again ->
                            $"{previous} stays mounted on its earlier props; its knobs started over, and the view failed to take them: {again.Message}"
                    else
                        try
                            remount () |> ignore
                            $"{previous} mounted again with fresh knobs"
                        with again ->
                            if mounted.IsNone then
                                rootKey <- ""

                            $"{previous} failed to mount again: {again.Message}"

                let reason =
                    if built.Value then
                        PreviewMode.messageOf e
                    else
                        $"its preview failed to build: {PreviewMode.messageOf e}"

                Error ($"{key}: {reason}; {restored}", diagnostics)

    // -----------------------------------------------------------------------------------------------------------
    // Reload pipeline (worker thread), applied on the window thread

    let publish (report: Report) =
        lock reports (fun () -> reports.Add report)

        log (
            $"#{report.Seq} {report.Strategy} {report.Files}: {report.Path} | detect {report.DetectMs:F0} check {report.CheckMs:F0} "
            + $"deliver {report.DeliverMs:F0} apply {report.ApplyMs:F1} total {report.TotalMs:F0} ms | {report.Detail} | {Memory.note ()}"
        )

        surface.Title <- $"{title} | HMR {report.Strategy}: {report.Path} in {report.TotalMs:F0} ms"
        reportArrived.Set () |> ignore

        match pipe, mode with
        | Some _, DevMode.Preview args ->
            // The checker and FSI name a file without its folder.
            let files =
                project.Sources
                @ PreviewMode.propsFiles args.Props

            let diagnostics =
                report.Diagnostics
                |> List.map (PreviewMessage.fullPath files)

            // The log keeps the detail whole; the status carries each error's text once, in its diagnostics.
            let detail = PreviewMode.statusDetail report.Detail report.Diagnostics
            sendStatus (PreviewMessage.status report.Path detail report.TotalMs diagnostics)
        | _ -> ()

    let post (report: Report) (apply: unit -> string * string) =
        // Window thread: applies the report and adds it to the reports to publish.
        let applyReport () =
            let sw = Stopwatch.StartNew ()
            let noted = styleNotes.Count
            applyDiagnostics <- []

            // The report carries the exception's message; its stack trace goes to the log, and to the editor as a fault.
            let path, detail =
                try
                    apply ()
                with e ->
                    faulted e
                    log $"#{report.Seq} the reload failed as it applied: {e}"

                    // The root's instances keep the props of the run before the one this reload staged.
                    if isPreview && not (isNull (box session)) then
                        session.Rollback () |> ignore

                    "error", PreviewMode.messageOf e

            report.ApplyMs <- sw.Elapsed.TotalMilliseconds

            // The classes the reload applied go on the page now, and the notes on them come with its report.
            takeAppliedStyles ()
            releaseStyleNotes ()

            // The report carries the notes on the styles of the runs it made; a waiting report keeps its exact detail.
            let detail =
                if styleNotes.Count > noted && path <> "waiting" then
                    let notes =
                        String.Join ("; ", styleNotes.GetRange (noted, styleNotes.Count - noted))

                    styleNotes.RemoveRange (noted, styleNotes.Count - noted)
                    if detail = "" then notes else $"{detail}; {notes}"
                else
                    detail

            // An open's detail starts with `opened <key>`, and the batch's notes follow it.
            presenting.Add
                { report with
                    Path = path
                    Detail =
                        if report.Detail = "" then
                            detail
                        elif path = "open" && detail <> "" then
                            $"""{detail}; {report.Detail.TrimEnd (';', ' ')}"""
                        else
                            report.Detail + " " + detail
                    Diagnostics = report.Diagnostics @ applyDiagnostics
                }

            applyDiagnostics <- []

        Interlocked.Increment &postsPending |> ignore

        ui.Enqueue (fun () ->
            try
                applyReport ()
            finally
                Interlocked.Decrement &postsPending |> ignore)

    let fail (report: Report) (errors: string list) =
        let r =
            { report with
                Path = "error"
                Detail = String.Join (" | ", errors |> List.truncate 3)
                Diagnostics = errors
            }

        ui.Enqueue (fun () -> presenting.Add r)

    /// Reports an exception the reload pipeline raised: its message in the report, and its stack trace in the log.
    let crash (report: Report) (error: exn) =
        log $"#{report.Seq} the reload failed: {error}"

        let r =
            { report with
                Path = "error"
                Detail = PreviewMode.messageOf error
            }

        ui.Enqueue (fun () -> presenting.Add r)

    let register (components: (string * TemplateComponent) list) =
        for (k, d) in components do
            registry.Register (k, d)

    let deliverAlc (report: Report) =
        match alc.Value.Compile () with
        | Ok c ->
            post
                { report with
                    DeliverMs = c.CompileMs + c.LoadMs
                    Detail = $"compile {c.CompileMs:F0} load {c.LoadMs:F0} ms;"
                }
                (fun () ->
                    register c.Components
                    let ms, state = remount ()
                    "remount", state)
        | Error errors -> fail report errors

    let deliverFsi (report: Report) (files: string list) =
        let sw = Stopwatch.StartNew ()

        let results = files |> List.map fsi.Value.Load

        match
            results
            |> List.choose (function
                | Error e -> Some e
                | _ -> None)
        with
        | [] ->
            let components =
                results
                |> List.collect (function
                    | Ok e -> e.Components
                    | _ -> [])

            post
                { report with
                    DeliverMs = sw.Elapsed.TotalMilliseconds
                    Detail = $"eval {components.Length} components;"
                }
                (fun () ->
                    register components
                    let _, state = remount ()
                    "remount", state)
        | errors -> fail report (List.concat errors)

    /// Reports a change the host leaves unapplied until the app restarts. The preview host then exits with
    /// `Dev.RestartExitCode`.
    let restart (report: Report) (why: string) =
        let r =
            { report with
                Path = "restart"
                Detail = why
            }

        ui.Enqueue (fun () -> presenting.Add r)

    /// The folder of the shadow modules.
    let shadowDir = Path.Combine (project.Dir, "obj", "hmr", "fine")

    /// Writes the shadow module of a file, at the next generation, and returns its path and module name.
    let writeShadow (s: Shadow) (abbreviations: (string * string) list) =
        generation <- generation + 1
        Directory.CreateDirectory shadowDir |> ignore

        let shadow =
            Path.Combine (shadowDir, $"{Path.GetFileNameWithoutExtension s.File}__hmr{generation}.fs")

        File.WriteAllText (shadow, Delivery.shadowModule s.File s.Module generation s.Decls s.AliasOf s.NestedOf abbreviations)
        shadow, $"{s.Module}__hmr{generation}"

    /// Records a live shadow module that evaluated: the components it defines, the module that now holds each value
    /// and nested module it evaluated, and the latest generation of the file's module.
    let recordShadow (s: Shadow) (shadowModule: string) (components: (string * TemplateComponent) list) =
        for (k, _) in components do
            componentKeys.Add k |> ignore

        for d in s.Decls do
            let evaluated =
                match d.Kind with
                | "let" ->
                    d.IsValue
                    && not (isNull d.Name)
                    && (s.AliasOf d).IsNone
                | "module" -> s.NestedOf d = Delivery.Reevaluate
                | _ -> false

            if evaluated then
                definedIn[struct (s.File, d.Name)] <- shadowModule

        latestModule[s.Module] <- shadowModule

    /// Evaluates a file's lets and nested modules in a shadow module that opens the module already in use.
    let shadowLoad
        (f: string)
        (moduleName: string)
        (decls: Delivery.Declaration list)
        (aliasOf: Delivery.Declaration -> string option)
        (nestedOf: Delivery.Declaration -> Delivery.Nested)
        (abbreviations: (string * string) list)
        (live: bool)
        =
        let s =
            {
                File = f
                Module = moduleName
                Decls = decls
                AliasOf = aliasOf
                NestedOf = nestedOf
            }

        let shadow, shadowModule = writeShadow s abbreviations
        let result = fsi.Value.Load shadow

        match result with
        | Ok e when live -> recordShadow s shadowModule e.Components
        | _ -> ()

        result

    /// A file's names for the modules that reloaded: each module whose latest generation is not the module itself.
    let abbreviationsFor (latest: Dictionary<string, string>) (moduleName: string) =
        [
            for KeyValue (m, newest) in latest do
                if m <> moduleName && newest <> m then
                    yield (m, newest)
        ]

    /// Evaluates the shadow modules of several files as one FSI evaluation, in order, and returns each file's
    /// components. Live shadow modules abbreviate the modules reloaded before them, the ones earlier in the list
    /// included, as shadow modules evaluated one by one would. On an error the host's records stay as they were.
    let shadowLoadAll (shadows: Shadow list) (live: bool) : Result<(Shadow * Delivery.Evaluated) list, string list> =
        let latest = Dictionary<string, string>(latestModule)

        let written =
            [
                for s in shadows do
                    let abbreviations = if live then abbreviationsFor latest s.Module else []
                    let path, shadowModule = writeShadow s abbreviations

                    if live then
                        latest[s.Module] <- shadowModule

                    yield s, path, shadowModule
            ]

        match fsi.Value.LoadAll [ for (_, path, _) in written -> path ] with
        | Ok e ->
            // A component's key starts with the name of its file's module; the longest such name owns it.
            let ownerOf (key: string) =
                shadows
                |> List.filter (fun s -> key.StartsWith (s.Module + "."))
                |> List.sortByDescending _.Module.Length
                |> List.tryHead
                |> Option.map _.File

            let share = e.EvalMs / float written.Length

            Ok
                [
                    for (s, _, shadowModule) in written do
                        let components =
                            e.Components
                            |> List.filter (fun (k, _) -> ownerOf k = Some s.File)

                        if live then
                            recordShadow s shadowModule components

                        yield
                            s,
                            { e with
                                Components = components
                                Previews = []
                                EvalMs = share
                            }
                ]
        | Error errors -> Error errors

    /// The module that last evaluated a top-level value or nested module of a file.
    let liveModule (f: string) (moduleName: string) (name: string) =
        match definedIn.TryGetValue (struct (f, name)) with
        | true, m -> m
        | _ -> moduleName

    /// The live module of a public, immutable module-level value, which then keeps the object it holds (a store, a
    /// cache) across a reload. None for any other let, and for a value among `touched`: the declarations that
    /// changed or that use a change, by full name.
    let aliasOf (f: string) (moduleName: string) (touched: HashSet<string>) (d: Delivery.Declaration) =
        if
            d.IsValue
            && d.IsPublic
            && not d.IsMutable
            && not (isNull d.Name)
            && not (componentKeys.Contains (moduleName + "." + d.Name))
            && not (touched.Contains (moduleName + "." + d.Name))
        then
            Some (liveModule f moduleName d.Name)
        else
            None

    /// A nested module of lets is evaluated again when a declaration inside it is among `touched`, and when it is
    /// private: the shadow module cannot reach the existing one. Any other public module is abbreviated.
    let nestedOf (f: string) (moduleName: string) (touched: HashSet<string>) (d: Delivery.Declaration) =
        let prefix = $"{moduleName}.{d.Name}."

        if
            Delivery.isLetsOnly d
            && (not d.IsPublic
                || touched
                   |> Seq.exists (fun name -> name.StartsWith prefix))
        then
            Delivery.Reevaluate
        elif d.IsPublic then
            Delivery.Abbreviate (liveModule f moduleName d.Name)
        else
            Delivery.Omit

    let untouched = HashSet<string>()

    /// Window thread, waited for: registers the components of a baseline and takes their cells' fingerprints.
    let rebaseline (components: (string * TemplateComponent) list) =
        use done' = new ManualResetEventSlim false

        ui.Enqueue (fun () ->
            try
                for (k, d) in components do
                    registry.Alias (k, d)

                graph.Run (fun () ->
                    for (k, d) in components do
                        engine.Rebaseline (k, d) |> ignore)
            finally
                done'.Set ())

        done'.Wait ()

    /// The FSI baselines of the files a save touches for the first time, with the text each had before it, up to
    /// `maxBatch` in one FSI evaluation; returns the milliseconds FSI took. A baseline holds fingerprints of a file's
    /// mounted code as FSI compiles it, so its first edit compares FSI output with FSI output (reloaded code always
    /// sits in another assembly than the types it uses, so its IL never matches the app's own compile). It aliases as
    /// a reload with no changed value does, or its closures' IL differs from the first edit's (an alias getter in place
    /// of a static field). The baseline of a file that fails to evaluate is skipped; when a shared evaluation fails, each
    /// of its files is evaluated alone, and the milliseconds include the failed evaluation.
    let baselineAll (files: (string * string) list) : float =
        let shadows =
            [
                for (f, text) in files do
                    if baselined.Add f then
                        match Delivery.declarations f text with
                        | Some (moduleName, decls) ->
                            yield
                                {
                                    File = f
                                    Module = moduleName
                                    Decls = decls
                                    AliasOf = aliasOf f moduleName untouched
                                    NestedOf = nestedOf f moduleName untouched
                                }
                        | None -> ()
            ]

        let one (s: Shadow) =
            match shadowLoad s.File s.Module s.Decls s.AliasOf s.NestedOf [] false with
            | Ok e ->
                rebaseline e.Components
                e.EvalMs
            | Error _ -> 0.0

        shadows
        |> List.chunkBySize maxBatch
        |> List.sumBy (fun shadows ->
            match shadows with
            | _ :: _ :: _ when batching ->
                let sw = Stopwatch.StartNew ()

                match shadowLoadAll shadows false with
                | Ok evaluated ->
                    rebaseline (
                        evaluated
                        |> List.collect (fun (_, e) -> e.Components)
                    )

                    evaluated |> List.sumBy (fun (_, e) -> e.EvalMs)
                | Error _ ->
                    let failedMs = sw.Elapsed.TotalMilliseconds
                    failedMs + (shadows |> List.sumBy one)
            | _ -> shadows |> List.sumBy one)

    /// ` (kept <names>)` for the public values a shadow module binds to their live module, or "".
    let keptNote (decls: Delivery.Declaration list) (alias: Delivery.Declaration -> string option) =
        let kept =
            decls
            |> List.filter (fun d -> d.Kind = "let" && (alias d).IsSome)
            |> List.map _.Name

        if kept.IsEmpty then
            ""
        else
            $" (kept {String.Join (',', kept)})"

    /// Evaluates one file: its lets and nested modules of lets in a shadow module, or the whole file when `whole`.
    /// `touched` holds the full names of the file's declarations that changed or that use a change.
    let evaluate (f: string) (text: string) (touched: HashSet<string>) (whole: bool) =
        match (if whole then None else Delivery.declarations f text) with
        | Some (moduleName, decls) ->
            let alias = aliasOf f moduleName touched
            let nested = nestedOf f moduleName touched

            // A name from an earlier file means that file's latest generation, in an edited file as in a dependent.
            let abbreviations = abbreviationsFor latestModule moduleName
            let note = keptNote decls alias

            match shadowLoad f moduleName decls alias nested abbreviations true with
            | Error _ when not abbreviations.IsEmpty ->
                // A shadow module holds lets only, so a name qualified with a reloaded module (one of its types, say)
                // is missing from it.
                let unabbreviated = shadowLoad f moduleName decls alias nested [] true

                unabbreviated,
                "lets-only eval"
                + note
                + " (names qualified with a reloaded module bind to the build)"
            | result -> result, "lets-only eval" + note
        | _ ->
            wholeEvals <- wholeEvals + 1
            let result = fsi.Value.Load f

            match result, Delivery.declarations f text with
            | Ok e, Some (moduleName, decls) ->
                for (k, _) in e.Components do
                    componentKeys.Add k |> ignore

                for d in decls do
                    if
                        (d.Kind = "let" && d.IsValue && not (isNull d.Name))
                        || d.Kind = "module"
                    then
                        definedIn[struct (f, d.Name)] <- moduleName

                latestModule[moduleName] <- moduleName
            | _ -> ()

            result, "whole-file eval (types changed)"

    // -----------------------------------------------------------------------------------------------------------
    // Props files and the open component (preview mode, worker thread)

    let isPropsFile (path: string) =
        match mode with
        | DevMode.Preview args -> PreviewMode.isPropsFile args.Props path
        | DevMode.App _ -> false

    /// Returns the preview the props file `file` defines, whose text is `text`. The file is evaluated in FSI, after the
    /// project's files, unless it defined a preview at its last evaluation, with this text, and no source was evaluated
    /// whole since: its names then bind as they did, and that preview stands.
    let loadProps (file: string) (text: string) : Result<Preview, string list> =
        match propsLoaded.TryGetValue file with
        | true, (struct (seen, evals, preview)) when seen = text && evals = wholeEvals -> Ok preview
        | _ ->
            let loaded =
                match fsi.Value.Load file with
                | Ok e -> PreviewMode.previewOf file e
                | Error errors -> Error errors

            match loaded with
            | Ok preview -> propsLoaded[file] <- struct (text, wholeEvals, preview)
            | Error _ -> propsLoaded.Remove file |> ignore

            loaded

    /// The props file that defines the preview of `key`: the file it last loaded from, or else `<key>.fs`.
    let propsFileFor (key: string) : string option =
        match propsFileOf.TryGetValue key, mode with
        | (true, f), _ when File.Exists f -> Some f
        | _, DevMode.Preview args when key <> "" ->
            // The file that defined the preview is gone: deleted, or renamed away.
            propsFileOf.Remove key |> ignore
            let f = Path.Combine (args.Props, key + ".fs")
            if File.Exists f then Some f else None
        | _ -> None

    /// The errors of an evaluation, without the line FSI adds after them.
    let specific (errors: string list) : string list =
        match
            errors
            |> List.filter (fun m ->
                m
                <> "Operation could not be completed due to earlier error")
        with
        | [] -> errors
        | specific -> specific

    /// Forgets a props file that is no longer on disk.
    let forgetProps (file: string) =
        lastText.Remove file |> ignore
        waitingProps.Remove file |> ignore
        propsState.Remove file |> ignore
        propsLoaded.Remove file |> ignore
        unevaluatedProps.Remove file |> ignore

        for key in
            propsFileOf
            |> Seq.filter (fun pair -> pair.Value = file)
            |> Seq.map _.Key
            |> List.ofSeq do
            propsFileOf.Remove key |> ignore

    /// Whether a saved edit of the project or of a props file is unapplied: queued, or saved after the text last
    /// applied.
    let pendingEdit () =
        not pending.IsEmpty
        || work.ToArray ()
           |> Array.exists (function
               | Batch _ -> true
               | Open _
               | ProjectSaved -> false)
        || (try
                project.Sources
                |> List.exists (fun f ->
                    f <> project.Entry
                    && fileTexts.Text f <> applied[f])
                || (match mode with
                    | DevMode.Preview args ->
                        PreviewMode.propsFiles args.Props
                        |> List.exists (fun f ->
                            match lastText.TryGetValue f with
                            | true, text -> fileTexts.Text f <> text
                            | _ -> true)
                    | DevMode.App _ -> false)
            with :? IOException ->
                // A file that went away, or that an editor is saving: an edit is on its way.
                true)

    /// Worker thread: records the failure of the props file `f` with the status `status`. A file that waits is evaluated
    /// again after the next applied reload.
    let recordFailure (f: string) (status: PreviewMode.PropsStatus) =
        propsState[f] <- status

        match status with
        | PreviewMode.Failed _ -> waitingProps.Remove f |> ignore
        | PreviewMode.Waiting _ -> waitingProps.Add f |> ignore
        | PreviewMode.Loaded -> ()

    /// Worker thread: evaluates the props file `f` and records the result: its text, and the key it defines or its
    /// failure, which is logged and takes the status `statusOf` gives its errors. A file that is gone is forgotten.
    /// With `repoint` false, a key that already has a props file keeps it, and the preview this file defines for it is
    /// left out. Returns the preview to store, or the file's errors; None for a file that is gone or left out.
    let evaluateOne (repoint: bool) (statusOf: string list -> PreviewMode.PropsStatus) (f: string) : Result<Preview, string list> option =
        match
            (try
                Some (fileTexts.Read f)
             with
             | :? FileNotFoundException
             | :? DirectoryNotFoundException -> None)
        with
        | None ->
            forgetProps f
            None
        | Some text ->
            lastText[f] <- text
            unevaluatedProps.Remove f |> ignore

            match loadProps f text with
            | Ok p ->
                waitingProps.Remove f |> ignore
                propsState.Remove f |> ignore

                match propsFileOf.TryGetValue p.Key with
                | true, other when not repoint && other <> f -> None
                | _ ->
                    propsFileOf[p.Key] <- f
                    Some (Ok p)
            | Error errors ->
                log $"props file {Path.GetFileName f} failed: {String.Join (' ', errors |> List.truncate 3)}"
                let errors = specific errors
                recordFailure f (statusOf errors)
                Some (Error errors)

    /// Worker thread: the key whose props file stands for the open one in the reports of a batch begun while `openKey` was
    /// open: that key, or else the key an open asked for while no component was open.
    let statusKey (openKey: string) : string =
        if openKey <> "" then
            openKey
        else
            Option.defaultValue "" asked

    /// Evaluates props files. A file that fails waits for the next applied reload, and its failure stands only after an
    /// applied reload while the project has no pending edit. The outcome's status is that of the props file of
    /// `openKey`, or of the key an open asked for while none is open; the failures of the others are logged.
    let evaluateProps (openKey: string) (files: string list) (afterReload: bool) : PreviewMode.PropsOutcome =
        let sw = Stopwatch.StartNew ()
        let opened = propsFileFor (statusKey openKey)
        let loaded = ResizeArray<Preview>()
        let failures = ResizeArray<string * string list>()

        for f in List.distinct files do
            match evaluateOne true PreviewMode.Waiting f with
            | Some (Ok p) -> loaded.Add p
            | Some (Error errors) -> failures.Add ((f, errors))
            | None -> ()

        // Whether a failure stands is settled once every file of the call has its text recorded: a file still to be
        // read counts as a pending edit.
        for (f, errors) in failures do
            recordFailure f (PreviewMode.propsStatus [ errors ] afterReload pendingEdit)

        // The open props file keeps the status of its last evaluation, whether or not this one held it: a save
        // that evaluates other files does not turn its failure into a success.
        let status =
            match opened with
            | Some f ->
                match propsState.TryGetValue f with
                | true, status -> status
                | _ -> PreviewMode.Loaded
            | None -> PreviewMode.Loaded

        {
            Previews = List.ofSeq loaded
            OpenFailed = status <> PreviewMode.Loaded
            OpenErrors =
                match status with
                | PreviewMode.Failed errors
                | PreviewMode.Waiting errors -> errors
                | PreviewMode.Loaded -> []
            Status = status
            EvalMs = sw.Elapsed.TotalMilliseconds
        }

    /// The props files to evaluate after an applied reload: the open preview's (or the asked-for key's while none is
    /// open), the waiting ones, and the batch's.
    let reloadProps (openKey: string) (batchProps: string list) : string list =
        Option.toList (propsFileFor (statusKey openKey))
        @ List.ofSeq waitingProps
        @ batchProps
        |> List.distinct
        |> List.filter File.Exists

    /// Window thread: mounts the component that an open asked for while its props file failed and no component was
    /// open, when that file, `file`, is among the props files `loaded` now. Returns the path and the detail of the
    /// report; a preview that fails to build adds a diagnostic of its props file to the report.
    let mountWanted (loaded: Preview list) (file: string option) : (string * string) option =
        match wanted with
        | Some key when
            rootKey = ""
            && loaded |> List.exists (fun p -> p.Key = key)
            ->
            match openPreview key file with
            | Ok detail -> Some ("open", detail)
            | Error (reason, diagnostics) ->
                applyDiagnostics <- applyDiagnostics @ diagnostics
                Some ("error", reason)
        | _ -> None

    /// Window thread: runs the open preview again and mounts it in place of the mounted tree, keeping its state. A build
    /// that throws leaves the tree as it is and gives an `error` with a diagnostic of the props file `file`.
    let remountBuilt (file: string option) : string * string =
        match
            (try
                Ok (rootView ())
             with e ->
                 Error e)
        with
        | Ok (root, rootProps) ->
            if brokenBuild = rootKey then
                brokenBuild <- ""

            let _, state = remountWith root rootProps
            "remount", state
        | Error e ->
            faulted e
            log $"the preview of {rootKey} failed to build: {e}"
            brokenBuild <- rootKey

            applyDiagnostics <-
                applyDiagnostics
                @ (file
                   |> Option.map (fun f -> PreviewMode.buildDiagnostic f e)
                   |> Option.toList)

            "error", $"the preview of {rootKey} failed to build: {PreviewMode.messageOf e}"

    /// Worker thread: whether the last build of `key` for a reload, a props file or an open threw, as it stands once the
    /// window thread has applied the reports posted before now.
    let buildBroken (key: string) : bool =
        let broken =
            if Volatile.Read &postsPending > 0 then
                onUi (fun () -> brokenBuild)
            else
                brokenBuild

        key <> "" && broken = key

    /// Evaluates the props files of a batch without a reload that evaluated a source: after a reload that applied when
    /// `afterReload`, and for an open when `opening`, whose own report says how its props file fared. The open preview
    /// mounts again when its file loads, and so it does while its build throws, whose failure the report then repeats.
    /// `report.Detail` holds the batch's notes, if any. Returns the props files' outcome.
    let deliverProps (openKey: string) (report: Report) (files: string list) (afterReload: bool) (opening: bool) =
        let openFile = propsFileFor (statusKey openKey)

        let files =
            match openFile with
            | Some f when
                not opening
                && not (List.contains f files)
                && buildBroken (statusKey openKey)
                ->
                files @ [ f ]
            | _ -> files

        let outcome = evaluateProps openKey files afterReload
        let told = outcome.Status = PreviewMode.Loaded || opening

        let detail =
            if told then
                (if report.Detail = "" then "" else report.Detail + " ")
                + $"eval {outcome.Previews.Length} props files;"
            else
                if report.Detail <> "" then
                    log $"#{report.Seq} {report.Detail}"

                ""

        post
            { report with
                DeliverMs = outcome.EvalMs
                Detail = detail
                Diagnostics = if opening then [] else PreviewMode.failures outcome.Status
            }
            (fun () ->
                for p in outcome.Previews do
                    previews[p.Key] <- p

                let path, state =
                    if
                        rootKey <> ""
                        && not opening
                        && outcome.Previews
                           |> List.exists (fun p -> p.Key = rootKey)
                    then
                        remountBuilt openFile
                    else
                        mountWanted outcome.Previews openFile
                        |> Option.defaultValue ("unchanged", "")

                if told then
                    path, state
                else
                    PreviewMode.verdict outcome.Status
                    |> Option.defaultValue (path, state))

        outcome

    /// Reports a batch that applied with no source to evaluate, with the notes `notes`: a comment, a file left stale,
    /// the entry file. The open props file (or the asked-for key's while none is open) that failed its last evaluation
    /// or build is evaluated again, as after any reload that applied, so its failure stands with its errors; the props
    /// files `batchProps`, and those that a refused batch left waiting unevaluated, are evaluated with it. Returns the
    /// props files' outcome, or None when no props file was evaluated and the report is `unchanged`.
    let deliverUnevaluated (openKey: string) (report: Report) (notes: string) (batchProps: string list) (opening: bool) =
        let key = statusKey openKey

        let openFails =
            isPreview
            && not opening
            && (match propsFileFor key with
                | Some f -> propsState.ContainsKey f || buildBroken key
                | None -> false)

        let deferred =
            waitingProps
            |> Seq.filter (fun f -> not (propsState.ContainsKey f) && File.Exists f)
            |> List.ofSeq

        let propsFiles =
            if openFails then
                reloadProps openKey batchProps
            else
                batchProps @ deferred |> List.distinct

        if isPreview && not propsFiles.IsEmpty then
            Some (deliverProps openKey { report with Detail = notes + ";" } propsFiles openFails opening)
        else
            post { report with Detail = notes } (fun () -> "unchanged", "")
            None

    /// The full names of the modules and types a source declares, read and parsed again when the file's write time or
    /// length changes.
    let namesOf (f: string) : string list =
        let info = FileInfo f
        let written = struct (info.LastWriteTimeUtc, info.Length)

        match declared.TryGetValue f with
        | true, (seen, names) when seen = written -> names
        | _ ->
            let names = Delivery.declaredNames f (readText f)
            declared[f] <- (written, names)
            names

    /// Where the project declares the component of `key`.
    let declaredAt (key: string) : PreviewMode.Declared option =
        if key = "" then
            None
        else
            PreviewMode.declaredAt
                namesOf
                (project.Sources
                 |> List.filter ((<>) project.Entry))
                key

    /// Preview mode, worker thread: the files that declare the stylesheets the props file of `key` registers.
    let sheetFilesOf (key: string) : string list =
        match propsFileFor key with
        | Some f when File.Exists f ->
            PreviewMode.stylesheetNames (readText f)
            |> List.choose declaredAt
            |> List.map _.File
            |> List.distinct
        | _ -> []

    /// Preview mode, worker thread: the files reached through the stylesheet files `sheets`: those files and the files
    /// they use, by the checker's uses, with every file before one whose uses the checker does not give.
    let sheetsReach (sheets: string list) : string list =
        if sheets.IsEmpty then
            []
        else
            let usesOf (f: string) =
                if useChecker && gateReady then gate.Value.Uses f else None

            PreviewMode.through
                (project.Sources
                 |> List.filter ((<>) project.Entry))
                usesOf
                sheets

    /// Window thread: stores the previews of props files evaluated after a reload, and runs the open one again. Returns
    /// the key its root's cells take, the newest definition of that key among `evaluated` and the registry's, and the
    /// new props; None while no preview is open, while its props file fails, and when a component other than the one
    /// of `openKey`, which the reload ran for, is open.
    let rerunRoot (openKey: string) (outcome: PreviewMode.PropsOutcome) (evaluated: (string * TemplateComponent) list) =
        for p in outcome.Previews do
            previews[p.Key] <- p

        if
            rootKey = ""
            || rootKey <> openKey
            || outcome.OpenFailed
            || not (previews.ContainsKey rootKey)
        then
            None
        else
            let view = runPreview previews[rootKey]
            let key = keyRoot view.Definition

            let definition =
                match evaluated |> List.tryFind (fun (k, _) -> k = key) with
                | Some (_, d) ->
                    registry.Register (key, d)
                    d
                | None ->
                    registry.Latest key
                    |> ValueOption.defaultValue view.Definition

            props <- view.Props
            Some (key, definition, view.Props)

    /// Declaration stamps decide what changed. The checker gate runs first: its errors block the reload, and its
    /// uses decide which declarations, in any file, depend on a change and are evaluated again with it. IL
    /// fingerprints (FSI to FSI) decide which closures inside a patched component rebind. Components that neither
    /// changed nor depend on a change are not touched at all.
    /// In preview mode, the files after the open component's file stay stale, the props files of the batch, the waiting
    /// ones and the open one are evaluated after the reload, and the open root takes the new props. An evaluation that
    /// FSI fails after the check passed is a restart. `openKey` is the open component's key when the batch began, or the
    /// key an open is for, when `opening`; an open's batch leaves the open root as it is. `held` maps files to the texts
    /// the batch read, which the reload uses as their texts.
    let deliverFine
        (report: Report)
        (files: string list)
        (held: IReadOnlyDictionary<string, string>)
        (drift: bool)
        (batchProps: string list)
        (openKey: string)
        (opening: bool)
        : Delivered =
        let notes = ResizeArray<string>()
        let texts = Dictionary<string, string>(held)
        let fresh = Dictionary<string, Stamps.Stamp array>()
        let changedKeys = Dictionary<string, string list>()
        let changedSet = HashSet<struct (string * string)>()

        let textOf (f: string) =
            match texts.TryGetValue f with
            | true, text -> text
            | _ ->
                let text = fileTexts.Text f
                texts[f] <- text
                text

        for f in files do
            let stamps = Stamps.ofText stampContext.Value f (textOf f)
            let keys = Stamps.changed appliedStamps[f] stamps
            fresh[f] <- stamps
            changedKeys[f] <- keys

            if keys.IsEmpty then
                // Only text between declarations changed (comments, blank lines): nothing to evaluate.
                notes.Add $"{Path.GetFileName f}: no declaration changed (stamps)"

            for k in keys do
                changedSet.Add (struct (Path.GetFileName f, k))
                |> ignore

        let checking = useChecker && gateReady
        let check = Stopwatch.StartNew ()

        // The checker holds the text of every delivered file, a file saved back to its applied text included: the
        // errors of an edit that was undone must not outlive it.
        if checking && changedSet.Count = 0 then
            for f in files do
                gate.Value.SetText (f, textOf f)

        // Preview mode: the files left stale that the batch holds; their text is checked as an edit's is.
        let reviving =
            if isPreview then
                files |> List.filter leftStale.Contains
            else
                []

        // An edit can break a file below it, so every file from the first edited one on is read for errors.
        let errors =
            if
                checking
                && (changedSet.Count > 0 || not reviving.IsEmpty)
            then
                let first =
                    files
                    |> List.map (fun f -> List.findIndex ((=) f) project.Sources)
                    |> List.min

                [
                    for f in project.Sources |> List.skip first do
                        if List.contains f files then
                            yield! (gate.Value.Check (f, textOf f)).Errors
                        elif f <> project.Entry then
                            yield! gate.Value.Errors f
                ]
                |> List.distinct
            else
                []

        let checkMs = if checking then check.Elapsed.TotalMilliseconds else 0.0

        // The props files of a batch whose sources do not apply wait for the next applied reload.
        let deferProps () =
            for f in batchProps do
                waitingProps.Add f |> ignore

        if not errors.IsEmpty then
            deferProps ()
            fail { report with CheckMs = checkMs } errors
            Refused
        else
            let parsed = Dictionary<string, (string * Delivery.Declaration list) option>()

            let parse (f: string) =
                match parsed.TryGetValue f with
                | true, p -> p
                | _ ->
                    let p = Delivery.declarations f (textOf f)
                    parsed[f] <- p
                    p

            // Declarations a shadow module cannot evaluate again: any kind but a let or an open, and a let inside a
            // nested module that holds more than lets.
            let structural (f: string) (keys: string list) =
                match parse f with
                | None -> []
                | Some (moduleName, decls) ->
                    keys
                    |> List.filter (fun k ->
                        not (k.EndsWith ":Value" || k.EndsWith ":Open")
                        || decls
                           |> List.exists (fun d ->
                               d.Kind = "module"
                               && not (Delivery.isLetsOnly d)
                               && k.StartsWith $"{moduleName}.{d.Name}."))

            // Preview mode: the top-level names an edit adds to a file. A props file reaches them under the module's own
            // name, which a shadow module does not define, so the file is evaluated whole.
            let added (f: string) =
                if isPreview then
                    PreviewMode.addedNames (appliedStamps[f] |> Seq.map _.Key) (fresh[f] |> Seq.map _.Key)
                else
                    []

            // A file evaluated whole redefines every declaration it holds, so each of them counts as changed.
            let whole = HashSet<string>()

            for f in files do
                let adds = added f

                if not adds.IsEmpty then
                    let names =
                        adds
                        |> List.map (fun k ->
                            let name = k.Substring (0, k.LastIndexOf ':')
                            name.Substring (name.LastIndexOf '.' + 1))

                    notes.Add $"{Path.GetFileName f}: new {String.Join (',', names)}, so evaluated whole"

                if
                    not changedKeys[f].IsEmpty
                    && ((parse f).IsNone
                        || not (structural f changedKeys[f]).IsEmpty
                        || not adds.IsEmpty)
                then
                    whole.Add f |> ignore

                    for stamp in fresh[f] do
                        changedSet.Add (struct (Path.GetFileName f, stamp.Key))
                        |> ignore

            let isComponent (stampKey: string) =
                stampKey.EndsWith ":Value"
                && componentKeys.Contains (stampKey.Substring (0, stampKey.Length - 6))

            // Dependents through types and values (not through components, which are found by key).
            let unread = HashSet<string>()

            // Preview mode: the names of the files evaluated whole, whose every declaration is in the changed set. A use
            // into one of them counts even when the checker gives it no declaration key.
            let wholeNames = HashSet<string>()

            if isPreview then
                for f in whole do
                    wholeNames.Add (Path.GetFileName f) |> ignore

            // The checker's declarations are read once for the reload. The walk follows what the changed set and the
            // files evaluated whole gained since its last step.
            let index = lazy (gate.Value.Index unread)

            let walker = lazy (index.Value.Walk (changedSet, isComponent, wholeNames))

            let walk () =
                if checking && changedSet.Count > 0 then
                    walker.Value.Extend ()
                else
                    HashSet ()

            let planOf (dependents: HashSet<struct (string * string)>) =
                [
                    for f in project.Sources do
                        if f <> project.Entry then
                            let own =
                                match changedKeys.TryGetValue f with
                                | true, keys -> keys
                                | _ -> []

                            let name = Path.GetFileName f

                            let uses =
                                [
                                    for (struct (file, k)) in dependents do
                                        if file = name then
                                            yield k
                                ]

                            // A dependent evaluated whole has every declaration in the changed set, which the walk
                            // then leaves out of what it finds: those declarations are its uses.
                            let uses =
                                if own.IsEmpty && wholeNames.Contains name then
                                    [
                                        for (struct (file, k)) in changedSet do
                                            if file = name then
                                                yield k
                                    ]
                                    @ uses
                                    |> List.distinct
                                else
                                    uses

                            if not (own.IsEmpty && uses.IsEmpty) then
                                yield f, own, uses
                ]

            let mutable dependents = walk ()
            let mutable plan = planOf dependents

            // Preview mode: the open component reaches the files at or before its own, and the open props file reaches
            // the files of its stylesheets and the files they use. These alone are evaluated; the others stay stale until
            // a reload reaches them.
            let opened = if isPreview then declaredAt openKey else None
            let throughSheets = if isPreview then sheetsReach (sheetFilesOf openKey) else []

            if isPreview then
                let dropped = HashSet<string>()
                // The files whose every declaration is in the changed set.
                let expanded = HashSet<string>(whole)
                let mutable settled = false

                // A file evaluated whole redefines every declaration it holds, so the files that use any of them are
                // found again, until the files evaluated whole stop growing.
                while not settled do
                    let kept, left, revived =
                        PreviewMode.reach project.Sources (opened |> Option.map _.File) throughSheets leftStale plan

                    for f in left do
                        dropped.Add f |> ignore

                    for f in revived do
                        whole.Add f |> ignore

                    // A reached dependent that a shadow module cannot evaluate again is evaluated whole. So are the
                    // file of a function's result and the files reached through the stylesheets: the props file calls
                    // them through their modules' names, and a file evaluated whole refers to the files it uses through
                    // theirs.
                    for (f, _, uses) in kept do
                        if
                            (parse f).IsNone
                            || not (structural f uses).IsEmpty
                            || List.contains f throughSheets
                        then
                            whole.Add f |> ignore

                    match opened with
                    | Some o when
                        not o.IsType
                        && not (componentKeys.Contains openKey)
                        && kept |> List.exists (fun (f, _, _) -> f = o.File)
                        ->
                        whole.Add o.File |> ignore
                    | _ -> ()

                    plan <- kept

                    let grown =
                        whole
                        |> Seq.filter (fun f -> not (expanded.Contains f))
                        |> List.ofSeq

                    if grown.IsEmpty then
                        settled <- true
                    else
                        for f in grown do
                            expanded.Add f |> ignore
                            wholeNames.Add (Path.GetFileName f) |> ignore

                            let stamps =
                                match fresh.TryGetValue f with
                                | true, stamps -> stamps
                                | _ -> appliedStamps[f]

                            for stamp in stamps do
                                changedSet.Add (struct (Path.GetFileName f, stamp.Key))
                                |> ignore

                        dependents <- walk ()
                        plan <- planOf dependents

                for f in dropped do
                    leftStale.Add f |> ignore

                if dropped.Count > 0 then
                    let after =
                        match opened with
                        | Some o -> Path.GetFileName o.File
                        | None -> "the open component's file"

                    let names =
                        project.Sources
                        |> List.filter dropped.Contains
                        |> List.map Path.GetFileName

                    notes.Add $"{String.Join (',', names)}: after {after}, so left stale"

            // A file the checker cannot split is noted in the first report that meets it, and in the log from then on.
            for f in unread do
                if f <> project.Entry then
                    let note =
                        $"{Path.GetFileName f}: not checked by declaration, so what it uses of this edit is unknown and it was not evaluated again"

                    if unreadNoted.Add f then
                        notes.Add note
                    else
                        log $"#{report.Seq} {note}"

            // A dependent in a file with several modules is evaluated with its whole file.
            for (f, _, _) in plan do
                if (parse f).IsNone then
                    whole.Add f |> ignore

            let shortKey (k: string) =
                k.Substring (k.LastIndexOf '.' + 1)

            let stale =
                [
                    for (f, _, uses) in plan do
                        if not (whole.Contains f) then
                            match structural f uses with
                            | [] -> ()
                            | keys -> yield $"{Path.GetFileName f}: {String.Join (',', keys |> List.map shortKey)}"
                ]

            if not stale.IsEmpty then
                let edited =
                    files
                    |> List.filter (fun f -> not changedKeys[f].IsEmpty)
                    |> List.map Path.GetFileName

                let users = String.Join ("; ", stale)
                let sources = String.Join (',', edited)

                restart
                    { report with CheckMs = checkMs }
                    ($"restart needed: {users} cannot be evaluated again in place, "
                     + $"and the edit to {sources} redefines what they use; the edit was not applied")

                Restarting
            else
                let loads = ResizeArray<string * Result<Delivery.Evaluated, string list> * bool>()
                let mutable failure: string list = []

                let baselineMs =
                    if lazyBaseline && not drift then
                        baselineAll [ for (f, _, _) in plan -> f, applied[f] ]
                    else
                        0.0

                let touchedOf (own: string list) (uses: string list) =
                    HashSet<string>(
                        own @ uses
                        |> List.map (fun k -> k.Substring (0, k.LastIndexOf ':'))
                    )

                let record (f: string, own: string list, uses: string list) (load: Result<Delivery.Evaluated, string list>) (how: string) =
                    let names (keys: string list) =
                        String.Join (',', keys |> List.map shortKey |> List.truncate 4)

                    let what =
                        match own, uses with
                        | [], [] -> "left stale by an earlier reload"
                        | [], _ -> $"dependent {names uses}"
                        | _, [] -> $"changed {names own}"
                        | _ -> $"changed {names own}, dependent {names uses}"

                    notes.Add $"{Path.GetFileName f}: {what}; {how}"
                    loads.Add ((f, load, whole.Contains f))

                    match load with
                    | Error messages ->
                        let specific =
                            messages
                            |> List.filter (fun m ->
                                m
                                <> "Operation could not be completed due to earlier error")

                        failure <-
                            $"{Path.GetFileName f} passed the check and FSI did not evaluate it ({how})"
                            :: (if specific.IsEmpty then messages else specific)
                    | Ok _ -> ()

                let evaluateAlone (f: string, own: string list, uses: string list) =
                    if failure.IsEmpty then
                        let load, how = evaluate f (textOf f) (touchedOf own uses) (whole.Contains f)
                        record (f, own, uses) load how

                // Consecutive files that reload as shadow modules share one FSI evaluation. When it fails, each file
                // is evaluated alone, as without batching, so a failure names its file.
                let runs =
                    plan
                    |> List.fold
                        (fun runs ((f, _, _) as entry) ->
                            let shadow =
                                batching
                                && not (whole.Contains f)
                                && (parse f).IsSome

                            match runs with
                            | (true, run) :: rest when shadow && List.length run < maxBatch -> (true, entry :: run) :: rest
                            | _ -> (shadow, [ entry ]) :: runs)
                        []
                    |> List.rev
                    |> List.map (fun (shadow, run) -> shadow, List.rev run)

                let mutable batchedFiles = 0
                let mutable batches = 0

                for (shadow, run) in runs do
                    match run with
                    | _ :: _ :: _ when shadow && failure.IsEmpty ->
                        let shadows =
                            [
                                for (f, own, uses) in run do
                                    let moduleName, decls = (parse f).Value
                                    let touched = touchedOf own uses

                                    yield
                                        {
                                            File = f
                                            Module = moduleName
                                            Decls = decls
                                            AliasOf = aliasOf f moduleName touched
                                            NestedOf = nestedOf f moduleName touched
                                        }
                            ]

                        let sw = Stopwatch.StartNew ()

                        match shadowLoadAll shadows true with
                        | Ok evaluated ->
                            for (entry, (s, e)) in List.zip run evaluated do
                                record entry (Ok e) ("lets-only eval" + keptNote s.Decls s.AliasOf)

                            batchedFiles <- batchedFiles + run.Length
                            batches <- batches + 1
                        | Error _ ->
                            // Logged on its own line: the report of a save that then fails carries only its errors.
                            log
                                $"#{report.Seq} {run.Length} files failed as one FSI evaluation after {sw.Elapsed.TotalMilliseconds:F0} ms, so each is evaluated alone"

                            for entry in run do
                                evaluateAlone entry
                    | _ ->
                        for entry in run do
                            evaluateAlone entry

                if batches = 1 then
                    notes.Add $"{batchedFiles} files in one FSI evaluation"
                elif batches > 1 then
                    notes.Add $"{batchedFiles} files in {batches} FSI evaluations"

                if not failure.IsEmpty then
                    // Every file of this batch stays unapplied, so the next save delivers them again.
                    deferProps ()

                    if isPreview && checking then
                        restart { report with CheckMs = checkMs } (PreviewMode.restartReason failure)
                        Restarting
                    else
                        fail { report with CheckMs = checkMs } failure
                        Refused
                else
                    for f in files do
                        applied[f] <- textOf f
                        appliedStamps[f] <- fresh[f]

                    for (f, _, _) in plan do
                        leftStale.Remove f |> ignore

                    if loads.Count = 0 then
                        Applied (deliverUnevaluated openKey { report with CheckMs = checkMs } (String.Join ("; ", notes)) batchProps opening)
                    else
                        let shouldPatch (file: string) (componentKey: string) =
                            not checking
                            || (let key = struct (Path.GetFileName file, componentKey + ":Value")
                                changedSet.Contains key || dependents.Contains key)

                        // A module-level value lives in a static field, so evaluating it again leaves the IL of the
                        // closures that read it unchanged: the components that use it are rebound.
                        let forced =
                            if checking then
                                let values = HashSet<struct (string * string)>()

                                for (f, _, _) in plan do
                                    match parse f with
                                    | Some (moduleName, decls) ->
                                        for name in Delivery.valueNames moduleName decls do
                                            let key = struct (Path.GetFileName f, name + ":Value")

                                            if
                                                (changedSet.Contains key || dependents.Contains key)
                                                && not (componentKeys.Contains name)
                                            then
                                                values.Add key |> ignore
                                    | None -> ()

                                if values.Count = 0 then
                                    HashSet ()
                                else
                                    index.Value.Walk(values, (fun _ -> false), HashSet ()).Extend()
                            else
                                HashSet ()

                        let all =
                            loads
                            |> Seq.collect (fun (f, l, whole) ->
                                match l with
                                | Ok e ->
                                    e.Components
                                    |> List.map (fun (k, d) -> f, k, d, whole)
                                | _ -> [])
                            |> Seq.toList

                        let patchable =
                            all
                            |> List.filter (fun (f, k, _, _) -> shouldPatch f k)

                        let skipped = all.Length - patchable.Length

                        let deliverMs =
                            loads
                            |> Seq.sumBy (fun (_, l, _) ->
                                match l with
                                | Ok e -> e.EvalMs
                                | _ -> 0.0)

                        let baselineNote =
                            if baselineMs > 0.0 then
                                $" first-touch baseline {baselineMs:F0} ms;"
                            else
                                ""

                        // Preview mode: the props files evaluated after this reload, and why the open root, once
                        // reloaded, mounts again with its state reset.
                        let propsOutcome =
                            if isPreview then
                                Some (evaluateProps openKey (reloadProps openKey batchProps) true)
                            else
                                None

                        let openFile = if isPreview then propsFileFor (statusKey openKey) else None

                        let reset =
                            match opened with
                            | Some o when loads |> Seq.exists (fun (f, _, _) -> f = o.File) ->
                                if (parse o.File).IsNone then
                                    Some $"state reset: {Path.GetFileName o.File} starts with a namespace"
                                elif
                                    not o.IsType
                                    && not (componentKeys.Contains openKey)
                                then
                                    Some PreviewMode.FunctionReset
                                else
                                    None
                            | _ -> None

                        // A type redefined in this batch can reach the open root through its new props.
                        let anyWhole = loads |> Seq.exists (fun (_, _, whole) -> whole)
                        let notesText = String.Join ("; ", notes) + ";" + baselineNote

                        // An open reports how its props file fared itself, so its batch reports the reload alone.
                        let detail =
                            match propsOutcome with
                            | Some outcome when
                                outcome.Status <> PreviewMode.Loaded
                                && not opening
                                ->
                                log $"#{report.Seq} {notesText}"
                                ""
                            | _ -> notesText

                        let propsMs =
                            propsOutcome
                            |> Option.map _.EvalMs
                            |> Option.defaultValue 0.0

                        post
                            { report with
                                CheckMs = checkMs
                                DeliverMs = deliverMs + baselineMs + propsMs
                                Detail = detail
                                Diagnostics =
                                    if opening then
                                        []
                                    else
                                        propsOutcome
                                        |> Option.map (fun outcome -> PreviewMode.failures outcome.Status)
                                        |> Option.defaultValue []
                            }
                            (fun () ->
                                // Every new definition's key is known (child lookups); only patched ones become the latest.
                                for (_, k, d, _) in all do
                                    registry.Alias (k, d)

                                for (_, k, d, _) in patchable do
                                    registry.Register (k, d)
                                    engine.MarkReloaded k

                                let rebind (f: string) (k: string) =
                                    forced.Contains (struct (Path.GetFileName f, k + ":Value"))

                                // An open's batch evaluates files after the open component's file alone, which its
                                // root cannot use, so the root stays as it is.
                                let rootOpen = isPreview && rootKey <> "" && not opening

                                // The root stays behind until it takes this reload: a props build, patch or mount that
                                // throws, or a props file that fails, leaves it so, and the next reload rebinds all of it.
                                let behind = rootBehind
                                let pending = remountPending
                                let held = pending || resetOwed.IsSome

                                if rootOpen then
                                    rootBehind <- true

                                    // A root with no props to mount with keeps its state for now: its next mount resets it.
                                    if reset.IsSome then
                                        resetOwed <- reset

                                // Preview mode: the open root is patched apart from the others, with its new props.
                                // While its props file fails, the root keeps its last render. So it does when the
                                // preview's build throws: the root stays behind, the batch's other components are
                                // patched, and the report is the build's failure.
                                let buildFailure: exn option ref = ref None

                                let root =
                                    propsOutcome
                                    |> Option.bind (fun outcome ->
                                        try
                                            let root = rerunRoot openKey outcome [ for (_, k, d, _) in all -> k, d ]

                                            if root.IsSome && brokenBuild = openKey then
                                                brokenBuild <- ""

                                            root
                                        with e ->
                                            faulted e
                                            log $"#{report.Seq} the preview of {openKey} failed to build: {e}"
                                            buildFailure.Value <- Some e
                                            brokenBuild <- openKey

                                            applyDiagnostics <-
                                                applyDiagnostics
                                                @ (openFile
                                                   |> Option.map (fun f -> PreviewMode.buildDiagnostic f e)
                                                   |> Option.toList)

                                            None)

                                // The props file can render another component than the one mounted: that one mounts
                                // in its place, where a patch would find no instance.
                                let replaced =
                                    match root with
                                    | Some (key, _, _) -> key <> mountedCells
                                    | None -> false

                                let rootKeyOfCells =
                                    match root with
                                    | Some (key, _, _) -> key
                                    | None -> rootCells

                                let isRoot (k: string) =
                                    rootOpen && k = rootKeyOfCells

                                let results =
                                    graph.Run (fun () ->
                                        [
                                            for (f, k, d, whole) in patchable do
                                                if not (isRoot k) then
                                                    yield k, engine.Patch (k, d, whole || rebind f k)

                                            match root with
                                            | Some (key, definition, rootProps) when reset.IsNone && not held && not replaced ->
                                                let types =
                                                    anyWhole
                                                    || behind
                                                    || patchable
                                                       |> List.exists (fun (f, k, _, _) -> k = key && rebind f k)

                                                yield key, engine.Patch (key, definition, types, ValueSome rootProps)
                                            | _ -> ()
                                        ])

                                let untouched =
                                    if skipped > 0 then
                                        $"; {skipped} unchanged components not touched"
                                    else
                                        ""

                                let structural =
                                    results
                                    |> List.tryPick (fun (_, r) ->
                                        match r with
                                        | Fine.Structural why -> Some why
                                        | _ -> None)

                                let summary () =
                                    let patched =
                                        results
                                        |> List.choose (fun (k, r) ->
                                            match r with
                                            | Fine.Patched (s, f, h, rebound, bridged) ->
                                                Some
                                                    $"{k.Substring (k.LastIndexOf '.' + 1)}: {s} static, {f} reader, {h} handler changed; {rebound} rebound, {bridged} bridged"
                                            | _ -> None)

                                    if patched.IsEmpty then
                                        "unchanged", untouched.TrimStart (';', ' ')
                                    else
                                        "patch", String.Join ("; ", patched) + untouched

                                let path, detail =
                                    match root, reset, structural with
                                    | Some (key, definition, rootProps), _, _ when replaced ->
                                        let _, state = remountAs true definition rootProps
                                        "remount", $"the props file renders {key} now; {state}"
                                    | Some (_, definition, rootProps), Some why, _ ->
                                        let _, state = remountAs true definition rootProps
                                        "remount", $"{why}; {state}"
                                    | Some (_, definition, rootProps), None, why when held || why.IsSome ->
                                        let reasons =
                                            [
                                                if pending then
                                                    yield "a structural change held while the props file failed"
                                                yield! Option.toList why
                                            ]

                                        let _, state = remountWith definition rootProps

                                        (if pending || why.IsSome then
                                             "fallback-remount"
                                         else
                                             "remount"),
                                        String.Join ("; ", reasons @ [ state ])
                                    | None, _, Some why when rootOpen || opening ->
                                        // A remount would run the root on the props of its last good render, which the
                                        // reload's types can refuse: the root keeps that render, behind, and remounts
                                        // once it gets props.
                                        if rootOpen then
                                            remountPending <- true

                                        let path, detail = summary ()
                                        let held = $"{why}; the root keeps its last render until its props file loads"
                                        path, (if detail = "" then held else $"{detail}; {held}")
                                    | None, _, Some why ->
                                        let _, state = remount ()
                                        "fallback-remount", $"{why}; {state}"
                                    | _ ->
                                        if root.IsSome then
                                            rootBehind <- false

                                        summary ()

                                // The root's instances run on the props of this run now.
                                if isPreview && root.IsSome then
                                    commitRun ()

                                // No component is open, and the props file an open waited for loaded with this reload.
                                let path, detail =
                                    match
                                        (if isPreview && rootKey = "" && not opening then
                                             propsOutcome
                                             |> Option.bind (fun outcome -> mountWanted outcome.Previews openFile)
                                         else
                                             None)
                                    with
                                    | Some (openPath, opened) -> openPath, (if detail = "" then opened else $"{opened}; {detail}")
                                    | None -> path, detail

                                match buildFailure.Value with
                                | Some e -> "error", $"the preview of {openKey} failed to build: {PreviewMode.messageOf e}"
                                | None when opening -> path, detail
                                | None ->
                                    propsOutcome
                                    |> Option.bind (fun outcome -> PreviewMode.verdict outcome.Status)
                                    |> Option.defaultValue (path, detail))

                        Applied propsOutcome

    /// Worker thread: evaluates props files for the first time, and stores the previews they define. A file that fails
    /// waits for the next applied reload, as one that fails on its own change does. With `repoint` false, a key that
    /// already has a props file keeps it and its preview. Returns the number of previews stored.
    let firstEvaluation (repoint: bool) (files: string list) : int =
        let loaded =
            files
            |> List.choose (fun f ->
                match evaluateOne repoint PreviewMode.Waiting f with
                | Some (Ok p) -> Some p
                | _ -> None)

        onUi (fun () ->
            for p in loaded do
                previews[p.Key] <- p)

        loaded.Length

    /// Worker thread: evaluates the props files the warm-up left, in name order. A key that has a props file keeps it.
    let evaluateRest () =
        if unevaluatedProps.Count > 0 then
            firstEvaluation false (List.sort (List.ofSeq unevaluatedProps))
            |> ignore

    /// Worker thread: the props file that defines the preview of `key`, as `propsFileFor` gives it. When no file is known
    /// to define it, the props files the warm-up left are evaluated first.
    let propsFileToOpen (key: string) : string option =
        match propsFileFor key with
        | Some f -> Some f
        | None when unevaluatedProps.Count > 0 ->
            evaluateRest ()
            propsFileFor key
        | None -> None

    /// The warm-up's props files, after the project's baseline: `<key>.fs` alone for the component `-open` names, so its
    /// mount waits for one evaluation. The other files of the folder are read, and evaluated by the open that needs
    /// them. Without `-open`, none is evaluated; when the folder has no `<key>.fs`, all are, to find the file that
    /// defines the key.
    let warmPreviews (args: PreviewMode.PreviewArgs) =
        let sw = Stopwatch.StartNew ()
        let files = PreviewMode.propsFiles args.Props

        // A props file saved with the text it has now is not an edit.
        for f in files do
            try
                lastText[f] <- readText f
                unevaluatedProps.Add f |> ignore
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> ()

        let first =
            match args.Open with
            | Some key ->
                let named = Path.Combine (args.Props, key + ".fs")

                match
                    files
                    |> List.tryFind (fun f -> String.Equals (f, named, StringComparison.OrdinalIgnoreCase))
                with
                | Some f -> [ f ]
                | None -> files
            | None -> []

        let loaded = firstEvaluation true first

        $"props {loaded}/{files.Length} files {sw.Elapsed.TotalMilliseconds:F0} ms"

    /// Worker thread: the next report, for the files `named` and a change first seen at `startedAt`.
    let newReport (named: string list) (startedAt: int64) (detectMs: float) : Report =
        seq <- seq + 1

        {
            Seq = seq
            Strategy = (sprintf "%A" strategy).ToLowerInvariant()
            Files = String.Join (",", named |> List.map Path.GetFileName)
            Path = ""
            Detail = ""
            Diagnostics = []
            DetectMs = detectMs
            CheckMs = 0.0
            DeliverMs = 0.0
            ApplyMs = 0.0
            TotalMs = 0.0
            Started = startedAt
        }

    /// Worker thread: what an open that fails leaves in the window.
    let kept () =
        if rootKey = "" then
            "no component is open"
        else
            $"{rootKey} stays mounted"

    /// Worker thread: the failure of an open of `key` whose props file `file` failed with `errors`. While no component is
    /// open, the key mounts once that file loads.
    let propsFailed (key: string) (file: string) (errors: string list) : Result<string, string * string list> =
        if rootKey = "" then
            asked <- Some key

        ui.Enqueue (fun () ->
            if rootKey = "" then
                wanted <- Some key)

        let first =
            match errors with
            | error :: _ -> $": {error}"
            | [] -> ""

        Error ($"{key}: its props file {Path.GetFileName file} failed{first}; {kept ()}", errors)

    /// Worker thread: mounts the preview of `key`, which its props file `file` defined, on the window thread. A preview
    /// that fails to build while no component is open is asked for, as a props file that fails is.
    let mountOpened (key: string) (file: string option) : Result<string, string * string list> =
        let outcome, noneOpen =
            onUi (fun () ->
                let outcome = openPreview key file

                if Result.isOk outcome then
                    wanted <- None

                outcome, rootKey = "")

        match outcome with
        | Ok _ -> asked <- None
        | Error (_, diagnostics) when noneOpen && not diagnostics.IsEmpty -> asked <- Some key
        | Error _ -> ()

        outcome

    /// Worker thread: opens the preview of `key` from its props file. When earlier reloads left files stale at or before
    /// its component's file, those files go through a reload batch for `key` first: the checker on their text, the plan
    /// with the files that use their types, and the registration of what it evaluates. Its props file is then evaluated,
    /// and it mounts. A failure of either leaves the open component mounted, and comes back as the reason with the
    /// errors of the props file. A props file that defines another key is refused, and stops being the file of `key`.
    /// When the open named no file (`named` false), the props files the warm-up left are then evaluated, and the open
    /// goes on from the one that defines `key`, if any.
    let rec openFromProps (named: bool) (key: string) : Result<string, string * string list> =
        let started = Time.now ()

        match
            project.Sources
            |> List.filter (fun f -> not (File.Exists f))
        with
        | [] -> openPresent named key started
        | missing -> Error ($"{key}: {PreviewMode.missingSources project.Fsproj missing}; {kept ()}", [])

    /// Worker thread: `openFromProps` once every source of the project is on disk; `started` is when the open began.
    and openPresent (named: bool) (key: string) (started: int64) : Result<string, string * string list> =
        match propsFileToOpen key, mode with
        | None, DevMode.Preview args ->
            let expected = Path.Combine (args.Props, key + ".fs")
            Error ($"{key}: no props file defines it, and {expected} does not exist; {kept ()}", [])
        | None, DevMode.App _ -> Error ($"{key}: previews belong to Dev.Preview", [])
        | Some propsFile, _ ->
            let stale =
                let entries, _, _ =
                    PreviewMode.reach project.Sources (declaredAt key |> Option.map _.File) (sheetsReach (sheetFilesOf key)) leftStale []

                entries |> List.map (fun (f, _, _) -> f)

            let definesOther (outcome: PreviewMode.PropsOutcome) =
                not (
                    outcome.Previews
                    |> List.exists (fun p -> p.Key = key)
                )

            let refuseOther () =
                propsFileOf.Remove key |> ignore

                // A props file the warm-up left can be the one that defines the key. A file the open named is the
                // only one it asked for.
                let elsewhere =
                    not named
                    && unevaluatedProps.Count > 0
                    && (evaluateRest ()
                        propsFileOf.ContainsKey key)

                if elsewhere then
                    openFromProps false key
                else
                    Error ($"{key}: {Path.GetFileName propsFile} defines no preview of {key}; {kept ()}", [])

            if not stale.IsEmpty then
                let report = newReport (stale @ [ propsFile ]) started 0.0

                let names = String.Join (",", stale |> List.map Path.GetFileName)

                let delivered =
                    try
                        deliverFine report stale Map.empty false [ propsFile ] key true
                    with e ->
                        crash report e
                        Refused

                match delivered with
                | Restarting ->
                    Error ($"{key}: reloading {names} needs a restart; the preview host exits with code {PreviewMode.RestartExitCode}", [])
                | Refused -> Error ($"{key}: {names} did not reload; {kept ()}", [])
                | Applied (Some outcome) when outcome.OpenFailed -> propsFailed key propsFile outcome.OpenErrors
                | Applied (Some outcome) when definesOther outcome -> refuseOther ()
                | Applied _ ->
                    // The window thread runs its queue in order, so the batch's patches come before this mount.
                    mountOpened key (Some propsFile)
                    |> Result.map (fun detail -> $"{detail}; reloaded {names} first")
            else
                let outcome = evaluateProps key [ propsFile ] false

                if outcome.OpenFailed then
                    propsFailed key propsFile outcome.OpenErrors
                elif definesOther outcome then
                    refuseOther ()
                else
                    onUi (fun () ->
                        for p in outcome.Previews do
                            previews[p.Key] <- p)

                    mountOpened key (Some propsFile)

    /// Worker thread: opens the preview of `key` from the props file `file`, as `openFromProps` does; an empty `file`
    /// stands for the file that last defined the preview of `key`, else `<key>.fs`. A `file` without a folder is a file
    /// of the props folder. A `file` outside the props folder is refused, and so is one that is not on disk.
    let openFromWorker (key: string) (file: string) : Result<string, string * string list> =
        match mode with
        | DevMode.Preview args when file <> "" ->
            match PreviewMode.resolveProps args.Props file with
            | Ok named ->
                propsFileOf[key] <- named
                openFromProps true key
            | Error why -> Error ($"{key}: {why}; {kept ()}", [])
        | _ -> openFromProps false key

    /// Worker thread: opens the component `-open` names from the props file the warm-up evaluated.
    let openWarmed (key: string) : Result<string, string * string list> =
        match propsFileToOpen key with
        | Some file ->
            match propsState.TryGetValue file with
            | true, (PreviewMode.Waiting errors | PreviewMode.Failed errors) -> propsFailed key file errors
            | _ when propsFileOf.ContainsKey key -> mountOpened key (Some file)
            | _ -> openFromProps false key
        | None -> openFromProps false key

    /// Worker thread: runs `opening`, the open of `key`. Returns its outcome without the errors of the props file, and
    /// the function that queues the outcome as a report, whose time is the open's own whenever it is queued.
    let ranOpen (key: string) (opening: unit -> Result<string, string * string list>) : Result<string, string> * (unit -> unit) =
        let sw = Stopwatch.StartNew ()

        let outcome =
            try
                opening ()
            with e ->
                log $"the open of {key} failed: {e}"
                Error ($"{key}: {PreviewMode.messageOf e}; {kept ()}", [])

        let took = sw.Elapsed
        let files = Option.toList (propsFileFor key)

        let publish () =
            let started =
                Time.now ()
                - int64 (took.TotalSeconds * float Stopwatch.Frequency)

            let report = newReport files started 0.0

            let published =
                match outcome with
                | Ok detail ->
                    { report with
                        Path = "open"
                        Detail = detail
                    }
                | Error (reason, errors) ->
                    { report with
                        Path = "error"
                        Detail = reason
                        Diagnostics = errors
                    }

            ui.Enqueue (fun () -> presenting.Add published)

        outcome |> Result.mapError fst, publish

    /// Worker thread: runs `opening`, the open of `key`, and queues its outcome as a report, so its status reaches the
    /// editor in the order of the reloads around it. Returns the outcome without the errors of the props file.
    let reportOpen (key: string) (opening: unit -> Result<string, string * string list>) : Result<string, string> =
        let outcome, publish = ranOpen key opening
        publish ()
        outcome

    let processBatch (files: string list) (startedAt: int64) =
        let detected = Time.now ()
        // The texts the batch read, which its reload uses: each file of the batch is read once, through `fileTexts`, which
        // keeps that text.
        let held = Dictionary<string, string>()

        let read (f: string) =
            match held.TryGetValue f with
            | true, text -> text
            | _ ->
                let text = fileTexts.Read f
                held[f] <- text
                text

        // The component open when the batch began; an open that lands during the batch leaves its root behind.
        let openKey = rootKey

        // The key an open asked for stands for the open one only while no component is open.
        if openKey <> "" then
            asked <- None

        let newReport (named: string list) =
            newReport named startedAt (Time.ms startedAt detected)

        // Preview mode: the props files of the batch that are gone, deleted or renamed away, are forgotten. The open
        // one's preview stays in the window.
        let openProps =
            match propsFileOf.TryGetValue openKey with
            | true, f -> Some f
            | _ -> None

        let gone, files =
            files
            |> List.partition (fun f -> isPropsFile f && not (File.Exists f))

        for f in gone do
            forgetProps f

        match openProps with
        | Some f when List.contains f gone ->
            post (newReport [ f ]) (fun () ->
                "unchanged", $"{Path.GetFileName f}, the props file of {openKey}, is gone; the window keeps its last render")
        | _ -> ()

        // A source that is listed and gone, deleted or renamed away, fails the batch that would read it: a batch with a
        // source, or with a props file whose text changed, which waits. A source's text counts as changed once it is back.
        let edited (f: string) =
            not (isPropsFile f)
            || (match lastText.TryGetValue f with
                | true, text ->
                    try
                        read f <> text
                    with :? IOException ->
                        true
                | _ -> true)

        let missing =
            if files |> List.exists edited then
                project.Sources
                |> List.filter (fun f -> not (File.Exists f))
            else
                []

        for f in missing do
            lastText.Remove f |> ignore

        if not missing.IsEmpty then
            for f in files do
                if isPropsFile f then
                    waitingProps.Add f |> ignore

            fail (newReport missing) [ PreviewMode.missingSources project.Fsproj missing ]

        let files = if missing.IsEmpty then files else []

        let changed, propsChanged =
            files
            |> List.filter (fun f ->
                match lastText.TryGetValue f with
                | true, t when t = read f -> false
                | _ -> true)
            |> List.partition (fun f -> not (isPropsFile f))

        // Props files evaluate after the project's files of the same batch, in its one report.
        for f in propsChanged do
            lastText[f] <- read f

        let deliverOrFail (report: Report) (deliver: unit -> unit) =
            try
                deliver ()
            with e ->
                for f in propsChanged do
                    waitingProps.Add f |> ignore

                crash report e

        if not changed.IsEmpty then
            for f in changed do
                lastText[f] <- read f

            let entryChanged = List.contains project.Entry changed

            // A source's text: a file of the batch as the batch read it, and another file as last read, unless its write
            // time or length moved since.
            let current (f: string) =
                match held.TryGetValue f with
                | true, text -> text
                | _ ->
                    let text = fileTexts.Text f
                    held[f] <- text
                    text

            // Fine delivers the saved files and every file whose text differs from the text last applied, so a file
            // whose reload failed goes again with the save that repairs it.
            let deliver =
                match strategy with
                | Fine ->
                    project.Sources
                    |> List.filter (fun f ->
                        f <> project.Entry
                        && (List.contains f changed || current f <> applied[f]))
                | _ ->
                    changed
                    |> List.filter (fun f -> f <> project.Entry)

            let report =
                newReport (
                    (if deliver.IsEmpty then changed else deliver)
                    @ propsChanged
                )

            let entryNote =
                $"restart needed: {Path.GetFileName project.Entry} is the entry file, which the host does not reload"

            if deliver.IsEmpty && isPreview then
                // The entry file comes after every component's file, beyond the preview's reach.
                let note =
                    $"{Path.GetFileName project.Entry}: the entry file, which the preview does not reach"

                deliverOrFail report (fun () ->
                    deliverUnevaluated openKey report note propsChanged false
                    |> ignore)
            elif deliver.IsEmpty then
                // Only the entry file was saved.
                restart report entryNote
            else
                if entryChanged && not isPreview then
                    log entryNote

                deliverOrFail report (fun () ->
                    match strategy with
                    | Alc -> deliverAlc report
                    | Fsi -> deliverFsi report deliver
                    | Fine ->
                        deliverFine report deliver held false propsChanged openKey false
                        |> ignore)
        elif not propsChanged.IsEmpty then
            // Preview mode: the open props file can now reach files through its stylesheets, which earlier reloads left
            // stale; they reload as a batch with it, as for an open.
            let stale =
                match propsFileFor openKey with
                | Some f when isPreview && List.contains f propsChanged ->
                    let entries, _, _ =
                        PreviewMode.reach project.Sources (declaredAt openKey |> Option.map _.File) (sheetsReach (sheetFilesOf openKey)) leftStale []

                    entries |> List.map (fun (f, _, _) -> f)
                | _ -> []

            let report = newReport (stale @ propsChanged)

            if stale.IsEmpty then
                deliverOrFail report (fun () ->
                    deliverProps openKey report propsChanged false false
                    |> ignore)
            else
                deliverOrFail report (fun () ->
                    deliverFine report stale held false propsChanged openKey false
                    |> ignore)

    let warm () =
        let sw = Stopwatch.StartNew ()
        let parts = ResizeArray<string>()

        // The checker starts on its own thread, beside FSI, the props file and the mount. The warm-up waits for it
        // before the stamps, and `gateReady` stays false until then.
        let checkerStart =
            if strategy = Fine && useChecker then
                Some (Tasks.Task.Factory.StartNew ((fun () -> gate.Value.Start ()), Tasks.TaskCreationOptions.LongRunning))
            else
                None

        match strategy with
        | Alc ->
            match alc.Value.Compile () with
            | Ok c -> parts.Add $"first compile {c.CompileMs:F0} ms"
            | Error e -> parts.Add $"first compile failed: {e}"
        | Fsi
        | Fine ->
            parts.Add $"fsi warm {fsi.Value.Warm ():F0} ms"

            if strategy = Fine && skipBaseline then
                let why =
                    if stampedBuild then
                        "stamped fickle build"
                    else
                        "-nobaseline"

                parts.Add $"no FSI baseline ({why}, {embedded.Count} stamped files)"
            elif
                strategy = Fine
                && isPreview
                && not (Array.contains "-baseline" argv)
            then
                // The preview mounts later in the warm-up, so a baseline taken now finds no cell. Each file is baselined
                // at its first edit, against the cells of the mounted preview. The folder the reloads write to is made
                // now, and a file is written to it and deleted, as the baseline wrote its shadow modules: a host that
                // cannot write there fails its warm-up, not its first reload.
                Directory.CreateDirectory shadowDir |> ignore
                let probe = Path.Combine (shadowDir, $"probe-{Environment.ProcessId}.tmp")
                File.WriteAllText (probe, "")
                File.Delete probe
                parts.Add "no FSI baseline (a preview's files are baselined at their first edit)"
            elif strategy = Fine then
                // FSI baseline: fingerprints of the mounted code as FSI compiles it, so the first edit of each
                // file compares FSI output with FSI output.
                let baseline = Stopwatch.StartNew ()
                let mutable rebased = 0

                for f in project.Sources do
                    if f <> project.Entry then
                        match Delivery.declarations f (readText f) with
                        | Some (moduleName, decls) ->
                            match shadowLoad f moduleName decls (aliasOf f moduleName untouched) (nestedOf f moduleName untouched) [] false with
                            | Ok e ->
                                // The preview mounts after this baseline: the first edit of each file baselines it
                                // again, against the mounted preview's cells.
                                if not isPreview then
                                    baselined.Add f |> ignore

                                use done' = new ManualResetEventSlim false

                                ui.Enqueue (fun () ->
                                    try
                                        for (k, d) in e.Components do
                                            registry.Alias (k, d)

                                        graph.Run (fun () ->
                                            for (k, d) in e.Components do
                                                if engine.Rebaseline (k, d) then
                                                    rebased <- rebased + 1)
                                    finally
                                        done'.Set ())

                                done'.Wait ()
                            | Error e -> parts.Add $"baseline of {Path.GetFileName f} failed: {List.head e}"
                        | None -> ()

                parts.Add $"fsi baseline {rebased} components {baseline.Elapsed.TotalMilliseconds:F0} ms"

            match mode with
            | DevMode.Preview args ->
                parts.Add (warmPreviews args)

                // The component `-open` names mounts as soon as the props files are evaluated, ahead of the checker.
                // Its status follows `ready`.
                match args.Open with
                | Some key ->
                    let outcome, publish = ranOpen key (fun () -> openWarmed key)
                    openAtStart <- Some publish

                    parts.Add (
                        match outcome with
                        | Ok detail -> detail
                        | Error _ -> $"{key} did not open"
                    )
                | None -> parts.Add "no component open"
            | DevMode.App _ -> ()

            match checkerStart with
            | Some started ->
                let waitedFrom = sw.Elapsed.TotalMilliseconds

                try
                    let ms = started.GetAwaiter().GetResult()
                    parts.Add $"checker ready {ms:F0} ms (waited {sw.Elapsed.TotalMilliseconds - waitedFrom:F0} ms)"
                    gateReady <- true
                with e ->
                    parts.Add $"checker failed ({e.Message}); continuing without it"
            | None -> ()

            if strategy = Fine then
                // Stamps of the running code: embedded by the dev compiler, or computed from the sources it started from.
                let st = Stopwatch.StartNew ()
                let drifted = ResizeArray<string>()
                let differs = Delivery.differsFromBuild built.Location project.Dir

                for f in project.Sources do
                    let onDisk = Stamps.ofText stampContext.Value f (fileTexts.Text f)

                    match embedded.TryGetValue (Path.GetFileName f) with
                    | true, stamps ->
                        appliedStamps[f] <- stamps

                        if
                            f <> project.Entry
                            && not (Stamps.changed stamps onDisk).IsEmpty
                        then
                            drifted.Add f
                    | _ when f <> project.Entry && differs f ->
                        // A save after the build: which declarations the build compiled is unknown, so each of them
                        // counts as changed.
                        appliedStamps[f] <-
                            onDisk
                            |> Array.map (fun stamp -> { stamp with Hash = "" })

                        drifted.Add f
                    | _ -> appliedStamps[f] <- onDisk

                parts.Add $"stamps {st.Elapsed.TotalMilliseconds:F0} ms"

                if drifted.Count > 0 then
                    // The binary is older than its sources: hot reload the difference before the first edit.
                    parts.Add $"{drifted.Count} files newer than the build"
                    driftFiles <- List.ofSeq drifted

        parts.Add (Memory.note ())
        let summary = String.Join (", ", parts)
        log $"ready for edits after {sw.Elapsed.TotalMilliseconds:F0} ms of warm-up ({summary})"

        if pipe.IsSome then
            let status = PreviewMessage.status "ready" summary sw.Elapsed.TotalMilliseconds []
            readyState <- Some status
            readyStatus <- Some (PreviewMessage.frame status)

    /// Worker thread: compares the project file's Compile items with the sources the host loaded at its start. The host
    /// reads them once, so another list is a restart; a project file that cannot be read, as while an editor saves it,
    /// is compared at its next save.
    let projectSavedNow () =
        Interlocked.Exchange (&projectSaved, 0) |> ignore

        match Delivery.compileItems project.Fsproj with
        | Some items when items <> project.Sources ->
            restart
                (newReport [ project.Fsproj ] (Time.now ()) 0.0)
                $"restart needed: the Compile items of {Path.GetFileName project.Fsproj} changed, and the host reads them at its start"
        | _ -> ()

    /// The reload worker: the warm-up, the status that ends it, the status of the component `-open` names, then the queue. An item
    /// that throws is reported as a failed reload, and the worker goes on. A preview whose warm-up throws, as when FSI
    /// does not start, ends with `Dev.StartFailedExitCode`.
    let workerLoop () =
        let warmedUp =
            try
                warm ()
                true
            with e when isPreview ->
                // The trace goes to the log; the reason is the last line of the standard error.
                log $"the warm-up failed: {e}"
                eprintfn "[hmr] the warm-up failed, so the host exits: %s" (PreviewMode.messageOf e)
                exitCode <- PreviewMode.StartFailedExitCode
                ui.Enqueue (fun () -> surface.Close ())
                false

        if warmedUp then
            // An editor that connects later gets it with its greeting. The window thread lets the knobs and the notes
            // through once it holds the report of `-open`, so that report's status is the first after `ready`. A note
            // before any other status repeats `ready`.
            readyStatus |> Option.iter send

            openAtStart
            |> Option.iter (fun publish -> publish ())

            ui.Enqueue (fun () ->
                if lastState.IsNone then
                    lastState <- readyState
                    lastStatus <- readyStatus

                warmed <- true)

            let guarded (named: string list) (item: unit -> unit) =
                try
                    item ()
                with e ->
                    crash (newReport named (Time.now ()) 0.0) e

            if not driftFiles.IsEmpty then
                guarded driftFiles (fun () ->
                    seq <- seq + 1

                    let report =
                        {
                            Seq = seq
                            Strategy = "fine"
                            Files =
                                String.Join (",", driftFiles |> List.map Path.GetFileName)
                                + " (drift)"
                            Path = ""
                            Detail = ""
                            Diagnostics = []
                            DetectMs = 0.0
                            CheckMs = 0.0
                            DeliverMs = 0.0
                            ApplyMs = 0.0
                            TotalMs = 0.0
                            Started = Time.now ()
                        }

                    deliverFine report driftFiles Map.empty true [] rootKey false
                    |> ignore)

            ready <- true

            for item in work.GetConsumingEnumerable () do
                Volatile.Write (&workerBusy, 1)

                try
                    match item with
                    | Batch (files, startedAt) -> guarded files (fun () -> processBatch files startedAt)
                    | Open (key, file, reply) -> reply (reportOpen key (fun () -> openFromWorker key file))
                    | ProjectSaved -> guarded [ project.Fsproj ] projectSavedNow
                finally
                    Volatile.Write (&workerBusy, 0)

    /// Queues `item` for the reload worker; false once the queue has closed, as the host shuts down.
    let enqueue (item: Work) : bool =
        try
            work.Add item
            true
        with
        | :? InvalidOperationException
        | :? ObjectDisposedException -> false

    /// Opens the preview of `key` from the props file `file` (empty for the file of `key`) on the worker thread, after the
    /// reloads queued before it, and waits for the outcome. Called from any thread but the worker's.
    let requestOpen (key: string) (file: string) : Result<string, string> =
        use finished = new ManualResetEventSlim false
        let outcome = ref (Error $"{key}: the reload worker stopped")

        let queued =
            enqueue (
                Open (
                    key,
                    file,
                    fun result ->
                        outcome.Value <- result
                        finished.Set ()
                )
            )

        if queued then
            finished.Wait ()

        outcome.Value

    // -----------------------------------------------------------------------------------------------------------
    // The editor's pipe (preview mode)

    /// Window thread: tells the editor how the open preview took a knob value or a restore, by `what` the request was:
    /// a note when the value waits for the props file, when the preview mounted again, and when it failed; no note
    /// when its instances took the new props in place.
    let noteRebuild (what: string) (outcome: Result<string, string>) =
        match outcome with
        | Ok detail when detail = PreviewMode.WaitingDetail -> sendNote $"{what}: stored; the preview takes it once its props file loads"
        | Ok detail when detail.StartsWith "rebuilt, remounted" ->
            knobsDue <- true
            sendNote $"{what}: {detail}"
        | Ok _ ->
            knobsDue <- true
            clearNote ()
        | Error reason ->
            knobsDue <- true
            sendNote $"{what}: {reason}"

    /// Window thread: the pipe's `set`, as the bench's `knob` step. A value stored while a remount is pending is noted in
    /// the last status, which keeps its state; the knobs follow the remount, since the session lists a stored value from
    /// its next run on. A value the session rejects is noted with the reason, and so is a mount that resets the state.
    let pipeSet (path: string) (value: string) =
        noteRebuild $"set {path}" (setKnob path value)

    /// Window thread: the pipe's `restore`. It applies to the open key, or before the first mount, when the session keeps
    /// the values for the first run of `key`. A value knob it changes rebuilds the preview, fresh when that knob is an
    /// argument that resets a function's result. A restore for another key is noted, and left out.
    let pipeRestore (key: string) (values: (string * string)[]) =
        if rootKey = "" && isNull (box mountedRoot) then
            session.Restore values
            restoredFor <- Some key
        elif key <> rootKey then
            sendNote (PreviewMode.restoreLeftOut key rootKey)
        else
            // The session lists a stored value from its next run on, so the values asked for are compared with the
            // values listed before.
            let changed =
                session.Knobs
                |> Array.filter (fun knob ->
                    not knob.signal
                    && values
                       |> Array.exists (fun (path, value) -> path = knob.path && value <> knob.value))

            session.Restore values
            knobsDue <- true

            if changed.Length > 0 then
                let first =
                    changed
                    |> Array.tryFind (fun knob -> PreviewMode.argumentResets knob.path knob.kind)
                    |> Option.defaultValue changed[0]

                noteRebuild
                    "restore"
                    (try
                        Ok (rebuild first.path)
                     with e ->
                         faulted e
                         session.Rollback () |> ignore
                         Error $"the preview did not take the values: {PreviewMode.messageOf e}")

    /// Window thread: the pipe's `reset`: the preview runs with the first value of each knob and mounts fresh, which a
    /// note in the last status says. The run and the knobs before it stay until that mount succeeds: a build or a mount
    /// that fails leaves the view, its run and its knobs as they were, and the note says why. While a remount is pending,
    /// the remount is the one that mounts fresh.
    let pipeReset () =
        if rootKey = "" then
            sendNote "reset: no component is open"
        else
            knobsDue <- true

            if remountPending then
                session.StageReset previews[rootKey] |> ignore
                resetOwed <- Some "state reset: the editor reset the preview"
                sendNote "reset: stored; the preview mounts fresh once its props file loads"
            else
                try
                    let view = session.StageReset previews[rootKey]
                    keyRoot view.Definition |> ignore
                    let ms, state = remountAs true view.Definition view.Props
                    sendNote $"reset: remounted fresh in {ms:F1} ms; state reset: the editor reset the preview; {state}"
                with e ->
                    faulted e
                    log $"pipe: the reset failed: {e}"
                    sendNote $"reset: {PreviewMode.messageOf e}; {rootKey} stays mounted as it was, with its knobs"

    /// Window thread: sends what a frame step left for the editor: the page's new errors as faults, the calls the
    /// preview logged, and its knobs when they are due.
    let pipeStep () =
        let errors = surface.Host.Errors

        while errorsRead < errors.Count do
            faulted errors[errorsRead]
            errorsRead <- errorsRead + 1

        for entry in session.DrainLog () do
            sendAfterReady (PreviewMessage.frame entry)

        if knobsDue && warmed then
            knobsDue <- false

            if rootKey <> "" then
                let stylesheets = session.Stylesheets |> Array.map fst
                send (PreviewMessage.frame (PreviewMessage.knobs rootKey session.Knobs stylesheets))

    /// The frames a new client of the pipe gets first: `hello`, then the `ready` status once the warm-up has ended, then
    /// the latest status sent after it. The open preview's knobs follow at the next frame step.
    let greet () : Protocol.Frame list =
        knobsDue <- true

        match mode with
        | DevMode.Preview args ->
            PreviewMessage.frame (PreviewMessage.hello args.Project (if panel then "panel" else "window"))
            :: Option.toList readyStatus
            @ (if lastStatus = readyStatus then
                   []
               else
                   Option.toList lastStatus)
        | DevMode.App _ -> []

    /// Pipe thread: serves a request of the editor. An open waits on the reload worker; every other request runs on the
    /// window thread, in order.
    let onPipeMessage (frame: Protocol.Frame) =
        let onWindow (serve: unit -> unit) =
            ui.Enqueue (fun () ->
                try
                    serve ()
                with e ->
                    log $"pipe: a request failed: {e}"
                    faulted e
                    sendNote $"a request failed: {PreviewMode.messageOf e}")

        match frame with
        | Protocol.Binary _ -> ()
        | Protocol.Json json ->
            match PreviewMessage.decode json with
            | Request.Open (key, file) ->
                // The knobs follow the session's run. The worker queues the open's report, whose status the window
                // thread publishes in the order of the reloads around it.
                requestOpen key file |> ignore
            | Request.Set (path, value) -> onWindow (fun () -> pipeSet path value)
            | Request.Restore (key, values) -> onWindow (fun () -> pipeRestore key values)
            | Request.Reset -> onWindow pipeReset
            | Request.Resize (width, height, scale) -> onWindow (fun () -> surface.Resize (width, height, scale))
            | Request.Front -> onWindow (fun () -> surface.Raise ())
            | Request.Close -> onWindow (fun () -> surface.Close ())
            | Request.Ignored why -> onWindow (fun () -> sendNote $"request ignored: {why}")
            | Request.Drawn seq ->
                // The connection the request came on, so a frame of an earlier connection answers nothing.
                let connection =
                    match pipe with
                    | Some p -> p.Connection
                    | None -> 0

                onWindow (fun () -> surface.Drawn (connection, seq))
            | Request.Repaint -> onWindow (fun () -> surface.Repaint ())
            | Request.Mouse _
            | Request.Wheel _
            | Request.Key _
            | Request.Focus _
            | Request.Compose _
            | Request.Paste _ as input ->
                if panel then
                    // Input before the warm-up ends is dropped.
                    onWindow (fun () ->
                        if warmed then
                            surface.Input input)
                else
                    let name =
                        match input with
                        | Request.Mouse _ -> "mouse"
                        | Request.Wheel _ -> "wheel"
                        | Request.Key _ -> "key"
                        | Request.Focus _ -> "focus"
                        | Request.Compose _ -> "compose"
                        | _ -> "paste"

                    onWindow (fun () -> sendNote $"request ignored: {name}, the panel's input, while the preview shows in a window")

    // -----------------------------------------------------------------------------------------------------------
    // Watching

    let flush =
        new Timer (fun _ ->
            // Compile order, and the props files after the project's files.
            let files =
                pending.Keys
                |> Seq.toList
                |> List.sortBy (fun f ->
                    match List.tryFindIndex ((=) f) project.Sources with
                    | Some i -> i
                    | None -> Int32.MaxValue)

            if not files.IsEmpty then
                let first =
                    files
                    |> List.map (fun f ->
                        match pending.TryRemove f with
                        | true, t -> t
                        | _ -> Int64.MaxValue)
                    |> List.min

                enqueue (Batch (files, first)) |> ignore)

    /// The source a watcher names `full`, as the project spells it. Windows and macOS compare file names without case, so
    /// there a Compile item in another case than the file on disk names the file.
    let sourceNamed (full: string) : string option =
        match List.tryFind ((=) full) project.Sources with
        | Some f -> Some f
        | None when
            OperatingSystem.IsWindows ()
            || OperatingSystem.IsMacOS ()
            ->
            project.Sources
            |> List.tryFind (fun f -> String.Equals (f, full, StringComparison.OrdinalIgnoreCase))
        | None -> None

    let onChange (path: string) =
        let full = Path.GetFullPath path

        let named =
            match sourceNamed full with
            | Some source -> Some source
            | None when isPropsFile full -> Some full
            | None -> None

        match named with
        | Some file ->
            pending.TryAdd (file, Time.now ()) |> ignore

            try
                flush.Change (10, Timeout.Infinite) |> ignore
            with :? ObjectDisposedException ->
                // The timer is disposed as the host shuts down.
                ()
        | None -> ()

    /// A file was deleted or renamed away. A props file that is gone is forgotten with the next batch; a source that
    /// is gone is reported by the next save.
    let onGone (path: string) =
        if isPropsFile (Path.GetFullPath path) then
            onChange path

    /// Preview mode: the project file was saved. One check waits in the worker's queue at a time.
    let onProjectSaved (_: string) =
        if Interlocked.CompareExchange (&projectSaved, 1, 0) = 0 then
            if not (enqueue ProjectSaved) then
                Interlocked.Exchange (&projectSaved, 0) |> ignore

    // -----------------------------------------------------------------------------------------------------------
    // Bench: scripted edits against the live window

    let runBench (path: string) =
        use doc = JsonDocument.Parse (File.ReadAllText path)

        let steps =
            [|
                for e in doc.RootElement.EnumerateArray () do
                    let str (n: string) =
                        match e.TryGetProperty n with
                        | true, v when v.ValueKind = JsonValueKind.String -> v.GetString ()
                        | _ -> null

                    let num (n: string) =
                        match e.TryGetProperty n with
                        | true, v when v.ValueKind = JsonValueKind.Number -> v.GetInt32 ()
                        | _ -> 0

                    let flag (n: string) =
                        match e.TryGetProperty n with
                        | true, v -> v.ValueKind = JsonValueKind.True
                        | _ -> false

                    yield
                        {
                            op = str "op"
                            name = str "name"
                            selector = str "selector"
                            text = str "text"
                            contains = str "contains"
                            attr = str "attr"
                            style = str "style"
                            once = flag "once"
                            count =
                                match e.TryGetProperty "count" with
                                | true, v when v.ValueKind = JsonValueKind.Number -> v.GetInt32 ()
                                | _ -> -1
                            file = str "file"
                            find = str "find"
                            replace = str "replace"
                            find2 = str "find2"
                            replace2 = str "replace2"
                            times = num "times"
                            value = num "value"
                            error = flag "error"
                            keepTime = flag "keepTime"
                            key = str "key"
                            path = str "path"
                            json =
                                match e.TryGetProperty "value" with
                                | true, v -> PreviewMode.knobText v
                                | _ -> null
                            more =
                                match e.TryGetProperty "more" with
                                | true, items when items.ValueKind = JsonValueKind.Array ->
                                    [
                                        for item in items.EnumerateArray () do
                                            let part (n: string) =
                                                match item.TryGetProperty n with
                                                | true, v when v.ValueKind = JsonValueKind.String -> v.GetString ()
                                                | _ -> null

                                            yield part "file", part "find", part "replace"
                                    ]
                                | _ -> []
                        }
            |]

        let originals = Dictionary<string, string>()
        let results = ResizeArray<StepResult>()

        while not ready do
            Thread.Sleep 50

        let query (selector: string) =
            surface.Host.Document.querySelector selector

        // Created on the window thread, at the first `expect` of a style.
        let computed = lazy (ComputedStyles.forHost surface.Host)

        // A step with `error` passes when the host refuses it; `contains` is text the outcome or the refusal must carry.
        let outcomeOf (name: string) (step: Step) (outcome: Result<string, string>) =
            let carries (text: string) =
                String.IsNullOrEmpty step.contains
                || text.Contains step.contains

            let ok, detail =
                match outcome with
                | Ok detail -> not step.error && carries detail, detail
                | Error reason -> step.error && carries reason, $"refused: {reason}"

            {
                Name = name
                Ok = ok
                Detail = detail
                Report = None
            }

        let waitReport (since: int) =
            let deadline = Stopwatch.StartNew ()
            let mutable found = None

            while found.IsNone
                  && deadline.Elapsed.TotalSeconds < 60.0 do
                reportArrived.WaitOne 200 |> ignore

                found <-
                    lock reports (fun () ->
                        reports
                        |> Seq.tryFind (fun r ->
                            r.Seq > since && r.TotalMs > 0.0
                            || r.Seq > since && r.Path = "error"))

            found

        for step in steps do
            try
                match step.op with
                | "click" ->
                    for _ in 1 .. max 1 step.times do
                        onUi (fun () -> (unbox<HTMLElement>(query step.selector)).click())
                        Thread.Sleep 30

                    results.Add
                        {
                            Name = $"click {step.selector} x{max 1 step.times}"
                            Ok = true
                            Detail = ""
                            Report = None
                        }
                | "edit"
                | "revert" ->
                    let file = Path.Combine (project.Dir, step.file)

                    if not (originals.ContainsKey file) then
                        originals[file] <- File.ReadAllText file

                    let current = File.ReadAllText file
                    // Scenarios are written with \n; a source checked out with CRLF is matched in its own line endings.
                    let eol (text: string) =
                        if isNull text || not (current.Contains "\r\n") then
                            text
                        else
                            text.Replace("\r\n", "\n").Replace("\n", "\r\n")

                    let step =
                        { step with
                            find = eol step.find
                            replace = eol step.replace
                            find2 = eol step.find2
                            replace2 = eol step.replace2
                        }

                    let next =
                        if step.op = "revert" then
                            originals[file]
                        elif
                            current.Contains step.find
                            && (isNull step.find2 || current.Contains step.find2)
                        then
                            let once = current.Replace (step.find, step.replace)

                            if isNull step.find2 then
                                once
                            else
                                once.Replace (step.find2, step.replace2)
                        else
                            failwith $"bench: '{step.find}' not found in {step.file}"

                    let others =
                        [
                            for (name, find, replace) in step.more do
                                let other = Path.Combine (project.Dir, name)

                                if not (originals.ContainsKey other) then
                                    originals[other] <- File.ReadAllText other

                                let text = File.ReadAllText other

                                let fit (s: string) =
                                    if text.Contains "\r\n" then
                                        s.Replace("\r\n", "\n").Replace("\n", "\r\n")
                                    else
                                        s

                                if step.op = "revert" then
                                    yield other, originals[other]
                                elif text.Contains (fit find) then
                                    yield other, text.Replace (fit find, fit replace)
                                else
                                    failwith $"bench: '{find}' not found in {name}"
                        ]

                    let since = lock reports (fun () -> reports.Count |> fun _ -> seq)
                    let writtenBefore = File.GetLastWriteTimeUtc file
                    File.WriteAllText (file, next)

                    if step.keepTime then
                        File.SetLastWriteTimeUtc (file, writtenBefore)

                    for (other, text) in others do
                        File.WriteAllText (other, text)

                    let report = waitReport since

                    // `contains` on an edit names text the reload's report must carry.
                    let told (r: Report) =
                        String.IsNullOrEmpty step.contains
                        || r.Detail.Contains step.contains

                    let ok, detail =
                        match report with
                        | Some r when r.Path = "error" && step.error -> told r, $"expected error: {r.Detail}"
                        | Some r when r.Path <> "error" -> not step.error && told r, $"{r.Path}: {r.Detail}"
                        | Some r -> false, r.Detail
                        | None -> false, "timed out waiting for reload"

                    results.Add
                        {
                            Name = step.name
                            Ok = ok
                            Detail = detail
                            Report = report
                        }
                | "expect" ->
                    let deadline = Stopwatch.StartNew ()
                    let mutable ok = false
                    let mutable seen = ""
                    let styled = not (String.IsNullOrEmpty step.style)
                    let counted = step.count >= 0
                    let mutable looks = 0

                    while not ok
                          && (looks = 0
                              || (not step.once
                                  && deadline.Elapsed.TotalSeconds < 3.0)) do
                        looks <- looks + 1

                        seen <-
                            onUi (fun () ->
                                if counted then
                                    string (surface.Host.Document.querySelectorAll step.selector).length
                                else
                                    match query step.selector with
                                    | null -> "<missing>"
                                    | e when styled -> computed.Value.Get(e, None).getPropertyValue step.style
                                    | e when not (String.IsNullOrEmpty step.attr) -> e.getAttribute step.attr
                                    | e -> e.textContent)

                        ok <-
                            (counted && seen = string step.count)
                            || (not counted
                                && ((not (String.IsNullOrEmpty step.text)
                                     && seen = step.text)
                                    || (not (String.IsNullOrEmpty step.contains)
                                        && not (isNull seen)
                                        && seen.Contains step.contains)
                                    || (String.IsNullOrEmpty step.text
                                        && String.IsNullOrEmpty step.contains
                                        && seen <> "<missing>")))

                        if not ok then
                            Thread.Sleep 30

                    results.Add
                        {
                            Name =
                                if counted then
                                    $"expect {step.selector} count {step.count}"
                                elif styled then
                                    $"expect {step.selector} {step.style} {step.text}{step.contains}"
                                else
                                    $"expect {step.selector} {step.text}{step.contains}"
                            Ok = ok
                            Detail = $"saw '{seen}'"
                            Report = None
                        }
                | "pixel" ->
                    // The presented frame at the centre of an element: which of r, g, b dominates.
                    let deadline = Stopwatch.StartNew ()
                    let mutable ok = false
                    let mutable seen = ""

                    while not ok && deadline.Elapsed.TotalSeconds < 4.0 do
                        let struct (r, g, b) =
                            onUi (fun () ->
                                let rect = (query step.selector).getBoundingClientRect()
                                // attr "corner": the bottom-left background, clear of overlays; otherwise the centre.
                                let corner = step.attr = "corner"

                                let x =
                                    if corner then
                                        int rect.x + 6
                                    else
                                        int (rect.x + rect.width / 2.0)

                                let y =
                                    if corner then
                                        int (rect.y + rect.height) - 6
                                    else
                                        int (rect.y + rect.height / 2.0)

                                let struct (w, _, pixels) = surface.ReadPixels ()

                                let i = (y * w + x) * 4
                                struct (pixels[i], pixels[i + 1], pixels[i + 2]))

                        let dominant =
                            if r >= g && r >= b then "r"
                            elif g >= b then "g"
                            else "b"

                        seen <- $"rgb({r},{g},{b}) dominant {dominant}"
                        ok <- dominant = step.text

                        if not ok then
                            Thread.Sleep 50

                    results.Add
                        {
                            Name = $"pixel {step.selector} dominant {step.text}"
                            Ok = ok
                            Detail = seen
                            Report = None
                        }
                | "knob" ->
                    let outcome = onUi (fun () -> setKnob step.path step.json)
                    results.Add (outcomeOf $"knob {step.path} = {step.json}" step outcome)
                | "open" ->
                    // `file` names the props file, as the editor's `open` does.
                    let outcome = requestOpen step.key (if isNull step.file then "" else step.file)
                    results.Add (outcomeOf $"open {step.key}" step outcome)
                | "probe" ->
                    // AppDomain data written by the app's own probes (shared by every code generation).
                    let seen =
                        match AppDomain.CurrentDomain.GetData step.name with
                        | :? int as n -> n
                        | _ -> 0

                    results.Add
                        {
                            Name = $"probe {step.name} = {step.value}"
                            Ok = (seen = step.value)
                            Detail = $"saw {seen}"
                            Report = None
                        }
                | other -> failwith $"bench: unknown op {other}"
            with e ->
                results.Add
                    {
                        Name = $"{step.op} {step.name}"
                        Ok = false
                        Detail = e.Message
                        Report = None
                    }

        for KeyValue (file, text) in originals do
            File.WriteAllText (file, text)

        let strategyName = (sprintf "%A" strategy).ToLowerInvariant()
        let suffix = if useChecker || strategy <> Fine then "" else "-nochecker"
        let scenario = Path.GetFileNameWithoutExtension path

        let seeded =
            match Environment.GetEnvironmentVariable "HMR_SEED_TODOS" with
            | null
            | "" -> ""
            | n -> $"-{n}rows"

        let outFile =
            Path.Combine (Path.GetDirectoryName path, "results", $"{scenario}{seeded}-{strategyName}{suffix}-{DateTime.Now:HHmmss}.json")

        Directory.CreateDirectory (Path.GetDirectoryName outFile)
        |> ignore

        let rows =
            results
            |> Seq.map (fun r ->
                {|
                    step = r.Name
                    ok = r.Ok
                    detail = r.Detail
                    path = r.Report |> Option.map _.Path |> Option.toObj
                    detectMs =
                        r.Report
                        |> Option.map _.DetectMs
                        |> Option.toNullable
                    checkMs =
                        r.Report
                        |> Option.map _.CheckMs
                        |> Option.toNullable
                    deliverMs =
                        r.Report
                        |> Option.map _.DeliverMs
                        |> Option.toNullable
                    applyMs =
                        r.Report
                        |> Option.map _.ApplyMs
                        |> Option.toNullable
                    totalMs =
                        r.Report
                        |> Option.map _.TotalMs
                        |> Option.toNullable
                |})

        File.WriteAllText (outFile, JsonSerializer.Serialize (rows, JsonSerializerOptions (WriteIndented = true)))
        log $"bench: {results |> Seq.filter _.Ok |> Seq.length}/{results.Count} steps passed -> {outFile}"
        Thread.Sleep 300
        ui.Enqueue (fun () -> surface.Close ())

    // The editor may connect while the host warms up; its requests wait for the window and the worker.
    do
        match mode with
        | DevMode.Preview { Pipe = Some name } ->
            try
                pipe <- Some (new PreviewPipe (name, greet, onPipeMessage))
            with
            | :? IOException
            | :? UnauthorizedAccessException as e -> raise (InvalidOperationException ($"-pipe {name}: {e.Message}", e))
        | _ -> ()

    // -----------------------------------------------------------------------------------------------------------

    member _.Run() : int =
        // A run that throws closes the pipe too; a second Dispose does nothing.
        use _ =
            { new IDisposable with
                member _.Dispose() =
                    pipe |> Option.iter (fun p -> p.Dispose ())
            }

        let initial = Reflect.componentsOf (Reflect.safeTypes built)
        register initial

        for (k, _) in initial do
            componentKeys.Add k |> ignore

        match mode with
        | DevMode.App (root = root) ->
            rootKey <-
                match
                    initial
                    |> List.tryFind (fun (_, d) -> obj.ReferenceEquals (d, root))
                with
                | Some (k, _) -> k
                | None ->
                    registry.Register ("<root>", root)
                    "<root>"
        | DevMode.Preview _ -> PreviewMode.resolveThrough fsi.Value

        for f in project.Sources do
            lastText[f] <- readText f
            applied[f] <- lastText[f]

        match mode with
        | DevMode.App _ ->
            log
                $"dev host: strategy {strategy}, project {Path.GetFileName project.Fsproj}, {project.Sources.Length} sources, {initial.Length} components, root {rootKey}"
        | DevMode.Preview args ->
            log (
                $"preview host: project {Path.GetFileName project.Fsproj} (assembly {project.Name}), "
                + $"{project.Sources.Length} sources, {initial.Length} components, props {args.Props}"
            )

        surface <-
            if panel then
                // The editor takes frames once the status that ends the warm-up has gone to it.
                let listener () =
                    match pipe with
                    | Some p when warmed -> p.Connection
                    | _ -> 0

                let sendOn (connection: int) (frame: Protocol.Frame) =
                    pipe
                    |> Option.iter (fun p -> p.SendOn (connection, frame))

                // The requests of the editor and the reports of the worker wait in `ui`, which the loop drains after each
                // step.
                new PanelSurface (width, height, sendOn, listener, (fun () -> not ui.IsEmpty)) :> PreviewSurface
            else
                window <-
                    Window.Create (
                        title,
                        width,
                        height,
                        hidden = Array.contains "-hidden" argv,
                        ?renderer =
                            (if Array.contains "-software" argv then
                                 Some "software"
                             else
                                 None)
                    )

                new WindowSurface (window) :> PreviewSurface

        graph <- new Graph ()

        // `-size` is in CSS pixels: on a display that scales, the window shrinks to 8192 device pixels a side.
        match mode with
        | DevMode.Preview _ when
            not panel
            && (PreviewMode.clampDeviceSide surface.DeviceScale (float width) < width
                || PreviewMode.clampDeviceSide surface.DeviceScale (float height) < height)
            ->
            surface.Resize (width, height, surface.DeviceScale)
        | _ -> ()

        // A preview mounts once its props file is evaluated, after the project's baseline (`warmPreviews`).
        let ms =
            match mode with
            | DevMode.App (propsOf = propsOf) ->
                props <- propsOf window
                fst (remount ())
            | DevMode.Preview _ ->
                session <- new PreviewSession (graph)

                session.KnobChanged.Add (fun (path, value) -> sendAfterReady (PreviewMessage.frame (PreviewMessage.knob path value)))

                // The named stylesheets come first: between rules of equal specificity, the applied classes win.
                let doc = surface.Host.Document

                let styleElement (id: string) =
                    let element = doc.createElement "style"
                    element.setAttribute ("id", id)
                    doc.head.appendChild element |> ignore
                    element

                namedStyle <- styleElement "ranvier-preview-named"
                extractedStyle <- styleElement "ranvier-preview-extracted"

                // The classes come from the log of the Ranvier.Css.View in the load context of the project's assembly.
                if cssEnabled then
                    match PreviewMode.appliedStyles (Runtime.Loader.AssemblyLoadContext.GetLoadContext built) with
                    | Ok styles -> appliedStyles <- Some styles
                    | Error why ->
                        log $"styles: {why}"
                        styleNotes.Add PreviewMode.StylesNotReported

                0.0

        let mutable firstFrame = true

        // A watcher whose folder is deleted stops for good. Each folder is looked at twice a second: a watcher whose
        // folder is gone is dropped, and a folder that is back gets a new one, with every file in it taken as saved.
        let watched = ResizeArray<Watched>()

        let start (w: Watched) =
            let watcher = new FileSystemWatcher (w.Dir, w.Filter)

            watcher.NotifyFilter <-
                NotifyFilters.LastWrite
                ||| NotifyFilters.FileName
                ||| NotifyFilters.Size

            watcher.Changed.Add (fun e -> w.Saved e.FullPath)
            watcher.Created.Add (fun e -> w.Saved e.FullPath)

            watcher.Renamed.Add (fun e ->
                w.Gone e.OldFullPath
                w.Saved e.FullPath)

            watcher.Deleted.Add (fun e -> w.Gone e.FullPath)

            watcher.Error.Add (fun _ ->
                lock watched (fun () ->
                    if obj.ReferenceEquals (w.Watcher, watcher) then
                        w.Watcher <- null
                        watcher.Dispose ()))

            watcher.EnableRaisingEvents <- true
            w.Watcher <- watcher

        let watch (dir: string) (filter: string) (saved: string -> unit) (gone: string -> unit) =
            let w =
                {
                    Dir = dir
                    Filter = filter
                    Saved = saved
                    Gone = gone
                    Watcher = null
                }

            start w
            watched.Add w

        // Each folder that holds a source is watched without its subfolders, and so is the props folder. The preview
        // also watches its project file, whose Compile items it read at its start.
        for dir in
            project.Sources
            |> List.map Path.GetDirectoryName
            |> List.distinct do
            watch dir "*.fs" onChange onGone

        match mode with
        | DevMode.Preview args ->
            if
                not (
                    watched
                    |> Seq.exists (fun w -> w.Dir = args.Props)
                )
            then
                watch args.Props "*.fs" onChange onGone

            watch project.Dir (Path.GetFileName project.Fsproj) onProjectSaved ignore
        | DevMode.App _ -> ()

        let rewatch =
            new Timer (
                (fun _ ->
                    lock watched (fun () ->
                        for w in watched do
                            try
                                if
                                    not (isNull w.Watcher)
                                    && not (Directory.Exists w.Dir)
                                then
                                    w.Watcher.Dispose ()
                                    w.Watcher <- null
                                    log $"{w.Dir} is gone, so it is no longer watched"

                                if isNull w.Watcher && Directory.Exists w.Dir then
                                    start w
                                    log $"{w.Dir} is watched again"

                                    for file in Directory.GetFiles (w.Dir, w.Filter) do
                                        w.Saved file
                            with e ->
                                log $"{w.Dir} cannot be watched yet: {e.Message}")),
                null,
                500,
                500
            )

        let stopWatching () =
            rewatch.Dispose ()

            lock watched (fun () ->
                for w in watched do
                    if not (isNull w.Watcher) then
                        w.Watcher.Dispose ()
                        w.Watcher <- null

                watched.Clear ())

        use _ =
            { new IDisposable with
                member _.Dispose() =
                    stopWatching ()
            }

        let worker =
            Thread ((fun () -> workerLoop ()), IsBackground = true, Name = "hmr-worker")

        worker.Start ()

        match arg "-bench" with
        | Some path -> Thread((fun () -> runBench (Path.GetFullPath path)), IsBackground = true, Name = "hmr-bench").Start()
        | None -> ()

        let mutable item = Unchecked.defaultof<unit -> unit>

        // Watchdog: reports a window thread that stops iterating, and what it was doing.
        let beat = ref (Time.now ())
        let phase = ref "step"
        let running = ref true

        Thread(
            (fun () ->
                while running.Value do
                    Thread.Sleep 1000
                    let stalled = Time.ms beat.Value (Time.now ())

                    if running.Value && stalled > 3000.0 then
                        log $"WATCHDOG: window thread stalled {stalled:F0} ms in '{phase.Value}'"),
            IsBackground = true,
            Name = "hmr-watchdog"
        )
            .Start()

        while surface.Step 8 do
            beat.Value <- Time.now ()

            if firstFrame then
                firstFrame <- false
                log $"first frame {Time.ms started (Time.now ()):F0} ms after host start (mount {ms:F1} ms)"

            if presenting.Count > 0 then
                let due = presenting.ToArray ()
                presenting.Clear ()
                phase.Value <- "publish"

                for r in due do
                    r.TotalMs <- Time.ms r.Started (Time.now ())

                    // A report that fails to publish, or an item of the queue that throws, leaves the window running.
                    try
                        publish r
                    with e ->
                        log $"#{r.Seq} the report failed to publish: {e}"

                    // The preview host exits for the restart it reported; a bench run plays its remaining steps first.
                    if isPreview && r.Path = "restart" then
                        exitCode <- PreviewMode.RestartExitCode

                        if not benching then
                            surface.Close ()

            phase.Value <- "ui work"

            while ui.TryDequeue &item do
                try
                    item ()
                with e ->
                    log $"an item of the window thread's queue failed: {e}"

                beat.Value <- Time.now ()

            // The classes the window thread's work applied reach the page before the next frame, and before the statuses
            // of the reloads it applied go, at the next step.
            takeAppliedStyles ()

            // The held notes wait while the worker can still post the report of the work that applied their classes.
            if
                Volatile.Read &workerBusy = 0
                && Volatile.Read &postsPending = 0
                && ui.IsEmpty
            then
                releaseStyleNotes ()

            // A note repeats the last status, so it waits for the reports that are due.
            if isPreview && warmed then
                sendHeld (presenting.Count > 0)

                if presenting.Count = 0 then
                    publishStyleNotes ()

            if pipe.IsSome then
                phase.Value <- "pipe"
                pipeStep ()

            phase.Value <- "step"

        running.Value <- false

        // The watchers and the reload timer stop before the worker's queue closes, so a save while the host closes leaves
        // its exit code.
        stopWatching ()
        flush.Dispose ()
        unmount ()
        work.CompleteAdding ()

        // The tree's GPU surfaces went with it. Resources the props hold were built on the window, so they go next,
        // and the window last: a process that exits with both alive can stall in the driver's teardown.
        match mode with
        | DevMode.App (ownsProps = true) ->
            match props with
            | :? IDisposable as resources -> resources.Dispose ()
            | _ -> ()
        | DevMode.App _ -> ()
        | DevMode.Preview _ -> graph.Run (fun () -> (session :> IDisposable).Dispose())

        // The editor reads the last status, a restart's included, before the pipe closes.
        pipe |> Option.iter (fun p -> p.Dispose ())
        (surface :> IDisposable).Dispose()
        exitCode

and private TaskCompletionSourceSlim<'T>() =
    let gate = new ManualResetEventSlim false
    let mutable value: Result<'T, exn> = Unchecked.defaultof<_>

    member _.Set(v: Result<'T, exn>) =
        value <- v
        gate.Set ()

    member _.Wait() : 'T =
        gate.Wait ()

        match value with
        | Ok v -> v
        | Error e -> raise (AggregateException e)

[<AbstractClass; Sealed>]
type Dev =
    static member private Start
        (
            argv: string array,
            title: string,
            width: int,
            height: int,
            root: Component<'props>,
            propsOf: Window -> 'props,
            ownsProps: bool,
            callerFile: string
        ) : int =
        if Array.contains "dev" argv then
            let mode =
                DevMode.App (root :> TemplateComponent, (fun window -> box (propsOf window)), ownsProps, callerFile)

            DevHost(argv, title, width, height, mode).Run()
        else
            // The plain app: what `Window.run` does, plus optional timing output for the comparison runs.
            let started = Stopwatch.GetTimestamp ()

            let elapsed () =
                float (Stopwatch.GetTimestamp () - started)
                * 1000.0
                / float Stopwatch.Frequency

            let exitAfter =
                match Double.TryParse (Environment.GetEnvironmentVariable "RANVIER_HMR_EXIT_AFTER_MS") with
                | true, v -> v
                | _ -> -1.0

            use window = Window.create (title, width, height)
            let graph = new Graph ()
            let container = window.Host.Document.createElement "div"

            window.Host.Document.body.appendChild container
            |> ignore

            let beforeMount = elapsed ()
            let props = propsOf window

            let mounted =
                Mounting.mount graph None (List.iter window.Host.Report) container None (fun context ->
                    Program.run (Component.render root props) context.Backend)

            Console.WriteLine ($"[app] mount {elapsed () - beforeMount:F1} ms")
            let mutable first = true

            while window.Step () do
                if first then
                    first <- false
                    Console.WriteLine ($"[app] first frame {elapsed ():F0} ms after Dev.Run")

                if exitAfter > 0.0 && elapsed () > exitAfter then
                    window.Close ()

            graph.Run (fun () -> mounted.Dispose ())
            graph.Dispose ()

            // As in the dev host: the props' resources go before the window they were built on.
            if ownsProps then
                match box props with
                | :? IDisposable as resources -> resources.Dispose ()
                | _ -> ()

            0

    /// Runs a native Ranvier app. With `dev` among the arguments, runs it under the hot reload host instead.
    static member Run
        (
            argv: string array,
            title: string,
            width: int,
            height: int,
            root: Component<'props>,
            props: 'props,
            [<CallerFilePath; Optional; DefaultParameterValue("")>] callerFile: string
        ) : int =
        Dev.Start (argv, title, width, height, root, (fun _ -> props), false, callerFile)

    /// As Run, with the root's props built from the window: a GPU context created here lives as long as the
    /// window and survives every reload. Props that implement IDisposable belong to the host, which disposes them
    /// after the tree unmounts and before the window.
    static member RunWith
        (
            argv: string array,
            title: string,
            width: int,
            height: int,
            root: Component<'props>,
            propsOf: Window -> 'props,
            [<CallerFilePath; Optional; DefaultParameterValue("")>] callerFile: string
        ) : int =
        Dev.Start (argv, title, width, height, root, propsOf, true, callerFile)

    /// <summary>
    /// Runs the preview host: reloads the project <c>-project</c> names, which may be a library, and mounts one of its
    /// components at a time from the props file in <c>-props</c> that defines its preview.
    /// </summary>
    /// <remarks>
    /// Flags: <c>-project &lt;fsproj&gt;</c> and <c>-props &lt;dir&gt;</c>, both required; <c>-open &lt;key&gt;</c>;
    /// <c>-pipe &lt;name&gt;</c>; <c>-css</c>; <c>-panel</c>, which needs <c>-pipe</c>, opens no window, streams the page
    /// to the editor through the pipe as frames of pixels, and passes the editor's input to the page;
    /// <c>-size &lt;w&gt;x&lt;h&gt;</c>, 480x640 by default; and <c>-hidden</c>, <c>-software</c>,
    /// <c>-bench &lt;json&gt;</c> and <c>-nochecker</c>, as under <c>Dev.Run</c>. <c>-panel</c> makes the host ignore
    /// <c>-hidden</c> and <c>-software</c>.
    /// </remarks>
    /// <returns>
    /// 0 when the window closes, 3 when an edit needs a restart (<c>Dev.RestartExitCode</c>), and 2
    /// (<c>Dev.StartFailedExitCode</c>) when the arguments are invalid, the pipe cannot be created, the host cannot read
    /// the project or load its assembly, or the host fails as it starts or runs. The reason is printed to the standard
    /// error, with the flags after it when an argument is invalid.
    /// </returns>
    static member Preview(argv: string array) : int =
        // The editor reads the host's output as UTF-8, whatever the console's code page is.
        try
            Console.OutputEncoding <- Text.UTF8Encoding false
        with _ ->
            ()

        let refuse (reason: string) (usage: bool) =
            eprintfn "[hmr] %s" reason

            if usage then
                eprintfn "[hmr] %s" PreviewMode.usage

            PreviewMode.StartFailedExitCode

        match PreviewMode.parse argv with
        | Error reason -> refuse reason true
        | Ok args ->
            // An exception's trace goes to the log, before the reason.
            let failed (what: string) (e: exn) =
                Console.WriteLine $"[hmr] {what}: {e}"
                refuse $"{what}: {PreviewMode.messageOf e}" false

            match
                (try
                    Ok (DevHost (argv, PreviewMode.title "", args.Width, args.Height, DevMode.Preview args))
                 with e ->
                     Error e)
            with
            | Error (:? InvalidOperationException as e) -> refuse e.Message false
            | Error e -> failed "the host failed to start" e
            | Ok host ->
                try
                    host.Run ()
                with e ->
                    failed "the host failed" e

/// <summary>Constants of <c>Dev</c>.</summary>
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module Dev =
    /// <summary>The exit code of a preview host that needs a restart to apply an edit.</summary>
    [<Literal>]
    let RestartExitCode = PreviewMode.RestartExitCode

    /// <summary>
    /// The exit code of a preview host whose arguments are invalid, or that cannot start or go on. The reason is the
    /// last line of its standard error, or the line before the flags when an argument is invalid.
    /// </summary>
    [<Literal>]
    let StartFailedExitCode = PreviewMode.StartFailedExitCode
