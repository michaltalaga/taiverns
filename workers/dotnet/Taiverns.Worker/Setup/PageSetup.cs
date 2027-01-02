using Taiverns.Worker.Engines;
using Taiverns.Worker.Page;

namespace Taiverns.Worker.Setup;

/// <summary>What the peon's page can change of the peon's setup, and the setup view it shows (CONTEXT.md, decision 48).</summary>
public interface ISetupActions
{
    Task<SetupView> ViewAsync(CancellationToken cancellation);

    /// <summary>
    /// Turns a plugin off, or starts turning it on: its engine downloads first, if it isn't on the machine, with how it goes on
    /// the board. Throws <see cref="SetupException"/> for a change that can't be made, as where the plugin is no longer as the
    /// change says it was shown, or an unsafe one turned on from the dashboard.
    /// </summary>
    Task<SetupAnswer> TurnAsync(string plugin, PluginChange change, CancellationToken cancellation);

    /// <summary>
    /// Starts moving a plugin's engine to a newer release, which the setup view offered, with how its download goes on the board. Throws
    /// <see cref="SetupException"/> where that release isn't offered any more.
    /// </summary>
    Task<SetupAnswer> UpdateEngineAsync(string plugin, string release, CancellationToken cancellation);

    /// <summary>Starts fetching a model version ahead of its quests, the model's current one unless named, with how it goes on the board.</summary>
    Task<SetupAnswer> FetchAsync(string pool, string model, int? version, CancellationToken cancellation);

    /// <summary>
    /// Deletes the files in the cache that no model of the peon's tAIverns needs as it is now, as the setup view counts them. Throws
    /// <see cref="SetupException"/> while what is old can't be told.
    /// </summary>
    Task<SetupAnswer> RemoveOldModelsAsync(CancellationToken cancellation);
}

/// <summary>
/// A plugin turned on or off on the page: the build of its engine, null for the one for this machine; how the plugin was chosen
/// when the page showed it, null for a change made whatever it is now; whether the person was told why it is unsafe, and turned it
/// on all the same; and whether the page was open on the dashboard rather than on the peon's machine.
/// </summary>
public sealed record PluginChange(bool On, string? Build = null, string? Revision = null, bool Warned = false, bool Remote = false);

/// <summary>What became of a change asked for on the page: done already, or started, with a few words on it.</summary>
public sealed record SetupAnswer(bool Started, string Message);

/// <summary>
/// The page's changes to the peon's setup, made in the process that serves the page: the watchdog's, whose follower then
/// starts the peon again with the plugins now on, or the peon's own under <c>--no-watchdog</c>. A click on the page is the
/// person's yes to a download, whose size the page showed on the button.
/// </summary>
/// <param name="running">The plugins the running peon runs, or null where that isn't known.</param>
/// <param name="engineSetup">Gets an engine ready, showing how it goes on the board.</param>
/// <param name="stopping">Stops what the page started, as the peon's process stops.</param>
public sealed class PageSetup(PeonSetup setup, StatusBoard board, Func<IReadOnlySet<string>?> running, SetupApplies applies, EngineSetup engineSetup, Logger log, CancellationToken stopping) : ISetupActions
{
    /// <summary>How often a fetch's progress goes to the board at most.</summary>
    public TimeSpan ProgressEvery { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Shows how each fetch goes elsewhere too, as at the terminal, as often as on the board.</summary>
    public Action<FetchState>? Progress { get; init; }

    public Task<SetupView> ViewAsync(CancellationToken cancellation) => setup.ViewAsync(running(), applies, cancellation, FilesInUse);

    private IReadOnlyList<string> FilesInUse => board.Snapshot().Worker?.FilesInUse ?? [];

    public async Task<SetupAnswer> RemoveOldModelsAsync(CancellationToken cancellation)
    {
        var freed = await setup.RemoveOldModelsAsync(FilesInUse, cancellation);
        log($"Old model files were removed on the peon's page: {Words.Bytes(freed)} freed.");
        return new SetupAnswer(false, $"{Words.Bytes(freed)} freed.");
    }

    public async Task<SetupAnswer> TurnAsync(string plugin, PluginChange change, CancellationToken cancellation)
    {
        var when = applies == SetupApplies.OnceIdle ? $"the peon starts again {(change.On ? "with" : "without")} it once its job is done" : "it applies the next time the peon starts";
        if (!change.On)
        {
            setup.TurnOff(plugin, change.Revision);
            log($"{plugin} was turned off on the peon's page: {when}.");
            return new SetupAnswer(false, $"{plugin} is off: {when}.");
        }
        if (change.Remote && setup.Plugin(plugin)?.Unsafe is not null) throw new SetupException(UnsafePlugins.OnlyHere, SetupProblem.Refused);
        // What can't be done fails before anything downloads, and is answered at once.
        var turning = setup.TurnOnAsync(plugin, change.Build, null, engineSetup, approved: true, stopping, change.Revision, change.Warned);
        if (turning.IsFaulted) await turning;
        log($"{plugin} was turned on on the peon's page.");
        SayOnceDone(turning, $"{plugin} is on: {when}.", $"{plugin} stays off");
        return new SetupAnswer(true, turning.IsCompleted ? $"{plugin} is on: {when}." : $"Getting {plugin}'s engine ready; {when}.");
    }

    public async Task<SetupAnswer> UpdateEngineAsync(string plugin, string release, CancellationToken cancellation)
    {
        var when = applies == SetupApplies.OnceIdle ? "the peon starts again with it once its job is done" : "the peon uses it the next time it starts";
        var updating = setup.UpdateEngineAsync(plugin, release, engineSetup, stopping);
        if (updating.IsFaulted) await updating;
        log($"{plugin}: the update of its engine to {release} was started on the peon's page.");
        SayOnceDone(updating, $"{plugin}'s engine {release} is here: {when}.", $"{plugin} keeps the engine it has");
        return new SetupAnswer(true, $"Getting {plugin}'s engine {release}; {when}.");
    }

    /// <summary>Logs how a change that waits for an engine ended: <paramref name="done"/>, or that <paramref name="otherwise"/>, and why.</summary>
    private void SayOnceDone(Task<bool> changing, string done, string otherwise) => _ = Task.Run(async () =>
    {
        try
        {
            if (await changing) log(done, Tone.Good);
            else log($"{otherwise}: its engine didn't come.", Tone.Warning);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception error) when (error is SetupException or EngineException or IOException) { log($"{otherwise}: {error.Message}", Tone.Error); }
    }, CancellationToken.None);

    private int started;

    /// <summary>How many fetches ahead have started, from the page or not: a question at the terminal ends at one it didn't ask for.</summary>
    public int Started => Volatile.Read(ref started);

    public Task<SetupAnswer> FetchAsync(string pool, string model, int? version, CancellationToken cancellation) => FetchAsync(pool, model, version, "as asked on the peon's page", cancellation);

    /// <summary>
    /// Starts fetching a model version ahead, the current one where <paramref name="version"/> is null, and shows it on the
    /// page as it goes; the log says it was <paramref name="asked"/>.
    /// </summary>
    public async Task<SetupAnswer> FetchAsync(string pool, string model, int? version, string asked, CancellationToken cancellation)
    {
        var found = await setup.FindVersionAsync(pool, model, version, cancellation);
        var label = setup.Label(pool);
        var size = SetupPlanner.SizeOf(found);
        var since = DateTimeOffset.UtcNow;
        var shown = DateTimeOffset.MinValue;
        void Show(long bytes, FetchPhase phase, string? error = null)
        {
            var state = new FetchState(pool, found.Name, found.Version, size, bytes, phase, since, error);
            board.Fetch(state);
            Progress?.Invoke(state);
        }
        var got = 0L;
        var fetching = setup.FetchAsync(pool, found, bytes =>
        {
            got = bytes;
            if (DateTimeOffset.UtcNow - shown < ProgressEvery && bytes < size) return;
            shown = DateTimeOffset.UtcNow;
            Show(bytes, FetchPhase.Fetching);
        }, stopping, () => FilesInUse);
        // A refusal is the answer; a download that failed at once is shown as failed, as one that fails later is.
        if (fetching.IsFaulted && fetching.Exception?.InnerException is SetupException) await fetching;
        Interlocked.Increment(ref started);
        log($"{label}: fetching {found.Name}@{found.Version} ahead, {Words.Bytes(size)}, {asked}.");
        _ = Task.Run(async () =>
        {
            try
            {
                await fetching;
                Show(size, FetchPhase.Done);
                log($"{label}: {found.Name}@{found.Version} is in the cache.");
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or CacheFullException or Client.TaivernsException or SetupException or TaskCanceledException)
            {
                Show(got, FetchPhase.Failed, error.Message);
                log($"{label}: {found.Name}@{found.Version} didn't come: {error.Message}", Tone.Error);
            }
        }, CancellationToken.None);
        return new SetupAnswer(true, $"Fetching {found.Name}@{found.Version}, {Words.Bytes(size)}.");
    }
}
