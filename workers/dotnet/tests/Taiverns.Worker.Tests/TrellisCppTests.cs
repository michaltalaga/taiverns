using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.TrellisCpp;

namespace Taiverns.Worker.Tests;

public sealed class TrellisServerTests
{
    [Theory]
    [InlineData("[2/6]", "DINOv3 conditioning", "", 2, 6)]
    [InlineData("[4/7]", "shape SLAT flow (512)", "", 4, 7)]
    [InlineData("[1/6]", "preprocess", @" C:\Users\someone\temp\trellis-req-0.png (512)", 1, 6)]
    [InlineData("[7/7]", "write", " /tmp/trellis-req-3.glb", 7, 7)]
    public void A_stage_line_gives_the_stages_words_without_its_paths_and_its_place_among_the_stages(string mark, string words, string path, int number, int of)
    {
        var stage = TrellisServer.Stage($"{mark} {words}{path}");

        Assert.Equal((words, number, of), stage);
    }

    [Theory]
    [InlineData("[trellis-server] generate: 1234-byte image, seed 7, res 512, bg auto, uv box")]
    [InlineData("      [dump] pre-remesh mesh")]
    [InlineData("ggml_cuda_init: found 1 CUDA devices")]
    [InlineData("")]
    public void Other_lines_are_no_stage(string line)
    {
        Assert.Null(TrellisServer.Stage(line));
    }

    [Theory]
    [InlineData("      [flow] [....................]  0/12    0.0s  starting", 0, 12)]
    [InlineData("      [flow] [######..............]  4/12    6.1s  ~12s left", 4, 12)]
    [InlineData("[flow] [####################] 25/25   40.2s  ~0s left", 25, 25)]
    public void A_flow_line_gives_the_step_the_flow_is_at_of_how_many(string line, int step, int steps)
    {
        Assert.Equal((step, steps), TrellisServer.FlowStep(line));
    }

    [Theory]
    [InlineData("      [flow] 12 steps, 22 forwards, 16.5s")]
    [InlineData("[4/7] shape SLAT flow (512)")]
    [InlineData("      [c2s-subdiv-stream] blocks.2.8 N=112514 chunks=2x65536")]
    [InlineData("")]
    public void Other_lines_are_no_flow_step(string line)
    {
        Assert.Null(TrellisServer.FlowStep(line));
    }

    [Fact]
    public void An_answers_error_is_read_from_its_json_and_any_other_answer_is_kept_as_it_is()
    {
        var error = "the image has no foreground";

        Assert.Equal(error, TrellisServer.Said(Encoding.UTF8.GetBytes(new JsonObject { ["error"] = error }.ToJsonString())));
        Assert.Equal(error, TrellisServer.Said(Encoding.UTF8.GetBytes(error + "\n")));
    }
}

public sealed class GlbTests
{
    /// <summary>A GLB of only its JSON chunk: what the counts are read from.</summary>
    internal static byte[] Made(JsonObject json)
    {
        var text = Encoding.UTF8.GetBytes(json.ToJsonString());
        var length = (text.Length + 3) / 4 * 4;
        var glb = new byte[20 + length];
        BinaryPrimitives.WriteUInt32LittleEndian(glb, 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)glb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534A);
        text.CopyTo(glb, 20);
        glb.AsSpan(20 + text.Length).Fill((byte)' ');
        return glb;
    }

    /// <summary>A mesh of one primitive per (vertices, indices, mode): its positions and, where given, its indices as accessors.</summary>
    internal static byte[] Mesh(params (int Vertices, int? Indices, int? Mode)[] primitives)
    {
        var accessors = new JsonArray();
        var made = new JsonArray();
        foreach (var (vertices, indices, mode) in primitives)
        {
            accessors.Add(new JsonObject { ["count"] = vertices, ["type"] = "VEC3", ["componentType"] = 5126 });
            var primitive = new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = accessors.Count - 1 } };
            if (indices is { } count)
            {
                accessors.Add(new JsonObject { ["count"] = count, ["type"] = "SCALAR", ["componentType"] = 5125 });
                primitive["indices"] = accessors.Count - 1;
            }
            if (mode is { } drawn) primitive["mode"] = drawn;
            made.Add(primitive);
        }
        return Made(new JsonObject { ["asset"] = new JsonObject { ["version"] = "2.0" }, ["meshes"] = new JsonArray(new JsonObject { ["primitives"] = made }), ["accessors"] = accessors });
    }

    [Fact]
    public void A_meshs_triangles_and_vertices_are_summed_over_its_primitives()
    {
        var (vertices, indices, stripVertices, stripIndices, unindexed) = (1200, 3000, 40, 50, 30);

        var counts = Glb.Count(Mesh((vertices, indices, null), (stripVertices, stripIndices, 5), (unindexed, null, 4)));

        Assert.Equal(indices / 3 + (stripIndices - 2) + unindexed / 3, counts.Triangles);
        Assert.Equal(vertices + stripVertices + unindexed, counts.Vertices);
    }

    [Fact]
    public void Points_and_lines_are_no_triangles()
    {
        var vertices = 12;

        var counts = Glb.Count(Mesh((vertices, null, 0), (vertices, null, 1)));

        Assert.Equal(0, counts.Triangles);
        Assert.Equal(2 * vertices, counts.Vertices);
    }

    [Fact]
    public void What_isnt_a_glb_isnt_read()
    {
        Assert.Throws<InvalidDataException>(() => Glb.Count(Encoding.UTF8.GetBytes("""{"error":"no voxels produced"}""")));
        var broken = Mesh((3, 3, null));
        BinaryPrimitives.WriteUInt32LittleEndian(broken.AsSpan(12), (uint)broken.Length);
        Assert.Throws<InvalidDataException>(() => Glb.Count(broken));
    }
}

public sealed class MeshRequestTests
{
    private static readonly IReadOnlySet<string> Every = TrellisCppPlugin.ModelRoles.Select(role => role.Role).ToHashSet();
    private static readonly IReadOnlySet<string> Required = TrellisCppPlugin.ModelRoles.Where(role => role.Required).Select(role => role.Role).ToHashSet();

    [Fact]
    public void Without_settings_a_mesh_is_made_at_512_keeping_the_pictures_own_transparency_with_a_seed_left_to_the_plugin()
    {
        var request = MeshRequest.Parse(null, null, Required);

        Assert.Equal(new MeshRequest(null, MeshRequest.DefaultResolution, false), request);
    }

    [Fact]
    public void The_input_wins_over_the_models_defaults_which_fill_in_the_rest()
    {
        var (resolution, defaultResolution, seed) = (MeshRequest.Resolutions[^1], MeshRequest.Resolutions[1], 1234);
        var defaults = new JsonObject { ["resolution"] = defaultResolution, ["removeBackground"] = true };

        Assert.Equal(new MeshRequest(seed, resolution, true), MeshRequest.Parse(new JsonObject { ["seed"] = seed, ["resolution"] = resolution }, defaults, Every));
        Assert.Equal(new MeshRequest(null, defaultResolution, false), MeshRequest.Parse(new JsonObject { ["removeBackground"] = false }, defaults, Every));
    }

    [Theory]
    [InlineData("""{"resolution":768}""", null)]
    [InlineData("""{"resolution":"high"}""", null)]
    [InlineData("""{"seed":-1}""", null)]
    [InlineData("""{"seed":4294967296}""", null)]
    [InlineData("""{"removeBackground":"yes"}""", null)]
    [InlineData("""{"steps":12}""", null)]
    [InlineData("""["a picture"]""", null)]
    [InlineData(null, """{"seed":7}""")]
    [InlineData(null, """{"resolution":256}""")]
    public void An_input_the_plugin_cant_read_fails_as_invalid_input(string? input, string? defaults)
    {
        var failure = Assert.Throws<PluginException>(() => MeshRequest.Parse(input is null ? null : JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults), Every));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public void A_resolution_above_512_needs_the_models_1024_shape_flow_and_removing_the_background_needs_birefnet()
    {
        var above = MeshRequest.Resolutions.Where(resolution => resolution > MeshRequest.DefaultResolution).ToList();
        Assert.NotEmpty(above);

        foreach (var resolution in above)
        {
            Assert.Equal(Fields.Invalid("").Code, Assert.Throws<PluginException>(() => MeshRequest.Parse(new JsonObject { ["resolution"] = resolution }, null, Required)).Code);
            Assert.Equal(resolution, MeshRequest.Parse(new JsonObject { ["resolution"] = resolution }, null, new HashSet<string>(Required) { TrellisCppPlugin.ShapeFlow1024 }).Resolution);
        }
        Assert.Equal(Fields.Invalid("").Code, Assert.Throws<PluginException>(() => MeshRequest.Parse(new JsonObject { ["removeBackground"] = true }, null, Required)).Code);
        Assert.True(MeshRequest.Parse(new JsonObject { ["removeBackground"] = true }, null, new HashSet<string>(Required) { TrellisCppPlugin.BiRefNet }).RemoveBackground);
    }

    [Fact]
    public void What_the_record_keeps_is_enough_to_ask_for_the_same_mesh_again()
    {
        var request = new MeshRequest(null, MeshRequest.Resolutions[1], true);
        var seed = 99L;

        var again = MeshRequest.Parse(request.Parameters(seed), null, Every);

        Assert.Equal(request with { Seed = seed }, again);
    }
}

public sealed class TrellisCppPluginTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-trellis-plugin-");
    private readonly DirectoryInfo engine;
    private readonly List<FakeServer> servers = [];
    private Func<MeshAsk, Action<string>, CancellationToken, Task<byte[]>> make = (_, _, _) => Task.FromResult(GlbTests.Mesh((4, 6, null)));

    public TrellisCppPluginTests() => engine = folder.CreateSubdirectory("engine");

    public void Dispose() => folder.Delete(recursive: true);

    internal sealed class FakeServer(ServerStart start, Func<MeshAsk, Action<string>, CancellationToken, Task<byte[]>> make) : IMeshServer
    {
        public ServerStart Start { get; } = start;
        public List<MeshAsk> Asks { get; } = [];
        public bool Running { get; set; } = true;
        public bool Disposed { get; private set; }

        public Task<byte[]> MakeAsync(MeshAsk ask, Action<string> line, CancellationToken cancellation)
        {
            Asks.Add(ask);
            return make(ask, line, cancellation);
        }

        public void Dispose()
        {
            Disposed = true;
            Running = false;
        }
    }

    private sealed class Context(DirectoryInfo work, CancellationToken cancellation) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => cancellation;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }

    private TrellisCppPlugin Plugin(Gpu? gpu = null) => new((start, _, _) =>
    {
        servers.Add(new FakeServer(start, (ask, line, cancellation) => make(ask, line, cancellation)));
        return Task.FromResult<IMeshServer>(servers[^1]);
    }, engine, gpu: gpu);

    /// <summary>A model of the roles given, its files in the cache's way: named by their sha256, in one folder.</summary>
    private ModelFiles Model(IEnumerable<string> roles, JsonNode? defaults = null)
    {
        var cache = folder.CreateSubdirectory("cache");
        var files = roles.Select(role =>
        {
            var bytes = Encoding.UTF8.GetBytes($"the weights of {role}");
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var file = new FileInfo(Path.Combine(cache.FullName, sha256));
            File.WriteAllBytes(file.FullName, bytes);
            return new ModelFile(role, file, sha256);
        }).ToList();
        return new ModelFiles("my-mesh-model", 1, files, defaults, folder.CreateSubdirectory("workspace"));
    }

    private ModelFiles RequiredModel() => Model(TrellisCppPlugin.ModelRoles.Where(role => role.Required).Select(role => role.Role));

    private Context NewContext(CancellationToken cancellation = default) => new(folder.CreateSubdirectory("work-" + Guid.NewGuid().ToString("N")), cancellation);

    /// <summary>A job's picture as the peon's cache keeps it: named by its sha256.</summary>
    private FileInfo Picture()
    {
        var bytes = ImageFiles.Png(new Picture(4, 4, 4, new byte[4 * 4 * 4]), []);
        var file = new FileInfo(Path.Combine(folder.FullName, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    private static Job MeshJob(ModelFiles model, JsonNode? input, IReadOnlyList<FileInfo> files, int attempt = 1) => OneTodo.Job("job-1", TrellisCppPlugin.Generate, input, files, model, attempt, null);

    [Fact]
    public void The_plugin_runs_mesh_jobs_and_names_each_role_once_after_a_file_the_server_reads()
    {
        var plugin = new TrellisCppPlugin();

        Assert.Equal([TrellisCppPlugin.Generate], plugin.Kinds);
        Assert.Equal(plugin.Roles.Count, plugin.Roles.Select(role => role.Role).Distinct().Count());
        Assert.All(plugin.Roles, role => Assert.NotEmpty(role.Patterns));
        // A file named as the server reads it is guessed to play its own role, in a folder of the repository or not.
        Assert.All(plugin.Roles, role => Assert.Equal(role, plugin.Roles.First(other => other.Patterns.Any(pattern => Matches(pattern, ModelFolder.NameOf(role.Role))))));
        Assert.Contains(plugin.Roles, role => role.Role == TrellisCppPlugin.ShapeFlow1024 && !role.Required);
        Assert.Contains(plugin.Roles, role => role.Role == TrellisCppPlugin.BiRefNet && !role.Required);
    }

    /// <summary>Whether a file's name matches a role's pattern, as the dashboard matches them: * for any run of characters, case ignored.</summary>
    private static bool Matches(string pattern, string name) => System.Text.RegularExpressions.Regex.IsMatch(name, "^" + string.Join(".*", pattern.Split('*').Select(System.Text.RegularExpressions.Regex.Escape)) + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    [Fact]
    public void A_machine_with_a_GPU_runs_it_and_one_without_says_why()
    {
        var plugin = new TrellisCppPlugin();
        var nvidia = new Machine([new Gpu("my GPU", ["cuda", "vulkan"], 16, null)], 32, 16);
        var other = new Machine([new Gpu("my other GPU", ["vulkan"], 16, null)], 32, 16);
        var none = new Machine([], 32, 16);

        Assert.True(plugin.CanRunOn(nvidia));
        Assert.True(plugin.CanRunOn(other));
        Assert.Equal("", plugin.WhyNotOn(other));
        Assert.False(plugin.CanRunOn(none));
        Assert.NotEqual("", plugin.WhyNotOn(none));
    }

    [Fact]
    public void Each_system_has_every_build_trellis_cpp_publishes_for_it_each_checked_by_its_hash()
    {
        var release = TrellisCppPlugin.PinnedRelease;

        foreach (var system in release.Builds.GroupBy(build => build.Platform))
        {
            Assert.Equal([EngineBackend.Cuda, EngineBackend.Cuda, EngineBackend.Vulkan, EngineBackend.Rocm], system.Select(build => build.Backend).Order());
            Assert.Equal(system.Count(), system.Select(build => build.Name).Distinct().Count());
            var cuda = system.Where(build => build.Backend == EngineBackend.Cuda).ToList();
            Assert.All(cuda, build => Assert.NotNull(build.Cuda));
            Assert.Equal(cuda.Count, cuda.Select(build => build.Cuda!.Cuda).Distinct().Count());
        }
        Assert.Equal([EngineOs.Windows, EngineOs.Linux], release.Builds.Select(build => build.Platform.Os).Distinct().Order());
        Assert.All(release.Builds.SelectMany(build => build.Archives), archive =>
        {
            Assert.Matches("^[0-9a-f]{64}$", archive.Sha256);
            Assert.True(archive.Size > 0);
            Assert.Contains($"/{release.Tag}/", archive.Url.AbsolutePath, StringComparison.Ordinal);
        });
        Assert.Equal(release.Builds.Count, release.Builds.SelectMany(build => build.Archives).Select(archive => archive.Url).Distinct().Count());
    }

    [Theory]
    [InlineData("13.1", "8.9", 13)]
    [InlineData("13.0", "7.5", 13)]
    [InlineData("12.4", "8.9", 12)]
    [InlineData("13.1", "6.1", 12)]
    [InlineData("13.0", "7.0", 12)]
    [InlineData("12.0", "6.0", 12)]
    public void An_NVIDIA_GPU_gets_the_newest_CUDA_build_its_driver_and_card_run(string cuda, string capability, int chosen)
    {
        var gpu = new Gpu("my GPU", ["cuda", "vulkan"], 16, null, Version.Parse(cuda), Version.Parse(capability));

        foreach (var system in TrellisCppPlugin.PinnedRelease.Builds.Select(build => build.Platform).Distinct())
            Assert.Equal(chosen, EngineChooser.Choose(TrellisCppPlugin.PinnedRelease, system, [gpu]).Build?.Cuda?.Cuda);
    }

    [Fact]
    public void A_model_without_a_file_the_server_needs_or_with_one_it_doesnt_know_doesnt_load()
    {
        var required = TrellisCppPlugin.ModelRoles.Where(role => role.Required).Select(role => role.Role).ToList();

        Assert.Equal(required.ToHashSet(), TrellisCppPlugin.RolesOf(Model(required)));
        Assert.Throws<PluginException>(() => TrellisCppPlugin.RolesOf(Model(required.Skip(1))));
        Assert.Throws<PluginException>(() => TrellisCppPlugin.RolesOf(Model([.. required, "upscaler"])));
    }

    [Fact]
    public async Task The_server_runs_on_the_GPU_its_build_was_chosen_for()
    {
        var gpu = new Gpu("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15, Vulkan: 1, Uuid: "GPU-1");
        var plugin = Plugin(gpu);
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);

        await plugin.RunAsync(MeshJob(model, null, [Picture()]), NewContext()).OnlyAsync();

        Assert.Same(gpu, Assert.Single(servers).Start.Gpu);
    }

    [Fact]
    public void A_server_is_told_the_GPU_to_run_on_by_its_UUID_for_CUDA_and_its_place_for_Vulkan_and_left_to_choose_without_one()
    {
        var models = folder.CreateSubdirectory("models");
        var temp = folder.CreateSubdirectory("temp");
        var gpu = new Gpu("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15, Vulkan: 2, Uuid: "GPU-1");

        var told = TrellisServer.Environment(new ServerStart(engine, models, temp, gpu));
        Assert.Equal(gpu.Uuid, told["CUDA_VISIBLE_DEVICES"]);
        Assert.Equal(gpu.Vulkan, int.Parse(told["GGML_VK_VISIBLE_DEVICES"], CultureInfo.InvariantCulture));

        var amd = TrellisServer.Environment(new ServerStart(engine, models, temp, new Gpu("an AMD GPU", ["vulkan"], 16, 15, Vulkan: 0)));
        Assert.False(amd.ContainsKey("CUDA_VISIBLE_DEVICES"));
        Assert.Equal(0, int.Parse(amd["GGML_VK_VISIBLE_DEVICES"], CultureInfo.InvariantCulture));

        var none = TrellisServer.Environment(new ServerStart(engine, models, temp));
        Assert.False(none.ContainsKey("CUDA_VISIBLE_DEVICES"));
        Assert.False(none.ContainsKey("GGML_VK_VISIBLE_DEVICES"));
        Assert.Equal(temp.FullName, none["TMPDIR"]);
    }

    [Fact]
    public async Task The_server_reads_the_model_from_a_folder_of_its_files_under_their_roles_names_which_unloading_deletes()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);

        await plugin.RunAsync(MeshJob(model, null, [Picture()]), NewContext()).OnlyAsync();

        var start = Assert.Single(servers).Start;
        Assert.Same(engine, start.Engine);
        foreach (var file in model.Files) Assert.Equal(File.ReadAllBytes(file.Path.FullName), File.ReadAllBytes(Path.Combine(start.Models.FullName, ModelFolder.NameOf(file.Role))));
        Assert.Equal(model.Files.Count, start.Models.GetFiles().Length);
        Assert.True(start.Temp.Exists);

        plugin.Unload();

        Assert.True(servers[0].Disposed);
        Assert.False(Directory.Exists(start.Models.FullName));
        Assert.All(model.Files, file => Assert.True(File.Exists(file.Path.FullName)));
    }

    [Fact]
    public void A_model_whose_files_are_already_named_after_their_roles_alone_in_a_folder_is_read_from_there()
    {
        var own = folder.CreateSubdirectory("my-mesh-model");
        var files = TrellisCppPlugin.ModelRoles.Where(role => role.Required).Select(role =>
        {
            var file = new FileInfo(Path.Combine(own.FullName, ModelFolder.NameOf(role.Role)));
            File.WriteAllText(file.FullName, role.Role);
            return new ModelFile(role.Role, file, new string('a', 64));
        }).ToList();
        var model = new ModelFiles("my-mesh-model", 1, files);
        var roles = TrellisCppPlugin.ModelRoles.Select(role => role.Role).ToList();

        Assert.Equal(own.FullName, ModelFolder.InPlaceFolder(model, roles)?.FullName);

        // A file of a role the model doesn't list would be read by the server too.
        File.WriteAllText(Path.Combine(own.FullName, ModelFolder.NameOf(TrellisCppPlugin.BiRefNet)), "");
        Assert.Null(ModelFolder.InPlaceFolder(model, roles));
        Assert.Null(ModelFolder.InPlaceFolder(RequiredModel(), roles));
    }

    [Fact]
    public void A_version_that_names_its_files_after_their_roles_is_read_from_its_folder_on_the_peon_with_no_links()
    {
        var named = folder.CreateSubdirectory("version-folder");
        var files = TrellisCppPlugin.ModelRoles.Where(role => role.Required).Select(role =>
        {
            var file = new FileInfo(Path.Combine(named.FullName, ModelFolder.NameOf(role.Role)));
            File.WriteAllText(file.FullName, role.Role);
            return new ModelFile(role.Role, file, new string('a', 64));
        }).ToList();
        var model = new ModelFiles("my-mesh-model", 1, files, null, folder.CreateSubdirectory("workspace"), named);

        using var made = ModelFolder.Make(model, model.Workspace!, [.. TrellisCppPlugin.ModelRoles.Select(role => role.Role)]);

        Assert.True(made.InPlace);
        Assert.Equal(named.FullName, made.Models.FullName);
        Assert.True(made.Temp.Exists);
    }

    [Fact]
    public async Task One_server_makes_the_meshes_of_one_model_each_with_its_own_settings()
    {
        var plugin = Plugin();
        var model = Model([.. TrellisCppPlugin.ModelRoles.Select(role => role.Role)]);
        await plugin.LoadAsync(model, CancellationToken.None);
        var (seed, resolution) = (42, MeshRequest.Resolutions[^1]);
        var picture = Picture();

        await plugin.RunAsync(MeshJob(model, new JsonObject { ["seed"] = seed, ["resolution"] = resolution, ["removeBackground"] = true }, [picture]), NewContext()).OnlyAsync();
        var unseeded = await plugin.RunAsync(MeshJob(model, null, [picture]), NewContext()).OnlyAsync();

        var server = Assert.Single(servers);
        Assert.Equal([(seed, resolution, true), (unseeded.Seed!.Value, MeshRequest.DefaultResolution, false)], server.Asks.Select(ask => (ask.Seed, ask.Resolution, ask.RemoveBackground)));
        Assert.All(server.Asks, ask => Assert.Equal(File.ReadAllBytes(picture.FullName), ask.Picture));
        Assert.Equal(new MeshRequest(unseeded.Seed, MeshRequest.DefaultResolution, false), MeshRequest.Parse(unseeded.Parameters, null, model.Files.Select(file => file.Role).ToHashSet()));
    }

    [Fact]
    public async Task The_mesh_is_the_loot_with_its_counts_and_the_time_of_each_stage_the_server_began()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);
        var stages = new[] { ("DINOv3 conditioning", 2, 6), ("shape SLAT flow (512)", 4, 7) };
        var (vertices, indices) = (300, 900);
        var mesh = GlbTests.Mesh((vertices, indices, null));
        make = (_, line, _) =>
        {
            line("[trellis-server] generate: an image");
            foreach (var (words, number, of) in stages) line($"[{number}/{of}] {words}");
            return Task.FromResult(mesh);
        };
        var context = NewContext();

        var result = await plugin.RunAsync(MeshJob(model, null, [Picture()]), context).OnlyAsync();

        var loot = Assert.Single(result.Files);
        Assert.StartsWith(context.WorkDirectory.FullName, loot.DirectoryName);
        Assert.Equal(mesh, File.ReadAllBytes(loot.FullName));
        Assert.Equal((indices / 3, vertices), (result.Output!["triangles"]!.GetValue<int>(), result.Output["vertices"]!.GetValue<int>()));
        var timed = result.Output["stages"]!.AsArray().Select(stage => stage!["stage"]!.GetValue<string>()).ToList();
        Assert.Equal(stages.Select(stage => stage.Item1), timed.Skip(1));
        Assert.Equal(context.Reported[0].Stage, timed[0]);
        Assert.All(result.Output["stages"]!.AsArray(), stage => Assert.True(stage!["seconds"]!.GetValue<double>() >= 0));
    }

    [Fact]
    public async Task Progress_is_each_stage_with_its_place_among_them_and_in_a_flow_its_steps()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);
        var stages = new[] { (Words: "DINOv3 conditioning", Number: 2, Of: 6, Flow: 0), (Words: "shape SLAT flow (512)", Number: 4, Of: 7, Flow: 3) };
        make = (_, line, _) =>
        {
            line("      [flow] [######..............]  4/12    6.1s  ~12s left");
            foreach (var stage in stages)
            {
                line($"[{stage.Number}/{stage.Of}] {stage.Words}");
                for (var step = 0; stage.Flow > 0 && step <= stage.Flow; step++) line($"      [flow] [{new string('#', step)}{new string('.', stage.Flow - step)}]  {step}/{stage.Flow}    0.5s  ~1s left");
                if (stage.Flow > 0) line($"      [flow] {stage.Flow} steps, {stage.Flow} forwards, 1.5s");
            }
            return Task.FromResult(GlbTests.Mesh((3, 3, null)));
        };
        var context = NewContext();

        await plugin.RunAsync(MeshJob(model, null, [Picture()]), context).OnlyAsync();

        var reported = context.Reported.Skip(1).ToList();
        var expected = stages.SelectMany(stage => Enumerable.Range(0, stage.Flow == 0 ? 0 : stage.Flow + 1).Select(step => (int?)step).Prepend(null).Select(step => ((string?)stage.Words, step, step is null ? null : (int?)stage.Flow)));
        Assert.Equal(expected, reported.Select(progress => (progress.Stage, progress.Step, progress.Steps)));
        var places = stages.Select(stage => Assert.Single(reported.Where(progress => progress.Stage == stage.Words).Select(progress => progress.Message).Distinct())!).ToList();
        Assert.Equal(places.Count, places.Distinct().Count());
        Assert.All(stages.Zip(places), pair => Assert.Matches($@"\b{pair.First.Number}\b.*\b{pair.First.Of}\b", pair.Second));
    }

    [Fact]
    public async Task A_server_that_crashed_fails_the_job_once_as_worth_another_try_and_starts_again_for_the_next()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);
        make = (_, _, _) =>
        {
            servers[^1].Running = false;
            throw new MeshServerException("trellis-server ended on the way.", ["ggml_abort: an assertion failed"], exitCode: -1073740791);
        };

        var first = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(MeshJob(model, null, [Picture()], attempt: 1), NewContext()).OnlyAsync());
        var second = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(MeshJob(model, null, [Picture()], attempt: 2), NewContext()).OnlyAsync());

        Assert.True(first.Retryable);
        Assert.False(second.Retryable);
        Assert.Equal(first.Code, second.Code);
        Assert.Equal(2, servers.Count);
        Assert.True(servers[0].Disposed);
    }

    [Fact]
    public async Task Running_out_of_memory_is_worth_another_try_whether_the_server_answered_or_crashed()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);
        var failures = new Func<MeshServerException>[]
        {
            () => new MeshServerException("trellis-server answered 500: CUDA error: out of memory", [], status: 500),
            () => new MeshServerException("trellis-server ended on the way.", ["CUDA error: out of memory", "current device: 0"], exitCode: 3),
        };

        foreach (var failure in failures)
        {
            make = (_, _, _) => throw failure();
            var thrown = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(MeshJob(model, null, [Picture()], attempt: 3), NewContext()).OnlyAsync());
            Assert.True(thrown.Retryable);
        }
        Assert.Single(failures.Select(failure => TrellisCppPlugin.Failure(failure(), 1).Code).Distinct());
    }

    [Fact]
    public async Task A_mesh_the_server_refused_fails_for_good_and_the_server_stays_up()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);
        make = (_, _, _) => throw new MeshServerException("trellis-server answered 500: 3D reconstruction failed", ["no voxels produced"], status: 500);

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(MeshJob(model, null, [Picture()]), NewContext()).OnlyAsync());
        make = (_, _, _) => Task.FromResult(GlbTests.Mesh((3, 3, null)));
        await plugin.RunAsync(MeshJob(model, null, [Picture()]), NewContext()).OnlyAsync();

        Assert.False(failure.Retryable);
        Assert.False(Assert.Single(servers).Disposed);
    }

    [Fact]
    public async Task A_stopped_job_ends_the_server_which_the_next_job_starts_again()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);
        using var stop = new CancellationTokenSource();
        make = async (_, _, cancellation) =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellation);
            return [];
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.RunAsync(MeshJob(model, null, [Picture()]), NewContext(stop.Token)).OnlyAsync());
        make = (_, _, _) => Task.FromResult(GlbTests.Mesh((3, 3, null)));
        await plugin.RunAsync(MeshJob(model, null, [Picture()]), NewContext()).OnlyAsync();

        Assert.Equal(2, servers.Count);
        Assert.True(servers[0].Disposed);
        Assert.False(servers[1].Disposed);
    }

    [Fact]
    public async Task Loading_another_model_ends_the_server_of_the_one_before()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);
        await plugin.RunAsync(MeshJob(model, null, [Picture()]), NewContext()).OnlyAsync();

        await plugin.LoadAsync(model with { Name = "my-other-mesh-model" }, CancellationToken.None);

        Assert.True(Assert.Single(servers).Disposed);
    }

    [Fact]
    public async Task A_job_needs_one_picture_as_its_only_file()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);
        var text = new FileInfo(Path.Combine(folder.FullName, "not-a-picture"));
        File.WriteAllText(text.FullName, "a lighthouse on a cliff");

        foreach (var files in new[] { [], [Picture(), Picture()], new[] { text } })
        {
            var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(MeshJob(model, null, files), NewContext()).OnlyAsync());
            Assert.Equal(Fields.Invalid("").Code, failure.Code);
        }
        Assert.Empty(servers);
    }

    [Fact]
    public async Task What_isnt_a_mesh_fails_the_job()
    {
        var plugin = Plugin();
        var model = RequiredModel();
        await plugin.LoadAsync(model, CancellationToken.None);
        make = (_, _, _) => Task.FromResult(Encoding.UTF8.GetBytes("not a mesh"));

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(MeshJob(model, null, [Picture()]), NewContext()).OnlyAsync());

        Assert.False(failure.Retryable);
    }
}
