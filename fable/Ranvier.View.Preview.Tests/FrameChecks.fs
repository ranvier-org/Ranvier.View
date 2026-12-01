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

let private payloadOf (length: int) =
    Array.init length (fun i -> byte (i % 251))

/// A JSON frame carrying the raw bytes as its payload.
let private rawJson (payload: byte[]) =
    let length = payload.Length
    Array.concat [ [| byte length; byte (length >>> 8); 0uy; 0uy; 0uy |]; payload ]

let private decodeRaw (payload: byte[]) =
    let bytes = rawJson payload
    FrameReader().Push(bytes, 0, bytes.Length)

let private ascii (text: string) =
    Array.map byte (text.ToCharArray ())

/// The text of an invalid payload keeps the valid text around the damage and gains a U+FFFD.
let private repaired (before: string) (damage: byte[]) (after: string) =
    match decodeRaw (Array.concat [ ascii before; damage; ascii after ]) with
    | [ Json text ] ->
        text.StartsWith before
        && text.EndsWith after
        && text.Contains "\uFFFD"
    | _ -> false

/// <summary>The named checks, each a function that raises when it fails.</summary>
let cases: (string * (unit -> unit)) array =
    [|
        "each frame round-trips through encode and Push",
        fun () ->
            for frame in frames do
                let bytes = Frame.encode frame
                expect (FrameReader().Push(bytes, 0, bytes.Length) = [ frame ]) "round trip"

        "the header is a little-endian length and a kind",
        fun () ->
            expect (Frame.encode (Binary [| 9uy; 8uy |]) = [| 2uy; 0uy; 0uy; 0uy; 1uy; 9uy; 8uy |]) "binary"
            expect (Frame.encode (Json "a") = [| 1uy; 0uy; 0uy; 0uy; 0uy; 97uy |]) "json"

        "three frames split at every byte boundary come out whole and in order",
        fun () ->
            let all =
                frames
                |> List.take 3
                |> List.map Frame.encode
                |> Array.concat

            for cut in 0 .. all.Length do
                let reader = FrameReader ()
                let first = reader.Push (all, 0, cut)
                let second = reader.Push (all, cut, all.Length - cut)
                expect (first @ second = List.take 3 frames) $"cut at {cut}"

        "a header announcing 64 MiB + 1 raises",
        fun () ->
            let header = [| 1uy; 0uy; 0uy; 4uy; 0uy |]

            expect
                (raises (fun () ->
                    FrameReader().Push(header, 0, header.Length)
                    |> ignore))
                "oversize"

        "a header announcing exactly 64 MiB waits for its payload",
        fun () ->
            let header = [| 0uy; 0uy; 0uy; 4uy; 1uy |]
            expect (FrameReader().Push(header, 0, header.Length) = []) "waiting"

        "kind 7 raises",
        fun () ->
            let header = [| 0uy; 0uy; 0uy; 0uy; 7uy |]

            expect
                (raises (fun () ->
                    FrameReader().Push(header, 0, header.Length)
                    |> ignore))
                "kind"

        "a JSON text with non-ASCII characters and a character outside the BMP round-trips",
        fun () ->
            let text = "é→😀"
            let bytes = Frame.encode (Json text)
            // é is 2 bytes, → is 3, the emoji is 4, and the header is 5.
            expect (bytes.Length = 5 + 2 + 3 + 4) "UTF-8 length"
            expect (FrameReader().Push(bytes, 0, bytes.Length) = [ Json text ]) "round trip"

        "a payload over the initial buffer fed in 7-byte chunks comes out whole",
        fun () ->
            let frame = Binary (payloadOf 3000)
            let bytes = Frame.encode frame
            let reader = FrameReader ()
            let mutable out = []
            let mutable at = 0

            while at < bytes.Length do
                let count = min 7 (bytes.Length - at)
                out <- out @ reader.Push (bytes, at, count)
                at <- at + count

            expect (out = [ frame ]) "3000-byte payload"

        "frames fed one byte at a time come out whole and in order",
        fun () ->
            let all = [ Binary (payloadOf 400); Json "é→😀"; Binary (payloadOf 700) ]
            let bytes = all |> List.map Frame.encode |> Array.concat
            let reader = FrameReader ()
            let mutable out = []

            for i in 0 .. bytes.Length - 1 do
                out <- out @ reader.Push (bytes, i, 1)

            expect (out = all) "one byte at a time"

        "a partial frame behind a completed one is compacted, not lost",
        fun () ->
            let first = Binary (payloadOf 400)
            let second = Binary (payloadOf 700)

            let bytes =
                [ first; second ]
                |> List.map Frame.encode
                |> Array.concat

            let reader = FrameReader ()
            // 405 bytes of the first frame and 500 of the second: the rest overflows the 1024-byte buffer at start > 0.
            let early = reader.Push (bytes, 0, 905)
            let late = reader.Push (bytes, 905, bytes.Length - 905)
            expect (early = [ first ]) "first frame"
            expect (late = [ second ]) "second frame"

        "a length with the top bit set raises",
        fun () ->
            let header = [| 255uy; 255uy; 255uy; 255uy; 0uy |]

            expect
                (raises (fun () ->
                    FrameReader().Push(header, 0, header.Length)
                    |> ignore))
                "huge"

        "a stray continuation byte decodes to U+FFFD between the valid text", fun () -> expect (repaired "ab" [| 0x80uy |] "cd") "continuation"

        "a truncated sequence decodes to U+FFFD, inside and at the end of the payload",
        fun () ->
            expect (repaired "ab" [| 0xE2uy; 0x82uy |] "cd") "inside"
            expect (repaired "ab" [| 0xE2uy; 0x82uy |] "") "at the end"
            expect (repaired "ab" [| 0xF0uy; 0x9Fuy; 0x98uy |] "") "four-byte lead at the end"

        "an overlong form decodes to U+FFFD",
        fun () ->
            expect (repaired "ab" [| 0xC0uy; 0x80uy |] "cd") "C0 80"
            expect (repaired "ab" [| 0xE0uy; 0x80uy; 0x80uy |] "cd") "E0 80 80"

        "a lead byte of 0xF5 or more decodes to U+FFFD",
        fun () ->
            expect (repaired "ab" [| 0xF5uy; 0x80uy; 0x80uy; 0x80uy |] "cd") "F5"
            expect (repaired "ab" [| 0xFFuy |] "cd") "FF"

        "an encoded surrogate in UTF-8 decodes to U+FFFD", fun () -> expect (repaired "ab" [| 0xEDuy; 0xA0uy; 0x80uy |] "cd") "ED A0 80"

        "an unpaired surrogate encodes to U+FFFD and keeps the text around it",
        fun () ->
            let high, low = string (char 0xD800), string (char 0xDC00)

            for damaged in [ "ab" + high + "cd"; "ab" + low + "cd"; "ab" + high ] do
                let bytes = Frame.encode (Json damaged)

                match FrameReader().Push(bytes, 0, bytes.Length) with
                | [ Json text ] -> expect (text.StartsWith "ab" && text.Contains "\uFFFD") damaged
                | _ -> failwith damaged
    |]
