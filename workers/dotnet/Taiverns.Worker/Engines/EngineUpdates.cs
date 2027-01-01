using System.Collections.Concurrent;
using System.Text.Json;
using Taiverns.Client;

namespace Taiverns.Worker.Engines;

/// <summary>
/// The newest releases of the engines that are published apart from the worker (<see cref="IUpdatedEngine"/>; CONTEXT.md, decision 89),
/// asked for as the peon's setup is shown, and at most every few hours. Nothing is downloaded: a person says yes to an update.
/// </summary>
public sealed class EngineUpdates(HttpClient http, TimeProvider? time = null)
{
    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim asking = new(1, 1);
    private readonly ConcurrentDictionary<string, Heard> heard = new();

    /// <summary>How long an answer is used before the next is asked for, and how long after none came.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(6), AfterNoAnswer = TimeSpan.FromMinutes(10);

    /// <summary>How long an answer may take: the setup is shown without it then.</summary>
    private static readonly TimeSpan MostWait = TimeSpan.FromSeconds(5);

    /// <summary>The release a plugin's engine is of: the one kept with the plugin, where this plugin can use it; for a plugin that is off, the <paramref name="newest"/> known; else the one the worker was built with.</summary>
    public static PublishedEngine InUse(IUpdatedEngine plugin, ChosenPlugin? chosen, PublishedEngine? newest = null) =>
        chosen is null ? newest ?? plugin.BuiltWith
        : chosen.Release is { } kept && Usable(plugin, kept) ? kept
        : plugin.BuiltWith;

    /// <summary>The release of any plugin's engine, with its builds: the one <see cref="InUse"/>, or the one the plugin names.</summary>
    public static EngineRelease ReleaseOf(IEnginePlugin plugin, ChosenPlugin? chosen, PublishedEngine? newest = null) =>
        plugin is IUpdatedEngine updated ? updated.ReleaseOf(InUse(updated, chosen, newest)) ?? plugin.Release : plugin.Release;

    /// <summary>The newest release this plugin can use, as last heard; null where none was.</summary>
    public PublishedEngine? Newest(IEnginePlugin plugin) => heard.GetValueOrDefault(PluginNames.Of(plugin))?.Newest;

    /// <summary>The release to offer a plugin that is on, in place of the one it uses: a newer one; null where there is none, or its engine is the person's own.</summary>
    public PublishedEngine? UpdateOf(IEnginePlugin plugin, ChosenPlugin? chosen) =>
        plugin is IUpdatedEngine updated && chosen is { Engine: null } && Newest(plugin) is { } newest && newest.IsNewerThan(InUse(updated, chosen)) ? newest : null;

    /// <summary>Asks for the newest release of each of these plugins' engines, where the last answer is old. One that can't be had leaves what was heard before.</summary>
    public async Task AskAsync(IEnumerable<IUpdatedEngine> plugins, CancellationToken cancellation)
    {
        await asking.WaitAsync(cancellation);
        try { await Task.WhenAll(plugins.Where(IsDue).Select(plugin => AskAsync(plugin, cancellation))); }
        finally { asking.Release(); }
    }

    private bool IsDue(IUpdatedEngine plugin) => !heard.TryGetValue(PluginNames.Of(plugin), out var last) || time.GetUtcNow() >= last.Due;

    private async Task AskAsync(IUpdatedEngine plugin, CancellationToken cancellation)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        waiting.CancelAfter(MostWait);
        var (newest, next) = (Newest(plugin), AfterNoAnswer);
        try
        {
            using var request = EngineStore.Request(plugin.NewestRelease);
            using var response = await http.SendAsync(request, waiting.Token);
            response.EnsureSuccessStatusCode();
            next = Fresh;
            if (JsonSerializer.Deserialize<PublishedEngine>(await response.Content.ReadAsStringAsync(waiting.Token), Wire.Json) is { } published && Usable(plugin, published)) newest = published;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellation.IsCancellationRequested) { }
        heard[PluginNames.Of(plugin)] = new Heard(newest, time.GetUtcNow() + next);
    }

    private static bool Usable(IUpdatedEngine plugin, PublishedEngine published) => published.IsWhole() && plugin.ReleaseOf(published) is not null;

    private sealed record Heard(PublishedEngine? Newest, DateTimeOffset Due);
}
