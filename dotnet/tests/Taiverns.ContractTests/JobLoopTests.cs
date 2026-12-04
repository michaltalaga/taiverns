using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Testing;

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

    [Fact]
    public async Task A_job_goes_to_the_worker_and_its_loot_comes_back()
    {
        var (patron, pool, client) = await NewPoolAsync("one job");
        var worker = await StartWorkerAsync(patron, pool);
        var picture = new FileInfo(Path.GetTempFileName());
        await File.WriteAllBytesAsync(picture.FullName, "an input picture, in bytes"u8.ToArray(), Cancellation);

        var job = await client.PostAsync(TestPlugin.Kind, new { text = "turn it into a watercolour", steps = 4, stepMs = 400, seed = 42 }, [picture], new JobOptions(Model: RunningWorker.ModelId), Cancellation);
        var progress = new List<Progress>();
        await foreach (var reported in job.ProgressAsync(Cancellation)) progress.Add(reported);
        var result = await job.ResultAsync(Cancellation);

        Assert.Equal(JobState.Succeeded, job.Job.State);
        Assert.Equal("turn it into a watercolour", result.Output!["input"]!["text"]!.GetValue<string>());
        Assert.Equal(RunningWorker.ModelId, result.Output["model"]!.GetValue<string>());
        Assert.NotEmpty(progress);
        Assert.All(progress, reported => Assert.Equal(("echo", 4), (reported.Stage, reported.Steps)));
        var output = new FileInfo(Path.GetTempFileName());
        await client.DownloadAsync(Assert.Single(result.Files), output, Cancellation);
        Assert.Equal("an input picture, in bytes"u8.ToArray(), await File.ReadAllBytesAsync(output.FullName, Cancellation));
        var attempt = Assert.Single(job.Job.Attempts);
        Assert.Equal(AttemptOutcome.Succeeded, attempt.Outcome);
        Assert.Equal(("test", 42L, RunningWorker.ModelId), (attempt.Record!.Plugin, attempt.Record.Seed, attempt.Record.Model!.Id));
        Assert.Equal(4, attempt.Record.Parameters!["steps"]!.GetValue<int>());
        Assert.Equal([RunningWorker.ModelId], worker.Plugin.Loaded);
    }

    [Fact]
    public async Task A_model_already_loaded_is_not_loaded_again()
    {
        var (patron, pool, client) = await NewPoolAsync("one model");
        var worker = await StartWorkerAsync(patron, pool);

        await (await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: RunningWorker.ModelId), Cancellation)).ResultAsync(Cancellation);
        await (await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: RunningWorker.ModelId), Cancellation)).ResultAsync(Cancellation);

        Assert.Equal([RunningWorker.ModelId], worker.Plugin.Loaded);
        Assert.Equal(0, worker.Plugin.Unloads);
    }

    [Fact]
    public async Task A_plugin_failure_is_final()
    {
        var (patron, pool, client) = await NewPoolAsync("a failure");
        await StartWorkerAsync(patron, pool);

        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 1, fail = new { message = "the prompt is empty", code = "emptyPrompt" } }, [], null, Cancellation);
        var failure = await Assert.ThrowsAsync<JobFailedException>(() => job.ResultAsync(Cancellation));

        Assert.Equal(JobState.Failed, failure.Job.State);
        Assert.Equal(new JobError("emptyPrompt", "the prompt is empty", false), failure.Job.Error);
        Assert.Equal(AttemptOutcome.Failed, Assert.Single(failure.Job.Attempts).Outcome);
    }

    [Fact]
    public async Task A_retryable_failure_is_tried_again_up_to_its_attempts()
    {
        var (patron, pool, client) = await NewPoolAsync("retries");
        await StartWorkerAsync(patron, pool);

        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 1, fail = new { message = "the GPU ran out of memory", code = "outOfMemory", retryable = true } }, [], new JobOptions(MaxAttempts: 2), Cancellation);
        var failure = await Assert.ThrowsAsync<JobFailedException>(() => job.ResultAsync(Cancellation));

        Assert.Equal([AttemptOutcome.Failed, AttemptOutcome.Failed], failure.Job.Attempts.Select(attempt => attempt.Outcome));
        Assert.Equal("outOfMemory", failure.Job.Error!.Code);
    }

    [Fact]
    public async Task A_cancelled_job_stops_its_worker_which_takes_the_next()
    {
        var (patron, pool, client) = await NewPoolAsync("a cancel");
        var worker = await StartWorkerAsync(patron, pool);

        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 100, stepMs = 200 }, [], null, Cancellation);
        await foreach (var _ in job.ProgressAsync(Cancellation)) break;
        await job.CancelAsync(Cancellation);
        var next = await client.PostAsync(TestPlugin.Kind, new { text = "next" }, [], null, Cancellation);
        var result = await next.ResultAsync(Cancellation);

        Assert.Equal(JobState.Cancelled, (await job.RefreshAsync(Cancellation)).State);
        Assert.Equal("next", result.Output!["input"]!["text"]!.GetValue<string>());
        Assert.Equal([job.Id, next.Id], worker.Plugin.Started);
    }

    [Fact]
    public async Task A_job_whose_worker_is_killed_comes_back_to_another()
    {
        var (patron, pool, client) = await NewPoolAsync("a killed peon");
        var first = await StartWorkerAsync(patron, pool);
        var job = await client.PostAsync(TestPlugin.Kind, new { text = "survive", steps = 10, stepMs = 300 }, [], null, Cancellation);
        await foreach (var _ in job.ProgressAsync(Cancellation)) break;

        await first.KillAsync();
        var second = await StartWorkerAsync(patron, pool);
        var result = await job.ResultAsync(Cancellation);

        Assert.Equal("survive", result.Output!["input"]!["text"]!.GetValue<string>());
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
        for (var index = 0; index < 3; index++)
        {
            jobs.Add(await firstClient.PostAsync(TestPlugin.Kind, new { index, steps = 2, stepMs = 150 }, [], null, Cancellation));
            jobs.Add(await secondClient.PostAsync(TestPlugin.Kind, new { index, steps = 2, stepMs = 150 }, [], null, Cancellation));
        }
        foreach (var job in jobs) await job.ResultAsync(Cancellation);

        Assert.Equal(1, worker.Plugin.MostAtOnce);
        Assert.Equal(6, worker.Plugin.Started.Count);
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

        Assert.Equal((HttpStatusCode.NotFound, "notFound"), (read.Status, read.Code));
        Assert.Equal((HttpStatusCode.NotFound, "notFound"), (downloaded.Status, downloaded.Code));
        Assert.Equal((HttpStatusCode.NotFound, "notFound"), (fromOwnPool.Status, fromOwnPool.Code));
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
