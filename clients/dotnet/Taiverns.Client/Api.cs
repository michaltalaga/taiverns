using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Taiverns.Client;

/// <summary>The server refused a call: its HTTP status, and the error's code ("notFound", "forbidden", "notLeased", …) and message.</summary>
public sealed class TaivernsException(HttpStatusCode status, string code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>A file's bytes to send, on disk or in memory: its size, and how to read them, again for each try.</summary>
internal sealed record FileSource(long Size, Func<Stream> Open)
{
    public static FileSource Of(byte[] bytes) => new(bytes.Length, () => new MemoryStream(bytes, writable: false));
}

/// <summary>The JSON options of the wire: camelCase names and enums, and nulls written out as the server's types have them.</summary>
public static class Wire
{
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        AllowOutOfOrderMetadataProperties = true,
    };
}

/// <summary>One key's calls to one pool of a server: JSON over HTTP, files by sha256, and WebSockets. The client and the worker share it.</summary>
internal sealed class Api(Uri server, string pool, string key, HttpClient http)
{
    public Uri Server { get; } = server;
    public string Pool { get; } = pool;
    public HttpClient Http => http;

    public string PoolPath(string rest = "") => $"/pools/{Uri.EscapeDataString(Pool)}{rest}";

    public async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(method, new Uri(Server, path));
        request.Headers.Authorization = new("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Wire.Json);
        using var response = await http.SendAsync(request, cancellation);
        await ThrowIfRefusedAsync(response, cancellation);
        return (await response.Content.ReadFromJsonAsync<T>(Wire.Json, cancellation))!;
    }

    /// <summary>A request to the server, with the key.</summary>
    public HttpRequestMessage Request(HttpMethod method, string pathAndQuery)
    {
        var request = new HttpRequestMessage(method, new Uri(Server, pathAndQuery));
        request.Headers.Authorization = new("Bearer", key);
        return request;
    }

    /// <summary>
    /// Uploads a file to the pool by its sha256, unless the pool already holds it, and returns the sha256. A big file goes
    /// in parts, each tried again a few times if it breaks off; the links may go to R2 or to the server, the same either way.
    /// </summary>
    public async Task<string> UploadAsync(FileInfo file, CancellationToken cancellation, string? sha256 = null) => await UploadAsync(new FileSource(file.Length, file.OpenRead), sha256 ?? await Sha256Async(file, cancellation), cancellation);

    /// <summary>Uploads bytes, on disk or in memory, by their sha256, as <see cref="UploadAsync(FileInfo, CancellationToken, string?)"/> does a file.</summary>
    public async Task<string> UploadAsync(FileSource file, string sha256, CancellationToken cancellation)
    {
        var asked = await SendAsync<UploadResponse>(HttpMethod.Post, PoolPath("/files"), new UploadRequest(sha256, file.Size), cancellation);
        if (asked.Upload is not { } plan) return sha256;
        var completed = new List<CompletedPart>();
        for (var index = 0; index < plan.Parts.Count; index++)
        {
            var part = plan.Parts[index];
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    completed.Add(new CompletedPart(index + 1, await SendPartAsync(file, part, cancellation)));
                    break;
                }
                catch (Exception error) when (attempt < 3 && error is HttpRequestException or IOException && !cancellation.IsCancellationRequested) { }
            }
        }
        if (plan.Complete is { } complete)
        {
            using var request = new HttpRequestMessage(new HttpMethod(complete.Method), complete.Url) { Content = JsonContent.Create(new CompleteUploadRequest(completed), options: Wire.Json) };
            using var response = await http.SendAsync(request, cancellation);
            await ThrowIfRefusedAsync(response, cancellation);
        }
        return sha256;
    }

    /// <summary>Sends one part's bytes, and returns the ETag its response carried.</summary>
    private async Task<string> SendPartAsync(FileSource file, UploadPart part, CancellationToken cancellation)
    {
        using var stream = file.Open();
        stream.Seek(part.Offset, SeekOrigin.Begin);
        using var request = new HttpRequestMessage(new HttpMethod(part.Method), part.Url) { Content = new StreamContent(new Slice(stream, part.Length)) };
        foreach (var header in part.Headers) if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value)) request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        request.Content.Headers.ContentLength = part.Length;
        using var response = await http.SendAsync(request, cancellation);
        await ThrowIfRefusedAsync(response, cancellation);
        return response.Headers.ETag?.Tag ?? (response.Headers.TryGetValues("ETag", out var values) ? values.First() : "");
    }

    /// <summary>Downloads a file the pool holds to <paramref name="destination"/>, and checks its sha256 before it takes the name. <paramref name="progress"/> hears the bytes on disk as they come.</summary>
    public Task DownloadAsync(string sha256, FileInfo destination, CancellationToken cancellation, Action<long>? progress = null) => Downloads.FetchAsync(http, () => Request(HttpMethod.Get, PoolPath($"/files/{sha256}?redirect=1")), sha256, destination, cancellation, progress);

    public async Task<ClientWebSocket> ConnectAsync(string path, CancellationToken cancellation)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {key}");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        var builder = new UriBuilder(new Uri(Server, path)) { Scheme = Server.Scheme == "https" ? "wss" : "ws" };
        try
        {
#if NET
            await socket.ConnectAsync(builder.Uri, http, cancellation);
#else
            // netstandard2.0's socket can't go through the HttpClient's handler: it connects on its own.
            await socket.ConnectAsync(builder.Uri, cancellation);
#endif
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static string Sha256Of(byte[] bytes)
    {
#if NET
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
#else
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
#endif
    }

    public static async Task<string> Sha256Async(FileInfo file, CancellationToken cancellation)
    {
        using var stream = file.OpenRead();
#if NET
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellation));
#else
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellation)) > 0) hash.AppendData(buffer, 0, read);
        return BitConverter.ToString(hash.GetHashAndReset()).Replace("-", "").ToLowerInvariant();
#endif
    }

    internal static async Task ThrowIfRefusedAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.IsSuccessStatusCode) return;
        var text = await response.Content.ReadAsStringAsync();
        ErrorResponse? error = null;
        try { error = JsonSerializer.Deserialize<ErrorResponse>(text, Wire.Json); } catch (JsonException) { }
        throw new TaivernsException(response.StatusCode, error?.Error.Code ?? response.StatusCode.ToString(), error?.Error.Message ?? text);
    }
}

/// <summary>
/// How a download outlasts a network that breaks. Each try goes on from the bytes already on disk. A try that brings
/// nothing for <see cref="StallAfter"/> is taken as broken, as is one whose connection fails or whose server answers
/// 5xx, 408 or 429. Another try follows a broken one after a wait that doubles from <see cref="FirstWait"/> up to
/// <see cref="LongestWait"/>, and the download is given up after <see cref="Tries"/> tries in a row that brought nothing:
/// a try that brought bytes starts the count again. Any other refusal, a disk that fails, or bytes without the hash end
/// it at once.
/// </summary>
public sealed record DownloadRetries(int Tries, TimeSpan StallAfter, TimeSpan FirstWait, TimeSpan LongestWait)
{
    /// <summary>Ten tries, with about two and a half minutes of waits between them in all, and a minute of silence taken as a break.</summary>
    public static DownloadRetries Default { get; } = new(10, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));

    /// <summary>The wait before the next try, after <paramref name="silent"/> tries in a row that brought nothing (at least 1).</summary>
    public TimeSpan WaitAfter(int silent) => TimeSpan.FromTicks(Math.Min(LongestWait.Ticks, FirstWait.Ticks * (1L << Math.Min(Math.Max(silent, 1) - 1, 30))));
}

/// <summary>
/// Downloads by sha256: into "name.partial" beside the destination, tried again from where it broke off with a Range
/// (<see cref="DownloadRetries"/>), and checked against the hash before it takes its name.
/// </summary>
public static class Downloads
{
    /// <summary>Copies a file on this machine, such as one that arrived in the loot folder, into <paramref name="destination"/>, and checks its sha256 before it takes the name.</summary>
    public static async Task FetchAsync(FileInfo source, string sha256, FileInfo destination, CancellationToken cancellation)
    {
        destination.Directory?.Create();
        var partial = new FileInfo(destination.FullName + ".partial");
        using (var from = source.OpenRead())
        using (var to = new FileStream(partial.FullName, FileMode.Create, FileAccess.Write))
            await from.CopyToAsync(to, 1 << 16, cancellation);
        await TakeNameAsync(partial, sha256, destination, cancellation);
    }

    /// <summary>
    /// Fetches what <paramref name="request"/> asks for into <paramref name="destination"/>. A partial file left by an
    /// earlier try is resumed, and a try that breaks off is followed by another, as <paramref name="retries"/> says
    /// (<see cref="DownloadRetries.Default"/> when null); a server that ignores the Range starts it over. Each try makes
    /// its request anew, so a link that has expired since is asked for again. Bytes that don't have the hash are deleted.
    /// </summary>
    public static async Task FetchAsync(HttpClient http, Func<HttpRequestMessage> request, string sha256, FileInfo destination, CancellationToken cancellation, Action<long>? progress = null, DownloadRetries? retries = null)
    {
        retries ??= DownloadRetries.Default;
        destination.Directory?.Create();
        var partial = new FileInfo(destination.FullName + ".partial");
        for (var silent = 0; ;)
        {
            var before = LengthOf(partial);
            using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            // Whether the try waits on the network, where a failure is a broken connection, worth another try, and not on the disk.
            var network = true;
            try
            {
                stalled.CancelAfter(retries.StallAfter);
                using var message = request();
                if (before > 0) message.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(before, null);
                using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, stalled.Token);
                // A Range past the end: the partial file holds all there is, and its hash says whether it is right.
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) break;
                await Api.ThrowIfRefusedAsync(response, stalled.Token);
                var resumed = before > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                using var source = await response.Content.ReadAsStreamAsync();
                network = false;
                using var target = new FileStream(partial.FullName, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write);
                var buffer = new byte[1 << 16];
                var written = resumed ? before : 0;
                while (true)
                {
                    network = true;
                    var read = await source.ReadAsync(buffer, 0, buffer.Length, stalled.Token);
                    network = false;
                    if (read == 0) break;
                    stalled.CancelAfter(retries.StallAfter);
                    await target.WriteAsync(buffer, 0, read, cancellation);
                    written += read;
                    progress?.Invoke(written);
                }
                break;
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested && (stalled.IsCancellationRequested || network && error is HttpRequestException or IOException or OperationCanceledException || error is TaivernsException { Status: >= HttpStatusCode.InternalServerError or HttpStatusCode.RequestTimeout or (HttpStatusCode)429 }))
            {
                // Progress is bytes beyond what the partial file held: a server that ignores the Range and breaks off before then brings none.
                silent = LengthOf(partial) > before ? 0 : silent + 1;
                if (silent >= retries.Tries)
                {
                    if (stalled.IsCancellationRequested) throw new IOException($"The download stalled: nothing came for {retries.StallAfter.TotalSeconds:0} s, {retries.Tries} tries in a row.");
                    throw;
                }
                await Task.Delay(retries.WaitAfter(silent), cancellation);
            }
        }
        await TakeNameAsync(partial, sha256, destination, cancellation);
    }

    private static long LengthOf(FileInfo file)
    {
        file.Refresh();
        return file.Exists ? file.Length : 0;
    }

    /// <summary>Checks the partial file's sha256, and gives it the destination's name; deletes it if it isn't <paramref name="sha256"/>.</summary>
    private static async Task TakeNameAsync(FileInfo partial, string sha256, FileInfo destination, CancellationToken cancellation)
    {
        partial.Refresh();
        var actual = partial.Exists ? await Api.Sha256Async(partial, cancellation) : "";
        if (actual != sha256)
        {
            if (partial.Exists) partial.Delete();
            throw new InvalidDataException($"The file downloaded as {sha256} has the sha256 {(actual == "" ? "of nothing" : actual)}.");
        }
#if NET
        partial.MoveTo(destination.FullName, overwrite: true);
#else
        if (destination.Exists) File.Replace(partial.FullName, destination.FullName, destinationBackupFileName: null);
        else partial.MoveTo(destination.FullName);
#endif
        // A FileInfo keeps what it last read of its file: the caller's says the file is there, and its length, as it is now.
        destination.Refresh();
    }
}

/// <summary>A stretch of another stream: at most <c>length</c> bytes from where it stands.</summary>
internal sealed class Slice(Stream inner, long length) : Stream
{
    private readonly long size = length;
    private long left = length;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => size;
    public override long Position { get => size - left; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (left <= 0) return 0;
        var read = inner.Read(buffer, offset, (int)Math.Min(count, left));
        left -= read;
        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellation)
    {
        if (left <= 0) return 0;
        var read = await inner.ReadAsync(buffer, offset, (int)Math.Min(count, left), cancellation);
        left -= read;
        return read;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Reads whole text messages from a WebSocket.</summary>
internal static class WebSockets
{
    /// <summary>The next text message, or null once the socket closes.</summary>
    public static async Task<string?> ReceiveTextAsync(this WebSocket socket, CancellationToken cancellation)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellation);
            if (received.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, received.Count);
            if (received.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    public static Task SendTextAsync(this WebSocket socket, string text, CancellationToken cancellation) => socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, endOfMessage: true, cancellation);
}
