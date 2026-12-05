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
