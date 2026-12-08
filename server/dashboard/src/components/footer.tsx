// The foot of every page: the build the dashboard was made from, small and quiet in the bottom left corner, for whoever looks for it, a
// screenshot of a fault too.

/** The build's mark, written in when the dashboard is built or served (vite.config.ts, build-facts.ts): empty where there is none. */
declare const __BUILD_LABEL__: string;
/** The date and time of the build's commit, yyyy-MM-dd HH:mm; null where git could not say. */
declare const __BUILD_DATE__: string | null;

export function Footer() {
    if (__BUILD_LABEL__ === "") return null;
    return (
        <footer class="site-footer">
            <span class="build-mark">
                Build <code>{__BUILD_LABEL__}</code>
                {__BUILD_DATE__ !== null && <time dateTime={__BUILD_DATE__.replace(" ", "T")}>{__BUILD_DATE__}</time>}
            </span>
        </footer>
    );
}
