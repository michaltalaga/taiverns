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

    private const string Download = "https://github.com/leejet/stable-diffusion.cpp/releases/download/master-1127-79dc7ca/";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64), Mac = new(EngineOs.MacOS, Architecture.Arm64);

    /// <summary>
    /// The release, as published on GitHub, with the sha256 GitHub gives each file. On Windows, CUDA's build needs NVIDIA's
    /// runtime, published apart. The Linux builds but ROCm's were made on Ubuntu 26.04, and need its C library or a newer one.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = new("stable-diffusion.cpp", "master-1127-79dc7ca", "79dc7ca",
    [
        new("cuda12", "CUDA 12", Windows, EngineBackend.Cuda,
        [
            Archive("sd-master-79dc7ca-bin-win-cuda12-x64.zip", "984b6e22803df7cf8ddff968c6e7abbb026b06f326e1d00471b484e59f891f2b", 413_084_402),
            Archive("cudart-sd-bin-win-cu12-x64.zip", "fe20366827d357c00797eebb58244dddab7fd9a348d70090c3871004c320f38d", 563_452_046),
        ]),
        new("vulkan", "Vulkan", Windows, EngineBackend.Vulkan, [Archive("sd-master-79dc7ca-bin-win-vulkan-x64.zip", "cc504eabda2001367ab21d752b27da60a884e7c5c61f84d79e006b5ea4e5dc9f", 30_956_796)]),
        new("rocm", "ROCm 10.1", Windows, EngineBackend.Rocm, [Archive("sd-master-79dc7ca-bin-win-rocm-10.1.0-x64.zip", "f70fae2504e749aa7bb66425a3e0be6ed2be441d23577563d448ef37555ef239", 284_844_471)]),
        new("cpu", "CPU", Windows, EngineBackend.Cpu, [Archive("sd-master-79dc7ca-bin-win-cpu-x64.zip", "345d3ab72eec70c23f29cd3414a4403f8ee4d706811cd04b92e3b3ac9c75edbb", 19_004_333)]),
        new("vulkan", "Vulkan", Linux, EngineBackend.Vulkan, [Archive("sd-master-79dc7ca-bin-Linux-Ubuntu-26.04-x86_64-vulkan.zip", "b00638b1ce9b5ec6e96169260a4cb40d67ac1d9284c95e71200b0cea9b2dcb86", 43_890_285)]),
        new("rocm", "ROCm 10.1", Linux, EngineBackend.Rocm, [Archive("sd-master-79dc7ca-bin-Linux-Ubuntu-24.04-x86_64-rocm-10.1.0.zip", "45247fac0f4588a1e61b12e13a0150bb31c9a8760129055c35f49ba38a8fdc0f", 323_484_121)]),
        new("cpu", "CPU", Linux, EngineBackend.Cpu, [Archive("sd-master-79dc7ca-bin-Linux-Ubuntu-26.04-x86_64.zip", "b1afb65b7c9712cad5b59c1020ea90b6c482fc42c4498db7f9a2fbb2e5e0ab94", 30_800_118)]),
        new("metal", "Metal", Mac, EngineBackend.Metal, [Archive("sd-master-79dc7ca-bin-Darwin-macOS-26.7.2-arm64.zip", "3813e319158289a23e512992cf2a8429664c9af808305d2d9e5cdd150f803447", 39_649_910)]),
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
        (new("text-encoder", "Reads the description: a language model, such as Qwen's, for models that use one.", false, ["*text_encoders/*", "*text_encoder*", "*text-encoder*", "*instruct*", "*qwen*vl*", "*mistral*", "*gemma*", "*llama*"]), "llm_path"),
        (new("diffusion", "The model itself, without its text encoders and VAE.", false, ["*diffusion_models/*", "*unet*", "*transformer*", "*flux*", "*qwen*image*", "*chroma*", "*wan2*", "*z_image*", "*z-image*"]), "diffusion_model_path"),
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

    /// <summary>0.3.0 takes LoRAs; a peon with an older plugin refuses <c>loras</c> as a setting it doesn't know.</summary>
    public string Version => "0.3.0";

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
            files.Add((role.Key, file.Path.FullName));
        }
        if (!model.Files.Any(file => file.Role is "model" or "diffusion")) throw new PluginException($"{model.Id} has neither a whole model (model) nor a diffusion model (diffusion): the plugin has nothing to make images with.", "noModel");
        return files;
    }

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
