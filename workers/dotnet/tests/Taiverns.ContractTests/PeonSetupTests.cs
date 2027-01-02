using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Setup;

namespace Taiverns.ContractTests;

/// <summary>
/// A peon's setup against the real server (CONTEXT.md, decision 48): a peon with no plugin on reads what its tAIvern's waiting
/// quests need, fetches a model ahead, turns the plugin on, and takes the quest; and a peon drained ends its quest and takes no other.
/// </summary>
[Collection(nameof(Server))]
public sealed class PeonSetupTests(Server server) : IAsyncLifetime
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("taiverns-peon-home-");
    private static readonly Machine Machine = new([], 16, 8);
    private CancellationToken Cancellation => timeout.Token;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        timeout.Dispose();
        try { home.Delete(recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private DirectoryInfo CacheFolder => new(Path.Combine(home.FullName, "worker"));

    private async Task<ModelVersion> AddTestModelAsync(TaivernsClient client, string release = "the first")
    {
        var weights = new FileInfo(Path.GetTempFileName());
        await File.WriteAllTextAsync(weights.FullName, $"the weights of a model fetched ahead, for {client.Pool}, {release}", Cancellation);
        return await client.AddLocalModelAsync("my-test-model", new Dictionary<string, FileInfo> { ["weights"] = weights }, new NewModelVersion("test", [TestPlugin.Kind], []), cancellation: Cancellation);
    }

    [Fact]
    public async Task A_peon_that_downloads_no_model_leaves_its_quest_waiting_until_the_model_is_fetched_ahead()
    {
        var user = await server.NewUserAsync("a careful peon's owner");
        var name = "a careful peon's tAIvern";
        var pool = await user.OpenPoolAsync(name);
        await user.ConnectStoreAsync(pool);
        using var client = await user.NewClientAsync(pool);
        var model = await AddTestModelAsync(client);
        var key = await user.NewKeyAsync("worker", "a careful peon", pool);
        var plugin = new TestPlugin();
        var options = new WorkerOptions(server.Url, key, CacheFolder) { DownloadsModels = false, CacheCheckInterval = TimeSpan.FromMilliseconds(200) };
        var worker = new TaivernsWorker(options, [plugin], new FixedMachineProbe(Machine), server.Http);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => worker.RunAsync(stop.Token));
        try
        {
            var job = await client.PostAsync(TestPlugin.Kind, new { text = "waiting for its model" }, null, new JobOptions(Model: model.Name), Cancellation);
            while ((await job.RefreshAsync(Cancellation)).Waiting?.Reason == WaitingReason.NoWorkers) await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
            await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
            Assert.Equal((JobState.Queued, WaitingReason.Busy), ((await job.RefreshAsync(Cancellation)).State, job.Job.Waiting?.Reason));

            // Fetched ahead into the peon's cache, as its page does: the peon tells its tAIvern, and takes the quest.
            var setup = new PeonSetup([plugin], Machine, new EngineStore([]), new FileInfo(Path.Combine(home.FullName, "plugins.json")), new SavedWorker(server.Url, key, [pool]), TaivernsWorker.CacheIn(CacheFolder, 1L << 30, []), server.Http);
            await setup.FetchAsync(pool, await setup.FindVersionAsync(pool, model.Name, null, Cancellation), _ => { }, Cancellation);
            await job.ResultAsync(Cancellation);
            Assert.Equal(JobState.Succeeded, job.Job.State);
            // What the setup says of the tAIvern, on the page and at the command line, names it as its owner did.
            Assert.Equal(name, setup.Label(pool));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task An_updated_models_old_files_are_removed_once_no_one_needs_them()
    {
        var user = await server.NewUserAsync("a tidy peon's owner");
        var pool = await user.OpenPoolAsync("a tidy peon's tAIvern");
        await user.ConnectStoreAsync(pool);
        using var client = await user.NewClientAsync(pool);
        var key = await user.NewKeyAsync("worker", "a tidy peon", pool);
        var setup = new PeonSetup([new TestPlugin()], Machine, new EngineStore([]), new FileInfo(Path.Combine(home.FullName, "plugins.json")), new SavedWorker(server.Url, key, [pool]), TaivernsWorker.CacheIn(CacheFolder, 1L << 30, []), server.Http);
        async Task<long?> OldBytesAsync(params string[] inUse)
        {
            setup.Forget();
            return (await setup.ViewAsync(null, SetupApplies.NextStart, Cancellation, inUse)).OldModelBytes;
        }
        var before = await AddTestModelAsync(client);
        await setup.FetchAsync(pool, before, _ => { }, Cancellation);
        Assert.Equal(0, await OldBytesAsync());

        // A quest that asks for the version before the update still needs it, and so does a peon that has it loaded.
        var after = await AddTestModelAsync(client, "the second");
        await setup.FetchAsync(pool, after, _ => { }, Cancellation);
        var (old, current) = (Assert.Single(before.Files), Assert.Single(after.Files));
        var job = await client.PostAsync(TestPlugin.Kind, new { text = "with the model as it was" }, null, new JobOptions(Model: $"{before.Name}@{before.Version}"), Cancellation);
        Assert.Equal(0, await OldBytesAsync());
        await job.CancelAsync(Cancellation);
        Assert.Equal(0, await OldBytesAsync(old.Sha256));
        Assert.Equal(0, await setup.RemoveOldModelsAsync([old.Sha256], Cancellation));

        Assert.Equal(old.Size, await OldBytesAsync());
        Assert.Equal(old.Size, await setup.RemoveOldModelsAsync([], Cancellation));

        Assert.Equal([current.Sha256], setup.Cache.Files());
        Assert.Equal(0, await OldBytesAsync());
    }

    [Fact]
    public async Task A_peon_with_no_plugin_on_sees_what_a_quest_lacks_gets_it_and_takes_the_quest()
    {
        var user = await server.NewUserAsync("a fresh peon's owner");
        var pool = await user.OpenPoolAsync("a fresh peon's tAIvern");
        await user.ConnectStoreAsync(pool);
        using var client = await user.NewClientAsync(pool);
        var model = await AddTestModelAsync(client);
        var job = await client.PostAsync(TestPlugin.Kind, new { text = "waiting for a peon" }, null, new JobOptions(Model: model.Name), Cancellation);
        var key = await user.NewKeyAsync("worker", "a fresh peon", pool);
        var plugin = new TestPlugin();
        var choices = new FileInfo(Path.Combine(home.FullName, "plugins.json"));
        var cache = TaivernsWorker.CacheIn(CacheFolder, 1L << 30, []);
        var setup = new PeonSetup([plugin], Machine, new EngineStore([new DirectoryInfo(Path.Combine(home.FullName, "engines"))]), choices, new SavedWorker(server.Url, key, [pool]), cache, server.Http);

        var before = Assert.Single((await setup.ViewAsync(null, SetupApplies.NextStart, Cancellation)).Pools);
        var lacking = Assert.Single(before.Needs);
        var version = await setup.FindVersionAsync(pool, model.Name, null, Cancellation);
        await setup.FetchAsync(pool, version, _ => { }, Cancellation);
        Assert.True(await setup.TurnOnAsync(PluginNames.Of(plugin), null, null, new EngineSetup(new EngineStore([]), server.Http, (_, _) => { }, _ => { }), approved: false, Cancellation));
        var after = Assert.Single((await setup.ViewAsync(null, SetupApplies.NextStart, Cancellation)).Pools);

        Assert.Equal((Lack.PluginOff, PluginNames.Of(plugin), 1, new ModelRef(model.Name, model.Version)), (lacking.Lack, lacking.Plugin, lacking.Quests, lacking.Model));
        Assert.False(Assert.Single(before.Models).Here);
        Assert.Equal(Lack.Nothing, Assert.Single(after.Needs).Lack);
        Assert.True(Assert.Single(after.Models).Here);

        // The peon starts with the plugins kept, and takes the quest with the model fetched ahead.
        var kept = PluginChoices.Load(choices)!;
        var worker = new TaivernsWorker(new WorkerOptions(server.Url, key, CacheFolder), kept.On.Select(chosen => chosen.Name == PluginNames.Of(plugin) ? plugin : null).OfType<IPlugin>(), new FixedMachineProbe(Machine), server.Http);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => worker.RunAsync(stop.Token));
        await job.ResultAsync(Cancellation);
        await stop.CancelAsync();
        await running;

        Assert.Equal(JobState.Succeeded, job.Job.State);
        Assert.Equal(model.Files.Select(file => file.Sha256), plugin.LoadedFiles.Select(file => file.Sha256));
    }

    [Fact]
    public async Task A_peon_drained_ends_its_quest_in_hand_and_takes_no_other()
    {
        var user = await server.NewUserAsync("a drained peon's owner");
        var pool = await user.OpenPoolAsync("a drained peon's tAIvern");
        await user.ConnectStoreAsync(pool);
        using var client = await user.NewClientAsync(pool);
        var plugin = new TestPlugin();
        var worker = new TaivernsWorker(new WorkerOptions(server.Url, await user.NewKeyAsync("worker", "a peon to drain", pool), CacheFolder), [plugin], new FixedMachineProbe(Machine), server.Http);
        using var stop = new CancellationTokenSource();
        using var drain = new CancellationTokenSource();
        var running = Task.Run(() => worker.RunAsync(stop.Token, drain.Token));
        var first = await client.PostAsync(TestPlugin.Kind, new { text = "the quest in hand", steps = 4, stepMs = 300 }, null, null, Cancellation);
        await using (var progress = first.ProgressAsync(Cancellation).GetAsyncEnumerator(Cancellation)) Assert.True(await progress.MoveNextAsync());

        await drain.CancelAsync();
        var second = await client.PostAsync(TestPlugin.Kind, new { text = "a quest posted as the peon drains" }, null, null, Cancellation);
        await running.WaitAsync(Cancellation);
        await first.ResultAsync(Cancellation);
        await second.RefreshAsync(Cancellation);

        Assert.False(stop.IsCancellationRequested);
        Assert.Equal(JobState.Succeeded, first.Job.State);
        Assert.Equal(JobState.Queued, second.Job.State);
        Assert.Equal([first.Id], plugin.Started);
    }
}
