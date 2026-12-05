using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;

namespace Taiverns.ContractTests;

/// <summary>
/// The real server, under <c>wrangler dev</c>, with a fresh state, a made-up admin key and a lease of 3 seconds, so that
/// a lost job comes back quickly. Set TAIVERNS_URL and ADMIN_KEY to run against a server already running instead; its
/// lease should be as short.
/// </summary>
public sealed class Server : IAsyncLifetime
{
    public const int LeaseSeconds = 3;

    /// <summary>Files above 6 MiB go up in parts of 5 MiB, R2's smallest, so that small fake model files test them.</summary>
    public const long SingleUploadMaxBytes = 6 * 1024 * 1024, UploadPartBytes = 5 * 1024 * 1024;

    private Process? wrangler;
    private DirectoryInfo? state;

    public Uri Url { get; private set; } = null!;
    public string AdminKey { get; private set; } = null!;
    public HttpClient Http { get; } = new();

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("TAIVERNS_URL") is { } url)
        {
            Url = new Uri(url);
            AdminKey = Environment.GetEnvironmentVariable("ADMIN_KEY") ?? throw new InvalidOperationException("Set ADMIN_KEY with TAIVERNS_URL.");
            return;
        }
        var port = FreePort();
        Url = new Uri($"http://127.0.0.1:{port}");
        AdminKey = $"admin_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
        state = Directory.CreateTempSubdirectory("taiverns-contract-");
        var start = new ProcessStartInfo("npx", ["wrangler", "dev", "--ip", "127.0.0.1", "--port", $"{port}", "--var", $"ADMIN_KEY:{AdminKey}", "--var", $"LEASE_SECONDS:{LeaseSeconds}", "--var", $"UPLOAD_SINGLE_MAX_BYTES:{SingleUploadMaxBytes}", "--var", $"UPLOAD_PART_BYTES:{UploadPartBytes}", "--persist-to", state.FullName, "--log-level", "warn"])
        {
            WorkingDirectory = Path.Combine(RepositoryRoot().FullName, "server"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        wrangler = Process.Start(start)!;
        var output = new System.Text.StringBuilder();
        wrangler.OutputDataReceived += (_, line) => { lock (output) output.AppendLine(line.Data); };
        wrangler.ErrorDataReceived += (_, line) => { lock (output) output.AppendLine(line.Data); };
        wrangler.BeginOutputReadLine();
        wrangler.BeginErrorReadLine();
        var deadline = DateTimeOffset.UtcNow.AddMinutes(3);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (wrangler.HasExited) break;
            try
            {
                using var response = await Http.GetAsync(new Uri(Url, "/me"));
                if (response.StatusCode == HttpStatusCode.Unauthorized) return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(500);
        }
        string said;
        lock (output) said = output.ToString();
        throw new InvalidOperationException($"wrangler dev didn't start:\n{said}");
    }

    public Task DisposeAsync()
    {
        if (wrangler is { HasExited: false }) wrangler.Kill(entireProcessTree: true);
        wrangler?.WaitForExit(10_000);
        try { state?.Delete(recursive: true); } catch (IOException) { }
        Http.Dispose();
        return Task.CompletedTask;
    }

    // What an admin and a patron do before any job: accounts, pools, keys.

    public async Task<Patron> NewPatronAsync(string name)
    {
        var account = await CallAsync<JsonElement>(HttpMethod.Post, "/accounts", AdminKey, new { name });
        var accountId = account.GetProperty("id").GetString()!;
        var own = await CallAsync<JsonElement>(HttpMethod.Post, $"/accounts/{accountId}/keys", AdminKey, new { role = "account", name = $"{name}'s own key" });
        return new Patron(this, accountId, own.GetProperty("secret").GetString()!);
    }

    internal async Task<T> CallAsync<T>(HttpMethod method, string path, string key, object? body)
    {
        using var request = new HttpRequestMessage(method, new Uri(Url, path));
        request.Headers.Authorization = new("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body, options: Wire.Json);
        using var response = await Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{method} {path}: {(int)response.StatusCode} {text}");
        return JsonSerializer.Deserialize<T>(text, Wire.Json)!;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static DirectoryInfo RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "server", "wrangler.jsonc"))) return folder;
        throw new InvalidOperationException("The repository's root, with server/wrangler.jsonc, is not above the tests.");
    }
}

[CollectionDefinition(nameof(Server))]
public sealed class ServerCollection : ICollectionFixture<Server>;

/// <summary>A patron, with their account key.</summary>
public sealed class Patron(Server server, string accountId, string accountKey)
{
    public string AccountId { get; } = accountId;
    public string AccountKey { get; } = accountKey;

    /// <summary>Opens a private pool, owned by this patron.</summary>
    public async Task<string> OpenPoolAsync(string name) => (await server.CallAsync<JsonElement>(HttpMethod.Post, "/pools", AccountKey, new { name })).GetProperty("id").GetString()!;

    public Task AddMemberAsync(string pool, Patron member) => server.CallAsync<JsonElement>(HttpMethod.Post, $"/pools/{pool}/members", AccountKey, new { accountId = member.AccountId });

    public async Task<string> NewKeyAsync(string role, string name, string? pool = null) => (await server.CallAsync<JsonElement>(HttpMethod.Post, $"/accounts/{AccountId}/keys", AccountKey, new { role, name, pool })).GetProperty("secret").GetString()!;

    /// <summary>A quest giver: a client key of the pool, in a client.</summary>
    public async Task<TaivernsClient> NewClientAsync(string pool) => new(server.Url, pool, await NewKeyAsync("client", "a quest giver", pool), server.Http);

    /// <summary>A peon serving the pools with the test plugin, started; stopping it is pulling its plug.</summary>
    public async Task<RunningWorker> StartWorkerAsync(params string[] pools) => RunningWorker.Start(server, await NewKeyAsync("worker", "a peon"), pools);

    /// <summary>A peon that tells a sink what it is doing.</summary>
    public async Task<RunningWorker> StartWorkerWithStatusAsync(IStatusSink status, params string[] pools) => RunningWorker.Start(server, await NewKeyAsync("worker", "a peon"), pools, status: status);

    /// <summary>A peon whose test plugin is at a given version.</summary>
    public async Task<RunningWorker> StartWorkerWithPluginAsync(string pluginVersion, params string[] pools) => RunningWorker.Start(server, await NewKeyAsync("worker", "a peon"), pools, pluginVersion);
}

/// <summary>A worker running in the test's process, with its own test plugin and cache.</summary>
public sealed class RunningWorker : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly DirectoryInfo cache = Directory.CreateTempSubdirectory("taiverns-worker-");
    private Task running = Task.CompletedTask;

    public TestPlugin Plugin { get; private init; } = new();
    public string Key { get; private init; } = null!;
    public TaivernsWorker Worker { get; private set; } = null!;

    public static RunningWorker Start(Server server, string key, IReadOnlyList<string> pools, string pluginVersion = TestPlugin.DefaultVersion, long cacheBudgetBytes = 1L << 30, IStatusSink? status = null)
    {
        var worker = new RunningWorker { Key = key, Plugin = new TestPlugin { Version = pluginVersion } };
        var options = new WorkerOptions(server.Url, key, pools, worker.cache) { CacheBudgetBytes = cacheBudgetBytes, StatusInterval = TimeSpan.FromMilliseconds(100) };
        var machine = new FixedMachineProbe(new Machine([], 16, 8));
        worker.Worker = new TaivernsWorker(options, [worker.Plugin], machine, server.Http, status: status);
        worker.running = Task.Run(() => worker.Worker.RunAsync(worker.stop.Token));
        return worker;
    }

    /// <summary>Pulls the plug: the worker's connections drop and its job is not reported.</summary>
    public async Task KillAsync()
    {
        await stop.CancelAsync();
        await running;
    }

    public async ValueTask DisposeAsync()
    {
        await KillAsync();
        try { cache.Delete(recursive: true); } catch (IOException) { }
    }
}
