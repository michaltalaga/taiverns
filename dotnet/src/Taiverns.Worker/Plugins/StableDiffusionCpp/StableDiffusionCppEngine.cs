using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.StableDiffusionCpp;

/// <summary>
/// Loads a build of stable-diffusion.cpp from its folder, wherever that is, by absolute path, and asks it what it is: the
/// commit it was built from, and the devices it can run on.
/// <list type="bullet">
/// <item>ggml, the library under it, finds its backends (CUDA's, Vulkan's, the CPU's) beside the executable or in the current
/// directory unless it is told where; the folder is named to it first, so the engine needn't sit beside the worker.</item>
/// <item>On Windows, a backend's own libraries (NVIDIA's CUDA runtime beside CUDA's backend) are found beside the
/// executable, in the system's folders or on the PATH, not beside the backend: those in the folder are loaded first, by
/// path, so that the backend finds them loaded. On Linux the libraries find each other by themselves ($ORIGIN).</item>
/// <item>ggml's and the engine's messages go to the peon's log, warnings and errors only: the rest would fill its console.</item>
/// </list>
/// </summary>
internal static unsafe class StableDiffusionCppEngine
{
    /// <summary>The functions of the library the plugin calls. A build that lacks one isn't the release it was written for.</summary>
    public static IReadOnlyList<string> Functions { get; } = ["sd_commit", "sd_version", "sd_list_devices", "sd_get_system_info", "sd_set_log_callback"];

    private static readonly Lock gate = new();
    private static (string Folder, LoadedEngine Engine)? loaded;
    private static Action<string>? log;

    public static string Library => OperatingSystem.IsWindows() ? "stable-diffusion.dll" : OperatingSystem.IsMacOS() ? "libstable-diffusion.dylib" : "libstable-diffusion.so";

    private static string Ggml => OperatingSystem.IsWindows() ? "ggml.dll" : "libggml.so";

    private static string GgmlBase => OperatingSystem.IsWindows() ? "ggml-base.dll" : "libggml-base.so";

    public static LoadedEngine Load(DirectoryInfo folder, Action<string> logTo)
    {
        lock (gate)
        {
            if (loaded is { } before)
            {
                if (before.Folder == folder.FullName) return before.Engine;
                throw new EngineException($"stable-diffusion.cpp is already loaded from {before.Folder}: one process loads one build.");
            }
            log = logTo;
            var library = Path.Combine(folder.FullName, Library);
            if (!File.Exists(library)) throw new EngineException($"There is no {Library} in {folder.FullName}.");

            if (OperatingSystem.IsWindows())
                foreach (var dll in folder.EnumerateFiles("*.dll").Where(file => !file.Name.StartsWith("ggml", StringComparison.OrdinalIgnoreCase) && file.Name != Library))
                    NativeLibrary.TryLoad(dll.FullName, out _);
            var ggmlBase = TryLoad(Path.Combine(folder.FullName, GgmlBase));
            var ggml = TryLoad(Path.Combine(folder.FullName, Ggml));
            var engine = LoadLibrary(library);
            // A build with ggml inside it, as macOS's is, has its backends inside it too.
            if ((Export(ggmlBase, "ggml_log_set") ?? Export(engine, "ggml_log_set")) is { } setLog) ((delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, byte*, void*, void>, void*, void>)setLog)(&OnGgmlLog, null);
            if (Export(ggml, "ggml_backend_load_all_from_path") is { } loadAll)
            {
                var path = Encoding.UTF8.GetBytes(folder.FullName + "\0");
                fixed (byte* from = path) ((delegate* unmanaged[Cdecl]<byte*, void>)loadAll)(from);
            }

            var missing = Functions.Where(name => !NativeLibrary.TryGetExport(engine, name, out _)).ToList();
            if (missing.Count > 0) throw new EngineException($"{library} lacks {string.Join(", ", missing)}, which the plugin calls: it isn't a build of the release the plugin was written for, {StableDiffusionCppPlugin.PinnedRelease.Tag}, nor one like it.");
            ((delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, byte*, void*, void>, void*, void>)NativeLibrary.GetExport(engine, "sd_set_log_callback"))(&OnEngineLog, null);
            var commit = Text(((delegate* unmanaged[Cdecl]<byte*>)NativeLibrary.GetExport(engine, "sd_commit"))());
            var version = Text(((delegate* unmanaged[Cdecl]<byte*>)NativeLibrary.GetExport(engine, "sd_version"))());
            var result = new LoadedEngine(Known(commit), Known(version), Devices(engine));
            loaded = (folder.FullName, result);
            return result;
        }
    }

    /// <summary>The devices the engine lists, one "name&lt;TAB&gt;description" a line.</summary>
    private static List<EngineDevice> Devices(nint engine)
    {
        var list = (delegate* unmanaged[Cdecl]<byte*, nuint, nuint>)NativeLibrary.GetExport(engine, "sd_list_devices");
        var size = list(null, 0);
        var buffer = new byte[size + 1];
        fixed (byte* into = buffer) list(into, (nuint)buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, (int)size)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t', 2))
            .Select(parts => new EngineDevice(parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : ""))
            .ToList();
    }

    private static nint LoadLibrary(string path)
    {
        try { return NativeLibrary.Load(path); }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException)
        {
            // A Linux build made on a newer system than this one asks for a newer C library than it has.
            var hint = error.Message.Contains("GLIBC_", StringComparison.Ordinal) ? " This build needs a newer C library (glibc) than this system has: give a build of your own with --engine." : "";
            throw new EngineException($"{path} didn't load: {error.Message.Trim()}{hint}");
        }
    }

    private static nint TryLoad(string path) => File.Exists(path) && NativeLibrary.TryLoad(path, out var handle) ? handle : 0;

    private static nint? Export(nint library, string name) => library != 0 && NativeLibrary.TryGetExport(library, name, out var function) ? function : null;

    private static string? Text(byte* text) => text is null ? null : Marshal.PtrToStringUTF8((nint)text);

    private static string? Known(string? text) => string.IsNullOrWhiteSpace(text) || text == "unknown" ? null : text.Trim();

    // ggml's levels: none, debug, info, warn, error, and the rest of the line before; the engine's: debug, verbose, info, warn, error.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnGgmlLog(int level, byte* text, void* data)
    {
        if (level is 3 or 4) Say(text);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEngineLog(int level, byte* text, void* data)
    {
        if (level is 3 or 4) Say(text);
    }

    private static void Say(byte* text)
    {
        if (Text(text)?.Trim() is { Length: > 0 } line) log?.Invoke($"stable-diffusion.cpp: {line}");
    }
}
