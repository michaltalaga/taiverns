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
/// </summary>
public sealed record EngineArchive(Uri Url, string Sha256, long Size, IReadOnlyList<EngineFiles>? Take = null);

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
/// One build of an engine's release: its name, as <c>--engine-build</c> takes it and its folder is named; a few words for
/// people ("CUDA 12"); what it runs on; and the archives it comes in, which are unpacked into one folder.
/// </summary>
public sealed record EngineBuild(string Name, string Label, Platform Platform, EngineBackend Backend, IReadOnlyList<EngineArchive> Archives)
{
    public long Size => Archives.Sum(archive => archive.Size);

    /// <summary>
    /// Whether a GPU of the machine can run this build, by the backends found for it (DESIGN.md, "Finding the GPUs"). A Mac's
    /// GPU, which the peon doesn't look for, is the chooser's to know.
    /// </summary>
    public bool RunsOn(Gpu gpu) => Backend switch
    {
        EngineBackend.Cuda => gpu.Backends.Contains("cuda"),
        EngineBackend.Vulkan => gpu.Backends.Contains("vulkan"),
        _ => false,
    };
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

/// <summary>The build chosen for a machine, and why, in a few words; and the smaller builds that would run on its GPU instead.</summary>
public sealed record EngineChoice(EngineBuild? Build, string Why, IReadOnlyList<EngineBuild> Others);

/// <summary>An engine that can't be had, loaded or used, with what to do about it.</summary>
public sealed class EngineException(string message) : Exception(message);

/// <summary>Chooses the build of a release for a machine, by its system and the GPUs found on it (CONTEXT.md, decisions 35 and 41).</summary>
public static class EngineChooser
{
    /// <summary>
    /// The build to use: the one <paramref name="asked"/> names, if any; else on a Mac, Metal's, or Core ML's; CUDA's for
    /// an NVIDIA GPU; Vulkan's for any other GPU (AMD's, Intel's, and NVIDIA's where there is no CUDA build); and the CPU's
    /// with no GPU, or none the release has a build for. A build ROCm's is only ever asked for: Vulkan runs on more of AMD's
    /// GPUs. Null, with why, where the release has no build for this system.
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
        var vulkanGpu = gpus.Where(gpu => gpu.Backends.Contains("vulkan")).OrderByDescending(gpu => gpu == nvidia).FirstOrDefault();
        var (chosen, why) = (Of(EngineBackend.Metal), Of(EngineBackend.CoreMl), nvidia, Of(EngineBackend.Cuda), vulkanGpu, Of(EngineBackend.Vulkan), Of(EngineBackend.Cpu)) switch
        {
            ({ } metal, _, _, _, _, _, _) => (metal, "for Apple silicon's GPU, through Metal"),
            (_, { } coreMl, _, _, _, _, _) => (coreMl, "for Apple silicon's GPU and Neural Engine, through Core ML"),
            (_, _, { } gpu, { } cuda, _, _, _) => (cuda, $"for the {gpu.Name}"),
            (_, _, { } gpu, null, _, { } vulkan, _) => (vulkan, $"for the {gpu.Name}, through Vulkan: there is no CUDA build for {platform}, but one of your own can be given with --engine"),
            (_, _, _, _, { } gpu, { } vulkan, _) => (vulkan, $"for the {gpu.Name}"),
            (_, _, _, _, _, _, { } cpu) => (cpu, gpus.Count == 0 ? "since no GPU was found: it works, but slowly" : "since no build for this machine's GPU was found: it works, but slowly"),
            _ => ((EngineBuild?)null, $"{release.Engine} publishes no build for this machine's GPU: give one of your own with --engine"),
        };
        return new(chosen, why, chosen is null ? [] : Others(release, chosen, builds, gpus));
    }

    /// <summary>The builds smaller than the one chosen that would run on one of the machine's GPUs too, and the CPU's where the release offers it.</summary>
    private static List<EngineBuild> Others(EngineRelease release, EngineBuild chosen, IReadOnlyList<EngineBuild> builds, IReadOnlyList<Gpu> gpus) =>
        builds.Where(build => build != chosen && build.Size < chosen.Size && (gpus.Any(build.RunsOn) || release.CpuOffered && build.Backend == EngineBackend.Cpu)).OrderBy(build => build.Size).ToList();
}
