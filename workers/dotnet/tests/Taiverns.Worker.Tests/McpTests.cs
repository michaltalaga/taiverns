using System.Text.Json.Nodes;
using Taiverns.Testing;
using Taiverns.Worker.Mcp;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Tests;

/// <summary>taiverns mcp's server, with tools of the test's own: the protocol, apart from what its tools do.</summary>
public sealed class McpTests : IDisposable
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private CancellationToken Cancellation => timeout.Token;

    public void Dispose() => timeout.Dispose();

    private static JsonObject NoArguments => new() { ["type"] = "object", ["properties"] = new JsonObject() };

    private static McpTool Echo => new("echo", "Says back its text.", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string" } } },
        (arguments, _) => Task.FromResult(new McpResult(arguments["text"]?.GetValue<string>() ?? "")));

    private static McpSession Start(params McpTool[] tools) => new(new McpServer("taiverns", "1.2.3", "How to use it.", tools));

    [Fact]
    public async Task It_answers_initialize_with_the_version_asked_for_where_it_speaks_it_and_with_its_newest_otherwise()
    {
        await using var session = Start(Echo);

        foreach (var (asked, expected) in new[] { (McpServer.Versions[^1], McpServer.Versions[^1]), ("1999-01-01", McpServer.Versions[0]) })
        {
            var (answer, _) = await session.AskAsync("initialize", new JsonObject { ["protocolVersion"] = asked, ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "a client", ["version"] = "1" } }, Cancellation);

            var result = answer["result"]!;
            Assert.Equal(expected, result["protocolVersion"]!.GetValue<string>());
            Assert.NotNull(result["capabilities"]!["tools"]);
            Assert.Equal("taiverns", result["serverInfo"]!["name"]!.GetValue<string>());
            Assert.Equal("How to use it.", result["instructions"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task It_lists_its_tools_each_with_what_it_does_and_the_schema_of_its_arguments()
    {
        var other = new McpTool("other", "Does nothing.", NoArguments, (_, _) => Task.FromResult(new McpResult("")));
        await using var session = Start(Echo, other);

        var (answer, _) = await session.AskAsync("tools/list", null, Cancellation);

        var tools = answer["result"]!["tools"]!.AsArray();
        Assert.Equal(["echo", "other"], tools.Select(tool => tool!["name"]!.GetValue<string>()));
        Assert.All(tools, tool => Assert.Equal("object", tool!["inputSchema"]!["type"]!.GetValue<string>()));
        Assert.Equal(Echo.Description, tools[0]!["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_call_runs_its_tool_with_its_arguments_and_answers_with_what_the_tool_says()
    {
        await using var session = Start(Echo);

        var (text, isError, _) = await session.CallAsync("echo", new JsonObject { ["text"] = "hello" }, Cancellation);

        Assert.Equal("hello", text);
        Assert.False(isError);
    }

    [Fact]
    public async Task A_tool_that_fails_answers_with_why_as_an_error_the_agent_sees_and_the_server_goes_on()
    {
        var failing = new McpTool("failing", "Fails.", NoArguments, (_, _) => throw new InvalidOperationException("It went wrong."));
        await using var session = Start(failing, Echo);

        var (text, isError, _) = await session.CallAsync("failing", new JsonObject(), Cancellation);
        var (after, _, _) = await session.CallAsync("echo", new JsonObject { ["text"] = "still here" }, Cancellation);

        Assert.True(isError);
        Assert.Contains("It went wrong.", text);
        Assert.Equal("still here", after);
    }

    [Fact]
    public async Task An_unknown_tool_or_method_is_refused_and_a_notification_is_never_answered()
    {
        await using var session = Start(Echo);
        session.Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });

        var (tool, before) = await session.AskAsync("tools/call", new JsonObject { ["name"] = "no-such-tool", ["arguments"] = new JsonObject() }, Cancellation);
        var (method, _) = await session.AskAsync("resources/list", null, Cancellation);

        Assert.Empty(before);
        Assert.Contains("no-such-tool", tool["error"]!["message"]!.GetValue<string>());
        Assert.NotEqual(tool["error"]!["code"]!.GetValue<int>(), method["error"]!["code"]!.GetValue<int>());
        Assert.Null(method["result"]);
    }

    [Fact]
    public async Task A_line_that_isnt_JSON_is_refused_and_the_server_goes_on()
    {
        await using var session = Start(Echo);
        session.SendLine("{ not json");

        var refused = await session.NextAsync(Cancellation);
        var (ping, _) = await session.AskAsync("ping", null, Cancellation);

        Assert.NotNull(refused["error"]);
        Assert.Null(refused["id"]);
        Assert.NotNull(ping["result"]);
    }

    [Fact]
    public async Task A_long_call_holds_up_no_other()
    {
        var release = new TaskCompletionSource();
        var slow = new McpTool("slow", "Waits to be let go.", NoArguments, async (_, call) =>
        {
            await release.Task.WaitAsync(call.Cancellation);
            return new McpResult("slow");
        });
        await using var session = Start(slow, Echo);
        var slowCall = session.Request("tools/call", new JsonObject { ["name"] = "slow", ["arguments"] = new JsonObject() });
        session.Send(slowCall);

        var (fast, _, _) = await session.CallAsync("echo", new JsonObject { ["text"] = "fast" }, Cancellation);
        release.SetResult();
        var answer = await session.NextAsync(Cancellation);

        Assert.Equal("fast", fast);
        Assert.Equal(slowCall["id"]!.ToJsonString(), answer["id"]!.ToJsonString());
    }

    [Fact]
    public async Task A_call_the_client_cancels_is_stopped_and_never_answered()
    {
        var stopped = new TaskCompletionSource();
        var endless = new McpTool("endless", "Never ends by itself.", NoArguments, async (_, call) =>
        {
            try { await Task.Delay(Timeout.Infinite, call.Cancellation); }
            finally { stopped.SetResult(); }
            return new McpResult("never");
        });
        await using var session = Start(endless);
        var call = session.Request("tools/call", new JsonObject { ["name"] = "endless", ["arguments"] = new JsonObject() });
        session.Send(call);

        session.Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = call["id"]!.DeepClone(), ["reason"] = "the user stopped it" } });
        await stopped.Task.WaitAsync(Cancellation);
        var (ping, before) = await session.AskAsync("ping", null, Cancellation);

        Assert.NotNull(ping["result"]);
        Assert.Empty(before);
    }

    [Fact]
    public async Task Progress_goes_to_a_client_that_asked_for_it_with_its_token_and_counts_up()
    {
        var steps = new McpTool("steps", "Tells of three steps.", NoArguments, async (_, call) =>
        {
            foreach (var step in new[] { "one", "two", "three" }) await call.ProgressAsync(step);
            return new McpResult("done");
        });
        await using var session = Start(steps);

        var (_, _, told) = await session.CallAsync("steps", new JsonObject(), Cancellation, progressToken: "my-token");
        var (_, _, untold) = await session.CallAsync("steps", new JsonObject(), Cancellation);

        Assert.Equal(["one", "two", "three"], told.Select(message => message["params"]!["message"]!.GetValue<string>()));
        Assert.All(told, message => Assert.Equal("my-token", message["params"]!["progressToken"]!.GetValue<string>()));
        var counts = told.Select(message => message["params"]!["progress"]!.GetValue<double>()).ToList();
        Assert.Equal(counts.Order(), counts);
        Assert.Equal(counts.Count, counts.Distinct().Count());
        Assert.Empty(untold);
    }

    [Fact]
    public async Task When_its_input_ends_it_stops_the_calls_under_way_and_ends()
    {
        var stopped = new TaskCompletionSource();
        var endless = new McpTool("endless", "Never ends by itself.", NoArguments, async (_, call) =>
        {
            try { await Task.Delay(Timeout.Infinite, call.Cancellation); }
            finally { stopped.SetResult(); }
            return new McpResult("never");
        });
        var session = Start(endless);
        session.Send(session.Request("tools/call", new JsonObject { ["name"] = "endless", ["arguments"] = new JsonObject() }));
        var (ping, _) = await session.AskAsync("ping", null, Cancellation);

        session.EndInput();
        await session.Running.WaitAsync(Cancellation);

        Assert.True(stopped.Task.IsCompleted);
        Assert.NotNull(ping["result"]);
        await session.DisposeAsync();
    }

    [Fact]
    public void Loot_is_named_by_what_its_first_bytes_say_it_is_and_anything_else_is_bin()
    {
        var png = new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };
        var glb = "glTF\x02\0\0\0"u8.ToArray();
        var unknown = new byte[] { 1, 2, 3 };

        Assert.Equal(".png", JobTools.ExtensionOf(png));
        Assert.Equal(".glb", JobTools.ExtensionOf(glb));
        foreach (var format in SoundFormats.All) Assert.Equal("." + format.Name, JobTools.ExtensionOf(SoundFormatsTests.Written(format, WavTests.Made(44_100, 2, 1)).AsSpan(0, JobTools.HeadSize)));
        Assert.Equal(".mp3", JobTools.ExtensionOf("ID3\x04"u8));
        Assert.Equal(".mp4", JobTools.ExtensionOf("\0\0\0 ftypisom"u8));
        Assert.Equal(".bin", JobTools.ExtensionOf(unknown));
        Assert.Equal(".bin", JobTools.ExtensionOf([]));
    }

    [Fact]
    public void Where_an_input_names_one_of_its_files_by_its_path_it_names_it_by_its_sha256_and_nothing_else_changes()
    {
        var input = JsonNode.Parse("""{ "prompt": "style.safetensors", "loras": [{ "file": "./style.safetensors", "strength": 0.8 }], "steps": 20 }""");
        var hashes = new Dictionary<string, string> { ["./style.safetensors"] = new string('a', 64) };

        var named = JobTools.Named(input, hashes)!;

        Assert.Equal(hashes["./style.safetensors"], named["loras"]![0]!["file"]!.GetValue<string>());
        Assert.Equal("style.safetensors", named["prompt"]!.GetValue<string>());
        Assert.Equal(0.8, named["loras"]![0]!["strength"]!.GetValue<double>());
        Assert.Equal(20, named["steps"]!.GetValue<int>());
        Assert.Equal("./style.safetensors", input!["loras"]![0]!["file"]!.GetValue<string>());
    }
}
