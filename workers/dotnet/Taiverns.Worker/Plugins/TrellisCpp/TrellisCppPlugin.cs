using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.TrellisCpp;

/// <summary>
/// trellis.cpp, a port of TRELLIS.2 to ggml, making a textured mesh of one picture (DESIGN.md, "The first plugins").
/// Unlike stable-diffusion-cpp, it runs beside the peon, not in its process: trellis.cpp has no library to call, but a server
/// of its own, trellis-server, which the plugin starts on this machine's loopback, tied to the peon (CONTEXT.md, decision 53).
/// <list type="bullet">
/// <item><c>mesh.generate</c> takes one picture for each of a job's todos, the subject cut out with transparency, and hands
/// back a GLB for each, one after another: the mesh with its UVs and PBR textures in WebP. A todo's input is
/// <see cref="MeshRequest"/>; its output, the mesh's triangles and vertices and the time each stage took.</item>
/// <item>Loading a model makes the folder the server reads it from (<see cref="ModelFolder"/>). The server starts with the
/// model's first job, and stays up for the next ones while the model is loaded; it reads the weights at every mesh, so
/// it holds no GPU memory in between. Unloading the model ends it.</item>
/// <item>Progress is the server's stages. A job's cancellation ends the server, which can't be told to stop a mesh; the
/// next job starts it again, as it does after a crash.</item>
/// </list>
/// </summary>
public sealed class TrellisCppPlugin : IEnginePlugin
{
    public const string Generate = "mesh.generate";

    public const string ShapeFlow1024 = "shape_flow_1024", BiRefNet = "birefnet";

    private const string Download = "https://github.com/pwilkin/trellis.cpp/releases/download/v0.8.1/";

    /// <summary>
    /// The release, as published on GitHub, with the sha256 GitHub gives its file. Its build for Windows and CUDA 13 carries
    /// NVIDIA's runtime; the release's other builds are left for when the plugin runs beyond Windows.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = new("trellis.cpp", "v0.8.1", "c0bed38",
    [
        new("cuda", "CUDA 13", new Platform(EngineOs.Windows, Architecture.X64), EngineBackend.Cuda, [new EngineArchive(new Uri(Download + "trellis-cuda-windows-x64.zip"), "d2ea7b57174d3bff438064faf0b5fbcc55c29c31e6bba5f41030936fa366ed48", 715_040_905)]),
    ]);

    /// <summary>
    /// The files of a TRELLIS.2 model, each named after the file trellis-server reads it as, narrow patterns first. A model
    /// at 512 needs the first seven; 1024 and 1536 need the 1024 shape flow too, and the server's own removal of the
    /// background needs BiRefNet. The 1024 texture flow is used at 1024 only where the 512 one is missing.
    /// </summary>
    internal static IReadOnlyList<FileRole> ModelRoles { get; } =
    [
        new("ss_flow", "Finds where the object is: the sparse structure's flow model.", true, ["*ss_flow*.gguf"]),
        new("ss_dec", "Turns the sparse structure's flow into voxels: its decoder.", true, ["*ss_dec*.gguf"]),
        new("shape_flow_512", "Makes the shape at 512: the shape's flow model.", true, ["*shape_flow_512*.gguf"]),
        new(ShapeFlow1024, "Makes the shape at 1024 and 1536, from the one at 512.", false, ["*shape_flow_1024*.gguf"]),
        new("shape_dec", "Turns the shape into a mesh: its decoder.", true, ["*shape_dec*.gguf"]),
        new("tex_flow_512", "Makes the textures: the texture's flow model, at 512.", true, ["*tex_flow_512*.gguf"]),
        new("tex_flow_1024", "Makes the textures of a mesh at 1024, where the one at 512 is missing.", false, ["*tex_flow_1024*.gguf"]),
        new("tex_dec", "Turns the textures into PBR maps: their decoder.", true, ["*tex_dec*.gguf"]),
        new("dinov3", "Reads the picture: DINOv3, the image encoder.", true, ["*dinov3*.gguf"]),
        new(BiRefNet, "Cuts the subject out of its background, when a job asks for it: BiRefNet.", false, ["*birefnet*.gguf"]),
    ];

    private readonly Func<ServerStart, Action<string>, CancellationToken, Task<IMeshServer>> startServer;
    private DirectoryInfo? engine;
    private Action<string> log = _ => { };
    private Loaded? loaded;
    private IMeshServer? server;

    public TrellisCppPlugin() => startServer = TrellisServer.StartAsync;

    /// <summary>A plugin that starts its servers with <paramref name="startServer"/>, from <paramref name="engine"/> as it is: for tests.</summary>
    internal TrellisCppPlugin(Func<ServerStart, Action<string>, CancellationToken, Task<IMeshServer>> startServer, DirectoryInfo engine, Action<string>? log = null)
    {
        this.startServer = startServer;
        this.engine = engine;
        this.log = log ?? (_ => { });
    }

    public string Version => "0.1.0";

    public IReadOnlyList<string> Kinds => [Generate];

    public IReadOnlyList<FileRole> Roles => ModelRoles;

    public EngineRelease Release => PinnedRelease;

    public bool CanRunOn(Machine machine) => WhyNot(machine, OperatingSystem.IsWindows()) is null;

    public string WhyNotOn(Machine machine) => WhyNot(machine, OperatingSystem.IsWindows()) ?? "";

    /// <summary>Why the plugin can't run on a machine, on Windows or another system; null where it can.</summary>
    internal static string? WhyNot(Machine machine, bool windows) =>
        !windows ? "it runs on Windows only: its engine's server is tied to the peon by a Windows job object, and trellis.cpp's build for it is Windows'"
        : !machine.Gpus.Any(gpu => gpu.Backends.Contains("cuda")) ? "it needs an NVIDIA GPU, through CUDA: trellis.cpp's build for Windows is CUDA's"
        : null;

    /// <summary>Checks that the folder holds trellis-server and that it starts: its DLLs, NVIDIA's runtime among them, load.</summary>
    public LoadedEngine LoadEngine(DirectoryInfo folder, Action<string> log)
    {
        if (!OperatingSystem.IsWindows()) throw new EngineException("trellis-cpp runs on Windows only.");
        var executable = Path.Combine(folder.FullName, TrellisServer.Executable);
        if (!File.Exists(executable)) throw new EngineException($"{folder.FullName} has no {TrellisServer.Executable}: it isn't a build of trellis.cpp.");
        var said = new List<string>();
        using (var process = ChildProcesses.Start(executable, ["--help"], folder.FullName, new Dictionary<string, string>(), line => { lock (said) said.Add(line); }))
        {
            if (!process.WaitForExit(30_000))
            {
                ChildProcesses.Stop(process);
                throw new EngineException($"{TrellisServer.Executable} didn't answer --help within 30 seconds.");
            }
            process.WaitForExit();
            if (process.ExitCode != 0) throw new EngineException($"{TrellisServer.Executable} didn't start (exit code {ChildProcesses.ExitCode(process.ExitCode)}){(said.Count > 0 ? $": {string.Join(" ", said.Take(3))}" : ".")}");
        }
        engine = folder;
        this.log = log;
        return new LoadedEngine(null, null, []);
    }

    public Task LoadAsync(ModelFiles model, CancellationToken cancellation)
    {
        Unload();
        var roles = RolesOf(model);
        if (engine is null) throw new PluginException("trellis.cpp isn't ready: the plugin checks its engine before it takes jobs.");
        var workspace = model.Workspace ?? new DirectoryInfo(Path.Combine(Path.GetTempPath(), "taiverns", "trellis-cpp"));
        workspace.Create();
        var folder = ModelFolder.Make(model, workspace, [.. ModelRoles.Select(role => role.Role)]);
        loaded = new Loaded(model, roles, folder);
        log($"trellis-cpp: {model.Id} is ready{(folder.InPlace ? $", read from its own folder {folder.Models.FullName}" : "")}; trellis-server starts with its first job.");
        return Task.CompletedTask;
    }

    public Task<JobResult> RunAsync(Job job, IJobContext context)
    {
        if (loaded is not { } model || job.Model is null) throw new PluginException($"{job.Kind} needs a model, loaded first.", "noModel");
        return job.RunEachAsync(context, (todo, own) => RunAsync(model, job, todo, own));
    }

    /// <summary>Makes a todo's mesh.</summary>
    private async Task<TodoResult> RunAsync(Loaded model, Job job, Todo todo, IJobContext context)
    {
        var request = MeshRequest.Parse(todo.Input, job.Model!.Defaults, model.Roles);
        var picture = MeshRequest.Picture(job.Kind, todo);
        var seed = request.Seed ?? Random.Shared.NextInt64(1, int.MaxValue);
        var cancellation = context.Cancellation;
        cancellation.ThrowIfCancellationRequested();

        var stages = new StageClock();
        var running = await ServerAsync(model, job, context, stages);
        byte[] glb;
        try
        {
            using (cancellation.Register(EndServer))
            {
                (string Stage, string Place)? current = null;
                glb = await running.MakeAsync(new MeshAsk(picture, seed, request.Resolution, request.RemoveBackground), line =>
                {
                    if (TrellisServer.Stage(line) is { } stage)
                    {
                        stages.Begin(stage.Stage);
                        current = (stage.Stage, $"stage {stage.Number} of {stage.Of}");
                        context.Report(new Progress(current.Value.Stage, Message: current.Value.Place));
                    }
                    else if (TrellisServer.FlowStep(line) is { } flow && current is { } within)
                        context.Report(new Progress(within.Stage, flow.Step, flow.Steps, within.Place));
                }, cancellation);
            }
        }
        catch (Exception error) when (cancellation.IsCancellationRequested)
        {
            EndServer();
            throw new OperationCanceledException("The job was stopped, and trellis-server with it: it can't be told to stop a mesh.", error, cancellation);
        }
        catch (MeshServerException error)
        {
            if (!running.Running) EndServer();
            throw Failure(error, job.Attempt);
        }
        stages.End();

        MeshCounts counts;
        try { counts = Glb.Count(glb); }
        catch (InvalidDataException error) { throw new PluginException($"trellis-server answered with what isn't a mesh: {error.Message}", "generationFailed"); }
        var file = new FileInfo(Path.Combine(context.WorkDirectory.FullName, "mesh.glb"));
        await File.WriteAllBytesAsync(file.FullName, glb, cancellation);
        var output = new JsonObject
        {
            ["triangles"] = counts.Triangles,
            ["vertices"] = counts.Vertices,
            ["stages"] = new JsonArray([.. stages.Timed.Select(timed => (JsonNode)new JsonObject { ["stage"] = timed.Stage, ["seconds"] = Math.Round(timed.Seconds, 2) })]),
        };
        return new TodoResult(output, [file], seed, request.Parameters(seed));
    }

    public void Unload()
    {
        EndServer();
        loaded?.Folder.Dispose();
        loaded = null;
    }

    /// <summary>The roles of the model's files; a file of a role the plugin doesn't know, or a model without a file the server needs, can't load.</summary>
    internal static IReadOnlySet<string> RolesOf(ModelFiles model)
    {
        var known = ModelRoles.Select(role => role.Role).ToHashSet();
        if (model.Files.FirstOrDefault(file => !known.Contains(file.Role)) is { } unknown) throw new PluginException($"{model.Id} has a file of the role {unknown.Role}, which the plugin doesn't know: {string.Join(", ", known)}.", "unknownRole");
        var roles = model.Files.Select(file => file.Role).ToHashSet();
        if (roles.Count != model.Files.Count) throw new PluginException($"{model.Id} has two files of one role: the server reads one of each.", "unknownRole");
        var missing = ModelRoles.Where(role => role.Required && !roles.Contains(role.Role)).Select(role => role.Role).ToList();
        if (missing.Count > 0) throw new PluginException($"{model.Id} lacks files trellis-server needs: {string.Join(", ", missing)}.", "missingRole");
        return roles;
    }

    /// <summary>
    /// A failed mesh as the job's failure. Running out of memory, on the GPU or in RAM, may not happen on a peon with more,
    /// so another may try. A server that crashed for another reason may have met a fault of the machine's, so the job is
    /// tried again once; crashing twice, it fails (CONTEXT.md, decision 7). What the server refused would fail everywhere.
    /// </summary>
    internal static PluginException Failure(MeshServerException error, int attempt)
    {
        var said = string.Join(" | ", error.Tail.TakeLast(6).Select(line => line.Trim()));
        var detail = said.Length > 0 ? $" Its last lines: {said}" : "";
        if (OutOfMemory.Says(error.Message) || OutOfMemory.Says(string.Join("\n", error.Tail))) return new PluginException($"{error.Message} (not enough free GPU memory or RAM for this mesh on this peon){detail}", "outOfMemory", retryable: true);
        if (error.Status is >= 400 and < 500) return Fields.Invalid(error.Message);
        if (error.Status is not null) return new PluginException(error.Message + detail, "generationFailed");
        if (error.Ended) return new PluginException(error.Message + detail, "engineCrashed", retryable: attempt < 2);
        return new PluginException(error.Message + detail, "engineFailed", retryable: true);
    }

    /// <summary>The running server, started for this job where none runs: once the model's first, and again after a crash or a cancelled job.</summary>
    private async Task<IMeshServer> ServerAsync(Loaded model, Job job, IJobContext context, StageClock stages)
    {
        var engineFolder = engine ?? throw new PluginException("trellis.cpp isn't ready: the plugin checks its engine before it takes jobs.");
        if (server is { Running: true } running) return running;
        EndServer();
        const string starting = "starting trellis-server";
        stages.Begin(starting);
        context.Report(new Progress(starting));
        try
        {
            server = await startServer(new ServerStart(engineFolder, model.Folder.Models, model.Folder.Temp), log, context.Cancellation);
        }
        catch (MeshServerException error)
        {
            throw Failure(error, job.Attempt);
        }
        return server;
    }

    private void EndServer()
    {
        var ending = Interlocked.Exchange(ref server, null);
        ending?.Dispose();
    }

    /// <summary>The model loaded: its files, their roles, and the folder the server reads them from.</summary>
    private sealed record Loaded(ModelFiles Model, IReadOnlySet<string> Roles, ModelFolder Folder);

    /// <summary>The time each stage of a mesh took, from the line that begins it to the one that begins the next, or the end.</summary>
    private sealed class StageClock
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly List<(string Stage, double Seconds)> timed = [];
        private (string Stage, TimeSpan From)? current;

        public IReadOnlyList<(string Stage, double Seconds)> Timed => timed;

        public void Begin(string stage)
        {
            lock (timed)
            {
                End();
                current = (stage, clock.Elapsed);
            }
        }

        public void End()
        {
            lock (timed)
            {
                if (current is { } stage) timed.Add((stage.Stage, (clock.Elapsed - stage.From).TotalSeconds));
                current = null;
            }
        }
    }
}

/// <summary>What engines say when memory runs out, on the GPU or in RAM: CUDA's, ggml's, the C++ library's and Windows'.</summary>
internal static class OutOfMemory
{
    private static readonly string[] Signs =
    [
        "out of memory", "outofmemory", "out_of_memory", "cudaerrormemoryallocation", "erroroutofdevicememory", "error_out_of_device_memory", "out_of_host_memory",
        "failed to allocate", "bad_alloc", "e_outofmemory", "0x8007000e", "alloc_failed", "not enough memory", "insufficient memory", "allocation failed", "unable to allocate",
        "cudamalloc failed", "exceeds the memory", "out of ram",
    ];

    public static bool Says(string? text) => text is not null && Signs.Any(sign => text.Contains(sign, StringComparison.OrdinalIgnoreCase));
}
