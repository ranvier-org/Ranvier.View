module Ranvier.View.WebCore.Hmr.Tests.PreviewTests

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Text.Json
open Expecto
open Ranvier.View.Preview
open Ranvier.View.WebCore.Hmr

[<Literal>]
let private Counter = "PreviewLib.Counter.counter"

/// Plays the scenario with the component `key` open, and expects every step to pass and the host to exit with 0.
let private expectPreview (scenario: string) (key: string) =
    let run = Host.runPreview scenario key
    Host.expectExit 0 run
    Host.expectAllPassed run

/// Fails with the host's log unless the outcome of the step whose name starts with `step` starts with one of `paths`.
let private expectPath (run: Host.Run) (step: string) (paths: string list) =
    match
        run.Steps
        |> List.tryFind (fun s -> s.Name.StartsWith step)
    with
    | Some s when
        paths
        |> List.exists (fun path -> s.Detail.StartsWith (path + ":"))
        ->
        ()
    | found ->
        let detail =
            found
            |> Option.map _.Detail
            |> Option.defaultValue "no such step"

        failwith $"{step}: expected one of %A{paths}, got {detail}\nHost log:\n{run.Log}\nScratch copy: {run.Scratch}"

[<Literal>]
let private Swatch = "PreviewStyled.Swatch.swatch"

/// The lines of a host's log.
let private logLines (log: string) =
    log.Split ([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
    |> List.ofArray

/// A type named `typeName` in a new dynamic assembly, as an FSI evaluation emits one.
let private emitted (typeName: string) =
    let name = "Emitted" + Guid.NewGuid().ToString "N"

    let assembly =
        AssemblyBuilder.DefineDynamicAssembly (AssemblyName name, AssemblyBuilderAccess.Run)

    let t =
        assembly.DefineDynamicModule(name).DefineType(typeName, TypeAttributes.Public).CreateType()

    assembly :> Assembly, t

/// A type `inner` nested in a type `outer`, in a new dynamic assembly: an FSI-named type from outside the host's session.
let private emittedNested (outer: string) (inner: string) =
    let name = "Decoy" + Guid.NewGuid().ToString "N"

    let assembly =
        AssemblyBuilder.DefineDynamicAssembly (AssemblyName name, AssemblyBuilderAccess.Run)

    let outerType =
        assembly
            .DefineDynamicModule(name)
            .DefineType(
                outer,
                TypeAttributes.Public
                ||| TypeAttributes.Abstract
                ||| TypeAttributes.Sealed
            )

    let innerType = outerType.DefineNestedType (inner, TypeAttributes.NestedPublic)
    outerType.CreateType () |> ignore
    innerType.CreateType ()

/// A project file (`<name>.fsproj` holding `content`) in a temporary folder that disposing deletes, and a props folder
/// in it.
type private TempProject(?name: string, ?content: string) =
    let dir = Directory.CreateTempSubdirectory("ranvier-preview-args").FullName
    let fsproj = Path.Combine (dir, defaultArg name "Lib" + ".fsproj")
    let props = Path.Combine (dir, "props")

    do
        File.WriteAllText (fsproj, defaultArg content "<Project />")
        Directory.CreateDirectory props |> ignore

    /// The project file and the props folder.
    member _.Paths = fsproj, props

    /// The project's folder.
    member _.Dir = dir

    interface IDisposable with
        member _.Dispose() =
            try
                Directory.Delete (dir, true)
            with _ ->
                ()

[<Tests>]
let tests =
    // One host at a time, as for the reload scenarios.
    testSequenced
    <| testList
        "Preview"
        [
            testCase "a signal knob is written in place, and a value knob rebuilds the props and bridges the instance"
            <| fun () -> Host.expectAllPassed (Host.runPreview "preview-knobs" Counter)

            testCase "open switches to a component of each shape without a restart"
            <| fun () -> Host.expectAllPassed (Host.runPreview "preview-open" Counter)

            testCase "a private component mounts from a props file that reaches it and its props through reflection"
            <| fun () -> Host.expectAllPassed (Host.runPreview "preview-private" "PreviewLib.Secret.secret")

            testCase "a template edit keeps a counter's count, with its props type in its own file, and bridges new props"
            <| fun () -> expectPreview "preview-state-template" Counter

            testCase "a template edit of an ofMembers record type keeps its own click count"
            <| fun () -> expectPreview "preview-state-members" "PreviewLib.Members.Board"

            testCase "a template edit of an ofClass type keeps its own click count"
            <| fun () -> expectPreview "preview-state-class" "PreviewLib.ClassComp.Tally"

            testCase "a props-type edit applies without a restart, and leaves stale the later file whose type uses it"
            <| fun () ->
                let run = Host.runPreview "preview-later" Counter
                Host.expectExit 0 run
                expectPath run "L1" [ "patch"; "fallback-remount" ]
                Host.expectAllPassed run

            testCase "an edit of a component in a namespace file remounts it with its state reset, and says so"
            <| fun () -> expectPreview "preview-namespace" "PreviewLib.Spaced.Badges.badge"

            testCase "an edit of a component that a function returns remounts it with its state reset, and says so"
            <| fun () -> expectPreview "preview-function" "PreviewLib.Cards.card"

            testCase "an edit of a function in a module that compiles with the Module suffix remounts it with its state reset"
            <| fun () -> expectPreview "preview-suffixed-function" "PreviewLib.Gauges.GaugeModule.dial"

            testCase "an edit of a source in a subfolder of the project applies"
            <| fun () -> expectPreview "preview-subfolder" "PreviewLib.Widgets.Tile.tile"

            testCase "a dependent evaluated whole reaches the files that use any of its types"
            <| fun () ->
                let run = Host.runPreview "preview-transitive" "PreviewLib.Cards.card"
                Host.expectExit 0 run
                expectPath run "T1" [ "remount" ]
                Host.expectAllPassed run

            testCase "open evaluates the files left stale before its component's file, then mounts the edited code"
            <| fun () ->
                let run = Host.runPreview "preview-open-stale" Counter
                Host.expectExit 0 run
                expectPath run "O1" [ "unchanged" ]
                Host.expectAllPassed run

            testCase "open reloads the stale files before its component's file, and the files that use their types"
            <| fun () -> expectPreview "preview-open-stale-user" Counter

            testCase "open refuses a stale file that does not compile, keeps the open component, and the host goes on"
            <| fun () -> expectPreview "preview-open-broken-stale" Counter

            testCase "a child's structural change held while the open props file fails remounts once the root gets props"
            <| fun () ->
                let run = Host.runPreview "preview-held-structural" "PreviewLib.Later.pair"
                Host.expectExit 0 run
                expectPath run "H3" [ "fallback-remount" ]
                Host.expectAllPassed run

            testCase "a knob change waits while a structural change waits for the props file, and applies with it"
            <| fun () ->
                let run = Host.runPreview "preview-knob-pending" "PreviewLib.Later.pair"
                Host.expectExit 0 run
                expectPath run "K4" [ "fallback-remount" ]
                Host.expectAllPassed run

            testCase "a remount that throws mounts the last good view again with its state, and reports the error"
            <| fun () -> expectPreview "preview-mount-fails" Counter

            testCase "a remount that throws under a redefined props type mounts the last good view with the props it ran on"
            <| fun () -> expectPreview "preview-recover-props" "PreviewLib.Later.pair"

            testCase "an open that fails after a remount that failed keeps the last good view, with fresh knobs"
            <| fun () -> expectPreview "preview-open-after-failed-mount" Counter

            testCase "a function's argument that is not a scalar remounts the component fresh, and says so"
            <| fun () -> expectPreview "preview-function-option" "PreviewLib.Cards.tagged"

            testCase "after a fresh remount, a child mounted later starts from its setup"
            <| fun () -> expectPreview "preview-fresh-later" "PreviewLib.Cards.framed"

            testCase "an argument that is not a scalar, set while a remount is pending, makes that remount fresh"
            <| fun () -> expectPreview "preview-arg-pending" "PreviewLib.Cards.framed"

            testCase "a failed open mounts a function's result fresh when its knobs hold an argument that is not a scalar"
            <| fun () -> expectPreview "preview-open-arg-default" "PreviewLib.Cards.tagged"

            testCase "a state reset held while the props file fails applies when a function's result mounts again"
            <| fun () -> expectPreview "preview-held-reset" "PreviewLib.Cards.tagged"

            testCase "a state reset held while the props file fails keeps the reason of a namespace file"
            <| fun () -> expectPreview "preview-held-reset-namespace" "PreviewLib.Spaced.Badges.badge"

            testCase "another component's props file that fails is logged, and the report follows the open component"
            <| fun () ->
                let run = Host.runPreview "preview-other-props" Counter
                Host.expectExit 0 run
                expectPath run "P1" [ "unchanged" ]
                expectPath run "P2" [ "patch" ]
                Host.expectAllPassed run

            testCase "a props file ahead of its props type waits, and loads after the reload that adds the field"
            <| fun () -> expectPreview "preview-ahead" Counter

            testCase "an edit that FSI cannot evaluate though the check passed reports a restart, and the host exits with 3"
            <| fun () ->
                let run = Host.runPreview "preview-restart" "PreviewLib.Secret.secret"
                Host.expectExit Dev.RestartExitCode run
                expectPath run "R1" [ "restart" ]
                Host.expectAllPassed run

            testCase "with -css, the classes the app applied are on the page at the first mount, and a reload's new class before its report"
            <| fun () ->
                let run =
                    Host.runPreviewOf Host.previewStyled [ "-css" ] (fun _ -> []) ignore "preview-applied-css" Swatch

                Host.expectExit 0 run
                let lines = logLines run.Log

                Expect.equal
                    (lines
                     |> List.filter (fun line -> line.StartsWith "[hmr] styles: "))
                    [ "[hmr] styles: 1 class, 1 added"; "[hmr] styles: 2 classes, 1 added" ]
                    "the element changes for the first class and for the class of S1 alone"

                let at (text: string) =
                    lines
                    |> List.findIndex (fun line -> line.Contains text)

                Expect.isLessThan (at "styles: 2 classes") (at "fine Swatch.fs:") "S1's class is on the page before S1's report"
                Host.expectAllPassed run

            testCase "with -css, a class whose rules fail to render is noted, and the class taken with it is on the page at the report"
            <| fun () ->
                let run =
                    Host.runPreviewOf Host.previewStyled [ "-css" ] (fun _ -> []) ignore "preview-unrendered-css" Swatch

                Host.expectExit 0 run

                // The note comes once, in the report of U1, and not as a note of its own.
                let lines = logLines run.Log

                let reports =
                    lines
                    |> List.filter (fun line ->
                        line.Contains "fine Swatch.fs:"
                        && line.Contains "did not render: the stand-in does not render x-render-throws")

                Expect.equal reports.Length 1 $"the report of U1 carries the note:{Environment.NewLine}{run.Log}"

                Expect.isFalse
                    (lines
                     |> List.exists (fun line -> line.StartsWith "[hmr] noted: "))
                    "no note of its own"

                Host.expectAllPassed run

            testCase "without -css, the host puts no applied class on the page"
            <| fun () ->
                let run =
                    Host.runPreviewOf Host.previewStyled [] (fun _ -> []) ignore "preview-no-css" Swatch

                Host.expectExit 0 run
                Expect.isFalse (run.Log.Contains "[hmr] styles: ") $"no line on the styles:{Environment.NewLine}{run.Log}"
                Host.expectAllPassed run

            testCase "a named stylesheet in a file after the component's file applies, shows its edits, and one that throws is skipped"
            <| fun () -> expectPreview "preview-named-css" Counter

            testCase "a stylesheet function added to a reached file loads when the props file names it"
            <| fun () -> expectPreview "preview-named-new" Counter

            testCase "a stylesheet in a file of one declaration reaches that file alone: its edit shows, and a template edit patches"
            <| fun () ->
                let run = Host.runPreview "preview-named-single" Counter
                Host.expectExit 0 run
                expectPath run "S3" [ "patch" ]
                Host.expectAllPassed run
        ]

/// The log of the Ranvier.Css.View stand-in that the tests reference.
let private standInLog () =
    match PreviewMode.appliedStylesIn typeof<Ranvier.Css.StyleDefinition>.Assembly with
    | Ok styles -> styles
    | Error why -> failtest why

/// Applies `definition` as a template's parts do.
let private apply (definition: Ranvier.Css.StyleDefinition) =
    let _: Ranvier.View.Template.Part<obj, unit> =
        Ranvier.Css.View.CssView.className definition

    ()

[<Tests>]
let appliedStylesTests =
    // The tests share the stand-in's log, which lives as long as the process.
    testSequenced
    <| testList
        "AppliedStyles"
        [
            testCase "the log gives each class once, in order of first application, with the text of its rules"
            <| fun () ->
                let styles = standInLog ()
                let before = styles.Count ()
                let red = Ranvier.Css.Style.create [ "color", "rgb(255, 0, 0)"; "order", "1" ]
                let blue = Ranvier.Css.Style.create [ "color", "rgb(0, 0, 255)"; "order", "1" ]

                for definition in [ red; blue; red ] do
                    apply definition

                Expect.equal (styles.Count ()) (before + 2) "two classes"

                Expect.equal
                    (styles.After before)
                    [
                        red.ClassName, Ok $".{red.ClassName} {{ color: rgb(255, 0, 0); order: 1; }}"
                        blue.ClassName, Ok $".{blue.ClassName} {{ color: rgb(0, 0, 255); order: 1; }}"
                    ]
                    "in order of first application, with Stylesheet.render of each class's rules"

                Expect.equal (styles.After (before + 2)) [] "none after the last"

            testCase "a class whose rules fail to render comes with the failure, and the classes around it with their text"
            <| fun () ->
                let styles = standInLog ()
                let before = styles.Count ()
                let first = Ranvier.Css.Style.create [ "color", "rgb(1, 2, 3)"; "order", "2" ]

                let broken =
                    Ranvier.Css.Style.create [ Ranvier.Css.Stylesheet.Unrenderable, "1"; "order", "2" ]

                let last = Ranvier.Css.Style.create [ "color", "rgb(4, 5, 6)"; "order", "2" ]

                for definition in [ first; broken; last ] do
                    apply definition

                Expect.equal
                    (styles.After before)
                    [
                        first.ClassName, Ok $".{first.ClassName} {{ color: rgb(1, 2, 3); order: 2; }}"
                        broken.ClassName, Error "the stand-in does not render x-render-throws"
                        last.ClassName, Ok $".{last.ClassName} {{ color: rgb(4, 5, 6); order: 2; }}"
                    ]
                    "each class in order, the one that failed with the render's message"

                Expect.equal
                    (PreviewMode.renderFailed [ broken.ClassName, "boom" ])
                    $"styles: the rules of {broken.ClassName} did not render: boom"
                    "the note on one class"

                Expect.equal
                    (PreviewMode.renderFailed [ "a", "boom"; "b", "bang" ])
                    "styles: the rules of 2 classes did not render; a: boom"
                    "the note on several"

            testCase "taking the classes after those taken, while several threads apply classes, takes each class once"
            <| fun () ->
                let styles = standInLog ()
                let before = styles.Count ()

                let definitions =
                    [|
                        for thread in 1..4 do
                            for n in 1..50 -> Ranvier.Css.Style.create [ "order", $"{thread * 1000 + n}" ]
                    |]

                let shared = Ranvier.Css.Style.create [ "order", "shared" ]

                let threads =
                    [|
                        for thread in 0..3 ->
                            Threading.Thread (fun () ->
                                for n in 0..49 do
                                    apply definitions[thread * 50 + n]
                                    apply shared)
                    |]

                for thread in threads do
                    thread.Start ()

                let taken = ResizeArray<string>()

                let take () =
                    let added = styles.After (before + taken.Count)
                    taken.AddRange (added |> List.map fst)

                while threads |> Array.exists _.IsAlive do
                    take ()

                take ()

                Expect.equal taken.Count 201 "each class once"

                Expect.equal
                    (Set.ofSeq taken)
                    (Set.ofSeq (
                        shared.ClassName
                        :: [ for d in definitions -> d.ClassName ]
                    ))
                    "every class applied"

            testCase "an assembly without AppliedStyles, or with another shape of it, has no log"
            <| fun () ->
                match PreviewMode.appliedStylesIn typeof<PreviewSession>.Assembly with
                | Ok _ -> failtest "Ranvier.View.Preview has no AppliedStyles"
                | Error why -> Expect.stringContains why "has no Ranvier.Css.View.AppliedStyles" "the module it lacks"

                let assembly, _ = emitted "Ranvier.Css.View.AppliedStyles"

                match PreviewMode.appliedStylesIn assembly with
                | Ok _ -> failtest "an AppliedStyles without count has no log"
                | Error why -> Expect.stringContains why "has no AppliedStyles.count" "the function it lacks"

            testCase "a lookup that throws after the assembly loads gives no log, with the reason"
            <| fun () ->
                // Two `count ()` that differ in their return type alone: looking `count` up throws AmbiguousMatchException.
                let name = "Ambiguous" + Guid.NewGuid().ToString "N"

                let assembly =
                    AssemblyBuilder.DefineDynamicAssembly (AssemblyName name, AssemblyBuilderAccess.Run)

                let log =
                    assembly
                        .DefineDynamicModule(name)
                        .DefineType(
                            "Ranvier.Css.View.AppliedStyles",
                            TypeAttributes.Public
                            ||| TypeAttributes.Abstract
                            ||| TypeAttributes.Sealed
                        )

                for returns in [ typeof<int>; typeof<string> ] do
                    let count =
                        log.DefineMethod (
                            "count",
                            MethodAttributes.Public
                            ||| MethodAttributes.Static,
                            returns,
                            Type.EmptyTypes
                        )

                    let il = count.GetILGenerator ()

                    if returns = typeof<int> then
                        il.Emit OpCodes.Ldc_I4_0
                    else
                        il.Emit OpCodes.Ldnull

                    il.Emit OpCodes.Ret

                log.CreateType () |> ignore

                match PreviewMode.appliedStylesIn assembly with
                | Ok _ -> failtest "an AppliedStyles whose lookup throws has no log"
                | Error why -> Expect.stringContains why "log could not be read" "the reason"
        ]

[<Tests>]
let modeTests =
    testList
        "PreviewMode"
        [
            testCase "parse reads the flags, and the size defaults to 480x640"
            <| fun () ->
                use project = new TempProject ()
                let fsproj, dir = project.Paths

                let withSeparator = dir + string Path.DirectorySeparatorChar

                match
                    PreviewMode.parse
                        [|
                            "-project"
                            fsproj
                            "-props"
                            withSeparator
                            "-open"
                            "A.b"
                            "-css"
                            "-hidden"
                        |]
                with
                | Ok args ->
                    Expect.equal args.Project fsproj "project"
                    Expect.equal args.Props dir "props, without its trailing separator"
                    Expect.equal (args.Width, args.Height) (480, 640) "size"
                    Expect.equal args.Open (Some "A.b") "open"
                    Expect.equal args.Pipe None "pipe"
                    Expect.isTrue args.Css "css"
                    Expect.isTrue (PreviewMode.isPropsFile args.Props (Path.Combine (dir, "A.b.fs"))) "a props file"
                    Expect.isFalse (PreviewMode.isPropsFile args.Props (Path.Combine (dir, "sub", "A.b.fs"))) "a file below it"
                | Error reason -> failtest reason

            testCase "parse reads -size and -pipe"
            <| fun () ->
                use project = new TempProject ()
                let fsproj, dir = project.Paths

                match
                    PreviewMode.parse
                        [|
                            "-project"
                            fsproj
                            "-props"
                            dir
                            "-size"
                            "375x812"
                            "-pipe"
                            "ranvier-preview-0"
                        |]
                with
                | Ok args ->
                    Expect.equal (args.Width, args.Height) (375, 812) "size"
                    Expect.equal args.Pipe (Some "ranvier-preview-0") "pipe"
                | Error reason -> failtest reason

            testCase "parse takes -panel with -pipe, beside -hidden and -software"
            <| fun () ->
                use project = new TempProject ()
                let fsproj, dir = project.Paths

                match
                    PreviewMode.parse
                        [|
                            "-project"
                            fsproj
                            "-props"
                            dir
                            "-pipe"
                            "ranvier-preview-0"
                            "-panel"
                            "-hidden"
                            "-software"
                        |]
                with
                | Ok args -> Expect.equal (args.Width, args.Height) (480, 640) "the default size"
                | Error reason -> failtest reason

                Expect.stringContains PreviewMode.usage "[-panel]" "the usage names -panel"

            testCase "parse refuses -panel without -pipe"
            <| fun () ->
                use project = new TempProject ()
                let fsproj, dir = project.Paths

                match PreviewMode.parse [| "-project"; fsproj; "-props"; dir; "-panel" |] with
                | Ok _ -> failtest "-panel without -pipe parsed"
                | Error reason -> Expect.stringContains reason "-panel needs -pipe" "the reason"

            testCase "parse names what is missing or malformed"
            <| fun () ->
                use project = new TempProject ()
                let fsproj, dir = project.Paths

                let reason argv =
                    match PreviewMode.parse argv with
                    | Ok _ -> failtest $"expected an error for %A{argv}"
                    | Error reason -> reason

                Expect.stringContains (reason [| "-props"; dir |]) "-project is required" "no project"
                Expect.stringContains (reason [| "-project"; fsproj |]) "-props is required" "no props"
                Expect.stringContains (reason [| "-project"; fsproj; "-props" |]) "-props needs a value" "no value"
                Expect.stringContains (reason [| "-project"; fsproj + ".missing"; "-props"; dir |]) "no file" "missing project"
                Expect.stringContains (reason [| "-project"; fsproj; "-props"; Path.Combine (dir, "missing") |]) "no folder" "missing props"
                Expect.stringContains (reason [| "-project"; fsproj; "-props"; dir; "-size"; "375" |]) "-size" "size"
                Expect.stringContains (reason [| "-project"; fsproj; "-props"; dir; "-size"; "0x812" |]) "-size" "zero width"

            testCase "the resolver takes the newest evaluation's type, and a compiled type when no evaluation has one"
            <| fun () ->
                // Host.Step is compiled into this assembly; the emitted copies carry FSI's interaction prefix.
                let name = "Ranvier.View.WebCore.Hmr.Tests.Host.Step"
                let older, olderType = emitted ("FSI_0002." + name)
                let newer, newerType = emitted ("FSI_0005." + name)
                let unrelated, _ = emitted "FSI_0009.Other.Type"

                Expect.equal (PreviewMode.resolver (fun () -> []) name) typeof<Host.Step> "compiled"
                Expect.equal (PreviewMode.resolver (fun () -> [ older ]) name) olderType "an evaluation over the compiled type"
                Expect.equal (PreviewMode.resolver (fun () -> [ newer; older ]) name) newerType "the newest evaluation"
                Expect.equal (PreviewMode.resolver (fun () -> [ unrelated ]) name) typeof<Host.Step> "an evaluation without it"
                Expect.isNull (PreviewMode.resolver (fun () -> [ newer ]) "No.Such.Type") "unknown"

            testCase "a bench knob value is the text of a JSON string, or the JSON text of any other value"
            <| fun () ->
                use doc = JsonDocument.Parse """{ "n": 5, "s": "\"Taps\"", "o": { "a": [1, 2] } }"""

                let at (name: string) =
                    PreviewMode.knobText (doc.RootElement.GetProperty name)

                Expect.equal (at "n") "5" "number"
                Expect.equal (at "s") "\"Taps\"" "string"
                Expect.equal (at "o") """{ "a": [1, 2] }""" "object"

            testCase "a project whose assembly the host does not load fails with the assembly's name"
            <| fun () ->
                let missing = "NoSuchPreviewLib" + Guid.NewGuid().ToString "N"
                use project = new TempProject (missing)
                let fsproj, _ = project.Paths

                let failure =
                    Expect.throwsC (fun () -> Delivery.loadProjectFile fsproj |> ignore) id

                Expect.isTrue (failure :? InvalidOperationException) $"an InvalidOperationException, got {failure.GetType().Name}"
                Expect.stringContains failure.Message $"The host does not load assembly {missing}" "names the assembly"

            testCase "the assembly name comes from an unconditional property group, and otherwise the project file's name"
            <| fun () ->
                let named = "NamedPreviewLib" + Guid.NewGuid().ToString "N"

                let content =
                    $"""<Project>
  <PropertyGroup Condition="'$(Configuration)' == 'Debug'"><AssemblyName>ConditionalGroup</AssemblyName></PropertyGroup>
  <PropertyGroup>
    <AssemblyName Condition="'$(X)' == 'y'">ConditionalElement</AssemblyName>
    <AssemblyName>{named}</AssemblyName>
  </PropertyGroup>
</Project>"""

                let failureOf (project: TempProject) =
                    let fsproj, _ = project.Paths
                    (Expect.throwsC (fun () -> Delivery.loadProjectFile fsproj |> ignore) id).Message

                use literal = new TempProject ("Literal", content)
                Expect.stringContains (failureOf literal) $"assembly {named}," "the unconditional AssemblyName"

                use onlyConditional =
                    new TempProject (
                        "FileNamed",
                        """<Project><PropertyGroup Condition="true"><AssemblyName>Other</AssemblyName></PropertyGroup></Project>"""
                    )

                Expect.stringContains (failureOf onlyConditional) "assembly FileNamed," "the file's name"

            testCase "a library project loads with its own assembly first, and no entry file"
            <| fun () ->
                let project =
                    Delivery.loadProjectFile (Path.Combine (AppContext.BaseDirectory, "preview", "lib", "PreviewLib.fsproj"))

                Expect.equal project.Name "PreviewLib" "the library's assembly"
                Expect.equal project.Entry "" "no entry file"
                Expect.equal project.Sources.Length 11 "every source"
                Expect.equal (Path.GetFileName project.References.Head) "PreviewLib.dll" "its own assembly first"

            testCase "a component's key gives the file that declares it, and whether the key names a type"
            <| fun () ->
                let lib = Path.Combine (AppContext.BaseDirectory, "preview", "lib")

                let sources =
                    [
                        "Counter.fs"
                        "Members.fs"
                        "ClassComp.fs"
                        "Spaced.fs"
                        "Secret.fs"
                        "Later.fs"
                        "Cards.fs"
                    ]
                    |> List.map (fun f -> Path.Combine (lib, f))

                let namesOf (f: string) =
                    Delivery.declaredNames f (File.ReadAllText f)

                let at (key: string) =
                    PreviewMode.declaredAt namesOf sources key
                    |> Option.map (fun d -> Path.GetFileName d.File, d.IsType)

                Expect.equal
                    (namesOf (Path.Combine (lib, "Spaced.fs")))
                    [
                        "PreviewLib.Spaced.BadgeProps"
                        "PreviewLib.Spaced.Badges"
                        "PreviewLib.Spaced.Badges.Badge"
                    ]
                    "a namespace's types and modules, and the namespace left out"

                Expect.equal (at Counter) (Some ("Counter.fs", false)) "a module value"
                Expect.equal (at "PreviewLib.Members.Board") (Some ("Members.fs", true)) "an ofMembers type"
                Expect.equal (at "PreviewLib.ClassComp.Tally") (Some ("ClassComp.fs", true)) "an ofClass type"
                Expect.equal (at "PreviewLib.Spaced.Badges.badge") (Some ("Spaced.fs", false)) "a value of a module in a namespace"
                Expect.equal (at "PreviewLib.Cards.card") (Some ("Cards.fs", false)) "a function"
                Expect.equal (at "PreviewLib.Later.pair") (Some ("Later.fs", false)) "a value after a type of the same file"
                Expect.equal (at "PreviewLib.Nothing.here") None "an unknown key"

            testCase "a module beside a type of its name is found by its compiled name, as reflection keys its components"
            <| fun () ->
                let gauges = Path.Combine (AppContext.BaseDirectory, "preview", "lib", "Gauges.fs")

                let at (key: string) =
                    PreviewMode.declaredAt (fun f -> Delivery.declaredNames f (File.ReadAllText f)) [ gauges ] key
                    |> Option.map (fun d -> Path.GetFileName d.File, d.IsType)

                let types = Reflect.safeTypes (Assembly.Load "PreviewLib")

                let value =
                    Reflect.componentsOf types
                    |> List.map fst
                    |> List.find (fun k -> k.EndsWith ".gauge")

                let functionKey =
                    types
                    |> Seq.collect (fun t -> t.GetMethods (BindingFlags.Public ||| BindingFlags.Static))
                    |> Seq.find (fun m -> m.Name = "dial")
                    |> fun m ->
                        Reflect.normalizeTypeName m.DeclaringType.FullName
                        + "."
                        + m.Name

                Expect.equal value "PreviewLib.Gauges.GaugeModule.gauge" "the value's key carries the compiled module name"
                Expect.equal functionKey "PreviewLib.Gauges.GaugeModule.dial" "so does the function's"
                Expect.equal (at value) (Some ("Gauges.fs", false)) "the value"
                Expect.equal (at functionKey) (Some ("Gauges.fs", false)) "the function"
                Expect.equal (at "PreviewLib.Gauges.Gauge.dial") (Some ("Gauges.fs", false)) "the source name, as a stylesheet names it"
                Expect.equal (at "PreviewLib.Gauges.Gauge") (Some ("Gauges.fs", true)) "the type"

            testCase "a module compiles with the Module suffix beside a non-generic type of its scope, or under its attribute"
            <| fun () ->
                let text =
                    String.concat
                        "\n"
                        [
                            "namespace Ns"
                            "type A = { X: int }"
                            "module A ="
                            "    let v = 1"
                            "type B<'T> = { Y: 'T }"
                            "module B ="
                            "    let v = 2"
                            "module C ="
                            "    let v = 3"
                            "type C = int"
                            "[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]"
                            "module D ="
                            "    type E = { E: int }"
                            "    module E ="
                            "        let v = 4"
                        ]

                Expect.equal
                    (Delivery.declaredNames "Probe.fs" text)
                    [
                        "Ns.A"
                        "Ns.AModule"
                        "Ns.B"
                        "Ns.C"
                        "Ns.CModule"
                        "Ns.D"
                        "Ns.DModule"
                        "Ns.D.E"
                        "Ns.DModule.E"
                        "Ns.D.EModule"
                        "Ns.DModule.EModule"
                    ]
                    "the source names, then the compiled ones where they differ"

            testCase "an open request carries the props file it names, or an empty one"
            <| fun () ->
                Expect.equal
                    (PreviewMessage.decode """{"t":"open","key":"A.b","file":"/props/A.b.fs"}""")
                    (Request.Open ("A.b", "/props/A.b.fs"))
                    "with a file"

                Expect.equal (PreviewMessage.decode """{"t":"open","key":"A.b"}""") (Request.Open ("A.b", "")) "without one"

            testCase "a props file named by its path is the folder's own spelling of it, and only a file of the folder"
            <| fun () ->
                let dir = Directory.CreateTempSubdirectory("ranvier-preview-props").FullName

                try
                    let file = Path.Combine (dir, "A.b.fs")
                    File.WriteAllText (file, "")
                    Expect.equal (PreviewMode.propsFileNamed dir file) (Some file) "the file"
                    Expect.equal (PreviewMode.propsFileNamed dir (file.ToUpperInvariant ())) (Some file) "the file in another case"
                    Expect.equal (PreviewMode.propsFileNamed dir (Path.Combine (dir, "Missing.fs"))) None "a missing file"
                    Expect.equal (PreviewMode.propsFileNamed dir (Path.Combine (dir, "..", "A.b.fs"))) None "a file outside the folder"
                finally
                    Directory.Delete (dir, true)

            testCase "a reload plan keeps the files the open component reaches, and revives the stale files it reaches now"
            <| fun () ->
                let sources = [ "A.fs"; "B.fs"; "C.fs"; "D.fs" ]
                let plan = [ "A.fs", [ "A.T:Type" ], []; "C.fs", [], [ "C.U:Type" ] ]

                Expect.equal
                    (PreviewMode.reach sources (Some "B.fs") [] [] plan)
                    ([ "A.fs", [ "A.T:Type" ], [] ], [ "C.fs" ], [])
                    "C.fs comes after the component's file"

                Expect.equal
                    (PreviewMode.reach sources (Some "D.fs") [] [ "C.fs" ] [ "A.fs", [ "A.x:Value" ], [] ])
                    ([ "A.fs", [ "A.x:Value" ], []; "C.fs", [], [] ], [], [ "C.fs" ])
                    "a stale file reached now joins the plan in compile order"

                Expect.equal
                    (PreviewMode.reach sources (Some "D.fs") [] [ "C.fs" ] plan)
                    (plan, [], [ "C.fs" ])
                    "a stale file in the plan keeps its entry"

                Expect.equal (PreviewMode.reach sources None [] [] plan) (plan, [], []) "an unknown component file reaches every file"

                Expect.equal
                    (PreviewMode.reach sources (Some "A.fs") [ "C.fs" ] [ "D.fs"; "C.fs" ] plan)
                    (plan, [], [ "C.fs" ])
                    "a file reached through a stylesheet, as a planned and as a stale file"

            testCase "the files a stylesheet reaches are its own and those it uses, or its own alone when its uses are unknown"
            <| fun () ->
                let sources = [ "A.fs"; "B.fs"; "C.fs"; "D.fs"; "E.fs" ]

                let usesOf =
                    function
                    | "E.fs" -> Some [ "C.fs" ]
                    | "C.fs" -> Some [ "A.fs" ]
                    | "D.fs" -> None
                    | _ -> Some []

                Expect.equal (PreviewMode.through sources usesOf [ "E.fs" ]) [ "A.fs"; "C.fs"; "E.fs" ] "the uses, transitively"
                Expect.equal (PreviewMode.through sources usesOf [ "D.fs" ]) [ "D.fs" ] "unknown uses"
                Expect.equal (PreviewMode.through sources usesOf []) [] "no stylesheet"
                Expect.equal (PreviewMode.through sources usesOf [ "Other.fs" ]) [] "a file outside the project"

            testCase "a styles note repeats the last status's state and diagnostics, with the notes its detail lacks"
            <| fun () ->
                let failed =
                    PreviewMessage.status "error" "Counter.fs(1,1): no" 120.0 [ "/lib/Counter.fs(1,1): no" ]

                let noted = PreviewMessage.styles (Some failed) [ PreviewMode.StylesNotReported ]

                Expect.equal noted.state "failed" "the state"
                Expect.equal noted.diagnostics failed.diagnostics "the diagnostics"
                Expect.equal noted.ms failed.ms "the time"
                Expect.equal noted.detail $"Counter.fs(1,1): no; {PreviewMode.StylesNotReported}" "the note after the detail"

                let applied = PreviewMessage.status "patch" "x; stylesheet S: boom" 10.0 []
                Expect.equal (PreviewMessage.styles (Some applied) [ "stylesheet S: boom" ]) applied "a note the detail holds"

                let first = PreviewMessage.styles None [ "a"; "b" ]
                Expect.equal (first.state, first.detail, first.diagnostics) ("applied", "a; b", [||]) "before any status"

            testCase "a props file's stylesheet names come from its Stylesheet calls, in order"
            <| fun () ->
                let text =
                    """let preview: Preview =
    Preview.create "A.b" (fun p ->
        p.Stylesheet("App.Styles.sheet", fun () -> App.Styles.sheet ())
        p.Stylesheet ( "App.Theme.css" , fun () -> App.Theme.css)
        p.Stylesheet("App.Styles.sheet", fun () -> App.Styles.sheet ())
        Preview.render A.b ())"""

                Expect.equal (PreviewMode.stylesheetNames text) [ "App.Styles.sheet"; "App.Theme.css" ] "each name once, in order"
                Expect.equal (PreviewMode.stylesheetNames "let x = 1") [] "none"

            testCase "an edit adds the keys its file did not have, opens left out"
            <| fun () ->
                let before = [ "M.a:Value"; "M.T:Type"; "M:Open" ]

                Expect.equal (PreviewMode.addedNames before before) [] "nothing new"

                Expect.equal
                    (PreviewMode.addedNames before [ "M.a:Value"; "M.b:Value"; "M.Inner.c:Value"; "M.Other:Open" ])
                    [ "M.b:Value"; "M.Inner.c:Value" ]
                    "a value, a nested one, and an open left out"

                Expect.equal (PreviewMode.addedNames before [ "M.T:Type" ]) [] "a removal adds nothing"

            testCase "a props file that fails waits, and fails for good only after a reload with no pending edit"
            <| fun () ->
                let errors = [ [ "P.fs(1,1): no" ] ]
                Expect.equal (PreviewMode.propsStatus [] true (fun () -> false)) PreviewMode.Loaded "none failed"
                let waiting = PreviewMode.Waiting [ "P.fs(1,1): no" ]
                Expect.equal (PreviewMode.propsStatus errors false (fun () -> false)) waiting "on its own change, with its errors"
                Expect.equal (PreviewMode.propsStatus errors true (fun () -> true)) waiting "an edit is pending"
                Expect.equal (PreviewMode.failures waiting) [ "P.fs(1,1): no" ] "a file that waits reports its errors"
                Expect.equal (PreviewMode.verdict waiting) (Some ("waiting", PreviewMode.WaitingDetail)) "the waiting detail"

                Expect.equal
                    (PreviewMode.propsStatus errors true (fun () -> false))
                    (PreviewMode.Failed [ "P.fs(1,1): no" ])
                    "after a reload, with no pending edit"

            testCase "a function's argument remounts fresh unless it is a string or a primitive"
            <| fun () ->
                Expect.isFalse (PreviewMode.argumentResets "arg:caption" "string") "a string"
                Expect.isFalse (PreviewMode.argumentResets "arg:size" "int") "an int"
                Expect.isFalse (PreviewMode.argumentResets "arg:on" "bool") "a bool"
                Expect.isTrue (PreviewMode.argumentResets "arg:tag" "option") "an option"
                Expect.isTrue (PreviewMode.argumentResets "arg:price" "decimal") "a decimal"
                Expect.isTrue (PreviewMode.argumentResets "arg:mode" "choice") "a case of a union"
                Expect.isTrue (PreviewMode.argumentResets "arg:opts.size" "int") "a field of a record argument"
                Expect.isTrue (PreviewMode.argumentResets "arg:shape/Circle/radius" "float") "a field of a union argument"
                Expect.isFalse (PreviewMode.argumentResets "label" "string") "a props field"
                Expect.isFalse (PreviewMode.argumentResets "left.count" "option") "a nested props field"

            testCase "a restart for an undefined name says that FSI reaches only public declarations"
            <| fun () ->
                let failure =
                    [
                        "Secret.fs passed the check and FSI did not evaluate it (lets-only eval)"
                        "Secret.fs(10,30): The type 'SecretProps' is not defined."
                    ]

                let reason = PreviewMode.restartReason failure
                Expect.stringStarts reason "restart needed: Secret.fs passed the check" "what failed"
                Expect.stringContains reason "private or internal" "why"

                Expect.isFalse
                    ((PreviewMode.restartReason [ "X.fs passed the check"; "X.fs(1,1): other" ]).Contains "private")
                    "no reason for another error"

            testCase "the host's resolver reaches the private type and value of its FSI session's newest evaluation"
            <| fun () ->
                let lib = Path.Combine (AppContext.BaseDirectory, "preview", "lib")

                let args: PreviewMode.PreviewArgs =
                    {
                        Project = Path.Combine (lib, "PreviewLib.fsproj")
                        Props = Path.Combine (AppContext.BaseDirectory, "preview", "props")
                        Open = None
                        Pipe = None
                        Css = false
                        Width = 480
                        Height = 640
                    }

                // The default resolver would rank this type, with the highest interaction number, above the session's.
                let decoy = emittedNested "FSI_9999.PreviewLib.Secret" "SecretProps"
                let compiled = Assembly.Load("PreviewLib").GetType "PreviewLib.Secret+SecretProps"
                let fsi = Delivery.FsiDelivery (PreviewMode.loadProject args)

                // As a whole-file reload does: the module PreviewLib.Secret again, private record and private value.
                match fsi.Load (Path.Combine (lib, "Secret.fs")) with
                | Ok _ -> ()
                | Error errors -> failtest (String.Join ("\n", errors))

                let previous = Reflected.resolver

                try
                    PreviewMode.resolveThrough fsi
                    let found = Reflected.resolver "PreviewLib.Secret.SecretProps"
                    Expect.isNotNull found "found"
                    Expect.stringStarts found.FullName "FSI_" "FSI's own name, before normalising"
                    Expect.contains fsi.Emitted found.Assembly "an assembly the host's session emitted"
                    Expect.notEqual found compiled "not the compiled type"
                    Expect.notEqual found decoy "not the FSI-named type from outside the session"

                    let record = Reflected.record "PreviewLib.Secret.SecretProps" [| box "psst" |]
                    Expect.equal (record.GetType ()) found "Reflected.record builds the evaluated type"

                    let secret = Reflected.value "PreviewLib.Secret" "secret"
                    Expect.equal (secret.GetType().GetGenericArguments().[0]) found "Reflected.value reads the evaluated component"
                finally
                    Reflected.resolver <- previous
        ]

[<Tests>]
let hardeningTests =
    testList
        "PreviewHardening"
        [
            testCase "parse refuses a flag it does not know, and a value without its flag"
            <| fun () ->
                use project = new TempProject ()
                let fsproj, props = project.Paths

                let reason argv =
                    match PreviewMode.parse (Array.append [| "-project"; fsproj; "-props"; props |] argv) with
                    | Ok _ -> failtest $"expected an error for %A{argv}"
                    | Error reason -> reason

                Expect.stringContains (reason [| "-sise"; "1x1" |]) "-sise" "a misspelt flag"
                Expect.stringContains (reason [| "-csss" |]) "-csss" "a misspelt switch"
                Expect.stringContains (reason [| "--help" |]) "--help" "a flag of another style"
                Expect.stringContains (reason [| "stray" |]) "stray" "a value without a flag"

                match
                    PreviewMode.parse
                        [|
                            "-project"
                            fsproj
                            "-props"
                            props
                            "-css"
                            "-hidden"
                            "-software"
                            "-nochecker"
                            "-bench"
                            "s.json"
                        |]
                with
                | Ok args -> Expect.isTrue args.Css "the flags the host reads itself pass"
                | Error reason -> failtest reason

            testCase "parse clamps -size to 16..8192 a side"
            <| fun () ->
                use project = new TempProject ()
                let fsproj, props = project.Paths

                let size (text: string) =
                    match PreviewMode.parse [| "-project"; fsproj; "-props"; props; "-size"; text |] with
                    | Ok args -> args.Width, args.Height
                    | Error reason -> failtest reason

                Expect.equal (size "100000x100000") (8192, 8192) "too large"
                Expect.equal (size "1x2") (16, 16) "too small"
                Expect.equal (size "375x812") (375, 812) "in range"

            testCase "parse refuses a props folder that is the project's folder, or holds it"
            <| fun () ->
                use project = new TempProject ()
                let fsproj, _ = project.Paths
                let dir = project.Dir

                let reason (props: string) =
                    match PreviewMode.parse [| "-project"; fsproj; "-props"; props |] with
                    | Ok _ -> failtest $"expected an error for -props {props}"
                    | Error reason -> reason

                Expect.stringContains (reason dir) "-props" "the project's folder"
                Expect.stringContains (reason (Path.GetDirectoryName dir)) "-props" "a folder that holds the project's folder"
                Expect.stringContains (reason (Path.GetPathRoot dir)) "holds the project's folder" "the root of the drive"

            testCase "a resize is clamped to 16..8192 a side, and its scale to 0.25..8"
            <| fun () ->
                Expect.equal
                    (PreviewMessage.decode """{"t":"resize","width":100000,"height":20000,"scale":64}""")
                    (Request.Resize (8192, 8192, 8.0))
                    "too large"

                Expect.equal
                    (PreviewMessage.decode """{"t":"resize","width":1,"height":5,"scale":0.01}""")
                    (Request.Resize (16, 16, 0.25))
                    "too small"

                Expect.equal
                    (PreviewMessage.decode """{"t":"resize","width":1e400,"height":300}""")
                    (Request.Resize (8192, 300, 1.0))
                    "an overflowing width"

                Expect.equal
                    (PreviewMessage.decode """{"t":"resize","width":400,"height":300,"scale":2}""")
                    (Request.Resize (400, 300, 2.0))
                    "in range"

                for json in
                    [
                        """{"t":"resize"}"""
                        """{"t":"resize","width":400}"""
                        """{"t":"resize","width":400,"height":0}"""
                    ] do
                    Expect.equal (PreviewMessage.decode json) (Request.Ignored "resize without the fields it needs") $"no sides: {json}"

            testCase "decode ignores every malformed message"
            <| fun () ->
                let ignored (json: string) =
                    match PreviewMessage.decode json with
                    | Request.Ignored _ -> ()
                    | other -> failtest $"expected Ignored for {json}, got %A{other}"

                // A lone surrogate escape fails outside the JSON parser, when the string is read.
                ignored "{\"t\":\"set\",\"path\":\"\\ud83d\",\"value\":\"1\"}"
                ignored "{\"t\":\"\\ud83d\"}"
                ignored "{\"t\":\"open\",\"key\":\"\\udc00\"}"
                ignored "not json"
                ignored "[1]"
                ignored null

            testCase "a project file with a Compile item that is not a file on disk is refused, with the items"
            <| fun () ->
                let failureOf (content: string) =
                    use project = new TempProject ("Refused", content)
                    let fsproj, _ = project.Paths
                    File.WriteAllText (Path.Combine (project.Dir, "Real.fs"), "module Real")

                    let failure =
                        Expect.throwsC (fun () -> Delivery.loadProjectFile fsproj |> ignore) id

                    Expect.isTrue
                        (failure :? InvalidOperationException)
                        $"an InvalidOperationException, got {failure.GetType().Name}: {failure.Message}"

                    failure.Message

                let items (includes: string list) =
                    let compiles =
                        String.Join (
                            "",
                            includes
                            |> List.map (fun i -> $"<Compile Include=\"{i}\" />")
                        )

                    $"<Project><ItemGroup>{compiles}</ItemGroup></Project>"

                let property =
                    failureOf (items [ "Real.fs"; "$(MSBuildThisFileDirectory)Shared.fs" ])

                Expect.stringContains property "$(MSBuildThisFileDirectory)Shared.fs" "the item with a property"
                Expect.stringContains property "Refused.fsproj" "the project file"
                Expect.isFalse (property.Contains "Real.fs") "an item that is a file is not listed"

                Expect.stringContains (failureOf (items [ "*.fs" ])) "*.fs" "a wildcard"
                Expect.stringContains (failureOf (items [ "Generated.fs" ])) "Generated.fs" "a file that is not on disk"
                Expect.stringContains (failureOf "<Project><ItemGroup>") "Refused.fsproj" "a project file that is not XML"

            testCase "a file another process holds open for writing is read"
            <| fun () ->
                let dir = Directory.CreateTempSubdirectory("ranvier-preview-read").FullName
                let file = Path.Combine (dir, "Saved.fs")

                try
                    File.WriteAllText (file, "module Saved")

                    // An editor writing in place: its handle allows other readers and writers.
                    use held =
                        new FileStream (file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite ||| FileShare.Delete)

                    Expect.equal (Files.readText file) "module Saved" "the text"
                    held.Dispose ()
                finally
                    Directory.Delete (dir, true)

            testCase "a file that is not on disk fails at once, and a file locked for a moment is read again"
            <| fun () ->
                let dir = Directory.CreateTempSubdirectory("ranvier-preview-read").FullName
                let file = Path.Combine (dir, "Locked.fs")

                try
                    let waited = Diagnostics.Stopwatch.StartNew ()

                    Expect.throwsT<FileNotFoundException>
                        (fun () ->
                            Files.readText (Path.Combine (dir, "Missing.fs"))
                            |> ignore)
                        "a missing file"

                    Expect.isLessThan waited.ElapsedMilliseconds 60L "no retry for a missing file"

                    File.WriteAllText (file, "module Locked")

                    let locked =
                        new FileStream (file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)

                    try
                        // A thread of its own releases the lock: a pool task can wait longer than the read retries
                        // when the other tests keep the pool busy.
                        let release =
                            Threading.Thread (fun () ->
                                Threading.Thread.Sleep 30
                                locked.Dispose ())

                        release.Start ()
                        Expect.equal (Files.readText file) "module Locked" "read once the lock is gone"
                        release.Join ()
                    finally
                        locked.Dispose ()
                finally
                    Directory.Delete (dir, true)

            testCase "the read cache reads a file again when its write time or length moves or Read asks, and always when it was just written"
            <| fun () ->
                let dir = Directory.CreateTempSubdirectory("ranvier-preview-cache").FullName
                let file = Path.Combine (dir, "Cached.fs")

                let write (text: string) (at: DateTime) =
                    File.WriteAllText (file, text)
                    File.SetLastWriteTimeUtc (file, at)

                try
                    // Five minutes: a write an hour old is kept, and a write just before a read is not, however long
                    // the test is held up between them.
                    let cache = Files.ReadCache (TimeSpan.FromMinutes 5.0)
                    let old = DateTime.UtcNow.AddHours -1.0

                    write "module A" old
                    Expect.equal (cache.Text file) "module A" "the first read"
                    write "module B" old
                    Expect.equal (cache.Text file) "module A" "the same write time and length: the text last read"
                    Expect.equal (cache.Read file) "module B" "Read reads the file"
                    Expect.equal (cache.Text file) "module B" "and keeps the text it read"
                    write "module CC" old
                    Expect.equal (cache.Text file) "module CC" "another length"
                    write "module DD" (old.AddSeconds 1.0)
                    Expect.equal (cache.Text file) "module DD" "another write time"

                    // A same-length save within one tick of the file system's clock keeps the write time and length.
                    let now = DateTime.UtcNow
                    write "module EE" now
                    Expect.equal (cache.Text file) "module EE" "a file written just before its read"
                    write "module FF" now
                    Expect.equal (cache.Text file) "module FF" "is read again"

                    File.Delete file

                    Expect.throwsT<FileNotFoundException> (fun () -> cache.Text file |> ignore) "a file that is gone"

                    Expect.throwsT<DirectoryNotFoundException>
                        (fun () ->
                            cache.Text (Path.Combine (dir, "Gone", "A.fs"))
                            |> ignore)
                        "a folder that is gone"
                finally
                    Directory.Delete (dir, true)

            testCase "a save that keeps a file's write time and length stays applied through the next save of another file"
            <| fun () ->
                // The counter's file was written an hour before the host starts, so the warm-up keeps its text.
                let prepare (scratch: string) =
                    File.SetLastWriteTimeUtc (Path.Combine (scratch, "lib", "Counter.fs"), DateTime.UtcNow.AddHours -1.0)

                let run = Host.runPreviewWith [] (fun _ -> []) prepare "preview-keep-time" Counter

                Host.expectExit 0 run
                Host.expectAllPassed run

                let later =
                    run.Steps
                    |> List.find (fun s -> s.Name.StartsWith "K2")

                Expect.isFalse (later.Detail.Contains "Counter.fs: changed") $"the later save evaluates nothing of Counter.fs: {later.Detail}"

            testCase "a props folder that is not on disk has no props files"
            <| fun () ->
                let dir =
                    Path.Combine (
                        Path.GetTempPath (),
                        "ranvier-preview-gone-"
                        + Guid.NewGuid().ToString "N"
                    )

                Expect.equal (PreviewMode.propsFiles dir) [] "no folder"
                Expect.equal (PreviewMode.propsFileNamed dir (Path.Combine (dir, "A.fs"))) None "no file"
            testCase "open mounts another component fresh, without the state of the tree it replaces"
            <| fun () ->
                // A props file for the row that the frame renders as a child.
                let prepare (scratch: string) =
                    File.WriteAllText (
                        Path.Combine (scratch, "props", "PreviewLib.Cards.row.fs"),
                        "module RanvierPreview.PreviewLib_Cards_row\n\nopen Ranvier.View.Preview\n\n"
                        + "let preview: Preview =\n"
                        + "    Preview.create \"PreviewLib.Cards.row\" (fun _ -> Preview.render PreviewLib.Cards.row (fun () -> 0))\n"
                    )

                let run =
                    Host.runPreviewWith [] (fun _ -> []) prepare "preview-open-fresh" "PreviewLib.Cards.framed"

                Host.expectExit 0 run
                Host.expectAllPassed run

            testCase "a props build that throws after a reload still patches the batch's other components"
            <| fun () ->
                // The props file calls project code before it builds the props.
                let prepare (scratch: string) =
                    let file = Path.Combine (scratch, "props", "PreviewLib.Later.pair.fs")
                    let text = File.ReadAllText file
                    let build = "Preview.create \"PreviewLib.Later.pair\" (fun p ->"

                    let eol = if text.Contains "\r\n" then "\r\n" else "\n"

                    let call =
                        "        PreviewLib.Members.Board.Create(Unchecked.defaultof<_>, { Title = \"\"; Start = 0 }) |> ignore"

                    if not (text.Contains build) then
                        failwith $"'{build}' is not in {file}"

                    File.WriteAllText (file, text.Replace (build, build + eol + call))

                let run =
                    Host.runPreviewWith [] (fun _ -> []) prepare "preview-build-throws" "PreviewLib.Later.pair"

                Host.expectExit 0 run
                Host.expectAllPassed run

            testCase "a reload whose props file renders another component mounts that component"
            <| fun () -> expectPreview "preview-root-identity" Counter

            testCase "arguments the host refuses end it with 2, the reason and the usage"
            <| fun () ->
                let refused (what: string) (arguments: string -> string -> string list) (expected: string list) =
                    let code, log = Host.runRefused arguments
                    Expect.equal code 2 $"{what}: the exit code. Host log:\n{log}"

                    for text in expected do
                        Expect.stringContains log text $"{what}: the host's output"

                    Expect.isFalse (log.Contains "Unhandled exception") $"{what}: no unhandled exception. Host log:\n{log}"

                let project (lib: string) =
                    Path.Combine (lib, "PreviewLib.fsproj")

                refused
                    "a misspelt flag"
                    (fun lib props -> [ "-project"; project lib; "-props"; props; "-sise"; "1x1" ])
                    [ "-sise"; "Dev.Preview -project" ]

                refused
                    "a project file that is not XML"
                    (fun lib props ->
                        let solution = Path.Combine (lib, "App.sln")
                        File.WriteAllText (solution, "Microsoft Visual Studio Solution File, Format Version 12.00\n")
                        [ "-project"; solution; "-props"; props ])
                    [ "App.sln" ]

                refused
                    "a Compile item that is not on disk"
                    (fun lib props ->
                        let file = project lib
                        let text = File.ReadAllText file
                        let first = "<Compile Include=\"Counter.fs\" />"
                        File.WriteAllText (file, text.Replace (first, "<Compile Include=\"Generated.fs\" />" + first))
                        [ "-project"; file; "-props"; props ])
                    [ "Generated.fs" ]

                refused "a props folder that holds the project's sources" (fun lib _ -> [ "-project"; project lib; "-props"; lib ]) [ "-props" ]

                refused
                    "a path outside ASCII"
                    (fun lib props -> [ "-project"; Path.Combine (lib, "My App é 日本", "App.fsproj"); "-props"; props ])
                    [ "My App é 日本" ]

            testCase "a failed mount leaves the page without the stylesheets of the run that failed"
            <| fun () ->
                // The counter's props file registers the theme and gives the counter props its setup cannot take.
                let prepare (scratch: string) =
                    File.WriteAllText (
                        Path.Combine (scratch, "props", "PreviewLib.Counter.counter.fs"),
                        "module RanvierPreview.PreviewLib_Counter_counter\n\nopen Ranvier.View.Preview\n\n"
                        + "let preview: Preview =\n"
                        + "    Preview.create \"PreviewLib.Counter.counter\" (fun p ->\n"
                        + "        p.Stylesheet(\"PreviewLib.Theme.sheet\", fun () -> PreviewLib.Theme.sheet ())\n"
                        + "        Preview.renderUntyped PreviewLib.Counter.counter (box 5))\n"
                    )

                let run =
                    Host.runPreviewWith [] (fun _ -> []) prepare "preview-failed-sheet" Counter

                Host.expectExit 0 run
                Host.expectAllPassed run
                Expect.stringContains run.Log $"{Counter} did not open" "the mount failed"

            testCase "a restore that is left out says which component is open, or that none is"
            <| fun () ->
                Expect.equal
                    (PreviewMode.restoreLeftOut "A.b" "C.d")
                    "restore: the values of A.b are left out, since C.d is open"
                    "another component is open"

                Expect.equal
                    (PreviewMode.restoreLeftOut "A.b" "")
                    "restore: the values of A.b are left out, since no component is open"
                    "no component is open"

            testCase "a props file under another name is found, for -open and for an open, and a key no file defines is refused"
            <| fun () ->
                // No `<key>.fs` for the counter and the board: their props files are found by what they define.
                let prepare (scratch: string) =
                    let props = Path.Combine (scratch, "props")
                    File.Move (Path.Combine (props, "PreviewLib.Counter.counter.fs"), Path.Combine (props, "ZCounter.fs"))
                    File.Move (Path.Combine (props, "PreviewLib.Members.Board.fs"), Path.Combine (props, "ABoard.fs"))

                let run = Host.runPreviewWith [] (fun _ -> []) prepare "preview-props-named" Counter

                Host.expectExit 0 run
                Host.expectAllPassed run

            testCase "an open finds a props file under another name among the files the warm-up left, and the open key keeps its file"
            <| fun () ->
                // The counter keeps `<key>.fs`, so the warm-up evaluates that file alone. The board's file has another
                // name, and a second file defines the counter's key with another label.
                let prepare (scratch: string) =
                    let props = Path.Combine (scratch, "props")
                    File.Move (Path.Combine (props, "PreviewLib.Members.Board.fs"), Path.Combine (props, "ABoard.fs"))

                    File.WriteAllText (
                        Path.Combine (props, "ZCounter.fs"),
                        File
                            .ReadAllText(Path.Combine (props, "PreviewLib.Counter.counter.fs"))
                            .Replace("PreviewLib_Counter_counter", "ZCounter")
                            .Replace("Knob.string, \"\"", "Knob.string, \"zed\"")
                    )

                let run = Host.runPreviewWith [] (fun _ -> []) prepare "preview-props-scan" Counter

                Host.expectExit 0 run
                Expect.stringContains run.Log "props 1/13 files" "the warm-up evaluated one props file of thirteen"
                Host.expectAllPassed run

            testCase "a named props file that defines another key is refused, and an open without a file finds the key elsewhere"
            <| fun () ->
                // `<key>.fs` of the board defines the tally, and a file under another name defines the board.
                let prepare (scratch: string) =
                    let props = Path.Combine (scratch, "props")
                    File.Move (Path.Combine (props, "PreviewLib.Members.Board.fs"), Path.Combine (props, "ABoard.fs"))
                    File.Move (Path.Combine (props, "PreviewLib.ClassComp.Tally.fs"), Path.Combine (props, "PreviewLib.Members.Board.fs"))

                let run =
                    Host.runPreviewWith [] (fun _ -> []) prepare "preview-props-other-key" Counter

                Host.expectExit 0 run
                Host.expectAllPassed run

            testCase "a props file that calls a project helper keeps its page through lets-only edits, and takes the helper after a whole-file one"
            <| fun () ->
                // The left label's default is what `PreviewLib.Later.labels` gives for a sample.
                let prepare (scratch: string) =
                    File.WriteAllText (
                        Path.Combine (scratch, "props", "PreviewLib.Later.pair.fs"),
                        "module RanvierPreview.PreviewLib_Later_pair\n\nopen Ranvier.View.Preview\n\n"
                        + "let private sample: PreviewLib.Later.Pair =\n"
                        + "    { Left = { Count = Unchecked.defaultof<_>; Label = \"a\" }\n"
                        + "      Right = { Count = Unchecked.defaultof<_>; Label = \"b\" } }\n\n"
                        + "let preview: Preview =\n"
                        + "    Preview.create \"PreviewLib.Later.pair\" (fun p ->\n"
                        + "        let props: PreviewLib.Later.Pair =\n"
                        + "            { Left =\n"
                        + "                { Count = p.Signal(\"left.count\", Knob.int, 0)\n"
                        + "                  Label = p.Value(\"left.label\", Knob.string, PreviewLib.Later.labels sample) }\n"
                        + "              Right =\n"
                        + "                { Count = p.Signal(\"right.count\", Knob.int, 0)\n"
                        + "                  Label = p.Value(\"right.label\", Knob.string, \"\") } }\n\n"
                        + "        Preview.render PreviewLib.Later.pair props)\n"
                    )

                let run =
                    Host.runPreviewWith [] (fun _ -> []) prepare "preview-props-helper" "PreviewLib.Later.pair"

                Host.expectExit 0 run
                Host.expectAllPassed run

            testCase "a knob value the setup refuses leaves the view following the clicks of its instance"
            <| fun () -> expectPreview "preview-knob-throw" "PreviewLib.Members.Board"

            testCase "a reload whose setup throws leaves the view following the clicks of its instance"
            <| fun () -> expectPreview "preview-reload-throw" "PreviewLib.Members.Board"

            testCase "a source saved after the build read it reloads once the host is ready"
            <| fun () ->
                // The build compiled the label "Clicks"; the file on disk says "Taps", as a save during the build leaves it.
                let prepare (scratch: string) =
                    let file = Path.Combine (scratch, "lib", "Counter.fs")
                    let text = File.ReadAllText file

                    if not (text.Contains "\"Clicks\"") then
                        failwith $"'\"Clicks\"' is not in {file}"

                    File.WriteAllText (file, text.Replace ("\"Clicks\"", "\"Taps\""))

                let run = Host.runPreviewWith [] (fun _ -> []) prepare "preview-drift" Counter
                Host.expectExit 0 run
                Host.expectAllPassed run

            testCase "a Compile item whose case differs from the file on disk reloads at the file's save"
            <| fun () ->
                if not (File.Exists (Path.Combine (AppContext.BaseDirectory, "preview", "lib", "counter.fs"))) then
                    skiptest "The file system tells names apart by case, so the item would name no file."

                let prepare (scratch: string) =
                    let file = Path.Combine (scratch, "lib", "PreviewLib.fsproj")
                    let text = File.ReadAllText file
                    let item = "<Compile Include=\"Counter.fs\" />"

                    if not (text.Contains item) then
                        failwith $"'{item}' is not in {file}"

                    File.WriteAllText (file, text.Replace (item, "<Compile Include=\"counter.fs\" />"))

                let run =
                    Host.runPreviewWith [] (fun _ -> []) prepare "preview-compile-case" Counter

                Host.expectExit 0 run
                Host.expectAllPassed run

            testCase "a warm-up that fails ends the host's standard error with the reason, after the trace in its log"
            <| fun () ->
                let code, output =
                    Host.runRefused (fun lib props ->
                        // The folder the host writes its shadow modules to is a file.
                        let hmr = Path.Combine (lib, "obj", "hmr")
                        Directory.CreateDirectory hmr |> ignore
                        File.WriteAllText (Path.Combine (hmr, "fine"), "")

                        [
                            "-project"
                            Path.Combine (lib, "PreviewLib.fsproj")
                            "-props"
                            props
                            "-open"
                            Counter
                            "-hidden"
                            "-software"
                        ])

                Expect.equal code 2 $"the exit code. Host log:\n{output}"

                // The runner puts the standard error after the standard output.
                let last =
                    output.Split ([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                    |> Array.last

                Expect.stringStarts last "[hmr] the warm-up failed, so the host exits: " $"the last line. Host log:\n{output}"
                Expect.stringContains output "   at " "the trace, in the log"

            testCase "a side of the window is clamped to 8192 device pixels at the window's device scale"
            <| fun () ->
                Expect.equal (PreviewMode.clampDeviceSide 1.0 100000.0) 8192 "the largest side at scale 1"
                Expect.equal (PreviewMode.clampDeviceSide 2.0 8192.0) 4096 "the largest side at scale 2"
                Expect.equal (PreviewMode.clampDeviceSide 3.0 8192.0) 2730 "the largest side at scale 3"
                Expect.equal (PreviewMode.clampDeviceSide 3.0 375.0) 375 "a side in range"
                Expect.equal (PreviewMode.clampDeviceSide 0.5 100000.0) 8192 "a scale under 1 keeps the CSS cap"
                Expect.equal (PreviewMode.clampDeviceSide 1000.0 8192.0) 16 "a scale that leaves less than the smallest side"
                Expect.equal (PreviewMode.clampDeviceSide nan 8192.0) 8192 "a scale that is not a number counts as 1"

            testCase "the drift check compares a source with the checksum in the build's PDB, or else with the assembly's write time"
            <| fun () ->
                let scratch = Directory.CreateTempSubdirectory("ranvier-drift").FullName

                try
                    // The fixture's sources as the build compiled them, in another folder than the build's.
                    let lib = Path.Combine (scratch, "lib")
                    let source = Path.Combine (AppContext.BaseDirectory, "preview", "lib")

                    for file in Directory.GetFiles (source, "*.fs", SearchOption.AllDirectories) do
                        let target = Path.Combine (lib, Path.GetRelativePath (source, file))

                        Directory.CreateDirectory (Path.GetDirectoryName target)
                        |> ignore

                        File.Copy (file, target)

                    let built = Path.Combine (AppContext.BaseDirectory, "PreviewLib.dll")
                    let differs = Delivery.differsFromBuild built lib
                    let counter = Path.Combine (lib, "Counter.fs")
                    let tile = Path.Combine (lib, "Widgets", "Tile.fs")
                    Expect.isFalse (differs counter) "a source as the PDB recorded it"
                    Expect.isFalse (differs tile) "a source of a subfolder as the PDB recorded it"
                    File.AppendAllText (counter, "\n// Saved after the build wrote its PDB.\n")
                    Expect.isTrue (differs counter) "a source saved after the build wrote its PDB"

                    // An assembly without its PDB: the write times decide.
                    let alone = Path.Combine (scratch, "alone", "PreviewLib.dll")

                    Directory.CreateDirectory (Path.GetDirectoryName alone)
                    |> ignore

                    File.Copy (built, alone)
                    File.SetLastWriteTimeUtc (alone, DateTime.UtcNow.AddMinutes -10.0)
                    File.SetLastWriteTimeUtc (tile, DateTime.UtcNow.AddMinutes -20.0)
                    let byTime = Delivery.differsFromBuild alone lib
                    Expect.isTrue (byTime counter) "a source written after the assembly"
                    Expect.isFalse (byTime tile) "a source written before the assembly"
                finally
                    try
                        Directory.Delete (scratch, true)
                    with _ ->
                        ()
        ]
