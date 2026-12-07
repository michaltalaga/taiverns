using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.StableDiffusionCpp;

/// <summary>
/// Loads a build of stable-diffusion.cpp from its folder, wherever that is, by absolute path, asks it what it is (the commit
/// it was built from, and the devices it can run on), and binds the functions the plugin calls (<see cref="Native"/>).
/// <list type="bullet">
/// <item>ggml, the library under it, finds its backends (CUDA's, Vulkan's, the CPU's) beside the executable or in the current
/// directory unless it is told where; the folder is named to it first, so the engine needn't sit beside the worker.</item>
/// <item>On Windows, a backend's own libraries (NVIDIA's CUDA runtime beside CUDA's backend) are found beside the
/// executable, in the system's folders or on the PATH, not beside the backend: those in the folder are loaded first, by
/// path, so that the backend finds them loaded. On Linux the libraries find each other by themselves ($ORIGIN).</item>
/// <item>ggml's and the engine's messages go to the peon's log, warnings and errors only: the rest would fill its console.
/// The engine's errors during a pass are kept for its failure (<see cref="FirstError"/>), and its reads of a model's file
/// are counted (<see cref="DiskReads"/>).</item>
/// <item>The engine draws its own text progress bars on the console unless it has a step callback: it gets one that does
/// nothing, and progress comes from each context's generation events instead.</item>
/// </list>
/// </summary>
internal static unsafe class StableDiffusionCppEngine
{
    /// <summary>The functions of the library the plugin calls. A build that lacks one isn't the release it was written for.</summary>
    public static IReadOnlyList<string> Functions { get; } = ["sd_commit", "sd_version", "sd_list_devices", "sd_get_system_info", "sd_set_log_callback", .. Native.Functions];

    private static readonly Lock gate = new();
    private static readonly Lock passGate = new();
    private static (string Folder, LoadedEngine Engine)? loaded;
    private static Action<string>? log;
    private static string? firstError;
    private static DiskReads? reads;

    public static string Library => OperatingSystem.IsWindows() ? "stable-diffusion.dll" : OperatingSystem.IsMacOS() ? "libstable-diffusion.dylib" : "libstable-diffusion.so";

    private static string Ggml => OperatingSystem.IsWindows() ? "ggml.dll" : "libggml.so";

    private static string GgmlBase => OperatingSystem.IsWindows() ? "ggml-base.dll" : "libggml-base.so";

    /// <summary>Whether an engine is loaded in this process, so that the plugin can make contexts.</summary>
    public static bool IsLoaded
    {
        get { lock (gate) return loaded is not null; }
    }

    /// <summary>Says a line in the peon's log.</summary>
    public static void Log(string line) => log?.Invoke(line);

    /// <summary>A pass begins: the engine's errors are kept from now, and its reads of a model's file go to <paramref name="counting"/>.</summary>
    public static void BeginPass(DiskReads counting)
    {
        lock (passGate)
        {
            firstError = null;
            reads = counting;
        }
    }

    /// <summary>The first error the engine logged since the pass began, often the real cause of its failure; null for none.</summary>
    public static string? FirstError()
    {
        lock (passGate) return firstError;
    }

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
            Native.Bind(engine);
            Native.sd_set_progress_callback(&OnStep, null);
            var commit = Native.Text(((delegate* unmanaged[Cdecl]<byte*>)NativeLibrary.GetExport(engine, "sd_commit"))());
            var version = Native.Text(((delegate* unmanaged[Cdecl]<byte*>)NativeLibrary.GetExport(engine, "sd_version"))());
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

    private static string? Known(string? text) => string.IsNullOrWhiteSpace(text) || text == "unknown" ? null : text.Trim();

    // ggml's levels: none, debug, info, warn, error, and the rest of the line before.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnGgmlLog(int level, byte* text, void* data)
    {
        try
        {
            if (level is 3 or 4 && Native.Text(text)?.Trim() is { Length: > 0 } line) log?.Invoke($"stable-diffusion.cpp: {line}");
        }
        catch { /* ggml calls this from native code: nothing may escape */ }
    }

    // The engine's levels: debug, verbose, info, warn, error. Its lines end with " --- source.cpp:123", which the log leaves out.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEngineLog(int level, byte* text, void* data)
    {
        try
        {
            if (level < 2 || Native.Text(text)?.Trim() is not { Length: > 0 } line) return;
            line = line.Split(" --- ")[0];
            lock (passGate)
            {
                if (DiskReads.IsRead(line)) reads?.Read();
                if (level == 4) firstError ??= line;
            }
            if (level is 3 or 4) log?.Invoke($"stable-diffusion.cpp: {line}");
        }
        catch { /* the engine calls this from native code: nothing may escape */ }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStep(int step, int steps, float seconds, void* data) { }
}
