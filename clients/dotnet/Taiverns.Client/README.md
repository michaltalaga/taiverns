# Taiverns.Client

Post AI jobs to a tAIvern, follow their progress, and collect their results, from any .NET project.

tAIverns is one queue for every AI job of every project. A project posts a quest (a job) to a tAIvern, any free peon (a worker on a machine with a GPU) takes it, and the project collects the loot (the result). The server knows nothing about AI: a job is a kind, some JSON and files, and the peon's plugins know how to run it.

It runs on .NET Standard 2.0 (.NET Framework 4.6.1 and later, every .NET Core and .NET, Mono and Unity), .NET 10 and .NET 11.

## Use

You need a tAIvern's connection string, which the dashboard shows when the tAIvern's owner makes a quest giver key on its page: `https://<key>@<server>/pools/<tAIvern id>`, the server, the tAIvern and the key in one value. Set it as the environment variable `TAIVERNS_URL`, and the client reads it from there. It holds the key, so keep it where you keep secrets.

```csharp
using Taiverns.Client;

using var taiverns = new TaivernsClient(); // reads TAIVERNS_URL; or new TaivernsClient("https://<key>@my-taiverns.example/pools/<tAIvern id>")

// A kind, its input as JSON, and any files it needs, by their sha256. The model is the quest's, beside its input.
var job = await taiverns.PostAsync("image.edit", new { prompt = "turn it into a watercolour", seed = 42 }, files: [new FileInfo("photo.jpg")], options: new JobOptions(Model: "my-image-model"));

await foreach (var progress in job.ProgressAsync()) Console.WriteLine($"{progress.Stage} {progress.Step}/{progress.Steps}");

var result = await job.ResultAsync();                         // throws JobFailedException if the job failed or was cancelled
foreach (var sha256 in result.Files) await taiverns.DownloadAsync(sha256, new FileInfo($"{sha256}.png"));

// A job of several todos, which one peon runs together; each todo's loot, or why it failed, comes back on its own.
var prompts = new[] { "a red door", "a blue door", "a green door" };
var batch = await taiverns.PostTodosAsync("image.generate", prompts.Select(prompt => new NewTodo(new { prompt })), new JobOptions(Model: "my-image-model"));
foreach (var todo in await batch.ResultsAsync())
    if (todo.Error is { } error) Console.WriteLine($"not made: {error.Message}");
    else await taiverns.DownloadAsync(todo.Files[0], new FileInfo($"{todo.Seed}.png"));
```

A job's input is its kind's own JSON: each built-in kind's contract, in [`kinds/`](https://github.com/michaltalaga/taiverns/tree/main/kinds) in the repository (`image.generate.json`, …), says what its input takes, which files it needs, and what it gives back.

A job holds at most `JobLimits.MaxTodos` todos (256) and `JobLimits.MaxJobFiles` input files (1,024), and each todo's input at most `JobLimits.MaxJsonBytes` (4 MiB) of JSON: post more work as more jobs. `ResultAsync` reads a job of one todo, and `ResultsAsync` any job, each todo's output, files, seed and parameters, or its error.

A quest's files go directly between the client and the peon that takes it, peer to peer, and so does its JSON: each todo's input and output travel as files, and the server keeps only their hashes. The client follows each quest it posts until it ends, hands over the input files, and takes the loot into its `LootFolder`, from which `DownloadAsync` gives it. So keep the client, and the input files, until your quests end; disposing it stops that. One client follows all its quests, those it serves and those you read the events of, over one WebSocket to the tAIvern, open while it follows any. When the tAIvern's owner connected a store, the client also copies each quest's input files and JSON there as soon as it posts the quest: once they are there, the quest needs nothing more of the client, which may go, and its loot waits in the store for `FindAsync` and `DownloadAsync` from any client later. The store also carries the files when no direct path can be made. Direct transfer needs .NET 10 or newer: on .NET Standard 2.0, the client uploads a quest's files and its todos' inputs to the store instead, so the tAIvern needs one. A tAIvern with a store also takes files before a quest is posted (`UploadAsync`, then `PostUploadedAsync`, or `PostUploadedTodosAsync` for several todos), and keeps model files added from local disk (`AddLocalModelAsync`).

The client reaches two hosts, both over HTTPS: the server, and, when the tAIvern has a store, the store's own address, where files go up and come down by presigned links (for R2, `<account id>.r2.cloudflarestorage.com`). A machine whose network allows only some hosts must allow both. A direct path to a peon needs UDP: where only HTTPS gets out, as in many CI runners and cloud sandboxes, there is never one, so the tAIvern needs a store, even for a job whose only input is JSON.

A connection string that isn't one throws a `FormatException` that says what is wrong, without repeating it. The server, the tAIvern's id and the key can also be given apart: `new TaivernsClient(new Uri("https://my-taiverns.example"), "<tAIvern id>", "<key>")`. That constructor and the one given a connection string take an `HttpClient` to call the server with, last.

`ResultAsync<T>()` reads the output as a type of your own. A job can also be found again by its id (`FindAsync`), cancelled (`CancelAsync`), and a tAIvern's models listed and added (`ListModelsAsync`, `AddHuggingFaceModelAsync`, `AddLocalModelAsync`).

## More

The repository holds the server, the worker and the design: what a job holds, how a worker is chosen, and why. The licence is MIT.
