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

        var said = await RunAsync(Path.Combine(Server.RepositoryRoot().FullName, "workers", "dotnet", "tests", "Taiverns.ContractTests", "npm-quest-giver.mjs"), connection, BuiltClient(), picture.FullName, loot.FullName);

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

    /// <summary>Runs a script with node, with a connection string in the variable the clients read it from, and reads the one line of JSON it prints.</summary>
    private async Task<JsonElement> RunAsync(string script, string connection, params string[] arguments)
    {
        using var node = Process.Start(new ProcessStartInfo("node", [script, .. arguments]) { RedirectStandardOutput = true, RedirectStandardError = true, Environment = { [TaivernsClient.ConnectionStringVariable] = connection } })!;
        var output = node.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errors = node.StandardError.ReadToEndAsync(CancellationToken.None);
        var ended = true;
        try { await node.WaitForExitAsync(Cancellation); }
        catch (OperationCanceledException) { ended = false; }
        finally { if (!node.HasExited) node.Kill(entireProcessTree: true); }
        await node.WaitForExitAsync(CancellationToken.None);
        Assert.True(ended && node.ExitCode == 0, $"The quest giver on npm {(ended ? $"failed, with {node.ExitCode}" : "didn't end in time")}:\n{await errors}\n{await output}");
        return JsonDocument.Parse(await output).RootElement.Clone();
    }
}
