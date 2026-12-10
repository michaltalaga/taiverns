using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taiverns.Client;

/// <summary>One that follows a job: <see cref="TaivernsClient.EventsAsync"/>, or the client serving the job's files.</summary>
internal interface IFollower
{
    /// <summary>Whether it serves the job's files, and so takes the worker's signals for it.</summary>
    bool Serve { get; }

    /// <summary>
    /// What the server sent of the job: its <c>state</c>, <c>progress</c> or <c>end</c>, a worker's <c>signal</c>, or an
    /// <c>error</c>, its refusal to follow the job, after which nothing more comes. <paramref name="text"/> is the message
    /// as it came.
    /// </summary>
    void Told(string type, JsonObject message, string text);

    /// <summary>The connection couldn't be opened. The client tries again after a while, unless no one follows anything by then.</summary>
    void ConnectFailed(Exception error);
}

/// <summary>
/// One WebSocket to the pool for all the jobs a client follows (CONTEXT.md, decision 18): <c>GET /pools/{pool}/events</c>.
/// It opens when the client first follows a job, says which jobs it follows, serving the files of some, and hands each
/// event to the job's followers. Should it drop, it opens again and says so again, and the server answers each job with
/// its state then. It closes once the client follows nothing. It mirrors @taiverns/client's Following.
/// </summary>
internal sealed class Following(Api api)
{
    /// <summary>How long the client waits before it opens its connection again, when it dropped or couldn't be opened.</summary>
    public static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);

    /// <summary>The most jobs one message follows: the server's own limit.</summary>
    public const int MaxFollowedAtOnce = 500;

    private readonly object gate = new();
    /// <summary>The followers of each job, in the order they came.</summary>
    private readonly Dictionary<string, List<IFollower>> followers = [];
    private Connection? connection;
    private CancellationTokenSource? stopping;

    /// <summary>Follows the job for the follower, until the result is disposed. The connection's answer to it is the job's state now.</summary>
    public IDisposable Follow(string jobId, IFollower follower)
    {
        lock (gate)
        {
            if (!followers.TryGetValue(jobId, out var list)) followers[jobId] = list = [];
            list.Add(follower);
            connection?.Send(FollowMessage([jobId], Serves(list)));
            Start();
        }
        return new Leaving(() => Leave(jobId, follower));
    }

    /// <summary>Sends one of the worker's signals on, to the worker holding the attempt. Dropped while the connection is down: the worker hears the client is away.</summary>
    public void Signal(string jobId, int attempt, JsonObject signal)
    {
        var message = new JsonObject { ["type"] = "signal", ["jobId"] = jobId, ["attempt"] = attempt, ["signal"] = signal };
        lock (gate) connection?.Send(message.ToJsonString());
    }

    private void Leave(string jobId, IFollower follower)
    {
        lock (gate)
        {
            if (!followers.TryGetValue(jobId, out var list) || !list.Remove(follower)) return;
            if (list.Count == 0)
            {
                followers.Remove(jobId);
                if (followers.Count == 0) stopping?.Cancel();
                else connection?.Send(new JsonObject { ["type"] = "unfollow", ["jobs"] = new JsonArray((JsonNode?)jobId) }.ToJsonString());
            }
            else if (follower.Serve && !Serves(list)) connection?.Send(FollowMessage([jobId], false));
        }
    }

    /// <summary>Opens the connection unless it is open, or opening. Called under the gate.</summary>
    private void Start()
    {
        if (stopping is not null) return;
        var stop = new CancellationTokenSource();
        stopping = stop;
        _ = Task.Run(async () =>
        {
            try { await RunAsync(stop.Token); }
            finally
            {
                lock (gate)
                {
                    stopping = null;
                    // Followed again while it was closing: it opens again.
                    if (followers.Count > 0) Start();
                }
                stop.Dispose();
            }
        }, CancellationToken.None);
    }

    private async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            ClientWebSocket socket;
            try { socket = await api.ConnectAsync(api.PoolPath("/events"), stop); }
            catch (Exception error)
            {
                if (stop.IsCancellationRequested) return;
                foreach (var follower in Everyone()) follower.ConnectFailed(error);
                if (!await WaitedAsync(stop)) return;
                continue;
            }
            using (socket)
            {
                lock (gate)
                {
                    connection = new Connection(socket);
                    FollowAll(connection);
                }
                // Stopped, it closes the socket rather than drop it, so that the server knows at once that it no longer follows anything.
                using var closing = stop.Register(() => _ = CloseAsync(socket));
                try
                {
                    while (await socket.ReceiveTextAsync(CancellationToken.None) is { } text) Dispatch(text);
                }
                catch (Exception error) when (error is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException) { }
                finally
                {
                    lock (gate) connection = null;
                }
            }
            if (!await WaitedAsync(stop)) return;
        }
    }

    /// <summary>Waits before opening the connection again; false when it is stopped, or no one follows anything any more.</summary>
    private async Task<bool> WaitedAsync(CancellationToken stop)
    {
        lock (gate) if (followers.Count == 0) return false;
        try { await Task.Delay(ReconnectDelay, stop); }
        catch (OperationCanceledException) { return false; }
        lock (gate) return followers.Count > 0;
    }

    /// <summary>Says every job it follows on a new connection, those it serves apart, in messages of at most <see cref="MaxFollowedAtOnce"/>. Called under the gate.</summary>
    private void FollowAll(Connection opened)
    {
        foreach (var serve in new[] { true, false })
        {
            var jobs = followers.Where(pair => Serves(pair.Value) == serve).Select(pair => pair.Key).ToList();
            for (var start = 0; start < jobs.Count; start += MaxFollowedAtOnce) opened.Send(FollowMessage(jobs.Skip(start).Take(MaxFollowedAtOnce), serve));
        }
    }

    private void Dispatch(string text)
    {
        JsonObject? message;
        try { message = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return; }
        var type = Text(message, "type");
        var jobId = type is "state" or "end" ? Text(message?["job"], "id") : Text(message, "jobId");
        if (message is null || type is null || jobId is null) return;
        List<IFollower> told;
        lock (gate)
        {
            if (!followers.TryGetValue(jobId, out var list)) return;
            told = [.. list];
            // After the end, or a refusal, the server no longer sends the job's events, so it is followed no more.
            if (type is "end" or "error")
            {
                followers.Remove(jobId);
                if (followers.Count == 0) stopping?.Cancel();
            }
        }
        foreach (var follower in told) follower.Told(type, message, text);
    }

    private List<IFollower> Everyone()
    {
        lock (gate) return [.. followers.Values.SelectMany(list => list)];
    }

    private static bool Serves(List<IFollower> list) => list.Any(follower => follower.Serve);

    private static string FollowMessage(IEnumerable<string> jobs, bool serve) => new JsonObject { ["type"] = "follow", ["jobs"] = new JsonArray([.. jobs.Select(job => (JsonNode?)job)]), ["serve"] = serve }.ToJsonString();

    /// <summary>Closes the socket, or drops it if the server doesn't answer the close soon.</summary>
    private static async Task CloseAsync(ClientWebSocket socket)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "The client follows nothing more.", limit.Token);
            await Task.Delay(TimeSpan.FromSeconds(2));
            socket.Abort();
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    internal static string? Text(JsonNode? node, string name) => node is JsonObject fields && fields[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>A socket and what is to go out on it, one message after another, in the order given.</summary>
    private sealed class Connection(ClientWebSocket socket)
    {
        private readonly Queue<string> outgoing = new();
        private bool sending;

        public void Send(string text)
        {
            lock (outgoing)
            {
                outgoing.Enqueue(text);
                if (sending) return;
                sending = true;
            }
            _ = Task.Run(SendAllAsync, CancellationToken.None);
        }

        private async Task SendAllAsync()
        {
            while (true)
            {
                string text;
                lock (outgoing)
                {
                    if (outgoing.Count == 0)
                    {
                        sending = false;
                        return;
                    }
                    text = outgoing.Dequeue();
                }
                try { await socket.SendTextAsync(text, CancellationToken.None); }
                catch (Exception error) when (error is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // The socket closed meanwhile; the next one says it all again.
                    lock (outgoing)
                    {
                        outgoing.Clear();
                        sending = false;
                    }
                    return;
                }
            }
        }
    }

    private sealed class Leaving(Action leave) : IDisposable
    {
        private int left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref left, 1) == 0) leave();
        }
    }
}

/// <summary>What a follower was told, taken in order.</summary>
internal sealed class Told<T>
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<T> told = new();
    private readonly SemaphoreSlim count = new(0);

    public void Push(T value)
    {
        told.Enqueue(value);
        count.Release();
    }

    public async Task<T> NextAsync(CancellationToken cancellation)
    {
        await count.WaitAsync(cancellation);
        told.TryDequeue(out var value);
        return value!;
    }
}
