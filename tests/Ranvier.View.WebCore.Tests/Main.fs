module Ranvier.View.WebCore.Tests.Main

open System
open Expecto

[<EntryPoint>]
let main argv =
    // The conformance cases include the dump checks.
    Ranvier.View.Dom.Debug.enable ()

    let run () =
        if argv = [| "--bench-vb3" |] then
            Support.onHostThread HostBenchmarks.run
            0
        elif argv = [| "--cleanup-egl" |] then
            let checks = Support.onHostThread CleanupFaultChecks.runEgl
            Console.WriteLine ("EGL_CLEANUP_CHECKS=" + checks.ToString ())
            0
        elif argv = [| "--accessibility-linux" |] then
            let checks = Support.onHostThread AtspiWindowChecks.run
            Console.WriteLine ("ATSPI_WINDOW_CHECKS=" + checks.ToString ())
            0
        else
            runTestsInAssemblyWithCLIArgs [ Sequenced ] argv

    // WebKit on macOS owns the process's main thread, and SDL's windows need it too: test bodies run there.
    if OperatingSystem.IsMacOS () then
        Support.serveOnThisThread run
    else
        run ()
