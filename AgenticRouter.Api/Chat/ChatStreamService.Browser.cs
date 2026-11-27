using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgenticRouter.Api.Browser;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;

namespace AgenticRouter.Api.Chat;

public sealed partial class ChatStreamService
{
  private readonly AgentBrowserService _agentBrowser;
  private string? _turnBrowserOwner;
  private string? _turnBrowserId;
  private int? _initialBrowserRevision;
  private bool HasBrowserTool => !string.IsNullOrWhiteSpace(_turnBrowserOwner) && _turnBrowserOwner.Length <= 200;

  // Match an explicit first-person capability denial, not a poor search result
  // or an ordinary answer mentioning links. Only the actual offered inventory can trigger repair.
  [GeneratedRegex("""\b(?:(?:eu\s+)?n[ãa]o (?:consigo|posso|tenho como)\s+["'“]?(?:abrir|acessar|navegar|ler)["'”]?\s+(?:(?:uma?|os?|as?|na)\s+)?(?:urls?|links?|páginas?|web|internet)\b|I (?:cannot|can['’]t|am unable to) (?:open|access|browse|read) (?:the |a |an )?(?:URLs?|links?|web(?:pages?)?|pages?|internet)\b)""",
    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex BrowserAccessDenial();

  private static bool DeniesBrowserAccess(string answer) =>
    BrowserAccessDenial().IsMatch(answer.Replace("**", "", StringComparison.Ordinal));

  [GeneratedRegex("""\b(?:n[ãa]o (?:consegui|foi poss[ií]vel) (?:confirmar|verificar|extrair|determinar)|I (?:could not|couldn['’]t|was unable to) (?:confirm|verify|extract|determine))\b""",
    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex UnverifiedSearchAnswer();
  private sealed class BrowserToolResult
  {
    public BrowserActionResult? Result { get; set; }
    public LocalActionException? Failure { get; set; }
    public AgentBrowserView? RecoveryObservation { get; set; }
    public string? RecoveryObservationError { get; set; }
    public bool Succeeded => Result is not null && Failure is null;
    public string Status => Succeeded ? "completed" : Failure?.Stage == "browser-action-timeout" ? "failed" : "rejected";
    public string? FailureEffectState => Failure?.Stage == "browser-action-timeout" ? HostActionEffectStates.Unknown : null;
    public string FailureSummary => $"{Failure!.Stage}: {Failure.Message}";
    public string Output => Failure is null ? JsonSerializer.Serialize(new
    {
      guidance = $"For the next browser interaction, use revision {Result!.View.Revision} from this page observation. workspaceRevision is unrelated to browser revisions. A verify action observes the current page and needs no revision.",
      view = Result.View,
      evidence = Result.Evidence,
      effectVerified = Result.EffectVerified,
      verification = Result.Verification
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
      : RecoveryObservation is null ? FailureSummary + (RecoveryObservationError is null ? "" : $" Observation unavailable: {RecoveryObservationError}.")
      : JsonSerializer.Serialize(new
      {
        error = Failure.Stage,
        message = Failure.Message,
        effectState = FailureEffectState ?? HostActionEffectStates.None,
        guidance = $"For the next browser interaction, use revision {RecoveryObservation.Revision} from this refreshed page observation, not workspaceRevision. A verify action observes the current page and needs no revision. Resolve any active page dialog before interacting with the background. Inspect the action's effect before retrying; choose an available action instead of repeating the rejected request unchanged.",
        observation = RecoveryObservation
      },
        new JsonSerializerOptions(JsonSerializerDefaults.Web));
  }

  private async IAsyncEnumerable<ChatStreamEvent> StreamBrowserActionAsync(ChatRequest request, JsonElement arguments,
    string requestId, string model, string? intention, Stopwatch stopwatch, BrowserToolResult result,
    [EnumeratorCancellation] CancellationToken cancellationToken)
  {
    BrowserActionPlan? plan = null;
    AgentBrowserView? opened = null;
    try
    {
      if (!HasBrowserTool) throw new LocalActionException("browser-unavailable", "A browser session identity is required.");
      if (_turnBrowserId is null)
      {
        opened = await _agentBrowser.OpenAsync(_turnBrowserOwner!, cancellationToken);
        _turnBrowserId = opened.Id;
      }
      var initialRevision = opened?.Revision ?? _initialBrowserRevision;
      _initialBrowserRevision = null;
      plan = await _agentBrowser.PrepareAsync(_turnBrowserId, _turnBrowserOwner!, arguments, cancellationToken, initialRevision);
    }
    catch (LocalActionException exception) { result.Failure = exception; }
    if (opened is not null)
      yield return Event(requestId, "browser.ready", "Agent Browser is available for this window.", stopwatch, model, intention) with
      {
        ToolWindow = new ToolWindowOutput("agent-browser", "Browser session ready.", opened.Revision, Browser: opened)
      };
    if (plan is null)
    {
      _executionSession?.RecordBrowserVerification(null);
      _executionSession?.RecordToolFailure();
      yield return Event(requestId, "browser.action-rejected", result.FailureSummary, stopwatch, model, intention);
      await foreach (var item in StreamBrowserRecoveryObservationAsync(request, requestId, model, intention, stopwatch, result, cancellationToken)) yield return item;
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
    _executionSession?.RecordBrowserVerification(null);
    try
    {
      result.Result = await _agentBrowser.ExecuteAsync(_turnBrowserId!, _turnBrowserOwner!, plan.Command, cancellationToken, agentInteraction: true);
    }
    catch (LocalActionException exception) { result.Failure = exception; }
    if (result.Succeeded)
    {
      _executionSession?.RecordToolSuccess();
      _executionSession?.RecordAction(action, "completed", result.Result!.Evidence);
      if (result.Result!.Verification is { } verification) _executionSession?.RecordBrowserVerification(verification);
      yield return Activity("action.completed", "completed", $"{action.Summary}. {result.Result!.Evidence}");
      var show = plan.Command.Action == "show";
      yield return Event(requestId, show ? "browser.show-requested" : "browser.updated",
        show ? "The specialist requested to show the current page." : "Agent Browser observation updated.", stopwatch, model, intention) with
      {
        ToolWindow = new ToolWindowOutput("agent-browser", "Host-observed browser state.", result.Result.View.Revision, Browser: result.Result.View)
      };
    }
    else
    {
      _executionSession?.RecordToolFailure();
      _executionSession?.RecordAction(action, "failed", result.Failure!.Message);
      yield return Activity("action.failed", "failed", result.FailureSummary);
      await foreach (var item in StreamBrowserRecoveryObservationAsync(request, requestId, model, intention, stopwatch, result, cancellationToken)) yield return item;
      if (plan.Command.Action == "verify")
        _executionSession?.RecordBrowserVerification(new BrowserVerificationView("failed", result.RecoveryObservation?.Revision,
          new[] { plan.Command.ExpectText is not null ? "page-text" : null, plan.Command.ExpectUrl is not null ? "page-url" : null }.OfType<string>().ToArray()));
    }
  }

  private async IAsyncEnumerable<ChatStreamEvent> StreamBrowserRecoveryObservationAsync(ChatRequest request,
    string requestId, string model, string? intention, Stopwatch stopwatch, BrowserToolResult result,
    [EnumeratorCancellation] CancellationToken cancellationToken)
  {
    if (!HasBrowserTool || result.Failure?.Stage is not ("browser-action-timeout" or "browser-snapshot-stale" or "browser-reference-stale" or "browser-verification-failed")) yield break;
    yield return Event(requestId, "browser.recovery-observing", "Host refreshing the page observation after the unsuccessful interaction.", stopwatch, model, intention);
    try
    {
      result.RecoveryObservation = (await _agentBrowser.ExecuteAsync(_turnBrowserId!,
        _turnBrowserOwner!, new BrowserCommand("snapshot"), cancellationToken)).View;
    }
    catch (LocalActionException exception) { result.RecoveryObservationError = exception.Stage; }
    if (result.RecoveryObservation is { } view)
      yield return Event(requestId, "browser.updated", "Host recovery observation updated; no interaction was retried.", stopwatch, model, intention) with
      {
        ToolWindow = new ToolWindowOutput("agent-browser", "Host observation after a rejected interaction.", view.Revision, Browser: view)
      };
    else yield return Event(requestId, "browser.recovery-unavailable", $"Host observation unavailable: {result.RecoveryObservationError}.", stopwatch, model, intention);
  }
}
