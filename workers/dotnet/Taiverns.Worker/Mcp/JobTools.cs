using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;

namespace Taiverns.Worker.Mcp;

using Job = Taiverns.Client.Job;

/// <summary>
/// The tools of taiverns mcp (CONTEXT.md, decision 58). The agent they serve is the quest giver: it knows what it wants
/// done, how, and with which model. They are a thin layer on Taiverns.Client, with the kinds' contracts to tell the agent
/// what a kind takes and to check a job's input before it goes, and the plugins built in to tell it what files a model of
/// each is made of. A job's files are paths on this machine, and its loot is saved into a folder, as files the agent opens.
/// <paramref name="run"/> says how taiverns mcp runs: for an agent's session or as a server of its own, a job posted here is
/// followed until it ends, for as long as the tools last, and its loot saved then, whether or not a call still waits for it;
/// a server of its own runs apart from the agent, in a working folder that isn't the agent's, so that paths are taken only
/// in full. For one call from the command line, a job goes through the tAIvern's store, and its loot is saved by the call
/// that finds it ended. <paramref name="log"/> hears what is posted and how it ends. <paramref name="update"/> says when a
/// newer taiverns is out, which each answer on what there is then tells the agent; never, where none is given.
/// </summary>
internal sealed class JobTools(TaivernsClient client, IReadOnlyList<IPlugin> plugins, DirectoryInfo lootFolder, HuggingFace hub, McpRun run = McpRun.Session, Action<string>? log = null, UpdateNotice? update = null) : IAsyncDisposable
{
    private readonly KindGuide guide = new(plugins);

    private readonly bool apart = run == McpRun.Server;

    /// <summary>A job posted from the command line goes through the store, and nothing follows it once the call ends.</summary>
    private readonly bool once = run == McpRun.Call;

    /// <summary>How long a call waits for its job to end by default: under the minute some clients give a call before they give up on it.</summary>
    public const int DefaultWaitSeconds = 50;

    public const int MostWaitSeconds = 3600, DefaultJobs = 20, MostJobs = 100;

    /// <summary>How long a job followed with no call waiting for it waits before it is followed again, after it couldn't be.</summary>
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(1);

    private const string Apart = "taiverns mcp runs apart from you, as a server of its own, so give full paths";

    private readonly CancellationTokenSource lifetime = new();

    /// <summary>The jobs followed until they end, by their id and the folder their loot goes into.</summary>
    private readonly ConcurrentDictionary<(string Job, string Folder), Task> keeping = new();

    /// <summary>The jobs that ended, each with its loot saved into a folder, or being saved, by their id and that folder.</summary>
    private readonly ConcurrentDictionary<(string Job, string Folder), Lazy<Task<JsonObject>>> ended = new();

    /// <summary>
    /// Where the loot goes when neither the agent nor --folder names a folder: taiverns-loot in the user's home for a server
    /// of its own, which may be started anywhere, the folder of a project included, where its loot would mix with the
    /// project's files; in the working folder for a session's own, which its agent starts in its project, and for a call
    /// from the command line, which its agent runs there.
    /// </summary>
    public static DirectoryInfo DefaultFolder(McpRun run) => new(Path.GetFullPath(Path.Combine(run == McpRun.Server ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : Environment.CurrentDirectory, "taiverns-loot")));

    /// <summary>What the server tells the agent of itself as it starts.</summary>
    public string Instructions => apart ? Told + "\nGive files and folders as full paths: taiverns mcp runs apart from you, as a server of its own." : Told;

    /// <summary>What becomes of a job's loot once it ends, and of its input files.</summary>
    private string LootSaved => once
        ? "Its input files are paths on this machine, which go to the tAIvern's store first. A job that outlasts the call goes on, and get_job saves its loot."
        : "The loot is saved once the job ends, whether or not a call still waits. Its input files are paths on this machine.";

    /// <summary>
    /// What the agent is told first, and often all it reads before it picks a tool, so the kinds are named here, those with no
    /// model on the shelf too. Claude Code cuts it off past 2 KB, as it does a tool's description.
    /// </summary>
    private string Told => $"""
        tAIverns runs AI jobs (quests) on the GPU machines (peons) of a tAIvern, a queue they share. You are the quest giver: you decide what to do, how, and with which model; a peon only runs it.
        Kinds of job: {string.Join(", ", guide.Kinds)}.
        - describe_kinds: start here. What each kind is for, the models on the tAIvern's shelf that run it, and one to add where none does. Given kinds, what each takes and gives back (its contract).
        - Use the kind made for the work. A kind with no model on the shelf can still be done: offer the user the model suggested, and never bend another kind's model to it, as a song model to narration.
        - list_models: the shelf, each model with its kinds and default settings.
        - add_model: puts a model on the shelf, from Hugging Face or this machine (list_plugins: the files each plugin's models are made of). Only the tAIvern's owner's keys may. Its jobs wait until a peon's owner says yes to its download.
        - run_job: posts a job, waits for it, saves its output files (the loot) into a folder and gives their paths. {LootSaved} Many todos (one image for each of several prompts) run on one peon with the model loaded once.
        - get_job, list_jobs, cancel_job: wait for a job again, find the jobs posted, or cancel one.
        - Tag your jobs (run_job's tags) with your project's name and what they are for: other agents post with the same key, and list_jobs with your tags finds yours, in a new session too.
        A peon runs one job at a time; yours go before batch work, but after the job in hand.
        """;

    /// <summary>What becomes of a job left running when a call's wait is over.</summary>
    private string LeftRunning => once
        ? "A job left running when the wait is over goes on, and its loot waits in the tAIvern's store once it ends: get_job saves it."
        : "A job left running when the wait is over goes on, and its loot is saved once it ends: get_job waits for it again.";

    public IReadOnlyList<McpTool> Tools =>
    [
        new("list_models", "The models on the tAIvern's shelf: each one's name and version, the plugin that runs it, the kinds of job it is for, its default settings, its requirements and its files. A job names one of them. Then the kinds of job that no model there runs, such as speech or 3D models, each with a model to add.", Schema("""{ "type": "object", "properties": {} }"""), ListModelsAsync),
        new("describe_kinds", "Start here: every kind of job there is, such as images, music, narration and 3D models, what each is for, which models of the shelf run it, and which to add where none does. Given kinds, each one's contract in full: what its input takes, as a JSON Schema, what its files are, what its output and loot are, and what a model's defaults may hold for it.", Schema("""
            {
              "type": "object",
              "properties": {
                "kinds": { "type": "array", "items": { "type": "string" }, "description": "The kinds to describe in full, such as [\"image.generate\"]. Without it, every kind in a line." }
              }
            }
            """), DescribeKindsAsync),
        new("list_plugins", "The plugins built into this taiverns, which peons run models with: each one's kinds, the files a model of it is made of, by role, as add_model names them, and the models suggested for it.", Schema("""{ "type": "object", "properties": {} }"""), ListPluginsAsync),
        new("add_model", "Puts a model on the tAIvern's shelf, or a new version of one there, from a Hugging Face repository or from files on this machine. Only the tAIvern's owner's keys may. A peon downloads its files only once its owner says yes.", Schema("""
            {
              "type": "object",
              "properties": {
                "name": { "type": "string", "description": "Its name on the shelf, such as my-image-model. Adding to a name already there adds a version, and points the name at it." },
                "plugin": { "type": "string", "description": "The plugin that runs it, one list_plugins gives." },
                "kinds": { "type": "array", "items": { "type": "string" }, "description": "The kinds of job it is for, among the plugin's." },
                "files": { "type": "object", "additionalProperties": { "type": "string" }, "description": "Its files by role, among the plugin's roles, such as { \"diffusion\": \"model.safetensors\", \"vae\": \"vae.safetensors\" }. With repo, each is a path in the repository; else a file on this machine." },
                "repo": { "type": "string", "description": "A Hugging Face repository, such as my-org/my-model. The files' hashes come from the hub, nothing is downloaded here, and peons download the files from the hub. A gated or private one needs HF_TOKEN." },
                "revision": { "type": "string", "description": "With repo: its branch, tag or commit. main when not given." },
                "folder": { "type": "string", "description": "Without repo: a folder the files' paths are in, each then named by its path in it, as files that find each other by name need, such as a network and its weights." },
                "defaults": { "type": "object", "description": "Its settings for its jobs, which a job's own input overrides: what describe_kinds says a kind's model may hold, such as image.generate's steps, cfg and promptPrefix." },
                "requirements": {
                  "type": "object",
                  "description": "What a peon needs to run it: a GPU backend among gpu, and at least vramGb of GPU memory and ramGb of RAM.",
                  "properties": {
                    "gpu": { "type": "array", "items": { "enum": ["cuda", "vulkan", "rocm", "metal"] } },
                    "vramGb": { "type": "number", "exclusiveMinimum": 0 },
                    "ramGb": { "type": "number", "exclusiveMinimum": 0 }
                  },
                  "additionalProperties": false
                },
                "pluginVersion": { "type": "string", "description": "The plugin's oldest version that runs it, where it needs a newer one than peons may have." },
                "licence": { "type": "string", "description": "Its licence; with repo, the model card's when not given." }
              },
              "required": ["name", "plugin", "kinds", "files"]
            }
            """), AddModelAsync),
        new("run_job", $"Posts a job to the tAIvern and waits for it to end, then saves its loot into a folder and gives each file's path, with each todo's output. {LeftRunning}", WithFolder(Schema($$"""
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string", "description": "The kind of job, such as image.generate: describe_kinds says what each takes." },
                "model": { "type": "string", "description": "A model of the shelf that runs the kind, by name, or name@version for one version: list_models gives them." },
                "input": { "type": "object", "description": "For a job of one todo: its input, as the kind's contract says." },
                "files": { "type": "array", "items": { "type": "string" }, "description": "For a job of one todo: its files, as paths on this machine. Where its input names one of them, such as a LoRA in loras, give the same path: it becomes the file's sha256." },
                "todos": {
                  "type": "array",
                  "description": "For a job of several todos, instead of input and files: one peon runs them all with the model loaded once, such as one image for each of several prompts. At most 256.",
                  "items": { "type": "object", "properties": { "input": { "type": "object" }, "files": { "type": "array", "items": { "type": "string" } } } }
                },
                "folder": { "type": "string" },
                "waitSeconds": { "type": "integer", "minimum": 0, "maximum": 3600, "description": "How long to wait for the job to end before answering with how it stands. 50 when not given." },
                "priority": { "enum": ["interactive", "batch"], "description": "interactive, when not given, goes before batch work: someone waits for it." },
                "tags": { "type": "array", "items": { "type": "string", "minLength": 1, "maxLength": {{JobLimits.MaxTagLength}} }, "maxItems": {{JobLimits.MaxTags}}, "description": "Words to find the job by later with list_jobs, such as your project's name and what the job is for: other agents post with the same key." }
              },
              "required": ["kind"]
            }
            """)), RunJobAsync),
        new("get_job", "How a job stands, waiting for it to end first; once it has, its loot is saved into a folder, as run_job saves it.", WithFolder(Schema("""
            {
              "type": "object",
              "properties": {
                "id": { "type": "string", "description": "The job's id, as run_job or list_jobs gave it." },
                "waitSeconds": { "type": "integer", "minimum": 0, "maximum": 3600, "description": "How long to wait for it to end. 50 when not given; 0 to answer at once." },
                "folder": { "type": "string" }
              },
              "required": ["id"]
            }
            """)), GetJobAsync),
        new("list_jobs", "The jobs this key posted to the tAIvern, the newest first: by default those still open, queued, leased or running; given tags, those that carry them, in any state.", Schema("""
            {
              "type": "object",
              "properties": {
                "states": { "type": "array", "items": { "enum": ["queued", "leased", "running", "succeeded", "failed", "cancelled"] }, "description": "The states of the jobs to list. When not given: any state with tags, else queued, leased and running." },
                "tags": { "type": "array", "items": { "type": "string" }, "description": "Only the jobs that carry every one of these tags, as run_job gave them." },
                "limit": { "type": "integer", "minimum": 1, "maximum": 100, "description": "The most jobs to list. 20 when not given." }
              }
            }
            """), ListJobsAsync),
        new("cancel_job", "Cancels a job, which stops it on its peon if one is running it.", Schema("""
            {
              "type": "object",
              "properties": { "id": { "type": "string", "description": "The job's id." } },
              "required": ["id"]
            }
            """), CancelJobAsync),
    ];

    private static JsonObject Schema(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>The schema, with what its folder is, and where the loot goes without it.</summary>
    private JsonObject WithFolder(JsonObject schema)
    {
        schema["properties"]!["folder"]!["description"] = $"Where the loot goes, in a folder named after the job's id{(apart ? ", as a full path" : "")}, such as a folder of your project. When not given, taiverns mcp's own: {lootFolder.FullName}.";
        return schema;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The shelf, the kinds and the plugins.

    private async Task<McpResult> ListModelsAsync(JsonObject arguments, McpCall call)
    {
        var (models, newer) = await ShelfAsync(call);
        var answer = new JsonObject { ["models"] = new JsonArray([.. models.Select(ModelView)]) };
        if (guide.NotOnShelf(models) is { Count: > 0 } others)
        {
            answer["kindsWithNoModelHere"] = others;
            answer["note"] = AddOne;
        }
        return Answer(answer, newer);
    }

    private const string AddOne = "tAIverns runs the kinds with no model on the shelf too, once one is added: for work of such a kind, offer the user the model suggested, whose add_model is that tool's arguments as they are, or find another on Hugging Face with the files list_plugins names. A kind whose needsModel is false runs without one.";

    /// <summary>The shelf's models, and what there is to say of a newer taiverns, asked for together.</summary>
    private async Task<(IReadOnlyList<Model> Models, string? Newer)> ShelfAsync(McpCall call)
    {
        var newer = NewerAsync(call);
        return (await client.ListModelsAsync(call.Cancellation), await newer);
    }

    private Task<string?> NewerAsync(McpCall call) => update?.WordsAsync(call.Cancellation) ?? Task.FromResult<string?>(null);

    /// <summary>An answer on what there is, with what there is to say of a newer taiverns ahead of it, where the agent sees it.</summary>
    private static McpResult Answer(JsonObject answer, string? newer)
    {
        if (newer is not null) answer.Insert(0, "update", newer);
        return McpResult.Json(answer);
    }

    private static JsonObject ModelView(Model model)
    {
        var current = model.Current;
        return new()
        {
            ["name"] = model.Name,
            ["version"] = current.Version,
            ["versions"] = model.Versions,
            ["plugin"] = current.Plugin,
            ["pluginVersion"] = current.PluginVersion,
            ["kinds"] = Texts(current.Kinds),
            ["defaults"] = current.Defaults?.DeepClone(),
            ["requirements"] = JsonSerializer.SerializeToNode(current.Requirements, Wire.Json),
            ["licence"] = current.Licence,
            ["source"] = current.Source,
            ["files"] = new JsonArray([.. current.Files.Select(file => new JsonObject { ["role"] = file.Role, ["path"] = file.Path, ["bytes"] = file.Size })]),
        };
    }

    private async Task<McpResult> DescribeKindsAsync(JsonObject arguments, McpCall call)
    {
        var (models, newer) = await ShelfAsync(call);
        var asked = Strings(arguments, "kinds");
        if (asked.Count > 0) return Answer(new JsonObject { ["kinds"] = new JsonArray([.. asked.Select(kind => guide.InFull(kind, models))]) }, newer);
        return Answer(new JsonObject
        {
            ["kinds"] = guide.All(models),
            ["note"] = $"describe_kinds with kinds gives each one's contract in full: what its input takes, its files, its output and its loot. {AddOne}",
        }, newer);
    }

    private async Task<McpResult> ListPluginsAsync(JsonObject arguments, McpCall call) => Answer(new JsonObject
    {
        ["plugins"] = new JsonArray([.. plugins.Select(plugin => new JsonObject
        {
            ["name"] = PluginNames.Of(plugin),
            ["version"] = plugin.Version,
            ["kinds"] = Texts(plugin.Kinds),
            ["roles"] = new JsonArray([.. plugin.Roles.Select(role => new JsonObject { ["role"] = role.Role, ["about"] = role.About, ["required"] = role.Required, ["patterns"] = Texts(role.Patterns) })]),
            ["suggested"] = new JsonArray([.. KindGuide.Suggested(plugin)]),
        })]),
        ["note"] = "A model names the plugin that runs it, and its files by these roles; a suggested model's add_model is that tool's arguments as they are. A peon runs it once it has the plugin turned on and the model's files.",
    }, await NewerAsync(call));

    private async Task<McpResult> AddModelAsync(JsonObject arguments, McpCall call)
    {
        var name = Text(arguments, "name");
        var plugin = Text(arguments, "plugin");
        var kinds = Strings(arguments, "kinds");
        var files = (arguments["files"] as JsonObject)?.Where(file => file.Value is JsonValue path && path.GetValueKind() == JsonValueKind.String).ToDictionary(file => file.Key, file => file.Value!.GetValue<string>()) ?? [];
        if (name is null || plugin is null || kinds.Count == 0 || files.Count == 0) return McpResult.Error("add_model needs a name, a plugin, its kinds, and its files by role.");
        if (plugins.FirstOrDefault(builtIn => PluginNames.Of(builtIn) == plugin) is { } known)
        {
            if (kinds.Except(known.Kinds).ToList() is [_, ..] strange) return McpResult.Error($"{plugin} doesn't run {string.Join(", ", strange)}: it runs {string.Join(", ", known.Kinds)}.");
            if (known.Roles.Count > 0 && files.Keys.Except(known.Roles.Select(role => role.Role)).ToList() is [_, ..] unknown) return McpResult.Error($"{plugin}'s models have no file of the role {string.Join(", ", unknown)}: their roles are {string.Join(", ", known.Roles.Select(role => role.Role))} (list_plugins says what each is).");
        }
        Requirements? requirements = null;
        if (arguments["requirements"] is JsonObject needs)
        {
            var gpus = Strings(needs, "gpu");
            requirements = new Requirements(gpus.Count > 0 ? gpus : null, Number(needs, "vramGb"), Number(needs, "ramGb"));
        }
        var version = new NewModelVersion(plugin, kinds, [], Text(arguments, "pluginVersion"), requirements, Text(arguments, "licence"), (arguments["defaults"] as JsonObject)?.DeepClone());
        ModelVersion added;
        if (Text(arguments, "repo") is { } repo) added = await client.AddHuggingFaceModelAsync(name, repo, files, version, Text(arguments, "revision") ?? "main", hub, call.Cancellation);
        else
        {
            var folder = Text(arguments, "folder");
            if (apart && (folder is null ? files.Values.ToList() : [folder]).FirstOrDefault(path => !Path.IsPathFullyQualified(path)) is { } partial) return McpResult.Error($"{partial} isn't a full path: {Apart}.");
            var locals = files.Select(file => folder is null ? new LocalModelFile(file.Key, new FileInfo(Path.GetFullPath(file.Value))) : new LocalModelFile(file.Key, new FileInfo(Path.GetFullPath(Path.Combine(folder, file.Value))), file.Value.Replace('\\', '/'))).ToList();
            if (locals.Where(file => !file.File.Exists).Select(file => file.File.FullName).ToList() is [_, ..] missing) return McpResult.Error($"No such file: {string.Join(", ", missing)}.");
            var told = new List<Task>();
            added = await client.AddLocalModelAsync(name, locals, version, message => told.Add(call.ProgressAsync(message)), call.Cancellation);
            await Task.WhenAll(told);
        }
        return McpResult.Json(new JsonObject
        {
            ["model"] = $"{added.Name}@{added.Version}",
            ["plugin"] = added.Plugin,
            ["kinds"] = Texts(added.Kinds),
            ["files"] = new JsonArray([.. added.Files.Select(file => new JsonObject { ["role"] = file.Role, ["path"] = file.Path, ["bytes"] = file.Size, ["url"] = file.Url })]),
            ["note"] = $"Jobs name it as {added.Name}. A peon runs them once its owner has turned the plugin {added.Plugin} on, and downloads the files only once the peon's owner says yes: on the peon's page, or with taiverns worker model fetch {added.Name}; a peon started with --yes downloads it as it takes a job. Its jobs wait until a peon has it.",
        });
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Jobs.

    private async Task<McpResult> RunJobAsync(JsonObject arguments, McpCall call)
    {
        if (Text(arguments, "kind") is not { } kind) return McpResult.Error("run_job needs a kind, such as image.generate.");
        List<(JsonNode? Input, IReadOnlyList<string> Paths)> asked;
        if (arguments["todos"] is JsonArray todos)
        {
            if (arguments["input"] is not null || arguments["files"] is not null) return McpResult.Error("Give a job's todos, or its input and files for a job of one todo, not both.");
            asked = [.. todos.Select(todo => (todo?["input"], (IReadOnlyList<string>)(todo is JsonObject fields ? Strings(fields, "files") : [])))];
            if (asked.Count == 0) return McpResult.Error("todos has no todo.");
        }
        else asked = [(arguments["input"], Strings(arguments, "files"))];

        var contract = KindContracts.Find(kind);
        var problems = new List<string>();
        var posted = new List<NewTodo>();
        for (var index = 0; index < asked.Count; index++)
        {
            var (input, paths) = asked[index];
            var which = asked.Count > 1 ? $"todo {index + 1}: " : "";
            var files = new List<FileInfo>();
            // Where the input names one of the todo's files by its path, as given or in full, it names it by its sha256.
            var hashes = new Dictionary<string, string>();
            foreach (var path in paths)
            {
                if (FileOf(path) is not { } file) problems.Add($"{which}{path} isn't a full path: {Apart}");
                else if (!file.Exists) problems.Add($"{which}no such file: {file.FullName}");
                else
                {
                    var sha256 = await Api.Sha256Async(file, call.Cancellation);
                    hashes[path] = sha256;
                    hashes[file.FullName] = sha256;
                    files.Add(file);
                }
            }
            var named = Named(input, hashes);
            if (contract is not null) problems.AddRange(contract.Problems(named).Select(problem => which + problem));
            posted.Add(new NewTodo(named, files));
        }
        var folder = Folder(arguments);
        if (folder is null) problems.Add($"folder {Text(arguments, "folder")} isn't a full path: {Apart}");
        if (problems.Count > 0 || folder is null) return McpResult.Error($"The job wasn't posted:\n- {string.Join("\n- ", problems)}{(contract is null ? "" : $"\ndescribe_kinds with [\"{kind}\"] says what it takes.")}");

        var priority = Text(arguments, "priority") == "batch" ? PriorityClass.Batch : PriorityClass.Interactive;
        var model = Text(arguments, "model");
        var tags = Strings(arguments, "tags");
        var options = new JobOptions(Model: model, Priority: new Priority(priority, 0), Tags: tags.Count > 0 ? tags : null);
        PostedJob job;
        if (once)
        {
            try { job = await client.PostUploadedTodosAsync(kind, await UploadedAsync(posted, call), options, call.Cancellation); }
            catch (TaivernsException error) when (error.Code == "noStore") { return McpResult.Error(NoStore); }
        }
        else job = await client.PostTodosAsync(kind, posted, options, call.Cancellation);
        log?.Invoke($"Posted {job.Id}, {kind}{(model is null ? "" : $" on {model}")}, of {posted.Count} todo{(posted.Count == 1 ? "" : "s")}{(tags.Count == 0 ? "" : $", tagged {string.Join(", ", job.Job.Tags)}")}: its loot goes into {Path.Combine(folder.FullName, job.Id)}{(once ? " once a call finds it ended" : "")}.");
        if (!once) Keep(job.Job, folder);
        await call.ProgressAsync($"Posted as {job.Id}.");
        return await AnswerAsync(job.Job, WaitSeconds(arguments), folder, call);
    }

    private const string NoStore = "The job wasn't posted: the tAIvern has no store. taiverns mcp call hands a job's files over through the tAIvern's store, so that the job needs nothing of the command once it ends: the tAIvern's owner connects one on its Storage tab. Or run taiverns mcp, as a server of its own (--port) or for your session, which serves a job's files itself while it runs.";

    /// <summary>The todos, with their files uploaded to the tAIvern's store, each by its sha256: their inputs go there as the job is posted.</summary>
    private async Task<List<UploadedTodo>> UploadedAsync(IEnumerable<NewTodo> todos, McpCall call)
    {
        var uploaded = new List<UploadedTodo>();
        foreach (var todo in todos)
        {
            var files = new List<string>();
            foreach (var file in todo.Files ?? [])
            {
                await call.ProgressAsync($"Uploading {file.Name} to the tAIvern's store.");
                files.Add(await client.UploadAsync(file, call.Cancellation));
            }
            uploaded.Add(new UploadedTodo(todo.Input, files));
        }
        return uploaded;
    }

    private async Task<McpResult> GetJobAsync(JsonObject arguments, McpCall call)
    {
        if (Text(arguments, "id") is not { } id) return McpResult.Error("get_job needs a job's id.");
        if (Folder(arguments) is not { } folder) return McpResult.Error($"folder {Text(arguments, "folder")} isn't a full path: {Apart}.");
        return await AnswerAsync(await client.GetAsync(id, call.Cancellation), WaitSeconds(arguments), folder, call);
    }

    private async Task<McpResult> CancelJobAsync(JsonObject arguments, McpCall call)
    {
        if (Text(arguments, "id") is not { } id) return McpResult.Error("cancel_job needs a job's id.");
        return McpResult.Json(Standing(await client.CancelAsync(id, call.Cancellation)));
    }

    private async Task<McpResult> ListJobsAsync(JsonObject arguments, McpCall call)
    {
        var states = new List<JobState>();
        foreach (var state in Strings(arguments, "states"))
        {
            if (!Enum.TryParse<JobState>(state, ignoreCase: true, out var known)) return McpResult.Error($"No job is {state}: a job is queued, leased, running, succeeded, failed or cancelled.");
            states.Add(known);
        }
        var tags = Strings(arguments, "tags");
        var limit = Math.Clamp((int)(Number(arguments, "limit") ?? DefaultJobs), 1, MostJobs);
        var jobs = new JsonArray();
        await foreach (var job in client.ListAsync(states.Count > 0 ? states : tags.Count > 0 ? null : JobStates.Open, tags, call.Cancellation))
        {
            jobs.Add(new JsonObject
            {
                ["id"] = job.Id,
                ["kind"] = job.Kind,
                ["model"] = ModelOf(job.Model, job.ModelVersion),
                ["tags"] = TagsOf(job.Tags),
                ["state"] = Word(job.State),
                ["todos"] = job.TodoCount,
                ["waiting"] = job.Waiting is { } waiting ? WaitingWords(waiting) : null,
                ["progress"] = job.Progress?.ToString(),
                ["error"] = job.Error is { } error ? ErrorView(error) : null,
                ["posted"] = job.CreatedAt,
            });
            if (jobs.Count >= limit) break;
        }
        return McpResult.Json(new JsonObject { ["jobs"] = jobs });
    }

    /// <summary>Waits for the job to end, telling the client how it goes; then its loot, saved, or how it stands.</summary>
    private async Task<McpResult> AnswerAsync(Job job, int waitSeconds, DirectoryInfo folder, McpCall call)
    {
        job = await FollowAsync(job, waitSeconds, call);
        if (!job.Ended)
        {
            var place = Path.Combine(folder.FullName, job.Id);
            var standing = Standing(job);
            if (once) standing["note"] = $"It goes on, and its loot waits in the tAIvern's store once it ends: get_job with its id saves it into {place}.";
            else
            {
                Keep(job, folder);
                standing["note"] = $"It goes on, and its loot is saved into {place} once it ends: get_job with its id waits for it again.";
            }
            return McpResult.Json(standing);
        }
        return McpResult.Json(await SavedAsync(job, folder, call.Cancellation), isError: job.State != JobState.Succeeded);
    }

    /// <summary>Follows the job until it ends, and saves its loot into the folder, whether or not a call waits for it; once for a job and a folder.</summary>
    private void Keep(Job job, DirectoryInfo folder)
    {
        var key = (job.Id, folder.FullName);
        if (lifetime.IsCancellationRequested || keeping.ContainsKey(key)) return;
        var kept = new TaskCompletionSource();
        if (!keeping.TryAdd(key, kept.Task)) return;
        _ = Task.Run(async () =>
        {
            try { await KeepAsync(job, folder); }
            finally
            {
                keeping.TryRemove(key, out _);
                kept.SetResult();
            }
        }, CancellationToken.None);
    }

    private async Task KeepAsync(Job job, DirectoryInfo folder)
    {
        var following = new McpCall(lifetime.Token);
        while (true)
        {
            try
            {
                while (!job.Ended) job = await FollowAsync(await client.GetAsync(job.Id, lifetime.Token), MostWaitSeconds, following);
                await SavedAsync(job, folder, lifetime.Token);
                log?.Invoke(job.State == JobState.Succeeded
                    ? $"{job.Id} succeeded: its loot is in {Path.Combine(folder.FullName, job.Id)}."
                    : $"{job.Id} {Word(job.State)}{(job.Error is { } error ? $": {error.Message}" : ".")}");
                return;
            }
            catch (Exception error) when (error is ObjectDisposedException || error is OperationCanceledException && lifetime.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                log?.Invoke($"{job.Id}: couldn't follow it to its end and save its loot ({error.Message}); trying again in {Engines.Words.Duration(Retry)}.");
                try { await Task.Delay(Retry, lifetime.Token); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>The job that ended, with its loot saved into the folder: saved once, by whichever asks first, and again only where that failed.</summary>
    private async Task<JsonObject> SavedAsync(Job job, DirectoryInfo folder, CancellationToken cancellation)
    {
        var key = (job.Id, folder.FullName);
        var saving = ended.GetOrAdd(key, _ => new Lazy<Task<JsonObject>>(() => EndedAsync(job, folder, lifetime.Token)));
        try { return (JsonObject)(await saving.Value.WaitAsync(cancellation)).DeepClone(); }
        catch (Exception) when (saving.Value.IsFaulted || saving.Value.IsCanceled)
        {
            ended.TryRemove(KeyValuePair.Create(key, saving));
            throw;
        }
    }

    /// <summary>Stops following the jobs, and waits for the loot being saved.</summary>
    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        await Task.WhenAll(keeping.Values);
        lifetime.Dispose();
    }

    /// <summary>The job once it has ended, or as it stands once the wait is over; the call's own end stops the wait, but never the job.</summary>
    private async Task<Job> FollowAsync(Job job, int waitSeconds, McpCall call)
    {
        if (job.Ended || waitSeconds == 0) return job;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation);
        waiting.CancelAfter(TimeSpan.FromSeconds(waitSeconds));
        try
        {
            await foreach (var told in client.EventsAsync(job.Id, waiting.Token))
            {
                switch (told)
                {
                    case JobStateEvent state:
                        job = state.Job;
                        await call.ProgressAsync(job.Waiting is { } reason ? $"{Word(job.State)}: {WaitingWords(reason)}" : Word(job.State));
                        break;
                    case JobProgressEvent progress:
                        await call.ProgressAsync(progress.Progress.ToString() is { Length: > 0 } words ? words : "running");
                        break;
                    case JobEndEvent end:
                        job = end.Job;
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!call.Cancellation.IsCancellationRequested) { }
        return job;
    }

    /// <summary>A job that ended: how, and each todo's output, with its loot saved into a folder of the job's.</summary>
    private async Task<JsonObject> EndedAsync(Job job, DirectoryInfo folder, CancellationToken cancellation)
    {
        var answer = Standing(job);
        if (job.Result is null) return answer;
        var results = await new PostedJob(client, job).ResultsAsync(cancellation);
        var place = new DirectoryInfo(Path.Combine(folder.FullName, job.Id));
        var todos = new JsonArray();
        for (var index = 0; index < results.Count; index++)
        {
            var (todo, number) = (results[index], index + 1);
            if (todo.Error is { } error)
            {
                todos.Add(new JsonObject { ["todo"] = number, ["error"] = ErrorView(error) });
                continue;
            }
            var saved = new JsonArray();
            for (var file = 0; file < todo.Files.Count; file++)
            {
                var path = await SaveAsync(todo.Files[file], place, todo.Files.Count == 1 ? $"todo-{number}" : $"todo-{number}-{file + 1}", cancellation);
                saved.Add(new JsonObject { ["path"] = path.FullName, ["sha256"] = todo.Files[file] });
            }
            todos.Add(new JsonObject { ["todo"] = number, ["output"] = todo.Output?.DeepClone(), ["seed"] = todo.Seed, ["parameters"] = todo.Parameters?.DeepClone(), ["files"] = saved });
        }
        answer["results"] = todos;
        return answer;
    }

    /// <summary>A file of the loot, saved under the name given, with the extension its first bytes say.</summary>
    private async Task<FileInfo> SaveAsync(string sha256, DirectoryInfo place, string name, CancellationToken cancellation)
    {
        place.Create();
        var coming = new FileInfo(Path.Combine(place.FullName, $"{name}.download"));
        await client.DownloadAsync(sha256, coming, cancellation);
        var head = new byte[HeadSize];
        int read;
        await using (var stream = coming.OpenRead()) read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellation);
        var saved = new FileInfo(Path.Combine(place.FullName, name + ExtensionOf(head.AsSpan(0, read))));
        coming.MoveTo(saved.FullName, overwrite: true);
        return saved;
    }

    /// <summary>How many of a file's first bytes tell its format: Opus's tell it last, past its first Ogg page's header.</summary>
    internal const int HeadSize = 36;

    /// <summary>The extension of a file whose first bytes these are: the formats loot comes in, .bin for any other.</summary>
    internal static string ExtensionOf(ReadOnlySpan<byte> head) => head switch
    {
        [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => ".png",
        [0xFF, 0xD8, 0xFF, ..] => ".jpg",
        [(byte)'G', (byte)'I', (byte)'F', (byte)'8', ..] => ".gif",
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => ".webp",
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'A', (byte)'V', (byte)'E', ..] => ".wav",
        [(byte)'f', (byte)'L', (byte)'a', (byte)'C', ..] => ".flac",
        // An MP3 begins with its tags, or with a frame: eleven bits set, and its layer, the third.
        [(byte)'I', (byte)'D', (byte)'3', ..] => ".mp3",
        [0xFF, var second, ..] when (second & 0xE6) == 0xE2 => ".mp3",
        _ when head.StartsWith("OggS"u8) && head[4..].IndexOf("OpusHead"u8) >= 0 => ".opus",
        [(byte)'g', (byte)'l', (byte)'T', (byte)'F', ..] => ".glb",
        [_, _, _, _, (byte)'f', (byte)'t', (byte)'y', (byte)'p', ..] => ".mp4",
        [(byte)'{', ..] or [(byte)'[', ..] => ".json",
        _ => ".bin",
    };

    /// <summary>The input with each text that is a path among <paramref name="hashes"/> replaced by that file's sha256, as a todo names its files.</summary>
    internal static JsonNode? Named(JsonNode? input, IReadOnlyDictionary<string, string> hashes) => input switch
    {
        JsonObject fields => new JsonObject(fields.Select(field => KeyValuePair.Create(field.Key, Named(field.Value, hashes)))),
        JsonArray items => new JsonArray([.. items.Select(item => Named(item, hashes))]),
        JsonValue text when text.GetValueKind() == JsonValueKind.String && hashes.TryGetValue(text.GetValue<string>(), out var sha256) => JsonValue.Create(sha256),
        _ => input?.DeepClone(),
    };

    private static JsonObject Standing(Job job) => new()
    {
        ["id"] = job.Id,
        ["kind"] = job.Kind,
        ["model"] = ModelOf(job.Model, job.ModelVersion),
        ["tags"] = TagsOf(job.Tags),
        ["state"] = Word(job.State),
        ["todos"] = job.Todos.Count,
        ["waiting"] = job.Waiting is { } waiting ? WaitingWords(waiting) : null,
        ["progress"] = job.Progress?.ToString(),
        ["attempts"] = job.Attempts.Count,
        ["error"] = job.Error is { } error ? ErrorView(error) : null,
    };

    private static JsonArray? TagsOf(IReadOnlyList<string> tags) => tags.Count == 0 ? null : [.. tags.Select(tag => JsonValue.Create(tag))];

    private static string? ModelOf(string? model, int? version) => model is null ? null : version is { } number ? $"{model}@{number}" : model;

    private static string Word(JobState state) => JsonNamingPolicy.CamelCase.ConvertName(state.ToString());

    private static JsonObject ErrorView(JobError error) => new() { ["code"] = error.Code, ["message"] = error.Message };

    /// <summary>Why a job waits, in plain words: a reason the client doesn't know is only that it waits.</summary>
    private static string WaitingWords(Waiting waiting) => waiting.Reason switch
    {
        WaitingReason.NoWorkers => "no peon serves the tAIvern now",
        WaitingReason.NoPlugin => "no peon runs this kind, or the model's plugin",
        WaitingReason.Requirements => "no peon meets the model's requirements",
        WaitingReason.Busy => "the peons are busy, or none has the model's files yet, which a peon's owner fetches",
        WaitingReason.ClientAway => "waiting for its quest giver, who has its input",
        _ => "waiting",
    } + $" (position {waiting.Position} in the queue)";

    // -----------------------------------------------------------------------------------------------------------------
    // The arguments.

    /// <summary>The folder the loot goes into: the one asked for, or the tools' own; null for one not given in full, where it must be.</summary>
    private DirectoryInfo? Folder(JsonObject arguments) => Text(arguments, "folder") is not { } folder ? lootFolder : apart && !Path.IsPathFullyQualified(folder) ? null : new DirectoryInfo(Path.GetFullPath(folder));

    /// <summary>A file given by its path; null for one not given in full, where it must be.</summary>
    private FileInfo? FileOf(string path) => apart && !Path.IsPathFullyQualified(path) ? null : new FileInfo(Path.GetFullPath(path));

    private static int WaitSeconds(JsonObject arguments) => Math.Clamp((int)(Number(arguments, "waitSeconds") ?? DefaultWaitSeconds), 0, MostWaitSeconds);

    private static string? Text(JsonObject fields, string name) => fields[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { Length: > 0 } text ? text : null;

    private static double? Number(JsonObject fields, string name) => fields[name] is JsonValue value && value.GetValueKind() == JsonValueKind.Number ? double.Parse(value.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture) : null;

    private static List<string> Strings(JsonObject fields, string name) => fields[name] is JsonArray items ? [.. items.OfType<JsonValue>().Where(item => item.GetValueKind() == JsonValueKind.String).Select(item => item.GetValue<string>())] : [];

    private static JsonArray Texts(IEnumerable<string> texts) => new([.. texts.Select(text => JsonValue.Create(text))]);
}
