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

/// Starts the harness with `key` open, a new pipe, the arguments `extra` and the variables `env scratch`, once
/// `prepare scratch` has run, connects to it, and runs `body`. The host is killed when it still runs afterwards; a
/// failure carries the host's log, and keeps the scratch copy.
let private withHostUsing
    (extra: string list)
    (env: string -> (string * string) list)
    (prepare: string -> unit)
    (key: string)
    (body: Host.Running -> Editor -> unit)
    =
    let name = pipeName ()
    let host = Host.startPreviewWith extra env prepare key name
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

/// The first knobs of the component `key`, once the status that ends the host's warm-up has come too, in either order.
/// Edits wait for that status: the host does not reload an edit saved during its warm-up.
let private started (editor: Editor) (key: string) : JsonElement =
    match
        editor.All
            90.0
            [
                $"the knobs of {key}", (fun m -> isA "knobs" m && text m "key" = key)
                "the first status", isA "status"
            ]
    with
    | [ knobs; ready ] ->
        Expect.equal (text ready "state") "ready" $"the first status: {ready.GetRawText ()}"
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

/// The variables that make the host run the stand-in for ranvier-css-compile, with its output in `<scratch>/css`, and
/// the variables `more`.
let private cssStub (scratch: string) (more: (string * string) list) =
    [
        "RANVIER_PREVIEW_CSS_TOOL", $"""dotnet "{Path.Combine (AppContext.BaseDirectory, "CssStub.dll")}" """.TrimEnd()
        "RANVIER_PREVIEW_CSS_OUTPUT", Path.Combine (scratch, "css")
    ]
    @ more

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
                    Expect.equal (text hello "protocol") "1.0" "the protocol version"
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
                    let waits = nextStatus editor "the status of a knob set while a remount waits"
                    expectState "waiting" waits
                    Expect.equal (text waits "detail") Waiting "the waiting detail"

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
                    expectState "failed" (nextStatus editor "the status of a setup that throws")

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

            testCase "a refused open fails after the status of its props file, and a reconnect gets the latest status"
            <| fun () ->
                withHost Counter (fun host editor ->
                    started editor Counter |> ignore

                    edit host.Props "PreviewLib.Members.Board.fs" [ "Title = p.Value(", "Titl = p.Value(" ]
                    expectState "applied" (nextStatus editor "the status of another component's props file")

                    editor.Send """{"t":"open","key":"PreviewLib.Members.Board"}"""
                    let props = nextStatus editor "the status of the open's props file"
                    expectState "waiting" props
                    Expect.equal (text props "detail") Waiting "the waiting detail"

                    let refused = nextStatus editor "the status of the refused open"
                    expectState "failed" refused
                    Expect.stringContains (text refused "detail") "its props file failed" "the open's reply"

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

            testCase "styles that fail reach the editor as status details, and the preview goes on"
            <| fun () ->
                // The stand-in for ranvier-css-compile exits with 3: the file it copies is missing.
                let env (scratch: string) =
                    cssStub scratch [ "RANVIER_CSS_STUB_FROM", Path.Combine (scratch, "missing.css") ]

                withHostUsing [ "-css" ] env ignore Counter (fun host editor ->
                    // The extraction starts after the first mount, so its status comes before or after the ready one.
                    match
                        editor.All
                            90.0
                            [
                                "the ready status", (fun m -> isA "status" m && text m "state" = "ready")
                                "the extractor's status",
                                (fun m ->
                                    isA "status" m
                                    && detail m = "ranvier-css-compile exited with 3")
                            ]
                    with
                    | [ _; extractor ] -> expectState "applied" extractor
                    | _ -> failwith "All gives one message for each wanted message"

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
                    exits host 0 5.0)

            testCase "a styles note after a failed reload keeps the failed state and its diagnostics, also on reconnect"
            <| fun () ->
                // Each extraction takes 3 s and fails: the one an applied reload starts ends after the next edit fails.
                let env (scratch: string) =
                    cssStub
                        scratch
                        [
                            "RANVIER_CSS_STUB_FROM", Path.Combine (scratch, "missing.css")
                            "RANVIER_CSS_STUB_SLEEP_MS", "3000"
                        ]

                withHostUsing [ "-css" ] env ignore Counter (fun host editor ->
                    editor.All
                        90.0
                        [
                            "the ready status", (fun m -> isA "status" m && text m "state" = "ready")
                            "the first extraction's status",
                            (fun m ->
                                isA "status" m
                                && detail m = "ranvier-css-compile exited with 3")
                        ]
                    |> ignore

                    edit
                        host.Lib
                        "Counter.fs"
                        [
                            "{ \"+\" }", "{ \"Add\" }"
                            "/// Shows", "// The label's colour comes from a styles { } application.\n/// Shows"
                        ]

                    expectState "applied" (nextStatus editor "the status of an edit that extracts the CSS again")

                    edit host.Lib "Counter.fs" [ "string p.Count.Value", "string p.Count.Valuez" ]
                    let failed = nextStatus editor "the status of an edit that does not compile"
                    expectState "failed" failed
                    expectDiagnostic (Path.Combine (host.Lib, "Counter.fs")) failed

                    let noted = nextStatus editor "the status of the extraction that fails after it"
                    expectState "failed" noted
                    Expect.equal (strings noted "diagnostics") (strings failed "diagnostics") "the failed reload's diagnostics"

                    Expect.equal
                        (detail noted)
                        (detail failed
                         + "; ranvier-css-compile exited with 3")
                        "the note after the detail"

                    (editor :> IDisposable).Dispose()
                    use again = new Editor (host.Pipe)

                    let greeting =
                        [
                            for n in 1..3 -> again.Next $"message {n} of the greeting" 30.0 (fun _ -> true)
                        ]

                    Expect.equal (greeting[2].GetRawText()) (noted.GetRawText ()) "the latest status, replayed"

                    again.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "an extraction that outlasts its timeout is killed with its process tree, and noted"
            <| fun () ->
                let env (scratch: string) =
                    cssStub
                        scratch
                        [
                            "RANVIER_CSS_STUB_FROM", Path.Combine (scratch, "missing.css")
                            "RANVIER_CSS_STUB_SLEEP_MS", "4000"
                            "RANVIER_CSS_STUB_DONE", Path.Combine (scratch, "stub.done")
                            "RANVIER_PREVIEW_CSS_TIMEOUT_MS", "1000"
                        ]

                withHostUsing [ "-css" ] env ignore Counter (fun host editor ->
                    let timedOut =
                        editor.Next "the extraction's status" 60.0 (fun m ->
                            isA "status" m
                            && detail m = "ranvier-css-compile timed out after 1 s")

                    expectState "applied" timedOut

                    // The stand-in would have ended 3 s after the timeout.
                    Thread.Sleep 5000
                    Expect.isFalse (File.Exists (Path.Combine (host.Scratch, "stub.done"))) "the stand-in was killed"

                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)

            testCase "an extraction that exits with 0 and writes nothing is noted, and an earlier stylesheet is not read"
            <| fun () ->
                let env (scratch: string) =
                    cssStub scratch [ "RANVIER_CSS_STUB_EXIT", "0" ]

                // A stylesheet that an earlier run left in the output folder.
                let prepare (scratch: string) =
                    let css = Path.Combine (scratch, "css")
                    Directory.CreateDirectory css |> ignore
                    File.WriteAllText (Path.Combine (css, "app.css"), "#label { color: rgb(255, 0, 0); }")

                withHostUsing [ "-css" ] env prepare Counter (fun host editor ->
                    let file = Path.Combine (host.Scratch, "css", "app.css")

                    let noted =
                        editor.Next "the extraction's status" 60.0 (fun m ->
                            isA "status" m
                            && detail m = $"ranvier-css-compile wrote no {file}")

                    expectState "applied" noted
                    editor.Send """{"t":"close"}"""
                    exits host 0 5.0)
        ]
