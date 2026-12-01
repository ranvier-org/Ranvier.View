/// <summary>The frame codec checks that run on .NET and under Node, through frames.test.mjs.</summary>
module FrameChecks

open Ranvier.View.Preview.Protocol

let private expect (condition: bool) (message: string) =
    if not condition then
        failwith message

let private frames =
    [
        Json """{"t":"hello"}"""
        Binary [| 1uy; 2uy; 3uy; 255uy |]
        Json "é→😀"
        Binary [||]
    ]

let private raises (run: unit -> unit) =
    try
        run ()
        false
    with _ ->
        true

/// <summary>The named checks, each a function that raises when it fails.</summary>
let cases: (string * (unit -> unit)) array =
    [|
        "each frame round-trips through encode and Push",
        fun () ->
            for frame in frames do
                let bytes = Frame.encode frame
                expect (FrameReader().Push (bytes, 0, bytes.Length) = [ frame ]) "round trip"

        "the header is a little-endian length and a kind",
        fun () ->
            expect (Frame.encode (Binary [| 9uy; 8uy |]) = [| 2uy; 0uy; 0uy; 0uy; 1uy; 9uy; 8uy |]) "binary"
            expect (Frame.encode (Json "a") = [| 1uy; 0uy; 0uy; 0uy; 0uy; 97uy |]) "json"

        "three frames split at every byte boundary come out whole and in order",
        fun () ->
            let all = frames |> List.take 3 |> List.map Frame.encode |> Array.concat

            for cut in 0 .. all.Length do
                let reader = FrameReader ()
                let first = reader.Push (all, 0, cut)
                let second = reader.Push (all, cut, all.Length - cut)
                expect (first @ second = List.take 3 frames) $"cut at {cut}"

        "a header announcing 64 MiB + 1 raises",
        fun () ->
            let header = [| 1uy; 0uy; 0uy; 4uy; 0uy |]
            expect (raises (fun () -> FrameReader().Push (header, 0, header.Length) |> ignore)) "oversize"

        "a header announcing exactly 64 MiB waits for its payload",
        fun () ->
            let header = [| 0uy; 0uy; 0uy; 4uy; 1uy |]
            expect (FrameReader().Push (header, 0, header.Length) = []) "waiting"

        "kind 7 raises",
        fun () ->
            let header = [| 0uy; 0uy; 0uy; 0uy; 7uy |]
            expect (raises (fun () -> FrameReader().Push (header, 0, header.Length) |> ignore)) "kind"

        "a JSON text with non-ASCII characters and a character outside the BMP round-trips",
        fun () ->
            let text = "é→😀"
            let bytes = Frame.encode (Json text)
            // é is 2 bytes, → is 3, the emoji is 4, and the header is 5.
            expect (bytes.Length = 5 + 2 + 3 + 4) "UTF-8 length"
            expect (FrameReader().Push (bytes, 0, bytes.Length) = [ Json text ]) "round trip"
    |]
