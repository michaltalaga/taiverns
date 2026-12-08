using System.Security.Cryptography;
using System.Text.Json;
using Taiverns.Client;
using Taiverns.Client.Transfer;

namespace Taiverns.Worker.Tests;

/// <summary>
/// A worker's side and a client's, connected directly on this machine with no STUN servers, so with host candidates only:
/// their descriptions go from one to the other in memory, through the wire's JSON.
/// </summary>
public sealed class DirectConnectionTests : IDisposable
{
    private static readonly DirectOptions Options = new([], TimeSpan.FromSeconds(10));
    private static readonly TimeSpan AnswerDelay = TimeSpan.FromMilliseconds(250);
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-direct-");
    // So that a test that goes wrong fails instead of hanging.
    private readonly CancellationTokenSource cancellation = new(TimeSpan.FromMinutes(1));

    private string Loot => Path.Combine(folder.FullName, "loot");

    public void Dispose()
    {
        cancellation.Dispose();
        folder.Delete(recursive: true);
    }

    [Fact]
    public async Task A_worker_gets_an_input_file_from_the_client_and_puts_its_loot_back_on_the_local_path()
    {
        var input = File("input", 3 << 20);
        // Not a whole number of messages.
        var output = File("output", (2 << 20) + 12345);
        var got = Path.Combine(folder.FullName, "inputs", input.Sha256);

        await ServedAsync(Serve(input), async (worker, client) =>
        {
            Assert.Equal(DirectConnection.LocalPath, worker.Path);
            Assert.Equal(DirectConnection.LocalPath, client.Path);
            await worker.GetAsync(input.Sha256, got, cancellation.Token);
            await worker.PutAsync(output.Sha256, output.Bytes.Length, output.Path, cancellation.Token);
        });

        Assert.Equal(input.Bytes, await System.IO.File.ReadAllBytesAsync(got));
        Assert.Equal([input.Sha256], Directory.GetFiles(Path.GetDirectoryName(got)!).Select(Path.GetFileName));
        Assert.Equal(output.Bytes, await System.IO.File.ReadAllBytesAsync(Path.Combine(Loot, output.Sha256)));
        Assert.Equal([output.Sha256], Directory.GetFiles(Loot).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_get_of_a_file_the_client_doesnt_serve_is_refused_and_the_next_one_still_comes()
    {
        var input = File("input", 100_000);
        var unknown = File("unknown", 1000);
        var inputs = Path.Combine(folder.FullName, "inputs");

        await ServedAsync(Serve(input), async (worker, _) =>
        {
            await Assert.ThrowsAsync<DirectRefusedException>(() => worker.GetAsync(unknown.Sha256, Path.Combine(inputs, unknown.Sha256), cancellation.Token));
            await worker.GetAsync(input.Sha256, Path.Combine(inputs, input.Sha256), cancellation.Token);
        });

        Assert.Equal([input.Sha256], Directory.GetFiles(inputs).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_put_whose_bytes_dont_have_its_sha256_is_refused_and_leaves_nothing_in_the_loot_folder()
    {
        var output = File("output", 100_000);
        var other = File("other", 1000);

        await ServedAsync(Serve(), async (worker, _) =>
        {
            await Assert.ThrowsAsync<DirectRefusedException>(() => worker.PutAsync(other.Sha256, output.Bytes.Length, output.Path, cancellation.Token));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Loot));
            await worker.PutAsync(output.Sha256, output.Bytes.Length, output.Path, cancellation.Token);
        });

        Assert.Equal([output.Sha256], Directory.GetFiles(Loot).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_connect_to_a_description_with_no_candidates_finds_no_direct_path_within_the_timeout()
    {
        var options = Options with { Timeout = TimeSpan.FromSeconds(1) };
        await using var offer = await DirectConnection.OfferAsync(options, cancellation.Token);

        var connect = offer.ConnectAsync(offer.Description with { Candidates = [] }, cancellation.Token);

        Assert.Same(connect, await Task.WhenAny(connect, Task.Delay(options.Timeout + TimeSpan.FromSeconds(5), cancellation.Token)));
        await Assert.ThrowsAsync<DirectPathException>(() => connect);
    }

    /// <summary>
    /// Connects the two sides, has the client serve <paramref name="inputs"/> into <see cref="Loot"/> while <paramref name="work"/>
    /// runs, then closes the worker's side, which ends the client's serving.
    /// </summary>
    private async Task ServedAsync(Func<string, DirectSource?> inputs, Func<DirectConnection, DirectConnection, Task> work)
    {
        DirectConnection worker, client;
        await using (var offer = await DirectConnection.OfferAsync(Options, cancellation.Token))
        await using (var answer = await DirectConnection.AnswerAsync(OverTheWire(offer.Description), Options, cancellation.Token))
        {
            var answered = answer.ConnectAsync(cancellation.Token);
            // The answer comes late, as through the server: the client's checks have reached the worker before it, so the worker
            // has met the client as a peer-reflexive candidate, and the path must still be local.
            await Task.Delay(AnswerDelay, cancellation.Token);
            worker = await offer.ConnectAsync(OverTheWire(answer.Description), cancellation.Token);
            client = await answered;
        }
        await using (client)
        {
            var serving = client.ServeAsync(inputs, Loot, cancellation.Token);
            await using (worker) await work(worker, client);
            await serving;
        }
    }

    private static DirectDescription OverTheWire(DirectDescription description) => JsonSerializer.Deserialize<DirectDescription>(JsonSerializer.Serialize(description, Wire.Json), Wire.Json)!;

    private static Func<string, DirectSource?> Serve(params (string Sha256, string Path, byte[] Bytes)[] files) => sha256 => files.Where(file => file.Sha256 == sha256).Select(file => new DirectSource(file.Bytes.Length, () => System.IO.File.OpenRead(file.Path))).FirstOrDefault();

    /// <summary>A file of <paramref name="size"/> bytes that are the same at every run.</summary>
    private (string Sha256, string Path, byte[] Bytes) File(string name, int size)
    {
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        var path = Path.Combine(folder.FullName, name);
        System.IO.File.WriteAllBytes(path, bytes);
        return (Convert.ToHexStringLower(SHA256.HashData(bytes)), path, bytes);
    }
}
