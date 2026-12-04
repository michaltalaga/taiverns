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

    /// <summary>Uploads a file to the pool by its sha256, unless the pool already holds it, and returns the sha256.</summary>
    public async Task<string> UploadAsync(FileInfo file, CancellationToken cancellation)
    {
        var sha256 = await Sha256Async(file, cancellation);
        var asked = await SendAsync<UploadResponse>(HttpMethod.Post, PoolPath("/files"), new UploadRequest(sha256, file.Length), cancellation);
        if (asked.Upload is not { } link) return sha256;
        using var stream = file.OpenRead();
        using var request = new HttpRequestMessage(new HttpMethod(link.Method), link.Url) { Content = new StreamContent(stream) };
        foreach (var header in link.Headers) if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value)) request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        request.Content.Headers.ContentLength = file.Length;
        using var response = await http.SendAsync(request, cancellation);
        await ThrowIfRefusedAsync(response, cancellation);
        return sha256;
    }

    /// <summary>Downloads a file the pool holds to <paramref name="destination"/>, and checks its sha256 before it takes the name.</summary>
    public async Task DownloadAsync(string sha256, FileInfo destination, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Server, PoolPath($"/files/{sha256}")));
        request.Headers.Authorization = new("Bearer", key);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        await ThrowIfRefusedAsync(response, cancellation);
        destination.Directory?.Create();
        var partial = new FileInfo(destination.FullName + ".partial");
        using (var source = await response.Content.ReadAsStreamAsync()) using (var target = partial.Create()) await source.CopyToAsync(target, 81920, cancellation);
        var actual = await Sha256Async(partial, cancellation);
        if (actual != sha256) { partial.Delete(); throw new InvalidDataException($"The file downloaded as {sha256} has the sha256 {actual}."); }
#if NET
        partial.MoveTo(destination.FullName, overwrite: true);
#else
        if (destination.Exists) File.Replace(partial.FullName, destination.FullName, destinationBackupFileName: null);
        else partial.MoveTo(destination.FullName);
#endif
    }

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

    private static async Task ThrowIfRefusedAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.IsSuccessStatusCode) return;
        var text = await response.Content.ReadAsStringAsync();
        ErrorResponse? error = null;
        try { error = JsonSerializer.Deserialize<ErrorResponse>(text, Wire.Json); } catch (JsonException) { }
        throw new TaivernsException(response.StatusCode, error?.Error.Code ?? response.StatusCode.ToString(), error?.Error.Message ?? text);
    }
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
