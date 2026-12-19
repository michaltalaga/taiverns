using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Taiverns.Worker.Plugins.TrellisCpp;

/// <summary>One mesh asked of a server of the trellis.cpp family: where it is posted, and the form it sends.</summary>
internal interface IMeshAsk
{
    /// <summary>The server's path the ask is posted to.</summary>
    string Endpoint { get; }

    /// <summary>The form posted: the pictures and the settings.</summary>
    MultipartFormDataContent Form();
}

/// <summary>One mesh asked of trellis.cpp's server: the picture's bytes as the job gave them, the seed, the resolution, and whether the server removes the background.</summary>
internal sealed record MeshAsk(byte[] Picture, long Seed, int Resolution, bool RemoveBackground) : IMeshAsk
{
    public string Endpoint => "generate";

    public MultipartFormDataContent Form()
    {
        var form = new MultipartFormDataContent();
        form.Add(TrellisServer.Picture(Picture), "image", "input.png");
        form.Add(new StringContent(Seed.ToString(CultureInfo.InvariantCulture)), "seed");
        form.Add(new StringContent(Resolution.ToString(CultureInfo.InvariantCulture)), "resolution");
        // Without it the server keeps a picture's own transparency, and removes the background of one without any.
        if (RemoveBackground) form.Add(new StringContent("birefnet"), "bg_removal");
        return form;
    }
}

/// <summary>
/// Where a server runs from: the engine's folder, the folder of the model's files under their roles' names, a folder for its
/// own files, and the GPU it runs on, where there is one to name.
/// </summary>
internal sealed record ServerStart(DirectoryInfo Engine, DirectoryInfo Models, DirectoryInfo Temp, Gpu? Gpu = null);

/// <summary>A running trellis.cpp server, as the plugin uses it; tests give one of their own.</summary>
internal interface IMeshServer : IDisposable
{
    /// <summary>Whether it still runs: one that ended is started again for the next job.</summary>
    bool Running { get; }

    /// <summary>
    /// Makes a mesh: the GLB the server answered, or a <see cref="MeshServerException"/> with what it said or how it ended.
    /// Every line it prints meanwhile goes to <paramref name="line"/>. The server can't be told to stop a mesh: on
    /// cancellation the caller ends the server.
    /// </summary>
    Task<byte[]> MakeAsync(IMeshAsk ask, Action<string> line, CancellationToken cancellation);
}

/// <summary>
/// Why the server made no mesh, with the last lines it printed: its answer's status and what it said, or, when it ended on
/// the way or as it started, its exit code.
/// </summary>
internal sealed class MeshServerException(string message, IReadOnlyList<string> tail, int? status = null, int? exitCode = null) : Exception(message)
{
    public IReadOnlyList<string> Tail { get; } = tail;

    public int? Status { get; } = status;

    public int? ExitCode { get; } = exitCode;

    /// <summary>Whether it ended: as it started, or on the way.</summary>
    public bool Ended => ExitCode is not null;
}

/// <summary>
/// trellis.cpp's own server, trellis-server, run beside the peon (CONTEXT.md, decision 53), or a fork's server of the same
/// name and flags: on a free port of this machine only, with --require-gpu, so that a GPU that can't be used fails the job
/// rather than leaving it to the CPU for hours. It reads the model's files from a folder at every mesh, so it holds no GPU
/// memory between jobs, and starts in a second. It runs on the GPU its build was chosen for, which it is told through its
/// environment (<see cref="Environment"/>). One mesh is a POST of an ask's form to the ask's path (<see cref="IMeshAsk"/>);
/// the answer is the GLB. What it prints goes to the peon's log, and its last lines are kept for failures.
/// </summary>
internal sealed partial class TrellisServer : IMeshServer
{
    /// <summary>The executable, in the engine's folder.</summary>
    public static string Executable { get; } = OperatingSystem.IsWindows() ? "trellis-server.exe" : "trellis-server";

    private const int TailLines = 40;
    private static readonly TimeSpan StartTime = TimeSpan.FromMinutes(2);

    private readonly Process process;
    private readonly HttpClient http;
    private readonly Lock gate = new();
    private readonly Queue<string> tail = new();
    private Action<string>? listener;

    private TrellisServer(Process process, int port)
    {
        this.process = process;
        http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/"), Timeout = Timeout.InfiniteTimeSpan };
    }

    public bool Running => !process.HasExited;

    /// <summary>
    /// What the server is started with, beside the peon's own environment. The server writes each mesh's picture and GLB beside
    /// each other in the system's folder for temporary files, by a counter of its own: TMP and TEMP on Windows, and TMPDIR
    /// elsewhere, give every server one of its own, so that two peons' servers can't collide. And it is told the GPU to run
    /// on, which it would otherwise choose for itself: a CUDA build takes the first CUDA lists, and a Vulkan build the GPU that
    /// reports the most memory, which may be one built into the processor, whose memory is the machine's. CUDA_VISIBLE_DEVICES
    /// leaves a CUDA build the GPU of that UUID alone, and GGML_VK_VISIBLE_DEVICES a Vulkan build the one in that place.
    /// </summary>
    internal static Dictionary<string, string> Environment(ServerStart start)
    {
        var environment = new Dictionary<string, string> { ["TMP"] = start.Temp.FullName, ["TEMP"] = start.Temp.FullName, ["TMPDIR"] = start.Temp.FullName };
        if (start.Gpu?.Uuid is { } uuid) environment["CUDA_VISIBLE_DEVICES"] = uuid;
        if (start.Gpu?.Vulkan is { } vulkan) environment["GGML_VK_VISIBLE_DEVICES"] = vulkan.ToString(CultureInfo.InvariantCulture);
        return environment;
    }

    /// <summary>Starts a server and waits until it answers; throws <see cref="MeshServerException"/> with what it printed when it doesn't.</summary>
    public static async Task<IMeshServer> StartAsync(ServerStart start, Logger log, CancellationToken cancellation)
    {
        var executable = Path.Combine(start.Engine.FullName, Executable);
        if (!File.Exists(executable)) throw new MeshServerException($"The engine's folder {start.Engine.FullName} has no {Executable}.", []);
        var port = FreePort();
        TrellisServer? server = null;
        var early = new List<string>();
        var process = ChildProcesses.Start(executable, ["--models", start.Models.FullName, "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture), "--require-gpu"], start.Engine.FullName, Environment(start), text =>
        {
            log("trellis.cpp: " + text);
            if (Volatile.Read(ref server) is { } started) started.Heard(text);
            else lock (early) early.Add(text);
        });
        var made = new TrellisServer(process, port);
        lock (early)
        {
            foreach (var text in early) made.Heard(text);
            Volatile.Write(ref server, made);
        }
        try
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (process.HasExited) throw new MeshServerException($"trellis-server ended as it started (exit code {ChildProcesses.ExitCode(process.ExitCode)}).", made.Tail(), exitCode: process.ExitCode);
                if (await made.HealthyAsync(cancellation)) return made;
                if (clock.Elapsed > StartTime) throw new MeshServerException($"trellis-server didn't answer within {StartTime.TotalMinutes} minutes of starting.", made.Tail());
                await Task.Delay(250, cancellation);
            }
        }
        catch
        {
            made.Dispose();
            throw;
        }
    }

    public async Task<byte[]> MakeAsync(IMeshAsk ask, Action<string> line, CancellationToken cancellation)
    {
        lock (gate)
        {
            listener = line;
            tail.Clear();
        }
        try
        {
            using var form = ask.Form();
            HttpResponseMessage response;
            try
            {
                response = await http.PostAsync(ask.Endpoint, form, cancellation);
            }
            catch (Exception error) when (error is HttpRequestException or IOException && !cancellation.IsCancellationRequested)
            {
                await WaitForEndAsync();
                throw process.HasExited
                    ? new MeshServerException($"trellis-server ended on the way (exit code {ChildProcesses.ExitCode(process.ExitCode)}).", Tail(), exitCode: process.ExitCode)
                    : new MeshServerException($"The request to trellis-server failed: {error.Message}", Tail());
            }
            using (response)
            {
                var body = await response.Content.ReadAsByteArrayAsync(cancellation);
                if (response.IsSuccessStatusCode) return body;
                throw new MeshServerException($"trellis-server answered {(int)response.StatusCode}: {Said(body)}", Tail(), status: (int)response.StatusCode);
            }
        }
        finally
        {
            lock (gate) listener = null;
        }
    }

    public void Dispose()
    {
        ChildProcesses.Stop(process);
        process.Dispose();
        http.Dispose();
    }

    /// <summary>
    /// The stage a line of trellis.cpp's begins, its number among the stages and how many it counts ("[4/7] shape SLAT flow
    /// (512)"), the paths it names left out; null for any other line.
    /// </summary>
    internal static (string Stage, int Number, int Of)? Stage(string line)
    {
        var match = StageLine().Match(line.Trim());
        if (!match.Success) return null;
        var words = PathTail().Replace(match.Groups[3].Value, "").Trim();
        return (words, int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The step a line of trellis.cpp's says a flow is at, of how many ("[flow] [######..............]  4/12    6.1s  ~12s
    /// left"); null for any other line, the flow's last ("[flow] 12 steps, 22 forwards, 16.5s") among them.
    /// </summary>
    internal static (int Step, int Steps)? FlowStep(string line)
    {
        var match = FlowLine().Match(line.Trim());
        if (!match.Success) return null;
        return (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>A picture as a part of a form, its bytes as they are.</summary>
    internal static ByteArrayContent Picture(byte[] bytes)
    {
        var picture = new ByteArrayContent(bytes);
        picture.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return picture;
    }

    /// <summary>What the server said in an answer that isn't a mesh: the error of its JSON, or its text.</summary>
    internal static string Said(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body).Trim();
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String) return error.GetString() ?? text;
        }
        catch (JsonException)
        {
            // Plain text.
        }
        return text.Length == 0 ? "nothing" : text;
    }

    private void Heard(string text)
    {
        Action<string>? to;
        lock (gate)
        {
            tail.Enqueue(text);
            while (tail.Count > TailLines) tail.Dequeue();
            to = listener;
        }
        to?.Invoke(text);
    }

    private List<string> Tail()
    {
        lock (gate) return [.. tail];
    }

    private async Task<bool> HealthyAsync(CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var response = await http.GetAsync("health", timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Gives a server whose connection broke a few seconds to end, which says it crashed; its output is read to the end meanwhile.</summary>
    private async Task WaitForEndAsync()
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await process.WaitForExitAsync(wait.Token); }
        catch (OperationCanceledException) { }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [GeneratedRegex(@"^\[(\d+)/(\d+)\]\s+(.+)$")]
    private static partial Regex StageLine();

    [GeneratedRegex(@"^\[flow\]\s+\[[#.]*\]\s+(\d+)/(\d+)\s")]
    private static partial Regex FlowLine();

    // A path at the end of a stage's words: "preprocess C:\…\trellis-req-0.png (512)" keeps "preprocess".
    [GeneratedRegex(@"\s+(?:[A-Za-z]:\\|/).*$")]
    private static partial Regex PathTail();
}
