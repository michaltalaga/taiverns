using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taiverns.Client;

/// <summary>How a job is to be run. Null fields take the server's defaults: no model, no requirements, batch priority, no timeout, three attempts.</summary>
public sealed record JobOptions(string? Model = null, Requirements? Requirements = null, Priority? Priority = null, int? TimeoutSeconds = null, int? MaxAttempts = null, string? IdempotencyKey = null);

/// <summary>
/// A quest giver: posts jobs to one pool (a tAIvern) with a client key of that pool, follows them, and collects their results.
/// The core is untyped, a kind and its JSON; a kind's package of contracts puts typed jobs on top.
/// </summary>
public sealed class TaivernsClient : IDisposable
{
    private readonly Api api;
    private readonly HttpClient? ownHttp;

    public TaivernsClient(Uri server, string pool, string key, HttpClient? http = null)
    {
        ownHttp = http is null ? new HttpClient() : null;
        api = new Api(server, pool, key, http ?? ownHttp!);
    }

    public string Pool => api.Pool;

    /// <summary>Posts a job: uploads <paramref name="files"/> that the pool lacks, then posts the kind with its input (any value that serializes to the kind's JSON).</summary>
    public async Task<PostedJob> PostAsync(string kind, object? input = null, IEnumerable<FileInfo>? files = null, JobOptions? options = null, CancellationToken cancellation = default)
    {
        var hashes = new List<string>();
        foreach (var file in files ?? []) hashes.Add(await UploadAsync(file, cancellation));
        return await PostUploadedAsync(kind, input, hashes, options, cancellation);
    }

    /// <summary>Posts a job whose input files the pool already holds, by sha256 (<see cref="UploadAsync"/>).</summary>
    public async Task<PostedJob> PostUploadedAsync(string kind, object? input, IReadOnlyList<string> files, JobOptions? options = null, CancellationToken cancellation = default)
    {
        options ??= new();
        var request = new PostJobRequest(kind, input is null ? null : JsonSerializer.SerializeToNode(input, input.GetType(), Wire.Json), files, options.Model, options.Requirements, options.Priority, options.TimeoutSeconds, options.MaxAttempts, options.IdempotencyKey);
        return new PostedJob(this, await api.SendAsync<Job>(HttpMethod.Post, api.PoolPath("/jobs"), request, cancellation));
    }

    /// <summary>A job of this key's account, as the server holds it now.</summary>
    public Task<Job> GetAsync(string jobId, CancellationToken cancellation = default) => api.SendAsync<Job>(HttpMethod.Get, api.PoolPath($"/jobs/{Uri.EscapeDataString(jobId)}"), null, cancellation);

    /// <summary>A handle on a job posted before, to follow it or collect its result.</summary>
    public async Task<PostedJob> FindAsync(string jobId, CancellationToken cancellation = default) => new(this, await GetAsync(jobId, cancellation));

    public Task<Job> CancelAsync(string jobId, CancellationToken cancellation = default) => api.SendAsync<Job>(HttpMethod.Post, api.PoolPath($"/jobs/{Uri.EscapeDataString(jobId)}/cancel"), null, cancellation);

    /// <summary>Uploads a file to the pool, unless it holds it already, and returns its sha256.</summary>
    public Task<string> UploadAsync(FileInfo file, CancellationToken cancellation = default) => api.UploadAsync(file, cancellation);

    /// <summary>Downloads a file the pool holds, such as a job's output, and checks its sha256.</summary>
    public Task DownloadAsync(string sha256, FileInfo destination, CancellationToken cancellation = default) => api.DownloadAsync(sha256, destination, cancellation);

    // -----------------------------------------------------------------------------------------------------------------
    // The pool's models. Any key of the pool's patrons reads and adds them: an agent finds it needs a model and adds it.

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
    /// the hub. <paramref name="pathsByRole"/> picks the repository's files, such as { "diffusion": "model.safetensors" }.
    /// The model's licence is the hub's unless <paramref name="version"/> gives one.
    /// </summary>
    public async Task<ModelVersion> AddHuggingFaceModelAsync(string name, string repo, IReadOnlyDictionary<string, string> pathsByRole, NewModelVersion version, string revision = "main", HuggingFace? hub = null, CancellationToken cancellation = default)
    {
        hub ??= new HuggingFace(api.Http);
        var model = await hub.ReadAsync(repo, revision, cancellation);
        var files = await hub.FilesAsync(model, pathsByRole, cancellation);
        return await AddModelVersionAsync(name, version with { Files = files, Licence = version.Licence ?? model.Licence, Source = version.Source ?? $"huggingface:{repo}@{model.Commit}" }, cancellation);
    }

    /// <summary>
    /// Adds a model whose files are only on this machine: hashes them, uploads those the pool lacks to its file store
    /// (in parts when big), and adds the version. <paramref name="filesByRole"/> names them, such as { "diffusion": file }.
    /// </summary>
    public async Task<ModelVersion> AddLocalModelAsync(string name, IReadOnlyDictionary<string, FileInfo> filesByRole, NewModelVersion version, Action<string>? log = null, CancellationToken cancellation = default)
    {
        var files = new List<ModelFile>();
        foreach (var (role, file) in filesByRole)
        {
            log?.Invoke($"Hashing {file.Name} ({file.Length} bytes)…");
            var sha256 = await Api.Sha256Async(file, cancellation);
            log?.Invoke($"Uploading {file.Name}, unless the pool has it…");
            await api.UploadAsync(file, cancellation, sha256);
            files.Add(new ModelFile(role, sha256, file.Length));
        }
        return await AddModelVersionAsync(name, version with { Files = files }, cancellation);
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

    public void Dispose() => ownHttp?.Dispose();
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

/// <summary>The job failed or was cancelled.</summary>
public sealed class JobFailedException(Job job) : Exception(job.State == JobState.Cancelled ? $"The job {job.Id} was cancelled." : $"The job {job.Id} failed: {job.Error?.Message}")
{
    public Job Job { get; } = job;
}

/// <summary>Reading a kind's output.</summary>
public static class JobResults
{
    public static T? OutputAs<T>(this JobResult result) => result.Output is null ? default : result.Output.Deserialize<T>(Wire.Json);
}
