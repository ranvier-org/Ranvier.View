module Ranvier.View.Build.RuntimeChecks

open System
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes

let private invoke cwd file args env =
    let info =
        ProcessStartInfo (file, WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

    for argument in args do
        info.ArgumentList.Add argument

    for key, value in env do
        info.Environment[key] <- value

    use child = Process.Start info

    let output, errors =
        child.StandardOutput.ReadToEndAsync (), child.StandardError.ReadToEndAsync ()

    child.WaitForExit ()

    if child.ExitCode <> 0 then
        failwith (file + " failed: " + output.Result + errors.Result)

    output.Result

let private hash bytes =
    SHA256.HashData (bytes: byte[])
    |> Convert.ToHexStringLower

let trimCallSite root rid =
    let fixture =
        Path.Combine (root, "experiments/Ranvier.View.Arms/Checks/TrimCallSite")

    let artifacts = Directory.CreateTempSubdirectory "ranvier-trim-check-"

    try
        let output =
            invoke
                fixture
                "dotnet"
                [
                    "publish"
                    "TrimCallSite.fsproj"
                    "-c"
                    "Release"
                    "-r"
                    rid
                    "--artifacts-path"
                    artifacts.FullName
                    "-o"
                    Path.Combine (fixture, "bin/publish")
                ]
                []

        Console.Write output

        if not (Text.RegularExpressions.Regex.IsMatch (output, @"Main\.fs\([0-9]+,[0-9]+\).*IL2026.*Ranvier\.View\.Arms\.Arms\.Match")) then
            failwith "The trimmed publish reported no IL2026 at the Arms.Match call in Main.fs"
    finally
        artifacts.Delete true

let stageRuntime (packages: string) (output: string) (rid: string) =
    let package =
        match Directory.GetFiles (packages, "Ranvier.WebCore.Native." + rid + ".*.nupkg") with
        | [| path |] -> path
        | _ ->
            failwith (
                "Expected exactly one GPU native package for "
                + rid
            )

    let prefix = "runtimes/" + rid + "/native/"
    let files = JsonObject ()
    let root = Path.TrimEndingDirectorySeparator (Path.GetFullPath output)
    use archive = ZipFile.OpenRead package

    for entry in archive.Entries do
        if
            entry.Name <> ""
            && entry.FullName.StartsWith (prefix, StringComparison.Ordinal)
        then
            let destination = Path.GetFullPath (entry.FullName, root)

            if
                not (
                    destination.StartsWith (
                        root.TrimEnd (Path.DirectorySeparatorChar)
                        + string Path.DirectorySeparatorChar,
                        StringComparison.Ordinal
                    )
                )
            then
                failwith (
                    "Package member escapes staging directory: "
                    + entry.FullName
                )

            let mutable current = destination

            while current <> root do
                let file = FileInfo current

                if not (isNull file.LinkTarget) then
                    failwith (
                        "Package member follows a link in the staging directory: "
                        + entry.FullName
                    )

                current <- Path.GetDirectoryName current

            Directory.CreateDirectory (Path.GetDirectoryName destination)
            |> ignore

            use source = entry.Open ()
            use memory = new MemoryStream ()
            source.CopyTo memory
            let bytes = memory.ToArray ()
            File.WriteAllBytes (destination, bytes)
            files[entry.FullName] <- JsonValue.Create (hash bytes)

    if files.Count = 0 then
        failwith "Native package had no matching runtime files"

    let receipt = JsonObject ()
    receipt["package"] <- JsonValue.Create (Path.GetFileName package)
    receipt["packageSha256"] <- JsonValue.Create (hash (File.ReadAllBytes package))
    receipt["files"] <- files
    File.WriteAllText (Path.Combine (Path.GetDirectoryName root, "native-receipt.json"), receipt.ToJsonString ())

let refreshInterop root (source: string) =
    let directory = Path.Combine (root, "src/Ranvier.View.WebCore/Interop")
    Directory.CreateDirectory directory |> ignore

    for relative in
        [
            "tests/abi/Native.fs"
            "tests/abi/NativeDom.fs"
            "host/RanvierWebCoreAbi.h"
            "host/RanvierWebCoreDom.h"
        ] do
        let input = Path.Combine (source, relative)

        if not (File.Exists input) then
            failwith (
                input
                + " does not exist; pass the Ranvier.WebCore checkout to refresh-webcore-interop"
            )

        File.Copy (input, Path.Combine (directory, Path.GetFileName relative), true)

        Console.WriteLine (
            relative
            + " -> src/Ranvier.View.WebCore/Interop/"
            + Path.GetFileName relative
        )

let generated root =
    let properties =
        [
            "NuGetPackageRoot"
            "RanvierWebCoreNativeVersion"
            "RanvierDomVersion"
            "RanvierPackageSuffix"
            "UseLocalRanvier"
            "UseLocalRanvierWebCore"
            "RanvierWebCoreNativeDir"
        ]

    let project =
        Path.Combine (root, "src/Ranvier.View.WebCore/Ranvier.View.WebCore.fsproj")

    let result =
        invoke
            root
            "dotnet"
            [
                "msbuild"
                project
                "-nologo"
                "-p:Configuration=Release"
                "-getProperty:" + String.concat "," properties
            ]
            []

    use data = JsonDocument.Parse result

    let prop (name: string) =
        data.RootElement.GetProperty("Properties").GetProperty(name).GetString()

    if
        [ prop "UseLocalRanvier"; prop "UseLocalRanvierWebCore" ]
        |> List.exists (fun value -> not (value.Equals ("false", StringComparison.OrdinalIgnoreCase)))
        || prop "RanvierWebCoreNativeDir" <> ""
    then
        failwith "Wrapper verification requires restored packages without local interop or runtime overrides."

    let packages = prop "NuGetPackageRoot"

    let dom =
        Path.Combine (packages, ("ranvier.dom" + prop "RanvierPackageSuffix").ToLowerInvariant(), (prop "RanvierDomVersion").ToLowerInvariant())

    let native =
        Path.Combine (packages, "ranvier.webcore", (prop "RanvierWebCoreNativeVersion").ToLowerInvariant())

    let inputs =
        [
            Path.Combine (root, "tools/Ranvier.View.WebCore.Generate/bin/Release/net10.0/Ranvier.View.WebCore.Generate.dll")
            Path.Combine (native, "model/dom-api.json")
            Path.Combine (dom, "lib/net10.0/Ranvier.Dom.dll")
            Path.Combine (native, "lib/net10.0/Ranvier.WebCore.dll")
        ]

    for path in inputs do
        if not (File.Exists path) then
            failwith ("Missing restored generator input: " + path)

    let output = Directory.CreateTempSubdirectory ("ranvier-webcore-generated-")

    try
        invoke root "dotnet" (inputs @ [ output.FullName ]) []
        |> Console.Write

        for name in [ "Objects.fs"; "report.txt" ] do
            let content (path: string) =
                File.ReadAllText(path).ReplaceLineEndings("\n")

            let actual = content (Path.Combine (output.FullName, name))

            if
                actual
                <> content (Path.Combine (root, "src/Ranvier.View.WebCore/Generated", name))
            then
                failwith (
                    name
                    + " differs from the canonical model/contracts."
                )

            Console.WriteLine (
                "PASS canonical wrapper generation: "
                + name
                + " "
                + hash (Encoding.UTF8.GetBytes actual)
            )
    finally
        output.Delete true

let callback root generator model contracts interop =
    let output = Directory.CreateTempSubdirectory ("ranvier-view-transition-callback-")

    try
        invoke root "dotnet" [ generator; model; contracts; interop; output.FullName ] []
        |> Console.Write

        let mappings =
            File.ReadLines (Path.Combine (output.FullName, "Objects.fs"))
            |> Seq.filter (fun line -> line.Contains ("result.update <-"))
            |> Seq.toArray

        if mappings.Length = 0 then
            failwith "Document.startViewTransition callback transport was not generated"

        if
            mappings
            |> Array.exists (fun line ->
                not (line.Contains ("scope.ViewTransitionCallback(this.Session, item)"))
                || line.Contains ("result.update <- (match (item).update with Some item when not (isNull (box item)) -> Interop.handle"))
        then
            failwith "Generated options must root the application closure as a native callback."

        Console.WriteLine ("PASS view-transition generated callback transport")
    finally
        output.Delete true

let probe root supplied =
    let directory =
        Directory.CreateDirectory(Path.Combine (root, "artifacts/native-window")).FullName

    let findCompiler (path: string) =
        path.Split (Path.PathSeparator)
        |> Array.map (fun dir -> Path.Combine (dir, "cl.exe"))
        |> Array.tryFind File.Exists

    let path = Environment.GetEnvironmentVariable "PATH"

    let env =
        if
            Option.isNone supplied
            && (findCompiler path).IsSome
        then
            []
        else
            let setup =
                supplied
                |> Option.defaultWith (fun () ->
                    let vswhere =
                        Path.Combine (
                            Environment.GetFolderPath (Environment.SpecialFolder.ProgramFilesX86),
                            "Microsoft Visual Studio/Installer/vswhere.exe"
                        )

                    let install =
                        (invoke
                            root
                            vswhere
                            [
                                "-latest"
                                "-products"
                                "*"
                                "-requires"
                                "Microsoft.VisualStudio.Component.VC.Tools.x86.x64"
                                "-property"
                                "installationPath"
                            ]
                            [])
                            .Trim()

                    if install = "" then
                        failwith "No Visual Studio C++ compiler found. Pass --compiler-environment."

                    Path.Combine (install, "VC/Auxiliary/Build/vcvars64.bat"))

            let script = Path.Combine (directory, "compiler-environment.cmd")

            File.WriteAllText (
                script,
                "@call \""
                + setup
                + "\" >nul\r\n@set PATH\r\n@set INCLUDE\r\n@set LIB\r\n"
            )

            let values =
                invoke directory "cmd.exe" [ "/d"; "/c"; "compiler-environment.cmd" ] []

            values.Split ('\n')
            |> Array.choose (fun line ->
                let index = line.IndexOf ('=')

                if index > 0 then
                    Some (line[.. index - 1].ToUpperInvariant(), line.Substring(index + 1).TrimEnd('\r'))
                else
                    None)
            |> Array.toList

    let compiler =
        findCompiler (
            Map.ofList env
            |> Map.tryFind "PATH"
            |> Option.defaultValue path
        )
        |> Option.defaultWith (fun () -> failwith "Selected environment lacks cl.exe.")

    invoke
        directory
        compiler
        [
            "/nologo"
            "/std:c++20"
            "/EHsc"
            "/W4"
            Path.Combine (root, "tests/native-window/UiAutomationProbe.cpp")
            "/Fe:"
            + Path.Combine (directory, "UiAutomationProbe.exe")
            "/Fo:" + directory + "/"
            "/link"
            "Uiautomationcore.lib"
            "Ole32.lib"
            "OleAut32.lib"
            "User32.lib"
            "Uuid.lib"
        ]
        env
    |> Console.Write
