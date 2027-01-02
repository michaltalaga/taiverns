using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace Taiverns.Worker.Gpus;

/// <summary>A display adapter as Windows lists it: its name, its PCI id, and the files that tell Vulkan of its driver.</summary>
internal sealed record DisplayAdapter(string Name, string Device, IReadOnlyList<string> VulkanDrivers);

/// <summary>
/// The display adapters of a Windows machine, from the registry, where Vulkan's loader finds its drivers too. They tell which driver is a
/// GPU's, so that a program that takes the first GPU it meets can be given that one alone.
/// </summary>
internal static class DisplayAdapters
{
    private const string Adapters = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>How the PCI id of an NVIDIA card says whose it is.</summary>
    private const string Nvidia = "VEN_10DE";

    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<DisplayAdapter> All()
    {
        try
        {
            using var adapters = Registry.LocalMachine.OpenSubKey(Adapters);
            // Its other keys aren't adapters, and a person may not open them.
            return adapters is null ? [] : [.. adapters.GetSubKeyNames().Where(name => name.All(char.IsAsciiDigit)).Select(name => Read(adapters, name)).OfType<DisplayAdapter>()];
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException) { return []; }
    }

    /// <summary>
    /// The files that tell Vulkan of this GPU's driver, as <c>VK_DRIVER_FILES</c> takes them; none where no adapter is the GPU. NVIDIA's are
    /// known by who made them, since NVML and Windows may name a card differently.
    /// </summary>
    public static IReadOnlyList<string> VulkanDriversOf(Gpu gpu, IEnumerable<DisplayAdapter> adapters) =>
        [.. adapters.Where(adapter => gpu.Uuid is not null ? adapter.Device.Contains(Nvidia, StringComparison.OrdinalIgnoreCase) : adapter.Name == gpu.Name).SelectMany(adapter => adapter.VulkanDrivers).Distinct(StringComparer.OrdinalIgnoreCase)];

    [SupportedOSPlatform("windows")]
    private static DisplayAdapter? Read(RegistryKey adapters, string key)
    {
        using var adapter = adapters.OpenSubKey(key);
        if (adapter?.GetValue("DriverDesc") is not string name) return null;
        var drivers = adapter.GetValue("VulkanDriverName") switch { string file => [file], string[] files => files, _ => [] };
        // An adapter taken out of the machine leaves its key behind.
        return new(name, adapter.GetValue("MatchingDeviceId") as string ?? "", [.. drivers.Where(File.Exists)]);
    }
}
