using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ranvier.View.Build.Sdl;

public static partial class Commands
{
    internal const string Id = "Ranvier.View.WebCore.Sdl.Ibus";
    internal const string Revision = "ea7a2dabfd1ab6b0a5720568ffd207f5825e47f1";
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string SdlPath(string root, string path) => Path.Combine(root, "tools/sdl", path);
    internal static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    internal static string Str(JsonObject obj, string key) => (string)obj[key]!;
    internal static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string Hash(string path) => Sha(File.ReadAllBytes(path));
    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    internal static string Package(JsonObject pins) => $"{pins["id"]}.{pins["version"]}.nupkg";
    internal static string Render(JsonObject data)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new() { Indented = true }))
            data.WriteTo(writer);
        return Utf8.GetString(stream.ToArray());
    }

    internal static void Save(string path, JsonObject data) => File.WriteAllText(path, Render(data) + "\n");
    internal static void ProcessOutput(string cwd, string exe, Stream? destination, params string[] args)
    {
        var info = new ProcessStartInfo(exe) {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = destination != null
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        if (destination != null) process.StandardOutput.BaseStream.CopyTo(destination);
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException($"{exe} {string.Join(" ", args)} exited {process.ExitCode}");
    }

    internal static byte[] Capture(string cwd, string exe, params string[] args)
    {
        using var stream = new MemoryStream();
        ProcessOutput(cwd, exe, stream, args);
        return stream.ToArray();
    }

    internal static string Git(string cwd, params string[] args) => Utf8.GetString(Capture(cwd, "git", args)).TrimEnd();
    internal static byte[] Bytes(ZipArchive archive, string name)
    {
        using var stream = archive.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    internal static void Unique(ZipArchive archive, string message) =>
        Require(archive.Entries.Select(e => e.FullName).Distinct().Count() == archive.Entries.Count, message);
}
