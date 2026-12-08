using System.Runtime.InteropServices;
using System.Text;

namespace Taiverns.Worker.Gpus;

/// <summary>A way of finding GPUs, and their free VRAM now. Each GPU found has one entry in <see cref="FreeVramGb"/>, in the same order.</summary>
public interface IGpuSource : IDisposable
{
    IReadOnlyList<Gpu> Gpus { get; }

    IReadOnlyList<double?> FreeVramGb();
}

/// <summary>
/// NVIDIA's GPUs, through NVML, the management library that comes with NVIDIA's driver (nvml.dll on Windows,
/// libnvidia-ml.so.1 on Linux). An NVIDIA GPU runs both CUDA and Vulkan builds of an engine.
/// </summary>
public sealed unsafe class NvmlGpus : IGpuSource
{
    private const int Success = 0;
    private const int NameLength = 96;

    private nint library;
    private readonly delegate* unmanaged<nint, NvmlMemory*, int> getMemoryInfo;
    private readonly delegate* unmanaged<int> shutdown;
    private readonly List<nint> devices = [];

    public NvmlGpus(Action<string>? log = null)
    {
        if (!NativeLibrary.TryLoad(OperatingSystem.IsWindows() ? "nvml.dll" : "libnvidia-ml.so.1", out library)) return;
        try
        {
            var init = (delegate* unmanaged<int>)NativeLibrary.GetExport(library, "nvmlInit_v2");
            if (init() is var started and not Success) { log?.Invoke($"NVML didn't start (error {started}): no NVIDIA GPUs found."); Close(); return; }
            shutdown = (delegate* unmanaged<int>)NativeLibrary.GetExport(library, "nvmlShutdown");
            var getCount = (delegate* unmanaged<uint*, int>)NativeLibrary.GetExport(library, "nvmlDeviceGetCount_v2");
            var getHandle = (delegate* unmanaged<uint, nint*, int>)NativeLibrary.GetExport(library, "nvmlDeviceGetHandleByIndex_v2");
            var getName = (delegate* unmanaged<nint, byte*, uint, int>)NativeLibrary.GetExport(library, "nvmlDeviceGetName");
            getMemoryInfo = (delegate* unmanaged<nint, NvmlMemory*, int>)NativeLibrary.GetExport(library, "nvmlDeviceGetMemoryInfo");

            uint count;
            if (getCount(&count) != Success) count = 0;
            var gpus = new List<Gpu>();
            var name = stackalloc byte[NameLength];
            for (uint index = 0; index < count; index++)
            {
                nint device;
                NvmlMemory memory;
                if (getHandle(index, &device) != Success || getMemoryInfo(device, &memory) != Success) continue;
                var named = getName(device, name, NameLength) == Success;
                devices.Add(device);
                gpus.Add(new Gpu(named ? Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name)) : $"NVIDIA GPU {index}", ["cuda", "vulkan"], Math.Round(memory.Total / SystemMachineProbe.Gb, 1), Math.Round(memory.Free / SystemMachineProbe.Gb, 1)));
            }
            Gpus = gpus;
        }
        catch (EntryPointNotFoundException missing)
        {
            log?.Invoke($"NVML is too old ({missing.Message}): no NVIDIA GPUs found.");
            Close();
        }
    }

    public IReadOnlyList<Gpu> Gpus { get; private set; } = [];

    public IReadOnlyList<double?> FreeVramGb()
    {
        var free = new List<double?>(devices.Count);
        foreach (var device in devices)
        {
            NvmlMemory memory;
            free.Add(getMemoryInfo(device, &memory) == Success ? Math.Round(memory.Free / SystemMachineProbe.Gb, 1) : null);
        }
        return free;
    }

    public void Dispose() => Close();

    private void Close()
    {
        if (library == 0) return;
        if (shutdown != null) shutdown();
        devices.Clear();
        Gpus = [];
        NativeLibrary.Free(library);
        library = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }
}
