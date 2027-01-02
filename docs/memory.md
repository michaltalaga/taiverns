# Shared memory

Lasting decisions, Michal's preferences and hard-won facts, one line each. Every session loads this file through `CLAUDE.md`. Don't repeat what the code, `CLAUDE.md` or the git history already says.

## Preferences

- Node: always the latest release, pinned in `.nvmrc`.
- "The panel" can mean the peon's own page (its Now, Quests and Setup tabs), not only the dashboard: check which before changing either.
- A workflow runs by itself, on a push or a schedule: Michal doesn't want ones he has to start (2027-01-01).

## Learned

- E2E in a Claude cloud session: Playwright's own browser isn't installed. Run it with a temporary config whose `launchOptions.executablePath` is `/opt/pw-browsers/chromium_headless_shell-*/chrome-headless-shell-linux64/chrome-headless-shell`; the full `/opt/pw-browsers/chromium` fails every test on a favicon 404.
- Dashboard screenshots in a Claude cloud session: `system-ui` there is Inter, on CI DejaVu Sans, so baselines come out a few pixels off. Run Playwright with `FONTCONFIG_FILE` pointing at a config that includes `/etc/fonts/fonts.conf` and `<rejectfont>`s the `Inter` and `Inter Display` families, and `Noto Sans` where `fc-match system-ui` then gives that: CI's baselines then pass, and new ones match CI's.
- The dashboard's `@playwright/test` is no longer pinned to the Chromium cloud sessions have (1.66.0 wants build 1259; `/opt/pw-browsers` has 1243, and `cdn.playwright.dev` is blocked): run E2E with the temporary config above. CI's screenshots still pass on 1243 (2026-12-21).
- .NET in a Claude cloud session: `dotnet-install.sh --channel` fails, since `ci.dot.net` and `aka.ms` are blocked there. Give it `--version` (the `latest-sdk` of `https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json`) and `--azure-feed https://builds.dotnet.microsoft.com/dotnet`. Where `builds.dotnet.microsoft.com` is blocked too, Ubuntu's own `dotnet-sdk-10.0` from apt works (checked 2026-12-19).
- Lint is oxlint, not ESLint: typescript-eslint doesn't support TypeScript 7 (checked 2026-12). oxlint's type-aware rules run on tsgolint, which does.
- A Durable Object's SQLite counts as read every row a query visits, index entries too, so a `count(*)` reads every row it counts; a test sees a query's cost in its cursor's `rowsRead` (`server/api/test/reads.test.ts`).
- In a Claude cloud session `MachineTests.The_system_probe_finds_some_ram_free_and_no_more_than_the_machine_has` fails on a clean `main`: the container reports more RAM free than its 10 GB total (2026-12-19). The ContractTests' npm client tests need `npm run build -w @taiverns/client` first.
- The sa3-cpp plugin's contract test makes real sounds in a Claude cloud session, on the CPU: give it the plugin's Linux Vulkan build and a Small model's GGUF files from Hugging Face (`TAIVERNS_SA3_ENGINE`, `TAIVERNS_SA3_MODEL`); three sounds of 2.5 s take a minute (2027-01-01).
- The acestep-cpp plugin's contract test makes real songs in a Claude cloud session, on the CPU: give it the plugin's Linux Vulkan build (it needs `libvulkan1` from apt) and the smallest GGUF files (the 0.6B LM, a Q4 turbo) in `TAIVERNS_ACESTEP_ENGINE` and `TAIVERNS_ACESTEP_MODEL`; two songs of 10 s take three minutes (2027-01-01).
- GitHub Actions from a Claude cloud session: a job's log can be read while it runs (`gh api repos/<owner>/<repo>/actions/jobs/<id>/logs`, some minutes behind), but a run's artifacts can't be downloaded, as their host is blocked; a release's files can (2027-01-01).
- The bloodshot plugin's contract test makes a real film in a Claude cloud session, on the CPU, in a minute: give `TAIVERNS_BLOODSHOT_ENGINE` the unpacked Linux pack of `bloodshot-engine`'s release (bwrap works there as root and as another user); the sandbox's test in Taiverns.Worker.Tests runs with it too (2027-01-01).
- A Claude cloud session can't make, edit or delete GitHub releases (403): a workflow makes them, on a push or a schedule (2027-01-01).
- A Claude cloud session can't delete branches on GitHub: `git push` of a deletion gets a 403 from the session's git proxy. A Remote Control session on Michal's PC can, with the GitHub login there (2027-01-01).
- On Windows only an administrator, or a person with Developer Mode on, may make symbolic links. GitHub's Windows runner has both, so a peon's step that makes one passes CI and fails on a person's PC: xwin's own layout did (2027-01-01).
- The llama-cpp plugin's contract test makes real speech in a Claude cloud session, on the CPU: give it the plugin's Linux Vulkan build (it needs `libvulkan1` from apt) and VoxCPM2's GGUF files (a Q8 main file and the mmproj, 3.6 GB) in `TAIVERNS_LLAMA_ENGINE` and `TAIVERNS_VOXCPM_MODEL`; four recordings take two minutes (2027-01-01).
- Claude Code cuts an MCP server's instructions, and each tool's description, off at 2 KB: what an agent must know goes at their start, and a test holds `taiverns mcp` to it (2027-01-02).
- A peon lists every GPU Vulkan finds, a processor's own graphics among them, with the machine's RAM as their memory: what fits goes by the GPU its engines run on, NVIDIA's first (2027-01-02).
