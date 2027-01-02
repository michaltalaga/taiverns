using System.Text;
using System.Text.Json.Nodes;
using Taiverns.Client;

namespace Taiverns.Worker;

/// <summary>
/// A plugin runs the jobs of some kinds, in the worker's process (CONTEXT.md, decisions 7 and 21). Plugins are built into
/// the worker; each machine turns on, in its config, the ones it wants. A plugin's name, which the worker reports and
/// records, comes from its class (<see cref="PluginNames.Of"/>).
/// </summary>
public interface IPlugin
{
    /// <summary>The plugin's version, such as "1.2.0", which the worker reports: a model version may need a plugin at least this new.</summary>
    string Version { get; }

    IReadOnlyList<string> Kinds { get; }

    /// <summary>
    /// The files a model of this plugin is made of, each by its role, which the worker reports: what lets the dashboard tell
    /// which of a model's files is which, so that whoever adds a model needn't know the roles. A file is guessed to play the
    /// first role, in this order, with a pattern that matches it, so narrow patterns ("*vae*") come before wide ones
    /// ("*.safetensors"). Empty for a plugin that runs no model.
    /// </summary>
    IReadOnlyList<FileRole> Roles { get; }

    /// <summary>
    /// Public models the plugin is known to run, for a shelf that has none for it yet: what lets an agent that needs one of its
    /// kinds name a model and add it, rather than do without (CONTEXT.md, decision 91). Each runs every kind of the plugin's.
    /// None for a plugin that runs no model, or any of many, of which none stands for the rest.
    /// </summary>
    IReadOnlyList<SuggestedModel> Suggested => [];

    /// <summary>
    /// The settings a todo's input may give for one of its kinds, by name: what the kind's contract describes, which belongs
    /// to the quest givers' side (kinds/&lt;kind&gt;.json, <see cref="KindContracts"/>). The tests hold each built-in plugin
    /// to its kinds' contracts with it. Null where the plugin doesn't say, as a plugin of the tests'.
    /// </summary>
    IReadOnlySet<string>? InputKeys(string kind) => null;

    /// <summary>Whether this machine can run the plugin at all. A plugin that can't is not reported to the server.</summary>
    bool CanRunOn(Machine machine);

    /// <summary>Why this machine can't run the plugin, in a few words for the person setting the peon up, where <see cref="CanRunOn"/> says it can't.</summary>
    string WhyNotOn(Machine machine) => "it can't run on this machine";

    /// <summary>
    /// Why the plugin is unsafe, for one that is: what its jobs could do to the machine or its user that other plugins' can't, and
    /// what holds them back, in words for the person who decides whether to turn it on. Each unsafe plugin has a reason of its
    /// own. It is never turned on but by a person at the peon's own machine who has been told it, and takes jobs only from
    /// private pools the peon's user owns (<see cref="UnsafePlugins"/>). Null for a plugin that is safe, as most are.
    /// </summary>
    string? Unsafe => null;

    /// <summary>Loads a model before its first job. The worker unloads the model loaded before, whichever plugin holds it, first.</summary>
    Task LoadAsync(ModelFiles model, CancellationToken cancellation);

    /// <summary>
    /// Runs a job: each of its todos, all of its kind and with its model, giving a result for each, in their order (CONTEXT.md,
    /// decision 55). A plugin that takes its todos one at a time runs them with <see cref="Job.RunEachAsync"/>; one that
    /// batches them on the GPU runs them as it likes. A todo that fails for good gets its error as its result, and the
    /// others go on. Throw <see cref="PluginException"/> for a failure of the whole attempt, final unless it says another
    /// attempt may succeed; any other exception fails the job for good. Throw <see cref="OperationCanceledException"/> once
    /// the context's cancellation is requested.
    /// </summary>
    Task<JobResult> RunAsync(Job job, IJobContext context);

    void Unload();
}

/// <summary>
/// A job leased to the worker: its todos, each with its input read and its input files already in the cache. <c>DeadlineAt</c>:
/// when the attempt times out, which gives each todo the job's time limit.
/// </summary>
public sealed record Job(string Id, string Kind, IReadOnlyList<Todo> Todos, ModelFiles? Model, int Attempt, DateTimeOffset? DeadlineAt)
{
    /// <summary>
    /// Runs each todo in turn with <paramref name="run"/>, for a plugin that takes its todos one at a time. Each gets a context
    /// of its own: a work directory of its own in the job's, and reports that say which todo it is. A todo that fails with
    /// a final <see cref="PluginException"/> gets that error as its result, and the next one goes on; any other exception,
    /// or a <see cref="PluginException"/> that another attempt may get past, fails the attempt, every todo with it. Each
    /// todo's end is told to the job's context (<see cref="IJobContext.Ended"/>) as it ends.
    /// </summary>
    public async Task<JobResult> RunEachAsync(IJobContext context, Func<Todo, IJobContext, Task<TodoResult>> run)
    {
        var results = new List<TodoResult>();
        foreach (var todo in Todos)
        {
            context.Cancellation.ThrowIfCancellationRequested();
            TodoResult result;
            try { result = await run(todo, new TodoContext(context, todo, Todos.Count)); }
            catch (PluginException failure) when (!failure.Retryable) { result = TodoResult.Failed(failure); }
            results.Add(result);
            context.Ended(todo, result);
        }
        return new JobResult(results);
    }

    /// <summary>A todo's surroundings: its job's, with a work directory of its own, and its number in each report.</summary>
    private sealed class TodoContext(IJobContext job, Todo todo, int todos) : IJobContext
    {
        public CancellationToken Cancellation => job.Cancellation;
        public DirectoryInfo WorkDirectory { get; } = job.WorkDirectory.CreateSubdirectory($"todo-{todo.Number}");
        public void Report(Progress progress) => job.Report(progress with { Todo = todo.Number, Todos = todos });
    }
}

/// <summary>
/// One of a job's todos: its number in the job, from 1, its input, the kind's own JSON, null when it has none, and its input
/// files, in the todo's order, each named by its sha256.
/// </summary>
public sealed record Todo(int Number, JsonNode? Input, IReadOnlyList<FileInfo> Files)
{
    /// <summary>The input file whose sha256 is <paramref name="sha256"/>, as an input names one of the todo's files; null when the todo has none.</summary>
    public FileInfo? FileWithHash(string sha256) => Files.FirstOrDefault(file => file.Name == sha256);
}

/// <summary>What a plugin hands back: a result for each of the job's todos, in their order.</summary>
public sealed record JobResult(IReadOnlyList<TodoResult> Todos);

/// <summary>
/// A todo's result: the kind's own output, its output files, and what a replay needs, the seed and the settings it ran with,
/// which the worker puts in the todo's output document; or, for a todo that failed for good, its error, and nothing else.
/// </summary>
public sealed record TodoResult(JsonNode? Output, IReadOnlyList<FileInfo> Files, long? Seed = null, JsonNode? Parameters = null, PluginException? Error = null)
{
    public static TodoResult Failed(PluginException error) => new(null, [], Error: error);
}

/// <summary>A job's surroundings while it runs.</summary>
public interface IJobContext
{
    /// <summary>Requested when the job is cancelled, times out, or is no longer this worker's.</summary>
    CancellationToken Cancellation { get; }

    /// <summary>An empty folder of the attempt's own, or of the todo's own in <see cref="Job.RunEachAsync"/>, for its output files.</summary>
    DirectoryInfo WorkDirectory { get; }

    /// <summary>
    /// Reports progress. The quest giver hears every stage of every todo, in order, each with the last progress reported in
    /// it: a report that begins another stage, or another todo, goes at once, and within a stage the next heartbeat carries
    /// the latest, so steps in between may be skipped. A stage is a part of the work, which changes a few times in a todo,
    /// not at every step. A report says which todo it is about (<see cref="Progress.Todo"/>), as <see cref="Job.RunEachAsync"/>'s do.
    /// </summary>
    void Report(Progress progress);

    /// <summary>
    /// Says a todo ended, with its result, before the job does: the peon's page shows each todo's loot as it comes.
    /// <see cref="Job.RunEachAsync"/> says it of each todo. A plugin that batches its todos needn't: the worker says it of
    /// those not said yet once the job's result is in. Nothing by default.
    /// </summary>
    void Ended(Todo todo, TodoResult result) { }
}

/// <summary>
/// A model version's files on this machine, by role ("diffusion", "vae", …), and the defaults for the plugin's settings that
/// came with it. <see cref="Workspace"/> is a folder of the plugin's own beside the cache, on the same drive, for what it
/// makes of the files while the model is loaded, such as links to them under other names; null where the worker gives none.
/// <see cref="Folder"/> holds the version's files under the names it gives them, each file's <see cref="ModelFile.Path"/>
/// in it, so that files that find each other by name, as a network finds its weights beside it, do (CONTEXT.md, decision 54).
/// It is only read: it may be the machine's own folder. Null for a version that names none of its files, whose files are
/// where the cache keeps them, each named by its hash.
/// </summary>
public sealed record ModelFiles(string Name, int Version, IReadOnlyList<ModelFile> Files, JsonNode? Defaults = null, DirectoryInfo? Workspace = null, DirectoryInfo? Folder = null)
{
    /// <summary>"name@version", as the record has it.</summary>
    public string Id => IdOf(Name, Version);

    public static string IdOf(string name, int version) => $"{name}@{version}";

    /// <summary>Whether two hold the same files, under the same names: a worker knows a model by its files, whichever pool named it.</summary>
    public bool SameFiles(ModelFiles other) =>
        Files.Select(file => file.Sha256).Order(StringComparer.Ordinal).SequenceEqual(other.Files.Select(file => file.Sha256).Order(StringComparer.Ordinal))
        && string.Equals(Folder?.FullName, other.Folder?.FullName, StringComparison.Ordinal);
}

/// <summary>A file of a model version: its role, where it is on this machine (in the version's <see cref="ModelFiles.Folder"/>, under its name, when it has one) and its sha256.</summary>
public sealed record ModelFile(string Role, FileInfo Path, string Sha256);

/// <summary>
/// A file a model of a plugin is made of: its role, a few plain words on what it is, for people adding a model, whether the
/// plugin needs it, and patterns of file names that recognise it. A pattern holds * for any run of characters and ? for
/// one, case ignored; one without a / is matched against the file's name, one with a / against its path in the repository.
/// </summary>
public sealed record FileRole(string Role, string About, bool Required, IReadOnlyList<string> Patterns);

/// <summary>
/// A public model on Hugging Face that a plugin runs: a name for it on a shelf, a few plain words on what it is good for and
/// how big it is, its repository there, and the path in it of the file that plays each role.
/// </summary>
public sealed record SuggestedModel(string Name, string About, string Repo, IReadOnlyDictionary<string, string> Files);

/// <summary>A plugin's failure. Final unless <see cref="Retryable"/>: it would fail the same way on every machine, and GPU time is dear.</summary>
public sealed class PluginException(string message, string? code = null, bool retryable = false) : Exception(message)
{
    public string? Code { get; } = code;
    public bool Retryable { get; } = retryable;
}

public static class PluginNames
{
    /// <summary>A plugin's name, from its class: <c>StableDiffusionCppPlugin</c> is "stable-diffusion-cpp", <c>TestPlugin</c> is "test".</summary>
    public static string Of(IPlugin plugin)
    {
        var type = plugin.GetType().Name;
        if (type.EndsWith("Plugin", StringComparison.Ordinal) && type.Length > "Plugin".Length) type = type[..^"Plugin".Length];
        var name = new StringBuilder();
        foreach (var character in type)
        {
            if (char.IsUpper(character) && name.Length > 0) name.Append('-');
            name.Append(char.ToLowerInvariant(character));
        }
        return name.ToString();
    }
}
