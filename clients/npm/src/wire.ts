// The wire types a quest giver reads and writes. They are the server's own, from server/shared (CONTEXT.md, decision 20),
// which isn't published: the package's build bundles them into its .d.ts. Plain words throughout: a tAIvern is a pool,
// a quest is a job, a peon is a worker, its loot is the job's result.

import type { Json, JobResult as WireJobResult } from "@taiverns/shared";

export type {
    AddModelVersionRequest,
    Attempt,
    AttemptOutcome,
    ErrorCode,
    Instant,
    Job,
    JobError,
    JobEvent,
    JobState,
    JobSummary,
    Json,
    Model,
    ModelFile,
    ModelVersion,
    Priority,
    PriorityClass,
    Progress,
    Requirements,
    RunRecord,
    Sha256,
    TransferPath,
    TransferRecord,
    UploadPart,
    UploadPlan,
    UploadResponse,
    Waiting,
    WaitingReason,
} from "@taiverns/shared";

/** A job's result, its loot: the kind's own output, read as `T`, and its output files by sha256. */
export type JobResult<T = Json> = Omit<WireJobResult, "output"> & { output: T };
