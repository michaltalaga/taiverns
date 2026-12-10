using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Onnx;
using Job = Taiverns.Worker.Job;
using Todo = Taiverns.Worker.Todo;

namespace Taiverns.ContractTests;

/// <summary>
/// Runs only where the machine names an engine, a detection model and pictures with things in them:
/// <list type="bullet">
/// <item><c>TAIVERNS_ONNX_ENGINE</c>: a folder with a build of the onnx plugin's release of ONNX Runtime, CUDA's or the CPU's;</item>
/// <item><c>TAIVERNS_DETECT_MODEL</c>: a detection network, as an ONNX file;</item>
/// <item><c>TAIVERNS_DETECT_PICTURES</c>: pictures of what it finds, as a folder of them or their files, separated by <c>;</c>;</item>
/// <item><c>TAIVERNS_DETECT_DEFAULTS</c>, if wanted: the model version's defaults, as JSON (<c>{"layout":"anchorBased"}</c>).</item>
/// </list>
/// </summary>
public sealed class DetectFactAttribute : FactAttribute
{
    public const string Engine = MatteFactAttribute.Engine, Model = "TAIVERNS_DETECT_MODEL", Pictures = "TAIVERNS_DETECT_PICTURES", Defaults = "TAIVERNS_DETECT_DEFAULTS";

    public DetectFactAttribute()
    {
        if (new[] { Engine, Model, Pictures }.Any(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
            Skip = $"Runs a detection model: set {Engine} to a folder with the onnx plugin's engine, {Model} to a detection network's ONNX file, and {Pictures} to pictures of what it finds.";
    }

    public static FileInfo ModelFile() => new(Environment.GetEnvironmentVariable(Model)!);

    public static IReadOnlyList<FileInfo> PictureFiles()
    {
        var given = Environment.GetEnvironmentVariable(Pictures)!;
        return Directory.Exists(given)
            ? [.. new DirectoryInfo(given).EnumerateFiles().Where(file => file.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp").OrderBy(file => file.Name, StringComparer.Ordinal)]
            : [.. given.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(path => new FileInfo(path))];
    }

    public static JsonNode? ModelDefaults() => Environment.GetEnvironmentVariable(Defaults) is { Length: > 0 } json ? JsonNode.Parse(json) : null;
}

/// <summary>
/// <c>image.detect</c> end to end, on the machine's GPU or its CPU: a quest giver posts a quest of pictures, a todo each;
/// the first picture again at half its size, whose objects must come back where they were, in its own pixels; and the first
/// again with a higher score of its own. The onnx plugin of a peon brings back each todo's objects, as ONNX Runtime's CPU
/// provider finds them in the same picture, within what two providers' arithmetic differs by.
/// </summary>
[Collection(nameof(Server))]
public sealed class DetectTests(Server server)
{
    /// <summary>The peon's cache, kept between runs so that the model's file is hashed once.</summary>
    private static readonly DirectoryInfo Cache = new(Path.Combine(Path.GetTempPath(), "taiverns-detect-contract"));

    /// <summary>The score of an object sure enough that the same picture at half its size must give it too.</summary>
    private const float Sure = 0.5f;

    [DetectFact]
    public async Task A_detect_quest_comes_back_with_each_pictures_objects_as_the_CPU_finds_them()
    {
        var file = DetectFactAttribute.ModelFile();
        await using var run = await PluginRun.StartAsync(server, new OnnxPlugin(), MatteFactAttribute.EngineFolder(), "my-detection-model", [OnnxPlugin.Detect], [("model", file)], DetectFactAttribute.ModelDefaults(), Cache);
        var cancellation = run.Cancellation;
        var pictures = DetectFactAttribute.PictureFiles().ToList();
        Assert.NotEmpty(pictures);
        var first = ImageFiles.ReadRgba(pictures[0]);
        var half = new FileInfo(Path.Combine(run.Outputs.FullName, $"half-{pictures[0].Name}.png"));
        var (halfWidth, halfHeight) = (first.Width / 2, first.Height / 2);
        await File.WriteAllBytesAsync(half.FullName, ImageFiles.Png(new Picture(halfWidth, halfHeight, 3, Resampling.Resize(first, halfWidth, halfHeight, 0, 0, halfWidth, halfHeight, [0, 0, 0])), []), cancellation);
        var threshold = DetectSettings.Parse(null, DetectFactAttribute.ModelDefaults()).Score;
        var higher = Math.Round((threshold + 1) / 2, 2);
        List<(FileInfo Picture, JsonObject? Input)> todos = [.. pictures.Select(picture => (picture, (JsonObject?)null)), (half, null), (pictures[0], new JsonObject { ["score"] = higher })];

        var job = await run.Client.PostTodosAsync(OnnxPlugin.Detect, todos.Select(todo => new NewTodo(todo.Input, [todo.Picture])), new JobOptions(Model: run.Model.Name), cancellation);
        var progress = new List<Progress>();
        await foreach (var now in job.ProgressAsync(cancellation))
        {
            progress.Add(now);
            run.Log($"progress: todo {now.Todo}/{now.Todos} {now.Stage} {now.Step}/{now.Steps}");
        }
        var results = await job.ResultsAsync(cancellation);

        Assert.Equal(todos.Count, results.Count);
        Assert.All(results, result => Assert.Null(result.Error));
        var found = results.Select(result => Read(result.Output!)).ToList();
        var onCpu = OnCpu(file, run.Model, todos);
        for (var index = 0; index < todos.Count; index++)
        {
            var (worstOverlap, worstScore, worstPoint) = Agree(found[index], onCpu[index], threshold);
            run.Log($"todo {index + 1}, {todos[index].Picture.Name}{(todos[index].Input is null ? "" : $" {todos[index].Input!.ToJsonString()}")}: {found[index].Count} objects ({string.Join(", ", found[index].Take(8).Select(Shown))}{(found[index].Count > 8 ? ", …" : "")}); against the CPU's {onCpu[index].Count}, the worst overlap {worstOverlap:0.0000}, score {worstScore:0.0e0} apart, keypoint {worstPoint:0.00} pixels");
            Assert.True(worstOverlap > 0.98 && worstScore < 0.01 && worstPoint < 1, $"todo {index + 1}'s objects are off the CPU's: overlap {worstOverlap}, scores {worstScore} apart, keypoints {worstPoint} pixels apart");
        }
        Assert.Contains(found.Take(pictures.Count), objects => objects.Count > 0);
        // The picture at half its size gives its sure objects where the whole picture gives them, in its own pixels.
        foreach (var sure in found[0].Where(found => found.Score >= Sure))
        {
            var best = found[pictures.Count].Where(other => other.Class == sure.Class).Select(other => Overlap(sure, Scaled(other, (double)first.Width / halfWidth, (double)first.Height / halfHeight))).DefaultIfEmpty(0).Max();
            run.Log($"{Shown(sure)}: at half the size, it overlaps by {best:0.000}");
            Assert.True(best > 0.7, $"{Shown(sure)} isn't where the picture at half its size has it: it overlaps by {best}");
        }
        Assert.All(found[^1], found => Assert.True(found.Score >= higher));
        Assert.Equal(found[0].Count(found => found.Score >= higher), found[^1].Count);
        Assert.Equal(higher, results[^1].Parameters!["score"]!.GetValue<double>());
        var record = Assert.Single(job.Job.Attempts).Record!;
        Assert.Equal(run.Model.Files.Select(file => file.Sha256), record.Model!.Files);
        Assert.Equal(todos.Count, progress.Where(now => now.Stage == Detection.Stage).Select(now => now.Todo).Distinct().Count());
    }

    /// <summary>An object as a todo's output gives it.</summary>
    private sealed record Found(double X, double Y, double Width, double Height, double Score, int Class, string? Name, (double X, double Y)[] Keypoints);

    private static List<Found> Read(JsonNode output) => [.. output["detections"]!.AsArray().Select(detection =>
    {
        var box = detection!["box"]!;
        var points = detection["keypoints"]?.AsArray().Select(point => (point!["x"]!.GetValue<double>(), point["y"]!.GetValue<double>())).ToArray() ?? [];
        return new Found(box["x"]!.GetValue<double>(), box["y"]!.GetValue<double>(), box["width"]!.GetValue<double>(), box["height"]!.GetValue<double>(), detection["score"]!.GetValue<double>(), detection["class"]!.GetValue<int>(), detection["name"]?.GetValue<string>(), points);
    })];

    private static string Shown(Found found) => $"{found.Name ?? $"class {found.Class}"} {found.Score:0.00} at {found.X:0},{found.Y:0} {found.Width:0}x{found.Height:0}{(found.Keypoints.Length > 0 ? $" with {found.Keypoints.Length} keypoints" : "")}";

    private static Found Scaled(Found found, double across, double down) => found with { X = found.X * across, Y = found.Y * down, Width = found.Width * across, Height = found.Height * down };

    private static double Overlap(Found a, Found b)
    {
        var across = Math.Max(0, Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X));
        var down = Math.Max(0, Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y));
        var union = a.Width * a.Height + b.Width * b.Height - across * down;
        return union > 0 ? across * down / union : 0;
    }

    /// <summary>
    /// How far two lists of objects agree: each object of either scored clear of the threshold, its best match of its class
    /// in the other, by overlap, the worst of them; and of those, the scores and keypoints furthest apart. An object near the
    /// threshold may be in one list and not the other, as the two providers' scores differ in their last digits.
    /// </summary>
    private static (double Overlap, double Score, double Point) Agree(List<Found> these, List<Found> those, double threshold)
    {
        var (overlap, score, point) = (1.0, 0.0, 0.0);
        foreach (var (from, to) in new[] { (these, those), (those, these) })
            foreach (var found in from.Where(found => found.Score >= threshold + 0.02))
            {
                var match = to.Where(other => other.Class == found.Class).MaxBy(other => Overlap(found, other));
                if (match is null) return (0, 1, double.PositiveInfinity);
                overlap = Math.Min(overlap, Overlap(found, match));
                score = Math.Max(score, Math.Abs(found.Score - match.Score));
                point = Math.Max(point, found.Keypoints.Zip(match.Keypoints, (a, b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y))).DefaultIfEmpty(0).Max());
            }
        return (overlap, score, point);
    }

    /// <summary>Each todo's objects found in this process on ONNX Runtime's CPU provider, by the kind's own steps, from the same files and settings.</summary>
    private static List<List<Found>> OnCpu(FileInfo file, ModelVersion version, IReadOnlyList<(FileInfo Picture, JsonObject? Input)> todos)
    {
        using var model = OnnxModel.LoadOnCpu(file);
        var detection = new Detection();
        var job = new Job("on-the-cpu", OnnxPlugin.Detect, [.. todos.Select((todo, index) => new Todo(index + 1, todo.Input?.DeepClone(), [todo.Picture]))], new ModelFiles("my-detection-model", 1, [], version.Defaults), 1, null);
        var work = Directory.CreateTempSubdirectory("taiverns-detect-cpu-");
        try { return [.. job.Todos.Select(todo => Read(JsonNode.Parse(detection.Run(model, job, todo, new Context(work)).Output!.ToJsonString())!))]; }
        finally { work.Delete(recursive: true); }
    }

    private sealed class Context(DirectoryInfo work) : IJobContext
    {
        public CancellationToken Cancellation => CancellationToken.None;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) { }
    }
}
