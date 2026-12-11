using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taiverns.Worker.Mcp;

/// <summary>A tool of the MCP server: its name, what it does, for the agent, the JSON Schema of its arguments, and what runs it.</summary>
public sealed record McpTool(string Name, string Description, JsonObject InputSchema, Func<JsonObject, McpCall, Task<McpResult>> Run);

/// <summary>A tool's answer, as text for the agent; an error the agent is to see and act on when <see cref="IsError"/>.</summary>
public sealed record McpResult(string Text, bool IsError = false)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static McpResult Json(JsonNode node, bool isError = false) => new(node.ToJsonString(Indented), isError);

    public static McpResult Error(string message) => new(message, IsError: true);
}

/// <summary>A call of a tool under way: whether it is to stop, and a way to tell the client how it goes, where the client asked.</summary>
public sealed class McpCall(CancellationToken cancellation, Func<string, Task>? progress = null)
{
    public CancellationToken Cancellation { get; } = cancellation;

    /// <summary>Tells the client how the call goes, in a few words; nothing where the client didn't ask.</summary>
    public Task ProgressAsync(string message) => progress?.Invoke(message) ?? Task.CompletedTask;
}

/// <summary>
/// An MCP server over stdio (CONTEXT.md, decision 58): JSON-RPC 2.0, one message to a line, in UTF-8. It serves tools alone,
/// no resources, prompts or sampling, and speaks the protocol's versions from 2024-11-05 on, which differ in nothing it uses.
/// Each call runs on its own, so a long one holds up no other; the client's notifications/cancelled stops one, which is
/// then never answered. Nothing but its messages goes to its output: the client reads every line of it.
/// </summary>
public sealed class McpServer(string name, string version, string instructions, IReadOnlyList<McpTool> tools)
{
    /// <summary>The protocol's versions it speaks, the newest first: it answers a client with the version the client asked for when it speaks it, else its newest.</summary>
    public static IReadOnlyList<string> Versions { get; } = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601, InvalidParams = -32602;

    /// <summary>Serves the client until its input ends, or <paramref name="stop"/>; then stops the calls under way, and waits for them.</summary>
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken stop)
    {
        var writing = new SemaphoreSlim(1, 1);
        // The calls under way, by their request's id as JSON, which a cancel names.
        var running = new ConcurrentDictionary<string, CancellationTokenSource>();
        var calls = new ConcurrentDictionary<Task, bool>();

        async Task SendAsync(JsonObject message)
        {
            message["jsonrpc"] = "2.0";
            var line = message.ToJsonString();
            await writing.WaitAsync(CancellationToken.None);
            try
            {
                await output.WriteAsync(line + "\n");
                await output.FlushAsync(CancellationToken.None);
            }
            finally { writing.Release(); }
        }
        Task AnswerAsync(JsonNode? id, JsonNode result) => SendAsync(new() { ["id"] = id?.DeepClone(), ["result"] = result });
        Task RefuseAsync(JsonNode? id, int code, string message) => SendAsync(new() { ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

        try
        {
            while (await input.ReadLineAsync(stop) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonNode? parsed;
                try { parsed = JsonNode.Parse(line); }
                catch (JsonException error)
                {
                    await RefuseAsync(null, ParseError, $"That isn't JSON: {error.Message}");
                    continue;
                }
                if (parsed is not JsonObject message)
                {
                    await RefuseAsync(null, InvalidRequest, "A message is a JSON object.");
                    continue;
                }
                var id = message["id"];
                var parameters = message["params"] as JsonObject;
                // A message with no method is the client's answer to a request of the server's, which sends none.
                if (message["method"] is not JsonValue methodValue || methodValue.GetValueKind() != JsonValueKind.String) continue;
                var method = methodValue.GetValue<string>();
                if (id is null)
                {
                    if (method == "notifications/cancelled" && parameters?["requestId"] is { } cancelled && running.TryGetValue(cancelled.ToJsonString(), out var call))
                    {
                        // A call that ended meanwhile let go of its cancellation.
                        try { call.Cancel(); }
                        catch (ObjectDisposedException) { }
                    }
                    continue;
                }
                switch (method)
                {
                    case "initialize":
                        var asked = parameters?["protocolVersion"] is JsonValue askedValue && askedValue.GetValueKind() == JsonValueKind.String ? askedValue.GetValue<string>() : null;
                        await AnswerAsync(id, new JsonObject
                        {
                            ["protocolVersion"] = asked is not null && Versions.Contains(asked) ? asked : Versions[0],
                            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                            ["serverInfo"] = new JsonObject { ["name"] = name, ["version"] = version },
                            ["instructions"] = instructions,
                        });
                        break;
                    case "ping":
                        await AnswerAsync(id, new JsonObject());
                        break;
                    case "tools/list":
                        await AnswerAsync(id, new JsonObject { ["tools"] = new JsonArray([.. tools.Select(tool => (JsonNode)new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = tool.InputSchema.DeepClone() })]) });
                        break;
                    case "tools/call":
                        var toolName = parameters?["name"] is JsonValue nameValue && nameValue.GetValueKind() == JsonValueKind.String ? nameValue.GetValue<string>() : null;
                        if (tools.FirstOrDefault(tool => tool.Name == toolName) is not { } found)
                        {
                            await RefuseAsync(id, InvalidParams, toolName is null ? "tools/call names no tool." : $"No such tool: {toolName}. The tools are {string.Join(", ", tools.Select(tool => tool.Name))}.");
                            break;
                        }
                        var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
                        var token = parameters?["_meta"]?["progressToken"]?.DeepClone();
                        var key = id.ToJsonString();
                        var stopping = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        running[key] = stopping;
                        var said = 0;
                        Func<string, Task>? progress = token is null ? null : words => SendAsync(new JsonObject { ["method"] = "notifications/progress", ["params"] = new JsonObject { ["progressToken"] = token.DeepClone(), ["progress"] = Interlocked.Increment(ref said), ["message"] = words } });
                        var answered = Task.Run(async () =>
                        {
                            try
                            {
                                McpResult result;
                                try { result = await found.Run((JsonObject)arguments.DeepClone(), new McpCall(stopping.Token, progress)); }
                                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                                catch (Exception error) { result = McpResult.Error(error.Message); }
                                await AnswerAsync(id, new JsonObject
                                {
                                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.Text }),
                                    ["isError"] = result.IsError,
                                });
                            }
                            finally
                            {
                                running.TryRemove(key, out _);
                                stopping.Dispose();
                            }
                        }, CancellationToken.None);
                        calls[answered] = true;
                        _ = answered.ContinueWith(done => calls.TryRemove(done, out _), TaskScheduler.Default);
                        break;
                    default:
                        await RefuseAsync(id, MethodNotFound, $"This server doesn't do {method}: it serves tools.");
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        foreach (var call in running.Values)
        {
            try { call.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        await Task.WhenAll(calls.Keys);
    }
}
