using System.Text.Json;
using Taiverns.Worker.Gpus;

namespace Taiverns.Worker.Tests;

public sealed class MachineTests
{
    [Fact]
    public void The_system_probe_gives_free_vram_for_each_gpu_it_finds_and_doesnt_fail_where_no_driver_is_installed()
    {
        using var probe = new SystemMachineProbe();

        var machine = probe.Describe();

        Assert.Equal(machine.Gpus.Count, probe.Free().VramGb.Count);
        Assert.Equal(machine.Gpus.Select(gpu => gpu.VramFreeGb.HasValue), probe.Free().VramGb.Select(free => free.HasValue));
    }

    [Fact]
    public void An_NVIDIA_GPU_found_says_the_CUDA_its_driver_runs_and_its_compute_capability_and_no_other_GPU_does()
    {
        using var probe = new SystemMachineProbe();

        foreach (var gpu in probe.Describe().Gpus)
        {
            var nvidia = gpu.Backends.Contains("cuda");
            Assert.Equal(nvidia, gpu.Cuda is { Major: > 0 });
            Assert.Equal(nvidia, gpu.Capability is { Major: > 0 });
        }
    }

    [Fact]
    public void Each_GPU_found_says_how_an_engine_is_told_to_run_on_it_an_NVIDIA_one_by_its_UUID_and_any_other_by_its_place_among_Vulkan_s_devices()
    {
        using var probe = new SystemMachineProbe();
        var gpus = probe.Describe().Gpus;

        foreach (var gpu in gpus)
        {
            var nvidia = gpu.Backends.Contains("cuda");
            Assert.Equal(nvidia, gpu.Uuid is not null);
            if (!nvidia) Assert.NotNull(gpu.Vulkan);
        }
        var places = gpus.Select(gpu => gpu.Vulkan).OfType<int>().ToList();
        Assert.Equal(places.Count, places.Distinct().Count());
    }

    [Fact]
    public void A_device_s_UUID_from_Vulkan_is_written_as_NVML_writes_an_NVIDIA_GPU_s_so_that_the_two_are_found_to_be_one()
    {
        var bytes = Enumerable.Range(0, 16).Select(at => (byte)(at * 17)).ToArray();

        Assert.Equal("GPU-" + new Guid(bytes, bigEndian: true).ToString("D"), VulkanGpus.NvmlUuid(bytes));
    }

    [Fact]
    public void How_an_engine_is_told_to_run_on_a_GPU_stays_on_the_machine()
    {
        var gpu = new Gpu("a GPU", ["cuda", "vulkan"], 16, 12, new Version(13, 1), new Version(8, 9));

        Assert.Equal(JsonSerializer.Serialize(gpu, JsonSerializerOptions.Web), JsonSerializer.Serialize(gpu with { Vulkan = 1, Uuid = "GPU-1" }, JsonSerializerOptions.Web));
    }

    [Theory]
    [InlineData(13010, 13, 1)]
    [InlineData(12040, 12, 4)]
    [InlineData(11080, 11, 8)]
    public void NVML_s_number_for_a_CUDA_version_is_its_major_and_minor_version(int number, int major, int minor)
    {
        Assert.Equal(new Version(major, minor), Gpus.NvmlGpus.CudaVersion(number));
    }

    [Fact]
    public void The_system_probe_finds_some_ram_free_and_no_more_than_the_machine_has()
    {
        using var probe = new SystemMachineProbe();

        var machine = probe.Describe();

        Assert.InRange(probe.Free().RamGb, double.Epsilon, machine.RamTotalGb);
    }

    [Fact]
    public void A_gpu_whose_driver_doesnt_say_whats_free_reports_no_free_vram()
    {
        var probe = new FixedMachineProbe(new Machine([new Gpu("a GPU that doesn't say", ["vulkan"], 8, null)], 32, 20));

        Assert.Equal([null], probe.Free().VramGb);
    }
}
