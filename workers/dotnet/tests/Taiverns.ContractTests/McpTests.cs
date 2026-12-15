using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;
using Taiverns.Worker.Mcp;

namespace Taiverns.ContractTests;

/// <summary>taiverns mcp's tools, end to end: an agent's calls, through Taiverns.Client, to the real server and a worker with the test plugin.</summary>
[Collection(nameof(Server))]
public sealed class McpTests(Server server) : IAsyncLifetime
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(90));
    private readonly List<Func<ValueTask>> cleanUps = [];
    private readonly DirectoryInfo loot = Directory.CreateTempSubdirectory("taiverns-mcp-loot-");
    private CancellationToken Cancellation => timeout.Token;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var cleanUp in Enumerable.Reverse(cleanUps)) await cleanUp();
        timeout.Dispose();
    }

    /// <summary>A user's pool, a worker of it with the test plugin unless <paramref name="worker"/> says not, and an MCP session over a client of it.</summary>
    private async Task<McpSession> NewPoolAsync(string name, bool? store = null, bool worker = true) => SessionOf(await NewToolsAsync(name, store, worker));

    /// <summary>An agent's MCP session of taiverns mcp's tools.</summary>
    private McpSession SessionOf(JobTools tools)
    {
        var session = new McpSession(new McpServer("taiverns", TaivernsWorker.Version, tools.Instructions, tools.Tools));
        cleanUps.Add(session.DisposeAsync);
        return session;
    }

    /// <summary>A user's pool, a worker of it with the test plugin unless <paramref name="worker"/> says not, and taiverns mcp's tools over a client of it.</summary>
    private async Task<JobTools> NewToolsAsync(string name, bool? store = null, bool worker = true, McpRun run = McpRun.Session)
    {
        var user = await server.NewUserAsync($"{name}'s owner");
        var pool = await user.OpenPoolAsync(name, store);
        if (worker)
        {
            var running = await user.StartWorkerAsync(pool);
            cleanUps.Add(running.DisposeAsync);
        }
        var client = await user.NewClientAsync(pool);
        cleanUps.Add(() => { client.Dispose(); return ValueTask.CompletedTask; });
        var tools = new JobTools(client, [new TestPlugin()], loot, new HuggingFace(server.Http), run);
        cleanUps.Add(tools.DisposeAsync);
        return tools;
    }

    /// <summary>
    /// One taiverns mcp call from the command line, as its own process makes it: a client and the tools of its own, gone
    /// once the call ends. Its answer, parsed, where it printed one; its exit code; and what it wrote to the error output.
    /// </summary>
    private async Task<(JsonNode? Answer, int Code, string Error)> CallOnceAsync(User user, string pool, string tool, JsonObject arguments)
    {
        using var client = await user.NewClientAsync(pool);
        await using var tools = new JobTools(client, [new TestPlugin()], loot, new HuggingFace(server.Http), McpRun.Call);
        using StringWriter output = new(), error = new();
        var code = await McpCommandLine.CallAsync(tools.Tools, tool, arguments.ToJsonString(), output, error, Cancellation);
        return (output.ToString() is { Length: > 0 } printed ? JsonNode.Parse(printed) : null, code, error.ToString());
    }

    private async Task<(FileInfo File, byte[] Bytes)> TempFileAsync(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var file = new FileInfo(Path.GetTempFileName());
        await File.WriteAllBytesAsync(file.FullName, bytes, Cancellation);
        return (file, bytes);
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public async Task A_job_run_through_the_MCP_comes_back_with_its_output_and_its_loot_saved_into_the_folder()
    {
        var session = await NewPoolAsync("an agent's job");
        var (picture, bytes) = await TempFileAsync("an input picture, in bytes");

        var (answer, isError) = await session.CallJsonAsync("run_job", new JsonObject
        {
            ["kind"] = TestPlugin.Kind,
            ["input"] = new JsonObject { ["text"] = "a tavern", ["picture"] = picture.FullName },
            ["files"] = new JsonArray(picture.FullName),
            ["waitSeconds"] = 60,
        }, Cancellation);

        Assert.False(isError, answer.ToJsonString());
        Assert.Equal("succeeded", answer["state"]!.GetValue<string>());
        var result = answer["results"]![0]!;
        var echoed = result["output"]!["input"]!;
        Assert.Equal("a tavern", echoed["text"]!.GetValue<string>());
        // The input named the file by its path, and the worker got its sha256 there.
        Assert.Equal(Sha256(bytes), echoed["picture"]!.GetValue<string>());
        var saved = new FileInfo(result["files"]![0]!["path"]!.GetValue<string>());
        Assert.StartsWith(loot.FullName, saved.FullName);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(saved.FullName, Cancellation));
    }

    [Fact]
    public async Task A_job_left_running_when_the_wait_is_over_goes_on_and_get_job_collects_its_loot()
    {
        var session = await NewPoolAsync("a job waited for twice");
        var (picture, bytes) = await TempFileAsync("a picture for a slow job");

        var (left, leftIsError) = await session.CallJsonAsync("run_job", new JsonObject
        {
            ["kind"] = TestPlugin.Kind,
            ["input"] = new JsonObject { ["steps"] = 4, ["stepMs"] = 400 },
            ["files"] = new JsonArray(picture.FullName),
            ["waitSeconds"] = 0,
        }, Cancellation);
        var (collected, collectedIsError) = await session.CallJsonAsync("get_job", new JsonObject { ["id"] = left["id"]!.DeepClone(), ["waitSeconds"] = 60 }, Cancellation);

        Assert.False(leftIsError, left.ToJsonString());
        Assert.NotEqual("succeeded", left["state"]!.GetValue<string>());
        Assert.Null(left["results"]);
        Assert.False(collectedIsError, collected.ToJsonString());
        Assert.Equal("succeeded", collected["state"]!.GetValue<string>());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(collected["results"]![0]!["files"]![0]!["path"]!.GetValue<string>(), Cancellation));
    }

    [Fact]
    public async Task A_job_left_running_has_its_loot_saved_once_it_ends_with_no_call_waiting_for_it()
    {
        var session = await NewPoolAsync("a job no call waits for");
        var (picture, bytes) = await TempFileAsync("a picture no call waits for");

        var (left, isError) = await session.CallJsonAsync("run_job", new JsonObject
        {
            ["kind"] = TestPlugin.Kind,
            ["input"] = new JsonObject { ["steps"] = 4, ["stepMs"] = 300 },
            ["files"] = new JsonArray(picture.FullName),
            ["waitSeconds"] = 0,
        }, Cancellation);
        var place = new DirectoryInfo(Path.Combine(loot.FullName, left["id"]!.GetValue<string>()));
        FileInfo? saved = null;
        while (saved is null)
        {
            await Task.Delay(200, Cancellation);
            place.Refresh();
            saved = place.Exists ? place.EnumerateFiles("todo-1.*").FirstOrDefault(file => file.Extension != ".download") : null;
        }

        Assert.False(isError, left.ToJsonString());
        Assert.NotEqual("succeeded", left["state"]!.GetValue<string>());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(saved.FullName, Cancellation));
    }

    [Fact]
    public async Task A_job_posted_by_one_command_needs_nothing_of_it_and_a_later_command_saves_its_loot_from_the_store()
    {
        var user = await server.NewUserAsync("an agent with a shell's owner");
        var pool = await user.OpenPoolAsync("an agent with a shell", store: true);
        var (first, firstBytes) = await TempFileAsync("a first picture posted from a shell");
        var (second, secondBytes) = await TempFileAsync("a second picture posted from a shell");

        // No peon serves the tAIvern yet: the job waits, and the command that posted it ends.
        var (posted, postedCode, _) = await CallOnceAsync(user, pool, "run_job", new JsonObject
        {
            ["kind"] = TestPlugin.Kind,
            ["todos"] = new JsonArray(
                new JsonObject { ["input"] = new JsonObject { ["text"] = "first", ["picture"] = first.FullName }, ["files"] = new JsonArray(first.FullName) },
                new JsonObject { ["input"] = new JsonObject { ["text"] = "second" }, ["files"] = new JsonArray(second.FullName) }),
            ["waitSeconds"] = 0,
        });
        var running = await user.StartWorkerAsync(pool);
        cleanUps.Add(running.DisposeAsync);
        var (collected, collectedCode, _) = await CallOnceAsync(user, pool, "get_job", new JsonObject { ["id"] = posted!["id"]!.DeepClone(), ["waitSeconds"] = 60 });

        Assert.Equal(0, postedCode);
        Assert.Equal("queued", posted["state"]!.GetValue<string>());
        Assert.Equal(0, collectedCode);
        Assert.Equal("succeeded", collected!["state"]!.GetValue<string>());
        var results = collected["results"]!.AsArray();
        Assert.Equal(["first", "second"], results.Select(todo => todo!["output"]!["input"]!["text"]!.GetValue<string>()));
        // The input named the first file by its path, and the peon got its sha256 there.
        Assert.Equal(Sha256(firstBytes), results[0]!["output"]!["input"]!["picture"]!.GetValue<string>());
        Assert.Equal([firstBytes, secondBytes], await Task.WhenAll(results.Select(todo => File.ReadAllBytesAsync(todo!["files"]![0]!["path"]!.GetValue<string>(), Cancellation))));
        using var reader = await user.NewClientAsync(pool);
        var job = await reader.GetAsync(posted["id"]!.GetValue<string>(), Cancellation);
        Assert.Equal(new TransferRecord(TransferPath.Store, TransferPath.Store), Assert.Single(job.Attempts).Record!.Transfer);
    }

    [Fact]
    public async Task A_command_posts_nothing_to_a_tAIvern_with_no_store_and_says_why()
    {
        var user = await server.NewUserAsync("a shell with no store's owner");
        var pool = await user.OpenPoolAsync("a shell with no store", store: false);
        var (picture, _) = await TempFileAsync("a picture with no store to go to");

        var (answer, code, error) = await CallOnceAsync(user, pool, "run_job", new JsonObject { ["kind"] = TestPlugin.Kind, ["input"] = new JsonObject { ["text"] = "nowhere" }, ["files"] = new JsonArray(picture.FullName) });
        var (jobs, _, _) = await CallOnceAsync(user, pool, "list_jobs", new JsonObject { ["states"] = new JsonArray("queued", "leased", "running", "succeeded", "failed", "cancelled") });

        Assert.Equal(1, code);
        Assert.Null(answer);
        Assert.NotEqual("", error.Trim());
        Assert.Empty(jobs!["jobs"]!.AsArray());
    }

    [Fact]
    public async Task An_agents_session_runs_a_job_through_taiverns_mcp_served_over_HTTP()
    {
        const string token = "the token";
        var tools = await NewToolsAsync("an agent over HTTP", run: McpRun.Server);
        await using var served = await McpHttpServer.StartAsync(new McpServer("taiverns", TaivernsWorker.Version, tools.Instructions, tools.Tools), 0, token, Cancellation);
        using var agent = new McpHttpClient(served.Url, token);
        var (picture, bytes) = await TempFileAsync("a picture sent over HTTP");
        await agent.InitializeAsync(Cancellation);

        var (text, isError, progress) = await agent.CallAsync("run_job", new JsonObject
        {
            ["kind"] = TestPlugin.Kind,
            ["input"] = new JsonObject { ["text"] = "a tavern", ["picture"] = picture.FullName, ["steps"] = 3, ["stepMs"] = 200 },
            ["files"] = new JsonArray(picture.FullName),
            ["waitSeconds"] = 60,
        }, Cancellation, progressToken: "mine");

        var answer = JsonNode.Parse(text)!;
        Assert.False(isError, text);
        Assert.Equal("succeeded", answer["state"]!.GetValue<string>());
        Assert.Equal(Sha256(bytes), answer["results"]![0]!["output"]!["input"]!["picture"]!.GetValue<string>());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(answer["results"]![0]!["files"]![0]!["path"]!.GetValue<string>(), Cancellation));
        Assert.Contains(progress, message => message["params"]!["message"]!.GetValue<string>().Contains(TestPlugin.DefaultStage));
    }

    [Fact]
    public async Task The_jobs_progress_reaches_an_agent_that_asked_for_it()
    {
        var session = await NewPoolAsync("a job told of");

        var (_, isError, progress) = await session.CallAsync("run_job", new JsonObject
        {
            ["kind"] = TestPlugin.Kind,
            ["input"] = new JsonObject { ["steps"] = 3, ["stepMs"] = 200 },
            ["waitSeconds"] = 60,
        }, Cancellation, progressToken: 7);

        Assert.False(isError);
        Assert.Contains(progress, message => message["params"]!["message"]!.GetValue<string>().Contains(TestPlugin.DefaultStage));
        Assert.All(progress, message => Assert.Equal(7, message["params"]!["progressToken"]!.GetValue<int>()));
    }

    [Fact]
    public async Task A_model_added_through_the_MCP_goes_on_the_shelf_and_a_job_runs_with_it()
    {
        var session = await NewPoolAsync("an agent's model", store: true);
        var (weights, _) = await TempFileAsync("the weights of an agent's model");
        var model = new JsonObject { ["name"] = "my-test-model", ["plugin"] = "test", ["kinds"] = new JsonArray(TestPlugin.Kind), ["files"] = new JsonObject { ["nonsense"] = weights.FullName } };

        var (wrongRole, wrongRoleIsError, _) = await session.CallAsync("add_model", model, Cancellation);
        model["files"] = new JsonObject { ["weights"] = weights.FullName };
        var (added, addedIsError) = await session.CallJsonAsync("add_model", model, Cancellation);
        var (shelf, _) = await session.CallJsonAsync("list_models", new JsonObject(), Cancellation);
        var (kinds, _) = await session.CallJsonAsync("describe_kinds", new JsonObject(), Cancellation);
        var (ran, ranIsError) = await session.CallJsonAsync("run_job", new JsonObject { ["kind"] = TestPlugin.Kind, ["model"] = "my-test-model", ["input"] = new JsonObject { ["text"] = "with a model" }, ["waitSeconds"] = 60 }, Cancellation);

        Assert.True(wrongRoleIsError);
        Assert.Contains("weights", wrongRole);
        Assert.False(addedIsError, added.ToJsonString());
        Assert.Equal("my-test-model@1", added["model"]!.GetValue<string>());
        Assert.Equal("my-test-model", Assert.Single(shelf["models"]!.AsArray())!["name"]!.GetValue<string>());
        var echo = Assert.Single(kinds["kinds"]!.AsArray(), kind => kind!["kind"]!.GetValue<string>() == TestPlugin.Kind)!;
        Assert.Equal("my-test-model", Assert.Single(echo["models"]!.AsArray())!.GetValue<string>());
        Assert.False(ranIsError, ran.ToJsonString());
        Assert.Equal("my-test-model@1", ran["results"]![0]!["output"]!["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_job_whose_input_breaks_its_kinds_contract_is_never_posted()
    {
        var session = await NewPoolAsync("an input with a typo", worker: false);

        var (refusal, isError, _) = await session.CallAsync("run_job", new JsonObject { ["kind"] = "image.generate", ["input"] = new JsonObject { ["promt"] = "a tavern" } }, Cancellation);
        var (jobs, _) = await session.CallJsonAsync("list_jobs", new JsonObject { ["states"] = new JsonArray("queued", "leased", "running", "succeeded", "failed", "cancelled") }, Cancellation);

        Assert.True(isError);
        Assert.Contains("promt", refusal);
        Assert.Contains("prompt", refusal);
        Assert.Empty(jobs["jobs"]!.AsArray());
    }

    [Fact]
    public async Task An_agent_finds_the_jobs_it_tagged_among_those_others_posted_with_the_same_key_open_or_ended()
    {
        // Two agents' sessions of one taiverns mcp, which posts with one key.
        var tools = await NewToolsAsync("tagged by agents");
        var (session, other) = (SessionOf(tools), SessionOf(tools));
        JsonArray mine = ["my project", "the sketches"];
        var (ended, _) = await session.CallJsonAsync("run_job", new JsonObject { ["kind"] = TestPlugin.Kind, ["input"] = new JsonObject { ["text"] = "ends" }, ["tags"] = mine.DeepClone(), ["waitSeconds"] = 60 }, Cancellation);
        var (open, _) = await session.CallJsonAsync("run_job", new JsonObject { ["kind"] = TestPlugin.Kind, ["input"] = new JsonObject { ["steps"] = 100, ["stepMs"] = 200 }, ["tags"] = mine.DeepClone(), ["waitSeconds"] = 0 }, Cancellation);
        await other.CallJsonAsync("run_job", new JsonObject { ["kind"] = TestPlugin.Kind, ["input"] = new JsonObject { ["text"] = "theirs" }, ["tags"] = new JsonArray("their project"), ["waitSeconds"] = 0 }, Cancellation);

        var (found, _) = await other.CallJsonAsync("list_jobs", new JsonObject { ["tags"] = new JsonArray(mine[0]!.DeepClone()) }, Cancellation);
        var (stillOpen, _) = await session.CallJsonAsync("list_jobs", new JsonObject { ["tags"] = mine.DeepClone(), ["states"] = new JsonArray("queued", "leased", "running") }, Cancellation);

        Assert.Equal("succeeded", ended["state"]!.GetValue<string>());
        Assert.Equal([open["id"]!.GetValue<string>(), ended["id"]!.GetValue<string>()], found["jobs"]!.AsArray().Select(job => job!["id"]!.GetValue<string>()));
        Assert.All(found["jobs"]!.AsArray(), job => Assert.True(JsonNode.DeepEquals(mine, job!["tags"])));
        Assert.Equal([open["id"]!.GetValue<string>()], stillOpen["jobs"]!.AsArray().Select(job => job!["id"]!.GetValue<string>()));
        await session.CallJsonAsync("cancel_job", new JsonObject { ["id"] = open["id"]!.DeepClone() }, Cancellation);
    }

    [Fact]
    public async Task A_job_cancelled_through_the_MCP_ends_as_cancelled_and_the_open_jobs_no_longer_list_it()
    {
        var session = await NewPoolAsync("a job called off");
        var (left, _) = await session.CallJsonAsync("run_job", new JsonObject { ["kind"] = TestPlugin.Kind, ["input"] = new JsonObject { ["steps"] = 100, ["stepMs"] = 200 }, ["waitSeconds"] = 0 }, Cancellation);
        var id = left["id"]!.GetValue<string>();
        var (open, _) = await session.CallJsonAsync("list_jobs", new JsonObject(), Cancellation);

        var (cancelled, _) = await session.CallJsonAsync("cancel_job", new JsonObject { ["id"] = id }, Cancellation);
        var (openAfter, _) = await session.CallJsonAsync("list_jobs", new JsonObject(), Cancellation);

        Assert.Contains(open["jobs"]!.AsArray(), job => job!["id"]!.GetValue<string>() == id);
        Assert.Equal("cancelled", cancelled["state"]!.GetValue<string>());
        Assert.DoesNotContain(openAfter["jobs"]!.AsArray(), job => job!["id"]!.GetValue<string>() == id);
    }
}
