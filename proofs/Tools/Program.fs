module ProofTools

open System.IO

[<EntryPoint>]
let main args =
    let expected =
        Path.Combine (__SOURCE_DIRECTORY__, "..", "theories", "Conformance", "Expected.v")

    match args with
    | [| "scenarios" |] -> Scenarios.emitExpected expected
    | [| "scenarios"; path |] -> Scenarios.emitExpected path
    | [| "generate" |] -> Generate.run 400 1 "."
    | [| "generate"; count |] -> Generate.run (int count) 1 "."
    | [| "generate"; count; seed |] -> Generate.run (int count) (int seed) "."
    | [| "generate"; count; seed; directory |] -> Generate.run (int count) (int seed) directory
    | _ -> invalidArg "args" "Expected scenarios [PATH] or generate [COUNT [SEED [DIRECTORY]]]"

    0
