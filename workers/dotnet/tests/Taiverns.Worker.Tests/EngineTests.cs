using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Page;

namespace Taiverns.Worker.Tests;

/// <summary>A release of a made-up engine, with zips that are really served, and the GPUs of a few machines.</summary>
internal static class Engines
{
    public static readonly Platform Windows = new(EngineOs.Windows, Architecture.X64), Linux = new(EngineOs.Linux, Architecture.X64), Mac = new(EngineOs.MacOS, Architecture.Arm64);

    public static readonly Gpu Nvidia = new("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15), Amd = new("an AMD GPU", ["vulkan"], 8, 7);

    /// <summary>A zip holding one file, its bytes, and its archive in a release.</summary>
    public static (EngineArchive Archive, byte[] Bytes) Zip(string name, string file, string text)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry(file).Open());
            writer.Write(text);
        }
        var bytes = memory.ToArray();
        return (new EngineArchive(new Uri($"https://engines.example/{name}.zip"), Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length), bytes);
    }

    /// <summary>
    /// A release with a CUDA build in two archives (the engine and a runtime), Vulkan and CPU builds for Windows, Vulkan and CPU
    /// builds for Linux, and a Metal one for the Mac; and the files to serve for it. The CUDA build is the biggest.
    /// </summary>
    public static (EngineRelease Release, Dictionary<string, byte[]> Files) Release(string tag = "v1")
    {
        var files = new Dictionary<string, byte[]>();
        EngineArchive Served(string name, string file, string text)
        {
            var (archive, bytes) = Zip($"{tag}/{name}", file, text);
            files[archive.Url.AbsolutePath] = bytes;
            return archive;
        }
        var bigText = new string('c', 4000);
        return (new EngineRelease("my-engine", tag, "abc1234",
        [
            new("cuda", "CUDA", Windows, EngineBackend.Cuda, [Served("cuda", "engine.dll", bigText), Served("runtime", "runtime.dll", bigText)]),
            new("vulkan", "Vulkan", Windows, EngineBackend.Vulkan, [Served("vulkan", "engine.dll", "vulkan")]),
            new("cpu", "CPU", Windows, EngineBackend.Cpu, [Served("cpu", "engine.dll", "cpu")]),
            new("vulkan", "Vulkan", Linux, EngineBackend.Vulkan, [Served("linux-vulkan", "libengine.so", "vulkan")]),
            new("cpu", "CPU", Linux, EngineBackend.Cpu, [Served("linux-cpu", "libengine.so", "cpu")]),
            new("metal", "Metal", Mac, EngineBackend.Metal, [Served("metal", "libengine.dylib", "metal")]),
        ]), files);
    }

    public static EngineBuild Build(this EngineRelease release, Platform platform, string name) => release.For(platform).Single(build => build.Name == name);

    public static EngineState Waiting(string plugin, EngineBuild build, params EngineBuild[] others) => new(plugin, "my-engine", "v1", EngineOffer.Of(build), "for a GPU", EnginePhase.Waiting, DateTimeOffset.UtcNow, others.Select(EngineOffer.Of).ToList());
}

public sealed class EngineChooserTests
{
    private readonly EngineRelease release = Engines.Release().Release;

    [Fact]
    public void An_NVIDIA_GPU_gets_the_CUDA_build_and_is_offered_the_smaller_Vulkan_one()
    {
        var choice = EngineChooser.Choose(release, Engines.Windows, [Engines.Nvidia]);

        Assert.Same(release.Build(Engines.Windows, "cuda"), choice.Build);
        Assert.Equal([release.Build(Engines.Windows, "vulkan")], choice.Others);
    }

    [Fact]
    public void Another_GPU_gets_the_Vulkan_build()
    {
        var choice = EngineChooser.Choose(release, Engines.Windows, [Engines.Amd]);

        Assert.Same(release.Build(Engines.Windows, "vulkan"), choice.Build);
        Assert.Empty(choice.Others);
    }

    [Fact]
    public void Of_two_GPUs_the_NVIDIA_one_decides()
    {
        Assert.Same(release.Build(Engines.Windows, "cuda"), EngineChooser.Choose(release, Engines.Windows, [Engines.Amd, Engines.Nvidia]).Build);
    }

    [Fact]
    public void No_GPU_gets_the_CPU_build()
    {
        Assert.Same(release.Build(Engines.Windows, "cpu"), EngineChooser.Choose(release, Engines.Windows, []).Build);
    }

    [Fact]
    public void An_NVIDIA_GPU_without_a_CUDA_build_for_its_system_gets_the_Vulkan_build()
    {
        Assert.Same(release.Build(Engines.Linux, "vulkan"), EngineChooser.Choose(release, Engines.Linux, [Engines.Nvidia]).Build);
    }

    /// <summary>The release with a second CUDA build for Windows, as engines publish one for older drivers and cards: the first needs CUDA 13 and a card of 7.5, the second, smaller, CUDA 12 and 6.0.</summary>
    private EngineRelease TwoCudas()
    {
        var first = release.Build(Engines.Windows, "cuda");
        var newer = first with { Cuda = new CudaNeeds(13, new Version(7, 5)) };
        var older = first with { Name = "cuda12", Label = "CUDA 12", Archives = [first.Archives[0]], Cuda = new CudaNeeds(12, new Version(6, 0)) };
        return release with { Builds = [.. release.Builds.Select(build => ReferenceEquals(build, first) ? newer : build), older] };
    }

    private static Gpu NvidiaWith(string? cuda, string? capability) => Engines.Nvidia with { Cuda = cuda is null ? null : Version.Parse(cuda), Capability = capability is null ? null : Version.Parse(capability) };

    [Theory]
    [InlineData("13.1", "8.9", "cuda")]
    [InlineData("13.0", "7.5", "cuda")]
    [InlineData("12.8", "8.9", "cuda12")]
    [InlineData("13.1", "6.1", "cuda12")]
    [InlineData(null, null, "cuda")]
    [InlineData(null, "6.1", "cuda12")]
    public void Of_several_CUDA_builds_an_NVIDIA_GPU_gets_the_newest_its_driver_and_card_run(string? cuda, string? capability, string chosen)
    {
        var twoCudas = TwoCudas();

        Assert.Same(twoCudas.Build(Engines.Windows, chosen), EngineChooser.Choose(twoCudas, Engines.Windows, [NvidiaWith(cuda, capability)]).Build);
    }

    /// <summary>A build compiled as machine code alone, for 7.5, 8.0, 8.6, 8.9 and 12.0, whose libraries run from 7.5 on.</summary>
    [Theory]
    [InlineData("7.5", true)]
    [InlineData("8.0", true)]
    [InlineData("8.7", true)]
    [InlineData("8.9", true)]
    [InlineData("12.1", true)]
    [InlineData("7.0", false)]
    [InlineData("9.0", false)]
    [InlineData("10.3", false)]
    public void A_build_with_machine_code_alone_runs_on_the_cards_of_each_major_version_it_has_code_for_from_its_capability_on(string capability, bool runs)
    {
        var needs = new CudaNeeds(13, new Version(7, 5), [new(7, 5), new(8, 0), new(8, 6), new(8, 9), new(12, 0)]);
        var build = release.Build(Engines.Windows, "cuda") with { Cuda = needs };
        var gpu = NvidiaWith("13.1", capability);

        Assert.Equal(runs, build.RunsOn(gpu));
        if (!runs) Assert.Contains(capability, needs.WhyNot(gpu), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_newest_CUDA_build_that_runs_is_offered_and_smaller_builds_of_other_kinds_beside_it()
    {
        var twoCudas = TwoCudas();

        var choice = EngineChooser.Choose(twoCudas, Engines.Windows, [NvidiaWith("13.1", "8.9")]);

        Assert.Same(twoCudas.Build(Engines.Windows, "cuda"), choice.Build);
        Assert.DoesNotContain(choice.Others, build => build.Backend == EngineBackend.Cuda);
        Assert.Contains(twoCudas.Build(Engines.Windows, "vulkan"), choice.Others);
    }

    [Fact]
    public void A_build_asked_for_leaves_the_newest_CUDA_build_that_runs_offered_and_no_older_one()
    {
        // Every CUDA build smaller than the Vulkan one asked for, so that size alone would offer both.
        var twoCudas = TwoCudas();
        var sized = twoCudas with { Builds = [.. twoCudas.Builds.Select(build => build with { Archives = [build.Archives[0] with { Size = build.Backend == EngineBackend.Vulkan ? 100 : 10 }] })] };

        var others = EngineChooser.Choose(sized, Engines.Windows, [NvidiaWith("13.1", "8.9")], asked: "vulkan").Others;

        Assert.Equal([sized.Build(Engines.Windows, "cuda")], others.Where(build => build.Backend == EngineBackend.Cuda));
    }

    [Theory]
    [InlineData("11.8", "8.9")]
    [InlineData("13.1", "5.2")]
    public void Where_no_CUDA_build_runs_on_the_NVIDIA_GPU_it_gets_the_Vulkan_build_else_the_CPU_one_and_is_told_why(string cuda, string capability)
    {
        var twoCudas = TwoCudas();
        var withoutVulkan = twoCudas with { Builds = [.. twoCudas.Builds.Where(build => build.Backend != EngineBackend.Vulkan)] };
        var gpu = NvidiaWith(cuda, capability);
        var lacking = Version.Parse(cuda) < new Version(12, 0) ? cuda : capability;

        var choice = EngineChooser.Choose(twoCudas, Engines.Windows, [gpu]);
        var onCpu = EngineChooser.Choose(withoutVulkan, Engines.Windows, [gpu]);

        Assert.Same(twoCudas.Build(Engines.Windows, "vulkan"), choice.Build);
        Assert.Contains(lacking, choice.Why, StringComparison.Ordinal);
        Assert.DoesNotContain(choice.Others, build => build.Backend == EngineBackend.Cuda);
        Assert.Same(withoutVulkan.Build(Engines.Windows, "cpu"), onCpu.Build);
        Assert.Contains(lacking, onCpu.Why, StringComparison.Ordinal);
        Assert.Null(EngineChooser.Choose(twoCudas with { Builds = [.. twoCudas.Builds.Where(build => build.Backend == EngineBackend.Cuda)] }, Engines.Windows, [gpu]).Build);
    }

    [Fact]
    public void A_Mac_gets_the_Metal_build()
    {
        Assert.Same(release.Build(Engines.Mac, "metal"), EngineChooser.Choose(release, Engines.Mac, []).Build);
    }

    [Fact]
    public void A_Mac_gets_the_Core_ML_build_where_the_release_has_no_Metal_one()
    {
        var coreMl = new EngineBuild("coreml", "Core ML", Engines.Mac, EngineBackend.CoreMl, [Engines.Zip("coreml", "libengine.dylib", "coreml").Archive]);
        var withoutMetal = release with { Builds = [.. release.Builds.Where(build => build.Backend != EngineBackend.Metal), coreMl] };
        var withBoth = release with { Builds = [.. release.Builds, coreMl] };

        Assert.Same(coreMl, EngineChooser.Choose(withoutMetal, Engines.Mac, []).Build);
        Assert.Same(withBoth.Build(Engines.Mac, "metal"), EngineChooser.Choose(withBoth, Engines.Mac, []).Build);
    }

    [Fact]
    public void A_build_asked_for_is_taken_over_the_one_the_GPU_would_get()
    {
        Assert.Same(release.Build(Engines.Windows, "cpu"), EngineChooser.Choose(release, Engines.Windows, [Engines.Nvidia], asked: "cpu").Build);
        Assert.Throws<EngineException>(() => EngineChooser.Choose(release, Engines.Windows, [Engines.Nvidia], asked: "metal"));
    }

    [Fact]
    public void A_system_without_builds_gets_none()
    {
        Assert.Null(EngineChooser.Choose(release, new Platform(EngineOs.Linux, Architecture.Arm64), [Engines.Nvidia]).Build);
        Assert.Null(EngineChooser.Choose(release, null, []).Build);
    }

    [Fact]
    public void Where_the_release_offers_it_the_CPU_build_is_offered_beside_the_GPUs()
    {
        var offered = release with { CpuOffered = true };

        var choice = EngineChooser.Choose(offered, Engines.Windows, [Engines.Nvidia]);

        Assert.Same(offered.Build(Engines.Windows, "cuda"), choice.Build);
        Assert.Contains(offered.Build(Engines.Windows, "cpu"), choice.Others);
        Assert.Contains(offered.Build(Engines.Windows, "vulkan"), choice.Others);
        Assert.DoesNotContain(release.Build(Engines.Windows, "cpu"), EngineChooser.Choose(release, Engines.Windows, [Engines.Nvidia]).Others);
    }

    [Fact]
    public void A_build_runs_on_the_GPU_it_was_chosen_for_the_NVIDIA_one_for_CUDA_and_for_Vulkan_and_else_the_first_Vulkan_lists()
    {
        var cuda = release.Build(Engines.Windows, "cuda");
        var vulkan = release.Build(Engines.Windows, "vulkan");
        var secondAmd = Engines.Amd with { Name = "another AMD GPU" };

        Assert.Same(Engines.Nvidia, EngineChooser.GpuFor(cuda, [Engines.Amd, Engines.Nvidia]));
        Assert.Same(Engines.Nvidia, EngineChooser.GpuFor(vulkan, [Engines.Amd, Engines.Nvidia]));
        Assert.Same(Engines.Amd, EngineChooser.GpuFor(vulkan, [Engines.Amd, secondAmd]));
        Assert.Same(Engines.Nvidia, EngineChooser.GpuFor(null, [Engines.Amd, Engines.Nvidia]));
        Assert.Null(EngineChooser.GpuFor(release.Build(Engines.Windows, "cpu"), [Engines.Nvidia]));
        Assert.Null(EngineChooser.GpuFor(cuda, [Engines.Amd]));
        Assert.Null(EngineChooser.GpuFor(vulkan, []));
    }

    [Fact]
    public void The_GPU_a_build_runs_on_is_the_one_its_choice_names()
    {
        foreach (var gpus in new[] { [Engines.Nvidia], [Engines.Amd], new[] { Engines.Amd, Engines.Nvidia } })
        {
            var choice = EngineChooser.Choose(release, Engines.Windows, gpus);
            Assert.Contains(EngineChooser.GpuFor(choice.Build, gpus)!.Name, choice.Why);
        }
    }

    [Fact]
    public void An_engine_option_names_its_plugin_unless_only_one_has_an_engine()
    {
        Assert.Equal("cpu", EngineOptions.PerPlugin("--engine-build", ["cpu"], ["one"])["one"]);
        Assert.Equal("cpu", EngineOptions.PerPlugin("--engine-build", ["two=cpu"], ["one", "two"])["two"]);
        Assert.Throws<EngineException>(() => EngineOptions.PerPlugin("--engine-build", ["cpu"], ["one", "two"]));
        Assert.Throws<EngineException>(() => EngineOptions.PerPlugin("--engine-build", ["cpu"], []));
    }
}

public sealed class EngineStoreTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-engines-");
    private readonly (EngineRelease Release, Dictionary<string, byte[]> Files) served = Engines.Release();

    public void Dispose() => folder.Delete(recursive: true);

    private EngineStore Store() => new([new DirectoryInfo(Path.Combine(folder.FullName, "beside")), new DirectoryInfo(Path.Combine(folder.FullName, "local"))]);

    private Task<DirectoryInfo> InstallAsync(EngineStore store, EngineBuild build, FakeServer server, List<long>? progress = null, EngineRelease? release = null) =>
        store.InstallAsync("my-plugin", release ?? served.Release, build, new HttpClient(server), bytes => progress?.Add(bytes), () => { }, CancellationToken.None);

    [Fact]
    public async Task A_build_is_downloaded_checked_unpacked_and_found_once_complete()
    {
        var store = Store();
        var build = served.Release.Build(Engines.Windows, "cuda");
        var progress = new List<long>();
        Assert.Null(store.Find("my-plugin", served.Release, build));

        var installed = await InstallAsync(store, build, FakeServer.Files(served.Files), progress);

        Assert.Equal(installed.FullName, store.Find("my-plugin", served.Release, build)?.FullName);
        Assert.True(File.Exists(Path.Combine(installed.FullName, "engine.dll")));
        Assert.True(File.Exists(Path.Combine(installed.FullName, "runtime.dll")));
        Assert.Equal(build.Size, progress[^1]);
        Assert.Null(store.Find("my-plugin", served.Release, served.Release.Build(Engines.Windows, "vulkan")));
        Assert.DoesNotContain(Directory.EnumerateFiles(store.Roots[0].FullName, "*", SearchOption.AllDirectories), file => Path.GetDirectoryName(file)!.EndsWith(".downloads", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_download_that_broke_off_is_resumed_where_it_stopped()
    {
        var store = Store();
        var build = served.Release.Build(Engines.Windows, "vulkan");
        var archive = build.Archives[0];
        var bytes = served.Files[archive.Url.AbsolutePath];
        var partial = new FileInfo(Path.Combine(store.Roots[0].FullName, "my-plugin", ".downloads", archive.Sha256 + ".partial"));
        partial.Directory!.Create();
        await File.WriteAllBytesAsync(partial.FullName, bytes[..(bytes.Length / 2)]);
        var server = FakeServer.Files(served.Files);
        Assert.Equal(bytes.Length / 2, store.Downloaded("my-plugin", served.Release, build));

        var installed = await InstallAsync(store, build, server);

        Assert.Equal(bytes.Length / 2, server.Requests.Single().Headers.Range!.Ranges.Single().From);
        Assert.NotNull(store.Find("my-plugin", served.Release, build));
        Assert.True(File.Exists(Path.Combine(installed.FullName, "engine.dll")));
    }

    [Fact]
    public async Task Bytes_without_the_hash_named_are_thrown_away()
    {
        var store = Store();
        var build = served.Release.Build(Engines.Windows, "cpu");
        var other = Engines.Zip("other", "engine.dll", "not the engine").Bytes;
        var server = FakeServer.Files(new Dictionary<string, byte[]> { [build.Archives[0].Url.AbsolutePath] = other });

        await Assert.ThrowsAsync<EngineException>(() => InstallAsync(store, build, server));

        Assert.Null(store.Find("my-plugin", served.Release, build));
        Assert.Empty(Directory.EnumerateFiles(store.Roots[0].FullName, "*.partial", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_refused_download_says_so_without_trying_again()
    {
        var server = FakeServer.Files(new Dictionary<string, byte[]>());

        await Assert.ThrowsAsync<EngineException>(() => InstallAsync(Store(), served.Release.Build(Engines.Windows, "cpu"), server));

        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Where_the_first_place_cant_be_written_the_next_is_used()
    {
        var blocked = new FileInfo(Path.Combine(folder.FullName, "a file"));
        await File.WriteAllBytesAsync(blocked.FullName, []);
        var store = new EngineStore([new DirectoryInfo(Path.Combine(blocked.FullName, "engines")), new DirectoryInfo(Path.Combine(folder.FullName, "local"))]);
        var build = served.Release.Build(Engines.Windows, "cpu");

        var installed = await InstallAsync(store, build, FakeServer.Files(served.Files));

        Assert.StartsWith(store.Roots[1].FullName, installed.FullName, StringComparison.Ordinal);
        Assert.Equal(installed.FullName, store.Find("my-plugin", served.Release, build)?.FullName);
    }

    /// <summary>A release whose one build, for CUDA, has <paramref name="archives"/>; the same release and build, whatever its archives.</summary>
    private static EngineRelease WithCuda(params EngineArchive[] archives) => new("my-engine", "v1", "abc1234", [new("cuda", "CUDA", Engines.Windows, EngineBackend.Cuda, archives)]);

    private static (EngineArchive Archive, byte[] Bytes) Served(Dictionary<string, byte[]> files, string name, string file, string text)
    {
        var zip = Engines.Zip(name, file, text);
        files[zip.Archive.Url.AbsolutePath] = zip.Bytes;
        return zip;
    }

    [Fact]
    public async Task A_build_that_gained_an_archive_downloads_only_that_one_and_keeps_what_its_folder_holds_in_use()
    {
        var store = Store();
        var files = new Dictionary<string, byte[]>();
        var engine = Served(files, "engine", "engine.dll", "the engine");
        var gained = Served(files, "gained", "gained.dll", "a library it gained");
        var before = WithCuda(engine.Archive);
        var after = WithCuda(engine.Archive, gained.Archive);
        var build = after.Build(Engines.Windows, "cuda");
        var installed = await InstallAsync(store, before.Build(Engines.Windows, "cuda"), FakeServer.Files(files), release: before);
        var server = FakeServer.Files(files);
        var progress = new List<long>();
        Assert.Null(store.Find("my-plugin", after, build));
        Assert.Equal(engine.Archive.Size, store.Downloaded("my-plugin", after, build));

        // As a peon that has the engine loaded holds its files.
        using (File.Open(Path.Combine(installed.FullName, "engine.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(installed.FullName, (await InstallAsync(store, build, server, progress, after)).FullName);

        Assert.Equal(gained.Archive.Url, server.Requests.Single().RequestUri);
        Assert.Equal(engine.Archive.Size, progress[0]);
        Assert.Equal(build.Size, progress[^1]);
        Assert.Equal(installed.FullName, store.Find("my-plugin", after, build)?.FullName);
        Assert.True(File.Exists(Path.Combine(installed.FullName, "engine.dll")));
        Assert.True(File.Exists(Path.Combine(installed.FullName, "gained.dll")));
    }

    [Fact]
    public async Task A_build_held_where_it_cant_be_completed_is_copied_to_where_it_can_with_only_what_it_gained_downloaded()
    {
        var beside = new DirectoryInfo(Path.Combine(folder.FullName, "beside"));
        var files = new Dictionary<string, byte[]>();
        var engine = Served(files, "engine", "engine.dll", "the engine");
        var gained = Served(files, "gained", "gained.dll", "a library it gained");
        var before = WithCuda(engine.Archive);
        var after = WithCuda(engine.Archive, gained.Archive);
        var build = after.Build(Engines.Windows, "cuda");
        var old = await InstallAsync(new EngineStore([beside]), before.Build(Engines.Windows, "cuda"), FakeServer.Files(files), release: before);
        var store = new EngineStore([new DirectoryInfo(Path.Combine(folder.FullName, "home")), beside]);
        var server = FakeServer.Files(files);
        Assert.Equal(engine.Archive.Size, store.Downloaded("my-plugin", after, build));

        var installed = await InstallAsync(store, build, server, release: after);

        Assert.Equal(gained.Archive.Url, server.Requests.Single().RequestUri);
        Assert.StartsWith(store.Roots[0].FullName, installed.FullName, StringComparison.Ordinal);
        Assert.Equal(installed.FullName, store.Find("my-plugin", after, build)?.FullName);
        Assert.True(File.Exists(Path.Combine(installed.FullName, "engine.dll")));
        Assert.True(File.Exists(Path.Combine(installed.FullName, "gained.dll")));
        Assert.True(File.Exists(Path.Combine(old.FullName, "engine.dll")));
    }

    [Fact]
    public async Task A_build_that_lost_an_archive_is_downloaded_whole_in_place_of_what_its_folder_held()
    {
        var store = Store();
        var files = new Dictionary<string, byte[]>();
        var engine = Served(files, "engine", "engine.dll", "the engine");
        var lost = Served(files, "lost", "lost.dll", "a library it lost");
        var replaced = Served(files, "replaced", "engine.dll", "the engine, rebuilt");
        var before = WithCuda(engine.Archive, lost.Archive);
        var after = WithCuda(replaced.Archive);
        var build = after.Build(Engines.Windows, "cuda");
        await InstallAsync(store, before.Build(Engines.Windows, "cuda"), FakeServer.Files(files), release: before);
        Assert.Equal(0, store.Downloaded("my-plugin", after, build));

        var installed = await InstallAsync(store, build, FakeServer.Files(files), release: after);

        Assert.Equal("the engine, rebuilt", await File.ReadAllTextAsync(Path.Combine(installed.FullName, "engine.dll")));
        Assert.False(File.Exists(Path.Combine(installed.FullName, "lost.dll")));
        Assert.Equal(installed.FullName, store.Find("my-plugin", after, build)?.FullName);
    }

    [Fact]
    public async Task A_new_release_leaves_the_old_ones_for_the_copies_that_still_load_them()
    {
        var store = Store();
        var old = served.Release.Build(Engines.Windows, "cpu");
        var oldFolder = await InstallAsync(store, old, FakeServer.Files(served.Files));
        var (release, files) = Engines.Release("v2");
        var newer = release.Build(Engines.Windows, "cpu");

        await InstallAsync(store, newer, FakeServer.Files(files), release: release);

        Assert.Equal(oldFolder.FullName, store.Find("my-plugin", served.Release, old)?.FullName);
        Assert.NotNull(store.Find("my-plugin", release, newer));
    }

    [Fact]
    public async Task An_engine_one_copy_of_the_worker_downloads_is_found_by_another_that_shares_its_home()
    {
        var home = new DirectoryInfo(Path.Combine(folder.FullName, "home"));
        var one = EngineStore.Of(home, new DirectoryInfo(Path.Combine(folder.FullName, "one")));
        var another = EngineStore.Of(home, new DirectoryInfo(Path.Combine(folder.FullName, "another")));
        var build = served.Release.Build(Engines.Windows, "vulkan");

        var installed = await InstallAsync(one, build, FakeServer.Files(served.Files));

        Assert.Equal(installed.FullName, another.Find("my-plugin", served.Release, build)?.FullName);
        Assert.StartsWith(home.FullName + Path.DirectorySeparatorChar, installed.FullName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_engine_beside_the_executable_is_still_found_and_the_next_goes_into_the_home()
    {
        var home = new DirectoryInfo(Path.Combine(folder.FullName, "home"));
        var executable = new DirectoryInfo(Path.Combine(folder.FullName, "executable"));
        var store = EngineStore.Of(home, executable);
        var beside = served.Release.Build(Engines.Windows, "cpu");
        var besideFolder = await InstallAsync(new EngineStore([store.Roots[1]]), beside, FakeServer.Files(served.Files));
        var next = served.Release.Build(Engines.Windows, "vulkan");

        var installed = await InstallAsync(store, next, FakeServer.Files(served.Files));

        Assert.StartsWith(executable.FullName + Path.DirectorySeparatorChar, besideFolder.FullName, StringComparison.Ordinal);
        Assert.Equal(besideFolder.FullName, store.Find("my-plugin", served.Release, beside)?.FullName);
        Assert.StartsWith(home.FullName + Path.DirectorySeparatorChar, installed.FullName, StringComparison.Ordinal);
    }
}

public sealed class EngineSetupTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-setup-");
    private readonly (EngineRelease Release, Dictionary<string, byte[]> Files) served = Engines.Release();
    private readonly List<EngineState> shown = [];
    private readonly List<string> questions = [];

    public void Dispose() => folder.Delete(recursive: true);

    private EngineStore Store() => new([folder]);

    private EngineSetup Setup(FakeServer server, Func<string, CancellationToken, Task<string>>? ask = null, IEngineRequests? page = null, bool yes = false) =>
        new(Store(), new HttpClient(server), _ => { }, state => { lock (shown) shown.Add(state); })
        {
            Ask = ask is null ? null : (question, cancellation) =>
            {
                lock (questions) questions.Add(question);
                return ask(question, cancellation);
            },
            Page = page,
            Yes = yes,
            RetryAfter = _ => TimeSpan.FromMilliseconds(10),
        };

    private EngineChoice ForNvidia() => EngineChooser.Choose(served.Release, Engines.Windows, [Engines.Nvidia]);

    /// <summary>Answers the terminal's questions in turn.</summary>
    private static Func<string, CancellationToken, Task<string>> Answers(params string[] answers)
    {
        var next = new Queue<string>(answers);
        return (_, _) => Task.FromResult(next.Dequeue());
    }

    [Fact]
    public async Task A_yes_at_the_terminal_downloads_the_build_chosen()
    {
        var choice = ForNvidia();

        var ready = await Setup(FakeServer.Files(served.Files), Answers("y")).ReadyAsync("my-plugin", served.Release, choice, CancellationToken.None);

        Assert.Same(choice.Build, ready?.Build);
        Assert.Equal(ready!.Folder.FullName, Store().Find("my-plugin", served.Release, choice.Build!)?.FullName);
        Assert.Equal([EnginePhase.Waiting, EnginePhase.Downloading, EnginePhase.Unpacking, EnginePhase.Ready], shown.Select(state => state.Phase).Distinct());
    }

    [Fact]
    public async Task The_terminal_can_pick_a_build_offered_instead()
    {
        var choice = ForNvidia();
        var other = Assert.Single(choice.Others);

        var ready = await Setup(FakeServer.Files(served.Files), Answers(other.Name)).ReadyAsync("my-plugin", served.Release, choice, CancellationToken.None);

        Assert.Same(other, ready?.Build);
    }

    [Fact]
    public async Task A_no_downloads_nothing_and_leaves_the_plugin_off()
    {
        var server = FakeServer.Files(served.Files);

        var ready = await Setup(server, Answers("n")).ReadyAsync("my-plugin", served.Release, ForNvidia(), CancellationToken.None);

        Assert.Null(ready);
        Assert.Empty(server.Requests);
        Assert.Equal(EnginePhase.Declined, shown[^1].Phase);
    }

    [Fact]
    public async Task A_build_already_on_the_machine_is_used_without_asking()
    {
        var choice = ForNvidia();
        await Setup(FakeServer.Files(served.Files), yes: true).ReadyAsync("my-plugin", served.Release, choice, CancellationToken.None);
        var server = FakeServer.Files(served.Files);

        var ready = await Setup(server, Answers()).ReadyAsync("my-plugin", served.Release, choice, CancellationToken.None);

        Assert.Same(choice.Build, ready?.Build);
        Assert.Empty(server.Requests);
        Assert.Empty(questions);
    }

    [Fact]
    public async Task The_page_can_say_yes_while_the_terminal_asks()
    {
        var board = new StatusBoard(watched: true);
        var choice = ForNvidia();
        var asked = new TaskCompletionSource();
        var terminalCancelled = false;
        async Task<string> Wait(string question, CancellationToken cancellation)
        {
            asked.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellation); }
            catch (OperationCanceledException) { terminalCancelled = true; throw; }
            return "";
        }
        var setup = new EngineSetup(Store(), new HttpClient(FakeServer.Files(served.Files)), _ => { }, board.Engine) { Ask = Wait, Page = board };

        var readying = setup.ReadyAsync("my-plugin", served.Release, choice, CancellationToken.None);
        await asked.Task;
        Assert.Equal(EngineRequest.Taken, board.RequestEngine("my-plugin", choice.Build!.Name));
        var ready = await readying;

        Assert.Same(choice.Build, ready?.Build);
        Assert.True(terminalCancelled);
        Assert.Equal(EnginePhase.Ready, board.Snapshot().Engines.Single().Phase);
    }

    [Fact]
    public async Task With_yes_it_downloads_without_asking_and_tries_again_by_itself()
    {
        var failures = 0;
        var files = FakeServer.Files(served.Files);
        var server = new FakeServer(request => failures++ < 1 ? new HttpResponseMessage(HttpStatusCode.NotFound) : files.Answer(request));
        static async Task<string> Never(string question, CancellationToken cancellation)
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return "";
        }

        var ready = await Setup(server, Never, yes: true).ReadyAsync("my-plugin", served.Release, ForNvidia(), CancellationToken.None);

        // Only the failed download is asked about again, and tried again without an answer.
        Assert.NotNull(ready);
        Assert.Single(questions);
        Assert.Contains(shown, state => state.Phase == EnginePhase.Failed && state.Error is not null);
    }

    [Fact]
    public async Task A_failed_download_is_offered_again()
    {
        var failures = 0;
        var files = FakeServer.Files(served.Files);
        var server = new FakeServer(request => failures++ < 1 ? new HttpResponseMessage(HttpStatusCode.NotFound) : files.Answer(request));

        var ready = await Setup(server, Answers("y", "y")).ReadyAsync("my-plugin", served.Release, ForNvidia(), CancellationToken.None);

        Assert.NotNull(ready);
        Assert.Equal(2, questions.Count);
        Assert.NotEqual(questions[0], questions[1]);
    }

    [Fact]
    public async Task Without_a_terminal_a_page_or_yes_nobody_can_say_yes()
    {
        await Assert.ThrowsAsync<EngineException>(() => Setup(FakeServer.Files(served.Files)).ReadyAsync("my-plugin", served.Release, ForNvidia(), CancellationToken.None));
    }

    [Fact]
    public async Task Without_a_build_for_the_machine_the_plugin_stays_off()
    {
        var choice = EngineChooser.Choose(served.Release, null, []);

        var ready = await Setup(FakeServer.Files(served.Files), yes: true).ReadyAsync("my-plugin", served.Release, choice, CancellationToken.None);

        Assert.Null(ready);
        Assert.Equal(EnginePhase.Failed, shown.Single().Phase);
    }
}

public sealed class EngineRequestTests
{
    private readonly EngineRelease release = Engines.Release().Release;

    [Fact]
    public async Task The_page_can_ask_only_for_a_build_offered_while_one_waits()
    {
        var board = new StatusBoard(watched: true);
        var chosen = release.Build(Engines.Windows, "cuda");
        var other = release.Build(Engines.Windows, "vulkan");
        Assert.Equal(EngineRequest.NoSuchEngine, board.RequestEngine("my-plugin", chosen.Name));

        board.Engine(Engines.Waiting("my-plugin", chosen, other));
        Assert.Equal(EngineRequest.NotOffered, board.RequestEngine("my-plugin", release.Build(Engines.Windows, "cpu").Name));
        Assert.Equal(EngineRequest.Taken, board.RequestEngine("my-plugin", other.Name));
        Assert.Equal(other.Name, await board.RequestedAsync("my-plugin", CancellationToken.None));

        board.Engine(Engines.Waiting("my-plugin", chosen) with { Phase = EnginePhase.Downloading });
        Assert.Equal(EngineRequest.NotOffered, board.RequestEngine("my-plugin", chosen.Name));
    }

    [Fact]
    public async Task A_request_nobody_took_is_dropped_once_the_download_starts()
    {
        var board = new StatusBoard(watched: true);
        var chosen = release.Build(Engines.Windows, "cuda");
        board.Engine(Engines.Waiting("my-plugin", chosen));
        board.RequestEngine("my-plugin", chosen.Name);

        board.Engine(Engines.Waiting("my-plugin", chosen) with { Phase = EnginePhase.Downloading });
        board.Engine(Engines.Waiting("my-plugin", chosen) with { Phase = EnginePhase.Failed });

        var waiting = board.RequestedAsync("my-plugin", CancellationToken.None);
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);
    }
}

public sealed class EnginePageTests : IAsyncLifetime
{
    private readonly StatusBoard board = new(watched: true);
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly EngineBuild chosen = Engines.Release().Release.Build(Engines.Windows, "cuda");
    private StatusPage page = null!;

    public async Task InitializeAsync()
    {
        page = await StatusPage.StartAsync(board, 0, CancellationToken.None);
        board.Engine(Engines.Waiting("my-plugin", chosen));
    }

    public async Task DisposeAsync()
    {
        await page.DisposeAsync();
        http.Dispose();
    }

    private string Origin => page.Url.GetLeftPart(UriPartial.Authority);

    private async Task<HttpStatusCode> PostAsync(string? origin, string? token, string? site = "same-origin", string plugin = "my-plugin")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page.Url, $"engines/{plugin}/download")) { Content = JsonContent.Create(new { build = chosen.Name }) };
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (token is not null) request.Headers.Add(StatusPage.TokenHeader, token);
        if (site is not null) request.Headers.Add("Sec-Fetch-Site", site);
        using var response = await http.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task The_page_is_served_with_its_token()
    {
        Assert.Contains(page.Token, await http.GetStringAsync(page.Url), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_pages_own_request_starts_the_download()
    {
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(Origin, page.Token));
        Assert.Equal(chosen.Name, await board.RequestedAsync("my-plugin", CancellationToken.None));
    }

    [Fact]
    public async Task A_request_without_the_pages_origin_is_refused()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(origin: null, page.Token));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("https://taiverns.example", page.Token, site: "cross-site"));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("null", page.Token));
    }

    [Fact]
    public async Task A_request_another_site_sent_is_refused()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(Origin, page.Token, site: "cross-site"));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(Origin, page.Token, site: "same-site"));
    }

    [Fact]
    public async Task A_request_without_the_pages_token_is_refused()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(Origin, token: null));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(Origin, new string('0', page.Token.Length)));
    }

    [Fact]
    public async Task Nothing_is_taken_where_no_download_waits()
    {
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(Origin, page.Token, plugin: "another-plugin"));
        board.Engine(Engines.Waiting("my-plugin", chosen) with { Phase = EnginePhase.Ready });
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(Origin, page.Token));
    }
}

public sealed class TerminalTests
{
    /// <summary>What is typed, line by line, as the test types it.</summary>
    private sealed class Keyboard : TextReader
    {
        public System.Collections.Concurrent.BlockingCollection<string> Lines { get; } = [];

        public override string? ReadLine() => Lines.Take();
    }

    [Fact]
    public async Task A_question_gets_the_line_typed_after_it()
    {
        var keyboard = new Keyboard();
        var terminal = new Terminal(new StringWriter(), keyboard, inPlace: true, canAsk: true);

        var answer = terminal.AskAsync("Download it now? ", CancellationToken.None);
        keyboard.Lines.Add("v");

        Assert.Equal("v", await answer.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_question_can_be_answered_elsewhere()
    {
        var output = new StringWriter();
        var terminal = new Terminal(output, new Keyboard(), inPlace: true, canAsk: true);
        using var elsewhere = new CancellationTokenSource();

        var answer = terminal.AskAsync("Download it now? ", elsewhere.Token);
        await elsewhere.CancelAsync();
        terminal.Line("started on the page");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
        Assert.Equal(2, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void Where_the_output_isnt_a_terminal_progress_comes_now_and_then_and_at_the_end()
    {
        var output = new StringWriter();
        var terminal = new Terminal(output, new StringReader(""), inPlace: false, canAsk: false) { ProgressEvery = TimeSpan.FromHours(1) };

        terminal.Progress(0.1, "a tenth");
        terminal.Progress(0.2, "a fifth");
        terminal.Progress(1, "all", done: true);

        Assert.Equal(2, output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void Two_progresses_at_once_are_drawn_side_by_side_and_each_end_stays_on_a_line_of_its_own()
    {
        var output = new StringWriter();
        var terminal = new Terminal(output, new StringReader(""), inPlace: true, canAsk: false);

        terminal.Progress(0.2, "a fifth", of: "first");
        terminal.Progress(0.5, "half", of: "second");
        var both = LastDrawn(output.ToString());
        terminal.Progress(1, "all", done: true, of: "first");
        terminal.Progress(0.6, "more", of: "second");

        Assert.Contains("first", both, StringComparison.Ordinal);
        Assert.Contains("second", both, StringComparison.Ordinal);
        var lines = output.ToString().Split(Environment.NewLine);
        Assert.Equal(2, lines.Length);
        Assert.Contains("first", LastDrawn(lines[0]), StringComparison.Ordinal);
        Assert.DoesNotContain("second", LastDrawn(lines[0]), StringComparison.Ordinal);
        Assert.Contains("second", LastDrawn(lines[1]), StringComparison.Ordinal);
        Assert.DoesNotContain("first", LastDrawn(lines[1]), StringComparison.Ordinal);
    }

    [Fact]
    public void A_progress_longer_than_the_terminal_is_cut_so_that_it_never_wraps()
    {
        var output = new StringWriter();
        var terminal = new Terminal(output, new StringReader(""), inPlace: true, canAsk: false) { Width = () => 40 };

        terminal.Progress(0.5, new string('x', 100), of: "one");

        Assert.True(LastDrawn(output.ToString()).Length < 40);
    }

    [Fact]
    public void Where_the_output_isnt_a_terminal_each_progress_comes_by_its_name_on_its_own_time()
    {
        var output = new StringWriter();
        var terminal = new Terminal(output, new StringReader(""), inPlace: false, canAsk: false) { ProgressEvery = TimeSpan.FromHours(1) };

        terminal.Progress(0.1, "a tenth", of: "first");
        terminal.Progress(0.1, "a tenth", of: "second");
        terminal.Progress(0.2, "a fifth", of: "first");

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("first", lines[0], StringComparison.Ordinal);
        Assert.Contains("second", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void While_another_process_shares_the_console_progress_comes_in_lines_and_is_never_drawn_in_place()
    {
        var output = new StringWriter();
        var terminal = new Terminal(output, new StringReader(""), inPlace: true, canAsk: false) { ProgressEvery = TimeSpan.FromHours(1) };

        terminal.Progress(0.1, "a tenth", of: "first");
        terminal.Shared = true;
        var from = output.ToString().Length;
        terminal.Progress(0.2, "a fifth", of: "first");
        terminal.Progress(0.3, "more", of: "first");

        // The line drawn before is ended, and what follows is whole lines: one now, the next only after a while.
        Assert.EndsWith(Environment.NewLine, output.ToString()[..from], StringComparison.Ordinal);
        var after = output.ToString()[from..].Replace(Environment.NewLine, "\n", StringComparison.Ordinal);
        Assert.DoesNotContain('\r', after);
        Assert.Single(after.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    // What a line drawn in place shows last: what follows its last carriage return.
    private static string LastDrawn(string text) => text[(text.LastIndexOf('\r') + 1)..];

    [Fact]
    public void A_line_written_during_progress_clears_it_first()
    {
        var output = new StringWriter();
        var terminal = new Terminal(output, new StringReader(""), inPlace: true, canAsk: false);

        terminal.Progress(0.5, "half");
        terminal.Line("a line");

        // The line starts where the progress was wiped out: nothing of it is left before it.
        var text = output.ToString();
        var line = text.IndexOf("a line", StringComparison.Ordinal);
        Assert.Equal(1, text.Count(letter => letter == '\n'));
        Assert.EndsWith("a line" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.DoesNotContain("half", text[(text.LastIndexOf('\r', line) + 1)..line], StringComparison.Ordinal);
    }

    [Fact]
    public void A_progress_dropped_leaves_no_line_of_it_and_the_others_are_drawn_again()
    {
        var output = new StringWriter();
        var terminal = new Terminal(output, new StringReader(""), inPlace: true, canAsk: false);

        terminal.Progress(0.2, "a fifth", of: "first");
        terminal.Progress(0.5, "half", of: "second");
        terminal.Drop("first");
        var left = LastDrawn(output.ToString());
        terminal.Drop("second");

        Assert.DoesNotContain('\n', output.ToString());
        Assert.Contains("second", left, StringComparison.Ordinal);
        Assert.DoesNotContain("first", left, StringComparison.Ordinal);
        Assert.Empty(LastDrawn(output.ToString()));
    }

    [Fact]
    public async Task A_progress_waits_while_a_question_is_asked_and_is_drawn_once_it_is_answered()
    {
        var keyboard = new Keyboard();
        var output = new StringWriter();
        var terminal = new Terminal(output, keyboard, inPlace: true, canAsk: true);

        var answer = terminal.AskAsync("Fetch the next one? ", CancellationToken.None);
        var asked = output.ToString();
        terminal.Progress(0.5, "half", of: "first");
        var whileAsked = output.ToString();
        keyboard.Lines.Add("1");
        await answer.WaitAsync(TimeSpan.FromSeconds(10));
        terminal.Progress(0.6, "more", of: "first");

        Assert.Equal(asked, whileAsked);
        Assert.Contains("first", LastDrawn(output.ToString()), StringComparison.Ordinal);
    }

    [Fact]
    public void The_pace_is_the_bytes_a_second_over_the_last_moments()
    {
        var pace = new Pace(TimeSpan.FromSeconds(5));
        var at = DateTimeOffset.UnixEpoch;

        Assert.Null(pace.Add(at, 0));
        Assert.Equal(1000, pace.Add(at.AddSeconds(2), 2000));
        Assert.Null(pace.Add(at.AddSeconds(3), 10));
    }
}

public sealed class EngineArchiveTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-archives-");

    public void Dispose() => folder.Delete(recursive: true);

    [Theory]
    [InlineData("runtimes/win-x64/native/*.dll", "runtimes/win-x64/native/engine.dll", true)]
    [InlineData("runtimes/win-x64/native/*.dll", "runtimes/win-x64/native/engine.lib", false)]
    [InlineData("runtimes/win-x64/native/*.dll", "runtimes/linux-x64/native/engine.dll", false)]
    [InlineData("*/bin/*.dll", "my-library-1.0-archive/bin/library64_1.dll", true)]
    [InlineData("*/bin/*.dll", "my-library-1.0-archive/bin/x64/library64_1.dll", false)]
    [InlineData("*/bin/*.dll", "bin/library64_1.dll", false)]
    [InlineData("*/lib/libengine*.so*", "engine-1.0/lib/libengine.so.1.0", true)]
    [InlineData("*/lib/libengine*.so*", "engine-1.0/lib/libengine_extra.so", true)]
    [InlineData("*/lib/libengine*.so*", "engine-1.0/lib/cmake/libengine.so", false)]
    [InlineData("*/LICENSE", "engine-1.0/license", true)]
    public void A_pattern_takes_the_files_it_names_and_a_star_stays_within_a_folder(string pattern, string path, bool taken)
    {
        Assert.Equal(taken, new EngineFiles(pattern).Matches(path));
    }

    [Fact]
    public void A_zip_gives_only_the_files_taken_each_under_its_own_name_in_its_folder()
    {
        var archive = Zip(("package/runtimes/win-x64/native/engine.dll", "engine"), ("package/runtimes/win-x64/native/engine.lib", "lib"), ("package/LICENSE", "licence"), ("package/docs/README.md", "readme"));

        EngineArchives.Unpack(archive, [new("*/runtimes/win-x64/native/*.dll"), new("*/LICENSE", "licenses/my-engine")], Into());

        Assert.Equal(new[] { "engine.dll", Path.Combine("licenses", "my-engine", "LICENSE") }.Order(StringComparer.Ordinal), Files());
        Assert.Equal("engine", File.ReadAllText(Path.Combine(folder.FullName, "into", "engine.dll")));
    }

    [Fact]
    public void A_zip_with_nothing_taken_is_unpacked_whole()
    {
        var archive = Zip(("engine.dll", "engine"), ("cuda/runtime.dll", "runtime"));

        EngineArchives.Unpack(archive, null, Into());

        Assert.Equal(new[] { "engine.dll", Path.Combine("cuda", "runtime.dll") }.Order(StringComparer.Ordinal), Files());
    }

    [Fact]
    public void A_tar_compressed_with_gzip_gives_its_files_and_its_links_to_them()
    {
        var archive = new FileInfo(Path.Combine(folder.FullName, "engine.tgz"));
        using (var file = archive.Create())
        using (var gzip = new GZipStream(file, CompressionMode.Compress))
        using (var tar = new TarWriter(gzip))
        {
            // As a release's tar for Linux comes: the library under its full version, and links to it by shorter names, one through another.
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./engine-1.0/lib/"));
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "./engine-1.0/lib/libengine.so") { LinkName = "libengine.so.1" });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "./engine-1.0/lib/libengine.so.1") { LinkName = "libengine.so.1.0" });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./engine-1.0/lib/libengine.so.1.0") { DataStream = new MemoryStream("engine"u8.ToArray()) });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./engine-1.0/include/engine.h") { DataStream = new MemoryStream("header"u8.ToArray()) });
        }

        EngineArchives.Unpack(archive, [new("*/lib/libengine*.so*")], Into());

        Assert.Equal(["libengine.so", "libengine.so.1", "libengine.so.1.0"], Files());
        Assert.All(Files(), name => Assert.Equal("engine", File.ReadAllText(Path.Combine(folder.FullName, "into", name))));
    }

    [Fact]
    public void Files_taken_outside_the_builds_folder_are_refused()
    {
        var archive = Zip(("package/LICENSE", "licence"));

        Assert.Throws<EngineException>(() => EngineArchives.Unpack(archive, [new("*/LICENSE", "../elsewhere")], Into()));
    }

    private DirectoryInfo Into() => new(Path.Combine(folder.FullName, "into"));

    private List<string> Files()
    {
        var into = Into();
        return Directory.EnumerateFiles(into.FullName, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(into.FullName, file)).Order(StringComparer.Ordinal).ToList();
    }

    private FileInfo Zip(params (string Path, string Text)[] entries)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, $"archive-{Guid.NewGuid():N}.zip"));
        using var zip = ZipFile.Open(file.FullName, ZipArchiveMode.Create);
        foreach (var (path, text) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(path).Open());
            writer.Write(text);
        }
        return file;
    }
}
