using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Onnx;
using Job = Taiverns.Worker.Job;
using Todo = Taiverns.Worker.Todo;

namespace Taiverns.ContractTests;

/// <summary>
/// Runs only where the machine names an engine and an embedding model:
/// <list type="bullet">
/// <item><c>TAIVERNS_ONNX_ENGINE</c>: a folder with a build of the onnx plugin's release of ONNX Runtime, CUDA's or the CPU's;</item>
/// <item><c>TAIVERNS_EMBED_MODEL</c>: a vision network, as an ONNX file, and, if its weights are in a file beside it,
/// <c>TAIVERNS_EMBED_DATA</c>, that file, under the name the network gives it;</item>
/// <item><c>TAIVERNS_EMBED_DEFAULTS</c>, if wanted: the model version's defaults, as JSON (<c>{"patch":14}</c>).</item>
/// </list>
/// </summary>
public sealed class EmbedFactAttribute : FactAttribute
{
    public const string Engine = MatteFactAttribute.Engine, Model = "TAIVERNS_EMBED_MODEL", Data = "TAIVERNS_EMBED_DATA", Defaults = "TAIVERNS_EMBED_DEFAULTS";

    public EmbedFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Model)))
            Skip = $"Runs an embedding model: set {Engine} to a folder with the onnx plugin's engine, and {Model} to a vision network's ONNX file.";
    }

    public static IReadOnlyList<(string Role, FileInfo File)> ModelFiles() =>
        Environment.GetEnvironmentVariable(Data) is { Length: > 0 } data
            ? [("model", new FileInfo(Environment.GetEnvironmentVariable(Model)!)), ("data", new FileInfo(data))]
            : [("model", new FileInfo(Environment.GetEnvironmentVariable(Model)!))];

    public static JsonNode? ModelDefaults() => Environment.GetEnvironmentVariable(Defaults) is { Length: > 0 } json ? JsonNode.Parse(json) : null;
}

/// <summary>
/// <c>image.embed</c> end to end, on the machine's GPU or its CPU: a quest giver posts a quest of pictures of several shapes,
/// a todo each, one of them at a smaller size of its own, and the onnx plugin of a peon brings back each picture's vector,
/// as ONNX Runtime's CPU provider makes it from the same picture, within what two providers' arithmetic differs by.
/// </summary>
[Collection(nameof(Server))]
public sealed class EmbedTests(Server server)
{
    /// <summary>The peon's cache, kept between runs so that the model's files are hashed once.</summary>
    private static readonly DirectoryInfo Cache = new(Path.Combine(Path.GetTempPath(), "taiverns-embed-contract"));

    [EmbedFact]
    public async Task An_embed_quest_comes_back_with_each_pictures_vector_as_the_CPU_makes_it()
    {
        var files = EmbedFactAttribute.ModelFiles();
        await using var run = await PluginRun.StartAsync(server, new OnnxPlugin(), MatteFactAttribute.EngineFolder(), "my-embedding-model", [OnnxPlugin.Embed], files, EmbedFactAttribute.ModelDefaults(), Cache, named: true);
        var cancellation = run.Cancellation;
        var shapes = new[] { (640, 480), (480, 640), (1200, 400), (500, 500) };
        var pictures = new List<FileInfo>();
        for (var index = 0; index < shapes.Length; index++)
        {
            var (width, height) = shapes[index];
            var picture = new FileInfo(Path.Combine(run.Outputs.FullName, $"scene-{width}x{height}.png"));
            await File.WriteAllBytesAsync(picture.FullName, ImageFiles.Png(Scene(width, height, index), []), cancellation);
            pictures.Add(picture);
        }
        // The last todo asks for a smaller size of its own, as a quest giver does for crops.
        var inputs = pictures.Select((_, index) => index == pictures.Count - 1 ? new JsonObject { ["size"] = 112 } : null).ToList();

        var job = await run.Client.PostTodosAsync(OnnxPlugin.Embed, pictures.Select((picture, index) => new NewTodo(inputs[index], [picture])), new JobOptions(Model: run.Model.Name), cancellation);
        var progress = new List<Progress>();
        await foreach (var now in job.ProgressAsync(cancellation))
        {
            progress.Add(now);
            run.Log($"progress: todo {now.Todo}/{now.Todos} {now.Stage} {now.Step}/{now.Steps}");
        }
        var results = await job.ResultsAsync(cancellation);

        Assert.Equal(pictures.Count, results.Count);
        Assert.All(results, result => Assert.Null(result.Error));
        Assert.Equal(112, results[^1].Parameters!["size"]!.GetValue<int>());
        Assert.NotEqual(112, results[0].Parameters!["size"]!.GetValue<int>());
        var onCpu = OnCpu(files, run.Model, pictures, inputs);
        for (var index = 0; index < results.Count; index++)
        {
            var vector = Embedding.Decode(results[index].Output!["embedding"]!.GetValue<string>());
            Assert.Equal(vector.Length, results[index].Output!["dimensions"]!.GetValue<int>());
            var (cosine, difference) = Compare(vector, onCpu[index]);
            run.Log($"todo {index + 1}: {vector.Length} floats, as the network took {results[index].Parameters!["width"]} by {results[index].Parameters!["height"]}; against the CPU's, cosine {cosine:0.0000000}, the largest difference {difference:0.0e0} of its length");
            Assert.True(cosine > 0.9999 && difference < 0.01, $"todo {index + 1}'s vector is off the CPU's: cosine {cosine}, the largest difference {difference} of its length");
        }
        var record = Assert.Single(job.Job.Attempts).Record!;
        Assert.Equal(run.Model.Files.Select(file => file.Sha256), record.Model!.Files);
        Assert.Equal(pictures.Count, progress.Where(now => now.Stage == Embedding.Stage).Select(now => now.Todo).Distinct().Count());
    }

    /// <summary>Each picture's vector made in this process on ONNX Runtime's CPU provider, by the kind's own steps, from the same files and settings.</summary>
    private static List<float[]> OnCpu(IReadOnlyList<(string Role, FileInfo File)> files, ModelVersion version, IReadOnlyList<FileInfo> pictures, IReadOnlyList<JsonObject?> inputs)
    {
        using var model = OnnxModel.LoadOnCpu(files[0].File);
        var embedding = new Embedding();
        var job = new Job("on-the-cpu", OnnxPlugin.Embed, [.. pictures.Select((picture, index) => new Todo(index + 1, inputs[index]?.DeepClone(), [picture]))], new ModelFiles("my-embedding-model", 1, [], version.Defaults), 1, null);
        var work = Directory.CreateTempSubdirectory("taiverns-embed-cpu-");
        try { return [.. job.Todos.Select(todo => Embedding.Decode(embedding.Run(model, job, todo, new Context(work)).Output!["embedding"]!.GetValue<string>()))]; }
        finally { work.Delete(recursive: true); }
    }

    /// <summary>The cosine of two vectors, and their largest difference as a share of the first's length.</summary>
    private static (double Cosine, double Difference) Compare(float[] a, float[] b)
    {
        double dot = 0, lengthA = 0, lengthB = 0, largest = 0;
        for (var at = 0; at < a.Length; at++)
        {
            dot += (double)a[at] * b[at];
            lengthA += (double)a[at] * a[at];
            lengthB += (double)b[at] * b[at];
            largest = Math.Max(largest, Math.Abs(a[at] - b[at]));
        }
        return (dot / Math.Sqrt(lengthA * lengthB), largest / Math.Sqrt(lengthA));
    }

    /// <summary>A plain scene of a few coloured discs on a gradient, another for each <paramref name="variant"/>.</summary>
    private static Picture Scene(int width, int height, int variant)
    {
        var random = new Random(variant + 1);
        var discs = Enumerable.Range(0, 5).Select(_ => (X: random.NextDouble() * width, Y: random.NextDouble() * height, R: (0.05 + random.NextDouble() * 0.2) * Math.Min(width, height), Colour: new[] { (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256) })).ToArray();
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var at = (y * width + x) * 3;
            (pixels[at], pixels[at + 1], pixels[at + 2]) = ((byte)(255 * x / width), (byte)(255 * y / height), (byte)(variant * 60));
            foreach (var disc in discs)
                if ((x - disc.X) * (x - disc.X) + (y - disc.Y) * (y - disc.Y) < disc.R * disc.R) disc.Colour.CopyTo(pixels, at);
        }
        return new Picture(width, height, 3, pixels);
    }

    private sealed class Context(DirectoryInfo work) : IJobContext
    {
        public CancellationToken Cancellation => CancellationToken.None;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) { }
    }
}
