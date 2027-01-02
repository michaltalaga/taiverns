// The tAIvern's Models tab as its owner opens it: a model whose repository on Hugging Face holds a bigger file that should
// fit the peon's GPU, one that has the best already, and one whose file is in the tAIvern's store; and Hugging Face
// itself, answered in the browser.

import type { Page, Route } from "@playwright/test";
import type { AddModelVersionRequest, Gpu, Model, ModelFile, ModelVersion, WorkerStatus } from "@taiverns/shared";
import { board, now, peon, pool, signIn, workerStatus } from "./fake-server";

const hub = "https://huggingface.co";
const added = "2026-11-20T12:00:00.000Z";
const gb = 1e9;
const before = { commit: "a".repeat(40), at: "2026-10-05T12:00:00.000Z" };
const after = { commit: "b".repeat(40), at: "2026-11-28T12:00:00.000Z" };

interface Repository {
    files: Record<string, number>;
    licence: string;
}

/** What each repository holds: each file's path, and its size in GB. */
const repositories: Record<string, Repository> = {
    "my-org/my-speech-model-GGUF": { licence: "apache-2.0", files: { "my-speech-model-BF16.gguf": 2.9, "my-speech-model-F32.gguf": 5.8, "my-speech-model-Q4_K_M.gguf": 0.9, "my-speech-model-Q8_0.gguf": 1.6, "projector-BF16.gguf": 2 } },
    "my-org/my-image-model-GGUF": { licence: "mit", files: { "my-image-model-BF16.gguf": 23.8, "my-image-model-Q4_0.gguf": 6.7, "my-image-model-Q8_0.gguf": 12.1 } },
    "my-org/my-speech-model-2-GGUF": { licence: "my-new-licence", files: { "my-speech-model-2-BF16.gguf": 14.5, "my-speech-model-2-Q8_0.gguf": 7.7 } },
};

/** A file's hash, which the same path in the same repository always has. */
const hashOf = (path: string) => [...path].reduce((hash, letter) => (hash * 31n + BigInt(letter.charCodeAt(0))) % (1n << 256n), 7n).toString(16).padStart(64, "0");

const taken = (role: string, repo: string, path: string): ModelFile => ({ role, sha256: hashOf(path), size: Math.round(repositories[repo]!.files[path]! * gb), url: `${hub}/${repo}/resolve/${before.commit}/${path}`, path });

function version(name: string, files: ModelFile[], changes: Partial<ModelVersion>): ModelVersion {
    return { name, version: 1, plugin: "my-plugin", pluginVersion: null, kinds: ["speech.generate"], files, requirements: { vramGb: 6 }, licence: "apache-2.0", defaults: null, source: null, accountId: "account-1", keyId: null, createdAt: added, ...changes };
}

export const speechModel = version("my-speech-model", [taken("model", "my-org/my-speech-model-GGUF", "my-speech-model-Q8_0.gguf"), taken("mmproj", "my-org/my-speech-model-GGUF", "projector-BF16.gguf")], { source: `huggingface:my-org/my-speech-model-GGUF@${before.commit}` });
const imageModel = version("my-image-model", [taken("model", "my-org/my-image-model-GGUF", "my-image-model-Q8_0.gguf")], { kinds: ["image.generate"], licence: "mit", source: `huggingface:my-org/my-image-model-GGUF@${before.commit}` });
const ownModel = version("my-own-model", [{ role: "model", sha256: hashOf("own"), size: 3 * gb, url: null, path: "my-own-model.gguf" }], { licence: null, requirements: {} });

const idlePeon = workerStatus({ key: peon, vramGb: [16] }, "idle");
/** A processor's own graphics, which the peon lists beside its GPU, with the machine's RAM as their memory: no engine runs on them. */
const processorGraphics: Gpu = { name: "my-processor-graphics", backends: ["vulkan"], vramTotalGb: 32, vramFreeGb: null };

/** The peon, with a 16 GB GPU, which says what its plugin's files are, and holds the speech model as it is now. */
const modelPeon: WorkerStatus = {
    ...idlePeon,
    machine: { ...idlePeon.machine!, gpus: [...idlePeon.machine!.gpus, processorGraphics] },
    plugins: [{
        name: "my-plugin",
        version: "1.2",
        kinds: ["speech.generate", "image.generate"],
        roles: [
            { role: "model", about: "The model's own weights.", required: true, patterns: ["my-*.gguf"] },
            { role: "mmproj", about: "The projector that goes with it.", required: false, patterns: ["projector*.gguf"] },
        ],
    }],
    modelsOnDisk: [{ name: speechModel.name, version: speechModel.version }, { name: ownModel.name, version: ownModel.version }],
};

/** Hugging Face's answer for a repository at a revision: what it holds, as of that commit. */
function metadata(route: Route): Promise<void> {
    const [, repo, revision] = /^\/api\/models\/([^/]+\/[^/]+)\/revision\/([^/?]+)/.exec(new URL(route.request().url()).pathname) ?? [];
    const repository = repositories[repo ?? ""];
    if (repository === undefined) return route.fulfill({ status: 404, json: { error: "Repository not found" } });
    const at = revision === before.commit ? before : after;
    return route.fulfill({
        json: { sha: at.commit, lastModified: at.at, gated: false, cardData: { license: repository.licence }, siblings: Object.entries(repository.files).map(([path, size]) => ({ rfilename: path, size: Math.round(size * gb), lfs: { sha256: hashOf(path), size: Math.round(size * gb) } })) },
    });
}

/** Signs in and opens the tAIvern's Models tab, at a fixed time; Hugging Face answers, unless it is `away`. Adds the versions it is asked to, as the server does, and keeps each request, for the test to check. */
export async function openModels(page: Page, away = false): Promise<{ asked: { name: string; request: AddModelVersionRequest }[] }> {
    const asked: { name: string; request: AddModelVersionRequest }[] = [];
    const versions = new Map([speechModel, imageModel, ownModel].map((model) => [model.name, [model]]));
    /** The version a name was pointed back at; it points at its newest where it wasn't. */
    const current = new Map<string, number>();
    const models = (): Model[] => [...versions].map(([name, all]) => ({ name, current: all.find((version) => version.version === current.get(name)) ?? all[0]!, versions: all.length, createdAt: added, updatedAt: added }));
    await page.clock.setFixedTime(new Date(now));
    await signIn(page);
    await page.route(`${hub}/api/models/**`, (route) => (away ? route.abort() : metadata(route)));
    await page.route(`**/pools/${pool.id}/board`, (route) => route.fulfill({ json: { ...board(0), workers: [modelPeon] } }));
    await page.route(`**/pools/${pool.id}/models`, (route) => route.fulfill({ json: models() }));
    await page.route(`**/pools/${pool.id}/models/*/versions`, (route) => {
        const name = new URL(route.request().url()).pathname.split("/").at(-2)!;
        const all = versions.get(name)!;
        if (route.request().method() === "GET") return route.fulfill({ json: all });
        const request = route.request().postDataJSON() as AddModelVersionRequest;
        asked.push({ name, request });
        const next = { ...all[0]!, ...request, version: all[0]!.version + 1, createdAt: new Date(now).toISOString() } as ModelVersion;
        versions.set(name, [next, ...all]);
        return route.fulfill({ status: 201, json: next });
    });
    await page.route(`**/pools/${pool.id}/models/*/current`, (route) => {
        const name = new URL(route.request().url()).pathname.split("/").at(-2)!;
        const { version } = route.request().postDataJSON() as { version: number };
        current.set(name, version);
        return route.fulfill({ json: models().find((model) => model.name === name) });
    });
    await page.goto(`/#/pools/${pool.id}/models`);
    return { asked };
}
