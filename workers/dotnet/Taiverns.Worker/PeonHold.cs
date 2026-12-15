using System.Text.Json;
using Taiverns.Client;

namespace Taiverns.Worker;

/// <summary>The peon that holds a home: its process, and since when.</summary>
public sealed record PeonHolder(int ProcessId, DateTimeOffset Since);

/// <summary>
/// A peon's hold on its home (<see cref="WorkerHome"/>), so that one peon runs from a home at a time: the home keeps the
/// peon's key, and two peons with one key take each other's place on the server, over and over (CONTEXT.md, decision 65).
/// The watchdog holds it for the peon it runs; a peon with no watchdog holds it itself. It is taken before the machine joins
/// or pairs, so that joining again doesn't replace the key of a peon that runs. The hold is a file opened for this process
/// alone, which the system lets go of however the process ends; beside it, who holds it, for a peon turned away to say. A
/// second peon on a machine has a home of its own, and with it a key of its own.
/// </summary>
public sealed class PeonHold : IDisposable
{
    private readonly FileStream held;
    private readonly FileInfo holder;

    private PeonHold(FileStream held, FileInfo holder)
    {
        this.held = held;
        this.holder = holder;
    }

    /// <summary>Holds the home; null when another process holds it.</summary>
    public static PeonHold? TryTake(DirectoryInfo home)
    {
        home.Create();
        FileStream held;
        try { held = new FileStream(Path.Combine(home.FullName, "peon.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1); }
        catch (IOException) { return null; }
        var holder = HolderFile(home);
        // Not saying who holds it only says less to a peon turned away.
        try { File.WriteAllText(holder.FullName, JsonSerializer.Serialize(new PeonHolder(Environment.ProcessId, DateTimeOffset.Now), Wire.Json)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new PeonHold(held, holder);
    }

    /// <summary>Who holds the home, as it said when it took it; null when it said nothing that can be read.</summary>
    public static PeonHolder? Holder(DirectoryInfo home)
    {
        try { return JsonSerializer.Deserialize<PeonHolder>(File.ReadAllText(HolderFile(home).FullName), Wire.Json); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static FileInfo HolderFile(DirectoryInfo home) => new(Path.Combine(home.FullName, "peon.json"));

    public void Dispose()
    {
        try { holder.Delete(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        held.Dispose();
    }
}
