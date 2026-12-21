// Throwaway: measures how long the worker takes to end after a real Ctrl+C on Windows. Not for main.
using System.Diagnostics;
using System.Runtime.InteropServices;

var exe = args[0];
var scenario = args[1];
var workerArgs = args.Skip(2).ToList();
Native.FreeConsole();
Native.AllocConsole();
var home = Environment.GetEnvironmentVariable("PROBE_HOME") ?? Path.Combine(Path.GetTempPath(), "taiverns-probe-home");
Directory.CreateDirectory(home);
var clock = Stopwatch.StartNew();
var lines = new List<string>();
void Add(string text) { lock (lines) lines.Add($"{clock.Elapsed.TotalSeconds,8:0.000} {text}"); }
var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
start.ArgumentList.Add("worker");
foreach (var a in workerArgs) start.ArgumentList.Add(a);
start.Environment["TAIVERNS_HOME"] = home;
var worker = Process.Start(start)!;
worker.OutputDataReceived += (_, e) => { if (e.Data is not null) Add(e.Data); };
worker.ErrorDataReceived += (_, e) => { if (e.Data is not null) Add("ERR " + e.Data); };
worker.BeginOutputReadLine();
worker.BeginErrorReadLine();
bool Said(string what) { lock (lines) return lines.Any(l => l.Contains(what)); }
var deadline = Stopwatch.StartNew();
while (!Said("couldn't reach the server") && deadline.Elapsed < TimeSpan.FromMinutes(3) && !worker.HasExited) await Task.Delay(100);
// Like a browser with the page open: its event stream.
using var http = new HttpClient();
var sse = scenario.Contains("page") ? Task.Run(async () =>
{
    try
    {
        using var response = await http.GetAsync("http://localhost:8790/events", HttpCompletionOption.ResponseHeadersRead);
        using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[4096];
        while (await stream.ReadAsync(buffer) > 0) { }
        Add("PROBE: the page's event stream ended");
    }
    catch (Exception error) { Add("PROBE: event stream: " + error.GetType().Name + " " + error.Message); }
}) : Task.CompletedTask;
await Task.Delay(5000);
// Only the processes this probe started: another peon from the same program may run beside it.
var launched = DateTime.Now - clock.Elapsed - TimeSpan.FromSeconds(1);
var before = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)).Where(p => { try { return p.StartTime >= launched; } catch (Exception) { return false; } }).Select(p => p.Id).ToList();
Add($"PROBE: processes before: {string.Join(", ", before)}");
Native.SetConsoleCtrlHandler(0, true);
Add("PROBE: ==== CTRL+C ====");
var sent = clock.Elapsed;
Native.GenerateConsoleCtrlEvent(0, 0);
// Each process's end, timed on its own: the first is the one started, the others the peon it started.
var watched = before.Select(id => { try { return Process.GetProcessById(id); } catch (ArgumentException) { return null; } }).OfType<Process>().ToList();
var ends = new Dictionary<int, double>();
var waiting = Stopwatch.StartNew();
while (ends.Count < watched.Count && waiting.Elapsed < TimeSpan.FromSeconds(60))
{
    foreach (var p in watched.Where(p => !ends.ContainsKey(p.Id)))
        if (p.HasExited) { ends[p.Id] = (clock.Elapsed - sent).TotalSeconds; Add($"PROBE: process {p.Id}{(p.Id == worker.Id ? " (the one started)" : "")} ended {ends[p.Id]:0.000} s after Ctrl+C"); }
    await Task.Delay(10);
}
var exited = ends.ContainsKey(worker.Id);
var took = clock.Elapsed - sent;
foreach (var p in watched.Where(p => !ends.ContainsKey(p.Id))) Add($"PROBE: process {p.Id} still runs 60 s after Ctrl+C");
if (!exited) worker.Kill(entireProcessTree: true);
await Task.Delay(500);
lock (lines) foreach (var line in lines) Console.WriteLine(line);
Console.WriteLine($"RESULT {scenario}: {(exited ? $"{ends.GetValueOrDefault(worker.Id):0.000} s" : "did not end within 60 s")}");
File.WriteAllLines(Path.Combine(Path.GetTempPath(), $"taiverns-ctrlc-{scenario}.txt"), lines);

static class Native
{
    [DllImport("kernel32.dll")] public static extern bool FreeConsole();
    [DllImport("kernel32.dll")] public static extern bool AllocConsole();
    [DllImport("kernel32.dll")] public static extern bool SetConsoleCtrlHandler(nint handler, bool add);
    [DllImport("kernel32.dll")] public static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
}
