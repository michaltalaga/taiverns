using Taiverns.Client;

namespace Taiverns.Worker;

/// <summary>
/// A job's progress on its way to the pool. Heartbeats carry it every few seconds, but a plugin may report faster than that,
/// and a stage may begin and end between two heartbeats. So every stage is kept until it is sent, in order, each with the
/// last progress reported in it; within a stage, only the latest waits, and the steps in between may be skipped. A report
/// that begins another stage, the job's first among them, is to be sent at once rather than with the next heartbeat. A
/// stage of another todo is another stage, even under the same name.
/// </summary>
internal sealed class ProgressOutbox
{
    private readonly Lock gate = new();
    private readonly List<Progress> unsent = [];
    private Progress? latest;

    /// <summary>The last progress reported, sent or not.</summary>
    public Progress? Latest
    {
        get { lock (gate) return latest; }
    }

    /// <summary>Takes in what the plugin reported. True when it begins another stage, which is to be sent at once.</summary>
    public bool Report(Progress progress)
    {
        lock (gate)
        {
            var another = latest is null || !SameStage(latest, progress);
            latest = progress;
            if (!another && unsent.Count > 0) unsent[^1] = progress;
            else unsent.Add(progress);
            return another;
        }
    }

    /// <summary>What waits to be sent, oldest first, now taken: the last progress of each stage reported since the last take. Empty when nothing new was reported.</summary>
    public IReadOnlyList<Progress> Take()
    {
        lock (gate)
        {
            if (unsent.Count == 0) return [];
            var taken = unsent.ToList();
            unsent.Clear();
            return taken;
        }
    }

    /// <summary>Puts back what was taken but not sent, as when the connection had closed, ahead of what was reported since, to go when it can.</summary>
    public void PutBack(IEnumerable<Progress> taken)
    {
        lock (gate)
        {
            var merged = new List<Progress>();
            foreach (var progress in taken.Concat(unsent))
                if (merged.Count > 0 && SameStage(merged[^1], progress)) merged[^1] = progress;
                else merged.Add(progress);
            unsent.Clear();
            unsent.AddRange(merged);
        }
    }

    private static bool SameStage(Progress one, Progress other) => one.Stage == other.Stage && one.Todo == other.Todo;
}
