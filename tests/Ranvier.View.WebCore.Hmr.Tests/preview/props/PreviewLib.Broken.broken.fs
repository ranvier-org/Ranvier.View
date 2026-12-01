// Written by hand, not generated: a preview whose build throws, which `preview-open.json` fails to open.
module RanvierPreview.PreviewLib_Broken_broken

open Ranvier.View.Preview

let preview: Preview =
    Preview.create "PreviewLib.Broken.broken" (fun p ->
        let _ = p.Value("word", Knob.string, "")
        failwith "the props build throws")
