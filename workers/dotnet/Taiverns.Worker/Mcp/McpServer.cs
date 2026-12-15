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

/// <summary>One client's calls under way, by their request's id as JSON, which its notifications/cancelled names.</summary>
public sealed class McpConnection
{
    internal ConcurrentDictionary<string, CancellationTokenSource> Running { get; } = new();

    /// <summary>Stops the call the request's id names, if it is under way.</summary>
    internal void Cancel(string key)
    {
        if (!Running.TryGetValue(key, out var call)) return;
        // A call that ended meanwhile let go of its cancellation.
        try { call.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Stops every call under way.</summary>
    public void CancelAll()
    {
        foreach (var key in Running.Keys) Cancel(key);
    }
}

/// <summary>
/// An MCP server (CONTEXT.md, decision 58): JSON-RPC 2.0, over stdio, one message to a line in UTF-8 (<see cref="RunAsync"/>),
/// or over HTTP, each message a request of its own (<see cref="McpHttpServer"/>). It serves tools alone, no resources, prompts
/// or sampling, and speaks the protocol's versions from 2024-11-05 on, which differ in nothing it uses. Each call runs on its
/// own, so a long one holds up no other; the client's notifications/cancelled stops one, which is then never answered.
/// </summary>
public sealed class McpServer(string name, string version, string instructions, IReadOnlyList<McpTool> tools)
{
    /// <summary>The protocol's versions it speaks, the newest first: it answers a client with the version the client asked for when it speaks it, else its newest.</summary>
    public static IReadOnlyList<string> Versions { get; } = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601, InvalidParams = -32602;

    /// <summary>The answer to a message that isn't JSON.</summary>
    public static JsonObject NotJson(JsonException error) => Refusal(null, ParseError, $"That isn't JSON: {error.Message}");

    /// <summary>
    /// Serves the client until its input ends, or <paramref name="stop"/>; then stops the calls under way, and waits for them.
    /// Nothing but its messages goes to its output: the client reads every line of it.
    /// </summary>
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken stop)
    {
        var writing = new SemaphoreSlim(1, 1);
        var connection = new McpConnection();
        var answering = new ConcurrentDictionary<Task, bool>();

        async Task SendAsync(JsonObject message)
        {
            var line = message.ToJsonString();
            await writing.WaitAsync(CancellationToken.None);
            try
            {
                await output.WriteAsync(line + "\n");
                await output.FlushAsync(CancellationToken.None);
            }
            finally { writing.Release(); }
        }
        async Task SendWhenAnsweredAsync(Task<JsonObject?> answer)
        {
            if (await answer is { } message) await SendAsync(message);
        }

        try
        {
            while (await input.ReadLineAsync(stop) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonNode? message;
                try { message = JsonNode.Parse(line); }
                catch (JsonException error)
                {
                    await SendAsync(NotJson(error));
                    continue;
                }
                var answer = HandleAsync(message, connection, SendAsync, stop);
                // What is answered at once is answered in order; a call, when it ends.
                if (answer.IsCompleted)
                {
                    await SendWhenAnsweredAsync(answer);
                    continue;
                }
                var sent = SendWhenAnsweredAsync(answer);
                answering[sent] = true;
                _ = sent.ContinueWith(done => answering.TryRemove(done, out _), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        connection.CancelAll();
        await Task.WhenAll(answering.Keys);
    }

    /// <summary>
    /// The answer to one of the client's messages: to a request, its answer, once it has one; to a notification, or to a call
    /// cancelled, none. A call is under way, and can be cancelled, as soon as this returns. <paramref name="notify"/> sends the
    /// client what it is told on the way, such as a call's progress.
    /// </summary>
    public Task<JsonObject?> HandleAsync(JsonNode? parsed, McpConnection connection, Func<JsonObject, Task> notify, CancellationToken stop)
    {
        if (parsed is not JsonObject message) return Answered(Refusal(null, InvalidRequest, "A message is a JSON object."));
        var id = message["id"];
        var parameters = message["params"] as JsonObject;
        // A message with no method is the client's answer to a request of the server's, which sends none.
        if (message["method"] is not JsonValue methodValue || methodValue.GetValueKind() != JsonValueKind.String) return Answered(null);
        var method = methodValue.GetValue<string>();
        if (id is null)
        {
            if (method == "notifications/cancelled" && parameters?["requestId"] is { } cancelled) connection.Cancel(cancelled.ToJsonString());
            return Answered(null);
        }
        switch (method)
        {
            case "initialize":
                var asked = parameters?["protocolVersion"] is JsonValue askedValue && askedValue.GetValueKind() == JsonValueKind.String ? askedValue.GetValue<string>() : null;
                return Answered(Answer(id, new JsonObject
                {
                    ["protocolVersion"] = asked is not null && Versions.Contains(asked) ? asked : Versions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = name, ["version"] = version },
                    ["instructions"] = instructions,
                }));
            case "ping":
                return Answered(Answer(id, new JsonObject()));
            case "tools/list":
                return Answered(Answer(id, new JsonObject { ["tools"] = new JsonArray([.. tools.Select(tool => (JsonNode)Describe(tool))]) }));
            case "tools/call":
                var toolName = parameters?["name"] is JsonValue nameValue && nameValue.GetValueKind() == JsonValueKind.String ? nameValue.GetValue<string>() : null;
                if (tools.FirstOrDefault(tool => tool.Name == toolName) is not { } found) return Answered(Refusal(id, InvalidParams, toolName is null ? "tools/call names no tool." : $"No such tool: {toolName}. The tools are {string.Join(", ", tools.Select(tool => tool.Name))}."));
                return CallAsync(id, found, parameters, connection, notify, stop);
            default:
                return Answered(Refusal(id, MethodNotFound, $"This server doesn't do {method}: it serves tools."));
        }
    }

    /// <summary>A tool as tools/list gives it: its name, what it does, and the schema of its arguments.</summary>
    public static JsonObject Describe(McpTool tool) => new() { ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = tool.InputSchema.DeepClone() };

    /// <summary>Whether a message is a request that may take long to answer: a tool's call.</summary>
    public static bool IsCall(JsonNode? message) => message is JsonObject fields && fields["id"] is not null && fields["method"] is JsonValue method && method.GetValueKind() == JsonValueKind.String && method.GetValue<string>() == "tools/call";

    /// <summary>Whether a message is the request that starts a session.</summary>
    public static bool IsInitialize(JsonNode? message) => message is JsonObject fields && fields["method"] is JsonValue method && method.GetValueKind() == JsonValueKind.String && method.GetValue<string>() == "initialize";

    private static Task<JsonObject?> CallAsync(JsonNode id, McpTool tool, JsonObject? parameters, McpConnection connection, Func<JsonObject, Task> notify, CancellationToken stop)
    {
        var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
        var token = parameters?["_meta"]?["progressToken"]?.DeepClone();
        var key = id.ToJsonString();
        var stopping = CancellationTokenSource.CreateLinkedTokenSource(stop);
        connection.Running[key] = stopping;
        var said = 0;
        Func<string, Task>? progress = token is null ? null : words => notify(Message(new JsonObject { ["method"] = "notifications/progress", ["params"] = new JsonObject { ["progressToken"] = token.DeepClone(), ["progress"] = Interlocked.Increment(ref said), ["message"] = words } }));
        return Task.Run(async () =>
        {
            try
            {
                McpResult result;
                try { result = await tool.Run((JsonObject)arguments.DeepClone(), new McpCall(stopping.Token, progress)); }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return null; }
                catch (Exception error) { result = McpResult.Error(error.Message); }
                return Answer(id, new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.Text }),
                    ["isError"] = result.IsError,
                });
            }
            finally
            {
                connection.Running.TryRemove(key, out _);
                stopping.Dispose();
            }
        }, CancellationToken.None);
    }

    private static Task<JsonObject?> Answered(JsonObject? answer) => Task.FromResult(answer);

    private static JsonObject Message(JsonObject message)
    {
        message["jsonrpc"] = "2.0";
        return message;
    }

    private static JsonObject Answer(JsonNode? id, JsonNode result) => Message(new() { ["id"] = id?.DeepClone(), ["result"] = result });

    private static JsonObject Refusal(JsonNode? id, int code, string message) => Message(new() { ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });
}
