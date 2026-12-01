/// Writes `<--output>/<--single>` from the file RANVIER_CSS_STUB_FROM names, as ranvier-css-compile writes its single
/// stylesheet. It exits with 3 when that file is missing, and with 2 when an argument or the variable is missing.
/// RANVIER_CSS_STUB_SLEEP_MS delays it, RANVIER_CSS_STUB_EXIT makes it exit with that code without writing, and
/// RANVIER_CSS_STUB_DONE names a file it appends its exit code to once it ends.
module CssStub.Program

open System
open System.IO
open System.Threading

[<EntryPoint>]
let main argv =
    let variable (name: string) =
        match Environment.GetEnvironmentVariable name with
        | null
        | "" -> None
        | text -> Some text

    let value (name: string) =
        match Array.tryFindIndex ((=) name) argv with
        | Some i when i + 1 < argv.Length -> Some argv[i + 1]
        | _ -> None

    match variable "RANVIER_CSS_STUB_LOG" with
    | Some log ->
        File.AppendAllText (
            log,
            String.Join ("\t", Array.append [| Directory.GetCurrentDirectory () |] argv)
            + "\n"
        )
    | None -> ()

    match variable "RANVIER_CSS_STUB_SLEEP_MS" with
    | Some ms -> Thread.Sleep (int ms)
    | None -> ()

    let code =
        match variable "RANVIER_CSS_STUB_EXIT" with
        | Some code -> int code
        | None ->
            match value "--output", value "--single", variable "RANVIER_CSS_STUB_FROM" with
            | Some output, Some single, Some from ->
                if File.Exists from then
                    Directory.CreateDirectory output |> ignore
                    File.WriteAllText (Path.Combine (output, single), File.ReadAllText from)
                    0
                else
                    eprintfn "css stub: there is no file at %s" from
                    3
            | _ ->
                eprintfn "css stub: --output, --single and RANVIER_CSS_STUB_FROM are required"
                2

    match variable "RANVIER_CSS_STUB_DONE" with
    | Some file -> File.AppendAllText (file, $"exit {code}\n")
    | None -> ()

    code
