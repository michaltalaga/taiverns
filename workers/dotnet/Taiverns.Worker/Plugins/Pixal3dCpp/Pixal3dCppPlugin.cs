using System.Runtime.InteropServices;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins.TrellisCpp;

namespace Taiverns.Worker.Plugins.Pixal3dCpp;

/// <summary>
/// pixal3d.cpp, a fork of trellis.cpp that runs Pixal3D, making a textured mesh of a subject from four pictures of it, all
/// around (DESIGN.md, "The first plugins"; CONTEXT.md, decision 76). Its server is trellis-server, with trellis.cpp's flags,
/// so it runs as every plugin of the family does (<see cref="MeshServerPlugin"/>). <c>mesh.reconstruct</c> takes four pictures
/// for each of a job's todos, in order front, right, back and left, as a turntable sees the subject: each cut out with
/// transparency, framed alike and centred. A todo's input is <see cref="ViewsRequest"/>.
/// </summary>
public sealed class Pixal3dCppPlugin : MeshServerPlugin
{
    public const string Reconstruct = "mesh.reconstruct";

    private const string Download = "https://github.com/raven38/pixal3d.cpp/releases/download/v0.10.1-desktop-alpha/";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64);

    /// <summary>
    /// The release, each build it publishes for Windows and Linux, as published on GitHub, with the sha256 GitHub gives each
    /// file (CONTEXT.md, decision 53). Its builds are made as trellis.cpp's are, for the same GPUs (<see cref="TrellisCppPlugin.PinnedRelease"/>).
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = new("pixal3d.cpp", "v0.10.1-desktop-alpha", "1f432fd",
    [
        new("cuda13", "CUDA 13", Windows, EngineBackend.Cuda, [Archive("trellis-cuda-windows-x64.zip", "9138ed934e1bbbaa6e188c9d539bed15dd1e86d0edcfcd54bba9565a867f4bd8", 729_152_628)], Cuda13),
        new("cuda12", "CUDA 12", Windows, EngineBackend.Cuda, [Archive("trellis-cuda12-windows-x64.zip", "c4b6a1e80858f964d5692ce23c697d2127615b281471e9eac6f51274386c81d4", 640_046_179)], Cuda12),
        new("vulkan", "Vulkan", Windows, EngineBackend.Vulkan, [Archive("trellis-vulkan-windows-x64.zip", "cad5ce9a85d5ed1efe95f480195ddcf077eafc1e8e5d5a05f992a84ad84dd2be", 23_039_489)]),
        new("rocm", "ROCm", Windows, EngineBackend.Rocm, [Archive("trellis-rocm-windows-x64.zip", "cfd369f804a81bee27c5eb61e5fe7b5644145d671c2fd108b263fc60318bcaed", 170_748_329)]),
        new("cuda13", "CUDA 13", Linux, EngineBackend.Cuda, [Archive("trellis-cuda-linux-x64.tar.gz", "cfa86c98040041c98989ef183c2799c0af93b59a9f2e159f294106a206f74eb8", 729_671_068)], Cuda13),
        new("cuda12", "CUDA 12", Linux, EngineBackend.Cuda, [Archive("trellis-cuda12-linux-x64.tar.gz", "7d7a32fd56ff64c949232602f87ac2d5b0edc84b7bf8b5ce04f2ddf4c6723ac9", 673_816_051)], Cuda12),
        new("vulkan", "Vulkan", Linux, EngineBackend.Vulkan, [Archive("trellis-vulkan-linux-x64.tar.gz", "96a95d0ac7019f75b9a17a6228dea5380bf4f7cee5343c0b4782900992549e61", 25_788_162)]),
        new("rocm", "ROCm", Linux, EngineBackend.Rocm, [Archive("trellis-rocm-linux-x64.tar.gz", "7d389c2a787464a53d0baecc8fd6d88a7be3b5768c61cd0f633cbbe51d4dae49", 173_372_656)]),
    ]);

    /// <summary>
    /// The files of a Pixal3D model for four views, each named after the file the server reads it as, narrow patterns first:
    /// the four flows of its multiview weights, and the five models it shares with every view count. All are needed.
    /// </summary>
    internal static IReadOnlyList<FileRole> ModelRoles { get; } =
    [
        new("pixal3d_ss_flow_mv", "Finds where the subject is: the sparse structure's flow model, for four views.", true, ["*ss_flow*mv*.gguf"]),
        new("pixal3d_shape_flow_512_mv", "Makes the shape at 512: the shape's flow model, for four views.", true, ["*shape_flow_512*mv*.gguf"]),
        new("pixal3d_shape_flow_1024_mv", "Makes the shape at 1024 and 1536, from the one at 512, for four views.", true, ["*shape_flow_1024*mv*.gguf"]),
        new("pixal3d_tex_flow_1024_mv", "Makes the textures: the texture's flow model, for four views.", true, ["*tex_flow_1024*mv*.gguf"]),
        new("pixal3d_naf", "Lifts the pictures' features onto the shape: the NAF model.", true, ["*naf*.gguf"]),
        new("ss_dec", "Turns the sparse structure's flow into voxels: its decoder.", true, ["*ss_dec*.gguf"]),
        new("shape_dec", "Turns the shape into a mesh: its decoder.", true, ["*shape_dec*.gguf"]),
        new("tex_dec", "Turns the textures into PBR maps: their decoder.", true, ["*tex_dec*.gguf"]),
        new("dinov3", "Reads the pictures: DINOv3, the image encoder.", true, ["*dinov3*.gguf"]),
    ];

    public Pixal3dCppPlugin()
    {
    }

    /// <summary>A plugin that starts its servers with <paramref name="startServer"/>, from <paramref name="engine"/> as it is, for <paramref name="gpu"/>: for tests.</summary>
    internal Pixal3dCppPlugin(Func<ServerStart, Logger, CancellationToken, Task<IMeshServer>> startServer, DirectoryInfo engine, Logger? log = null, Gpu? gpu = null) : base(startServer, engine, log, gpu)
    {
    }

    public override string Version => "0.1.0";

    private protected override string Kind => Reconstruct;

    public override IReadOnlyList<FileRole> Roles => ModelRoles;

    /// <summary>Pixal3D for four views as pixal3d.cpp's author publishes it, at 8 bits, each file named as the server reads it.</summary>
    public override IReadOnlyList<SuggestedModel> Suggested { get; } =
    [
        new("pixal3d-4-views", "Pixal3D makes a textured 3D model of four pictures of a subject, all around. 8 GB.", "raven38/pixal3d-q8_0-v1", ModelRoles.ToDictionary(role => role.Role, role => TrellisServer.FileOf(role.Role))),
    ];

    public override EngineRelease Release => PinnedRelease;

    private protected override IReadOnlySet<string> MeshInputKeys => ViewsRequest.InputKeys;

    private static CudaNeeds Cuda13 => new(13, new Version(7, 5));

    private static CudaNeeds Cuda12 => new(12, new Version(6, 0));

    private static EngineArchive Archive(string file, string sha256, long size) => new(new Uri(Download + file), sha256, size);

    private protected override MeshTodo Ask(Job job, Todo todo, IReadOnlySet<string> roles)
    {
        var request = ViewsRequest.Parse(todo.Input, job.Model!.Defaults);
        var views = ViewsRequest.Views(job.Kind, todo);
        var seed = request.Seed ?? Random.Shared.NextInt64(1, int.MaxValue);
        return new MeshTodo(new ViewsAsk(views, seed, request.Resolution), seed, request.Parameters(seed));
    }
}
