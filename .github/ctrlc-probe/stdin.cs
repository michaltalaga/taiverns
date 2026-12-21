// Throwaway: the watchdog's way of stopping its peon, alone: a watched peon whose input closes. Times its end.
// Usage: dotnet run stdin.cs -- <exe> <worker args...>
using System.Diagnostics;

var exe = args[0];
var home = Environment.GetEnvironmentVariable("PROBE_HOME") ?? Path.Combine(Path.GetTempPath(), "taiverns-probe-home");
var clock = Stopwatch.StartNew();
var lines = new List<string>();
void Add(string text) { lock (lines) lines.Add($"{clock.Elapsed.TotalSeconds,8:0.000} {text}"); }
var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
start.ArgumentList.Add("worker");
foreach (var a in args.Skip(1)) start.ArgumentList.Add(a);
start.ArgumentList.Add("--watched");
start.Environment["TAIVERNS_HOME"] = home;
var peon = Process.Start(start)!;
peon.OutputDataReceived += (_, e) => { if (e.Data is not null) Add(e.Data); };
peon.ErrorDataReceived += (_, e) => { if (e.Data is not null) Add("ERR " + e.Data); };
peon.BeginOutputReadLine();
peon.BeginErrorReadLine();
bool Said(string what) { lock (lines) return lines.Any(l => l.Contains(what)); }
while (!Said("couldn't reach the server") && clock.Elapsed < TimeSpan.FromMinutes(3) && !peon.HasExited) await Task.Delay(100);
await Task.Delay(3000);
Add("PROBE: ==== INPUT CLOSED ====");
var sent = clock.Elapsed;
peon.StandardInput.Close();
var ended = peon.WaitForExit(30_000);
Add(ended ? $"PROBE: the peon ended {(clock.Elapsed - sent).TotalSeconds:0.000} s after its input closed, exit code {peon.ExitCode}" : "PROBE: the peon still runs 30 s after its input closed");
if (!ended) peon.Kill(entireProcessTree: true);
lock (lines) foreach (var line in lines) Console.WriteLine(line);
