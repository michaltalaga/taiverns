using System.Runtime.InteropServices;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>
/// Models on ONNX Runtime, in the peon's process, through ONNX Runtime's managed API (DESIGN.md, "The first plugins"). Its
/// engine is one release of ONNX Runtime, which this plugin names with the sha256 of each of its builds, and which the
/// worker fetches for the machine (CONTEXT.md, decision 52): a build for each system, GPU and processor ONNX Runtime
/// publishes one for, and the peon takes the one that runs on it.
/// <list type="bullet">
/// <item>A model is one ONNX file (<c>model</c>), with its weights in a file beside it (<c>data</c>) where they don't fit in it:
/// ONNX's external data, which the network finds by its name, in the version's folder (CONTEXT.md, decision 54). Loading it
/// makes ONNX Runtime's session for it (<see cref="OnnxModel"/>), where the engine loaded runs, which the plugin keeps for the
/// model's next jobs.</item>
/// <item>Each kind is a task of its own on the model loaded (<see cref="IOnnxTask"/>): what it hands the network and what it
/// makes of what comes out: <see cref="Matting"/> (<c>image.matte</c>), <see cref="Embedding"/> (<c>image.embed</c>,
/// CONTEXT.md, decision 56) and <see cref="Detection"/> (<c>image.detect</c>, decision 57). The engine's part, loading ONNX
/// Runtime and running a session, is shared by them all.</item>
/// </list>
/// </summary>
public sealed class OnnxPlugin : IEnginePlugin
{
    public const string Matte = "image.matte", Embed = "image.embed", Detect = "image.detect";

    private const string NuGet = "https://api.nuget.org/v3-flatcontainer/", GitHub = "https://github.com/microsoft/onnxruntime/releases/download/v1.32.0/", Nvidia = "https://developer.download.nvidia.com/compute/", PyPi = "https://files.pythonhosted.org/packages/";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), WindowsArm = new(EngineOs.Windows, Architecture.Arm64), Linux = new(EngineOs.Linux, Architecture.X64), LinuxArm = new(EngineOs.Linux, Architecture.Arm64), Mac = new(EngineOs.MacOS, Architecture.Arm64);

    /// <summary>Each archive's licence, kept beside the libraries taken from it, in a folder of its own.</summary>
    private static EngineFiles Licence(string pattern, string of) => new(pattern, $"licenses/{of}");

    /// <summary>
    /// ONNX Runtime 1.32.0, with a build for each system, GPU and processor it publishes one for (CONTEXT.md, decision 52):
    /// <list type="bullet">
    /// <item>CUDA 13's and CUDA 12's, for an NVIDIA GPU, on Windows and Linux on x64: ONNX Runtime's own, with the libraries of
    /// NVIDIA's it needs beside it, cuBLAS, cuFFT, cuDNN 9.14, NVRTC, which cuDNN compiles some of its engines with as it runs,
    /// cuRAND on Linux, and the CUDA runtime, but for CUDA 13 on Windows, whose libraries each carry their own: NVIDIA's own
    /// archives on Windows, but for NVRTC, whose package for Python is a quarter of its archive's size; and NVIDIA's packages
    /// for Python (wheels, which are zips) on Linux, where its archives are tars compressed with xz, which .NET doesn't unpack.
    /// CUDA 13's come with NVIDIA's libraries of CUDA 13.0, which it was built with, and CUDA 12's with CUDA 12.9's, for a build
    /// made with 12.8. ONNX Runtime's own libraries come from its release on GitHub, but for CUDA 13 on Windows, which comes
    /// from its NuGet package: the same files, without the debug symbols the zip carries. Its CUDA 12 build for Windows is in
    /// the zip alone from this release on.</item>
    /// <item>Core ML's, on a Mac: ONNX Runtime's build for Apple silicon, whose Core ML provider runs on its GPU and Neural
    /// Engine.</item>
    /// <item>The CPU's, on Windows and Linux, x64 and arm64, for any other machine. It is offered beside CUDA's, a fraction of
    /// its size: a picture takes some twenty seconds to matte on a desktop's CPU, where a GPU takes one or two. A Mac's Core ML build runs on
    /// its CPU what Core ML doesn't take.</item>
    /// </list>
    /// A CUDA build says what it needs of the GPU (CONTEXT.md, decision 53): a driver for its CUDA; a card of compute
    /// capability 7.5 (Turing) or newer, since cuDNN 9.14 runs on none older, for CUDA 12 too; and one that ONNX Runtime's own
    /// code has machine code for, since it is compiled for some capabilities alone, with no PTX for newer cards. So the peon
    /// takes CUDA 13's where the driver and the card run it, and CUDA 12's where they run that. Each archive gives only the libraries the build needs, and its licence. Not listed
    /// (CONTEXT.md, decision 52): DirectML's, which ONNX Runtime stopped publishing before this release; and its WebGPU
    /// provider, which can't run the matting networks.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = new("ONNX Runtime", "1.32.0", "fab30a4",
    [
        new("cuda13", "CUDA 13", Windows, EngineBackend.Cuda,
        [
            new(new Uri(NuGet + "microsoft.ml.onnxruntime.gpu.windows/1.32.0/microsoft.ml.onnxruntime.gpu.windows.1.32.0.nupkg"), "485c1af4e5719d7336c2f1cdf6d3342a3fcec88d3bad9621e33a283fff77c4c7", 155_209_053,
                [new("runtimes/win-x64/native/onnxruntime.dll"), new("runtimes/win-x64/native/onnxruntime_providers_shared.dll"), new("runtimes/win-x64/native/onnxruntime_providers_cuda.dll"), Licence("LICENSE", "onnxruntime"), Licence("ThirdPartyNotices.txt", "onnxruntime")]),
            Nvidias("cuda/redist/libcufft/windows-x86_64/libcufft-windows-x86_64-12.0.0.61-archive.zip", "4f2695ea50f895618316ee32636f5d0e5e0bc330e74b3e0876bff002af9e1eb3", 212_026_245, "cufft", Cuda13Dlls),
            Nvidias("cuda/redist/libcublas/windows-x86_64/libcublas-windows-x86_64-13.1.1.3-archive.zip", "d6dfb0f7ad09730bafa1fd948bc65472e28c8a6dc30b4a2b32191f2380f9282b", 403_660_026, "cublas", Cuda13Dlls),
            Nvidias("cudnn/redist/cudnn/windows-x86_64/cudnn-windows-x86_64-9.14.0.64_cuda13-archive.zip", "9b98b51bcead704e32640eca1770cadecec1bdf67c6db4093ff4fbcc4a206bd8", 334_801_105, "cudnn"),
            Wheel("4a/af/345fedb9f4c76c84ab4fa445b36bd4048a4d9db60e6bc76b4f913ff4b852/nvidia_cuda_nvrtc-13.0.88-py3-none-win_amd64.whl", "6bcd4e7f8e205cbe644f5a98f2f799bef9556fefc89dd786e79a16312ce49872", 76_807_835, "nvrtc", "nvidia/cu13/bin/x86_64/nvrtc64_130_0.dll", "nvidia/cu13/bin/x86_64/nvrtc-builtins64_130.dll"),
        ], WindowsCuda13),
        new("cuda12", "CUDA 12", Windows, EngineBackend.Cuda,
        [
            Released("onnxruntime-win-x64-gpu_cuda12-1.32.0.zip", "11b2ee6bc3c25b559503ec52eca14515d6e38dc4c532cc3017644b0f01d83a39", 463_230_136, "*/lib/onnxruntime.dll", "*/lib/onnxruntime_providers_shared.dll", "*/lib/onnxruntime_providers_cuda.dll"),
            Nvidias("cuda/redist/cuda_cudart/windows-x86_64/cuda_cudart-windows-x86_64-12.9.79-archive.zip", "179e9c43b0735ffe67207b3da556eb5a0c50f3047961882b7657d3b822d34ef8", 3_521_238, "cudart"),
            Nvidias("cuda/redist/libcufft/windows-x86_64/libcufft-windows-x86_64-11.4.1.4-archive.zip", "f26f80bb9abff3269c548e1559e8c2b4ba58ccb8acc6095bbc6404fc962d4b80", 198_361_265, "cufft"),
            Nvidias("cuda/redist/libcublas/windows-x86_64/libcublas-windows-x86_64-12.9.1.4-archive.zip", "d534d98b0b453a98914dbf3adf47d7e84b55037abf02f87466439e1dcef581ed", 549_755_186, "cublas"),
            Nvidias("cudnn/redist/cudnn/windows-x86_64/cudnn-windows-x86_64-9.14.0.64_cuda12-archive.zip", "27db1cf50f830a1335de991cf1edde43afb4fc65c365dbf013245f1364ec2b12", 624_633_536, "cudnn"),
            Wheel("52/de/823919be3b9d0ccbf1f784035423c5f18f4267fb0123558d58b813c6ec86/nvidia_cuda_nvrtc_cu12-12.9.86-py3-none-win_amd64.whl", "72972ebdcf504d69462d3bcd67e7b81edd25d0fb85a2c46d3ea3517666636349", 76_408_187, "nvrtc", "nvidia/cuda_nvrtc/bin/nvrtc64_120_0.dll", "nvidia/cuda_nvrtc/bin/nvrtc-builtins64_129.dll"),
        ], WindowsCuda12),
        new("cpu", "CPU", Windows, EngineBackend.Cpu, [Released("onnxruntime-win-x64-1.32.0.zip", "aaa1d04fcf86bd31e84b90bc0cbde80e632bd0720dcc5d8ba05c4fe45c09d127", 96_945_131, "*/lib/*.dll")]),
        new("cpu", "CPU", WindowsArm, EngineBackend.Cpu, [Released("onnxruntime-win-arm64-1.32.0.zip", "5eacf4eb3bee0cc99e280ddef563c90c561de61b1e08809fe648922326e3ce50", 97_544_700, "*/lib/*.dll")]),
        new("cuda13", "CUDA 13", Linux, EngineBackend.Cuda,
        [
            Released("onnxruntime-linux-x64-gpu_cuda13-1.32.0.tgz", "f7f4bdaa2db5edd0652e9c205f2cba18317f74af3bf2fdeefa34b5af160f10f0", 245_630_872, "*/lib/libonnxruntime.so*", "*/lib/libonnxruntime_providers_shared.so", "*/lib/libonnxruntime_providers_cuda.so"),
            Wheel("2e/24/d1558f3b68b1d26e706813b1d10aa1d785e4698c425af8db8edc3dced472/nvidia_cuda_runtime-13.0.96-py3-none-manylinux2014_x86_64.manylinux_2_17_x86_64.whl", "7f82250d7782aa23b6cfe765ecc7db554bd3c2870c43f3d1821f1d18aebf0548", 2_243_632, "cudart"),
            Wheel("a8/2f/7b57e29836ea8714f81e9898409196f47d772d5ddedddf1592eadb8ab743/nvidia_cufft-12.0.0.61-py3-none-manylinux2014_x86_64.manylinux_2_17_x86_64.whl", "6c44f692dce8fd5ffd3e3df134b6cdb9c2f72d99cf40b62c32dde45eea9ddad3", 214_085_489, "cufft"),
            Wheel("a5/9f/be0a41ca4a4917abf5cb9ae0daff1a6060cc5de950aec0396de9f3b52bc5/nvidia_curand-10.4.0.35-py3-none-manylinux_2_27_x86_64.whl", "1aee33a5da6e1db083fe2b90082def8915f30f3248d5896bcec36a579d941bfc", 59_544_258, "curand"),
            Wheel("3b/cd/154ca20c38269e05eff77c1464e6c1da89f50a6390b565e9d82e06bc11e1/nvidia_cublas-13.1.1.3-py3-none-manylinux_2_27_x86_64.whl", "37936a16db8fe4ac1f065c2139360608a543a09275cb1a1af612e08cfa065436", 423_138_758, "cublas"),
            Wheel("f6/7c/8dac39238533dba5fdab06ea19a0876a3df15f6b38d9183e953ef9b5af5c/nvidia_cudnn_cu13-9.14.0.64-py3-none-manylinux_2_27_x86_64.whl", "024ce8f7571d322991ecadbe82907df2e89b5f36597d03436413ec6dd7c9fe54", 350_763_257, "cudnn"),
            Wheel("c3/68/483a78f5e8f31b08fb1bb671559968c0ca3a065ac7acabfc7cee55214fd6/nvidia_cuda_nvrtc-13.0.88-py3-none-manylinux2010_x86_64.manylinux_2_12_x86_64.whl", "ad9b6d2ead2435f11cbb6868809d2adeeee302e9bb94bcf0539c7a40d80e8575", 90_215_200, "nvrtc", "nvidia/cu13/lib/libnvrtc.so.13", "nvidia/cu13/lib/libnvrtc-builtins.so.13.0"),
        ], LinuxCuda13),
        new("cuda12", "CUDA 12", Linux, EngineBackend.Cuda,
        [
            Released("onnxruntime-linux-x64-gpu_cuda12-1.32.0.tgz", "78d4893569fb3a9ed61cb860a89241133c33e09b08d25043a1b6e72bd918099b", 464_621_578, "*/lib/libonnxruntime.so*", "*/lib/libonnxruntime_providers_shared.so", "*/lib/libonnxruntime_providers_cuda.so"),
            Wheel("bc/46/a92db19b8309581092a3add7e6fceb4c301a3fd233969856a8cbf042cd3c/nvidia_cuda_runtime_cu12-12.9.79-py3-none-manylinux2014_x86_64.manylinux_2_17_x86_64.whl", "25bba2dfb01d48a9b59ca474a1ac43c6ebf7011f1b0b8cc44f54eb6ac48a96c3", 3_493_179, "cudart"),
            Wheel("95/f4/61e6996dd20481ee834f57a8e9dca28b1869366a135e0d42e2aa8493bdd4/nvidia_cufft_cu12-11.4.1.4-py3-none-manylinux2014_x86_64.manylinux_2_17_x86_64.whl", "c67884f2a7d276b4b80eb56a79322a95df592ae5e765cf1243693365ccab4e28", 200_877_592, "cufft"),
            Wheel("31/44/193a0e171750ca9f8320626e8a1f2381e4077a65e69e2fb9708bd479e34a/nvidia_curand_cu12-10.3.10.19-py3-none-manylinux_2_27_x86_64.whl", "49b274db4780d421bd2ccd362e1415c13887c53c214f0d4b761752b8f9f6aa1e", 68_295_626, "curand"),
            Wheel("77/3c/aa88abe01f3be3d1f8f787d1d33dc83e76fec05945f9a28fbb41cfb99cd5/nvidia_cublas_cu12-12.9.1.4-py3-none-manylinux_2_27_x86_64.whl", "453611eb21a7c1f2c2156ed9f3a45b691deda0440ec550860290dc901af5b4c2", 581_242_350, "cublas"),
            Wheel("4e/15/9104f2882a9eb44ff8fa352f8510d59517426477a0fa08ea45509362784d/nvidia_cudnn_cu12-9.14.0.64-py3-none-manylinux_2_27_x86_64.whl", "f7c123b5b35afba2134ea25b8e89a902eb0b46fabad722c3cbe10ac1302afc9b", 647_135_842, "cudnn"),
            Wheel("b8/85/e4af82cc9202023862090bfca4ea827d533329e925c758f0cde964cb54b7/nvidia_cuda_nvrtc_cu12-12.9.86-py3-none-manylinux2010_x86_64.manylinux_2_12_x86_64.whl", "210cf05005a447e29214e9ce50851e83fc5f4358df8b453155d5e1918094dcb4", 89_568_129, "nvrtc", "nvidia/cuda_nvrtc/lib/libnvrtc.so.12", "nvidia/cuda_nvrtc/lib/libnvrtc-builtins.so.12.9"),
        ], LinuxCuda12),
        new("cpu", "CPU", Linux, EngineBackend.Cpu, [Released("onnxruntime-linux-x64-1.32.0.tgz", "bb169b7e374731730d2ae406fb39de7be4b315f413a9132efe896261c31bb503", 13_425_244, "*/lib/libonnxruntime*.so*")]),
        new("cpu", "CPU", LinuxArm, EngineBackend.Cpu, [Released("onnxruntime-linux-aarch64-1.32.0.tgz", "81a46251dd90da4122f4b9ceb4433f836fbc79ee1eddffca7c09033af81a1939", 11_167_120, "*/lib/libonnxruntime*.so*")]),
        new("coreml", "Core ML", Mac, EngineBackend.CoreMl, [Released("onnxruntime-osx-arm64-1.32.0.tgz", "8ddca23f532b9d4fbb279ba9b08dab6c0ac94fdc9aec2eb44a1db7049216c043", 38_721_388, "*/lib/libonnxruntime.dylib")]),
    ], CpuOffered: true);

    /// <summary>
    /// What each CUDA build needs of the GPU (<see cref="PinnedRelease"/>): a driver for its CUDA; a card of compute capability
    /// 7.5 or newer, which cuDNN 9.14 needs; and one that ONNX Runtime's own code, compiled as machine code alone, has code for,
    /// as its packaging pipelines build it for each system and CUDA.
    /// </summary>
    private static CudaNeeds WindowsCuda13 => new(13, Turing, [new(7, 5), new(8, 0), new(8, 6), new(8, 9), new(12, 0)]);

    private static CudaNeeds WindowsCuda12 => new(12, Turing, [new(6, 1), new(7, 5), new(8, 6), new(8, 9), new(12, 0)]);

    private static CudaNeeds LinuxCuda13 => new(13, Turing, [new(7, 5), new(8, 0), new(8, 6), new(8, 9), new(9, 0), new(12, 0)]);

    private static CudaNeeds LinuxCuda12 => new(12, Turing, [new(6, 0), new(7, 0), new(7, 5), new(8, 0), new(8, 6), new(8, 9), new(9, 0), new(12, 0)]);

    // A property, as the needs are: PinnedRelease, set up before any field below it, reads them.
    private static Version Turing => new(7, 5);

    /// <summary>Where NVIDIA's archives for Windows keep their libraries from CUDA 13 on: in bin's folder for x64.</summary>
    private const string Cuda13Dlls = "*/bin/x64/*.dll";

    /// <summary>The kinds the plugin runs, each a task on the model loaded.</summary>
    internal static IReadOnlyList<IOnnxTask> Tasks { get; } = [new Matting(), new Embedding(), new Detection()];

    private OnnxModel? model;

    public string Version => "0.3.1";

    public IReadOnlyList<string> Kinds => Tasks.Select(task => task.Kind).ToList();

    public IReadOnlySet<string>? InputKeys(string kind) => Tasks.FirstOrDefault(task => task.Kind == kind)?.InputKeys;

    public IReadOnlyList<FileRole> Roles { get; } =
    [
        new("model", "The model itself, as one ONNX file.", true, ["*.onnx"]),
        new("data", "The model's weights, in a file beside it, for a model that keeps them outside its ONNX file.", false, ["*.onnx_data", "*.onnx.data"]),
    ];

    public EngineRelease Release => PinnedRelease;

    public bool CanRunOn(Machine machine) => true;

    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Action<string> log) => OnnxRuntimeEngine.Load(folder, log);

    public async Task LoadAsync(ModelFiles files, CancellationToken cancellation)
    {
        Unload();
        if (!OnnxRuntimeEngine.IsLoaded) throw new PluginException("ONNX Runtime isn't loaded: the plugin loads its engine before it takes jobs.");
        var data = files.Files.Where(file => file.Role == "data").ToList();
        if (files.Files.SingleOrDefault(file => file.Role == "model") is not { } network || data.Count > 1 || files.Files.Count != 1 + data.Count) throw new PluginException($"{files.Id} must be one ONNX file, of the role model, with at most its weights beside it, of the role data: it has {string.Join(", ", files.Files.Select(file => file.Role))}.", "unknownRole");
        // The network finds its weights by their name, beside it: in the version's folder, which a version that names none of its files has none of.
        if (data.Count > 0 && files.Folder is null) throw new PluginException($"{files.Id}'s network finds its weights by their name, and the version doesn't name its files: add it again, with its files' names.", "unnamedFiles");
        model = await Task.Run(() => OnnxModel.Load(network.Path), cancellation);
        OnnxRuntimeEngine.Log($"onnx: {files.Id} is ready on {OnnxRuntimeEngine.Where}.");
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

    /// <summary>
    /// One of NVIDIA's packages of a library for Python, a zip, which gives its libraries and its licence (in one of two places,
    /// as the package has it): those <paramref name="libraries"/> name, or else every library of a package for Linux.
    /// </summary>
    private static EngineArchive Wheel(string path, string sha256, long size, string library, params string[] libraries) => new(new Uri(PyPi + path), sha256, size, [.. (libraries.Length > 0 ? libraries : ["nvidia/*/lib/lib*.so*"]).Select(pattern => new EngineFiles(pattern)), Licence("*.dist-info/License.txt", library), Licence("*.dist-info/licenses/License.txt", library)]);

    /// <summary>
    /// One of NVIDIA's archives of a library, which gives its libraries, those <paramref name="libraries"/> matches (its one
    /// top folder's bin, by default), and its licence.
    /// </summary>
    private static EngineArchive Nvidias(string path, string sha256, long size, string library, string libraries = "*/bin/*.dll") => new(new Uri(Nvidia + path), sha256, size, [new(libraries), Licence("*/LICENSE", library)]);

    /// <summary>A build from the release on GitHub, which gives the libraries <paramref name="libraries"/> match, and the licences.</summary>
    private static EngineArchive Released(string name, string sha256, long size, params string[] libraries) => new(new Uri(GitHub + name), sha256, size, [.. libraries.Select(pattern => new EngineFiles(pattern)), Licence("*/LICENSE", "onnxruntime"), Licence("*/ThirdPartyNotices.txt", "onnxruntime")]);
}

/// <summary>
/// What the <c>onnx</c> plugin does for one kind with the model loaded: what it hands the network for one of a job's todos,
/// and what it makes of what comes out. Runs on a thread of its own, and stops at its next check of the context's
/// cancellation, or mid-run.
/// </summary>
internal interface IOnnxTask
{
    string Kind { get; }

    /// <summary>The settings a todo's input may give for the kind (<see cref="IPlugin.InputKeys"/>).</summary>
    IReadOnlySet<string> InputKeys { get; }

    TodoResult Run(OnnxModel model, Job job, Todo todo, IJobContext context);
}
