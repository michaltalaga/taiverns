using System.Text.Json.Nodes;
using StbImageSharp;
using Taiverns.Client;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Onnx;

namespace Taiverns.ContractTests;

/// <summary>
/// Runs only where the machine names an engine and a matting model:
/// <list type="bullet">
/// <item><c>TAIVERNS_ONNX_ENGINE</c>: a folder with a build of the onnx plugin's release of ONNX Runtime, CUDA's or the CPU's;</item>
/// <item><c>TAIVERNS_MATTE_MODEL</c>: a matting network, as one ONNX file;</item>
/// <item><c>TAIVERNS_MATTE_DEFAULTS</c>, if wanted: the model version's defaults, as JSON (<c>{"size":1024}</c>).</item>
/// </list>
/// </summary>
public sealed class MatteFactAttribute : FactAttribute
{
    public const string Engine = "TAIVERNS_ONNX_ENGINE", Model = "TAIVERNS_MATTE_MODEL", Defaults = "TAIVERNS_MATTE_DEFAULTS";

    public MatteFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Model)))
            Skip = $"Runs a matting model: set {Engine} to a folder with the onnx plugin's engine, and {Model} to a matting network's ONNX file.";
    }

    public static DirectoryInfo EngineFolder() => new(Environment.GetEnvironmentVariable(Engine)!);

    public static FileInfo ModelFile() => new(Environment.GetEnvironmentVariable(Model)!);

    public static JsonNode? ModelDefaults() => Environment.GetEnvironmentVariable(Defaults) is { Length: > 0 } json ? JsonNode.Parse(json) : null;
}

/// <summary>
/// <c>image.matte</c> end to end, on the machine's GPU or its CPU: a quest giver posts pictures of a figure on a plain
/// background, and the onnx plugin of a peon brings back a matte of each, the figure in it and the background not.
/// </summary>
[Collection(nameof(Server))]
public sealed class OnnxTests(Server server)
{
    /// <summary>The peon's cache, kept between runs so that the model's file is hashed once.</summary>
    private static readonly DirectoryInfo Cache = new(Path.Combine(Path.GetTempPath(), "taiverns-onnx-contract"));

    [MatteFact]
    public async Task A_matte_quest_comes_back_with_each_pictures_matte_the_figure_in_it_and_the_background_out()
    {
        await using var run = await PluginRun.StartAsync(server, new OnnxPlugin(), MatteFactAttribute.EngineFolder(), "my-matting-model", [OnnxPlugin.Matte], [("model", MatteFactAttribute.ModelFile())], MatteFactAttribute.ModelDefaults(), Cache);
        var cancellation = run.Cancellation;
        var sizes = new[] { (480, 640), (800, 600) };
        var pictures = new List<FileInfo>();
        foreach (var (width, height) in sizes)
        {
            var picture = new FileInfo(Path.Combine(run.Outputs.FullName, $"figure-{width}x{height}.png"));
            await File.WriteAllBytesAsync(picture.FullName, ImageFiles.Png(Figure(width, height), []), cancellation);
            pictures.Add(picture);
        }

        var job = await run.Client.PostAsync(OnnxPlugin.Matte, new { }, pictures, new JobOptions(Model: run.Model.Name), cancellation);
        var progress = new List<Progress>();
        await foreach (var now in job.ProgressAsync(cancellation))
        {
            progress.Add(now);
            run.Log($"progress: {now.Stage} {now.Step}/{now.Steps} {now.Message}");
        }
        var result = await job.ResultAsync(cancellation);

        Assert.Equal(sizes.Length, result.Files.Count);
        Assert.Equal(sizes.Length, result.Output!["mattes"]!.AsArray().Count);
        for (var index = 0; index < sizes.Length; index++)
        {
            var (width, height) = sizes[index];
            var loot = await run.LootAsync(result.Files[index], $"matte-{width}x{height}");
            var matte = ImageResult.FromMemory(await File.ReadAllBytesAsync(loot.FullName, cancellation), ColorComponents.Grey);
            Assert.Equal((width, height), (matte.Width, matte.Height));
            var (figure, background) = (matte.Data[height * 6 / 10 * width + width / 2], matte.Data[height / 20 * width + width / 20]);
            run.Log($"The matte of {width}x{height}: {figure} on the figure, {background} on the background.");
            Assert.True(figure > 200 && background < 50, $"the matte has {figure} on the figure and {background} on the background");
        }
        var record = Assert.Single(job.Job.Attempts).Record!;
        Assert.Equal(run.Model.Files.Select(file => file.Sha256), record.Model!.Files);
        Assert.NotNull(result.Parameters?["size"]);
        Assert.Contains(progress, now => now is { Stage: Matting.Stage, Steps: > 0 });
    }

    /// <summary>A figure drawn plainly, a head and a body, standing in the middle of a light, plain background.</summary>
    private static Picture Figure(int width, int height)
    {
        var pixels = new byte[width * height * 3];
        var (centre, head, headRadius) = (width / 2.0, height * 0.3, Math.Min(width, height) * 0.1);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            double across = (x - centre) / (width * 0.18), down = (y - height * 0.62) / (height * 0.3);
            var inHead = (x - centre) * (x - centre) + (y - head) * (y - head) < headRadius * headRadius;
            (int, int, int) colour = inHead ? (225, 180, 150) : across * across + down * down < 1 ? (150, 40, 50) : (235, 235, 230);
            var at = (y * width + x) * 3;
            (pixels[at], pixels[at + 1], pixels[at + 2]) = ((byte)colour.Item1, (byte)colour.Item2, (byte)colour.Item3);
        }
        return new Picture(width, height, 3, pixels);
    }
}
