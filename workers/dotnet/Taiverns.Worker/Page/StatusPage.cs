using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Taiverns.Client;
using Taiverns.Worker.Setup;

namespace Taiverns.Worker.Page;

/// <summary>
/// The peon's page (DESIGN.md, "The peon's page"), on Kestrel, for this machine only: it listens on localhost (in a container,
/// on every address, for the port the host forwards to it) and answers only requests addressed to localhost, so that a web
/// page elsewhere can't read it through a name that points here. It shows what the peon does, and its setup: which plugins
/// are on, their engines, its tAIverns' models and what their waiting quests need (CONTEXT.md, decision 48). It can change
/// the setup: turn a plugin on or off, start the download of a plugin's engine, and fetch a model ahead; and it deletes an
/// ended quest from what it shows (decision 71).
/// <list type="bullet">
/// <item><c>GET /</c>: the page, with its token;</item>
/// <item><c>GET /events</c>: server-sent events, a <c>state</c> and the new <c>log</c> lines at once, then again at each change;</item>
/// <item>the rest is the page's API, <see cref="PageApi"/>, the same as on the dashboard. Any web page can send a request to
/// localhost, so one that changes something is taken only from the page itself: with an <c>Origin</c> that is the page's own,
/// no <c>Sec-Fetch-Site</c> but <c>same-origin</c>, and the token the page was served with in <see cref="TokenHeader"/>, which
/// no other site can read.</item>
/// </list>
/// </summary>
public sealed class StatusPage : IAsyncDisposable
{
    /// <summary>The port it listens on unless told another.</summary>
    public const int DefaultPort = 8790;

    /// <summary>The header that carries the page's token on a request that changes something.</summary>
    public const string TokenHeader = "X-Taiverns-Page";

    /// <summary>Where the page carries its token, which the page is served with.</summary>
    private const string TokenMeta = "<meta name=\"taiverns-page\" content=\"\">";

    /// <summary>How long changes are gathered before they go out, and how long a quiet stream waits before it sends the state again.</summary>
    private static readonly TimeSpan Gather = TimeSpan.FromMilliseconds(200), Quiet = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> LocalHosts = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "[::1]", "::1" };

    private readonly WebApplication app;

    private StatusPage(WebApplication app, Uri url, string token)
    {
        this.app = app;
        Url = url;
        Token = token;
    }

    public Uri Url { get; }

    /// <summary>The option that names the watchdog's page to the peon it watches, for its log to link to.</summary>
    public const string UrlOption = "--page-url";

    /// <summary>The token the page was served with, new each time the page starts.</summary>
    public string Token { get; }

    /// <summary>
    /// Starts serving the board, on localhost unless <paramref name="address"/> gives another address to listen on: in a container,
    /// every address (<see cref="IPAddress.Any"/>), so that a port published to the host's localhost reaches it. Whatever it listens
    /// on, it answers only requests addressed to localhost, and its <see cref="Url"/> is on localhost. Port 0 takes any free port, on
    /// 127.0.0.1 unless an address is given. Throws <see cref="IOException"/> if the port is taken.
    /// </summary>
    public static async Task<StatusPage> StartAsync(StatusBoard board, int port, CancellationToken cancellation, IPAddress? address = null, ISetupActions? setup = null)
    {
        var api = new PageApi(board, setup);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (address is null && port == 0) kestrel.Listen(IPAddress.Loopback, 0);
            else if (address is null) kestrel.ListenLocalhost(port);
            else if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) kestrel.ListenAnyIP(port);
            else kestrel.Listen(address, port);
        });
        var app = builder.Build();
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var html = PageApi.Html;
        if (!html.Contains(TokenMeta, StringComparison.Ordinal)) throw new InvalidOperationException("The page has no place for its token.");
        html = html.Replace(TokenMeta, $"<meta name=\"taiverns-page\" content=\"{token}\">", StringComparison.Ordinal);
        var stopping = app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        app.Use(async (context, next) =>
        {
            if (!LocalHosts.Contains(context.Request.Host.Host))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: 'self'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            await next(context);
        });
        app.MapGet("/", () => Results.Text(html, "text/html; charset=utf-8"));
        app.MapGet("/events", (HttpContext context) => StreamAsync(board, context, stopping));
        app.MapFallback("{*path}", async (HttpContext context) =>
        {
            var changes = !HttpMethods.IsGet(context.Request.Method);
            if (changes && Refusal(context.Request, token) is { } refusal) return Results.Text(refusal, statusCode: StatusCodes.Status403Forbidden);
            var path = context.Request.Path.ToUriComponent().TrimStart('/') + context.Request.QueryString.ToUriComponent();
            var answer = await api.AnswerAsync(new PageRequest(context.Request.Method, path, changes ? await ReadAsync(context) : null), context.RequestAborted);
            // A picture's id is never another's, so the page drawn again doesn't fetch it again.
            if (answer.ContentType == "image/png") context.Response.Headers.CacheControl = "private, max-age=86400, immutable";
            context.Response.StatusCode = answer.Status;
            return answer.ContentType is null ? Results.StatusCode(answer.Status) : Results.Bytes(answer.Body, answer.ContentType);
        });

        await app.StartAsync(cancellation);
        var listening = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        // Listening on another address, it is still reached as localhost: through a port forwarded to the host's, in a container.
        return new StatusPage(app, address is null ? new Uri(listening, "/") : new UriBuilder(listening.Scheme, "localhost", listening.Port, "/").Uri, token);
    }

    /// <summary>A request's body of JSON; null where it has none, or it isn't JSON.</summary>
    private static async Task<JsonElement?> ReadAsync(HttpContext context)
    {
        if (context.Request.ContentLength == 0) return null;
        try { return await context.Request.ReadFromJsonAsync<JsonElement>(Wire.Json, context.RequestAborted); }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Why a request that changes something isn't the page's own, or null when it is.</summary>
    private static string? Refusal(HttpRequest request, string token)
    {
        var origin = request.Headers.Origin.ToString();
        if (!string.Equals(origin, $"{request.Scheme}://{request.Host.Value}", StringComparison.OrdinalIgnoreCase)) return "Only the peon's own page can ask for that: this request comes from another origin, or says none.";
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site.ToString() != "same-origin") return "Only the peon's own page can ask for that: the browser says this request comes from another site.";
        var given = Encoding.UTF8.GetBytes(request.Headers[TokenHeader].ToString());
        if (!CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(token))) return "Only the peon's own page can ask for that: this request lacks the page's token. Reload the page.";
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await app.StopAsync(timeout.Token);
        await app.DisposeAsync();
    }

    /// <summary>Sends the state and the log lines not sent yet, then waits for a change, for as long as the page listens.</summary>
    private static async Task StreamAsync(StatusBoard board, HttpContext context, CancellationToken stopping)
    {
        using var listening = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        var cancellation = listening.Token;
        context.Response.ContentType = "text/event-stream";
        var sent = 0L;
        try
        {
            while (true)
            {
                var seen = board.Version;
                await SendAsync(context.Response, "state", JsonSerializer.Serialize(board.Snapshot(), Wire.Json), cancellation);
                var lines = board.LogAfter(sent);
                if (lines.Count > 0)
                {
                    sent = lines[^1].Number;
                    await SendAsync(context.Response, "log", JsonSerializer.Serialize(lines, Wire.Json), cancellation);
                }
                await context.Response.Body.FlushAsync(cancellation);

                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                quiet.CancelAfter(Quiet);
                try
                {
                    await board.WaitForChangeAsync(seen, quiet.Token);
                    await Task.Delay(Gather, cancellation);
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private static Task SendAsync(HttpResponse response, string type, string json, CancellationToken cancellation) => response.WriteAsync($"event: {type}\ndata: {json}\n\n", Encoding.UTF8, cancellation);
}
