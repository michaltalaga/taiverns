using Taiverns.Worker.Gpus;
using Taiverns.Worker.Plugins.Bloodshot;

namespace Taiverns.Worker.Tests;

/// <summary>Which Vulkan driver a GPU's is, so that a program that takes the first GPU it meets gets the right one alone.</summary>
public sealed class DisplayAdaptersTests
{
    private static readonly DisplayAdapter Integrated = new("AMD Radeon(TM) Graphics", @"PCI\VEN_1002&DEV_164E", ["amd.json"]);
    private static readonly DisplayAdapter Nvidia = new("NVIDIA GeForce", @"pci\ven_10de&dev_2d04", ["nvidia.json"]);

    [Fact]
    public void An_nvidia_card_beside_the_processors_own_gpu_gets_nvidias_driver_alone()
    {
        var card = new Gpu("a name only NVML gives it", ["cuda", "vulkan"], 8, null, Uuid: "GPU-1");

        Assert.Equal(Nvidia.VulkanDrivers, DisplayAdapters.VulkanDriversOf(card, [Integrated, Nvidia, Nvidia]));
    }

    [Fact]
    public void Another_gpu_gets_the_driver_of_the_adapter_of_its_name_and_none_where_windows_knows_no_such_adapter()
    {
        Assert.Equal(Integrated.VulkanDrivers, DisplayAdapters.VulkanDriversOf(new Gpu(Integrated.Name, ["vulkan"], 1, null), [Nvidia, Integrated]));
        Assert.Empty(DisplayAdapters.VulkanDriversOf(new Gpu("another", ["vulkan"], 1, null), [Nvidia, Integrated]));
    }

    [Fact]
    public void A_films_program_is_told_of_the_gpus_drivers_alone_and_of_nothing_where_they_arent_known()
    {
        Assert.Contains(FilmTools.Variables(FilmLight.Fastest, Nvidia.VulkanDrivers), variable => variable.Value == Nvidia.VulkanDrivers[0]);
        Assert.Empty(FilmTools.Variables(FilmLight.Fastest, []));
    }

    [Fact]
    public void Windows_lists_its_adapters()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.All(DisplayAdapters.All(), adapter => Assert.NotEmpty(adapter.Name));
        Assert.NotEmpty(DisplayAdapters.All());
    }
}
