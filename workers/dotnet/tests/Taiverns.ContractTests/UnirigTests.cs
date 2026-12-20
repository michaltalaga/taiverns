using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Unirig;

namespace Taiverns.ContractTests;

/// <summary>
/// Runs on the machine's NVIDIA GPU, so only where the machine names an engine and a model:
/// <list type="bullet">
/// <item><c>TAIVERNS_UNIRIG_ENGINE</c>: a folder with a build of the unirig plugin's release;</item>
/// <item><c>TAIVERNS_UNIRIG_MODEL</c>: UniRig's two checkpoints, as <c>skeleton=…;skin=…</c>;</item>
/// <item><c>TAIVERNS_UNIRIG_MESH</c>, if wanted: a mesh to rig, GLB, FBX or OBJ; else a figure of boxes is made.</item>
/// </list>
/// </summary>
public sealed class RigGpuFactAttribute : FactAttribute
{
    public const string Engine = "TAIVERNS_UNIRIG_ENGINE", Model = "TAIVERNS_UNIRIG_MODEL", Mesh = "TAIVERNS_UNIRIG_MESH";

    public RigGpuFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Engine)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Model)))
            Skip = $"Runs on an NVIDIA GPU: set {Engine} to a folder with the unirig plugin's engine, and {Model} to UniRig's checkpoints, as skeleton=path;skin=path.";
    }

    public static DirectoryInfo EngineFolder() => new(Environment.GetEnvironmentVariable(Engine)!);

    public static List<(string Role, FileInfo File)> ModelFiles() => Environment.GetEnvironmentVariable(Model)!
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(pair => pair.Split('=', 2))
        .Select(pair => (pair[0], new FileInfo(pair[1])))
        .ToList();

    public static FileInfo? MeshFile() => Environment.GetEnvironmentVariable(Mesh) is { Length: > 0 } path ? new FileInfo(path) : null;
}

/// <summary>
/// <c>mesh.rig</c> end to end, on the machine's NVIDIA GPU: a quest giver posts a mesh, and the unirig plugin of a peon brings
/// it back rigged, its skeleton and the weights of its skin in a GLB, through UniRig in its Python runtime.
/// </summary>
[Collection(nameof(Server))]
public sealed class UnirigTests(Server server)
{
    /// <summary>The peon's cache, kept between runs so that the checkpoints are hashed once.</summary>
    private static readonly DirectoryInfo Cache = new(Path.Combine(Path.GetTempPath(), "taiverns-unirig-contract"));

    [RigGpuFact]
    public async Task A_rig_quest_comes_back_with_its_mesh_rigged_its_skin_weighted_to_its_bones()
    {
        await using var run = await PluginRun.StartAsync(server, new UnirigPlugin(), RigGpuFactAttribute.EngineFolder(), "my-rig-model", [UnirigPlugin.Rig], RigGpuFactAttribute.ModelFiles(), null, Cache);
        var cancellation = run.Cancellation;
        var mesh = RigGpuFactAttribute.MeshFile() ?? await FigureAsync(run.Outputs, cancellation);
        var seed = 42L;

        var job = await run.Client.PostAsync(UnirigPlugin.Rig, new { seed }, [mesh], new JobOptions(Model: run.Model.Name), cancellation);
        var progress = new List<Progress>();
        await foreach (var now in job.ProgressAsync(cancellation))
        {
            progress.Add(now);
            run.Log($"progress: {now.Stage} {now.Message}");
        }
        var result = await job.ResultAsync(cancellation);

        var loot = new FileInfo(Path.Combine(run.Outputs.FullName, "rigged.glb"));
        await run.Client.DownloadAsync(Assert.Single(result.Files), loot, cancellation);
        run.Log($"The loot: {loot.FullName}, {loot.Length} bytes; {result.Output}");
        var glb = await File.ReadAllBytesAsync(loot.FullName, cancellation);
        var bones = Glb.Bones(glb);
        Assert.True(bones > 1, "the rig has no skeleton");
        Assert.Equal(bones, result.Output!["bones"]!.GetValue<int>());
        Assert.Equal(Glb.Count(glb).Triangles, result.Output["triangles"]!.GetValue<int>());
        Assert.All(Primitives(glb), attributes => Assert.True(attributes.ContainsKey("JOINTS_0") && attributes.ContainsKey("WEIGHTS_0"), "a part of the mesh isn't weighted to the bones"));
        Assert.Equal(5, result.Output["stages"]!.AsArray().Count);
        Assert.Equal(seed, result.Seed);
        Assert.Equal(5, progress.Select(now => now.Stage).Distinct().Count());
    }

    /// <summary>The attributes of each of a GLB's mesh primitives, from its JSON chunk.</summary>
    private static IEnumerable<JsonObject> Primitives(byte[] glb)
    {
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12));
        var json = JsonNode.Parse(Encoding.UTF8.GetString(glb, 20, length))!;
        return json["meshes"]!.AsArray().SelectMany(mesh => mesh!["primitives"]!.AsArray()).Select(primitive => primitive!["attributes"]!.AsObject());
    }

    /// <summary>The boxes of a figure standing with its arms out, a metre and a half tall: each its centre and size, in metres.</summary>
    private static readonly (float X, float Y, float Z, float Width, float Height, float Depth)[] Boxes =
    [
        (0, 1.65f, 0, 0.22f, 0.25f, 0.22f),
        (0, 1.2f, 0, 0.4f, 0.6f, 0.2f),
        (0.45f, 1.42f, 0, 0.5f, 0.1f, 0.1f),
        (-0.45f, 1.42f, 0, 0.5f, 0.1f, 0.1f),
        (0.1f, 0.45f, 0, 0.14f, 0.9f, 0.14f),
        (-0.1f, 0.45f, 0, 0.14f, 0.9f, 0.14f),
    ];

    /// <summary>A box's triangles, by its corners numbered x + 2y + 4z, each facing out.</summary>
    private static readonly uint[] BoxTriangles = [0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5, 0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3, 0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6];

    /// <summary>A figure to rig, made of boxes, as a GLB of one mesh.</summary>
    private static async Task<FileInfo> FigureAsync(DirectoryInfo folder, CancellationToken cancellation)
    {
        var positions = new List<float>();
        var indices = new List<uint>();
        foreach (var (x, y, z, width, height, depth) in Boxes)
        {
            var first = (uint)(positions.Count / 3);
            for (var corner = 0; corner < 8; corner++)
                positions.AddRange([x + ((corner & 1) == 0 ? -width : width) / 2, y + ((corner & 2) == 0 ? -height : height) / 2, z + ((corner & 4) == 0 ? -depth : depth) / 2]);
            indices.AddRange(BoxTriangles.Select(index => first + index));
        }
        var binary = new byte[positions.Count * 4 + indices.Count * 4];
        for (var at = 0; at < positions.Count; at++) BinaryPrimitives.WriteSingleLittleEndian(binary.AsSpan(at * 4), positions[at]);
        for (var at = 0; at < indices.Count; at++) BinaryPrimitives.WriteUInt32LittleEndian(binary.AsSpan(positions.Count * 4 + at * 4), indices[at]);
        float Bound(int axis, Func<IEnumerable<float>, float> pick) => pick(positions.Where((_, index) => index % 3 == axis));
        var json = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
            ["nodes"] = new JsonArray(new JsonObject { ["mesh"] = 0, ["name"] = "figure" }),
            ["meshes"] = new JsonArray(new JsonObject { ["primitives"] = new JsonArray(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = 0 }, ["indices"] = 1 }) }),
            ["accessors"] = new JsonArray(
                new JsonObject { ["bufferView"] = 0, ["componentType"] = 5126, ["count"] = positions.Count / 3, ["type"] = "VEC3", ["min"] = new JsonArray([.. Enumerable.Range(0, 3).Select(axis => (JsonNode)Bound(axis, Enumerable.Min))]), ["max"] = new JsonArray([.. Enumerable.Range(0, 3).Select(axis => (JsonNode)Bound(axis, Enumerable.Max))]) },
                new JsonObject { ["bufferView"] = 1, ["componentType"] = 5125, ["count"] = indices.Count, ["type"] = "SCALAR" }),
            ["bufferViews"] = new JsonArray(
                new JsonObject { ["buffer"] = 0, ["byteOffset"] = 0, ["byteLength"] = positions.Count * 4, ["target"] = 34962 },
                new JsonObject { ["buffer"] = 0, ["byteOffset"] = positions.Count * 4, ["byteLength"] = indices.Count * 4, ["target"] = 34963 }),
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = binary.Length }),
        };
        var text = Encoding.UTF8.GetBytes(json.ToJsonString());
        var textLength = (text.Length + 3) / 4 * 4;
        var glb = new byte[12 + 8 + textLength + 8 + binary.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(glb, 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)glb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)textLength);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534A);
        text.CopyTo(glb, 20);
        glb.AsSpan(20 + text.Length, textLength - text.Length).Fill((byte)' ');
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(20 + textLength), (uint)binary.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(24 + textLength), 0x004E4942);
        binary.CopyTo(glb, 28 + textLength);
        var file = new FileInfo(Path.Combine(folder.FullName, "figure.glb"));
        await File.WriteAllBytesAsync(file.FullName, glb, cancellation);
        return file;
    }
}
