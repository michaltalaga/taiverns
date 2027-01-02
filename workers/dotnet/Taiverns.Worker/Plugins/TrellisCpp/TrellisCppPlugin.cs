using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Plugins.TrellisCpp;

/// <summary>
/// trellis.cpp, a port of TRELLIS.2 to ggml, making a textured mesh of one picture (DESIGN.md, "The first plugins"), run
/// through its own server as every plugin of the family is (<see cref="MeshServerPlugin"/>). <c>mesh.generate</c> takes one
/// picture for each of a job's todos, the subject cut out with transparency; a todo's input is <see cref="MeshRequest"/>.
/// </summary>
public sealed class TrellisCppPlugin : MeshServerPlugin
{
    public const string Generate = "mesh.generate";

    public const string ShapeFlow1024 = "shape_flow_1024", BiRefNet = "birefnet";

    private const string Download = "https://github.com/pwilkin/trellis.cpp/releases/download/v0.8.1/";

    private static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64);

    /// <summary>
    /// The release, each build it publishes for Windows and Linux, as published on GitHub, with the sha256 GitHub gives each
    /// file (CONTEXT.md, decision 53). Its CUDA builds carry NVIDIA's runtime, and need only the driver: CUDA 13's, compiled
    /// for compute capability 7.5 (Turing) and newer; CUDA 12's, for the cards CUDA 13 left behind, 6.0 (Pascal) to 7.0
    /// (Volta), which newer cards run too. Its ROCm builds need AMD's HIP runtime on the machine, and are made for AMD's
    /// consumer GPUs from RDNA 2 on. The Linux builds were made on Ubuntu 22.04, and need its C library or a newer one.
    /// </summary>
    public static EngineRelease PinnedRelease { get; } = new("trellis.cpp", "v0.8.1", "c0bed38",
    [
        new("cuda13", "CUDA 13", Windows, EngineBackend.Cuda, [Archive("trellis-cuda-windows-x64.zip", "d2ea7b57174d3bff438064faf0b5fbcc55c29c31e6bba5f41030936fa366ed48", 715_040_905)], Cuda13),
        new("cuda12", "CUDA 12", Windows, EngineBackend.Cuda, [Archive("trellis-cuda12-windows-x64.zip", "8b948b62fc857cab0e064d0962b9f7961a246620bddabbc8a0c00521db78dfb5", 642_052_797)], Cuda12),
        new("vulkan", "Vulkan", Windows, EngineBackend.Vulkan, [Archive("trellis-vulkan-windows-x64.zip", "d6c70678635f5367f9aa93261e9310e7c0c327ca8395399cf2ef869ccc2e72ba", 14_131_887)]),
        new("rocm", "ROCm", Windows, EngineBackend.Rocm, [Archive("trellis-rocm-windows-x64.zip", "87c3b3eaf14f241fdccc4618430329dd5c74033de191ced189cd889d1288f145", 190_947_402)]),
        new("cuda13", "CUDA 13", Linux, EngineBackend.Cuda, [Archive("trellis-cuda-linux-x64.tar.gz", "5257d222a7a4becb9a125aa80b24328f91da22987777d86b312bad4ab237edae", 715_328_705)], Cuda13),
        new("cuda12", "CUDA 12", Linux, EngineBackend.Cuda, [Archive("trellis-cuda12-linux-x64.tar.gz", "00e7e459284af23bb529794d2fadffacb5905cd6400f2db43380c0f99f727656", 675_920_748)], Cuda12),
        new("vulkan", "Vulkan", Linux, EngineBackend.Vulkan, [Archive("trellis-vulkan-linux-x64.tar.gz", "8c2ed7f76ab9f09d3e24dae82b1a52a75d308e853bdfd289e26d57b1f422f33b", 16_128_213)]),
        new("rocm", "ROCm", Linux, EngineBackend.Rocm, [Archive("trellis-rocm-linux-x64.tar.gz", "128ec2abd7364186ca9b079855f3f4564d7589cef88ee0f62c380c644b4be884", 194_792_838)]),
    ]);

    private static CudaNeeds Cuda13 => new(13, new Version(7, 5));

    private static CudaNeeds Cuda12 => new(12, new Version(6, 0));

    private static EngineArchive Archive(string file, string sha256, long size) => new(new Uri(Download + file), sha256, size);

    /// <summary>
    /// The files of a TRELLIS.2 model, each named after the file trellis-server reads it as, narrow patterns first. A model
    /// at 512 needs the first seven; 1024 and 1536 need the 1024 shape flow too, and the server's own removal of the
    /// background needs BiRefNet. The 1024 texture flow is used at 1024 only where the 512 one is missing.
    /// </summary>
    internal static IReadOnlyList<FileRole> ModelRoles { get; } =
    [
        new("ss_flow", "Finds where the object is: the sparse structure's flow model.", true, ["*ss_flow*.gguf"]),
        new("ss_dec", "Turns the sparse structure's flow into voxels: its decoder.", true, ["*ss_dec*.gguf"]),
        new("shape_flow_512", "Makes the shape at 512: the shape's flow model.", true, ["*shape_flow_512*.gguf"]),
        new(ShapeFlow1024, "Makes the shape at 1024 and 1536, from the one at 512.", false, ["*shape_flow_1024*.gguf"]),
        new("shape_dec", "Turns the shape into a mesh: its decoder.", true, ["*shape_dec*.gguf"]),
        new("tex_flow_512", "Makes the textures: the texture's flow model, at 512.", true, ["*tex_flow_512*.gguf"]),
        new("tex_flow_1024", "Makes the textures of a mesh at 1024, where the one at 512 is missing.", false, ["*tex_flow_1024*.gguf"]),
        new("tex_dec", "Turns the textures into PBR maps: their decoder.", true, ["*tex_dec*.gguf"]),
        new("dinov3", "Reads the picture: DINOv3, the image encoder.", true, ["*dinov3*.gguf"]),
        new(BiRefNet, "Cuts the subject out of its background, when a job asks for it: BiRefNet.", false, ["*birefnet*.gguf"]),
    ];

    public TrellisCppPlugin()
    {
    }

    /// <summary>A plugin that starts its servers with <paramref name="startServer"/>, from <paramref name="engine"/> as it is, for <paramref name="gpu"/>: for tests.</summary>
    internal TrellisCppPlugin(Func<ServerStart, Logger, CancellationToken, Task<IMeshServer>> startServer, DirectoryInfo engine, Logger? log = null, Gpu? gpu = null) : base(startServer, engine, log, gpu)
    {
    }

    public override string Version => "0.1.0";

    private protected override string Kind => Generate;

    public override IReadOnlyList<FileRole> Roles => ModelRoles;

    /// <summary>TRELLIS.2 as trellis.cpp's author publishes it, at 8 bits, with what 1024 and 1536 and the removal of a background need.</summary>
    public override IReadOnlyList<SuggestedModel> Suggested { get; } =
    [
        new("trellis2", "TRELLIS.2 makes a textured 3D model of one picture. 9 GB.", "ilintar/trellis2-gguf", new[] { "ss_flow", "ss_dec", "shape_flow_512", ShapeFlow1024, "shape_dec", "tex_flow_512", "tex_dec", "dinov3", BiRefNet }.ToDictionary(role => role, role => $"q8/{TrellisServer.FileOf(role)}")),
    ];

    public override EngineRelease Release => PinnedRelease;

    private protected override IReadOnlySet<string> MeshInputKeys => MeshRequest.InputKeys;

    /// <summary>The roles of the model's files; a file of a role the plugin doesn't know, or a model without a file the server needs, can't load.</summary>
    internal static IReadOnlySet<string> RolesOf(ModelFiles model) => RolesOf(model, ModelRoles);

    private protected override MeshTodo Ask(Job job, Todo todo, IReadOnlySet<string> roles)
    {
        var request = MeshRequest.Parse(todo.Input, job.Model!.Defaults, roles);
        var picture = MeshRequest.Picture(job.Kind, todo);
        var seed = request.Seed ?? Random.Shared.NextInt64(1, int.MaxValue);
        return new MeshTodo(new MeshAsk(picture, seed, request.Resolution, request.RemoveBackground), seed, request.Parameters(seed));
    }
}
