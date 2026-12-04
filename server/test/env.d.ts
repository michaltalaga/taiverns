import type { Env as ServerEnv } from "../src/env";

declare global {
    namespace Cloudflare {
        interface Env extends ServerEnv {}
        interface GlobalProps {
            mainModule: typeof import("../src/index");
            durableNamespaces: "PoolObject" | "DirectoryObject";
        }
    }
}
