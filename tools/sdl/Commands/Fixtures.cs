using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Ranvier.View.Build.Sdl;

public static partial class Commands
{
    private static void Entry(ZipArchive zip, string name, byte[] bytes)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(bytes);
    }

    private static void CandidateControls(string work, JsonObject pins)
    {
        Config(Headers,Options);
        foreach (var h in Headers) Reject("SDL X11, XTest, Wayland, libdecor, D-Bus or IBus configuration is not enabled", () => Config(Headers.Where(x => x != h).ToArray(),Options));
        foreach (var o in Options) Reject("SDL X11, XTest, Wayland, libdecor, D-Bus or IBus configuration is not enabled", () => Config(Headers,Options.Select(x => x == o ? x.Replace("ON","OFF") : x).ToArray()));
        var elf = new byte[64];
        new byte[] { 127,69,76,70,2,1 }.CopyTo(elf,0);
        elf[18] = 62;
        var package = Path.Combine(work,Package(pins));
        var version = Str(pins,"version");
        var targets = "targets"u8.ToArray();
        var license = "license"u8.ToArray();
        foreach (var wrong in new[] { "", "binary","extra","version","duplicate" })
        {
            using (var zip = ZipFile.Open(package,ZipArchiveMode.Create))
            {
                Entry(zip,Id+".nuspec", Utf8.GetBytes($"<id>{Id}</id><version>{version}{(wrong == "version" ? ".other" : "")}</version>"));
                Entry(zip,"tools/linux-x64/libSDL3.so",wrong == "binary" ? "wrong"u8.ToArray() : elf);
                Entry(zip,"buildTransitive/"+Id+".targets",targets);
                Entry(zip,"licenses/SDL-LICENSE.txt",license);
                Entry(zip,"_rels/.rels",[]);
                Entry(zip,"[Content_Types].xml",[]);
                Entry(zip,"package/services/metadata/core-properties/test.psmdcp",[]);
                if (wrong == "extra") Entry(zip,"runtimes/linux-x64/native/libRanvierWebCoreHost.so",[]);
                if (wrong == "duplicate") Entry(zip,"_rels/.rels",[]);
            }
            if (wrong.Length == 0)
                Require(Str(Payload(package,elf,targets,license,version),"sdlSha256") == Sha(elf), "SDL receipt differs");
            else Reject(wrong switch {
                "extra" => "Unexpected package member set",
                "version" => "Unexpected package identity",
                "duplicate" => "Duplicate package members",
                "binary" => "Package payload differs: tools/linux-x64/libSDL3.so",
                _ => throw new ArgumentOutOfRangeException(nameof(wrong))
            }, () => Payload(package,elf,targets,license,version));
            File.Delete(package);
        }
    }

    private static void ProofControls(string work, string package)
    {
        var pkg = "candidate"u8.ToArray();
        var launcher = "launcher"u8.ToArray();
        var pkgHash = Sha(pkg);
        var launcherHash = Sha(launcher);
        var path = Path.Combine(work,"proof.zip");
        foreach (var wrong in new[] { "", "popup","exit","head","duplicate-source","duplicate-member","privacy","pixels","maps" })
        {
            var files = new Dictionary<string,byte[]> { ["ci-candidate/"+package]=pkg, ["launcher.py"]=launcher };
            void Json(string name, JsonObject data) => files[name] = Utf8.GetBytes(Render(data));
            Json("ci-candidate/candidate.json",new() { ["viewSource"]=Head, ["packageSha256"]=pkgHash, ["sdlSha256"]=SdlSha });
            Json("candidate-download.json",new() { ["head"]=wrong == "head" ? "wrong" : Head, ["run"]=Run,
                ["packageSha256"]=pkgHash, ["binarySha256"]=SdlSha, ["candidateReceiptSha256"]=Sha(files["ci-candidate/candidate.json"]) });
            foreach (var mode in new[] { "normal","traced" })
            foreach (var action in new[] { "commit","cancel" })
            {
                var prefix = $"consumer-{mode}-{action}";
                var log = Utf8.GetBytes((wrong == "popup" ? "" : "MOZC_POPUP_IDENTIFIED\n") +
                    "MOZC_POPUP_PIXELS before\nMOZC_POPUP_PIXELS after\nMOZC_SELECTION_VISIBLE\nSCROLL_CLICK\nSCROLLED_CARET_MATCH\n" +
                    "SURROUNDING_AVAILABLE true\nSURROUNDING_AVAILABLE false\n" + (action == "commit" ? "MOZC_SELECTED_COMMIT" : "MOZC_CANCELLATION_RESTORED"));
                files[prefix+".log"] = log;
                Json(prefix+"-receipt.json",new() { ["mode"]="consumer-"+mode, ["case"]=action, ["exit"]=wrong=="exit" ? 1 : 0,
                    ["stageUnchanged"]=true, ["reapedAfterLauncher"]=new JsonArray(), ["hostSha256"]=HostSha,
                    ["sdlSha256"]=SdlSha, ["launcherSha256"]=launcherHash, ["logSha256"]=Sha(log) });
                var session = $"final-sessions/{mode}-{action}/";
                files[session+"monitor.log"] = Utf8.GetBytes("member=SetSurroundingText member=CommitText" + (wrong=="privacy" ? " private-secret-171" : ""));
                files[session+"candidate-before.ppm"] = "P6\nbefore"u8.ToArray();
                files[session+"candidate-after.ppm"] = wrong=="pixels" ? "P6\nbefore"u8.ToArray() : "P6\nafter"u8.ToArray();
                foreach (var kind in new[] { "host","sdl" })
                    files[session+kind+"-maps.log"] = Utf8.GetBytes(wrong=="maps" ? "wrong" : $"consumer-{mode}/bin/Release/net10.0/linux-x64/");
            }
            while (files.Count < 67) files["filler/"+files.Count] = [];
            using (var zip = ZipFile.Open(path,ZipArchiveMode.Create))
            {
                var rows = new JsonArray();
                foreach (var (source,bytes) in files)
                {
                    var name = $"{rows.Count:D3}-data";
                    Entry(zip,name,bytes);
                    rows.Add((JsonNode)new JsonObject { ["source"]=source, ["member"]=name, ["sha256"]=Sha(bytes) });
                }
                if (wrong=="duplicate-source") rows[^1]!["source"] = rows[0]!["source"]!.DeepClone();
                if (wrong=="duplicate-member") Entry(zip,"000-data",[]);
                JsonObject manifest = new() { ["files"]=rows, ["candidatePackageSha256"]=pkgHash, ["sdlSha256"]=SdlSha, ["cases"]=Cases() };
                Entry(zip,"manifest.json",Utf8.GetBytes(Render(manifest)));
            }
            JsonObject Check() => Proof(path,package,Hash(path),pkgHash,launcherHash);
            if (wrong.Length == 0) Require((bool?)Check()["testsExecutedByRelay"] == false, "Relay execution scope differs");
            else Reject(wrong switch {
                "popup" => "Missing real Mozc evidence: consumer-normal-commit",
                "exit" => "Qualification outcome differs: consumer-normal-commit",
                "head" => "Qualification producer identity differs",
                "duplicate-source" => "Qualification member changed or source duplicated",
                "duplicate-member" => "Duplicate qualification members",
                "privacy" => "Surrounding, privacy or commit evidence differs: consumer-normal-commit",
                "pixels" => "Candidate popup pixel evidence differs: consumer-normal-commit",
                "maps" => "Runtime mapped path differs: consumer-normal-commit",
                _ => throw new ArgumentOutOfRangeException(nameof(wrong))
            }, () => Check());
            File.Delete(path);
        }
    }
}
