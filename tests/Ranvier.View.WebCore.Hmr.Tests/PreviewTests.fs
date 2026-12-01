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

/// A project file (`<name>.fsproj` holding `content`) and a props folder that exist, in a temporary folder that
/// disposing deletes.
type private TempProject(?name: string, ?content: string) =
    let dir = Directory.CreateTempSubdirectory("ranvier-preview-args").FullName
    let fsproj = Path.Combine (dir, defaultArg name "Lib" + ".fsproj")
    do File.WriteAllText (fsproj, defaultArg content "<Project />")

    member _.Paths = fsproj, dir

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
                Expect.equal project.Sources.Length 6 "every source"
                Expect.equal (Path.GetFileName project.References.Head) "PreviewLib.dll" "its own assembly first"

            testCase "the host's resolver reaches the private type and value of its FSI session's newest evaluation"
            <| fun () ->
                let lib = Path.Combine (AppContext.BaseDirectory, "preview", "lib")

                let args: PreviewMode.PreviewArgs =
                    {
                        Project = Path.Combine (lib, "PreviewLib.fsproj")
                        Props = lib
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
