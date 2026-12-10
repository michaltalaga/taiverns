using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
#if NET
using Taiverns.Client.Transfer;
#endif

namespace Taiverns.Client;

/// <summary>
/// How a job is to be run. Null fields take the server's defaults: no model, no requirements, batch priority, no timeout,
/// three attempts, the tAIvern's time for a client away. <c>ClientAwaySeconds</c>: how long the job waits for this client
/// once it has gone, while only this client has the job's input files; the job is then cancelled, with the reason
/// <c>clientAway</c>, rather than wait for ever. From a minute to a week; null for the tAIvern's own setting, or else an hour.
/// </summary>
public sealed record JobOptions(string? Model = null, Requirements? Requirements = null, Priority? Priority = null, int? TimeoutSeconds = null, int? MaxAttempts = null, string? IdempotencyKey = null, int? ClientAwaySeconds = null);

/// <summary>
/// A quest giver: posts jobs to one pool (a tAIvern) with a client key of that pool, follows them, and collects their results.
/// The core is untyped, a kind and its JSON; a kind's package of contracts puts typed jobs on top.
/// </summary>
/// <remarks>
/// A job's files go directly between this client and the worker that runs it, on .NET 10 and up (DESIGN.md, "Files"): the
/// client keeps a job's input files and follows the job until it ends, so keep it, and the files, until then. The loot
/// arrives in <see cref="LootFolder"/>. The pool's store, when its owner connected one, takes the files only when no direct
/// path can be made. On .NET Standard the files always go through the store, so the pool needs one for jobs with files.
/// </remarks>
public sealed class TaivernsClient : IDisposable
{
    private readonly Api api;
    private readonly HttpClient? ownHttp;
    private readonly CancellationTokenSource stopping = new();

    /// <summary>The environment variable a client made with no connection string reads one from.</summary>
    public const string ConnectionStringVariable = "TAIVERNS_URL";

    /// <summary>A client of the tAIvern that the environment variable <c>TAIVERNS_URL</c> (<see cref="ConnectionStringVariable"/>) names, as a connection string.</summary>
    public TaivernsClient() : this(ConnectionString.FromEnvironment(), null) { }

    /// <param name="connectionString">The tAIvern to post to, and the key to post with, as the dashboard gives them when it makes a quest giver key: <c>https://&lt;key&gt;@taiverns.example/pools/&lt;pool&gt;</c>.</param>
    /// <param name="http">The HttpClient to call the server with; one of the client's own when left out.</param>
    /// <exception cref="FormatException">It isn't a connection string; the message says why.</exception>
    public TaivernsClient(string connectionString, HttpClient? http = null) : this(ConnectionString.Parse(connectionString), http) { }

    private TaivernsClient(ConnectionString connection, HttpClient? http) : this(connection.Server, connection.Pool, connection.Key, http) { }

    /// <param name="server">The server's address, such as https://taiverns.example.</param>
    /// <param name="pool">The pool (the tAIvern) to post to, by id.</param>
    /// <param name="key">A client key of that pool: a quest giver's.</param>
    /// <param name="http">The HttpClient to call the server with; one of the client's own when left out.</param>
    public TaivernsClient(Uri server, string pool, string key, HttpClient? http = null)
    {
        ownHttp = http is null ? new HttpClient() : null;
        api = new Api(server, pool, key, http ?? ownHttp!);
    }

    public Uri Server => api.Server;

    public string Pool => api.Pool;

    /// <summary>Where the loot of this client's jobs arrives when it comes directly from the worker, by sha256: by default a folder in the system's temporary folder. <see cref="DownloadAsync"/> looks there first.</summary>
    public DirectoryInfo LootFolder { get; init; } = new(Path.Combine(Path.GetTempPath(), "taiverns", "loot"));

#if NET
    /// <summary>How the client connects directly to a worker.</summary>
    internal DirectOptions Direct { get; init; } = DirectOptions.Default;
#endif

    /// <summary>
    /// Posts a job: the kind with its input (any value that serializes to the kind's JSON), and its input files. On .NET 10 and
    /// up the files stay here, and go to the worker directly (see the remarks on <see cref="TaivernsClient"/>); on .NET Standard
    /// they are uploaded to the pool's store first, unless it holds them already.
    /// </summary>
    public async Task<PostedJob> PostAsync(string kind, object? input = null, IEnumerable<FileInfo>? files = null, JobOptions? options = null, CancellationToken cancellation = default)
    {
        var hashes = new List<string>();
        var inputs = new Dictionary<string, FileInfo>();
        foreach (var file in files ?? [])
        {
#if NET
            var sha256 = await Api.Sha256Async(file, cancellation);
#else
            var sha256 = await UploadAsync(file, cancellation);
#endif
            hashes.Add(sha256);
            inputs[sha256] = file;
        }
        return await PostAsync(kind, input, hashes, inputs, options, cancellation);
    }

    /// <summary>Posts a job whose input files the pool's store already holds, by sha256 (<see cref="UploadAsync"/>).</summary>
    public Task<PostedJob> PostUploadedAsync(string kind, object? input, IReadOnlyList<string> files, JobOptions? options = null, CancellationToken cancellation = default) => PostAsync(kind, input, files, new Dictionary<string, FileInfo>(), options, cancellation);

    private async Task<PostedJob> PostAsync(string kind, object? input, IReadOnlyList<string> files, IReadOnlyDictionary<string, FileInfo> inputs, JobOptions? options, CancellationToken cancellation)
    {
        options ??= new();
        var request = new PostJobRequest(kind, input is null ? null : JsonSerializer.SerializeToNode(input, input.GetType(), Wire.Json), files, options.Model, options.Requirements, options.Priority, options.TimeoutSeconds, options.MaxAttempts, options.IdempotencyKey, options.ClientAwaySeconds);
        var job = await api.SendAsync<Job>(HttpMethod.Post, api.PoolPath("/jobs"), request, cancellation);
#if NET
        // Until the job ends, the client serves it: its input files, and its loot.
        if (!job.Ended)
        {
            var server = new JobServer(api, job.Id, inputs, LootFolder, Direct);
            _ = Task.Run(() => server.ServeAsync(stopping.Token), CancellationToken.None);
        }
#endif
        return new PostedJob(this, job);
    }

    /// <summary>A job of this key's account, as the server holds it now.</summary>
    public Task<Job> GetAsync(string jobId, CancellationToken cancellation = default) => api.SendAsync<Job>(HttpMethod.Get, api.PoolPath($"/jobs/{Uri.EscapeDataString(jobId)}"), null, cancellation);

    /// <summary>A handle on a job posted before, to follow it or collect its result.</summary>
    public async Task<PostedJob> FindAsync(string jobId, CancellationToken cancellation = default) => new(this, await GetAsync(jobId, cancellation));

    public Task<Job> CancelAsync(string jobId, CancellationToken cancellation = default) => api.SendAsync<Job>(HttpMethod.Post, api.PoolPath($"/jobs/{Uri.EscapeDataString(jobId)}/cancel"), null, cancellation);

    /// <summary>
    /// The jobs of this key's account in the pool, newest first: those in <paramref name="states"/>, or all of them when left
    /// out. A quest giver that started again finds the jobs it left this way, such as those still open
    /// (<see cref="JobStates.Open"/>), to follow them (<see cref="FindAsync"/>) or cancel them. It asks for a page at a time, as it goes.
    /// </summary>
    public async IAsyncEnumerable<JobSummary> ListAsync(IEnumerable<JobState>? states = null, [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var filter = string.Concat((states ?? []).Distinct().Select(state => $"&state={JsonNamingPolicy.CamelCase.ConvertName(state.ToString())}"));
        string? before = null;
        do
        {
            var page = await api.SendAsync<JobPage>(HttpMethod.Get, api.PoolPath($"/jobs?limit={JobPageLimit}{filter}{(before is null ? "" : $"&before={Uri.EscapeDataString(before)}")}"), null, cancellation);
            foreach (var job in page.Jobs) yield return job;
            before = page.Next;
        }
        while (before is not null);
    }

    /// <summary>The most jobs the server gives in a page (<c>jobPageLimit</c> in server/shared).</summary>
    private const int JobPageLimit = 100;

    /// <summary>Uploads a file to the pool's store, unless it holds it already, and returns its sha256. A pool with no store refuses it (<c>noStore</c>).</summary>
    public Task<string> UploadAsync(FileInfo file, CancellationToken cancellation = default) => api.UploadAsync(file, cancellation);

    /// <summary>Downloads a file, such as a job's output: from the <see cref="LootFolder"/> if it arrived there directly, else from the pool's store; either way it checks its sha256.</summary>
    public async Task DownloadAsync(string sha256, FileInfo destination, CancellationToken cancellation = default)
    {
        var arrived = new FileInfo(Path.Combine(LootFolder.FullName, sha256));
        if (IsSha256(sha256) && arrived.Exists)
        {
            await Downloads.FetchAsync(arrived, sha256, destination, cancellation);
            return;
        }
        await api.DownloadAsync(sha256, destination, cancellation);
    }

    private static bool IsSha256(string text) => text.Length == 64 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // -----------------------------------------------------------------------------------------------------------------
    // The pool's models. Any key of the pool's members reads and adds them: an agent finds it needs a model and adds it.

    public Task<IReadOnlyList<Model>> ListModelsAsync(CancellationToken cancellation = default) => api.SendAsync<IReadOnlyList<Model>>(HttpMethod.Get, api.PoolPath("/models"), null, cancellation);

    public Task<Model> GetModelAsync(string name, CancellationToken cancellation = default) => api.SendAsync<Model>(HttpMethod.Get, api.PoolPath($"/models/{Uri.EscapeDataString(name)}"), null, cancellation);

    /// <summary>A model's versions, newest first.</summary>
    public Task<IReadOnlyList<ModelVersion>> ListModelVersionsAsync(string name, CancellationToken cancellation = default) => api.SendAsync<IReadOnlyList<ModelVersion>>(HttpMethod.Get, api.PoolPath($"/models/{Uri.EscapeDataString(name)}/versions"), null, cancellation);

    /// <summary>Adds a version to a model, or the model itself, and points its name at the version. Adding the same version again changes nothing and returns the current one.</summary>
    public Task<ModelVersion> AddModelVersionAsync(string name, NewModelVersion version, CancellationToken cancellation = default) => api.SendAsync<ModelVersion>(HttpMethod.Post, api.PoolPath($"/models/{Uri.EscapeDataString(name)}/versions"), version, cancellation);

    /// <summary>Points a model's name at another of its versions, such as an older one to go back to.</summary>
    public Task<Model> SetCurrentModelVersionAsync(string name, int version, CancellationToken cancellation = default) => api.SendAsync<Model>(HttpMethod.Put, api.PoolPath($"/models/{Uri.EscapeDataString(name)}/current"), new SetCurrentVersionRequest(version), cancellation);

    /// <summary>
    /// Adds a model whose files are on the hub: their hashes come from the hub's metadata, and workers download them from
    /// the hub. <paramref name="pathsByRole"/> picks the repository's files, such as { "diffusion": "model.safetensors" },
    /// and each keeps its path in the repository as its path in the version's folder on a peon, where files that find each
    /// other by name find each other. The model's licence is the hub's unless <paramref name="version"/> gives one.
    /// </summary>
    public async Task<ModelVersion> AddHuggingFaceModelAsync(string name, string repo, IReadOnlyDictionary<string, string> pathsByRole, NewModelVersion version, string revision = "main", HuggingFace? hub = null, CancellationToken cancellation = default)
    {
        hub ??= new HuggingFace(api.Http);
        var model = await hub.ReadAsync(repo, revision, cancellation);
        var files = await hub.FilesAsync(model, pathsByRole, cancellation);
        return await AddModelVersionAsync(name, version with { Files = files, Licence = version.Licence ?? model.Licence, Source = version.Source ?? $"huggingface:{repo}@{model.Commit}" }, cancellation);
    }

    /// <summary>
    /// Adds a model whose files are only on this machine: hashes them, uploads those the pool lacks to its store (in parts
    /// when big), and adds the version. <paramref name="filesByRole"/> names them, such as { "diffusion": file }, and each
    /// keeps its own name as its path in the version's folder on a peon. The pool needs a store for this: a model's files
    /// go there, for any worker to download.
    /// </summary>
    public Task<ModelVersion> AddLocalModelAsync(string name, IReadOnlyDictionary<string, FileInfo> filesByRole, NewModelVersion version, Action<string>? log = null, CancellationToken cancellation = default) =>
        AddLocalModelAsync(name, filesByRole.Select(pair => new LocalModelFile(pair.Key, pair.Value)).ToList(), version, log, cancellation);

    /// <summary>
    /// Adds a model whose files are only on this machine, as the other overload does, each with its path in the version's
    /// folder on a peon ("onnx/model.onnx"), where files that find each other by name find each other: its own name where
    /// it gives none.
    /// </summary>
    public async Task<ModelVersion> AddLocalModelAsync(string name, IReadOnlyList<LocalModelFile> files, NewModelVersion version, Action<string>? log = null, CancellationToken cancellation = default)
    {
        var added = new List<ModelFile>();
        foreach (var (role, file, path) in files)
        {
            log?.Invoke($"Hashing {file.Name} ({file.Length} bytes)…");
            var sha256 = await Api.Sha256Async(file, cancellation);
            log?.Invoke($"Uploading {file.Name}, unless the pool has it…");
            await api.UploadAsync(file, cancellation, sha256);
            added.Add(new ModelFile(role, sha256, file.Length) { Path = path ?? file.Name });
        }
        return await AddModelVersionAsync(name, version with { Files = added }, cancellation);
    }

    /// <summary>The job's events, from its state now to its end. Should the connection drop, it reconnects and starts again from the state then.</summary>
    public async IAsyncEnumerable<JobEvent> EventsAsync(string jobId, [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var path = api.PoolPath($"/jobs/{Uri.EscapeDataString(jobId)}/events");
        while (true)
        {
            using var socket = await api.ConnectAsync(path, cancellation);
            while (true)
            {
                string? text;
                try { text = await socket.ReceiveTextAsync(cancellation); }
                catch (System.Net.WebSockets.WebSocketException) { text = null; }
                if (text is null) break;
                var received = JsonSerializer.Deserialize<JobEvent>(text, Wire.Json)!;
                yield return received;
                if (received is JobEndEvent) yield break;
            }
            var job = await GetAsync(jobId, cancellation);
            if (job.Ended) { yield return new JobEndEvent(job); yield break; }
        }
    }

    /// <summary>Stops serving the jobs this client posted, and lets go of its connections.</summary>
    public void Dispose()
    {
        stopping.Cancel();
        ownHttp?.Dispose();
    }
}

/// <summary>A job this client posted or found: its id and the last state seen of it.</summary>
public sealed class PostedJob(TaivernsClient client, Job job)
{
    public string Id => Job.Id;

    /// <summary>The job as last seen.</summary>
    public Job Job { get; private set; } = job;

    /// <summary>Progress as the worker reports it, until the job ends.</summary>
    public async IAsyncEnumerable<Progress> ProgressAsync([EnumeratorCancellation] CancellationToken cancellation = default)
    {
        await foreach (var received in client.EventsAsync(Id, cancellation))
        {
            if (received is JobProgressEvent progress) yield return progress.Progress;
            else Job = received is JobStateEvent state ? state.Job : ((JobEndEvent)received).Job;
        }
    }

    /// <summary>Waits for the job to end. Its result if it succeeded; a <see cref="JobFailedException"/> if it failed or was cancelled.</summary>
    public async Task<JobResult> ResultAsync(CancellationToken cancellation = default)
    {
        if (!Job.Ended) await foreach (var received in client.EventsAsync(Id, cancellation)) if (received is JobEndEvent end) Job = end.Job;
        return Job.State == JobState.Succeeded ? Job.Result! : throw new JobFailedException(Job);
    }

    /// <summary>Waits for the job to end, and reads its output as <typeparamref name="T"/>.</summary>
    public async Task<T> ResultAsync<T>(CancellationToken cancellation = default) => (await ResultAsync(cancellation)).Output.Deserialize<T>(Wire.Json)!;

    public async Task CancelAsync(CancellationToken cancellation = default) => Job = await client.CancelAsync(Id, cancellation);

    public async Task<Job> RefreshAsync(CancellationToken cancellation = default) => Job = await client.GetAsync(Id, cancellation);
}

/// <summary>The job failed or was cancelled: its <see cref="Job.Error"/> says why it failed, or why the server cancelled it.</summary>
public sealed class JobFailedException(Job job) : Exception(job.State != JobState.Cancelled ? $"The job {job.Id} failed: {job.Error?.Message}" : job.Error is null ? $"The job {job.Id} was cancelled." : $"The job {job.Id} was cancelled: {job.Error.Message}")
{
    public Job Job { get; } = job;
}

/// <summary>Reading a kind's output.</summary>
public static class JobResults
{
    public static T? OutputAs<T>(this JobResult result) => result.Output is null ? default : result.Output.Deserialize<T>(Wire.Json);
}
