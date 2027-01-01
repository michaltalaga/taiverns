using System.Text;
using System.Text.Json.Nodes;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins;

namespace Taiverns.Worker.Tests;

public sealed class EngineServerTests
{
    [Fact]
    public void An_answers_error_is_read_from_its_json_and_any_other_answer_is_kept_as_it_is()
    {
        var error = "the image has no foreground";

        Assert.Equal(error, EngineServer.Said(Encoding.UTF8.GetBytes(new JsonObject { ["error"] = error }.ToJsonString())));
        Assert.Equal(error, EngineServer.Said(Encoding.UTF8.GetBytes(new JsonObject { ["error"] = new JsonObject { ["code"] = 400, ["message"] = error } }.ToJsonString())));
        Assert.Equal(error, EngineServer.Said(Encoding.UTF8.GetBytes(error + "\n")));
    }

    [Fact]
    public void A_folder_without_the_program_is_no_build_of_the_engine()
    {
        var folder = Directory.CreateTempSubdirectory("taiverns-engine-server-");
        try { Assert.Throws<EngineException>(() => EngineServer.Prove("my engine", "my-server", folder, ["--version"])); }
        finally { folder.Delete(recursive: true); }
    }
}

public sealed class KeptServerTests
{
    private readonly List<Server> started = [];
    private readonly KeptServer<Server> kept = new("my-server", "sound");

    private sealed class Server : IRunningServer
    {
        public bool Running { get; set; } = true;
        public void Dispose() => Running = false;
    }

    private Task<Server> Start()
    {
        started.Add(new Server());
        return Task.FromResult(started[^1]);
    }

    private Task<Server> UseAsync(Func<Server, Task<Server>>? work = null, int attempt = 1, CancellationToken cancellation = default) => kept.UseAsync(Start, work ?? Task.FromResult, attempt, cancellation);

    [Fact]
    public async Task One_server_does_every_jobs_work_until_it_ends()
    {
        var first = await UseAsync();
        Assert.Same(first, await UseAsync());

        first.Running = false;
        Assert.NotSame(first, await UseAsync());

        kept.End();
        Assert.All(started, server => Assert.False(server.Running));
        Assert.Equal(2, started.Count);
    }

    [Fact]
    public async Task Cancelling_a_job_ends_the_server_whatever_its_work_then_throws()
    {
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UseAsync(server =>
        {
            cancel.Cancel();
            Assert.False(server.Running);
            throw new EngineServerException("the connection broke", []);
        }, cancellation: cancel.Token));

        Assert.False(Assert.Single(started).Running);
    }

    [Fact]
    public async Task A_failure_of_the_servers_is_the_jobs_and_a_server_still_up_stays_up()
    {
        var refused = await Assert.ThrowsAsync<PluginException>(() => UseAsync(_ => throw new EngineServerException("no", [], status: 400)));
        Assert.False(refused.Retryable);
        Assert.True(Assert.Single(started).Running);

        var crash = new Func<Server, Task<Server>>(server =>
        {
            server.Running = false;
            throw new EngineServerException("it ended", [], exitCode: 1);
        });
        Assert.True((await Assert.ThrowsAsync<PluginException>(() => UseAsync(crash, attempt: 1))).Retryable);
        Assert.False((await Assert.ThrowsAsync<PluginException>(() => UseAsync(crash, attempt: 2))).Retryable);
    }
}
