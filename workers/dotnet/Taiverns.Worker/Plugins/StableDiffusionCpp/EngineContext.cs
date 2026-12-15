using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Taiverns.Worker.Plugins.StableDiffusionCpp.Native;

namespace Taiverns.Worker.Plugins.StableDiffusionCpp;

/// <summary>A failure the engine reported, with its status, which tells a model that can't load from an image that failed.</summary>
internal sealed class GenerationException(Status status, string message) : Exception(message)
{
    public Status Status { get; } = status;
}

/// <summary>An image the engine made, with the PNG chunks that record how: the exact program it ran, the prompt and the seed among it.</summary>
internal sealed record GeneratedImage(Picture Image, byte[] PngMetadata);

/// <summary>A model's files, each under the engine's key for its role ("diffusion_model_path"), and the settings of the context that loads it.</summary>
internal sealed record ContextOptions(IReadOnlyList<(string Key, string Path)> Files, ModelSettings Settings);

/// <summary>One model in the engine: what <see cref="EngineSession"/> makes images with, and makes again when memory runs out.</summary>
internal interface IEngineContext : IDisposable
{
    /// <summary>Whether the engine can make images with the model's files, which it reads the headers of to tell.</summary>
    bool MakesImages();

    /// <summary>The kind of model the engine found, as it names it.</summary>
    string? ModelName();

    /// <summary>Makes one image, reporting progress as it goes. Throws <see cref="GenerationException"/>; its status is <see cref="Status.Cancelled"/> once <see cref="Cancel"/> stopped it.</summary>
    GeneratedImage Generate(Pass pass, Action<EngineProgress> progress, CancellationToken cancellation);

    /// <summary>Stops the image being made as soon as the engine can; safe to call from another thread.</summary>
    void Cancel();
}

/// <summary>
/// A stable-diffusion.cpp context, holding one model in this process. The engine loads the model's weights with the first
/// image, and keeps them for the rest, so a run of images pays the loading once. <c>params_backend=disk</c> has it read the
/// weights from disk at every step, for a model that doesn't fit in RAM.
/// <para>
/// An image's LoRAs are given with the image, never with the context. The engine merges a LoRA into the weights it changes
/// (or, for quantized or offloaded weights, applies it as it runs), and when the next image asks for other LoRAs or none, it
/// reads those weights again from the model's files: nothing of one image's LoRAs stays in the model for the next, and the
/// model isn't loaded again.
/// </para>
/// </summary>
internal sealed unsafe class EngineContext : IEngineContext
{
    private readonly DiskReads reads = new();
    private nint context;
    private GCHandle self;
    private Action<EngineProgress>? onProgress;

    public EngineContext(ContextOptions options, bool fromDisk)
    {
        var settings = sd_ctx_opt_create();
        try
        {
            foreach (var (key, path) in options.Files) Set(settings, key, path);
            if (options.Settings.Rng is { } rng) Set(settings, "rng_type", rng);
            if (options.Settings.FlashAttention is { } flash) Check(SetBool(settings, "diffusion_flash_attn", flash));
            if (fromDisk) Set(settings, "params_backend", "disk");
            nint created;
            Check(sd_ctx_create(settings, &created));
            context = created;
        }
        finally
        {
            sd_opt_free(settings);
        }
        self = GCHandle.Alloc(this);
        var status = sd_ctx_set_progress_callback(context, &OnProgress, (void*)GCHandle.ToIntPtr(self), null);
        if (status == Status.Ok) return;
        var failure = Failure(status);
        Dispose();
        throw failure;
    }

    public bool MakesImages() => sd_ctx_supports_image_generation(context) != 0;

    public string? ModelName() => Text(sd_get_model_version_name(context)) is { } name && name != "Unknown" ? name : null;

    public GeneratedImage Generate(Pass pass, Action<EngineProgress> progress, CancellationToken cancellation)
    {
        // A cancel that came after the last image ended would stop this one: it is cleared, and the job's own checked after.
        sd_cancel_generation(context, CancelMode.Reset);
        cancellation.ThrowIfCancellationRequested();
        onProgress = progress;
        StableDiffusionCppEngine.BeginPass(reads);
        var options = sd_img_gen_opt_create();
        var images = new List<nint>();
        nint result = 0;
        try
        {
            Set(options, "prompt", pass.Prompt);
            if (pass.NegativePrompt is { } negative) Set(options, "negative_prompt", negative);
            Check(SetInt(options, "width", pass.Width));
            Check(SetInt(options, "height", pass.Height));
            Check(SetInt(options, "seed", pass.Seed));
            if (pass.Steps is { } steps) Check(SetInt(options, "sample.steps", steps));
            if (pass.Cfg is { } cfg) Check(SetFloat(options, "sample.guidance.txt_cfg", cfg));
            if (pass.Sampler is { } sampler) Set(options, "sample.method", sampler);
            if (pass.Scheduler is { } scheduler) Set(options, "sample.scheduler", scheduler);
            if (pass.FlowShift is { } shift) Check(SetFloat(options, "sample.flow_shift", shift));
            if (pass.VaeTiling) Check(SetBool(options, "vae_tiling.enabled", true));
            if (pass.Loras.Count > 0) SetLoras(options, pass.Loras);
            foreach (var image in pass.Images) images.Add(Tensor(image));
            // With a strength, the first image is the one to change; the others, and every image without one, are references.
            var references = images;
            if (pass.Strength is { } strength && images.Count > 0)
            {
                Check(SetTensor(options, "init_image", images[0]));
                Check(SetFloat(options, "strength", strength));
                references = images[1..];
            }
            if (references.Count > 0)
                fixed (nint* list = references.ToArray())
                fixed (byte* key = Utf8("ref_images"))
                    Check(sd_opt_set_tensors(options, key, list, (nuint)references.Count));
            Check(sd_generate_image(context, options, &result));
            if (sd_result_get_image_count(result) == 0) throw new GenerationException(Status.GenerationFailed, "The engine made no image.");
            var made = sd_result_get_image(result, 0);
            var pixels = new byte[(int)sd_tensor_byte_size(made)];
            Marshal.Copy((nint)sd_tensor_data(made), pixels, 0, pixels.Length);
            var picture = new Picture((int)sd_tensor_dim(made, 1), (int)sd_tensor_dim(made, 2), (int)sd_tensor_dim(made, 0), pixels);
            return new GeneratedImage(picture, PngMetadata(sd_result_get_generation_info(result, 0)));
        }
        finally
        {
            sd_result_free(result);
            foreach (var image in images) sd_tensor_free(image);
            sd_opt_free(options);
            onProgress = null;
        }
    }

    public void Cancel()
    {
        if (context != 0) sd_cancel_generation(context, CancelMode.All);
    }

    public void Dispose()
    {
        if (context == 0) return;
        sd_ctx_set_progress_callback(context, null, null, null);
        sd_ctx_free(context);
        context = 0;
        self.Free();
    }

    /// <summary>An image as the engine takes it: U8, shaped [channels, width, height], the channels interleaved, so exactly the rows as they are.</summary>
    private static nint Tensor(Picture image)
    {
        long* shape = stackalloc long[] { image.Channels, image.Width, image.Height };
        fixed (byte* pixels = image.Pixels)
        {
            var tensor = sd_tensor_create(TensorU8, 3, shape, pixels, (nuint)image.Pixels.Length);
            return tensor != 0 ? tensor : throw Failure(Status.InvalidArgument);
        }
    }

    /// <summary>
    /// The PNG chunks that record how the image was made, as the engine's own programs write them: the program it ran
    /// (<c>dgl</c>), then the settings as WebUI text (<c>parameters</c>), when the engine can tell them from the program. None
    /// when it gave no program.
    /// </summary>
    private static byte[] PngMetadata(byte* program)
    {
        if (Text(program) is not { Length: > 0 } source) return [];
        return Infotext(Text(sd_get_generation_metadata(program))) is { Length: > 0 } parameters
            ? [.. ImageFiles.TextChunk("dgl", source), .. ImageFiles.TextChunk("parameters", parameters)]
            : ImageFiles.TextChunk("dgl", source);
    }

    /// <summary>The <c>infotext</c> of the engine's JSON of what a program sets; null when it gave none.</summary>
    internal static string? Infotext(string? metadata)
    {
        if (metadata is null) return null;
        try { return JsonNode.Parse(metadata) is JsonObject fields && fields["infotext"] is JsonValue text && text.TryGetValue<string>(out var infotext) ? infotext : null; }
        catch (JsonException) { return null; }
    }

    private static void Set(nint options, string key, string value)
    {
        fixed (byte* name = Utf8(key))
        fixed (byte* text = Utf8(value))
            Check(sd_opt_set_string(options, name, text));
    }

    private static Status SetInt(nint options, string key, long value)
    {
        fixed (byte* name = Utf8(key)) return sd_opt_set_int(options, name, value);
    }

    private static Status SetFloat(nint options, string key, double value)
    {
        fixed (byte* name = Utf8(key)) return sd_opt_set_float(options, name, value);
    }

    private static Status SetBool(nint options, string key, bool value)
    {
        fixed (byte* name = Utf8(key)) return sd_opt_set_bool(options, name, value ? (byte)1 : (byte)0);
    }

    private static Status SetTensor(nint options, string key, nint tensor)
    {
        fixed (byte* name = Utf8(key)) return sd_opt_set_tensor(options, name, tensor);
    }

    /// <summary>The image's LoRAs, by their files' paths. The setter copies the paths, so the copies made for it go straight after.</summary>
    private static void SetLoras(nint options, IReadOnlyList<LoraFile> loras)
    {
        var entries = new LoraEntry[loras.Count];
        try
        {
            for (var index = 0; index < loras.Count; index++) entries[index] = new LoraEntry { Multiplier = (float)loras[index].Lora.Strength, Path = (byte*)Marshal.StringToCoTaskMemUTF8(loras[index].File.FullName) };
            fixed (LoraEntry* list = entries)
            fixed (byte* key = Utf8("loras"))
                Check(sd_opt_set_loras(options, key, list, (nuint)entries.Length));
        }
        finally
        {
            foreach (var entry in entries) Marshal.FreeCoTaskMem((nint)entry.Path);
        }
    }

    private static void Check(Status status)
    {
        if (status != Status.Ok) throw Failure(status);
    }

    /// <summary>The engine's own diagnostic for the call that failed, with the first error it logged since the image began, often the real cause.</summary>
    private static GenerationException Failure(Status status)
    {
        var message = string.Join(" - ", new[] { LastError(), StableDiffusionCppEngine.FirstError() }.Where(part => !string.IsNullOrWhiteSpace(part)).Distinct());
        return new GenerationException(status, message.Length > 0 ? message : $"The engine failed: {status}.");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnProgress(GenerationProgress* progress, void* data)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)data).Target is not EngineContext context || context.onProgress is not { } report) return;
            var now = new EngineProgress(Text(progress->Stage) ?? "", Text(progress->Detail) ?? "", progress->Completed, progress->Total);
            report(now with { FromDisk = context.reads.At(now) });
        }
        catch { /* the engine calls this from native code: nothing may escape */ }
    }
}
