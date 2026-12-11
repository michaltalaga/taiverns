using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Taiverns.Client;
using Taiverns.Client.Transfer;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker;

/// <summary>What a worker needs to run: where the server is, its worker key, the pools it serves, and where it keeps files.</summary>
public sealed record WorkerOptions(Uri Server, string Key, IReadOnlyList<string> Pools, DirectoryInfo Cache)
{
    /// <summary>How much disk the model files may take unless told: 100 GB.</summary>
    public const long DefaultCacheBudgetBytes = 100L * 1024 * 1024 * 1024;

    /// <summary>How much disk the model files may take. When a new one doesn't fit, the least recently used go.</summary>
    public long CacheBudgetBytes { get; init; } = DefaultCacheBudgetBytes;

    /// <summary>What to send to a model file's own url, such as a model hub's token; null for nothing.</summary>
    public Func<Uri, System.Net.Http.Headers.AuthenticationHeaderValue?> UrlAuthorization { get; init; } = _ => null;

    /// <summary>How often a heartbeat goes to each pool. Null: a quarter of the lease the server gives, and at most every 5 seconds.</summary>
    public TimeSpan? HeartbeatInterval { get; init; }

    /// <summary>How long to wait before connecting again after a connection fails or drops.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How often the worker's status goes to its <see cref="IStatusSink"/>, when it has one.</summary>
    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Whether the worker downloads the files of a job's model that it lacks. When false, the pools offer it only jobs whose
    /// model files are all in its cache or among the machine's own: a model comes once a person fetches it ahead, on the
    /// peon's page or with <c>taiverns worker model fetch</c> (DESIGN.md, "The innkeeper"). The command line sets it with --yes.
    /// </summary>
    public bool DownloadsModels { get; init; } = true;

    /// <summary>Folders of model files already on the machine, used in place of downloading a file of the same sha256 (<see cref="LocalModelFiles"/>).</summary>
    public IReadOnlyList<DirectoryInfo> ModelFolders { get; init; } = [];

    /// <summary>How often the worker looks for files that came into its cache by other ways than its own jobs, as when the peon's page fetches a model ahead, to tell the pools.</summary>
    public TimeSpan CacheCheckInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long the worker keeps a job's loot for a quest giver that is away, when the pool has no store to leave it in.</summary>
    public TimeSpan KeepLoot { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How the worker connects directly to a job's quest giver; null never to, and to go through the pool's store.</summary>
    internal DirectOptions? Direct { get; init; } = DirectOptions.Default;
}

/// <summary>
/// A worker (a peon): it keeps a WebSocket open to each pool it serves, takes one job at a time across all of them, runs it
/// through the plugin for its kind, and reports the outcome over HTTP until it is accepted (DESIGN.md, "The peon").
/// Stopping it (cancelling <see cref="RunAsync"/>) is like pulling the plug: its connections drop, its job is not
/// reported, and the job's lease brings it back for another worker; <see cref="RunAsync"/> returns once the job has
/// stopped, as on a cancel, so that nothing the worker started is still at work, in its cache folder or in a plugin, when
/// its caller cleans up after it. Draining it instead ends it once its job is done: it
/// takes no new job, and <see cref="RunAsync"/> returns once the job in hand is reported. Given an <see cref="IStatusSink"/>,
/// it tells it what it is doing, for its page.
/// </summary>
public sealed class TaivernsWorker
{
    /// <summary>The version of the protocol the worker speaks, which it registers with: the server refuses a worker that speaks another. 2: jobs of todos, with their inputs and outputs by hash.</summary>
    public const int Protocol = 2;

    public static string Version { get; } = typeof(TaivernsWorker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    private readonly WorkerOptions options;
    private readonly Machine machine;
    private readonly IMachineProbe probe;
    private readonly IReadOnlyList<IPlugin> plugins;
    private readonly HttpClient http;
    private readonly Action<string> log;
    private readonly IStatusSink? status;
    private readonly IReadOnlyList<EngineLoad> engines;
    private readonly List<PoolConnection> connections;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ModelCache cache;
    private RunningJob? current;
    /// <summary>The task that runs the job in hand, or ran the last one: <see cref="RunAsync"/> returns once it has ended.</summary>
    private Task runningJob = Task.CompletedTask;
    private Holding? loaded;
    private bool draining;
    private CancellationTokenSource? ending;
    private IReadOnlyList<string> declared = [];

    /// <param name="engines">The plugins' engines as loaded, or not, before the worker starts, for its status.</param>
    public TaivernsWorker(WorkerOptions options, IEnumerable<IPlugin> plugins, IMachineProbe? probe = null, HttpClient? http = null, Action<string>? log = null, IStatusSink? status = null, IReadOnlyList<EngineLoad>? engines = null)
    {
        if (options.Pools.Count == 0) throw new ArgumentException("A worker serves at least one pool.", nameof(options));
        this.options = options;
        this.probe = probe ?? new SystemMachineProbe();
        machine = this.probe.Describe();
        this.plugins = plugins.Where(plugin => plugin.CanRunOn(machine)).ToList();
        this.http = http ?? new HttpClient();
        this.log = log ?? (_ => { });
        this.status = status;
        this.engines = engines ?? [];
        connections = options.Pools.Distinct().Select(pool => new PoolConnection(this, new Api(options.Server, pool, options.Key, this.http))).ToList();
        cache = CacheIn(options.Cache, options.CacheBudgetBytes, options.ModelFolders, this.log);
    }

    /// <summary>The cache of model files a worker keeps in its folder, using the machine's own model files in <paramref name="modelFolders"/>: the peon's, and the same for its page and the command line.</summary>
    public static ModelCache CacheIn(DirectoryInfo folder, long budgetBytes, IReadOnlyList<DirectoryInfo> modelFolders, Action<string>? log = null)
    {
        var local = modelFolders.Count > 0 ? new LocalModelFiles(modelFolders, new FileInfo(Path.Combine(folder.FullName, "local-models.json")), log) : null;
        return new ModelCache(new DirectoryInfo(Path.Combine(folder.FullName, "models")), budgetBytes, local: local);
    }

    /// <summary>The cache of model files.</summary>
    public ModelCache ModelCache => cache;

    /// <summary>The plugins that run on this machine, which the worker reports.</summary>
    public IReadOnlyList<IPlugin> Plugins => plugins;

    /// <summary>
    /// Connects to every pool and takes jobs until <paramref name="stop"/>, which drops the job in hand and returns once it
    /// has stopped, or until <paramref name="drain"/>, after which it takes no new job and returns once the job in hand is reported.
    /// </summary>
    public async Task RunAsync(CancellationToken stop, CancellationToken drain = default)
    {
        using var running = CancellationTokenSource.CreateLinkedTokenSource(stop);
        ending = running;
        using var draining = drain.Register(() => _ = DrainAsync(running));
        try
        {
            var tasks = connections.Select(connection => connection.RunAsync(running.Token)).ToList();
            if (status is not null) tasks.Add(SendStatusAsync(status, running.Token));
            tasks.Add(WatchCacheAsync(running.Token));
            await Task.WhenAll(tasks);
        }
        finally
        {
            current?.Cancellation.Cancel();
            // The job's own task cleans up after it, its work folder among what it leaves: the run ends after it, not beside it.
            try { await runningJob; }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>Takes no new job, and ends the run once the job in hand, if any, is reported.</summary>
    private async Task DrainAsync(CancellationTokenSource running)
    {
        try
        {
            await gate.WaitAsync(running.Token);
            try
            {
                if (draining) return;
                draining = true;
                if (current is not { } job)
                {
                    log("Ending: no job in hand.");
                    await running.CancelAsync();
                    return;
                }
                log($"Ending once job {job.Offer.Id} is done; taking no new job.");
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Tells the pools of the cache's files again whenever they change by other ways than the worker's own jobs.</summary>
    private async Task WatchCacheAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(options.CacheCheckInterval, stop);
                if (!cache.Files().SequenceEqual(declared)) await DeclareAsync(stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>What the worker is doing now: its connections, its job and how far it is, the model it holds, and its machine's free memory.</summary>
    public WorkerStatus Status() => new(Version, options.Server, Declarations(), MachineNow(), connections.Select(connection => connection.Status).ToList(), current?.Status(), loaded is { } holding ? new LoadedModel(holding.Model.Id, PluginNames.Of(holding.Plugin)) : null, new CacheUse(cache.UsedBytes, cache.BudgetBytes), cache.Files().Count, engines);

    private async Task SendStatusAsync(IStatusSink sink, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                try { sink.Status(Status()); }
                catch (IOException) { }
                await Task.Delay(options.StatusInterval, stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The machine as described, with the memory free now.</summary>
    private Machine MachineNow()
    {
        var free = probe.Free();
        return machine with { RamFreeGb = free.RamGb, Gpus = machine.Gpus.Select((gpu, index) => index < free.VramGb.Count ? gpu with { VramFreeGb = free.VramGb[index] } : gpu).ToList() };
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // What the pools say

    private async Task RegisteredAsync(PoolConnection connection, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if (current is null) await connection.SendAsync(draining ? new BusyMessage() : new ReadyMessage(), stop);
            else if (current.Connection == connection) await SendHeartbeatUnderGateAsync(connection, stop);
        }
        finally { gate.Release(); }
    }

    private async Task OfferedAsync(PoolConnection connection, JobOffer offer, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if (current is not null || draining)
            {
                await connection.SendAsync(new DeclineMessage(offer.Id, offer.Attempt), stop);
                return;
            }
            current = new RunningJob(connection, offer, CancellationTokenSource.CreateLinkedTokenSource(stop));
            log($"{connection.Api.Pool}: took job {offer.Id} ({offer.Kind}), attempt {offer.Attempt}.");
            foreach (var other in connections.Where(other => other != connection)) await other.SendAsync(new BusyMessage(), stop);
            await SendHeartbeatUnderGateAsync(connection, stop);
            var running = current;
            runningJob = Task.Run(() => RunJobAsync(running, stop), CancellationToken.None);
        }
        finally { gate.Release(); }
    }

    private async Task CancelledAsync(PoolConnection connection, CancelMessage cancel, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if (current is { } running && running.Connection == connection && running.Offer.Id == cancel.JobId && running.Offer.Attempt == cancel.Attempt)
            {
                // A job whose end is being reported is left to the report: the server's answer to it says how the job ended.
                // A cancel heard now either crossed the report, as the one that answers a heartbeat reaching the server after
                // it, or ended the attempt before it, and then the report is refused.
                if (running.Reporting) return;
                log($"{connection.Api.Pool}: job {cancel.JobId} stopped: {cancel.Reason}.");
                running.StopReason = cancel.Reason;
                running.Cancellation.Cancel();
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>What the server passes on for the running job: its client's signals, and word that the client is away.</summary>
    private void Heard(PoolConnection connection, string jobId, int attempt, ServerMessage message)
    {
        if (current is { } running && running.Connection == connection && running.Offer.Id == jobId && running.Offer.Attempt == attempt) running.Heard.Writer.TryWrite(message);
    }

    private HeartbeatMessage Heartbeat(RunningJob? running, Progress? progress) => new(running is null ? null : new HeartbeatJob(running.Offer.Id, running.Offer.Attempt, progress), LoadedFiles(), probe.Free());

    /// <summary>
    /// The connection's heartbeat, under the gate. With its job, a heartbeat for each progress waiting, oldest first, so that
    /// every stage reaches the pool in order (<see cref="ProgressOutbox"/>).
    /// </summary>
    private async Task SendHeartbeatUnderGateAsync(PoolConnection connection, CancellationToken stop)
    {
        if (current is not { } running || running.Connection != connection)
        {
            await connection.SendAsync(Heartbeat(null, null), stop);
            return;
        }
        var progress = running.Outbox.Take();
        if (progress.Count == 0) await connection.SendAsync(Heartbeat(running, null), stop);
        else await SendProgressUnderGateAsync(running, progress, stop);
    }

    /// <summary>Each progress in a heartbeat of its own, in order, under the gate. What a closed connection didn't take goes back to the outbox, for when it opens again.</summary>
    private async Task SendProgressUnderGateAsync(RunningJob running, IReadOnlyList<Progress> progress, CancellationToken stop)
    {
        for (var sent = 0; sent < progress.Count; sent++)
            if (!await running.Connection.TrySendAsync(Heartbeat(running, progress[sent]), stop))
            {
                running.Outbox.PutBack(progress.Skip(sent));
                return;
            }
    }

    private async Task SendHeartbeatAsync(PoolConnection connection, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try { await SendHeartbeatUnderGateAsync(connection, stop); }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Sends the job's progress now, rather than with the next heartbeat: a change of stage, which a heartbeat every few
    /// seconds could miss, or the last progress before the job's outcome, which goes over HTTP. Nothing, once the job is over.
    /// </summary>
    private async Task SendProgressAsync(RunningJob running, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if (current == running) await SendProgressUnderGateAsync(running, running.Outbox.Take(), stop);
        }
        finally { gate.Release(); }
    }

    /// <summary>Sends the job's progress soon, off the plugin's thread, which may be an engine's own.</summary>
    private void SendProgressSoon(RunningJob running, CancellationToken stop) => _ = Task.Run(async () =>
    {
        try { await SendProgressAsync(running, stop); }
        catch (OperationCanceledException) { }
    }, CancellationToken.None);

    /// <summary>What the worker declares: its plugins, its machine, and the model files it has. It keeps no catalog: the pool knows its models by their files.</summary>
    private RegisterMessage Registration()
    {
        var files = cache.Files();
        declared = files;
        return new(Protocol, Version, Declarations(), machine, LoadedFiles(), files, new CacheUse(cache.UsedBytes, cache.BudgetBytes), options.DownloadsModels);
    }

    private List<PluginDeclaration> Declarations() => plugins.Select(plugin => new PluginDeclaration(PluginNames.Of(plugin), plugin.Version, plugin.Kinds, plugin.Roles)).ToList();

    private List<string> LoadedFiles() => loaded?.Model.Files.Select(file => file.Sha256).ToList() ?? [];

    /// <summary>The plugin for a job: one that runs its kind, and, for a model version, the plugin it names at that version or newer.</summary>
    private IPlugin? PluginFor(JobOffer offer) => plugins.FirstOrDefault(plugin => plugin.Kinds.Contains(offer.Kind) && (offer.Model is not { } model || (PluginNames.Of(plugin) == model.Plugin && (model.PluginVersion is null || Versions.Compare(plugin.Version, model.PluginVersion) >= 0))));

    /// <summary>
    /// The model's files, from the cache or the machine's own, downloading those neither has: from their url, or from the pool's
    /// file store, and, when the version names its files, in its folder under those names. The pools hear of the cache's new files.
    /// </summary>
    private async Task<ModelFiles> FetchModelAsync(Api api, OfferedModel model, IPlugin plugin, RunningJob running, CancellationToken cancellation)
    {
        // The job's files stay, and so do the loaded model's, which a plugin may hold open.
        var keep = model.Files.Select(file => file.Sha256).Concat(LoadedFiles()).ToHashSet();
        var files = new List<ModelFile>();
        var held = cache.Files();
        var downloaded = false;
        foreach (var file in model.Files)
        {
            Func<HttpRequestMessage> request = file.Url is { } url ? () => UrlRequest(new Uri(url)) : () => api.Request(HttpMethod.Get, api.PoolPath($"/files/{file.Sha256}?redirect=1"));
            try
            {
                var (path, fetched) = await cache.EnsureAsync(file.Sha256, file.Size, request, http, keep, cancellation, progress: bytes => running.Downloading(file.Sha256, file.Role, bytes, file.Size), downloading: () => log($"{api.Pool}: downloading {model.Name}'s {file.Role} ({file.Size} bytes)."));
                downloaded |= fetched;
                files.Add(new ModelFile(file.Role, path, file.Sha256));
            }
            catch (CacheFullException full) { throw new PluginException(full.Message, "cacheFull", retryable: true); }
            catch (Exception error) when (error is HttpRequestException or IOException or TaivernsException && !cancellation.IsCancellationRequested) { throw new PluginException($"The model's {file.Role} didn't download: {error.Message}", "download", retryable: true); }
        }
        // A file downloaded, or one of the machine's own found by its hash.
        if (downloaded || !cache.Files().SequenceEqual(held)) await DeclareAsync(cancellation);
        var folder = await FolderAsync(model, files, keep, cancellation);
        if (folder is not null) files = files.Select((file, index) => file with { Path = new FileInfo(Path.Combine(folder.FullName, model.Files[index].Path!.Replace('/', Path.DirectorySeparatorChar))) }).ToList();
        return new ModelFiles(model.Name, model.Version, files, model.Defaults, new DirectoryInfo(Path.Combine(options.Cache.FullName, "plugins", PluginNames.Of(plugin))), folder);
    }

    /// <summary>The folder of the version's files under their names (CONTEXT.md, decision 54), or null for a version that names none, made before it gave names.</summary>
    private async Task<DirectoryInfo?> FolderAsync(OfferedModel model, IReadOnlyList<ModelFile> files, IReadOnlySet<string> keep, CancellationToken cancellation)
    {
        if (model.Files.Any(file => file.Path is null)) return null;
        try { return await cache.LayOutAsync(model.Files.Select((file, index) => new NamedFile(file.Path!, file.Sha256, file.Size, files[index].Path)).ToList(), keep, cancellation); }
        catch (BadModelPathException bad) { throw new PluginException(bad.Message, "modelPath"); }
        catch (CacheFullException full) { throw new PluginException(full.Message, "cacheFull", retryable: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException && !cancellation.IsCancellationRequested) { throw new PluginException($"The model's folder wasn't made: {error.Message}", "modelFolder", retryable: true); }
    }

    private HttpRequestMessage UrlRequest(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (options.UrlAuthorization(url) is { } authorization) request.Headers.Authorization = authorization;
        return request;
    }

    /// <summary>Registers again with every pool, so that they know the cache's files.</summary>
    private async Task DeclareAsync(CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation);
        try { foreach (var connection in connections) await connection.SendAsync(Registration(), cancellation); }
        finally { gate.Release(); }
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Running a job

    private async Task RunJobAsync(RunningJob running, CancellationToken stop)
    {
        var offer = running.Offer;
        var api = running.Connection.Api;
        var cancellation = running.Cancellation.Token;
        var timings = new Dictionary<string, long>();
        var clock = Stopwatch.StartNew();
        IPlugin? plugin = null;
        ModelFiles? model = null;
        EndedJob? ended = null;
        var work = new DirectoryInfo(Path.Combine(options.Cache.FullName, "work", $"{offer.Id}-{offer.Attempt}"));
        var transfer = new JobTransfer(api, (signal, sending) => running.Connection.TrySendAsync(new SignalMessage(offer.Id, offer.Attempt, signal), sending), running.Heard.Reader, options.Direct, options.KeepLoot, log);
        TransferPath? inputs = null, outputs = null;
        try
        {
            plugin = PluginFor(offer) ?? throw new PluginException(offer.Model is { } wanted ? $"This worker has no plugin {wanted.Plugin} at {wanted.PluginVersion ?? "any version"} for {offer.Kind}." : $"This worker has no plugin for {offer.Kind}.", "noPlugin", retryable: true);
            if (offer.Model is { } offered) model = await FetchModelAsync(api, offered, plugin, running, cancellation);

            // The todos' input documents come as their files do.
            var folder = new DirectoryInfo(Path.Combine(options.Cache.FullName, "files"));
            var needed = offer.Todos.SelectMany(todo => todo.Input is { } document ? todo.Files.Prepend(document.Sha256) : todo.Files).ToList();
            inputs = await transfer.FetchInputsAsync(needed, folder, (sha256, bytes) => running.Downloading(sha256, null, bytes, null), cancellation);
            FileInfo InFolder(string sha256) => new(Path.Combine(folder.FullName, sha256));
            var todos = offer.Todos.Select((todo, index) => new Todo(index + 1, todo.Input is { } document ? ReadInput(InFolder(document.Sha256)) : null, todo.Files.Select(InFolder).ToList())).ToList();
            timings["download"] = Lap(clock);

            running.Enter(JobPhase.Loading);
            await LoadAsync(plugin, model, cancellation);
            timings["load"] = Lap(clock);

            if (work.Exists) work.Delete(recursive: true);
            work.Create();
            running.Enter(JobPhase.Running);
            JobResult result;
            try { result = await plugin.RunAsync(new Job(offer.Id, offer.Kind, todos, model, offer.Attempt, offer.DeadlineAt), new JobContext(running, work, () => SendProgressSoon(running, stop))); }
            // What the plugin reported last goes before the outcome, which goes over HTTP, not the WebSocket.
            finally { if (!cancellation.IsCancellationRequested) await SendProgressAsync(running, stop); }
            if (result.Todos.Count != todos.Count) throw new PluginException($"The plugin {PluginNames.Of(plugin)} gave {result.Todos.Count} results for {todos.Count} todos.", "invalidResult");
            timings["run"] = Lap(clock);

            running.Enter(JobPhase.Uploading);
            var (documents, loot) = OutputDocuments(result, work);
            var (hashes, path) = await transfer.HandOverAsync(loot, cancellation);
            outputs = path;
            var hashOf = loot.Select((file, index) => (file.FullName, Sha256: hashes[index])).ToDictionary(pair => pair.FullName, pair => pair.Sha256);
            var results = result.Todos.Select((todo, index) => todo.Error is { } error ? new Client.TodoResult(null, [], new JobError(error.Code, error.Message, Retryable: false)) : new Client.TodoResult(documents[index], todo.Files.Select(file => hashOf[file.FullName]).ToList(), null)).ToList();
            timings["upload"] = Lap(clock);

            // From here a cancel leaves the job be: the server's answer to the report says how it ended (CancelledAsync).
            running.Enter(JobPhase.Reporting);
            var record = Record(plugin, model, timings, inputs, outputs);
            var refused = await ReportAsync(api, $"/jobs/{Uri.EscapeDataString(offer.Id)}/done", new DoneRequest(offer.Attempt, new Client.JobResult(results), record), cancellation);
            if (refused is null) log($"{api.Pool}: job {offer.Id} done.");
            ended = refused is null ? running.Ended(JobOutcome.Done, null, timings) : running.Ended(JobOutcome.Stopped, refused, timings);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Stopped by the server (it already ended the attempt), or the worker is stopping: nothing to report.
            if (!stop.IsCancellationRequested) ended = running.Ended(JobOutcome.Stopped, running.StopReason, timings);
        }
        catch (Exception error)
        {
            var failure = error as PluginException;
            log($"{api.Pool}: job {offer.Id} failed: {error.Message}");
            var record = plugin is null ? null : Record(plugin, model, timings, inputs, outputs);
            running.Enter(JobPhase.Reporting);
            try
            {
                await ReportAsync(api, $"/jobs/{Uri.EscapeDataString(offer.Id)}/failed", new FailedRequest(offer.Attempt, new JobError(failure?.Code, error.Message, failure?.Retryable ?? false), record), cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            ended = running.Ended(JobOutcome.Failed, error.Message, timings);
        }
        finally
        {
            try { if (work.Exists) work.Delete(recursive: true); } catch (IOException) { }
        }
        if (stop.IsCancellationRequested) return;
        bool end;
        await gate.WaitAsync(stop);
        try
        {
            current = null;
            end = draining;
            if (!end) foreach (var connection in connections) await connection.SendAsync(new ReadyMessage(), stop);
        }
        finally { gate.Release(); }
        if (ended is not null) status?.JobEnded(ended);
        if (end && ending is { } run) await run.CancelAsync();
    }

    /// <summary>Loads the job's model, first unloading the one loaded before. A job with no model of another plugin's also unloads it: one model loaded at a time (DESIGN.md, principle 4).</summary>
    private async Task LoadAsync(IPlugin plugin, ModelFiles? model, CancellationToken cancellation)
    {
        if (loaded is { } before && (before.Plugin != plugin || model is null || !before.Model.SameFiles(model)))
        {
            if (model is null && before.Plugin == plugin) return;
            before.Plugin.Unload();
            loaded = null;
        }
        if (model is null || loaded is not null) return;
        await plugin.LoadAsync(model, cancellation);
        loaded = new Holding(plugin, model);
    }

    private static RunRecord Record(IPlugin plugin, ModelFiles? model, IReadOnlyDictionary<string, long> timings, TransferPath? inputs, TransferPath? outputs) =>
        new(PluginNames.Of(plugin), plugin.Version, Version, model is null ? null : new RecordedModel(model.Id, model.Files.Select(file => file.Sha256).ToList()), timings, inputs is null && outputs is null ? null : new TransferRecord(inputs, outputs));

    /// <summary>A todo's input document, as the plugin reads it: its JSON. One that isn't JSON fails the attempt for good: the quest giver posted it so.</summary>
    private static JsonNode? ReadInput(FileInfo document)
    {
        try { return JsonNode.Parse(File.ReadAllBytes(document.FullName)); }
        catch (JsonException error) { throw new PluginException($"A todo's input, {document.Name}, isn't JSON: {error.Message}", "invalidInput"); }
    }

    /// <summary>
    /// Writes each todo's output document, its output with its seed and settings, beside its loot in the work directory: null
    /// for a todo that failed. Returns the documents, and the loot to hand over, documents and output files, each file once.
    /// </summary>
    private static (List<JsonFile?> Documents, List<FileInfo> Loot) OutputDocuments(JobResult result, DirectoryInfo work)
    {
        var documents = new List<JsonFile?>();
        var loot = new List<FileInfo>();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var todo in result.Todos)
        {
            if (todo.Error is not null)
            {
                documents.Add(null);
                continue;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new OutputDocument(todo.Output, todo.Seed, todo.Parameters), Wire.Json);
            var sha256 = Api.Sha256Of(bytes);
            // Made once the file is there: a FileInfo keeps what it first saw of its file.
            var path = Path.Combine(work.FullName, $"{sha256}.json");
            if (!File.Exists(path)) File.WriteAllBytes(path, bytes);
            var file = new FileInfo(path);
            documents.Add(new JsonFile(sha256, bytes.Length));
            foreach (var output in todo.Files.Prepend(file)) if (listed.Add(output.FullName)) loot.Add(output);
        }
        return (documents, loot);
    }

    /// <summary>
    /// Reports an outcome, again and again until the server accepts it, or says the attempt isn't this worker's any more.
    /// Returns null once accepted, or what the server said when it refused.
    /// </summary>
    private async Task<string?> ReportAsync(Api api, string path, object report, CancellationToken cancellation)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            try
            {
                await api.SendAsync<JsonElement>(HttpMethod.Post, api.PoolPath(path), report, cancellation);
                return null;
            }
            catch (TaivernsException refused) when (refused.Code is "notLeased" or "conflict" or "notFound" or "forbidden" or "unauthorized")
            {
                log($"{api.Pool}: the report was refused: {refused.Message}");
                return refused.Message;
            }
            catch (Exception error) when (error is HttpRequestException or TaivernsException or TaskCanceledException && !cancellation.IsCancellationRequested)
            {
                log($"{api.Pool}: the report didn't go through ({error.Message}); trying again in {delay.TotalSeconds} s.");
                await Task.Delay(delay, cancellation);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));
            }
        }
    }

    private static long Lap(Stopwatch clock)
    {
        var elapsed = clock.ElapsedMilliseconds;
        clock.Restart();
        return elapsed;
    }

    // ---------------------------------------------------------------------------------------------------------------------

    /// <summary>The model loaded, and the plugin that holds it.</summary>
    private sealed record Holding(IPlugin Plugin, ModelFiles Model);

    private sealed class RunningJob(PoolConnection connection, JobOffer offer, CancellationTokenSource cancellation)
    {
        private readonly Lock progressLock = new();
        private JobPhase phase = JobPhase.Downloading;
        private DateTimeOffset phaseStartedAt = DateTimeOffset.UtcNow;
        private DownloadStatus? download;

        public PoolConnection Connection { get; } = connection;
        public JobOffer Offer { get; } = offer;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

        /// <summary>What the server passed on for this attempt, for its <see cref="JobTransfer"/>.</summary>
        public Channel<ServerMessage> Heard { get; } = Channel.CreateUnbounded<ServerMessage>();

        /// <summary>Why the server stopped the job, once it has.</summary>
        public string? StopReason { get; set; }

        /// <summary>The plugin's progress, on its way to the pool.</summary>
        public ProgressOutbox Outbox { get; } = new();

        /// <summary>Whether the job's end is being reported, or has been.</summary>
        public bool Reporting
        {
            get { lock (progressLock) return phase == JobPhase.Reporting; }
        }

        private string? ModelId => Offer.Model is { } model ? ModelFiles.IdOf(model.Name, model.Version) : null;

        public void Enter(JobPhase next)
        {
            lock (progressLock)
            {
                phase = next;
                phaseStartedAt = DateTimeOffset.UtcNow;
                download = null;
            }
        }

        public void Downloading(string sha256, string? role, long bytes, long? size)
        {
            lock (progressLock) download = new DownloadStatus(sha256, role, bytes, size);
        }

        public JobStatus Status()
        {
            lock (progressLock) return new(Connection.Api.Pool, Offer.Id, Offer.Kind, Offer.Attempt, ModelId, StartedAt, phase, phaseStartedAt, Outbox.Latest, download);
        }

        public EndedJob Ended(JobOutcome outcome, string? reason, IReadOnlyDictionary<string, long> timings) => new(Connection.Api.Pool, Offer.Id, Offer.Kind, Offer.Attempt, ModelId, StartedAt, DateTimeOffset.UtcNow, outcome, reason, timings);
    }

    /// <summary>A job's surroundings for its plugin. A report that begins another stage goes to the pool at once; the others, with the next heartbeat.</summary>
    private sealed class JobContext(RunningJob running, DirectoryInfo work, Action sendNow) : IJobContext
    {
        public CancellationToken Cancellation => running.Cancellation.Token;
        public DirectoryInfo WorkDirectory => work;

        public void Report(Progress progress)
        {
            if (running.Outbox.Report(progress)) sendNow();
        }
    }

    /// <summary>The worker's WebSocket to one pool, opened again whenever it drops.</summary>
    private sealed class PoolConnection(TaivernsWorker worker, Api api)
    {
        private readonly SemaphoreSlim sending = new(1, 1);
        private ClientWebSocket? socket;
        private TimeSpan heartbeatInterval = TimeSpan.FromSeconds(5);

        public Api Api { get; } = api;

        /// <summary>The connection's state, for the worker's status.</summary>
        public PoolStatus Status { get; private set; } = new(api.Pool, ConnectionState.Connecting, DateTimeOffset.UtcNow);

        public async Task RunAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                if (Status.State != ConnectionState.Connecting) Status = Status with { State = ConnectionState.Connecting, Since = DateTimeOffset.UtcNow, WorkerId = null };
                try
                {
                    using var opened = await Api.ConnectAsync(Api.PoolPath("/workers/connect"), stop);
                    socket = opened;
                    await SendAsync(worker.Registration(), stop);
                    using var connected = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var heartbeats = Task.CompletedTask;
                    try
                    {
                        while (await opened.ReceiveTextAsync(stop) is { } text)
                        {
                            switch (JsonSerializer.Deserialize<ServerMessage>(text, Wire.Json))
                            {
                                case RegisteredMessage registered:
                                    heartbeatInterval = worker.options.HeartbeatInterval ?? TimeSpan.FromSeconds(Math.Min(5, registered.LeaseSeconds / 4));
                                    if (heartbeats.IsCompleted) heartbeats = HeartbeatsAsync(connected.Token);
                                    if (Status.State != ConnectionState.Connected) worker.log($"{Api.Pool}: connected, waiting for jobs.");
                                    Status = new PoolStatus(Api.Pool, ConnectionState.Connected, DateTimeOffset.UtcNow, registered.WorkerId);
                                    await worker.RegisteredAsync(this, stop);
                                    break;
                                case OfferMessage offered:
                                    await worker.OfferedAsync(this, offered.Job, stop);
                                    break;
                                case CancelMessage cancel:
                                    await worker.CancelledAsync(this, cancel, stop);
                                    break;
                                case ServerErrorMessage error:
                                    worker.log($"{Api.Pool}: the server says {error.Code}: {error.Message}");
                                    break;
                                case ClientSignalMessage signal:
                                    worker.Heard(this, signal.JobId, signal.Attempt, signal);
                                    break;
                                case ClientAwayMessage away:
                                    worker.Heard(this, away.JobId, away.Attempt, away);
                                    break;
                            }
                        }
                        worker.log($"{Api.Pool}: the connection closed: {opened.CloseStatusDescription}");
                        Status = new PoolStatus(Api.Pool, ConnectionState.Disconnected, DateTimeOffset.UtcNow, Error: opened.CloseStatusDescription);
                    }
                    finally
                    {
                        socket = null;
                        await connected.CancelAsync();
                        await heartbeats;
                        if (stop.IsCancellationRequested) opened.Abort();
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception error) when (error is WebSocketException or HttpRequestException or IOException)
                {
                    worker.log($"{Api.Pool}: the connection failed: {error.Message}");
                    Status = new PoolStatus(Api.Pool, ConnectionState.Disconnected, DateTimeOffset.UtcNow, Error: error.Message);
                }
                try { await Task.Delay(worker.options.ReconnectDelay, stop); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>Sends a message if the connection is open; a message to a closed connection is dropped, since the worker registers afresh when it reconnects.</summary>
        public Task SendAsync(WorkerMessage message, CancellationToken stop) => TrySendAsync(message, stop);

        /// <summary>Sends a message if the connection is open; false when it isn't, and the message was dropped.</summary>
        public async Task<bool> TrySendAsync(WorkerMessage message, CancellationToken stop)
        {
            await sending.WaitAsync(stop);
            try
            {
                if (socket is not { State: WebSocketState.Open } open) return false;
                await open.SendTextAsync(JsonSerializer.Serialize<WorkerMessage>(message, Wire.Json), stop);
                return true;
            }
            catch (WebSocketException) { return false; }
            finally { sending.Release(); }
        }

        private async Task HeartbeatsAsync(CancellationToken connected)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(heartbeatInterval, connected);
                    await worker.SendHeartbeatAsync(this, connected);
                }
            }
            catch (OperationCanceledException) { }
        }
    }
}
