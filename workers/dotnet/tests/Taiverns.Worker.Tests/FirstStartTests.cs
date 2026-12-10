using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Setup;

namespace Taiverns.Worker.Tests;

public sealed class MenuTests
{
    private static readonly IReadOnlyList<MenuOption> Options = [new("first"), new("second", "my-build"), new("leave it")];

    [Fact]
    public void Enter_or_yes_picks_the_first()
    {
        Assert.Equal(0, Menu.Pick("", Options));
        Assert.Equal(0, Menu.Pick(" Y ", Options));
        Assert.Equal(0, Menu.Pick("yes", Options));
    }

    [Fact]
    public void A_number_picks_its_option_and_one_out_of_range_picks_none()
    {
        Assert.Equal(1, Menu.Pick("2", Options));
        Assert.Equal(2, Menu.Pick("3", Options));
        Assert.Null(Menu.Pick("0", Options));
        Assert.Null(Menu.Pick("4", Options));
        Assert.Null(Menu.Pick("-1", Options));
    }

    [Fact]
    public void No_picks_the_option_that_says_no_and_none_where_none_does()
    {
        Assert.Equal(2, Menu.Pick("n", Options, no: 2));
        Assert.Null(Menu.Pick("no", Options));
    }

    [Fact]
    public void An_options_name_picks_it_whatever_its_case()
    {
        Assert.Equal(1, Menu.Pick("My-Build", Options));
        Assert.Null(Menu.Pick("another", Options));
    }

    [Fact]
    public async Task It_shows_every_option_in_order_and_asks_again_until_an_answer_picks_one()
    {
        var asked = new List<string>();
        var answers = new Queue<string>(["maybe", "2"]);

        var picked = await Menu.AskAsync((question, _) => { asked.Add(question); return Task.FromResult(answers.Dequeue()); }, "Which one?", Options, CancellationToken.None);

        Assert.Equal(1, picked);
        Assert.Equal(2, asked.Count);
        var positions = Options.Select(option => asked[0].IndexOf(option.Text, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
    }
}

public sealed class FirstStartTests
{
    private static readonly EngineOffer ForTheGpu = new("my-gpu-build", "My GPU", 900_000_000);
    private static readonly EngineOffer Smaller = new("my-small-build", "Small", 30_000_000);

    private static PluginView Plugin(EngineView? engine, string name = "my-engine") => new(name, "2.0.0", [MyEnginePlugin.Kind], false, null, true, null, engine);

    private static EngineView Engine(bool ready = false, long downloaded = 0, bool own = false, params EngineOffer[] others) =>
        new("my-engine-lib", "r1", ForTheGpu, "for my GPU", ready, downloaded, others, Own: own);

    [Fact]
    public void Each_build_that_runs_here_is_a_yes_of_its_own_the_one_for_the_machine_first_each_with_its_size()
    {
        var installs = SetupText.Installs(Plugin(Engine(others: Smaller)));

        Assert.Equal([ForTheGpu.Name, Smaller.Name], installs.Select(install => install.Build));
        Assert.Equal([ForTheGpu.Name, Smaller.Name], installs.Select(install => install.Option.Name));
        Assert.Contains(Words.Bytes(ForTheGpu.Size), installs[0].Option.Text);
        Assert.Contains(Words.Bytes(Smaller.Size), installs[1].Option.Text);
    }

    [Fact]
    public void A_download_that_broke_off_says_how_much_is_left()
    {
        var first = SetupText.Installs(Plugin(Engine(downloaded: 100_000_000))).Single();

        Assert.Contains(Words.Bytes(ForTheGpu.Size - 100_000_000), first.Option.Text);
    }

    [Fact]
    public void A_plugin_with_nothing_to_download_has_one_yes_that_downloads_nothing()
    {
        Assert.Null(SetupText.Installs(Plugin(Engine(ready: true, others: Smaller))).Single().Build);
        Assert.Null(SetupText.Installs(Plugin(Engine(own: true))).Single().Build);
        Assert.Null(SetupText.Installs(Plugin(null)).Single().Build);
    }

    [Fact]
    public void What_waiting_quests_need_is_only_what_a_plugin_that_runs_here_would_give()
    {
        var machine = new Machine([new Gpu("a GPU", ["vulkan"], 8, 7)], 32, 16);
        var planner = new SetupPlanner([new TestPlugin()], machine, PluginChoices.None, new Dictionary<string, EngineView>());
        var view = planner.Plan([Setups.Pool([], Setups.Job(TestPlugin.Kind), Setups.Job(TestPlugin.Kind), Setups.Job("another.kind"))], (_, _) => 0, null, chosen: false, SetupApplies.NextStart);
        var test = view.Plugins.Single();

        var wanted = SetupText.Wanted(view, [test]);

        Assert.Equal((test.Name, 2), (wanted.Single().Need.Plugin, wanted.Single().Need.Quests));
        Assert.Empty(SetupText.Wanted(view, [Plugin(null, name: "another")]));
        Assert.Empty(SetupText.Wanted(null, [test]));
    }
}

public sealed class ModelsToFetchTests
{
    private static NeedView Need(Lack lack, string model, string plugin, int quests, string kind = "image.edit", long size = 100, long inCache = 0) =>
        new(lack, quests, kind, new ModelRef(model, 1), plugin, null, new Requirements(), size, inCache);

    private static SetupView View(params PoolView[] pools) => new([], pools, Chosen: true, SetupApplies.OnceIdle);

    [Fact]
    public void Each_model_version_of_a_tAIvern_comes_once_with_what_is_left_and_all_its_quests_whatever_their_kinds()
    {
        var view = View(new PoolView("a tAIvern", [], 6, [
            Need(Lack.ModelNotCached, "my-image-model", "my-plugin", 2, "image.edit", size: 100, inCache: 30),
            Need(Lack.ModelNotCached, "my-image-model", "my-plugin", 1, "image.generate", size: 100, inCache: 30),
            Need(Lack.ModelNotCached, "another-model", "another-plugin", 1),
            Need(Lack.PluginOff, "an-off-model", "my-plugin", 1),
            Need(Lack.Nothing, "a-cached-model", "my-plugin", 1)]));

        var models = SetupText.ModelsToFetch(view, new HashSet<string> { "my-plugin" });

        Assert.Equal([new ModelToFetch("a tAIvern", new ModelRef("my-image-model", 1), 70, 3)], models);
    }

    [Fact]
    public void A_model_says_how_many_of_its_quests_wait_for_their_quest_giver_too()
    {
        var view = View(new PoolView("a tAIvern", [], 3, [Need(Lack.ModelNotCached, "my-image-model", "my-plugin", 3) with { Away = 2 }]));

        Assert.Equal((3, 2), SetupText.ModelsToFetch(view, new HashSet<string> { "my-plugin" }).Select(model => (model.Quests, model.Away)).Single());
    }

    [Fact]
    public void A_model_of_another_tAIvern_comes_on_its_own_and_none_comes_without_a_view_or_a_plugin()
    {
        var view = View(new PoolView("one", [], 1, [Need(Lack.ModelNotCached, "my-image-model", "my-plugin", 1)]), new PoolView("two", [], 1, [Need(Lack.ModelNotCached, "my-image-model", "my-plugin", 1)]));

        Assert.Equal(["one", "two"], SetupText.ModelsToFetch(view, new HashSet<string> { "my-plugin" }).Select(model => model.Pool));
        Assert.Empty(SetupText.ModelsToFetch(view, new HashSet<string>()));
        Assert.Empty(SetupText.ModelsToFetch(null, new HashSet<string> { "my-plugin" }));
    }
}

public sealed class SetupTextTests
{
    private static readonly Machine Machine = new([new Gpu("a GPU", ["vulkan"], 16, 15), new Gpu("a small GPU", ["vulkan", "cuda"], 4, 4)], 32, 20);

    private static NeedView Need(Lack lack, int quests = 1, int away = 0) => new(lack, quests, "image.edit", new ModelRef("my-image-model", 1), "my-plugin", null, new Requirements(), 100, 0, away);

    [Fact]
    public void What_a_machine_falls_short_of_names_what_it_has_of_that_alone()
    {
        string Short(Requirements requirements) => SetupText.Unmet(Machine, requirements);

        Assert.Equal("", Short(new Requirements(Gpu: ["vulkan"], VramGb: 16, RamGb: 32)));
        Assert.Contains("16", Short(new Requirements(VramGb: 24)));
        Assert.DoesNotContain("32", Short(new Requirements(VramGb: 24)));
        Assert.Contains("32", Short(new Requirements(RamGb: 64)));
        Assert.DoesNotContain("16", Short(new Requirements(RamGb: 64)));
        // Only the GPUs that run what the quest names count: here the small one alone runs cuda.
        Assert.Contains("4", Short(new Requirements(Gpu: ["cuda"], VramGb: 8)));
        Assert.Contains("vulkan", Short(new Requirements(Gpu: ["metal"])));
        Assert.NotEqual(Short(new Requirements(Gpu: ["metal"])), SetupText.Unmet(Machine with { Gpus = [] }, new Requirements(Gpu: ["metal"])));
    }

    [Fact]
    public void Quests_that_lack_something_and_wait_for_their_quest_giver_too_say_both()
    {
        var alone = SetupText.Need("my-pool", Need(Lack.ModelNotCached));
        var away = SetupText.Need("my-pool", Need(Lack.ModelNotCached, away: 1));

        Assert.StartsWith(alone.TrimEnd('.'), away);
        Assert.NotEqual(alone, away);
        Assert.Equal(SetupText.Need("my-pool", Need(Lack.ClientAway)), SetupText.Need("my-pool", Need(Lack.ClientAway, away: 1)));
        Assert.NotEqual(SetupText.Need("my-pool", Need(Lack.ModelNotCached, quests: 3, away: 1)), SetupText.Need("my-pool", Need(Lack.ModelNotCached, quests: 3, away: 3)));
    }

    [Fact]
    public void A_need_this_machine_cant_meet_says_what_it_has_where_the_machine_is_known()
    {
        var need = Need(Lack.Requirements) with { Requirements = new Requirements(VramGb: 24) };

        Assert.EndsWith(SetupText.Unmet(Machine, need.Requirements) + ".", SetupText.Need("my-pool", need, machine: Machine));
        Assert.DoesNotContain(SetupText.Unmet(Machine, need.Requirements), SetupText.Need("my-pool", need));
    }

    [Fact]
    public void A_tAIvern_is_shown_by_its_name_with_its_id_or_by_its_id_alone()
    {
        var named = SetupText.Label(new PoolView("my-pool", [], 0, [], Name: "My tAIvern"));

        Assert.Contains("My tAIvern", named);
        Assert.Contains("my-pool", named);
        Assert.Equal("my-pool", SetupText.Label(new PoolView("my-pool", [], 0, [])));
    }

    [Fact]
    public void A_start_says_what_waits_in_each_tAIvern_or_that_none_waits()
    {
        var waiting = new PoolView("my-pool", [], 2, [Need(Lack.ModelNotCached), Need(Lack.ClientAway)], Name: "My tAIvern");
        var quiet = new PoolView("another-pool", [], 0, [], Name: "Another");
        var failed = new PoolView("a-third-pool", [], 0, [], "unreachable");
        SetupView View(params PoolView[] pools) => new([], pools, Chosen: true, SetupApplies.NextStart);

        var lines = SetupText.Waiting(View(waiting, quiet, failed)).ToList();

        Assert.Equal(4, lines.Count);
        Assert.StartsWith(SetupText.Label(waiting), lines[0]);
        Assert.Equal([SetupText.Need(waiting.Pool, waiting.Needs[0]), SetupText.Need(waiting.Pool, waiting.Needs[1])], lines.Skip(1).Take(2).Select(line => line.Trim()));
        Assert.StartsWith(SetupText.Label(failed), lines[3]);
        Assert.Contains("unreachable", lines[3]);
        Assert.Contains(SetupText.Label(quiet), SetupText.Waiting(View(quiet)).Single());
        Assert.Empty(SetupText.Waiting(View()));
    }
}

public sealed class WaitingReasonTests
{
    [Fact]
    public void A_reason_this_client_knows_is_read_as_it_and_one_it_doesnt_as_other()
    {
        Waiting Read(string reason) => System.Text.Json.JsonSerializer.Deserialize<Waiting>($$"""{"reason":"{{reason}}","position":2}""", Wire.Json)!;

        Assert.Equal(new Waiting(WaitingReason.ClientAway, 2), Read("clientAway"));
        Assert.Equal(new Waiting(WaitingReason.Other, 2), Read("aReasonFromANewerServer"));
        Assert.Equal(new Waiting(WaitingReason.Other, 2), Read("3"));
        Assert.Equal(new Waiting(WaitingReason.NoWorkers, 2), Read(System.Text.Json.JsonSerializer.Serialize(new Waiting(WaitingReason.NoWorkers, 2), Wire.Json).Split('"')[3]));
    }

    [Fact]
    public void A_client_away_says_until_when_the_job_waits_for_it_and_an_older_server_says_nothing()
    {
        var until = new DateTimeOffset(2026, 12, 10, 12, 30, 0, TimeSpan.Zero);
        var waiting = new Waiting(WaitingReason.ClientAway, 1, until);

        Assert.Equal(waiting, System.Text.Json.JsonSerializer.Deserialize<Waiting>(System.Text.Json.JsonSerializer.Serialize(waiting, Wire.Json), Wire.Json));
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<Waiting>("""{"reason":"clientAway","position":1}""", Wire.Json)!.Until);
    }
}

public sealed class CancelledJobTests
{
    [Fact]
    public void A_job_the_server_cancelled_says_why_in_a_reason_read_as_it_is_even_one_this_client_doesnt_know()
    {
        var reason = new JobError("aReasonFromANewerServer", "the server ended it for a reason of its own", false);
        var json = $$"""{"id":"job-1","kind":"test.echo","files":[],"state":"cancelled","maxAttempts":3,"error":{{System.Text.Json.JsonSerializer.Serialize(reason, Wire.Json)}},"attempts":[],"createdAt":"2026-12-10T12:00:00Z","updatedAt":"2026-12-10T13:00:00Z","endedAt":"2026-12-10T13:00:00Z"}""";

        var job = System.Text.Json.JsonSerializer.Deserialize<Taiverns.Client.Job>(json, Wire.Json)!;

        Assert.Equal((JobState.Cancelled, reason), (job.State, job.Error));
        Assert.Contains(reason.Message, new JobFailedException(job).Message);
    }
}
