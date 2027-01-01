using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;

namespace Taiverns.ContractTests;

/// <summary>A peon with an unsafe plugin takes that plugin's quests only from private pools its own user owns (CONTEXT.md, decision 88).</summary>
[Collection(nameof(Server))]
public sealed class UnsafePluginTests(Server server) : IDisposable
{
    private const string Why = "its quests are programs";

    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    private CancellationToken Cancellation => timeout.Token;

    public void Dispose() => timeout.Dispose();

    private async Task ConnectedAsync(RunningWorker worker, int pools)
    {
        while (worker.Worker.Status().Pools.Count(pool => pool.State == ConnectionState.Connected) < pools) await Task.Delay(50, Cancellation);
    }

    [Fact]
    public async Task Only_quests_of_a_private_pool_of_the_peons_own_user_go_to_an_unsafe_plugin()
    {
        var user = await server.NewUserAsync("the peon's user");
        var other = await server.NewUserAsync("the owner of another pool");
        var own = await user.OpenPoolAsync("private, and the user's own");
        var open = (await server.CallAsync<JsonElement>(HttpMethod.Post, "/pools", user.AccountKey, new { name = "the user's own, and public", @public = true })).GetProperty("id").GetString()!;
        if (!Server.ClientConnectsDirectly) await user.ConnectStoreAsync(open);
        var others = await other.OpenPoolAsync("private, and another's");
        await other.AddMemberAsync(others, user);
        await using var worker = RunningWorker.Start(server, (await user.NewWorkerKeyAsync("a peon", own, open, others)).Secret, unsafeWhy: Why);
        await ConnectedAsync(worker, pools: 3);
        using var ownClient = await user.NewClientAsync(own);
        using var openClient = await user.NewClientAsync(open);
        using var othersClient = await other.NewClientAsync(others);

        var fromOpen = await openClient.PostAsync(TestPlugin.Kind, new { text = "to a public pool" }, [], null, Cancellation);
        var fromOthers = await othersClient.PostAsync(TestPlugin.Kind, new { text = "to another's pool" }, [], null, Cancellation);
        var fromOwn = await ownClient.PostAsync(TestPlugin.Kind, new { text = "to the user's own" }, [], null, Cancellation);
        await fromOwn.ResultAsync(Cancellation);

        Assert.Equal([fromOwn.Id], worker.Plugin.Started);
        Assert.Equal((JobState.Queued, JobState.Queued), ((await fromOpen.RefreshAsync(Cancellation)).State, (await fromOthers.RefreshAsync(Cancellation)).State));
    }

    [Fact]
    public async Task A_pool_opened_to_all_since_the_peon_connected_has_its_quest_refused_before_the_plugin_sees_it()
    {
        var user = await server.NewUserAsync("the peon's user");
        var pool = await user.OpenPoolAsync("private at first");
        var opened = new PoolOpenedToAll();
        using var http = new HttpClient(opened);
        await using var worker = RunningWorker.Start(server, (await user.NewWorkerKeyAsync("a peon", pool)).Secret, http: http, unsafeWhy: Why);
        await ConnectedAsync(worker, pools: 1);
        using var client = await user.NewClientAsync(pool);

        opened.Now = true;
        var job = await client.PostAsync(TestPlugin.Kind, new { text = "once it is public" }, [], new JobOptions(MaxAttempts: 1), Cancellation);

        await Assert.ThrowsAsync<JobFailedException>(() => job.ResultAsync(Cancellation));
        Assert.Empty(worker.Plugin.Started);
    }

    /// <summary>Has the server say of each pool that it is public, from when the test says.</summary>
    private sealed class PoolOpenedToAll() : DelegatingHandler(new HttpClientHandler())
    {
        public bool Now { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (!Now || request.Method != HttpMethod.Get || request.RequestUri!.AbsolutePath.Split('/') is not ["", "pools", _]) return response;
            var pool = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
            pool["public"] = true;
            response.Content = new StringContent(pool.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            return response;
        }
    }
}
