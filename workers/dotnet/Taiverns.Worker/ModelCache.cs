using Taiverns.Client;

namespace Taiverns.Worker;

/// <summary>The cache is full: the model's files don't fit in the disk budget, even with every other model's files gone.</summary>
public sealed class CacheFullException(string message) : Exception(message);

/// <summary>
/// The worker's model files, by sha256, in one folder (DESIGN.md, "The peon's cache"). A file several models share is
/// kept once. Downloads resume where they broke off, and are checked against their hash. The files stay within a disk
/// budget: when a new one doesn't fit, the least recently used go first, never one the job at hand needs. A file's last
/// use is its last write time, so the cache needs no index besides the folder. A file the machine already has in its
/// <see cref="LocalModelFiles"/> is used where it is, and never downloaded. Several processes may share the folder, the
/// peon and the watchdog that fetches a model ahead for its page, or a command in another terminal: a file is downloaded
/// by one of them at a time, and a file one holds open is never evicted.
/// </summary>
public sealed class ModelCache
{
    private readonly DirectoryInfo folder;
    private readonly Func<DateTime> now;
    private readonly LocalModelFiles? local;
    private readonly Lock gate = new();

    public ModelCache(DirectoryInfo folder, long budgetBytes, Func<DateTime>? now = null, LocalModelFiles? local = null)
    {
        this.folder = folder;
        BudgetBytes = budgetBytes;
        this.now = now ?? (() => DateTime.UtcNow);
        this.local = local;
        folder.Create();
    }

    public long BudgetBytes { get; }

    /// <summary>The bytes the cache holds, broken-off downloads included, and not the machine's own files.</summary>
    public long UsedBytes
    {
        get { lock (gate) return Entries().Sum(file => file.Length); }
    }

    /// <summary>The complete files, by sha256, with those of the machine's own that are known by their hash.</summary>
    public IReadOnlyList<string> Files()
    {
        List<string> own;
        lock (gate) own = Entries().Where(IsComplete).Select(file => file.Name).ToList();
        return own.Concat(local?.Known() ?? []).Distinct().Order(StringComparer.Ordinal).ToList();
    }

    public FileInfo PathOf(string sha256) => new(Path.Combine(folder.FullName, sha256));

    public bool Has(string sha256) => PathOf(sha256).Exists;

    /// <summary>How many of a file's bytes are in the cache: all of them once it is complete, else those of a download that broke off.</summary>
    public long BytesOf(string sha256, long size)
    {
        var path = PathOf(sha256);
        if (path.Exists) return size;
        var partial = new FileInfo(path.FullName + ".partial");
        return partial.Exists ? Math.Min(partial.Length, size) : 0;
    }

    /// <summary>
    /// The file, downloaded first if neither the cache nor the machine's own files have it: from <paramref name="request"/>,
    /// tried again from where it broke off. Files in <paramref name="keep"/> are not evicted to make room. Returns the file
    /// and whether it was downloaded. <paramref name="downloading"/> hears when a download starts, and <paramref name="progress"/>
    /// how many of the file's bytes are on disk as they come. While another process on the machine downloads the same file,
    /// it waits for it.
    /// </summary>
    public async Task<(FileInfo File, bool Downloaded)> EnsureAsync(string sha256, long size, Func<HttpRequestMessage> request, HttpClient http, IReadOnlySet<string> keep, CancellationToken cancellation, int tries = 3, Action<long>? progress = null, Action? downloading = null)
    {
        var path = PathOf(sha256);
        if (path.Exists)
        {
            Touch(path);
            return (path, false);
        }
        if (local is not null && await local.FindAsync(sha256, size, cancellation) is { } own) return (own, false);
        using var held = await HoldAsync(sha256, cancellation);
        path.Refresh();
        if (path.Exists)
        {
            Touch(path);
            return (path, false);
        }
        downloading?.Invoke();
        MakeRoom(sha256, size, keep);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Downloads.FetchAsync(http, request, sha256, path, cancellation, progress);
                break;
            }
            catch (Exception error) when (attempt < tries && error is HttpRequestException or IOException && !cancellation.IsCancellationRequested) { }
        }
        path.Refresh();
        Touch(path);
        return (path, true);
    }

    /// <summary>Marks a file as just used, so that it goes last.</summary>
    public void Touch(string sha256)
    {
        var path = PathOf(sha256);
        if (path.Exists) Touch(path);
    }

    /// <summary>Evicts the least recently used files, but those in <paramref name="keep"/>, until <paramref name="size"/> more bytes fit in the budget.</summary>
    private void MakeRoom(string sha256, long size, IReadOnlySet<string> keep)
    {
        lock (gate)
        {
            var entries = Entries();
            var partial = entries.FirstOrDefault(file => file.Name == sha256 + ".partial");
            var needed = size - (partial?.Length ?? 0);
            var used = entries.Sum(file => file.Length);
            foreach (var file in entries.Where(file => IsComplete(file) && !keep.Contains(file.Name)).OrderBy(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal))
            {
                if (used + needed <= BudgetBytes) break;
                // A file another process holds open, such as the peon's loaded model while a model is fetched ahead, stays.
                var length = file.Length;
                try { file.Delete(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                used -= length;
            }
            if (used + needed > BudgetBytes) throw new CacheFullException($"A file of {size} bytes doesn't fit in the cache's budget of {BudgetBytes} bytes beside the files the job needs.");
        }
    }

    /// <summary>Holds a file's lock while it is downloaded, waiting while another process holds it.</summary>
    private async Task<FileStream> HoldAsync(string sha256, CancellationToken cancellation)
    {
        folder.Create();
        var lockFile = Path.Combine(folder.FullName, sha256 + ".lock");
        while (true)
        {
            try { return new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) { await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation); }
        }
    }

    private void Touch(FileInfo file)
    {
        try { file.LastWriteTimeUtc = now(); } catch (IOException) { }
    }

    private List<FileInfo> Entries()
    {
        folder.Refresh();
        return folder.Exists ? folder.EnumerateFiles().ToList() : [];
    }

    private static bool IsComplete(FileInfo file) => file.Name.Length == 64 && file.Name.All(Uri.IsHexDigit);
}

/// <summary>Plugin versions, compared part by part, numbers as numbers, as the server compares them: "1.10" is newer than "1.9".</summary>
public static class Versions
{
    public static int Compare(string a, string b)
    {
        var left = a.Split('.', '+', '-');
        var right = b.Split('.', '+', '-');
        for (var index = 0; index < Math.Max(left.Length, right.Length); index++)
        {
            var x = index < left.Length ? left[index] : "0";
            var y = index < right.Length ? right[index] : "0";
            var difference = long.TryParse(x, out var xn) && long.TryParse(y, out var yn) ? xn.CompareTo(yn) : string.CompareOrdinal(x, y);
            if (difference != 0) return Math.Sign(difference);
        }
        return 0;
    }
}
