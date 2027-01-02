using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.Unirig;

/// <summary>
/// UniRig, which rigs a mesh: it makes a skeleton for it and weights its skin to the bones (DESIGN.md, "The first plugins";
/// CONTEXT.md, decision 77). It comes only as PyTorch research code, so its engine is a Python runtime in a folder of its own
/// (<see cref="PythonRuntime"/>): CPython, the packages UniRig needs, each pinned by its hash, and UniRig's source at a
/// commit. <c>mesh.rig</c> takes one mesh for each of a job's todos and hands back a GLB of it with its skeleton and weights,
/// its materials kept; a todo's input is only its seed. Each todo runs UniRig's steps (<see cref="RigSteps"/>), one Python
/// run each, on the GPU its build was chosen for; the model's files are its two checkpoints, which UniRig reads at every
/// step, so nothing stays on the GPU between jobs.
/// </summary>
public sealed class UnirigPlugin : IEngineCheckWithoutGpu
{
    public const string Rig = "mesh.rig";

    public const string Skeleton = "skeleton", Skin = "skin";

    /// <summary>Where a build keeps UniRig's source, beside its Python.</summary>
    public const string Source = "unirig";

    private const string PythonDownload = "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/";

    /// <summary>How many of a step's last lines say why it failed.</summary>
    private const int TailLines = 12;

    /// <summary>How many of the check's last lines say why it failed: a crash's stack, which Python prints, takes more.</summary>
    private const int CheckTailLines = 40;

    /// <summary>How long the check of the engine may take: the first import of PyTorch and Blender, uncompiled, is slow.</summary>
    private static readonly TimeSpan CheckTime = TimeSpan.FromMinutes(10);

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64);

    /// <summary>
    /// The check of the engine, a Python script the plugin carries: it loads what UniRig's steps load, as on a GPU, so that a
    /// package that is missing or doesn't load fails the peon's start rather than a job; its last line, after
    /// <see cref="FoundMark"/>, says PyTorch's version and CUDA's, and the GPUs it finds.
    /// </summary>
    private const string CheckScript = "check.py";

    private const string FoundMark = "taiverns-probe ";

    private readonly Func<PythonCall, Action<string>, CancellationToken, Task<int>> run;
    private DirectoryInfo? engine;
    private Gpu? gpu;
    private Logger log = (_, _) => { };
    private Loaded? loaded;

    public UnirigPlugin() => run = (call, line, cancellation) => PythonRuntime.RunAsync(call.Python, call.Arguments, call.Folder, call.Environment, line, cancellation);

    /// <summary>A plugin that runs its Python with <paramref name="run"/>, from <paramref name="engine"/> as it is, for <paramref name="gpu"/>: for tests.</summary>
    internal UnirigPlugin(Func<PythonCall, Action<string>, CancellationToken, Task<int>> run, DirectoryInfo? engine = null, Gpu? gpu = null)
    {
        this.run = run;
        this.engine = engine;
        this.gpu = gpu;
    }

    /// <summary>
    /// The release: UniRig's source at a commit, on python-build-standalone's CPython 3.11, with PyTorch 2.7 for CUDA 12.6 and
    /// UniRig's other packages, for Windows and Linux on x64 (<c>Packages/</c>, pinned by <c>scripts/python-packages.ts</c>).
    /// flash-attn, which UniRig's models need, is compiled for compute capability 8.0 (Ampere) and newer; PyTorch for CUDA 12.6
    /// has no code for 10.0 and later (Blackwell), so the cards it runs on are 8.x and 9.0. The release is the commit, shortened.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = MakeRelease();

    private static CudaNeeds Cuda => new(12, new Version(8, 0), [new Version(8, 0), new Version(9, 0)]);

    private static EngineRelease MakeRelease()
    {
        var (commit, source) = PythonRuntime.Source(Resource("unirig-source.json"), Source);
        EngineBuild Build(Platform platform, string python, string sha256, long size, string wheels) =>
            new("cuda12", "CUDA 12.6", platform, EngineBackend.Cuda, [new(new Uri(PythonDownload + python), sha256, size), .. source, .. PythonRuntime.Wheels(Resource(wheels))], Cuda, new PipInstall());
        return new("UniRig", commit[..7], commit,
        [
            Build(Windows, "cpython-3.11.18%2B20261215-x86_64-pc-windows-msvc-install_only_stripped.tar.gz", "6d08094757f2f7a0dc7bd6f64bdbd4cab2210c4ba203344cd496b1d506c0379e", 25_522_169, "windows-x64.json"),
            Build(Linux, "cpython-3.11.18%2B20261215-x86_64-unknown-linux-gnu-install_only_stripped.tar.gz", "5f30d27b1b62ad31d6a229d8da25a8d331fecde5ee64f8aef0ed53be0dadd0a3", 28_534_998, "linux-x64.json"),
        ]);
    }

    private static Stream Resource(string name) => typeof(UnirigPlugin).Assembly.GetManifestResourceStream($"Taiverns.Worker.Plugins.Unirig.{name}") ?? throw new InvalidOperationException($"The worker lacks UniRig's {name}.");

    /// <summary>UniRig's two checkpoints, as its repository on Hugging Face has them: the skeleton's of Articulation-XL, quantised at 256, and the skin's.</summary>
    internal static IReadOnlyList<FileRole> ModelRoles { get; } =
    [
        new(Skeleton, "Makes the skeleton: UniRig's skeleton model, trained on Articulation-XL.", true, ["skeleton/articulation-xl*.ckpt", "*skeleton*.ckpt"]),
        new(Skin, "Weights the skin to the bones: UniRig's skin model.", true, ["skin/articulation-xl*.ckpt", "*skin*.ckpt"]),
    ];

    /// <summary>The settings of a todo's input: the seed alone.</summary>
    internal static IReadOnlySet<string> InputSettings { get; } = new HashSet<string> { "seed" };

    public string Version => "0.1.0";

    public IReadOnlyList<string> Kinds => [Rig];

    public IReadOnlySet<string>? InputKeys(string kind) => kind == Rig ? InputSettings : null;

    public IReadOnlyList<FileRole> Roles => ModelRoles;

    public IReadOnlyList<SuggestedModel> Suggested { get; } =
    [
        new("unirig", "UniRig gives a 3D model a skeleton and skin weights, ready to animate. 6 GB.", "VAST-AI/UniRig", new Dictionary<string, string>
        {
            [Skeleton] = "skeleton/articulation-xl_quantization_256/model.ckpt",
            [Skin] = "skin/articulation-xl/model.ckpt",
        }),
    ];

    public EngineRelease Release => PinnedRelease;

    public bool CanRunOn(Machine machine) => machine.Gpus.Any(found => found.Backends.Contains("cuda"));

    public string WhyNotOn(Machine machine) => CanRunOn(machine) ? "" : "it needs an NVIDIA GPU: UniRig's code runs on CUDA alone";

    /// <summary>
    /// Checks that the folder holds a Python with UniRig and its packages, that they load, and that PyTorch finds the GPU. The
    /// check takes most of a minute, so a build that passed it on the GPU isn't checked again (<see cref="PassedCheck"/>).
    /// </summary>
    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log)
    {
        var found = gpu?.Uuid is null ? CheckOnGpu(folder, gpu) : CheckOnce(folder, gpu, log);
        engine = folder;
        this.gpu = gpu;
        this.log = log;
        return new LoadedEngine(null, $"PyTorch {found.Torch}", [.. found.Gpus.Select((name, index) => new EngineDevice($"cuda:{index}", name))]);
    }

    /// <summary>What the check found on <paramref name="gpu"/>, whose UUID is known: when it passed before, or now.</summary>
    private Found CheckOnce(DirectoryInfo folder, Gpu gpu, Logger log)
    {
        var passed = new PassedCheck(folder, CheckedOn(gpu));
        if (passed.Found() is { } before) return Found.Of(before);
        log($"{PluginNames.Of(this)}: checking {Release.Engine} on the {gpu.Name}, which takes about a minute.");
        var found = CheckOnGpu(folder, gpu);
        passed.Keep(found.Said);
        return found;
    }

    /// <summary>What a check that passed holds for: the check, what it loads, the GPU, and the newest CUDA its driver runs.</summary>
    private static IEnumerable<string> CheckedOn(Gpu gpu)
    {
        using var script = new StreamReader(Resource(CheckScript));
        return [script.ReadToEnd(), .. RigSteps.Modules, .. RigSteps.ModelTasks, $"{gpu.Uuid}", $"{gpu.Cuda}"];
    }

    private Found CheckOnGpu(DirectoryInfo folder, Gpu? gpu)
    {
        var found = Check(folder, gpu);
        return found.Gpus.Count > 0 ? found : throw new EngineException($"PyTorch, built for CUDA {found.Cuda}, finds no GPU{(gpu is null ? "" : $" in the {gpu.Name}")}: its driver may be too old.");
    }

    /// <summary>Checks that the folder holds a Python with UniRig and its packages, and that they load as they would on a GPU.</summary>
    public void CheckWithoutGpu(DirectoryInfo folder) => Check(folder, null);

    /// <summary>
    /// Runs the check of the engine (<see cref="CheckScript"/>) on <paramref name="gpu"/>, in a folder made as a job's is, with
    /// no checkpoints: the models are made without their weights. Says what PyTorch found.
    /// </summary>
    private Found Check(DirectoryInfo folder, Gpu? gpu)
    {
        var python = PythonRuntime.Executable(folder);
        var source = new DirectoryInfo(Path.Combine(folder.FullName, Source));
        var program = Path.Combine(source.FullName, "run.py");
        if (!File.Exists(python) || !File.Exists(program)) throw new EngineException($"{folder.FullName} has no Python with UniRig's source beside it: it isn't a build of {Release.Engine}.");
        var home = Directory.CreateTempSubdirectory("taiverns-unirig-");
        var said = new Tail(CheckTailLines);
        string? found = null;
        try
        {
            FileInfo NoCheckpoint(string role) => new(Path.Combine(home.FullName, $"{role}.ckpt"));
            var runFolder = RigRunFolder.Make(source, new DirectoryInfo(Path.Combine(home.FullName, "run")), NoCheckpoint(Skeleton), NoCheckpoint(Skin));
            // In the folder the steps run in, which Python looks in first for modules, as it does for theirs: the home holds
            // folders named as packages are (matplotlib's settings), which Python would take for those packages.
            var script = Path.Combine(runFolder.Folder.FullName, CheckScript);
            using (var carried = Resource(CheckScript))
            using (var file = File.Create(script))
                carried.CopyTo(file);
            using var timeout = new CancellationTokenSource(CheckTime);
            var exitCode = run(new PythonCall(python, [script, program, string.Join(',', RigSteps.Modules), .. RigSteps.ModelTasks], runFolder.Folder.FullName, Environment(folder, home, gpu)), line =>
            {
                if (line.StartsWith(FoundMark, StringComparison.Ordinal)) found = line[FoundMark.Length..];
                else said.Add(line);
            }, timeout.Token).GetAwaiter().GetResult();
            if (exitCode != 0 || found is null) throw new EngineException($"UniRig's packages didn't load (exit code {ChildProcesses.ExitCode(exitCode)}): {said}");
        }
        catch (OperationCanceledException) { throw new EngineException($"UniRig's packages didn't load within {CheckTime.TotalMinutes} minutes."); }
        finally { home.Delete(recursive: true); }

        return Found.Of(found);
    }

    public Task LoadAsync(ModelFiles model, CancellationToken cancellation)
    {
        Unload();
        FileRoles.Of(model, Roles, "UniRig");
        var folder = engine ?? throw new PluginException($"{Release.Engine} isn't ready: the plugin checks its engine before it takes jobs.");
        var workspace = model.Workspace ?? new DirectoryInfo(Path.Combine(Path.GetTempPath(), "taiverns", PluginNames.Of(this)));
        FileInfo Of(string role) => model.Files.Single(file => file.Role == role).Path;
        var runFolder = RigRunFolder.Make(new DirectoryInfo(Path.Combine(folder.FullName, Source)), new DirectoryInfo(Path.Combine(workspace.FullName, "run")), Of(Skeleton), Of(Skin));
        loaded = new Loaded(model, runFolder, Directory.CreateDirectory(Path.Combine(workspace.FullName, "home")));
        log($"{PluginNames.Of(this)}: {model.Id} is ready.");
        return Task.CompletedTask;
    }

    public Task<JobResult> RunAsync(Job job, IJobContext context)
    {
        if (loaded is not { } model || job.Model is null) throw new PluginException($"{job.Kind} needs a model, loaded first.", "noModel");
        return job.RunEachAsync(context, (todo, own) => RunAsync(model, job, todo, own));
    }

    /// <summary>Rigs a todo's mesh, one step after another, each step's run of Python reading what the one before made.</summary>
    private async Task<TodoResult> RunAsync(Loaded model, Job job, Todo todo, IJobContext context)
    {
        var folder = engine ?? throw new PluginException($"{Release.Engine} isn't ready: the plugin checks its engine before it takes jobs.");
        var given = Fields.Of(todo.Input, "the todo's input", InputSettings);
        Fields.Of(job.Model!.Defaults, "the model's defaults", new HashSet<string>());
        var seed = Fields.Whole(given, "seed", "the todo's input", 0, int.MaxValue) ?? Random.Shared.NextInt64(1, int.MaxValue);
        var mesh = Mesh(job.Kind, todo, context.WorkDirectory);
        var cancellation = context.Cancellation;
        var environment = Environment(folder, model.Home, gpu);
        var steps = RigSteps.Of(new DirectoryInfo(Path.Combine(folder.FullName, Source)), mesh, context.WorkDirectory, seed);
        var stages = new StageClock();
        foreach (var (step, number) in steps.Select((step, index) => (step, index + 1)))
        {
            cancellation.ThrowIfCancellationRequested();
            stages.Begin(step.Stage);
            context.Report(new Progress(step.Stage, Message: $"step {number} of {steps.Count}"));
            var said = new Tail(TailLines);
            var exitCode = await run(new PythonCall(PythonRuntime.Executable(folder), step.Arguments, model.Run.Folder.FullName, environment), line =>
            {
                log("UniRig: " + line);
                said.Add(line);
            }, cancellation);
            step.Output.Refresh();
            if (exitCode != 0 || !step.Output.Exists) throw Failure(step, number, exitCode, said.Lines, job.Attempt);
        }
        stages.End();

        var rigged = steps[^1].Output;
        var glb = await File.ReadAllBytesAsync(rigged.FullName, cancellation);
        MeshCounts counts;
        int bones;
        try { (counts, bones) = (Glb.Count(glb), Glb.Bones(glb)); }
        catch (InvalidDataException error) { throw new PluginException($"UniRig made what isn't a mesh: {error.Message}", "generationFailed"); }
        if (bones == 0) throw new PluginException("UniRig made a mesh without a skeleton.", "generationFailed");
        var output = new JsonObject
        {
            ["bones"] = bones,
            ["triangles"] = counts.Triangles,
            ["vertices"] = counts.Vertices,
            ["stages"] = new JsonArray([.. stages.Timed.Select(timed => (JsonNode)new JsonObject { ["stage"] = timed.Stage, ["seconds"] = Math.Round(timed.Seconds, 2) })]),
        };
        return new TodoResult(output, [rigged], seed, new JsonObject { ["seed"] = seed });
    }

    public void Unload()
    {
        loaded?.Run.Dispose();
        loaded = null;
    }

    /// <summary>The todo's mesh, copied into its work folder under the extension UniRig reads it by: the todo's one file, in a format UniRig reads.</summary>
    private static FileInfo Mesh(string kind, Todo todo, DirectoryInfo work)
    {
        if (todo.Files is not [var file]) throw Fields.Invalid($"{kind} takes one mesh, as the todo's only file; it has {todo.Files.Count}.");
        var extension = MeshFormats.Extension(file) ?? throw Fields.Invalid("The todo's file isn't a mesh UniRig reads: GLB, FBX or OBJ.");
        return file.CopyTo(Path.Combine(work.FullName, $"mesh.{extension}"), overwrite: true);
    }

    /// <summary>
    /// A failed step as the todo's failure. Running out of memory, on the GPU or in RAM, may not happen on a peon with more, so
    /// another may try. A Python that crashed may have met a fault of the machine's, so the job is tried again once; crashing
    /// twice, it fails (CONTEXT.md, decision 7). A first step that reads nothing was given what isn't a mesh it can read; any
    /// other failure of UniRig's would fail everywhere.
    /// </summary>
    internal static PluginException Failure(RigStep step, int number, int exitCode, IReadOnlyList<string> tail, int attempt)
    {
        var said = string.Join(" | ", tail.Select(line => line.Trim()).Where(line => line.Length > 0).TakeLast(6));
        var detail = said.Length > 0 ? $" Its last lines: {said}" : "";
        var what = exitCode == 0 ? $"UniRig made nothing {step.Stage}." : $"UniRig failed {step.Stage} (exit code {ChildProcesses.ExitCode(exitCode)}).";
        if (OutOfMemory.Says(string.Join("\n", tail))) return new PluginException($"{what} (not enough free GPU memory or RAM for this mesh on this peon){detail}", "outOfMemory", retryable: true);
        if (exitCode == 0 && number == 1) return Fields.Invalid($"UniRig couldn't read the mesh.{detail}");
        if (ChildProcesses.Crashed(exitCode)) return new PluginException(what + detail, "engineCrashed", retryable: attempt < 2);
        return new PluginException(what + detail, "generationFailed");
    }

    /// <summary>
    /// The variables UniRig's Python runs with: the runtime's (<see cref="PythonRuntime.Environment"/>), with what it keeps in
    /// <paramref name="home"/>; UniRig's source where Python finds its modules; and the GPU, by its UUID, where it is known.
    /// </summary>
    private static Dictionary<string, string> Environment(DirectoryInfo engine, DirectoryInfo home, Gpu? gpu)
    {
        var environment = new Dictionary<string, string>(PythonRuntime.Environment(home)) { ["PYTHONPATH"] = Path.Combine(engine.FullName, Source) };
        if (gpu?.Uuid is { } uuid) environment["CUDA_VISIBLE_DEVICES"] = uuid;
        return environment;
    }

    /// <summary>What the check of the engine found: PyTorch's version, the CUDA it was built for, and the GPUs it finds; and as the check said it, in JSON.</summary>
    private sealed record Found(string Torch, string? Cuda, IReadOnlyList<string> Gpus, string Said)
    {
        public static Found Of(string said)
        {
            var probe = JsonNode.Parse(said)!;
            return new Found(probe["torch"]!.GetValue<string>(), probe["cuda"]?.GetValue<string>(), [.. probe["gpus"]!.AsArray().Select(name => name!.GetValue<string>())], said);
        }
    }

    /// <summary>The model loaded: its files, the folder UniRig runs in, and the folder of what UniRig's Python keeps.</summary>
    private sealed record Loaded(ModelFiles Model, RigRunFolder Run, DirectoryInfo Home);
}

/// <summary>One run of a Python: the program, its arguments, the folder it runs in, and its variables over the peon's own.</summary>
internal sealed record PythonCall(string Python, IReadOnlyList<string> Arguments, string Folder, IReadOnlyDictionary<string, string> Environment);
