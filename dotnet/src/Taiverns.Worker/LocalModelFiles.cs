using System.Text.Json;
using Taiverns.Client;

namespace Taiverns.Worker;

/// <summary>
/// Model files already on the machine, in folders the person names (<c>--models</c>), which the peon uses where it would
/// download a file of the same sha256 (DESIGN.md, "The peon's cache"; CONTEXT.md, decision 42). The folders are looked
/// through only for a file the cache lacks, and only files of its size are hashed, each once: what was hashed is kept in an
/// index, by path, size and last write time, so that a file that changes is hashed again. The files stay the person's: the
/// cache never moves, touches or evicts them, and they don't count against its budget.
/// </summary>
public sealed class LocalModelFiles
{
    private readonly FileInfo indexFile;
    private readonly Action<string> log;
    private readonly SemaphoreSlim finding = new(1, 1);
    private readonly Lock gate = new();
    private Dictionary<string, IndexedFile>? index;

    /// <param name="indexFile">Where the hashes found are kept, outside the folders, which are the person's.</param>
    public LocalModelFiles(IReadOnlyList<DirectoryInfo> folders, FileInfo indexFile, Action<string>? log = null)
    {
        Folders = folders;
        this.indexFile = indexFile;
        this.log = log ?? (_ => { });
    }

    public IReadOnlyList<DirectoryInfo> Folders { get; }

    /// <summary>The file of this sha256 and size in the folders, hashing first those of the size that aren't hashed yet; null when none is it.</summary>
    public async Task<FileInfo?> FindAsync(string sha256, long size, CancellationToken cancellation)
    {
        await finding.WaitAsync(cancellation);
        try
        {
            var candidates = Candidates(size);
            // A file hashed before, and unchanged since, answers without hashing.
            if (candidates.FirstOrDefault(file => Indexed(file) is { } known && known.Sha256 == sha256) is { } found) return found;
            foreach (var file in candidates.Where(file => Indexed(file) is null))
                if (await HashAsync(file, cancellation) == sha256) return file;
            return null;
        }
        finally
        {
            finding.Release();
        }
    }

    /// <summary>A file's sha256, from the index when the file is unchanged since it was hashed, else hashed now and remembered.</summary>
    public async Task<string> Sha256Async(FileInfo file, CancellationToken cancellation)
    {
        await finding.WaitAsync(cancellation);
        try
        {
            file.Refresh();
            return Indexed(file)?.Sha256 ?? await HashAsync(file, cancellation);
        }
        finally
        {
            finding.Release();
        }
    }

    private async Task<string> HashAsync(FileInfo file, CancellationToken cancellation)
    {
        log($"Hashing {file.FullName} ({file.Length} bytes), which may be a model file the peon needs.");
        var hash = await Api.Sha256Async(file, cancellation);
        file.Refresh();
        Remember(new IndexedFile(file.FullName, file.Length, file.LastWriteTimeUtc, hash));
        return hash;
    }

    /// <summary>The sha256 of the files hashed so far that are still there, unchanged, as the pools hear of them with the cache's.</summary>
    public IReadOnlyList<string> Known()
    {
        lock (gate) return Index().Values.Where(Unchanged).Select(file => file.Sha256).Distinct().ToList();
    }

    /// <summary>The files of the size in the folders, each once, however the folders overlap.</summary>
    private List<FileInfo> Candidates(long size)
    {
        var walk = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        return Folders.Where(folder => folder.Exists)
            .SelectMany(folder => folder.EnumerateFiles("*", walk))
            .Where(file => file.Length == size)
            .DistinctBy(file => file.FullName)
            .ToList();
    }

    private IndexedFile? Indexed(FileInfo file)
    {
        lock (gate) return Index().TryGetValue(file.FullName, out var known) && known.Size == file.Length && known.LastWriteUtc == file.LastWriteTimeUtc ? known : null;
    }

    private void Remember(IndexedFile file)
    {
        lock (gate)
        {
            var known = Index();
            known[file.Path] = file;
            // The index keeps only what is still there: a file deleted or changed would be hashed again anyway.
            var kept = known.Values.Where(Unchanged).OrderBy(entry => entry.Path, StringComparer.Ordinal).ToList();
            indexFile.Directory?.Create();
            var temporary = indexFile.FullName + ".new";
            File.WriteAllText(temporary, JsonSerializer.Serialize(kept, Json));
            File.Move(temporary, indexFile.FullName, overwrite: true);
        }
    }

    private Dictionary<string, IndexedFile> Index()
    {
        if (index is not null) return index;
        List<IndexedFile>? saved = null;
        try
        {
            if (indexFile.Exists) saved = JsonSerializer.Deserialize<List<IndexedFile>>(File.ReadAllText(indexFile.FullName), Json);
        }
        // An index that can't be read costs only hashing again.
        catch (Exception error) when (error is JsonException or IOException) { }
        return index = (saved ?? []).Where(file => file is { Path: not null, Sha256: not null }).ToDictionary(file => file.Path);
    }

    private static bool Unchanged(IndexedFile file)
    {
        var now = new FileInfo(file.Path);
        return now.Exists && now.Length == file.Size && now.LastWriteTimeUtc == file.LastWriteUtc;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed record IndexedFile(string Path, long Size, DateTime LastWriteUtc, string Sha256);
}
