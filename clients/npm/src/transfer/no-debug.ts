// What the build puts in place of the `debug` package, which werift logs through: loggers that log nothing. The package
// bundles everything it uses, and `debug` would bring along a `require` of `supports-color` that the bundle can't keep.

/** A logger of `debug`'s shape that drops what it is given. */
export function debug(_namespace: string): ((...args: unknown[]) => void) & { enabled: boolean } {
    return Object.assign(() => {}, { enabled: false });
}

export default { debug };
