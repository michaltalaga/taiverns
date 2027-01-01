using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Pixal3dCpp;
using Taiverns.Worker.Plugins.TrellisCpp;

namespace Taiverns.Worker.Tests;

public sealed class ViewsRequestTests
{
    [Fact]
    public void Without_settings_a_mesh_is_made_at_1024_with_a_seed_left_to_the_plugin()
    {
        Assert.Equal(new ViewsRequest(null, ViewsRequest.DefaultResolution), ViewsRequest.Parse(null, null));
    }

    [Fact]
    public void The_input_wins_over_the_models_defaults_which_fill_in_the_rest()
    {
        var (low, high) = (ViewsRequest.Resolutions[0], ViewsRequest.Resolutions[^1]);
        var defaults = new JsonObject { ["resolution"] = high };

        Assert.Equal(new ViewsRequest(7, high), ViewsRequest.Parse(new JsonObject { ["seed"] = 7 }, defaults));
        Assert.Equal(new ViewsRequest(null, low), ViewsRequest.Parse(new JsonObject { ["resolution"] = low }, defaults));
    }

    [Theory]
    [InlineData("""{ "resolution": 512 }""", null)]
    [InlineData(null, """{ "resolution": 512 }""")]
    [InlineData("""{ "removeBackground": true }""", null)]
    [InlineData("""{ "seed": "seven" }""", null)]
    [InlineData(null, """{ "seed": 7 }""")]
    public void An_input_the_plugin_cant_read_fails_as_invalid_input(string? input, string? defaults)
    {
        var failure = Assert.Throws<PluginException>(() => ViewsRequest.Parse(input is null ? null : JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults)));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
    }

    [Fact]
    public void What_the_record_keeps_is_enough_to_ask_for_the_same_mesh_again()
    {
        var request = new ViewsRequest(null, ViewsRequest.Resolutions[^1]);

        Assert.Equal(request with { Seed = 9 }, ViewsRequest.Parse(request.Parameters(9), null));
    }
}

public sealed class Pixal3dCppPluginTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-pixal3d-plugin-");
    private readonly DirectoryInfo engine;
    private readonly List<FakeMeshServer> servers = [];

    public Pixal3dCppPluginTests() => engine = folder.CreateSubdirectory("engine");

    public void Dispose() => folder.Delete(recursive: true);

    private sealed class Context(DirectoryInfo work) : IJobContext
    {
        public CancellationToken Cancellation => CancellationToken.None;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) { }
    }

    private Pixal3dCppPlugin Plugin() => new((start, _, _) =>
    {
        servers.Add(new FakeMeshServer(start, (_, _, _) => Task.FromResult(GlbTests.Mesh((4, 6, null)))));
        return Task.FromResult<IMeshServer>(servers[^1]);
    }, engine);

    /// <summary>A model of every role, its files in the cache's way: named by their sha256, in one folder.</summary>
    private ModelFiles Model()
    {
        var cache = folder.CreateSubdirectory("cache");
        var files = Pixal3dCppPlugin.ModelRoles.Select(role =>
        {
            var bytes = Encoding.UTF8.GetBytes($"the weights of {role.Role}");
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var file = new FileInfo(Path.Combine(cache.FullName, sha256));
            File.WriteAllBytes(file.FullName, bytes);
            return new ModelFile(role.Role, file, sha256);
        }).ToList();
        return new ModelFiles("my-views-model", 1, files, null, folder.CreateSubdirectory("workspace"));
    }

    private Context NewContext() => new(folder.CreateSubdirectory("work-" + Guid.NewGuid().ToString("N")));

    /// <summary>A view as the peon's cache keeps it, named by its sha256: a picture of the place given, cut out or not.</summary>
    private FileInfo View(int place, bool cutOut = true)
    {
        var channels = cutOut ? 4 : 3;
        var pixels = Enumerable.Repeat((byte)(place * 40), 4 * 4 * channels).ToArray();
        var bytes = ImageFiles.Png(new Picture(4, 4, channels, pixels), []);
        var file = new FileInfo(Path.Combine(folder.FullName, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    private IReadOnlyList<FileInfo> Views() => [.. Enumerable.Range(0, ViewsRequest.ViewCount).Select(place => View(place))];

    private static Job ViewsJob(ModelFiles model, JsonNode? input, IReadOnlyList<FileInfo> files) => OneTodo.Job("job-1", Pixal3dCppPlugin.Reconstruct, input, files, model, 1, null);

    [Fact]
    public void The_plugin_runs_four_view_mesh_jobs_and_names_each_role_once_after_a_file_the_server_reads()
    {
        var plugin = new Pixal3dCppPlugin();

        Assert.Equal([Pixal3dCppPlugin.Reconstruct], plugin.Kinds);
        Assert.Null(plugin.InputKeys(TrellisCppPlugin.Generate));
        Assert.Equal(plugin.Roles.Count, plugin.Roles.Select(role => role.Role).Distinct().Count());
        Assert.All(plugin.Roles, role => Assert.True(role.Required));
        // A file named as the server reads it is guessed to play its own role.
        Assert.All(plugin.Roles, role => Assert.Equal(role, plugin.Roles.First(other => other.Patterns.Any(pattern => Matches(pattern, TrellisServer.FileOf(role.Role))))));
    }

    private static bool Matches(string pattern, string name) => System.Text.RegularExpressions.Regex.IsMatch(name, "^" + string.Join(".*", pattern.Split('*').Select(System.Text.RegularExpressions.Regex.Escape)) + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    [Fact]
    public void Each_system_has_every_build_pixal3d_cpp_publishes_for_it_each_checked_by_its_hash()
    {
        var release = Pixal3dCppPlugin.PinnedRelease;

        foreach (var system in release.Builds.GroupBy(build => build.Platform))
        {
            Assert.Equal([EngineBackend.Cuda, EngineBackend.Cuda, EngineBackend.Vulkan, EngineBackend.Rocm], system.Select(build => build.Backend).Order());
            Assert.Equal(system.Count(), system.Select(build => build.Name).Distinct().Count());
        }
        Assert.Equal([EngineOs.Windows, EngineOs.Linux], release.Builds.Select(build => build.Platform.Os).Distinct().Order());
        Assert.All(release.Builds.SelectMany(build => build.Archives), archive =>
        {
            Assert.Matches("^[0-9a-f]{64}$", archive.Sha256);
            Assert.True(archive.Size > 0);
            Assert.Contains($"/{release.Tag}/", archive.Url.AbsolutePath, StringComparison.Ordinal);
        });
        Assert.Equal(release.Builds.Count, release.Builds.SelectMany(build => build.Archives).Select(archive => archive.Url).Distinct().Count());
        Assert.NotEqual(TrellisCppPlugin.PinnedRelease.Engine, release.Engine);
    }

    [Fact]
    public async Task The_four_views_go_to_the_server_in_their_order_with_the_seed_and_resolution()
    {
        var plugin = Plugin();
        var model = Model();
        await plugin.LoadAsync(model, CancellationToken.None);
        var views = Views();
        var resolution = ViewsRequest.Resolutions[^1];

        var result = await plugin.RunAsync(ViewsJob(model, new JsonObject { ["seed"] = 42, ["resolution"] = resolution }, views), NewContext()).OnlyAsync();

        var ask = Assert.IsType<ViewsAsk>(Assert.Single(Assert.Single(servers).Asks));
        Assert.Equal(views.Select(view => File.ReadAllBytes(view.FullName)), ask.Views);
        Assert.Equal((42, resolution), (ask.Seed, ask.Resolution));
        Assert.Equal(42, result.Seed);
        Assert.Equal(new ViewsRequest(42, resolution), ViewsRequest.Parse(result.Parameters, null));
        Assert.True(Assert.Single(result.Files).Exists);
    }

    [Fact]
    public async Task The_form_names_each_view_by_its_place_so_the_server_takes_them_in_order()
    {
        var views = Enumerable.Range(0, ViewsRequest.ViewCount).Select(place => new[] { (byte)place }).ToList();
        using var form = new ViewsAsk(views, 7, ViewsRequest.DefaultResolution).Form();

        var parts = form.Select(part => (Name: part.Headers.ContentDisposition!.Name!.Trim('"'), File: part.Headers.ContentDisposition.FileName?.Trim('"'), Part: part)).ToList();
        var sent = parts.Where(part => part.File is not null).ToList();
        Assert.Equal(Enumerable.Range(0, views.Count).Select(place => $"view{place}"), sent.Select(part => part.Name));
        Assert.Equal(sent.Select(part => part.Name + ".png"), sent.Select(part => part.File));
        for (var place = 0; place < views.Count; place++) Assert.Equal(views[place], await sent[place].Part.ReadAsByteArrayAsync());
        var fields = parts.Where(part => part.File is null).ToDictionary(part => part.Name, part => part.Part);
        Assert.Equal("7", await fields["seed"].ReadAsStringAsync());
        Assert.Equal(ViewsRequest.DefaultResolution.ToString(CultureInfo.InvariantCulture), await fields["resolution"].ReadAsStringAsync());
        Assert.True(double.Parse(await fields["mesh_scale"].ReadAsStringAsync(), CultureInfo.InvariantCulture) > 0);
    }

    [Fact]
    public async Task A_job_needs_four_pictures_each_cut_out_and_none_is_sent_otherwise()
    {
        var plugin = Plugin();
        var model = Model();
        await plugin.LoadAsync(model, CancellationToken.None);
        var text = new FileInfo(Path.Combine(folder.FullName, "not-a-picture"));
        File.WriteAllText(text.FullName, "a lighthouse on a cliff");
        var views = Views();

        foreach (var files in new IReadOnlyList<FileInfo>[] { [], [.. views.Take(3)], [.. views, View(4)], [.. views.Take(3), View(3, cutOut: false)], [.. views.Take(3), text] })
        {
            var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(ViewsJob(model, null, files), NewContext()).OnlyAsync());
            Assert.Equal(Fields.Invalid("").Code, failure.Code);
        }
        Assert.Empty(servers);
    }

    [Fact]
    public async Task A_model_without_a_file_the_server_needs_doesnt_load()
    {
        var plugin = Plugin();
        var model = Model();

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.LoadAsync(model with { Files = [.. model.Files.Skip(1)] }, CancellationToken.None));

        Assert.Equal("missingRole", failure.Code);
    }
}
