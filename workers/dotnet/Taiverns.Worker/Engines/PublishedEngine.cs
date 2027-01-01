using System.Text.RegularExpressions;

namespace Taiverns.Worker.Engines;

/// <summary>
/// A release of an engine that is published apart from the worker (<see cref="IUpdatedEngine"/>), as its <c>release.json</c> says it: how
/// its packs are laid out, which the plugin has to know; its tag, <c>v&lt;version&gt;-&lt;build&gt;</c>; the version in it; and its files.
/// Two are equal where all of that is.
/// </summary>
public sealed partial record PublishedEngine(int Layout, string Tag, string Version, IReadOnlyList<PublishedFile> Files)
{
    /// <summary>Whether it is whole: a tag that names a version and a build, as a folder is named by it, and a sha256 for each file.</summary>
    public bool IsWhole() => TagForm.IsMatch(Tag ?? "") && Version is not null && Files is { Count: > 0 } && Files.All(file => file is { Name: not null, Size: > 0 } && HashForm.IsMatch(file.Sha256 ?? ""));

    public bool IsNewerThan(PublishedEngine other) => OrderOf(Tag).CompareTo(OrderOf(other.Tag)) > 0;

    public PublishedFile? File(string name) => Files.FirstOrDefault(file => file.Name == name);

    public bool Equals(PublishedEngine? other) => other is not null && (Layout, Tag, Version) == (other.Layout, other.Tag, other.Version) && Files.SequenceEqual(other.Files);

    public override int GetHashCode() => HashCode.Combine(Layout, Tag, Version, Files.Count);

    /// <summary>A tag as a version of four numbers, the build last.</summary>
    private static Version OrderOf(string tag) => System.Version.Parse(tag[1..].Replace('-', '.'));

    [GeneratedRegex(@"\Av\d{1,9}\.\d{1,9}\.\d{1,9}-\d{1,9}\z")]
    private static partial Regex TagForm { get; }

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    private static partial Regex HashForm { get; }
}

/// <summary>A file of a <see cref="PublishedEngine"/>.</summary>
public sealed record PublishedFile(string Name, string Sha256, long Size);
