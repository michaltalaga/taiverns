// The foot of every page, small and quiet in the bottom left corner: the build the dashboard was made from, for whoever looks for it, a
// screenshot of a fault too, and the link to what the server keeps about its users (public/privacy.html).

/** The build's mark, written in when the dashboard is built or served (vite.config.ts, build-facts.ts): empty where there is none. */
declare const __BUILD_LABEL__: string;
/** The date and time of the build's commit, yyyy-MM-dd HH:mm; null where git could not say. */
declare const __BUILD_DATE__: string | null;

export function Footer() {
    return (
        <footer class="site-footer">
            {__BUILD_LABEL__ !== "" && (
                <span class="build-mark">
                    Build <code>{__BUILD_LABEL__}</code>
                    {__BUILD_DATE__ !== null && <time dateTime={__BUILD_DATE__.replace(" ", "T")}>{__BUILD_DATE__}</time>}
                </span>
            )}
            <a class="privacy-link" href="/privacy">
                Privacy
            </a>
        </footer>
    );
}
