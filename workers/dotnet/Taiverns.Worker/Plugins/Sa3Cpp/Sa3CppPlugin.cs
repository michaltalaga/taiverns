using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Plugins.Sa3Cpp;

/// <summary>
/// sa3.cpp, a port of Stable Audio 3 to ggml, making music and sound effects of a description (DESIGN.md, "The first
/// plugins"; CONTEXT.md, decision 85), through its own server, which runs beside the peon (<see cref="Sa3Server"/>).
/// <c>music.generate</c> and <c>sound.generate</c> ask for the same and differ in the model they are for; each of a job's
/// todos gives one sound, one after another.
/// </summary>
public sealed class Sa3CppPlugin : IEngineCheckWithoutGpu
{
    public const string Music = "music.generate", Sound = "sound.generate";

    public const string Diffusion = "diffusion", Vae = "vae", Conditioner = "conditioner", TextEncoder = "text-encoder", Tokenizer = "tokenizer";

    private const string Download = "https://github.com/betweentwomidnights/sa3.cpp/releases/download/v0.2.7/sa3-v0.2.7-";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64);

    /// <summary>How long a sound of each kind is, where neither the todo nor the model's defaults say.</summary>
    private static readonly IReadOnlyDictionary<string, double> DefaultSeconds = new Dictionary<string, double> { [Music] = 30, [Sound] = 5 };

    /// <summary>What a build takes of an archive for Windows: the server and the libraries it loads, without the release's tools for training, and the licences.</summary>
    private static readonly IReadOnlyList<EngineFiles> WindowsFiles = [new("sa3-server.exe"), new("ggml.dll"), new("ggml-base.dll"), new("ggml-cpu-*.dll"), new("msvcp140.dll"), new("vcomp140.dll"), new("vcruntime140*.dll"), new("LICENSE*"), new("THIRD_PARTY_NOTICES.md")];

    private static readonly IReadOnlyList<EngineFiles> LinuxFiles = [new("sa3-server"), new("libggml*"), new("LICENSE*"), new("THIRD_PARTY_NOTICES.md")];

    /// <summary>
    /// The release, with the builds of it a GPU runs on, and the sha256 its page gives each file (CONTEXT.md, decision 85). Its
    /// CUDA build, for Windows alone, carries NVIDIA's runtime, and needs only a driver for CUDA 12; ggml compiles it for
    /// compute capability 5.0 (Maxwell) and newer, with PTX. Vulkan's are the server's archive and ggml's Vulkan library.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = new("sa3.cpp", "v0.2.7", "6cee6de",
    [
        new("cuda12", "CUDA 12", Windows, EngineBackend.Cuda, [Archive("windows-x64-standalone.zip", "83d511117f9f0c09edfcf55a84a85547491f52ea3cb1aa403fca6568f0a3c788", 752_068_545, [.. WindowsFiles, new("ggml-cuda.dll"), new("cu*64_12.dll"), new("NVIDIA-CUDA-EULA.txt")])], new CudaNeeds(12, new Version(5, 0))),
        new("vulkan", "Vulkan", Windows, EngineBackend.Vulkan, [Archive("windows-x64-core.zip", "7a3836038cbc8715ce02800e48f1321741a19426b7d4dd424e771df74cd2575f", 6_692_151, WindowsFiles), Archive("windows-x64-vulkan.zip", "ddce24d132e0c1093b260ce31d0dc59827aa7ec860d4471507beddb648e856fc", 12_477_404)]),
        new("vulkan", "Vulkan", Linux, EngineBackend.Vulkan, [Archive("linux-x64-core.zip", "58d19b87e7da6e1863f464b8d3fa344326204295dc3fa6717da0619529e8f21b", 11_874_807, LinuxFiles), Archive("linux-x64-vulkan.zip", "dd5dff1a7775d67d42b4f1264544f9e314655f773dc430ca7e5fad04fcc60f56", 10_482_869)]),
    ]);

    private static EngineArchive Archive(string file, string sha256, long size, IReadOnlyList<EngineFiles>? take = null) => new(new Uri(Download + file), sha256, size, take);

    /// <summary>
    /// The settings of music: a sound's, and those of a song, which are for models that sing and plan one. Stable Audio 3
    /// doesn't, so a todo that gives one of these is refused (<see cref="SoundRequest.Parse"/>), not made without it.
    /// </summary>
    private static readonly IReadOnlySet<string> MusicKeys = new HashSet<string>([.. SoundRequest.InputKeys, "lyrics", "language", "bpm", "key"]);

    private readonly Func<SoundServerStart, Logger, CancellationToken, Task<ISoundServer>> startServer;
    private readonly KeptServer<ISoundServer> server = new(Sa3Server.Program, "sound");
    private DirectoryInfo? engine;
    private Gpu? gpu;
    private Logger log = (_, _) => { };
    private Loaded? loaded;

    public Sa3CppPlugin() => startServer = Sa3Server.StartAsync;

    /// <summary>A plugin that starts its servers with <paramref name="startServer"/>, from <paramref name="engine"/> as it is, for <paramref name="gpu"/>: for tests.</summary>
    internal Sa3CppPlugin(Func<SoundServerStart, Logger, CancellationToken, Task<ISoundServer>> startServer, DirectoryInfo engine, Gpu? gpu = null)
    {
        this.startServer = startServer;
        this.engine = engine;
        this.gpu = gpu;
    }

    public string Version => "0.2.0";

    public IReadOnlyList<string> Kinds => [Music, Sound];

    public IReadOnlySet<string>? InputKeys(string kind) => kind == Music ? MusicKeys : Kinds.Contains(kind) ? SoundRequest.InputKeys : null;

    /// <summary>The files of a Stable Audio 3 model, as sa3.cpp's are made, all needed; the last two are the same for every model of the family.</summary>
    public IReadOnlyList<FileRole> Roles { get; } =
    [
        new(Diffusion, "The model itself, without its text encoder and autoencoder.", true, ["*-dit-*.gguf"]),
        new(Vae, "Turns what the model makes into sound: its autoencoder, SAME.", true, ["*-same-*.gguf"]),
        new(Conditioner, "Tells the model how long the sound is: its conditioner.", true, ["*conditioner*.gguf"]),
        new(Tokenizer, "Splits the description into the text encoder's tokens: T5Gemma's vocabulary.", true, ["*vocab*.gguf"]),
        new(TextEncoder, "Reads the description: T5Gemma, the text encoder.", true, ["*t5gemma*.gguf"]),
    ];

    public EngineRelease Release => PinnedRelease;

    public bool CanRunOn(Machine machine) => WhyNot(machine) is null;

    public string WhyNotOn(Machine machine) => WhyNot(machine) ?? "";

    /// <summary>Why the plugin can't run on a machine; null where it can.</summary>
    private static string? WhyNot(Machine machine) => machine.Gpus.Any(gpu => gpu.Backends.Contains("cuda") || gpu.Backends.Contains("vulkan")) ? null
        : "it needs a GPU, found through CUDA or Vulkan: the CPU is far too slow for its larger models";

    /// <summary>Checks that the folder holds sa3-server, that it starts, its libraries loading, and that it finds the GPU its build was chosen for.</summary>
    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log)
    {
        var (version, devices) = Prove(folder, gpu);
        if (gpu is not null && devices.All(device => device.OnTheCpu)) throw new EngineException($"{Sa3Server.Program} finds no GPU it can run on, and the {gpu.Name} was found: its driver may be too old for this build.");
        engine = folder;
        this.gpu = gpu;
        this.log = log;
        return new LoadedEngine(null, version, [.. devices.Select(device => device.Device)]);
    }

    /// <summary>Checks that the folder holds sa3-server, and that it starts, its libraries loading, if only to find the CPU.</summary>
    public void CheckWithoutGpu(DirectoryInfo folder) => Prove(folder, null);

    /// <summary>Runs the server in the folder only to say its version and the devices it finds.</summary>
    private (string? Version, IReadOnlyList<(EngineDevice Device, bool OnTheCpu)> Devices) Prove(DirectoryInfo folder, Gpu? gpu) =>
        Props(EngineServer.Prove(Release.Engine, Sa3Server.Program, folder, ["--props"], EngineServer.GpuEnvironment(gpu))) ?? throw new EngineException($"{Sa3Server.Program} didn't say what it runs on: it isn't a build of {Release.Engine} {Release.Tag} or a newer one.");

    public Task LoadAsync(ModelFiles model, CancellationToken cancellation)
    {
        Unload();
        FileRoles.Of(model, Roles, Sa3Server.Program);
        if (engine is null) throw NotReady();
        var name = PluginNames.Of(this);
        var workspace = model.Workspace ?? new DirectoryInfo(Path.Combine(Path.GetTempPath(), "taiverns", name));
        workspace.Create();
        loaded = new Loaded(model, ModelFolder.Make(model, workspace, Sa3Server.FileNames, Sa3Server.Program));
        log($"{name}: {model.Id} is ready; {Sa3Server.Program} starts with its first job.");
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

    /// <summary>Makes a todo's sound.</summary>
    private async Task<TodoResult> RunAsync(Loaded model, Job job, Todo todo, IJobContext context)
    {
        if (todo.Files.Count > 0) throw Fields.Invalid($"{job.Kind} takes no files with this plugin; the todo has {todo.Files.Count}.");
        var request = SoundRequest.Parse(todo.Input, job.Model!.Defaults, DefaultSeconds[job.Kind]);
        var seed = request.Seed ?? Random.Shared.NextInt64(1, int.MaxValue);

        var wav = await server.UseAsync(() => StartAsync(model, context), running => running.MakeAsync(request, seed, context.Report, context.Cancellation), job.Attempt, context.Cancellation);

        var (file, output) = SoundLoot.Write(wav, request.Format, "sound", context.WorkDirectory, Sa3Server.Program);
        return new TodoResult(output, [file], seed, request.Parameters(seed));
    }

    /// <summary>A server for the model loaded, its start a stage of the job that starts it.</summary>
    private Task<ISoundServer> StartAsync(Loaded model, IJobContext context)
    {
        context.Report(new Progress($"starting {Sa3Server.Program}"));
        return startServer(new SoundServerStart(engine ?? throw NotReady(), model.Folder.Models, gpu), log, context.Cancellation);
    }

    private static PluginException NotReady() => new($"{PinnedRelease.Engine} isn't ready: the plugin checks its engine before it takes jobs.");

    /// <summary>The server's version and the devices it finds, from the line of JSON it prints among ggml's own; null where there is none.</summary>
    internal static (string? Version, IReadOnlyList<(EngineDevice Device, bool OnTheCpu)> Devices)? Props(IReadOnlyList<string> said)
    {
        foreach (var line in said.Where(line => line.StartsWith('{')))
        {
            try
            {
                if (JsonNode.Parse(line) is not JsonObject props || props["devices"] is not JsonArray devices) continue;
                return ((string?)props["version"], [.. devices.OfType<JsonObject>().Select(device => (new EngineDevice((string?)device["name"] ?? "", (string?)device["description"] ?? ""), (string?)device["type"] == "cpu"))]);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                // Not the line meant.
            }
        }
        return null;
    }

    /// <summary>The model loaded: its files, and the folder the server reads them from.</summary>
    private sealed record Loaded(ModelFiles Model, ModelFolder Folder);
}
