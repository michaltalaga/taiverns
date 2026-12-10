using System.Diagnostics;
using System.Text.Json;
using Taiverns.Client;

namespace Taiverns.ContractTests;

/// <summary>
/// The .NET peon and a quest giver on npm, against the real server: each side's direct transfer is its own (Keryx's layers
/// in .NET, werift's in TypeScript), and this is where the two meet. It runs the npm client as built, so build it first:
/// <c>npm run build -w @taiverns/client</c>.
/// </summary>
[Collection(nameof(Server))]
public sealed class NpmClientTests(Server server) : IAsyncLifetime
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(90));
    private readonly List<IAsyncDisposable> workers = [];
    private CancellationToken Cancellation => timeout.Token;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var worker in workers) await worker.DisposeAsync();
        timeout.Dispose();
    }

    [Fact]
    public async Task A_quest_giver_on_npm_and_the_dotnet_peon_hand_files_to_each_other_directly()
    {
        var user = await server.NewUserAsync("a quest giver on npm's owner");
        var pool = await user.OpenPoolAsync("across runtimes");
        workers.Add(await user.StartWorkerAsync(pool));
        var bytes = "an input picture that goes from werift to Keryx and back"u8.ToArray();
        var picture = new FileInfo(Path.GetTempFileName());
        await File.WriteAllBytesAsync(picture.FullName, bytes, Cancellation);
        var loot = Directory.CreateTempSubdirectory("taiverns-npm-loot-");

        var connection = ConnectionString.Make(server.Url, pool, await user.NewKeyAsync("client", "a quest giver on npm", pool));

        using var questGiver = new NodeScript(Script("npm-quest-giver.mjs"), connection, BuiltClient(), picture.FullName, loot.FullName);
        var said = await questGiver.ReadAsync(Cancellation);
        await questGiver.EndAsync(Cancellation);

        var job = said.GetProperty("job").Deserialize<Job>(Wire.Json)!;
        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal(bytes, Convert.FromBase64String(said.GetProperty("loot").GetString()!));
        Assert.Equal(new TransferRecord(TransferPath.Local, TransferPath.Local), Assert.Single(job.Attempts).Record!.Transfer);
    }

    /// <summary>The npm client as built, which the test needs.</summary>
    private static string BuiltClient()
    {
        var built = Path.Combine(Server.RepositoryRoot().FullName, "clients", "npm", "dist", "index.mjs");
        if (!File.Exists(built)) throw new InvalidOperationException("The npm client isn't built: run `npm run build -w @taiverns/client` at the top of the repository.");
        return built;
    }

    [Fact]
    public async Task A_quest_giver_on_npm_hears_every_stage_the_dotnet_peon_reports_in_order_each_with_its_last_step()
    {
        var user = await server.NewUserAsync("a quest giver on npm's owner");
        var pool = await user.OpenPoolAsync("quick stages, on npm");
        string[] stages = ["loading", "preparing", "sampling", "decoding"];
        const int steps = 4;
        var connection = ConnectionString.Make(server.Url, pool, await user.NewKeyAsync("client", "a quest giver on npm", pool));

        using var questGiver = new NodeScript(Script("npm-progress-quest-giver.mjs"), connection, BuiltClient(), JsonSerializer.Serialize(new { stages, steps, stepMs = 0 }));
        // It follows the job before a peon takes it, so that it hears all the peon reports.
        await questGiver.ReadAsync(Cancellation);
        workers.Add(await user.StartWorkerAsync(pool));
        var said = await questGiver.ReadAsync(Cancellation);
        await questGiver.EndAsync(Cancellation);

        Assert.Equal(JobState.Succeeded, said.GetProperty("job").Deserialize<Job>(Wire.Json)!.State);
        Assert.Equal(StageRuns.Expected(stages, steps), StageRuns.Of(said.GetProperty("progress").Deserialize<List<Progress>>(Wire.Json)!));
    }

    private static string Script(string name) => Path.Combine(Server.RepositoryRoot().FullName, "workers", "dotnet", "tests", "Taiverns.ContractTests", name);

    /// <summary>A script run with node, with a connection string in the variable the clients read it from, which prints lines of JSON.</summary>
    private sealed class NodeScript : IDisposable
    {
        private readonly Process node;
        private readonly Task<string> errors;

        public NodeScript(string script, string connection, params string[] arguments)
        {
            node = Process.Start(new ProcessStartInfo("node", [script, .. arguments]) { RedirectStandardOutput = true, RedirectStandardError = true, Environment = { [TaivernsClient.ConnectionStringVariable] = connection } })!;
            errors = node.StandardError.ReadToEndAsync(CancellationToken.None);
        }

        /// <summary>The next line of JSON it prints.</summary>
        public async Task<JsonElement> ReadAsync(CancellationToken cancellation)
        {
            string? line;
            try { line = await node.StandardOutput.ReadLineAsync(cancellation); }
            catch (OperationCanceledException) { line = null; }
            if (line is null) Assert.Fail($"The quest giver on npm said nothing more{(cancellation.IsCancellationRequested ? " in time" : "")}:\n{await StopAsync()}");
            return JsonDocument.Parse(line!).RootElement.Clone();
        }

        /// <summary>Waits for it to end, which it must do by itself, and well.</summary>
        public async Task EndAsync(CancellationToken cancellation)
        {
            var ended = true;
            try { await node.WaitForExitAsync(cancellation); }
            catch (OperationCanceledException) { ended = false; }
            var said = await StopAsync();
            Assert.True(ended && node.ExitCode == 0, $"The quest giver on npm {(ended ? $"failed, with {node.ExitCode}" : "didn't end in time")}:\n{said}\n{await node.StandardOutput.ReadToEndAsync(CancellationToken.None)}");
        }

        /// <summary>Stops it if it still runs, and what it said on stderr.</summary>
        private async Task<string> StopAsync()
        {
            if (!node.HasExited) node.Kill(entireProcessTree: true);
            await node.WaitForExitAsync(CancellationToken.None);
            return await errors;
        }

        public void Dispose()
        {
            if (!node.HasExited) node.Kill(entireProcessTree: true);
            node.Dispose();
        }
    }
}
