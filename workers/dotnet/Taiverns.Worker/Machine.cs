using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Taiverns.Worker.Gpus;

namespace Taiverns.Worker;

/// <summary>What the worker's machine has. Requirements are matched against the totals; free memory is reported for the dashboard (CONTEXT.md, decision 15).</summary>
public sealed record Machine(IReadOnlyList<Gpu> Gpus, double RamTotalGb, double RamFreeGb);

/// <summary>
/// A GPU, with the backends an engine can use on it. Free VRAM is null where the driver doesn't say. An NVIDIA GPU also says,
/// through its driver, the newest CUDA the driver runs (<see cref="Cuda"/>, such as 13.1) and the card's compute capability
/// (<see cref="Capability"/>, such as 8.9), which tell apart the CUDA builds of an engine that run on it; each is null where
/// the driver doesn't say, and for other GPUs. What tells an engine which GPU to run on stays on this machine: the GPU's
/// place among the devices Vulkan lists (<see cref="Vulkan"/>, as ggml's GGML_VK_VISIBLE_DEVICES takes it), and an NVIDIA
/// GPU's UUID (<see cref="Uuid"/>, as NVML writes it and CUDA_VISIBLE_DEVICES takes it); each is null where it isn't found.
/// </summary>
public sealed record Gpu(string Name, IReadOnlyList<string> Backends, double VramTotalGb, double? VramFreeGb, Version? Cuda = null, Version? Capability = null,
    [property: JsonIgnore] int? Vulkan = null, [property: JsonIgnore] string? Uuid = null);

/// <summary>Free memory now: RAM, and VRAM on each GPU in the order of <see cref="Machine.Gpus"/>, null where the driver doesn't say.</summary>
public sealed record FreeMemory(double RamGb, IReadOnlyList<double?> VramGb);

/// <summary>Finds what the machine has, and how much memory is free now.</summary>
public interface IMachineProbe
{
    Machine Describe();

    FreeMemory Free();
}

/// <summary>
/// The machine as found: RAM from GlobalMemoryStatusEx on Windows, from /proc/meminfo on Linux, and from the runtime elsewhere;
/// GPUs from each <see cref="IGpuSource"/>, NVIDIA's through NVML first and the others through Vulkan, which also gives each
/// NVIDIA GPU its place among Vulkan's devices, found by its UUID. A source whose library is missing, or fails, finds nothing.
/// </summary>
public sealed unsafe partial class SystemMachineProbe : IMachineProbe, IDisposable
{
    internal const double Gb = 1024d * 1024 * 1024;

    private readonly IReadOnlyList<IGpuSource> sources;
    private readonly IReadOnlyList<(IGpuSource Source, Gpu Gpu)> gpus;

    public SystemMachineProbe(Action<string>? log = null)
    {
        var nvidia = new NvmlGpus(log);
        var vulkan = new VulkanGpus(skipNvidia: nvidia.Gpus.Count > 0, log);
        sources = [nvidia, vulkan];
        gpus = [.. nvidia.Gpus.Select(gpu => ((IGpuSource)nvidia, gpu with { Vulkan = gpu.Uuid is { } uuid ? vulkan.IndexOf(uuid) : null })), .. vulkan.Gpus.Select(gpu => ((IGpuSource)vulkan, gpu))];
    }

    public Machine Describe()
    {
        var free = Free();
        return new(gpus.Select((found, index) => found.Gpu with { VramFreeGb = free.VramGb[index] }).ToList(), Math.Round(Ram().Total / Gb, 1), free.RamGb);
    }

    public FreeMemory Free() => new(Math.Round(Ram().Free / Gb, 1), sources.SelectMany(source => source.FreeVramGb()).ToList());

    public void Dispose()
    {
        foreach (var source in sources) source.Dispose();
    }

    /// <summary>
    /// The machine's RAM in bytes, and how much of it is free now. Windows gives both in one call. The runtime's figures, the last
    /// resort for what is free, describe the last garbage collection: before the first one, nothing is in use.
    /// </summary>
    private static (double Total, double Free) Ram()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)sizeof(MemoryStatus) };
            if (GlobalMemoryStatusEx(&status) != 0) return (status.TotalPhys, status.AvailPhys);
        }
        var runtime = GC.GetGCMemoryInfo();
        if (OperatingSystem.IsLinux())
        {
            var line = File.ReadLines("/proc/meminfo").FirstOrDefault(line => line.StartsWith("MemAvailable:", StringComparison.Ordinal));
            if (line is not null) return (runtime.TotalAvailableMemoryBytes, double.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * 1024);
        }
        return (runtime.TotalAvailableMemoryBytes, runtime.TotalAvailableMemoryBytes - runtime.MemoryLoadBytes);
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GlobalMemoryStatusEx(MemoryStatus* status);

    /// <summary>Windows' MEMORYSTATUSEX: physical memory, the page file and virtual address space, in bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }
}

/// <summary>A machine described by hand, as in tests or a config that overrides what is found.</summary>
public sealed class FixedMachineProbe(Machine machine) : IMachineProbe
{
    public Machine Describe() => machine;

    public FreeMemory Free() => new(machine.RamFreeGb, machine.Gpus.Select(gpu => gpu.VramFreeGb).ToList());
}
