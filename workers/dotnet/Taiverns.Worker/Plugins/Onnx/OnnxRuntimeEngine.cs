using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>
/// Loads a build of ONNX Runtime from its folder, wherever that is, by absolute path, under the managed API the worker is
/// built with (the NuGet package <c>Microsoft.ML.OnnxRuntime.Managed</c>, which carries no native library), and proves it:
/// its version, the execution providers built into it, and, for a build with CUDA's, that CUDA's provider loads with
/// NVIDIA's libraries beside it. The engine part of the <c>onnx</c> plugin, apart from what its kinds do with a model.
/// <list type="bullet">
/// <item>The managed API's own way of finding the native library is turned off, and the library in the folder is handed to
/// it instead, before anything else of ONNX Runtime is touched. One process loads one build.</item>
/// <item>ONNX Runtime loads its providers from beside itself, and they find NVIDIA's libraries there. cuDNN loads its own
/// parts later, by name, from the places Windows searches, so the folder goes on the front of the process's PATH.</item>
/// <item>ONNX Runtime's messages go to the peon's log, warnings and errors only.</item>
/// </list>
/// </summary>
internal static class OnnxRuntimeEngine
{
    public const string CudaProvider = "CUDAExecutionProvider", CpuProvider = "CPUExecutionProvider";

    /// <summary>The PCI vendor id of NVIDIA's GPUs, among the devices ONNX Runtime lists.</summary>
    private const uint Nvidia = 0x10DE;

    private static readonly Lock gate = new();
    private static (string Folder, LoadedEngine Engine, bool Cuda)? loaded;
    private static nint library;
    private static Action<string>? log;

    public static string Library => OperatingSystem.IsWindows() ? "onnxruntime.dll" : OperatingSystem.IsMacOS() ? "libonnxruntime.dylib" : "libonnxruntime.so";

    /// <summary>Whether a build is loaded in this process, so that models can be.</summary>
    public static bool IsLoaded
    {
        get { lock (gate) return loaded is not null; }
    }

    /// <summary>Whether the build loaded runs models on an NVIDIA GPU, through CUDA; otherwise on the CPU.</summary>
    public static bool OnCuda
    {
        get { lock (gate) return loaded?.Cuda ?? false; }
    }

    public static void Log(string line) => log?.Invoke(line);

    public static LoadedEngine Load(DirectoryInfo folder, Action<string> logTo)
    {
        lock (gate)
        {
            if (loaded is { } before)
            {
                if (before.Folder == folder.FullName) return before.Engine;
                throw new EngineException($"ONNX Runtime is already loaded from {before.Folder}: one process loads one build.");
            }
            log = logTo;
            var path = Path.Combine(folder.FullName, Library);
            if (!File.Exists(path)) throw new EngineException($"There is no {Library} in {folder.FullName}.");
            if (OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("PATH", folder.FullName + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            try { library = NativeLibrary.Load(path); }
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException)
            {
                var hint = error.Message.Contains("GLIBC_", StringComparison.Ordinal) ? " This build needs a newer C library (glibc) than this system has: give a build of your own with --engine." : "";
                throw new EngineException($"{path} didn't load: {error.Message.Trim()}{hint}");
            }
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
            var cuda = providers.Contains(CudaProvider);
            if (cuda)
            {
                // Appending CUDA's provider loads its library and NVIDIA's beside it: the harmless call that says they are all there.
                try
                {
                    using var probe = new SessionOptions();
                    probe.AppendExecutionProvider_CUDA(0);
                }
                catch (OnnxRuntimeException error) { throw new EngineException($"ONNX Runtime {version} in {folder.FullName} has CUDA's provider, but it didn't load: {error.Message.Trim()} The build needs NVIDIA's CUDA 12 runtime, cuBLAS, cuFFT and cuDNN 9 beside it, and NVIDIA's driver."); }
            }
            var result = new LoadedEngine(null, version, Devices(environment, cuda));
            loaded = (folder.FullName, result, cuda);
            return result;
        }
    }

    /// <summary>
    /// The options a model's session is made with. On CUDA (<paramref name="cuda"/>): the first NVIDIA GPU, with no memory
    /// pattern, an arena that grows by what is asked for, and no more of cuDNN's workspace than a convolution needs; with more,
    /// ONNX Runtime's memory grows from picture to picture past an 8 GB card. On the CPU: half its cores, from 2 to 8, and
    /// memory let go after each run, not held in an arena.
    /// </summary>
    public static SessionOptions Options(bool cuda)
    {
        var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, EnableMemoryPattern = false };
        if (cuda)
        {
            using var provider = new OrtCUDAProviderOptions();
            provider.UpdateOptions(new Dictionary<string, string> { ["device_id"] = "0", ["arena_extend_strategy"] = "kSameAsRequested", ["cudnn_conv_algo_search"] = "HEURISTIC", ["cudnn_conv_use_max_workspace"] = "0" });
            options.AppendExecutionProvider_CUDA(provider);
        }
        else
        {
            options.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            options.InterOpNumThreads = 1;
            options.EnableCpuMemArena = false;
        }
        return options;
    }

    private static string ManagedVersion => typeof(OrtEnv).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? typeof(OrtEnv).Assembly.GetName().Version?.ToString() ?? "";

    /// <summary>Hands the managed API the library loaded from the folder, in place of its own search for one.</summary>
    private static void UseLibrary()
    {
        OrtEnv.DisableDllImportResolver = true;
        try { NativeLibrary.SetDllImportResolver(typeof(OrtEnv).Assembly, (name, _, _) => name is "onnxruntime" or "onnxruntime.dll" or "libonnxruntime" ? library : 0); }
        catch (InvalidOperationException) { throw new EngineException("ONNX Runtime's managed API already found a library of its own in this process: one process loads one build."); }
    }

    /// <summary>
    /// The devices a model can run on: NVIDIA's GPUs, through CUDA, for a build with CUDA's provider; and the CPU, which
    /// every build has. Each by the name ONNX Runtime finds for it, where it finds one.
    /// </summary>
    private static List<EngineDevice> Devices(OrtEnv environment, bool cuda)
    {
        IReadOnlyList<OrtHardwareDevice> hardware;
        try { hardware = environment.GetHardwareDevices(); }
        catch (OnnxRuntimeException) { hardware = []; }
        string Name(OrtHardwareDevice device, string otherwise) => device.Metadata.Entries.TryGetValue("Description", out var description) && description.Trim() is { Length: > 0 } named ? named : device.Vendor is { Length: > 0 } vendor ? $"{vendor} {otherwise}" : otherwise;
        var devices = new List<EngineDevice>();
        if (cuda)
        {
            var gpus = hardware.Where(device => device.Type == OrtHardwareDeviceType.GPU && device.VendorId == Nvidia).ToList();
            devices.AddRange(gpus.Count == 0 ? [new EngineDevice("CUDA", "an NVIDIA GPU")] : gpus.Select(gpu => new EngineDevice("CUDA", Name(gpu, "GPU"))));
        }
        devices.Add(new EngineDevice("CPU", hardware.FirstOrDefault(device => device.Type == OrtHardwareDeviceType.CPU) is { } cpu ? Name(cpu, "CPU") : ""));
        return devices;
    }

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
            if (severity >= OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING && message.Trim() is { Length: > 0 } line) log?.Invoke($"ONNX Runtime: {line}");
        }
        catch { /* called from native code: nothing may escape */ }
    }
}
