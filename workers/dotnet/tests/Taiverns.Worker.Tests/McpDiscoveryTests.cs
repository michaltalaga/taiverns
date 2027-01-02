using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker.Mcp;
using Taiverns.Worker.Plugins;

namespace Taiverns.Worker.Tests;

/// <summary>How an agent finds what tAIverns can do, beyond the models its tAIvern has: from what it is told first, and from the tools it may ask.</summary>
public sealed class McpDiscoveryTests : IAsyncLifetime
{
    /// <summary>Where Claude Code cuts off what a server tells of itself, and a tool's description.</summary>
    private const int MostAgentReads = 2048;

    private const string Speech = "speech.generate", Music = "music.generate", Film = "video.render";

    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly DirectoryInfo loot = Directory.CreateTempSubdirectory("taiverns-mcp-discovery-");
    private readonly List<Model> shelf = [];
    private readonly List<McpSession> sessions = [];
    private readonly TaivernsClient client;
    private readonly FakeReleases releases = new();

    public McpDiscoveryTests() => client = new TaivernsClient(new Uri("https://taiverns.example"), "my-pool", "my-key",
        new HttpClient(new FakeServer(request => request.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(shelf, Wire.Json), Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.NotFound))));

    private CancellationToken Cancellation => timeout.Token;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var session in sessions) await session.DisposeAsync();
        client.Dispose();
        loot.Delete(recursive: true);
        timeout.Dispose();
    }

    private sealed class FakeReleases : IReleases
    {
        public Version? Newest { get; set; }
        public Task<Version?> NewestAsync(CancellationToken cancellation) => Task.FromResult(Newest);
    }

    /// <summary>taiverns mcp's tools with the plugins built in, or those given, as the version <paramref name="running"/>.</summary>
    private JobTools Tools(McpRun run = McpRun.Session, string running = "1.2.3", params IPlugin[] plugins) =>
        new(client, plugins.Length > 0 ? plugins : BuiltIn(), loot, new HuggingFace(new HttpClient()), run, update: new UpdateNotice(releases, running));

    private static IPlugin[] BuiltIn() => [.. BuiltInPlugins.All.Select(create => create())];

    private async Task<JsonNode> AskAsync(JobTools tools, string tool, JsonObject? arguments = null)
    {
        var session = new McpSession(new McpServer("taiverns", "1.2.3", tools.Instructions, tools.Tools));
        sessions.Add(session);
        var (answer, isError) = await session.CallJsonAsync(tool, arguments ?? [], Cancellation);
        Assert.False(isError, answer.ToJsonString());
        return answer;
    }

    private void PutOnShelf(string name, string plugin, params string[] kinds) =>
        shelf.Add(new Model(name, new ModelVersion(name, 1, plugin, null, kinds, [], new Requirements(), null, null, null, null, null, DateTimeOffset.UnixEpoch), 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

    private static JsonNode? KindIn(JsonNode? kinds, string kind) => kinds?.AsArray().SingleOrDefault(view => view!["kind"]!.GetValue<string>() == kind);

    private static List<string> PluginsSuggested(JsonNode? kind) => [.. (kind?["suggested"]?.AsArray() ?? []).Select(model => model!["add_model"]!["plugin"]!.GetValue<string>())];

    [Fact]
    public async Task An_agent_that_asks_for_the_shelf_alone_learns_of_the_kinds_no_model_there_runs_and_what_to_add_for_them()
    {
        PutOnShelf("my-songs", "acestep-cpp", Music);

        var answer = await AskAsync(Tools(), "list_models");

        Assert.Equal("my-songs", Assert.Single(answer["models"]!.AsArray())!["name"]!.GetValue<string>());
        Assert.Null(KindIn(answer["kindsWithNoModelHere"], Music));
        Assert.Equal(["llama-cpp"], PluginsSuggested(KindIn(answer["kindsWithNoModelHere"], Speech)));
    }

    [Fact]
    public async Task A_model_is_suggested_only_for_a_plugin_that_has_none_on_the_shelf()
    {
        PutOnShelf("my-sounds", "sa3-cpp", Music);
        var before = KindIn((await AskAsync(Tools(), "describe_kinds"))["kinds"], Music);
        PutOnShelf("my-songs", "acestep-cpp", Music);
        var after = KindIn((await AskAsync(Tools(), "describe_kinds"))["kinds"], Music);

        Assert.Equal(["acestep-cpp"], PluginsSuggested(before));
        Assert.Empty(PluginsSuggested(after));
    }

    [Fact]
    public async Task A_kind_described_in_full_has_its_contract_and_the_model_to_add()
    {
        var answer = await AskAsync(Tools(), "describe_kinds", new JsonObject { ["kinds"] = new JsonArray(Speech) });

        var kind = Assert.Single(answer["kinds"]!.AsArray())!;
        Assert.NotNull(kind["input"]!["properties"]!["script"]);
        Assert.Equal(["llama-cpp"], PluginsSuggested(kind));
    }

    [Fact]
    public async Task A_kind_that_needs_no_model_says_so()
    {
        var kinds = (await AskAsync(Tools(), "describe_kinds"))["kinds"];

        Assert.False(KindIn(kinds, Film)!["needsModel"]!.GetValue<bool>());
        Assert.Null(KindIn(kinds, Speech)!["needsModel"]);
    }

    public static TheoryData<string> EveryPluginThatSuggests => new(BuiltIn().Where(plugin => plugin.Suggested.Count > 0).Select(PluginNames.Of));

    [Theory]
    [MemberData(nameof(EveryPluginThatSuggests))]
    public void A_model_suggested_has_every_file_its_plugin_needs_each_one_the_plugin_would_guess_to_play_its_role(string name)
    {
        var plugin = BuiltIn().Single(plugin => PluginNames.Of(plugin) == name);

        Assert.All(plugin.Suggested, model =>
        {
            Assert.Empty(plugin.Roles.Where(role => role.Required).Select(role => role.Role).Except(model.Files.Keys));
            Assert.All(model.Files, file => Assert.Equal(file.Key, plugin.Roles.First(role => role.Patterns.Any(pattern => Matches(pattern, file.Value))).Role));
        });
    }

    private static bool Matches(string pattern, string path) =>
        Regex.IsMatch(pattern.Contains('/') ? path : path.Split('/')[^1], "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.IgnoreCase);

    public static TheoryData<string> EveryRun => new(Enum.GetNames<McpRun>());

    [Theory]
    [MemberData(nameof(EveryRun))]
    public void What_an_agent_is_told_first_names_every_kind_and_is_read_to_its_end(string run)
    {
        var tools = Tools(Enum.Parse<McpRun>(run));

        Assert.All(KindContracts.All, contract => Assert.Contains(contract.Kind, tools.Instructions));
        Assert.InRange(Encoding.UTF8.GetByteCount(tools.Instructions), 1, MostAgentReads);
        Assert.All(tools.Tools, tool => Assert.InRange(Encoding.UTF8.GetByteCount(tool.Description), 1, MostAgentReads));
    }

    [Theory]
    [InlineData("list_models")]
    [InlineData("describe_kinds")]
    [InlineData("list_plugins")]
    public async Task An_agent_that_asks_what_there_is_hears_of_a_newer_taiverns(string tool)
    {
        releases.Newest = new Version(1, 10, 0);

        var answer = await AskAsync(Tools(running: "1.9.0"), tool);

        Assert.Contains("1.10.0", answer["update"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("1.10.0", "1.10.0")]
    [InlineData("1.11.0", "1.10.0")]
    [InlineData("1.9.0", null)]
    // A build that isn't a release's.
    [InlineData("0.0.0", "1.10.0")]
    public async Task It_hears_of_none_where_the_newest_runs_or_none_is_known(string running, string? newest)
    {
        releases.Newest = newest is null ? null : Version.Parse(newest);

        Assert.Null((await AskAsync(Tools(running: running), "list_models"))["update"]);
    }
}

/// <summary>The newest release of taiverns, as nuget.org lists them.</summary>
public sealed class NuGetReleasesTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock clock = new();
    private string? listed = """{ "versions": ["0.9.0", "0.10.0", "0.2.0", "0.11.0-beta.1"] }""";
    private readonly FakeServer server;
    private readonly NuGetReleases releases;

    public NuGetReleasesTests()
    {
        server = new FakeServer(_ => listed is null ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listed) });
        releases = new NuGetReleases(new HttpClient(server), clock);
    }

    [Fact]
    public async Task The_newest_is_the_highest_version_released_in_full()
    {
        Assert.Equal(new Version(0, 10, 0), await releases.NewestAsync(CancellationToken.None));
    }

    [Fact]
    public async Task It_is_asked_for_again_only_once_hours_have_passed()
    {
        await releases.NewestAsync(CancellationToken.None);
        listed = """{ "versions": ["0.12.0"] }""";
        var soon = await releases.NewestAsync(CancellationToken.None);
        var askedSoon = server.Requests.Count;
        clock.Now += TimeSpan.FromDays(1);
        var later = await releases.NewestAsync(CancellationToken.None);

        Assert.Equal(1, askedSoon);
        Assert.Equal(new Version(0, 10, 0), soon);
        Assert.Equal(new Version(0, 12, 0), later);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not JSON")]
    [InlineData("""{ "versions": [] }""")]
    public async Task An_answer_that_cant_be_had_or_read_leaves_what_was_known(string? answer)
    {
        listed = answer;
        var none = await releases.NewestAsync(CancellationToken.None);
        clock.Now += TimeSpan.FromDays(1);
        listed = """{ "versions": ["0.10.0"] }""";
        await releases.NewestAsync(CancellationToken.None);
        clock.Now += TimeSpan.FromDays(1);
        listed = answer;

        Assert.Null(none);
        Assert.Equal(new Version(0, 10, 0), await releases.NewestAsync(CancellationToken.None));
    }
}
