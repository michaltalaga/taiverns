using System.Net;
using System.Text;
using Taiverns.Client;

namespace Taiverns.Worker.Tests;

/// <summary>
/// The connection string: the one value a quest giver needs. @taiverns/client's tests (clients/npm/test/connection-string.test.ts)
/// take the same strings and refuse the same ones, read with the code the dashboard makes them with.
/// </summary>
public sealed class ConnectionStringTests
{
    private const string Key = "taiverns_Ab3-x_Yz09-QWERTYuiop_asdfghjklZXCVbnm1234567";
    private const string Pool = "0b5c1f0e-1111-4222-8333-944445555666";

    /// <summary>Servers as their scheme, host and port.</summary>
    public static TheoryData<string, string, string> Servers => new()
    {
        { "https", "taiverns.example", "" },
        { "http", "localhost", ":8787" },
        { "http", "127.0.0.1", ":8787" },
        { "http", "[::1]", ":8787" },
        { "https", "my-taiverns.example", ":8443" },
        { "https", "Taiverns.EXAMPLE", "" },
        { "https", "taiverns.example", ":443" },
        { "http", "taiverns.example", ":80" },
    };

    /// <summary>Strings that are not connection strings, each wrong in one way.</summary>
    public static TheoryData<string> Refused => new()
    {
        "",
        " \t\r\n",
        Key,
        $"https://taiverns.example/pools/{Pool}",
        $"ftp://{Key}@taiverns.example/pools/{Pool}",
        $"HTTPS://{Key}@taiverns.example/pools/{Pool}",
        $"https//{Key}@taiverns.example/pools/{Pool}",
        $"https://{Key}:a-password@taiverns.example/pools/{Pool}",
        $"https://{Key}@taiverns.example",
        $"https://{Key}@taiverns.example/",
        $"https://{Key}@taiverns.example/pools",
        $"https://{Key}@taiverns.example/pools/",
        $"https://{Key}@taiverns.example/pool/{Pool}",
        $"https://{Key}@taiverns.example/pools/{Pool}/jobs",
        $"https://{Key}@taiverns.example/pools/{Pool}?a=1",
        $"https://{Key}@taiverns.example/pools/{Pool}#a",
        $"https://{Key}@taiverns.example/pools/..",
        $"https://{Key}@taiverns.example/pools/a%20pool",
        $"https://{Key}@taiverns.example/pools/a pool",
        $"https://{Key}%41@taiverns.example/pools/{Pool}",
        $"https://@taiverns.example/pools/{Pool}",
        $"https://{Key}@@taiverns.example/pools/{Pool}",
        $"https://{Key}@/pools/{Pool}",
        $"https://{Key}@-taiverns.example/pools/{Pool}",
        $"https://{Key}@taiverns..example/pools/{Pool}",
        $"https://{Key}@taiverns.example:0/pools/{Pool}",
        $"https://{Key}@taiverns.example:65536/pools/{Pool}",
        $"https://{Key}@taiverns.example:/pools/{Pool}",
        $"https://{Key}@taiverns.example/pools/{Pool}\nhttps://{Key}@taiverns.example/pools/{Pool}",
    };

    [Theory]
    [MemberData(nameof(Servers))]
    public void A_connection_string_names_the_server_by_its_origin_the_pool_and_the_key_it_was_made_of(string scheme, string host, string port)
    {
        var parsed = ConnectionString.Parse($"{scheme}://{Key}@{host}{port}/pools/{Pool}");

        Assert.Equal((new Uri(new Uri($"{scheme}://{host}{port}").GetLeftPart(UriPartial.Authority)), Pool, Key), (parsed.Server, parsed.Pool, parsed.Key));
        Assert.Equal(parsed.Server.GetLeftPart(UriPartial.Authority), parsed.Server.ToString().TrimEnd('/'));
    }

    [Theory]
    [InlineData("a.key~with-every_mark", "a.pool~with-every_mark")]
    [InlineData("K", "p")]
    public void A_connection_string_takes_any_key_and_pool_written_in_URL_characters_that_need_no_escaping(string key, string pool)
    {
        var parsed = ConnectionString.Parse($"https://{key}@taiverns.example/pools/{pool}");

        Assert.Equal((pool, key), (parsed.Pool, parsed.Key));
    }

    [Fact]
    public void A_connection_string_leaves_out_spaces_tabs_and_line_ends_around_it_and_a_slash_after_the_pool()
    {
        var text = $"https://{Key}@taiverns.example/pools/{Pool}";
        var parsed = ConnectionString.Parse($" \t{text}/\r\n");
        var plain = ConnectionString.Parse(text);

        Assert.Equal((plain.Server, plain.Pool, plain.Key), (parsed.Server, parsed.Pool, parsed.Key));
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void Anything_else_is_refused_and_never_repeated_since_it_holds_the_key(string text)
    {
        var failure = Assert.Throws<FormatException>(() => ConnectionString.Parse(text));

        Assert.DoesNotContain(Key, failure.Message);
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public void A_connection_string_is_made_of_a_servers_origin_a_pool_and_a_key_and_read_back_as_them(string scheme, string host, string port)
    {
        var server = new Uri($"{scheme}://{host}{port}");

        var parsed = ConnectionString.Parse(ConnectionString.Make(server, Pool, Key));

        Assert.Equal((server, Pool, Key), (parsed.Server, parsed.Pool, parsed.Key));
    }

    [Fact]
    public async Task A_client_given_a_connection_string_calls_its_server_about_its_pool_with_its_key()
    {
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error":{"code":"notFound","message":"No such job."}}""", Encoding.UTF8, "application/json") });
        using var http = new HttpClient(server);
        using var client = new TaivernsClient($"http://{Key}@taiverns.test:8787/pools/{Pool}", http);

        await Assert.ThrowsAsync<TaivernsException>(() => client.GetAsync("job-1"));

        Assert.Equal((new Uri("http://taiverns.test:8787"), Pool), (client.Server, client.Pool));
        var request = Assert.Single(server.Requests);
        Assert.Equal(new Uri($"http://taiverns.test:8787/pools/{Pool}/jobs/job-1"), request.RequestUri);
        Assert.Equal(("Bearer", Key), (request.Headers.Authorization?.Scheme, request.Headers.Authorization?.Parameter));
    }

    [Fact]
    public void A_client_given_none_reads_it_from_its_environment_variable_and_without_one_says_to_set_it()
    {
        var before = Environment.GetEnvironmentVariable(TaivernsClient.ConnectionStringVariable);
        try
        {
            Environment.SetEnvironmentVariable(TaivernsClient.ConnectionStringVariable, $"http://{Key}@taiverns.test/pools/{Pool}");
            using (var client = new TaivernsClient()) Assert.Equal((new Uri("http://taiverns.test"), Pool), (client.Server, client.Pool));

            Environment.SetEnvironmentVariable(TaivernsClient.ConnectionStringVariable, null);
            Assert.Contains(TaivernsClient.ConnectionStringVariable, Assert.Throws<InvalidOperationException>(() => new TaivernsClient()).Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TaivernsClient.ConnectionStringVariable, before);
        }
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_client_refuses_a_connection_string_that_isnt_one_before_it_calls_anything(string text)
    {
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var http = new HttpClient(server);

        Assert.Throws<FormatException>(() => new TaivernsClient(text, http));
        Assert.Empty(server.Requests);
    }
}
