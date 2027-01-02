using System.IO.Compression;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Plugins.Bloodshot;

namespace Taiverns.Worker.Tests;

/// <summary>The bloodshot plugin, with tools of the test's in place of the compiler and the sandbox.</summary>
public sealed class BloodshotTests : IDisposable
{
    private static readonly byte[] Video = "an MP4"u8.ToArray();

    /// <summary>How a program that Blood built ends when it crashes, as it does on an error it found itself.</summary>
    private const int CrashExit = 101;

    private static readonly string[] Crash = ["render: starting film.mp4", "blood crash: exception 0xC0000005", "#0 ntdll.dll+0x1 (0x7ffe1)", "#1 thedriver.dll+0x1f34ea (0x7ffe2)", "#2 thedriver.dll+0x1f34eb (0x7ffe3)", "#3 program.exe+0x2 (0x7ff6)"];

    /// <summary>The version the tests' engine says it holds.</summary>
    private const string Version = "1.2.3";

    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("taiverns-bloodshot-test-");

    public void Dispose() => home.Delete(recursive: true);

    /// <summary>Tools that build and render by what the test says, and keep what they were asked and what the film's folder held.</summary>
    private sealed class FakeTools : IFilmTools
    {
        public FakeTools(DirectoryInfo engine)
        {
            Source = engine.CreateSubdirectory("source");
            Write(Source, BloodshotPlugin.VersionFile, $"{Version}\n");
            Write(Source, "src/core.blood", "core");
            Write(Source, "src/examples/flagship/celadon.blood", "celadon");
        }

        public DirectoryInfo Source { get; }
        public List<string> Asked { get; } = [];
        public Dictionary<string, string> Held { get; } = [];
        public int BuildExit { get; set; }
        public int RenderExit { get; set; }
        /// <summary>What the program says as it crashes in the GPU's ray tracing; null where it doesn't.</summary>
        public string[]? CrashSays { get; set; }
        public string[] BuildSays { get; set; } = [];
        public string[] RenderSays { get; set; } = ["render: frame 15/120 (12%, ~6.1 fps, 2440 ms)", "rendered: film.mp4 (1280x720 @ 30fps, 120 frames [0..120) in 9 ms, ~1 fps)"];
        public Action<FilmFolder> Makes { get; set; } = folder => File.WriteAllBytes(folder.Video.FullName, Video);

        public Task CheckAsync(CancellationToken cancellation) => Task.CompletedTask;

        public Task<int> BuildAsync(FilmFolder folder, string film, Action<string> line, CancellationToken cancellation)
        {
            Asked.Add($"build {film}");
            foreach (var file in folder.Source.EnumerateFiles("*", SearchOption.AllDirectories)) Held[Path.GetRelativePath(folder.Source.FullName, file.FullName).Replace('\\', '/')] = File.ReadAllText(file.FullName);
            foreach (var said in BuildSays) line(said);
            return Task.FromResult(BuildExit);
        }

        public Task<int> RenderAsync(FilmFolder folder, FilmRequest request, FilmLight light, Action<string> line, CancellationToken cancellation)
        {
            Asked.Add(light == FilmLight.Fastest ? $"render {request.Film}" : $"render {request.Film} {light}");
            if (light == FilmLight.Fastest && CrashSays is { } crash)
            {
                foreach (var said in crash) line(said);
                return Task.FromResult(CrashExit);
            }
            foreach (var said in RenderSays) line(said);
            Makes(folder);
            return Task.FromResult(RenderExit);
        }
    }

    private sealed class Context(DirectoryInfo work) : IJobContext
    {
        public CancellationToken Cancellation => CancellationToken.None;
        public DirectoryInfo WorkDirectory => work;
        public List<Progress> Reports { get; } = [];
        public void Report(Progress progress) => Reports.Add(progress);
    }

    private static void Write(DirectoryInfo folder, string path, string text)
    {
        var file = new FileInfo(Path.Combine([folder.FullName, .. path.Split('/')]));
        file.Directory!.Create();
        File.WriteAllText(file.FullName, text);
    }

    private FileInfo Zip(params (string Path, string Text)[] files)
    {
        var zip = new FileInfo(Path.Combine(home.FullName, $"{Guid.NewGuid():N}"));
        using var archive = ZipFile.Open(zip.FullName, ZipArchiveMode.Create);
        foreach (var (path, text) in files)
        {
            using var writer = new StreamWriter(archive.CreateEntry(path).Open());
            writer.Write(text);
        }
        return zip;
    }

    private FakeTools Tools() => new(home);

    private async Task<(TodoResult Result, Context Context)> RunAsync(FakeTools tools, object input, params FileInfo[] files)
    {
        var context = new Context(home.CreateSubdirectory("work"));
        var job = OneTodo.Job("a-job", BloodshotPlugin.Render, JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(input)), files, null, 1, null);
        return (await new BloodshotPlugin(tools, home).RunAsync(job, context).OnlyAsync(), context);
    }

    private DirectoryInfo FilmFolderLeft => new(Path.Combine(home.FullName, FilmTools.Film));

    [Fact]
    public async Task A_film_is_built_from_bloodshots_source_with_its_own_files_over_it_then_rendered_and_nothing_of_it_is_left()
    {
        var tools = Tools();

        var (result, context) = await RunAsync(tools, new { film = "my_film" }, Zip(("src/examples/studies/my_film.blood", "mine"), ("src/examples/flagship/celadon.blood", "changed"), ("assets/pictures/a.png", "a picture")));

        Assert.Equal(["build my_film", "render my_film"], tools.Asked);
        Assert.Equal(("core", "mine", "changed", "a picture"), (tools.Held["src/core.blood"], tools.Held["src/examples/studies/my_film.blood"], tools.Held["src/examples/flagship/celadon.blood"], tools.Held["assets/pictures/a.png"]));
        Assert.Equal(Video, File.ReadAllBytes(Assert.Single(result.Files).FullName));
        Assert.Equal((1280, 720, 30.0, 120, 4.0), (result.Output!["width"]!.GetValue<int>(), result.Output["height"]!.GetValue<int>(), result.Output["fps"]!.GetValue<double>(), result.Output["frames"]!.GetValue<int>(), result.Output["seconds"]!.GetValue<double>()));
        Assert.Contains(context.Reports, report => report is { Step: 15, Steps: 120 });
        Assert.False(FilmFolderLeft.Exists);
        Assert.Equal("celadon", File.ReadAllText(Path.Combine(tools.Source.FullName, "src", "examples", "flagship", "celadon.blood")));
    }

    [Fact]
    public async Task A_film_of_bloodshots_own_needs_no_zip()
    {
        var tools = Tools();

        await RunAsync(tools, new { film = "celadon" });

        Assert.Equal("celadon", tools.Held["src/examples/flagship/celadon.blood"]);
    }

    [Theory]
    [InlineData("src/core.blood")]
    [InlineData("scripts/bloodshot")]
    [InlineData("../outside.blood")]
    [InlineData("src/examples/../../../outside.blood")]
    [InlineData("assets/../src/core.blood")]
    [InlineData("/etc/passwd")]
    [InlineData("assets/C:/outside")]
    [InlineData("assets\\..\\..\\outside")]
    [InlineData("assets/a\\..\\..\\..\\outside")]
    [InlineData("assets/film.png:hidden")]
    [InlineData("assets/nul.png")]
    [InlineData("assets//a.png")]
    public async Task A_zip_with_a_file_outside_a_films_places_is_refused_before_anything_is_built(string path)
    {
        var tools = Tools();

        var refused = await Assert.ThrowsAsync<PluginException>(() => RunAsync(tools, new { film = "my_film" }, Zip((path, "a file"))));

        Assert.Equal("invalidInput", refused.Code);
        Assert.Empty(tools.Asked);
        Assert.Equal("core", File.ReadAllText(Path.Combine(tools.Source.FullName, "src", "core.blood")));
        Assert.False(FilmFolderLeft.Exists);
    }

    [Fact]
    public async Task A_file_that_isnt_a_zip_is_refused()
    {
        var file = new FileInfo(Path.Combine(home.FullName, "not-a-zip"));
        File.WriteAllText(file.FullName, "text");

        Assert.Equal("invalidInput", (await Assert.ThrowsAsync<PluginException>(() => RunAsync(Tools(), new { film = "my_film" }, file))).Code);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{ "film": "--help" }""")]
    [InlineData("""{ "film": "../celadon" }""")]
    [InlineData("""{ "film": "celadon", "width": 640 }""")]
    [InlineData("""{ "film": "celadon", "width": 641, "height": 360 }""")]
    [InlineData("""{ "film": "celadon", "from": 10, "to": 10 }""")]
    [InlineData("""{ "film": "celadon", "seed": 1 }""")]
    public void An_input_that_asks_for_no_film_that_can_be_made_is_refused(string input) =>
        Assert.Equal("invalidInput", Assert.Throws<PluginException>(() => FilmRequest.Parse(JsonNode.Parse(input))).Code);

    [Fact]
    public void A_films_program_is_told_only_what_the_input_gives()
    {
        var whole = FilmRequest.Parse(JsonNode.Parse("""{ "film": "celadon" }""")).Arguments("film.mp4");
        var part = FilmRequest.Parse(JsonNode.Parse("""{ "film": "celadon", "width": 640, "height": 360, "fps": 24, "from": 5, "to": 9 }""")).Arguments("film.mp4");

        Assert.Equal(["--render", "film.mp4", "--backend", "ffmpeg"], whole);
        Assert.Equal([.. whole, "--size", "640x360", "--fps", "24", "--from", "f5", "--to", "f9"], part);
    }

    [Fact]
    public async Task A_film_for_another_bloodshot_is_refused_and_one_for_the_peons_is_made()
    {
        var tools = Tools();

        Assert.Equal("wrongVersion", (await Assert.ThrowsAsync<PluginException>(() => RunAsync(tools, new { film = "celadon", bloodshot = "99.0.0" }))).Code);
        Assert.Empty(tools.Asked);
        await RunAsync(tools, new { film = "celadon", bloodshot = Version });
        Assert.NotEmpty(tools.Asked);
    }

    [Fact]
    public async Task A_film_that_doesnt_build_fails_for_good_with_what_the_compiler_said_and_isnt_run()
    {
        var tools = Tools();
        (tools.BuildExit, tools.BuildSays) = (1, ["my_film.blood:3: no such name"]);

        var failed = await Assert.ThrowsAsync<PluginException>(() => RunAsync(tools, new { film = "my_film" }, Zip(("src/examples/my_film.blood", "mine"))));

        Assert.Equal(("buildFailed", false), (failed.Code, failed.Retryable));
        Assert.Contains(tools.BuildSays[0], failed.Message);
        Assert.Equal(["build my_film"], tools.Asked);
        Assert.False(FilmFolderLeft.Exists);
    }

    [Theory]
    [InlineData("VC/Tools/MSVC/14.44.1", "Windows Kits/10/Include/10.0.1", "Windows Kits/10/Lib/10.0.1")]
    [InlineData("crt", "sdk/include", "sdk/lib")]
    public void Microsofts_files_are_found_under_their_versions_and_where_an_older_peon_put_them(string c, string headers, string libraries)
    {
        void Make(string path) => home.CreateSubdirectory(Path.Combine(["microsoft", .. path.Split('/')]));

        foreach (var part in (string[])["ucrt", "um", "shared", "winrt"]) Make($"{headers}/{part}");
        foreach (var part in (string[])["ucrt", "um"]) Make($"{libraries}/{part}/x86_64");
        Make($"{c}/include");
        var unfinished = MicrosoftLibraries.In(home);
        Make($"{c}/lib/x86_64");

        Assert.False(unfinished);
        Assert.True(MicrosoftLibraries.In(home));
    }

    [Fact]
    public void Running_out_of_memory_may_be_tried_elsewhere_a_crash_once_more_and_the_films_own_failure_never()
    {
        bool Retryable(int exitCode, string said, int attempt, bool crashed = false) => BloodshotPlugin.Failure("my_film", new FilmRun(exitCode, crashed, [said], [], null), attempt).Retryable;

        Assert.True(Retryable(1, "out of memory", attempt: 2));
        Assert.True(Retryable(CrashExit, "", attempt: 1, crashed: true));
        Assert.False(Retryable(CrashExit, "", attempt: 2, crashed: true));
        Assert.False(Retryable(1, "no such picture", attempt: 1));
    }

    [Fact]
    public async Task A_film_that_crashes_in_the_gpus_ray_tracing_is_made_without_it()
    {
        var tools = Tools();
        tools.CrashSays = Crash;

        var (result, _) = await RunAsync(tools, new { film = "celadon" });

        Assert.Equal(["build celadon", "render celadon", $"render celadon {FilmLight.WithoutRayTracing}"], tools.Asked);
        Assert.Equal(Video, File.ReadAllBytes(Assert.Single(result.Files).FullName));
    }

    [Fact]
    public async Task A_film_that_fails_both_ways_tells_of_the_crash_and_the_library_it_was_in_and_not_of_each_call()
    {
        var tools = Tools();
        (tools.CrashSays, tools.RenderExit, tools.RenderSays) = (Crash, 1, ["not made this way"]);

        var failed = await Assert.ThrowsAsync<PluginException>(() => RunAsync(tools, new { film = "celadon" }));

        Assert.Equal("engineCrashed", failed.Code);
        Assert.Contains("thedriver.dll", failed.Message);
        Assert.Contains(Crash[1], failed.Message);
        Assert.DoesNotContain("0x1f34ea", failed.Message);
    }

    [Fact]
    public async Task A_film_that_fails_without_a_crash_isnt_made_another_way()
    {
        var tools = Tools();
        (tools.RenderExit, tools.RenderSays) = (CrashExit, ["blood trap: index out of bounds", "#0 program.exe+0x2 (0x7ff6)"]);

        var failed = await Assert.ThrowsAsync<PluginException>(() => RunAsync(tools, new { film = "celadon" }));

        Assert.Equal("generationFailed", failed.Code);
        Assert.Equal(["build celadon", "render celadon"], tools.Asked);
    }

    [Fact]
    public async Task What_a_film_leaves_in_its_videos_place_is_taken_only_when_it_is_a_file_of_its_own()
    {
        var secret = new FileInfo(Path.Combine(home.FullName, "the-users-own"));
        File.WriteAllText(secret.FullName, "a secret");
        var tools = Tools();

        foreach (var makes in (Action<FilmFolder>[])[_ => { }, folder => File.WriteAllBytes(folder.Video.FullName, []), folder => Directory.CreateDirectory(folder.Video.FullName)])
        {
            tools.Makes = makes;
            Assert.Equal("generationFailed", (await Assert.ThrowsAsync<PluginException>(() => RunAsync(tools, new { film = "celadon" }))).Code);
        }
        // Windows lets only some users make links.
        if (OperatingSystem.IsWindows()) return;
        tools.Makes = folder => File.CreateSymbolicLink(folder.Video.FullName, secret.FullName);
        Assert.Equal("generationFailed", (await Assert.ThrowsAsync<PluginException>(() => RunAsync(tools, new { film = "celadon" }))).Code);
        Assert.Equal("a secret", File.ReadAllText(secret.FullName));
    }

    [Fact]
    public async Task What_a_film_says_reaches_the_failure_without_a_terminals_commands()
    {
        var tools = Tools();
        (tools.RenderExit, tools.RenderSays) = (1, ["\u001b[2Jgone"]);

        var failed = await Assert.ThrowsAsync<PluginException>(() => RunAsync(tools, new { film = "celadon" }));

        Assert.Contains("gone", failed.Message);
        Assert.DoesNotContain('\u001b', failed.Message);
    }
}
