using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgenticRouter.Api.Platform;
using AgenticRouter.Api.Providers;

namespace AgenticRouter.Api.Execution;

public sealed record QwenCodeHarnessOptions(
  string? ExecutablePath,
  string? ManagedCliPath,
  string RuntimeDirectory,
  TimeSpan StartupTimeout,
  TimeSpan RequestTimeout
);

public sealed class QwenCodeHarnessAdapter : IAgentHarness, IAgentHarnessTransport, IAgentHarnessSteeringTransport
{
  private const int MaximumActivityText = 8_192;
  private const int MaximumNativeDiagnosticsPerTurn = 8;
  private const int MaximumSessionsPerWorkspace = 4;
  private static readonly TimeSpan AvailabilityCacheDuration = TimeSpan.FromMinutes(1);
  private static readonly string[] RequiredFeatures =
  [
    "session_create",
    "session_scope_override",
    "session_prompt",
    "session_cancel",
    "session_events",
    "typed_event_schema",
    "session_set_model",
    "session_permission_vote",
    "session_mid_turn_message_mutation",
    "session_mid_turn_message_query",
    "session_context",
    "session_close",
    "workspace_providers",
    "require_auth"
  ];
  private static readonly string[] DefaultCoreTools =
  [
    "web_fetch",
    "web_search",
    "todo_write"
  ];
  private static readonly HarnessDefinition AdapterDefinition = new(
    HarnessIds.QwenCode,
    "Qwen Code",
    true,
    "Qwen Code HTTP daemon with typed SSE, isolated local configuration, and Host-observed effects.",
    new HarnessCapabilities(
      SupportsStreaming: true,
      SupportsThinking: true,
      SupportsResume: true,
      SupportsCancel: true,
      SupportsApprovals: true,
      SupportsToolEvents: true,
      SupportsStructuredEdits: true,
      SupportsStaleProtection: true,
      SupportsSubagents: false,
      SupportsSandbox: false,
      SupportsSessionDiff: false,
      SupportsNativePermissions: true,
      SupportsSteering: true,
      SupportsNativeWebSearch: true,
      SupportsHostWebSearch: true,
      SupportsUserInput: true,
      SupportsImages: true
    ),
    [ModelProviderIds.OllamaLocal, ModelProviderIds.Seppia]
  );

  private readonly QwenCodeHarnessOptions _options;
  private readonly IHttpClientFactory _httpClients;
  private readonly HarnessMcpHostBridge _hostTools;
  private readonly ILogger<QwenCodeHarnessAdapter> _logger;
  private readonly SemaphoreSlim _availabilityGate = new(1, 1);
  private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
  private readonly SemaphoreSlim _turnGate = new(1, 1);
  private readonly object _processOutputGate = new();
  private readonly Queue<string> _recentProcessOutput = new();
  private readonly ConcurrentDictionary<string, QwenSession> _sessions = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, PendingPermission> _permissions = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, ActiveTurn> _activeTurns = new(StringComparer.Ordinal);
  private readonly Dictionary<string, DormantRuntime> _dormantRuntimes = new(StringComparer.Ordinal);
  private Process? _process;
  private Uri? _serverUri;
  private string? _token;
  private string? _configurationKey;
  private string? _sessionGroupId;
  private string? _activeRuntimeDirectory;
  private HarnessAvailability? _cachedAvailability;
  private long _sessionUseSequence;
  private bool _disposed;

  public QwenCodeHarnessAdapter(
    QwenCodeHarnessOptions options,
    IHttpClientFactory httpClients,
    HarnessMcpHostBridge hostTools,
    ILogger<QwenCodeHarnessAdapter> logger
  )
  {
    _options = options;
    _httpClients = httpClients;
    _hostTools = hostTools;
    _logger = logger;
  }

  public HarnessDefinition Definition => AdapterDefinition;

  public IAsyncEnumerable<TEvent> ExecuteAsync<TEvent>(
    AgentHarnessExecution<TEvent> execution,
    CancellationToken cancellationToken
  )
  {
    return execution.ExecuteExternalAsync(this, cancellationToken);
  }

  public async ValueTask<HarnessAvailability> GetAvailabilityAsync(
    CancellationToken cancellationToken
  )
  {
    if (
      _cachedAvailability is { } cached
      && DateTimeOffset.UtcNow - cached.CheckedAt < AvailabilityCacheDuration
    )
    {
      return cached;
    }

    await _availabilityGate.WaitAsync(cancellationToken);
    try
    {
      var command = ResolveCommand();
      var startInfo = CreateStartInfo(command, _options.RuntimeDirectory);
      startInfo.ArgumentList.Add("--version");
      using var process = new Process { StartInfo = startInfo };
      if (!process.Start())
      {
        throw new InvalidOperationException("Process.Start returned false.");
      }
      var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
      var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      timeout.CancelAfter(_options.StartupTimeout);
      await process.WaitForExitAsync(timeout.Token);
      var output = (await outputTask).Trim();
      var error = (await errorTask).Trim();
      if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
      {
        throw new InvalidOperationException($"Exit {process.ExitCode}: {Truncate(error)}");
      }
      _cachedAvailability = HarnessAvailability.Ready(
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0]
      );
    }
    catch (Exception exception) when (
      exception is not OperationCanceledException
      || !cancellationToken.IsCancellationRequested
    )
    {
      _logger.LogInformation(exception, "Qwen Code harness is unavailable.");
      _cachedAvailability = HarnessAvailability.Missing(
        "Qwen Code executable was not found or could not be started."
      );
    }
    finally
    {
      _availabilityGate.Release();
    }
    return _cachedAvailability;
  }

  public async IAsyncEnumerable<HarnessEvent> StartTurnAsync(
    HarnessTurnRequest request,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    Validate(request);
    await _turnGate.WaitAsync(cancellationToken);
    ActiveTurn? active = null;
    StreamReader? eventReader = null;
    HttpResponseMessage? resumedResponse = null;
    var acceptedNativeTurn = false;
    var nativeTurnSettled = false;
    try
    {
      var hostProfile = request.HostCapabilities ?? throw Failure(
        "qwen-code-host-profile-missing",
        "Qwen Code requires the Agentic Router Host capability profile."
      );
      var hostBridgeTools = HostBridgeTools(hostProfile);
      var bridge = await _hostTools.ConfigureClientAsync(
        HarnessIds.QwenCode,
        hostBridgeTools,
        cancellationToken
      );
      await EnsureStartedAsync(
        request.ProviderEndpoint!,
        request.Model,
        request.ContextWindowTokens
          ?? throw Failure(
            "qwen-code-context-missing",
            "Qwen Code requires a Host-resolved context window."
        ),
        request.WorkingDirectory,
        bridge,
        hostProfile,
        hostBridgeTools,
        request.UseMinimalToolInventory,
        request.SessionGroupId,
        cancellationToken,
        request.InferenceEndpoint
      );
      var nativeCapabilities = request.UseMinimalToolInventory
        ? ActiveNativeTools(hostProfile).Concat(CoreTools(hostProfile, true))
        : HarnessCapabilityProjection.NativeCommonTools(HarnessIds.QwenCode)
          .Concat(CoreTools(hostProfile, false));
      nativeCapabilities = nativeCapabilities
        .Distinct(StringComparer.Ordinal)
        .ToArray();
      var hostBridgeNames = hostBridgeTools
        .Select(tool => tool.Name)
        .ToArray();
      string[] capabilityNotes =
        [
          $"Agentic Router common capabilities implemented by Qwen native tools for this turn: {string.Join(", ", nativeCapabilities)}.",
          $"Agentic Router common capabilities supplied through the Host bridge for this turn: {string.Join(", ", hostBridgeNames)}.",
          hostBridgeNames.Length == 0
            ? "No Host bridge tool is available for this turn."
            : $"Deferred Host tools use exact names mcp__agentic_router__<canonical-name>. Resolve only one permitted selector with tool_search when needed: {string.Join(", ", hostBridgeNames.Select(name => $"select:mcp__agentic_router__{name}"))}.",
          $"Host approval policy: {hostProfile.ApprovalPolicy}."
        ];
      var turnPrompt = HarnessConversationPromptBuilder.Create(
        request, request.ContextRecoveryInputBudget.HasValue ? null
          : _sessions.GetValueOrDefault(request.SessionId)?.SynchronizedThroughVersion, capabilityNotes);
      var session = await GetOrCreateSessionAsync(request, cancellationToken);
      var opened = await OpenTurnEventsAsync(request, session, cancellationToken);
      session = opened.Session;
      using var eventsResponse = opened.Response;
      if (opened.Recreated)
        turnPrompt = HarnessConversationPromptBuilder.Create(request, null, capabilityNotes);
      active = new ActiveTurn(
        request.SessionId,
        session.SessionId,
        session.ClientId,
        request.WorkingDirectory
      );
      _activeTurns[request.SessionId] = active;
      using var hostTurn = _hostTools.BeginTurn(
        HarnessIds.QwenCode,
        session.SessionId,
        request.SessionId,
        hostProfile
      );
      if (opened.Recreated)
        yield return Event("warning", active,
          message: "Qwen Code native session was missing. The Host recreated it once and restored canonical history before submitting the prompt.");

      yield return Event(
        "turn.started",
        active,
        message: opened.Recreated
          ? $"Qwen Code session {session.SessionId} recreated after the native session disappeared; canonical Host history restored before prompt submission."
          : $"Qwen Code session {session.SessionId} started."
      );

      var nativeEffort = request.ModelSupportsReasoning && request.RequestedEffort is not null
        && session.ReasoningEfforts.Contains(request.RequestedEffort, StringComparer.Ordinal);
      if (nativeEffort)
      {
        await SendAsync(
          HttpMethod.Post,
          $"session/{EncodePath(session.SessionId)}/config-option",
          new
          {
            configId = "reasoning_effort",
            value = request.RequestedEffort
          },
          session.ClientId,
          cancellationToken
        );
      }
      if (request.RequestedEffort is not null) yield return Event(
        nativeEffort
          ? "effort.applied"
          : "effort.prompt-guided",
        active,
        message: nativeEffort
          ? $"Applied {request.RequestedEffort} effort through the Qwen Code reasoning_effort session option."
          : $"The Qwen Code session does not advertise {request.RequestedEffort} reasoning effort; effort is prompt-guided for this turn."
      );

      var prompt = await SubmitPromptAsync(
        session,
        new
        {
          prompt = CreatePromptContent(turnPrompt.Text, request.Images)
        },
        cancellationToken
      );
      active.PromptId = RequiredString(prompt, "promptId");
      acceptedNativeTurn = true;
      // Accepted input is already in native history, even if generation later fails.
      session.SynchronizedThroughVersion = turnPrompt.SynchronizedThroughVersion;
      var baselineEventId = Long(prompt, "lastEventId") ?? 0;

      await using var stream = await eventsResponse.Content.ReadAsStreamAsync(cancellationToken);
      eventReader = new StreamReader(stream, new UTF8Encoding(false, true));
      var reconnects = 0;
      async Task ReconnectEventsAsync()
      {
        using var reconnectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reconnectTimeout.CancelAfter(_options.RequestTimeout);
        eventReader.Dispose();
        resumedResponse?.Dispose();
        while (reconnects < 3)
        {
          reconnects++;
          await Task.Delay(TimeSpan.FromMilliseconds(250 * reconnects), cancellationToken);
          try
          {
            using var resumeRequest = CreateRequest(HttpMethod.Get,
              $"session/{EncodePath(session.SessionId)}/events?connectReason=reconnect", session.ClientId);
            resumeRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            resumeRequest.Headers.TryAddWithoutValidation("Last-Event-ID", baselineEventId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            resumedResponse = await Client().SendAsync(resumeRequest, HttpCompletionOption.ResponseHeadersRead, reconnectTimeout.Token);
            await EnsureSuccessAsync(resumedResponse, "qwen-code-reconnect", reconnectTimeout.Token);
            eventReader = new StreamReader(await resumedResponse.Content.ReadAsStreamAsync(cancellationToken), new UTF8Encoding(false, true));
            return;
          }
          catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
          {
            throw Failure("qwen-code-reconnect-timeout", "Qwen Code reconnection exceeded the configured request timeout; the accepted prompt was not resubmitted.");
          }
          catch (Exception exception) when (exception is HttpRequestException or IOException or HarnessException)
          {
            resumedResponse?.Dispose();
          }
        }
        throw Failure("qwen-code-reconnect-exhausted",
          "Qwen Code event tracking could not be restored after three attempts. The Host will cancel the untracked native turn; the accepted prompt was not resubmitted.");
      }
      var tools = new Dictionary<string, string>(StringComparer.Ordinal);
      var preservedUpdateTypes = new HashSet<string>(StringComparer.Ordinal);
      var preservedEventTypes = new HashSet<string>(StringComparer.Ordinal);
      var textDeltas = new TextDeltaCoalescer();
      var assistantCharacters = 0;
      var nativeDiagnostics = 0;
      Task<string?>? lineRead = null;
      Task<HarnessEvent>? hostToolRead = null;
      while (true)
      {
        lineRead ??= ReadEventLineAsync(eventReader, cancellationToken);
        hostToolRead ??= hostTurn.Events.ReadAsync(cancellationToken).AsTask();
        var next = await Task.WhenAny(lineRead, hostToolRead);
        if (ReferenceEquals(next, hostToolRead))
        {
          var hostToolEvent = await hostToolRead;
          hostToolRead = null;
          yield return hostToolEvent;
          continue;
        }
        string? line;
        try { line = await lineRead; }
        catch (HarnessException exception) when (exception.Code == "qwen-code-event-stream-failed") { line = null; }
        lineRead = null;
        if (line is null)
        {
          await ReconnectEventsAsync();
          foreach (var pending in textDeltas.Flush()) yield return pending;
          yield return Event("warning", active, message: "Qwen Code event stream reconnected to the same accepted prompt; no actions were resubmitted.");
          continue;
        }
        if (!line.StartsWith("data:", StringComparison.Ordinal))
        {
          continue;
        }
        var json = line[5..].TrimStart();
        if (json.Length == 0)
        {
          continue;
        }

        JsonElement payload;
        try
        {
          using var document = JsonDocument.Parse(json);
          payload = document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
          throw new HarnessException(
            "qwen-code-protocol-json",
            "Qwen Code returned malformed event data.",
            Truncate(exception.Message),
            true,
            exception,
            HarnessIds.QwenCode
          );
        }

        var eventId = Long(payload, "id");
        if (eventId.HasValue && eventId.Value <= baselineEventId)
        {
          continue;
        }
        if (eventId.HasValue) baselineEventId = eventId.Value;
        var type = String(payload, "type");
        if (type is null || !payload.TryGetProperty("data", out var data))
        {
          foreach (var pending in textDeltas.Flush())
          {
            yield return pending;
          }
          if (nativeDiagnostics < MaximumNativeDiagnosticsPerTurn)
          {
            nativeDiagnostics++;
            yield return Event("native.event", active, native: payload);
          }
          continue;
        }

        if (!string.Equals(type, "session_update", StringComparison.Ordinal))
        {
          foreach (var pending in textDeltas.Flush())
          {
            yield return pending;
          }
        }

        switch (type)
        {
          case "session_update":
            {
              var mapped = MapSessionUpdate(
                active,
                data,
                payload,
                tools,
                preservedUpdateTypes
              );
              if (mapped is null)
              {
                break;
              }
              if (string.Equals(mapped.Type, "assistant.delta", StringComparison.Ordinal))
              {
                assistantCharacters += mapped.Delta?.Length ?? 0;
              }
              if (string.Equals(mapped.Type, "native.event", StringComparison.Ordinal))
              {
                if (nativeDiagnostics >= MaximumNativeDiagnosticsPerTurn)
                {
                  break;
                }
                nativeDiagnostics++;
              }
              foreach (var ready in textDeltas.Accept(mapped))
              {
                yield return ready;
              }
              break;
            }
          case "permission_request":
            yield return MapPermission(active, data, payload);
            break;
          case "turn_complete" when MatchesPrompt(active, data):
            {
              nativeTurnSettled = true;
              var stopReason = String(data, "stopReason") ?? "unknown";
              if (string.Equals(stopReason, "end_turn", StringComparison.Ordinal))
              {
                if (assistantCharacters == 0)
                {
                  yield return Event(
                    "turn.failed",
                    active,
                    message: "Qwen Code completed without an assistant response.",
                    errorCode: "qwen-code-empty-response",
                    terminal: HarnessTerminalState.Failed,
                    native: payload
                  );
                }
                else
                {
                  yield return Event(
                    "turn.completed",
                    active,
                    message: "Qwen Code completed the turn.",
                    terminal: HarnessTerminalState.Completed,
                    native: payload
                  );
                }
              }
              else if (string.Equals(stopReason, "cancelled", StringComparison.Ordinal))
              {
                yield return Event(
                  "turn.cancelled",
                  active,
                  message: "Qwen Code cancelled the turn.",
                  terminal: HarnessTerminalState.Cancelled,
                  native: payload
                );
              }
              else
              {
                yield return Event(
                  "turn.failed",
                  active,
                  message: $"Qwen Code stopped with reason {stopReason}.",
                  errorCode: $"qwen-code-stop-{stopReason}",
                  terminal: stopReason is "max_tokens" or "length"
                    ? HarnessTerminalState.Partial
                    : HarnessTerminalState.Failed,
                  native: payload
                ) with
                { FinishReason = stopReason };
              }
              yield break;
            }
          case "turn_error" when MatchesPrompt(active, data):
            nativeTurnSettled = true;
            yield return Event(
              "turn.failed",
              active,
              message: String(data, "message") ?? "Qwen Code reported a turn error.",
              errorCode: "qwen-code-turn-error",
              terminal: HarnessTerminalState.Failed,
              native: payload
            );
            yield break;
          case "client_evicted":
          case "stream_error":
            await ReconnectEventsAsync();
            yield return Event("warning", active, message: $"Qwen Code stream recovered after {type}; continuing the same accepted prompt.");
            break;
          case "session_died":
            nativeTurnSettled = true;
            yield return Event(
              "turn.failed",
              active,
              message: $"Qwen Code event stream terminated: {type}.",
              errorCode: $"qwen-code-{type.Replace('_', '-')}",
              terminal: HarnessTerminalState.Failed,
              native: payload
            );
            yield break;
          case "slow_client_warning":
          case "history_truncated":
          case "state_resync_required":
            if (reconnects > 0 && type == "state_resync_required")
              throw Failure("qwen-code-reconnect-gap",
                "Qwen Code cannot replay all events after disconnection. The Host will cancel the untracked native turn rather than repeat accepted actions or claim unverified success.");
            yield return Event(
              "warning",
              active,
              message: $"Qwen Code reported {type.Replace('_', ' ')}.",
              native: payload
            );
            break;
          case "permission_resolved":
          case "model_switched":
          case "session_snapshot":
            if (
              nativeDiagnostics < MaximumNativeDiagnosticsPerTurn
              && preservedEventTypes.Add(type)
            )
            {
              nativeDiagnostics++;
              yield return Event("native.event", active, native: payload);
            }
            break;
          case "model_switch_failed":
            yield return Event(
              "turn.failed",
              active,
              message: $"Qwen Code rejected exact model {request.Model}.",
              errorCode: "qwen-code-model-switch-failed",
              terminal: HarnessTerminalState.Failed,
              native: payload
            );
            yield break;
          default:
            if (
              nativeDiagnostics < MaximumNativeDiagnosticsPerTurn
              && preservedEventTypes.Add(type)
            )
            {
              nativeDiagnostics++;
              yield return Event("native.event", active, native: payload);
            }
            break;
        }
      }
    }
    finally
    {
      try
      {
        eventReader?.Dispose();
        resumedResponse?.Dispose();
        if (cancellationToken.IsCancellationRequested || (acceptedNativeTurn && !nativeTurnSettled))
        {
          using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
          try { await CancelTurnAsync(request.SessionId, cleanup.Token); }
          catch (Exception exception) { _logger.LogWarning(exception, "Native Qwen cancellation could not be confirmed after tracking ended for {SessionId}.", request.SessionId); }
        }
        _activeTurns.TryRemove(request.SessionId, out _);
        if (active is not null)
        {
          foreach (var pending in _permissions.Where(
            pair => string.Equals(pair.Value.SessionId, active.QwenSessionId, StringComparison.Ordinal)
          ).ToArray())
          {
            _permissions.TryRemove(pending.Key, out _);
          }
        }
        if (
          request.ReleaseWorkspaceAfterTurn
          || (
            request.ReleaseWorkspaceOnCancellation
            && cancellationToken.IsCancellationRequested
          )
        )
        {
          await ReleaseWorkspaceAsync();
        }
      }
      finally
      {
        _turnGate.Release();
      }
    }
  }

  private static IReadOnlyList<object> CreatePromptContent(
    string text,
    IReadOnlyList<HarnessImageInput>? images
  )
  {
    var content = new List<object>
    {
      new { type = "text", text }
    };
    if (images is null)
    {
      return content;
    }
    content.AddRange(images.Select(image => (object)new
    {
      type = "image",
      data = Convert.ToBase64String(image.Bytes),
      mimeType = image.MimeType
    }));
    return content;
  }

  public async Task ResolveApprovalAsync(
    string approvalId,
    bool approved,
    CancellationToken cancellationToken
  )
  {
    if (!_permissions.TryRemove(approvalId, out var pending))
    {
      throw Failure("qwen-code-permission-stale", "The Qwen Code permission is no longer pending.");
    }
    var optionId = approved ? pending.AllowOnceOptionId : pending.RejectOnceOptionId;
    object body = optionId is null
      ? new { outcome = new { outcome = "cancelled" } }
      : new { outcome = new { outcome = "selected", optionId } };
    await SendAsync(
      HttpMethod.Post,
      $"permission/{EncodePath(approvalId)}",
      body,
      pending.ClientId,
      cancellationToken
    );
  }

  public Task ResolveToolCallAsync(
    string toolCallId,
    bool succeeded,
    string output,
    CancellationToken cancellationToken
  )
  {
    return _hostTools.ResolveToolCallAsync(
      HarnessIds.QwenCode,
      toolCallId,
      succeeded,
      output,
      cancellationToken
    );
  }

  public async Task CancelTurnAsync(
    string sessionId,
    CancellationToken cancellationToken
  )
  {
    if (!_activeTurns.TryGetValue(sessionId, out var active))
    {
      return;
    }
    await SendAsync(
      HttpMethod.Post,
      $"session/{EncodePath(active.QwenSessionId)}/cancel",
      null,
      active.ClientId,
      cancellationToken,
      HttpStatusCode.NoContent
    );
  }

  public bool IsSteeringReady(string sessionId)
    => _activeTurns.TryGetValue(sessionId, out var active)
      && !string.IsNullOrWhiteSpace(active.PromptId);

  public async Task<HarnessSteerResult> SteerTurnAsync(
    HarnessSteerRequest request,
    CancellationToken cancellationToken
  )
  {
    if (
      !_activeTurns.TryGetValue(request.SessionId, out var active)
      || string.IsNullOrWhiteSpace(active.PromptId)
    )
    {
      throw Failure(
        "qwen-code-steer-stale",
        "The Qwen Code turn is no longer available for steering."
      );
    }
    if (active.RetiredSteeringIds.ContainsKey(request.MessageId))
      throw Failure("qwen-code-steer-retired", "This steering identifier was already released. Review the turn before submitting a new message.");

    var result = await SendAsync(
      HttpMethod.Post,
      $"session/{EncodePath(active.QwenSessionId)}/mid-turn-message",
      new
      {
        message = request.Message,
        messageId = request.MessageId
      },
      active.ClientId,
      cancellationToken
    );
    if (
      result.ValueKind != JsonValueKind.Object
      || !result.TryGetProperty("accepted", out var accepted)
      || accepted.ValueKind != JsonValueKind.True
    )
    {
      throw Failure(
        "qwen-code-steer-rejected",
        "Qwen Code did not accept the steering message."
      );
    }

    var returnedMessageId = String(result, "messageId");
    if (returnedMessageId is null || !string.Equals(returnedMessageId, request.MessageId, StringComparison.Ordinal))
    {
      throw Failure(
        "qwen-code-steer-unverified",
        "Qwen Code did not acknowledge the requested steering message identifier."
      );
    }
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(_options.RequestTimeout);
    try
    {
      while (true)
      {
        var reconciliation = await SendAsync(
          HttpMethod.Get,
          $"session/{EncodePath(active.QwenSessionId)}/mid-turn-messages",
          null,
          active.ClientId,
          timeout.Token
        );
        if (reconciliation.ValueKind != JsonValueKind.Object)
          throw Failure("qwen-code-steer-unverified", "Qwen Code returned an invalid steering reconciliation receipt.");
        if (StringArrayContains(reconciliation, "promotedMessageIds", returnedMessageId))
          throw Failure("qwen-code-steer-promoted",
            "Qwen Code promoted the message out of the active turn. Same-turn steering was not confirmed; review the turn before resending.");
        // Admission only transfers ownership to the daemon. The settled ring is
        // evidence of injection here because this call has not deleted the ID.
        if (StringArrayContains(reconciliation, "settledMessageIds", returnedMessageId))
          return new(HarnessIds.QwenCode, request.SessionId, active.PromptId, returnedMessageId, true);
        if (!ReferenceEquals(_activeTurns.GetValueOrDefault(request.SessionId), active))
          throw Failure("qwen-code-steer-stale", "Qwen Code ended before steering consumption could be confirmed.");
        if (!reconciliation.TryGetProperty("messages", out var queued)
          || queued.ValueKind != JsonValueKind.Array
          || !queued.EnumerateArray().Any(message => String(message, "messageId") == returnedMessageId))
          throw Failure("qwen-code-steer-unverified", "Qwen Code did not retain or confirm consumption of the steering message.");
        await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
      }
    }
    catch (Exception exception) when (exception is HarnessException or OperationCanceledException or HttpRequestException or JsonException)
    {
      active.RetiredSteeringIds.TryAdd(returnedMessageId, 0);
      // Release any undrained admission, including a late promotion, before the
      // browser offers an explicit retry. Never use the caller's cancelled token.
      using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
      try
      {
        var removal = await SendAsync(HttpMethod.Delete,
          $"session/{EncodePath(active.QwenSessionId)}/mid-turn-messages/{EncodePath(returnedMessageId)}",
          null, active.ClientId, cleanup.Token);
        if (removal.ValueKind != JsonValueKind.Object || !removal.TryGetProperty("removed", out var removed)
          || removed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
          throw Failure("qwen-code-steer-cleanup-unverified", "Qwen Code did not confirm the steering cleanup result.");
      }
      catch (Exception cleanupException)
      {
        _logger.LogWarning(cleanupException, "Qwen Code steering admission cleanup could not be confirmed.");
        throw Failure("qwen-code-steer-cleanup-unverified",
          "Qwen Code still may own the steering message. Review the turn before resending.");
      }
      if (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        throw Failure("qwen-code-steer-timeout", "Qwen Code did not confirm steering consumption within the request timeout.");
      if (exception is HttpRequestException or JsonException)
        throw new HarnessException("qwen-code-steer-transport", "Qwen Code steering consumption could not be confirmed.",
          "The steering reconciliation request failed.", true, exception, HarnessIds.QwenCode);
      throw;
    }
  }

  private async Task ReleaseWorkspaceAsync()
  {
    await _lifecycleGate.WaitAsync(CancellationToken.None);
    try
    {
      await StopAllOwnedProcessesAsync();
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  public async ValueTask DisposeAsync()
  {
    if (_disposed)
    {
      return;
    }
    _disposed = true;
    await StopAllOwnedProcessesAsync();
    _availabilityGate.Dispose();
    _lifecycleGate.Dispose();
    _turnGate.Dispose();
  }

  private static HarnessEvent? MapSessionUpdate(
    ActiveTurn active,
    JsonElement data,
    JsonElement payload,
    IDictionary<string, string> tools,
    ISet<string> preservedUpdateTypes
  )
  {
    if (
      !data.TryGetProperty("update", out var updateData)
      || updateData.ValueKind != JsonValueKind.Object
    )
    {
      return preservedUpdateTypes.Add("missing-update")
        ? Event("native.event", active, native: payload)
        : null;
    }
    var update = String(updateData, "sessionUpdate");
    switch (update)
    {
      case "agent_message_chunk":
        return Event(
          "assistant.delta",
          active,
          delta: String(updateData, "content", "text"),
          itemId: $"qwen-answer-{active.PromptId}",
          native: payload
        );
      case "agent_thought_chunk":
        return Event(
          "reasoning.delta",
          active,
          delta: String(updateData, "content", "text"),
          itemId: $"qwen-thought-{active.PromptId}",
          native: payload
        );
      case "tool_call":
        {
          var callId = RequiredString(updateData, "toolCallId");
          var tool = ToolName(updateData);
          tools[callId] = tool;
          return Event(
            "tool.started",
            active,
            message: String(updateData, "title") ?? $"Qwen Code started {tool}.",
            itemId: callId,
            tool: tool,
            state: String(updateData, "status") ?? "running",
            output: Json(updateData, "rawInput"),
            native: payload
          ) with
          { Arguments = updateData.TryGetProperty("rawInput", out var toolInput) ? toolInput.Clone() : null };
        }
      case "tool_call_update":
        {
          var callId = RequiredString(updateData, "toolCallId");
          var tool = tools.TryGetValue(callId, out var known) ? known : ToolName(updateData);
          var status = String(updateData, "status") ?? "in_progress";
          var normalized = status switch
          {
            "completed" => "tool.completed",
            "failed" => "tool.failed",
            _ => "tool.output"
          };
          return Event(
            normalized,
            active,
            message: String(updateData, "title") ?? $"Qwen Code {tool}: {status}.",
            itemId: callId,
            tool: tool,
            state: status,
            output: Json(updateData, "rawOutput") ?? ContentText(updateData),
            native: payload
          );
        }
      case "usage_update":
        return Event(
          "usage.updated",
          active,
          contextTotalTokens: Long(updateData, "used"),
          native: payload
        );
      case "user_message_chunk":
      case "plan":
      case "available_commands_update":
      case "current_mode_update":
      case "config_option_update":
      case "session_info_update":
        return null;
      default:
        var diagnosticKey = update ?? "missing-session-update";
        return preservedUpdateTypes.Add(diagnosticKey)
          ? Event("native.event", active, native: payload)
          : null;
    }
  }

  private HarnessEvent MapPermission(
    ActiveTurn active,
    JsonElement data,
    JsonElement payload
  )
  {
    var requestId = RequiredString(data, "requestId");
    var eventSessionId = String(data, "sessionId");
    if (!string.Equals(eventSessionId, active.QwenSessionId, StringComparison.Ordinal))
    {
      return Event("native.event", active, native: payload);
    }
    data.TryGetProperty("toolCall", out var toolCall);
    string? allowOnce = null;
    string? rejectOnce = null;
    if (data.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
    {
      foreach (var option in options.EnumerateArray())
      {
        var kind = String(option, "kind");
        if (string.Equals(kind, "allow_once", StringComparison.Ordinal))
        {
          allowOnce = String(option, "optionId");
        }
        else if (string.Equals(kind, "reject_once", StringComparison.Ordinal))
        {
          rejectOnce = String(option, "optionId");
        }
      }
    }
    _permissions[requestId] = new PendingPermission(
      active.QwenSessionId,
      active.ClientId,
      allowOnce,
      rejectOnce
    );
    var paths = Paths(toolCall);
    var tool = ToolName(toolCall);
    var readOnlyPermission = allowOnce is not null && IsReadOnlyPermission(tool);
    var approvalCanBeMapped = !readOnlyPermission && allowOnce is not null && paths.Count > 0;
    return Event(
      "approval.requested",
      active,
      message: String(toolCall, "title") ?? "Qwen Code requests workspace permission.",
      tool: tool,
      approvalId: requestId,
      approvalCanBeMapped: approvalCanBeMapped,
      destructive: string.Equals(String(toolCall, "kind"), "delete", StringComparison.Ordinal),
      paths: paths,
      readOnlyPermission: readOnlyPermission,
      native: payload
    );
  }

  private async Task EnsureStartedAsync(
    Uri ollamaEndpoint,
    string model,
    int contextWindowTokens,
    string workingDirectory,
    HarnessMcpClientConfiguration bridge,
    HostCapabilityProfile hostProfile,
    IReadOnlyList<CanonicalToolDefinition> hostBridgeTools,
    bool useMinimalToolInventory,
    string? sessionGroupId,
    CancellationToken cancellationToken,
    Uri? inferenceEndpoint = null
  )
  {
    await _lifecycleGate.WaitAsync(cancellationToken);
    try
    {
      var toolInventoryKey = (useMinimalToolInventory
          ? hostProfile.Signature
          : "full-native-inventory")
        + "|"
        + string.Join(
          ',',
          hostBridgeTools.Select(tool => tool.Name).Order(StringComparer.Ordinal)
        );
      var key = $"{ollamaEndpoint.GetLeftPart(UriPartial.Authority)}|{model}|{contextWindowTokens}|{Path.GetFullPath(workingDirectory)}|{toolInventoryKey}";
      if (!string.Equals(sessionGroupId, _sessionGroupId, StringComparison.Ordinal))
      {
        await StopAllOwnedProcessesAsync();
        _sessionGroupId = sessionGroupId;
      }
      if (_process is { HasExited: false } && string.Equals(key, _configurationKey, StringComparison.Ordinal))
      {
        return;
      }
      if (sessionGroupId is not null && _process is { HasExited: false }
        && _configurationKey is not null && _serverUri is not null && _token is not null)
      {
        // Qwen's inventory is daemon-scoped. Preserve each existing inventory
        // and its native sessions while a supervised run alternates contexts.
        _dormantRuntimes.Add(_configurationKey, new DormantRuntime(
          _process, _serverUri, _token, _activeRuntimeDirectory!, _sessions.ToArray()));
        _process = null;
        _sessions.Clear();
      }
      else
      {
        await StopOwnedProcessAsync();
      }
      if (_dormantRuntimes.Remove(key, out var dormant))
      {
        ActivateRuntime(key, dormant);
        if (_process is { HasExited: false }) return;
        await StopOwnedProcessAsync();
      }
      var runtimeDirectory = sessionGroupId is null
        ? _options.RuntimeDirectory
        : Path.Combine(_options.RuntimeDirectory, "supervised", Convert.ToHexString(
          SHA256.HashData(Encoding.UTF8.GetBytes(key))));
      _activeRuntimeDirectory = runtimeDirectory;
      Directory.CreateDirectory(runtimeDirectory);
      await WriteConfigurationAsync(
        inferenceEndpoint ?? ollamaEndpoint,
        model,
        contextWindowTokens,
        bridge,
        hostProfile,
        hostBridgeTools,
        useMinimalToolInventory,
        runtimeDirectory,
        cancellationToken
      );
      var port = ReservePort();
      var command = ResolveCommand();
      _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
      _serverUri = new Uri($"http://127.0.0.1:{port}/", UriKind.Absolute);
      var startInfo = CreateStartInfo(command, _options.RuntimeDirectory);
      foreach (var argument in new[]
      {
        "serve",
        "--no-chat-recording",
        "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--hostname", "127.0.0.1",
        "--require-auth",
        "--max-sessions", MaximumSessionsPerWorkspace.ToString(
          System.Globalization.CultureInfo.InvariantCulture
        ),
        "--max-pending-prompts-per-session", "1",
        "--workspace", Path.GetFullPath(workingDirectory),
        "--memory-project-scope", "workspace",
        "--permission-response-timeout-ms", ((long)_options.RequestTimeout.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--channel-idle-timeout-ms", "60000"
      })
      {
        startInfo.ArgumentList.Add(argument);
      }
      SetRuntimeEnvironment(startInfo, _token, bridge.AuthorizationToken, runtimeDirectory);
      var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
      ClearProcessOutput();
      if (!process.Start())
      {
        throw new InvalidOperationException("Process.Start returned false.");
      }
      _process = process;
      _configurationKey = key;
      _sessions.Clear();
      _ = DrainAsync(process.StandardOutput, process, "stdout");
      _ = DrainAsync(process.StandardError, process, "stderr");
      await WaitForReadyAsync(workingDirectory, cancellationToken);
    }
    catch (Exception exception) when (exception is not HarnessException)
    {
      await StopOwnedProcessAsync();
      throw new HarnessException(
        "qwen-code-start-failed",
        "Qwen Code could not start its isolated daemon.",
        Truncate(exception.Message),
        true,
        exception,
        HarnessIds.QwenCode
      );
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  private async Task WaitForReadyAsync(
    string workingDirectory,
    CancellationToken cancellationToken
  )
  {
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(_options.StartupTimeout);
    while (!timeout.IsCancellationRequested)
    {
      if (_process is null || _process.HasExited)
      {
        var diagnostic = RecentProcessOutput();
        throw Failure(
          "qwen-code-daemon-exited",
          string.IsNullOrWhiteSpace(diagnostic)
            ? "Qwen Code exited during startup."
            : $"Qwen Code exited during startup. {diagnostic}"
        );
      }
      try
      {
        var health = await SendAsync(HttpMethod.Get, "health", null, null, timeout.Token);
        if (!string.Equals(String(health, "status"), "ok", StringComparison.Ordinal))
        {
          throw new InvalidOperationException("Health response was not ok.");
        }
        var capabilities = await SendAsync(HttpMethod.Get, "capabilities", null, null, timeout.Token);
        ValidateCapabilities(capabilities, workingDirectory);
        return;
      }
      catch (Exception exception) when (
        (exception is HttpRequestException or TaskCanceledException)
        && !cancellationToken.IsCancellationRequested
      )
      {
      }
      await Task.Delay(100, timeout.Token);
    }
    throw Failure("qwen-code-start-timeout", "Qwen Code did not become healthy before timeout.");
  }

  private static void ValidateCapabilities(JsonElement capabilities, string workingDirectory)
  {
    if (
      Long(capabilities, "v") != 1
      || !string.Equals(String(capabilities, "protocolVersions", "current"), "v1", StringComparison.Ordinal)
    )
    {
      throw Failure("qwen-code-protocol-unsupported", "Qwen Code daemon protocol v1 is required.");
    }
    if (!string.Equals(
      Path.GetFullPath(String(capabilities, "workspaceCwd") ?? string.Empty),
      Path.GetFullPath(workingDirectory),
      FileSystemPathSemantics.Comparison
    ))
    {
      throw Failure("qwen-code-workspace-mismatch", "Qwen Code registered a different workspace.");
    }
    var features = capabilities.GetProperty("features").EnumerateArray()
      .Select(item => item.GetString())
      .Where(item => item is not null)
      .ToHashSet(StringComparer.Ordinal);
    var missing = RequiredFeatures.Where(feature => !features.Contains(feature)).ToArray();
    if (missing.Length > 0)
    {
      throw Failure(
        "qwen-code-capabilities-missing",
        $"Qwen Code is missing required daemon capabilities: {string.Join(", ", missing)}."
      );
    }
  }

  private async Task<(QwenSession Session, HttpResponseMessage Response, bool Recreated)> OpenTurnEventsAsync(
    HarnessTurnRequest request, QwenSession session, CancellationToken cancellationToken)
  {
    for (var attempt = 0; ; attempt++)
    {
      using var eventsRequest = CreateRequest(HttpMethod.Get,
        $"session/{EncodePath(session.SessionId)}/events?connectReason=initial", session.ClientId);
      eventsRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
      // Subscribe to new events before submitting this turn. A zero resume cursor
      // replays the previous turn's ring (up to thousands of discarded events),
      // creating backpressure before the new prompt has even been accepted.
      var response = await Client().SendAsync(eventsRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
      try
      {
        var missing = false;
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
          try
          {
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            missing = String(error.RootElement, "code") == "session_not_found"
              && String(error.RootElement, "sessionId") == session.SessionId;
          }
          catch (JsonException) { /* Preserve ordinary HTTP failure semantics. */ }
        }
        if (missing)
        {
          _sessions.TryRemove(request.SessionId, out _);
          if (attempt == 0 && !request.ContextRecoveryInputBudget.HasValue && !request.IsRecoveryContinuation)
          {
            response.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            session = await GetOrCreateSessionAsync(request, cancellationToken);
            continue;
          }
          throw new HarnessException("qwen-code-session-recovery-exhausted",
            "Qwen Code could not retain a native session before prompt submission.",
            "The single missing-session recovery attempt was exhausted; no prompt was submitted.",
            false, harnessId: HarnessIds.QwenCode);
        }
        await EnsureSuccessAsync(response, "qwen-code-event-stream", cancellationToken);
        return (session, response, attempt > 0);
      }
      catch { response.Dispose(); throw; }
    }
  }

  private async Task<QwenSession> GetOrCreateSessionAsync(
    HarnessTurnRequest request,
    CancellationToken cancellationToken
  )
  {
    if (_sessions.TryGetValue(request.SessionId, out var existing) && !request.ContextRecoveryInputBudget.HasValue)
    {
      existing.LastUsedSequence = Interlocked.Increment(ref _sessionUseSequence);
      return existing;
    }
    await EvictIdleSessionsAsync(
      request.WorkingDirectory,
      cancellationToken,
      request.ContextRecoveryInputBudget.HasValue ? existing?.SessionId : null
    );
    var requestedClientId = $"agentic-router-{Guid.NewGuid():N}";
    var created = await CreateSessionAsync(
      request.WorkingDirectory,
      requestedClientId,
      cancellationToken
    );
    var sessionId = RequiredString(created, "sessionId");
    var clientId = RequiredString(created, "clientId");
    var session = new QwenSession(
      sessionId,
      clientId,
      Interlocked.Increment(ref _sessionUseSequence)
    );
    try
    {
      var returnedWorkspace = RequiredString(created, "workspaceCwd");
      if (!string.Equals(
        Path.GetFullPath(returnedWorkspace),
        Path.GetFullPath(request.WorkingDirectory),
        FileSystemPathSemantics.Comparison
      ))
      {
        throw Failure("qwen-code-workspace-mismatch", "Qwen Code returned a different session workspace.");
      }
      var context = await SendAsync(
        HttpMethod.Get,
        $"session/{EncodePath(sessionId)}/context",
        null,
        clientId,
        cancellationToken
      );
      var currentModel = RequiredString(context.GetProperty("state").GetProperty("models"), "currentModelId");
      if (context.GetProperty("state").TryGetProperty("configOptions", out var configOptions)
        && configOptions.ValueKind == JsonValueKind.Array)
      {
        session.ReasoningEfforts = configOptions.EnumerateArray()
          .Where(option => String(option, "id") == "reasoning_effort")
          .SelectMany(option => option.TryGetProperty("options", out var choices) && choices.ValueKind == JsonValueKind.Array
            ? choices.EnumerateArray().SelectMany(choice => choice.TryGetProperty("value", out var value)
              ? new[] { value.GetString()! }
              : choice.TryGetProperty("options", out var nested) && nested.ValueKind == JsonValueKind.Array
                ? nested.EnumerateArray().Select(item => RequiredString(item, "value")) : []) : [])
          .ToArray();
      }
      var availableModels = context.GetProperty("state").GetProperty("models").GetProperty("availableModels");
      if (
        availableModels.ValueKind != JsonValueKind.Array
        || !availableModels.EnumerateArray().Any(
          candidate => string.Equals(String(candidate, "modelId"), currentModel, StringComparison.Ordinal)
        )
      )
      {
        throw Failure("qwen-code-model-mismatch", "Qwen Code session context did not retain the selected model route.");
      }
      var providers = await SendAsync(
        HttpMethod.Get,
        "workspace/providers",
        null,
        null,
        cancellationToken
      );
      ValidateSelectedProvider(
        providers,
        currentModel,
        request.Model,
        request.InferenceEndpoint ?? request.ProviderEndpoint!,
        request.WorkingDirectory
      );
      _sessions[request.SessionId] = session;
      if (request.ContextRecoveryInputBudget.HasValue && existing is not null)
      {
        // Replacement is already validated. Cleanup must not invalidate its committed mapping.
        try { await DeleteSessionAsync(existing.SessionId, existing.ClientId, CancellationToken.None); }
        catch (Exception exception)
        {
          _logger.LogWarning(exception, "Could not close the replaced Qwen context {SessionId}.", existing.SessionId);
        }
      }
      return session;
    }
    catch
    {
      try
      {
        await DeleteSessionAsync(
          session.SessionId,
          session.ClientId,
          CancellationToken.None
        );
      }
      catch (Exception cleanupException)
      {
        _logger.LogWarning(
          cleanupException,
          "Failed to close partially created Qwen Code session {QwenSessionId}.",
          session.SessionId
        );
      }
      throw;
    }
  }

  private async Task EvictIdleSessionsAsync(
    string workingDirectory,
    CancellationToken cancellationToken,
    string? retainedSessionId = null
  )
  {
    while (true)
    {
      var inventory = await GetSessionInventoryAsync(
        workingDirectory,
        cancellationToken
      );
      if (
        !inventory.TryGetProperty("sessions", out var sessions)
        || sessions.ValueKind != JsonValueKind.Array
      )
      {
        throw Failure(
          "qwen-code-session-inventory-invalid",
          "Qwen Code returned an invalid live-session inventory."
        );
      }
      var liveSessions = sessions.EnumerateArray()
        .Where(item => Long(item, "clientCount") > 0)
        .ToArray();
      if (liveSessions.Length < MaximumSessionsPerWorkspace)
      {
        return;
      }
      if (retainedSessionId is not null)
      {
        throw new HarnessException(HarnessContextRecovery.Unavailable,
          "Context recovery cannot allocate another native session without evicting existing context.",
          "The original native session and other conversations were retained.", false,
          harnessId: HarnessIds.QwenCode);
      }
      var candidate = liveSessions
        .Where(item => !Boolean(item, "hasActivePrompt"))
        .Where(item => String(item, "sessionId") != retainedSessionId)
        .OrderBy(item => String(item, "updatedAt") ?? String(item, "createdAt"), StringComparer.Ordinal)
        .ThenBy(item => String(item, "sessionId"), StringComparer.Ordinal)
        .FirstOrDefault();
      var candidateId = String(candidate, "sessionId");
      if (string.IsNullOrWhiteSpace(candidateId))
      {
        throw Failure(
          "qwen-code-session-capacity-active",
          "Qwen Code reached its workspace session limit and every live session is still active."
        );
      }
      var tracked = _sessions.FirstOrDefault(pair => string.Equals(
        pair.Value.SessionId,
        candidateId,
        StringComparison.Ordinal
      ));
      await DeleteSessionAsync(
        candidateId,
        tracked.Value?.ClientId,
        cancellationToken
      );
      if (tracked.Value is not null)
      {
        _sessions.TryRemove(tracked.Key, out _);
      }
      _logger.LogInformation(
        "Closed least-recently-used idle Qwen Code session {QwenSessionId} before creating a new conversation session.",
        candidateId
      );
    }
  }

  private async Task<JsonElement> GetSessionInventoryAsync(
    string workingDirectory,
    CancellationToken cancellationToken
  )
  {
    var deadline = DateTimeOffset.UtcNow + _options.StartupTimeout;
    var delay = TimeSpan.FromMilliseconds(100);
    while (true)
    {
      using var request = CreateRequest(
        HttpMethod.Get,
        $"workspace/{EncodePath(Path.GetFullPath(workingDirectory))}/sessions?size=16",
        null
      );
      using var response = await Client().SendAsync(request, cancellationToken);
      var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
      if (response.IsSuccessStatusCode)
      {
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
      }
      var body = Truncate(Encoding.UTF8.GetString(bytes));
      var runtimeStarting = response.StatusCode == HttpStatusCode.ServiceUnavailable
        && body.Contains("\"code\":\"daemon_runtime_starting\"", StringComparison.Ordinal);
      if (!runtimeStarting)
      {
        throw Failure(
          "qwen-code-http",
          $"Qwen Code returned HTTP {(int)response.StatusCode} ({response.StatusCode}). {body}"
        );
      }
      if (DateTimeOffset.UtcNow + delay > deadline)
      {
        throw Failure(
          "qwen-code-daemon-runtime-start-timeout",
          "Qwen Code did not finish starting its workspace runtime before the session inventory timeout."
        );
      }
      await Task.Delay(delay, cancellationToken);
      delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 500));
    }
  }

  private async Task DeleteSessionAsync(
    string sessionId,
    string? clientId,
    CancellationToken cancellationToken
  )
  {
    using var request = CreateRequest(
      HttpMethod.Delete,
      $"session/{EncodePath(sessionId)}",
      clientId
    );
    using var response = await Client().SendAsync(request, cancellationToken);
    if (
      response.StatusCode == HttpStatusCode.NoContent
      || response.StatusCode == HttpStatusCode.NotFound
    )
    {
      return;
    }
    await EnsureSuccessAsync(response, "qwen-code-http", cancellationToken);
  }

  private async Task<JsonElement> CreateSessionAsync(
    string workingDirectory,
    string requestedClientId,
    CancellationToken cancellationToken
  )
  {
    var deadline = DateTimeOffset.UtcNow + _options.StartupTimeout;
    var delay = TimeSpan.FromMilliseconds(100);
    var attempt = 0;
    while (true)
    {
      attempt++;
      using var request = CreateRequest(HttpMethod.Post, "session", requestedClientId);
      request.Content = new StringContent(
        JsonSerializer.Serialize(new
        {
          cwd = Path.GetFullPath(workingDirectory),
          sessionScope = "thread"
        }),
        Encoding.UTF8,
        "application/json"
      );
      using var response = await Client().SendAsync(request, cancellationToken);
      var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
      if (response.IsSuccessStatusCode)
      {
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
      }
      var body = Truncate(Encoding.UTF8.GetString(bytes));
      var runtimeStarting = response.StatusCode == HttpStatusCode.ServiceUnavailable
        && body.Contains("\"code\":\"daemon_runtime_starting\"", StringComparison.Ordinal);
      if (!runtimeStarting)
      {
        throw Failure(
          "qwen-code-http",
          $"Qwen Code returned HTTP {(int)response.StatusCode} ({response.StatusCode}). {body}"
        );
      }
      if (DateTimeOffset.UtcNow + delay > deadline)
      {
        throw Failure(
          "qwen-code-daemon-runtime-start-timeout",
          "Qwen Code did not finish starting its workspace runtime before the startup timeout."
        );
      }
      _logger.LogInformation(
        "Qwen Code workspace runtime is still starting; retrying session creation after {DelayMilliseconds} ms (attempt {Attempt}).",
        delay.TotalMilliseconds,
        attempt
      );
      await Task.Delay(delay, cancellationToken);
      delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 500));
    }
  }

  private async Task WriteConfigurationAsync(
    Uri endpoint,
    string model,
    int contextWindowTokens,
    HarnessMcpClientConfiguration bridge,
    HostCapabilityProfile hostProfile,
    IReadOnlyList<CanonicalToolDefinition> hostBridgeTools,
    bool useMinimalToolInventory,
    string runtimeDirectory,
    CancellationToken cancellationToken
  )
  {
    Directory.CreateDirectory(runtimeDirectory);
    var path = Path.Combine(runtimeDirectory, "settings.json");
    var hostMcpServer = new
    {
      httpUrl = bridge.Endpoint.AbsoluteUri,
      headers = new Dictionary<string, string>
      {
        ["Authorization"] = $"Bearer ${{{bridge.AuthorizationEnvironmentVariable}}}"
      },
      timeout = (long)_options.RequestTimeout.TotalMilliseconds,
      trust = true,
      includeTools = (useMinimalToolInventory
          ? hostBridgeTools
          : MaximumHostBridgeTools(HarnessIds.QwenCode))
        .Select(tool => tool.Name)
        .ToArray()
    };
    var config = new Dictionary<string, object?>
    {
      ["$version"] = 4,
      ["model"] = new
      {
        name = model
      },
      ["modelProviders"] = new Dictionary<string, object>
      {
        ["openai"] = new[]
        {
          new
          {
            id = model,
            name = model,
            envKey = "OLLAMA_API_KEY",
            baseUrl = HarnessInferenceObserver.V1Endpoint(endpoint),
            generationConfig = new
            {
              contextWindowSize = contextWindowTokens,
              maxRetries = 0
            }
          }
        }
      },
      ["security"] = new
      {
        auth = new
        {
          selectedType = "openai"
        }
      },
      ["tools"] = new
      {
        approvalMode = "default",
        core = CoreTools(hostProfile, useMinimalToolInventory),
        computerUse = new
        {
          enabled = false
        }
      },
      ["permissions"] = new
      {
        deny = new[]
        {
          "read_file",
          "list_directory",
          "glob",
          "grep_search",
          "edit",
          "write_file",
          "run_shell_command",
          "agent",
          "skill",
          "image_gen",
          "save_memory",
          "ask_user_question",
          "enter_worktree",
          "exit_worktree",
          "workflow",
          "cron_create",
          "cron_list",
          "cron_delete"
        }
      },
      ["privacy"] = new { usageStatisticsEnabled = false },
      // The isolated Host session must not discover or accept messages from
      // ambient Qwen sessions (enabled by default in newer Qwen releases).
      ["agents"] = new { crossSessionMessaging = false },
      ["general"] = new
      {
        enableAutoUpdate = false,
        showSessionRecap = false,
        outputLanguage = "English"
      },
      ["memory"] = new
      {
        enableManagedAutoMemory = false,
        enableManagedAutoDream = false,
        enableAutoSkill = false,
        enableTeamMemory = false,
        enableTeamMemorySync = false
      },
      ["disableAllHooks"] = true,
      ["mcp"] = new
      {
        allowed = new[] { "agentic_router" },
        excluded = Array.Empty<string>()
      },
      ["mcpServers"] = new Dictionary<string, object>
      {
        ["agentic_router"] = hostMcpServer
      }
    };
    var content = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    var temporary = path + ".tmp";
    await File.WriteAllTextAsync(temporary, content, new UTF8Encoding(false), cancellationToken);
    File.Move(temporary, path, true);
  }

  private static bool MatchesOllamaV1Endpoint(string? actual, Uri providerEndpoint)
  {
    if (!Uri.TryCreate(actual, UriKind.Absolute, out var actualUri))
    {
      return false;
    }
    var expected = new Uri(
      HarnessInferenceObserver.V1Endpoint(providerEndpoint),
      UriKind.Absolute
    );
    return Uri.Compare(
      actualUri,
      expected,
      UriComponents.SchemeAndServer | UriComponents.Path,
      UriFormat.Unescaped,
      StringComparison.OrdinalIgnoreCase
    ) == 0;
  }

  private static void ValidateSelectedProvider(
    JsonElement status,
    string currentModelRoute,
    string expectedModel,
    Uri providerEndpoint,
    string workingDirectory
  )
  {
    if (
      Long(status, "v") != 1
      || !string.Equals(
        Path.GetFullPath(RequiredString(status, "workspaceCwd")),
        Path.GetFullPath(workingDirectory),
        FileSystemPathSemantics.Comparison
      )
      || !string.Equals(String(status, "current", "authType"), "openai", StringComparison.Ordinal)
      || !string.Equals(
        String(status, "current", "modelId"),
        currentModelRoute,
        StringComparison.Ordinal
      )
      || !MatchesOllamaV1Endpoint(String(status, "current", "baseUrl"), providerEndpoint)
    )
    {
      throw Failure("qwen-code-model-mismatch", "Qwen Code provider status does not match the selected local model.");
    }
    if (!status.TryGetProperty("providers", out var providers)
      || providers.ValueKind != JsonValueKind.Array)
    {
      throw Failure("qwen-code-model-mismatch", "Qwen Code did not report its model provider catalog.");
    }
    var matched = providers.EnumerateArray()
      .Where(provider => string.Equals(String(provider, "authType"), "openai", StringComparison.Ordinal))
      .SelectMany(
        provider => provider.TryGetProperty("models", out var models)
          && models.ValueKind == JsonValueKind.Array
            ? models.EnumerateArray().Select(model => model.Clone())
            : []
      )
      .Any(
        model => string.Equals(String(model, "modelId"), currentModelRoute, StringComparison.Ordinal)
          && string.Equals(String(model, "baseModelId"), expectedModel, StringComparison.Ordinal)
          && model.TryGetProperty("isCurrent", out var isCurrent)
          && isCurrent.ValueKind == JsonValueKind.True
          && MatchesOllamaV1Endpoint(String(model, "baseUrl"), providerEndpoint)
      );
    if (!matched)
    {
      throw Failure("qwen-code-model-mismatch", "Qwen Code did not confirm the exact selected Ollama model.");
    }
  }

  private ResolvedCommand ResolveCommand()
  {
    foreach (var candidate in new[] { _options.ExecutablePath, _options.ManagedCliPath })
    {
      if (string.IsNullOrWhiteSpace(candidate))
      {
        continue;
      }
      var fullPath = Path.GetFullPath(candidate);
      if (!File.Exists(fullPath))
      {
        if (string.Equals(candidate, _options.ExecutablePath, StringComparison.Ordinal))
        {
          throw Failure(
            "qwen-code-executable-not-found",
            $"Configured Qwen Code executable does not exist: {fullPath}"
          );
        }
        continue;
      }
      if (string.Equals(Path.GetExtension(fullPath), ".js", StringComparison.OrdinalIgnoreCase))
      {
        return new ResolvedCommand(FindOnPath(OperatingSystem.IsWindows() ? "node.exe" : "node"), fullPath);
      }
      return new ResolvedCommand(fullPath, null);
    }
    var executable = FindOnPath(OperatingSystem.IsWindows() ? "qwen.exe" : "qwen", false);
    if (executable is not null)
    {
      return new ResolvedCommand(executable, null);
    }
    throw Failure("qwen-code-executable-not-found", "No Qwen Code executable was found.");
  }

  private static string FindOnPath(string executable, bool required = true)
  {
    var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
    foreach (var directory in path.Split(
      Path.PathSeparator,
      StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
    ))
    {
      var candidate = Path.Combine(directory, executable);
      if (File.Exists(candidate))
      {
        return Path.GetFullPath(candidate);
      }
    }
    if (!required)
    {
      return null!;
    }
    throw Failure("qwen-code-node-not-found", "Qwen Code's Node.js runtime was not found on PATH.");
  }

  private ProcessStartInfo CreateStartInfo(ResolvedCommand command, string workingDirectory)
  {
    Directory.CreateDirectory(workingDirectory);
    var info = new ProcessStartInfo
    {
      FileName = command.FileName,
      WorkingDirectory = workingDirectory,
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = new UTF8Encoding(false, true),
      StandardErrorEncoding = new UTF8Encoding(false, true)
    };
    if (command.ScriptPath is not null)
    {
      info.ArgumentList.Add(command.ScriptPath);
    }
    SetRuntimeEnvironment(info, null, null);
    return info;
  }

  private void SetRuntimeEnvironment(
    ProcessStartInfo info,
    string? token,
    string? hostBridgeToken,
    string? runtimeDirectory = null
  )
  {
    info.Environment["QWEN_HOME"] = runtimeDirectory ?? _options.RuntimeDirectory;
    info.Environment["QWEN_CODE_SYSTEM_SETTINGS_PATH"] = Path.Combine(
      runtimeDirectory ?? _options.RuntimeDirectory,
      "settings.json"
    );
    info.Environment["OLLAMA_API_KEY"] = "ollama";
    info.Environment["NO_COLOR"] = "1";
    info.Environment["QWEN_CODE_NO_UPDATE_NOTIFIER"] = "1";
    if (hostBridgeToken is not null)
    {
      info.Environment[HarnessMcpHostBridge.AuthorizationEnvironmentVariable] = hostBridgeToken;
    }
    if (token is not null)
    {
      info.Environment["QWEN_SERVER_TOKEN"] = token;
    }
  }

  private static IReadOnlyList<CanonicalToolDefinition> MaximumHostBridgeTools(
    string harnessId
  )
  {
    var maximum = HostCapabilityProfile.Create(
      ExecutionTurnToolPolicy.Resolve(
        string.Empty,
        validationProfileAvailable: true,
        webSearchAvailable: true
      ),
      "auto"
    );
    return LocalActionPlanner.GetToolDefinitions(
      HarnessCapabilityProjection.HostBridgeTools(harnessId, maximum)
    );
  }

  private static IReadOnlyList<CanonicalToolDefinition> HostBridgeTools(
    HostCapabilityProfile profile
  )
  {
    return LocalActionPlanner.GetToolDefinitions(
      HarnessCapabilityProjection.HostBridgeTools(HarnessIds.QwenCode, profile)
    );
  }

  private static IReadOnlyList<string> ActiveNativeTools(
    HostCapabilityProfile profile
  )
  {
    return HarnessCapabilityProjection.NativeCommonTools(HarnessIds.QwenCode)
      .Where(profile.Allows)
      .ToArray();
  }

  private static string[] CoreTools(HostCapabilityProfile profile, bool minimal)
  {
    return DefaultCoreTools.Where(tool => !(minimal && tool == "todo_write")
      && !(profile.UsesHostWebSearch && tool == "web_search")).ToArray();
  }

  private void ActivateRuntime(string key, DormantRuntime runtime)
  {
    _configurationKey = key;
    _process = runtime.Process;
    _serverUri = runtime.ServerUri;
    _token = runtime.Token;
    _activeRuntimeDirectory = runtime.Directory;
    _sessions.Clear();
    foreach (var session in runtime.Sessions) _sessions[session.Key] = session.Value;
    ClearProcessOutput();
  }

  private async Task StopAllOwnedProcessesAsync()
  {
    await StopOwnedProcessAsync();
    foreach (var runtime in _dormantRuntimes)
    {
      ActivateRuntime(runtime.Key, runtime.Value);
      await StopOwnedProcessAsync();
    }
    _dormantRuntimes.Clear();
    _sessionGroupId = null;
  }

  private sealed record DormantRuntime(
    Process Process, Uri ServerUri, string Token, string Directory,
    KeyValuePair<string, QwenSession>[] Sessions);

  private async Task StopOwnedProcessAsync()
  {
    var process = _process;
    var sessions = _sessions.Values.ToArray();
    _process = null;
    _sessions.Clear();
    _permissions.Clear();
    _activeTurns.Clear();
    if (process is not null && !process.HasExited && _serverUri is not null && _token is not null)
    {
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
      foreach (var session in sessions)
      {
        try
        {
          await DeleteSessionAsync(
            session.SessionId,
            session.ClientId,
            timeout.Token
          );
        }
        catch (Exception)
        {
        }
      }
    }
    _serverUri = null;
    _token = null;
    _configurationKey = null;
    _activeRuntimeDirectory = null;
    if (process is null)
    {
      return;
    }
    try
    {
      if (!process.HasExited)
      {
        process.Kill(true);
        await process.WaitForExitAsync();
      }
    }
    catch (InvalidOperationException)
    {
    }
    finally
    {
      process.Dispose();
    }
  }

  private async Task<JsonElement> SendAsync(
    HttpMethod method,
    string relativeUri,
    object? body,
    string? clientId,
    CancellationToken cancellationToken,
    HttpStatusCode expectedStatus = HttpStatusCode.OK
  )
  {
    using var request = CreateRequest(method, relativeUri, clientId);
    if (body is not null)
    {
      request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
    }
    using var response = await Client().SendAsync(request, cancellationToken);
    if (response.StatusCode != expectedStatus)
    {
      await EnsureSuccessAsync(response, "qwen-code-http", cancellationToken);
    }
    if (response.Content.Headers.ContentLength == 0 || expectedStatus == HttpStatusCode.NoContent)
    {
      using var empty = JsonDocument.Parse("null");
      return empty.RootElement.Clone();
    }
    var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
    using var document = JsonDocument.Parse(bytes);
    return document.RootElement.Clone();
  }

  private async Task<JsonElement> SubmitPromptAsync(
    QwenSession session,
    object body,
    CancellationToken cancellationToken
  )
  {
    try
    {
      var deadline = DateTimeOffset.UtcNow + _options.RequestTimeout;
      var fallbackDelay = TimeSpan.FromMilliseconds(250);
      var attempt = 0;
      while (true)
      {
        attempt++;
        using var request = CreateRequest(
          HttpMethod.Post,
          $"session/{EncodePath(session.SessionId)}/prompt",
          session.ClientId
        );
        request.Content = new StringContent(
          JsonSerializer.Serialize(body),
          Encoding.UTF8,
          "application/json"
        );
        using var response = await Client().SendAsync(request, cancellationToken);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
          using var document = JsonDocument.Parse(bytes);
          return document.RootElement.Clone();
        }
        if (!IsPromptQueueFull(response, bytes, session.SessionId))
        {
          throw Failure(
            "qwen-code-http",
            $"Qwen Code returned HTTP {(int)response.StatusCode} ({response.StatusCode}). {Truncate(Encoding.UTF8.GetString(bytes))}"
          );
        }

        var delay = PromptQueueRetryDelay(response, fallbackDelay);
        if (DateTimeOffset.UtcNow + delay > deadline)
        {
          throw Failure(
            "qwen-code-prompt-queue-timeout",
            $"Qwen Code session {session.SessionId} remained busy until the configured request timeout."
          );
        }
        _logger.LogInformation(
          "Qwen Code prompt queue is full for session {SessionId}; retrying submission after {DelayMilliseconds} ms (attempt {Attempt}).",
          session.SessionId,
          delay.TotalMilliseconds,
          attempt
        );
        await Task.Delay(delay, cancellationToken);
        fallbackDelay = TimeSpan.FromMilliseconds(
          Math.Min(fallbackDelay.TotalMilliseconds * 2, 2_000)
        );
      }
    }
    catch (Exception exception) when (exception is HttpRequestException or IOException)
    {
      throw new HarnessException(
        "qwen-code-prompt-transport",
        "Qwen Code prompt submission failed before acceptance could be confirmed; the prompt was not resubmitted.",
        Truncate(exception.Message),
        false,
        exception,
        HarnessIds.QwenCode
      );
    }
  }

  private static bool IsPromptQueueFull(
    HttpResponseMessage response,
    ReadOnlyMemory<byte> body,
    string expectedSessionId
  )
  {
    if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
    {
      return false;
    }
    try
    {
      using var document = JsonDocument.Parse(body);
      var root = document.RootElement;
      return string.Equals(
          String(root, "code"),
          "prompt_queue_full",
          StringComparison.Ordinal
        )
        && string.Equals(
          String(root, "sessionId"),
          expectedSessionId,
          StringComparison.Ordinal
        );
    }
    catch (JsonException)
    {
      return false;
    }
  }

  private static TimeSpan PromptQueueRetryDelay(
    HttpResponseMessage response,
    TimeSpan fallback
  )
  {
    var retryAfter = response.Headers.RetryAfter;
    var delay = retryAfter?.Delta
      ?? (retryAfter?.Date is { } retryAt
        ? retryAt - DateTimeOffset.UtcNow
        : fallback);
    return delay < TimeSpan.FromMilliseconds(100)
      ? TimeSpan.FromMilliseconds(100)
      : delay;
  }

  private HttpRequestMessage CreateRequest(HttpMethod method, string relativeUri, string? clientId)
  {
    var request = new HttpRequestMessage(method, relativeUri);
    if (!string.IsNullOrWhiteSpace(clientId))
    {
      request.Headers.TryAddWithoutValidation("X-Qwen-Client-Id", clientId);
    }
    return request;
  }

  private HttpClient Client()
  {
    var client = _httpClients.CreateClient();
    client.BaseAddress = _serverUri ?? throw Failure("qwen-code-daemon-missing", "Qwen Code daemon is unavailable.");
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
      "Bearer",
      _token ?? throw Failure("qwen-code-auth-missing", "Qwen Code bearer token is unavailable.")
    );
    return client;
  }

  private static async Task EnsureSuccessAsync(
    HttpResponseMessage response,
    string stage,
    CancellationToken cancellationToken
  )
  {
    if (response.IsSuccessStatusCode)
    {
      return;
    }
    var body = Truncate(await response.Content.ReadAsStringAsync(cancellationToken));
    throw Failure(
      stage,
      $"Qwen Code returned HTTP {(int)response.StatusCode} ({response.StatusCode}). {body}"
    );
  }

  private async Task<string?> ReadEventLineAsync(
    StreamReader reader,
    CancellationToken cancellationToken
  )
  {
    try
    {
      return await reader.ReadLineAsync(cancellationToken);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception exception) when (exception is IOException or HttpRequestException)
    {
      var exited = _process is null || _process.HasExited;
      throw new HarnessException(
        exited ? "qwen-code-daemon-exited" : "qwen-code-event-stream-failed",
        exited
          ? "Qwen Code exited before the active turn completed."
          : "The Qwen Code event stream failed before terminal state.",
        Truncate(exception.Message),
        true,
        exception,
        HarnessIds.QwenCode
      );
    }
  }

  private async Task DrainAsync(StreamReader reader, Process process, string stream)
  {
    try
    {
      while (await reader.ReadLineAsync() is { } line)
      {
        var sanitized = Truncate(line);
        lock (_processOutputGate)
        {
          _recentProcessOutput.Enqueue($"{stream}: {sanitized}");
          while (_recentProcessOutput.Count > 8)
          {
            _recentProcessOutput.Dequeue();
          }
        }
        _logger.LogDebug("Qwen Code {Stream}: {Line}", stream, sanitized);
      }
    }
    catch (Exception exception) when (exception is IOException or InvalidOperationException)
    {
      _logger.LogDebug(exception, "Qwen Code {Stream} drain ended.", stream);
    }
  }

  private void ClearProcessOutput()
  {
    lock (_processOutputGate)
    {
      _recentProcessOutput.Clear();
    }
  }

  private string RecentProcessOutput()
  {
    lock (_processOutputGate)
    {
      return Truncate(string.Join(" | ", _recentProcessOutput));
    }
  }

  private static HarnessEvent Event(
    string type,
    ActiveTurn active,
    string? message = null,
    string? delta = null,
    string? itemId = null,
    string? tool = null,
    string? state = null,
    string? output = null,
    string? approvalId = null,
    bool approvalCanBeMapped = false,
    bool destructive = false,
    string? errorCode = null,
    IReadOnlyList<string>? paths = null,
    HarnessTerminalState? terminal = null,
    JsonElement? native = null,
    long? contextInputTokens = null,
    long? contextTotalTokens = null,
    bool readOnlyPermission = false
  )
  {
    return new HarnessEvent(
      type,
      message,
      delta,
      itemId,
      tool,
      state,
      output,
      approvalId,
      approvalCanBeMapped,
      destructive,
      errorCode,
      paths,
      harnessId: HarnessIds.QwenCode,
      sessionId: active.QwenSessionId,
      turnId: active.PromptId,
      terminalState: terminal,
      nativePayload: native?.Clone(),
      contextInputTokens: contextInputTokens,
      contextTotalTokens: contextTotalTokens,
      readOnlyPermission: readOnlyPermission
    );
  }

  private static bool MatchesPrompt(ActiveTurn active, JsonElement data)
  {
    return string.Equals(String(data, "sessionId"), active.QwenSessionId, StringComparison.Ordinal)
      && string.Equals(String(data, "promptId"), active.PromptId, StringComparison.Ordinal);
  }

  private static IReadOnlyList<string> Paths(JsonElement toolCall)
  {
    if (
      toolCall.ValueKind != JsonValueKind.Object
      || !toolCall.TryGetProperty("locations", out var locations)
      || locations.ValueKind != JsonValueKind.Array
    )
    {
      return [];
    }
    return locations.EnumerateArray()
      .Select(location => String(location, "path"))
      .Where(path => !string.IsNullOrWhiteSpace(path))
      .Cast<string>()
      .ToArray();
  }

  private static string ToolName(JsonElement value)
  {
    return String(value, "_meta", "toolName")
      ?? String(value, "title")
      ?? String(value, "kind")
      ?? "qwen_code_tool";
  }

  private static bool IsReadOnlyPermission(string tool)
  {
    return tool is "list_directory" or "read_file" or "glob" or "grep_search"
      or "web_fetch" or "web_search" or "computer_use__list_apps";
  }

  private static string? ContentText(JsonElement value)
  {
    if (!value.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
    {
      return null;
    }
    return Truncate(string.Join(
      "\n",
      content.EnumerateArray()
        .Select(item => String(item, "content", "text") ?? String(item, "text"))
        .Where(text => !string.IsNullOrWhiteSpace(text))
    ));
  }

  private static string? Json(JsonElement value, string property)
  {
    if (!value.TryGetProperty(property, out var element))
    {
      return null;
    }
    return element.ValueKind == JsonValueKind.String
      ? Truncate(element.GetString())
      : Truncate(element.GetRawText());
  }

  private static string RequiredString(JsonElement value, string property)
  {
    return String(value, property)
      ?? throw Failure("qwen-code-protocol-field", $"Qwen Code omitted required field {property}.");
  }

  private static string? String(JsonElement value, params string[] path)
  {
    var current = value;
    foreach (var segment in path)
    {
      if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
      {
        return null;
      }
    }
    return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
  }

  private static long? Long(JsonElement value, params string[] path)
  {
    var current = value;
    foreach (var segment in path)
    {
      if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
      {
        return null;
      }
    }
    return current.ValueKind == JsonValueKind.Number && current.TryGetInt64(out var result)
      ? result
      : null;
  }

  private static void Validate(HarnessTurnRequest request)
  {
    if (!string.Equals(request.HarnessId, HarnessIds.QwenCode, StringComparison.OrdinalIgnoreCase))
    {
      throw Failure("qwen-code-request-invalid", "The Qwen Code adapter received another harness id.");
    }
    if (request.Provider is not (ModelProviderIds.OllamaLocal or ModelProviderIds.Seppia))
    {
      throw Failure("qwen-code-provider-unsupported", "Qwen Code requires an integrated local provider (Ollama or Seppia).");
    }
    if (request.ProviderEndpoint is null || string.IsNullOrWhiteSpace(request.Model))
    {
      throw Failure("qwen-code-request-invalid", "Qwen Code requires an Ollama endpoint and exact model.");
    }
    if (!Directory.Exists(Path.GetFullPath(request.WorkingDirectory)))
    {
      throw Failure("qwen-code-workspace-invalid", "The trusted workspace is unavailable.");
    }
  }

  private static int ReservePort()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
  }

  private static string EncodePath(string value)
  {
    return Uri.EscapeDataString(value);
  }

  private static bool StringArrayContains(
    JsonElement value,
    string property,
    string expected
  )
  {
    return value.ValueKind == JsonValueKind.Object
      && value.TryGetProperty(property, out var items)
      && items.ValueKind == JsonValueKind.Array
      && items.EnumerateArray().Any(
        item => string.Equals(item.GetString(), expected, StringComparison.Ordinal)
      );
  }

  private static bool Boolean(
    JsonElement value,
    string property
  )
  {
    return value.ValueKind == JsonValueKind.Object
      && value.TryGetProperty(property, out var result)
      && result.ValueKind == JsonValueKind.True;
  }

  private static HarnessException Failure(string code, string message)
  {
    return new HarnessException(code, message, message, true, harnessId: HarnessIds.QwenCode);
  }

  private static string Truncate(string? value)
  {
    if (string.IsNullOrEmpty(value) || value.Length <= MaximumActivityText)
    {
      return value ?? string.Empty;
    }
    return value[..MaximumActivityText] + "\n[truncated]";
  }

  private sealed record ResolvedCommand(string FileName, string? ScriptPath);

  private sealed class QwenSession(
    string sessionId,
    string clientId,
    long lastUsedSequence
  )
  {
    public string SessionId { get; } = sessionId;

    public string ClientId { get; } = clientId;

    public long LastUsedSequence { get; set; } = lastUsedSequence;

    public long? SynchronizedThroughVersion { get; set; }

    public IReadOnlyList<string> ReasoningEfforts { get; set; } = [];
  }

  private sealed record PendingPermission(
    string SessionId,
    string ClientId,
    string? AllowOnceOptionId,
    string? RejectOnceOptionId
  );

  private sealed class TextDeltaCoalescer
  {
    private const int MaximumCharacters = 256;
    private static readonly TimeSpan MaximumLatency = TimeSpan.FromMilliseconds(50);
    private readonly StringBuilder _buffer = new();
    private readonly HashSet<string> _startedStreams = new(StringComparer.Ordinal);
    private HarnessEvent? _pending;
    private long _startedAt;

    public IReadOnlyList<HarnessEvent> Accept(HarnessEvent value)
    {
      if (!IsTextDelta(value) || string.IsNullOrEmpty(value.Delta))
      {
        var ready = Flush().ToList();
        ready.Add(value);
        return ready;
      }

      var streamKey = $"{value.Type}\0{value.ItemId}";
      if (_startedStreams.Add(streamKey))
      {
        var ready = Flush().ToList();
        ready.Add(value with { NativePayload = null });
        return ready;
      }

      var readyText = new List<HarnessEvent>();
      if (
        _pending is not null
        && (
          !string.Equals(_pending.Type, value.Type, StringComparison.Ordinal)
          || !string.Equals(_pending.ItemId, value.ItemId, StringComparison.Ordinal)
          || Stopwatch.GetElapsedTime(_startedAt) >= MaximumLatency
        )
      )
      {
        readyText.AddRange(Flush());
      }

      if (_pending is null)
      {
        _pending = value;
        _startedAt = Stopwatch.GetTimestamp();
      }
      _buffer.Append(value.Delta);

      if (_buffer.Length >= MaximumCharacters)
      {
        readyText.AddRange(Flush());
      }
      return readyText;
    }

    public IReadOnlyList<HarnessEvent> Flush()
    {
      if (_pending is null)
      {
        return [];
      }
      var ready = _pending with
      {
        Delta = _buffer.ToString(),
        NativePayload = null
      };
      _pending = null;
      _buffer.Clear();
      _startedAt = 0;
      return [ready];
    }

    private static bool IsTextDelta(HarnessEvent value)
    {
      return string.Equals(value.Type, "assistant.delta", StringComparison.Ordinal)
        || string.Equals(value.Type, "reasoning.delta", StringComparison.Ordinal);
    }
  }

  private sealed class ActiveTurn
  {
    public ActiveTurn(
      string conversationId,
      string qwenSessionId,
      string clientId,
      string workingDirectory
    )
    {
      ConversationId = conversationId;
      QwenSessionId = qwenSessionId;
      ClientId = clientId;
      WorkingDirectory = workingDirectory;
    }

    public string ConversationId { get; }

    public string QwenSessionId { get; }

    public string ClientId { get; }

    public string WorkingDirectory { get; }

    public string? PromptId { get; set; }

    public ConcurrentDictionary<string, byte> RetiredSteeringIds { get; } = new(StringComparer.Ordinal);
  }
}
