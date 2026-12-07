# tAIverns

One queue for every AI job of every project, run by peons on any machine with a GPU: a project posts a quest, any free peon takes it, and the project collects the loot.

- **A tAIvern** is one queue. A user opens one and owns it; peons and quest givers join it.
- **A quest giver** is a project that posts quests: images to make or edit, text to embed, anything a plugin can run.
- **A peon** is a worker on a machine with a GPU. It takes the tAIvern's quests, fetches the models they need, runs them and hands back the loot. It connects out to the server, so it needs no open port, and it can sit behind any router.

The server knows nothing about AI, and runs on Cloudflare. Each kind of AI work is a plugin of the peon.

## Lend a GPU: run a peon

1. **Download the peon** for the machine with the GPU. It is one file, with nothing to install:

   | System | File |
   |---|---|
   | Windows | [taiverns-win-x64.exe](https://github.com/michaltalaga/taiverns/releases/latest/download/taiverns-win-x64.exe) |
   | macOS (Apple silicon) | [taiverns-osx-arm64](https://github.com/michaltalaga/taiverns/releases/latest/download/taiverns-osx-arm64) |
   | Linux | [taiverns-linux-x64](https://github.com/michaltalaga/taiverns/releases/latest/download/taiverns-linux-x64) |
   | Linux on ARM | [taiverns-linux-arm64](https://github.com/michaltalaga/taiverns/releases/latest/download/taiverns-linux-arm64) |

   Your browser may ask whether to keep it, since it isn't signed yet: keep it.

2. **Get a join link.** The tAIvern's owner makes one on its Peons tab, in the dashboard. It works once, within an hour. The tab also shows the command below, with the link filled in.

3. **Start it with the link.** On Windows, open PowerShell and run:

   ```powershell
   cd ~\Downloads; .\taiverns-win-x64.exe worker join https://my-taiverns.example/#/join/<code>
   ```

   On macOS, open Terminal and run:

   ```sh
   cd ~/Downloads && chmod +x taiverns-osx-arm64 && xattr -c taiverns-osx-arm64 && ./taiverns-osx-arm64 worker join https://my-taiverns.example/#/join/<code>
   ```

   On Linux, the same without `xattr`, with the file for your machine.

The machine trades the link for a key of its own and keeps it, so that from then on the same file with `worker` alone, and no link, starts the peon (`.\taiverns-win-x64.exe worker` on Windows). While it runs, http://localhost:8790 shows what it is doing. If it crashes, it starts again by itself.

A machine can pair instead, a friend's above all: with `worker --server <the server's address>` in place of `worker join <link>`, it shows a code, which you approve in the dashboard, signed in as the peon's owner.

With .NET 10 or newer, the peon is also a .NET tool: `dotnet tool install -g Taiverns.Worker` gives the command `taiverns`, and `dnx Taiverns.Worker` runs it without installing.

## Post quests from a project

- .NET: `dotnet add package Taiverns.Client` (.NET Standard 2.0, .NET 10 and .NET 11).
- Node: `npm install @taiverns/client`.

```csharp
using var taiverns = new TaivernsClient(new Uri("https://my-taiverns.example"), pool: "my-pool", key);
var job = await taiverns.PostAsync("image.edit", new { model = "my-image-model", prompt = "turn it into a watercolour" }, files: [photo]);
await foreach (var progress in job.ProgressAsync()) Console.WriteLine(progress);
var result = await job.ResultAsync();
```

A quest giver's key comes from the tAIvern's page in the dashboard.

## More

- [CONTEXT.md](CONTEXT.md): what tAIverns is for, and every decision, with what was weighed.
- [DESIGN.md](DESIGN.md): how it is built, how to run a server of your own on Cloudflare, and how it is released.

The licence is MIT ([LICENSE](LICENSE)).
