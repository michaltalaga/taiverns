using System.Runtime.InteropServices;

namespace Taiverns.Worker.Engines;

public enum EngineOs { Windows, Linux, MacOS }

/// <summary>
/// What an engine build runs on: a GPU through one of these, or the CPU alone. <see cref="CoreMl"/> is Apple's way to the
/// GPU and the Neural Engine of Apple silicon.
/// </summary>
public enum EngineBackend { Cpu, Cuda, Vulkan, Rocm, Metal, CoreMl }

/// <summary>An operating system and a CPU, which an engine build is made for.</summary>
public sealed record Platform(EngineOs Os, Architecture Architecture)
{
    /// <summary>This machine's; null on a system no engine is published for.</summary>
    public static Platform? Current { get; } = OperatingSystem.IsWindows() ? new(EngineOs.Windows, RuntimeInformation.OSArchitecture)
        : OperatingSystem.IsLinux() ? new(EngineOs.Linux, RuntimeInformation.OSArchitecture)
        : OperatingSystem.IsMacOS() ? new(EngineOs.MacOS, RuntimeInformation.OSArchitecture)
        : null;

    public override string ToString() => $"{Os switch { EngineOs.MacOS => "macOS", var os => os.ToString() }} on {Architecture.ToString().ToLowerInvariant()}";
}

/// <summary>
/// One file of a build, as published: where it is, its sha256 and its size. It is a zip (a NuGet package is one too) or a
/// tar compressed with gzip. <see cref="Take"/> says which of its files the build needs; null takes the whole archive as it is.
/// A file the build needs as it is, not unpacked, such as a Python package's wheel or a program's source file, says where it
/// goes in the build's folder (<see cref="Keep"/>, with / between its folders).
/// </summary>
public sealed record EngineArchive(Uri Url, string Sha256, long Size, IReadOnlyList<EngineFiles>? Take = null, string? Keep = null);

/// <summary>
/// Some files of an archive, which a build needs from it: those whose path in the archive matches <see cref="Pattern"/>, each
/// put into <see cref="Into"/>, a folder of the build's ("" for the build's own), under its own name. In a pattern, * stands
/// for any run of characters but /, and the case is ignored: <c>runtimes/win-x64/native/*.dll</c>, or <c>*/bin/*.dll</c>
/// for the libraries in an archive's one top folder. A build made of several archives, as one with NVIDIA's libraries beside
/// the engine, takes the libraries of each into one folder, where they find each other, and their licences beside them.
/// </summary>
public sealed record EngineFiles(string Pattern, string Into = "")
{
    /// <summary>Whether the file at <paramref name="path"/> in an archive (with / between its folders) is one of these.</summary>
    public bool Matches(string path) => Matches(Pattern.AsSpan(), path.AsSpan());

    private static bool Matches(ReadOnlySpan<char> pattern, ReadOnlySpan<char> path)
    {
        if (pattern.IsEmpty) return path.IsEmpty;
        if (pattern[0] == '*')
        {
            for (var skip = 0; skip <= path.Length; skip++)
            {
                if (Matches(pattern[1..], path[skip..])) return true;
                if (skip < path.Length && path[skip] == '/') return false;
            }
            return false;
        }
        return !path.IsEmpty && char.ToLowerInvariant(pattern[0]) == char.ToLowerInvariant(path[0]) && Matches(pattern[1..], path[1..]);
    }
}

/// <summary>
/// What a CUDA build needs of an NVIDIA GPU:
/// <list type="bullet">
/// <item>a driver that runs its CUDA, by the major version alone, since CUDA lets a driver for 13.0 run what was built with
/// 13.1;</item>
/// <item>a card of at least <see cref="Capability"/>, the lowest compute capability the build runs on, its own code's or its
/// libraries' (cuDNN's), whichever is higher;</item>
/// <item>and, for a build whose own code is compiled as machine code alone (<see cref="Compiled"/>), with no PTX for newer
/// cards to compile as they load it, a card that code runs on: what is compiled for X.y runs on X.y and the newer cards of
/// the same major version, X.z, and on no other. Without it, every card from <see cref="Capability"/> on runs the build.</item>
/// </list>
/// </summary>
public sealed record CudaNeeds(int Cuda, Version Capability, IReadOnlyList<Version>? Compiled = null)
{
    /// <summary>Why <paramref name="gpu"/> can't run the build, in a few words; null where it can, or where its driver doesn't say.</summary>
    public string? WhyNot(Gpu gpu) =>
        gpu.Cuda is { } driver && driver.Major < Cuda ? $"needs a driver for CUDA {Cuda}, and the {gpu.Name}'s runs CUDA {driver} at most"
        : gpu.Capability is { } capability && capability < Capability ? $"needs a card of compute capability {Capability} or newer, and the {gpu.Name} is {capability}"
        : gpu.Capability is { } card && Compiled is { } compiled && !compiled.Any(built => built.Major == card.Major && built.Minor <= card.Minor) ? $"has code for cards of compute capability {string.Join(", ", compiled)} alone, and the {gpu.Name} is {card}"
        : null;
}

/// <summary>
/// One build of an engine's release: its name, as <c>--engine-build</c> takes it and its folder is named; a few words for
/// people ("CUDA 12"); what it runs on; and the archives it comes in, which are unpacked into one folder. A CUDA build may say
/// what it needs of the GPU (<see cref="Cuda"/>), where a release has several, for different drivers and cards. A build that
/// needs more done once its archives are in its folder, as a Python runtime's packages installed, says what (<see cref="Finish"/>).
/// </summary>
public sealed record EngineBuild(string Name, string Label, Platform Platform, EngineBackend Backend, IReadOnlyList<EngineArchive> Archives, CudaNeeds? Cuda = null, IEngineFinish? Finish = null)
{
    public long Size => Archives.Sum(archive => archive.Size);

    /// <summary>
    /// Whether a GPU of the machine can run this build, by the backends found for it (DESIGN.md, "Finding the GPUs"), and for a
    /// CUDA build, by its driver and its card. A Mac's GPU, which the peon doesn't look for, is the chooser's to know.
    /// </summary>
    public bool RunsOn(Gpu gpu) => Backend switch
    {
        EngineBackend.Cuda => gpu.Backends.Contains("cuda") && Cuda?.WhyNot(gpu) is null,
        EngineBackend.Vulkan => gpu.Backends.Contains("vulkan"),
        _ => false,
    };
}

/// <summary>
/// What a build needs done in its folder once its archives are there, before it counts as complete, such as installing a
/// Python runtime's packages (<see cref="PythonRuntime"/>). It works in the folder alone, which is moved once it is done.
/// Throws <see cref="EngineException"/> where it can't be done.
/// </summary>
public interface IEngineFinish
{
    Task FinishAsync(DirectoryInfo folder, CancellationToken cancellation);
}

/// <summary>
/// The release of an engine a plugin was written for, with each build it may use (CONTEXT.md, decision 41): the engine's
/// name, the release's tag, the commit it was built from (which a loaded library reports), and its builds.
/// <see cref="CpuOffered"/>: its CPU build is offered beside a bigger one for the GPU, for an engine whose work the CPU does
/// well enough, so that a person can choose its small download over the GPU's.
/// </summary>
public sealed record EngineRelease(string Engine, string Tag, string Commit, IReadOnlyList<EngineBuild> Builds, bool CpuOffered = false)
{
    public IEnumerable<EngineBuild> For(Platform platform) => Builds.Where(build => build.Platform == platform);
}

/// <summary>The build chosen for a machine, and why, in a few words; and the smaller builds offered instead, which would run on it too.</summary>
public sealed record EngineChoice(EngineBuild? Build, string Why, IReadOnlyList<EngineBuild> Others);

/// <summary>An engine that can't be had, loaded or used, with what to do about it.</summary>
public sealed class EngineException(string message) : Exception(message);

/// <summary>Chooses the build of a release for a machine, by its system and the GPUs found on it (CONTEXT.md, decisions 35 and 41).</summary>
public static class EngineChooser
{
    /// <summary>
    /// The build to use: the one <paramref name="asked"/> names, if any; else on a Mac, Metal's, or Core ML's; for an NVIDIA
    /// GPU, the newest of the CUDA builds that its driver and its card run; Vulkan's for any other GPU (AMD's, Intel's, and
    /// NVIDIA's where no CUDA build runs on it); and the CPU's with no GPU, or none that a build of the release runs on. A build
    /// ROCm's is only ever asked for: Vulkan runs on more of AMD's GPUs. Null, with why, where the release has no build for
    /// this system.
    /// </summary>
    public static EngineChoice Choose(EngineRelease release, Platform? platform, IReadOnlyList<Gpu> gpus, string? asked = null)
    {
        var builds = platform is null ? [] : release.For(platform).ToList();
        if (asked is not null)
        {
            var named = builds.FirstOrDefault(build => build.Name == asked) ?? throw new EngineException(builds.Count == 0 ? $"{release.Engine} {release.Tag} has no build for {platform?.ToString() ?? "this system"}." : $"{release.Engine} {release.Tag} has no build {asked} for {platform}: it has {string.Join(", ", builds.Select(build => build.Name))}.");
            return new(named, "as --engine-build asked", Others(release, named, builds, gpus));
        }
        if (builds.Count == 0) return new(null, $"{release.Engine} publishes no build for {platform?.ToString() ?? "this system"}: give one of your own with --engine", []);

        EngineBuild? Of(EngineBackend backend) => builds.FirstOrDefault(build => build.Backend == backend);
        var nvidia = gpus.FirstOrDefault(gpu => gpu.Backends.Contains("cuda"));
        var cudaBuilds = builds.Where(build => build.Backend == EngineBackend.Cuda).ToList();
        var cuda = nvidia is null ? null : cudaBuilds.Where(build => build.RunsOn(nvidia)).MaxBy(build => build.Cuda?.Cuda ?? 0);
        // Why no CUDA build runs on the NVIDIA GPU: there is none, or what each needs that the GPU hasn't.
        string NoCuda(Gpu gpu) => cudaBuilds.Count == 0 ? $"there is no CUDA build for {platform}, but one of your own can be given with --engine"
            : string.Join("; ", cudaBuilds.Select(build => $"{build.Label} {build.Cuda?.WhyNot(gpu)}"));
        var vulkanGpu = VulkanGpu(gpus);
        var (chosen, why) = (Of(EngineBackend.Metal), Of(EngineBackend.CoreMl), nvidia, cuda, vulkanGpu, Of(EngineBackend.Vulkan), Of(EngineBackend.Cpu)) switch
        {
            ({ } metal, _, _, _, _, _, _) => (metal, "for Apple silicon's GPU, through Metal"),
            (_, { } coreMl, _, _, _, _, _) => (coreMl, "for Apple silicon's GPU and Neural Engine, through Core ML"),
            (_, _, { } gpu, { } fits, _, _, _) => (fits, $"for the {gpu.Name}"),
            (_, _, { } gpu, null, _, { } vulkan, _) => (vulkan, $"for the {gpu.Name}, through Vulkan: {NoCuda(gpu)}"),
            (_, _, _, _, { } gpu, { } vulkan, _) => (vulkan, $"for the {gpu.Name}"),
            (_, _, { } gpu, null, _, _, { } cpu) when cudaBuilds.Count > 0 => (cpu, $"since none of its CUDA builds runs on the {gpu.Name} ({NoCuda(gpu)}): it works, but slowly"),
            (_, _, _, _, _, _, { } cpu) => (cpu, gpus.Count == 0 ? "since no GPU was found: it works, but slowly" : "since no build for this machine's GPU was found: it works, but slowly"),
            _ => ((EngineBuild?)null, nvidia is not null && cudaBuilds.Count > 0 ? $"none of {release.Engine}'s builds runs on the {nvidia.Name}: {NoCuda(nvidia)}" : $"{release.Engine} publishes no build for this machine's GPU: give one of your own with --engine"),
        };
        return new(chosen, why, chosen is null ? [] : Others(release, chosen, builds, gpus));
    }

    /// <summary>
    /// The GPU a build runs on, which the engine is told where it can be: the NVIDIA GPU for a CUDA build; for a Vulkan build,
    /// the NVIDIA GPU, else the first GPU Vulkan lists. A build of the person's own (null), of no known kind, is taken as a
    /// Vulkan build. Null for the other builds, and where no such GPU is found.
    /// </summary>
    public static Gpu? GpuFor(EngineBuild? build, IReadOnlyList<Gpu> gpus) => build?.Backend switch
    {
        EngineBackend.Cuda => gpus.FirstOrDefault(gpu => gpu.Backends.Contains("cuda")),
        EngineBackend.Vulkan or null => VulkanGpu(gpus),
        _ => null,
    };

    private static Gpu? VulkanGpu(IReadOnlyList<Gpu> gpus) => gpus.Where(gpu => gpu.Backends.Contains("vulkan")).OrderByDescending(gpu => gpu.Backends.Contains("cuda")).FirstOrDefault();

    /// <summary>
    /// The builds smaller than the one chosen that would run on one of the machine's GPUs too, and the CPU's where the release
    /// offers it. Of the CUDA builds, only the newest that runs here is ever offered: an older CUDA runs on the same cards or
    /// fewer, and is for a driver too old for the newer (CONTEXT.md, decision 53). <c>--engine-build</c> still takes any.
    /// </summary>
    private static List<EngineBuild> Others(EngineRelease release, EngineBuild chosen, IReadOnlyList<EngineBuild> builds, IReadOnlyList<Gpu> gpus)
    {
        var newestCuda = builds.Where(build => build.Backend == EngineBackend.Cuda && gpus.Any(build.RunsOn)).MaxBy(build => build.Cuda?.Cuda ?? 0);
        return builds.Where(build => build != chosen && build.Size < chosen.Size && (build.Backend != EngineBackend.Cuda || build == newestCuda)
            && RunsHere(release, build, gpus)).OrderBy(build => build.Size).ToList();
    }

    /// <summary>Whether <paramref name="build"/> would run on this machine: on one of its GPUs, or the CPU's where the release offers it.</summary>
    public static bool RunsHere(EngineRelease release, EngineBuild build, IReadOnlyList<Gpu> gpus) =>
        gpus.Any(build.RunsOn) || release.CpuOffered && build.Backend == EngineBackend.Cpu;
}
