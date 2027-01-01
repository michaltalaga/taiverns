using System.Net;
using System.Text;
using System.Text.Json;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins.Bloodshot;
using Taiverns.Worker.Setup;

namespace Taiverns.Worker.Tests;

/// <summary>An engine published apart from the worker: the peon hears of a newer release, and moves to it only once a person says so.</summary>
public sealed class EngineUpdatesTests : IDisposable
{
    private const string Plugin = "my-updated", Pack = "pack.zip", NewestPath = "/newest.json";

    private static readonly Machine Machine = new([Tests.Engines.Nvidia], 32, 16);

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-engine-updates-");
    private readonly Dictionary<string, byte[]> files = [];
    private readonly FakeServer server;
    private readonly HttpClient http;
    private readonly Clock clock = new();
    private readonly MyUpdatedPlugin plugin;
    private PeonSetup setup;

    public EngineUpdatesTests()
    {
        server = FakeServer.Files(files);
        http = new HttpClient(server);
        plugin = new MyUpdatedPlugin(Published("v1.0.0-1"));
        setup = NewSetup();
    }

    public void Dispose()
    {
        http.Dispose();
        folder.Delete(recursive: true);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A plugin whose engine is one zip, laid out in the one way it knows.</summary>
    private sealed class MyUpdatedPlugin(PublishedEngine builtWith) : IUpdatedEngine
    {
        public Uri NewestRelease { get; } = new($"https://engines.example{NewestPath}");
        public PublishedEngine BuiltWith => builtWith;
        public EngineRelease Release => ReleaseOf(builtWith)!;
        public EngineRelease? ReleaseOf(PublishedEngine published) => published.Layout == 1 && published.File(Pack) is { } pack && Platform.Current is { } platform
            ? new("my-engine", published.Tag, published.Version, [new EngineBuild("cpu", "CPU", platform, EngineBackend.Cpu, [new EngineArchive(new Uri($"https://engines.example/{published.Tag}/{pack.Name}"), pack.Sha256, pack.Size)])])
            : null;
        public string Version => "1.0.0";
        public IReadOnlyList<string> Kinds => ["my.kind"];
        public IReadOnlyList<FileRole> Roles => [];
        public bool CanRunOn(Machine machine) => true;
        public string WhyNotOn(Machine machine) => "";
        public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log) => throw new EngineException("These tests load no engine.");
        public Task LoadAsync(ModelFiles model, CancellationToken cancellation) => Task.CompletedTask;
        public Task<JobResult> RunAsync(Job job, IJobContext context) => throw new NotSupportedException();
        public void Unload() { }
    }

    private PeonSetup NewSetup() =>
        new([plugin], Machine, Store, ChoicesFile, null, new ModelCache(new DirectoryInfo(Path.Combine(folder.FullName, "cache")), 1L << 30), http) { Updates = new EngineUpdates(http, clock) };

    private EngineStore Store => new([new DirectoryInfo(Path.Combine(folder.FullName, "engines"))]);

    private FileInfo ChoicesFile => new(Path.Combine(folder.FullName, "plugins.json"));

    private EngineSetup Engines(Action<EngineState>? show = null) => new(Store, http, (_, _) => { }, show ?? (_ => { }));

    /// <summary>A release whose pack is served, and holds its tag.</summary>
    private PublishedEngine Published(string tag, int layout = 1)
    {
        var (archive, bytes) = Tests.Engines.Zip(tag, "engine.txt", tag);
        files[$"/{tag}/{Pack}"] = bytes;
        return new PublishedEngine(layout, tag, tag[1..tag.IndexOf('-')], [new PublishedFile(Pack, archive.Sha256, archive.Size)]);
    }

    /// <summary>Has the server say that <paramref name="published"/> is the newest, and gives its tag.</summary>
    private string Publish(PublishedEngine published)
    {
        files[NewestPath] = JsonSerializer.SerializeToUtf8Bytes(published, Wire.Json);
        return published.Tag;
    }

    private async Task<EngineView> ViewAsync() => (await setup.ViewAsync(null, SetupApplies.OnceIdle, CancellationToken.None)).Plugins.Single().Engine!;

    private Task<bool> TurnOnAsync() => setup.TurnOnAsync(Plugin, null, null, Engines(), approved: true, CancellationToken.None);

    private Task<bool> UpdateAsync(string tag, Action<EngineState>? show = null) => setup.UpdateEngineAsync(Plugin, tag, Engines(show), CancellationToken.None);

    /// <summary>What the engine the peon would start with holds; null where the plugin would stay off.</summary>
    private string? Started() => setup.PlanStart(setup.Saved()!, new Dictionary<string, string>(), new Dictionary<string, string>(), (_, _) => { }).SingleOrDefault()?.Engine is { } engine
        ? File.ReadAllText(Path.Combine(engine.Folder.FullName, "engine.txt"))
        : null;

    private int AskedForNewest => server.Requests.Count(request => request.RequestUri!.AbsolutePath == NewestPath);

    [Fact]
    public async Task A_newer_release_is_offered_and_used_only_once_a_person_says_so()
    {
        await TurnOnAsync();
        var newer = Publish(Published("v1.1.0-1"));

        var offered = (await ViewAsync()).Update;
        var before = Started();
        Assert.True(await UpdateAsync(newer));

        Assert.Equal((newer, (long)files[$"/{newer}/{Pack}"].Length), (offered!.Release, offered.Size));
        Assert.Equal(("v1.0.0-1", newer), (before, Started()));
        var after = await ViewAsync();
        Assert.Equal((newer, true, null), (after.Release, after.Ready, after.Update));
    }

    [Fact]
    public async Task A_worker_started_later_goes_on_with_the_release_it_was_updated_to_without_asking_anyone()
    {
        await TurnOnAsync();
        var newer = Publish(Published("v1.1.0-1"));
        await ViewAsync();
        await UpdateAsync(newer);
        files.Clear();

        setup = NewSetup();

        Assert.Equal(newer, Started());
        Assert.Equal(newer, EngineUpdates.ReleaseOf(plugin, setup.Saved()!.Of(Plugin)).Tag);
    }

    [Fact]
    public async Task A_plugin_turned_on_gets_the_newest_release_at_once()
    {
        var newest = Publish(Published("v1.1.0-1"));

        var off = await ViewAsync();
        await TurnOnAsync();

        Assert.Equal((newest, null), (off.Release, off.Update));
        Assert.Equal(newest, Started());
        Assert.DoesNotContain(server.Requests, request => request.RequestUri!.AbsolutePath.StartsWith("/v1.0.0-1/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("v1.0.0-1", false)]
    [InlineData("v0.9.0-7", false)]
    [InlineData("v1.0.0-2", true)]
    [InlineData("v1.0.10-1", true)]
    public async Task Only_a_release_newer_than_the_one_in_use_is_offered(string tag, bool offered)
    {
        await TurnOnAsync();
        Publish(Published(tag));

        Assert.Equal(offered, (await ViewAsync()).Update is not null);
    }

    [Fact]
    public async Task A_release_the_plugin_cant_use_isnt_offered()
    {
        await TurnOnAsync();
        var whole = Published("v1.1.0-1");
        PublishedEngine[] unusable =
        [
            Published("v1.1.0-1", layout: 2),
            whole with { Tag = "../../v1.1.0-1" },
            whole with { Files = [] },
            whole with { Files = [new PublishedFile("another.zip", whole.Files[0].Sha256, 1)] },
            whole with { Files = [whole.Files[0] with { Sha256 = "" }] },
        ];

        foreach (var published in unusable)
        {
            Publish(published);
            setup = NewSetup();
            Assert.Null((await ViewAsync()).Update);
        }
        files[NewestPath] = Encoding.UTF8.GetBytes("<html>");
        setup = NewSetup();
        Assert.Null((await ViewAsync()).Update);
    }

    [Fact]
    public async Task The_newest_release_is_asked_for_now_and_then_and_an_offer_stays_while_no_answer_comes()
    {
        await TurnOnAsync();
        Publish(Published("v1.1.0-1"));

        await ViewAsync();
        await ViewAsync();
        Assert.Equal(1, AskedForNewest);
        clock.Now += TimeSpan.FromDays(1);
        files.Remove(NewestPath);

        Assert.NotNull((await ViewAsync()).Update);
        Assert.Equal(2, AskedForNewest);
    }

    [Fact]
    public async Task An_update_that_doesnt_come_leaves_the_engine_as_it_was()
    {
        await TurnOnAsync();
        var newer = Publish(Published("v1.1.0-1"));
        await ViewAsync();
        files[$"/{newer}/{Pack}"] = files[$"/v1.0.0-1/{Pack}"];

        // The bytes aren't those the release names, and nobody is there to say that it should be tried again.
        await Assert.ThrowsAsync<EngineException>(() => UpdateAsync(newer));

        Assert.Equal("v1.0.0-1", Started());
        Assert.NotNull((await ViewAsync()).Update);
    }

    [Fact]
    public async Task An_update_no_longer_offered_is_refused_and_downloads_nothing()
    {
        await TurnOnAsync();
        Publish(Published("v1.2.0-1"));
        await ViewAsync();
        var asked = server.Requests.Count;

        Assert.Equal(SetupProblem.Stale, (await Assert.ThrowsAsync<SetupException>(() => UpdateAsync("v1.1.0-1"))).Problem);

        Assert.Equal((asked, "v1.0.0-1"), (server.Requests.Count, Started()));
    }

    [Fact]
    public async Task A_plugin_turned_off_while_its_update_comes_stays_off()
    {
        await TurnOnAsync();
        var newer = Publish(Published("v1.1.0-1"));
        await ViewAsync();

        await Assert.ThrowsAsync<SetupException>(() => UpdateAsync(newer, state =>
        {
            if (state.Phase == EnginePhase.Unpacking) PluginChoices.None.Save(ChoicesFile);
        }));

        Assert.False(setup.Saved()!.IsOn(Plugin));
    }

    [Fact]
    public async Task The_release_before_an_update_stays_on_the_machine_and_older_ones_go()
    {
        await TurnOnAsync();
        foreach (var tag in new[] { "v1.1.0-1", "v1.2.0-1" })
        {
            Publish(Published(tag));
            clock.Now += TimeSpan.FromDays(1);
            await ViewAsync();
            Assert.True(await UpdateAsync(tag));
        }

        bool IsHere(string tag) => plugin.ReleaseOf(Published(tag)) is { } release && Store.Find(Plugin, release, release.Builds[0]) is not null;
        Assert.Equal((false, true, true), (IsHere("v1.0.0-1"), IsHere("v1.1.0-1"), IsHere("v1.2.0-1")));
    }

    [Fact]
    public void A_release_kept_that_a_newer_plugin_cant_use_gives_way_to_the_one_it_was_built_with()
    {
        var kept = new ChosenPlugin(Plugin, Release: Published("v9.0.0-1", layout: 2));

        Assert.Equal(plugin.BuiltWith, EngineUpdates.InUse(plugin, kept));
    }

    [Fact]
    public void Choices_with_a_release_are_loaded_as_they_were_and_another_release_is_another_choice()
    {
        var choices = PluginChoices.None.With(new ChosenPlugin(Plugin, Release: Published("v1.0.0-1")));
        choices.Save(ChoicesFile);

        var loaded = PluginChoices.Load(ChoicesFile)!;

        Assert.True(choices.SameAs(loaded));
        Assert.Equal(choices.RevisionOf(Plugin), loaded.RevisionOf(Plugin));
        Assert.False(choices.SameAs(PluginChoices.None.With(new ChosenPlugin(Plugin, Release: Published("v1.0.0-2")))));
    }

    [Fact]
    public void Bloodshot_takes_only_a_release_with_both_its_packs_laid_out_as_it_knows_them()
    {
        var bloodshot = new BloodshotPlugin();
        var built = bloodshot.BuiltWith;

        Assert.Equal(built.Tag, bloodshot.ReleaseOf(built)?.Tag);
        Assert.All(built.Files, file => Assert.Null(bloodshot.ReleaseOf(built with { Files = built.Files.Where(other => other != file).ToList() })));
        Assert.Null(bloodshot.ReleaseOf(built with { Layout = built.Layout + 1 }));
    }
}
