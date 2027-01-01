using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Taiverns.Client;
using Taiverns.Testing;
using Taiverns.Worker;
using Taiverns.Worker.Page;

namespace Taiverns.ContractTests;

/// <summary>
/// The real server, under <c>wrangler dev</c>, with a fresh state, set up by a first admin, and a lease of 3 seconds, so
/// that a lost job comes back quickly, or as TAIVERNS_TEST_LEASE_SECONDS says, for a test that keeps a small machine too busy to
/// renew it that often. Set TAIVERNS_TEST_SERVER and ADMIN_KEY, an admin's account key, to run against a server
/// already running instead; its lease should be as short. A bucket for pools' stores runs beside it: S3's API in memory (fake-s3-server.mjs);
/// and OneDrive and Google Drive in memory (fake-accounts-server.mjs), which the server's apps sign pools' owners in to.
/// </summary>
public sealed class Server : IAsyncLifetime
{
    private static string LeaseSeconds => Environment.GetEnvironmentVariable("TAIVERNS_TEST_LEASE_SECONDS") ?? "3";

    /// <summary>Files above 6 MiB go up in parts of 5 MiB, R2's smallest, so that small fake model files test them.</summary>
    public const long SingleUploadMaxBytes = 6 * 1024 * 1024, UploadPartBytes = 5 * 1024 * 1024;

    private Process? wrangler;
    private Process? bucket;
    private Process? accounts;
    private DirectoryInfo? state;

    public Uri Url { get; private set; } = null!;
    /// <summary>An admin's account key: the first admin's, who set the server up.</summary>
    public string AdminKey { get; private set; } = null!;
    public HttpClient Http { get; } = new();

    /// <summary>The credentials of the bucket in memory, as <c>PUT /pools/{pool}/store</c> takes them.</summary>
    public JsonElement Bucket { get; private set; }

    /// <summary>Whether this client connects directly to workers: not the .NET Standard build, which goes through the pool's store.</summary>
    public static bool ClientConnectsDirectly { get; } = typeof(TaivernsClient).Assembly.GetType("Taiverns.Client.Transfer.DirectConnection") is not null;

    public async Task InitializeAsync()
    {
        bucket = Process.Start(new ProcessStartInfo("node", [Path.Combine(RepositoryRoot().FullName, "server", "api", "test", "fake-s3-server.mjs")]) { RedirectStandardOutput = true })!;
        Bucket = JsonDocument.Parse(await bucket.StandardOutput.ReadLineAsync() ?? throw new InvalidOperationException("The bucket in memory didn't start.")).RootElement.Clone();
        accounts = Process.Start(new ProcessStartInfo("node", [Path.Combine(RepositoryRoot().FullName, "server", "api", "test", "fake-accounts-server.mjs")]) { RedirectStandardOutput = true })!;
        var apps = JsonDocument.Parse(await accounts.StandardOutput.ReadLineAsync() ?? throw new InvalidOperationException("The accounts in memory didn't start.")).RootElement.EnumerateObject().Select(variable => (variable.Name, Value: variable.Value.GetString()!)).ToList();
        if (Environment.GetEnvironmentVariable("TAIVERNS_TEST_SERVER") is { } url)
        {
            Url = new Uri(url);
            AdminKey = Environment.GetEnvironmentVariable("ADMIN_KEY") ?? throw new InvalidOperationException("Set ADMIN_KEY with TAIVERNS_TEST_SERVER.");
            return;
        }
        var port = FreePort();
        Url = new Uri($"http://127.0.0.1:{port}");
        state = Directory.CreateTempSubdirectory("taiverns-contract-");
        var server = new DirectoryInfo(Path.Combine(RepositoryRoot().FullName, "server", "api"));
        var variables = new List<(string Name, string Value)> { ("LEASE_SECONDS", LeaseSeconds), ("UPLOAD_SINGLE_MAX_BYTES", $"{SingleUploadMaxBytes}"), ("UPLOAD_PART_BYTES", $"{UploadPartBytes}") };
        variables.AddRange(apps);
        var start = new ProcessStartInfo("node", [WranglerScript(server), "dev", "--ip", "127.0.0.1", "--port", $"{port}", .. variables.SelectMany(variable => new[] { "--var", $"{variable.Name}:{variable.Value}" }), "--persist-to", state.FullName, "--log-level", "warn"])
        {
            WorkingDirectory = server.FullName,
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
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    var setup = await CallAsync<JsonElement>(HttpMethod.Post, "/setup", null, new { name = "the contract tests' admin", email = "admin@example.test" });
                    AdminKey = setup.GetProperty("key").GetProperty("secret").GetString()!;
                    return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(500);
        }
        string said;
        lock (output) said = output.ToString();
        throw new InvalidOperationException($"wrangler dev didn't start:\n{said}");
    }

    public async Task DisposeAsync()
    {
        if (wrangler is { HasExited: false }) wrangler.Kill(entireProcessTree: true);
        wrangler?.WaitForExit(10_000);
        if (bucket is { HasExited: false }) bucket.Kill(entireProcessTree: true);
        if (accounts is { HasExited: false }) accounts.Kill(entireProcessTree: true);
        // The kill returns before workerd is gone, and on Windows its files can't be deleted while it holds them.
        for (var tries = 0; state is not null && Directory.Exists(state.FullName) && tries < 20; tries++)
        {
            try { state.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(250); }
        }
        Http.Dispose();
    }

    // What an admin and a user do before any job: accounts, pools, keys.

    public async Task<User> NewUserAsync(string name)
    {
        var account = await CallAsync<JsonElement>(HttpMethod.Post, "/accounts", AdminKey, new { name, email = $"{Guid.NewGuid():N}@example.test" });
        var accountId = account.GetProperty("id").GetString()!;
        var own = await CallAsync<JsonElement>(HttpMethod.Post, $"/accounts/{accountId}/keys", AdminKey, new { role = "account", name = $"{name}'s own key" });
        return new User(this, accountId, own.GetProperty("secret").GetString()!);
    }

    internal async Task<T> CallAsync<T>(HttpMethod method, string path, string? key, object? body)
    {
        using var request = new HttpRequestMessage(method, new Uri(Url, path));
        if (key is not null) request.Headers.Authorization = new("Bearer", key);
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

    internal static DirectoryInfo RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "wrangler.jsonc"))) return folder;
        throw new InvalidOperationException("The repository's root, with wrangler.jsonc, is not above the tests.");
    }

    /// <summary>
    /// wrangler's own script, found as Node finds a package, to start with node: no shell on any system, so killing the tree stops
    /// workerd too. Not npx: on Windows it is a batch file, which only a shell starts, and npm may run wrangler through its script-shell,
    /// a pwsh say, where a tree kill was seen to stop and leave workerd running, holding the port and files in node_modules.
    /// </summary>
    private static string WranglerScript(DirectoryInfo from)
    {
        for (var folder = from; folder is not null; folder = folder.Parent)
            if (Path.Combine(folder.FullName, "node_modules", "wrangler", "bin", "wrangler.js") is var script && File.Exists(script)) return script;
        throw new InvalidOperationException("wrangler is not installed: run `npm ci` at the top of the repository.");
    }
}

[CollectionDefinition(nameof(Server))]
public sealed class ServerCollection : ICollectionFixture<Server>;

/// <summary>A user, with their account key.</summary>
public sealed class User(Server server, string accountId, string accountKey)
{
    public string AccountId { get; } = accountId;
    public string AccountKey { get; } = accountKey;

    /// <summary>
    /// Opens a private pool, owned by this user. <paramref name="store"/>: whether to connect the server's bucket as its store;
    /// by default, only for the .NET Standard client, which hands a job's input over through the store alone, a todo's input
    /// document among it (CONTEXT.md, decision 55).
    /// </summary>
    public async Task<string> OpenPoolAsync(string name, bool? store = null)
    {
        var pool = (await server.CallAsync<JsonElement>(HttpMethod.Post, "/pools", AccountKey, new { name })).GetProperty("id").GetString()!;
        if (store ?? !Server.ClientConnectsDirectly) await ConnectStoreAsync(pool);
        return pool;
    }

    public Task AddMemberAsync(string pool, User member) => server.CallAsync<JsonElement>(HttpMethod.Post, $"/pools/{pool}/members", AccountKey, new { accountId = member.AccountId });

    /// <summary>A new key's secret: a client key posts to <paramref name="pool"/>, and a worker key has joined it, if it is given.</summary>
    public async Task<string> NewKeyAsync(string role, string name, string? pool = null) => role == "worker"
        ? (await NewWorkerKeyAsync(name, pool is null ? [] : [pool])).Secret
        : (await server.CallAsync<JsonElement>(HttpMethod.Post, $"/accounts/{AccountId}/keys", AccountKey, new { role, name, pool })).GetProperty("secret").GetString()!;

    /// <summary>A new worker key, which has joined the pools (CONTEXT.md, decision 60).</summary>
    public async Task<(string Id, string Secret)> NewWorkerKeyAsync(string name, params string[] pools)
    {
        var created = await server.CallAsync<JsonElement>(HttpMethod.Post, $"/accounts/{AccountId}/keys", AccountKey, new { role = "worker", name, pools });
        return (created.GetProperty("id").GetString()!, created.GetProperty("secret").GetString()!);
    }

    /// <summary>Adds a peon of this user's to a pool, as its Peons tab does: its key joins the pool.</summary>
    public Task AddPeonAsync(string pool, string keyId) => server.CallAsync<JsonElement>(HttpMethod.Put, $"/pools/{pool}/keys/{keyId}", AccountKey, null);

    /// <summary>Removes a peon from a pool, as its Peons tab does: its key leaves the pool.</summary>
    public Task RemovePeonAsync(string pool, string keyId) => server.CallAsync<JsonElement>(HttpMethod.Delete, $"/pools/{pool}/keys/{keyId}", AccountKey, null);

    /// <summary>A quest giver: a client key of the pool, in a client made from its connection string, with a loot folder of its own.</summary>
    public async Task<TaivernsClient> NewClientAsync(string pool) => new(ConnectionString.Make(server.Url, pool, await NewKeyAsync("client", "a quest giver", pool)), server.Http) { LootFolder = Directory.CreateTempSubdirectory("taiverns-loot-") };

    /// <summary>Connects the server's bucket in memory as the pool's store.</summary>
    public Task ConnectStoreAsync(string pool) => server.CallAsync<JsonElement>(HttpMethod.Put, $"/pools/{pool}/store", AccountKey, server.Bucket);

    /// <summary>
    /// Connects a folder in the account in memory, "onedrive" or "googleDrive", as the pool's store, as the owner's browser
    /// does: asks the server where to sign in, signs in there, and follows the provider back to the server, which goes on
    /// to the dashboard's Storage tab; returns that address.
    /// </summary>
    public async Task<Uri> ConnectAccountStoreAsync(string pool, string kind)
    {
        var signIn = new Uri((await server.CallAsync<JsonElement>(HttpMethod.Post, $"/pools/{pool}/store/authorize", AccountKey, new { kind })).GetProperty("url").GetString()!);
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var provider = await browser.GetAsync(signIn);
        using var back = await browser.GetAsync(provider.Headers.Location);
        return new Uri(back.RequestMessage!.RequestUri!, back.Headers.Location!);
    }

    /// <summary>A join link to the user's pool, as the dashboard shows it: the server, with the code after the #.</summary>
    public async Task<string> NewJoinLinkAsync(string pool) => new Uri(server.Url, $"/#/join/{(await server.CallAsync<JsonElement>(HttpMethod.Post, $"/pools/{pool}/join-links", AccountKey, null)).GetProperty("code").GetString()}").ToString();

    /// <summary>Approves the pairing that shows a code, for pools of this user's own.</summary>
    public Task ApprovePairingAsync(string code, params string[] pools) => server.CallAsync<JsonElement>(HttpMethod.Post, "/pairings/approve", AccountKey, new { code, pools });

    /// <summary>A peon whose key has joined the pools, with the test plugin, started; stopping it is pulling its plug.</summary>
    public async Task<RunningWorker> StartWorkerAsync(params string[] pools) => RunningWorker.Start(server, await NewWorkerKeyAsync("a peon", pools));

    /// <summary>A peon that never connects directly to a quest giver, as when no path can be made: files go through the pool's store.</summary>
    public async Task<RunningWorker> StartWorkerWithNoDirectPathAsync(params string[] pools) => RunningWorker.Start(server, await NewWorkerKeyAsync("a peon with no direct path", pools), direct: false);

    /// <summary>A peon that tells a sink what it is doing.</summary>
    public async Task<RunningWorker> StartWorkerWithStatusAsync(IStatusSink status, params string[] pools) => RunningWorker.Start(server, await NewWorkerKeyAsync("a peon", pools), status: status);

    /// <summary>
    /// A peon that hears the answer to each report of a job's end only <paramref name="late"/> after the server took it, and
    /// sends a heartbeat every 100 ms meanwhile: its heartbeats cross its report, as a slow network can make them.
    /// </summary>
    public async Task<RunningWorker> StartWorkerWithLateReportsAsync(IStatusSink status, TimeSpan late, params string[] pools) => RunningWorker.Start(server, await NewWorkerKeyAsync("a peon", pools), status: status, http: new HttpClient(new LateReports(late)), heartbeat: TimeSpan.FromMilliseconds(100));

    /// <summary>A peon whose test plugin is at a given version.</summary>
    public async Task<RunningWorker> StartWorkerWithPluginAsync(string pluginVersion, params string[] pools) => RunningWorker.Start(server, await NewWorkerKeyAsync("a peon", pools), pluginVersion);
}

/// <summary>A worker running in the test's process, with its own test plugin and cache.</summary>
public sealed class RunningWorker : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly DirectoryInfo cache = Directory.CreateTempSubdirectory("taiverns-worker-");
    private Task running = Task.CompletedTask;

    public TestPlugin Plugin { get; private init; } = new();
    public string Key { get; private init; } = null!;
    /// <summary>Its key's id, where the test made the key: for adding the peon to a pool, or removing it.</summary>
    public string? KeyId { get; private init; }
    public TaivernsWorker Worker { get; private set; } = null!;

    /// <summary>The worker's run, which ends once the test stops it, or once it ends of itself.</summary>
    public Task Running => running;

    /// <summary>A peon with a key the test made: it serves the pools the key has joined.</summary>
    public static RunningWorker Start(Server server, (string Id, string Secret) key, string pluginVersion = TestPlugin.DefaultVersion, IStatusSink? status = null, bool direct = true, HttpClient? http = null, TimeSpan? heartbeat = null) =>
        Start(server, key.Secret, pluginVersion, status: status, direct: direct, http: http, heartbeat: heartbeat, keyId: key.Id);

    /// <summary>A peon with a key: it serves the pools the key has joined.</summary>
    /// <param name="http">The peon's own HTTP client, for its requests and its WebSockets; by default the tests' one.</param>
    /// <param name="heartbeat">How often the peon sends a heartbeat; by default, as the lease says.</param>
    /// <param name="log">Where the peon's log lines go; nowhere by default.</param>
    /// <param name="pageUrl">The peon's page, which its log links to; none by default.</param>
    /// <param name="page">What answers the peon's page on the dashboard; nothing by default, as in a peon too old to.</param>
    /// <param name="unsafeWhy">Why its plugin is unsafe; null, by default, for a safe one.</param>
    public static RunningWorker Start(Server server, string key, string pluginVersion = TestPlugin.DefaultVersion, long cacheBudgetBytes = 1L << 30, IStatusSink? status = null, bool direct = true, HttpClient? http = null, TimeSpan? heartbeat = null, string? keyId = null, Logger? log = null, Uri? pageUrl = null, IPageAnswers? page = null, string? unsafeWhy = null)
    {
        var worker = new RunningWorker { Key = key, KeyId = keyId, Plugin = new TestPlugin { Version = pluginVersion, Unsafe = unsafeWhy } };
        var options = new WorkerOptions(server.Url, key, worker.cache) { CacheBudgetBytes = cacheBudgetBytes, StatusInterval = TimeSpan.FromMilliseconds(100), HeartbeatInterval = heartbeat, PageUrl = pageUrl };
        if (!direct) options = options with { Direct = null };
        var machine = new FixedMachineProbe(new Machine([], 16, 8));
        worker.Worker = new TaivernsWorker(options, [worker.Plugin], machine, http ?? server.Http, log: log, status: status, page: page);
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

/// <summary>Hands a peon the server's answer to each report of a job's end (<c>POST …/jobs/{id}/done</c>) only <paramref name="late"/> after the server gave it.</summary>
internal sealed class LateReports(TimeSpan late) : DelegatingHandler(new HttpClientHandler())
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/done", StringComparison.Ordinal)) await Task.Delay(late, cancellationToken);
        return response;
    }
}
