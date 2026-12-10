// The wire types a quest giver reads and writes. They are the server's own, from server/shared (CONTEXT.md, decision 20),
// which isn't published: the package's build bundles them into its .d.ts. Plain words throughout: a tAIvern is a pool,
// a quest is a job, a peon is a worker, its loot is the job's result.

import type { JobError, Json, Sha256 } from "@taiverns/shared";

export type {
    AddModelVersionRequest,
    Attempt,
    AttemptOutcome,
    ErrorCode,
    Instant,
    Job,
    JobError,
    JobEvent,
    JobResult,
    JobState,
    JobSummary,
    Json,
    JsonFile,
    Model,
    ModelFile,
    ModelVersion,
    OutputDocument,
    Priority,
    PriorityClass,
    Progress,
    Requirements,
    RunRecord,
    Sha256,
    Todo,
    TodoResult,
    TransferPath,
    TransferRecord,
    UploadPart,
    UploadPlan,
    UploadResponse,
    Waiting,
    WaitingReason,
} from "@taiverns/shared";

/**
 * A todo's result, as the client reads it (`PostedJob.result`, `results`): the kind's own output, read as `T`, with the
 * seed and settings the plugin ran it with, and its output files by sha256; or why it failed. The server keeps only the
 * hash of its output document (`TodoResult`), which the client reads from the loot folder or the pool's store.
 */
export interface TodoOutput<T = Json> {
    output: T;
    seed: number | null;
    parameters: Json;
    files: Sha256[];
    error: null;
}

/** A todo that failed, as `PostedJob.results` reads it: why. Its job's other todos went on. */
export interface TodoFailure {
    output: null;
    seed: null;
    parameters: null;
    files: [];
    error: JobError;
}
