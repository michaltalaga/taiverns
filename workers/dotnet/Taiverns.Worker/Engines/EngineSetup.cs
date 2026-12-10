using System.Diagnostics;

namespace Taiverns.Worker.Engines;

/// <summary>
/// A plugin's engine as the worker gets it, for the command line and the peon's page: the build chosen and why, the smaller
/// builds offered instead, and how getting it goes. <see cref="Build"/> is null for a build of the person's own, in
/// <see cref="Folder"/>, and where no build fits the machine, which <see cref="Error"/> then says. <see cref="Asked"/>: the
/// command line asks for a yes too.
/// </summary>
public sealed record EngineState(string Plugin, string Engine, string Release, EngineOffer? Build, string Why, EnginePhase Phase, DateTimeOffset Since, IReadOnlyList<EngineOffer> Others, bool Asked = false, long? Bytes = null, string? Folder = null, string? Error = null);

/// <summary>A build, as the page offers it: its name, its few words, and how much there is to download.</summary>
public sealed record EngineOffer(string Name, string Label, long Size)
{
    public static EngineOffer Of(EngineBuild build) => new(build.Name, build.Label, build.Size);
}

/// <summary>Where a yes to an engine's download comes from besides the command line: the peon's page.</summary>
public interface IEngineRequests
{
    /// <summary>Waits until a download of one of the plugin's builds is asked for, and gives the build's name.</summary>
    Task<string> RequestedAsync(string plugin, CancellationToken cancellation);
}

/// <summary>An engine ready in its folder: a published build, or one of the person's own (no build).</summary>
public sealed record ReadyEngine(DirectoryInfo Folder, EngineBuild? Build);

/// <summary>
/// Gets a plugin's engine ready before the peon starts (CONTEXT.md, decision 41): the build already on the machine, or,
/// once someone says yes, downloaded, checked and unpacked. A yes comes from the command line, which always asks and says how
/// big the download is, from the peon's page, or from <c>--yes</c>; without a terminal it is never asked for there. A
/// download that fails is offered again; under <c>--yes</c> alone it is tried again by itself, waiting longer each time.
/// </summary>
/// <param name="log">The lines the person reads, one step each.</param>
/// <param name="show">Each change of the engine's state, for the page and the command line's progress.</param>
public sealed class EngineSetup(EngineStore store, HttpClient http, Action<string> log, Action<EngineState> show)
{
    /// <summary>Asks a question at the terminal and gives the line typed; null where there is no terminal.</summary>
    public Func<string, CancellationToken, Task<string>>? Ask { get; init; }

    /// <summary>The peon's page, which can say yes too; null without one.</summary>
    public IEngineRequests? Page { get; init; }

    public Uri? PageUrl { get; init; }

    /// <summary>Download without asking: <c>--yes</c>.</summary>
    public bool Yes { get; init; }

    /// <summary>How long to wait before trying a failed download again by itself, by how many failed in a row.</summary>
    public Func<int, TimeSpan> RetryAfter { get; init; } = failures => TimeSpan.FromSeconds(Math.Min(300, 10 * Math.Pow(2, failures - 1)));

    /// <summary>How often a download's progress is shown at most.</summary>
    public TimeSpan ProgressEvery { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a download may go without a byte before it is given up on.</summary>
    public TimeSpan StallAfter { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The chosen build's folder, once it is on the machine; null when no build fits the machine, or its download was turned
    /// down, and the plugin stays off. <paramref name="approved"/>: the person already said yes to the chosen build's
    /// download, as when they turned the plugin on, having seen its size; a download that fails is still offered again.
    /// </summary>
    public async Task<ReadyEngine?> ReadyAsync(string plugin, EngineRelease release, EngineChoice choice, CancellationToken stop, bool approved = false)
    {
        EngineState State(EngineBuild? build, EnginePhase phase, IEnumerable<EngineBuild>? others = null, long? bytes = null, string? folder = null, string? error = null) =>
            new(plugin, release.Engine, release.Tag, build is null ? null : EngineOffer.Of(build), choice.Why, phase, DateTimeOffset.UtcNow, (others ?? []).Select(EngineOffer.Of).ToList(), Ask is not null, bytes, folder, error);

        if (choice.Build is not { } build)
        {
            log($"{plugin} stays off: {choice.Why}.");
            show(State(null, EnginePhase.Failed, error: choice.Why));
            return null;
        }
        if (store.Find(plugin, release, build) is { } found)
        {
            log($"{plugin} runs on {release.Engine} {release.Tag}: the {build.Label} build, {choice.Why}. It is in {found.FullName}.");
            show(State(build, EnginePhase.Ready, folder: found.FullName));
            return new ReadyEngine(found, build);
        }

        var here = store.Downloaded(plugin, build);
        log($"{plugin} runs on {release.Engine} {release.Tag}: the {build.Label} build, {choice.Why}.\nIt isn't on this machine yet: {Words.Bytes(build.Size)} to download{Includes(build)}{(here > 0 ? $"; {Words.Bytes(here)} of it came before, and the download goes on from there" : "")}.");
        if (!approved && Ask is null && !Yes && Page is not null) log($"Waiting for a yes: start the download on the peon's page{(PageUrl is null ? "" : $", {PageUrl}")}, or start taiverns worker with --yes.");
        string? failure = null;
        for (var failures = 0; ; )
        {
            var offered = new[] { build }.Concat(choice.Others).ToList();
            show(State(build, failure is null ? EnginePhase.Waiting : EnginePhase.Failed, choice.Others, bytes: store.Downloaded(plugin, build) is > 0 and var came ? came : null, error: failure));
            var answer = approved && failures == 0 ? build : await AnswerAsync(plugin, offered, failures, stop);
            if (answer is null)
            {
                log($"Not downloaded: {plugin} stays off. Start taiverns worker again to download it.");
                show(State(build, EnginePhase.Declined, choice.Others));
                return null;
            }
            build = answer;
            // A download that stops coming without breaking off is given up on, and offered again.
            using var stalled = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var got = 0L;
            try
            {
                var clock = Stopwatch.StartNew();
                TimeSpan? shown = null;
                long? shownBytes = null;
                var downloading = build;
                stalled.CancelAfter(StallAfter);
                var folder = await store.InstallAsync(plugin, release, build, http, bytes =>
                {
                    stalled.CancelAfter(StallAfter);
                    got = bytes;
                    if (bytes == shownBytes || shown is { } last && clock.Elapsed - last < ProgressEvery && bytes < downloading.Size) return;
                    shown = clock.Elapsed;
                    shownBytes = bytes;
                    show(State(downloading, EnginePhase.Downloading, bytes: bytes));
                }, () =>
                {
                    stalled.CancelAfter(Timeout.InfiniteTimeSpan);
                    log($"Downloaded in {Words.Duration(clock.Elapsed)}, and it matches its sha256. Unpacking it.");
                    show(State(downloading, EnginePhase.Unpacking, bytes: downloading.Size));
                }, stalled.Token);
                log($"Unpacked into {folder.FullName}.");
                show(State(build, EnginePhase.Ready, folder: folder.FullName));
                return new ReadyEngine(folder, build);
            }
            catch (Exception error) when (!stop.IsCancellationRequested && (error is HttpRequestException or IOException or UnauthorizedAccessException or EngineException or InvalidDataException || error is OperationCanceledException && stalled.IsCancellationRequested))
            {
                failures++;
                failure = error is OperationCanceledException ? $"The download stalled: nothing came for {Words.Duration(StallAfter)}." : error.Message;
                log($"The download failed: {failure}");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                log($"Stopped, with {Words.Bytes(got)} of {Words.Bytes(build.Size)} downloaded: the download goes on from there next time.");
                throw;
            }
        }
    }

    /// <summary>
    /// The build to download, or null for none: the first answer from the terminal, the page or, under --yes, from itself
    /// (at once the first time, after a while once a download failed).
    /// </summary>
    private async Task<EngineBuild?> AnswerAsync(string plugin, IReadOnlyList<EngineBuild> offered, int failures, CancellationToken stop)
    {
        if (Yes && failures == 0)
        {
            log("Downloading it, as --yes says.");
            return offered[0];
        }
        using var answered = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var waits = new List<Task<EngineBuild?>>();
        Task<EngineBuild?>? fromPage = null;
        if (Ask is { } ask) waits.Add(FromTerminalAsync(ask, offered, failures > 0, answered.Token));
        if (Page is { } page) waits.Add(fromPage = FromPageAsync(page, plugin, offered, answered.Token));
        if (Yes)
        {
            var wait = RetryAfter(failures);
            log($"Trying again in {Words.Duration(wait)}.");
            waits.Add(Task.Delay(wait, answered.Token).ContinueWith(_ => (EngineBuild?)offered[0], answered.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default));
        }
        if (waits.Count == 0) throw new EngineException("There is nobody to say yes to the download: no terminal to ask at, and no page. Start taiverns worker with --yes, or give a build of your own with --engine.");
        var first = await Task.WhenAny(waits);
        await answered.CancelAsync();
        foreach (var other in waits.Where(wait => wait != first)) _ = other.ContinueWith(ended => ended.Exception, TaskScheduler.Default);
        stop.ThrowIfCancellationRequested();
        var answer = await first;
        if (first == fromPage && answer is not null) log($"The download was started on the peon's page: the {answer.Label} build.");
        return answer;
    }

    private static async Task<EngineBuild?> FromTerminalAsync(Func<string, CancellationToken, Task<string>> ask, IReadOnlyList<EngineBuild> offered, bool again, CancellationToken cancellation)
    {
        var keys = Keys(offered);
        var others = string.Concat(offered.Skip(1).Select(build => $", [{keys[build]}] the {build.Label} build instead, {Words.Bytes(build.Size)}"));
        var question = again ? $"Try again? [Y]es{others}, [n]o: " : $"Download it now? [Y]es{others}, [n]o: ";
        while (true)
        {
            var answer = (await ask(question, cancellation)).Trim().ToLowerInvariant();
            if (answer is "" or "y" or "yes") return offered[0];
            if (answer is "n" or "no") return null;
            if (offered.FirstOrDefault(build => keys.GetValueOrDefault(build) == answer || build.Name == answer) is { } other) return other;
            question = $"Answer y{string.Concat(offered.Skip(1).Select(build => $", {keys[build]}"))} or n: ";
        }
    }

    private static async Task<EngineBuild?> FromPageAsync(IEngineRequests page, string plugin, IReadOnlyList<EngineBuild> offered, CancellationToken cancellation)
    {
        while (true)
        {
            var name = await page.RequestedAsync(plugin, cancellation);
            if (offered.FirstOrDefault(build => build.Name == name) is { } build) return build;
        }
    }

    /// <summary>The key that picks each build offered instead of the first: the first letter of its name that isn't y or n or taken, else a digit.</summary>
    private static Dictionary<EngineBuild, string> Keys(IReadOnlyList<EngineBuild> offered)
    {
        var keys = new Dictionary<EngineBuild, string>();
        var taken = new HashSet<string> { "y", "n" };
        foreach (var (build, index) in offered.Skip(1).Select((build, index) => (build, index)))
        {
            var key = build.Name.Select(letter => char.ToLowerInvariant(letter).ToString()).FirstOrDefault(letter => char.IsLetter(letter[0]) && !taken.Contains(letter)) ?? (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            taken.Add(key);
            keys[build] = key;
        }
        return keys;
    }

    /// <summary>What comes in the download besides the engine, worth saying.</summary>
    private static string Includes(EngineBuild build) => build.Backend == EngineBackend.Cuda && build.Archives.Count > 1 ? ", NVIDIA's CUDA runtime included" : "";
}

/// <summary>The engine options of the command line, <c>--engine</c> and <c>--engine-build</c>, which each give a value for a plugin.</summary>
public static class EngineOptions
{
    /// <summary>
    /// Each value by plugin: <c>&lt;plugin&gt;=&lt;value&gt;</c>, or a bare value for the one plugin turned on that has an engine.
    /// Throws <see cref="EngineException"/> for a bare value where none or several have one.
    /// </summary>
    public static IReadOnlyDictionary<string, string> PerPlugin(string option, IEnumerable<string> values, IReadOnlyList<string> plugins)
    {
        var given = new Dictionary<string, string>();
        foreach (var value in values)
        {
            var equals = value.IndexOf('=');
            if (equals > 0 && plugins.Contains(value[..equals])) given[value[..equals]] = value[(equals + 1)..];
            else if (plugins.Count == 1) given[plugins[0]] = value;
            else throw new EngineException(plugins.Count == 0 ? $"{option} gives an engine, but no plugin turned on has one: turn one on with --plugin." : $"{option} takes <plugin>=<value> when several plugins have an engine ({string.Join(", ", plugins)}).");
        }
        return given;
    }
}

/// <summary>Sizes and times in words, as the peon's page writes them.</summary>
public static class Words
{
    public static string Bytes(long count)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = count;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{count} bytes" : $"{value.ToString(value < 10 ? "0.##" : value < 100 ? "0.#" : "0", System.Globalization.CultureInfo.InvariantCulture)} {units[unit]}";
    }

    /// <summary>An engine's devices, as it lists them: their names, with what each is where it says.</summary>
    public static string Devices(LoadedEngine loaded) => loaded.Devices.Count == 0 ? "no devices it lists" : string.Join(", ", loaded.Devices.Select(device => device.Description is "" || device.Description == device.Name ? device.Name : $"{device.Name} ({device.Description})"));

    public static string Duration(TimeSpan time)
    {
        var seconds = (int)Math.Max(0, Math.Round(time.TotalSeconds));
        if (seconds < 60) return $"{seconds} s";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes} min {seconds % 60} s";
        return $"{minutes / 60} h {minutes % 60} min";
    }
}
