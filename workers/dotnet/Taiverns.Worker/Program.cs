// The command, taiverns:
//   taiverns worker join https://…/#/join/<code> [--plugin …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
//   taiverns worker [--server https://…] [--key … --pool … [--pool …]] [--plugin …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
//     the engine options: [--yes] [--engine-build [<plugin>=]<build>] [--engine [<plugin>=]<folder>]
//   taiverns engine check <folder> [--plugin <name>]
//   taiverns model add-hf --server … --key … --pool … --name <model> --repo <org/name> [--revision <rev>] --file <role>=<path in the repo> … --plugin <name> [--plugin-version <v>] --kind <kind> … [--licence <licence>]
//   taiverns model add-local --server … --key … --pool … --name <model> --file <role>=<local path> … --plugin <name> [--plugin-version <v>] --kind <kind> … [--licence <licence>]
// The worker runs with a worker key, which reaches its machine in one of three ways (CONTEXT.md, decision 38): a join link,
// which taiverns worker join trades once for a key of its own; pairing, which taiverns worker --server with no key asks
// for, showing a code that a signed-in user approves; or --key, for Docker and scripts. The first two keep the key, the
// server and the pools in taiverns/worker.json in the user's local application data, and from then on taiverns worker
// alone starts the peon. Models are added with the tAIvern's owner's account key or one of the owner's quest giver keys: a
// peon's key adds none, since a peon only reports what it has and runs what it is given. The key may come from
// TAIVERNS_KEY instead, which keeps it out of the list of processes; a Hugging Face token, for gated or private models,
// from HF_TOKEN.
// By default taiverns worker is the peon's watchdog: it runs the peon as a child process, started with --watched, and starts
// it again whenever it crashes. --no-watchdog runs the peon in this process, for a machine where the system restarts it.
// The peon's page, at http://localhost:8790 unless --ui-port gives another port and off with --no-ui, is served by the
// watchdog, so that it outlives the peon's crashes. It listens on localhost, unless --ui-address, or TAIVERNS_UI_ADDRESS,
// gives another address: 0.0.0.0 in the Docker image, whose port the host forwards to its own localhost. The peon tells it
// what it does over a pipe the watchdog names to it with --status-pipe. Under --no-watchdog the peon serves its page itself.
// A plugin with a native engine needs it on the machine before the peon starts (CONTEXT.md, decision 41). The worker
// chooses the build of the release the plugin names for the GPUs it finds, says which and why and how big it is, and
// downloads it once someone says yes: at the command line, which always asks, on the peon's page, or with --yes. The
// watchdog gets it ready, so that a crash never asks again, and names it to the peon with --engine-build; the peon loads it.
// --engine-build asks for another build of the release; --engine, or TAIVERNS_ENGINE, gives a build of one's own, at one's
// own risk. taiverns engine check loads a folder's engine as the plugin would, and says what it found.
// --models names a folder of model files already on the machine, once for each: the peon uses a file there in place of
// downloading one of the same sha256, hashing those of the size it needs once (CONTEXT.md, decision 42).

using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Page;
using Taiverns.Worker.Plugins;

var usage = $"""
    Usage:
      taiverns worker join <join link> [--plugin <name> …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
      taiverns worker [--server <url>] [--plugin <name> …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
      taiverns worker --server <url> --key <worker key> --pool <pool> [--pool <pool> …] [--plugin <name> …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
        engine options: [--yes] [--engine-build [<plugin>=]<build>] [--engine [<plugin>=]<folder>]
      taiverns engine check <folder> [--plugin <name>]
      taiverns model add-hf --server <url> --key <the owner's account or quest giver key> --pool <pool> --name <model> --repo <org/name> [--revision <rev>] --file <role>=<path in the repo> … --plugin <name> [--plugin-version <v>] --kind <kind> … [--licence <licence>]
      taiverns model add-local --server <url> --key <the owner's account or quest giver key> --pool <pool> --name <model> --file <role>=<local file> … --plugin <name> [--plugin-version <v>] --kind <kind> … [--licence <licence>]
    taiverns worker join trades a tAIvern's join link for a worker key of this machine's own. taiverns worker --server <url>,
    with no key, pairs this machine instead: a signed-in user approves the code it shows. Either way the key, the server and
    the pools are kept in {SavedWorker.DefaultFile.FullName}, and from then on taiverns worker alone starts the peon.
    The key may also come from TAIVERNS_KEY; a Hugging Face token from HF_TOKEN.
    The peon's page is at http://localhost:<ui port>, 8790 unless --ui-port gives another; --no-ui turns it off.
    --ui-address, or TAIVERNS_UI_ADDRESS, gives it another address to listen on than localhost, such as 0.0.0.0 in a
    container whose port is published to the host's localhost: it answers only requests addressed to localhost.
    A plugin's engine is downloaded once someone says yes: here, on the peon's page, or with --yes. --engine-build asks
    for another build than the one chosen for this machine's GPU; --engine, or TAIVERNS_ENGINE, gives a build of your own,
    at your own risk. taiverns engine check loads a folder's engine, and says what it found.
    --models names a folder of model files you already have, once for each: the peon uses a file there in place of
    downloading one with the same sha256. It hashes the files of the size it needs once, and never changes or deletes them.
    """;

if (args.Length == 0) return Fail();
// The flags take no value; the other options all take one.
var watchdog = !args.Contains("--no-watchdog") && !args.Contains("--watched");
var watched = args.Contains("--watched");
var noUi = args.Contains("--no-ui");
var yes = args.Contains("--yes");
var line = args.Where(argument => argument is not ("--no-watchdog" or "--watched" or "--no-ui" or "--yes")).ToArray();
if (line.Length == 0) return Fail();
// A command is a word or two; worker join is followed by its link, engine check by its folder.
var (command, first) = line switch
{
    ["model", var what, ..] => ($"model {what}", 2),
    ["worker", "join", ..] => ("worker join", 3),
    ["engine", "check", ..] => ("engine check", 3),
    _ => (line[0], 1),
};
if (first > line.Length) return Fail();
var options = new Dictionary<string, List<string>>();
for (var index = first; index < line.Length; index += 2)
{
    if (!line[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= line.Length) return Fail($"{line[index]} needs a value.");
    if (!options.TryGetValue(line[index], out var values)) options[line[index]] = values = [];
    values.Add(line[index + 1]);
}
string? One(string name) => options.TryGetValue(name, out var values) ? values[^1] : null;
IReadOnlyList<string> All(string name) => options.TryGetValue(name, out var values) ? values : [];

var server = One("--server") is { } url ? new Uri(url) : null;
var key = One("--key") ?? Environment.GetEnvironmentVariable("TAIVERNS_KEY");
var hubToken = Environment.GetEnvironmentVariable("HF_TOKEN");
var available = BuiltInPlugins.All.Select(create => create()).ToDictionary(PluginNames.Of);
var terminal = Terminal.Console;

switch (command)
{
    case "worker": return await WorkerAsync(joinLink: null);
    case "worker join": return await WorkerAsync(joinLink: line[2]);
    case "model add-hf": return await AddModelAsync(local: false);
    case "model add-local": return await AddModelAsync(local: true);
    case "engine check": return CheckEngine(new DirectoryInfo(line[2]));
    default: return Fail();
}

async Task<int> WorkerAsync(string? joinLink)
{
    var unknownOptions = options.Keys.Except(["--server", "--key", "--pool", "--plugin", "--engine", "--engine-build", "--cache", "--cache-gb", "--models", "--ui-port", "--ui-address", StatusPipe.Option]).ToList();
    if (unknownOptions.Count > 0) return Fail($"Unknown option {unknownOptions[0]}.");
    var uiPort = StatusPage.DefaultPort;
    if (One("--ui-port") is { } port && (!int.TryParse(port, out uiPort) || uiPort is < 1 or > 65535)) return Fail($"--ui-port takes a port, 1 to 65535, not {port}.");
    IPAddress? uiAddress = null;
    if ((One("--ui-address") ?? Environment.GetEnvironmentVariable("TAIVERNS_UI_ADDRESS")) is { Length: > 0 } listen && listen != "localhost" && !IPAddress.TryParse(listen, out uiAddress)) return Fail($"--ui-address, or TAIVERNS_UI_ADDRESS, takes localhost or an IP address, such as 0.0.0.0 for every address, not {listen}.");
    var cache = One("--cache") is { } folder ? new DirectoryInfo(folder) : new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "taiverns", "worker"));
    var unknown = All("--plugin").Where(name => !available.ContainsKey(name)).ToList();
    if (unknown.Count > 0) return Fail($"No such plugin: {string.Join(", ", unknown)}. Built in: {(available.Count == 0 ? "none yet" : string.Join(", ", available.Keys))}.");
    var turnedOn = All("--plugin").Distinct().Select(name => available[name]).ToList();
    var engineNames = turnedOn.OfType<IEnginePlugin>().Select(PluginNames.Of).ToList();
    IReadOnlyDictionary<string, string> ownEngines, askedBuilds;
    try
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("TAIVERNS_ENGINE") is { Length: > 0 } ownFolder && engineNames.Count > 0 && All("--engine").Count == 0 ? [ownFolder] : Array.Empty<string>();
        ownEngines = EngineOptions.PerPlugin("--engine", All("--engine").Concat(fromEnvironment), engineNames);
        askedBuilds = EngineOptions.PerPlugin("--engine-build", All("--engine-build"), engineNames);
    }
    catch (EngineException error) { return Fail(error.Message); }
    if (ownEngines.FirstOrDefault(own => !Directory.Exists(own.Value)) is { Key: not null } missing) return Fail($"No such folder: {missing.Value}, given as {missing.Key}'s engine.");
    var modelFolders = All("--models").Select(path => new DirectoryInfo(path)).ToList();
    if (modelFolders.FirstOrDefault(models => !models.Exists) is { } noModels) return Fail($"No such folder: {noModels.FullName}, given with --models.");

    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, pressed) => { pressed.Cancel = true; stop.Cancel(); };
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; stop.Cancel(); });

    // The peon's server, key and pools. The watched peon never joins or pairs: its watchdog did, and saved what it got.
    var savedFile = SavedWorker.DefaultFile;
    SavedWorker identity;
    if (joinLink is not null)
    {
        if (server is not null || key is not null || All("--pool").Count > 0) return Fail("taiverns worker join takes its server, key and tAIvern from the link: give it no --server, --key, TAIVERNS_KEY or --pool.");
        if (Enrolment.ParseJoinLink(joinLink) is not { } link) return Fail($"{joinLink} isn't a join link, which looks like https://…/#/join/<code>.");
        if (await EnrolAsync(http => Enrolment.JoinAsync(http, link.Server, link.Code, Environment.MachineName, stop.Token)) is not { } joined) return 1;
        identity = joined;
    }
    else
    {
        var saved = SavedWorker.Load(savedFile);
        var at = server ?? saved?.Server;
        if (at is null) return Fail("Give the peon a join link, or a --server to pair with.");
        var pools = All("--pool");
        if (key is not null)
        {
            if (pools.Count == 0) return Fail("A peon started with a key needs the pools it serves: --pool.");
            identity = new SavedWorker(at, key, pools);
        }
        else if (saved is not null && SavedWorker.SameServer(saved.Server, at)) identity = pools.Count == 0 ? saved : saved with { Pools = pools };
        else if (watched) return Fail($"The watched peon found no key for {at} in {savedFile.FullName}.");
        else if (await EnrolAsync(http => Enrolment.PairAsync(http, at, Environment.MachineName, pairing => ShowPairing(at, pairing), Enrolment.PairingPollInterval, stop.Token)) is not { } paired) return 1;
        else identity = pools.Count == 0 ? paired : paired with { Pools = pools };
    }

    static Task ShowPairing(Uri server, NewPairing pairing)
    {
        Console.WriteLine($"""

            To make this machine a peon, open {Enrolment.PairingPage(server)}, signed in, and enter the code

                {pairing.Code}

            Approve it only if you started this peon yourself. The code works until {pairing.ExpiresAt.ToLocalTime():HH:mm}; waiting for the approval…

            """);
        return Task.CompletedTask;
    }

    // Joins or pairs the machine, and saves what it got.
    async Task<SavedWorker?> EnrolAsync(Func<HttpClient, Task<SavedWorker>> enrol)
    {
        using var http = new HttpClient();
        try
        {
            var enrolled = await enrol(http);
            enrolled.Save(savedFile);
            Console.WriteLine($"This machine is a peon of {enrolled.Server}, named {Environment.MachineName}, serving {string.Join(", ", enrolled.Pools)}. Its key is kept in {savedFile.FullName}: from now on, taiverns worker alone starts it.");
            return enrolled;
        }
        catch (Exception error) when (error is TaivernsException or HttpRequestException or TimeoutException)
        {
            Console.Error.WriteLine(error.Message);
            return null;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return null;
        }
    }

    var workerOptions = new WorkerOptions(identity.Server, identity.Key, identity.Pools, cache)
    {
        UrlAuthorization = target => hubToken is not null && target.Host == HuggingFace.PublicHub.Host ? new AuthenticationHeaderValue("Bearer", hubToken) : null,
        ModelFolders = modelFolders,
    };
    if (One("--cache-gb") is { } gb) workerOptions = workerOptions with { CacheBudgetBytes = (long)(double.Parse(gb, System.Globalization.CultureInfo.InvariantCulture) * 1024 * 1024 * 1024) };
    // Log lines go to the console and, once there is one, to the page's board or the watchdog's pipe.
    IStatusSink? status = null;
    void Log(string text)
    {
        terminal.Line(text);
        status?.Log(new LogLine(DateTimeOffset.Now, text));
    }
    // A page that doesn't open, as when another peon on the machine has the port, leaves the peon running without one.
    async Task<StatusPage?> OpenPageAsync(StatusBoard board)
    {
        try
        {
            var page = await StatusPage.StartAsync(board, uiPort, stop.Token, uiAddress);
            Log($"The peon's page: {page.Url}");
            return page;
        }
        catch (IOException error)
        {
            Log($"The peon's page didn't open: {error.Message} Give it another port with --ui-port, or none with --no-ui.");
            return null;
        }
    }
    // What the person reads first: whom the peon serves, and the GPUs found.
    void Introduce(Machine machine)
    {
        Log($"A peon of {identity.Server}, serving {string.Join(", ", identity.Pools)}.");
        Log(machine.Gpus.Count == 0 ? "No GPUs found." : string.Join("\n", machine.Gpus.Select(gpu => $"Found {gpu.Name} ({string.Join(", ", gpu.Backends)}), {gpu.VramTotalGb} GB of VRAM.")));
        if (turnedOn.Count == 0) Log("No plugins are turned on: this peon will take no jobs. Turn one on with --plugin.");
    }

    if (watchdog)
    {
        // The child is this same program: the apphost (taiverns), or the dotnet host with this program's assembly first.
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("The worker can't find its own program to start.");
        // A single-file executable is its own host, so it never asks for the assembly's location, which it doesn't have.
#pragma warning disable IL3000
        var self = Path.GetFileNameWithoutExtension(host) == "dotnet" ? [typeof(TaivernsWorker).Assembly.Location] : Array.Empty<string>();
#pragma warning restore IL3000
        Console.WriteLine($"taiverns worker {TaivernsWorker.Version}: the watchdog starts the peon, and starts it again if it crashes.");
        var board = noUi ? null : new StatusBoard(watched: true);
        status = board;
        await using var watchdogPage = board is null ? null : await OpenPageAsync(board);
        Machine machine;
        using (var gpus = new SystemMachineProbe(Log)) machine = gpus.Describe();
        Introduce(machine);
        // The watchdog gets the engines ready before the peon starts, so that a crash never asks again.
        if (await ReadyEnginesAsync(machine, board, watchdogPage?.Url, watchedPeon: false) is not { } engines) return 1;
        var plugins = turnedOn.Where(plugin => plugin is not IEnginePlugin engine || engines.ContainsKey(engine)).ToList();
        if (turnedOn.Count > 0 && plugins.Count == 0) return NothingToRun();
        // The child gets the options, not the join link, which works once: it finds the key the watchdog saved. It gets the
        // plugins whose engines are ready, and each engine's build.
        var childArguments = self.Append("worker")
            .Concat(options.Where(option => option.Key is not ("--plugin" or "--engine" or "--engine-build")).SelectMany(option => option.Value.SelectMany(value => new[] { option.Key, value })))
            .Concat(plugins.SelectMany(plugin => new[] { "--plugin", PluginNames.Of(plugin) }))
            .Concat(engines.SelectMany(engine => engine.Value.Build is { } build ? new[] { "--engine-build", $"{PluginNames.Of(engine.Key)}={build.Name}" } : ["--engine", $"{PluginNames.Of(engine.Key)}={engine.Value.Folder.FullName}"]))
            .Concat(noUi ? ["--no-ui"] : []).Append("--watched").ToList();
        var peon = new Watchdog(async token =>
        {
            board?.PeonStarted();
            var exitCode = await Watchdog.RunProcessAsync(host, childArguments, TimeSpan.FromSeconds(10), token, board);
            board?.PeonExited(exitCode);
            return exitCode;
        }, Log, wait: (delay, token) =>
        {
            board?.Restarting(delay);
            return Task.Delay(delay, token);
        });
        return await peon.RunAsync(stop.Token);
    }
    if (watched) Watchdog.StopWhenInputCloses(stop);

    // Watched, the peon tells its watchdog over the pipe it names; on its own, it serves its page itself.
    await using var pipe = One(StatusPipe.Option) is { } pipeName ? await ConnectPipeAsync(pipeName, stop.Token) : null;
    var ownBoard = pipe is null && !watched && !noUi ? new StatusBoard(watched: false) : null;
    ownBoard?.PeonStarted();
    status = (IStatusSink?)pipe ?? ownBoard;
    await using var ownPage = ownBoard is null ? null : await OpenPageAsync(ownBoard);

    using var probe = new SystemMachineProbe(Log);
    var found = probe.Describe();
    // Watched, the watchdog has said who the peon is and got its engines; the peon only finds them.
    if (!watched) Introduce(found);
    if (await ReadyEnginesAsync(found, ownBoard, ownPage?.Url, watchedPeon: watched) is not { } ready) return 1;
    if (!watched && turnedOn.Count > 0 && turnedOn.All(plugin => plugin is IEnginePlugin engine && !ready.ContainsKey(engine))) return NothingToRun();
    // Each engine is loaded once, here, into the peon's process: a plugin whose engine doesn't load stays off.
    var loads = new List<EngineLoad>();
    var running = new List<IPlugin>();
    foreach (var plugin in turnedOn)
    {
        if (plugin is not IEnginePlugin engine) running.Add(plugin);
        else if (ready.TryGetValue(engine, out var readied))
        {
            var load = LoadEngine(engine, readied);
            loads.Add(load);
            if (load.Loaded is not null) running.Add(plugin);
        }
    }
    var worker = new TaivernsWorker(workerOptions, running, probe, log: Log, status: status, engines: loads);
    await worker.RunAsync(stop.Token);
    return 0;

    int NothingToRun()
    {
        Log("No plugin is left to turn on, so the peon doesn't start.");
        return 1;
    }

    // The engines of the plugins turned on, each ready in its folder: a build of the person's own, the build already on the
    // machine, or, but in the watched peon, the one downloaded once someone says yes. A plugin left out stays off. Null when
    // the worker stops, or nobody can say yes.
    async Task<Dictionary<IEnginePlugin, ReadyEngine>?> ReadyEnginesAsync(Machine machine, StatusBoard? board, Uri? pageUrl, bool watchedPeon)
    {
        var ready = new Dictionary<IEnginePlugin, ReadyEngine>();
        var store = EngineStore.Default;
        using var http = new HttpClient();
        var pace = new Pace();
        var setup = new EngineSetup(store, http, Log, state =>
        {
            board?.Engine(state);
            if (state is { Phase: EnginePhase.Downloading, Build: { } build, Bytes: { } bytes }) terminal.Progress((double)bytes / build.Size, Pace.Words(bytes, build.Size, pace.Add(state.Since, bytes)), done: bytes >= build.Size);
        })
        {
            Ask = terminal.CanAsk ? terminal.AskAsync : null,
            Page = board,
            PageUrl = pageUrl,
            Yes = yes,
        };
        try
        {
            foreach (var plugin in turnedOn.OfType<IEnginePlugin>())
            {
                var name = PluginNames.Of(plugin);
                var release = plugin.Release;
                if (ownEngines.TryGetValue(name, out var own))
                {
                    var folder = new DirectoryInfo(own);
                    if (!watchedPeon) Log($"{name} runs on a build of {release.Engine} of your own, in {folder.FullName}, at your own risk: it is only checked to load. The plugin is written for {release.Tag}.");
                    board?.Engine(new EngineState(name, release.Engine, release.Tag, null, "a build of your own, at your own risk", EnginePhase.Ready, DateTimeOffset.UtcNow, [], Folder: folder.FullName));
                    ready[plugin] = new ReadyEngine(folder, null);
                    continue;
                }
                var choice = EngineChooser.Choose(release, Platform.Current, machine.Gpus, askedBuilds.GetValueOrDefault(name));
                if (!watchedPeon)
                {
                    if (await setup.ReadyAsync(name, release, choice, stop.Token) is { } readied) ready[plugin] = readied;
                }
                else if (choice.Build is { } build && store.Find(name, release, build) is { } folder) ready[plugin] = new ReadyEngine(folder, build);
                else Log($"{name} stays off: its engine isn't on this machine{(choice.Build is null ? $" ({choice.Why})" : "")}.");
            }
            return ready;
        }
        catch (EngineException error)
        {
            Log(error.Message);
            return null;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            terminal.EndLine();
            return null;
        }
    }

    // Loads a plugin's engine, and says how that went.
    EngineLoad LoadEngine(IEnginePlugin plugin, ReadyEngine engine)
    {
        var name = PluginNames.Of(plugin);
        try
        {
            var loaded = plugin.LoadEngine(engine.Folder, Log);
            Log($"{name}: loaded {plugin.Release.Engine}{(loaded.Commit is { } commit ? $" {commit}" : "")}, on {Words.Devices(loaded)}.");
            return new EngineLoad(name, plugin.Release.Tag, engine.Build?.Name, engine.Folder.FullName, loaded);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log($"{name} stays off: its engine in {engine.Folder.FullName} didn't load. {error.Message}");
            return new EngineLoad(name, plugin.Release.Tag, engine.Build?.Name, engine.Folder.FullName, null, error.Message);
        }
    }
}

// Loads the engine in a folder as its plugin would, and says what it found: for a build of one's own, and for the check of
// a new release of the engine.
int CheckEngine(DirectoryInfo folder)
{
    var unknownOptions = options.Keys.Except(["--plugin"]).ToList();
    if (unknownOptions.Count > 0) return Fail($"Unknown option {unknownOptions[0]}.");
    var engines = available.Values.OfType<IEnginePlugin>().Where(plugin => All("--plugin").Count == 0 || All("--plugin").Contains(PluginNames.Of(plugin))).ToList();
    if (engines is not [var plugin]) return Fail(engines.Count == 0 ? "No plugin built in has an engine by that name." : $"Say whose engine it is: --plugin {string.Join(" or --plugin ", engines.Select(PluginNames.Of))}.");
    if (!folder.Exists) return Fail($"No such folder: {folder.FullName}.");
    try
    {
        var loaded = plugin.LoadEngine(folder, Console.Error.WriteLine);
        Console.WriteLine($"""
            {plugin.Release.Engine} loaded from {folder.FullName}, with every function {PluginNames.Of(plugin)} uses.
            Commit: {loaded.Commit ?? "unknown"}
            Version: {loaded.Version ?? "unknown"}
            Devices: {Words.Devices(loaded)}
            {PluginNames.Of(plugin)} is written for {plugin.Release.Tag}.
            """);
        return 0;
    }
    catch (Exception error) when (error is EngineException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
    {
        Console.Error.WriteLine($"{plugin.Release.Engine} didn't load from {folder.FullName}: {error.Message}");
        return 1;
    }
}

async Task<int> AddModelAsync(bool local)
{
    var pool = One("--pool");
    var name = One("--name");
    var plugin = One("--plugin");
    var kinds = All("--kind");
    var files = new Dictionary<string, string>();
    foreach (var file in All("--file"))
    {
        var equals = file.IndexOf('=');
        if (equals <= 0) return Fail($"--file takes <role>=<path>, not {file}.");
        files[file[..equals]] = file[(equals + 1)..];
    }
    if (server is null || key is null || pool is null || name is null || plugin is null || kinds.Count == 0 || files.Count == 0 || (!local && One("--repo") is null)) return Fail();

    using var client = new TaivernsClient(server, pool, key);
    var version = new NewModelVersion(plugin, kinds, [], One("--plugin-version"), Licence: One("--licence"));
    ModelVersion added;
    if (local)
    {
        var missing = files.Values.Where(path => !File.Exists(path)).ToList();
        if (missing.Count > 0) return Fail($"No such file: {string.Join(", ", missing)}.");
        added = await client.AddLocalModelAsync(name, files.ToDictionary(pair => pair.Key, pair => new FileInfo(pair.Value)), version, log: Console.WriteLine);
    }
    else
    {
        using var http = new HttpClient();
        added = await client.AddHuggingFaceModelAsync(name, One("--repo")!, files, version, One("--revision") ?? "main", new HuggingFace(http, token: hubToken));
    }
    Console.WriteLine(JsonSerializer.Serialize(added, new JsonSerializerOptions(Wire.Json) { WriteIndented = true }));
    return 0;
}

static async Task<StatusPipeWriter?> ConnectPipeAsync(string name, CancellationToken stop)
{
    try
    {
        return await StatusPipe.ConnectAsync(name, stop);
    }
    catch (Exception error) when (error is TimeoutException or IOException)
    {
        Console.Error.WriteLine($"The peon couldn't reach its watchdog's page ({error.Message}); it runs without telling it.");
        return null;
    }
}

int Fail(string? message = null)
{
    Console.Error.WriteLine(message is null ? usage : $"{message}\n{usage}");
    return 2;
}
