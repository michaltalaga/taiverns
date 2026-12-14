// Signing a pool's owner in to an account that holds the pool's files, OneDrive or Google Drive (CONTEXT.md, decision
// 62), with OAuth 2.0's authorization code: the server sends the owner's browser to the provider with a state, the
// provider sends it back to the server's `/oauth/{kind}` with a code, and the server redeems the code, with the secret of
// the app registered there for it, for an access token and a refresh token, which renews it. What differs between
// providers is data: where to send the browser, the scopes, and the provider's own parameters.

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

/** What redeeming a code, or renewing, gives. */
export interface Tokens {
    accessToken: string;
    /** A renewal may give none, and the one before stays good. */
    refreshToken: string | null;
    expiresAt: number;
    /** The account, as the identity token names it: its email, or its user name; null when it named none. */
    account: string | null;
}

/** Where to send the owner's browser to sign in: the provider sends it back to `redirectUri` with a code and the state. */
export function authorizeUrl(app: OAuthApp, redirectUri: string, state: string): string {
    const url = new URL(app.authorizeUrl);
    const parameters = { client_id: app.clientId, response_type: "code", redirect_uri: redirectUri, scope: app.scopes.join(" "), state, ...app.authorizeParameters };
    for (const [name, value] of Object.entries(parameters)) url.searchParams.set(name, value);
    return url.toString();
}

/** Redeems the code the provider sent the browser back with. */
export function redeem(app: OAuthApp, code: string, redirectUri: string, fetch: FetchLike, now: number): Promise<Tokens> {
    return tokens(app, { grant_type: "authorization_code", code, redirect_uri: redirectUri }, fetch, now, "sign the tAIvern in");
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
    return {
        accessToken: answer.access_token,
        refreshToken: typeof answer.refresh_token === "string" ? answer.refresh_token : null,
        expiresAt: now + (typeof answer.expires_in === "number" ? answer.expires_in : Number(answer.expires_in ?? 3600)) * 1000,
        account: typeof answer.id_token === "string" ? accountOf(answer.id_token) : null,
    };
}

/**
 * The account an identity token names. The token came straight from the provider's token endpoint, over TLS, in answer
 * to the server's own secret: its signature has nothing more to prove.
 */
function accountOf(idToken: string): string | null {
    try {
        const payload = idToken.split(".")[1]!.replaceAll("-", "+").replaceAll("_", "/");
        const claims = JSON.parse(new TextDecoder().decode(Uint8Array.from(atob(payload.padEnd(Math.ceil(payload.length / 4) * 4, "=")), (char) => char.charCodeAt(0)))) as Record<string, unknown>;
        const account = claims.email ?? claims.preferred_username;
        return typeof account === "string" ? account : null;
    } catch {
        return null;
    }
}
