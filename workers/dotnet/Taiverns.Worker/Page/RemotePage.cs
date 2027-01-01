using Taiverns.Client;

namespace Taiverns.Worker.Page;

/// <summary>
/// The peon's page, open on the dashboard by the peon's own user (CONTEXT.md, decision 84): the server passes on what it
/// asks over the peon's connection, and the answer goes back over HTTP, as a job's outcome does, so that a big one, such as a
/// picture, never holds up the connection's heartbeats.
/// </summary>
internal sealed class RemotePage(IPageAnswers page)
{
    /// <summary>How long an answer may take: the server waits a little longer, <c>pageAnswerMs</c>.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(25);

    /// <summary>The most bytes an answer may carry: the server takes them as base64 in JSON, up to <c>maxPageAnswerLength</c>.</summary>
    public const int MostBytes = 11 << 20;

    private const int TooSlow = 504, TooLarge = 413;

    /// <summary>Answers one request. An answer the server no longer waits for, or that can't reach it, is dropped: the page asks again.</summary>
    public async Task AnswerAsync(Api api, string workerId, PageRequestMessage asked, CancellationToken stop)
    {
        var answer = await AnswerInTimeAsync(asked, stop);
        try { await api.SendAsync<object>(HttpMethod.Post, api.PoolPath($"/workers/{Uri.EscapeDataString(workerId)}/page/{Uri.EscapeDataString(asked.Id)}"), answer, stop); }
        catch (Exception error) when (error is TaivernsException or HttpRequestException or OperationCanceledException) { }
    }

    private async Task<PageAnswer> AnswerInTimeAsync(PageRequestMessage asked, CancellationToken stop)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(stop);
        patience.CancelAfter(Patience);
        try
        {
            var answer = await page.AnswerAsync(new PageRequest(asked.Method, asked.Path, asked.Body, Remote: true), patience.Token);
            return answer.Body.Length <= MostBytes ? answer : PageAnswer.Text(TooLarge, "It is too big to show on the dashboard: the peon's page on its own machine shows it.");
        }
        catch (Exception error) when (error is OperationCanceledException or IOException)
        {
            return PageAnswer.Text(TooSlow, "The peon didn't answer in time.");
        }
    }
}
