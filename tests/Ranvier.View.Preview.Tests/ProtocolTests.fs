module Ranvier.View.Preview.Tests.ProtocolTests

open System.IO
open System.Text.Json
open Expecto
open Ranvier.View.Preview.Protocol

let private frames =
    [
        Json """{"t":"hello"}"""
        Binary [| 1uy; 2uy; 3uy; 255uy |]
        Json "é→😀"
        Binary [||]
    ]

let private pushAll (reader: FrameReader) (bytes: byte[]) =
    reader.Push (bytes, 0, bytes.Length)

let private payloadOf (length: int) =
    Array.init length (fun i -> byte (i % 251))

let private rawJson (payload: byte[]) =
    let length = payload.Length
    Array.concat [ [| byte length; byte (length >>> 8); 0uy; 0uy; 0uy |]; payload ]

let private ascii (text: string) =
    Array.map byte (text.ToCharArray ())

/// The text of an invalid payload keeps the valid text around the damage and gains a U+FFFD.
let private repaired (before: string) (damage: byte[]) (after: string) =
    match pushAll (FrameReader ()) (rawJson (Array.concat [ ascii before; damage; ascii after ])) with
    | [ Json text ] ->
        text.StartsWith before
        && text.EndsWith after
        && text.Contains "\uFFFD"
    | _ -> false

[<Tests>]
let tests =
    testList
        "Protocol"
        [
            testCase "the version is 1.0"
            <| fun () -> Expect.equal (string Major + "." + string Minor) version "version string"

            testCase "each frame round-trips through encode and Push"
            <| fun () ->
                for frame in frames do
                    Expect.equal (pushAll (FrameReader ()) (Frame.encode frame)) [ frame ] "round trip"

            testCase "the header is a little-endian length and a kind"
            <| fun () ->
                Expect.equal (Frame.encode (Binary [| 9uy; 8uy |])) [| 2uy; 0uy; 0uy; 0uy; 1uy; 9uy; 8uy |] "binary"
                Expect.equal (Frame.encode (Json "a")) [| 1uy; 0uy; 0uy; 0uy; 0uy; 97uy |] "json"

            testCase "three frames split at every byte boundary into two chunks come out whole and in order"
            <| fun () ->
                let all =
                    frames
                    |> List.take 3
                    |> List.map Frame.encode
                    |> Array.concat

                for cut in 0 .. all.Length do
                    let reader = FrameReader ()
                    let first = reader.Push (all, 0, cut)
                    let second = reader.Push (all, cut, all.Length - cut)
                    Expect.equal (first @ second) (List.take 3 frames) $"cut at {cut}"

            testCase "a header announcing 64 MiB + 1 raises"
            <| fun () ->
                let header = [| 1uy; 0uy; 0uy; 4uy; 0uy |]
                Expect.throwsT<InvalidDataException> (fun () -> pushAll (FrameReader ()) header |> ignore) "oversize"

            testCase "a header announcing exactly 64 MiB is accepted and waits for its payload"
            <| fun () ->
                let header = [| 0uy; 0uy; 0uy; 4uy; 1uy |]
                Expect.equal (pushAll (FrameReader ()) header) [] "waiting"

            testCase "a length with the top bit set raises"
            <| fun () ->
                let header = [| 255uy; 255uy; 255uy; 255uy; 0uy |]
                Expect.throwsT<InvalidDataException> (fun () -> pushAll (FrameReader ()) header |> ignore) "huge"

            testCase "kind 7 raises"
            <| fun () ->
                let header = [| 0uy; 0uy; 0uy; 0uy; 7uy |]
                Expect.throwsT<InvalidDataException> (fun () -> pushAll (FrameReader ()) header |> ignore) "kind"

            testCase "a JSON text with non-ASCII characters and a character outside the BMP round-trips"
            <| fun () ->
                let text = "é→😀"
                Expect.equal (pushAll (FrameReader ()) (Frame.encode (Json text))) [ Json text ] "non-ASCII"

            testCase "System.Text.Json writes Set as the message of the spec and reads it back"
            <| fun () ->
                let message: Set =
                    {|
                        t = "set"
                        path = "count"
                        value = "3"
                    |}

                let json = JsonSerializer.Serialize message
                // F# orders the fields of an anonymous record alphabetically, so the text is compared as an object.
                use document = JsonDocument.Parse json

                let fields =
                    [
                        for property in document.RootElement.EnumerateObject () -> property.Name, property.Value.GetString ()
                    ]

                Expect.equal (List.sort fields) [ "path", "count"; "t", "set"; "value", "3" ] "json"
                let back = JsonSerializer.Deserialize<Set> json
                Expect.equal back message "back"

            testCase "a payload over the initial buffer fed in 7-byte chunks comes out whole"
            <| fun () ->
                let frame = Binary (payloadOf 3000)
                let bytes = Frame.encode frame
                let reader = FrameReader ()

                let out =
                    [
                        for at in 0..7 .. bytes.Length - 1 do
                            yield! reader.Push (bytes, at, min 7 (bytes.Length - at))
                    ]

                Expect.equal out [ frame ] "3000-byte payload"

            testCase "frames fed one byte at a time come out whole and in order"
            <| fun () ->
                let all = [ Binary (payloadOf 400); Json "é→😀"; Binary (payloadOf 700) ]
                let bytes = all |> List.map Frame.encode |> Array.concat
                let reader = FrameReader ()

                let out =
                    [
                        for i in 0 .. bytes.Length - 1 do
                            yield! reader.Push (bytes, i, 1)
                    ]

                Expect.equal out all "one byte at a time"

            testCase "a partial frame behind a completed one is compacted, not lost"
            <| fun () ->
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
                Expect.equal early [ first ] "first frame"
                Expect.equal late [ second ] "second frame"

            testCase "invalid UTF-8 decodes to U+FFFD and keeps the valid text around it"
            <| fun () ->
                Expect.isTrue (repaired "ab" [| 0x80uy |] "cd") "continuation"
                Expect.isTrue (repaired "ab" [| 0xE2uy; 0x82uy |] "cd") "truncated inside"
                Expect.isTrue (repaired "ab" [| 0xE2uy; 0x82uy |] "") "truncated at the end"
                Expect.isTrue (repaired "ab" [| 0xC0uy; 0x80uy |] "cd") "overlong C0 80"
                Expect.isTrue (repaired "ab" [| 0xE0uy; 0x80uy; 0x80uy |] "cd") "overlong E0 80 80"
                Expect.isTrue (repaired "ab" [| 0xF5uy; 0x80uy; 0x80uy; 0x80uy |] "cd") "F5"
                Expect.isTrue (repaired "ab" [| 0xFFuy |] "cd") "FF"
                Expect.isTrue (repaired "ab" [| 0xEDuy; 0xA0uy; 0x80uy |] "cd") "encoded surrogate"

            testCase "an unpaired surrogate encodes to U+FFFD and keeps the text around it"
            <| fun () ->
                let high, low = string (char 0xD800), string (char 0xDC00)

                for damaged in [ "ab" + high + "cd"; "ab" + low + "cd"; "ab" + high ] do
                    match pushAll (FrameReader ()) (Frame.encode (Json damaged)) with
                    | [ Json text ] -> Expect.isTrue (text.StartsWith "ab" && text.Contains "\uFFFD") damaged
                    | other -> failtestf "%A" other
        ]
