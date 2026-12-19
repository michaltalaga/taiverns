using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;

namespace Taiverns.ContractTests;

/// <summary>
/// A peon serves the pools its key has joined, which it learns from the server, and follows them as they change while it
/// runs (CONTEXT.md, decision 60).
/// </summary>
[Collection(nameof(Server))]
public sealed partial class ServedPoolsTests(Server server) : IAsyncLifetime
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

    /// <summary>Waits until the worker serves exactly these pools, connected to each.</summary>
    private async Task ServesAsync(RunningWorker worker, params string[] pools)
    {
        while (!worker.Worker.Status().Pools.Select(pool => (pool.Pool, pool.State)).Order().SequenceEqual(pools.Select(pool => (pool, ConnectionState.Connected)).Order())) await Task.Delay(50, Cancellation);
    }

    [Fact]
    public async Task A_peon_added_to_another_pool_while_it_runs_takes_that_pools_quests()
    {
        var user = await server.NewUserAsync("the owner of two pools");
        var first = await user.OpenPoolAsync("the peon's first");
        var second = await user.OpenPoolAsync("the peon's second");
        using var firstClient = await user.NewClientAsync(first);
        using var secondClient = await user.NewClientAsync(second);
        var worker = await StartWorkerAsync(user, first);
        var waiting = await secondClient.PostAsync(TestPlugin.Kind, new { text = "for the second pool" }, [], null, Cancellation);
        var taken = await firstClient.PostAsync(TestPlugin.Kind, new { text = "for the first pool" }, [], null, Cancellation);
        await taken.ResultAsync(Cancellation);
        var before = (await waiting.RefreshAsync(Cancellation)).State;

        await user.AddPeonAsync(second, worker.KeyId!);
        await waiting.ResultAsync(Cancellation);

        Assert.Equal(JobState.Queued, before);
        Assert.Equal(JobState.Succeeded, waiting.Job.State);
        Assert.Equal([taken.Id, waiting.Id], worker.Plugin.Started);
        await ServesAsync(worker, first, second);
    }

    [Fact]
    public async Task A_peon_names_the_pools_it_serves_in_its_log_by_their_names_and_gives_each_ones_id_once()
    {
        var user = await server.NewUserAsync("the owner of a named pool");
        var name = "a pool with a name to read";
        var pool = await user.OpenPoolAsync(name);
        using var client = await user.NewClientAsync(pool);
        var lines = new ConcurrentQueue<string>();
        var (id, secret) = await user.NewWorkerKeyAsync("a peon whose log is read", pool);
        var worker = RunningWorker.Start(server, secret, keyId: id, log: (line, _) => lines.Enqueue(line));
        workers.Add(worker);

        await ServesAsync(worker, pool);
        var job = await client.PostAsync(TestPlugin.Kind, new { text = "a quest the log tells of" }, [], null, Cancellation);
        await job.ResultAsync(Cancellation);

        // The links to the dashboard hold the pool's id, as its addresses do: the words around them name it by its name.
        var words = lines.Select(line => WebAddress().Replace(line, "")).ToList();
        Assert.Contains(words, line => line.Contains(job.Id) && line.Contains(name));
        Assert.All(words.Where(line => line.Contains(pool)), line => Assert.Contains(name, line));
        Assert.Single(words, line => line.Contains(pool));
    }

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex WebAddress();

    [Fact]
    public async Task A_peon_removed_from_a_pool_stops_its_quest_which_another_takes_and_it_serves_its_other_pools_on()
    {
        var user = await server.NewUserAsync("the owner of a peon to remove");
        var pool = await user.OpenPoolAsync("the pool it leaves");
        var kept = await user.OpenPoolAsync("the pool it stays in");
        using var client = await user.NewClientAsync(pool);
        using var keptClient = await user.NewClientAsync(kept);
        var removed = await StartWorkerAsync(user, pool, kept);
        var job = await client.PostAsync(TestPlugin.Kind, new { text = "a long quest", steps = 20, stepMs = 300 }, [], null, Cancellation);
        await foreach (var _ in job.ProgressAsync(Cancellation)) break;

        await user.RemovePeonAsync(pool, removed.KeyId!);
        await ServesAsync(removed, kept);
        var other = await StartWorkerAsync(user, pool);
        await job.ResultAsync(Cancellation);
        var later = await keptClient.PostAsync(TestPlugin.Kind, new { text = "a quest of the pool it stays in" }, [], null, Cancellation);
        await later.ResultAsync(Cancellation);

        // The attempt it gave back is no attempt of the job's: the server took it back, as for a quest it declined.
        var attempt = Assert.Single(job.Job.Attempts);
        Assert.Equal(AttemptOutcome.Succeeded, attempt.Outcome);
        Assert.Equal([job.Id], other.Plugin.Started);
        Assert.Equal([job.Id, later.Id], removed.Plugin.Started);
        Assert.Equal(0, removed.Plugin.Running);
    }
}
