// The command, taiverns:
//   taiverns worker join https://…/#/join/<code> [--plugin …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
//   taiverns worker [--server https://…] [--key …] [--plugin …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
//     the engine options: [--yes] [--unsafe] [--engine-build [<plugin>=]<build>] [--engine [<plugin>=]<folder>]
//   taiverns worker plugins [--server … --key …]
//   taiverns worker plugin on <name> [--yes] [--unsafe] [--engine-build <build>] [--engine <folder>]
//   taiverns worker plugin off <name>
//   taiverns worker models [--pool <pool>] [--server … --key …] [--cache <folder>] [--models <folder> …]
//   taiverns worker model fetch <name>[@<version>] [--pool <pool>] [--yes] [--server … --key …] [--cache <folder>] [--cache-gb <n>] [--models <folder> …]
//   taiverns worker model clean [--yes] [--server … --key …] [--cache <folder>]
//   taiverns engine check <folder> [--plugin <name>]
//   taiverns model add-hf --server … --key … --pool … --name <model> --repo <org/name> [--revision <rev>] --file <role>=<path in the repo> … --plugin <name> [--plugin-version <v>] --kind <kind> … [--licence <licence>] [--gpu <backend> …] [--vram-gb <n>] [--ram-gb <n>] [--defaults <json>]
//   taiverns model add-local --server … --key … --pool … --name <model> [--folder <folder>] --file <role>=<local path> … --plugin <name> [--plugin-version <v>] --kind <kind> … [--licence <licence>] [--gpu <backend> …] [--vram-gb <n>] [--ram-gb <n>] [--defaults <json>]
//   taiverns mcp [--port <port>] [--folder <loot folder>] [--url <connection string> | --server … --key … --pool …]
//   taiverns mcp tools [--url <connection string> | --server … --key … --pool …]
//   taiverns mcp call <tool> [--args <JSON object>] [--folder <loot folder>] [--url <connection string> | --server … --key … --pool …]
// The worker runs with a worker key, which reaches its machine in one of three ways (CONTEXT.md, decision 38): a join link,
// which taiverns worker join trades once for a key of its own; pairing, which taiverns worker --server with no key asks
// for, showing a code that a signed-in user approves; or --key, for Docker and scripts. The first two keep the key and the
// server in worker.json in the peon's home (taiverns in the user's local application data, or the folder
// TAIVERNS_HOME names), and from then on taiverns worker alone starts the peon. Models are added with the tAIvern's owner's
// account key or one of the owner's quest giver keys: a peon's key adds none, since a peon only reports what it has and runs
// what it is given. The key may come from TAIVERNS_KEY instead, which keeps it out of the list of processes; a Hugging Face
// token, for gated or private models, from HF_TOKEN.
// The plugins turned on are kept in plugins.json in the peon's home (CONTEXT.md, decision 48). --plugin turns on exactly the
// plugins it names, and keeps that. With nothing kept, the first start asks at the terminal, for each plugin that can run on
// the machine, while the peon's page offers the same; --yes turns them all on. The page and taiverns worker plugin on|off
// change them later: the watchdog follows the file, and starts the peon again with the plugins now on once its job is done.
// An unsafe plugin (CONTEXT.md, decision 88) is never turned on by --yes or offered by the first start: taiverns worker plugin
// on says why it is unsafe and asks, the page on the peon's own machine does too, and --unsafe is the yes where nobody can be asked.
// taiverns worker plugins and taiverns worker models say what the page's setup view shows: the plugins and their engines, and
// each tAIvern's models and what its waiting quests need that this peon lacks; taiverns worker model fetch fills the cache
// with a model ahead of its quests, and taiverns worker model clean removes the files no model there uses now. They read the
// tAIverns with the peon's own key.
// By default taiverns worker is the peon's watchdog: it runs the peon as a child process, started with --watched, and starts
// it again whenever it crashes. --no-watchdog runs the peon in this process, for a machine where the system restarts it.
// One peon runs from a home at a time (CONTEXT.md, decision 65): the watchdog, or the peon with none, holds the home from
// before it joins or pairs, and taiverns worker started where another holds it says which process does, and ends. A key
// runs one peon at a time too: a peon whose key another peon connects with ends, and its watchdog doesn't start it again.
// The peon's page, at http://localhost:8790 unless --ui-port gives another port and off with --no-ui, is served by the
// watchdog, so that it outlives the peon's crashes. It listens on localhost, unless --ui-address, or TAIVERNS_UI_ADDRESS,
// gives another address: 0.0.0.0 in the Docker image, whose port the host forwards to its own localhost. The peon tells it
// what it does over a pipe the watchdog names to it with --status-pipe. Under --no-watchdog the peon serves its page itself.
// Its user opens the same page on the dashboard too (CONTEXT.md, decision 84): what it asks there comes over the peon's
// connection to the server, and the watchdog answers it over that pipe, or, under --no-watchdog, the peon itself.
// A plugin with a native engine needs it on the machine before the peon starts (CONTEXT.md, decision 41). The worker
// chooses the build of the release the plugin names for the GPUs it finds, says which and why and how big it is, and
// downloads it once someone says yes: at the command line, which always asks, on the peon's page, or with --yes. The
// watchdog gets it ready, so that a crash never asks again, and names it to the peon with --engine-build; the peon loads it.
// --engine-build asks for another build of the release; --engine, or TAIVERNS_ENGINE, gives a build of one's own, at one's
// own risk. taiverns engine check loads a folder's engine as the plugin would, and says what it found.
// --models names a folder of model files already on the machine, once for each: the peon uses a file there in place of
// downloading one of the same sha256, hashing those of the size it needs once (CONTEXT.md, decision 42).
// A model, too, is downloaded once someone says yes (CONTEXT.md, decision 48): the peon takes a quest whose model isn't in
// the cache once it is fetched ahead, which each start offers at the terminal for the models waiting quests need, the page
// offers, and taiverns worker model fetch does. With --yes the peon downloads the models of the quests it takes by itself.
// taiverns mcp is a quest giver for an agent, such as Claude Code, which starts it and talks to it over its input and output
// (CONTEXT.md, decision 58): an MCP server whose tools list the tAIvern's models and the kinds' contracts, add models, and
// post jobs, saving their loot into a folder. It posts with the quest giver key of the connection string in TAIVERNS_URL, or
// with --server, --key and --pool, and does nothing of a peon's: no GPU, no engines, no cache, no page. taiverns mcp tools
// and taiverns mcp call give the same tools to an agent with a shell and no MCP, a call a command, through the tAIvern's
// store, so that a job needs nothing of the command once it ends.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Page;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Setup;

var usage = $"""
    Usage:
      taiverns worker join <join link> [--plugin <name> …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
      taiverns worker [--server <url>] [--plugin <name> …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
      taiverns worker --server <url> --key <worker key> [--plugin <name> …] [engine options] [--cache <folder>] [--cache-gb <n>] [--models <folder> …] [--ui-port <n>] [--ui-address <address>] [--no-ui] [--no-watchdog]
        engine options: [--yes] [--unsafe] [--engine-build [<plugin>=]<build>] [--engine [<plugin>=]<folder>]
      taiverns worker plugins
      taiverns worker plugin on <name> [--yes] [--unsafe] [--engine-build <build>] [--engine <folder>]
      taiverns worker plugin off <name>
      taiverns worker models [--pool <pool>] [--cache <folder>] [--models <folder> …]
      taiverns worker model fetch <name>[@<version>] [--pool <pool>] [--yes] [--cache <folder>] [--cache-gb <n>] [--models <folder> …]
      taiverns worker model clean [--yes] [--cache <folder>]
      taiverns engine check <folder> [--plugin <name>]
      taiverns model add-hf --server <url> --key <the owner's account or quest giver key> --pool <pool> --name <model> --repo <org/name> [--revision <rev>] --file <role>=<path in the repo> … --plugin <name> [--plugin-version <v>] --kind <kind> … [--licence <licence>] [--gpu <backend> …] [--vram-gb <n>] [--ram-gb <n>] [--defaults <json>]
      taiverns model add-local --server <url> --key <the owner's account or quest giver key> --pool <pool> --name <model> [--folder <folder>] --file <role>=<local file> … --plugin <name> [--plugin-version <v>] --kind <kind> … [--licence <licence>] [--gpu <backend> …] [--vram-gb <n>] [--ram-gb <n>] [--defaults <json>]
      taiverns mcp [--port <port>] [--folder <loot folder>] [--url <connection string> | --server <url> --key <quest giver key> --pool <pool>]
      taiverns mcp tools [--url <connection string> | --server <url> --key <quest giver key> --pool <pool>]
      taiverns mcp call <tool> [--args <JSON object>] [--folder <loot folder>] [--url <connection string> | --server <url> --key <quest giver key> --pool <pool>]
    taiverns worker join trades a tAIvern's join link for a worker key of this machine's own. taiverns worker --server <url>,
    with no key, pairs this machine instead: a signed-in user approves the code it shows. Either way the key and the server
    are kept in {SavedWorker.DefaultFile.FullName}, and from then on taiverns worker alone starts the peon.
    A peon serves the tAIverns its key has joined, which it learns from the server: add it to another, or remove it, on
    that tAIvern's Peons tab, and it starts or stops taking its quests with no new command. --pool picks one of them for
    taiverns worker models and model fetch; taiverns worker takes it and ignores it.
    The key may also come from TAIVERNS_KEY; a Hugging Face token from HF_TOKEN. {WorkerHome.Variable} names another folder
    to keep the peon's key, plugins, cache and engines in, for a second peon on the machine: one peon runs from a folder at
    a time, and a key runs one peon at a time, so a peon whose key another peon connects with ends.
    The plugins turned on are kept in {PluginChoices.DefaultFile.FullName}. The first start asks which to
    turn on, here or on the peon's page; --yes turns on all that can run here, and --plugin exactly those it names. The page,
    and taiverns worker plugin on|off, change them later: a running peon starts again with them once its job is done.
    A plugin that is unsafe, as one that runs code its quests bring, is turned on only by its name, here or on the peon's page on
    this machine, which both say why it is unsafe first. --unsafe says yes to that, for a script; --yes doesn't.
    taiverns worker plugins and models show the plugins, their engines, the tAIverns' models, and what their waiting quests
    need that this peon lacks; taiverns worker model fetch fills the cache with a model ahead of its quests, and taiverns
    worker model clean removes from it the files that no model of its tAIverns uses now, such as those of older versions.
    The peon's page is at http://localhost:<ui port>, 8790 unless --ui-port gives another; --no-ui turns it off.
    Its user opens the same page on the dashboard, from the peon's card.
    --ui-address, or TAIVERNS_UI_ADDRESS, gives it another address to listen on than localhost, such as 0.0.0.0 in a
    container whose port is published to the host's localhost: it answers only requests addressed to localhost.
    A model is downloaded once someone says yes too: the peon takes a quest whose model isn't in the cache once it is
    fetched, which each start offers here, the peon's page offers, and taiverns worker model fetch does; with --yes the peon
    downloads the models of the quests it takes by itself.
    A plugin's engine is downloaded once someone says yes: here, on the peon's page, or with --yes. --engine-build asks
    for another build than the one chosen for this machine's GPU; --engine, or TAIVERNS_ENGINE, gives a build of your own,
    at your own risk. taiverns engine check loads a folder's engine, and says what it found.
    --models names a folder of model files you already have, once for each: the peon uses a file there in place of
    downloading one with the same sha256. It hashes the files of the size it needs once, and never changes or deletes them.
    taiverns model add-hf and add-local add a version of a model, with what a peon needs to take its quests: --gpu names
    a backend its GPU must have (cuda, vulkan, rocm or metal), once for each it may have instead; --vram-gb and --ram-gb
    the GPU memory and RAM it must have, in GB. --defaults gives the plugin's settings for the model, as a JSON object,
    which a quest's own input overrides. Each file keeps a name, its path in the version's folder on a peon, where files
    that find each other by name, such as a network and its weights, find each other: add-hf's, its path in the repository;
    add-local's, its own name, or with --folder, its path in that folder, which each --file then gives.
    taiverns mcp is an MCP server for agents, such as Claude Code, to post jobs with. With --port, it is a server of its own,
    one for a tAIvern, which you start, and which every agent's session on this machine connects to over HTTP: it says how
    to add it to Claude Code as it starts. Without, each session starts one of its own, over its input and output: claude
    mcp add taiverns -e '{TaivernsClient.ConnectionStringVariable}=<connection string>' '--' taiverns mcp (with '--' quoted, PowerShell passes it on).
    It posts with the quest giver key in --url or {TaivernsClient.ConnectionStringVariable}, the connection string the dashboard gives with it,
    or with --server, --key and --pool, and saves the loot into the folder the agent names, else --folder, else
    taiverns-loot: in your home folder for the server of its own, in its working folder for a session's.
    taiverns mcp tools and taiverns mcp call are the same tools for an agent that has a shell but loads no MCP server, a
    call a command: tools prints them as JSON, and call runs one, with its arguments as a JSON object in --args, printing
    its answer, or its error to the error output with the exit code 1. A call needs the tAIvern's store, which its owner
    connects on its Storage tab: run_job uploads the job's files and input there before it posts the job, so that the job
    needs nothing of the command once it ends, and the peon leaves the loot there. Give run_job a waitSeconds long enough
    for the job to end, or call get_job with its id later, which saves the loot while the store keeps it; list_jobs finds
    the id again by the job's tags. Paths are taken from the working folder, and the loot goes into taiverns-loot there,
    or --folder.
    """;

if (args.Length == 0) return Fail();
// The flags take no value; the other options all take one.
var watchdog = !args.Contains("--no-watchdog") && !args.Contains("--watched");
var watched = args.Contains("--watched");
var noUi = args.Contains("--no-ui");
var yes = args.Contains("--yes");
// The person's yes to a plugin that is unsafe, where nobody is asked: --yes alone never turns one on.
var unsafeToo = args.Contains("--unsafe");
var line = args.Where(argument => argument is not ("--no-watchdog" or "--watched" or "--no-ui" or "--yes" or "--unsafe")).ToArray();
if (line.Length == 0) return Fail();
// A command is a word or a few; worker join is followed by its link, engine check by its folder, worker plugin on|off by
// the plugin's name, worker model fetch by the model's, mcp call by the tool's.
if (line is ["mcp", "call", ..] && (line.Length < 3 || line[2].StartsWith("--", StringComparison.Ordinal))) return Fail("taiverns mcp call takes a tool's name first, such as taiverns mcp call list_models: taiverns mcp tools lists them.");
var (command, first) = line switch
{
    ["model", var what, ..] => ($"model {what}", 2),
    ["worker", "join", ..] => ("worker join", 3),
    ["worker", "plugins", ..] => ("worker plugins", 2),
    ["worker", "plugin", "on" or "off", ..] => ($"worker plugin {line[2]}", 4),
    ["worker", "models", ..] => ("worker models", 2),
    ["worker", "model", "fetch", ..] => ("worker model fetch", 4),
    ["worker", "model", "clean", ..] => ("worker model clean", 3),
    ["engine", "check", ..] => ("engine check", 3),
    ["mcp", "tools", ..] => ("mcp tools", 2),
    ["mcp", "call", ..] => ("mcp call", 3),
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
var builtIn = BuiltInPlugins.All.Select(create => create()).ToList();
var available = builtIn.ToDictionary(PluginNames.Of);
var terminal = Terminal.Console;
var choicesFile = PluginChoices.DefaultFile;
Func<Uri, AuthenticationHeaderValue?> urlAuthorization = target => hubToken is not null && target.Host == HuggingFace.PublicHub.Host ? new AuthenticationHeaderValue("Bearer", hubToken) : null;

// A download still drawn as the command ends, as when the worker stops, ends with the console's cursor shown again.
try
{
    switch (command)
    {
        case "worker": return await WorkerAsync(joinLink: null);
        case "worker join": return await WorkerAsync(joinLink: line[2]);
        case "worker plugins": return await ShowPluginsAsync();
        case "worker plugin on": return await PluginOnAsync(line[3]);
        case "worker plugin off": return PluginOff(line[3]);
        case "worker models": return await ShowModelsAsync();
        case "worker model fetch": return await FetchModelAsync(line[3]);
        case "worker model clean": return await RemoveOldModelsAsync();
        case "model add-hf": return await AddModelAsync(local: false);
        case "model add-local": return await AddModelAsync(local: true);
        case "engine check": return CheckEngine(new DirectoryInfo(line[2]));
        case "mcp": return await McpAsync();
        case "mcp tools": return await McpToolsAsync(tool: null);
        case "mcp call": return await McpToolsAsync(line[2]);
        default: return Fail();
    }
}
finally
{
    terminal.Close();
}

async Task<int> WorkerAsync(string? joinLink)
{
    var unknownOptions = options.Keys.Except(["--server", "--key", "--pool", "--plugin", "--engine", "--engine-build", "--cache", "--cache-gb", "--models", "--ui-port", "--ui-address", StatusPipe.Option, StatusPage.UrlOption]).ToList();
    if (unknownOptions.Count > 0) return Fail($"Unknown option {unknownOptions[0]}.");
    var uiPort = StatusPage.DefaultPort;
    if (One("--ui-port") is { } port && (!int.TryParse(port, out uiPort) || uiPort is < 1 or > 65535)) return Fail($"--ui-port takes a port, 1 to 65535, not {port}.");
    IPAddress? uiAddress = null;
    if ((One("--ui-address") ?? Environment.GetEnvironmentVariable("TAIVERNS_UI_ADDRESS")) is { Length: > 0 } listen && listen != "localhost" && !IPAddress.TryParse(listen, out uiAddress)) return Fail($"--ui-address, or TAIVERNS_UI_ADDRESS, takes localhost or an IP address, such as 0.0.0.0 for every address, not {listen}.");
    var cache = CacheFolder();
    var unknown = All("--plugin").Where(name => !available.ContainsKey(name)).ToList();
    if (unknown.Count > 0) return Fail($"No such plugin: {string.Join(", ", unknown)}. Built in: {(available.Count == 0 ? "none yet" : string.Join(", ", available.Keys))}.");
    // The plugins turned on: those --plugin names, which the watched peon takes from its watchdog and the others keep, or
    // those kept; null while nobody has chosen, and the first start asks.
    PluginChoices? choices;
    var named = All("--plugin").Count > 0;
    if (watched) choices = KeptOrNone().Exactly(All("--plugin"));
    else
    {
        try { choices = PluginChoices.Load(choicesFile); }
        catch (InvalidDataException error) { return Refuse(error.Message); }
        if (named)
        {
            var exactly = (choices ?? PluginChoices.None).Exactly(All("--plugin"));
            foreach (var plugin in exactly.On.Where(plugin => choices?.IsOn(plugin.Name) is not true).Select(plugin => available[plugin.Name]))
                if (!unsafeToo && UnsafePlugins.Warning(plugin) is { } warning) return Refuse($"{PluginNames.Of(plugin)} is unsafe. {warning} To turn it on all the same, add --unsafe.");
            if (!exactly.SameAs(choices)) exactly.Save(choicesFile);
            choices = exactly;
        }
    }
    // --engine and --engine-build are for this run, over what is kept; a bare value is for the one plugin with an engine.
    var engineNames = (named ? All("--plugin").Distinct().Select(name => available[name]) : builtIn).OfType<IEnginePlugin>().Select(PluginNames.Of).ToList();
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
    // One peon runs from a home at a time, held by the watchdog, or by a peon with none, before it joins or pairs: the home
    // keeps the key, and two peons with one key take each other's place (CONTEXT.md, decision 65). The watched peon runs under its watchdog's hold.
    using var hold = watched ? null : PeonHold.TryTake(WorkerHome.Folder);
    if (!watched && hold is null) return Refuse(HeldElsewhere(WorkerHome.Folder, PeonHold.Holder(WorkerHome.Folder)));

    using var stop = new CancellationTokenSource();
    StopOnCtrlC(stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; stop.Cancel(); });

    // The peon's server and key. The watched peon never joins or pairs: its watchdog did, and saved what it got. It serves the
    // pools its key has joined, which it learns from the server: worker.json's pools are for older copies of the worker, and
    // --pool, which once chose them, is taken and ignored, so that older commands still start (CONTEXT.md, decision 60).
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
        if (key is not null) identity = new SavedWorker(at, key, []);
        else if (saved is not null && SavedWorker.SameServer(saved.Server, at)) identity = saved;
        else if (watched) return Fail($"The watched peon found no key for {at} in {savedFile.FullName}.");
        else if (await EnrolAsync(http => Enrolment.PairAsync(http, at, Environment.MachineName, pairing => ShowPairing(at, pairing), Enrolment.PairingPollInterval, stop.Token)) is not { } paired) return 1;
        else identity = paired;
    }
    if (All("--pool").Count > 0 && !watched) Console.WriteLine("--pool is ignored: a peon serves the tAIverns its key has joined, which are changed on the dashboard, on each tAIvern's Peons tab.");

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
            var names = await Task.WhenAll(enrolled.Pools.Select(pool => ServedPools.NameAsync(new Api(enrolled.Server, pool, enrolled.Key, http), stop.Token)));
            var serving = enrolled.Pools.Count == 0 ? "no tAIvern yet" : string.Join(", ", enrolled.Pools.Select((pool, index) => ServedPools.Label(pool, names[index])));
            Console.WriteLine($"This machine is a peon of {enrolled.Server}, named {Environment.MachineName}, serving {serving}. Its key is kept in {savedFile.FullName}: from now on, taiverns worker alone starts it.");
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

    var workerOptions = new WorkerOptions(identity.Server, identity.Key, cache.Folder)
    {
        UrlAuthorization = urlAuthorization,
        ModelFolders = modelFolders,
        DownloadsModels = yes,
    };
    if (cache.BudgetBytes is { } budget) workerOptions = workerOptions with { CacheBudgetBytes = budget };
    // Log lines go to the console and, once there is one, to the page's board or the watchdog's pipe.
    IStatusSink? status = null;
    void Log(string text, Tone tone = Tone.Plain)
    {
        terminal.Line(text, tone);
        status?.Log(new LogLine(DateTimeOffset.Now, text));
    }
    // A page that doesn't open, as when another peon on the machine has the port, leaves the peon running without one.
    async Task<StatusPage?> OpenPageAsync(StatusBoard board, ISetupActions? setup)
    {
        try
        {
            var page = await StatusPage.StartAsync(board, uiPort, stop.Token, uiAddress, setup);
            Log($"The peon's page: {page.Url}", Tone.Good);
            return page;
        }
        catch (IOException error)
        {
            Log($"The peon's page didn't open: {error.Message} Give it another port with --ui-port, or none with --no-ui.", Tone.Warning);
            return null;
        }
    }
    // What the person reads first: whom the peon serves, and the GPUs found.
    void Introduce(Machine machine)
    {
        Log($"A peon of {identity.Server}, serving the tAIverns its key has joined.", Tone.Good);
        Log(machine.Gpus.Count == 0 ? "No GPUs found." : string.Join("\n", machine.Gpus.Select(gpu => $"Found {gpu.Name} ({string.Join(", ", gpu.Backends)}), {gpu.VramTotalGb} GB of VRAM{(gpu.Cuda is { } cuda ? $", a driver for CUDA {cuda}" : "")}{(gpu.Capability is { } capability ? $", compute capability {capability}" : "")}.")));
    }
    // The page's setup view and its changes, in the process that serves the page.
    PeonSetup SetupOf(Machine machine, HttpClient http) => new(builtIn, machine, EngineStore.Default, choicesFile, identity, TaivernsWorker.CacheIn(workerOptions.Cache, workerOptions.CacheBudgetBytes, workerOptions.ModelFolders, Log), http, urlAuthorization) { DownloadsModels = yes };
    PageSetup PageSetupOf(PeonSetup setup, StatusBoard board, SetupApplies applies, HttpClient http) => new(setup, board, () => RunningOf(board), applies, EngineSetupOf(board, board, null, http), Log, stop.Token) { Progress = FetchProgress() };

    // Shows on the terminal how each model fetched ahead comes, by its name and version, as the page does; one that fails
    // leaves no progress behind, and the log says why.
    Action<FetchState> FetchProgress()
    {
        var paces = new ConcurrentDictionary<string, Pace>();
        return state =>
        {
            var of = $"{state.Model}@{state.Version}";
            if (state.Phase == FetchPhase.Failed)
            {
                paces.TryRemove(of, out _);
                terminal.Drop(of);
                return;
            }
            var done = state.Phase == FetchPhase.Done;
            var pace = paces.GetOrAdd(of, _ => new Pace());
            lock (pace) terminal.Progress(state.Size > 0 ? (double)state.Bytes / state.Size : 1, Pace.Words(state.Bytes, state.Size, pace.Add(DateTimeOffset.UtcNow, state.Bytes)), done, of);
            if (done) paces.TryRemove(of, out _);
        };
    }

    if (watchdog)
    {
        // The child is this same program: the apphost (taiverns), or the dotnet host with this program's assembly first.
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("The worker can't find its own program to start.");
        // A single-file executable is its own host, so it never asks for the assembly's location, which it doesn't have.
#pragma warning disable IL3000
        var self = Path.GetFileNameWithoutExtension(host) == "dotnet" ? [typeof(TaivernsWorker).Assembly.Location] : Array.Empty<string>();
#pragma warning restore IL3000
        Log($"taiverns worker {TaivernsWorker.Version}: the watchdog starts the peon, and starts it again if it crashes.", Tone.Good);
        var board = new StatusBoard(watched: true);
        status = board;
        Machine machine;
        using (var gpus = new SystemMachineProbe(Log)) machine = gpus.Describe();
        using var http = new HttpClient();
        var setup = SetupOf(machine, http);
        // The page's setup, which also fetches the models asked for at the terminal. With --no-ui it is open on the dashboard alone.
        var pageSetup = PageSetupOf(setup, board, SetupApplies.OnceIdle, http);
        var pageApi = new PageApi(board, pageSetup);
        await using var watchdogPage = noUi ? null : await OpenPageAsync(board, pageSetup);
        Introduce(machine);
        try { choices ??= await ChooseAsync(setup, board, watchdogPage?.Url, http); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Stopped(); }
        var turnedOn = TurnedOn(choices);
        // The watchdog gets the engines ready before the peon starts, so that a crash never asks again.
        if (await ReadyEnginesAsync(machine, turnedOn, choices, board, watchdogPage?.Url, watchedPeon: false) is not { } engines) return 1;
        var plan = turnedOn.Where(plugin => plugin is not IEnginePlugin engine || engines.ContainsKey(engine)).Select(plugin => new Planned(plugin, plugin is IEnginePlugin engine ? engines[engine] : null)).ToList();
        if (named && plan.Count == 0) return NothingToRun();
        if (plan.Count == 0) NothingOn(watchdogPage?.Url, follows: true);
        try { await FetchModelsAsync(setup, pageSetup, plan.Select(planned => PluginNames.Of(planned.Plugin)).ToHashSet(), watchdogPage?.Url); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Stopped(); }
        var peon = new Watchdog(async (token, drain) =>
        {
            board.PeonStarted();
            // The child gets the options, not the join link, which works once: it finds the key the watchdog saved. It gets
            // the plugins whose engines are ready, and each engine's build, as planned when it starts.
            // What the peon writes comes through the watchdog, so that a download of the watchdog's stays drawn in place under it.
            // It writes in colour where the watchdog's console shows colours.
            var exitCode = await Watchdog.RunProcessAsync(host, ChildArguments(self, Volatile.Read(ref plan), watchdogPage?.Url), TimeSpan.FromSeconds(10), token, board, drain, terminal.Plain, terminal.ChildEnvironment, pageApi);
            board.PeonExited(exitCode);
            return exitCode;
        }, Log, wait: (delay, token) =>
        {
            board.Restarting(delay);
            return Task.Delay(delay, token);
        });
        // The watchdog follows the plugins kept: a change made on the page, or with taiverns worker plugin on|off, starts the
        // peon again with the plugins now on, once its job is done.
        using var following = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var follower = FollowAsync(choices, setup, () => Volatile.Read(ref plan), next =>
        {
            Volatile.Write(ref plan, next);
            Log(next.Count == 0 ? "The plugins turned on changed: none is on now. The peon starts again once its job is done." : $"The plugins turned on changed: {string.Join(", ", next.Select(planned => PluginNames.Of(planned.Plugin)))}. The peon starts again with them once its job is done.");
            peon.Restart();
        }, following.Token);
        var exit = await peon.RunAsync(stop.Token);
        await following.CancelAsync();
        await follower;
        return exit;
    }
    using var drain = new CancellationTokenSource();
    if (watched) Watchdog.HearWatchdog(stop, drain);

    // Watched, the peon tells its watchdog over the pipe it names, which answers for its page; on its own, it answers itself.
    await using var pipe = One(StatusPipe.Option) is { } pipeName ? await ConnectPipeAsync(pipeName, stop.Token) : null;
    var ownBoard = watched ? null : new StatusBoard(watched: false);
    ownBoard?.PeonStarted();
    status = (IStatusSink?)pipe ?? ownBoard;
    using var probe = new SystemMachineProbe(Log);
    var found = probe.Describe();
    using var ownHttp = new HttpClient();
    var ownSetup = watched ? null : SetupOf(found, ownHttp);
    var ownPageSetup = ownSetup is null ? null : PageSetupOf(ownSetup, ownBoard!, SetupApplies.NextStart, ownHttp);
    await using var ownPage = ownBoard is null || noUi ? null : await OpenPageAsync(ownBoard, ownPageSetup);

    // Watched, the watchdog has said who the peon is, chosen its plugins and got their engines; the peon only finds them.
    if (!watched)
    {
        Introduce(found);
        try { choices ??= await ChooseAsync(ownSetup!, ownBoard, ownPage?.Url, ownHttp); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Stopped(); }
    }
    var plugins = TurnedOn(choices);
    if (await ReadyEnginesAsync(found, plugins, choices, ownBoard, ownPage?.Url, watchedPeon: watched) is not { } ready) return 1;
    if (!watched && named && plugins.Count > 0 && plugins.All(plugin => plugin is IEnginePlugin engine && !ready.ContainsKey(engine))) return NothingToRun();
    if (!watched && !plugins.Any(plugin => plugin is not IEnginePlugin engine || ready.ContainsKey(engine))) NothingOn(ownPage?.Url, follows: false);
    if (!watched)
    {
        try { await FetchModelsAsync(ownSetup!, ownPageSetup!, plugins.Where(plugin => plugin is not IEnginePlugin engine || ready.ContainsKey(engine)).Select(PluginNames.Of).ToHashSet(), ownPage?.Url); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Stopped(); }
    }
    // Each engine is loaded once, here, into the peon's process: a plugin whose engine doesn't load stays off.
    var loads = new List<EngineLoad>();
    var running = new List<IPlugin>();
    foreach (var plugin in plugins)
    {
        if (plugin is not IEnginePlugin engine) running.Add(plugin);
        else if (ready.TryGetValue(engine, out var readied))
        {
            var load = LoadEngine(engine, readied, EngineUpdates.ReleaseOf(engine, choices?.Of(PluginNames.Of(engine))).Tag, found);
            loads.Add(load);
            if (load.Loaded is not null) running.Add(plugin);
        }
    }
    // The log links each job to the peon's page: its own, or, watched, its watchdog's.
    var pageUrl = ownPage?.Url ?? (One(StatusPage.UrlOption) is { } watchdogPageUrl ? new Uri(watchdogPageUrl) : null);
    // On the dashboard, the page is answered as here: by the watchdog, over the pipe, or by the peon's own board.
    var pageAnswers = pipe ?? (ownBoard is null ? null : (IPageAnswers)new PageApi(ownBoard, ownPageSetup));
    var worker = new TaivernsWorker(workerOptions with { PageUrl = pageUrl }, running, probe, log: Log, status: status, engines: loads, page: pageAnswers);
    await worker.RunAsync(stop.Token, drain.Token);
    // The run is over, and nothing of it is at work: once what the peon said is out, its process ends at once, before its
    // engines free the models they hold (CONTEXT.md, decision 81).
    if (pipe is not null) await pipe.DisposeAsync();
    hold?.Dispose();
    terminal.Close();
    ProcessEnd.AtOnce(0);
    return 0;

    int NothingToRun()
    {
        Log("No plugin is left to turn on, so the peon doesn't start.", Tone.Error);
        return 1;
    }

    // Says that no plugin is on, and how to turn one on: the watchdog follows a change, the peon alone takes it at its next start.
    void NothingOn(Uri? pageUrl, bool follows) => Log($"No plugin is on: this peon takes no quests. Turn one on {(pageUrl is null ? "" : $"on its page, {pageUrl}, or ")}with taiverns worker plugin on <name>{(follows ? "; the peon starts again with it" : ", and start the peon again")}.", Tone.Warning);

    // The plugins turned on, built in, in the order kept.
    List<IPlugin> TurnedOn(PluginChoices? chosen) => (chosen?.On ?? []).Select(plugin => available.GetValueOrDefault(plugin.Name)).OfType<IPlugin>().ToList();

    // A folder of the person's own for an engine: the one --engine names, else the one kept.
    string? OwnEngine(string name, PluginChoices? chosen) => ownEngines.GetValueOrDefault(name) ?? chosen?.Of(name)?.Engine;

    // The first start, with no plugins kept: asks at the terminal whether to turn on each plugin that can run here, while
    // the page can choose too, and stops asking once it has; --yes turns them all on. What is chosen is kept; nothing is kept
    // when nothing is on, so that the next start asks again. Gives what is kept.
    async Task<PluginChoices?> ChooseAsync(PeonSetup setup, StatusBoard? board, Uri? pageUrl, HttpClient http)
    {
        // An unsafe plugin isn't among them: a person turns it on by its name, once told why it is unsafe.
        var candidates = setup.PluginViews().Where(plugin => plugin is { CanRun: true, Unsafe: null }).ToList();
        if (candidates.Count == 0)
        {
            Log("No plugin built into this worker can run on this machine.");
            return null;
        }
        var engineSetup = EngineSetupOf(board, AskedAtStart(board), pageUrl, http);
        if (yes)
        {
            Log($"No plugins were turned on yet: turning on {string.Join(", ", candidates.Select(plugin => plugin.Name))}, as --yes says.");
            foreach (var plugin in candidates)
            {
                try { await setup.TurnOnAsync(plugin.Name, null, null, engineSetup, approved: true, stop.Token); }
                catch (Exception error) when (error is SetupException or EngineException) { Log($"{plugin.Name} stays off: {error.Message}", Tone.Warning); }
            }
            return setup.Saved();
        }
        if (!terminal.CanAsk)
        {
            Log($"No plugins are turned on yet: choose them on the peon's page{(pageUrl is null ? "" : $", {pageUrl}")}, or with taiverns worker plugin on <name>, or start taiverns worker with --yes to turn on all that can run here.", Tone.Warning);
            return null;
        }
        // What the quests waiting in the peon's tAIverns need: a server slow to answer only leaves that out.
        SetupView? view = null;
        using (var reading = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            reading.CancelAfter(TimeSpan.FromSeconds(10));
            try { view = await setup.ViewAsync(null, SetupApplies.NextStart, reading.Token); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
        }
        var later = $"choose later on the peon's page{(pageUrl is null ? "" : $", {pageUrl}")}, or with taiverns worker plugin on <name>";
        Log(string.Join("\n", SetupText.FirstStart(view, candidates)));
        // A choice made elsewhere, on the page or in another terminal, ends the questions.
        using var elsewhere = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        PluginChoices? mine = null;
        var turning = false;
        var watching = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), elsewhere.Token);
                    PluginChoices? now;
                    try { now = PluginChoices.Load(choicesFile); }
                    catch (InvalidDataException) { continue; }
                    if (!Volatile.Read(ref turning) && now is not null && !now.SameAs(Volatile.Read(ref mine))) await elsewhere.CancelAsync();
                }
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            // Several plugins: all of them, some, or none now. One: its own question says yes or skip.
            var all = false;
            if (candidates.Count > 1)
            {
                var how = await terminal.ChooseAsync("Install plugins now?", [new("All of them"), new("Let me choose which"), new($"Skip: {later}")], elsewhere.Token);
                if (how == 2)
                {
                    Log($"Skipped: {later}.");
                    return setup.Saved();
                }
                all = how == 0;
            }
            foreach (var plugin in candidates)
            {
                // A yes for each build of its engine that runs here, so that the build is a choice, and not asked under "all" where there is only one.
                var installs = SetupText.Installs(plugin);
                var picked = 0;
                if (!all || installs.Count > 1)
                {
                    MenuOption skip = new(candidates.Count == 1 ? $"Skip: {later}" : $"Skip {plugin.Name}");
                    picked = await terminal.ChooseAsync(SetupText.InstallQuestion(plugin, view), [.. installs.Select(install => install.Option), skip], elsewhere.Token);
                    if (picked == installs.Count)
                    {
                        if (candidates.Count == 1) Log($"Skipped: {later}.");
                        continue;
                    }
                }
                Volatile.Write(ref turning, true);
                try
                {
                    if (await setup.TurnOnAsync(plugin.Name, picked == 0 ? null : installs[picked].Build, null, engineSetup, approved: true, stop.Token)) Log($"{plugin.Name} is on.");
                }
                catch (Exception error) when (error is SetupException or EngineException) { Log($"{plugin.Name} stays off: {error.Message}", Tone.Warning); }
                finally
                {
                    Volatile.Write(ref mine, setup.Saved());
                    Volatile.Write(ref turning, false);
                }
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            Log("The plugins were chosen elsewhere: on the peon's page, or with taiverns worker plugin.");
        }
        finally
        {
            await elsewhere.CancelAsync();
            await watching;
        }
        return setup.Saved();
    }

    // At each start: the quests waiting in the peon's tAIverns, and what they need that it lacks, such as a model that isn't
    // in the cache, or their quest giver to come back. Of the models, for the plugins the peon runs, it asks at a terminal
    // whether to fetch them now: all of them, some, or none. They download while the peon runs, shown on its page, and the
    // peon hears of them as its cache changes. With --yes the peon downloads them itself as it takes their quests, so there
    // is nothing to ask.
    async Task FetchModelsAsync(PeonSetup setup, PageSetup fetcher, IReadOnlySet<string> running, Uri? pageUrl)
    {
        if (running.Count == 0) return;
        SetupView? view = null;
        using (var reading = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            reading.CancelAfter(TimeSpan.FromSeconds(10));
            try { view = await setup.ViewAsync(null, SetupApplies.NextStart, reading.Token); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
        }
        if (view is null) return;
        if (SetupText.Waiting(view).ToList() is { Count: > 0 } waiting) Log(string.Join("\n", waiting));
        if (yes) return;
        var models = SetupText.ModelsToFetch(view, running);
        if (models.Count == 0) return;
        var page = $"on the peon's page{(pageUrl is null ? "" : $", {pageUrl}")}, or with taiverns worker model fetch <name>";
        if (!terminal.CanAsk)
        {
            Log($"Fetch {(models.Count == 1 ? "it" : "them")} {page}; or start taiverns worker with --yes, and it downloads the models of the quests it takes by itself.");
            return;
        }
        var later = $"fetch {(models.Count == 1 ? "it" : "them")} later {page}";
        // A model fetched elsewhere, on the page or with taiverns worker model fetch, ends the questions, as a plugin chosen
        // elsewhere does: so that the peon starts, and takes the quests it can.
        using var elsewhere = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var unanswered = new ConcurrentDictionary<(string Pool, ModelRef Model), bool>(models.Select(model => KeyValuePair.Create((model.Pool, model.Model), true)));
        var before = fetcher.Started;
        var ours = 0;
        var watching = Task.Run(async () =>
        {
            try
            {
                for (var second = 1; ; second++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), elsewhere.Token);
                    if (fetcher.Started > before + Volatile.Read(ref ours)) break;
                    // The cache is read each second, but the server's quests only every few, as the setup keeps them.
                    if (second % 5 != 0) continue;
                    try
                    {
                        var left = SetupText.ModelsToFetch(await setup.ViewAsync(null, SetupApplies.NextStart, elsewhere.Token), running).Select(model => (model.Pool, model.Model)).ToHashSet();
                        if (unanswered.Keys.Any(model => !left.Contains(model))) break;
                    }
                    catch (Exception error) when (error is not OperationCanceledException) { }
                }
                await elsewhere.CancelAsync();
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            var all = false;
            if (models.Count > 1)
            {
                var how = await terminal.ChooseAsync("Fetch them now? They download while the peon runs, and how it goes shows here and on its page.", [new($"All of them: {Words.Bytes(models.Sum(model => model.Left))} to download"), new("Let me choose which"), new($"Skip: {later}")], elsewhere.Token);
                if (how == 2)
                {
                    Log($"Skipped: {later}.");
                    return;
                }
                all = how == 0;
            }
            foreach (var model in models)
            {
                var yes = all || await terminal.ChooseAsync(SetupText.FetchQuestion(model), [new($"Yes: {Words.Bytes(model.Left)} to download"), new(models.Count == 1 ? $"Skip: {later}" : $"Skip {model.Model}")], elsewhere.Token) == 0;
                unanswered.TryRemove((model.Pool, model.Model), out _);
                if (!yes)
                {
                    if (models.Count == 1) Log($"Skipped: {later}.");
                    continue;
                }
                Interlocked.Increment(ref ours);
                try { await fetcher.FetchAsync(model.Pool, model.Model.Name, model.Model.Version, "as asked at the terminal", stop.Token); }
                catch (Exception error) when (error is SetupException or TaivernsException or HttpRequestException) { Log($"{setup.Label(model.Pool)}: {model.Model} didn't come: {error.Message}"); }
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            Log("A model was fetched elsewhere: on the peon's page, or with taiverns worker model fetch. The peon starts now; the page has the rest.");
        }
        finally
        {
            await elsewhere.CancelAsync();
            await watching;
        }
    }

    // The watchdog's follower: each second it reads the plugins kept, and when they change, it plans the peon's next start
    // with those whose engines are on the machine, and has the peon start again if that differs from the plan it runs.
    async Task FollowAsync(PluginChoices? started, PeonSetup setup, Func<List<Planned>> current, Action<List<Planned>> restart, CancellationToken token)
    {
        var seen = started;
        string? bad = null;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token);
                PluginChoices? now;
                try { now = PluginChoices.Load(choicesFile); }
                catch (InvalidDataException error)
                {
                    if (bad != error.Message) Log(bad = error.Message);
                    continue;
                }
                bad = null;
                if (now is null || now.SameAs(seen)) continue;
                seen = now;
                // The plugins kept whose engines are on the machine, each with its engine; the others stay off, and the person hears why.
                var next = setup.PlanStart(now, askedBuilds, ownEngines, Log);
                var running = current();
                if (next.Count == running.Count && next.Zip(running).All(pair => pair.First.Plugin == pair.Second.Plugin && pair.First.Engine?.Folder.FullName == pair.Second.Engine?.Folder.FullName)) continue;
                restart(next);
            }
        }
        catch (OperationCanceledException) { }
    }

    // The watched peon's arguments: the options, but the plugins and engines, which are those planned, and the watchdog's page.
    List<string> ChildArguments(IEnumerable<string> self, IReadOnlyList<Planned> plan, Uri? pageUrl) => self.Append("worker")
        .Concat(options.Where(option => option.Key is not ("--plugin" or "--engine" or "--engine-build")).SelectMany(option => option.Value.SelectMany(value => new[] { option.Key, value })))
        .Concat(plan.SelectMany(planned => new[] { "--plugin", PluginNames.Of(planned.Plugin) }))
        .Concat(plan.Where(planned => planned.Engine is not null).SelectMany(planned => planned.Engine!.Build is { } build ? new[] { "--engine-build", $"{PluginNames.Of(planned.Plugin)}={build.Name}" } : ["--engine", $"{PluginNames.Of(planned.Plugin)}={planned.Engine.Folder.FullName}"]))
        .Concat(noUi ? ["--no-ui"] : []).Concat(yes ? ["--yes"] : []).Concat(pageUrl is null ? [] : [StatusPage.UrlOption, pageUrl.AbsoluteUri]).Append("--watched").ToList();

    // Before the peon runs, only its page on this machine can say yes to a download: the dashboard reaches it once it is connected.
    IEngineRequests? AskedAtStart(StatusBoard? board) => noUi ? null : board;

    // Gets engines ready, showing how it goes on the board, if there is one, and the terminal; the page can say yes to a
    // download where one is given.
    EngineSetup EngineSetupOf(StatusBoard? board, IEngineRequests? page, Uri? pageUrl, HttpClient http)
    {
        // Each plugin's engine has a pace of its own: two can come at once.
        var paces = new ConcurrentDictionary<string, Pace>();
        return new EngineSetup(EngineStore.Default, http, Log, state =>
        {
            board?.Engine(state);
            if (state is { Phase: EnginePhase.Downloading, Build: { } build, Bytes: { } bytes })
            {
                var pace = paces.GetOrAdd(state.Plugin, _ => new Pace());
                lock (pace) terminal.Progress((double)bytes / build.Size, Pace.Words(bytes, build.Size, pace.Add(state.Since, bytes)), done: bytes >= build.Size, of: state.Plugin);
            }
            // A download that failed, or was turned down, leaves no progress behind.
            else terminal.Drop(state.Plugin);
        })
        {
            Ask = terminal.CanAsk ? terminal.ChooseAsync : null,
            Page = page,
            PageUrl = pageUrl,
            Yes = yes,
        };
    }

    // The engines of the plugins turned on, each ready in its folder: a build of the person's own, the build already on the
    // machine, or, but in the watched peon, the one downloaded once someone says yes. A plugin left out stays off. Null when
    // the worker stops, or nobody can say yes.
    async Task<Dictionary<IEnginePlugin, ReadyEngine>?> ReadyEnginesAsync(Machine machine, IReadOnlyList<IPlugin> turnedOn, PluginChoices? chosen, StatusBoard? board, Uri? pageUrl, bool watchedPeon)
    {
        var ready = new Dictionary<IEnginePlugin, ReadyEngine>();
        var store = EngineStore.Default;
        using var http = new HttpClient();
        var setup = EngineSetupOf(board, AskedAtStart(board), pageUrl, http);
        try
        {
            foreach (var plugin in turnedOn.OfType<IEnginePlugin>())
            {
                var name = PluginNames.Of(plugin);
                var release = EngineUpdates.ReleaseOf(plugin, chosen?.Of(name));
                if (OwnEngine(name, chosen) is { } own)
                {
                    var folder = new DirectoryInfo(own);
                    if (!watchedPeon) Log($"{name} runs on a build of {release.Engine} of your own, in {folder.FullName}, at your own risk: it is only checked to load. The plugin is written for {release.Tag}.");
                    board?.Engine(new EngineState(name, release.Engine, release.Tag, null, "a build of your own, at your own risk", EnginePhase.Ready, DateTimeOffset.UtcNow, [], Folder: folder.FullName));
                    ready[plugin] = new ReadyEngine(folder, null);
                    continue;
                }
                // A build --engine-build names must exist; one kept from before falls back to the machine's own.
                var kept = chosen?.Of(name)?.Build is { } build && Platform.Current is { } platform && release.For(platform).Any(other => other.Name == build) ? build : null;
                var choice = askedBuilds.GetValueOrDefault(name) is { } asked ? EngineChooser.Choose(release, Platform.Current, machine.Gpus, asked)
                    : kept is not null ? EngineChooser.Choose(release, Platform.Current, machine.Gpus, kept) with { Why = "as chosen for this peon" }
                    : EngineChooser.Choose(release, Platform.Current, machine.Gpus);
                if (!watchedPeon)
                {
                    if (await setup.ReadyAsync(name, release, choice, stop.Token) is { } readied) ready[plugin] = readied;
                }
                else if (choice.Build is { } found && store.Find(name, release, found) is { } folder) ready[plugin] = new ReadyEngine(folder, found);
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

    // Loads a plugin's engine, for the GPU its build runs on, and says how that went.
    EngineLoad LoadEngine(IEnginePlugin plugin, ReadyEngine engine, string release, Machine machine)
    {
        var name = PluginNames.Of(plugin);
        try
        {
            var gpu = EngineChooser.GpuFor(engine.Build, machine.Gpus);
            var loaded = plugin.LoadEngine(engine.Folder, gpu, Log);
            // An engine that lists no devices, as one run as a program of its own, is said to be for the GPU it was given.
            var on = loaded.Devices.Count > 0 ? $", on {Words.Devices(loaded)}" : gpu is not null ? $", for the {gpu.Name}" : "";
            Log($"{name}: loaded {plugin.Release.Engine}{(loaded.Commit is { } commit ? $" {commit}" : "")}{on}.");
            return new EngineLoad(name, release, engine.Build?.Name, engine.Folder.FullName, loaded);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log($"{name} stays off: its engine in {engine.Folder.FullName} didn't load. {error.Message}");
            return new EngineLoad(name, release, engine.Build?.Name, engine.Folder.FullName, null, error.Message);
        }
    }
}

// The plugins the running peon runs, as it last said; null while no run is going, or it hasn't said.
static IReadOnlySet<string>? RunningOf(StatusBoard board) => board.Snapshot() is { RunningSince: not null, Worker: { } worker } ? worker.Plugins.Select(plugin => plugin.Name).ToHashSet() : null;

// Why a peon doesn't start where another holds the home: which process, and what to do instead (CONTEXT.md, decision 65).
static string HeldElsewhere(DirectoryInfo home, PeonHolder? holder) =>
    $"A peon already runs from {home.FullName}{(holder is null ? "" : $": process {holder.ProcessId}, started {holder.Since.ToLocalTime():g}")}. One peon runs from a folder at a time, since the folder keeps its key, and two peons with one key take each other's place. Stop that one first; or, for a second peon on this machine, give it a folder of its own with {WorkerHome.Variable}, where it gets a key of its own when it joins or pairs.";

// Ctrl+C asks a command to stop, through stop, and is kept from ending the process; once the command has ended and stop is
// disposed, Ctrl+C ends the process as it always does.
static void StopOnCtrlC(CancellationTokenSource stop) => Console.CancelKeyPress += (_, pressed) =>
{
    try
    {
        stop.Cancel();
        pressed.Cancel = true;
    }
    catch (ObjectDisposedException) { }
};

// Stopped by Ctrl+C at a question, before the peon ran: the line asked on ends, and the command with it.
int Stopped()
{
    terminal.EndLine();
    Console.WriteLine("Stopped.");
    return 1;
}

// Where the peon keeps its model cache, and its budget where --cache-gb gives one.
(DirectoryInfo Folder, long? BudgetBytes) CacheFolder() => (
    One("--cache") is { } folder ? new DirectoryInfo(folder) : new DirectoryInfo(Path.Combine(WorkerHome.Folder.FullName, "worker")),
    One("--cache-gb") is { } gb ? (long)(double.Parse(gb, System.Globalization.CultureInfo.InvariantCulture) * 1024 * 1024 * 1024) : null);

// The setup as the commands see it, with the peon's server and key as given or kept, and the tAIverns --pool picks among
// those its key has joined; without a key, the plugins alone.
PeonSetup CommandSetup(HttpClient http, SavedWorker? identity)
{
    Machine machine;
    using (var probe = new SystemMachineProbe((text, _) => Console.Error.WriteLine(text))) machine = probe.Describe();
    var (folder, budget) = CacheFolder();
    var cache = TaivernsWorker.CacheIn(folder, budget ?? WorkerOptions.DefaultCacheBudgetBytes, All("--models").Select(path => new DirectoryInfo(path)).ToList(), (text, _) => Console.Error.WriteLine(text));
    return new PeonSetup(builtIn, machine, EngineStore.Default, choicesFile, identity, cache, http, urlAuthorization) { Only = All("--pool") is { Count: > 0 } picked ? picked : null };
}

// The plugins kept, for the watched peon, whose watchdog says which of them to run; none where they can't be read, which the watchdog says.
PluginChoices KeptOrNone()
{
    try { return PluginChoices.Load(choicesFile) ?? PluginChoices.None; }
    catch (InvalidDataException) { return PluginChoices.None; }
}

// The peon's server and key for the commands that read its tAIverns: as given (--server, --key), or as kept.
SavedWorker? CommandIdentity()
{
    var saved = SavedWorker.Load(SavedWorker.DefaultFile);
    var at = server ?? saved?.Server;
    if (at is null) return null;
    if (key is not null) return new SavedWorker(at, key, []);
    if (saved is null || !SavedWorker.SameServer(saved.Server, at)) return null;
    return saved;
}

// taiverns worker plugins: the plugins built in, on or off, their engines, and the quests a plugin turned on would take.
async Task<int> ShowPluginsAsync()
{
    if (options.Keys.Except(["--server", "--key", "--pool", "--cache", "--models"]).FirstOrDefault() is { } unknownOption) return Fail($"Unknown option {unknownOption}.");
    using var http = new HttpClient();
    var setup = CommandSetup(http, CommandIdentity());
    try
    {
        foreach (var text in SetupText.Plugins(await setup.ViewAsync(null, SetupApplies.NextStart, CancellationToken.None))) Console.WriteLine(text);
        return 0;
    }
    catch (InvalidDataException error) { return Refuse(error.Message); }
}

// taiverns worker models: each tAIvern's waiting quests and what they need that this peon lacks, then its models.
async Task<int> ShowModelsAsync()
{
    if (options.Keys.Except(["--server", "--key", "--pool", "--cache", "--models"]).FirstOrDefault() is { } unknownOption) return Fail($"Unknown option {unknownOption}.");
    if (CommandIdentity() is not { } identity) return Refuse($"This machine isn't a peon of a tAIvern{(server is null ? "" : $" of {server}")} yet: join one with taiverns worker join <link>, or give --server and --key.");
    using var http = new HttpClient();
    var setup = CommandSetup(http, identity);
    try
    {
        foreach (var text in SetupText.Pools(await setup.ViewAsync(null, SetupApplies.NextStart, CancellationToken.None))) Console.WriteLine(text);
        return 0;
    }
    catch (InvalidDataException error) { return Refuse(error.Message); }
}

// taiverns worker model clean: deletes the files no model of its tAIverns needs as it is now, asking first with their size unless --yes.
async Task<int> RemoveOldModelsAsync()
{
    if (options.Keys.Except(["--server", "--key", "--cache", "--models"]).FirstOrDefault() is { } unknownOption) return Fail($"Unknown option {unknownOption}.");
    if (CommandIdentity() is not { } identity) return Refuse("This machine isn't a peon of a tAIvern yet: join one with taiverns worker join <link>, or give --server and --key.");
    using var stop = new CancellationTokenSource();
    StopOnCtrlC(stop);
    using var http = new HttpClient();
    var setup = CommandSetup(http, identity);
    try
    {
        var old = (await setup.ViewAsync(null, SetupApplies.NextStart, stop.Token)).OldModelBytes;
        if (old == 0)
        {
            Console.WriteLine("No old model files: each one in the cache is of a model its tAIverns use now.");
            return 0;
        }
        if (!yes && old is { } bytes)
        {
            if (!terminal.CanAsk) return Refuse($"The cache holds {Words.Bytes(bytes)} that no model of its tAIverns uses now: add --yes to remove it.");
            if (!await terminal.YesAsync("Remove the model files that no model of its tAIverns needs now?", $"Yes: free {Words.Bytes(bytes)}", "No", stop.Token)) return 1;
        }
        Console.WriteLine($"{Words.Bytes(await setup.RemoveOldModelsAsync([], stop.Token))} freed.");
        return 0;
    }
    catch (Exception error) when (error is SetupException or InvalidDataException) { return Refuse(error.Message); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { terminal.EndLine(); return 1; }
}

// taiverns worker plugin on <name>: gets its engine ready, asking first with its size unless --yes, and turns it on.
async Task<int> PluginOnAsync(string name)
{
    if (options.Keys.Except(["--engine-build", "--engine", "--cache", "--models"]).FirstOrDefault() is { } unknownOption) return Fail($"Unknown option {unknownOption}.");
    using var stop = new CancellationTokenSource();
    StopOnCtrlC(stop);
    using var http = new HttpClient();
    var setup = CommandSetup(http, null);
    if (setup.Plugin(name) is not { } plugin) return Refuse($"No plugin is built in by the name {name}: built in are {string.Join(", ", available.Keys)}.");
    var view = (await setup.ViewAsync(null, SetupApplies.NextStart, stop.Token)).Plugins.First(other => other.Name == name);
    if (!view.CanRun && One("--engine") is null) return Refuse($"{name} can't run on this machine: {view.Why}.");
    if (UnsafePlugins.Warning(plugin) is { } warning && !unsafeToo)
    {
        Console.WriteLine($"{name} is unsafe. {warning}");
        if (!terminal.CanAsk) return Refuse($"{name} stays off. To turn it on all the same, add --unsafe.");
        try { if (await terminal.ChooseAsync($"Turn {name} on, though it is unsafe?", [new($"No: leave {name} off"), new("Yes: I know why it is unsafe")], stop.Token) == 0) return 1; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Stopped(); }
    }
    var approved = yes;
    var engineBuild = One("--engine-build");
    if (plugin is IEnginePlugin engine && One("--engine") is null)
    {
        var release = setup.ReleaseOf(engine, setup.Saved()?.Of(name));
        var choice = engineBuild is { } asked ? setup.ChoiceFor(engine, asked, "as --engine-build asked") : setup.ChoiceFor(engine, setup.Saved()?.Of(name)?.Build);
        if (engineBuild is { } named && choice.Build?.Name != named) return Refuse($"{release.Engine} {release.Tag} has no build {named} for this machine: it has {(Platform.Current is { } platform ? string.Join(", ", release.For(platform).Select(other => other.Name)) : "none")}.");
        if (choice.Build is not { } chosen) return Refuse($"{name} can't run on this machine: {choice.Why}.");
        if (EngineStore.Default.Find(name, release, chosen) is null && !approved)
        {
            if (!terminal.CanAsk) return Refuse($"{name}'s engine, {Words.Bytes(chosen.Size)}, isn't on this machine: add --yes to download it.");
            // A yes for each build that runs here, unless --engine-build named one.
            var installs = SetupText.Builds(EngineOffer.Of(chosen), choice.Why, engineBuild is null ? choice.Others.Select(EngineOffer.Of).ToList() : [], EngineStore.Default.Downloaded(name, release, chosen));
            int picked;
            try { picked = await terminal.ChooseAsync($"{name} needs its engine, {release.Engine} {release.Tag}, on this machine. Download it, and turn {name} on?", [.. installs.Select(install => install.Option), new($"No: leave {name} off")], stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Stopped(); }
            if (picked == installs.Count) return 1;
            if (picked > 0) engineBuild = installs[picked].Build;
        }
        approved = true;
    }
    var pace = new Pace();
    var engineSetup = new EngineSetup(EngineStore.Default, http, terminal.Say, state =>
    {
        if (state is { Phase: EnginePhase.Downloading, Build: { } build, Bytes: { } bytes }) terminal.Progress((double)bytes / build.Size, Pace.Words(bytes, build.Size, pace.Add(state.Since, bytes)), done: bytes >= build.Size, of: state.Plugin);
        else terminal.Drop(state.Plugin);
    })
    {
        Ask = terminal.CanAsk ? terminal.ChooseAsync : null,
        Yes = yes,
    };
    try
    {
        if (!await setup.TurnOnAsync(name, engineBuild, One("--engine"), engineSetup, approved, stop.Token, warned: true)) return 1;
    }
    catch (Exception error) when (error is SetupException or EngineException) { return Refuse(error.Message); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { terminal.EndLine(); return 1; }
    Console.WriteLine($"{name} is on. A peon running on this machine starts again with it once its job is done; else the next taiverns worker starts with it.");
    return 0;
}

// taiverns worker plugin off <name>.
int PluginOff(string name)
{
    if (options.Count > 0) return Fail($"Unknown option {options.Keys.First()}.");
    if (!available.ContainsKey(name)) return Refuse($"No plugin is built in by the name {name}: built in are {string.Join(", ", available.Keys)}.");
    try { (PluginChoices.Load(choicesFile) ?? PluginChoices.None).Without(name).Save(choicesFile); }
    catch (InvalidDataException error) { return Refuse(error.Message); }
    Console.WriteLine($"{name} is off. A peon running on this machine starts again without it once its job is done.");
    return 0;
}

// taiverns worker model fetch <name>[@<version>]: fills the cache with a model version of one of the peon's tAIverns, asking
// first with its size unless --yes.
async Task<int> FetchModelAsync(string named)
{
    if (options.Keys.Except(["--server", "--key", "--pool", "--cache", "--cache-gb", "--models"]).FirstOrDefault() is { } unknownOption) return Fail($"Unknown option {unknownOption}.");
    var at = named.LastIndexOf('@');
    int? version = null;
    if (at > 0)
    {
        if (!int.TryParse(named[(at + 1)..], out var number)) return Fail($"{named} isn't a model's name, or a name@version.");
        version = number;
        named = named[..at];
    }
    if (CommandIdentity() is not { } identity) return Refuse("This machine isn't a peon of a tAIvern yet: join one with taiverns worker join <link>, or give --server and --key.");
    using var stop = new CancellationTokenSource();
    StopOnCtrlC(stop);
    using var http = new HttpClient();
    var setup = CommandSetup(http, identity);
    try
    {
        // One of the tAIverns its key has joined: the only one, or the one --pool picks.
        var served = await setup.ServedPoolsAsync(stop.Token);
        if (served is not [var pool]) return Refuse($"Say which tAIvern's model it is: --pool {string.Join(" or --pool ", served)}.");
        var found = await setup.FindVersionAsync(pool, named, version, stop.Token);
        var size = SetupPlanner.SizeOf(found);
        var files = setup.Cache.Files().ToHashSet();
        var here = found.Files.DistinctBy(file => file.Sha256).Sum(file => files.Contains(file.Sha256) ? file.Size : setup.Cache.BytesOf(file.Sha256, file.Size));
        if (here >= size)
        {
            Console.WriteLine($"{found.Name}@{found.Version} is in the cache already.");
            return 0;
        }
        if (!yes)
        {
            if (!terminal.CanAsk) return Refuse($"{found.Name}@{found.Version} is {Words.Bytes(size - here)} to download: add --yes to fetch it.");
            if (!await terminal.YesAsync($"Fetch {found.Name}@{found.Version} of {setup.Label(pool)}, for {found.Plugin}?", $"Yes: {Words.Bytes(size - here)} to download{(here > 0 ? $", {Words.Bytes(here)} of it here already" : "")}", "No", stop.Token)) return 1;
        }
        var pace = new Pace();
        // The fetch reports its last file's end and its own: the line is drawn once whole.
        var whole = false;
        await setup.FetchAsync(pool, found, bytes =>
        {
            if (whole) return;
            whole = bytes >= size;
            terminal.Progress((double)bytes / size, Pace.Words(bytes, size, pace.Add(DateTimeOffset.UtcNow, bytes)), done: whole);
        }, stop.Token);
        Console.WriteLine($"{found.Name}@{found.Version} is in the cache, {setup.Cache.PathOf(found.Files[0].Sha256).DirectoryName}. A peon running on this machine tells {setup.Label(pool)} within seconds.");
        return 0;
    }
    catch (SetupException error) { return Refuse(error.Message); }
    catch (Exception error) when (error is TaivernsException or HttpRequestException or IOException or InvalidDataException or CacheFullException)
    {
        terminal.EndLine();
        Console.Error.WriteLine($"{named} didn't come: {error.Message}");
        return 1;
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { terminal.EndLine(); return 1; }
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
        var loaded = plugin.LoadEngine(folder, null, (text, _) => Console.Error.WriteLine(text));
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
    var folder = One("--folder");
    if (folder is not null && !local) return Fail("--folder is for add-local: add-hf's files are named by their paths in the repository.");
    if (folder is not null && !Directory.Exists(folder)) return Fail($"No such folder: {folder}.");
    if (server is null || key is null || pool is null || name is null || plugin is null || kinds.Count == 0 || files.Count == 0 || (!local && One("--repo") is null)) return Fail();

    double? vramGb = null, ramGb = null;
    foreach (var (option, set) in new (string, Action<double>)[] { ("--vram-gb", gb => vramGb = gb), ("--ram-gb", gb => ramGb = gb) })
    {
        if (One(option) is not { } given) continue;
        if (!double.TryParse(given, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gb) || gb <= 0) return Fail($"{option} takes a number of GB above 0, not {given}.");
        set(gb);
    }
    JsonObject? defaults = null;
    if (One("--defaults") is { } json)
    {
        try { defaults = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { }
        if (defaults is null) return Fail($"--defaults takes a JSON object, such as {{\"steps\":20}}, not {json}.");
    }
    var gpus = All("--gpu");
    var requirements = gpus.Count > 0 || vramGb is not null || ramGb is not null ? new Requirements(gpus.Count > 0 ? gpus : null, vramGb, ramGb) : null;

    using var client = new TaivernsClient(server, pool, key);
    var version = new NewModelVersion(plugin, kinds, [], One("--plugin-version"), requirements, One("--licence"), defaults);
    ModelVersion added;
    if (local)
    {
        // With --folder, each file is named by its path in it, as add-hf's by its path in the repository; else by its own name.
        var locals = files.Select(pair => folder is null ? new LocalModelFile(pair.Key, new FileInfo(pair.Value)) : new LocalModelFile(pair.Key, new FileInfo(Path.Combine(folder, pair.Value)), pair.Value.Replace('\\', '/'))).ToList();
        var missing = locals.Where(file => !file.File.Exists).Select(file => file.File.FullName).ToList();
        if (missing.Count > 0) return Fail($"No such file: {string.Join(", ", missing)}.");
        added = await client.AddLocalModelAsync(name, locals, version, log: Console.WriteLine);
    }
    else
    {
        using var http = new HttpClient();
        added = await client.AddHuggingFaceModelAsync(name, One("--repo")!, files, version, One("--revision") ?? "main", new HuggingFace(http, token: hubToken));
    }
    Console.WriteLine(JsonSerializer.Serialize(added, new JsonSerializerOptions(Wire.Json) { WriteIndented = true }));
    return 0;
}

// taiverns mcp: a quest giver for an agent, over the MCP (CONTEXT.md, decision 58).
async Task<int> McpAsync()
{
    var unknownOptions = options.Keys.Except(["--url", "--server", "--key", "--pool", "--folder", "--port"]).ToList();
    if (unknownOptions.Count > 0) return Fail($"Unknown option {unknownOptions[0]}.");
    int? port = null;
    if (One("--port") is { } portText)
    {
        if (!int.TryParse(portText, out var number) || number is < 1 or > 65535) return Fail($"--port takes a port, 1 to 65535, not {portText}.");
        port = number;
    }
    Uri tavernServer;
    string tavernPool, tavernKey;
    try { (tavernServer, tavernPool, tavernKey) = QuestGiver(); }
    catch (Exception error) when (error is FormatException or InvalidOperationException)
    {
        return Fail($"taiverns mcp posts to a tAIvern with a quest giver key: {error.Message}");
    }
    // Over its input and output, the output is the client's, which reads every line of it as a message: whatever else is
    // written goes to the error output.
    var output = port is null ? new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) : null;
    if (output is not null) Console.SetOut(Console.Error);
    var run = port is null ? Taiverns.Worker.Mcp.McpRun.Session : Taiverns.Worker.Mcp.McpRun.Server;
    var lootFolder = One("--folder") is { } folder ? new DirectoryInfo(Path.GetFullPath(folder)) : Taiverns.Worker.Mcp.JobTools.DefaultFolder(run);
    using var client = new TaivernsClient(tavernServer, tavernPool, tavernKey);
    using var http = new HttpClient();
    using var stop = new CancellationTokenSource();
    StopOnCtrlC(stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; stop.Cancel(); });
    await using var tools = new Taiverns.Worker.Mcp.JobTools(client, builtIn, lootFolder, new HuggingFace(http, token: hubToken), run, log: Console.WriteLine, UpdateOfTaiverns(http));
    var mcp = new Taiverns.Worker.Mcp.McpServer("taiverns", TaivernsWorker.Version, tools.Instructions, tools.Tools);
    if (port is not { } listen)
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false));
        await mcp.RunAsync(input, output!, stop.Token);
        return 0;
    }

    var token = Taiverns.Worker.Mcp.McpHttpServer.TokenFor(tavernServer, tavernPool, tavernKey);
    Taiverns.Worker.Mcp.McpHttpServer served;
    try { served = await Taiverns.Worker.Mcp.McpHttpServer.StartAsync(mcp, listen, token, stop.Token); }
    catch (IOException error) { return Refuse($"taiverns mcp can't listen on port {listen}: {error.Message} Another taiverns mcp may serve there already; --port takes another."); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Stopped(); }
    await using (served)
    {
        Console.WriteLine($"""
            taiverns mcp serves the tAIvern {tavernPool} of {tavernServer.Host} at {served.Url}, to the agents on this machine, until Ctrl+C.
            Add it to Claude Code once, for every project:
              claude mcp add -s user --transport http taiverns {served.Url} --header "Authorization: Bearer {token}"
            The loot goes into the folder an agent names, else into {lootFolder.FullName}.
            """);
        try { await Task.Delay(Timeout.Infinite, stop.Token); }
        catch (OperationCanceledException) { }
        Console.WriteLine("Stopping: the jobs posted go on, and get_job saves their loot later.");
    }
    return 0;
}

// taiverns mcp tools and taiverns mcp call: the same tools, a call a command, for an agent with a shell and no MCP
// (CONTEXT.md, decision 58). Its answer alone goes to the output, for the agent to read; the rest goes to the error output.
async Task<int> McpToolsAsync(string? tool)
{
    var unknownOptions = options.Keys.Except(tool is null ? ["--url", "--server", "--key", "--pool"] : ["--url", "--server", "--key", "--pool", "--folder", "--args"]).ToList();
    if (unknownOptions.Count > 0) return Fail($"Unknown option {unknownOptions[0]}.");
    Uri tavernServer;
    string tavernPool, tavernKey;
    try { (tavernServer, tavernPool, tavernKey) = QuestGiver(); }
    catch (Exception error) when (error is FormatException or InvalidOperationException)
    {
        return Fail($"taiverns mcp posts to a tAIvern with a quest giver key: {error.Message}");
    }
    var lootFolder = One("--folder") is { } folder ? new DirectoryInfo(Path.GetFullPath(folder)) : Taiverns.Worker.Mcp.JobTools.DefaultFolder(Taiverns.Worker.Mcp.McpRun.Call);
    using var client = new TaivernsClient(tavernServer, tavernPool, tavernKey);
    using var http = new HttpClient();
    using var stop = new CancellationTokenSource();
    StopOnCtrlC(stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; stop.Cancel(); });
    await using var tools = new Taiverns.Worker.Mcp.JobTools(client, builtIn, lootFolder, new HuggingFace(http, token: hubToken), Taiverns.Worker.Mcp.McpRun.Call, log: Console.Error.WriteLine, UpdateOfTaiverns(http));
    if (tool is null)
    {
        Console.WriteLine(Taiverns.Worker.Mcp.McpCommandLine.Tools(tools.Instructions, tools.Tools));
        return 0;
    }
    try { return await Taiverns.Worker.Mcp.McpCommandLine.CallAsync(tools.Tools, tool, One("--args"), Console.Out, Console.Error, stop.Token); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Refuse("Stopped. A job posted goes on: get_job saves its loot once it has ended."); }
}

// What taiverns mcp tells an agent once a newer taiverns is out.
static Taiverns.Worker.Mcp.UpdateNotice UpdateOfTaiverns(HttpClient http) => new(new NuGetReleases(http), TaivernsWorker.Version);

// The tAIvern and the quest giver key taiverns mcp posts with: a connection string, from --url or TAIVERNS_URL, or --server,
// --key (or TAIVERNS_KEY) and --pool. A FormatException, or an InvalidOperationException for none, says what is wrong.
(Uri Server, string Pool, string Key) QuestGiver()
{
    if (One("--url") is not null && (server is not null || One("--key") is not null || One("--pool") is not null)) throw new FormatException("give it --url, or --server, --key and --pool, not both.");
    if (server is not null || One("--pool") is not null)
    {
        if (server is null || key is null || One("--pool") is not { } pool) throw new FormatException("--server, --key (or TAIVERNS_KEY) and --pool go together.");
        return (server, pool, key);
    }
    var connection = One("--url") is { } url ? ConnectionString.Parse(url) : ConnectionString.FromEnvironment();
    return (connection.Server, connection.Pool, connection.Key);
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

// A command understood but not done, such as a download nobody said yes to: why, and what to do, without the usage.
int Refuse(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
