using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.TrellisCpp;

/// <summary>
/// A plugin of the trellis.cpp family: engines that make a textured mesh through a server of their own, trellis-server,
/// which runs beside the peon, not in its process: they have no library to call (CONTEXT.md, decision 53). The plugin starts
/// the server on this machine's loopback, tied to the peon. Each plugin of the family brings its engine's release, the files
/// of its models and what its server is asked for a todo (<see cref="Ask"/>); the rest is shared here.
/// <list type="bullet">
/// <item>Its kind hands back a GLB for each of a job's todos, one after another: the mesh with its UVs and PBR
/// textures. A todo's output is the mesh's triangles and vertices and the time each stage took.</item>
/// <item>Loading a model makes the folder the server reads it from (<see cref="ModelFolder"/>). The server starts with the
/// model's first job, and stays up for the next ones while the model is loaded; it reads the weights at every mesh, so
/// it holds no GPU memory in between. Unloading the model ends it.</item>
/// <item>Progress is the server's stages. A job's cancellation ends the server, which can't be told to stop a mesh; the
/// next job starts it again, as it does after a crash.</item>
/// </list>
/// </summary>
public abstract class MeshServerPlugin : IEnginePlugin
{
    private readonly Func<ServerStart, Logger, CancellationToken, Task<IMeshServer>> startServer;
    private DirectoryInfo? engine;
    private Gpu? gpu;
    private Logger log = (_, _) => { };
    private readonly KeptServer<IMeshServer> server = new(TrellisServer.Program, "mesh");
    private Loaded? loaded;

    protected MeshServerPlugin() => startServer = TrellisServer.StartAsync;

    /// <summary>A plugin that starts its servers with <paramref name="startServer"/>, from <paramref name="engine"/> as it is, for <paramref name="gpu"/>: for tests.</summary>
    private protected MeshServerPlugin(Func<ServerStart, Logger, CancellationToken, Task<IMeshServer>> startServer, DirectoryInfo engine, Logger? log = null, Gpu? gpu = null)
    {
        this.startServer = startServer;
        this.engine = engine;
        this.gpu = gpu;
        this.log = log ?? ((_, _) => { });
    }

    public abstract string Version { get; }

    public IReadOnlyList<string> Kinds => [Kind];

    public IReadOnlySet<string>? InputKeys(string kind) => kind == Kind ? MeshInputKeys : null;

    public abstract IReadOnlyList<FileRole> Roles { get; }

    public abstract IReadOnlyList<SuggestedModel> Suggested { get; }

    public abstract EngineRelease Release { get; }

    /// <summary>The one kind the plugin runs, whose todos each make a mesh.</summary>
    private protected abstract string Kind { get; }

    /// <summary>The settings a todo's input may give.</summary>
    private protected abstract IReadOnlySet<string> MeshInputKeys { get; }

    /// <summary>What the server is asked for a todo, with the seed it is made with and what the record keeps to make it again.</summary>
    private protected abstract MeshTodo Ask(Job job, Todo todo, IReadOnlySet<string> roles);

    public bool CanRunOn(Machine machine) => WhyNot(machine) is null;

    public string WhyNotOn(Machine machine) => WhyNot(machine) ?? "";

    /// <summary>
    /// Why the plugin can't run on a machine; null where it can. trellis-server runs its models on a GPU alone, as the plugin
    /// starts it (--require-gpu), through CUDA, Vulkan or ROCm; and an AMD GPU that ROCm runs is found through Vulkan too.
    /// Which build runs on the GPU found is the engine's choice (<see cref="EngineChooser"/>), which says why where none does.
    /// </summary>
    internal static string? WhyNot(Machine machine) => machine.Gpus.Any(gpu => gpu.Backends.Contains("cuda") || gpu.Backends.Contains("vulkan")) ? null
        : "it needs a GPU, found through CUDA or Vulkan: its engine runs its models on a GPU, the CPU being far too slow for them";

    /// <summary>Checks that the folder holds trellis-server and that it starts: its libraries, the GPU's runtime among them, load.</summary>
    public LoadedEngine LoadEngine(DirectoryInfo folder, Gpu? gpu, Logger log)
    {
        EngineServer.Prove(Release.Engine, TrellisServer.Program, folder, ["--help"]);
        engine = folder;
        this.gpu = gpu;
        this.log = log;
        return new LoadedEngine(null, null, []);
    }

    public Task LoadAsync(ModelFiles model, CancellationToken cancellation)
    {
        Unload();
        var roles = RolesOf(model, Roles);
        if (engine is null) throw new PluginException($"{Release.Engine} isn't ready: the plugin checks its engine before it takes jobs.");
        var name = PluginNames.Of(this);
        var workspace = model.Workspace ?? new DirectoryInfo(Path.Combine(Path.GetTempPath(), "taiverns", name));
        workspace.Create();
        var folder = ModelFolder.Make(model, workspace, Roles.ToDictionary(role => role.Role, role => TrellisServer.FileOf(role.Role)), TrellisServer.Program);
        loaded = new Loaded(model, roles, folder);
        log($"{name}: {model.Id} is ready{(folder.InPlace ? $", read from its own folder {folder.Models.FullName}" : "")}; trellis-server starts with its first job.");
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
        var ask = Ask(job, todo, model.Roles);
        var cancellation = context.Cancellation;
        var stages = new StageClock();
        var glb = await server.UseAsync(() => StartAsync(model, context, stages), running =>
        {
            (string Stage, string Place)? current = null;
            return running.MakeAsync(ask.Ask, line =>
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
        }, job.Attempt, cancellation);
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
        return new TodoResult(output, [file], ask.Seed, ask.Parameters);
    }

    public void Unload()
    {
        server.End();
        loaded?.Folder.Dispose();
        loaded = null;
    }

    /// <summary>The roles of the model's files; a file of a role the plugin doesn't know, or a model without a file the server needs, can't load.</summary>
    internal static IReadOnlySet<string> RolesOf(ModelFiles model, IReadOnlyList<FileRole> modelRoles) => FileRoles.Of(model, modelRoles, TrellisServer.Program);

    /// <summary>A server for the model loaded, its start a stage of the job that starts it.</summary>
    private Task<IMeshServer> StartAsync(Loaded model, IJobContext context, StageClock stages)
    {
        var engineFolder = engine ?? throw new PluginException($"{Release.Engine} isn't ready: the plugin checks its engine before it takes jobs.");
        const string starting = $"starting {TrellisServer.Program}";
        stages.Begin(starting);
        context.Report(new Progress(starting));
        return startServer(new ServerStart(engineFolder, model.Folder.Models, model.Folder.Temp, gpu), log, context.Cancellation);
    }

    /// <summary>The model loaded: its files, their roles, and the folder the server reads them from.</summary>
    private sealed record Loaded(ModelFiles Model, IReadOnlySet<string> Roles, ModelFolder Folder);
}

/// <summary>What a server is asked for one todo: the ask, the seed it is made with, and what the record keeps to make the same mesh again.</summary>
internal sealed record MeshTodo(IMeshAsk Ask, long Seed, JsonObject Parameters);
