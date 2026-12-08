using System.Net;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;

namespace Taiverns.ContractTests;

/// <summary>A peon's machine gets a worker key of its own, from a join link or by pairing (CONTEXT.md, decision 38), and takes quests with it.</summary>
[Collection(nameof(Server))]
public sealed class WorkerKeyTests(Server server) : IAsyncLifetime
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

    [Fact]
    public async Task A_peon_started_from_a_join_link_takes_a_quest_and_the_link_works_once()
    {
        var (user, pool, client) = await NewPoolAsync("joined by a link");
        var link = Enrolment.ParseJoinLink(await user.NewJoinLinkAsync(pool))!.Value;

        var joined = await Enrolment.JoinAsync(server.Http, link.Server, link.Code, "a machine with a join link", Cancellation);
        await TakesAQuestAsync(joined, pool, client);

        var again = await Assert.ThrowsAsync<TaivernsException>(() => Enrolment.JoinAsync(server.Http, link.Server, link.Code, "another machine", Cancellation));
        Assert.Equal(HttpStatusCode.NotFound, again.Status);
    }

    [Fact]
    public async Task A_peon_started_by_pairing_takes_a_quest_once_its_user_approves_it()
    {
        var (user, pool, client) = await NewPoolAsync("joined by pairing");

        var paired = await Enrolment.PairAsync(server.Http, server.Url, "a paired machine", pairing => user.ApprovePairingAsync(pairing.Code, pool), TimeSpan.FromMilliseconds(100), Cancellation);

        await TakesAQuestAsync(paired, pool, client);
    }

    private async Task<(User User, string Pool, TaivernsClient Client)> NewPoolAsync(string name)
    {
        var user = await server.NewUserAsync($"{name}'s owner");
        var pool = await user.OpenPoolAsync(name);
        return (user, pool, await user.NewClientAsync(pool));
    }

    private async Task TakesAQuestAsync(SavedWorker peon, string pool, TaivernsClient client)
    {
        Assert.True(SavedWorker.SameServer(server.Url, peon.Server));
        Assert.Equal([pool], peon.Pools);
        var worker = RunningWorker.Start(server, peon.Key, peon.Pools);
        workers.Add(worker);
        var text = "a quest for a peon with a key of its own";

        var job = await client.PostAsync(TestPlugin.Kind, new { text }, [], null, Cancellation);
        var result = await job.ResultAsync(Cancellation);

        Assert.Equal(JobState.Succeeded, job.Job.State);
        Assert.Equal(text, result.Output!["input"]!["text"]!.GetValue<string>());
    }
}
