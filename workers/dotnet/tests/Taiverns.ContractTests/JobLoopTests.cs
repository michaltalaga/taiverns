using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;
using Taiverns.Worker.Plugins;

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

    private async Task<RunningWorker> StartWorkerAsync(User user, params string[] pools)
    {
        var worker = await user.StartWorkerAsync(pools);
        workers.Add(worker);
        return worker;
    }

    /// <summary>A user's pool, and a client of it. <paramref name="store"/>: with the server's bucket connected as its store, by default where the client needs it (<see cref="User.OpenPoolAsync"/>).</summary>
    private async Task<(User User, string Pool, TaivernsClient Client)> NewPoolAsync(string name, bool? store = null)
    {
        var user = await server.NewUserAsync($"{name}'s owner");
        var pool = await user.OpenPoolAsync(name, store);
        return (user, pool, await user.NewClientAsync(pool));
    }

    private async Task<FileInfo> TempFileAsync(byte[] bytes)
    {
        var file = new FileInfo(Path.GetTempFileName());
        await File.WriteAllBytesAsync(file.FullName, bytes, Cancellation);
        return file;
    }

    /// <summary>The bytes of a file a client downloads, as it would a job's loot.</summary>
    private async Task<byte[]> DownloadAsync(TaivernsClient client, string sha256)
    {
        var file = new FileInfo(Path.GetTempFileName());
        await client.DownloadAsync(sha256, file, Cancellation);
        return await File.ReadAllBytesAsync(file.FullName, Cancellation);
    }

    /// <summary>How the files of a job that went as it should went: directly within this machine, or through the store for a client that can't connect directly.</summary>
    private static TransferRecord DirectOrStore { get; } = Server.ClientConnectsDirectly ? new(TransferPath.Local, TransferPath.Local) : new(TransferPath.Store, TransferPath.Store);

    /// <summary>A model of the pool for the test plugin, with one small made-up file uploaded to the pool's store, which the pool must have.</summary>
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
        var (user, pool, client) = await NewPoolAsync("one job", store: true);
        var worker = await StartWorkerAsync(user, pool);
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
        Assert.Equal((PluginNames.Of(worker.Plugin), worker.Plugin.Version, ModelId(model)), (attempt.Record!.Plugin, attempt.Record.PluginVersion, attempt.Record.Model!.Id));
        Assert.Equal((seed, steps), (result.Seed, result.Parameters!["steps"]!.GetValue<int>()));
        Assert.Equal(DirectOrStore, attempt.Record.Transfer);
        Assert.Equal([ModelId(model)], worker.Plugin.Loaded);
    }

    [Fact]
    public async Task A_job_of_several_todos_goes_to_one_worker_which_hands_back_each_ones_loot_or_why_it_failed()
    {
        var (user, pool, client) = await NewPoolAsync("several todos");
        var worker = await StartWorkerAsync(user, pool);
        byte[][] bytes = ["a first picture"u8.ToArray(), "a third picture"u8.ToArray()];
        var fail = new { message = "the prompt is empty", code = "emptyPrompt", retryable = false };

        var job = await client.PostTodosAsync(TestPlugin.Kind, [new(new { text = "first", stepMs = 200 }, [await TempFileAsync(bytes[0])]), new(new { stepMs = 200, fail }), new(new { text = "third", stepMs = 200 }, [await TempFileAsync(bytes[1])])], cancellation: Cancellation);
        var progress = new List<Progress>();
        await foreach (var reported in job.ProgressAsync(Cancellation)) progress.Add(reported);
        var results = await job.ResultsAsync(Cancellation);

        Assert.Equal((JobState.Succeeded, 1), (job.Job.State, job.Job.Attempts.Count));
        Assert.Equal([job.Id], worker.Plugin.Started);
        Assert.Equal(["first", null, "third"], results.Select(todo => todo.Output?["input"]?["text"]?.GetValue<string>()));
        Assert.Equal(fail.code, results[1].Error?.Code);
        Assert.Equal(bytes, [await DownloadAsync(client, Assert.Single(results[0].Files)), await DownloadAsync(client, Assert.Single(results[2].Files))]);
        Assert.Equal(progress.Select(reported => reported.Todo).Order(), progress.Select(reported => reported.Todo));
        Assert.Contains(progress, reported => reported is { Todo: 3, Todos: 3 });
        await Assert.ThrowsAsync<InvalidOperationException>(() => job.ResultAsync(Cancellation));
    }

    [Fact]
    public async Task A_job_whose_every_todo_failed_fails_with_the_first_ones_error_and_keeps_each_ones()
    {
        var (user, pool, client) = await NewPoolAsync("every todo failed");
        await StartWorkerAsync(user, pool);
        var fails = new[] { new { message = "the prompt is empty", code = "emptyPrompt", retryable = false }, new { message = "the size is wrong", code = "invalid", retryable = false } };

        var job = await client.PostTodosAsync(TestPlugin.Kind, [.. fails.Select(fail => new NewTodo(new { steps = 1, fail }))], new JobOptions(MaxAttempts: 1), Cancellation);
        var results = await job.ResultsAsync(Cancellation);

        Assert.Equal((JobState.Failed, fails[0].code), (job.Job.State, job.Job.Error?.Code));
        Assert.Equal(fails.Select(fail => fail.code), results.Select(todo => todo.Error?.Code));
    }

    [Fact]
    public async Task Every_stage_the_plugin_reports_reaches_the_quest_giver_in_order_each_with_its_last_step()
    {
        var (user, pool, client) = await NewPoolAsync("quick stages");
        string[] stages = ["loading", "preparing", "sampling", "decoding"];
        const int steps = 4;
        var job = await client.PostAsync(TestPlugin.Kind, new { stages, steps, stepMs = 0 }, cancellation: Cancellation);

        // The quest giver follows the job before a peon takes it, so that it hears all the peon reports.
        await using var events = client.EventsAsync(job.Id, Cancellation).GetAsyncEnumerator(Cancellation);
        Assert.True(await events.MoveNextAsync());
        await StartWorkerAsync(user, pool);
        var heard = new List<Progress>();
        while (await events.MoveNextAsync()) if (events.Current is JobProgressEvent progress) heard.Add(progress.Progress);

        Assert.Equal(JobState.Succeeded, (await job.RefreshAsync(Cancellation)).State);
        Assert.Equal(StageRuns.Expected(stages, steps), StageRuns.Of(heard));
    }

    [Fact]
    public async Task A_jobs_files_go_directly_between_quest_giver_and_peon_with_no_store()
    {
        var (user, pool, client) = await NewPoolAsync("no store", store: false);
        await StartWorkerAsync(user, pool);
        var bytes = "an input picture that stays on this machine, but for the peon"u8.ToArray();
        var picture = await TempFileAsync(bytes);
        if (!Server.ClientConnectsDirectly)
        {
            // The .NET Standard client can only upload, and a pool with no store takes nothing.
            var refused = await Assert.ThrowsAsync<TaivernsException>(() => client.PostAsync(TestPlugin.Kind, new { text = "direct" }, [picture], null, Cancellation));
            Assert.Equal((HttpStatusCode.Conflict, "noStore"), (refused.Status, refused.Code));
            return;
        }

        var job = await client.PostAsync(TestPlugin.Kind, new { text = "direct" }, [picture], null, Cancellation);
        var loot = Assert.Single((await job.ResultAsync(Cancellation)).Files);
        using var elsewhere = await user.NewClientAsync(pool);
        var notStored = await Assert.ThrowsAsync<TaivernsException>(() => elsewhere.DownloadAsync(loot, new FileInfo(Path.GetTempFileName()), Cancellation));

        Assert.Equal(bytes, await DownloadAsync(client, loot));
        Assert.Equal(new TransferRecord(TransferPath.Local, TransferPath.Local), Assert.Single(job.Job.Attempts).Record!.Transfer);
        Assert.Equal(HttpStatusCode.NotFound, notStored.Status);
    }

    [Fact]
    public async Task With_no_direct_path_a_jobs_files_go_through_the_store()
    {
        var (user, pool, client) = await NewPoolAsync("no direct path", store: true);
        workers.Add(await user.StartWorkerWithNoDirectPathAsync(pool));
        var bytes = "an input picture that goes the long way round"u8.ToArray();

        var job = await client.PostAsync(TestPlugin.Kind, new { text = "through the store" }, [await TempFileAsync(bytes)], null, Cancellation);
        var loot = Assert.Single((await job.ResultAsync(Cancellation)).Files);

        Assert.Equal(bytes, await DownloadAsync(client, loot));
        Assert.Equal(new TransferRecord(TransferPath.Store, TransferPath.Store), Assert.Single(job.Job.Attempts).Record!.Transfer);
    }

    [Theory]
    [InlineData("onedrive")]
    [InlineData("googleDrive")]
    public async Task A_store_in_an_account_carries_a_jobs_files_and_its_models_both_ways(string kind)
    {
        var (user, pool, client) = await NewPoolAsync($"a store in {kind}", store: false);
        var landed = await user.ConnectAccountStoreAsync(pool, kind);
        Assert.Equal(("?store=connected", $"#/pools/{pool}/storage"), (landed.Query, landed.Fragment));
        workers.Add(await user.StartWorkerWithNoDirectPathAsync(pool));
        // Bigger than a request takes, so that OneDrive's go in parts.
        var bytes = new byte[Server.SingleUploadMaxBytes + 1024 * 1024];
        new Random(7).NextBytes(bytes);
        var model = await AddTestModelAsync(client);

        var job = await client.PostAsync(TestPlugin.Kind, new { text = $"through {kind}" }, [await TempFileAsync(bytes)], new JobOptions(Model: model.Name), Cancellation);
        var result = await job.ResultAsync(Cancellation);

        Assert.Equal(bytes, await DownloadAsync(client, Assert.Single(result.Files)));
        Assert.Equal(ModelId(model), result.Output!["model"]!.GetValue<string>());
        Assert.Equal(new TransferRecord(TransferPath.Store, TransferPath.Store), Assert.Single(job.Job.Attempts).Record!.Transfer);
    }

    [Fact]
    public async Task With_no_direct_path_and_no_store_the_attempt_fails_to_be_tried_again()
    {
        // The .NET Standard client can't post files to a pool with no store at all (above).
        if (!Server.ClientConnectsDirectly) return;
        var (user, pool, client) = await NewPoolAsync("nowhere to go");
        workers.Add(await user.StartWorkerWithNoDirectPathAsync(pool));

        var job = await client.PostAsync(TestPlugin.Kind, new { text = "stuck" }, [await TempFileAsync("an input picture with no way to go"u8.ToArray())], new JobOptions(MaxAttempts: 1), Cancellation);
        var failure = await Assert.ThrowsAsync<JobFailedException>(() => job.ResultAsync(Cancellation));

        var error = Assert.Single(failure.Job.Attempts).Error!;
        Assert.Equal(("noDirectPath", true), (error.Code, error.Retryable));
    }

    [Fact]
    public async Task A_job_whose_quest_giver_went_with_the_only_copy_of_its_files_waits_only_its_time_for_it()
    {
        // The .NET Standard client can't post files to a pool with no store at all (above).
        if (!Server.ClientConnectsDirectly) return;
        var (user, pool, client) = await NewPoolAsync("left alone");
        var away = TimeSpan.FromMinutes(10);
        var before = DateTimeOffset.UtcNow;
        var posted = await client.PostAsync(TestPlugin.Kind, new { text = "left alone" }, [await TempFileAsync("an input picture only its quest giver has"u8.ToArray())], new JobOptions(ClientAwaySeconds: (int)away.TotalSeconds), Cancellation);
        Assert.Equal((int)away.TotalSeconds, posted.Job.ClientAwaySeconds);
        client.Dispose();

        using var later = await user.NewClientAsync(pool);
        var job = await later.FindAsync(posted.Id, Cancellation);
        while ((await job.RefreshAsync(Cancellation)).Waiting is not { Reason: WaitingReason.ClientAway, Until: not null }) await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);

        Assert.InRange(job.Job.Waiting!.Until!.Value, before + away, DateTimeOffset.UtcNow + away);
        await job.CancelAsync(Cancellation);
    }

    [Fact]
    public async Task A_job_posted_to_a_pool_with_a_store_needs_nothing_of_its_quest_giver_once_its_files_are_copied_there()
    {
        var (user, pool, client) = await NewPoolAsync("copied to the store", store: true);
        var bytes = "an input picture copied to the store as its job is posted"u8.ToArray();
        var posted = await client.PostAsync(TestPlugin.Kind, new { text = "left behind" }, [await TempFileAsync(bytes)], null, Cancellation);
        foreach (var sha256 in posted.Job.Todos.SelectMany(todo => todo.Files.Prepend(todo.Input!.Sha256))) await StoredAsync(client, sha256);
        client.Dispose();
        await StartWorkerAsync(user, pool);

        using var later = await user.NewClientAsync(pool);
        var job = await later.FindAsync(posted.Id, Cancellation);
        var loot = Assert.Single((await job.ResultAsync(Cancellation)).Files);

        Assert.Equal(bytes, await DownloadAsync(later, loot));
        Assert.Equal(new TransferRecord(TransferPath.Store, TransferPath.Store), Assert.Single(job.Job.Attempts).Record!.Transfer);
    }

    /// <summary>Waits until the pool's store holds the file.</summary>
    private async Task StoredAsync(TaivernsClient client, string sha256)
    {
        while (true)
        {
            try
            {
                await DownloadAsync(client, sha256);
                return;
            }
            catch (TaivernsException) { await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation); }
        }
    }

    [Fact]
    public async Task The_loot_of_a_quest_giver_that_has_gone_waits_in_the_store()
    {
        var (user, pool, client) = await NewPoolAsync("gone", store: true);
        var bytes = "an input picture left in the store"u8.ToArray();
        var sha256 = await client.UploadAsync(await TempFileAsync(bytes), Cancellation);
        var posted = await client.PostUploadedAsync(TestPlugin.Kind, new { text = "left behind" }, [sha256], null, Cancellation);
        client.Dispose();
        await StartWorkerAsync(user, pool);

        using var later = await user.NewClientAsync(pool);
        var job = await later.FindAsync(posted.Id, Cancellation);
        var loot = Assert.Single((await job.ResultAsync(Cancellation)).Files);

        Assert.Equal(bytes, await DownloadAsync(later, loot));
        Assert.Equal(new TransferRecord(TransferPath.Store, TransferPath.Store), Assert.Single(job.Job.Attempts).Record!.Transfer);
    }

    [Fact]
    public async Task A_job_of_several_todos_uploaded_beforehand_needs_nothing_of_its_quest_giver_which_collects_the_loot_from_the_store_later()
    {
        var (user, pool, client) = await NewPoolAsync("several todos gone", store: true);
        byte[][] pictures = ["a first picture left in the store"u8.ToArray(), "a second picture left in the store"u8.ToArray()];
        var files = new List<string>();
        foreach (var picture in pictures) files.Add(await client.UploadAsync(await TempFileAsync(picture), Cancellation));
        var posted = await client.PostUploadedTodosAsync(TestPlugin.Kind, [new UploadedTodo(new { text = "first" }, [files[0]]), new UploadedTodo(new { text = "second" }, [files[1]])], null, Cancellation);
        client.Dispose();
        await StartWorkerAsync(user, pool);

        using var later = await user.NewClientAsync(pool);
        var job = await later.FindAsync(posted.Id, Cancellation);
        var results = await job.ResultsAsync(Cancellation);

        Assert.Equal(["first", "second"], results.Select(todo => todo.Output?["input"]?["text"]?.GetValue<string>()));
        for (var index = 0; index < pictures.Length; index++) Assert.Equal(pictures[index], await DownloadAsync(later, Assert.Single(results[index].Files)));
        Assert.Equal(new TransferRecord(TransferPath.Store, TransferPath.Store), Assert.Single(job.Job.Attempts).Record!.Transfer);
    }

    [Fact]
    public async Task A_worker_shows_the_job_in_hand_and_its_progress_then_how_it_ended()
    {
        var (user, pool, client) = await NewPoolAsync("status", store: true);
        var heard = new RecordingSink();
        var worker = await user.StartWorkerWithStatusAsync(heard, pool);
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
        var (user, pool, client) = await NewPoolAsync("stopped");
        var heard = new RecordingSink();
        var worker = await user.StartWorkerWithStatusAsync(heard, pool);
        workers.Add(worker);

        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 50, stepMs = 200 }, [], cancellation: Cancellation);
        while (worker.Worker.Status().Job is not { Phase: JobPhase.Running }) await Task.Delay(50, Cancellation);
        await job.CancelAsync(Cancellation);
        EndedJob? ended;
        while ((ended = heard.Ended.FirstOrDefault(each => each.Id == job.Id)) is null) await Task.Delay(50, Cancellation);

        Assert.Equal(JobOutcome.Stopped, ended.Outcome);
        Assert.NotNull(ended.Reason);
    }

    [Fact]
    public async Task A_job_done_ends_as_done_on_the_worker_though_its_heartbeats_cross_the_report()
    {
        var (user, pool, client) = await NewPoolAsync("crossed");
        var heard = new RecordingSink();
        // The server takes the report at once, and the peon hears so a second later: meanwhile its heartbeats still carry
        // the job, which is no longer its own, and the server answers each with a cancel.
        var worker = await user.StartWorkerWithLateReportsAsync(heard, TimeSpan.FromSeconds(1), pool);
        workers.Add(worker);

        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], cancellation: Cancellation);
        await job.ResultAsync(Cancellation);
        EndedJob? ended;
        while ((ended = heard.Ended.FirstOrDefault(each => each.Id == job.Id)) is null) await Task.Delay(50, Cancellation);

        Assert.Equal((JobOutcome.Done, null), (ended.Outcome, ended.Reason));
    }

    [Fact]
    public async Task A_worker_shows_each_todo_its_input_how_it_ended_and_pictures_of_its_images()
    {
        var (user, pool, client) = await NewPoolAsync("todos shown", store: true);
        var heard = new RecordingSink();
        var worker = await user.StartWorkerWithStatusAsync(heard, pool);
        workers.Add(worker);
        var bytes = ImageFiles.Png(new Picture(4, 2, 3, new byte[4 * 2 * 3]), []);
        var picture = await TempFileAsync(bytes);
        var (text, seed, error) = ("turn it into a watercolour", 7L, "the prompt is empty");

        var job = await client.PostTodosAsync(TestPlugin.Kind, [new NewTodo(new { text, steps = 1, seed }, [picture]), new NewTodo(new { steps = 1, fail = new { message = error } }, null)], cancellation: Cancellation);
        await job.ResultsAsync(Cancellation);
        // The input's picture, and the loot's, a copy of it.
        while (heard.Ended.All(each => each.Id != job.Id) || heard.Pictures.Count(each => each.Id == job.Id) < 2) await Task.Delay(50, Cancellation);

        var todos = Assert.Single(heard.Todos, each => each.Id == job.Id);
        Assert.Equal(text, todos.Todos[0].Input!.Value.GetProperty("text").GetString());
        Assert.Equal([Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))], todos.Todos[0].Files);
        Assert.Empty(todos.Todos[1].Files);
        Assert.Equal([(1, (long?)seed, (string?)null), (2, null, error)], heard.EndedTodos.Where(each => each.Id == job.Id).Select(each => (each.Todo, each.Seed, each.Error)));
        Assert.Equal([(1, todos.Todos[0].Files[0]), (1, null)], heard.Pictures.Where(each => each.Id == job.Id).Select(each => (each.Todo, each.File)).OrderBy(each => each.File is null));
    }

    private sealed class RecordingSink : IStatusSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<WorkerStatus> Statuses { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<EndedJob> Ended { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<JobTodos> Todos { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<EndedTodo> EndedTodos { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<TodoPicture> Pictures { get; } = new();

        public void Log(LogLine line) { }
        public void Status(WorkerStatus status) => Statuses.Enqueue(status);
        public void JobEnded(EndedJob job) => Ended.Enqueue(job);
        void IStatusSink.Todos(JobTodos todos) => Todos.Enqueue(todos);
        public void TodoEnded(EndedTodo todo) => EndedTodos.Enqueue(todo);
        public void Picture(TodoPicture picture) => Pictures.Enqueue(picture);
    }

    [Fact]
    public async Task A_model_already_loaded_is_not_loaded_again()
    {
        var (user, pool, client) = await NewPoolAsync("one model", store: true);
        var worker = await StartWorkerAsync(user, pool);
        var model = await AddTestModelAsync(client);

        await (await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: model.Name), Cancellation)).ResultAsync(Cancellation);
        await (await client.PostAsync(TestPlugin.Kind, new { steps = 1 }, [], new JobOptions(Model: model.Name), Cancellation)).ResultAsync(Cancellation);

        Assert.Equal([ModelId(model)], worker.Plugin.Loaded);
        Assert.Equal(0, worker.Plugin.Unloads);
    }

    [Fact]
    public async Task A_plugin_failure_is_final()
    {
        var (user, pool, client) = await NewPoolAsync("a failure");
        await StartWorkerAsync(user, pool);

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
        var (user, pool, client) = await NewPoolAsync("retries");
        await StartWorkerAsync(user, pool);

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
        var (user, pool, client) = await NewPoolAsync("a cancel");
        var worker = await StartWorkerAsync(user, pool);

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
    public async Task A_stopped_worker_returns_only_once_its_job_in_hand_has_stopped()
    {
        var (user, pool, client) = await NewPoolAsync("pulled plug");
        var worker = await StartWorkerAsync(user, pool);

        // The plugin takes a second to stop, as one that finishes its step first.
        var job = await client.PostAsync(TestPlugin.Kind, new { steps = 100, stepMs = 100, windDownMs = 1000 }, [], null, Cancellation);
        await foreach (var _ in job.ProgressAsync(Cancellation)) break;
        await worker.KillAsync();

        // What the worker started is over, so its caller may clean up after it: its cache folder, the plugins and their engines.
        Assert.Equal(0, worker.Plugin.Running);
    }

    [Fact]
    public async Task A_quest_giver_that_started_again_finds_the_jobs_it_left_and_cancels_them()
    {
        var user = await server.NewUserAsync("a project's owner");
        var pool = await user.OpenPoolAsync("started again");
        var fellow = await server.NewUserAsync("a fellow user");
        await user.AddMemberAsync(pool, fellow);
        using var fellowsClient = new TaivernsClient(ConnectionString.Make(server.Url, pool, await fellow.NewKeyAsync("client", "the fellow's quest giver", pool)), server.Http);
        await fellowsClient.PostAsync(TestPlugin.Kind, new { text = "the fellow's" }, [], null, Cancellation);
        var connection = ConnectionString.Make(server.Url, pool, await user.NewKeyAsync("client", "a quest giver", pool));
        string ended;
        string[] left;
        using (var before = new TaivernsClient(connection, server.Http))
        {
            var cancelled = await before.PostAsync(TestPlugin.Kind, new { text = "cancelled" }, [], null, Cancellation);
            await cancelled.CancelAsync(Cancellation);
            ended = cancelled.Id;
            var first = await before.PostAsync(TestPlugin.Kind, new { text = "first" }, [], null, Cancellation);
            var second = await before.PostAsync(TestPlugin.Kind, new { text = "second" }, [], null, Cancellation);
            left = [second.Id, first.Id];
        }

        using var again = new TaivernsClient(connection, server.Http);
        var open = await ListAsync(again, JobStates.Open);
        foreach (var job in open) await again.CancelAsync(job.Id, Cancellation);

        Assert.Equal(left, open.Select(job => job.Id));
        Assert.All(open, job => Assert.Equal(JobState.Queued, job.State));
        Assert.Empty(await ListAsync(again, JobStates.Open));
        Assert.Equal([.. left, ended], (await ListAsync(again)).Select(job => job.Id));
    }

    [Fact]
    public async Task A_quest_giver_finds_the_jobs_it_tagged_among_its_others()
    {
        var (_, _, client) = await NewPoolAsync("tagged");
        string[] project = ["my project"];
        var first = await client.PostAsync(TestPlugin.Kind, new { text = "first" }, [], new JobOptions(Tags: [.. project, "first task"]), Cancellation);
        var second = await client.PostAsync(TestPlugin.Kind, new { text = "second" }, [], new JobOptions(Tags: [.. project, "second task", .. project]), Cancellation);
        await client.PostAsync(TestPlugin.Kind, new { text = "other" }, [], new JobOptions(Tags: ["another project"]), Cancellation);
        var untagged = await client.PostAsync(TestPlugin.Kind, new { text = "untagged" }, [], null, Cancellation);

        Assert.Equal([.. project, "second task"], second.Job.Tags);
        Assert.Empty(untagged.Job.Tags);
        Assert.Equal([(second.Id, second.Job.Tags), (first.Id, first.Job.Tags)], (await ListAsync(client, null, project)).Select(job => (job.Id, job.Tags)));
        Assert.Equal([first.Id], (await ListAsync(client, JobStates.Open, first.Job.Tags)).Select(job => job.Id));
        Assert.Equal(first.Job.Tags, (await client.GetAsync(first.Id, Cancellation)).Tags);
    }

    private async Task<List<JobSummary>> ListAsync(TaivernsClient client, IEnumerable<JobState>? states = null, IEnumerable<string>? tags = null)
    {
        var listed = new List<JobSummary>();
        await foreach (var job in client.ListAsync(states, tags, Cancellation)) listed.Add(job);
        return listed;
    }

    [Fact]
    public async Task A_job_whose_worker_is_killed_comes_back_to_another()
    {
        var (user, pool, client) = await NewPoolAsync("a killed peon");
        var first = await StartWorkerAsync(user, pool);
        var text = "survive";
        var job = await client.PostAsync(TestPlugin.Kind, new { text, steps = 10, stepMs = 300 }, [], null, Cancellation);
        await foreach (var _ in job.ProgressAsync(Cancellation)) break;

        await first.KillAsync();
        var second = await StartWorkerAsync(user, pool);
        var result = await job.ResultAsync(Cancellation);

        Assert.Equal(text, result.Output!["input"]!["text"]!.GetValue<string>());
        Assert.Equal([AttemptOutcome.Lost, AttemptOutcome.Succeeded], job.Job.Attempts.Select(attempt => attempt.Outcome));
        Assert.NotEqual(job.Job.Attempts[0].Worker, job.Job.Attempts[1].Worker);
        Assert.Equal([job.Id], second.Plugin.Started);
    }

    [Fact]
    public async Task A_worker_serving_two_pools_runs_one_job_at_a_time()
    {
        var (user, first, firstClient) = await NewPoolAsync("the first of two");
        var second = await user.OpenPoolAsync("the second of two");
        var secondClient = await user.NewClientAsync(second);
        var worker = await StartWorkerAsync(user, first, second);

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
        var (user, pool, client) = await NewPoolAsync("kept to itself", store: true);
        var (stranger, strangersPool, strangersClient) = await NewPoolAsync("the stranger's");
        var picture = new FileInfo(Path.GetTempFileName());
        await File.WriteAllBytesAsync(picture.FullName, "a private picture"u8.ToArray(), Cancellation);
        var sha256 = await client.UploadAsync(picture, Cancellation);
        var job = await client.PostUploadedAsync(TestPlugin.Kind, new { text = "private" }, [sha256], null, Cancellation);

        using var reaching = new TaivernsClient(server.Url, pool, await stranger.NewKeyAsync("client", "a reaching quest giver", strangersPool), server.Http);
        var read = await Assert.ThrowsAsync<TaivernsException>(() => reaching.GetAsync(job.Id, Cancellation));
        var downloaded = await Assert.ThrowsAsync<TaivernsException>(() => reaching.DownloadAsync(sha256, new FileInfo(Path.GetTempFileName()), Cancellation));
        var fromOwnPool = await Assert.ThrowsAsync<TaivernsException>(() => strangersClient.DownloadAsync(sha256, new FileInfo(Path.GetTempFileName()), Cancellation));
        var strangersWorkerKey = await stranger.NewKeyAsync("worker", "a reaching peon", strangersPool);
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
