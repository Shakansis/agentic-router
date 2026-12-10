using System.Collections.Concurrent;

namespace AgenticRouter.Api.Execution;

public sealed class ActiveTurnSteering
{
  private readonly ConcurrentDictionary<string, Route> _turns = new(StringComparer.Ordinal);

  public IDisposable Register(string browserSessionId, string requestId, string harness, Func<bool> ready,
    Func<HarnessSteerRequest, CancellationToken, Task<HarnessSteerResult>> send, bool visible = true,
    Func<CancellationToken, Task<IDisposable?>>? pause = null)
  {
    var route = new Route(browserSessionId, harness, ready, send, visible, pause);
    if (!_turns.TryAdd(requestId, route)) throw new InvalidOperationException("Duplicate steering turn.");
    return new Registration(_turns, requestId);
  }

  internal Route? FindBrowserTurn(string browserSessionId, string? harness)
  {
    var matches = _turns.Values.Where(route => route.Visible && route.BrowserSessionId == browserSessionId
      && (harness is null || route.Harness == harness)).Take(2).ToArray();
    return matches.Length == 1 ? matches[0] : null;
  }

  internal Route? FindRequest(string requestId) => _turns.GetValueOrDefault(requestId);

  internal sealed record Route(string BrowserSessionId, string Harness, Func<bool> IsReady,
    Func<HarnessSteerRequest, CancellationToken, Task<HarnessSteerResult>> Send, bool Visible,
    Func<CancellationToken, Task<IDisposable?>>? Pause);

  private sealed class Registration(ConcurrentDictionary<string, Route> turns, string requestId) : IDisposable
  {
    public void Dispose() => turns.TryRemove(requestId, out _);
  }
}
