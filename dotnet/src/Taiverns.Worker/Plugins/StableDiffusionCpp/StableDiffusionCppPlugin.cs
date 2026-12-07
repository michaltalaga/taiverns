using System.Runtime.InteropServices;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.StableDiffusionCpp;

/// <summary>
/// stable-diffusion.cpp in the peon's process, through its C API (DESIGN.md, "The first plugins"). Its engine is one release
/// of stable-diffusion.cpp, which this plugin names with the sha256 of each of its builds, and which the worker fetches for
/// the machine's GPU (CONTEXT.md, decision 41): stable-diffusion.cpp marks no release stable, and its C API changes from one
/// to the next, so the plugin works with the release it was written for.
/// <para>
/// For now the plugin gets and loads its engine, and runs no kind of job: the engine that generates moves behind it in
/// step 1c of DESIGN.md's plan, with image.generate and image.edit.
/// </para>
/// </summary>
public sealed class StableDiffusionCppPlugin : IEnginePlugin
{
    private const string Download = "https://github.com/leejet/stable-diffusion.cpp/releases/download/master-1127-79dc7ca/";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64), Mac = new(EngineOs.MacOS, Architecture.Arm64);

    /// <summary>
    /// The release, as published on GitHub, with the sha256 GitHub gives each file. On Windows, CUDA's build needs NVIDIA's
    /// runtime, published apart. The Linux builds but ROCm's were made on Ubuntu 26.04, and need its C library or a newer one.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = new("stable-diffusion.cpp", "master-1127-79dc7ca", "79dc7ca",
    [
        new("cuda12", "CUDA 12", Windows, EngineBackend.Cuda,
        [
            Archive("sd-master-79dc7ca-bin-win-cuda12-x64.zip", "984b6e22803df7cf8ddff968c6e7abbb026b06f326e1d00471b484e59f891f2b", 413_084_402),
            Archive("cudart-sd-bin-win-cu12-x64.zip", "fe20366827d357c00797eebb58244dddab7fd9a348d70090c3871004c320f38d", 563_452_046),
        ]),
        new("vulkan", "Vulkan", Windows, EngineBackend.Vulkan, [Archive("sd-master-79dc7ca-bin-win-vulkan-x64.zip", "cc504eabda2001367ab21d752b27da60a884e7c5c61f84d79e006b5ea4e5dc9f", 30_956_796)]),
        new("rocm", "ROCm 10.1", Windows, EngineBackend.Rocm, [Archive("sd-master-79dc7ca-bin-win-rocm-10.1.0-x64.zip", "f70fae2504e749aa7bb66425a3e0be6ed2be441d23577563d448ef37555ef239", 284_844_471)]),
        new("cpu", "CPU", Windows, EngineBackend.Cpu, [Archive("sd-master-79dc7ca-bin-win-cpu-x64.zip", "345d3ab72eec70c23f29cd3414a4403f8ee4d706811cd04b92e3b3ac9c75edbb", 19_004_333)]),
        new("vulkan", "Vulkan", Linux, EngineBackend.Vulkan, [Archive("sd-master-79dc7ca-bin-Linux-Ubuntu-26.04-x86_64-vulkan.zip", "b00638b1ce9b5ec6e96169260a4cb40d67ac1d9284c95e71200b0cea9b2dcb86", 43_890_285)]),
        new("rocm", "ROCm 10.1", Linux, EngineBackend.Rocm, [Archive("sd-master-79dc7ca-bin-Linux-Ubuntu-24.04-x86_64-rocm-10.1.0.zip", "45247fac0f4588a1e61b12e13a0150bb31c9a8760129055c35f49ba38a8fdc0f", 323_484_121)]),
        new("cpu", "CPU", Linux, EngineBackend.Cpu, [Archive("sd-master-79dc7ca-bin-Linux-Ubuntu-26.04-x86_64.zip", "b1afb65b7c9712cad5b59c1020ea90b6c482fc42c4498db7f9a2fbb2e5e0ab94", 30_800_118)]),
        new("metal", "Metal", Mac, EngineBackend.Metal, [Archive("sd-master-79dc7ca-bin-Darwin-macOS-26.7.2-arm64.zip", "3813e319158289a23e512992cf2a8429664c9af808305d2d9e5cdd150f803447", 39_649_910)]),
    ]);

    public string Version => "0.1.0";

    public IReadOnlyList<string> Kinds => [];

    public IReadOnlyList<FileRole> Roles => [];

    public EngineRelease Release => PinnedRelease;

    public bool CanRunOn(Machine machine) => true;

    public LoadedEngine LoadEngine(DirectoryInfo folder, Action<string> log) => StableDiffusionCppEngine.Load(folder, log);

    public Task LoadAsync(ModelFiles model, CancellationToken cancellation) => throw new PluginException("The stable-diffusion-cpp plugin runs no models yet.");

    public Task<JobResult> RunAsync(Job job, IJobContext context) => throw new PluginException("The stable-diffusion-cpp plugin runs no jobs yet.");

    public void Unload() { }

    private static EngineArchive Archive(string name, string sha256, long size) => new(new Uri(Download + name), sha256, size);
}
