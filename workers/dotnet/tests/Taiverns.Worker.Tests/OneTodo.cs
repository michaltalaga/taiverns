using System.Text.Json.Nodes;

namespace Taiverns.Worker.Tests;

/// <summary>Jobs of one todo, as most of the plugins' tests run them, and that todo's result.</summary>
internal static class OneTodo
{
    public static Job Job(string id, string kind, JsonNode? input, IReadOnlyList<FileInfo> files, ModelFiles? model, int attempt, DateTimeOffset? deadlineAt) => new(id, kind, [new Todo(1, input, files)], model, attempt, deadlineAt);

    /// <summary>The job's one todo's result; when the todo failed, its error, thrown as the plugin raised it.</summary>
    public static async Task<TodoResult> OnlyAsync(this Task<JobResult> running)
    {
        var todo = Assert.Single((await running).Todos);
        return todo.Error is { } error ? throw error : todo;
    }
}
