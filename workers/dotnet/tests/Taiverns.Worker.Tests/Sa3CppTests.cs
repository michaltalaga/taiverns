using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Sa3Cpp;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Tests;

public sealed class WavTests
{
    private const int HeaderSize = 44;

    /// <summary>A silent WAV of 16-bit samples, with a chunk of an odd size before them where asked, as some programs write.</summary>
    internal static byte[] Made(int sampleRate, int channels, double seconds, string? note = null) => Made(sampleRate, channels, new short[(int)(sampleRate * seconds) * channels], note);

    /// <summary>A WAV of 16-bit samples, the channels' one after another.</summary>
    internal static byte[] Made(int sampleRate, int channels, short[] samples, string? note = null)
    {
        var frame = channels * sizeof(short);
        var chunk = note is null ? [] : Chunk("LIST", Encoding.ASCII.GetBytes(note));
        var format = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(format, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(2), (ushort)channels);
        BinaryPrimitives.WriteInt32LittleEndian(format.AsSpan(4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(format.AsSpan(8), sampleRate * frame);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(12), (ushort)frame);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(14), 8 * sizeof(short));
        byte[] chunks = [.. "WAVE"u8, .. Chunk("fmt ", format), .. chunk, .. Chunk("data", MemoryMarshal.AsBytes<short>(samples).ToArray())];
        return Chunk("RIFF", chunks);
    }

    private static byte[] Chunk(string name, byte[] content)
    {
        var size = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)content.Length);
        return [.. Encoding.ASCII.GetBytes(name), .. size, .. content, .. new byte[content.Length % 2]];
    }

    [Theory]
    [InlineData(44_100, 2, 1.5, null)]
    [InlineData(48_000, 1, 0.25, null)]
    [InlineData(44_100, 2, 2, "odd")]
    public void A_wav_tells_its_rate_its_channels_and_how_long_it_is(int sampleRate, int channels, double seconds, string? note)
    {
        Assert.Equal(new WavSound(sampleRate, channels, seconds), Wav.Read(Made(sampleRate, channels, seconds, note)));
    }

    [Fact]
    public void What_isnt_a_wav_or_has_no_sound_isnt_read()
    {
        var wav = Made(44_100, 2, 1);

        Assert.Throws<InvalidDataException>(() => Wav.Read([]));
        Assert.Throws<InvalidDataException>(() => Wav.Read(Encoding.UTF8.GetBytes("""{"error":"no sound was made, for want of a model"}""")));
        Assert.Throws<InvalidDataException>(() => Wav.Read(Made(44_100, 2, 0)));
        for (var cut = 0; cut <= HeaderSize; cut++) Assert.Throws<InvalidDataException>(() => Wav.Read(wav.AsSpan(0, cut)));
    }

    [Fact]
    public void A_wav_whose_header_promises_more_than_it_holds_is_as_long_as_what_it_holds()
    {
        var wav = Made(44_100, 2, 2);

        Assert.Equal(1, Wav.Read(wav.AsSpan(0, HeaderSize + (wav.Length - HeaderSize) / 2)).Seconds);
    }
}

public sealed class SoundRequestTests
{
    private const double DefaultSeconds = 30;

    private static ISoundFormat Format(string name) => SoundFormats.All.Single(format => format.Name == name);

    private static SoundRequest Parse(string? input, string? defaults = null) => SoundRequest.Parse(input is null ? null : JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults), DefaultSeconds);

    [Fact]
    public void A_prompt_alone_is_enough_and_the_seed_is_left_to_the_plugin()
    {
        Assert.Equal(new SoundRequest("rain", null, DefaultSeconds, null, SoundRequest.DefaultSteps, SoundRequest.DefaultCfg, SoundFormats.Wav), Parse("""{"prompt":"rain"}"""));
    }

    [Fact]
    public void The_input_wins_over_the_models_defaults_which_fill_in_the_rest()
    {
        var request = Parse("""{"prompt":"rain","seconds":12.5,"seed":0}""", """{"seconds":60,"steps":50,"cfg":4.5,"negativePrompt":"thunder","format":"flac"}""");

        Assert.Equal(new SoundRequest("rain", "thunder", 12.5, 0, 50, 4.5, Format("flac")), request);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("""{"seconds":3}""", null)]
    [InlineData("""{"prompt":" "}""", null)]
    [InlineData("""{"prompt":7}""", null)]
    [InlineData("""{"prompt":"rain","seconds":0}""", null)]
    [InlineData("""{"prompt":"rain","seconds":381}""", null)]
    [InlineData("""{"prompt":"rain","seed":-1}""", null)]
    [InlineData("""{"prompt":"rain","seed":2147483648}""", null)]
    [InlineData("""{"prompt":"rain","steps":0}""", null)]
    [InlineData("""{"prompt":"rain","cfg":-1}""", null)]
    [InlineData("""{"prompt":"rain","lyrics":"la la"}""", null)]
    [InlineData("""{"prompt":"rain","format":"aiff"}""", null)]
    [InlineData("""{"prompt":"rain","format":3}""", null)]
    [InlineData("""["rain"]""", null)]
    [InlineData("""{"prompt":"rain"}""", """{"prompt":"snow"}""")]
    [InlineData("""{"prompt":"rain"}""", """{"seed":7}""")]
    [InlineData("""{"prompt":"rain"}""", """{"steps":"many"}""")]
    public void An_input_the_plugin_cant_read_fails_as_invalid_input(string? input, string? defaults)
    {
        var failure = Assert.Throws<PluginException>(() => Parse(input, defaults));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public void What_the_record_keeps_is_enough_to_ask_for_the_same_sound_again()
    {
        var seed = 99L;

        foreach (var request in new[] { new SoundRequest("rain", "thunder", 12.5, null, 50, 4.5, Format("opus")), new SoundRequest("rain", null, 3, null, 8, 1, SoundFormats.Wav) })
            Assert.Equal(request with { Seed = seed }, SoundRequest.Parse(request.Parameters(seed), null, DefaultSeconds));
    }
}

public sealed class Sa3ServerTests
{
    [Fact]
    public void A_sound_is_asked_for_with_all_its_settings_and_what_it_should_not_be_only_where_given()
    {
        var request = new SoundRequest("rain", "thunder", 12.5, null, 50, 4.5, SoundFormats.Wav);

        var body = Sa3Server.Body(request, 7);

        Assert.Equal((request.Prompt, request.NegativePrompt), (body["prompt"]!.GetValue<string>(), body["negative_prompt"]!.GetValue<string>()));
        Assert.Equal((request.Seconds, 7L), (body["duration"]!.GetValue<double>(), body["seed"]!.GetValue<long>()));
        Assert.Equal((request.Steps, request.Cfg), (body["steps"]!.GetValue<int>(), body["cfg_scale"]!.GetValue<double>()));
        Assert.False(Sa3Server.Body(request with { NegativePrompt = null }, 7).ContainsKey("negative_prompt"));
    }

    [Fact]
    public void Progress_is_the_servers_stage_with_its_steps_once_it_counts_them()
    {
        static Progress? At(string answer) => Sa3Server.At(JsonNode.Parse(answer)!.AsObject());

        Assert.Equal(new Progress("queued"), At("""{"status":"queued","step":0,"total_steps":0}"""));
        Assert.Equal(new Progress("generating", 3, 8), At("""{"status":"generating","step":3,"total_steps":8}"""));
        Assert.Null(At("""{"error":"unknown session"}"""));
    }

    [Fact]
    public void A_server_is_told_the_GPU_to_run_on_and_to_take_sounds_as_long_as_a_request_may_ask_for()
    {
        var gpu = new Gpu("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15, Vulkan: 2, Uuid: "GPU-1");

        var told = Sa3Server.Environment(gpu);

        foreach (var (name, value) in EngineServer.GpuEnvironment(gpu)) Assert.Equal(value, told[name]);
        Assert.Equal(SoundRequest.MostSeconds, int.Parse(told["SA3_MAX_DURATION"], CultureInfo.InvariantCulture));
    }
}

public sealed class Sa3CppPluginTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-sa3-plugin-");
    private readonly DirectoryInfo engine;
    private readonly List<FakeSoundServer> servers = [];
    private Func<Action<Progress>, CancellationToken, Task<byte[]>> make = (_, _) => Task.FromResult(WavTests.Made(44_100, 2, 1));

    public Sa3CppPluginTests() => engine = folder.CreateSubdirectory("engine");

    public void Dispose() => folder.Delete(recursive: true);

    private sealed class Context(DirectoryInfo work, CancellationToken cancellation) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => cancellation;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }

    private sealed class FakeSoundServer(SoundServerStart start, Func<Action<Progress>, CancellationToken, Task<byte[]>> make) : ISoundServer
    {
        public SoundServerStart Start { get; } = start;
        public List<(SoundRequest Request, long Seed)> Asks { get; } = [];
        public bool Running { get; set; } = true;
        public bool Disposed { get; private set; }

        public Task<byte[]> MakeAsync(SoundRequest request, long seed, Action<Progress> progress, CancellationToken cancellation)
        {
            Asks.Add((request, seed));
            return make(progress, cancellation);
        }

        public void Dispose() => (Disposed, Running) = (true, false);
    }

    private Sa3CppPlugin Plugin(Gpu? gpu = null) => new((start, _, _) =>
    {
        servers.Add(new FakeSoundServer(start, (progress, cancellation) => make(progress, cancellation)));
        return Task.FromResult<ISoundServer>(servers[^1]);
    }, engine, gpu);

    /// <summary>A model of the roles given, all when null, its files in the cache's way: named by their sha256, in one folder.</summary>
    private ModelFiles Model(JsonNode? defaults = null, IEnumerable<string>? roles = null)
    {
        var cache = folder.CreateSubdirectory("cache");
        var files = (roles ?? new Sa3CppPlugin().Roles.Select(role => role.Role)).Select(role =>
        {
            var bytes = Encoding.UTF8.GetBytes($"the weights of {role}");
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var file = new FileInfo(Path.Combine(cache.FullName, sha256));
            File.WriteAllBytes(file.FullName, bytes);
            return new ModelFile(role, file, sha256);
        }).ToList();
        return new ModelFiles("my-sound-model", 1, files, defaults, folder.CreateSubdirectory("workspace"));
    }

    private async Task<(Sa3CppPlugin Plugin, ModelFiles Model)> LoadedAsync(JsonNode? defaults = null, Gpu? gpu = null)
    {
        var (plugin, model) = (Plugin(gpu), Model(defaults));
        await plugin.LoadAsync(model, CancellationToken.None);
        return (plugin, model);
    }

    private Context NewContext(CancellationToken cancellation = default) => new(folder.CreateSubdirectory("work-" + Guid.NewGuid().ToString("N")), cancellation);

    private static Job SoundJob(ModelFiles model, JsonNode? input = null, string kind = Sa3CppPlugin.Sound, IReadOnlyList<FileInfo>? files = null, int attempt = 1) => OneTodo.Job("job-1", kind, input ?? new JsonObject { ["prompt"] = "rain" }, files ?? [], model, attempt, null);

    /// <summary>Whether a file's name matches a role's pattern, as the dashboard matches them: * for any run of characters, case ignored.</summary>
    private static bool Matches(string pattern, string name) => Regex.IsMatch(name, "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.IgnoreCase);

    [Theory]
    [InlineData("stable-audio-3-medium-dit-1.5B-v1.0-F16.gguf", Sa3CppPlugin.Diffusion)]
    [InlineData("stable-audio-3-small-sfx-same-s-v1.0-F16.gguf", Sa3CppPlugin.Vae)]
    [InlineData("stable-audio-3-small-music-conditioner-v1.0-F32.gguf", Sa3CppPlugin.Conditioner)]
    [InlineData("t5gemma-b-b-ul2-encoder-0.3B-v1.0-F16.gguf", Sa3CppPlugin.TextEncoder)]
    [InlineData("t5gemma-b-b-ul2-v1.0-vocab.gguf", Sa3CppPlugin.Tokenizer)]
    public void A_published_file_is_guessed_to_play_its_role_and_the_server_finds_it_by_a_name_of_the_same_role(string published, string role)
    {
        var roles = new Sa3CppPlugin().Roles;
        string RoleOf(string name) => roles.First(other => other.Patterns.Any(pattern => Matches(pattern, name))).Role;

        Assert.Equal(role, RoleOf(published));
        Assert.Equal(role, RoleOf(Sa3Server.FileNames[role]));
        Assert.Equal(roles.Select(other => other.Role).Order(), Sa3Server.FileNames.Keys.Order());
    }

    [Fact]
    public void A_machine_with_a_GPU_runs_it_and_one_without_says_why()
    {
        var plugin = new Sa3CppPlugin();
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
    public void Each_archive_of_the_release_is_checked_by_its_hash_and_has_its_own_address()
    {
        var release = Sa3CppPlugin.PinnedRelease;
        var archives = release.Builds.SelectMany(build => build.Archives).ToList();

        Assert.All(archives, archive =>
        {
            Assert.Matches("^[0-9a-f]{64}$", archive.Sha256);
            Assert.True(archive.Size > 0);
            Assert.Contains($"/{release.Tag}/", archive.Url.AbsolutePath, StringComparison.Ordinal);
        });
        Assert.Equal(archives.Count, archives.Select(archive => archive.Url).Distinct().Count());
        Assert.Equal(archives.Count, archives.Select(archive => archive.Sha256).Distinct().Count());
    }

    [Fact]
    public void An_NVIDIA_GPU_on_Windows_gets_the_CUDA_build_and_any_other_GPU_or_system_Vulkans()
    {
        static EngineBackend? Chosen(EngineOs os, Gpu gpu) => EngineChooser.Choose(Sa3CppPlugin.PinnedRelease, Sa3CppPlugin.PinnedRelease.Builds.First(build => build.Platform.Os == os).Platform, [gpu]).Build?.Backend;
        var nvidia = new Gpu("my GPU", ["cuda", "vulkan"], 16, null, Version.Parse("13.1"), Version.Parse("8.9"));
        var amd = new Gpu("my other GPU", ["vulkan"], 16, null);

        Assert.Equal(EngineBackend.Cuda, Chosen(EngineOs.Windows, nvidia));
        Assert.Equal(EngineBackend.Vulkan, Chosen(EngineOs.Windows, amd));
        Assert.Equal(EngineBackend.Vulkan, Chosen(EngineOs.Linux, nvidia));
        Assert.Equal(EngineBackend.Vulkan, Chosen(EngineOs.Linux, amd));
    }

    [Fact]
    public void What_the_server_runs_on_is_read_from_its_line_of_json_among_ggmls_own()
    {
        var props = Sa3CppPlugin.Props(["ggml_vulkan: Found 1 Vulkan devices:", "{ not json", """{"version":"1.2.3","devices":[{"name":"Vulkan0","description":"my GPU","type":"gpu"},{"name":"CPU","description":"my CPU","type":"cpu"}]}"""]);

        Assert.Equal("1.2.3", props?.Version);
        Assert.Equal([("Vulkan0", false), ("CPU", true)], props?.Devices.Select(device => (device.Device.Name, device.OnTheCpu)));
        Assert.Null(Sa3CppPlugin.Props(["usage: sa3-server"]));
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

        await plugin.RunAsync(SoundJob(model), NewContext()).OnlyAsync();

        var start = Assert.Single(servers).Start;
        Assert.Same(engine, start.Engine);
        Assert.Same(gpu, start.Gpu);
        foreach (var file in model.Files) Assert.Equal(File.ReadAllBytes(file.Path.FullName), File.ReadAllBytes(Path.Combine(start.Models.FullName, Sa3Server.FileNames[file.Role])));

        plugin.Unload();

        Assert.True(servers[0].Disposed);
        Assert.False(Directory.Exists(start.Models.FullName));
        Assert.All(model.Files, file => Assert.True(File.Exists(file.Path.FullName)));
    }

    [Fact]
    public async Task One_server_makes_the_sounds_of_one_model_music_longer_than_an_effect_where_nothing_says_how_long()
    {
        var (plugin, model) = await LoadedAsync(new JsonObject { ["steps"] = 20 });

        await plugin.RunAsync(SoundJob(model, kind: Sa3CppPlugin.Music), NewContext()).OnlyAsync();
        await plugin.RunAsync(SoundJob(model, kind: Sa3CppPlugin.Sound), NewContext()).OnlyAsync();
        await plugin.RunAsync(SoundJob(model, new JsonObject { ["prompt"] = "thunder", ["seconds"] = 7, ["seed"] = 42 }), NewContext()).OnlyAsync();

        var asks = Assert.Single(servers).Asks;
        Assert.True(asks[0].Request.Seconds > asks[1].Request.Seconds);
        Assert.Equal(("thunder", 7d, 42L), (asks[2].Request.Prompt, asks[2].Request.Seconds, asks[2].Seed));
        Assert.All(asks, ask => Assert.Equal(20, ask.Request.Steps));
    }

    [Fact]
    public async Task The_sound_is_the_loot_with_how_long_it_is_and_the_seed_it_was_made_with()
    {
        var (plugin, model) = await LoadedAsync();
        var wav = WavTests.Made(48_000, 1, 2.5);
        make = (_, _) => Task.FromResult(wav);
        var context = NewContext();

        var result = await plugin.RunAsync(SoundJob(model), context).OnlyAsync();

        var loot = Assert.Single(result.Files);
        Assert.StartsWith(context.WorkDirectory.FullName, loot.DirectoryName);
        Assert.Equal(wav, File.ReadAllBytes(loot.FullName));
        Assert.Equal((2.5, 48_000, 1), (result.Output!["seconds"]!.GetValue<double>(), result.Output["sampleRate"]!.GetValue<int>(), result.Output["channels"]!.GetValue<int>()));
        Assert.Equal(Assert.Single(servers).Asks[0].Seed, result.Seed);
        Assert.Equal(result.Seed, result.Parameters!["seed"]!.GetValue<long>());
    }

    [Fact]
    public async Task The_loot_is_in_the_format_asked_for_or_the_models_own_and_the_record_says_which()
    {
        var (plugin, model) = await LoadedAsync(new JsonObject { ["format"] = "flac" });

        foreach (var (input, expected) in new[] { (new JsonObject { ["prompt"] = "rain" }, "flac"), (new JsonObject { ["prompt"] = "rain", ["format"] = "opus" }, "opus") })
        {
            var result = await plugin.RunAsync(SoundJob(model, input), NewContext()).OnlyAsync();

            Assert.Equal("." + expected, Assert.Single(result.Files).Extension);
            Assert.Equal(expected, result.Parameters!["format"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Progress_is_the_servers_start_then_what_it_says_and_a_server_already_up_isnt_started()
    {
        var (plugin, model) = await LoadedAsync();
        var said = new[] { new Progress("generating", 1, 8), new Progress("decoding") };
        make = (progress, _) =>
        {
            foreach (var at in said) progress(at);
            return Task.FromResult(WavTests.Made(44_100, 2, 1));
        };
        var (first, second) = (NewContext(), NewContext());

        await plugin.RunAsync(SoundJob(model), first).OnlyAsync();
        await plugin.RunAsync(SoundJob(model), second).OnlyAsync();

        static IEnumerable<(string?, int?, int?)> Places(IEnumerable<Progress> progress) => progress.Select(at => (at.Stage, at.Step, at.Steps));
        Assert.Equal(Places(said), Places(first.Reported.Skip(1)));
        Assert.Equal(Places(said), Places(second.Reported));
    }

    [Fact]
    public async Task What_the_server_gives_that_is_no_sound_fails_the_job()
    {
        var (plugin, model) = await LoadedAsync();
        make = (_, _) => Task.FromResult(Encoding.UTF8.GetBytes("not a sound"));

        await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(SoundJob(model), NewContext()).OnlyAsync());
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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.RunAsync(SoundJob(model), NewContext(stop.Token)).OnlyAsync());
        make = (_, _) => Task.FromResult(WavTests.Made(44_100, 2, 1));
        await plugin.RunAsync(SoundJob(model), NewContext()).OnlyAsync();

        Assert.Equal([true, false], servers.Select(server => server.Disposed));
    }

    [Fact]
    public async Task A_job_with_files_or_without_a_model_is_refused_before_a_server_starts()
    {
        var (plugin, model) = await LoadedAsync();
        var file = new FileInfo(Path.Combine(folder.FullName, "a-sound"));
        File.WriteAllBytes(file.FullName, WavTests.Made(44_100, 2, 1));

        Assert.Equal(Fields.Invalid("").Code, (await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(SoundJob(model, files: [file]), NewContext()).OnlyAsync())).Code);
        await Assert.ThrowsAsync<PluginException>(() => Plugin().RunAsync(SoundJob(model), NewContext()).OnlyAsync());
        Assert.Empty(servers);
    }
}
