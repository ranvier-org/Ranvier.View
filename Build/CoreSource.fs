module Ranvier.View.Build.CoreSource

open System
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Xml.Linq
open Ranvier.Build

let private repository = "https://github.com/ranvier-org/Ranvier.NET"
// Core packages released before the repository was renamed to Ranvier.NET carry this URL.
let private formerRepository = "https://github.com/ranvier-org/Ranvier"

let private compareApi =
    "https://api.github.com/repos/ranvier-org/Ranvier.NET/compare/"

let private property (xml: XDocument) key =
    xml.Descendants ()
    |> Seq.find (fun n -> n.Name.LocalName = key)
    |> fun n -> n.Value.Trim ()

let private source get (package: string) (version: string) =
    let id, ver = package.ToLowerInvariant (), version.ToLowerInvariant ()

    let text =
        get (
            "https://api.nuget.org/v3-flatcontainer/"
            + id
            + "/"
            + ver
            + "/"
            + id
            + ".nuspec"
        )

    let node =
        XDocument.Parse(text).Descendants()
        |> Seq.find (fun n -> n.Name.LocalName = "repository")

    let attribute k =
        match node.Attribute (XName.Get k) with
        | null -> ""
        | a -> a.Value

    let url = (attribute "url").TrimEnd('/')

    let clean =
        if url.EndsWith (".git", StringComparison.Ordinal) then
            url.Substring (0, url.Length - 4)
        else
            url

    if clean <> repository && clean <> formerRepository then
        invalidOp ("Unexpected source repository for " + package)

    let sha = attribute "commit"

    if not (Regex.IsMatch (sha, @"\A[0-9a-f]{40}\z")) then
        invalidOp ("Missing source commit for " + package)

    sha

let private later get first second =
    if first = second then
        first
    else
        let response: string = get (compareApi + first + "..." + second)
        let json = JsonNode.Parse response

        match json["status"].GetValue<string>() with
        | "identical"
        | "ahead" -> second
        | "behind" -> first
        | _ -> invalidOp "Ranvier and Ranvier.Dom release commits have diverged."

let commandFor root =
    command "core-source" {
        description "Resolve the commit containing both pinned Ranvier and Ranvier.Dom releases"

        stage "resolve the core source commit" {
            let! dom = Opt.stringOption "--version"
            and! core = Opt.stringOption "--core-version"
            and! output = Opt.stringOption "--github-output"

            Proc.ofAsync (
                async {
                    use client = new HttpClient (Timeout = TimeSpan.FromSeconds 60.)
                    client.DefaultRequestHeaders.UserAgent.ParseAdd ("Ranvier.View/1.0")

                    let get (url: string) =
                        use req = new HttpRequestMessage (HttpMethod.Get, url)

                        if url.StartsWith (compareApi, StringComparison.Ordinal) then
                            req.Headers.Accept.Add (MediaTypeWithQualityHeaderValue ("application/vnd.github+json"))

                            let token =
                                [ "GH_TOKEN"; "GITHUB_TOKEN" ]
                                |> List.map Environment.GetEnvironmentVariable
                                |> List.tryFind (String.IsNullOrEmpty >> not)

                            token
                            |> Option.iter (fun s -> req.Headers.Authorization <- AuthenticationHeaderValue ("Bearer", s))

                        use response = client.Send req
                        response.EnsureSuccessStatusCode () |> ignore
                        response.Content.ReadAsStringAsync().GetAwaiter().GetResult()

                    let props = XDocument.Load (Path.Combine (root, "Directory.Build.props"))

                    let first =
                        source get "ranvier.dom" (defaultArg dom (property props "RanvierDomVersion"))

                    let second =
                        source get "ranvier" (defaultArg core (property props "RanvierVersion"))

                    let commit = later get first second

                    output
                    |> Option.iter (fun path -> File.AppendAllText (path, "commit=" + commit + "\n"))

                    Console.WriteLine commit
                }
            )
        }
    }

let controls root =
    command "core-source-controls" {
        description "Verify package provenance and compare ancestry using offline fixtures"

        stage "test core source resolution" {
            Proc.ofAsync (
                async {
                    let first, second = String.replicate 40 "a", String.replicate 40 "b"

                    let spec url commit =
                        "<package><metadata><repository url=\""
                        + url
                        + "\" commit=\""
                        + commit
                        + "\"/></metadata></package>"

                    for id in [ "ranvier.dom"; "ranvier" ] do
                        let get url =
                            if
                                url
                                <> "https://api.nuget.org/v3-flatcontainer/"
                                   + id
                                   + "/0.1.0-rc.7/"
                                   + id
                                   + ".nuspec"
                            then
                                invalidOp "Wrong nuspec URL."

                            spec repository first

                        if source get id "0.1.0-RC.7" <> first then
                            invalidOp "Lost source commit."

                    let rejected fn =
                        try
                            fn () |> ignore
                            false
                        with _ ->
                            true

                    for xml in
                        [
                            "<package/>"
                            spec "https://github.com/other/Ranvier" first
                            spec repository "abc"
                            spec repository ""
                        ] do
                        if not (rejected (fun () -> source (fun _ -> xml) "ranvier.dom" "0.1.0")) then
                            invalidOp "Accepted invalid repository metadata."

                    let select status =
                        later (fun _ -> "{\"status\":\"" + status + "\"}") first second

                    if
                        later (fun _ -> failwith "unneeded request") first first
                        <> first
                        || select "ahead" <> second
                        || select "identical" <> second
                        || select "behind" <> first
                        || not (rejected (fun () -> select "diverged"))
                    then
                        invalidOp "Incorrect release ancestry."

                    let sample =
                        XDocument.Parse ("<Project><RanvierDomVersion> 0.1.0-rc.9 </RanvierDomVersion></Project>")

                    if
                        property sample "RanvierDomVersion"
                        <> "0.1.0-rc.9"
                    then
                        invalidOp "Incorrect MSBuild version selection."

                    for name in [ "ci.yml"; "analyzer-host.yml" ] do
                        let workflow = File.ReadAllText (Path.Combine (root, ".github/workflows", name))

                        if
                            not (
                                workflow.Contains ("core-source")
                                && workflow.Contains ("ref: ${{ steps.core.outputs.commit }}")
                                && workflow.Contains ("GH_TOKEN: ${{ github.token }}")
                            )
                            || Regex.IsMatch (workflow, @"ref: [0-9a-f]{40}")
                        then
                            invalidOp ("Incorrect workflow source resolution: " + name)
                }
            )
        }
    }
