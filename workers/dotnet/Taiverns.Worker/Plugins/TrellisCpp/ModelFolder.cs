using System.Runtime.InteropServices;

namespace Taiverns.Worker.Plugins.TrellisCpp;

/// <summary>
/// The folder trellis-server reads a model from, each file under its role's name ("ss_flow.gguf"), and a folder beside it
/// for the server's own files (CONTEXT.md, decision 53). The cache names files by their sha256, so the folder holds a link to
/// each of the model's: a hard link where the file is on the folder's drive, as the cache's are, without copying gigabytes;
/// else a symbolic link, which Windows lets a person make only with Developer Mode on. A model whose files are already named
/// so, alone in one folder, is read from there: the peon's folder of a version that names its files so (CONTEXT.md, decision
/// 54), or the machine's own files' folder. Made at load, and deleted at unload: a hard link would keep a file the cache let
/// go of on the disk.
/// </summary>
internal sealed partial class ModelFolder : IDisposable
{
    private readonly DirectoryInfo made;

    private ModelFolder(DirectoryInfo models, DirectoryInfo temp, DirectoryInfo made, bool inPlace)
    {
        Models = models;
        Temp = temp;
        this.made = made;
        InPlace = inPlace;
    }

    /// <summary>The folder of the model's files under their roles' names.</summary>
    public DirectoryInfo Models { get; }

    /// <summary>An empty folder for the server's own files, such as each mesh's picture and GLB on the way.</summary>
    public DirectoryInfo Temp { get; }

    /// <summary>Whether the model is read from the folder its own files are in, with no links.</summary>
    public bool InPlace { get; }

    /// <summary>
    /// The folder for <paramref name="model"/>, in <paramref name="workspace"/>, made afresh. <paramref name="roles"/> are
    /// every role the server knows a file of by name: a folder of the model's own files that holds another of them, which
    /// the model doesn't list, can't be read from in place, since the server would use it.
    /// </summary>
    public static ModelFolder Make(ModelFiles model, DirectoryInfo workspace, IReadOnlyCollection<string> roles)
    {
        var folder = new DirectoryInfo(Path.Combine(workspace.FullName, "model"));
        if (folder.Exists) folder.Delete(recursive: true);
        if (model.Folder is not null && InPlaceFolder(model, roles) is { } named) return new ModelFolder(named, folder.CreateSubdirectory("temp"), folder, inPlace: true);
        var models = folder.CreateSubdirectory("files");
        var temp = folder.CreateSubdirectory("temp");
        try
        {
            var failed = new List<(ModelFile File, string Why)>();
            foreach (var file in model.Files)
            {
                var link = Path.Combine(models.FullName, NameOf(file.Role));
                if (TryHardLink(link, file.Path.FullName, out var why) || TrySymbolicLink(link, file.Path.FullName, ref why)) continue;
                failed.Add((file, why));
            }
            if (failed.Count == 0) return new ModelFolder(models, temp, folder, inPlace: false);
            if (InPlaceFolder(model, roles) is { } own)
            {
                models.Delete(recursive: true);
                return new ModelFolder(own, temp, folder, inPlace: true);
            }
            var (first, reason) = failed[0];
            throw new PluginException($"trellis-server reads a model from a folder of its files under their roles' names, and the peon couldn't link {model.Id}'s {first.Role} ({first.Path.FullName}) into {models.FullName}: {reason} A hard link needs the file on the same drive as the peon's folder; a symbolic link needs Windows' Developer Mode on.", "modelFolder", retryable: true);
        }
        catch
        {
            if (folder.Exists) folder.Delete(recursive: true);
            throw;
        }
    }

    /// <summary>The name trellis-server looks for a role's file by.</summary>
    public static string NameOf(string role) => role + ".gguf";

    /// <summary>
    /// The one folder all the model's files are in, each under its role's name, holding no file of another of
    /// <paramref name="roles"/>; null when there is none such.
    /// </summary>
    internal static DirectoryInfo? InPlaceFolder(ModelFiles model, IReadOnlyCollection<string> roles)
    {
        if (model.Files.Count == 0 || model.Files.Select(file => file.Path.DirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) return null;
        if (model.Files.Any(file => !string.Equals(file.Path.Name, NameOf(file.Role), StringComparison.OrdinalIgnoreCase))) return null;
        var folder = model.Files[0].Path.Directory!;
        var listed = model.Files.Select(file => file.Role).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return roles.Any(role => !listed.Contains(role) && File.Exists(Path.Combine(folder.FullName, NameOf(role)))) ? null : folder;
    }

    public void Dispose()
    {
        try
        {
            made.Refresh();
            if (made.Exists) made.Delete(recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Still open: deleted afresh at the next load.
        }
    }

    private static bool TryHardLink(string link, string target, out string why)
    {
        why = "";
        if (!OperatingSystem.IsWindows())
        {
            why = "hard links are made here on Windows only.";
            return false;
        }
        if (CreateHardLink(link, target, 0)) return true;
        why = $"no hard link ({Marshal.GetLastPInvokeErrorMessage()}).";
        return false;
    }

    private static bool TrySymbolicLink(string link, string target, ref string why)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            why = $"{why} No symbolic link either ({error.Message.TrimEnd('.')}).".Trim();
            return false;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string link, string target, nint attributes);
}
