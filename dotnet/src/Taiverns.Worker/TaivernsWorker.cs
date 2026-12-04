using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using Taiverns.Client;

namespace Taiverns.Worker;

/// <summary>What a worker needs to run: where the server is, its worker key, the pools it serves, and where it keeps files.</summary>
public sealed record WorkerOptions(Uri Server, string Key, IReadOnlyList<string> Pools, DirectoryInfo Cache)
{
    /// <summary>The models on this machine. Until the catalog comes (DESIGN.md, plan, step 2), the peon's local config names them.</summary>
    public IReadOnlyList<ModelFiles> Models { get; init; } = [];

    /// <summary>How often a heartbeat goes to each pool. Null: a quarter of the lease the server gives, and at most every 5 seconds.</summary>
    public TimeSpan? HeartbeatInterval { get; init; }

    /// <summary>How long to wait before connecting again after a connection fails or drops.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// A worker (a peon): it keeps a WebSocket open to each pool it serves, takes one job at a time across all of them, runs it
/// through the plugin for its kind, and reports the outcome over HTTP until it is accepted (DESIGN.md, "The peon").
/// Stopping it (cancelling <see cref="RunAsync"/>) is like pulling the plug: its connections drop, its job is not
/// reported, and the job's lease brings it back for another worker.
/// </summary>
public sealed class TaivernsWorker
{
    public static string Version { get; } = typeof(TaivernsWorker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    private readonly WorkerOptions options;
    private readonly Machine machine;
    private readonly IMachineProbe probe;
    private readonly IReadOnlyList<IPlugin> plugins;
    private readonly HttpClient http;
    private readonly Action<string> log;
    private readonly List<PoolConnection> connections;
    private readonly SemaphoreSlim gate = new(1, 1);
    private RunningJob? current;
    private (IPlugin Plugin, ModelFiles Model)? loaded;

    public TaivernsWorker(WorkerOptions options, IEnumerable<IPlugin> plugins, IMachineProbe? probe = null, HttpClient? http = null, Action<string>? log = null)
    {
        if (options.Pools.Count == 0) throw new ArgumentException("A worker serves at least one pool.", nameof(options));
        this.options = options;
        this.probe = probe ?? new SystemMachineProbe();
        machine = this.probe.Describe();
        this.plugins = plugins.Where(plugin => plugin.CanRunOn(machine)).ToList();
        this.http = http ?? new HttpClient();
        this.log = log ?? (_ => { });
        connections = options.Pools.Distinct().Select(pool => new PoolConnection(this, new Api(options.Server, pool, options.Key, this.http))).ToList();
    }

    /// <summary>The plugins that run on this machine, which the worker reports.</summary>
    public IReadOnlyList<IPlugin> Plugins => plugins;

    /// <summary>Connects to every pool and takes jobs until cancelled.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            await Task.WhenAll(connections.Select(connection => connection.RunAsync(stop)));
        }
        finally
        {
            current?.Cancellation.Cancel();
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // What the pools say

    private async Task RegisteredAsync(PoolConnection connection, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if (current is null) await connection.SendAsync(new ReadyMessage(), stop);
            else if (current.Connection == connection) await connection.SendAsync(Heartbeat(connection), stop);
        }
        finally { gate.Release(); }
    }

    private async Task OfferedAsync(PoolConnection connection, JobOffer offer, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if (current is not null)
            {
                await connection.SendAsync(new DeclineMessage(offer.Id, offer.Attempt), stop);
                return;
            }
            current = new RunningJob(connection, offer, CancellationTokenSource.CreateLinkedTokenSource(stop));
            log($"{connection.Api.Pool}: took job {offer.Id} ({offer.Kind}), attempt {offer.Attempt}.");
            foreach (var other in connections.Where(other => other != connection)) await other.SendAsync(new BusyMessage(), stop);
            await connection.SendAsync(Heartbeat(connection), stop);
            var running = current;
            _ = Task.Run(() => RunJobAsync(running, stop), CancellationToken.None);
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
                log($"{connection.Api.Pool}: job {cancel.JobId} stopped: {cancel.Reason}.");
                running.Cancellation.Cancel();
            }
        }
        finally { gate.Release(); }
    }

    private HeartbeatMessage Heartbeat(PoolConnection connection)
    {
        HeartbeatJob? job = null;
        if (current is { } running && running.Connection == connection)
        {
            var progress = running.TakeProgress();
            job = new HeartbeatJob(running.Offer.Id, running.Offer.Attempt, progress);
        }
        return new HeartbeatMessage(job, loaded?.Model.Id, probe.Free());
    }

    private async Task SendHeartbeatAsync(PoolConnection connection, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try { await connection.SendAsync(Heartbeat(connection), stop); }
        finally { gate.Release(); }
    }

    private RegisterMessage Registration() => new(Version, plugins.Select(plugin => new PluginDeclaration(PluginNames.Of(plugin), plugin.Kinds)).ToList(), machine, loaded?.Model.Id, options.Models.Where(model => model.Files.All(file => file.Path.Exists)).Select(model => model.Id).ToList());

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
        var work = new DirectoryInfo(Path.Combine(options.Cache.FullName, "work", $"{offer.Id}-{offer.Attempt}"));
        try
        {
            plugin = plugins.FirstOrDefault(candidate => candidate.Kinds.Contains(offer.Kind)) ?? throw new PluginException($"This worker has no plugin for {offer.Kind}.", "noPlugin", retryable: true);
            if (offer.Model is { } modelId) model = options.Models.FirstOrDefault(candidate => candidate.Id == modelId) ?? throw new PluginException($"This worker has no model {modelId}.", "noModel", retryable: true);

            var files = new List<FileInfo>();
            foreach (var sha256 in offer.Files)
            {
                var file = new FileInfo(Path.Combine(options.Cache.FullName, "files", sha256));
                if (!file.Exists) await api.DownloadAsync(sha256, file, cancellation);
                files.Add(file);
            }
            timings["download"] = Lap(clock);

            await LoadAsync(plugin, model, cancellation);
            timings["load"] = Lap(clock);

            if (work.Exists) work.Delete(recursive: true);
            work.Create();
            var result = await plugin.RunAsync(new Job(offer.Id, offer.Kind, offer.Input, files, model, offer.Attempt, offer.DeadlineAt), new JobContext(running, work));
            timings["run"] = Lap(clock);

            var outputs = new List<string>();
            foreach (var file in result.Files) outputs.Add(await api.UploadAsync(file, cancellation));
            timings["upload"] = Lap(clock);

            var record = Record(plugin, model, result.Seed, result.Parameters, timings);
            await ReportAsync(api, $"/jobs/{Uri.EscapeDataString(offer.Id)}/done", new DoneRequest(offer.Attempt, new Client.JobResult(result.Output, outputs), record), cancellation);
            log($"{api.Pool}: job {offer.Id} done.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Stopped by the server (it already ended the attempt), or the worker is stopping: nothing to report.
        }
        catch (Exception error)
        {
            var failure = error as PluginException;
            log($"{api.Pool}: job {offer.Id} failed: {error.Message}");
            var record = plugin is null ? null : Record(plugin, model, null, null, timings);
            try
            {
                await ReportAsync(api, $"/jobs/{Uri.EscapeDataString(offer.Id)}/failed", new FailedRequest(offer.Attempt, new JobError(failure?.Code, error.Message, failure?.Retryable ?? false), record), cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        finally
        {
            try { if (work.Exists) work.Delete(recursive: true); } catch (IOException) { }
        }
        if (stop.IsCancellationRequested) return;
        await gate.WaitAsync(stop);
        try
        {
            current = null;
            foreach (var connection in connections) await connection.SendAsync(new ReadyMessage(), stop);
        }
        finally { gate.Release(); }
    }

    /// <summary>Loads the job's model, first unloading the one loaded before. A job with no model of another plugin's also unloads it: one model loaded at a time (DESIGN.md, principle 4).</summary>
    private async Task LoadAsync(IPlugin plugin, ModelFiles? model, CancellationToken cancellation)
    {
        if (loaded is { } before && (before.Plugin != plugin || before.Model != model))
        {
            if (model is null && before.Plugin == plugin) return;
            before.Plugin.Unload();
            loaded = null;
        }
        if (model is null || loaded is not null) return;
        await plugin.LoadAsync(model, cancellation);
        loaded = (plugin, model);
    }

    private static RunRecord Record(IPlugin plugin, ModelFiles? model, long? seed, System.Text.Json.Nodes.JsonNode? parameters, IReadOnlyDictionary<string, long> timings) =>
        new(PluginNames.Of(plugin), Version, model is null ? null : new RecordedModel(model.Id, model.Files.Select(file => file.Sha256).ToList()), seed, parameters, timings);

    /// <summary>Reports an outcome, again and again until the server accepts it, or says the attempt isn't this worker's any more.</summary>
    private async Task ReportAsync(Api api, string path, object report, CancellationToken cancellation)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            try
            {
                await api.SendAsync<JsonElement>(HttpMethod.Post, api.PoolPath(path), report, cancellation);
                return;
            }
            catch (TaivernsException refused) when (refused.Code is "notLeased" or "conflict" or "notFound" or "forbidden" or "unauthorized")
            {
                log($"{api.Pool}: the report was refused: {refused.Message}");
                return;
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

    private sealed class RunningJob(PoolConnection connection, JobOffer offer, CancellationTokenSource cancellation)
    {
        private readonly Lock progressLock = new();
        private Progress? unsent;

        public PoolConnection Connection { get; } = connection;
        public JobOffer Offer { get; } = offer;
        public CancellationTokenSource Cancellation { get; } = cancellation;

        public void Report(Progress progress)
        {
            lock (progressLock) unsent = progress;
        }

        /// <summary>The progress reported since the last heartbeat, or null.</summary>
        public Progress? TakeProgress()
        {
            lock (progressLock)
            {
                var progress = unsent;
                unsent = null;
                return progress;
            }
        }
    }

    private sealed class JobContext(RunningJob running, DirectoryInfo work) : IJobContext
    {
        public CancellationToken Cancellation => running.Cancellation.Token;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => running.Report(progress);
    }

    /// <summary>The worker's WebSocket to one pool, opened again whenever it drops.</summary>
    private sealed class PoolConnection(TaivernsWorker worker, Api api)
    {
        private readonly SemaphoreSlim sending = new(1, 1);
        private ClientWebSocket? socket;
        private TimeSpan heartbeatInterval = TimeSpan.FromSeconds(5);

        public Api Api { get; } = api;

        public async Task RunAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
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
                            }
                        }
                        worker.log($"{Api.Pool}: the connection closed: {opened.CloseStatusDescription}");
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
                }
                try { await Task.Delay(worker.options.ReconnectDelay, stop); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>Sends a message if the connection is open; a message to a closed connection is dropped, since the worker registers afresh when it reconnects.</summary>
        public async Task SendAsync(WorkerMessage message, CancellationToken stop)
        {
            await sending.WaitAsync(stop);
            try
            {
                if (socket is not { State: WebSocketState.Open } open) return;
                await open.SendTextAsync(JsonSerializer.Serialize(message, Wire.Json), stop);
            }
            catch (WebSocketException) { }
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
