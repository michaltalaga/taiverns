using System.IO.Compression;

namespace Taiverns.Worker.Plugins.Bloodshot;

/// <summary>
/// The folder one film is made in: Bloodshot's source with the film's files over it, the film's program once built, and the film.
/// It is made anew for each film, always in one place, as the compiler keeps what it compiled by the path it was in, and all of it
/// goes once the film is done.
/// </summary>
internal sealed class FilmFolder(DirectoryInfo root)
{
    /// <summary>The names in it, which a sandbox gives other paths.</summary>
    public const string SourceName = "bloodshot", VideoName = "film.mp4";

    /// <summary>The most a film's files may take unpacked, and how many they may be.</summary>
    internal const long MostBytes = 4L << 30;

    internal const int MostFiles = 20_000;

    /// <summary>Where a film's own files go in Bloodshot's folder: films and their code, and what they show and play.</summary>
    private static readonly string[] Places = ["src/examples/", "assets/"];

    /// <summary>The names Windows keeps for its devices in every folder, whatever comes after a dot.</summary>
    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase) { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

    public DirectoryInfo Root { get; } = root;

    public DirectoryInfo Source { get; } = new(Path.Combine(root.FullName, SourceName));

    public FileInfo Video { get; } = new(Path.Combine(root.FullName, VideoName));

    /// <summary>Makes the folder: a copy of Bloodshot's source, with the files of the film's zip over it; null for a film of Bloodshot's own.</summary>
    public void Fill(DirectoryInfo bloodshot, FileInfo? zip, CancellationToken cancellation)
    {
        Clear();
        Copy(bloodshot, Source, cancellation);
        // The compiler keeps nothing inside a git checkout, and looks for one upwards from the source: a person may keep their whole home in git.
        Source.CreateSubdirectory(".git");
        if (zip is not null) Unpack(zip, cancellation);
    }

    public void Clear()
    {
        if (Directory.Exists(Root.FullName)) Root.Delete(recursive: true);
    }

    /// <summary>
    /// The film made, once its program has ended. The program could write anything in the folder: a link in the film's place would
    /// have the peon hand over the file it leads to, one the program itself can't read, so only a file of the folder's own is taken.
    /// </summary>
    public FileInfo? MadeVideo()
    {
        Video.Refresh();
        return Video is { Exists: true, Length: > 0, LinkTarget: null } && (Video.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) == 0 ? Video : null;
    }

    private static void Copy(DirectoryInfo from, DirectoryInfo to, CancellationToken cancellation)
    {
        to.Create();
        foreach (var file in from.EnumerateFiles())
        {
            cancellation.ThrowIfCancellationRequested();
            file.CopyTo(Path.Combine(to.FullName, file.Name));
        }
        foreach (var folder in from.EnumerateDirectories()) Copy(folder, new DirectoryInfo(Path.Combine(to.FullName, folder.Name)), cancellation);
    }

    private void Unpack(FileInfo zip, CancellationToken cancellation)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zip.FullName);
            var files = archive.Entries.Where(entry => !entry.FullName.EndsWith('/')).ToList();
            if (files.Count > MostFiles) throw Fields.Invalid($"The film's zip has {files.Count} files: {MostFiles} at most.");
            var left = MostBytes;
            foreach (var entry in files)
            {
                cancellation.ThrowIfCancellationRequested();
                var target = Target(entry.FullName);
                target.Directory!.Create();
                using var packed = entry.Open();
                using var file = target.Create();
                left -= CopyAtMost(packed, file, left);
            }
        }
        catch (InvalidDataException error) { throw Fields.Invalid($"The todo's file isn't a zip that can be read: {error.Message}"); }
    }

    /// <summary>Where a file of the zip goes. Refuses a path outside the places a film's files have, whichever way it leads there, and names some system reads as something else.</summary>
    private FileInfo Target(string path)
    {
        var names = path.Split('/');
        if (!Places.Any(place => path.StartsWith(place, StringComparison.Ordinal)) || names.Any(Unusable))
            throw Fields.Invalid($"The film's zip has a file where none of a film's goes: {path}. Its paths are as in Bloodshot's own folder: the film's code under src/examples/, such as src/examples/studies/my_film.blood, and its pictures and sounds under assets/.");
        return new FileInfo(Path.Combine([Source.FullName, .. names]));
    }

    private static bool Unusable(string name) =>
        name is "" or "." or ".." || name.EndsWith('.') || name.EndsWith(' ') || name.Any(character => character is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(character)) || Devices.Contains(name.Split('.')[0].TrimEnd());

    /// <summary>Copies what a file of the zip unpacks to, whatever size the zip says it has, and gives how much it was.</summary>
    private static long CopyAtMost(Stream from, Stream to, long most)
    {
        var buffer = new byte[81_920];
        var copied = 0L;
        while (from.Read(buffer) is > 0 and var read)
        {
            copied += read;
            if (copied > most) throw Fields.Invalid($"The film's zip unpacks to more than {Engines.Words.Bytes(MostBytes)}.");
            to.Write(buffer, 0, read);
        }
        return copied;
    }
}
