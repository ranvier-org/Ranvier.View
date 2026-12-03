using System.Runtime.InteropServices;

namespace Ranvier.View.Build.Sdl;

public static partial class Commands
{
    internal static readonly string[] Headers = [
        "#define SDL_VIDEO_DRIVER_X11 1", "#define SDL_VIDEO_DRIVER_X11_XTEST 1",
        "#define SDL_VIDEO_DRIVER_WAYLAND 1", "#define HAVE_LIBDECOR_H 1",
        "#define HAVE_DBUS_DBUS_H 1", "#define HAVE_IBUS_IBUS_H 1"
    ];
    internal static readonly string[] Options = ["SDL_DBUS:BOOL=ON", "SDL_IBUS:BOOL=ON", "SDL_WAYLAND:BOOL=ON", "SDL_X11_XTEST:BOOL=ON"];

    internal static void Config(string[] header, string[] cache, bool prefix = false) =>
        Require(Headers.All(h => prefix ? header.Any(line => line.StartsWith(h, StringComparison.Ordinal)) : header.Contains(h))
            && Options.All(cache.Contains), "SDL X11, XTest, Wayland, libdecor, D-Bus or IBus configuration is not enabled");

    public static void BuildLinux(string root, string checkout, string output)
    {
        checkout = Path.GetFullPath(checkout);
        Directory.CreateDirectory(output);
        Require(Git(checkout, "rev-parse", "HEAD") == Revision, $"SDL checkout must be at {Revision}");
        var work = Directory.CreateTempSubdirectory("ranvier-sdl-ibus-");
        try
        {
            var source = work.CreateSubdirectory("source").FullName;
            var build = Path.Combine(work.FullName, "build");
            var archive = Path.Combine(work.FullName, "source.tar");
            ProcessOutput(checkout, "git", null, "archive", "--format=tar", "--output", archive, Revision);
            ProcessOutput(source, "tar", null, "-xf", archive);
            var patch = Path.GetFullPath(SdlPath(root, "ibus-surrounding.patch"));
            ProcessOutput(source, "git", null, "apply", "--check", patch);
            ProcessOutput(source, "git", null, "apply", patch);
            ProcessOutput(source, "cmake", null, "-S", source, "-B", build, "-DCMAKE_BUILD_TYPE=Release",
                "-DSDL_SHARED=ON", "-DSDL_STATIC=OFF", "-DSDL_DBUS=ON", "-DSDL_IBUS=ON", "-DSDL_X11=ON",
                "-DSDL_X11_XSCRNSAVER=OFF", "-DSDL_WAYLAND=ON", "-DSDL_TEST_LIBRARY=OFF");
            ProcessOutput(source, "cmake", null, "--build", build, "--parallel", "1");
            var binary = Path.Combine(build, "libSDL3.so");
            var exports = Utf8.GetString(Capture(source, "nm", "-D", "--defined-only", binary));
            foreach (var symbol in new[] { "SDL_Ranvier_SetIbusSurrounding", "SDL_Ranvier_GetIbusDeleteEventType" })
                Require(exports.Contains(symbol), "Missing SDL export: " + symbol);
            var header = Path.Combine(build, "include-config-release/build_config/SDL_build_config.h");
            var cache = Path.Combine(build, "CMakeCache.txt");
            Config(File.ReadAllLines(header), File.ReadAllLines(cache), prefix: true);
            foreach (var file in new[] { header, cache, binary })
                File.Copy(file, Path.Combine(output, Path.GetFileName(file)), true);
            File.Copy(Path.Combine(source, "LICENSE.txt"), Path.Combine(output, "SDL-LICENSE.txt"), true);
            var result = Path.GetFullPath(Path.Combine(output, "libSDL3.so"));
            Console.WriteLine($"{Hash(result)}  {result}");
        }
        finally { work.Delete(true); }
    }

    private static int[] Descriptors() => Directory.EnumerateFiles("/proc/self/fd")
        .Where(path => new FileInfo(path).LinkTarget == "anon_inode:inotify")
        .Select(path => int.Parse(Path.GetFileName(path))).Order().ToArray();

    public static unsafe void Lifecycle(string library)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("SDL inotify requires Linux");
        var handle = NativeLibrary.Load(library);
        try
        {
            var init = (delegate* unmanaged[Cdecl]<uint, byte>)NativeLibrary.GetExport(handle, "SDL_Init");
            var quit = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(handle, "SDL_Quit");
            var baseline = Descriptors();
            static string List(int[] fds) => "[" + string.Join(", ", fds) + "]";
            for (var cycle = 0; cycle < 2; cycle++)
            {
                Require(init(0x20) != 0, "SDL_Init failed");
                var during = Descriptors();
                quit();
                var after = Descriptors();
                Console.WriteLine($"INOTIFY {cycle} {List(baseline)} {List(during)} {List(after)}");
                Require(after.SequenceEqual(baseline), "SDL left an IBus inotify descriptor open after quit");
            }
        }
        finally { NativeLibrary.Free(handle); }
    }
}
