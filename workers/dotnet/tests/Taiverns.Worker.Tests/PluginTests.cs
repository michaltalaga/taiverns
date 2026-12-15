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

        var result = await new TestPlugin().RunAsync(OneTodo.Job("job-1", TestPlugin.Kind, input, [], null, 1, null), context).OnlyAsync();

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

        var failure = await Assert.ThrowsAsync<PluginException>(() => new TestPlugin().RunAsync(OneTodo.Job("job-2", TestPlugin.Kind, input, [], null, 1, null), context).OnlyAsync());

        Assert.Equal((message, code, retryable), (failure.Message, failure.Code, failure.Retryable));
    }

    [Fact]
    public async Task Each_todo_runs_in_turn_in_a_folder_of_its_own_and_its_reports_say_which_it_is()
    {
        var work = Directory.CreateTempSubdirectory("taiverns-todos-");
        var context = new RecordingContext(work);
        var todos = Enumerable.Range(1, 3).Select(number => new Todo(number, new JsonObject { ["text"] = $"todo {number}", ["steps"] = 1 }, [])).ToList();
        var folders = new List<DirectoryInfo>();

        var result = await new Job("job-1", TestPlugin.Kind, todos, null, 1, null).RunEachAsync(context, (todo, own) =>
        {
            folders.Add(own.WorkDirectory);
            own.Report(new Progress("echo", 1, 1));
            return Task.FromResult(new TodoResult(todo.Input, []));
        });

        Assert.Equal(todos.Select(todo => todo.Input), result.Todos.Select(todo => todo.Output));
        Assert.Equal(todos.Count, folders.Select(folder => folder.FullName).Distinct().Count());
        Assert.All(folders, folder => Assert.Equal(work.FullName, folder.Parent!.FullName));
        Assert.Equal(todos.Select(todo => ((int?)todo.Number, (int?)todos.Count)), context.Reported.Select(progress => (progress.Todo, progress.Todos)));
        work.Delete(recursive: true);
    }

    [Fact]
    public async Task A_todo_that_fails_for_good_gets_its_error_and_the_next_goes_on_and_one_another_attempt_may_get_past_fails_the_attempt()
    {
        var work = Directory.CreateTempSubdirectory("taiverns-todos-");
        var todos = Enumerable.Range(1, 3).Select(number => new Todo(number, null, [])).ToList();
        var final = new PluginException("the prompt is empty", "emptyPrompt");
        var retryable = new PluginException("out of memory", "outOfMemory", retryable: true);
        var job = new Job("job-1", TestPlugin.Kind, todos, null, 1, null);

        var result = await job.RunEachAsync(new RecordingContext(work), (todo, _) => todo.Number == 2 ? throw final : Task.FromResult(new TodoResult(null, [])));
        var ran = new List<int>();
        var thrown = await Assert.ThrowsAsync<PluginException>(() => job.RunEachAsync(new RecordingContext(work), (todo, _) =>
        {
            ran.Add(todo.Number);
            return todo.Number == 2 ? throw retryable : Task.FromResult(new TodoResult(null, []));
        }));

        Assert.Equal([null, final, null], result.Todos.Select(todo => todo.Error));
        Assert.Same(retryable, thrown);
        Assert.Equal([1, 2], ran);
        work.Delete(recursive: true);
    }

    [Fact]
    public async Task Each_todos_end_is_told_to_the_jobs_context_as_it_ends_a_failure_too()
    {
        var work = Directory.CreateTempSubdirectory("taiverns-todos-");
        var context = new RecordingContext(work);
        var todos = Enumerable.Range(1, 3).Select(number => new Todo(number, null, [])).ToList();
        var final = new PluginException("the prompt is empty", "emptyPrompt");
        var endedBefore = new List<int>();

        var result = await new Job("job-1", TestPlugin.Kind, todos, null, 1, null).RunEachAsync(context, (todo, _) =>
        {
            endedBefore.Add(context.EndedTodos.Count);
            return todo.Number == 2 ? throw final : Task.FromResult(new TodoResult(null, [], Seed: todo.Number));
        });

        Assert.Equal(todos, context.EndedTodos.Select(ended => ended.Todo));
        Assert.Equal(result.Todos, context.EndedTodos.Select(ended => ended.Result));
        Assert.Equal([0, 1, 2], endedBefore);
        work.Delete(recursive: true);
    }

    [Fact]
    public async Task The_test_plugin_runs_each_todo_and_fails_one_alone_when_asked()
    {
        var work = Directory.CreateTempSubdirectory("taiverns-test-plugin-");
        var plugin = new TestPlugin();
        var fail = new JsonObject { ["message"] = "the prompt is empty", ["code"] = "emptyPrompt" };
        List<Todo> todos = [new(1, new JsonObject { ["text"] = "first", ["steps"] = 1 }, []), new(2, new JsonObject { ["steps"] = 1, ["fail"] = fail }, []), new(3, new JsonObject { ["text"] = "third", ["steps"] = 1 }, [])];

        var result = await plugin.RunAsync(new Job("job-1", TestPlugin.Kind, todos, null, 1, null), new RecordingContext(work));

        Assert.Equal(["first", null, "third"], result.Todos.Select(todo => todo.Output?["input"]?["text"]?.GetValue<string>()));
        Assert.Equal(fail["code"]!.GetValue<string>(), result.Todos[1].Error?.Code);
        Assert.Equal(todos.Select(todo => ("job-1", todo.Number)), plugin.Ran);
        work.Delete(recursive: true);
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
        public List<(Todo Todo, TodoResult Result)> EndedTodos { get; } = [];
        public void Report(Progress progress) => Reported.Add(progress);
        public void Ended(Todo todo, TodoResult result) => EndedTodos.Add((todo, result));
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
