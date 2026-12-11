using System.Net;
using System.Security.Cryptography;
using Taiverns.Client;

namespace Taiverns.Worker.Tests;

public sealed class DownloadTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-download-");
    private readonly byte[] bytes = Enumerable.Range(0, 100_000).Select(index => (byte)(index * 7 % 251)).ToArray();
    private static readonly DownloadRetries Quick = new(3, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(4));

    public void Dispose() => folder.Delete(recursive: true);

    private string Sha256 => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private FileInfo Destination => new(Path.Combine(folder.FullName, "file.bin"));

    private static Func<HttpRequestMessage> Get => () => new HttpRequestMessage(HttpMethod.Get, "https://files.example/file.bin");

    private static long? RangeFrom(HttpRequestMessage request) => request.Headers.Range?.Ranges.Single().From;

    /// <summary>A server holding the bytes that honours a Range, and whose answers end, or go silent, as <paramref name="cut"/> says for each try.</summary>
    private FakeServer Serving(Func<int, Cut> cut)
    {
        var tries = 0;
        return new FakeServer(request =>
        {
            var from = (int)(RangeFrom(request) ?? 0);
            var rest = bytes[from..];
            var how = cut(tries++);
            Stream body = how.After is { } after && after < rest.Length ? new CutStream(rest[..after], how.Silent) : new MemoryStream(rest);
            return new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(body) };
        });
    }

    /// <summary>How a try's answer ends: whole when <see cref="After"/> is null, else broken off, or gone silent, after that many bytes.</summary>
    private sealed record Cut(int? After, bool Silent = false)
    {
        public static Cut Whole { get; } = new(After: null);
    }

    [Fact]
    public async Task A_download_that_breaks_off_goes_on_from_where_it_stopped()
    {
        var server = Serving(attempt => attempt == 0 ? new Cut(40_000) : Cut.Whole);

        await Downloads.FetchAsync(new HttpClient(server), Get, Sha256, Destination, CancellationToken.None, retries: Quick);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(Destination.FullName));
        Assert.Equal([null, 40_000L], server.Requests.Select(RangeFrom));
    }

    [Fact]
    public async Task The_destination_given_says_the_file_is_there_once_it_has_come_whatever_it_said_before()
    {
        var server = Serving(_ => Cut.Whole);
        var source = new FileInfo(Path.Combine(folder.FullName, "source.bin"));
        await File.WriteAllBytesAsync(source.FullName, bytes);

        foreach (var fetch in new Func<FileInfo, Task>[]
        {
            destination => Downloads.FetchAsync(new HttpClient(server), Get, Sha256, destination, CancellationToken.None, retries: Quick),
            destination => Downloads.FetchAsync(source, Sha256, destination, CancellationToken.None),
        })
        {
            foreach (var there in new[] { false, true })
            {
                var destination = Destination;
                if (there) await File.WriteAllTextAsync(destination.FullName, "what was there");
                else destination.Delete();
                Assert.Equal(there, destination.Exists);

                await fetch(destination);

                Assert.True(destination.Exists);
                Assert.Equal(bytes.Length, destination.Length);
                destination.MoveTo(Path.Combine(folder.FullName, "moved.bin"), overwrite: true);
            }
        }
    }

    [Fact]
    public async Task A_download_that_goes_silent_is_taken_as_broken_and_goes_on()
    {
        var server = Serving(attempt => attempt == 0 ? new Cut(30_000, Silent: true) : Cut.Whole);

        await Downloads.FetchAsync(new HttpClient(server), Get, Sha256, Destination, CancellationToken.None, retries: Quick);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(Destination.FullName));
        Assert.Equal([null, 30_000L], server.Requests.Select(RangeFrom));
    }

    [Fact]
    public async Task Each_try_that_brings_bytes_starts_the_count_of_tries_again()
    {
        // Every answer breaks off after a tenth of the file: more tries than Quick allows in a row, but each brings bytes.
        var server = Serving(_ => new Cut(bytes.Length / 10));

        await Downloads.FetchAsync(new HttpClient(server), Get, Sha256, Destination, CancellationToken.None, retries: Quick);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(Destination.FullName));
        Assert.True(server.Requests.Count > Quick.Tries);
    }

    [Fact]
    public async Task A_server_that_keeps_failing_is_given_up_after_the_tries_in_a_row_that_brought_nothing()
    {
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var error = await Assert.ThrowsAsync<TaivernsException>(() => Downloads.FetchAsync(new HttpClient(server), Get, Sha256, Destination, CancellationToken.None, retries: Quick));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
        Assert.Equal(Quick.Tries, server.Requests.Count);
    }

    [Fact]
    public async Task A_connection_that_keeps_going_silent_is_given_up_as_stalled()
    {
        var server = Serving(_ => new Cut(0, Silent: true));

        await Assert.ThrowsAsync<IOException>(() => Downloads.FetchAsync(new HttpClient(server), Get, Sha256, Destination, CancellationToken.None, retries: Quick));

        Assert.Equal(Quick.Tries, server.Requests.Count);
    }

    [Fact]
    public async Task A_refusal_is_not_tried_again()
    {
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        await Assert.ThrowsAsync<TaivernsException>(() => Downloads.FetchAsync(new HttpClient(server), Get, Sha256, Destination, CancellationToken.None, retries: Quick));

        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Stopping_ends_the_download_at_once_and_keeps_its_bytes_for_the_next()
    {
        using var stop = new CancellationTokenSource();
        var server = Serving(_ => new Cut(25_000, Silent: true));
        var fetching = Downloads.FetchAsync(new HttpClient(server), Get, Sha256, Destination, stop.Token, progress: bytes => { if (bytes >= 25_000) stop.Cancel(); }, retries: DownloadRetries.Default);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetching);

        Assert.Single(server.Requests);
        Assert.Equal(25_000, new FileInfo(Destination.FullName + ".partial").Length);
    }

    [Fact]
    public void The_wait_between_tries_doubles_up_to_the_longest()
    {
        var retries = new DownloadRetries(10, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8));

        Assert.Equal([1, 2, 4, 8, 8, 8], Enumerable.Range(1, 6).Select(silent => retries.WaitAfter(silent).TotalSeconds));
    }

    /// <summary>A stream of some bytes that, once they are read, breaks off as a reset connection does, or goes silent until the read is cancelled.</summary>
    private sealed class CutStream(byte[] bytes, bool silent) : Stream
    {
        private int at;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => at; set => throw new NotSupportedException(); }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (at < bytes.Length)
            {
                var read = Math.Min(count, bytes.Length - at);
                Array.Copy(bytes, at, buffer, offset, read);
                at += read;
                return read;
            }
            if (silent) await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new IOException("The connection was reset.");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var array = new byte[buffer.Length];
            return new ValueTask<int>(ReadAsync(array, 0, array.Length, cancellationToken).ContinueWith(read =>
            {
                array.AsSpan(0, read.Result).CopyTo(buffer.Span);
                return read.Result;
            }, cancellationToken, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
