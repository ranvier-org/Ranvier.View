using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Ranvier.View.Build.Sdl;

public static partial class Commands
{
    internal static JsonObject SourceBlobs(bool historical)
    {
        var blobs = new JsonObject { ["tools/sdl/ibus-surrounding.patch"] = "4d8abcac20792f8e548de4523e30433ac3691969" };
        if (historical)
            blobs["tools/sdl/build-linux.sh"] = "959f2b165834584dfe75b1c32e5a3960f2dc2c09";
        else
        {
            blobs["Build/SdlTools.fs"] = "ac3bf12960e7e271d0c8e70f04ac5420df24f5ed";
            blobs["tools/sdl/Commands/Sdl.Commands.csproj"] = "3f9c7cf6ec87adf7cc319d86e3aeda5cdc1f99c7";
            blobs["tools/sdl/Commands/Linux.cs"] = "329d6bcf79e52d947725adb46e0c4e4a61f2c44a";
            blobs["tools/sdl/Commands/Sdl.cs"] = "b160749b4f49960d527135cc4b42e7ffeeb5c1d1";
        }
        blobs[$"tools/sdl/package/{Id}.csproj"] = "9471e2d7f624a4b4d3ce971883eec3655d8dcfa5";
        blobs[$"tools/sdl/package/{Id}.targets"] = "912c3059c9eb84b78d4eac4f43c1197891d52565";
        blobs["tools/sdl/package/SDL-LICENSE.txt"] = "e9adee4484511b4b1730461679fed21d9b13d88e";
        return blobs;
    }

    internal static void VerifySources(string root, JsonObject blobs)
    {
        foreach (var (name, expected) in blobs)
        {
            var path = name == "tools/sdl/build-linux.sh" ? "tools/sdl/provenance/build-linux.sh.txt" : name;
            Require(Git(root, "hash-object", path) == (string?)expected, "SDL source input differs: " + name);
        }
    }

    internal static JsonObject Payload(string package, byte[] binary, byte[] targets, byte[] license, string version)
    {
        Require(binary.Length >= 20 && binary.AsSpan(0, 6).SequenceEqual(new byte[] {127,69,76,70,2,1})
            && binary[18] == 62 && binary[19] == 0, "The SDL payload is not little-endian ELF64 x86-64");
        using var archive = ZipFile.OpenRead(package);
        Unique(archive, "Duplicate package members");
        var names = archive.Entries.Select(e => e.FullName).ToHashSet();
        var metadata = names.Where(n => n.StartsWith("package/services/metadata/core-properties/", StringComparison.Ordinal)
            && n.EndsWith(".psmdcp", StringComparison.Ordinal)).ToArray();
        const string so = "tools/linux-x64/libSDL3.so", bridge = "buildTransitive/" + Id + ".targets", lic = "licenses/SDL-LICENSE.txt";
        Require(metadata.Length == 1 && names.SetEquals([so, bridge, lic, "_rels/.rels", Id + ".nuspec", "[Content_Types].xml", metadata[0]]),
            "Unexpected package member set");
        foreach (var (name, bytes) in new[] { (so,binary), (bridge,targets), (lic,license) })
            Require(Bytes(archive,name).SequenceEqual(bytes), "Package payload differs: " + name);
        var nuspec = Utf8.GetString(Bytes(archive, Id + ".nuspec"));
        Require(nuspec.Contains($"<id>{Id}</id>") && nuspec.Contains($"<version>{version}</version>"), "Unexpected package identity");
        return new() { ["packageSha256"] = Hash(package), ["sdlSha256"] = Sha(binary),
            ["targetsSha256"] = Sha(targets), ["licenseSha256"] = Sha(license) };
    }

    public static void Candidate(string root, string package, string binary, string output)
    {
        var pins = Read(SdlPath(root,"publication-pins.json"));
        Require(Path.GetFileName(package) == Package(pins), "Unexpected package filename");
        Require(Git(root, "status", "--porcelain", "--untracked-files=all", "--", "tools/sdl", "Build/SdlTools.fs").Length == 0,
            "SDL source tree must be clean");
        var blobs = SourceBlobs(false);
        VerifySources(root, blobs);
        var dir = Path.GetDirectoryName(Path.GetFullPath(binary))!;
        var header = Path.Combine(dir, "SDL_build_config.h");
        var cache = Path.Combine(dir, "CMakeCache.txt");
        Config(File.ReadAllLines(header), File.ReadAllLines(cache));
        var license = File.ReadAllBytes(SdlPath(root, "package/SDL-LICENSE.txt"));
        Require(File.ReadAllBytes(Path.Combine(dir, "SDL-LICENSE.txt")).SequenceEqual(license),
            "Packaged license differs from upstream SDL license");
        var result = Payload(package, File.ReadAllBytes(binary), File.ReadAllBytes(SdlPath(root, $"package/{Id}.targets")), license, Str(pins,"version"));
        result["id"] = Id;
        result["version"] = Str(pins,"version");
        result["sdlRevision"] = Revision;
        result["sourceGitBlobs"] = blobs;
        result["configSha256"] = Hash(header);
        result["cacheSha256"] = Hash(cache);
        result["viewSource"] = Git(root, "rev-parse", "HEAD");
        result["scope"] = "SDL-only candidate; real input-method qualification and publication are separate";
        Save(output, result);
        Console.WriteLine(Render(result));
    }
}
