import type { ModelVersion } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { TaivernsClient } from "../src/client";
import { HuggingFace } from "../src/hugging-face";
import { bytesOf, fakeFetch, json, webCryptoSha256 } from "./fakes";

const repo = "my-org/my-image-model";
const commit = "c".repeat(40);
const licence = "my-licence";

/** A hub with one repository at one commit: its weights in LFS, its config in Git, and a big file in Git. */
async function hubOf() {
    const weights = bytesOf(10_000, 5);
    const config = new TextEncoder().encode('{ "steps": 4 }');
    const lfsSha256 = await webCryptoSha256(weights);
    const metadata = {
        sha: commit,
        cardData: { license: licence },
        siblings: [
            { rfilename: "unet/model weights.safetensors", size: 134, lfs: { sha256: lfsSha256, size: weights.length, pointerSize: 134 } },
            { rfilename: "config.json", size: config.length },
            { rfilename: "big.bin", size: HuggingFace.maxHashedBytes + 1 },
        ],
    };
    const files: Record<string, Uint8Array> = { "unet/model weights.safetensors": weights, "config.json": config };
    const served = fakeFetch((request) => {
        if (request.url.pathname === `/api/models/${repo}/revision/main`) return json(metadata);
        const file = Object.entries(files).find(([path]) => decodeURIComponent(request.url.pathname) === `/${repo}/resolve/${commit}/${path}`);
        return file === undefined ? new Response(null, { status: 404 }) : new Response(file[1] as Uint8Array<ArrayBuffer>);
    });
    return { ...served, weights, config, hub: new HuggingFace({ hub: "http://hub.test/", fetch: served.fetch, token: "my-hub-token" }) };
}

describe("the Hugging Face hub", () => {
    it("reads a repository at its commit, with its licence and files", async () => {
        const { hub, weights, seen } = await hubOf();

        const model = await hub.read(repo);

        expect(model).toMatchObject({ repo, commit, licence });
        expect(model.files.find((file) => file.path.endsWith(".safetensors"))).toMatchObject({ size: weights.length, sha256: await webCryptoSha256(weights) });
        expect(seen[0]!.headers.get("Authorization")).toBe("Bearer my-hub-token");
    });

    it("takes an LFS file's hash from the metadata, and downloads only a small file kept in Git to hash it", async () => {
        const { hub, weights, config, seen } = await hubOf();
        const model = await hub.read(repo);

        const files = await hub.files(model, { diffusion: "unet/model weights.safetensors", config: "config.json" });

        expect(files.map(({ role, sha256, size }) => ({ role, sha256, size }))).toEqual([
            { role: "diffusion", sha256: await webCryptoSha256(weights), size: weights.length },
            { role: "config", sha256: await webCryptoSha256(config), size: config.length },
        ]);
        expect(files.map((file) => file.url)).toEqual([hub.fileUrl(model, "unet/model weights.safetensors").toString(), hub.fileUrl(model, "config.json").toString()]);
        expect(files.map((file) => file.path)).toEqual(["unet/model weights.safetensors", "config.json"]);
        expect(seen.filter((request) => request.url.pathname.includes("/resolve/")).map((request) => decodeURIComponent(request.url.pathname))).toEqual([`/${repo}/resolve/${commit}/config.json`]);
    });

    it("pins a file's URL to the commit, each part of its path escaped", async () => {
        const { hub } = await hubOf();
        const model = await hub.read(repo);

        const url = hub.fileUrl(model, "unet/model weights.safetensors");

        expect(url.pathname.split("/").map(decodeURIComponent)).toEqual(["", ...repo.split("/"), "resolve", commit, "unet", "model weights.safetensors"]);
    });

    it("refuses a file the repository lacks, or one too big to download just to hash it", async () => {
        const { hub } = await hubOf();
        const model = await hub.read(repo);

        await expect(hub.files(model, { diffusion: "missing.safetensors" })).rejects.toThrow();
        await expect(hub.files(model, { diffusion: "big.bin" })).rejects.toThrow();
    });

    it("adds a version with the hub's licence and the repository at its commit as its source, unless the version gives them", async () => {
        const { hub } = await hubOf();
        const posted = fakeFetch((request) => json({ ...(JSON.parse(new TextDecoder().decode(request.body)) as object) }, 201));
        const client = new TaivernsClient("http://taiverns.test", "my-pool", "my-key", { fetch: posted.fetch });
        const version = { plugin: "stable-diffusion-cpp", kinds: ["image.generate"] };

        const fromHub = (await client.addHuggingFaceModel("my-image-model", repo, { diffusion: "unet/model weights.safetensors" }, version, { hub })) as unknown as ModelVersion;
        const given = (await client.addHuggingFaceModel("my-image-model", repo, { diffusion: "unet/model weights.safetensors" }, { ...version, licence: "another licence", source: "my own notes" }, { hub })) as unknown as ModelVersion;

        expect(posted.seen.map((request) => request.url.pathname)).toEqual(["/pools/my-pool/models/my-image-model/versions", "/pools/my-pool/models/my-image-model/versions"]);
        expect([fromHub.licence, fromHub.source]).toEqual([licence, `huggingface:${repo}@${commit}`]);
        expect([given.licence, given.source]).toEqual(["another licence", "my own notes"]);
    });
});
