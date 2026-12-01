/// Writes `<--output>/<--single>` from the file RANVIER_CSS_STUB_FROM names, as ranvier-css-compile writes its single
/// stylesheet. It exits with 3 when that file is missing, and with 2 when an argument or the variable is missing.
module CssStub.Program

open System
open System.IO

[<EntryPoint>]
let main argv =
    let value (name: string) =
        match Array.tryFindIndex ((=) name) argv with
        | Some i when i + 1 < argv.Length -> Some argv[i + 1]
        | _ -> None

    match Environment.GetEnvironmentVariable "RANVIER_CSS_STUB_LOG" with
    | null
    | "" -> ()
    | log ->
        File.AppendAllText (
            log,
            String.Join ("\t", Array.append [| Directory.GetCurrentDirectory () |] argv)
            + "\n"
        )

    match value "--output", value "--single", Environment.GetEnvironmentVariable "RANVIER_CSS_STUB_FROM" with
    | Some output, Some single, from when not (String.IsNullOrEmpty from) ->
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
