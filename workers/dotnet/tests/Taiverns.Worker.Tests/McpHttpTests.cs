using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker.Mcp;

namespace Taiverns.Worker.Tests;

/// <summary>taiverns mcp as a server of its own, over HTTP, with tools of the test's own: the transport, apart from what its tools do.</summary>
public sealed class McpHttpTests : IAsyncLifetime
{
    private const string Token = "the token";

    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private McpHttpServer server = null!;
    private McpHttpClient client = null!;

    private CancellationToken Cancellation => timeout.Token;

    private static JsonObject NoArguments => new() { ["type"] = "object", ["properties"] = new JsonObject() };

    /// <summary>Says back its arguments, telling two steps on the way.</summary>
    private static McpTool Echo => new("echo", "Says back its arguments.", NoArguments, async (arguments, call) =>
    {
        await call.ProgressAsync("one");
        await call.ProgressAsync("two");
        return new McpResult(arguments.ToJsonString());
    });

    /// <summary>Never ends by itself; says when it is stopped.</summary>
    private McpTool Endless => new("endless", "Never ends by itself.", NoArguments, async (_, call) =>
    {
        try { await Task.Delay(Timeout.Infinite, call.Cancellation); }
        finally { stopped.TrySetResult(); }
        return new McpResult("never");
    });

    public async Task InitializeAsync()
    {
        server = await McpHttpServer.StartAsync(new McpServer("taiverns", "1.2.3", "How to use it.", [Echo, Endless]), 0, Token, Cancellation);
        client = new McpHttpClient(server.Url, Token);
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await server.DisposeAsync();
        timeout.Dispose();
    }

    private JsonObject Call(string tool, JsonObject? arguments = null) => client.Request("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() });

    private static JsonObject Cancelled(JsonObject call) => new() { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = call["id"]!.DeepClone() } };

    [Fact]
    public async Task A_session_starts_with_initialize_and_a_call_tells_its_progress_as_events_then_answers()
    {
        var initialized = await client.InitializeAsync(Cancellation);

        var (text, isError, progress) = await client.CallAsync("echo", new JsonObject { ["text"] = "a tavern" }, Cancellation, progressToken: "mine");

        Assert.NotNull(client.Session);
        Assert.Equal("taiverns", initialized["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        Assert.False(isError);
        Assert.Equal("a tavern", JsonNode.Parse(text)!["text"]!.GetValue<string>());
        Assert.Equal(["one", "two"], progress.Select(told => told["params"]!["message"]!.GetValue<string>()));
        Assert.All(progress, told => Assert.Equal("mine", told["params"]!["progressToken"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_client_that_takes_JSON_alone_gets_the_answer_alone()
    {
        await client.InitializeAsync(Cancellation);
        var call = Call("echo", new JsonObject { ["text"] = "a tavern" });

        using var response = await client.SendAsync(client.Post(call, events: false), Cancellation);
        var messages = await McpHttpClient.MessagesAsync(response, Cancellation);

        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(call["id"]!.ToJsonString(), Assert.Single(messages)["id"]!.ToJsonString());
    }

    [Fact]
    public async Task A_notification_is_taken_with_no_answer()
    {
        await client.InitializeAsync(Cancellation);

        using var response = await client.SendAsync(client.Post(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }), Cancellation);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Cancellation));
    }

    [Fact]
    public async Task A_call_its_session_cancels_is_stopped_and_its_events_end_unanswered()
    {
        await client.InitializeAsync(Cancellation);
        var call = Call("endless");
        using var running = await client.SendAsync(client.Post(call), Cancellation);
        var messages = McpHttpClient.MessagesAsync(running, Cancellation);

        using var cancelling = await client.SendAsync(client.Post(Cancelled(call)), Cancellation);
        await stopped.Task.WaitAsync(Cancellation);

        Assert.Equal(HttpStatusCode.Accepted, cancelling.StatusCode);
        Assert.Empty(await messages);
    }

    [Fact]
    public async Task A_cancel_from_another_session_stops_nothing()
    {
        await client.InitializeAsync(Cancellation);
        using var other = new McpHttpClient(server.Url, Token);
        await other.InitializeAsync(Cancellation);
        var call = Call("endless");
        using var running = await client.SendAsync(client.Post(call), Cancellation);

        using var cancelling = await other.SendAsync(other.Post(Cancelled(call)), Cancellation);
        await other.AskAsync("ping", null, Cancellation);

        Assert.False(stopped.Task.IsCompleted);
    }

    [Fact]
    public async Task A_call_whose_client_goes_is_stopped()
    {
        await client.InitializeAsync(Cancellation);
        using var going = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var running = await client.SendAsync(client.Post(Call("endless")), going.Token);

        await going.CancelAsync();
        running.Dispose();

        await stopped.Task.WaitAsync(Cancellation);
    }

    [Fact]
    public async Task Ending_a_session_stops_its_calls()
    {
        await client.InitializeAsync(Cancellation);
        using var running = await client.SendAsync(client.Post(Call("endless")), Cancellation);
        var ending = new HttpRequestMessage(HttpMethod.Delete, server.Url);
        ending.Headers.Authorization = new("Bearer", Token);
        ending.Headers.Add(McpHttpServer.SessionHeader, client.Session);

        using var ended = await client.SendAsync(ending, Cancellation);
        await stopped.Task.WaitAsync(Cancellation);

        Assert.True(ended.IsSuccessStatusCode);
    }

    [Fact]
    public async Task A_session_the_server_doesnt_know_as_after_it_started_again_is_taken_as_a_new_one()
    {
        var request = client.Post(client.Request("tools/list"));
        request.Headers.Add(McpHttpServer.SessionHeader, "a session of a server before this one");

        using var response = await client.SendAsync(request, Cancellation);
        var answer = Assert.Single(await McpHttpClient.MessagesAsync(response, Cancellation));

        Assert.Equal(2, answer["result"]!["tools"]!.AsArray().Count);
    }

    public static TheoryData<string> Refusals => ["no token", "another token", "a web page's origin", "another host", "a body that isn't JSON", "a version it doesn't speak", "a GET"];

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_request_without_the_token_from_a_web_page_or_to_another_host_is_refused_before_it_reaches_the_tools(string what)
    {
        var request = client.Post(client.Request("tools/call", new JsonObject { ["name"] = "endless", ["arguments"] = new JsonObject() }));
        var expected = HttpStatusCode.BadRequest;
        switch (what)
        {
            case "no token":
                request.Headers.Authorization = null;
                expected = HttpStatusCode.Unauthorized;
                break;
            case "another token":
                request.Headers.Authorization = new("Bearer", Token + "!");
                expected = HttpStatusCode.Unauthorized;
                break;
            case "a web page's origin":
                request.Headers.Add("Origin", "https://a-web-page.example");
                expected = HttpStatusCode.Forbidden;
                break;
            case "another host":
                request.Headers.Host = "a-name-that-points-here.example";
                break;
            case "a body that isn't JSON":
                request.Content = new StringContent(await request.Content!.ReadAsStringAsync(Cancellation), Encoding.UTF8, "text/plain");
                expected = HttpStatusCode.UnsupportedMediaType;
                break;
            case "a version it doesn't speak":
                request.Headers.Add(McpHttpServer.VersionHeader, "1999-01-01");
                break;
            case "a GET":
                request.Method = HttpMethod.Get;
                request.Content = null;
                expected = HttpStatusCode.MethodNotAllowed;
                break;
        }

        using var response = await client.SendAsync(request, Cancellation);

        Assert.Equal(expected, response.StatusCode);
        Assert.False(stopped.Task.IsCompleted);
        if (expected == HttpStatusCode.Unauthorized) Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
    }

    [Fact]
    public void The_token_is_the_same_each_time_for_a_key_another_for_another_key_or_tAIvern_and_holds_nothing_of_the_key()
    {
        var server = new Uri("https://taiverns.example");
        var token = McpHttpServer.TokenFor(server, "my-pool", "my-key");

        Assert.Equal(token, McpHttpServer.TokenFor(server, "my-pool", "my-key"));
        Assert.NotEqual(token, McpHttpServer.TokenFor(server, "my-pool", "another-key"));
        Assert.NotEqual(token, McpHttpServer.TokenFor(server, "another-pool", "my-key"));
        Assert.NotEqual(token, McpHttpServer.TokenFor(new Uri("https://another.example"), "my-pool", "my-key"));
        Assert.DoesNotContain("my-key", token, StringComparison.Ordinal);
    }
}

/// <summary>taiverns mcp's tools as a server of its own, apart from the agents, whose working folder isn't theirs.</summary>
public sealed class McpApartTests : IAsyncLifetime
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly DirectoryInfo loot = Directory.CreateTempSubdirectory("taiverns-mcp-apart-");
    private readonly FakeServer taivern = new(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
    private TaivernsClient client = null!;
    private JobTools tools = null!;
    private McpSession session = null!;

    private CancellationToken Cancellation => timeout.Token;

    public Task InitializeAsync()
    {
        client = new TaivernsClient(new Uri("https://taiverns.example"), "my-pool", "my-key", new HttpClient(taivern));
        tools = new JobTools(client, [new TestPlugin()], loot, new HuggingFace(new HttpClient(taivern)), McpRun.Server);
        session = new McpSession(new McpServer("taiverns", "1.2.3", tools.Instructions, tools.Tools));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await session.DisposeAsync();
        await tools.DisposeAsync();
        client.Dispose();
        loot.Delete(recursive: true);
        timeout.Dispose();
    }

    public static TheoryData<string> Partial => ["a file", "a folder"];

    [Theory]
    [MemberData(nameof(Partial))]
    public async Task A_path_not_given_in_full_is_refused_before_anything_is_posted(string what)
    {
        var picture = new FileInfo(Path.Combine(loot.FullName, "picture.png"));
        await File.WriteAllBytesAsync(picture.FullName, [1, 2, 3], Cancellation);
        var arguments = new JsonObject { ["kind"] = TestPlugin.Kind, ["input"] = new JsonObject { ["text"] = "a tavern" } };
        if (what == "a file") arguments["files"] = new JsonArray("picture.png");
        else
        {
            arguments["files"] = new JsonArray(picture.FullName);
            arguments["folder"] = "loot";
        }

        var (text, isError, _) = await session.CallAsync("run_job", arguments, Cancellation);

        Assert.True(isError, text);
        Assert.Empty(taivern.Requests);
    }

    [Fact]
    public void Without_a_folder_named_a_server_of_its_own_saves_loot_in_the_users_home_wherever_it_starts_and_a_session_or_a_call_where_it_starts()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal(home, JobTools.DefaultFolder(McpRun.Server).Parent!.FullName.TrimEnd(Path.DirectorySeparatorChar));
        foreach (var run in new[] { McpRun.Session, McpRun.Call }) Assert.Equal(Environment.CurrentDirectory.TrimEnd(Path.DirectorySeparatorChar), JobTools.DefaultFolder(run).Parent!.FullName.TrimEnd(Path.DirectorySeparatorChar));
        Assert.Single(Enum.GetValues<McpRun>().Select(run => JobTools.DefaultFolder(run).Name).Distinct());
    }

    [Fact]
    public async Task The_tools_that_save_loot_say_where_it_goes_without_a_folder()
    {
        var (answer, _) = await session.AskAsync("tools/list", null, Cancellation);

        var withFolder = answer["result"]!["tools"]!.AsArray().Where(tool => tool!["name"]!.GetValue<string>() is "run_job" or "get_job").ToList();
        Assert.Equal(2, withFolder.Count);
        Assert.All(withFolder, tool => Assert.Contains(loot.FullName, tool!["inputSchema"]!["properties"]!["folder"]!["description"]!.GetValue<string>(), StringComparison.Ordinal));
    }
}
