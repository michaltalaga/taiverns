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

While it runs, the peon's page at http://localhost:8790 shows what it is doing. A watchdog starts the peon again if it crashes.

## More

`taiverns` with no arguments lists every option. The repository holds the design, the server and the client packages. The licence is MIT.
