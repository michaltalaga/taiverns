using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Testing;

namespace Taiverns.Worker.Tests;

public sealed class PluginTests
{
    [Fact]
    public void A_plugins_name_comes_from_its_class()
    {
        Assert.Equal("test", PluginNames.Of(new TestPlugin()));
        Assert.Equal("stable-diffusion-cpp", PluginNames.Of(new StableDiffusionCppPlugin()));
    }

    [Fact]
    public async Task The_test_plugin_echoes_its_input_and_reports_each_step()
    {
        var work = Directory.CreateTempSubdirectory("taiverns-test-plugin-");
        var context = new RecordingContext(work);
        var input = new JsonObject { ["text"] = "turn it into a watercolour", ["steps"] = 2, ["seed"] = 7 };

        var result = await new TestPlugin().RunAsync(new Job("job-1", TestPlugin.Kind, input, [], null, 1, null), context);

        Assert.Equal("turn it into a watercolour", result.Output!["input"]!["text"]!.GetValue<string>());
        Assert.Equal(7, result.Seed);
        Assert.Equal([new Progress("echo", 1, 2, "step 1 of 2"), new Progress("echo", 2, 2, "step 2 of 2")], context.Reported);
        work.Delete(recursive: true);
    }

    [Fact]
    public async Task The_test_plugin_fails_as_asked()
    {
        var context = new RecordingContext(Directory.CreateTempSubdirectory("taiverns-test-plugin-"));
        var input = new JsonObject { ["steps"] = 0, ["fail"] = new JsonObject { ["message"] = "the prompt is empty", ["code"] = "emptyPrompt", ["retryable"] = true } };

        var failure = await Assert.ThrowsAsync<PluginException>(() => new TestPlugin().RunAsync(new Job("job-2", TestPlugin.Kind, input, [], null, 1, null), context));

        Assert.Equal(("the prompt is empty", "emptyPrompt", true), (failure.Message, failure.Code, failure.Retryable));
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
        var probe = new FixedMachineProbe(new Machine([new Gpu("a GPU", ["cuda"], 8, 6.5)], 32, 20));

        Assert.Equal(20d, probe.Free().RamGb);
        Assert.Equal([6.5], probe.Free().VramGb);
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
        public IReadOnlyList<string> Kinds => [];
        public bool CanRunOn(Machine machine) => false;
        public Task LoadAsync(ModelFiles model, CancellationToken cancellation) => Task.CompletedTask;
        public Task<JobResult> RunAsync(Job job, IJobContext context) => throw new NotSupportedException();
        public void Unload() { }
    }
}
