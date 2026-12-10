using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>A network's input or output: its name, what its values are (null for what isn't a tensor), and its shape, with -1 for a size it leaves open.</summary>
internal sealed record TensorInfo(string Name, TensorElementType? Type, IReadOnlyList<long> Shape);

/// <summary>An output of a run: its shape and its values, as floats.</summary>
internal sealed record Output(string Name, IReadOnlyList<long> Shape, float[] Values);

/// <summary>
/// A model loaded: ONNX Runtime's session for its file, on the GPU or the CPU, kept for the model's jobs. What a kind hands
/// it, and makes of what comes out, is the kind's (<see cref="IOnnxTask"/>).
/// </summary>
internal sealed class OnnxModel : IDisposable
{
    private readonly InferenceSession session;

    private OnnxModel(InferenceSession session, bool onCuda)
    {
        this.session = session;
        OnCuda = onCuda;
        Inputs = session.InputMetadata.Select(input => Describe(input.Key, input.Value)).ToList();
        Outputs = session.OutputMetadata.Select(output => Describe(output.Key, output.Value)).ToList();
    }

    public bool OnCuda { get; }

    public IReadOnlyList<TensorInfo> Inputs { get; }

    public IReadOnlyList<TensorInfo> Outputs { get; }

    /// <summary>
    /// The session for the network in <paramref name="file"/>, made with the options of the engine loaded
    /// (<see cref="OnnxRuntimeEngine.Options"/>). Running out of memory may not happen on a peon with more of it; a file that
    /// isn't a network ONNX Runtime can run would fail the same way everywhere.
    /// </summary>
    public static OnnxModel Load(FileInfo file, bool cuda)
    {
        using var options = OnnxRuntimeEngine.Options(cuda);
        try { return new OnnxModel(new InferenceSession(file.FullName, options), cuda); }
        catch (OnnxRuntimeException error) when (IsOutOfMemory(error)) { throw OutOfMemory(error); }
        catch (OnnxRuntimeException error) { throw new PluginException($"ONNX Runtime can't load the model: {error.Message.Trim()}", "loadFailed"); }
        catch (OutOfMemoryException error) { throw OutOfMemory(error); }
    }

    /// <summary>
    /// Runs the network on one input of floats, shaped <paramref name="shape"/>, and hands back its outputs, those of floats,
    /// in the network's order. <paramref name="cancellation"/> stops ONNX Runtime mid-run.
    /// </summary>
    public IReadOnlyList<Output> Run(string input, float[] values, long[] shape, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var run = new RunOptions();
        using var stop = cancellation.Register(() => run.Terminate = true);
        using var value = OrtValue.CreateTensorValueFromMemory(values, shape);
        try
        {
            var names = Outputs.Select(output => output.Name).ToList();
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
