using System.Collections.Concurrent;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;

namespace Taiverns.ContractTests;

/// <summary>The peon's log: each job linked to where the person follows it, and each line in the tone it is said in.</summary>
[Collection(nameof(Server))]
public sealed class PeonLogTests(Server server) : IAsyncLifetime
{
    private static readonly Uri PageUrl = new("http://localhost:8790/");

    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    private readonly ConcurrentQueue<(string Text, Tone Tone)> lines = new();
    private RunningWorker? worker;
    private TaivernsClient? client;
    private CancellationToken Cancellation => timeout.Token;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (worker is not null) await worker.DisposeAsync();
        client?.Dispose();
        timeout.Dispose();
    }

    /// <summary>A peon whose log the test reads, in a pool of its own, and a quest giver in the pool; gives the pool.</summary>
    private async Task<string> PeonInAPoolAsync(string owner)
    {
        var user = await server.NewUserAsync(owner);
        var pool = await user.OpenPoolAsync("a pool whose peon's log is read");
        var (id, secret) = await user.NewWorkerKeyAsync("a peon whose log is read", pool);
        worker = RunningWorker.Start(server, secret, keyId: id, log: (text, tone) => lines.Enqueue((text, tone)), pageUrl: PageUrl);
        client = await user.NewClientAsync(pool);
        return pool;
    }

    private async Task UntilLoggedAsync(Func<(string Text, Tone Tone), bool> logged)
    {
        while (!lines.Any(logged)) await Task.Delay(50, Cancellation);
    }

    [Fact]
    public async Task A_job_taken_is_linked_to_the_job_on_its_tAIvern_and_to_the_peons_page()
    {
        var pool = await PeonInAPoolAsync("the owner of a linked job");

        var job = await client!.PostAsync(TestPlugin.Kind, new { text = "a quest to follow" }, [], null, Cancellation);
        await job.ResultAsync(Cancellation);

        var taken = lines.First(line => line.Text.Contains(job.Id, StringComparison.Ordinal)).Text;
        Assert.Contains(DashboardLinks.Job(server.Url, pool, job.Id).AbsoluteUri, taken, StringComparison.Ordinal);
        Assert.Contains(PageUrl.AbsoluteUri, taken, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pool_served_and_a_job_done_are_good_news_and_a_job_that_failed_is_an_error()
    {
        var pool = await PeonInAPoolAsync("the owner of a peon with news");

        var done = await client!.PostAsync(TestPlugin.Kind, new { text = "a quest that goes well" }, [], null, Cancellation);
        await done.ResultAsync(Cancellation);
        var failed = await client.PostAsync(TestPlugin.Kind, new { fail = new { message = "the GPU went away", retryable = true } }, [], null, Cancellation);
        await UntilLoggedAsync(line => line.Text.Contains(failed.Id, StringComparison.Ordinal) && line.Tone == Tone.Error);

        Assert.Contains(lines, line => line.Text.Contains(pool, StringComparison.Ordinal) && line.Tone == Tone.Good);
        Assert.Equal(Tone.Good, lines.Last(line => line.Text.Contains(done.Id, StringComparison.Ordinal)).Tone);
        Assert.DoesNotContain(lines, line => line.Text.Contains(done.Id, StringComparison.Ordinal) && line.Tone is Tone.Warning or Tone.Error);
    }
}
