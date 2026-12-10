using Taiverns.Client;

namespace Taiverns.ContractTests;

/// <summary>Progress as a quest giver heard it, a run of reports per stage: each stage in the order heard, with the step of its last report.</summary>
internal static class StageRuns
{
    public static List<(string? Stage, int? LastStep)> Of(IEnumerable<Progress> heard)
    {
        var runs = new List<(string? Stage, int? LastStep)>();
        foreach (var progress in heard)
            if (runs.Count > 0 && runs[^1].Stage == progress.Stage) runs[^1] = (progress.Stage, progress.Step);
            else runs.Add((progress.Stage, progress.Step));
        return runs;
    }

    /// <summary>What a quest giver should hear of the test plugin reporting <paramref name="steps"/> steps in each of <paramref name="stages"/>.</summary>
    public static List<(string? Stage, int? LastStep)> Expected(IEnumerable<string> stages, int steps) => stages.Select(stage => ((string?)stage, (int?)steps)).ToList();
}
