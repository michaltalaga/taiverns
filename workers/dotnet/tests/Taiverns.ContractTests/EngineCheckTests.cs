using Taiverns.Worker;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins;

namespace Taiverns.ContractTests;

/// <summary>
/// Downloads gigabytes, so runs only where <c>TAIVERNS_ENGINE_CHECK</c> is <c>1</c>, as in CI's engines job (DESIGN.md, "CI"),
/// which runs on each system the builds are for.
/// </summary>
public sealed class EngineCheckAttribute : TheoryAttribute
{
    public const string Variable = "TAIVERNS_ENGINE_CHECK";

    public EngineCheckAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1") Skip = $"Downloads each engine's build for this system: set {Variable} to 1.";
    }
}

/// <summary>
/// Each built-in plugin that can check its engine without a GPU (<see cref="IEngineCheckWithoutGpu"/>): its pinned build for
/// this system, installed as a peon installs it, has everything the engine needs, and it all loads here.
/// </summary>
public sealed class EngineCheckTests
{
    /// <summary>How long installing a build may take: it downloads gigabytes.</summary>
    private static readonly TimeSpan InstallTime = TimeSpan.FromMinutes(40);

    private static readonly EnumerationOptions EveryFile = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None };

    public static TheoryData<string> Plugins() => [.. BuiltInPlugins.All.Select(make => make()).OfType<IEngineCheckWithoutGpu>().Select(PluginNames.Of)];

    [EngineCheck]
    [MemberData(nameof(Plugins))]
    public async Task Its_build_for_this_system_installs_and_loads(string name)
    {
        var plugin = BuiltInPlugins.All.Select(make => make()).OfType<IEngineCheckWithoutGpu>().Single(plugin => PluginNames.Of(plugin) == name);
        var builds = plugin.Release.For(Platform.Current!).ToList();
        Assert.NotEmpty(builds);
        var root = Directory.CreateTempSubdirectory("taiverns-engine-check-");
        try
        {
            var store = new EngineStore([root]);
            using var http = new HttpClient { Timeout = InstallTime };
            using var timeout = new CancellationTokenSource(InstallTime);
            foreach (var build in builds)
            {
                var folder = await store.InstallAsync(name, plugin.Release, build, http, _ => { }, () => { }, timeout.Token);
                plugin.CheckWithoutGpu(folder);
                // CI's runner may make symbolic links; a person's Windows lets only an administrator, so an engine with one installs here alone.
                if (OperatingSystem.IsWindows()) Assert.DoesNotContain(folder.EnumerateFileSystemInfos("*", EveryFile), file => file.Attributes.HasFlag(FileAttributes.ReparsePoint));
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
