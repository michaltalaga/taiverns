# Taiverns.Client

Post AI jobs to a tAIvern, follow their progress, and collect their results, from any .NET project.

tAIverns is one queue for every AI job of every project. A project posts a quest (a job) to a tAIvern, any free peon (a worker on a machine with a GPU) takes it, and the project collects the loot (the result). The server knows nothing about AI: a job is a kind, some JSON and files, and the peon's plugins know how to run it.

It runs on .NET Standard 2.0 (.NET Framework 4.6.1 and later, every .NET Core and .NET, Mono and Unity), .NET 10 and .NET 11.

## Use

You need a tAIvern's server address, the tAIvern's id, and a quest giver key for it, which the tAIvern's owner makes on its page in the dashboard.

```csharp
using Taiverns.Client;

using var taiverns = new TaivernsClient(new Uri("https://my-taiverns.example"), pool: "my-pool", key: Environment.GetEnvironmentVariable("TAIVERNS_KEY")!);

// A kind, its input as JSON, and any files it needs, by their sha256. The model is the quest's, beside its input.
var job = await taiverns.PostAsync("image.edit", new { prompt = "turn it into a watercolour", seed = 42 }, files: [new FileInfo("photo.jpg")], options: new JobOptions(Model: "my-image-model"));

await foreach (var progress in job.ProgressAsync()) Console.WriteLine($"{progress.Stage} {progress.Step}/{progress.Steps}");

var result = await job.ResultAsync();                         // throws JobFailedException if the job failed or was cancelled
foreach (var sha256 in result.Files) await taiverns.DownloadAsync(sha256, new FileInfo($"{sha256}.png"));
```

A quest's files go directly between the client and the peon that takes it, peer to peer: the client follows each quest it posts until it ends, hands over the input files, and takes the loot into its `LootFolder`, from which `DownloadAsync` gives it. So keep the client, and the input files, until your quests end; disposing it stops that. When no direct path can be made, the files go through the tAIvern's store, if its owner connected one. Direct transfer needs .NET 10 or newer: on .NET Standard 2.0, the client uploads a quest's files to the store instead, so the tAIvern needs one. A tAIvern with a store also takes files beforehand (`UploadAsync`, then `PostUploadedAsync`), for a project that can't stay up, and keeps model files added from local disk (`AddLocalModelAsync`).

`ResultAsync<T>()` reads the output as a type of your own. A job can also be found again by its id (`FindAsync`), cancelled (`CancelAsync`), and a tAIvern's models listed and added (`ListModelsAsync`, `AddHuggingFaceModelAsync`, `AddLocalModelAsync`).

## More

The repository holds the server, the worker and the design: what a job holds, how a worker is chosen, and why. The licence is MIT.
