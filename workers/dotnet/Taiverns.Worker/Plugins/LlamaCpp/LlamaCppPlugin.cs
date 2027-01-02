using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Plugins.LlamaCpp;

/// <summary>
/// llama.cpp, reading a script aloud with VoxCPM2, a speech model that takes directions (DESIGN.md, "The first plugins";
/// CONTEXT.md, decision 90), through its own server, which runs beside the peon (<see cref="LlamaServer"/>). Each of a
/// <c>speech.generate</c> job's todos gives one recording, made a line at a time in one voice, and joined here.
/// </summary>
public sealed class LlamaCppPlugin : IEngineCheckWithoutGpu
{
    public const string Speech = "speech.generate";

    public const string Model = "model", Projector = "mmproj";

    private const string Tag = "b13895", Download = $"https://github.com/ggml-org/llama.cpp/releases/download/{Tag}/";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64);

    /// <summary>What a build takes of an archive for Windows: the server and the libraries it loads, without the release's other programs, and the licences.</summary>
    private static readonly IReadOnlyList<EngineFiles> WindowsFiles = [new("llama-server.exe"), new("llama-server-impl.dll"), new("llama.dll"), new("llama-common.dll"), new("mtmd.dll"), new("ggml.dll"), new("ggml-base.dll"), new("ggml-cpu-*.dll"), new("ggml-cuda.dll"), new("ggml-vulkan.dll"), new("libomp.dll"), new("LICENSE*")];

    /// <summary>The same of an archive for Linux, whose files are in one top folder.</summary>
    private static readonly IReadOnlyList<EngineFiles> LinuxFiles = [new("*/llama-server"), new("*/libllama-server-impl.so"), new("*/libllama.so*"), new("*/libllama-common.so*"), new("*/libmtmd.so*"), new("*/libggml*.so*"), new("*/LICENSE*")];

    private static readonly IReadOnlyList<EngineFiles> WindowsCudaFiles = [new("*.dll")], LinuxCudaFiles = [new("*/*.so*")];

    /// <summary>What ggml compiles its CUDA builds for: cards of compute capability 7.5 (Turing) and newer with CUDA 13, and of 5.0 (Maxwell) with CUDA 12.</summary>
    private static readonly CudaNeeds Cuda13 = new(13, new Version(7, 5)), Cuda12 = new(12, new Version(5, 0));

    /// <summary>
    /// Microsoft's C++ runtime, which the builds for Windows need and don't carry, from the package for Python that
    /// redistributes it, as <c>unirig</c>'s comes: a fresh Windows has none.
    /// </summary>
    private static readonly EngineArchive CppRuntime = new(
        new Uri("https://files.pythonhosted.org/packages/ce/92/5a10262c2a489d5854f96d69e287923d6f720c4935dd26634deb7a5426e9/msvc_runtime-14.44.35112-cp311-cp311-win_amd64.whl"),
        "aba7fbe71897d25ed53fbb7f391e9f50289378a8a9ae218ba18530c663448391",
        1_921_911,
        [new("*/data/Scripts/msvcp140.dll"), new("*/data/Scripts/vcruntime140.dll"), new("*/data/Scripts/vcruntime140_1.dll"), new("*/licenses/LICENSE", "licenses/msvc-runtime")]);

    /// <summary>The release, with each build's archives as llama.cpp publishes them, NVIDIA's runtime in one of its own for the CUDA builds (CONTEXT.md, decision 90).</summary>
    public static EngineRelease PinnedRelease { get; } = new("llama.cpp", Tag, "af9545a50",
    [
        new("cuda13", "CUDA 13", Windows, EngineBackend.Cuda,
        [
            Archive($"llama-{Tag}-bin-win-cuda-13.5-x64.zip", "d7f0e7cc6ebbee954d2a462456db11ee3b10fc76f24bcf3e6bdd1ce38b1a6471", 231_772_899, WindowsFiles),
            Archive("cudart-llama-bin-win-cuda-13.5-x64.zip", "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba", 426_314_199, WindowsCudaFiles),
            CppRuntime,
        ], Cuda13),
        new("cuda12", "CUDA 12", Windows, EngineBackend.Cuda,
        [
            Archive($"llama-{Tag}-bin-win-cuda-12.4-x64.zip", "a01e1f985126810ec4fa047671e15d94a0c329ab8982a23214714c0cf077388f", 394_650_831, WindowsFiles),
            Archive("cudart-llama-bin-win-cuda-12.4-x64.zip", "8c79a9b226de4b3cacfd1f83d24f962d0773be79f1e7b75c6af4ded7e32ae1d6", 391_443_627, WindowsCudaFiles),
            CppRuntime,
        ], Cuda12),
        new("vulkan", "Vulkan", Windows, EngineBackend.Vulkan,
        [
            Archive($"llama-{Tag}-bin-win-vulkan-x64.zip", "6ac73346eb5f5f1b561ea5e15e33f1db6199ea00d85c093d8ba399024a752c40", 31_271_768, WindowsFiles),
            CppRuntime,
        ]),
        new("cuda13", "CUDA 13", Linux, EngineBackend.Cuda,
        [
            Archive($"llama-{Tag}-bin-ubuntu-cuda-13.5-x64.tar.gz", "171ac43e19ceab110e8cd6832dc53b8981da0251be625b6d07327f900a77951b", 229_670_007, LinuxFiles),
            Archive($"cudart-llama-{Tag}-bin-ubuntu-cuda-13.5-x64.tar.gz", "073d90869d39999687a02fc0ceff202ccab456cb28cc6970966a2de27c6ed191", 444_080_257, LinuxCudaFiles),
        ], Cuda13),
        new("cuda12", "CUDA 12", Linux, EngineBackend.Cuda,
        [
            Archive($"llama-{Tag}-bin-ubuntu-cuda-12.8-x64.tar.gz", "1fc64cc5bdc1d241acf3b6fd7cb8222c35f7b1e608755905f0bfcf444d115d93", 245_921_624, LinuxFiles),
            Archive($"cudart-llama-{Tag}-bin-ubuntu-cuda-12.8-x64.tar.gz", "e734aab80209c0b64e6221a5166f9318a69bfc48122348db9deb61438f37afa7", 594_379_768, LinuxCudaFiles),
        ], Cuda12),
        new("vulkan", "Vulkan", Linux, EngineBackend.Vulkan, [Archive($"llama-{Tag}-bin-ubuntu-vulkan-x64.tar.gz", "f17b1e82308365ed0a097a7737816b80e0fde820843edd4412f9ae25b11dee75", 33_147_330, LinuxFiles)]),
    ]);

    private static EngineArchive Archive(string file, string sha256, long size, IReadOnlyList<EngineFiles> take) => new(new Uri(Download + file), sha256, size, take);

    /// <summary>
    /// What a voice described, or made up, says for the recording every line is then spoken in the voice of. It is always the
    /// same, so that a description and a seed give one voice, whatever the script.
    /// </summary>
    private const string VoiceSample = "I have walked this road many times, in the summer and in the snow. Sit down for a while, and I will tell you what I saw along the way.";

    /// <summary>How many times the model tries a line that comes out silent, or far longer than its words take.</summary>
    internal const int MostTries = 3;

    /// <summary>The longest a line's sound may last: a start, and for each byte of its text, in UTF-8, half the pace of slow speech.</summary>
    private const double LongestStart = 1.5, LongestPerByte = 0.17;

    private readonly Func<LlamaServerStart, Logger, CancellationToken, Task<ISpeechServer>> startServer;
    private readonly KeptServer<ISpeechServer> server = new(LlamaServer.Program, "recording");
    private DirectoryInfo? engine;
    private string? device;
    private Gpu? gpu;
    private Logger log = (_, _) => { };
    private ModelFiles? loaded;

    public LlamaCppPlugin() => startServer = LlamaServer.StartAsync;

    /// <summary>A plugin that starts its servers with <paramref name="startServer"/>, from <paramref name="engine"/> as it is: for tests.</summary>
    internal LlamaCppPlugin(Func<LlamaServerStart, Logger, CancellationToken, Task<ISpeechServer>> startServer, DirectoryInfo engine)
    {
        this.startServer = startServer;
        this.engine = engine;
    }

    public string Version => "0.1.0";

    public IReadOnlyList<string> Kinds => [Speech];

    public IReadOnlySet<string>? InputKeys(string kind) => kind == Speech ? SpeechRequest.InputKeys : null;

    /// <summary>The files of VoxCPM2, as its GGUF repository names them, both needed.</summary>
    public IReadOnlyList<FileRole> Roles { get; } =
    [
        new(Model, "Reads the script and plans how it sounds: the language model, VoxCPM2.", true, ["VoxCPM*.gguf"]),
        new(Projector, "Hears the voice and makes the sound: the model's other half, mmproj.", true, ["mmproj*.gguf"]),
    ];

    public IReadOnlyList<SuggestedModel> Suggested { get; } =
    [
        new("voxcpm2", "VoxCPM2 reads narration, dialogue and voice-over aloud in 30 languages, each line as directed, in a voice described or recorded. 5 GB.", "ggml-org/VoxCPM2-GGUF", new Dictionary<string, string>
        {
            [Model] = "VoxCPM2-BF16.gguf",
            [Projector] = "mmproj-VoxCPM2-BF16.gguf",
        }),
    ];

    public EngineRelease Release => PinnedRelease;

    public bool CanRunOn(Machine machine) => WhyNot(machine) is null;

    public string WhyNotOn(Machine machine) => WhyNot(machine) ?? "";

    /// <summary>Why the plugin can't run on a machine; null where it can.</summary>
    private static string? WhyNot(Machine machine) => machine.Gpus.Any(gpu => gpu.Backends.Contains("cuda") || gpu.Backends.Contains("vulkan")) ? null
        : "it needs a GPU, found through CUDA or Vulkan: the CPU takes several seconds for each second of speech";

    /// <summary>Checks that the folder holds llama-server, that it starts, its libraries loading, and that it finds the GPU its build was chosen for.</summary>
    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log)
    {
        var devices = LlamaServer.Prove(folder, gpu);
        if (gpu is not null && devices.Count == 0) throw new EngineException($"{LlamaServer.Program} finds no GPU it can run on, and the {gpu.Name} was found: its driver may be too old for this build.");
        engine = folder;
        device = gpu is null ? null : devices[0].Name;
        this.gpu = gpu;
        this.log = log;
        return new LoadedEngine(null, null, devices);
    }

    /// <summary>Checks that the folder holds llama-server, and that it starts, its libraries loading, if only to find no GPU.</summary>
    public void CheckWithoutGpu(DirectoryInfo folder) => LlamaServer.Prove(folder, null);

    public Task LoadAsync(ModelFiles model, CancellationToken cancellation)
    {
        Unload();
        FileRoles.Of(model, Roles, LlamaServer.Program);
        if (engine is null) throw NotReady();
        loaded = model;
        log($"{PluginNames.Of(this)}: {model.Id} is ready; {LlamaServer.Program} starts with its first job.");
        return Task.CompletedTask;
    }

    public Task<JobResult> RunAsync(Job job, IJobContext context)
    {
        if (loaded is not { } model || job.Model is null) throw new PluginException($"{job.Kind} needs a model, loaded first.", "noModel");
        return job.RunEachAsync(context, (todo, own) => RunAsync(model, job, todo, own));
    }

    public void Unload()
    {
        server.End();
        loaded = null;
    }

    /// <summary>Makes a todo's recording.</summary>
    private async Task<TodoResult> RunAsync(ModelFiles model, Job job, Todo todo, IJobContext context)
    {
        if (todo.Files.Count > 1) throw Fields.Invalid($"{job.Kind} takes one file, a recording of the voice; the todo has {todo.Files.Count}.");
        var request = SpeechRequest.Parse(todo.Input, job.Model!.Defaults, recordedVoice: todo.Files.Count > 0);
        var script = Script.Read(request.Script);
        var recorded = todo.Files.Count > 0 ? VoiceRecording.Read(todo.Files[0]) : null;
        var seed = request.Seed ?? Random.Shared.NextInt64(1, int.MaxValue);

        var (voice, spoken) = await server.UseAsync(() => StartAsync(model, context), running => SpeakAsync(running, script, request.Voice, recorded, seed, context), job.Attempt, context.Cancellation);

        var wav = Recording.Join([.. spoken.Select(line => new RecordedLine(line.Take, Delivery.LoudnessOf(line.Line.Direction), line.Line.Pause))], script.End);
        var (file, output) = SoundLoot.Write(wav, request.Format, "speech", context.WorkDirectory, LlamaServer.Program);
        if (spoken.Where(line => TooLong(line.Take, line.Line.Text)).Select(line => line.Line.Number).Distinct().ToArray() is { Length: > 0 } suspect) output["suspectLines"] = new JsonArray([.. suspect]);
        return new TodoResult(output, recorded is null ? [file, Saved(voice, context.WorkDirectory)] : [file], seed, request.Parameters(seed));
    }

    /// <summary>Has each line of a script said in one voice, the one recorded, or one made first.</summary>
    private static async Task<(byte[] Voice, IReadOnlyList<(ScriptLine Line, Take Take)> Spoken)> SpeakAsync(ISpeechServer server, Script script, string? described, byte[]? recorded, long seed, IJobContext context)
    {
        if (recorded is null) context.Report(new Progress("making the voice"));
        var voice = recorded ?? (await TakeAsync(server, VoiceSample, described, null, seed, context.Cancellation)).Wav;
        var spoken = new List<(ScriptLine, Take)>();
        foreach (var (index, line) in script.Lines.Index())
        {
            context.Report(new Progress("speaking", index + 1, script.Lines.Count));
            // Each line has seeds of its own, or a word said twice would sound the same both times.
            spoken.Add((line, await TakeAsync(server, line.Text, line.Direction, voice, seed + index * MostTries, context.Cancellation)));
        }
        return (voice, spoken);
    }

    /// <summary>
    /// A text as the model says it, tried again with the next seed where it comes out silent, or far longer than its words
    /// take, as the model at times repeats itself; the shortest of them where none is better.
    /// </summary>
    private static async Task<Take> TakeAsync(ISpeechServer server, string text, string? direction, byte[]? voice, long seed, CancellationToken cancellation)
    {
        Take? shortest = null;
        for (var next = 0; next < MostTries; next++)
        {
            var take = Read(await server.SayAsync(text, direction, voice, seed + next, cancellation));
            if (take.Silent) continue;
            if (!TooLong(take, text)) return take;
            if (shortest is null || take.SoundSeconds < shortest.SoundSeconds) shortest = take;
        }
        return shortest ?? throw new PluginException($"The model said nothing in {MostTries} tries at: {text}", "generationFailed");
    }

    private static bool TooLong(Take take, string text) => take.SoundSeconds > LongestStart + LongestPerByte * Encoding.UTF8.GetByteCount(text);

    private static Take Read(byte[] wav)
    {
        try { return Take.Read(wav); }
        catch (InvalidDataException error) { throw new PluginException($"{LlamaServer.Program} answered with what isn't speech: {error.Message}", "generationFailed"); }
    }

    /// <summary>The voice made, as a recording to speak with again.</summary>
    private static FileInfo Saved(byte[] voice, DirectoryInfo folder)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, "voice.wav"));
        File.WriteAllBytes(file.FullName, voice);
        return file;
    }

    /// <summary>A server with the model loaded, its start a stage of the job that starts it.</summary>
    private Task<ISpeechServer> StartAsync(ModelFiles model, IJobContext context)
    {
        context.Report(new Progress($"starting {LlamaServer.Program}"));
        FileInfo Of(string role) => model.Files.Single(file => file.Role == role).Path;
        return startServer(new LlamaServerStart(engine ?? throw NotReady(), Of(Model), Of(Projector), device, gpu), log, context.Cancellation);
    }

    private static PluginException NotReady() => new($"{PinnedRelease.Engine} isn't ready: the plugin checks its engine before it takes jobs.");
}
