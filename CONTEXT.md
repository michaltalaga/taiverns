# tAIverns: why, what for, and how we got here

Written on 2026-12-04, from the conversation in which the idea was worked out (a Claude Code session). [DESIGN.md](DESIGN.md) says how tAIverns is built. This document says what it is for, which problems it has to solve, what was decided and why, what was weighed and turned down, and what already exists. Read it first. Don't reopen a decision here without knowing what was weighed, and not without the maintainer.

## In one sentence

One queue for every AI job of every project, run by thin workers on any machine with a GPU: a project posts a quest, and any free peon takes it.

## Goals, in order

1. **Share one GPU between projects.** Several projects that use AI run at the same time on one machine without killing each other, through one queue and one worker that owns the GPU. This alone is worth building, even with one machine.
2. **Stop rebuilding AI tooling in every project.** Model downloads, the engine, handling models bigger than the card, retries, progress, a queue page: all written once, in the worker. A new project is a plugin and a client call. In the maintainer's words: "I keep running random things … I keep building the tooling around AI in each".
3. **Spread the work across machines.** Another PC, a friend's, a rented GPU: start a worker there and the queue drains faster.
4. **Generic.** No use case is assumed. It takes any AI task (images generated or edited, embeddings, LLMs, speech, 3D), from any project, in .NET or Node. "It needs to be generic in nature so I can use it in any project for any AI task".
5. **One day, public and open source.** An alternative to AI Horde for any AI task, with reputation and badges like Stack Overflow's: "like SETI@home but for AI, with incentives".

### Not goals

- Splitting one model across several GPUs (as Petals does): a quest runs on one machine.
- Training. tAIverns runs inference.
- Being the user interface for making things. That stays in the projects, which decide what to make.
- Crypto tokens of any kind.
- ComfyUI, as a runtime or in any other role (decision 5).

## The problems it has to solve

Each was met in practice before tAIverns was thought of:

- **Projects fight over the GPU.** Each project that runs a model locks the GPU its own way, and no other project knows about the lock. A second model, or even a browser tab with a WebGL page holding a couple of GB of VRAM, makes the engine run out of GPU memory mid-pass. stable-diffusion.cpp aborts the whole process on that error. Two heavy jobs side by side, one on the GPU and one on the CPU, can also use up all the RAM. tAIverns ends the fights among the projects that use it; it can't stop other programs (decision 15).
- **Models bigger than the card.** The design target is a consumer card (8 GB of VRAM, 32 GB of RAM) running image models of 11–27 GB.
  - Depending on free memory, an engine keeps the weights in RAM or reads them from disk at every step, which is several times slower.
  - When a pass fails, it tries again from disk, or with a fresh engine when the GPU's memory is fragmented.
  - Loading a model takes about a minute; a pass takes from 2 minutes to over 15.
- **Long jobs with big results.** Progress and cancelling matter. Results are files (images, 3D models), often megabytes.
- **Different machines.** Engines come in CUDA or Vulkan builds, cards have different amounts of VRAM, and machines run Windows or Linux.
- **Workers on other networks**, behind NAT, with no port open to them.
- **Model licences.** Open-weight models come under many licences. Some forbid commercial use; some restrict where or by whom the model may be used. Once others run workers, each model version must give its licence, and each worker must accept only the licences its owner chooses.
- **The same tooling, built again in each project** (goal 2).

## Decisions, and what was weighed

1. **Build it rather than adopt something.** The survey (Research, below) found nothing that does it.
   - The systems that already know AI handle images only, or are built on ComfyUI, or push work to workers they must reach, or answer synchronously with no queue.
   - The general job queues have no model catalog, no model cache, no way to choose a worker by the model it holds, and no files by hash.
   - The networks with incentives are crypto.

   The core is small (about a dozen endpoints), and the parts that matter for AI are exactly the ones the general queues lack.
2. **Everyone connects out (pull).** Workers claim work; the server never calls them, so any GPU behind any NAT can join. Turned down: anything where the server must reach the workers (SwarmUI, GPUStack, Xinference, ComfyUI-Distributed).
3. **The server knows nothing about AI.** A quest is a kind, some JSON, file hashes and requirements. The server matches kinds and requirements to what the workers declared. A new kind of AI work never changes the server.
4. **The server runs on Cloudflare:** the API as a Cloudflare Worker in TypeScript, each tAIvern's board (with its models, decision 27) in a Durable Object of its own, with one more for the directory (decision 22; it was one Durable Object for everything), and the dashboard served by the same Cloudflare Worker. Files go peer to peer, or sit in a bucket each tAIvern's owner connects, or a folder in their OneDrive or Google Drive (decisions 34, 36 and 62): the server keeps none.
   - **History:** Cloudflare was the first idea (a Durable Object as the dispatcher, D1, R2). It was dropped once Docker was allowed ("server can be anything, it's gonna be docker anyway"), and ASP.NET Core in Docker was proposed instead. On 2026-12-04 Cloudflare came back.
   - **Why:**
     - The maintainer wants a well-known central hub that is always up. The machines may share a network today and not tomorrow, and no machine should have to stay on for the others to work.
     - Cloudflare is cheap, needs no machine kept up, patched or backed up, and holds the data and the dashboard in one place.
     - The server knows nothing about AI (decision 3), so it is small, which suits Cloudflare Workers.
   - **Weighed:**
     - ASP.NET Core in Docker on one of the machines: when that machine is off, the hub is gone.
     - The same on a small VPS: portable and all .NET, but a machine to keep up, for about the same price.
   - **Costs accepted:**
     - The server is TypeScript while the rest is .NET. The contract tests hold the .NET side to it (decision 20).
     - Running a server of one's own needs a Cloudflare account. The open-source path is "deploy it to your own Cloudflare account". The board's logic sits behind a small storage interface, so that a build on Node and PostgreSQL stays possible.
     - What a quest is, its input and its result, is stored with Cloudflare, and its files in its tAIvern's own store when they go through one. That is fine while private; it is to be said plainly once others' quests go through it.
     - There is no server image: the one planned for Docker went, and only the worker has a Docker image.
5. **No ComfyUI.** The maintainer ruled it out from experience: it is too heavy for a thin worker, and it broke too often to leave a worker running unattended.
   - This took out:
     - SwarmUI (a .NET server over ComfyUI backends);
     - AI Horde's image worker (built on ComfyUI through hordelib);
     - ComfyUI-Distributed;
     - ComfyUI as a runtime behind a general queue.
   - That last option had been the recommendation just before: Temporal, with one worker driving a local ComfyUI for the long tail of models.
6. **The worker is thin.** "All it does is pull work, pull models and processing." It claims a quest, fetches any model files it lacks (by hash, into a cache), runs the quest and reports.
7. **Every scenario runs in the worker's process, through plugins: one approach for all.** In the maintainer's words: "I want 1 worker to support many scenarios; it makes sense to have them all run in process than have a different approach for each".
   - **Weighed:** each runtime as a program of its own beside a thin agent, driven over HTTP (stable-diffusion.cpp's `sd-server`, llama.cpp's `llama-server`).
     - A runtime's crash or a full GPU would kill only that runtime.
     - Ending a process frees all its memory.
     - Runtimes couldn't clash.
     - Tools that aren't .NET would fit in.

     The maintainer preferred one in-process approach.
   - **Costs accepted, and how each is met:**
     - A native crash ends the whole worker. A watchdog restarts it, the lease brings the quest back, and a quest that crashed a worker twice is failed.
     - Native libraries can clash: stable-diffusion.cpp and llama.cpp both ship `ggml`. Link each statically, or rename one.
     - Some tools are only programs (COLMAP, OpenMVS). Each is started by its own plugin, which to the worker looks like any other.
   - **Prior art:** the maintainer's existing image tooling already works both ways. It runs stable-diffusion.cpp in-process, and runs other runtimes (a 3D model server, an ONNX worker) as child processes, tied to the parent by a Windows job object.
8. **The first plugin is stable-diffusion.cpp, in-process.** It starts from an engine the maintainer already wrote and tuned for an 8 GB card, which handles models bigger than the card. `sd-server` has none of that memory handling.
9. **Private first; public later.** Own machines and projects first, then invited friends, then perhaps everyone. It is built now so that the public version needs no new model:
   - every quest is recorded well enough to replay and check it;
   - every quest giver and every worker has a key from the start.

   Since decision 22 this goes through tAIverns: a private tAIvern first, public ones later, and private ones stay private when public ones open.
10. **Two scores, for the public version.**
    - **XP** (reputation) is earned and never spent. It unlocks privileges, as Stack Overflow's reputation does.
    - **Gold** is earned by doing others' quests and spent on one's own.

    AI Horde merges both into kudos. They are kept apart here so that spending doesn't make anyone less trusted. Badges and guilds come on top. Details are in DESIGN.md, "Later: public tAIverns". Whether they count across all tAIverns or in each one is open (DESIGN.md, open questions).
11. **The name: tAIverns.** How it was reached, since the reasons constrain any rename:
    - **Gristmill** was turned down: "none of those names immediately tell me what it is; ai horde is so much more obvious". AI Farm and AI Pool were obvious but plain.
    - **Game words.** The maintainer offered peon and grunt as a theme. Those are what the workers would be called, not the project. Themes that came from them:
      - the camp they work for (Warcamp, Great Hall);
      - the board where work is posted (Bounty Board, Quest Board);
      - the band (War Party, Warhost).
    - **The tavern.** "Tavern is where people come to get quests." Plain "Tavern" collides with SillyTavern and TavernAI (AI chat front-ends), and `tavern` is taken on npm.
    - **An AI twist** was worked in: TAIvern, Token Tavern (sounds like crypto), Tensor Tavern, Innference (looks like a typo). One word is better than two, so TAIvern was chosen, written tAIvern.
    - **Then the plural, tAIverns** (2026-12-04, later). The server came to host many groups, each one a tAIvern (decision 22), so the project is named for all of them: in the maintainer's words, "taiverns makes more sense as a project name as it can host many taiverns". The brand and the groups share the word: tAIverns for the whole, a tAIvern for one group.
      - **Turned down by the maintainer:** the brand tAIverns with each group a plain "tavern". A group is a tAIvern, which also keeps clear of plain "tavern" (above).
      - `Taivern` and `taivern` became `Taiverns` and `taiverns` everywhere, and the copyright holder "the tAIverns contributors" (decision 19). Nothing had been published under the old names.
    - **Also turned down, for clashes with well-known projects:** Grunt (a JavaScript task runner), Golem (the Golem Network, distributed computing), Kobold (KoboldAI).
    - **Casing:**
      - **tAIverns** for the brand, and **a tAIvern** for one group. The lowercase t makes "AI" stand out; "TAIverns" reads as "TAI" + "verns".
      - **Taiverns** in .NET. .NET names are PascalCase, which `tAIverns` breaks.
      - **taiverns** for npm, the command, the repository, the Cloudflare Worker and the Docker image. npm and Docker require lowercase, and a lowercase clone folder avoids case trouble on Linux.
12. **The theme's words**, for what people see (decision 17). "Patron" was dropped later, for "user" (decision 33):
    - the server and its site: tAIverns, the brand, with no theme word of its own;
    - a group of patrons (a pool): a tAIvern;
    - job: quest;
    - client (an app that posts jobs): quest giver;
    - worker: peon;
    - a person's account: patron;
    - result: loot;
    - scheduler: the innkeeper;
    - credit: gold;
    - reputation: XP.

    They changed on 2026-12-04. Until then the worker was the adventurer, and the person had no word:
    - **Why:** "adventurer" is long and easy to misspell. The person also needed a word of their own, since keys, gold and XP belong to a person, who may run several workers and post from several projects.
    - **Peon**, which the maintainer first offered for the workers (decision 11), now names the worker. **Patron** names the person: someone who uses a tavern, short, with a regular plural.
    - **Gear**, for a model, was dropped. The docs never used it, and it doesn't say at once what it is. A model is called a model, on the surface too.
    - **Turned down for the person:**
      - player: a game word rather than a tavern word (the runner-up);
      - hero: its plural is often misspelled "heros", and a hero does quests in person, which here the peons do;
      - guest: in software, someone who isn't signed in;
      - member: no theme;
      - regular: clashes with "regular expression";
      - chief: easy to misspell;
      - master: sounds bad beside "peon".
    - **The server stopped being "the tavern"** later the same day, when it came to host many groups. Each group is a tAIvern (decisions 11 and 22), and the server is called the server, or tAIverns as a whole.
13. **Previews are files, by hash.** The worker uploads a preview by its sha256, like any other file, and the heartbeat carries only the hash.
    - **Weighed:** a small image inline in the heartbeat. It is simpler, but it breaks the rule that files never travel inside JSON, and the server would hold and pass on the bytes.
14. **One quest at a time per worker, in the first version.** A worker runs one quest (all of its todos, decision 55) at a time, on its GPU or its CPU, never one on each.
    - **It replaces** a line in DESIGN.md that let a small model run on the CPU beside a GPU quest, where its plugin allowed.
    - **Why:** two heavy jobs side by side, one on the GPU and one on the CPU, have already used up a machine's RAM (the problems, above).
    - **Later:** a CPU slot beside the GPU quest, within a RAM budget the worker declares.
15. **tAIverns owns the GPU only among the projects that use it.** A browser, a game or any other program can still take VRAM or RAM, and the worker can't stop them.
    - The heartbeat reports free VRAM and RAM as well as the totals, so the dashboard can show them.
    - Requirements are matched against the totals: free memory changes from second to second, and a loaded model takes most of it.
    - A pass that runs out of memory anyway is its plugin's to handle. The `stable-diffusion-cpp` plugin tries again from disk, or with a fresh engine.
16. **An `llm.chat` quest is the conversation so far in and one answer out**, with the tokens streamed as progress.
    - **Not in the first version:** live chat, where someone waits on each reply, and an OpenAI-compatible endpoint.
    - **Why:** a model takes about a minute to load and an image pass can hold the GPU for over 15 minutes, so a queue can't promise a quick reply. An OpenAI-compatible endpoint would also teach the server one kind of AI work (decision 3).
17. **Plain words underneath, the theme on the surface.** The theme goes where people look: the dashboard, the README, the logo, levels and badges. Everything people type uses plain words: code, the API, packages, commands and configuration (`Job`, `Worker`, `Account`, `Pool`, `/jobs`, `Taiverns.Worker`, `taiverns worker`). DESIGN.md, "Words", gives each pair.
    - **Why:** anyone reading the code or calling the API knows at once what a job or a worker is, without a glossary. The theme can also change or grow without renaming anything people depend on.
    - **Weighed:** the theme's words in the API too, as the first samples had them (`/quests`, `Quest`, `Loot`, `TavernClient`). It had been left open.
    - **At the same time:**
      - the plugin interface became `IPlugin` (it was `IRuntime`), since the docs call them plugins everywhere;
      - the published names were set: `Taiverns.Client` and `@taiverns/client`, a contracts package per kind (such as `Taiverns.Kinds.Image`), and the image `taiverns/worker` (a server image went when the server moved to Cloudflare, decision 4). They were named `Taivern` and `taivern` until the rename (decision 11). `Taiverns.Plugins`, for writing plugins, was on the list until plugins were built into the worker (decision 21);
      - plugins are named after their runtime (`stable-diffusion-cpp`, `llama-cpp`, `whisper-cpp`, `onnx`), since the kind already says the task. The first two plugins had been `stable-diffusion` and `embeddings`, one named after a runtime and one after a task;
      - the 3D kind became `mesh.generate` (it was `model3d.generate`), since "model" means an AI model everywhere else.
18. **Peons claim and report progress over a WebSocket they open, and each quest giver follows all its quests over one too.**
    - **It replaces** HTTP long-polling for claims and server-sent events for progress, which DESIGN.md had proposed.
    - **Why:** a Durable Object is billed while it holds a request open, and a hibernating WebSocket costs nothing while it idles (decision 4). The peon still opens the connection, so everyone still connects out (decision 2).
    - **Kept:**
      - Leases stay. A socket that drops stops the heartbeats, and the lease brings the job back.
      - A job's outcome (done, failed) goes over HTTP, and the peon repeats the request until it is accepted, so a dropped socket can't lose it.
    - **One WebSocket for each quest giver in a tAIvern, `GET /pools/{pool}/events`, over which the quest giver says which quests it follows.** The server answers each with the quest as it is now, or its end, then sends its states, its progress and its end, each with the quest's id, and the peon's signals for the quests whose files the quest giver says it serves (decision 34). A quest giver that connects again says again what it follows, and so learns where each quest is now; nothing is replayed. After a quest's end the server forgets it was followed, and the socket stays open: the quest giver closes it once it follows nothing, and the server closes it only when its key may no longer act in the tAIvern (revoked, its account deleted, or gone from the tAIvern). In each client, one client object shares one socket among all the quests it follows and serves.
      - **It replaces:** a WebSocket for each quest, `GET /pools/{pool}/jobs/{id}/events`, with `?serve=1` to serve its files. A quest giver with hundreds of quests open held hundreds of sockets into one Durable Object, each opened by an upgrade request of its own and authorized by the directory. The route went with it: the dashboard reads quests by HTTP (decision 23), both clients follow quests the new way, and those released before them don't work with a server of decision 55 anyway.
      - **Weighed:**
        - The socket covering every open quest of its key from the start, with nothing to say. A process that follows one quest would get the events of all of them, those of other processes sharing the key too, and the answer on connecting would be the whole of every open quest, each with up to 256 todos. And serving a quest's files needs a word for each quest anyway, since only the process that posted a quest has its files: one started again doesn't, and a peon sent to it would be refused and try again. So the quest giver says which quests it follows, and following costs it one small message more.
        - Server-sent events, one stream for each quest giver: the reasons above against them stand, and the quest giver's signals go the other way.
      - **Costs accepted:**
        - The board writes a row in its SQLite for each quest a connection follows, and deletes it at the quest's end or when the connection closes: two small writes a quest, where a socket per quest cost an upgrade request and an authorization by the directory.
        - A connection the Durable Object lost without a close, as when it starts again, leaves its rows behind; they go the first time an event finds no socket for them.
        - An admin no longer follows a quest over a WebSocket: only a quest giver's key connects, for its own account's quests. An admin reads a quest by HTTP, as the dashboard does.
        - One message follows at most 500 quests (`maxFollowedAtOnce`): the clients send more in several.
    - **The quest giver closes its WebSocket;** the server closes it only when the quest giver's key may no longer act in the tAIvern.
      - **It replaces:** the server closing it as it sent the end, and then, with a socket for each quest, the quest giver closing it after the end, the server only if it hadn't within a few seconds. Since a socket follows many quests, it outlives each one, and the quest giver closes it once it follows none.
      - **Why:** workerd drops a hibernating WebSocket's connection at once only when the other side starts the close. When the server starts it from another request, as it does when a quest ends, the connection stays open until the Durable Object hibernates, which a tAIvern whose peons send heartbeats never does. Node's WebSocket waits for the server to drop the connection, so a quest giver on Node never ended its process. .NET's drops the connection itself.
19. **The licence is MIT**, for all of tAIverns (`LICENSE`), with the copyright held by "the tAIverns contributors".
    - **Why:** the maintainer is fine with anyone doing anything with it. MIT asks only that the notice is kept. It is what .NET, most npm packages and the runtimes the plugins call use, so nobody has to check anything before adopting tAIverns.
    - **Weighed:**
      - Apache 2.0: it adds a patent grant, which matters for projects with large company contributors, and asks more of everyone.
      - AGPL, as AI Horde uses: it keeps forks of the server open, which the maintainer doesn't need.
      - 0BSD or the Unlicense: they ask nothing at all, but the Unlicense is shaky where there is no public domain, and some companies avoid it.
    - **"The tAIverns contributors"** hold the copyright rather than a named person, since committed files carry no personal details.
    - The licence covers tAIverns' code only. Each model keeps its own licence, recorded with each of its versions.
20. **No separate protocol spec.** The server's code is the reference for the protocol.
    - **It replaces** an OpenAPI document with the WebSocket messages beside it, which DESIGN.md had planned.
    - **Why:** we own all the code, no third party needs the spec, and anyone who does has the source. A spec written by hand drifts from the code, and generating one (from zod schemas, say) is tooling to keep running for no reader.
    - **What keeps the sides in step:** the server and `@taiverns/client` share their TypeScript types through `server/shared`, which isn't published; the client's build bundles them into its own types. The contract tests run the .NET client and worker against the real server under `wrangler dev`, and the npm client's run it against the same, with a peon of their own in TypeScript, so that the npm part of CI needs no .NET.
    - **Kinds work the same way.** A kind's .NET package (`Taiverns.Kinds.Image`) is the reference, since plugins run in the .NET worker. An npm twin is written by hand when a Node project first needs one, with a contract test that a job posted from npm runs on the .NET plugin. Generating one language's types from the other was turned down: tooling for a handful of records that rarely change.
21. **Plugins are built into the worker**, not loaded at run time.
    - **It replaces** plugins as separate assemblies loaded at run time and written against a published `Taiverns.Plugins` package, which peons on our own machines could pull, signed, from the server.
    - **Why:** the maintainer expects a handful of plugins, not an open-ended number, and owns all the code. Loading at run time, a published plugin package and signed plugin downloads all cost more than they give.
    - **Changed since:** each plugin now has a version of its own, which the peon reports, so that a model version can need a plugin at least that new (decision 29). Plugins are still built into the worker. The line above had also turned down "plugin versions apart from the worker's".
    - **Kept:**
      - `IPlugin`, as the seam inside the worker (one entry point per pluggable part), with each plugin in its own folder;
      - each machine turns on, in its config, the plugins it wants;
      - the `test` plugin lives with the tests, which hand it to the worker.
    - **Unchanged:** everything still runs in the worker's process, with the watchdog, leases and the rule of two crashes (decision 7). Native engines are still separate libraries, so the `ggml` clash is the same, and each plugin downloads its engine build, pinned by hash.
    - **Costs accepted:** adding a plugin means a new worker release, and others add plugins by contributing them to the repository.
22. **The server hosts many tAIverns.** Decision 33 changed who is in one: users own tAIverns, which peons and quest givers join. As first decided, a tAIvern is a group of patrons who share their quests and their peons: private, where its patrons invite whom they want, or public, where anyone can join. In code it is a pool (`Pool`, `/pools/{pool}`).
    - **Why:** the maintainer wants people to "setup their own private" groups "where they invite patrons so the work is not public or shared with outsiders", beside public ones: "just logical grouping".
    - **It replaces:**
      - one board for the whole server, in one Durable Object (decision 4);
      - going public as one step for everyone. Going public now means opening public tAIverns beside the private ones, which stay private (decision 9).
    - **How:**
      - Each tAIvern's board is a Durable Object of its own, so a busy tAIvern doesn't slow the others. One more Durable Object, the directory, holds the accounts and keys, the list of tAIverns, and who belongs to which. Each tAIvern's models are on its board (decision 27); the directory held one model catalog for all tAIverns until then.
      - A quest is posted to one tAIvern, and only the peons that serve it can take it. A quest giver's key posts to one tAIvern.
      - A peon's key belongs to a user. The peon serves the tAIverns that user chooses, among those they belong to, and runs one quest at a time across all of them (decision 14).
      - Files were stored once in R2, by hash (since decisions 34 and 36, a tAIvern's files go directly or sit in its own store), but whether a tAIvern has a file is answered for that tAIvern only, so nobody can probe another tAIvern's files. Model files are files like any other: a tAIvern's own model files are held by that tAIvern (decision 27; until then, model files and the catalog were to be shared by all tAIverns).
    - **The plain word, `pool`:** a pool of peons and the quests they share ("AI Pool" was turned down as the project's name for being plain, which is what a word in code should be). "Group" and "team" say only people, and "workspace" and "organization" say a company's account rather than shared machines.
    - **Open:** whether gold and XP count across tAIverns or in each one (DESIGN.md, open questions). Whether a tAIvern can keep a model to itself was open too, until decision 27 gave every tAIvern only its own.
23. **The dashboard comes before the worker and the client**, as part of finishing the server's side. It was step 6 of the plan, after the first projects had moved over.
    - **Why:** the maintainer wants the server finished first, with a friendly dashboard that makes clear what is going on: a tAIvern, its peons, what waits and why. In their words: "dashboards first, so make it user-friendly".
    - **Accounts from the start, signing in later:** "consider there will be users that log in, so you have to have an account. But don't implement the logging in." The dashboard opens as a user (an account), never as a bare tAIvern. Until users sign in, it opens with the user's account key, which the browser keeps. One module, `session.ts`, holds it, so signing in replaces only that. How users sign in was left open; decision 45 settled a first way, an email with an account key as the password. Cloudflare Access, which DESIGN.md had in front of the dashboard, is one way, but it needs the maintainer's Cloudflare account for every user.
    - **What came with it:**
      - **Reads for users:**
        - an account key reads its tAIverns' boards, pages of their quests and any of their quests;
        - it cancels its own account's quests;
        - `GET /me` says who a key is;
        - `GET /pools/{pool}/keys` names a tAIvern's peons and quest givers for its members;
        - a member carries its user's name.
      - **Every member of a tAIvern sees all its quests,** whoever posted them, with their input and loot. That was already so for its files (principle 7). A quest giver's key still sees only its own account's quests, and lists them too since decision 51. What a public tAIvern's members should see of each other's quests is open.
      - **A queued quest says why it waits,** and its place in line, by the innkeeper's own matching: no peon online; none that runs its kind; none that meets its needs; or all busy. The quest giver sees it too.
      - **Each peon's activity:** working, idle, busy, connecting or offline. Also how its attempts ended, and their average time.
    - **How it is built:**
      - Preact, built with Vite, in `server/dashboard`.
      - It is served as the Cloudflare Worker's static files, and addressed after `#`, so one page serves every address and no address clashes with the API's.
      - It asks for the board every few seconds while it is in view, since a browser's WebSocket can't carry a key in a header.
    - **Weighed:**
      - React: the same model, but heavier;
      - no framework: more code for the same pages;
      - a WebSocket for the board, as the quest givers have for their quests (decision 18). It is left for when users sign in with a cookie. Until then, asking a Durable Object every few seconds costs little for a few users.
24. **The docs record no progress.** What is built is what the code holds; `git log` says when.
    - **It replaces:** a status line in CLAUDE.md, a dated "Status" log at the end of this document, and "Built" notes under the steps of DESIGN.md's plan.
    - **Why:** they repeated the code and the history, they were the part most likely to fall out of step with the code, so work had to check the code anyway, and every change edited the same lines, so two branches open at once always conflicted there. In the maintainer's words: "the code itself is the status".
    - **Kept:** the decisions and their reasons (here), the design, the plan's order and the open questions (DESIGN.md).
25. **`Taiverns.Client` targets .NET Standard 2.0 as well as .NET 10 and .NET 11**, so that any .NET project can post quests: .NET Framework 4.6.1 and later, every .NET Core and .NET, Mono and Unity. The kinds' packages of contracts (`Taiverns.Kinds.Image`) follow it, since a project that posts a kind needs its types.
    - **It replaces** .NET 10 only, which the client had from the shared build settings, like the rest of the .NET code.
    - **Why:** goal 2 is that any project gets AI work by adding a client call, and the projects that use AI aren't all on the newest .NET: games in Unity and older services on .NET Framework among them. The client is small and only speaks HTTP, JSON and WebSockets, which .NET Standard 2.0 has, with the JSON from packages.
    - **Weighed:**
      - .NET Standard 2.0 alone: one build, but every modern app would pull the packages it already has in its runtime, and would lose what .NET 10 does better (below).
      - .NET Standard 2.1: no packages needed for `IAsyncEnumerable`, but no .NET Framework.
      - A target per old framework (`net462`, `net6.0`, …): more builds, for nothing .NET Standard 2.0 doesn't already reach.
    - **Costs accepted:**
      - On .NET Standard 2.0 the client takes `System.Text.Json`, `System.Net.Http.Json` and `Microsoft.Bcl.AsyncInterfaces` as packages. On .NET 10 and .NET 11 it takes none.
      - On .NET Standard 2.0 a WebSocket (the one the client follows its quests over) connects on its own, not through the `HttpClient` handed to the client, so that client's handler (a proxy, say) doesn't apply to it. .NET 10 and .NET 11 use the handler for both.
      - A few lines differ between the two builds (`#if NET`), and a polyfill lets records compile on .NET Standard 2.0.
      - The contract tests run twice: as built, and with the client built for .NET Standard 2.0 alone.
      - net11.0 is built only by a .NET 11 SDK or newer, so a .NET 10 SDK still builds the rest. A package for release must be packed with a .NET 11 SDK to carry it.
    - **Unchanged:** the worker, its plugins and the tests stay on .NET 10.
26. **CI on GitHub Actions checks only what a change could break, and what passes on `main` moves the branch `live`**, from which Cloudflare is to deploy. DESIGN.md, "CI", says how.
    - **Why:** the contract tests start `wrangler dev` and take minutes, and most changes touch one part. A docs-only change should cost nothing. In the maintainer's words: "check only what the change could have broken, not everything".
    - **How it chooses:** a script (`scripts/ci/plan.mjs`) maps the changed files to the parts that use them, each part checked whole or not at all. Whatever it doesn't know runs everything. A push is compared with the last push that passed, not with the commit before it, so a failed or cancelled run leaves nothing unchecked.
    - **`live`:** moved forwards only, by CI alone, never by force. If it holds commits that `main` doesn't, CI fails and says so rather than overwrite them. Deploying from `live` is Cloudflare's job, not CI's: CI holds no Cloudflare key.
    - **Every night,** everything runs with the packages installed anew, which catches what the choice of checks lets through, and a package or lock file gone bad.
    - **Weighed:**
      - GitHub's `paths:` filters: they read only the first files of a large push, and can't say "everything this uses".
      - Following imports file by file, to pick single tests: each part's checks take a minute or two, so picking within a part saves little for more code to keep right.
      - Deploying from `main` on every push, or from CI with a Cloudflare key: what is live should be what passed, and Cloudflare's own builds need no key in GitHub.
      - Cloudflare's preview builds of the other branches: a preview gets no Durable Objects or bucket of its own, so code that hasn't passed would run on live data.
    - **.NET 11 SDK in CI,** so that the client's net11.0 (decision 25) is built and checked there; the .NET 10 runtime runs the worker and the tests.

27. **Each tAIvern has its own models, and there is no shared catalog, now or later.** A tAIvern's models are data on the server, kept with its board, and no other tAIvern sees them. Its owner adds to the list, or agents with one of the owner's quest giver keys; admins can too (decision 30).
    - **It replaces:** one catalog shared by all tAIverns, with model files shared by all of them too (decision 22, and DESIGN.md until then). Before this, the maintainer had also settled on two levels: a shared catalog that only admins change, under each tAIvern's own models. That was dropped in the same conversation, before it was built.
    - **Why not a file in the repository:** the repository is public and must not show which models anyone runs, and adding a model mustn't need a deploy.
    - **Why no shared catalog:** a model listed in several tAIverns costs only its short description, repeated: its files are stored once by hash whatever lists them. One list per tAIvern is simpler, needs no admins to keep a shared one, and keeps a tAIvern's work in it (principle 7) for public tAIverns too.
    - **Where it lives:** on each tAIvern's board, in its Durable Object, not in the directory. The maintainer first put the catalog in the directory, when it was shared; once each tAIvern has its own, the board is where a quest is posted, so the model is resolved and the quest recorded in one step, and the files the model needs from the tAIvern's store are checked there too.
    - **Settles** the open question "Models of a tAIvern's own".
    - **A later idea, not built:** templates, a starter list of models that a new tAIvern can copy in.
28. **A model's name is only a label, like a Docker tag.** A model has versions; a version is a set of files, each with a role, a sha256, a size and where to download it (a hub's URL, or none for the tAIvern's own store), with the plugin that runs it. The name points at one version, and adding a version moves it.
    - **Old versions stay,** so that an old quest can be replayed with exactly what it ran with, and the files a version names are kept as long as it exists. Since decision 61, the tAIvern's owner may remove a version: it stays as a record, with its number, and its files go a while later unless something else names them. Before, nothing removed versions, and nothing deleted files, which left a tAIvern's bucket growing without end.
    - **A quest is resolved when it is posted:** the server turns its model's name into the version the name points at then (or the version it names, "name@3"), and records that version, with its files' hashes, on the quest. A new version changes nothing for quests already posted.
    - **The peon keeps no catalog.** It gets the version, with its files' hashes and URLs, with the quest, downloads by hash, and needs only the plugin the version names. It tells the server which files it has; the tAIvern works out which of its models those make. A model is known to a peon by its files, so the same files listed in two tAIverns are one model on its disk.
    - **Adding the same version again changes nothing,** so that an agent that repeats itself doesn't make new versions.
    - **Weighed:** a model as one fixed record, changed in place (DESIGN.md had that). It can't replay an old quest once the model changes, and a peon would need the catalog to know what a name means.
29. **Plugins have versions, and a model version can need one.** Each plugin declares a version, which the peon reports. A model version may name the plugin version it needs; a peon then takes its quests only if its plugin is that version or newer.
    - **Why:** a model may need what a plugin learned to do in a later release, and quests for it shouldn't go to peons that can't run it.
    - **"Or newer", not "exactly":** a plugin stays compatible with what it ran before, so an older model needn't wait for a peon with an old release. The maintainer chose it over "exactly".
    - **The record keeps the exact version.** Each attempt records the version of the plugin that ran it, so that a replay knows exactly what to use, even though the model asked only for a minimum.
    - It changes decision 21, where plugins had no version apart from the worker's.
30. **Models are added through the API, easily, by agents.** The usual way in is an agent working on a project: it finds that it needs a model and adds it, with no person clicking anything.
    - **Who adds a model:** the tAIvern's owner, with their own account key or one of their own quest givers' keys; and admins. A quest giver of another account that posts to the tAIvern adds none. Every key of the tAIvern reads its models.
    - **Not a peon's key:** a peon only reports what it has and runs what it is given. Weighed: any key of the tAIvern's people, peons' too, which was suggested so that a command on the peon's machine could add a model with the key at hand. The maintainer turned it down.
    - **From a hub:** `taiverns model add-hf` (and `TaivernsClient.AddHuggingFaceModelAsync`) reads a Hugging Face model's file hashes from the hub's metadata, without downloading the weights: the hub keeps big files in Git LFS, whose pointer is the file's sha256. A small file kept in Git has no sha256 there, so it is downloaded and hashed. The version records the commit, so the URLs never move.
    - **From local disk:** `taiverns model add-local` (and `AddLocalModelAsync`) hashes the files, uploads those the tAIvern lacks to its store (in parts when big), and adds the version. It is part of the general command line, run with the owner's account key or one of the owner's quest giver keys, not a peon command, since peon keys add no models.
    - **On the dashboard too,** for a person: the owner and admins add a model or a version on the tAIvern's Models page, with files from local disk or the hub, through the same calls. The browser hashes the files and reads the hub, so the server gained nothing for it. The form starts from where the model is and guesses the rest from what the plugins say of their files (decision 39).
      - **Hashing in pieces, in a Web Worker,** with a SHA-256 of the dashboard's own: the browser's `crypto.subtle.digest` takes a whole file at once, which a model of tens of GB can't be.
      - **The hub from the browser,** rather than leaving it to `add-hf`: the hub's API answers pages from any origin, a token included, so it reads as well there. Weighed: the command alone, had the hub refused browsers.
      - **A connected bucket needs a CORS rule** for a browser to upload to it, which the owner adds on the bucket; the form gives it. Weighed: sending the bytes through the Cloudflare Worker instead, which decision 31 keeps big files away from.
31. **Files go straight to R2 and back, through presigned links, and big ones in parts.** Since decision 34, a quest's inputs and loot go peer to peer by default, and R2 is the option for tAIverns that have it; model files still come from R2 or their URL. Since decision 36, the bucket and the key that signs are the tAIvern's own, connected by its owner, and any S3-compatible store will do; since decision 62, a folder in the owner's OneDrive or Google Drive will too, with that provider's own links. The server hands out links signed with an R2 API token's key (AWS Signature Version 4), so the bytes of a 20 GB model don't pass through the Cloudflare Worker. A file up to 5 GiB goes up in one request; a bigger one in parts.
    - **Checking the bytes:** a file sent in one request is checked by R2 against its sha256 (the link signs the checksum header). R2 can't check the whole of a file sent in parts, so the peon checks the sha256 of every file it downloads, and an upload in parts never replaces bytes R2 already holds under that hash.
    - **Under `wrangler dev` and in the tests,** a small S3 store of the tests' own stands in for the bucket (`server/api/test/fake-s3.ts`), and checks the signatures as a real one would; OneDrive and Google Drive have stand-ins too (`fake-accounts.ts`, decision 62).
    - **Downloads** take a Range, so a broken one resumes, and a peon may ask for a redirect to a presigned link instead of the bytes.
    - **A broken download goes on by itself,** in the peon and in both clients, a try at a time from where the last stopped, with a request made anew each time; a connection that stays silent for a minute counts as broken; and the download is given up only after ten tries in a row that brought nothing (DESIGN.md, "The peon's cache"). It replaced a single try in the clients, which the peon wrapped in three for a model's file and in its own loop for an engine, where a connection that went silent without breaking hung for good. In the maintainer's words: "make sure any download supports broken connections and resume". **Weighed:** a count of tries in all, which a long download over a flaky network uses up while it is still making headway; and trying for good, which would leave a quest waiting on a server that is gone.
    - **Weighed:** checking a big upload's hash on the server, by reading it back. It costs a Cloudflare Worker minutes of CPU for every big model, to catch what every peon catches anyway.
32. **The peon's cache is by file, within a disk budget, least recently used out first.** Downloads resume where they broke off and are checked by hash. When a file doesn't fit, the least recently used files go, never one the quest at hand needs or the model loaded.
    - **By file, not by model,** since the peon keeps no catalog (decision 28). A file several models share (a VAE, a text encoder) is kept once and goes last if any of them is used.
    - **A quest whose files can't fit** fails on that peon as worth another try, so another peon with more disk may take it.
    - Since decision 42, a file the machine already has, in a folder given with `--models`, is used where it is, and isn't downloaded.

33. **People own tAIverns; peons and quest givers join them.** People are called users, on the surface too. The user who opens a tAIvern is its owner. What joins a tAIvern is peons and quest givers, one key at a time, and joining takes both sides' consent: a peon joins another user's tAIvern only if its own owner accepts, and a quest giver only if the tAIvern's owner lets it in. A quest giver is a project. A peon may still serve several tAIverns.
    - **For example,** in generic words: one user has two projects and one PC. That is one tAIvern, two quest givers and one peon. A friend lends a GPU: their peon joins the tAIvern. A friend's project either joins that tAIvern as another quest giver, or the friend opens a tAIvern of their own and invites the first user's peon.
    - **It replaces** a tAIvern as a group of patrons, where a patron was a member of tAIverns, the owner added and removed members, anyone joined a public tAIvern, and every member's peons served it (decision 22, and the members API, `/pools/{pool}/members` and `/pools/{pool}/join`).
    - **Why:** what a tAIvern shares is machines and projects, not people. Lending a GPU, or letting a friend's project in, is a choice about one peon or one project, which its owner and the tAIvern's owner both make, rather than letting a person, and all their peons and projects, in at once.
    - **The word "patron" goes.** A user who owns no tAIvern, such as one who only lends a peon, needs a word, and "user" fits everyone. "Taverner", for the owner, was proposed in the same conversation and dropped for the same reason: "owner" is plain and needs no glossary. The innkeeper stays: it is the part that picks which quest goes to which peon, not a person. In code, the plain word stays `Account`, with the pool's owner (`ownerAccountId`).
    - **Rebuilding membership** is its own change, after step 2 (DESIGN.md, plan). Until then the code still has members, and since decision 60 each peon key joins tAIverns one at a time among its account's. What a quest giver or a peon from another user's account may see of a tAIvern's board is open (DESIGN.md, open questions).

34. **Files travel directly between a quest giver and a peon, peer to peer, by default; a tAIvern's store becomes an option.** A quest's inputs and its loot go over WebRTC, straight from one side to the other. The server only introduces the two sides, over the connections each already keeps open, so everyone still connects out (decision 2). On one network, WebRTC finds the local path by itself; across routers, a public STUN server (Cloudflare's, `stun:stun.cloudflare.com:3478`) tells each side its address as the internet sees it, and no data passes through it.
    - **Never through a relay.** No TURN server is configured, so a connection is direct or it fails. The peon records on the attempt which path each way took: `local` (both ends on host addresses), `internet` (through the routers) or `store`. When no direct path can be made, the files go through the tAIvern's store if it has one; otherwise the attempt fails as worth another try (`noDirectPath`), for another peon or a better moment.
    - **The quest giver stays online** until its quests end: its client follows each one, keeps its input files, and takes the loot into a loot folder of its own. If the quest giver has gone when the loot is ready, the peon puts it in the store at once if there is one; otherwise it keeps it and offers it again every 5 s, for 10 minutes by default, after which the attempt fails as worth another try, and the quest runs again.
    - **A store is an option,** for owners who have one set up (decision 36: a bucket connected per tAIvern), and for a quest giver that can't stay online, which uploads its files beforehand.
    - **How it is built,** settled with the maintainer at step 4:
      - **Only WebRTC's data layers, from packages in each language, with no native code:** ICE, DTLS 1.2 and SCTP, with one data channel and no media. In .NET, Keryx's layers (`Proxeno.Keryx.Ice`, `.Dtls`, `.Sctp`; Apache-2.0); in TypeScript, werift's (`werift-ice`, `werift-dtls`, `werift-sctp`; MIT), which `@taiverns/client` bundles (decision 40). On top, a connection of tAIverns' own: the channel's opening, and a protocol on it to get and put files by sha256, each checked as it arrives. The two speak to each other, which a contract test checks.
        - **Why:** in the maintainer's words, "i still don't want to build native code for npm", and what worried them was "full webrtc with voice and so on when i only need data transfer". Both sets are pure managed code, and are the layers alone.
        - **Weighed:** node-datachannel, the binding of libdatachannel, which is native; werift or SIPSorcery whole, with media and, for SIPSorcery, BouncyCastle; tryAGI's WebRTC for .NET, one package, whose own docs call its data channels a bounded subset; jimm98y's Sharp* packages, the only ones for .NET Standard, but new, in pieces, with BouncyCastle; a protocol of our own over UDP, which would need its own NAT traversal and its own security; a binding of libdatachannel in .NET, native again.
      - **Descriptions in JSON, not SDP:** each side's ICE user fragment and password, its certificate's fingerprint, and its candidates, gathered whole before they are sent. Both ends are tAIverns', so SDP's media lines would only be parsed to be ignored.
      - **The server passes the signals on, unread,** over the peon's WebSocket and the one the quest giver follows its quests over, for those it says it serves (decision 18). A peon whose quest giver isn't following hears so (`clientAway`), and a queued quest whose files only its quest giver has waits for it: for ever at first, and since decision 51 for a time, after which it is cancelled.
      - **The order of tries:** for an input, the peon's cache, then the store, then the quest giver directly, then the quest giver uploading it to the store; for the loot, the quest giver directly, then the store.
      - **A quest whose direct path failed is tried again like any other,** by whichever peon is free, the same one included. **Weighed:** not offering it again to a peon that couldn't reach that quest giver, left until it is seen to matter.
      - **A tAIvern's own model files need its store,** since they go to every peon that runs the model, long after the machine they came from may be off. **Weighed:** fetching them from another peon, or from the machine that has them, peer to peer like a quest's files.
      - **`Taiverns.Client` on .NET Standard 2.0 has no direct transfer,** since Keryx needs .NET 10 (decision 25): it uploads a quest's files to the store, so its quests with files need a tAIvern with one.
    - **It replaces** every file going through R2 (decisions 4 and 31, and DESIGN.md's "Files"): the quest giver uploaded its inputs, the peon downloaded them, uploaded the loot, and the quest giver downloaded it. Model files are not quest files: they still come from their URL, or from the tAIvern's store.
    - **Why:**
      - speed, above all on one network, for big inputs such as a video of 50 to 100 MB;
      - no storage cost for whoever runs the server;
      - R2 needs a Cloudflare account set up for billing, which many users won't have;
      - the maintainer controls every machine in their own use.
    - **Costs accepted:**
      - without a store, old pictures can't be viewed in the dashboard, and replaying a quest needs its quest giver to still have its inputs;
      - a quest giver keeps its client, and its input files, until its quests end;
      - Keryx is young, from one author, with no independent security review; werift is older and widely used. Each side checks the other's certificate against the fingerprint the server passed on, and every file against its sha256;
      - `@taiverns/client` grows from about 24 kB to about 1.4 MB for each of its builds, ESM and CommonJS (decision 40).
    - **Weighed:** a TURN relay, which would always connect, but would carry the bytes through a server someone pays for, which is what this avoids.
    - Built as its own step of DESIGN.md's plan, after membership.

35. **The watchdog is built into the command, and GPUs are found through NVML and Vulkan** (DESIGN.md, "The peon"). Both settled with the maintainer at step 1c.
    - **The watchdog:** `taiverns worker` runs the peon as a child process of its own and starts it again after a crash, waiting longer after each crash in a row.
      - **Why:** it works the same on Windows, Linux and in Docker, with nothing to set up on the machine.
      - **Weighed:** leaving it to the system (Windows service recovery, systemd, Docker's restart policy). `--no-watchdog` keeps that possible.
      - **Since decision 37,** it also serves the peon's page, so that the page outlives the peon's crashes.
    - **Finding the GPUs:** NVML for NVIDIA's cards, the Vulkan loader for the others, both called in-process.
      - **Why:** both come with the driver, need no other program, and are cheap enough to ask for free VRAM at every heartbeat.
      - **Weighed:** reading `nvidia-smi`'s output (NVIDIA only, and a process started at every heartbeat); GPUs described by hand in the config (no free VRAM).
      - **With it:** free VRAM became nullable, on the wire and in the dashboard, since a Vulkan driver without `VK_EXT_memory_budget` doesn't say.

36. **A tAIvern's store is an S3-compatible bucket its owner connects, such as one of R2's; the server keeps no bucket for it.** An owner gives a tAIvern its store by connecting a bucket of their own: the S3 endpoint, the bucket's name, an access key and its region, kept with the tAIvern's board. In the maintainer's words: "a user can define many R2 accounts and different one to each tAIvern they create", and "r2 is just one implementation". R2's endpoint follows from the account's id; MinIO on a machine of the owner's, or any other store with an S3 API, connects the same way. The server signs the presigned links of decision 31 with the connected bucket's key, and the host's own tAIverns connect buckets like anyone's: one path, no special case.
    - **Since decision 62,** a store may also be a folder of the tAIvern's own in its owner's OneDrive or Google Drive, which the owner signs in to rather than pasting a key. A bucket is connected as before.
    - **Over S3's API.** The server reaches a tAIvern's bucket over its S3 API, signed with nothing but `fetch`, and clients and peons follow the links it hands out. Direct transfer (decision 34) is a way for bytes to travel, not a store: it keeps nothing to show or replay later.
    - **Connected in the dashboard, by its owner alone.** Cloudflare has no way to grant another site a bucket by signing in, so the owner makes an API token in Cloudflare, scoped to the one bucket, and pastes it on the tAIvern's Storage page, which says how. Before saving, the server puts one object in the bucket and deletes it again; a bucket that refuses is not saved, and the refusal says what it answered. The secret is kept with the board, which signs with it, and no call returns it. Only the owner's own account key and admins see or change the store: a project's key has no business moving a tAIvern's files elsewhere.
    - **A tAIvern with no bucket holds no files:** its quests' files go directly (decision 34), and it refuses an upload (`noStore`). A file the tAIvern holds but its current store lacks, as after connecting another, is uploaded again when next asked for.
      - **Replaced:** the server's own bound bucket, which held the files of tAIverns that connected none, streamed through the Cloudflare Worker, until direct transfer gave them another way.
    - **It replaces** one bucket of the host's holding every tAIvern's files, where a file was stored once and held per tAIvern; and, as first recorded, an R2 bucket named by its account id, built with direct transfer. It was built ahead of membership instead, as part of step 2: the owner wanted it at once, and moving the host's tAIvern over is connecting the bucket it already uses, whose files keep their keys.
    - **Why:**
      - whoever runs the server stores nothing and pays for nothing: decision 34's reason, carried to its end;
      - storage follows ownership: a tAIvern's files sit in its owner's account, under their billing and their limits;
      - an S3-shaped connection costs nothing over an R2-shaped one, and leaves the owner the choice of store.
    - **Costs accepted:** a file that two tAIverns need is stored twice, and the server keeps the owners' keys. A store that ignores the checksum a single upload sends is checked by size alone, as an upload in parts always is; every peon still checks every file it downloads.

37. **Each peon has a page of its own, served by its watchdog on localhost** (DESIGN.md, "The peon's page"). It shows what the peon on that machine is doing:
    - the quest in hand and how far it is, with the file it is downloading and how fast;
    - its connections to its tAIverns;
    - the machine's memory, the model loaded and the cache;
    - its plugins;
    - its crashes;
    - the quests it ended;
    - its log.

    In the maintainer's words: "i want peon to have a built in web ui so i can see what it's doing".
    - **In the watchdog, not the peon.** The page outlives the peon's crashes, keeps its log and history across them, and shows the quest a crash lost. The maintainer chose it ("web ui should be hosted in parent") once it was clear why there are two processes: a native crash ends the peon's process, and .NET can't catch it (decision 35).
    - **How the peon tells it:** over a named pipe that only the same user can open, which the watchdog names to the peon. The peon's console stays its own, since native engines write to it too. Under `--no-watchdog`, the peon serves the page itself.
    - **This machine only.** It listens on localhost, at port 8790 unless `--ui-port` gives another, and `--no-ui` turns it off. It answers only requests addressed to localhost, so a web page elsewhere can't read it through a name of its own pointed at 127.0.0.1.
    - **It only shows.** Controls, such as stopping the quest in hand or pausing, can come later. Since decision 41, it can start the download of a plugin's engine. Since decision 48, it also turns plugins on and off and fetches models ahead, on a Setup tab, so that what a person needs to get a peon working is on the page and not only on the command line.
    - **Not against decision 2:** the server still never calls a peon, and a peon still needs no open port. Only a browser on the same machine reaches the page.
    - **Weighed:**
      - the page in the peon: simpler, with no pipe, but it goes dark at each crash and loses what came before;
      - the peon's state over its standard output: native engines write there too, and would break the lines;
      - `HttpListener` rather than Kestrel: no new dependency, but Microsoft no longer recommends it for new code, and on Windows it goes through http.sys;
      - the page open to the local network: with no key asked, anyone on the network would see the quests' inputs.
    - **Costs accepted:**
      - the worker needs the ASP.NET Core runtime, for Kestrel. The .NET SDK has it, and the executables carry it, the one the Docker image runs among them (decision 46; the image was to start from the `aspnet` image);
      - in a container, localhost is the container's own, so the page can't be reached from the host on localhost. Since decision 46 it listens there on every address of the container, published to the host's localhost alone.

38. **A peon gets its key from a one-time join link or by pairing, so that no lasting key is copied to its machine** (DESIGN.md, "The peon"). Every peon still has a key of its own, kept hashed and revoked as before; what changes is how the key reaches the machine. The maintainer asked whether a peon needs a key at all if it can be sent a link, and chose both of these ways.
    - **It still needs one.** A tAIvern's id is no secret: it is in the dashboard's addresses and on its pages. Something only the peon holds must say which peon it is and whose, or anyone could connect one and take the tAIvern's quests, inputs and all (principle 7). A link can stop a key being copied around, but can't stand in for one.
    - **A join link** is for a user's own machine. The tAIvern's owner makes one on its Peons tab, and runs `taiverns worker join <link>` on the machine.
      - The link names the server and the tAIvern, and carries a code that works once and expires after an hour. It can be revoked while unused, and the dashboard shows which machine used it.
      - The peon's first run trades the code for a peon key of its own, in the account of the link's maker and named after the machine. The peon keeps the key, the server and the tAIvern in its folder in the user's profile, and from then on `taiverns worker` alone starts it. Since decision 48, that folder is the peon's home, which `TAIVERNS_HOME` can move, and the plugins turned on are kept there too, apart from the key.
      - The code sits after the link's `#`. A browser, or a chat's link preview, that opens the link never sends it to the server, so it reaches no log. Only the peon's POST uses it up, so a preview can't use it up either.
    - **Pairing** is for any machine, and for another user's peon above all, as in `gh auth login`.
      - `taiverns worker --server <origin>`, with no key, asks the server for a pairing, and shows a short code and the address of the dashboard's page that approves it. The code expires after 15 minutes.
      - A user signed in to the dashboard enters the code, sees the machine's name and where it connects from, and approves it, choosing among the tAIverns they belong to the ones it serves. Not only those they own: a user who owns no tAIvern can still pair a peon for one they belong to. This said the choice only said where the peon starts, since a peon key could serve any tAIvern its account belonged to, until decision 60 made it the tAIverns the key joins.
      - The peon asks the server until the pairing is approved or expires. It then receives its key, in the approver's account, and keeps it as a join link's peon does.
      - Nothing that lets anyone in passes through a chat: the code is worth nothing until a signed-in user approves it.
    - **Whose peon:** always the account of whoever made the link or approved the pairing. A friend's peon is paired into the friend's own account and joins another user's tAIvern through step 3's consent (decision 33). It never joins through that user's join link, which would make it that user's peon.
    - **Kept:** keys made on the Keys page and given as `--key` or `TAIVERNS_KEY`, for scripts, where nobody is at the machine to paste a link or approve a code. Revoking a peon's key works the same whichever way it came. This said "for Docker and scripts" until decision 46 gave a container a volume to keep its key in, so that it joins or pairs like any machine.
    - **It replaces** making a peon key on the Keys page and pasting its secret into `taiverns worker --key … --pool …` as the way to start a peon.
    - **Why:** a key that lasts gets pasted into chats, notes and scripts on its way to the peon's machine. It stays there, still working, until it is revoked, and anyone who later reads that history can run a peon in the tAIvern and see its quests' inputs. A join link left in a chat is dead once used, or after the hour. A pairing code lets nobody in without a signed-in user's approval. Both also make starting a peon one command.
    - **Weighed:**
      - the key in a link: one thing to paste, but the same lasting key, now in a URL that chats, link previews and logs keep;
      - the key as it was, with the dashboard filling it into the command: nothing new to build, but the lasting key still travels.
    - **Costs accepted:**
      - the server holds pending links and pairings, and answers requests for a pairing that come with no key, so it limits how many it takes;
      - the peon keeps its key on disk, as a script holding `TAIVERNS_KEY` already did;
      - a user can be talked into approving a stranger's pairing code, which would let that machine see their quests. The approval page names the machine and where it connects from, and says what approving gives it;
      - a join link that leaks before it is used lets one machine in, within the hour, as its maker's peon, which the dashboard shows.
    - **Settled since:** a peon learns from the server which tAIverns its key has joined, and hears of a change, so that `--pool` no longer chooses them (decision 60). This was left open here.

39. **Each plugin describes the files a model of its own is made of, and the dashboard's form for a model starts from what the person has** (DESIGN.md, "Adding a model" and "The peon"). A plugin lists the roles of its models' files: each role, a few plain words on what the file is, whether the plugin needs it, and patterns of file names that recognise it. The peon reports them with its plugins, beside their versions and kinds; the server checks their shape and passes them on, knowing nothing of what they mean (decision 3). The form that adds a model starts from a Hugging Face address or files on the person's computer, and guesses from what the peons report: the name, the licence, which plugin runs it and for which kinds, which files it is made of and what each one is.
    - **Why:** the maintainer tried the first form as a user and couldn't use it: "i'd have no clue what to put in most of the fields". It asked for a plugin's name, its version, quest kinds and each file's role, which only someone who knows the internals can type. What a model's files are is the plugin's to know: it is the part that loads them.
    - **Weighed,** and turned down by the maintainer:
      - the dashboard guessing alone, with no change to the worker or the server: rules of its own for file names (a VAE, a text encoder) and the roles the tAIvern's models already use. It would have the dashboard know each plugin's files, and fall out of step with them;
      - building the dashboard's guessing first, and the plugins' descriptions later.
    - **The order of the roles decides:** a file is taken to play the first role, in the plugin's order, with a pattern that matches it, so a plugin lists narrow patterns (`*vae*`) before wide ones (`*.safetensors`). Simpler to say and to check than weighing how telling each pattern is.
    - **Kinds get their plain words in the dashboard,** not from plugins: a kind is a contract any plugin may run (decision 20), so its words belong with it. A model card's task (`text-to-image`) hints at a kind, and so at a plugin, and is only ever a hint.
    - **A file the plugin needs keeps the version back** until one plays it: its quests would fail without it.
    - **A worker built before** leaves the roles out, and the form asks for them as typed, as the first one did. Everything the first form did, it still does, for people who know what they want, under More options.

40. **tAIverns is published so that anyone can use it: `Taiverns.Client` on NuGet, `@taiverns/client` on npm, and the worker as one executable per OS as well as a .NET tool** (DESIGN.md, "What is published" and "CI"). The maintainer asked for "a proper nuget and npm so those can be used", before anything that builds on them, such as an MCP server for quest givers that are LLMs.
    - **The worker** comes three ways, all the command `taiverns`:
      - one self-contained executable per OS and CPU (Windows, Linux, macOS), with the .NET and ASP.NET Core runtimes inside, attached to a release of the repository on GitHub. It is the main way: it needs nothing installed first;
      - the .NET tool `Taiverns.Worker` on NuGet, for people who have .NET (`dotnet tool install -g Taiverns.Worker`, or `dnx` to run it without installing);
      - the Docker image `taiverns/worker`, as before, on GitHub's registry, made from the Linux executables (decision 46).
    - **`@taiverns/client` moves up from step 8,** so that a Node project, or an agent working in one, can post quests now.
      - **It runs on Node 26 and newer, with no dependencies, and the whole repository runs on Node 26 too:** CI, the builds and the release. Why: the maintainer asked for one Node everywhere, so the client is type-checked against the Node it asks for and tested on it, with no Node types of its own apart from the rest's. Node 26 is the newest line with long-term support, and Node's own `WebSocket`, which following a job needs, sends the key as a header.
        - **Replaced:** Node 22 and newer, with Node 22's types kept for the client alone. CI's cache of the packages left those out, so the client was quietly checked against the newer ones.
        - **Weighed:** Node 22 and newer, tested on Node 22 as well, for projects not on Node 26 yet; Node 20, with the `ws` package as a dependency of every install, for a version that reached its end of life in April 2026; Bun or Deno for the repository's own tools, where Cloudflare's tools and npm's trusted publishing are made for Node.
      - **ESM and CommonJS,** each with its types, since the build makes both for nothing.
      - **Direct transfer's packages are bundled in** (decision 34): werift's layers, and the few small packages they use, are built into the package with the notices their licences ask for (`dist/THIRD-PARTY-NOTICES.md`), so it still installs nothing else. Each build grew from about 24 kB to about 1.4 MB. **Weighed:** depending on them instead, which installs werift's own dependencies, `debug` among them, with every client.
    - **Releasing:** every move of the branch `live` starts a workflow that releases what changed of `live`'s commit, npm and .NET apart. Each side whose own files changed since its last release (`@taiverns/client` and the wire types it bundles; the .NET code), and only that side, is tagged and published once CI has passed on that commit: `@taiverns/client` to npm, or the NuGet packages, packed with a .NET 11 SDK (decision 25), to nuget.org and the worker's executables to a release on GitHub. Its version is the two numbers in its own `version.txt` and the next patch after its last release; a change that breaks the side's users raises those numbers in the same commit. It publishes through trusted publishing: GitHub Actions proves to nuget.org and to npm which workflow it is, so CI holds no lasting key to either, as it holds none to Cloudflare (decision 26).
      - **Why:** the maintainer finds any step done by hand to release tedious, and wants npm and NuGet built from `live` alone, which has passed CI and is what Cloudflare runs. A change to the dashboard, the server, the docs or the tests publishes nothing, and a change to one side doesn't publish the other again.
      - **Replaced:** a version tag pushed by hand, on any commit, which released everything under that one version.
      - **Weighed:** a release every night of what `live` had gained, which the maintainer turned down for every move of `live`; one version for both sides, which publishes a side again when nothing of it changed; the version from commit messages (`fix:`, `feat:`, `!` for a breaking change, as semantic-release or release-please read them), which this repository's messages don't follow and a mistyped one gets wrong; the patch as the number of commits since `version.txt` changed (as Nerdbank.GitVersioning counts it), whose numbers jump, where the tags give the next one; a release pull request to merge (release-please, Changesets), a step by hand.
      - **The release trusts CI, and checks nothing again.** It makes sure that CI's run on the commit has ended and passed, and stops if not.
        - **Replaced:** a run of every check (`full.yml`) before the tags, kept from when a tag pushed by hand could be on any commit.
        - **Why:** in the maintainer's words, "drop the check". `live` moves only to what passed CI, which checks what each change could break; `full.yml` runs everything every night with the packages installed anew; and a broken build still stops the release, in the npm build, the pack, or the run of each executable before it goes out. The second check only took minutes from every release.
      - **The end of CI's run starts the release** (`workflow_run`), each time CI's run on `main` ends, and the release takes what `live` holds then, whichever commit that run was on. GitHub keeps only the newest of the runs waiting for one in progress, and drops the others; each releasing `live` as it is, none is lost.
        - **Replaced:** CI's last job starting the release itself, by a dispatch, which then had to wait for that same run of CI to end, asking GitHub's API until it had: an answer the API didn't give (a 502) stopped the release of a commit CI had passed.
        - **Why:** a push made with a run's own token starts no workflow, so CI's move of `live` can't start a release that waits on `live`; the end of a run can, and GitHub hands the release that run's conclusion with it.
        - **Weighed:** the release started by a push to `live`, with `live` moved by a token that does start workflows (a GitHub App's, a person's or a deploy key), which is a key that lasts, kept as a secret: CI holds none.
    - **Why:** a .NET tool needs the .NET SDK, which a developer has and a friend lending a GPU usually doesn't. A file to download and run asks nothing of the machine.
    - **Weighed:**
      - the .NET tool alone: one way to keep working, but only for people with .NET;
      - each plugin's native engine inside the worker: a CUDA build of stable-diffusion.cpp, with NVIDIA's runtime, comes to almost 1 GB on Windows, over nuget.org's limit of 250 MB a package, and tAIverns would ship NVIDIA's libraries itself. The engines stay outside the build (decision 41);
      - trimming the executable, which takes it from about 50 MB to 16 MB: the worker and the client read their JSON by reflection, which trimming can break without a word, and the build warns 36 times that it might. It can come once the JSON is source-generated.
    - **Costs accepted:**
      - until signing is paid for, an executable that isn't signed meets Windows SmartScreen's warning, and macOS's Gatekeeper;
      - three ways to ship the worker are three to keep working;
      - the maintainer claims the `@taiverns` scope on npm and the `Taiverns` prefix on nuget.org, and tells both which workflow may publish (DESIGN.md, "CI").

41. **The `stable-diffusion-cpp` plugin's engine is one release of stable-diffusion.cpp, fixed by the plugin, which the peon fetches for its GPU while the person watches** (DESIGN.md, "The peon"). The plugin names one release and the sha256 of each of its builds. The peon picks the build for the machine's GPUs (decision 35), fetches it into a folder in the peon's home, checks it and loads it. In the maintainer's words: "fine lets fix the version for now", and "just make the user experience nice".
    - **The release** is `master-1127-79dc7ca`, the one the existing engine's bindings were written against ("Code to reuse"), so moving the engine into the plugin needs no change to its API.
    - **In the peon's home** (decision 48), in `engines/` there, not in the cache of model files, so that every copy of the worker that shares the home finds it: a second download of the executable, the .NET tool, `dnx`, a build from source. An engine already in `engines/` beside the executable is still found. Settled with the maintainer, who chose it of two ways offered.
      - **It replaced "beside the executable",** in `engines/` there: "stable diffusion should download to where the worker executable is", in the maintainer's words, or the user's local application data where that folder couldn't be written. That had replaced "into its cache".
      - **Why:** once a peon kept its plugins in its home (decision 48), `taiverns worker plugin on`, run from one copy, put the engine beside that copy, where a peon started from another didn't look: it left the plugin off. And the .NET tool, and `dnx`, run from a folder for each version, so each update downloaded the engine again, close to 1 GB for CUDA's.
      - **Weighed:** the engine beside each copy, with the home keeping a list of where each copy put one: the maintainer's first choice kept, but each update of the .NET tool would still download the engine again.
      - **Cost accepted:** copies of different versions share the folder, so installing a release no longer takes the plugin's other releases away: another copy may still load them. They stay until someone deletes them.
    - **Always asked, with its size:** "always ask about download and show size", in the maintainer's words. The command line asks every time, and says how big it is; the peon's page can say yes instead; `--yes` says it ahead, for scripts. Without a terminal it never asks there. Since decision 48, turning a plugin on, on the page or with `taiverns worker plugin on`, asks once, for the plugin and its engine, with the engine's size.
    - **CUDA by default** for an NVIDIA GPU ("default to cuda"), with Vulkan's build offered instead: CUDA's comes with NVIDIA's runtime, about 930 MB against Vulkan's 30 MB. Of several CUDA builds, the newest that the GPU's driver and card run (decision 53).
    - **The watchdog gets it,** before it starts the peon, so that a crash never asks again; the peon loads it, so that a native engine never loads into the watchdog.
    - **Why one release:** stable-diffusion.cpp has no stable release. It publishes one for every commit to its main branch, several a day, none marked stable, and its C API changes often: its header changed three times in the week to 2026-12-07, and some of the changes rewrote it. The plugin calls that API directly, so it works with the release it was written for.
    - **What it publishes fits:** each release has builds for Windows (CPU, Vulkan, CUDA 12 with its runtime apart, ROCm), Linux (CPU, Vulkan, ROCm) and macOS on Apple silicon, each with the library the plugin loads.
    - **The person sees it happen.** The command line is the main way: it says which GPU it found, which build it chose and why, how big it is, and how the download goes. The peon's page shows the same, and lets the person start the download there: the first thing on the page that changes what the peon does (decision 37). Since any web page can send a request to localhost, the page's control takes only the page's own requests: its origin, and a token served in the page.
    - **Moving to a newer release:** a scheduled check tries the newest release against the plugin, so that moving to it is a change known to work. It loads the newest release's Windows CPU build, which any runner can run, and shows how the C header changed. The move is a new worker release, like any change to a plugin (decision 21).
    - **A build of one's own** can be given instead, such as CUDA on Linux, which stable-diffusion.cpp doesn't publish, at the person's own risk. On Linux it is often the only way: that release's CPU and Vulkan builds for Linux are built on Ubuntu 26.04 and need glibc 2.43, newer than most Linux systems have, and the peon says so when they don't load.
    - **Weighed:**
      - the engine inside the worker (decision 40);
      - the person downloading it by hand: nine builds to choose from by GPU, and a release that doesn't match the plugin crashes the peon;
      - the newest release, as "the latest stable": there is no stable one, and the next could break the plugin with nothing changed on tAIverns' side;
      - asking the person for a version: which one works is for the plugin's code to say, not for them;
      - the engine in the cache of model files, by its hash like a model's: the maintainer chose a folder of its own, beside the executable, and later in the peon's home;
      - downloading without asking, or asking only on the page: the maintainer wants it asked every time, with its size;
      - Vulkan by default, being 30 times smaller and running on every GPU: the maintainer chose CUDA, NVIDIA's own, and Vulkan is offered beside it.
    - **Open:** whether the API, since it was rewritten in November, mostly grows rather than breaks, so that the plugin could take "this release or newer". To check at step 1c.
42. **A peon uses the model files its machine already has, found by their hash in folders it is given; and the `stable-diffusion-cpp` plugin reads images with StbImageSharp and writes its PNGs itself** (DESIGN.md, "The peon's cache" and "The first plugins"). Settled at step 1c, when the plugin first ran a model.
    - **Files the machine has.** Step 1c of the plan first said the plugin would take "the model's path in the peon's local config". That was written before step 2 made a model a version of files by hash (decisions 28 and 32): a quest names its model version's files by sha256, and the peon fetches them into its cache. A path per model in the config would name models a second way, outside the tAIvern, which the server and the innkeeper couldn't see. So the config names folders instead (`--models`), and a file there stands in for a download of the same sha256. The model is added to the tAIvern like any other, by hash, with a URL or a copy in its store for the peons that lack it. This replaced the model's path in the peon's local config.
      - **Hashed once, and only when needed:** only files of the size the peon needs are hashed, when it first needs one; an index of path, size, last write time and sha256, in the cache's folder, spares the next run. A file that changed is hashed again.
      - **The person's files:** never moved, changed or deleted, and not counted against the cache's budget.
      - **Weighed:**
        - a path per model in the peon's config, as first planned: a second way of naming a model, which the tAIvern wouldn't know;
        - uploading the files to the tAIvern's store (`taiverns model add-local`) and letting the peon download them into its cache: it works, but copies tens of GB onto the same disk, through the store;
        - hard links from the cache to the files: only on the same volume, and editing the person's file would change the cache's too;
        - hashing every file in the folders when the peon starts: minutes of reading for files no quest may need.
    - **Images.** The plugin reads a quest's images with StbImageSharp, a C# port of stb_image in managed code (MIT, or public domain), and writes the loot as a PNG with a short encoder of its own, so that the pixels are exactly the engine's and the engine's record of how the image was made goes into the PNG's text.
      - **Weighed:**
        - SkiaSharp: a native library for each platform, beside the engine's, for two calls;
        - ImageSharp: its licence asks bigger companies for a paid one, which tAIverns, MIT for anyone, shouldn't pass on to those who use it;
        - StbImageWriteSharp, to write: its package carries no licence.
43. **The repository is laid out by role, then by language: `server/`, `clients/` and `workers/`** (DESIGN.md, "The repository"). Settled with the maintainer.
    - **The layout:** `server/` holds what runs on Cloudflare: `api/`, the Cloudflare Worker; `dashboard/`, which it serves; and `shared/`, the TypeScript types of its API. `clients/` holds what quest givers use (`npm/`, `dotnet/`), and `workers/` what peons run (`dotnet/`, with its tests). The .NET solution and `Directory.Build.props` stay at the top, since one build covers the .NET client and the worker.
    - **It replaces** one folder per toolchain: `server/`; `dotnet/`, with the client, the worker and their tests; and `npm/`, with the shared types, the client and the dashboard.
    - **Why:**
      - a part is found by what it is, not by what builds it: in `npm/`, the dashboard, which is deployed with the server, sat beside the client, which is published, and nothing in the folders said which was which;
      - each role can gain a language without moving the others: a peon in another language goes in `workers/`, a client in another language in `clients/`;
      - CI's rules and the release's filters follow the roles (`scripts/ci/plan.mjs`, `scripts/ci/versions.mjs`): a change in `server/` publishes no client, unless it is to the shared types the npm client bundles.
    - **The shared types belong to the server** (`server/shared`), since the server's code is the reference for the protocol (decision 20). The npm client's build bundles them, and a change to them releases it.
    - **.NET stays one side of the release** (decision 40): the client and the worker are released together, with one version, kept in `clients/dotnet/version.txt`, since the worker is built on the client.
    - **Workers Builds' deploy command names the server's workspace,** `npm run deploy -w @taiverns/server`, rather than its folder, so that moving the folder doesn't break the deploy.
    - **Weighed:**
      - `workers/rust/` ahead of time: an empty folder for a peon nobody is writing; it comes with the first code in it;
      - the dashboard at the top: it is part of the server, served by the same Cloudflare Worker and deployed with it;
      - the shared types at the top, or in `clients/npm/`: neither owns the protocol, and the server's code and the dashboard use them too;
      - the .NET client and the worker in one folder, as before: the client is what quest givers take and the worker what peons run; they share the solution at the top, not a folder;
      - a release of its own for each of the .NET client and the worker: two versions to keep in step for packages built from one solution, the one built on the other.
44. **Deleting a user erases nothing, and an admin can restore them** (DESIGN.md, "The server"). A deleted user is marked deleted: their keys stop working, and the tAIverns they own close to everyone but admins, until an admin restores them, which brings all of it back as it was. An admin deletes any user, on the Users page; a user deletes their own account with their account key, on their Keys page; only an admin restores. Settled with the maintainer, who asked for the soft delete and the restore.
    - **What closes, and what stays:**
      - every key of the user's stops working, and their peons' connections are closed. A key revoked on its own stays revoked after a restore;
      - the tAIverns they own close: only admins reach them, and every peon's connection to them is closed, other users' peons too. Their quests, models and store stay on their boards;
      - they stay a member of others' tAIverns, which stay open, shown there as deleted. Their quests there stay, as a revoked key's do;
      - nobody gives a deleted user a key, a tAIvern or a membership, and their join links and the pairings they approved give no peon.
    - **Restoring** clears the mark. A peon tries its connection again every few seconds, so a restored user's peons come back by themselves.
    - **Why:**
      - every quest is recorded well enough to replay it (decision 9), and a user's quests and models in others' tAIverns name their account: erasing it would leave bare ids there;
      - a deletion made by mistake, or a user who comes back, costs one click to undo;
      - the server had no way to delete a user at all, and the maintainer couldn't remove the users they had made.
    - **Weighed:**
      - erasing the account and its keys: old quests elsewhere keep only bare ids, and nothing can be undone;
      - closing a deleted owner's tAIverns for good, wiping their boards: it erases their record, can't be undone, and the server has no way yet to close a tAIvern;
      - refusing to delete a user while they own a tAIvern, until it is closed or handed over: neither exists, so most users couldn't be deleted;
      - handing a deleted owner's tAIverns to another user: a tAIvern would stay connected to the old owner's bucket, with their key (decision 36);
      - admins alone deleting users, with a user deleting their own account left for signing in: the maintainer chose to let users delete their own too.
    - **Costs accepted:** a deleted user's data stays on the server, and others' tAIverns go on listing them as members until their owners remove them. Erasing a user for good is open (DESIGN.md, open questions).
45. **Users sign in with their email and a password, an admin is a user with the admin role, and the first admin is whoever sets a new server up** (DESIGN.md, "The API"). The maintainer asked for "normal users with roles", as in any other app: an admin shown in the list of users, users with emails, and signing in with an email and a password. The details below follow from that.
    - **Each user has a name, an email and one role,** `user` or `admin`. The email is theirs alone, kept in lower case, and is what they sign in with. An admin sets roles, and an admin or the user changes their name and email.
    - **The password is one of the user's account keys.** In the maintainer's words, "user key is essentially password": signing in (`POST /sign-in`) checks that the key is an account key of the user with that email, and the dashboard then calls with it, as before. A user made by an admin gets their first account key, shown once, to be given to them; a user makes a new one on their Keys page to change it, and revokes the old.
    - **An admin's account key also does what an admin does:** makes users and sets their roles, and does what an owner can in every tAIvern. Opening a tAIvern, an admin owns it unless they name another user. An admin's quest givers' and peons' keys stay a user's: a project's key or a machine's reaches no further because its owner is an admin.
    - **The first admin is whoever sets a new server up** (`POST /setup`), with a name and an email, and gets their password then: "whoever types the email first gets to be the admin". It is open while no admin can sign in (none who isn't deleted, with an email and an account key not revoked), and the server refuses whatever would leave none: making the last such admin a user, deleting them, or revoking their last account key. Otherwise anyone could set the server up again.
    - **A deleted admin is deleted like any user** (decision 44), and another admin restores them.
    - **It replaces** the admin key, the Cloudflare Worker's secret `ADMIN_KEY`, which belonged to no user, and signing in with a key alone. Before that, admin was a role of keys, and admin keys made in accounts acted for no account.
      - Signing in with the admin key, the maintainer still couldn't open a tAIvern of their own: it owned nothing, and making themselves a second user, an admin, and signing in again with that user's key was a step too many.
      - From an older directory: a key made with the admin role became its account's account key, and its user an admin. Users made before emails have none, and sign in once an admin gives them one; a server whose admins have no email waits to be set up.
    - **Why:** whoever runs a server uses it too. One person is one user, who signs in the way every other app has them do, rather than an overseer apart from the users with a key of the server's.
    - **Weighed:**
      - the admin key kept, as the account key of an admin user made on its first use: still a secret to set on every server, for what setting the server up does, and the maintainer chose to drop it;
      - an `ADMIN_EMAIL` secret naming the first admin: one more secret to set before anyone signs in; the maintainer chose whoever comes first;
      - passwords users choose: the server finds a key by a fast hash of its secret, which suits only long random keys, and two users choosing one password would collide. A chosen password needs a slow hash and sessions of its own, which are left for later (DESIGN.md, open questions);
      - an admin key made in an admin's account, beside their account key: two keys for one person, and every check would ask both what the key is and whose it is;
      - a set of roles, for roles to come: one role covers user and admin, and a set can replace it when a role comes that isn't a step up from another.
    - **Costs accepted:**
      - a new server can be set up by whoever finds it first, so its owner sets it up as soon as it is deployed;
      - the password is a long key, which a browser or a password manager keeps rather than a person remembering it;
      - the dashboard sends it with every call, as it did the key, and the server doesn't limit wrong guesses, which a random key of that length makes hopeless anyway.
46. **The peon's Docker image is published to GitHub's registry, made from the Linux executables; a container keeps what the peon keeps in one volume and gets its key as any machine does, and its page is published to the host's localhost alone, with no key** (DESIGN.md, "The peon in Docker"). Settled with the maintainer when the image was built, as the third way to get the peon (decision 40) and the fourth on the dashboard.
    - **GitHub's registry,** as `ghcr.io/<the repository's owner>/taiverns/worker`, for linux/amd64 and linux/arm64, tagged with each .NET release's version and `latest`. The release pushes it with the run's own token.
      - **Why:** CI holds no lasting key to any registry (decisions 26 and 40), and GitHub's registry takes the run's own; nothing is claimed or set up beforehand. The name still ends in `taiverns/worker`.
      - **Weighed:** Docker Hub, where the name is `taiverns/worker` itself: it needs the namespace `taiverns` there, and a Docker Hub token kept as a GitHub secret, the first lasting key CI would hold. Both registries at once.
    - **From the executables, on Ubuntu 26.04.** The image takes the single-file executable each .NET release makes for Linux, so a container runs the very file the release attaches, built once. Ubuntu 26.04, for its C library: the Linux builds of stable-diffusion.cpp need glibc 2.43 (decision 41). Beside it: OpenMP's runtime, which those builds link to, the Vulkan loader, Mesa's Vulkan drivers for AMD's and Intel's GPUs, and the two X libraries NVIDIA's Vulkan driver links to.
      - **Weighed:**
        - the `aspnet` image, as decision 37 had planned: the executable carries the runtimes already, and Debian's C library under it is older than the engine's builds need;
        - building the worker in the Dockerfile with the .NET SDK: a second build of what the release builds anyway, and for arm64 under emulation;
        - leaving Mesa's drivers out: the image goes from about 480 MB to about 150 MB unpacked, but a container wouldn't see AMD's or Intel's GPUs.
    - **One volume, `/data`, for everything the peon keeps:** its key, its model cache and its engines. The image makes the local application data `/data`, which holds the peon's home, engines and all (decision 41). This replaced a link from the engines' folder beside the executable, `/app/engines`, into the volume, which the engines in the peon's home made needless.
      - **Why:** in the maintainer's words, it "should work no different than running it in other ways": a join link or pairing gets the key, which is kept, in the volume this time, and the dashboard's commands for them work in Docker too. `--key` or `TAIVERNS_KEY` still starts a container without a volume.
      - **Weighed:** `--key` alone, with volumes for the cache and the engines: the lasting key copied to the machine, which decision 38 moved away from.
    - **The peon's page, with no key.** In the image it listens on every address of the container (`--ui-address`, or `TAIVERNS_UI_ADDRESS`, `0.0.0.0`), since a port Docker forwards reaches the container's own address, never its localhost. The command publishes it to the host's localhost alone (`-p 127.0.0.1:8790:8790`), so that only the machine itself reaches it, as with every other peon. It still answers only requests addressed to localhost. Settles the open question "The peon's page in a container".
      - **Why:** the maintainer asked why a key, when the page needs none on their own machine: the port forwarded to the host's localhost is enough.
      - **Weighed:** a key for the page, printed in the log with its address, as Jupyter does, against a port published to every address by mistake; the page off in the image.
      - **Costs accepted:** a port published to every address (`-p 8790:8790`) puts the page on the network. A browser there that names the machine is refused, but not a program that says it is addressed to localhost, and the page shows quests' inputs. Other containers on the same Docker network reach it too, as other programs on a machine reach its localhost.
    - **The dashboard's command** runs the image in the foreground, as the other ways run the peon, with the GPU chosen, the volume, the page's port, and `-h $(hostname)`, so that the peon's key is named after the machine rather than the container's id. A server on the machine's localhost, as in development, is `host.docker.internal` from inside the container, and the command says so.
    - **GPUs:** NVIDIA's through the NVIDIA Container Toolkit (`--gpus all`), which the image asks for NVML, CUDA and Vulkan; AMD's and Intel's as their devices (`--device /dev/dri`), on Linux. stable-diffusion.cpp publishes no CUDA build for Linux, so in a container its Vulkan build runs on NVIDIA's GPU, or a CUDA build of one's own.
    - **Costs accepted:**
      - a fourth way to keep working, beside three (decision 40);
      - an image of about 480 MB unpacked, most of it Mesa's drivers;
      - Docker Desktop on Windows hands a container NVIDIA's GPU for CUDA alone, so the image's engine runs on the CPU there: on Windows, the executable is the way, and the dashboard says so.
47. **A quest giver connects with one value, a connection string: a URL with the key as its user, `https://<key>@taiverns.example/pools/<pool>`, kept in the environment variable `TAIVERNS_URL`** (DESIGN.md, "The clients"). The dashboard shows it whole when it makes a quest giver key, with one button to copy it. `new TaivernsClient()` reads it from `TAIVERNS_URL` in both clients, and `new TaivernsClient(connectionString)` takes it given. In the maintainer's words, the clients were "unusable as it is: needs 3 env vars to use client - it needs to be 1 - connection string like". Settled with the maintainer.
    - **It replaces** three values, each copied apart from the dashboard: the server's address, the tAIvern's id and the key, given to `new TaivernsClient(server, pool, key)`. That constructor stays, for a project that keeps them apart, so nothing breaks and neither client's version moves.
    - **Why a URL:** it is the shape developers already keep in one variable and treat as a secret, as `DATABASE_URL`, `REDIS_URL` or an error tracker's DSN (`https://<key>@host/<project>`). It is one token, which pastes unquoted into a shell, a `.env` file, `docker run -e` or a CI secret: a key's characters need no escaping in a URL's user part, nor does a pool's id in its path. The path is the tAIvern's own address in the API.
    - **Strict, and the same in both clients:** http or https, a key and a pool of the characters a URL needs no escaping for, a host and a port, and the path `/pools/<pool>`; no password, query, fragment or percent-escape. Both check it with the same pattern, not their platforms' URL parsers, which differ at the edges: .NET decodes a percent-escape in the user part, and Node keeps it. TypeScript's make and read are one piece of code in `server/shared`, which the dashboard makes the string with and `@taiverns/client` reads it with; `Taiverns.Client` has its own, tested with the same strings.
    - **`TAIVERNS_URL`, the maintainer's choice of name,** over `TAIVERNS` and `TAIVERNS_CONNECTION`, which were offered. The contract tests and the server's scripts read `TAIVERNS_URL` for a server already running; that became `TAIVERNS_TEST_SERVER`, everywhere it was read (the contract tests of both clients, `walkthrough`, `demo`, the dashboard's dev server), so that the name means one thing.
    - **Weighed:**
      - `Server=https://taiverns.example;Pool=…;Key=…`, as .NET's database and Azure's connection strings are: plainly config rather than a link, with room for more fields, but its `;` ends a command in a shell, so it must be quoted everywhere, and each language would need a parser of its own to the same rules;
      - a scheme of tAIverns' own, `taiverns://<key>@host/<pool>` with `taiverns+http://` for a server on plain http: not a link to a browser or a chat, but a rule to invent for TLS, and the two platforms parse an unknown scheme differently;
      - the key in the URL's fragment, as a join link's code is (decision 38): a browser that opens it never sends the key, but a connection string is for a program, not a browser, and the fragment holds the same secret.
    - **The worker is unchanged.** `taiverns worker --server … --key … --pool …` stays as it is: a peon's key serves several tAIverns, `--pool` once for each, which one string naming one tAIvern doesn't fit, and since decision 38 a peon gets its key from a join link or by pairing, so the script form is the rare way. Since decision 60, `--pool` no longer chooses a peon's tAIverns: it serves those its key has joined, which it learns from the server.
    - **Costs accepted:**
      - it looks like a link, so a chat turns it into one, and a browser that opens it keeps it, key and all, in its history. Decision 38 turned down a peon's lasting key in a link for that reason; this string goes from the dashboard to a project's environment or secret store, where the bare key went before;
      - programs log URLs more readily than other settings. The clients never send the URL as given, nor repeat it in an error: Node's `fetch`, handed a URL with a user part, refuses it and prints it whole in its error.

48. **A peon keeps the plugins it turns on, and its page and its command line show what it lacks to take its tAIverns' waiting quests, and get it: plugins, their engines and models, each with its size and a yes** (DESIGN.md, "The peon's setup"). The maintainer found that nobody could use a peon: started from a join link or by pairing, it turned on no plugin unless `--plugin` was given at every start, and nothing said what to do. In their words: "human cannot use peon it starts with no plugins and no human can figure out what to do". Settled with the maintainer.
    - **The choice is kept,** in `plugins.json` in the peon's home, so that `taiverns worker` alone starts the plugins chosen before. The page and `taiverns worker plugin on|off` change it; `--plugin` turns on exactly the plugins it names, and keeps that. With nothing kept, the first start asks at the terminal and on the page at once, and `--yes` turns on every plugin that can run here.
      - **A file of its own,** beside `worker.json`, not in it: joining or pairing again replaces what `worker.json` holds, and the key and the plugins change for different reasons.
      - **Weighed:**
        - the plugins in `worker.json`: one file, but joining again would forget them;
        - a config file the person writes: they would still have to know what to write in it;
        - every plugin that can run here, on by default: a plugin's engine can be close to a gigabyte, which decision 41 asks a yes for.
    - **What it lacks, read from the queue.** The peon reads what its tAIverns' waiting quests need with its own key, `GET /pools/{pool}/queue`: each quest's kind, model version, requirements, priority and why it waits. It matches them against its plugins, their engines, its machine and its cache, and says what is missing, what it can get itself first, each with the action and its size. In the maintainer's words: "peon joins a taivern which give it access to quests", and "quests have requirements why can't we read that?"
      - **Not against decision 3:** the server says only what each quest asked for, as its board already does; the peon, which knows its plugins, does the matching. A new kind of AI work still changes nothing on the server.
      - **Not against "a tAIvern's work stays in it":** only a peon that has joined the tAIvern reads it, and that peon would take those quests, input and all. It reads less: no input, no files, not who posted it.
      - **Weighed:**
        - the board, `GET /pools/{pool}/board`, which the dashboard reads: it is for account keys, and carries the other peons and the latest quests to end, more than a peon needs;
        - the tAIvern's models alone: the person would see every model, but not which ones the waiting quests need, nor that a plugin is off;
        - the server working out what a peon lacks: it knows only the plugins a peon turned on, not those built in but off, nor the engines and the machine as the peon sees them.
    - **A model, too, comes only with a yes,** changed from a peon downloading the model of a quest it took by itself, where fetching ahead only saved the wait (DESIGN.md, "The innkeeper", "The peon's cache"). A peon says when it registers whether it downloads models by itself (`downloadsModels`); one that doesn't is offered only quests whose model files it has, and takes the others once the model is fetched ahead: on its page, at its start, which asks at the terminal about the models the waiting quests need, each with its size, or with `taiverns worker model fetch`. `--yes` lets it download them as before, for a machine left alone. In the maintainer's words: "cli doesnt ask to download a model". Settled with the maintainer.
      - **Weighed:**
        - a peon downloading a quest's model by itself, as before: a model of 16 GB came down unasked;
        - asking at the start, but downloading a model that was skipped once its quest came: the same, a little later;
        - a yes kept for each model version, so that a model the cache evicted comes back by itself: more to keep, for a case the cache's budget makes rare.
      - **Such a quest says it waits as for a busy peon,** for now: a reason of its own would make the .NET clients before 0.3 throw on reading the quest. The clients now read a reason they don't know, so a true one can come once the projects use them (DESIGN.md, "Open questions"). Settled with the maintainer.
    - **The quests, in sight.** The peon's page has a Quests tab: the quests waiting in its tAIverns, grouped by what they need, those it can take first, then those that need a plugin or a model on it, with the button that gets it, then those that wait for their quest giver, and last those that can't run here, with what the machine has where it falls short. Each start says the same in the console, and the page and the console name each tAIvern. In the maintainer's words: "i need to see what potential quests there are / which ones i can do and which ones need some models and or plugins / and from there i should be able to start download / also if a model wont work on my machine due to vram or some other constraint i should see that in peon too". Before, a quest waiting for its quest giver said only that, which hid the model it lacked: the start didn't ask about the model, and the page showed no quest to take.
      - **Weighed:**
        - the quests on the Setup tab, as before: a person looking for what waits found the plugins first;
        - naming the quest giver a quest waits for: the queue tells a peon what a quest needs, never who posted it, so that a peon learns nothing of a tAIvern's projects beyond their quests' needs.
    - **A change applies once the peon is idle.** The watchdog follows `plugins.json`. When the plugins on change, it asks the peon to end once its quest in hand is done, with the line `drain` on the peon's standard input, and starts it again with them at once, counting no crash. The peon takes no new quest meanwhile.
      - **Why a restart:** the watchdog names the plugins to the peon as it starts, after getting their engines ready (decision 41), and a native engine, once loaded, stays in the peon's process.
      - **Weighed:**
        - turning plugins on and off inside the running peon: every plugin would have to load and unload cleanly while the peon runs, and a native engine can't be unloaded for sure;
        - applying it only at the next start: the person would have to stop the peon and start it again, which is what they couldn't figure out;
        - restarting at once: the quest in hand would be lost, and come back only when its lease ran out.
    - **The same on the page and the command line:** the page's Setup tab, and `taiverns worker plugins`, `plugin on|off`, `models` and `model fetch`, with the same sizes, the same questions and `--yes`. A first start with no plugin on opens the page on Setup, which says what to do.
    - **Fetching a model ahead** downloads its files by hash into the peon's cache, as a quest would (decision 32), so that the first quest doesn't wait for them. The watchdog and the peon share the cache: a lock beside each file being downloaded, and making room passes over a file another holds open. The peon tells its tAIverns again what its cache holds when it changes.
    - **The peon's home,** `taiverns` in the user's local application data as before, can be another folder, `TAIVERNS_HOME`: for a second peon on one machine, or one tried apart from the machine's own. Every copy of the worker that shares a home shares what it keeps, the plugins' engines included (decision 41).
    - **It changes decisions 37, 38 and 41:** the page no longer only shows (37); what the peon keeps is kept in its home, the plugins apart from the key (38); and turning a plugin on asks once, for the plugin and its engine (41).
    - **Costs accepted:**
      - a peon's key reads what its tAIverns' waiting quests need, beyond the quests it is offered;
      - a peon starts again when its plugins change, and the change waits for the quest in hand;
      - the watchdog reads the tAIverns and fills the cache, as well as watching the peon.

49. **Every stage a plugin reports reaches the quest giver, in order, each with the last progress reported in it; the steps within a stage still go with the heartbeat** (DESIGN.md, "A quest's life"). The peon keeps, until it is sent, the last report of each stage, in order. A report that begins another stage goes at once, in a heartbeat of its own, and before the peon reports a quest's end, over HTTP, it sends what is left over its WebSocket. What a closed WebSocket couldn't take goes once it is open again.
    - **It replaces** progress carried by the heartbeat alone, every few seconds, and only the latest report. A stage that began and ended between two heartbeats never reached the quest giver, nor did a stage's last step unless a heartbeat came after it, and a quest quicker than a heartbeat said nothing at all. The first real quest showed it: the quest giver of a 4-step image edit heard of loading, preparing and decoding, but not of sampling, and of no step.
    - **Why a heartbeat sent early,** rather than a message of its own: the server already passes on every heartbeat's progress, and the clients every progress event, so only the peon changes, and peons and servers of any age keep working together.
    - **Weighed:**
      - every report sent at once: a plugin may report every step or every token, and each message costs the tAIvern's Durable Object a write and the quest giver a message;
      - a heartbeat carrying every stage since the one before, as a list: the server and both clients would change, and the stages would still come late, in bursts;
      - more frequent heartbeats: more messages from every peon, busy or not, and a short stage could still fall between two.
    - **Costs accepted:** two messages at most for each change of stage. A plugin that changed stage at every step would send a message for each, so a stage is a part of the work, and `IJobContext.Report` says so.

50. **The `stable-diffusion-cpp` plugin applies LoRAs that a quest sends as its own files, named in its input by sha256, to that quest's image alone** (DESIGN.md, "The first plugins"). An `image.generate` or `image.edit` quest's input may give `loras: [{ "file": "<sha256>", "strength": 0.8 }]`; each LoRA is one of the quest's files, and the others are its images.
    - **Why:** the plugin's input had no LoRAs, so a project that uses them had to run those passes itself, outside tAIverns, on whatever GPU it had.
    - **As the quest's files, by hash.** A LoRA is chosen for each quest, not for each model. A quest's files already come to the peon like this, and the peon keeps them by sha256 across quests, so a LoRA used again isn't fetched again.
      - **Weighed:** LoRAs as files of the model version, under a role of their own. The tAIvern would know them, and the innkeeper could prefer a peon that has them, but every mix of LoRAs and strengths would be a version of its own, and the model would be loaded with them in it, which the next quest mustn't get.
      - **Weighed:** a LoRA named by a file name the peon looks up in a folder of its own, as stable-diffusion.cpp's command line does (`--lora-model-dir`, and `<lora:name:1>` in the prompt): a second way of naming files, outside the tAIvern, which decision 42 turned down for models.
    - **For each image, never in the loaded model.** The plugin gives the LoRAs to the engine with each image, through its `loras` option. The engine merges a LoRA into the weights it changes (for quantized or offloaded weights, it applies it as it runs), and when the next image asks for other LoRAs or none, it reads those weights again from the model's files. The quest after one with a LoRA gets the model as it was loaded, pixel for pixel, and the model isn't loaded again.
      - **Weighed:** the engine's `at_runtime` mode for every LoRA, which never touches the weights: slower images, and pictures that differ a little from those of the engine's own programs, which merge by default.
    - **Strength from -2 to 2, or 1, as trained, when not given.** A strength outside it, a LoRA that isn't one of the quest's files, or one named twice fails the quest for good as invalid input: it would fail the same on every peon.
    - **The record** keeps each LoRA's sha256 and strength with the quest's other settings, so that the quest can be made again (decision 9).
    - **Costs accepted:**
      - a LoRA is an input like any other: with no store, its quest giver keeps it until its quests end (decision 34);
      - a peon whose plugin predates LoRAs refuses `loras` for good, as a setting it doesn't know, so a model version meant for quests with LoRAs names, as its plugin's version, one that takes them (decision 29).

51. **A quest giver's key lists its own account's quests, by state; and a queued quest whose input files only its quest giver has is cancelled once that quest giver has been away for the quest's time: its own, else its tAIvern's, else an hour** (DESIGN.md, "A quest's life" and "The clients"). The maintainer hit both at once: a quest giver crashed, the quest it had posted waited for hours for files that only it had, and only the dashboard could find the quest and cancel it. Settled with the maintainer.
    - **It replaces:**
      - `GET /pools/{pool}/jobs` for account keys alone (decision 23). A quest giver's key now lists its own account's quests there, the same quests `GET /pools/{pool}/jobs/{id}` already let it read, and `state` picks those still open. Both clients page through them (`ListAsync`, `list`), so a project that starts again finds what it left, and follows or cancels it.
      - A queued quest waiting for ever for a quest giver that had gone with its files (decision 34).
    - **Who sets the time:** the quest giver, for a quest, when it posts it (`clientAwaySeconds`); the tAIvern's owner, for the quests that set none, on the dashboard's Settings tab (`PATCH /pools/{pool}/settings`, the tAIvern's first setting, kept with its board); and the server, an hour, where neither does. From a minute to a week. The quest giver alone knows whether it comes back: one that restarts in seconds can say a few minutes, one whose machine sleeps through the night a day. The owner knows the tAIvern's habits as a whole.
      - **Weighed:** the quest giver alone, which leaves the owner no say over quests that hold places in their tAIvern's line; the tAIvern alone, which the owner sets without knowing each project; one time fixed by the server, wrong for a project that is away on purpose.
    - **An hour by default:** long enough for a quest giver to be restarted, or for a machine to come back from sleep; short enough that a quest nobody will serve doesn't hold its place in line through a working day.
    - **It ends as cancelled, and says why.** The quest giver didn't fail, nor did the quest's work: it was left, and nobody will run it. The cancel carries a reason in the quest's `error`, which a cancel by a person leaves null: the server's code `clientAway`, not worth another try, and a message that says the quest giver went with the only copy of its input files. Both clients put it in the failure they throw (`JobFailedException`, `JobFailedError`), and the dashboard shows it on the quest's page.
      - **Older clients** say only that the quest was cancelled, but still read the reason in the quest's `error`: they read any code as the string it is, and the field was always there.
      - **Weighed:** ending it as `failed` with the code `clientAway`, which every client already shows; a field of its own for a cancel's reason, which older clients would ignore whole.
    - **The time** runs from the post, or from when the last client serving the quest went, stops while one serves it again, and is dropped when the files reach the store. A quest a peon holds is left to that peon; once it is back on the board, past its time and with its quest giver still away, it is cancelled. While the time runs, the quest says until when it waits (`waiting.until`), which an older client ignores. A change to the tAIvern's setting counts for times that start after it.

52. **The `onnx` plugin runs ONNX models in the peon's process, through ONNX Runtime's .NET API, whose native library is a pinned engine, as stable-diffusion.cpp is; its first kind, `image.matte`, makes a matte as the maintainer's own matting code makes it** (DESIGN.md, "The first plugins" and "Getting the engine"). A project mattes its pictures with ONNX Runtime on its own GPU, outside tAIverns, and image-to-3D models on ONNX Runtime are to follow.
    - **The .NET API in the worker, the native library as the engine** (decisions 21 and 41). The worker carries `Microsoft.ML.OnnxRuntime.Managed`, at the release's version, which holds no native library; the plugin hands it the library in the engine's folder, by its path, before anything of it loads.
      - **Weighed:** the NuGet packages with the native library inside, `Microsoft.ML.OnnxRuntime` or its CUDA build. Every copy of the worker would carry ONNX Runtime, some 300 MB for CUDA's without NVIDIA's libraries, whether or not its machine turns the plugin on, and the build couldn't be chosen for the machine.
    - **A build for each system, GPU and processor ONNX Runtime publishes one for, and the peon takes the one that runs on it.** A plugin lists each build its upstream publishes, and the peon chooses among them (decision 41), so that each machine downloads what works on it. Settled with the maintainer: "each OS and / or gpu / architecture should just download what works for them", in their words.
      - **It replaces** CUDA's build on Windows alone, with the CPU's everywhere else, Linux included, which the maintainer had settled first: NVIDIA publishes its Linux libraries as tars compressed with xz, which .NET doesn't unpack.
      - **CUDA 13's and CUDA 12's,** for an NVIDIA GPU, on Windows and Linux on x64: ONNX Runtime's own, with NVIDIA's libraries beside it, since ONNX Runtime's GPU builds carry none of them: some 1.35 GB in all for CUDA 13's, and 1.65 to 1.8 GB for CUDA 12's.
        - **On Windows,** NVIDIA's own archives of the CUDA runtime, cuBLAS, cuFFT and cuDNN 9. For CUDA 12, ONNX Runtime's NuGet package, rather than the release's zip on GitHub, which carries the debug symbols too; for CUDA 13, that zip, since ONNX Runtime publishes its CUDA 13 builds there alone. CUDA 13's there has no CUDA runtime beside it: ONNX Runtime's CUDA provider and NVIDIA's libraries for CUDA 13 on Windows each carry their own, and none asks for it by name, as CUDA 12's provider does.
        - **On Linux,** the release's tar on GitHub; and NVIDIA's packages of the same libraries for Python, wheels, which are zips, with cuRAND, which ONNX Runtime's CUDA provider needs there. The provider looks for NVIDIA's libraries by name only where the system looks, so the plugin loads them first, by path, from the build's folder.
        - **NVRTC, with each:** cuDNN compiles some of its engines with it as it runs, and looks for it by name. Without it, cuDNN says, eight times on each convolutional network it loads, that it can't find it, and searches only its other engines. ONNX Runtime's own package for Python asks for NVRTC with NVIDIA's other libraries. On Windows too, it comes from NVIDIA's package for Python: some 77 MB, where NVIDIA's archive is 300 MB; on Linux some 90 MB. A build that gains an archive downloads only that one (DESIGN.md, "Getting the engine"), so a peon that has the build already downloads only NVRTC.
          - **What it changes, measured** on a desktop NVIDIA GPU with CUDA 13's build: the warning goes; a detection network (convolutional) and an embedding network (a vision transformer) run at the same speed with it as without; and the convolutional one's first run after loading takes some 0.4 s longer, while cuDNN compiles. So it is there for a build as ONNX Runtime ships it, with cuDNN's engines all within reach of networks other than those measured, and for a log free of a warning on every model.
          - **It replaces** the builds without NVRTC, which left it out by oversight, not by choice: a peon's log showed cuDNN looking for it.
          - **Weighed:** leaving it out: no download, and no slower first run, but the warning on every model a peon loads, and a build unlike the one ONNX Runtime ships.
        - **NVIDIA's libraries for CUDA 13's are CUDA 13.0's, which ONNX Runtime built them with,** and cuDNN 9.14, which it built with too; CUDA 12's are 12.9's, the last of CUDA 12, for a build made with 12.8, and the same cuDNN. Any driver for CUDA 13 runs the libraries of any CUDA 13.x, so 13.0's ask nothing more of it than a newer one's would.
      - **CUDA 13's beside CUDA 12's, the peon taking the newest its driver and its card run** (decision 53). Asked for by the maintainer, in their words "Yes, add CUDA 13", as decision 53's principle has it: each machine downloads what works on it.
        - **It replaces** leaving CUDA 13's out, since they run on the same GPUs or fewer, with a newer driver, and one CUDA build was enough to choose: true of the GPUs, but the peon couldn't tell then which CUDA a driver runs. Decision 53 gave it that, and a CUDA build what it needs (`EngineBuild.Cuda`).
        - **What each needs, as built:** a driver for its CUDA, and a card of compute capability 7.5 (Turing) or newer, for both. ONNX Runtime's own code is compiled for 7.5 to 12.0 in its CUDA 13 builds; for 7.5, 8.6 and 8.9, with 9.0's PTX, in its CUDA 12 build for Windows; and for 6.0 to 9.0 in its CUDA 12 build for Linux. cuDNN 9.14 runs on 7.5 and newer only, for CUDA 12 too. Read from ONNX Runtime's packaging pipelines for 1.26.0 and the code in each of its CUDA providers, and from NVIDIA's support matrix for cuDNN 9.14, rather than taken from what CUDA 12 and 13 can compile for.
        - **So CUDA 12's stays for older drivers,** from 525 on, and not for older cards: it runs on none that CUDA 13's doesn't. A card older than Turing gets the CPU's build, and the peon says what each CUDA build needs that it lacks. Before, it got CUDA 12's, whose cuDNN doesn't run on it.
        - **A peon that takes CUDA 13's isn't offered CUDA 12's beside it,** only the CPU's: the chooser offers no older CUDA build where a newer one runs (decision 53); `--engine-build cuda12` still takes it.
        - **Weighed:** NVIDIA's newest CUDA 13 libraries, faster on the newest cards, but not those ONNX Runtime was built and tested with; and an older cuDNN for CUDA 12's on Linux, whose ONNX Runtime code is compiled for Pascal and Volta too: it would run there, with a cuDNN ONNX Runtime wasn't built with.
      - **Core ML's,** on a Mac with Apple silicon: the release's build for it, whose Core ML provider runs a network on the GPU and the Neural Engine, and on the CPU what Core ML doesn't take. Core ML is a backend of the chooser's own, chosen on a Mac where a release has no Metal build, for any plugin that lists one.
      - **The CPU's,** on Windows and Linux, x64 and arm64: the release's own on GitHub, under 80 MB, for every other machine.
      - **Not listed:**
        - DirectML's, for any GPU on Windows: ONNX Runtime put DirectML in sustained engineering, and published it last for 1.24;
        - WebGPU's, ONNX Runtime's provider for any GPU, a library of its own: it can't run the matting networks, one of whose layers splits into 17 outputs where it stops at 16 buffers to a shader, in its first version and its latest alike; and only its first version loads into ONNX Runtime 1.26.
        - So an AMD or Intel GPU gets the CPU's build, for now (DESIGN.md, "Open questions").
    - **The CPU's build is offered beside CUDA's,** as a second answer with its size, CUDA's staying the first (`EngineRelease.CpuOffered`): a network of 1024 pixels square takes some twenty seconds a picture on a desktop's CPU, and a few on a GPU, and its download is a twentieth of CUDA's. Settled with the maintainer. `stable-diffusion-cpp`'s CPU build is still offered only where no GPU's build runs: an image takes minutes there.
    - **A build of several archives, each giving some of its files.** Decision 41's builds were archives unpacked whole into one folder. A build now names, for each of its archives, the files it takes, by patterns: the libraries, flat in the build's folder, where they find each other, and each archive's licence, in a folder of its own. NVIDIA's archives and the NuGet package hold much more (headers, static libraries, other systems' builds), and each its licence under the same name. An archive is a zip, or a tar compressed with gzip, as ONNX Runtime publishes for Linux and macOS: told apart by its first bytes, since a download is kept by its sha256.
    - **The engine apart from the kinds.** Loading ONNX Runtime and running a session are the plugin's; each kind is a task on the model loaded, what it hands the network and makes of what comes out, so that the image-to-3D models to come share the engine.
    - **`image.matte` was ported from the maintainer's own matting code, and checked against it:** a project that matted its pictures with that code gets the same mattes from a peon, within a level of 255 but for a few pixels, and four at most. The steps (DESIGN.md, "The first plugins") are that code's: the picture stretched to the network's square over mid grey with Mitchell's cubic filter, as Skia draws it; ImageNet's normalisation; the network's last output of one plane, through a sigmoid when it gives logits; shrunk back to the picture's size by area.
      - **The stretch is written in the plugin,** to Skia's own arithmetic, rather than taking Skia into the worker, a native library of its own on every system.
      - **A picture's colours are held premultiplied by their alpha to 8 bits before the stretch,** as Skia holds a picture with transparency, and as that code read them. Read as the file holds them, the colours under clear pixels bled into the edge, and the matte there moved by up to a third of its range; held as Skia holds them, a clear pixel is black whatever its file says.
      - **The settings, by who knows them.** The steps are the kind's. What a network was trained with is its model version's, in the defaults: `mean`, `deviation`, the `fill` behind transparent parts and, for a network whose input leaves the size open, `size`. A quest may give `mean`, `deviation` and `fill` for its own pictures. Settled with the maintainer.
      - **A grey PNG of 8 bits at the picture's size:** as that code writes its mattes, for the steps that follow it. **Weighed:** 16 bits, twice the loot.
      - **Snapping the edge, mending the matte and cutting the subject out stay with the quest giver,** as what a project does with a matte (DESIGN.md, "Open questions", "How generic the kinds are").
    - **Costs accepted:**
      - a CUDA build is some 1.25 to 1.7 GB, NVIDIA's libraries most of it;
      - ONNX Runtime's CUDA 12 build for Windows has no code for compute capability 8.0 (the A100), which the peon can't tell from 7.5 and newer: such a card with a driver for CUDA 12 alone takes it, and fails at its first run;
      - an AMD or Intel GPU mattes on the CPU, for want of a provider ONNX Runtime publishes that runs the networks on it;
      - a build for a system the tests don't run on (Windows and Linux on arm64, macOS) is checked by its hash alone, until a peon there loads it, which proves it before it takes a quest;
      - a network whose weights are in a file of their own beside it (`.onnx_data`) couldn't be a model at first: the peon's cache names files by sha256, and ONNX Runtime looks for the weights by the name the network gives. Decision 54 gives a version's files their names, and the plugin a second role, `data`, for those weights;
      - the CUDA 12 builds of stable-diffusion.cpp and ONNX Runtime bring NVIDIA's libraries under the same names, and in one process the first loaded serves both (DESIGN.md, "Open questions"). ONNX Runtime's CUDA 13 build brings its own under other names.

53. **The `trellis-cpp` plugin makes a textured mesh of one picture (`mesh.generate`) with trellis.cpp's own server, which it runs beside the peon, tied to it; from whichever of trellis.cpp's builds runs on the machine** (DESIGN.md, "The first plugins" and "The peon"). trellis.cpp is a port of TRELLIS.2 to ggml, under the MIT licence, with builds published for each release. The plugin names one release, v0.8.1, with each of its builds, as `stable-diffusion-cpp` does (decision 41), and the peon fetches the one for its machine the same way.
    - **Why:** 3D is among the tasks tAIverns is for (goal 4), and a quest giver that wants a mesh of a picture had to run it itself, outside tAIverns, on whatever GPU it had.
    - **A program beside the peon, not in its process.** trellis.cpp publishes no library and no C API: its releases are programs, a command line and a server. Decision 7 allows for this, as its cost "some tools are only programs": the plugin starts the program, and to the peon it looks like any other plugin.
      - **The server, kept up while the model is loaded.** One mesh is a POST of the picture with its settings, and the answer is the GLB, or an error in JSON. It reads the weights at every mesh, stage by stage, so an idle server holds little more of the GPU than its runtime's own context, under a GB; it starts in a second, so a crashed or ended one is simply started again for the next quest.
      - **Its libraries are its own.** In a process of its own, trellis.cpp's ggml and its GPU's runtime meet none of the peon's, which decision 52's costs and DESIGN.md ("Native libraries can clash") warn of in one process.
      - **Weighed:** the command line once per quest: a process and CUDA's start-up for every quest, and failures only as an exit code and printed lines. And trellis.cpp built from source as a library, with a C API of tAIverns' own over it, loaded into the peon: a build of tAIverns' own to keep for each system, and a native crash that ends the peon, where a crashed server only fails its attempt.
      - **Tied to the peon.** The server ends when the peon ends, however it ends, so that none is left holding the GPU, as in the maintainer's own tooling (decision 7, "Prior art"). On Windows a job object of the peon's ends it. On Linux and macOS the system's shell starts it, and beside it a watcher that reads the shell's input, a pipe from the peon that the peon never writes to: the system closes the pipe when the peon ends, and the watcher kills the server. It listens on the loopback alone, on a free port, with `--require-gpu`, so a GPU it can't use fails the quest rather than leaving it to the CPU for hours. Cancelling a quest ends the server, which can't be told to stop a mesh.
        - **Weighed, for Linux:** a signal the server asks for when its parent dies (`PR_SET_PDEATHSIG`, through `setpriv`). Linux sends it when the thread that started the server ends, not the peon, and .NET starts processes from whichever thread asks, a thread of its pool among them, which ends when idle: the server would be killed between quests.
    - **Every build trellis.cpp publishes, and each peon takes the one that runs on it.** Settled with the maintainer, as a principle for every plugin, as for `onnx` (decision 52): a plugin lists each build its upstream publishes, each checked by its sha256, and the peon chooses (decision 41). For v0.8.1 that is CUDA 13's, CUDA 12's, Vulkan's and ROCm's, each for Windows and for Linux, on x64: it publishes no other.
      - **It replaced** the maintainer's first answer, the build for Windows and CUDA 13 alone, which carries NVIDIA's runtime: a first plugin, on the machine it was first run on. The maintainer replaced it on seeing it left out every other machine: a plugin is how a kind of job is provided, and what each machine can run is the peon's to find out.
      - **The CUDA builds, by the driver and the card.** CUDA 13 needs a driver for CUDA 13 (580 or newer), and left Pascal and Volta behind: trellis.cpp builds CUDA 13's for compute capability 7.5 (Turing) and newer, and CUDA 12's for 6.0 to 7.0, which newer cards run too, through the PTX in it. So the peon reads two more things of each NVIDIA GPU through NVML, the newest CUDA its driver runs and the card's compute capability (`Gpu.Cuda`, `Gpu.Capability`), and a CUDA build says what it needs of them (`EngineBuild.Cuda`): the major version of CUDA, since CUDA lets a driver for 13.0 run what was built with 13.1, and the lowest capability. The peon takes the newest CUDA build the driver and the card run; where none runs, it takes Vulkan's, and says what each needs. Any plugin with builds for several versions of CUDA gets the same.
        - **Only the newest CUDA build that runs is offered,** never an older one beside it; smaller builds of another kind, such as Vulkan's, still are. Settled with the maintainer, who saw CUDA 12's offered beside CUDA 13's for `trellis-cpp` and not for `onnx`: "you should only show me latest supported version", in their words. An older CUDA build runs on the same cards or fewer, and is there for a driver too old for the newer one; `--engine-build` still takes it, and a build of the release already on the machine that runs there is used as it is, with no download.
        - **It replaced** offering each smaller build that runs, CUDA's older ones included, which put CUDA 12's beside CUDA 13's where CUDA 12's was the smaller, as for trellis.cpp, and not where it was the bigger, as for ONNX Runtime.
      - **Vulkan's for any other GPU,** AMD's and Intel's, and NVIDIA's where no CUDA build runs; **ROCm's only when asked** (`--engine-build rocm`), as for `stable-diffusion-cpp`: it needs AMD's HIP runtime on the machine, and Vulkan runs on more of AMD's GPUs.
      - **On the GPU it was chosen for.** Left to itself, trellis.cpp chooses its GPU: the first CUDA lists, and for Vulkan the GPU that reports the most memory, which on a machine with a GPU built into its processor may be that one, whose memory is the machine's, rather than the card the peon named. So the peon tells each plugin the GPU its build was chosen for (`EngineChooser.GpuFor`, given to `IEnginePlugin.LoadEngine`), for any engine that can be told, and `trellis-cpp` starts the server with `CUDA_VISIBLE_DEVICES`, the NVIDIA GPU's UUID, and `GGML_VK_VISIBLE_DEVICES`, its place among the devices Vulkan lists. The peon finds an NVIDIA GPU among Vulkan's devices by its UUID, which NVML and Vulkan both give; neither is sent to the server.
        - **Weighed:** trellis-server's `--gpu`, which counts only GPUs, and takes 0, its default, to mean the one with the most memory, so it can't name the first; and matching a GPU to Vulkan's devices by name, which two cards alike share.
      - **The plugin runs where a GPU is found,** through CUDA or Vulkan: trellis.cpp runs its models on the GPU alone, as the plugin starts it. Without one, it can't run, and says why: `IPlugin` gained `WhyNotOn`, beside `CanRunOn`, which the peon's setup and page show instead of a bare "it can't run on this machine".
      - **Weighed:** naming a build only once it has run, which the first answer leaned on: a machine with another GPU or system would go without for as long as nobody tried its build. Each build is checked by its hash all the same, and the peon proves it as it loads it: its server must start.
    - **The model's files in a folder of links.** The server reads a model from a folder, each file by a fixed name (`ss_flow.gguf`, …), and the peon's cache names files by their sha256 (decision 32). Loading a model makes that folder in a folder of the plugin's own beside the cache, on its drive (`ModelFiles.Workspace`): a hard link to each file, which takes no room and needs no rights; or a symbolic link, for a file on another drive, which Windows makes only with Developer Mode on, and for every file on Linux and macOS, where it needs no rights; or, for the machine's own files already named so, alone in their folder, that folder as it is. Unloading the model deletes it, since a hard link would keep on the disk a file the cache let go of. Since decision 54, a version whose files are named after their roles is read from its own folder on the peon, as it is, with no links.
      - **Weighed:** copying the files there, gigabytes twice; the cache keeping a model's files under their roles' names, which breaks keeping each file once by its hash, whichever models share it; and a server of tAIverns' own that takes a path for each file, a build to keep.
    - **The roles are the server's files.** Each role is named after the file the server reads it as, so that nobody maps one name to another: seven it needs, and three it may have, for the bigger meshes, and for cutting the subject out of its background. A model version gives the VRAM it needs as its requirement, which `taiverns model add-hf` and `add-local` can now say (`--gpu`, `--vram-gb`, `--ram-gb`), as the dashboard's form could, with the plugin's defaults (`--defaults`).
      - **A repository may hold the same model in several sizes, a folder for each,** as the GGUF files of TRELLIS.2 come, with each of its roles matched by three files. The dashboard's form reads the address of one folder (`…/tree/main/q4`) as only the files in it, and once one of several files is picked, takes for the other roles the one file in its folder. **Weighed:** the person picking a file for each of ten roles.
    - **A picture cut out, kept as it is.** The quest's picture goes to the server as the quest giver sent it, with its transparency, which the server keeps. `removeBackground` asks the server to cut the subject out with BiRefNet instead, and needs the model's `birefnet` file. **Weighed:** cutting it out every time, which may cut into a subject the quest giver had already cut out well.
    - **Failures** as for `stable-diffusion-cpp` (decision 15): running out of GPU memory or RAM, as the server's error or its last lines say, is worth another try, on a peon with more. A server that crashed otherwise is worth one more try, and its quest fails for good the second time, as with the rule of two crashes (decision 7). A mesh the server refused, of a picture with nothing to make, fails for good.
    - **Costs accepted:**
      - the server's last lines are all the peon knows of a crash, and it has no stage it can stop at;
      - the plugin runs only where a GPU is found, on Windows and Linux on x64, the systems trellis.cpp publishes builds for; its Linux builds need the C library of Ubuntu 22.04 or a newer one;
      - a card newer than Volta whose driver is too old for CUDA 13 runs CUDA 12's build through its PTX, which the driver compiles the first time, slowly, and which leaves out what newer cards do faster;
      - a model's files on another drive than the peon's, of a model not already named the server's way, load only with Developer Mode on;
      - a quest made again gives the same model and the same full mesh, but not the same file: trellis.cpp simplifies the mesh on the GPU in a way that varies a little from run to run, so the loot keeps a few percent more or fewer triangles.

54. **A model version's files keep their names: each has a path in the version's folder (`onnx/model.onnx`, `tokenizer.json`), and before a plugin loads the version the peon lays its files out in a folder of the version's own, under those names, so that a model of several files that find each other by name loads as it is** (DESIGN.md, "Models", "The peon's cache" and "The first plugins").
    - **Why:** many models are several files that find each other by name: an ONNX network and its weights in a file beside it, sharded safetensors and their index, a tokenizer's files, a model in several GGUF files. The peon's cache keeps each file once, by its sha256 (decision 32), and handed it to the plugin under that name, so such a model couldn't load: decision 52 left out the ONNX networks whose weights are in a file of their own, and decision 53's plugin linked its files under the names its server reads itself. The maintainer, of a model that couldn't load for this: "is that surprising? it seems to me like it's a popular pattern". So it is for every plugin, not for one.
    - **The names, on the server.** Each file of a version has a `path` beside its role and sha256: relative, with `/` between folders. The server checks it with the code the dashboard checks it with as it is typed (`@taiverns/shared`): no `.` or `..` in it, none of the characters Windows refuses, no part Windows would change (one ending in a dot or a space) or reserves (`CON`, `NUL`, …), at most 255 characters, no two the same without regard to case, since Windows tells no case apart, and no file where another path has a folder. A version names all its files, or none. What the names mean is the plugins' and the models' own: the server knows nothing of them.
      - **Each file's own name, by default.** The clients name a file of a repository on Hugging Face by its path there, and a file of the computer by its own name, or by its path in a folder, which `taiverns worker model add-local --folder` gives; the dashboard's form shows each file's name, and another can be typed.
      - **A version made before files had names has none,** and the server invents none: the peon hands its files over as it did, each where the cache keeps it, with no folder. Asked for again with no names, or with names left null, it is the same version.
    - **The folder, on the peon** (`ModelFiles.Folder`), in the cache's own folder, so that it is on the cache's volume. Its name comes from its files' paths and hashes, so the same files under the same names are one folder, made once, whichever tAIvern names them.
      - **A hard link to each file,** which takes no room and needs no rights, and **a copy where a link can't be made,** as for a file of the machine's own on another volume, or on a file system without hard links. Never a symbolic link: a program that follows one to find the files beside it would find files named by their hashes.
      - **A version whose files are all the machine's own, each under its name in one folder, is read from that folder,** with no links: the person's files are never copied for nothing.
      - **The cache's budget and its evictions count the folders.** A copy counts against the budget, and goes, least recently used, like a file, but never one of a file the quest at hand needs. A file the cache lets go of takes the folders that link to it with it, since a link would keep its bytes on the disk, and so does a file of the machine's own that has gone. A download under way (`.partial`) is never put in a folder. A record beside each folder, written last, says what it holds; a folder without one, left by a peon that stopped, is made again.
      - **The plugin reads the folder, and never writes to it:** it may be the machine's own folder. Each file's path is in it.
      - **The peon checks the names again,** with the server's rules, since it writes where they say: a name it can't use fails the quest for good.
    - **The plugins:** `stable-diffusion-cpp` is unchanged: its files never looked for each other. `onnx` takes a second role, `data`, the weights the network finds beside it by the name it gives them; a version without names can't have one. `trellis-cpp` reads the version's folder as it is when its files are named after their roles, alone in it, and otherwise links them under those names, as decision 53 does.
    - **Weighed:**
      - **each plugin putting the files under the names it needs itself,** as `trellis-cpp` did: the same links in every plugin, and no way to know a model's own names, which are the model's, not the plugin's: a repository's paths, as its files find each other;
      - **one archive for each model,** unpacked on the peon: every file twice on the disk, a download whole for any change, and no file kept once for all the versions and models that share it;
      - **the cache keeping files under their names:** two models with a file by the same name and different bytes, and the same bytes under two names, break keeping each file once by its hash (decision 32);
      - **symbolic links:** Windows makes them only with Developer Mode on, and a program that follows one finds files named by their hashes beside it;
      - **copying every file into the folder:** gigabytes twice.
    - **Costs accepted:**
      - a file of the machine's own on another volume than the cache, under another name than the version gives it, is copied once, and counts against the budget;
      - an `onnx` model whose weights are in several files beside the network, one for each tensor, can't be added: a role is one file;
      - a version made before names has no folder until it is added again with them;
      - a folder of hard links shares its files with the cache: one a plugin holds open can't be deleted through the cache's name on Windows, so the cache leaves it, as it leaves a file held open.
55. **A quest is a list of todos, all of its kind and of its model version, which one peon runs in one attempt, handing back each todo's loot or why it failed; and a quest's input and output, its JSON, travel as its files do, by sha256, so that the board keeps only their hashes and sizes** (DESIGN.md, "A quest's life", "What a quest holds", "Files" and "The clients"). In the maintainer's words: "i think a quest would consiste of multiple todos / i.e. one quest to embed 10 images / then peon gets the entire quest and returns entire quest / if quest giver wants more granular they will post smaller quests"; "indeed we need to introduce batching across the entire taivern project / put some sensible defauilt limitss"; and "do not store quest input or result in dashboard / as we dont store images".
    - **It replaces:**
      - a quest of one input, with its files, and one result;
      - batches as the innkeeper's: a peon claiming several quests for the same model at once, which DESIGN.md planned (the innkeeper's fourth rule, and the plan's step 7);
      - a quest's input and output JSON on the board, and the seed and settings in the attempt's record (decision 9).
    - **A todo** has its own input, the kind's JSON, and its own input files; its result is its output, with its output files, or its own error. A quest of one todo is posted and read as a quest was (`PostAsync` and `ResultAsync`; `post` and `result`), and one of several with `PostTodosAsync` and `ResultsAsync` (`postTodos`, `results`).
    - **Batches are the quest giver's.** It knows which pieces of work belong together, and the server knows nothing of what a quest does (decision 3). A peon gets the whole quest and returns the whole quest; a quest giver that wants work spread over peons posts smaller quests.
      - **Weighed:** batch claims, as DESIGN.md planned: the innkeeper grouping separate quests of one model for one peon. Turned down by the maintainer: the server would guess which quests go together, from what it can't read, and each quest would still need a lease, a heartbeat and a report of its own.
    - **One bad todo doesn't fail the others.** A plugin's final failure of a todo, such as a prompt it refuses, is that todo's error, and the peon goes on with the next. The quest fails as a whole only when its attempt does: a crash, a timeout, a model that won't load, a failure another attempt may get past (out of memory), the rule of two crashes. Then every todo runs again on the next attempt, and a quest giver that wants less to run again posts smaller quests.
      - **A quest succeeds when any of its todos did.** One whose every todo failed fails, with the first todo's error as its own (the error itself, for a quest of one todo), and keeps each todo's.
      - **Weighed:** trying a failed todo again within the quest, which would give each todo attempts of its own; and failing the whole quest at its first bad todo, which throws away the work the others did.
    - **A plugin** gets the todos together (`Job.Todos`), and runs them as it can: one after another (`Job.RunEachAsync`, which gives each todo a work folder of its own, reports that say which todo they are about, and its own error), or together, as a batch on the GPU, for a plugin that can. The first plugins' kinds (`image.generate`, `image.edit`, `image.matte`, `mesh.generate`) run them one after another.
    - **Progress says which todo** the peon is on, out of how many (`todo`, `todos`), besides the stage. A stage of another todo is another stage, even under the same name, and goes at once (decision 49).
    - **The time limit is each todo's:** a quest's `timeoutSeconds` is for one todo, and an attempt may run that long for each of its todos, from its offer. A quest giver gives the time one piece of work takes, whatever the size of the quest.
      - **Weighed:** one limit for the whole attempt, which a quest giver would scale with its todos itself; a limit the peon checks for each todo, which the server can't see.
    - **Limits, checked when a quest is posted,** each refused with an error that says what to do: at most 256 todos; at most 1,024 input files listed across them, a file two todos list counting twice; at most 4,096 output files in a result; at most 4 MiB for one todo's input or output document. With them a quest's row on its board, its todos' hashes and its result's, stays well under the 2 MB a value of a Durable Object's SQLite may hold, and a peon reads a document in memory. A quest giver splits bigger work into more quests, and puts what is big, such as a long text, in a file of its own.
      - **Weighed:** no limits, which leaves the board's row limit to refuse a quest with an error nobody understands; limits a tAIvern's owner sets, which can come later, within these.
    - **A quest's JSON travels as its files do.** Each todo's input is a JSON document, by sha256, which goes from the quest giver to the peon directly, or through the tAIvern's store (decision 34); the board keeps its sha256 and size. Each todo the peon ran comes back as an output document, `{ output, seed, parameters }`, handed over with the loot, which the clients read and give as the todo's result. The attempt's record keeps the rest: the plugin and its version, the worker's, the model's files, the timings and the transfer. A quest can still be replayed, from the store, by its documents' and files' hashes (decision 9).
      - **Why:** the server keeps none of the quest givers' work, its words no more than its pictures. A prompt is as much the quest giver's as the picture it describes, and the settings a plugin ran with hold the prompt, so they leave the board with it.
      - **Weighed:** the input and output on the board, as they were: small, and readable on the dashboard without a store, but the server would keep every prompt and every answer; the input on the board alone, the output off it; a size limit on the board's JSON instead.
    - **The peon speaks protocol 2,** and says so when it registers (`protocol`). The server refuses a peon that speaks another, and says to update it, rather than offer it quests whose input it would look for where it no longer is.
    - **At the change, each board moved its quests:** a quest's files became its one todo's, its result's files its one todo's loot, and its input and output were dropped, with the seed and settings in its records. Quests still open were cancelled, with the code `outdated` and a message to post them again: the board no longer has their input to hand over.
    - **Costs accepted:**
      - a quest whose only input is JSON needs its quest giver online, or a store connected, as a quest with files did; on .NET Standard, where the client has no direct transfer, any quest with an input needs a tAIvern with a store (decision 34);
      - every todo's output travels as a file: a quest with no output files hands its loot over all the same, and a peon whose quest giver is away with no store keeps it and offers it again (decision 34);
      - the dashboard shows a quest's input and output only from the tAIvern's store; a quest whose documents went directly shows their hashes;
      - when an attempt fails, every todo of the quest runs again, those that had succeeded too;
      - quests posted before the change lost their input and output, and those still open were cancelled; clients and peons from before it don't work with this server (protocol 2; `@taiverns/client` 0.3 and `Taiverns.Client` 0.4 and on).
56. **`image.embed` is a kind of the `onnx` plugin: a todo's one picture, brought to a vision network's input as most models' processors bring it, comes back as its embedding, exact, the vector's floats in base64 in the todo's output; and on a GPU, ONNX Runtime's arena lets go of its memory when the shape of the input changes** (DESIGN.md, "The first plugins"). A project embeds pictures, whole and cropped, of many shapes, with a vision transformer on ONNX Runtime, outside tAIverns.
    - **It replaces** the open question of the second plugin, which model and which runtime. The runtime is ONNX Runtime, through `onnx`, as the maintainer chose. The model is any vision network a model version brings, with what it was trained with in its defaults, so the plugin names none.
      - **Weighed:** a plugin of its own for embeddings, as DESIGN.md had planned: it would load ONNX Runtime a second time, with a second engine of 1.5 GB for CUDA, for what `onnx` already runs.
    - **The output: the vector's floats, four bytes each, little-endian, in base64, in the todo's output** (`{ "dimensions", "embedding" }`). It keeps every bit of every float, in a third more than their bytes: some 4 KB for 768 floats, 5.5 KB for 1,024. The output document travels as a file already (decision 55), so a todo moves one file, well under the 4 MiB a document may hold.
      - **Weighed:**
        - JSON numbers: 10 to 20 KB for 1,024 floats, two to four times bigger, and exact only where both ends write and read each float with its shortest text that reads back the same;
        - a file of the raw floats as the todo's loot, with its length in the output: the smallest, but each todo would move two files, its document and its loot, and a quest giver would read two to get one vector.
    - **The picture is resized as PIL resizes it,** written in the plugin as `image.matte`'s stretch is: PIL's bicubic filter, antialiased, over colours premultiplied by their alpha; the long side cut to a whole pixel; a crop from the middle. Most vision models are trained and served through processors built on PIL, so a peon's vector is close to the one a project makes with the model's own processor: checked against such processors for two networks, the vectors agreed to a cosine of 0.99993 or closer, picture by picture.
      - **Weighed:** `image.matte`'s stretch, Skia's Mitchell filter, which samples a picture without antialiasing: a large picture brought down to 224 aliases, and its vector moves.
    - **The settings, by who knows them,** as for `image.matte` (decision 52). What a network was trained with is its model version's, in the defaults: the resize, its size and crop, the patch, the normalisation, the order of the channels, the output, its pooling, and L2. A todo may give any of them over its version's, for its own picture, such as a smaller size for a crop than for a whole picture. Settled with the maintainer.
    - **One picture a todo, and one picture a run of the network.** A quest of many pictures is a quest of many todos (decision 55), each with its own error. Pictures of several shapes can't share a batch without being padded to one shape, which moves their vectors.
    - **On a GPU, the arena lets go of its memory when the shape changes.** ONNX Runtime's CUDA arena keeps what a run took for the next, and grows with each shape of input it hasn't fitted before; in a project's use, over pictures of mixed shapes, it grew past 14 GB. So a model's first run, a run of another shape than the one before it, and a quest's last run end with the run option `memory.enable_memory_arena_shrinkage`, which hands back to the GPU what the arena holds and no run uses, the weights kept. This holds for `image.matte` too.
      - **Measured** on CUDA, with a base-sized vision transformer (some 350 MB of weights):
        - pictures of 12 shapes, up to 2,072 by 518: without the release, the memory held grew from 0.56 GB to 3.7 GB and stayed there; with it, 0.58 GB after each picture;
        - 40 shapes in one quest: 5.5 GB held without it, where the largest picture alone needs 2.9 GB; 0.58 GB with it. The quest took some 6% longer;
        - pictures of one shape: no time lost that the noise didn't hide, and 0.58 GB held after the quest instead of 1 GB.
        - ONNX Runtime's arena on the CPU is off, as the plugin has it: 0.4 to 0.5 GB over the same pictures.
      - **Checked:** on CUDA and on the CPU, the vectors agree to a cosine of 0.999998 or closer; a network split into its graph and its weights' file (`data`, decision 54) gives the same vectors, bit for bit, as from one file.
      - **Weighed:**
        - letting go after every run: as little memory, at a cost for networks of a fixed size, whose runs are all of one shape;
        - letting go only at a quest's end: the arena still grows within a quest of many shapes, to 5.5 GB for 40;
        - CUDA's own memory pool (`use_cuda_mempool`), which hands memory back past a threshold: ONNX Runtime 1.26's .NET API can't set it;
        - a cap on the arena (`gpu_mem_limit`): a large picture would fail, rather than the memory go back.
    - **Costs accepted:**
      - a quest of many shapes runs some 6% slower on a GPU;
      - a network whose input leaves the size open, though its position embeddings take one size, needs that size as `crop` in its version's defaults, or each todo fails as ONNX Runtime refuses the shape;
      - pictures are read as `image.matte` reads them: AVIF and WebP not at all, which the quest giver converts (settled with the maintainer), and a photo's EXIF orientation not applied;
      - one picture a run, so between a quest's small pictures the GPU waits;
      - when a quest's last todo fails before it runs the network, the arena keeps what it holds until the model's next run.

57. **`image.detect` is a kind of the `onnx` plugin: a todo's one picture, letterboxed into a detection network's input as YOLO's own code does it, comes back as the objects found in it, each with its box, its score, its class and its keypoints where the network gives them, in the picture's pixels; and what the network gives is read by a decoder that the model version's `layout` setting chooses among those the plugin knows** (DESIGN.md, "The first plugins"). The maintainer asked for detection, with keypoints for faces among others, kept generic.
    - **Decoders, a typed extension point chosen by `layout`.** Detection networks differ most in what they give, and a layout is one shape of outputs, never a named network: each is a class (`IDetectionLayout`), with its own settings, beside the others. Two come first:
      - `anchorFree`: one output, `[1, 4 + classes + keypoints × 3, anchors]`, a box's centre and size, a score for each class and three values for each keypoint at each anchor, as YOLO's networks from v8 on give it, pose networks among them;
      - `anchorBased`: for each stride, an output of scores, one of boxes and one of keypoints, at the places of a grid with anchors side by side, each box and keypoint as distances in strides, as SCRFD's face detectors give them, with five keypoints to a face.
      - **Checked** with three public networks of the two layouts, a general detector of 80 classes, a pose detector of 17 keypoints and a face detector of five, on CUDA against ONNX Runtime's CPU provider: each box overlapped its twin by 0.9997 or more, scores agreed within 0.0005 and keypoints within 0.2 pixels. None needed code of its own.
      - **Weighed:**
        - a decoder for each family of models, named after it: the plugin would name models, and every export of a family that changed its outputs would need code;
        - handing the network's raw outputs back for the quest giver to decode: some 2.8 MB of floats for a general detector's one picture, near the 4 MiB a document may hold once in base64, and every project would write the suppression of overlapping boxes and the way back from the letterbox again;
        - a layout of settings alone, outputs by name and values by position: open, until the layouts that need code are known (DESIGN.md, "Open questions").
    - **The letterbox as YOLO's own code makes it:** scaled to fit, the shape kept, the fitted size rounded; resized as OpenCV resizes, bilinear, without antialiasing, its colours premultiplied by their alpha; padded with the fill, YOLO's grey (114) when not given, around the picture in the middle, or past it from its top left corner, as face detectors' code pads. Detection networks are trained and served through OpenCV, so a peon's objects are close to those of the network's own code; the plugin writes the resize itself, as it writes the other kinds'.
      - **Checked:** a picture halved before it is posted gives each object scored 0.5 or more again, its box overlapping the whole picture's, scaled, by 0.95 or more.
      - **Weighed:**
        - `image.embed`'s resize, PIL's antialiased bicubic, and `image.matte`'s, Skia's Mitchell: neither is what these networks were trained through, and a small change in their input moves a score near the threshold in or out;
        - OpenCV itself: a native library of tens of MB, for one resize.
    - **Boxes and keypoints in the picture's pixels,** within it, a box by its top left corner and its size: the quest giver needs to know nothing of the letterbox, nor of the network's size.
    - **Overlapping boxes are suppressed as YOLO's code suppresses them:** each class apart, the highest scored first, each anchor of the class it scores best, at most 30,000 weighed; then the limit.
    - **The settings, by who knows them,** as for the other kinds (decisions 52 and 56). What a network was trained with is its model version's, in the defaults: the layout and its own settings, the size, the letterbox, the fill, the normalisation, the order of the channels, and the classes' names. A todo may give any of them over its version's, for its own picture, such as a higher score or a lower limit. Another layout's setting, and names that aren't one for each of the network's classes, are invalid input.
    - **One picture a todo, and one picture a run of the network,** as for `image.embed`. Since the letterbox gives every picture one shape, the arena keeps what it holds between a quest's runs (decision 56).
    - **Costs accepted:**
      - a network the two layouts can't read needs a layout of its own, in code, before its quests run;
      - the suppression is per class, each anchor of one class: a network whose own code suppresses across classes, or gives one box several labels, comes back with other objects than its code keeps;
      - scores are taken as the network gives them, from 0 to 1, and an `anchorFree` keypoint is three values: a network that gives scores before their sigmoid, or keypoints of two values, needs another layout or a setting;
      - the resize is OpenCV's arithmetic in floats, not its fixed point: a pixel may differ from OpenCV's by a level;
      - pictures are read as the other kinds read them: AVIF and WebP not at all, which the quest giver converts, and a photo's EXIF orientation not applied.
58. **An agent, such as Claude Code, posts quests through `taiverns mcp`: an MCP server on the agent's own machine, in the worker's program, one for a tAIvern that every agent's session there connects to, which is a quest giver; and what each kind takes and gives is set on the quest givers' side, in a contract per kind (`kinds/`), which the worker's tests hold its plugins to, while a peon reports no more of a kind than its name** (DESIGN.md, "An agent as quest giver"). The maintainer, making a game with Claude, wanted Claude to make its pictures through tAIverns.
    - **On the agent's machine.** In the maintainer's words: "can we have an mcp? but consider we host in cloudflare free plan", and "so it seems to me we need a thin wrapper around what already exists i.e. the client / quest giver code". It is `Taiverns.Client` behind a few tools. A quest's input files are on the agent's machine and its loot goes there, so the files go between that machine and the peon, as any quest giver's do (decision 34).
      - **Weighed:**
        - an MCP endpoint on the Cloudflare Worker: the server would have to know what the kinds are (decision 3), the files would have to go through a store, and an agent waiting for a quest would spend the free plan's requests and CPU time;
        - an npm package: the npm client could carry it, but the .NET program is already published three ways (decision 40), and `taiverns` is the command people already have.
      - **A process of its own, not the peon's:** "peon will be on most of the time to process tasks / while the quest giver only some of the times is needed / and sometimes both will be needed same time".
      - **One for a tAIvern, a server of its own that its user starts,** which every agent's session on the machine connects to over HTTP (`taiverns mcp --port`). In the maintainer's words: "it should be a singleton per taivern", and "or a standalone process that i start". It is the tAIvern's one quest giver on the machine: it posts the quests, serves their files while they wait, follows them, and saves each one's loot into the folder its agent named once it ends, whether or not a call still waits for it.
        - **It replaces** a process for each agent's session, over its standard input and output, which the session started and ended: a quest belonged to the session that posted it, whose end took away its input files and the only process that would save its loot, and each session was a client of its own. That way stays, for an agent that runs its MCP servers over standard input and output alone; its quests' loot is saved too, for as long as its session lasts.
        - **Weighed:**
          - Docker's MCP gateway: a client starts a gateway of its own over standard input and output, so each session still has its own, whose containers last one call unless it is told otherwise; a container sees none of the agent's paths without mounts that translate them; and a quest giver would need Docker;
          - each session's process passing its messages on to one it starts when none runs: nothing to start by hand, but more parts, and the maintainer chose a process they start;
          - the peon's process serving it: quest giving would need a peon, on a machine with a GPU.
        - **Only this machine's agents reach it,** on localhost: it answers only requests addressed there, from no web page, with a token in `Authorization: Bearer`. Otherwise another user of the machine, or a web page, could post quests with the key, and read and write files as the user who started it. The token is made from the quest giver key, the same each time the server starts, so that the agents' settings keep working.
          - **Weighed:** a token new each time it starts, which the agents' settings would have to follow.
        - **Its paths are full ones:** it runs apart from the agents, in a working folder that isn't theirs.
    - **The connection string as an argument too,** `--url`, beside `TAIVERNS_URL`, as the maintainer asked: "Allow me to also pass connection string as arg running MCP not just env". On a machine others share, the variable keeps the key out of the list of processes.
    - **Who decides what.** In the maintainer's words: "taivern is just a pool / what happens inside is a function of who gives what kinds of quests and which peons are there to service", and "ultimately peon is just a gpu abstraction so it shoulnd decide too much / it's the quest giver that knows what and how they wanna do and which model serves it best". So the quest giver picks the kind, the model and the settings; the tAIvern holds the queue and the shelf; a peon runs what it is given.
      - **A kind's contract** is a JSON file in `kinds/`: what the kind does, the files a todo takes, its input as a JSON Schema, its output, its loot, and what a model version's defaults may hold. The worker carries them. The MCP server shows them to the agent and checks a todo's input against its kind's before it posts the quest, so that a mistyped setting is refused at once rather than failing on a peon. The tests fail when a built-in plugin reads a setting its kind's contract lacks, or the other way round. The packages of typed contracts (`Taiverns.Kinds.Image`) are to follow these files.
      - **Weighed:**
        - each peon reporting its plugins' schemas, for the server to pass on: the peon would decide what a kind is, peons of two versions could disagree, and a quest giver would know nothing of a kind until a peon running it connected;
        - no contract at all, the agent reading the plugins' code or the docs: an agent guesses at settings.
      - **It settles what was open as "how generic the kinds are":** a plugin runs one pass, as its kind's contract says. Checking results, trying again with another seed, picking among tries and post-processing are the quest giver's.
    - **The agent may add models,** as decision 30 has it. In the maintainer's words: "Yes, add models". `add_model` adds a version to the shelf, from the Hugging Face hub or files on the machine, with the key it posts with, which must be one of the owner's. A peon still fetches no model without its owner's yes (decision 48), so a model an agent adds is fetched only once someone says so.
      - **Weighed:** the shelf alone, with the owner adding models on the dashboard. The agent knows what the work needs, and the owner's yes at the peon still stands between a model and its download.
    - **A quest outlasts the agent's call:** `run_job` waits as long as the agent says, 50 seconds by default, and answers with the quest as it stands; `get_job` waits again and saves the loot. An agent's tool call has a time limit of its own, which a long quest may outlast.
    - **Costs accepted:**
      - the contracts are written by hand, beside the plugins' code, and only the tests keep them in step;
      - a plugin of one's own has no contract until one is added to `kinds/`, and the MCP server posts its kinds unchecked;
      - a quest's files are served only while `taiverns mcp` runs: a session's own process ends with the session, and leaves its quests still waiting as any quest giver that goes away does (decision 51);
      - the server of its own is one more thing to start, and the agents' settings name its port.

59. **A quest may carry tags, words its quest giver gives it to find it by later; a quest giver's key lists its quests by tag** (DESIGN.md, "A quest's life", "The clients" and "An agent as quest giver"). Several agents' sessions post with one key through `taiverns mcp` (decision 58), and the maintainer asked whether a session could tell its loot from the others': "if i have multiple sessions use this / can they identify which loot belongs to them?", then "seems to me quests need additional way of id other than quest giver". Settled with the maintainer, who chose tags over one label: "Yes, add tags".
    - **What the key can't say:** a key says who posted a quest, and that is the same for every session of one `taiverns mcp`, and for every part of a project that shares a key. A session knows its quests' ids only while its context holds them.
    - **Tags, as posted:** at most 16, each of 1 to 100 characters with no control characters, matched as written, and a tag given twice kept once. The board keeps them with the quest; both clients post them and list by them, the quests that carry every tag asked for; the dashboard shows them and finds the quests of a tag; and `taiverns mcp` tells its agents to tag their quests, and finds them by their tags.
      - **Weighed:**
        - one label: simpler, but a quest is often both a project's and a task's, or a session's;
        - each quest's folder, made when it is posted, with a file naming the quest, as an agent's record of its own: it serves only the agents of the machine that holds the folder, and nothing else, such as the dashboard, could list by it;
        - `taiverns mcp` remembering which session posted what: it forgets on each start, and an agent can't see its own session's id;
        - a key for each session or project: people make keys, on the dashboard, and an agent can't make its own.
    - **The quest giver's words, not the server's:** the server keeps and matches them, and knows nothing of what they mean (decision 3). A peon isn't given them: it needs none to run a quest.
    - **Costs accepted:** listing by tag reads the quest giver's quests in turn, with no index of their tags, which a tAIvern's board holds few enough of for that.
60. **A peon serves the tAIverns its key has joined, which it learns from the server and hears of as they change; `--pool` no longer chooses them** (DESIGN.md, "The peon", "Getting its key" and "The server"). Each peon key has a list of tAIverns of its own: the part of decision 33 that is about peons, one key at a time (plan, step 3). In the maintainer's words: "Today a peon keeps the tAIverns it was given when it joined. If you add it to another one later, you have to start it again with a new command. If the peon asked the server instead, --pool would go away". Settled with the maintainer, through the session that asked for it, which chose a list for each key over all of its account's tAIverns.
    - **Each peon key joins tAIverns one at a time.** The server keeps, for each peon key, the tAIverns it has joined. A peon key reaches a tAIvern's quests, files and connection only where it has joined it and its account belongs to it: members stay (decision 22) until the rest of step 3 replaces them. A key joins:
      - the tAIvern of the join link it came from (decision 38);
      - the tAIverns picked when its pairing is approved;
      - those picked when it is made on the Keys page, none unless some are picked;
      - later, any tAIvern its account belongs to, added by its own user on that tAIvern's Peons tab.

      It leaves a tAIvern when its user or the tAIvern's owner removes it there, and every one its account stops being a member of. Only the peon's own user adds it anywhere, so that each machine is chosen for each tAIvern by whoever owns it; the tAIvern's owner chose, in letting that user in.
    - **How the peon learns them.** When it starts, from `GET /me`, which gives a peon key the open tAIverns it has joined. Then from the server, over the WebSockets it already opens to its tAIverns: when its list changes, each board of its tAIverns that it is connected to sends it `pools`, the whole list. It connects to a tAIvern it joined, and drops one it left, without starting again. It reads `/me` again when the server closes or refuses one of its connections, every minute while it serves none, since no connection carries word to it then, and every ten minutes in any case, in case it missed a change. A key the server refuses, revoked or its user deleted, serves none, and the peon asks again every minute, since restoring the user brings it back.
    - **A quest in hand, when its tAIvern drops the peon,** goes back on the board at once, with the attempt undone rather than counted, as a declined offer does. The board tells the peon to stop it (`cancel`, with the reason `left`) and closes its connection. The same goes when the key is revoked or its user deleted. Before, its connection was closed, the quest waited out its lease and then counted as lost, and two such removals failed it as lost twice, as a quest that crashes its peons (DESIGN.md, "A quest crashes its peon twice").
    - **`--pool` and `worker.json`.** `taiverns worker` takes `--pool` and ignores it, saying that a peon serves the tAIverns its key has joined, which are changed on the dashboard: an older command, a script's or a Docker one, still starts. `worker.json` still keeps the tAIverns given at joining or pairing, for an older copy of the worker sharing the home, which reads them; this one doesn't. `--pool` stays where it picks one of the peon's tAIverns, on `taiverns worker models` and `model fetch`, and where a quest giver names its tAIvern.
    - **Older peons and keys.** Each peon key made before kept every tAIvern its account belonged to, which is what it could reach then: nothing it reached is lost, and nothing is added. An older peon still connects to the tAIverns `--pool` or `worker.json` names, and those its key has joined take it. `clients/dotnet/version.txt` went from 0.4 to 0.5, since `--pool` no longer limits a peon: one started with `--pool`, whose user belongs to several tAIverns, serves them all once it is updated, until its user removes it from those it shouldn't serve. Neither client's API changes, and the npm client's version stays.
    - **What people see.** A tAIvern's Peons tab lists the peons that have joined it, connected or not. A member adds one of their own peons there, and the owner, or the peon's user, removes one. The Keys page shows the tAIverns each peon key serves, and making one picks them. The peon's page names the tAIverns it serves now; serving none, it says to add it on a tAIvern's Peons tab, and with its key refused, that the key was revoked or its user deleted.
    - **Weighed:**
      - every tAIvern the key's account belongs to: nothing to keep, but each peon of a user would serve every tAIvern the user is in, all at once, with nobody choosing for each machine, which decision 33's consent for each peon rules out;
      - the peon asking the server every so often, with nothing sent to it: simpler, but a change waits for the next ask, and every peon asks all the time;
      - a WebSocket from each peon to the directory, for word of its list: every peon's connection would be on the directory's one Durable Object, beside those to its boards, which can carry the word already;
      - `--pool` kept as a filter among the key's tAIverns: two places would decide which tAIverns a peon serves, and the dashboard would list a peon in a tAIvern it never connects to;
      - letting a removed peon finish its quest: the tAIvern no longer trusts it with its quests' inputs and loot (principle 7);
      - its quest waiting out the lease, as before: the quest waits for nothing, and counts a lost attempt it didn't cause.
    - **It replaces** a peon's tAIverns kept on its machine, as given when it joined or by `--pool` at each start, and a peon key reaching every tAIvern its account belonged to. Decision 47 kept `--pool` on `taiverns worker`, which this ends.
    - **Costs accepted:**
      - the server keeps a list for each peon key, and a change to it reaches every board the peon is on;
      - a peon that serves no tAIvern hears of being added within a minute, not at once;
      - a peon whose user belongs to several tAIverns serves them all after the update, as above.

61. **A tAIvern's board deletes the files of its store that nothing names any more, once their time has passed: a quest's inputs and its loot 30 days after the quest ends, a model's files 7 days after the last version naming them is removed, and a file nothing named a day after it came; the owner sets each of the three times for their tAIvern, and removes model versions** (DESIGN.md, "Files", "Models" and "The server"). Nothing deleted files, and nothing removed a model version (decision 28), so a tAIvern's bucket only grew: by each quest's pictures in and out, which in the maintainer's tAIvern is about a hundred quests a day, and by every model version ever added. The maintainer asked for "some sensible defaults with overrides per taivern".
    - **What keeps a file is a name.** An open quest names its input files and documents. An ended quest names them for the time inputs are kept, and its loot, output documents too, for the time loot is kept, both counted from its end. A model version names its files, and a removed one names them for the time model files are kept, counted from its removal. An upload link names its file until it expires. A file that came while nothing else named it, or after every other name ran out, as one uploaded again to replay a quest, names itself for a day after it came, so that a quest giver may upload before it posts, a peon before it reports done, and an agent before it adds a model; otherwise its own day doesn't count, so that a tAIvern that keeps no inputs deletes them as the quest ends. A file goes once its last name has run out: a file shared by hash between quests, or between a quest and a model, stays while any of them names it.
    - **The defaults, and the owner's times:** 30 days for inputs, 30 for loot and 7 for model files. The owner sets each for the tAIvern on its Settings tab (`PATCH /pools/{pool}/settings`), from none at all, deleted as the quest ends, to ten years; loot from an hour, so that a quest giver can still collect what it waited for. A null takes the server's default again. A changed time applies to every quest that has ended, as a bucket's lifecycle rule does, since an owner who shortens it wants the space now; the dashboard says so before it saves.
    - **Who deletes: the board, in its alarm, a few files at a time,** at most 25 a wake, within the requests a Cloudflare Worker may make in one, fewer where a delete takes more than one request (decision 62), and soon again while more are due. Not the bucket's lifecycle rules: a rule deletes by prefix and age and can't tell a file that another quest or a model still names; not every S3-compatible store has rules; and only the board can show on the dashboard what will go, what went and why. The board forgets a file before it deletes the bytes, and holds it again if the store refuses, to try later; a new upload of the file waits until the delete is done. The board also aborts uploads in parts that were never completed, once their links expire, which some stores would keep, and charge for, without end.
    - **Replaying, once the files are gone** (principle 5 and decision 9): the quest's record stays on the board, with every hash, its model version and its attempts, so what it ran with is still known. Its inputs, its loot and the seed and settings its output documents held (decision 55) are gone from the store, and only whoever kept them can replay it, as a quest giver keeps its loot. A quest's view says until when its files are kept, and reading a file the board deleted answers `gone` (410), with when and why, rather than "not found".
    - **Removing a model version is the owner's,** or an admin's, on the dashboard or with an account key (`DELETE /pools/{pool}/models/{name}/versions/{n}`, and `DELETE /pools/{pool}/models/{name}` for a model and all its versions). A removed version stays on the board as a record, its number is never given again, and no new quest runs with it; the quests that ran with it keep their own copy of it. The version a name points at goes only with its model, and no version goes while an open quest runs with it.
    - **Since the change:** the quests that ended before it count from the change, so that nothing they named goes until their times have passed since then.
    - **A bucket two tAIverns share:** each file is kept by its hash, under the same key in any tAIvern, so a file that one tAIvern no longer names may be another's. Each board marks the bucket as its own, with an object under `taiverns/claims/`, and deletes only while its mark is the only one there and has been for a day; otherwise it deletes nothing, and its Storage tab says why. Disconnecting the bucket takes the mark away.
    - **The peon's loot needs no limit:** a peon whose quest giver is away keeps a quest's loot only for `KeepLoot`, 10 minutes by default, then fails the attempt and deletes the quest's work folder (decision 34).
    - **Weighed:**
      - the bucket's lifecycle rules, for the reasons above;
      - deleting a quest's inputs as soon as it ends: by default, a quest then couldn't be replayed, nor its pictures shown on the dashboard, a day later. An owner may still choose it;
      - a time for each quest, given by its quest giver, as `clientAwaySeconds` is: the store is the owner's, who pays for it, and how long a quest giver's files stay in it is the owner's call; the dashboard would also have to explain each quest's own time;
      - letting the owner's quest givers remove versions, since they may add them: an agent that adds the models it needs shouldn't take away a version that other quests use, nor what replaying needs;
      - keeping the JSON documents longer than the files, for replaying, since they are small: they hold prompts and seeds, and an owner who shortens the times expects a quest's data to go;
      - removing a version for good: its number would be given again, and `name@3` would mean two things;
      - counting the quests that ended before the change from their own ends: the update would empty a tAIvern's bucket of all but its last month on the day it is deployed, before its owner has seen the times;
      - a folder for each tAIvern in the bucket (`files/<pool>/<sha256>`), so that tAIverns sharing a bucket never touch each other's files: every file already stored would have to move, and a file two tAIverns need would be stored twice in one bucket.
    - **Costs accepted:** a quest older than its times can't be replayed from the store, and the dashboard shows its hashes, not its pictures. A board that never wakes after the change leaves no mark, so a bucket it shares with one that does is guarded only once it wakes. A mark left in a bucket by a tAIvern that is gone, or on a server that is, stops the deleting until its owner removes it by hand, which the Storage tab tells them how to do.

62. **A tAIvern's store may also be a folder of its own in its owner's OneDrive or Google Drive, connected by signing in there; each kind of store is reached by a provider, and is one FileStore to the board** (DESIGN.md, "Files" and "Running a server"). It extends decision 36, where a store was an S3-compatible bucket alone. A quest giver in a cloud sandbox, such as a coding agent's session, whose traffic leaves only as HTTP(S) through a proxy, has no direct path to a peon at home (decision 34), so a quest's files need a store, and many owners have a OneDrive or a Google Drive where they have no bucket. The maintainer asked for both providers, end to end, and held that a new kind of store should be a small change: a big one would mean the abstractions were wrong.
    - **How a pool's owner connects one:** on the Storage tab they choose OneDrive or Google Drive and sign in there; the provider sends the browser back to the server, which keeps the account's tokens with the board, as it keeps a bucket's secret, and makes the pool's folder: `Apps/{the app's name}/{pool id}` in OneDrive, in the app's own folder, which is all the app may reach (`Files.ReadWrite.AppFolder`); `tAIverns/{pool id}` in Google Drive, among the files the app made (`drive.file`). Nothing to paste. Peons and quest givers set nothing up: they follow the links the server hands out, as for a bucket. Whoever runs the server registers one app with each provider, once, for all its owners.
    - **The abstraction that made it small:** a store's kind has a provider (`store-providers.ts`) that opens it, renews its access, tells two of them apart and shows it to its owner; the board, its deleting (decision 61) and the file routes see only a `FileStore`, whatever the kind. What was S3's alone and leaked past it went into the `FileStore`: the sizes it takes a file in, a part's link with headers of its own, and whether the parts are named by ETags. The peon and the .NET client need nothing of a new kind; the npm client and the dashboard don't ask a store that needs none for ETags (`UploadPlan.etags`). Signing in is OAuth's authorization code, written once for both (`oauth.ts`), with each provider's addresses and scopes as data. Another provider is one file.
    - **Links that need no key, where the provider has them:** OneDrive gives an upload session's URL, which takes the parts with no key, in order and under 60 MiB each, and a download URL, good for minutes. Google Drive gives a resumable session's URL for uploading, in one request, since it answers a part but the last with 308, which clients take as a refusal. It has no download link without a key: the server's link carries a short-lived access token, which the API takes as a query parameter.
    - **Weighed:**
      - **A Git repository as a store,** with its own access on each peon and quest giver and the server knowing nothing of it. Git moves packs of objects, not one file by HTTP, so reading or writing one file is each host's own API, and the store would be one per host; history doubles what the board keeps, and deleting (decision 61) means rewriting it; big files need LFS, which is an object store beside the repository. The maintainer's worry about the access was answered: a key to a repository for the files alone loses that repository at most, and a peon checks every file's sha256.
      - **FTP or SFTP:** a session in the cloud reaches nothing but HTTP(S) through its proxy, and a server of the owner's would need a port open to the internet.
      - **A store on the owner's machine through a tunnel** (MinIO behind Cloudflare Tunnel, say): it works today as a bucket, with no change, and keeps the files at home; it needs a tunnel and a machine that stays on. Still an owner's choice.
      - **Driving the session at home** (Claude Code's Remote Control, or a self-hosted environment for cloud sessions): the quest giver and the peon then share a network, and no store is needed. Still an owner's choice.
      - **Uploads through the Cloudflare Worker,** which would write to any provider with its own credentials: refused by the maintainer, as decision 31 keeps bytes off it.
      - **Dropbox:** its temporary links take a file of 150 MB at most without a key. Left for later, as one more provider.
      - **For Google Drive, the access on each machine,** each peon and quest giver signing in for itself, so that no token goes out with a link: more to set up on every machine, and the session in the cloud would have to keep a token of the owner's.
    - **Costs accepted:**
      - Google Drive's download link carries an access token that reaches every file the app made in the account, all the owner's tAIverns' in Google Drive, until it expires within the hour, where a bucket's link reaches one file. Fine for the owner's own peons; a peon of another user's should see a quest's inputs only once it takes the quest (decision 48), which is to settle before such tAIverns are built (DESIGN.md, open questions).
      - Neither provider checks a sha256 as it stores a file: an upload is checked by size, and every peon checks every file it downloads.
      - OneDrive keeps a deleted file in its recycle bin, where it counts against the owner's space for up to 30 days.
      - A provider that stops renewing the access, as once the owner takes the app's access away or Microsoft's refresh token lies unused for 90 days, leaves the tAIvern's files unreachable until the owner connects the store again.
      - The tests check the server, the clients, the peon and the dashboard against stand-ins built from the providers' documentation (`fake-accounts.ts`), not against Microsoft and Google themselves.
      - Each server that offers them registers its own apps; a Google app's consent screen must be published, and a work account's organisation may have to approve a Microsoft app.

## Research: what exists (December 2026)

These are notes from a web search on 2026-12-04, mostly from each project's own documentation and some from summaries of long pages. They record how each project fits tAIverns' needs; they are not reviews. They may be out of date or wrong, so check the source before relying on a detail.

### Systems that already run AI models

| | What it is | Why it didn't fit tAIverns |
|---|---|---|
| **AI Horde** | volunteers' GPUs for images and text. Kudos are earned by working (scaled by the job's cost, plus a little for time online), spent on priority, and never bought or sold. A trust system, separate from kudos, flags workers that return bad results; there are limits for new users and per IP. Its image worker (horde-worker-reGen) is built on ComfyUI through hordelib. | images and text only; Python; ComfyUI; made for a public crowd rather than private deployment; no levels or badges |
| **SwarmUI** | a .NET server that spreads generations across ComfyUI backends on many machines | ComfyUI; the server must reach every backend; images only |
| **ComfyUI-Distributed** | a ComfyUI extension: one master spreads a workflow's batch over GPUs on other machines | ComfyUI; the master reaches the workers |
| **LocalAI, distributed mode** | stateless frontends with a router that prefers a node with the model loaded, then disk space, then free VRAM, then the least busy; workers connect out; backends are installed on demand; PostgreSQL required; OpenAI-compatible API | a request is a long synchronous call, with no queue, progress or cancel suited to image jobs of several minutes; we found no documentation of image generation in distributed mode; without S3, staging models needs a port open on the worker |
| **GPUStack** | a cluster that deploys models on workers behind an OpenAI-compatible API; image generation through stable-diffusion.cpp | serves deployed models rather than queuing jobs; nodes must reach each other; with 8 GB cards and models of 11–27 GB it would keep deploying and undeploying |
| **Xinference** | a supervisor and workers serving models, image models among them | the same; Python |

### Runtimes

- **stable-diffusion.cpp's `sd-server`** (`examples/server`): the engine as an HTTP server.
  - Its own async API, `/sdcpp/v1/`:
    - `img_gen`, with an init image and strength, a mask and reference images;
    - a queue of jobs run one at a time;
    - `jobs/{id}` with progress (stage, steps, a preview), and `jobs/{id}/cancel`;
    - a model chosen per request.
  - It also has OpenAI-compatible image routes (synchronous, with no progress) and Automatic1111's `/sdapi/v1/`.
  - It supports many model families: SD 1.x to 3.5, FLUX, Qwen Image, Chroma, Wan and LTX video, and more. Its README warns that the API may change.
  - Not used, since everything runs in-process (decision 7), but it is the reference for what a stable-diffusion runtime offers.
- **studio-worker** (a Rust crate): a pull-based image worker that runs stable-diffusion.cpp's CLI once per job. Prior art for a pull worker on the same engine.

### General job queues

| | What it is | Why it didn't fit tAIverns |
|---|---|---|
| **Temporal** | durable workflows; workers long-poll over gRPC; heartbeats with progress, cancelling, retries; official .NET and TypeScript SDKs | payloads are limited to a few MB, with large ones stored externally; no notion of which worker has a model loaded (a queue per model comes close); a workflow engine to learn and run. It was the strongest candidate while ComfyUI was the runtime |
| **Hatchet** | a task queue on PostgreSQL, with worker labels, weighted affinity and worker slots | SDKs for Python, TypeScript, Go and Ruby; no .NET |
| **NATS JetStream** | a broker with pull consumers, which can be used as a lease queue (ack wait as the lease, "in progress" acks as heartbeats, a maximum number of deliveries as attempts), plus an object store and a key-value store; first-class .NET and JavaScript clients | a building block: the job states, the catalog and the SDKs would still be ours to write |
| **Windmill** | scripts in many languages, C# among them, with groups of workers by tag | remote workers that connect over HTTP are an Enterprise feature |
| **Kelpie** (Salad) | an open-source queue for long jobs on interruptible GPUs; its worker runs a command and syncs files with S3 | built around SaladCloud; runs a command per job |
| **ClearML** | agents pull from queues | Python, made for ML experiments |
| RabbitMQ, BullMQ, Celery, Hangfire | queues | workers need the broker or the database directly; mostly one language each |

### Networks with incentives, and without

- **Crypto:** AI Power Grid (a fork of AI Horde with a token), Bittensor subnets (paid in TAO), Golem (a compute marketplace with its own token).
- **No incentive:**
  - Petals (BitTorrent-style LLM inference over volunteer machines).
  - BOINC (the platform under SETI@home). Its credit has no value, and it checks results by sending the same work to several machines, which is worth copying.
- **Small and recent:** Helios, mycellm, GPUShare, Parallax, GPqUeue, gpuq.
- **Paid:** Salad, FAR Labs (companies that rent out idle consumer GPUs).

### What none of them does

None of them does all of this:

- one queue for one's own projects first;
- any AI task, through plugins;
- models fetched and cached by hash, with work going to the worker that holds the model;
- reputation that unlocks privileges, with no crypto;
- .NET and npm clients.

That is tAIverns' place.

### Sources

- AI Horde: [contributing workers](https://aihorde.net/contribute/workers), [the kudos economy](https://dbzer0.com/?p=20845), [worker docs](https://horde-sdk.readthedocs.io/en/latest/haidra-assets/docs/workers), [horde-worker-reGen](https://github.com/Haidra-Org/horde-worker-reGen)
- [SwarmUI](https://github.com/mcmonkeyprojects/SwarmUI), [ComfyUI-Distributed](https://github.com/robertvoy/ComfyUI-Distributed)
- LocalAI: [distributed mode](https://localai.io/docs/administration/distributed-mode/), [P2P](https://localai.io/features/distribute/), [image generation](https://localai.io/features/image-generation/)
- [GPUStack](https://github.com/gpustack/gpustack), [Xinference internals](https://inference.readthedocs.io/en/latest/development/xinference_internals.html)
- stable-diffusion.cpp: [repository](https://github.com/leejet/stable-diffusion.cpp), [sd-server README](https://github.com/leejet/stable-diffusion.cpp/blob/master/examples/server/README.md); [studio-worker](https://docs.rs/crate/studio-worker/latest)
- Temporal: [external storage](https://docs.temporal.io/external-storage); [Hatchet](https://github.com/hatchet-dev/hatchet); Windmill: [agent workers](https://www.windmill.dev/docs/core_concepts/agent_workers); [Kelpie](https://docs.salad.com/container-engine/how-to-guides/job-processing/kelpie)
- [AI Power Grid](https://github.com/AIPowerGrid/system-core), [Petals](https://github.com/bigscience-workshop/petals), [BOINC](https://boinc.berkeley.edu/), [GPUShare](https://github.com/Slaymish/GPUShare), [GPqUeue](https://github.com/bujol12/GPqUeue)

## Lessons to carry into the public version

- **Credit is a job's standard cost, not the time spent.** Otherwise slow GPUs earn the most (BOINC).
- **Check results by redundancy**, with similarity rather than equality: the same seed on two GPUs doesn't give the same result bit for bit. Compare images by perceptual hash or embeddings, embeddings by cosine, text by similarity. Check new workers often and trusted ones seldom.
- **Content safety decides whether a public image network survives.** AI Horde built its own filter against child sexual abuse material. Before opening, there must be prompt filters, output classifiers, a choice per worker of what it accepts, reports and bans.
- **Workers see the inputs.** Private quests go only to trusted workers.
- **Fake accounts farm reputation.** Give XP only for checked work, and limit new accounts.

## Code to reuse

The first plugin's engine already exists in another of the maintainer's projects and will be moved over. It is stable-diffusion.cpp through its C API, with the memory handling described above. The same project has:

- model downloads that resume where they broke off;
- a GPU lock, which tAIverns replaces;
- a job runner, which becomes a quest giver;
- matting pictures with ONNX Runtime, which the `onnx` plugin's `image.matte` was ported from (decision 52), and image-to-3D models on ONNX Runtime.

Agents on the maintainer's machine find where these are, and what each file holds, in `CLAUDE.local.md`, which isn't committed.

## Conventions

- **Long lines.** Don't break a statement across lines when the break shows no structure (constructor parameter lists, argument lists). The interesting part goes on the left.
- **Identity by object reference** in code, not by string ids. No display-name fields on types: labels come from the class. On the wire, ids are needed, of course.
- **No sentinel enum values** (`None`, `Empty`, `Default`) for absence: use a nullable field.
- **Extend through providers and typed extension points**, with one entry point per pluggable part. The `IPlugin` plugins work this way.
- **Tests test logic, not data.**
  - A test checks that what should happen happens: the job comes back, the worker that ran it is another one, the error is the one the plugin raised.
  - It never hard-codes a string or value the code under test produces, such as a message, a label, a name or a step of progress. It compares with what the test itself put in, or with what the code exposes for it (a constant, or the function that makes the value).
  - Nothing is left to chance, the clock or test order.
- **Generic examples.** Examples in docs and code are generic (`my-image-model`, "turn it into a watercolour"). They name no project and no model that anyone in particular runs.
