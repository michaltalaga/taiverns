// A job's files between its client and the worker (DESIGN.md, "Files"): directly when the two can connect, through the
// pool's store when they can't and the pool has one. The worker asks; the client, serving the job on its connection to
// the pool, answers through the server, which passes their signals on without reading them.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Taiverns.Client;
using Taiverns.Client.Transfer;

namespace Taiverns.Worker;

/// <summary>
/// The transfers of one attempt: getting its input files from its client, and handing its output files back. A file the
/// pool's store holds comes from there; the others come directly from the client, or, when no direct path is made, the
/// client puts them in the store first. The loot goes directly to the client, or into the store when no path is made or the
/// client is away; with no store, the worker keeps it and offers it again for a while.
/// </summary>
/// <param name="log">Where it says how the files went: the worker names the pool before each line.</param>
internal sealed class JobTransfer(Api api, Func<JsonNode, CancellationToken, Task<bool>> signal, ChannelReader<ServerMessage> heard, DirectOptions? direct, TimeSpan keepLoot, Logger log)
{
    /// <summary>How long between offers to a client that is away.</summary>
    private static readonly TimeSpan OfferAgainAfter = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Brings the files of <paramref name="hashes"/> that <paramref name="folder"/> lacks into it, by sha256. Returns how they
    /// came, or null when none had to.
    /// </summary>
    public async Task<TransferPath?> FetchInputsAsync(IReadOnlyList<string> hashes, DirectoryInfo folder, Action<string, long> progress, CancellationToken cancellation)
    {
        var missing = hashes.Distinct().Where(sha256 => !File.Exists(PathOf(folder, sha256))).ToList();
        if (missing.Count == 0) return null;

        // The store first: a client that can't hand files over directly put them there.
        missing = await FromStoreAsync(missing, folder, progress, quiet: true, cancellation);
        if (missing.Count == 0) return TransferPath.Store;

        try
        {
            if (await ConnectAsync(cancellation) is { } connection)
            {
                await using (connection)
                {
                    try
                    {
                        foreach (var sha256 in missing) await connection.GetAsync(sha256, PathOf(folder, sha256), cancellation);
                        return PathOf(connection);
                    }
                    catch (DirectRefusedException refused) { throw new PluginException($"The quest giver doesn't have the input file it named: {refused.Message}", "missingFiles", retryable: false); }
                    catch (DirectPathException lost) { log($"the direct connection to the quest giver broke off ({lost.Message}); asking for the files through the store.", Tone.Warning); }
                }
                missing = missing.Where(sha256 => !File.Exists(PathOf(folder, sha256))).ToList();
            }

            // No direct path: the client puts the files in the store, if the pool has one.
            await SendAsync(new JsonObject { ["type"] = "upload", ["files"] = new JsonArray(missing.Select(sha256 => (JsonNode)sha256).ToArray()) }, cancellation);
            var reply = await NextAsync(message => Type(message) is "uploaded" or "notUploaded", null, cancellation);
            if (reply is not ClientSignalMessage { Signal: var said } || Type(said) != "uploaded") throw new ClientAwayException();
            await FromStoreAsync(missing, folder, progress, quiet: false, cancellation);
            return TransferPath.Store;
        }
        catch (NotUploadedException refused) { throw new PluginException($"No direct path to the quest giver, and its files couldn't go through the tAIvern's store: {refused.Message}", "noDirectPath", retryable: true); }
        catch (ClientAwayException) { throw new PluginException("The quest giver went away before it handed over the input files.", "clientAway", retryable: true); }
    }

    /// <summary>Hands the loot to the client, and returns the files' hashes and how they went.</summary>
    public async Task<(List<string> Files, TransferPath? Path)> HandOverAsync(IReadOnlyList<FileInfo> loot, CancellationToken cancellation)
    {
        var hashes = new List<string>();
        foreach (var file in loot) hashes.Add(await Api.Sha256Async(file, cancellation));
        if (loot.Count == 0) return (hashes, null);

        var giveUpAt = DateTimeOffset.UtcNow + keepLoot;
        while (true)
        {
            try
            {
                if (await ConnectAsync(cancellation) is { } connection)
                {
                    await using (connection)
                    {
                        try
                        {
                            for (var index = 0; index < loot.Count; index++) await connection.PutAsync(hashes[index], loot[index].Length, loot[index].FullName, cancellation);
                            return (hashes, PathOf(connection));
                        }
                        catch (Exception error) when (error is DirectPathException or DirectRefusedException) { log($"the loot didn't go directly to the quest giver ({error.Message}); putting it in the store.", Tone.Warning); }
                    }
                }
                if (await ToStoreAsync(loot, hashes, cancellation)) return (hashes, TransferPath.Store);
                throw new PluginException("No direct path to the quest giver, and the tAIvern has no store to put the loot in.", "noDirectPath", retryable: true);
            }
            catch (ClientAwayException)
            {
                // The client is away: the store, if there is one, holds the loot for it.
                if (await ToStoreAsync(loot, hashes, cancellation)) return (hashes, TransferPath.Store);
                if (DateTimeOffset.UtcNow >= giveUpAt) throw new PluginException($"The quest giver was away for {keepLoot.TotalMinutes} minutes, and the tAIvern has no store to leave the loot in.", "clientAway", retryable: true);
                await Task.Delay(OfferAgainAfter, cancellation);
            }
        }
    }

    /// <summary>
    /// Offers the client a direct connection, and connects if it answers. Null when no path is made: the client refused, didn't
    /// answer in time, or ICE found no pair. A <see cref="ClientAwayException"/> when no client serves the job.
    /// </summary>
    private async Task<DirectConnection?> ConnectAsync(CancellationToken cancellation)
    {
        if (direct is null) return null;
        var session = Guid.NewGuid().ToString("N");
        await using var offered = await DirectConnection.OfferAsync(direct, cancellation);
        await SendAsync(new JsonObject { ["type"] = "offer", ["session"] = session, ["description"] = JsonSerializer.SerializeToNode(offered.Description, Wire.Json) }, cancellation);
        // The client gathers its own candidates before it answers, which takes about as long as a connect may.
        var reply = await NextAsync(message => Text(message, "session") == session && Type(message) is "answer" or "refused", direct.Timeout * 2, cancellation);
        if (reply is ClientAwayMessage) throw new ClientAwayException();
        if (reply is not ClientSignalMessage { Signal: var said })
        {
            log($"the quest giver didn't answer the offer of a direct connection.");
            return null;
        }
        if (Type(said) != "answer")
        {
            log($"the quest giver refused a direct connection: {Text(said, "message") ?? "it gave no reason"}");
            return null;
        }
        try
        {
            var answer = said["description"].Deserialize<DirectDescription>(Wire.Json) ?? throw new JsonException("The answer has no description.");
            var connection = await offered.ConnectAsync(answer, cancellation);
            log($"connected directly to the quest giver ({connection.Path}).");
            return connection;
        }
        catch (Exception error) when (error is DirectPathException or JsonException)
        {
            log($"no direct path to the quest giver: {error.Message}");
            return null;
        }
    }

    /// <summary>Downloads from the store each file it holds; returns those it doesn't. <paramref name="quiet"/>: a file the store lacks is no error.</summary>
    private async Task<List<string>> FromStoreAsync(IReadOnlyList<string> hashes, DirectoryInfo folder, Action<string, long> progress, bool quiet, CancellationToken cancellation)
    {
        var lacking = new List<string>();
        foreach (var sha256 in hashes)
        {
            try { await api.DownloadAsync(sha256, new FileInfo(PathOf(folder, sha256)), cancellation, bytes => progress(sha256, bytes)); }
            catch (Exception error) when (quiet && error is TaivernsException or HttpRequestException or IOException && !cancellation.IsCancellationRequested) { lacking.Add(sha256); }
        }
        return lacking;
    }

    /// <summary>Uploads the loot to the store; false when the pool has none.</summary>
    private async Task<bool> ToStoreAsync(IReadOnlyList<FileInfo> loot, IReadOnlyList<string> hashes, CancellationToken cancellation)
    {
        try
        {
            for (var index = 0; index < loot.Count; index++) await api.UploadAsync(loot[index], cancellation, hashes[index]);
            return true;
        }
        catch (TaivernsException refused) when (refused.Code == "noStore") { return false; }
    }

    private async Task SendAsync(JsonObject said, CancellationToken cancellation)
    {
        // What the client said to an earlier request, late, is no answer to this one.
        while (heard.TryRead(out _)) { }
        if (!await signal(said, cancellation)) throw new PluginException("The connection to the tAIvern dropped while the files went between the quest giver and this peon.", "disconnected", retryable: true);
    }

    /// <summary>
    /// The next of the client's signals that <paramref name="wanted"/> picks, or word that it is away. A <see cref="NotUploadedException"/>
    /// when the client couldn't upload; null if <paramref name="timeout"/> passes first.
    /// </summary>
    private async Task<ServerMessage?> NextAsync(Func<JsonNode, bool> wanted, TimeSpan? timeout, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (timeout is { } after) limit.CancelAfter(after);
        try
        {
            while (true)
            {
                var message = await heard.ReadAsync(limit.Token);
                if (message is ClientAwayMessage) return message;
                if (message is ClientSignalMessage { Signal: var said } && wanted(said))
                {
                    if (Type(said) == "notUploaded") throw new NotUploadedException(Text(said, "message") ?? "it gave no reason");
                    return message;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return null; }
    }

    private static string? Type(JsonNode said) => Text(said, "type");

    private static string? Text(JsonNode said, string name) => said is JsonObject fields && fields[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string PathOf(DirectoryInfo folder, string sha256) => Path.Combine(folder.FullName, sha256);

    private static TransferPath PathOf(DirectConnection connection) => connection.Path == DirectConnection.LocalPath ? TransferPath.Local : TransferPath.Internet;

    private sealed class ClientAwayException : Exception;

    private sealed class NotUploadedException(string message) : Exception(message);
}
