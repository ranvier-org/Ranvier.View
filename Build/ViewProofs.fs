module Build.ViewProofs

open System
open System.IO
open System.Text.RegularExpressions
open Ranvier.Build

let root = Directory.GetCurrentDirectory ()
let directory = Path.Combine (root, "proofs")
let project = "Tools/ProofTools.fsproj"

let read name =
    File.ReadAllText(Path.Combine (directory, name)).Replace("\r", "")

let private distro =
    match Environment.GetEnvironmentVariable "RANVIER_WSL_DISTRO" with
    | null
    | "" -> "Ubuntu"
    | name -> name

let private wsl folder program args =
    Cmd.exec
        "wsl.exe"
        ([ "-d"; distro; "--cd"; folder; "--"; program ]
         @ args)

let private switchArguments program args =
    let setup =
        """export PATH="$HOME/.local/bin:$PATH" OPAMYES=1
gmp="$HOME/.local/gmp"
if test -d "$gmp/lib"; then
    export CPATH="$gmp/include${CPATH:+:$CPATH}" LIBRARY_PATH="$gmp/lib${LIBRARY_PATH:+:$LIBRARY_PATH}" LD_LIBRARY_PATH="$gmp/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
fi
exec opam "$@" """

    [
        "-c"
        setup.Replace ("\r", "")
        "proofs"
        "exec"
        "--switch=ranvier-proofs"
        "--"
        program
    ]
    @ args

let private opamAt folder program args =
    let invocation = switchArguments program args

    if OperatingSystem.IsWindows () then
        wsl folder "sh" invocation
    else
        Cmd.exec "sh" invocation |> Cmd.workdir folder

let opam = opamAt directory

let private onPath name =
    Environment.GetEnvironmentVariable("PATH").Split(Path.PathSeparator)
    |> Array.exists (fun folder -> File.Exists (Path.Combine (folder, name)))

let dotnet =
    match Environment.GetEnvironmentVariable "RANVIER_DOTNET" with
    | null
    | "" when OperatingSystem.IsWindows () || onPath "dotnet" -> "dotnet"
    | null
    | "" when onPath "dotnet.exe" -> "dotnet.exe"
    | null
    | "" -> "/mnt/c/Program Files/dotnet/dotnet.exe"
    | path -> path

let private siteCommand args =
    let command = Cmd.exec dotnet args

    if
        not (OperatingSystem.IsWindows ())
        && dotnet.EndsWith (".exe", StringComparison.OrdinalIgnoreCase)
    then
        let inherited = Environment.GetEnvironmentVariable "WSLENV"

        let names =
            [ inherited; "PROOFS_BASE_URL" ]
            |> List.filter (String.IsNullOrEmpty >> not)

        command
        |> Cmd.env "WSLENV" (String.concat ":" names)
    else
        command

let compile =
    stage "compile Rocq theories" {
        opam "rocq" [ "makefile"; "-f"; "_CoqProject"; "-o"; "Makefile.rocq" ]
        opam "make" [ "-f"; "Makefile.rocq"; "-j" + string Environment.ProcessorCount ]
    }

let comparePrograms seed (programs: string) (expected: string) (actual: string) =
    if expected <> actual then
        let fs = expected.Split '\n'
        let ml = actual.Split '\n'
        let inputs = programs.Split '\n'

        let row =
            seq { 0 .. max fs.Length ml.Length - 1 }
            |> Seq.find (fun i -> Array.tryItem i fs <> Array.tryItem i ml)

        let at lines =
            Array.tryItem row lines
            |> Option.defaultValue "<end>"

        failwith $"Mismatch at seed {seed}, program {row}\nprogram: {at inputs}\nF#: {at fs}\nRocq: {at ml}"

let checkFresh expected generated diagnostic =
    if
        File.ReadAllBytes expected
        <> File.ReadAllBytes generated
    then
        failwith diagnostic

let differential count seed =
    proc {
        let work =
            Path.Combine (directory, "differential", ".run." + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory (work) |> ignore

        try
            for file in [ "engine.ml"; "engine.mli"; "driver.ml" ] do
                File.Copy (Path.Combine (directory, "differential", file), Path.Combine (work, file))

            let! compiler =
                proc {
                    if OperatingSystem.IsWindows () then
                        let! probe =
                            wsl work "sh" [ "-c"; "command -v ocamlopt" ]
                            |> Proc.attempt

                        if probe.ExitCode = 0 then
                            return wsl work "ocamlopt"
                        else
                            return opamAt work "ocamlopt"
                    elif onPath "ocamlopt" then
                        return Cmd.exec "ocamlopt"
                    else
                        return opamAt work "ocamlopt"
                }

            do!
                compiler [ "-w"; "-a"; "engine.mli"; "engine.ml"; "driver.ml"; "-o"; "driver" ]
                |> Cmd.workdir work
                |> Proc.run

            do!
                Cmd.exec
                    dotnet
                    [
                        "run"
                        "--project"
                        project
                        "-c"
                        "Release"
                        "--"
                        "generate"
                        string count
                        string seed
                        Path.GetRelativePath (directory, work)
                    ]
                |> Proc.run

            let programs =
                File.ReadAllText(Path.Combine (work, "programs.txt")).Replace("\r", "")

            let! actual =
                (if OperatingSystem.IsWindows () then
                     wsl work "./driver" []
                 else
                     Cmd.exec (Path.Combine (work, "driver")) [])
                |> Cmd.stdinText programs
                |> Proc.raw

            let expected = File.ReadAllText(Path.Combine (work, "fsharp.txt")).Replace("\r", "")
            comparePrograms seed programs expected actual.Stdout

            let! ctx = Proc.context
            ctx.WriteLine $"differential: {count}/{count} matched (seed {seed})"
        finally
            Directory.Delete (work, true)
    }

let comments () =
    for file in File.ReadLines (Path.Combine (directory, "_CoqProject")) do
        if
            file.StartsWith ("theories/", StringComparison.Ordinal)
            && file.EndsWith (".v", StringComparison.Ordinal)
        then
            let lines = File.ReadAllLines (Path.Combine (directory, file))

            for index in 0 .. lines.Length - 1 do
                let declaration =
                    Regex.Match (lines[index], @"^\s*(?:Theorem|Corollary)\s+([A-Za-z0-9_']+)")

                if declaration.Success then
                    let mutable k = index - 1

                    if
                        k < 0
                        || not (lines[k].TrimEnd().EndsWith("*)", StringComparison.Ordinal))
                    then
                        failwith (
                            "Missing documentation for "
                            + declaration.Groups[1].Value
                        )

                    while k >= 0
                          && not (lines[k].TrimStart().StartsWith("(*", StringComparison.Ordinal)) do
                        k <- k - 1

                    if
                        k < 0
                        || not (lines[k].TrimStart().StartsWith("(**md", StringComparison.Ordinal))
                    then
                        failwith (
                            "Missing Markdown comment for "
                            + declaration.Groups[1].Value
                        )

                    let title = lines[k].TrimStart().Substring(5).Trim()
                    let first = if title = "" then lines[k + 1].Trim() else title

                    if not (Regex.IsMatch (first, @"^\*\*(.+)\*\*\s*$")) then
                        failwith ("Missing title for " + declaration.Groups[1].Value)

let auditSources (assumptions: string array) =
    let expected =
        Regex.Matches(read "theories/Audit.v", @"(?m)^\s*Print Assumptions ").Count

    let closed =
        assumptions
        |> Array.filter (fun s -> s.StartsWith ("Closed under the global context", StringComparison.Ordinal))
        |> Array.length

    if
        closed <> expected
        || assumptions
           |> Array.exists (fun s -> s.StartsWith ("Axioms:", StringComparison.Ordinal))
    then
        failwith "Unclosed or missing proof obligations"

    let forbidden =
        Regex (@"(?<![A-Za-z0-9_'])(?:Admitted|admit|give_up|Admit\s+Obligations|Axioms?)(?![A-Za-z0-9_'])")

    let parameters =
        Regex (
            @"^\s*(?:(?:#\[[^\]]*\]\s*|(?:Local|Global|Program|Polymorphic|Monomorphic|Private|Cumulative|NonCumulative)\s+))*(?:Parameters?|Conjectures?)(?![A-Za-z0-9_'])"
        )

    let files =
        Directory.GetFiles (Path.Combine (directory, "theories"), "*.v", SearchOption.AllDirectories)

    if Array.isEmpty files then
        failwith "No theories to audit"

    for file in files do
        for line in File.ReadLines file do
            if forbidden.IsMatch line || parameters.IsMatch line then
                failwith ("Unproved declaration in " + file + ": " + line)

    let fixtures = read "theories/Conformance/Expected.v"
    let checks = read "theories/Conformance/Check.v"
    let names = Regex.Matches (fixtures, @"(?m)^Definition exp_(\w+) ")

    if names.Count = 0 then
        failwith "Expected.v defines no scenarios"

    for m in names do
        let n = m.Groups[1].Value

        if
            not (
                Regex.IsMatch (checks, "(?m)^Example check_" + n + "( |$)")
                && Regex.IsMatch (checks, "(?m)exp_" + n + @"\.$")
            )
        then
            failwith ("Missing conformance check for " + n)


let audit =
    stage "check" {
        workdir directory
        compile

        proc {
            let! capture =
                opam "rocq" [ "compile"; "-Q"; "theories"; "RanvierView"; "theories/Audit.v" ]
                |> Proc.raw

            auditSources ((capture.Stdout + "\n" + capture.Stderr).Split '\n')

            let output = Path.Combine (directory, ".Expected." + Guid.NewGuid().ToString("N"))

            try
                do!
                    Cmd.exec
                        dotnet
                        [
                            "run"
                            "--project"
                            project
                            "-c"
                            "Release"
                            "--"
                            "scenarios"
                            Path.GetRelativePath (directory, output)
                        ]
                    |> Proc.run

                checkFresh (Path.Combine (directory, "theories/Conformance/Expected.v")) output "Expected.v differs from regenerated scenarios"
            finally
                File.Delete output

            for name in [ "engine.mli"; "engine.ml" ] do
                checkFresh
                    (Path.Combine (directory, "differential", name))
                    (Path.Combine (directory, name))
                    ("Differential extraction differs for " + name)

            do! differential 400 1
            let! ctx = Proc.context

            let theoremCount =
                Regex.Matches(read "theories/Audit.v", @"(?m)^\s*Print Assumptions ").Count

            let scenarios =
                Regex.Matches(read "theories/Conformance/Check.v", @"(?m)^\s*Example\s+check_S").Count

            ctx.WriteLine $"check.sh: OK ({theoremCount} theorems closed, {scenarios} conformance scenarios, 400 differential programs)"
        }
    }

let commands =
    command "proofs" {
        command "exec" {
            stage "run a program in the proof toolchain" {
                let! program = Arg.string "program"
                and! args = Arg.strings "args"
                workdir directory

                opam program args
            }
        }

        command "build" {
            stage "build" {
                workdir directory
                compile
            }
        }

        command "check" { audit }
        command "comments" { stage "check theorem comments" { proc { comments () } } }

        command "differential" {
            stage "differential" {
                let! count = Opt.int "--count" |> Opt.def 400
                and! seed = Opt.int "--seed" |> Opt.def 1
                workdir directory

                differential count seed
            }
        }

        command "site" {
            stage "site" {
                workdir directory
                compile
                proc { comments () }

                stage "capture and publish documentation" {
                    workdir (Path.Combine (directory, "site"))

                    proc {
                        Directory.CreateDirectory (Path.Combine (directory, "site", ".work"))
                        |> ignore
                    }

                    siteCommand [ "build"; "-c"; "Release"; "--nologo"; "-v"; "q" ]

                    proc {
                        let prefix =
                            if OperatingSystem.IsWindows () then
                                [ "wsl.exe"; "-d"; distro; "--" ]
                            elif dotnet.EndsWith (".exe", StringComparison.OrdinalIgnoreCase) then
                                [ "wsl.exe"; "-d"; Environment.GetEnvironmentVariable "WSL_DISTRO_NAME"; "--" ]
                            else
                                []

                        let rocqCommand =
                            prefix @ ("sh" :: switchArguments "rocq" [])
                            |> List.map (fun word -> "'" + word.Replace ("'", "'\"'\"'") + "'")
                            |> String.concat " "

                        do!
                            siteCommand
                                [
                                    "run"
                                    "-c"
                                    "Release"
                                    "--no-build"
                                    "--"
                                    "rocq-capture"
                                    "--rocq"
                                    rocqCommand
                                    "--out"
                                    ".work/facts.json"
                                ]
                            |> Proc.run
                    }

                    siteCommand [ "run"; "-c"; "Release"; "--no-build"; "--"; "build"; "--strict" ]
                }
            }
        }
    }
