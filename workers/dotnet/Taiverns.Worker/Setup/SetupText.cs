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
            if (plugin.Engine is { } engine) yield return $"    {Engine(engine)}";
        }
        if (!view.Chosen) yield return "Nobody has chosen the plugins yet: the next start of taiverns worker asks.";
        var off = view.Pools.SelectMany(pool => pool.Needs.Where(need => need.Lack == Lack.PluginOff).Select(need => (pool.Pool, Need: need))).ToList();
        if (off.Count > 0)
        {
            yield return "Waiting quests that a plugin turned on would take:";
            foreach (var (pool, need) in off) yield return $"  {pool}: {Need(pool, need)}";
        }
        yield return "Turn one on with taiverns worker plugin on <name>, or off with taiverns worker plugin off <name>.";
    }

    /// <summary>Each tAIvern: what its waiting quests need that this peon lacks, first; then its models, each with how much of it the cache holds.</summary>
    public static IEnumerable<string> Pools(SetupView view)
    {
        if (view.Pools.Count == 0) yield return "This machine isn't a peon of any tAIvern yet: join one with taiverns worker join <link>.";
        foreach (var pool in view.Pools)
        {
            if (pool.Error is { } error && pool.Models.Count == 0)
            {
                yield return $"{pool.Pool}: the server didn't answer: {error}";
                continue;
            }
            yield return $"{pool.Pool}: {Count(pool.Waiting, "quest")} waiting.";
            if (pool.Error is { } queueError) yield return $"  The server didn't show its waiting quests: {queueError}";
            if (pool.Needs.Count > 0)
            {
                yield return "  What they need:";
                foreach (var need in pool.Needs) yield return $"    {Need(pool.Pool, need)}";
            }
            if (pool.Models.Count == 0) yield return "  It has no models.";
            else
            {
                yield return "  Its models:";
                foreach (var model in pool.Models) yield return $"    {Model(pool.Pool, model)}";
            }
        }
    }

    /// <summary>A need, in words: how many quests, what they ask for, and what this peon lacks to take them.</summary>
    public static string Need(string pool, NeedView need)
    {
        var what = $"{Count(need.Quests, "quest")} of {need.Kind}{(need.Model is { } model ? $" with {model}" : "")}{Requires(need.Requirements)}";
        var lack = need.Lack switch
        {
            Lack.PluginOff => $"turn on {need.Plugin}",
            Lack.ModelNotCached => $"{need.Model?.Name} isn't all in the cache: {Words.Bytes(Math.Max(0, (need.ModelSize ?? 0) - (need.ModelInCache ?? 0)))} to fetch, which the peon does as it takes one, or ahead with taiverns worker model fetch {need.Model} --pool {pool}",
            Lack.PluginTooOld => $"it needs {need.Plugin} {need.PluginVersion} or newer: a newer taiverns worker has it",
            Lack.NoPlugin => need.Plugin is null ? $"no plugin built in runs {need.Kind}" : $"{need.Plugin} isn't built in, or doesn't run {need.Kind}",
            Lack.CantRunHere => $"{need.Plugin} can't run on this machine",
            Lack.Requirements => "this machine doesn't meet its requirements",
            Lack.ClientAway => "it waits for its quest giver to come back",
            _ => "nothing: it waits its turn",
        };
        return $"{what}: {lack}.";
    }

    public static string Model(string pool, ModelView model)
    {
        var cached = model.Here ? "in the cache" : model.InCache > 0 ? $"{Words.Bytes(model.InCache)} of it in the cache" : "not in the cache";
        var lack = model.Lack switch
        {
            Lack.PluginOff => $"; turn on {model.Plugin} to run it",
            Lack.ModelNotCached => $"; fetch it ahead with taiverns worker model fetch {model.Name} --pool {pool}",
            Lack.PluginTooOld => $"; it needs {model.Plugin} {model.PluginVersion} or newer",
            Lack.NoPlugin => $"; {model.Plugin} isn't built in",
            Lack.CantRunHere => $"; {model.Plugin} can't run on this machine",
            Lack.Requirements => "; this machine doesn't meet its requirements",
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
        return $"Its engine, {engine.Engine} {engine.Release}: the {build.Label} build ({build.Name}), {engine.Why}: {here}.{others}";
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
