module Ranvier.View.Build.SharedApiControls

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Ranvier.Build
open AnalyzerQualification
open SharedApi
open SharedApiRun

let private reject action =
    let refused =
        try
            action ()
            false
        with _ ->
            true

    check refused "Invalid fixture passed qualification."

let private fixtureInputs dir =
    let xml fragment =
        XDocument.Parse ("<Project>" + fragment + "</Project>")

    let compile s =
        sources (xml s)

    let pairs =
        compile """<Compile Include="Native.fs"/><Compile Include="../UserTiming/Native.fs" Link="UserTimingNative.fs"/>"""

    check
        (pairs =
            [
                "tests/NativeApi.Conformance/Native.fs", "Native.fs"
                "tests/UserTiming/Native.fs", "UserTimingNative.fs"
            ])
        "Linked source names changed."

    for fragment in
        [
            """<Compile Include="../private.fs"/>"""
            """<Compile Include="../UserTiming/Native.fs"/>"""
            """<Compile Include="../../src/Secret.fs" Link="Secret.fs"/>"""
            """<Compile Include="../UserTiming/Native.fs" Link="../Native.fs"/>"""
            """<Compile Include="../UserTiming/Native.fs" Link="Native.fs"/><Compile Include="Native.fs"/>"""
        ] do
        reject (fun () -> compile fragment |> ignore)

    let content name =
        contents (xml ($"""<None Include="{name}" CopyToOutputDirectory="PreserveNewest"/><None Include="unused.txt"/>"""))

    check
        (content "Assets/Ahem.ttf" = [ "Assets/Ahem.ttf", "PreserveNewest" ]
         && contents (xml "") = [])
        "Font output metadata changed."

    for name in [ "../Ahem.ttf"; "/tmp/Ahem.ttf"; "Assets/../../Ahem.ttf"; "C:/Ahem.ttf" ] do
        reject (fun () -> content name |> ignore)

    let files =
        Map
            [
                "package.json", "{}"
                "package-lock.json", "{}"
                "browser.mjs", "import './pixels.mjs';"
                "pixels.mjs", "export function pixels() {}"
            ]

    let stage (inputs: Map<string, string>) =
        browserRuntime (fun path -> Encoding.UTF8.GetBytes (inputs[path.Substring ("tests/NativeApi.Conformance/".Length)])) dir

    stage files

    for KeyValue (name, expected) in files do
        check (File.ReadAllText (Path.Combine (dir, name)) = expected) ("Incorrect staged file " + name)

    reject (fun () -> stage (files.Add ("browser.mjs", "import '../outside.mjs'")))

    for entry in [ "let main _ =\n"; "let main args =\n" ] do
        let orig = "[<EntryPoint>]\n" + entry + "    original ()\n"
        let patched = instrument orig
        check (patched = orig.Replace (entry, entry + "    OfficialTraceProbe.verify ()\n")) "Incorrect trace instrumentation."
        reject (fun () -> instrument (orig + orig) |> ignore)
        reject (fun () -> instrument patched |> ignore)

    reject (fun () -> instrument "let main unsupported =\n" |> ignore)

let private profiles root =
    let dir = Path.Combine (root, "tests/native-packages")

    for file in Directory.GetFiles (dir, "shared-api-*.json") do
        validate (NativePackages.read file)

    let load () =
        NativePackages.read (Path.Combine (dir, "shared-api-0.1.8.json"))

    let old = NativePackages.read (Path.Combine (dir, "shared-api-0.1.2.json"))
    let newer = NativePackages.read (Path.Combine (dir, "shared-api-0.1.3.json"))

    check
        (counts old "native" = 685
         && counts old "browser" = 685
         && counts newer "native" = 1086
         && counts newer "browser" = 1099
         && old["source_commit"].ToString()
            <> newer["source_commit"].ToString())
        "Pinned release assertion totals changed."

    newer["module_assertions"].["browser"].AsObject().["C09"] <- number 41
    reject (fun () -> validate newer)

    let refs =
        XDocument.Parse (
            "<Project>"
            + String.concat "" (packageItems old "browser" ".Traced")
            + "</Project>"
        )

    let entries =
        refs.Descendants (XName.Get "PackageReference")
        |> Seq.filter (fun e -> not (isNull (e.Attribute (XName.Get "Include"))))
        |> Seq.map (fun e -> e.Attribute(XName.Get "Include").Value, e)
        |> Map.ofSeq

    check
        (entries["Ranvier.Dom.Traced"].Attribute(XName.Get "ExcludeAssets").Value = "all"
         && entries["Fable.Ranvier.Dom.Traced"].Attribute(XName.Get "Version").Value = "[0.1.0-alpha.11]"
         && not (entries.ContainsKey "Ranvier.Dom"))
        "Incorrect traced browser references."

    for label in
        [
            " A11"
            "A11 "
            "A11  UNSUPPORTED"
            "A11\tUNSUPPORTED"
            "A11\nUNSUPPORTED"
            "A11 unsupported"
            "../A11"
            "/A11"
            "A11/"
            "A11\\UNSUPPORTED"
        ] do
        let p = load ()
        let groups = p["module_assertions"].["native"].AsObject()
        let n = groups["H02"].DeepClone()
        groups.Remove ("H02") |> ignore
        groups[label] <- n
        reject (fun () -> validate p)

    let p = load ()
    p["source_commit"] <- str "main"
    reject (fun () -> validate p)

    for target in [ "native"; "browser" ] do
        let p = load ()
        let groups = p["module_assertions"].[target].AsObject()
        let kind = target.ToUpperInvariant () + "_API "

        let logs =
            [
                for kv in groups ->
                    kind
                    + kv.Key
                    + " PASS assertions="
                    + kv.Value.ToString ()
            ]

        let suffix =
            if target = "native" then
                [
                    "NATIVE_API C04 LIFETIME PASS assertions="
                    + p["native_lifetime_assertions"].ToString()
                    "NATIVE_API TEARDOWN PASS"
                    "OFFICIAL_TRACE_METADATA PASS expected=False assemblies=5"
                ]
            else
                [
                    "BROWSER_API C03 CONTEXT PASS assertions="
                    + p["browser_context_assertions"].ToString()
                    + " oracle="
                    + p["css_escape_oracle"].ToString()
                ]

        let output lines =
            String.concat "\n" (lines @ [ kind + "D09 TAB PASS" ] @ suffix)

        verifyAssertions (output logs) target "normal" p

        let replace source replacement =
            logs
            |> List.collect (fun line -> if line = source then replacement else [ line ])
            |> output

        let a, b =
            groups
            |> Seq.filter (fun kv ->
                kv.Key <> "D11_VIEW_HYPERLINKS"
                && kv.Value.GetValue<int>() > 1)
            |> Seq.take 2
            |> Seq.toArray
            |> fun a -> a[0], a[1]

        let fmt k (v: int) =
            kind
            + k
            + " PASS assertions="
            + v.ToString (Globalization.CultureInfo.InvariantCulture)

        let original kv =
            fmt (fst kv) (snd kv)

        let first, second =
            (a.Key, a.Value.GetValue<int>()), (b.Key, b.Value.GetValue<int>())

        reject (fun () -> verifyAssertions (replace (original first) [ fmt a.Key 1; fmt a.Key (snd first - 1) ]) target "normal" p)

        reject (fun () ->
            verifyAssertions
                ((output logs).Replace(original first, fmt a.Key (snd first + 1)).Replace(original second, fmt b.Key (snd second - 1)))
                target
                "normal"
                p)

        reject (fun () ->
            verifyAssertions
                ((output logs).Replace("D11_VIEW_HYPERLINKS PASS assertions=50", "D11_VIEW_HYPERLINKS PASS assertions=49"))
                target
                "normal"
                p)

let private peAndExecution dir =
    let image = Array.zeroCreate<byte> 512

    let put i (bytes: byte[]) =
        Array.Copy (bytes, 0, image, i, bytes.Length)

    put 0 [| 77uy; 90uy |]
    put 60 (BitConverter.GetBytes 128)
    put 128 (BitConverter.GetBytes 0x4550)
    put 132 (BitConverter.GetBytes 0x8664us)
    put 148 (BitConverter.GetBytes 240us)
    put 152 (BitConverter.GetBytes 0x20bus)
    put 260 (BitConverter.GetBytes 16)

    let publish =
        Directory.CreateDirectory(Path.Combine (dir, "published-aot")).FullName

    let exe = Path.Combine (publish, "OfficialViewConsumer.exe")
    File.WriteAllBytes (exe, image)

    reject (fun () ->
        verifyAot "Publish succeeded. Apphost copied." exe
        |> ignore)

    let proof = verifyAot "  Generating native code\n" exe

    check
        (proof["sha256"].ToString() = hash image
         && proof["bytes"].GetValue<int>() = image.Length
         && proof["clr_directory"].ToJsonString() = "[0,0]")
        "Incorrect PE receipt."

    let log =
        "Generating native code\nNATIVE_API D11_VIEW_HYPERLINKS PASS assertions=50\nNATIVE_API C04 LIFETIME PASS assertions=2\nNATIVE_API TEARDOWN PASS\nNATIVE_API D09 TAB PASS\nOFFICIAL_TRACE_METADATA PASS expected=False assemblies=5"

    for bad, expected in
        [
            "", [ "build"; "win-x64"; "jit"; "publish"; "published-aot"; "aot" ]
            "win-x64", [ "build"; "win-x64" ]
            "published-aot", [ "build"; "win-x64"; "jit"; "publish"; "published-aot" ]
        ] do
        let events = ResizeArray<string>()

        let run label _ args =
            events.Add label

            if label = "jit" then
                check (List.contains "--no-build" args) "JIT rebuilt after payload verification."

            log

        let verify (path: string) =
            let name = Path.GetFileName path
            events.Add name
            check (bad <> name) "Corrupt payload."

        let act () =
            executeNative
                run
                verify
                "Consumer.fsproj"
                (fun path -> Path.Combine (dir, path))
                "normal"
                (JsonNode.Parse """{"shared_assertions":50,"native_lifetime_assertions":2}""")
            |> ignore

        if bad = "" then act () else reject act
        check (List.ofSeq events = expected) "Unexpected payload verification order."

    put 376 (BitConverter.GetBytes 100)
    File.WriteAllBytes (exe, image)
    reject (fun () -> verifyAot "Generating native code" exe |> ignore)

let private restoredPackages dir =
    let commit = System.String ('a', 40)

    let folder =
        Directory.CreateDirectory(Path.Combine (dir, "packages", "ranvier.view", "0.1.2")).FullName

    File.WriteAllText (Path.Combine (folder, ".nupkg.metadata"), """{"source":"https://api.nuget.org/v3/index.json"}""")
    let nuspec = Path.Combine (folder, "view.nuspec")

    File.WriteAllText (
        nuspec,
        "<package><metadata><repository url=\"https://github.com/ranvier-org/Ranvier.View.NET.git\" commit=\""
        + commit
        + "\"/></metadata></package>"
    )

    let libs =
        JsonNode.Parse """{"libraries":{"Ranvier.View/0.1.2":{"type":"package","path":"ranvier.view/0.1.2"}}}"""

    verifyRestore dir "normal" "" "native" commit libs
    reject (fun () -> verifyRestore dir "normal" "" "native" (System.String ('b', 40)) libs)
    reject (fun () -> verifyRestore dir "traced" ".Traced" "native" commit libs)

    let assets =
        JsonNode.Parse
            """{"libraries":{},"targets":{"net10.0":{"Ranvier.Dom/0.1":{"compile":{"lib/net10.0/_._":{}}},"Fable.Ranvier.Dom/0.1":{"compile":{"lib/net10.0/Ranvier.Dom.dll":{}}}}}}"""

    verifyRestore dir "normal" "" "browser" commit assets
    assets["targets"].["net10.0"].["Ranvier.Dom/0.1"].["compile"].AsObject().["lib/net10.0/Ranvier.Dom.dll"] <- JsonObject ()
    reject (fun () -> verifyRestore dir "normal" "" "browser" commit assets)

let private supervision dir =
    let steps = JsonArray ()
    let procEnv = environment dir false
    let before = Environment.GetEnvironmentVariable ("MSBUILDDISABLENODEREUSE")
    let env = Map.ofList procEnv

    check
        (env["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0"
         && env["MSBUILDDISABLENODEREUSE"] = "1"
         && env["NUGET_PACKAGES"] = Path.Combine (dir, "packages")
         && Environment.GetEnvironmentVariable ("MSBUILDDISABLENODEREUSE") = before)
        "Child environment was not isolated."

    let python = if OperatingSystem.IsWindows () then "python" else "python3"
    let run = runLogged dir procEnv
    let bytes = [| 102uy; 0uy; 255uy; 13uy; 10uy; 65uy; 10uy |]
    let uncancelled = CancellationToken.None

    let child time label exe args raw =
        run time uncancelled steps label exe args raw

    child 10 "git-init" "git" [ "init"; "-q" ] false
    |> ignore

    File.WriteAllBytes (Path.Combine (dir, "fixture.bin"), bytes)

    let oid =
        Encoding.UTF8.GetString(child 10 "object" "git" [ "hash-object"; "-w"; "fixture.bin" ] true).Trim()

    let raw = child 10 "blob" "git" [ "cat-file"; "blob"; oid ] true

    check
        (raw = bytes
         && File.ReadAllBytes (Path.Combine (dir, "blob.log")) = bytes)
        "Binary Git extraction altered bytes."

    let log =
        child 17 "unicode" python [ "-X"; "utf8"; "-c"; "print('Playwright progress: ████████')" ] false
        |> Encoding.UTF8.GetString

    let last () =
        steps[steps.Count - 1]

    check
        (log.Trim () = "Playwright progress: ████████"
         && (last ()).["status"].ToString() = "passed"
         && (last ()).["exit_code"].GetValue<int>() = 0
         && (last ()).["duration_seconds"].GetValue<float>()
            >= 0.)
        "Unicode child output or success receipt changed."

    reject (fun () -> child 0 "invalid" python [] false |> ignore)

    reject (fun () ->
        child 10 "nonzero" python [ "-c"; "print('failure-output');raise SystemExit(23)" ] false
        |> ignore)

    check
        ((last ()).["status"].ToString() = "failed"
         && (last ()).["exit_code"].GetValue<int>() = 23
         && File.ReadAllText(Path.Combine (dir, "nonzero.log")).Contains("failure-output"))
        "Incorrect failure receipt."

    let alive pid =
        try
            use proc = Process.GetProcessById (pid)

            let stat =
                "/proc/"
                + pid.ToString (Globalization.CultureInfo.InvariantCulture)
                + "/stat"

            not proc.HasExited
            && not (
                File.Exists (stat)
                && File.ReadAllText(stat).Contains(") Z ")
            )
        with :? ArgumentException ->
            false

    for interrupted in [ false; true ] do
        let label = if interrupted then "interrupted" else "timed_out"

        let code =
            "import pathlib,subprocess,sys,time,os; p=subprocess.Popen([sys.executable,'-c','import time;time.sleep(60)']);print('parent-ready',flush=True);pathlib.Path('"
            + label
            + ".pids').write_text(str(os.getpid())+' '+str(p.pid));time.sleep(60)"

        let args = [ "-c"; code ]
        use token = new CancellationTokenSource ()
        let pidsFile = Path.Combine (dir, label + ".pids")

        let cancel =
            if interrupted then
                Task.Run (
                    System.Action (fun () ->
                        if SpinWait.SpinUntil ((fun () -> File.Exists pidsFile), 5000) then
                            token.Cancel ())
                )
            else
                Task.CompletedTask

        let deadline = if interrupted then 10 else 2

        reject (fun () ->
            run deadline token.Token steps label python args false
            |> ignore)

        cancel.GetAwaiter().GetResult()
        let receipt = last ()

        check
            (receipt["status"].ToString() = label
             && receipt["timeout_seconds"].GetValue<int>() = deadline
             && receipt["command"].ToJsonString() = (strings (python :: args)).ToJsonString()
             && receipt["duration_seconds"].GetValue<float>() > 0.)
            "Incorrect process interruption receipt."

        let reason =
            if interrupted then
                "interruption_reason"
            else
                "timeout_reason"

        check
            (not (String.IsNullOrWhiteSpace (receipt[reason].ToString()))
             && (interrupted
                 || receipt[reason].ToString().Contains("2")))
            "Missing process shutdown reason."

        check (File.ReadAllText(Path.Combine (dir, label + ".log")).Contains("parent-ready")) "Partial child output was lost."

        let pids =
            File.ReadAllText(pidsFile).Split(' ')
            |> Array.map int

        check (SpinWait.SpinUntil ((fun () -> not (Array.exists alive pids)), 5000)) "Owned child tree is still alive."

let commandFor root =
    command "shared-api-controls" {
        description "Verify published fixture profiles, package provenance, process supervision and payload ordering"

        stage "exercise fixture contracts" {
            Proc.ofAsync (
                async {
                    let dir = Directory.CreateTempSubdirectory("ranvier-shared-api-controls-").FullName

                    try
                        fixtureInputs dir
                        profiles root
                        restoredPackages dir
                        peAndExecution dir
                        supervision dir
                    finally
                        for file in Directory.EnumerateFiles (dir, "*", SearchOption.AllDirectories) do
                            let attributes = File.GetAttributes file

                            if attributes.HasFlag FileAttributes.ReadOnly then
                                File.SetAttributes (file, attributes &&& (~~~FileAttributes.ReadOnly))

                        Directory.Delete (dir, true)
                }
            )

            let python = if OperatingSystem.IsWindows () then "python" else "python3"
            Cmd.exec python [ "-I"; "tests/native-packages/test_published_shared_api.py" ]
        }
    }
