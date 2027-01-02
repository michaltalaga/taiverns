using System.Globalization;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Setup;

/// <summary>The setup view in words, for <c>taiverns worker plugins</c> and <c>taiverns worker models</c>, as the page shows it.</summary>
public static class SetupText
{
    /// <summary>The plugins built in, each on or off, with its engine; then what waiting quests need that a plugin turned on would give.</summary>
    public static IEnumerable<string> Plugins(SetupView view)
    {
        yield return $"Plugins built into taiverns worker {TaivernsWorker.Version}:";
        foreach (var plugin in view.Plugins)
        {
            var state = !plugin.CanRun ? $"can't run here: {plugin.Why}" : plugin.On ? (plugin.Running is false ? "on, from the peon's next start" : "on") : "off";
            yield return $"  {plugin.Name} {plugin.Version}: {state}. It runs {string.Join(", ", plugin.Kinds)}.";
            if (plugin.Unsafe is { } warning) yield return $"    Unsafe: {warning}";
            if (plugin.Engine is { } engine) yield return $"    {Engine(engine)}";
        }
        if (!view.Chosen) yield return "Nobody has chosen the plugins yet: the next start of taiverns worker asks.";
        var off = view.Pools.SelectMany(pool => pool.Needs.Where(need => need.Lack == Lack.PluginOff).Select(need => (Pool: pool, Need: need))).ToList();
        if (off.Count > 0)
        {
            yield return "Waiting quests that a plugin turned on would take:";
            foreach (var (pool, need) in off) yield return $"  {Label(pool)}: {Need(pool.Pool, need, view.DownloadsModels, view.Machine)}";
        }
        yield return "Turn one on with taiverns worker plugin on <name>, or off with taiverns worker plugin off <name>.";
    }

    /// <summary>Each tAIvern: what its waiting quests need that this peon lacks, first; then its models, each with how much of it the cache holds. Last, what the cache holds of no model there.</summary>
    public static IEnumerable<string> Pools(SetupView view)
    {
        if (view.Pools.Count == 0) yield return view.PoolsNote ?? PeonSetup.NotAPeon;
        foreach (var pool in view.Pools)
        {
            if (pool.Error is { } error && pool.Models.Count == 0)
            {
                yield return $"{Label(pool)}: the server didn't answer: {error}";
                continue;
            }
            yield return $"{Label(pool)}: {Count(pool.Waiting, "quest")} waiting.";
            if (pool.Error is { } queueError) yield return $"  The server didn't show its waiting quests: {queueError}";
            if (pool.Needs.Count > 0)
            {
                yield return "  What they need:";
                foreach (var need in pool.Needs) yield return $"    {Need(pool.Pool, need, view.DownloadsModels, view.Machine)}";
            }
            if (pool.Models.Count == 0) yield return "  It has no models.";
            else
            {
                yield return "  Its models:";
                foreach (var model in pool.Models) yield return $"    {Model(pool.Pool, model, view.Machine)}";
            }
        }
        if (view.OldModelBytes is > 0 and { } old) yield return $"The cache holds {Words.Bytes(old)} that no model here uses now: taiverns worker model clean removes it.";
    }

    /// <summary>
    /// A need, in words: how many quests, what they ask for, what this peon lacks to take them, and whether they wait for
    /// their quest giver too. <paramref name="downloads"/>: whether the peon downloads a quest's model by itself, as with
    /// --yes. <paramref name="machine"/>: where known, what it has of what they require, where it falls short.
    /// </summary>
    public static string Need(string pool, NeedView need, bool downloads = false, Machine? machine = null)
    {
        var what = $"{Count(need.Quests, "quest")} of {need.Kind}{(need.Model is { } model ? $" with {model}" : "")}{Requires(need.Requirements)}";
        var (them, they) = need.Quests == 1 ? ("it", "it") : ("them", "they");
        var lack = need.Lack switch
        {
            Lack.PluginOff => $"turn on {need.Plugin}",
            Lack.ModelNotCached => downloads ? $"{need.Model?.Name} isn't all in the cache: {Words.Bytes(Left(need))} to fetch, which the peon does as it takes one, or ahead with taiverns worker model fetch {need.Model} --pool {pool}"
                : $"{need.Model?.Name} isn't all in the cache, and the peon takes {them} once it is: {Words.Bytes(Left(need))} to fetch, with taiverns worker model fetch {need.Model} --pool {pool}, or on the peon's page",
            Lack.PluginTooOld => $"it needs {need.Plugin} {need.PluginVersion} or newer: a newer taiverns worker has it",
            Lack.NoPlugin => need.Plugin is null ? $"no plugin built in runs {need.Kind}" : $"{need.Plugin} isn't built in, or doesn't run {need.Kind}",
            Lack.CantRunHere => $"{need.Plugin} can't run on this machine",
            Lack.Requirements => machine is null ? $"this machine doesn't meet what {they} require{(need.Quests == 1 ? "s" : "")}" : $"this machine falls short: {Unmet(machine, need.Requirements)}",
            Lack.ClientAway => $"{they} wait{(need.Quests == 1 ? "s" : "")} for {GiverOf(need.Quests)} to come back online and hand over the files",
            _ => $"nothing: {they} wait{(need.Quests == 1 ? "s" : "")} {(need.Quests == 1 ? "its" : "their")} turn",
        };
        return $"{what}: {lack}{AlsoAway(need)}.";
    }

    /// <summary>For a need that lacks more than its quest giver, which of its quests wait for their quest giver too; else nothing.</summary>
    private static string AlsoAway(NeedView need)
    {
        if (need.Away == 0 || need.Lack == Lack.ClientAway) return "";
        var who = need.Away == need.Quests ? (need.Quests == 1 ? "it" : "they") : $"{need.Away} of them";
        return $"; {who} also wait{(need.Away == 1 ? "s" : "")} for {GiverOf(need.Away)} to come back online and hand over the files";
    }

    private static string GiverOf(int quests) => quests == 1 ? "its quest giver" : "their quest givers";

    /// <summary>
    /// What the machine has of what <paramref name="requirements"/> ask, where it falls short, as the server matches them, by
    /// the machine's totals: its RAM, and its GPUs that run what they ask, if they name it.
    /// </summary>
    public static string Unmet(Machine machine, Requirements requirements)
    {
        var parts = new List<string>();
        if (requirements.RamGb is { } ram && machine.RamTotalGb < ram) parts.Add(string.Create(CultureInfo.InvariantCulture, $"it has {machine.RamTotalGb:0.#} GB of RAM"));
        if (requirements.Gpu is not null || requirements.VramGb is not null)
        {
            var fitting = machine.Gpus.Where(gpu => requirements.Gpu is not { } backends || gpu.Backends.Any(backends.Contains)).ToList();
            if (machine.Gpus.Count == 0) parts.Add("it has no GPU");
            else if (fitting.Count == 0) parts.Add($"its GPUs run {string.Join(", ", machine.Gpus.SelectMany(gpu => gpu.Backends).Distinct())}");
            else if (requirements.VramGb is { } vram && fitting.MaxBy(gpu => gpu.VramTotalGb) is { } biggest && biggest.VramTotalGb < vram)
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"its biggest {(requirements.Gpu is { } named ? $"{string.Join(" or ", named)} " : "")}GPU, {biggest.Name}, has {biggest.VramTotalGb:0.#} GB of VRAM"));
        }
        return string.Join(", and ", parts);
    }

    /// <summary>A tAIvern for people to read: its name, with its id, which the command line takes; its id alone where its name isn't known.</summary>
    public static string Label(PoolView pool) => ServedPools.FullLabel(pool.Pool, pool.Name);

    public static string Model(string pool, ModelView model, Machine? machine = null)
    {
        var cached = model.Here ? "in the cache" : model.InCache > 0 ? $"{Words.Bytes(model.InCache)} of it in the cache" : "not in the cache";
        var lack = model.Lack switch
        {
            Lack.PluginOff => $"; turn on {model.Plugin} to run it",
            Lack.ModelNotCached => $"; fetch it ahead with taiverns worker model fetch {model.Name} --pool {pool}",
            Lack.PluginTooOld => $"; it needs {model.Plugin} {model.PluginVersion} or newer",
            Lack.NoPlugin => $"; {model.Plugin} isn't built in",
            Lack.CantRunHere => $"; {model.Plugin} can't run on this machine",
            Lack.Requirements => machine is null || model.Requirements is null ? "; this machine doesn't meet what it requires" : $"; this machine doesn't meet what it requires{Requires(model.Requirements)}: {Unmet(machine, model.Requirements)}",
            _ => "",
        };
        return $"{model.Name}@{model.Version}, on {model.Plugin}, for {string.Join(", ", model.Kinds)}: {Words.Bytes(model.Size)}, {cached}{(model.Waiting > 0 ? $", {Count(model.Waiting, "quest")} waiting" : "")}{lack}.";
    }

    /// <summary>An engine in words: its release, the build for this machine and why, and whether it is here or how much there is to download.</summary>
    public static string Engine(EngineView engine)
    {
        if (engine.Own) return $"Its engine: a build of {engine.Engine} of your own, in {engine.Folder}, at your own risk.";
        if (engine.Build is not { } build) return $"Its engine, {engine.Engine} {engine.Release}: {engine.Why}.";
        var here = engine.Ready ? "on this machine" : $"{Words.Bytes(build.Size)} to download{(engine.Downloaded > 0 ? $", {Words.Bytes(engine.Downloaded)} of it here already" : "")}";
        var others = engine.Others.Count == 0 ? "" : $" Smaller builds that would run here: {string.Join(", ", engine.Others.Select(other => $"{other.Name} ({other.Label}, {Words.Bytes(other.Size)})"))}.";
        return $"Its engine, {engine.Engine} {engine.Release}: the {build.Label} build ({build.Name}), {engine.Why}: {here}.{others}{(engine.Update is { } update ? $" {engine.Engine} {update.Release} is out, {Words.Bytes(update.Size)} to download: the peon's page updates it." : "")}";
    }

    /// <summary>
    /// What a first start says before it asks: that no plugin is on, what the quests waiting in the peon's tAIverns need that
    /// one of <paramref name="candidates"/> would give once installed, and, where there are several, the plugins it can run.
    /// </summary>
    public static IEnumerable<string> FirstStart(SetupView? view, IReadOnlyList<PluginView> candidates)
    {
        yield return "No plugins are turned on yet, so this peon takes no quests.";
        var wanted = Wanted(view, candidates);
        if (wanted.Count > 0)
        {
            yield return "Quests waiting in your tAIverns need:";
            foreach (var (pool, need) in wanted) yield return $"  {need.Plugin}, for {Count(need.Quests, "quest")} of {need.Kind}{(need.Model is { } model ? $" with {model}" : "")}{Requires(need.Requirements)}, in {Label(pool)}";
        }
        else if (view is { Pools.Count: > 0 })
            yield return view.Pools.All(pool => pool.Error is not null) ? "The server didn't say what the quests waiting in your tAIverns need."
                : view.Pools.Sum(pool => pool.Waiting) == 0 ? "No quests are waiting in your tAIverns now."
                : "None of the quests waiting in your tAIverns needs a plugin that runs on this machine.";
        if (candidates.Count > 1)
        {
            yield return "Plugins that run on this machine:";
            foreach (var plugin in candidates) yield return $"  {plugin.Name}: {string.Join(", ", plugin.Kinds)}";
        }
    }

    /// <summary>
    /// The models of waiting quests that one of <paramref name="plugins"/> runs, and whose files aren't all in the cache: one
    /// for each model version of each tAIvern, with how much of it is left to download, how many quests wait for it, and how
    /// many of those wait for their quest giver too.
    /// </summary>
    public static List<ModelToFetch> ModelsToFetch(SetupView? view, IReadOnlyCollection<string> plugins) =>
        view is null ? [] : view.Pools.SelectMany(pool => pool.Needs
            .Where(need => need is { Lack: Lack.ModelNotCached, Model: not null, Plugin: { } plugin } && plugins.Contains(plugin))
            .GroupBy(need => need.Model!)
            .Select(same => new ModelToFetch(pool.Pool, same.Key, Left(same.First()), same.Sum(need => need.Quests), same.Sum(need => need.Away)))).ToList();

    /// <summary>
    /// What a start says of the quests waiting in the peon's tAIverns: for each tAIvern, how many, and what they need that
    /// this peon lacks, as <c>taiverns worker models</c> says it; or that none waits.
    /// </summary>
    public static IEnumerable<string> Waiting(SetupView view)
    {
        if (view.Pools.Count == 0) yield break;
        foreach (var pool in view.Pools)
        {
            if (pool.Error is { } error)
            {
                yield return $"{Label(pool)}: the server didn't show its waiting quests: {error}";
                continue;
            }
            if (pool.Waiting == 0) continue;
            yield return $"{Label(pool)}: {Count(pool.Waiting, "quest")} waiting.";
            foreach (var need in pool.Needs) yield return $"  {Need(pool.Pool, need, view.DownloadsModels, view.Machine)}";
        }
        if (view.Pools.All(pool => pool.Error is null && pool.Waiting == 0)) yield return $"No quests are waiting in {string.Join(", ", view.Pools.Select(Label))} now: the peon takes the next as it comes.";
    }

    /// <summary>The question that fetches a model ahead: how many waiting quests need it, and whether they wait for their quest giver too. The yes says its size.</summary>
    public static string FetchQuestion(ModelToFetch model) =>
        $"Fetch {model.Model} now? {Count(model.Quests, "waiting quest")} {(model.Quests == 1 ? "needs" : "need")} it{(model.Away == model.Quests ? $", once {GiverOf(model.Quests)} {(model.Quests == 1 ? "is" : "are")} back online" : "")}.";

    /// <summary>How much of a need's model is left to download.</summary>
    private static long Left(NeedView need) => Math.Max(0, (need.ModelSize ?? 0) - (need.ModelInCache ?? 0));

    /// <summary>The needs of waiting quests that one of <paramref name="plugins"/> would meet once on, each with its tAIvern.</summary>
    public static List<(PoolView Pool, NeedView Need)> Wanted(SetupView? view, IReadOnlyList<PluginView> plugins) =>
        view is null ? [] : view.Pools.SelectMany(pool => pool.Needs.Where(need => need.Lack == Lack.PluginOff && plugins.Any(plugin => plugin.Name == need.Plugin)).Select(need => (pool, need))).ToList();

    /// <summary>The question that installs a plugin: what it runs, and how many waiting quests need it.</summary>
    public static string InstallQuestion(PluginView plugin, SetupView? view)
    {
        var waiting = Wanted(view, [plugin]).Sum(wanted => wanted.Need.Quests);
        return $"Install {plugin.Name}? It runs {string.Join(", ", plugin.Kinds)}{(waiting == 0 ? "" : $", and {Count(waiting, "waiting quest")} {(waiting == 1 ? "needs" : "need")} it")}.";
    }

    /// <summary>
    /// The answers that install a plugin, each a yes: one for each build of its engine that runs here, where it isn't on the
    /// machine yet; else one, as its engine is here, of the person's own, or it has none.
    /// </summary>
    public static IReadOnlyList<Install> Installs(PluginView plugin) => plugin.Engine is { Build: { } build, Ready: false, Own: false } engine
        ? Builds(build, engine.Why, engine.Others, engine.Downloaded)
        : [new Install(null, new MenuOption(plugin.Engine is { Ready: true, Own: false } ? "Yes: its engine is on this machine already" : "Yes"))];

    /// <summary>
    /// A yes for each build of an engine to download: <paramref name="build"/>, the one for this machine, recommended where
    /// <paramref name="others"/> could be had instead, with how much of it is left to download; then the others, each with its size.
    /// </summary>
    public static IReadOnlyList<Install> Builds(EngineOffer build, string why, IReadOnlyList<EngineOffer> others, long downloaded)
    {
        var left = downloaded > 0 ? $"{Words.Bytes(build.Size - downloaded)} of {Words.Bytes(build.Size)} left to download" : $"{Words.Bytes(build.Size)} to download";
        var first = new MenuOption($"Yes, with the {build.Label} build of its engine, {(others.Count > 0 ? "recommended " : "")}{why}: {left}");
        return [new Install(build.Name, first), .. others.Select(other => new Install(other.Name, new MenuOption($"Yes, with the {other.Label} build of its engine: {Words.Bytes(other.Size)} to download")))];
    }

    /// <summary>A quest's requirements in words, after a comma; nothing where it has none.</summary>
    public static string Requires(Requirements requirements)
    {
        var parts = new List<string>();
        if (requirements.Gpu is { Count: > 0 } gpu) parts.Add($"a GPU with {string.Join(" or ", gpu)}");
        if (requirements.VramGb is { } vram) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{vram:0.#} GB of VRAM"));
        if (requirements.RamGb is { } ram) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{ram:0.#} GB of RAM"));
        return parts.Count == 0 ? "" : $", needing {string.Join(", ", parts)}";
    }

    private static string Count(int count, string what) => count == 1 ? $"1 {what}" : $"{count} {what}s";
}

/// <summary>A yes that installs a plugin: the build of its engine it downloads, or null where it downloads none.</summary>
public sealed record Install(string? Build, MenuOption Option);

/// <summary>A model that waiting quests need, not all in the cache: its tAIvern, how much of it is left to download, how many quests wait for it, and how many of those wait for their quest giver too.</summary>
public sealed record ModelToFetch(string Pool, ModelRef Model, long Left, int Quests, int Away = 0);
