module Ranvier.View.Build.AnalyzerHostTests

open System
open Ranvier.Build

let private suite name arguments =
    let python = if OperatingSystem.IsWindows () then "python" else "python3"

    Cmd.exec
        python
        (("tools/Ranvier.Analyzers.Host/tests/test_"
          + name
          + ".py")
         :: arguments)

let controls =
    command "analyzer-host-controls" {
        description "Run analyzer package, receipt and publication harness contract tests"

        stage "verify analyzer host contracts" {
            let! selected = Opt.string "--suite" |> Opt.def "all"

            let suites =
                [
                    "consumer"
                    "publication"
                    "provider_qualification"
                    "verify_analyzer_group"
                    "write_repository_nuget_config"
                ]

            let names =
                if selected = "all" then
                    suites
                elif List.contains selected suites then
                    [ selected ]
                else
                    invalidArg "--suite" ("Unknown analyzer suite: " + selected)

            for name in names do
                suite name []
        }
    }

let startup =
    command "analyzer-host-startup" {
        description "Exercise the packaged analyzer host in an isolated directory"

        stage "test analyzer host startup" {
            let! folder = Opt.string "--host-directory" |> Opt.required
            and! dotnet = Opt.string "--dotnet" |> Opt.def "dotnet"
            suite "host" [ "--host-directory"; folder; "--dotnet"; dotnet ]
        }
    }

let package =
    command "analyzer-host-package" {
        description "Check the host package layout, runtime configuration and reviewed vendor payload"

        stage "test analyzer host package" {
            let! path = Opt.string "--package" |> Opt.required
            and! upstream = Opt.string "--upstream-package" |> Opt.required
            suite "package" [ "--package"; path; "--upstream-package"; upstream ]
        }
    }

let consumer root =
    command "analyzer-consumer" {
        description "Run the packaged analyzer's external-consumer integration scenarios"

        stage "qualify the external consumer" {
            let! required =
                [ "--host-feed"; "--evidence-dir" ]
                |> Input.traverse (fun name ->
                    Opt.string name
                    |> Opt.required
                    |> Input.map (fun value -> [ name; value ]))

            and! options =
                [
                    "--repo-root", root
                    "--sdk-version", "10.0.403"
                    "--dotnet", "dotnet"
                    "--timeout-seconds", "540"
                ]
                |> Input.traverse (fun (name, fallback) ->
                    Opt.string name
                    |> Opt.def fallback
                    |> Input.map (fun value -> [ name; value ]))

            and! isPublic = Opt.flag "--public-source"

            suite
                "consumer"
                ([
                    "--run-external"
                    if isPublic then
                        "--public-source"
                 ]
                 @ List.concat required
                 @ List.concat options)
        }
    }
