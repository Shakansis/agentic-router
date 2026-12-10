namespace AgenticRouter.Api.Execution;

public sealed class NativeHarnessAdapter(ActiveTurnSteering steering) : IAgentHarness, IAgentHarnessSteeringTransport
{
  private static readonly HarnessDefinition AdapterDefinition = new(
    HarnessIds.Native,
    "Native",
    false,
    "Agentic Router's built-in specialist and Host tool loop.",
    new HarnessCapabilities(
      SupportsStreaming: true,
      SupportsThinking: true,
      SupportsResume: false,
      SupportsCancel: true,
      SupportsApprovals: true,
      SupportsToolEvents: true,
      SupportsStructuredEdits: true,
      SupportsStaleProtection: true,
      SupportsSubagents: false,
      SupportsSandbox: false,
      SupportsSessionDiff: true,
      SupportsNativePermissions: false,
      SupportsSteering: true,
      SupportsNativeWebSearch: false,
      SupportsHostWebSearch: true,
      SupportsUserInput: true,
      SupportsImages: true
    )
  );

  public HarnessDefinition Definition => AdapterDefinition;

  public bool IsSteeringReady(string sessionId) => steering.FindBrowserTurn(sessionId, HarnessIds.Native)?.IsReady() == true;

  public Task<HarnessSteerResult> SteerTurnAsync(HarnessSteerRequest request, CancellationToken cancellationToken) =>
    (steering.FindBrowserTurn(request.SessionId, HarnessIds.Native) ?? throw NativeSteeringTurn.Stale()).Send(request, cancellationToken);

  public ValueTask<HarnessAvailability> GetAvailabilityAsync(
    CancellationToken cancellationToken
  )
  {
    cancellationToken.ThrowIfCancellationRequested();
    return ValueTask.FromResult(
      HarnessAvailability.Ready("built-in")
    );
  }

  public IAsyncEnumerable<TEvent> ExecuteAsync<TEvent>(
    AgentHarnessExecution<TEvent> execution,
    CancellationToken cancellationToken
  )
  {
    return execution.ExecuteNativeAsync(cancellationToken);
  }

  public ValueTask DisposeAsync()
  {
    return ValueTask.CompletedTask;
  }
}
