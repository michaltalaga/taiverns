using System.Diagnostics;

namespace Taiverns.Worker.Plugins;

/// <summary>The time each stage of a todo took, from the moment it begins to the moment the next begins, or the todo ends.</summary>
internal sealed class StageClock
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<(string Stage, double Seconds)> timed = [];
    private (string Stage, TimeSpan From)? current;

    public IReadOnlyList<(string Stage, double Seconds)> Timed => timed;

    public void Begin(string stage)
    {
        lock (timed)
        {
            End();
            current = (stage, clock.Elapsed);
        }
    }

    public void End()
    {
        lock (timed)
        {
            if (current is { } stage) timed.Add((stage.Stage, (clock.Elapsed - stage.From).TotalSeconds));
            current = null;
        }
    }
}
