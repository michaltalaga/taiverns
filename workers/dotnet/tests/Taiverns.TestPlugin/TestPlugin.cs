using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker;

namespace Taiverns.Testing;

/// <summary>
/// The test plugin (DESIGN.md, plan, step 1a): it needs no GPU and no model. It runs each of a <c>test.echo</c> job's
/// todos in turn: a todo's output is its input, with the sha256 of each of its input files, and each of its input files
/// comes back as an output file. A todo's input may ask for:
/// <list type="bullet">
/// <item><c>steps</c> (default 3), each reported as progress, <c>stepMs</c> apart (default 0);</item>
/// <item><c>stages</c>, the stages to report the steps in, one after another (default one, <see cref="DefaultStage"/>);</item>
/// <item><c>seed</c>, kept as the todo's seed;</item>
/// <item><c>windDownMs</c>, how long it takes to stop once the job is cancelled mid-step (default 0), as a plugin that
/// finishes its step first;</item>
/// <item><c>fail</c>: <c>{ "message", "code", "retryable" }</c>, to fail after the steps: the todo alone, or, when
/// retryable, the whole attempt.</item>
/// </list>
/// It counts what it ran, so that tests can check one job at a time.
/// </summary>
public sealed class TestPlugin : IPlugin
{
    public const string Kind = "test.echo";

    /// <summary>The stage it reports its steps in, unless the input names others.</summary>
    public const string DefaultStage = "echo";

    /// <summary>The version it declares, unless a test gives another.</summary>
    public const string DefaultVersion = "1.2.0";

    private readonly Lock counting = new();
    private int running;

    public string Version { get; init; } = DefaultVersion;

    public IReadOnlyList<string> Kinds { get; } = [Kind];

    /// <summary>Why it is unsafe, where a test has it be; safe unless told.</summary>
    public string? Unsafe { get; init; }

    /// <summary>Any file will do for a model of its own, which it only reads back.</summary>
    public IReadOnlyList<FileRole> Roles { get; init; } = [new("weights", "Any file: the test plugin only reads it back.", Required: false, Patterns: ["*"])];

    /// <summary>The most jobs it ran at once.</summary>
    public int MostAtOnce { get; private set; }

    /// <summary>How many jobs it is running now.</summary>
    public int Running
    {
        get { lock (counting) return running; }
    }

    /// <summary>The jobs it started, by id, in order.</summary>
    public List<string> Started { get; } = [];

    /// <summary>The todos it ran, in order, each as its job's id and its number.</summary>
    public List<(string Job, int Todo)> Ran { get; } = [];

    /// <summary>The models it loaded, by id ("name@version"), in order, and how many times it unloaded one.</summary>
    public List<string> Loaded { get; } = [];

    /// <summary>The files of the models it loaded, as it found them on disk: each one's role and the sha256 of its bytes.</summary>
    public List<(string Role, string Sha256)> LoadedFiles { get; } = [];

    /// <summary>The files of the models it loaded, each one's role and its path in the version's folder, or null where the version had none.</summary>
    public List<(string Role, string? Path)> LoadedNames { get; } = [];

    public int Unloads { get; private set; }

    public bool CanRunOn(Machine machine) => true;

    public async Task LoadAsync(ModelFiles model, CancellationToken cancellation)
    {
        var files = new List<(string, string)>();
        foreach (var file in model.Files)
        {
            using var stream = file.Path.OpenRead();
            files.Add((file.Role, Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellation))));
        }
        lock (counting)
        {
            Loaded.Add(model.Id);
            LoadedFiles.AddRange(files);
            LoadedNames.AddRange(model.Files.Select(file => (file.Role, model.Folder is { } folder ? System.IO.Path.GetRelativePath(folder.FullName, file.Path.FullName).Replace('\\', '/') : null)));
        }
    }

    public void Unload()
    {
        lock (counting) Unloads++;
    }

    public async Task<Worker.JobResult> RunAsync(Worker.Job job, IJobContext context)
    {
        lock (counting)
        {
            Started.Add(job.Id);
            running++;
            MostAtOnce = Math.Max(MostAtOnce, running);
        }
        try
        {
            return await job.RunEachAsync(context, (todo, own) => EchoAsync(job, todo, own));
        }
        finally
        {
            lock (counting) running--;
        }
    }

    private async Task<Worker.TodoResult> EchoAsync(Worker.Job job, Worker.Todo todo, IJobContext context)
    {
        lock (counting) Ran.Add((job.Id, todo.Number));
        var input = todo.Input as JsonObject;
        var steps = input?["steps"]?.Deserialize<int>() ?? 3;
        var stepMs = input?["stepMs"]?.Deserialize<int>() ?? 0;
        var stages = input?["stages"]?.Deserialize<string[]>() ?? [DefaultStage];
        var windDownMs = input?["windDownMs"]?.Deserialize<int>() ?? 0;
        foreach (var stage in stages)
            for (var step = 1; step <= steps; step++)
            {
                try { await Task.Delay(stepMs, context.Cancellation); }
                catch (OperationCanceledException) when (windDownMs > 0)
                {
                    await Task.Delay(windDownMs);
                    throw;
                }
                context.Report(new Progress(stage, step, steps, $"step {step} of {steps}"));
            }
        if (input?["fail"] is JsonObject fail) throw new PluginException(fail["message"]?.Deserialize<string>() ?? "asked to fail", fail["code"]?.Deserialize<string>(), fail["retryable"]?.Deserialize<bool>() ?? false);

        var outputs = new List<FileInfo>();
        var hashes = new JsonArray();
        foreach (var file in todo.Files)
        {
            var copy = file.CopyTo(Path.Combine(context.WorkDirectory.FullName, $"echo-{outputs.Count}"));
            outputs.Add(copy);
            hashes.Add(file.Name);
        }
        var output = new JsonObject { ["input"] = todo.Input?.DeepClone(), ["files"] = hashes, ["model"] = job.Model?.Id };
        return new Worker.TodoResult(output, outputs, input?["seed"]?.Deserialize<long>(), new JsonObject { ["steps"] = steps, ["stepMs"] = stepMs });
    }
}
