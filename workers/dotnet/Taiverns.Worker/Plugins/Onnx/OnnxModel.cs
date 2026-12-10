using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>A network's input or output: its name, what its values are (null for what isn't a tensor), and its shape, with -1 for a size it leaves open.</summary>
internal sealed record TensorInfo(string Name, TensorElementType? Type, IReadOnlyList<long> Shape);

/// <summary>An output of a run: its shape and its values, as floats.</summary>
internal sealed record Output(string Name, IReadOnlyList<long> Shape, float[] Values);

/// <summary>
/// A model loaded: ONNX Runtime's session for its file, where the engine loaded runs, kept for the model's jobs. What a kind hands
/// it, and makes of what comes out, is the kind's (<see cref="IOnnxTask"/>).
/// </summary>
internal sealed class OnnxModel : IDisposable
{
    private readonly InferenceSession session;

    /// <summary>The shape of the input of the last run, whose memory the GPU's arena may still hold.</summary>
    private long[]? lastShape;

    /// <summary>Whether the session runs on CUDA, whose arena on the GPU a run may let go of.</summary>
    private readonly bool onGpu;

    private OnnxModel(InferenceSession session, bool onGpu)
    {
        this.session = session;
        this.onGpu = onGpu;
        Inputs = session.InputMetadata.Select(input => Describe(input.Key, input.Value)).ToList();
        Outputs = session.OutputMetadata.Select(output => Describe(output.Key, output.Value)).ToList();
    }

    public IReadOnlyList<TensorInfo> Inputs { get; }

    public IReadOnlyList<TensorInfo> Outputs { get; }

    /// <summary>
    /// The session for the network in <paramref name="file"/>, made with the options of the engine loaded
    /// (<see cref="OnnxRuntimeEngine.Options"/>). Running out of memory may not happen on a peon with more of it; a file that
    /// isn't a network ONNX Runtime can run would fail the same way everywhere.
    /// </summary>
    public static OnnxModel Load(FileInfo file)
    {
        using var options = OnnxRuntimeEngine.Options();
        return Load(file, options, OnnxRuntimeEngine.Provider == OnnxProvider.Cuda);
    }

    /// <summary>The session for the network in <paramref name="file"/> on ONNX Runtime's CPU provider, which every build has, whichever is loaded: to set a GPU's results beside.</summary>
    internal static OnnxModel LoadOnCpu(FileInfo file)
    {
        using var options = new SessionOptions();
        return Load(file, options, onGpu: false);
    }

    private static OnnxModel Load(FileInfo file, SessionOptions options, bool onGpu)
    {
        try { return new OnnxModel(new InferenceSession(file.FullName, options), onGpu); }
        catch (OnnxRuntimeException error) when (IsOutOfMemory(error)) { throw OutOfMemory(error); }
        catch (OnnxRuntimeException error) { throw new PluginException($"ONNX Runtime can't load the model: {error.Message.Trim()}", "loadFailed"); }
        catch (OutOfMemoryException error) { throw OutOfMemory(error); }
    }

    /// <summary>
    /// Runs the network on one input of floats, shaped <paramref name="shape"/>, and hands back its outputs, those of floats,
    /// in the network's order. <paramref name="cancellation"/> stops ONNX Runtime mid-run.
    /// </summary>
    public IReadOnlyList<Output> Run(string input, float[] values, long[] shape, CancellationToken cancellation) => Run(input, values, shape, null, false, cancellation);

    /// <summary>
    /// Runs the network on one input of floats, shaped <paramref name="shape"/>, and hands back the outputs named
    /// (<paramref name="only"/>; all of them when null), those of floats, in that order: ONNX Runtime works out only
    /// what they need. <paramref name="cancellation"/> stops ONNX Runtime mid-run.
    /// <para>
    /// On a GPU, ONNX Runtime's arena keeps what a run took for the next, and grows with each shape of input it hasn't fitted
    /// before: over pictures of many shapes, to several times what the largest needs. So a run of another shape than the one
    /// before it lets go of its memory as it ends, and so does a job's last run (<paramref name="last"/>), so that between
    /// jobs the model holds its weights alone. Runs of one shape after another keep it, as a network of a fixed size's all
    /// do: letting go costs the next run the time of finding the memory anew (decision 56).
    /// </para>
    /// </summary>
    public IReadOnlyList<Output> Run(string input, float[] values, long[] shape, IReadOnlyList<string>? only, bool last, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var release = onGpu && (last || lastShape is null || !shape.SequenceEqual(lastShape));
        lastShape = shape;
        using var run = OnnxRuntimeEngine.RunOptions(release);
        using var stop = cancellation.Register(() => run.Terminate = true);
        using var value = OrtValue.CreateTensorValueFromMemory(values, shape);
        try
        {
            var names = only?.ToList() ?? Outputs.Select(output => output.Name).ToList();
            using var results = session.Run(run, [input], [value], names);
            var outputs = new List<Output>();
            for (var index = 0; index < results.Count; index++)
            {
                var info = results[index].GetTensorTypeAndShape();
                if (info.ElementDataType == TensorElementType.Float) outputs.Add(new Output(names[index], info.Shape, results[index].GetTensorDataAsSpan<float>().ToArray()));
            }
            return outputs;
        }
        catch (OnnxRuntimeException error) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("The job was stopped.", error, cancellation); }
        catch (OnnxRuntimeException error) when (IsOutOfMemory(error)) { throw OutOfMemory(error); }
        catch (OnnxRuntimeException error) { throw new PluginException($"ONNX Runtime failed to run the model: {error.Message.Trim()}", "runFailed"); }
        catch (OutOfMemoryException error) { throw OutOfMemory(error); }
    }

    public void Dispose() => session.Dispose();

    /// <summary>
    /// Whether ONNX Runtime ran out of memory: CUDA's, cuBLAS's or cuDNN's allocator on the GPU, its own arena, or the C++
    /// runtime's on the CPU. Its errors say so only in their words.
    /// </summary>
    internal static bool IsOutOfMemory(Exception error) => error is OutOfMemoryException || OutOfMemoryWords.Any(words => error.Message.Contains(words, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] OutOfMemoryWords = ["out of memory", "Failed to allocate memory", "bad allocation", "bad_alloc", "ALLOC_FAILED"];

    private static PluginException OutOfMemory(Exception error) => new($"{error.Message.Trim()} (not enough free RAM or GPU memory for this model on this peon)", "outOfMemory", retryable: true);

    private static TensorInfo Describe(string name, NodeMetadata metadata) => metadata.IsTensor ? new(name, metadata.ElementDataType, metadata.Dimensions.Select(size => (long)size).ToList()) : new(name, null, []);
}
