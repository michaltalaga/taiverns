# tAIverns

One queue for the AI work of all your projects. A project posts a **quest** (make an image, edit one); a **peon**, any machine of yours with a GPU, takes it, runs it and hands back the **loot**. A **tAIvern** is one such queue, which your peons and projects join.

## Use it

1. **Get a server.** If someone runs one, ask them to make you a user: you get its address and a key. Otherwise [run your own](#run-your-own-server).
2. **Open a tAIvern.** Open the server's address in a browser, sign in with your key, and press **Open a tAIvern**.
3. **Add a peon.** On the tAIvern's **Peons** tab, press **Make a join link**, and do what it says on the machine with the GPU: download one file, run one command. The first time, the peon says what the quests waiting in your tAIvern need, and asks whether to install it now, with a choice of builds of the AI engine it downloads, each with its size: press Enter for the one recommended for your GPU. Each start then lists the models those quests need, with their sizes, and asks whether to download them: a peon downloads a model only once you say so, there, on its page, or by starting it with `--yes`. It keeps your choice of plugins, so to start it again later, run the same file with `worker` in place of `worker join <link>`. While it runs, http://localhost:8790 shows what it's doing, and its **Quests** tab the quests waiting in your tAIvern: which this peon can take, which need a plugin or a model first, with a button to get each, which wait for their quest giver, and which can't run on this machine, and why. Downloaded models go in its cache, `%LOCALAPPDATA%\taiverns\worker\models` on Windows, which its **Setup** tab names. On the command line, `worker plugins` and `worker models` say the same. To have the same peon serve another of your tAIverns, press **Add** beside it on that tAIvern's **Peons** tab: it starts taking that tAIvern's quests without being started again, and **Remove** there stops it.
4. **Add a model.** On the **Models** tab, press **Add a model**, paste the model's Hugging Face link, and follow the form.
5. **Post quests.** On the **Board** tab, or later under **Keys**, make a quest giver key for your project. The dashboard shows its connection string, `https://<key>@<server>/pools/<tAIvern id>`: the one thing your project needs, with how a project or an agent uses it. Set it as the project's `TAIVERNS_URL` environment variable. Then, in .NET (`dotnet add package Taiverns.Client`):

   ```csharp
   using Taiverns.Client;

   using var taiverns = new TaivernsClient(); // reads TAIVERNS_URL
   var job = await taiverns.PostAsync("image.edit", new { prompt = "turn it into a watercolour" }, [new FileInfo("photo.png")], new JobOptions(Model: "<the model's name>"));
   var loot = await job.ResultAsync();
   await taiverns.DownloadAsync(loot.Files[0], new FileInfo("watercolour.png"));
   ```

   The photo and the loot go straight between your project and the peon, so keep the client until the quest ends. Or in Node: `npm install @taiverns/client`, and `new TaivernsClient()` there too, as [its README](clients/npm/README.md) shows. The connection string holds the key, so keep it where you keep secrets. What each kind of quest takes and gives back is in [`kinds/`](kinds), a file for each kind.

   A project whose machine lets only HTTPS out, as many CI runners and cloud sandboxes do, has no direct path to a peon: its tAIvern needs a store (its **Storage** tab, below), and its network must allow the server and the store's addresses. In Node behind a proxy, set `NODE_USE_ENV_PROXY=1`. [The Node client's README](clients/npm/README.md#behind-a-firewall-or-a-proxy) has the details.

   Or let an agent such as Claude Code post them. Start one `taiverns mcp` for your tAIvern on the agent's machine. It comes in the same program as the peon, and needs no GPU: download the file the dashboard offers with the connection string, or install the .NET tool, `dotnet tool install -g Taiverns.Worker`, whose command is `taiverns`:

   ```sh
   taiverns mcp --port 8791 --url '<connection string>'
   ```

   It prints the line that adds it to Claude Code for every project, `claude mcp add -s user --transport http taiverns http://localhost:8791/mcp --header "Authorization: Bearer <token>"`, and every session then shares it, so a quest outlasts the session that posted it. An agent sees your tAIvern's models and what each kind of quest takes, adds a model when none fits, posts quests, and has their loot saved into a folder it names, such as one of your project's. For a `taiverns mcp` that each session starts and ends instead: `claude mcp add taiverns -e 'TAIVERNS_URL=<connection string>' '--' taiverns mcp`, with the downloaded file's whole path in place of `taiverns` if you didn't install the .NET tool (the quotes around `--` are for PowerShell, which otherwise drops it before an npm-installed `claude`).

   An agent that has a shell but loads no MCP server, as Claude Code in the cloud loads none of a repository's, runs the same tools a call at a time, with `TAIVERNS_URL` set: `taiverns mcp tools` lists them, and `taiverns mcp call run_job --args '<its arguments, as JSON>'` runs one. It goes through the tAIvern's store, which its owner connects on the **Storage** tab: the quest's files go there first, so the command may end before a peon takes the quest, and a later `taiverns mcp call get_job --args '{"id": "<the quest's id>"}'` saves its loot.

   A tAIvern can also keep files in a store of yours, connected on its **Storage** tab: a bucket (R2's, or any S3-compatible one), or a folder of its own in your OneDrive or Google Drive, which you just sign in to. Then a project can hand files over and go, and model files from your computer have somewhere to live.

## Run your own server

It runs on Cloudflare. You need a Cloudflare account, [Node.js](https://nodejs.org) and [Git](https://git-scm.com). In a terminal:

```sh
git clone https://github.com/michaltalaga/taiverns
cd taiverns
npm ci
npx wrangler login
npm run deploy -w @taiverns/server
```

The last command prints the server's address. Open it straight away and set the server up with your name and email: whoever does it first is its admin, so don't leave a new server waiting. The server makes your password and shows it once, for your browser or password manager to keep. You then sign in with your email and that password, and make the other users under **Users**.

To try it on one Windows computer instead, `.\dev.ps1` runs it at http://localhost:8787.

## More

- [CONTEXT.md](CONTEXT.md): what tAIverns is for, and every decision, with what was weighed.
- [DESIGN.md](DESIGN.md): how it is built and released.

The licence is MIT ([LICENSE](LICENSE)).
