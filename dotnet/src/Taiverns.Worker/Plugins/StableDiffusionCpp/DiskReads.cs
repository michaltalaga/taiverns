namespace Taiverns.Worker.Plugins.StableDiffusionCpp;

/// <summary>
/// Tells from the engine's log, as an image is made, that the model is read from disk at every step: what the engine does
/// when too little RAM was free to keep it, and several times slower. Kept in memory, the model is read during the first
/// steps only, so reads in two steps running after the first two say it. Reads come from the engine's own threads.
/// </summary>
internal sealed class DiskReads
{
    /// <summary>The steps the engine may read the model in, whether it keeps it or not; and how many steps running must read after them.</summary>
    public const int FirstSteps = 2, InARow = 2;

    private int reads, running;
    private long step;

    /// <summary>Whether the image being made, or the one just made, read the model at every step.</summary>
    public bool FromDisk { get; private set; }

    /// <summary>Whether a line of the engine's log is of a part of a model read from its file ("loading 16/521 tensors from …").</summary>
    public static bool IsRead(string line) => line.StartsWith("loading ", StringComparison.Ordinal) && line.Contains(" tensors from ", StringComparison.Ordinal);

    /// <summary>A part of a model was read from its file.</summary>
    public void Read() => Interlocked.Increment(ref reads);

    /// <summary>The engine is at <paramref name="progress"/>: each sampling step is judged by the reads since the one before. A step lower than the last is another image's.</summary>
    public bool At(EngineProgress progress)
    {
        if (!progress.Sampling || progress.Completed == step && step > 0) return FromDisk;
        var read = Interlocked.Exchange(ref reads, 0) > 0;
        if (progress.Completed <= step)
        {
            running = 0;
            FromDisk = false;
        }
        step = progress.Completed;
        if (step > FirstSteps) running = read ? running + 1 : 0;
        if (running >= InARow) FromDisk = true;
        return FromDisk;
    }

    /// <summary>
    /// What the person is told while it is slow: why, and what helps. <paramref name="always"/>: the model ran out of memory in
    /// RAM, and is read from disk until it is loaded again.
    /// </summary>
    public static string Words(bool always) => always
        ? "Slow: the model is read from disk at every step, since it ran out of memory in RAM, and will be until it is loaded again."
        : "Slow: the model is read from disk at every step, since too little memory (RAM) was free when this image began. Close other programs: the next image tries again.";
}

/// <summary>What the engine is doing for the image being made: a stage such as "sampling", with a count when it has one (a total of 0 means none). <see cref="FromDisk"/>: it reads the model from disk at every step (<see cref="DiskReads"/>).</summary>
internal readonly record struct EngineProgress(string Stage, string Detail, long Completed, long Total, bool FromDisk = false)
{
    /// <summary>Denoising, the bulk of the work: <see cref="Completed"/> of <see cref="Total"/> steps.</summary>
    public bool Sampling => Stage == "sampling" && Total > 0;
}
