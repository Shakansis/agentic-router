using AgenticRouter.Api.Contracts;

namespace AgenticRouter.Api.Execution;

internal static class ExecutionTerminalState
{
  public static string From(ChatStreamEvent item) => item.Type switch
  {
    "request.cancelled" => "cancelled",
    "error" => "failed",
    "response.completed" when item.ExecutionSession?.State == "blocked"
      || item.ExecutionSession?.CompletionStatus?.StartsWith("blocked-", StringComparison.Ordinal) == true
      || item.SupervisionProgress?.State == "blocked" => "blocked",
    "response.completed" when item.ExecutionSession?.CompletionStatus == "partial-context-exhausted"
      || item.SupervisionProgress?.State == "partial" => "partial",
    "response.completed" => "completed",
    _ => "observed"
  };
}
