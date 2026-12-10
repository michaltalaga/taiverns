#if NET
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client.Transfer;

namespace Taiverns.Client;

/// <summary>
/// The client's side of a job's direct transfer (DESIGN.md, "Files"). It follows the job with <c>?serve=1</c> until the job
/// ends, and answers what the worker holding it asks through the server: a direct connection, on which it hands over the
/// job's input files and takes its loot into the loot folder; or, when no direct path is made, the input files put in the
/// pool's store.
/// </summary>
internal sealed class JobServer(Api api, string jobId, IReadOnlyDictionary<string, FileSource> inputs, DirectoryInfo loot, DirectOptions options)
{
    private readonly SemaphoreSlim sending = new(1, 1);

    /// <summary>Serves until the job ends or <paramref name="stop"/> is cancelled; a dropped connection is opened again.</summary>
    public async Task ServeAsync(CancellationToken stop)
    {
        var path = api.PoolPath($"/jobs/{Uri.EscapeDataString(jobId)}/events?serve=1");
        using var sessions = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var running = new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var socket = await api.ConnectAsync(path, stop);
                    // Stopped, it closes the socket rather than drop it, so that the server knows at once that it no longer serves.
                    using var closing = stop.Register(() => _ = CloseAsync(socket));
                    while (await socket.ReceiveTextAsync(CancellationToken.None) is { } text)
                    {
                        var message = JsonNode.Parse(text);
                        switch (Text(message, "type"))
                        {
                            case "end":
                                return;
                            case "signal" when message!["signal"] is JsonObject said && message["attempt"] is JsonValue attempt && attempt.TryGetValue<int>(out var number):
                                running.RemoveAll(task => task.IsCompleted);
                                running.Add(Task.Run(() => AnsweredAsync(socket, number, said, sessions.Token), CancellationToken.None));
                                break;
                        }
                    }
                }
                // The server refused: there is nothing this key may serve.
                catch (TaivernsException) { return; }
                catch (Exception error) when (error is WebSocketException or HttpRequestException or IOException or JsonException && !stop.IsCancellationRequested) { }
                // The connection dropped before the job's end: it opens again, and its first event is the end if the job has ended meanwhile.
                if (stop.IsCancellationRequested) return;
                await Task.Delay(TimeSpan.FromSeconds(1), stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            // The job has ended, so the loot is in place: what a session still waits for won't come.
            await sessions.CancelAsync();
            try { await Task.WhenAll(running); } catch (Exception) { }
        }
    }

    private async Task AnsweredAsync(ClientWebSocket socket, int attempt, JsonObject said, CancellationToken cancellation)
    {
        try
        {
            switch (Text(said, "type"))
            {
                case "offer":
                    await ConnectAsync(socket, attempt, Text(said, "session"), said["description"], cancellation);
                    break;
                case "upload":
                    await UploadAsync(socket, attempt, said["files"] as JsonArray, cancellation);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is DirectPathException or WebSocketException or IOException) { }
    }

    /// <summary>Answers the worker's offer, connects, and serves its requests until it closes the connection.</summary>
    private async Task ConnectAsync(ClientWebSocket socket, int attempt, string? session, JsonNode? description, CancellationToken cancellation)
    {
        DirectAnswer answer;
        try
        {
            var offer = description.Deserialize<DirectDescription>(Wire.Json) ?? throw new JsonException("The offer has no description.");
            answer = await DirectConnection.AnswerAsync(offer, options, cancellation);
        }
        catch (Exception error) when (error is JsonException or DirectPathException or ArgumentException)
        {
            await SignalAsync(socket, attempt, new JsonObject { ["type"] = "refused", ["session"] = session, ["message"] = error.Message }, cancellation);
            return;
        }
        await using (answer)
        {
            await SignalAsync(socket, attempt, new JsonObject { ["type"] = "answer", ["session"] = session, ["description"] = JsonSerializer.SerializeToNode(answer.Description, Wire.Json) }, cancellation);
            await using var connection = await answer.ConnectAsync(cancellation);
            await connection.ServeAsync(Input, loot.FullName, cancellation);
        }
    }

    /// <summary>Puts the input files the worker asks for, the todos' input documents among them, in the pool's store, and says whether they went.</summary>
    private async Task UploadAsync(ClientWebSocket socket, int attempt, JsonArray? files, CancellationToken cancellation)
    {
        var asked = files?.Select(file => file is JsonValue value && value.TryGetValue<string>(out var sha256) ? sha256 : null).ToList() ?? [];
        try
        {
            foreach (var sha256 in asked)
            {
                if (sha256 is null || !inputs.TryGetValue(sha256, out var file)) throw new TaivernsException(System.Net.HttpStatusCode.NotFound, "notFound", $"{sha256} isn't one of the job's input files.");
                await api.UploadAsync(file, sha256, cancellation);
            }
        }
        catch (Exception error) when (error is TaivernsException or HttpRequestException or IOException)
        {
            await SignalAsync(socket, attempt, new JsonObject { ["type"] = "notUploaded", ["message"] = error.Message }, cancellation);
            return;
        }
        await SignalAsync(socket, attempt, new JsonObject { ["type"] = "uploaded", ["files"] = new JsonArray(asked.Select(sha256 => (JsonNode?)sha256).ToArray()) }, cancellation);
    }

    /// <summary>Closes the socket, or drops it if the server doesn't answer the close soon.</summary>
    private static async Task CloseAsync(ClientWebSocket socket)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "The client stopped serving the job.", limit.Token);
            await Task.Delay(TimeSpan.FromSeconds(2));
            socket.Abort();
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private DirectSource? Input(string sha256) => inputs.TryGetValue(sha256, out var file) ? new DirectSource(file.Size, file.Open) : null;

    private async Task SignalAsync(ClientWebSocket socket, int attempt, JsonObject said, CancellationToken cancellation)
    {
        var message = new JsonObject { ["type"] = "signal", ["jobId"] = jobId, ["attempt"] = attempt, ["signal"] = said };
        await sending.WaitAsync(cancellation);
        try { await socket.SendTextAsync(message.ToJsonString(), cancellation); }
        finally { sending.Release(); }
    }

    private static string? Text(JsonNode? node, string name) => node is JsonObject fields && fields[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
#endif
