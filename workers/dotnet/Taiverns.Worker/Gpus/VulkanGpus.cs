using System.Runtime.InteropServices;
using System.Text;

namespace Taiverns.Worker.Gpus;

/// <summary>
/// GPUs through the Vulkan loader (vulkan-1.dll on Windows, libvulkan.so.1 on Linux): AMD's, Intel's, and NVIDIA's where NVML
/// found none. VRAM is the device-local memory; free VRAM comes from VK_EXT_memory_budget, and is null without it. Software
/// renderers (a CPU that Vulkan lists as a device) are left out. Each GPU keeps its place among the devices Vulkan lists, by
/// which an engine built on ggml is told to run on it; NVIDIA's, found through NVML, are found here by their UUID.
/// </summary>
public sealed unsafe class VulkanGpus : IGpuSource
{
    private const int Success = 0;
    private const int Incomplete = 5;
    private const uint NvidiaVendor = 0x10DE;
    private const uint Version11 = (1u << 22) | (1u << 12);
    private const int CpuDeviceType = 4;
    private const uint DeviceLocalHeap = 1;
    private const int MaxHeaps = 16;
    private const uint ApplicationInfoType = 0;
    private const uint InstanceCreateInfoType = 1;
    private const uint MemoryProperties2Type = 1000059006;
    private const uint MemoryBudgetType = 1000237000;
    private const uint Properties2Type = 1000059001;
    private const uint IdPropertiesType = 1000071004;

    private nint library;
    private nint instance;
    private readonly delegate* unmanaged<nint, nint, void> destroyInstance;
    private readonly delegate* unmanaged<nint, void*, void> getMemoryProperties2;
    private readonly List<(nint Device, bool Budget)> devices = [];
    private readonly List<string?> uuids = [];

    public VulkanGpus(bool skipNvidia, Logger? log = null)
    {
        if (!NativeLibrary.TryLoad(OperatingSystem.IsWindows() ? "vulkan-1.dll" : "libvulkan.so.1", out library)) return;
        try
        {
            var getProc = (delegate* unmanaged<nint, byte*, nint>)NativeLibrary.GetExport(library, "vkGetInstanceProcAddr");
            var apiVersion = Version11;
            var enumerateVersion = (delegate* unmanaged<uint*, int>)Proc(getProc, 0, "vkEnumerateInstanceVersion");
            if (enumerateVersion == null) apiVersion = 1u << 22;
            else if (enumerateVersion(&apiVersion) != Success || apiVersion > Version11) apiVersion = Version11;

            var createInstance = (delegate* unmanaged<InstanceCreateInfo*, nint, nint*, int>)Proc(getProc, 0, "vkCreateInstance");
            var name = "taiverns"u8;
            fixed (byte* applicationName = name)
            {
                var application = new ApplicationInfo { Type = ApplicationInfoType, Name = applicationName, ApiVersion = apiVersion };
                var create = new InstanceCreateInfo { Type = InstanceCreateInfoType, Application = &application };
                nint created;
                if (createInstance == null || createInstance(&create, 0, &created) != Success) { log?.Invoke("Vulkan didn't start: no GPUs found through it.", Tone.Warning); Close(); return; }
                instance = created;
            }
            destroyInstance = (delegate* unmanaged<nint, nint, void>)Proc(getProc, instance, "vkDestroyInstance");
            var enumerateDevices = (delegate* unmanaged<nint, uint*, nint*, int>)Proc(getProc, instance, "vkEnumeratePhysicalDevices");
            var getProperties = (delegate* unmanaged<nint, void*, void>)Proc(getProc, instance, "vkGetPhysicalDeviceProperties");
            var getMemoryProperties = (delegate* unmanaged<nint, void*, void>)Proc(getProc, instance, "vkGetPhysicalDeviceMemoryProperties");
            var enumerateExtensions = (delegate* unmanaged<nint, byte*, uint*, void*, int>)Proc(getProc, instance, "vkEnumerateDeviceExtensionProperties");
            if (apiVersion >= Version11) getMemoryProperties2 = (delegate* unmanaged<nint, void*, void>)Proc(getProc, instance, "vkGetPhysicalDeviceMemoryProperties2");
            var getProperties2 = apiVersion >= Version11 ? (delegate* unmanaged<nint, void*, void>)Proc(getProc, instance, "vkGetPhysicalDeviceProperties2") : null;

            uint count;
            if (enumerateDevices(instance, &count, null) != Success) count = 0;
            var handles = new nint[count];
            fixed (nint* found = handles) if (count > 0 && enumerateDevices(instance, &count, found) is not (Success or Incomplete)) count = 0;

            var gpus = new List<Gpu>();
            var properties = new byte[1024];
            var memory = new byte[1024];
            for (var index = 0; index < count; index++)
            {
                var device = handles[index];
                fixed (byte* buffer = properties) getProperties(device, buffer);
                uuids.Add(getProperties2 != null && BitConverter.ToUInt32(properties, 0) >= Version11 ? Uuid(getProperties2, device) : null);
                var vendor = BitConverter.ToUInt32(properties, 8);
                var type = BitConverter.ToInt32(properties, 16);
                if (type == CpuDeviceType || skipNvidia && vendor == NvidiaVendor) continue;
                var deviceName = Encoding.UTF8.GetString(properties.AsSpan(20, 256)).TrimEnd('\0');

                fixed (byte* buffer = memory) getMemoryProperties(device, buffer);
                var total = DeviceLocalHeaps(memory, 0).Sum(heap => (double)heap.Size);
                var budget = getMemoryProperties2 != null && HasExtension(enumerateExtensions, device, "VK_EXT_memory_budget");
                devices.Add((device, budget));
                gpus.Add(new Gpu(deviceName, ["vulkan"], Math.Round(total / SystemMachineProbe.Gb, 1), FreeGb(device, budget), Vulkan: index));
            }
            Gpus = gpus;
        }
        catch (EntryPointNotFoundException missing)
        {
            log?.Invoke($"The Vulkan loader is incomplete ({missing.Message}): no GPUs found through it.", Tone.Warning);
            Close();
        }
    }

    public IReadOnlyList<Gpu> Gpus { get; private set; } = [];

    public IReadOnlyList<double?> FreeVramGb() => devices.Select(device => FreeGb(device.Device, device.Budget)).ToList();

    public void Dispose() => Close();

    /// <summary>The place among the devices Vulkan lists of the one with this UUID, written as NVML writes it; null where none has it.</summary>
    public int? IndexOf(string uuid) => uuids.FindIndex(found => string.Equals(found, uuid, StringComparison.OrdinalIgnoreCase)) is var at and >= 0 ? at : null;

    /// <summary>A device's UUID from VkPhysicalDeviceIDProperties, which for an NVIDIA GPU is the one NVML gives.</summary>
    private static string Uuid(delegate* unmanaged<nint, void*, void> getProperties2, nint device)
    {
        // VkPhysicalDeviceProperties2 { sType, pNext, VkPhysicalDeviceProperties }, chained to
        // VkPhysicalDeviceIDProperties { sType, pNext, deviceUUID[16], driverUUID[16], deviceLUID[8], deviceNodeMask, deviceLUIDValid }.
        var properties = new byte[1024];
        var id = new byte[64];
        fixed (byte* buffer = properties)
        fixed (byte* chained = id)
        {
            *(uint*)buffer = Properties2Type;
            *(nint*)(buffer + 8) = (nint)chained;
            *(uint*)chained = IdPropertiesType;
            getProperties2(device, buffer);
        }
        return NvmlUuid(id.AsSpan(16, 16));
    }

    /// <summary>A GPU's 16 bytes of UUID as NVML writes them: "GPU-", then in hex, grouped 4, 2, 2, 2 and 6 bytes.</summary>
    internal static string NvmlUuid(ReadOnlySpan<byte> bytes)
    {
        var hex = Convert.ToHexStringLower(bytes);
        return $"GPU-{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    /// <summary>The free device-local memory: each heap's budget less what is used of it, from VK_EXT_memory_budget.</summary>
    private double? FreeGb(nint device, bool budget)
    {
        if (!budget) return null;
        // VkPhysicalDeviceMemoryProperties2 { sType, pNext, VkPhysicalDeviceMemoryProperties }, chained to
        // VkPhysicalDeviceMemoryBudgetPropertiesEXT { sType, pNext, heapBudget[16], heapUsage[16] }.
        var properties = new byte[16 + MemoryPropertiesSize];
        var budgets = new byte[16 + 2 * MaxHeaps * 8];
        fixed (byte* chained = budgets)
        fixed (byte* buffer = properties)
        {
            *(uint*)chained = MemoryBudgetType;
            *(uint*)buffer = MemoryProperties2Type;
            *(nint*)(buffer + 8) = (nint)chained;
            getMemoryProperties2(device, buffer);
        }
        var free = 0d;
        foreach (var (heap, _) in DeviceLocalHeaps(properties, 16))
        {
            var heapBudget = BitConverter.ToUInt64(budgets, 16 + heap * 8);
            var heapUsage = BitConverter.ToUInt64(budgets, 16 + MaxHeaps * 8 + heap * 8);
            free += heapBudget > heapUsage ? heapBudget - heapUsage : 0;
        }
        return Math.Round(free / SystemMachineProbe.Gb, 1);
    }

    // VkPhysicalDeviceMemoryProperties: memoryTypeCount, memoryTypes[32] (8 bytes each), memoryHeapCount, then (8-aligned)
    // memoryHeaps[16] { VkDeviceSize size; VkMemoryHeapFlags flags; } of 16 bytes each.
    private const int HeapCountOffset = 4 + 32 * 8;
    private const int HeapsOffset = HeapCountOffset + 4;
    private const int MemoryPropertiesSize = HeapsOffset + MaxHeaps * 16;

    private static IEnumerable<(int Index, ulong Size)> DeviceLocalHeaps(byte[] memory, int offset)
    {
        var heaps = Math.Min(BitConverter.ToUInt32(memory, offset + HeapCountOffset), MaxHeaps);
        for (var heap = 0; heap < heaps; heap++)
        {
            var at = offset + HeapsOffset + heap * 16;
            if ((BitConverter.ToUInt32(memory, at + 8) & DeviceLocalHeap) != 0) yield return (heap, BitConverter.ToUInt64(memory, at));
        }
    }

    private static bool HasExtension(delegate* unmanaged<nint, byte*, uint*, void*, int> enumerate, nint device, string extension)
    {
        // VkExtensionProperties { char extensionName[256]; uint32_t specVersion; }
        const int size = 260;
        uint count;
        if (enumerate(device, null, &count, null) != Success || count == 0) return false;
        var extensions = new byte[count * size];
        fixed (byte* buffer = extensions) if (enumerate(device, null, &count, buffer) is not (Success or Incomplete)) return false;
        for (var index = 0; index < count; index++)
            if (Encoding.ASCII.GetString(extensions.AsSpan(index * size, 256)).TrimEnd('\0') == extension) return true;
        return false;
    }

    private static nint Proc(delegate* unmanaged<nint, byte*, nint> getProc, nint instance, string name)
    {
        var bytes = Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* pointer = bytes) return getProc(instance, pointer);
    }

    private void Close()
    {
        devices.Clear();
        uuids.Clear();
        Gpus = [];
        if (instance != 0 && destroyInstance != null) destroyInstance(instance, 0);
        instance = 0;
        if (library != 0) NativeLibrary.Free(library);
        library = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ApplicationInfo
    {
        public uint Type;
        public void* Next;
        public byte* Name;
        public uint Version;
        public byte* EngineName;
        public uint EngineVersion;
        public uint ApiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InstanceCreateInfo
    {
        public uint Type;
        public void* Next;
        public uint Flags;
        public ApplicationInfo* Application;
        public uint LayerCount;
        public byte** Layers;
        public uint ExtensionCount;
        public byte** Extensions;
    }
}
