# tAIverns

**Post AI quests; any free peon takes them.**

tAIverns is one queue for AI work, shared by every project that needs a GPU, for as many as want one. Each is a tAIvern, with a queue of its own: a user opens one and owns it, and peons and quest givers join it, each with its owner's consent and the tAIvern's.

- **A project posts a job:** generate an image, edit one, embed it, run an LLM, make a 3D model.
- **A thin worker on any machine with a GPU takes it.** It fetches the model files it lacks, by hash, runs the job in-process through a plugin, and hands back the result.
- **The server is central.** Projects reach it through a NuGet or an npm package.

No use case is built in: each kind of job is a plugin on the worker and a call in the client.

It starts with one private tAIvern, on our own machines and for our own projects. It is built so that it can one day be public and open source: something like AI Horde, for any AI task, with reputation and badges like Stack Overflow's, where anyone can open a tAIvern of their own.

This document says how tAIverns is built, and the plan, at its end, the order of the work; the code says which parts exist. What it is for, the problems it solves, each decision with what was weighed and turned down, and what already exists are in [CONTEXT.md](CONTEXT.md). Read that first.

The why, in short:

- every project rebuilds its own AI tooling;
- projects can't run at once, because each locks the GPU its own way, unknown to the others.

One queue and one worker that owns the GPU fix both, even on one machine. Each extra machine is then one more worker.

## The parts

```
 quest givers (projects)                        tAIverns (server, Cloudflare)
 ┌───────────────────────┐                     ┌─────────────────────────────┐
 │ a .NET app ·          │──┐                  │ quest boards one per        │
 │   Taiverns.Client     │  │                  │              tAIvern        │
 │ a Node app ·          │──┼── post, watch, ─►│ models     one list per     │
 │   @taiverns/client    │  │   collect loot   │            tAIvern, by hash │
 │                       │  │                  │ file store   inputs,        │
 │ anything over HTTP    │──┘                  │              outputs, models│
 └───────────────────────┘                     └──────────────▲──────────────┘
                                                              │ claim, fetch, report
                         ┌────────────────────────────────────┼──────────────────────┐
                 ┌───────┴────────┐                  ┌────────┴───────┐      ┌───────┴────────┐
                 │ peon           │                  │ peon           │      │ peon           │
                 │ your PC, 8 GB  │                  │ another PC     │      │ a rented GPU   │
                 │ plugins, cache │                  │ plugins, cache │      │ plugins, cache │
                 └────────────────┘                  └────────────────┘      └────────────────┘
```

- **The server** (on Cloudflare) hosts the tAIverns. A user opens a tAIvern and owns it; peons and quest givers join it, one key at a time, and the quest givers' quests go to its peons (CONTEXT.md, decision 33). The server holds:
  - a quest board for each tAIvern: its jobs, their leases and their progress, and its models: what each is made of, by file hash;
  - the directory: the users, their keys, their tAIverns, and which peons and quest givers have joined which;
  - the file store: inputs, outputs and model files, by hash.

  It knows nothing about AI: a quest is a kind, some JSON, some file hashes and what it needs.
- **The peons** (the workers) are thin. Each serves the tAIverns it has joined: it pulls a quest from any of them, pulls the model files it lacks, runs the quest through a plugin, reports progress and hands in the loot.
- **The quest givers** (the projects) post to one tAIvern each, through a client package, `Taiverns.Client` on NuGet or `@taiverns/client` on npm, or the HTTP API directly.

Everyone connects out to the server. No peon needs an open port, so a GPU in any house, or a rented one, can join.

## Words

The theme is for what people see: the dashboard, the README, the logo, levels and badges. Everything people type uses plain words: code, the API, packages, commands and configuration. Anyone reading the code or calling the API then knows at once what a job or a worker is, without a glossary, and the theme can change or grow without renaming anything people depend on (CONTEXT.md, decision 17). These docs use the theme in prose and the plain words in code.

| What people see | What it is | In code and the API |
|---|---|---|
| tAIverns | the server, and the site people use | a Cloudflare Worker named `taiverns`, with a Durable Object for each pool and one for the directory |
| a tAIvern | a pool: a user's queue, which workers and clients join | `Pool`, `/pools/{pool}`, under which are its `/jobs`, `/models`, `/files` and `/workers` |
| quest | a job | `Job`, `/jobs` |
| todo (no theme word) | one piece of a quest's work: its input and files, and its loot or why it failed | `Todo`, `TodoResult` |
| quest giver | a client: an app or project with a key | `TaivernsClient`, in `Taiverns.Client` and `@taiverns/client` |
| peon | a worker: the program that runs jobs | `Taiverns.Worker`, `/workers`, the image `taiverns/worker`, the command `taiverns worker` |
| user (no theme word) | a person, with an account | `Account`, `/accounts` |
| owner | the user who opened a tAIvern | the pool's owner, `ownerAccountId` |
| loot | a job's result, one for each todo | `JobResult` |
| the innkeeper | the scheduler | `Scheduler`, inside the server |
| model (no theme word) | a model, and its versions | `Model`, `ModelVersion`, `/pools/{pool}/models` |
| gold (later) | credits | `Credits` |
| XP (later) | reputation | `Reputation` |
| Novice … Guildmaster (later) | a level | display values only |

Users own tAIverns, peons and quest givers. A peon joins a tAIvern only if both its owner and the tAIvern's owner agree, and may serve several; a quest giver (a project) joins one tAIvern, if its owner lets it in. A user's peons earn gold for them, and their quest givers spend it.

For example: a user has two projects and one PC. That is one tAIvern, two quest givers and one peon. A friend lends a GPU: their peon joins the tAIvern. A friend's project either joins that tAIvern as another quest giver, or the friend opens a tAIvern of their own and invites the first user's peon.

A Cloudflare Worker is Cloudflare's name for code it runs on request, and has nothing to do with tAIverns' workers (the peons). These docs always write it in full: "Cloudflare Worker".

What is published:

- `Taiverns.Client` (NuGet) and `@taiverns/client` (npm): what a project uses to post jobs.
- A package of contracts per kind, such as `Taiverns.Kinds.Image`: a kind's input and result types, shared by the projects that post it and the plugin that runs it, as the kind's contract in `kinds/` says them ("An agent as quest giver"). The .NET package is the reference, since plugins run in the .NET worker. Its npm twin (`@taiverns/kinds-image`) is written by hand when a Node project first needs one.
- The worker, the command `taiverns`, three ways (CONTEXT.md, decision 40):
  - one executable per OS and CPU, attached to each release of the repository on GitHub: `taiverns-win-x64.exe`, `taiverns-linux-x64`, `taiverns-linux-arm64` and `taiverns-osx-arm64`. It needs nothing installed first. It is one file of about 50 MB, compressed, with the .NET and ASP.NET Core runtimes inside, and its symbols, so that a crash's stack trace has its lines. It runs without ICU, which a Linux machine may lack, since nothing in it depends on a culture. It isn't trimmed: the JSON is read by reflection, which trimming can break. It isn't signed yet, beyond the ad hoc signature without which Apple silicon runs nothing;
  - the .NET tool `Taiverns.Worker` on NuGet, for machines with the .NET SDK 10 or newer: `dotnet tool install -g Taiverns.Worker`, or `dnx Taiverns.Worker -- worker …` to run it without installing (without the `--`, dnx takes the worker's options, such as `--server`, as its own). It runs on a newer .NET too;
  - the Docker image `taiverns/worker`, on GitHub's registry as `ghcr.io/<the repository's owner>/taiverns/worker`, for linux/amd64 and linux/arm64, made from the Linux executables (CONTEXT.md, decision 46; "The peon in Docker", below).
- The server isn't a package: it is deployed from the repository to a Cloudflare account.

Casing:

- **tAIverns** is the brand: logo, headings, prose. One group is **a tAIvern**.
- **Taiverns** in .NET: `Taiverns.Client`, `Taiverns.Worker`, `Taiverns.Kinds.Image`.
- **taiverns** everywhere else: npm `@taiverns/…`, the command `taiverns`, the repository, the Cloudflare Worker and the Docker image `taiverns/worker`. Docker image names and npm packages must be lowercase.

## Principles

1. **The server knows nothing about AI.** It matches a quest's kind and requirements to what the peons declared, and that's all. A new kind of AI work needs a plugin and a client call, never a change to the server.
2. **Everyone connects out.** Quest givers and peons call the server; the server never calls them.
3. **Files never travel inside JSON.** Every file (an input image, an output, a preview, a model's weights) is stored and named by its sha256. A file the server already has is never uploaded again, and a file a peon already has is never downloaded again. A quest's own JSON, its todos' inputs and outputs, travels as files do, so the server holds only their hashes (CONTEXT.md, decision 55).
4. **One quest at a time per peon, and one model loaded.** A peon runs one quest, all of its todos, at a time, on its GPU or its CPU, never one on each. It unloads one plugin's model before another plugin loads its own.
5. **Every quest is recorded well enough to replay it:**
   - which peon ran it;
   - which model version, and its files' hashes;
   - which plugin, and the worker's version;
   - each todo's seed and parameters, in its output document;
   - the input and output hashes, documents and files.

   That record is what checking results and reputation will be built on later.
6. **Private first.** A private tAIvern for our machines and our projects, then friends invited to it, then perhaps public tAIverns for everyone. Each step is taken only once the one before it works, and private tAIverns stay private when public ones open.
7. **A tAIvern's work stays in it.** Only the peons that have joined a tAIvern take its quests, and only those in it see its quests, its files and its loot. What a quest giver or a peon from another user's account may see is open (open questions).

## A quest's life

```
queued ──claim──► leased ──first progress──► running ──► succeeded
   ▲                 │                          │   └──► failed
   └── lease expired (attempts + 1) ────────────┘   └──► cancelled
```

- **Todos.** A quest is a list of todos, one or more, all of its kind and run with its model version: one embedding each for ten images, or one image for each of ten prompts (CONTEXT.md, decision 55). Each todo has its own input, a JSON document, and its own input files. One peon takes the whole quest and hands back the whole quest: for each todo, its output and output files, or its own error. A quest giver that wants work spread over several peons posts smaller quests.
- **Claim.** A peon keeps a WebSocket open to each tAIvern it serves and says over each when it is free. That tAIvern's innkeeper picks the best quest for it (see below), offers it over the socket, and leases it to that peon for, say, 60 seconds.
  - A peon runs one quest at a time across all its tAIverns. Once it takes one, it tells the others it is busy.
  - If two tAIverns offer at once, it takes one and declines the other, whose quest goes back on its board at once.
- **Heartbeat.** While it works, the peon sends a heartbeat over its WebSocket every few seconds. Each heartbeat renews the lease and carries progress:
  - which todo, out of how many;
  - the stage;
  - the steps done, out of how many;
  - a message;
  - now and then, a preview, uploaded by hash like any other file: the heartbeat carries only its hash.

  The server passes progress on to the quest giver as it comes. A plugin may report faster than the heartbeats, and a stage may begin and end between two of them, so the peon sees to it that the quest giver hears every stage, in order, each with the last progress reported in it (CONTEXT.md, decision 49):
  - a report that begins another stage, the quest's first among them, or the same stage of the next todo, goes at once, in a heartbeat of its own, after the last report of the stage before if no heartbeat carried it yet;
  - within a stage, the next heartbeat carries the latest report, and the steps in between may be skipped;
  - before the peon reports the quest's end, which goes over HTTP, it sends over its WebSocket what the plugin reported last;
  - what the WebSocket couldn't take while it was closed goes once the peon has connected again.

  A stage is a part of the work, which changes a few times in a todo (loading, sampling, decoding), not at every step, so this costs a few messages a todo.
- **Cancel.** The quest giver can cancel. The server tells the peon over its WebSocket, and the peon stops mid-pass.
- **Delete.** An ended quest can be deleted, with its input and loot (CONTEXT.md, decision 71): by its own account's account key, the tAIvern's owner's or an admin's, on its page in the dashboard or with `DELETE /pools/{pool}/jobs/{id}`. An open quest is cancelled first.
  - It goes from every list, count and view: reading it, or following it, answers `gone` (410), and its idempotency key is free for a new quest.
  - Its input files and documents and its loot go from the tAIvern's store at the board's next wake, each once no other quest or model version names it ("Files", "Deleting files").
  - Its row and attempts stay on the board as its record (principle 5), which no call shows, and its peon's counts keep its attempts.
  - The peon's page deletes a quest from what it shows apart, and its tAIvern keeps it ("The peon's page").
- **Done.** The peon hands the loot over by hash, each todo's output document with its files, and reports the quest done, with a result for each todo and its record. It reports over HTTP and repeats the request until it is accepted, so a dropped socket can't lose the outcome. The server's answer to that report is how the attempt ended, on the peon's page too: a cancel the peon hears while it reports changes nothing, whether it ended the attempt first, and the report is refused, or crossed the report, as the cancel that answers a heartbeat reaching the server after it. The quest succeeds when any of its todos did.
- **A peon vanishes.** Its heartbeats stop, the lease runs out, and the quest goes back on the board with one more attempt counted. So a quest may run more than once, and a plugin must give the same result when it does (results are kept by quest id).
- **A plugin fails.** By default, a todo that fails in its plugin (a bad prompt, an image it can't read) fails for good: it would fail the same way on every GPU, and GPU time is dear. It is that todo's error, and the peon goes on with the next. A quest whose every todo failed fails, with the first todo's error, and keeps each todo's. A failure a plugin marks as worth another try, such as running out of memory, fails the attempt, as a crash, a timeout or a model that won't load does: the quest goes back on the board, every todo with it.
- **Time.** A quest's `timeoutSeconds` is for each todo: an attempt may run that long for each of its todos, from its offer, and then fails as timed out.
- **A quest crashes its peon twice.** It is failed, not retried: one bad input must not bring down every peon in turn.
- **Posting twice.** A quest giver may give a quest an idempotency key. Posting the same key again returns the quest already posted.
- **Tags.** A quest giver may give a quest tags, words to find it by later, such as the project, the task or the session it was posted for, where one key posts for several, as `taiverns mcp` posts for every agent on its machine (CONTEXT.md, decision 59). The quest keeps them as posted, and a peon isn't given them.
- **A quest giver that starts again** finds the quests it left: its key lists its own account's quests, newest first, those still open alone if it asks (`GET /pools/{pool}/jobs?state=queued&state=leased&state=running`), and those that carry every tag it gives (`&tag=…`). It follows each again, or cancels it.
- **A quest left with its quest giver.** A queued quest whose input files or documents only its quest giver has, with no store holding them, waits for that quest giver to serve them ("Files"), but not for ever (CONTEXT.md, decision 51):
  - Once its quest giver has been away for the quest's time, the quest is cancelled, and its `error` says why: the code `clientAway`. A cancel by a person has no `error`.
  - The time is the quest's own `clientAwaySeconds`, which its quest giver gives when it posts; or else the tAIvern's, which its owner sets on the dashboard's Settings tab (`PATCH /pools/{pool}/settings`); or else an hour. From a minute to a week.
  - The time runs from the post, or from when the last client serving the quest went, and stops while one serves it again. While it runs, the quest says until when it waits (`waiting.until`). A change to the tAIvern's setting counts for times that start after it.
  - A quest a peon holds is left to it, since the peon already has its inputs or fails the attempt. If the quest goes back on the board after its time, with its quest giver still away, it is cancelled then.
  - A quest whose files reach the store meanwhile, or that is followed again, waits on as any other.

### What a quest holds

| Field | |
|---|---|
| `id` | the server's |
| `pool` | the tAIvern it was posted to |
| `kind` | `image.generate`, `image.edit`, `image.embed`, `image.detect`, `llm.chat`, `mesh.generate`, `mesh.reconstruct`, … |
| `todos` | one or more, each with its input, the kind's own JSON as a document by sha256 and size (or none), and its input files, by sha256 |
| `model` | the model's name, as posted ("my-image-model", or "my-image-model@3" for version 3) |
| `modelVersion` | the version the name was resolved to when the quest was posted, recorded with its files' hashes and its plugin |
| `requirements` | what the peon must have: `{ "gpu": "cuda", "vramGb": 8 }`, over the model version's own |
| `priority` | interactive or batch, and a number |
| `timeoutSeconds` | how long each todo may run |
| `maxAttempts`, `idempotencyKey` | |
| `tags` | words to find it by, as its quest giver gave them |
| `clientAwaySeconds` | how long it waits for its quest giver once that quest giver has gone, while only it has the quest's input files; null for the tAIvern's setting |
| `client` | the quest giver's key |
| **result** | for each todo, in order: its output document by sha256 and size, `{ output, seed, parameters }`, and its output files by sha256; or its error |
| **record** | worker, model hash, plugin and the worker's version, timings, how the files went, attempts, how each attempt ended |

The board keeps no quest's input or output, only their hashes: the quest giver's work stays with the quest giver and the tAIvern's store (CONTEXT.md, decision 55).

### Limits

What a quest may hold, checked when it is posted, each refused with an error that says what to do (`server/shared`: `maxTodos`, `maxJobFiles`, `maxResultFiles`, `maxJsonBytes`, `maxTags`, `maxTagLength`; `JobLimits` in .NET):

| | at most |
|---|---|
| todos in a quest | 256: post more as other quests |
| input files listed across its todos | 1,024, a file two todos list counting twice |
| output files in its result | 4,096 |
| one todo's input or output document | 4 MiB: put what is big in a file of its own |
| tags | 16, each of 1 to 100 characters and no control characters, matched as written; a tag given twice is kept once |

With them a quest's row on its board stays well under the 2 MB a value of a Durable Object's SQLite may hold, and a peon reads a document in memory.

## The innkeeper: who gets which quest

Each tAIvern has its own innkeeper, which chooses among that tAIvern's quests. Between tAIverns, a peon takes the first offer (see "Claim", above).

1. **Can it?** The peon has a plugin for the kind (for a quest with a model, the plugin its version names, at that version or newer) and meets the requirements. A peon that downloads no model by itself, as one started without `--yes` (it says so when it registers, `downloadsModels`), must also have the files of the quest's model on its disk: it takes the quest once a person has fetched the model ahead ("The peon's setup"; CONTEXT.md, decision 48). Meanwhile the quest says it waits as for a busy peon ("Open questions").
2. **Which quest is cheapest for it?** The peon says which model files it has loaded and which are in its cache; the tAIvern knows which of its model versions those make.
   - A quest for the model already loaded comes first.
   - Then one whose model's files are all on its disk.
   - Last, one whose model it must download, for a peon that downloads models by itself, which can take half an hour for 20 GB.

   Loading a model takes longer than a pass, so this matters more than anything but priority.
3. **Priority.** On one GPU, a two-minute image pass makes everything else wait up to two minutes. Interactive quests (an embedding someone is waiting for) go before batch ones at the next pass.
   - A peon runs one quest at a time (principle 4), so an interactive quest waits for the pass in progress, even when its model could run on the CPU.
   - Later, a small model's quest may run on the CPU beside a GPU quest, within a RAM budget the peon declares (CONTEXT.md, decision 14).
4. **Batches are quests of many todos.** The innkeeper doesn't group quests: a quest giver that has work for one model posts it as one quest of several todos, which one peon takes whole (CONTEXT.md, decision 55).

## Models

Each tAIvern has its own models, which no other tAIvern sees (CONTEXT.md, decision 27). There is no shared catalog: a model listed in several tAIverns repeats only its short description, since its files are stored once, by hash. They are data on the server, kept on the tAIvern's board, never a file in the repository.

A model's name is only a label, like a Docker tag (CONTEXT.md, decision 28). A model has versions, and the name points at one of them:

```json
{
  "name": "my-image-model",
  "version": 2,
  "plugin": "stable-diffusion-cpp",
  "pluginVersion": "1.2",
  "kinds": ["image.generate", "image.edit"],
  "files": [
    { "role": "diffusion",    "sha256": "…", "size": 12000000000, "url": "https://…", "path": "unet/model.safetensors" },
    { "role": "vae",          "sha256": "…", "size": 250000000,   "url": "https://…", "path": "vae/model.safetensors" },
    { "role": "text-encoder", "sha256": "…", "size": 5000000000,  "url": null,        "path": "text-encoder.gguf" }
  ],
  "requirements": { "gpu": ["cuda", "vulkan"], "ramGb": 16 },
  "licence": "…",
  "defaults": { "steps": 30, "cfg": 4.5 },
  "source": "huggingface:my-org/my-image-model@<commit>"
}
```

- **A version** is a set of files, each with a role, a sha256, a size, where to download it, and its name: a URL, such as a model hub's, or none when the file is in the tAIvern's file store. It names the plugin that runs it and, if it needs one, the plugin's version: a peon takes its quests only with that plugin at that version or newer. Each attempt records the exact plugin version that ran it (CONTEXT.md, decision 29).
- **Each file keeps its name** (CONTEXT.md, decision 54): its `path` in the version's folder, relative, with `/` between folders, under which the peon hands it to the plugin, so that files that find each other by name, as an ONNX network finds its weights beside it, or sharded weights their index, do. A version names all its files, or none, as one added before files had names. The server checks the names with the dashboard's code (`@taiverns/shared`): no `.` or `..` in them, nothing Windows refuses, changes or reserves, at most 255 characters, no two the same without regard to case, and no file where another has a folder.
- **Adding a version** moves the name to it. Old versions stay, so that an old quest can be replayed, and the files they name are kept as long as they exist. A name can be pointed back at an older version. Adding a version just like the current one changes nothing, so that an agent can repeat itself.
- **Removing a version** is the owner's, or an admin's, with an account key (`DELETE /pools/{pool}/models/{name}/versions/{n}`), on the Models tab (CONTEXT.md, decision 61). The version stays on the board as a record, hidden from the lists, and no new quest runs with it, `name@n` included; its number is never given again, and the quests that ran with it keep their own copy. The version the name points at can't be removed: point the name at another first, or remove the model with all its versions (`DELETE /pools/{pool}/models/{name}`). Neither is removed while an open quest runs with it. The files a removed version named are deleted when the time model files are kept has passed, unless something else names them ("Files"). A model added again under a removed name starts with the next number.
- **A quest is resolved when it is posted.** The server turns the quest's model name into the version it points at then, or the version the quest names (`my-image-model@1`), and records the version, with its files' hashes, on the quest. The version's requirements apply beneath the quest's own, and its kinds must include the quest's.
- **The peon keeps no catalog.** It gets the version with the quest, downloads the files it lacks by hash, and hands them to the plugin the version names, with the version's defaults. It tells each tAIvern which model files it has, and the tAIvern works out which of its versions those make: that is what the innkeeper and the dashboard go by.
- **Licences.** The licence is on each version because, once others run peons, each peon accepts only the licences its owner chooses.

### Adding a model

The usual way in is an agent working on a project: it finds it needs a model and adds it, with no person clicking anything (CONTEXT.md, decision 30). The tAIvern's owner adds models with their own account key or one of their own quest givers' keys, and admins too. A quest giver of another account adds none, nor does a peon's key: a peon only reports what it has and runs what it is given. Every key of the tAIvern reads its models.

| Call | |
|---|---|
| `POST /pools/{pool}/models/{name}/versions` | adds a version and points the name at it: plugin, kinds, files by hash, and the rest |
| `GET /pools/{pool}/models`, `GET /pools/{pool}/models/{name}` | the models, each with its current version |
| `GET /pools/{pool}/models/{name}/versions`, `…/versions/{n}` | a model's versions, newest first, or one |
| `PUT /pools/{pool}/models/{name}/current` | points the name at another version |

Two commands of the general `taiverns` command line, each a call of `Taiverns.Client` too, do the work around it. They run with the owner's account key or one of the owner's quest giver keys:

- **From a model hub:** `taiverns model add-hf --pool … --name my-image-model --repo my-org/my-image-model --file diffusion=model.safetensors --plugin stable-diffusion-cpp --kind image.generate` reads the Hugging Face hub's metadata for the repository at a revision, pinned to its commit. The hub keeps big files in Git LFS, whose pointer carries the file's sha256 and size, so no weights are downloaded; a small file kept in Git is downloaded and hashed. The URLs name the commit, so they never move. Each file is named by its path in the repository. The licence comes from the model card unless one is given. `HF_TOKEN` reaches gated or private models.
- **From local disk:** `taiverns model add-local --pool … --name my-own-model --file diffusion=./model.safetensors --plugin … --kind …` hashes the files, uploads those the tAIvern lacks to its file store (in parts when big), and adds the version with no URLs. Each file is named by its own name; with `--folder <folder>`, each `--file` is a path in that folder, and the file is named by it, folders and all (`--folder ./my-model --file model=onnx/model.onnx --file data=onnx/model.onnx_data`).
- **What a peon needs,** for both: `--gpu <backend>`, once for each GPU backend a peon's GPU may have (`cuda`, `vulkan`), and `--vram-gb` and `--ram-gb`, the GPU memory and RAM it must have, as the version's requirements; and `--defaults`, the plugin's settings for the model, as a JSON object.

The dashboard does the same for a person, on the tAIvern's Models page: the owner and admins add a model there, or a new version of one, which starts from the version before it. Each file is kept from that version, or comes from local disk or the Hugging Face hub (CONTEXT.md, decision 30). The others who open the page only read it.

The form is for someone who knows only where a model is. It starts from what they have, the model's address on Hugging Face or its files on their computer, and fills in the rest, which they check before adding it (CONTEXT.md, decision 39):

- **The name,** from the repository's name or the file's, lowercase and as a name may be written; **the licence,** from the model card; **the source,** the repository at its commit.
- **What runs it,** among the plugins the tAIvern's peons report, and those its models name. When one fits better than the others, the form chooses it: one a peon runs, before one only a model names; one that runs a kind the model card's task suggests (`text-to-image` suggests `image.generate`); one whose description of its files finds all the files it needs, then most of its roles. Otherwise it asks what quests will do with the model, each plugin said by the kinds it runs, in plain words. With no plugin known at all, it says to invite a peon first. **The kinds** are the plugin's, or those of them the task suggests, as boxes to tick.
- **Its files and their roles,** from the roles the plugin describes. Of a repository, the form adds the one file each role recognises, and asks the person to pick where a role recognises several (the same weights at different sizes); the other files can be added by hand. A repository may hold a model several times, a folder for each size: the address of one of its folders (`…/tree/main/q4`) reads only the files in it, and once one of several files is picked, the other roles take the file in its folder, where only one is there. A file the plugin needs that no file plays keeps the version back, with a way to add it from another repository or from the computer. A plugin that describes nothing leaves the roles to be typed.
- **What most people never touch** waits under More options: each file's role as typed, its name, and its hash. A file's name is its own, its path in the repository or its name on the computer, unless another is typed; a name that can't be used shows at its file, with a place to type another; the plugin by name and its minimum version; the kinds as typed; the licence; GPU backends, VRAM and RAM; the plugin's defaults; the source.
- What is wrong shows as it is typed, in plain words with how to fix it. The form never writes over what the person typed or chose.

- **A local file** is hashed in the browser as soon as it is picked, in a Web Worker and a few MB at a time, so that a file of tens of GB is never held in memory. The page asks whether the tAIvern holds the hash; the files it lacks go up to its store when the version is added, as the upload plan says, with their progress shown.
- **From the hub,** the browser reads the metadata itself, which the hub serves to any page, and pins the files to the commit as `add-hf` does. A token for a gated or private repository stays in the page and goes only to the hub; peons need their own, in `HF_TOKEN`.
- **A connected bucket** takes a browser's uploads only if it allows the dashboard's origin: a CORS rule allowing PUT with the `content-type` and `x-amz-checksum-sha256` headers, and exposing `ETag`. The form gives the rule when it has files to send. OneDrive and Google Drive need no rule of the owner's: the server starts Drive's session with the dashboard's origin.
- **A file from local disk needs a store.** A version's file with no URL is fetched from the tAIvern's store, so a tAIvern with none refuses it (`noStore`): give the file a URL, or connect a store first.

**The models its peons already have.** Above its models, the Models tab offers the owner what the tAIvern's peons hold, loaded or in their cache, of the owner's other tAIverns' models, that it doesn't have yet: each with an Add, and one button that adds all of them at once (CONTEXT.md, decision 66). It suits a new tAIvern that a peon already at work joins.

- **Found in the owner's other tAIverns,** by the dashboard alone: each one's board says which of its versions each of its peons holds, and a peon is the same key in every tAIvern; the versions come from that tAIvern's models. Only tAIverns the owner belongs to are read, so a peon of another user's, in tAIverns the owner isn't in, offers nothing.
- **Each is added as it is there,** with the same call as the form (`POST /pools/{pool}/models/{name}/versions`): its name, plugin, kinds, files with their names and URLs, needs, licence, defaults and source. Of several versions of a model held, the other tAIvern's current one if a peon holds it, else the newest held. A version this tAIvern has under any name, by its plugin and files, isn't offered, and one that two tAIverns have alike is offered once.
- **Adding all moves no name:** it leaves out a model whose name here points at other files, and two versions of one name from two tAIverns; each can still be added alone, its row saying what that does.
- **A file with no URL isn't copied:** it is in the other tAIvern's store, and this tAIvern holds it only once it is uploaded here. A model with one this tAIvern's store doesn't hold is listed with why, and how to add it: connect a store, then add it with the form, from its files on this computer.

### The peon's cache

- **By hash.** A peon keeps model files in a cache, one file per sha256, so a file several models share (a VAE, a text encoder) is kept once, whichever tAIvern named it (CONTEXT.md, decision 32).
- **Each version in a folder, under its files' names** (CONTEXT.md, decision 54). Before a plugin loads a version whose files have names, the peon puts them in a folder of the version's own, in the cache's folder (`folders/<id>/`), each at its path, and hands the plugin that folder with the files. Its name comes from the files' paths and hashes, so the same files under the same names are one folder, made once. Each file there is a hard link to the cache's, which takes no room, or a copy where a link can't be made, as for a file of the machine's own on another volume; never a symbolic link. A version whose files are all the machine's own, each under its name in one folder, is read from that folder, with no links. A record beside each folder (`folders/<id>.json`), written last, says what it holds; a folder without one is made again. A download under way is never put in one. The peon checks the names again with the server's rules before it writes where they say. A version without names has no folder: its files are handed over where the cache keeps them.
- **Downloads** come from the file's URL, or from the tAIvern's file store (a model of its own), and every file is checked against its sha256 before it takes its name.
- **A network that breaks** doesn't end a download, in the peon or in either client (`DownloadRetries`). A connection that fails, that brings nothing for a minute, or whose server answers 5xx, 408 or 429 is tried again from where it stopped, with a Range and a request made anew, so that a presigned link that has expired is asked for again. The wait between tries doubles from a second to half a minute, and the download is given up after ten tries in a row that brought nothing: a try that brought bytes starts the count again. What came stays on disk, so the next run goes on from there too. Any other refusal, a disk that fails, or bytes without the hash end it at once.
- **A disk budget.** When a new file doesn't fit, the least recently used files go first, never one the quest at hand needs, nor the model loaded. Using a file counts as using it, so a shared file goes last. A quest whose files can't fit fails on that peon as worth another try, for a peon with more disk. A folder's copies count against the budget, and go least recently used with the files, never those of a file kept; a file that goes takes the folders that link to it with it, since a link would keep its bytes on the disk, and so does a file of the machine's own that has gone.
- **Only with a yes** (CONTEXT.md, decision 48), as a plugin's engine: a model comes into the cache once someone fetches it, on the peon's page, at its start, or with `taiverns worker model fetch`, and the peon then takes its quests. `--yes` lets the peon download the model of a quest it takes by itself.
- After downloading, and whenever the cache's files change, as when a model is fetched ahead ("The peon's setup"), the peon tells its tAIverns again what its cache holds.
- **Shared by two processes:** the watchdog, which fetches models ahead, and the peon, which runs them. A file is downloaded by one at a time: each holds a lock beside it, `<sha256>.lock`, while it downloads, and the other waits for it, then finds the file there. Making room passes over a file the other holds open, such as the model loaded.
- **Files the machine already has** (CONTEXT.md, decision 42). `--models <folder>`, once for each folder, names folders of model files already on the machine, such as those another program downloaded. Before downloading a file the cache lacks, the peon looks there for one of the same size, and hashes it; the one with the file's sha256 is used where it is. Each file is hashed once: an index in the cache's folder keeps each one's path, size, last write time and sha256, and a file that changed is hashed again. These files stay the person's: the peon never moves, changes or deletes them, they don't count against the disk budget, and they are reported among the cache's files once hashed. A model version still names where each file comes from, for the peons that don't have it.

## Files

**Direct transfer** (CONTEXT.md, decision 34). A quest's inputs and loot go straight between the quest giver and the peon, peer to peer, by default:

- **A quest's JSON is files too.** Each todo's input is a JSON document, which goes as the quest's input files do, by sha256, and each todo the peon ran comes back as an output document with the loot (CONTEXT.md, decision 55). So a quest whose only input is JSON also needs its quest giver online, or a store, and every quest hands loot back.
- **The introduction.** A quest giver that posts a quest keeps its input files and documents, and follows the quest until it ends, serving it, over its WebSocket to the tAIvern, `GET /pools/{pool}/events` (`{ "type": "follow", "jobs": [...], "serve": true }`). The server passes signals between that WebSocket and the peon's, for the attempt the peon holds, without reading them. Everyone still connects out.
  - A peon whose signal reaches no serving client hears `clientAway`, and so does the peon holding a quest when the last client serving it goes.
  - A queued quest whose files its store doesn't hold goes to no peon while no client serves it: it waits, and says so (`clientAway`), until its quest giver comes back or its time runs out, when it is cancelled ("A quest's life").
- **The connection** is WebRTC's data channel and nothing more: ICE, DTLS 1.2 and SCTP, with one channel and no media, built from each runtime's own packages (Keryx's in .NET, werift's in TypeScript, so neither needs native code). The peon offers and the client answers, each with a description in JSON: its ICE user fragment and password, its certificate's fingerprint, and the candidates it gathered. There is no SDP.
- **On one network** the two find each other by their host addresses. Across routers, Cloudflare's public STUN server `stun:stun.cloudflare.com:3478` tells each side its address as the internet sees it; no data passes through it. A connect has 15 s.
- **There is no TURN relay:** a connection is direct or it fails. The peon records on the attempt which path each way took (`record.transfer`): `local` when both ends used host addresses, `internet` through the routers, `store` through the tAIvern's store.
- **On the channel,** the peon asks and the client answers, one file at a time, by sha256: the peon gets each input it lacks, and puts each file of loot, which the client keeps in its loot folder. Each side checks the size and sha256 of what it receives before it keeps it.
- **In order,** a peon fetching inputs tries its cache, then the store, then the client; when the client's files can't come directly, it asks the client to upload them to the store, and fetches them from there. It hands loot to the client directly, and to the store when that fails.
- **When there is no direct path and no store,** the attempt fails as worth another try (`noDirectPath`), for another peon or a better moment.
- **When the quest giver has gone,** the peon puts the loot in the store at once if there is one. Otherwise it keeps the loot and offers it again every 5 s, for 10 minutes by default (`KeepLoot`), and then the attempt fails as worth another try (`clientAway`).
- A quest whose files went directly passes through nobody's store: only the quest giver and the peon ever have them. The quest giver collects its loot from its own loot folder.
- Without a store, old pictures can't be viewed in the dashboard, replaying a quest needs its quest giver to still have the inputs, and a quest giver must stay up until its quests end.

**The file store**, for tAIverns whose owner connects one: for quest givers that can't stay up, for files no direct path can carry, and for model files of a tAIvern's own. A tAIvern with none holds no files, and refuses to take one (`noStore`).

- **Three kinds of store,** each reached by its provider (`server/api/src/store-providers.ts`), and all one `FileStore` to the board and the file routes (`file-store.ts`), which says how it takes an upload: up to what size in one request, in parts of what size beyond, and whether the parts are put together by their ETags. A user may give each of their tAIverns a store of another kind or account, or none, and the host's tAIverns connect theirs like anyone's (CONTEXT.md, decisions 36 and 62):
  - **An S3-compatible bucket:** the endpoint, the bucket's name, an access key and its region, kept with the board. R2's endpoint is `https://{account id}.r2.cloudflarestorage.com`; MinIO on the owner's own network, or any store with an S3 API, connects the same way.
  - **A folder in the owner's OneDrive:** `Apps/{the app's name}/{pool id}`, in the app's own folder, which is all the server's app may reach (`Files.ReadWrite.AppFolder`).
  - **A folder in the owner's Google Drive:** `tAIverns/{pool id}`, among the files the app made, which are all it may reach (`drive.file`).
- **Connecting** is the owner's, on the tAIvern's Storage page in the dashboard, or with their account key. Before it saves anything, the server puts one file in the store and deletes it again, and says what the store answered when it refuses. No call returns the secret or the tokens.
  - **A bucket:** `PUT /pools/{pool}/store`. The owner makes an API token for the one bucket (for R2, with Object Read & Write) and pastes its key.
  - **An account:** `POST /pools/{pool}/store/authorize` gives where to send the owner's browser to sign in, for ten minutes, with a state that names the pool. The provider sends the browser back to the server's `GET /oauth/{kind}` with a code, which the board redeems for an access token and a refresh token, with its app's secret. It makes the pool's folder if it isn't there, checks it, and connects it. The browser goes on to the dashboard's Storage tab, with `?store=connected`, or `?storeError=` and why. A state's code is redeemed once: a browser that comes back with the state again, as when Accept is clicked twice, is told how the first time went.
  - The board renews an account's access token once it has less than ten minutes left, and keeps the new refresh token Microsoft gives with it. A provider that refuses, as once the owner took the app's access away, makes the store unreachable until the owner connects it again.
- The server reaches a bucket over its S3 API with signed `fetch` and nothing else, and an account over its provider's API with the access token. A store that fails for a moment (a gateway that timed out, one too busy, a connection that broke) is asked again a few times, waiting longer each time or as long as it asks, before the server passes its answer on; only a call that is safe to repeat and sends no body (a lookup, a download, a list, a delete) is, since a refused upload may have been taken. It hands out links that need no key of the server's, so bytes don't pass through it (CONTEXT.md, decision 31):
  - **A bucket's** are presigned, with its key.
  - **OneDrive's** are its own: an upload session's URL, which takes the parts with no key, in order, each under 60 MiB and a multiple of 320 KiB but the last (50 MiB by default); and a download URL, good for a few minutes.
  - **Google Drive's** upload link is a resumable session's URL, which takes the bytes with no key, in one request whatever the size: Drive answers each part but the last with 308, which clients take as a refusal. Drive has no download link without a key, so the server's carries a short-lived access token, which reaches every file the app made in that account for as long as it lasts.
- R2 charges nothing for downloads, which matters when model files of tens of GB go out to every machine.
- To upload, the client asks whether its tAIvern has a hash. If not, it gets a plan: one request for a file up to the store's size (5 GiB for a bucket), or parts for a bigger one, sent one after another, in order; then a call that completes it.
  - A file sent to a bucket in one request carries its sha256 as `x-amz-checksum-sha256`, and the bucket checks the bytes against it as it stores them. A store that checks nothing, as OneDrive and Google Drive don't, is checked by size alone, as a file in parts is.
  - No store can check the whole of a file sent in parts. The peon checks the sha256 of every file it downloads, and an upload in parts never replaces bytes the store already holds under that hash.
  - The complete names a bucket's parts by the ETags their responses carried; the plan says when the store needs none (`etags`), and a part is then named by "".
  - A tAIvern holds a file only while its store has the bytes: one it holds but its current store lacks, as after its owner connected another, gets an upload plan again.
- To download, the client sends its key and, to resume, a Range. A peon asks for a redirect to the store's link, and gets the bytes from the store directly. Both clients try a broken download again as the peon does ("The peon's cache"), a file read into memory too.
- **Each tAIvern's files sit in its own store.** Whether a tAIvern has a hash is answered for that tAIvern alone, so nobody learns what another tAIvern holds; a file two tAIverns need is stored in both (CONTEXT.md, decision 36). Reading a file needs the key of a tAIvern that holds it. A tAIvern's own model files are files like any other.
- **Under `wrangler dev` and in the tests,** stores of the tests' own stand in for the real ones: a bucket in memory (`server/api/test/fake-s3.ts`), and OneDrive and Google Drive in memory (`fake-accounts.ts`), which sign the owner in at once. `fake-s3-server.mjs` and `fake-accounts-server.mjs` serve them over HTTP, and print the variables a server needs to use them.

**Deleting files** (CONTEXT.md, decision 61). A tAIvern's board deletes the files of its store that nothing names any more, once their time has passed. A file is kept while something names it:

| What names a file | Until |
|---|---|
| an open quest: its input files and input documents | it ends |
| an ended quest: its input files and input documents | the time inputs are kept, after its end: 30 days unless the owner set another |
| an ended quest: its loot, output files and output documents | the time loot is kept, after its end: 30 days unless the owner set another |
| a deleted quest: its input files and documents, and its loot | its deletion: they go at the board's next wake (CONTEXT.md, decision 71) |
| a model version | it is removed ("Models") |
| a removed model version | the time model files are kept, after its removal: 7 days unless the owner set another |
| an upload link | it expires |
| the file itself, when it came while nothing else named it, or after every other name ran out | a day after it came, so that a quest giver may upload before it posts, a peon before it reports done, an agent before it adds a model, and anyone replaying a quest whose files went before they post it again |

- **A file goes when its last name runs out.** A file shared by hash, by two quests, or a quest and a model, stays while any of them names it. Quests that ended before the board first deleted count from then.
- **The owner's times:** `keepInputsSeconds`, `keepOutputsSeconds` (the loot) and `keepModelFilesSeconds` in the tAIvern's settings (`PATCH /pools/{pool}/settings`), each from 0 to ten years, loot from an hour; null for the server's (`server/shared`: `keepInputsDefaultSeconds` and the others). The dashboard's Settings tab sets them in days. A changed time applies to quests already ended too, and the tab says so before it saves.
- **The sweep:** the board's alarm deletes what is due, at most 25 files a wake, fewer in a store whose delete takes more than one request (Google Drive's takes two), and wakes again soon while more are due; while nothing is, it waits for the next file due, and at least an hour, so that files falling due one after another go together. The board keeps when its next sweep is, and a wake for anything else, as a lease running out, doesn't sweep (CONTEXT.md, decision 75). A deleted quest, changed times and a store just connected ask for a sweep at once. The board forgets a file before it deletes the bytes, with a DELETE signed with the bucket's key or sent with the account's token, and holds it again if the store refuses: the Storage tab then shows what the store answered, and the board tries again an hour later. An upload of a file being deleted waits until the delete is done. The board also aborts uploads in parts whose links expired before they were completed.
- **A mark in the bucket:** before it deletes anything, the board puts a mark of its own in the bucket, `taiverns/claims/<id>`, and lists `taiverns/claims/` on each wake that deletes. It deletes only while its mark is the only one there and was put there at least a day before, since a file one tAIvern no longer names may be another's that shares the bucket. Otherwise it deletes nothing, and the Storage tab says why: give each tAIvern a bucket of its own, or, if the other mark was left by a tAIvern that is gone, delete that object. Disconnecting the bucket deletes the board's mark.
- **A file the board deleted** is answered `gone` (410), with when it went and why, both to `GET` and to `HEAD /pools/{pool}/files/{sha256}`; the board remembers it for a year, and then answers `notFound`. Uploading it again holds it again. The quest's record keeps its hash: a quest whose files are gone can't be replayed from the store (CONTEXT.md, decision 61). A quest's view says until when its inputs and loot are kept (`keptUntil`), and its page on the dashboard says it under each.
- **The Storage tab** shows the owner the times that apply, what the store holds, what will go within a day and within a week, the next files due with why, the files deleted so far with the last few and why, and any problem: a bucket another tAIvern marked, or a store that refused (`GET /pools/{pool}/storage`).

## The peon (worker)

The peon is one .NET program, `Taiverns.Worker`. Every kind of work runs in it through plugins built into it: one way of running anything, not one approach per runtime.

```csharp
public interface IPlugin
{
    string Version { get; }
    IReadOnlyList<string> Kinds { get; }
    IReadOnlyList<FileRole> Roles { get; }                     // the files a model of it is made of: role, a few plain words, needed or not, name patterns
    bool CanRunOn(Machine machine);
    string WhyNotOn(Machine machine) => "…";                  // why it can't, in a few words, where CanRunOn says so
    Task LoadAsync(ModelFiles model, CancellationToken cancellation);
    Task<JobResult> RunAsync(Job job, IJobContext context);   // the job's todos, each with its input and files; the context carries progress, cancellation and a folder for outputs
    void Unload();
}
```

- **A plugin's name** (`stable-diffusion-cpp`, `test`) comes from its class (`StableDiffusionCppPlugin`, `TestPlugin`); the worker reports it and records it. Its **version** is its own, such as "1.2.0": a model version may need a plugin at least that new (CONTEXT.md, decision 29).
- **What a model of it is made of,** `Roles`: each file's role (`diffusion`, `vae`), a few plain words on what it is for people adding a model ("The model itself"), whether the plugin needs it, and patterns of file names that recognise it (`*vae*`, `*.safetensors`; `*` for any run of characters, `?` for one, case ignored; a pattern with a `/` is matched against the file's path, one without against its name). A file is taken to play the first role, in the plugin's order, with a pattern that matches it, so narrow patterns come before wide ones. The peon reports them with its plugins, and the dashboard's form guesses each file's role from them (CONTEXT.md, decision 39). The server only checks their shape and passes them on.
- **The model it loads,** `ModelFiles`, is the model version's files in the cache, each by its role and sha256, with the version's defaults, and a folder of the plugin's own beside the cache, on its drive (`Workspace`), for what the plugin makes of the files while the model is loaded, such as links to them under other names. A version whose files have names comes in its folder (`Folder`), each file's path in it, which the plugin reads and never writes ("The peon's cache"; CONTEXT.md, decision 54); a version without names has none, and its files are where the cache keeps them, named by their hashes.
- **A machine it can't run on** is said so in a few words (`WhyNotOn`), which the peon's setup and page show: `trellis-cpp` needs a GPU.
- **What it gets,** `Job`, is the quest's todos (`Todo`: its number, its input read from its document, and its input files in the cache), with the model and the attempt. It runs them as it can: one after another with `Job.RunEachAsync`, which gives each todo a work folder of its own and reports that say which todo they are about, or together, as a batch on the GPU. `RunEachAsync` also tells the context each todo's end as it comes (`IJobContext.Ended`), so that the peon's page shows its loot before the quest ends; for a plugin that batches, the worker tells it of each once the result is in.
- **What it hands back,** `JobResult`, is a `TodoResult` for each todo, in order: the kind's output JSON, its output files, and the seed and parameters it used; or the todo's error. The worker writes each todo's output document, `{ output, seed, parameters }`, hands it over with the files by hash, and adds to the record the plugin, the worker's version, the model's file hashes, the timings and how the files went.
- **A failure** of one todo is a final `PluginException`, which `RunEachAsync` makes that todo's error, going on with the next. A `PluginException` that says another try may succeed fails the attempt, every todo with it; any other exception fails the quest for good. When the quest is cancelled, the plugin stops at its next check of the context's cancellation.

- **Its loop:**
  1. Claim a quest.
  2. Make sure the model version's files are in the cache, downloading by hash those it lacks.
  3. If the quest needs a different plugin, unload the model the other plugin holds.
  4. Load the model.
  5. Run the quest's todos, reporting progress with each heartbeat, and at once when the stage or the todo changes.
  6. Hand the loot over, each todo's output document and files, and report a result for each todo.
- **A plugin** is a folder of the worker that implements `IPlugin`, such as `Taiverns.Worker/Plugins/StableDiffusionCpp/`. Plugins are built into the worker, not loaded at run time: there are only a handful, and adding one means a new worker release (CONTEXT.md, decision 21).
  - Each machine turns on the plugins it wants, and keeps them ("The peon's setup", below). A machine with no GPU leaves `stable-diffusion-cpp` off.
  - A plugin's native engine isn't part of the build. The plugin downloads the engine build for the machine's GPU, pinned by its hash. For `stable-diffusion-cpp` that is one release of stable-diffusion.cpp, which the plugin names, with the sha256 of its build for each GPU backend (CONTEXT.md, decision 41); for `onnx`, one release of ONNX Runtime, the same way (CONTEXT.md, decision 52). The command line says which GPU it found, which build it chose and why, how big it is and how the download goes, and the peon's page shows the same and can start the download. A build of one's own can be given instead, at the person's own risk.
  - **Getting the engine,** for a plugin that has one (`IEnginePlugin`), when it is turned on ("The peon's setup", below), and before the peon starts, for each plugin turned on, in plain steps on the command line:
    1. Whom the peon serves, and each GPU found, with its backends and VRAM.
    2. The build chosen, and why: Metal on a Mac, else Core ML; CUDA for an NVIDIA GPU, and of several CUDA builds, the newest that the GPU's driver and card run, each build saying what it needs of them (the major version of CUDA, the lowest compute capability it runs on, and, for a build compiled as machine code alone, with no PTX for newer cards, the capabilities it has code for); Vulkan for any other GPU, and for NVIDIA's where no CUDA build of the release runs on it, with what each needs; the CPU's with no GPU, or where the release has no build that runs on it, an NVIDIA GPU's with what each CUDA build needs. A plugin lists every build its engine's upstream publishes, and the peon takes the one that runs on it (CONTEXT.md, decisions 52 and 53). `--engine-build` asks for another of the release's builds (`<plugin>=<build>` where several plugins have an engine).
    3. A build already on the machine, one that runs there, is used as it is. Otherwise: how big the download is, and the question, every time, at a terminal, with an answer for each build that runs on the machine's GPU, each with its size, the one chosen for it first, picked with the arrow keys and Enter, and one that leaves the plugin off. Smaller builds that also run there are offered side by side with it, such as Vulkan's beside CUDA's, which comes with NVIDIA's runtime; and the CPU's, for an engine whose work the CPU does well enough, as `onnx`'s. Of the CUDA builds, only the newest that runs there is ever offered, never an older one beside it (CONTEXT.md, decision 53); `--engine-build` still takes any. The peon's page can say yes too, and whichever answers first wins. `--yes` downloads without asking, for scripts. Without a terminal it never asks there: it waits for the page, and with no page and no `--yes` it says so and stops. Turning a plugin on, on the page or with `taiverns worker plugin on`, asks once, for the plugin and its engine, with the same answers: a build each, with its size.
    4. The download, with how much is here, how fast, and how long is left, as a bar drawn in place on a terminal under the lines written, and every few seconds where the output goes to a file. Two plugins' engines can come at once: each is a row of its own, by its name, cut to the terminal's width, and each one that ends stays drawn until the last does. A question waits for no download: the bars go while it is asked, and are drawn again under its answer. While the peon runs, what it writes comes through the watchdog, which writes each line above the bars, so the two processes never write over each other on the console they share. The console is Spectre.Console's (CONTEXT.md, decision 70). On a terminal that shows colours, each line is in its tone's colour, given where the line is made: errors red, warnings yellow, and the peon, its page, each tAIvern it serves and each quest done green. Each web address in a line is a link, and the line of a quest taken links to the quest on its tAIvern's dashboard and to the peon's page. It goes on by itself from where a broken or silent connection left it, as every download does ("The peon's cache"), and is checked against the sha256 the plugin names; bytes that don't match are thrown away. One that fails all the same is offered again, going on from the bytes that came; under `--yes` alone it is tried again by itself, waiting longer each time. A no leaves the plugin off; a peon left with no plugin doesn't start.
    5. The archives are unpacked into `engines/<plugin>/<release>-<build>` in the peon's home ("The peon's setup", below), where every copy of the worker that shares the home finds it: a second download of the executable, the .NET tool, `dnx`, a build from source. An archive is a zip, or a tar compressed with gzip. A build may be made of several, and take only some files from each, by patterns its plugin names (CONTEXT.md, decision 52): its libraries, flat in the build's folder, where they find each other, and each archive's licence in a folder of its own under `licenses/`; a link in a tar to a file taken is made again beside it. An engine already in `engines/` beside the worker's executable is found too. A folder counts once it holds its record, written last. A build that gains archives, as a plugin's may from one version of the worker to the next, downloads only those: their files join its folder, where a peon may have the rest loaded, and the record is written again once they have. A build that has lost or changed an archive is downloaded whole. The plugin's other releases stay where they are, since another copy of the worker, of another version, may still load them, until someone deletes them; a lock keeps two peons on the machine from writing the same folder.
    6. The peon loads the engine by its folder's absolute path, never from beside the executable or the working folder, and proves it with harmless calls: the commit it was built from, or its version, and the devices it can run on, which it says. A plugin whose engine doesn't load stays off, and says why. The plugin is told the GPU its build was chosen for (`EngineChooser.GpuFor`): the NVIDIA GPU for a CUDA build, and for a Vulkan build the NVIDIA GPU, else the first Vulkan lists; a build of the person's own is taken as a Vulkan build. It tells its engine to run there where the engine can be told, as `trellis-cpp` does (below).
    7. Then it connects to each tAIvern, and says so.
  - **A build of one's own:** `--engine <folder>` (`<plugin>=<folder>` where several plugins have an engine), or `TAIVERNS_ENGINE`, at the person's own risk: it is only checked to load. `taiverns engine check <folder> [--plugin <name>]` loads a folder's engine as its plugin would, and says what it found, or why it didn't load.
  - stable-diffusion.cpp, llama.cpp and whisper.cpp have C APIs, and ONNX Runtime has a .NET API, built into the worker, over its native library, which comes as the `onnx` plugin's engine. All of them load into the peon's process.
  - A tool that is only a program (trellis.cpp's server; COLMAP, OpenMVS) is started by its plugin. To the peon, that plugin looks like any other.
  - **A program beside the peon** is its child: it listens on the machine's loopback alone, on a free port, and it ends when the peon ends, however it ends, so that none is left holding the GPU (CONTEXT.md, decision 53): on Windows a job object of the peon's ends it; on Linux and macOS the system's shell starts it, beside a watcher that kills it when the shell's input, a pipe from the peon, closes, as it does when the peon ends. Its output goes to the peon's log, and its last lines go with a failure. Its crash fails the attempt, not the peon, and the plugin starts it again for the next quest; ending it is how a quest it runs is cancelled.
- **Native libraries can clash** where two plugins bring the same library at different versions: stable-diffusion.cpp and llama.cpp both ship `ggml`. Each plugin links its own copy statically, or the DLLs are renamed. The CUDA builds of stable-diffusion.cpp and ONNX Runtime both bring NVIDIA's libraries, under the same names: in one process, the first loaded serves both ("Open questions"). A program beside the peon, such as trellis.cpp's server, brings its own libraries into a process of its own, where they meet none of the peon's.
- **A crash ends the whole peon**, since its plugins share its process: a native access violation can't be caught in .NET.
  - The watchdog starts it again. `taiverns worker` is the watchdog: it runs the peon as a child process (the same program, with `--watched`) and starts it again whenever it ends with any exit code but 0, after 1 second, then twice as long after each crash in a row, up to a minute, and back to 1 second after a run of 5 minutes. It tells the peon to stop by closing the peon's standard input, so the peon also stops when the watchdog is killed, and to end once idle by writing the line `drain` there ("The peon's setup", below). It reads the peon's output and errors and writes them to the console itself, line by line ("Getting the engine", above). It also serves the peon's page (below).
  - The watchdog gets the plugins' engines ready before it first starts the peon ("Getting the engine", above), so that a crash never asks again, and names to the peon the plugins left on and each one's build. It follows the plugins kept, and when they change, starts the peon again with them once its quest in hand is done ("The peon's setup", below). The peon finds them there, and loads them into its own process: a native engine never loads into the watchdog. `--no-watchdog` runs the peon in the command's own process, for a machine where the system restarts it (a Windows service, systemd, Docker's restart policy).
  - The lease brings the quest back.
  - The rule of two crashes stops a bad quest from going round.
- **What it reports** with each heartbeat:
  - the worker's version, and the plugins it has turned on, with their versions, kinds and the roles of their models' files (a worker built before plugins described their files leaves the roles out);
  - the machine: GPU and disk, and VRAM and RAM, each total and free;
  - the files of the model loaded, the model files in its cache, and how full the cache is. It knows models only by their files: each tAIvern says which of its models those make.
- **Finding the GPUs.** The peon finds NVIDIA's GPUs through NVML, the library that comes with NVIDIA's driver, and reports them with the backends `cuda` and `vulkan`, with the newest CUDA each one's driver runs and its compute capability, which tell apart the CUDA builds that run on it. It finds the others (AMD's, Intel's) through the Vulkan loader, with the backend `vulkan`, leaving out software renderers. Each GPU also keeps, on the machine, what tells an engine to run on it: an NVIDIA GPU its UUID, as NVML gives it and CUDA takes it, and every GPU its place among the devices Vulkan lists, as ggml takes it, an NVIDIA one's found by its UUID, which Vulkan gives too. Both are asked for free VRAM at every heartbeat; through Vulkan it comes from `VK_EXT_memory_budget`, and where a driver doesn't have that, free VRAM is reported as unknown (null). A machine without either library finds no GPUs, and its plugins that need one aren't turned on.
- **Other programs share the machine.** The peon owns the GPU among the projects that use tAIverns, not against everything else: a browser, a game or any other program can still take VRAM or RAM.
  - Requirements are matched against the totals: free memory changes from second to second, and a loaded model takes most of it.
  - Free memory is reported so that the dashboard can show it.
  - A pass that runs out of memory anyway is its plugin's to handle (CONTEXT.md, decision 15).
- **A peon never downloads tAIverns code.** Its plugins come with it, and updating them means updating the worker. The only native code it fetches is its plugins' engine builds, pinned by hash.
- **The command:** `taiverns worker join <link>` or `taiverns worker --server https://…` gets a machine its key ("Getting its key", below), and later `taiverns worker` alone starts its peon, with the plugins it keeps ("The peon's setup", below). `taiverns worker --server https://… --key … [--plugin …] [--no-watchdog]` starts one with a key given, for scripts. The peon connects to each tAIvern its key has joined, as the server tells it ("Which tAIverns it serves", below), turns on the plugins it keeps, or exactly those `--plugin` names (once for each), and waits for quests. `taiverns worker plugins`, `plugin on|off`, `models` and `model fetch` show and change its setup. `--cache` and `--cache-gb` say where model files go and how much disk they may take; `--models`, once for each folder, names folders of model files the machine already has ("The peon's cache"). `--ui-port` gives the peon's page another port than 8790, `--ui-address` (or `TAIVERNS_UI_ADDRESS`) another address than localhost to listen on, as in a container, and `--no-ui` turns it off. `--yes` says yes ahead to downloading the plugins' engines and the models of the quests the peon takes, and `--engine-build` and `--engine` are about the engines ("Getting the engine", above; "The peon's cache"). The key may come from `TAIVERNS_KEY` instead. The worker is one executable, `taiverns`, downloaded for the machine's OS from the repository's releases, or the .NET tool `Taiverns.Worker`, whose command is `taiverns` too (CONTEXT.md, decision 40), or the Docker image, whose entry point it is ("The peon in Docker"). The same command line adds models (`taiverns model add-hf`, `taiverns model add-local`), but with the owner's account key or one of the owner's quest giver keys, not the peon's ("Adding a model"), and is a quest giver for an agent, `taiverns mcp`, or `taiverns mcp tools` and `taiverns mcp call` for an agent with a shell and no MCP ("An agent as quest giver").
- **Getting its key** (CONTEXT.md, decision 38). A peon's key needn't be copied to its machine; there are two ways for the machine to get one of its own. Either way the peon keeps the key and the server in `worker.json` in the peon's home ("The peon's setup", below), readable by the user alone, so that later `taiverns worker` alone starts it. The file also keeps the tAIverns given when it joined or paired, for an older copy of the worker sharing the home, which reads them; the peon asks the server instead. Joining or pairing again replaces what is kept. The watchdog gets the key before it starts the peon, which then reads it from the file: a link works once, and a code is for a person to see.
  - **A join link,** for the user's own machine: the tAIvern's owner (or an admin, for the owner) makes one on its Peons tab and runs `taiverns worker join https://…/#/join/<code>`. The code works once and expires after an hour; the server keeps only its hash. The peon trades it for a key in the owner's account, named after the machine, which joins that tAIvern. The code sits after the `#`, so a browser or a link preview that opens the link never sends it to the server, and only the peon's POST uses it up: opened in a browser, the link shows what to run. The Peons tab lists the links not yet used, which the owner can revoke, and for a day those used, with the machine that used each.
  - **Pairing,** for any machine, another user's above all: `taiverns worker --server https://…` with no key shows a short code, `ABCD-EFGH`, which expires after 15 minutes, and the address of the dashboard's page that approves it, `#/pair`. The address never carries the code, so that nobody can send a user a link that fills it in. A signed-in user types it (in any case, with or without the dash), sees the machine's name and where it connects from, with a warning to approve only a peon they started themselves, and picks which of their tAIverns its key joins, among those their account belongs to. The peon asks the server every few seconds with a secret of its own until the pairing is approved or expires. The server makes the key when the approved peon next asks, in the approver's account, and hands it over once: it never keeps the key's secret. Since anyone may ask for a pairing, at most 5 wait from one address, and 1000 in all.
  - A key made on the Keys page, given as `--key` or `TAIVERNS_KEY`, still starts a peon where nobody is at the machine: scripts, and a container kept without a volume. It joins the tAIverns picked when it is made. A container with its volume joins or pairs like any machine, and keeps its key there ("The peon in Docker").
- **Which tAIverns it serves** (CONTEXT.md, decision 60). A peon serves the tAIverns its key has joined, and learns them from the server; nothing on its machine chooses them.
  - **A peon key's tAIverns.** The server keeps them for each peon key. Its join link's tAIvern, those picked at its pairing or when it is made on the Keys page; then any tAIvern its account belongs to, added by its own user on that tAIvern's Peons tab (`PUT /pools/{pool}/keys/{key}`). It leaves one when its user or the tAIvern's owner removes it there (`DELETE /pools/{pool}/keys/{key}`), and each one its account stops being a member of. A peon key reaches a tAIvern's quests, files and connection only where it has joined it and its account is a member.
  - **Learning them.** At its start the peon reads `GET /me`, which gives a peon key the open tAIverns it has joined, and connects to each. When the list changes, each board of the key's tAIverns sends it, over the peon's connection if it has one, `pools`: the whole list. The peon connects to a tAIvern it joined, and closes its connection to one it left, without starting again. It reads `/me` again when the server closes or refuses one of its connections, every minute while it serves none, and every ten minutes in any case. When the server doesn't answer, as when the network or the server's name lookup fails for a moment, it asks again after a second, then twice as long each time, up to a minute, and its log says so. A key the server refuses (revoked, or its user deleted) serves none, and the peon asks every minute, since restoring the user brings it back.
  - **Leaving with a quest in hand.** The board of a tAIvern the key left gives its quest back at once, with the attempt undone rather than counted, as a declined offer is; it sends the peon `cancel`, with the reason `left`, and closes the connection. A key revoked, or a user deleted, gives its quests back the same way. The peon stops the quest and reports nothing.
  - **`--pool` on `taiverns worker`** is taken and ignored, with a line that says a peon serves the tAIverns its key has joined, changed on the dashboard, so that older commands still start. It picks one of those tAIverns on `taiverns worker models` and `model fetch`.
- **One peon to a home, and one to a key** (CONTEXT.md, decision 65). When a key connects to a tAIvern again, the server closes its older connection there, since a peon that restarted may have left one open; two peons running with one key would take each other's place, every few seconds, for as long as both run.
  - **One peon runs from a home at a time.** The home keeps the key. The watchdog holds the home while it runs, or the peon itself under `--no-watchdog`, from before the machine joins or pairs: `peon.lock`, a file it opens for itself alone, which the system lets go of however the process ends, and beside it `peon.json`, which process holds it, and since when. `taiverns worker`, and `worker join`, started where another peon holds the home, say which process holds it and end, rather than run a second peon with its key, or replace the key of the one that runs. `worker plugins`, `plugin on|off`, `models` and `model fetch` work beside a running peon, as before. A second peon on one machine has a home of its own, which `TAIVERNS_HOME` names, and with it a key of its own.
  - **A key runs one peon at a time.** Two homes, or two machines, can still run one key: one given with `--key` to both, or a `worker.json` copied. The server closes the older connection with the code `replaced` (4000), and that peon ends, as when it is stopped: it doesn't connect again, its quest is dropped for the lease to bring back, and it says why. It ends with exit code 0, so its watchdog doesn't start it again. The newer peon, the one a person has just started, serves on.
- **Stopping it is pulling the plug.** Its connections drop and its quest is not reported: the lease brings the quest back for another peon. It ends once its plugin has stopped the quest, as on a cancel, so that nothing of the quest is still at work in its folder or its engine; the watchdog kills a peon still running 10 seconds after it asked it to stop. Only the watchdog asks the peon to end gracefully, finishing its quest first, when its plugins change ("The peon's setup", below); a graceful stop for the person can come later.

### The peon's setup

What a person needs to take a peon from nothing to taking its tAIverns' quests, on its page and on the command line alike (CONTEXT.md, decision 48): which plugins it runs, their engines, and the models the quests need.

- **The peon's home** holds what it keeps on a machine: `taiverns` in the user's local application data, or the folder `TAIVERNS_HOME` names, for a second peon on one machine, since one peon runs from a home at a time ("One peon to a home, and one to a key", above). In it: its key (`worker.json`, "Getting its key", above), the plugins turned on (`plugins.json`), the model cache (`worker/`), and the plugins' engines (`engines/`, "Getting the engine", above). Every copy of the worker that shares a home shares these, such as `dnx` run where the .NET tool is installed, or a second download of the executable: a plugin turned on from one copy is run by a peon started from another.
- **The plugins turned on are kept** in `plugins.json`, each with the build of its engine where the person chose another than the machine's own, or the folder of a build of their own. `taiverns worker` alone starts the peon with them. They are kept apart from the key, so joining or pairing again keeps them.
  - `--plugin`, once for each, turns on exactly the plugins named, and keeps that.
  - With nothing kept, the first start says at a terminal what the quests waiting in the peon's tAIverns need that a plugin it can run would give, and asks whether to install those plugins now: all of them, some, or none, to choose later on the page or with `taiverns worker plugin on`. A plugin's question says what it runs and how many waiting quests need it, and gives a yes for each build of its engine that runs here, each with its size, the one for the machine first; a single plugin is asked about at once. The peon's page offers the same at once, and opens on it. `--yes` turns on every plugin that can run here. Without a terminal, the choice waits for the page.
  - **The models, at each start.** Each start then says, for each of the peon's tAIverns by its name, how many quests wait and what each group of them lacks on this peon, as `taiverns worker models` says it: a model to fetch, with its size; a machine that falls short, with what it has; their quest giver, away. At a terminal and without `--yes`, it asks of the models those quests need, for the plugins it runs, that aren't in the cache, each with what is left to download and how many quests wait for it, whether to fetch them now: all of them, some, or none, to fetch later on the page or with `taiverns worker model fetch`. A yes starts the download, which goes on while the peon runs and shows on its page; once the files are in, the peon tells its tAIverns, and takes those quests. A model fetched meanwhile from the page, or with `taiverns worker model fetch`, ends the questions, as a plugin chosen elsewhere does, and the peon starts. Without a terminal it says how to fetch them. With `--yes` there is nothing to ask: the peon downloads a quest's model as it takes the quest.
  - A peon with no plugin on still connects, and takes no quests: its page says so, and what to do. Where a plugin's engine is already on the machine, that is only to turn it on, with its button, and nothing to download.
  - A plugin with an engine is turned on once its engine is on the machine ("Getting the engine", above). With no build kept for it, as after it was turned off, a build already on the machine that runs here is taken before the one chosen for the GPU, which would need a download. A plugin that can't run on the machine, or whose engine has no build for it and no build of one's own, isn't turned on, and says why.
- **The setup view** says, for the person at the machine:
  - the plugins built in: each one's version and kinds, whether it is on and whether the peon runs it now, and its engine: the build chosen and why, its size, and whether it is on the machine;
  - each tAIvern's models: each one's current version, its plugin, its size, how much of it the cache holds, and how many waiting quests need it;
  - first, what the tAIverns' waiting quests need that this peon lacks. Quests are grouped by what they need (kind, model version and requirements), each group with what is missing, in this order: a plugin built in but off; the model's files, not all in the cache; a plugin too old for the model version; no plugin built in for the kind, or for the model; a plugin that can't run here; requirements the machine doesn't meet, matched against its totals as the innkeeper matches them; and, where the peon lacks nothing, a quest giver away, for direct transfer. What the peon can get itself comes first, with the action that gets it, and its size. A quest that waits for its quest giver still says what else it lacks, such as its model, so that it can be got ready meanwhile; each group says how many of its quests wait for their quest giver, and when its first was posted;
  - each tAIvern's name, from `GET /pools/{pool}`; the machine, by its totals, so that a quest the machine can't meet says what it has where it falls short (the biggest GPU that runs what the quest names, and its VRAM; or the RAM); and the folder of the peon's cache.
- **What the quests need** comes from `GET /pools/{pool}/queue`, read with the peon's own key: the tAIvern's queued quests in line order (the first 50, and how many in all), each with its kind, its model version, its requirements, its priority and why it waits, and the model versions they run with. Nothing else of them: no input, no files, and not who posted it. The server says what each quest asked for, and the peon matches that against its plugins, its machine and its cache.
- **Getting what is missing:** turning a plugin on, with its engine, or off; and fetching a model ahead: its current version's files, or a version named, by hash into the cache, from their URLs or the tAIvern's store, as a quest would ("The peon's cache"). Each says its size and asks for a yes before it downloads anything, and shows the download as it goes.
- **On the command line:**
  - `taiverns worker plugins`: the plugins and their engines;
  - `taiverns worker plugin on <name> [--engine-build <build>] [--engine <folder>]` and `taiverns worker plugin off <name>`;
  - `taiverns worker models [--pool <pool>]`: each tAIvern's models, and what its waiting quests need that this peon lacks;
  - `taiverns worker model fetch <name>[@<version>] [--pool <pool>]`.

  They ask at a terminal, with the size, and `--yes` says yes ahead, for scripts; without a terminal and without `--yes`, they say so and change nothing. They read the tAIverns the peon's key has joined, with its kept key or `--server` and `--key`; `--pool` picks one of them.
- **On the peon's page,** its Quests and Setup tabs show the same, with a button for each action and its size on it ("The peon's page", below).
- **When a change applies.** The watchdog follows `plugins.json`. When the plugins on change, from the page or the command line, it asks the peon to end once its quest in hand is done, then starts it again with them at once, with no crash counted and no wait.
  - It asks by writing the line `drain` on the peon's standard input. The peon then takes no new quest: it turns down those it is offered, and ends as soon as it holds none, once the quest in hand is done and reported.
  - A plugin now on whose engine isn't on the machine is left off, and the watchdog says so: it asks no question while the peon runs.
  - Under `--no-watchdog`, a change applies at the next start, and the page says so.

### The peon's page

Each peon has a page of its own, for whoever sits at its machine, which shows what the peon is doing as it happens (CONTEXT.md, decision 37). The tAIvern's dashboard shows every peon from anywhere; this page shows one peon from its own machine, in more detail, and through its crashes.

- **What it shows:**
  - the quest in hand: its kind, tAIvern, model and attempt; where it is (fetching files, loading the model, working, handing in the loot, reporting) and for how long; the file it is downloading, how fast and how long is left; and the plugin's latest progress;
  - each todo of the quest in hand, and of the newest quests it ended: its input, as its quest giver gave it, cut short where it is long; whether it is done, failed, being worked on or waiting, with the seed it used or its error; and small pictures of the images among its input files and its loot, each as it comes. The Now tab shows what the todo the peon is on asks, in its input's first words, and the quest's loot so far;
  - the tAIverns it serves, as the server says; its connection to each, and why it last dropped. Serving none, it says to add it on a tAIvern's Peons tab, and with its key refused, that the key was revoked or its user deleted;
  - the machine: each GPU's VRAM and the RAM, free and total;
  - the model loaded, and how full the cache is;
  - its plugins, with their versions and kinds, and each one's engine: which build, and how its download goes;
  - on its Quests tab, the quest in hand with its todos, then the quests waiting in its tAIverns and what each group of them needs ("The peon's setup", above): those this peon can take; those that need something on it first, a plugin or a model, with the button that gets it; those that wait for their quest giver; and those that can't run here, and why; then the newest quests it ended, each with its todos, the newest open. The tab carries the count of quests waiting, marked while some need something on this peon. With no quest in hand, the Now tab says the same in a line, with a button to the Quests tab. A waiting quest's inputs don't show: the peon has them only once it takes the quest;
  - on its Setup tab, the peon's setup: the plugins built in, each on or off, and the tAIverns' models, with the folder the models are kept in;
  - the watchdog: how many times it started the peon, and each crash, with its exit code and the quest it was on;
  - the quests it ended, newest first: done, failed, stopped (and why), or lost in a crash. A person deletes one from the page, with its todos and pictures, on the Now tab's list or the Quests tab's card; its tAIvern keeps it, and the dashboard deletes it there (CONTEXT.md, decision 71);
  - its log, the console's lines, which name each tAIvern by its name, as the server says it, with its id only the first time, apart from the links to the dashboard; a tAIvern whose name the server hasn't said is named by its id.
- **The watchdog serves it,** so it outlives the peon's crashes.
  - The peon tells its watchdog what it is doing over a named pipe that only the same user can open. The watchdog opens the pipe before it starts the peon, and names it to the peon (`--status-pipe`).
  - Each line on the pipe is JSON: a log line, the peon's status (every half second), a quest that ended, the todos of the quest in hand once its inputs are here, a todo that ended, or a picture of one of a todo's images.
  - **Todos and their pictures, in memory alone.** The watchdog keeps the todos of the 10 newest quests, and their pictures up to 64 MB in all, the oldest going first; nothing of them is written to disk, and they go when it ends. A todo's input comes cut: strings at 2,000 characters, arrays at 50 items, and one longer than 8 KB even so as the start of its text. The peon makes the pictures beside the quest, which never waits for them: PNGs of 384 pixels on the longer side, of the images among at most 64 input files and 64 files of loot of a quest, read as the plugins read images. A todo's loot is read as the todo ends, before its work folder goes.
  - A quest the peon was on when it crashed is recorded as lost. The peon's last status stays through the restart, for its machine and plugins.
  - The peon's console stays its own, since native engines write to it too.
  - Under `--no-watchdog`, the peon serves its page itself.
- **This machine only.** Kestrel listens on localhost, at port 8790 unless `--ui-port` gives another. It answers only requests addressed to localhost, so a web page elsewhere can't read it through a name of its own pointed at 127.0.0.1. `--no-ui` turns it off. `--ui-address`, or `TAIVERNS_UI_ADDRESS`, gives it another address to listen on: in the Docker image, every address of the container, `0.0.0.0`, whose port is published to the host's localhost alone ("The peon in Docker"). It still answers only requests addressed to localhost, and says its address as localhost. If the port is taken (by another peon on the machine), the peon runs without a page. The server still never calls a peon, and a peon still needs no open port.
- **It shows, and changes the peon's setup.** It has three tabs: Now, what the peon is doing; Quests, what waits and what it needs; and Setup ("The peon's setup", above). It opens on Quests while no plugin is on. It names each tAIvern by its name, with its id beside it. Three things on it change what the peon does: an engine's download (CONTEXT.md, decision 41), turning a plugin on or off, and fetching a model ahead (decision 48); and one changes what it shows: deleting a quest it ended (decision 71). While an engine waits for a yes, or its download failed, a card on top shows the build chosen and why, its size, and a button for each build that runs here, each with its size, the one chosen first; then the download, how fast and how long is left, and where it was unpacked. The plugins' card shows each one's engine and the devices it found; while a plugin's engine has its card on top, the plugin points to it, with no download or buttons of its own, so that each download shows once.
  - Any web page can send a request to localhost, so those controls tell the page's own requests from those of other sites. `POST /engines/{plugin}/download`, with `{"build": name}`; `POST /plugins/{plugin}`, with `{"on": true or false, "build": name}`; `POST /models/{pool}/{model}/fetch`, with `{"version": n}` or none for the current one; and `DELETE /jobs/{id}` are taken only with an `Origin` that is the page's own, a `Sec-Fetch-Site` of `same-origin` if the browser sends one, and the page's token in `X-Taiverns-Page`. The token is new each time the page starts, and is served in the page itself, which another site can't read; it also makes a cross-site request one that the browser must ask about first, which the page never allows. Any other request is refused (403), on top of the check of the host it is addressed to. A page left open while the peon started again holds the old token: refused, it reads the token from the page the peon serves now, and asks once more.
  - An engine's download is taken only for a build offered while the engine waits for a yes or its download failed (otherwise 409). It answers at once (202); the download shows on the page as it goes.
  - Deleting a quest from the page takes every attempt of it the watchdog keeps, with their todos and pictures, and answers 204; the quest in hand is refused (409), and one the page keeps nothing of is 404. The crashes it was on stay in the watchdog's list.
  - Turning a plugin on, which may download its engine, and fetching a model answer at once too (202), and show on the page as they go; turning one off answers when it is done (200). A plugin not built in, or a model the tAIvern doesn't have, is 404; a plugin being turned on already, or that can't run here, 409; a tAIvern that can't be reached, 502. The answer shows beside the button that asked, a refusal too, in each card.
- **One file,** `Page/index.html`, with its script and styles, is embedded in the worker, so the worker builds with .NET alone. The page listens to `GET /events`, server-sent events that carry the state and the new log lines at each change. `GET /state` and `GET /log?after=n` give the same as JSON, and `GET /setup` the setup view. The state names the quests whose todos the watchdog keeps, each with a version: the page reads a quest's todos, `GET /jobs/{id}/{attempt}`, when its version changes, and each picture, `GET /pictures/{id}`, a PNG under an id never used again, which the browser keeps.
- The worker needs the ASP.NET Core runtime, for Kestrel. The executables carry it, the Docker image's among them, and the .NET SDK has it for the .NET tool.

### The peon in Docker

The Docker image `taiverns/worker` runs the peon in a container, on any machine with Docker: one more way to get it, beside the executable and the .NET tool, and it works as they do (CONTEXT.md, decision 46). Its Dockerfile is `workers/dotnet/Dockerfile`.

- **What it is.** The single-file executable each .NET release makes for Linux, `taiverns-linux-x64` or `taiverns-linux-arm64`, on Ubuntu 26.04, for linux/amd64 and linux/arm64. Ubuntu 26.04, for its C library: some releases of stable-diffusion.cpp have been made on it, and their Linux builds need its glibc, 2.43 (CONTEXT.md, decisions 41 and 46). Beside it, what the peon and its engines need of the system: `ca-certificates`, for HTTPS; `libgomp1`, OpenMP's runtime, which stable-diffusion.cpp's Linux builds link to; `libvulkan1`, the Vulkan loader; `mesa-vulkan-drivers`, the Vulkan drivers for AMD's and Intel's GPUs; and `libx11-6` and `libxext6`, which NVIDIA's Vulkan driver links to. It is about 480 MB unpacked, most of it Mesa's drivers and the LLVM they use. Its entry point is `taiverns`, and its command `worker` unless one is given.
- **One volume, `/data`,** holds everything the peon keeps on a machine. The image makes the local application data `/data` (`XDG_DATA_HOME`), so the key is in `/data/taiverns/worker.json`, the plugins turned on in `/data/taiverns/plugins.json`, the model cache in `/data/taiverns/worker` and the plugins' engines in `/data/taiverns/engines`. A named volume and a folder of the host's mounted there hold them alike.
- **Getting its key** is as on any machine ("Getting its key", above): a join link or pairing, and the key is kept in the volume.
  - `docker run -it --rm --gpus all -h $(hostname) -v taiverns:/data -p 127.0.0.1:8790:8790 <image> worker join <link>`, or `… <image> worker --server <origin>` to pair, as the dashboard gives it ("The dashboard"). It runs in the foreground, as the other ways do, and asks at the terminal before it downloads an engine.
  - Later, the same command with `worker` alone after the image starts it again; with `-d --restart unless-stopped` in place of `-it --rm`, Docker keeps it running, and the first start's choice of plugins, an engine's download and each model's, wait for a yes on the peon's page, or `--yes`, with which the peon also downloads the models of the quests it takes by itself.
  - `-h $(hostname)` names the container after the machine, which names the peon's key: without it, the key would be named after the container's id. `$(hostname)` is the machine's name in PowerShell and in a POSIX shell alike.
  - Without a volume, `--server` and `--key` (or `TAIVERNS_KEY`) start it with a key given, as for scripts; it serves the tAIverns the key has joined.
- **The GPU** is handed to the container by Docker.
  - NVIDIA's, with `--gpus all`, through the NVIDIA Container Toolkit on Linux. The image asks the toolkit for NVML (`utility`), CUDA (`compute`) and Vulkan (`graphics`), which it brings in from the host's driver (`NVIDIA_DRIVER_CAPABILITIES`). stable-diffusion.cpp publishes no CUDA build for Linux, so in a container the `stable-diffusion-cpp` plugin runs its Vulkan build on NVIDIA's GPU, or a CUDA build of one's own given with `--engine`, put in the volume.
  - AMD's and Intel's, with `--device /dev/dri`, on Linux, through Mesa's Vulkan drivers in the image.
  - Docker Desktop on Windows hands a container NVIDIA's GPU for CUDA alone: WSL, the Linux it runs containers in, has no Vulkan driver of NVIDIA's. The peon finds the GPU through NVML, but the Vulkan build runs on the CPU, so on Windows the executable is the way. Docker on a Mac hands a container no GPU.
- **The peon's page** listens on every address of the container (`TAIVERNS_UI_ADDRESS=0.0.0.0` in the image): a port Docker forwards reaches the container's own address, never its localhost. The command publishes it to the host's localhost alone, `-p 127.0.0.1:8790:8790`, so that, as for any peon, only the machine itself reaches it, at http://localhost:8790. It still answers only requests addressed to localhost. Published to every address (`-p 8790:8790`), it would be on the network: a browser there that names the machine is refused, but not a program that says it is addressed to localhost, and the page shows the quests' inputs.
- **A server on the machine's localhost,** as in development, is `host.docker.internal` from inside the container, since localhost there is the container's own. The dashboard's command says so when the dashboard is on localhost, with `--add-host host.docker.internal:host-gateway`, which Docker on Linux needs for the name; Docker Desktop has it already.
- **Model files the machine has** go in with a folder mounted, `-v <folder>:/models:ro`, and `--models /models`.
- **The watchdog** runs in the container as on any machine, and serves the page. `docker stop` stops it, and with it the peon; a restart policy brings the container back if the watchdog itself ends.

### The first plugins

Each plugin is named after its runtime; the kinds it runs say the task. Each kind's settings, what it gives back and what a model version's defaults may hold are in its contract, in `kinds/` ("An agent as quest giver"), which the worker's tests hold the plugin to.

1. **`stable-diffusion-cpp`** (`image.generate`, `image.edit`): stable-diffusion.cpp in-process, through its C API.
   - It handles models bigger than the card. Depending on free memory, it keeps the weights in RAM or reads them from disk.
   - A failed pass is tried again from disk, or with a fresh engine when the GPU's memory is fragmented.
   - It runs every model family stable-diffusion.cpp supports.
   - It starts from an engine already written and tuned for an 8 GB card (CONTEXT.md, decision 8).
   - **A model's files** are one whole model (`model`), as Stable Diffusion 1.x and SDXL come, or a diffusion model (`diffusion`) with the text encoders its family uses (`clip-l`, `clip-g`, `t5xxl`, or a language model as `text-encoder`, with its `vision` part for models that read the image, and its `tokenizer`, a `tokenizer.json`, for one that doesn't carry its own, as Ming-Image's) and its `vae`. Loading a model makes the engine's context for it, which reads the weights with the first image and keeps them for the rest. A model the engine makes no images with doesn't load.
   - **A quest's todos** each make one image, one after another, on the model loaded.
   - **A todo's input** is JSON: `prompt`, which it needs; `negativePrompt`, `seed`, `width` and `height` (both or neither), `megapixels`, `steps`, `cfg`, `sampler`, `scheduler`, `flowShift`, `strength`, `vaeTiling` and `loras`, which it may give. A setting not given comes from the model version's defaults, then from the engine, which chooses for the model. The defaults may hold the same settings but the prompt, the seed and the LoRAs, a `promptPrefix` for every prompt, and three for the model itself: `rng`, `flashAttention`, and `alpha` for a model that takes an image's transparency as it is. A setting the plugin doesn't know fails the quest as invalid input, so a typo isn't silently ignored.
   - **`image.edit`** edits the todo's first image, and reads the others as more references: its images are its files but its LoRAs. Without `strength`, the images are references the model reads, as edit models take them; with it, the first image is the one to change, image to image, and `strength` says how much. `image.generate` takes images the same way, as references, but needs none.
   - **LoRAs** (`loras`), for both kinds: `[{ "file": "<sha256>", "strength": 0.8 }]`, each one of the todo's own files, named by its sha256, and how strongly it applies, from -2 to 2, or 1, as trained, when not given (CONTEXT.md, decision 50).
     - Being the todo's files, they come as its other inputs do, and the peon keeps them by hash: a LoRA used again isn't fetched again.
     - They apply to the todo's image alone. The plugin gives them to the engine with the image, never with the loaded model. The engine merges a LoRA into the weights it changes, or applies it as it runs for quantized or offloaded weights, and when the next image asks for other LoRAs or none, it reads those weights again from the model's files: the next quest gets the model as it was loaded, and the model isn't loaded again.
     - A LoRA that isn't one of the todo's files, a strength outside -2 to 2, or a LoRA named twice fails the todo for good as invalid input; so does a file the engine can't read as a LoRA of the model.
     - A peon whose plugin is older than 0.3.0 refuses `loras` for good, as a setting it doesn't know: a model version meant for quests with LoRAs names 0.3.0 or newer as its plugin's version.
   - **The size** is the one given; otherwise the first image's shape, or a square, at about `megapixels` (1 by default), each side a multiple of 32. Above about 1.2 megapixels the VAE works in tiles unless `vaeTiling` says otherwise.
   - **Images in** may be PNG, JPEG, BMP, GIF, TGA, PSD or HDR, read with StbImageSharp, a managed port of the stb_image that stable-diffusion.cpp's own programs read with (CONTEXT.md, decision 42). Transparent parts go on white, unless the model takes transparency.
   - **The loot** is one PNG for each todo, its pixels exactly as the engine made them, with the engine's own record of how in the PNG's text (the prompt, the seed, every setting), and the output `{ "width", "height" }`. The todo's output document keeps the seed and every setting, each LoRA by its sha256 with its strength among them, to make it again.
   - **Progress** is the engine's stages and sampling steps. When the model turns out to be read from disk at every step, slow, the progress says why, and what helps.
   - **Failures:** running out of RAM or VRAM fails the attempt as worth another try, on a peon with more; a setting the engine refuses fails its todo for good, and a model it can't load the quest. Cancelling the quest stops the engine mid-image.
2. **`onnx`** (`image.matte`, `image.embed`, `image.detect`): ONNX Runtime in-process, through its .NET API (CONTEXT.md, decisions 52, 56 and 57).
   - **Its engine** is one release of ONNX Runtime, which the plugin names with the sha256 of each of its builds' archives ("Getting the engine", above):
     - **A build for each system, GPU and processor ONNX Runtime publishes one for,** and the peon takes the one that runs on it (CONTEXT.md, decision 52):
       - CUDA 13's and CUDA 12's, for an NVIDIA GPU, on Windows and Linux on x64: ONNX Runtime's own builds for each, with NVIDIA's libraries beside them, cuBLAS, cuFFT, cuDNN 9.14, NVRTC (which cuDNN compiles some of its engines with as it runs), cuRAND (on Linux) and the CUDA runtime (but for CUDA 13 on Windows, where each library carries its own), of the CUDA ONNX Runtime was built with: some 1.2 to 1.4 GB for CUDA 13's, 1.9 to 2.05 GB for CUDA 12's. On Windows they come from NVIDIA's own archives, but NVRTC from its package for Python, a quarter of its archive's size; on Linux from NVIDIA's packages for Python, which are zips, since its archives there are tars compressed with xz, which .NET doesn't unpack. Each says what it needs of the GPU (CONTEXT.md, decision 53): a driver for its CUDA; a card of compute capability 7.5 (Turing) or newer, the lowest that cuDNN 9.14 runs on; and one that ONNX Runtime's own code has machine code for, since it carries no PTX: 7.5, 8.0, 8.6, 8.9 and 12.0 in the CUDA 13 builds, and 9.0 too on Linux; 7.5, 8.6, 8.9 and 12.0 in CUDA 12's for Windows, and 8.0 and 9.0 too in Linux's. The peon takes CUDA 13's where the driver runs it, CUDA 12's with an older driver, and the CPU's for a card older than Turing or one neither has code for, such as Hopper on Windows or Blackwell for data centres, saying what each CUDA build needs that it lacks;
       - Core ML's, on a Mac with Apple silicon: ONNX Runtime's build for it, whose Core ML provider runs a network on the GPU and the Neural Engine, and on the CPU what Core ML doesn't take;
       - the CPU's, on Windows and Linux, x64 and arm64, from ONNX Runtime's release, under 100 MB: for any other machine, and offered beside CUDA's. A network of 1024 pixels square takes some twenty seconds a picture on a desktop's CPU, and a few on a GPU.
     - **Not listed:** DirectML's, which ONNX Runtime stopped publishing after 1.24; and its WebGPU provider, which can't run the matting networks. An AMD or Intel GPU gets the CPU's build for now ("Open questions").
     - **On Linux, NVIDIA's libraries are loaded first,** by path, from the build's folder: ONNX Runtime's CUDA provider looks for them by name only where the system looks, and finds those already loaded. They find each other beside them.
   - **ONNX Runtime's .NET API is built into the worker,** without a native library: the NuGet package `Microsoft.ML.OnnxRuntime.Managed`, at the release's version, which moves with the release, by hand: Dependabot leaves ONNX Runtime alone, and a test fails where the managed API, or the native library the tests load, isn't the pinned release's. The plugin hands it the library in the engine's folder before anything of it loads, and proves it: its version, and the execution provider it runs on, CUDA's (loading with NVIDIA's libraries), Core ML's or the CPU's, as the build has. One process loads one build.
   - **A model's files** are one ONNX file (`model`), and, for a network whose weights are in a file of their own, that file (`data`), which ONNX Runtime finds beside the network by the name the network gives it: the version names its files so (`onnx/model.onnx` and `onnx/model.onnx_data`), and the network is read from the version's folder (CONTEXT.md, decision 54). A version without names can't have a `data` file. Loading the model makes ONNX Runtime's session for it, through CUDA, Core ML or on the CPU, as the build runs, which is kept for the model's quests.
   - **Each kind is a task on the model loaded:** what it hands the network, and what it makes of what comes out. Loading ONNX Runtime and running a session are the plugin's, shared by every kind, so that later kinds on ONNX, such as an image-to-3D model, come as more tasks.
   - **GPU memory between runs.** On CUDA, ONNX Runtime keeps what a run took in its arena for the next, and grows it for each shape of input it hasn't fitted before: over pictures of many shapes, to several times what the largest needs. So a model's first run, a run of another shape than the one before it, and a quest's last run let go, as they end, of what the arena holds and no run uses (the run option `memory.enable_memory_arena_shrinkage`), the weights kept: between quests a model holds little more than its weights. Runs of one shape after another, as a network of a fixed size's all are, and a detection network's, whose letterbox gives every picture one shape, keep it (CONTEXT.md, decision 56). On the CPU, ONNX Runtime's arena is off.
   - **`image.matte`:** how much of each pixel of each picture belongs to its subject, from 0 to 1, by a matting network that takes a square picture and gives a matte of the same square.
     - **The pictures** are each todo's files, one or more, read as `stable-diffusion-cpp` reads images, their transparency kept. The model is loaded once for all of them, the quest's todos one after another.
     - **Each picture** is stretched to the network's square over a fill colour, with Mitchell's cubic filter, as Skia draws an image into a rectangle: its colours are first held premultiplied by their alpha to 8 bits, as Skia holds them, so that the colour a clear pixel's file holds doesn't show. Then it is normalised, each channel less its mean over its deviation, and handed to the network as three planes. The matte is the network's last output of one plane of that square, through a sigmoid when its values aren't already from 0 to 1, shrunk back to the picture's size, each pixel the average of the area it covers.
     - **Settings:** `mean` and `deviation`, three numbers each, for red, green and blue on a 0-to-1 scale, ImageNet's when not given; `fill`, the colour behind transparent parts, three whole numbers from 0 to 255, mid grey (128) when not given; and `size`, the side of the square, for a network whose input leaves it open, 1024 when not given. The model version's defaults may give all four, and a todo's input the first three, for its pictures. A size that isn't the network's own, or a setting the plugin doesn't know, fails the todo as invalid input.
     - **A todo's loot** is one matte per picture, in the todo's order: a grey PNG of 8 bits at the picture's size, 0 to 255 for 0 to 1. Its output is `{ "mattes": [{ "picture": "<sha256>", "width", "height" }] }`, one for each picture, in the same order. Its output document keeps the settings used, with the size the network took.
     - **What is done with a matte** is the quest giver's: snapping its edge, mending it, cutting the subject out.
     - **Progress** is the stage `matting`, a step for each of a todo's pictures. Cancelling the quest stops ONNX Runtime mid-picture.
     - **Failures:** running out of RAM or VRAM fails the attempt as worth another try, on a peon with more; a file ONNX Runtime can't load, or a network that takes no square picture of three channels or gives no matte, fails it for good.
   - **`image.embed`:** a picture's embedding, a vector of floats from a vision network, for a quest giver to search, group or compare pictures by (CONTEXT.md, decision 56).
     - **A todo is one picture,** its only file, read as `image.matte` reads them, its transparent parts over the fill; a todo of no picture or of several fails as invalid input. A quest of many pictures is a quest of many todos, run one after another, one picture to a run of the network. A picture in a format the plugin doesn't read, such as AVIF or WebP, the quest giver converts before posting it.
     - **The picture is brought to the network's input as most models' processors bring it,** with PIL's arithmetic:
       - resized with PIL's bicubic filter, antialiased, its colours premultiplied by their alpha: its short side to `size`, its shape kept, the long side cut to a whole pixel; or, with `resize: "square"`, stretched to a square of `size`;
       - cut to the network's input: a square of `crop` from its middle; or, without one, each side made a multiple of `patch`, cut down to the multiple below from the middle (`fit: "crop"`) or padded up to the one above with the fill (`fit: "pad"`). A side the network's input fixes is that side;
       - normalised, each channel less its `mean` over its `deviation`, and handed to the network as three planes, in the order `channels` says.
     - **The embedding** is one vector of the network's `output`, its first when not given: the output itself when it is one vector (`[1, dim]`); or, of an output of tokens (`[1, tokens, dim]`), as `pooling` says, the first token, the class token (`cls`, when not given), or the `mean` of the tokens past the first `skip` (a class token, registers). With `l2`, it is scaled to a length of 1.
     - **Settings:** `resize`, `shortSide` or `square`; `size`, the network's side where its input fixes a square, else 224; `crop`, none, or the network's side where it fixes a square; `patch`, 1; `fit`, `crop` or `pad`; `fill`, mid grey (128); `mean` and `deviation`, ImageNet's; `channels`, `rgb` or `bgr`; `output`; `pooling`, `cls`, `mean` or `pooled`, from the output's shape when not given; `skip`, 0; and `l2`, false. What a network was trained with is its model version's, in the defaults. A todo's input may give any setting over them, for its own picture, such as a smaller `size` for a crop than for a whole picture. A setting the plugin doesn't know or outside its range, or one that doesn't fit the network (a `crop` other than the side it fixes, an output it doesn't have, a pooling its output's shape doesn't allow), fails the todo as invalid input. A network whose input leaves the size open though its position embeddings take one size needs that size as `crop` in its version's defaults.
     - **A todo's output** is `{ "dimensions": 768, "embedding": "<base64>" }`: the vector's floats, each four bytes little-endian (IEEE 754's single), in base64, every bit kept, in a third more than their bytes, some 4 KB for 768 floats. A todo has no loot. Its output document keeps every setting as used, with the size and crop worked out, and the width and height the network took.
     - **Progress** is the stage `embedding`, one step for the todo's picture. Cancelling the quest stops ONNX Runtime mid-picture.
     - **Failures:** running out of RAM or VRAM fails the attempt as worth another try, on a peon with more; a file ONNX Runtime can't load, or a network that takes no picture of three channels, fails it for good.
   - **`image.detect`:** the objects in a picture, by a detection network: for each, its box, its score, its class and, where the network gives them, its keypoints, such as a face's eyes (CONTEXT.md, decision 57).
     - **A todo is one picture,** its only file, read as the other kinds read them, its transparent parts over the fill; a todo of no picture or of several fails as invalid input. A quest of many pictures is a quest of many todos, one picture to a run of the network.
     - **The picture is letterboxed into the network's input as YOLO's own code does it:** scaled to fit, its shape kept, its fitted size rounded to whole pixels, resized as OpenCV resizes (bilinear, without antialiasing, its colours premultiplied by their alpha), and padded with the fill, the picture in the middle (`letterbox: "centre"`) or in the top left corner (`"topLeft"`). A side the network's input fixes is that side; a side it leaves open is `size`. Then it is normalised, each channel less its `mean` over its `deviation`, and handed to the network as three planes, in the order `channels` says. Every picture so has one shape, and the arena keeps what it holds between a quest's runs.
     - **What the network gives is read by a decoder, chosen by `layout`,** one of the layouts the plugin knows, each with its own settings: a typed extension point (`IDetectionLayout`), where a new layout is one more class. A layout reads networks of a shape, never a named network.
       - **`anchorFree`,** when not given: one output shaped `[1, 4 + classes + keypoints × 3, anchors]`, as YOLO's networks from v8 on give it. For each anchor, its box's centre and size, its score for each class, from 0 to 1, and for each of its `keypoints` (none when not given), where it is and how sure the network is of it. An anchor's class is the one it scores best.
       - **`anchorBased`:** for each of its `strides` (8, 16 and 32 when not given), an output of scores, one of boxes and, where the network gives them, one of keypoints, shaped `[rows, values]` or `[1, rows, values]`, as SCRFD's face detectors give them. A stride's rows are the places of its grid, a place every stride pixels from the input's top left corner, row by row, with `anchors` side by side at each (2 when not given). A box is its distances from its anchor to its left, top, right and bottom, a keypoint its distances across and down, all in strides. The outputs are found by their rows; an output no stride reads means the strides or the anchors aren't the network's, and an input whose side a stride doesn't divide is refused before the network runs.
     - **The objects kept** are those scored at `score` or above; of those of a class whose boxes overlap by more than `iou` (their intersection over their union), only the one scored highest, the next among the rest, and so on, as YOLO's code keeps them, at most 30,000 weighed. Each box and keypoint is brought back to the picture's pixels and kept within it, a box of no area left out, the highest scored first, up to `limit`.
     - **Settings:** `layout`, with its own (`keypoints`; `strides` and `anchors`); `size`, 640; `letterbox`, `centre`; `fill`, YOLO's grey (114); `mean`, 0, and `deviation`, 1; `channels`, `rgb` or `bgr`; `score`, 0.25; `iou`, 0.45; `limit`, 100, up to 1,000; and `names`, the classes' names in the network's order, none when not given. What a network was trained with is its model version's, in the defaults; a todo's input may give any setting over them, for its own picture, such as a higher `score`. A setting the plugin doesn't know or outside its range, another layout's setting, a `size` other than the side the network fixes, outputs the layout can't read, or `names` not one for each of the network's classes, fails the todo as invalid input.
     - **A todo's output** is `{ "width", "height", "detections": [{ "box": { "x", "y", "width", "height" }, "score", "class", "name", "keypoints": [{ "x", "y", "score" }] }] }`: the picture's size, and each object, the highest scored first, its box by its top left corner and its size, in the picture's pixels; `name` only with `names`, `keypoints` only where the network gives them, and each keypoint's `score` only where the layout has one. A todo has no loot. Its output document keeps every setting as used, with the width and height the network took, and `size` only where its input leaves a side open.
     - **What is done with the objects** is the quest giver's: cutting them out, aligning a face by its keypoints, tracking them across frames.
     - **Progress** is the stage `detecting`, one step for the todo's picture. Cancelling the quest stops ONNX Runtime mid-picture.
     - **Failures:** running out of RAM or VRAM fails the attempt as worth another try, on a peon with more; a file ONNX Runtime can't load, or a network that takes no picture of three channels, fails it for good.
3. **`trellis-cpp`** (`mesh.generate`): trellis.cpp, a port of TRELLIS.2 to ggml, makes a textured mesh of one picture, through its own server, `trellis-server`, run beside the peon (CONTEXT.md, decision 53).
   - **Its engine** is the release v0.8.1 of trellis.cpp, downloaded, checked and unpacked like any plugin's ("Getting the engine", above), with every build it publishes, for Windows and Linux on x64:
     - CUDA 13's, NVIDIA's runtime inside, for a driver for CUDA 13 and a card of compute capability 7.5 (Turing) or newer;
     - CUDA 12's, NVIDIA's runtime inside, for a driver for CUDA 12 and a card of 6.0 (Pascal) or newer: built for Pascal and Volta, which CUDA 13 left behind, it runs on newer cards through its PTX;
     - Vulkan's, for any other GPU, and NVIDIA's where neither CUDA build runs;
     - ROCm's, only when asked: it needs AMD's HIP runtime on the machine.

     Loading it starts `trellis-server --help`, which proves the executable and its libraries load. Without a GPU, found through CUDA or Vulkan, the plugin can't run, and says why.
   - **A model's files** are TRELLIS.2's GGUF files, each under the role of the file the server reads it as: `ss_flow` and `ss_dec` (where the object is), `shape_flow_512` and `shape_dec` (its shape), `tex_flow_512` and `tex_dec` (its textures) and `dinov3` (reading the picture), which it needs; `shape_flow_1024`, for a mesh at 1024 or 1536, `tex_flow_1024`, used at 1024 where the 512 one is missing, and `birefnet`, to cut the subject out of its background, which it may have. A model version says the VRAM it needs as its requirement.
   - **Loading a model** makes a folder of the files under the names the server reads (`ss_flow.gguf`, …) in the plugin's folder beside the cache: a hard link to each file, which takes no room, or a symbolic link to a file on another drive, which Windows makes only with Developer Mode on, and to every file on Linux and macOS. A version whose files are named so, alone in its folder on the peon, as `add-local` names them from a folder of the server's files, is read from that folder as it is, and so is a folder of the machine's own files already named so. Unloading the model deletes what it made.
   - **The server** starts with the model's first quest, with the folder, on a free port of the loopback, with `--require-gpu`, on the GPU its build was chosen for (`CUDA_VISIBLE_DEVICES` with an NVIDIA GPU's UUID, `GGML_VK_VISIBLE_DEVICES` with its place among Vulkan's devices), and stays up for the next quests while the model is loaded. It reads the weights at every mesh, stage by stage, so between quests it holds little more of the GPU than its runtime's own context, under a GB. Unloading the model ends it, as does loading another plugin's.
   - **A todo** is one picture, its only file, in any format stb_image reads, sent to the server as it is: the subject cut out, with transparency. A quest's todos make their meshes one after another. A todo's input is JSON: `seed`, from 0 to 2147483647, random when not given; `resolution`, 512, 1024 or 1536, the mesh's geometry, 512 when not given, made in one pass at 512 and in a second above it, which needs `shape_flow_1024`; and `removeBackground`, false when not given, which has the server cut the subject out with BiRefNet and needs `birefnet`. Without it the picture's own transparency is kept, and a picture without any is cut out by the server as it can: with BiRefNet where the model has it, else by taking out a plain light background. A model version's defaults may give `resolution` and `removeBackground`. A setting the plugin doesn't know fails the todo as invalid input.
   - **A todo's loot** is one GLB, `mesh.glb`: the mesh with its UVs and PBR textures, in WebP. Its output is `{ "triangles", "vertices", "stages": [{ "stage", "seconds" }] }`, the time of each stage the server went through, and of starting it, where the todo did. Its output document keeps the seed, the resolution and `removeBackground`, to make it again: made again, a todo gives the same model, through to its full mesh, but trellis.cpp simplifies that mesh on the GPU in a way that varies a little from run to run, so the loot's triangles vary a little too.
   - **Progress** is the server's stages as it prints them (`[4/7] shape SLAT flow`), each with its place among them as its message, and in the stages that run a flow, the flow's steps (`6/12`).
   - **Failures:** running out of GPU memory or RAM, as the server's answer or its last lines say, fails the attempt as worth another try, on a peon with more; a server that crashed otherwise fails it as worth one more try, and for good the second time (the rule of two crashes); a mesh the server refused, such as of a picture with nothing in it, fails it for good. Cancelling the quest ends the server, which can't be told to stop a mesh.
4. **`pixal3d-cpp`** (`mesh.reconstruct`): pixal3d.cpp, a fork of trellis.cpp that runs Pixal3D, makes a textured mesh of four pictures of a subject, all around (CONTEXT.md, decision 76). It runs as `trellis-cpp` does, and shares its code (`MeshServerPlugin`): the same server, `trellis-server`, started, tied to the peon, read and ended the same way, with the same failures and progress.
   - **Its engine** is the fork's release v0.10.1-desktop-alpha, with every build it publishes, made as trellis.cpp's are, for the same GPUs and systems.
   - **A model's files** are Pixal3D's GGUF files for four views, each under the role of the file the server reads it as, all needed: `pixal3d_ss_flow_mv`, `pixal3d_shape_flow_512_mv`, `pixal3d_shape_flow_1024_mv` and `pixal3d_tex_flow_1024_mv`, its flows for four views; `pixal3d_naf`, which lifts the pictures' features onto the shape; and `ss_dec`, `shape_dec`, `tex_dec` and `dinov3`.
   - **A todo** is four pictures, in the order a turntable at eye level sees the subject: front, right, back and left, the subject facing left in the right view. Each must come cut out, with transparency, since the server cuts nothing out of several views, at the same scale in all four, centred, about 85% of the picture's height, as Pixal3D's own views are framed: the server is told so (`mesh_scale` 1), having no cameras to work it out from. Its input: `seed`, as for `trellis-cpp`, and `resolution`, 1024 or 1536, 1024 when not given, which a model version's defaults may give. Fewer or more than four pictures, or one with no transparency, fail the todo as invalid input.
   - **A todo's loot and output** are `trellis-cpp`'s: one GLB, `mesh.glb`, and the stages' times; its output document keeps the seed and the resolution.
5. **Later:**
   - `llama-cpp` (`llm.chat`), on llama.cpp: a quest is the conversation so far in and one answer out, with the tokens streamed as progress. Live chat, where someone waits on each reply, and an OpenAI-compatible endpoint are not in the first version (CONTEXT.md, decision 16);
   - `whisper-cpp`, on whisper.cpp;
   - more 3D (`mesh.generate`, `mesh.reconstruct`): other image-to-3D models, such as those on ONNX Runtime, through `onnx`; and photogrammetry from many photos, with COLMAP and OpenMVS.

ComfyUI is not a runtime here (CONTEXT.md, decision 5).

## The server

The server runs on Cloudflare (CONTEXT.md, decisions 4 and 22):

- **The API** is a Cloudflare Worker, written in TypeScript.
- **Each tAIvern's board** is a Durable Object of its own: an object with its own SQLite storage that handles one request at a time. It holds the tAIvern's jobs and their leases, and the sockets of the peons that serve it.
  - Since it handles one request at a time, each job goes to exactly one peon, without locks.
  - Its alarms expire leases.
  - Its storage is paid for by the rows it reads, so what it does often, a lease's check, a heartbeat, a quest offered, the dashboard's look at the board every few seconds, reads only what it needs, never the whole history; the dashboard's counts of quests and of each peon's attempts are tallies kept as they change (CONTEXT.md, decision 75).
  - A busy tAIvern doesn't slow the others down, since each board is an object of its own.
  - Its logic sits behind a small storage interface, so that a build on Node and PostgreSQL stays possible if Cloudflare ever stops fitting.
- **The directory** is one more Durable Object. It holds the accounts and keys, the list of tAIverns, and which peons and quest givers have joined which. Each tAIvern's models are on its board.
- **Files** travel peer to peer, or sit in the store a tAIvern's owner connected, a bucket or a folder in their OneDrive or Google Drive; the server keeps none of its own (see "Files").
- **The dashboard** is static files served by the same Cloudflare Worker (`server/dashboard`), ahead of the API: Cloudflare serves them, and the API's paths match none of them. Users sign in to it with their email and a password, which is one of their account keys (CONTEXT.md, decision 45), or with an account at Google, Microsoft or GitHub whose verified email is theirs, which gives the browser an account key of its own (decision 67); the browser keeps the key. What comes after those ways in is an open question.
- **Running a server:** anyone deploys it from the repository to their own Cloudflare account, with the README's Deploy to Cloudflare button or `wrangler deploy` (CONTEXT.md, decision 68): a Cloudflare Worker and its Durable Objects, with no bucket. Each tAIvern's store is the one its owner connects (CONTEXT.md, decisions 36 and 62), so the server needs no keys of its own to sign links. `wrangler dev` runs all of it on one machine, for development and for the contract tests.
  - **To offer OneDrive,** whoever runs the server registers an app with Microsoft (Microsoft Entra, App registrations), for personal and work accounts, with the redirect URI `https://{the server}/oauth/onedrive` and the delegated permissions `Files.ReadWrite.AppFolder`, `offline_access`, `openid` and `email`; and sets its id and a secret as the Cloudflare Worker's secrets, `ONEDRIVE_CLIENT_ID` and `ONEDRIVE_CLIENT_SECRET` (`wrangler secret put`). The app's name names its folder in every owner's OneDrive.
  - **To offer Google Drive,** they make an OAuth client of the kind "Web application" in a Google Cloud project with the Drive API on, with the redirect URI `https://{the server}/oauth/googleDrive` and the scopes `drive.file`, `openid` and `email`; publish its consent screen, since one left in testing gives refresh tokens that end within days; and set `GOOGLE_CLIENT_ID` and `GOOGLE_CLIENT_SECRET`. Google publishes it only with a home page and a privacy policy: the server's own address, and `https://{the server}/privacy`, the page the dashboard serves (`server/dashboard/public/privacy.html`) on what the server keeps about its users, which its operator changes if they add anything, such as analytics.
  - **To let users sign in with Google or Microsoft** (CONTEXT.md, decision 67), they add the redirect URI `https://{the server}/sign-in/google` to the Google app, and `https://{the server}/sign-in/microsoft` to the Microsoft one: the same apps sign users in, asking only for `openid` and `email`. The Microsoft app keeps Microsoft's default of leaving out of its tokens an email whose domain's owner Microsoft doesn't know (`removeUnverifiedEmailClaim`, on for an app made since June 2023), since only a verified email signs a user in.
  - **To let users sign in with GitHub,** they register an OAuth app with GitHub (Settings, Developer settings, OAuth Apps) with the callback URL `https://{the server}/sign-in/github`, and set its id and a secret as `GITHUB_CLIENT_ID` and `GITHUB_CLIENT_SECRET`.
  - A server without them offers none of these stores (`storeNotOffered`), and signs nobody in with that provider. `ONEDRIVE_LOGIN_URL`, `ONEDRIVE_GRAPH_URL`, `GOOGLE_AUTH_URL`, `GOOGLE_TOKEN_URL`, `GOOGLE_API_URL`, `GITHUB_LOGIN_URL` and `GITHUB_API_URL` point it elsewhere than the providers, as the tests do.

The API, in outline. Everything a quest giver or a peon does with quests, models and files is under its tAIvern, `/pools/{pool}`; accounts are not.

| For | Call |
|---|---|
| users | open a tAIvern: `/pools`; let peons and quest givers in, and offer their own peons to others' tAIverns (plan, step 3) |
| | `POST`, `GET /pools/{pool}/join-links`, `DELETE /pools/{pool}/join-links/{id}`: the owner's account key: a tAIvern's join links for peons, the code shown once (CONTEXT.md, decision 38) |
| | `POST /pairings/find`, `POST /pairings/approve`: an account key: the machine that shows a pairing code, and approving it for tAIverns the account belongs to; the code goes in the body, never in an address |
| | `GET`, `DELETE /pools/{pool}/store`, `PUT` for a bucket and `POST /pools/{pool}/store/authorize` for OneDrive or Google Drive: the owner's account key: the store connected as the tAIvern's, never with its secret or tokens ("Files") |
| | `GET /pools/{pool}/settings`: a member's account key; `PATCH /pools/{pool}/settings`: the owner's: the tAIvern's settings, such as how long a quest waits for a quest giver that went with its files, and how long its store keeps inputs, loot and model files ("Files") |
| | `GET /pools/{pool}/storage`: the owner's account key: the times that apply, what the store holds, what will be deleted and what was, and any problem ("Files") |
| | `GET /me`: who a key is, and its account's tAIverns; for a peon's key, those it has joined (CONTEXT.md, decision 60) |
| | `PUT`, `DELETE /pools/{pool}/keys/{key}`: a peon key joins the tAIvern, by its own user's account key, its account being a member; or leaves it, by its user or the tAIvern's owner |
| | `DELETE /accounts/{id}`: the account's own account key: deletes the user, until an admin restores them (CONTEXT.md, decision 44) |
| | `GET /pools/{pool}/keys`: the tAIvern's quest givers and peons, by name, with whether each peon key has joined it |
| | `GET /pools/{pool}/board`: the board at a glance: counts, every peon and what it is doing, the quests in progress, the queue in line order with why each quest waits, and the latest to end |
| | `GET /pools/{pool}/jobs?state=…&tag=…&before=…`: the tAIvern's quests, newest first, a page at a time; `GET /pools/{pool}/jobs/{id}`: any of them; `POST /pools/{pool}/jobs/{id}/cancel`: their own; `DELETE /pools/{pool}/jobs/{id}`: an ended one, with its input and loot, their own, or any for the tAIvern's owner ("A quest's life") |
| quest givers | `POST /pools/{pool}/jobs` (a quest of its todos, each input a document by hash, within the limits: "What a quest holds"), `GET /pools/{pool}/jobs/{id}`, `POST /pools/{pool}/jobs/{id}/cancel` |
| | `GET /pools/{pool}/jobs?state=…&tag=…&before=…`: their own account's quests, newest first, a page at a time, so that a quest giver that started again finds those it left |
| | `GET /pools/{pool}/events`: one WebSocket for all the quests a quest giver follows (CONTEXT.md, decision 18). The quest giver says which of its own account's quests it follows (`follow`, at most 500 in a message, serving their files or not; `unfollow`), and each is answered with its `state` now, or its `end`; then come their states, progress and end, each with the quest's id, and for those it serves the signals between it and the peon holding the quest, for direct transfer ("Files"). A quest it can't follow is refused alone (`error`, with the quest's id). The quest giver closes the socket once it follows nothing; the server closes it only when the key is revoked or its account leaves the tAIvern |
| | `HEAD /pools/{pool}/files/{sha256}`, `POST /pools/{pool}/files` (an upload plan, of the store's links), `GET /pools/{pool}/files/{sha256}` (with a Range, or a redirect): the tAIvern's store, for a tAIvern that has one; a file the store deleted is `gone` |
| the owner, and the owner's quest givers | `/pools/{pool}/models`: add model versions, and point a name at one ("Adding a model"); any key of the tAIvern reads them; the owner's account key alone removes them (`DELETE /pools/{pool}/models/{name}/versions/{n}`, `DELETE /pools/{pool}/models/{name}`) |
| a peon's machine, with no key yet | `POST /join-links/use`: trade a join link's code for a key; `POST /pairings`: ask for a pairing, then `GET /pairings/{id}` with the pairing's secret until it is approved or expires. These, setting the server up and signing in, are the only calls that need no key |
| anyone, with no key | `GET /setup`: whether the server waits for its first admin; `POST /setup`, while it waits: whoever sends it first is that admin, and gets their first account key, their password; `POST /sign-in`: a user's email and password, answered with who they are |
| | `GET /sign-in`: the providers the server signs users in with; `POST /sign-in/{provider}`, with the browser's verifier, a secret of its own that no address carries: where to send the browser, for ten minutes; the provider sends it back to `GET /sign-in/{provider}`, which goes on to the dashboard with `?signIn={provider}` or `?signInError=` and why; `POST /sign-in/{provider}/key`, with the verifier: a new account key of the user whose verified email the provider vouched for, once, which says it is that provider's (`signedInWith`, CONTEXT.md, decision 67) |
| peons | `GET /pools/{pool}/workers/connect`: a WebSocket the peon keeps open to each tAIvern it serves. Over it the peon registers (the protocol it speaks, 2, which the server must speak too; plugins, with their kinds and the roles of their models' files; the machine), says when it is free or busy, is offered jobs, sends heartbeats (progress, a preview's hash, loaded models, free memory), hears of cancels (`cancel`, its reason `left` when the peon no longer serves the tAIvern) and of the tAIverns its key serves (`pools`, whenever they change), and exchanges signals with the quest giver of the quest it holds (`signal`, and `clientAway` when no quest giver serves it). The server closes it with the code `replaced` (4000) when another connection of the peon's key opens to the tAIvern, whose peon ends ("The peon"), and with `removed` (4001) when the key may no longer reach the tAIvern: revoked, removed from it, or its user or the tAIvern's owner deleted. `closeCodes` in `server/shared` names them |
| | `POST /pools/{pool}/jobs/{id}/done`, with a result for each todo, `POST /pools/{pool}/jobs/{id}/failed`, repeated until accepted |
| | `GET /pools/{pool}/queue`, also with an account key: what the tAIvern's queued quests need and why each waits (kind, model version, requirements, priority), never their input or who posted them, for the peon's setup (CONTEXT.md, decision 48) |
| admins | users and their keys: `/accounts`; a user's name and email, which the user changes too: `PATCH /accounts/{id}`; a user's role: `PUT /accounts/{id}/role`; deleting users and restoring them (`DELETE /accounts/{id}`, `POST /accounts/{id}/restore`); and everything an owner can, in every tAIvern, opening one for another user too |

- **Why WebSockets** (CONTEXT.md, decision 18): a Durable Object is billed while it holds a request open, and a hibernating WebSocket costs nothing while it idles. The peon still opens the connection: the server never calls anyone.
- **Accounts, tAIverns and keys.** Each person is a user, with an account (`/accounts`) (CONTEXT.md, decision 33), and an email of their own, which they sign in with.
  - A user opens a tAIvern and owns it.
  - Each of a user's quest givers has its own key, which posts to one tAIvern: its own owner's, or another's that lets it in. The project gets it as a connection string, with the server and the tAIvern ("The clients").
  - Each of a user's peons has its own key, and serves the tAIverns it has joined: its owner's own, and others' where both owners agreed. For now, a peon key joins tAIverns its account is a member of, one at a time, added by its own user (CONTEXT.md, decision 60). The key reaches the peon's machine through a join link or pairing, not by being copied there ("The peon", "Getting its key").
  - A user manages their own keys and tAIverns with an account key: it makes and revokes the account's other keys, opens tAIverns and lets peons and quest givers in, reads their boards, cancels the user's own quests and deletes them once ended (any quest of a tAIvern the user owns), but neither posts quests nor runs them. It is also the user's password: they sign in with their email and any of their account keys, and make a new one to change it. Signing in with a provider gives the browser a new account key, named for the provider, which the browser revokes as it signs out (CONTEXT.md, decision 67).
  - Who sees which quests: a tAIvern's owner sees every quest on its board, with its input and loot where the tAIvern's store holds them (principle 7; CONTEXT.md, decision 55). A quest giver's key sees only its own account's quests. What a quest giver or a peon from another user's account may see of the board is open.
  - Each user has a role, user or admin (CONTEXT.md, decision 45). An admin is a user like any other, who owns tAIverns, keys and peons, and whose own account key also does what an admin does: makes users and sets their roles, and does everything an owner can, in every tAIvern. Their quest givers' and peons' keys stay a user's.
  - The first admin is whoever sets a new server up (`POST /setup`), which is open while no admin can sign in: none who isn't deleted, with an email and an account key not revoked. The server refuses whatever would leave none (making the last such admin a user, deleting them, or revoking their last account key), so that nobody else can set it up again. The server has no key of its own.
  - Every key belongs to an account from the start, even while private, so going public needs no change to accounts or keys.
  - A user is deleted by an admin, or by themselves with their account key, and restored by an admin (CONTEXT.md, decision 44). Deleting erases nothing, and restoring brings all of it back:
    - every key of the user's stops working, and their peons' connections are closed; a key revoked on its own stays revoked after a restore;
    - the tAIverns they own close to everyone but admins, and every peon's connection to them is closed, other users' peons too; their quests, models and store stay on their boards;
    - they stay a member of others' tAIverns, shown there as deleted, and their quests there stay, as a revoked key's do;
    - nobody gives a deleted user a key, a tAIvern or a membership, and their join links and the pairings they approved give no peon.
- **The dashboard** reads the same API, and refreshes every few seconds while it is in view. A browser's WebSocket can't carry the key, so it asks rather than listens. It shows:
  - to anyone not signed in, at any address, a landing page (CONTEXT.md, decision 69): what tAIverns is, the problems it solves, how it works, what it runs and its words, with pictures that move and links to the repository, and at its top the card that signs a user in, with an email and a password, or with Google, Microsoft or GitHub where the server offers them; or, on a server no admin can sign in to yet, sets it up, whoever does it first being its admin, with their password shown once;
  - the user's tAIverns, each with its counts: its quests, and its peons online of those that have joined it, connected or not;
  - a tAIvern's board: its open quests first, each in full, and their place kept even when there is none: those in progress with their progress, then the queue in line order with why each quest waits (no peon online, none that runs its kind, none that meets its needs, or all busy); then the last few to end, the rest being in its history;
  - its peons: those that have joined it, connected or not, a member adding one of their own and the owner or the peon's user removing one; what each is doing, its machine's memory, the model version it has loaded and those in its cache, how full the cache is, what it can run (with each plugin's version), and how its quests went and how long they took;
  - its models: each name and the version it points at, with its plugin, kinds, needs, licence and source, its files and where they come from, and which peons have it loaded or cached; the older versions, which the owner can point the name back at or remove, and the model, which the owner can remove, each asked again before it goes; and, for the owner, a form to add a model or a version, and the models its peons already hold from the owner's other tAIverns, to add one at a time or all at once ("Adding a model");
  - its history, by state and by tag; its members, the users who share it, each with how many peons and quest givers they bring; and its quest givers and peons; its owner lets them in and removes them;
  - for its owner, its Storage tab: the store connected, a bucket connected there with its key or an account signed in to from there, and what the board deletes from it, by which times, what will go soon and what went ("Files"); and its Settings tab, with the times a quest waits for its quest giver and its store keeps inputs, loot and model files;
  - a quest: its todos, each with its input and loot (pictures shown, a click opening one large over the page, to zoom into and move around, and a Ctrl-click in a new tab), read from the tAIvern's store where it holds them, and their hashes where it doesn't; until when the store keeps them, or when they went; its progress, with the todo the peon is on; and each attempt with its record;
  - the user's own account, reached by their name at the top of every page: what the server keeps about them (their role, when they were added, their name and email, which they change there, and their account's id), how they sign in, with their email and a password, or with each provider the server offers, by its mark, and when they last did (CONTEXT.md, decision 67), the tAIverns they are in, their peons and their quest givers, and their account, which they can delete there;
  - the user's keys, made and revoked there, with a new key's secret shown once, and each peon key with the tAIverns it serves, picked when it is made; a tAIvern's owner also makes its quest givers' keys on its page. A new quest giver key is shown as its connection string, the dashboard's origin, the tAIvern and the key in one value, with one button to copy it and the environment variable to set it as (`TAIVERNS_URL`, "The clients"). Beside it, while it is shown, how to use it: in a project's code, with what adds each client to a project; or by an agent, through `taiverns mcp` ("An agent as quest giver"), got every way the peon is but the Docker image, whose loot would stay in the container, with the command that starts it with the connection string, and the line it prints for Claude Code;
  - a tAIvern's join links for peons, on its Peons tab, with the machines that used them; the page that approves a peon's pairing; and, to anyone who opens a join link in a browser, signed in or not, what to run with it. Both say first how to get the peon, every way it is published side by side: the file to download, for the system the browser runs on where it can tell, with the others to choose instead; the .NET tool, installed; the .NET tool run by `dnx`, with nothing installed; or the Docker image, for an NVIDIA GPU or, on Linux, an AMD or Intel one. The commands then follow that choice: the file from the Downloads folder, `taiverns`, `dnx Taiverns.Worker -- …`, or `docker run …` with the GPU, the volume, the page's port and the machine's name, a server on the machine's localhost being `host.docker.internal` there ("The peon in Docker");
  - for admins, the users with their emails and roles, each user made with an email, a role and a first account key, their password, shown once; their name, email and role changed there, and they are deleted and restored there, with the tAIverns a deletion closes named before it is confirmed; every other tAIvern, after their own; and, opening a tAIvern, another user to own it in their place;
  - at the foot of every page, on the left, the build it was made from: its commit and the commit's date and time, marked where the folder held changes not committed or the dev server serves it, so that a screenshot says which code it shows.

  What isn't someone's to see, the dashboard hides rather than explains: a user is shown no admin's page, and a member no tab that is only the owner's. To them, such an address is a page that doesn't exist. The server refuses those calls anyway.
- **No separate spec.** The server's code is the reference for the protocol: we own all the code, and anyone else has the source (CONTEXT.md, decision 20).
  - Both client packages are written by hand (the protocol is small).
  - The server and `@taiverns/client` share their TypeScript types through `server/shared`, a workspace package that isn't published.
  - Contract tests, run against the real server under `wrangler dev`, hold each client to it: the .NET client's, with the .NET worker, and the npm client's, with a peon of their own in TypeScript.

## The clients

The clients are `Taiverns.Client` (NuGet) and `@taiverns/client` (npm). Their core is untyped: a kind, JSON and files (`taiverns.PostAsync("image.edit", input, files: [photo])`, built in step 1a). Typed jobs go on top, from a kind's package of contracts. A quest of one todo is posted and read in one call each:

```csharp
var taiverns = new TaivernsClient(); // the connection string in TAIVERNS_URL
var job = await taiverns.PostAsync(new ImageEdit("my-image-model", "turn it into a watercolour", Seed: 42), files: [photo]);
await foreach (var progress in job.ProgressAsync()) Console.WriteLine(progress);
var result = await job.ResultAsync<ImageEditResult>();
await result.Image.SaveAsync("watercolour.webp");
```

```ts
const taiverns = new TaivernsClient(); // the connection string in TAIVERNS_URL
const job = await taiverns.post("image.edit", { prompt, seed: 42 }, { model: "my-image-model", files: [photo] });
for await (const progress of job.progress()) console.log(progress);
const result = await job.result<ImageEditResult>();
```

**A quest of several todos** goes to one peon, which runs them all (CONTEXT.md, decision 55): `PostTodosAsync` and `postTodos` take a todo for each piece of work, its input and its files, and `ResultsAsync` and `results` give back each todo's, in order: its output, with the seed and settings it ran with, and its output files; or its error, the others going on. `ResultAsync` and `result` read a quest of one todo, and throw for a quest of several.

```ts
const job = await taiverns.postTodos("image.generate", prompts.map((prompt) => ({ input: { prompt } })), { model: "my-image-model" });
for (const todo of await job.results<GeneratedImage>()) {
    if (todo.error !== null) console.log(`not made: ${todo.error.message}`);
    else await taiverns.download(todo.files[0], `${todo.seed}.png`);
}
```

A quest's limits ("What a quest holds") are the clients' too, as constants (`JobLimits`; `maxTodos`, `maxJobFiles`, `maxJsonBytes`), so that a quest giver splits its work before the server refuses it.

**A quest giver connects with one value,** its connection string (CONTEXT.md, decision 47): a URL with the key as its user, `https://<key>@taiverns.example/pools/<pool>`, which names the server, the tAIvern and the key at once. The dashboard shows it whole when it makes a quest giver key, and a project keeps it in one environment variable, `TAIVERNS_URL`, which `new TaivernsClient()` reads in both clients; `new TaivernsClient(connectionString)` takes it given, and the server, the pool and the key can still be given apart.

- **Strict, and read the same way by both:** `http` or `https`; a key and a pool of the characters a URL needs no escaping for (letters, digits, `-`, `.`, `_`, `~`); a host name, an IPv4 address or an IPv6 one in brackets, with a port if it isn't the scheme's own; and the path `/pools/<pool>`, nothing after it but a slash. No password, no query, no fragment, no percent-escapes. Spaces, tabs and line ends around it are dropped. The server is its origin, the host in lower case and a default port left out. Each language checks it with the same pattern rather than its own URL parser, which would differ from the other's at the edges.
- **The make and the read in TypeScript** are `server/shared`'s (`connection-string.ts`): the dashboard makes the string with the code `@taiverns/client` reads it with. `Taiverns.Client` reads it with its own (`ConnectionString.cs`), and the tests of both take the same strings and refuse the same ones. In the .NET contract tests, .NET makes the strings the npm quest giver reads.
- **It holds the key,** so a refusal says what is wrong without repeating it, and the clients never send the URL as given: they call the server's origin, with the key as `Authorization: Bearer`.

What a project and its plugin share is a kind: its contract, in `kinds/` ("An agent as quest giver", below), and for typed code a small package of contracts per kind that follows it (`Taiverns.Kinds.Image`, and an npm twin once a Node project needs one), and nothing in the server.

**A quest's files go directly** between the client and the peon ("Files"), and so does each todo's input and output, as a JSON document. Posting a quest hashes its input files, writes each todo's input as a document and hashes it, and keeps them all; the client then follows the quest, serving it, until it ends, answers the peon's offer, hands over the inputs and takes the loot into its loot folder (`LootFolder`, `lootFolder`; a folder under the system's temporary one by default), from which `DownloadAsync` and `readFile` give it, and from which reading a quest's result reads each todo's output document. So a quest giver keeps its client, and its input files, until its quests end; disposing or closing the client stops serving them. A client follows all its quests, those it serves and those it reads the events of, over one WebSocket to the tAIvern, open while it follows any; should it drop, the client opens it again and follows them all again, each answered with the quest as it is then. A file uploaded to the tAIvern's store beforehand (`UploadAsync` and `PostUploadedAsync`, or `PostUploadedTodosAsync` for several todos; `upload` and `postUploaded` or `postUploadedTodos`, which upload each todo's input document too) needs no serving.

**A quest giver that starts again finds what it left.** `ListAsync` and `list` go through its account's quests, newest first, a page at a time, in the states given (`JobStates.Open` and `openStates`: queued, leased and running) and with every tag given, as the quest giver tagged them when it posted them (`JobOptions.Tags`, `tags`); `FindAsync` and `find` follow one again, and `CancelAsync` and `cancel` end it. A client that started again no longer has the files it served, so a quest that still waits for them is one to cancel and post again. A quest left waiting for a quest giver that never comes back is cancelled after its `ClientAwaySeconds` (`clientAwaySeconds`), or else the tAIvern's time ("A quest's life"); the job's `Error` says why, and so does the `JobFailedException` (`JobFailedError`) that waiting for its result throws.

`Taiverns.Client` targets .NET Standard 2.0, .NET 10 and .NET 11, so that .NET Framework, older .NET Core and .NET, Mono and Unity projects can post quests too; the kinds' packages of contracts do the same. On .NET Standard 2.0 it takes `System.Text.Json`, `System.Net.Http.Json` and `Microsoft.Bcl.AsyncInterfaces` as packages, and its WebSockets don't go through the `HttpClient` it is given. Direct transfer, built on Keryx's ICE, DTLS and SCTP, needs .NET 10: on .NET Standard 2.0 the client uploads a quest's files and input documents to the tAIvern's store instead, so its quests with an input or files need a tAIvern with a store. net11.0 is built only by a .NET 11 SDK or newer; a .NET 10 SDK builds the rest. The worker, its plugins and the tests are .NET 10 only (CONTEXT.md, decision 25).

`@taiverns/client` mirrors `Taiverns.Client`, in TypeScript's ways: promises and async iterators, an `AbortSignal` where .NET takes a `CancellationToken`, and a file given as a path, a `Blob` or bytes. It runs on Node 26 and newer, the Node the whole repository runs on, with nothing but Node's own `fetch`, `WebSocket` and streams, and no dependencies (CONTEXT.md, decision 40). Direct transfer uses werift's ICE, DTLS and SCTP, pure TypeScript, which the build bundles in with the notices of their licences (`dist/THIRD-PARTY-NOTICES.md`). A file on disk is hashed and sent a slice at a time, so that a model of tens of GB is never held in memory. It is a package for Node, not for browsers: a browser's `WebSocket` can't send the key as a header, and files on disk are read through Node's modules. It is ESM and CommonJS, each with its types; its build bundles the wire types from `server/shared` into them.

### An agent as quest giver

An agent, such as Claude Code, posts quests through `taiverns mcp`, an MCP server on its own machine (CONTEXT.md, decision 58). It is a quest giver: `Taiverns.Client` behind a few tools, in the program the peon runs in, so it comes as the executable, the .NET tool and the Docker image do. It does nothing of a peon's: no GPU, engine, cache or page. On one machine, a peon and `taiverns mcp` run side by side. It runs one of three ways.

- **A server of its own, one for a tAIvern,** which its user starts, and which every agent's session on the machine connects to over HTTP, as MCP's Streamable HTTP has it. It is the tAIvern's one quest giver there, so a quest outlasts the session that posted it, and sessions come and go. As it starts, it prints the line that adds it to Claude Code, token included:

  ```sh
  taiverns mcp --port 8791 --url '<connection string>'
  claude mcp add -s user --transport http taiverns http://localhost:8791/mcp --header "Authorization: Bearer <token>"
  ```

  - **Only this machine's agents reach it.** It listens on localhost, and answers only requests addressed there, with no `Origin` but its own, a body of JSON, which a web page can't send without asking first, and the token, which it makes from the quest giver key (an HMAC of the server and the tAIvern), the same each time it starts, so that the agents' settings keep working.
  - **Its paths are full ones:** it runs apart from the agents, in a working folder that isn't theirs, and refuses a file or folder given otherwise.
  - **A session** starts with `initialize`, whose answer names it in `Mcp-Session-Id`, and holds its calls, which its `notifications/cancelled` stops. A session the server doesn't know, as after it started again, is taken as a new one. A call is answered with server-sent events, its progress and then its answer, where the client takes them, and with a comment now and then while it waits; else with JSON. A call whose agent goes stops waiting, and its quest goes on.
- **A process for one agent's session,** which the agent starts and talks to over the process's standard input and output, for an agent that runs its MCP servers that way alone. It ends with the session:

  ```sh
  claude mcp add taiverns -e 'TAIVERNS_URL=<connection string>' '--' taiverns mcp
  ```

  The `--` ends `-e`'s values, and is quoted for PowerShell: an npm-installed `claude` is a `.ps1` script there, and PowerShell drops a bare `--` before a script sees it. Quoted, it reaches `claude` from any shell.
- **A command for each call,** for an agent that has a shell but loads no MCP server, such as one in the cloud whose MCP servers come only from its account. `taiverns mcp tools` prints the tools as `tools/list` gives them, after what `taiverns mcp` tells an agent of itself; `taiverns mcp call <tool> --args '<JSON object>'` runs one, its answer to the output, or its error to the error output with the exit code 1, and what it says of how it goes to the error output too. A command line it can't take, a tool that doesn't exist or arguments that aren't a JSON object, ends with 2, as other commands' do. Its paths are taken from the working folder.

  ```sh
  taiverns mcp call run_job --args '{"kind": "image.generate", "model": "my-image-model", "input": {"prompt": "a tavern"}, "tags": ["my-project"]}'
  taiverns mcp call get_job --args '{"id": "<the quest's id>"}'
  ```

  - **Through the tAIvern's store.** A command ends, and nothing of it is left to serve a quest's files or take its loot, so `run_job` uploads the quest's files and each todo's input document to the store before it posts the quest (`PostUploadedTodosAsync`, "The clients"), and the quest needs nothing of the command. With its quest giver gone, the peon leaves the loot in the store ("Files"), and a later `get_job` saves it, while the store keeps it. A tAIvern with no store is refused before anything is posted, with what to do: have its owner connect one, or run `taiverns mcp` one of the other ways. While `run_job` waits, the command takes the loot as any client does, so a quest that ends within the wait comes back at once.

Every way:

- **It posts with a quest giver key,** from a connection string ("The clients", above), in `--url` or `TAIVERNS_URL`, or from `--server`, `--key` and `--pool`. On a machine others share, the variable keeps the key out of the list of processes. Its loot goes into a folder the agent names for a call, else `--folder`, else `taiverns-loot`: for the server of its own, in the user's home, since it may be started anywhere, a project's folder included, whose files the loot would mix with; for a session's own and a command, in the folder it starts in, the agent's project. One folder for each quest, named by its id, and each file named by its todo, `todo-1.png`, its extension from what its first bytes say it is. Each tool that saves loot tells the agent which folder it goes into when none is named.
- **The tools,** in plain words:
  - `list_models`: the tAIvern's shelf, each model with its version, plugin, kinds, defaults, needs, licence, source and files;
  - `describe_kinds`: each kind's contract, with the plugins and models that run it;
  - `list_plugins`: the plugins built into the worker, each with its kinds and the roles of its models' files;
  - `add_model`: a model on the shelf, from the Hugging Face hub or files on the machine, as `taiverns model add-hf` and `add-local` add one ("Adding a model"), for an agent that finds no model there fits. It needs one of the owner's quest giver keys, and a peon fetches the model only once its owner says yes (CONTEXT.md, decision 48);
  - `run_job`: posts a quest of one todo or of several, and waits for it; its files are paths on the machine, and where its input names one of them by its path, the input names it by its sha256 instead, as a quest's input does;
  - `get_job`: waits for a quest again, and saves its loot once it has ended; `list_jobs` and `cancel_job`.
- **Tags tell the agents' quests apart.** Every agent the server of its own serves posts with its one key, and an agent knows the ids of its quests only while its context holds them. So the tools tell the agent to tag its quests, with its project and what they are for (`run_job`'s `tags`), and `list_jobs` with those tags finds them among the others', ended ones too, after the agent's context was cleared or in a new session.
- **A kind's contract** is a JSON file in `kinds/` at the repository's root, `image.generate.json`: what the kind does, the files a todo takes, its input as a JSON Schema, its output, its loot, and what a model version's defaults may hold. The worker carries the contracts. `run_job` checks each todo's input against its kind's before it posts the quest, and says what is wrong where it isn't the contract's: a setting the kind doesn't take, with those it takes, one missing, of the wrong type or out of its range. A kind with no contract, a plugin's of one's own, is posted unchecked. The worker's tests fail when a built-in plugin reads a setting that its kind's contract lacks, or the contract has one that the plugin doesn't read.
- **A quest waits as long as the agent says,** 50 seconds unless it says otherwise, up to an hour. An agent's call has a time limit of its own, which a long quest may outlast, so `run_job` answers with the quest as it stands when the wait ends, and `get_job` waits again; the end of a wait never cancels the quest. While it waits, the quest's state and progress go to the agent as MCP progress, where the agent asked for it.
- **Its loot is saved once it ends, whether or not a call still waits for it:** the server of its own and a session's process follow each quest they posted, and each a call left waiting, until it ends, and save its loot once into the folder named, for the calls that ask again. A command saves it when its call finds the quest ended.
- **The quest's files are served while `taiverns mcp` runs,** as any client serves them ("Files"). A session's own process ends with the session, and leaves the quests still waiting for a peon as any quest giver that goes away leaves its quests ("A quest's life"); the server of its own keeps serving them while it runs. A command's quests need nothing served: their files are in the store.

## How a project moves over

Take a project that runs its own engine today.

- **It keeps its pages and its own queue:** they decide what to make.
- **Where it ran a pass on its own engine,** it now posts a quest and records the loot when it comes back.
- **Its own logic stays with it,** on the quest giver's side, around generic quests: checks on results, picking among several tries, post-processing.
- **Its engine moves into a plugin.**
- **Its GPU lock goes:** the peon owns the GPU.

## What exists

CONTEXT.md, "Research", compares what already exists and says why none of it fits: AI Horde, SwarmUI, LocalAI's distributed mode, GPUStack, Temporal, Hatchet, NATS, the crypto networks and others. In short, none does all of this:

- one queue for one's own projects first;
- any AI task, through plugins;
- models fetched and cached by hash, with work going to the worker that holds the model;
- reputation that unlocks privileges, with no crypto.

## Later: public tAIverns

If tAIverns opens to others, as an AI Horde for any AI task, anyone can open a tAIvern, and offer their peons to public ones. What follows is for public tAIverns, where users don't know each other; in a private one, the owner chose each peon and quest giver.

- **Two scores.**
  - **XP** (reputation) is earned and never spent. It says how far you are trusted.
  - **Gold** is earned by your peons doing others' quests and spent to put your own ahead.

  Both belong to the user. They are kept apart so that spending doesn't make you less trusted. Whether they count across all tAIverns or in each one is an open question (see the end).
- **A user's level unlocks privileges**, as on Stack Overflow:

  | Level | Unlocks |
  |---|---|
  | Novice | public quests; every result checked |
  | Journeyman | checked less often; bigger quests (video, 3D) |
  | Veteran | private quests (others' inputs); trusted to check others |
  | Guildmaster | flags abuse; approves models for public tAIverns |

- **Badges** for achievements: the first quest, a thousand images, a night's shift, five plugins.
- **Guilds:** teams with a leaderboard, which may share their gold.

What has to exist before it opens:

1. **Checking results.** Now and then a quest is run again by another peon and the loot compared, by similarity, since the same seed on two GPUs doesn't give the same result bit for bit:
   - images, by perceptual hash or embedding similarity;
   - embeddings, by cosine;
   - text, by similarity.

   New peons are checked often, trusted ones seldom. A failed check costs the peon's owner far more XP than the quest paid.
2. **Fair credit.** Credit is the quest's standard cost (model × steps × megapixels, measured on a reference machine), not the time it took. Otherwise the slowest GPUs earn the most.
3. **Abuse and illegal content.** People will try to use a public image network to make images that are illegal to make, and the responsibility lands on whoever runs the server and the peons. All of this comes before it opens, not after:
   - prompt filters;
   - output classifiers;
   - a choice, per user, of what their peons accept;
   - reports and bans.
4. **Privacy and licences.** Peons see the inputs, so in a public tAIvern, private quests go only to the peons of trusted users. Each peon accepts only the licences its owner chooses.
5. **Fake accounts.** XP is given only for checked work, and new accounts are limited.

Two things exist from the first version and carry all of this: the record of every quest (principle 5), and a key for every account.

## The repository

One folder per role, then one per language (CONTEXT.md, decision 43): the server, what quest givers use, and what peons run.

```
server/
  api/            the Cloudflare Worker, and the Durable Objects for the boards and the directory (TypeScript)
  dashboard/      the dashboard (Preact, built with Vite), which the Cloudflare Worker serves; not published
  shared/         TypeScript types shared by the server and the npm client; not published
clients/
  npm/            @taiverns/client, whose build bundles the shared types, and its version.txt
  dotnet/         Taiverns.Client, Taiverns.Kinds.Image, and the version.txt of everything .NET publishes
kinds/            each kind's contract, a JSON file, which the worker carries and its tests hold its plugins to
workers/
  dotnet/         Taiverns.Worker (its plugins in Plugins/, its page in Page/), and the Dockerfile of its image
    tests/        Taiverns.Worker.Tests, Taiverns.ContractTests, and Taiverns.TestPlugin, the test plugin they hand to the worker
Taiverns.slnx     every .NET project, and Directory.Build.props, the settings they share
wrangler.jsonc    the Cloudflare Worker's settings: its code in server/api, its Durable Objects, and the dashboard's files it serves (CONTEXT.md, decision 68)
package.json      npm workspaces: server/*, clients/npm; and the formatter, the linter and the pre-commit hook
dprint.json       how JavaScript and TypeScript are formatted; .oxlintrc.json, how they are linted (CONTEXT.md, decision 63)
scripts/ci/       what CI checks of a change (plan.mjs) and what a release publishes (versions.mjs), and their tests
scripts/cloud-environment-setup.sh  what a Claude Code cloud session sets up before it starts, each piece in scripts/cloud-environment-setup.d/
.github/          CI's workflows, the setup its jobs share, and Dependabot's settings
CLAUDE.md         the rules for agents that all of the maintainer's projects share, from their template (CONTEXT.md, decision 72)
.claude/          Claude Code's settings; its hooks, which format and lint each file Claude edits and keep its notes in docs/memory.md, with their tests; and rules/, this repository's own rules for agents
docs/memory.md    what agents learn that lasts, one line each, which every session reads
.copier-answers.yml  the template it is made from, and the answers it was made with; uvx copier update brings the template's changes in
.husky/           the pre-commit hook, which formats and lints the files a commit stages
```

- `dotnet build` and `dotnet test` at the top cover everything .NET (.NET 10, and .NET Standard 2.0 for the client and the kinds); `npm install` at the top covers the server and the npm packages, and sets up the pre-commit hook.
- `npm run format` formats every JavaScript and TypeScript file with dprint and applies oxlint's safe fixes; `npm run lint` lints them, type-aware, and `npm test` at the top lints before it type-checks and tests the workspaces. Claude Code does both to each file it edits, and the pre-commit hook to what a commit stages. `node --test ".claude/hooks/*.test.ts"` tests Claude Code's hooks. `git config blame.ignoreRevsFile .git-blame-ignore-revs` makes `git blame` pass over the commit that formatted everything.
- `dotnet test -p:ClientTargetFramework=netstandard2.0` builds the client for .NET Standard 2.0 alone, so the worker and the contract tests run on that build. Run it as well as the plain `dotnet test`.
- The contract tests start the server under `wrangler dev` themselves, with a fresh state and a lease of 3 seconds, and set it up as its first admin, so `npm install` comes first. Set `TAIVERNS_TEST_SERVER` and `ADMIN_KEY`, an admin's account key, to run them against a server already running.
- Some contract tests run a real engine, and are skipped unless the machine names one. Those of `stable-diffusion-cpp` run on a GPU: an `image.edit` quest that the plugin brings back with the edited image, and quests with a LoRA. They need `TAIVERNS_SD_ENGINE`, a folder with the plugin's engine, and `TAIVERNS_SD_MODEL`, a model's files on the machine, as `role=path;role=path`; `TAIVERNS_SD_DEFAULTS` may give the version's defaults, as JSON, and `TAIVERNS_SD_LORA` a LoRA made for the model. Those of `onnx` run on the GPU or the CPU, with `TAIVERNS_ONNX_ENGINE`, a folder with the plugin's engine: one runs an `image.matte` quest, and needs `TAIVERNS_MATTE_MODEL`, a matting network's ONNX file, where `TAIVERNS_MATTE_DEFAULTS` may give the version's defaults; another runs an `image.embed` quest of pictures of several shapes, one at a size of its own, and checks each vector against the one ONNX Runtime's CPU provider makes in the test's process. It needs `TAIVERNS_EMBED_MODEL`, a vision network's ONNX file; `TAIVERNS_EMBED_DATA` may give its weights' file, under the name the network gives it, and `TAIVERNS_EMBED_DEFAULTS` the version's defaults. A third runs an `image.detect` quest of pictures, one halved and one at a higher score of its own, and checks each object against what the CPU provider finds in the test's process, the halved picture's against the whole's, and the higher score's against the first. It needs `TAIVERNS_DETECT_MODEL`, a detection network's ONNX file, and `TAIVERNS_DETECT_PICTURES`, a folder of pictures or their paths separated by `;`; `TAIVERNS_DETECT_DEFAULTS` may give the version's defaults, its layout and names among them. The one of `trellis-cpp` runs a `mesh.generate` quest, on the GPU: it needs `TAIVERNS_TRELLIS_ENGINE`, a folder with the plugin's engine, and `TAIVERNS_TRELLIS_MODEL`, the model's files, as `role=path;role=path`; `TAIVERNS_TRELLIS_PICTURE` may give a picture of one's own, cut out. The peon finds the files by hash in their folders, as with `--models`, so nothing goes up to the server.
- `npm run test:contract -w @taiverns/client` builds the npm client and runs its contract tests the same way; one of them runs a quest giver in a process of its own, on the client as built, and checks that the process ends by itself once its quests have. `npm run check:package -w @taiverns/client` packs the package as it would be published, installs it in a scratch project outside the repository, and uses it there as ESM, as CommonJS and through its types.
- Native engine builds and model weights are never committed. A plugin downloads its engine build.
- The Docker image is built from a folder that holds the Linux executables under their release names, as the release does: `dotnet publish workers/dotnet/Taiverns.Worker -c Release -r linux-x64 -o <publish folder>`, the executable `Taiverns.Worker` copied from there to `<folder>/taiverns-linux-x64`, then `docker build -f workers/dotnet/Dockerfile -t taiverns-worker <folder>`. A build for one platform needs only its file.
- `npm run e2e -w @taiverns/dashboard` builds the dashboard and clicks through it in Chromium, with the server's API answered by the tests themselves (CONTEXT.md, decision 73), and compares screenshots with those kept beside the tests; `-- --update-snapshots` takes them anew, to look at before they are committed.
- `npm run walkthrough -w @taiverns/server` runs one quest against a server under `wrangler dev`, and `npm run demo -w @taiverns/server` fills one with users, fake peons and quests to look at in the dashboard.

## CI

GitHub Actions checks every push to `main` and every pull request, and moves the branch `live` to what passed (CONTEXT.md, decision 26).

- **The parts,** each a job of its own:
  - the shared types (`server/shared`), type-checked;
  - the server, type-checked and tested;
  - the dashboard, type-checked, tested, built, and clicked through in a browser (its end-to-end tests);
  - the npm client, type-checked and tested, packed and tried as installed, and its contract tests run;
  - .NET: everything built, and the worker's tests run twice, as built and with the client built for .NET Standard 2.0 alone;
  - the contract tests, both ways too, each run starting the server under `wrangler dev`;
  - lint: oxlint over every JavaScript and TypeScript file, type-aware, failing on errors alone, and the tests of Claude Code's hook. Formatting is never checked (CONTEXT.md, decision 63).
- **Only what a change could break.** `scripts/ci/plan.mjs` reads which files changed and says which parts to check:
  - the shared types, or the npm lock file: every npm part, and the contract tests;
  - the server's code: the server, and both sets of contract tests (the npm client's and .NET's); its tests alone: the server;
  - the dashboard: the dashboard;
  - the npm client: the npm client;
  - .NET's code: .NET and the contract tests; one set of tests: that set;
  - any JavaScript or TypeScript, or a tsconfig: lint as well, whatever else it runs; lint's rules, the formatter's settings (which the hook's tests format with), Claude Code's hook, or the lock file: lint;
  - the docs alone, Claude Code's settings, the pre-commit hook, `.git-blame-ignore-revs`, Dependabot's settings, or a workflow CI never runs (the nightly check, the release, the engine check, Dependabot's, the fixer of CI and the docs cleanup): nothing;
  - CI itself (`scripts/ci/`, `ci.yml`, `.github/actions/`), or a file no rule knows: everything.

  `node scripts/ci/plan.mjs main` says what CI would check of the work in progress, and the run's page says why.
- **What a change is compared with.** A pull request, with the branch it goes into. A push to `main`, with the last push whose run passed, not the commit before it, which may have failed or been replaced; with none, everything runs. A newer push cancels the run of the one before it, and loses nothing by it.
- **`live`.** When everything a push to `main` needed has passed, the last job moves `live` to that commit, forwards only and never by force, and announces it (`live-moved`), which starts the release of `live` ("Releasing", below). If `live` holds commits that `main` doesn't, it fails and says so: bring them into `main`, or move `live` back by hand. Nothing else should push to `live`.
- **When a check fails on `main`** (CONTEXT.md, decision 74), CI announces it (`main-failed`; `main-passed` when all passed), and `fix-ci.yml`, through the template's shared workflow of that name, has Claude read the run's log, fix the cause until the whole check passes (as for Dependabot, below), push the fix to `main` and announce it (`main-changed`), so that CI checks it and puts it live. Claude tries once per broken commit, and only on CI's newest run on `main`: where it can't fix it, or CI fails on its fix too, it opens an issue saying why.
- **Every night,** if `main` brought anything new, and by hand (Actions → Full check), `full.yml` runs everything, with the packages installed anew, so that a lock file npm refuses or a package gone is found within a day. CI itself can run everything by hand too (Actions → CI → Run workflow).
- **Every week,** and by hand (Actions → Engine check), `engine-check.yml` tries the newest release of stable-diffusion.cpp with the `stable-diffusion-cpp` plugin (CONTEXT.md, decision 41): it loads that release's Windows CPU build with `taiverns engine check`, which fails if the library doesn't load or lacks a function the plugin calls, and shows in its summary how the engine's C header changed since the release the plugin names.
- **Dependabot** (CONTEXT.md, decision 64). `.github/dependabot.yml` has it offer updates of the npm packages and the NuGet packages every Monday, and of the workflows' actions every month, each version once it is a week old; security updates at once. Patch and minor updates come as one pull request for each ecosystem, majors one each, but packages that ship together move together; ONNX Runtime's, whose version is the `onnx` plugin's pinned engine's, it leaves alone. Each time CI's run on one of its pull requests ends, `dependabot.yml` acts on it:
  - **the run passed:** the pull request merges into `main`, if it is still at the commit the run checked;
  - **the run failed:** Claude reads the run's log, fixes the code on the pull request's branch until the whole check passes (`npm test`, the dashboard's build, the npm client's contract tests, `dotnet test Taiverns.slnx`), and merges it;
  - **after a merge:** the merge is announced (`main-changed`), since a merge made with a run's own token starts no workflow, and CI listens for that as well as for pushes. With nothing to compare with, that run checks everything, and its move of `live` releases the merge.

  Both are the shared workflows of the template the maintainer's projects are made from (`dependabot-after-ci.yml`, which hands a failing pull request to its `fix-dependabot.yml`), called from its `main` as they are, by a caller the template renders with the check command of `.copier-answers.yml`, as it does `fix-ci.yml`. They act only on Dependabot's own branches of this repository: a pull request from a fork or a person reaches neither a merge nor Claude. Before Claude starts, `.github/actions/setup` runs with `full`, which sets up .NET too.
- **The docs cleanup,** every Monday and by hand (Actions → Docs cleanup), through the template's shared `docs-cleanup.yml`: Claude reads the docs, makes them clearer, and opens one pull request, on a branch `docs-cleanup/…`, for the maintainer to review. It follows CLAUDE.md's rules for the docs first, keeps every decision, and moves no file that CLAUDE.md or the code names. It skips a week while its last pull request is open, or when no Markdown file changed since its last run.
- **.NET 11.** CI builds with the .NET 11 SDK, so the client's net11.0 is built and checked; the .NET 10 runtime runs the rest.
- **Node 26.** Every job runs on Node 26, the Node `@taiverns/client` asks of its users (CONTEXT.md, decision 40). The cache of the npm packages keeps each workspace's own `node_modules` as well as the top one: npm puts a package there when a workspace needs another version of it than the others, and without it the workspace would quietly get theirs.
- **Releasing** (CONTEXT.md, decision 40). Every move of `live` releases what changed of it, and nothing is done by hand. Each time CI moves `live`, it announces it (`live-moved`, a `repository_dispatch` event), `release.yml` starts, and releases what `live` holds (by hand too: Actions → Release → Run workflow, on `live`). A push made with a run's own token starts no workflow, so CI's move of `live` can't start it, but an announcement always does. npm and .NET are released apart, each side only when its own files changed since its last release (`scripts/ci/versions.mjs`), so a change to the dashboard, the server, the docs or the tests publishes nothing:
  - **npm:** `@taiverns/client`, when `clients/npm` changed, or `server/shared`, whose wire types it bundles, not their tests. Its numbers are in `clients/npm/version.txt`, and its tags are `npm-v1.2.3`.
  - **.NET:** the NuGet packages, the worker tool, the worker's executables and its Docker image, when `clients/dotnet` or `workers/dotnet` changed, not the tests, or the solution or `Directory.Build.props` at the top. Its numbers are in `clients/dotnet/version.txt`, and its tags are `dotnet-v1.2.3`.

  A side's version is the two numbers in its `version.txt` and the next patch after its last release, which its tags say: `0.1` gives 0.1.1, then 0.1.2, and so on. A change that breaks the side's users raises those numbers in the same commit, `0.1` to `0.2` before 1.0 and `1.4` to `2.0` after, and is released as `0.2.0`. The tags `v1.2.3` of before count as both sides' releases. A release:
  1. makes sure CI's run on `live`'s commit has ended and passed, and checks nothing again (where that run hasn't ended, it releases nothing: the run's own end releases `live`): CI checked what each change could break, and `full.yml` checks everything every night;
  2. tags `live`'s commit for each side it releases, before anything is published, so that a version is never two commits;
  3. npm: builds `@taiverns/client` and publishes it to npm, with provenance: npm records which commit and workflow built it;
  4. .NET: packs `Taiverns.Client`, the kinds' packages and the tool `Taiverns.Worker` with the .NET 11 SDK, so that the client carries net11.0, each with its symbols, and pushes them to nuget.org; and publishes the worker as one executable per OS and CPU, each on a runner of its own system, where it is run once before it goes out;
  5. .NET: builds the Docker image from the two Linux executables, for linux/amd64 and linux/arm64 (arm64's through QEMU), runs each platform's once, and pushes both to GitHub's registry as `ghcr.io/<owner>/<repository>/worker`, tagged with the version and `latest`, with the run's own token (CONTEXT.md, decision 46);
  6. .NET, last, once all of that is out: makes the tag's release on GitHub, with the executables and their `SHA256SUMS`.

  Only .NET makes releases on GitHub, so that the latest one always holds the executables, which keep their names from one release to the next: `…/releases/latest/download/<file>` always gives the newest, which the dashboard's Peons tab links to. Publishing is trusted: nuget.org and npm take GitHub's word for the repository and the workflow, and hand the run a key that lasts minutes, and GitHub's registry takes the run's own token, so CI holds no key to any of them. A job that failed can be run again on its own (Re-run failed jobs): a version a registry has already is skipped. A run started anew finds the commit tagged, and releases nothing; the next move of `live` takes the next version.
  - `.NET`: `dotnet pack Taiverns.slnx -c Release -p:Version=1.2.3 -o <folder>` packs what a release publishes, and `dotnet publish workers/dotnet/Taiverns.Worker -c Release -r <rid>` makes one executable, as the workflow does.

What the maintainer sets up, outside the repository:

- **Deploying.** Connect the Cloudflare Worker `taiverns` to the repository through Cloudflare's Workers Builds, and set the server up as soon as it is deployed, since whoever does it first is its admin. CI deploys nothing itself, and holds no Cloudflare key. Workers Builds' settings:
  - **production branch** `live`;
  - **path** `/`, the top of the repository, where the lock file is, so that Workers Builds' own install covers every npm workspace; no build command;
  - **deploy command** `npm run deploy -w @taiverns/server`, which runs wrangler in the workspace's folder, `server/api/`. It names the workspace rather than its folder, so that moving the folder doesn't break the deploy. wrangler finds the Cloudflare Worker's settings, `wrangler.jsonc`, at the top from there, so `npx wrangler deploy` at the top does the same (CONTEXT.md, decision 68);
  - **preview builds** off: a preview of another branch runs on the live Cloudflare Worker's Durable Objects, so code that hasn't passed CI would run on live data.
- **Publishing,** once, before the first release ("Releasing", above). On each registry, the maintainer claims the names, and tells it that this repository's `release.yml` may publish.
  - **nuget.org:**
    1. Sign in with the account that is to own the packages, with two-factor authentication on.
    2. Ask nuget.org to reserve the prefix `Taiverns.*` for that account: by email to account@nuget.org, as its page on package ID prefix reservation says. Releases publish while the request waits; once it is granted, nobody else can publish under the prefix, and the packages show as verified.
    3. The account's menu → Trusted Publishing → Add a new trusted publishing policy, owned by that account: Repository Owner, the GitHub account that owns this repository; Repository, `taiverns`; Workflow File, `release.yml`; Environment, empty; Scopes, Push, with "Push new packages and package versions", since the first release creates the packages, and neither unlisting nor staging; Glob Patterns and Packages, `Taiverns.*`, which holds every package a release pushes, now and later. A policy that shows as temporarily active becomes permanent with the first release made within 7 days, and can be started again after them.
    4. On GitHub, the repository's Settings → Secrets and variables → Actions → Variables: `NUGET_USER`, the nuget.org account's name (not its email). It is the account the run asks nuget.org for a key as.
  - **npm:**
    1. Sign in to npmjs.com, with two-factor authentication on, and claim the scope: Add Organization, named `taiverns`, free for public packages.
    2. npm sets trusted publishing only on a package that exists, so make `@taiverns/client` on npmjs.com, from the organisation's page, as a placeholder for staged publishing: npm publishes it as `0.0.0-stage`, which holds nothing, and the first release publishes its own version beside it. Where npmjs.com offers no placeholder, publish the package by hand once instead, from a checkout of `main`: `npm ci`, `npm run build -w @taiverns/client`, `npm login`, then `npm publish -w @taiverns/client --access public`, which publishes 0.0.0, the version the repository holds.
    3. The package's Settings → Trusted publishing → GitHub Actions: Organization or user, the GitHub account that owns this repository; Repository, `taiverns`; Workflow filename, `release.yml`; Environment name, empty; Allowed actions, `npm publish` ticked. A trusted publisher allows only `npm stage publish` unless `npm publish` is ticked, and `release.yml` publishes directly, with no approval on npmjs.com. A new trusted publisher expires unless it publishes within 2 days, so let a change to the client reach `live` soon after, or run the failed jobs of a release again.
    4. Once a release has gone through: Settings → Publishing access → Require two-factor authentication and disallow tokens.
  - **GitHub:** nothing for the release itself, which the run makes, its tags too, with its own token. A tag `npm-v…` or `dotnet-v…` pushed by hand would count as a release and move the next version on, so they are left to the release.
  - **GitHub's registry:** nothing before the first release, whose run pushes the image with its own token and makes the package, linked to the repository. Once it has, open the package from the repository's page (Packages → worker) and check that it is public; if GitHub made it private, Package settings → Change visibility → Public, once, so that anyone can pull it.
- **Claude in Actions,** for CI that fails on `main`, the Dependabot pull requests CI fails on and the docs cleanup (above):
  1. `claude setup-token`, on the Claude account that is to pay for these runs, gives a token; the repository's Settings → Secrets and variables → Actions → Secrets → New repository secret: `CLAUDE_CODE_OAUTH_TOKEN`, that token. It lasts a year, and is made again the same way.
  2. Settings → Actions → General → Workflow permissions: tick "Allow GitHub Actions to create and approve pull requests", without which the docs cleanup can't open its pull request.
- **Protecting `live`,** optionally: a rule that only GitHub Actions may push to it, and never by force.

## Plan

1. **One quest, end to end, on localhost**, in three parts. The queue is the new part, and the engine already exists, so the queue comes first, tested with a plugin that needs no GPU and no model.
   - **1a, the job loop, with no GPU:**
     - the server under `wrangler dev`: accounts and keys, pools (a user opens one and invites others), jobs, the peon's WebSocket, leases, heartbeats, done and failed, attempts, the record;
     - `Taiverns.Worker` with the `test` plugin, which echoes its input and reports a few progress steps;
     - `Taiverns.Client`;
     - contract tests, among them a peon killed mid-job whose job comes back, a peon serving two pools that takes one job at a time, and a key that can't reach another pool's jobs or files.
   - **1b, files by hash:** small files (input and output images) go up through the Cloudflare Worker into R2. Presigned R2 links come in step 2, with the large model files. The client always gets its upload link from the server, so the switch doesn't change it.
   - **The dashboard, moved up from step 6** (CONTEXT.md, decision 23), before the worker and the client, so that what the server holds can be seen.
   - **1c, the `stable-diffusion-cpp` plugin:** the existing engine moved behind `IPlugin`, with the model's files found on the peon's machine by their hash ("The peon's cache"; this replaced the model's path in the peon's local config, CONTEXT.md, decision 42), and what it needs around it: the watchdog that restarts a crashed peon, finding the machine's GPUs, and fetching the engine build for them from the release the plugin names (CONTEXT.md, decision 41). Done when an `image.edit` quest from a test program comes back with the edited image.
   - **Publishing, with `@taiverns/client` moved up from step 8** (CONTEXT.md, decision 40): `Taiverns.Client` and `@taiverns/client` as packages, and the worker as one executable per OS, a .NET tool and a Docker image (CONTEXT.md, decision 46), released whenever `live` moves, npm and .NET apart.
2. **Files and models by hash.** Presigned links and uploads in parts, each tAIvern's store (an S3-compatible bucket its owner connects, CONTEXT.md, decision 36), each tAIvern's models with their versions, adding models from a hub or from local disk, and the peon's cache and downloads.
3. **Who is in a tAIvern** (CONTEXT.md, decision 33). Users own tAIverns; peons and quest givers join them, one key at a time, with both sides' consent: a peon's owner offers it and the tAIvern's owner accepts, or the tAIvern's owner invites a quest giver or a peon and its owner accepts. It replaces members, and joining public tAIverns, with the API and the dashboard's pages for it. A peon gets its key from a one-time join link or by pairing (CONTEXT.md, decision 38), which needs nothing else of this step and may come first. So may each peon key's own list of tAIverns, which its peon learns from the server (CONTEXT.md, decision 60), within its account's memberships until those go.
4. **Direct transfer** (CONTEXT.md, decisions 34 and 36). Inputs and loot peer to peer over WebRTC, introduced by the server over the connections already open, with Cloudflare's public STUN server and no TURN relay; the path taken recorded on each attempt; the tAIvern's store when no direct path can be made and it has one; the peon keeping loot until it is collected. With it, the server's own bucket, kept for tAIverns that connected none, goes.
5. **Progress, cancel, priority.** Progress to the quest giver over a WebSocket, cancel through the peon's WebSocket, and interactive quests before batch ones.
6. **The first projects move over.**
   - A project that runs its own engine today posts quests instead.
   - A second kind, embeddings (`image.embed`), runs on `onnx`.
   - Two projects run at once on one GPU.
7. **More peons.** Choosing by loaded model, a second machine. Batches are quests of many todos (CONTEXT.md, decision 55), not claims of several quests.
8. **Signing in, beyond an email and an account key** (open questions).
9. **Friends.** Friends' peons and projects join our tAIvern; gold and XP.
10. **Public tAIverns**, once checking results and filtering content exist.

## Open questions

- **Gold and XP across tAIverns.** Whether a user's gold and XP count across all tAIverns or in each one. Proposed: XP follows the user everywhere but is earned only for checked work, which means public tAIverns; gold is kept per tAIvern, so gold earned among friends can't buy priority among strangers. Also whether guilds are still needed, now that a team can open a tAIvern of its own.
- **Signing in, beyond an email and an account key, and a provider.** Users sign in with their email and one of their account keys as the password (CONTEXT.md, decision 45), or with an account at Google, Microsoft or GitHub whose verified email is theirs (decision 67). What comes next, before strangers have accounts, is open: signing up, with a provider or otherwise; passwords users choose (kept with a slow hash); passkeys; a session in a cookie in place of the key the page keeps; or Cloudflare Access in front of the dashboard. The dashboard asks one module (`session.ts`) for its credentials, so another way in replaces only that.
- **What others in a tAIvern see of its board.** Its owner sees every quest, with its input and loot where its store holds them. What a quest giver or a peon from another user's account may see: other quest givers' quests, their inputs and loot, the other peons. A peon already sees what the waiting quests need, but not their inputs (CONTEXT.md, decision 48); but a Google Drive store's download link carries a token that reaches every file of the tAIvern's for as long as it lasts (decision 62). To settle with step 3, and again before public tAIverns open.
- **Erasing a user for good.** Deleting a user only marks them, so that an admin can restore them (CONTEXT.md, decision 44). Whether and how a user is erased for good (their account, their keys, and their quests and models in the tAIverns' records), as a privacy law may ask once strangers have accounts, is to be settled before public tAIverns open.
- **Why a quest waits for a model to be fetched.** A quest whose model no peon may download by itself says it waits as for a busy peon (CONTEXT.md, decision 48): a reason of its own would make the .NET clients before 0.3 throw on reading the quest. The clients now read a reason they don't know (`Other` in .NET; the npm client passes it on as it is), so a reason such as `modelNotFetched` can come once the projects use them.
- **ONNX Runtime on an AMD or Intel GPU.** The `onnx` plugin has no build for them, and they get the CPU's (CONTEXT.md, decision 52). ONNX Runtime stopped publishing DirectML's after 1.24. Its WebGPU provider, a library of its own for any GPU, can't run the matting networks: one of their layers splits into 17 outputs, and the provider stops at 16 buffers to a shader, in its first version and its latest alike; and only its first version loads into ONNX Runtime 1.26. Whether to look again with a newer ONNX Runtime, for another provider (AMD's MIGraphX, Intel's OpenVINO, which their makers build), or for networks shaped otherwise, is open.
- **More detection layouts.** `image.detect` reads two layouts of outputs (CONTEXT.md, decision 57). Networks exported with their suppression of overlapping boxes inside (an output of a few hundred rows of a box, a score and a class), YOLOX's grids, RetinaFace's priors, YuNet's, keypoints of two values with no score, scores given before their sigmoid, and masks for segmentation each need a layout of their own, or a setting of one already there. Which to add, and whether a layout of settings alone (outputs by name, values by position) could read most of them, is open until a project needs one.
- **Two CUDA builds in one peon.** The CUDA 12 builds of stable-diffusion.cpp and of ONNX Runtime both bring NVIDIA's libraries, under the same names (`cudart64_12.dll`, `cublas64_12.dll`). In one process the first loaded serves both: that holds while both are built for CUDA 12, and the one loaded first is no older than the other needs. ONNX Runtime's CUDA 13 build, which a driver for CUDA 13 gets, brings its own under other names (`cublas64_13.dll`), and loads beside them. Whether each plugin should load its own copies apart, or the peon keep one set for every plugin, is open.
