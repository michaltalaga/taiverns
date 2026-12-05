using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;

namespace Taiverns.ContractTests;

/// <summary>Step 1a of DESIGN.md's plan, end to end: Taiverns.Client and Taiverns.Worker, with the test plugin, against the real server.</summary>
[Collection(nameof(Server))]
public sealed class JobLoopTests(Server server) : IAsyncLifetime
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    private readonly List<IAsyncDisposable> workers = [];
    private CancellationToken Cancellation => timeout.Token;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var worker in workers) await worker.DisposeAsync();
        timeout.Dispose();
    }

    private async Task<RunningWorker> StartWorkerAsync(Patron patron, params string[] pools)
    {
        var worker = await patron.StartWorkerAsync(pools);
        workers.Add(worker);
        return worker;
    }

    private async Task<(Patron Patron, string Pool, TaivernsClient Client)> NewPoolAsync(string name)
    {
        var patron = await server.NewPatronAsync($"{name}'s patron");
        var pool = await patron.OpenPoolAsync(name);
        return (patron, pool, await patron.NewClientAsync(pool));
    }

    /// <summary>A model of the pool for the test plugin, with one small made-up file uploaded to the pool's store.</summary>
    private async Task<ModelVersion> AddTestModelAsync(TaivernsClient client)
    {
        var weights = new FileInfo(Path.GetTempFileName());
        await File.WriteAllTextAsync(weights.FullName, $"the weights of a test model for {client.Pool}", Cancellation);
        return await client.AddLocalModelAsync("my-test-model", new Dictionary<string, FileInfo> { ["weights"] = weights }, new NewModelVersion("test", [TestPlugin.Kind], []), cancellation: Cancellation);
    }

    private static string ModelId(ModelVersion model) => $"{model.Name}@{model.Version}";

    [Fact]
    public async Task A_job_goes_to_the_worker_and_its_loot_comes_back()
    {
        var (patron, pool, client) = await NewPoolAsync("one job");
        var worker = await StartWorkerAsync(patron, pool);
        var bytes = "an input picture, in bytes"u8.ToArray();
        var picture = new FileInfo(Path.GetTempFileName());
        await File.WriteAllBytesAsync(picture.FullName, bytes, Cancellation);
        var (text, steps, seed) = ("turn it into a watercolour", 4, 42L);
        var model = await AddTestModelAsync(client);

        var job = await client.PostAsync(TestPlugin.Kind, new { text, steps, stepMs = 400, seed }, [picture], new JobOptions(Model: model.Name), Cancellation);
        var progress = new List<Progress>();
        await foreach (var reported in job.ProgressAsync(Cancellation)) progress.Add(reported);
        var result = await job.ResultAsync(Cancellation);

        Assert.Equal(JobState.Succeeded, job.Job.State);
        Assert.Equal(text, result.Output!["input"]!["text"]!.GetValue<string>());
        Assert.Equal(ModelId(model), result.Output["model"]!.GetValue<string>());
        Assert.NotEmpty(progress);
        Assert.All(progress, reported => Assert.Equal(steps, reported.Steps));
        Assert.Equal(progress.Select(reported => reported.Step).Order(), progress.Select(reported => reported.Step));
        var output = new FileInfo(Path.GetTempFileName());
        await client.DownloadAsync(Assert.Single(result.Files), output, Cancellation);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(output.FullName, Cancellation));
        var attempt = Assert.Single(job.Job.Attempts);
        Assert.Equal(AttemptOutcome.Succeeded, attempt.Outcome);
        Assert.Equal((PluginNames.Of(worker.Plugin), worker.Plugin.Version, seed, ModelId(model)), (attempt.Record!.Plugin, attempt.Record.PluginVersion, attempt.Record.Seed, attempt.Record.Model!.Id));
        Assert.Equal(steps, attempt.Record.Parameters!["steps"]!.GetValue<int>());
        Assert.Equal([ModelId(model)], worker.Plugin.Loaded);
    }

    [Fact]
    public async Task A_worker_shows_the_job_in_hand_and_its_progress_then_how_it_ended()
    {
        var (patron, pool, client) = await NewPoolAsync("status");
        var heard = new RecordingSink();
        var worker = await patron.StartWorkerWithStatusAsync(heard, pool);
        workers.Add(worker);
        var model = await AddTestModelAsync(client);

        var steps = 4;
        var job = await client.PostAsync(TestPlugin.Kind, new { steps, stepMs = 400 }, [], new JobOptions(Model: model.Name), Cancellation);
        var running = worker.Worker.Status().Job;
        while (running is not { Phase: JobPhase.Running, Progress: not null })
        {
            await Task.Delay(50, Cancellation);
            running = worker.Worker.Status().Job;
        }
        await job.ResultAsync(Cancellation);
        EndedJob? ended;
        while ((ended = heard.Ended.FirstOrDefault(each => each.Id == job.Id)) is null) await Task.Delay(50, Cancellation);

        Assert.Equal((pool, job.Id, ModelId(model)), (running.Pool, running.Id, running.Model));
        Assert.Equal(steps, running.Progress.Steps);
        Assert.Equal(JobOutcome.Done, ended.Outcome);
        var after = worker.Worker.Status();
        Assert.Null(after.Job);
        Assert.Equal(ModelId(model), after.Loaded!.Id);
        Assert.Equal([ConnectionState.Connected], after.Pools.Select(status => status.State));
        Assert.Contains(heard.Statuses, status => status.Job?.Id == job.Id);
    }

    [Fact]
    public async Task A_job_its_quest_giver_cancels_ends_as_stopped_on_the_worker()
    {
        var (patron, pool, client) = await NewPoolAsync("stopped");
        var heard = new RecordingSink();
        var worker = await patron.StartWorkerWithStatusAsync(heard, pool);
        workers.Add(worker);

        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 50, stepMs = 200 }, [], cancellation: Cancellation);
        while (worker.Worker.Status().Job is not { Phase: JobPhase.Running }) await Task.Delay(50, Cancellation);
        await job.CancelAsync(Cancellation);
        EndedJob? ended;
        while ((ended = heard.Ended.FirstOrDefault(each => each.Id == job.Id)) is null) await Task.Delay(50, Cancellation);

        Assert.Equal(JobOutcome.Stopped, ended.Outcome);
        Assert.NotNull(ended.Reason);
    }

    private sealed class RecordingSink : IStatusSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<WorkerStatus> Statuses { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<EndedJob> Ended { get; } = new();

        public void Log(LogLine line) { }
        public void Status(WorkerStatus status) => Statuses.Enqueue(status);
        public void JobEnded(EndedJob job) => Ended.Enqueue(job);
    }

    [Fact]
    public async Task A_model_already_loaded_is_not_loaded_again()
    {
        var (patron, pool, client) = await NewPoolAsync("one model");
        var worker = await StartWorkerAsync(patron, pool);
        var model = await AddTestModelAsync(client);

        await (await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: model.Name), Cancellation)).ResultAsync(Cancellation);
        await (await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: model.Name), Cancellation)).ResultAsync(Cancellation);

        Assert.Equal([ModelId(model)], worker.Plugin.Loaded);
        Assert.Equal(0, worker.Plugin.Unloads);
    }

    [Fact]
    public async Task A_plugin_failure_is_final()
    {
        var (patron, pool, client) = await NewPoolAsync("a failure");
        await StartWorkerAsync(patron, pool);

        var raised = new JobError("emptyPrompt", "the prompt is empty", Retryable: false);

        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 1, fail = new { message = raised.Message, code = raised.Code } }, [], null, Cancellation);
        var failure = await Assert.ThrowsAsync<JobFailedException>(() => job.ResultAsync(Cancellation));

        Assert.Equal(JobState.Failed, failure.Job.State);
        Assert.Equal(raised, failure.Job.Error);
        Assert.Equal(AttemptOutcome.Failed, Assert.Single(failure.Job.Attempts).Outcome);
    }

    [Fact]
    public async Task A_retryable_failure_is_tried_again_up_to_its_attempts()
    {
        var (patron, pool, client) = await NewPoolAsync("retries");
        await StartWorkerAsync(patron, pool);

        var raised = new JobError("outOfMemory", "the GPU ran out of memory", Retryable: true);
        var attempts = 2;

        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 1, fail = new { message = raised.Message, code = raised.Code, retryable = raised.Retryable } }, [], new JobOptions(MaxAttempts: attempts), Cancellation);
        var failure = await Assert.ThrowsAsync<JobFailedException>(() => job.ResultAsync(Cancellation));

        Assert.Equal(Enumerable.Repeat<AttemptOutcome?>(AttemptOutcome.Failed, attempts), failure.Job.Attempts.Select(attempt => attempt.Outcome));
        Assert.Equal(raised, failure.Job.Error);
    }

    [Fact]
    public async Task A_cancelled_job_stops_its_worker_which_takes_the_next()
    {
        var (patron, pool, client) = await NewPoolAsync("a cancel");
        var worker = await StartWorkerAsync(patron, pool);

        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 100, stepMs = 200 }, [], null, Cancellation);
        await foreach (var _ in job.ProgressAsync(Cancellation)) break;
        await job.CancelAsync(Cancellation);
        var text = "next";
        var next = await client.PostAsync(TestPlugin.Kind, new { text }, [], null, Cancellation);
        var result = await next.ResultAsync(Cancellation);

        Assert.Equal(JobState.Cancelled, (await job.RefreshAsync(Cancellation)).State);
        Assert.Equal(text, result.Output!["input"]!["text"]!.GetValue<string>());
        Assert.Equal([job.Id, next.Id], worker.Plugin.Started);
    }

    [Fact]
    public async Task A_job_whose_worker_is_killed_comes_back_to_another()
    {
        var (patron, pool, client) = await NewPoolAsync("a killed peon");
        var first = await StartWorkerAsync(patron, pool);
        var text = "survive";
        var job = await client.PostAsync(TestPlugin.Kind, new { text, steps = 10, stepMs = 300 }, [], null, Cancellation);
        await foreach (var _ in job.ProgressAsync(Cancellation)) break;

        await first.KillAsync();
        var second = await StartWorkerAsync(patron, pool);
        var result = await job.ResultAsync(Cancellation);

        Assert.Equal(text, result.Output!["input"]!["text"]!.GetValue<string>());
        Assert.Equal([AttemptOutcome.Lost, AttemptOutcome.Succeeded], job.Job.Attempts.Select(attempt => attempt.Outcome));
        Assert.NotEqual(job.Job.Attempts[0].Worker, job.Job.Attempts[1].Worker);
        Assert.Equal([job.Id], second.Plugin.Started);
    }

    [Fact]
    public async Task A_worker_serving_two_pools_runs_one_job_at_a_time()
    {
        var (patron, first, firstClient) = await NewPoolAsync("the first of two");
        var second = await patron.OpenPoolAsync("the second of two");
        var secondClient = await patron.NewClientAsync(second);
        var worker = await StartWorkerAsync(patron, first, second);

        var jobs = new List<PostedJob>();
        var rounds = 3;
        for (var index = 0; index < rounds; index++)
        {
            jobs.Add(await firstClient.PostAsync(TestPlugin.Kind, new { index, steps = 2, stepMs = 150 }, [], null, Cancellation));
            jobs.Add(await secondClient.PostAsync(TestPlugin.Kind, new { index, steps = 2, stepMs = 150 }, [], null, Cancellation));
        }
        foreach (var job in jobs) await job.ResultAsync(Cancellation);

        Assert.Equal(1, worker.Plugin.MostAtOnce);
        Assert.Equal(jobs.Select(job => job.Id).Order(), worker.Plugin.Started.Order());
        Assert.All(jobs, job => Assert.Single(job.Job.Attempts));
    }

    [Fact]
    public async Task A_key_cannot_reach_another_pools_jobs_or_files()
    {
        var (patron, pool, client) = await NewPoolAsync("kept to itself");
        var (stranger, strangersPool, strangersClient) = await NewPoolAsync("the stranger's");
        var picture = new FileInfo(Path.GetTempFileName());
        await File.WriteAllBytesAsync(picture.FullName, "a private picture"u8.ToArray(), Cancellation);
        var sha256 = await client.UploadAsync(picture, Cancellation);
        var job = await client.PostUploadedAsync(TestPlugin.Kind, new { text = "private" }, [sha256], null, Cancellation);

        using var reaching = new TaivernsClient(server.Url, pool, await stranger.NewKeyAsync("client", "a reaching quest giver", strangersPool), server.Http);
        var read = await Assert.ThrowsAsync<TaivernsException>(() => reaching.GetAsync(job.Id, Cancellation));
        var downloaded = await Assert.ThrowsAsync<TaivernsException>(() => reaching.DownloadAsync(sha256, new FileInfo(Path.GetTempFileName()), Cancellation));
        var fromOwnPool = await Assert.ThrowsAsync<TaivernsException>(() => strangersClient.DownloadAsync(sha256, new FileInfo(Path.GetTempFileName()), Cancellation));
        var strangersWorkerKey = await stranger.NewKeyAsync("worker", "a reaching peon");
        var connecting = await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(pool, strangersWorkerKey));

        Assert.Equal(HttpStatusCode.NotFound, read.Status);
        Assert.Equal(HttpStatusCode.NotFound, downloaded.Status);
        Assert.Equal(HttpStatusCode.NotFound, fromOwnPool.Status);
        Assert.NotNull(connecting);
        Assert.Equal(JobState.Queued, (await job.RefreshAsync(Cancellation)).State);
    }

    private async Task ConnectAsync(string pool, string workerKey)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {workerKey}");
        await socket.ConnectAsync(new Uri(new Uri(server.Url.ToString().Replace("http", "ws")), $"/pools/{pool}/workers/connect"), Cancellation);
    }
}
