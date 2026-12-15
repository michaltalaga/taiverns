using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.StableDiffusionCpp;

/// <summary>
/// stable-diffusion.cpp in the peon's process, through its C API (DESIGN.md, "The first plugins"). Its engine is one release
/// of stable-diffusion.cpp, which this plugin names with the sha256 of each of its builds, and which the worker fetches for
/// the machine's GPU (CONTEXT.md, decision 41): stable-diffusion.cpp marks no release stable, and its C API changes from one
/// to the next, so the plugin works with the release it was written for.
/// <list type="bullet">
/// <item><c>image.generate</c> makes an image from a prompt; <c>image.edit</c> changes the todo's first image as the prompt
/// says. Both take the same input (<see cref="ImageRequest"/>) over the model version's defaults, and hand back one PNG,
/// for each of a job's todos, one after another. Each may apply LoRAs, sent as the todo's files and named by their sha256
/// (<see cref="Lora"/>): the todo's other files are its images.</item>
/// <item>Loading a model makes a context of the engine's (<see cref="EngineSession"/>), which reads the weights with the
/// first image and keeps them; the memory handling (in RAM or read from disk, a fresh context when the GPU's memory is
/// fragmented) is the session's.</item>
/// <item>Progress is the engine's stages and sampling steps; a job's cancellation stops the engine mid-image.</item>
/// </list>
/// </summary>
public sealed class StableDiffusionCppPlugin : IEnginePlugin
{
    public const string Generate = "image.generate", Edit = "image.edit";

    private const string TokenizerKey = "tokenizer";

    private const string Download = "https://github.com/leejet/stable-diffusion.cpp/releases/download/master-1142-908965d/";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64), Mac = new(EngineOs.MacOS, Architecture.Arm64);

    /// <summary>
    /// The release, as published on GitHub, with the sha256 GitHub gives each file. On Windows, CUDA's build needs NVIDIA's
    /// runtime, published apart. The Linux builds but ROCm's were made on Ubuntu 26.04, and need its C library or a newer one.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = new("stable-diffusion.cpp", "master-1142-908965d", "908965d",
    [
        new("cuda12", "CUDA 12", Windows, EngineBackend.Cuda,
        [
            Archive("sd-master-908965d-bin-win-cuda12-x64.zip", "32f8bc88ce28f144e347d98367890784f60cbe3488788d60ba84e10a0576a1b9", 412_903_603),
            Archive("cudart-sd-bin-win-cu12-x64.zip", "fe20366827d357c00797eebb58244dddab7fd9a348d70090c3871004c320f38d", 563_452_046),
        ]),
        new("vulkan", "Vulkan", Windows, EngineBackend.Vulkan, [Archive("sd-master-908965d-bin-win-vulkan-x64.zip", "fc8eb570e1bd7b71eb7010b89f148f20bd349b471a96f40aeabb6e8ae5b394a9", 31_076_374)]),
        new("rocm", "ROCm 10.1", Windows, EngineBackend.Rocm, [Archive("sd-master-908965d-bin-win-rocm-10.1.0-x64.zip", "906a487ca5daa3fd291c9802d51eee08343d1b9492062808c6f0e518ce939398", 284_976_202)]),
        new("cpu", "CPU", Windows, EngineBackend.Cpu, [Archive("sd-master-908965d-bin-win-cpu-x64.zip", "1453e68a06a96b4ea12dc09be7454001edc406279c7baf97d9d139440e8fb3e3", 19_122_296)]),
        new("vulkan", "Vulkan", Linux, EngineBackend.Vulkan, [Archive("sd-master-908965d-bin-Linux-Ubuntu-26.04-x86_64-vulkan.zip", "c336963d1a9d16ceff2188608815ad4b238717f71619be9fc44e07bc191ea20e", 44_035_717)]),
        new("rocm", "ROCm 10.1", Linux, EngineBackend.Rocm, [Archive("sd-master-908965d-bin-Linux-Ubuntu-24.04-x86_64-rocm-10.1.0.zip", "43ccb554c8ffb81516d57fba6c60354b1ed7b351b6ef3074075083370c3dfd7f", 323_614_913)]),
        new("cpu", "CPU", Linux, EngineBackend.Cpu, [Archive("sd-master-908965d-bin-Linux-Ubuntu-26.04-x86_64.zip", "8ab88d778034597a13f1e363fec359ee6371895a53d68fa4883b0c03b679a70f", 30_952_009)]),
        new("metal", "Metal", Mac, EngineBackend.Metal, [Archive("sd-master-908965d-bin-Darwin-macOS-26.7.2-arm64.zip", "98d3cdb624b2c89fb085c82dffd928d5066a0cb7bbc2b25f9d6c962d5e7ba686", 39_904_880)]),
    ]);

    /// <summary>
    /// The files a model may be made of, narrow patterns first, each with the engine's key for it. A model is one whole file
    /// (<c>model</c>), or a diffusion model with the text encoders and the VAE its family uses beside it.
    /// </summary>
    internal static IReadOnlyList<(FileRole Role, string Key)> ModelRoles { get; } =
    [
        (new("vision", "Lets the text encoder see the image to edit (an mmproj file), for models that read it.", false, ["*mmproj*"]), "llm_vision_path"),
        (new("vae", "Turns what the model makes into a picture, and a picture back (the VAE).", false, ["*vae*", "ae.safetensors", "ae.sft"]), "vae_path"),
        (new("clip-l", "Reads the description: CLIP-L, a text encoder of SD 3 and FLUX.1.", false, ["*clip_l*", "*clip-l*"]), "clip_l_path"),
        (new("clip-g", "Reads the description: CLIP-G, a text encoder of SD 3.", false, ["*clip_g*", "*clip-g*"]), "clip_g_path"),
        (new("t5xxl", "Reads the description: T5-XXL, a text encoder of SD 3 and FLUX.1 (UMT5 for Wan).", false, ["*t5xxl*", "*t5*xxl*", "*umt5*"]), "t5xxl_path"),
        (new("tokenizer", "Splits the description into the text encoder's tokens (a tokenizer.json), for models whose text encoder doesn't carry its own, such as Ming-Image.", false, ["tokenizer.json", "*tokenizers/*.json"]), TokenizerKey),
        (new("text-encoder", "Reads the description: a language model, such as Qwen's, for models that use one.", false, ["*text_encoders/*", "*text_encoder*", "*text-encoder*", "*instruct*", "*qwen*vl*", "*mistral*", "*gemma*", "*llama*", "*ling*mini*", "*ming*-te-*"]), "llm_path"),
        (new("diffusion", "The model itself, without its text encoders and VAE.", false, ["*diffusion_models/*", "*unet*", "*transformer*", "*flux*", "*qwen*image*", "*chroma*", "*wan2*", "*z_image*", "*z-image*", "*ming*image*"]), "diffusion_model_path"),
        (new("model", "The whole model in one file, text encoders and VAE inside, as Stable Diffusion 1.x and SDXL come.", false, ["*.safetensors", "*.ckpt", "*.gguf", "*.sft"]), "model_path"),
    ];

    private readonly Func<ContextOptions, bool, IEngineContext> makeContext;
    private readonly bool engineless;
    private EngineSession? session;
    private ModelSettings settings = new(null, null, false);

    public StableDiffusionCppPlugin() => makeContext = (options, fromDisk) => new EngineContext(options, fromDisk);

    /// <summary>A plugin that makes its contexts with <paramref name="makeContext"/>, needing no engine: for tests.</summary>
    internal StableDiffusionCppPlugin(Func<ContextOptions, bool, IEngineContext> makeContext)
    {
        this.makeContext = makeContext;
        engineless = true;
    }

    /// <summary>
    /// 0.3.0 takes LoRAs; a peon with an older plugin refuses <c>loras</c> as a setting it doesn't know. 0.4.0 takes
    /// <c>flowShift</c>, and a model with a <c>tokenizer</c> file, which an older plugin refuses as a role it doesn't know.
    /// </summary>
    public string Version => "0.4.0";

    public IReadOnlyList<string> Kinds => [Generate, Edit];

    public IReadOnlySet<string>? InputKeys(string kind) => kind is Generate or Edit ? ImageRequest.InputKeys : null;

    public IReadOnlyList<FileRole> Roles => ModelRoles.Select(role => role.Role).ToList();

    public EngineRelease Release => PinnedRelease;

    public bool CanRunOn(Machine machine) => true;

    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Action<string> log) => StableDiffusionCppEngine.Load(folder, log);

    public async Task LoadAsync(ModelFiles model, CancellationToken cancellation)
    {
        Unload();
        var options = new ContextOptions(FilesOf(model), ModelSettings.From(model.Defaults));
        if (!engineless && !StableDiffusionCppEngine.IsLoaded) throw new PluginException("stable-diffusion.cpp isn't loaded: the plugin loads its engine before it takes jobs.");
        session = await Task.Run(() =>
        {
            var made = new EngineSession(fromDisk => makeContext(options, fromDisk), StableDiffusionCppEngine.Log);
            if (made.MakesImages()) return made;
            made.Dispose();
            throw new PluginException($"stable-diffusion.cpp makes no images with {model.Id}'s files: it doesn't know the model, or a file is of another kind than its role says.", "unknownModel");
        }, cancellation);
        settings = options.Settings;
        StableDiffusionCppEngine.Log($"stable-diffusion-cpp: {model.Id} is ready{(session.ModelName() is { } name ? $", a {name} model" : "")}; its weights load with its first image.");
    }

    public Task<JobResult> RunAsync(Job job, IJobContext context)
    {
        if (session is not { } loaded || job.Model is not { } model) throw new PluginException($"{job.Kind} needs a model, loaded first.", "noModel");
        return job.RunEachAsync(context, (todo, own) => RunAsync(loaded, model, job.Kind, todo, own));
    }

    /// <summary>Makes a todo's image.</summary>
    private async Task<TodoResult> RunAsync(EngineSession loaded, ModelFiles model, string kind, Todo todo, IJobContext context)
    {
        var request = ImageRequest.Parse(todo.Input, model.Defaults);
        var loras = request.Loras.Select(lora => lora.In(todo)).ToList();
        var loraFiles = loras.Select(lora => lora.File).ToHashSet();
        var imageFiles = todo.Files.Where(file => !loraFiles.Contains(file)).ToList();
        if (kind == Edit && imageFiles.Count == 0) throw Fields.Invalid($"{Edit} needs the image to edit, as the todo's first file that isn't a LoRA.");
        var images = imageFiles.Select(file => ImageFiles.Read(file, settings.Alpha)).ToList();
        var seed = request.Seed ?? Random.Shared.NextInt64(1, int.MaxValue);
        var pass = request.Pass(images, loras, seed);

        context.Cancellation.ThrowIfCancellationRequested();
        GeneratedImage made;
        using (context.Cancellation.Register(loaded.Cancel))
        {
            try
            {
                made = await Task.Factory.StartNew(() => loaded.Generate(pass, progress => context.Report(Reported(progress, loaded.FromDisk)), context.Cancellation), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch (GenerationException error) when (error.Status == Native.Status.Cancelled || context.Cancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException("The job was stopped.", error, context.Cancellation);
            }
            catch (GenerationException error)
            {
                throw Failure(error);
            }
        }
        var file = new FileInfo(Path.Combine(context.WorkDirectory.FullName, "image.png"));
        await File.WriteAllBytesAsync(file.FullName, ImageFiles.Png(made.Image, made.PngMetadata), context.Cancellation);
        return new TodoResult(new JsonObject { ["width"] = made.Image.Width, ["height"] = made.Image.Height }, [file], seed, pass.Parameters());
    }

    public void Unload()
    {
        session?.Dispose();
        session = null;
    }

    /// <summary>The model's files under the engine's keys. A file of a role the plugin doesn't know, or a model with neither a whole model nor a diffusion model, can't load.</summary>
    internal static List<(string Key, string Path)> FilesOf(ModelFiles model)
    {
        var files = new List<(string Key, string Path)>();
        foreach (var file in model.Files)
        {
            if (ModelRoles.FirstOrDefault(known => known.Role.Role == file.Role) is not { Role: not null } role) throw new PluginException($"{model.Id} has a file of the role {file.Role}, which the plugin doesn't know: {string.Join(", ", ModelRoles.Select(known => known.Role.Role))}.", "unknownRole");
            files.Add((role.Key, role.Key == TokenizerKey ? MainTokenizer(file.Path.FullName) : file.Path.FullName));
        }
        if (!model.Files.Any(file => file.Role is "model" or "diffusion")) throw new PluginException($"{model.Id} has neither a whole model (model) nor a diffusion model (diffusion): the plugin has nothing to make images with.", "noModel");
        return files;
    }

    /// <summary>
    /// A tokenizer's file as the engine's <c>tokenizer</c> key takes it, for the main text encoder: the path as it is, but
    /// one holding a "=", which the engine would read as a list of slots, named as the main one's.
    /// </summary>
    internal static string MainTokenizer(string path) => path.Contains('=') ? "main=" + path : path;

    /// <summary>The engine's progress as the job reports it: its stage, its steps when it counts them, and why it is slow when the model is read from disk at every step.</summary>
    internal static Progress Reported(EngineProgress progress, bool alwaysFromDisk) => new(
        progress.Stage.Length > 0 ? progress.Stage : null,
        progress.Total > 0 ? (int)progress.Completed : null,
        progress.Total > 0 ? (int)progress.Total : null,
        progress.FromDisk ? DiskReads.Words(alwaysFromDisk) : progress.Detail.Length > 0 ? progress.Detail : null);

    /// <summary>
    /// A failed image as the job's failure. Running out of memory may not happen on a peon with more of it, so another may try;
    /// a model the engine can't load, or settings it refuses, would fail the same way everywhere.
    /// </summary>
    internal static PluginException Failure(GenerationException error) => error.Status switch
    {
        _ when EngineSession.IsOutOfMemory(error) => new PluginException($"{error.Message} (not enough free RAM or GPU memory for this image on this peon)", "outOfMemory", retryable: true),
        Native.Status.LoadFailed => new PluginException(error.Message, "loadFailed"),
        Native.Status.InvalidArgument or Native.Status.UnknownKey or Native.Status.TypeMismatch or Native.Status.OutOfRange or Native.Status.Unsupported => Fields.Invalid(error.Message),
        _ => new PluginException(error.Message, "generationFailed"),
    };

    private static EngineArchive Archive(string name, string sha256, long size) => new(new Uri(Download + name), sha256, size);
}
