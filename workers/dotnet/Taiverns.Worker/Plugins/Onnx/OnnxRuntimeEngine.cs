using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>Which of ONNX Runtime's execution providers a build runs a model on: one of its own, or one of the CPU's.</summary>
internal enum OnnxProvider { Cpu, Cuda, CoreMl }

/// <summary>
/// Loads a build of ONNX Runtime from its folder, wherever that is, by absolute path, under the managed API the worker is
/// built with (the NuGet package <c>Microsoft.ML.OnnxRuntime.Managed</c>, which carries no native library), and proves it:
/// its version, and the provider it runs models on, loaded. The engine part of the <c>onnx</c> plugin, apart from what its
/// kinds do with a model.
/// <list type="bullet">
/// <item>The managed API's own way of finding the native library is turned off, and the library in the folder is handed to
/// it instead, before anything else of ONNX Runtime is touched. One process loads one build.</item>
/// <item>The provider is the build's: CUDA's where ONNX Runtime has it (its CUDA builds); Core ML's where it has that (the
/// Mac's); the CPU's otherwise.</item>
/// <item>CUDA's provider is a library beside ONNX Runtime, which needs NVIDIA's. On Windows, cuDNN loads its own parts later,
/// by name, from the places Windows searches, so the folder goes on the front of the process's PATH. On Linux, the provider
/// finds NVIDIA's libraries only where the system looks, so those in the folder are loaded first, by path; theirs find each
/// other beside them.</item>
/// <item>ONNX Runtime's messages go to the peon's log, warnings and errors only.</item>
/// </list>
/// </summary>
internal static class OnnxRuntimeEngine
{
    public const string CudaProvider = "CUDAExecutionProvider", CoreMlProvider = "CoreMLExecutionProvider";

    /// <summary>The PCI vendor id of NVIDIA's GPUs, among the devices ONNX Runtime lists.</summary>
    private const uint Nvidia = 0x10DE;

    /// <summary>What ONNX Runtime's CUDA provider needs of NVIDIA's on Linux, each before what needs it, for CUDA 13 and CUDA 12: a build has one or the other.</summary>
    private static readonly string[] NvidiaLibraries = ["libcudart.so.13", "libcudart.so.12", "libcublasLt.so.13", "libcublasLt.so.12", "libcublas.so.13", "libcublas.so.12", "libcurand.so.10", "libcufft.so.12", "libcufft.so.11", "libnvrtc-builtins.so.13.0", "libnvrtc-builtins.so.12.9", "libnvrtc.so.13", "libnvrtc.so.12", "libcudnn.so.9"];

    private static readonly Lock gate = new();
    private static Loaded? loaded;
    private static nint library;
    private static Logger? log;

    private sealed record Loaded(string Folder, LoadedEngine Engine, OnnxProvider Provider, string Where);

    public static string Library => OperatingSystem.IsWindows() ? "onnxruntime.dll" : OperatingSystem.IsMacOS() ? "libonnxruntime.dylib" : "libonnxruntime.so";

    /// <summary>Whether a build is loaded in this process, so that models can be.</summary>
    public static bool IsLoaded
    {
        get { lock (gate) return loaded is not null; }
    }

    /// <summary>The provider the build loaded runs models on; the CPU's before one is loaded.</summary>
    public static OnnxProvider Provider
    {
        get { lock (gate) return loaded?.Provider ?? OnnxProvider.Cpu; }
    }

    /// <summary>Where the build loaded runs models, for people: "the CPU", or a GPU and the way to it.</summary>
    public static string Where
    {
        get { lock (gate) return loaded?.Where ?? "the CPU"; }
    }

    public static void Log(string line, Tone tone = Tone.Plain) => log?.Invoke(line, tone);

    public static LoadedEngine Load(DirectoryInfo folder, Logger logTo)
    {
        lock (gate)
        {
            if (loaded is { } before)
            {
                // The same build loaded again, by a later run in this process: its messages go to that run's log now.
                if (before.Folder == folder.FullName)
                {
                    log = logTo;
                    return before.Engine;
                }
                throw new EngineException($"ONNX Runtime is already loaded from {before.Folder}: one process loads one build.");
            }
            log = logTo;
            var path = Path.Combine(folder.FullName, Library);
            if (!File.Exists(path)) throw new EngineException($"There is no {Library} in {folder.FullName}.");
            if (OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("PATH", folder.FullName + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            try { library = NativeLibrary.Load(path); }
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException) { throw NotLoaded(path, error); }
            UseLibrary();

            OrtEnv environment;
            try
            {
                var options = new EnvironmentCreationOptions { logId = "taiverns", logLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING, loggingFunction = OnLog };
                environment = OrtEnv.CreateInstanceWithOptions(ref options);
            }
            // The managed API asks the library for the version of its C API it was built for, which an older build lacks.
            catch (Exception error) when (error is TypeInitializationException or OnnxRuntimeException or EntryPointNotFoundException or InvalidOperationException)
            {
                throw new EngineException($"{path} isn't a build ONNX Runtime's managed API {ManagedVersion} can use: {Innermost(error).Message.Trim()} The plugin is written for ONNX Runtime {OnnxPlugin.PinnedRelease.Tag}.");
            }
            var version = environment.GetVersionString();
            var providers = environment.GetAvailableProviders();
            var hardware = Hardware(environment);
            var cpu = new EngineDevice("CPU", hardware.FirstOrDefault(device => device.Type == OrtHardwareDeviceType.CPU) is { } processor ? Name(processor, "CPU") : "");
            Loaded result;
            if (providers.Contains(CudaProvider))
            {
                if (OperatingSystem.IsLinux()) LoadNvidias(folder);
                // Appending CUDA's provider loads its library and NVIDIA's beside it: the harmless call that says they are all there.
                try
                {
                    using var probe = new SessionOptions();
                    probe.AppendExecutionProvider_CUDA(0);
                }
                catch (OnnxRuntimeException error) { throw new EngineException($"ONNX Runtime {version} in {folder.FullName} has CUDA's provider, but it didn't load: {error.Message.Trim()} The build needs NVIDIA's CUDA runtime, cuBLAS, cuFFT, cuRAND and cuDNN 9 beside it, of the CUDA it was built for, and NVIDIA's driver for that CUDA."); }
                var gpus = hardware.Where(device => device.Type == OrtHardwareDeviceType.GPU && device.VendorId == Nvidia).Select(gpu => new EngineDevice("CUDA", Name(gpu, "GPU"))).ToList();
                var where = gpus.Count > 0 ? $"the {gpus[0].Description}, through CUDA" : "an NVIDIA GPU, through CUDA";
                if (gpus.Count == 0) gpus.Add(new EngineDevice("CUDA", "an NVIDIA GPU"));
                result = new(folder.FullName, new(null, version, [.. gpus, cpu]), OnnxProvider.Cuda, where);
            }
            else if (providers.Contains(CoreMlProvider))
                result = new(folder.FullName, new(null, version, [new EngineDevice("CoreML", "Apple silicon's GPU and Neural Engine"), cpu]), OnnxProvider.CoreMl, "Apple silicon, through Core ML");
            else result = new(folder.FullName, new(null, version, [cpu]), OnnxProvider.Cpu, "the CPU");
            loaded = result;
            return result.Engine;
        }
    }

    /// <summary>
    /// The options a model's session is made with, for the provider of the build loaded.
    /// <list type="bullet">
    /// <item>CUDA: the first NVIDIA GPU, with no memory pattern, an arena that grows by what is asked for, and no more of
    /// cuDNN's workspace than a convolution needs; with more, ONNX Runtime's memory grows from picture to picture past an 8 GB
    /// card.</item>
    /// <item>Core ML: ML programs, on whatever of Apple silicon Core ML picks: its GPU, its Neural Engine or its CPU.</item>
    /// <item>The CPU, which also runs what another provider can't: half its cores, from 2 to 8, and memory let go after each
    /// run, not held in an arena.</item>
    /// </list>
    /// </summary>
    /// <summary>The GPU a session on CUDA runs on, among CUDA's devices: the first NVIDIA GPU.</summary>
    private const int CudaDevice = 0;

    public static SessionOptions Options()
    {
        Loaded? engine;
        lock (gate) engine = loaded;
        var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, EnableMemoryPattern = false };
        switch (engine?.Provider)
        {
            case OnnxProvider.Cuda:
                using (var provider = new OrtCUDAProviderOptions())
                {
                    provider.UpdateOptions(new Dictionary<string, string> { ["device_id"] = $"{CudaDevice}", ["arena_extend_strategy"] = "kSameAsRequested", ["cudnn_conv_algo_search"] = "HEURISTIC", ["cudnn_conv_use_max_workspace"] = "0" });
                    options.AppendExecutionProvider_CUDA(provider);
                }
                return options;
            case OnnxProvider.CoreMl:
                options.AppendExecutionProvider("CoreML", new Dictionary<string, string> { ["ModelFormat"] = "MLProgram", ["MLComputeUnits"] = "ALL" });
                break;
        }
        options.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        options.InterOpNumThreads = 1;
        options.EnableCpuMemArena = false;
        return options;
    }

    /// <summary>
    /// The options of one run; with <paramref name="release"/>, for a session on CUDA, the GPU's arena lets go of what the run
    /// no longer holds as it ends, the weights kept (<see cref="OnnxModel.Run(string, float[], long[], IReadOnlyList{string}?, bool, CancellationToken)"/>).
    /// The CPU's memory has no arena to let go of (<see cref="Options"/>).
    /// </summary>
    public static RunOptions RunOptions(bool release)
    {
        var run = new RunOptions();
        if (release) run.AddRunConfigEntry("memory.enable_memory_arena_shrinkage", $"gpu:{CudaDevice}");
        return run;
    }

    /// <summary>The version of the managed API the worker is built with, which should be the pinned release's (<see cref="OnnxPlugin.PinnedRelease"/>).</summary>
    public static string ManagedVersion =>typeof(OrtEnv).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? typeof(OrtEnv).Assembly.GetName().Version?.ToString() ?? "";

    /// <summary>Hands the managed API the library loaded from the folder, in place of its own search for one.</summary>
    private static void UseLibrary()
    {
        OrtEnv.DisableDllImportResolver = true;
        try { NativeLibrary.SetDllImportResolver(typeof(OrtEnv).Assembly, (name, _, _) => name is "onnxruntime" or "onnxruntime.dll" or "libonnxruntime" ? library : 0); }
        catch (InvalidOperationException) { throw new EngineException("ONNX Runtime's managed API already found a library of its own in this process: one process loads one build."); }
    }

    /// <summary>
    /// Loads NVIDIA's libraries in the folder, by path, for CUDA's provider on Linux, which looks for them by name: one already
    /// loaded is found by its name. Those that aren't there are left to the system, for a build of one's own.
    /// </summary>
    private static void LoadNvidias(DirectoryInfo folder)
    {
        foreach (var name in NvidiaLibraries)
        {
            var path = Path.Combine(folder.FullName, name);
            if (!File.Exists(path)) continue;
            try { NativeLibrary.Load(path); }
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException) { throw NotLoaded(path, error); }
        }
    }

    private static EngineException NotLoaded(string path, Exception error)
    {
        var hint = error.Message.Contains("GLIBC_", StringComparison.Ordinal) ? " This build needs a newer C library (glibc) than this system has: give a build of your own with --engine." : "";
        return new EngineException($"{path} didn't load: {error.Message.Trim()}{hint}");
    }

    /// <summary>The devices ONNX Runtime finds on the machine, for their names; none where it can't say.</summary>
    private static IReadOnlyList<OrtHardwareDevice> Hardware(OrtEnv environment)
    {
        try { return environment.GetHardwareDevices(); }
        catch (OnnxRuntimeException) { return []; }
    }

    /// <summary>A device by the name ONNX Runtime finds for it, else by its vendor's.</summary>
    private static string Name(OrtHardwareDevice device, string otherwise) => device.Metadata.Entries.TryGetValue("Description", out var description) && description.Trim() is { Length: > 0 } named ? named : device.Vendor is { Length: > 0 } vendor ? $"{vendor} {otherwise}" : otherwise;

    private static Exception Innermost(Exception error)
    {
        while (error is TypeInitializationException && error.InnerException is { } inner) error = inner;
        return error;
    }

    // ONNX Runtime's levels: verbose, info, warning, error, fatal.
    private static void OnLog(IntPtr param, OrtLoggingLevel severity, string category, string logId, string codeLocation, string message)
    {
        try
        {
            if (severity >= OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING && message.Trim() is { Length: > 0 } line) log?.Invoke($"ONNX Runtime: {line}", severity == OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING ? Tone.Warning : Tone.Error);
        }
        catch { /* called from native code: nothing may escape */ }
    }
}
