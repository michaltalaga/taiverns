// Deleting a peon that won't come back, from its card, by its own user or an admin (CONTEXT.md, decision 83): its key is
// revoked, so it goes from every tAIvern it serves; what it ran stays under its name, or moves to another of its user's peons.

import type { WorkerStatus } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { type PoolNames, useMe } from "../context";
import { useAction } from "../hooks";
import { pairedAgain, peonsToMoveTo } from "../peons";
import { ErrorNote } from "./ui";

export function DeletePeon({ worker, poolId, names }: { worker: WorkerStatus; poolId: string; names: PoolNames }) {
    const me = useMe();
    const [asking, setAsking] = useState(false);
    if (!me.admin && worker.accountId !== me.account.id) return null;
    if (asking) return <DeleteForm worker={worker} poolId={poolId} names={names} onCancel={() => setAsking(false)} />;
    return (
        <div>
            <button type="button" class="button button-small button-danger" onClick={() => setAsking(true)}>
                Delete
            </button>
        </div>
    );
}

/** Asks what becomes of the peon's quests, having picked its namesake to take them: the same machine's peon, paired again as a new one. */
function DeleteForm({ worker, poolId, names, onCancel }: { worker: WorkerStatus; poolId: string; names: PoolNames; onCancel: () => void }) {
    const name = names.key(worker.id);
    const others = peonsToMoveTo(names.keys, worker, poolId);
    const [runsTo, setRunsTo] = useState(pairedAgain(others, name)?.id ?? "");
    const remove = useAction(async () => {
        await api.deletePeon(worker.accountId, worker.id, runsTo === "" ? null : runsTo);
        await names.refresh();
    });
    const select = `runs-of-${worker.id}`;
    return (
        <form
            class="form delete-peon"
            aria-label={`Delete ${name}`}
            onSubmit={(event) => {
                event.preventDefault();
                void remove.run();
            }}
        >
            <p class="small">
                <strong>Delete {name}?</strong> It goes from every tAIvern it serves, and its key stops working for good: to use its machine again, pair it as a new peon.
            </p>
            {others.length > 0 && (
                <>
                    <label for={select}>The quests it ran, and their stats</label>
                    <select id={select} value={runsTo} onChange={(event) => setRunsTo((event.target as HTMLSelectElement).value)}>
                        <option value="">Stay under its name</option>
                        {others.map((peon) => (
                            <option key={peon.id} value={peon.id}>
                                Move to {peon.name === name ? `the other ${name}` : peon.name}
                            </option>
                        ))}
                    </select>
                    {runsTo !== "" && <p class="muted small">They move in every tAIvern, and can't be moved back.</p>}
                </>
            )}
            <ErrorNote error={remove.error} />
            <div class="form-actions">
                <button type="submit" class="button button-small button-danger" disabled={remove.busy}>
                    Delete the peon
                </button>
                <button type="button" class="button button-small" onClick={onCancel}>
                    Cancel
                </button>
            </div>
        </form>
    );
}
