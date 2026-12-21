# @taiverns/client

Post AI quests to a tAIvern from Node; any free peon takes them, and you get the loot back.

tAIverns is one queue for every AI job of every project. A tAIvern is a queue of its own, which peons (workers on machines with a GPU) and quest givers (your projects) join. This package is a quest giver: it posts a quest, follows its progress, and collects its loot. No kind of work is built in: a quest is a kind (`image.edit`, `llm.chat`, …), some JSON, and files, and a plugin on the peon does the work.

In code everything has its plain name: a tAIvern is a pool, a quest is a job, a peon is a worker, and the loot is the job's result.

## Install

```sh
npm install @taiverns/client
```

It needs Node 26 or newer, and nothing else: no dependencies. It is ESM with types, and CommonJS too. Direct transfer's WebRTC layers (werift's, pure TypeScript) are bundled in, with their licences in `dist/THIRD-PARTY-NOTICES.md`.

You need a pool's connection string, which the dashboard shows when the pool's owner makes a key for a quest giver (a client key) on the pool's page: `https://<key>@<server>/pools/<pool id>`, the server, the pool and the key in one value. Set it as the environment variable `TAIVERNS_URL`, and the client reads it from there. It holds the key, so keep it where you keep secrets.

## Post a quest

```ts
import { TaivernsClient } from "@taiverns/client";

const taiverns = new TaivernsClient(); // reads TAIVERNS_URL; or new TaivernsClient("https://<key>@taiverns.example/pools/<pool id>")

const job = await taiverns.post("image.edit", { prompt: "turn it into a watercolour", seed: 42 }, { model: "my-image-model", files: ["./photo.webp"] });

for await (const progress of job.progress()) console.log(progress.stage, progress.step, "/", progress.steps);

const { output, files } = await job.result<{ width: number; height: number }>();
await taiverns.download(files[0]!, "./watercolour.webp");

taiverns.close(); // once its quests have ended
```

- `new TaivernsClient(connectionString?, options?)` takes the connection string, or reads it from `TAIVERNS_URL` (`connectionStringVariable`) when given none. One that isn't a connection string throws an error that says what is wrong, without repeating it. The options are `lootFolder` (below), and a `fetch` and a `WebSocket` of your own. The server, the pool's id and the key can also be given apart: `new TaivernsClient("https://taiverns.example", "<pool id>", "<key>", options)`.
- `post(kind, input, options)` hashes the input files and posts the job; the files stay here until a peon takes the job. The input is the kind's own JSON: each built-in kind's contract, in [`kinds/`](https://github.com/michaltalaga/taiverns/tree/main/kinds) in the repository (`image.generate.json`, …), says what its input takes, which files it needs, and what it gives back. The options say how to run it, each left to the server's default when left out: `model` (a model of the pool, by name, or `"my-image-model@2"` for one version), `requirements` (`{ gpu: ["cuda"], vramGb: 8 }`), `priority` (`{ class: "interactive", value: 0 }` goes before batch jobs), `timeoutSeconds`, `maxAttempts`, `idempotencyKey` (posting again with the same key returns the job already posted), and `tags` (`["my-project", "thumbnails"]`, words to find the job by later, where one key posts for several projects or agents: at most `maxTags`, 16).
- `job.progress()` yields the peon's progress until the job ends. `taiverns.events(id)` yields every event: the job's `state` at each change, `progress`, and its `end`. Both follow the job again if the connection drops.
- `job.result<T>()` waits for the end. It gives the loot, `output` (the kind's JSON, typed as you say), `files` (by sha256), and the `seed` and `parameters` the peon ran with, or throws a `JobFailedError` whose `job` says how it ended.
- `postTodos(kind, todos, options)` posts a job of several todos, each `{ input, files }`, which one peon runs together: one embedding for each of ten images, one image for each of ten prompts. `job.results<T>()` gives each todo's loot, in order, or its `error`: one todo that fails doesn't fail the others. A job holds at most `maxTodos` todos (256) and `maxJobFiles` input files (1,024), and each todo's input at most `maxJsonBytes` (4 MiB) of JSON; post more work as more jobs.
- `job.cancel()`, `job.refresh()`, and `taiverns.get(id)`, `taiverns.find(id)` (a job posted before, to follow), `taiverns.cancel(id)`.
- `taiverns.list({ states, tags })` goes through the key's account's jobs, newest first: those in `states` (`openStates` for those still open), and of those, the ones that carry every tag in `tags`.

## Files

Files never travel inside JSON: each is named by its sha256. A file can be a path, a `file:` URL, a `Blob`, or a `Uint8Array`. Files on disk are hashed and sent a slice at a time, so a file of tens of GB is never held in memory.

**A quest's files go directly** between this client and the peon that takes it, peer to peer, with no server in between, and so does its JSON: each todo's input, and its output, travel as files, and the server keeps only their hashes. The client follows each quest it posts until the quest ends: it hands the peon the input files, and takes the loot into its loot folder (the `lootFolder` option; a folder under the system's temporary one by default), from which `download` and `readFile` give it. So keep the client, and the input files, until your quests end; `close()` stops it. One client follows all its quests, those it serves and those you read the events of, over one WebSocket to the tAIvern, open while it follows any.

**A pool with a store,** if its owner connected one, also gets a copy of each quest's input files and documents as soon as the quest is posted, while the client still hands them over directly. Once they are there, the quest needs nothing more of the client: close it, or let the process end, and a peon still runs the quest, its loot waits in the store, and `find` and `download` collect it later, from any client. The store also carries the files when no direct path can be made; with no store, the attempt then fails and is tried again.

A pool with a store also takes files before a quest is posted:

```ts
const sha256 = await taiverns.upload("./photo.webp"); // unless the pool has it already
const job = await taiverns.postUploaded("image.edit", { prompt: "…" }, [sha256]); // postUploadedTodos for several todos

await taiverns.download(sha256, "./copy.webp"); // resumes an earlier try, and checks the hash
const bytes = await taiverns.readFile(sha256); // a small file, into memory, checked too
```

### Behind a firewall or a proxy

The client reaches the server and, when the pool has a store, the store's own addresses, all over HTTPS: files go up and come down by the links the server hands out. For R2, that is `<account id>.r2.cloudflarestorage.com`; for Google Drive, `www.googleapis.com`; for OneDrive, the hosts its upload and download links name, which differ between personal and work accounts. A machine whose network allows only some hosts must allow them all.

A direct path to a peon needs UDP. Where only HTTPS gets out, as in many CI runners and cloud sandboxes, there is never one, so the pool needs a store: without one, each attempt at a quest fails as `noDirectPath`, even a quest whose only input is JSON.

Behind an HTTPS proxy, start Node with `NODE_USE_ENV_PROXY=1`, so that its `fetch` and `WebSocket`, which the client uses, go through `HTTPS_PROXY`. Without it, Node ignores the proxy.

## Models

Each tAIvern has its own models. A model's name points at one of its versions, and a version is a set of files by hash with the plugin that runs it. Any key of the pool reads them; the pool's owner adds them, with their account key or one of their own quest givers' keys, so that an agent that finds it needs a model can add it itself.

```ts
import { HuggingFace } from "@taiverns/client";

// From the Hugging Face hub: hashes from the hub's metadata, nothing downloaded; peons fetch the files from the hub.
await taiverns.addHuggingFaceModel("my-image-model", "my-org/my-image-model", { diffusion: "model.safetensors" }, { plugin: "stable-diffusion-cpp", kinds: ["image.generate"] }, { hub: new HuggingFace({ token: process.env.HF_TOKEN }) });

// From files on this machine: hashed, and uploaded to the pool's store unless it has them. The pool needs a store.
await taiverns.addLocalModel("my-own-model", { diffusion: "./model.safetensors" }, { plugin: "stable-diffusion-cpp", kinds: ["image.generate"] });

// Files that find each other by name, as a network its weights beside it: each with the path it has in the model's folder.
await taiverns.addLocalModel("my-matting-model", { model: { file: "./onnx/model.onnx", path: "onnx/model.onnx" }, data: { file: "./onnx/model.onnx_data", path: "onnx/model.onnx_data" } }, { plugin: "onnx", kinds: ["image.matte"] });

const models = await taiverns.listModels();
const versions = await taiverns.listModelVersions("my-image-model"); // newest first
await taiverns.setCurrentModelVersion("my-image-model", 1); // point the name back
```

Each file keeps a name, its `path` in the folder a peon hands the model over in: a hub's file its path in the repository, a local file its own name unless another is given. Adding a version just like the current one changes nothing, so an agent can repeat itself. `addModelVersion` adds one whose files are given by hash, each with its `path`, or none of them with one.

## Errors and stopping

The server's refusals throw a `TaivernsError`, with the HTTP `status`, the server's `code` (`"notFound"`, `"forbidden"`, …) and its message. Every call takes `{ signal }`, an `AbortSignal` that stops it.

## Licence

MIT, © the tAIverns contributors.
