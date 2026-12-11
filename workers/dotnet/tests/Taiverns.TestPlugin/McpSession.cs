using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Taiverns.Worker.Mcp;

namespace Taiverns.Testing;

/// <summary>
/// An MCP server run in the test's process, talked to as a client talks to taiverns mcp: a message to a line in, and every
/// line it writes read back as a message, which fails the test if it isn't one.
/// </summary>
public sealed class McpSession : IAsyncDisposable
{
    private readonly Channel<string> toServer = Channel.CreateUnbounded<string>();
    private readonly Channel<JsonObject> fromServer = Channel.CreateUnbounded<JsonObject>();
    private readonly CancellationTokenSource stop = new();
    private int lastId;

    public McpSession(McpServer server) => Running = Task.Run(() => server.RunAsync(new Lines(toServer.Reader), new Messages(fromServer.Writer), stop.Token));

    /// <summary>The server, until its input ends.</summary>
    public Task Running { get; }

    public void Send(JsonObject message) => toServer.Writer.TryWrite(message.ToJsonString());

    public void SendLine(string line) => toServer.Writer.TryWrite(line);

    /// <summary>Ends the server's input, as a client that goes does.</summary>
    public void EndInput() => toServer.Writer.TryComplete();

    /// <summary>A request of the method, with the next id, to send.</summary>
    public JsonObject Request(string method, JsonObject? parameters = null) => new() { ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref lastId), ["method"] = method, ["params"] = parameters };

    /// <summary>The next message the server writes.</summary>
    public async Task<JsonObject> NextAsync(CancellationToken cancellation) => await fromServer.Reader.ReadAsync(cancellation);

    /// <summary>Whether the server has written a message not yet read.</summary>
    public bool HasMore => fromServer.Reader.TryPeek(out _);

    /// <summary>Sends a request, and reads the answer to it, with the notifications that came before it.</summary>
    public async Task<(JsonObject Answer, List<JsonObject> Before)> AskAsync(string method, JsonObject? parameters, CancellationToken cancellation)
    {
        var request = Request(method, parameters);
        Send(request);
        var before = new List<JsonObject>();
        while (true)
        {
            var message = await NextAsync(cancellation);
            if (message["id"] is { } id && id.ToJsonString() == request["id"]!.ToJsonString()) return (message, before);
            before.Add(message);
        }
    }

    /// <summary>Calls a tool, and reads its answer's text, whether it is an error, and the progress told on the way.</summary>
    public async Task<(string Text, bool IsError, List<JsonObject> Progress)> CallAsync(string tool, JsonObject arguments, CancellationToken cancellation, JsonNode? progressToken = null)
    {
        var parameters = new JsonObject { ["name"] = tool, ["arguments"] = arguments.DeepClone() };
        if (progressToken is not null) parameters["_meta"] = new JsonObject { ["progressToken"] = progressToken.DeepClone() };
        var (answer, before) = await AskAsync("tools/call", parameters, cancellation);
        var result = answer["result"] ?? throw new InvalidOperationException($"{tool} was refused: {answer["error"]?.ToJsonString()}");
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]?.GetValue<bool>() ?? false, before);
    }

    /// <summary>Calls a tool that answers with JSON, and reads it, with whether it is an error.</summary>
    public async Task<(JsonNode Json, bool IsError)> CallJsonAsync(string tool, JsonObject arguments, CancellationToken cancellation)
    {
        var (text, isError, _) = await CallAsync(tool, arguments, cancellation);
        try { return (JsonNode.Parse(text) ?? throw new InvalidOperationException("null"), isError); }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException) { throw new InvalidOperationException($"{tool} answered with no JSON{(isError ? ", as an error" : "")}: {text}", error); }
    }

    public async ValueTask DisposeAsync()
    {
        EndInput();
        if (await Task.WhenAny(Running, Task.Delay(TimeSpan.FromSeconds(10))) != Running) stop.Cancel();
        try { await Running; }
        catch (OperationCanceledException) { }
        stop.Dispose();
    }

    /// <summary>The server's input: the lines sent, until it ends.</summary>
    private sealed class Lines(ChannelReader<string> lines) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            try { return await lines.ReadAsync(cancellationToken); }
            catch (ChannelClosedException) { return null; }
        }
    }

    /// <summary>The server's output, read a line at a time, each line a message.</summary>
    private sealed class Messages(ChannelWriter<JsonObject> messages) : TextWriter
    {
        private readonly StringBuilder line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (line)
            {
                if (value != '\n')
                {
                    line.Append(value);
                    return;
                }
                var text = line.ToString();
                line.Clear();
                messages.TryWrite(JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException($"The server wrote a line that isn't a message: {text}"));
            }
        }

        public override Task WriteAsync(string? value)
        {
            foreach (var character in value ?? "") Write(character);
            return Task.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
