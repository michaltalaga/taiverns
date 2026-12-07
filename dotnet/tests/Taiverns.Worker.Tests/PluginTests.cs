using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Testing;

namespace Taiverns.Worker.Tests;

public sealed class PluginTests
{
    [Fact]
    public void A_plugins_name_is_its_class_name_in_lowercase_words_without_the_word_plugin()
    {
        foreach (IPlugin plugin in new IPlugin[] { new TestPlugin(), new StableDiffusionCppPlugin() })
        {
            var name = PluginNames.Of(plugin);

            Assert.Equal(name.ToLowerInvariant(), name);
            Assert.Equal(plugin.GetType().Name, string.Concat(name.Split('-').Select(word => char.ToUpperInvariant(word[0]) + word[1..])) + "Plugin");
        }
    }

    [Fact]
    public void Plugins_of_different_classes_have_different_names()
    {
        Assert.NotEqual(PluginNames.Of(new TestPlugin()), PluginNames.Of(new StableDiffusionCppPlugin()));
    }

    [Fact]
    public async Task The_test_plugin_echoes_its_input_and_reports_each_step()
    {
        var work = Directory.CreateTempSubdirectory("taiverns-test-plugin-");
        var context = new RecordingContext(work);
        var (text, steps, seed) = ("turn it into a watercolour", 2, 7L);
        var input = new JsonObject { ["text"] = text, ["steps"] = steps, ["seed"] = seed };

        var result = await new TestPlugin().RunAsync(new Job("job-1", TestPlugin.Kind, input, [], null, 1, null), context);

        Assert.Equal(text, result.Output!["input"]!["text"]!.GetValue<string>());
        Assert.Equal(seed, result.Seed);
        Assert.Equal(Enumerable.Range(1, steps).Select(step => ((int?)step, (int?)steps)), context.Reported.Select(progress => (progress.Step, progress.Steps)));
        work.Delete(recursive: true);
    }

    [Fact]
    public async Task The_test_plugin_fails_as_asked()
    {
        var context = new RecordingContext(Directory.CreateTempSubdirectory("taiverns-test-plugin-"));
        var (message, code, retryable) = ("the prompt is empty", "emptyPrompt", true);
        var input = new JsonObject { ["steps"] = 0, ["fail"] = new JsonObject { ["message"] = message, ["code"] = code, ["retryable"] = retryable } };

        var failure = await Assert.ThrowsAsync<PluginException>(() => new TestPlugin().RunAsync(new Job("job-2", TestPlugin.Kind, input, [], null, 1, null), context));

        Assert.Equal((message, code, retryable), (failure.Message, failure.Code, failure.Retryable));
    }

    [Fact]
    public void A_worker_serves_at_least_one_pool()
    {
        var options = new WorkerOptions(new Uri("http://localhost:8787"), "a key", [], new DirectoryInfo(Path.GetTempPath()));

        Assert.Throws<ArgumentException>(() => new TaivernsWorker(options, [new TestPlugin()]));
    }

    [Fact]
    public void A_fixed_machine_reports_its_own_free_memory()
    {
        var (ramFree, vramFree) = (20d, 6.5);
        var probe = new FixedMachineProbe(new Machine([new Gpu("a GPU", ["cuda"], 8, vramFree)], 32, ramFree));

        Assert.Equal(ramFree, probe.Free().RamGb);
        Assert.Equal([vramFree], probe.Free().VramGb);
    }

    private sealed class RecordingContext(DirectoryInfo work) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => CancellationToken.None;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }

    private sealed class StableDiffusionCppPlugin : IPlugin
    {
        public string Version => "0.0.0";
        public IReadOnlyList<string> Kinds => [];
        public IReadOnlyList<FileRole> Roles => [];
        public bool CanRunOn(Machine machine) => false;
        public Task LoadAsync(ModelFiles model, CancellationToken cancellation) => Task.CompletedTask;
        public Task<JobResult> RunAsync(Job job, IJobContext context) => throw new NotSupportedException();
        public void Unload() { }
    }
}
