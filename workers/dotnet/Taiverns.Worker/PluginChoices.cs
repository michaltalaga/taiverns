using System.Security.Cryptography;
using System.Text.Json;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker;

/// <summary>
/// Where the peon keeps what it keeps on a machine: its key (<c>worker.json</c>), the plugins turned on (<c>plugins.json</c>),
/// its model cache, and its plugins' engines (<c>engines</c>), for every copy of the worker that shares it. That is
/// <c>taiverns</c> in the user's local application data, or the folder <c>TAIVERNS_HOME</c> names, for a second peon on one
/// machine or a peon tried apart from the machine's own.
/// </summary>
public static class WorkerHome
{
    public const string Variable = "TAIVERNS_HOME";

    public static DirectoryInfo Folder { get; } = Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } home
        ? new DirectoryInfo(Path.GetFullPath(home))
        : new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "taiverns"));
}

/// <summary>
/// A plugin turned on: its name, and the build of its engine, where the person chose one other than the machine's own
/// (<see cref="Build"/>), or a build of their own in a folder (<see cref="Engine"/>); and, for an engine with updates of its own, the
/// release it uses (<see cref="Release"/>).
/// </summary>
public sealed record ChosenPlugin(string Name, string? Build = null, string? Engine = null, PublishedEngine? Release = null);

/// <summary>
/// The plugins a machine turns on, kept so that <c>taiverns worker</c> alone starts them again (CONTEXT.md, decision 48).
/// The peon's page and <c>taiverns worker plugin on|off</c> change it, and so does <c>--plugin</c>, which turns on exactly the
/// plugins it names. It is kept apart from the key, so that joining or pairing again keeps it. A plugin with an engine is
/// saved as on once its engine is on the machine. No file at all means nobody has chosen yet: the first start asks.
/// </summary>
public sealed record PluginChoices(IReadOnlyList<ChosenPlugin> On)
{
    public static FileInfo DefaultFile => new(Path.Combine(WorkerHome.Folder.FullName, "plugins.json"));

    public static PluginChoices None { get; } = new([]);

    private const int RevisionLength = 16;

    /// <summary>The choices saved in the file; null when there is none. Throws <see cref="InvalidDataException"/> for a file that isn't one.</summary>
    public static PluginChoices? Load(FileInfo file)
    {
        string text;
        try { text = File.ReadAllText(file.FullName); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        try { return JsonSerializer.Deserialize<PluginChoices>(text, Wire.Json) is { On: not null } choices ? choices : throw new JsonException("It holds no list of plugins."); }
        catch (JsonException error) { throw new InvalidDataException($"{file.FullName} isn't a list of plugins turned on ({error.Message}). Delete it to choose again."); }
    }

    /// <summary>Saves the choices in place of what the file held.</summary>
    public void Save(FileInfo file)
    {
        file.Directory?.Create();
        var partial = new FileInfo($"{file.FullName}.partial");
        File.WriteAllText(partial.FullName, JsonSerializer.Serialize(this, new JsonSerializerOptions(Wire.Json) { WriteIndented = true }));
        partial.MoveTo(file.FullName, overwrite: true);
    }

    public ChosenPlugin? Of(string name) => On.FirstOrDefault(plugin => plugin.Name == name);

    public bool IsOn(string name) => Of(name) is not null;

    /// <summary>
    /// What stands for how a plugin is chosen now: the same for the same choice, another once it changes. A change made with the
    /// one a page showed is refused where another has come before it (CONTEXT.md, decision 84).
    /// </summary>
    public string RevisionOf(string name) => Of(name) is { } plugin ? Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plugin, Wire.Json)))[..RevisionLength] : "off";

    /// <summary>These choices with the plugin turned on, with its engine as given, in place of any choice of it before.</summary>
    public PluginChoices With(ChosenPlugin plugin) => new(On.Where(other => other.Name != plugin.Name).Append(plugin).OrderBy(other => other.Name, StringComparer.Ordinal).ToList());

    public PluginChoices Without(string name) => new(On.Where(plugin => plugin.Name != name).ToList());

    /// <summary>Exactly these plugins on, as <c>--plugin</c> says, each keeping the engine chosen for it before.</summary>
    public PluginChoices Exactly(IEnumerable<string> names) => new(names.Distinct().Order(StringComparer.Ordinal).Select(name => Of(name) ?? new ChosenPlugin(name)).ToList());

    /// <summary>Whether two choices turn on the same plugins with the same engines.</summary>
    public bool SameAs(PluginChoices? other) => other is not null && On.OrderBy(plugin => plugin.Name, StringComparer.Ordinal).SequenceEqual(other.On.OrderBy(plugin => plugin.Name, StringComparer.Ordinal));
}
