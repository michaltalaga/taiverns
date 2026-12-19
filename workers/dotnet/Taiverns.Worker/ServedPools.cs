using Taiverns.Client;

namespace Taiverns.Worker;

/// <summary>
/// The pools a peon's key has joined, which it serves, as the server says them in <c>GET /me</c> (CONTEXT.md, decision 60):
/// nothing on the machine chooses them. The peon reads them when it starts, and its page and commands when they show its tAIverns.
/// </summary>
public static class ServedPools
{
    /// <summary>What the peon says while its key serves no pool.</summary>
    public const string None = "This peon serves no tAIvern yet: add it to one on that tAIvern's Peons tab, on the dashboard. It starts taking its quests within a minute, with no new command.";

    /// <summary>What the peon says when the server refuses its key.</summary>
    public const string Refused = "The server refused this peon's key: it was revoked, or its user deleted. Join again with a new link, or pair the machine again.";

    /// <summary>The pools the key serves. Throws <see cref="TaivernsException"/> when the server refuses it (code <c>unauthorized</c>), and <see cref="HttpRequestException"/> when it doesn't answer.</summary>
    public static async Task<IReadOnlyList<string>> ReadAsync(Uri server, string key, HttpClient http, CancellationToken cancellation) =>
        (await new Api(server, "", key, http).SendAsync<KeyPools>(HttpMethod.Get, "/me", null, cancellation)).Pools;

    /// <summary>
    /// Why the server didn't say which pools the key serves, for a line that goes on to give the error: the peon couldn't reach
    /// it, as when the network or the name lookup fails; it didn't answer in time; or it answered with an error.
    /// </summary>
    public static string Unanswered(Exception error) => error switch
    {
        HttpRequestException => "The peon couldn't reach the server",
        TaskCanceledException => "The server didn't answer in time",
        _ => "The server answered with an error when asked which tAIverns this peon serves",
    };

    /// <summary>Whether the server refused the key itself, as for one revoked, rather than failing to answer.</summary>
    public static bool IsRefusal(Exception error) => error is TaivernsException { Code: "unauthorized" };

    /// <summary>The tAIvern's name, for people to read (<c>GET /pools/{pool}</c>); null when the server doesn't say it, and the tAIvern is shown by its id.</summary>
    internal static async Task<string?> NameAsync(Api api, CancellationToken cancellation)
    {
        try { return (await api.SendAsync<NamedPool>(HttpMethod.Get, api.PoolPath(), null, cancellation)).Name; }
        catch (Exception error) when (error is TaivernsException or HttpRequestException || error is TaskCanceledException && !cancellation.IsCancellationRequested) { return null; }
    }

    /// <summary>How a line names a tAIvern: by its name, or by its id where its name isn't known.</summary>
    public static string Label(string pool, string? name) => name ?? pool;

    /// <summary>How a line names a tAIvern where its id is wanted too, as the first time a log names it, or for the command line, which takes the id: its name, with its id.</summary>
    public static string FullLabel(string pool, string? name) => name is null ? pool : $"{name} ({pool})";

    private sealed record KeyPools(IReadOnlyList<string> Pools);
}
