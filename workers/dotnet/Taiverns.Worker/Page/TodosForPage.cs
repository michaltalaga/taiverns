using System.Text.Json;
using System.Text.Json.Nodes;
using StbImageSharp;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Onnx;

namespace Taiverns.Worker.Page;

/// <summary>
/// What a peon tells its page of the todos of its job in hand (DESIGN.md, "The peon's page"): each one's input, once the
/// inputs are here; each one's end, as it ends; and small pictures of the images among its input files and its loot. The
/// pictures are made beside the job, from the files' bytes, and only so many for a job: the job never waits for them. A
/// todo's loot is read as the todo ends, since its work folder goes with the job.
/// </summary>
internal sealed class TodosForPage(IStatusSink sink, string pool, string id, int attempt)
{
    /// <summary>How many pictures a job gets of its input files, and how many of its loot.</summary>
    public const int Pictures = 64;

    /// <summary>The longest string of an input the page gets whole, the most items of an array, and the most bytes of one todo's input.</summary>
    public const int StringLength = 2000, ArrayItems = 50, InputBytes = 8 * 1024;

    /// <summary>The biggest file a picture is made of.</summary>
    private const long FileBytes = 64L << 20;

    private readonly Lock gate = new();
    private readonly HashSet<int> ended = [];
    private int loot;

    /// <summary>The job's todos, with its inputs here: each one's input goes to the page at once, the pictures of its input files once made.</summary>
    public void Started(string kind, IReadOnlyList<Todo> todos)
    {
        sink.Todos(new JobTodos(pool, id, attempt, kind, todos.Select(todo => new TodoInput(todo.Number, Shown(todo.Input), todo.Files.Select(file => file.Name).ToList())).ToList()));
        var files = todos.SelectMany(todo => todo.Files.Select(file => (todo.Number, File: file))).Take(Pictures).ToList();
        if (files.Count == 0) return;
        _ = Task.Run(() =>
        {
            var made = new Dictionary<string, Thumbnail?>(StringComparer.Ordinal);
            foreach (var (number, file) in files)
            {
                if (!made.TryGetValue(file.Name, out var picture)) made[file.Name] = picture = Read(file) is { } bytes ? Thumbnail.Of(bytes) : null;
                if (picture is not null) sink.Picture(new TodoPicture(pool, id, attempt, number, file.Name, picture.Width, picture.Height, picture.Png));
            }
        });
    }

    /// <summary>A todo ended, as the plugin says, or the worker once the job's result is in: said once for each.</summary>
    public void Ended(Todo todo, TodoResult result)
    {
        List<FileInfo> files;
        lock (gate)
        {
            if (!ended.Add(todo.Number)) return;
            files = result.Files.Take(Math.Max(0, Pictures - loot)).ToList();
            loot += files.Count;
        }
        sink.TodoEnded(new EndedTodo(pool, id, attempt, todo.Number, result.Seed, result.Error?.Message));
        var read = files.Select(Read).OfType<byte[]>().ToList();
        if (read.Count == 0) return;
        _ = Task.Run(() =>
        {
            foreach (var bytes in read)
            {
                if (Thumbnail.Of(bytes) is { } picture) sink.Picture(new TodoPicture(pool, id, attempt, todo.Number, null, picture.Width, picture.Height, picture.Png));
            }
        });
    }

    /// <summary>The job's result is in: each todo not said to have ended yet, as a plugin that batches its todos leaves them, has.</summary>
    public void EndedAll(IReadOnlyList<Todo> todos, JobResult result)
    {
        for (var index = 0; index < todos.Count && index < result.Todos.Count; index++) Ended(todos[index], result.Todos[index]);
    }

    /// <summary>
    /// An input as the page shows it: its strings cut at <see cref="StringLength"/> characters and its arrays at
    /// <see cref="ArrayItems"/> items, and, longer than <see cref="InputBytes"/> even so, as the start of its JSON, as text.
    /// </summary>
    public static JsonElement? Shown(JsonNode? input)
    {
        if (input is null) return null;
        var shown = JsonSerializer.SerializeToElement(Cut(input));
        var text = shown.GetRawText();
        return text.Length <= InputBytes ? shown : JsonSerializer.SerializeToElement($"{text[..InputBytes]}…");
    }

    private static JsonNode? Cut(JsonNode? node) => node switch
    {
        JsonObject properties => new JsonObject(properties.Select(property => KeyValuePair.Create(property.Key, Cut(property.Value)))),
        JsonArray items => new JsonArray([.. items.Take(ArrayItems).Select(Cut), .. items.Count > ArrayItems ? [JsonValue.Create($"… and {items.Count - ArrayItems} more")] : Array.Empty<JsonNode?>()]),
        JsonValue value when value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { Length: > StringLength } text => JsonValue.Create($"{text[..StringLength]}…"),
        _ => node?.DeepClone(),
    };

    /// <summary>A file's bytes, or null for one too big to picture, or that can't be read.</summary>
    private static byte[]? Read(FileInfo file)
    {
        try
        {
            file.Refresh();
            return file.Exists && file.Length <= FileBytes ? File.ReadAllBytes(file.FullName) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>A small PNG of an image, no bigger than <see cref="Side"/> on its longer side, and the image's own width and height.</summary>
internal sealed record Thumbnail(byte[] Png, int Width, int Height)
{
    /// <summary>The longer side of a picture, in pixels.</summary>
    public const int Side = 384;

    /// <summary>The most pixels of an image it reads.</summary>
    private const long MostPixels = 64L << 20;

    /// <summary>What shows through an image's transparent parts.</summary>
    private static readonly byte[] White = [255, 255, 255];

    /// <summary>
    /// A picture of the image in <paramref name="bytes"/>, read as the plugins read images (<see cref="ImageFiles"/>) and shrunk
    /// as the onnx plugin shrinks a picture (<see cref="Resampling"/>), over white where it is transparent; null for bytes that
    /// aren't an image it reads, or one too big.
    /// </summary>
    public static Thumbnail? Of(byte[] bytes)
    {
        ImageResult image;
        try
        {
            using (var stream = new MemoryStream(bytes, writable: false))
            {
                if (ImageInfo.FromStream(stream) is not { Width: > 0, Height: > 0 } info || (long)info.Width * info.Height > MostPixels) return null;
            }
            image = ImageResult.FromMemory(bytes, ColorComponents.RedGreenBlueAlpha);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // stb_image says a file isn't an image it reads with an exception of its own kind.
            return null;
        }
        int width = image.Width, height = image.Height;
        var scale = Math.Min(1.0, (double)Side / Math.Max(width, height));
        int toWidth = Math.Max(1, (int)Math.Round(width * scale)), toHeight = Math.Max(1, (int)Math.Round(height * scale));
        var pixels = Resampling.Resize(new Picture(width, height, 4, image.Data), toWidth, toHeight, 0, 0, toWidth, toHeight, White);
        return new Thumbnail(ImageFiles.Png(new Picture(toWidth, toHeight, 3, pixels), []), width, height);
    }
}
