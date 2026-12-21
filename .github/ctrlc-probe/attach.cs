// Throwaway: sends Ctrl+C to the console of a peon that already runs, as a key press there would, and times each of its processes' end.
// Usage: dotnet run attach.cs -- <pid of the process whose console it is> <pid> [<pid> ...]
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

var pids = args.Select(int.Parse).ToList();
var processes = pids.Select(Process.GetProcessById).ToList();
var clock = Stopwatch.StartNew();
var lines = new List<string>();
void Add(string text) => lines.Add($"{clock.Elapsed.TotalSeconds,8:0.000} {text}");
Native.FreeConsole();
if (!Native.AttachConsole((uint)pids[0])) { Console.Error.WriteLine($"AttachConsole failed: {Marshal.GetLastWin32Error()}"); return 1; }
Native.SetConsoleCtrlHandler(0, true);
foreach (var p in processes) Add($"process {p.Id} {p.ProcessName}: working set {p.WorkingSet64 / 1048576} MB, private {p.PrivateMemorySize64 / 1048576} MB");
Add("==== CTRL+C ====");
Native.GenerateConsoleCtrlEvent(0, 0);
var ends = new Dictionary<int, double>();
var sampled = TimeSpan.Zero;
while (ends.Count < processes.Count && clock.Elapsed < TimeSpan.FromSeconds(90))
{
    foreach (var p in processes.Where(p => !ends.ContainsKey(p.Id)))
    {
        if (p.HasExited) { ends[p.Id] = clock.Elapsed.TotalSeconds; Add($"process {p.Id} ended, exit code {p.ExitCode}"); continue; }
        if (clock.Elapsed - sampled >= TimeSpan.FromMilliseconds(250))
        {
            try { p.Refresh(); Add($"process {p.Id}: working set {p.WorkingSet64 / 1048576} MB, threads {p.Threads.Count}, CPU {p.TotalProcessorTime.TotalSeconds:0.00} s"); } catch (Exception) { }
        }
    }
    if (clock.Elapsed - sampled >= TimeSpan.FromMilliseconds(250)) sampled = clock.Elapsed;
    await Task.Delay(10);
}
foreach (var p in processes.Where(p => !ends.ContainsKey(p.Id))) Add($"process {p.Id} still runs 90 s after Ctrl+C");
// What the console shows now, its last 40 rows.
var output = Native.CreateFile("CONOUT$", 0xC0000000, 3, 0, 3, 0, 0);
if (Native.GetConsoleScreenBufferInfo(output, out var info))
{
    var last = info.CursorY;
    for (var row = Math.Max(0, last - 40); row <= last; row++)
    {
        var text = new StringBuilder(info.SizeX);
        Native.ReadConsoleOutputCharacter(output, text, (uint)info.SizeX, (uint)(row << 16), out var read);
        lines.Add("CONSOLE " + text.ToString(0, (int)read).TrimEnd());
    }
}
Native.FreeConsole();
var file = Path.Combine(Path.GetTempPath(), "taiverns-ctrlc-own.txt");
File.WriteAllLines(file, lines);
foreach (var line in lines) Console.WriteLine(line);
return 0;

static class Native
{
    [DllImport("kernel32.dll")] public static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll")] public static extern bool SetConsoleCtrlHandler(nint handler, bool add);
    [DllImport("kernel32.dll")] public static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern nint CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll")] public static extern bool GetConsoleScreenBufferInfo(nint output, out ScreenBufferInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool ReadConsoleOutputCharacter(nint output, StringBuilder text, uint length, uint coord, out uint read);

    [StructLayout(LayoutKind.Sequential)]
    public struct ScreenBufferInfo
    {
        public short SizeX, SizeY, CursorX, CursorY;
        public ushort Attributes;
        public short Left, Top, Right, Bottom, MaxX, MaxY;
    }
}
