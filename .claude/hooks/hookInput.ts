// What Claude Code sends a hook on standard input: the tool and what it was asked to do.

/** The part of a tool call the hooks read. */
export interface ToolInput {
    file_path?: string;
    notebook_path?: string;
}

export interface HookInput {
    hook_event_name?: string;
    tool_name?: string;
    tool_input?: ToolInput;
}

export async function readHookInput(): Promise<HookInput> {
    let text = "";
    for await (const chunk of process.stdin) text += chunk;
    return JSON.parse(text) as HookInput;
}
