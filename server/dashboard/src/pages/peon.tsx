// A peon, seen and controlled by its own user as on its machine: its own page, or why it can't be shown now.

import { useRef } from "preact/hooks";
import { api } from "../api";
import { PeonFrame } from "../components/peon-frame";
import { Empty, ErrorNote, Loading, NotFound, PageHeader, Status } from "../components/ui";
import { useMe, usePoolNames } from "../context";
import { useLoad } from "../hooks";
import { imagePullCommand, RELEASES, toolUpdateCommand } from "../peon-links";
import { peonControl } from "../peons";
import { href } from "../router";
import { activities } from "../words";

export function PeonPage({ poolId, peonId }: { poolId: string; peonId: string }) {
    const board = useLoad(() => api.board(poolId), [poolId], 3_000);
    const names = usePoolNames(poolId);
    const me = useMe();
    const worker = board.data?.workers.find((each) => each.id === peonId) ?? null;
    const name = names.key(peonId);
    const opened = useRef(false);
    const back = { href: href({ page: "pool", poolId, tab: "workers" }), label: "Peons" };
    if (worker === null) {
        return (
            <main class="page">
                <PageHeader back={back} title="Peon" />
                {board.data !== null ? <Empty title="This peon hasn't connected to this tAIvern." /> : board.error === null ? <Loading /> : <Empty title="This peon can't be shown.">{board.error.message}</Empty>}
            </main>
        );
    }
    const control = peonControl(worker, me.account.id);
    if (control === "notYours") return <NotFound />;
    const activity = activities[worker.activity];
    const away = control === "offline" || control === "connecting";
    if (control === "ready") opened.current = true;
    return (
        <main class="page">
            {/* The peon's own page says what it is doing itself. */}
            <PageHeader back={back} title={name} corner={control === "ready" ? undefined : <Status tone={activity.tone} label={activity.label} title={activity.meaning} pulse={worker.activity === "working"} />} />
            <ErrorNote error={board.error}>Can't refresh: {board.error?.message}</ErrorNote>
            {control === "offline" && <Empty title="This peon is offline.">You can control it here once it is back online.</Empty>}
            {control === "connecting" && <Loading label="The peon is connecting…" />}
            {control === "needsUpdate" && (
                <Empty title="Update this peon to control it from here.">
                    <p>
                        Its version{worker.version !== null && `, ${worker.version},`} can't be controlled from the dashboard yet. On its machine, get <a href={RELEASES}>the newest release</a>, or run <code>{toolUpdateCommand}</code>, or with Docker <code>{imagePullCommand}</code>; then start it again.
                    </p>
                </Empty>
            )}
            {/* Once open, it stays while the peon is away for a moment, as when it starts again with another plugin; a new version of the peon has a new page. */}
            {(control === "ready" || (away && opened.current)) && <PeonFrame key={worker.version ?? ""} poolId={poolId} peonId={peonId} name={name} away={away} />}
        </main>
    );
}
