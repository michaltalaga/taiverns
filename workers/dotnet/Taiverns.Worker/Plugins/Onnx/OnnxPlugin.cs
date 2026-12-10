using System.Runtime.InteropServices;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>
/// Models on ONNX Runtime, in the peon's process, through ONNX Runtime's managed API (DESIGN.md, "The first plugins"). Its
/// engine is one release of ONNX Runtime, which this plugin names with the sha256 of each of its builds, and which the
/// worker fetches for the machine (CONTEXT.md, decision 52): CUDA's on Windows, with NVIDIA's libraries, for an NVIDIA GPU;
/// the CPU's elsewhere, and beside CUDA's for whoever would rather not download NVIDIA's.
/// <list type="bullet">
/// <item>A model is one ONNX file (<c>model</c>). Loading it makes ONNX Runtime's session for it (<see cref="OnnxModel"/>),
/// on the GPU or the CPU as the engine loaded runs, which the plugin keeps for the model's next jobs.</item>
/// <item>Each kind is a task of its own on the model loaded (<see cref="IOnnxTask"/>): what it hands the network and what it
/// makes of what comes out. The engine's part, loading ONNX Runtime and running a session, is shared by them all.</item>
/// </list>
/// </summary>
public sealed class OnnxPlugin : IEnginePlugin
{
    public const string Matte = "image.matte";

    private const string NuGet = "https://api.nuget.org/v3-flatcontainer/", GitHub = "https://github.com/microsoft/onnxruntime/releases/download/v1.26.0/", Nvidia = "https://developer.download.nvidia.com/compute/";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64), LinuxArm = new(EngineOs.Linux, Architecture.Arm64), Mac = new(EngineOs.MacOS, Architecture.Arm64);

    /// <summary>Each archive's licence, kept beside the libraries taken from it, in a folder of its own.</summary>
    private static EngineFiles Licence(string pattern, string of) => new(pattern, $"licenses/{of}");

    /// <summary>
    /// ONNX Runtime 1.26.0. Its CPU builds are those of its release on GitHub, with the sha256 GitHub gives each file. CUDA's,
    /// for Windows, is its NuGet package for CUDA 12 (the GitHub one carries its debug symbols too), with NVIDIA's own
    /// archives of the libraries it needs beside it: the CUDA 12.9 runtime, cuBLAS, cuFFT and cuDNN 9.14 for CUDA 12. Each
    /// archive gives only its libraries, and its licence. Its CPU build is offered beside CUDA's, a fraction of its size:
    /// matting a picture on the CPU takes some seconds, where the GPU takes one or two.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = new("ONNX Runtime", "1.26.0", "8c546c3",
    [
        new("cuda12", "CUDA 12", Windows, EngineBackend.Cuda,
        [
            new(new Uri(NuGet + "microsoft.ml.onnxruntime.gpu.windows/1.26.0/microsoft.ml.onnxruntime.gpu.windows.1.26.0.nupkg"), "2820b8cca24b7c2817f28aa6ea8774a5c519295caa7447b86d190c7079aabf0f", 187_934_177,
                [new("runtimes/win-x64/native/onnxruntime.dll"), new("runtimes/win-x64/native/onnxruntime_providers_shared.dll"), new("runtimes/win-x64/native/onnxruntime_providers_cuda.dll"), Licence("LICENSE", "onnxruntime"), Licence("ThirdPartyNotices.txt", "onnxruntime")]),
            Nvidias("cuda/redist/cuda_cudart/windows-x86_64/cuda_cudart-windows-x86_64-12.9.79-archive.zip", "179e9c43b0735ffe67207b3da556eb5a0c50f3047961882b7657d3b822d34ef8", 3_521_238, "cudart"),
            Nvidias("cuda/redist/libcufft/windows-x86_64/libcufft-windows-x86_64-11.4.1.4-archive.zip", "f26f80bb9abff3269c548e1559e8c2b4ba58ccb8acc6095bbc6404fc962d4b80", 198_361_265, "cufft"),
            Nvidias("cuda/redist/libcublas/windows-x86_64/libcublas-windows-x86_64-12.9.1.4-archive.zip", "d534d98b0b453a98914dbf3adf47d7e84b55037abf02f87466439e1dcef581ed", 549_755_186, "cublas"),
            Nvidias("cudnn/redist/cudnn/windows-x86_64/cudnn-windows-x86_64-9.14.0.64_cuda12-archive.zip", "27db1cf50f830a1335de991cf1edde43afb4fc65c365dbf013245f1364ec2b12", 624_633_536, "cudnn"),
        ]),
        new("cpu", "CPU", Windows, EngineBackend.Cpu, [Cpu("onnxruntime-win-x64-1.26.0.zip", "6ebe99b5564bf4d029b6e93eac9ff423682b6212eade769e9ca3f685eaf500b4", 75_675_381, "*/lib/*.dll")]),
        new("cpu", "CPU", Linux, EngineBackend.Cpu, [Cpu("onnxruntime-linux-x64-1.26.0.tgz", "1254da24fb389cf39dc0ff3451ab48301740ffbfcbaf646849df92f80ee92c57", 8_590_023, "*/lib/libonnxruntime*.so*")]),
        new("cpu", "CPU", LinuxArm, EngineBackend.Cpu, [Cpu("onnxruntime-linux-aarch64-1.26.0.tgz", "34ff1c2d0f12e2cf3d33a0c5f82e39792e1d581fbd6968fd7c30d173654be01a", 7_608_947, "*/lib/libonnxruntime*.so*")]),
        new("cpu", "CPU", Mac, EngineBackend.Cpu, [Cpu("onnxruntime-osx-arm64-1.26.0.tgz", "7a1280bbb1701ea514f71828765237e7896e0f2e1cd332f1f70dbd5c3e33aca3", 31_717_869, "*/lib/libonnxruntime.dylib")]),
    ], CpuOffered: true);

    /// <summary>The kinds the plugin runs, each a task on the model loaded.</summary>
    internal static IReadOnlyList<IOnnxTask> Tasks { get; } = [new Matting()];

    private OnnxModel? model;

    public string Version => "0.1.0";

    public IReadOnlyList<string> Kinds => Tasks.Select(task => task.Kind).ToList();

    public IReadOnlyList<FileRole> Roles { get; } = [new("model", "The model itself, as one ONNX file.", true, ["*.onnx"])];

    public EngineRelease Release => PinnedRelease;

    public bool CanRunOn(Machine machine) => true;

    public LoadedEngine LoadEngine(DirectoryInfo folder, Action<string> log) => OnnxRuntimeEngine.Load(folder, log);

    public async Task LoadAsync(ModelFiles files, CancellationToken cancellation)
    {
        Unload();
        if (!OnnxRuntimeEngine.IsLoaded) throw new PluginException("ONNX Runtime isn't loaded: the plugin loads its engine before it takes jobs.");
        if (files.Files.SingleOrDefault(file => file.Role == "model") is not { } network || files.Files.Count != 1) throw new PluginException($"{files.Id} must be one ONNX file, of the role model: it has {string.Join(", ", files.Files.Select(file => file.Role))}.", "unknownRole");
        model = await Task.Run(() => OnnxModel.Load(network.Path, OnnxRuntimeEngine.OnCuda), cancellation);
        OnnxRuntimeEngine.Log($"onnx: {files.Id} is ready on {(model.OnCuda ? "the GPU, through CUDA" : "the CPU")}.");
    }

    public Task<JobResult> RunAsync(Job job, IJobContext context)
    {
        if (model is not { } loaded || job.Model is null) throw new PluginException($"{job.Kind} needs a model, loaded first.", "noModel");
        var task = Tasks.FirstOrDefault(task => task.Kind == job.Kind) ?? throw new PluginException($"The onnx plugin doesn't run {job.Kind}.", "unknownKind");
        return job.RunEachAsync(context, (todo, own) => Task.Factory.StartNew(() => task.Run(loaded, job, todo, own), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
    }

    public void Unload()
    {
        model?.Dispose();
        model = null;
    }

    /// <summary>One of NVIDIA's archives of a library, which gives its libraries (its one top folder's bin) and its licence.</summary>
    private static EngineArchive Nvidias(string path, string sha256, long size, string library) => new(new Uri(Nvidia + path), sha256, size, [new("*/bin/*.dll"), Licence("*/LICENSE", library)]);

    /// <summary>A CPU build from the release on GitHub, which gives the libraries <paramref name="libraries"/> names, and the licences.</summary>
    private static EngineArchive Cpu(string name, string sha256, long size, string libraries) => new(new Uri(GitHub + name), sha256, size, [new(libraries), Licence("*/LICENSE", "onnxruntime"), Licence("*/ThirdPartyNotices.txt", "onnxruntime")]);
}

/// <summary>
/// What the <c>onnx</c> plugin does for one kind with the model loaded: what it hands the network for one of a job's todos,
/// and what it makes of what comes out. Runs on a thread of its own, and stops at its next check of the context's
/// cancellation, or mid-run.
/// </summary>
internal interface IOnnxTask
{
    string Kind { get; }

    TodoResult Run(OnnxModel model, Job job, Todo todo, IJobContext context);
}
