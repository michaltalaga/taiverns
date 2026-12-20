using System.Formats.Tar;
using System.IO.Compression;

namespace Taiverns.Worker.Engines;

/// <summary>
/// Unpacks an engine's archive into a build's folder: a zip (a NuGet package is one too), or a tar compressed with gzip, as
/// engines publish for Linux and macOS; told apart by their first bytes, since a download is kept by its sha256, without
/// its name. The whole archive as it is, or only the files the build takes from it (<see cref="EngineFiles"/>), each under
/// its own name in the folder it goes to. A link in a tar to a file taken with it is made again beside it, as a link where
/// the system allows one, or else as a copy.
/// </summary>
internal static class EngineArchives
{
    public static void Unpack(FileInfo archive, IReadOnlyList<EngineFiles>? take, DirectoryInfo into)
    {
        using var stream = archive.OpenRead();
        Span<byte> start = stackalloc byte[2];
        var read = stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        stream.Position = 0;
        if (read == 2 && start[0] == 0x1F && start[1] == 0x8B)
        {
            using var tar = new GZipStream(stream, CompressionMode.Decompress);
            if (take is null) TarFile.ExtractToDirectory(tar, into.FullName, overwriteFiles: true);
            else UnpackTar(tar, take, into);
        }
        else
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            if (take is null) zip.ExtractToDirectory(into.FullName, overwriteFiles: true);
            else
                foreach (var entry in zip.Entries.Where(entry => !entry.FullName.EndsWith('/')))
                    if (Target(entry.FullName, take, into) is { } target) entry.ExtractToFile(target, overwrite: true);
        }
    }

    /// <summary>Moves a file a build needs as it is (<see cref="EngineArchive.Keep"/>) to <paramref name="path"/> in its folder, or copies it there where it is needed again.</summary>
    public static void Keep(FileInfo file, string path, DirectoryInfo into, bool copy = false)
    {
        var target = Path.GetFullPath(Path.Combine(into.FullName, path.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(Path.GetFullPath(into.FullName) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new EngineException($"A build keeps a file outside its folder ({path}): the plugin's list of its files is wrong.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (copy) File.Copy(file.FullName, target, overwrite: true);
        else File.Move(file.FullName, target, overwrite: true);
    }

    private static void UnpackTar(Stream tar, IReadOnlyList<EngineFiles> take, DirectoryInfo into)
    {
        var links = new List<(string Path, string To)>();
        using var reader = new TarReader(tar);
        while (reader.GetNextEntry() is { } entry)
        {
            if (Target(entry.Name, take, into) is not { } target) continue;
            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile) entry.ExtractToFile(target, overwrite: true);
            else if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink) links.Add((target, Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileName(entry.LinkName))));
        }
        // A link may name another link, so they are made again in as many rounds as it takes.
        for (var rounds = links.Count; rounds > 0 && links.Count > 0; rounds--)
            links.RemoveAll(link =>
            {
                if (!File.Exists(link.To)) return false;
                if (File.Exists(link.Path)) File.Delete(link.Path);
                try { File.CreateSymbolicLink(link.Path, Path.GetFileName(link.To)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { File.Copy(link.To, link.Path); }
                return true;
            });
    }

    /// <summary>Where a file of the archive goes, if the build takes it: in the folder of the first files it is one of, under its own name.</summary>
    private static string? Target(string entry, IReadOnlyList<EngineFiles> take, DirectoryInfo into)
    {
        var path = entry.Replace('\\', '/');
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (take.FirstOrDefault(files => files.Matches(path)) is not { } taken) return null;
        var folder = Path.GetFullPath(Path.Combine(into.FullName, taken.Into));
        if (!(folder + Path.DirectorySeparatorChar).StartsWith(Path.GetFullPath(into.FullName) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new EngineException($"A build puts files outside its folder ({taken.Into}): the plugin's list of its files is wrong.");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, Path.GetFileName(path));
    }
}
