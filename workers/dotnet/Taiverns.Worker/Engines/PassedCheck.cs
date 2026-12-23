using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Taiverns.Client;

namespace Taiverns.Worker.Engines;

/// <summary>
/// A check of an engine that takes long, kept in its build's folder once it passed, with what it found, so that a build is
/// checked once after it is installed rather than at every start of the peon (CONTEXT.md, decision 77). It counts only for
/// the build as it was installed and for what it was a check <paramref name="of"/>, such as the check itself and the GPU.
/// A build of the person's own, which may change in its folder, is never taken as checked.
/// </summary>
internal sealed class PassedCheck(DirectoryInfo folder, IEnumerable<string> of)
{
    private const string Name = "taiverns-check.json";

    /// <summary>What the check holds for, hashed: the build, by the record its installation left, and what it was a check of. Null for a build that wasn't installed.</summary>
    private readonly string? of = Read(folder, EngineStore.Record) is { } build ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', [build, .. of])))) : null;

    /// <summary>What the check found when it passed; null where it is still to run.</summary>
    public string? Found()
    {
        if (of is null || Read(folder, Name) is not { } kept) return null;
        try { return JsonSerializer.Deserialize<Passed>(kept, Wire.Json) is { } passed && passed.Of == of ? passed.Found : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>Keeps what the check found, now that it passed. Where the folder can't be written, the check runs again at the next start.</summary>
    public void Keep(string found)
    {
        if (of is null) return;
        try { File.WriteAllText(Path.Combine(folder.FullName, Name), JsonSerializer.Serialize(new Passed(of, found), Wire.Json)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string? Read(DirectoryInfo folder, string name)
    {
        try { return File.ReadAllText(Path.Combine(folder.FullName, name)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private sealed record Passed(string Of, string Found);
}
