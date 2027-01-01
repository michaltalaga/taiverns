using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.LlamaCpp;

/// <summary>
/// Where a server runs from: the engine's folder, the model's two files, and the GPU it runs on, by llama.cpp's name for it
/// ("CUDA0") and as the peon found it; null for both on the CPU.
/// </summary>
internal sealed record LlamaServerStart(DirectoryInfo Engine, FileInfo Model, FileInfo Projector, string? Device = null, Gpu? Gpu = null);

/// <summary>A running llama.cpp server with a speech model, as the plugin uses it; tests give one of their own.</summary>
internal interface ISpeechServer : IRunningServer
{
    /// <summary>
    /// Says a text, as <paramref name="direction"/> has it, in the voice of the recording given, or, without one, in a voice
    /// that the direction describes: its WAV, or an <see cref="EngineServerException"/> with what the server said or how it
    /// ended. On cancellation the caller ends the server.
    /// </summary>
    Task<byte[]> SayAsync(string text, string? direction, byte[]? voice, long seed, CancellationToken cancellation);
}

/// <summary>
/// llama.cpp's own server, llama-server, run beside the peon (<see cref="EngineServer"/>; CONTEXT.md, decision 90). It holds
/// the whole model on the GPU from its start to its end. It is told the GPU by name, and to keep every layer there, so that
/// a GPU it can't use fails the job rather than leaving it to the CPU.
/// </summary>
internal sealed partial class LlamaServer : ISpeechServer
{
    /// <summary>The program, in the engine's folder.</summary>
    public const string Program = "llama-server";

    private const string Engine = "llama.cpp";

    /// <summary>How much the model keeps in mind, in tokens: a voice of 30 seconds, the longest line and its speech, with room to spare.</summary>
    private const int Context = 4096;

    private readonly EngineServer server;

    private LlamaServer(EngineServer server) => this.server = server;

    public bool Running => server.Running;

    /// <summary>
    /// Proves that <paramref name="folder"/> holds a build whose server starts, by having it list the devices it finds, with
    /// <paramref name="gpu"/>, where given, the only one it may see. None is listed on a machine without a GPU it can use.
    /// </summary>
    public static IReadOnlyList<EngineDevice> Prove(DirectoryInfo folder, Gpu? gpu) =>
        Devices(EngineServer.Prove(Engine, Program, folder, ["--list-devices"], EngineServer.GpuEnvironment(gpu)));

    /// <summary>The devices in what the server lists, each on a line of its own: <c>  CUDA0: my GPU (16375 MiB, 15000 MiB free)</c>.</summary>
    internal static IReadOnlyList<EngineDevice> Devices(IEnumerable<string> said) =>
        [.. said.Select(line => DeviceLine().Match(line)).Where(match => match.Success).Select(match => new EngineDevice(match.Groups[1].Value, match.Groups[2].Value))];

    /// <summary>Starts a server and waits until it has the model loaded; throws <see cref="EngineServerException"/> with what it printed when it doesn't.</summary>
    public static async Task<ISpeechServer> StartAsync(LlamaServerStart start, Logger log, CancellationToken cancellation) => new LlamaServer(await EngineServer.StartAsync(
        new EngineServerStart(Engine, Program, start.Engine, port => Arguments(start, port), EngineServer.GpuEnvironment(start.Gpu)), log, cancellation));

    internal static IReadOnlyList<string> Arguments(LlamaServerStart start, int port) =>
    [
        "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture),
        "--model", start.Model.FullName, "--mmproj", start.Projector.FullName,
        "--parallel", "1", "--ctx-size", Context.ToString(CultureInfo.InvariantCulture),
        .. start.Device is { } device ? ["--device", device, "--gpu-layers", "all", "--fit", "off"] : Array.Empty<string>(),
    ];

    public Task<byte[]> SayAsync(string text, string? direction, byte[]? voice, long seed, CancellationToken cancellation) => server.ListenAsync(_ => { }, async () =>
    {
        using var body = new StringContent(Body(text, direction, voice, seed).ToJsonString(), Encoding.UTF8, "application/json");
        return await server.AskAsync(http => http.PostAsync("tts", body, cancellation), cancellation);
    });

    public void Dispose() => server.Dispose();

    /// <summary>What a text is asked of the server with: VoxCPM2 takes its direction in parentheses before it.</summary>
    internal static JsonObject Body(string text, string? direction, byte[]? voice, long seed)
    {
        var body = new JsonObject { ["input"] = direction is null ? text : $"({direction}){text}", ["seed"] = seed };
        if (voice is not null) body["speaker_ref_b64"] = Convert.ToBase64String(voice);
        return body;
    }

    [GeneratedRegex(@"^\s+(\S+): (.+) \(\d+ MiB, \d+ MiB free\)\s*$")]
    private static partial Regex DeviceLine();
}
