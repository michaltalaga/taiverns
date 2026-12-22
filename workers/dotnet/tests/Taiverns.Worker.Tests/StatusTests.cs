using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Page;
using Taiverns.Worker.Plugins;

namespace Taiverns.Worker.Tests;

/// <summary>Statuses, jobs and log lines made up for the tests, and a sink that records what it hears.</summary>
internal static class Made
{
    public static readonly DateTimeOffset At = new(2100, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public static JobStatus Job(string id, int attempt = 1) => new("my-pool", id, "test.echo", attempt, "my-test-model@1", At, JobPhase.Running, At, new Progress("echo", 1, 3), null);

    public static WorkerStatus Status(JobStatus? job = null, string pool = "my-pool") => new("1.0.0", new Uri("http://localhost:8787"), [new PluginDeclaration("test", "1.2.0", ["test.echo"], [])], new Machine([new Gpu("a GPU", ["vulkan"], 8, 6)], 16, 8), [new PoolStatus(pool, ConnectionState.Connected, At, "worker-1")], job, new LoadedModel("my-test-model@1", "test"), new CacheUse(10, 1000), 1);

    public static EndedJob Ended(JobStatus job, JobOutcome outcome) => new(job.Pool, job.Id, job.Kind, job.Attempt, job.Model, job.StartedAt, At.AddMinutes(1), outcome, null, new Dictionary<string, long> { ["run"] = 60_000 });

    public static string Json<T>(T value) => JsonSerializer.Serialize(value, Wire.Json);

    /// <summary>A job's todos, each with a prompt of its own and one input file.</summary>
    public static JobTodos Todos(string id, int count = 2, int attempt = 1) => new("my-pool", id, attempt, "test.echo", Enumerable.Range(1, count).Select(number => new TodoInput(number, JsonSerializer.SerializeToElement(new { prompt = $"picture {number}" }), [$"{number:x64}"])).ToList());

    /// <summary>A PNG of a grey image of the size given.</summary>
    public static byte[] Png(int width, int height) => ImageFiles.Png(new Picture(width, height, 1, Enumerable.Repeat((byte)128, width * height).ToArray()), []);

    public static TodoPicture Picture(JobTodos job, int todo, byte[] png, string? file = null) => new(job.Pool, job.Id, job.Attempt, todo, file, 2, 1, png);
}

internal sealed class RecordingSink : IStatusSink
{
    public ConcurrentQueue<LogLine> Lines { get; } = new();
    public ConcurrentQueue<WorkerStatus> Statuses { get; } = new();
    public ConcurrentQueue<EndedJob> Ended { get; } = new();
    public ConcurrentQueue<JobTodos> Todos { get; } = new();
    public ConcurrentQueue<EndedTodo> EndedTodos { get; } = new();
    public ConcurrentQueue<TodoPicture> Pictures { get; } = new();
    private readonly SemaphoreSlim pictured = new(0);

    public void Log(LogLine line) => Lines.Enqueue(line);
    public void Status(WorkerStatus status) => Statuses.Enqueue(status);
    public void JobEnded(EndedJob job) => Ended.Enqueue(job);
    void IStatusSink.Todos(JobTodos todos) => Todos.Enqueue(todos);
    public void TodoEnded(EndedTodo todo) => EndedTodos.Enqueue(todo);

    public void Picture(TodoPicture picture)
    {
        Pictures.Enqueue(picture);
        pictured.Release();
    }

    /// <summary>Waits for so many pictures more.</summary>
    public async Task PicturesAsync(int count)
    {
        for (var index = 0; index < count; index++) Assert.True(await pictured.WaitAsync(TimeSpan.FromSeconds(30)), "A picture didn't come.");
    }
}

public sealed class StatusBoardTests
{
    private DateTimeOffset clock = Made.At;

    private StatusBoard NewBoard() => new(watched: true, () => clock);

    [Fact]
    public void A_crash_on_a_quest_records_the_quest_as_lost_and_the_crash_with_its_exit_code()
    {
        var board = NewBoard();
        var job = Made.Job("job-1");
        const int crashed = unchecked((int)0xC0000005);
        board.PeonStarted();
        board.Status(Made.Status(job));

        clock += TimeSpan.FromMinutes(3);
        board.PeonExited(crashed);

        var state = board.Snapshot();
        var lost = Assert.Single(state.Jobs);
        Assert.Equal((job.Id, job.Attempt, JobOutcome.Lost), (lost.Id, lost.Attempt, lost.Outcome));
        var crash = Assert.Single(state.Crashes);
        Assert.Equal((crashed, job.Id, clock), (crash.ExitCode, crash.JobId, crash.At));
        Assert.Null(state.RunningSince);
    }

    [Fact]
    public void After_a_crash_the_last_status_stays_with_no_job_no_model_and_no_connection()
    {
        var board = NewBoard();
        var status = Made.Status(Made.Job("job-1"));
        board.PeonStarted();
        board.Status(status);

        board.PeonExited(1);

        var kept = board.Snapshot().Worker!;
        Assert.Equal((null, null), (kept.Job, kept.Loaded));
        Assert.Equal(status.Pools.Select(pool => (pool.Pool, ConnectionState.Disconnected)), kept.Pools.Select(pool => (pool.Pool, pool.State)));
        Assert.Equal(Made.Json(status.Machine), Made.Json(kept.Machine));
    }

    [Fact]
    public void A_quest_that_ended_before_the_crash_is_not_lost_as_well()
    {
        var board = NewBoard();
        var job = Made.Job("job-1");
        board.PeonStarted();
        board.Status(Made.Status(job));
        board.JobEnded(Made.Ended(job, JobOutcome.Done));

        board.PeonExited(1);

        Assert.Equal([JobOutcome.Done], board.Snapshot().Jobs.Select(ended => ended.Outcome));
    }

    [Fact]
    public void A_peon_that_stops_on_purpose_did_not_crash()
    {
        var board = NewBoard();
        board.PeonStarted();

        board.PeonExited(0);

        Assert.Empty(board.Snapshot().Crashes);
    }

    [Fact]
    public void A_status_that_comes_after_its_run_ended_is_dropped()
    {
        var board = NewBoard();
        board.PeonStarted();
        board.PeonExited(1);

        board.Status(Made.Status());

        Assert.Null(board.Snapshot().Worker);
    }

    [Fact]
    public void Waiting_to_start_again_says_when_and_starting_clears_it()
    {
        var board = NewBoard();
        var wait = TimeSpan.FromSeconds(4);
        board.PeonStarted();
        board.PeonExited(1);

        board.Restarting(wait);
        Assert.Equal(clock + wait, board.Snapshot().RestartAt);

        board.PeonStarted();
        Assert.Null(board.Snapshot().RestartAt);
        Assert.Equal(2, board.Snapshot().Runs);
    }

    [Fact]
    public void The_log_keeps_its_newest_lines_numbered_in_the_order_they_came()
    {
        var board = NewBoard();
        var extra = 5;
        var texts = Enumerable.Range(1, StatusBoard.LogLines + extra).Select(number => $"line {number}").ToList();

        foreach (var text in texts) board.Log(new LogLine(clock, text));

        var kept = board.LogAfter(0);
        Assert.Equal(texts[extra..], kept.Select(line => line.Text));
        Assert.Equal(texts.Count, board.Snapshot().Logged);
        Assert.Equal(kept.Select(line => line.Number).Order(), kept.Select(line => line.Number));
        Assert.Equal(texts[^2..], board.LogAfter(kept[^3].Number).Select(line => line.Text));
    }

    [Fact]
    public void It_keeps_only_the_newest_quests_newest_first()
    {
        var board = NewBoard();
        var jobs = Enumerable.Range(1, StatusBoard.Jobs + 3).Select(number => Made.Job($"job-{number}")).ToList();

        foreach (var job in jobs) board.JobEnded(Made.Ended(job, JobOutcome.Done));

        Assert.Equal(jobs.AsEnumerable().Reverse().Take(StatusBoard.Jobs).Select(job => job.Id), board.Snapshot().Jobs.Select(job => job.Id));
    }

    [Fact]
    public void A_jobs_todos_are_kept_with_how_each_ended_and_their_pictures_each_change_a_new_version()
    {
        var board = NewBoard();
        var job = Made.Todos("job-1");
        var (input, loot) = (Made.Png(1, 1), Made.Png(2, 2));

        board.Todos(job);
        var started = Assert.Single(board.Snapshot().Todos);
        board.Picture(Made.Picture(job, 1, input, job.Todos[0].Files[0]));
        board.TodoEnded(new EndedTodo(job.Pool, job.Id, job.Attempt, 1, 42, null));
        board.Picture(Made.Picture(job, 1, loot));
        board.TodoEnded(new EndedTodo(job.Pool, job.Id, job.Attempt, 2, null, "the prompt is empty"));

        var mark = Assert.Single(board.Snapshot().Todos);
        var view = board.TodosOf(job.Id, job.Attempt)!;
        Assert.Equal((job.Id, job.Attempt), (mark.Id, mark.Attempt));
        Assert.True(mark.Version > started.Version);
        Assert.Equal(mark.Version, view.Version);
        Assert.Equal(job.Todos.Select(todo => (todo.Number, todo.Input!.Value.GetRawText(), todo.Files[0])), view.Todos.Select(todo => (todo.Number, todo.Input!.Value.GetRawText(), todo.Files[0])));
        Assert.Equal([(true, (long?)42, (string?)null), (true, null, "the prompt is empty")], view.Todos.Select(todo => (todo.Ended, todo.Seed, todo.Error)));
        var (inputPicture, lootPicture) = (Assert.Single(view.Todos[0].Inputs), Assert.Single(view.Todos[0].Loot));
        Assert.Equal(job.Todos[0].Files[0], inputPicture.File);
        Assert.Null(lootPicture.File);
        Assert.Equal(input, board.PictureOf(inputPicture.Id));
        Assert.Equal(loot, board.PictureOf(lootPicture.Id));
    }

    [Fact]
    public void Only_the_newest_jobs_todos_are_kept_and_their_pictures_go_with_them()
    {
        var board = NewBoard();
        var jobs = Enumerable.Range(1, StatusBoard.TodoJobs + 1).Select(number => Made.Todos($"job-{number}", count: 1)).ToList();
        var first = jobs[0];
        board.Todos(first);
        board.Picture(Made.Picture(first, 1, Made.Png(1, 1)));
        var picture = Assert.Single(board.TodosOf(first.Id, first.Attempt)!.Todos[0].Loot);

        foreach (var job in jobs.Skip(1)) board.Todos(job);

        Assert.Equal(jobs.Skip(1).Reverse().Select(job => job.Id), board.Snapshot().Todos.Select(mark => mark.Id));
        Assert.Null(board.TodosOf(first.Id, first.Attempt));
        Assert.Null(board.PictureOf(picture.Id));
    }

    [Fact]
    public void Pictures_past_what_it_keeps_go_oldest_first()
    {
        var board = NewBoard();
        var job = Made.Todos("job-1");
        var half = new byte[StatusBoard.PictureBytes / 2];
        board.Todos(job);

        board.Picture(Made.Picture(job, 1, half));
        board.Picture(Made.Picture(job, 2, half));
        board.Picture(Made.Picture(job, 2, new byte[1]));

        var view = board.TodosOf(job.Id, job.Attempt)!;
        Assert.Empty(view.Todos[0].Loot);
        Assert.Equal(2, view.Todos[1].Loot.Count);
    }

    [Fact]
    public void An_end_or_a_picture_of_a_job_it_doesnt_keep_is_dropped()
    {
        var board = NewBoard();
        var job = Made.Todos("job-1");
        board.Todos(job);
        var before = board.Snapshot().Todos;

        board.TodoEnded(new EndedTodo(job.Pool, "another-job", job.Attempt, 1, null, null));
        board.Picture(Made.Picture(job with { Attempt = job.Attempt + 1 }, 1, Made.Png(1, 1)));
        board.Picture(Made.Picture(job, job.Todos.Count + 1, Made.Png(1, 1)));

        Assert.Equal(before, board.Snapshot().Todos);
        Assert.All(board.TodosOf(job.Id, job.Attempt)!.Todos, todo => Assert.Equal((false, 0), (todo.Ended, todo.Loot.Count)));
    }

    [Fact]
    public void Deleting_a_quest_takes_every_attempt_of_it_with_their_todos_and_pictures_and_leaves_the_others()
    {
        var board = NewBoard();
        var (first, again, other) = (Made.Todos("job-1"), Made.Todos("job-1", attempt: 2), Made.Todos("job-2"));
        foreach (var job in new[] { first, again, other })
        {
            board.Todos(job);
            board.Picture(Made.Picture(job, 1, Made.Png(1, 1)));
            board.JobEnded(Made.Ended(Made.Job(job.Id, job.Attempt), JobOutcome.Done));
        }
        var pictures = new[] { first, again }.Select(job => Assert.Single(board.TodosOf(job.Id, job.Attempt)!.Todos[0].Loot).Id).ToList();
        var version = board.Version;

        Assert.Equal(JobDeletion.Deleted, board.DeleteJob(first.Id));

        var state = board.Snapshot();
        Assert.True(board.Version > version);
        Assert.Equal([other.Id], state.Jobs.Select(job => job.Id));
        Assert.Equal([other.Id], state.Todos.Select(mark => mark.Id));
        Assert.All(new[] { first, again }, job => Assert.Null(board.TodosOf(job.Id, job.Attempt)));
        Assert.All(pictures, id => Assert.Null(board.PictureOf(id)));
        Assert.NotNull(board.TodosOf(other.Id, other.Attempt));
        Assert.Equal(JobDeletion.NotFound, board.DeleteJob(first.Id));
    }

    [Fact]
    public void The_quest_in_hand_is_not_deleted()
    {
        var board = NewBoard();
        var job = Made.Todos("job-1", attempt: 2);
        board.PeonStarted();
        board.JobEnded(Made.Ended(Made.Job(job.Id), JobOutcome.Lost));
        board.Status(Made.Status(Made.Job(job.Id, job.Attempt)));
        board.Todos(job);

        Assert.Equal(JobDeletion.InHand, board.DeleteJob(job.Id));

        Assert.Equal([job.Id], board.Snapshot().Jobs.Select(ended => ended.Id));
        Assert.NotNull(board.TodosOf(job.Id, job.Attempt));
    }

    [Fact]
    public async Task Waiting_for_a_change_ends_when_something_changes()
    {
        var board = NewBoard();
        var seen = board.Version;
        var waiting = board.WaitForChangeAsync(seen, CancellationToken.None);
        Assert.False(waiting.IsCompleted);

        board.Log(new LogLine(clock, "something happened"));

        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5)) > seen);
    }
}

public sealed class StatusPipeTests
{
    [Fact]
    public async Task What_the_peon_says_reaches_the_watchdog_in_order()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new StatusPipeListener();
        var heard = new RecordingSink();
        var reading = listener.ReadAsync(heard, timeout.Token);
        var lines = Enumerable.Range(1, 3).Select(number => new LogLine(Made.At.AddSeconds(number), $"line {number}")).ToList();
        var job = Made.Job("job-1");
        var status = Made.Status(job);
        var ended = Made.Ended(job, JobOutcome.Failed) with { Reason = "the prompt is empty" };

        var todos = Made.Todos(job.Id);
        var endedTodo = new EndedTodo(todos.Pool, todos.Id, todos.Attempt, 1, 42, null);
        var picture = Made.Picture(todos, 1, Made.Png(2, 1));

        await using (var writer = await StatusPipe.ConnectAsync(listener.Name, timeout.Token))
        {
            foreach (var line in lines) writer.Log(line);
            writer.Status(status);
            writer.Todos(todos);
            writer.TodoEnded(endedTodo);
            writer.Picture(picture);
            writer.JobEnded(ended);
        }
        await reading;

        Assert.Equal(lines, heard.Lines);
        Assert.Equal(Made.Json(status), Made.Json(Assert.Single(heard.Statuses)));
        Assert.Equal(Made.Json(ended), Made.Json(Assert.Single(heard.Ended)));
        Assert.Equal(Made.Json(todos), Made.Json(Assert.Single(heard.Todos)));
        Assert.Equal(endedTodo, Assert.Single(heard.EndedTodos));
        Assert.Equal(picture.Png, Assert.Single(heard.Pictures).Png);
    }

    /// <summary>Answers each request with its own path, one that names a test's gate only once the test opens it.</summary>
    private sealed class EchoPage : IPageAnswers
    {
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<PageAnswer> AnswerAsync(PageRequest request, CancellationToken cancellation)
        {
            if (request.Path == "gate") await Gate.Task.WaitAsync(cancellation);
            return PageAnswer.Text(200, $"{request.Method} {request.Path} {request.Body?.GetRawText()}");
        }
    }

    [Fact]
    public async Task What_the_page_asks_through_the_peon_the_watchdog_answers_each_beside_the_others()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new StatusPipeListener();
        var page = new EchoPage();
        var heard = new RecordingSink();
        var reading = listener.ReadAsync(heard, timeout.Token, page);
        static string Said(PageAnswer answer) => System.Text.Encoding.UTF8.GetString(answer.Body);

        await using (var peon = await StatusPipe.ConnectAsync(listener.Name, timeout.Token))
        {
            var held = peon.AnswerAsync(new PageRequest("GET", "gate"), timeout.Token);
            var body = JsonSerializer.SerializeToElement(new { on = true });
            var answers = await Task.WhenAll(Enumerable.Range(1, 5).Select(number => peon.AnswerAsync(new PageRequest("POST", $"plugins/{number}", body), timeout.Token)));
            peon.Log(new LogLine(Made.At, "still heard"));

            Assert.Equal(Enumerable.Range(1, 5).Select(number => $"POST plugins/{number} {body.GetRawText()}"), answers.Select(Said));
            Assert.False(held.IsCompleted);
            page.Gate.SetResult();
            Assert.Equal("GET gate ", Said(await held));
        }
        await reading;

        Assert.Single(heard.Lines);
    }

    [Fact]
    public async Task What_the_page_asks_of_a_watchdog_that_is_gone_waits_no_longer_than_it_is_told()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var listener = new StatusPipeListener();
        var reading = listener.ReadAsync(new RecordingSink(), timeout.Token, new EchoPage());
        await using var peon = await StatusPipe.ConnectAsync(listener.Name, timeout.Token);
        await peon.AnswerAsync(new PageRequest("GET", "state"), timeout.Token);
        using var patience = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        listener.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => peon.AnswerAsync(new PageRequest("GET", "state"), patience.Token));
        try { await reading; } catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    [Fact]
    public async Task A_line_that_is_not_one_is_skipped()
    {
        var line = new LogLine(Made.At, "after the noise");
        var text = $"not json at all\n{Made.Json(new StatusLine(Log: line))}\n";
        var heard = new RecordingSink();

        await StatusPipe.ReadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), heard, CancellationToken.None);

        Assert.Equal([line], heard.Lines);
    }
}

public sealed class PageApiTests
{
    private readonly StatusBoard board = new(watched: true);

    private PageApi Api => new(board, null);

    private Task<PageAnswer> GetAsync(string path) => Api.AnswerAsync(new PageRequest("GET", path), CancellationToken.None);

    [Fact]
    public async Task A_page_that_asks_again_and_again_gets_the_state_with_the_log_lines_it_hasnt_yet()
    {
        foreach (var number in Enumerable.Range(1, 3)) board.Log(new LogLine(Made.At, $"line {number}"));

        var all = JsonSerializer.Deserialize<PageUpdates>((await GetAsync("updates")).Body, Wire.Json)!;
        var newer = JsonSerializer.Deserialize<PageUpdates>((await GetAsync($"updates?after={all.Log[1].Number}")).Body, Wire.Json)!;

        Assert.Equal(board.LogAfter(0), all.Log);
        Assert.Equal([all.Log[2]], newer.Log);
        Assert.Equal(board.StartedAt, newer.State.StartedAt);
    }

    [Fact]
    public async Task The_page_itself_comes_with_no_token_that_would_open_the_machine_s_own()
    {
        await using var page = await StatusPage.StartAsync(board, 0, CancellationToken.None);

        var html = await GetAsync("");

        Assert.Equal((200, true), (html.Status, html.ContentType!.StartsWith("text/html", StringComparison.Ordinal)));
        Assert.DoesNotContain(page.Token, System.Text.Encoding.UTF8.GetString(html.Body), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_name_in_a_path_is_read_as_it_is_written_there()
    {
        const string id = "a job/with ?signs";
        board.JobEnded(Made.Ended(Made.Job(id), JobOutcome.Done));

        var deleted = await Api.AnswerAsync(new PageRequest("DELETE", $"jobs/{Uri.EscapeDataString(id)}"), CancellationToken.None);

        Assert.Equal(204, deleted.Status);
        Assert.Empty(board.Snapshot().Jobs);
    }

    [Theory]
    [InlineData("GET", "nothing/here")]
    [InlineData("GET", "events")]
    [InlineData("PUT", "state")]
    [InlineData("GET", "setup")]
    public async Task What_the_page_doesnt_have_isnt_found(string method, string path) => Assert.Equal(404, (await Api.AnswerAsync(new PageRequest(method, path), CancellationToken.None)).Status);
}

public sealed class StatusPageTests : IAsyncLifetime
{
    private readonly StatusBoard board = new(watched: true);
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private StatusPage page = null!;

    public async Task InitializeAsync() => page = await StatusPage.StartAsync(board, 0, CancellationToken.None);

    public async Task DisposeAsync()
    {
        await page.DisposeAsync();
        http.Dispose();
    }

    [Fact]
    public async Task It_serves_the_page_the_state_and_the_log()
    {
        var line = new LogLine(Made.At, "took job job-1 (test.echo), attempt 1.");
        board.PeonStarted();
        board.Status(Made.Status(Made.Job("job-1")));
        board.Log(line);

        using var html = await http.GetAsync(page.Url);
        var state = await http.GetFromJsonAsync<BoardState>(new Uri(page.Url, "state"), Wire.Json);
        var log = await http.GetFromJsonAsync<List<NumberedLine>>(new Uri(page.Url, "log"), Wire.Json);

        Assert.Equal(HttpStatusCode.OK, html.StatusCode);
        Assert.Equal("text/html", html.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Made.Json(board.Snapshot().Worker), Made.Json(state!.Worker));
        Assert.Equal([line.Text], log!.Select(kept => kept.Text));
    }

    [Fact]
    public async Task It_serves_a_jobs_todos_and_their_pictures_and_says_so_of_those_it_doesnt_keep()
    {
        var job = Made.Todos("job-1");
        var png = Made.Png(2, 1);
        board.Todos(job);
        board.Picture(Made.Picture(job, 1, png));

        var view = await http.GetFromJsonAsync<TodosView>(new Uri(page.Url, $"jobs/{job.Id}/{job.Attempt}"), Wire.Json);
        using var picture = await http.GetAsync(new Uri(page.Url, $"pictures/{Assert.Single(view!.Todos[0].Loot).Id}"));
        using var otherJob = await http.GetAsync(new Uri(page.Url, $"jobs/{job.Id}/{job.Attempt + 1}"));
        using var otherPicture = await http.GetAsync(new Uri(page.Url, "pictures/none"));

        Assert.Equal(Made.Json(board.TodosOf(job.Id, job.Attempt)), Made.Json(view));
        Assert.Equal("image/png", picture.Content.Headers.ContentType!.MediaType);
        Assert.Equal(png, await picture.Content.ReadAsByteArrayAsync());
        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (otherJob.StatusCode, otherPicture.StatusCode));
    }

    [Fact]
    public async Task A_quest_is_deleted_only_at_the_page_s_own_request_and_never_the_one_in_hand()
    {
        board.PeonStarted();
        foreach (var id in new[] { "job-1", "job-2" }) board.JobEnded(Made.Ended(Made.Job(id), JobOutcome.Done));
        board.Status(Made.Status(Made.Job("job-2", attempt: 2)));
        var origin = page.Url.GetLeftPart(UriPartial.Authority);
        async Task<HttpStatusCode> DeleteAsync(string id, string? token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(page.Url, $"jobs/{id}"));
            request.Headers.Add("Origin", origin);
            if (token is not null) request.Headers.Add(StatusPage.TokenHeader, token);
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await DeleteAsync("job-1", token: null));
        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync("job-1", page.Token));
        Assert.Equal(HttpStatusCode.NotFound, await DeleteAsync("job-1", page.Token));
        Assert.Equal(HttpStatusCode.Conflict, await DeleteAsync("job-2", page.Token));
        Assert.Equal(["job-2"], board.Snapshot().Jobs.Select(job => job.Id));
    }

    [Fact]
    public async Task A_request_addressed_to_another_host_is_refused()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(page.Url, "state"));
        request.Headers.Host = "taiverns.example";

        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_events_send_the_state_at_once_then_each_new_log_line()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await http.GetAsync(new Uri(page.Url, "events"), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var events = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);

        Assert.Equal(board.StartedAt, JsonSerializer.Deserialize<BoardState>(await NextAsync(events, "state", timeout.Token), Wire.Json)!.StartedAt);

        var text = "the connection failed";
        board.Log(new LogLine(Made.At, text));
        var lines = JsonSerializer.Deserialize<List<NumberedLine>>(await NextAsync(events, "log", timeout.Token), Wire.Json)!;
        Assert.Equal([text], lines.Select(line => line.Text));
    }

    [Fact]
    public async Task Listening_on_every_address_as_in_a_container_it_is_still_reached_as_localhost_and_only_so()
    {
        await using var everywhere = await StatusPage.StartAsync(new StatusBoard(watched: false), 0, CancellationToken.None, IPAddress.Any);
        using var refused = new HttpRequestMessage(HttpMethod.Get, new Uri(everywhere.Url, "state"));
        refused.Headers.Host = "taiverns.example";

        using var reached = await http.GetAsync(new Uri(everywhere.Url, "state"));
        using var response = await http.SendAsync(refused);

        Assert.Equal("localhost", everywhere.Url.Host);
        Assert.Equal(HttpStatusCode.OK, reached.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_port_already_taken_fails_to_open()
    {
        await Assert.ThrowsAnyAsync<IOException>(() => StatusPage.StartAsync(new StatusBoard(watched: false), page.Url.Port, CancellationToken.None));
    }

    /// <summary>The data of the next event of a type, skipping the others.</summary>
    private static async Task<string> NextAsync(StreamReader events, string type, CancellationToken cancellation)
    {
        var current = "";
        while (await events.ReadLineAsync(cancellation) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal)) current = line["event: ".Length..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal) && current == type) return line["data: ".Length..];
        }
        throw new EndOfStreamException($"The events ended before one of type {type}.");
    }
}

public sealed class WatchedPeonTests
{
    [Fact]
    public async Task A_watched_peon_tells_its_watchdog_what_it_does_over_the_pipe()
    {
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cache = Directory.CreateTempSubdirectory("taiverns-watched-");
        var board = new StatusBoard(watched: true);
        // A server nobody answers at: the peon can't learn which pools it serves, and keeps asking, and says so.
        var arguments = new[] { typeof(TaivernsWorker).Assembly.Location, "worker", "--server", "http://127.0.0.1:9", "--key", "a worker key", "--cache", cache.FullName, "--watched" };
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

        board.PeonStarted();
        var running = Watchdog.RunProcessAsync(host, arguments, TimeSpan.FromSeconds(10), stop.Token, board);
        while (board.Snapshot().Worker?.PoolsNote is null || board.LogAfter(0).Count == 0)
        {
            Assert.False(running.IsCompleted, "The peon ended before it said anything.");
            await board.WaitForChangeAsync(board.Version, timeout.Token);
        }
        await stop.CancelAsync();
        var exitCode = await running.WaitAsync(timeout.Token);

        Assert.Equal(0, exitCode);
        Assert.Empty(board.Snapshot().Worker!.Pools);
        try { cache.Delete(recursive: true); } catch (IOException) { }
    }

    // Runs a watched peon until it logs something, and gives what it logged and what it wrote through its watchdog. With a
    // server nobody answers at, it can't learn which pools it serves, and says so.
    private static async Task<(IReadOnlyList<NumberedLine> Logged, IReadOnlyList<string> Relayed)> UntilAWatchedPeonSaysSomethingAsync(IReadOnlyDictionary<string, string>? environment = null)
    {
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cache = Directory.CreateTempSubdirectory("taiverns-watched-");
        var board = new StatusBoard(watched: true);
        var arguments = new[] { typeof(TaivernsWorker).Assembly.Location, "worker", "--server", "http://127.0.0.1:9", "--key", "a worker key", "--cache", cache.FullName, "--watched" };
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var relayed = new System.Collections.Concurrent.ConcurrentQueue<string>();

        board.PeonStarted();
        var running = Watchdog.RunProcessAsync(host, arguments, TimeSpan.FromSeconds(10), stop.Token, board, output: relayed.Enqueue, environment: environment);
        while (board.LogAfter(0).Count == 0)
        {
            Assert.False(running.IsCompleted, "The peon ended before it said anything.");
            await board.WaitForChangeAsync(board.Version, timeout.Token);
        }
        await stop.CancelAsync();
        await running.WaitAsync(timeout.Token);
        try { cache.Delete(recursive: true); } catch (IOException) { }
        return (board.LogAfter(0), relayed.ToList());
    }

    [Fact]
    public async Task What_a_watched_peon_writes_comes_through_its_watchdog_line_by_line()
    {
        var (logged, relayed) = await UntilAWatchedPeonSaysSomethingAsync();

        // Each line the peon logged came through as it wrote it, after its time.
        foreach (var said in logged.Select(line => line.Text.Split('\n')[0]))
            Assert.Contains(relayed, line => line.EndsWith(said, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_watched_peon_writes_in_colour_only_where_its_watchdog_says_its_console_shows_colours()
    {
        var (_, styled) = await UntilAWatchedPeonSaysSomethingAsync(new Dictionary<string, string> { [Terminal.StyledVariable] = "1" });
        var (_, plain) = await UntilAWatchedPeonSaysSomethingAsync();

        Assert.Contains(styled, line => line.Contains('\u001b', StringComparison.Ordinal));
        Assert.DoesNotContain(plain, line => line.Contains('\u001b', StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_a_child_writes_is_handed_on_a_line_at_a_time()
    {
        var lines = new List<string>();

        await Watchdog.RelayAsync(new StringReader("first\r\nsecond\n\nlast, with no end"), lines.Add);

        Assert.Equal(["first", "second", "", "last, with no end"], lines);
    }

    [Fact]
    public async Task A_watched_peon_asked_to_drain_with_no_job_in_hand_ends_on_its_own()
    {
        using var stop = new CancellationTokenSource();
        using var drain = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cache = Directory.CreateTempSubdirectory("taiverns-watched-");
        var board = new StatusBoard(watched: true);
        var arguments = new[] { typeof(TaivernsWorker).Assembly.Location, "worker", "--server", "http://127.0.0.1:9", "--key", "a worker key", "--cache", cache.FullName, "--watched" };
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

        board.PeonStarted();
        var running = Watchdog.RunProcessAsync(host, arguments, TimeSpan.FromSeconds(10), stop.Token, board, drain.Token);
        while (board.Snapshot().Worker is null)
        {
            Assert.False(running.IsCompleted, "The peon ended before it said anything.");
            await board.WaitForChangeAsync(board.Version, timeout.Token);
        }
        var saidBefore = board.LogAfter(0).Count;
        await drain.CancelAsync();
        var exitCode = await running.WaitAsync(timeout.Token);

        Assert.Equal(0, exitCode);
        Assert.False(stop.IsCancellationRequested);
        // What it said as it ended reached its watchdog: its process ends at once, but only once that is out.
        Assert.True(board.LogAfter(0).Count > saidBefore);
        try { cache.Delete(recursive: true); } catch (IOException) { }
    }
}

public sealed class TodosForPageTests
{
    [Fact]
    public async Task A_job_says_its_todos_at_once_each_end_once_and_pictures_of_the_images_among_its_files_and_loot()
    {
        var folder = Directory.CreateTempSubdirectory("taiverns-todos-page-");
        var (image, notImage, loot) = (Write(folder, Made.Png(30, 20)), Write(folder, "not an image"u8.ToArray()), Write(folder, Made.Png(10, 40)));
        List<Todo> todos = [new(1, new JsonObject { ["prompt"] = "picture 1" }, [image, notImage]), new(2, null, [])];
        var sink = new RecordingSink();
        var page = new TodosForPage(sink, "my-pool", "job-1", 2);

        page.Started("test.echo", todos);
        await sink.PicturesAsync(1);
        var said = Assert.Single(sink.Todos);
        page.Ended(todos[0], new TodoResult(null, [loot], Seed: 42));
        await sink.PicturesAsync(1);
        page.EndedAll(todos, new JobResult([new TodoResult(null, [loot]), new TodoResult(null, [], Error: new PluginException("the prompt is empty"))]));

        Assert.Equal(("my-pool", "job-1", 2, "test.echo"), (said.Pool, said.Id, said.Attempt, said.Kind));
        Assert.Equal(todos.Select(todo => todo.Files.Select(file => file.Name)), said.Todos.Select(todo => todo.Files));
        Assert.Equal(todos[0].Input!.ToJsonString(), said.Todos[0].Input!.Value.GetRawText());
        Assert.Null(said.Todos[1].Input);
        Assert.Equal([(1, (long?)42, (string?)null), (2, null, "the prompt is empty")], sink.EndedTodos.Select(ended => (ended.Todo, ended.Seed, ended.Error)));
        Assert.Equal([(1, image.Name, 30, 20), (1, null, 10, 40)], sink.Pictures.Select(picture => (picture.Todo, picture.File, picture.Width, picture.Height)));
        folder.Delete(recursive: true);
    }

    [Fact]
    public void An_input_is_shown_with_its_long_strings_and_arrays_cut_and_one_still_too_long_as_the_start_of_its_text()
    {
        var input = new JsonObject
        {
            ["prompt"] = new string('a', TodosForPage.StringLength * 2),
            ["steps"] = 20,
            ["items"] = new JsonArray(Enumerable.Range(0, TodosForPage.ArrayItems + 1).Select(item => (JsonNode?)item).ToArray()),
        };
        var big = new JsonObject(Enumerable.Range(0, TodosForPage.InputBytes / 10).Select(index => KeyValuePair.Create($"setting{index}", (JsonNode?)index)));

        var shown = TodosForPage.Shown(input)!.Value;
        var bigShown = TodosForPage.Shown(big)!.Value;

        Assert.True(shown.GetProperty("prompt").GetString()!.Length < TodosForPage.StringLength * 2);
        Assert.StartsWith(new string('a', TodosForPage.StringLength), shown.GetProperty("prompt").GetString());
        Assert.Equal(20, shown.GetProperty("steps").GetInt32());
        Assert.Equal(TodosForPage.ArrayItems + 1, shown.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.String, shown.GetProperty("items")[TodosForPage.ArrayItems].ValueKind);
        Assert.Equal(JsonValueKind.String, bigShown.ValueKind);
        Assert.StartsWith(big.ToJsonString()[..TodosForPage.InputBytes], bigShown.GetString());
        Assert.Null(TodosForPage.Shown(null));
    }

    [Fact]
    public void A_picture_is_no_bigger_than_its_side_keeps_the_images_shape_and_size_and_is_none_of_what_isnt_an_image()
    {
        var (width, height) = (Thumbnail.Side * 3, Thumbnail.Side * 3 / 2);

        var picture = Thumbnail.Of(Made.Png(width, height))!;
        var small = Thumbnail.Of(Made.Png(3, 2))!;
        var read = StbImageSharp.ImageResult.FromMemory(picture.Png);

        Assert.Equal((width, height), (picture.Width, picture.Height));
        Assert.Equal((Thumbnail.Side, Thumbnail.Side / 2), (read.Width, read.Height));
        Assert.Equal((3, 2), (StbImageSharp.ImageResult.FromMemory(small.Png).Width, StbImageSharp.ImageResult.FromMemory(small.Png).Height));
        Assert.Null(Thumbnail.Of("not an image"u8.ToArray()));
    }

    private static FileInfo Write(DirectoryInfo folder, byte[] bytes)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))));
        File.WriteAllBytes(file.FullName, bytes);
        return file;
    }
}
