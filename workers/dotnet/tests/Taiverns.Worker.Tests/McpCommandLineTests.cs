using System.Text.Json.Nodes;
using Taiverns.Testing;
using Taiverns.Worker.Mcp;

namespace Taiverns.Worker.Tests;

/// <summary>taiverns mcp tools and taiverns mcp call, with tools of the test's own: the command line, apart from what its tools do.</summary>
public sealed class McpCommandLineTests : IDisposable
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly StringWriter output = new(), error = new();
    private readonly List<JsonObject> called = [];

    private CancellationToken Cancellation => timeout.Token;

    public void Dispose()
    {
        timeout.Dispose();
        output.Dispose();
        error.Dispose();
    }

    private static JsonObject NoArguments => new() { ["type"] = "object", ["properties"] = new JsonObject() };

    /// <summary>A tool that answers with what <paramref name="answer"/> makes of its arguments, telling of its progress first, and keeps the arguments it was called with.</summary>
    private McpTool Tool(string name, Func<JsonObject, McpResult> answer, string? progress = null) => new(name, $"The tool {name}.", NoArguments, async (arguments, call) =>
    {
        called.Add(arguments);
        if (progress is not null) await call.ProgressAsync(progress);
        return answer(arguments);
    });

    private McpTool Echo => Tool("echo", arguments => new McpResult(arguments["text"]?.GetValue<string>() ?? ""));

    private Task<int> CallAsync(IReadOnlyList<McpTool> tools, string name, string? arguments) => McpCommandLine.CallAsync(tools, name, arguments, output, error, Cancellation);

    [Fact]
    public async Task The_tools_are_listed_as_tools_list_gives_them_after_what_taiverns_mcp_tells_an_agent_of_itself()
    {
        McpTool[] tools = [Echo, Tool("other", _ => new McpResult(""))];
        await using var session = new McpSession(new McpServer("taiverns", "1.2.3", "How to use it.", tools));
        var (listed, _) = await session.AskAsync("tools/list", null, Cancellation);

        var printed = JsonNode.Parse(McpCommandLine.Tools("How to use it.", tools))!;

        Assert.Equal("How to use it.", printed["instructions"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(listed["result"]!["tools"], printed["tools"]), printed.ToJsonString());
    }

    [Fact]
    public async Task A_call_runs_its_tool_with_its_arguments_and_prints_its_answer_alone()
    {
        var code = await CallAsync([Echo], "echo", """{ "text": "hello" }""");

        Assert.Equal(0, code);
        Assert.Equal("hello", output.ToString().TrimEnd());
        Assert.Equal("", error.ToString());
    }

    [Fact]
    public async Task A_call_with_no_arguments_runs_its_tool_with_none()
    {
        await CallAsync([Echo], "echo", null);

        Assert.True(JsonNode.DeepEquals(new JsonObject(), Assert.Single(called)));
    }

    [Fact]
    public async Task What_a_tool_tells_of_how_it_goes_goes_to_the_error_output_leaving_the_output_to_its_answer()
    {
        var code = await CallAsync([Tool("slow", _ => new McpResult("done"), progress: "half way")], "slow", null);

        Assert.Equal(0, code);
        Assert.Equal("done", output.ToString().TrimEnd());
        Assert.Contains("half way", error.ToString(), StringComparison.Ordinal);
    }

    public static TheoryData<string> Failures => ["an answer that is an error", "a tool that throws"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_tools_error_goes_to_the_error_output_with_the_exit_code_1(string how)
    {
        const string problem = "the job wasn't posted";
        var tool = Tool("failing", _ => how == "a tool that throws" ? throw new InvalidOperationException(problem) : McpResult.Error(problem));

        var code = await CallAsync([tool], "failing", null);

        Assert.Equal(1, code);
        Assert.Equal("", output.ToString());
        Assert.Contains(problem, error.ToString(), StringComparison.Ordinal);
    }

    public static TheoryData<string, string?> Mistakes => new()
    {
        { "no such tool", null },
        { "echo", "not JSON" },
        { "echo", "[1, 2]" },
        { "echo", "\"a text\"" },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public async Task A_tool_that_doesnt_exist_or_arguments_that_arent_a_JSON_object_are_refused_as_the_command_lines_mistake_and_nothing_runs(string name, string? arguments)
    {
        var code = await CallAsync([Echo], name, arguments);

        Assert.Equal(2, code);
        Assert.Empty(called);
        Assert.Equal("", output.ToString());
        Assert.NotEqual("", error.ToString());
    }

    [Fact]
    public async Task A_call_stopped_before_its_tool_ends_says_nothing_and_lets_the_stop_through()
    {
        using var stop = new CancellationTokenSource();
        var tool = new McpTool("waiting", "Waits until stopped.", NoArguments, async (_, call) =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, call.Cancellation);
            return new McpResult("never");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => McpCommandLine.CallAsync([tool], "waiting", null, output, error, stop.Token));
        Assert.Equal("", output.ToString());
    }
}
