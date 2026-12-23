using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Unirig;

namespace Taiverns.Worker.Tests;

public sealed class UnirigReleaseTests
{
    private static readonly EngineRelease Release = UnirigPlugin.PinnedRelease;

    [Fact]
    public void Each_system_has_one_build_its_python_unpacked_and_its_source_and_wheels_kept_each_by_its_hash_then_installed()
    {
        Assert.Equal([EngineOs.Windows, EngineOs.Linux], Release.Builds.Select(build => build.Platform.Os).Order());
        Assert.Equal(Release.Commit[..7], Release.Tag);
        foreach (var build in Release.Builds)
        {
            Assert.Equal(EngineBackend.Cuda, build.Backend);
            Assert.IsType<PipInstall>(build.Finish);
            Assert.Single(build.Archives, archive => archive.Keep is null);
            Assert.All(build.Archives, archive =>
            {
                Assert.Equal("https", archive.Url.Scheme);
                Assert.Matches("^[0-9a-f]{64}$", archive.Sha256);
                // A source file may be empty, as a package's __init__.py often is.
                Assert.True(archive.Size > 0 || archive.Keep?.StartsWith(UnirigPlugin.Source + "/", StringComparison.Ordinal) == true);
            });
            var kept = build.Archives.Where(archive => archive.Keep is not null).Select(archive => archive.Keep!).ToList();
            Assert.Equal(kept.Count, kept.Distinct().Count());
            Assert.Contains($"{UnirigPlugin.Source}/run.py", kept);
            Assert.All(RigRunFolder.Changes("", "", ""), change => Assert.Contains($"{UnirigPlugin.Source}/{RigRunFolder.Configs}/{change.File}", kept));
            var wheels = kept.Where(path => path.StartsWith(PythonRuntime.Packages + "/", StringComparison.Ordinal)).ToList();
            Assert.All(wheels, wheel => Assert.EndsWith(".whl", wheel, StringComparison.Ordinal));
            Assert.All(["torch-", "flash_attn-", "spconv", "bpy-", "open3d-"], package => Assert.Contains(wheels, wheel => wheel.StartsWith($"{PythonRuntime.Packages}/{package}", StringComparison.Ordinal)));
            Assert.All(kept.Except(wheels), path => Assert.StartsWith(UnirigPlugin.Source + "/", path, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("13.3", "8.9", true)]
    [InlineData("12.4", "8.6", true)]
    [InlineData("12.8", "9.0", true)]
    [InlineData("12.8", "8.0", true)]
    [InlineData("13.0", "7.5", false)]
    [InlineData("13.0", "12.0", false)]
    [InlineData("11.8", "8.6", false)]
    public void An_NVIDIA_GPU_runs_it_from_Ampere_to_Hopper_with_a_driver_for_CUDA_12_or_newer(string cuda, string capability, bool runs)
    {
        var gpu = new Gpu("my GPU", ["cuda", "vulkan"], 16, null, Version.Parse(cuda), Version.Parse(capability));

        foreach (var system in Release.Builds.Select(build => build.Platform))
            Assert.Equal(runs, EngineChooser.Choose(Release, system, [gpu]).Build is not null);
    }
}

public sealed class UnirigPluginTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-unirig-");
    private readonly DirectoryInfo engine;
    private readonly List<PythonCall> calls = [];

    /// <summary>What the fake Python does for a call, after making the file the call's step makes.</summary>
    private Func<PythonCall, Action<string>, CancellationToken, Task<int>> python;

    public UnirigPluginTests()
    {
        engine = folder.CreateSubdirectory("engine");
        var configs = engine.CreateSubdirectory(Path.Combine(UnirigPlugin.Source, RigRunFolder.Configs));
        foreach (var change in RigRunFolder.Changes("", "", ""))
        {
            var file = new FileInfo(Path.Combine(configs.FullName, change.File));
            file.Directory!.Create();
            File.WriteAllText(file.FullName, $"model:\n  name: unirig\n  {change.Line}\n");
        }
        File.WriteAllText(Path.Combine(engine.FullName, UnirigPlugin.Source, "run.py"), "");
        var executable = new FileInfo(PythonRuntime.Executable(engine));
        executable.Directory!.Create();
        File.WriteAllText(executable.FullName, "");
        python = (call, _, _) => Task.FromResult(Make(call));
    }

    public void Dispose() => folder.Delete(recursive: true);

    private sealed class Context(DirectoryInfo work, CancellationToken cancellation) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => cancellation;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }

    /// <summary>A rigged mesh's GLB: one mesh, and a skin of <paramref name="bones"/> joints.</summary>
    private static byte[] Rigged(int bones)
    {
        var json = JsonNode.Parse(Encoding.UTF8.GetString(GlbTests.Mesh((300, 600, null)).AsSpan(20)).TrimEnd())!.AsObject();
        if (bones > 0) json["skins"] = new JsonArray(new JsonObject { ["joints"] = new JsonArray([.. Enumerable.Range(1, bones).Select(joint => (JsonNode)joint)]) });
        return GlbTests.Made(json);
    }

    /// <summary>Makes the file a step of UniRig's makes, as UniRig would: a mesh's arrays beside it, or the output it was told.</summary>
    private int Make(PythonCall call, int bones = 22)
    {
        lock (calls) calls.Add(call);
        string? Argument(string name) => call.Arguments.FirstOrDefault(argument => argument.StartsWith($"--{name}=", StringComparison.Ordinal))?[(name.Length + 3)..];
        if (call.Arguments.Contains("src.data.extract"))
        {
            var input = new FileInfo(Argument("input")!);
            var arrays = new FileInfo(Path.Combine(input.DirectoryName!, Path.GetFileNameWithoutExtension(input.Name), "raw_data.npz"));
            arrays.Directory!.Create();
            File.WriteAllText(arrays.FullName, "arrays");
        }
        else if (Argument("output") is { } output) File.WriteAllBytes(output, output.EndsWith(".glb", StringComparison.Ordinal) ? Rigged(bones) : Encoding.UTF8.GetBytes("FBX"));
        return 0;
    }

    private UnirigPlugin Plugin(Gpu? gpu = null) => new((call, line, cancellation) => python(call, line, cancellation), engine, gpu);

    private ModelFiles Model(IEnumerable<string>? roles = null, JsonNode? defaults = null)
    {
        var cache = folder.CreateSubdirectory("cache");
        var files = (roles ?? [UnirigPlugin.Skeleton, UnirigPlugin.Skin]).Select(role =>
        {
            var bytes = Encoding.UTF8.GetBytes($"the checkpoint of {role}");
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var file = new FileInfo(Path.Combine(cache.FullName, sha256));
            File.WriteAllBytes(file.FullName, bytes);
            return new ModelFile(role, file, sha256);
        }).ToList();
        return new ModelFiles("my-rig-model", 1, files, defaults, folder.CreateSubdirectory("workspace"));
    }

    private Context NewContext(CancellationToken cancellation = default) => new(folder.CreateSubdirectory("work-" + Guid.NewGuid().ToString("N")), cancellation);

    /// <summary>A job's file as the peon's cache keeps it: named by its sha256.</summary>
    private FileInfo Cached(byte[] bytes)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    private FileInfo Mesh() => Cached(GlbTests.Mesh((8, 36, null)));

    private static Job RigJob(ModelFiles model, JsonNode? input, IReadOnlyList<FileInfo> files, int attempt = 1) => OneTodo.Job("job-1", UnirigPlugin.Rig, input, files, model, attempt, null);

    private async Task<UnirigPlugin> LoadedAsync(ModelFiles model, Gpu? gpu = null)
    {
        var plugin = Plugin(gpu);
        await plugin.LoadAsync(model, CancellationToken.None);
        return plugin;
    }

    [Fact]
    public void It_rigs_meshes_with_UniRigs_two_checkpoints_each_guessed_from_where_UniRigs_repository_keeps_it()
    {
        var plugin = new UnirigPlugin();

        Assert.Equal([UnirigPlugin.Rig], plugin.Kinds);
        Assert.Equal([UnirigPlugin.Skeleton, UnirigPlugin.Skin], plugin.Roles.Select(role => role.Role));
        Assert.All(plugin.Roles, role => Assert.True(role.Required));
        Assert.Equal(UnirigPlugin.Skeleton, RoleOf(plugin, "skeleton/articulation-xl_quantization_256/model.ckpt"));
        Assert.Equal(UnirigPlugin.Skin, RoleOf(plugin, "skin/articulation-xl/model.ckpt"));
        Assert.Null(RoleOf(plugin, "skeleton/rignet/model.ckpt"));
        Assert.Equal(UnirigPlugin.Skin, RoleOf(plugin, "unirig-skin.ckpt"));
    }

    /// <summary>The role the dashboard guesses for a file at <paramref name="path"/>: a pattern with a / matches the path, one without the name; * any run of characters, case ignored.</summary>
    private static string? RoleOf(IPlugin plugin, string path) => plugin.Roles.FirstOrDefault(role => role.Patterns.Any(pattern =>
        Regex.IsMatch(pattern.Contains('/') ? path : path[(path.LastIndexOf('/') + 1)..], "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.IgnoreCase | RegexOptions.Singleline)))?.Role;

    [Fact]
    public void A_machine_with_an_NVIDIA_GPU_runs_it_and_one_without_says_why()
    {
        var plugin = new UnirigPlugin();

        Assert.True(plugin.CanRunOn(new Machine([new Gpu("my GPU", ["cuda", "vulkan"], 16, null)], 32, 16)));
        var amd = new Machine([new Gpu("my other GPU", ["vulkan"], 16, null)], 32, 16);
        Assert.False(plugin.CanRunOn(amd));
        Assert.NotEqual("", plugin.WhyNotOn(amd));
    }

    [Fact]
    public async Task A_mesh_is_rigged_step_by_step_in_the_run_folder_each_step_reading_what_the_one_before_made()
    {
        var gpu = new Gpu("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15, Uuid: "GPU-1");
        var model = Model();
        var plugin = await LoadedAsync(model, gpu);
        var context = NewContext();
        var seed = 1234;

        var result = await plugin.RunAsync(RigJob(model, new JsonObject { ["seed"] = seed }, [Mesh()]), context).OnlyAsync();

        var mesh = Path.Combine(context.WorkDirectory.FullName, "todo-1", "mesh.glb");
        Assert.True(File.Exists(mesh));
        Assert.Equal(5, calls.Count);
        Assert.Equal([true, false, true, false, false], calls.Select(call => call.Arguments.Contains("src.data.extract")));
        Assert.Equal($"--input={mesh}", calls[0].Arguments.Single(argument => argument.StartsWith("--input=", StringComparison.Ordinal)));
        Assert.Contains($"--task={RigSteps.SkeletonTask}", calls[1].Arguments);
        Assert.Contains($"--task={RigSteps.SkinTask}", calls[3].Arguments);
        Assert.Contains($"--target={mesh}", calls[4].Arguments);
        Assert.All(calls.Where(call => call.Arguments.Contains(RigSteps.Boot)), call => Assert.Contains($"--seed={seed}", call.Arguments));
        var run = Path.Combine(model.Workspace!.FullName, "run");
        Assert.All(calls, call =>
        {
            Assert.Equal(PythonRuntime.Executable(engine), call.Python);
            Assert.Equal(run, call.Folder);
            Assert.Equal(Path.Combine(engine.FullName, UnirigPlugin.Source), call.Environment["PYTHONPATH"]);
            Assert.Equal(gpu.Uuid, call.Environment["CUDA_VISIBLE_DEVICES"]);
            Assert.StartsWith(model.Workspace.FullName, call.Environment["HF_HOME"], StringComparison.Ordinal);
        });

        var loot = Assert.Single(result.Files);
        Assert.Equal("rigged.glb", loot.Name);
        Assert.Equal(22, result.Output!["bones"]!.GetValue<int>());
        Assert.Equal(Glb.Count(await File.ReadAllBytesAsync(loot.FullName)).Triangles, result.Output["triangles"]!.GetValue<int>());
        Assert.Equal(5, result.Output["stages"]!.AsArray().Count);
        Assert.Equal(seed, result.Seed);
        Assert.Equal(seed, result.Parameters!["seed"]!.GetValue<long>());
        Assert.Equal(result.Output["stages"]!.AsArray().Select(stage => stage!["stage"]!.GetValue<string>()), context.Reported.Select(progress => progress.Stage));
    }

    [Fact]
    public async Task The_run_folders_configs_name_the_models_checkpoints_and_the_settings_the_plugin_carries_and_unloading_deletes_it()
    {
        var model = Model();
        var plugin = await LoadedAsync(model);
        var run = new DirectoryInfo(Path.Combine(model.Workspace!.FullName, "run"));
        var opt = Path.Combine(run.FullName, RigRunFolder.OptConfig);

        var changed = RigRunFolder.Changes(opt, model.Files[0].Path.FullName, model.Files[1].Path.FullName);
        foreach (var change in changed)
        {
            var lines = File.ReadAllLines(Path.Combine(run.FullName, RigRunFolder.Configs, change.File));
            Assert.Contains($"  {change.Changed}", lines);
            Assert.DoesNotContain(lines, line => line.Trim() == change.Line);
            Assert.Contains(change.Line, File.ReadAllText(Path.Combine(engine.FullName, UnirigPlugin.Source, RigRunFolder.Configs, change.File)), StringComparison.Ordinal);
        }
        Assert.Equal("opt", JsonNode.Parse(File.ReadAllText(Path.Combine(opt, "config.json")))!["model_type"]!.GetValue<string>());

        plugin.Unload();

        Assert.False(run.Exists && Directory.Exists(run.FullName));
        Assert.All(model.Files, file => Assert.True(File.Exists(file.Path.FullName)));
    }

    [Theory]
    [InlineData(@"C:\Users\someone\taiverns\cache\abc", "'C:/Users/someone/taiverns/cache/abc'")]
    [InlineData("/home/someone/it's here/abc", "'/home/someone/it''s here/abc'")]
    public void A_path_in_a_config_is_a_quoted_yaml_string_with_slashes(string path, string yaml)
    {
        Assert.Equal(yaml, RigRunFolder.Yaml(path));
    }

    [Fact]
    public void A_config_without_the_line_the_plugin_changes_is_of_another_commit_of_UniRigs()
    {
        var config = new FileInfo(Path.Combine(folder.FullName, "config.yaml"));
        File.WriteAllText(config.FullName, "resume_from_checkpoint: elsewhere.ckpt\n");

        Assert.Throws<EngineException>(() => new ConfigChange("config.yaml", "resume_from_checkpoint: model.ckpt", "resume_from_checkpoint: mine.ckpt").Make(config));
    }

    [Fact]
    public async Task A_model_without_both_checkpoints_doesnt_load()
    {
        var failure = await Assert.ThrowsAsync<PluginException>(() => Plugin().LoadAsync(Model([UnirigPlugin.Skeleton]), CancellationToken.None));

        Assert.Equal("missingRole", failure.Code);
    }

    [Theory]
    [InlineData("""{"seed":-1}""", null)]
    [InlineData("""{"seed":"7"}""", null)]
    [InlineData("""{"bones":40}""", null)]
    [InlineData(null, """{"seed":7}""")]
    public async Task An_input_the_plugin_cant_read_fails_as_invalid_input_before_UniRig_runs(string? input, string? defaults)
    {
        var model = Model(defaults: defaults is null ? null : JsonNode.Parse(defaults));
        var plugin = await LoadedAsync(model);

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(RigJob(model, input is null ? null : JsonNode.Parse(input), [Mesh()]), NewContext()).OnlyAsync());

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task A_todo_of_no_mesh_of_two_or_of_a_picture_fails_as_invalid_input_before_UniRig_runs()
    {
        var model = Model();
        var plugin = await LoadedAsync(model);
        var picture = Cached(ImageFiles.Png(new Picture(2, 2, 4, new byte[16]), []));

        foreach (var files in (FileInfo[][])[[], [Mesh(), Cached(GlbTests.Mesh((3, 3, null)))], [picture]])
            Assert.Equal(Fields.Invalid("").Code, (await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(RigJob(model, null, files), NewContext()).OnlyAsync())).Code);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Without_a_seed_one_is_chosen_and_kept_to_rig_the_mesh_the_same_way_again()
    {
        var model = Model();
        var plugin = await LoadedAsync(model);

        var result = await plugin.RunAsync(RigJob(model, null, [Mesh()]), NewContext()).OnlyAsync();

        Assert.NotNull(result.Seed);
        Assert.Contains($"--seed={result.Seed}", calls[1].Arguments);
    }

    [Fact]
    public async Task A_mesh_UniRig_rigs_without_a_skeleton_fails_the_todo()
    {
        var model = Model();
        var plugin = await LoadedAsync(model);
        python = (call, _, _) => Task.FromResult(Make(call, bones: 0));

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(RigJob(model, null, [Mesh()]), NewContext()).OnlyAsync());

        Assert.Equal("generationFailed", failure.Code);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public async Task A_step_that_runs_out_of_GPU_memory_fails_the_attempt_for_another_peon_to_try_and_runs_no_further_step()
    {
        var model = Model();
        var plugin = await LoadedAsync(model);
        python = (call, line, _) =>
        {
            if (!call.Arguments.Contains(RigSteps.Boot)) return Task.FromResult(Make(call));
            calls.Add(call);
            line("torch.OutOfMemoryError: CUDA out of memory. Tried to allocate 2.00 GiB.");
            return Task.FromResult(1);
        };

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(RigJob(model, null, [Mesh()]), NewContext()));

        Assert.Equal("outOfMemory", failure.Code);
        Assert.True(failure.Retryable);
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task A_step_that_is_stopped_stops_the_todo()
    {
        var model = Model();
        var plugin = await LoadedAsync(model);
        using var cancel = new CancellationTokenSource();
        python = async (call, _, cancellation) =>
        {
            if (!call.Arguments.Contains(RigSteps.Boot)) return Make(call);
            await cancel.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellation);
            return 0;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.RunAsync(RigJob(model, null, [Mesh()]), NewContext(cancel.Token)));
    }

    private static readonly RigStep[] Steps = [.. RigSteps.Of(new DirectoryInfo("unirig"), new FileInfo("mesh.glb"), new DirectoryInfo("work"), 1)];

    [Fact]
    public void A_first_step_that_reads_nothing_was_given_what_isnt_a_mesh_and_a_later_step_that_makes_nothing_failed_for_good()
    {
        var unread = UnirigPlugin.Failure(Steps[0], 1, 0, ["Unexpected error: the file has no mesh"], 1);
        var nothing = UnirigPlugin.Failure(Steps[3], 4, 0, [], 1);
        var error = UnirigPlugin.Failure(Steps[1], 2, 1, ["ValueError: something went wrong"], 1);

        Assert.Equal((Fields.Invalid("").Code, false), (unread.Code, unread.Retryable));
        Assert.Equal(("generationFailed", false), (nothing.Code, nothing.Retryable));
        Assert.Equal(("generationFailed", false), (error.Code, error.Retryable));
    }

    [Fact]
    public void A_python_that_crashed_is_worth_one_more_try_and_fails_for_good_the_second_time()
    {
        var crashed = OperatingSystem.IsWindows() ? unchecked((int)0xC0000005) : 139;

        var first = UnirigPlugin.Failure(Steps[3], 4, crashed, [], 1);
        var second = UnirigPlugin.Failure(Steps[3], 4, crashed, [], 2);

        Assert.Equal(("engineCrashed", true), (first.Code, first.Retryable));
        Assert.Equal(("engineCrashed", false), (second.Code, second.Retryable));
    }

    [Fact]
    public void The_engine_is_checked_by_loading_its_packages_on_the_GPU_and_says_what_PyTorch_found()
    {
        var gpu = new Gpu("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15, Uuid: "GPU-1");
        PythonCall? probed = null;
        var plugin = new UnirigPlugin((call, line, _) =>
        {
            probed = call;
            line("some warning");
            line("""taiverns-probe {"torch": "2.7.0+cu126", "cuda": "12.6", "gpus": ["NVIDIA GeForce RTX"]}""");
            return Task.FromResult(0);
        });

        var loaded = plugin.LoadEngine(engine, gpu, (_, _) => { });

        Assert.Equal("cuda:0", Assert.Single(loaded.Devices).Name);
        Assert.Contains("2.7.0+cu126", loaded.Version, StringComparison.Ordinal);
        Assert.Equal(gpu.Uuid, probed!.Environment["CUDA_VISIBLE_DEVICES"]);
        Assert.False(Directory.Exists(probed.Folder));
    }

    [Fact]
    public void The_check_runs_in_a_folder_made_as_a_jobs_is_and_makes_each_model_its_steps_make()
    {
        PythonCall? probed = null;
        var made = new List<string>();
        var plugin = new UnirigPlugin((call, line, _) =>
        {
            probed = call;
            made.AddRange(RigSteps.ModelTasks.Where(task => File.Exists(Path.Combine(call.Folder, task))));
            Assert.True(File.Exists(call.Arguments[0]));
            Assert.Equal(call.Folder, Path.GetDirectoryName(call.Arguments[0]));
            line("""taiverns-probe {"torch": "2.7.0+cu126", "cuda": "12.6", "gpus": ["NVIDIA GeForce RTX"]}""");
            return Task.FromResult(0);
        });

        plugin.LoadEngine(engine, null, (_, _) => { });

        Assert.Equal(RigSteps.ModelTasks, made);
        Assert.Equal(RigSteps.ModelTasks, probed!.Arguments.TakeLast(RigSteps.ModelTasks.Count));
        Assert.All(RigSteps.Modules, module => Assert.Contains(module, string.Join(" ", probed.Arguments), StringComparison.Ordinal));
        Assert.False(Directory.Exists(probed.Folder));
    }

    private static readonly Gpu Nvidia = new("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15, new Version(13, 0), Uuid: "GPU-1");

    /// <summary>Loads the engine as a peon that starts does, with a plugin of its own; says whether the check ran, and what was found.</summary>
    private (bool Checked, LoadedEngine Loaded) Start(Gpu? gpu, int exitCode = 0)
    {
        var ran = false;
        var plugin = new UnirigPlugin((_, line, _) =>
        {
            ran = true;
            line("""taiverns-probe {"torch": "2.7.0+cu126", "cuda": "12.6", "gpus": ["NVIDIA GeForce RTX"]}""");
            return Task.FromResult(exitCode);
        });
        var loaded = plugin.LoadEngine(engine, gpu, (_, _) => { });
        return (ran, loaded);
    }

    /// <summary>Leaves the record an installed build has in the engine's folder.</summary>
    private void Installed(string archives = "one") => File.WriteAllText(Path.Combine(engine.FullName, EngineStore.Record), archives);

    [Fact]
    public void An_installed_build_that_passed_its_check_isnt_checked_again_at_the_next_start_and_says_what_it_found()
    {
        Installed();

        var first = Start(Nvidia);
        var second = Start(Nvidia);

        Assert.True(first.Checked);
        Assert.False(second.Checked);
        Assert.Equal(first.Loaded.Version, second.Loaded.Version);
        Assert.Equal(first.Loaded.Devices, second.Loaded.Devices);
    }

    [Fact]
    public void A_build_is_checked_again_once_it_the_GPU_or_the_drivers_CUDA_changes()
    {
        Installed();
        Start(Nvidia);

        Assert.True(Start(Nvidia with { Uuid = "GPU-2" }).Checked);
        Assert.True(Start(Nvidia with { Cuda = new Version(12, 4) }).Checked);
        Installed("two");
        Assert.True(Start(Nvidia with { Cuda = new Version(12, 4) }).Checked);
    }

    [Fact]
    public void A_build_is_checked_at_every_start_where_it_is_the_persons_own_failed_its_check_or_its_GPU_isnt_known()
    {
        Start(Nvidia);
        Assert.True(Start(Nvidia).Checked);

        Installed();
        Assert.Throws<EngineException>(() => Start(Nvidia, exitCode: 1));
        Assert.True(Start(Nvidia).Checked);

        Assert.True(Start(null).Checked);
    }

    [Fact]
    public void A_kept_check_that_cant_be_read_runs_again()
    {
        Installed();
        Start(Nvidia);
        var kept = Assert.Single(engine.GetFiles("taiverns-*.json"), file => file.Name != EngineStore.Record);
        File.WriteAllText(kept.FullName, "{");

        Assert.True(Start(Nvidia).Checked);
        Assert.False(Start(Nvidia).Checked);
    }

    [Fact]
    public void Without_a_GPU_the_engine_is_checked_all_the_same_and_fails_only_where_its_packages_dont_load()
    {
        var blind = new UnirigPlugin((_, line, _) =>
        {
            line("""taiverns-probe {"torch": "2.7.0+cu126", "cuda": "12.6", "gpus": []}""");
            return Task.FromResult(0);
        });
        var failing = new UnirigPlugin((_, line, _) =>
        {
            line("ModuleNotFoundError: No module named 'triton'");
            return Task.FromResult(1);
        });

        blind.CheckWithoutGpu(engine);
        Assert.Throws<EngineException>(() => failing.CheckWithoutGpu(engine));
        Assert.Throws<EngineException>(() => blind.CheckWithoutGpu(folder.CreateSubdirectory("empty")));
    }

    [Fact]
    public void An_engine_whose_packages_dont_load_or_find_no_GPU_or_that_isnt_UniRigs_doesnt_load()
    {
        var failing = new UnirigPlugin((_, line, _) =>
        {
            line("ImportError: DLL load failed while importing flash_attn_2_cuda");
            return Task.FromResult(1);
        });
        var blind = new UnirigPlugin((_, line, _) =>
        {
            line("""taiverns-probe {"torch": "2.7.0+cu126", "cuda": "12.6", "gpus": []}""");
            return Task.FromResult(0);
        });

        Assert.Throws<EngineException>(() => failing.LoadEngine(engine, null, (_, _) => { }));
        Assert.Throws<EngineException>(() => blind.LoadEngine(engine, null, (_, _) => { }));
        Assert.Throws<EngineException>(() => blind.LoadEngine(folder.CreateSubdirectory("empty"), null, (_, _) => { }));
    }
}

public sealed class MeshFormatsTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-mesh-formats-");

    public void Dispose() => folder.Delete(recursive: true);

    private FileInfo File(byte[] bytes)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, Guid.NewGuid().ToString("N")));
        System.IO.File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    [Fact]
    public void A_mesh_is_told_by_its_first_bytes()
    {
        Assert.Equal("glb", MeshFormats.Extension(File(GlbTests.Mesh((3, 3, null)))));
        Assert.Equal("fbx", MeshFormats.Extension(File([.. "Kaydara FBX Binary  \0"u8, 0x1A, 0, 0xE8, 0x1C, 0, 0])));
        Assert.Equal("fbx", MeshFormats.Extension(File(Encoding.UTF8.GetBytes("; FBX 7.4.0 project file\n; ----\nFBXHeaderExtension:  {\n"))));
        Assert.Equal("obj", MeshFormats.Extension(File(Encoding.UTF8.GetBytes("# made by hand\nmtllib figure.mtl\no figure\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n"))));
    }

    [Fact]
    public void Anything_else_is_no_mesh()
    {
        Assert.Null(MeshFormats.Extension(File(ImageFiles.Png(new Picture(2, 2, 4, new byte[16]), []))));
        Assert.Null(MeshFormats.Extension(File(Encoding.UTF8.GetBytes("a description of a mesh, in words\n"))));
        Assert.Null(MeshFormats.Extension(File([])));
    }
}
