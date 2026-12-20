using System.Text.Json;
using Taiverns.Client;

namespace Taiverns.Worker.Engines;

/// <summary>
/// A Python runtime as a plugin's engine (CONTEXT.md, decision 77), for models that come only as PyTorch research code. It is
/// one folder, the build's: CPython as python-build-standalone builds it, which runs from wherever it is unpacked; the
/// plugin's packages, as wheels, each pinned by its sha256 and installed there by pip, offline (<see cref="PipInstall"/>);
/// and its program's source files. Nothing goes outside the folder: no installer, no PATH, no registry, no package of the
/// user's, and what the program keeps goes in a folder of the plugin's (<see cref="Environment"/>). Deleting the folder
/// takes all of it away.
/// </summary>
public static class PythonRuntime
{
    /// <summary>Where a build keeps its wheels until they are installed, and where python-build-standalone's archives unpack their Python.</summary>
    public const string Packages = "packages", Python = "python";

    /// <summary>The Python of a build's folder, where python-build-standalone's install_only archives put it.</summary>
    public static string Executable(DirectoryInfo folder) => OperatingSystem.IsWindows()
        ? Path.Combine(folder.FullName, Python, "python.exe")
        : Path.Combine(folder.FullName, Python, "bin", "python3");

    /// <summary>
    /// The wheels of a list a plugin carries, as <c>scripts/python-packages.ts</c> pins them for a system, each kept in the
    /// build's packages folder under its own file name, which pip reads its name, version and tags from.
    /// </summary>
    public static IReadOnlyList<EngineArchive> Wheels(Stream list)
    {
        var wheels = JsonSerializer.Deserialize<List<PinnedFile>>(list, Wire.Json) ?? throw new InvalidDataException("The list of wheels is empty.");
        return [.. wheels.Select(wheel => new EngineArchive(new Uri(wheel.Url), wheel.Sha256, wheel.Size, Keep: $"{Packages}/{Uri.UnescapeDataString(wheel.Url[(wheel.Url.LastIndexOf('/') + 1)..])}"))];
    }

    /// <summary>
    /// A program's source files, as <c>scripts/github-files.ts</c> pins them at a commit, each kept under <paramref name="into"/>
    /// at its path in the program's repository.
    /// </summary>
    public static (string Commit, IReadOnlyList<EngineArchive> Files) Source(Stream list, string into)
    {
        var source = JsonSerializer.Deserialize<PinnedSource>(list, Wire.Json) ?? throw new InvalidDataException("The list of source files is empty.");
        return (source.Commit, [.. source.Files.Select(file => new EngineArchive(new Uri(file.Url), file.Sha256, file.Size, Keep: $"{into}/{file.Path}"))]);
    }

    /// <summary>
    /// The variables a runtime's Python runs with, over the peon's own. It reads no packages, settings or startup file of the
    /// user's, and its text goes out as UTF-8, line by line, as it is written. What it and its packages keep goes in
    /// <paramref name="home"/>, a folder of the plugin's: their caches (Hugging Face's, PyTorch's, CUDA's compiled kernels,
    /// Triton's), Blender's settings, temporary files, and what a package writes to the user's own folder, which is
    /// <paramref name="home"/> for it. Hugging Face's libraries download nothing: a model's files come from the peon's cache.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Environment(DirectoryInfo home)
    {
        string In(string name) => Directory.CreateDirectory(Path.Combine(home.FullName, name)).FullName;
        var temp = In("tmp");
        return new Dictionary<string, string>
        {
            // An empty variable counts as one not set.
            ["PYTHONHOME"] = "",
            ["PYTHONPATH"] = "",
            ["PYTHONSTARTUP"] = "",
            ["PYTHONNOUSERSITE"] = "1",
            ["PYTHONUTF8"] = "1",
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONUNBUFFERED"] = "1",
            // A crash in a library's own code prints where Python was, last, in what the peon keeps of its output.
            ["PYTHONFAULTHANDLER"] = "1",
            ["PIP_CONFIG_FILE"] = OperatingSystem.IsWindows() ? "nul" : "/dev/null",
            ["PIP_NO_INPUT"] = "1",
            ["PIP_DISABLE_PIP_VERSION_CHECK"] = "1",
            ["HOME"] = home.FullName,
            ["USERPROFILE"] = home.FullName,
            ["APPDATA"] = In("appdata"),
            ["LOCALAPPDATA"] = In("localappdata"),
            ["XDG_CACHE_HOME"] = In("cache"),
            ["XDG_CONFIG_HOME"] = In("config"),
            ["XDG_DATA_HOME"] = In("data"),
            ["TMP"] = temp,
            ["TEMP"] = temp,
            ["TMPDIR"] = temp,
            ["HF_HOME"] = In("huggingface"),
            ["HF_HUB_OFFLINE"] = "1",
            ["TRANSFORMERS_OFFLINE"] = "1",
            ["HF_HUB_DISABLE_TELEMETRY"] = "1",
            ["TORCH_HOME"] = In("torch"),
            ["CUDA_CACHE_PATH"] = In("cuda"),
            ["TRITON_CACHE_DIR"] = In("triton"),
            ["MPLCONFIGDIR"] = In("matplotlib"),
            ["BLENDER_USER_RESOURCES"] = In("blender"),
            ["WANDB_MODE"] = "disabled",
        };
    }

    /// <summary>
    /// Runs <paramref name="python"/> with <paramref name="arguments"/> in <paramref name="folder"/>, with <paramref name="environment"/>
    /// over the peon's own, tied to the peon (<see cref="ChildProcesses"/>), and gives its exit code. Its output and errors go,
    /// line by line, to <paramref name="line"/>. Cancelling ends it.
    /// </summary>
    public static async Task<int> RunAsync(string python, IEnumerable<string> arguments, string folder, IReadOnlyDictionary<string, string> environment, Action<string> line, CancellationToken cancellation)
    {
        using var process = ChildProcesses.Start(python, arguments, folder, environment, line);
        try { await process.WaitForExitAsync(cancellation); }
        catch (OperationCanceledException)
        {
            ChildProcesses.Stop(process);
            throw;
        }
        return process.ExitCode;
    }

    /// <summary>One file a plugin pins: where it is, its sha256 and its size; and for a source file, its path in its repository.</summary>
    private sealed record PinnedFile(string Url, string Sha256, long Size, string? Path = null);

    private sealed record PinnedSource(string Commit, IReadOnlyList<PinnedFile> Files);
}

/// <summary>
/// Installs a runtime's wheels into its Python with pip, offline and each without its dependencies, since the list is all of
/// them, then deletes them. pip runs in the folder's own Python, with nothing of the user's (<see cref="PythonRuntime.Environment"/>).
/// It compiles no module ahead: Python does as it first imports one, and leaves it uncompiled where its compiled file's path
/// is longer than Windows takes without long paths turned on, as the deepest of Blender's would be.
/// </summary>
public sealed class PipInstall : IEngineFinish
{
    /// <summary>How many of pip's last lines say why it failed.</summary>
    private const int TailLines = 12;

    public async Task FinishAsync(DirectoryInfo folder, CancellationToken cancellation)
    {
        var python = PythonRuntime.Executable(folder);
        if (!File.Exists(python)) throw new EngineException($"The build has no Python at {python}: its archive isn't python-build-standalone's.");
        var packages = new DirectoryInfo(Path.Combine(folder.FullName, PythonRuntime.Packages));
        var wheels = packages.Exists ? packages.GetFiles("*.whl") : [];
        if (wheels.Length == 0) throw new EngineException("The build has no wheels to install.");
        var list = Path.Combine(packages.FullName, "install.txt");
        await File.WriteAllLinesAsync(list, wheels.Select(wheel => wheel.FullName), cancellation);

        var home = new DirectoryInfo(Path.Combine(folder.FullName, ".pip"));
        var said = new Tail(TailLines);
        var exitCode = await PythonRuntime.RunAsync(python, ["-m", "pip", "install", "--no-index", "--no-deps", "--no-cache-dir", "--no-compile", "--no-warn-script-location", "--root-user-action=ignore", "-r", list], folder.FullName, PythonRuntime.Environment(home), said.Add, cancellation);
        if (exitCode != 0) throw new EngineException($"pip couldn't install the runtime's packages (exit code {ChildProcesses.ExitCode(exitCode)}): {said}");
        packages.Delete(recursive: true);
        home.Delete(recursive: true);
    }
}

/// <summary>The last lines a program printed, which say why it failed, joined into one.</summary>
internal sealed class Tail(int lines)
{
    private readonly Queue<string> said = new();

    public void Add(string line)
    {
        lock (said)
        {
            said.Enqueue(line);
            if (said.Count > lines) said.Dequeue();
        }
    }

    public IReadOnlyList<string> Lines
    {
        get { lock (said) return [.. said]; }
    }

    public override string ToString() => string.Join(" | ", Lines.Select(line => line.Trim()).Where(line => line.Length > 0));
}
