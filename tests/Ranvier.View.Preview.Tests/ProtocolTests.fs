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

let private pushAll (reader: FrameReader) (bytes: byte[]) = reader.Push (bytes, 0, bytes.Length)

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
                let all = frames |> List.take 3 |> List.map Frame.encode |> Array.concat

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
                let message: Set = {| t = "set"; path = "count"; value = "3" |}
                let json = JsonSerializer.Serialize message
                // F# orders the fields of an anonymous record alphabetically, so the text is compared as an object.
                use document = JsonDocument.Parse json
                let fields = [ for property in document.RootElement.EnumerateObject () -> property.Name, property.Value.GetString () ]
                Expect.equal (List.sort fields) [ "path", "count"; "t", "set"; "value", "3" ] "json"
                let back = JsonSerializer.Deserialize<Set> json
                Expect.equal back message "back"
        ]
