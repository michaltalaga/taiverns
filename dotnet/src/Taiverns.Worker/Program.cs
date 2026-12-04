// The command: taiverns worker --server https://… --key … --pool … [--pool …] [--plugin …] [--cache …]
// The key may come from TAIVERNS_KEY instead, which keeps it out of the list of processes.

using Taiverns.Worker;
using Taiverns.Worker.Plugins;

const string usage = "Usage: taiverns worker --server <url> --key <worker key> --pool <pool> [--pool <pool> …] [--plugin <name> …] [--cache <folder>]\n       The key may also come from TAIVERNS_KEY.";

if (args.Length == 0 || args[0] != "worker")
{
    Console.Error.WriteLine(usage);
    return 2;
}

Uri? server = null;
var key = Environment.GetEnvironmentVariable("TAIVERNS_KEY");
var pools = new List<string>();
var pluginNames = new List<string>();
var cache = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "taiverns", "worker"));
for (var index = 1; index < args.Length; index++)
{
    var value = index + 1 < args.Length ? args[index + 1] : null;
    if (value is null) { Console.Error.WriteLine($"{args[index]} needs a value.\n{usage}"); return 2; }
    switch (args[index])
    {
        case "--server": server = new Uri(value); break;
        case "--key": key = value; break;
        case "--pool": pools.Add(value); break;
        case "--plugin": pluginNames.Add(value); break;
        case "--cache": cache = new DirectoryInfo(value); break;
        default: Console.Error.WriteLine($"Unknown option {args[index]}.\n{usage}"); return 2;
    }
    index++;
}
if (server is null || key is null || pools.Count == 0) { Console.Error.WriteLine(usage); return 2; }

var available = BuiltInPlugins.All.Select(create => create()).ToDictionary(PluginNames.Of);
var unknown = pluginNames.Where(name => !available.ContainsKey(name)).ToList();
if (unknown.Count > 0) { Console.Error.WriteLine($"No such plugin: {string.Join(", ", unknown)}. Built in: {(available.Count == 0 ? "none yet" : string.Join(", ", available.Keys))}."); return 2; }

var worker = new TaivernsWorker(new WorkerOptions(server, key, pools, cache), pluginNames.Select(name => available[name]), log: line => Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} {line}"));
if (worker.Plugins.Count == 0) Console.WriteLine("No plugins are turned on: this worker will take no jobs.");
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, pressed) => { pressed.Cancel = true; stop.Cancel(); };
Console.WriteLine($"taiverns worker {TaivernsWorker.Version}, serving {string.Join(", ", pools)} at {server}.");
await worker.RunAsync(stop.Token);
return 0;
