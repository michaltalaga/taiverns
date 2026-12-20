using System.Text;

namespace Taiverns.Worker.Plugins.Unirig;

/// <summary>
/// The formats of a mesh that <c>mesh.rig</c> takes, which UniRig reads through Blender: GLB (a VRM avatar is one too), FBX,
/// binary or text, and OBJ. A job's file is kept by its sha256, without its name, so its format is told by its first bytes,
/// and it is handed to UniRig under the extension UniRig reads it by.
/// </summary>
internal static class MeshFormats
{
    /// <summary>How much of a file is read to tell its format: an OBJ's first vertex comes after its comments and names.</summary>
    private const int Head = 64 * 1024;

    private static readonly byte[] Glb = "glTF"u8.ToArray(), BinaryFbx = "Kaydara FBX Binary"u8.ToArray();

    /// <summary>The extension of a mesh in one of the formats, without its dot; null for any other file.</summary>
    public static string? Extension(FileInfo file)
    {
        var head = new byte[Math.Min(Head, file.Length)];
        using (var stream = file.OpenRead()) stream.ReadExactly(head);
        if (head.AsSpan().StartsWith(Glb)) return "glb";
        if (head.AsSpan().StartsWith(BinaryFbx)) return "fbx";
        if (head.Contains((byte)0)) return null;
        var lines = Encoding.UTF8.GetString(head).TrimStart('\uFEFF').Split('\n').Select(line => line.TrimStart());
        if (lines.FirstOrDefault(line => line.Length > 0)?.StartsWith("; FBX", StringComparison.Ordinal) == true) return "fbx";
        return lines.Any(line => line.StartsWith("v ", StringComparison.Ordinal)) ? "obj" : null;
    }
}
