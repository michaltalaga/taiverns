using System.IO.Compression;
using System.Text.Json;
using Taiverns.Client;

namespace Taiverns.Worker.Engines;

/// <summary>How getting an engine goes, for the command line and the peon's page.</summary>
public enum EnginePhase
{
    /// <summary>Not on this machine, and its download waits for a yes: at the command line, or from the peon's page.</summary>
    Waiting,
    Downloading,
    /// <summary>Downloaded and checked against its sha256; being unpacked.</summary>
    Unpacking,
    Ready,
    Failed,
    /// <summary>Its download was turned down at the command line: the plugin stays off until the worker starts again.</summary>
    Declined,
}

/// <summary>
/// Where engine builds are kept: in a folder <c>engines</c> in the peon's home, so that every copy of the worker that shares
/// the home finds them, as it finds the plugins turned on (CONTEXT.md, decision 41). An engine beside the worker's executable,
/// in a folder <c>engines</c> there, is found too. Each build is unpacked into a folder of its own,
/// <c>engines/&lt;plugin&gt;/&lt;release&gt;-&lt;build&gt;</c>, which holds a record of what is in it once it is complete;
/// only then is it found. Archives are downloaded into <c>engines/&lt;plugin&gt;/.downloads</c> by their sha256, resumed where
/// they broke off, checked against their hash, and deleted once unpacked. Installing a release leaves the plugin's other
/// releases where they are: another copy of the worker, of another version, may still load them.
/// </summary>
public sealed class EngineStore(IReadOnlyList<DirectoryInfo> roots)
{
    /// <summary>The record of a complete build, in its folder.</summary>
    public const string Record = "taiverns-engine.json";

    private const string Folder = "engines", Downloads = ".downloads", Unpacking = ".unpacking";

    /// <summary>The engines of a peon whose home is <paramref name="home"/>, run from an executable in <paramref name="executable"/>: those in its home first, where they are downloaded, then those beside the executable.</summary>
    public static EngineStore Of(DirectoryInfo home, DirectoryInfo executable) => new([new DirectoryInfo(Path.Combine(home.FullName, Folder)), new DirectoryInfo(Path.Combine(executable.FullName, Folder))]);

    /// <summary>This peon's: in its home (<see cref="WorkerHome"/>), and beside this executable.</summary>
    public static EngineStore Default { get; } = Of(WorkerHome.Folder, new DirectoryInfo(AppContext.BaseDirectory));

    public IReadOnlyList<DirectoryInfo> Roots { get; } = roots;

    /// <summary>The folder a complete build is in, in any of the roots; null where it isn't.</summary>
    public DirectoryInfo? Find(string plugin, EngineRelease release, EngineBuild build) => Roots.Select(root => FolderOf(root, plugin, release, build)).FirstOrDefault(folder => Holds(folder, release, build));

    /// <summary>
    /// Downloads the build's archives, checks each against its sha256, and unpacks them into the build's folder, in the first
    /// root that can be written. <paramref name="progress"/> hears how many of the build's bytes are on disk, and
    /// <paramref name="unpacking"/> when they all are. A download that breaks off is tried again from where it stopped.
    /// </summary>
    public async Task<DirectoryInfo> InstallAsync(string plugin, EngineRelease release, EngineBuild build, HttpClient http, Action<long> progress, Action unpacking, CancellationToken cancellation, int tries = 3)
    {
        var home = new DirectoryInfo(Path.Combine(WritableRoot().FullName, plugin));
        home.Create();
        using var held = Hold(home);
        var downloads = new DirectoryInfo(Path.Combine(home.FullName, Downloads));
        var files = new List<FileInfo>();
        var done = 0L;
        foreach (var archive in build.Archives)
        {
            var file = new FileInfo(Path.Combine(downloads.FullName, archive.Sha256));
            if (!file.Exists)
            {
                var partial = new FileInfo(file.FullName + ".partial");
                progress(done + (partial.Exists ? partial.Length : 0));
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        var before = done;
                        await Client.Downloads.FetchAsync(http, () => Request(archive.Url), archive.Sha256, file, cancellation, bytes => progress(before + bytes));
                        break;
                    }
                    catch (InvalidDataException) { throw new EngineException($"{archive.Url} didn't have the sha256 the plugin names for it: it may have been replaced. The bytes were thrown away."); }
                    catch (Exception error) when (attempt < tries && (error is HttpRequestException or IOException || error is TaivernsException { Status: >= System.Net.HttpStatusCode.InternalServerError }) && !cancellation.IsCancellationRequested) { }
                    catch (TaivernsException refused) { throw new EngineException($"{archive.Url} answered {(int)refused.Status} ({refused.Status})."); }
                }
                file.Refresh();
            }
            files.Add(file);
            done += archive.Size;
            progress(done);
        }

        unpacking();
        var folder = FolderOf(home.Parent!, plugin, release, build);
        var unpacked = new DirectoryInfo(folder.FullName + Unpacking);
        if (unpacked.Exists) unpacked.Delete(recursive: true);
        unpacked.Create();
        foreach (var file in files) await Task.Run(() => ZipFile.ExtractToDirectory(file.FullName, unpacked.FullName, overwriteFiles: true), cancellation);
        await File.WriteAllTextAsync(Path.Combine(unpacked.FullName, Record), JsonSerializer.Serialize(new BuildRecord(release.Tag, build.Name, build.Archives.Select(archive => archive.Sha256).ToList()), Wire.Json), cancellation);
        if (folder.Exists) folder.Delete(recursive: true);
        unpacked.MoveTo(folder.FullName);
        foreach (var file in files) file.Delete();
        RemoveLeftovers(home);
        return new DirectoryInfo(folder.FullName);
    }

    /// <summary>How many of the build's bytes are on the machine already: from a download that broke off, or archives not unpacked yet.</summary>
    public long Downloaded(string plugin, EngineBuild build) => build.Archives.Sum(archive => Roots.Max(root =>
    {
        var file = new FileInfo(Path.Combine(root.FullName, plugin, Downloads, archive.Sha256));
        var partial = new FileInfo(file.FullName + ".partial");
        return file.Exists ? archive.Size : partial.Exists ? partial.Length : 0;
    }));

    /// <summary>The first root a file can be written in.</summary>
    public DirectoryInfo WritableRoot()
    {
        foreach (var root in Roots)
        {
            try
            {
                root.Create();
                var probe = Path.Combine(root.FullName, $".writable-{Guid.NewGuid():N}");
                File.WriteAllBytes(probe, []);
                File.Delete(probe);
                return root;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        throw new EngineException($"There is nowhere to put the engine: none of {string.Join(", ", Roots.Select(root => root.FullName))} can be written.");
    }

    private static DirectoryInfo FolderOf(DirectoryInfo root, string plugin, EngineRelease release, EngineBuild build) => new(Path.Combine(root.FullName, plugin, $"{release.Tag}-{build.Name}"));

    private static bool Holds(DirectoryInfo folder, EngineRelease release, EngineBuild build) => ReadRecord(folder) is { } record && record.Release == release.Tag && record.Build == build.Name && record.Archives.SequenceEqual(build.Archives.Select(archive => archive.Sha256));

    private static BuildRecord? ReadRecord(DirectoryInfo folder)
    {
        try { return JsonSerializer.Deserialize<BuildRecord>(File.ReadAllText(Path.Combine(folder.FullName, Record)), Wire.Json); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Holds the plugin's engines while one is installed, so that two peons on the machine don't write the same files.</summary>
    private static FileStream Hold(DirectoryInfo home)
    {
        try { return new FileStream(Path.Combine(home.FullName, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { throw new EngineException($"Another peon on this machine is getting an engine into {home.FullName} now: try again once it's done."); }
    }

    private static HttpRequestMessage Request(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd($"taiverns-worker/{TaivernsWorker.Version}");
        return request;
    }

    /// <summary>Takes away what is left of unpacking that broke off: while the lock is held, nothing else is unpacked there.</summary>
    private static void RemoveLeftovers(DirectoryInfo home)
    {
        foreach (var folder in home.EnumerateDirectories($"*{Unpacking}"))
        {
            try { folder.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>What a build's folder holds, written once it is complete.</summary>
    private sealed record BuildRecord(string Release, string Build, IReadOnlyList<string> Archives);
}
