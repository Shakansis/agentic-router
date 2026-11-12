using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgenticRouter.Api.Browser;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;

namespace AgenticRouter.Api.Chat;

public sealed partial class ChatStreamService
{
  private readonly AgentBrowserService _agentBrowser;
  private bool HasBrowserTool => _toolWindow?.Context.ToolId == "agent-browser";
  private sealed class BrowserToolResult
  {
    public BrowserActionResult? Result { get; set; }
    public LocalActionException? Failure { get; set; }
    public bool Succeeded => Result is not null && Failure is null;
    public string Output => Failure is null ? JsonSerializer.Serialize(Result, new JsonSerializerOptions(JsonSerializerDefaults.Web))
      : $"{Failure.Stage}: {Failure.Message}";
  }

  private async IAsyncEnumerable<ChatStreamEvent> StreamBrowserActionAsync(ChatRequest request, JsonElement arguments,
    string requestId, string model, string? intention, Stopwatch stopwatch, BrowserToolResult result,
    [EnumeratorCancellation] CancellationToken cancellationToken)
  {
    BrowserActionPlan? plan = null;
    try
    {
      if (!HasBrowserTool) throw new LocalActionException("browser-unavailable", "Attach Agent Browser to this turn before using browser_action.");
      plan = await _agentBrowser.PrepareAsync(_toolWindow!.Context.BrowserId!, ToolWindowTurn.BrowserOwner(_toolWindow.Context, request), arguments, cancellationToken);
    }
    catch (LocalActionException exception) { result.Failure = exception; }
    if (plan is null)
    {
      _executionSession?.RecordToolFailure();
      yield return Event(requestId, "browser.action-rejected", result.Output, stopwatch, model, intention);
      yield break;
    }
    var action = plan.Action;
    var requiresApproval = _approvalPolicy.RequiresApproval(action, request.ApprovalPolicy);
    var sessionId = _executionSession?.Id ?? requestId;
    ChatStreamEvent Activity(string type, string state, string? detail = null) => ActionEvent(requestId,
      type, detail ?? action.Summary, stopwatch, model, intention ?? "general-chat", action, state, requiresApproval) with
    {
      LocalAction = new LocalActionEvent(action.ActionId, action.Tool, action.Summary, action.Preview, state,
        requiresApproval, sessionId, Code: result.Failure?.Stage)
    };
    _executionSession?.RecordAction(action, "proposed");
    yield return Activity("action.proposed", "proposed");
    if (requiresApproval)
    {
      var decision = _approvalCoordinator.WaitAsync(action, request.BrowserSessionId!, sessionId,
        (_, _, _) => Task.FromResult(new ApprovalRevisionValidation(false, null, "Browser actions cannot be edited as process commands.")), cancellationToken);
      _executionSession?.RecordApprovalRequested(action.ActionId);
      yield return Activity("action.awaiting-approval", "awaiting-approval");
      var outcome = await decision;
      _executionSession?.RecordApprovalResolved(action.ActionId);
      if (!outcome.Approved)
      {
        result.Failure = new LocalActionException("browser-approval-rejected", "The user rejected this browser interaction. It was not executed.");
        _executionSession?.RecordAction(action, "rejected", result.Failure.Message);
        yield return Activity("action.rejected", "rejected", result.Failure.Message);
        yield break;
      }
    }
    yield return Activity("action.executing", "executing");
    try
    {
      result.Result = await _agentBrowser.ExecuteAsync(_toolWindow!.Context.BrowserId!, ToolWindowTurn.BrowserOwner(_toolWindow.Context, request), plan.Command, cancellationToken);
    }
    catch (LocalActionException exception) { result.Failure = exception; }
    if (result.Succeeded)
    {
      _executionSession?.RecordToolSuccess();
      _executionSession?.RecordAction(action, "completed", result.Result!.Evidence);
      yield return Activity("action.completed", "completed", $"{action.Summary}. {result.Result!.Evidence}");
      yield return Event(requestId, "browser.updated", "Agent Browser observation updated.", stopwatch, model, intention) with
      {
        ToolWindow = new ToolWindowOutput("agent-browser", "Host-observed browser state.", result.Result.View.Revision, Browser: result.Result.View)
      };
    }
    else
    {
      _executionSession?.RecordToolFailure();
      _executionSession?.RecordAction(action, "failed", result.Failure!.Message);
      yield return Activity("action.failed", "failed", result.Output);
    }
  }
}
