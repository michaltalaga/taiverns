using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins;

/// <summary>
/// A server an engine brings, and how it is started beside the peon: the engine's name, for the log; the server's program,
/// without Windows' .exe, in the engine's folder; its arguments for the port it is given; what its environment has beside the
/// peon's own; and the path that answers once it is up.
/// </summary>
internal sealed record EngineServerStart(string Engine, string Program, DirectoryInfo Folder, Func<int, IReadOnlyList<string>> Arguments, IReadOnlyDictionary<string, string> Environment, string HealthPath = "health");

/// <summary>
/// An engine's own server, run beside the peon rather than in its process (CONTEXT.md, decision 53): on a free port the
/// plugin has it listen on, tied to the peon, and asked over HTTP. What it prints goes to the peon's log, and its last lines
/// are kept for failures. What the server is asked, and what its lines mean, is its plugin's to know.
/// </summary>
internal sealed class EngineServer : IDisposable
{
    private const int TailLines = 40;
    private static readonly TimeSpan StartTime = TimeSpan.FromMinutes(2), ProveTime = TimeSpan.FromSeconds(30);

    private readonly string program;
    private readonly Process process;
    private readonly Lock gate = new();
    private readonly Queue<string> tail = new();
    private Action<string>? listener;

    private EngineServer(string program, Process process, int port)
    {
        this.program = program;
        this.process = process;
        Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/"), Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>What asks the server, its paths relative to the server's root; with no time limit of its own.</summary>
    public HttpClient Http { get; }

    /// <summary>Whether it still runs: one that ended is started again for the next job.</summary>
    public bool Running => !process.HasExited;

    /// <summary>A program's file, in the engine's folder.</summary>
    public static string FileOf(string program) => OperatingSystem.IsWindows() ? program + ".exe" : program;

    /// <summary>
    /// What tells a server the GPU to run on, which it would otherwise choose for itself: a CUDA build takes the first CUDA
    /// lists, and a Vulkan build the GPU that reports the most memory, which may be one built into the processor, whose memory
    /// is the machine's. CUDA_VISIBLE_DEVICES leaves a CUDA build the GPU of that UUID alone, and GGML_VK_VISIBLE_DEVICES a
    /// Vulkan build of ggml the one in that place.
    /// </summary>
    public static Dictionary<string, string> GpuEnvironment(Gpu? gpu)
    {
        var environment = new Dictionary<string, string>();
        if (gpu?.Uuid is { } uuid) environment["CUDA_VISIBLE_DEVICES"] = uuid;
        if (gpu?.Vulkan is { } vulkan) environment["GGML_VK_VISIBLE_DEVICES"] = vulkan.ToString(CultureInfo.InvariantCulture);
        return environment;
    }

    /// <summary>
    /// Proves that a build of <paramref name="engine"/>'s is one and that its program starts, its libraries loading, by
    /// running it with <paramref name="arguments"/>, which have it say something and end with <paramref name="exitCode"/>: the
    /// lines it said. Throws <see cref="EngineException"/> where it doesn't.
    /// </summary>
    public static IReadOnlyList<string> Prove(string engine, string program, DirectoryInfo folder, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null, int exitCode = 0)
    {
        var file = FileOf(program);
        var executable = Path.Combine(folder.FullName, file);
        if (!File.Exists(executable)) throw new EngineException($"{folder.FullName} has no {file}: it isn't a build of {engine}.");
        var said = new List<string>();
        using var process = ChildProcesses.Start(executable, arguments, folder.FullName, environment ?? new Dictionary<string, string>(), line => { lock (said) said.Add(line); });
        if (!process.WaitForExit(ProveTime))
        {
            ChildProcesses.Stop(process);
            throw new EngineException($"{file} didn't answer {string.Join(' ', arguments)} within {ProveTime.TotalSeconds} seconds.");
        }
        process.WaitForExit();
        if (process.ExitCode != exitCode) throw new EngineException($"{file} didn't start (exit code {ChildProcesses.ExitCode(process.ExitCode)}){(said.Count > 0 ? $": {string.Join(" ", said.Take(3))}" : ".")}");
        return said;
    }

    /// <summary>Starts a server and waits until it answers; throws <see cref="EngineServerException"/> with what it printed when it doesn't.</summary>
    public static async Task<EngineServer> StartAsync(EngineServerStart start, Logger log, CancellationToken cancellation)
    {
        var executable = Path.Combine(start.Folder.FullName, FileOf(start.Program));
        if (!File.Exists(executable)) throw new EngineServerException($"The engine's folder {start.Folder.FullName} has no {FileOf(start.Program)}.", []);
        var port = FreePort();
        EngineServer? server = null;
        var early = new List<string>();
        var process = ChildProcesses.Start(executable, start.Arguments(port), start.Folder.FullName, start.Environment, text =>
        {
            log($"{start.Engine}: {text}");
            if (Volatile.Read(ref server) is { } started) started.Heard(text);
            else lock (early) early.Add(text);
        });
        var made = new EngineServer(start.Program, process, port);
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
                if (process.HasExited) throw new EngineServerException($"{start.Program} ended as it started (exit code {ChildProcesses.ExitCode(process.ExitCode)}).", made.Tail(), exitCode: process.ExitCode);
                if (await made.AnswersAsync(start.HealthPath, cancellation)) return made;
                if (clock.Elapsed > StartTime) throw new EngineServerException($"{start.Program} didn't answer within {StartTime.TotalMinutes} minutes of starting.", made.Tail());
                await Task.Delay(250, cancellation);
            }
        }
        catch
        {
            made.Dispose();
            throw;
        }
    }

    /// <summary>Runs one job's work with the server: the last lines kept are that work's alone, and each it prints meanwhile goes to <paramref name="line"/>.</summary>
    public async Task<T> ListenAsync<T>(Action<string> line, Func<Task<T>> work)
    {
        lock (gate)
        {
            listener = line;
            tail.Clear();
        }
        try { return await work(); }
        finally
        {
            lock (gate) listener = null;
        }
    }

    /// <summary>
    /// Asks the server with <paramref name="send"/>: its answer's bytes, or an <see cref="EngineServerException"/> with what it
    /// said instead, or how it ended on the way.
    /// </summary>
    public async Task<byte[]> AskAsync(Func<HttpClient, Task<HttpResponseMessage>> send, CancellationToken cancellation)
    {
        try
        {
            using var response = await send(Http);
            var body = await response.Content.ReadAsByteArrayAsync(cancellation);
            if (response.IsSuccessStatusCode) return body;
            throw Refused(Said(body), (int)response.StatusCode);
        }
        catch (Exception error) when (error is HttpRequestException or IOException && !cancellation.IsCancellationRequested)
        {
            await WaitForEndAsync();
            throw process.HasExited
                ? new EngineServerException($"{program} ended on the way (exit code {ChildProcesses.ExitCode(process.ExitCode)}).", Tail(), exitCode: process.ExitCode)
                : new EngineServerException($"The request to {program} failed: {error.Message}", Tail());
        }
    }

    /// <summary>What the server answered instead of what it was asked for, as the failure it is, with its last lines.</summary>
    public EngineServerException Refused(string said, int status) => new($"{program} answered {status.ToString(CultureInfo.InvariantCulture)}: {said}", Tail(), status: status);

    /// <summary>What a server said in an answer that isn't what it was asked for: the error of its JSON, or the message in that error, or its text.</summary>
    internal static string Said(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body).Trim();
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)) error = message;
                if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? text;
            }
        }
        catch (JsonException)
        {
            // Plain text.
        }
        return text.Length == 0 ? "nothing" : text;
    }

    /// <summary>Ends the server, for a caller that can't let it go on: it is no longer running, and is still to be disposed of.</summary>
    public void Stop() => ChildProcesses.Stop(process);

    public void Dispose()
    {
        ChildProcesses.Stop(process);
        process.Dispose();
        Http.Dispose();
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

    private async Task<bool> AnswersAsync(string path, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var response = await Http.GetAsync(path, timeout.Token);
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
}

/// <summary>
/// Why an engine's server didn't do what it was asked, with the last lines it printed: its answer's status and what it said,
/// or, when it ended on the way or as it started, its exit code.
/// </summary>
internal sealed class EngineServerException(string message, IReadOnlyList<string> tail, int? status = null, int? exitCode = null) : Exception(message)
{
    /// <summary>How many of the last lines a job's failure tells.</summary>
    private const int ToldLines = 6;

    public IReadOnlyList<string> Tail { get; } = tail;

    public int? Status { get; } = status;

    public int? ExitCode { get; } = exitCode;

    /// <summary>Whether it ended: as it started, or on the way.</summary>
    public bool Ended => ExitCode is not null;

    /// <summary>
    /// The job's failure, at its attempt <paramref name="attempt"/>, in making <paramref name="made"/> ("mesh"). Running out
    /// of memory, on the GPU or in RAM, may not happen on a peon with more, so another may try. A server that crashed for
    /// another reason may have met a fault of the machine's, so the job is tried again once; crashing twice, it fails
    /// (CONTEXT.md, decision 7). What the server refused would fail everywhere.
    /// </summary>
    public PluginException Failure(int attempt, string made)
    {
        var said = string.Join(" | ", Tail.TakeLast(ToldLines).Select(line => line.Trim()));
        var detail = said.Length > 0 ? $" Its last lines: {said}" : "";
        if (OutOfMemory.Says(Message) || OutOfMemory.Says(string.Join("\n", Tail))) return new PluginException($"{Message} (not enough free GPU memory or RAM for this {made} on this peon){detail}", "outOfMemory", retryable: true);
        if (Status is >= 400 and < 500) return Fields.Invalid(Message);
        if (Status is not null) return new PluginException(Message + detail, "generationFailed");
        if (Ended) return new PluginException(Message + detail, "engineCrashed", retryable: attempt < 2);
        return new PluginException(Message + detail, "engineFailed", retryable: true);
    }
}
