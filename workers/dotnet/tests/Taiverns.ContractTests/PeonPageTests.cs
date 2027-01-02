using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;
using Taiverns.Worker.Page;
using Taiverns.Worker.Setup;

namespace Taiverns.ContractTests;

/// <summary>A peon's page, asked over the server by the peon's own user, as the dashboard does (CONTEXT.md, decision 84).</summary>
[Collection(nameof(Server))]
public sealed class PeonPageTests(Server server) : IAsyncLifetime
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    private RunningWorker? worker;
    private CancellationToken Cancellation => timeout.Token;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (worker is not null) await worker.DisposeAsync();
        timeout.Dispose();
    }

    [Fact]
    public async Task The_peons_user_sees_and_changes_it_while_it_is_on_a_quest_and_nobody_else_does()
    {
        var user = await server.NewUserAsync("the owner of a peon with a page");
        var pool = await user.OpenPoolAsync("a pool with a peon to control");
        var member = await server.NewUserAsync("another member");
        await user.AddMemberAsync(pool, member);
        using var client = await user.NewClientAsync(pool);
        var key = await user.NewWorkerKeyAsync("a peon with a page", pool);
        var board = new StatusBoard(watched: false);
        board.PeonStarted();
        var setup = new HeardSetup();
        worker = RunningWorker.Start(server, key.Secret, status: board, keyId: key.Id, page: new PageApi(board, setup));
        var page = $"/pools/{pool}/workers/{key.Id}/page";
        Task<JsonElement> AskAsync(User who, string method, string path, object? body = null) => server.CallAsync<JsonElement>(HttpMethod.Post, page, who.AccountKey, new { method, path, body });

        var job = await client.PostAsync(TestPlugin.Kind, new { text = "a long quest", steps = 1000, stepMs = 50 }, [], null, Cancellation);
        while ((await job.RefreshAsync(Cancellation)).State != JobState.Running) await Task.Delay(50, Cancellation);

        // The peon tells its page what it does now and then: the job shows there a moment after it runs.
        while (JobInHand(TextOf(await AskAsync(user, "GET", "updates?after=0"))) != job.Id) await Task.Delay(50, Cancellation);
        Assert.Equal(PageApi.Html, TextOf(await AskAsync(user, "GET", "")));

        var changed = await AskAsync(user, "POST", "plugins/my-plugin", new { on = true, build = "cpu", revision = "as-seen" });
        Assert.Equal(200, changed.GetProperty("status").GetInt32());
        await Assert.ThrowsAsync<InvalidOperationException>(() => AskAsync(member, "POST", "plugins/my-plugin", new { on = false }));
        Assert.Equal([("my-plugin", new PluginChange(true, "cpu", "as-seen", Remote: true))], setup.Turned);

        // All of it beside the quest, which goes on.
        Assert.Equal(JobState.Running, (await job.RefreshAsync(Cancellation)).State);
    }

    /// <summary>The id of the job the page's updates say the peon is on; null for none.</summary>
    private static string? JobInHand(string updates) => JsonNode.Parse(updates)?["state"]?["worker"]?["job"]?["id"]?.GetValue<string>();

    private static string TextOf(JsonElement answer) => Encoding.UTF8.GetString(answer.GetProperty("body").GetBytesFromBase64());

    /// <summary>A setup that only hears what it is asked.</summary>
    private sealed class HeardSetup : ISetupActions
    {
        public List<(string Plugin, PluginChange Change)> Turned { get; } = [];

        public Task<SetupView> ViewAsync(CancellationToken cancellation) => throw new NotSupportedException();

        public Task<SetupAnswer> TurnAsync(string plugin, PluginChange change, CancellationToken cancellation)
        {
            Turned.Add((plugin, change));
            return Task.FromResult(new SetupAnswer(false, "Heard."));
        }

        public Task<SetupAnswer> UpdateEngineAsync(string plugin, string release, CancellationToken cancellation) => throw new NotSupportedException();

        public Task<SetupAnswer> FetchAsync(string pool, string model, int? version, CancellationToken cancellation) => throw new NotSupportedException();

        public Task<SetupAnswer> RemoveOldModelsAsync(CancellationToken cancellation) => throw new NotSupportedException();
    }
}
