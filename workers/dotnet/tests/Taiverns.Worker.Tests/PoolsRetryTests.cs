using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Taiverns.Client;

namespace Taiverns.Worker.Tests;

/// <summary>
/// A peon asks the server which tAIverns its key serves as it starts. When the server doesn't answer, as when its name isn't
/// found for a moment, the peon asks again soon, waiting twice as long each time up to its usual interval, and says so.
/// </summary>
public sealed class PoolsRetryTests : IDisposable
{
    private static readonly TimeSpan FirstWait = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-pools-retry-");
    private readonly ConcurrentQueue<string> lines = new();
    private int asked;

    public void Dispose() => folder.Delete(recursive: true);

    /// <summary>A server whose name isn't found for the first <paramref name="unanswered"/> questions, and that then says the key serves no pool.</summary>
    private FakeServer NotFoundFor(int unanswered) => FailingFor(unanswered, () => throw new HttpRequestException("No such host is known."));

    /// <summary>A server that fails as <paramref name="failure"/> says for the first <paramref name="unanswered"/> questions, and then says the key serves no pool.</summary>
    private FakeServer FailingFor(int unanswered, Func<HttpResponseMessage> failure) => new(_ => Interlocked.Increment(ref asked) <= unanswered ? failure() : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"pools":[]}""", Encoding.UTF8, "application/json") });

    /// <summary>Runs a peon of <paramref name="server"/> until <paramref name="done"/>, or until the test times out.</summary>
    private async Task RunUntilAsync(FakeServer server, TimeSpan usualInterval, Func<bool> done)
    {
        var options = new WorkerOptions(new Uri("http://server.test/"), "a peon's key", folder) { PoolsRetryDelay = FirstWait, IdlePoolsCheckInterval = usualInterval };
        using var http = new HttpClient(server);
        var worker = new TaivernsWorker(options, [], new FixedMachineProbe(new Machine([], 16, 8)), http, (line, _) => lines.Enqueue(line));
        using var stop = new CancellationTokenSource(Timeout);
        var running = worker.RunAsync(stop.Token);
        while (!done() && !stop.IsCancellationRequested) await Task.Delay(5, CancellationToken.None);
        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task A_peon_whose_server_doesnt_answer_as_it_starts_asks_again_soon_and_serves_once_it_answers()
    {
        // The usual interval is longer than the test may run: only a retry asks again in time.
        await RunUntilAsync(NotFoundFor(3), TimeSpan.FromMinutes(5), () => lines.Contains(ServedPools.None));

        Assert.Equal(4, Volatile.Read(ref asked));
        Assert.Equal(3, lines.Count(line => line != ServedPools.None));
        Assert.Equal(ServedPools.None, lines.Last());
    }

    [Fact]
    public async Task A_peon_tells_a_server_it_couldnt_reach_from_one_that_answered_with_an_error()
    {
        await RunUntilAsync(NotFoundFor(1), TimeSpan.FromMinutes(5), () => lines.Contains(ServedPools.None));
        var unreached = lines.First();
        lines.Clear();
        asked = 0;
        await RunUntilAsync(FailingFor(1, () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)), TimeSpan.FromMinutes(5), () => lines.Contains(ServedPools.None));
        var failed = lines.First();

        var unreachedWords = ServedPools.Unanswered(new HttpRequestException());
        var failedWords = ServedPools.Unanswered(new TaivernsException(HttpStatusCode.ServiceUnavailable, "unavailable", ""));
        Assert.NotEqual(unreachedWords, failedWords);
        Assert.StartsWith(unreachedWords, unreached, StringComparison.Ordinal);
        Assert.StartsWith(failedWords, failed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_peon_drained_as_its_question_to_a_server_it_cant_reach_fails_ends_without_an_error()
    {
        var options = new WorkerOptions(new Uri("http://server.test/"), "a peon's key", folder) { PoolsRetryDelay = FirstWait };
        using var drain = new CancellationTokenSource();
        using var http = new DrainedAsItFails(drain);
        var worker = new TaivernsWorker(options, [], new FixedMachineProbe(new Machine([], 16, 8)), http, (line, _) => lines.Enqueue(line));

        await worker.RunAsync(CancellationToken.None, drain.Token).WaitAsync(Timeout);

        Assert.Equal(1, http.Asked);
        Assert.DoesNotContain(lines, line => line.StartsWith(ServedPools.Unanswered(new HttpRequestException()), StringComparison.Ordinal));
    }

    /// <summary>
    /// A server that can't be reached, whose every question fails only once the peon was asked to drain: as a request does
    /// when word of the cancel reaches it after its own error.
    /// </summary>
    private sealed class DrainedAsItFails(CancellationTokenSource drain) : HttpClient
    {
        private int asked;

        public int Asked => Volatile.Read(ref asked);

        public override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref asked);
            drain.Cancel();
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection refused"));
        }
    }

    [Fact]
    public async Task A_peon_says_it_asks_again_while_its_wait_grows_and_no_more_once_the_wait_is_its_usual_interval()
    {
        // Waits of 10, 20 and 40 ms, then 40 ms each time: three lines, however many questions go unanswered.
        await RunUntilAsync(NotFoundFor(int.MaxValue), FirstWait * 4, () => Volatile.Read(ref asked) >= 8);

        Assert.Equal(3, lines.Count);
    }
}
