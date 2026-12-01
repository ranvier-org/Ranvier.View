# Ranvier.View.Preview

The live component preview of [Ranvier.View](../Ranvier.View/README.md): the pipe protocol, the knob model and the
reflection that the preview host and the editor extension share.

Applications never reference this package. The preview host (`Ranvier.View.WebCore.Hmr`) loads it from a generated
harness project that lives under `.ionide/ranvier/preview/`, so nothing is added to an application's own project.

## Protocol

Protocol version 1.0. A frame is a 4-byte little-endian payload length, one byte of kind (0 for UTF-8 JSON, 1 for
binary) and the payload, which is at most 64 MiB. `Protocol.fs` depends on FSharp.Core alone and compiles under
.NET and Fable; the package ships it as a Fable source so the editor extension compiles the same file.
