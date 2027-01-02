using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Gpus;
using Taiverns.Worker.Sandboxes;

namespace Taiverns.Worker.Plugins.Bloodshot;

/// <summary>
/// The tools on Windows. A film is built as any program is, with the engine's own compilers and Microsoft's libraries beside them
/// (<see cref="MicrosoftLibraries"/>), since Blood's compiler doesn't run in Windows' sandbox; building runs nothing of the film's.
/// The film's program runs in the sandbox, where it has its own folder and what it runs with (<c>run</c>), and nothing else.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsFilmTools(DirectoryInfo engine, Gpu? gpu, Logger log) : IFilmTools
{
    private const int TailLines = 6;

    private const string Program = FilmTools.Program + ".exe", Encoder = "ffmpeg.exe";

    private readonly DirectoryInfo run = new(Path.Combine(engine.FullName, "run"));

    public DirectoryInfo Source { get; } = new(Path.Combine(engine.FullName, "bloodshot"));

    private string Compiler => At("blood", "blood.exe");

    public async Task CheckAsync(CancellationToken cancellation)
    {
        if (!Source.Exists || !File.Exists(Compiler)) throw new EngineException($"{engine.FullName} has no Bloodshot with its compiler: it isn't a build of the plugin's engine.");
        if (!MicrosoftLibraries.In(engine)) throw new EngineException($"{engine.FullName} lacks Microsoft's headers and libraries, which building a film needs: {MicrosoftLibraries.Command(engine)} gets them.");
        var said = new Tail(TailLines);
        using var sandbox = Sandbox();
        var exitCode = await sandbox.RunAsync(Path.Combine(run.FullName, Encoder), ["-version"], run.FullName, Variables(), said.Add, cancellation);
        if (exitCode != 0) throw new EngineException($"The encoder didn't run in Windows' sandbox, which films only run in (exit code {ChildProcesses.ExitCode(exitCode)}): {said}");
    }

    public async Task<int> BuildAsync(FilmFolder folder, string film, Action<string> line, CancellationToken cancellation)
    {
        // What the film's program calls of these is loaded as it first calls it, from the folder its PATH names, rather than as Windows starts it.
        var delayed = run.EnumerateFiles("*.dll").Where(library => Delayed().IsMatch(library.Name)).Select(library => $"/DELAYLOAD:{library.Name}");
        var environment = new Dictionary<string, string>
        {
            ["BLOOD_CC"] = At("llvm", "bin", "clang.exe"),
            ["BLOOD_STD_STORE"] = At("blood", "std-store"),
            ["BLOOD_CACHE_DIR"] = engine.CreateSubdirectory(FilmTools.Cache).FullName,
            ["INCLUDE"] = string.Join(';', [At("include"), .. MicrosoftLibraries.Headers(engine)]),
            ["LIB"] = string.Join(';', [At("lib"), .. MicrosoftLibraries.Libraries(engine)]),
            ["CPATH"] = At("include"),
            ["LIBRARY_PATH"] = At("lib"),
            ["LINK"] = string.Join(' ', [.. delayed, "/DEFAULTLIB:delayimp.lib", $"\"{At("discard.obj")}\""]),
            ["PATH"] = string.Join(';', At("llvm", "bin"), run.FullName, SystemPath),
        };
        using var process = ChildProcesses.Start(Compiler, FilmTools.BuildArguments(film, Path.Combine(folder.Root.FullName, Program)), folder.Source.FullName, environment, line);
        ChildProcesses.GiveWay(process);
        try { await process.WaitForExitAsync(cancellation); }
        catch (OperationCanceledException)
        {
            ChildProcesses.Stop(process);
            throw;
        }
        return process.ExitCode;
    }

    public async Task<int> RenderAsync(FilmFolder folder, FilmRequest request, FilmLight light, Action<string> line, CancellationToken cancellation)
    {
        using var sandbox = Sandbox();
        sandbox.Allow(folder.Root, FileSystemRights.Modify);
        var variables = Variables();
        foreach (var (name, value) in FilmTools.Variables(light, VulkanDrivers())) variables[name] = value;
        return await sandbox.RunAsync(Path.Combine(folder.Root.FullName, Program), request.Arguments(folder.Video.FullName), folder.Source.FullName, variables, line, cancellation);
    }

    private IReadOnlyList<string> VulkanDrivers()
    {
        if (gpu is null) return [];
        var drivers = DisplayAdapters.VulkanDriversOf(gpu, DisplayAdapters.All());
        if (drivers.Count > 0) log($"Bloodshot draws on the {gpu.Name}, through {string.Join(", ", drivers)}.");
        else log($"Windows doesn't say which Vulkan driver is the {gpu.Name}'s, so Bloodshot draws on the first GPU it meets.", Tone.Warning);
        return drivers;
    }

    /// <summary>The sandbox films run in, one for each engine's folder, so that two peons on a machine have one each.</summary>
    private AppContainer Sandbox()
    {
        var sandbox = new AppContainer($"taiverns-film-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(engine.FullName.ToUpperInvariant())))[..16]}");
        sandbox.Allow(run, FileSystemRights.ReadAndExecute);
        return sandbox;
    }

    private static string SystemPath => $"{System.Environment.SystemDirectory};{System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows)}";

    /// <summary>What a program needs to start, and nothing of the person's own: Bloodshot finds ffmpeg and its libraries on the PATH.</summary>
    private Dictionary<string, string> Variables()
    {
        var windows = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = windows,
            ["windir"] = windows,
            ["SystemDrive"] = Path.GetPathRoot(windows)!.TrimEnd('\\'),
            ["ProgramFiles"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles),
            ["ProgramData"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData),
            ["PATH"] = $"{run.FullName};{SystemPath}",
            ["NUMBER_OF_PROCESSORS"] = System.Environment.ProcessorCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["PROCESSOR_ARCHITECTURE"] = "AMD64",
            // Windows points a sandboxed program's TEMP into the sandbox's own folder under this one, which must be the real one.
            ["LOCALAPPDATA"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            ["TEMP"] = Path.GetTempPath(),
            ["TMP"] = Path.GetTempPath(),
        };
    }

    private string At(params string[] names) => Path.Combine([engine.FullName, .. names]);

    [GeneratedRegex("^(wgpu_native|avformat|avcodec|avutil|swscale|swresample).*[.]dll$", RegexOptions.IgnoreCase)]
    private static partial Regex Delayed();
}
