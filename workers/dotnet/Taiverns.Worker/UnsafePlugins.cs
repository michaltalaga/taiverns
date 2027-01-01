using Taiverns.Client;

namespace Taiverns.Worker;

/// <summary>
/// What holds for every plugin that is unsafe (<see cref="IPlugin.Unsafe"/>), whatever its reason (CONTEXT.md, decision 88): a
/// person turns it on, at the peon's own machine, having been told why it is unsafe; and it takes jobs only from private pools
/// that the peon's own user owns, where that user alone decides who posts.
/// </summary>
public static class UnsafePlugins
{
    /// <summary>The rule, for people, after a plugin's own reason.</summary>
    public const string Rule = "It takes quests only from private tAIverns that you own, so add only people you trust to those.";

    /// <summary>Why one isn't turned on from the dashboard.</summary>
    public const string OnlyHere = "It is unsafe, so it can be turned on only at the computer the peon runs on: on the peon's page there, or with taiverns worker plugin on.";

    /// <summary>All a person is told before they turn it on: the plugin's own reason, and the rule. Null for a safe plugin.</summary>
    public static string? Warning(IPlugin plugin) => plugin.Unsafe is { } why ? $"{why} {Rule}" : null;

    /// <summary>
    /// Whether an unsafe plugin may take the jobs of the pool <paramref name="api"/> asks about: it is private, and its owner is the
    /// user whose key the worker has. A server that doesn't say is taken as a no.
    /// </summary>
    internal static async Task<bool> MayServeAsync(Api api, CancellationToken cancellation)
    {
        try
        {
            var me = await api.SendAsync<KeyOwner>(HttpMethod.Get, "/me", null, cancellation);
            var pool = await api.SendAsync<OwnedPool>(HttpMethod.Get, api.PoolPath(), null, cancellation);
            return pool is { Public: false, OwnerAccountId: { } owner } && owner == me.Account?.Id;
        }
        catch (Exception error) when (error is TaivernsException or HttpRequestException || error is TaskCanceledException && !cancellation.IsCancellationRequested) { return false; }
    }

    private sealed record KeyOwner(KeyAccount? Account);

    private sealed record KeyAccount(string? Id);

    private sealed record OwnedPool(string? OwnerAccountId, bool? Public);
}
