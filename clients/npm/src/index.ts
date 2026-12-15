// @taiverns/client: post AI jobs to a tAIvern, follow them and collect their results (DESIGN.md, "The clients").

export { connectionStringVariable } from "@taiverns/shared";
export { type CallOptions, JobFailedError, TaivernsError, type WebSocketConstructor, type WebSocketLike } from "./api";
export { hasEnded, type JobOptions, type LocalModelFile, type NewModelVersion, type NewTodo, openStates, type PostOptions, PostedJob, TaivernsClient, type TaivernsClientOptions, type UploadedTodo } from "./client";
export { maxJobFiles, maxJsonBytes, maxTagLength, maxTags, maxTodos } from "@taiverns/shared";
export { type FileInput, sha256Of } from "./files";
export { type HubFile, type HubModel, HuggingFace, type HuggingFaceOptions } from "./hugging-face";
export type * from "./wire";
