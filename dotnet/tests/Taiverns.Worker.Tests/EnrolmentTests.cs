using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taiverns.Client;

namespace Taiverns.Worker.Tests;

public sealed class EnrolmentTests : IDisposable
{
    private static readonly Uri Server = new("https://taiverns.example");
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-enrolment-");

    public void Dispose() => folder.Delete(recursive: true);

    [Fact]
    public void A_join_link_gives_the_server_it_came_from_and_its_code()
    {
        var code = "a-code_with-its+own=letters";
        var parsed = Enrolment.ParseJoinLink($"  {Server}some/page/#/join/{Uri.EscapeDataString(code)}\n");

        Assert.Equal((Server, code), parsed);
        Assert.Equal(new Uri("http://127.0.0.1:8798"), Enrolment.ParseJoinLink($"http://127.0.0.1:8798/#/join/{code}")?.Server);
    }

    [Theory]
    [InlineData("https://taiverns.example/")]
    [InlineData("https://taiverns.example/#/pools/a-pool")]
    [InlineData("https://taiverns.example/#/join/")]
    [InlineData("https://taiverns.example/#/join/a/b")]
    [InlineData("ftp://taiverns.example/#/join/a-code")]
    [InlineData("taiverns.example/#/join/a-code")]
    [InlineData("a-code")]
    public void Anything_else_is_no_join_link(string text) => Assert.Null(Enrolment.ParseJoinLink(text));

    [Fact]
    public void A_saved_worker_comes_back_as_it_was_kept_and_a_new_one_replaces_it()
    {
        var file = new FileInfo(Path.Combine(folder.FullName, "taiverns", "worker.json"));
        Assert.Null(SavedWorker.Load(file));

        new SavedWorker(Server, "the first key", ["a pool"]).Save(file);
        var second = new SavedWorker(new Uri("https://another.example"), "the second key", ["a pool", "another pool"]);
        second.Save(file);

        var loaded = SavedWorker.Load(file)!;
        Assert.Equal((second.Server, second.Key), (loaded.Server, loaded.Key));
        Assert.Equal(second.Pools, loaded.Pools);
        Assert.Equal([file.Name], file.Directory!.GetFiles().Select(each => each.Name));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file.FullName));
    }

    [Fact]
    public void A_server_is_the_same_whatever_its_path_or_the_case_of_its_host()
    {
        Assert.True(SavedWorker.SameServer(Server, new Uri("HTTPS://Taiverns.Example/#/join/a-code")));
        Assert.False(SavedWorker.SameServer(Server, new Uri("http://taiverns.example")));
        Assert.False(SavedWorker.SameServer(Server, new Uri("https://taiverns.example:8443")));
    }

    [Fact]
    public async Task Joining_trades_the_code_and_the_machines_name_for_its_key_and_pools()
    {
        var (code, machine, secret, pools) = ("the link's code", "the attic PC", "the worker key", new[] { "the pool" });
        JsonNode? sent = null;
        var fake = new FakeServer(request =>
        {
            sent = JsonNode.Parse(request.Content!.ReadAsStringAsync().Result);
            return Json(HttpStatusCode.Created, new { key = new { secret }, pools });
        });

        var joined = await Enrolment.JoinAsync(new HttpClient(fake), Server, code, machine, CancellationToken.None);

        var request = Assert.Single(fake.Requests);
        Assert.Equal((HttpMethod.Post, Server), (request.Method, new Uri(request.RequestUri!.GetLeftPart(UriPartial.Authority))));
        Assert.Null(request.Headers.Authorization);
        Assert.Equal((code, machine), (sent!["code"]!.GetValue<string>(), sent["machine"]!.GetValue<string>()));
        Assert.Equal((Server, secret), (joined.Server, joined.Key));
        Assert.Equal(pools, joined.Pools);
    }

    [Fact]
    public async Task A_refused_join_link_says_why()
    {
        var message = "No join link has that code: it may have been used, revoked or expired.";
        var fake = new FakeServer(_ => Json(HttpStatusCode.NotFound, new { error = new { code = "notFound", message } }));

        var refused = await Assert.ThrowsAsync<TaivernsException>(() => Enrolment.JoinAsync(new HttpClient(fake), Server, "a code", "a machine", CancellationToken.None));

        Assert.Equal((HttpStatusCode.NotFound, message), (refused.Status, refused.Message));
    }

    [Fact]
    public async Task Pairing_shows_the_code_then_asks_with_the_secret_until_approved_through_a_server_that_fails_for_a_while()
    {
        var pairing = new NewPairing("the pairing", "ABCD-EFGH", "the pairing's secret", DateTimeOffset.UtcNow.AddMinutes(15));
        var (secret, pools) = ("the worker key", new[] { "a pool", "another pool" });
        var answers = new Queue<Func<HttpResponseMessage>>([
            () => Json(HttpStatusCode.Created, pairing),
            () => Json(HttpStatusCode.OK, new { state = "waiting", expiresAt = pairing.ExpiresAt }),
            () => throw new HttpRequestException("The network is down for a moment."),
            () => new HttpResponseMessage(HttpStatusCode.BadGateway),
            () => Json(HttpStatusCode.OK, new { state = "approved", key = new { secret }, pools }),
        ]);
        var fake = new FakeServer(_ => answers.Dequeue()());
        var shown = new List<NewPairing>();

        var paired = await Enrolment.PairAsync(new HttpClient(fake), Server, "a machine", pairing =>
        {
            shown.Add(pairing);
            return Task.CompletedTask;
        }, TimeSpan.Zero, CancellationToken.None);

        Assert.Equal([pairing], shown);
        Assert.Empty(answers);
        Assert.Equal((Server, secret), (paired.Server, paired.Key));
        Assert.Equal(pools, paired.Pools);
        Assert.All(fake.Requests.Skip(1), request => Assert.Equal((HttpMethod.Get, pairing.Secret), (request.Method, request.Headers.Authorization?.Parameter)));
    }

    [Fact]
    public async Task A_pairing_that_expires_unapproved_ends_the_wait()
    {
        var pairing = new NewPairing("the pairing", "ABCD-EFGH", "the pairing's secret", DateTimeOffset.UtcNow.AddMinutes(15));
        var answers = new Queue<HttpResponseMessage>([Json(HttpStatusCode.Created, pairing), Json(HttpStatusCode.OK, new { state = "waiting", expiresAt = pairing.ExpiresAt }), Json(HttpStatusCode.OK, new { state = "expired" })]);
        var fake = new FakeServer(_ => answers.Dequeue());

        await Assert.ThrowsAsync<TimeoutException>(() => Enrolment.PairAsync(new HttpClient(fake), Server, "a machine", _ => Task.CompletedTask, TimeSpan.Zero, CancellationToken.None));
        Assert.Empty(answers);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body, body.GetType(), options: Wire.Json) };
}
