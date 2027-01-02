using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.AcestepCpp;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Tests;

public sealed class SongRequestTests
{
    private static SongRequest Parse(string? input, string? defaults = null) => SongRequest.Parse(input is null ? null : JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults));

    private static readonly SongRequest Whole = new("choir", "drums", "[Chorus]\nlux", "la", 90, "D minor", 120.5, null, 50, 4.5, Format("opus"));

    private static ISoundFormat Format(string name) => SoundFormats.All.Single(format => format.Name == name);

    [Fact]
    public void A_prompt_alone_is_enough_and_the_rest_is_left_to_the_model()
    {
        Assert.Equal(new SongRequest("choir", null, null, null, null, null, null, null, null, null, SoundFormats.Wav), Parse("""{"prompt":"choir"}"""));
        // An empty text is one not given, as a form's empty field is.
        Assert.Equal(Parse("""{"prompt":"choir"}"""), Parse("""{"prompt":"choir","lyrics":" ","language":"","key":""}"""));
    }

    [Fact]
    public void The_input_wins_over_the_models_defaults_which_fill_in_the_rest()
    {
        var request = Parse("""{"prompt":"choir","lyrics":"lux","bpm":90,"seed":0}""", """{"bpm":120,"language":"la","key":"D minor","seconds":60,"steps":50,"cfg":4.5,"negativePrompt":"drums","format":"flac"}""");

        Assert.Equal(new SongRequest("choir", "drums", "lux", "la", 90, "D minor", 60, 0, 50, 4.5, Format("flac")), request);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("""{"lyrics":"lux"}""", null)]
    [InlineData("""{"prompt":" "}""", null)]
    [InlineData("""{"prompt":"choir","lyrics":["lux"]}""", null)]
    [InlineData("""{"prompt":"choir","seconds":9}""", null)]
    [InlineData("""{"prompt":"choir","seconds":601}""", null)]
    [InlineData("""{"prompt":"choir","bpm":20}""", null)]
    [InlineData("""{"prompt":"choir","bpm":90.5}""", null)]
    [InlineData("""{"prompt":"choir","seed":-1}""", null)]
    [InlineData("""{"prompt":"choir","steps":101}""", null)]
    [InlineData("""{"prompt":"choir","tempo":90}""", null)]
    [InlineData("""{"prompt":"choir","format":"aiff"}""", null)]
    [InlineData("""["choir"]""", null)]
    [InlineData("""{"prompt":"choir"}""", """{"lyrics":"lux"}""")]
    [InlineData("""{"prompt":"choir"}""", """{"seed":7}""")]
    public void An_input_the_plugin_cant_read_fails_as_invalid_input(string? input, string? defaults)
    {
        var failure = Assert.Throws<PluginException>(() => Parse(input, defaults));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public void What_the_record_keeps_is_enough_to_ask_for_the_same_song_again()
    {
        var seed = 99L;

        foreach (var request in new[] { Whole, new SongRequest("choir", null, null, null, null, null, null, null, null, null, SoundFormats.Wav) })
            Assert.Equal(request with { Seed = seed }, SongRequest.Parse(request.Parameters(seed), null));
    }

    [Fact]
    public void A_song_is_asked_for_with_what_was_given_the_seed_for_both_its_models_and_nothing_sung_without_lyrics()
    {
        var body = AceServer.Body(Whole, 7);

        Assert.Equal((Whole.Prompt, Whole.Lyrics, Whole.NegativePrompt, Whole.Language, Whole.Key), ((string?)body["caption"], (string?)body["lyrics"], (string?)body["lm_negative_prompt"], (string?)body["vocal_language"], (string?)body["keyscale"]));
        Assert.Equal((Whole.Bpm, Whole.Seconds, 7L, 7L), ((int?)body["bpm"], (double?)body["duration"], (long?)body["seed"], (long?)body["lm_seed"]));

        var bare = AceServer.Body(Parse("""{"prompt":"choir"}"""), 7);

        // No lyrics at all would have the model write its own.
        Assert.NotEqual("", (string?)bare["lyrics"]);
        Assert.Equal(["caption", "lm_seed", "lyrics", "seed"], bare.Select(field => field.Key).Order());
    }

    [Fact]
    public void A_song_is_made_of_its_plan_with_the_steps_and_the_guidance_asked_for()
    {
        var plan = new JsonObject { ["caption"] = "a longer caption", ["audio_codes"] = "1,2,3", ["output_format"] = "mp3" };

        var body = AceServer.ToMake(plan, Whole);

        Assert.Equal(("a longer caption", "1,2,3"), ((string?)body["caption"], (string?)body["audio_codes"]));
        Assert.Equal((Whole.Steps, Whole.Cfg), ((int?)body["inference_steps"], (double?)body["guidance_scale"]));
        Assert.StartsWith("wav", (string?)body["output_format"]);
        Assert.False(AceServer.ToMake(plan, Parse("""{"prompt":"choir"}""")).ContainsKey("inference_steps"));
    }
}

public sealed class CoverRequestTests
{
    private static CoverRequest Parse(string? input, string? defaults = null) => CoverRequest.Parse(input is null ? null : JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults));

    private static readonly CoverRequest Whole = new("slow jazz", "[Chorus]\nlux", "la", 0.5, null, 50, 4.5, SoundFormats.All.Single(format => format.Name == "opus"));

    [Fact]
    public void A_prompt_alone_is_enough_and_the_input_wins_over_the_models_defaults()
    {
        Assert.Equal(new CoverRequest("slow jazz", null, null, CoverRequest.DefaultCloseness, null, null, null, SoundFormats.Wav), Parse("""{"prompt":"slow jazz","lyrics":" "}"""));
        Assert.Equal(Whole with { Steps = 8, Seed = 0 }, Parse("""{"prompt":"slow jazz","lyrics":"[Chorus]\nlux","steps":8,"seed":0}""", """{"language":"la","closeness":0.5,"steps":50,"cfg":4.5,"format":"opus"}"""));
    }

    [Fact]
    public void One_models_defaults_serve_its_songs_and_its_covers_alike_each_passing_over_the_others()
    {
        const string defaults = """{"bpm":120,"key":"D minor","seconds":60,"negativePrompt":"drums","closeness":0.5,"steps":50}""";

        Assert.Equal((0.5, 50), (Parse("""{"prompt":"slow jazz"}""", defaults).Closeness, Parse("""{"prompt":"slow jazz"}""", defaults).Steps));
        Assert.Equal((120, 50), (SongRequest.Parse(JsonNode.Parse("""{"prompt":"choir"}"""), JsonNode.Parse(defaults)).Bpm, SongRequest.Parse(JsonNode.Parse("""{"prompt":"choir"}"""), JsonNode.Parse(defaults)).Steps));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"lyrics":"lux"}""")]
    [InlineData("""{"prompt":"slow jazz","closeness":1.1}""")]
    [InlineData("""{"prompt":"slow jazz","closeness":-0.1}""")]
    [InlineData("""{"prompt":"slow jazz","seconds":60}""")]
    public void An_input_the_plugin_cant_read_fails_as_invalid_input(string? input)
    {
        Assert.Equal(Fields.Invalid("").Code, Assert.Throws<PluginException>(() => Parse(input)).Code);
    }

    [Fact]
    public void What_the_record_keeps_is_enough_to_ask_for_the_same_cover_again()
    {
        foreach (var request in new[] { Whole, Parse("""{"prompt":"slow jazz"}""") })
            Assert.Equal(request with { Seed = 99 }, CoverRequest.Parse(request.Parameters(99), null));
    }

    [Fact]
    public void A_cover_is_asked_for_with_what_was_given_and_nothing_sung_without_lyrics()
    {
        var body = AceServer.Body(Whole, 7);

        Assert.Equal((Whole.Prompt, Whole.Lyrics, Whole.Language), ((string?)body["caption"], (string?)body["lyrics"], (string?)body["vocal_language"]));
        Assert.Equal(((double?)Whole.Closeness, Whole.Steps, Whole.Cfg, 7L), ((double?)body["audio_cover_strength"], (int?)body["inference_steps"], (double?)body["guidance_scale"], (long?)body["seed"]));
        Assert.StartsWith("wav", (string?)body["output_format"]);

        var bare = AceServer.Body(Parse("""{"prompt":"slow jazz"}"""), 7);

        Assert.Equal((string?)AceServer.Body(SongRequest.Parse(JsonNode.Parse("""{"prompt":"choir"}"""), null), 7)["lyrics"], (string?)bare["lyrics"]);
        Assert.Equal(["audio_cover_strength", "caption", "lyrics", "output_format", "seed", "task_type"], bare.Select(field => field.Key).Order());
    }
}

public sealed class AceServerTests : IDisposable
{
    private static readonly Gpu Nvidia = new("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15, Vulkan: 1, Uuid: "GPU-1");

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-ace-server-");

    public void Dispose() => folder.Delete(recursive: true);

    [Fact]
    public void The_songs_wav_is_the_first_part_of_the_servers_answer_without_the_latents_after_it()
    {
        var wav = WavTests.Made(48_000, 2, 0.5);
        byte[] answer = [.. "--a-boundary\r\nContent-Type: audio/wav\r\n\r\n"u8, .. wav, .. "\r\n--a-boundary\r\nContent-Type: application/octet-stream\r\n\r\n"u8, 1, 2, 3, .. "\r\n--a-boundary--\r\n"u8];

        Assert.Equal(wav, AceServer.Sound(answer));
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"error":"no song"}""")]
    [InlineData("--a-boundary\r\nContent-Type: audio/wav\r\n\r\ncut off")]
    public void An_answer_without_a_whole_part_has_no_song(string answer)
    {
        Assert.Null(AceServer.Sound(Encoding.UTF8.GetBytes(answer)));
    }

    [Fact]
    public void Progress_is_read_from_the_lines_the_server_prints_in_the_order_it_works()
    {
        string[] said =
        [
            "[LM-Phase1] Step 100, 1 active, 13.1 tok/s",
            "[LM-Phase2] Prefill 50ms (shared, 1 cond + 1 uncond)",
            "[LM-Phase2] Step 50, 1 active, 50 total codes, 10.0 tok/s",
            "[DiT] Step 1/8 t=1.000",
            "[DiT] Step 8/8 t=0.300",
            "[VAE] Graph: 415 nodes, T_latent=230",
        ];

        var at = said.Select(AceServer.At).ToList();

        Assert.All(at, Assert.NotNull);
        Assert.Equal(4, at.Select(progress => progress!.Stage).Distinct().Count());
        Assert.Equal(at[1]!.Stage, at[2]!.Stage);
        Assert.NotEqual(at[1], at[2]);
        Assert.Equal([(1, 8), (8, 8)], at.Skip(3).Take(2).Select(progress => (progress!.Step!.Value, progress.Steps!.Value)));
    }

    [Fact]
    public void A_covers_progress_begins_with_the_song_it_is_made_of()
    {
        string[] said = ["[VAE-Enc] Graph: 417 nodes, T_audio=1346664", "[DiT] Step 1/8 t=1.000", "[VAE] Graph: 415 nodes, T_latent=230"];

        var at = said.Select(AceServer.At).ToList();

        Assert.All(at, Assert.NotNull);
        Assert.Equal(said.Length, at.Select(progress => progress!.Stage).Distinct().Count());
    }

    [Theory]
    [InlineData("[Store] Load DiT: 1077 ms")]
    [InlineData("[DiT] Graph: 2063 nodes")]
    [InlineData("[fill Batch0] seed=42:")]
    [InlineData("")]
    public void Other_lines_say_nothing_of_progress(string line)
    {
        Assert.Null(AceServer.At(line));
    }

    [Theory]
    [InlineData("ggml-cuda.dll", "CUDA0")]
    [InlineData("libggml-cuda.so.0", "CUDA0")]
    [InlineData("ggml-vulkan.dll", "Vulkan0")]
    [InlineData("ggml-cpu.dll", null)]
    public void A_build_is_told_the_GPU_by_the_name_of_what_it_runs_on(string library, string? device)
    {
        File.WriteAllText(Path.Combine(folder.FullName, library), "");

        Assert.Equal(device, AceServer.DeviceOf(folder, Nvidia));
        Assert.Null(AceServer.DeviceOf(folder, null));
    }
}

public sealed class AcestepCppPluginTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-acestep-plugin-");
    private readonly DirectoryInfo engine;
    private readonly List<FakeAceServer> servers = [];
    private Func<Action<Progress>, CancellationToken, Task<byte[]>> make = (_, _) => Task.FromResult(WavTests.Made(48_000, 2, 1));

    public AcestepCppPluginTests() => engine = folder.CreateSubdirectory("engine");

    public void Dispose() => folder.Delete(recursive: true);

    private sealed class Context(DirectoryInfo work, CancellationToken cancellation) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => cancellation;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }

    private sealed class FakeAceServer(AceServerStart start, Func<Action<Progress>, CancellationToken, Task<byte[]>> make) : IAceServer
    {
        public AceServerStart Start { get; } = start;
        public List<(SongRequest Request, long Seed)> Asks { get; } = [];
        public List<(CoverRequest Request, byte[] Song, long Seed)> Covers { get; } = [];
        public bool Running { get; set; } = true;
        public bool Disposed { get; private set; }

        public Task<byte[]> MakeAsync(SongRequest request, long seed, Action<Progress> progress, CancellationToken cancellation)
        {
            Asks.Add((request, seed));
            return make(progress, cancellation);
        }

        public Task<byte[]> CoverAsync(CoverRequest request, byte[] song, long seed, Action<Progress> progress, CancellationToken cancellation)
        {
            Covers.Add((request, song, seed));
            return make(progress, cancellation);
        }

        public void Dispose() => (Disposed, Running) = (true, false);
    }

    private AcestepCppPlugin Plugin(Gpu? gpu = null) => new((start, _, _) =>
    {
        servers.Add(new FakeAceServer(start, (progress, cancellation) => make(progress, cancellation)));
        return Task.FromResult<IAceServer>(servers[^1]);
    }, engine, gpu);

    /// <summary>A model of the roles given, all when null, its files in the cache's way: named by their sha256, in one folder.</summary>
    private ModelFiles Model(JsonNode? defaults = null, IEnumerable<string>? roles = null)
    {
        var cache = folder.CreateSubdirectory("cache");
        var files = (roles ?? new AcestepCppPlugin().Roles.Select(role => role.Role)).Select(role =>
        {
            var bytes = Encoding.UTF8.GetBytes($"the weights of {role}");
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var file = new FileInfo(Path.Combine(cache.FullName, sha256));
            File.WriteAllBytes(file.FullName, bytes);
            return new ModelFile(role, file, sha256);
        }).ToList();
        return new ModelFiles("my-song-model", 1, files, defaults, folder.CreateSubdirectory("workspace"));
    }

    private async Task<(AcestepCppPlugin Plugin, ModelFiles Model)> LoadedAsync(JsonNode? defaults = null, Gpu? gpu = null)
    {
        var (plugin, model) = (Plugin(gpu), Model(defaults));
        await plugin.LoadAsync(model, CancellationToken.None);
        return (plugin, model);
    }

    private Context NewContext(CancellationToken cancellation = default) => new(folder.CreateSubdirectory("work-" + Guid.NewGuid().ToString("N")), cancellation);

    private static Job SongJob(ModelFiles model, JsonNode? input = null, IReadOnlyList<FileInfo>? files = null, int attempt = 1) => OneTodo.Job("job-1", AcestepCppPlugin.Music, input ?? new JsonObject { ["prompt"] = "choir" }, files ?? [], model, attempt, null);

    private static Job CoverJob(ModelFiles model, params FileInfo[] files) => OneTodo.Job("job-1", AcestepCppPlugin.Cover, new JsonObject { ["prompt"] = "slow jazz" }, files, model, 1, null);

    /// <summary>A file a todo brings, named without an extension, as the cache names them by their hashes.</summary>
    private FileInfo Brought(byte[] bytes)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, Guid.NewGuid().ToString("N")));
        File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    /// <summary>Whether a file's name matches a role's pattern, as the dashboard matches them: * for any run of characters, case ignored.</summary>
    private static bool Matches(string pattern, string name) => Regex.IsMatch(name, "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.IgnoreCase);

    [Theory]
    [InlineData("acestep-5Hz-lm-4B-Q8_0.gguf", AcestepCppPlugin.LanguageModel)]
    [InlineData("acestep-v15-xl-turbo-Q8_0.gguf", AcestepCppPlugin.Diffusion)]
    [InlineData("acestep-v15-base-BF16.gguf", AcestepCppPlugin.Diffusion)]
    [InlineData("Qwen3-Embedding-0.6B-Q8_0.gguf", AcestepCppPlugin.TextEncoder)]
    [InlineData("vae-BF16.gguf", AcestepCppPlugin.Vae)]
    public void A_published_file_is_guessed_to_play_its_role(string published, string role)
    {
        Assert.Equal(role, new AcestepCppPlugin().Roles.First(other => other.Patterns.Any(pattern => Matches(pattern, published))).Role);
    }

    [Fact]
    public void A_machine_with_a_GPU_runs_it_and_one_without_says_why()
    {
        var plugin = new AcestepCppPlugin();
        var other = new Machine([new Gpu("my GPU", ["vulkan"], 16, null)], 32, 16);
        var none = new Machine([], 32, 16);

        Assert.True(plugin.CanRunOn(other));
        Assert.Equal("", plugin.WhyNotOn(other));
        Assert.False(plugin.CanRunOn(none));
        Assert.NotEqual("", plugin.WhyNotOn(none));
    }

    [Fact]
    public void Each_file_of_the_release_is_checked_by_its_hash_and_has_its_own_address()
    {
        var release = AcestepCppPlugin.PinnedRelease;
        var archives = release.Builds.Select(build => Assert.Single(build.Archives)).ToList();

        Assert.All(archives, archive =>
        {
            Assert.Matches("^[0-9a-f]{64}$", archive.Sha256);
            Assert.True(archive.Size > 1_000_000);
            Assert.Contains($"/{release.Tag}/", archive.Url.AbsolutePath, StringComparison.Ordinal);
        });
        Assert.Equal(archives.Count, archives.Select(archive => archive.Url).Distinct().Count());
        Assert.Equal(archives.Count, archives.Select(archive => archive.Sha256).Distinct().Count());
        Assert.Contains(release.Commit, release.Tag, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("13.1", "8.9", EngineBackend.Cuda)]
    [InlineData("13.0", "7.5", EngineBackend.Cuda)]
    [InlineData("12.8", "8.9", EngineBackend.Vulkan)]
    [InlineData("13.0", "6.1", EngineBackend.Vulkan)]
    public void An_NVIDIA_GPU_gets_the_CUDA_build_where_its_driver_and_card_run_it_and_Vulkans_where_not(string cuda, string capability, EngineBackend chosen)
    {
        var gpu = new Gpu("my GPU", ["cuda", "vulkan"], 16, null, Version.Parse(cuda), Version.Parse(capability));

        foreach (var system in AcestepCppPlugin.PinnedRelease.Builds.Select(build => build.Platform).Distinct())
            Assert.Equal(chosen, EngineChooser.Choose(AcestepCppPlugin.PinnedRelease, system, [gpu]).Build?.Backend);
    }

    [Fact]
    public async Task A_model_without_a_file_the_server_needs_or_with_one_it_doesnt_know_doesnt_load()
    {
        var plugin = Plugin();
        var roles = plugin.Roles.Select(role => role.Role).ToList();

        foreach (var missing in roles) await Assert.ThrowsAsync<PluginException>(() => plugin.LoadAsync(Model(roles: roles.Where(role => role != missing)), CancellationToken.None));
        await Assert.ThrowsAsync<PluginException>(() => plugin.LoadAsync(Model(roles: [.. roles, "upscaler"]), CancellationToken.None));
    }

    [Fact]
    public async Task The_server_runs_on_the_GPU_chosen_and_reads_the_model_from_a_folder_which_unloading_deletes()
    {
        var gpu = new Gpu("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15, Vulkan: 1, Uuid: "GPU-1");
        var (plugin, model) = await LoadedAsync(gpu: gpu);

        await plugin.RunAsync(SongJob(model), NewContext()).OnlyAsync();

        var start = Assert.Single(servers).Start;
        Assert.Same(engine, start.Engine);
        Assert.Same(gpu, start.Gpu);
        foreach (var file in model.Files) Assert.Equal(File.ReadAllBytes(file.Path.FullName), File.ReadAllBytes(Path.Combine(start.Models.FullName, AceServer.FileOf(file.Role))));

        plugin.Unload();

        Assert.True(servers[0].Disposed);
        Assert.False(Directory.Exists(start.Models.FullName));
        Assert.All(model.Files, file => Assert.True(File.Exists(file.Path.FullName)));
    }

    [Fact]
    public async Task The_song_is_the_loot_with_how_long_it_is_and_the_seed_it_was_made_with()
    {
        var (plugin, model) = await LoadedAsync(new JsonObject { ["bpm"] = 90 });
        var wav = WavTests.Made(48_000, 2, 2.5);
        make = (_, _) => Task.FromResult(wav);
        var context = NewContext();

        var result = await plugin.RunAsync(SongJob(model, new JsonObject { ["prompt"] = "choir", ["lyrics"] = "lux" }), context).OnlyAsync();

        var loot = Assert.Single(result.Files);
        Assert.StartsWith(context.WorkDirectory.FullName, loot.DirectoryName);
        Assert.Equal(wav, File.ReadAllBytes(loot.FullName));
        Assert.Equal((2.5, 48_000, 2), (result.Output!["seconds"]!.GetValue<double>(), result.Output["sampleRate"]!.GetValue<int>(), result.Output["channels"]!.GetValue<int>()));
        var ask = Assert.Single(Assert.Single(servers).Asks);
        Assert.Equal(("choir", "lux", 90), (ask.Request.Prompt, ask.Request.Lyrics, ask.Request.Bpm));
        Assert.Equal(ask.Seed, result.Seed);
        Assert.Equal(result.Seed, result.Parameters!["seed"]!.GetValue<long>());
    }

    [Fact]
    public async Task The_loot_is_in_the_format_asked_for_or_the_models_own_and_the_record_says_which()
    {
        var (plugin, model) = await LoadedAsync(new JsonObject { ["format"] = "flac" });

        foreach (var (input, expected) in new[] { (new JsonObject { ["prompt"] = "choir" }, "flac"), (new JsonObject { ["prompt"] = "choir", ["format"] = "opus" }, "opus") })
        {
            var result = await plugin.RunAsync(SongJob(model, input), NewContext()).OnlyAsync();

            Assert.Equal("." + expected, Assert.Single(result.Files).Extension);
            Assert.Equal(expected, result.Parameters!["format"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Progress_is_the_servers_start_then_what_it_says_and_a_server_already_up_isnt_started()
    {
        var (plugin, model) = await LoadedAsync();
        var said = new[] { new Progress("planning"), new Progress("making", 1, 8) };
        make = (progress, _) =>
        {
            foreach (var at in said) progress(at);
            return Task.FromResult(WavTests.Made(48_000, 2, 1));
        };
        var (first, second) = (NewContext(), NewContext());

        await plugin.RunAsync(SongJob(model), first).OnlyAsync();
        await plugin.RunAsync(SongJob(model), second).OnlyAsync();

        static IEnumerable<(string?, int?, int?)> Places(IEnumerable<Progress> progress) => progress.Select(at => (at.Stage, at.Step, at.Steps));
        Assert.Equal(Places(said), Places(first.Reported.Skip(1)));
        Assert.Equal(Places(said), Places(second.Reported));
    }

    [Fact]
    public async Task What_the_server_gives_that_is_no_sound_fails_the_job()
    {
        var (plugin, model) = await LoadedAsync();
        make = (_, _) => Task.FromResult(Encoding.UTF8.GetBytes("not a sound"));

        await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(SongJob(model), NewContext()).OnlyAsync());
    }

    [Fact]
    public async Task A_stopped_job_ends_the_server_which_the_next_job_starts_again()
    {
        var (plugin, model) = await LoadedAsync();
        using var stop = new CancellationTokenSource();
        make = async (_, cancellation) =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellation);
            return [];
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.RunAsync(SongJob(model), NewContext(stop.Token)).OnlyAsync());
        make = (_, _) => Task.FromResult(WavTests.Made(48_000, 2, 1));
        await plugin.RunAsync(SongJob(model), NewContext()).OnlyAsync();

        Assert.Equal([true, false], servers.Select(server => server.Disposed));
    }

    [Fact]
    public async Task A_cover_is_made_of_the_song_the_todo_brings_in_whatever_format_it_is()
    {
        var (plugin, model) = await LoadedAsync(new JsonObject { ["closeness"] = 0.5 });
        var song = WavTests.Made(44_100, 2, 1.5);
        var cover = WavTests.Made(48_000, 2, 1.5);
        make = (_, _) => Task.FromResult(cover);
        var flac = SoundFormatsTests.Written(SoundFormats.All.Single(format => format.Name == "flac"), song);
        var context = NewContext();

        var result = await plugin.RunAsync(CoverJob(model, Brought(flac)), context).OnlyAsync();

        var loot = Assert.Single(result.Files);
        Assert.Equal(cover, File.ReadAllBytes(loot.FullName));
        Assert.Equal([loot.Name], context.WorkDirectory.EnumerateFiles("*", SearchOption.AllDirectories).Select(file => file.Name));
        var server = Assert.Single(servers);
        Assert.Empty(server.Asks);
        var ask = Assert.Single(server.Covers);
        Assert.Equal(("slow jazz", 0.5), (ask.Request.Prompt, ask.Request.Closeness));
        Assert.Equal(Wav.Read(song), Wav.Read(ask.Song));
        Assert.Equal((ask.Seed, ask.Seed), (result.Seed!.Value, result.Parameters!["seed"]!.GetValue<long>()));
    }

    [Fact]
    public async Task A_cover_of_no_song_of_two_or_of_what_isnt_a_song_is_refused_before_a_server_starts()
    {
        var (plugin, model) = await LoadedAsync();
        var song = Brought(WavTests.Made(48_000, 2, 1));

        foreach (var files in new FileInfo[][] { [], [song, song], [Brought("not a song"u8.ToArray())] })
            Assert.Equal(Fields.Invalid("").Code, (await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(CoverJob(model, files), NewContext()).OnlyAsync())).Code);
        Assert.Empty(servers);
    }

    [Fact]
    public async Task A_job_with_files_or_without_a_model_is_refused_before_a_server_starts()
    {
        var (plugin, model) = await LoadedAsync();
        var file = Brought(WavTests.Made(48_000, 2, 1));

        Assert.Equal(Fields.Invalid("").Code, (await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(SongJob(model, files: [file]), NewContext()).OnlyAsync())).Code);
        await Assert.ThrowsAsync<PluginException>(() => Plugin().RunAsync(SongJob(model), NewContext()).OnlyAsync());
        Assert.Empty(servers);
    }
}
