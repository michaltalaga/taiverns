using System.Text.Json;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Setup;

/// <summary>
/// What a peon can do and what its tAIverns ask of it, for the setup view of its page and for <c>taiverns worker plugins</c>
/// and <c>taiverns worker models</c> (CONTEXT.md, decision 48): the plugins built in, each on or off, with its engine; and, for
/// each tAIvern it serves, its models and what its waiting quests need that this peon lacks, the needs it can meet first.
/// </summary>
/// <param name="Chosen">Whether the plugins turned on were ever chosen: false on a first start, when nobody has yet.</param>
/// <param name="Applies">When a change of the plugins turned on reaches the running peon.</param>
/// <param name="DownloadsModels">Whether the peon downloads the model of a quest it takes by itself, as with --yes; if not, a quest whose model isn't in the cache waits until someone fetches it.</param>
/// <param name="Machine">The machine, by its totals, which a quest's requirements are matched against; null where not known.</param>
/// <param name="CacheFolder">Where the peon keeps the models' files it downloads; null where not known.</param>
/// <param name="OldModelBytes">The bytes in the cache that no model of the peon's tAIverns needs as it is now: older versions, and models taken away. Null while a tAIvern doesn't answer, since its models may need them.</param>
public sealed record SetupView(IReadOnlyList<PluginView> Plugins, IReadOnlyList<PoolView> Pools, bool Chosen, SetupApplies Applies, bool DownloadsModels = false, Machine? Machine = null, string? CacheFolder = null, string? PoolsNote = null, long? OldModelBytes = null);

/// <summary>When a change of the plugins turned on reaches the peon.</summary>
public enum SetupApplies
{
    /// <summary>The watchdog starts the peon again once its job is done.</summary>
    OnceIdle,
    /// <summary>The next time the peon starts: under <c>--no-watchdog</c>, or from the command line with no peon running.</summary>
    NextStart,
}

/// <summary>
/// A plugin built in: whether it is turned on (<see cref="On"/>, as saved), whether the running peon runs it (null where that
/// isn't known), whether it can run on this machine at all, and its engine, for a plugin with one. <see cref="Revision"/> stands
/// for how it is chosen now, for a change to say what it was made from (<see cref="PluginChoices.RevisionOf"/>). <see cref="Unsafe"/>:
/// for an unsafe plugin, what a person is told before they turn it on (<see cref="UnsafePlugins.Warning"/>); null for a safe one.
/// </summary>
public sealed record PluginView(string Name, string Version, IReadOnlyList<string> Kinds, bool On, bool? Running, bool CanRun, string? Why, EngineView? Engine, string Revision = "", string? Unsafe = null);

/// <summary>
/// A plugin's engine on this machine: the release the plugin is written for, the build chosen and why (null where none fits,
/// which <see cref="Why"/> says), whether it is on the machine, how much of a download that broke off is here, and the smaller
/// builds that would run here instead. <see cref="Folder"/>: a build of the person's own, or the build's folder once it is here.
/// <see cref="Update"/>: a newer release, for a plugin that is on and whose engine has updates of its own; null where there is none.
/// </summary>
public sealed record EngineView(string Engine, string Release, EngineOffer? Build, string Why, bool Ready, long Downloaded, IReadOnlyList<EngineOffer> Others, string? Folder = null, bool Own = false, EngineUpdate? Update = null);

/// <summary>A newer release of a plugin's engine, by its tag, and how much of it there is to download.</summary>
public sealed record EngineUpdate(string Release, long Size);

/// <summary>
/// A tAIvern the peon serves: its models (each one's current version), how many quests wait, and what they need that this
/// peon lacks, grouped, what the peon can do something about first. <see cref="Error"/>: why the server didn't answer;
/// <see cref="Name"/>: the tAIvern's name, null where the server didn't say it.
/// </summary>
public sealed record PoolView(string Pool, IReadOnlyList<ModelView> Models, int Waiting, IReadOnlyList<NeedView> Needs, string? Error = null, string? Name = null);

/// <summary>
/// A model version of the tAIvern: the plugin it runs on, its kinds, how big its files are and how much of them the cache
/// holds (<see cref="Here"/> once all), how many waiting quests ask for it, what the peon lacks to run it, and what it requires.
/// </summary>
public sealed record ModelView(string Name, int Version, string Plugin, string? PluginVersion, IReadOnlyList<string> Kinds, long Size, long InCache, bool Here, int Waiting, Lack Lack, Requirements? Requirements = null);

/// <summary>
/// Waiting quests that need the same thing: of a kind, with a model version or none, on a plugin, at a version, with
/// requirements; and what this peon lacks to take them. <see cref="ModelSize"/> and <see cref="ModelInCache"/>: for a model's
/// quests, how big its files are and how much of them the cache holds. <see cref="Away"/>: how many of them wait for their
/// quest giver too, which holds their files and isn't online to hand them over. <see cref="Oldest"/>: when the first was posted.
/// </summary>
public sealed record NeedView(Lack Lack, int Quests, string Kind, ModelRef? Model, string? Plugin, string? PluginVersion, Requirements Requirements, long? ModelSize = null, long? ModelInCache = null, int Away = 0, DateTimeOffset? Oldest = null);

/// <summary>What a peon lacks to take a quest, in the order the console lists them: first what it can get from its page.</summary>
public enum Lack
{
    /// <summary>A plugin built in runs it, but it is off: turn it on.</summary>
    PluginOff,
    /// <summary>The plugin is on, and the model's files aren't all in the cache yet: fetch them ahead, or the peon downloads them as it takes the quest where it does so by itself.</summary>
    ModelNotCached,
    /// <summary>The model needs a newer version of the plugin than this worker has built in: a newer worker has it.</summary>
    PluginTooOld,
    /// <summary>No plugin built in runs it.</summary>
    NoPlugin,
    /// <summary>The plugin can't run on this machine: no build of its engine fits it, for one.</summary>
    CantRunHere,
    /// <summary>The machine doesn't meet the quest's requirements: its GPU or its memory.</summary>
    Requirements,
    /// <summary>The peon lacks nothing for it, but it waits for its quest giver, which holds its files, to come back.</summary>
    ClientAway,
    /// <summary>The peon lacks nothing for it: it waits its turn.</summary>
    Nothing,
}

/// <summary>What the server said about one of the peon's tAIverns, or why it didn't answer; and its name, where it said it.</summary>
public sealed record PoolRead(string Pool, IReadOnlyList<Model> Models, QueueView? Queue, string? Error = null, string? Name = null);

/// <summary>Makes the <see cref="SetupView"/> from the plugins built in, the machine, what is chosen, and what the server said.</summary>
public sealed class SetupPlanner(IReadOnlyList<IPlugin> plugins, Machine machine, PluginChoices choices, IReadOnlyDictionary<string, EngineView> engines)
{
    /// <summary>
    /// The view. <paramref name="cached"/> gives how many of a file's bytes the cache holds, by its sha256 and size;
    /// <paramref name="running"/>, the plugins the running peon runs, or null where that isn't known.
    /// </summary>
    public SetupView Plan(IReadOnlyList<PoolRead> pools, Func<string, long, long> cached, IReadOnlySet<string>? running, bool chosen, SetupApplies applies)
    {
        var views = plugins.Select(plugin => View(plugin, running)).ToList();
        return new SetupView(views, pools.Select(pool => PoolView(pool, cached)).ToList(), chosen, applies, Machine: machine);
    }

    private PluginView View(IPlugin plugin, IReadOnlySet<string>? running)
    {
        var name = PluginNames.Of(plugin);
        var engine = engines.GetValueOrDefault(name);
        var (canRun, why) = CanRun(plugin, engine);
        return new PluginView(name, plugin.Version, plugin.Kinds, choices.IsOn(name), running?.Contains(name), canRun, why, engine, choices.RevisionOf(name), UnsafePlugins.Warning(plugin));
    }

    /// <summary>Whether the plugin can run here: it says the machine will do, and, with an engine, a build of it fits the machine or the person gave their own.</summary>
    private (bool CanRun, string? Why) CanRun(IPlugin plugin, EngineView? engine)
    {
        if (!plugin.CanRunOn(machine)) return (false, plugin.WhyNotOn(machine));
        if (engine is { Build: null, Own: false }) return (false, engine.Why);
        return (true, null);
    }

    private PoolView PoolView(PoolRead read, Func<string, long, long> cached)
    {
        if (read.Queue is not { } queue) return new PoolView(read.Pool, read.Models.Select(model => ModelView(model.Current, 0, cached)).ToList(), 0, [], read.Error, read.Name);
        var versions = queue.Models.ToDictionary(Key);
        var models = read.Models.Select(model => ModelView(model.Current, queue.Jobs.Count(job => job.Model is { } wanted && wanted.Name == model.Name && wanted.Version == model.Current.Version), cached)).ToList();
        var needs = queue.Jobs
            .Select(job =>
            {
                var version = job.Model is { } wanted ? versions.GetValueOrDefault($"{wanted.Name}@{wanted.Version}") : null;
                // A quest whose quest giver is away still says what this peon lacks for it, such as its model, to get ready
                // for when the quest giver is back; only where the peon lacks nothing is the quest giver all it waits for.
                var away = job.Waiting.Reason == WaitingReason.ClientAway;
                var lack = LackFor(job.Kind, version, job.Requirements, cached);
                return (Lack: lack == Lack.Nothing && away ? Lack.ClientAway : lack, Job: job, Version: version, Away: away);
            })
            .GroupBy(need => (need.Lack, need.Job.Kind, Model: need.Job.Model?.ToString(), Requirements: JsonSerializer.Serialize(need.Job.Requirements, Wire.Json)))
            .Select(group =>
            {
                var (lack, job, version, _) = group.First();
                var plugin = version?.Plugin ?? (plugins.FirstOrDefault(candidate => candidate.Kinds.Contains(job.Kind)) is { } runs ? PluginNames.Of(runs) : null);
                return new NeedView(lack, group.Count(), job.Kind, job.Model, plugin, version?.PluginVersion, job.Requirements, version is null ? null : SizeOf(version), version is null ? null : InCache(version, cached), group.Count(need => need.Away), group.Min(need => need.Job.CreatedAt));
            })
            .OrderBy(need => need.Lack)
            .ThenByDescending(need => need.Quests)
            .ToList();
        return new PoolView(read.Pool, models, queue.Count, needs, read.Error, read.Name);
    }

    private ModelView ModelView(ModelVersion version, int waiting, Func<string, long, long> cached)
    {
        var size = SizeOf(version);
        var inCache = InCache(version, cached);
        return new ModelView(version.Name, version.Version, version.Plugin, version.PluginVersion, version.Kinds, size, inCache, inCache >= size, waiting, LackFor(null, version, version.Requirements, cached), version.Requirements);
    }

    /// <summary>
    /// What the peon lacks for a quest of a kind (any of the model's, when null), with a model version or none, as the server
    /// matches them (DESIGN.md, "The innkeeper"): a plugin that runs the kind, the plugin the model names at its version or
    /// newer; requirements met by the machine's totals; and, beyond what the server asks, the model's files in the cache.
    /// </summary>
    public Lack LackFor(string? kind, ModelVersion? version, Requirements requirements, Func<string, long, long> cached)
    {
        List<IPlugin> candidates;
        if (version is not null)
        {
            if (plugins.FirstOrDefault(plugin => PluginNames.Of(plugin) == version.Plugin) is not { } named) return Lack.NoPlugin;
            if (kind is not null && !named.Kinds.Contains(kind)) return Lack.NoPlugin;
            if (version.PluginVersion is { } least && Versions.Compare(named.Version, least) < 0) return Lack.PluginTooOld;
            candidates = [named];
        }
        else
        {
            candidates = plugins.Where(plugin => kind is null || plugin.Kinds.Contains(kind)).ToList();
            if (candidates.Count == 0) return Lack.NoPlugin;
        }
        var runnable = candidates.Where(plugin => CanRun(plugin, engines.GetValueOrDefault(PluginNames.Of(plugin))).CanRun).ToList();
        if (runnable.Count == 0) return Lack.CantRunHere;
        if (!Meets(machine, requirements)) return Lack.Requirements;
        if (!runnable.Any(plugin => choices.IsOn(PluginNames.Of(plugin)))) return Lack.PluginOff;
        if (version is not null && InCache(version, cached) < SizeOf(version)) return Lack.ModelNotCached;
        return Lack.Nothing;
    }

    /// <summary>Whether the machine meets requirements, by its totals, as the server matches them (CONTEXT.md, decision 15).</summary>
    public static bool Meets(Machine machine, Requirements requirements)
    {
        if (requirements.RamGb is { } ram && machine.RamTotalGb < ram) return false;
        if (requirements.Gpu is null && requirements.VramGb is null) return true;
        var vram = requirements.VramGb ?? 0;
        return machine.Gpus.Any(gpu => (requirements.Gpu is not { } backends || gpu.Backends.Any(backends.Contains)) && gpu.VramTotalGb >= vram);
    }

    /// <summary>
    /// The files, by sha256, that the models of every tAIvern need as they are now, and the older versions their waiting quests
    /// ask for; null where not every tAIvern answered, since what one that didn't needs isn't known.
    /// </summary>
    public static IReadOnlySet<string>? NeededFiles(IReadOnlyList<PoolRead> pools)
    {
        if (pools.Count == 0 || pools.Any(pool => pool.Queue is null)) return null;
        return pools.SelectMany(pool => pool.Models.Select(model => model.Current).Concat(pool.Queue!.Models)).SelectMany(version => version.Files).Select(file => file.Sha256).ToHashSet(StringComparer.Ordinal);
    }

    public static long SizeOf(ModelVersion version) => version.Files.DistinctBy(file => file.Sha256).Sum(file => file.Size);

    private static long InCache(ModelVersion version, Func<string, long, long> cached) => version.Files.DistinctBy(file => file.Sha256).Sum(file => cached(file.Sha256, file.Size));

    private static string Key(ModelVersion version) => $"{version.Name}@{version.Version}";
}
