// Writes dist/THIRD-PARTY-NOTICES.md after the build: the package bundles the code of others (werift's layers for direct
// transfer, and what they use), and their licences ask that their notices go with it. The list comes from the bundle
// itself, which names each module it took from node_modules, so it can't fall behind what is bundled.
//
//   node scripts/notices.mjs (npm run build runs it)

import { existsSync, readFileSync, readdirSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const client = dirname(dirname(fileURLToPath(import.meta.url)));
const bundle = readFileSync(join(client, "dist", "index.mjs"), "utf8");
const names = [...new Set([...bundle.matchAll(/node_modules\/((?:@[\w.-]+\/)?[\w.-]+)/g)].map((match) => match[1]))].sort();

/** The package's folder, where Node would find it from here. */
function folderOf(name) {
    for (let folder = client; ; folder = dirname(folder)) {
        const candidate = join(folder, "node_modules", name);
        if (existsSync(join(candidate, "package.json"))) return candidate;
        if (dirname(folder) === folder) throw new Error(`The bundle holds ${name}, which isn't installed.`);
    }
}

/** MIT's own text, for a package that says it is MIT and ships no licence file. */
const mit = (holder) => `Copyright (c) ${holder}

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation
files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy,
modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the
Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.`;

const sections = names.map((name) => {
    const folder = folderOf(name);
    const manifest = JSON.parse(readFileSync(join(folder, "package.json"), "utf8"));
    const file = readdirSync(folder).find((entry) => /^(licen[cs]e|copying)(\.(md|txt))?$/i.test(entry));
    const author = typeof manifest.author === "string" ? manifest.author.replace(/\s*<[^>]*>/, "") : manifest.author?.name;
    let text;
    if (file !== undefined) text = readFileSync(join(folder, file), "utf8").trim();
    else if (manifest.license === "MIT" && author !== undefined) text = mit(author);
    else throw new Error(`${name} ships no licence file, and its licence is ${manifest.license ?? "not given"}: say what its notice is.`);
    const repository = typeof manifest.repository === "string" ? manifest.repository : manifest.repository?.url;
    return `## ${name} ${manifest.version}\n\n${manifest.license ?? "See below."}${repository ? `, ${repository.replace(/^git\+/, "")}` : ""}\n\n\`\`\`\n${text}\n\`\`\``;
});

writeFileSync(join(client, "dist", "THIRD-PARTY-NOTICES.md"), `# Third-party notices\n\n@taiverns/client bundles the code of these packages, under their own licences.\n\n${sections.join("\n\n")}\n`);
console.log(`dist/THIRD-PARTY-NOTICES.md: ${names.join(", ")}`);
