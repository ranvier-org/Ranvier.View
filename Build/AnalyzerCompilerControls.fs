module Ranvier.View.Build.AnalyzerCompilerControls

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open Ranvier.Build

let private check condition message =
    if not condition then
        invalidOp message

let private hash (bytes: byte[]) =
    Convert.ToHexStringLower (SHA256.HashData bytes)

let private bytes (s: string) =
    Encoding.UTF8.GetBytes s

let private rejects (reason: string) operation =
    let failure =
        try
            operation ()
            None
        with error ->
            Some error.Message

    check
        (failure
         |> Option.exists (fun m -> m.Contains (reason, StringComparison.OrdinalIgnoreCase)))
        ("Expected rejection: "
         + reason
         + ". Got "
         + defaultArg failure "success")

let private patchControls host temp =
    let pin =
        JsonNode.Parse (File.ReadAllText (Path.Combine (host, "vendor-spec.json")))

    let manifest =
        JsonNode.Parse (File.ReadAllText (Path.Combine (host, "compiler-sources.json")))

    let real = File.ReadAllBytes (Path.Combine (host, "compiler.patch"))
    check (hash real = pin["sourceGuardSha256"].GetValue<string>()) "Actual compiler patch hash differs."

    let names =
        (AnalyzerCompiler.patchFiles (Encoding.UTF8.GetString real)).Keys
        |> Set.ofSeq

    check
        (names = Set.ofSeq AnalyzerCompiler.patched.Keys
         && names
            |> Set.forall (fun n -> manifest["gitBlobs"].AsObject().ContainsKey n))
        "Reviewed patch and manifest paths differ."

    let a, b = "src/A.fs", "src/B.fsi"

    let oldA, newA =
        "line1\nline2\nline3\nline4\nline5\nline6\nline7\nline8\n", "line1\nLINE2\nline3\nline4\nline5\nline6\nline8\n"

    let oldB, newB = "x\ny\n", "x\ny\nz\n"

    let patch =
        "--- a/src/A.fs\n+++ b/src/A.fs\n@@ -1,3 +1,3 @@\n line1\n-line2\n+LINE2\n line3\n@@ -6,3 +6,2 @@\n line6\n-line7\n line8\n--- a/src/B.fsi\n+++ b/src/B.fsi\n@@ -1,2 +1,3 @@\n x\n y\n+z\n"

    let src = Directory.CreateDirectory(Path.Combine (temp, "source")).FullName

    Directory.CreateDirectory (Path.Combine (src, "src"))
    |> ignore

    let approved = Map [ a, hash (bytes newA); b, hash (bytes newB) ]

    let run text originalA originalB expected =
        let blobs = JsonObject ()

        for n, s in [ a, originalA; b, originalB ] do
            blobs[n] <- JsonValue.Create (AnalyzerCompiler.gitBlob (bytes s))

        AnalyzerCompiler.apply src blobs (bytes text) (hash (bytes text)) expected

    let reset x y =
        File.WriteAllBytes (Path.Combine (src, a), bytes x)
        File.WriteAllBytes (Path.Combine (src, b), bytes y)

    reset oldA oldB
    run patch oldA oldB approved
    run patch oldA oldB approved

    check
        (File.ReadAllText (Path.Combine (src, a)) = newA
         && File.ReadAllText (Path.Combine (src, b)) = newB)
        "Multiple hunks did not produce the reviewed files."

    reset (oldA + "changed\n") oldB
    rejects "original Git blob" (fun () -> run patch oldA oldB approved)
    reset oldA (oldB + oldB)
    rejects "not unique" (fun () -> run patch oldA (oldB + oldB) approved)
    reset oldA oldB
    rejects "reviewed bytes" (fun () -> run patch oldA oldB (Map.add b "incorrect" approved))
    rejects "reviewed patched sources" (fun () -> run patch oldA oldB (Map.remove b approved))
    rejects "patch" (fun () -> run (patch.Replace ("@@ -1,3 +1,3 @@", "@@ -1,3 +1,4 @@")) oldA oldB approved)

let private processControls temp =
    let executable = if OperatingSystem.IsWindows () then "python" else "python3"
    let script = Path.Combine (temp, "compiler-parent.py")

    File.WriteAllLines (
        script,
        [|
            "import os, sys, subprocess, time"
            "from pathlib import Path"
            "p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(45)'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)"
            "Path('compiler-tree.txt').write_text(str(os.getpid()) + ' ' + str(p.pid))"
            "time.sleep(45)"
        |]
    )

    let pids = Path.Combine (temp, "compiler-tree.txt")

    let getProcess pid =
        try
            Some (Process.GetProcessById pid)
        with :? ArgumentException ->
            None

    let alive pid =
        match getProcess pid with
        | Some child -> use p = child in not p.HasExited
        | None -> false

    for denial in [ false; true ] do
        File.Delete pids

        let info =
            ProcessStartInfo (
                executable,
                WorkingDirectory = temp,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        info.ArgumentList.Add script
        let report = JsonObject ()

        let terminate (proc: Process) =
            if denial then
                invalidOp "Controlled tree cleanup failure."

            proc.Kill (true)

        let timer = Stopwatch.StartNew ()

        try
            rejects (if denial then "cleanup is unproven" else "deadline") (fun () -> AnalyzerCompiler.supervise temp info 3000 terminate report)
            check (timer.Elapsed < TimeSpan.FromSeconds 15.) "Tree cleanup exceeded its bound."

            let ids =
                (File.ReadAllText pids).Split(' ')
                |> Array.map Int32.Parse

            check (not (alive ids[0])) "Compiler parent survived termination."
            check (alive ids[1] = denial) "Unexpected descendant termination result."
            check (report.ContainsKey ("processTreeTerminationError") = denial) "Compiler termination evidence is incomplete."
        finally
            if File.Exists pids then
                for value in (File.ReadAllText pids).Split(' ') do
                    match getProcess (Int32.Parse value) with
                    | None -> ()
                    | Some child ->
                        use p = child

                        if not p.HasExited then
                            p.Kill (true)
                            p.WaitForExit (10000) |> ignore

let commandFor root =
    command "analyzer-compiler-controls" {
        description "Verify the compiler patch pins and bounded process supervision"

        stage "qualify the compiler producer" {
            Proc.ofAsync (
                async {
                    let temp = Directory.CreateTempSubdirectory ("ranvier-compiler-controls-")

                    try
                        patchControls (Path.Combine (root, "tools/Ranvier.Analyzers.Host")) temp.FullName

                        if OperatingSystem.IsWindows () then
                            processControls temp.FullName
                    finally
                        temp.Delete (true)
                }
            )
        }
    }
