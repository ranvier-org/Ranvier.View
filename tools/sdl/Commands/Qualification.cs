using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace Ranvier.View.Build.Sdl;

public static partial class Commands
{
    internal const string ArchiveSha = "3dedd15d84b545ac2126f753121c202f7b681f0a34cfc3dbd0ca23dbb1497960";
    internal const string PackageSha = "7923c9f66b6a0e65991e44ac353ec61cb39f03139e0adc69f79b6e5059d41de6";
    internal const string SdlSha = "107928bd9421b71a2d5560a11b891c448f791a2ca6dd3a92144ec8dea2715482";
    internal const string HostSha = "b5e96388c503c78096f1ad1172dda44aa0cc7817000f5524ca30af752bd15059";
    internal const string LauncherSha = "ce685e74e03abb6102db38cf156fc3a50dd83f29dbbc825cce332398ce440f89";
    internal const long Run = 41679434452;
    internal const string Head = "7dab7468a042a7a809270b808e29f4683a02dff8";
    internal static JsonArray Cases() => new("normal-commit","normal-cancel","traced-commit","traced-cancel");
    internal static bool Matches(JsonObject data, JsonObject expected) =>
        expected.All(kv => data.ContainsKey(kv.Key) && JsonNode.DeepEquals(data[kv.Key], kv.Value));

    internal static JsonObject Proof(string path, string filename, string archiveSha, string packageSha, string launcherSha)
    {
        Require(Hash(path) == archiveSha, "Qualification archive differs from independently reviewed bytes");
        using var zip = ZipFile.OpenRead(path);
        Unique(zip, "Duplicate qualification members");
        var manifest = JsonNode.Parse(Bytes(zip,"manifest.json"))!.AsObject();
        Require((string?)manifest["candidatePackageSha256"] == packageSha && (string?)manifest["sdlSha256"] == SdlSha,
            "Qualification candidate identity differs");
        Require(JsonNode.DeepEquals(manifest["cases"], Cases()), "Qualification cases differ");
        var rows = manifest["files"]!.AsArray();
        Require(rows.Count == 67 && zip.Entries.Select(e => e.FullName).ToHashSet().SetEquals(
            rows.Select(r => (string)r!["member"]!).Append("manifest.json")), "Qualification member set differs");
        var sources = new Dictionary<string,string>();
        foreach (var item in rows)
        {
            var row = item!.AsObject();
            var member = Str(row,"member");
            Require(sources.TryAdd(Str(row,"source").Replace('\\','/'),member) && Sha(Bytes(zip, member)) == Str(row,"sha256"),
                "Qualification member changed or source duplicated");
        }
        byte[] FileBytes(string source) => Bytes(zip,sources[source]);
        JsonObject Json(string source) => JsonNode.Parse(FileBytes(source))!.AsObject();
        Require(Sha(FileBytes("ci-candidate/" + filename)) == packageSha, "Qualified package differs");
        var producer = Json("candidate-download.json");
        Require(Matches(producer, new() { ["run"]=Run, ["head"]=Head, ["packageSha256"]=packageSha, ["binarySha256"]=SdlSha }),
            "Qualification producer identity differs");
        const string candidate = "ci-candidate/candidate.json";
        Require(Sha(FileBytes(candidate)) == (string?)producer["candidateReceiptSha256"] &&
            Matches(Json(candidate), new() { ["viewSource"]=Head, ["packageSha256"]=packageSha, ["sdlSha256"]=SdlSha }),
            "Qualification candidate receipt differs");
        Require(Sha(FileBytes("launcher.py")) == launcherSha, "Qualified launcher differs");
        foreach (var mode in new[] { "normal","traced" })
        foreach (var action in new[] { "commit","cancel" })
        {
            var prefix = $"consumer-{mode}-{action}";
            var log = FileBytes(prefix + ".log");
            var markers = new[] { "MOZC_POPUP_IDENTIFIED","MOZC_POPUP_PIXELS before","MOZC_POPUP_PIXELS after","MOZC_SELECTION_VISIBLE",
                "SCROLL_CLICK","SCROLLED_CARET_MATCH","SURROUNDING_AVAILABLE true","SURROUNDING_AVAILABLE false",
                action == "commit" ? "MOZC_SELECTED_COMMIT" : "MOZC_CANCELLATION_RESTORED" };
            Require(markers.All(Utf8.GetString(log).Contains), "Missing real Mozc evidence: " + prefix);
            var receipt = Json(prefix + "-receipt.json");
            Require(Matches(receipt, new() { ["mode"]="consumer-"+mode, ["case"]=action, ["exit"]=0,
                ["stageUnchanged"]=true, ["reapedAfterLauncher"]=new JsonArray() }), "Qualification outcome differs: " + prefix);
            Require(Matches(receipt, new() { ["hostSha256"]=HostSha, ["sdlSha256"]=SdlSha,
                ["launcherSha256"]=launcherSha, ["logSha256"]=Sha(log) }), "Qualification runtime identity differs: " + prefix);
            var session = $"final-sessions/{mode}-{action}/";
            var monitor = Encoding.UTF8.GetString(FileBytes(session + "monitor.log"));
            Require(monitor.Contains("member=SetSurroundingText") && !monitor.Contains("private-secret-171") &&
                (action != "commit" || monitor.Contains("member=CommitText")), "Surrounding, privacy or commit evidence differs: " + prefix);
            var before = FileBytes(session + "candidate-before.ppm");
            var after = FileBytes(session + "candidate-after.ppm");
            Require(before.AsSpan().StartsWith("P6\n"u8) && after.AsSpan().StartsWith("P6\n"u8) && !before.SequenceEqual(after),
                "Candidate popup pixel evidence differs: " + prefix);
            foreach (var kind in new[] { "host","sdl" })
                Require(Utf8.GetString(FileBytes(session + kind + "-maps.log")).Contains($"consumer-{mode}/bin/Release/net10.0/linux-x64/"),
                    "Runtime mapped path differs: " + prefix);
        }
        return new() { ["proofKind"]="local-qualified-relayed", ["testsExecutedByRelay"]=false, ["qualificationArchiveSha256"]=archiveSha,
            ["candidateRun"]=Run, ["candidateHead"]=Head, ["packageSha256"]=packageSha, ["sdlSha256"]=SdlSha,
            ["hostSha256"]=HostSha, ["cases"]=Cases(), ["scope"]="locally executed Mozc evidence; relay does not execute tests or authenticate source provenance" };
    }

    internal static JsonObject Verify(string root, string archive) =>
        Proof(archive, Package(Read(SdlPath(root,"publication-pins.json"))), ArchiveSha, PackageSha, LauncherSha);
    public static void Qualification(string root, string archive) => Console.WriteLine(Render(Verify(root,archive)));
}
