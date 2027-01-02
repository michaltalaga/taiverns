using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.AcestepCpp;

/// <summary>Where a server runs from: the engine's folder, the folder of the model's files, and the GPU it runs on, where there is one to name.</summary>
internal sealed record AceServerStart(DirectoryInfo Engine, DirectoryInfo Models, Gpu? Gpu = null);

/// <summary>A running acestep.cpp server, as the plugin uses it; tests give one of their own.</summary>
internal interface IAceServer : IRunningServer
{
    /// <summary>
    /// Makes a song with the seed given: its WAV, or an <see cref="EngineServerException"/> with what the server said or how
    /// it ended. What the server is at goes to <paramref name="progress"/> as it changes. On cancellation the caller ends the
    /// server.
    /// </summary>
    Task<byte[]> MakeAsync(SongRequest request, long seed, Action<Progress> progress, CancellationToken cancellation);

    /// <summary>Makes a cover of <paramref name="song"/>, a WAV, with the seed given, as <see cref="MakeAsync"/> makes a song.</summary>
    Task<byte[]> CoverAsync(CoverRequest request, byte[] song, long seed, Action<Progress> progress, CancellationToken cancellation);
}

/// <summary>
/// acestep.cpp's own server, ace-server, run beside the peon (<see cref="EngineServer"/>; CONTEXT.md, decision 86). A song
/// takes two jobs of it: the language model plans the song (<c>lm</c>), and the diffusion model makes it of the plan
/// (<c>synth</c>). A cover takes the second alone, with the song it is made of in the place of the plan (decision 94). A POST
/// answers at once with a job's id, which is asked after until the job is done. The server keeps one part of the model on the
/// GPU at a time, and none between jobs. It is told the GPU by name, so that a GPU it can't use fails the job rather than
/// leaving it to the CPU.
/// </summary>
internal sealed partial class AceServer : IAceServer
{
    /// <summary>The program, in the engine's folder.</summary>
    public const string Program = "ace-server";

    private const string Engine = "acestep.cpp";

    /// <summary>The lyrics that have ACE-Step sing nothing; without any, it writes its own.</summary>
    private const string NothingSung = "[Instrumental]";

    /// <summary>How many codes the language model writes for each second of a song.</summary>
    private const int CodesPerSecond = 5;

    /// <summary>What the server ends with when it is asked to start with no model, having loaded its libraries and found its device.</summary>
    private const int EndsWithoutModels = 1;

    private static readonly TimeSpan AskAfter = TimeSpan.FromMilliseconds(250);

    private readonly EngineServer server;

    private AceServer(EngineServer server) => this.server = server;

    public bool Running => server.Running;

    /// <summary>A role's file in the folder the server reads: it knows a file's part by what the file says of itself, not by its name.</summary>
    public static string FileOf(string role) => role + ".gguf";

    /// <summary>
    /// ggml's name for the GPU a build in <paramref name="folder"/> runs on, by the library it brings: the first CUDA or Vulkan
    /// finds, which is the GPU meant, since the server's environment leaves it no other. Null for a build for the CPU, and
    /// where no GPU is named.
    /// </summary>
    internal static string? DeviceOf(DirectoryInfo folder, Gpu? gpu) =>
        gpu is null ? null
        : folder.EnumerateFiles("*ggml-cuda*").Any() ? "CUDA0"
        : folder.EnumerateFiles("*ggml-vulkan*").Any() ? "Vulkan0"
        : null;

    /// <summary>
    /// Proves that <paramref name="folder"/> holds a build whose server starts and finds <paramref name="gpu"/>, by starting it
    /// with no model, which ends it at once. Gives the device it runs on, null where none is named; throws <see cref="EngineException"/> where it can't.
    /// </summary>
    public static string? Prove(DirectoryInfo folder, Gpu? gpu)
    {
        var device = DeviceOf(folder, gpu);
        var said = EngineServer.Prove(Engine, Program, folder, ["--models", Path.Combine(folder.FullName, "no-models"), .. OnDevice(device)], EngineServer.GpuEnvironment(gpu), EndsWithoutModels);
        return device is null || !said.Any(line => line.StartsWith($"--device {device} not found", StringComparison.Ordinal)) ? device
            : throw new EngineException($"{Program} finds no GPU it can run on, and the {gpu!.Name} was found: its driver may be too old for this build.");
    }

    /// <summary>Starts a server and waits until it answers; throws <see cref="EngineServerException"/> with what it printed when it doesn't.</summary>
    public static async Task<IAceServer> StartAsync(AceServerStart start, Logger log, CancellationToken cancellation) => new AceServer(await EngineServer.StartAsync(
        new EngineServerStart(Engine, Program, start.Engine, port => ["--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture), "--models", start.Models.FullName, .. OnDevice(DeviceOf(start.Engine, start.Gpu))], EngineServer.GpuEnvironment(start.Gpu)), log, cancellation));

    private static string[] OnDevice(string? device) => device is null ? [] : ["--device", device];

    public Task<byte[]> MakeAsync(SongRequest request, long seed, Action<Progress> progress, CancellationToken cancellation) => SingAsync(progress, async () =>
    {
        using var asked = Json(Body(request, seed));
        using var planned = Json(ToMake(Plan(await DoAsync("lm", asked, cancellation)), request));
        return await DoAsync("synth", planned, cancellation);
    });

    public Task<byte[]> CoverAsync(CoverRequest request, byte[] song, long seed, Action<Progress> progress, CancellationToken cancellation) => SingAsync(progress, async () =>
    {
        using var form = new MultipartFormDataContent { { Json(Body(request, seed)), "request" }, { new ByteArrayContent(song), "audio", "song.wav" } };
        return await DoAsync("synth", form, cancellation);
    });

    public void Dispose() => server.Dispose();

    /// <summary>What a song's plan is asked of the server with.</summary>
    internal static JsonObject Body(SongRequest request, long seed)
    {
        // Two seeds: the language model's and the diffusion model's. Either one left out is random.
        var body = new JsonObject { ["caption"] = request.Prompt, ["lyrics"] = request.Lyrics ?? NothingSung, ["seed"] = seed, ["lm_seed"] = seed };
        if (request.NegativePrompt is { } not) body["lm_negative_prompt"] = not;
        if (request.Language is { } language) body["vocal_language"] = language;
        if (request.Bpm is { } bpm) body["bpm"] = bpm;
        if (request.Key is { } key) body["keyscale"] = key;
        if (request.Seconds is { } seconds) body["duration"] = seconds;
        return body;
    }

    /// <summary>
    /// What a cover is asked of the server with, beside the song. Its plain <c>cover</c> hears the song only roughly, and what
    /// it makes has neither its key nor its melody; <c>cover-nofsq</c> hears it whole, for as many of the steps as asked.
    /// </summary>
    internal static JsonObject Body(CoverRequest request, long seed)
    {
        var body = new JsonObject { ["task_type"] = "cover-nofsq", ["caption"] = request.Prompt, ["lyrics"] = request.Lyrics ?? NothingSung, ["audio_cover_strength"] = request.Closeness, ["seed"] = seed };
        if (request.Language is { } language) body["vocal_language"] = language;
        return Made(body, request.Steps, request.Cfg);
    }

    /// <summary>What the song is asked for with: the plan as the server gave it, with how it is made.</summary>
    internal static JsonObject ToMake(JsonObject plan, SongRequest request) => Made(plan.DeepClone().AsObject(), request.Steps, request.Cfg);

    /// <summary>A song's body with how the diffusion model makes it, and in what the server gives it.</summary>
    private static JsonObject Made(JsonObject body, int? steps, double? cfg)
    {
        body["output_format"] = "wav16";
        if (steps is not null) body["inference_steps"] = steps;
        if (cfg is not null) body["guidance_scale"] = cfg;
        return body;
    }

    /// <summary>
    /// Where the server is with a song, as a line it prints says; null for a line that doesn't: planning it, composing it,
    /// with how much of it there is, or listening to the song a cover is made of, making its sound, step by step, and decoding that.
    /// </summary>
    internal static Progress? At(string line)
    {
        static int Number(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);
        if (line.StartsWith("[LM-Phase1]", StringComparison.Ordinal)) return new Progress("planning");
        if (CodesLine().Match(line) is { Success: true } codes) return new Progress("composing", Message: $"{Number(codes.Groups[1]) / CodesPerSecond} seconds of the song");
        if (line.StartsWith("[LM-Phase2]", StringComparison.Ordinal)) return new Progress("composing");
        if (line.StartsWith("[VAE-Enc]", StringComparison.Ordinal)) return new Progress("listening to the song");
        if (StepLine().Match(line) is { Success: true } step) return new Progress("making the sound", Number(step.Groups[1]), Number(step.Groups[2]));
        return line.StartsWith("[VAE]", StringComparison.Ordinal) ? new Progress("decoding") : null;
    }

    /// <summary>
    /// The WAV in a song's answer, whose first part it is, before the latents it was decoded from; null where there is none.
    /// An answer is parts between lines of one boundary, each with headers, an empty line and its content.
    /// </summary>
    internal static byte[]? Sound(byte[] answer)
    {
        var rest = answer.AsSpan();
        var boundary = rest.IndexOf("\r\n"u8);
        var headers = rest.IndexOf("\r\n\r\n"u8);
        if (boundary <= 0 || headers < 0) return null;
        byte[] end = [.. "\r\n"u8, .. rest[..boundary]];
        var content = rest[(headers + 4)..];
        var length = content.IndexOf(end);
        return length < 0 ? null : content[..length].ToArray();
    }

    /// <summary>Has the server do <paramref name="work"/>, telling <paramref name="progress"/> what it is at as it changes, and gives the WAV in its answer.</summary>
    private Task<byte[]> SingAsync(Action<Progress> progress, Func<Task<byte[]>> work)
    {
        Progress? last = null;
        return server.ListenAsync(line =>
        {
            if (At(line) is { } at && at != last) progress(last = at);
        }, async () => Sound(await work()) ?? throw server.Refused("no song", 500));
    }

    private static StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    /// <summary>Has the server do a job, and gives its result.</summary>
    private async Task<byte[]> DoAsync(string path, HttpContent request, CancellationToken cancellation)
    {
        var job = Text(await server.AskAsync(http => http.PostAsync(path, request, cancellation), cancellation), "id");
        while (true)
        {
            var status = Text(await server.AskAsync(http => http.GetAsync($"job?id={job}", cancellation), cancellation), "status");
            if (status == "done") return await server.AskAsync(http => http.GetAsync($"job?id={job}&result=1", cancellation), cancellation);
            // Why it failed is only in what it printed.
            if (status != "running") throw server.Refused($"the job {status}", 500);
            await Task.Delay(AskAfter, cancellation);
        }
    }

    /// <summary>The plan of a song, in the list of one that the server gives.</summary>
    private JsonObject Plan(byte[] answer) => Read(answer) is JsonArray { Count: > 0 } plans && plans[0] is JsonObject plan ? plan : throw server.Refused(EngineServer.Said(answer), 500);

    private string Text(byte[] answer, string key) => Read(answer) is JsonObject fields && fields[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw server.Refused(EngineServer.Said(answer), 500);

    private static JsonNode? Read(byte[] answer)
    {
        try { return JsonNode.Parse(answer); }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"^\[LM-Phase2\] Step \d+, .*?(\d+) total codes")]
    private static partial Regex CodesLine();

    [GeneratedRegex(@"^\[DiT\] Step (\d+)/(\d+)")]
    private static partial Regex StepLine();
}
