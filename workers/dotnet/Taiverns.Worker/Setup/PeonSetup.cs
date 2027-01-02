using System.Net.Http.Headers;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Setup;

/// <summary>A change to the peon's setup that can't be made, and why.</summary>
public sealed class SetupException(string message, SetupProblem problem) : Exception(message)
{
    public SetupProblem Problem { get; } = problem;
}

/// <summary>A plugin the watchdog starts the peon with, and its engine, ready on the machine; none for a plugin without one.</summary>
public sealed record Planned(IPlugin Plugin, ReadyEngine? Engine);

public enum SetupProblem
{
    /// <summary>No plugin, tAIvern or model by that name.</summary>
    NotFound,
    /// <summary>It can't be done on this machine, or now: a plugin that can't run here, an engine not downloaded.</summary>
    Refused,
    /// <summary>The same change is being made already.</summary>
    Busy,
    /// <summary>What it changes was changed elsewhere since the page that asks for it showed it.</summary>
    Stale,
}

/// <summary>
/// The peon's setup, as its page and <c>taiverns worker plugin|plugins|models|model</c> change and show it (CONTEXT.md,
/// decision 48): the plugins turned on, kept in <c>plugins.json</c>; their engines; and its tAIverns' models and waiting
/// quests, read from the server with the peon's own key, and its cache of model files, which it fills ahead.
/// </summary>
/// <param name="identity">The peon's server and key; null where it has none yet, and only the plugins are shown. Its tAIverns are those the key has joined, read from the server (CONTEXT.md, decision 60), not those kept with it.</param>
/// <param name="urlAuthorization">What to send to a model file's own url, such as a model hub's token.</param>
public sealed class PeonSetup(IReadOnlyList<IPlugin> plugins, Machine machine, EngineStore store, FileInfo choicesFile, SavedWorker? identity, ModelCache cache, HttpClient http, Func<Uri, AuthenticationHeaderValue?>? urlAuthorization = null)
{
    private readonly Lock gate = new();
    private readonly SemaphoreSlim reading = new(1, 1);
    private readonly HashSet<string> busy = [];
    /// <summary>How the change that fetches a model is held, before the model's name.</summary>
    private const string Fetching = "model ";
    private (DateTimeOffset At, IReadOnlyList<PoolRead> Pools, string? Note)? lastRead;
    /// <summary>The tAIverns the key served when the server last said, for when it doesn't answer.</summary>
    private IReadOnlyList<string> known = [];
    /// <summary>The names of the tAIverns read, by id, as the server last said them: kept when what it said is forgotten.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> names = new();

    /// <summary>What the setup says of a machine that has no key yet.</summary>
    public const string NotAPeon = "This machine isn't a peon of any tAIvern yet: join one with taiverns worker join <link>.";

    /// <summary>How long what the server said is used again before it is asked again.</summary>
    public TimeSpan Fresh { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>A pick among the tAIverns the key has joined, as <c>--pool</c> names them on the command line; null for all of them.</summary>
    public IReadOnlyList<string>? Only { get; init; }

    /// <summary>Why no tAIvern is shown, as of the last read: no key yet, a key that has joined none, refused, or a server that didn't answer; null while some are.</summary>
    public string? PoolsNote => identity is null ? NotAPeon : lastRead?.Note;

    public IReadOnlyList<IPlugin> Plugins => plugins;

    public Machine Machine => machine;

    public ModelCache Cache => cache;

    public SavedWorker? Identity => identity;

    /// <summary>The newest releases of the engines that have updates of their own, asked for as the setup is shown.</summary>
    public EngineUpdates Updates { get; init; } = new(http);

    /// <summary>The plugins turned on, as saved; null when nobody has chosen yet.</summary>
    public PluginChoices? Saved() => PluginChoices.Load(choicesFile);

    public IPlugin? Plugin(string name) => plugins.FirstOrDefault(plugin => PluginNames.Of(plugin) == name);

    /// <summary>The release of a plugin's engine this peon uses, or would once the plugin is on.</summary>
    public EngineRelease ReleaseOf(IEnginePlugin plugin, ChosenPlugin? chosen) => EngineUpdates.ReleaseOf(plugin, chosen, Updates.Newest(plugin));

    /// <summary>
    /// The build of a plugin's engine for this machine: the one named, kept for the plugin or asked for, where the release has
    /// it; else the one chosen for the machine's GPUs, unless that one isn't on the machine and another that runs here is, as
    /// after the plugin was turned off, which then needs no download. <paramref name="of"/>: of this release, and not the one the peon uses.
    /// </summary>
    public EngineChoice ChoiceFor(IEnginePlugin plugin, string? build, string why = "as chosen for this peon", EngineRelease? of = null)
    {
        var name = PluginNames.Of(plugin);
        var release = of ?? ReleaseOf(plugin, Saved()?.Of(name));
        if (build is not null)
        {
            try { return EngineChooser.Choose(release, Platform.Current, machine.Gpus, build) with { Why = why }; }
            catch (EngineException) { }
        }
        var choice = EngineChooser.Choose(release, Platform.Current, machine.Gpus);
        if (choice.Build is { } best && store.Find(name, release, best) is null && release.For(Platform.Current!).FirstOrDefault(other => other != best && EngineChooser.RunsHere(release, other, machine.Gpus) && store.Find(name, release, other) is not null) is { } here)
            return EngineChooser.Choose(release, Platform.Current, machine.Gpus, here.Name) with { Why = "as it is on this machine already" };
        return choice;
    }

    /// <summary>
    /// The plugins kept that can run here and whose engines are on the machine, each with its engine, in the order kept: those
    /// the watchdog starts the peon with, as they change, whichever copy of the worker changed them. An engine is the build
    /// <see cref="ChoiceFor"/> picks, found in the engines' folders, or a build of the person's own. <paramref name="builds"/>
    /// and <paramref name="ownEngines"/>, by plugin, are those the command line gives, which come before those kept.
    /// <paramref name="log"/> hears why each other plugin kept stays off.
    /// </summary>
    public List<Planned> PlanStart(PluginChoices chosen, IReadOnlyDictionary<string, string> builds, IReadOnlyDictionary<string, string> ownEngines, Logger log)
    {
        var plan = new List<Planned>();
        foreach (var plugin in chosen.On.Select(kept => Plugin(kept.Name)).OfType<IPlugin>())
        {
            var name = PluginNames.Of(plugin);
            if (!plugin.CanRunOn(machine)) continue;
            if (plugin is not IEnginePlugin engine)
            {
                plan.Add(new Planned(plugin, null));
                continue;
            }
            if ((ownEngines.GetValueOrDefault(name) ?? chosen.Of(name)?.Engine) is { } own)
            {
                if (Directory.Exists(own)) plan.Add(new Planned(plugin, new ReadyEngine(new DirectoryInfo(own), null)));
                else log($"{name} stays off: its engine of your own, in {own}, isn't there.", Tone.Warning);
                continue;
            }
            var release = ReleaseOf(engine, chosen.Of(name));
            var choice = ChoiceFor(engine, builds.GetValueOrDefault(name) ?? chosen.Of(name)?.Build, of: release);
            if (choice.Build is { } build && store.Find(name, release, build) is { } folder) plan.Add(new Planned(plugin, new ReadyEngine(folder, build)));
            else log($"{name} stays off: its engine isn't on this machine. Turn it on on the peon's page, or with taiverns worker plugin on {name}, which downloads it.", Tone.Warning);
        }
        return plan;
    }

    /// <summary>Each engine plugin's engine on this machine, with the build chosen for it.</summary>
    public IReadOnlyDictionary<string, EngineView> Engines(PluginChoices choices)
    {
        var views = new Dictionary<string, EngineView>();
        foreach (var plugin in plugins.OfType<IEnginePlugin>())
        {
            var name = PluginNames.Of(plugin);
            var chosen = choices.Of(name);
            var release = ReleaseOf(plugin, chosen);
            if (chosen?.Engine is { } own)
            {
                views[name] = new EngineView(release.Engine, release.Tag, null, "a build of your own, at your own risk", Directory.Exists(own), 0, [], own, Own: true);
                continue;
            }
            var choice = ChoiceFor(plugin, chosen?.Build, of: release);
            var folder = choice.Build is { } build ? store.Find(name, release, build) : null;
            views[name] = new EngineView(release.Engine, release.Tag, choice.Build is null ? null : EngineOffer.Of(choice.Build), choice.Why, folder is not null, choice.Build is null ? 0 : store.Downloaded(name, release, choice.Build), choice.Others.Select(EngineOffer.Of).ToList(), folder?.FullName, Update: UpdateOf(plugin, chosen));
        }
        return views;
    }

    /// <summary>The newer release of a plugin's engine to offer, with how much of it there is to download; null where there is none for this machine.</summary>
    private EngineUpdate? UpdateOf(IEnginePlugin plugin, ChosenPlugin? chosen)
    {
        if (Updates.UpdateOf(plugin, chosen) is not { } newer || ((IUpdatedEngine)plugin).ReleaseOf(newer) is not { } release) return null;
        return ChoiceFor(plugin, chosen?.Build, of: release).Build is { } build ? new EngineUpdate(newer.Tag, build.Size - store.Downloaded(PluginNames.Of(plugin), release, build)) : null;
    }

    /// <summary>Whether the peon this setup is for downloads the model of a quest it takes by itself, as with --yes; the view says so.</summary>
    public bool DownloadsModels { get; init; }

    /// <summary>The view, with what the server said, asked again once it is older than <see cref="Fresh"/>.</summary>
    /// <param name="inUse">The files the peon needs now, which count as no old model's.</param>
    public async Task<SetupView> ViewAsync(IReadOnlySet<string>? running, SetupApplies applies, CancellationToken cancellation, IReadOnlyList<string>? inUse = null)
    {
        var saved = Saved();
        var choices = saved ?? PluginChoices.None;
        var asking = Updates.AskAsync(plugins.OfType<IUpdatedEngine>().Where(plugin => plugin.CanRunOn(machine)), cancellation);
        var pools = await ReadPoolsAsync(cancellation);
        await asking;
        var files = cache.Files().ToHashSet();
        return new SetupPlanner(plugins, machine, choices, Engines(choices)).Plan(pools, (sha256, size) => files.Contains(sha256) ? size : cache.BytesOf(sha256, size), running, saved is not null, applies) with { DownloadsModels = DownloadsModels, CacheFolder = cache.Folder.FullName, PoolsNote = pools.Count == 0 ? PoolsNote : null, OldModelBytes = Needed(pools, inUse) is { } needed ? cache.BytesBut(needed) : null };
    }

    /// <summary>The files no one may remove as an old model's: those its tAIverns' models need, and those in use; null where that isn't known, as with only some of its tAIverns shown.</summary>
    private IReadOnlySet<string>? Needed(IReadOnlyList<PoolRead> pools, IReadOnlyList<string>? inUse) =>
        Only is null && SetupPlanner.NeededFiles(pools) is { } needed ? needed.Concat(inUse ?? []).ToHashSet(StringComparer.Ordinal) : null;

    /// <summary>
    /// Deletes from the cache the files that no model of the peon's tAIverns needs as it is now, nor the peon, <paramref name="inUse"/>,
    /// and returns the bytes freed: those of older versions, and of models taken away. Refused while a tAIvern doesn't answer, or a model is being
    /// fetched, which may be an older version.
    /// </summary>
    public async Task<long> RemoveOldModelsAsync(IReadOnlyList<string> inUse, CancellationToken cancellation)
    {
        Forget();
        var needed = Needed(await ReadPoolsAsync(cancellation), inUse) ?? throw new SetupException(PoolsNote ?? "What is old can't be told while one of this peon's tAIverns doesn't answer: its models may need the files. Try again once it does.", SetupProblem.Refused);
        lock (gate) if (busy.Any(what => what.StartsWith(Fetching, StringComparison.Ordinal))) throw new SetupException("A model is being fetched: remove the old ones once it is here.", SetupProblem.Busy);
        return cache.RemoveAllBut(needed);
    }

    /// <summary>The plugins alone, as the view has them, without asking the server.</summary>
    public IReadOnlyList<PluginView> PluginViews(IReadOnlySet<string>? running = null)
    {
        var saved = Saved();
        var choices = saved ?? PluginChoices.None;
        return new SetupPlanner(plugins, machine, choices, Engines(choices)).Plan([], (_, _) => 0, running, saved is not null, SetupApplies.NextStart).Plugins;
    }

    /// <summary>What the server says of each of the tAIverns the peon's key has joined (or the pick of them): their names, their models, and their waiting quests.</summary>
    public async Task<IReadOnlyList<PoolRead>> ReadPoolsAsync(CancellationToken cancellation)
    {
        if (identity is null) return [];
        await reading.WaitAsync(cancellation);
        try
        {
            if (lastRead is { } last && DateTimeOffset.UtcNow - last.At < Fresh) return last.Pools;
            var (served, note) = await ReadServedAsync(identity, cancellation);
            var pools = await Task.WhenAll(served.Select(pool => ReadPoolAsync(new Api(identity.Server, pool, identity.Key, http), cancellation)));
            foreach (var pool in pools) if (pool.Name is { } name) names[pool.Pool] = name;
            lastRead = (DateTimeOffset.UtcNow, pools, note);
            return pools;
        }
        finally { reading.Release(); }
    }

    /// <summary>The tAIverns shown: those the key has joined, as the server says them, or the pick of them; with why there are none, when there are none.</summary>
    private async Task<(IReadOnlyList<string> Pools, string? Note)> ReadServedAsync(SavedWorker identity, CancellationToken cancellation)
    {
        List<string> Picked(IReadOnlyList<string> served) => Only is null ? served.ToList() : served.Where(Only.Contains).ToList();
        try
        {
            known = await ServedPools.ReadAsync(identity.Server, identity.Key, http, cancellation);
            var pools = Picked(known);
            return (pools, pools.Count > 0 ? null : known.Count == 0 ? ServedPools.None : $"This peon doesn't serve {string.Join(" or ", Only!)}: it serves {string.Join(", ", known)}.");
        }
        catch (Exception refused) when (ServedPools.IsRefusal(refused)) { return ([], ServedPools.Refused); }
        catch (Exception error) when (Unanswered(error, cancellation))
        {
            var pools = Picked(known);
            return (pools, pools.Count > 0 ? null : $"{ServedPools.Unanswered(error)}: {error.Message}");
        }
    }

    /// <summary>How a line names a tAIvern: by its name, as the server last said it, or by its id where it hasn't.</summary>
    public string Label(string pool) => ServedPools.Label(pool, names.GetValueOrDefault(pool));

    /// <summary>The ids of the tAIverns shown (<see cref="ReadPoolsAsync"/>); refused, with why, when there are none.</summary>
    public async Task<IReadOnlyList<string>> ServedPoolsAsync(CancellationToken cancellation)
    {
        var pools = await ReadPoolsAsync(cancellation);
        if (pools.Count == 0) throw new SetupException(PoolsNote ?? ServedPools.None, SetupProblem.NotFound);
        return pools.Select(pool => pool.Pool).ToList();
    }

    private static async Task<PoolRead> ReadPoolAsync(Api api, CancellationToken cancellation)
    {
        var name = await ServedPools.NameAsync(api, cancellation);
        IReadOnlyList<Model> models;
        try { models = await api.SendAsync<IReadOnlyList<Model>>(HttpMethod.Get, api.PoolPath("/models"), null, cancellation); }
        catch (Exception error) when (Unanswered(error, cancellation)) { return new PoolRead(api.Pool, [], null, error.Message, name); }
        try { return new PoolRead(api.Pool, models, await api.SendAsync<QueueView>(HttpMethod.Get, api.PoolPath("/queue"), null, cancellation), Name: name); }
        catch (Exception error) when (Unanswered(error, cancellation)) { return new PoolRead(api.Pool, models, null, error.Message, name); }
    }

    private static bool Unanswered(Exception error, CancellationToken cancellation) => error is TaivernsException or HttpRequestException || error is TaskCanceledException && !cancellation.IsCancellationRequested;

    /// <summary>Forgets what the server said, so that the next view asks again: after a model is fetched, or a plugin turned on.</summary>
    public void Forget()
    {
        lastRead = null;
    }

    /// <summary>
    /// Turns a plugin on: with an engine, once its build is on the machine, which <paramref name="setup"/> gets ready, asking
    /// for a yes unless <paramref name="approved"/>; a build of the person's own in <paramref name="ownEngine"/>, as given.
    /// The build is saved where it isn't the one chosen for the machine. Returns false where the engine didn't come, and the
    /// plugin stays off. One change of a plugin at a time, and, given the <paramref name="revision"/> of the choice it was made
    /// from, only where that is still the plugin's. An unsafe plugin is refused unless the person was told why it is unsafe, and
    /// said yes to it: <paramref name="warned"/>.
    /// </summary>
    public async Task<bool> TurnOnAsync(string name, string? build, string? ownEngine, EngineSetup setup, bool approved, CancellationToken cancellation, string? revision = null, bool warned = false)
    {
        if (Plugin(name) is not { } plugin) throw new SetupException($"No plugin is built in by the name {name}: built in are {string.Join(", ", plugins.Select(PluginNames.Of))}.", SetupProblem.NotFound);
        if (!plugin.CanRunOn(machine)) throw new SetupException($"{name} can't run on this machine: {plugin.WhyNotOn(machine)}.", SetupProblem.Refused);
        if (!warned && UnsafePlugins.Warning(plugin) is { } warning) throw new SetupException($"{name} is unsafe, and stays off until you say that you turn it on all the same. {warning}", SetupProblem.Refused);
        using var held = Hold($"plugin {name}", $"{name} is being turned on or off already.");
        ThrowIfStale(name, revision);
        var chosen = new ChosenPlugin(name);
        if (plugin is IEnginePlugin engine)
        {
            if (ownEngine is not null)
            {
                if (!Directory.Exists(ownEngine)) throw new SetupException($"No such folder: {ownEngine}, given as {name}'s engine.", SetupProblem.NotFound);
                chosen = chosen with { Engine = Path.GetFullPath(ownEngine) };
            }
            else
            {
                var kept = Saved()?.Of(name);
                var release = ReleaseOf(engine, kept);
                var choice = ChoiceFor(engine, build ?? kept?.Build, of: release);
                if (build is not null && choice.Build?.Name != build) throw new SetupException($"{release.Engine} {release.Tag} has no build {build} for this machine.", SetupProblem.NotFound);
                if (await setup.ReadyAsync(name, release, choice, cancellation, approved) is null) return false;
                if (choice.Build is { } got && got != EngineChooser.Choose(release, Platform.Current, machine.Gpus).Build) chosen = chosen with { Build = got.Name };
                if (engine is IUpdatedEngine updated) chosen = chosen with { Release = EngineUpdates.InUse(updated, kept, Updates.Newest(updated)) };
            }
        }
        lock (gate) (Saved() ?? PluginChoices.None).With(chosen).Save(choicesFile);
        return true;
    }

    /// <summary>
    /// Moves the engine of a plugin that is on to the newer release the setup offers, <paramref name="tag"/>, once its build is on the machine,
    /// which <paramref name="setup"/> gets ready; until then the peon goes on with the one it has. Of the engine's releases, the new one
    /// and the one before it stay on the machine. Returns false where the engine didn't come, and nothing changes.
    /// </summary>
    public async Task<bool> UpdateEngineAsync(string name, string tag, EngineSetup setup, CancellationToken cancellation)
    {
        if (Plugin(name) is not IUpdatedEngine plugin) throw new SetupException($"No plugin by the name {name} has an engine with updates of its own.", SetupProblem.NotFound);
        using var held = Hold($"plugin {name}", $"{name} is being changed already.");
        if (Saved()?.Of(name) is not { } chosen || Updates.UpdateOf(plugin, chosen) is not { } newer || newer.Tag != tag) throw new SetupException($"{name} has no update to {tag} now: see how it is now, and choose again.", SetupProblem.Stale);
        var release = ReleaseOf(plugin, chosen with { Release = newer });
        if (await setup.ReadyAsync(name, release, ChoiceFor(plugin, chosen.Build, of: release), cancellation, approved: true) is null) return false;
        lock (gate)
        {
            // Another copy of the worker may have turned it off meanwhile: an update never turns a plugin on.
            if (Saved() is not { } now || now.Of(name) != chosen) throw new SetupException($"{name} was changed elsewhere while its update came.", SetupProblem.Stale);
            now.With(chosen with { Release = newer }).Save(choicesFile);
        }
        store.KeepOnly(name, [newer.Tag, EngineUpdates.InUse(plugin, chosen).Tag]);
        return true;
    }

    /// <summary>Throws <see cref="SetupException"/> where a plugin is no longer chosen as it was at <paramref name="revision"/>; null for any.</summary>
    private void ThrowIfStale(string name, string? revision)
    {
        if (revision is not null && (Saved() ?? PluginChoices.None).RevisionOf(name) != revision) throw new SetupException($"{name} was changed elsewhere since this page showed it: see how it is now, and choose again.", SetupProblem.Stale);
    }

    /// <summary>Turns a plugin off; given a <paramref name="revision"/>, as <see cref="TurnOnAsync"/> takes it. Its engine stays on the machine.</summary>
    public void TurnOff(string name, string? revision = null)
    {
        if (Plugin(name) is null) throw new SetupException($"No plugin is built in by the name {name}.", SetupProblem.NotFound);
        using var held = Hold($"plugin {name}", $"{name} is being turned on or off already.");
        ThrowIfStale(name, revision);
        lock (gate) (Saved() ?? PluginChoices.None).Without(name).Save(choicesFile);
    }

    /// <summary>A model version of one of the peon's tAIverns: the version named, or the model's current one.</summary>
    public async Task<ModelVersion> FindVersionAsync(string pool, string name, int? version, CancellationToken cancellation)
    {
        if (identity is null) throw new SetupException(NotAPeon, SetupProblem.NotFound);
        var served = await ServedPoolsAsync(cancellation);
        if (!served.Contains(pool)) throw new SetupException($"This peon doesn't serve {pool}: it serves {string.Join(", ", served)}.", SetupProblem.NotFound);
        var api = new Api(identity.Server, pool, identity.Key, http);
        var path = api.PoolPath($"/models/{Uri.EscapeDataString(name)}");
        try { return version is { } number ? await api.SendAsync<ModelVersion>(HttpMethod.Get, $"{path}/versions/{number}", null, cancellation) : (await api.SendAsync<Model>(HttpMethod.Get, path, null, cancellation)).Current; }
        catch (TaivernsException missing) when (missing.Status == System.Net.HttpStatusCode.NotFound) { throw new SetupException($"{Label(pool)} has no model {name}{(version is null ? "" : $" at version {version}")}.", SetupProblem.NotFound); }
    }

    /// <summary>
    /// Fills the cache with a model version's files ahead of its quests, from their own url or the tAIvern's files, as the peon
    /// would when it takes one; the peon tells the tAIverns once they are there. <paramref name="progress"/> hears how many of
    /// the version's bytes are in the cache. One fetch of a version at a time. <paramref name="inUse"/> gives the files the peon
    /// needs now, which are never evicted to make room: where the version doesn't fit beside them, the fetch fails.
    /// </summary>
    public async Task FetchAsync(string pool, ModelVersion version, Action<long> progress, CancellationToken cancellation, Func<IReadOnlyList<string>>? inUse = null)
    {
        if (identity is null) throw new SetupException("This machine isn't a peon of any tAIvern yet.", SetupProblem.NotFound);
        using var held = Hold($"{Fetching}{pool}/{version.Name}@{version.Version}", $"{version.Name}@{version.Version} is being fetched already.");
        var api = new Api(identity.Server, pool, identity.Key, http);
        await ModelFetcher.FetchAsync(cache, version, file => file.Url is { } url ? UrlRequest(new Uri(url)) : api.Request(HttpMethod.Get, api.PoolPath($"/files/{file.Sha256}?redirect=1")), http, progress, cancellation, inUse);
        Forget();
    }

    private HttpRequestMessage UrlRequest(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (urlAuthorization?.Invoke(url) is { } authorization) request.Headers.Authorization = authorization;
        return request;
    }

    /// <summary>Holds a change until disposed; throws <see cref="SetupException"/> where the same change is being made.</summary>
    private Held Hold(string what, string message)
    {
        lock (gate)
        {
            if (!busy.Add(what)) throw new SetupException(message, SetupProblem.Busy);
        }
        return new Held(() => { lock (gate) busy.Remove(what); });
    }

    private sealed class Held(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}

/// <summary>Fills a model cache with a model version's files, as a peon's job would, before any job needs them.</summary>
public static class ModelFetcher
{
    /// <summary>
    /// Downloads the version's files the cache lacks, each from <paramref name="request"/>, keeping the version's other files
    /// when room is made, and, when the version names its files, makes its folder of them under those names, as a job would.
    /// <paramref name="progress"/> hears how many of the version's bytes are in the cache. <paramref name="inUse"/>, asked again
    /// before each file, gives more files to keep.
    /// </summary>
    public static async Task FetchAsync(ModelCache cache, ModelVersion version, Func<Client.ModelFile, HttpRequestMessage> request, HttpClient http, Action<long> progress, CancellationToken cancellation, Func<IReadOnlyList<string>>? inUse = null)
    {
        var files = version.Files.DistinctBy(file => file.Sha256).ToList();
        HashSet<string> Keep() => files.Select(file => file.Sha256).Concat(inUse?.Invoke() ?? []).ToHashSet();
        var done = 0L;
        var paths = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var before = done;
            progress(before + cache.BytesOf(file.Sha256, file.Size));
            paths[file.Sha256] = (await cache.EnsureAsync(file.Sha256, file.Size, () => request(file), http, Keep(), cancellation, progress: bytes => progress(before + bytes))).File;
            done += file.Size;
            progress(done);
        }
        if (version.Files.All(file => file.Path is not null)) await cache.LayOutAsync(version.Files.Select(file => new NamedFile(file.Path!, file.Sha256, file.Size, paths[file.Sha256])).ToList(), Keep(), cancellation);
    }
}
