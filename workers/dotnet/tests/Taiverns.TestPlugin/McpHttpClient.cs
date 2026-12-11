using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Taiverns.Worker.Mcp;

namespace Taiverns.Testing;

/// <summary>
/// A client of taiverns mcp over HTTP, as an agent's session talks to it: each message posted with the token, in the session
/// that initialize starts, and the answer read from the response's JSON or from its events, every one of which must be a
/// message.
/// </summary>
public sealed class McpHttpClient(Uri url, string token) : IDisposable
{
    private readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private int lastId;

    public Uri Url { get; } = url;

    /// <summary>The session initialize started; none before.</summary>
    public string? Session { get; private set; }

    /// <summary>A request of the method, with the next id, to send.</summary>
    public JsonObject Request(string method, JsonObject? parameters = null) => new() { ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref lastId), ["method"] = method, ["params"] = parameters };

    /// <summary>A post of the message, with the token and the session, that takes the answer as events, or as JSON alone.</summary>
    public HttpRequestMessage Post(JsonObject message, bool events = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (events) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (Session is not null) request.Headers.Add(McpHttpServer.SessionHeader, Session);
        return request;
    }

    /// <summary>Sends a request, and is answered as soon as its headers come: its events may come for a long while after.</summary>
    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);

    /// <summary>Starts a session, as a client does: initialize, then notifications/initialized.</summary>
    public async Task<JsonObject> InitializeAsync(CancellationToken cancellation)
    {
        using var response = await SendAsync(Post(Request("initialize", new JsonObject { ["protocolVersion"] = McpServer.Versions[0], ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "a test", ["version"] = "1" } })), cancellation);
        response.EnsureSuccessStatusCode();
        Session = response.Headers.GetValues(McpHttpServer.SessionHeader).Single();
        var answer = (await MessagesAsync(response, cancellation)).Single();
        using var initialized = await SendAsync(Post(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }), cancellation);
        initialized.EnsureSuccessStatusCode();
        return answer;
    }

    /// <summary>Sends a request, and reads the answer to it, with the messages that came before it.</summary>
    public async Task<(JsonObject Answer, List<JsonObject> Before)> AskAsync(string method, JsonObject? parameters, CancellationToken cancellation)
    {
        var request = Request(method, parameters);
        using var response = await SendAsync(Post(request), cancellation);
        response.EnsureSuccessStatusCode();
        var messages = await MessagesAsync(response, cancellation);
        var answer = messages.Single(message => message["id"]?.ToJsonString() == request["id"]!.ToJsonString());
        return (answer, messages.TakeWhile(message => message != answer).ToList());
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

    /// <summary>The messages of a response, until it ends: its events, each a message, or its JSON, one message.</summary>
    public static async Task<List<JsonObject>> MessagesAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") return [JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellation)) as JsonObject ?? throw new InvalidDataException("The answer isn't a message.")];
        var messages = new List<JsonObject>();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation));
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(cancellation) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal)) data.Append(line["data:".Length..].TrimStart());
            else if (line.Length == 0 && data.Length > 0)
            {
                messages.Add(JsonNode.Parse(data.ToString()) as JsonObject ?? throw new InvalidDataException($"An event that isn't a message: {data}"));
                data.Clear();
            }
        }
        return messages;
    }

    public void Dispose() => http.Dispose();
}
