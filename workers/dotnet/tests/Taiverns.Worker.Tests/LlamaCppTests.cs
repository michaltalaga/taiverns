using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.LlamaCpp;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Tests;

/// <summary>Speech as the tests make it up: a tone of a loudness, between two silences, as the model leaves around a line.</summary>
internal static class Speech
{
    public const int SampleRate = 48_000;

    public const double SilenceBefore = 0.2, SilenceAfter = 0.3;

    public static byte[] Wav(double seconds, double amplitude = 0.1, int channels = 1)
    {
        var silence = (Before: (int)(SampleRate * SilenceBefore), After: (int)(SampleRate * SilenceAfter));
        var tone = (int)(SampleRate * seconds);
        var samples = new short[(silence.Before + tone + silence.After) * channels];
        for (var i = 0; i < tone * channels; i++) samples[silence.Before * channels + i] = (short)(Math.Sin(2 * Math.PI * 440 * i / SampleRate) * amplitude * short.MaxValue);
        return WavTests.Made(SampleRate, channels, samples);
    }

    public static byte[] Silence(double seconds) => WavTests.Made(SampleRate, 1, seconds);

    /// <summary>The stretches of sound in a recording, in seconds, each with its loudest sample, of the loudest there is: those with a silence of a twentieth of a second between them.</summary>
    public static IReadOnlyList<(double From, double To, double Peak)> Sounds(byte[] wav)
    {
        var take = Take.Read(wav);
        var heard = take.Samples.Index().Where(sample => Math.Abs((int)sample.Item) > short.MaxValue / 1000).ToList();
        var sounds = new List<(double From, double To, double Peak)>();
        foreach (var (index, sample) in heard)
        {
            var (at, size) = ((double)index / take.SampleRate, Math.Abs((int)sample) / (double)short.MaxValue);
            if (sounds.Count == 0 || at - sounds[^1].To > 0.05) sounds.Add((at, at, size));
            else sounds[^1] = (sounds[^1].From, at, Math.Max(sounds[^1].Peak, size));
        }
        return sounds;
    }
}

public sealed class ScriptTests
{
    [Fact]
    public void Each_line_is_said_by_itself_with_its_own_direction_and_blank_lines_are_skipped()
    {
        var script = Script.Read("(shouting, furious) Hold the gate!\r\n\r\nNobody (not even the cook) moved.\n  ( tired )We wait.  ");

        Assert.Equal([new ScriptLine(1, "Hold the gate!", "shouting, furious"), new ScriptLine(3, "Nobody (not even the cook) moved."), new ScriptLine(4, "We wait.", "tired")], script.Lines);
        Assert.Equal(0, script.End);
    }

    [Fact]
    public void A_pause_goes_before_the_line_after_it_and_pauses_together_add_up()
    {
        var script = Script.Read("[pause 1s]\nFirst.\n[pause 1.5s]\n[PAUSE 2 s]\nSecond.\nThird.\n[pause 0.5s]");

        Assert.Equal([1, 3.5, null], script.Lines.Select(line => line.Pause));
        Assert.Equal(0.5, script.End);
    }

    [Fact]
    public void A_pause_within_a_line_splits_it_and_the_direction_goes_on_after_it()
    {
        var script = Script.Read("(afraid) They're coming [pause 1s] ... all of them [pause 2s].");

        Assert.Equal([new ScriptLine(1, "They're coming", "afraid"), new ScriptLine(1, "... all of them", "afraid", 1)], script.Lines);
        Assert.Equal(2, script.End);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n ")]
    [InlineData("[pause 1s]")]
    [InlineData("Hello.\n(sighs)")]
    [InlineData("Hello.\n(sighs) [pause 1s]")]
    [InlineData("Hello.\n***")]
    [InlineData("(whispering Hello.")]
    [InlineData("Hello [laughs] there.")]
    [InlineData("Hello [pause] there.")]
    [InlineData("Hello [pause 1,5s] there.")]
    [InlineData("Hello [pause -1s] there.")]
    [InlineData("Hello [pause 1.5s there.")]
    [InlineData("Hello pause 1.5s] there.")]
    [InlineData("Hello [pause 11s] there.")]
    [InlineData("Hello.\n[pause 6s]\n[pause 6s]\nYou.")]
    public void What_cant_be_said_or_looks_like_a_mistyped_tag_is_refused(string script)
    {
        var failure = Assert.Throws<PluginException>(() => Script.Read(script));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public void A_mistake_is_told_with_its_line()
    {
        Assert.Contains("3", Assert.Throws<PluginException>(() => Script.Read("Hello.\n\nHello [laughs] there.")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_line_or_a_script_too_long_is_refused_and_the_longest_isnt()
    {
        static string Lines(int count) => string.Join('\n', Enumerable.Repeat("Hello.", count));
        var longest = new string('a', Script.MostLineLength);

        Assert.Equal(longest, Assert.Single(Script.Read($"(calm) {longest}").Lines).Text);
        Assert.Throws<PluginException>(() => Script.Read(longest + "a"));
        Assert.Equal(Script.MostLines, Script.Read(Lines(Script.MostLines)).Lines.Count);
        Assert.Throws<PluginException>(() => Script.Read(Lines(Script.MostLines + 1)));
    }
}

public sealed class SpeechRequestTests
{
    private static SpeechRequest Parse(string? input, string? defaults = null, bool recordedVoice = false) => SpeechRequest.Parse(input is null ? null : JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults), recordedVoice);

    private static ISoundFormat Format(string name) => SoundFormats.All.Single(format => format.Name == name);

    [Fact]
    public void The_input_wins_over_the_models_defaults_which_fill_in_the_rest()
    {
        Assert.Equal(new SpeechRequest("Hello.", null, null, SoundFormats.Wav), Parse("""{"script":"Hello."}"""));
        Assert.Equal(new SpeechRequest("Hello.", "a calm narrator", 0, Format("flac")), Parse("""{"script":"Hello.","seed":0}""", """{"voice":"a calm narrator","format":"flac"}"""));
        Assert.Equal(new SpeechRequest("Hello.", "an old commander", null, Format("mp3")), Parse("""{"script":"Hello.","voice":"an old commander","format":"mp3"}""", """{"voice":"a calm narrator","format":"flac"}"""));
    }

    [Fact]
    public void A_recording_of_the_voice_wins_over_the_models_default_voice_and_is_refused_beside_one_described()
    {
        Assert.Null(Parse("""{"script":"Hello."}""", """{"voice":"a calm narrator"}""", recordedVoice: true).Voice);
        Assert.Throws<PluginException>(() => Parse("""{"script":"Hello.","voice":"an old commander"}""", recordedVoice: true));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("""{"voice":"an old commander"}""", null)]
    [InlineData("""{"script":" "}""", null)]
    [InlineData("""{"script":["Hello."]}""", null)]
    [InlineData("""{"script":"Hello.","seed":-1}""", null)]
    [InlineData("""{"script":"Hello.","format":"aiff"}""", null)]
    [InlineData("""{"script":"Hello.","speed":2}""", null)]
    [InlineData("""{"script":"Hello.","voice":"old) Hello (young"}""", null)]
    [InlineData("""{"script":"Hello."}""", """{"script":"Hello."}""")]
    [InlineData("""{"script":"Hello."}""", """{"seed":7}""")]
    public void An_input_the_plugin_cant_read_fails_as_invalid_input(string? input, string? defaults)
    {
        Assert.Equal(Fields.Invalid("").Code, Assert.Throws<PluginException>(() => Parse(input, defaults)).Code);
    }

    [Fact]
    public void What_the_record_keeps_is_enough_to_ask_for_the_same_recording_again()
    {
        var seed = 99L;

        foreach (var request in new[] { new SpeechRequest("(sad) Hello.\n[pause 1s]\nYou.", "an old commander", null, Format("opus")), new SpeechRequest("Hello.", null, null, SoundFormats.Wav) })
            Assert.Equal(request with { Seed = seed }, SpeechRequest.Parse(request.Parameters(seed), null));
    }
}

public sealed class DeliveryTests
{
    [Fact]
    public void A_shout_is_louder_than_a_line_with_no_word_for_it_and_a_whisper_quieter()
    {
        var spoken = Delivery.LoudnessOf(null);

        foreach (var loud in new[] { "shouting, furious", "Screams in pain", "loudly" }) Assert.True(Delivery.LoudnessOf(loud) > spoken, loud);
        foreach (var quiet in new[] { "whispering, afraid", "very quietly", "in a soft voice", "under her breath" }) Assert.True(Delivery.LoudnessOf(quiet) < spoken, quiet);
        foreach (var other in new[] { "slowly, tired", "thinking aloud", "a loud whisper" }) Assert.Equal(spoken, Delivery.LoudnessOf(other));
    }
}

public sealed class RecordingTests
{
    /// <summary>How far a time in a recording may be from the one meant, in seconds: the sound is looked for in steps.</summary>
    private const double Close = 0.02;

    private static RecordedLine Line(double seconds = 1, double amplitude = 0.1, double loudness = Delivery.Spoken, double? pause = null) => new(Take.Read(Speech.Wav(seconds, amplitude)), loudness, pause);

    private static double Loudness(byte[] wav) => Recording.LoudnessOf(Take.Read(wav).Samples, Speech.SampleRate)!.Value;

    [Fact]
    public void A_take_knows_where_its_sound_is_among_the_silence_around_it()
    {
        var take = Take.Read(Speech.Wav(1.5));

        Assert.False(take.Silent);
        Assert.Equal(Speech.SilenceBefore, (double)take.Start / take.SampleRate, Close);
        Assert.Equal(1.5, take.SoundSeconds, Close);
        Assert.True(Take.Read(Speech.Silence(1)).Silent);
    }

    [Fact]
    public void What_isnt_speech_in_one_channel_isnt_a_take()
    {
        Assert.Throws<InvalidDataException>(() => Take.Read(Encoding.UTF8.GetBytes("not a sound")));
        Assert.Throws<InvalidDataException>(() => Take.Read(Speech.Wav(1, channels: 2)));
    }

    [Fact]
    public void A_pause_is_as_long_as_asked_from_one_sound_to_the_next_and_a_natural_gap_where_none_is()
    {
        var sounds = Speech.Sounds(Recording.Join([Line(pause: 0.5), Line(2, pause: 1.5), Line()], end: 0));

        Assert.Equal(3, sounds.Count);
        Assert.Equal(0.5, sounds[0].From, Close);
        Assert.Equal(1.5, sounds[1].From - sounds[0].To, Close);
        Assert.Equal(Recording.Gap, sounds[2].From - sounds[1].To, Close);
        Assert.Equal(2, sounds[1].To - sounds[1].From, Close);
    }

    [Fact]
    public void A_recording_begins_with_its_first_sound_and_ends_with_the_pause_asked_for()
    {
        static double After(double end)
        {
            var wav = Recording.Join([Line()], end);
            return Wav.Read(wav).Seconds - Speech.Sounds(wav)[^1].To;
        }

        Assert.InRange(Speech.Sounds(Recording.Join([Line()], 0))[0].From, 0, 0.05);
        Assert.Equal(2, After(2), Close);
        Assert.InRange(After(0), 0, Speech.SilenceAfter);
    }

    [Fact]
    public void Each_line_is_brought_to_its_own_loudness_however_loud_the_model_made_it()
    {
        foreach (var (amplitude, loudness) in new[] { (0.02, Delivery.Spoken), (0.4, Delivery.Spoken), (0.02, Delivery.Shouted), (0.4, Delivery.Whispered) })
            Assert.Equal(loudness, Loudness(Recording.Join([Line(2, amplitude, loudness)], 0)), 0.5);
    }

    [Fact]
    public void A_line_made_louder_than_can_be_is_rounded_off_below_the_loudest_there_is()
    {
        var peak = Speech.Sounds(Recording.Join([Line(loudness: 6)], 0)).Single().Peak;

        Assert.InRange(peak, 0.9, 1);
    }

    [Fact]
    public void A_word_too_short_to_measure_is_still_levelled()
    {
        var (quiet, loud) = (Line(0.1, 0.02), Line(0.1, 0.4));

        Assert.Equal(Speech.Sounds(Recording.Join([quiet], 0)).Single().Peak, Speech.Sounds(Recording.Join([loud], 0)).Single().Peak, 0.01);
    }
}

public sealed class LlamaServerTests
{
    private static readonly Gpu Nvidia = new("an NVIDIA GPU", ["cuda", "vulkan"], 16, 15, Vulkan: 1, Uuid: "GPU-1");

    [Fact]
    public void The_devices_are_read_from_the_servers_list_and_none_from_an_empty_one()
    {
        Assert.Equal([new EngineDevice("CUDA0", "NVIDIA GeForce RTX 5060 Ti")], LlamaServer.Devices(["load_backend: loaded CUDA backend", "Available devices:", "  CUDA0: NVIDIA GeForce RTX 5060 Ti (16310 MiB, 15000 MiB free)"]));
        Assert.Empty(LlamaServer.Devices(["Available devices:", "  (none)"]));
    }

    [Fact]
    public void A_server_told_its_GPU_keeps_all_of_the_model_there_and_one_without_isnt_told_any()
    {
        var folder = new DirectoryInfo("engine");
        var start = new LlamaServerStart(folder, new FileInfo("a-model"), new FileInfo("its-mmproj"), "CUDA0", Nvidia);

        static string After(IReadOnlyList<string> arguments, string name) => arguments[arguments.ToList().IndexOf(name) + 1];
        var told = LlamaServer.Arguments(start, 8080);

        Assert.Equal((start.Model.FullName, start.Projector.FullName, "8080", "CUDA0", "all"), (After(told, "--model"), After(told, "--mmproj"), After(told, "--port"), After(told, "--device"), After(told, "--gpu-layers")));
        Assert.DoesNotContain("--device", LlamaServer.Arguments(start with { Device = null, Gpu = null }, 8080));
    }

    [Fact]
    public void A_text_is_asked_for_with_its_direction_before_it_and_the_voice_where_there_is_one()
    {
        byte[] voice = [1, 2, 3];
        var directed = LlamaServer.Body("Hold the gate!", "shouting", voice, 7);
        var plain = LlamaServer.Body("Hold the gate!", null, null, 7);

        Assert.Equal(("(shouting)Hold the gate!", 7L), ((string?)directed["input"], (long?)directed["seed"]));
        Assert.Equal(voice, Convert.FromBase64String((string)directed["speaker_ref_b64"]!));
        Assert.Equal("Hold the gate!", (string?)plain["input"]);
        Assert.False(plain.ContainsKey("speaker_ref_b64"));
    }
}

public sealed class LlamaCppPluginTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-llama-plugin-");
    private readonly DirectoryInfo engine;
    private readonly List<FakeServer> servers = [];
    private Func<Ask, CancellationToken, Task<byte[]>> say = (_, _) => Task.FromResult(Speech.Wav(1));

    public LlamaCppPluginTests() => engine = folder.CreateSubdirectory("engine");

    public void Dispose() => folder.Delete(recursive: true);

    private sealed record Ask(string Text, string? Direction, byte[]? Voice, long Seed);

    private sealed class Context(DirectoryInfo work, CancellationToken cancellation) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => cancellation;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }

    private sealed class FakeServer(LlamaServerStart start, Func<Ask, CancellationToken, Task<byte[]>> say) : ISpeechServer
    {
        public LlamaServerStart Start { get; } = start;
        public List<Ask> Asks { get; } = [];
        public bool Running { get; private set; } = true;

        public Task<byte[]> SayAsync(string text, string? direction, byte[]? voice, long seed, CancellationToken cancellation)
        {
            Asks.Add(new Ask(text, direction, voice, seed));
            return say(Asks[^1], cancellation);
        }

        public void Dispose() => Running = false;
    }

    private LlamaCppPlugin Plugin() => new((start, _, _) =>
    {
        servers.Add(new FakeServer(start, (ask, cancellation) => say(ask, cancellation)));
        return Task.FromResult<ISpeechServer>(servers[^1]);
    }, engine);

    private FileInfo File(string name, byte[] bytes)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, name));
        System.IO.File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    private ModelFiles Model(JsonNode? defaults = null, IEnumerable<string>? roles = null) => new("my-speech-model", 1, [.. (roles ?? new LlamaCppPlugin().Roles.Select(role => role.Role)).Select(role =>
    {
        var bytes = Encoding.UTF8.GetBytes($"the weights of {role}");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new ModelFile(role, File(sha256, bytes), sha256);
    })], defaults, folder.CreateSubdirectory("workspace"));

    private async Task<(LlamaCppPlugin Plugin, ModelFiles Model)> LoadedAsync(JsonNode? defaults = null)
    {
        var (plugin, model) = (Plugin(), Model(defaults));
        await plugin.LoadAsync(model, CancellationToken.None);
        return (plugin, model);
    }

    private Context NewContext(CancellationToken cancellation = default) => new(folder.CreateSubdirectory("work-" + Guid.NewGuid().ToString("N")), cancellation);

    private static JsonObject Input(string script, string? voice = null, long? seed = null)
    {
        var input = new JsonObject { ["script"] = script };
        if (voice is not null) input["voice"] = voice;
        if (seed is not null) input["seed"] = seed;
        return input;
    }

    private static Job SpeechJob(ModelFiles model, JsonNode input, params IReadOnlyList<FileInfo> files) => OneTodo.Job("job-1", LlamaCppPlugin.Speech, input, files, model, 1, null);

    private static bool Matches(string pattern, string name) => Regex.IsMatch(name, "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.IgnoreCase);

    [Theory]
    [InlineData("VoxCPM2-BF16.gguf", LlamaCppPlugin.Model)]
    [InlineData("VoxCPM2-Q8_0.gguf", LlamaCppPlugin.Model)]
    [InlineData("mmproj-VoxCPM2-BF16.gguf", LlamaCppPlugin.Projector)]
    public void A_published_file_is_guessed_to_play_its_role(string published, string role)
    {
        Assert.Equal(role, Assert.Single(new LlamaCppPlugin().Roles, other => other.Patterns.Any(pattern => Matches(pattern, published))).Role);
    }

    [Fact]
    public void A_machine_with_a_GPU_runs_it_and_one_without_says_why()
    {
        var plugin = new LlamaCppPlugin();

        Assert.True(plugin.CanRunOn(new Machine([new Gpu("my GPU", ["vulkan"], 16, null)], 32, 16)));
        Assert.False(plugin.CanRunOn(new Machine([], 32, 16)));
        Assert.NotEqual("", plugin.WhyNotOn(new Machine([], 32, 16)));
    }

    [Fact]
    public void Each_archive_of_the_release_is_checked_by_its_hash_and_has_its_own_address()
    {
        var archives = LlamaCppPlugin.PinnedRelease.Builds.SelectMany(build => build.Archives).DistinctBy(archive => archive.Url).ToList();

        Assert.All(archives, archive => Assert.Matches("^[0-9a-f]{64}$", archive.Sha256));
        Assert.Equal(archives.Count, archives.Select(archive => archive.Sha256).Distinct().Count());
    }

    [Theory]
    [InlineData("13.1", "8.9", "cuda13")]
    [InlineData("12.8", "8.9", "cuda12")]
    [InlineData("13.0", "6.1", "cuda12")]
    [InlineData("11.8", "8.9", "vulkan")]
    public void An_NVIDIA_GPU_gets_the_newest_CUDA_build_its_driver_and_card_run_and_Vulkans_where_none_does(string cuda, string capability, string chosen)
    {
        var gpu = new Gpu("my GPU", ["cuda", "vulkan"], 16, null, Version.Parse(cuda), Version.Parse(capability));

        foreach (var system in LlamaCppPlugin.PinnedRelease.Builds.Select(build => build.Platform).Distinct())
            Assert.Equal(chosen, EngineChooser.Choose(LlamaCppPlugin.PinnedRelease, system, [gpu]).Build?.Name);
    }

    [Fact]
    public async Task A_model_without_one_of_its_files_doesnt_load_and_the_server_reads_both_where_they_are()
    {
        foreach (var role in new[] { LlamaCppPlugin.Model, LlamaCppPlugin.Projector }) await Assert.ThrowsAsync<PluginException>(() => Plugin().LoadAsync(Model(roles: [role]), CancellationToken.None));
        var (plugin, model) = await LoadedAsync();

        await plugin.RunAsync(SpeechJob(model, Input("Hello.")), NewContext()).OnlyAsync();

        var start = Assert.Single(servers).Start;
        Assert.Same(engine, start.Engine);
        Assert.Equal(model.Files.Select(file => file.Path.FullName), [start.Model.FullName, start.Projector.FullName]);
        plugin.Unload();
        Assert.False(servers[0].Running);
    }

    [Fact]
    public async Task A_voice_described_is_made_first_and_every_line_is_said_in_it_as_directed()
    {
        var (plugin, model) = await LoadedAsync();
        var voice = Speech.Wav(3);
        say = (ask, _) => Task.FromResult(ask.Voice is null ? voice : Speech.Wav(1));
        var context = NewContext();

        var result = await plugin.RunAsync(SpeechJob(model, Input("(shouting) Hold!\nWait.", "an old commander", 7)), context).OnlyAsync();

        var asks = Assert.Single(servers).Asks;
        Assert.Equal((null, "an old commander", 7L), (asks[0].Voice, asks[0].Direction, asks[0].Seed));
        Assert.Equal([("Hold!", "shouting"), ("Wait.", null)], asks.Skip(1).Select(ask => (ask.Text, ask.Direction)));
        Assert.All(asks.Skip(1), ask => Assert.Equal(voice, ask.Voice));
        Assert.Equal(2, result.Files.Count);
        Assert.Equal(voice, System.IO.File.ReadAllBytes(result.Files[1].FullName));
        Assert.Equal([(1, 2), (2, 2)], context.Reported.Where(progress => progress.Step is not null).Select(progress => (progress.Step!.Value, progress.Steps!.Value)));
    }

    [Fact]
    public async Task A_voice_brought_as_a_recording_is_spoken_with_and_isnt_handed_back()
    {
        var (plugin, model) = await LoadedAsync(new JsonObject { ["voice"] = "a calm narrator" });
        var voice = Speech.Wav(5);

        var result = await plugin.RunAsync(SpeechJob(model, Input("Hello."), File("a-voice", voice)), NewContext()).OnlyAsync();

        Assert.Equal(voice, Assert.Single(Assert.Single(servers).Asks).Voice);
        Assert.Single(result.Files);
    }

    [Fact]
    public async Task The_recording_is_the_loot_in_the_format_asked_for_with_how_long_it_is_and_its_seed()
    {
        var (plugin, model) = await LoadedAsync(new JsonObject { ["format"] = "flac" });

        var result = await plugin.RunAsync(SpeechJob(model, Input("One.\n[pause 2s]\nTwo.")), NewContext()).OnlyAsync();

        Assert.Equal(".flac", result.Files[0].Extension);
        Assert.InRange(result.Output!["seconds"]!.GetValue<double>(), 4, 4.4);
        Assert.Equal(1, result.Output["channels"]!.GetValue<int>());
        Assert.False(result.Output.AsObject().ContainsKey("suspectLines"));
        Assert.Equal(result.Seed, result.Parameters!["seed"]!.GetValue<long>());
        Assert.Equal(result.Seed, servers[0].Asks[0].Seed);
    }

    [Fact]
    public async Task A_shout_is_louder_in_the_recording_than_a_whisper_the_model_made_louder()
    {
        var (plugin, model) = await LoadedAsync();
        say = (ask, _) => Task.FromResult(Speech.Wav(1, ask.Direction == "whispering" ? 0.3 : 0.1));

        var result = await plugin.RunAsync(SpeechJob(model, Input("(shouting) Hold!\n(whispering) Hold.")), NewContext()).OnlyAsync();

        var sounds = Speech.Sounds(System.IO.File.ReadAllBytes(result.Files[0].FullName));
        Assert.True(sounds[0].Peak > 2 * sounds[1].Peak);
    }

    [Fact]
    public async Task A_line_silent_or_far_too_long_is_tried_again_with_another_seed_and_each_line_has_seeds_of_its_own()
    {
        var (plugin, model) = await LoadedAsync();
        var tries = 0;
        say = (ask, _) => Task.FromResult(ask.Text != "No." ? Speech.Wav(1) : tries++ switch { 0 => Speech.Silence(1), 1 => Speech.Wav(20), _ => Speech.Wav(1) });

        var result = await plugin.RunAsync(SpeechJob(model, Input("No.\nYes.\nYes.")), NewContext()).OnlyAsync();

        var asks = servers[0].Asks.Skip(1).ToList();
        Assert.Equal(["No.", "No.", "No.", "Yes.", "Yes."], asks.Select(ask => ask.Text));
        Assert.Equal(asks.Count, asks.Select(ask => ask.Seed).Distinct().Count());
        Assert.InRange(result.Output!["seconds"]!.GetValue<double>(), 3, 5);
        Assert.False(result.Output.AsObject().ContainsKey("suspectLines"));
    }

    [Fact]
    public async Task A_line_too_long_at_every_try_is_the_shortest_of_them_and_named_for_someone_to_hear()
    {
        var (plugin, model) = await LoadedAsync();
        var tries = 0;
        say = (ask, _) => Task.FromResult(ask.Text != "No." ? Speech.Wav(1) : Speech.Wav(tries++ == 1 ? 8 : 12));

        var result = await plugin.RunAsync(SpeechJob(model, Input("Yes.\n\nNo.")), NewContext()).OnlyAsync();

        Assert.Equal(LlamaCppPlugin.MostTries, tries);
        Assert.InRange(result.Output!["seconds"]!.GetValue<double>(), 9, 10);
        Assert.Equal([3], result.Output["suspectLines"]!.AsArray().Select(line => line!.GetValue<int>()));
    }

    [Fact]
    public async Task A_model_that_says_nothing_or_gives_no_sound_fails_the_todo()
    {
        var (plugin, model) = await LoadedAsync();

        foreach (var nothing in new[] { Speech.Silence(1), Encoding.UTF8.GetBytes("not a sound") })
        {
            say = (_, _) => Task.FromResult(nothing);
            Assert.NotEqual(Fields.Invalid("").Code, (await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(SpeechJob(model, Input("Hello.")), NewContext()).OnlyAsync())).Code);
        }
    }

    [Fact]
    public async Task A_stopped_job_ends_the_server_which_the_next_job_starts_again()
    {
        var (plugin, model) = await LoadedAsync();
        using var stop = new CancellationTokenSource();
        say = async (_, cancellation) =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellation);
            return [];
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.RunAsync(SpeechJob(model, Input("Hello.")), NewContext(stop.Token)).OnlyAsync());
        say = (_, _) => Task.FromResult(Speech.Wav(1));
        await plugin.RunAsync(SpeechJob(model, Input("Hello.")), NewContext()).OnlyAsync();

        Assert.Equal([false, true], servers.Select(server => server.Running));
    }

    [Fact]
    public async Task A_bad_script_a_file_that_is_no_voice_or_no_model_is_refused_before_a_server_starts()
    {
        var (plugin, model) = await LoadedAsync();
        var (voice, picture) = (File("a-voice", Speech.Wav(5)), File("a-picture", [0x89, .. "PNG, and more of it"u8]));

        foreach (var job in new[] { SpeechJob(model, Input("Hello [laughs].")), SpeechJob(model, Input("Hello."), picture), SpeechJob(model, Input("Hello."), voice, voice) })
            Assert.Equal(Fields.Invalid("").Code, (await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(job, NewContext()).OnlyAsync())).Code);
        await Assert.ThrowsAsync<PluginException>(() => Plugin().RunAsync(SpeechJob(model, Input("Hello.")), NewContext()).OnlyAsync());
        Assert.Empty(servers);
    }
}
