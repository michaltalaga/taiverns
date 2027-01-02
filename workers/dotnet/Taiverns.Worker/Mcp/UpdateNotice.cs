namespace Taiverns.Worker.Mcp;

/// <summary>
/// What taiverns mcp tells an agent once a newer taiverns is out (CONTEXT.md, decision 91): the kinds, the plugins and the
/// models suggested are built into the program, so an old one doesn't know what it lacks. <paramref name="running"/> is the
/// version that runs.
/// </summary>
internal sealed class UpdateNotice(IReleases releases, string running)
{
    /// <summary>The version of a build that isn't a release's, such as a developer's own, which no release is newer than.</summary>
    private static readonly Version Unreleased = new(0, 0, 0);

    /// <summary>What to tell the agent; null where the newest release runs, or none could be asked for.</summary>
    public async Task<string?> WordsAsync(CancellationToken cancellation)
    {
        if (!Version.TryParse(running, out var version) || version == Unreleased) return null;
        if (await releases.NewestAsync(cancellation) is not { } newest || newest <= version) return null;
        return $"taiverns {running} runs here, and {newest} is out: it may know kinds of job, plugins and models that this one doesn't. Before you tell the user that tAIverns can't do something, ask them to update taiverns where you reach it, with dotnet tool update -g Taiverns.Worker or the program from {NuGetReleases.Downloads}, and to start taiverns mcp again if it runs as a server.";
    }
}
