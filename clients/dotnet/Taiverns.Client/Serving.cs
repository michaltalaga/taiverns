#if NET
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client.Transfer;

namespace Taiverns.Client;

/// <summary>
/// The client's side of a job's direct transfer (DESIGN.md, "Files"). It follows the job, serving it, on the client's
/// connection to the pool until the job ends, and answers what the worker holding it asks through the server: a direct
/// connection, on which it hands over the job's input files and takes its loot into the loot folder; or, when no direct
/// path is made, the input files put in the pool's store. Meanwhile it copies the input files to the store, so that the job
/// outlives the client (<see cref="StoreCopies"/>).
/// </summary>
internal sealed class JobServer(Following following, Api api, StoreCopies copies, string jobId, IReadOnlyDictionary<string, FileSource> inputs, DirectoryInfo loot, DirectOptions options) : IFollower
{
    private readonly TaskCompletionSource<bool> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource sessions = new();
    private readonly List<Task> running = [];

    public bool Serve => true;

    /// <summary>Serves until the job ends or <paramref name="stop"/> is cancelled, following it on the client's connection, which opens again should it drop, and copies its input files to the pool's store meanwhile.</summary>
    public async Task ServeAsync(CancellationToken stop)
    {
        using (stop.Register(() => stopped.TrySetResult(true)))
        using (following.Follow(jobId, this))
        {
            _ = copies.CopyAllAsync(inputs, sessions.Token);
            await stopped.Task;
        }
        // The job has ended, so the loot is in place: what a session still waits for won't come.
        await sessions.CancelAsync();
        Task[] sessionsLeft;
        lock (running) sessionsLeft = [.. running];
        try { await Task.WhenAll(sessionsLeft); } catch (Exception) { }
        sessions.Dispose();
    }

    public void Told(string type, JsonObject message, string text)
    {
        switch (type)
        {
            // Ended, or the server won't let this key follow it: either way, nothing more to serve.
            case "end" or "error":
                stopped.TrySetResult(true);
                break;
            case "signal" when message["signal"] is JsonObject said && message["attempt"] is JsonValue attempt && attempt.TryGetValue<int>(out var number):
                // Its own copy, free of the message it came in.
                var copy = (JsonObject)said.DeepClone();
                lock (running)
                {
                    running.RemoveAll(task => task.IsCompleted);
                    running.Add(Task.Run(() => AnsweredAsync(number, copy, sessions.Token), CancellationToken.None));
                }
                break;
        }
    }

    /// <summary>The socket says nothing of why it was refused; the job itself does: no such job, or a key that may no longer serve it.</summary>
    public void ConnectFailed(Exception error) => _ = Task.Run(async () =>
    {
        try { await api.SendAsync<Job>(HttpMethod.Get, api.PoolPath($"/jobs/{Uri.EscapeDataString(jobId)}"), null, CancellationToken.None); }
        catch (TaivernsException) { stopped.TrySetResult(true); }
        catch (Exception refusal) when (refusal is HttpRequestException or IOException or ObjectDisposedException or OperationCanceledException) { }
    });

    private async Task AnsweredAsync(int attempt, JsonObject said, CancellationToken cancellation)
    {
        try
        {
            switch (Following.Text(said, "type"))
            {
                case "offer":
                    await ConnectAsync(attempt, Following.Text(said, "session"), said["description"], cancellation);
                    break;
                case "upload":
                    await UploadAsync(attempt, said["files"] as JsonArray, cancellation);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is DirectPathException or WebSocketException or IOException) { }
    }

    /// <summary>Answers the worker's offer, connects, and serves its requests until it closes the connection.</summary>
    private async Task ConnectAsync(int attempt, string? session, JsonNode? description, CancellationToken cancellation)
    {
        DirectAnswer answer;
        try
        {
            var offer = description.Deserialize<DirectDescription>(Wire.Json) ?? throw new JsonException("The offer has no description.");
            answer = await DirectConnection.AnswerAsync(offer, options, cancellation);
        }
        catch (Exception error) when (error is JsonException or DirectPathException or ArgumentException)
        {
            Signal(attempt, new JsonObject { ["type"] = "refused", ["session"] = session, ["message"] = error.Message });
            return;
        }
        await using (answer)
        {
            Signal(attempt, new JsonObject { ["type"] = "answer", ["session"] = session, ["description"] = JsonSerializer.SerializeToNode(answer.Description, Wire.Json) });
            await using var connection = await answer.ConnectAsync(cancellation);
            await connection.ServeAsync(Input, loot.FullName, cancellation);
        }
    }

    /// <summary>Puts the input files the worker asks for, the todos' input documents among them, in the pool's store, or waits for their copies on the way, and says whether they went.</summary>
    private async Task UploadAsync(int attempt, JsonArray? files, CancellationToken cancellation)
    {
        var asked = files?.Select(file => file is JsonValue value && value.TryGetValue<string>(out var sha256) ? sha256 : null).ToList() ?? [];
        try
        {
            foreach (var sha256 in asked)
            {
                if (sha256 is null || !inputs.TryGetValue(sha256, out var file)) throw new TaivernsException(System.Net.HttpStatusCode.NotFound, "notFound", $"{sha256} isn't one of the job's input files.");
                await copies.CopyAsync(sha256, file).WaitAsync(cancellation);
            }
        }
        catch (Exception error) when (error is TaivernsException or HttpRequestException or IOException)
        {
            if (!cancellation.IsCancellationRequested) Signal(attempt, new JsonObject { ["type"] = "notUploaded", ["message"] = error.Message });
            return;
        }
        if (!cancellation.IsCancellationRequested) Signal(attempt, new JsonObject { ["type"] = "uploaded", ["files"] = new JsonArray(asked.Select(sha256 => (JsonNode?)sha256).ToArray()) });
    }

    private DirectSource? Input(string sha256) => inputs.TryGetValue(sha256, out var file) ? new DirectSource(file.Size, file.Open) : null;

    private void Signal(int attempt, JsonObject said) => following.Signal(jobId, attempt, said);
}
#endif
