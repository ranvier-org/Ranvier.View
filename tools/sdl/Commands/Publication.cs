using System.Net;
using System.Text.Json.Nodes;

namespace Ranvier.View.Build.Sdl;

public static partial class Commands
{
    internal const string Repo = "ranvier-org/Ranvier.View.NET";
    internal const string RelayPath = ".github/workflows/sdl-ibus-qualification-relay.yml";
    internal const string WorkflowRef = Repo + "/" + RelayPath + "@refs/heads/main";
    private static JsonObject Api(string root, string resource) =>
        JsonNode.Parse(Capture(root,"gh","api","repos/" + Repo + "/" + resource))!.AsObject();

    internal static void Release(JsonObject release, JsonObject pins)
    {
        Require(Matches(release, new() { ["id"]=pins["draftRelease"]!.DeepClone(), ["draft"]=true,
            ["tag_name"]=Str(pins,"tag"), ["target_commitish"]=Str(pins,"targetCommit") }) &&
            (string?)release["author"]?["login"] == Str(pins,"author"), "Scratch draft identity differs");
        var assets = release["assets"]?.AsArray();
        Require(assets?.Count == 1, "Scratch draft asset set differs");
        var asset = assets![0]!.AsObject();
        Require(Matches(asset, new() { ["id"]=pins["asset"]!.DeepClone(), ["name"]=Str(pins,"assetName"),
            ["size"]=pins["assetBytes"]!.DeepClone(), ["digest"]="sha256:"+Str(pins,"assetSha256"), ["state"]="uploaded" })
            && (string?)asset["uploader"]?["login"] == Str(pins,"uploader"), "Scratch draft asset identity differs");
    }

    public static void Relay(string root, string work)
    {
        var pins = Read(SdlPath(root,"qualification-relay-pins.json"));
        Require((int?)pins["schemaVersion"] == 1 && Str(pins,"assetSha256") == ArchiveSha, "Relay pins differ");
        string? Env(string key) => Environment.GetEnvironmentVariable(key);
        Require(Env("GITHUB_EVENT_NAME") == "workflow_dispatch" && Env("GITHUB_REF") == "refs/heads/main"
            && Env("GITHUB_WORKFLOW_REF") == WorkflowRef, "Relay must be the reviewed main-only manual workflow");
        Release(Api(root, $"releases/{pins["draftRelease"]}"), pins);
        Directory.CreateDirectory(work);
        var archive = Path.Combine(work,Str(pins,"assetName"));
        using (var output = File.Create(archive))
            ProcessOutput(root,"gh",output,"api","-H","Accept: application/octet-stream",$"repos/{Repo}/releases/assets/{pins["asset"]}");
        Require(new FileInfo(archive).Length == (long)pins["assetBytes"]!, "Qualification archive size differs");
        var receipt = Verify(root, archive);
        receipt["relayRun"] = long.Parse(Env("GITHUB_RUN_ID")!);
        receipt["relayHead"] = Env("GITHUB_SHA") ?? throw new InvalidDataException("Missing GITHUB_SHA");
        receipt["relayWorkflow"] = WorkflowRef;
        receipt["draftRelease"] = pins["draftRelease"]!.DeepClone();
        receipt["asset"] = pins["asset"]!.DeepClone();
        Save(Path.Combine(work,"relay-receipt.json"),receipt);
        Console.WriteLine("Relayed verified local qualification; no tests executed");
    }

    internal static void Pins(JsonObject pins, string version)
    {
        Require((int?)pins["schemaVersion"] == 1 && (string?)pins["id"] == Id && (string?)pins["version"] == version,
            "Unexpected publication identity");
        foreach (var key in new[] { "candidateRun","qualificationRun","qualificationArtifact" })
            Require(pins[key] is JsonValue value && value.TryGetValue<long>(out var number) && number > 0,
                "A reviewed run or artifact is required: " + key);
        foreach (var key in new[] { "candidateHead","packageSha256","candidateReceiptSha256","qualificationHead",
            "qualificationArtifactSha256","qualificationReceiptSha256","qualificationArchiveSha256" })
        {
            var size = key.EndsWith("Head",StringComparison.Ordinal) ? 40 : 64;
            Require(pins[key] is JsonValue value && value.TryGetValue<string>(out var pin) && pin.Length == size
                && pin.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "A reviewed exact pin is required: " + key);
        }
    }

    internal static void Workflow(JsonObject run, string head, string path, string label) =>
        Require(Matches(run,new() { ["head_sha"]=head, ["event"]="workflow_dispatch", ["path"]=path,
            ["conclusion"]="success", ["head_branch"]="main" }), label + " workflow identity or result differs");

    internal static void RelayArtifact(JsonObject run, JsonArray artifacts, JsonObject pins)
    {
        Workflow(run,Str(pins,"qualificationHead"),RelayPath,"Qualification relay");
        var selected = artifacts.Where(a => (string?)a?["name"] == "sdl-ibus-local-qualified").ToArray();
        Require(selected.Length == 1 && Matches(selected[0]!.AsObject(),new() { ["id"]=pins["qualificationArtifact"]!.DeepClone(),
            ["digest"]="sha256:"+Str(pins,"qualificationArtifactSha256"), ["expired"]=false }), "Qualification relay artifact differs");
    }

    internal static void Binding(JsonObject relay, JsonObject proof, JsonObject pins, JsonObject candidate) =>
        Require(Matches(relay,proof) && Matches(relay,new() { ["relayRun"]=pins["qualificationRun"]!.DeepClone(),
            ["relayHead"]=Str(pins,"qualificationHead"), ["relayWorkflow"]=WorkflowRef }) &&
            Matches(proof,new() { ["packageSha256"]=Str(pins,"packageSha256"), ["candidateRun"]=pins["candidateRun"]!.DeepClone(),
                ["candidateHead"]=Str(pins,"candidateHead"), ["sdlSha256"]=Str(candidate,"sdlSha256") }),
            "Qualification does not bind the candidate");

    internal static void Absent(HttpClient client, string version)
    {
        var id = Id.ToLowerInvariant();
        using var request = new HttpRequestMessage(HttpMethod.Get,$"https://api.nuget.org/v3-flatcontainer/{id}/{version}/{id}.{version}.nupkg");
        using var response = client.Send(request,HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"NuGet returned HTTP {(int)response.StatusCode}", null, response.StatusCode);
        throw new InvalidDataException("Public version already exists");
    }

    internal static void NewDirectory(string path)
    {
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var empty = parent.CreateSubdirectory(".sdl-" + Guid.NewGuid().ToString("N"));
        try { Directory.Move(empty.FullName,path); }
        catch { empty.Delete(); throw; }
    }

    public static void Publication(string root, string work)
    {
        work = Path.GetFullPath(work);
        var pins = Read(SdlPath(root,"publication-pins.json"));
        var version = Str(pins,"version");
        Pins(pins,version);
        var runs = "actions/runs/";
        Workflow(Api(root,runs+pins["candidateRun"]),Str(pins,"candidateHead"),".github/workflows/sdl-ibus-candidate.yml","Candidate");
        string Download(string key, string name, string directory)
        {
            var path = Path.Combine(work,directory);
            ProcessOutput(root,"gh",null,"run","download",pins[key]!.ToString(),"--repo",Repo,"--name",name,"--dir",path);
            return path;
        }
        var bundle = Download("candidateRun","sdl-ibus-candidate","candidate");
        var package = Path.Combine(bundle,Package(pins));
        var receiptPath = Path.Combine(bundle,"candidate.json");
        Require(Hash(package) == Str(pins,"packageSha256") && Hash(receiptPath) == Str(pins,"candidateReceiptSha256"),
            "Candidate package or receipt differs from reviewed pins");
        var receipt = Read(receiptPath);
        var blobs = SourceBlobs(true);
        Require(Matches(receipt,new() { ["viewSource"]=Str(pins,"candidateHead"), ["sdlRevision"]=Revision,
            ["sourceGitBlobs"]=blobs.DeepClone() }), "Candidate source contract differs");
        VerifySources(root,blobs);
        var canonical = Path.Combine(work,"canonical-source");
        NewDirectory(canonical);
        byte[] Canonical(string name)
        {
            var bytes = Capture(root,"git","show","HEAD:tools/sdl/package/"+name);
            File.WriteAllBytes(Path.Combine(canonical,name),bytes);
            return bytes;
        }
        Require(Matches(receipt,Payload(package,File.ReadAllBytes(Path.Combine(bundle,"libSDL3.so")),
            Canonical(Id+".targets"),Canonical("SDL-LICENSE.txt"),version)), "Candidate payload receipt differs");
        var header = Path.Combine(bundle,"SDL_build_config.h");
        var cache = Path.Combine(bundle,"CMakeCache.txt");
        Config(File.ReadAllLines(header),File.ReadAllLines(cache));
        Require(Hash(header) == Str(receipt,"configSha256") && Hash(cache) == Str(receipt,"cacheSha256"),
            "Candidate generated configuration differs");
        var relayRun = runs + pins["qualificationRun"];
        RelayArtifact(Api(root,relayRun),Api(root,relayRun+"/artifacts")["artifacts"]!.AsArray(),pins);
        var relayed = Download("qualificationRun","sdl-ibus-local-qualified","qualification");
        var proofPath = Path.Combine(relayed,"candidate-mozc-qualification.zip");
        var relayReceipt = Path.Combine(relayed,"relay-receipt.json");
        Require(Hash(proofPath) == Str(pins,"qualificationArchiveSha256") && Hash(relayReceipt) == Str(pins,"qualificationReceiptSha256"),
            "Qualification proof or relay receipt differs");
        var proof = Verify(root,proofPath);
        Binding(Read(relayReceipt),proof,pins,receipt);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        Absent(client,version);
        var export = Path.Combine(work,"export");
        NewDirectory(export);
        File.Copy(package,Path.Combine(export,Package(pins)));
        var verification = new JsonObject();
        foreach (var key in new[] { "candidateRun","candidateHead","packageSha256","candidateReceiptSha256","qualificationRun",
            "qualificationHead","qualificationArchiveSha256","qualificationReceiptSha256" })
            verification[key] = pins[key]!.DeepClone();
        verification["qualificationProofKind"] = Str(proof,"proofKind");
        verification["testsExecutedByRelay"] = false;
        Save(Path.Combine(work,"verification.json"),verification);
        Console.WriteLine("Verified unchanged SDL candidate before authentication");
    }
}
