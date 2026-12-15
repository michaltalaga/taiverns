// Signing in to an account with a provider, with OAuth 2.0's authorization code: a pool's owner, to the account that holds
// the pool's files, OneDrive or Google Drive (CONTEXT.md, decision 62); and a user, to the dashboard, with Google,
// Microsoft or GitHub (decision 67). The server sends the browser to the provider with a state, the provider sends it
// back to the server with a code, and the server redeems the code, with the secret of the app registered there for it,
// for an access token, and a refresh token which renews it. What differs between providers is data: where to send the
// browser, the scopes, and the provider's own parameters.

import { BoardError } from "./errors";
import type { FetchLike } from "./s3-store";

/** An app of the server's, registered with a provider: its id and secret, from the Cloudflare Worker's secrets, and where the provider signs in. */
export interface OAuthApp {
    /** The provider's name, for what a person reads. */
    provider: string;
    clientId: string;
    clientSecret: string;
    authorizeUrl: string;
    tokenUrl: string;
    scopes: readonly string[];
    /** The provider's own parameters for the browser's way there, such as asking for a refresh token. */
    authorizeParameters: Record<string, string>;
}

/** The server's app with a provider, before what it asks for: one app may sign in for more than one thing, as Google's does for Drive and for signing users in. */
export type OAuthClient = Pick<OAuthApp, "clientId" | "clientSecret" | "authorizeUrl" | "tokenUrl">;

/** The app's id and secret from the Cloudflare Worker's secrets; null unless both are set. */
export function registered(clientId: string | undefined, clientSecret: string | undefined): Pick<OAuthApp, "clientId" | "clientSecret"> | null {
    return clientId === undefined || clientId === "" || clientSecret === undefined || clientSecret === "" ? null : { clientId, clientSecret };
}

/** What redeeming a code, or renewing, gives. */
export interface Tokens {
    accessToken: string;
    /** A renewal may give none, and the one before stays good. */
    refreshToken: string | null;
    expiresAt: number;
    /** The account, as the identity token names it: its email, or its user name; null when it named none. */
    account: string | null;
    /** The identity token's claims; null when the provider gave none, as one that isn't OpenID Connect doesn't. */
    claims: Record<string, unknown> | null;
}

/** Where to send the owner's browser to sign in: the provider sends it back to `redirectUri` with a code and the state. */
export function authorizeUrl(app: OAuthApp, redirectUri: string, state: string): string {
    const url = new URL(app.authorizeUrl);
    const parameters = { client_id: app.clientId, response_type: "code", redirect_uri: redirectUri, scope: app.scopes.join(" "), state, ...app.authorizeParameters };
    for (const [name, value] of Object.entries(parameters)) url.searchParams.set(name, value);
    return url.toString();
}

/** Redeems the code the provider sent the browser back with; `step` says what for, in a refusal. */
export function redeem(app: OAuthApp, code: string, redirectUri: string, fetch: FetchLike, now: number, step = "sign the tAIvern in"): Promise<Tokens> {
    return tokens(app, { grant_type: "authorization_code", code, redirect_uri: redirectUri }, fetch, now, step);
}

/** Renews the access token with the refresh token. A provider that refuses, as once the owner took the app's access away, is a BoardError "storeUnreachable" that says to sign in again. */
export function renew(app: OAuthApp, refreshToken: string, fetch: FetchLike, now: number): Promise<Tokens> {
    return tokens(app, { grant_type: "refresh_token", refresh_token: refreshToken }, fetch, now, "renew the tAIvern's access, which its owner gives back by connecting the store again");
}

async function tokens(app: OAuthApp, grant: Record<string, string>, fetch: FetchLike, now: number, step: string): Promise<Tokens> {
    const body = new URLSearchParams({ client_id: app.clientId, client_secret: app.clientSecret, scope: app.scopes.join(" "), ...grant });
    let response: Response;
    try {
        response = await fetch(new Request(app.tokenUrl, { method: "POST", headers: { "Content-Type": "application/x-www-form-urlencoded", Accept: "application/json" }, body }));
    } catch (error) {
        throw new BoardError("storeUnreachable", `Couldn't reach ${app.provider} to ${step}: ${error instanceof Error ? error.message : String(error)}`);
    }
    const answer = (await response.json().catch(() => ({}))) as Record<string, unknown>;
    if (!response.ok || typeof answer.access_token !== "string") {
        const why = [answer.error, answer.error_description].filter((part) => typeof part === "string").join(": ");
        throw new BoardError("storeUnreachable", `${app.provider} refused to ${step}: HTTP ${response.status}${why === "" ? "" : `, ${why}`}.`);
    }
    const claims = typeof answer.id_token === "string" ? claimsOf(answer.id_token) : null;
    const account = claims?.email ?? claims?.preferred_username;
    return {
        accessToken: answer.access_token,
        refreshToken: typeof answer.refresh_token === "string" ? answer.refresh_token : null,
        expiresAt: now + (typeof answer.expires_in === "number" ? answer.expires_in : Number(answer.expires_in ?? 3600)) * 1000,
        account: typeof account === "string" ? account : null,
        claims,
    };
}

/**
 * An identity token's claims; null when it can't be read. The token came straight from the provider's token endpoint,
 * over TLS, in answer to the server's own secret: its signature has nothing more to prove.
 */
function claimsOf(idToken: string): Record<string, unknown> | null {
    try {
        const payload = idToken.split(".")[1]!.replaceAll("-", "+").replaceAll("_", "/");
        const claims: unknown = JSON.parse(new TextDecoder().decode(Uint8Array.from(atob(payload.padEnd(Math.ceil(payload.length / 4) * 4, "=")), (char) => char.charCodeAt(0))));
        return typeof claims === "object" && claims !== null && !Array.isArray(claims) ? (claims as Record<string, unknown>) : null;
    } catch {
        return null;
    }
}
