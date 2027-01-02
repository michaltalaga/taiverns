using System.Text;
using System.Text.Json;
using Taiverns.Client;
using Taiverns.Worker.Setup;

namespace Taiverns.Worker.Page;

/// <summary>
/// What the peon's page asks of its peon: a method, a path relative to the page with its query, such as <c>log?after=5</c>,
/// and, for a change, a body of JSON; and whether the page is open on the dashboard (<paramref name="Remote"/>), not on the peon's machine.
/// </summary>
public sealed record PageRequest(string Method, string Path, JsonElement? Body = null, bool Remote = false);

/// <summary>The answer to a <see cref="PageRequest"/>, as HTTP has it: its status, its content's type (null for none), and its bytes.</summary>
public sealed record PageAnswer(int Status, string? ContentType, byte[] Body)
{
    public static PageAnswer Empty(int status) => new(status, null, []);

    public static PageAnswer Text(int status, string text, string type = "text/plain; charset=utf-8") => new(status, type, Encoding.UTF8.GetBytes(text));

    public static PageAnswer Json<T>(T value, int status = 200) => new(status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(value, Wire.Json));
}

/// <summary>
/// Answers what the peon's page asks, wherever the page is open: on the peon's machine, over HTTP (<see cref="StatusPage"/>),
/// or on the dashboard, over the peon's connection to the server (<see cref="RemotePage"/>), from the peon's own process or
/// from its watchdog's, over the pipe between them (<see cref="StatusPipe"/>). Who may ask is for the way in to check.
/// </summary>
public interface IPageAnswers
{
    Task<PageAnswer> AnswerAsync(PageRequest request, CancellationToken cancellation);
}

/// <summary>
/// The page's API, the same wherever the page is open (CONTEXT.md, decision 84): it reads the board and the setup, and
/// changes the setup and what the board shows.
/// <list type="bullet">
/// <item><c>GET</c> of nothing: the page, one file with its script and styles;</item>
/// <item><c>GET state</c>: the board at a glance, as JSON;</item>
/// <item><c>GET log?after=n</c>: the log lines kept after line n;</item>
/// <item><c>GET updates?after=n</c>: both at once, for a page that asks again and again rather than listens;</item>
/// <item><c>GET jobs/{id}/{attempt}</c>: the todos of one of the newest jobs, as JSON: each one's input, how it ended, and its pictures;</item>
/// <item><c>GET pictures/{id}</c>: one of those pictures, a PNG, which never changes under its id;</item>
/// <item><c>DELETE jobs/{id}</c>: deletes an ended job from the page, every attempt of it, with its todos and pictures; its
/// tAIvern keeps it;</item>
/// <item><c>POST engines/{plugin}/download</c>, with <c>{"build": name}</c>: starts the download of one of the builds offered
/// for the plugin's engine;</item>
/// <item><c>POST engines/{plugin}/update</c>, with <c>{"release": tag}</c>: moves a plugin's engine to the newer release the setup
/// view offers, once it is downloaded;</item>
/// <item><c>GET setup</c>: the setup view, as JSON;</item>
/// <item><c>POST plugins/{name}</c>, with <c>{"on": true|false, "build": name, "revision": seen}</c>: turns a plugin on, its
/// engine first, the build named or the one for this machine, or off. Given the revision of the plugin the page showed, it
/// answers 412 where the plugin has changed since. An unsafe plugin is turned on only with <c>"warned": true</c>, once the person
/// was told why it is unsafe, and only on the peon's machine;</item>
/// <item><c>POST models/{pool}/{name}/fetch</c>, with <c>{"version": n}</c> or nothing for the current one: fetches a model
/// version into the cache ahead of its quests;</item>
/// <item><c>POST models/remove-old</c>: deletes from the cache the files that no model of the peon's tAIverns needs as it is now.</item>
/// </list>
/// </summary>
public sealed class PageApi(StatusBoard board, ISetupActions? setup) : IPageAnswers
{
    private const int Ok = 200, Accepted = 202, NoContent = 204, BadRequest = 400, Missing = 404, Conflict = 409, Stale = 412, Broken = 500, BadGateway = 502;

    /// <summary>The page itself: one file, the same wherever it is open.</summary>
    public static string Html { get; } = ReadHtml();

    public async Task<PageAnswer> AnswerAsync(PageRequest request, CancellationToken cancellation)
    {
        try
        {
            return await RouteAsync(request, cancellation);
        }
        catch (InvalidDataException error)
        {
            return PageAnswer.Text(Broken, error.Message);
        }
    }

    private async Task<PageAnswer> RouteAsync(PageRequest request, CancellationToken cancellation)
    {
        var (path, query) = Split(request.Path, '?');
        return (request.Method, path.Split('/').Select(Uri.UnescapeDataString).ToArray()) switch
        {
            ("GET", [""]) => PageAnswer.Text(Ok, Html, "text/html; charset=utf-8"),
            ("GET", ["state"]) => PageAnswer.Json(board.Snapshot()),
            ("GET", ["log"]) => PageAnswer.Json(board.LogAfter(After(query))),
            ("GET", ["updates"]) => PageAnswer.Json(new PageUpdates(board.Snapshot(), board.LogAfter(After(query)))),
            ("GET", ["jobs", var id, var attempt]) when int.TryParse(attempt, out var number) => board.TodosOf(id, number) is { } todos ? PageAnswer.Json(todos) : PageAnswer.Empty(Missing),
            ("GET", ["pictures", var id]) => board.PictureOf(id) is { } png ? new PageAnswer(Ok, "image/png", png) : PageAnswer.Empty(Missing),
            ("GET", ["setup"]) when setup is not null => PageAnswer.Json(await setup.ViewAsync(cancellation)),
            ("DELETE", ["jobs", var id]) => DeleteJob(id),
            ("POST", ["engines", var plugin, "download"]) => DownloadEngine(plugin, Read<DownloadRequest>(request)?.Build),
            ("POST", ["engines", var plugin, "update"]) when setup is not null => await UpdateEngineAsync(setup, plugin, Read<UpdateRequest>(request)?.Release, cancellation),
            ("POST", ["plugins", var plugin]) when setup is not null => await TurnAsync(setup, plugin, Read<PluginRequest>(request), request.Remote, cancellation),
            ("POST", ["models", var pool, var model, "fetch"]) when setup is not null => await ChangeAsync(() => setup.FetchAsync(pool, model, Read<FetchRequest>(request)?.Version, cancellation)),
            ("POST", ["models", "remove-old"]) when setup is not null => await ChangeAsync(() => setup.RemoveOldModelsAsync(cancellation)),
            _ => PageAnswer.Empty(Missing),
        };
    }

    private PageAnswer DeleteJob(string id) => board.DeleteJob(id) switch
    {
        JobDeletion.Deleted => PageAnswer.Empty(NoContent),
        JobDeletion.InHand => PageAnswer.Text(Conflict, "The peon is on this quest: it can be deleted once it ends."),
        _ => PageAnswer.Text(Missing, $"The page keeps nothing of the quest {id}."),
    };

    private PageAnswer DownloadEngine(string plugin, string? build)
    {
        if (build is null) return PageAnswer.Text(BadRequest, "Say which build: {\"build\": name}, as JSON.");
        return board.RequestEngine(plugin, build) switch
        {
            EngineRequest.Taken => PageAnswer.Empty(Accepted),
            EngineRequest.NoSuchEngine => PageAnswer.Text(Missing, $"No plugin turned on has an engine named {plugin}."),
            _ => PageAnswer.Text(Conflict, $"The {build} build of {plugin}'s engine isn't waiting to be downloaded."),
        };
    }

    private static Task<PageAnswer> TurnAsync(ISetupActions setup, string plugin, PluginRequest? asked, bool remote, CancellationToken cancellation) => asked?.On is { } on
        ? ChangeAsync(() => setup.TurnAsync(plugin, new PluginChange(on, asked.Build, asked.Revision, asked.Warned ?? false, remote), cancellation))
        : Task.FromResult(PageAnswer.Text(BadRequest, "Say on or off: {\"on\": true}, as JSON."));

    private static Task<PageAnswer> UpdateEngineAsync(ISetupActions setup, string plugin, string? release, CancellationToken cancellation) => release is not null
        ? ChangeAsync(() => setup.UpdateEngineAsync(plugin, release, cancellation))
        : Task.FromResult(PageAnswer.Text(BadRequest, "Say which release: {\"release\": tag}, as JSON."));

    /// <summary>A change to the setup, answered: started (202) or done (200), or why it can't be made.</summary>
    private static async Task<PageAnswer> ChangeAsync(Func<Task<SetupAnswer>> change)
    {
        try
        {
            var answer = await change();
            return PageAnswer.Json(answer, answer.Started ? Accepted : Ok);
        }
        catch (SetupException refused)
        {
            return PageAnswer.Text(refused.Problem switch { SetupProblem.NotFound => Missing, SetupProblem.Stale => Stale, _ => Conflict }, refused.Message);
        }
        catch (Exception error) when (error is TaivernsException or HttpRequestException)
        {
            return PageAnswer.Text(BadGateway, $"The server didn't answer: {error.Message}");
        }
    }

    /// <summary>A request's body; null where it has none, or it isn't one.</summary>
    private static T? Read<T>(PageRequest request) where T : class
    {
        try { return request.Body?.Deserialize<T>(Wire.Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>The line a query's <c>after</c> names; 0, for all of them, where it names none.</summary>
    private static long After(string query) => query.Split('&').Select(pair => Split(pair, '=')).Where(pair => pair.Before == "after").Select(pair => long.TryParse(pair.Behind, out var number) ? number : 0).FirstOrDefault();

    private static (string Before, string Behind) Split(string text, char at) => text.IndexOf(at) is >= 0 and var index ? (text[..index], text[(index + 1)..]) : (text, "");

    private static string ReadHtml()
    {
        using var stream = typeof(PageApi).Assembly.GetManifestResourceStream("Taiverns.Worker.Page.index.html") ?? throw new InvalidOperationException("The page isn't in the worker's assembly.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed record DownloadRequest(string? Build);

    private sealed record UpdateRequest(string? Release);

    private sealed record PluginRequest(bool? On, string? Build, string? Revision, bool? Warned);

    private sealed record FetchRequest(int? Version);
}

/// <summary>The board at a glance, and the log lines a page hasn't yet.</summary>
public sealed record PageUpdates(BoardState State, IReadOnlyList<NumberedLine> Log);
