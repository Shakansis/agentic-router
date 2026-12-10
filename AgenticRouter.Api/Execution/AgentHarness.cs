using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AgenticRouter.Api.Platform;
using AgenticRouter.Api.Providers;

namespace AgenticRouter.Api.Execution;

public sealed record CodexHarnessOptions(
  string? ExecutablePath,
  string? ManagedInstallRoot,
  string RuntimeDirectory,
  TimeSpan StartupTimeout,
  TimeSpan InterruptTimeout
);

public sealed class CodexHarnessAdapter : IAgentHarness, IAgentHarnessTransport, IAgentHarnessSteeringTransport, IAsyncDisposable
{
  private const int AutoCompactPercentage = 98;
  private const int MaximumActivityText = 8_192;
  private const string PermissionProfileId = ":read-only";
  private const string HostWebSearchAlias = "agentic_router_web_search";
  private const string HostUserInputAlias = "agentic_router_request_user_input";
  private static readonly TimeSpan AvailabilityCacheDuration = TimeSpan.FromMinutes(1);

  private static readonly HarnessDefinition AdapterDefinition = new(
    HarnessIds.Codex,
    "Codex",
    true,
    "OpenAI Codex App Server with Agentic Router Host-owned effects.",
    new HarnessCapabilities(
      SupportsStreaming: true,
      SupportsThinking: true,
      SupportsResume: true,
      SupportsCancel: true,
      SupportsApprovals: true,
      SupportsToolEvents: true,
      SupportsStructuredEdits: true,
      SupportsStaleProtection: false,
      SupportsSubagents: false,
      SupportsSandbox: true,
      SupportsSessionDiff: true,
      SupportsNativePermissions: true,
      SupportsSteering: true,
      SupportsNativeWebSearch: true,
      SupportsHostWebSearch: true,
      SupportsUserInput: true,
      SupportsImages: true
    ),
    [ModelProviderIds.OllamaLocal, ModelProviderIds.OpenAi, ModelProviderIds.Seppia]
  );

  private readonly CodexHarnessOptions _options;
  private readonly ILogger<CodexHarnessAdapter> _logger;
  private readonly SemaphoreSlim _availabilityGate = new(1, 1);
  private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
  private readonly SemaphoreSlim _writeGate = new(1, 1);
  private readonly SemaphoreSlim _turnGate = new(1, 1);
  private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
  private readonly ConcurrentDictionary<string, ActiveHarnessTurn> _activeByThread = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, HarnessSessionState> _threadsByConversation = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, byte> _attachedThreads = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, PendingServerApproval> _approvals = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, PendingDynamicToolCall> _toolCalls = new(StringComparer.Ordinal);
  private readonly Dictionary<string, CodexLocalModelMetadata> _knownModelMetadata = new(StringComparer.Ordinal);
  private Process? _process;
  private StreamWriter? _input;
  private CancellationTokenSource? _processLifetime;
  private Task? _readerTask;
  private Task? _errorTask;
  private long _nextRequestId;
  private string? _activeOllamaUrl;
  private string? _activeProvider;
  private HarnessAvailability? _cachedAvailability;
  private bool _disposed;

  public CodexHarnessAdapter(
    CodexHarnessOptions options,
    ILogger<CodexHarnessAdapter> logger
  )
  {
    _options = options;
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
    var cached = _cachedAvailability;
    if (
      cached is not null
      && DateTimeOffset.UtcNow - cached.CheckedAt < AvailabilityCacheDuration
    )
    {
      return cached;
    }

    await _availabilityGate.WaitAsync(cancellationToken);
    try
    {
      cached = _cachedAvailability;
      if (
        cached is not null
        && DateTimeOffset.UtcNow - cached.CheckedAt < AvailabilityCacheDuration
      )
      {
        return cached;
      }

      var executable = ResolveExecutable();
      Directory.CreateDirectory(_options.RuntimeDirectory);
      var startInfo = new ProcessStartInfo
      {
        FileName = executable,
        WorkingDirectory = _options.RuntimeDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = new UTF8Encoding(false, true),
        StandardErrorEncoding = new UTF8Encoding(false, true)
      };
      startInfo.ArgumentList.Add("--version");
      startInfo.Environment["CODEX_HOME"] = _options.RuntimeDirectory;

      using var process = new Process { StartInfo = startInfo };
      try
      {
        if (!process.Start())
        {
          throw new InvalidOperationException("Process.Start returned false.");
        }
      }
      catch (Exception exception)
      {
        throw CreateStartException(executable, exception);
      }

      var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
      var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
      using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      timeoutSource.CancelAfter(_options.StartupTimeout);
      try
      {
        await process.WaitForExitAsync(timeoutSource.Token);
      }
      catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
      {
        if (!process.HasExited)
        {
          process.Kill(true);
        }
        throw new HarnessException(
          "codex-version-timeout",
          "Codex version detection timed out.",
          $"'{executable} --version' exceeded {_options.StartupTimeout.TotalSeconds:0} seconds.",
          true
        );
      }

      var output = (await outputTask).Trim();
      var error = (await errorTask).Trim();
      if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
      {
        throw new HarnessException(
          "codex-version-failed",
          "Codex version detection failed.",
          $"Exit {process.ExitCode}: {Truncate(error)}",
          true
        );
      }

      _cachedAvailability = HarnessAvailability.Ready(
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0]
      );
    }
    catch (HarnessException exception)
    {
      _logger.LogInformation(
        "Codex harness unavailable during discovery: {Code}. {Diagnostic}",
        exception.Code,
        exception.TechnicalMessage
      );
      _cachedAvailability = HarnessAvailability.Missing(exception.Message);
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
    ValidateTurn(request);
    await _turnGate.WaitAsync(cancellationToken);
    ActiveHarnessTurn? active = null;

    try
    {
      if (!string.Equals(request.HarnessId, HarnessIds.Codex, StringComparison.OrdinalIgnoreCase))
      {
        throw new HarnessException(
          "codex-request-invalid",
          "The Codex adapter received a request for another harness.",
          $"Requested harness '{request.HarnessId}'.",
          false
        );
      }
      var providerEndpoint = request.ProviderEndpoint ?? throw new HarnessException(
        "codex-provider-endpoint-missing",
        "Codex requires the selected provider endpoint.",
        "ProviderEndpoint was null.",
        false
      );
      var contextConfiguration = ResolveContextConfiguration(request);
      await EnsureStartedAsync(
        request,
        contextConfiguration,
        providerEndpoint,
        cancellationToken
      );
      var hostBridgeTools = request.HostCapabilities is null
        ? []
        : HarnessCapabilityProjection.HostBridgeTools(
          HarnessIds.Codex,
          request.HostCapabilities
        );
      string[] capabilityNotes =
        [
          "Agentic Router common capabilities are additive to Codex built-ins. Use Codex native filesystem and sandboxed command tools when suitable, and use the offered Host tools for structured Host-owned operations.",
          request.HostCapabilities?.UsesHostWebSearch == true
            ? $"Use the Host tool {HostWebSearchAlias} for web searches."
            : "Codex native web_search is enabled for this route.",
          request.HostCapabilities is null
            ? "No Host capability profile was supplied."
            : $"Host approval policy: {request.HostCapabilities.ApprovalPolicy}. Host bridge tools: {string.Join(", ", hostBridgeTools.Select(CodexDynamicToolName))}."
        ];
      var recoveryPrompt = request.ContextRecoveryInputBudget.HasValue
        ? HarnessConversationPromptBuilder.Create(request, null, capabilityNotes) : null;
      var harnessSession = await GetOrStartThreadAsync(request, contextConfiguration, cancellationToken);
      var threadId = harnessSession.NativeSessionId;
      var turnPrompt = recoveryPrompt ?? HarnessConversationPromptBuilder.Create(
        request, harnessSession.SynchronizedThroughVersion, capabilityNotes);
      active = new ActiveHarnessTurn(
        request.SessionId,
        threadId,
        request.WorkingDirectory,
        hostBridgeTools
      );
      active.UsageState = harnessSession;
      active.OutputTokensAtStart = harnessSession.OutputTokens;
      harnessSession.OutputTokens = null;

      if (!_activeByThread.TryAdd(threadId, active))
      {
        throw new HarnessException(
          "codex-thread-busy",
          "The Codex thread is already running another turn.",
          $"Thread {threadId} already has an active turn.",
          true
        );
      }

      var turnParameters = new Dictionary<string, object?>
      {
        ["threadId"] = threadId,
        ["input"] = CreateTurnInput(turnPrompt.Text, request.Images),
        ["cwd"] = request.WorkingDirectory,
        ["approvalPolicy"] = "on-request",
        ["permissions"] = PermissionProfileId,
        ["runtimeWorkspaceRoots"] = new[] { request.WorkingDirectory },
        ["model"] = request.Model
      };
      if (request.ModelSupportsReasoning && request.RequestedEffort is not null)
      {
        turnParameters["effort"] = request.RequestedEffort;
      }

      var turnResult = await SendRequestAsync(
        "turn/start",
        turnParameters,
        _options.StartupTimeout,
        cancellationToken
      );
      active.TurnId = RequiredString(
        turnResult,
        "turn",
        "id"
      );
      // Accepted input is already in native history, even if the event stream fails.
      harnessSession.SynchronizedThroughVersion = turnPrompt.SynchronizedThroughVersion;

      yield return CreateEvent(
        active,
        new HarnessEvent(
          "turn.started",
          $"Codex turn {active.TurnId} started."
        ),
        turnResult
      );
      if (request.RequestedEffort is not null) yield return CreateEvent(
        active,
        new HarnessEvent(
          request.ModelSupportsReasoning
            ? "effort.applied"
            : "effort.prompt-guided",
          request.ModelSupportsReasoning
            ? $"Applied {request.RequestedEffort} effort through Codex turn/start."
            : $"Codex is using prompt guidance for {request.RequestedEffort} effort because the selected model does not expose reasoning control."
        ),
        turnResult
      );

      await foreach (var harnessEvent in ReadTurnEventsAsync(
        active,
        cancellationToken
      ))
      {
        yield return harnessEvent;

        if (harnessEvent.IsTerminal)
        {
          yield break;
        }
      }

      throw new HarnessException(
        "codex-stream-ended",
        "The Codex event stream ended before the turn reached a terminal state.",
        "The active turn channel completed without turn/completed.",
        true
      );
    }
    finally
    {
      if (cancellationToken.IsCancellationRequested)
      {
        await CancelTurnAsync(request.SessionId, CancellationToken.None);
      }
      if (active is not null)
      {
        _activeByThread.TryRemove(active.ThreadId, out _);
        foreach (var approval in _approvals.Where(pair => pair.Value.ThreadId == active.ThreadId).ToArray())
        {
          _approvals.TryRemove(approval.Key, out _);
        }
        foreach (var toolCall in _toolCalls.Where(pair => pair.Value.ThreadId == active.ThreadId).ToArray())
        {
          _toolCalls.TryRemove(toolCall.Key, out _);
        }
      }

      _turnGate.Release();
    }
  }

  private async IAsyncEnumerable<HarnessEvent> ReadTurnEventsAsync(
    ActiveHarnessTurn active,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    while (true)
    {
      var canRead = await active.Events.Reader.WaitToReadAsync(cancellationToken);
      if (!canRead)
      {
        yield break;
      }

      while (active.Events.Reader.TryRead(out var harnessEvent))
      {
        yield return harnessEvent;
      }
    }
  }

  private static IReadOnlyList<object> CreateTurnInput(
    string text,
    IReadOnlyList<HarnessImageInput>? images
  )
  {
    var input = new List<object>
    {
      new
      {
        type = "text",
        text
      }
    };
    if (images is null)
    {
      return input;
    }
    input.AddRange(
      images.Select(
        image => (object)new
        {
          type = "image",
          url = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Bytes)}",
          detail = "auto"
        }
      )
    );
    return input;
  }

  public async Task ResolveApprovalAsync(
    string approvalId,
    bool approved,
    CancellationToken cancellationToken
  )
  {
    if (!_approvals.TryRemove(approvalId, out var approval))
    {
      throw new HarnessException(
        "codex-approval-stale",
        "The Codex approval is no longer pending.",
        $"No pending server request exists for approval {approvalId}.",
        true
      );
    }

    await SendResponseAsync(
      approval.ServerRequestId,
      new
      {
        decision = approved ? "accept" : "decline"
      },
      cancellationToken
    );
  }

  public async Task ResolveToolCallAsync(
    string toolCallId,
    bool succeeded,
    string output,
    CancellationToken cancellationToken
  )
  {
    if (!_toolCalls.TryRemove(toolCallId, out var pending))
    {
      throw new HarnessException(
        "codex-tool-call-stale",
        "The Codex Host tool call is no longer pending.",
        $"No pending dynamic tool request exists for call {toolCallId}.",
        true
      );
    }

    await SendResponseAsync(
      pending.ServerRequestId,
      new
      {
        contentItems = new[]
        {
          new
          {
            type = "inputText",
            text = Truncate(output)
          }
        },
        success = succeeded
      },
      cancellationToken
    );
  }

  public async Task CancelTurnAsync(
    string conversationId,
    CancellationToken cancellationToken
  )
  {
    if (
      !_threadsByConversation.TryGetValue(conversationId, out var harnessSession)
      || !_activeByThread.TryGetValue(harnessSession.NativeSessionId, out var active)
      || string.IsNullOrWhiteSpace(active.TurnId)
    )
    {
      return;
    }

    try
    {
      await SendRequestAsync(
        "turn/interrupt",
        new
        {
          threadId = active.ThreadId,
          turnId = active.TurnId
        },
        _options.InterruptTimeout,
        cancellationToken
      );
    }
    catch (Exception exception) when (exception is not OperationCanceledException)
    {
      _logger.LogWarning(
        exception,
        "Codex turn {TurnId} did not acknowledge interruption; terminating the owned App Server.",
        active.TurnId
      );
      await StopOwnedProcessAsync();
    }
  }

  public bool IsSteeringReady(string sessionId)
    => _threadsByConversation.TryGetValue(sessionId, out var session)
      && _activeByThread.TryGetValue(session.NativeSessionId, out var active)
      && !active.Completed && !string.IsNullOrWhiteSpace(active.TurnId);

  public async Task<HarnessSteerResult> SteerTurnAsync(
    HarnessSteerRequest request,
    CancellationToken cancellationToken
  )
  {
    if (
      !_threadsByConversation.TryGetValue(request.SessionId, out var harnessSession)
      || !_activeByThread.TryGetValue(harnessSession.NativeSessionId, out var active)
      || string.IsNullOrWhiteSpace(active.TurnId)
    )
    {
      throw new HarnessException(
        "codex-steer-stale",
        "The Codex turn is no longer available for steering.",
        $"No active Codex turn exists for conversation {request.SessionId}.",
        true
      );
    }

    await active.SteeringGate.WaitAsync(cancellationToken);
    try
    {
      if (active.Completed || !ReferenceEquals(_activeByThread.GetValueOrDefault(active.ThreadId), active))
        throw new HarnessException("codex-steer-stale", "The Codex turn has already ended.", "The active turn is no longer available.", true);
      if (active.AcceptedMessages.TryGetValue(request.MessageId, out var accepted))
      {
        if (!string.Equals(accepted, request.Message, StringComparison.Ordinal))
          throw new HarnessException("codex-steer-conflict", "This steering identifier already belongs to a different message.", "The steering message identifier was reused with different content.", true);
        return new(HarnessIds.Codex, request.SessionId, active.TurnId, request.MessageId, true);
      }

      var result = await SendRequestAsync(
        "turn/steer",
        new
        {
          threadId = active.ThreadId,
          input = CreateTurnInput(request.Message, null),
          clientUserMessageId = request.MessageId,
          expectedTurnId = active.TurnId
        },
        _options.InterruptTimeout,
        cancellationToken
      );
      var returnedTurnId = GetString(result, "turnId");
      if (returnedTurnId is null || !string.Equals(returnedTurnId, active.TurnId, StringComparison.Ordinal))
      {
        throw new HarnessException(
          "codex-steer-turn-mismatch",
          "Codex accepted steering for a different turn.",
          $"Expected turn {active.TurnId}, received {returnedTurnId}.",
          false
        );
      }

      active.AcceptedMessages[request.MessageId] = request.Message;
      return new HarnessSteerResult(
        HarnessIds.Codex,
        request.SessionId,
        returnedTurnId,
        request.MessageId,
        true
      );
    }
    finally
    {
      active.SteeringGate.Release();
    }
  }

  public async ValueTask DisposeAsync()
  {
    if (_disposed)
    {
      return;
    }

    _disposed = true;
    await StopOwnedProcessAsync();
    _availabilityGate.Dispose();
    _lifecycleGate.Dispose();
    _writeGate.Dispose();
    _turnGate.Dispose();
  }

  private async Task EnsureStartedAsync(
    HarnessTurnRequest request,
    CodexContextConfiguration contextConfiguration,
    Uri ollamaUrl,
    CancellationToken cancellationToken
  )
  {
    await _lifecycleGate.WaitAsync(cancellationToken);

    try
    {
      if (_activeProvider is not null && _activeProvider != request.Provider)
        _knownModelMetadata.Clear();
      var catalogChanged = RegisterModelMetadata(request, contextConfiguration);
      if (
        _process is { HasExited: false }
        && string.Equals(_activeOllamaUrl, ollamaUrl.AbsoluteUri, StringComparison.OrdinalIgnoreCase)
        && string.Equals(_activeProvider, request.Provider, StringComparison.Ordinal)
        && !catalogChanged
      )
      {
        return;
      }

      if (_process is { HasExited: false })
      {
        if (_activeByThread.Count > 0)
        {
          throw new HarnessException(
            "codex-runtime-configuration-busy",
            "The Codex runtime configuration cannot change while a turn is active.",
            $"Active endpoint {_activeOllamaUrl}; requested {ollamaUrl}; model catalog changed: {catalogChanged}.",
            true
          );
        }

        await StopOwnedProcessAsync();
      }
      else if (_process is not null)
      {
        _process.Dispose();
        _process = null;
        _input = null;
        _processLifetime?.Dispose();
        _processLifetime = null;
        _attachedThreads.Clear();
      }

      var executable = ResolveExecutable();
      Directory.CreateDirectory(_options.RuntimeDirectory);
      await WriteIsolatedConfigurationAsync(request, cancellationToken);
      var startInfo = new ProcessStartInfo
      {
        FileName = executable,
        WorkingDirectory = _options.RuntimeDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardInputEncoding = new UTF8Encoding(false),
        StandardOutputEncoding = new UTF8Encoding(false, true),
        StandardErrorEncoding = new UTF8Encoding(false, true)
      };
      startInfo.ArgumentList.Add("app-server");
      startInfo.ArgumentList.Add("--listen");
      startInfo.ArgumentList.Add("stdio://");
      startInfo.ArgumentList.Add("--strict-config");
      startInfo.ArgumentList.Add("--disable");
      startInfo.ArgumentList.Add("remote_plugin");
      startInfo.ArgumentList.Add("--disable");
      startInfo.ArgumentList.Add("plugins");
      startInfo.ArgumentList.Add("--disable");
      startInfo.ArgumentList.Add("remote_control");
      startInfo.Environment["CODEX_HOME"] = _options.RuntimeDirectory;
      // Only a local transport token is exposed to Codex. The protected cloud
      // credential is attached upstream by the common Host inference transport.
      startInfo.Environment["AGENTIC_ROUTER_PROVIDER_TOKEN"] = "host-managed";
      startInfo.Environment.Remove("OPENAI_API_KEY");
      var ollamaAuthority = ollamaUrl.GetLeftPart(UriPartial.Authority);
      startInfo.Environment["OLLAMA_HOST"] = ollamaAuthority;
      startInfo.Environment["CODEX_OSS_BASE_URL"] = request.InferenceEndpoint is null
        ? $"{ollamaAuthority.TrimEnd('/')}/v1"
        : HarnessInferenceObserver.V1Endpoint(request.InferenceEndpoint);

      var process = new Process
      {
        StartInfo = startInfo,
        EnableRaisingEvents = true
      };
      process.Exited += (_, _) => HandleUnexpectedExit(process);

      try
      {
        if (!process.Start())
        {
          throw new InvalidOperationException("Process.Start returned false.");
        }
      }
      catch (Exception exception)
      {
        process.Dispose();
        throw CreateStartException(executable, exception);
      }

      _process = process;
      _input = process.StandardInput;
      _input.AutoFlush = true;
      _processLifetime = new CancellationTokenSource();
      _readerTask = ReadLoopAsync(process, _processLifetime.Token);
      _errorTask = ReadErrorLoopAsync(process, _processLifetime.Token);
      _activeOllamaUrl = ollamaUrl.AbsoluteUri;
      _activeProvider = request.Provider;
      _attachedThreads.Clear();

      await SendRequestAsync(
        "initialize",
        new
        {
          clientInfo = new
          {
            name = "agentic_router",
            title = "Agentic Router",
            version = "0.10.0"
          },
          capabilities = new
          {
            experimentalApi = true
          }
        },
        _options.StartupTimeout,
        cancellationToken
      );
      await SendNotificationAsync("initialized", new { }, cancellationToken);
    }
    catch
    {
      if (_process is { HasExited: false } && _input is not null)
      {
        await StopOwnedProcessAsync();
      }
      throw;
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  private async Task<HarnessSessionState> GetOrStartThreadAsync(
    HarnessTurnRequest request,
    CodexContextConfiguration contextConfiguration,
    CancellationToken cancellationToken
  )
  {
    if (!request.ContextRecoveryInputBudget.HasValue
      && _threadsByConversation.TryGetValue(request.SessionId, out var existing)
      && string.Equals(
        existing.CapabilitySignature,
        request.HostCapabilities?.Signature,
        StringComparison.Ordinal
      )
      && existing.ContextConfiguration == contextConfiguration)
    {
      if (_attachedThreads.ContainsKey(existing.NativeSessionId))
      {
        return existing;
      }

      JsonElement resumed;
      try
      {
        resumed = await SendRequestAsync(
          "thread/resume",
          new
          {
            threadId = existing.NativeSessionId,
            model = request.Model,
            modelProvider = CodexProvider(request),
            cwd = request.WorkingDirectory,
            approvalPolicy = "on-request",
            permissions = PermissionProfileId,
            runtimeWorkspaceRoots = new[] { request.WorkingDirectory },
            config = CreateThreadConfig(contextConfiguration, request.HostCapabilities)
          },
          _options.StartupTimeout,
          cancellationToken
        );
      }
      catch (HarnessException exception)
      {
        throw new HarnessException(
          "codex-session-resume-failed",
          "Codex could not resume the existing harness session.",
          $"Thread {existing.NativeSessionId}: {exception.TechnicalMessage}",
          true,
          exception
        );
      }
      VerifyThreadSelection(resumed, request);
      _attachedThreads[existing.NativeSessionId] = 0;
      return existing;
    }

    var result = await SendRequestAsync(
      "thread/start",
      new
      {
        model = request.Model,
        modelProvider = CodexProvider(request),
        cwd = request.WorkingDirectory,
        approvalPolicy = "on-request",
        permissions = PermissionProfileId,
        runtimeWorkspaceRoots = new[] { request.WorkingDirectory },
        serviceName = "agentic_router",
        dynamicTools = CreateDynamicTools(request.HostCapabilities),
        config = CreateThreadConfig(contextConfiguration, request.HostCapabilities)
      },
      _options.StartupTimeout,
      cancellationToken
    );
    var threadId = RequiredString(result, "thread", "id");
    VerifyThreadSelection(result, request);
    var harnessSession = new HarnessSessionState(
      threadId,
      request.HostCapabilities?.Signature,
      contextConfiguration
    );
    _threadsByConversation[request.SessionId] = harnessSession;
    _attachedThreads[threadId] = 0;
    return harnessSession;
  }

  private static void VerifyThreadSelection(
    JsonElement result,
    HarnessTurnRequest request
  )
  {
    var provider = RequiredString(result, "thread", "modelProvider");
    var selectedModel = RequiredString(result, "model");
    var sandboxType = RequiredString(result, "sandbox", "type");
    var permissionProfile = RequiredString(result, "activePermissionProfile", "id");

    if (!string.Equals(provider, CodexProvider(request), StringComparison.Ordinal))
    {
      throw new HarnessException(
        "codex-provider-substitution",
        "Codex did not use the selected provider.",
        $"App Server reported modelProvider '{provider}' for model '{request.Model}'.",
        false
      );
    }
    if (!string.Equals(selectedModel, request.Model, StringComparison.Ordinal))
    {
      throw new HarnessException(
        "codex-model-substitution",
        "Codex did not use the exact selected model.",
        $"App Server reported model '{selectedModel}' after requesting '{request.Model}'.",
        false
      );
    }
    if (!string.Equals(sandboxType, "readOnly", StringComparison.Ordinal))
    {
      throw new HarnessException(
        "codex-sandbox-incompatible",
        "Codex did not activate the required Host-approved native-write sandbox.",
        $"App Server reported sandbox type '{sandboxType}'.",
        false
      );
    }
    if (!string.Equals(permissionProfile, PermissionProfileId, StringComparison.Ordinal))
    {
      throw new HarnessException(
        "codex-permission-profile-incompatible",
        "Codex did not activate the Agentic Router workspace permission profile.",
        $"App Server reported permission profile '{permissionProfile}'.",
        false
      );
    }
  }

  private async Task<JsonElement> SendRequestAsync(
    string method,
    object parameters,
    TimeSpan timeout,
    CancellationToken cancellationToken
  )
  {
    var id = Interlocked.Increment(ref _nextRequestId);
    var source = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
    if (!_pending.TryAdd(id, source))
    {
      throw new InvalidOperationException("Duplicate Codex request identifier.");
    }

    try
    {
      await WriteMessageAsync(new { method, id, @params = parameters }, cancellationToken);
      using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      timeoutSource.CancelAfter(timeout);
      return await source.Task.WaitAsync(timeoutSource.Token);
    }
    catch (HarnessException exception) when (exception.Code == "codex-protocol-error")
    {
      throw new HarnessException(
        exception.Code,
        exception.Message,
        $"Method {method}: {exception.TechnicalMessage}",
        exception.Recoverable,
        exception
      );
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
      throw new HarnessException(
        "codex-protocol-timeout",
        "Codex App Server did not respond in time.",
        $"Method {method} exceeded {timeout.TotalSeconds:0} seconds.",
        true
      );
    }
    finally
    {
      _pending.TryRemove(id, out _);
    }
  }

  private Task SendNotificationAsync(string method, object parameters, CancellationToken cancellationToken)
  {
    return WriteMessageAsync(new { method, @params = parameters }, cancellationToken);
  }

  private Task SendResponseAsync(long id, object result, CancellationToken cancellationToken)
  {
    return WriteMessageAsync(new { id, result }, cancellationToken);
  }

  private async Task WriteMessageAsync(object message, CancellationToken cancellationToken)
  {
    var input = _input ?? throw new HarnessException(
      "codex-process-unavailable",
      "Codex App Server is not running.",
      "The JSONL input stream is unavailable.",
      true
    );
    var json = JsonSerializer.Serialize(message);
    await _writeGate.WaitAsync(cancellationToken);
    try
    {
      await input.WriteLineAsync(json.AsMemory(), cancellationToken);
      await input.FlushAsync(cancellationToken);
    }
    catch (Exception exception) when (exception is IOException or ObjectDisposedException)
    {
      throw new HarnessException(
        "codex-protocol-write",
        "The Codex protocol connection failed.",
        exception.Message,
        true,
        exception
      );
    }
    finally
    {
      _writeGate.Release();
    }
  }

  private async Task ReadLoopAsync(Process process, CancellationToken cancellationToken)
  {
    try
    {
      while (!cancellationToken.IsCancellationRequested)
      {
        var line = await process.StandardOutput.ReadLineAsync(cancellationToken);
        if (line is null)
        {
          break;
        }

        JsonDocument document;
        try
        {
          document = JsonDocument.Parse(line);
        }
        catch (JsonException exception)
        {
          FailActiveTurns(new HarnessException(
            "codex-protocol-json",
            "Codex App Server returned an invalid protocol message.",
            exception.Message,
            true,
            exception
          ));
          continue;
        }

        using (document)
        {
          var root = document.RootElement;
          if (root.TryGetProperty("id", out var idElement) && idElement.TryGetInt64(out var id))
          {
            if (root.TryGetProperty("method", out _))
            {
              HandleServerRequest(id, root);
            }
            else if (_pending.TryGetValue(id, out var pending))
            {
              if (root.TryGetProperty("error", out var error))
              {
                pending.TrySetException(CreateProtocolError(error));
              }
              else if (root.TryGetProperty("result", out var result))
              {
                pending.TrySetResult(result.Clone());
              }
              else
              {
                pending.TrySetException(new HarnessException(
                  "codex-protocol-response",
                  "Codex App Server returned an incomplete response.",
                  line,
                  true
                ));
              }
            }
            continue;
          }

          HandleNotification(root);
        }
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
    }
    catch (Exception exception)
    {
      FailActiveTurns(new HarnessException(
        "codex-protocol-stream",
        "The Codex event stream failed.",
        exception.Message,
        true,
        exception
      ));
    }
  }

  private async Task ReadErrorLoopAsync(Process process, CancellationToken cancellationToken)
  {
    try
    {
      while (!cancellationToken.IsCancellationRequested)
      {
        var line = await process.StandardError.ReadLineAsync(cancellationToken);
        if (line is null)
        {
          return;
        }
        _logger.LogDebug("Codex App Server: {Message}", Truncate(line));
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
    }
  }

  private void HandleServerRequest(long id, JsonElement root)
  {
    var method = root.GetProperty("method").GetString() ?? string.Empty;
    var parameters = root.TryGetProperty("params", out var value) ? value : default;
    var threadId = GetString(parameters, "threadId");

    if (method == "item/tool/call")
    {
      HandleDynamicToolCall(id, parameters, threadId, root);
      return;
    }

    if (threadId is null || !_activeByThread.TryGetValue(threadId, out var active))
    {
      _ = SendResponseAsync(id, new { decision = "decline" }, CancellationToken.None);
      return;
    }

    if (method is not "item/commandExecution/requestApproval" and not "item/fileChange/requestApproval")
    {
      active.UnsupportedApprovalCount++;
      active.Events.Writer.TryWrite(
        CreateEvent(
          active,
          new HarnessEvent(
            "approval.requested",
            $"Unsupported Codex approval request: {method}.",
            approvalId: id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            approvalCanBeMapped: false,
            recoveryExhausted: active.UnsupportedApprovalCount > 1,
            errorCode: active.UnsupportedApprovalCount > 1
              ? "codex-approval-unsupported-repeated"
              : "codex-approval-unsupported"
          ),
          root
        )
      );
      _approvals[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new PendingServerApproval(id, threadId);
      return;
    }

    var itemId = GetString(parameters, "itemId");
    JsonElement? item = itemId is null
      ? null
      : active.Items.GetValueOrDefault(itemId);
    var fileChange = method == "item/fileChange/requestApproval";
    var destructive = fileChange && item is JsonElement fileItem && FileChangeDeletes(fileItem);
    var paths = fileChange
      ? FileChangePaths(item)
      : CommandApprovalPaths(parameters, active.WorkingDirectory);
    var summary = fileChange
      ? SummarizeFileChange(item)
      : Truncate(GetString(parameters, "command") ?? GetString(item, "command") ?? "Codex command approval");
    var approvalId = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    var approvalCanBeMapped = fileChange
      ? FileChangeIsWorkspaceConfined(item, active.WorkingDirectory)
      : CommandApprovalIsWorkspaceConfined(parameters, active.WorkingDirectory);
    if (!approvalCanBeMapped)
    {
      active.UnsupportedApprovalCount++;
    }
    _approvals[approvalId] = new PendingServerApproval(id, threadId);
    active.Events.Writer.TryWrite(
      CreateEvent(
        active,
        new HarnessEvent(
          "approval.requested",
          summary,
          itemId: itemId,
          tool: fileChange ? "codex_file_change" : "codex_command",
          state: "awaiting-approval",
          approvalId: approvalId,
          approvalCanBeMapped: approvalCanBeMapped,
          destructive: destructive,
          recoveryExhausted: !approvalCanBeMapped && active.UnsupportedApprovalCount > 1,
          errorCode: !approvalCanBeMapped && active.UnsupportedApprovalCount > 1
            ? "codex-approval-unsupported-repeated"
            : !approvalCanBeMapped
              ? "codex-approval-unsupported"
              : null,
          paths: paths
        ),
        root
      )
    );
  }

  private void HandleDynamicToolCall(
    long id,
    JsonElement parameters,
    string? threadId,
    JsonElement root
  )
  {
    var callId = GetString(parameters, "callId");
    var tool = GetString(parameters, "tool");
    if (
      threadId is null
      || callId is null
      || tool is null
      || !_activeByThread.TryGetValue(threadId, out var active)
      || !parameters.TryGetProperty("arguments", out var arguments)
    )
    {
      _ = SendResponseAsync(
        id,
        new
        {
          contentItems = new[]
          {
            new { type = "inputText", text = "The Host rejected an incomplete dynamic tool request." }
          },
          success = false
        },
        CancellationToken.None
      );
      return;
    }

    tool = CanonicalCodexDynamicToolName(tool);

    if (!active.HostBridgeTools.Contains(tool))
    {
      _ = SendResponseAsync(
        id,
        new
        {
          contentItems = new[]
          {
            new { type = "inputText", text = $"Host tool '{tool}' is not available for this Codex thread." }
          },
          success = false
        },
        CancellationToken.None
      );
      return;
    }

    if (!_toolCalls.TryAdd(callId, new PendingDynamicToolCall(id, threadId)))
    {
      _ = SendResponseAsync(
        id,
        new
        {
          contentItems = new[]
          {
            new { type = "inputText", text = $"Duplicate Host tool call id '{callId}'." }
          },
          success = false
        },
        CancellationToken.None
      );
      return;
    }

    active.Events.Writer.TryWrite(
      CreateEvent(
        active,
        new HarnessEvent(
          "host-tool.requested",
          $"Codex requested Host tool {tool}.",
          tool: tool,
          state: "proposed",
          toolCallId: callId,
          arguments: arguments.Clone()
        ),
        root
      )
    );
  }

  private void HandleNotification(JsonElement root)
  {
    if (!root.TryGetProperty("method", out var methodElement))
    {
      return;
    }
    var method = methodElement.GetString() ?? string.Empty;
    var parameters = root.TryGetProperty("params", out var value) ? value : default;
    var threadId = GetString(parameters, "threadId")
      ?? GetString(parameters, "thread", "id");
    if (threadId is null && _activeByThread.Count == 1)
    {
      threadId = _activeByThread.Keys.Single();
    }
    if (threadId is null || !_activeByThread.TryGetValue(threadId, out var active))
    {
      _logger.LogDebug("Ignoring Codex notification {Method} without an active matching thread.", method);
      return;
    }

    switch (method)
    {
      case "turn/started":
        break;
      case "item/agentMessage/delta":
        HandleAgentMessageDelta(
          active,
          GetString(parameters, "itemId"),
          GetString(parameters, "delta"),
          root
        );
        break;
      case "item/reasoning/summaryTextDelta":
      case "item/reasoning/textDelta":
        active.Events.Writer.TryWrite(CreateEvent(
          active,
          new HarnessEvent(
            "reasoning.delta",
            delta: GetString(parameters, "delta"),
            itemId: GetString(parameters, "itemId")
          ),
          root
        ));
        break;
      case "item/commandExecution/outputDelta":
        active.Events.Writer.TryWrite(CreateEvent(
          active,
          new HarnessEvent(
            "tool.output",
            delta: Truncate(GetString(parameters, "delta")),
            itemId: GetString(parameters, "itemId"),
            tool: "codex_command",
            state: "running"
          ),
          root
        ));
        break;
      case "item/started":
        HandleItem(active, parameters, root, false);
        break;
      case "item/completed":
        HandleItem(active, parameters, root, true);
        break;
      case "turn/diff/updated":
        active.Events.Writer.TryWrite(CreateEvent(
          active,
          new HarnessEvent(
            "files.changed",
            "Codex reported an updated workspace diff.",
            output: Truncate(GetString(parameters, "diff"))
          ),
          root
        ));
        break;
      case "thread/tokenUsage/updated":
        {
          var contextInputTokens = GetInt64(
            parameters,
            "tokenUsage",
            "last",
            "inputTokens"
          );
          var contextTotalTokens = GetInt64(
            parameters,
            "tokenUsage",
            "last",
            "totalTokens"
          );
          var totalOutputTokens = GetInt64(parameters, "tokenUsage", "total", "outputTokens");
          var outputTokens = totalOutputTokens >= active.OutputTokensAtStart
            ? totalOutputTokens - active.OutputTokensAtStart : null;
          if (totalOutputTokens is >= 0 && active.UsageState is not null)
            active.UsageState.OutputTokens = totalOutputTokens.Value;
          if (contextInputTokens is > 0 || contextTotalTokens is > 0 || totalOutputTokens is not null)
          {
            active.Events.Writer.TryWrite(CreateEvent(
              active,
              new HarnessEvent(
                "usage.updated",
                "Codex reported live active-context usage.",
                outputTokens: outputTokens,
                contextInputTokens: contextInputTokens,
                contextTotalTokens: contextTotalTokens,
                contextWindowTokens: GetInt64(
                  parameters,
                  "tokenUsage",
                  "modelContextWindow"
                )
              ),
              root
            ));
          }
          break;
        }
      case "error":
        active.Events.Writer.TryWrite(CreateEvent(
          active,
          new HarnessEvent(
            "error",
            "Codex App Server reported a turn error.",
            errorCode: ReadCodexErrorCode(parameters)
          ),
          root
        ));
        break;
      case "turn/completed":
        CompleteTurn(active, parameters, root);
        break;
      case "model/rerouted":
        _ = RejectModelRerouteAsync(
          active,
          GetString(parameters, "fromModel"),
          GetString(parameters, "toModel"),
          root
        );
        break;
      case "warning":
      case "configWarning":
        active.Events.Writer.TryWrite(CreateEvent(
          active,
          new HarnessEvent(
            "warning",
            Truncate(GetString(parameters, "message") ?? GetString(parameters, "summary") ?? "Codex warning.")
          ),
          root
        ));
        break;
      default:
        _logger.LogDebug("Ignoring unknown Codex notification {Method}.", method);
        active.Events.Writer.TryWrite(CreateEvent(
          active,
          new HarnessEvent(
            "native.event",
            $"Codex notification {method}."
          ),
          root
        ));
        break;
    }
  }

  private static void HandleItem(
    ActiveHarnessTurn active,
    JsonElement parameters,
    JsonElement root,
    bool completed
  )
  {
    if (!parameters.TryGetProperty("item", out var item))
    {
      return;
    }
    var itemId = GetString(item, "id");
    var type = GetString(item, "type");
    if (itemId is not null)
    {
      active.Items[itemId] = item.Clone();
    }
    if (type == "agentMessage")
    {
      if (!completed)
      {
        return;
      }
      var text = GetString(item, "text");
      var emitted = itemId is null
        ? string.Empty
        : active.AgentMessages.GetValueOrDefault(itemId, string.Empty);
      var missing = text is not null && text.StartsWith(emitted, StringComparison.Ordinal)
        ? text[emitted.Length..]
        : emitted.Length == 0
          ? text
          : null;
      HandleAgentMessageDelta(active, itemId, missing, root);
      return;
    }
    if (type == "reasoning")
    {
      if (completed)
      {
        active.LastCompletedReasoningSummary = ReadReasoningSummary(item);
      }
      return;
    }
    if (type is not "commandExecution" and not "fileChange")
    {
      return;
    }
    var tool = type == "fileChange" ? "codex_file_change" : "codex_command";
    var status = GetString(item, "status") ?? (completed ? "completed" : "inProgress");
    var succeeded = status is "completed" or "success";
    var message = type == "fileChange"
      ? SummarizeFileChange(item)
      : Truncate(GetString(item, "command") ?? "Codex command");
    active.Events.Writer.TryWrite(CreateEvent(
      active,
      new HarnessEvent(
        completed ? succeeded ? "tool.completed" : "tool.failed" : "tool.started",
        message,
        itemId: itemId,
        tool: tool,
        state: completed ? succeeded ? "completed" : "failed" : "running",
        output: completed ? Truncate(GetString(item, "aggregatedOutput")) : null
      ),
      root
    ));
  }

  private static void HandleAgentMessageDelta(
    ActiveHarnessTurn active,
    string? itemId,
    string? delta,
    JsonElement root
  )
  {
    if (string.IsNullOrEmpty(delta))
    {
      return;
    }
    if (itemId is not null)
    {
      active.AgentMessages.AddOrUpdate(itemId, delta, (_, current) => current + delta);
    }
    active.Events.Writer.TryWrite(CreateEvent(
      active,
      new HarnessEvent(
        "assistant.delta",
        delta: delta,
        itemId: itemId
      ),
      root
    ));
  }

  private static void CompleteTurn(
    ActiveHarnessTurn active,
    JsonElement parameters,
    JsonElement root
  )
  {
    var status = GetString(parameters, "turn", "status") ?? "failed";
    var failure = ReadCodexFailure(parameters);
    if (status == "completed"
      && active.AgentMessages.IsEmpty
      && !string.IsNullOrWhiteSpace(active.LastCompletedReasoningSummary))
    {
      active.Events.Writer.TryWrite(CreateEvent(
        active,
        new HarnessEvent(
          "answer.fallback",
          "Codex completed without an agent message; the final public reasoning summary supplied the answer."
        ),
        root
      ));
      HandleAgentMessageDelta(
        active,
        itemId: null,
        active.LastCompletedReasoningSummary,
        root
      );
    }
    var result = status switch
    {
      "completed" => new HarnessEvent(
        "turn.completed",
        "Codex finished its turn.",
        terminalState: HarnessTerminalState.Completed
      ),
      "interrupted" => new HarnessEvent(
        "turn.cancelled",
        "Codex turn was interrupted.",
        terminalState: HarnessTerminalState.Cancelled
      ),
      _ => new HarnessEvent(
        failure.TimedOut ? "turn.timed-out" : "turn.failed",
        failure.Message,
        output: failure.TechnicalMessage,
        errorCode: failure.Code,
        terminalState: failure.TimedOut
          ? HarnessTerminalState.TimedOut
          : HarnessTerminalState.Failed
      )
    };
    active.TryComplete(CreateEvent(active, result, root));
  }

  private async Task RejectModelRerouteAsync(
    ActiveHarnessTurn active,
    string? fromModel,
    string? toModel,
    JsonElement nativePayload
  )
  {
    active.TryComplete(CreateEvent(
      active,
      new HarnessEvent(
        "turn.failed",
        "Codex attempted to substitute the selected model.",
        errorCode: "codex-model-substitution",
        output: $"Requested {fromModel ?? "unknown"}; rerouted to {toModel ?? "unknown"}.",
        terminalState: HarnessTerminalState.Failed
      ),
      nativePayload
    ));
    await CancelTurnAsync(active.SessionId, CancellationToken.None);
  }

  private void HandleUnexpectedExit(Process process)
  {
    if (!ReferenceEquals(process, _process) || _processLifetime?.IsCancellationRequested == true)
    {
      return;
    }
    FailActiveTurns(new HarnessException(
      "codex-app-server-exited",
      "Codex App Server exited unexpectedly.",
      $"Owned process {process.Id} exited with code {SafeExitCode(process)}.",
      true
    ));
  }

  private void FailActiveTurns(HarnessException exception)
  {
    foreach (var pending in _pending.Values)
    {
      pending.TrySetException(exception);
    }
    foreach (var active in _activeByThread.Values)
    {
      var terminalState = exception.Code switch
      {
        "codex-protocol-timeout" or "codex-version-timeout" => HarnessTerminalState.TimedOut,
        "codex-executable-not-found" or "codex-executable-access-denied" => HarnessTerminalState.Unavailable,
        _ => HarnessTerminalState.Failed
      };
      active.TryComplete(CreateEvent(
        active,
        new HarnessEvent(
          "turn.failed",
          exception.Message,
          output: exception.TechnicalMessage,
          errorCode: exception.Code,
          terminalState: terminalState
        )
      ));
    }
  }

  private async Task StopOwnedProcessAsync()
  {
    var process = _process;
    _process = null;
    _input = null;
    _activeOllamaUrl = null;
    _attachedThreads.Clear();
    _processLifetime?.Cancel();
    _processLifetime?.Dispose();
    _processLifetime = null;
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

  private async Task WriteIsolatedConfigurationAsync(HarnessTurnRequest request, CancellationToken cancellationToken)
  {
    var catalogPath = await WriteModelCatalogAsync(cancellationToken);
    var path = Path.Combine(_options.RuntimeDirectory, "config.toml");
    var content = $"model_provider = \"{CodexProvider(request)}\"\n"
      + "oss_provider = \"ollama\"\n"
      + $"model_catalog_json = \"{TomlPath(catalogPath)}\"\n"
      // Every native patch crosses Host validation. The Host alone decides
      // whether the user's auto/ask mode needs a visible approval.
      + "approval_policy = \"on-request\"\n"
      + $"default_permissions = \"{PermissionProfileId}\"\n"
      + "check_for_update_on_startup = false\n"
      + "web_search = \"live\"\n\n"
      + "[agents]\n"
      + "enabled = false\n\n"
      + "[analytics]\n"
      + "enabled = false\n\n"
      + "[feedback]\n"
      + "enabled = false\n\n"
      + "[features]\n"
      + "instant_interrupt = true\n"
      + "shell_tool = false\n"
      + "unified_exec = false\n"
      + "memories = false\n"
      + "multi_agent = false\n"
      + "remote_plugin = false\n"
      + "skill_mcp_dependency_install = false\n\n"
      + "[tools]\n"
      + "web_search = true\n\n"
      + "[windows]\n"
      + "sandbox = \"unelevated\"\n";
    if (request.Provider is ModelProviderIds.OpenAi or ModelProviderIds.Seppia)
    {
      var endpoint = request.InferenceEndpoint ?? throw new HarnessException(
        "codex-provider-transport-required", "The selected Codex provider requires the Host-owned transport.",
        "The route has no Host inference endpoint.", false);
      var name = ModelProviderIds.DisplayName(request.Provider);
      content += $"\n[model_providers.{CodexProvider(request)}]\n"
        + $"name = \"AR {name}\"\nwire_api = \"responses\"\n"
        + $"base_url = \"{HarnessInferenceObserver.V1Endpoint(endpoint)}\"\n"
        + "env_key = \"AGENTIC_ROUTER_PROVIDER_TOKEN\"\nrequires_openai_auth = false\n";
    }
    if (File.Exists(path) && string.Equals(await File.ReadAllTextAsync(path, cancellationToken), content, StringComparison.Ordinal))
    {
      return;
    }
    var temporary = path + ".tmp";
    await File.WriteAllTextAsync(temporary, content, new UTF8Encoding(false), cancellationToken);
    File.Move(temporary, path, true);
  }

  private bool RegisterModelMetadata(
    HarnessTurnRequest request,
    CodexContextConfiguration contextConfiguration
  )
  {
    var supportsImages = request.Images is { Count: > 0 };
    var metadata = new CodexLocalModelMetadata(
      request.Model,
      contextConfiguration.ContextWindowTokens,
      supportsImages,
      request.ModelSupportsReasoning
    );
    if (_knownModelMetadata.TryGetValue(request.Model, out var current))
    {
      metadata = metadata with
      {
        SupportsImages = current.SupportsImages || metadata.SupportsImages,
        SupportsReasoning = current.SupportsReasoning || metadata.SupportsReasoning
      };
      if (metadata == current)
      {
        return false;
      }
    }
    _knownModelMetadata[request.Model] = metadata;
    return true;
  }

  private async Task<string> WriteModelCatalogAsync(CancellationToken cancellationToken)
  {
    var path = Path.Combine(_options.RuntimeDirectory, "model-catalog.json");
    var models = _knownModelMetadata.Values
      .OrderBy(model => model.Slug, StringComparer.Ordinal)
      .Select((model, index) => new
      {
        slug = model.Slug,
        display_name = model.Slug,
        description = "Agentic Router local Ollama model.",
        default_reasoning_level = model.SupportsReasoning
          ? ModelEffortLevels.Medium
          : null,
        supported_reasoning_levels = (model.SupportsReasoning
          ? ModelEffortLevels.All
          : Array.Empty<string>()).Select(
          effort => new
          {
            effort,
            description = effort switch
            {
              ModelEffortLevels.None => "Disable optional reasoning where the model supports it",
              ModelEffortLevels.Low => "Fast execution with lighter reasoning",
              ModelEffortLevels.High => "Greater reasoning depth for complex phases",
              _ => "Balanced reasoning for ordinary work"
            }
          }
        ).ToArray(),
        shell_type = "shell_command",
        apply_patch_tool_type = "freeform",
        visibility = "list",
        supported_in_api = true,
        priority = index + 1,
        support_verbosity = false,
        truncation_policy = new
        {
          mode = "tokens",
          limit = 10_000
        },
        experimental_supported_tools = Array.Empty<string>(),
        context_window = model.ContextWindowTokens,
        max_context_window = model.ContextWindowTokens,
        effective_context_window_percent = 100,
        input_modalities = model.SupportsImages
          ? new[] { "text", "image" }
          : new[] { "text" },
        base_instructions = "You are a coding agent. Follow the supplied developer and user instructions, use the available tools to complete the request, and report only actions and results that actually occurred."
      })
      .ToArray();
    var content = JsonSerializer.Serialize(
      new { models },
      new JsonSerializerOptions
      {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
      }
    ) + "\n";
    if (
      File.Exists(path)
      && string.Equals(
        await File.ReadAllTextAsync(path, cancellationToken),
        content,
        StringComparison.Ordinal
      )
    )
    {
      return path;
    }
    var temporary = path + ".tmp";
    await File.WriteAllTextAsync(
      temporary,
      content,
      new UTF8Encoding(false),
      cancellationToken
    );
    File.Move(temporary, path, true);
    return path;
  }

  private static string TomlPath(string path)
  {
    return Path.GetFullPath(path).Replace('\\', '/');
  }

  private string ResolveExecutable()
  {
    if (!string.IsNullOrWhiteSpace(_options.ExecutablePath))
    {
      var explicitPath = Path.GetFullPath(_options.ExecutablePath);
      if (!File.Exists(explicitPath))
      {
        throw NotFound($"Configured executable does not exist: {explicitPath}");
      }
      return explicitPath;
    }

    var managedExecutable = ResolveManagedExecutable();
    if (managedExecutable is not null)
    {
      return managedExecutable;
    }

    var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
    var extensions = OperatingSystem.IsWindows()
      ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.COM").Split(';', StringSplitOptions.RemoveEmptyEntries)
      : new[] { string.Empty };
    foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      foreach (var extension in extensions)
      {
        var candidate = Path.GetFullPath(Path.Combine(directory, "codex" + extension.ToLowerInvariant()));
        if (File.Exists(candidate))
        {
          return candidate;
        }
      }
    }
    throw NotFound(
      "No codex executable was found in AgenticRouter:Codex:ExecutablePath, the managed user-local install root, or PATH."
    );
  }

  private string? ResolveManagedExecutable()
  {
    if (
      !OperatingSystem.IsWindows()
      || string.IsNullOrWhiteSpace(_options.ManagedInstallRoot)
    )
    {
      return null;
    }

    try
    {
      var root = Path.GetFullPath(_options.ManagedInstallRoot);
      if (!Directory.Exists(root))
      {
        return null;
      }

      return Directory.EnumerateDirectories(root)
        .SelectMany(directory => new[]
        {
          Path.Combine(directory, "codex.exe"),
          Path.Combine(directory, "bin", "codex.exe")
        })
        .Where(File.Exists)
        .Select(path => new FileInfo(path))
        .OrderByDescending(file => file.LastWriteTimeUtc)
        .ThenByDescending(file => file.DirectoryName, StringComparer.OrdinalIgnoreCase)
        .Select(file => file.FullName)
        .FirstOrDefault();
    }
    catch (Exception exception) when (
      exception is IOException
        or UnauthorizedAccessException
        or ArgumentException
        or NotSupportedException
    )
    {
      _logger.LogDebug(
        exception,
        "Codex managed-install discovery could not inspect {ManagedInstallRoot}.",
        _options.ManagedInstallRoot
      );
      return null;
    }
  }

  private static string CodexProvider(HarnessTurnRequest request) => request.Provider switch
  {
    ModelProviderIds.OpenAi => "agentic-router-openai",
    ModelProviderIds.Seppia => "agentic-router-seppia",
    _ => "ollama"
  };

  private static void ValidateTurn(HarnessTurnRequest request)
  {
    if (string.IsNullOrWhiteSpace(request.SessionId) || string.IsNullOrWhiteSpace(request.Model))
    {
      throw new HarnessException("codex-request-invalid", "Codex requires a session and exact model.", "SessionId or Model was empty.", false);
    }
    if (request.Provider is not (ModelProviderIds.OllamaLocal or ModelProviderIds.OpenAi or ModelProviderIds.Seppia))
    {
      throw new HarnessException(
        "codex-provider-unsupported",
        "The AR Codex adapter supports Ollama Local, Seppia, and OpenAI API models.",
        $"Requested provider '{request.Provider}'.",
        false
      );
    }
    if (request.ContextWindowTokens is not > 0)
    {
      throw new HarnessException(
        "codex-context-window-missing",
        "Codex requires the Host-resolved context window.",
        $"ContextWindowTokens was {request.ContextWindowTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}.",
        false
      );
    }
    var root = Path.GetFullPath(request.WorkingDirectory);
    if (!Directory.Exists(root))
    {
      throw new HarnessException("codex-workspace-invalid", "The trusted workspace is unavailable.", root, true);
    }
  }

  private static CodexContextConfiguration ResolveContextConfiguration(
    HarnessTurnRequest request
  )
  {
    var contextWindowTokens = request.ContextWindowTokens!.Value;
    var autoCompactTokenLimit = checked(
      (int)((long)contextWindowTokens * AutoCompactPercentage / 100)
    );
    if (autoCompactTokenLimit <= 0 || autoCompactTokenLimit >= contextWindowTokens)
    {
      throw new HarnessException(
        "codex-context-configuration-invalid",
        "Codex received an invalid Host context or compaction limit.",
        $"Context window {contextWindowTokens}; {AutoCompactPercentage}-percent auto-compaction limit {autoCompactTokenLimit}.",
        false
      );
    }
    return new CodexContextConfiguration(
      contextWindowTokens,
      autoCompactTokenLimit
    );
  }

  private static object CreateThreadConfig(
    CodexContextConfiguration configuration, HostCapabilityProfile? profile
  )
  {
    return new
    {
      web_search = profile?.UsesHostWebSearch == true ? "disabled" : "live",
      model_context_window = configuration.ContextWindowTokens,
      model_auto_compact_token_limit = configuration.AutoCompactTokenLimit,
      model_auto_compact_token_limit_scope = "total"
    };
  }

  private static object[] CreateDynamicTools(HostCapabilityProfile? profile)
  {
    if (profile is null)
    {
      return [];
    }
    var bridgeTools = HarnessCapabilityProjection.HostBridgeTools(
      HarnessIds.Codex,
      profile
    );
    return LocalActionPlanner.GetToolDefinitions(bridgeTools)
      .Select(definition => (object)new
      {
        type = "function",
        name = CodexDynamicToolName(definition.Name),
        description = definition.Description,
        inputSchema = definition.Parameters
      })
      .ToArray();
  }

  private static string CodexDynamicToolName(string canonicalTool)
  {
    if (string.Equals(canonicalTool, UserInputProtocol.ToolName, StringComparison.Ordinal))
    {
      return HostUserInputAlias;
    }
    return string.Equals(
      canonicalTool,
      WebSearchCapability.ToolName,
      StringComparison.Ordinal
    )
      ? HostWebSearchAlias
      : canonicalTool;
  }

  private static string CanonicalCodexDynamicToolName(string tool)
  {
    if (string.Equals(tool, HostUserInputAlias, StringComparison.Ordinal))
    {
      return UserInputProtocol.ToolName;
    }
    return string.Equals(
      tool,
      HostWebSearchAlias,
      StringComparison.Ordinal
    )
      ? WebSearchCapability.ToolName
      : tool;
  }

  private static HarnessException NotFound(string technicalMessage)
  {
    return new HarnessException(
      "codex-executable-not-found",
      "The Codex executable was not found. Configure AgenticRouter:Codex:ExecutablePath and restart Agentic Router.",
      technicalMessage,
      true
    );
  }

  private static HarnessException CreateStartException(
    string executable,
    Exception exception
  )
  {
    if (
      exception is UnauthorizedAccessException
      || exception is Win32Exception { NativeErrorCode: 5 }
    )
    {
      return new HarnessException(
        "codex-executable-access-denied",
        "Windows denied access to the discovered Codex executable. Configure AgenticRouter:Codex:ExecutablePath with an accessible codex.exe and restart Agentic Router.",
        $"Access was denied while starting '{executable} app-server': {exception.Message}",
        true,
        exception
      );
    }

    return new HarnessException(
      "codex-start-failed",
      "Codex App Server could not be started.",
      $"Could not start '{executable} app-server': {exception.Message}",
      true,
      exception
    );
  }

  private static HarnessException CreateProtocolError(JsonElement error)
  {
    return new HarnessException(
      "codex-protocol-error",
      "Codex App Server rejected the request.",
      error.GetRawText(),
      true
    );
  }

  private static string RequiredString(JsonElement element, params string[] path)
  {
    return GetString(element, path) ?? throw new HarnessException(
      "codex-protocol-response",
      "Codex App Server returned an incomplete response.",
      $"Missing string field {string.Join('.', path)}.",
      true
    );
  }

  private static string? GetString(JsonElement? element, params string[] path)
  {
    if (element is null)
    {
      return null;
    }
    var current = element.Value;
    foreach (var segment in path)
    {
      if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
      {
        return null;
      }
    }
    return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
  }

  private static long? GetInt64(JsonElement? element, params string[] path)
  {
    if (element is null)
    {
      return null;
    }
    var current = element.Value;
    foreach (var segment in path)
    {
      if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
      {
        return null;
      }
    }
    return current.ValueKind == JsonValueKind.Number && current.TryGetInt64(out var value)
      ? value
      : null;
  }

  private static bool FileChangeDeletes(JsonElement item)
  {
    return item.TryGetProperty("changes", out var changes)
      && changes.ValueKind == JsonValueKind.Array
      && changes.EnumerateArray().Any(change =>
        (GetString(change, "kind", "type") ?? GetString(change, "kind")) == "delete");
  }

  private static IReadOnlyList<string>? FileChangePaths(JsonElement? item)
  {
    if (item is null || !item.Value.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
    {
      return null;
    }
    return changes.EnumerateArray().SelectMany(change => new[]
      {
        GetString(change, "path"),
        GetString(change, "kind", "move_path")
      }).Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!).ToArray();
  }

  private static bool FileChangeIsWorkspaceConfined(JsonElement? item, string workspacePath)
  {
    if (item is null || !item.Value.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
    {
      return false;
    }
    var entries = changes.EnumerateArray().ToArray();
    if (entries.Length == 0)
    {
      return false;
    }

    try
    {
      var workspaceRoot = Path.GetFullPath(workspacePath);
      var rootPrefix = workspaceRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (entries.Any(change => string.IsNullOrWhiteSpace(GetString(change, "path")))) return false;
      foreach (var path in FileChangePaths(item)!)
      {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workspaceRoot, path));
        if (!full.StartsWith(rootPrefix, FileSystemPathSemantics.Comparison))
        {
          return false;
        }
        var relative = Path.GetRelativePath(workspaceRoot, full).Replace('\\', '/');
        if (
          string.Equals(relative, ".git", FileSystemPathSemantics.Comparison)
          || relative.StartsWith(".git/", FileSystemPathSemantics.Comparison)
        )
        {
          return false;
        }
      }
      return true;
    }
    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
    {
      return false;
    }
  }

  private static IReadOnlyList<string> CommandApprovalPaths(
    JsonElement parameters,
    string workspacePath
  )
  {
    var paths = new List<string>();
    if (parameters.TryGetProperty("commandActions", out var actions)
      && actions.ValueKind == JsonValueKind.Array)
    {
      paths.AddRange(
        actions.EnumerateArray()
          .Select(action => GetString(action, "path"))
          .Where(path => !string.IsNullOrWhiteSpace(path))
          .Cast<string>()
      );
    }
    paths.Add(GetString(parameters, "cwd") ?? workspacePath);
    return paths.Distinct(FileSystemPathSemantics.Comparer).ToArray();
  }

  private static bool CommandApprovalIsWorkspaceConfined(
    JsonElement parameters,
    string workspacePath
  )
  {
    if (parameters.TryGetProperty("networkApprovalContext", out var network)
      && network.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
    {
      return false;
    }
    if (parameters.TryGetProperty("proposedNetworkPolicyAmendments", out var amendments)
      && amendments.ValueKind == JsonValueKind.Array
      && amendments.GetArrayLength() > 0)
    {
      return false;
    }
    return PathsAreWorkspaceConfined(
      CommandApprovalPaths(parameters, workspacePath),
      workspacePath
    );
  }

  private static bool PathsAreWorkspaceConfined(
    IEnumerable<string> paths,
    string workspacePath
  )
  {
    try
    {
      var workspaceRoot = Path.GetFullPath(workspacePath);
      var rootPrefix = Path.TrimEndingDirectorySeparator(workspaceRoot)
        + Path.DirectorySeparatorChar;
      foreach (var path in paths)
      {
        var full = Path.GetFullPath(
          Path.IsPathRooted(path)
            ? path
            : Path.Combine(workspaceRoot, path)
        );
        if (!string.Equals(full, workspaceRoot, FileSystemPathSemantics.Comparison)
          && !full.StartsWith(rootPrefix, FileSystemPathSemantics.Comparison))
        {
          return false;
        }
        var relative = Path.GetRelativePath(workspaceRoot, full).Replace('\\', '/');
        if (relative == ".git"
          || relative.StartsWith(".git/", FileSystemPathSemantics.Comparison))
        {
          return false;
        }
      }
      return true;
    }
    catch (Exception exception) when (
      exception is ArgumentException or NotSupportedException or PathTooLongException
    )
    {
      return false;
    }
  }

  private static string SummarizeFileChange(JsonElement? item)
  {
    if (item is null || !item.Value.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
    {
      return "Codex file change";
    }
    var labels = changes.EnumerateArray().Take(5).Select(change => $"{GetString(change, "kind", "type") ?? GetString(change, "kind") ?? "change"}: {GetString(change, "path") ?? "unknown"}").ToArray();
    return Truncate(labels.Length == 0 ? "Codex file change" : string.Join(", ", labels));
  }

  private static string? ReadReasoningSummary(JsonElement item)
  {
    foreach (var propertyName in new[] { "summary", "summaryText", "summary_text" })
    {
      if (!item.TryGetProperty(propertyName, out var summary)
        || summary.ValueKind != JsonValueKind.Array)
      {
        continue;
      }
      var parts = summary.EnumerateArray().Select(part => part.ValueKind switch
      {
        JsonValueKind.String => part.GetString(),
        JsonValueKind.Object => GetString(part, "text"),
        _ => null
      }).Where(part => !string.IsNullOrWhiteSpace(part)).ToArray();
      if (parts.Length > 0)
      {
        return string.Join("\n", parts);
      }
    }
    return null;
  }

  private static string? ReadCodexErrorCode(JsonElement parameters)
  {
    return ReadCodexFailure(parameters).Code;
  }

  private static CodexTurnFailure ReadCodexFailure(JsonElement parameters)
  {
    var technicalMessage = GetString(parameters, "turn", "error", "message")
      ?? GetString(parameters, "error", "message")
      ?? GetString(parameters, "message");
    var nativeCode = GetString(parameters, "turn", "error", "codexErrorInfo", "type")
      ?? GetString(parameters, "error", "codexErrorInfo", "type")
      ?? GetString(parameters, "codexErrorInfo", "type");
    if (
      technicalMessage?.Contains(
        "idle timeout waiting for SSE",
        StringComparison.OrdinalIgnoreCase
      ) == true
    )
    {
      return new CodexTurnFailure(
        "codex-provider-stream-idle-timeout",
        "The local model stream became idle before Codex could finish the turn.",
        technicalMessage,
        true
      );
    }
    if (
      technicalMessage?.Contains(
        "stream disconnected before completion",
        StringComparison.OrdinalIgnoreCase
      ) == true
    )
    {
      return new CodexTurnFailure(
        "codex-provider-stream-disconnected",
        "The local model stream disconnected before Codex could finish the turn.",
        technicalMessage,
        false
      );
    }
    return new CodexTurnFailure(
      string.IsNullOrWhiteSpace(nativeCode) || nativeCode == "other"
        ? "codex-turn-failed"
        : nativeCode,
      "Codex turn failed.",
      technicalMessage,
      false
    );
  }

  private static HarnessEvent CreateEvent(
    ActiveHarnessTurn active,
    HarnessEvent harnessEvent,
    JsonElement? nativePayload = null
  )
  {
    return harnessEvent with
    {
      HarnessId = HarnessIds.Codex,
      SessionId = active.SessionId,
      TurnId = active.TurnId,
      Timestamp = DateTimeOffset.UtcNow,
      NativePayload = nativePayload?.Clone()
    };
  }

  private static string Truncate(string? value)
  {
    if (string.IsNullOrEmpty(value) || value.Length <= MaximumActivityText)
    {
      return value ?? string.Empty;
    }
    return value[..MaximumActivityText] + "\n[truncated]";
  }

  private static int? SafeExitCode(Process process)
  {
    try
    {
      return process.ExitCode;
    }
    catch (InvalidOperationException)
    {
      return null;
    }
  }

  private sealed class HarnessSessionState(
    string nativeSessionId,
    string? capabilitySignature,
    CodexContextConfiguration contextConfiguration
  )
  {
    public string NativeSessionId { get; } = nativeSessionId;

    public string? CapabilitySignature { get; } = capabilitySignature;

    public CodexContextConfiguration ContextConfiguration { get; } = contextConfiguration;

    public long? SynchronizedThroughVersion { get; set; }
    public long? OutputTokens { get; set; } = 0;
  }

  private sealed record CodexContextConfiguration(
    int ContextWindowTokens,
    int AutoCompactTokenLimit
  );

  private sealed record CodexLocalModelMetadata(
    string Slug,
    int ContextWindowTokens,
    bool SupportsImages,
    bool SupportsReasoning
  );

  private sealed record CodexTurnFailure(
    string Code,
    string Message,
    string? TechnicalMessage,
    bool TimedOut
  );

  private sealed class ActiveHarnessTurn
  {
    public HarnessSessionState? UsageState { get; set; }
    public long? OutputTokensAtStart { get; set; }
    public ActiveHarnessTurn(
      string sessionId,
      string threadId,
      string workingDirectory,
      IEnumerable<string> hostBridgeTools
    )
    {
      SessionId = sessionId;
      ThreadId = threadId;
      WorkingDirectory = workingDirectory;
      HostBridgeTools = hostBridgeTools.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public string SessionId { get; }

    public string ThreadId { get; }

    public string WorkingDirectory { get; }

    public IReadOnlySet<string> HostBridgeTools { get; }

    public string? TurnId { get; set; }

    public Channel<HarnessEvent> Events { get; } = Channel.CreateUnbounded<HarnessEvent>(new UnboundedChannelOptions
    {
      SingleReader = true,
      SingleWriter = false
    });

    public ConcurrentDictionary<string, JsonElement> Items { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, string> AgentMessages { get; } = new(StringComparer.Ordinal);

    public string? LastCompletedReasoningSummary { get; set; }

    public int UnsupportedApprovalCount { get; set; }

    private int _terminalWritten;

    public bool Completed => Volatile.Read(ref _terminalWritten) != 0;

    public SemaphoreSlim SteeringGate { get; } = new(1, 1);

    public Dictionary<string, string> AcceptedMessages { get; } = new(StringComparer.Ordinal);

    public bool TryComplete(HarnessEvent terminalEvent)
    {
      if (!terminalEvent.IsTerminal)
      {
        throw new InvalidOperationException(
          $"Harness event '{terminalEvent.Type}' is not terminal."
        );
      }
      if (Interlocked.Exchange(ref _terminalWritten, 1) != 0)
      {
        return false;
      }

      if (terminalEvent.TerminalState != HarnessTerminalState.Completed && UsageState is not null)
        UsageState.OutputTokens = null;

      Events.Writer.TryWrite(terminalEvent);
      Events.Writer.TryComplete();
      return true;
    }
  }

  private sealed record PendingServerApproval(long ServerRequestId, string ThreadId);

  private sealed record PendingDynamicToolCall(long ServerRequestId, string ThreadId);
}
