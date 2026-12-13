using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Taiverns.Client;

namespace Taiverns.Worker;

/// <summary>
/// What a machine keeps once it has a worker key of its own (CONTEXT.md, decision 38): the server and the key, so that
/// later `taiverns worker` alone starts its peon; and the pools its key joined then, for older copies of the worker sharing
/// the home, which read them. This one serves the pools its key has joined now, which it learns from the server (decision 60).
/// </summary>
public sealed record SavedWorker(Uri Server, string Key, IReadOnlyList<string> Pools)
{
    /// <summary>Where a machine keeps it: worker.json in the peon's home (<see cref="WorkerHome"/>), beside the folder of model files.</summary>
    public static FileInfo DefaultFile => new(Path.Combine(WorkerHome.Folder.FullName, "worker.json"));

    /// <summary>The saved worker, or null if there is none.</summary>
    public static SavedWorker? Load(FileInfo file) => File.Exists(file.FullName) ? JsonSerializer.Deserialize<SavedWorker>(File.ReadAllText(file.FullName), Wire.Json) : null;

    /// <summary>Saves it in place of what the file held, made readable by the user alone before the key goes in, where the system has Unix permissions.</summary>
    public void Save(FileInfo file)
    {
        file.Directory?.Create();
        var partial = new FileInfo($"{file.FullName}.partial");
        partial.Delete();
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(partial.FullName, options)) JsonSerializer.Serialize(stream, this, new JsonSerializerOptions(Wire.Json) { WriteIndented = true });
        partial.MoveTo(file.FullName, overwrite: true);
    }

    /// <summary>Whether two addresses are the same server: the same scheme, host and port.</summary>
    public static bool SameServer(Uri first, Uri second) => Uri.Compare(first, second, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
}

/// <summary>A pairing the server has begun: the code to show the user, and the secret the machine asks with until it is approved.</summary>
public sealed record NewPairing(string Id, string Code, string Secret, DateTimeOffset ExpiresAt);

/// <summary>
/// The two ways a machine gets a worker key of its own, with no key copied to it (CONTEXT.md, decision 38): it trades a
/// join link's code for one, or it asks to be paired and a signed-in user approves it.
/// </summary>
public static class Enrolment
{
    private const string JoinPath = "#/join/";

    /// <summary>How often a machine asks whether its pairing is approved.</summary>
    public static TimeSpan PairingPollInterval { get; } = TimeSpan.FromSeconds(3);

    /// <summary>The server and code of a join link, https://&lt;server&gt;/#/join/&lt;code&gt;; null if the text isn't one.</summary>
    public static (Uri Server, string Code)? ParseJoinLink(string link)
    {
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || !uri.Fragment.StartsWith(JoinPath, StringComparison.Ordinal)) return null;
        var code = Uri.UnescapeDataString(uri.Fragment[JoinPath.Length..]);
        return code.Length == 0 || code.Contains('/') ? null : (new Uri(uri.GetLeftPart(UriPartial.Authority)), code);
    }

    /// <summary>The address of the dashboard's page where a user approves a pairing by its code.</summary>
    public static Uri PairingPage(Uri server) => new(server, "/#/pair");

    /// <summary>Trades a join link's code, once, for a worker key named after the machine, in the account of the link's maker.</summary>
    public static async Task<SavedWorker> JoinAsync(HttpClient http, Uri server, string code, string machine, CancellationToken cancellation)
    {
        using var response = await http.PostAsJsonAsync(new Uri(server, "/join-links/use"), new UseJoinLinkRequest(code, machine), Wire.Json, cancellation);
        await Api.ThrowIfRefusedAsync(response, cancellation);
        var given = (await response.Content.ReadFromJsonAsync<WorkerKey>(Wire.Json, cancellation))!;
        return new SavedWorker(server, given.Key.Secret, given.Pools);
    }

    /// <summary>
    /// Asks the server to pair the machine, gives <paramref name="show"/> the code to show the user, then asks every
    /// <paramref name="every"/> until a user approves it, which gives its worker key in their account, for the pools they
    /// picked. A pairing that expires first throws a <see cref="TimeoutException"/>. A call that doesn't reach the server is
    /// tried again: the pairing waits for it.
    /// </summary>
    public static async Task<SavedWorker> PairAsync(HttpClient http, Uri server, string machine, Func<NewPairing, Task> show, TimeSpan every, CancellationToken cancellation)
    {
        NewPairing pairing;
        using (var response = await http.PostAsJsonAsync(new Uri(server, "/pairings"), new PairingRequest(machine), Wire.Json, cancellation))
        {
            await Api.ThrowIfRefusedAsync(response, cancellation);
            pairing = (await response.Content.ReadFromJsonAsync<NewPairing>(Wire.Json, cancellation))!;
        }
        await show(pairing);
        while (true)
        {
            await Task.Delay(every, cancellation);
            PairingStatus status;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(server, $"/pairings/{Uri.EscapeDataString(pairing.Id)}"));
                request.Headers.Authorization = new("Bearer", pairing.Secret);
                using var response = await http.SendAsync(request, cancellation);
                await Api.ThrowIfRefusedAsync(response, cancellation);
                status = (await response.Content.ReadFromJsonAsync<PairingStatus>(Wire.Json, cancellation))!;
            }
            catch (Exception error) when (error is HttpRequestException || error is TaivernsException { Status: >= HttpStatusCode.InternalServerError })
            {
                continue;
            }
            if (status is { State: "approved", Key: { } key, Pools: { } pools }) return new SavedWorker(server, key.Secret, pools);
            if (status.State != "waiting") throw new TimeoutException("The pairing expired before anyone approved it. Start the peon again for a new code.");
        }
    }

    private sealed record UseJoinLinkRequest(string Code, string Machine);

    private sealed record PairingRequest(string Machine);

    private sealed record GivenKey(string Secret);

    private sealed record WorkerKey(GivenKey Key, IReadOnlyList<string> Pools);

    private sealed record PairingStatus(string State, GivenKey? Key, IReadOnlyList<string>? Pools);
}
