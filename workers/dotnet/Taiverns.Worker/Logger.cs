namespace Taiverns.Worker;

/// <summary>What a line of the peon's log says, for how it reads: in colour on a terminal that shows colours.</summary>
public enum Tone
{
    /// <summary>Something that happens.</summary>
    Plain,

    /// <summary>Something up and working: the peon, its page, a tAIvern it serves, a job done.</summary>
    Good,

    /// <summary>Something off that the peon gets past, or that leaves part of it off.</summary>
    Warning,

    /// <summary>Something that failed.</summary>
    Error,
}

/// <summary>Writes a line to the peon's log, in the tone it is said in.</summary>
public delegate void Logger(string text, Tone tone = Tone.Plain);
