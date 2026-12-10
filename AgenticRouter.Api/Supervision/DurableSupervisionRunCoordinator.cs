using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Platform;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Sessions;
using AgenticRouter.Api.Usage;
using AgenticRouter.Api.WorkspaceProfiles;
using Microsoft.Extensions.DependencyInjection;

namespace AgenticRouter.Api.Supervision;

public interface IDurableSupervisionRunCoordinator
{
  Task InitializeAsync(CancellationToken cancellationToken);

  Task<SupervisionRunStartView> PrepareAsync(
    PrepareSupervisionRunRequest request,
    CancellationToken cancellationToken
  );

  Task<DurableSupervisionRunView?> StartAsync(
    string runId,
    CancellationToken cancellationToken
  );

  Task<SupervisionRunListView> ListAsync(
    CancellationToken cancellationToken
  );

  bool TryGetView(
    string runId,
    out DurableSupervisionRunView view
  );

  IAsyncEnumerable<SupervisionRunEvent> SubscribeAsync(
    string runId,
    long afterSequence,
    bool follow,
    CancellationToken cancellationToken
  );

  Task<DurableSupervisionRunView?> CancelAsync(
    string runId,
    CancellationToken cancellationToken
  );

  Task<DurableSupervisionRunView?> ResumeAsync(
    string runId,
    ResumeSupervisionRunRequest request,
    CancellationToken cancellationToken
  );

  Task<bool> DiscardAsync(
    string runId,
    CancellationToken cancellationToken
  );

  Task DiscardConversationAsync(
    string workspaceId,
    string conversationSessionId,
    CancellationToken cancellationToken
  );
}

public sealed class DurableSupervisionRunCoordinator
  : IDurableSupervisionRunCoordinator
{
  private const int MaximumRuns = 20;
  private const int MaximumEventsPerRun = 256;

  private readonly ConcurrentDictionary<string, LiveRunState> _runs = new(
    StringComparer.OrdinalIgnoreCase
  );
  private readonly IServiceScopeFactory _scopeFactory;
  private readonly IWorkspaceProfileService _profiles;
  private readonly IWorkspaceExecutionContextAccessor _workspaceContext;
  private readonly SemaphoreSlim _admissionGate = new(1, 1);
  private readonly ConcurrentDictionary<string, Task> _workspaceExecutions = new(StringComparer.Ordinal);
  private readonly ISupervisionCheckpointStore _checkpoints;
  private readonly ILogger<DurableSupervisionRunCoordinator> _logger;

  public DurableSupervisionRunCoordinator(
    IServiceScopeFactory scopeFactory,
    IWorkspaceProfileService profiles,
    IWorkspaceExecutionContextAccessor workspaceContext,
    ISupervisionCheckpointStore checkpoints,
    ILogger<DurableSupervisionRunCoordinator> logger
  )
  {
    _scopeFactory = scopeFactory;
    _profiles = profiles;
    _workspaceContext = workspaceContext;
    _checkpoints = checkpoints;
    _logger = logger;
  }

  private async Task<WorkspaceProfileData> ResolveCheckpointWorkspaceAsync(
    DurableSupervisionCheckpoint checkpoint, CancellationToken cancellationToken)
  {
    WorkspaceProfileData profile;
    try
    {
      profile = await _profiles.ResolveTargetAsync(checkpoint.WorkspaceId, cancellationToken);
    }
    catch (WorkspaceProfileException error)
    {
      throw new SupervisionException(error.Code, "supervision-workspace", error.Message, error.Retryable, 409, error);
    }
    if (SupervisionRequestPolicy.WorkspacePathHash(profile.Path) != checkpoint.Route.WorkspacePathSha256)
      throw new SupervisionException("supervision-workspace-changed", "supervision-workspace",
        "The checkpoint workspace path has changed.", false, 409);
    return profile;
  }

  public async Task InitializeAsync(CancellationToken cancellationToken)
  {
    var loaded = await _checkpoints.ReadAllAsync(
      cancellationToken
    );

    foreach (var issue in loaded.Issues)
    {
      _logger.LogWarning(
        "Supervision checkpoint {RelativePath} was skipped: {Code} {Message}",
        issue.RelativePath,
        issue.Code,
        issue.Message
      );
    }

    foreach (var checkpoint in loaded.Checkpoints.OrderBy(
      item => item.CreatedAt
    ))
    {
      cancellationToken.ThrowIfCancellationRequested();
      var restoredRuntime = (checkpoint.Runtime
        ?? SupervisionRuntimeView.Empty(recoverableInCurrentProcess: false)) with
      {
        RecoverableInCurrentProcess = false
      };
      var state = new LiveRunState(
        checkpoint,
        MaximumEventsPerRun,
        restoredRuntime,
        [],
        []
      );
      if (!_runs.TryAdd(
        checkpoint.RunId,
        state
      ))
      {
        _logger.LogWarning(
          "Duplicate supervision run id {RunId} was skipped during recovery.",
          checkpoint.RunId
        );
        continue;
      }

      if (DurableSupervisionRunStates.IsTerminal(
        checkpoint.State
      ))
      {
        continue;
      }

      if (checkpoint.State == DurableSupervisionRunStates.AwaitingUser
        && checkpoint.WaitCode == SupervisionExecutionEngine.WorkerRecoveryChoiceRequired)
      {
        continue;
      }

      using var scope = _scopeFactory.CreateScope();
      var routes = scope.ServiceProvider.GetRequiredService<ISupervisionRouteResolver>();
      var recoveryService = scope.ServiceProvider.GetRequiredService<ISupervisionRecoveryService>();
      SupervisionResumeEligibility eligibility;
      SupervisionReconciliationResult? reconciliation = null;
      string? recoveryFailureCode = null;
      try
      {
        using var workspace = _workspaceContext.Push(await ResolveCheckpointWorkspaceAsync(checkpoint, cancellationToken));
        eligibility = await routes.EvaluateResumeAsync(
          checkpoint,
          cancellationToken
        );
        if (eligibility.Eligible)
        {
          reconciliation = await recoveryService.ReconcileAsync(
            checkpoint,
            manualContinuation: false,
            cancellationToken
          );
        }
      }
      catch (SupervisionException exception)
      {
        recoveryFailureCode = exception.Code;
        eligibility = new SupervisionResumeEligibility(
          false,
          exception.Message
        );
        _logger.LogWarning(
          exception,
          "Supervision run {RunId} requires user reconciliation after startup recovery failed with {Code}.",
          checkpoint.RunId,
          exception.Code
        );
      }
      catch (Exception exception) when (exception is not OperationCanceledException)
      {
        recoveryFailureCode = "supervision-recovery-unavailable";
        eligibility = new SupervisionResumeEligibility(
          false,
          "The Host could not reconcile this durable run during startup."
        );
        _logger.LogError(
          exception,
          "Unexpected startup recovery failure for supervision run {RunId}.",
          checkpoint.RunId
        );
      }
      var automaticResumeEligible = eligibility.Eligible
        && reconciliation?.Eligible == true;
      var stateId = automaticResumeEligible
        ? DurableSupervisionRunStates.Prepared
        : DurableSupervisionRunStates.AwaitingUser;
      var eventType = automaticResumeEligible
        ? SupervisionEventTypeIds.RecoveryEligible
        : SupervisionEventTypeIds.ReconciliationRequired;
      var waitCode = eligibility.Eligible
        ? reconciliation?.WaitCode
        : recoveryFailureCode ?? "supervision-recovery-route-ineligible";
      var message = automaticResumeEligible
        ? "The durable run passed every auto-safe route, workspace, instruction, action, approval, and budget predicate."
        : eligibility.Reason
          ?? reconciliation?.Reason
          ?? "The prior Host process stopped; explicit resume is required.";
      await TransitionAsync(
        state,
        stateId,
        SupervisionRunPhases.Recovery,
        eventType,
        message,
        terminal: false,
        autoResumeEligible: automaticResumeEligible,
        waitReason: automaticResumeEligible
          ? null
          : message,
        browserSessionId: null,
        cancellationToken,
        runtime: automaticResumeEligible ? reconciliation!.Runtime : restoredRuntime,
        recovery: automaticResumeEligible ? reconciliation!.Recovery : checkpoint.Recovery,
        waitCode: automaticResumeEligible
          ? null
          : waitCode,
        captureRecovery: false,
        retryReason: automaticResumeEligible
          ? SupervisionRetryReasons.CrashRecovery
          : null
      );
      if (automaticResumeEligible)
      {
        _ = await StartAsync(checkpoint.RunId, cancellationToken);
      }
    }

    EvictTerminalRuns();
  }

  public async Task<SupervisionRunStartView> PrepareAsync(
    PrepareSupervisionRunRequest request,
    CancellationToken cancellationToken
  )
  {
    var runId = NormalizeRunId(
      request.ClientRunId
    );
    EvictTerminalRuns();
    if (_runs.Count >= MaximumRuns)
    {
      throw new SupervisionException(
        "supervision-live-capacity",
        "supervision-prepare",
        "Too many durable supervision runs are retained.",
        true,
        409
      );
    }

    using var scope = _scopeFactory.CreateScope();
    var routes = scope.ServiceProvider.GetRequiredService<ISupervisionRouteResolver>();
    using var workspace = _workspaceContext.Push(await _profiles.ResolveTargetAsync(request.WorkspaceId, cancellationToken));
    if (!string.IsNullOrWhiteSpace(request.ConversationSessionId))
      await scope.ServiceProvider.GetRequiredService<IPersistentSessionService>()
        .EnsureSessionIdAvailableAsync(request.WorkspaceId, request.ConversationSessionId, cancellationToken);
    request = request with { ClientRunId = runId };
    var resolution = await routes.ResolveAsync(
      request,
      cancellationToken
    );
    ValidateLiveInput(request);
    var inputContext = await PrepareHistoryAsync(scope.ServiceProvider, request.History,
      request.Objective, "supervision-prepare", resolution.Route.WorkerContextWindowOverrideTokens, cancellationToken);
    _ = scope.ServiceProvider.GetRequiredService<IImageAttachmentValidator>()
      .Validate(request.Images);
    var approvalPolicy = SupervisionRequestPolicy.NormalizeApprovalPolicy(
      request.ApprovalPolicy
    );
    var executionStrategy = request.ExecutionStrategy.Trim().ToLowerInvariant();
    var autonomous = string.Equals(
      executionStrategy,
      SupervisionExecutionStrategies.Autonomous,
      StringComparison.Ordinal
    );
    var resumePolicy = autonomous
      ? resolution.HistoryEnabled
        ? SupervisionResumePolicies.AutoSafe
        : SupervisionResumePolicies.Manual
      : SupervisionRequestPolicy.NormalizeResumePolicy(request.ResumePolicy);
    var now = DateTimeOffset.UtcNow;
    var initialRuntime = SupervisionRuntimeView.Empty();
    var initialEvent = new SupervisionRunEvent(
      runId,
      1,
      SupervisionEventTypeIds.Prepared,
      now,
      DurableSupervisionRunStates.Prepared,
      resolution.HistoryEnabled
        ? autonomous
          ? "Durable autonomous supervision prepared with full user-delegated approval authority inside the trusted workspace."
          : request.Takeover is null
          ? "Durable supervised run prepared and checkpointed with fixed Worker and Supervisor routes."
          : "Durable supervised takeover prepared with the prior direct plan and verified Host effects."
        : autonomous
          ? "Volatile autonomous supervision prepared; restart recovery is unavailable because local history is disabled."
          : request.Takeover is null
          ? "Volatile supervised run prepared; local history is disabled and restart recovery is unavailable."
          : "Volatile supervised takeover prepared; restart recovery is unavailable because local history is disabled."
    );
    if (inputContext.Diagnostic is not null)
      initialEvent = initialEvent with { Message = initialEvent.Message + " " + inputContext.Diagnostic };
    var checkpoint = new DurableSupervisionCheckpoint(
      DurableSupervisionCheckpoint.CurrentSchemaVersion,
      runId,
      resolution.WorkspaceId,
      resolution.ConversationSessionId,
      request.BrowserSessionId,
      request.Objective.Trim(),
      SupervisionRequestPolicy.Hash(
        request.Objective.Trim()
      ),
      resolution.Route with
      {
        WorkerThinking = request.Thinking,
        Specialist = request.Specialist,
        WebSearchEnabled = request.WebSearchEnabled,
        DiagnosticTraceId = request.DiagnosticTraceId
      },
      approvalPolicy,
      resumePolicy,
      DurableSupervisionRunStates.Prepared,
      SupervisionRunPhases.Foundation,
      1,
      resolution.HistoryEnabled,
      false,
      null,
      [initialEvent],
      now,
      now,
      string.Empty,
      initialRuntime,
      Takeover: request.Takeover,
      ExecutionStrategy: executionStrategy
    );

    if (checkpoint.Durable)
    {
      var recovery = scope.ServiceProvider.GetRequiredService<ISupervisionRecoveryService>();
      checkpoint = checkpoint with
      {
        Recovery = (await recovery.CaptureAsync(
          checkpoint,
          initialRuntime,
          [],
          cancellationToken
        )) with
        {
          ImagesPending = request.Images?.Count > 0
        }
      };
      checkpoint = await _checkpoints.WriteAsync(
        checkpoint,
        null,
        cancellationToken
      );
    }

    var state = new LiveRunState(
      checkpoint,
      MaximumEventsPerRun,
      initialRuntime,
      inputContext.History,
      request.Images?.ToArray() ?? [],
      request.ToolWindow,
      request.BackgroundBrowser
    );
    if (!_runs.TryAdd(
      runId,
      state
    ))
    {
      if (checkpoint.Durable)
      {
        await _checkpoints.DeleteAsync(
          checkpoint.WorkspaceId,
          checkpoint.ConversationSessionId,
          checkpoint.RunId,
          cancellationToken
        );
      }
      throw new SupervisionException(
        "supervision-run-id-conflict",
        "supervision-prepare",
        $"Supervision run '{runId}' already exists.",
        false,
        409
      );
    }

    return new SupervisionRunStartView(
      runId,
      checkpoint.State,
      checkpoint.Durable,
      $"/api/supervision/runs/{runId}/events"
    );
  }

  public async Task<DurableSupervisionRunView?> StartAsync(
    string runId,
    CancellationToken cancellationToken
  )
  {
    // The existing workspace-owner check and Running transition form one admission.
    await _admissionGate.WaitAsync(cancellationToken);
    try
    {
      return await StartCoreAsync(runId, cancellationToken);
    }
    finally
    {
      _admissionGate.Release();
    }
  }

  private async Task<DurableSupervisionRunView?> StartCoreAsync(
    string runId,
    CancellationToken cancellationToken
  )
  {
    foreach (var completed in _workspaceExecutions.Where(item => item.Value.IsCompleted).ToArray())
      _workspaceExecutions.TryRemove(completed.Key, out _);
    if (!_runs.TryGetValue(
      NormalizeExistingRunId(runId),
      out var state
    ))
    {
      return null;
    }
    if (state.CreateView().Terminal || !state.TryReserveExecution())
    {
      return state.CreateView();
    }

    try
    {
      using var workspace = _workspaceContext.Push(await ResolveCheckpointWorkspaceAsync(state.Checkpoint, cancellationToken));
      if (!state.Runtime.RecoverableInCurrentProcess)
      {
        state.ReleaseExecutionReservation();
        return await TransitionAsync(
          state,
          DurableSupervisionRunStates.AwaitingUser,
          SupervisionRunPhases.Recovery,
          SupervisionEventTypeIds.AwaitingUser,
          "The process-recovered checkpoint has not passed Host reconciliation.",
          terminal: false,
          autoResumeEligible: false,
          waitReason: "Reconcile the checkpoint before starting execution.",
          browserSessionId: null,
          cancellationToken,
          waitCode: "supervision-recovery-not-reconciled"
        );
      }
      if (HasWorkspaceExecutionOwner(state))
      {
        state.ReleaseExecutionReservation();
        return await TransitionAsync(
          state,
          DurableSupervisionRunStates.AwaitingUser,
          SupervisionRunPhases.Recovery,
          SupervisionEventTypeIds.ReconciliationRequired,
          "Another supervised run currently owns this workspace execution slot.",
          terminal: false,
          autoResumeEligible: false,
          waitReason: "Wait for the active workspace run to finish, then resume this run.",
          browserSessionId: null,
          cancellationToken,
          waitCode: "supervision-recovery-workspace-busy"
        );
      }

      var started = await TransitionAsync(
        state,
        DurableSupervisionRunStates.Running,
        SupervisionRunPhases.Decomposing,
        SupervisionEventTypeIds.Started,
        "The Host-owned supervised execution loop started on its fixed Worker and Supervisor routes.",
        terminal: false,
        autoResumeEligible: false,
        waitReason: null,
        browserSessionId: null,
        cancellationToken
      );
      var execution = ExecuteOwnedAsync(state);
      state.AttachExecution(execution);
      _workspaceExecutions[state.Checkpoint.WorkspaceId] = execution;
      return started;
    }
    catch
    {
      state.ReleaseExecutionReservation();
      throw;
    }
  }

  public async Task<SupervisionRunListView> ListAsync(
    CancellationToken cancellationToken
  )
  {
    using var scope = _scopeFactory.CreateScope();
    var workspaces = scope.ServiceProvider.GetRequiredService<
      IWorkspaceProfileService
    >();
    var active = await workspaces.GetActiveDataAsync(
      cancellationToken
    );
    var runs = active is null
      ? []
      : _runs.Values.Select(
        state => state.CreateView()
      ).Where(
        view => string.Equals(
          view.WorkspaceId,
          active.Id,
          StringComparison.Ordinal
        )
      ).OrderByDescending(
        view => view.UpdatedAt
      ).ToArray();
    return new SupervisionRunListView(
      runs
    );
  }

  public bool TryGetView(
    string runId,
    out DurableSupervisionRunView view
  )
  {
    if (!_runs.TryGetValue(
      NormalizeExistingRunId(
        runId
      ),
      out var state
    ))
    {
      view = null!;
      return false;
    }

    view = state.CreateView();
    return true;
  }

  public async IAsyncEnumerable<SupervisionRunEvent> SubscribeAsync(
    string runId,
    long afterSequence,
    bool follow,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    if (!_runs.TryGetValue(
      NormalizeExistingRunId(
        runId
      ),
      out var state
    ))
    {
      yield break;
    }

    var cursor = Math.Max(
      0,
      afterSequence
    );
    while (true)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var batch = state.ReadAfter(
        cursor
      );
      foreach (var progressEvent in batch.Events)
      {
        cursor = Math.Max(
          cursor,
          progressEvent.Sequence
        );
        yield return progressEvent;
      }

      if (
        batch.Terminal
        || !follow
      )
      {
        yield break;
      }

      await batch.Signal.WaitAsync(
        cancellationToken
      );
    }
  }

  public async Task<DurableSupervisionRunView?> CancelAsync(
    string runId,
    CancellationToken cancellationToken
  )
  {
    LiveRunState state;
    await _admissionGate.WaitAsync(cancellationToken);
    try
    {
      if (!_runs.TryGetValue(NormalizeExistingRunId(runId), out state!)) return null;
      if (state.CreateView().Terminal && state.Execution is not { IsCompleted: false }) return null;
      state.RequestStop();
    }
    finally { _admissionGate.Release(); }

    try
    {
      await TransitionAsync(state, DurableSupervisionRunStates.Cancelling, state.Checkpoint.Phase,
        SupervisionEventTypeIds.Cancelling, "Cancellation requested; waiting for Host execution to stop.",
        false, false, null, null, CancellationToken.None, captureRecovery: false);
    }
    catch (SupervisionException) when (state.PersistenceFailed) { }

    if (state.Execution is { } execution)
    {
      try { await execution.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken); }
      catch (TimeoutException)
      {
        state.PublishCancellationState(settled: false);
        return state.CreateView();
      }
      catch (Exception exception) when (exception is not OperationCanceledException)
      {
        _logger.LogError(exception, "Supervision execution {RunId} ended during cancellation.", runId);
      }
    }
    await CompleteCancellationAsync(state);
    return state.CreateView();
  }

  private async Task CompleteCancellationAsync(LiveRunState state)
  {
    if (state.CreateView().Terminal) return;
    try
    {
      await TransitionAsync(state, DurableSupervisionRunStates.Cancelled, state.Checkpoint.Phase,
        SupervisionEventTypeIds.Cancelled, "The Host-owned supervision execution has stopped.",
        true, false, null, null, CancellationToken.None, captureRecovery: false);
    }
    catch (SupervisionException) when (state.PersistenceFailed)
    {
      state.PublishCancellationState(settled: true);
    }
  }

  public async Task<DurableSupervisionRunView?> ResumeAsync(
    string runId,
    ResumeSupervisionRunRequest request,
    CancellationToken cancellationToken
  )
  {
    var browserSessionId = request.BrowserSessionId;
    if (
      string.IsNullOrWhiteSpace(
        browserSessionId
      )
      || browserSessionId.Length > 128
    )
    {
      throw new SupervisionException(
        "supervision-browser-session-invalid",
        "supervision-resume",
        "A valid browser session identifier is required.",
        true
      );
    }

    if (!_runs.TryGetValue(
      NormalizeExistingRunId(
        runId
      ),
      out var state
    ))
    {
      return null;
    }

    var view = state.CreateView();
    if (view.ExecutionActive)
      throw new SupervisionException("supervision-resume-execution-active", "supervision-resume",
        "The preceding execution is still stopping. Resume after it has settled.", true, 409);
    if (view.State is not DurableSupervisionRunStates.InterruptedRecoverable
      and not DurableSupervisionRunStates.AwaitingUser)
    {
      throw new SupervisionException(
        "supervision-resume-state-invalid",
        "supervision-resume",
        "Only an interrupted or awaiting-user supervision run can be resumed.",
        true,
        409
      );
    }

    using var scope = _scopeFactory.CreateScope();
    using var workspace = _workspaceContext.Push(await ResolveCheckpointWorkspaceAsync(state.Checkpoint, cancellationToken));
    var inputContext = await PrepareHistoryAsync(scope.ServiceProvider, request.History,
      state.Checkpoint.Objective, "supervision-resume", state.Checkpoint.Route.WorkerContextWindowOverrideTokens, cancellationToken);
    _ = scope.ServiceProvider.GetRequiredService<IImageAttachmentValidator>()
      .Validate(request.Images);
    if (
      state.Checkpoint.Recovery?.ImagesPending == true
      && request.Images is not { Count: > 0 }
    )
    {
      return await TransitionAsync(
        state,
        DurableSupervisionRunStates.AwaitingUser,
        SupervisionRunPhases.Recovery,
        SupervisionEventTypeIds.ReconciliationRequired,
        "The first worker turn requires image attachments that were not persisted.",
        terminal: false,
        autoResumeEligible: false,
        waitReason: "Attach the original images to Resume or discard this recovery state.",
        browserSessionId,
        cancellationToken,
        waitCode: "supervision-recovery-images-required",
        captureRecovery: false
      );
    }
    state.ReplaceInputs(inputContext.History, request.Images ?? []);
    var routes = scope.ServiceProvider.GetRequiredService<ISupervisionRouteResolver>();
    var eligibility = await routes.EvaluateResumeAsync(
      state.Checkpoint,
      cancellationToken
    );
    if (!eligibility.Eligible)
    {
      return await TransitionAsync(
        state,
        DurableSupervisionRunStates.AwaitingUser,
        SupervisionRunPhases.Recovery,
        SupervisionEventTypeIds.InterruptedRecoverable,
        eligibility.Reason
          ?? "The supervision run cannot be resumed safely.",
        terminal: false,
        autoResumeEligible: false,
        waitReason: eligibility.Reason,
        browserSessionId,
        cancellationToken,
        waitCode: "supervision-recovery-route-ineligible",
        captureRecovery: false
      );
    }

    var checkpoint = state.Checkpoint;
    if (request.Images is { Count: > 0 } && checkpoint.Recovery is not null)
    {
      checkpoint = checkpoint with
      {
        Recovery = checkpoint.Recovery with { ImagesPending = false }
      };
    }
    var recoveryService = scope.ServiceProvider.GetRequiredService<ISupervisionRecoveryService>();
    var reconciliation = await recoveryService.ReconcileAsync(
      checkpoint,
      manualContinuation: true,
      cancellationToken
    );
    if (!reconciliation.Eligible)
    {
      return await TransitionAsync(
        state,
        DurableSupervisionRunStates.AwaitingUser,
        SupervisionRunPhases.Recovery,
        SupervisionEventTypeIds.ReconciliationRequired,
        reconciliation.Reason,
        terminal: false,
        autoResumeEligible: false,
        waitReason: reconciliation.Reason,
        browserSessionId,
        cancellationToken,
        runtime: reconciliation.Runtime,
        recovery: reconciliation.Recovery,
        waitCode: reconciliation.WaitCode,
        captureRecovery: false
      );
    }

    var resumed = await TransitionAsync(
      state,
      DurableSupervisionRunStates.Prepared,
      SupervisionRunPhases.Recovery,
      SupervisionEventTypeIds.Resumed,
      "The durable checkpoint was reconciled and reconstructed from current Host facts."
        + (inputContext.Diagnostic is null ? "" : " " + inputContext.Diagnostic),
      terminal: false,
      autoResumeEligible: string.Equals(
        state.Checkpoint.ResumePolicy,
        SupervisionResumePolicies.AutoSafe,
        StringComparison.Ordinal
      ),
      waitReason: null,
      browserSessionId,
      cancellationToken,
      runtime: reconciliation.Runtime,
      recovery: reconciliation.Recovery,
      waitCode: null,
      captureRecovery: false,
      retryReason: SupervisionRetryReasons.CrashRecovery
    );
    _ = resumed;
    return await StartAsync(runId, cancellationToken);
  }

  public async Task<bool> DiscardAsync(
    string runId,
    CancellationToken cancellationToken
  )
  {
    if (!_runs.TryRemove(
      NormalizeExistingRunId(
        runId
      ),
      out var state
    ))
    {
      return false;
    }

    var checkpoint = state.Checkpoint;
    state.Cancel();
    if (checkpoint.Durable)
    {
      await _checkpoints.DeleteAsync(
        checkpoint.WorkspaceId,
        checkpoint.ConversationSessionId,
        checkpoint.RunId,
        cancellationToken
      );
    }

    return true;
  }

  public async Task DiscardConversationAsync(
    string workspaceId,
    string conversationSessionId,
    CancellationToken cancellationToken
  )
  {
    var matching = _runs.Values.Where(
      state => string.Equals(
        state.Checkpoint.WorkspaceId,
        workspaceId,
        StringComparison.Ordinal
      ) && string.Equals(
        state.Checkpoint.ConversationSessionId,
        conversationSessionId,
        StringComparison.Ordinal
      )
    ).Select(
      state => state.Checkpoint.RunId
    ).ToArray();

    foreach (var runId in matching)
    {
      if (_runs.TryRemove(
        runId,
        out var state
      ))
      {
        state.Cancel();
      }
    }

    await _checkpoints.DeleteConversationAsync(
      workspaceId,
      conversationSessionId,
      cancellationToken
    );
  }

  private async Task ExecuteOwnedAsync(LiveRunState state)
  {
    try
    {
      using var scope = _scopeFactory.CreateScope();
      var engine = scope.ServiceProvider.GetRequiredService<
        ISupervisionExecutionEngine
      >();
      var input = new SupervisionExecutionInput(
        state.Checkpoint,
        state.Runtime,
        state.History,
        state.Images,
        new DurableExecutionActionJournal(this, state),
        new DurableSupervisionTurnProgressSink(this, state),
        state.ToolWindow,
        state.BackgroundBrowser
      );
      await foreach (var update in engine.ExecuteAsync(
        input,
        state.ExecutionToken
      ))
      {
        await TransitionAsync(
          state,
          update.State,
          update.Phase,
          update.EventType,
          update.Message,
          update.Terminal,
          autoResumeEligible: false,
          waitReason: update.WaitReason,
          browserSessionId: null,
          cancellationToken: CancellationToken.None,
          runtime: update.Runtime,
          role: update.Role,
          contextId: update.ContextId,
          workItemId: update.WorkItemId,
          waitCode: update.WaitCode,
          rejectionReason: update.RejectionReason,
          retryReason: update.RetryReason,
          durationMilliseconds: update.DurationMilliseconds,
          recoveryDecision: update.RecoveryDecision
        );
      }
    }
    catch (Exception exception) when (state.PersistenceFailed && !state.StopRequested)
    {
      _logger.LogWarning(exception, "Supervision {RunId} paused after checkpoint retries; objective remains recoverable.", state.Checkpoint.RunId);
    }
    catch (OperationCanceledException) when (state.ExecutionToken.IsCancellationRequested)
    {
      await CompleteCancellationAsync(state);
    }
    catch (Exception exception) when (state.StopRequested)
    {
      _logger.LogWarning(exception, "Supervision {RunId} encountered a teardown failure after explicit cancellation.", state.Checkpoint.RunId);
      await CompleteCancellationAsync(state);
    }
    catch (Exception exception)
    {
      _logger.LogError(
        exception,
        "Supervision run {RunId} failed in the Host-owned execution loop.",
        state.Checkpoint.RunId
      );
      try
      {
        await TransitionAsync(
        state,
        DurableSupervisionRunStates.Blocked,
        state.Checkpoint.Phase,
        SupervisionEventTypeIds.Blocked,
        "The supervised execution loop stopped after an unrecoverable Host failure.",
        terminal: true,
        autoResumeEligible: false,
        waitReason: exception.Message,
        browserSessionId: null,
        cancellationToken: CancellationToken.None,
        runtime: state.Runtime with
        {
          ActiveRole = null,
          LastFailure = exception.Message
        }
      );
      }
      catch (SupervisionException) when (state.PersistenceFailed) { }
    }
    finally
    {
      using var historyScope = _scopeFactory.CreateScope();
      await historyScope.ServiceProvider.GetRequiredService<ConversationHistoryFiles>()
        .SettleConversationAsync(state.Checkpoint.WorkspaceId, state.Checkpoint.ConversationSessionId);
      state.CompleteExecution();
    }
  }

  private static void ValidateLiveInput(PrepareSupervisionRunRequest request)
  {
    try { AgenticRouter.Api.Chat.ToolWindowTurn.Validate(request.ToolWindow); }
    catch (LocalActionException exception)
    {
      throw new SupervisionException(exception.Stage, "supervision-prepare", exception.Message, false, 400, exception);
    }
    if (request.Thinking is not null && !ModelEffortLevels.IsValid(request.Thinking))
      throw new SupervisionException("supervision-thinking-invalid", "supervision-prepare",
        "Thinking must be none, low, medium, or high.", false);
    var executionStrategy = request.ExecutionStrategy?.Trim().ToLowerInvariant();
    if (executionStrategy is not SupervisionExecutionStrategies.Auto
      and not SupervisionExecutionStrategies.Autonomous
      and not SupervisionExecutionStrategies.Supervised)
    {
      throw new SupervisionException(
        "supervision-strategy-invalid",
        "supervision-prepare",
        "A supervised run must use auto, autonomous, or supervised execution strategy.",
        false
      );
    }
    if (
      request.Takeover is { } takeover
      && (
        takeover.Trigger is not { Length: > 0 and <= 128 }
        || takeover.DirectExecutionSessionId is not { Length: > 0 and <= 64 }
        || takeover.DetectedPlanSteps < 0
        || (
          takeover.Plan is null
            ? takeover.DetectedPlanSteps != 0
            : takeover.Plan.Steps.Count != takeover.DetectedPlanSteps
        )
        || takeover.Files is not { Count: <= 64 }
        || takeover.Files.Any(file =>
          file.RelativePath is not { Length: > 0 and <= 1_024 }
          || file.Operation is not { Length: > 0 and <= 64 }
          || file.FinalHash is not { Length: > 0 and <= 128 }
          || !file.Verified
        )
        || takeover.DirectCompletionStatus is not { Length: <= 128 }
        || takeover.ValidationStatus?.Length > 128
      )
    )
    {
      throw new SupervisionException(
        "supervision-takeover-invalid",
        "supervision-prepare",
        "The automatic supervision takeover snapshot is invalid.",
        false
      );
    }
  }

  private static async Task<(IReadOnlyList<ChatMessage> History, string? Diagnostic)> PrepareHistoryAsync(
    IServiceProvider services,
    IReadOnlyList<ChatMessage>? input,
    string objective,
    string stage,
    int? contextWindowOverrideTokens,
    CancellationToken cancellationToken
  )
  {
    var history = input ?? [];
    var settings = await services.GetRequiredService<ISettingsStore>().GetAsync(cancellationToken);
    var tokens = services.GetRequiredService<ITokenEstimator>();
    // Admission bounds retained Host state. Each role still budgets its full model
    // envelope (instructions, tools, evidence, images and output) before inference.
    var budget = Math.Max(0L, (contextWindowOverrideTokens ?? settings.Context.DefaultContextTokens)
      - settings.Context.ReservedResponseTokens - tokens.EstimateMessages([new ChatMessage("user", objective)]));
    var prepared = PersistentSessionCompactor.FitHistoryToInput(history, budget, tokens);
    if (prepared is null)
    {
      throw new SupervisionException(
        "supervision-history-too-large",
        stage,
        "The supervision history cannot fit its token budget without dropping required constraints. Reduce the required input before continuing; the original history was retained.",
        true,
        413
      );
    }
    return (prepared, ReferenceEquals(prepared, history) ? null
      : $"Host history compacted for inference: estimated {tokens.EstimateMessages(history)} → {tokens.EstimateMessages(prepared)} tokens; admission history budget {budget}. Original transcript retained.");
  }

  private async Task<DurableSupervisionRunView> TransitionAsync(
    LiveRunState state,
    string runState,
    string phase,
    string eventType,
    string? message,
    bool terminal,
    bool autoResumeEligible,
    string? waitReason,
    string? browserSessionId,
    CancellationToken cancellationToken,
    SupervisionRuntimeView? runtime = null,
    string? role = null,
    string? contextId = null,
    string? workItemId = null,
    SupervisionRecoverySnapshot? recovery = null,
    string? waitCode = null,
    bool captureRecovery = true,
    SlowRequestStatusView? slowRequest = null,
    string? rejectionReason = null,
    string? retryReason = null,
    long? durationMilliseconds = null,
    RecoveryDecisionEvent? recoveryDecision = null
  )
  {
    await state.TransitionGate.WaitAsync(
      cancellationToken
    );

    try
    {
      var current = state.Checkpoint;
      if (state.PersistenceFailed && !state.StopRequested && runState == DurableSupervisionRunStates.Running)
        throw new SupervisionException("supervision-checkpoint-paused", "supervision-checkpoint",
          "The objective requires explicit reconciliation after a persistence failure.", true, 409);
      if (state.StopRequested && runState == DurableSupervisionRunStates.Running)
        runState = DurableSupervisionRunStates.Cancelling;
      if (DurableSupervisionRunStates.IsTerminal(
        current.State
      ))
      {
        return SupervisionViewFactory.Create(
          current,
          state.Runtime
        );
      }

      var nextSequence = state.NextSequence();
      var now = DateTimeOffset.UtcNow;
      var effectiveRuntime = runtime ?? state.Runtime;
      var progressEvent = new SupervisionRunEvent(
        current.RunId,
        nextSequence,
        eventType,
        now,
        runState,
        message,
        terminal,
        role,
        contextId,
        workItemId,
        effectiveRuntime.CompletedItems,
        effectiveRuntime.TotalItems,
        slowRequest,
        RejectionReason: rejectionReason,
        RetryReason: retryReason,
        DurationMilliseconds: durationMilliseconds,
        RecoveryDecision: recoveryDecision
      );
      var next = current with
      {
        BrowserSessionId = browserSessionId ?? current.BrowserSessionId,
        State = runState,
        Phase = phase,
        Revision = checked(current.Revision + 1),
        AutoResumeEligible = autoResumeEligible,
        WaitReason = waitReason,
        Events = current.Events.Append(
          progressEvent
        ).TakeLast(
          MaximumEventsPerRun
        ).ToArray(),
        UpdatedAt = now,
        IntegritySha256 = string.Empty,
        Runtime = effectiveRuntime,
        Recovery = recovery ?? current.Recovery,
        WaitCode = waitCode
      };

      if (next.Durable)
      {
        if (captureRecovery && recovery is null)
        {
          using var scope = _scopeFactory.CreateScope();
          var recoveryService = scope.ServiceProvider.GetRequiredService<ISupervisionRecoveryService>();
          var capturedRecovery = await recoveryService.CaptureAsync(
            next,
            effectiveRuntime,
            current.Recovery?.Actions,
            cancellationToken
          );
          next = next with
          {
            Recovery = PreserveTrackedFileBaseline(
              current.Recovery,
              capturedRecovery
            )
          };
        }
        if (
          next.Recovery is not null
          && eventType == SupervisionEventTypeIds.WorkerClaimed
        )
        {
          next = next with
          {
            Recovery = next.Recovery with { ImagesPending = false }
          };
        }
        try
        {
          next = await _checkpoints.WriteAsync(next, current.Revision, cancellationToken);
        }
        catch (SupervisionException exception)
        {
          state.SuspendForPersistenceFailure(next, current.Revision, exception.Code);
          throw;
        }
      }

      state.Commit(next, effectiveRuntime);
      if (terminal)
      {
        state.Cancel();
      }
      return SupervisionViewFactory.Create(
        next,
        state.Runtime
      );
    }
    finally
    {
      state.TransitionGate.Release();
    }
  }

  private static SupervisionRecoverySnapshot PreserveTrackedFileBaseline(
    SupervisionRecoverySnapshot? prior,
    SupervisionRecoverySnapshot current
  )
  {
    if (prior is null || prior.TrackedFiles.Count == 0)
    {
      return current;
    }

    var priorByPath = prior.TrackedFiles.ToLookup(
      file => file.RelativePath,
      FileSystemPathSemantics.Comparer
    );
    return current with
    {
      TrackedFiles = current.TrackedFiles.SelectMany(file =>
        priorByPath[file.RelativePath]
          .Select(retained => retained with { RelativePath = file.RelativePath })
          .DefaultIfEmpty(file)
      ).Distinct().ToArray()
    };
  }

  private void EvictTerminalRuns()
  {
    if (_runs.Count < MaximumRuns)
    {
      return;
    }

    foreach (var candidate in _runs.Values.Where(
      state => state.CreateView() is { Terminal: true, ExecutionActive: false }
    ).OrderBy(
      state => state.Checkpoint.CreatedAt
    ).Take(
      Math.Max(
        1,
        _runs.Count - MaximumRuns + 1
      )
    ))
    {
      _runs.TryRemove(
        candidate.Checkpoint.RunId,
        out _
      );
    }
  }

  private bool HasWorkspaceExecutionOwner(LiveRunState candidate)
  {
    return _workspaceExecutions.TryGetValue(candidate.Checkpoint.WorkspaceId, out var execution)
      && !execution.IsCompleted;
  }

  private static string NormalizeRunId(string? clientRunId)
  {
    if (string.IsNullOrWhiteSpace(
      clientRunId
    ))
    {
      return Guid.NewGuid().ToString(
        "N"
      );
    }

    if (!Guid.TryParse(
      clientRunId,
      out var parsed
    ))
    {
      throw new SupervisionException(
        "supervision-run-id-invalid",
        "supervision-prepare",
        "Client run id must be a UUID.",
        true
      );
    }

    return parsed.ToString(
      "N"
    );
  }

  private static string NormalizeExistingRunId(string runId)
  {
    if (!Guid.TryParse(
      runId,
      out var parsed
    ))
    {
      throw new SupervisionException(
        "supervision-run-id-invalid",
        "supervision-request",
        "Supervision run id must be a UUID.",
        true
      );
    }

    return parsed.ToString(
      "N"
    );
  }

  private async Task RecordActionAsync(
    LiveRunState state,
    ValidatedLocalAction action,
    string phase,
    bool requiresApproval,
    string? result,
    CancellationToken cancellationToken
  )
  {
    // Inspection is already streamed as tool activity. It needs no recovery checkpoint.
    if (action.ReadOnly && !requiresApproval) return;

    var checkpoint = state.Checkpoint;
    var runtime = state.Runtime;
    var existing = checkpoint.Recovery?.Actions.FirstOrDefault(candidate => string.Equals(
      candidate.ActionId,
      action.ActionId,
      StringComparison.Ordinal
    ));
    var now = DateTimeOffset.UtcNow;
    var entry = new SupervisionActionCheckpoint(
      action.ActionId,
      runtime.Contexts.FirstOrDefault(context => context.State == SupervisionContextStates.Active)?.Id
        ?? runtime.Contexts.LastOrDefault(context => context.Role == "worker")?.Id
        ?? "worker-reconstructed",
      runtime.ActiveWorkItemId,
      action.Tool,
      phase,
      action.ReadOnly,
      requiresApproval,
      Hash(action.Arguments.GetRawText()),
      (action.PendingFileChanges
        ?? (action.PendingFileChange is null ? [] : [action.PendingFileChange])).Select(change => new SupervisionActionFileEffect(
        change.RelativePath.Replace('\\', '/'),
        change.Operation,
        change.ExistedBefore,
        change.OriginalHash,
        change.ExpectedFinalHash
      )).ToArray(),
      existing?.PreparedAt ?? now,
      now,
      string.IsNullOrEmpty(result) ? null : Hash(result),
      existing?.Reconciliation,
      action.ToolBatchId,
      action.ToolCallId,
      action.ToolBatchPosition
    );
    var actions = (checkpoint.Recovery?.Actions ?? [])
      .Where(candidate => !string.Equals(candidate.ActionId, action.ActionId, StringComparison.Ordinal))
      .Append(entry)
      .TakeLast(64)
      .ToArray();
    using var scope = _scopeFactory.CreateScope();
    var recoveryService = scope.ServiceProvider.GetRequiredService<ISupervisionRecoveryService>();
    var recovery = await recoveryService.CaptureAsync(
      checkpoint,
      runtime,
      actions,
      cancellationToken
    );
    var eventType = phase switch
    {
      ExecutionActionJournalPhases.Prepared => SupervisionEventTypeIds.ActionPrepared,
      ExecutionActionJournalPhases.AwaitingApproval => SupervisionEventTypeIds.ActionAwaitingApproval,
      ExecutionActionJournalPhases.InFlight => SupervisionEventTypeIds.ActionInFlight,
      ExecutionActionJournalPhases.Committed => SupervisionEventTypeIds.ActionCommitted,
      ExecutionActionJournalPhases.Rejected => SupervisionEventTypeIds.ActionRejected,
      _ => SupervisionEventTypeIds.ActionFailed
    };
    var actionRole = runtime.Contexts.FirstOrDefault(context => string.Equals(
      context.Id,
      entry.ContextId,
      StringComparison.Ordinal
    ))?.Role ?? runtime.ActiveRole ?? "worker";
    await TransitionAsync(
      state,
      checkpoint.State,
      checkpoint.Phase,
      eventType,
      $"Host action {action.ActionId} ({action.Tool}) entered durable phase {phase}.",
      terminal: false,
      autoResumeEligible: false,
      waitReason: null,
      browserSessionId: null,
      cancellationToken,
      runtime,
      role: actionRole,
      contextId: entry.ContextId,
      workItemId: entry.WorkItemId,
      recovery,
      captureRecovery: false
    );
  }

  private Task RecordTurnProgressAsync(
    LiveRunState state,
    SupervisionTurnProgress progress,
    CancellationToken cancellationToken
  )
  {
    if (progress.Transient
      || progress.EventType is SupervisionEventTypeIds.TurnReasoning
      or SupervisionEventTypeIds.TurnStatus
      or "context.usage")
    {
      state.PublishTransient(progress);
      return Task.CompletedTask;
    }
    var checkpoint = state.Checkpoint;
    return TransitionAsync(
      state,
      checkpoint.State,
      checkpoint.Phase,
      progress.EventType,
      progress.Message,
      terminal: false,
      autoResumeEligible: false,
      waitReason: null,
      browserSessionId: null,
      cancellationToken,
      state.Runtime,
      role: progress.Role,
      contextId: progress.ContextId,
      workItemId: progress.WorkItemId,
      slowRequest: progress.SlowRequest,
      retryReason: progress.RetryReason,
      durationMilliseconds: progress.DurationMilliseconds
    );
  }

  private static bool CanRetryTurnAfterInactivity(LiveRunState state)
  {
    return !(state.Checkpoint.Recovery?.Actions ?? []).Any(action =>
      action.Phase is SupervisionActionPhases.Prepared
        or SupervisionActionPhases.AwaitingApproval
        or SupervisionActionPhases.InFlight
        or SupervisionActionPhases.Ambiguous
    );
  }

  private static string Hash(string value)
  {
    return Convert.ToHexString(
      SHA256.HashData(Encoding.UTF8.GetBytes(value))
    ).ToLowerInvariant();
  }

  private sealed class DurableExecutionActionJournal(
    DurableSupervisionRunCoordinator owner,
    LiveRunState state
  ) : IExecutionActionJournal, IExecutionActionJournalStateReader
  {
    public Task RecordAsync(
      ValidatedLocalAction action,
      string phase,
      bool requiresApproval,
      string? result,
      CancellationToken cancellationToken
    )
    {
      return owner.RecordActionAsync(
        state,
        action,
        phase,
        requiresApproval,
        result,
        cancellationToken
      );
    }

    public ExecutionActionJournalState GetState()
    {
      var actions = state.Checkpoint.Recovery?.Actions ?? [];
      var unresolved = actions.Where(action => action.Phase is
        SupervisionActionPhases.Prepared
        or SupervisionActionPhases.AwaitingApproval
        or SupervisionActionPhases.InFlight
        or SupervisionActionPhases.Ambiguous
      ).ToArray();
      return new ExecutionActionJournalState(
        unresolved.Length > 0,
        unresolved.Any(action =>
          action.Phase == SupervisionActionPhases.AwaitingApproval
        ),
        unresolved.Any(action => string.Equals(
          action.Tool,
          "run_validation_profile",
          StringComparison.Ordinal
        )),
        actions.Count(action =>
          !action.ReadOnly
          && action.Phase == SupervisionActionPhases.Committed
        )
      );
    }
  }

  private sealed class DurableSupervisionTurnProgressSink(
    DurableSupervisionRunCoordinator owner,
    LiveRunState state
  ) : ISupervisionTurnProgressSink
  {
    public Task ReportAsync(
      SupervisionTurnProgress progress,
      CancellationToken cancellationToken
    )
    {
      return owner.RecordTurnProgressAsync(
        state,
        progress,
        cancellationToken
      );
    }

    public bool CanRetryAfterInactivity()
    {
      return CanRetryTurnAfterInactivity(state);
    }
  }

  private sealed class LiveRunState
  {
    private readonly object _gate = new();
    private readonly int _maximumEvents;
    private DurableSupervisionCheckpoint _checkpoint;
    private SupervisionRuntimeView _runtime;
    private IReadOnlyList<SupervisionRunEvent> _transientEvents = [];
    private ContextUsageView? _latestContextUsage;
    private long _eventSequence;
    private TaskCompletionSource _changed = NewSignal();
    private CancellationTokenSource _cancellation = new();
    private string? _durabilityError;
    private bool _stopRequested;
    private bool _executionReserved;
    private Task? _execution;

    public LiveRunState(
      DurableSupervisionCheckpoint checkpoint,
      int maximumEvents,
      SupervisionRuntimeView runtime,
      IReadOnlyList<ChatMessage> history,
      IReadOnlyList<ChatImageAttachment> images,
      AgenticRouter.Api.Chat.ToolWindowContext? toolWindow = null,
      BackgroundBrowserReference? backgroundBrowser = null
    )
    {
      _checkpoint = checkpoint;
      _maximumEvents = maximumEvents;
      _runtime = runtime;
      _eventSequence = checkpoint.Events.LastOrDefault()?.Sequence ?? 0;
      History = history;
      Images = images;
      ToolWindow = toolWindow;
      BackgroundBrowser = backgroundBrowser;
    }

    public SemaphoreSlim TransitionGate { get; } = new(
      1,
      1
    );

    public IReadOnlyList<ChatMessage> History { get; private set; }

    public IReadOnlyList<ChatImageAttachment> Images { get; private set; }
    public AgenticRouter.Api.Chat.ToolWindowContext? ToolWindow { get; }
    public BackgroundBrowserReference? BackgroundBrowser { get; }

    public CancellationToken ExecutionToken => _cancellation.Token;
    public Task? Execution { get { lock (_gate) return _execution; } }
    public bool PersistenceFailed { get { lock (_gate) return _durabilityError is not null; } }
    public bool StopRequested { get { lock (_gate) return _stopRequested; } }

    public DurableSupervisionCheckpoint Checkpoint
    {
      get
      {
        lock (_gate)
        {
          return _checkpoint;
        }
      }
    }

    public SupervisionRuntimeView Runtime
    {
      get
      {
        lock (_gate)
        {
          return _runtime;
        }
      }
    }

    public DurableSupervisionRunView CreateView()
    {
      lock (_gate)
      {
        return SupervisionViewFactory.Create(
          _checkpoint,
          _runtime
        ) with
        {
          ExecutionActive = _executionReserved || _execution is { IsCompleted: false },
          DurabilityError = _durabilityError
        };
      }
    }

    public LiveReadBatch ReadAfter(long afterSequence)
    {
      lock (_gate)
      {
        var events = _checkpoint.Events.Concat(_transientEvents).Where(
          item => item.Sequence > afterSequence
        ).OrderBy(
          item => item.Sequence
        ).TakeLast(
          _maximumEvents
        ).Select(item =>
          item.Terminal
          && item.ContextUsage is null
          && _latestContextUsage is not null
            ? item with { ContextUsage = _latestContextUsage }
            : item
        ).ToArray();
        return new LiveReadBatch(
          events,
          DurableSupervisionRunStates.IsTerminal(
            _checkpoint.State
          ),
          _changed.Task
        );
      }
    }

    public void Commit(
      DurableSupervisionCheckpoint checkpoint,
      SupervisionRuntimeView? runtime = null
    )
    {
      TaskCompletionSource signal;
      lock (_gate)
      {
        _checkpoint = checkpoint;
        if (_stopRequested || checkpoint.Events.LastOrDefault()?.Type == SupervisionEventTypeIds.Resumed)
          _durabilityError = null;
        _runtime = runtime ?? _runtime;
        signal = _changed;
        _changed = NewSignal();
      }
      signal.TrySetResult();
    }

    public long NextSequence()
    {
      lock (_gate)
      {
        return checked(++_eventSequence);
      }
    }

    public void PublishTransient(SupervisionTurnProgress progress)
    {
      TaskCompletionSource signal;
      lock (_gate)
      {
        if (DurableSupervisionRunStates.IsTerminal(_checkpoint.State))
        {
          return;
        }
        var runtime = _runtime;
        _latestContextUsage = progress.ContextUsage ?? _latestContextUsage;
        _transientEvents = _transientEvents.Append(
          new SupervisionRunEvent(
            _checkpoint.RunId,
            checked(++_eventSequence),
            progress.EventType,
            DateTimeOffset.UtcNow,
            _checkpoint.State,
            progress.Message,
            false,
            progress.Role,
            progress.ContextId,
            progress.WorkItemId,
            runtime.CompletedItems,
            runtime.TotalItems,
            progress.SlowRequest,
            progress.ContextUsage,
            progress.LocalAction,
            RetryReason: progress.RetryReason,
            DurationMilliseconds: progress.DurationMilliseconds,
            ToolWindow: progress.ToolWindow
          )
        ).TakeLast(_maximumEvents).ToArray();
        signal = _changed;
        _changed = NewSignal();
      }
      signal.TrySetResult();
    }

    public void Cancel()
    {
      _cancellation.Cancel();
    }

    public void RequestStop()
    {
      lock (_gate) _stopRequested = true;
      _cancellation.Cancel();
    }

    public void SuspendForPersistenceFailure(DurableSupervisionCheckpoint attempted, long persistedRevision, string code)
    {
      TaskCompletionSource signal;
      lock (_gate)
      {
        _durabilityError = code;
        var message = "Checkpoint persistence is unavailable. Execution is paused for explicit reconciliation; the last saved checkpoint was preserved.";
        _runtime = attempted.Runtime ?? _runtime;
        var progress = new SupervisionRunEvent(attempted.RunId, ++_eventSequence,
          SupervisionEventTypeIds.AwaitingUser, DateTimeOffset.UtcNow,
          DurableSupervisionRunStates.AwaitingUser, message, false);
        _checkpoint = attempted with
        {
          Revision = persistedRevision,
          State = DurableSupervisionRunStates.AwaitingUser,
          Phase = SupervisionRunPhases.Recovery,
          AutoResumeEligible = false,
          WaitReason = message,
          WaitCode = code,
          Events = attempted.Events.Append(progress).TakeLast(_maximumEvents).ToArray()
        };
        signal = _changed;
        _changed = NewSignal();
      }
      signal.TrySetResult();
      // Interrupt this turn, keeping the objective recoverable rather than cancelled.
      _cancellation.Cancel();
    }

    public void PublishCancellationState(bool settled)
    {
      TaskCompletionSource signal;
      lock (_gate)
      {
        // A timeout notification racing actual completion must never revive a terminal run.
        if (!settled && DurableSupervisionRunStates.IsTerminal(_checkpoint.State)) return;
        var state = settled ? DurableSupervisionRunStates.Cancelled : DurableSupervisionRunStates.Cancelling;
        var message = settled ? "Host execution has stopped. Cancellation could not be saved."
          : "Cancellation was requested, but execution has not confirmed shutdown within 30 seconds.";
        var progress = new SupervisionRunEvent(_checkpoint.RunId, ++_eventSequence,
          settled ? SupervisionEventTypeIds.Cancelled : SupervisionEventTypeIds.Cancelling,
          DateTimeOffset.UtcNow, state, message, settled);
        _checkpoint = _checkpoint with
        {
          State = state,
          AutoResumeEligible = false,
          WaitReason = message,
          WaitCode = settled ? _durabilityError : "supervision-cancellation-pending",
          Events = _checkpoint.Events.Append(progress).TakeLast(_maximumEvents).ToArray()
        };
        signal = _changed;
        _changed = NewSignal();
      }
      signal.TrySetResult();
    }

    public void ReplaceInputs(
      IReadOnlyList<ChatMessage> history,
      IReadOnlyList<ChatImageAttachment> images
    )
    {
      lock (_gate)
      {
        History = history.ToArray();
        Images = images.ToArray();
      }
    }

    public bool TryReserveExecution()
    {
      lock (_gate)
      {
        if (
          _executionReserved
          || _execution is { IsCompleted: false }
          || DurableSupervisionRunStates.IsTerminal(_checkpoint.State)
          || !string.Equals(
            _checkpoint.State,
            DurableSupervisionRunStates.Prepared,
            StringComparison.Ordinal
          )
        )
        {
          return false;
        }
        _executionReserved = true;
        if (_cancellation.IsCancellationRequested)
        {
          _cancellation.Dispose();
          _cancellation = new CancellationTokenSource();
        }
        return true;
      }
    }

    public void AttachExecution(Task execution)
    {
      lock (_gate)
      {
        _execution = execution;
        _executionReserved = false;
      }
    }

    public void ReleaseExecutionReservation()
    {
      lock (_gate)
      {
        _executionReserved = false;
      }
    }

    public void CompleteExecution()
    {
      lock (_gate)
      {
        _executionReserved = false;
      }
    }

    private static TaskCompletionSource NewSignal()
    {
      return new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously
      );
    }
  }

  private sealed record LiveReadBatch(
    IReadOnlyList<SupervisionRunEvent> Events,
    bool Terminal,
    Task Signal
  );
}
