module PreviewHarness.Program

[<EntryPoint>]
let main argv =
    Ranvier.View.WebCore.Hmr.Dev.Preview argv
