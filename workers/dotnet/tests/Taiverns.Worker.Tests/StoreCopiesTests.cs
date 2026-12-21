using System.Net;
using System.Net.Http.Json;
using System.Text;
using Taiverns.Client;

namespace Taiverns.Worker.Tests;

public sealed class StoreCopiesTests
{
    private static readonly FileSource File = FileSource.Of([1, 2, 3]);
    private static readonly string Sha256 = Api.Sha256Of([1, 2, 3]);

    /// <summary>A pool whose answers come from <paramref name="answer"/>, counting the asks to upload and the parts sent.</summary>
    private sealed class Pool(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public int Asked;
        public int Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Interlocked.Increment(ref request.RequestUri!.Host == "bucket.test" ? ref Sent : ref Asked);
            return answer(request);
        }
    }

    private static StoreCopies CopiesTo(Pool pool) => new(new Api(new Uri("https://taiverns.example"), "my-pool", "my-key", new HttpClient(pool)), CancellationToken.None);

    /// <summary>A store's plan for the file in one part, to the bucket.</summary>
    private static HttpResponseMessage Plan() => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new UploadResponse(Sha256, false, new UploadPlan([new UploadPart("PUT", new Uri("https://bucket.test/part/1"), new Dictionary<string, string>(), 0, File.Size)], null, DateTimeOffset.UtcNow.AddHours(1))), options: Wire.Json),
    };

    private static HttpResponseMessage NoStore() => new(HttpStatusCode.Conflict) { Content = new StringContent("""{"error":{"code":"noStore","message":"The pool has no store."}}""", Encoding.UTF8, "application/json") };

    [Fact]
    public async Task A_file_two_jobs_name_goes_up_once_while_its_upload_is_on_its_way()
    {
        var release = new TaskCompletionSource();
        var pool = new Pool(async request =>
        {
            if (request.RequestUri!.Host != "bucket.test") return Plan();
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var copies = CopiesTo(pool);

        var first = copies.CopyAsync(Sha256, File);
        var second = copies.CopyAsync(Sha256, File);
        release.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal((1, 1), (pool.Asked, pool.Sent));
    }

    [Fact]
    public async Task A_copy_that_failed_goes_again_when_next_asked_for()
    {
        var asks = 0;
        var pool = new Pool(request => Task.FromResult(request.RequestUri!.Host == "bucket.test" ? new HttpResponseMessage(HttpStatusCode.OK) : ++asks == 1 ? NoStore() : Plan()));
        var copies = CopiesTo(pool);

        await Assert.ThrowsAsync<TaivernsException>(() => copies.CopyAsync(Sha256, File));
        await copies.CopyAsync(Sha256, File);

        Assert.Equal((2, 1), (pool.Asked, pool.Sent));
    }

    [Fact]
    public async Task Copying_a_jobs_files_stops_quietly_at_a_pool_with_no_store()
    {
        var pool = new Pool(_ => Task.FromResult(NoStore()));
        var inputs = new Dictionary<string, FileSource> { [Sha256] = File, [Api.Sha256Of([4, 5])] = FileSource.Of([4, 5]) };

        await CopiesTo(pool).CopyAllAsync(inputs, CancellationToken.None);

        Assert.Equal((1, 0), (pool.Asked, pool.Sent));
    }
}
