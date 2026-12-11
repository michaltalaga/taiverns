using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Taiverns.Worker.Mcp;

/// <summary>
/// taiverns mcp as a server of its own, which every agent's session on this machine connects to, so that one quest giver
/// serves a tAIvern for them all (CONTEXT.md, decision 58): MCP over HTTP, as the protocol's Streamable HTTP has it, on
/// localhost.
/// <list type="bullet">
/// <item><c>POST /mcp</c>, with one message: a request is answered with JSON; a tool's call, where the client takes them, with
/// server-sent events, its progress and then its answer, and a comment now and then while it waits. A notification, or an
/// answer of the client's, is taken with none (202).</item>
/// <item><c>DELETE /mcp</c>: ends the session the request names, and stops its calls.</item>
/// <item><c>GET /mcp</c>: not served (405), since the server sends nothing unasked.</item>
/// </list>
/// A session starts with <c>initialize</c>, whose answer names it in <see cref="SessionHeader"/>, and holds its calls, which its
/// notifications/cancelled stops. A session the server doesn't know, as after it started again, is taken as a new one. A
/// call whose client goes stops waiting, and its job goes on.
/// <para>
/// Any web page, and any user of the machine, can send a request to localhost; what reaches the server posts quests with the
/// quest giver key, and reads and writes files as the user who started it. So it answers only requests addressed to
/// localhost, with no <c>Origin</c> but its own, a body of JSON, which a web page can't send without asking first, and the
/// token in <c>Authorization: Bearer</c>, which the server makes from the quest giver key (<see cref="TokenFor"/>).
/// </para>
/// </summary>
public sealed class McpHttpServer : IAsyncDisposable
{
    /// <summary>Where the MCP is served.</summary>
    public const string Path = "/mcp";

    /// <summary>The header that names a session.</summary>
    public const string SessionHeader = "Mcp-Session-Id";

    /// <summary>The header in which a client says the protocol's version it speaks, after <c>initialize</c>.</summary>
    public const string VersionHeader = "MCP-Protocol-Version";

    /// <summary>How long a call's events go quiet before the server says it still waits.</summary>
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    private static readonly HashSet<string> LocalHosts = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "[::1]", "::1" };

    private readonly WebApplication app;
    private readonly ConcurrentDictionary<string, McpConnection> sessions;

    private McpHttpServer(WebApplication app, ConcurrentDictionary<string, McpConnection> sessions, Uri url)
    {
        this.app = app;
        this.sessions = sessions;
        Url = url;
    }

    /// <summary>Where a client connects: the MCP's address, on localhost.</summary>
    public Uri Url { get; }

    /// <summary>The token a client sends, for a quest giver key of a tAIvern: the same each time, so that a client's settings keep working; another for another key or tAIvern; and nothing to find the key from.</summary>
    public static string TokenFor(Uri server, string pool, string key) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"taiverns mcp\n{server.AbsoluteUri}\n{pool}")));

    /// <summary>Starts serving <paramref name="server"/> on localhost; port 0 takes any free port, on 127.0.0.1. Throws <see cref="IOException"/> if the port is taken.</summary>
    public static async Task<McpHttpServer> StartAsync(McpServer server, int port, string token, CancellationToken cancellation)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (port == 0) kestrel.Listen(IPAddress.Loopback, 0);
            else kestrel.ListenLocalhost(port);
        });
        var app = builder.Build();
        var sessions = new ConcurrentDictionary<string, McpConnection>();
        var stopping = app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (Refusal(context.Request, token) is not { } refused)
            {
                await next(context);
                return;
            }
            context.Response.StatusCode = refused.Status;
            if (refused.Status == StatusCodes.Status401Unauthorized) context.Response.Headers.WWWAuthenticate = "Bearer";
            await context.Response.WriteAsync(refused.Why, context.RequestAborted);
        });
        app.MapPost(Path, (HttpContext context) => PostAsync(server, sessions, context, stopping));
        app.MapDelete(Path, (HttpContext context) =>
        {
            if (context.Request.Headers[SessionHeader].ToString() is { Length: > 0 } named && sessions.TryRemove(named, out var ended)) ended.CancelAll();
            return Results.NoContent();
        });
        app.MapGet(Path, (HttpContext context) =>
        {
            context.Response.Headers.Allow = "POST, DELETE";
            return Results.Text("This server sends nothing unasked: a client posts its messages.", statusCode: StatusCodes.Status405MethodNotAllowed);
        });

        await app.StartAsync(cancellation);
        var listening = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        return new McpHttpServer(app, sessions, new Uri(listening, Path));
    }

    /// <summary>Why a request isn't served, and with what status; null when it is.</summary>
    private static (int Status, string Why)? Refusal(HttpRequest request, string token)
    {
        if (!LocalHosts.Contains(request.Host.Host)) return (StatusCodes.Status400BadRequest, "This server answers only requests addressed to localhost.");
        if (request.Headers.Origin.ToString() is { Length: > 0 } origin && !string.Equals(origin, $"{request.Scheme}://{request.Host.Value}", StringComparison.OrdinalIgnoreCase)) return (StatusCodes.Status403Forbidden, "This server serves agents, not web pages: this request comes from another origin.");
        var given = request.Headers.Authorization.ToString() is var authorization && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization["Bearer ".Length..].Trim() : "";
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token))) return (StatusCodes.Status401Unauthorized, "This request lacks the token taiverns mcp gave as it started, in Authorization: Bearer.");
        return null;
    }

    private static async Task PostAsync(McpServer server, ConcurrentDictionary<string, McpConnection> sessions, HttpContext context, CancellationToken stopping)
    {
        var (request, response) = (context.Request, context.Response);
        if (request.ContentType is not { } type || !type.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            await response.WriteAsync("A message comes as JSON, with Content-Type: application/json.", context.RequestAborted);
            return;
        }
        if (request.Headers[VersionHeader].ToString() is { Length: > 0 } version && !McpServer.Versions.Contains(version))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await response.WriteAsync($"This server doesn't speak version {version} of the protocol: it speaks {string.Join(", ", McpServer.Versions)}.", context.RequestAborted);
            return;
        }
        JsonNode? message;
        try { message = await JsonNode.ParseAsync(request.Body, cancellationToken: context.RequestAborted); }
        catch (JsonException error)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await response.WriteAsJsonAsync(McpServer.NotJson(error), context.RequestAborted);
            return;
        }

        McpConnection connection;
        if (McpServer.IsInitialize(message))
        {
            var named = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            connection = sessions[named] = new McpConnection();
            response.Headers[SessionHeader] = named;
        }
        else if (request.Headers[SessionHeader].ToString() is { Length: > 0 } named) connection = sessions.GetOrAdd(named, _ => new McpConnection());
        else connection = new McpConnection();

        // The call stops waiting when the client goes, or the server stops; its job goes on.
        using var call = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted);
        if (McpServer.IsCall(message) && request.Headers.Accept.Any(accepted => accepted?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true))
        {
            response.ContentType = "text/event-stream";
            var writing = new SemaphoreSlim(1, 1);
            async Task SendAsync(string text)
            {
                await writing.WaitAsync(CancellationToken.None);
                try
                {
                    await response.WriteAsync(text, call.Token);
                    await response.Body.FlushAsync(call.Token);
                }
                catch (Exception) when (call.IsCancellationRequested) { }
                finally { writing.Release(); }
            }
            Task EventAsync(JsonObject sent) => SendAsync($"event: message\ndata: {sent.ToJsonString()}\n\n");

            // The headers go at once, so that the client knows the call is under way, and reads its events as they come.
            await response.StartAsync(call.Token);
            await response.Body.FlushAsync(call.Token);
            var answer = server.HandleAsync(message, connection, EventAsync, call.Token);
            while (await Task.WhenAny(answer, Task.Delay(KeepAlive, CancellationToken.None)) != answer) await SendAsync(": still waiting\n\n");
            if (await answer is { } answered) await EventAsync(answered);
            return;
        }

        var result = await server.HandleAsync(message, connection, _ => Task.CompletedTask, call.Token);
        if (result is null)
        {
            response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }
        if (result["id"] is null) response.StatusCode = StatusCodes.Status400BadRequest;
        response.ContentType = "application/json";
        await response.WriteAsync(result.ToJsonString(), context.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in sessions.Values) session.CancelAll();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await app.StopAsync(timeout.Token);
        await app.DisposeAsync();
    }
}
