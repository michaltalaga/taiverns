using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Keryx.Sctp;

namespace Taiverns.Client.Transfer;

/// <summary>
/// A direct connection between a worker and a client, and the file protocol on its channel: strictly one request at a time,
/// the worker asking and the client answering, files named by their sha256. The worker gets a job's input files from the
/// client, and puts its loot there; a file arrives in a temporary file beside its place, and takes its name only once its
/// size and sha256 are checked. Bytes go in binary messages of at most <see cref="MaxChunk"/> bytes.
/// </summary>
internal sealed class DirectConnection : IAsyncDisposable
{
    /// <summary>The path when both ends of ICE's pair are host candidates.</summary>
    public const string LocalPath = "local";

    public const string InternetPath = "internet";

    /// <summary>The most bytes a binary message carries.</summary>
    public const int MaxChunk = 16 * 1024;

    /// <summary>How many sent bytes may wait for the other side's acknowledgement before the sender waits too.</summary>
    private const long MaxBuffered = 1 << 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly DirectLink link;
    private readonly DataChannel channel;
    private readonly SemaphoreSlim turn = new(1, 1);

    internal DirectConnection(DirectLink link, DataChannel channel, string path)
    {
        this.link = link;
        this.channel = channel;
        Path = path;
    }

    /// <summary><see cref="LocalPath"/> or <see cref="InternetPath"/>.</summary>
    public string Path { get; }

    /// <summary>
    /// The worker's side: it gathers, and describes itself for the client. What fails here or at the connect, or times out, is a
    /// <see cref="DirectPathException"/>: no direct path.
    /// </summary>
    public static async Task<DirectOffer> OfferAsync(DirectOptions options, CancellationToken cancellation)
    {
        var (link, description) = await DirectLink.OfferAsync(options, cancellation);
        return new DirectOffer(link, description);
    }

    /// <summary>The client's side: it answers the worker's offer. What fails here or at the connect is a <see cref="DirectPathException"/>.</summary>
    public static async Task<DirectAnswer> AnswerAsync(DirectDescription offer, DirectOptions options, CancellationToken cancellation)
    {
        var (link, description) = await DirectLink.AnswerAsync(offer, options, cancellation);
        return new DirectAnswer(link, description);
    }

    /// <summary>
    /// The worker gets the file <paramref name="sha256"/> from the client, to <paramref name="destination"/>. A
    /// <see cref="DirectRefusedException"/> when the client has none such, an <see cref="InvalidDataException"/> when the bytes
    /// that came don't have that sha256; either way, nothing is left behind.
    /// </summary>
    public Task GetAsync(string sha256, string destination, CancellationToken cancellation)
    {
        RequireSha256(sha256);
        var target = System.IO.Path.GetFullPath(destination);
        return RequestAsync(async () =>
        {
            var partial = $"{target}.{Guid.NewGuid():N}.partial";
            try
            {
                FileStream file;
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                    file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, MaxChunk, useAsync: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return error;
                }
                (string Sha256, Exception? WriteError) arrived;
                await using (file)
                {
                    Send(new Message(Get: sha256));
                    var answer = await ReceiveTextAsync(cancellation);
                    if (answer.Error is { } refusal) return new DirectRefusedException(refusal);
                    if (answer.Size is not >= 0) throw OutOfStep("an answer to a get with neither a size nor an error");
                    arrived = await ReceiveBytesAsync(file, answer.Size.Value, cancellation);
                }
                if (arrived.WriteError is { } failed) return failed;
                if (arrived.Sha256 != sha256) return new InvalidDataException($"The file {sha256} arrived with the sha256 {arrived.Sha256}.");
                File.Move(partial, target, overwrite: true);
                return null;
            }
            finally
            {
                Delete(partial);
            }
        }, cancellation);
    }

    /// <summary>
    /// The worker puts the file at <paramref name="source"/> in the client's loot folder, as <paramref name="sha256"/>: done once
    /// the client has checked it. A <see cref="DirectRefusedException"/> when the client refuses it.
    /// </summary>
    public Task PutAsync(string sha256, long size, string source, CancellationToken cancellation)
    {
        RequireSha256(sha256);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        return RequestAsync(async () =>
        {
            FileStream file;
            try
            {
                file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, MaxChunk, useAsync: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return error;
            }
            await using (file)
            {
                if (file.Length != size) return new InvalidDataException($"The file {source} has {file.Length} bytes, not {size}.");
                Send(new Message(Put: sha256, Size: size));
                // All of it at once, without waiting for an answer: the client reads it to the end whatever it makes of it.
                await SendBytesAsync(file, size, cancellation);
            }
            var answer = await ReceiveTextAsync(cancellation);
            if (answer.Error is { } refusal) return new DirectRefusedException(refusal);
            if (answer.Ok != true) throw OutOfStep("an answer to a put that is neither ok nor an error");
            return null;
        }, cancellation);
    }

    /// <summary>
    /// The client serves the worker's requests until the connection ends: <paramref name="inputs"/> says which file a sha256 is
    /// for this job (null when none), and the loot goes in <paramref name="lootFolder"/>, by sha256. A file already there is kept.
    /// </summary>
    public async Task ServeAsync(Func<string, DirectSource?> inputs, string lootFolder, CancellationToken cancellation)
    {
        Directory.CreateDirectory(lootFolder);
        while (true)
        {
            DirectMessage request;
            try
            {
                request = await link.Inbox.ReadAsync(cancellation);
            }
            catch (ChannelClosedException closed)
            {
                // Closed, by either side: the serving is over. Broken: that is this serving's error.
                if (closed.InnerException is { } broke) throw new DirectPathException("The direct connection broke off.", broke);
                return;
            }
            try
            {
                var message = request.Binary ? throw OutOfStep("bytes where a request was due") : Parse(request.Payload);
                if (message.Get is { } get) await ServeGetAsync(get, inputs, cancellation);
                else if (message is { Put: { } put, Size: >= 0 }) await ServePutAsync(put, message.Size.Value, lootFolder, cancellation);
                else throw OutOfStep("a request that is neither a get nor a put");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                link.Abort();
                throw;
            }
        }
    }

    public ValueTask DisposeAsync() => link.DisposeAsync();

    private async Task ServeGetAsync(string sha256, Func<string, DirectSource?> inputs, CancellationToken cancellation)
    {
        if ((IsSha256(sha256) ? inputs(sha256) : null) is not { } source)
        {
            Send(new Message(Error: $"There is no file {sha256} for this job."));
            return;
        }
        Stream stream;
        try
        {
            stream = source.Open();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Send(new Message(Error: $"The file {sha256} can't be read: {error.Message}"));
            return;
        }
        await using (stream)
        {
            Send(new Message(Size: source.Size));
            await SendBytesAsync(stream, source.Size, cancellation);
        }
    }

    private async Task ServePutAsync(string sha256, long size, string lootFolder, CancellationToken cancellation)
    {
        // A name that isn't a sha256 is no file name either: its bytes are read to the end all the same, then the put refused.
        var named = IsSha256(sha256);
        var partial = System.IO.Path.Combine(lootFolder, $"{(named ? sha256 : "put")}.{Guid.NewGuid():N}.partial");
        string? refusal;
        try
        {
            FileStream? file = null;
            Exception? failure = null;
            if (named)
            {
                try
                {
                    file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, MaxChunk, useAsync: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failure = error;
                }
            }
            (string Sha256, Exception? WriteError) arrived;
            await using (file) arrived = await ReceiveBytesAsync(file, size, cancellation);
            failure ??= arrived.WriteError;
            refusal = !named ? $"{sha256} is not a sha256." : failure is not null ? $"The file {sha256} couldn't be written: {failure.Message}" : arrived.Sha256 != sha256 ? $"The file {sha256} arrived with the sha256 {arrived.Sha256}." : Keep(partial, sha256, lootFolder);
        }
        finally
        {
            Delete(partial);
        }
        // Answered once the partial file is gone: a worker told of a refused put finds nothing of it in the loot folder.
        Send(refusal is null ? new Message(Ok: true) : new Message(Error: refusal));
    }

    private static void Delete(string partial)
    {
        if (File.Exists(partial)) File.Delete(partial);
    }

    /// <summary>Gives a checked file its name, keeping one already there: null once it is there, or why it couldn't be.</summary>
    private static string? Keep(string partial, string sha256, string lootFolder)
    {
        var target = System.IO.Path.Combine(lootFolder, sha256);
        try
        {
            if (!File.Exists(target)) File.Move(partial, target);
            return null;
        }
        catch (IOException) when (File.Exists(target))
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"The file {sha256} couldn't be moved into place: {error.Message}";
        }
    }

    /// <summary>
    /// One request and its answer, alone on the channel. The exchange returns what to throw once it is over with the protocol
    /// still in step: a refusal, a mismatch, a local file that couldn't be read or written. What it throws leaves the protocol out
    /// of step, as bytes may still be on their way, so the connection goes, and the other side hears it.
    /// </summary>
    private async Task RequestAsync(Func<Task<Exception?>> exchange, CancellationToken cancellation)
    {
        await turn.WaitAsync(cancellation);
        Exception? outcome;
        try
        {
            outcome = await exchange();
        }
        catch (Exception error)
        {
            link.Abort();
            if (error is DirectPathException || error is OperationCanceledException && cancellation.IsCancellationRequested) throw;
            throw new DirectPathException("The direct connection broke off.", error);
        }
        finally
        {
            turn.Release();
        }
        if (outcome is not null) ExceptionDispatchInfo.Throw(outcome);
    }

    private void Send(Message message) => channel.SendText(JsonSerializer.Serialize(message, Json));

    /// <summary>Sends <paramref name="size"/> bytes of <paramref name="source"/>, waiting while more than <see cref="MaxBuffered"/> are unacknowledged.</summary>
    private async Task SendBytesAsync(Stream source, long size, CancellationToken cancellation)
    {
        var buffer = new byte[MaxChunk];
        for (var left = size; left > 0;)
        {
            var length = (int)Math.Min(MaxChunk, left);
            await source.ReadExactlyAsync(buffer.AsMemory(0, length), cancellation);
            // Keryx's channel has no event for a buffered amount that has dropped, so the sender looks again shortly.
            while (channel.BufferedAmount > MaxBuffered)
            {
                if (link.Ended) throw new DirectPathException("The direct connection ended.");
                await Task.Delay(1, cancellation);
            }
            channel.Send(buffer.AsSpan(0, length));
            left -= length;
        }
    }

    /// <summary>
    /// Takes <paramref name="size"/> bytes off the channel into <paramref name="target"/> (none drops them), and their sha256. A
    /// write that fails stops the writing, not the reading, so that the protocol stays in step.
    /// </summary>
    private async Task<(string Sha256, Exception? WriteError)> ReceiveBytesAsync(Stream? target, long size, CancellationToken cancellation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Exception? writeError = null;
        for (var left = size; left > 0;)
        {
            var message = await ReceiveAsync(cancellation);
            if (!message.Binary || message.Payload.Length > left) throw OutOfStep(message.Binary ? "more bytes than the size said" : "a text message among a file's bytes");
            hash.AppendData(message.Payload);
            left -= message.Payload.Length;
            if (target is null || writeError is not null) continue;
            try
            {
                await target.WriteAsync(message.Payload, cancellation);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                writeError = error;
            }
        }
        if (target is not null && writeError is null)
        {
            try
            {
                await target.FlushAsync(cancellation);
            }
            catch (IOException error)
            {
                writeError = error;
            }
        }
        return (Convert.ToHexStringLower(hash.GetHashAndReset()), writeError);
    }

    private async Task<DirectMessage> ReceiveAsync(CancellationToken cancellation)
    {
        try
        {
            return await link.Inbox.ReadAsync(cancellation);
        }
        catch (ChannelClosedException closed)
        {
            throw new DirectPathException("The direct connection ended.", closed.InnerException);
        }
    }

    private async Task<Message> ReceiveTextAsync(CancellationToken cancellation)
    {
        var message = await ReceiveAsync(cancellation);
        return message.Binary ? throw OutOfStep("bytes where an answer was due") : Parse(message.Payload);
    }

    private static Message Parse(byte[] payload)
    {
        try
        {
            return JsonSerializer.Deserialize<Message>(payload, Json) ?? throw OutOfStep("a message that is null");
        }
        catch (JsonException error)
        {
            throw new DirectPathException("The other side sent a message that isn't JSON.", error);
        }
    }

    private static DirectPathException OutOfStep(string what) => new($"The other side broke the file protocol: {what}.");

    private static bool IsSha256(string name) => name.Length == 64 && name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void RequireSha256(string sha256)
    {
        if (!IsSha256(sha256)) throw new ArgumentException($"{sha256} is not a sha256: 64 lowercase hex digits.", nameof(sha256));
    }

    /// <summary>
    /// Every message of the file protocol, as text: <c>{"get":…}</c>, <c>{"size":…}</c>, <c>{"put":…,"size":…}</c>,
    /// <c>{"ok":true}</c> or <c>{"error":…}</c>. What a message lacks is left out.
    /// </summary>
    private sealed record Message(string? Get = null, string? Put = null, long? Size = null, bool? Ok = null, string? Error = null);
}

/// <summary>The worker's side, gathered: its description, to send to the client, and the connect once the client's answer is back.</summary>
internal sealed class DirectOffer(DirectLink link, DirectDescription description) : IAsyncDisposable
{
    public DirectDescription Description { get; } = description;

    public Task<DirectConnection> ConnectAsync(DirectDescription answer, CancellationToken cancellation) => link.ConnectAsync(answer, cancellation);

    /// <summary>Closes what the offer opened, unless a connection has taken it over.</summary>
    public ValueTask DisposeAsync() => link.ReleaseAsync();
}

/// <summary>The client's side, gathered and checking the worker's candidates: its description, to send back to the worker, and the connect.</summary>
internal sealed class DirectAnswer(DirectLink link, DirectDescription description) : IAsyncDisposable
{
    public DirectDescription Description { get; } = description;

    public Task<DirectConnection> ConnectAsync(CancellationToken cancellation) => link.ConnectAsync(null, cancellation);

    /// <summary>Closes what the answer opened, unless a connection has taken it over.</summary>
    public ValueTask DisposeAsync() => link.ReleaseAsync();
}
