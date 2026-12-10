using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Providers;

namespace AgenticRouter.Api.Runtime;

public sealed record DirectModelSelection(
  OllamaEndpointResolution Target, string Model, string? Digest, int ContextTokens,
  ModelRuntimePerformanceSettings? Performance, string Provider = ModelProviderIds.OllamaLocal);

public interface IModelRequestTracker
{
  bool HasActiveRequests { get; }
  ModelRequestTracker.Request Enqueue();
}

public sealed class ModelRequestTracker : IModelRequestTracker
{
  private const int MaxConcurrentTurns = 3;
  private readonly object _state = new();
  private readonly LinkedList<Request> _queue = [];
  private int _activeRequests;
  private bool _exclusive;
  private readonly List<DirectModelSelection?> _selections = [];
  private TaskCompletionSource? _nextRelease;

  public bool HasActiveRequests => Volatile.Read(ref _activeRequests) > 0;

  public Request Enqueue()
  {
    lock (_state)
    {
      var request = new Request(this);
      request.Node = _queue.AddLast(request);
      if (_queue.First == request.Node) request.AtHead.TrySetResult();
      return request;
    }
  }

  private bool CanAdmit(bool exclusive, DirectModelSelection? selection) =>
    _activeRequests == 0 || (!exclusive && !_exclusive
      && _activeRequests < MaxConcurrentTurns && _selections.All(active => active == selection
        || (active is not null && selection is not null && active.Provider != selection.Provider
          && active.Target.Endpoint != selection.Target.Endpoint)));

  // A ticket reserves arrival order before model selection and other asynchronous
  // preflight. Only the head waits for capacity; cancelling any ticket removes it.
  public sealed class Request
    : IDisposable
  {
    private readonly ModelRequestTracker _owner;
    internal readonly TaskCompletionSource AtHead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal LinkedListNode<Request>? Node;
    private bool _active;
    private DirectModelSelection? _selection;

    internal Request(ModelRequestTracker owner) => _owner = owner;

    public bool WouldWait(bool exclusive, DirectModelSelection? selection)
    {
      lock (_owner._state)
        return !AtHead.Task.IsCompleted || !_owner.CanAdmit(exclusive, selection);
    }

    // True means this turn must finish the residency check before peers join.
    public async Task<bool> AdmitAsync(bool exclusive, DirectModelSelection? selection, CancellationToken cancellationToken)
    {
      await AtHead.Task.WaitAsync(cancellationToken);
      while (true)
      {
        Task released;
        lock (_owner._state)
        {
          cancellationToken.ThrowIfCancellationRequested();
          if (_owner.CanAdmit(exclusive, selection))
          {
            var prepare = selection?.Provider == ModelProviderIds.OllamaLocal && !_owner._selections.Contains(selection);
            _owner._activeRequests++;
            _owner._selections.Add(selection);
            _selection = selection;
            _owner._exclusive = exclusive;
            _active = true;
            if (!prepare) LeaveQueue();
            return prepare;
          }
          _owner._nextRelease ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
          released = _owner._nextRelease.Task;
        }
        await released.WaitAsync(cancellationToken);
      }
    }

    public void FinishPreparation()
    {
      lock (_owner._state) LeaveQueue();
    }

    private void LeaveQueue()
    {
      if (Node is null) return;
      _owner._queue.Remove(Node);
      Node = null;
      _owner._queue.First?.Value.AtHead.TrySetResult();
    }

    public void Dispose()
    {
      lock (_owner._state)
      {
        if (_active)
        {
          _active = false;
          _owner._activeRequests--;
          _owner._selections.Remove(_selection);
          _owner._nextRelease?.TrySetResult();
          _owner._nextRelease = null;
        }
        LeaveQueue();
      }
    }
  }
}
