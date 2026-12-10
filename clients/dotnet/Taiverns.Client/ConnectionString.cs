using System.Globalization;
using System.Text.RegularExpressions;

namespace Taiverns.Client;

/// <summary>
/// A quest giver's connection string: the one value a project needs to post to a tAIvern, a URL with the key as its user,
/// <c>https://&lt;key&gt;@taiverns.example/pools/&lt;pool&gt;</c> (CONTEXT.md, decision 47). The dashboard makes it, and
/// @taiverns/client reads it, with server/shared's connection-string.ts; this reads it by the same rules, so that both
/// clients take exactly the same strings.
/// </summary>
/// <remarks>
/// The rules are strict: http or https; a key and a pool of URL characters that need no escaping; a host name, an IPv4
/// address or an IPv6 one in brackets, and a port; and the path /pools/&lt;pool&gt;, with nothing after it. Spaces, tabs
/// and line ends around it are dropped. An error never repeats the string, since it holds the key; nor does
/// <see cref="object.ToString"/>.
/// </remarks>
internal sealed class ConnectionString
{
    private const string Label = "[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?";
    private const string Shape = "https://<key>@<server>/pools/<tAIvern id>";
    private static readonly Regex Pattern = new($@"^(https?)://([A-Za-z0-9._~-]+)@((?:{Label})(?:\.{Label})*|\[[0-9A-Fa-f:.]+\])(?::([0-9]{{1,5}}))?/pools/([A-Za-z0-9_~-][A-Za-z0-9._~-]*)/?\z", RegexOptions.CultureInvariant);
    private static readonly char[] Around = [' ', '\t', '\r', '\n'];

    private ConnectionString(Uri server, string pool, string key)
    {
        Server = server;
        Pool = pool;
        Key = key;
    }

    /// <summary>The server, by its origin.</summary>
    public Uri Server { get; }

    public string Pool { get; }

    public string Key { get; }

    /// <summary>Reads a connection string, or throws a <see cref="FormatException"/> that says what is wrong with it, without repeating it.</summary>
    public static ConnectionString Parse(string text)
    {
        var trimmed = text.Trim(Around);
        var match = Pattern.Match(trimmed);
        if (!match.Success) throw Refusal(Problem(trimmed));
        var scheme = match.Groups[1].Value;
        int? port = match.Groups[4].Success ? int.Parse(match.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture) : null;
        if (port is 0 or > 65535) throw Refusal("has a port that doesn't exist, which is 1 to 65535");
        var defaultPort = scheme == "https" ? 443 : 80;
        var server = $"{scheme}://{match.Groups[3].Value.ToLowerInvariant()}{(port is null || port == defaultPort ? "" : $":{port}")}";
        return new ConnectionString(new Uri(server), match.Groups[5].Value, match.Groups[2].Value);
    }

    /// <summary>The connection string of a pool on a server, by its origin, for a key. It throws if they make no string that <see cref="Parse"/> reads back.</summary>
    public static string Make(Uri server, string pool, string key)
    {
        var text = $"{server.Scheme}://{key}@{server.Authority}/pools/{pool}";
        Parse(text);
        return text;
    }

    /// <summary>The connection string in the environment variable <see cref="TaivernsClient.ConnectionStringVariable"/>, read.</summary>
    public static ConnectionString FromEnvironment() => Environment.GetEnvironmentVariable(TaivernsClient.ConnectionStringVariable) is { Length: > 0 } text ? Parse(text) : throw new InvalidOperationException($"Set {TaivernsClient.ConnectionStringVariable} to the tAIvern's connection string, which the dashboard gives when it makes a quest giver key, or give the client one.");

    private static FormatException Refusal(string problem) => new($"The connection string {problem}. It is {Shape}, as the dashboard gives it when it makes a quest giver key.");

    /// <summary>Why a string isn't a connection string, in a few words, never quoting it.</summary>
    private static string Problem(string text)
    {
        if (text.Length == 0) return "is empty";
        var scheme = Regex.Match(text, "^([A-Za-z][A-Za-z0-9+.-]*)://", RegexOptions.CultureInvariant);
        if (!scheme.Success || (scheme.Groups[1].Value != "https" && scheme.Groups[1].Value != "http")) return "doesn't start with https:// (or http://)";
        var afterScheme = text.Substring(scheme.Length);
        var authority = afterScheme.Split('/', '?', '#')[0];
        var at = authority.LastIndexOf('@');
        if (at < 0) return "has no key: it goes before the server, followed by @";
        if (authority.Substring(0, at).IndexOf(':') >= 0) return "has a password, which it never has: the key alone goes before the @";
        if (!Regex.IsMatch(afterScheme.Substring(authority.Length), @"^/pools/[^/?#]+/?\z", RegexOptions.CultureInvariant)) return "doesn't end in /pools/<tAIvern id>, with nothing after it";
        return "has a key, a server or a tAIvern id with a character it can't have";
    }
}
