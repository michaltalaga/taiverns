using System.Net;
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

namespace Taiverns.Worker.Page;

/// <summary>
/// The peon's page (DESIGN.md, "The peon's page"), on Kestrel, for this machine only: it listens on localhost and answers
/// only requests addressed to localhost, so that a web page elsewhere can't read it through a name that points here. It
/// only shows: nothing on it changes what the peon does.
/// <list type="bullet">
/// <item><c>GET /</c>: the page, one file with its script and styles;</item>
/// <item><c>GET /state</c>: the board at a glance, as JSON;</item>
/// <item><c>GET /log?after=n</c>: the log lines kept after line n;</item>
/// <item><c>GET /events</c>: server-sent events, a <c>state</c> and the new <c>log</c> lines at once, then again at each change.</item>
/// </list>
/// </summary>
public sealed class StatusPage : IAsyncDisposable
{
    /// <summary>The port it listens on unless told another.</summary>
    public const int DefaultPort = 8790;

    /// <summary>How long changes are gathered before they go out, and how long a quiet stream waits before it sends the state again.</summary>
    private static readonly TimeSpan Gather = TimeSpan.FromMilliseconds(200), Quiet = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> LocalHosts = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "[::1]", "::1" };

    private readonly WebApplication app;

    private StatusPage(WebApplication app, Uri url)
    {
        this.app = app;
        Url = url;
    }

    public Uri Url { get; }

    /// <summary>Starts serving the board. Port 0 takes any free port, on 127.0.0.1. Throws <see cref="IOException"/> if the port is taken.</summary>
    public static async Task<StatusPage> StartAsync(StatusBoard board, int port, CancellationToken cancellation)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (port == 0) kestrel.Listen(IPAddress.Loopback, 0);
            else kestrel.ListenLocalhost(port);
        });
        var app = builder.Build();
        var html = Html();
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
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            await next(context);
        });
        app.MapGet("/", () => Results.Text(html, "text/html; charset=utf-8"));
        app.MapGet("/state", () => Results.Json(board.Snapshot(), Wire.Json));
        app.MapGet("/log", (long? after) => Results.Json(board.LogAfter(after ?? 0), Wire.Json));
        app.MapGet("/events", (HttpContext context) => StreamAsync(board, context, stopping));

        await app.StartAsync(cancellation);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new StatusPage(app, new Uri(address.EndsWith('/') ? address : address + "/"));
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

    private static string Html()
    {
        using var stream = typeof(StatusPage).Assembly.GetManifestResourceStream("Taiverns.Worker.Page.index.html") ?? throw new InvalidOperationException("The page isn't in the worker's assembly.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
