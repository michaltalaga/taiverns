using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
#if NET
using Taiverns.Client.Transfer;
#endif

namespace Taiverns.Client;

/// <summary>
/// How a job is to be run. Null fields take the server's defaults: no model, no requirements, batch priority, no timeout,
/// three attempts, the tAIvern's time for a client away. <c>TimeoutSeconds</c>: how long each todo may run; an attempt
/// may run that long for each of the job's todos. <c>ClientAwaySeconds</c>: how long the job waits for this client once it
/// has gone, while only this client has the job's input files or documents (the pool has no store, or the client went
/// before they reached it); the job is then cancelled, with the reason
/// <c>clientAway</c>, rather than wait for ever. From a minute to a week; null for the tAIvern's own setting, or else an hour.
/// <c>Tags</c>: words to find the job by later, such as the project, task or session it is for, where one key posts for
/// several: <see cref="TaivernsClient.ListAsync(IEnumerable{JobState}?, IEnumerable{string}?, CancellationToken)"/> gives
/// the jobs that carry every tag asked for. At most <see cref="JobLimits.MaxTags"/>, each of 1 to <see cref="JobLimits.MaxTagLength"/>
/// characters with no control characters, matched as written.
/// </summary>
public sealed record JobOptions(string? Model = null, Requirements? Requirements = null, Priority? Priority = null, int? TimeoutSeconds = null, int? MaxAttempts = null, string? IdempotencyKey = null, int? ClientAwaySeconds = null, IReadOnlyList<string>? Tags = null);

/// <summary>One todo of a job to post: the kind's own input, any value that serializes to its JSON, or null for none; and its input files.</summary>
public sealed record NewTodo(object? Input = null, IEnumerable<FileInfo>? Files = null);

/// <summary>One todo of a job to post whose input files the pool's store already holds: the kind's own input, or null for none; and its files, by sha256 (<see cref="TaivernsClient.UploadAsync"/>).</summary>
public sealed record UploadedTodo(object? Input = null, IReadOnlyList<string>? Files = null);

/// <summary>
/// A quest giver: posts jobs to one pool (a tAIvern) with a client key of that pool, follows them, and collects their results.
/// The core is untyped, a kind and its JSON; a kind's package of contracts puts typed jobs on top.
/// </summary>
/// <remarks>
/// A job's files, and each todo's input and output, a JSON document, go directly between this client and the worker that
/// runs it, on .NET 10 and up (DESIGN.md, "Files"): the client keeps a job's input files and documents and follows the
/// job until it ends; <see cref="Dispose"/> stops it. The loot arrives in <see cref="LootFolder"/>. When the pool's owner
/// connected a store, the client also copies each job's input files and documents there as soon as it posts the job: once
/// they are there, the job needs nothing more of the client, which may go, and its loot waits in the store. With no store,
/// keep the client, and the files, until the job ends. On .NET Standard they always go through the store, uploaded before
/// the job is posted, so the pool needs one for jobs with an input or files.
/// </remarks>
public sealed class TaivernsClient : IDisposable
{
    private readonly Api api;
    private readonly Following following;
    private readonly HttpClient? ownHttp;
    private readonly CancellationTokenSource stopping = new();
#if NET
    private readonly StoreCopies copies;
#endif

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
        following = new Following(api);
#if NET
        copies = new StoreCopies(api, stopping.Token);
#endif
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
    /// Posts a job of one todo: the kind with its input (any value that serializes to the kind's JSON), and its input files.
    /// On .NET 10 and up the input, a JSON document, and the files go to the worker directly, and to the pool's store when it
    /// has one (see the remarks on <see cref="TaivernsClient"/>); on .NET Standard they are uploaded to the pool's store
    /// first, unless it holds them already. The server keeps only their hashes (CONTEXT.md, decision 55).
    /// </summary>
    public Task<PostedJob> PostAsync(string kind, object? input = null, IEnumerable<FileInfo>? files = null, JobOptions? options = null, CancellationToken cancellation = default) => PostTodosAsync(kind, [new NewTodo(input, files)], options, cancellation);

    /// <summary>
    /// Posts a job of several todos, all of the kind and run with one model version: one worker takes them all, and the
    /// result has one for each (<see cref="PostedJob.ResultsAsync"/>). A job has at most <see cref="JobLimits.MaxTodos"/>
    /// todos, with <see cref="JobLimits.MaxJobFiles"/> input files across them: post more as other jobs. Each todo's input
    /// and files go as <see cref="PostAsync(string, object?, IEnumerable{FileInfo}?, JobOptions?, CancellationToken)"/>'s do.
    /// </summary>
    public async Task<PostedJob> PostTodosAsync(string kind, IEnumerable<NewTodo> todos, JobOptions? options = null, CancellationToken cancellation = default)
    {
        var posted = new List<Todo>();
        var inputs = new Dictionary<string, FileSource>();
        foreach (var todo in todos)
        {
            var hashes = new List<string>();
            foreach (var file in todo.Files ?? [])
            {
                var sha256 = await Api.Sha256Async(file, cancellation);
                hashes.Add(sha256);
                inputs[sha256] = new FileSource(file.Length, file.OpenRead);
            }
            posted.Add(new Todo(DocumentOf(todo.Input, inputs), hashes));
        }
#if !NET
        // With no direct transfer here, the store takes every input.
        foreach (var input in inputs) await api.UploadAsync(input.Value, input.Key, cancellation);
#endif
        return await PostAsync(kind, posted, inputs, options, cancellation);
    }

    /// <summary>
    /// Posts a job of one todo whose input files the pool's store already holds, by sha256 (<see cref="UploadAsync"/>). Its
    /// input goes to the store too, as a JSON document: the job then needs nothing of this client.
    /// </summary>
    public Task<PostedJob> PostUploadedAsync(string kind, object? input, IReadOnlyList<string> files, JobOptions? options = null, CancellationToken cancellation = default) => PostUploadedTodosAsync(kind, [new UploadedTodo(input, files)], options, cancellation);

    /// <summary>
    /// Posts a job of several todos whose input files the pool's store already holds, as <see cref="PostTodosAsync"/> posts
    /// a job of several todos and <see cref="PostUploadedAsync"/> one of a todo: each todo's input goes to the store too,
    /// and the job then needs nothing of this client.
    /// </summary>
    public async Task<PostedJob> PostUploadedTodosAsync(string kind, IEnumerable<UploadedTodo> todos, JobOptions? options = null, CancellationToken cancellation = default)
    {
        var inputs = new Dictionary<string, FileSource>();
        var posted = todos.Select(todo => new Todo(DocumentOf(todo.Input, inputs), todo.Files ?? [])).ToList();
        foreach (var uploaded in inputs) await api.UploadAsync(uploaded.Value, uploaded.Key, cancellation);
        return await PostAsync(kind, posted, inputs, options, cancellation);
    }

    /// <summary>A todo's input as a JSON document, which <paramref name="inputs"/> then holds to hand over; null for none.</summary>
    private static JsonFile? DocumentOf(object? input, Dictionary<string, FileSource> inputs)
    {
        if (input is null) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(input, input.GetType(), Wire.Json);
        var sha256 = Api.Sha256Of(bytes);
        inputs[sha256] = FileSource.Of(bytes);
        return new JsonFile(sha256, bytes.Length);
    }

    private async Task<PostedJob> PostAsync(string kind, IReadOnlyList<Todo> todos, IReadOnlyDictionary<string, FileSource> inputs, JobOptions? options, CancellationToken cancellation)
    {
        options ??= new();
        var request = new PostJobRequest(kind, todos, options.Model, options.Requirements, options.Priority, options.TimeoutSeconds, options.MaxAttempts, options.IdempotencyKey, options.ClientAwaySeconds, options.Tags);
        var job = await api.SendAsync<Job>(HttpMethod.Post, api.PoolPath("/jobs"), request, cancellation);
#if NET
        // Until the job ends, the client serves it: its input files, and its loot.
        if (!job.Ended)
        {
            var server = new JobServer(following, api, copies, job.Id, inputs, LootFolder, Direct);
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
    public IAsyncEnumerable<JobSummary> ListAsync(IEnumerable<JobState>? states = null, CancellationToken cancellation = default) => ListAsync(states, null, cancellation);

    /// <summary>
    /// The jobs of this key's account in the pool, newest first: those in <paramref name="states"/>, or all of them when null,
    /// and of those, the ones that carry every one of <paramref name="tags"/> (<see cref="JobOptions"/>), or any job when null.
    /// It asks for a page at a time, as it goes.
    /// </summary>
    public async IAsyncEnumerable<JobSummary> ListAsync(IEnumerable<JobState>? states, IEnumerable<string>? tags, [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var filter = string.Concat((states ?? []).Distinct().Select(state => $"&state={JsonNamingPolicy.CamelCase.ConvertName(state.ToString())}"))
            + string.Concat((tags ?? []).Distinct().Select(tag => $"&tag={Uri.EscapeDataString(tag)}"));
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

    /// <summary>Downloads a file, such as a job's output: from the <see cref="LootFolder"/> if it arrived there directly, else from the pool's store; either way it checks its sha256. A file the store deleted once its time was over (<see cref="Job.KeptUntil"/>) is refused as <c>gone</c>.</summary>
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

    /// <summary>A todo's output document: from the <see cref="LootFolder"/> if it arrived there directly, else from the pool's store, into the loot folder.</summary>
    internal async Task<OutputDocument> ReadDocumentAsync(JsonFile document, CancellationToken cancellation)
    {
        var arrived = new FileInfo(Path.Combine(LootFolder.FullName, document.Sha256));
        if (!IsSha256(document.Sha256)) throw new ArgumentException($"{document.Sha256} isn't a sha256.", nameof(document));
        if (!arrived.Exists) await api.DownloadAsync(document.Sha256, arrived, cancellation);
        using var stream = arrived.OpenRead();
        return (await JsonSerializer.DeserializeAsync<OutputDocument>(stream, Wire.Json, cancellation))!;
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

    /// <summary>
    /// The job's events, from its state now to its end. They come over the client's one connection to the pool, shared by
    /// all the jobs it follows (CONTEXT.md, decision 18). Should it drop, the client follows the job again, from its state then.
    /// </summary>
    public async IAsyncEnumerable<JobEvent> EventsAsync(string jobId, [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var follower = new EventFollower();
        using var leaving = following.Follow(jobId, follower);
        while (true)
        {
            var told = await follower.Heard.NextAsync(cancellation);
            if (told.Event is { } received)
            {
                yield return received;
                if (received is JobEndEvent) yield break;
                continue;
            }
            // The server says nothing of why it refused; the job itself does: no such job, or a key that may not see it.
            await GetAsync(jobId, cancellation);
            if (told.ConnectFailed is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            throw new TaivernsException(System.Net.HttpStatusCode.NotFound, told.Refusal!.Code, told.Refusal.Message);
        }
    }

    /// <summary>What <see cref="EventsAsync"/> was told: an event, the server's refusal of the job, or a connection that failed.</summary>
    private sealed record EventTold(JobEvent? Event, ErrorBody? Refusal, Exception? ConnectFailed);

    private sealed class EventFollower : IFollower
    {
        public Told<EventTold> Heard { get; } = new();

        public bool Serve => false;

        public void Told(string type, JsonObject message, string text)
        {
            if (type is "state" or "progress" or "end") Heard.Push(new(JsonSerializer.Deserialize<JobEvent>(text, Wire.Json), null, null));
            else if (type == "error") Heard.Push(new(null, new ErrorBody(Following.Text(message, "code") ?? "notFound", Following.Text(message, "message") ?? "The server refused to follow the job."), null));
        }

        public void ConnectFailed(Exception error) => Heard.Push(new(null, null, error));
    }

    /// <summary>Stops serving the jobs this client posted and copying their files to the store, and lets go of its connections.</summary>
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

    /// <summary>
    /// Waits for a job of one todo to end, and reads its result: its output, with the seed and settings it ran with, and its
    /// output files by sha256. A <see cref="JobFailedException"/> if it failed or was cancelled. A job of several todos is
    /// read with <see cref="ResultsAsync"/>.
    /// </summary>
    public async Task<TodoOutput> ResultAsync(CancellationToken cancellation = default)
    {
        if (Job.Todos.Count != 1) throw new InvalidOperationException($"The job {Id} has {Job.Todos.Count} todos: read them with ResultsAsync.");
        await EndedAsync(cancellation);
        if (Job.State != JobState.Succeeded) throw new JobFailedException(Job);
        var todo = (await ResultsAsync(cancellation))[0];
        // A job of one todo that failed failed as a whole.
        return todo.Error is null ? todo : throw new JobFailedException(Job);
    }

    /// <summary>Waits for a job of one todo to end, and reads its output as <typeparamref name="T"/>.</summary>
    public async Task<T> ResultAsync<T>(CancellationToken cancellation = default) => (await ResultAsync(cancellation)).OutputAs<T>()!;

    /// <summary>
    /// Waits for the job to end, and reads each todo's result, in their order: its output, with the seed and settings it ran
    /// with, and its output files by sha256; or, for a todo that failed, its error. A <see cref="JobFailedException"/> if the
    /// job failed as a whole, or was cancelled, with no result: every todo failing gives the result still.
    /// </summary>
    public async Task<IReadOnlyList<TodoOutput>> ResultsAsync(CancellationToken cancellation = default)
    {
        await EndedAsync(cancellation);
        if (Job.Result is not { } result) throw new JobFailedException(Job);
        var read = new List<TodoOutput>();
        foreach (var todo in result.Todos)
        {
            if (todo.Error is not null) read.Add(new TodoOutput(null, null, null, [], todo.Error));
            else if (todo.Output is null) read.Add(new TodoOutput(null, null, null, todo.Files, null));
            else
            {
                var document = await client.ReadDocumentAsync(todo.Output, cancellation);
                read.Add(new TodoOutput(document.Output, document.Seed, document.Parameters, todo.Files, null));
            }
        }
        return read;
    }

    private async Task EndedAsync(CancellationToken cancellation)
    {
        if (!Job.Ended) await foreach (var received in client.EventsAsync(Id, cancellation)) if (received is JobEndEvent end) Job = end.Job;
    }

    public async Task CancelAsync(CancellationToken cancellation = default) => Job = await client.CancelAsync(Id, cancellation);

    public async Task<Job> RefreshAsync(CancellationToken cancellation = default) => Job = await client.GetAsync(Id, cancellation);
}

/// <summary>The job failed or was cancelled: its <see cref="Job.Error"/> says why it failed, or why the server cancelled it.</summary>
public sealed class JobFailedException(Job job) : Exception(job.State != JobState.Cancelled ? $"The job {job.Id} failed: {job.Error?.Message}" : job.Error is null ? $"The job {job.Id} was cancelled." : $"The job {job.Id} was cancelled: {job.Error.Message}")
{
    public Job Job { get; } = job;
}
