/// The preview host's pipe, driven as the editor extension drives it: the harness starts with `-pipe`, and the tests
/// talk to it through a `NamedPipeClientStream`.
module Ranvier.View.WebCore.Hmr.Tests.PreviewPipeTests

open System
open System.Collections.Concurrent
open System.IO
open System.IO.Pipes
open System.Text.Json
open System.Threading
open Expecto
open Ranvier.View.Preview
open Ranvier.View.WebCore.Hmr

[<Literal>]
let private Counter = "PreviewLib.Counter.counter"

[<Literal>]
let private Pair = "PreviewLib.Later.pair"

[<Literal>]
let private Waiting = "waiting for the project to reload"

/// A pipe name as the extension makes one.
let private pipeName () =
    "ranvier-preview-"
    + Guid.NewGuid().ToString("N").Substring(0, 16)

let private text (message: JsonElement) (name: string) =
    match message.TryGetProperty name with
    | true, value when value.ValueKind = JsonValueKind.String -> value.GetString ()
    | _ -> null

let private isA (t: string) (message: JsonElement) =
    text message "t" = t

/// The JSON text of the knob at `path` in a `knobs` message.
let private knobValue (message: JsonElement) (path: string) =
    match message.TryGetProperty "items" with
    | true, items when items.ValueKind = JsonValueKind.Array ->
        items.EnumerateArray ()
        |> Seq.tryFind (fun item -> text item "path" = path)
        |> Option.map (fun item -> text item "value")
    | _ -> None

let private strings (message: JsonElement) (name: string) =
    match message.TryGetProperty name with
    | true, items when items.ValueKind = JsonValueKind.Array -> [ for item in items.EnumerateArray () -> item.GetString () ]
    | _ -> []

/// The extension's end of the pipe: it sends JSON messages and collects the host's, in order.
type private Editor(name: string) =
    let stream =
        new NamedPipeClientStream (
            ".",
            name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous
            ||| PipeOptions.CurrentUserOnly
        )

    let received = new BlockingCollection<JsonElement> ()
    let seen = ResizeArray<string>()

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
                                    received.Add (document.RootElement.Clone ())
                                | Protocol.Binary _ -> ()

                            count <- stream.Read (buffer, 0, buffer.Length)
                    with _ ->
                        ()
                finally
                    received.CompleteAdding ()),
            IsBackground = true,
            Name = "editor-reader"
        )

    do reader.Start ()

    /// Sends a JSON message.
    member _.Send(message: string) =
        let bytes = Protocol.Frame.encode (Protocol.Json message)
        stream.Write (bytes, 0, bytes.Length)
        stream.Flush ()

    /// The first message for each of `wanted`, in any order, passing over the others, within `seconds`.
    member _.All (seconds: float) (wanted: (string * (JsonElement -> bool)) list) : JsonElement list =
        let deadline = DateTime.UtcNow.AddSeconds seconds
        let found: JsonElement option array = Array.create wanted.Length None
        let mutable ended = false

        while Array.contains None found && not ended do
            let left = int (max 0.0 (deadline - DateTime.UtcNow).TotalMilliseconds)
            let mutable message = Unchecked.defaultof<JsonElement>

            if left > 0 && received.TryTake (&message, left) then
                seen.Add (message.GetRawText ())

                match
                    wanted
                    |> List.indexed
                    |> List.tryFind (fun (i, (_, matches)) -> found[i].IsNone && matches message)
                with
                | Some (i, _) -> found[i] <- Some message
                | None -> ()
            else
                ended <- true

        if Array.contains None found then
            let missing =
                wanted
                |> List.indexed
                |> List.filter (fun (i, _) -> found[i].IsNone)
                |> List.map (fun (_, (what, _)) -> what)

            let why =
                if received.IsCompleted then
                    "the pipe closed"
                else
                    $"{seconds} s passed"

            failwith
                $"""{String.Join (", ", missing)}: not received; {why}. Received so far:{Environment.NewLine}{String.Join (Environment.NewLine, seen)}"""

        found |> Array.map Option.get |> List.ofArray

    /// The next message that `matches`, passing over the others, within `seconds`.
    member this.Next (what: string) (seconds: float) (matches: JsonElement -> bool) : JsonElement =
        this.All seconds [ what, matches ] |> List.head

    /// The JSON text of every message taken so far, in order.
    member _.Seen = List.ofSeq seen

    /// The messages left until the host closes the pipe, which it must do within `seconds`.
    member _.Rest(seconds: float) : JsonElement list =
        let deadline = DateTime.UtcNow.AddSeconds seconds
        let rest = ResizeArray<JsonElement>()
        let mutable ended = false

        while not ended do
            let left = int (max 0.0 (deadline - DateTime.UtcNow).TotalMilliseconds)
            let mutable message = Unchecked.defaultof<JsonElement>

            if left > 0 && received.TryTake (&message, left) then
                seen.Add (message.GetRawText ())
                rest.Add message
            else
                ended <- true

        if not received.IsCompleted then
            failwith $"The pipe is still open {seconds} s later."

        List.ofSeq rest

    interface IDisposable with
        member _.Dispose() =
            stream.Dispose ()

/// Starts the harness on `previewed` with `key` open, a new pipe, the arguments `extra` and the variables
/// `env scratch`, once `prepare scratch` has run, connects to it, and runs `body`. The host is killed when it still runs
/// afterwards; a failure carries the host's log, and keeps the scratch copy.
let private withHostOf
    (previewed: Host.Previewed)
    (extra: string list)
    (env: string -> (string * string) list)
    (prepare: string -> unit)
    (key: string)
    (body: Host.Running -> Editor -> unit)
    =
    let name = pipeName ()
    let host = Host.startPreviewOf previewed extra env prepare key name
    let mutable passed = false

    try
        try
            use editor = new Editor (name)
            body host editor
            passed <- true

            // RANVIER_HMR_TEST_LOG=1 prints the messages and the host's log of a passing run.
            if Environment.GetEnvironmentVariable "RANVIER_HMR_TEST_LOG" = "1" then
                Console.WriteLine (String.Join (Environment.NewLine, editor.Seen))
                Console.WriteLine host.Log
        with e ->
            failwith $"{e.Message}{Environment.NewLine}Host log:{Environment.NewLine}{host.Log}{Environment.NewLine}Scratch copy: {host.Scratch}"
    finally
        Host.stop passed host

/// Starts the harness on the library with `key` open, a new pipe, the arguments `extra` and the variables `env scratch`,
/// once `prepare scratch` has run, connects to it, and runs `body`, as `withHostOf` does.
let private withHostUsing
    (extra: string list)
    (env: string -> (string * string) list)
    (prepare: string -> unit)
    (key: string)
    (body: Host.Running -> Editor -> unit)
    =
    withHostOf Host.previewLib extra env prepare key body

/// Starts the harness with `key` open and a new pipe, connects to it, and runs `body`. The host is killed when it still
/// runs afterwards; a failure carries the host's log, and keeps the scratch copy.
let private withHost (key: string) (body: Host.Running -> Editor -> unit) =
    withHostUsing [] (fun _ -> []) ignore key body

/// A client of the pipe `name` that never reads what the host sends.
let private silentClient (name: string) =
    let stream =
        new NamedPipeClientStream (
            ".",
            name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous
            ||| PipeOptions.CurrentUserOnly
        )

    stream.Connect 30000
    stream

let private write (stream: Stream) (message: string) =
    let bytes = Protocol.Frame.encode (Protocol.Json message)
    stream.Write (bytes, 0, bytes.Length)
    stream.Flush ()

/// Starts the harness with `key` open and a new pipe, connects a client that never reads, and runs `body`. The host is
/// killed when it still runs afterwards; a failure carries the host's log, and keeps the scratch copy.
let private withSilentClient (key: string) (body: Host.Running -> Stream -> unit) =
    let host = Host.startPreview key (pipeName ())
    let mutable passed = false

    try
        try
            use client = silentClient host.Pipe
            body host client
            passed <- true
        with e ->
            failwith $"{e.Message}{Environment.NewLine}Host log:{Environment.NewLine}{host.Log}{Environment.NewLine}Scratch copy: {host.Scratch}"
    finally
        Host.stop passed host

/// Waits until the host's log holds `text`.
let private logged (host: Host.Running) (text: string) (seconds: float) =
    let waited = Diagnostics.Stopwatch.StartNew ()

    while not (host.Log.Contains text) do
        if waited.Elapsed.TotalSeconds > seconds then
            failwith $"The host's log has no '{text}' after {seconds} s."

        Thread.Sleep 50

/// Replaces each `find` with its `replace` in the file `file` of the folder `dir`, in the file's own line endings, and
/// saves the file once.
let private edit (dir: string) (file: string) (replacements: (string * string) list) =
    let path = Path.Combine (dir, file)
    let current = File.ReadAllText path

    let fit (s: string) =
        if current.Contains "\r\n" then
            s.Replace("\r\n", "\n").Replace("\n", "\r\n")
        else
            s

    let next =
        (current, replacements)
        ||> List.fold (fun text (find, replace) ->
            if not (text.Contains (fit find)) then
                failwith $"'{find}' is not in {file}"

            text.Replace (fit find, fit replace))

    File.WriteAllText (path, next)

/// Fails unless the host exits with `code` within `seconds`.
let private exits (host: Host.Running) (code: int) (seconds: float) =
    let waited = Diagnostics.Stopwatch.StartNew ()

    if not (host.Process.WaitForExit (TimeSpan.FromSeconds seconds)) then
        failwith $"The host still runs {seconds} s later."

    if Environment.GetEnvironmentVariable "RANVIER_HMR_TEST_LOG" = "1" then
        Console.WriteLine $"the host exited with {host.Process.ExitCode} after {waited.Elapsed.TotalMilliseconds:F0} ms"

    Expect.equal host.Process.ExitCode code "the host's exit code"

/// The next status message, of any state.
let private nextStatus (editor: Editor) (what: string) =
    editor.Next what 60.0 (isA "status")

/// The first knobs of the component `key`, once the status that ends the host's warm-up and the status of `-open`
/// have come too. Edits wait for the first of the two: the host does not reload an edit saved during its warm-up.
let private started (editor: Editor) (key: string) : JsonElement =
    match
        editor.All
            90.0
            [
                $"the knobs of {key}", (fun m -> isA "knobs" m && text m "key" = key)
                "the first status", isA "status"
                "the status of -open", isA "status"
            ]
    with
    | [ knobs; ready; opened ] ->
        Expect.equal (text ready "state") "ready" $"the first status: {ready.GetRawText ()}"
        Expect.equal (text opened "state") "applied" $"the status of -open: {opened.GetRawText ()}"
        Expect.stringStarts (text opened "detail") $"open: opened {key}" "the status of -open names the key"
        knobs
    | _ -> failwith "All gives one message for each wanted message"

let private expectState (state: string) (status: JsonElement) =
    Expect.equal (text status "state") state $"the state of {status.GetRawText ()}"

/// Fails unless one of the status's diagnostics starts with the full path `file` and a position.
let private expectDiagnostic (file: string) (status: JsonElement) =
    let diagnostics = strings status "diagnostics"

    Expect.isTrue
        (diagnostics
         |> List.exists (fun d -> d.StartsWith (file + "(")))
        $"a diagnostic of {file}: {String.Join (Environment.NewLine, diagnostics)}"

let private detail (status: JsonElement) =
    text status "detail"

[<Literal>]
let private Swatch = "PreviewStyled.Swatch.swatch"

/// The note of a preview with `-css` whose Ranvier.Css.View keeps no log of the classes it applies.
[<Literal>]
let private StylesNote =
    "styles: this project's Ranvier.Css.View does not report its styles to the preview; update Ranvier.Css.View to see them"

/// Whether a status's detail carries the note on the styles.
let private hasNote (status: JsonElement) =
    match detail status with
    | null -> false
    | text -> text.Contains StylesNote

[<Tests>]
let tests =
    testSequenced
    <| testList
        "PreviewPipe"
        [
            testCase "the pipe greets each client first, passes its messages on in order, and serves the next client after a disconnect"
            <| fun () ->
                let name = pipeName ()
                let received = new BlockingCollection<string> ()
                let greeted = ref 0

                use server =
                    new PreviewPipe (
                        name,
                        (fun () ->
                            greeted.Value <- greeted.Value + 1
                            [ Protocol.Json $$"""{"t":"hello","client":{{greeted.Value}}}""" ]),
                        (fun frame ->
                            match frame with
                            | Protocol.Json json -> received.Add json
                            | Protocol.Binary _ -> ())
                    )

                for client in 1..2 do
                    use editor = new Editor (name)
                    let hello = editor.Next "the greeting" 10.0 (fun _ -> true)
                    Expect.equal (text hello "t") "hello" "the greeting comes first"
                    Expect.equal (hello.GetProperty("client").GetInt32()) client "each client is greeted"
                    Expect.isTrue server.Connected "a client is connected"

                    editor.Send $$"""{"t":"set","client":{{client}},"order":1}"""
                    editor.Send $$"""{"t":"set","client":{{client}},"order":2}"""

                    for order in 1..2 do
                        let mutable json = null
                        Expect.isTrue (received.TryTake (&json, 10000)) "the host receives the editor's message"
                        Expect.stringContains json $"\"client\":{client},\"order\":{order}" "the messages in order"

                    server.Send (Protocol.Json $$"""{"t":"knob","client":{{client}}}""")

                    let knob = editor.Next "the host's message" 10.0 (isA "knob")
                    Expect.equal (knob.GetProperty("client").GetInt32()) client "the message reaches the client"

            testCase "the editor connects, sets a knob, sees an edit applied and an error failed, and closes the host"
            <| fun () ->
                withHost Counter (fun host editor ->
                    let hello = editor.Next "the first message" 30.0 (fun _ -> true)
                    Expect.equal (text hello "t") "hello" "the first message is hello"
                    Expect.equal (text hello "protocol") "1.1" "the protocol version"
                    Expect.equal (text hello "surface") "window" "the surface"
                    Expect.equal (hello.GetProperty("pid").GetInt32()) host.Process.Id "the host's process id"
                    Expect.equal (text hello "project") (Path.Combine (host.Lib, "PreviewLib.fsproj")) "the project"
                    Expect.isFalse (String.IsNullOrEmpty (text hello "ranvierView")) "the Ranvier.View version"

                    let knobs = started editor Counter
                    Expect.equal (knobValue knobs "count") (Some "0") "count starts at 0"

                    editor.Send """{"t":"set","path":"count","value":"5"}"""

                    editor.Next "count 5" 30.0 (fun m ->
                        (isA "knob" m
                         && text m "path" = "count"
                         && text m "value" = "5")
                        || (isA "knobs" m && knobValue m "count" = Some "5"))
                    |> ignore

                    edit host.Lib "Counter.fs" [ "{ \"+\" }", "{ \"Add\" }" ]
                    let applied = nextStatus editor "the status of a template edit"
                    expectState "applied" applied
                    Expect.isGreaterThan (applied.GetProperty("ms").GetDouble()) 0.0 "the reload's time"

                    edit host.Lib "Counter.fs" [ "string p.Count.Value", "string p.Count.Valuez" ]
                    let failed = nextStatus editor "the status of an edit that does not compile"
                    expectState "failed" failed
                    expectDiagnostic (Path.Combine (host.Lib, "Counter.fs")) failed

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "an edit that needs a restart sends restarting, and the host exits with 3"
            <| fun () ->
                withHost "PreviewLib.Secret.secret" (fun host editor ->
                    started editor "PreviewLib.Secret.secret"
                    |> ignore

                    edit host.Lib "Secret.fs" [ "\"Secret: \"", "\"Secret - \"" ]
                    let restarting = nextStatus editor "the status of an edit FSI cannot evaluate"
                    expectState "restarting" restarting
                    Expect.stringContains (text restarting "detail") "private or internal" "the reason"
                    exits host 3 10.0)

            testCase "the editor's requests: a set that waits, reset, restore, open, and a setup that throws"
            <| fun () ->
                withHost Pair (fun host editor ->
                    let knobs = started editor Pair
                    Expect.equal (knobValue knobs "left.label") (Some "\"\"") "left.label starts empty"

                    // A knob set while a structural change waits for the props file.
                    edit
                        host.Props
                        "PreviewLib.Later.pair.fs"
                        [
                            "Label = p.Value(\"right.label\", Knob.string, \"\") } }",
                            "Label = p.Value(\"right.label\", Knob.string, \"\") }\n              Note = p.Value(\"note\", Knob.string, \"\") }"
                        ]

                    let ahead = nextStatus editor "the status of a props file ahead of its type"
                    expectState "waiting" ahead
                    Expect.equal (text ahead "detail") Waiting "the waiting detail"

                    edit
                        host.Lib
                        "Counter.fs"
                        [
                            "span (span.id \"label\") {", "span (span.id \"extra\") { \"extra\" }\n            span (span.id \"label\") {"
                        ]

                    let held = nextStatus editor "the status of a child edit while the props file fails"
                    expectState "failed" held
                    expectDiagnostic (Path.Combine (host.Props, "PreviewLib.Later.pair.fs")) held

                    edit
                        host.Lib
                        "Counter.fs"
                        [
                            "type CounterProps = { Count: Signal<int>; Label: string }",
                            "type CounterProps =\n    { Count: Signal<int>; Label: string }\n\n    member p.Caption = p.Label"
                        ]

                    expectState "failed" (nextStatus editor "the status of a props-type edit while the props file fails")

                    editor.Send """{"t":"set","path":"left.label","value":"\"Z\""}"""
                    // The value is stored, and the props file still fails: the status stays failed, with its errors.
                    let stored = nextStatus editor "the status of a knob set while a remount waits"
                    expectState "failed" stored
                    expectDiagnostic (Path.Combine (host.Props, "PreviewLib.Later.pair.fs")) stored
                    Expect.stringContains (detail stored) "set left.label" "the knob"

                    edit
                        host.Lib
                        "Later.fs"
                        [
                            "        Right: CounterProps\n", "        Right: CounterProps\n        Note: string\n"
                        ]
                    // The knobs go out with the frame that applies the reload, before the frame that publishes its status.
                    match
                        editor.All
                            60.0
                            [
                                "the status of the edit that adds the field", isA "status"
                                "the stored label",
                                (fun m ->
                                    isA "knobs" m
                                    && knobValue m "left.label" = Some "\"Z\"")
                            ]
                    with
                    | status :: _ -> expectState "applied" status
                    | [] -> ()

                    // Reset drops the values, signals included.
                    editor.Send """{"t":"set","path":"left.count","value":"3"}"""

                    editor.Next "left.count 3" 30.0 (fun m ->
                        isA "knobs" m
                        && knobValue m "left.count" = Some "3")
                    |> ignore

                    editor.Send """{"t":"reset"}"""

                    editor.Next "the knobs after a reset" 30.0 (fun m ->
                        isA "knobs" m
                        && knobValue m "left.count" = Some "0"
                        && knobValue m "left.label" = Some "\"\"")
                    |> ignore

                    // Restore applies to the open key, and a restore for another key is ignored.
                    editor.Send
                        $$"""{"t":"restore","key":"{{Pair}}","values":[{"path":"left.label","value":"\"R\""},{"path":"left.count","value":"4"}]}"""

                    editor.Next "the restored knobs" 30.0 (fun m ->
                        isA "knobs" m
                        && knobValue m "left.label" = Some "\"R\""
                        && knobValue m "left.count" = Some "4")
                    |> ignore

                    editor.Send $$"""{"t":"restore","key":"{{Counter}}","values":[{"path":"left.label","value":"\"X\""}]}"""
                    editor.Send """{"t":"set","path":"left.count","value":"6"}"""

                    let after =
                        editor.Next "left.count 6" 30.0 (fun m ->
                            isA "knobs" m
                            && knobValue m "left.count" = Some "6")

                    Expect.equal (knobValue after "left.label") (Some "\"R\"") "a restore for another key leaves the knobs"

                    // Open switches the component, and its knobs follow.
                    editor.Send (
                        JsonSerializer.Serialize
                            {|
                                t = "open"
                                key = Counter
                                file = Path.Combine (host.Props, "PreviewLib.Counter.counter.fs")
                            |}
                    )

                    match
                        editor.All
                            60.0
                            [
                                "the status of the open", isA "status"
                                "the counter's knobs", (fun m -> isA "knobs" m && text m "key" = Counter)
                            ]
                    with
                    | opened :: _ ->
                        expectState "applied" opened
                        Expect.stringStarts (detail opened) $"open: opened {Counter}" "the status names the key"
                    | [] -> ()

                    // A setup that throws on mount is a fault, and the reload fails.
                    edit
                        host.Lib
                        "Counter.fs"
                        [
                            "(fun _ (props: CounterProps) -> props)", "(fun _ (_: CounterProps) -> failwith \"setup broke\")"
                            "span (span.id \"label\") {", "span (span.id \"extra2\") { \"extra2\" }\n            span (span.id \"label\") {"
                        ]

                    let fault =
                        editor.Next "a fault or a status" 60.0 (fun m -> isA "fault" m || isA "status" m)

                    Expect.equal (text fault "t") "fault" $"a fault comes first: {fault.GetRawText ()}"
                    Expect.stringContains (text fault "message") "setup broke" "the fault's text"
                    let broke = nextStatus editor "the status of a setup that throws"
                    expectState "failed" broke
                    Expect.stringContains (detail broke) "setup broke" "the exception's message"
                    Expect.isFalse ((detail broke).Contains "   at ") $"no stack trace in the detail: {detail broke}"
                    Expect.isFalse ((detail broke).Contains(char 10)) $"one line: {detail broke}"

                    editor.Send """{"t":"resize","width":400,"height":300,"scale":1}"""
                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "an open evaluates the props file it names, says so in an applied status, and refuses another file"
            <| fun () ->
                // A second props file of the counter, whose label knob is at the path "title".
                let prepare (scratch: string) =
                    let props = Path.Combine (scratch, "props")
                    let text = File.ReadAllText (Path.Combine (props, "PreviewLib.Counter.counter.fs"))

                    let named =
                        text
                            .Replace("module RanvierPreview.PreviewLib_Counter_counter", "module RanvierPreview.Named")
                            .Replace("p.Value(\"label\", Knob.string, \"\")", "p.Value(\"title\", Knob.string, \"Named\")")

                    File.WriteAllText (Path.Combine (props, "Named.fs"), named)

                withHostUsing [] (fun _ -> []) prepare Counter (fun host editor ->
                    let knobs = started editor Counter
                    Expect.equal (knobValue knobs "label") (Some "\"\"") "the counter's own props file"

                    let openFrom (file: string) =
                        editor.Send (
                            JsonSerializer.Serialize
                                {|
                                    t = "open"
                                    key = Counter
                                    file = file
                                |}
                        )

                    let expectOpened (knob: string) (value: string) =
                        match
                            editor.All
                                60.0
                                [
                                    "the status of the open", isA "status"
                                    $"the knob {knob}", (fun m -> isA "knobs" m && knobValue m knob = Some value)
                                ]
                        with
                        | status :: _ ->
                            expectState "applied" status
                            Expect.stringContains (detail status) $"opened {Counter}" "the status names the key"
                        | [] -> ()

                    openFrom (Path.Combine (host.Props, "Named.fs"))
                    expectOpened "title" "\"Named\""
                    // The open is a report of the reload worker, published in the order of its reloads.
                    logged host "Named.fs: open | detect" 10.0

                    openFrom (Path.Combine (host.Props, "PreviewLib.Counter.counter.fs"))
                    expectOpened "label" "\"\""

                    openFrom (Path.Combine (host.Lib, "Counter.fs"))
                    let refused = nextStatus editor "the status of an open from a source file"
                    expectState "failed" refused
                    Expect.stringContains (detail refused) "is not a props file" "the reason"

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "clients that connect and close at once leave the pipe serving the next client"
            <| fun () ->
                let name = pipeName ()

                use server =
                    new PreviewPipe (name, (fun () -> [ Protocol.Json """{"t":"hello"}""" ]), ignore)

                for _ in 1..10 do
                    use quick = silentClient name
                    ()

                use editor = new Editor (name)
                let hello = editor.Next "the greeting" 10.0 (fun _ -> true)
                Expect.equal (text hello "t") "hello" "the next client is greeted"

            testCase "a client that sends a frame the protocol refuses, and never reads, is dropped for the next client"
            <| fun () ->
                let name = pipeName ()

                use server =
                    new PreviewPipe (name, (fun () -> [ Protocol.Json """{"t":"hello"}""" ]), ignore)

                use refused = silentClient name
                // A header with no payload and the unknown kind 9.
                refused.Write ([| 0uy; 0uy; 0uy; 0uy; 9uy |], 0, 5)
                refused.Flush ()

                use editor = new Editor (name)
                let hello = editor.Next "the greeting" 10.0 (fun _ -> true)
                Expect.equal (text hello "t") "hello" "the next client is greeted"

            testCase "a pipe that cannot be created again for a while keeps serving, and logs the failures once"
            <| fun () ->
                let name = pipeName ()
                let created = ref 0

                // The constructor's stream comes first. The next three attempts fail, as Windows fails the creation
                // while the last instance of a one-instance pipe is still open.
                let serverOf (pipe: string) =
                    created.Value <- created.Value + 1

                    if created.Value >= 2 && created.Value <= 4 then
                        raise (UnauthorizedAccessException $"Access to the path '{pipe}' is denied.")

                    new NamedPipeServerStream (
                        pipe,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.CurrentUserOnly
                        ||| PipeOptions.Asynchronous
                    )

                let output = new StringWriter ()
                let console = Console.Out
                Console.SetOut output

                try
                    use server =
                        new PreviewPipe (name, (fun () -> [ Protocol.Json """{"t":"hello"}""" ]), ignore, serverOf)

                    for client in 1..2 do
                        use editor = new Editor (name)
                        let hello = editor.Next $"the greeting of client {client}" 10.0 (fun _ -> true)
                        Expect.equal (text hello "t") "hello" "each client is greeted"
                finally
                    Console.SetOut console

                let lines (phrase: string) =
                    output.ToString().Split '\n'
                    |> Array.filter (fun line -> line.Contains phrase)
                    |> Array.length

                Expect.equal (lines "waits to be created again") 1 $"one line for the failures:{Environment.NewLine}{output}"
                Expect.equal (lines "created again after 3 failed attempts") 1 $"one line for the recovery:{Environment.NewLine}{output}"

            testCase "a client that never reads leaves the host to exit with 0 on close"
            <| fun () ->
                withSilentClient Counter (fun host client ->
                    logged host "ready for edits" 90.0
                    write client """{"t":"close"}"""
                    exits host 0 10.0)

            testCase "saves into the props folder while the host closes leave its exit code 0"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore

                    // Each save arms the host's 10 ms reload timer, so one fires while the host shuts down. The text stays the
                    // same: the saves reload nothing.
                    let board = Path.Combine (host.Props, "PreviewLib.Members.Board.fs")
                    let text = File.ReadAllText board
                    use saving = new CancellationTokenSource ()

                    let saver =
                        Tasks.Task.Run (fun () ->
                            while not saving.IsCancellationRequested do
                                try
                                    File.WriteAllText (board, text)
                                with :? IOException ->
                                    ()

                                Thread.Sleep 20)

                    try
                        Thread.Sleep 200
                        editor.Send """{"t":"close"}"""
                        exits host 0 30.0
                    finally
                        saving.Cancel ()
                        saver.Wait ())

            testCase "a client that never reads leaves the host to exit with 3 on a restart"
            <| fun () ->
                withSilentClient "PreviewLib.Secret.secret" (fun host _ ->
                    logged host "ready for edits" 90.0
                    edit host.Lib "Secret.fs" [ "\"Secret: \"", "\"Secret - \"" ]
                    exits host 3 15.0)

            testCase "a refused open is one failed status with its props file's errors, and a reconnect gets it"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore

                    edit host.Props "PreviewLib.Members.Board.fs" [ "Title = p.Value(", "Titl = p.Value(" ]
                    expectState "applied" (nextStatus editor "the status of another component's props file")

                    editor.Send """{"t":"open","key":"PreviewLib.Members.Board"}"""
                    let refused = nextStatus editor "the status of the refused open"
                    expectState "failed" refused
                    expectDiagnostic (Path.Combine (host.Props, "PreviewLib.Members.Board.fs")) refused
                    Expect.stringContains (detail refused) "PreviewLib.Members.Board.fs failed" "the props file"
                    Expect.stringContains (detail refused) $"{Counter} stays mounted" "what stays"

                    (editor :> IDisposable).Dispose()
                    use again = new Editor (host.Pipe)

                    let greeting =
                        [
                            for n in 1..3 -> again.Next $"message {n} of the greeting" 30.0 (fun _ -> true)
                        ]

                    Expect.equal (greeting |> List.map (fun m -> text m "t")) [ "hello"; "status"; "status" ] "the greeting"
                    expectState "ready" greeting[1]
                    Expect.equal (greeting[2].GetRawText()) (refused.GetRawText ()) "the latest status, after ready"

                    again.Send """{"t":"close"}"""

                    let after =
                        again.Rest 10.0
                        |> List.filter (isA "status")
                        |> List.map (fun m -> m.GetRawText ())

                    Expect.isEmpty after "no status after the refused open's"
                    exits host 0 5.0)

            testCase "with -css and no Ranvier.Css.View, the note on the styles comes once, after the status of -open"
            <| fun () ->
                // The harness of `preview/lib` holds no Ranvier.Css.View.
                withHostUsing [ "-css" ] (fun _ -> []) ignore Counter (fun host editor ->
                    started editor Counter |> ignore

                    let noted =
                        editor.Next "the note on the styles" 60.0 (fun m -> isA "status" m && hasNote m)

                    expectState "applied" noted
                    Expect.stringStarts (detail noted) $"open: opened {Counter}" "the note repeats the status of -open"
                    Expect.stringEnds (detail noted) $"; {StylesNote}" "the note after the detail"
                    logged host "styles: Ranvier.Css.View did not load" 10.0

                    edit
                        host.Props
                        "PreviewLib.Counter.counter.fs"
                        [
                            "(fun p ->\n", "(fun p ->\n        p.Stylesheet(\"Broken.sheet\", fun () -> failwith \"sheet broke\")\n\n"
                        ]

                    let reloaded =
                        nextStatus editor "the status of the props file that registers a stylesheet that throws"

                    expectState "applied" reloaded
                    Expect.stringContains (detail reloaded) "stylesheet Broken.sheet: sheet broke" "the stylesheet's failure"

                    // The knob's run fails the same way, which the last status already says: no status follows it.
                    editor.Send """{"t":"set","path":"label","value":"\"Taps\""}"""
                    edit host.Lib "Counter.fs" [ "{ \"+\" }", "{ \"Add\" }" ]
                    let applied = nextStatus editor "the status after the knob and a template edit"
                    expectState "applied" applied
                    Expect.stringStarts (detail applied) "patch: " "the template edit's status comes next"
                    Expect.stringContains (detail applied) "stylesheet Broken.sheet: sheet broke" "the stylesheet's failure"

                    editor.Send """{"t":"close"}"""
                    editor.Rest 10.0 |> ignore
                    exits host 0 5.0

                    let notes =
                        editor.Seen
                        |> List.filter (fun raw ->
                            use message = JsonDocument.Parse raw

                            isA "status" message.RootElement
                            && hasNote message.RootElement)

                    Expect.equal notes.Length 1 $"one status with the note: {String.Join (Environment.NewLine, notes)}")

            testCase "with -css, a reload's new class is on the page before its status goes, and a reload without one leaves it"
            <| fun () ->
                withHostOf Host.previewStyled [ "-css" ] (fun _ -> []) ignore Swatch (fun host editor ->
                    started editor Swatch |> ignore
                    logged host "styles: 1 class, 1 added" 10.0

                    edit host.Lib "Swatch.fs" [ "rgb(47, 111, 223)", "rgb(217, 72, 15)" ]
                    let coloured = nextStatus editor "the status of the edit of the fill's colour"
                    expectState "applied" coloured
                    Expect.stringContains (detail coloured) "changed fill:Value" "the edit of the fill"

                    edit host.Lib "Swatch.fs" [ "{ \"Plain\" }", "{ \"Plainer\" }" ]
                    expectState "applied" (nextStatus editor "the status of a template edit")

                    editor.Send """{"t":"close"}"""
                    editor.Rest 10.0 |> ignore
                    exits host 0 5.0
                    // The rest of the log, which the host wrote before it exited.
                    host.Process.WaitForExit ()

                    let lines =
                        host.Log.Split ([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                        |> List.ofArray

                    Expect.equal
                        (lines
                         |> List.filter (fun line -> line.StartsWith "[hmr] styles: "))
                        [ "[hmr] styles: 1 class, 1 added"; "[hmr] styles: 2 classes, 1 added" ]
                        "the element changes for the first class and for the colour edit's class alone"

                    let at (text: string) =
                        lines
                        |> List.findIndex (fun line -> line.Contains text)

                    Expect.isLessThan (at "styles: 2 classes") (at "fine Swatch.fs:") "the new class goes on the page before the status"
                    Expect.isFalse (host.Log.Contains StylesNote) "no note: the harness holds a Ranvier.Css.View")

            testCase "with -css and a Ranvier.Css.View whose log cannot be read, the note comes once and the preview goes on"
            <| fun () ->
                // The stand-in's `count` throws: its assembly loads, and its log does not read.
                let env (_: string) =
                    [ "RANVIER_CSS_VIEW_STUB_COUNT_THROWS", "1" ]

                withHostOf Host.previewStyled [ "-css" ] env ignore Swatch (fun host editor ->
                    started editor Swatch |> ignore

                    let noted =
                        editor.Next "the note on the styles" 60.0 (fun m -> isA "status" m && hasNote m)

                    expectState "applied" noted
                    logged host "styles: Ranvier.Css.View's log could not be read" 10.0

                    edit host.Lib "Swatch.fs" [ "{ \"Plain\" }", "{ \"Plainer\" }" ]
                    expectState "applied" (nextStatus editor "the status of a template edit")

                    editor.Send """{"t":"close"}"""
                    editor.Rest 10.0 |> ignore
                    exits host 0 5.0

                    let notes =
                        editor.Seen
                        |> List.filter (fun raw ->
                            use message = JsonDocument.Parse raw

                            isA "status" message.RootElement
                            && hasNote message.RootElement)

                    Expect.equal notes.Length 1 $"one status with the note: {String.Join (Environment.NewLine, notes)}")

            testCase "with -css, a class whose rules fail to render is noted, and the class beside it reaches the page"
            <| fun () ->
                withHostOf Host.previewStyled [ "-css" ] (fun _ -> []) ignore Swatch (fun host editor ->
                    started editor Swatch |> ignore
                    logged host "styles: 1 class, 1 added" 10.0

                    // One edit brings two classes: the fill's new colour, and the caption's class that does not render.
                    edit
                        host.Lib
                        "Swatch.fs"
                        [
                            "rgb(47, 111, 223)", "rgb(217, 72, 15)"
                            "span (span.id \"caption\")",
                            "span (span.id \"caption\", CssView.className (Style.create [ \"x-render-throws\", \"1\" ]))"
                        ]

                    // The edit's own status carries the note: a note before it would be replaced by it in the editor.
                    let noted = nextStatus editor "the status of the edit"
                    expectState "applied" noted

                    Expect.stringContains
                        (detail noted)
                        "did not render: the stand-in does not render x-render-throws"
                        "the render's failure, in the edit's status"

                    logged host "styles: 2 classes, 1 added" 10.0

                    edit host.Lib "Swatch.fs" [ "{ \"Plain\" }", "{ \"Plainer\" }" ]
                    expectState "applied" (nextStatus editor "the status of a template edit after it")

                    editor.Send """{"t":"close"}"""
                    editor.Rest 10.0 |> ignore
                    exits host 0 5.0)
        ]

[<Literal>]
let private Framed = "PreviewLib.Cards.framed"

[<Literal>]
let private Board = "PreviewLib.Members.Board"

[<Literal>]
let private Card = "PreviewLib.Cards.card"

/// The next status whose state is `state`, passing over the others.
let private nextOf (editor: Editor) (state: string) (what: string) =
    editor.Next what 60.0 (fun m -> isA "status" m && text m "state" = state)

/// Copies the files of the folder `from` into the folder `into`, which it creates.
let private copyFolder (from: string) (into: string) =
    Directory.CreateDirectory into |> ignore

    for file in Directory.GetFiles from do
        File.Copy (file, Path.Combine (into, Path.GetFileName file))

/// Saves the counter's props file with the label "P" and, in the same batch, `Counter.fs` with an error, expects the
/// batch to fail with `failed` in one report (whose log line holds `refused`), then undoes the error, and expects the
/// props file's label in the knobs, without another save of the props file.
let private expectDeferred (host: Host.Running) (editor: Editor) (refused: string) =
    let counter = Path.Combine (host.Lib, "Counter.fs")
    let original = File.ReadAllText counter
    edit host.Props "PreviewLib.Counter.counter.fs" [ "Knob.string, \"\")", "Knob.string, \"P\")" ]

    edit
        host.Lib
        "Counter.fs"
        [
            "type CounterProps = { Count: Signal<int>; Label: string }",
            "let private wrong: int = \"a\"\n\ntype CounterProps = { Count: Signal<int>; Label: string }"
        ]

    nextOf editor "failed" "the status of the batch that is refused"
    |> ignore

    logged host "Counter.fs,PreviewLib.Counter.counter.fs: error | detect" 10.0
    logged host refused 10.0

    Expect.isFalse
        (editor.Seen
         |> List.exists (fun json ->
             json.Contains "\"knobs\""
             && json.Contains "\\\"P\\\""))
        "the props file waits while the batch is refused"

    File.WriteAllText (counter, original)

    editor.Next "the knobs of the props file once the source is undone" 30.0 (fun m ->
        isA "knobs" m
        && knobValue m "label" = Some "\"P\"")
    |> ignore

    editor.Send """{"t":"close"}"""
    exits host 0 5.0

/// The edit that makes the pair's props file read a field its props type lacks.
let private pairAhead =
    [
        "Label = p.Value(\"right.label\", Knob.string, \"\") } }",
        "Label = p.Value(\"right.label\", Knob.string, \"\") }\n              Note = p.Value(\"note\", Knob.string, \"\") }"
    ]

[<Tests>]
let hardeningTests =
    testSequenced
    <| testList
        "PreviewPipeHardening"
        [
            testCase "the greeting is hello, then ready, and the knobs and the open's status follow"
            <| fun () ->
                withHost Counter (fun _ editor ->
                    editor.Next "the knobs" 90.0 (fun m -> isA "knobs" m && text m "key" = Counter)
                    |> ignore

                    let kinds =
                        editor.Seen
                        |> List.map (fun json ->
                            use document = JsonDocument.Parse json
                            let root = document.RootElement

                            match text root "t" with
                            | "status" -> "status " + text root "state"
                            | t -> t)

                    Expect.equal (List.truncate 2 kinds) [ "hello"; "status ready" ] $"hello, then ready: %A{kinds}"

                    let opened =
                        editor.Next "the status of -open" 30.0 (fun m ->
                            isA "status" m
                            && (detail m).StartsWith $"open: opened {Counter}")

                    expectState "applied" opened)

            testCase "a save that evaluates nothing keeps the failed status of the open props file, with its errors"
            <| fun () ->
                withHost Pair (fun host editor ->
                    started editor Pair |> ignore
                    let propsFile = Path.Combine (host.Props, "PreviewLib.Later.pair.fs")

                    edit host.Props "PreviewLib.Later.pair.fs" pairAhead

                    nextOf editor "waiting" "the status of a props file ahead of its type"
                    |> ignore

                    edit host.Lib "Counter.fs" [ "{ \"+\" }", "{ \"Add\" }" ]

                    let failed =
                        nextOf editor "failed" "the status of a reload while the props file fails"

                    expectDiagnostic propsFile failed

                    // A comment: nothing is evaluated.
                    edit
                        host.Lib
                        "Theme.fs"
                        [
                            "/// The page's background colour.", "/// The colour of the page's background."
                        ]

                    let kept = nextStatus editor "the status of a save that evaluates nothing"
                    expectState "failed" kept
                    expectDiagnostic propsFile kept

                    // Another component's props file: the open one is not evaluated.
                    edit host.Props "PreviewLib.Members.Board.fs" [ "Knob.string, \"\")", "Knob.string, \"B\")" ]
                    let other = nextStatus editor "the status of another component's props file"
                    expectState "failed" other
                    expectDiagnostic propsFile other

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a knob that mounts a function's result fresh, and a reset, say in a status that the state was reset"
            <| fun () ->
                withHost Framed (fun host editor ->
                    started editor Framed |> ignore

                    editor.Send """{"t":"set","path":"arg:tag","value":"\"x\""}"""

                    let fresh =
                        editor.Next "the status of an argument knob" 20.0 (fun m ->
                            isA "status" m
                            && (detail m).Contains "state reset: a function's result")

                    expectState "applied" fresh
                    Expect.stringContains (detail fresh) "arg:tag" "the knob"

                    editor.Send """{"t":"reset"}"""

                    let reset =
                        editor.Next "the status of a reset" 20.0 (fun m ->
                            isA "status" m
                            && (detail m).Contains "state reset: the editor reset the preview")

                    expectState "applied" reset
                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a value the session rejects, and a request the host drops, say why in a status"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore

                    let noted (what: string) (texts: string list) =
                        let status =
                            editor.Next what 20.0 (fun m ->
                                isA "status" m
                                && texts |> List.forall (detail m).Contains)

                        Expect.notEqual (text status "state") "failed" $"the state of {status.GetRawText ()}"

                    // A string knob's value is JSON text: the bare word is not.
                    editor.Send """{"t":"set","path":"label","value":"red"}"""
                    noted "the status of a value that is not JSON text" [ "set label"; "red"; "JSON text" ]

                    editor.Send """{"t":"set","path":"nope","value":"1"}"""
                    noted "the status of a set of a knob that does not exist" [ "set nope"; "There is no knob at nope" ]

                    editor.Send $$"""{"t":"restore","key":"{{Pair}}","values":[{"path":"left.label","value":"\"X\""}]}"""
                    noted "the status of a restore for another key" [ "restore"; Pair; $"{Counter} is open" ]

                    editor.Send """{"t":"set"}"""
                    noted "the status of a set without its fields" [ "set without the fields it needs" ]

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "in a window, each input request of the panel is noted as ignored, and the page sees none of them"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore

                    let requests =
                        [
                            "mouse", """{"t":"mouse","action":"down","x":20,"y":20,"button":0,"clicks":1}"""
                            "wheel", """{"t":"wheel","x":20,"y":20,"dx":0,"dy":40}"""
                            "key", """{"t":"key","action":"down","key":"a","code":"KeyA"}"""
                            "focus", """{"t":"focus","focused":true}"""
                            "compose", """{"t":"compose","action":"commit","text":"a"}"""
                            "paste", """{"t":"paste","text":"a"}"""
                        ]

                    for name, request in requests do
                        editor.Send request

                        let status =
                            editor.Next $"the note on {name}" 20.0 (fun m ->
                                isA "status" m
                                && (detail m).Contains $"request ignored: {name}, ")

                        expectState "applied" status

                    editor.Send """{"t":"close"}"""
                    editor.Rest 10.0 |> ignore
                    exits host 0 5.0

                    let others =
                        editor.Seen
                        |> List.filter (fun json ->
                            use document = JsonDocument.Parse json

                            not (List.contains (text document.RootElement "t") [ "hello"; "status"; "knobs" ]))

                    Expect.isEmpty others "messages besides the greeting, the statuses and the knobs")

            testCase "a warm-up that fails ends the host with 2 and the reason"
            <| fun () ->
                // The folder the host writes its shadow modules to is a file.
                let prepare (scratch: string) =
                    let hmr = Path.Combine (scratch, "lib", "obj", "hmr")
                    Directory.CreateDirectory hmr |> ignore
                    File.WriteAllText (Path.Combine (hmr, "fine"), "")

                let host = Host.startPreviewWith [] (fun _ -> []) prepare Counter (pipeName ())

                let mutable passed = false

                try
                    try
                        exits host 2 90.0
                        Expect.stringContains host.Log "the warm-up failed" "the reason"
                        passed <- true
                    with e ->
                        failwith $"{e.Message}{Environment.NewLine}Host log:{Environment.NewLine}{host.Log}"
                finally
                    Host.stop passed host

            testCase "a shadow folder that refuses new files ends the host with 2 at its start"
            <| fun () ->
                if
                    not (OperatingSystem.IsWindows ())
                    && Environment.IsPrivilegedProcess
                then
                    skiptest "The process runs as root, which writes to a folder whatever its mode."

                let folder (scratch: string) =
                    Path.Combine (scratch, "lib", "obj", "hmr", "fine")

                let denied () =
                    Security.AccessControl.FileSystemAccessRule (
                        Security.Principal.WindowsIdentity.GetCurrent().User,
                        Security.AccessControl.FileSystemRights.CreateFiles,
                        Security.AccessControl.AccessControlType.Deny
                    )

                // The folder exists, and the host's account may not create a file in it.
                let prepare (scratch: string) =
                    let info = Directory.CreateDirectory (folder scratch)

                    if OperatingSystem.IsWindows () then
                        let security = info.GetAccessControl ()
                        security.AddAccessRule (denied ())
                        info.SetAccessControl security
                    else
                        File.SetUnixFileMode (info.FullName, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                // Lets the scratch copy be deleted again.
                let release (scratch: string) =
                    let info = DirectoryInfo (folder scratch)

                    if OperatingSystem.IsWindows () then
                        let security = info.GetAccessControl ()
                        security.RemoveAccessRule (denied ()) |> ignore
                        info.SetAccessControl security
                    else
                        File.SetUnixFileMode (
                            info.FullName,
                            UnixFileMode.UserRead
                            ||| UnixFileMode.UserWrite
                            ||| UnixFileMode.UserExecute
                        )

                let host = Host.startPreviewWith [] (fun _ -> []) prepare Counter (pipeName ())

                let mutable passed = false

                try
                    try
                        exits host 2 90.0
                        Expect.stringContains host.Log "the warm-up failed" "the reason"
                        passed <- true
                    with e ->
                        failwith $"{e.Message}{Environment.NewLine}Host log:{Environment.NewLine}{host.Log}"
                finally
                    if not host.Process.HasExited then
                        host.Process.Kill true
                        host.Process.WaitForExit ()

                    release host.Scratch
                    Host.stop passed host

            testCase "a source deleted while the host runs fails the next save with its name, and reloads once it is back"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore
                    let later = Path.Combine (host.Lib, "Later.fs")
                    let text = File.ReadAllText later
                    File.Delete later
                    Thread.Sleep 500

                    edit host.Lib "Counter.fs" [ "{ \"+\" }", "{ \"Add\" }" ]
                    let failed = nextOf editor "failed" "the status of a save while a source is missing"
                    Expect.stringContains (detail failed) "Later.fs" "the missing source"

                    File.WriteAllText (later, text)

                    let applied =
                        editor.Next "the status once the source is back" 60.0 (fun m -> isA "status" m && (detail m).StartsWith "patch")

                    expectState "applied" applied
                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a Compile item added to the project file sends restarting, and the host exits with 3"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore
                    File.WriteAllText (Path.Combine (host.Lib, "Greeting.fs"), "module PreviewLib.Greeting\n\nlet hello = \"Hi\"\n")

                    edit
                        host.Lib
                        "PreviewLib.fsproj"
                        [
                            "<Compile Include=\"Counter.fs\" />", "<Compile Include=\"Greeting.fs\" />\n        <Compile Include=\"Counter.fs\" />"
                        ]

                    let restarting =
                        nextOf editor "restarting" "the status of a project file with another file list"

                    Expect.stringContains (detail restarting) "PreviewLib.fsproj" "the project file"
                    exits host 3 10.0)

            testCase "the props folder deleted leaves the host running, and created again it is watched again"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore
                    let saved = Path.Combine (host.Scratch, "props-saved")
                    copyFolder host.Props saved
                    Directory.Delete (host.Props, true)
                    Thread.Sleep 500

                    edit host.Lib "Counter.fs" [ "{ \"+\" }", "{ \"Add\" }" ]

                    editor.Next "the status of a save with no props folder" 60.0 (fun m -> isA "status" m && (detail m).StartsWith "patch")
                    |> expectState "applied"

                    edit saved "PreviewLib.Counter.counter.fs" [ "Knob.string, \"\")", "Knob.string, \"Again\")" ]
                    copyFolder saved host.Props

                    editor.Next "the knobs of the props file written again" 60.0 (fun m ->
                        isA "knobs" m
                        && knobValue m "label" = Some "\"Again\"")
                    |> ignore

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "an open of a props file that is gone says so, and a file name alone is a file of the props folder"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore
                    let file = Path.Combine (host.Props, "PreviewLib.Counter.counter.fs")
                    File.Move (file, file + ".bak")
                    Thread.Sleep 500

                    let openOf (key: string) (file: string) =
                        editor.Send (JsonSerializer.Serialize {| t = "open"; key = key; file = file |})

                    openOf Counter ""
                    let gone = nextOf editor "failed" "the status of an open whose props file is gone"
                    Expect.stringContains (detail gone) "does not exist" "the reason"
                    Expect.stringContains (detail gone) $"{Counter} stays mounted" "what stays"

                    openOf Counter file

                    let named =
                        nextOf editor "failed" "the status of an open that names the file that is gone"

                    Expect.stringContains (detail named) "does not exist" "the reason"
                    Expect.isFalse ((detail named).Contains "is not a props file") $"not a file outside the folder: {detail named}"

                    openOf Board "PreviewLib.Members.Board.fs"

                    match
                        editor.All
                            60.0
                            [
                                "the status of the open",
                                (fun m ->
                                    isA "status" m
                                    && (detail m).StartsWith $"open: opened {Board}")
                                "the board's knobs", (fun m -> isA "knobs" m && text m "key" = Board)
                            ]
                    with
                    | opened :: _ -> expectState "applied" opened
                    | [] -> ()

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a failed -open is a failed status with the props file's errors, and the fixed props file mounts"
            <| fun () ->
                let prepare (scratch: string) =
                    edit (Path.Combine (scratch, "props")) "PreviewLib.Counter.counter.fs" [ "Label = p.Value(", "Caption = p.Value(" ]

                withHostUsing [] (fun _ -> []) prepare Counter (fun host editor ->
                    let ready = nextStatus editor "the first status"
                    expectState "ready" ready
                    Expect.isFalse ((detail ready).Contains "open failed") $"the warm-up's summary: {detail ready}"

                    let failed = nextStatus editor "the status of the failed -open"
                    expectState "failed" failed
                    expectDiagnostic (Path.Combine (host.Props, "PreviewLib.Counter.counter.fs")) failed
                    Expect.stringContains (detail failed) "no component is open" "what is open"
                    Expect.isFalse ((detail failed).Contains "no props file defines") $"the reason: {detail failed}"

                    edit host.Props "PreviewLib.Counter.counter.fs" [ "Caption = p.Value(", "Label = p.Value(" ]

                    match
                        editor.All
                            60.0
                            [
                                "the status of the props file that mounts",
                                (fun m ->
                                    isA "status" m
                                    && (detail m).Contains $"opened {Counter}")
                                "the counter's knobs", (fun m -> isA "knobs" m && text m "key" = Counter)
                            ]
                    with
                    | opened :: _ -> expectState "applied" opened
                    | [] -> ()

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a save of the entry file alone keeps the failed status of the open props file, with its errors"
            <| fun () ->
                let badge = "PreviewApp.Badge.badge"

                withHostOf Host.previewApp [] (fun _ -> []) ignore badge (fun host editor ->
                    started editor badge |> ignore
                    let propsFile = Path.Combine (host.Props, "PreviewApp.Badge.badge.fs")

                    edit host.Props "PreviewApp.Badge.badge.fs" [ "Text = p.Value", "Caption = p.Value" ]

                    nextOf editor "waiting" "the status of a props file ahead of its type"
                    |> ignore

                    edit host.Lib "Badge.fs" [ "\"Badge: \"", "\"Badge - \"" ]

                    let failed =
                        nextOf editor "failed" "the status of a reload while the props file fails"

                    expectDiagnostic propsFile failed

                    edit host.Lib "Program.fs" [ "// The entry file", "// The app's entry file" ]
                    let kept = nextStatus editor "the status of a save of the entry file"
                    expectState "failed" kept
                    expectDiagnostic propsFile kept

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "requests sent during the warm-up are answered after ready, and nothing but hello comes before it"
            <| fun () ->
                withHost Counter (fun host editor ->
                    let hello = editor.Next "the first message" 30.0 (fun _ -> true)
                    Expect.equal (text hello "t") "hello" "the first message is hello"
                    editor.Send """{"t":"opne"}"""
                    editor.Send """{"t":"reset"}"""

                    editor.Next "the note on the reset" 90.0 (fun m -> isA "status" m && (detail m).Contains "reset: ")
                    |> ignore

                    let kinds =
                        editor.Seen
                        |> List.map (fun json ->
                            use document = JsonDocument.Parse json
                            let root = document.RootElement

                            match text root "t" with
                            | "status" -> "status " + text root "state"
                            | t -> t)

                    Expect.equal (List.truncate 2 kinds) [ "hello"; "status ready" ] $"hello, then ready: %A{kinds}"

                    Expect.isTrue
                        (editor.Seen
                         |> List.exists (fun json -> json.Contains "request ignored: the message opne"))
                        "the unknown message is noted after ready"

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a save of the project file that keeps its Compile items does not restart the host"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore

                    edit
                        host.Lib
                        "PreviewLib.fsproj"
                        [
                            "<OutputType>Library</OutputType>", "<OutputType>Library</OutputType>\n        <Nullable>disable</Nullable>"
                        ]

                    Thread.Sleep 1500
                    Expect.isFalse host.Process.HasExited "the host runs on"

                    edit host.Lib "Counter.fs" [ "{ \"+\" }", "{ \"Add\" }" ]
                    let applied = nextStatus editor "the first status after the project file's save"
                    expectState "applied" applied
                    Expect.stringStarts (detail applied) "patch" "the reload of the source"

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "after a failed -open, saves keep the asked-for props file failed, and its own failure waits with its errors"
            <| fun () ->
                let prepare (scratch: string) =
                    edit (Path.Combine (scratch, "props")) "PreviewLib.Counter.counter.fs" [ "Label = p.Value(", "Caption = p.Value(" ]

                withHostUsing [] (fun _ -> []) prepare Counter (fun host editor ->
                    let propsFile = Path.Combine (host.Props, "PreviewLib.Counter.counter.fs")
                    expectState "ready" (nextStatus editor "the first status")
                    let failed = nextStatus editor "the status of the failed -open"
                    expectState "failed" failed
                    expectDiagnostic propsFile failed

                    // A comment: nothing is evaluated, and the props file still fails.
                    edit
                        host.Lib
                        "Theme.fs"
                        [
                            "/// The page's background colour.", "/// The colour of the page's background."
                        ]

                    let kept =
                        nextStatus editor "the status of a comment while the asked-for props file fails"

                    expectState "failed" kept
                    expectDiagnostic propsFile kept

                    // The props file saved with another error waits for the next reload, with that error.
                    edit host.Props "PreviewLib.Counter.counter.fs" [ "Caption = p.Value(", "Title = p.Value(" ]

                    let waiting =
                        nextStatus editor "the status of the props file saved with another error"

                    expectState "waiting" waiting
                    expectDiagnostic propsFile waiting

                    Expect.isTrue
                        (strings waiting "diagnostics"
                         |> List.exists (fun d -> d.Contains "Title"))
                        $"the new error: {waiting.GetRawText ()}"

                    // A reload that applies: the props file fails for good, with the new error.
                    edit host.Lib "Counter.fs" [ "{ \"+\" }", "{ \"Add\" }" ]

                    let after =
                        nextStatus editor "the status of a reload while the asked-for props file fails"

                    expectState "failed" after

                    Expect.isTrue
                        (strings after "diagnostics"
                         |> List.exists (fun d -> d.StartsWith propsFile && d.Contains "Title"))
                        $"the new error: {after.GetRawText ()}"

                    edit host.Props "PreviewLib.Counter.counter.fs" [ "Title = p.Value(", "Label = p.Value(" ]

                    let opened =
                        editor.Next "the status of the props file that mounts" 60.0 (fun m ->
                            isA "status" m
                            && (detail m).Contains $"opened {Counter}")

                    expectState "applied" opened
                    Expect.stringStarts (detail opened) $"open: opened {Counter}, mounted in " "the open's detail"
                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a props build that throws fails with a diagnostic of its props file, through saves that evaluate nothing and an open"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore
                    let propsFile = Path.Combine (host.Props, "PreviewLib.Counter.counter.fs")
                    let message = "boom from the props file"

                    edit
                        host.Props
                        "PreviewLib.Counter.counter.fs"
                        [
                            "        Preview.render PreviewLib.Counter.counter props",
                            $"        (if true then failwith \"{message}\")\n        Preview.render PreviewLib.Counter.counter props"
                        ]

                    let failed = nextOf editor "failed" "the status of a props build that throws"
                    Expect.stringContains (detail failed) $"the preview of {Counter} failed to build: {message}" "the reason"
                    expectDiagnostic propsFile failed

                    // A comment: nothing is evaluated, and the build still throws.
                    edit
                        host.Lib
                        "Theme.fs"
                        [
                            "/// The page's background colour.", "/// The colour of the page's background."
                        ]

                    let kept = nextStatus editor "the status of a comment while the props build throws"
                    expectState "failed" kept
                    expectDiagnostic propsFile kept

                    // Another component's props file: the open preview still throws as it builds.
                    edit host.Props "PreviewLib.Members.Board.fs" [ "Knob.string, \"\")", "Knob.string, \"B\")" ]

                    let other =
                        nextStatus editor "the status of another component's props file while the props build throws"

                    expectState "failed" other
                    expectDiagnostic propsFile other

                    // An open of the open component: its build throws again, and the window keeps what it showed.
                    editor.Send (
                        JsonSerializer.Serialize
                            {|
                                t = "open"
                                key = Counter
                                file = ""
                            |}
                    )

                    let refused = nextOf editor "failed" "the status of an open of the open component"
                    expectDiagnostic propsFile refused
                    Expect.stringContains (detail refused) $"{Counter} stays mounted as it was" "what stays"
                    Expect.isFalse ((detail refused).Contains "knobs started over") $"the knobs of the open key: {detail refused}"

                    Expect.equal ((detail refused).Split message).Length 2 $"the message once: {detail refused}"

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a compile error's status detail is one line, and the error's text is in the diagnostics"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore

                    edit
                        host.Lib
                        "Counter.fs"
                        [
                            "type CounterProps = { Count: Signal<int>; Label: string }",
                            "let private wrong: int = \"a\"\n\ntype CounterProps = { Count: Signal<int>; Label: string }"
                        ]

                    let failed = nextOf editor "failed" "the status of a compile error"
                    let said = detail failed
                    Expect.isFalse (said.Contains '\n') $"one line: {said}"
                    Expect.isFalse (said.Contains "was expected to have type") $"the compiler's text, once: {said}"
                    Expect.stringContains said "Counter.fs(" "where the error is"
                    expectDiagnostic (Path.Combine (host.Lib, "Counter.fs")) failed

                    Expect.isTrue
                        (strings failed "diagnostics"
                         |> List.exists (fun d -> d.Contains "was expected to have type"))
                        $"the compiler's text: {failed.GetRawText ()}"

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "with no component open, a note repeats the ready status, and a resize without its sides is noted"
            <| fun () ->
                withHost "" (fun host editor ->
                    let ready = nextStatus editor "the first status"
                    expectState "ready" ready

                    editor.Send """{"t":"reset"}"""
                    let noted = nextStatus editor "the note on a reset with nothing open"
                    expectState "ready" noted
                    Expect.stringContains (detail noted) "reset: no component is open" "the note"
                    Expect.equal (noted.GetProperty("ms").GetDouble()) (ready.GetProperty("ms").GetDouble()) "the ms of ready"

                    editor.Send """{"t":"resize"}"""

                    let resized =
                        editor.Next "the note on a resize without its sides" 20.0 (fun m ->
                            isA "status" m
                            && (detail m).Contains "resize without the fields it needs")

                    expectState "ready" resized
                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "while a source is missing, a save of the open props file and an open name the missing source"
            <| fun () ->
                withHost Card (fun host editor ->
                    started editor Card |> ignore
                    let later = Path.Combine (host.Lib, "Later.fs")
                    let text = File.ReadAllText later
                    File.Delete later
                    Thread.Sleep 500

                    let missing = "Later.fs: listed in PreviewLib.fsproj and not on disk"

                    edit host.Props "PreviewLib.Cards.card.fs" [ "Knob.int, 0)", "Knob.int, 2)" ]

                    let saved =
                        nextOf editor "failed" "the status of a props save while a source is missing"

                    Expect.stringContains (detail saved) missing "the missing source"

                    editor.Send (JsonSerializer.Serialize {| t = "open"; key = Card; file = "" |})

                    let refused =
                        nextOf editor "failed" "the status of an open while a source is missing"

                    Expect.stringContains (detail refused) missing "the missing source"
                    Expect.stringContains (detail refused) $"{Card} stays mounted" "what stays"

                    File.WriteAllText (later, text)

                    editor.Next "the knobs of the props file once the source is back" 60.0 (fun m -> isA "knobs" m && knobValue m "start" = Some "2")
                    |> ignore

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a reset whose mount fails keeps the run and the knobs the view runs on"
            <| fun () ->
                withHost Board (fun host editor ->
                    started editor Board |> ignore
                    editor.Send """{"t":"set","path":"title","value":"\"x\""}"""

                    editor.Next "the title knob" 30.0 (fun m ->
                        isA "knobs" m
                        && knobValue m "title" = Some "\"x\"")
                    |> ignore

                    // The setup refuses the empty title, which is the knob's first value.
                    edit
                        host.Lib
                        "Members.fs"
                        [
                            "Title = (if props.Title = \"\" then \"Board\" else props.Title)",
                            "Title = (if props.Title = \"\" then failwith \"no title\" else props.Title)"
                        ]

                    nextOf editor "applied" "the status of the setup's edit"
                    |> ignore

                    editor.Send """{"t":"reset"}"""

                    let noted =
                        editor.Next "the note on the reset" 30.0 (fun m -> isA "status" m && (detail m).Contains "no title")

                    Expect.stringContains (detail noted) "reset" "the request"
                    let knobs = editor.Next "the knobs after the reset" 30.0 (isA "knobs")
                    Expect.equal (knobValue knobs "title") (Some "\"x\"") "the title the view runs on"
                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a save that evaluates nothing while a props build that throws is still applied keeps the failure"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore
                    let propsFile = Path.Combine (host.Props, "PreviewLib.Counter.counter.fs")

                    // The build runs 4 s before it throws, so the next save reaches the worker while the window thread
                    // applies the failure.
                    edit
                        host.Props
                        "PreviewLib.Counter.counter.fs"
                        [
                            "        Preview.render PreviewLib.Counter.counter props",
                            "        (if true then\n            System.Threading.Thread.Sleep 4000\n            failwith \"slow boom\")\n        Preview.render PreviewLib.Counter.counter props"
                        ]

                    Thread.Sleep 1500

                    edit
                        host.Lib
                        "Theme.fs"
                        [
                            "/// The page's background colour.", "/// The colour of the page's background."
                        ]

                    let failed = nextStatus editor "the status of the props build that throws"
                    expectState "failed" failed

                    let kept =
                        nextStatus editor "the status of the comment saved while the failure was applied"

                    expectState "failed" kept
                    expectDiagnostic propsFile kept
                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "a props file saved with a source the check refuses is evaluated once the source is undone"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore
                    expectDeferred host editor "was expected to have type")

            testCase "a props file saved with a source FSI refuses is evaluated once the source is undone"
            <| fun () ->
                withHostUsing [ "-nochecker" ] (fun _ -> []) ignore Counter (fun host editor ->
                    started editor Counter |> ignore
                    expectDeferred host editor "did not evaluate it")
        ]

[<Tests>]
let inputRequestTests =
    let decode = PreviewMessage.decode

    let ignored (json: string) =
        match decode json with
        | Request.Ignored _ -> ()
        | other -> failtestf "%s gave %A" json other

    testList
        "PreviewPipe input requests"
        [
            testCase "hello carries the protocol and the surface"
            <| fun () ->
                let hello = PreviewMessage.hello "/p/App.fsproj" "panel"
                Expect.equal hello.protocol "1.1" "protocol"
                Expect.equal hello.surface "panel" "surface"

            testCase "cursor and clipboard messages carry their tag and field"
            <| fun () ->
                Expect.equal (PreviewMessage.cursor "pointer") {| t = "cursor"; cursor = "pointer" |} "cursor"
                Expect.equal (PreviewMessage.clipboard "abc") {| t = "clipboard"; text = "abc" |} "clipboard"

            testCase "a mouse request decodes with float coordinates"
            <| fun () ->
                Expect.equal
                    (decode """{"t":"mouse","action":"down","x":10.5,"y":20.25,"button":2,"clicks":2,"modifiers":5}""")
                    (Request.Mouse (1, 10.5, 20.25, 2, 2, 5))
                    "down"

                Expect.equal
                    (decode """{"t":"mouse","action":"move","x":1,"y":2}""")
                    (Request.Mouse (0, 1.0, 2.0, -1, 0, 0))
                    "move, with the missing fields as defaults"

                Expect.equal (decode """{"t":"mouse","action":"up","x":3,"y":4,"button":0,"clicks":1}""") (Request.Mouse (2, 3.0, 4.0, 0, 1, 0)) "up"

            testCase "a mouse leave decodes to a move to -1, -1"
            <| fun () ->
                Expect.equal
                    (decode """{"t":"mouse","action":"leave","x":9,"y":9,"button":1,"modifiers":2}""")
                    (Request.Mouse (0, -1.0, -1.0, -1, 0, 2))
                    "leave"

            testCase "a mouse request with an unknown or missing action is ignored"
            <| fun () ->
                ignored """{"t":"mouse","action":"hover","x":1,"y":2}"""
                ignored """{"t":"mouse","x":1,"y":2}"""

            testCase "a wheel request decodes"
            <| fun () ->
                Expect.equal
                    (decode """{"t":"wheel","x":5,"y":6,"dx":-1.5,"dy":120,"modifiers":1}""")
                    (Request.Wheel (5.0, 6.0, -1.5, 120.0, 1))
                    "wheel"

            testCase "a key request decodes"
            <| fun () ->
                Expect.equal
                    (decode """{"t":"key","action":"down","key":"a","code":"KeyA","text":"a","modifiers":2,"repeat":true}""")
                    (Request.Key (0, "a", "KeyA", "a", 2, true))
                    "down"

                Expect.equal
                    (decode """{"t":"key","action":"up","key":"Enter","code":"Enter"}""")
                    (Request.Key (1, "Enter", "Enter", "", 0, false))
                    "up"

                Expect.equal (decode """{"t":"key","action":"char","text":"é"}""") (Request.Key (2, "", "", "é", 0, false)) "char"

                ignored """{"t":"key","action":"press","key":"a"}"""

            testCase "focus, paste, drawn and repaint decode"
            <| fun () ->
                Expect.equal (decode """{"t":"focus","focused":true}""") (Request.Focus true) "focus"
                Expect.equal (decode """{"t":"focus","focused":false}""") (Request.Focus false) "blur"
                Expect.equal (decode """{"t":"focus"}""") (Request.Focus false) "focus without a flag"
                Expect.equal (decode """{"t":"paste","text":"a\nb"}""") (Request.Paste "a\nb") "paste"
                Expect.equal (decode """{"t":"drawn","seq":12}""") (Request.Drawn 12) "drawn"
                Expect.equal (decode """{"t":"repaint"}""") Request.Repaint "repaint"

            testCase "a compose request decodes"
            <| fun () ->
                Expect.equal
                    (decode """{"t":"compose","action":"update","text":"ka","start":1,"end":2}""")
                    (Request.Compose ("update", "ka", 1, 2))
                    "update"

                Expect.equal (decode """{"t":"compose","action":"commit","text":"か"}""") (Request.Compose ("commit", "か", 0, 0)) "commit"

                Expect.equal (decode """{"t":"compose","action":"cancel"}""") (Request.Compose ("cancel", "", 0, 0)) "cancel"

                ignored """{"t":"compose","action":"abort"}"""
        ]
