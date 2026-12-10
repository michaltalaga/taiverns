// A model version's files keep their names: each may have a path, relative, in folders or not ("onnx/model.onnx",
// "tokenizer.json"), under which the peon puts it in a folder of the version's own, so that files that find each other by
// name, such as an ONNX network and its weights, load as they are (CONTEXT.md, decision 54). The server checks a version's
// paths with this code, and the dashboard checks them with it as they are typed; the peon checks them again with the same
// rules (ModelFolders.cs), since it writes where they say.
//
// The rules keep a path inside the version's folder on every system, Windows above all: "/" between folders and nothing
// else, no "." or ".." among them, none of the characters Windows refuses, no part that Windows would change (one ending
// in a dot or a space) or reserves (CON, NUL, COM1…), and no two paths the same but for case, nor a file where another
// path has a folder.

/** The longest a file's path may be, in characters. */
export const maxModelFilePathLength = 255;

const refused = /[\\:*?"<>|\u0000-\u001f\u007f]/;
const reserved = /^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(\..*)?$/i;

/** What is wrong with a file's path, in plain words with how to fix it, or null when there is nothing. */
export function modelFilePathProblem(path: string): string | null {
    if (path === "") return "It needs a name, such as model.onnx.";
    if (path.length > maxModelFilePathLength) return `It is ${path.length} characters long; it may be at most ${maxModelFilePathLength}.`;
    if (path.startsWith("/")) return "It is a path from the model's own folder: start it with a folder or the file's name, not with /.";
    for (const part of path.split("/")) {
        if (part === "") return "Write it with one / between folders, and none at its end.";
        if (part === "." || part === "..") return "It stays in the model's own folder: no . or .. in it.";
        if (refused.test(part)) return 'Write it with / between folders, and none of \\ : * ? " < > | in it.';
        if (/[. ]$/.test(part)) return `"${part}" ends with a dot or a space, which Windows drops: take it off.`;
        if (reserved.test(part)) return `Windows keeps "${part}" for a device: name it otherwise.`;
    }
    return null;
}

/**
 * What is wrong with each of a version's paths, in their order, or null for each with nothing: its own problem, or another
 * path the same but for case, or one that has it as a folder.
 */
export function modelFilePathsProblems(paths: readonly string[]): (string | null)[] {
    const key = (path: string) => path.toLowerCase();
    const files = new Map<string, number>();
    const folders = new Set<string>();
    paths.forEach((path, index) => {
        if (!files.has(key(path))) files.set(key(path), index);
        const parts = path.split("/");
        for (let end = 1; end < parts.length; end++) folders.add(key(parts.slice(0, end).join("/")));
    });
    return paths.map((path, index) => {
        const own = modelFilePathProblem(path);
        if (own !== null) return own;
        if (files.get(key(path)) !== index) return `Another file has this name too${path === paths[files.get(key(path))!] ? "" : ", but for case, which Windows doesn't tell apart"}: name one of them otherwise.`;
        if (folders.has(key(path))) return "Another file's path has a folder by this name: name one of them otherwise.";
        return null;
    });
}

