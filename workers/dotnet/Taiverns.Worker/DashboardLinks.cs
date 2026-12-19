namespace Taiverns.Worker;

/// <summary>The dashboard's pages that the peon's log links to, at the addresses the dashboard gives them (server/dashboard/src/router.ts).</summary>
public static class DashboardLinks
{
    /// <summary>A tAIvern's board.</summary>
    public static Uri Pool(Uri server, string pool) => new(server, $"/#/pools/{Uri.EscapeDataString(pool)}");

    /// <summary>A job, on its tAIvern.</summary>
    public static Uri Job(Uri server, string pool, string job) => new(server, $"/#/pools/{Uri.EscapeDataString(pool)}/jobs/{Uri.EscapeDataString(job)}");
}
