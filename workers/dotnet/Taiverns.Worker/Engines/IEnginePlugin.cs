namespace Taiverns.Worker.Engines;

/// <summary>
/// A plugin whose native engine isn't part of the worker's build (CONTEXT.md, decisions 40 and 41). It names the release it
/// was written for, with the sha256 of each build it may use; the worker chooses the build for the machine, fetches it,
/// and hands the plugin its folder to load before the plugin is turned on. A build of the person's own can be given instead.
/// </summary>
public interface IEnginePlugin : IPlugin
{
    EngineRelease Release { get; }

    /// <summary>
    /// Loads the engine in <paramref name="folder"/>, a build of <see cref="Release"/> or of the person's own, and says what it
    /// found. <paramref name="gpu"/> is the GPU the build runs on (<see cref="EngineChooser.GpuFor"/>), which the plugin tells
    /// its engine where the engine can be told; null where there is none, or none to tell. The engine's own messages that matter
    /// go to <paramref name="log"/>. Throws <see cref="EngineException"/> when the library doesn't load or lacks a function the
    /// plugin calls. Called once per process.
    /// </summary>
    LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log);
}

/// <summary>
/// An engine plugin that can check a build of its engine where the GPU the engine runs on isn't, as in CI: that everything the
/// engine needs is in its folder and loads on this system, as it would on its GPU. CI so checks each such plugin's builds, on
/// each system they are for, when what they are made of changes (DESIGN.md, "CI"), so that what a build lacks on one system
/// alone is found before a peon is.
/// </summary>
public interface IEngineCheckWithoutGpu : IEnginePlugin
{
    /// <summary>Checks the build in <paramref name="folder"/>. Throws <see cref="EngineException"/>, saying why, where something the engine needs is missing or doesn't load.</summary>
    void CheckWithoutGpu(DirectoryInfo folder);
}

/// <summary>
/// A plugin whose engine is published apart from the worker, as what it packs has new versions (CONTEXT.md, decision 89): the peon's
/// page offers a newer release than the one the plugin uses, and moves to it once a person says so, with no new worker.
/// </summary>
public interface IUpdatedEngine : IEnginePlugin
{
    /// <summary>Where the newest release says what it is: a <see cref="PublishedEngine"/>, as JSON.</summary>
    Uri NewestRelease { get; }

    /// <summary>The release the worker was built with, for where no other is known.</summary>
    PublishedEngine BuiltWith { get; }

    /// <summary>A release as the worker downloads it, with its builds; null for one this plugin can't use, such as one laid out in a way it doesn't know.</summary>
    EngineRelease? ReleaseOf(PublishedEngine published);
}

/// <summary>An engine as loaded: the commit it was built from and its version, as it reports them, and the devices it can run on.</summary>
public sealed record LoadedEngine(string? Commit, string? Version, IReadOnlyList<EngineDevice> Devices);

/// <summary>A device an engine can run on, by the engine's name for it ("CUDA0") and what it is.</summary>
public sealed record EngineDevice(string Name, string Description);

/// <summary>
/// A plugin's engine in the peon, for its page: the build loaded (null for a build of the person's own), from which folder,
/// and what loading it found, or why it didn't load.
/// </summary>
public sealed record EngineLoad(string Plugin, string Release, string? Build, string Folder, LoadedEngine? Loaded, string? Error = null);
