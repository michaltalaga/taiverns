using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Taiverns.Client;
using Taiverns.Client.Transfer;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Page;

namespace Taiverns.Worker;

/// <summary>
/// What a worker needs to run: where the server is, its worker key, and where it keeps files. It serves the pools its key
/// has joined, which it learns from the server (CONTEXT.md, decision 60).
/// </summary>
public sealed record WorkerOptions(Uri Server, string Key, DirectoryInfo Cache)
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

    /// <summary>How often the worker asks the server which pools its key has joined, in case it missed word of a change.</summary>
    public TimeSpan PoolsCheckInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How often it asks while it serves no pool: no connection brings it word then.</summary>
    public TimeSpan IdlePoolsCheckInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How long it waits before asking again once a connection was closed or refused, so that a server that is down isn't asked over and over.</summary>
    public TimeSpan PoolsRecheckDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long it waits before asking again when the server didn't answer which pools it serves, as when the network or its
    /// name lookup fails for a moment: the wait doubles with each question unanswered, up to <see cref="IdlePoolsCheckInterval"/>.
    /// </summary>
    public TimeSpan PoolsRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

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

    /// <summary>The peon's page, which the log links each job to; null with no page.</summary>
    public Uri? PageUrl { get; init; }
}

/// <summary>
/// A worker (a peon): it keeps a WebSocket open to each pool it serves, takes one job at a time across all of them, runs it
/// through the plugin for its kind, and reports the outcome over HTTP until it is accepted (DESIGN.md, "The peon"). The pools
/// are those its key has joined: it reads them from the server when it starts, hears over its connections when they change,
/// and connects to those it joins and leaves the others without starting again (CONTEXT.md, decision 60).
/// Stopping it (cancelling <see cref="RunAsync"/>) is like pulling the plug: its connections drop, its job is not
/// reported, and the job's lease brings it back for another worker; <see cref="RunAsync"/> returns once the job has
/// stopped, as on a cancel, so that nothing the worker started is still at work, in its cache folder or in a plugin, when
/// its caller cleans up after it. Draining it instead ends it once its job is done: it
/// takes no new job, and <see cref="RunAsync"/> returns once the job in hand is reported. A key runs one peon at a time:
/// when another connects with its key, the run ends as if stopped (<see cref="Replaced"/>). Given an <see cref="IStatusSink"/>,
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
    private readonly Logger log;
    private readonly IStatusSink? status;
    private readonly IReadOnlyList<EngineLoad> engines;
    /// <summary>Answers what the worker's user asks of its page on the dashboard; null for a worker with no page.</summary>
    private readonly RemotePage? page;
    private readonly Lock pooling = new();
    /// <summary>The connection to each pool served, and what stops it, under <see cref="pooling"/>.</summary>
    private readonly Dictionary<string, Serving> serving = [];
    /// <summary>The connections, in the order of the pools: replaced whole under <see cref="pooling"/>, read without it.</summary>
    private IReadOnlyList<PoolConnection> connections = [];
    /// <summary>Why the pools served aren't known, or there are none: the key refused, or the server not answering; null otherwise.</summary>
    private string? poolsNote;
    /// <summary>Word that the pools may have changed: a connection closed or refused.</summary>
    private readonly Channel<bool> askPools = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private CancellationToken run;
    /// <summary>Whether it has served the pools it learned once yet: before, its status says nothing of serving none.</summary>
    private bool served;
    /// <summary>How soon it asks again which pools it serves, while the server doesn't answer (<see cref="WorkerOptions.PoolsRetryDelay"/>); null while it answers.</summary>
    private TimeSpan? retryIn;
    /// <summary>How many times word of the pools came over a connection: an answer to a question asked before the last word is older than it, and is dropped.</summary>
    private int heard;
    /// <summary>The loops of the connections closed while the worker runs, under <see cref="pooling"/>: waited for when it stops.</summary>
    private readonly List<Task> closing = [];
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ModelCache cache;
    private RunningJob? current;
    /// <summary>The task that runs the job in hand, or ran the last one: <see cref="RunAsync"/> returns once it has ended.</summary>
    private Task runningJob = Task.CompletedTask;
    private Holding? loaded;
    private bool draining;
    /// <summary>1 once another peon took this one's place, with its key: <see cref="Replaced"/>.</summary>
    private int replaced;
    private CancellationTokenSource? ending;
    private IReadOnlyList<string> declared = [];

    /// <param name="engines">The plugins' engines as loaded, or not, before the worker starts, for its status.</param>
    /// <param name="page">Answers what the worker's page asks, for when its user opens it on the dashboard (CONTEXT.md, decision 84); null for none.</param>
    public TaivernsWorker(WorkerOptions options, IEnumerable<IPlugin> plugins, IMachineProbe? probe = null, HttpClient? http = null, Logger? log = null, IStatusSink? status = null, IReadOnlyList<EngineLoad>? engines = null, IPageAnswers? page = null)
    {
        this.options = options;
        this.probe = probe ?? new SystemMachineProbe();
        machine = this.probe.Describe();
        this.plugins = plugins.Where(plugin => plugin.CanRunOn(machine)).ToList();
        this.http = http ?? new HttpClient();
        this.log = log ?? ((_, _) => { });
        this.status = status;
        this.engines = engines ?? [];
        this.page = page is null ? null : new RemotePage(page);
        cache = CacheIn(options.Cache, options.CacheBudgetBytes, options.ModelFolders, this.log);
    }

    /// <summary>The cache of model files a worker keeps in its folder, using the machine's own model files in <paramref name="modelFolders"/>: the peon's, and the same for its page and the command line.</summary>
    public static ModelCache CacheIn(DirectoryInfo folder, long budgetBytes, IReadOnlyList<DirectoryInfo> modelFolders, Logger? log = null)
    {
        var local = modelFolders.Count > 0 ? new LocalModelFiles(modelFolders, new FileInfo(Path.Combine(folder.FullName, "local-models.json")), log) : null;
        return new ModelCache(new DirectoryInfo(Path.Combine(folder.FullName, "models")), budgetBytes, local: local);
    }

    /// <summary>The cache of model files.</summary>
    public ModelCache ModelCache => cache;

    /// <summary>The plugins that run on this machine, which the worker reports.</summary>
    public IReadOnlyList<IPlugin> Plugins => plugins;

    /// <summary>
    /// Connects to every pool its key has joined and takes jobs until <paramref name="stop"/>, which drops the job in hand and
    /// returns once it has stopped, or until <paramref name="drain"/>, after which it takes no new job and returns once the job
    /// in hand is reported.
    /// </summary>
    public async Task RunAsync(CancellationToken stop, CancellationToken drain = default)
    {
        using var running = CancellationTokenSource.CreateLinkedTokenSource(stop);
        ending = running;
        run = running.Token;
        using var draining = drain.Register(() => _ = DrainAsync(running));
        try
        {
            List<Task> tasks = [ServePoolsAsync(running.Token)];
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

    /// <summary>
    /// Whether the run ended because another peon connected with this one's key, and took its place: a key runs one peon at
    /// a time, so this one ended rather than take its place back (CONTEXT.md, decision 65).
    /// </summary>
    public bool Replaced => Volatile.Read(ref replaced) == 1;

    /// <summary>
    /// Another peon connected to a pool with this one's key, and the server closed this one's connection: the run ends, as if
    /// stopped, its job dropped for the lease to bring back. Connecting again would take the other's place, which would take
    /// it back in turn, every few seconds, for as long as both run.
    /// </summary>
    private async Task ReplacedAsync(PoolConnection connection)
    {
        if (Interlocked.Exchange(ref replaced, 1) == 1) return;
        log($"{connection.Label}: another peon connected with this peon's key, and took its place. A key runs one peon at a time, so this one ends. To run both, give each a key of its own: a machine gets one when it joins with a link or pairs, and a second peon on one machine needs a folder of its own, named by {WorkerHome.Variable}.", Tone.Error);
        if (ending is { } running) await running.CancelAsync();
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

    // ---------------------------------------------------------------------------------------------------------------------
    // The pools it serves

    /// <summary>
    /// Serves the pools its key has joined, as the server says them: at the start, when a connection was closed or refused,
    /// every so often in case it missed word of a change, more often while it serves none, and soon again, waiting longer each
    /// time, while the server doesn't answer. Word that comes over a connection (`pools`) is served at once
    /// (<see cref="ServeAsync"/>). Returns once the run stops, with every connection closed.
    /// </summary>
    private async Task ServePoolsAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                var before = Volatile.Read(ref heard);
                if (await AskPoolsAsync(stop) is { } pools && Volatile.Read(ref heard) == before) await ServeAsync(pools);
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var asked = askPools.Reader.WaitToReadAsync(waiting.Token).AsTask();
                var due = Task.Delay(NextAsk(), waiting.Token);
                var woken = await Task.WhenAny(asked, due);
                await waiting.CancelAsync();
                stop.ThrowIfCancellationRequested();
                if (woken != asked) continue;
                askPools.Reader.TryRead(out _);
                await Task.Delay(options.PoolsRecheckDelay, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            Serving[] all;
            Task[] closed;
            lock (pooling)
            {
                all = serving.Values.ToArray();
                serving.Clear();
                connections = [];
                closed = closing.ToArray();
            }
            foreach (var each in all) each.Stop.Cancel();
            await Task.WhenAll(all.Select(each => each.Loop).Concat(closed));
            foreach (var each in all) each.Stop.Dispose();
        }
    }

    /// <summary>Word of the pools over a connection, newer than any answer to a question asked before it.</summary>
    private Task HeardPoolsAsync(IReadOnlyList<string> pools)
    {
        Interlocked.Increment(ref heard);
        return ServeAsync(pools);
    }

    /// <summary>The pools the server says the key serves; none for a key it refuses; null when it didn't answer, and the pools served stay as they are.</summary>
    private async Task<IReadOnlyList<string>?> AskPoolsAsync(CancellationToken stop)
    {
        try
        {
            var pools = await ServedPools.ReadAsync(options.Server, options.Key, http, stop);
            poolsNote = null;
            retryIn = null;
            return pools;
        }
        catch (Exception refused) when (ServedPools.IsRefusal(refused))
        {
            if (poolsNote != ServedPools.Refused) log(ServedPools.Refused, Tone.Error);
            poolsNote = ServedPools.Refused;
            retryIn = null;
            return [];
        }
        catch (Exception error) when (error is HttpRequestException or TaivernsException or TaskCanceledException)
        {
            // A question that failed as the run ended, as when it drains while the server can't be reached, ends it as a cancel
            // does: the request's own error can come before word of the cancel reaches it.
            stop.ThrowIfCancellationRequested();
            // Said each time the wait grows, and no more once it stops growing, until the server answers.
            var wait = RetryWait(retryIn);
            if (wait != retryIn) log($"{ServedPools.Unanswered(error)}; it asks again in {Words.Duration(wait)}: {error.Message}", Tone.Warning);
            retryIn = wait;
            if (connections.Count == 0) poolsNote = $"{ServedPools.Unanswered(error)}, so it doesn't know yet which tAIverns it serves: {error.Message}";
            return null;
        }
    }

    /// <summary>Where the person follows a job: on its tAIvern's dashboard, and on this peon's page, if it has one.</summary>
    private string JobLinks(Api api, string job) => string.Join("  ", new[] { DashboardLinks.Job(api.Server, api.Pool, job), options.PageUrl }.OfType<Uri>().Select(link => link.AbsoluteUri));

    /// <summary>How long it waits to ask again after a question unanswered: <see cref="WorkerOptions.PoolsRetryDelay"/> first, then twice the last wait, up to <see cref="WorkerOptions.IdlePoolsCheckInterval"/>.</summary>
    private TimeSpan RetryWait(TimeSpan? last)
    {
        var wait = last is { } before ? before * 2 : options.PoolsRetryDelay;
        return wait < options.IdlePoolsCheckInterval ? wait : options.IdlePoolsCheckInterval;
    }

    /// <summary>How long until it asks again which pools it serves: soon while the server doesn't answer; else every so often, more often while it serves none.</summary>
    private TimeSpan NextAsk()
    {
        var interval = connections.Count == 0 ? options.IdlePoolsCheckInterval : options.PoolsCheckInterval;
        return retryIn is { } soon && soon < interval ? soon : interval;
    }

    /// <summary>A connection was closed or refused: the pools may have changed, so the server is asked again, soon.</summary>
    private void AskPoolsAgain() => askPools.Writer.TryWrite(true);

    /// <summary>
    /// Serves exactly these pools: connects to those it doesn't, and closes its connections to the others. A job of a pool
    /// it leaves stops, unless its end is being reported: the server gave it back when the key left the pool.
    /// </summary>
    private async Task ServeAsync(IReadOnlyList<string> pools)
    {
        var wanted = pools.Distinct().ToList();
        List<Serving> left = [];
        bool first;
        lock (pooling)
        {
            if (run.IsCancellationRequested) return;
            foreach (var (pool, each) in serving.Where(pair => !wanted.Contains(pair.Key)).ToList())
            {
                serving.Remove(pool);
                left.Add(each);
            }
            foreach (var pool in wanted.Where(pool => !serving.ContainsKey(pool)))
            {
                var connection = new PoolConnection(this, new Api(options.Server, pool, options.Key, http));
                var stop = CancellationTokenSource.CreateLinkedTokenSource(run);
                // The connection says it serves the pool, once it has asked the pool's name.
                serving[pool] = new Serving(connection, stop, Task.Run(() => connection.RunAsync(stop.Token), CancellationToken.None));
            }
            connections = wanted.Select(pool => serving[pool].Connection).ToList();
            if (wanted.Count > 0) poolsNote = null;
            first = !served;
            served = true;
        }
        if (wanted.Count == 0 && (first || left.Count > 0) && poolsNote is null) log(ServedPools.None, Tone.Warning);
        foreach (var each in left)
        {
            log($"{each.Connection.Label}: no longer served: this peon's key left it.", Tone.Warning);
            await StopJobOfAsync(each.Connection);
            // Its loop isn't waited for here: this may run on that very loop, which ends once it returns. The worker waits
            // for it when it stops.
            await each.Stop.CancelAsync();
            var closed = each.Loop.ContinueWith(_ => each.Stop.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            lock (pooling)
            {
                closing.RemoveAll(task => task.IsCompleted);
                closing.Add(closed);
            }
        }
    }

    /// <summary>
    /// Stops the job in hand if it is of the connection's pool, which the worker no longer serves, unless its end is being
    /// reported. A job runs on the worker's own token, not its connection's, so that closing the connection doesn't cut its report.
    /// </summary>
    private async Task StopJobOfAsync(PoolConnection connection)
    {
        try { await gate.WaitAsync(run); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (current is not { } running || running.Connection != connection || running.Reporting) return;
            log($"{connection.Label}: job {running.Offer.Id} stopped: left.", Tone.Warning);
            running.StopReason = "left";
            running.Cancellation.Cancel();
        }
        finally { gate.Release(); }
    }

    /// <summary>A pool's connection, what stops it, and its loop.</summary>
    private sealed record Serving(PoolConnection Connection, CancellationTokenSource Stop, Task Loop);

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
    public WorkerStatus Status() => new(Version, options.Server, Declarations(plugins), MachineNow(), connections.Select(connection => connection.Status).ToList(), current?.Status(), loaded is { } holding ? new LoadedModel(holding.Model.Id, PluginNames.Of(holding.Plugin)) : null, new CacheUse(cache.UsedBytes, cache.BudgetBytes), cache.Files().Count, engines, connections.Count == 0 ? poolsNote ?? (served ? ServedPools.None : null) : null, FilesInUse());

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
            // The job runs on the worker's token, not the connection's: a pool the worker leaves closes its connection, and
            // a job whose end is being reported then is left to finish its report (StopJobOfAsync).
            current = new RunningJob(connection, offer, CancellationTokenSource.CreateLinkedTokenSource(run));
            log($"{connection.Label}: took job {offer.Id} ({offer.Kind}), attempt {offer.Attempt}.\n{JobLinks(connection.Api, offer.Id)}");
            foreach (var other in connections.Where(other => other != connection)) await other.SendAsync(new BusyMessage(), stop);
            await SendHeartbeatUnderGateAsync(connection, stop);
            var running = current;
            runningJob = Task.Run(() => RunJobAsync(running, run), CancellationToken.None);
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
                log($"{connection.Label}: job {cancel.JobId} stopped: {cancel.Reason}.", Tone.Warning);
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

    /// <summary>What the worker declares to a pool: its plugins, without the unsafe ones where the pool may not use them; its machine; and the model files it has. It keeps no catalog: the pool knows its models by their files.</summary>
    private RegisterMessage Registration(PoolConnection connection)
    {
        var files = cache.Files();
        declared = files;
        return new(Protocol, Version, Declarations(plugins.Where(plugin => plugin.Unsafe is null || connection.TakesUnsafe)), machine, LoadedFiles(), files, new CacheUse(cache.UsedBytes, cache.BudgetBytes), options.DownloadsModels, page is not null);
    }

    private static List<PluginDeclaration> Declarations(IEnumerable<IPlugin> plugins) => plugins.Select(plugin => new PluginDeclaration(PluginNames.Of(plugin), plugin.Version, plugin.Kinds, plugin.Roles)).ToList();

    /// <summary>The model files it needs now: those of the model loaded, and of the job in hand's.</summary>
    private List<string> FilesInUse() => LoadedFiles().Concat(current?.Offer.Model?.Files.Select(file => file.Sha256) ?? []).Distinct().ToList();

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
                var (path, fetched) = await cache.EnsureAsync(file.Sha256, file.Size, request, http, keep, cancellation, progress: bytes => running.Downloading(file.Sha256, file.Role, bytes, file.Size), downloading: () => log($"{running.Connection.Label}: downloading {model.Name}'s {file.Role} ({file.Size} bytes)."));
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
        try { foreach (var connection in connections) await connection.SendAsync(Registration(connection), cancellation); }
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
        var page = status is null ? null : new TodosForPage(status, api.Pool, offer.Id, offer.Attempt);
        var transfer = new JobTransfer(api, (signal, sending) => running.Connection.TrySendAsync(new SignalMessage(offer.Id, offer.Attempt, signal), sending), running.Heard.Reader, options.Direct, options.KeepLoot, (line, tone) => log($"{running.Connection.Label}: {line}", tone));
        TransferPath? inputs = null, outputs = null;
        try
        {
            plugin = PluginFor(offer) ?? throw new PluginException(offer.Model is { } wanted ? $"This worker has no plugin {wanted.Plugin} at {wanted.PluginVersion ?? "any version"} for {offer.Kind}." : $"This worker has no plugin for {offer.Kind}.", "noPlugin", retryable: true);
            // Asked again for each job: the pool may have changed hands, or been opened to all, since the worker connected.
            if (plugin.Unsafe is not null && !await UnsafePlugins.MayServeAsync(api, cancellation)) throw new PluginException($"{PluginNames.Of(plugin)} is an unsafe plugin: this worker runs its jobs only for private pools its own user owns.", "unsafePlugin", retryable: true);
            if (offer.Model is { } offered) model = await FetchModelAsync(api, offered, plugin, running, cancellation);

            // The todos' input documents come as their files do.
            var folder = new DirectoryInfo(Path.Combine(options.Cache.FullName, "files"));
            var needed = offer.Todos.SelectMany(todo => todo.Input is { } document ? todo.Files.Prepend(document.Sha256) : todo.Files).ToList();
            inputs = await transfer.FetchInputsAsync(needed, folder, (sha256, bytes) => running.Downloading(sha256, null, bytes, null), cancellation);
            FileInfo InFolder(string sha256) => new(Path.Combine(folder.FullName, sha256));
            var todos = offer.Todos.Select((todo, index) => new Todo(index + 1, todo.Input is { } document ? ReadInput(InFolder(document.Sha256)) : null, todo.Files.Select(InFolder).ToList())).ToList();
            page?.Started(offer.Kind, todos);
            timings["download"] = Lap(clock);

            running.Enter(JobPhase.Loading);
            await LoadAsync(plugin, model, cancellation);
            timings["load"] = Lap(clock);

            if (work.Exists) work.Delete(recursive: true);
            work.Create();
            running.Enter(JobPhase.Running);
            JobResult result;
            try { result = await plugin.RunAsync(new Job(offer.Id, offer.Kind, todos, model, offer.Attempt, offer.DeadlineAt), new JobContext(running, work, () => SendProgressSoon(running, stop), page)); }
            // What the plugin reported last goes before the outcome, which goes over HTTP, not the WebSocket.
            finally { if (!cancellation.IsCancellationRequested) await SendProgressAsync(running, stop); }
            if (result.Todos.Count != todos.Count) throw new PluginException($"The plugin {PluginNames.Of(plugin)} gave {result.Todos.Count} results for {todos.Count} todos.", "invalidResult");
            page?.EndedAll(todos, result);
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
            var refused = await ReportAsync(running.Connection, $"/jobs/{Uri.EscapeDataString(offer.Id)}/done", new DoneRequest(offer.Attempt, new Client.JobResult(results), record), cancellation);
            if (refused is null) log($"{running.Connection.Label}: job {offer.Id} done.", Tone.Good);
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
            log($"{running.Connection.Label}: job {offer.Id} failed: {error.Message}", Tone.Error);
            var record = plugin is null ? null : Record(plugin, model, timings, inputs, outputs);
            running.Enter(JobPhase.Reporting);
            try
            {
                await ReportAsync(running.Connection, $"/jobs/{Uri.EscapeDataString(offer.Id)}/failed", new FailedRequest(offer.Attempt, new JobError(failure?.Code, error.Message, failure?.Retryable ?? false), record), cancellation);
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
    private async Task<string?> ReportAsync(PoolConnection connection, string path, object report, CancellationToken cancellation)
    {
        var api = connection.Api;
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
                log($"{connection.Label}: the report was refused: {refused.Message}", Tone.Error);
                return refused.Message;
            }
            catch (Exception error) when (error is HttpRequestException or TaivernsException or TaskCanceledException && !cancellation.IsCancellationRequested)
            {
                log($"{connection.Label}: the report didn't go through ({error.Message}); trying again in {delay.TotalSeconds} s.", Tone.Warning);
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

    /// <summary>
    /// A job's surroundings for its plugin. A report that begins another stage goes to the pool at once; the others, with the
    /// next heartbeat. A todo's end goes to the peon's page, where it has one.
    /// </summary>
    private sealed class JobContext(RunningJob running, DirectoryInfo work, Action sendNow, TodosForPage? page) : IJobContext
    {
        public CancellationToken Cancellation => running.Cancellation.Token;
        public DirectoryInfo WorkDirectory => work;

        public void Report(Progress progress)
        {
            if (running.Outbox.Report(progress)) sendNow();
        }

        public void Ended(Todo todo, TodoResult result) => page?.Ended(todo, result);
    }

    /// <summary>The worker's WebSocket to one pool, opened again whenever it drops.</summary>
    private sealed class PoolConnection(TaivernsWorker worker, Api api)
    {
        private readonly SemaphoreSlim sending = new(1, 1);
        private ClientWebSocket? socket;
        private TimeSpan heartbeatInterval = TimeSpan.FromSeconds(5);

        /// <summary>The pool's name, as the server last said it; null until it has.</summary>
        private string? name;

        public Api Api { get; } = api;

        /// <summary>How a log line names the pool: by its name, or by its id until the server has said its name.</summary>
        public string Label => ServedPools.Label(Api.Pool, name);

        /// <summary>Whether the pool's jobs may go to an unsafe plugin (<see cref="UnsafePlugins"/>), as of the last connection: the pool hears of such a plugin only then.</summary>
        public bool TakesUnsafe { get; private set; }

        /// <summary>The connection's state, for the worker's status.</summary>
        public PoolStatus Status { get; private set; } = new(api.Pool, ConnectionState.Connecting, DateTimeOffset.UtcNow);

        public async Task RunAsync(CancellationToken stop)
        {
            var introduced = false;
            while (!stop.IsCancellationRequested)
            {
                if (Status.State != ConnectionState.Connecting) Status = Status with { State = ConnectionState.Connecting, Since = DateTimeOffset.UtcNow, WorkerId = null };
                try
                {
                    // The name is asked at each connection, so that a pool renamed is named anew; the first line names the id too.
                    name = await ServedPools.NameAsync(Api, stop) ?? name;
                    if (!introduced) worker.log($"{ServedPools.FullLabel(Api.Pool, name)}: serving it.\n{DashboardLinks.Pool(Api.Server, Api.Pool).AbsoluteUri}", Tone.Good);
                    introduced = true;
                    using var opened = await Api.ConnectAsync(Api.PoolPath("/workers/connect"), stop);
                    socket = opened;
                    TakesUnsafe = worker.plugins.Any(plugin => plugin.Unsafe is not null) && await UnsafePlugins.MayServeAsync(Api, stop);
                    await SendAsync(worker.Registration(this), stop);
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
                                    if (Status.State != ConnectionState.Connected) worker.log($"{Label}: connected, waiting for jobs.", Tone.Good);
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
                                    worker.log($"{Label}: the server says {error.Code}: {error.Message}", Tone.Error);
                                    break;
                                case ClientSignalMessage signal:
                                    worker.Heard(this, signal.JobId, signal.Attempt, signal);
                                    break;
                                case ClientAwayMessage away:
                                    worker.Heard(this, away.JobId, away.Attempt, away);
                                    break;
                                case PageRequestMessage asked when worker.page is { } page && Status.WorkerId is { } workerId:
                                    // Beside the loop, which goes on hearing the server: an answer may take a while.
                                    _ = Task.Run(() => page.AnswerAsync(Api, workerId, asked, stop), CancellationToken.None);
                                    break;
                                case PoolsMessage pools:
                                    await worker.HeardPoolsAsync(pools.Pools);
                                    break;
                            }
                        }
                        Status = new PoolStatus(Api.Pool, ConnectionState.Disconnected, DateTimeOffset.UtcNow, Error: opened.CloseStatusDescription);
                        // Another peon connected with the key: connecting again would only take its place back, again and again.
                        if ((int?)opened.CloseStatus == CloseCodes.Replaced && !stop.IsCancellationRequested)
                        {
                            await worker.ReplacedAsync(this);
                            return;
                        }
                        worker.log($"{Label}: the connection closed: {opened.CloseStatusDescription}", Tone.Warning);
                        // Closed by the server, as when the key left the pool or was revoked: which pools it serves may have changed.
                        if (!stop.IsCancellationRequested) worker.AskPoolsAgain();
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
                    worker.log($"{Label}: the connection failed: {error.Message}", Tone.Error);
                    Status = new PoolStatus(Api.Pool, ConnectionState.Disconnected, DateTimeOffset.UtcNow, Error: error.Message);
                    // Refused, as for a pool the key no longer serves, or the server is down: asking says which.
                    worker.AskPoolsAgain();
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
