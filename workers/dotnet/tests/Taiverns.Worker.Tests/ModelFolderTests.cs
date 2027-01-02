using System.Security.Cryptography;
using System.Text;

namespace Taiverns.Worker.Tests;

/// <summary>The folders of the model versions whose files have names, in the peon's cache (ModelFolders.cs).</summary>
public sealed class ModelFolderTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("taiverns-folders-");
    private DateTime clock = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly HashSet<string> None = [];

    public void Dispose() => root.Delete(recursive: true);

    private DirectoryInfo CacheFolder => root.CreateSubdirectory("cache");

    private ModelCache NewCache(long budget, Func<FileInfo, string, bool>? link = null, LocalModelFiles? local = null) => new(CacheFolder, budget, () => clock = clock.AddMinutes(1), local, link);

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Bytes of one length for each text, so that budgets count in files.</summary>
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text.PadRight(32, '.'));

    private const int Size = 32;

    /// <summary>A file the cache downloads, as a peon's job would have it.</summary>
    private static async Task<NamedFile> CachedAsync(ModelCache cache, string path, byte[] bytes, IReadOnlySet<string>? keep = null)
    {
        var server = FakeServer.Files(new Dictionary<string, byte[]> { ["/file"] = bytes });
        var (file, _) = await cache.EnsureAsync(Sha256(bytes), bytes.Length, () => new HttpRequestMessage(HttpMethod.Get, "https://models.example/file"), new HttpClient(server), keep ?? None, CancellationToken.None);
        return new NamedFile(path, Sha256(bytes), bytes.Length, file);
    }

    private static FileInfo In(DirectoryInfo folder, string path) => new(Path.Combine(folder.FullName, path.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public async Task A_versions_files_are_laid_out_under_their_names_as_links_that_take_no_room()
    {
        var cache = NewCache(10 * Size);
        byte[] network = Bytes("a network"), weights = Bytes("its weights");
        var files = new[] { await CachedAsync(cache, "onnx/model.onnx", network), await CachedAsync(cache, "onnx/model.onnx_data", weights) };

        var folder = await cache.LayOutAsync(files, None, CancellationToken.None);
        var again = await cache.LayOutAsync(files, None, CancellationToken.None);
        var renamed = await cache.LayOutAsync([files[0], files[1] with { Path = "onnx/weights.bin" }], None, CancellationToken.None);

        Assert.Equal(network, await File.ReadAllBytesAsync(In(folder, "onnx/model.onnx").FullName));
        Assert.Equal(weights, await File.ReadAllBytesAsync(In(folder, "onnx/model.onnx_data").FullName));
        Assert.Equal(folder.FullName, again.FullName);
        Assert.NotEqual(folder.FullName, renamed.FullName);
        Assert.True(In(renamed, "onnx/weights.bin").Exists);
        Assert.Equal(2 * Size, cache.UsedBytes);
    }

    [Fact]
    public async Task Where_a_link_cant_be_made_the_file_is_copied_and_the_copy_counts_against_the_budget()
    {
        var cache = NewCache(10 * Size, link: (_, _) => false);
        byte[] network = Bytes("a network"), weights = Bytes("its weights");
        var files = new[] { await CachedAsync(cache, "model.onnx", network), await CachedAsync(cache, "model.onnx_data", weights) };

        var folder = await cache.LayOutAsync(files, None, CancellationToken.None);

        Assert.Equal(network, await File.ReadAllBytesAsync(In(folder, "model.onnx").FullName));
        Assert.Equal(weights, await File.ReadAllBytesAsync(In(folder, "model.onnx_data").FullName));
        Assert.Equal(4 * Size, cache.UsedBytes);
    }

    [Fact]
    public async Task A_copy_goes_to_make_room_but_never_one_of_a_file_kept()
    {
        var cache = NewCache(3 * Size, link: (_, _) => false);
        var weights = await CachedAsync(cache, "weights.bin", Bytes("model 1 weights"));
        var folder = await cache.LayOutAsync([weights], None, CancellationToken.None);
        var kept = new HashSet<string> { weights.Sha256 };

        await CachedAsync(cache, "other.bin", Bytes("model 2 weights"), kept);
        kept.Add(Sha256(Bytes("model 2 weights")));
        await Assert.ThrowsAsync<CacheFullException>(() => CachedAsync(cache, "more.bin", Bytes("model 3 weights"), kept));
        Assert.True(In(folder, "weights.bin").Exists);

        // The least recently used first: the weights in the cache, then the folder's copy of them.
        await CachedAsync(cache, "more.bin", Bytes("model 3 weights"));
        Assert.DoesNotContain(weights.Sha256, cache.Files());
        Assert.True(In(folder, "weights.bin").Exists);
        await CachedAsync(cache, "most.bin", Bytes("model 4 weights"));
        Assert.False(In(folder, "weights.bin").Exists);
        Assert.Equal(3 * Size, cache.UsedBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_all_but_some_files_takes_the_others_and_their_folders_and_nothing_kept(bool links)
    {
        var cache = NewCache(10 * Size, link: links ? null : (_, _) => false);
        var old = await CachedAsync(cache, "weights.bin", Bytes("version 1 weights"));
        var newer = await CachedAsync(cache, "weights.bin", Bytes("version 2 weights"));
        var shared = await CachedAsync(cache, "encoder.bin", Bytes("an encoder of both"));
        var oldFolder = await cache.LayOutAsync([old, shared], None, CancellationToken.None);
        var newFolder = await cache.LayOutAsync([newer, shared], None, CancellationToken.None);
        var keep = new HashSet<string> { newer.Sha256, shared.Sha256 };
        var (used, toFree) = (cache.UsedBytes, cache.BytesBut(keep));

        var freed = cache.RemoveAllBut(keep);

        // The old weights, and where files are copied into a folder, the old folder's two copies.
        Assert.Equal(links ? Size : 3 * Size, freed);
        Assert.Equal((toFree, used - freed, 0L), (freed, cache.UsedBytes, cache.BytesBut(keep)));
        Assert.Equal(keep.Order(), cache.Files().Order());
        Assert.False(oldFolder.Exists && In(oldFolder, "weights.bin").Exists);
        Assert.True(In(newFolder, "weights.bin").Exists && In(newFolder, "encoder.bin").Exists);
    }

    [Fact]
    public async Task A_file_the_cache_lets_go_of_takes_the_folders_that_link_it_with_it()
    {
        var cache = NewCache(2 * Size);
        var weights = await CachedAsync(cache, "weights.bin", Bytes("model 1 weights"));
        var folder = await cache.LayOutAsync([weights], None, CancellationToken.None);

        await CachedAsync(cache, "other.bin", Bytes("model 2 weights"));
        await CachedAsync(cache, "more.bin", Bytes("model 3 weights"));

        Assert.DoesNotContain(weights.Sha256, cache.Files());
        Assert.False(folder.Exists);
        Assert.Equal(2 * Size, cache.UsedBytes);
    }

    [Fact]
    public async Task A_version_whose_files_are_the_machines_own_under_their_names_is_read_where_they_are()
    {
        var models = root.CreateSubdirectory("models");
        var own = models.CreateSubdirectory("my-matting-model");
        Directory.CreateDirectory(Path.Combine(own.FullName, "onnx"));
        byte[] network = Bytes("a network"), weights = Bytes("its weights");
        await File.WriteAllBytesAsync(In(own, "onnx/model.onnx").FullName, network);
        await File.WriteAllBytesAsync(In(own, "onnx/model.onnx_data").FullName, weights);
        var cache = NewCache(10 * Size, local: new LocalModelFiles([models], new FileInfo(Path.Combine(root.FullName, "local-models.json"))));
        var files = new[] { await CachedAsync(cache, "onnx/model.onnx", network), await CachedAsync(cache, "onnx/model.onnx_data", weights) };

        var inPlace = await cache.LayOutAsync(files, None, CancellationToken.None);
        var linked = await cache.LayOutAsync([files[0], files[1] with { Path = "onnx/weights.bin" }], None, CancellationToken.None);

        Assert.Equal(own.FullName.TrimEnd(Path.DirectorySeparatorChar), inPlace.FullName.TrimEnd(Path.DirectorySeparatorChar));
        Assert.Equal(weights, await File.ReadAllBytesAsync(In(linked, "onnx/weights.bin").FullName));
        Assert.Equal(0, cache.UsedBytes);
    }

    [Fact]
    public async Task A_folder_that_links_a_file_of_the_machines_own_that_went_goes_too()
    {
        var models = root.CreateSubdirectory("models");
        var weights = Bytes("model 1 weights");
        var ownFile = In(models, "weights-1.bin");
        await File.WriteAllBytesAsync(ownFile.FullName, weights);
        var cache = NewCache(10 * Size, local: new LocalModelFiles([models], new FileInfo(Path.Combine(root.FullName, "local-models.json"))));
        var folder = await cache.LayOutAsync([await CachedAsync(cache, "model.onnx_data", weights)], None, CancellationToken.None);
        Assert.True(In(folder, "model.onnx_data").Exists);

        ownFile.Delete();
        await cache.LayOutAsync([await CachedAsync(cache, "other.bin", Bytes("model 2 weights"))], None, CancellationToken.None);

        Assert.False(folder.Exists);
    }

    [Fact]
    public async Task A_folder_never_holds_a_download_under_way()
    {
        var cache = NewCache(10 * Size);
        var bytes = Bytes("half a file");
        var partial = new FileInfo(Path.Combine(cache.Folder.FullName, Sha256(bytes) + ".partial"));
        await File.WriteAllBytesAsync(partial.FullName, bytes[..10]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.LayOutAsync([new NamedFile("model.onnx", Sha256(bytes), bytes.Length, partial)], None, CancellationToken.None));

        Assert.False(cache.Folders.Exists && cache.Folders.EnumerateFileSystemInfos().Any());
    }

    [Theory]
    [InlineData("../model.onnx")]
    [InlineData("onnx/../../model.onnx")]
    [InlineData("/model.onnx")]
    [InlineData("C:/model.onnx")]
    [InlineData("onnx\\model.onnx")]
    [InlineData("onnx//model.onnx")]
    [InlineData("model.onnx.")]
    [InlineData("CON.onnx")]
    [InlineData("")]
    public async Task A_name_that_would_leave_the_folder_or_that_Windows_cant_hold_is_refused(string path)
    {
        var cache = NewCache(10 * Size);
        var file = await CachedAsync(cache, path, Bytes("a network"));

        Assert.NotNull(ModelFilePaths.Problem(path));
        await Assert.ThrowsAsync<BadModelPathException>(() => cache.LayOutAsync([file], None, CancellationToken.None));
        Assert.False(cache.Folders.Exists && cache.Folders.EnumerateFileSystemInfos().Any());
        Assert.Empty(root.EnumerateFiles("model.onnx", SearchOption.AllDirectories));
    }

    [Fact]
    public void Names_are_relative_paths_each_unique_whatever_their_case()
    {
        Assert.All(new[] { "model.onnx", "onnx/model.onnx", "unet/diffusion weights.safetensors", ".config" }, path => Assert.Null(ModelFilePaths.Problem(path)));
        Assert.Equal([false, false], ModelFilePaths.Problems(["onnx/model.onnx", "onnx/model.onnx_data"]).Select(problem => problem is not null));
        Assert.Equal([false, true], ModelFilePaths.Problems(["model.onnx", "MODEL.onnx"]).Select(problem => problem is not null));
        Assert.Equal([true, false], ModelFilePaths.Problems(["onnx", "onnx/model.onnx"]).Select(problem => problem is not null));
    }
}
