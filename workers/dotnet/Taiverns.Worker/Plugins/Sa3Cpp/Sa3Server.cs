using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.Sa3Cpp;

/// <summary>Where a server runs from: the engine's folder, the folder of the model's files under the names it finds them by, and the GPU it runs on, where there is one to name.</summary>
internal sealed record SoundServerStart(DirectoryInfo Engine, DirectoryInfo Models, Gpu? Gpu = null);

/// <summary>A running sa3.cpp server, as the plugin uses it; tests give one of their own.</summary>
internal interface ISoundServer : IRunningServer
{
    /// <summary>
    /// Makes a sound with the seed given: its WAV, or an <see cref="EngineServerException"/> with what the server said or how
    /// it ended. What the server is at goes to <paramref name="progress"/> as it changes. The server can't be told to stop a
    /// sound: on cancellation the caller ends the server.
    /// </summary>
    Task<byte[]> MakeAsync(SoundRequest request, long seed, Action<Progress> progress, CancellationToken cancellation);
}

/// <summary>
/// sa3.cpp's own server, sa3-server, run beside the peon (<see cref="EngineServer"/>; CONTEXT.md, decision 85). It reads a
/// model at every sound, one part after another, and lets each go before the next, so it holds no GPU memory between jobs. A
/// sound is asked for with a POST, which answers at once with a job's id; the job is then asked after until it is done, its
/// WAV in the last answer.
/// </summary>
internal sealed class Sa3Server : ISoundServer
{
    /// <summary>The program, in the engine's folder.</summary>
    public const string Program = "sa3-server";

    /// <summary>The model's and the encoding's names in the files' names below: the server finds a model's files by them, and reads what they are from the files.</summary>
    private const string Model = "model", Encoding = "f16";

    /// <summary>What the server prints when it runs on the CPU, for want of a GPU it can use.</summary>
    private const string OnTheCpu = "[sa3] backend: CPU";

    private static readonly TimeSpan AskAfter = TimeSpan.FromMilliseconds(250);

    /// <summary>The name the server finds each role's file by, for a model named <see cref="Model"/>.</summary>
    public static IReadOnlyDictionary<string, string> FileNames { get; } = new Dictionary<string, string>
    {
        [Sa3CppPlugin.Diffusion] = $"stable-audio-3-{Model}-dit-any-F16.gguf",
        [Sa3CppPlugin.Vae] = $"stable-audio-3-{Model}-same-any-F16.gguf",
        [Sa3CppPlugin.Conditioner] = $"stable-audio-3-{Model}-conditioner-any.gguf",
        [Sa3CppPlugin.TextEncoder] = "t5gemma-b-b-ul2-encoder-any-F16.gguf",
        [Sa3CppPlugin.Tokenizer] = "t5gemma-b-b-ul2-v1.0-vocab.gguf",
    };

    private readonly EngineServer server;
    private readonly bool needsGpu;

    private Sa3Server(EngineServer server, bool needsGpu)
    {
        this.server = server;
        this.needsGpu = needsGpu;
    }

    public bool Running => server.Running;

    /// <summary>What the server is started with, beside the peon's own environment: the GPU it runs on, and the longest sound it takes, 5 minutes when not told.</summary>
    internal static Dictionary<string, string> Environment(Gpu? gpu) =>
        new(EngineServer.GpuEnvironment(gpu)) { ["SA3_MAX_DURATION"] = SoundRequest.MostSeconds.ToString(CultureInfo.InvariantCulture) };

    /// <summary>Starts a server and waits until it answers; throws <see cref="EngineServerException"/> with what it printed when it doesn't.</summary>
    public static async Task<ISoundServer> StartAsync(SoundServerStart start, Logger log, CancellationToken cancellation) => new Sa3Server(await EngineServer.StartAsync(
        new EngineServerStart("sa3.cpp", Program, start.Engine, port => ["--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture), "--models-dir", start.Models.FullName, "--model", Model, "--encoding", Encoding], Environment(start.Gpu)), log, cancellation), needsGpu: start.Gpu is not null);

    public Task<byte[]> MakeAsync(SoundRequest request, long seed, Action<Progress> progress, CancellationToken cancellation)
    {
        var onTheCpu = false;
        return server.ListenAsync(line => onTheCpu |= needsGpu && line.StartsWith(OnTheCpu, StringComparison.Ordinal), async () =>
        {
            var job = Text(await AskAsync(http => http.PostAsync("generate", Json(Body(request, seed)), cancellation), cancellation), "session_id") ?? throw server.Refused("no job", 500);
            Progress? last = null;
            while (true)
            {
                var answer = await AskAsync(http => http.GetAsync($"poll_status/{job}?consume=1", cancellation), cancellation);
                if (onTheCpu)
                {
                    server.Stop();
                    throw new EngineServerException($"{Program} couldn't use the GPU, and went on to the CPU, which is far slower.", []);
                }
                switch (Text(answer, "status"))
                {
                    case "completed":
                        return Convert.FromBase64String(Text(answer, "audio_data") ?? "");
                    case "failed":
                        throw server.Refused(Text(answer, "error") ?? "nothing", 500);
                }
                if (At(answer) is { } at && at != last) progress(last = at);
                await Task.Delay(AskAfter, cancellation);
            }
        });
    }

    public void Dispose() => server.Dispose();

    /// <summary>What a sound is asked of the server with.</summary>
    internal static JsonObject Body(SoundRequest request, long seed)
    {
        var body = new JsonObject { ["prompt"] = request.Prompt, ["duration"] = request.Seconds, ["seed"] = seed, ["steps"] = request.Steps, ["cfg_scale"] = request.Cfg };
        if (request.NegativePrompt is { } not) body["negative_prompt"] = not;
        return body;
    }

    /// <summary>Where a job is, as the server's answer says: its stage, and the step of how many once it counts them.</summary>
    internal static Progress? At(JsonObject answer)
    {
        if (Text(answer, "status") is not { } stage) return null;
        return Whole(answer, "total_steps") is > 0 and var steps ? new Progress(stage, Whole(answer, "step"), steps) : new Progress(stage);
    }

    private async Task<JsonObject> AskAsync(Func<HttpClient, Task<HttpResponseMessage>> send, CancellationToken cancellation)
    {
        var body = await server.AskAsync(send, cancellation);
        try { return JsonNode.Parse(body) as JsonObject ?? throw server.Refused(EngineServer.Said(body), 500); }
        catch (JsonException) { throw server.Refused(EngineServer.Said(body), 500); }
    }

    private static StringContent Json(JsonObject body) => new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    private static string? Text(JsonObject answer, string key) => answer[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Whole(JsonObject answer, string key) => answer[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
