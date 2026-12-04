// Keys and upload tokens: random secrets, stored only as their sha256.

const encoder = new TextEncoder();

/** 32 random bytes in base64url after a prefix that says what the secret is, such as "taiverns_". */
export function newSecret(prefix: string): string {
    const bytes = crypto.getRandomValues(new Uint8Array(32));
    return prefix + btoa(String.fromCharCode(...bytes)).replaceAll("+", "-").replaceAll("/", "_").replaceAll("=", "");
}

export async function sha256Hex(text: string): Promise<string> {
    const digest = await crypto.subtle.digest("SHA-256", encoder.encode(text));
    return [...new Uint8Array(digest)].map((byte) => byte.toString(16).padStart(2, "0")).join("");
}

/** Compares two secrets in constant time, by their hashes, which have the same length whatever the secrets'. */
export async function sameSecret(a: string, b: string): Promise<boolean> {
    const [hashA, hashB] = await Promise.all([crypto.subtle.digest("SHA-256", encoder.encode(a)), crypto.subtle.digest("SHA-256", encoder.encode(b))]);
    return crypto.subtle.timingSafeEqual(hashA, hashB);
}
