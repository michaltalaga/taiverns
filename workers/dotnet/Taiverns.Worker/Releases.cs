using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taiverns.Worker;

/// <summary>Where the newest release of taiverns itself is asked for.</summary>
public interface IReleases
{
    /// <summary>The newest release's version; null where it can't be had.</summary>
    Task<Version?> NewestAsync(CancellationToken cancellation);
}

/// <summary>
/// taiverns' releases as nuget.org lists them, which every release goes to (CONTEXT.md, decision 40), asked for at most every
/// few hours. nuget.org and not GitHub, whose API answers only so many questions an hour from one address, which the
/// machines of a cloud share.
/// </summary>
public sealed class NuGetReleases(HttpClient http, TimeProvider? time = null) : IReleases
{
    /// <summary>Where a person gets the newest release's program.</summary>
    public const string Downloads = "https://github.com/michaltalaga/taiverns/releases/latest";

    private static readonly Uri Index = new("https://api.nuget.org/v3-flatcontainer/taiverns.worker/index.json");

    /// <summary>How long an answer is used before the next is asked for, and how long after none came.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(6), AfterNoAnswer = TimeSpan.FromMinutes(10);

    /// <summary>How long an answer may take: whoever asks goes on without it then.</summary>
    private static readonly TimeSpan MostWait = TimeSpan.FromSeconds(3);

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim asking = new(1, 1);
    private Version? newest;
    private DateTimeOffset due = DateTimeOffset.MinValue;

    public async Task<Version?> NewestAsync(CancellationToken cancellation)
    {
        await asking.WaitAsync(cancellation);
        try
        {
            if (time.GetUtcNow() < due) return newest;
            var answered = await AskAsync(cancellation);
            newest = answered ?? newest;
            due = time.GetUtcNow() + (answered is null ? AfterNoAnswer : Fresh);
            return newest;
        }
        finally { asking.Release(); }
    }

    private async Task<Version?> AskAsync(CancellationToken cancellation)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        waiting.CancelAfter(MostWait);
        try
        {
            var listed = JsonNode.Parse(await http.GetStringAsync(Index, waiting.Token)) as JsonObject;
            // A version with a suffix, as a pre-release has, isn't one Version reads, and is left out.
            return (listed?["versions"] as JsonArray)?.Select(version => Version.TryParse(version?.ToString(), out var read) ? read : null).Max();
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellation.IsCancellationRequested) { return null; }
    }
}
