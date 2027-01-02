using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Plugins.AcestepCpp;

/// <summary>
/// acestep.cpp, a port of ACE-Step 1.5 to ggml, making songs, sung or not, of a description and lyrics, and covers of songs
/// (DESIGN.md, "The first plugins"; CONTEXT.md, decisions 86 and 94), through its own server, which runs beside the peon
/// (<see cref="AceServer"/>). Each of a job's todos gives one sound file, one after another.
/// </summary>
public sealed class AcestepCppPlugin : IEnginePlugin
{
    public const string Music = "music.generate", Cover = "music.cover";

    public const string LanguageModel = "lm", TextEncoder = "text-encoder", Diffusion = "dit", Vae = "vae";

    private const string Engine = "acestep.cpp", Releases = "https://github.com/michaltalaga/acestep.cpp/releases/download/";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64);

    /// <summary>
    /// The release, of our fork of acestep.cpp, which builds the original's newest code every day; <c>release.json</c>, which
    /// <c>scripts/ci/acestep-release.ts</c> writes, names it with its files' hashes (CONTEXT.md, decision 86). Its CUDA builds
    /// carry NVIDIA's runtime, need a driver for CUDA 13, and are compiled for compute capability 7.5 (Turing) and newer.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = MakeRelease();

    private readonly Func<AceServerStart, Logger, CancellationToken, Task<IAceServer>> startServer;
    private readonly KeptServer<IAceServer> server = new(AceServer.Program, "song");
    private DirectoryInfo? engine;
    private Gpu? gpu;
    private Logger log = (_, _) => { };
    private Loaded? loaded;

    public AcestepCppPlugin() => startServer = AceServer.StartAsync;

    /// <summary>A plugin that starts its servers with <paramref name="startServer"/>, from <paramref name="engine"/> as it is, for <paramref name="gpu"/>: for tests.</summary>
    internal AcestepCppPlugin(Func<AceServerStart, Logger, CancellationToken, Task<IAceServer>> startServer, DirectoryInfo engine, Gpu? gpu = null)
    {
        this.startServer = startServer;
        this.engine = engine;
        this.gpu = gpu;
    }

    public string Version => "0.2.0";

    public IReadOnlyList<string> Kinds => [Music, Cover];

    public IReadOnlySet<string>? InputKeys(string kind) => kind switch
    {
        Music => SongRequest.InputKeys,
        Cover => CoverRequest.InputKeys,
        _ => null,
    };

    /// <summary>The files of an ACE-Step 1.5 model, as its GGUF repository names them, all needed.</summary>
    public IReadOnlyList<FileRole> Roles { get; } =
    [
        new(LanguageModel, "Plans the song, its tempo, key and melody, from the description and the lyrics: ACE-Step's language model.", true, ["acestep-5Hz-lm-*.gguf"]),
        new(TextEncoder, "Reads the description and the lyrics: Qwen3-Embedding, the text encoder.", true, ["Qwen3-Embedding-*.gguf"]),
        new(Diffusion, "Makes the music of the plan: ACE-Step's diffusion model.", true, ["acestep-v15-*.gguf"]),
        new(Vae, "Turns what the model makes into sound: its autoencoder.", true, ["*vae*.gguf"]),
    ];

    /// <summary>ACE-Step 1.5 as acestep.cpp's own script fetches it, but with the language model of the middle size.</summary>
    public IReadOnlyList<SuggestedModel> Suggested { get; } =
    [
        new("ace-step-1.5-turbo", "ACE-Step 1.5 makes songs, sung from lyrics or instrumental, of up to 10 minutes, and covers of songs you give it. 6 GB.", "Serveurperso/ACE-Step-1.5-GGUF", new Dictionary<string, string>
        {
            [LanguageModel] = "acestep-5Hz-lm-1.7B-Q8_0.gguf",
            [TextEncoder] = "Qwen3-Embedding-0.6B-Q8_0.gguf",
            [Diffusion] = "acestep-v15-turbo-Q8_0.gguf",
            [Vae] = "vae-BF16.gguf",
        }),
    ];

    public EngineRelease Release => PinnedRelease;

    public bool CanRunOn(Machine machine) => WhyNot(machine) is null;

    public string WhyNotOn(Machine machine) => WhyNot(machine) ?? "";

    /// <summary>Why the plugin can't run on a machine; null where it can.</summary>
    private static string? WhyNot(Machine machine) => machine.Gpus.Any(gpu => gpu.Backends.Contains("cuda") || gpu.Backends.Contains("vulkan")) ? null
        : "it needs a GPU, found through CUDA or Vulkan: the CPU takes many minutes for a song";

    /// <summary>Checks that the folder holds ace-server, that it starts, its libraries loading, and that it finds the GPU its build was chosen for.</summary>
    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log)
    {
        var device = AceServer.Prove(folder, gpu);
        engine = folder;
        this.gpu = gpu;
        this.log = log;
        return new LoadedEngine(null, null, device is null ? [] : [new EngineDevice(device, gpu!.Name)]);
    }

    public Task LoadAsync(ModelFiles model, CancellationToken cancellation)
    {
        Unload();
        FileRoles.Of(model, Roles, AceServer.Program);
        if (engine is null) throw NotReady();
        var name = PluginNames.Of(this);
        var workspace = model.Workspace ?? new DirectoryInfo(Path.Combine(Path.GetTempPath(), "taiverns", name));
        workspace.Create();
        loaded = new Loaded(model, ModelFolder.Make(model, workspace, Roles.ToDictionary(role => role.Role, role => AceServer.FileOf(role.Role)), AceServer.Program));
        log($"{name}: {model.Id} is ready; {AceServer.Program} starts with its first job.");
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
        loaded?.Folder.Dispose();
        loaded = null;
    }

    /// <summary>Makes a todo's song, or its cover.</summary>
    private async Task<TodoResult> RunAsync(Loaded model, Job job, Todo todo, IJobContext context)
    {
        var (sing, parameters, format, given) = job.Kind == Cover ? ToCover(job, todo, context) : ToMake(job, todo, context);
        var seed = given ?? Random.Shared.NextInt64(1, int.MaxValue);

        var wav = await server.UseAsync(() => StartAsync(model, context), running => sing(running, seed), job.Attempt, context.Cancellation);

        var (file, output) = SoundLoot.Write(wav, format, "song", context.WorkDirectory, AceServer.Program);
        return new TodoResult(output, [file], seed, parameters(seed));
    }

    private static Ask ToMake(Job job, Todo todo, IJobContext context)
    {
        if (todo.Files.Count > 0) throw Fields.Invalid($"{job.Kind} takes no files with this plugin; the todo has {todo.Files.Count}. {Cover} makes another version of a song.");
        var request = SongRequest.Parse(todo.Input, job.Model!.Defaults);
        return new((running, seed) => running.MakeAsync(request, seed, context.Report, context.Cancellation), request.Parameters, request.Format, request.Seed);
    }

    private static Ask ToCover(Job job, Todo todo, IJobContext context)
    {
        if (todo.Files is not [var file]) throw Fields.Invalid($"{job.Kind} takes one song, as the todo's only file; it has {todo.Files.Count}.");
        var request = CoverRequest.Parse(todo.Input, job.Model!.Defaults);
        var song = SoundFile.ReadAsWav(file, "The song", CoverRequest.MostSeconds, context.WorkDirectory);
        return new((running, seed) => running.CoverAsync(request, song, seed, context.Report, context.Cancellation), request.Parameters, request.Format, request.Seed);
    }

    /// <summary>A server for the model loaded, its start a stage of the job that starts it.</summary>
    private Task<IAceServer> StartAsync(Loaded model, IJobContext context)
    {
        context.Report(new Progress($"starting {AceServer.Program}"));
        return startServer(new AceServerStart(engine ?? throw NotReady(), model.Folder.Models, gpu), log, context.Cancellation);
    }

    private static PluginException NotReady() => new($"{Engine} isn't ready: the plugin checks its engine before it takes jobs.");

    private static EngineRelease MakeRelease()
    {
        using var json = typeof(AcestepCppPlugin).Assembly.GetManifestResourceStream("Taiverns.Worker.Plugins.AcestepCpp.release.json") ?? throw new InvalidOperationException("The worker lacks the acestep-cpp plugin's release.json.");
        var pinned = JsonSerializer.Deserialize<PinnedFiles>(json, Wire.Json) ?? throw new InvalidDataException("The acestep-cpp plugin's release.json is empty.");
        EngineBuild Build(string name, string label, Platform platform, EngineBackend backend, string file, CudaNeeds? cuda = null)
        {
            var (_, sha256, size) = pinned.Files.Single(pin => pin.Name == file);
            return new(name, label, platform, backend, [new EngineArchive(new Uri($"{Releases}{pinned.Tag}/{file}"), sha256, size)], cuda);
        }
        CudaNeeds cuda13 = new(13, new Version(7, 5));
        return new(Engine, pinned.Tag, pinned.Commit,
        [
            Build("cuda13", "CUDA 13", Windows, EngineBackend.Cuda, "acestep-windows-x64-cuda13.zip", cuda13),
            Build("vulkan", "Vulkan", Windows, EngineBackend.Vulkan, "acestep-windows-x64-vulkan.zip"),
            Build("cuda13", "CUDA 13", Linux, EngineBackend.Cuda, "acestep-linux-x64-cuda13.tar.gz", cuda13),
            Build("vulkan", "Vulkan", Linux, EngineBackend.Vulkan, "acestep-linux-x64-vulkan.tar.gz"),
        ]);
    }

    /// <summary>The release as <c>release.json</c> has it: its tag, the original's commit it was built from, and its files.</summary>
    private sealed record PinnedFiles(string Tag, string Commit, IReadOnlyList<PinnedFile> Files);

    private sealed record PinnedFile(string Name, string Sha256, long Size);

    /// <summary>What a todo asks for: how the server sings it with a seed, what the output document keeps of it, the format of its file, and the seed it gives, if any.</summary>
    private sealed record Ask(Func<IAceServer, long, Task<byte[]>> Sing, Func<long, JsonObject> Parameters, ISoundFormat Format, long? Seed);

    /// <summary>The model loaded: its files, and the folder the server reads them from.</summary>
    private sealed record Loaded(ModelFiles Model, ModelFolder Folder);
}
