// The kinds of store a pool's owner may connect (CONTEXT.md, decisions 36 and 62), each reached by its provider: an
// S3-compatible bucket, connected with a key the owner pastes; or a folder of the pool's own in the owner's OneDrive or
// Google Drive, connected by signing in there (oauth.ts). Whatever the kind, the board and the file routes see a
// FileStore, which hands out links that need no key of the server's. Another account's kind is one AccountService.

import type { AccountStoreKind, PoolStore } from "@taiverns/shared";
import type { AccountConfig, StoreConfig, StoreConfigRow } from "./board-store";
import type { Env } from "./env";
import { BoardError } from "./errors";
import type { FileStore } from "./file-store";
import { googleDrive } from "./google-drive-store";
import { authorizeUrl, type OAuthApp, redeem, renew } from "./oauth";
import { oneDrive } from "./onedrive-store";
import type { S3Credentials } from "./presign";
import { type FetchLike, probe, probeTimeoutMs, S3Store } from "./s3-store";

/** An access token is renewed once it has less than this left, so that a link handed out with it lasts a while. */
export const renewBeforeMs = 10 * 60 * 1000;

/** A store in an account its owner signs in to: the pool gets a folder of its own there. One for each provider. */
export interface AccountService {
    kind: AccountStoreKind;
    /** The provider's name, for what a person reads. */
    name: string;
    /** The server's app registered with the provider; null when none is, and the server offers no such store. */
    app: OAuthApp | null;
    /** The pool's folder in the account, made if it isn't there: its id, and the folder as its owner finds it. */
    folder(accessToken: string, poolId: string, fetch: FetchLike): Promise<{ folderId: string; folder: string }>;
    open(config: AccountConfig, fetch: FetchLike, origin: string | null): FileStore;
}

/** How the server reaches the stores: the providers' apps, from the Cloudflare Worker's secrets, and the network. */
export class StoreProviders {
    private readonly accounts: Record<AccountStoreKind, AccountService>;

    /** `origin`: the server's, which a browser uploading from the dashboard sends; null where no browser is. */
    constructor(env: Env, private readonly fetch: FetchLike, private readonly now: () => number, private readonly origin: string | null = null) {
        this.accounts = { onedrive: oneDrive(env), googleDrive: googleDrive(env) };
    }

    open(config: StoreConfig): FileStore {
        if (config.kind === "s3") return new S3Store(config, this.fetch, () => new Date(this.now()));
        return this.accounts[config.kind].open(config, this.fetch, this.origin);
    }

    /** The config with an access token good for a while yet, renewed if it isn't; a bucket's key doesn't expire. */
    async fresh<C extends StoreConfig>(config: C): Promise<C> {
        if (config.kind === "s3" || config.accessExpiresAt - this.now() > renewBeforeMs) return config;
        const tokens = await renew(this.app(config.kind), config.refreshToken, this.fetch, this.now());
        return { ...config, accessToken: tokens.accessToken, accessExpiresAt: tokens.expiresAt, refreshToken: tokens.refreshToken ?? config.refreshToken };
    }

    /** Checks that a bucket works before it is connected: puts one object in it and deletes it again. */
    async probeBucket(credentials: S3Credentials): Promise<void> {
        await probe(new S3Store(credentials, (request) => this.fetch(new Request(request, { signal: AbortSignal.timeout(probeTimeoutMs) })), () => new Date(this.now())));
    }

    /** Where to send the owner's browser to sign in to an account of `kind`. `storeNotOffered` when the server has no app with that provider. */
    authorizeUrl(kind: AccountStoreKind, redirectUri: string, state: string): string {
        return authorizeUrl(this.app(kind), redirectUri, state);
    }

    /** Redeems the code the provider sent the browser back with, makes the pool's folder in the account, and checks it takes a file and gives it back. */
    async connect(kind: AccountStoreKind, code: string, redirectUri: string, poolId: string): Promise<AccountConfig> {
        const service = this.accounts[kind];
        const tokens = await redeem(this.app(kind), code, redirectUri, this.fetch, this.now());
        if (tokens.refreshToken === null) throw new BoardError("storeUnreachable", `${service.name} gave no refresh token, without which the tAIvern loses its access within the hour. Take the app's access away in the account's settings, and connect again.`);
        const config: AccountConfig = { kind, account: tokens.account, ...(await service.folder(tokens.accessToken, poolId, this.fetch)), refreshToken: tokens.refreshToken, accessToken: tokens.accessToken, accessExpiresAt: tokens.expiresAt };
        await probe(this.open(config));
        return config;
    }

    private app(kind: AccountStoreKind): OAuthApp {
        const service = this.accounts[kind];
        if (service.app === null) throw new BoardError("storeNotOffered", `This server offers no ${service.name} store: no app of its own is registered with ${service.name}. Its admin registers one, and sets its id and secret as the Cloudflare Worker's secrets (DESIGN.md, "Running a server").`);
        return service.app;
    }
}

/** Where a store's files are: two configs with the same place are one store, as two keys to one bucket are. */
export function storePlace(config: StoreConfig): string {
    return config.kind === "s3" ? `${config.endpoint}/${config.bucket}` : `${config.kind}:${config.folderId}`;
}

/** What the pool's owner is shown of its store: no secret, and no token. */
export function storeView(config: StoreConfigRow): PoolStore {
    const connectedAt = new Date(config.connectedAt).toISOString();
    if (config.kind === "s3") return { kind: "s3", endpoint: config.endpoint, bucket: config.bucket, accessKeyId: config.accessKeyId, region: config.region, connectedAt };
    return { kind: config.kind, account: config.account, folder: config.folder, connectedAt };
}
