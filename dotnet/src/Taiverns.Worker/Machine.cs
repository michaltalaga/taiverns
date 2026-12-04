using System.Globalization;

namespace Taiverns.Worker;

/// <summary>What the worker's machine has. Requirements are matched against the totals; free memory is reported for the dashboard (CONTEXT.md, decision 15).</summary>
public sealed record Machine(IReadOnlyList<Gpu> Gpus, double RamTotalGb, double RamFreeGb);

public sealed record Gpu(string Name, IReadOnlyList<string> Backends, double VramTotalGb, double VramFreeGb);

/// <summary>Free memory now: RAM, and VRAM on each GPU in the order of <see cref="Machine.Gpus"/>.</summary>
public sealed record FreeMemory(double RamGb, IReadOnlyList<double> VramGb);

/// <summary>Finds what the machine has, and how much memory is free now.</summary>
public interface IMachineProbe
{
    Machine Describe();

    FreeMemory Free();
}

/// <summary>
/// The machine's RAM, from the runtime and, on Linux, /proc/meminfo. It finds no GPUs: finding them comes with the first
/// plugin that needs one (DESIGN.md, plan, step 1c).
/// </summary>
public sealed class SystemMachineProbe : IMachineProbe
{
    private const double Gb = 1024d * 1024 * 1024;

    public Machine Describe() => new([], Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / Gb, 1), Free().RamGb);

    public FreeMemory Free() => new(Math.Round(FreeRamBytes() / Gb, 1), []);

    private static double FreeRamBytes()
    {
        if (OperatingSystem.IsLinux())
        {
            var line = File.ReadLines("/proc/meminfo").FirstOrDefault(line => line.StartsWith("MemAvailable:", StringComparison.Ordinal));
            if (line is not null) return double.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * 1024;
        }
        var memory = GC.GetGCMemoryInfo();
        return memory.TotalAvailableMemoryBytes - memory.MemoryLoadBytes;
    }
}

/// <summary>A machine described by hand, as in tests or a config that overrides what is found.</summary>
public sealed class FixedMachineProbe(Machine machine) : IMachineProbe
{
    public Machine Describe() => machine;

    public FreeMemory Free() => new(machine.RamFreeGb, machine.Gpus.Select(gpu => gpu.VramFreeGb).ToList());
}
