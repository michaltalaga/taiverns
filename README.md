# tAIverns

**One queue for the AI work of all your projects, run on your own GPUs.**

[![CI](https://github.com/michaltalaga/taiverns/actions/workflows/ci.yml/badge.svg)](https://github.com/michaltalaga/taiverns/actions/workflows/ci.yml)
[![Taiverns.Client on NuGet](https://img.shields.io/nuget/v/Taiverns.Client?label=Taiverns.Client)](https://www.nuget.org/packages/Taiverns.Client)
[![@taiverns/client on npm](https://img.shields.io/npm/v/@taiverns/client?label=%40taiverns%2Fclient)](https://www.npmjs.com/package/@taiverns/client)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-blue)](LICENSE)

tAIverns turns the GPUs you already have into one queue for AI jobs. Your apps, scripts and coding agents post jobs to it; a thin worker on each machine with a GPU takes them one at a time, fetches the model it needs, runs the job and hands back the result. No project builds its own engine, model downloads or GPU lock again, and projects that run at the same time stop fighting over one card.

In the dashboard and these docs, a **quest giver** (a project) posts a **quest** (a job) to a **tAIvern** (a queue), and a free **peon** (a worker) takes it and hands back the **loot** (the result). Code and the API use the plain words.

```
     quest givers                 tAIverns server                    peons
┌──────────────────────┐      ┌──────────────────────┐      ┌──────────────────────┐
│ a .NET or Node app   │ post │ a queue per tAIvern  │ claim│ your PC              │
│ an agent, over MCP   ├─────►│ its models and keys  │◄─────┤ a friend's PC        │
│ a script, a CI job   │      │ who may join it      │      │ a rented GPU         │
└──────────┬───────────┘      └──────────────────────┘      └──────────┬───────────┘
           │                                                           │
           └── inputs and loot: peer to peer, or through your store ───┘
```

**Contents:** [What you can do with it](#what-you-can-do-with-it) · [What it runs](#what-it-runs) · [How it works](#how-it-works) · [Getting started](#getting-started) · [Posting quests](#posting-quests) · [Running your own server](#running-your-own-server) · [The repository](#the-repository)

## What you can do with it

### Queue GPU jobs from all your projects

Every project that runs a model on its own locks the GPU its own way, unknown to the others, and the second one to start runs the first out of memory. With tAIverns they all post to one queue, and on each machine one peon owns the GPU: it runs one quest at a time, with one model loaded, and the rest wait their turn.

The peon also does, once, what each project used to build for itself. It downloads the engine and the models, runs models bigger than the card by keeping their weights in RAM or reading them from disk, tries a pass that ran out of memory again, and reports progress as it goes. A project keeps what is its own, deciding what to make and checking what comes back, and posts a quest where it used to run its engine.

### Post jobs from .NET and Node

`Taiverns.Client` on NuGet and `@taiverns/client` on npm post a quest, follow its progress and collect its loot in a few lines, and both read one connection string from `TAIVERNS_URL`. A quest is a kind, its input as JSON, and its files. A quest of many pieces, such as an image for each of a hundred prompts, goes to one peon, and each piece comes back with its own result or error.

The .NET client also targets .NET Standard 2.0, for .NET Framework, Mono and Unity projects; the npm client runs on Node, with no dependencies. What each kind of quest takes and gives back is a JSON contract in [`kinds/`](kinds).

### Let coding agents use your GPU, over MCP

`taiverns mcp` is an MCP server through which an agent such as Claude Code posts quests by itself. The agent sees the tAIvern's models and every kind of quest, with a model to add for a kind that has none yet, adds one from Hugging Face when you agree, posts quests and waits for them, and has the loot saved into a folder it names, such as the project it works on.

Each quest's input is checked against its kind's contract before it is posted, and quests carry tags, so that an agent finds its quests again in a later session. One `taiverns mcp` serves every agent session on the machine, so a quest outlasts the session that posted it. It needs no GPU.

### Give cloud coding agents a GPU at home

A coding agent that runs in the cloud, such as Claude Code in the cloud, works in a sandbox that reaches the internet only over HTTPS, often through a proxy, and loads no MCP server from your repository. It can still use the GPU under your desk:

- it calls the same tools from its shell, a command at a time (`taiverns mcp call run_job …`);
- the quest's files go through the tAIvern's store, a bucket or a folder in your OneDrive or Google Drive, rather than straight to the peon;
- the peon at home only connects out: no open port, no tunnel, no VPN.

A CI job on a network that lets only HTTPS out posts its quests through the store the same way.

### Script it from the command line

The `taiverns` command covers what a script or a shell needs, with no code to write:

- **Quests:** `taiverns mcp tools` lists the agents' tools, and `taiverns mcp call` runs one, through the tAIvern's store: post a quest and wait for its loot (`run_job`), follow it up later (`get_job`), find quests by their tags (`list_jobs`), or cancel one (`cancel_job`).
- **Models:** `taiverns model add-hf` and `taiverns model add-local` add a model to a tAIvern, from Hugging Face or from files on the machine.
- **Peons:** `taiverns worker plugins` and `taiverns worker models` show what a peon lacks for the quests waiting in its tAIverns, and `taiverns worker model fetch` downloads a model before its quests come. `taiverns worker model clean` removes the files of older versions.

It comes as one executable for each system (Windows, Linux and macOS) with nothing to install, as the .NET tool `Taiverns.Worker`, and as a Docker image.

### Add GPUs wherever they are

Another PC, a laptop, a friend's machine or a rented GPU: start a peon there and the queue drains faster. A peon joins with a one-time link from the dashboard, needs no open port behind any router, and can serve several of your tAIverns at once. It picks the build of each engine that suits its GPU (CUDA for NVIDIA, Vulkan for AMD and Intel, Metal or Core ML on Apple silicon, the CPU where an engine has nothing better), asks before it downloads anything, and a watchdog starts it again if it crashes.

### Share a tAIvern with friends or a team

One server hosts many tAIverns, each with its own queue, models, keys and peons. A user opens one and owns it. A peon joins only when both its owner and the tAIvern's owner agree, and a project joins with a quest giver key the owner makes. A tAIvern's work stays in it: only the peons that joined take its quests, and only those in it see its quests, files and loot.

### Manage models by hash

Add a model from its Hugging Face link or from files on your disk: in the dashboard, from the command line, or by letting an agent do it. Every file is named by its sha256. A peon downloads a file once, and only after someone says yes; it resumes a broken download and checks what it gets. It uses the model files you already have on disk rather than downloading them again, and keeps the rest in a cache within a disk budget. When a newer file is out, or a bigger one that should fit your GPU, the **Models** tab says so, and **Update** moves the model to it; each peon's **Setup** tab then removes the old files. A tAIvern's **Models** tab also offers the models your peons already hold from your other tAIverns.

### Keep your files to yourself

The server keeps no files. A quest's inputs and loot go straight between the project and the peon, peer to peer over WebRTC, and never through a relay. Where the tAIvern's owner connected a store, the project also copies each quest's inputs there as it posts the quest, so a quest outlives a project that goes to sleep or is closed, and its loot waits there; the store also carries the files where no direct path can be made. The store is an S3-compatible bucket, such as Cloudflare R2's, or a folder of its own in their OneDrive or Google Drive.

### Replay any quest

Every quest is recorded well enough to make it again: which peon ran it, which model version with its files' hashes, which plugin and worker version, each piece's seed and settings, and the hashes of what went in and what came out.

## What it runs

Each kind of quest is a plugin built into the peon and a contract in [`kinds/`](kinds). Which models run it is up to each tAIvern's owner: any model the engine runs.

| Kind | What a quest does | Plugin, and its engine |
|---|---|---|
| `image.generate` | makes images from a prompt, with LoRAs and reference images | `stable-diffusion-cpp`: [stable-diffusion.cpp](https://github.com/leejet/stable-diffusion.cpp) |
| `image.edit` | edits an image from a prompt, with more images as references | `stable-diffusion-cpp` |
| `image.matte` | a matte of each picture's subject, to cut it out with | `onnx`: [ONNX Runtime](https://onnxruntime.ai) |
| `image.embed` | a picture's embedding, to search, group or compare pictures by | `onnx` |
| `image.detect` | the objects in a picture: their boxes, scores, classes and keypoints | `onnx` |
| `mesh.generate` | a textured 3D mesh (GLB) of one picture | `trellis-cpp`: trellis.cpp |
| `mesh.reconstruct` | a textured 3D mesh (GLB) of four pictures of a subject, all around | `pixal3d-cpp`: pixal3d.cpp, a fork of trellis.cpp |
| `mesh.rig` | a mesh (GLB) rigged for animation: a skeleton made for it, its skin weighted to the bones | `unirig`: [UniRig](https://github.com/VAST-AI-Research/UniRig), on a Python runtime of its own |
| `music.generate` | music (WAV, FLAC, MP3 or Opus) from a description, and with ACE-Step a song with sung lyrics | `acestep-cpp`: [acestep.cpp](https://github.com/ServeurpersoCom/acestep.cpp), which runs ACE-Step 1.5; `sa3-cpp`: [sa3.cpp](https://github.com/betweentwomidnights/sa3.cpp), which runs Stable Audio 3 |
| `music.cover` | another version of a song: its melody in another style, with another voice or other words | `acestep-cpp` |
| `sound.generate` | a sound effect, in the same formats, from a description | `sa3-cpp` |
| `speech.generate` | a script read aloud as an actor would, with directions and pauses, in a voice described or recorded | `llama-cpp`: [llama.cpp](https://github.com/ggml-org/llama.cpp), which runs VoxCPM2 |
| `video.render` | a film (MP4) made from its code, its pictures and its sounds | `bloodshot`: [Bloodshot](https://github.com/anomalyco/bloodshot). It is unsafe, since a film is a program: it is off until the peon's owner turns it on, and then serves only their own private tAIverns |

A new kind needs a plugin and a contract, never a change to the server. Chat with an LLM on llama.cpp, speech to text on whisper.cpp and more 3D models are among the plugins planned ([DESIGN.md](DESIGN.md#the-first-plugins)).

## How it works

- **The server is a queue, and knows nothing about AI.** It runs on Cloudflare, as a Cloudflare Worker with a Durable Object for each tAIvern's board, and anyone can deploy their own. To the server a quest is a kind, some JSON and the hashes of its files: it gives each quest to a free peon whose plugins run its kind and whose machine meets its model's needs.
- **Everyone connects out.** Projects and peons call the server, and the server never calls them, so a GPU behind any router can join.
- **The peon is thin.** It pulls a quest, pulls the model files it lacks, runs the quest in its own process through a plugin, and reports its progress and its loot. A quest whose peon goes quiet goes back to the queue when its lease ends; one that crashes a peon twice fails for good.
- **Files by hash.** Inputs, loot and model files are named by their sha256, so none is sent again to where it already is.
- **Private first.** Every project and every peon has a key of its own, and a tAIvern's work stays in it. tAIverns is built so that it can one day be public and open source: something like AI Horde for any AI task, with reputation and badges.

The theme's words are for what people see; code, the API, packages and commands use plain words:

| You see | What it is | In code and the API |
|---|---|---|
| a tAIvern | a queue, with its models, peons and quest givers | `Pool`, `/pools/{pool}` |
| a quest | a job | `Job`, `/jobs` |
| a quest giver | a project or an agent that posts quests, with a key | `TaivernsClient` |
| a peon | a worker: the program that runs quests on a machine | `Taiverns.Worker`, `taiverns worker` |
| loot | a quest's result | `JobResult` |
| the owner | the user who opened a tAIvern | the pool's owner |

## Getting started

You need a server, a tAIvern on it, a peon, a model, and a key for your project.

1. **Get a server.** If someone runs one, ask them to make you a user: you get its address and your password. Otherwise [run your own](#running-your-own-server): one button deploys it to your Cloudflare account.
2. **Open a tAIvern.** Open the server's address in a browser, sign in with your email and password, or with Google, Microsoft or GitHub where the server offers them, and press **Open a tAIvern**.
3. **Add a peon.** On the tAIvern's **Peons** tab, press **Make a join link**, and do what it says on the machine with the GPU: download one file, run one command.
   - The first time, the peon says what the quests waiting in your tAIvern need, and asks whether to install it now, with a choice of builds of the AI engine it downloads, each with its size: pick one with the arrow keys, or press Enter for the one recommended for your GPU.
   - Each start then lists the models those quests need, with their sizes, and asks whether to download them. A peon downloads a model only once you say so, there, on its page, or by starting it with `--yes`.
   - It keeps your choice of plugins, so to start it again later, run the same file with `worker` in place of `worker join <link>`.
   - While it runs, http://localhost:8790 shows what it's doing. Its **Quests** tab shows the quests waiting in your tAIvern: which this peon can take, which need a plugin or a model first, with a button to get each, which wait for their quest giver, and which can't run on this machine, and why. On the command line, `worker plugins` and `worker models` say the same.
   - The dashboard shows the same page, from anywhere: press **Control** on your peon's card, on the **Peons** tab.
   - Downloaded models go in its cache, `%LOCALAPPDATA%\taiverns\worker\models` on Windows, which its **Setup** tab names. `--models <folder>` points it at model files you already have. After a model is updated, **Setup** says how much room the old files take, and removes them.
   - To have the same peon serve another of your tAIverns, press **Add** beside it on that tAIvern's **Peons** tab: it starts taking that tAIvern's quests without being started again, and **Remove** there stops it.
4. **Add a model.** On the **Models** tab, press **Add a model**, paste the model's Hugging Face link, and follow the form.
5. **Make a key for your project.** On the **Board** tab, or later under **Keys**, make a quest giver key. The dashboard shows its connection string, `https://<key>@<server>/pools/<tAIvern id>`: the one thing your project needs, with how a project or an agent uses it. Set it as the project's `TAIVERNS_URL` environment variable. It holds the key, so keep it where you keep secrets.

Then post quests, [below](#posting-quests).

### A peon in Docker

The peon is also the Docker image `ghcr.io/michaltalaga/taiverns/worker`, which keeps its key, its model cache and its engines in a volume:

```sh
docker run -it --rm --gpus all -h $(hostname) -v taiverns:/data -p 127.0.0.1:8790:8790 ghcr.io/michaltalaga/taiverns/worker worker join <join link>
```

`--gpus all` hands it an NVIDIA GPU, with the NVIDIA Container Toolkit on Linux; `--device /dev/dri` an AMD or Intel one. Later, the same command with `worker` alone after the image starts it again.

## Posting quests

What each kind of quest takes and gives back is in [`kinds/`](kinds), a file for each kind.

### From .NET

`dotnet add package Taiverns.Client`, then:

```csharp
using Taiverns.Client;

using var taiverns = new TaivernsClient(); // reads TAIVERNS_URL
var job = await taiverns.PostAsync("image.edit", new { prompt = "turn it into a watercolour" }, [new FileInfo("photo.png")], new JobOptions(Model: "<the model's name>"));
var loot = await job.ResultAsync();
await taiverns.DownloadAsync(loot.Files[0], new FileInfo("watercolour.png"));
```

The photo and the loot go straight between your project and the peon, so keep the client until the quest ends. [Its README](clients/dotnet/Taiverns.Client/README.md) shows progress, quests of many pieces, and more.

### From Node

`npm install @taiverns/client`, then:

```ts
import { TaivernsClient } from "@taiverns/client";

const taiverns = new TaivernsClient(); // reads TAIVERNS_URL
const job = await taiverns.post("image.edit", { prompt: "turn it into a watercolour" }, { model: "<the model's name>", files: ["./photo.png"] });
const { files } = await job.result();
await taiverns.download(files[0]!, "./watercolour.png");
taiverns.close(); // once its quests have ended
```

[Its README](clients/npm/README.md) has the rest.

### From an agent, over MCP

Start one `taiverns mcp` for your tAIvern on the agent's machine. It comes in the same program as the peon, and needs no GPU: download the file the dashboard offers with the connection string, or install the .NET tool, `dotnet tool install -g Taiverns.Worker`, whose command is `taiverns`.

```sh
taiverns mcp --port 8791 --url '<connection string>'
```

It prints the line that adds it to Claude Code for every project, `claude mcp add -s user --transport http taiverns http://localhost:8791/mcp --header "Authorization: Bearer <token>"`, and every session then shares it, so a quest outlasts the session that posted it. An agent sees your tAIvern's models and what each kind of quest takes, adds a model when none fits, posts quests, and has their loot saved into a folder it names, such as one of your project's.

For a `taiverns mcp` that each session starts and ends instead:

```sh
claude mcp add taiverns -e 'TAIVERNS_URL=<connection string>' '--' taiverns mcp
```

Use the downloaded file's whole path in place of `taiverns` if you didn't install the .NET tool. The quotes around `--` are for PowerShell, which otherwise drops it before an npm-installed `claude`.

### From a shell, or an agent in the cloud

An agent that has a shell but loads no MCP server, as Claude Code in the cloud loads none of a repository's, runs the same tools a call at a time, with `TAIVERNS_URL` set:

```sh
taiverns mcp tools
taiverns mcp call run_job --args '{"kind": "image.generate", "model": "my-image-model", "input": {"prompt": "a tavern"}, "tags": ["my-project"]}'
taiverns mcp call get_job --args '{"id": "<the quest id>"}'
```

It goes through the tAIvern's store, which its owner connects on the **Storage** tab: the quest's files go there first, so the command may end before a peon takes the quest, and a later `get_job` saves its loot.

### Behind a firewall or a proxy

A project whose machine lets only HTTPS out, as many CI runners and cloud sandboxes do, has no direct path to a peon: its tAIvern needs a store, and its network must allow the server's address and the store's. In Node behind a proxy, set `NODE_USE_ENV_PROXY=1`. [The Node client's README](clients/npm/README.md#behind-a-firewall-or-a-proxy) has the details.

A tAIvern's owner connects its store on its **Storage** tab: a bucket (R2's, or any S3-compatible one), or a folder of its own in their OneDrive or Google Drive, which they just sign in to. Then a project can hand its files over and go, and model files from your computer have somewhere to live.

## Running your own server

It runs on Cloudflare, so you need a Cloudflare account. The quickest way is the button:

[![Deploy to Cloudflare](https://deploy.workers.cloudflare.com/button)](https://deploy.workers.cloudflare.com/?url=https://github.com/michaltalaga/taiverns)

It copies this repository into your GitHub or GitLab account and deploys the server from that copy to your Cloudflare account, with nothing to install. Keep the settings it suggests. Cloudflare then deploys the server again each time you push to your copy.

Or deploy it from a terminal, with [Node.js](https://nodejs.org) and [Git](https://git-scm.com):

```sh
git clone https://github.com/michaltalaga/taiverns
cd taiverns
npm ci
npx wrangler login
npm run deploy -w @taiverns/server
```

Either way, Cloudflare gives you the server's address: the button's page shows it once the deploy ends, and the last command prints it. Open it straight away and set the server up with your name and email: whoever does it first is its admin, so don't leave a new server waiting. The server makes your password and shows it once, for your browser or password manager to keep. You then sign in with your email and that password, and make the other users under **Users**.

To offer OneDrive and Google Drive as stores, and signing in with Google, Microsoft or GitHub, register an app with each provider for your server, as [DESIGN.md, "The server"](DESIGN.md#the-server) says. To try it all on one Windows computer instead, `.\dev.ps1` runs the server at http://localhost:8787.

## The repository

| Folder | What it holds |
|---|---|
| [`server/`](server) | the server: its API, a Cloudflare Worker in TypeScript; the dashboard; and the code they share |
| [`clients/dotnet/`](clients/dotnet) | `Taiverns.Client`, the .NET client |
| [`clients/npm/`](clients/npm) | `@taiverns/client`, the Node client |
| [`workers/dotnet/`](workers/dotnet) | `Taiverns.Worker`, the peon and its plugins, with `taiverns mcp`, and its Dockerfile |
| [`kinds/`](kinds) | each kind's contract: what a quest takes and gives back |

- [CONTEXT.md](CONTEXT.md): what tAIverns is for, the problems it solves, and every decision, with what was weighed.
- [DESIGN.md](DESIGN.md): how it is built and released.

## Licence

MIT ([LICENSE](LICENSE)), copyright the tAIverns contributors.
