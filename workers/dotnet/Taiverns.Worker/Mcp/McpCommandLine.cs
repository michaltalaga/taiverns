using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taiverns.Worker.Mcp;

/// <summary>
/// taiverns mcp tools and taiverns mcp call: taiverns mcp's tools from the command line, a call a command, for an agent that
/// has a shell but loads no MCP server, such as one whose MCP servers come only from its account (CONTEXT.md, decision 58).
/// The tools run as <see cref="McpRun.Call"/> has them: a job goes through the tAIvern's store, so that it needs nothing of
/// the command once it ends.
/// </summary>
internal static class McpCommandLine
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>The tools, each as tools/list gives it, after what taiverns mcp tells an agent of itself.</summary>
    public static string Tools(string instructions, IReadOnlyList<McpTool> tools) => new JsonObject
    {
        ["instructions"] = instructions,
        ["tools"] = new JsonArray([.. tools.Select(tool => (JsonNode)McpServer.Describe(tool))]),
    }.ToJsonString(Indented);

    /// <summary>
    /// Runs the tool named once, with <paramref name="arguments"/>, a JSON object, or none: its answer goes to
    /// <paramref name="output"/>, and the exit code is 0; an answer that is an error goes to <paramref name="error"/>, with
    /// 1, as does what the tool says of how it goes. A call the command line got wrong, a tool that doesn't exist or
    /// arguments that aren't a JSON object, is refused with 2, as other commands are.
    /// </summary>
    public static async Task<int> CallAsync(IReadOnlyList<McpTool> tools, string name, string? arguments, TextWriter output, TextWriter error, CancellationToken cancellation)
    {
        if (tools.FirstOrDefault(tool => tool.Name == name) is not { } tool)
        {
            await error.WriteLineAsync($"No such tool: {name}. The tools are {string.Join(", ", tools.Select(each => each.Name))}: taiverns mcp tools says what each takes.");
            return 2;
        }
        JsonObject given;
        try { given = arguments is null ? new JsonObject() : JsonNode.Parse(arguments) as JsonObject ?? throw new JsonException("They are a JSON value, but not an object."); }
        catch (JsonException problem)
        {
            await error.WriteLineAsync($"--args takes {name}'s arguments as a JSON object, such as {{\"id\": \"…\"}}: {problem.Message}");
            return 2;
        }
        McpResult result;
        try { result = await tool.Run(given, new McpCall(cancellation, words => error.WriteLineAsync(words))); }
        catch (Exception failed) when (failed is not OperationCanceledException || !cancellation.IsCancellationRequested) { result = McpResult.Error(failed.Message); }
        await (result.IsError ? error : output).WriteLineAsync(result.Text);
        return result.IsError ? 1 : 0;
    }
}
