using static Taiverns.Worker.Plugins.StableDiffusionCpp.Native;

namespace Taiverns.Worker.Plugins.StableDiffusionCpp;

/// <summary>
/// The context a loaded model makes its images with, made again when memory runs out (DESIGN.md, "The first plugins"; CONTEXT.md, decision 15).
/// <list type="bullet">
/// <item>The engine first decides by itself where the weights go, by the free GPU memory and RAM. If RAM then runs out, the
/// image is made once more by a context that reads the weights from disk at every step, made before the old one goes so a
/// failure leaves a working one, and every later image keeps reading them from disk until the model is loaded again.</item>
/// <item>If the GPU can't make room for an image (<see cref="IsShortOfGpuMemory"/>), it is made once more by a fresh context,
/// the old one gone first: the GPU memory a context holds grows with its images and isn't given back while it lives, and a
/// fresh one has what its first image had.</item>
/// </list>
/// Each is said in the log.
/// </summary>
internal sealed class EngineSession : IDisposable
{
    private readonly Func<bool, IEngineContext> create;
    private readonly Logger log;
    private readonly Lock gate = new();
    private IEngineContext context;

    /// <param name="create">Makes a context, reading the weights from disk at every step when asked.</param>
    public EngineSession(Func<bool, IEngineContext> create, Logger log)
    {
        this.create = create;
        this.log = log;
        context = create(false);
    }

    /// <summary>Whether the model is read from disk at every step, since it ran out of memory in RAM.</summary>
    public bool FromDisk { get; private set; }

    public bool MakesImages() => context.MakesImages();

    public string? ModelName() => context.ModelName();

    public GeneratedImage Generate(Pass pass, Action<EngineProgress> progress, CancellationToken cancellation)
    {
        try
        {
            return context.Generate(pass, progress, cancellation);
        }
        catch (GenerationException error) when (IsShortOfGpuMemory(error.Message) && !cancellation.IsCancellationRequested)
        {
            log($"stable-diffusion-cpp: the GPU couldn't make room for the image ({error.Message}); it is made again with a fresh context.", Tone.Warning);
            lock (gate)
            {
                context.Dispose();
                context = create(FromDisk);
            }
            return context.Generate(pass, progress, cancellation);
        }
        catch (GenerationException error) when (!FromDisk && IsOutOfMemory(error) && !cancellation.IsCancellationRequested)
        {
            log($"stable-diffusion-cpp: memory ran out with the model in RAM ({error.Message}); the image is made again with the model read from disk at every step, slower, until the model is loaded again.", Tone.Warning);
            var fromDisk = create(true);
            lock (gate)
            {
                context.Dispose();
                context = fromDisk;
            }
            FromDisk = true;
            return context.Generate(pass, progress, cancellation);
        }
    }

    /// <summary>Stops the image being made as soon as the engine can; safe to call from another thread.</summary>
    public void Cancel()
    {
        lock (gate) context.Cancel();
    }

    public void Dispose()
    {
        lock (gate) context.Dispose();
    }

    /// <summary>Running out of RAM or GPU memory: the engine's status, or one of the messages it says it with ("RAM graph capacity exceeded", "workspace capacity check", "… failed during weight preparation").</summary>
    public static bool IsOutOfMemory(GenerationException error) => error.Status == Status.OutOfMemory || IsShortOfGpuMemory(error.Message) || error.Message.Contains("capacity", StringComparison.OrdinalIgnoreCase) || error.Message.Contains("memory", StringComparison.OrdinalIgnoreCase) || error.Message.Contains("workspace", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The GPU couldn't make room for a part of the model as an image went through it ("… segment 25/34 (…) failed during
    /// weight preparation", or "… during workspace preparation"), however the image's own message words it.
    /// </summary>
    public static bool IsShortOfGpuMemory(string message) => message.Contains("failed during weight preparation", StringComparison.OrdinalIgnoreCase) || message.Contains("failed during workspace preparation", StringComparison.OrdinalIgnoreCase);
}
