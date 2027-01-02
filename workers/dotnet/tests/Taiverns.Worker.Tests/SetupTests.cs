using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Page;
using Taiverns.Worker.Setup;

namespace Taiverns.Worker.Tests;

/// <summary>A plugin with an engine, for the setup's tests: its name is "my-engine", and its engine never loads.</summary>
internal sealed class MyEnginePlugin(EngineRelease release, bool canRun = true) : IEnginePlugin
{
    public const string Kind = "my.kind";

    public EngineRelease Release => release;
    public string Version => "2.0.0";
    public IReadOnlyList<string> Kinds => [Kind];
    public IReadOnlyList<FileRole> Roles => [];
    public bool CanRunOn(Machine machine) => canRun;
    public string WhyNotOn(Machine machine) => "it needs a GPU of its own";
    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log) => throw new EngineException("The setup's tests load no engine.");
    public Task LoadAsync(ModelFiles model, CancellationToken cancellation) => Task.CompletedTask;
    public Task<JobResult> RunAsync(Job job, IJobContext context) => throw new NotSupportedException();
    public void Unload() { }
}

internal static class Setups
{
    public static ModelVersion Version(string name, int version, string plugin, string? pluginVersion = null, IReadOnlyList<string>? kinds = null, Requirements? requirements = null, params (string Sha256, long Size)[] files) =>
        new(name, version, plugin, pluginVersion, kinds ?? [TestPlugin.Kind], files.Select((file, index) => new Client.ModelFile($"file-{index}", file.Sha256, file.Size)).ToList(), requirements ?? new Requirements(), null, null, null, null, null, Made.At);

    public static Model Model(ModelVersion current) => new(current.Name, current, current.Version, Made.At, Made.At);

    public static QueuedJob Job(string kind, ModelVersion? model = null, Requirements? requirements = null, WaitingReason reason = WaitingReason.NoPlugin) =>
        new(Guid.NewGuid().ToString("N"), kind, model is null ? null : new ModelRef(model.Name, model.Version), requirements ?? model?.Requirements ?? new Requirements(), new Priority(PriorityClass.Batch, 0), new Waiting(reason, 1), Made.At);

    public static PoolRead Pool(IReadOnlyList<ModelVersion> models, params QueuedJob[] jobs) =>
        new("my-pool", models.Select(Model).ToList(), new QueueView(jobs.Length, jobs, jobs.Where(job => job.Model is not null).Select(job => models.Single(model => model.Name == job.Model!.Name && model.Version == job.Model.Version)).Distinct().ToList()));

    public static (string Sha256, byte[] Bytes) File(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return (Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes);
    }
}

public sealed class PluginChoicesTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-choices-");

    public void Dispose() => folder.Delete(recursive: true);

    private FileInfo ChoicesFile => new(Path.Combine(folder.FullName, "plugins.json"));

    [Fact]
    public void No_file_means_nobody_has_chosen()
    {
        Assert.Null(PluginChoices.Load(ChoicesFile));
    }

    [Fact]
    public void Choices_saved_are_loaded_as_they_were()
    {
        var choices = PluginChoices.None.With(new ChosenPlugin("b", Build: "vulkan")).With(new ChosenPlugin("a", Engine: folder.FullName));

        choices.Save(ChoicesFile);

        Assert.True(choices.SameAs(PluginChoices.Load(ChoicesFile)));
    }

    [Fact]
    public void Turning_a_plugin_on_again_replaces_its_choice_and_off_takes_it_away()
    {
        var choices = PluginChoices.None.With(new ChosenPlugin("a", Build: "cuda")).With(new ChosenPlugin("a", Build: "vulkan")).With(new ChosenPlugin("b"));

        Assert.Equal("vulkan", choices.Of("a")!.Build);
        Assert.Equal(["a", "b"], choices.On.Select(plugin => plugin.Name));
        Assert.False(choices.Without("a").IsOn("a"));
        Assert.True(choices.Without("a").IsOn("b"));
    }

    [Fact]
    public void Exactly_the_plugins_named_are_on_each_keeping_the_engine_chosen_before()
    {
        var before = PluginChoices.None.With(new ChosenPlugin("a", Build: "vulkan")).With(new ChosenPlugin("b"));

        var exactly = before.Exactly(["c", "a", "a"]);

        Assert.Equal(["a", "c"], exactly.On.Select(plugin => plugin.Name));
        Assert.Equal(before.Of("a"), exactly.Of("a"));
    }

    [Fact]
    public void A_file_that_isnt_a_list_of_plugins_is_said_to_be_bad()
    {
        System.IO.File.WriteAllText(ChoicesFile.FullName, "not json");

        Assert.Throws<InvalidDataException>(() => PluginChoices.Load(ChoicesFile));
    }
}

public sealed class SetupPlannerTests
{
    private static readonly Machine Machine = new([new Gpu("a GPU", ["vulkan"], 8, 7)], 32, 16);
    private static readonly TestPlugin Test = new();
    private static readonly IReadOnlyDictionary<string, EngineView> NoEngines = new Dictionary<string, EngineView>();
    private static readonly Func<string, long, long> NothingCached = (_, _) => 0;

    private static SetupPlanner Planner(PluginChoices choices, IReadOnlyList<IPlugin>? plugins = null, IReadOnlyDictionary<string, EngineView>? engines = null) =>
        new(plugins ?? [Test], Machine, choices, engines ?? NoEngines);

    private static readonly PluginChoices TestOn = PluginChoices.None.With(new ChosenPlugin("test"));

    [Fact]
    public void A_quest_for_a_plugin_built_in_but_off_lacks_the_plugin()
    {
        Assert.Equal(Lack.PluginOff, Planner(PluginChoices.None).LackFor(TestPlugin.Kind, null, new Requirements(), NothingCached));
        Assert.Equal(Lack.Nothing, Planner(TestOn).LackFor(TestPlugin.Kind, null, new Requirements(), NothingCached));
    }

    [Fact]
    public void A_quest_of_a_kind_no_plugin_runs_lacks_a_plugin()
    {
        Assert.Equal(Lack.NoPlugin, Planner(TestOn).LackFor("another.kind", null, new Requirements(), NothingCached));
    }

    [Fact]
    public void A_model_on_a_plugin_not_built_in_or_too_new_for_it_lacks_that()
    {
        var elsewhere = Setups.Version("my-model", 1, "another-plugin");
        var tooNew = Setups.Version("my-model", 2, "test", pluginVersion: "99.0");
        var oldEnough = Setups.Version("my-model", 3, "test", pluginVersion: Test.Version);

        Assert.Equal(Lack.NoPlugin, Planner(TestOn).LackFor(TestPlugin.Kind, elsewhere, new Requirements(), NothingCached));
        Assert.Equal(Lack.PluginTooOld, Planner(TestOn).LackFor(TestPlugin.Kind, tooNew, new Requirements(), NothingCached));
        Assert.Equal(Lack.Nothing, Planner(TestOn).LackFor(TestPlugin.Kind, oldEnough, new Requirements(), NothingCached));
    }

    [Fact]
    public void A_plugin_whose_engine_has_no_build_for_the_machine_cant_run_here()
    {
        var plugin = new MyEnginePlugin(Engines.Release().Release);
        var noBuild = new Dictionary<string, EngineView> { [PluginNames.Of(plugin)] = new("my-engine", "v1", null, "no build for this system", false, 0, []) };
        var own = new Dictionary<string, EngineView> { [PluginNames.Of(plugin)] = new("my-engine", "v1", null, "a build of your own", true, 0, [], "/my/engine", Own: true) };

        Assert.Equal(Lack.CantRunHere, Planner(PluginChoices.None, [plugin], noBuild).LackFor(MyEnginePlugin.Kind, null, new Requirements(), NothingCached));
        Assert.Equal(Lack.PluginOff, Planner(PluginChoices.None, [plugin], own).LackFor(MyEnginePlugin.Kind, null, new Requirements(), NothingCached));
        Assert.Equal(Lack.CantRunHere, Planner(PluginChoices.None, [new MyEnginePlugin(Engines.Release().Release, canRun: false)], own).LackFor(MyEnginePlugin.Kind, null, new Requirements(), NothingCached));
    }

    [Fact]
    public void Requirements_are_matched_against_the_machines_totals_as_the_server_does()
    {
        var gpu = Machine.Gpus[0];

        Assert.True(SetupPlanner.Meets(Machine, new Requirements()));
        Assert.True(SetupPlanner.Meets(Machine, new Requirements(Gpu: ["cuda", gpu.Backends[0]], VramGb: gpu.VramTotalGb, RamGb: Machine.RamTotalGb)));
        Assert.False(SetupPlanner.Meets(Machine, new Requirements(Gpu: ["cuda"])));
        Assert.False(SetupPlanner.Meets(Machine, new Requirements(VramGb: gpu.VramTotalGb + 1)));
        Assert.False(SetupPlanner.Meets(Machine, new Requirements(RamGb: Machine.RamTotalGb + 1)));
        Assert.Equal(Lack.Requirements, Planner(PluginChoices.None).LackFor(TestPlugin.Kind, null, new Requirements(RamGb: Machine.RamTotalGb + 1), NothingCached));
    }

    [Fact]
    public void A_model_whose_files_arent_all_in_the_cache_lacks_them_once_its_plugin_is_on()
    {
        var (a, b) = ("a".PadLeft(64, '0'), "b".PadLeft(64, '0'));
        var model = Setups.Version("my-model", 1, "test", files: [(a, 10), (b, 20)]);
        Func<string, long, long> onlyA = (sha256, size) => sha256 == a ? size : 0;
        Func<string, long, long> both = (_, size) => size;

        Assert.Equal(Lack.PluginOff, Planner(PluginChoices.None).LackFor(TestPlugin.Kind, model, new Requirements(), onlyA));
        Assert.Equal(Lack.ModelNotCached, Planner(TestOn).LackFor(TestPlugin.Kind, model, new Requirements(), onlyA));
        Assert.Equal(Lack.Nothing, Planner(TestOn).LackFor(TestPlugin.Kind, model, new Requirements(), both));
    }

    [Fact]
    public void Needs_are_grouped_and_what_the_peon_can_get_comes_first()
    {
        var model = Setups.Version("my-model", 1, "test", files: [("a".PadLeft(64, '0'), 10)]);
        var pool = Setups.Pool([model],
            Setups.Job("another.kind"),
            Setups.Job(TestPlugin.Kind, model),
            Setups.Job(TestPlugin.Kind, reason: WaitingReason.ClientAway),
            Setups.Job(TestPlugin.Kind, model));

        var needs = Planner(PluginChoices.None).Plan([pool], NothingCached, null, chosen: false, SetupApplies.OnceIdle).Pools.Single().Needs;

        Assert.Equal([(Lack.PluginOff, 2, 0), (Lack.PluginOff, 1, 1), (Lack.NoPlugin, 1, 0)], needs.Select(need => (need.Lack, need.Quests, need.Away)));
        Assert.Equal(new ModelRef(model.Name, model.Version), needs[0].Model);
        Assert.Equal(("test", 10L, 0L), (needs[0].Plugin, needs[0].ModelSize, needs[0].ModelInCache));
    }

    [Fact]
    public void A_quest_waiting_for_its_quest_giver_still_says_what_the_peon_lacks_for_it()
    {
        var a = "a".PadLeft(64, '0');
        var model = Setups.Version("my-model", 1, "test", files: [(a, 10)]);
        var pool = Setups.Pool([model], Setups.Job(TestPlugin.Kind, model, reason: WaitingReason.ClientAway), Setups.Job(TestPlugin.Kind, model, reason: WaitingReason.Busy));

        PoolView Plan(Func<string, long, long> cached) => Planner(TestOn).Plan([pool], cached, null, chosen: true, SetupApplies.OnceIdle).Pools.Single();

        Assert.Equal([(Lack.ModelNotCached, 2, 1)], Plan(NothingCached).Needs.Select(need => (need.Lack, need.Quests, need.Away)));
        Assert.Equal([(Lack.ClientAway, 1, 1), (Lack.Nothing, 1, 0)], Plan((_, size) => size).Needs.Select(need => (need.Lack, need.Quests, need.Away)));
    }

    [Fact]
    public void A_need_says_when_its_first_quest_was_posted()
    {
        var first = Setups.Job(TestPlugin.Kind) with { CreatedAt = Made.At.AddHours(-2) };
        var pool = Setups.Pool([], Setups.Job(TestPlugin.Kind), first, Setups.Job(TestPlugin.Kind));

        var need = Planner(TestOn).Plan([pool], NothingCached, null, chosen: true, SetupApplies.OnceIdle).Pools.Single().Needs.Single();

        Assert.Equal((3, first.CreatedAt), (need.Quests, need.Oldest));
    }

    [Fact]
    public void A_pool_keeps_the_name_the_server_gave_it_and_the_view_the_machine_its_quests_are_matched_against()
    {
        var view = Planner(TestOn).Plan([Setups.Pool([]) with { Name = "My tAIvern" }, new PoolRead("another-pool", [], null, "unreachable", "Another")], NothingCached, null, chosen: true, SetupApplies.OnceIdle);

        Assert.Equal(["My tAIvern", "Another"], view.Pools.Select(pool => pool.Name));
        Assert.Same(Machine, view.Machine);
    }

    [Fact]
    public void A_model_says_how_much_of_it_the_cache_holds_and_how_many_quests_wait_for_it()
    {
        var (a, b) = ("a".PadLeft(64, '0'), "b".PadLeft(64, '0'));
        var model = Setups.Version("my-model", 1, "test", files: [(a, 10), (b, 20), (b, 20)]);
        var pool = Setups.Pool([model], Setups.Job(TestPlugin.Kind, model), Setups.Job(TestPlugin.Kind));

        var view = Planner(TestOn).Plan([pool], (sha256, size) => sha256 == a ? size : 5, null, chosen: true, SetupApplies.OnceIdle).Pools.Single().Models.Single();

        Assert.Equal((30L, 15L, false, 1), (view.Size, view.InCache, view.Here, view.Waiting));
        Assert.Equal(Lack.ModelNotCached, view.Lack);
    }

    [Fact]
    public void The_files_needed_are_those_of_the_models_as_they_are_now_and_of_the_older_versions_quests_wait_for()
    {
        var older = Setups.Version("my-model", 1, "test", files: [("older", 1), ("shared", 1)]);
        var asked = Setups.Version("my-model", 2, "test", files: [("asked", 1)]);
        var current = Setups.Version("my-model", 3, "test", files: [("current", 1), ("shared", 1)]);
        var pool = new PoolRead("my-pool", [Setups.Model(current)], new QueueView(1, [Setups.Job(TestPlugin.Kind, asked)], [asked]));

        var needed = SetupPlanner.NeededFiles([pool]);

        Assert.Equal(["asked", "current", "shared"], needed!.Order());
        Assert.DoesNotContain(older.Files[0].Sha256, needed!);
    }

    [Fact]
    public void The_files_needed_arent_known_while_a_pool_doesnt_answer_or_there_is_none()
    {
        var answers = Setups.Pool([Setups.Version("my-model", 1, "test", files: ("current", 1))]);

        Assert.Null(SetupPlanner.NeededFiles([]));
        Assert.Null(SetupPlanner.NeededFiles([answers, new PoolRead("another-pool", [], null, "no answer")]));
    }

    [Fact]
    public void A_pool_the_server_didnt_answer_for_says_why()
    {
        var view = Planner(TestOn).Plan([new PoolRead("my-pool", [], null, "unreachable")], NothingCached, null, chosen: true, SetupApplies.NextStart);

        Assert.Equal("unreachable", view.Pools.Single().Error);
        Assert.Empty(view.Pools.Single().Needs);
    }

    [Fact]
    public void The_plugins_say_whether_they_are_on_and_whether_the_peon_runs_them()
    {
        var plugin = new MyEnginePlugin(Engines.Release().Release);
        var plugins = Planner(TestOn, [Test, plugin]).Plan([], NothingCached, new HashSet<string>(), chosen: true, SetupApplies.OnceIdle).Plugins;

        Assert.Equal([(true, false), (false, false)], plugins.Select(view => (view.On, view.Running!.Value)));
    }
}

public sealed class PeonSetupTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-peon-setup-");
    private readonly (EngineRelease Release, Dictionary<string, byte[]> Files) served = Tests.Engines.Release();
    private readonly List<string> questions = [];
    private static readonly Machine Machine = new([Tests.Engines.Nvidia], 32, 16);
    private const string Why = "its quests are programs";

    public void Dispose() => folder.Delete(recursive: true);

    private FileInfo ChoicesFile => new(Path.Combine(folder.FullName, "plugins.json"));

    private EngineStore Store => new([new DirectoryInfo(Path.Combine(folder.FullName, "engines"))]);

    private PeonSetup Setup(HttpClient http, params IPlugin[] plugins) => Setup(http, Store, plugins);

    private PeonSetup Setup(HttpClient http, EngineStore store, params IPlugin[] plugins) =>
        new(plugins, Machine, store, ChoicesFile, null, new ModelCache(new DirectoryInfo(Path.Combine(folder.FullName, "cache")), 1L << 30), http);

    private EngineSetup EngineSetup(HttpClient http, params Index[] answers) => EngineSetup(http, Store, answers);

    // Answers the terminal's questions in turn, each with the option at an index (^1, the last, is the no), then waits.
    private EngineSetup EngineSetup(HttpClient http, EngineStore store, params Index[] answers)
    {
        var next = new Queue<Index>(answers);
        return new EngineSetup(store, http, (_, _) => { }, _ => { })
        {
            Ask = (question, options, cancellation) =>
            {
                questions.Add(question);
                return next.Count > 0 ? Task.FromResult(next.Dequeue().GetOffset(options.Count)) : new TaskCompletionSource<int>().Task.WaitAsync(cancellation);
            },
        };
    }

    [Fact]
    public async Task A_plugin_turned_on_and_off_is_kept_so()
    {
        using var http = new HttpClient(FakeServer.Files(new Dictionary<string, byte[]>()));
        var setup = Setup(http, new TestPlugin());

        Assert.True(await setup.TurnOnAsync("test", null, null, EngineSetup(http), approved: false, CancellationToken.None));
        var on = setup.Saved();
        setup.TurnOff("test");

        Assert.True(on!.IsOn("test"));
        Assert.False(setup.Saved()!.IsOn("test"));
        Assert.Empty(questions);
    }

    [Fact]
    public async Task An_unsafe_plugin_says_its_own_reason_and_is_turned_on_only_by_someone_told_it()
    {
        using var http = new HttpClient(FakeServer.Files(new Dictionary<string, byte[]>()));
        var setup = Setup(http, new TestPlugin { Unsafe = Why });
        Task<bool> TurnOnAsync(bool warned) => setup.TurnOnAsync("test", null, null, EngineSetup(http), approved: true, CancellationToken.None, warned: warned);

        var refused = await Assert.ThrowsAsync<SetupException>(() => TurnOnAsync(warned: false));
        var before = setup.Saved()?.IsOn("test") ?? false;
        Assert.True(await TurnOnAsync(warned: true));

        Assert.Equal(SetupProblem.Refused, refused.Problem);
        Assert.Contains(Why, refused.Message);
        Assert.Contains(Why, Assert.Single(setup.PluginViews()).Unsafe);
        Assert.Equal((false, true), (before, setup.Saved()!.IsOn("test")));
    }

    [Fact]
    public async Task The_dashboard_turns_an_unsafe_plugin_off_but_never_on()
    {
        using var http = new HttpClient(FakeServer.Files(new Dictionary<string, byte[]>()));
        var setup = Setup(http, new TestPlugin { Unsafe = Why });
        var page = new PageSetup(setup, new StatusBoard(watched: true), () => null, SetupApplies.OnceIdle, EngineSetup(http), (_, _) => { }, CancellationToken.None);

        var refused = await Assert.ThrowsAsync<SetupException>(() => page.TurnAsync("test", new PluginChange(true, Warned: true, Remote: true), CancellationToken.None));
        Assert.Equal((SetupProblem.Refused, false), (refused.Problem, setup.Saved()?.IsOn("test") ?? false));
        await page.TurnAsync("test", new PluginChange(true, Warned: true), CancellationToken.None);
        Assert.True(setup.Saved()!.IsOn("test"));
        await page.TurnAsync("test", new PluginChange(false, Remote: true), CancellationToken.None);
        Assert.False(setup.Saved()!.IsOn("test"));
    }

    [Fact]
    public async Task A_change_made_from_a_plugin_as_it_no_longer_is_changes_nothing()
    {
        using var http = new HttpClient(FakeServer.Files(new Dictionary<string, byte[]>()));
        var setup = Setup(http, new TestPlugin());
        string Revision() => Assert.Single(setup.PluginViews()).Revision;
        Task<bool> TurnOnAsync(string seen) => setup.TurnOnAsync("test", null, null, EngineSetup(http), approved: true, CancellationToken.None, seen);

        var off = Revision();
        Assert.True(await TurnOnAsync(off));
        var on = Revision();
        // Another page, which still shows it off, and then one that shows it on once it is off.
        var late = await Assert.ThrowsAsync<SetupException>(() => TurnOnAsync(off));
        Assert.True(setup.Saved()!.IsOn("test"));
        setup.TurnOff("test", on);
        var later = Assert.Throws<SetupException>(() => setup.TurnOff("test", on));

        Assert.Equal((SetupProblem.Stale, SetupProblem.Stale), (late.Problem, later.Problem));
        Assert.False(setup.Saved()!.IsOn("test"));
        Assert.Equal(off, Revision());
    }

    [Fact]
    public async Task A_model_fetched_ahead_takes_the_room_of_others_but_never_of_the_files_in_use()
    {
        var files = Enumerable.Range(1, 3).Select(number => Setups.File($"the weights of model {number}")).ToList();
        using var http = new HttpClient(FakeServer.Files(files.ToDictionary(file => $"/{file.Sha256}", file => file.Bytes)));
        var size = files[0].Bytes.Length;
        var clock = Made.At.UtcDateTime;
        // Room for two of the three.
        var cache = new ModelCache(new DirectoryInfo(Path.Combine(folder.FullName, "cache")), size * 2, () => clock = clock.AddMinutes(1));
        Task FetchAsync(int index, params string[] inUse)
        {
            var version = Setups.Version($"model-{index}", 1, "test", files: (files[index].Sha256, size));
            return ModelFetcher.FetchAsync(cache, version, file => new HttpRequestMessage(HttpMethod.Get, $"http://localhost/{file.Sha256}"), http, _ => { }, CancellationToken.None, () => inUse);
        }
        await FetchAsync(0);
        await FetchAsync(1);

        // The first is the least recently used, but the quest in hand needs it: the second goes.
        await FetchAsync(2, files[0].Sha256);
        Assert.Equal((true, false, true), (cache.Has(files[0].Sha256), cache.Has(files[1].Sha256), cache.Has(files[2].Sha256)));

        await Assert.ThrowsAsync<CacheFullException>(() => FetchAsync(1, files[0].Sha256, files[2].Sha256));
        Assert.Equal((true, true), (cache.Has(files[0].Sha256), cache.Has(files[2].Sha256)));
    }

    [Fact]
    public async Task Old_models_stay_while_a_tavern_that_may_need_them_doesnt_answer()
    {
        var (sha256, bytes) = Setups.File("the weights of a model of a tAIvern out of reach");
        using var http = new HttpClient(FakeServer.Files(new Dictionary<string, byte[]> { [$"/{sha256}"] = bytes }));
        var cache = new ModelCache(new DirectoryInfo(Path.Combine(folder.FullName, "cache")), 1L << 30);
        await cache.EnsureAsync(sha256, bytes.Length, () => new HttpRequestMessage(HttpMethod.Get, $"http://localhost/{sha256}"), http, new HashSet<string>(), CancellationToken.None);
        var setup = new PeonSetup([], Machine, Store, ChoicesFile, new SavedWorker(new Uri("http://localhost/"), "a key", ["my-pool"]), cache, http);

        Assert.Null((await setup.ViewAsync(null, SetupApplies.NextStart, CancellationToken.None)).OldModelBytes);
        var refused = await Assert.ThrowsAsync<SetupException>(() => setup.RemoveOldModelsAsync([], CancellationToken.None));

        Assert.Equal(SetupProblem.Refused, refused.Problem);
        Assert.True(cache.Has(sha256));
    }

    [Fact]
    public async Task Turning_on_a_plugin_whose_engine_isnt_here_downloads_it_first_without_asking_again()
    {
        if (Platform.Current is not { } platform || !served.Release.For(platform).Any()) return;
        var server = FakeServer.Files(served.Files);
        using var http = new HttpClient(server);
        var plugin = new MyEnginePlugin(served.Release);
        var setup = Setup(http, plugin);
        var choice = EngineChooser.Choose(served.Release, platform, Machine.Gpus);

        Assert.True(await setup.TurnOnAsync(PluginNames.Of(plugin), null, null, EngineSetup(http), approved: true, CancellationToken.None));

        Assert.NotNull(Store.Find(PluginNames.Of(plugin), served.Release, choice.Build!));
        Assert.Equal(new ChosenPlugin(PluginNames.Of(plugin)), setup.Saved()!.Of(PluginNames.Of(plugin)));
        Assert.NotEmpty(server.Requests);
        Assert.Empty(questions);
    }

    [Fact]
    public async Task A_plugin_turned_on_from_one_copy_of_the_worker_is_started_by_another_that_shares_its_home()
    {
        if (Platform.Current is not { } platform || !served.Release.For(platform).Any()) return;
        var server = FakeServer.Files(served.Files);
        using var http = new HttpClient(server);
        var plugin = new MyEnginePlugin(served.Release);
        var name = PluginNames.Of(plugin);
        var home = new DirectoryInfo(Path.Combine(folder.FullName, "home"));
        var oneStore = EngineStore.Of(home, new DirectoryInfo(Path.Combine(folder.FullName, "one")));
        var anotherStore = EngineStore.Of(home, new DirectoryInfo(Path.Combine(folder.FullName, "another")));
        var one = Setup(http, oneStore, plugin);
        var another = Setup(http, anotherStore, plugin);
        Assert.True(await one.TurnOnAsync(name, null, null, EngineSetup(http, oneStore), approved: true, CancellationToken.None));
        var downloads = server.Requests.Count;
        var stayOff = new List<string>();

        var plan = another.PlanStart(another.Saved()!, new Dictionary<string, string>(), new Dictionary<string, string>(), (line, _) => stayOff.Add(line));
        // Asked for a download, the other copy hears no, and its peon would start without the plugin.
        var started = await EngineSetup(http, anotherStore, ^1).ReadyAsync(name, served.Release, another.ChoiceFor(plugin, null), CancellationToken.None);

        var planned = Assert.Single(plan);
        Assert.Same(plugin, planned.Plugin);
        Assert.Empty(stayOff);
        Assert.Equal(planned.Engine?.Folder.FullName, started?.Folder.FullName);
        Assert.True(another.Engines(another.Saved()!)[name].Ready);
        Assert.Equal(downloads, server.Requests.Count);
        Assert.Empty(questions);
    }

    [Fact]
    public void A_plugin_kept_whose_engine_isnt_on_the_machine_stays_off_and_says_why()
    {
        if (Platform.Current is not { } platform || !served.Release.For(platform).Any()) return;
        using var http = new HttpClient(FakeServer.Files(served.Files));
        var test = new TestPlugin();
        var setup = Setup(http, test, new MyEnginePlugin(served.Release));
        var stayOff = new List<string>();

        var plan = setup.PlanStart(PluginChoices.None.With(new ChosenPlugin("my-engine")).With(new ChosenPlugin("test")), new Dictionary<string, string>(), new Dictionary<string, string>(), (line, _) => stayOff.Add(line));

        Assert.Same(test, Assert.Single(plan).Plugin);
        Assert.Single(stayOff);
    }

    [Fact]
    public async Task A_build_other_than_the_one_for_the_machine_is_kept()
    {
        if (Platform.Current is not { } platform || served.Release.For(platform).FirstOrDefault(build => build.Backend == EngineBackend.Cpu) is not { } cpu) return;
        using var http = new HttpClient(FakeServer.Files(served.Files));
        var plugin = new MyEnginePlugin(served.Release);
        var setup = Setup(http, plugin);

        Assert.True(await setup.TurnOnAsync(PluginNames.Of(plugin), cpu.Name, null, EngineSetup(http), approved: true, CancellationToken.None));

        Assert.Equal(cpu.Name, setup.Saved()!.Of(PluginNames.Of(plugin))!.Build);
    }

    [Fact]
    public async Task A_plugin_turned_off_and_on_again_takes_the_build_left_on_the_machine_without_a_download()
    {
        if (Platform.Current is not { } platform || EngineChooser.Choose(served.Release, platform, Machine.Gpus) is not { Others: [var other, ..] }) return;
        var server = FakeServer.Files(served.Files);
        using var http = new HttpClient(server);
        var setup = Setup(http, new MyEnginePlugin(served.Release));
        Assert.True(await setup.TurnOnAsync("my-engine", other.Name, null, EngineSetup(http), approved: true, CancellationToken.None));
        setup.TurnOff("my-engine");
        var asked = server.Requests.Count;

        Assert.True(await setup.TurnOnAsync("my-engine", null, null, EngineSetup(http), approved: false, CancellationToken.None));

        Assert.Equal(other.Name, setup.Saved()!.Of("my-engine")!.Build);
        Assert.Equal(asked, server.Requests.Count);
        Assert.Empty(questions);
    }

    [Fact]
    public async Task An_engine_download_turned_down_leaves_the_plugin_off()
    {
        if (Platform.Current is not { } platform || !served.Release.For(platform).Any()) return;
        var server = FakeServer.Files(served.Files);
        using var http = new HttpClient(server);
        var setup = Setup(http, new MyEnginePlugin(served.Release));

        Assert.False(await setup.TurnOnAsync("my-engine", null, null, EngineSetup(http, ^1), approved: false, CancellationToken.None));

        Assert.Null(setup.Saved());
        Assert.Single(questions);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task A_plugin_not_built_in_or_that_cant_run_here_isnt_turned_on()
    {
        using var http = new HttpClient(FakeServer.Files(new Dictionary<string, byte[]>()));
        var setup = Setup(http, new MyEnginePlugin(served.Release, canRun: false));

        var missing = await Assert.ThrowsAsync<SetupException>(() => setup.TurnOnAsync("not-built-in", null, null, EngineSetup(http), approved: true, CancellationToken.None));
        var cantRun = await Assert.ThrowsAsync<SetupException>(() => setup.TurnOnAsync("my-engine", null, null, EngineSetup(http), approved: true, CancellationToken.None));

        Assert.Equal((SetupProblem.NotFound, SetupProblem.Refused), (missing.Problem, cantRun.Problem));
        Assert.Contains(new MyEnginePlugin(served.Release, canRun: false).WhyNotOn(new Machine([], 16, 8)), cantRun.Message, StringComparison.Ordinal);
        Assert.Null(setup.Saved());
    }

    [Fact]
    public async Task A_plugin_is_turned_on_or_off_once_at_a_time()
    {
        if (Platform.Current is not { } platform || !served.Release.For(platform).Any()) return;
        using var http = new HttpClient(FakeServer.Files(served.Files));
        var setup = Setup(http, new MyEnginePlugin(served.Release));
        using var stop = new CancellationTokenSource();

        // The first waits for an answer to its download, which never comes.
        var first = setup.TurnOnAsync("my-engine", null, null, EngineSetup(http), approved: false, stop.Token);
        var again = await Assert.ThrowsAsync<SetupException>(() => setup.TurnOnAsync("my-engine", null, null, EngineSetup(http), approved: true, CancellationToken.None));
        Assert.Throws<SetupException>(() => setup.TurnOff("my-engine"));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        Assert.Equal(SetupProblem.Busy, again.Problem);
        setup.TurnOff("my-engine");
    }

    [Fact]
    public async Task Fetching_a_model_ahead_downloads_each_of_its_files_once()
    {
        var (a, aBytes) = Setups.File("the weights of a model");
        var (b, bBytes) = Setups.File("the encoder of a model");
        var server = FakeServer.Files(new Dictionary<string, byte[]> { [$"/{a}"] = aBytes, [$"/{b}"] = bBytes });
        using var http = new HttpClient(server);
        var cache = new ModelCache(new DirectoryInfo(Path.Combine(folder.FullName, "cache")), 1L << 30);
        var model = Setups.Version("my-model", 1, "test", files: [(a, aBytes.Length), (b, bBytes.Length), (a, aBytes.Length)]);
        var heard = new List<long>();
        HttpRequestMessage Request(Client.ModelFile file) => new(HttpMethod.Get, new Uri($"https://models.example/{file.Sha256}"));

        await ModelFetcher.FetchAsync(cache, model, Request, http, heard.Add, CancellationToken.None);
        await ModelFetcher.FetchAsync(cache, model, Request, http, _ => { }, CancellationToken.None);

        Assert.True(cache.Has(a) && cache.Has(b));
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(SetupPlanner.SizeOf(model), heard[^1]);
        Assert.Equal(heard.Order(), heard);
    }
}

public sealed class SharedCacheTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-shared-cache-");

    public void Dispose() => folder.Delete(recursive: true);

    /// <summary>Serves one file, holding its answer until let go.</summary>
    private sealed class HeldServer(byte[] bytes) : HttpMessageHandler
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            Asked.TrySetResult();
            await Go.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }
    }

    [Fact]
    public async Task Two_caches_in_one_folder_download_a_file_once()
    {
        var (sha256, bytes) = Setups.File("the weights two processes want at once");
        var server = new HeldServer(bytes);
        using var http = new HttpClient(server);
        HttpRequestMessage Get() => new(HttpMethod.Get, new Uri("https://models.example/weights"));
        var (peon, page) = (new ModelCache(folder, 1L << 20), new ModelCache(folder, 1L << 20));

        var first = peon.EnsureAsync(sha256, bytes.Length, Get, http, new HashSet<string>(), CancellationToken.None);
        await server.Asked.Task;
        var second = page.EnsureAsync(sha256, bytes.Length, Get, http, new HashSet<string>(), CancellationToken.None);
        await Task.Delay(200);
        server.Go.SetResult();

        Assert.Equal((true, false), ((await first).Downloaded, (await second).Downloaded));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task Making_room_passes_over_a_file_another_holds_open()
    {
        // Only Windows refuses to delete a file held open; elsewhere it goes, and its holder keeps reading it.
        if (!OperatingSystem.IsWindows()) return;
        var (old, oldBytes) = Setups.File("an old model, still loaded");
        var (newer, newerBytes) = Setups.File("a newer model, not loaded");
        var (next, nextBytes) = Setups.File("the model to fetch now.");
        var clock = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new ModelCache(folder, oldBytes.Length + Math.Max(newerBytes.Length, nextBytes.Length), () => clock = clock.AddMinutes(1));
        var server = FakeServer.Files(new Dictionary<string, byte[]> { ["/old"] = oldBytes, ["/newer"] = newerBytes, ["/next"] = nextBytes });
        using var http = new HttpClient(server);
        Func<HttpRequestMessage> Get(string path) => () => new HttpRequestMessage(HttpMethod.Get, new Uri($"https://models.example/{path}"));
        await cache.EnsureAsync(old, oldBytes.Length, Get("old"), http, new HashSet<string>(), CancellationToken.None);
        await cache.EnsureAsync(newer, newerBytes.Length, Get("newer"), http, new HashSet<string>(), CancellationToken.None);

        using (File.Open(cache.PathOf(old).FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
            await cache.EnsureAsync(next, nextBytes.Length, Get("next"), http, new HashSet<string>(), CancellationToken.None);

        Assert.Equal((true, false, true), (cache.Has(old), cache.Has(newer), cache.Has(next)));
    }
}

public sealed class SetupPageTests : IAsyncLifetime
{
    private readonly StatusBoard board = new(watched: true);
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly FakeSetup setup = new();
    private StatusPage page = null!;

    public async Task InitializeAsync() => page = await StatusPage.StartAsync(board, 0, CancellationToken.None, setup: setup);

    public async Task DisposeAsync()
    {
        await page.DisposeAsync();
        http.Dispose();
    }

    /// <summary>A setup that records what the page asked of it, and answers with what the test says.</summary>
    private sealed class FakeSetup : ISetupActions
    {
        public SetupView View { get; } = new([new PluginView("test", "1.2.0", [TestPlugin.Kind], false, null, true, null, null)], [], false, SetupApplies.OnceIdle);
        public List<string> Asked { get; } = [];
        public Exception? Refuse { get; set; }

        public Task<SetupView> ViewAsync(CancellationToken cancellation) => Task.FromResult(View);

        public Task<SetupAnswer> TurnAsync(string plugin, PluginChange change, CancellationToken cancellation)
        {
            Asked.Add($"turn {plugin} {change.On} {change.Build} {change.Revision}{(change.Warned ? " warned" : "")}{(change.Remote ? " remotely" : "")}");
            return Refuse is { } refused ? Task.FromException<SetupAnswer>(refused) : Task.FromResult(new SetupAnswer(change.On, "turned"));
        }

        public Task<SetupAnswer> UpdateEngineAsync(string plugin, string release, CancellationToken cancellation)
        {
            Asked.Add($"update {plugin} {release}");
            return Refuse is { } refused ? Task.FromException<SetupAnswer>(refused) : Task.FromResult(new SetupAnswer(true, "updating"));
        }

        public Task<SetupAnswer> FetchAsync(string pool, string model, int? version, CancellationToken cancellation)
        {
            Asked.Add($"fetch {pool} {model} {version}");
            return Refuse is { } refused ? Task.FromException<SetupAnswer>(refused) : Task.FromResult(new SetupAnswer(true, "fetching"));
        }

        public Task<SetupAnswer> RemoveOldModelsAsync(CancellationToken cancellation)
        {
            Asked.Add("remove old models");
            return Refuse is { } refused ? Task.FromException<SetupAnswer>(refused) : Task.FromResult(new SetupAnswer(false, "freed"));
        }
    }

    private string Origin => page.Url.GetLeftPart(UriPartial.Authority);

    private async Task<HttpStatusCode> PostAsync(string path, object body, bool ours = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page.Url, path)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (ours) request.Headers.Add(StatusPage.TokenHeader, page.Token);
        using var response = await http.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task It_serves_the_setup_view()
    {
        var view = await http.GetFromJsonAsync<SetupView>(new Uri(page.Url, "setup"), Wire.Json);

        Assert.Equal(Made.Json(setup.View), Made.Json(view));
    }

    [Fact]
    public async Task The_pages_own_requests_turn_plugins_on_and_off_fetch_models_and_remove_old_ones()
    {
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync("plugins/test", new { on = true, build = "vulkan", revision = "seen" }));
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync("plugins/test", new { on = true, warned = true }));
        Assert.Equal(HttpStatusCode.OK, await PostAsync("plugins/test", new { on = false }));
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync("models/my-pool/my-model/fetch", new { version = 3 }));
        Assert.Equal(HttpStatusCode.OK, await PostAsync("models/remove-old", new { }));

        Assert.Equal(["turn test True vulkan seen", "turn test True   warned", "turn test False  ", "fetch my-pool my-model 3", "remove old models"], setup.Asked);
    }

    [Fact]
    public async Task The_page_updates_an_engine_to_the_release_it_names_and_to_no_other()
    {
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync("engines/test/update", new { release = "v1.1.0-1" }));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("engines/test/update", new { }));

        Assert.Equal(["update test v1.1.0-1"], setup.Asked);
    }

    [Fact]
    public async Task A_request_without_the_pages_token_changes_nothing()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("plugins/test", new { on = true }, ours: false));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("models/my-pool/my-model/fetch", new { version = 3 }, ours: false));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("models/remove-old", new { }, ours: false));

        Assert.Empty(setup.Asked);
    }

    [Fact]
    public async Task A_request_that_says_neither_on_nor_off_is_refused()
    {
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("plugins/test", new { build = "vulkan" }));

        Assert.Empty(setup.Asked);
    }

    [Fact]
    public async Task A_change_that_cant_be_made_is_answered_with_why()
    {
        setup.Refuse = new SetupException("no such plugin", SetupProblem.NotFound);
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync("plugins/another", new { on = true }));
        setup.Refuse = new SetupException("being turned on already", SetupProblem.Busy);
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync("plugins/test", new { on = true }));
        setup.Refuse = new SetupException("changed elsewhere", SetupProblem.Stale);
        Assert.Equal(HttpStatusCode.PreconditionFailed, await PostAsync("plugins/test", new { on = true, revision = "seen" }));
        setup.Refuse = new SetupException("can't run here", SetupProblem.Refused);
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync("models/my-pool/my-model/fetch", new { }));
    }
}
