namespace Taiverns.Worker.Mcp;

/// <summary>How taiverns mcp runs, which says how its tools take paths and what becomes of a job's files and loot (CONTEXT.md, decision 58).</summary>
internal enum McpRun
{
    /// <summary>
    /// A process an agent's session starts, over its input and output, in the agent's project: paths are taken from its
    /// working folder. It serves the jobs it posts, and saves their loot once they end, for as long as the session lasts.
    /// </summary>
    Session,

    /// <summary>
    /// A server of its own for a tAIvern, which its user starts, apart from the agents (taiverns mcp --port): paths are taken
    /// only in full. It serves the jobs it posts, and saves their loot once they end, for as long as it runs.
    /// </summary>
    Server,

    /// <summary>
    /// One tool's call from the command line, for an agent with a shell and no MCP (taiverns mcp call): paths are taken
    /// from the working folder. A job's files and input go to the tAIvern's store before it is posted, so that the job
    /// needs nothing of the command once it ends; its loot waits there, for a later get_job to save.
    /// </summary>
    Call,
}
