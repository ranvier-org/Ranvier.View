using System.IO.Compression;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ranvier.View.Build.Sdl;

public static partial class Commands
{
    private static void Reject(string diagnostic, Action action)
    {
        try { action(); }
        catch (InvalidDataException ex) when (ex.Message == diagnostic) { return; }
        throw new InvalidOperationException("Expected rejection: " + diagnostic);
    }

    private static JsonObject Changed(JsonObject source, string key, JsonNode? value)
    {
        var result = source.DeepClone().AsObject();
        result[key] = value?.DeepClone();
        return result;
    }

    private sealed class StatusHandler(HttpStatusCode status, string version) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            Require(request.RequestUri!.AbsolutePath.Contains("/" + version + "/"), "Incorrect public package URL");
            return new HttpResponseMessage(status);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => throw new NotSupportedException();
    }

    private static void PublicationControls(JsonObject p, JsonObject relay)
    {
        var version = Str(p,"version");
        Pins(p,version);
        var valid = p.DeepClone().AsObject();
        valid["candidateRun"] = 1L;
        valid["candidateHead"] = new string('a',40);
        valid["packageSha256"] = new string('b',64);
        valid["candidateReceiptSha256"] = new string('c',64);
        Pins(valid,version);
        foreach (var (key,value) in new (string, JsonNode?)[] { ("candidateRun",true),("candidateHead",new string('A',40)),
            ("packageSha256",null),("version",version+".other"),("qualificationRun",null),("qualificationHead",new string('A',40)),
            ("qualificationArtifact",true),("qualificationArtifactSha256",null),("qualificationReceiptSha256",null),("qualificationArchiveSha256",null) })
            Reject(key switch {
                "version" => "Unexpected publication identity",
                "candidateRun" or "qualificationRun" or "qualificationArtifact" => "A reviewed run or artifact is required: " + key,
                _ => "A reviewed exact pin is required: " + key
            }, () => Pins(Changed(valid,key,value),version));
        foreach (var code in new[] { HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.InternalServerError })
        {
            using var client = new HttpClient(new StatusHandler(code,version));
            if (code == HttpStatusCode.NotFound) Absent(client,version);
            else if (code == HttpStatusCode.OK) Reject("Public version already exists", () => Absent(client,version));
            else
            {
                try { Absent(client,version); throw new Exception("Accepted server error"); }
                catch (HttpRequestException ex) when (ex.StatusCode == code && ex.Message == "NuGet returned HTTP 500") { }
            }
        }
        JsonObject run = new() { ["head_sha"]=Str(p,"qualificationHead"), ["event"]="workflow_dispatch", ["path"]=RelayPath,
            ["conclusion"]="success", ["head_branch"]="main" };
        JsonObject artifact = new() { ["name"]="sdl-ibus-local-qualified", ["id"]=p["qualificationArtifact"]!.DeepClone(),
            ["digest"]="sha256:"+Str(p,"qualificationArtifactSha256"), ["expired"]=false };
        var artifacts = new JsonArray(artifact);
        RelayArtifact(run,artifacts,p);
        foreach (var key in new[] { "head_sha","event","path","conclusion","head_branch" })
            Reject("Qualification relay workflow identity or result differs", () => RelayArtifact(Changed(run,key,"wrong"),artifacts,p));
        foreach (var wrong in new[] { new JsonArray(),new JsonArray(artifact.DeepClone(),artifact.DeepClone()),
            new JsonArray(Changed(artifact,"id",1)),new JsonArray(Changed(artifact,"digest","wrong")),new JsonArray(Changed(artifact,"expired",true)) })
            Reject("Qualification relay artifact differs", () => RelayArtifact(run,wrong,p));
        var proof = new JsonObject { ["proofKind"]="local-qualified-relayed", ["testsExecutedByRelay"]=false, ["packageSha256"]=Str(p,"packageSha256"),
            ["candidateRun"]=p["candidateRun"]!.DeepClone(), ["candidateHead"]=Str(p,"candidateHead"), ["sdlSha256"]=SdlSha };
        var data = Changed(Changed(Changed(proof,"relayRun",p["qualificationRun"]),"relayHead",p["qualificationHead"]),"relayWorkflow",WorkflowRef);
        JsonObject candidate = new() { ["sdlSha256"]=SdlSha };
        Binding(data,proof,p,candidate);
        foreach (var (key,value) in new (string,JsonNode)[] { ("testsExecutedByRelay",true),("relayRun",1),("relayHead","wrong"),("relayWorkflow","wrong") })
            Reject("Qualification does not bind the candidate", () => Binding(Changed(data,key,value),proof,p,candidate));
        foreach (var (key,value) in new (string,JsonNode)[] { ("packageSha256","wrong"),("candidateRun",1),("candidateHead","wrong"),("sdlSha256","wrong") })
            Reject("Qualification does not bind the candidate", () => Binding(Changed(data,key,value),Changed(proof,key,value),p,candidate));
        var asset = new JsonObject { ["id"]=relay["asset"]!.DeepClone(), ["name"]=Str(relay,"assetName"), ["size"]=relay["assetBytes"]!.DeepClone(),
            ["digest"]="sha256:"+Str(relay,"assetSha256"), ["uploader"]=new JsonObject { ["login"]=Str(relay,"uploader") }, ["state"]="uploaded" };
        var release = new JsonObject { ["id"]=relay["draftRelease"]!.DeepClone(), ["draft"]=true, ["tag_name"]=Str(relay,"tag"),
            ["target_commitish"]=Str(relay,"targetCommit"), ["author"]=new JsonObject { ["login"]=Str(relay,"author") }, ["assets"]=new JsonArray(asset) };
        Release(release,relay);
        foreach (var (key,value) in new (string,JsonNode)[] { ("draft",false),("target_commitish","wrong"),("assets",new JsonArray()) })
            Reject(key == "assets" ? "Scratch draft asset set differs" : "Scratch draft identity differs", () => Release(Changed(release,key,value),relay));
        foreach (var (key,value) in new (string,JsonNode)[] { ("digest","wrong"),("uploader",new JsonObject { ["login"]="other" }),("size",1),("state","new") })
            Reject("Scratch draft asset identity differs", () => Release(Changed(release,"assets",new JsonArray(Changed(asset,key,value))),relay));
    }


    private static void WorkflowControls(string root)
    {
        string Load(string name) => File.ReadAllText(Path.Combine(root,".github/workflows",name+".yml")).ReplaceLineEndings("\n");
        static void Contains(string text, params string[] values)
        {
            foreach (var value in values) Require(text.Contains(value), "Workflow lacks " + value);
        }
        static void Excludes(string text, params string[] values)
        {
            foreach (var value in values) Require(!text.Contains(value,StringComparison.OrdinalIgnoreCase), "Unexpected workflow content: " + value);
        }
        var build = Load("sdl-ibus-candidate");
        var relay = Load("sdl-ibus-qualification-relay");
        Contains(build, Revision, "sdl-build-linux", "sdl-validate-candidate");
        Contains(relay, "sdl-relay-qualification");
        Excludes(build.Replace(Id,"",StringComparison.OrdinalIgnoreCase),"webcore");
        Excludes(relay,"cmake");
        foreach (var workflow in new[] { build,relay })
            Excludes(workflow,"id-token:","nuget push");
        var jobs = Load("publish").Split("\njobs:\n",2)[1];
        var matches = Regex.Matches(jobs,@"^  ([a-z][a-z0-9-]*):$",RegexOptions.Multiline);
        var blocks = matches.Select((m,i) => (name:m.Groups[1].Value, text:jobs[m.Index..(i+1<matches.Count ? matches[i+1].Index : jobs.Length)]))
            .ToDictionary(x=>x.name,x=>x.text);
        var allowed = new HashSet<string> { "publish-sdl-ibus","publish","publish-analyzers","qualify-public-analyzers" };
        foreach (var name in new[] { "publish-anime","verify-published" })
            if (blocks.TryGetValue(name,out var block))
            {
                Contains(block,"\n    needs: publish\n");
                Excludes(block,"always()","failure()","cancelled()");
                allowed.Add(name);
            }
        Require(allowed.SetEquals(blocks.Keys), "Unexpected publication jobs");
        var job = blocks["publish-sdl-ibus"];
        foreach (var workflow in new[] { job,build,relay })
            Contains(workflow,"if: \u0024{{ false &&","github.event_name == 'workflow_dispatch'","github.ref == 'refs/heads/main'");
        Contains(job,"inputs.sdl_ibus == 'publish'");
        var verify = job.IndexOf("sdl-verify-publication",StringComparison.Ordinal);
        var login = job.IndexOf("NuGet/login@v1",StringComparison.Ordinal);
        Require(verify >= 0 && verify < login && login < job.IndexOf("dotnet nuget push",StringComparison.Ordinal),
            "SDL publication verification must precede login and push");
        Excludes(job,"--skip-duplicate","--require-view-cohort");
        Contains(blocks["publish"],"github.event.workflow_run.name == 'CI'","github.event.workflow_run.event == 'push'");
        Contains(blocks["publish-analyzers"],"github.event.workflow_run.name == 'Analyzer host qualification'","github.event.workflow_run.event == 'push'");
        Contains(blocks["qualify-public-analyzers"],"needs: publish-analyzers");
    }

    public static void Controls(string root)
    {
        var pins = Read(SdlPath(root,"publication-pins.json"));
        var dir = Directory.CreateTempSubdirectory("ranvier-sdl-controls-");
        try
        {
            CandidateControls(dir.FullName,pins);
            ProofControls(dir.FullName,Package(pins));
            PublicationControls(pins,Read(SdlPath(root,"qualification-relay-pins.json")));
            WorkflowControls(root);
            Console.WriteLine("SDL candidate, qualification, relay and publication controls passed");
        }
        finally { dir.Delete(true); }
    }
}
