using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Taiverns.Client;
using Taiverns.Worker.Page;

namespace Taiverns.Worker.Tests;

/// <summary>Statuses, jobs and log lines made up for the tests, and a sink that records what it hears.</summary>
internal static class Made
{
    public static readonly DateTimeOffset At = new(2100, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public static JobStatus Job(string id, int attempt = 1) => new("my-pool", id, "test.echo", attempt, "my-test-model@1", At, JobPhase.Running, At, new Progress("echo", 1, 3), null);

    public static WorkerStatus Status(JobStatus? job = null, string pool = "my-pool") => new("1.0.0", new Uri("http://localhost:8787"), [new PluginDeclaration("test", "1.2.0", ["test.echo"], [])], new Machine([new Gpu("a GPU", ["vulkan"], 8, 6)], 16, 8), [new PoolStatus(pool, ConnectionState.Connected, At, "worker-1")], job, new LoadedModel("my-test-model@1", "test"), new CacheUse(10, 1000), 1);

    public static EndedJob Ended(JobStatus job, JobOutcome outcome) => new(job.Pool, job.Id, job.Kind, job.Attempt, job.Model, job.StartedAt, At.AddMinutes(1), outcome, null, new Dictionary<string, long> { ["run"] = 60_000 });

    public static string Json<T>(T value) => JsonSerializer.Serialize(value, Wire.Json);
}

internal sealed class RecordingSink : IStatusSink
{
    public ConcurrentQueue<LogLine> Lines { get; } = new();
    public ConcurrentQueue<WorkerStatus> Statuses { get; } = new();
    public ConcurrentQueue<EndedJob> Ended { get; } = new();

    public void Log(LogLine line) => Lines.Enqueue(line);
    public void Status(WorkerStatus status) => Statuses.Enqueue(status);
    public void JobEnded(EndedJob job) => Ended.Enqueue(job);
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

        await using (var writer = await StatusPipe.ConnectAsync(listener.Name, timeout.Token))
        {
            foreach (var line in lines) writer.Log(line);
            writer.Status(status);
            writer.JobEnded(ended);
        }
        await reading;

        Assert.Equal(lines, heard.Lines);
        Assert.Equal(Made.Json(status), Made.Json(Assert.Single(heard.Statuses)));
        Assert.Equal(Made.Json(ended), Made.Json(Assert.Single(heard.Ended)));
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
        var pool = "my-pool";
        // A server nobody answers at: the peon keeps trying to connect, and says so.
        var arguments = new[] { typeof(TaivernsWorker).Assembly.Location, "worker", "--server", "http://127.0.0.1:9", "--key", "a worker key", "--pool", pool, "--cache", cache.FullName, "--watched" };
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

        board.PeonStarted();
        var running = Watchdog.RunProcessAsync(host, arguments, TimeSpan.FromSeconds(10), stop.Token, board);
        while (board.Snapshot().Worker is null || board.LogAfter(0).Count == 0)
        {
            Assert.False(running.IsCompleted, "The peon ended before it said anything.");
            await board.WaitForChangeAsync(board.Version, timeout.Token);
        }
        await stop.CancelAsync();
        var exitCode = await running.WaitAsync(timeout.Token);

        Assert.Equal(0, exitCode);
        Assert.Equal([pool], board.Snapshot().Worker!.Pools.Select(status => status.Pool));
        try { cache.Delete(recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_watched_peon_asked_to_drain_with_no_job_in_hand_ends_on_its_own()
    {
        using var stop = new CancellationTokenSource();
        using var drain = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cache = Directory.CreateTempSubdirectory("taiverns-watched-");
        var board = new StatusBoard(watched: true);
        var arguments = new[] { typeof(TaivernsWorker).Assembly.Location, "worker", "--server", "http://127.0.0.1:9", "--key", "a worker key", "--pool", "my-pool", "--cache", cache.FullName, "--watched" };
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

        board.PeonStarted();
        var running = Watchdog.RunProcessAsync(host, arguments, TimeSpan.FromSeconds(10), stop.Token, board, drain.Token);
        while (board.Snapshot().Worker is null)
        {
            Assert.False(running.IsCompleted, "The peon ended before it said anything.");
            await board.WaitForChangeAsync(board.Version, timeout.Token);
        }
        await drain.CancelAsync();
        var exitCode = await running.WaitAsync(timeout.Token);

        Assert.Equal(0, exitCode);
        Assert.False(stop.IsCancellationRequested);
        try { cache.Delete(recursive: true); } catch (IOException) { }
    }
}
