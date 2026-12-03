module Ranvier.View.Build.SdlTools

open Ranvier.Build
open Ranvier.View.Build.Sdl

let buildLinux root =
    command "sdl-build-linux" {
        description "Build the pinned SDL IBus shared library"

        stage "Build the pinned SDL IBus shared library" {
            let! checkout = Arg.string "checkout"
            and! output = Arg.string "output"
            Proc.ofAsync (async { Commands.BuildLinux (root, checkout, output) })
        }
    }

let candidate root =
    command "sdl-validate-candidate" {
        description "Validate the SDL candidate and write its receipt"

        stage "Validate the SDL candidate and write its receipt" {
            let! package = Opt.string "--package" |> Opt.required
            and! binary = Opt.string "--binary" |> Opt.required
            and! output = Opt.string "--output" |> Opt.required
            Proc.ofAsync (async { Commands.Candidate (root, package, binary, output) })
        }
    }

let qualification root =
    command "sdl-verify-qualification" {
        description "Verify the reviewed local Mozc qualification archive"

        stage "Verify the reviewed local Mozc qualification archive" {
            let! archive = Opt.string "--archive" |> Opt.required
            Proc.ofAsync (async { Commands.Qualification (root, archive) })
        }
    }

let relay root =
    command "sdl-relay-qualification" {
        description "Verify and receive the pinned SDL qualification asset"

        stage "Verify and receive the pinned SDL qualification asset" {
            let! work = Opt.string "--work" |> Opt.required
            Proc.ofAsync (async { Commands.Relay (root, work) })
        }
    }

let publication root =
    command "sdl-verify-publication" {
        description "Verify the reviewed candidate before publication"

        stage "Verify the reviewed candidate before publication" {
            let! work = Opt.string "--work" |> Opt.required
            Proc.ofAsync (async { Commands.Publication (root, work) })
        }
    }

let lifecycle =
    command "sdl-inotify-lifecycle" {
        description "Check SDL IBus descriptors across init and quit"

        stage "Check SDL IBus descriptors across init and quit" {
            let! library = Arg.string "library"
            Proc.ofAsync (async { Commands.Lifecycle (library) })
        }
    }

let controls root =
    command "sdl-controls" {
        description "Run isolated SDL qualification controls"
        stage "Run isolated SDL qualification controls" { Proc.ofAsync (async { Commands.Controls (root) }) }
    }
