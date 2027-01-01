// Which icon a quest's kind is shown with, so that kinds are told apart at a glance down a list. A kind of its own has
// its own icon; a new kind of a known family, such as `image.upscale`, has its family's until it is given one; any other
// kind has the plain one. A new icon is a new entry here and a new drawing in components/kind-icon.tsx.

export type KindIconName = "image" | "image.generate" | "image.edit" | "image.matte" | "image.embed" | "image.detect" | "mesh" | "mesh.generate" | "mesh.reconstruct" | "mesh.rig" | "music" | "sound" | "speech" | "video" | "chat" | "plain";

/** The kinds that have an icon of their own. */
const ownIcons: Readonly<Record<string, KindIconName>> = {
    "image.generate": "image.generate",
    "image.edit": "image.edit",
    "image.matte": "image.matte",
    "image.embed": "image.embed",
    "image.detect": "image.detect",
    "mesh.generate": "mesh.generate",
    "mesh.reconstruct": "mesh.reconstruct",
    "mesh.rig": "mesh.rig",
    "llm.chat": "chat",
};

/** The families of kinds, by the part of a kind before its first dot, and the icon a kind of theirs has otherwise. */
const familyIcons: Readonly<Record<string, KindIconName>> = {
    image: "image",
    mesh: "mesh",
    music: "music",
    sound: "sound",
    speech: "speech",
    video: "video",
    llm: "chat",
};

/** The icon a kind is shown with, and the family it is coloured by: null for a kind of no known family. */
export function kindIcon(kind: string): { name: KindIconName; family: string | null } {
    const prefix = kind.split(".")[0]!;
    const family = Object.hasOwn(familyIcons, prefix) ? prefix : null;
    const name = (Object.hasOwn(ownIcons, kind) ? ownIcons[kind] : family === null ? null : familyIcons[family]) ?? "plain";
    return { name, family };
}
