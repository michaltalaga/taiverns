// Reading a model on the Hugging Face hub: its files' sha256 and sizes from the hub's metadata, without downloading the
// weights (DESIGN.md, "Adding a model"). The hub stores big files with Git LFS, whose pointer is the file's sha256; a
// small file kept in Git has only a Git hash, so it is downloaded and hashed, which costs little.

using System.Net.Http.Headers;
using System.Text.Json;

namespace Taiverns.Client;

/// <summary>A model repository on the hub, at one commit.</summary>
public sealed record HubModel(string Repo, string Commit, string? Licence, IReadOnlyList<HubFile> Files);

/// <summary>A file of a hub repository: its path, size, and its sha256 if the hub knows it (files in Git LFS).</summary>
public sealed record HubFile(string Path, long Size, string? Sha256);

public sealed class HuggingFace(HttpClient http, Uri? hub = null, string? token = null)
{
    /// <summary>The public hub.</summary>
    public static Uri PublicHub { get; } = new("https://huggingface.co/");

    /// <summary>A file kept in Git rather than LFS is downloaded to hash it, up to this size.</summary>
    public const long MaxHashedBytes = 50L * 1024 * 1024;

    private readonly Uri hub = hub ?? PublicHub;

    /// <summary>The repository at a revision (a branch, a tag or a commit), pinned to its commit, with every file it holds.</summary>
    public async Task<HubModel> ReadAsync(string repo, string revision = "main", CancellationToken cancellation = default)
    {
        using var request = Get(new Uri(hub, $"api/models/{repo}/revision/{Uri.EscapeDataString(revision)}?blobs=true"));
        using var response = await http.SendAsync(request, cancellation);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"The hub has no model {repo} at {revision} that this token can read: {(int)response.StatusCode}.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        var commit = root.GetProperty("sha").GetString()!;
        string? licence = null;
        if (root.TryGetProperty("cardData", out var card) && card.ValueKind == JsonValueKind.Object && card.TryGetProperty("license", out var license) && license.ValueKind == JsonValueKind.String) licence = license.GetString();
        var files = new List<HubFile>();
        foreach (var sibling in root.GetProperty("siblings").EnumerateArray())
        {
            var path = sibling.GetProperty("rfilename").GetString()!;
            string? sha256 = null;
            long size = sibling.TryGetProperty("size", out var known) && known.ValueKind == JsonValueKind.Number ? known.GetInt64() : 0;
            if (sibling.TryGetProperty("lfs", out var lfs) && lfs.ValueKind == JsonValueKind.Object)
            {
                sha256 = lfs.GetProperty("sha256").GetString();
                size = lfs.GetProperty("size").GetInt64();
            }
            files.Add(new HubFile(path, size, sha256));
        }
        return new HubModel(repo, commit, licence, files);
    }

    /// <summary>Where to download a file of the repository at its commit.</summary>
    public Uri FileUrl(HubModel model, string path) => new(hub, $"{model.Repo}/resolve/{model.Commit}/{string.Join("/", path.Split('/').Select(Uri.EscapeDataString))}");

    /// <summary>The model files for a version, one per role, with their hashes: from the hub's metadata, or by hashing a small file kept in Git. Each keeps its path in the repository as its path in the version's folder.</summary>
    public async Task<IReadOnlyList<ModelFile>> FilesAsync(HubModel model, IReadOnlyDictionary<string, string> pathsByRole, CancellationToken cancellation = default)
    {
        var files = new List<ModelFile>();
        foreach (var (role, path) in pathsByRole)
        {
            var file = model.Files.FirstOrDefault(candidate => candidate.Path == path) ?? throw new InvalidOperationException($"{model.Repo} has no file {path} at {model.Commit}.");
            var url = FileUrl(model, path);
            files.Add(new ModelFile(role, file.Sha256 ?? await HashAsync(url, file, cancellation), file.Size, url.ToString()) { Path = path });
        }
        return files;
    }

    private async Task<string> HashAsync(Uri url, HubFile file, CancellationToken cancellation)
    {
        if (file.Size > MaxHashedBytes) throw new InvalidOperationException($"{file.Path} is kept in Git, not LFS, so the hub has no sha256 of it, and it is too big to download just to hash it.");
        using var request = Get(url);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync();
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellation)) > 0) hash.AppendData(buffer, 0, read);
        return BitConverter.ToString(hash.GetHashAndReset()).Replace("-", "").ToLowerInvariant();
    }

    private HttpRequestMessage Get(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }
}
