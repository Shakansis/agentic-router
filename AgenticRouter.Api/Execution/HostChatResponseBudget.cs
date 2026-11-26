using System.Diagnostics;

namespace AgenticRouter.Api.Execution;

// One Host clock for the whole Chat turn, independent of provider and tool count.
internal sealed class HostChatResponseBudget(int conclusionSeconds, int timeoutSeconds)
{
  private readonly Stopwatch _clock = Stopwatch.StartNew();
  public bool ConclusionAnnounced { get; set; }
  public bool ConclusionRequested => _clock.Elapsed >= TimeSpan.FromSeconds(conclusionSeconds);
  public bool Expired => _clock.Elapsed >= TimeSpan.FromSeconds(timeoutSeconds);
  public long ElapsedMilliseconds => _clock.ElapsedMilliseconds;

  public TimeSpan UntilNextTransition => !_clock.IsRunning ? Timeout.InfiniteTimeSpan
    : TimeSpan.FromMilliseconds(Math.Clamp(
      (TimeSpan.FromSeconds(ConclusionAnnounced ? timeoutSeconds : conclusionSeconds) - _clock.Elapsed).TotalMilliseconds,
      0, int.MaxValue));

  public bool Observe(string eventType)
  {
    var wasRunning = _clock.IsRunning;
    if (eventType is "action.awaiting-approval" or "user-input.requested" or "action.recovery-decision-required"
      or "response.completed" or "error" or "request.cancelled")
      _clock.Stop();
    else if (eventType is "action.approved" or "action.rejected" or "action.executing"
      or "user-input.submitted" or "user-input.cancelled" or "action.recovery-resumed" or "action.recovery-stopped")
      _clock.Start();
    return wasRunning != _clock.IsRunning;
  }

  public const string ConclusionInstruction =
    "The time available for gathering evidence has ended. Please finish your answer now using what you have already observed. "
    + "Do not start more tool actions. Explain anything you could not verify or finish; do not claim pending work succeeded.";
}
