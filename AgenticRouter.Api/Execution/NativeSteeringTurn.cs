namespace AgenticRouter.Api.Execution;

internal sealed class NativeSteeringTurn(string turnId, string harnessId = HarnessIds.Native) : IDisposable
{
  internal const string MessagePrefix = "EXECUTION_STEERING_V1\n";

  private readonly object _gate = new();
  private readonly Dictionary<string, Delivery> _delivered = new(StringComparer.Ordinal);
  private TaskCompletionSource<Delivery>? _inference;
  private Delivery? _pending;
  private bool _closed;

  public bool IsReady
  {
    get { lock (_gate) return !_closed && _inference is not null && !_inference.Task.IsCompleted && _pending is null; }
  }

  internal static bool IsMessage(string? content) => content?.StartsWith(MessagePrefix, StringComparison.Ordinal) == true;

  public async Task<HarnessSteerResult> SendAsync(HarnessSteerRequest request, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    Delivery delivery;
    lock (_gate)
    {
      if (_closed) throw Stale();
      var existing = _delivered.GetValueOrDefault(request.MessageId);
      if (_pending?.Request.MessageId == request.MessageId) existing = _pending;
      if (existing is not null)
      {
        if (!string.Equals(existing.Request.Message, request.Message, StringComparison.Ordinal))
          throw new HarnessException("native-steer-conflict", "This steering message ID is already in use.",
            "A duplicate steering request supplied different content.", true);
        delivery = existing;
      }
      else
      {
        if (_inference is null || _inference.Task.IsCompleted || _pending is not null)
          throw new HarnessException("native-steer-busy", "Wait for Native to start its next inference before steering.",
            "No steerable inference is available, or a steering message is still being delivered.", true);
        delivery = new Delivery(request);
        _pending = delivery;
        _inference.SetResult(delivery);
      }
    }

    return await delivery.Receipt.Task.WaitAsync(cancellationToken)
      ?? throw (delivery.Failure ?? Stale());
  }

  public Task<Delivery> BeginInference()
  {
    lock (_gate)
    {
      _inference = new(TaskCreationOptions.RunContinuationsAsynchronously);
      return _inference.Task;
    }
  }

  public Delivery? EndInference()
  {
    lock (_gate)
    {
      var signal = _inference?.Task;
      _inference = null;
      return signal is { IsCompletedSuccessfully: true } ? signal.GetAwaiter().GetResult() : null;
    }
  }

  public void Confirm(Delivery? delivery)
  {
    if (delivery is null) return;
    lock (_gate)
    {
      if (!ReferenceEquals(delivery, _pending)) return;
      _delivered.Add(delivery.Request.MessageId, delivery);
      _pending = null;
      delivery.Receipt.SetResult(new(harnessId, delivery.Request.SessionId, turnId,
        delivery.Request.MessageId, true));
    }
  }

  public void Reject(Delivery? delivery, HarnessException? failure = null)
  {
    if (delivery is null) return;
    delivery.Pause?.Dispose();
    lock (_gate)
    {
      if (!ReferenceEquals(delivery, _pending)) return;
      _pending = null;
      delivery.Failure = failure;
      delivery.Receipt.TrySetResult(null);
    }
  }

  public async Task<IDisposable?> PauseAsync(CancellationToken cancellationToken)
  {
    Hold hold;
    lock (_gate)
    {
      if (_closed || _inference is null || _inference.Task.IsCompleted
        || _pending is not null && !_pending.Request.IsWorkerCheckIn)
        return null;
      _pending?.Receipt.TrySetResult(null);
      _pending = null;
      hold = new Hold();
      _inference.SetResult(new Delivery(new HarnessSteerRequest("", "", "")) { Pause = hold });
    }
    try
    {
      if (await hold.Ready.Task.WaitAsync(cancellationToken)) return hold;
      hold.Dispose();
      return null;
    }
    catch
    {
      hold.Dispose();
      throw;
    }
  }

  public void Dispose()
  {
    lock (_gate)
    {
      _closed = true;
      _pending?.Receipt.TrySetResult(null);
      _pending = null;
    }
  }

  internal static HarnessException Stale() => new(
    "native-steer-stale", "Native could not confirm steering in the active turn. The message remains queued.",
    "There is no active Native turn with a confirmed receipt for this message.", true);

  internal sealed record Delivery(HarnessSteerRequest Request)
  {
    public TaskCompletionSource<HarnessSteerResult?> Receipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public HarnessException? Failure { get; set; }
    public Hold? Pause { get; init; }
  }

  internal sealed class Hold : IDisposable
  {
    internal TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task WaitForResumeAsync(CancellationToken cancellationToken)
    {
      Ready.TrySetResult(true);
      return _resume.Task.WaitAsync(cancellationToken);
    }

    public void Dispose()
    {
      Ready.TrySetResult(false);
      _resume.TrySetResult();
    }
  }
}
