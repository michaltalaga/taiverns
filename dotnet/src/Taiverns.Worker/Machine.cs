using System.Globalization;
using Taiverns.Worker.Gpus;

namespace Taiverns.Worker;

/// <summary>What the worker's machine has. Requirements are matched against the totals; free memory is reported for the dashboard (CONTEXT.md, decision 15).</summary>
public sealed record Machine(IReadOnlyList<Gpu> Gpus, double RamTotalGb, double RamFreeGb);

/// <summary>A GPU, with the backends an engine can use on it. Free VRAM is null where the driver doesn't say.</summary>
public sealed record Gpu(string Name, IReadOnlyList<string> Backends, double VramTotalGb, double? VramFreeGb);

/// <summary>Free memory now: RAM, and VRAM on each GPU in the order of <see cref="Machine.Gpus"/>, null where the driver doesn't say.</summary>
public sealed record FreeMemory(double RamGb, IReadOnlyList<double?> VramGb);

/// <summary>Finds what the machine has, and how much memory is free now.</summary>
public interface IMachineProbe
{
    Machine Describe();

    FreeMemory Free();
}

/// <summary>
/// The machine as found: RAM from the runtime and, on Linux, /proc/meminfo; GPUs from each <see cref="IGpuSource"/>, NVIDIA's
/// through NVML first and the others through Vulkan. A source whose library is missing, or fails, finds nothing.
/// </summary>
public sealed class SystemMachineProbe : IMachineProbe, IDisposable
{
    internal const double Gb = 1024d * 1024 * 1024;

    private readonly IReadOnlyList<IGpuSource> sources;
    private readonly IReadOnlyList<(IGpuSource Source, Gpu Gpu)> gpus;

    public SystemMachineProbe(Action<string>? log = null)
    {
        var nvidia = new NvmlGpus(log);
        sources = [nvidia, new VulkanGpus(skipNvidia: nvidia.Gpus.Count > 0, log)];
        gpus = sources.SelectMany(source => source.Gpus.Select(gpu => (source, gpu))).ToList();
    }

    public Machine Describe()
    {
        var free = Free();
        return new(gpus.Select((found, index) => found.Gpu with { VramFreeGb = free.VramGb[index] }).ToList(), Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / Gb, 1), free.RamGb);
    }

    public FreeMemory Free() => new(Math.Round(FreeRamBytes() / Gb, 1), sources.SelectMany(source => source.FreeVramGb()).ToList());

    public void Dispose()
    {
        foreach (var source in sources) source.Dispose();
    }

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
