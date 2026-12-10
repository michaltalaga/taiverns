using System.Buffers.Binary;
using System.Text.Json;

namespace Taiverns.Worker.Plugins.TrellisCpp;

/// <summary>What a mesh made holds, for the job's output: its triangles and its vertices, summed over its meshes' primitives.</summary>
internal sealed record MeshCounts(int Triangles, int Vertices);

/// <summary>glTF 2.0's binary files (GLB), read for what their meshes hold: the counts are in the JSON chunk, so the rest isn't read.</summary>
internal static class Glb
{
    private const uint Magic = 0x46546C67, JsonChunk = 0x4E4F534A;
    private const int Triangles = 4, TriangleStrip = 5, TriangleFan = 6;

    /// <summary>The triangles and vertices of a GLB's meshes; throws <see cref="InvalidDataException"/> for anything that isn't a GLB.</summary>
    public static MeshCounts Count(ReadOnlySpan<byte> glb)
    {
        if (glb.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(glb) != Magic) throw new InvalidDataException("It isn't a GLB file.");
        var length = BinaryPrimitives.ReadUInt32LittleEndian(glb[12..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(glb[16..]) != JsonChunk || length > glb.Length - 20) throw new InvalidDataException("It is a GLB without its JSON chunk.");
        try
        {
            using var document = JsonDocument.Parse(glb.Slice(20, (int)length).ToArray());
            var root = document.RootElement;
            var accessors = root.TryGetProperty("accessors", out var found) && found.ValueKind == JsonValueKind.Array ? found : default;
            int CountOf(int accessor) => accessors.ValueKind == JsonValueKind.Array && accessor >= 0 && accessor < accessors.GetArrayLength() ? accessors[accessor].GetProperty("count").GetInt32() : 0;
            int triangles = 0, vertices = 0;
            if (root.TryGetProperty("meshes", out var meshes))
                foreach (var mesh in meshes.EnumerateArray())
                    foreach (var primitive in mesh.GetProperty("primitives").EnumerateArray())
                    {
                        var positions = primitive.GetProperty("attributes").TryGetProperty("POSITION", out var position) ? position.GetInt32() : -1;
                        var indices = primitive.TryGetProperty("indices", out var index) ? CountOf(index.GetInt32()) : CountOf(positions);
                        triangles += (primitive.TryGetProperty("mode", out var mode) ? mode.GetInt32() : Triangles) switch
                        {
                            Triangles => indices / 3,
                            TriangleStrip or TriangleFan => Math.Max(0, indices - 2),
                            _ => 0,
                        };
                        vertices += CountOf(positions);
                    }
            return new MeshCounts(triangles, vertices);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException($"Its JSON chunk isn't glTF's: {error.Message}", error);
        }
    }
}
