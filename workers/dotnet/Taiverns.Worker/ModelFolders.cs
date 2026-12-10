using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Taiverns.Worker;

/// <summary>A file of a model version to put in the version's folder: its path there, its sha256 and size, and the file on this machine, in the cache or among the machine's own.</summary>
public sealed record NamedFile(string Path, string Sha256, long Size, FileInfo File);

/// <summary>A version's names that the peon can't lay out: a path outside the folder, or one Windows can't hold. The server refuses them, so they would fail the same on every peon.</summary>
public sealed class BadModelPathException(string message) : Exception(message);

/// <summary>
/// The folders of the model versions whose files have names (CONTEXT.md, decision 54; DESIGN.md, "The peon's cache"): each
/// version's files under their paths, in a folder of the cache's own, so that files that find each other by name, such as
/// an ONNX network and its weights, load as they are, while the cache keeps one file per sha256.
/// <list type="bullet">
/// <item>A folder holds a hard link to each file, which takes no room, and a copy only where a link can't be made, as for a
/// file of the machine's own on another volume. A copy counts against the cache's budget, and goes, least recently used
/// first, when room is needed. Never a symbolic link: a program that follows one to find the files beside it would find
/// files named by their hashes.</item>
/// <item>A version whose files are all the machine's own, each under its path in one folder, is read from that folder as
/// it is, with no links: the person's files are never copied for nothing.</item>
/// <item>A folder is named by its files' paths and hashes, so the same files under the same names, whichever tAIvern names
/// them, are one folder, made once. Its record beside it (<c>folders/&lt;id&gt;.json</c>), written last, says what each of
/// its files is; a folder without one is made again.</item>
/// <item>A folder goes with any of the cache's files it holds, when the cache lets that file go, since its link would keep
/// the file's bytes on the disk; and once a file of the machine's own that it links to is gone, for the same reason.</item>
/// </list>
/// </summary>
public sealed partial class ModelCache
{
    private readonly Func<FileInfo, string, bool> link;

    /// <summary>Where the versions' folders are: in the cache's folder, so that a link to a file of the cache is on its volume.</summary>
    public DirectoryInfo Folders => new(Path.Combine(folder.FullName, "folders"));

    /// <summary>
    /// The folder of a version's files under their paths, made from <paramref name="files"/>, which must be whole: never a
    /// download still under way. Room for a copy is made as for a download, never at the cost of <paramref name="keep"/>.
    /// </summary>
    /// <exception cref="BadModelPathException">A path that would leave the folder, or that Windows can't hold.</exception>
    /// <exception cref="CacheFullException">A copy that doesn't fit in the budget.</exception>
    public async Task<DirectoryInfo> LayOutAsync(IReadOnlyList<NamedFile> files, IReadOnlySet<string> keep, CancellationToken cancellation)
    {
        var problems = ModelFilePaths.Problems(files.Select(file => file.Path).ToList());
        if (problems.Select((problem, index) => (problem, index)).FirstOrDefault(found => found.problem is not null) is ({ } problem, var at)) throw new BadModelPathException($"The model's file {files[at].Path} can't be put in its folder: {problem}.");
        foreach (var file in files)
            if (file.File.Name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) || (IsEntry(file.File) && !IsComplete(file.File))) throw new InvalidOperationException($"{file.File.FullName} isn't a whole file: a model's folder holds only whole ones.");

        if (InPlace(files) is { } asItIs) return asItIs;
        var id = FolderId(files);
        var made = new DirectoryInfo(Path.Combine(Folders.FullName, id));
        using var held = await HoldAsync(Path.Combine(Folders.FullName, id + ".lock"), cancellation);
        lock (gate) SweepFolders(keep);
        if (ReadRecord(id) is { } record && Whole(made, record, files) && record.Files.All(Linked))
        {
            Touch(RecordFile(id));
            return made;
        }
        lock (gate) DeleteFolder(id);
        made.Create();
        var kept = new List<FolderFile>();
        foreach (var file in files)
        {
            var target = new FileInfo(Path.Combine(made.FullName, file.Path.Replace('/', Path.DirectorySeparatorChar)));
            target.Directory!.Create();
            var own = IsEntry(file.File) ? null : file.File.FullName;
            if (link(file.File, target.FullName))
            {
                kept.Add(new FolderFile(file.Path, file.Sha256, file.Size, Copied: false, own));
                continue;
            }
            MakeRoom(null, file.Size, keep);
            await CopyAsync(file.File, target, cancellation);
            kept.Add(new FolderFile(file.Path, file.Sha256, file.Size, Copied: true, own));
        }
        WriteRecord(id, new FolderRecord(kept));
        Touch(RecordFile(id));
        return made;
    }

    /// <summary>The bytes the folders' copies take.</summary>
    private long CopiedBytes() => FolderRecords().Sum(folder => folder.Record.CopiedBytes);

    /// <summary>A version whose files are all the machine's own, each at its path in one folder: that folder, which is read as it is.</summary>
    private DirectoryInfo? InPlace(IReadOnlyList<NamedFile> files)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? root = null;
        foreach (var file in files)
        {
            if (IsEntry(file.File)) return null;
            var tail = Path.DirectorySeparatorChar + file.Path.Replace('/', Path.DirectorySeparatorChar);
            var full = file.File.FullName;
            if (!full.EndsWith(tail, comparison)) return null;
            var at = full[..^tail.Length];
            if (root is not null && !string.Equals(root, at, comparison)) return null;
            root = at;
        }
        return root is null ? null : new DirectoryInfo(root + Path.DirectorySeparatorChar);
    }

    /// <summary>Whether a folder holds each of <paramref name="files"/> as its record says, at its size.</summary>
    private static bool Whole(DirectoryInfo made, FolderRecord record, IReadOnlyList<NamedFile> files) =>
        record.Files.Count == files.Count
        && files.All(file => record.Files.Any(kept => kept.Path == file.Path && kept.Sha256 == file.Sha256))
        && record.Files.All(kept => new FileInfo(Path.Combine(made.FullName, kept.Path.Replace('/', Path.DirectorySeparatorChar))) is { Exists: true } there && there.Length == kept.Size);

    /// <summary>A folder's name: the first 64 bits of the sha256 of its files' paths and hashes, so the same files under the same names make one folder.</summary>
    private static string FolderId(IReadOnlyList<NamedFile> files)
    {
        var text = string.Concat(files.OrderBy(file => file.Path, StringComparer.Ordinal).Select(file => $"{file.Path}\n{file.Sha256}\n"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    /// <summary>Whether a file is one of the cache's own, by its sha256, rather than one of the machine's.</summary>
    private bool IsEntry(FileInfo file) => string.Equals(file.DirectoryName, folder.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Whether a file a folder links to is still where it was, in the cache or among the machine's own: a link to one that went keeps bytes nobody counts.</summary>
    private bool Linked(FolderFile file) => file.Copied || File.Exists(file.Own ?? PathOf(file.Sha256).FullName);

    /// <summary>
    /// Takes away the folders that link to a file that is gone, whose link alone would keep its bytes on the disk, unless
    /// one holds a file in <paramref name="keep"/>; and the folders a layout that broke off left without a record.
    /// </summary>
    private void SweepFolders(IReadOnlySet<string> keep)
    {
        foreach (var made in FolderRecords())
            if (!made.Record.Files.Any(file => keep.Contains(file.Sha256)) && !made.Record.Files.All(Linked)) DeleteFolder(made.Id);
        foreach (var left in Folders.Exists ? Folders.EnumerateDirectories() : [])
        {
            if (RecordFile(left.Name).Exists) continue;
            using var held = TryHold(Path.Combine(Folders.FullName, left.Name + ".lock"));
            if (held is not null && !RecordFile(left.Name).Exists) DeleteFolder(left.Name);
        }
    }

    /// <summary>A folder with its record, and its last use: its record's last write.</summary>
    private sealed record MadeFolder(string Id, FolderRecord Record, DateTime Used);

    /// <summary>Each folder that has its record.</summary>
    private List<MadeFolder> FolderRecords()
    {
        var folders = Folders;
        if (!folders.Exists) return [];
        var made = new List<MadeFolder>();
        foreach (var file in folders.EnumerateFiles("*.json"))
            if (ReadRecord(Path.GetFileNameWithoutExtension(file.Name)) is { } record) made.Add(new MadeFolder(Path.GetFileNameWithoutExtension(file.Name), record, file.LastWriteTimeUtc));
        return made;
    }

    /// <summary>A lock file, held at once, or null while another process holds it.</summary>
    private static FileStream? TryHold(string lockFile)
    {
        try { return new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { return null; }
    }

    /// <summary>Deletes a folder and its record, the record first, so that a folder left half deleted is made again. False when a file of it is held open, as by a model loaded in another process.</summary>
    private bool DeleteFolder(string id)
    {
        try
        {
            var record = RecordFile(id);
            if (record.Exists) record.Delete();
            var made = new DirectoryInfo(Path.Combine(Folders.FullName, id));
            if (made.Exists) made.Delete(recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private FileInfo RecordFile(string id) => new(Path.Combine(Folders.FullName, id + ".json"));

    private FolderRecord? ReadRecord(string id)
    {
        try
        {
            var file = RecordFile(id);
            return file.Exists ? JsonSerializer.Deserialize<FolderRecord>(File.ReadAllText(file.FullName), RecordJson) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void WriteRecord(string id, FolderRecord record)
    {
        var file = RecordFile(id);
        var temporary = file.FullName + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(record, RecordJson));
        File.Move(temporary, file.FullName, overwrite: true);
    }

    private static async Task CopyAsync(FileInfo source, FileInfo target, CancellationToken cancellation)
    {
        await using (var from = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var to = new FileStream(target.FullName, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            await from.CopyToAsync(to, 1 << 20, cancellation);
    }

    /// <summary>A hard link at <paramref name="at"/> to <paramref name="file"/>: false where the system makes none, as across volumes, or on a file system without them.</summary>
    internal static bool HardLink(FileInfo file, string at)
    {
        if (OperatingSystem.IsWindows()) return CreateHardLink(at, file.FullName, 0);
        // The C library by its plain name, as macOS and musl have it, else by glibc's, whose libc.so may be only a linker script.
        try { return Link(file.FullName, at) == 0; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
        try { return GlibcLink(file.FullName, at) == 0; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string link, string target, nint attributes);

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string target, string link);

    [LibraryImport("libc.so.6", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int GlibcLink(string target, string link);

    private static readonly JsonSerializerOptions RecordJson = new(JsonSerializerDefaults.Web);

    /// <summary>What a folder holds: each file by its path, and whether it is a copy, or a link to the machine's own file at <see cref="Own"/>.</summary>
    private sealed record FolderFile(string Path, string Sha256, long Size, bool Copied, string? Own);

    private sealed record FolderRecord(List<FolderFile> Files)
    {
        public long CopiedBytes => Files.Where(file => file.Copied).Sum(file => file.Size);
    }
}
