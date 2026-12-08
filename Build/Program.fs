module Ranvier.View.Build.Program

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

let nodeTool name arguments =
    if OperatingSystem.IsWindows () then
        Cmd.exec "cmd.exe" ("/d" :: "/c" :: (name + ".cmd") :: arguments)
    else
        Cmd.exec name arguments

module Spec =
    let root =
        let rec find (dir: DirectoryInfo) =
            if File.Exists (Path.Combine (dir.FullName, "Ranvier.View.slnx")) then
                dir.FullName
            elif isNull dir.Parent then
                failwith "Could not locate Ranvier.View.slnx."
            else
                find dir.Parent

        find (DirectoryInfo AppContext.BaseDirectory)

    /// The packed libraries in dependency order. Each packs untraced and again as its `.Traced` package.
    let sources =
        [
            "src/Ranvier.View/Ranvier.View.fsproj"
            "src/Ranvier.View.Preview/Ranvier.View.Preview.fsproj"
            "src/Ranvier.View.Dom/Ranvier.View.Dom.fsproj"
            "src/Ranvier.View.Anime/Ranvier.View.Anime.fsproj"
            "src/Fable.Ranvier.View.Anime/Fable.Ranvier.View.Anime.fsproj"
            "src/Ranvier.View.WebCore/Ranvier.View.WebCore.fsproj"
            "src/Ranvier.View.WebCore.Sdl/Ranvier.View.WebCore.Sdl.fsproj"
            "src/Ranvier.View.WebCore.Hmr/Ranvier.View.WebCore.Hmr.fsproj"
        ]

    let analyzers = "tools/Ranvier.Analyzers/Ranvier.Analyzers.fsproj"

    /// The projects `analyze` checks, by group. Fable-only projects are left out.
    let analyzedGroups =
        [
            "library", [ "src/Fable.Ranvier/Fable.Ranvier.fsproj" ]
            "view",
            [
                "src/Ranvier.View/Ranvier.View.fsproj"
                "src/Ranvier.View.Dom/Ranvier.View.Dom.fsproj"
                "src/Ranvier.View.Anime/Ranvier.View.Anime.fsproj"
                "experiments/Ranvier.View.Arms/Ranvier.View.Arms.fsproj"
                "examples/Fable.Ranvier.Playground/Playground.fsproj"
                "examples/Fable.Ranvier.Playground/tests/DomTests.fsproj"
                "docs/samples/view/Ranvier.Docs.ViewSamples.fsproj"
            ]
            "examples",
            [
                "examples/Ranvier.Motion/Motion.fsproj"
                "examples/Ranvier.Motion/Server/ServerChecks.fsproj"
                "examples/Ranvier.Motion/tests/MotionTests.fsproj"
                "examples/Ranvier.Hydration/Shared.fsproj"
                "examples/Ranvier.Hydration/Server/Server.fsproj"
            ]
        ]

    /// The browser examples the docs site copies under examples/.
    let browserExamples =
        [
            "examples/Ranvier.Motion"
            "examples/Fable.Ranvier.Playground"
            "examples/Ranvier.Hydration"
        ]

    let groups = [ "all"; "view"; "sugar"; "motion"; "hydration"; "arms"; "analyzers" ]

    /// The runtime identifier of the trimmed publish check: this machine's platform.
    let trimRuntime =
        if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
            "win-x64"
        elif RuntimeInformation.IsOSPlatform OSPlatform.OSX then
            "osx-arm64"
        else
            "linux-x64"

/// Runs `file` with `arguments` in the repository root and returns its standard output; a non-zero exit fails.
let capture (file: string) (arguments: string list) : string =
    let info =
        ProcessStartInfo (file, WorkingDirectory = Spec.root, RedirectStandardOutput = true, UseShellExecute = false)

    for argument in arguments do
        info.ArgumentList.Add argument

    use proc = Process.Start info
    let output = proc.StandardOutput.ReadToEnd ()
    proc.WaitForExit ()

    if proc.ExitCode <> 0 then
        Console.Error.Write output
        failwith $"""{file} {String.Join (" ", arguments)} exited with {proc.ExitCode.ToString ()}"""

    output

module Options =
    let watch = Opt.flag "--watch" |> Opt.alias "-w"

    let group =
        Opt.choices "--group" (Spec.groups |> List.map (fun name -> name, name))
        |> Opt.def "all"
        |> Opt.description "View checks to run (default: all)"

    let analyzeGroups =
        Opt.strings "--group"
        |> Opt.validate (fun groups ->
            match
                groups
                |> List.tryFind (fun group -> not (List.contains group (List.map fst Spec.analyzedGroups)))
            with
            | Some name -> Error ("Unknown analyzer group " + name)
            | None -> Ok ())
        |> Opt.description "The analyzed project groups; every group when omitted"

    let analyzeBuild =
        Opt.flag "--build"
        |> Opt.description "Builds the analyzed projects first"

    let dryFormat =
        Opt.flag "--dry-format"
        |> Opt.description "Check formatting without rewriting files"

    let dryPublish =
        Opt.flag "--dry-publish"
        |> Opt.description "Build and pack without uploading packages"

    let ranvierRoot =
        Opt.string "--ranvier-root"
        |> Opt.def (Path.GetFullPath (Path.Combine (Spec.root, "../Ranvier")))
        |> Opt.description "Path to the sibling Ranvier repository"

    let withCss =
        Opt.flag "--with-css"
        |> Opt.description "Also use a sibling Ranvier.Css checkout"

    let ranvierCssRoot =
        Opt.string "--ranvier-css-root"
        |> Opt.def (Path.GetFullPath (Path.Combine (Spec.root, "../Ranvier.Css")))
        |> Opt.description "Path to the sibling Ranvier.Css repository (with --with-css)"

    let withAnime =
        Opt.flag "--with-anime"
        |> Opt.description "Also use a sibling Ranvier.Anime checkout"

    let ranvierAnimeRoot =
        Opt.string "--ranvier-anime-root"
        |> Opt.def (Path.GetFullPath (Path.Combine (Spec.root, "../Ranvier.Anime")))
        |> Opt.description "Path to the sibling Ranvier.Anime repository (with --with-anime)"

let perform action =
    Proc.ofAsync (async { return action () })

module Stages =
    let restoreTools = Dotnet.Stages.restoreToolsIsolated Spec.root

    let restore =
        input {
            let! quick = Dotnet.Opts.quick
            and! config = Dotnet.Opts.configuration

            return
                stage "restore" {
                    when' (not quick)
                    restoreTools
                    stage "restore solution" { cmd $"dotnet restore Ranvier.View.slnx -p:Configuration={config}" }
                }
        }

    let build =
        input {
            let! config = Dotnet.Opts.configuration

            return
                stage "build" {
                    for project in Spec.sources @ [ Spec.analyzers ] do
                        stage $"build {project}" { cmd $"dotnet build {project} -c {config} -m:1 --no-restore" }
                }
        }

    let buildSolution =
        input {
            let! config = Dotnet.Opts.configuration
            return stage "build solution" { cmd $"dotnet build Ranvier.View.slnx -c {config} --no-restore" }
        }

    let format =
        input {
            let! check = Options.dryFormat

            return
                stage "format" {
                    perform (fun () ->
                        // Tracked sources in batches, so each command stays under the Windows command-line limit.
                        let files =
                            (capture "git" [ "ls-files"; "-z"; "--"; "*.fs" ]).Split(char 0, StringSplitOptions.RemoveEmptyEntries)
                            |> Array.toList

                        let batches = files |> List.chunkBySize 150

                        for batch in batches do
                            let arguments =
                                [ "fantomas" ]
                                @ batch
                                @ (if check then [ "--check" ] else [])

                            capture "dotnet" arguments |> ignore)
                }
        }

    /// Installs a directory's pinned npm packages, unless `--quick`.
    let npm (directory: string) =
        input {
            let! quick = Dotnet.Opts.quick

            return
                stage $"npm ci in {directory}" {
                    when' (not quick)
                    workdir (Path.Combine (Spec.root, directory))
                    nodeTool "npm" [ "ci" ]
                }
        }

    /// Installs Playwright's Chromium for a directory's npm package, unless `--quick`.
    let chromium (directory: string) =
        let directory = Path.Combine (Spec.root, directory)

        let installer =
            Path.GetRelativePath(directory, Path.Combine (Spec.root, "tools/install-chromium.mjs")).Replace('\\', '/')

        input {
            let! quick = Dotnet.Opts.quick

            return
                stage "install Chromium" {
                    when' (not quick)
                    workdir directory
                    cmd $"node {installer}"
                }
        }

    /// The view layer: the .NET representation checks, the docs samples, the preview package tests, the playground's jsdom and Chromium suites,
    /// and the conformance cases on the DOM twin compared with the jsdom artefacts.
    let view =
        input {
            let! npm = npm "examples/Fable.Ranvier.Playground"
            and! chromium = chromium "examples/Fable.Ranvier.Playground"

            return
                stage "view" {
                    stage "representation checks" {
                        cmd $"dotnet run --project experiments/Ranvier.View.Checks/RepresentationChecks.fsproj -c Release"
                    }

                    stage "docs view samples" {
                        cmd $"dotnet run --project docs/samples/view/Ranvier.Docs.ViewSamples.fsproj -c Release"

                        Cmd.exec
                            "dotnet"
                            [
                                "run"
                                "--project"
                                "Build/Checks/Samples/Samples.fsproj"
                                "-c"
                                "Release"
                                "--"
                                "--check"
                            ]
                    }

                    stage "preview package tests" { cmd $"dotnet test tests/Ranvier.View.Preview.Tests -c Release" }

                    stage "preview frame and session tests" {
                        workdir (Path.Combine (Spec.root, "fable/Ranvier.View.Preview.Tests"))
                        nodeTool "npm" [ "test" ]
                    }

                    npm
                    chromium

                    stage "playground tests" {
                        workdir (Path.Combine (Spec.root, "examples/Fable.Ranvier.Playground"))
                        nodeTool "npm" [ "test" ]
                    }

                    stage "conformance cases on the twin" { cmd $"dotnet test tests/Ranvier.View.Twin.Tests -c Release" }

                    stage "compare the jsdom and twin artefacts" {
                        workdir (Path.Combine (Spec.root, "examples/Fable.Ranvier.Playground"))
                        cmd $"node tests/conformance-diff.mjs"
                    }
                }
        }

    /// The DOM generator's gates: its output, the README samples and the generated usage types.
    let sugar =
        input {
            let! npm = npm "tools/Ranvier.Dom.Generate"

            return
                stage "view sugar" {
                    npm

                    Cmd.exec
                        "dotnet"
                        [
                            "run"
                            "--project"
                            "Build/Checks/DomGenerator/DomGenerator.fsproj"
                            "-c"
                            "Release"
                        ]

                    Cmd.exec "dotnet" [ "run"; "--project"; "Build/Checks/DomDocs/DomDocs.fsproj"; "-c"; "Release" ]
                    Cmd.exec "dotnet" [ "run"; "--project"; "Build/Checks/DomTypes/DomTypes.fsproj"; "-c"; "Release" ]
                }
        }

    /// The Ranvier.View.Anime parts under jsdom with their server twins, and the Motion example pages.
    let motion =
        input {
            let! partsNpm = npm "fable/Ranvier.View.Anime.Tests"
            and! examplesNpm = npm "examples/Ranvier.Motion"
            and! chromium = chromium "examples/Ranvier.Motion"

            return
                stage "motion" {
                    partsNpm

                    stage "Motion part tests" {
                        workdir (Path.Combine (Spec.root, "fable/Ranvier.View.Anime.Tests"))
                        nodeTool "npm" [ "test" ]
                    }

                    stage "server renders against their twins" {
                        cmd $"dotnet run --project fable/Ranvier.View.Anime.Tests/Ranvier.View.Anime.Tests.fsproj -c Release"
                    }

                    examplesNpm
                    chromium

                    stage "Motion example tests" {
                        workdir (Path.Combine (Spec.root, "examples/Ranvier.Motion"))
                        nodeTool "npm" [ "test" ]
                        nodeTool "npm" [ "run"; "size:only" ]
                    }
                }
        }

    /// The server hydration example in Chromium and the alternative backend sources.
    let hydration =
        input {
            let! npm = npm "examples/Ranvier.Hydration"
            and! chromium = chromium "examples/Ranvier.Hydration"

            return
                stage "hydration" {
                    npm
                    chromium

                    stage "hydration example tests" {
                        workdir (Path.Combine (Spec.root, "examples/Ranvier.Hydration"))
                        nodeTool "npm" [ "test" ]
                    }

                    stage "alternative backends" {
                        cmd $"dotnet build docs/samples/server-backends/Oxpecker/Oxpecker.fsproj -c Release"
                        cmd $"dotnet build docs/samples/server-backends/Suave/Suave.fsproj -c Release"
                        cmd $"node docs/samples/server-backends/smoke.mjs"
                    }
                }
        }

    /// Arms.Match: the Fable plugin's tests, the discovery app on both targets, the jsdom suites, the bundle budget,
    /// Arms.Prepare on both runtime targets, and the trim annotation.
    let arms =
        input {
            let! npm = npm "examples/Fable.Ranvier.Playground"

            return
                stage "arms" {
                    // The plugin tests' source-map reader resolves @jridgewell/trace-mapping from the playground's packages.
                    npm

                    stage "plugin" {
                        cmd $"dotnet build experiments/Ranvier.View.Arms.FablePlugin/Ranvier.View.Arms.FablePlugin.fsproj -c Release"
                        perform (fun () -> ArmsPlugin.verify Spec.root false)
                    }

                    stage "discovery app on both targets" {
                        perform (fun () ->
                            let checks = "experiments/Ranvier.View.Arms/Checks/Discovery"

                            let net =
                                capture "dotnet" [ "run"; "--project"; $"{checks}/Discovery.fsproj"; "-c"; "Release" ]

                            capture
                                "dotnet"
                                [
                                    "fickl"
                                    $"{checks}/Discovery.fsproj"
                                    "--outDir"
                                    $"{checks}/out"
                                    "-c"
                                    "Release"
                                    "--noCache"
                                ]
                            |> ignore

                            let fable = capture "node" [ $"{checks}/out/Main.js" ]

                            let lines (text: string) =
                                text.Replace("\r\n", "\n").TrimEnd()

                            if lines net <> lines fable then
                                failwith $"The discovery app's output differs between .NET and Fable.\n.NET:\n{net}\nFable:\n{fable}"

                            if not ((File.ReadAllText (Path.Combine (Spec.root, checks, "out/Main.js"))).Contains "armsTag_L") then
                                failwith "The Fable output holds no lowered Arms.Match site (armsTag_L)."

                            for assembly in [ "Ranvier.View.Arms.FablePlugin.dll"; "Fable.AST.dll" ] do
                                if File.Exists (Path.Combine (Spec.root, checks, "bin/Release/net10.0", assembly)) then
                                    failwith $"{assembly} is in the .NET output of the discovery app.")
                    }

                    stage "arms suites" {
                        workdir (Path.Combine (Spec.root, "examples/Fable.Ranvier.Playground"))
                        nodeTool "npm" [ "run"; "test:arms" ]
                    }

                    stage "bundle budget" { cmd $"node experiments/Ranvier.View.Arms/Checks/size.mjs" }

                    stage "committed Chromium and heap results" {
                        cmd $"node experiments/Ranvier.View.Arms/Checks/chromium-gate.mjs"
                        cmd $"node --test experiments/Ranvier.View.Arms/Checks/pooled-interval.test.mjs"
                    }

                    stage "Arms.Prepare on net10.0 and net8.0" {
                        cmd
                            $"dotnet run --project experiments/Ranvier.View.Arms/Checks/DotnetCost/DotnetCost.fsproj -c Release -f net10.0 -- --prepare"

                        cmd
                            $"dotnet run --project experiments/Ranvier.View.Arms/Checks/DotnetCost/DotnetCost.fsproj -c Release -f net8.0 -- --prepare"
                    }

                    stage "trim annotation" { perform (fun () -> RuntimeChecks.trimCallSite Spec.root Spec.trimRuntime) }
                }
        }

    /// The analyzers' unit tests and the compiler facts the analyzers describe.
    let nativeApi =
        stage "shared native API conformance" { cmd $"dotnet run --project tests/NativeApi.Conformance/Native.fsproj -c Release" }

    let nativeApiBrowser =
        input {
            let! npm = npm "tests/NativeApi.Conformance"
            and! chromium = chromium "tests/NativeApi.Conformance"

            return
                stage "shared browser API conformance" {
                    npm
                    chromium
                    cmd $"dotnet restore tests/NativeApi.Conformance/Browser.fsproj -p:Configuration=Release"

                    cmd
                        $"dotnet fickl tests/NativeApi.Conformance/Browser.fsproj --outDir tests/NativeApi.Conformance/generated --configuration Release"

                    cmd $"node tests/NativeApi.Conformance/browser.mjs"
                }
        }

    let analyzerChecks =
        stage "analyzers" {
            cmd $"dotnet test tools/Ranvier.Analyzers.Tests -c Release"

            Cmd.exec
                "dotnet"
                [
                    "run"
                    "--project"
                    "Build/Checks/AnalyzerTruth/AnalyzerTruth.fsproj"
                    "-c"
                    "Release"
                ]
        }

    let testsWith (group: Input<string>) =
        input {
            let! group = group
            and! skip = Dotnet.Opts.skipTests

            and! groups =
                [
                    "view", view
                    "sugar", sugar
                    "motion", motion
                    "hydration", hydration
                    "arms", arms
                ]
                |> Input.traverse (fun (name, selection) -> Input.map (fun resolved -> name, resolved) selection)

            let chosen name =
                group = "all" || group = name

            return
                stage "view checks" {
                    when' (not skip)
                    stage "workflow scripts" { cmd $"node --test .github/scripts/contrib.test.cjs .github/scripts/tool-manifest.test.cjs" }

                    for name, selected in groups do
                        stage (name + " group") {
                            when' (chosen name)
                            selected
                        }

                    stage "analyzers group" {
                        when' (chosen "analyzers")
                        analyzerChecks
                    }
                }
        }

    let tests = testsWith Options.group
    let allTests = testsWith (Input.ret "all")

    /// Builds the analyzers, then runs them over the chosen `Spec.analyzedGroups` with every RAN code an error, writing a
    /// SARIF report per group to artifacts/analyzers. Without `--build`, the analyzed projects must be built already.
    let analyze =
        input {
            let! groups = Options.analyzeGroups
            and! build = Options.analyzeBuild

            let chosen =
                Spec.analyzedGroups
                |> List.filter (fun (name, _) -> List.isEmpty groups || List.contains name groups)

            return
                stage "analyze" {
                    stage "build analyzers" { cmd $"dotnet build {Spec.analyzers} -c Release -v q" }

                    for name, projects in chosen do
                        stage $"build the {name} projects" {
                            when' build

                            Cmd.exec
                                "dotnet"
                                [
                                    "new"
                                    "sln"
                                    "--format"
                                    "slnx"
                                    "--name"
                                    name
                                    "--output"
                                    "artifacts/analyzers/build"
                                    "--force"
                                ]

                            Cmd.exec
                                "dotnet"
                                ([ "sln"; $"artifacts/analyzers/build/{name}.slnx"; "add" ]
                                 @ projects)

                            Cmd.exec
                                "dotnet"
                                [
                                    "build"
                                    $"artifacts/analyzers/build/{name}.slnx"
                                    "-c"
                                    "Release"
                                    "-m"
                                    "-v"
                                    "q"
                                ]
                        }

                        stage $"run analyzers over the {name} projects" {
                            perform (fun () ->
                                Directory.CreateDirectory (Path.Combine (Spec.root, "artifacts/analyzers"))
                                |> ignore)

                            perform (fun () ->
                                let selection =
                                    capture
                                        "dotnet"
                                        [
                                            "msbuild"
                                            Spec.analyzers
                                            "-nologo"
                                            "-verbosity:quiet"
                                            "-property:Configuration=Release"
                                            "-target:SelectRanvierAnalyzerHost"
                                            "-getProperty:_RanvierAnalyzerHostPath,_RanvierAnalyzerRuntimeConfig"
                                        ]

                                use metadata = Text.Json.JsonDocument.Parse (selection)
                                let properties = metadata.RootElement.GetProperty ("Properties")
                                let host = properties.GetProperty("_RanvierAnalyzerHostPath").GetString()

                                let runtimeConfig =
                                    properties.GetProperty("_RanvierAnalyzerRuntimeConfig").GetString()

                                if
                                    String.IsNullOrWhiteSpace host
                                    || String.IsNullOrWhiteSpace runtimeConfig
                                then
                                    failwith "The restored Ranvier analyzer host did not supply its invocation paths."

                                let info =
                                    ProcessStartInfo ("dotnet", WorkingDirectory = Spec.root, UseShellExecute = false)

                                let arguments =
                                    ([ "exec"; "--runtimeconfig"; runtimeConfig; host; "--project" ]
                                     @ projects
                                     @ [
                                         "--exclude-files"
                                         "**/Generated/**"
                                         "--analyzers-path"
                                         "tools/Ranvier.Analyzers/bin/Release/net10.0"
                                         "-c"
                                         "Release"
                                         "--fail-on-type-errors"
                                         "--treat-as-error"
                                         "RAN*"
                                         "--code-root"
                                         "."
                                         "--report"
                                         $"artifacts/analyzers/ranvier-{name}.sarif"
                                     ])

                                for argument in arguments do
                                    info.ArgumentList.Add argument

                                use proc = Process.Start info
                                proc.WaitForExit ()

                                if proc.ExitCode <> 0 then
                                    failwith $"The owned Ranvier analyzer host exited with {proc.ExitCode.ToString ()} for {name}.")
                        }
                }
        }

    let packWith (traced: bool) =
        input {
            let! config = Dotnet.Opts.configuration
            let label = if traced then "traced" else "untraced"

            return
                stage $"pack {label} libraries" {
                    for project in Spec.sources do
                        stage $"pack {label} {project}" {
                            if traced then
                                cmd $"dotnet pack {project} -c {config} -p:RanvierTrace=true -m:1 -o bin"
                            else
                                cmd $"dotnet pack {project} -c {config} --no-build --no-restore -o bin"
                        }
                }
        }

    /// <summary>Packs the libraries, their <c>.Traced</c> variants and the analyzers.</summary>
    /// <remarks>The traced packs restore and build again after every untraced pack.</remarks>
    let pack =
        input {
            let! clean =
                Input.ret (
                    stage "clean package artifacts" {
                        perform (fun () ->
                            let output = Path.Combine (Spec.root, "bin")

                            if Directory.Exists output then
                                for pattern in [ "*.nupkg"; "*.snupkg" ] do
                                    for path in Directory.EnumerateFiles (output, pattern) do
                                        File.Delete path)
                    }
                )

            and! untraced = packWith false
            and! traced = packWith true
            and! config = Dotnet.Opts.configuration

            return
                stage "pack" {
                    clean
                    untraced
                    stage "pack analyzers" { cmd $"dotnet pack {Spec.analyzers} -c {config} --no-build --no-restore -o bin" }
                    traced
                }
        }

    let publish =
        input {
            let! key = Cohort.Opts.nugetApiKey
            and! dry = Options.dryPublish

            return
                stage "publish" {
                    when' (not dry)

                    stage "push (requires NUGET_API_KEY or --nuget-key)" {
                        failIfSkipped
                        when' key.IsSome

                        cmd $"dotnet nuget push bin/*.nupkg --source https://api.nuget.org/v3/index.json --skip-duplicate"
                        |> Cmd.secretOpt "--api-key" key
                    }
                }
        }

    let local =
        input {
            let! root = Options.ranvierRoot
            and! withCss = Options.withCss
            and! cssRoot = Options.ranvierCssRoot
            and! withAnime = Options.withAnime
            and! animeRoot = Options.ranvierAnimeRoot
            let root = Path.GetFullPath (root, Spec.root)
            let cssRoot = Path.GetFullPath (cssRoot, Spec.root)
            let animeRoot = Path.GetFullPath (animeRoot, Spec.root)

            return
                stage "configure sibling checkouts" {
                    stage "clone Ranvier if missing" {
                        when' (not (Directory.Exists root))
                        cmd $"git clone https://github.com/ranvier-org/Ranvier.NET.git {root}"
                    }

                    stage "clone Ranvier.Css if missing" {
                        when' (withCss && not (Directory.Exists cssRoot))
                        cmd $"git clone https://github.com/ranvier-org/Ranvier.Css.NET.git {cssRoot}"
                    }

                    stage "clone Ranvier.Anime if missing" {
                        when' (withAnime && not (Directory.Exists animeRoot))
                        cmd $"git clone https://github.com/ranvier-org/Ranvier.Anime.NET.git {animeRoot}"
                    }

                    stage "write local configuration" {
                        perform (fun () ->
                            if not (File.Exists (Path.Combine (root, "src/Ranvier/Ranvier.fsproj"))) then
                                invalidArg "ranvier-root" "The path is not a Ranvier checkout."

                            if
                                withCss
                                && not (File.Exists (Path.Combine (cssRoot, "src/Ranvier.Css/Ranvier.Css.fsproj")))
                            then
                                invalidArg "ranvier-css-root" "The path is not a Ranvier.Css checkout."

                            if
                                withAnime
                                && not (
                                    File.Exists (Path.Combine (animeRoot, "src/Fable.Ranvier.Anime/Fable.Ranvier.Anime.fsproj"))
                                    && File.Exists (Path.Combine (animeRoot, "src/Ranvier.Anime/Ranvier.Anime.fsproj"))
                                )
                            then
                                invalidArg
                                    "ranvier-anime-root"
                                    "The path is not a Ranvier.Anime checkout with Fable.Ranvier.Anime and Ranvier.Anime."

                            let escape (path: string) =
                                Security.SecurityElement.Escape path

                            let css =
                                if withCss then
                                    $"<UseLocalRanvierCss>true</UseLocalRanvierCss><RanvierCssRoot>{escape cssRoot}</RanvierCssRoot>"
                                else
                                    ""

                            let anime =
                                if withAnime then
                                    $"<UseLocalRanvierAnime>true</UseLocalRanvierAnime><RanvierAnimeRoot>{escape animeRoot}</RanvierAnimeRoot>"
                                else
                                    ""

                            File.WriteAllText (
                                Path.Combine (Spec.root, "Local.Build.props"),
                                $"<Project><PropertyGroup><UseLocalRanvier>true</UseLocalRanvier><RanvierRoot>{escape root}</RanvierRoot>{css}{anime}</PropertyGroup></Project>"
                            ))
                    }
                }
        }

    let packages =
        stage "configure published package dependencies" {
            perform (fun () ->
                File.WriteAllText (
                    Path.Combine (Spec.root, "Local.Build.props"),
                    "<Project><PropertyGroup><UseLocalRanvier>false</UseLocalRanvier><UseLocalRanvierCss>false</UseLocalRanvierCss><UseLocalRanvierAnime>false</UseLocalRanvierAnime></PropertyGroup></Project>"
                ))
        }

    let docs =
        input {
            let! watch = Options.watch
            and! quick = Dotnet.Opts.quick

            return
                stage "documentation" {
                    stage "browser examples" {
                        when' (not watch)

                        for directory in Spec.browserExamples do
                            stage $"build {directory}" {
                                workdir (Path.Combine (Spec.root, directory))

                                stage "npm ci" {
                                    when' (not quick)
                                    nodeTool "npm" [ "ci" ]
                                }

                                nodeTool "npm" [ "run"; "build" ]
                            }
                    }

                    cmd $"dotnet run --project docs/docs.fsproj --"
                    |> Cmd.arg (if watch then "watch" else "build")
                }
        }

let resolve (name: string) (selected: Input<PlainStage>) =
    stage name {
        let! resolved = selected
        resolved
    }

[<EntryPoint>]
let main argv =
    runCli argv {
        description "Ranvier.View development, validation and releases"
        cliName "build"
        tui
        workdir Spec.root

        command "tools" {
            description "Restore pinned tools individually to avoid SDK tool-metadata collisions on fresh runners"
            Stages.restoreTools
        }

        command "dev" {
            description "Switch between published and sibling Ranvier references"

            command "local" {
                description
                    "Clone Ranvier if missing and configure local project references (--with-css, --with-anime for Ranvier.Css, Ranvier.Anime too)"

                resolve "local" Stages.local
                resolve "restore" Stages.restore
            }

            command "packages" {
                description "Switch back to pinned published Ranvier, Ranvier.Css and Ranvier.Anime dependencies"

                Stages.packages
                resolve "restore" Stages.restore
            }
        }

        command "build" {
            description "Build the whole solution"

            resolve "restore" Stages.restore
            resolve "buildSolution" Stages.buildSolution
        }

        command "test" {
            alias "tests"
            description "Run view checks; --group selects a CI shard (default: all)"

            resolve "restore" Stages.restore
            resolve "buildSolution" Stages.buildSolution
            resolve "tests" Stages.tests
        }

        command "native-api" {
            description "Run shared API conformance on native WebCore"
            Stages.nativeApi
        }

        command "native-api-browser" {
            description "Run shared API conformance in Chromium (--quick reuses installed browser tools)"
            resolve "browser" Stages.nativeApiBrowser
        }

        command "ci" {
            description "Run every CI gate locally and pack the validated libraries"

            resolve "restore" Stages.restore
            resolve "format" Stages.format
            resolve "buildSolution" Stages.buildSolution
            resolve "allTests" Stages.allTests
            resolve "build" Stages.build
            resolve "pack" Stages.pack
        }

        command "analyze" {
            description "Run the Ranvier analyzers over the repository's projects, every finding an error; build first, or pass --build"

            resolve "restore" Stages.restore
            resolve "analyze" Stages.analyze
        }

        command "format" {
            description "Format tracked F# sources (--dry-format to check)"

            resolve "restore" Stages.restore
            resolve "format" Stages.format
        }

        command "pack" {
            description "Build and pack the libraries untraced and traced, with Fable sources where supported, and the analyzers"

            resolve "restore" Stages.restore
            resolve "build" Stages.build
            resolve "pack" Stages.pack
        }

        command "publish" {
            description "Validate every gate and publish (--dry-publish to skip upload)"

            resolve "restore" Stages.restore
            resolve "buildSolution" Stages.buildSolution
            resolve "allTests" Stages.allTests
            resolve "build" Stages.build
            resolve "pack" Stages.pack
            resolve "publish" Stages.publish
        }

        command "docs" {
            description "Build the browser examples and the documentation (--watch to serve it)"

            resolve "restore" Stages.restore
            resolve "docs" Stages.docs
        }

        command "bump" {
            description "Calculate release versions with ShipIt in local mode"
            ShipIt.Stages.bumpLocal Spec.root
        }

        command "generate-samples" {
            stage "generate-samples" {
                let! check = Opt.flag "--check"

                Cmd.exec
                    "dotnet"
                    ([
                        "run"
                        "--project"
                        "Build/Checks/Samples/Samples.fsproj"
                        "-c"
                        "Release"
                        "--"
                     ]
                     @ (if check then [ "--check" ] else []))
            }
        }

        command "check-dom-generator" {
            stage "check-dom-generator" {
                Cmd.exec
                    "dotnet"
                    ([
                        "run"
                        "--project"
                        "Build/Checks/DomGenerator/DomGenerator.fsproj"
                        "-c"
                        "Release"
                        "--"
                     ]
                     @ ([]))
            }
        }

        command "check-dom-docs" {
            stage "check-dom-docs" {
                let! path = Arg.stringOption "PATH"

                Cmd.exec
                    "dotnet"
                    ([
                        "run"
                        "--project"
                        "Build/Checks/DomDocs/DomDocs.fsproj"
                        "-c"
                        "Release"
                        "--"
                     ]
                     @ (Option.toList path))
            }
        }

        command "check-dom-types" {
            stage "check-dom-types" {
                let! filters = Arg.strings "FILTER"

                Cmd.exec
                    "dotnet"
                    ([
                        "run"
                        "--project"
                        "Build/Checks/DomTypes/DomTypes.fsproj"
                        "-c"
                        "Release"
                        "--"
                     ]
                     @ (filters))
            }
        }

        command "analyzer-truth" {
            stage "analyzer-truth" {
                Cmd.exec
                    "dotnet"
                    ([
                        "run"
                        "--project"
                        "Build/Checks/AnalyzerTruth/AnalyzerTruth.fsproj"
                        "-c"
                        "Release"
                        "--"
                     ]
                     @ ([]))
            }
        }

        command "native-window-probe" {
            description "Compile the independent Windows UI Automation client"

            stage "build UI Automation client" {
                let! setup = Opt.stringOption "--compiler-environment"
                perform (fun () -> RuntimeChecks.probe Spec.root setup)
            }
        }

        command "check-trim-call-site" {
            stage "trim annotation" {
                let! rid = Opt.string "--rid" |> Opt.def Spec.trimRuntime
                perform (fun () -> RuntimeChecks.trimCallSite Spec.root rid)
            }
        }

        command "stage-runtime" {
            description "Stage a CI native package with a receipt of its payload hashes"

            stage "stage native runtime" {
                let! packages = Arg.string "PACKAGES"
                and! destination = Arg.string "OUTPUT"
                and! rid = Arg.string "RID"
                perform (fun () -> RuntimeChecks.stageRuntime packages destination rid)
            }
        }

        command "refresh-webcore-interop" {
            description "Refresh native declarations from the WebCore source checkout"

            stage "refresh interop" {
                let defaultSource =
                    Environment.GetEnvironmentVariable "RANVIER_WEBCORE_REPO"
                    |> Option.ofObj
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    |> Option.defaultValue (Path.Combine (Spec.root, "../Ranvier.WebCore"))

                let! source = Arg.string "SOURCE" |> Arg.def defaultSource
                perform (fun () -> RuntimeChecks.refreshInterop Spec.root source)
            }
        }

        command "check-webcore-generated" {
            description "Regenerate canonical WebCore wrappers and compare both outputs"
            stage "check generated wrappers" { perform (fun () -> RuntimeChecks.generated Spec.root) }
        }

        command "check-view-transition-callback" {
            description "Check generated native callback lifetime handling"

            stage "check callback transport" {
                let! generator = Arg.string "GENERATOR"
                and! model = Arg.string "MODEL"
                and! contracts = Arg.string "CONTRACTS"
                and! interop = Arg.string "INTEROP"
                perform (fun () -> RuntimeChecks.callback Spec.root generator model contracts interop)
            }
        }

        command "arms-plugin" {
            description "Compile and qualify the plugin fixtures"

            stage "plugin fixtures" {
                let! update = Opt.flag "--update"
                cmd $"dotnet build experiments/Ranvier.View.Arms.FablePlugin/Ranvier.View.Arms.FablePlugin.fsproj -c Release"
                perform (fun () -> ArmsPlugin.verify Spec.root update)
            }
        }

        AnalyzerCompilerControls.commandFor Spec.root
        AnalyzerCompiler.commandFor Spec.root

        command "publish-ci-packages" {
            description "Upload CI archives owned by the regular package publication job"

            stage "publish packages" {
                let! dry = Opt.flag "--dry-publish"
                and! key = Cohort.Opts.nugetApiKey

                let packages =
                    Directory.GetFiles (Path.Combine (Spec.root, "bin"), "*.nupkg")
                    |> Array.sort

                for path in packages do
                    let id =
                        (AnalyzerFeeds.metadata path).Elements()
                        |> Seq.filter (fun node -> node.Name.LocalName = "id")
                        |> Seq.exactlyOne
                        |> _.Value

                    let analyzer =
                        [ "Ranvier.Analyzers"; "Ranvier.Analyzers.Host" ]
                        |> List.exists (fun name -> String.Equals (name, id, StringComparison.OrdinalIgnoreCase))

                    stage id {
                        when' (not analyzer && not dry)

                        perform (fun () ->
                            if Option.isNone key then
                                invalidOp "NUGET_API_KEY is required for publishing.")

                        Cmd.exec
                            "dotnet"
                            [
                                "nuget"
                                "push"
                                path
                                "--source"
                                "https://api.nuget.org/v3/index.json"
                                "--skip-duplicate"
                            ]
                        |> Cmd.secretOpt "--api-key" key
                    }
            }
        }

        AnalyzerEvidence.group
        AnalyzerEvidence.publication Spec.root
        CoreSource.commandFor Spec.root
        CoreSource.controls Spec.root

        command "generate-twin-entities" {
            stage "generate-twin-entities" { cmd $"dotnet run --project Build/Checks/Entities/Entities.fsproj -c Release" }
        }

        command "check-arms-splice" { stage "check-arms-splice" { cmd $"dotnet run --project Build/Checks/Splice/Splice.fsproj -c Release" } }

        Build.XmlAudit.commandGroup
        NativePackages.controls
        PerformanceFixtures.compareCommand
        PerformanceFixtures.controlsCommand
        PerformanceFixtures.runCommand
        PerformanceFixtures.extremeCommand
        PerformanceFixtures.snapshotCommand
        PerformanceFixtures.resizeCommand
        ViewOracles.caretCommand Spec.root
        ViewOracles.reflectionCommand
        CiTools.commands
        Benchmarks.group Spec.root
        global.Build.ViewProofs.commands
        Evidence.commandFor Spec.root

        command "proof-references" {
            stage "build proof harness references" {
                cmd
                    $"dotnet build experiments/Ranvier.View.Twin/Ranvier.View.Twin.fsproj -c Release -f net10.0 -p:CopyLocalLockFileAssemblies=true --nologo"

                cmd $"dotnet build src/Ranvier.View.WebCore.Sdl/Ranvier.View.WebCore.Sdl.fsproj -c Release -f net10.0 --nologo"
            }
        }

        command "sdl-pack-candidate" {
            stage "pack SDL candidate" {
                let! version = Opt.string "--version" |> Opt.required
                and! binary = Opt.string "--binary" |> Opt.required
                and! output = Opt.string "--output" |> Opt.required

                Cmd.exec
                    "dotnet"
                    [
                        "pack"
                        "tools/sdl/package/Ranvier.View.WebCore.Sdl.Ibus.csproj"
                        "-c"
                        "Release"
                        "-p:Version=" + version
                        "-p:IbusSdlLibrary=" + binary
                        "-o"
                        output
                    ]
            }
        }

        SdlTools.buildLinux Spec.root
        SdlTools.candidate Spec.root
        SdlTools.qualification Spec.root
        SdlTools.relay Spec.root
        SdlTools.publication Spec.root
        SdlTools.lifecycle
        SdlTools.controls Spec.root
        NativePackages.command
        GpuRuntime.windows
        GpuRuntime.mac
        GpuRuntime.metal Spec.root
        GpuRuntime.linux
        SharedApiRun.commandFor Spec.root
        SharedApiControls.commandFor Spec.root
        AnalyzerFeeds.producer
        AnalyzerHostTests.controls
        AnalyzerHostTests.startup
        AnalyzerHostTests.package
        AnalyzerHostTests.consumer Spec.root
        AnalyzerFeeds.repository
        AnalyzerQualification.prepareVendor Spec.root
        AnalyzerQualification.provider Spec.root
        ShipIt.Commands.shipit Spec.root
    }
