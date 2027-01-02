# Taiverns.Worker

The peon of tAIverns: a worker that takes AI jobs (quests) from the tAIverns it serves and runs them on its machine's GPU, through the plugins built into it. Its command is `taiverns`.

tAIverns is one queue for every AI job of every project. A project posts a quest to a tAIvern, any free peon takes it, and the project collects the loot. A peon connects out to the server, so it needs no open port.

## Run it

This is the worker as a .NET tool, for machines with the .NET SDK (10 or newer). Without .NET, download the worker for your system from the repository's releases instead: one file, nothing to install.

```
dotnet tool install -g Taiverns.Worker
taiverns worker join https://my-taiverns.example/#/join/<code>
```

or, without installing it:

```
dnx Taiverns.Worker worker join https://my-taiverns.example/#/join/<code>
```

The join link comes from the tAIvern's Peons tab in the dashboard, and works once. The machine trades it for a key of its own and keeps it, so that from then on `taiverns worker` alone starts the peon. `taiverns worker --server <address>` pairs the machine instead: it shows a code that you approve in the dashboard.

The peon serves the tAIverns its key has joined, which it learns from the server, and hears when they change: add it to another of your tAIverns, or remove it, on that tAIvern's Peons tab, and it starts or stops taking its quests with no new command.

While it runs, the peon's page at http://localhost:8790 shows what it is doing: each quest's todos, with their inputs and pictures of their images. A watchdog starts the peon again if it crashes.

One peon runs on a machine at a time, unless each has a folder of its own: `taiverns worker` started where one already runs says which process it is, and ends. For a second peon on the machine, set `TAIVERNS_HOME` to another folder, where it joins or pairs for a key of its own. A key runs one peon at a time too: a peon whose key another peon connects with, on any machine, ends and says why.

## In Docker

The same peon is the Docker image `ghcr.io/michaltalaga/taiverns/worker`, which keeps its key, its model cache and its engines in a volume:

```
docker run -it --rm --gpus all -h $(hostname) -v taiverns:/data -p 127.0.0.1:8790:8790 ghcr.io/michaltalaga/taiverns/worker worker join https://my-taiverns.example/#/join/<code>
```

`--gpus all` hands it an NVIDIA GPU, with the NVIDIA Container Toolkit on Linux; `--device /dev/dri` an AMD or Intel one. Later, the same command with `worker` alone after the image starts it again.

## Plugins and their engines

The plugins built in are `stable-diffusion-cpp`, which makes and edits images; `onnx`, which runs models on ONNX Runtime, and makes a matte of each picture; `trellis-cpp`, which makes a textured 3D mesh of one picture, on a GPU; `sa3-cpp`, which makes music and sound effects with Stable Audio 3, on a GPU; `acestep-cpp`, which makes songs, sung or not, and covers of songs, with ACE-Step 1.5, on a GPU; and `llama-cpp`, which reads a script aloud with VoxCPM2, on a GPU. `--plugin` turns a plugin on, such as `taiverns worker --plugin stable-diffusion-cpp`. A plugin with a native engine gets it the first time: the worker says which build of the engine suits the machine's GPU, and why, and how big it is, then asks before it downloads it. Answer at the command line or on the peon's page; `--yes` downloads without asking. The build is checked against its sha256 and kept in `engines` in the peon's home (`taiverns` in the user's local application data, or the folder `TAIVERNS_HOME` names), where every copy of the worker that shares the home finds it; one already in `engines` beside the worker is found too. `--engine-build` picks another build of the same release, and `--engine <folder>` gives a build of your own, at your own risk. `taiverns engine check <folder> --plugin <name>` tells whether a build loads.

## Model files you already have

A peon downloads a model's files by their sha256 into its cache. `--models <folder>`, once for each folder, points it at model files already on the machine: it uses a file there in place of downloading one with the same sha256. It hashes only the files of the size it needs, once, and never changes or deletes them.

## More

`taiverns` with no arguments lists every option. The repository holds the design, the server and the client packages. The licence is MIT.
