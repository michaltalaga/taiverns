using System.Globalization;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Taiverns.Worker.Plugins.TrellisCpp;

/// <summary>One mesh asked of a server of the trellis.cpp family: where it is posted, and the form it sends.</summary>
internal interface IMeshAsk
{
    /// <summary>The server's path the ask is posted to.</summary>
    string Endpoint { get; }

    /// <summary>The form posted: the pictures and the settings.</summary>
    MultipartFormDataContent Form();
}

/// <summary>One mesh asked of trellis.cpp's server: the picture's bytes as the job gave them, the seed, the resolution, and whether the server removes the background.</summary>
internal sealed record MeshAsk(byte[] Picture, long Seed, int Resolution, bool RemoveBackground) : IMeshAsk
{
    public string Endpoint => "generate";

    public MultipartFormDataContent Form()
    {
        var form = new MultipartFormDataContent();
        form.Add(TrellisServer.Picture(Picture), "image", "input.png");
        form.Add(new StringContent(Seed.ToString(CultureInfo.InvariantCulture)), "seed");
        form.Add(new StringContent(Resolution.ToString(CultureInfo.InvariantCulture)), "resolution");
        // Without it the server keeps a picture's own transparency, and removes the background of one without any.
        if (RemoveBackground) form.Add(new StringContent("birefnet"), "bg_removal");
        return form;
    }
}

/// <summary>
/// Where a server runs from: the engine's folder, the folder of the model's files under their roles' names, a folder for its
/// own files, and the GPU it runs on, where there is one to name.
/// </summary>
internal sealed record ServerStart(DirectoryInfo Engine, DirectoryInfo Models, DirectoryInfo Temp, Gpu? Gpu = null);

/// <summary>A running trellis.cpp server, as the plugin uses it; tests give one of their own.</summary>
internal interface IMeshServer : IRunningServer
{
    /// <summary>
    /// Makes a mesh: the GLB the server answered, or an <see cref="EngineServerException"/> with what it said or how it ended.
    /// Every line it prints meanwhile goes to <paramref name="line"/>. The server can't be told to stop a mesh: on
    /// cancellation the caller ends the server.
    /// </summary>
    Task<byte[]> MakeAsync(IMeshAsk ask, Action<string> line, CancellationToken cancellation);
}

/// <summary>
/// trellis.cpp's own server, trellis-server, run beside the peon (<see cref="EngineServer"/>; CONTEXT.md, decision 53), or a
/// fork's server of the same name and flags: on this machine only, with --require-gpu, so that a GPU that can't be used fails
/// the job rather than leaving it to the CPU for hours. It reads the model's files from a folder at every mesh, so it holds
/// no GPU memory between jobs, and starts in a second. It runs on the GPU its build was chosen for, which it is told through
/// its environment (<see cref="Environment"/>). One mesh is a POST of an ask's form to the ask's path
/// (<see cref="IMeshAsk"/>); the answer is the GLB.
/// </summary>
internal sealed partial class TrellisServer : IMeshServer
{
    /// <summary>The program, in the engine's folder.</summary>
    public const string Program = "trellis-server";

    private readonly EngineServer server;

    private TrellisServer(EngineServer server) => this.server = server;

    public bool Running => server.Running;

    /// <summary>The name the server looks for a role's file by.</summary>
    public static string FileOf(string role) => role + ".gguf";

    /// <summary>
    /// What the server is started with, beside the peon's own environment: the GPU it runs on, and a folder for its own files.
    /// It writes each mesh's picture and GLB beside each other in the system's folder for temporary files, by a counter of its
    /// own: TMP and TEMP on Windows, and TMPDIR elsewhere, give every server one of its own, so that two peons' servers can't
    /// collide.
    /// </summary>
    internal static Dictionary<string, string> Environment(ServerStart start) =>
        new(EngineServer.GpuEnvironment(start.Gpu)) { ["TMP"] = start.Temp.FullName, ["TEMP"] = start.Temp.FullName, ["TMPDIR"] = start.Temp.FullName };

    /// <summary>Starts a server and waits until it answers; throws <see cref="EngineServerException"/> with what it printed when it doesn't.</summary>
    public static async Task<IMeshServer> StartAsync(ServerStart start, Logger log, CancellationToken cancellation) => new TrellisServer(await EngineServer.StartAsync(
        new EngineServerStart("trellis.cpp", Program, start.Engine, port => ["--models", start.Models.FullName, "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture), "--require-gpu"], Environment(start)), log, cancellation));

    public Task<byte[]> MakeAsync(IMeshAsk ask, Action<string> line, CancellationToken cancellation) => server.ListenAsync(line, async () =>
    {
        using var form = ask.Form();
        return await server.AskAsync(http => http.PostAsync(ask.Endpoint, form, cancellation), cancellation);
    });

    public void Dispose() => server.Dispose();

    /// <summary>
    /// The stage a line of trellis.cpp's begins, its number among the stages and how many it counts ("[4/7] shape SLAT flow
    /// (512)"), the paths it names left out; null for any other line.
    /// </summary>
    internal static (string Stage, int Number, int Of)? Stage(string line)
    {
        var match = StageLine().Match(line.Trim());
        if (!match.Success) return null;
        var words = PathTail().Replace(match.Groups[3].Value, "").Trim();
        return (words, int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The step a line of trellis.cpp's says a flow is at, of how many ("[flow] [######..............]  4/12    6.1s  ~12s
    /// left"); null for any other line, the flow's last ("[flow] 12 steps, 22 forwards, 16.5s") among them.
    /// </summary>
    internal static (int Step, int Steps)? FlowStep(string line)
    {
        var match = FlowLine().Match(line.Trim());
        if (!match.Success) return null;
        return (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>A picture as a part of a form, its bytes as they are.</summary>
    internal static ByteArrayContent Picture(byte[] bytes)
    {
        var picture = new ByteArrayContent(bytes);
        picture.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return picture;
    }

    [GeneratedRegex(@"^\[(\d+)/(\d+)\]\s+(.+)$")]
    private static partial Regex StageLine();

    [GeneratedRegex(@"^\[flow\]\s+\[[#.]*\]\s+(\d+)/(\d+)\s")]
    private static partial Regex FlowLine();

    // A path at the end of a stage's words: "preprocess C:\…\trellis-req-0.png (512)" keeps "preprocess".
    [GeneratedRegex(@"\s+(?:[A-Za-z]:\\|/).*$")]
    private static partial Regex PathTail();
}
