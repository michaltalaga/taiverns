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

    /// <summary>Whether this machine can run the plugin at all. A plugin that can't is not reported to the server.</summary>
    bool CanRunOn(Machine machine);

    /// <summary>Why this machine can't run the plugin, in a few words for the person setting the peon up, where <see cref="CanRunOn"/> says it can't.</summary>
    string WhyNotOn(Machine machine) => "it can't run on this machine";

    /// <summary>Loads a model before its first job. The worker unloads the model loaded before, whichever plugin holds it, first.</summary>
    Task LoadAsync(ModelFiles model, CancellationToken cancellation);

    /// <summary>
    /// Runs a job. Throw <see cref="PluginException"/> for a failure, final unless it says another attempt may succeed;
    /// any other exception fails the job for good. Throw <see cref="OperationCanceledException"/> once the context's
    /// cancellation is requested.
    /// </summary>
    Task<JobResult> RunAsync(Job job, IJobContext context);

    void Unload();
}

/// <summary>A job leased to the worker, with its input files already in the cache, in the job's order, each named by its sha256.</summary>
public sealed record Job(string Id, string Kind, JsonNode? Input, IReadOnlyList<FileInfo> Files, ModelFiles? Model, int Attempt, DateTimeOffset? DeadlineAt)
{
    /// <summary>The input file whose sha256 is <paramref name="sha256"/>, as an input names one of the job's files; null when the job has none.</summary>
    public FileInfo? FileWithHash(string sha256) => Files.FirstOrDefault(file => file.Name == sha256);
}

/// <summary>What a plugin hands back: the kind's own output, its output files, and what the record needs to replay the run.</summary>
public sealed record JobResult(JsonNode? Output, IReadOnlyList<FileInfo> Files, long? Seed = null, JsonNode? Parameters = null);

/// <summary>A job's surroundings while it runs.</summary>
public interface IJobContext
{
    /// <summary>Requested when the job is cancelled, times out, or is no longer this worker's.</summary>
    CancellationToken Cancellation { get; }

    /// <summary>An empty folder of the attempt's own, for its output files.</summary>
    DirectoryInfo WorkDirectory { get; }

    /// <summary>
    /// Reports progress. The quest giver hears every stage, in order, each with the last progress reported in it: a report
    /// that begins another stage goes at once, and within a stage the next heartbeat carries the latest, so steps in between
    /// may be skipped. A stage is a part of the work, which changes a few times in a job, not at every step.
    /// </summary>
    void Report(Progress progress);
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
