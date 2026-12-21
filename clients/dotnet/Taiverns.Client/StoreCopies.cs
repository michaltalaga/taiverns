#if NET
namespace Taiverns.Client;

/// <summary>
/// The copies of a client's jobs' input files in the pool's store (DESIGN.md, "Files"; CONTEXT.md, decision 79). A job's
/// files go to the store as soon as it is posted, while the client still hands them over directly: once there, the job
/// needs nothing more of the client, which may go. One upload of a file at a time, however many jobs or workers ask for
/// it. It mirrors the npm client's StoreCopies.
/// </summary>
/// <param name="api">The pool's API, whose store takes the files.</param>
/// <param name="stop">Stops every upload: the client disposed.</param>
internal sealed class StoreCopies(Api api, CancellationToken stop)
{
    private readonly Dictionary<string, Task> uploading = [];

    /// <summary>
    /// Copies a job's input files to the store, one after another, until one fails or <paramref name="cancellation"/> is
    /// cancelled. It never throws: at a pool with no store, or a store that failed, the job's files still go directly, and
    /// a worker that can't get them so asks for them in the store again (<see cref="CopyAsync"/>).
    /// </summary>
    public async Task CopyAllAsync(IReadOnlyDictionary<string, FileSource> inputs, CancellationToken cancellation)
    {
        try
        {
            foreach (var (sha256, file) in inputs)
            {
                if (cancellation.IsCancellationRequested) return;
                await CopyAsync(sha256, file);
            }
        }
        // Left to direct transfer, as at a pool with no store.
        catch (Exception error) when (error is TaivernsException or HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>Copies a file to the store, unless it holds it already, or waits for the copy on its way. One that failed goes again when next asked for.</summary>
    public Task CopyAsync(string sha256, FileSource file)
    {
        lock (uploading)
        {
            if (uploading.TryGetValue(sha256, out var going)) return going;
            var upload = UploadAsync(sha256, file);
            // One that ended at once has already let go of its name.
            if (!upload.IsCompleted) uploading[sha256] = upload;
            return upload;
        }
    }

    private async Task UploadAsync(string sha256, FileSource file)
    {
        try { await api.UploadAsync(file, sha256, stop); }
        finally
        {
            lock (uploading) uploading.Remove(sha256);
        }
    }
}
#endif
