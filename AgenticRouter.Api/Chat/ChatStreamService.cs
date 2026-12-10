using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgenticRouter.Api.Benchmarking;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Devices;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.GitDelivery;
using AgenticRouter.Api.Knowledge;
using AgenticRouter.Api.Markdown;
using AgenticRouter.Api.Observability;
using AgenticRouter.Api.Platform;
using AgenticRouter.Api.ProjectAwareness;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Routing;
using AgenticRouter.Api.Runtime;
using AgenticRouter.Api.Supervision;
using AgenticRouter.Api.Usage;
using AgenticRouter.Api.WorkspaceProfiles;

namespace AgenticRouter.Api.Chat;

public sealed partial class ChatStreamService
  : IChatStreamService,
    IExecutionSpecialistTurnService
{
  private const string GeneralChat = "general-chat";
  private const int MaximumToolsetRequestsPerTurn = 4;
  private static readonly TimeSpan ExtremeInactivityCeiling = TimeSpan.FromHours(12);
  private const string ChatReadOnlyWorkspaceMarker =
    "CHAT_READ_ONLY_WORKSPACE_V1";
  private static readonly string[] ChatWorkspaceReadOnlyTools =
  [
    "list_files",
    "read_file",
    "read_files",
    "get_file_info",
    "search_text"
  ];
  private static readonly HashSet<string> MinimalRecoveryTools = new(
    [
      "list_files",
      "read_file",
      "read_files",
      "get_file_info",
      "search_text",
      "get_execution_plan",
      ToolWindowTurn.ToolName,
      AgenticRouter.Api.Browser.AgentBrowserService.ToolName
    ],
    StringComparer.OrdinalIgnoreCase
  );

  private readonly ISettingsStore _settingsStore;
  private readonly HostFileReadPolicy _fileReads;
  private readonly AgenticRouter.Api.Sessions.ConversationHistoryFiles _historyFiles;
  private readonly IOllamaClient _ollamaClient;
  private readonly IUsageRecorder _usageRecorder;
  private readonly IMarkdownRenderer _markdownRenderer;
  private readonly IModelRequestTracker _requestTracker;
  private readonly IIntentionRouter _intentionRouter;
  private readonly IModelResolver _modelResolver;
  private readonly IConversationContextBuilder _contextBuilder;
  private readonly IKnowledgeContextService _knowledgeContext;
  private readonly ITrustedWorkspaceService _workspace;
  private readonly ILocalActionPlanner _actionPlanner;
  private readonly ISpecialistToolingProfileResolver _toolingProfiles;
  private readonly ISpecialistToolingProtocol _toolingProtocol;
  private readonly IToolNameResolver _toolNames;
  private readonly IExpertExecutionGuidanceService _expertGuidance;
  private readonly ILocalActionService _actionService;
  private readonly IPlanningFailureClassifier _planningFailureClassifier;
  private readonly IApprovalPolicyService _approvalPolicy;
  private readonly IApprovalCoordinator _approvalCoordinator;
  private readonly IUserInputCoordinator _userInput;
  private readonly IRecoveryDecisionCoordinator _recoveryDecisions;
  private readonly IExecutionSessionStore _executionSessions;
  private readonly HarnessInferenceObserver _harnessInference;
  private readonly IProjectAwarenessService _projectAwareness;
  private readonly IRepositoryInstructionService _repositoryInstructions;
  private readonly IExecutionPlanService _executionPlans;
  private readonly IWorkspaceProfileService _workspaceProfiles;
  private readonly IImageAttachmentValidator _imageValidator;
  private readonly ICloudImageApprovalStore _cloudImageApprovals;
  private readonly StrataRuntime _strataRuntime;
  private readonly SeppiaConnection _seppia;
  private readonly IHostWebSearchService _webSearch;
  private readonly IHarnessRegistry _harnesses;
  private readonly ActiveTurnSteering _steering;
  private readonly IExecutionContextTurnRunner _contextTurns;
  private readonly IAutoModelHarnessRoutingService _autoModelHarnessRouter;
  private readonly IOllamaManagedServerManager _managedOllamaServers;
  private readonly IModelGpuAffinityResolver _modelGpuAffinities;
  private readonly IBenchmarkExecutionContextAccessor _benchmarkContexts;
  private readonly HarnessWorkspaceBaselineCache _workspaceBaselines;
  private readonly IExecutionLatencyTracker _latency;
  private readonly IHostApplicationLifetime _applicationLifetime;
  private readonly ILogger<ChatStreamService> _logger;
  private readonly CompletionCheckStore _completionReports;
  private readonly ITraceContext _trace;
  private Action<ExecutionInferenceMetrics>? _chatInferenceObserver;
  public ChatTurnSummary? CurrentChatSummary { get; private set; }
  private Action<InferenceProgressView>? _inferenceProgressObserver;
  private HostChatResponseBudget? _chatResponseBudget;
  private Func<bool, CancellationToken, Task<bool>>? _requestProviderRetry;
  private ExecutionSession? _executionSession;
  private ExecutionContextRecoveryBudget? _contextRecoveryBudget;
  private string? _usageWorkspaceId;
  private string? _usageConversationId;
  private string? _usageTurnId;
  private string? _usageGpu;
  private string? _usageModelRoleOverride;
  private int? _usageRuntimeContextTokens;
  private (string Model, int Tokens)? _contextWindowOverride;
  private int? _minimumKeepAliveSeconds;
  private IReadOnlyDictionary<string, string?> _usageModelRevisions =
    new Dictionary<string, string?>(
      StringComparer.OrdinalIgnoreCase
    );
  private readonly Dictionary<ExecutionContextRole, SupervisedPreflightCache>
    _supervisedPreflights = [];

  public ChatStreamService(
    ISettingsStore settingsStore,
    IOllamaClient ollamaClient,
    IUsageRecorder usageRecorder,
    IMarkdownRenderer markdownRenderer,
    IModelRequestTracker requestTracker,
    IIntentionRouter intentionRouter,
    IModelResolver modelResolver,
    IConversationContextBuilder contextBuilder,
    IKnowledgeContextService knowledgeContext,
    ITrustedWorkspaceService workspace,
    ILocalActionPlanner actionPlanner,
    ISpecialistToolingProfileResolver toolingProfiles,
    ISpecialistToolingProtocol toolingProtocol,
    IToolNameResolver toolNames,
    IExpertExecutionGuidanceService expertGuidance,
    ILocalActionService actionService,
    IPlanningFailureClassifier planningFailureClassifier,
    IApprovalPolicyService approvalPolicy,
    IApprovalCoordinator approvalCoordinator,
    IUserInputCoordinator userInput,
    IRecoveryDecisionCoordinator recoveryDecisions,
    IExecutionSessionStore executionSessions,
    HarnessInferenceObserver harnessInference,
    IProjectAwarenessService projectAwareness,
    IRepositoryInstructionService repositoryInstructions,
    IExecutionPlanService executionPlans,
    IWorkspaceProfileService workspaceProfiles,
    IImageAttachmentValidator imageValidator,
    ICloudImageApprovalStore cloudImageApprovals,
    StrataRuntime strataRuntime,
    SeppiaConnection seppia,
    IHostWebSearchService webSearch,
    IHarnessRegistry harnesses,
    ActiveTurnSteering steering,
    IExecutionContextTurnRunner contextTurns,
    IAutoModelHarnessRoutingService autoModelHarnessRouter,
    IOllamaManagedServerManager managedOllamaServers,
    IModelGpuAffinityResolver modelGpuAffinities,
    IBenchmarkExecutionContextAccessor benchmarkContexts,
    ITraceContext trace,
    HarnessWorkspaceBaselineCache workspaceBaselines,
    IExecutionLatencyTracker latency,
    IHostApplicationLifetime applicationLifetime,
    ILogger<ChatStreamService> logger,
    CompletionCheckStore completionReports,
    HostFileReadPolicy fileReads,
    AgenticRouter.Api.Sessions.ConversationHistoryFiles historyFiles,
    AgenticRouter.Api.Browser.AgentBrowserService agentBrowser
  )
  {
    _settingsStore = settingsStore;
    _ollamaClient = ollamaClient;
    _usageRecorder = usageRecorder;
    _markdownRenderer = markdownRenderer;
    _requestTracker = requestTracker;
    _intentionRouter = intentionRouter;
    _modelResolver = modelResolver;
    _contextBuilder = contextBuilder;
    _knowledgeContext = knowledgeContext;
    _workspace = workspace;
    _actionPlanner = actionPlanner;
    _toolingProfiles = toolingProfiles;
    _toolingProtocol = toolingProtocol;
    _toolNames = toolNames;
    _expertGuidance = expertGuidance;
    _actionService = actionService;
    _planningFailureClassifier = planningFailureClassifier;
    _approvalPolicy = approvalPolicy;
    _approvalCoordinator = approvalCoordinator;
    _userInput = userInput;
    _recoveryDecisions = recoveryDecisions;
    _executionSessions = executionSessions;
    _harnessInference = harnessInference;
    _projectAwareness = projectAwareness;
    _repositoryInstructions = repositoryInstructions;
    _executionPlans = executionPlans;
    _workspaceProfiles = workspaceProfiles;
    _imageValidator = imageValidator;
    _cloudImageApprovals = cloudImageApprovals;
    _strataRuntime = strataRuntime;
    _seppia = seppia;
    _webSearch = webSearch;
    _harnesses = harnesses;
    _steering = steering;
    _contextTurns = contextTurns;
    _autoModelHarnessRouter = autoModelHarnessRouter;
    _managedOllamaServers = managedOllamaServers;
    _modelGpuAffinities = modelGpuAffinities;
    _benchmarkContexts = benchmarkContexts;
    _trace = trace;
    _workspaceBaselines = workspaceBaselines;
    _latency = latency;
    _applicationLifetime = applicationLifetime;
    _logger = logger;
    _completionReports = completionReports;
    _fileReads = fileReads;
    _historyFiles = historyFiles;
    _agentBrowser = agentBrowser;
  }

  public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
    ChatRequest request,
    string requestId,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    var answer = new StringBuilder();
    var isChat = request.InteractionMode == "chat";
    ExecutionInferenceMetrics? chatMetrics = null;
    var chatClock = Stopwatch.StartNew();
    var readCount = 0;
    var searchCount = 0;
    var toolFailures = 0;
    var browserActions = 0;
    string? chatModel = null;
    CurrentChatSummary = null;
    if (isChat) _chatInferenceObserver = metrics =>
    {
      chatMetrics = ExecutionInferenceMetrics.Combine(chatMetrics, metrics);
      CurrentChatSummary = new ChatTurnSummary("running", chatModel,
        readCount, searchCount, toolFailures, chatClock.ElapsedMilliseconds, chatMetrics, browserActions);
    };
    await foreach (var item in StreamCoreAsync(request, requestId,
      ExecutionSpecialistTurnInvocation.Direct, cancellationToken))
    {
      if (item.Type == "response.delta") answer.Append(item.Delta);
      if (item.Type == "response.completed" && request.InteractionMode == "execute"
        && item.SelectedModel is { } model)
      {
        var review = _executionSession?.CreateReview();
        _completionReports.Register(new CompletionCheckContext(requestId,
          request.BrowserSessionId ?? string.Empty, request.Message,
          answer.ToString() + item.ResponseTail, model,
          UsageContext(model, UsageModelRoles.Summary, "execution-completion-report") with { InferenceObserver = null },
          review is null ? [] : [review], null));
        yield return item with { CompletionCheckId = requestId };
      }
      else if (isChat && item.Type is not "reasoning.delta" and not "response.delta")
      {
        chatModel = item.SelectedModel ?? chatModel;
        if (item.Type == "chat.workspace-read-completed") readCount++;
        if (item.Type == "web.search-completed") searchCount++;
        if (item.Type is "chat.workspace-read-failed" or "chat.workspace-read-rejected" or "web.search-failed") toolFailures++;
        if (item.Type == "browser.action-rejected") toolFailures++;
        if (item.LocalAction?.Tool == AgenticRouter.Api.Browser.AgentBrowserService.ToolName)
        {
          if (item.Type == "action.completed") browserActions++;
          if (item.Type is "action.failed" or "action.rejected") toolFailures++;
        }
        CurrentChatSummary = new ChatTurnSummary(
          item.Type == "response.completed" ? "completed" : "running", chatModel,
          readCount, searchCount, toolFailures, chatClock.ElapsedMilliseconds, chatMetrics, browserActions);
        yield return item with
        {
          ChatSummary = CurrentChatSummary
        };
      }
      else yield return item;
    }
  }

  public IAsyncEnumerable<ChatStreamEvent> RunAsync(
    ChatRequest request,
    string requestId,
    ExecutionSpecialistTurnInvocation invocation,
    CancellationToken cancellationToken
  )
  {
    ArgumentNullException.ThrowIfNull(invocation);
    return StreamCoreAsync(
      request,
      requestId,
      invocation,
      cancellationToken
    );
  }

  private async IAsyncEnumerable<ChatStreamEvent> StreamUnroutedCoreAsync(
    ChatRequest request,
    string requestId,
    ExecutionSpecialistTurnInvocation invocation,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    using var admission = _requestTracker.Enqueue();
    var settings = invocation.Role == ExecutionContextRole.Direct
      ? await _settingsStore.GetAsync(cancellationToken)
      : GetRunPreflight()?.Settings
        ?? await _settingsStore.GetAsync(cancellationToken);
    var warningAfter = TimeSpan.FromSeconds(
      settings.Runtime.GenerationTimeoutSeconds
    );
    _chatResponseBudget = request.InteractionMode == "chat"
      ? new HostChatResponseBudget(settings.Runtime.ChatConclusionAfterSeconds, settings.Runtime.ChatResponseTimeoutSeconds)
      : null;
    using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(
      cancellationToken
    );
    await foreach (var streamEvent in AddSlowRequestWarningsAsync(
      StreamRequestAsync(
        request,
        requestId,
        invocation,
        admission,
        requestLifetime.Token
      ),
      request,
      requestId,
      warningAfter,
      requestLifetime,
      invocation.Role,
      cancellationToken
    ))
    {
      yield return streamEvent;
    }
  }

  private async IAsyncEnumerable<ChatStreamEvent> StreamRequestAsync(
    ChatRequest request,
    string requestId,
    ExecutionSpecialistTurnInvocation invocation,
    ModelRequestTracker.Request admission,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    var stopwatch = Stopwatch.StartNew();
    _contextRecoveryBudget = invocation.ContextRecoveryBudget;
    _trace.Link("turnId", requestId);
    var preflightTimer = Stopwatch.StartNew();
    var runPreflight = invocation.Role == ExecutionContextRole.Direct
      ? null
      : GetRunPreflight();
    var cachedPreflight = invocation.Role == ExecutionContextRole.Direct
      ? null
      : GetRoutePreflight(invocation, request);

    try
    {
      yield return Event(
        requestId,
        "request.received",
        $"Request {requestId} received.",
        stopwatch
      );

      ValidateInteractionMode(
        request
      );
      ValidateDiagnosticTraceReference(
        request
      );
      var settings = runPreflight?.Settings
        ?? await _settingsStore.GetAsync(cancellationToken);
      var benchmarkContext = _benchmarkContexts.Current;
      _usageModelRoleOverride = benchmarkContext is null
        ? null
        : UsageModelRoles.Benchmark;
      _usageRuntimeContextTokens = benchmarkContext?.ContextTokens;
      _contextWindowOverride = null;
      _minimumKeepAliveSeconds = request.MinimumKeepAliveSeconds;
      var isAuto = string.IsNullOrWhiteSpace(
        request.Model
      ) || string.Equals(
        request.Model,
        "auto",
        StringComparison.OrdinalIgnoreCase
      );
      var baseUri = runPreflight?.BaseUri ?? new Uri(
        settings.OllamaUrl,
        UriKind.Absolute
      );

      yield return Event(
        requestId,
        "settings.loaded",
        "Settings loaded.",
        stopwatch
      );
      yield return Event(
        requestId,
        "ollama.models-query-started",
        "Checking installed Ollama models.",
        stopwatch
      );

      var models = runPreflight?.Models
        ?? await GetModelsAsync(baseUri, cancellationToken);
      AutoModelHarnessRoutingResult? autoModelHarnessRoute = null;
      var usageWorkspace = runPreflight is null
        ? await _workspaceProfiles.GetActiveDataAsync(cancellationToken)
        : null;
      if (usageWorkspace is not null) settings = usageWorkspace.ApplyTo(settings);
      _usageWorkspaceId = runPreflight?.WorkspaceId ?? usageWorkspace?.Id;
      _usageConversationId = request.ConversationSessionId;
      _usageTurnId = requestId;
      _usageModelRevisions = models.ToDictionary(
        model => model.Name,
        model => model.Digest,
        StringComparer.OrdinalIgnoreCase
      );
      var routedIntention = _intentionRouter.Route(invocation.InferenceObjective is { } inferenceObjective
        ? request with { Message = inferenceObjective }
        : request);
      var intention = routedIntention.Decision.Intention;
      yield return Event(requestId,
        request.Specialist is null ? "specialist.auto-selected" : "specialist.fixed-selected",
        routedIntention.Decision.Reason, stopwatch, null, intention);
      var selectedModel = request.Model.Trim();
      var selectedModelRole = UsageModelRoles.Primary;
      var images = _imageValidator.Validate(
        request.Images
      );

      if (
        cachedPreflight is not null
        && (
          !string.Equals(
            cachedPreflight.Model,
            selectedModel,
            StringComparison.OrdinalIgnoreCase
          )
          || !string.Equals(
            cachedPreflight.HarnessDefinition.Id,
            request.Harness,
            StringComparison.OrdinalIgnoreCase
          )
        )
      )
      {
        throw new ChatStageException(
          "supervision-preflight-drift",
          "The supervised turn diverged from its prepared model or harness route.",
          "Immutable supervision preflight state cannot be reused for a different model or harness.",
          selectedModel,
          null,
          409,
          false
        );
      }

      if (!isAuto)
      {
        var explicitReference = ProviderModelReference.Parse(selectedModel);
        var explicitHarness = GetHarnessDefinition(request.Harness);
        if (
          string.Equals(request.InteractionMode, "execute", StringComparison.Ordinal)
          && explicitHarness.SupportedProviders is { Count: > 0 }
          && !explicitHarness.SupportedProviders.Contains(
            explicitReference.ProviderId,
            StringComparer.OrdinalIgnoreCase
          )
        )
        {
          throw new ChatStageException(
            $"{explicitHarness.Id}-provider-unsupported",
            HarnessProviderUnsupportedMessage(explicitHarness),
            $"Selected provider '{explicitReference.ProviderId}' is outside the {explicitHarness.Id} harness scope.",
            selectedModel,
            null,
            400,
            false,
            provider: explicitReference.ProviderId
          );
        }

        yield return Event(
          requestId,
          "model.explicit-selected",
          "Manual model override.",
          stopwatch,
          selectedModel
        );
        yield return Event(
          requestId,
          "router.bypassed",
          "Router bypassed.",
          stopwatch,
          selectedModel
        );

        if (!ContainsModel(
          models,
          selectedModel
        ))
        {
          throw new ChatStageException(
            "target-model-resolution",
            $"The target model '{selectedModel}' is not installed in Ollama.",
            "The explicit target model was not present in the /api/tags response.",
            selectedModel,
            null,
            400,
            true,
            details: new Dictionary<string, string?>
            {
              ["selectionMode"] = "manual",
              ["installedModelAvailability"] = "unavailable"
            }
          );
        }
      }
      else
      {
        yield return Event(
          requestId,
          request.Specialist is null ? "router.auto-enabled" : "router.specialist-fixed",
          request.Specialist is null ? "Auto routing enabled." : "Using the user-selected specialist with automatic model selection.",
          stopwatch
        );
        yield return Event(
          requestId,
          "router.classification-started",
          request.Specialist is null
            ? $"Classifying request intention with {IntentionRouter.RouterVersion}."
            : "Resolving the user-selected specialist.",
          stopwatch
        );
        var routing = routedIntention ?? _intentionRouter.Route(request);
        intention = routing.Decision.Intention;
        yield return Event(
          requestId,
          "router.classified",
          $"Intent: {intention}. Rule: {routing.RuleId}.",
          stopwatch,
          null,
          intention
        );
        yield return Event(
          requestId,
          "router.reason",
          routing.Decision.Reason,
          stopwatch,
          null,
          intention
        );

        yield return Event(
          requestId,
          "target.configuration",
          $"Target configuration: {intention}.",
          stopwatch,
          null,
          intention
        );
        var resolution = _modelResolver.Resolve(
          settings,
          intention,
          models
        );

        foreach (var attempt in resolution.Attempts.Where(
          attempt => !attempt.Installed
        ))
        {
          yield return Event(
            requestId,
            "target.model-fallback",
            $"{attempt.Source} model '{attempt.ResolvedModel}' is unavailable; trying next configured fallback.",
            stopwatch,
            attempt.ResolvedModel,
            intention
          );
        }

        if (resolution.Model is null)
        {
          var intentionSettings = settings.Intentions[intention];
          throw new ChatStageException(
            "target-model-resolution",
            $"No installed model could be resolved for '{intention}'.",
            "The configured primary, fallback, and global default models were unavailable.",
            null,
            intention,
            400,
            true,
            details: new Dictionary<string, string?>
            {
              ["requestedIntention"] = intention,
              ["configuredPrimaryModel"] = intentionSettings.Model,
              ["configuredFallbackModel"] = intentionSettings.FallbackModel,
              ["globalDefaultModel"] = settings.DefaultModel,
              ["installedModelAvailability"] = string.Join(
                ", ",
                models.Select(
                  model => model.Name
                )
              )
            }
          );
        }

        selectedModel = resolution.Model;
        selectedModelRole = resolution.Attempts.LastOrDefault(
          attempt => attempt.Installed
        )?.Source == "intention fallback"
          ? UsageModelRoles.Fallback
          : UsageModelRoles.Primary;
      }

      // Model selection accepts case-insensitive input. Use the installed name
      // consistently for exact affinity, runtime profile and residency lookups.
      if (ProviderModelReference.Parse(selectedModel).IsLocal)
        selectedModel = models.First(model =>
          string.Equals(model.Name, selectedModel, StringComparison.OrdinalIgnoreCase)).Name;
      var inheritedGpu = invocation.Gpu ?? benchmarkContext?.Gpu ?? (isAuto
        ? settings.Intentions[intention].Gpu
        : settings.DefaultGpu);
      try
      {
        _usageGpu = (await _modelGpuAffinities.ResolveAsync(
          settings,
          selectedModel,
          inheritedGpu,
          cancellationToken
        )).GpuSelection;
      }
      catch (ModelGpuAffinityException exception)
      {
        throw new ChatStageException(
          "gpu-affinity-resolution",
          exception.Message,
          exception.Message,
          selectedModel,
          intention,
          409,
          true,
          exception
        );
      }

      if (request.AutoModelHarness)
      {
        autoModelHarnessRoute = await _autoModelHarnessRouter.RouteAsync(
          request.ConversationSessionId ?? requestId,
          request.Message,
          selectedModel,
          models,
          cancellationToken
        );
        if (
          autoModelHarnessRoute.Status != AutoModelHarnessRoutingStatusIds.Selected
          || autoModelHarnessRoute.SelectedCandidate is null
        )
        {
          yield return Event(
            requestId,
            "router.model-harness-insufficient",
            $"Auto harness selection failed: {autoModelHarnessRoute.Reason} Choose a harness manually.",
            stopwatch,
            selectedModel,
            autoModelHarnessRoute.TaskCategory
          );
          throw new ChatStageException(
            "auto-model-harness-routing",
            "Auto harness selection could not resolve an available harness.",
            autoModelHarnessRoute.Reason,
            selectedModel,
            autoModelHarnessRoute.TaskCategory,
            409,
            true
          );
        }

        var selectedRoute = autoModelHarnessRoute.SelectedCandidate;
        request = request with
        {
          Harness = selectedRoute.Harness
        };
        yield return Event(
          requestId,
          autoModelHarnessRoute.Fallback
            ? "router.model-harness-fallback"
            : "router.model-harness-selected",
          $"Auto selected: {selectedModel} × {HarnessLabel(GetHarnessDefinition(selectedRoute.Harness))}. Reason: {autoModelHarnessRoute.Reason} Confidence: {selectedRoute.Confidence}."
            + (autoModelHarnessRoute.Fallback
              ? $" Fallback: {autoModelHarnessRoute.FallbackReason}"
              : string.Empty),
          stopwatch,
          selectedModel,
          autoModelHarnessRoute.TaskCategory
        );
      }

      yield return Event(
        requestId,
        "target.model-resolved",
        $"Target model: {selectedModel}.",
        stopwatch,
        selectedModel,
        isAuto
          ? intention
          : null
      );
      var localProvider = ProviderModelReference.Parse(selectedModel);
      if (localProvider.UsesManagedLocalProvider)
      {
        if (localProvider.ProviderId == ModelProviderIds.Strata
          && request.InteractionMode == "execute" && request.Harness != HarnessIds.Native)
          throw new ChatStageException("harness-provider-unsupported",
            $"{ModelProviderIds.DisplayName(localProvider.ProviderId)} currently uses the Native harness in Agentic Router.",
            "The selected harness has no validated bridge for this provider.", selectedModel, intention, 409, true,
            provider: localProvider.ProviderId);
        if (localProvider.ProviderId == ModelProviderIds.Strata)
        {
          try { await _strataRuntime.PrepareCapabilitiesAsync(localProvider, cancellationToken); }
          catch (OllamaProviderException failure) { throw ToChatException(failure, selectedModel, intention); }
        }
      }
      var capabilityResolution = cachedPreflight is null || localProvider.UsesManagedLocalProvider
        ? await ResolveTurnCapabilitiesAsync(
          baseUri,
          selectedModel,
          images.Count > 0,
          cancellationToken
        )
        : (
          Capabilities: cachedPreflight.Capabilities,
          Warning: cachedPreflight.CapabilityWarning
        );
      var capabilities = capabilityResolution.Capabilities;
      var externalHarness = string.Equals(
          request.InteractionMode,
          "execute",
          StringComparison.Ordinal
        )
        && !string.Equals(
          request.Harness,
          HarnessIds.Native,
          StringComparison.OrdinalIgnoreCase
        );
      var selectedHarnessDefinition = externalHarness
        ? GetHarnessDefinition(request.Harness)
        : null;
      var harnessNativeWebSearch = selectedHarnessDefinition?.Capabilities.SupportsNativeWebSearch
        ?? false;
      capabilities = await WebSearchCapability.ForRouteAsync(capabilities,
        request.InteractionMode == "execute", selectedHarnessDefinition, _webSearch, cancellationToken);
      request = request with
      {
        WebSearchEnabled = capabilities.WebSearch
      };

      if (capabilityResolution.Warning is not null)
      {
        yield return Event(
          requestId,
          "target.capabilities-unverified",
          "Optional capabilities could not be verified; continuing with conservative text-only capability state.",
          stopwatch,
          selectedModel,
          isAuto
            ? intention
            : null
        );
      }

      ValidateRequestedCapabilities(
        request,
        selectedModel,
        capabilities,
        images
      );
      var requestedWindow = request.ContextWindowOverrideTokens;
      var overrideLimits = capabilities.ContextOverrideLimits;
      if (requestedWindow is int fixedOverride && capabilities.Source == "seppia-http-catalog")
      {
        if (fixedOverride != capabilities.ContextTokens || isAuto || request.AutoModelHarness || request.Model != selectedModel)
          throw new ChatStageException("context-override-unavailable",
            "The Seppia server controls its context window.", "Remove the saved override or use the server's fixed window.",
            selectedModel, intention, 400, true);
        request = request with { ContextWindowOverrideTokens = null };
        requestedWindow = null;
      }
      if (requestedWindow is int window)
      {
        if (overrideLimits is null || isAuto || request.AutoModelHarness || request.Model != selectedModel)
          throw new ChatStageException("context-override-unavailable",
            "Select a model and harness that support a context window override.", "The selected route cannot apply the requested window.",
            selectedModel, intention, 400, true);
        if (!overrideLimits.Includes(window) || window <= settings.Context.ReservedResponseTokens)
          throw new ChatStageException("context-override-out-of-range",
            $"Enter a context window between {overrideLimits.MinimumTokens} and {overrideLimits.MaximumTokens} tokens, above the {settings.Context.ReservedResponseTokens}-token response reserve.",
            $"Requested window: {window} tokens.", selectedModel, intention, 400, true);
        _contextWindowOverride = (selectedModel, window);
      }
      var generationProfile = ProviderGenerationProfiles.Resolve(
        settings.InferenceProfiles,
        intention,
        request.InteractionMode,
        string.Equals(request.InteractionMode, "execute", StringComparison.Ordinal)
          && invocation.Role == ExecutionContextRole.Supervisor,
        requestThinkingOverride: request.Thinking,
        requestSeedOverride: benchmarkContext?.Seed ?? request.Seed
      );
      var webSource = WebSearchCapability.Source(capabilities, harnessNativeWebSearch);
      var chatOptions = new ProviderChatOptions(
        request.WebSearchEnabled && webSource == "provider-native",
        images,
        GenerationProfile: generationProfile
      );
      if (string.Equals(request.InteractionMode, "chat", StringComparison.Ordinal))
      {
        yield return InferenceProfileEvent(
          requestId, stopwatch, selectedModel, intention,
          chatOptions.EffectiveGenerationProfile,
          capabilities.AdapterGenerationParameters,
          capabilities.ThinkingModes
        );
      }
      yield return Event(
        requestId,
        "target.capabilities-resolved",
        $"Capabilities from {capabilities.Source}: "
          + string.Join(
            ", ",
            CapabilityLabels(
              capabilities
            )
          )
          + ".",
        stopwatch,
        selectedModel,
        isAuto
          ? intention
          : null
      );

      if (request.WebSearchEnabled)
      {
        yield return Event(
          requestId,
          "web.search-available",
          webSource switch
          {
            "harness-native" => $"Search uses the native web tool of {selectedHarnessDefinition!.DisplayName}.",
            "provider-native" => "Search uses the model provider's native web tool.",
            _ => "Search uses the Agentic Router Host web_search tool."
          },
          stopwatch,
          selectedModel,
          isAuto
            ? intention
            : null
        );
      }

      if (images.Count > 0)
      {
        yield return Event(
          requestId,
          "image.attachments-validated",
          $"{images.Count} image attachment(s), {images.Sum(image => image.Bytes.LongLength)} bytes, validated for {selectedModel}.",
          stopwatch,
          selectedModel,
          isAuto
            ? intention
            : null
        );
      }
      yield return Event(
        requestId,
        "ollama.connection-started",
        $"Connecting to Ollama for target model {selectedModel}.",
        stopwatch,
        selectedModel,
        isAuto
          ? intention
          : null
      );

      var knowledge = invocation.Role == ExecutionContextRole.Supervisor
        ? KnowledgeContextResult.Disabled()
        : await _knowledgeContext.RetrieveAsync(
          request.Message,
          cancellationToken
        );
      if (knowledge.State != "disabled")
      {
        yield return Event(
          requestId,
          knowledge.State switch
          {
            "retrieved" => "knowledge.context-retrieved",
            "empty" => "knowledge.context-empty",
            _ => "knowledge.retrieval-failed"
          },
          knowledge.State switch
          {
            "retrieved" => $"Retrieved {knowledge.ChunkCount} relevant chunk(s) from {knowledge.LibraryCount} project knowledge librar{(knowledge.LibraryCount == 1 ? "y" : "ies")}.",
            "empty" => knowledge.Diagnostic
              ?? "The selected project knowledge libraries returned no relevant chunks.",
            _ => $"Project knowledge was not injected: {knowledge.Diagnostic ?? "retrieval failed"}"
          },
          stopwatch,
          selectedModel,
          isAuto
            ? intention
            : null
        );
      }

      var contextSettings = requestedWindow is int contextOverride
        ? settings with { Context = settings.Context with { DefaultContextTokens = contextOverride, ProviderContextTokens = contextOverride } }
        : settings;
      OllamaContextResolution? selectedRuntime = null;
      if (ProviderModelReference.Parse(selectedModel).ProviderId == ModelProviderIds.OllamaLocal)
      {
        selectedRuntime = OllamaRuntimeProfileResolver.Resolve(settings, selectedModel,
          models.FirstOrDefault(model => model.Name == selectedModel)?.Digest,
          _usageModelRoleOverride ?? selectedModelRole, capabilities.ContextTokens, 0,
          settings.Context.ReservedResponseTokens,
          generationProfile.MaximumContextTokens, generationProfile.MaximumOutputTokens,
          execution: request.InteractionMode == "execute",
          benchmarkContextOverride: _usageRuntimeContextTokens);
        contextSettings = settings with
        {
          Context = settings.Context with
          {
            DefaultContextTokens = selectedRuntime.MaximumContextTokens,
            ReservedResponseTokens = selectedRuntime.OutputTokenLimit
          }
        };
      }
      var context = _contextBuilder.Build(
        request,
        contextSettings,
        intention,
        string.Join("\n\n", new[] { knowledge.Context, _toolWindow?.Instructions }.Where(value => !string.IsNullOrWhiteSpace(value))),
        requestedWindow ?? capabilities.ContextTokens
      );
      ContextUsageView UsageForRequest(ProviderTokenUsage? usage, OllamaContextResolution? runtime)
      {
        var view = requestedWindow is int overriddenWindow
          ? CreateContextUsage(context, capabilities with { ContextTokens = overriddenWindow }, contextSettings, usage)
          : CreateContextUsage(context, capabilities, settings, usage);
        return requestedWindow is null
          ? WithRuntimeContextUsage(view, runtime)
          : view with { RequestedContextTokens = requestedWindow, ModelMaximumContextTokens = overrideLimits!.MaximumTokens };
      }
      ContextUsageView? contextUsage = null;
      if (!string.Equals(
        request.InteractionMode,
        "execute",
        StringComparison.Ordinal
      ))
      {
        contextUsage = UsageForRequest(null, selectedRuntime);
        yield return new ChatStreamEvent(
          requestId,
          "context.usage",
          DateTimeOffset.UtcNow,
          null,
          null,
          selectedModel,
          isAuto
            ? intention
            : null,
          stopwatch.ElapsedMilliseconds,
          null,
          null,
          ContextUsage: contextUsage
        );
      }

      if (context.OmittedMessages > 0)
      {
        yield return Event(
          requestId,
          "context.trimmed",
          $"Conversation context trimmed: {context.OmittedMessages} older messages omitted.",
          stopwatch,
          selectedModel,
          isAuto
            ? intention
            : null
        );
      }

      // A replacement must cancel the same browser's old Execute before waiting
      // on admission. Resolve the request and validate the workspace first.
      if (invocation.Role == ExecutionContextRole.Direct && request.InteractionMode == "execute"
        && request.BrowserSessionId is { } browserSessionId
        && _executionSessions.GetActive(browserSessionId) is { IsActive: true } previous
        && (await _workspace.GetStatusAsync(cancellationToken)).Valid)
      {
        previous.Complete("cancelled", "A newer Execute request replaced this browser session.");
      }
      var selectedReference = ProviderModelReference.Parse(selectedModel);
      OllamaEndpointResolution? target = null;
      DirectModelSelection? directSelection = null;
      int? managedContextTokens = null;
      if (selectedReference.IsLocal)
      {
        var digest = _usageModelRevisions.GetValueOrDefault(selectedModel);
        target = _managedOllamaServers.Plan(baseUri, _usageGpu, settings.DefaultGpu,
          ModelRuntimePerformance.ResolveKvCacheType(settings, selectedModel, digest));
        var execution = request.InteractionMode == "execute";
        OllamaContextResolution runtime;
        try
        {
          runtime = OllamaRuntimeProfileResolver.Resolve(settings, selectedModel, digest,
            _usageModelRoleOverride ?? selectedModelRole, capabilities.ContextTokens,
            context.EstimatedInputTokens, settings.Context.ReservedResponseTokens,
            execution ? null : generationProfile.MaximumContextTokens,
            execution ? null : generationProfile.MaximumOutputTokens, execution, _usageRuntimeContextTokens);
        }
        catch (OllamaRuntimeProfileException exception)
        {
          var error = exception.Error;
          await _usageRecorder.RecordAsync(new UsageRecordRequest(
            UsageContext(selectedModel, selectedModelRole, "runtime-preflight"), ModelProviderIds.OllamaLocal,
            selectedModel, 0, UsageStatuses.Failure, null, 0, 0, ErrorCode: error.Code, ErrorStage: error.Stage,
            EstimatedInputContextTokens: error.EstimatedInputTokens, ReservedOutputTokens: error.ReservedOutputTokens,
            RequiredContextTokens: error.RequiredContextTokens, MaximumContextTokens: error.MaximumContextTokens,
            EffectiveContextTokens: error.EffectiveContextTokens), CancellationToken.None);
          throw;
        }
        managedContextTokens = externalHarness || !execution
          ? _usageRuntimeContextTokens ?? runtime.EffectiveContextTokens
          : runtime.EffectiveContextTokens;
        if (invocation.Role == ExecutionContextRole.Direct)
          directSelection = new(target, selectedReference.ModelId, digest, managedContextTokens.Value, runtime.Performance);
      }
      else if (selectedReference.UsesManagedLocalProvider && invocation.Role == ExecutionContextRole.Direct)
      {
        var endpoint = selectedReference.ProviderId == ModelProviderIds.Seppia
          ? (await _seppia.ResolveAsync(selectedReference, cancellationToken)).Endpoint
          : await _strataRuntime.PlanEndpointAsync(selectedReference, cancellationToken);
        directSelection = new(new(endpoint, null, false, null, null), selectedReference.ModelId,
          _usageModelRevisions.GetValueOrDefault(selectedModel), requestedWindow ?? capabilities.ContextTokens ?? 0, null, selectedReference.ProviderId);
      }
      // Auto cloud routes can take over a local model on fallback.
      var exclusive = invocation.Role == ExecutionContextRole.Direct && isAuto && !selectedReference.IsLocalInference;
      if (admission.WouldWait(exclusive, directSelection))
        yield return Event(requestId, "runtime.model-switch-waiting",
          "Waiting for compatible model capacity.", stopwatch);
      var prepareResidency = await admission.AdmitAsync(exclusive, directSelection, cancellationToken);
      if (target is not null)
      {
        if (prepareResidency)
        {
          if ((!target.Managed || _managedOllamaServers.GetActiveServers().Any(server => server.Endpoint == target.Endpoint))
            && (await _ollamaClient.GetRunningModelsAsync(target.Endpoint, cancellationToken))
              .Any(model => model.Name == selectedReference.ModelId && model.ContextLength == managedContextTokens))
          {
            yield return Event(requestId, "runtime.model-resident",
              $"{selectedReference.ModelId} is already resident at the selected endpoint.", stopwatch, selectedModel, intention);
          }
          admission.FinishPreparation();
        }
        else if (directSelection is not null)
          yield return Event(requestId, "runtime.model-shared",
            $"Sharing the active model selection for {selectedModel}.", stopwatch, selectedModel, intention);
      }

      IReadOnlyList<ChatMessage> messages = context.Messages;

      if (string.Equals(
        request.InteractionMode,
        "execute",
        StringComparison.Ordinal
      ))
      {
        yield return Event(
          requestId,
          "interaction.execute",
          $"Execute mode enabled with {request.ApprovalPolicy} approval policy.",
          stopwatch,
          selectedModel,
          intention
        );
        var workspace = await _workspace.GetStatusAsync(cancellationToken);

        if (!workspace.Valid || workspace.Path is null)
        {
          yield return Event(
            requestId,
            "action.validation-error",
            workspace.Diagnostic
              ?? "Configure a valid trusted workspace before using Execute mode.",
            stopwatch,
            selectedModel,
            intention
          );
          throw new ChatStageException(
            "trusted-workspace",
            "Configure a valid trusted workspace before using Execute mode.",
            workspace.Diagnostic ?? "No valid trusted workspace is configured.",
            selectedModel,
            intention,
            400,
            true
          );
        }
        if (
          runPreflight is not null
          && !string.Equals(
            runPreflight.Workspace.Path,
            workspace.Path,
            StringComparison.OrdinalIgnoreCase
          )
        )
        {
          throw new ChatStageException(
            "supervision-workspace-drift",
            "The active trusted workspace changed during supervised execution.",
            "Immutable supervision workspace identity cannot be reused after the active trusted root changes.",
            selectedModel,
            intention,
            409,
            false
          );
        }

        yield return Event(
          requestId,
          "workspace.validated",
          $"Trusted workspace: {workspace.Path}.",
          stopwatch,
          selectedModel,
          intention
        );
        yield return Event(
          requestId,
          "project-profile-loading",
          "Loading the bounded project profile.",
          stopwatch,
          selectedModel,
          intention
        );
        _latency.Mark("project-awareness-start");
        var projectAwarenessStarted = Stopwatch.GetTimestamp();
        var project = runPreflight is null
          ? await _projectAwareness.GetAsync(false, cancellationToken)
          : await _projectAwareness.RefreshRepositoryAsync(
            runPreflight.Project,
            cancellationToken
          );
        _latency.Mark(
          "project-awareness-end",
          (long)Stopwatch.GetElapsedTime(projectAwarenessStarted).TotalMilliseconds
        );
        var rootInstructions = runPreflight?.RootInstructions
          ?? await _repositoryInstructions.ResolveAsync(null, cancellationToken);
        _executionSession = _executionSessions.Begin(
          request.BrowserSessionId
            ?? throw new ChatStageException(
              "execution-session",
              "Execute mode requires a browser session identifier.",
              "The browserSessionId request field was missing.",
              selectedModel,
              intention,
              400,
              true
            ),
          requestId,
          request.Message,
          request.ApprovalPolicy,
          workspace.Path,
          request.WorkspaceId,
          selectedModel,
          selectedModel,
          "resolving",
          settings.Execution
        );
        if (invocation.RetainedSearchEvidence is { Count: > 0 } previousSearches)
          _executionSession.RecordSearchEvidence(previousSearches);
        _executionSession.AuthorizeDiagnosticTrace(
          request.DiagnosticTraceId
        );
        _executionSession.AttachProject(
          project
        );
        if (
          autoModelHarnessRoute?.SelectedCandidate is
            BenchmarkRecommendationCandidate routedCandidate
        )
        {
          _executionSession.RecordRoutingEvidence(
            new ExecutionRoutingEvidence(
              autoModelHarnessRoute.RouterVersion,
              autoModelHarnessRoute.TaskCategory,
              autoModelHarnessRoute.RecommendationId,
              autoModelHarnessRoute.RecommendationVersion,
              autoModelHarnessRoute.ScoringProfile.Id,
              autoModelHarnessRoute.ScoringProfile.Version,
              routedCandidate.Model,
              routedCandidate.Harness,
              routedCandidate.Confidence,
              autoModelHarnessRoute.Reason,
              autoModelHarnessRoute.Fallback,
              autoModelHarnessRoute.FallbackReason,
              routedCandidate.Evidence.Select(evidence => evidence.RunId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
              autoModelHarnessRoute.SelectionBasis
            )
          );
        }
        _executionSession.ApplyInstructions(
          rootInstructions
        );
        var activeValidationProfile = runPreflight is null
          ? usageWorkspace?.ValidationProfile
          : runPreflight.ValidationProfile;
        _executionSession.SelectValidationProfile(
          activeValidationProfile
        );
        var executionToolScope = invocation.ToolScopeOverride
          ?? ExecutionTurnToolPolicy.Resolve(
            invocation.ToolPolicyObjective ?? request.Message,
            activeValidationProfile is not null,
            request.WebSearchEnabled && capabilities.ApplicationWebSearch,
            !string.IsNullOrWhiteSpace(request.DiagnosticTraceId)
          );
        executionToolScope = executionToolScope with
        {
          AvailableTools = executionToolScope.AvailableTools
            .Where(tool => !string.Equals(
              tool,
              WebSearchCapability.ToolName,
              StringComparison.OrdinalIgnoreCase
            ) && (benchmarkContext is null
              || tool is not "download_file" and not "download_files"))
            .Concat(
              request.WebSearchEnabled && capabilities.ApplicationWebSearch
                ? [WebSearchCapability.ToolName]
                : []
            )
            .Concat(_toolWindow is null || invocation.Role == ExecutionContextRole.Supervisor ? [] : new[] { ToolWindowTurn.ToolName })
            .Concat(!HasBrowserTool || invocation.Role == ExecutionContextRole.Supervisor ? [] : new[] { AgenticRouter.Api.Browser.AgentBrowserService.ToolName })
            .ToArray()
        };
        var hostCapabilities = HostCapabilityProfile.Create(
          executionToolScope,
          request.ApprovalPolicy
        );
        yield return Event(
          requestId,
          "execution.session-started",
          $"Execution session {_executionSession.Id} started.",
          stopwatch,
          selectedModel,
          intention
        );
        yield return Event(
          requestId,
          project.Status == "partial"
            ? "project-profile-partial"
            : "project-profile-loaded",
          $"Project profile: {project.DisplayName ?? "workspace"} · "
            + $"{string.Join(", ", project.ProjectTypes.DefaultIfEmpty("no project type"))}.",
          stopwatch,
          selectedModel,
          intention
        );
        yield return Event(
          requestId,
          "baseline-captured",
          project.Repository.IsGitRepository
            ? $"Git baseline captured on {project.Repository.Branch ?? "detached branch"} with "
              + $"{project.Repository.DirtyPaths.Count} pre-existing dirty paths."
            : "Workspace baseline captured; Git repository was not detected.",
          stopwatch,
          selectedModel,
          intention
        );
        yield return Event(
          requestId,
          "execution-tool-scope-resolved",
          $"Host made {executionToolScope.AvailableTools.Count} policy-available action tools discoverable. "
            + (
              executionToolScope.ProcessExecutionAllowed
                ? "Structured process execution is available but not implied."
                : "Process execution is unavailable for this turn."
            )
            + (
              executionToolScope.ManualValidationRequested
                ? " Validation remains manual as requested."
                : string.Empty
            ),
          stopwatch,
          selectedModel,
          intention
        );

        if (project.Repository.DirtyPaths.Count > 0)
        {
          yield return Event(
            requestId,
            "preexisting-change-detected",
            $"Pre-existing changed paths: {string.Join(", ", project.Repository.DirtyPaths)}.",
            stopwatch,
            selectedModel,
            intention
          );
        }

        if (rootInstructions.AppliedFiles.Count > 0)
        {
          yield return Event(
            requestId,
            "repository-instructions-loaded",
            $"Repository instructions loaded: {string.Join(", ", rootInstructions.AppliedFiles)}.",
            stopwatch,
            selectedModel,
            intention
          );
        }

        var harnessDefinition = cachedPreflight?.HarnessDefinition
          ?? GetHarnessDefinition(request.Harness);
        yield return InferenceProfileEvent(
          requestId, stopwatch, selectedModel, intention,
          chatOptions.EffectiveGenerationProfile,
          harnessDefinition.Id == HarnessIds.Native
            ? capabilities.AdapterGenerationParameters
            : ["maximumContextTokens"],
          harnessDefinition.Id == HarnessIds.Native ? capabilities.ThinkingModes : null
        );
        _latency.SetHarness(harnessDefinition.Id);
        var harness = cachedPreflight?.Harness;
        if (
          harness is null
          && !_harnesses.TryGetAdapter(harnessDefinition.Id, out harness)
        )
        {
          throw new ChatStageException(
            "harness-adapter-missing",
            $"{HarnessLabel(harnessDefinition)} is not executable.",
            $"No adapter is registered for harness '{harnessDefinition.Id}'.",
            selectedModel,
            intention,
            503,
            true
          );
        }

        if (cachedPreflight is null && invocation.Role != ExecutionContextRole.Direct)
        {
          _supervisedPreflights[invocation.Role] = new SupervisedPreflightCache(
            settings,
            baseUri,
            models,
            selectedModel,
            capabilities,
            capabilityResolution.Warning,
            workspace,
            project,
            rootInstructions,
            activeValidationProfile,
            harnessDefinition,
            harness,
            usageWorkspace?.Id
          );
        }
        preflightTimer.Stop();
        invocation.CapturePreflight?.Invoke(
          new ExecutionPreflightMeasurement(
            invocation.Role,
            preflightTimer.ElapsedMilliseconds,
            cachedPreflight is not null
          )
        );

        var requestedEffort = invocation.Role == ExecutionContextRole.Supervisor
          ? invocation.RequestedEffort
          : request.Thinking == ModelEffortLevels.None
            ? ModelEffortLevels.None
          : chatOptions.EffectiveGenerationProfile.Thinking is "low" or "medium" or "high" or "max"
            ? chatOptions.EffectiveGenerationProfile.Thinking
            : null;
        if (requestedEffort is not null)
        {
          yield return Event(requestId, "execution-effort-requested",
            $"Requested {requestedEffort} effort for this {invocation.Role.ToString().ToLowerInvariant()} turn from "
              + (invocation.Role == ExecutionContextRole.Supervisor ? "Supervisor phase settings."
                : request.Thinking is not null ? "the turn Thinking selection." : $"inference profile {generationProfile.Id}."),
            stopwatch, selectedModel, intention);
        }

        if (harnessDefinition.Id == HarnessIds.Native)
        {
          await foreach (var startupEvent in PrepareManagedOllamaAsync(
            requestId, selectedModel, intention, baseUri, settings,
            managedContextTokens,
            stopwatch, cancellationToken
          ))
          {
            yield return startupEvent;
          }
        }

        var execution = new AgentHarnessExecution<ChatStreamEvent>(
          nativeCancellationToken => ExecuteNativeHarnessSelectionAsync(
            request,
            requestId,
            selectedModel,
            intention,
            baseUri,
            messages,
            chatOptions,
            models,
            capabilities,
            settings,
            context,
            project,
            rootInstructions,
            executionToolScope,
            contextUsage,
            isAuto,
            invocation.Role,
            invocation.AllowUserSteering,
            invocation.CaptureRoleResult,
            invocation.ActionJournal,
            requestedEffort,
            stopwatch,
            nativeCancellationToken
          ),
          (transport, externalCancellationToken) =>
            ExecuteExternalHarnessSelectionAsync(
              transport,
              harnessDefinition,
              request,
              images,
              requestId,
              selectedModel,
              intention,
              baseUri,
              workspace.Path,
              settings,
              selectedModelRole,
              capabilities,
              context,
              knowledge.Context,
              hostCapabilities,
              invocation.UseMinimalToolInventory,
              invocation,
              invocation.CaptureRoleResult,
              invocation.ActionJournal,
              requestedEffort,
              stopwatch,
              externalCancellationToken
            )
        );
        var contextTurn = new ExecutionContextTurnRequest<ChatStreamEvent>(
          invocation.ContextId ?? _executionSession.Id,
          invocation.Role,
          new ExecutionContextTurnRoute(
            selectedReference.ProviderId,
            selectedModel,
            harnessDefinition.Id,
            string.Equals(
              selectedReference.ProviderId,
              ModelProviderIds.OllamaLocal,
              StringComparison.OrdinalIgnoreCase
            )
              ? baseUri
              : null,
            workspace.Path
          ),
          request.Message,
          hostCapabilities,
          _executionSession,
          harness,
          execution
        );
        await foreach (var streamEvent in _contextTurns.RunAsync(
          contextTurn,
          cancellationToken
        ))
        {
          yield return streamEvent;
        }
        yield break;
      }
      else
      {
        yield return Event(
          requestId,
          "interaction.chat",
          "Chat mode active; trusted-workspace reads are available without approval and mutations remain disabled.",
          stopwatch,
          selectedModel,
          intention
        );
      }

      await foreach (var startupEvent in PrepareManagedOllamaAsync(
        requestId, selectedModel, intention, baseUri, settings,
        managedContextTokens, stopwatch, cancellationToken
      ))
      {
        yield return startupEvent;
      }

      using var chatSteering = new NativeSteeringTurn(requestId);
      using var chatSteeringRoute = (request.BrowserSessionId ?? request.ConversationSessionId) is { Length: > 0 } chatBrowser
        ? _steering.Register(chatBrowser, requestId, HarnessIds.Native, () => chatSteering.IsReady, chatSteering.SendAsync)
        : null;
      var progress = new GenerationProgress(contextUsage) { Steering = chatSteering };

      var useHostReadOnlyTools = capabilities.ApplicationWebSearch || (_toolWindow is not null || HasBrowserTool && capabilities.NativeTools || images.Count == 0)
        && (!capabilities.ProviderNativeWebSearch || capabilities.NativeWebSearchWithHostTools);
      await foreach (var streamEvent in !string.IsNullOrWhiteSpace(
        request.DiagnosticTraceId
      )
        ? StreamDiagnosticInvestigationAsync(
          baseUri,
          selectedModel,
          messages,
          request.DiagnosticTraceId,
          requestId,
          isAuto
            ? intention
            : null,
          stopwatch,
          progress,
          selectedModelRole,
          chatOptions,
          cancellationToken
        )
        : useHostReadOnlyTools
        ? StreamChatWithWorkspaceReadsAsync(
          request,
          baseUri,
          selectedModel,
          messages,
          models,
          capabilities,
          requestId,
          isAuto
            ? intention
            : null,
          stopwatch,
          progress,
          selectedModelRole,
          chatOptions,
          request.WebSearchEnabled && capabilities.ApplicationWebSearch,
          cancellationToken
        )
        : StreamAttemptAsync(
          baseUri,
          selectedModel,
          messages,
          requestId,
          isAuto
            ? intention
            : null,
          stopwatch,
          progress,
          selectedModelRole,
          chatOptions,
          cancellationToken
        ))
      {
        yield return streamEvent;
      }

      if (
        progress.Failure is RoutedProviderException cloudFailure
        && !progress.ReceivedFirstChunk
        && isAuto
        && CanUseLocalFallback(
          cloudFailure
        )
      )
      {
        var localFallback = ResolveLocalFallback(
          settings,
          intention,
          models
        );

        if (localFallback is not null)
        {
          var fallbackCapabilityResolution = await ResolveTurnCapabilitiesAsync(
            baseUri,
            localFallback,
            images.Count > 0,
            cancellationToken
          );
          var fallbackCapabilities = fallbackCapabilityResolution.Capabilities;
          capabilities = fallbackCapabilities;

          if (fallbackCapabilityResolution.Warning is not null)
          {
            yield return Event(
              requestId,
              "cloud.local-fallback-capabilities-unverified",
              $"Optional capabilities for local fallback {localFallback} could not be verified; using conservative text-only state.",
              stopwatch,
              localFallback,
              intention
            );
          }

          if (
            images.Count > 0
            && !fallbackCapabilities.Vision
          )
          {
            yield return Event(
              requestId,
              "cloud.local-fallback-incompatible",
              $"Local fallback {localFallback} is text-only; image attachments were not stripped.",
              stopwatch,
              localFallback,
              intention
            );
          }
          else
          {
            yield return Event(
              requestId,
              "cloud.local-fallback-started",
              $"{ModelProviderIds.DisplayName(cloudFailure.Provider)} could not complete the request "
                + $"({cloudFailure.Code}); switching once to Ollama Local · {localFallback}.",
              stopwatch,
              localFallback,
              intention
            );
            selectedModel = localFallback;
            selectedModelRole = UsageModelRoles.Fallback;
            progress.Failure = null;
            var fallbackChatOptions = new ProviderChatOptions(
              WebSearchCapability.Source(fallbackCapabilities, false) == "provider-native",
              images,
              GenerationProfile: chatOptions.GenerationProfile
            );
            var fallbackUsesHostReadOnlyTools = fallbackCapabilities.ApplicationWebSearch || images.Count == 0
              && (!fallbackCapabilities.ProviderNativeWebSearch || fallbackCapabilities.NativeWebSearchWithHostTools);

            await foreach (var streamEvent in !string.IsNullOrWhiteSpace(
              request.DiagnosticTraceId
            )
              ? StreamDiagnosticInvestigationAsync(
                baseUri,
                selectedModel,
                messages,
                request.DiagnosticTraceId,
                requestId,
                intention,
                stopwatch,
                progress,
                selectedModelRole,
                fallbackChatOptions,
                cancellationToken
              )
              : fallbackUsesHostReadOnlyTools
              ? StreamChatWithWorkspaceReadsAsync(
                request,
                baseUri,
                selectedModel,
                messages,
                models,
                fallbackCapabilities,
                requestId,
                intention,
                stopwatch,
                progress,
                selectedModelRole,
                fallbackChatOptions,
                fallbackCapabilities.ApplicationWebSearch,
                cancellationToken
              )
              : StreamAttemptAsync(
                baseUri,
                selectedModel,
                messages,
                requestId,
                intention,
                stopwatch,
                progress,
                selectedModelRole,
                fallbackChatOptions,
                cancellationToken
              ))
            {
              yield return streamEvent;
            }

            if (progress.Failure is null)
            {
              yield return Event(
                requestId,
                "cloud.local-fallback-completed",
                $"Ollama Local · {localFallback} completed the cloud fallback.",
                stopwatch,
                localFallback,
                intention
              );
            }
          }
        }
      }

      if (progress.Failure is not null)
      {
        throw ToChatException(
          progress.Failure,
          selectedModel,
          isAuto
            ? intention
            : null
        );
      }

      _executionSession?.Complete(
        _executionSession.HasWarnings
          ? "completed-with-warnings"
          : "completed"
      );
      var visibleAnswer = _executionSession is null
        ? progress.Answer.ToString()
        : string.Concat(
          progress.Answer,
          "\n\n---\n",
          CreateAuthoritativeStatus(
            _executionSession.CreateSummary().CompletionStatus
          )
        );
      var responseTail = _executionSession is null
        ? null
        : CreateAuthoritativeStatus(
          _executionSession.CreateSummary().CompletionStatus
        );
      contextUsage = UsageForRequest(progress.Usage, progress.ContextResolution);
      yield return new ChatStreamEvent(
        requestId,
        "response.completed",
        DateTimeOffset.UtcNow,
        $"Response completed in {stopwatch.ElapsedMilliseconds} ms.",
        null,
        selectedModel,
        isAuto
          ? intention
          : null,
        stopwatch.ElapsedMilliseconds,
        _markdownRenderer.Render(
          visibleAnswer
        ),
        null,
        null,
        _executionSession?.CreateSummary(),
        Citations: progress.Citations,
        ContextUsage: contextUsage,
        ResponseTail: responseTail,
        ResponseTailHtml: responseTail is null
          ? null
          : _markdownRenderer.Render(responseTail)
      );
    }
    finally
    {
      if (
        _executionSession?.IsActive == true
        && !(
          _applicationLifetime.ApplicationStopping.IsCancellationRequested
          && _executionSession.State == "awaiting-user-input"
        )
      )
      {
        _executionSession.Complete(
          cancellationToken.IsCancellationRequested
            ? "cancelled"
            : "failed"
        );
      }
    }
  }

  private async IAsyncEnumerable<ChatStreamEvent> ExecuteExternalHarnessSelectionAsync(
    IAgentHarnessTransport harness,
    HarnessDefinition harnessDefinition,
    ChatRequest request,
    IReadOnlyList<ProviderImagePayload> images,
    string requestId,
    string selectedModel,
    string intention,
    Uri baseUri,
    string workspacePath,
    ApplicationSettings settings,
    string modelRole,
    ProviderModelCapabilities capabilities,
    ConversationContextResult context,
    string? managedContext,
    HostCapabilityProfile hostCapabilities,
    bool useMinimalToolInventory,
    ExecutionSpecialistTurnInvocation invocation,
    Action<string>? captureRoleResult,
    IExecutionActionJournal? actionJournal,
    string? requestedEffort,
    Stopwatch stopwatch,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    if (images.Count > 0 && !harnessDefinition.Capabilities.SupportsImages)
    {
      throw new ChatStageException(
        "harness-vision-unsupported",
        $"{harnessDefinition.DisplayName} cannot receive image input through its current adapter.",
        "The validated image was not sent because this harness has no reviewed multimodal protocol mapping.",
        selectedModel,
        intention,
        400,
        false
      );
    }
    var harnessSelectedReference = ProviderModelReference.Parse(selectedModel);
    if (
      harnessDefinition.SupportedProviders is { Count: > 0 }
      && !harnessDefinition.SupportedProviders.Contains(
        harnessSelectedReference.ProviderId,
        StringComparer.OrdinalIgnoreCase
      )
    )
    {
      throw new ChatStageException(
        $"{harnessDefinition.Id}-provider-unsupported",
        HarnessProviderUnsupportedMessage(harnessDefinition),
        $"Selected provider '{harnessSelectedReference.ProviderId}' is outside the {harnessDefinition.Id} harness scope.",
        selectedModel,
        intention,
        400,
        false,
        provider: harnessSelectedReference.ProviderId
      );
    }

    _usageModelRevisions.TryGetValue(selectedModel, out var modelDigest);
    var contextResolution = harnessSelectedReference.ProviderId == ModelProviderIds.Seppia
      ? ResolveSeppiaHarnessContext(selectedModel, capabilities, settings.Context, context.EstimatedInputTokens)
      : OllamaRuntimeProfileResolver.Resolve(
        settings,
        selectedModel,
        modelDigest,
        _usageModelRoleOverride ?? modelRole,
        capabilities.ContextTokens,
        context.EstimatedInputTokens,
        settings.Context.ReservedResponseTokens,
        execution: true
      );
    var contextUsage = CreateExternalHarnessContextUsage(
      context,
      capabilities,
      settings,
      _usageRuntimeContextTokens,
      contextResolution
    );
    yield return new ChatStreamEvent(
      requestId,
      "context.usage",
      DateTimeOffset.UtcNow,
      null,
      null,
      selectedModel,
      intention,
      stopwatch.ElapsedMilliseconds,
      null,
      null,
      ContextUsage: contextUsage
    );

    if (harnessSelectedReference.IsLocal)
      await foreach (var startupEvent in PrepareManagedOllamaAsync(
        requestId, selectedModel, intention, baseUri, settings,
        contextUsage.EffectiveLimitTokens, stopwatch, cancellationToken
      ))
      {
        yield return startupEvent;
      }
    var harnessEndpoint = harnessSelectedReference.ProviderId switch
    {
      ModelProviderIds.Seppia => (await _seppia.ResolveAsync(harnessSelectedReference, cancellationToken)).Endpoint,
      ModelProviderIds.OllamaLocal => _managedOllamaServers.Plan(baseUri, _usageGpu, settings.DefaultGpu,
        ModelRuntimePerformance.ResolveKvCacheType(settings, selectedModel, modelDigest)).Endpoint,
      _ => baseUri
    };
    await foreach (var streamEvent in ExecuteExternalHarnessAsync(
      harness,
      harnessDefinition,
      request,
      requestId,
      selectedModel,
      intention,
      harnessEndpoint,
      workspacePath,
      settings.Execution,
      settings.ProjectAwareness,
      context,
      managedContext,
      contextUsage,
      contextResolution,
      hostCapabilities,
      images,
      useMinimalToolInventory,
      invocation,
      captureRoleResult,
      actionJournal,
      requestedEffort,
      capabilities.Reasoning,
      stopwatch,
      cancellationToken
    ))
    {
      yield return streamEvent;
    }
  }

  private async IAsyncEnumerable<ChatStreamEvent> ExecuteNativeHarnessSelectionAsync(
    ChatRequest request,
    string requestId,
    string selectedModel,
    string intention,
    Uri baseUri,
    IReadOnlyList<ChatMessage> messages,
    ProviderChatOptions providerOptions,
    IReadOnlyList<InstalledModel> models,
    ProviderModelCapabilities capabilities,
    ApplicationSettings settings,
    ConversationContextResult context,
    ProjectProfile project,
    RepositoryInstructionSet rootInstructions,
    ExecutionTurnToolScope executionToolScope,
    ContextUsageView? contextUsage,
    bool isAuto,
    ExecutionContextRole executionRole,
    bool allowUserSteering,
    Action<string>? captureRoleResult,
    IExecutionActionJournal? actionJournal,
    string? requestedEffort,
    Stopwatch stopwatch,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    _latency.MarkOnce("harness-turn-start");
    messages = messages.Prepend(
      new ChatMessage(
        "system",
        CreateProjectContext(
          project,
          rootInstructions,
          executionToolScope
        )
      )
    ).ToArray();
    if (requestedEffort is not null)
    {
      messages = messages.Prepend(new ChatMessage("system", CreateEffortGuidance(requestedEffort))).ToArray();
    }

    var coordinatorModel = selectedModel;
    var executionMessages = messages.ToList();
    ExpertExecutionGuidance? executionGuidance = null;
    var structuredCoordination = !capabilities.NativeTools
      && capabilities.StructuredOutput;
    var selectedIdentity = models.First(
      installed => string.Equals(
        installed.Name,
        selectedModel,
        StringComparison.OrdinalIgnoreCase
      )
    );
    var selectedReference = ProviderModelReference.Parse(
      selectedModel
    );
    var nativeThinking = requestedEffort == ModelEffortLevels.None ? InferenceThinkingModes.Disabled : requestedEffort;
    var nativeEffortSupported = nativeThinking is not null && capabilities.Reasoning
      && capabilities.ThinkingModes?.Contains(nativeThinking, StringComparer.Ordinal) == true;
    var booleanEffortSupported = requestedEffort is "low" or "medium" or "high"
      && capabilities.Reasoning && capabilities.ThinkingModes is { Count: > 0 } modes
      && modes.All(mode => mode is "disabled" or "enabled");
    if (requestedEffort is not null) yield return Event(
      requestId,
      nativeEffortSupported
        ? "execution-effort-applied"
        : "execution-effort-prompt-guided",
      nativeEffortSupported
        ? $"Applied {requestedEffort} effort through Ollama's native think control and Host guidance."
        : $"The selected model route has no reviewed native effort control; {requestedEffort} effort is prompt-guided for this turn.",
      stopwatch,
      selectedModel,
      intention
    );
    var toolingProfile = _toolingProfiles.Resolve(
      new SpecialistToolingIdentity(
        selectedReference.ProviderId,
        selectedModel,
        selectedIdentity.Digest,
        capabilities.NativeTools,
        capabilities.StructuredOutput,
        capabilities.ToolProtocolConfirmed
      )
    );

    yield return Event(
      requestId,
      "agent.tooling-profile-resolved",
      $"Resolved specialist tooling profile {toolingProfile.Identity} through {toolingProfile.ResolutionSource}; transport {toolingProfile.Transport}.",
      stopwatch,
      selectedModel,
      intention
    );

    yield return Event(
      requestId,
      "agent.coordination-path-resolved",
      $"Target {selectedModel} owns the reasoning and tool loop through "
        + $"{(structuredCoordination ? "direct-structured" : "direct-native")}.",
      stopwatch,
      selectedModel,
      intention
    );
    var session = _executionSession ?? throw new InvalidOperationException(
      "Native harness execution requires an active execution session."
    );
    session.ResolveCoordinator(
      coordinatorModel,
      structuredCoordination
        ? "direct-structured"
        : "direct-native"
    );
    session.RecordCoordinationMetadata(
      null,
      null,
      null
    );

    var execution = new ExecutionProgress(
      executionMessages,
      toolingProfile,
      executionGuidance,
      executionToolScope,
      visibleMessages: context.VisibleMessages,
      omittedMessages: context.OmittedMessages,
      manualCompactionRequested: request.CompactContext,
      providerOptions: providerOptions with
      {
        RequestedEffort = nativeEffortSupported || booleanEffortSupported
          ? requestedEffort
          : null,
        GenerationProfile = executionRole == ExecutionContextRole.Supervisor && nativeEffortSupported
          ? providerOptions.EffectiveGenerationProfile with { Thinking = nativeThinking! }
          : providerOptions.GenerationProfile
      },
      requestedEffort: requestedEffort
    );

    using var steering = new NativeSteeringTurn(session.Id);
    using var steeringRoute = request.BrowserSessionId is { Length: > 0 } browserSessionId
      ? _steering.Register(browserSessionId, requestId, HarnessIds.Native, () => steering.IsReady,
        steering.SendAsync, allowUserSteering, steering.PauseAsync)
      : null;
    await foreach (var streamEvent in ExecuteActionsAsync(
      baseUri,
      coordinatorModel,
      request,
      requestId,
      intention,
      stopwatch,
      execution,
      structuredCoordination,
      settings.Execution.DirectCoordinatorPlanningFailuresBeforeHandoff,
      settings,
      settings.Execution,
      settings.ProjectAwareness,
      request.ContextWindowOverrideTokens is null ? capabilities.ContextTokens : capabilities.ContextOverrideLimits?.MaximumTokens,
      executionRole,
      captureRoleResult,
      actionJournal,
      steering,
      cancellationToken
    ))
    {
      yield return streamEvent;
    }

    if (execution.PlanningFailure is not null)
    {
      throw execution.PlanningFailure;
    }
    if (execution.Failure is not null)
    {
      throw execution.Failure;
    }

    if (execution.ContextExhaustionMessage is { } contextExhaustionMessage)
    {
      session.MarkPartialContextExhausted();
      session.Complete("completed-with-warnings");
      var partialSummary = session.CreateSummary();
      var partialText = contextExhaustionMessage
        + " Completed actions and artifacts were preserved in this conversation.";
      var partialResponse = partialText
        + "\n\n"
        + CreateAuthoritativeStatus(partialSummary.CompletionStatus);
      yield return new ChatStreamEvent(
        requestId,
        "response.completed",
        DateTimeOffset.UtcNow,
        "Partial reviewable result completed after context exhaustion.",
        null,
        selectedModel,
        isAuto ? intention : null,
        stopwatch.ElapsedMilliseconds,
        _markdownRenderer.Render(partialResponse),
        null,
        null,
        partialSummary,
        Citations: execution.Citations,
        ContextUsage: execution.LatestContextUsage,
        ResponseTail: partialResponse,
        ResponseTailHtml: _markdownRenderer.Render(partialResponse)
      );
      yield break;
    }

    var allowReadOnlyCompletion = executionRole == ExecutionContextRole.Supervisor;
    session.RefreshCompletionGate(allowReadOnlyCompletion);
    yield return Event(
      requestId,
      "completion-gate-evaluated",
      $"Completion gate: {session.CreateSummary().CompletionStatus}.",
      stopwatch,
      selectedModel,
      intention
    );
    session.Complete(
      session.HasWarnings
        ? "completed-with-warnings"
        : "completed",
      allowReadOnlyCompletion: allowReadOnlyCompletion
    );
    var hostReview = session.CreateReview();
    var hostResponse = CreateHostExecutionResponse(hostReview);
    var visibleResponse = CreateVisibleExecutionResponse(
      execution.SpecialistCompletion,
      hostResponse
    );
    yield return new ChatStreamEvent(
      requestId,
      "response.completed",
      DateTimeOffset.UtcNow,
      "Host-authoritative execution response completed.",
      null,
      hostReview.Summary.CoordinatorModel,
      isAuto ? intention : null,
      stopwatch.ElapsedMilliseconds,
      _markdownRenderer.Render(visibleResponse),
      null,
      null,
      hostReview.Summary,
      Citations: execution.Citations,
      ContextUsage: execution.LatestContextUsage ?? contextUsage,
      ResponseTail: visibleResponse,
      ResponseTailHtml: _markdownRenderer.Render(visibleResponse),
      SpecialistCompletion: execution.SpecialistCompletion
    );
  }

  private static string CreateEffortGuidance(string requestedEffort)
  {
    return $"Host effort target: {requestedEffort}. {ExecutionProgressPolicy.EffortGuidance(requestedEffort)}";
  }

  private static HarnessConversationContext CreateHarnessConversationContext(
    ConversationContextResult context
  )
  {
    var history = context.Messages
      .Where(message => message.Role is "user" or "assistant")
      .SkipLast(1)
      .ToArray();
    var sequence = context.OmittedMessages;
    return new HarnessConversationContext(
      sequence + history.Length,
      context.OmittedMessages,
      history.Select(
        message => new HarnessConversationMessage(
          sequence++,
          message.Role,
          message.Content
        )
      ).ToArray()
    );
  }

  private async IAsyncEnumerable<ChatStreamEvent> ExecuteExternalHarnessAsync(
    IAgentHarnessTransport harness,
    HarnessDefinition harnessDefinition,
    ChatRequest request,
    string requestId,
    string model,
    string intention,
    Uri ollamaUrl,
    string workspacePath,
    ExecutionSettings executionSettings,
    ProjectAwarenessSettings projectAwareness,
    ConversationContextResult context,
    string? managedContext,
    ContextUsageView initialContextUsage,
    OllamaContextResolution contextResolution,
    HostCapabilityProfile hostCapabilities,
    IReadOnlyList<ProviderImagePayload> images,
    bool useMinimalToolInventory,
    ExecutionSpecialistTurnInvocation invocation,
    Action<string>? captureRoleResult,
    IExecutionActionJournal? actionJournal,
    string? requestedEffort,
    bool modelSupportsReasoning,
    Stopwatch stopwatch,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    var session = _executionSession ?? throw new InvalidOperationException(
      "The selected harness requires an active execution session."
    );
    var executionRole = invocation.Role;
    var fileReadOutputReserve = (await _settingsStore.GetAsync(cancellationToken)).Context.ReservedResponseTokens;
    var fileReadContextRecoveryRequested = false;
    var conversationId = request.BrowserSessionId
      ?? request.ConversationSessionId
      ?? throw new ChatStageException(
        $"{harnessDefinition.Id}-conversation-id",
        $"{HarnessLabel(harnessDefinition)} requires an Agentic Router conversation identifier.",
        "Both conversationSessionId and browserSessionId were missing.",
        model,
        intention,
        400,
        true
      );
    // Context IDs are local to a durable supervision run. Keep browser identity
    // exclusively for Host continuity and approvals, including after resume.
    var harnessSessionId = conversationId;
    if (executionRole != ExecutionContextRole.Direct)
    {
      var runId = invocation.SupervisionRunId ?? throw new InvalidOperationException(
        "A supervised harness turn requires a run ID."
      );
      var contextId = invocation.ContextId ?? throw new InvalidOperationException(
        "A supervised harness turn requires a context ID."
      );
      harnessSessionId = $"supervision:{runId}:{contextId}";
    }
    _latency.Mark("workspace-observer-capture-start");
    var observerStarted = Stopwatch.GetTimestamp();
    var observer = await _workspaceBaselines.CaptureAsync(
      workspacePath,
      harnessDefinition.Id,
      executionSettings,
      cancellationToken
    );
    _latency.Mark(
      "workspace-observer-capture-end",
      (long)Stopwatch.GetElapsedTime(observerStarted).TotalMilliseconds
    );
    var answer = new StringBuilder();
    var responseSegment = new StringBuilder();
    var roleResultSegment = new StringBuilder();
    string? activeResponseItemId = null;
    var approvedDeletionPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var approvedNativeMutation = false;
    var nativeActions = new Dictionary<string, HarnessEvent>(StringComparer.Ordinal);
    var nativeReadInputs = new Dictionary<string, HarnessEvent>(StringComparer.Ordinal);
    var nativeReadResults = new HashSet<string>(StringComparer.Ordinal);
    var unidentifiedNativeAction = false;
    var contextRecoveryAttempted = false;
    var outputLimitRecoveryAttempted = false;
    IReadOnlyList<ExecutionFileChange>? contextRecoveryObserved = null;
    HarnessEvent? terminalFailure = null;
    IReadOnlyList<ProviderCitation>? webCitations = null;
    var latestContextUsage = initialContextUsage;
    long pendingHostResultTokens = 0;
    var liveContextBase = initialContextUsage;
    long liveOutputCharacters = 0;
    long lastPublishedLiveOutputTokens = 0;
    long lastLiveContextUpdateMilliseconds = -1_000;
    session.ResolveCoordinator(
      model,
      harnessDefinition.Experimental
        ? $"{harnessDefinition.Id}-experimental"
        : harnessDefinition.Id
    );
    session.RecordCoordinationMetadata("none", null, null);

    var nativeCommon = HarnessCapabilityProjection.NativeCommonTools(
      harnessDefinition.Id
    );
    var hostBridge = HarnessCapabilityProjection.HostBridgeTools(
      harnessDefinition.Id,
      hostCapabilities
    );
    var missingAdapters = HarnessCapabilityProjection.MissingAdapterTools(
      harnessDefinition.Id,
      hostCapabilities
    );
    yield return Event(
      requestId,
      "execution-capability-profile-projected",
      $"AR_COMMON profile projected to {harnessDefinition.DisplayName}: "
        + $"native implementation [{string.Join(", ", nativeCommon)}]; "
        + $"Host bridge [{string.Join(", ", hostBridge)}]; "
        + $"missing adapter [{string.Join(", ", missingAdapters)}].",
      stopwatch,
      model,
      intention
    );

    yield return Event(
      requestId,
      $"harness.{harnessDefinition.Id}-selected",
      $"{HarnessLabel(harnessDefinition)} selected for Execute with exact model {model}.",
      stopwatch,
      model,
      intention
    );
    yield return Event(
      requestId,
      $"harness.{harnessDefinition.Id}-starting",
      $"Starting or reusing the Agentic Router-owned {harnessDefinition.DisplayName} runtime.",
      stopwatch,
      model,
      intention
    );
    var harnessTurnRequest = new HarnessTurnRequest(
      harnessDefinition.Id,
      harnessSessionId,
      ProviderModelReference.Parse(model).ModelId,
      ProviderModelReference.Parse(model).ProviderId,
      workspacePath,
      request.Message,
      request.ApprovalPolicy,
      ollamaUrl,
      CreateHarnessConversationContext(context),
      ContextWindowTokens: initialContextUsage.EffectiveLimitTokens,
      HostCapabilities: hostCapabilities,
      UseMinimalToolInventory: useMinimalToolInventory,
      ReleaseWorkspaceAfterTurn: _benchmarkContexts.Current is not null,
      ReleaseWorkspaceOnCancellation: _benchmarkContexts.Current is not null,
      Images: images.Select(
        image => new HarnessImageInput(
          image.Id,
          image.FileName,
          image.MimeType,
          image.Bytes
        )
      ).ToArray(),
      ManagedContext: new[] { managedContext, _toolWindow?.Instructions }
        .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToArray(),
      RequestedEffort: requestedEffort,
      ModelSupportsReasoning: modelSupportsReasoning,
      SessionGroupId: invocation.SupervisionRunId
    );
    var automaticContinuationAttempts = 0;
    using var steering = new NativeSteeringTurn(session.Id, harnessDefinition.Id);
    bool CanRedirectHarness()
    {
      var journal = (actionJournal as IExecutionActionJournalStateReader)?.GetState();
      return !unidentifiedNativeAction
        && !nativeActions.Values.Any(action => action.Type is "tool.started" or "tool.output"
          && action.State is not ("completed" or "failed" or "cancelled"))
        && session.CreateReview().Actions?.Any(action => action.State is not ("completed" or "failed" or "rejected" or "denied" or "cancelled")) != true
        && journal is not ({ HasUnresolvedAction: true } or { HasUnresolvedApproval: true } or { HasPendingValidation: true })
        && !_userInput.HasPendingForExecution(session.Id);
    }

    bool UseNativeSteer() => executionRole == ExecutionContextRole.Direct
      && harness is IAgentHarnessSteeringTransport native && native.IsSteeringReady(harnessSessionId);

    async Task<HarnessSteerResult> SteerHarnessAsync(HarnessSteerRequest message, CancellationToken token)
    {
      if (UseNativeSteer() && harness is IAgentHarnessSteeringTransport native)
        return await native.SteerTurnAsync(message with { SessionId = harnessSessionId }, token);
      return await steering.SendAsync(message, token);
    }

    using var steeringRoute = _steering.Register(conversationId, requestId, harnessDefinition.Id,
      () => UseNativeSteer() || steering.IsReady, SteerHarnessAsync, invocation.AllowUserSteering, steering.PauseAsync);
  StartHarnessTurn:
    terminalFailure = null;
    var harnessUsageKey = Guid.NewGuid().ToString("N");
    session.RecordHarnessOutput(harnessUsageKey, null);
    _latency.MarkOnce("harness-turn-start");
    await foreach (var harnessEvent in StreamSteerableAsync(steering,
      (confirm, token) => ObserveHarnessInferenceAsync(harness, harnessTurnRequest, session, harnessUsageKey,
        contextResolution, contextRecoveryAttempted, outputLimitRecoveryAttempted, token, confirm),
      message =>
      {
        var effects = session.CreateReview().Files.Where(file => file.Verified).TakeLast(6).Select(file => file.RelativePath);
        harnessTurnRequest = harnessTurnRequest with
        {
          Prompt = harnessTurnRequest.Prompt + "\n\n" + NativeSteeringTurn.MessagePrefix + message
            + "\nContinue the current work item. Preserve completed actions and avoid replaying them. Verified files: "
            + string.Join(", ", effects)
        };
      }, cancellationToken, CanRedirectHarness, item => item.IsTerminal))
    {
      session.RecordHarnessActivity();
      if (harnessEvent.Type == "usage.updated")
        session.RecordHarnessOutput(harnessUsageKey, harnessEvent.OutputTokens);
      if (harnessEvent.IsTerminal && harnessEvent.TerminalState != HarnessTerminalState.Completed
        && harnessDefinition.Id is HarnessIds.Codex or HarnessIds.OpenCode)
        session.RecordHarnessOutput(harnessUsageKey, null);
      if (!string.Equals(
        harnessEvent.HarnessId,
        harnessDefinition.Id,
        StringComparison.OrdinalIgnoreCase
      ))
      {
        throw new HarnessException(
          "harness-event-identity-mismatch",
          "The harness returned an event with an invalid identity.",
          $"Expected '{harnessDefinition.Id}', received '{harnessEvent.HarnessId}'.",
          false,
          harnessId: harnessDefinition.Id
        );
      }
      if (harnessEvent.Type is "reasoning.delta" or "assistant.delta"
        && !string.IsNullOrEmpty(harnessEvent.Delta))
      {
        liveOutputCharacters += harnessEvent.Delta.Length;
        var liveOutputTokens = (liveOutputCharacters + 2) / 3;
        var shouldPublish = lastPublishedLiveOutputTokens == 0
          || liveOutputTokens - lastPublishedLiveOutputTokens >= 64
          || stopwatch.ElapsedMilliseconds - lastLiveContextUpdateMilliseconds >= 500;
        if (shouldPublish)
        {
          latestContextUsage = WithEstimatedLiveContextUsage(
            liveContextBase,
            liveOutputTokens
          );
          lastPublishedLiveOutputTokens = liveOutputTokens;
          lastLiveContextUpdateMilliseconds = stopwatch.ElapsedMilliseconds;
          yield return new ChatStreamEvent(
            requestId,
            "context.usage",
            DateTimeOffset.UtcNow,
            null,
            null,
            model,
            intention,
            stopwatch.ElapsedMilliseconds,
            null,
            null,
            ContextUsage: latestContextUsage
          );
        }
      }
      if (harnessEvent.Type == "tool.started")
      {
        _latency.MarkOnce("first-tool-request");
        _latency.MarkOnce("first-tool-start");
        _latency.MarkOnce("first-real-action-execution-start");
      }
      switch (harnessEvent.Type)
      {
        case "user-input.requested":
          {
            if (
              harness is not IAgentHarnessUserInputTransport userInputTransport
              || string.IsNullOrWhiteSpace(harnessEvent.UserInputId)
              || harnessEvent.UserInputQuestions is null
            )
            {
              throw new HarnessException(
                $"{harnessDefinition.Id}-user-input-unsupported",
                $"{harnessDefinition.DisplayName} emitted a user-input request that its adapter cannot resume.",
                "The harness adapter did not provide an exact user-input transport identity.",
                false,
                harnessId: harnessDefinition.Id
              );
            }
            var pending = await BeginUserInputAsync(
              request,
              session,
              harnessDefinition.Id,
              harnessEvent.UserInputQuestions,
              cancellationToken
            );
            yield return UserInputEvent(
              requestId,
              "user-input.requested",
              $"Waiting for {pending.Request.Questions.Count} user answer(s).",
              pending.Request,
              stopwatch,
              model,
              intention,
              session
            );
            var outcome = await AwaitUserInputAsync(pending, cancellationToken);
            await userInputTransport.ResolveUserInputAsync(
              harnessEvent.UserInputId,
              outcome.Answers,
              outcome.Cancelled,
              cancellationToken
            );
            session.MarkUserInputResolved();
            yield return UserInputEvent(
              requestId,
              outcome.Cancelled ? "user-input.cancelled" : "user-input.submitted",
              outcome.Cancelled
                ? "The user cancelled the question batch."
                : $"Submitted {outcome.Answers.Count} answer(s) to {harnessDefinition.DisplayName}.",
              ResolvedUserInputRequest(pending.Request, outcome),
              stopwatch,
              model,
              intention,
              session
            );
            break;
          }
        case "reasoning.delta":
          _latency.MarkOnce("first-reasoning-delta");
          var completedResponseHtml = responseSegment.Length == 0
            ? null
            : _markdownRenderer.Render(responseSegment.ToString());
          responseSegment.Clear();
          activeResponseItemId = null;
          if (!string.IsNullOrEmpty(harnessEvent.Delta))
          {
            yield return new ChatStreamEvent(
              requestId,
              "reasoning.delta",
              DateTimeOffset.UtcNow,
              null,
              null,
              model,
              intention,
              stopwatch.ElapsedMilliseconds,
              null,
              null,
              ReasoningDelta: harnessEvent.Delta,
              ContentBlockId: harnessEvent.ItemId,
              ResponseSegmentHtml: completedResponseHtml
            );
          }
          break;
        case "assistant.delta":
          _latency.MarkOnce("first-assistant-delta");
          if (!string.IsNullOrEmpty(harnessEvent.Delta))
          {
            if (!string.Equals(
              activeResponseItemId,
              harnessEvent.ItemId,
              StringComparison.Ordinal
            ))
            {
              responseSegment.Clear();
              activeResponseItemId = harnessEvent.ItemId;
            }
            answer.Append(harnessEvent.Delta);
            responseSegment.Append(harnessEvent.Delta);
            roleResultSegment.Append(harnessEvent.Delta);
            yield return new ChatStreamEvent(
              requestId,
              "response.delta",
              DateTimeOffset.UtcNow,
              null,
              harnessEvent.Delta,
              model,
              intention,
              stopwatch.ElapsedMilliseconds,
              null,
              null,
              ExecutionSession: session.CreateSummary(),
              ContentBlockId: harnessEvent.ItemId,
              ResponseSegmentHtml: null
            );
          }
          break;
        case "tool.started":
        case "tool.output":
        case "tool.completed":
        case "tool.failed":
          var nativeActionId = harnessEvent.ToolCallId ?? harnessEvent.ItemId;
          if (nativeActionId is not null)
          {
            nativeActions[nativeActionId] = harnessEvent;
            if (executionRole == ExecutionContextRole.Worker)
            {
              if (harnessEvent.Type == "tool.started" && IsNativeRead(harnessEvent))
                nativeReadInputs[nativeActionId] = harnessEvent;
              else if (harnessEvent.Type is "tool.completed" or "tool.failed"
                && nativeReadInputs.Remove(nativeActionId, out var input)
                && harnessEvent.Type == "tool.completed")
                await ObserveNativeEquivalentReadAsync(session, input, harnessEvent.Output, nativeReadResults, cancellationToken);
            }
          }
          else if (harnessEvent.Type == "tool.started")
            unidentifiedNativeAction = true;
          var actionResponseHtml = responseSegment.Length == 0
            ? null
            : _markdownRenderer.Render(responseSegment.ToString());
          responseSegment.Clear();
          roleResultSegment.Clear();
          activeResponseItemId = null;
          yield return HarnessActionEvent(
            requestId,
            harnessEvent,
            harnessDefinition,
            model,
            intention,
            stopwatch,
            session.Id
          ) with
          { ResponseSegmentHtml = actionResponseHtml };
          break;
        case "usage.updated" when harnessEvent.ContextInputTokens is > 0
        || harnessEvent.ContextTotalTokens is > 0:
          latestContextUsage = WithExactContextUsage(
            latestContextUsage,
            harnessEvent.ContextInputTokens
              ?? harnessEvent.ContextTotalTokens!.Value,
            harnessEvent.ContextTotalTokens,
            harnessEvent.ContextWindowTokens
          );
          pendingHostResultTokens = 0;
          liveContextBase = latestContextUsage;
          liveOutputCharacters = 0;
          lastPublishedLiveOutputTokens = 0;
          lastLiveContextUpdateMilliseconds = stopwatch.ElapsedMilliseconds;
          yield return new ChatStreamEvent(
            requestId,
            "context.usage",
            DateTimeOffset.UtcNow,
            null,
            null,
            model,
            intention,
            stopwatch.ElapsedMilliseconds,
            null,
            null,
            ContextUsage: latestContextUsage
          );
          break;
        case "host-tool.requested":
          if (string.Equals(harnessEvent.Tool, UserInputProtocol.ToolName, StringComparison.Ordinal))
          {
            if (harnessEvent.ToolCallId is null || harnessEvent.Arguments is null)
            {
              throw new HarnessException(
                $"{harnessDefinition.Id}-user-input-invalid",
                $"{harnessDefinition.DisplayName} sent an incomplete Host user-input request.",
                "The Host tool request omitted its call id or arguments.",
                false,
                harnessId: harnessDefinition.Id
              );
            }
            var batch = UserInputProtocol.Parse(harnessEvent.Arguments.Value);
            var pending = await BeginUserInputAsync(
              request,
              session,
              harnessDefinition.Id,
              batch.Questions,
              cancellationToken
            );
            yield return UserInputEvent(
              requestId,
              "user-input.requested",
              $"Waiting for {pending.Request.Questions.Count} user answer(s).",
              pending.Request,
              stopwatch,
              model,
              intention,
              session
            );
            var outcome = await AwaitUserInputAsync(pending, cancellationToken);
            await harness.ResolveToolCallAsync(
              harnessEvent.ToolCallId,
              true,
              outcome.Cancelled
                ? JsonSerializer.Serialize(new { cancelled = true })
                : UserInputProtocol.SerializeAnswers(outcome.Answers),
              cancellationToken
            );
            session.MarkUserInputResolved();
            yield return UserInputEvent(
              requestId,
              outcome.Cancelled ? "user-input.cancelled" : "user-input.submitted",
              outcome.Cancelled
                ? "The user cancelled the question batch."
                : $"Submitted {outcome.Answers.Count} answer(s) to {harnessDefinition.DisplayName}.",
              ResolvedUserInputRequest(pending.Request, outcome),
              stopwatch,
              model,
              intention,
              session
            );
            break;
          }
          _latency.MarkOnce("first-tool-request");
          responseSegment.Clear();
          roleResultSegment.Clear();
          activeResponseItemId = null;
          var availableFileReadTokens = Math.Max(0,
            _fileReads.AvailableTokens(latestContextUsage, fileReadOutputReserve) - pendingHostResultTokens);
          if (harnessEvent.Tool is "read_file" or "read_files")
            _logger.LogInformation("Host file read budget {ExecutionSessionId}: limit {ContextLimit}, input {InputTokens}, active {ActiveTokens}, reserved output {ReservedTokens}, pending results {PendingTokens}, available {AvailableTokens}.",
              session.Id, latestContextUsage.EffectiveLimitTokens, latestContextUsage.InputTokens,
              latestContextUsage.ActiveContextTokens, fileReadOutputReserve, pendingHostResultTokens, availableFileReadTokens);
          await foreach (var hostToolEvent in ExecuteHarnessHostToolAsync(
            harness,
            harnessDefinition,
            request,
            requestId,
            model,
            intention,
            stopwatch,
            session,
            harnessEvent,
            approvedDeletionPaths,
            executionSettings,
            projectAwareness,
            observer,
            actionJournal,
            executionRole,
            citations => webCitations = MergeCitations(
              webCitations,
              citations
            ),
            availableFileReadTokens,
            cancellationToken
          ))
          {
            if (hostToolEvent.LocalAction?.Code == "FILE_READ_CONTEXT_EXHAUSTED")
              fileReadContextRecoveryRequested = true;
            if (hostToolEvent.Type == "action.output" && hostToolEvent.LocalAction?.ResultOutput is string hostOutput)
              pendingHostResultTokens += _fileReads.MeasureResult(hostOutput);
            yield return hostToolEvent;
          }
          break;
        case "approval.requested":
          {
            responseSegment.Clear();
            roleResultSegment.Clear();
            activeResponseItemId = null;
            if (harnessEvent.ApprovalId is null)
            {
              throw new HarnessException(
                $"{harnessDefinition.Id}-approval-invalid",
                $"{harnessDefinition.DisplayName} sent an invalid approval request.",
                "The server request did not include an approval identifier.",
                false
              );
            }
            if (harnessEvent.ReadOnlyPermission)
            {
              if (WorkspaceReadOnlyPermissionRequiresPaths(harnessEvent.Tool))
              {
                LocalActionException? readPathRejection = null;
                try
                {
                  await ResolveHarnessApprovalPathsAsync(
                    harnessEvent.Paths,
                    workspacePath,
                    cancellationToken
                  );
                }
                catch (LocalActionException exception)
                {
                  readPathRejection = exception;
                }
                if (readPathRejection is not null)
                {
                  await harness.ResolveApprovalAsync(harnessEvent.ApprovalId, false, cancellationToken);
                  var correction = $"Agentic Router denied only this native read: {readPathRejection.Message} "
                    + $"{harnessDefinition.DisplayName} may continue with a workspace-confined capability.";
                  session.AddWarning(correction);
                  yield return Event(
                    requestId,
                    $"harness.{harnessDefinition.Id}-approval-corrected",
                    correction,
                    stopwatch,
                    model,
                    intention
                  );
                  break;
                }
              }
              await harness.ResolveApprovalAsync(
                harnessEvent.ApprovalId,
                true,
                cancellationToken
              );
              yield return Event(
                requestId,
                $"harness.{harnessDefinition.Id}-readonly-authorized",
                $"Agentic Router authorized read-only native capability {harnessEvent.Tool ?? "<unknown>"} without a mutation approval prompt.",
                stopwatch,
                model,
                intention
              );
              break;
            }
            if (!HasMutationCapability(hostCapabilities))
            {
              await harness.ResolveApprovalAsync(
                harnessEvent.ApprovalId,
                false,
                cancellationToken
              );
              var correction = "Agentic Router declined a native mutation because this context has a read-only Host capability profile.";
              session.AddWarning(correction);
              yield return Event(
                requestId,
                $"harness.{harnessDefinition.Id}-mutation-not-offered",
                correction,
                stopwatch,
                model,
                intention
              );
              break;
            }
            if (!harnessEvent.ApprovalCanBeMapped)
            {
              await harness.ResolveApprovalAsync(
                harnessEvent.ApprovalId,
                false,
                cancellationToken
              );
              if (harnessEvent.RecoveryExhausted)
              {
                throw new HarnessException(
                  harnessEvent.ErrorCode ?? "harness-approval-recovery-exhausted",
                  $"{harnessDefinition.DisplayName} repeated an unsupported approval request after Host correction.",
                  harnessEvent.Message ?? $"Repeated unsupported {harnessDefinition.DisplayName} server request.",
                  false
                );
              }
              var correction = "Agentic Router declined a native approval that did not provide an exact Host-validatable workspace target. "
                + $"{harnessDefinition.DisplayName} may continue using its available workspace-confined capabilities.";
              session.AddWarning(correction);
              yield return Event(
                requestId,
                $"harness.{harnessDefinition.Id}-approval-corrected",
                correction,
                stopwatch,
                model,
                intention
              );
              break;
            }

            using var arguments = JsonDocument.Parse("{}");
            IReadOnlyList<string> approvedPaths = [];
            LocalActionException? pathRejection = null;
            try
            {
              approvedPaths = await ResolveHarnessApprovalPathsAsync(
                harnessEvent.Paths,
                workspacePath,
                cancellationToken
              );
            }
            catch (LocalActionException exception)
            {
              await harness.ResolveApprovalAsync(
                harnessEvent.ApprovalId,
                false,
                cancellationToken
              );
              pathRejection = exception;
            }
            if (pathRejection is not null)
            {
              var correction = $"Agentic Router denied only this native action: {pathRejection.Message} "
                + $"{harnessDefinition.DisplayName} may continue with a materially different workspace-confined action.";
              session.AddWarning(correction);
              yield return Event(
                requestId,
                $"harness.{harnessDefinition.Id}-approval-corrected",
                correction,
                stopwatch,
                model,
                intention
              );
              break;
            }
            var action = new ValidatedLocalAction(
              $"{harnessDefinition.Id}-{harnessEvent.ApprovalId}",
              harnessEvent.Tool ?? $"{harnessDefinition.Id}_file_change",
              arguments.RootElement.Clone(),
              null,
              approvedPaths[0],
              $"{harnessEvent.Message ?? $"{harnessDefinition.DisplayName} file change"} "
                + $"Targets: {string.Join(", ", approvedPaths)}.",
              harnessEvent.Output,
              false,
              true
            );

            if (
              request.ApprovalPolicy is "auto" or "autonomous"
            )
            {
              var snapshotFailure = await TryCaptureNativeMutationAsync(requestId, approvedPaths, cancellationToken);
              if (snapshotFailure is not null)
              {
                await harness.ResolveApprovalAsync(harnessEvent.ApprovalId, false, cancellationToken);
                session.AddWarning(snapshotFailure);
                yield return HarnessApprovalEvent(requestId, "action.rejected", snapshotFailure,
                  action, model, intention, stopwatch, session.Id, "rejected");
                break;
              }
              await harness.ResolveApprovalAsync(
                harnessEvent.ApprovalId,
                true,
                cancellationToken
              );
              yield return HarnessApprovalEvent(
                requestId,
                "action.approved",
                $"Agentic Router approved the workspace-confined {harnessDefinition.DisplayName} file change.",
                action,
                model,
                intention,
                stopwatch,
                session.Id,
                "approved"
              );
              approvedNativeMutation = true;
              if (harnessEvent.Destructive)
              {
                foreach (var approvedPath in approvedPaths)
                {
                  approvedDeletionPaths.Add(approvedPath);
                }
              }
              break;
            }

            session.RecordAction(action, "proposed");
            session.RecordApprovalRequested(action.ActionId);
            var decisionTask = _approvalCoordinator.WaitAsync(
              action,
              session.BrowserSessionId,
              session.Id,
              (_, _, _) => Task.FromResult(
                new ApprovalRevisionValidation(
                  false,
                  null,
                  $"{harnessDefinition.DisplayName} native approvals do not support inline argument editing."
                )
              ),
              session.CancellationToken
            );
            yield return HarnessApprovalEvent(
              requestId,
              "action.awaiting-approval",
              $"Waiting for approval: {action.Summary}.",
              action,
              model,
              intention,
              stopwatch,
              session.Id,
              "awaiting-approval"
            );
            var decision = await decisionTask;
            session.RecordApprovalResolved(action.ActionId);
            if (decision.Approved)
            {
              var snapshotFailure = await TryCaptureNativeMutationAsync(requestId, approvedPaths, cancellationToken);
              if (snapshotFailure is not null)
              {
                await harness.ResolveApprovalAsync(harnessEvent.ApprovalId, false, cancellationToken);
                session.AddWarning(snapshotFailure);
                yield return HarnessApprovalEvent(requestId, "action.rejected", snapshotFailure,
                  action, model, intention, stopwatch, session.Id, "rejected");
                break;
              }
            }
            await harness.ResolveApprovalAsync(
              harnessEvent.ApprovalId,
              decision.Approved,
              cancellationToken
            );
            if (decision.Approved && harnessEvent.Destructive)
            {
              foreach (var approvedPath in approvedPaths)
              {
                approvedDeletionPaths.Add(approvedPath);
              }
            }
            if (decision.Approved)
            {
              approvedNativeMutation = true;
            }
            yield return HarnessApprovalEvent(
              requestId,
              decision.Approved ? "action.approved" : "action.rejected",
              decision.Approved
                ? $"{harnessDefinition.DisplayName} action approved."
                : $"{harnessDefinition.DisplayName} action rejected.",
              action,
              model,
              intention,
              stopwatch,
              session.Id,
              decision.Approved ? "approved" : "rejected"
            );
            break;
          }
        case "warning":
          session.AddWarning(harnessEvent.Message ?? $"{harnessDefinition.DisplayName} reported a warning.");
          yield return Event(
            requestId,
            $"harness.{harnessDefinition.Id}-warning",
            harnessEvent.Message ?? $"{harnessDefinition.DisplayName} reported a warning.",
            stopwatch,
            model,
            intention
          );
          break;
        case "files.changed":
          yield return Event(
            requestId,
            $"harness.{harnessDefinition.Id}-files-changed",
            harnessEvent.Message ?? $"{harnessDefinition.DisplayName} reported workspace changes.",
            stopwatch,
            model,
            intention
          );
          break;
        case "output-budget.applied":
          yield return Event(requestId, "harness.output-budget.applied", harnessEvent.Message, stopwatch, model, intention);
          break;
        case "runtime.performance-configured":
          yield return Event(requestId, harnessEvent.Type, harnessEvent.Message, stopwatch, model, intention);
          break;
        case "runtime.performance-unavailable":
          session.AddWarning(harnessEvent.Message ?? "Runtime performance options are unavailable on this harness path.");
          yield return Event(requestId, harnessEvent.Type, harnessEvent.Message, stopwatch, model, intention);
          break;
        case "effort.applied":
        case "effort.prompt-guided":
          yield return Event(
            requestId,
            $"harness.{harnessDefinition.Id}-{harnessEvent.Type}",
            harnessEvent.Message
              ?? $"{harnessDefinition.DisplayName} processed the Host effort target.",
            stopwatch,
            model,
            intention
          );
          break;
        case "answer.fallback":
          yield return Event(
            requestId,
            $"harness.{harnessDefinition.Id}-answer-fallback",
            harnessEvent.Message
              ?? $"{harnessDefinition.DisplayName} supplied its answer through a protocol fallback.",
            stopwatch,
            model,
            intention
          );
          break;
        case "turn.failed":
        case "turn.timed-out":
          terminalFailure = harnessEvent;
          break;
        case "error":
          {
            var recoveredError = harnessEvent.Message
              ?? $"{harnessDefinition.DisplayName} reported a non-terminal error.";
            session.AddWarning(recoveredError);
            yield return Event(
              requestId,
              $"harness.{harnessDefinition.Id}-error-recovered",
              recoveredError,
              stopwatch,
              model,
              intention
            );
            break;
          }
        case "turn.cancelled":
          session.Complete("cancelled");
          yield return new ChatStreamEvent(
            requestId,
            "request.cancelled",
            DateTimeOffset.UtcNow,
            $"{harnessDefinition.DisplayName} turn cancelled.",
            null,
            model,
            intention,
            stopwatch.ElapsedMilliseconds,
            null,
            null,
            ExecutionSession: session.CreateSummary(),
            ContextUsage: latestContextUsage
          );
          yield break;
        case "native.event":
          if (harnessEvent.NativePayload is null)
          {
            throw new HarnessException(
              $"{harnessDefinition.Id}-native-payload-missing",
              $"{harnessDefinition.DisplayName} returned an incomplete native event.",
              harnessEvent.Message ?? "The normalized event omitted its native payload.",
              true,
              harnessId: harnessDefinition.Id
            );
          }
          yield return Event(
            requestId,
            $"harness.{harnessDefinition.Id}-native-event-preserved",
            $"{harnessDefinition.DisplayName} native event retained for diagnostics.",
            stopwatch,
            model,
            intention
          );
          break;
      }
      if (fileReadContextRecoveryRequested && !unidentifiedNativeAction
        && nativeActions.Values.All(action => action.State is "completed" or "failed" or "cancelled"))
        break;
    }

    if (fileReadContextRecoveryRequested)
    {
      terminalFailure = new HarnessEvent("turn.failed",
        message: "Host file reading needs context compaction before continuation.",
        errorCode: HostFileReadPolicy.ContextRecoveryRequired, harnessId: harnessDefinition.Id,
        terminalState: HarnessTerminalState.Failed);
      fileReadContextRecoveryRequested = false;
    }

    if (terminalFailure is not null && ExecutionProgressPolicy.IsOutputLimit(terminalFailure))
    {
      cancellationToken.ThrowIfCancellationRequested();
      var recoveryObserved = await ObserveHarnessWorkspaceAsync(observer, harnessDefinition,
        approvedDeletionPaths, !hostCapabilities.MutationRequiresApproval || approvedNativeMutation, cancellationToken);
      RecordHarnessObservations(session, recoveryObserved, contextRecoveryObserved);
      contextRecoveryObserved = recoveryObserved;
      if (automaticContinuationAttempts > 0 || _contextRecoveryBudget?.Consumed == true)
        throw new HarnessException(ExecutionProgressPolicy.Exhausted,
          "The output-token limit was reached after the bounded Host recovery budget was consumed.",
          $"Original protocol code: {terminalFailure.ErrorCode}; finish reason: {terminalFailure.FinishReason}. "
            + "Verified effects were retained for review; no identical retry was started.", false,
          harnessId: harnessDefinition.Id);

      var pendingJournal = (actionJournal as IExecutionActionJournalStateReader)?.GetState();
      var review = session.CreateReview();
      if (unidentifiedNativeAction
        || nativeActions.Values.Any(action => action.Type is "tool.started" or "tool.output"
          && action.State is not ("completed" or "failed" or "cancelled"))
        || review.Actions?.Any(action => action.State is not ("completed" or "failed" or "rejected" or "cancelled")) == true
        || pendingJournal is { HasUnresolvedAction: true } or { HasUnresolvedApproval: true } or { HasPendingValidation: true }
        || _userInput.HasPendingForExecution(session.Id))
        throw new HarnessException(ExecutionProgressPolicy.Unavailable,
          "Output-limit recovery cannot continue with unresolved actions or decisions.",
          "The existing context and verified effects were retained for reconciliation.", false,
          harnessId: harnessDefinition.Id);
      if (_contextRecoveryBudget is not null && !_contextRecoveryBudget.TryConsume())
        throw new HarnessException(ExecutionProgressPolicy.Exhausted,
          "The Host recovery budget is exhausted.", "No additional inference was dispatched.", false,
          harnessId: harnessDefinition.Id);
      automaticContinuationAttempts++;
      outputLimitRecoveryAttempted = true;
      var canWrite = executionRole != ExecutionContextRole.Supervisor
        && hostCapabilities.ToolScope.AvailableTools.Any(tool => tool is "create_file" or "write_file"
          or "replace_text" or "apply_patch" or "create_files");
      harnessTurnRequest = ExecutionProgressPolicy.Continue(harnessTurnRequest, review, canWrite);
      yield return Event(requestId, "harness.output-limit-recovery-started",
        "Host output-limit recovery 1/1: continuing the same model, harness and native session with a bounded incremental-write correction.",
        stopwatch, model, intention);
      roleResultSegment.Clear();
      responseSegment.Clear();
      activeResponseItemId = null;
      liveContextBase = latestContextUsage;
      liveOutputCharacters = 0;
      lastPublishedLiveOutputTokens = 0;
      lastLiveContextUpdateMilliseconds = stopwatch.ElapsedMilliseconds;
      goto StartHarnessTurn;
    }

    if (outputLimitRecoveryAttempted)
      yield return Event(requestId, terminalFailure is null
        ? "harness.output-limit-recovery-completed" : "harness.output-limit-recovery-exhausted",
        terminalFailure is null ? "Host output-limit recovery completed; effects still require Host verification."
          : "Host output-limit recovery ended with a typed failure.", stopwatch, model, intention);

    if (terminalFailure is not null && HarnessContextRecovery.IsContextFailure(terminalFailure))
    {
      cancellationToken.ThrowIfCancellationRequested();
      var recoveryObserved = await ObserveHarnessWorkspaceAsync(observer, harnessDefinition,
        approvedDeletionPaths, !hostCapabilities.MutationRequiresApproval || approvedNativeMutation, cancellationToken);
      RecordHarnessObservations(session, recoveryObserved, contextRecoveryObserved);
      contextRecoveryObserved = recoveryObserved;
      if (automaticContinuationAttempts > 0 || _contextRecoveryBudget?.Consumed == true)
        throw new HarnessException(HarnessContextRecovery.Exhausted,
          "The context recovery budget is exhausted; completed Host effects remain available for review.",
          terminalFailure.Message ?? terminalFailure.ErrorCode ?? "Context failure", false,
          harnessId: harnessDefinition.Id);

      var pendingJournal = (actionJournal as IExecutionActionJournalStateReader)?.GetState();
      var beforeRecovery = session.CreateReview();
      if (unidentifiedNativeAction
        || nativeActions.Values.Any(action => action.Type is "tool.started" or "tool.output"
          && action.State is not ("completed" or "failed" or "cancelled"))
        || beforeRecovery.Actions?.Any(action => action.State is not ("completed" or "failed" or "rejected" or "cancelled")) == true
        || pendingJournal is { HasUnresolvedAction: true } or { HasUnresolvedApproval: true } or { HasPendingValidation: true }
        || _userInput.HasPendingForExecution(session.Id))
        throw new HarnessException(HarnessContextRecovery.Unavailable,
          "Context recovery cannot replace a session with unresolved actions or decisions.",
          "The original Host context and recorded effects were retained.", false, harnessId: harnessDefinition.Id);

      var recoveryReserve = terminalFailure.ErrorCode == HostFileReadPolicy.ContextRecoveryRequired
        ? fileReadOutputReserve : initialContextUsage.ReservedResponseTokens;
      var recoveryRequest = HarnessContextRecovery.Prepare(
        harnessTurnRequest, session.CreateReview(), recoveryReserve,
        terminalFailure.Message, request.History, nativeActions.Values.ToArray(), out var recoveryInputTokens,
        out var compactedEvidence);
      if (_contextRecoveryBudget is not null && !_contextRecoveryBudget.TryConsume())
        throw new HarnessException(HarnessContextRecovery.Exhausted, "The context recovery budget is exhausted.",
          "Another recovery already consumed this role's bounded attempt.", false, harnessId: harnessDefinition.Id);
      automaticContinuationAttempts++;
      contextRecoveryAttempted = true;
      yield return Event(requestId, "harness.context-recovery-started",
        $"Host context recovery 1/1 for {harnessDefinition.DisplayName}: "
          + (compactedEvidence ? "using a compact index of Host evidence; " : "")
          + $"estimated base Host envelope {recoveryInputTokens} tokens, input budget {recoveryRequest.ContextRecoveryInputBudget}, output reserve {recoveryReserve}. Adapter notes are checked before replacement; native-only overhead remains unknown.",
        stopwatch, model, intention);
      answer.Clear();
      responseSegment.Clear();
      roleResultSegment.Clear();
      activeResponseItemId = null;
      latestContextUsage = initialContextUsage with
      {
        InputTokens = recoveryInputTokens,
        OutputTokens = 0,
        ActiveContextTokens = recoveryInputTokens,
        RequiredContextTokens = recoveryInputTokens + recoveryReserve,
        ReservedResponseTokens = recoveryReserve,
        Compacted = true,
        BeforeCompactionTokens = latestContextUsage.ActiveContextTokens,
        AfterCompactionTokens = recoveryInputTokens
      };
      if (terminalFailure.ErrorCode == HostFileReadPolicy.ContextRecoveryRequired)
        session.ClearFileReadContextFailures();
      pendingHostResultTokens = 0;
      liveContextBase = latestContextUsage;
      liveOutputCharacters = 0;
      lastPublishedLiveOutputTokens = 0;
      lastLiveContextUpdateMilliseconds = stopwatch.ElapsedMilliseconds;
      harnessTurnRequest = recoveryRequest;
      goto StartHarnessTurn;
    }

    if (contextRecoveryAttempted)
      yield return Event(requestId, terminalFailure is null
        ? "harness.context-recovery-completed" : "harness.context-recovery-exhausted",
        terminalFailure is null ? "Host context recovery completed." : "Host context recovery failed after its single attempt.",
        stopwatch, model, intention);

    if (terminalFailure is not null && _contextRecoveryBudget?.Consumed != true && CanAutomaticallyContinueCodex(
        harnessDefinition,
        terminalFailure,
        automaticContinuationAttempts
      ))
    {
      var recoveryObserved = await ObserveHarnessWorkspaceAsync(
        observer,
        harnessDefinition,
        approvedDeletionPaths,
        !hostCapabilities.MutationRequiresApproval || approvedNativeMutation,
        cancellationToken
      );
      automaticContinuationAttempts++;
      _contextRecoveryBudget?.TryConsume();
      var recoveryPrompt = CreateCodexAutomaticContinuationPrompt(
        terminalFailure,
        session,
        recoveryObserved,
        automaticContinuationAttempts
      );
      session.AddWarning(
        $"Codex automatic continuation {automaticContinuationAttempts}/1 started after {terminalFailure.ErrorCode}."
      );
      yield return Event(
        requestId,
        "harness.codex-automatic-continuation-started",
        $"Codex transient recovery {automaticContinuationAttempts}/1 started after {terminalFailure.ErrorCode}: {terminalFailure.Output ?? terminalFailure.Message}",
        stopwatch,
        model,
        intention
      );

      answer.Clear();
      responseSegment.Clear();
      roleResultSegment.Clear();
      activeResponseItemId = null;
      liveContextBase = latestContextUsage;
      liveOutputCharacters = 0;
      lastPublishedLiveOutputTokens = 0;
      lastLiveContextUpdateMilliseconds = stopwatch.ElapsedMilliseconds;
      harnessTurnRequest = harnessTurnRequest with
      {
        Prompt = recoveryPrompt,
        Conversation = null,
        Images = null,
        IsRecoveryContinuation = true
      };
      goto StartHarnessTurn;
    }

    var observed = await ObserveHarnessWorkspaceAsync(
      observer,
      harnessDefinition,
      approvedDeletionPaths,
      !hostCapabilities.MutationRequiresApproval || approvedNativeMutation,
      cancellationToken
    );
    RecordHarnessObservations(session, observed, contextRecoveryObserved);
    yield return Event(
      requestId,
      $"harness.{harnessDefinition.Id}-effects-observed",
      observed.Count == 0
        ? $"Agentic Router observed no workspace file changes from the {harnessDefinition.DisplayName} turn."
        : $"Agentic Router independently hashed and recorded {observed.Count} changed file(s).",
      stopwatch,
      model,
      intention
    );

    if (terminalFailure is null && observed.Count > 0 && session.ValidationProfileConfigured)
    {
      using var validationArguments = JsonDocument.Parse("{}");
      var validationAction = await _actionService.ValidateAsync(
        new LocalActionProposal(
          "run_validation_profile",
          validationArguments.RootElement.Clone(),
          $"Automatically run the Host validation profile after {harnessDefinition.DisplayName} workspace changes.",
          HostInitiated: true
        ),
        session,
        cancellationToken
      );
      session.RecordAction(validationAction, "proposed");
      yield return Event(
        requestId,
        "validation-started",
        $"Running the Host validation profile after {harnessDefinition.DisplayName} workspace changes.",
        stopwatch,
        model,
        intention
      );
      var validationResult = await _actionService.ExecuteAsync(
        validationAction,
        session,
        cancellationToken
      );
      var validation = validationResult.Validation
        ?? throw new LocalActionException(
          "validation-profile",
          "The Host validation action did not return validation facts."
        );
      foreach (var step in validation.Steps)
      {
        yield return Event(
          requestId,
          "validation-step-started",
          $"Validation step started: {step.Label}.",
          stopwatch,
          model,
          intention
        );
        yield return Event(
          requestId,
          step.Status == "passed"
            ? "validation-step-passed"
            : "validation-step-failed",
          $"{step.Label}: {step.Status} · exit {step.ExitCode?.ToString() ?? "n/a"} · "
            + $"{step.DurationMilliseconds} ms.",
          stopwatch,
          model,
          intention
        );
      }
      session.RecordAction(
        validationAction,
        validationResult.Succeeded ? "completed" : "failed",
        validationResult.Output
      );
      if (!validationResult.Succeeded)
      {
        session.AddWarning(
          validation.State == "not-configured"
            ? "Host validation was requested automatically, but no validation profile is configured."
            : $"Host validation completed with state {validation.State}."
        );
      }
      yield return Event(
        requestId,
        "validation-completed",
        $"Validation {validation.State}: {validation.ProfileName ?? "not configured"}.",
        stopwatch,
        model,
        intention
      );
    }

    if (terminalFailure is not null)
    {
      var originalFailureCode = terminalFailure.ErrorCode
        ?? $"{harnessDefinition.Id}-turn-failed";
      var failureCode = originalFailureCode.Contains("idle-timeout", StringComparison.Ordinal)
        || originalFailureCode.Contains("stall", StringComparison.Ordinal)
          ? HostActionCodes.HarnessStall
          : originalFailureCode;
      throw new HarnessException(
        contextRecoveryAttempted ? HarnessContextRecovery.Exhausted : failureCode,
        terminalFailure.Message ?? $"{harnessDefinition.DisplayName} turn failed.",
        $"Original harness code: {originalFailureCode}. "
          + (terminalFailure.Message ?? $"{harnessDefinition.DisplayName} reported a failed turn."),
        !contextRecoveryAttempted,
        harnessId: harnessDefinition.Id
      );
    }

    session.AddWarning(
      $"{harnessDefinition.DisplayName} lifecycle completion was recorded separately from Host-observed effects and validation facts."
    );
    var allowReadOnlyCompletion = executionRole == ExecutionContextRole.Supervisor;
    session.RefreshCompletionGate(allowReadOnlyCompletion);
    session.Complete(
      "completed-with-warnings",
      allowReadOnlyCompletion: allowReadOnlyCompletion
    );
    captureRoleResult?.Invoke(roleResultSegment.ToString());
    var summary = session.CreateSummary();
    var responseTail = CreateAuthoritativeStatus(summary.CompletionStatus);
    var visibleAnswer = string.IsNullOrWhiteSpace(answer.ToString())
      ? responseTail
      : answer + "\n\n---\n" + responseTail;
    yield return new ChatStreamEvent(
      requestId,
      "response.completed",
      DateTimeOffset.UtcNow,
      $"{harnessDefinition.DisplayName} turn completed; Agentic Router recorded only Host-observed facts.",
      null,
      model,
      intention,
      stopwatch.ElapsedMilliseconds,
      _markdownRenderer.Render(visibleAnswer),
      null,
      ExecutionSession: summary,
      Citations: webCitations,
      ContextUsage: latestContextUsage,
      ResponseSegmentHtml: responseSegment.Length == 0
        ? null
        : _markdownRenderer.Render(responseSegment.ToString()),
      ResponseTail: responseTail,
      ResponseTailHtml: _markdownRenderer.Render(responseTail),
      SpecialistCompletion: answer.ToString()
    );
  }

  private static void RecordHarnessObservations(
    ExecutionSession session, IReadOnlyList<ExecutionFileChange> observed,
    IReadOnlyList<ExecutionFileChange>? alreadyRecorded)
  {
    HarnessWorkspaceObserver.Record(session, alreadyRecorded is null ? observed : observed.Where(change =>
      !alreadyRecorded.Any(previous => previous.RelativePath == change.RelativePath
        && previous.Operation == change.Operation && previous.FinalHash == change.FinalHash)).ToArray());
  }

  private async IAsyncEnumerable<HarnessEvent> ObserveHarnessInferenceAsync(
    IAgentHarnessTransport harness, HarnessTurnRequest request, ExecutionSession session, string turnKey, OllamaContextResolution runtime,
    bool recovery, bool outputLimitRecovery, [EnumeratorCancellation] CancellationToken cancellationToken, Action? confirmSteering = null)
  {
    await using var reservation = request.Provider == ModelProviderIds.OllamaLocal
      ? await _ollamaClient.ReserveInferenceAsync(request.ProviderEndpoint!, request.Model, cancellationToken)
      : null;
    if (request.Provider == ModelProviderIds.OllamaLocal && runtime.Performance?.HasRequestOptions == true)
      yield return new HarnessEvent("runtime.performance-configured",
        $"Host native Ollama translation preserves configured draft tokens={runtime.Performance.DraftTokens?.ToString() ?? "Auto"}, batch size={runtime.Performance.BatchSize?.ToString() ?? "Auto"}, context={runtime.EffectiveContextTokens}, keep_alive={runtime.KeepAlive}.",
        harnessId: request.HarnessId);
    var inferenceUsage = UsageContext(new ProviderModelReference(request.Provider, request.Model).Qualified,
      UsageModelRoles.Specialist, "harness-inference");
    using var observation = await _harnessInference.BeginAsync(
      request.HarnessId, request.ProviderEndpoint!, session, turnKey, cancellationToken,
      request.ContextWindowTokens is > 0 ? ExecutionProgressPolicy.OutputTokenLimit(request.ContextWindowTokens.Value) : null,
      _inferenceProgressObserver, runtime,
      disableThinking: request.ModelSupportsReasoning && request.RequestedEffort == ModelEffortLevels.None,
      provider: request.Provider, model: request.Model,
      usageContext: () => inferenceUsage with
      {
        ProviderAttemptId = Guid.NewGuid().ToString("N"),
        IncidentEventId = Guid.NewGuid().ToString("N"),
        IncidentSequence = _trace.NextSequence()
      },
      disableTools: request.HostCapabilities?.ToolScope.DisableInferenceTools == true);
    yield return new HarnessEvent("output-budget.applied",
      $"Host Execute output limit: 50% of context ({request.ContextWindowTokens / 2} tokens per generation).",
      harnessId: request.HarnessId);
    request = request with { InferenceEndpoint = observation.Endpoint, ProviderEndpoint = observation.Upstream };
    await foreach (var item in recovery || outputLimitRecovery
      ? RunContextRecoveryAsync(harness, request, cancellationToken,
        outputLimitRecovery ? ExecutionProgressPolicy.Exhausted : HarnessContextRecovery.Exhausted)
      : harness.StartTurnAsync(request, cancellationToken))
    {
      if ((item.Type is "assistant.delta" or "reasoning.delta") && !string.IsNullOrEmpty(item.Delta)
        || item.Type is "tool.started" or "tool.requested"
        || item.TerminalState == HarnessTerminalState.Completed)
        confirmSteering?.Invoke();
      yield return ExecutionProgressPolicy.Normalize(item, observation.FinishReason);
    }
  }

  private async IAsyncEnumerable<HarnessEvent> RunContextRecoveryAsync(
    IAgentHarnessTransport harness,
    HarnessTurnRequest request,
    [EnumeratorCancellation] CancellationToken cancellationToken,
    string failureCode = HarnessContextRecovery.Exhausted)
  {
    await using var stream = harness.StartTurnAsync(request, cancellationToken).GetAsyncEnumerator(cancellationToken);
    while (true)
    {
      var next = false;
      HarnessEvent? failure = null;
      try { next = await stream.MoveNextAsync(); }
      catch (Exception exception) when (exception is not OperationCanceledException)
      {
        _logger.LogWarning(exception, "The single context recovery attempt failed for {HarnessId}.", request.HarnessId);
        // Rejoin normal effect observation before emitting the one public terminal error.
        failure = new HarnessEvent("turn.failed",
          message: $"The single Host context recovery attempt failed: {exception.Message}",
          errorCode: failureCode, harnessId: request.HarnessId,
          sessionId: request.SessionId, terminalState: HarnessTerminalState.Failed);
      }
      if (failure is not null) { yield return failure; yield break; }
      if (!next) yield break;
      yield return stream.Current;
    }
  }

  private static bool CanAutomaticallyContinueCodex(
    HarnessDefinition harnessDefinition,
    HarnessEvent failure,
    int attempts
  )
  {
    return attempts == 0
      && string.Equals(
        harnessDefinition.Id,
        HarnessIds.Codex,
        StringComparison.OrdinalIgnoreCase
      )
      && failure.ErrorCode is
        "codex-event-idle-timeout"
        or "codex-provider-stream-idle-timeout"
        or "codex-provider-stream-disconnected"
        or "codex-app-server-exited";
  }

  private async Task<IReadOnlyList<ExecutionFileChange>> ObserveHarnessWorkspaceAsync(
    HarnessWorkspaceObserver observer,
    HarnessDefinition harnessDefinition,
    IReadOnlySet<string> approvedDeletionPaths,
    bool policyAuthorizesDeletion,
    CancellationToken cancellationToken
  )
  {
    const int maximumAttempts = 2;
    for (var attempt = 1; attempt <= maximumAttempts; attempt++)
    {
      try
      {
        return await observer.ObserveAsync(
          approvedDeletionPaths,
          policyAuthorizesDeletion,
          cancellationToken
        );
      }
      catch (HarnessException)
      {
        throw;
      }
      catch (Exception exception) when (
        exception is IOException or UnauthorizedAccessException
        && attempt < maximumAttempts
      )
      {
        _logger.LogWarning(
          exception,
          "Workspace observation attempt {Attempt}/{MaximumAttempts} failed transiently after {HarnessId} completed; retrying once.",
          attempt,
          maximumAttempts,
          harnessDefinition.Id
        );
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
      }
      catch (Exception exception) when (exception is not OperationCanceledException)
      {
        throw new HarnessException(
          $"{harnessDefinition.Id}-workspace-observation-failed",
          $"Agentic Router could not verify the complete workspace state after {harnessDefinition.DisplayName} finished.",
          $"{exception.GetType().Name}: {exception.Message}",
          true,
          exception,
          harnessDefinition.Id
        );
      }
    }

    throw new UnreachableException();
  }

  private static string CreateCodexAutomaticContinuationPrompt(
    HarnessEvent failure,
    ExecutionSession session,
    IReadOnlyList<ExecutionFileChange> observed,
    int attempt
  )
  {
    var summary = session.CreateSummary();
    var completedSteps = summary.Plan?.Steps
      .Where(step => string.Equals(step.Status, "completed", StringComparison.Ordinal))
      .Select(step => $"{step.Id}: {step.Title}")
      .ToArray() ?? [];
    var pendingSteps = summary.Plan?.Steps
      .Where(step => step.Status is not ("completed" or "failed" or "blocked"))
      .Select(step => $"{step.Id}: {step.Title} [{step.Status}]")
      .ToArray() ?? [];
    var changedPaths = observed.Select(change => $"{change.RelativePath} [{change.Operation}]")
      .ToArray();
    var actualCause = failure.Output ?? failure.Message ?? "No additional cause was provided.";

    return TruncateRecoveryContext(
      $"A recoverable Codex transport failure interrupted the previous turn.\n"
        + $"Automatic continuation attempt: {attempt}/1.\n"
        + $"Failure code: {failure.ErrorCode ?? "codex-turn-failed"}.\n"
        + $"Actual cause: {actualCause}\n\n"
        + $"Original user objective:\n{session.Objective}\n\n"
        + "Authoritative Host state after the interruption:\n"
        + $"- Completed Host actions: {session.CompletedActionCount}.\n"
        + $"- Host-observed changed paths: {FormatRecoveryFacts(changedPaths)}.\n"
        + $"- Completed plan steps: {FormatRecoveryFacts(completedSteps)}.\n"
        + $"- Pending plan steps: {FormatRecoveryFacts(pendingSteps)}.\n\n"
        + "Continue the same objective from the current Codex thread. Reinspect the workspace and the Host state above before acting. Do not repeat completed actions or recreate completed plan steps. stepId is optional plan metadata for ordinary actions; Host validation, policy, approval, and workspace state remain authoritative. If the objective is already complete, verify that from current facts and report it."
    );
  }

  private static string FormatRecoveryFacts(IReadOnlyList<string> values)
  {
    return values.Count == 0 ? "none" : string.Join("; ", values);
  }

  private async Task<IReadOnlyList<string>> ResolveHarnessApprovalPathsAsync(
    IReadOnlyList<string>? paths,
    string workspacePath,
    CancellationToken cancellationToken
  )
  {
    if (paths is null || paths.Count == 0)
    {
      throw new LocalActionException(
        "harness-approval-path",
        "A native harness file approval must name at least one explicit path."
      );
    }

    var root = Path.GetFullPath(workspacePath);
    var resolved = new List<string>(paths.Count);
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var path in paths)
    {
      var fullPath = await _workspace.ResolvePathAsync(path, cancellationToken);
      var relative = Path.GetRelativePath(root, fullPath);
      if (
        Path.IsPathFullyQualified(relative)
        || string.Equals(relative, "..", StringComparison.Ordinal)
        || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        || relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal)
      )
      {
        throw new LocalActionException(
          "harness-approval-path",
          "The native harness approval path is outside the active trusted workspace."
        );
      }
      relative = relative.Replace('\\', '/');
      if (seen.Add(relative))
      {
        resolved.Add(relative);
      }
    }
    return resolved;
  }

  private static bool IsNativeRead(HarnessEvent action) => (action.HarnessId, action.Tool) is
    (HarnessIds.ClaudeCode, "Read") or (HarnessIds.OpenCode, "read") or (HarnessIds.QwenCode, "read_file");

  private async Task ObserveNativeEquivalentReadAsync(ExecutionSession session, HarnessEvent input, string? output,
    HashSet<string> observations, CancellationToken cancellationToken)
  {
    if (string.IsNullOrEmpty(output) || input.Arguments is not { ValueKind: JsonValueKind.Object } args)
      return;
    var path = new[] { "file_path", "filePath", "path", "absolute_path" }
      .Select(name => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)
      .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    if (path is null) return;
    try
    {
      var resolved = await _workspace.ResolvePathAsync(path, cancellationToken);
      var info = new FileInfo(resolved);
      if (!info.Exists) return;
      var relative = Path.GetRelativePath(session.WorkspacePath, info.FullName);
      var fingerprint = HostActionFingerprint.Action(input.Tool!, args) + $":{info.Length}:{info.LastWriteTimeUtc.Ticks}:"
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(output)));
      if (observations.Count >= 512 && !observations.Contains(fingerprint)) return;
      if (!observations.Add(fingerprint))
        session.ReportEquivalentRead($"{relative}, same native read arguments and output at an unchanged observed revision.");
    }
    catch (Exception exception) when (exception is LocalActionException or IOException or UnauthorizedAccessException)
    {
      _logger.LogDebug(exception, "A native read did not provide usable workspace evidence for comparison.");
    }
  }

  private static bool WorkspaceReadOnlyPermissionRequiresPaths(string? tool)
  {
    return tool is not null && tool.ToLowerInvariant() is
      "read" or "list" or "glob" or "grep" or "lsp"
      or "read_file" or "read_files" or "list_directory" or "grep_search";
  }

  private static IReadOnlyList<ProviderCitation> MergeCitations(
    IReadOnlyList<ProviderCitation>? current,
    IReadOnlyList<ProviderCitation> added
  )
  {
    return (current ?? [])
      .Concat(added)
      .DistinctBy(citation => citation.Url, StringComparer.Ordinal)
      .ToArray();
  }

  private async Task<WebSearchAttempt> TryWebSearchAsync(
    JsonElement arguments,
    string model,
    string requestPurpose,
    CancellationToken cancellationToken,
    ISet<string>? failedQueries = null
  )
  {
    string? query = null;
    try
    {
      query = WebSearchCapability.ReadQuery(arguments);
      if (failedQueries?.Contains(query) == true)
        throw new LocalActionException("web-search-repeated-failure",
          "The Host skipped a search that already failed with the same query.");
      var context = await _webSearch.SearchAsync(
        query,
        UsageContext(
          model,
          UsageModelRoles.WebSearchSynthesis,
          requestPurpose
        ),
        cancellationToken
      );
      return new WebSearchAttempt(query, context, null);
    }
    catch (Exception failure) when (
      failure is CapabilityException or LocalActionException
    )
    {
      return new WebSearchAttempt(query, null, failure);
    }
  }

  private async IAsyncEnumerable<ChatStreamEvent> ExecuteHarnessHostToolAsync(
    IAgentHarnessTransport harness,
    HarnessDefinition harnessDefinition,
    ChatRequest request,
    string requestId,
    string model,
    string intention,
    Stopwatch stopwatch,
    ExecutionSession session,
    HarnessEvent harnessEvent,
    ISet<string> approvedDeletionPaths,
    ExecutionSettings executionSettings,
    ProjectAwarenessSettings projectAwareness,
    HarnessWorkspaceObserver observer,
    IExecutionActionJournal? actionJournal,
    ExecutionContextRole executionRole,
    Action<IReadOnlyList<ProviderCitation>> captureCitations,
    long availableFileReadTokens,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    if (
      string.IsNullOrWhiteSpace(harnessEvent.ToolCallId)
      || string.IsNullOrWhiteSpace(harnessEvent.Tool)
      || harnessEvent.Arguments is not JsonElement arguments
    )
    {
      throw new HarnessException(
        $"{harnessDefinition.Id}-tool-call-invalid",
        $"{harnessDefinition.DisplayName} sent an incomplete Host tool call.",
        harnessEvent.Message ?? "Dynamic tool request omitted its call id, tool, or arguments.",
        false
      );
    }

    if (harnessEvent.Tool == AgenticRouter.Api.Browser.AgentBrowserService.ToolName)
    {
      var browserResult = new BrowserToolResult();
      await foreach (var item in StreamBrowserActionAsync(request, arguments, requestId, model, intention, stopwatch, browserResult, cancellationToken))
        yield return item;
      await harness.ResolveToolCallAsync(harnessEvent.ToolCallId, browserResult.Succeeded,
        CreateHostActionResult(harnessEvent.Tool, browserResult.Status, browserResult.Output,
          code: browserResult.Failure?.Stage ?? "BROWSER_OBSERVED", effectVerified: browserResult.Result?.EffectVerified == true,
          retryUnchanged: false, evidenceId: harnessEvent.ToolCallId, effectState: browserResult.FailureEffectState).Serialize(), cancellationToken);
      yield break;
    }

    if (harnessEvent.Tool == ToolWindowTurn.ToolName)
    {
      var target = SelectToolWindowTarget(arguments, requestId, model, intention);
      await harness.ResolveToolCallAsync(harnessEvent.ToolCallId, target.Succeeded,
        CreateHostActionResult(harnessEvent.Tool, target.Succeeded ? "completed" : "rejected", target.Result,
          code: target.Succeeded ? "TOOL_WINDOW_TARGET_SELECTED" : "TOOL_WINDOW_TARGET_REJECTED",
          effectVerified: false, evidenceId: harnessEvent.ToolCallId).Serialize(), cancellationToken);
      yield return target.Event;
      yield break;
    }

    if (string.Equals(
      harnessEvent.Tool,
      WebSearchCapability.ToolName,
      StringComparison.Ordinal
    ))
    {
      if (!request.WebSearchEnabled)
      {
        const string unavailable = "Host web_search is unavailable for this model and configured integration.";
        await harness.ResolveToolCallAsync(
          harnessEvent.ToolCallId,
          false,
          CreateHostActionResult(
            harnessEvent.Tool,
            "rejected",
            unavailable,
            code: "WEB_SEARCH_UNAVAILABLE",
            retryUnchanged: false,
            evidenceId: harnessEvent.ToolCallId
          ).Serialize(),
          cancellationToken
        );
        session.RecordToolFailure();
        yield return Event(
          requestId,
          "web.search-unavailable",
          unavailable,
          stopwatch,
          model,
          intention
        );
        yield break;
      }

      yield return Event(
        requestId,
        "web.search-started",
        $"{harnessDefinition.DisplayName} requested Host web search.",
        stopwatch,
        model,
        intention
      );
      var search = await TryWebSearchAsync(
        arguments,
        model,
        "harness-host-web-search",
        cancellationToken
      );
      if (search.Context is not null)
      {
        var web = search.Context;
        captureCitations(web.Citations);
        await harness.ResolveToolCallAsync(
          harnessEvent.ToolCallId,
          true,
          CreateHostActionResult(
            harnessEvent.Tool,
            "completed",
            web.UntrustedContext,
            code: "WEB_SEARCH_COMPLETED",
            effectVerified: false,
            evidenceId: harnessEvent.ToolCallId
          ).Serialize(),
          cancellationToken
        );
        session.RecordToolSuccess();
        yield return Event(
          requestId,
          "web.search-completed",
          $"Host web search returned {web.Citations.Count} bounded HTTPS source(s) to {harnessDefinition.DisplayName}.",
          stopwatch,
          model,
          intention
        );
      }
      else
      {
        var failure = search.Failure ?? new LocalActionException(
          "web-search-failed",
          "Host web search did not return a result."
        );
        await harness.ResolveToolCallAsync(
          harnessEvent.ToolCallId,
          false,
          CreateHostActionResult(
            harnessEvent.Tool,
            "failed",
            failure.Message,
            code: failure is LocalActionException localFailure
              ? localFailure.Stage
              : "WEB_SEARCH_FAILED",
            retryUnchanged: true,
            cause: CreateSanitizedCause(failure),
            evidenceId: harnessEvent.ToolCallId
          ).Serialize(),
          cancellationToken
        );
        session.RecordToolFailure();
        yield return Event(
          requestId,
          "web.search-failed",
          failure.Message,
          stopwatch,
          model,
          intention
        );
      }
      yield break;
    }

    var hasTopLevelPlanStepId = arguments.TryGetProperty(
      "stepId",
      out var stepIdElement
    );
    var planStepId = hasTopLevelPlanStepId
      && stepIdElement.ValueKind == JsonValueKind.String
      ? stepIdElement.GetString()
      : null;
    var actionArguments = RemoveJsonProperty(arguments, "stepId");
    var normalizedNestedPlanStepId = false;
    if (
      !hasTopLevelPlanStepId
      && session.Plan is not null
      && string.Equals(harnessEvent.Tool, "create_files", StringComparison.Ordinal)
      && TryPromoteNestedCreateFilesPlanStepId(
        arguments,
        out var normalizedArguments,
        out var promotedPlanStepId
      )
    )
    {
      actionArguments = normalizedArguments;
      planStepId = promotedPlanStepId;
      normalizedNestedPlanStepId = true;
    }
    var proposal = new LocalActionProposal(
      harnessEvent.Tool,
      actionArguments,
      $"Requested through {harnessDefinition.DisplayName} native tools.",
      PlanStepId: planStepId
    );
    if (normalizedNestedPlanStepId)
    {
      yield return Event(
        requestId,
        "action.input-normalized",
        $"Host promoted the exact nested create_files plan binding '{planStepId}' to the action envelope before validation.",
        stopwatch,
        model,
        intention
      );
    }
    var repeatArguments = CreateRepeatArguments(proposal);
    if (
      session.TryGetDeterministicRepeat(
        proposal.Tool,
        repeatArguments,
        out var repeatedFailure
      )
      && repeatedFailure is not null
    )
    {
      var repeatResult = HostActionResultAdapter.DeterministicRepeat(
        session,
        repeatedFailure
      );
      await harness.ResolveToolCallAsync(
        harnessEvent.ToolCallId,
        false,
        repeatResult.Serialize(),
        cancellationToken
      );
      session.RecordToolFailure();
      yield return Event(
        requestId,
        "action.deterministic-repeat-suppressed",
        $"Host suppressed an unchanged repeat of {proposal.Tool}; previous evidence {repeatedFailure.EvidenceId} remains authoritative.",
        stopwatch,
        model,
        intention
      );
      if (executionRole == ExecutionContextRole.Worker)
      {
        throw new HarnessException(
          "planning-no-progress",
          $"{harnessDefinition.DisplayName} repeated the identical invalid {proposal.Tool} proposal.",
          $"The Host suppressed the repeated proposal after deterministic failure {repeatedFailure.FailureCode}; supervision must choose a materially different recovery path.",
          true,
          harnessId: harnessDefinition.Id
        );
      }
      yield break;
    }
    if (proposal.Tool == "get_execution_plan")
    {
      var currentPlan = session.Plan;
      var planOutput = currentPlan is null
        ? "This execution session has no accepted plan."
        : "Returned the current authoritative Host plan.";
      await harness.ResolveToolCallAsync(
        harnessEvent.ToolCallId,
        true,
        CreateHostActionResult(
          proposal.Tool,
          "completed",
          planOutput,
          code: currentPlan is null ? "PLAN_ABSENT" : "PLAN_RETRIEVED",
          effectVerified: false,
          evidenceId: harnessEvent.ToolCallId,
          includeFullPlan: true
        ).Serialize(),
        cancellationToken
      );
      session.RecordToolSuccess();
      yield return Event(
        requestId,
        "execution-plan-read",
        planOutput,
        stopwatch,
        model,
        intention
      );
      yield break;
    }
    if (proposal.Tool is "create_execution_plan" or "revise_execution_plan")
    {
      var failure = TryApplyExecutionPlan(proposal, projectAwareness, out var plan);
      if (failure is not null)
      {
        var output = FormatExecutionFailure(failure);
        var rejectedResult = CreateHostActionResult(
          proposal.Tool,
          "rejected",
          output,
          code: failure.Stage,
          retryUnchanged: false,
          cause: CreateSanitizedCause(failure),
          evidenceId: harnessEvent.ToolCallId,
          includeFullPlan: true
        );
        var harnessOutput = rejectedResult.Serialize();
        session.RecordDeterministicFailure(
          proposal.Tool,
          repeatArguments,
          rejectedResult.Code,
          harnessEvent.ToolCallId,
          "Revise the existing plan or change the plan-management arguments before retrying.",
          rejectedResult
        );
        await harness.ResolveToolCallAsync(
          harnessEvent.ToolCallId,
          false,
          harnessOutput,
          cancellationToken
        );
        session.RecordToolFailure();
        session.AddWarning($"{proposal.Tool} rejected: {output}");
        yield return Event(
          requestId,
          "action.input-rejected",
          $"Host rejected {proposal.Tool}: {output}",
          stopwatch,
          model,
          intention
        );
        yield break;
      }
      var accepted = JsonSerializer.Serialize(plan);
      var acceptedOutput = CreateHostActionResult(
        proposal.Tool,
        "completed",
        $"Accepted Host plan:\n{accepted}",
        code: proposal.Tool == "create_execution_plan"
          ? "PLAN_CREATED"
          : "PLAN_REVISED",
        effectVerified: false,
        evidenceId: harnessEvent.ToolCallId,
        includeFullPlan: true
      ).Serialize();
      await harness.ResolveToolCallAsync(
        harnessEvent.ToolCallId,
        true,
        acceptedOutput,
        cancellationToken
      );
      session.RecordToolSuccess();
      yield return Event(
        requestId,
        proposal.Tool == "create_execution_plan"
          ? "execution-plan-created"
          : "execution-plan-revised",
        proposal.Tool == "create_execution_plan"
          ? $"Execution plan created with {plan!.Steps.Count} steps."
          : "Execution plan revised; completed and failed steps were preserved.",
        stopwatch,
        model,
        intention
      );
      ThrowIfAutomaticSupervisionRequired(
        request,
        session,
        plan!,
        executionSettings.MaxDirectPlanSteps
      );
      yield break;
    }
    var instructionFailure = await ApplyInstructionsForProposalAsync(
      proposal,
      cancellationToken
    );
    var validation = instructionFailure is null
      ? await TryValidateAsync(
        () => _actionService.ValidateAsync(
        proposal,
        session,
        cancellationToken
      )
      )
      : new ValidationAttempt(null, instructionFailure);
    if (validation.Action is null)
    {
      var failure = validation.Failure ?? new LocalActionException(
        "action-validation",
        $"The Host rejected the {harnessDefinition.DisplayName} tool arguments."
      );
      var output = FormatExecutionFailure(failure);
      var rejectedResult = CreateHostActionResult(
        proposal.Tool,
        "rejected",
        output,
        code: failure.Stage,
        retryUnchanged: false,
        cause: CreateSanitizedCause(failure),
        evidenceId: harnessEvent.ToolCallId
      );
      var harnessOutput = rejectedResult.Serialize();
      session.RecordDeterministicFailure(
        proposal.Tool,
        repeatArguments,
        rejectedResult.Code,
        harnessEvent.ToolCallId,
        "Change the tool arguments or relevant workspace state before retrying.",
        rejectedResult
      );
      await harness.ResolveToolCallAsync(
        harnessEvent.ToolCallId,
        false,
        harnessOutput,
        cancellationToken
      );
      session.RecordToolFailure();
      session.AddWarning($"{harnessEvent.Tool} rejected: {output}");
      yield return Event(
        requestId,
        "action.input-rejected",
        $"Host rejected {harnessEvent.Tool}: {output}",
        stopwatch,
        model,
        intention
      );
      yield break;
    }

    var action = validation.Action;
    var approvalRevised = false;
    var planStepStarted = session.RecordPlanActionStarted(
      action.ActionId,
      action.Tool,
      action.TargetPath,
      action.PlanStepId
    );
    if (planStepStarted)
    {
      yield return Event(
        requestId,
        "execution-step-started",
        $"{harnessDefinition.DisplayName} Host action bound to plan step '{action.PlanStepId}': {action.Summary}.",
        stopwatch,
        model,
        intention
      );
    }
    session.RecordAction(action, "proposed");
    yield return ActionEvent(
      requestId,
      "action.proposed",
      $"Proposed action: {action.Summary}.",
      stopwatch,
      model,
      intention,
      action,
      "proposed",
      false
    );

    var requiresApproval = _approvalPolicy.RequiresApproval(
      action,
      request.ApprovalPolicy
    );
    if (actionJournal is not null)
    {
      await actionJournal.RecordAsync(
        action,
        ExecutionActionJournalPhases.Prepared,
        requiresApproval,
        null,
        cancellationToken
      );
    }
    if (requiresApproval)
    {
      session.RecordApprovalRequested(action.ActionId);
      var decisionTask = _approvalCoordinator.WaitAsync(
        action,
        session.BrowserSessionId,
        session.Id,
        (
          pendingAction,
          editedText,
          revisionCancellationToken
        ) => ValidateApprovalRevisionAsync(
          pendingAction,
          editedText,
          session,
          revisionCancellationToken
        ),
        session.CancellationToken
      );
      if (actionJournal is not null)
      {
        await actionJournal.RecordAsync(
          action,
          ExecutionActionJournalPhases.AwaitingApproval,
          true,
          null,
          cancellationToken
        );
      }
      yield return ActionEvent(
        requestId,
        "action.awaiting-approval",
        $"Waiting for approval: {action.Summary}.",
        stopwatch,
        model,
        intention,
        action,
        "awaiting-approval",
        true
      );
      var decision = await decisionTask;
      session.RecordApprovalResolved(action.ActionId);
      action = decision.Action;
      if (decision.Revised)
      {
        approvalRevised = true;
        session.RecordAction(action, "revised", "The pending batch was edited and revalidated by the Host.");
        if (actionJournal is not null)
        {
          await actionJournal.RecordAsync(
            action,
            ExecutionActionJournalPhases.Prepared,
            true,
            null,
            cancellationToken
          );
        }
        yield return ActionEvent(
          requestId,
          "action.revised",
          $"Edited batch validated: {action.Summary}.",
          stopwatch,
          model,
          intention,
          action,
          "revised",
          true
        );
      }
      if (!decision.Approved)
      {
        const string rejection = "The user rejected this Host batch action. It was not executed.";
        session.RecordAction(action, "rejected", rejection);
        if (actionJournal is not null)
        {
          await actionJournal.RecordAsync(
            action,
            ExecutionActionJournalPhases.Rejected,
            true,
            rejection,
            cancellationToken
          );
        }
        var planStepBlocked = session.RecordPlanActionResult(
          action.ActionId,
          action.Tool,
          "blocked"
        );
        session.RecordApprovalResolution();
        var harnessRejection = CreateHostActionResult(
          action.Tool,
          "rejected",
          rejection,
          action,
          HostActionCodes.ApprovalRejected,
          retryUnchanged: false,
          evidenceId: harnessEvent.ToolCallId
        ).Serialize();
        await harness.ResolveToolCallAsync(
          harnessEvent.ToolCallId,
          false,
          harnessRejection,
          cancellationToken
        );
        if (planStepBlocked)
        {
          yield return Event(
            requestId,
            "execution-step-blocked",
            $"Plan step blocked because the {harnessDefinition.DisplayName} Host action was rejected: {action.Summary}.",
            stopwatch,
            model,
            intention
          );
        }
        yield return ActionEvent(
          requestId,
          "action.rejected",
          $"Action rejected: {action.Summary}.",
          stopwatch,
          model,
          intention,
          action,
          "rejected",
          true
        );
        yield break;
      }
      session.RecordApprovalResolution();
      yield return ActionEvent(
        requestId,
        "action.approved",
        $"Action approved: {action.Summary}.",
        stopwatch,
        model,
        intention,
        action,
        "approved",
        true
      );
    }
    else
    {
      yield return ActionEvent(
        requestId,
        "action.approved",
        $"Action approved by policy: {action.Summary}.",
        stopwatch,
        model,
        intention,
        action,
        "approved",
        false
      );
    }

    yield return ActionEvent(
      requestId,
      "action.execution-started",
      $"Executing: {action.Summary}.",
      stopwatch,
      model,
      intention,
      action,
      "executing",
      requiresApproval
    );
    var hostGitMutation = !action.ReadOnly && action.Tool.StartsWith(
      "git_",
      StringComparison.Ordinal
    );
    if (hostGitMutation)
    {
      await observer.VerifyProtectedGitUnchangedAsync(cancellationToken);
    }
    if (actionJournal is not null)
    {
      await actionJournal.RecordAsync(
        action,
        ExecutionActionJournalPhases.InFlight,
        requiresApproval,
        null,
        cancellationToken
      );
    }
    var execution = await TryExecuteAsync(
      () => _actionService.ExecuteAsync(action, session, cancellationToken, availableFileReadTokens)
    );
    session.RecordHostOrchestration(
      Math.Max(0, execution.DurationMilliseconds - (execution.Result?.Process?.DurationMilliseconds ?? 0))
    );
    if (hostGitMutation)
    {
      await observer.AcceptHostGitMutationAsync(cancellationToken);
    }
    if (execution.Result?.Succeeded == true)
    {
      var result = execution.Result;
      session.RecordAction(action, "completed", result.Output, result.SearchEvidenceKeys);
      if (actionJournal is not null)
      {
        await actionJournal.RecordAsync(
          action,
          ExecutionActionJournalPhases.Committed,
          requiresApproval,
          result.Output,
          cancellationToken
        );
      }
      session.RecordToolSuccess();
      if (action.Tool == "delete_paths")
      {
        foreach (var change in action.PendingFileChanges ?? [])
        {
          approvedDeletionPaths.Add(change.RelativePath.Replace('\\', '/'));
        }
      }
      bool? planStepCompleted = null;
      if (session.Plan is not null)
      {
        planStepCompleted = session.RecordPlanActionResult(
          action.ActionId,
          action.Tool,
          "completed"
        );
      }
      var harnessResult = CreateHostActionResult(
        action.Tool,
        "completed",
        result.Output,
        action,
        result.Code ?? $"{action.Tool}_completed",
        effectVerified: true,
        evidenceId: harnessEvent.ToolCallId,
        effectState: result.EffectState,
        outcome: result.Outcome,
        changed: result.Changed,
        postconditionSatisfied: result.PostconditionSatisfied,
        nextActions: result.NextActions,
        additionalFacts: result.AdditionalFacts
      ).Serialize();
      await harness.ResolveToolCallAsync(
        harnessEvent.ToolCallId,
        true,
        harnessResult,
        cancellationToken
      );
      if (planStepCompleted is bool completed)
      {
        yield return Event(
          requestId,
          completed
            ? "execution-step-completed"
            : "execution-step-effect-unproven",
          completed
            ? $"Bound plan step completed from the {harnessDefinition.DisplayName} Host action's proven effect: {action.Summary}."
            : $"Bound plan step remains in progress because the {harnessDefinition.DisplayName} Host action's required effect was not proven: {action.Summary}.",
          stopwatch,
          model,
          intention
        );
      }
      yield return ActionEvent(
        requestId,
        result.EventType,
        FormatActivityOutput(action, result.Output),
        stopwatch,
        model,
        intention,
        action,
        "completed",
        requiresApproval,
        result.Output
      );
      if (session.RecordSearchResult(result.SearchAddsEvidence, atBatchBoundary: true))
        yield return Event(requestId, "tools.search-repeated", "Several successful searches returned the same evidence.", stopwatch, model, intention);
      yield break;
    }

    var exception = execution.Failure ?? new LocalActionException(
      execution.Result?.Code ?? "action-execution",
      execution.Result?.Output ?? "The Host action did not complete."
    );
    var failureOutput = execution.Result?.Output ?? FormatExecutionFailure(exception);
    session.RecordAction(action, "failed", failureOutput);
    if (actionJournal is not null)
    {
      await actionJournal.RecordAsync(
        action,
        ExecutionActionJournalPhases.Failed,
        requiresApproval,
        failureOutput,
        cancellationToken
      );
    }
    session.RecordToolFailure();
    session.AddWarning($"{action.Tool} failed: {failureOutput}");
    var failureCode = execution.Result?.Code ?? exception.Stage;
    var retryUnchanged = execution.Result?.RetryUnchanged
      ?? IsRetryableWithoutStateChange(exception);
    var failedResult = CreateHostActionResult(
      action.Tool,
      "failed",
      failureOutput,
      action,
      failureCode,
      effectVerified: false,
      retryUnchanged: retryUnchanged,
      cause: CreateSanitizedCause(exception),
      evidenceId: harnessEvent.ToolCallId,
      effectState: execution.Result?.EffectState,
      outcome: execution.Result?.Outcome,
      changed: execution.Result?.Changed,
      postconditionSatisfied: execution.Result?.PostconditionSatisfied,
      nextActions: execution.Result?.NextActions
    );
    var harnessFailure = failedResult.Serialize();
    if (retryUnchanged == false && !approvalRevised)
    {
      session.RecordDeterministicFailure(
        proposal.Tool,
        repeatArguments,
        failedResult.Code,
        harnessEvent.ToolCallId,
        "Change the tool arguments or relevant workspace state before retrying.",
        failedResult
      );
    }
    await harness.ResolveToolCallAsync(
      harnessEvent.ToolCallId,
      false,
      harnessFailure,
      cancellationToken
    );
    yield return ActionEvent(
      requestId,
      "action.execution-error",
      $"{action.Summary}: {failureOutput}",
      stopwatch,
      model,
      intention,
      action,
      "failed",
      requiresApproval,
      failureOutput,
      failureCode
    );
  }

  private async IAsyncEnumerable<ChatStreamEvent> PrepareManagedOllamaAsync(
    string requestId,
    string selectedModel,
    string intention,
    Uri baseUri,
    ApplicationSettings settings,
    int? contextLength,
    Stopwatch stopwatch,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    if (ProviderModelReference.Parse(selectedModel).ProviderId != ModelProviderIds.OllamaLocal) yield break;
    var cache = ModelRuntimePerformance.ResolveKvCacheType(settings, selectedModel,
      _usageModelRevisions.GetValueOrDefault(selectedModel));
    if (!_managedOllamaServers.Plan(baseUri, _usageGpu, settings.DefaultGpu, cache).Managed)
    {
      if (cache != "auto")
        yield return Event(requestId, "runtime.kv-cache-unavailable",
          $"Requested KV cache: {cache}. This external Ollama server keeps its own cache configuration; AR cannot apply this setting.",
          stopwatch, selectedModel, intention);
      yield break;
    }

    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var updates = Channel.CreateUnbounded<ChatStreamEvent>(new UnboundedChannelOptions
    {
      SingleReader = true,
      SingleWriter = false
    });
    var producer = ProduceAsync();
    try
    {
      await foreach (var update in updates.Reader.ReadAllAsync(cancellationToken))
      {
        yield return update;
      }
    }
    finally
    {
      await lifetime.CancelAsync();
      await producer;
    }

    async Task ProduceAsync()
    {
      try
      {
        var recovery = new OllamaStartupRecovery(
          update => updates.Writer.TryWrite(Event(
            requestId, update.Stage, update.Message, stopwatch, selectedModel, intention
          ))
        );
        await _managedOllamaServers.ResolveWithRecoveryAsync(
          baseUri, _usageGpu, settings.DefaultGpu, contextLength, recovery, lifetime.Token,
          ModelRuntimePerformance.ResolveKvCacheType(settings, selectedModel,
            _usageModelRevisions.GetValueOrDefault(selectedModel))
        );
        updates.Writer.TryWrite(Event(requestId, "runtime.kv-cache-configured",
          $"Managed Ollama server KV cache: {cache}. Server configuration applied; effective runner precision is not independently confirmed.",
          stopwatch, selectedModel, intention));
        updates.Writer.TryComplete();
      }
      catch (Exception exception)
      {
        updates.Writer.TryComplete(exception);
      }
    }
  }

  private async Task<PendingUserInputHandle> BeginUserInputAsync(
    ChatRequest request,
    ExecutionSession session,
    string harness,
    IReadOnlyList<UserInputQuestionView> questions,
    CancellationToken cancellationToken
  )
  {
    var browserSessionId = request.BrowserSessionId
      ?? throw new ChatStageException(
        "user-input-session",
        "User input requires an exact browser session.",
        "browserSessionId was missing from the active Execute request.",
        session.SelectedModel,
        null,
        409,
        true
      );
    var pending = await _userInput.BeginAsync(
      browserSessionId,
      session.Id,
      harness,
      questions,
      cancellationToken
    );
    session.MarkAwaitingUserInput();
    return pending;
  }

  private async Task<UserInputOutcome> AwaitUserInputAsync(
    PendingUserInputHandle pending,
    CancellationToken cancellationToken
  )
  {
    try
    {
      return await pending.Completion.WaitAsync(cancellationToken);
    }
    catch
    {
      if (_applicationLifetime.ApplicationStopping.IsCancellationRequested)
      {
        _userInput.AbandonLiveRequest(pending.Request.Id);
      }
      else
      {
        await _userInput.CancelAsync(pending.Request.Id, CancellationToken.None);
      }
      throw;
    }
  }

  private static ChatStreamEvent UserInputEvent(
    string requestId,
    string type,
    string message,
    UserInputRequestView userInput,
    Stopwatch stopwatch,
    string model,
    string intention,
    ExecutionSession session
  )
  {
    return new ChatStreamEvent(
      requestId,
      type,
      DateTimeOffset.UtcNow,
      message,
      null,
      model,
      intention,
      stopwatch.ElapsedMilliseconds,
      null,
      null,
      ExecutionSession: session.CreateSummary(),
      UserInput: userInput
    );
  }

  private static UserInputRequestView ResolvedUserInputRequest(
    UserInputRequestView request,
    UserInputOutcome outcome
  )
  {
    return request with
    {
      CurrentQuestionIndex = Math.Max(0, request.Questions.Count - 1),
      Answers = outcome.Answers
    };
  }

  private static ChatStreamEvent HarnessActionEvent(
    string requestId,
    HarnessEvent harnessEvent,
    HarnessDefinition harnessDefinition,
    string model,
    string intention,
    Stopwatch stopwatch,
    string executionSessionId
  )
  {
    var type = harnessEvent.Type switch
    {
      "tool.started" => "action.started",
      "tool.output" => "action.output",
      "tool.completed" => "action.completed",
      _ => "action.failed"
    };
    var actionState = harnessEvent.State switch
    {
      "running" => "executing",
      "error" => "failed",
      null when type == "action.completed" => "completed",
      null when type == "action.failed" => "failed",
      _ => harnessEvent.State ?? "executing"
    };
    return new ChatStreamEvent(
      requestId,
      type,
      DateTimeOffset.UtcNow,
      harnessEvent.Message,
      null,
      model,
      intention,
      stopwatch.ElapsedMilliseconds,
      null,
      null,
      new LocalActionEvent(
        $"{harnessDefinition.Id}-{harnessEvent.ItemId ?? Guid.NewGuid().ToString("N")}",
        harnessEvent.Tool ?? $"{harnessDefinition.Id}_tool",
        harnessEvent.Message ?? $"{harnessDefinition.DisplayName} tool activity",
        null,
        actionState,
        false,
        executionSessionId,
        ResultOutput: harnessEvent.Output ?? harnessEvent.Delta
      )
    );
  }

  private static ChatStreamEvent HarnessApprovalEvent(
    string requestId,
    string type,
    string message,
    ValidatedLocalAction action,
    string model,
    string intention,
    Stopwatch stopwatch,
    string executionSessionId,
    string state
  )
  {
    return new ChatStreamEvent(
      requestId,
      type,
      DateTimeOffset.UtcNow,
      message,
      null,
      model,
      intention,
      stopwatch.ElapsedMilliseconds,
      null,
      null,
      new LocalActionEvent(
        action.ActionId,
        action.Tool,
        action.Summary,
        action.Preview,
        state,
        true,
        executionSessionId
      )
    );
  }

  private async IAsyncEnumerable<ChatStreamEvent> ExecuteActionsAsync(
    Uri baseUri,
    string model,
    ChatRequest request,
    string requestId,
    string intention,
    Stopwatch stopwatch,
    ExecutionProgress progress,
    bool structuredCoordination,
    int maximumPlanningAttempts,
    ApplicationSettings applicationSettings,
    ExecutionSettings settings,
    ProjectAwarenessSettings projectAwareness,
    int? providerMaximumTokens,
    ExecutionContextRole executionRole,
    Action<string>? captureRoleResult,
    IExecutionActionJournal? actionJournal,
    NativeSteeringTurn? steering,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    using var sessionCancellation = _executionSession is null
      ? null
      : CancellationTokenSource.CreateLinkedTokenSource(
        cancellationToken,
        _executionSession.CancellationToken
      );

    if (sessionCancellation is not null)
    {
      cancellationToken = sessionCancellation.Token;
    }

    var planningFailures = 0;
    var deniedFingerprints = new HashSet<string>(
      StringComparer.Ordinal
    );
    var protocolRepairAttempted = false;
    var semanticRepairAttempted = false;
    string? semanticFailureFingerprint = null;

    var noProgressAttempts = 0;
    var observedSuccessfulActions = new HashSet<string>(StringComparer.Ordinal);
    NativeSteeringTurn.Delivery? steeringDelivery = null;

    await using var toolScheduler = new NativeToolScheduler(cancellationToken, _executionSession);
    if (!structuredCoordination)
      progress.ToolMessages.Add(new OllamaToolMessage("system",
        $"NATIVE_TOOL_EXECUTION_V1: parallel mode={settings.ParallelToolExecution}, limit={settings.MaxConcurrentToolCalls}. "
        + (settings.ParallelToolExecution == "on"
          ? "Actively group independent read operations in one response. " : "Multiple calls per response are accepted. ")
        + "Writes and control operations are sequential barriers. Use existing batch tools where appropriate."));
    while (true)
    {
      var stagedExecution = toolScheduler.MustDrain(progress.PendingToolCalls.FirstOrDefault(), settings)
        ? toolScheduler.Take() : null;
      ValidatedLocalAction action = null!;
      var requiresApproval = false;
      var approvalRevised = false;
      JsonElement? lastRepeatArguments = null;
      string? lastProposedTool = null;
      string? lastToolEvidenceId = null;
      ExecutionAttempt execution;
      // Resume an admitted read without repeating planning, validation or approval.
      if (stagedExecution is not null) goto ConsolidateNativeExecution;
      if (noProgressAttempts >= settings.MaxToolCallsPerTurn)
      {
        var checkpoint = CreateRecoveryCheckpoint(
          executionRole,
          requestId,
          stopwatch,
          model,
          intention,
          $"The execution made {settings.MaxToolCallsPerTurn} consecutive attempts without a new verified effect or observation.",
          cancellationToken
        );
        yield return checkpoint.Event;
        var resolution = await ResolveRecoveryDecisionAsync(
          checkpoint,
          baseUri,
          requestId,
          stopwatch,
          model,
          intention,
          progress,
          cancellationToken
        );

        foreach (var recoveryEvent in resolution.Events)
        {
          yield return recoveryEvent;
        }

        if (!resolution.ContinueExecution)
        {
          yield break;
        }

        noProgressAttempts = 0;
      }

      noProgressAttempts++;
      yield return Event(
        requestId,
        "action.planning-started",
        "Checking whether a local action is needed.",
        stopwatch,
        model,
        intention
      );
      ValidatedLocalAction? validatedAction = null;
      Exception? exhaustedFailure = null;
      var noActionRequired = false;
      var planHandled = false;
      var toolsetHandled = false;
      var proposalCycles = 0;
      var planningFingerprints = new Dictionary<string, int>(
        StringComparer.Ordinal
      );

      while (
        planningFailures < maximumPlanningAttempts
        && proposalCycles < settings.MaxToolCallsPerTurn
      )
      {
        if (toolScheduler.MustDrain(progress.PendingToolCalls.FirstOrDefault(), settings))
        {
          toolsetHandled = true;
          break;
        }
        proposalCycles++;
        var attempt = planningFailures + 1;
        var completionAllowed = CanCompletePlanning(
          progress,
          executionRole == ExecutionContextRole.Supervisor
        );
        PlanningAttempt planning;
        if (progress.PendingToolCalls.TryDequeue(out var pendingCall))
        {
          planning = new PlanningAttempt(pendingCall, null);
        }
        else
        {
          CoordinatorContextFit? preflightFit = null;
          StructuredContextFit? structuredPreflightFit = null;
          SpecialistContextMeasurement specialistMeasurement;
          var compactedForRequest = false;
          var omittedContextBlocks = 0;
          long beforeCompactionTokens;
          long afterCompactionTokens;
          var fileCreationOutputLimit = (structuredCoordination
            ? progress.ToolScope.Allows("create_file")
              || progress.ToolScope.Allows("create_files")
            : progress.GrantedTools.Contains("create_file")
              || progress.GrantedTools.Contains("create_files"))
              ? applicationSettings.Execution.FileCreationOutputTokenLimit
              : null;
          var budget = GetCoordinatorInputBudget(
            applicationSettings,
            model,
            providerMaximumTokens,
            fileCreationOutputLimit,
            progress.ContextRecoveryOutputLimit
          );
          if (structuredCoordination)
          {
            var originalCount = progress.Messages.Count;
            var originalMeasurement = _expertGuidance.MeasureRequest(
              progress.Messages
            );
            beforeCompactionTokens = originalMeasurement.InputTokens;
            var shouldCompact = ShouldCompactContext(
              originalMeasurement,
              budget,
              progress
            );
            var previewFit = originalMeasurement.CompactionEligible
              && progress.LastUnproductiveCompactionTokens != originalMeasurement.InputTokens
              ? _expertGuidance.FitToBudget(
                progress.Messages,
                _executionSession?.CreateCoordinatorStateSummary() ?? "execution-session=unavailable",
                budget.MaximumInputTokens,
                true
              )
              : null;
            structuredPreflightFit = shouldCompact
              ? previewFit ?? _expertGuidance.FitToBudget(
                progress.Messages,
                _executionSession?.CreateCoordinatorStateSummary() ?? "execution-session=unavailable",
                budget.MaximumInputTokens,
                true
              )
              : _expertGuidance.FitToBudget(
              progress.Messages,
              _executionSession?.CreateCoordinatorStateSummary() ?? "execution-session=unavailable",
              budget.MaximumInputTokens
            );
            var mandatoryReduction = originalMeasurement.InputTokens > budget.MaximumInputTokens;
            if (
              shouldCompact
              && structuredPreflightFit.Compacted
              && !structuredPreflightFit.TooLarge
              && (structuredPreflightFit.Outcome == "compacted" || mandatoryReduction)
            )
            {
              ReplaceChatMessages(progress.Messages, structuredPreflightFit.Messages);
              ReplaceMessages(progress.ToolMessages, progress.Messages.Select(ToToolMessage).ToArray());
              compactedForRequest = true;
              progress.ManualCompactionPending = false;
              yield return Event(
                requestId,
                "request-context-compacted",
                $"Structured coordinator context compacted deterministically from {structuredPreflightFit.BeforeTokens} to {structuredPreflightFit.AfterTokens} estimated input tokens.",
                stopwatch,
                model,
                intention
              ) with
              {
                IncidentContextFit = ContextFitView(structuredPreflightFit.AfterTokens, budget)
              };
            }
            else if (shouldCompact && structuredPreflightFit.Compacted)
            {
              progress.LastUnproductiveCompactionTokens = originalMeasurement.InputTokens;
            }
            specialistMeasurement = _expertGuidance.MeasureRequest(
              progress.Messages
            ) with
            {
              CompactionEligible = originalMeasurement.CompactionEligible
            };
            afterCompactionTokens = previewFit?.AfterTokens
              ?? structuredPreflightFit.AfterTokens;
            omittedContextBlocks = Math.Max(
              0,
              originalCount - (previewFit?.Messages.Count ?? progress.Messages.Count)
            );
            progress.ManualCompactionPending = false;
          }
          else
          {
            var planRequired = _executionSession?.Plan is null;
            var originalCount = progress.ToolMessages.Count;
            var originalMeasurement = _actionPlanner.MeasureRequest(
              progress.ToolMessages,
              progress.ToolingProfile,
              progress.GrantedTools,
              planRequired,
              attempt
            );
            beforeCompactionTokens = originalMeasurement.InputTokens;
            var shouldCompact = ShouldCompactContext(
              originalMeasurement,
              budget,
              progress
            );
            var previewFit = originalMeasurement.CompactionEligible
              && progress.LastUnproductiveCompactionTokens != originalMeasurement.InputTokens
              ? _actionPlanner.FitToBudget(
                progress.ToolMessages,
                progress.ToolingProfile,
                progress.GrantedTools,
                _executionSession?.CreateCoordinatorStateSummary() ?? "execution-session=unavailable",
                budget.MaximumInputTokens,
                planRequired,
                attempt,
                completionAllowed,
                true
              )
              : null;
            preflightFit = shouldCompact
              ? previewFit ?? _actionPlanner.FitToBudget(
                progress.ToolMessages,
                progress.ToolingProfile,
                progress.GrantedTools,
                _executionSession?.CreateCoordinatorStateSummary() ?? "execution-session=unavailable",
                budget.MaximumInputTokens,
                planRequired,
                attempt,
                completionAllowed,
                true
              )
              : _actionPlanner.FitToBudget(
              progress.ToolMessages,
              progress.ToolingProfile,
              progress.GrantedTools,
              _executionSession?.CreateCoordinatorStateSummary() ?? "execution-session=unavailable",
              budget.MaximumInputTokens,
              planRequired,
              attempt,
              completionAllowed
            );
            var mandatoryReduction = originalMeasurement.InputTokens > budget.MaximumInputTokens;
            if (
              shouldCompact
              && preflightFit.Compacted
              && !preflightFit.TooLarge
              && (preflightFit.Outcome == "compacted" || mandatoryReduction)
            )
            {
              ReplaceMessages(progress.ToolMessages, preflightFit.Messages);
              compactedForRequest = true;
              progress.ManualCompactionPending = false;
              yield return Event(
                requestId,
                "request-context-compacted",
                $"Coordinator context compacted deterministically from {preflightFit.BeforeTokens} to {preflightFit.AfterTokens} estimated input tokens.",
                stopwatch,
                model,
                intention
              ) with
              {
                IncidentContextFit = ContextFitView(preflightFit, budget)
              };
            }
            else if (shouldCompact && preflightFit.Compacted)
            {
              progress.LastUnproductiveCompactionTokens = originalMeasurement.InputTokens;
            }
            specialistMeasurement = _actionPlanner.MeasureRequest(
              progress.ToolMessages,
              progress.ToolingProfile,
              progress.GrantedTools,
              planRequired,
              attempt
            ) with
            {
              CompactionEligible = originalMeasurement.CompactionEligible
            };
            afterCompactionTokens = previewFit?.AfterTokens
              ?? preflightFit.AfterTokens;
            omittedContextBlocks = Math.Max(
              0,
              originalCount - (previewFit?.Messages.Count ?? progress.ToolMessages.Count)
            );
            progress.ManualCompactionPending = false;
          }

          var contextTooLarge = preflightFit?.TooLarge == true || structuredPreflightFit?.TooLarge == true;
          if (contextTooLarge && progress.ContextRecoveryOutputLimit is int previousRecoveryLimit
            && ExecutionProgressPolicy.ContextRecoveryOutputLimit(
              budget.MaximumContextTokens, budget.ReservedOutputTokens, specialistMeasurement.InputTokens
            ) is int currentRecoveryLimit && currentRecoveryLimit < previousRecoveryLimit)
          {
            // Fit the next inference after retained tool evidence grows. This
            // adjusts admission within the existing recovery limit and window.
            progress.ContextRecoveryOutputLimit = currentRecoveryLimit;
            budget = GetCoordinatorInputBudget(
              applicationSettings, model, providerMaximumTokens, fileCreationOutputLimit, currentRecoveryLimit
            );
            contextTooLarge = false;
          }

          progress.ContextInferenceSequence++;
          var contextSnapshot = CreateSpecialistContextUsage(
            specialistMeasurement,
            budget,
            applicationSettings,
            providerMaximumTokens,
            progress.VisibleMessages,
            progress.OmittedMessages,
            progress.ContextInferenceSequence,
            compactedForRequest,
            beforeCompactionTokens,
            afterCompactionTokens,
            omittedContextBlocks
          );
          progress.LatestContextUsage = contextSnapshot;
          yield return new ChatStreamEvent(
            requestId,
            "context.usage",
            DateTimeOffset.UtcNow,
            $"Specialist inference {progress.ContextInferenceSequence}: estimated input {contextSnapshot.InputTokens} tokens; required context {contextSnapshot.RequiredContextTokens} of {contextSnapshot.EffectiveLimitTokens}.",
            null,
            model,
            intention,
            stopwatch.ElapsedMilliseconds,
            null,
            null,
            ContextUsage: contextSnapshot
          );

          if (contextTooLarge)
          {
            var remainingInput = preflightFit?.AfterTokens ?? structuredPreflightFit!.AfterTokens;
            var coordinationUsageRole = CoordinationUsageRole(
              applicationSettings,
              model
            );
            planning = new PlanningAttempt(
              null,
              ContextItemTooLarge(model, remainingInput, budget, coordinationUsageRole)
            );
          }
          else
          {
            var reasoning = Channel.CreateUnbounded<string>(
              new UnboundedChannelOptions
              {
                SingleReader = true,
                SingleWriter = true
              }
            );

            using var inferenceLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var steeringSignal = steering?.BeginInference();
            var delivery = steeringDelivery;
            var workerCheckIn = delivery?.Request.IsWorkerCheckIn == true;
            Action? confirmSteering = delivery is null ? null : () => steering!.Confirm(delivery);
            var previousGuidance = progress.Guidance;
            async Task<PlanningAttempt> RunPlanningAsync()
            {
              try
              {
                return await TryPlanAsync(
                  () => structuredCoordination
                    ? PlanStructuredActionAsync(
                      baseUri,
                      model,
                      progress,
                      CoordinationUsageRole(applicationSettings, model),
                      inferenceLifetime.Token,
                      fileCreationOutputLimit,
                      confirmSteering,
                      workerCheckIn
                    )
                    : _actionPlanner.PlanAsync(
                      baseUri,
                      model,
                      progress.ToolingProfile,
                      progress.ToolMessages,
                      progress.GrantedTools,
                      _executionSession?.Plan is null,
                      attempt,
                      completionAllowed || workerCheckIn,
                      UsageContext(
                        model,
                        CoordinationUsageRole(applicationSettings, model),
                        "local-action-planning"
                      ) with
                      {
                        ContextRecoveryOutputLimit = progress.ContextRecoveryOutputLimit,
                        FirstInferenceTokenObserver = confirmSteering
                      },
                      inferenceLifetime.Token,
                      (
                        delta,
                        token
                      ) => reasoning.Writer.WriteAsync(
                        delta,
                        token
                      ),
                      requestedEffort: progress.ProviderOptions.RequestedEffort,
                      maximumOutputTokens: fileCreationOutputLimit,
                      generationProfile: progress.ProviderOptions.EffectiveGenerationProfile
                    )
                );
              }
              finally
              {
                reasoning.Writer.TryComplete();
              }
            }

            var planningTask = RunPlanningAsync();
            long liveOutputCharacters = 0;
            long lastLiveOutputTokens = 0;
            var lastLiveContextUpdate = TimeSpan.MinValue;
            NativeSteeringTurn.Delivery? redirect;
            try
            {
              while (true)
              {
                var ready = reasoning.Reader.WaitToReadAsync(cancellationToken).AsTask();
                if (steeringSignal is not null && !ready.IsCompletedSuccessfully
                  && await Task.WhenAny(ready, steeringSignal) == steeringSignal)
                  break;
                if (steeringSignal?.IsCompletedSuccessfully == true || !await ready)
                  break;
                var presentation = new StringBuilder();
                while (reasoning.Reader.TryRead(out var delta))
                {
                  presentation.Append(delta);
                }
                if (presentation.Length == 0)
                {
                  continue;
                }
                liveOutputCharacters += presentation.Length;
                var liveOutputTokens = Math.Max(
                  1,
                  (liveOutputCharacters + 2) / 3
                );
                if (
                  lastLiveOutputTokens == 0
                  || liveOutputTokens - lastLiveOutputTokens >= 64
                  || stopwatch.Elapsed - lastLiveContextUpdate >= TimeSpan.FromMilliseconds(500)
                )
                {
                  var liveContext = WithEstimatedLiveContextUsage(
                    contextSnapshot,
                    liveOutputTokens
                  );
                  progress.LatestContextUsage = liveContext;
                  lastLiveOutputTokens = liveOutputTokens;
                  lastLiveContextUpdate = stopwatch.Elapsed;
                  yield return new ChatStreamEvent(
                    requestId,
                    "context.usage",
                    DateTimeOffset.UtcNow,
                    $"Specialist inference {progress.ContextInferenceSequence}: live estimated active context {liveContext.ActiveContextTokens} of {liveContext.EffectiveLimitTokens} tokens.",
                    null,
                    model,
                    intention,
                    stopwatch.ElapsedMilliseconds,
                    null,
                    null,
                    ContextUsage: liveContext
                  );
                }
                yield return Event(
                  requestId,
                  "reasoning.delta",
                  null,
                  stopwatch,
                  model,
                  intention
                ) with
                {
                  ReasoningDelta = presentation.ToString()
                };
              }

              redirect = steering?.EndInference();
              planning = redirect is null ? await planningTask : null!;
            }
            finally
            {
              steering?.EndInference();
              await StopInferenceProducerAsync(planningTask, inferenceLifetime);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (redirect is not null)
            {
              progress.Guidance = previousGuidance;
              if (redirect.Pause is { } pause)
              {
                await pause.WaitForResumeAsync(cancellationToken);
                steeringDelivery = null;
                proposalCycles--;
                continue;
              }
              steeringDelivery = redirect;
              var instruction = new ChatMessage("user", NativeSteeringTurn.MessagePrefix + redirect.Request.Message);
              progress.Messages.Add(instruction);
              progress.ToolMessages.Add(ToToolMessage(instruction));
              yield return Event(requestId, "native.steering-replanning",
                "Native is replanning the active turn with the steering message and previously confirmed tool results.",
                stopwatch, model, intention);
              proposalCycles--;
              continue;
            }

            if (planning.Result is not null)
            {
              confirmSteering?.Invoke();
              steeringDelivery = null;
              if (workerCheckIn && (planning.Result.ExplicitNoAction || planning.Result is { Proposal: null, Batch: null }))
              {
                var reply = planning.Result.AssistantMessage.Content ?? "";
                if (reply.Length > 700) reply = reply[..700];
                var status = new ChatMessage("assistant", reply);
                progress.Messages.Add(status);
                progress.ToolMessages.Add(ToToolMessage(status));
                yield return Event(requestId, "supervision.worker-check-in-reply", reply,
                  stopwatch, model, intention);
                proposalCycles--;
                continue;
              }
            }
          }

          if (planning.Result?.Usage is not null)
          {
            var exactSnapshot = CreateSpecialistContextUsage(
              specialistMeasurement,
              budget,
              applicationSettings,
              providerMaximumTokens,
              progress.VisibleMessages,
              progress.OmittedMessages,
              progress.ContextInferenceSequence,
              compactedForRequest,
              beforeCompactionTokens,
              afterCompactionTokens,
              omittedContextBlocks,
              planning.Result.Usage
            );
            progress.LatestContextUsage = exactSnapshot;
            yield return new ChatStreamEvent(
              requestId,
              "context.usage",
              DateTimeOffset.UtcNow,
              $"Specialist inference {progress.ContextInferenceSequence}: provider-reported input {exactSnapshot.InputTokens} tokens; required context {exactSnapshot.RequiredContextTokens} of {exactSnapshot.EffectiveLimitTokens}.",
              null,
              model,
              intention,
              stopwatch.ElapsedMilliseconds,
              null,
              null,
              ContextUsage: exactSnapshot
            );
          }

        }

        if (planning.Failure is not null)
        {
          if (CanCompleteAfterRejectedUnavailableTool(
            planning.Failure,
            progress
          ))
          {
            const string warning =
              "The specialist proposed an unavailable tool after the Host verified the required mutation effect with no pending mutation step. "
              + "The Host preserved the user's tool-scope boundary and completed from verified workspace facts without executing the rejected proposal.";
            _executionSession?.AddWarning(
              warning
            );
            yield return Event(
              requestId,
              "action.out-of-scope-proposal-skipped",
              warning,
              stopwatch,
              model,
              intention
            );
            noActionRequired = true;
            exhaustedFailure = null;
            break;
          }

          var planningFailureCategory = _planningFailureClassifier.Classify(
            planning.Failure
          );

          if (planningFailureCategory == CoordinatorFailureCategory.ContextFit)
          {
            var runtimeError = (planning.Failure as OllamaRuntimeProfileException)?.Error;
            var providerWindow = (planning.Failure as RoutedProviderException)?.ContextWindowTokens;
            var providerRejectedContext = providerWindow.HasValue;
            var configuredLimit = providerRejectedContext
              ? GetCoordinatorInputBudget(applicationSettings, model, providerMaximumTokens).MaximumContextTokens
              : applicationSettings.Context.ProviderContextTokens;
            var maximum = runtimeError?.MaximumContextTokens ?? Math.Min(providerWindow ?? configuredLimit, configuredLimit);
            var reserved = progress.ContextRecoveryOutputLimit ?? runtimeError?.ReservedOutputTokens ?? (providerRejectedContext
              ? applicationSettings.Context.ReservedResponseTokens
              : applicationSettings.Execution.MaxToolOutputTokens);
            var actualLimit = runtimeError?.EffectiveContextTokens ?? providerWindow;
            var remainingInput = runtimeError?.EstimatedInputTokens
              ?? (progress.LatestContextUsage is { } usage ? (int?)Math.Min(int.MaxValue, usage.InputTokens) : null);
            if (!progress.ContextFailureCompactionAttempted)
            {
              progress.ContextFailureCompactionAttempted = true;
              var inputBudget = Math.Max(1, maximum - reserved);
              var hostState = _executionSession?.CreateCoordinatorStateSummary() ?? "execution-session=unavailable";
              var structuredFit = structuredCoordination
                ? _expertGuidance.FitToBudget(progress.Messages, hostState, inputBudget, forceCompaction: true)
                : null;
              var toolFit = structuredCoordination ? null : _actionPlanner.FitToBudget(
                progress.ToolMessages,
                progress.ToolingProfile,
                progress.GrantedTools,
                hostState,
                inputBudget,
                _executionSession?.Plan is null,
                attempt,
                completionAllowed,
                forceCompaction: true
              );

              var before = structuredFit?.BeforeTokens ?? toolFit!.BeforeTokens;
              var after = structuredFit?.AfterTokens ?? toolFit!.AfterTokens;
              var smallerInput = after < before;
              remainingInput = checked((int)Math.Min(int.MaxValue, Math.Min(before, after)));
              var retryOutput = ExecutionProgressPolicy.ContextRecoveryOutputLimit(maximum, reserved, remainingInput.Value);
              var previousWireOutput = providerRejectedContext
                ? ExecutionProgressPolicy.OutputTokenLimit(maximum)
                : reserved;
              if (retryOutput is int output && (smallerInput || output < previousWireOutput))
              {
                if (smallerInput && structuredFit is not null)
                {
                  ReplaceChatMessages(progress.Messages, structuredFit.Messages);
                  ReplaceMessages(progress.ToolMessages, progress.Messages.Select(ToToolMessage).ToArray());
                }
                else if (smallerInput && toolFit is not null)
                {
                  ReplaceMessages(progress.ToolMessages, toolFit.Messages);
                }

                progress.ContextRecoveryOutputLimit = output;
                yield return Event(
                  requestId,
                  "request-context-compaction-retry",
                  $"Retrying once with {remainingInput} estimated input tokens and up to {output} response tokens (window {maximum}).",
                  stopwatch,
                  model,
                  intention
                ) with
                {
                  IncidentContextFit = new IncidentContextFitView(
                    remainingInput,
                    output,
                    checked((int)Math.Min(int.MaxValue, (long)remainingInput.Value + output)),
                    maximum,
                    actualLimit
                  )
                };
                continue;
              }
            }

            var missing = remainingInput is int input
              ? Math.Max(0, (long)input + Math.Min(ExecutionProgressPolicy.MinimumContextRecoveryOutput, reserved) - maximum)
              : 0;
            var recoveryMessage = missing > 0
              ? $"The required context needs approximately {missing} more tokens. Continue with a larger window or split the input."
              : "Context still exceeds the provider's window. Continue with a larger window or split the input.";
            yield return Event(
              requestId,
              "request-context-exhausted",
              recoveryMessage,
              stopwatch,
              model,
              intention
            ) with
            {
              IncidentContextFit = new IncidentContextFitView(
                remainingInput,
                reserved,
                remainingInput is int estimated
                  ? checked((int)Math.Min(int.MaxValue, (long)estimated + reserved))
                  : runtimeError?.RequiredContextTokens,
                maximum,
                actualLimit
              )
            };

            if ((_executionSession?.CompletedActionCount ?? 0) > 0)
            {
              progress.ContextExhaustionMessage = recoveryMessage;
            }
            else
            {
              progress.Failure = new ChatStageException(
                "request-context-fit", recoveryMessage, planning.Failure.Message, model, intention,
                413, false, planning.Failure, new Dictionary<string, string?>
                {
                  ["code"] = runtimeError?.Code ?? "request-context-does-not-fit",
                  ["estimatedInputTokens"] = remainingInput?.ToString(),
                  ["maximumContextTokens"] = maximum.ToString(),
                  ["additionalContextTokens"] = missing > 0 ? missing.ToString() : null
                }, ProviderModelReference.Parse(model).ProviderId);
            }
            yield break;
          }

          if (planning.Failure is ToolProtocolException protocolFailure)
          {
            _executionSession?.RecordPlanningFailure();
            _logger.LogWarning(
              protocolFailure,
              "Native tool protocol failed for coordinator {Model} on request {RequestId}; identical automatic retries are disabled.",
              model,
              requestId
            );
            yield return Event(
              requestId,
              "action.tool-protocol-error",
              $"Model {model} returned a syntactically invalid native tool call. "
                + "The same prompt and schema will not be retried automatically.",
              stopwatch,
              model,
              intention
            );

            var protocolRecoveryLimitFailure = RecordRecoveryAttempt(
              progress,
              settings,
              protocolFailure.Message,
              model,
              intention
            );

            if (
              !protocolRepairAttempted
              && protocolRecoveryLimitFailure is null
              && planningFailures + 1 < maximumPlanningAttempts
            )
            {
              protocolRepairAttempted = true;
              planningFailures++;
              var protocolCorrection = CreatePlanningCorrection(
                "TOOL_PROTOCOL_CORRECTION",
                protocolFailure
              );
              progress.Messages.Add(
                new ChatMessage(
                  "user",
                  protocolCorrection
                )
              );
              progress.ToolMessages.Add(
                new OllamaToolMessage(
                  "user",
                  protocolCorrection
                )
              );
              yield return Event(
                requestId,
                "action.tool-protocol-repair-requested",
                $"Model {model} received one materially different Host correction after its invalid native tool call. Recovery budget: "
                  + $"{progress.RecoveryAttemptCount}/{settings.MaxRecoveryAttemptsPerTurn}.",
                stopwatch,
                model,
                intention
              );
              continue;
            }

            var checkpoint = CreateRecoveryCheckpoint(
              executionRole,
              requestId,
              stopwatch,
              model,
              intention,
              protocolRecoveryLimitFailure?.TechnicalMessage
                ?? protocolFailure.TechnicalMessage,
              cancellationToken
            );
            yield return checkpoint.Event;
            var resolution = await ResolveRecoveryDecisionAsync(
              checkpoint,
              baseUri,
              requestId,
              stopwatch,
              model,
              intention,
              progress,
              cancellationToken
            );

            foreach (var recoveryEvent in resolution.Events)
            {
              yield return recoveryEvent;
            }

            if (!resolution.ContinueExecution)
            {
              yield break;
            }

            planningFailures = 0;
            exhaustedFailure = null;
            planningFingerprints.Clear();
            continue;
          }

          if (
            planningFailureCategory == CoordinatorFailureCategory.Provider
            && planning.Failure is OllamaProviderException providerFailure
          )
          {
            if (steeringDelivery is { Request.IsWorkerCheckIn: false })
            {
              steering?.Reject(steeringDelivery, new HarnessException(
                providerFailure is RoutedProviderException routed ? routed.Code : providerFailure.Stage,
                $"Steering was not confirmed. {providerFailure.Message} The message remains queued.",
                providerFailure.TechnicalMessage,
                providerFailure.Recoverable,
                providerFailure,
                HarnessIds.Native));
            }
            yield return Event(
              requestId,
              "action.provider-error",
              $"The coordinator provider failed while planning: {providerFailure.Message}",
              stopwatch,
              model,
              intention
            );
            progress.Failure = ToChatException(
              providerFailure,
              model,
              intention
            );
            yield break;
          }

          if (
            planningFailureCategory != CoordinatorFailureCategory.CorrectablePlanning
            || planningFailures + 1 >= maximumPlanningAttempts
          )
          {
          }

          planningFailures++;
          _executionSession?.RecordPlanningFailure();
          exhaustedFailure = planning.Failure;
          var failureFingerprint = string.Concat(
            planning.Failure.GetType().Name,
            ":",
            planning.Failure.Message,
            ":",
            planning.Failure.InnerException?.Message
          );
          planningFingerprints.TryGetValue(
            failureFingerprint,
            out var repeatedCount
          );
          repeatedCount++;
          planningFingerprints[failureFingerprint] = repeatedCount;
          _logger.LogWarning(
            planning.Failure,
            "Local action planning attempt {Attempt} of {MaximumAttempts} failed for request {RequestId}.",
            attempt,
            maximumPlanningAttempts,
            requestId
          );
          var outputLimitFailure = planning.Failure is LocalActionException
          {
            Stage: LocalActionPlanner.OutputLimitStage
          };
          if (outputLimitFailure && _contextRecoveryBudget is not null && !_contextRecoveryBudget.TryConsume())
            repeatedCount = Math.Max(2, repeatedCount);
          if (repeatedCount > 1 && (executionRole == ExecutionContextRole.Worker || outputLimitFailure))
          {
            var outputLimitRepeated = outputLimitFailure;
            progress.Failure = outputLimitRepeated
              ? new ChatStageException(
                "local-action-output-limit",
                "The specialist exhausted its output-token limit after the bounded Host correction budget was consumed.",
                "No proposal was executed. Increasing the configured model output limit or changing the implementation transport is required before retrying this work item.",
                model,
                intention,
                409,
                false,
                planning.Failure
              )
              : CreatePlanningNoProgressFailure(
                model,
                intention,
                "The worker repeated the same invalid planning response after one corrected contract was supplied."
              );
            yield return Event(
              requestId,
              outputLimitRepeated
                ? "action.output-limit-exhausted"
                : "action.planning-no-progress",
              progress.Failure.Message,
              stopwatch,
              model,
              intention
            );
            yield break;
          }
          var recoveryLimitFailure = RecordRecoveryAttempt(
            progress,
            settings,
            planning.Failure.InnerException?.Message
              ?? planning.Failure.Message,
            model,
            intention
          );

          if (recoveryLimitFailure is not null)
          {
            var checkpoint = CreateRecoveryCheckpoint(
              executionRole,
              requestId,
              stopwatch,
              model,
              intention,
              recoveryLimitFailure.TechnicalMessage,
              cancellationToken
            );
            yield return checkpoint.Event;
            var resolution = await ResolveRecoveryDecisionAsync(
              checkpoint,
              baseUri,
              requestId,
              stopwatch,
              model,
              intention,
              progress,
              cancellationToken
            );

            foreach (var recoveryEvent in resolution.Events)
            {
              yield return recoveryEvent;
            }

            if (!resolution.ContinueExecution)
            {
              yield break;
            }

            planningFailures = 0;
            exhaustedFailure = null;
            planningFingerprints.Clear();
            continue;
          }

          if (
            planningFailureCategory == CoordinatorFailureCategory.CorrectablePlanning
            && planningFailures < maximumPlanningAttempts
          )
          {
            var planningCorrection = CreatePlanningCorrection(
              "LOCAL_ACTION_PLANNING_CORRECTION",
              planning.Failure
            );
            progress.Messages.Add(
              new ChatMessage(
                "user",
                planningCorrection
              )
            );
            progress.ToolMessages.Add(
              new OllamaToolMessage(
                "user",
                planningCorrection
              )
            );

            if (!completionAllowed)
            {
              AddCompletionRejectedMessage(
                progress
              );
            }
          }

          if (planningFailures < maximumPlanningAttempts)
          {
            yield return Event(
              requestId,
              "action.planning-retry",
              $"Planning attempt {planningFailures} of {maximumPlanningAttempts} failed: "
                + $"{planning.Failure.Message}"
                + (
                  repeatedCount > 1
                    ? $" The same invalid response was repeated {repeatedCount} times."
                    : string.Empty
                )
                + $" Recovery budget: {progress.RecoveryAttemptCount}/"
                + $"{settings.MaxRecoveryAttemptsPerTurn}."
                + $" Retrying with attempt {planningFailures + 1} of "
                + $"{maximumPlanningAttempts}.",
              stopwatch,
              model,
              intention
            );
            await DelayBeforeRecoveryRetryAsync(
              progress.RecoveryAttemptCount,
              cancellationToken
            );
          }

          continue;
        }

        var planningResult = planning.Result!;
        var proposal = planningResult.Proposal;
        progress.ActiveBatchId = planningResult.BatchId;
        progress.ActiveBatchPosition = planningResult.BatchPosition;
        progress.ActiveToolDurationMilliseconds = null;

        if (
          !progress.RuntimeContextReported
          && planningResult.ContextResolution is not null
        )
        {
          foreach (var contextEvent in RuntimeContextEvents(
            requestId,
            stopwatch,
            model,
            intention,
            planningResult.ContextResolution
          ))
          {
            yield return contextEvent;
          }

          progress.RuntimeContextReported = true;
        }
        else if (!progress.RuntimeContextReported
          && _usageModelRevisions.TryGetValue(model, out var performanceDigest)
          && ModelRuntimePerformance.Resolve(await _settingsStore.GetAsync(cancellationToken), ModelProviderIds.OllamaLocal, model, performanceDigest) is { } performance)
        {
          yield return RuntimePerformanceEvent(requestId, stopwatch, model, intention, performance);
          progress.RuntimeContextReported = true;
        }

        if (planningResult.Batch is { } nativeBatch)
        {
          toolScheduler.ResetPeak();
          _executionSession?.RecordNativeToolBatch(nativeBatch, progress.ContextInferenceSequence);
          _logger.LogInformation("Native tool batch {BatchId}: inference {InferenceSequence}, received {Received}, parsed {Valid}, rejected {Rejected}.",
            nativeBatch.Id, progress.ContextInferenceSequence, nativeBatch.Calls.Count,
            nativeBatch.Calls.Count(call => call.CallFailure is null), nativeBatch.Calls.Count(call => call.CallFailure is not null));
          foreach (var nextCall in nativeBatch.Calls.Skip(1)) progress.PendingToolCalls.Enqueue(nextCall);
          yield return Event(requestId, "tools.batch-created",
            $"Native inference produced {nativeBatch.Calls.Count} tool call(s); each will be validated individually.",
            stopwatch, model, intention) with
          { ExecutionSession = _executionSession?.CreateSummary() };
        }

        if (proposal is null)
        {
          if (
            planningResult.ExplicitNoAction
            && !completionAllowed
          )
          {
            var completionFailure = new LocalActionException(
              "local-action-planning",
              "The coordinator declared that no action was required while the structured specialist brief still has pending actions."
            );
            planningFailures++;
            _executionSession?.RecordPlanningFailure();
            exhaustedFailure = completionFailure;
            var recoveryLimitFailure = RecordRecoveryAttempt(
              progress,
              settings,
              completionFailure.Message,
              model,
              intention
            );

            if (recoveryLimitFailure is not null)
            {
              var checkpoint = CreateRecoveryCheckpoint(
                executionRole,
                requestId,
                stopwatch,
                model,
                intention,
                recoveryLimitFailure.TechnicalMessage,
                cancellationToken
              );
              yield return checkpoint.Event;
              var resolution = await ResolveRecoveryDecisionAsync(
                checkpoint,
                baseUri,
                requestId,
                stopwatch,
                model,
                intention,
                progress,
                cancellationToken
              );

              foreach (var recoveryEvent in resolution.Events)
              {
                yield return recoveryEvent;
              }

              if (!resolution.ContinueExecution)
              {
                yield break;
              }

              planningFailures = 0;
              exhaustedFailure = null;
              planningFingerprints.Clear();
              continue;
            }

            AddCompletionRejectedMessage(
              progress
            );

            if (planningFailures < maximumPlanningAttempts)
            {
              yield return Event(
                requestId,
                "action.planning-retry",
                $"Planning attempt {planningFailures} of {maximumPlanningAttempts} stopped before pending specialist actions were executed. "
                  + $"Recovery budget: {progress.RecoveryAttemptCount}/"
                  + $"{settings.MaxRecoveryAttemptsPerTurn}. "
                  + $"Retrying with attempt {planningFailures + 1} of {maximumPlanningAttempts}.",
                stopwatch,
                model,
                intention
              );
              await DelayBeforeRecoveryRetryAsync(
                progress.RecoveryAttemptCount,
                cancellationToken
              );
            }

            continue;
          }

          _executionSession?.ResetPlanningFailures();
          progress.SpecialistCompletion =
            planningResult.AssistantMessage.Content ?? string.Empty;
          captureRoleResult?.Invoke(progress.SpecialistCompletion);
          noActionRequired = true;
          break;
        }

        if (!progress.ActionIntroductionPublished)
        {
          var introduction = planningResult.ActionIntroduction?.Trim();
          if (string.IsNullOrWhiteSpace(introduction) || introduction.Length > 1_000)
          {
            const string introductionCorrection = "The first tool proposal must include one or two short user-facing sentences "
              + "in the user's language that state how you understood the request and the immediate actions you will take. "
              + "Do not claim results. Return the same action only after adding that brief introduction.";
            var introductionFailure = new LocalActionException(
              "action-introduction-required",
              introductionCorrection
            );
            planningFailures++;
            _executionSession?.RecordPlanningFailure();
            exhaustedFailure = introductionFailure;
            progress.ToolMessages.Add(planningResult.AssistantMessage);
            foreach (var sibling in progress.PendingToolCalls)
            {
              progress.ActiveToolCallId = sibling.CallId;
              progress.ToolMessages.Add(NativeToolResultMessage(progress, sibling.Proposal!.Tool, "rejected",
                introductionCorrection, false, code: "action-introduction-required"));
            }
            progress.PendingToolCalls.Clear();
            progress.ActiveToolCallId = planningResult.CallId;
            progress.ToolMessages.Add(
              NativeToolResultMessage(
                progress,
                proposal.Tool,
                "rejected",
                introductionCorrection,
                effectVerified: false,
                code: "action-introduction-required"
              )
            );
            yield return Event(
              requestId,
              "action.introduction-required",
              "The Host asked the specialist for a brief user-facing summary before allowing the first action.",
              stopwatch,
              model,
              intention
            );
            continue;
          }

          progress.ActionIntroductionPublished = true;
          yield return new ChatStreamEvent(
            requestId,
            "response.delta",
            DateTimeOffset.UtcNow,
            null,
            introduction + "\n",
            model,
            intention,
            stopwatch.ElapsedMilliseconds,
            null,
            null,
            ExecutionSession: _executionSession?.CreateSummary(),
            ContentBlockId: $"action-introduction:{requestId}"
          );
        }

        var proposalRepeatArguments = CreateRepeatArguments(proposal);
        lastRepeatArguments = proposalRepeatArguments;
        lastProposedTool = proposal.Tool;
        lastToolEvidenceId = planningResult.CallId;

        if (planningResult.BatchPosition == 0)
          progress.ToolMessages.Add(planningResult.AssistantMessage);
        progress.ActiveToolCallId = planningResult.CallId;
        if (planningResult.CallFailure is { } callFailure)
        {
          progress.ToolMessages.Add(NativeToolResultMessage(progress, proposal.Tool, "rejected",
            callFailure.Message, false, code: callFailure.Stage, retryUnchanged: false));
          _executionSession?.RecordToolFailure();
          planningFailures++;
          exhaustedFailure = callFailure;
          yield return Event(requestId, "tools.call-rejected", callFailure.Message, stopwatch, model, intention)
            with
          { ExecutionSession = _executionSession?.CreateSummary() };
          continue;
        }

        if (proposal.Tool == LocalActionPlanner.RequestToolsetTool)
        {
          progress.ToolsetRequestCount++;
          var grant = TryGrantToolset(
            proposal,
            progress
          );
          noProgressAttempts--;

          if (grant.Failure is not null)
          {
            planningFailures++;
            _executionSession?.RecordPlanningFailure();
            exhaustedFailure = grant.Failure;
            progress.ToolMessages.Add(
              NativeToolResultMessage(
                progress,
                proposal.Tool,
                "rejected",
                grant.Failure.Message
              )
            );
            yield return Event(
              requestId,
              "agent.toolset-request-rejected",
              $"Tool request rejected: {grant.Failure.Message}",
              stopwatch,
              model,
              intention
            );

            if (progress.ToolsetRequestCount >= MaximumToolsetRequestsPerTurn)
            {
              planningFailures = maximumPlanningAttempts;
              break;
            }

            toolsetHandled = true;
            break;
          }

          foreach (var resolution in grant.Resolutions)
          {
            _executionSession?.RecordToolNameResolution(
              new LocalActionProposal(
                resolution.CanonicalName,
                JsonSerializer.SerializeToElement(
                  new { }
                ),
                null,
                resolution.OriginalName,
                resolution.Source
              ),
              "toolset-granted"
            );
          }

          planningFailures = 0;
          _executionSession?.ResetPlanningFailures();
          var requestedNames = string.Join(
            ", ",
            grant.Resolutions.Select(
              resolution => resolution.Normalized
                ? $"{resolution.OriginalName} → {resolution.CanonicalName}"
                : resolution.OriginalName
            )
          );
          var result = JsonSerializer.Serialize(
            new
            {
              status = "granted",
              requested = grant.Resolutions.Select(
                resolution => new
                {
                  original = resolution.OriginalName,
                  canonical = resolution.CanonicalName,
                  source = resolution.Source
                }
              ),
              grantedTools = progress.GrantedTools.Order(
                StringComparer.Ordinal
              )
            }
          );
          progress.ToolMessages.Add(
            NativeToolResultMessage(
              progress,
              proposal.Tool,
              "completed",
              result,
              false
            )
          );
          yield return Event(
            requestId,
            "agent.toolset-requested",
            $"Agent requested: {requestedNames}.",
            stopwatch,
            model,
            intention
          );
          toolsetHandled = true;
          break;
        }

        if (ShouldRejectReadOnlyProposalWhileCompletionBlocked(proposal))
        {
          var completionFailure = new LocalActionException(
            "completion-facts",
            "The proposed read-only action cannot resolve the Host-verified completion issues."
          );
          _executionSession?.RecordToolNameResolution(
            proposal,
            "rejected-read-only-while-completion-blocked"
          );
          progress.ToolMessages.Add(
            NativeToolResultMessage(
              progress,
              proposal.Tool,
              "rejected",
              completionFailure.Message
            )
          );
          AddCompletionRejectedMessage(
            progress
          );
          planningFailures++;
          _executionSession?.RecordPlanningFailure();
          exhaustedFailure = completionFailure;
          yield return Event(
            requestId,
            "action.read-only-completion-correction",
            "Host rejected a redundant read-only proposal and returned the exact unresolved completion facts. The specialist must make a materially different mutation or state a safe blocker.",
            stopwatch,
            model,
            intention
          );
          continue;
        }

        if (progress.PendingToolCalls.Count == 0 && toolScheduler.Count == 0 && CanCompleteAfterRedundantReadOnlyProposal(proposal, progress))
        {
          const string warning =
            "The specialist proposed another read-only action after the Host verified the requested mutation, reviewed every latest changed file, and found no unresolved completion issue. "
            + "The Host skipped the redundant proposal and completed from verified workspace facts.";
          _executionSession?.RecordToolNameResolution(
            proposal,
            "skipped-redundant-after-completion"
          );
          _executionSession?.AddWarning(warning);
          _executionSession?.RecordNativeToolCall(progress.ActiveBatchId, progress.ActiveToolCallId,
            "skipped", code: "redundant-after-completion");
          yield return Event(
            requestId,
            "action.redundant-read-skipped",
            warning,
            stopwatch,
            model,
            intention
          );
          noActionRequired = true;
          exhaustedFailure = null;
          break;
        }

        if (
          proposal.OriginalTool is not null
          && !string.Equals(
            proposal.OriginalTool,
            proposal.Tool,
            StringComparison.Ordinal
          )
        )
        {
          yield return Event(
            requestId,
            "action.tool-name-normalized",
            $"Tool name normalized: {proposal.OriginalTool} -> {proposal.Tool} "
              + $"({FormatToolResolutionSource(proposal.ToolResolutionSource)}).",
            stopwatch,
            model,
            intention
          );
        }

        if (!progress.ToolingValidated)
        {
          progress.ToolingValidated = true;
          yield return Event(
            requestId,
            "agent.tooling-validated",
            $"Model {model} returned a valid native tool call; tooling is confirmed for this execution path.",
            stopwatch,
            model,
            intention
          );
        }

        if (string.Equals(proposal.Tool, UserInputProtocol.ToolName, StringComparison.Ordinal))
        {
          UserInputBatch? batch = null;
          LocalActionException? userInputFailure = null;
          try
          {
            batch = UserInputProtocol.Parse(proposal.Arguments);
          }
          catch (LocalActionException failure)
          {
            userInputFailure = failure;
          }
          if (userInputFailure is not null)
          {
            progress.ToolMessages.Add(
              NativeToolResultMessage(
                progress,
                proposal.Tool,
                "rejected",
                userInputFailure.Message,
                false,
                code: userInputFailure.Stage,
                evidenceId: planningResult.CallId
              )
            );
            _executionSession?.RecordToolFailure();
            yield return Event(
              requestId,
              "user-input.cancelled",
              userInputFailure.Message,
              stopwatch,
              model,
              intention
            );
            continue;
          }

          var session = _executionSession ?? throw new InvalidOperationException(
            "Native user input requires an active execution session."
          );
          var pending = await BeginUserInputAsync(
            request,
            session,
            HarnessIds.Native,
            batch!.Questions,
            cancellationToken
          );
          yield return UserInputEvent(
            requestId,
            "user-input.requested",
            $"Waiting for {pending.Request.Questions.Count} user answer(s).",
            pending.Request,
            stopwatch,
            model,
            intention,
            session
          );
          var outcome = await AwaitUserInputAsync(pending, cancellationToken);
          session.MarkUserInputResolved();
          var output = outcome.Cancelled
            ? JsonSerializer.Serialize(new { cancelled = true })
            : UserInputProtocol.SerializeAnswers(outcome.Answers);
          progress.ToolMessages.Add(
            NativeToolResultMessage(
              progress,
              proposal.Tool,
              "completed",
              output,
              false,
              code: outcome.Cancelled ? "USER_INPUT_CANCELLED" : "USER_INPUT_SUBMITTED",
              evidenceId: planningResult.CallId
            )
          );
          progress.Messages.Add(new ChatMessage(
            "user",
            HostActionResultAdapter.LegacyCompatibleMessage(
              proposal.Tool,
              "completed",
              CreateHostActionResult(
                proposal.Tool,
                "completed",
                output,
                code: outcome.Cancelled ? "USER_INPUT_CANCELLED" : "USER_INPUT_SUBMITTED",
                effectVerified: false,
                evidenceId: planningResult.CallId
              )
            )
          ));
          _executionSession?.RecordToolSuccess();
          yield return UserInputEvent(
            requestId,
            outcome.Cancelled ? "user-input.cancelled" : "user-input.submitted",
            outcome.Cancelled
              ? "The user cancelled the question batch."
              : $"Submitted {outcome.Answers.Count} answer(s) to Native.",
            ResolvedUserInputRequest(pending.Request, outcome),
            stopwatch,
            model,
            intention,
            session
          );
          continue;
        }

        if (
          _executionSession is not null
          && _executionSession.TryGetDeterministicRepeat(
            proposal.Tool,
            proposalRepeatArguments,
            out var repeatedFailure
          )
          && repeatedFailure is not null
        )
        {
          var repeatResult = HostActionResultAdapter.DeterministicRepeat(
            _executionSession,
            repeatedFailure
          );
          progress.Messages.Add(
            new ChatMessage(
              "user",
              HostActionResultAdapter.LegacyCompatibleMessage(
                proposal.Tool,
                "failed",
                repeatResult
              )
            )
          );
          progress.ToolMessages.Add(
            _toolingProtocol.CreateToolResultMessage(
              progress.ToolingProfile,
              new CanonicalToolResult(
                planningResult.CallId ?? $"host_{Guid.NewGuid():N}",
                proposal.Tool,
                "failed",
                repeatResult.Serialize(),
                false,
                false
              )
            )
          );
          _executionSession.RecordToolFailure();
          yield return Event(
            requestId,
            "action.deterministic-repeat-suppressed",
            $"Host suppressed an unchanged repeat of {proposal.Tool}; previous evidence {repeatedFailure.EvidenceId} remains authoritative.",
            stopwatch,
            model,
            intention
          );
          if (executionRole == ExecutionContextRole.Worker)
          {
            progress.Failure = CreatePlanningNoProgressFailure(
              model,
              intention,
              $"The worker repeated the identical invalid {proposal.Tool} proposal after Host rejection. "
                + repeatedFailure.PreviousResult.Cause?.Message
            );
            yield break;
          }
          RecordRecoveryAttempt(
            progress,
            settings,
            $"Deterministic repeat of {proposal.Tool} after {repeatedFailure.FailureCode}.",
            model,
            intention
          );
          var checkpoint = CreateRecoveryCheckpoint(
            executionRole,
            requestId,
            stopwatch,
            model,
            intention,
            $"The specialist repeated the exact {proposal.Tool} call after deterministic failure {repeatedFailure.FailureCode}; the Host did not invoke it again.",
            cancellationToken
          );
          yield return checkpoint.Event;
          var resolution = await ResolveRecoveryDecisionAsync(
            checkpoint,
            baseUri,
            requestId,
            stopwatch,
            model,
            intention,
            progress,
            cancellationToken
          );
          foreach (var recoveryEvent in resolution.Events)
          {
            yield return recoveryEvent;
          }
          if (!resolution.ContinueExecution)
          {
            yield break;
          }
          planningFailures = 0;
          exhaustedFailure = null;
          planningFingerprints.Clear();
          continue;
        }

        if (proposal.Tool == AgenticRouter.Api.Browser.AgentBrowserService.ToolName)
        {
          var browserResult = new BrowserToolResult();
          await foreach (var item in StreamBrowserActionAsync(request, proposal.Arguments, requestId, model, intention, stopwatch, browserResult, cancellationToken))
            yield return item;
          _executionSession?.RecordNativeToolCall(progress.ActiveBatchId, progress.ActiveToolCallId,
            browserResult.Status, code: browserResult.Failure?.Stage);
          progress.ToolMessages.Add(NativeToolResultMessage(progress, proposal.Tool,
            browserResult.Status, browserResult.Output,
            browserResult.Result?.EffectVerified == true, effectState: browserResult.FailureEffectState));
          var browserControl = CreateHostActionResult(proposal.Tool, browserResult.Status, browserResult.Output,
            code: browserResult.Failure?.Stage ?? "BROWSER_OBSERVED", effectVerified: browserResult.Result?.EffectVerified == true, retryUnchanged: false, effectState: browserResult.FailureEffectState);
          progress.Messages.Add(new ChatMessage("user", HostActionResultAdapter.LegacyCompatibleMessage(
            proposal.Tool, browserResult.Status, browserControl)));
          if (browserResult.Succeeded)
          {
            planningFailures = 0;
            noProgressAttempts = 0;
            _executionSession?.ResetPlanningFailures();
          }
          // This was an executed Host action, not another planning proposal.
          toolsetHandled = true;
          break;
        }

        if (proposal.Tool == ToolWindowTurn.ToolName)
        {
          var target = SelectToolWindowTarget(proposal.Arguments, requestId, model, intention);
          progress.ToolMessages.Add(NativeToolResultMessage(progress, proposal.Tool,
            target.Succeeded ? "completed" : "rejected", target.Result));
          var targetResult = CreateHostActionResult(proposal.Tool, target.Succeeded ? "completed" : "rejected",
            target.Result, code: target.Succeeded ? "TOOL_WINDOW_TARGET_SELECTED" : "TOOL_WINDOW_TARGET_REJECTED",
            effectVerified: false, retryUnchanged: false);
          progress.Messages.Add(new ChatMessage("user", HostActionResultAdapter.LegacyCompatibleMessage(
            proposal.Tool, target.Succeeded ? "completed" : "rejected", targetResult)));
          if (target.Succeeded) { _executionSession?.RecordToolSuccess(); planningFailures = 0; }
          else _executionSession?.RecordToolFailure();
          yield return target.Event;
          continue;
        }

        if (string.Equals(
          proposal.Tool,
          WebSearchCapability.ToolName,
          StringComparison.Ordinal
        ))
        {
          if (!progress.ToolScope.Allows(WebSearchCapability.ToolName))
          {
            const string unavailable = "Host web_search is unavailable for this model and configured integration.";
            progress.ToolMessages.Add(
              NativeToolResultMessage(
                progress,
                proposal.Tool,
                "rejected",
                unavailable
              )
            );
            _executionSession?.RecordToolFailure();
            yield return Event(
              requestId,
              "web.search-unavailable",
              unavailable,
              stopwatch,
              model,
              intention
            );
            continue;
          }

          yield return Event(
            requestId,
            "web.search-started",
            "Native specialist requested Host web search.",
            stopwatch,
            model,
            intention
          );
          var search = await TryWebSearchAsync(
            proposal.Arguments,
            model,
            "native-host-web-search",
            cancellationToken
          );
          if (search.Context is not null)
          {
            var web = search.Context;
            progress.Citations = MergeCitations(
              progress.Citations,
              web.Citations
            );
            var webResult = CreateHostActionResult(
              proposal.Tool,
              "completed",
              web.UntrustedContext,
              code: "WEB_SEARCH_COMPLETED",
              effectVerified: false,
              evidenceId: planningResult.CallId
            );
            progress.Messages.Add(
              new ChatMessage(
                "user",
                HostActionResultAdapter.LegacyCompatibleMessage(
                  proposal.Tool,
                  "completed",
                  webResult
                )
              )
            );
            progress.ToolMessages.Add(
              NativeToolResultMessage(
                progress,
                proposal.Tool,
                "completed",
                web.UntrustedContext,
                false,
                code: webResult.Code,
                evidenceId: planningResult.CallId
              )
            );
            _executionSession?.RecordToolSuccess();
            _executionSession?.ResetPlanningFailures();
            planningFailures = 0;
            yield return Event(
              requestId,
              "web.search-completed",
              $"Host web search returned {web.Citations.Count} bounded HTTPS source(s) to the native specialist.",
              stopwatch,
              model,
              intention
            );
          }
          else
          {
            var failure = search.Failure ?? new LocalActionException(
              "web-search-failed",
              "Host web search did not return a result."
            );
            progress.ToolMessages.Add(
              NativeToolResultMessage(
                progress,
                proposal.Tool,
                "failed",
                failure.Message,
                false,
                code: failure is LocalActionException localFailure
                  ? localFailure.Stage
                  : "WEB_SEARCH_FAILED",
                retryUnchanged: true,
                cause: CreateSanitizedCause(failure),
                evidenceId: planningResult.CallId
              )
            );
            _executionSession?.RecordToolFailure();
            yield return Event(
              requestId,
              "web.search-failed",
              failure.Message,
              stopwatch,
              model,
              intention
            );
          }
          continue;
        }

        ValidationAttempt validation;

        if (proposal.Tool == "get_execution_plan")
        {
          var currentPlan = _executionSession?.Plan;
          var planOutput = currentPlan is null
            ? "This execution session has no accepted plan."
            : "Returned the current authoritative Host plan.";
          var planResult = CreateHostActionResult(
            proposal.Tool,
            "completed",
            planOutput,
            code: currentPlan is null ? "PLAN_ABSENT" : "PLAN_RETRIEVED",
            effectVerified: false,
            evidenceId: planningResult.CallId,
            includeFullPlan: true
          );
          progress.Messages.Add(
            new ChatMessage(
              "user",
              HostActionResultAdapter.LegacyCompatibleMessage(
                proposal.Tool,
                "completed",
                planResult
              )
            )
          );
          progress.ToolMessages.Add(
            NativeToolResultMessage(
              progress,
              proposal.Tool,
              "completed",
              planOutput,
              false,
              code: planResult.Code,
              evidenceId: planningResult.CallId,
              includeFullPlan: true
            )
          );
          _executionSession?.RecordToolSuccess();
          yield return Event(
            requestId,
            "execution-plan-read",
            planOutput,
            stopwatch,
            model,
            intention
          );
          planHandled = true;
          break;
        }

        if (proposal.Tool is "create_execution_plan" or "revise_execution_plan")
        {
          var planFailure = TryApplyExecutionPlan(
            proposal,
            projectAwareness,
            out var plan
          );
          _executionSession?.RecordToolNameResolution(
            proposal,
            planFailure is null
              ? "accepted"
              : "rejected"
          );

          if (planFailure is null)
          {
            if (observedSuccessfulActions.Add(
              HostActionFingerprint.Action(proposal.Tool, proposal.Arguments)
            ))
            {
              noProgressAttempts = 0;
            }
            progress.RefreshPlanManagementTools(hasExecutionPlan: true);
            planningFailures = 0;
            _executionSession?.ResetPlanningFailures();
            yield return Event(
              requestId,
              proposal.Tool == "create_execution_plan"
                ? "execution-plan-created"
                : "execution-plan-revised",
              proposal.Tool == "create_execution_plan"
                ? $"Execution plan created with {plan!.Steps.Count} steps."
                : $"Execution plan revised; completed and failed steps were preserved.",
              stopwatch,
              model,
              intention
            );
            var acceptedPlan = JsonSerializer.Serialize(
              plan
            );
            var acceptedOutput = $"Accepted Host plan:\n{acceptedPlan}";
            var planResult = CreateHostActionResult(
              proposal.Tool,
              "completed",
              acceptedOutput,
              code: proposal.Tool == "create_execution_plan"
                ? "PLAN_CREATED"
                : "PLAN_REVISED",
              effectVerified: false,
              evidenceId: planningResult.CallId,
              includeFullPlan: true
            );
            progress.Messages.Add(
              new ChatMessage(
                "user",
                HostActionResultAdapter.LegacyCompatibleMessage(
                  proposal.Tool,
                  "completed",
                  planResult
                )
              )
            );
            progress.ToolMessages.Add(
              NativeToolResultMessage(
                progress,
                proposal.Tool,
                "completed",
                acceptedOutput,
                false,
                code: planResult.Code,
                evidenceId: planningResult.CallId,
                includeFullPlan: true
              )
            );
            progress.RecoveryAttemptCount = 0;
            planHandled = true;
            if (_executionSession is not null)
            {
              ThrowIfAutomaticSupervisionRequired(
                request,
                _executionSession,
                plan!,
                settings.MaxDirectPlanSteps
              );
            }
            break;
          }

          validation = new ValidationAttempt(
            null,
            planFailure
          );
        }
        else
        {
          if (!progress.ToolScope.Allows(proposal.Tool))
          {
            validation = new ValidationAttempt(
              null,
              new LocalActionException(
                "action-tool-scope",
                $"Tool '{proposal.Tool}' is outside the Host-owned tool scope for this user request. "
                  + "Choose one of the tools offered for the current turn."
              )
            );
          }
          else
          {
            var instructionFailure = await ApplyInstructionsForProposalAsync(
              proposal,
              cancellationToken
            );
            validation = instructionFailure is null
              ? await TryValidateAsync(
                () => _actionService.ValidateAsync(
                  proposal,
                  _executionSession,
                  cancellationToken
                )
              )
              : new ValidationAttempt(
                null,
                instructionFailure
              );
          }

          _executionSession?.RecordToolNameResolution(
            proposal,
            validation.Failure is null
              ? "accepted"
              : "rejected"
          );
        }

        if (validation.Failure is null)
        {
          planningFailures = 0;
          protocolRepairAttempted = false;
          semanticRepairAttempted = false;
          semanticFailureFingerprint = null;
          _executionSession?.ResetPlanningFailures();
          validatedAction = validation.Action;
          break;
        }

        var exception = validation.Failure;
        var validationResult = CreateHostActionResult(
          proposal.Tool,
          "rejected",
          exception.Message,
          code: exception.Stage,
          effectVerified: false,
          retryUnchanged: false,
          cause: CreateSanitizedCause(exception),
          evidenceId: planningResult.CallId
        );
        progress.ToolMessages.Add(
          NativeToolResultMessage(
            progress,
            proposal.Tool,
            "rejected",
            exception.Message,
            false,
            code: validationResult.Code,
            retryUnchanged: false,
            cause: validationResult.Cause,
            evidenceId: planningResult.CallId
          )
        );
        _executionSession?.RecordDeterministicFailure(
          proposal.Tool,
          proposalRepeatArguments,
          validationResult.Code,
          planningResult.CallId ?? $"host_{Guid.NewGuid():N}",
          "Change the tool arguments or relevant workspace state before retrying.",
          validationResult
        );
        _logger.LogWarning(
          exception,
          "Local action proposal {Tool} failed validation for request {RequestId}.",
          proposal.Tool,
          requestId
        );

        var failureCategory = _planningFailureClassifier.Classify(
          exception
        );
        if (
          failureCategory is CoordinatorFailureCategory.PolicyDenied
            or CoordinatorFailureCategory.ToolExecution
          || (
            failureCategory == CoordinatorFailureCategory.SecurityDenied
            && exception.Stage == "path-validation"
          )
        )
        {
          var rejectionStatus = exception.Stage == "target-conflict" ? "failed" : "policy-denied";
          _executionSession?.AddWarning(
            $"Action denied {proposal.Tool}: {exception.Message}"
          );
          var fingerprint = string.Concat(
            proposal.Tool,
            ":",
            proposal.Arguments.GetRawText()
          );

          if (!deniedFingerprints.Add(
            fingerprint
          ))
          {
            var repeatedDenial =
              $"{proposal.Tool}: the coordinator repeated an identical denied proposal; execution remains blocked.";
            yield return Event(
              requestId,
              failureCategory switch
              {
                CoordinatorFailureCategory.SecurityDenied => "action.security-denied",
                CoordinatorFailureCategory.ToolExecution => "action.validation-error",
                _ => "action.policy-denied"
              },
              repeatedDenial,
              stopwatch,
              model,
              intention
            );
            var repeatedDenialResult = CreateHostActionResult(
              proposal.Tool,
              rejectionStatus,
              $"{exception.Message} The repeated action was not executed. Choose a materially different safe alternative.",
              code: exception.Stage,
              effectVerified: false,
              retryUnchanged: false,
              cause: CreateSanitizedCause(exception),
              evidenceId: planningResult.CallId
            );
            var denialMessage = new ChatMessage(
              "user",
              HostActionResultAdapter.LegacyCompatibleMessage(
                proposal.Tool,
                rejectionStatus,
                repeatedDenialResult
              )
            );
            progress.Messages.Add(
              denialMessage
            );
            progress.ToolMessages.Add(
              NativeToolResultMessage(
                progress,
                proposal.Tool,
                rejectionStatus,
                exception.Message,
                false,
                code: exception.Stage,
                retryUnchanged: false,
                cause: CreateSanitizedCause(exception),
                evidenceId: planningResult.CallId
              )
            );
            var checkpoint = CreateRecoveryCheckpoint(
              executionRole,
              requestId,
              stopwatch,
              model,
              intention,
              repeatedDenial,
              cancellationToken
            );
            yield return checkpoint.Event;
            var resolution = await ResolveRecoveryDecisionAsync(
              checkpoint,
              baseUri,
              requestId,
              stopwatch,
              model,
              intention,
              progress,
              cancellationToken
            );

            foreach (var recoveryEvent in resolution.Events)
            {
              yield return recoveryEvent;
            }

            if (!resolution.ContinueExecution)
            {
              yield break;
            }

            planningFailures = 0;
            exhaustedFailure = null;
            planningFingerprints.Clear();
            continue;
          }

          var recoveryLimitFailure = RecordRecoveryAttempt(
            progress,
            settings,
            exception.Message,
            model,
            intention
          );

          if (recoveryLimitFailure is not null)
          {
            var checkpoint = CreateRecoveryCheckpoint(
              executionRole,
              requestId,
              stopwatch,
              model,
              intention,
              recoveryLimitFailure.TechnicalMessage,
              cancellationToken
            );
            yield return checkpoint.Event;
            var resolution = await ResolveRecoveryDecisionAsync(
              checkpoint,
              baseUri,
              requestId,
              stopwatch,
              model,
              intention,
              progress,
              cancellationToken
            );

            foreach (var recoveryEvent in resolution.Events)
            {
              yield return recoveryEvent;
            }

            if (!resolution.ContinueExecution)
            {
              yield break;
            }

            planningFailures = 0;
            exhaustedFailure = null;
            planningFingerprints.Clear();
            continue;
          }

          yield return Event(
            requestId,
            failureCategory switch
            {
              CoordinatorFailureCategory.SecurityDenied => "action.security-denied",
              CoordinatorFailureCategory.ToolExecution => "action.validation-error",
              _ => "action.policy-denied"
            },
            $"{proposal.Tool}: {exception.Message} The action was not permitted and was not executed. "
              + $"The coordinator may propose a corrected safe action. Recovery budget: "
              + $"{progress.RecoveryAttemptCount}/{settings.MaxRecoveryAttemptsPerTurn}.",
            stopwatch,
            model,
            intention
          );
          var deniedResult = CreateHostActionResult(
            proposal.Tool,
            rejectionStatus,
            $"{exception.Message} The action was not executed. Do not repeat the denied proposal; choose a safe alternative inside the trusted workspace.",
            code: exception.Stage,
            effectVerified: false,
            retryUnchanged: false,
            cause: CreateSanitizedCause(exception),
            evidenceId: planningResult.CallId
          );
          progress.Messages.Add(
            new ChatMessage(
              "user",
              HostActionResultAdapter.LegacyCompatibleMessage(
                proposal.Tool,
                rejectionStatus,
                deniedResult
              )
            )
          );
          progress.ToolMessages.Add(
            NativeToolResultMessage(
              progress,
              proposal.Tool,
              rejectionStatus,
              exception.Message,
              false,
              code: exception.Stage,
              retryUnchanged: false,
              cause: CreateSanitizedCause(exception),
              evidenceId: planningResult.CallId
            )
          );
          await DelayBeforeRecoveryRetryAsync(
            progress.RecoveryAttemptCount,
            cancellationToken
          );
          continue;
        }

        if (failureCategory != CoordinatorFailureCategory.CorrectablePlanning)
        {
          yield return Event(
            requestId,
            "action.validation-error",
            $"{proposal.Tool}: {exception.Message}",
            stopwatch,
            model,
            intention
          );
          progress.Failure = ToChatException(
            exception,
            model,
            intention
          );
          yield break;
        }

        var semanticFingerprint = string.Concat(
          proposal.Tool,
          ":",
          proposal.Arguments.GetRawText(),
          ":",
          exception.Stage,
          ":",
          exception.Message
        );

        if (semanticRepairAttempted)
        {
          var repeated = string.Equals(
            semanticFailureFingerprint,
            semanticFingerprint,
            StringComparison.Ordinal
          );
          exhaustedFailure = exception;
          planningFailures = maximumPlanningAttempts;
          _executionSession?.RecordPlanningFailure();
          yield return Event(
            requestId,
            "agent.coordination-path-change-required",
            repeated
              ? $"Coordinator {model} repeated the identical rejected semantic proposal; the current path is disabled for this turn."
              : $"Coordinator {model} exhausted its single semantic repair attempt; a different coordination path is required.",
            stopwatch,
            model,
            intention
          );

          break;
        }

        semanticRepairAttempted = true;
        semanticFailureFingerprint = semanticFingerprint;
        planningFailures++;
        _executionSession?.RecordPlanningFailure();
        exhaustedFailure = exception;
        var correction = "STRUCTURED_ACTION_CORRECTION\n"
          + $"Tool: {proposal.Tool}\n"
          + $"Rejected contract: {exception.Stage}\n"
          + $"Reason: {exception.Message}\n"
          + "Expected: propose one registered tool with a complete JSON object containing every required non-empty field. "
          + "The rejected action was not executed. Return one materially different corrected proposal.";
        progress.Messages.Add(
          new ChatMessage(
            "user",
            correction
          )
        );
        progress.ToolMessages.Add(
          new OllamaToolMessage(
            "user",
            correction
          )
        );
        yield return Event(
          requestId,
          "action.semantic-repair-requested",
          $"Host rejected {proposal.Tool} and supplied one bounded correction for {exception.Stage}: {exception.Message}",
          stopwatch,
          model,
          intention
        );
        continue;

      }

      if (toolsetHandled || planHandled)
      {
        continue;
      }

      if (noActionRequired)
      {
        yield return Event(
          requestId,
          "action.planning-completed",
          "No further local action is required.",
          stopwatch,
          model,
          intention
        );
        yield break;
      }

      if (validatedAction is null)
      {
        var exception = exhaustedFailure ?? throw new InvalidOperationException(
          "Action planning ended without a result or failure."
        );

        yield return Event(
          requestId,
          "action.planning-exhausted",
          $"Local action planning exhausted its {maximumPlanningAttempts} automatic attempts: {exception.Message}",
          stopwatch,
          model,
          intention
        );
        var checkpoint = CreateRecoveryCheckpoint(
          executionRole,
          requestId,
          stopwatch,
          model,
          intention,
          exception.Message,
          cancellationToken
        );
        yield return checkpoint.Event;
        var resolution = await ResolveRecoveryDecisionAsync(
          checkpoint,
          baseUri,
          requestId,
          stopwatch,
          model,
          intention,
          progress,
          cancellationToken
        );

        foreach (var recoveryEvent in resolution.Events)
        {
          yield return recoveryEvent;
        }

        if (!resolution.ContinueExecution)
        {
          yield break;
        }

        planningFailures = 0;
        continue;
      }

      action = validatedAction with
      {
        ToolBatchId = progress.ActiveBatchId,
        ToolCallId = progress.ActiveToolCallId,
        ToolBatchPosition = progress.ActiveBatchPosition
      };
      _executionSession?.RecordNativeToolCall(progress.ActiveBatchId, progress.ActiveToolCallId,
        "prepared", action.ActionId);

      foreach (var correction in action.Corrections ?? [])
      {
        var correctionSummary = $"Host corrected {action.Tool}.{correction.Field} from "
          + $"'{BoundedCorrectionValue(correction.OriginalValue)}' to "
          + $"'{BoundedCorrectionValue(correction.EffectiveValue)}'. {correction.Reason}";
        _executionSession?.AddWarning(
          correctionSummary
        );
        var correctionMessage = "LOCAL_ACTION_CORRECTION\n"
          + $"Tool: {action.Tool}\n"
          + $"Field: {correction.Field}\n"
          + $"Original: {BoundedCorrectionValue(correction.OriginalValue)}\n"
          + $"Effective: {BoundedCorrectionValue(correction.EffectiveValue)}\n"
          + $"Reason: {correction.Reason}\n"
          + "The Host will execute only the effective value inside the trusted workspace. Continue from that effective value.";
        progress.Messages.Add(
          new ChatMessage(
            "user",
            correctionMessage
          )
        );
        progress.ToolMessages.Add(
          new OllamaToolMessage(
            "user",
            correctionMessage
          )
        );
        yield return Event(
          requestId,
          "action.input-corrected",
          correctionSummary,
          stopwatch,
          model,
          intention
        );
      }

      var appliedInstructions = _executionSession?.CreateReview()
        .AppliedInstructionFiles;

      if (appliedInstructions?.Count > 0)
      {
        yield return Event(
          requestId,
          "repository-instructions-loaded",
          $"Instructions applied to this action: {string.Join(", ", appliedInstructions)}.",
          stopwatch,
          model,
          intention
        );
      }

      var planStepStarted = _executionSession?.RecordPlanActionStarted(
        action.ActionId,
        action.Tool,
        action.TargetPath,
        action.PlanStepId
      ) == true;
      if (planStepStarted)
      {
        yield return Event(
          requestId,
          "execution-step-started",
          $"Specialist action bound to Host plan step '{action.PlanStepId}': {action.Summary}.",
          stopwatch,
          model,
          intention
        );
      }
      _executionSession?.RecordAction(
        action,
        "proposed"
      );
      _logger.LogInformation(
        "Local action {ActionId} proposed for request {RequestId}: {Tool} {Summary}.",
        action.ActionId,
        requestId,
        action.Tool,
        action.Summary
      );
      yield return ActionEvent(
        requestId,
        "action.proposed",
        $"Proposed action: {action.Summary}.",
        stopwatch,
        model,
        intention,
        action,
        "proposed",
        false
      );
      requiresApproval = _approvalPolicy.RequiresApproval(
        action,
        request.ApprovalPolicy
      );
      if (actionJournal is not null)
      {
        await actionJournal.RecordAsync(
          action,
          ExecutionActionJournalPhases.Prepared,
          requiresApproval,
          null,
          cancellationToken
        );
      }

      if (requiresApproval)
      {
        _executionSession!.RecordApprovalRequested(action.ActionId);
        var decisionTask = _approvalCoordinator.WaitAsync(
          action,
          _executionSession!.BrowserSessionId,
          _executionSession.Id,
          (
            pendingAction,
            editedText,
            revisionCancellationToken
          ) => ValidateApprovalRevisionAsync(
            pendingAction,
            editedText,
            _executionSession,
            revisionCancellationToken
          ),
          _executionSession.CancellationToken
        );
        if (actionJournal is not null)
        {
          await actionJournal.RecordAsync(
            action,
            ExecutionActionJournalPhases.AwaitingApproval,
            true,
            null,
            cancellationToken
          );
        }
        yield return ActionEvent(
          requestId,
          "action.awaiting-approval",
          $"Waiting for approval: {action.Summary}.",
          stopwatch,
          model,
          intention,
          action,
          "awaiting-approval",
          true
        );
        var approvalOutcome = await decisionTask;
        _executionSession.RecordApprovalResolved(action.ActionId);
        action = approvalOutcome.Action;
        _executionSession.RecordApprovalResolution();

        if (approvalOutcome.Revised)
        {
          approvalRevised = true;
          _executionSession.RecordAction(
            action,
            "revised",
            "The pending command was edited by the user and revalidated by the Host."
          );
          yield return ActionEvent(
            requestId,
            "action.revised",
            $"Edited command validated: {action.Summary}.",
            stopwatch,
            model,
            intention,
            action,
            "revised",
            true
          );
          if (actionJournal is not null)
          {
            await actionJournal.RecordAsync(
              action,
              ExecutionActionJournalPhases.Prepared,
              true,
              null,
              cancellationToken
            );
          }
        }

        if (!approvalOutcome.Approved)
        {
          _logger.LogInformation(
            "Local action {ActionId} was rejected for request {RequestId}.",
            action.ActionId,
            requestId
          );
          yield return ActionEvent(
            requestId,
            "action.rejected",
            $"Action rejected: {action.Summary}.",
            stopwatch,
            model,
            intention,
            action,
            "rejected",
            true
          );
          progress.Messages.Add(
            ToolResultMessage(
              action,
              "rejected",
              "The user rejected this action. It was not executed."
            )
          );
          progress.ToolMessages.Add(
            NativeToolResultMessage(
              progress,
              action.Tool,
              "rejected",
              "The user rejected this action. It was not executed.",
              false,
              action,
              HostActionCodes.ApprovalRejected,
              false,
              evidenceId: progress.ActiveToolCallId
            )
          );
          _executionSession.RecordAction(
            action,
            "rejected",
            "Rejected by the user."
          );
          if (actionJournal is not null)
          {
            await actionJournal.RecordAsync(
              action,
              ExecutionActionJournalPhases.Rejected,
              true,
              "Rejected by the user.",
              cancellationToken
            );
          }
          var planStepBlocked = _executionSession.RecordPlanActionResult(
            action.ActionId,
            action.Tool,
            "blocked"
          );
          if (planStepBlocked)
          {
            yield return Event(
              requestId,
              "execution-step-blocked",
              $"Plan step blocked because the action was rejected: {action.Summary}.",
              stopwatch,
              model,
              intention
            );
          }
          yield break;
        }

        yield return ActionEvent(
          requestId,
          "action.approved",
          $"Action approved: {action.Summary}.",
          stopwatch,
          model,
          intention,
          action,
          "approved",
          true
        );
      }
      else
      {
        yield return ActionEvent(
          requestId,
          "action.approved",
          $"Action approved by policy: {action.Summary}.",
          stopwatch,
          model,
          intention,
          action,
          "approved",
          false
        );
      }

      yield return ActionEvent(
        requestId,
        "action.execution-started",
        $"Executing: {action.Summary}.",
        stopwatch,
        model,
        intention,
        action,
        "executing",
        requiresApproval
      );
      if (actionJournal is not null)
      {
        await actionJournal.RecordAsync(
          action,
          ExecutionActionJournalPhases.InFlight,
          requiresApproval,
          null,
          cancellationToken
        );
      }

      if (action.Tool == "run_validation_profile")
      {
        yield return Event(
          requestId,
          "validation-started",
          "Running the saved validation profile in configured order.",
          stopwatch,
          model,
          intention
        );
      }

      var schedulingReason = structuredCoordination ? "structured-coordination"
        : settings.ParallelToolExecution == "off" ? "parallel-off"
        : requiresApproval ? "approval-required"
        : !NativeToolScheduler.IsEligibleTool(action.Tool) || !action.ReadOnly ? "sequential-barrier" : "eligible-read";
      _executionSession?.RecordNativeToolCall(progress.ActiveBatchId, progress.ActiveToolCallId,
        "running", action.ActionId, schedulingReason: schedulingReason);
      if (!structuredCoordination && settings.ParallelToolExecution != "off"
        && NativeToolScheduler.IsEligibleTool(action.Tool) && action.ReadOnly && !requiresApproval)
      {
        if (toolScheduler.Count == 0)
        {
          var groupSize = 1 + progress.PendingToolCalls
            .TakeWhile(call => NativeToolScheduler.IsEligible(call, settings)).Count();
          toolScheduler.FileReadBudgetPerCall = Math.Max(1, ExecutionFileReadBudget(
            progress, applicationSettings, model, providerMaximumTokens, structuredCoordination) / groupSize);
        }
        var readBudget = toolScheduler.FileReadBudgetPerCall;
        var admittedAction = action;
        toolScheduler.Start(action, progress.ActiveToolCallId, progress.ActiveBatchId, progress.ActiveBatchPosition,
          lastRepeatArguments, token => _actionService.ExecuteAsync(admittedAction, _executionSession, token,
            admittedAction.Tool is "read_file" or "search_text" ? readBudget : null));
        yield return Event(requestId, "tools.parallel-running",
          $"Native read group: {toolScheduler.Count} admitted, peak active {toolScheduler.PeakConcurrency} (limit {settings.MaxConcurrentToolCalls}).",
          stopwatch, model, intention) with
        {
          ToolExecution = new NativeToolExecutionTelemetry(
            progress.ActiveBatchId, progress.ActiveToolCallId, progress.ActiveBatchPosition, "running",
            toolScheduler.ActiveCount, toolScheduler.PeakConcurrency, settings.MaxConcurrentToolCalls)
        };
        if (!toolScheduler.MustDrain(progress.PendingToolCalls.FirstOrDefault(), settings)) continue;
        stagedExecution = toolScheduler.Take();
      }
    ConsolidateNativeExecution:
      if (stagedExecution is not null)
      {
        action = stagedExecution.Action;
        progress.ActiveToolCallId = stagedExecution.CallId;
        progress.ActiveBatchId = stagedExecution.BatchId;
        progress.ActiveBatchPosition = stagedExecution.Position;
        lastRepeatArguments = stagedExecution.RepeatArguments;
        lastProposedTool = action.Tool;
        lastToolEvidenceId = stagedExecution.CallId;
        var capacityWait = toolScheduler.Count + 1 >= settings.MaxConcurrentToolCalls
          && progress.PendingToolCalls.Count > 0;
        var waitStarted = Stopwatch.GetTimestamp();
        var finished = await stagedExecution.Completion;
        if (capacityWait)
          _executionSession?.RecordNativeToolResourceWait(stagedExecution.BatchId,
            (long)Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds);
        execution = new ExecutionAttempt(finished.Result, finished.Failure, finished.DurationMilliseconds);
        yield return Event(requestId, "tools.call-finished",
          $"{action.Tool}: {finished.DurationMilliseconds} ms; peak active {toolScheduler.PeakConcurrency}.",
          stopwatch, model, intention) with
        {
          ToolExecution = new NativeToolExecutionTelemetry(
            progress.ActiveBatchId, progress.ActiveToolCallId, progress.ActiveBatchPosition, "finished",
            toolScheduler.ActiveCount, toolScheduler.PeakConcurrency, settings.MaxConcurrentToolCalls,
            finished.DurationMilliseconds)
        };
      }
      else
      {
        execution = await TryExecuteAsync(
          () => _actionService.ExecuteAsync(
            action,
            _executionSession,
            cancellationToken,
            action.Tool is "read_file" or "read_files" or "search_text"
              ? ExecutionFileReadBudget(progress, applicationSettings, model, providerMaximumTokens, structuredCoordination) : null
          )
        );
      }
      _logger.LogInformation("Native tool call {CallId} batch {BatchId}: tool {Tool}, duration_ms {Duration}, scheduling {Scheduling}.",
        progress.ActiveToolCallId, progress.ActiveBatchId, action.Tool, execution.DurationMilliseconds,
        stagedExecution is null ? "sequential" : "eligible-read");
      progress.ActiveToolDurationMilliseconds = execution.DurationMilliseconds;
      _executionSession?.RecordNativeToolCall(progress.ActiveBatchId, progress.ActiveToolCallId, "running",
        action.ActionId, durationMilliseconds: execution.DurationMilliseconds,
        peakConcurrency: stagedExecution is null ? 1 : toolScheduler.PeakConcurrency);
      _executionSession?.RecordHostOrchestration(
        Math.Max(0, execution.DurationMilliseconds - (execution.Result?.Process?.DurationMilliseconds ?? 0))
      );

      if (execution.Result?.Succeeded == true)
      {
        var result = execution.Result;
        if (result.Changed == true && result.PostconditionSatisfied == true)
        {
          noProgressAttempts = 0;
          observedSuccessfulActions.Clear();
        }
        else if (result.Outcome == HostActionOutcomes.Succeeded
          && result.EffectState == HostActionEffectStates.Complete && result.SearchAddsEvidence != false)
        {
          var fingerprint = HostActionFingerprint.Action(action.Tool, action.Arguments);
          if (ToolEffectRegistry.ForTool(action.Tool) == ToolEffects.Inspected)
          {
            fingerprint += ":" + Convert.ToHexString(
              SHA256.HashData(Encoding.UTF8.GetBytes(result.Output))
            );
          }
          if (observedSuccessfulActions.Add(fingerprint))
          {
            noProgressAttempts = 0;
          }
        }

        if (result.Validation is not null)
        {
          foreach (var step in result.Validation.Steps)
          {
            yield return Event(
              requestId,
              "validation-step-started",
              $"Validation step started: {step.Label}.",
              stopwatch,
              model,
              intention
            );
            yield return Event(
              requestId,
              step.Status == "passed"
                ? "validation-step-passed"
                : "validation-step-failed",
              $"{step.Label}: {step.Status} · exit {step.ExitCode?.ToString() ?? "n/a"} · "
                + $"{step.DurationMilliseconds} ms.",
              stopwatch,
              model,
              intention
            );
          }

          yield return Event(
            requestId,
            "validation-completed",
            $"Validation {result.Validation.State}: {result.Validation.ProfileName}.",
            stopwatch,
            model,
            intention
          );
        }
        _logger.LogInformation(
          "Local action {ActionId} completed for request {RequestId}: {Tool}.",
          action.ActionId,
          requestId,
          action.Tool
        );
        yield return ActionEvent(
          requestId,
          result.EventType,
          FormatActivityOutput(
            action,
            result.Output
          ),
          stopwatch,
          model,
          intention,
          action,
          "completed",
          requiresApproval,
          result.Output
        );
        progress.Messages.Add(
          ToolResultMessage(
            action,
            "completed",
            result.Output,
            result.Code ?? $"{action.Tool}_completed",
            true,
            evidenceId: progress.ActiveToolCallId,
            effectState: result.EffectState,
            outcome: result.Outcome,
            changed: result.Changed,
            postconditionSatisfied: result.PostconditionSatisfied,
            nextActions: result.NextActions,
            additionalFacts: result.AdditionalFacts
          )
        );
        progress.ToolMessages.Add(
          NativeToolResultMessage(
            progress,
            action.Tool,
            "completed",
            result.Output,
            true,
            action,
            result.Code ?? $"{action.Tool}_completed",
            evidenceId: progress.ActiveToolCallId,
            effectState: result.EffectState,
            outcome: result.Outcome,
            changed: result.Changed,
            postconditionSatisfied: result.PostconditionSatisfied,
            nextActions: result.NextActions,
            additionalFacts: result.AdditionalFacts
          )
        );
        _executionSession?.RecordAction(
          action,
          "completed",
          result.Output,
          result.SearchEvidenceKeys
        );
        if (actionJournal is not null)
        {
          await actionJournal.RecordAsync(
            action,
            ExecutionActionJournalPhases.Committed,
            requiresApproval,
            result.Output,
            cancellationToken
          );
        }
        yield return Event(requestId, "tools.call-recorded", $"{action.Tool}: completed.", stopwatch, model, intention)
          with
        { ExecutionSession = _executionSession?.CreateSummary() };
        _executionSession?.RecordToolSuccess();
        progress.RecoveryAttemptCount = 0;
        if (_executionSession?.RecordSearchResult(result.SearchAddsEvidence,
          progress.PendingToolCalls.Count == 0 && toolScheduler.Count == 0) == true)
          yield return Event(requestId, "tools.search-repeated", "Several successful searches returned the same evidence.", stopwatch, model, intention);
        if (_executionSession?.Plan is not null)
        {
          var planStepCompleted = _executionSession.RecordPlanActionResult(
            action.ActionId,
            action.Tool,
            "completed"
          );
          yield return Event(
            requestId,
            planStepCompleted
              ? "execution-step-completed"
              : "execution-step-effect-unproven",
            planStepCompleted
              ? $"Bound plan step completed from the action's proven effect: {action.Summary}."
              : $"Bound plan step remains in progress because the action's required effect was not proven: {action.Summary}.",
            stopwatch,
            model,
            intention
          );
        }
      }
      else
      {
        if (execution.Result?.Changed == true)
        {
          noProgressAttempts = 0;
          observedSuccessfulActions.Clear();
        }
        var exception = execution.Failure ?? new LocalActionException(
          execution.Result?.Code ?? "action-execution",
          execution.Result?.Output ?? "The Host action did not complete."
        );
        var failureOutput = execution.Result?.Output
          ?? FormatExecutionFailure(
            exception
          );

        if (execution.Result?.Validation is not null)
        {
          foreach (var step in execution.Result.Validation.Steps)
          {
            yield return Event(
              requestId,
              "validation-step-started",
              $"Validation step started: {step.Label}.",
              stopwatch,
              model,
              intention
            );
            yield return Event(
              requestId,
              step.Status == "passed"
                ? "validation-step-passed"
                : "validation-step-failed",
              $"{step.Label}: {step.Status} · exit {step.ExitCode?.ToString() ?? "n/a"} · "
                + $"{step.DurationMilliseconds} ms.",
              stopwatch,
              model,
              intention
            );
          }

          yield return Event(
            requestId,
            "validation-completed",
            $"Validation {execution.Result.Validation.State}: "
              + $"{execution.Result.Validation.ProfileName ?? "not configured"}.",
            stopwatch,
            model,
            intention
          );
        }
        _logger.LogWarning(
          exception,
          "Local action {ActionId} failed for request {RequestId}.",
          action.ActionId,
          requestId
        );

        if (
          exception is LocalActionException localFailure
          && localFailure.Stage is "file-conflict" or "target-conflict"
        )
        {
          yield return Event(
            requestId,
            "file-conflict-detected",
            failureOutput,
            stopwatch,
            model,
            intention
          );
        }

        yield return ActionEvent(
          requestId,
          "action.execution-error",
          $"{action.Summary}: {failureOutput}",
          stopwatch,
          model,
          intention,
          action,
          "failed",
          requiresApproval,
          failureOutput,
          execution.Result?.Code ?? exception.Stage
        );
        progress.Messages.Add(
          ToolResultMessage(
            action,
            "failed",
            failureOutput,
            execution.Result?.Code ?? exception.Stage,
            false,
            execution.Result?.RetryUnchanged
              ?? IsRetryableWithoutStateChange(exception),
            CreateSanitizedCause(exception),
            progress.ActiveToolCallId,
            execution.Result?.EffectState,
            execution.Result?.Outcome,
            execution.Result?.Changed,
            execution.Result?.PostconditionSatisfied,
            execution.Result?.NextActions
          )
        );
        progress.ToolMessages.Add(
          NativeToolResultMessage(
            progress,
            action.Tool,
            "failed",
            failureOutput,
            false,
            action,
            execution.Result?.Code ?? exception.Stage,
            execution.Result?.RetryUnchanged
              ?? IsRetryableWithoutStateChange(exception),
            CreateSanitizedCause(exception),
            progress.ActiveToolCallId,
            effectState: execution.Result?.EffectState,
            outcome: execution.Result?.Outcome,
            changed: execution.Result?.Changed,
            postconditionSatisfied: execution.Result?.PostconditionSatisfied,
            nextActions: execution.Result?.NextActions
          )
        );
        _executionSession?.RecordAction(
          action,
          "failed",
          failureOutput
        );
        if (actionJournal is not null)
        {
          await actionJournal.RecordAsync(
            action,
            ExecutionActionJournalPhases.Failed,
            requiresApproval,
            failureOutput,
            cancellationToken
          );
        }
        yield return Event(requestId, "tools.call-recorded", $"{action.Tool}: failed.", stopwatch, model, intention)
          with
        { ExecutionSession = _executionSession?.CreateSummary() };
        _executionSession?.RecordToolFailure();
        _executionSession?.AddWarning(
          $"{action.Tool} failed: {failureOutput}"
        );
        var failedRetryUnchanged = execution.Result?.RetryUnchanged
          ?? IsRetryableWithoutStateChange(exception);
        if (
          failedRetryUnchanged == false
          && !approvalRevised
          && _executionSession is not null
          && lastRepeatArguments is JsonElement repeatArguments
          && lastProposedTool is not null
        )
        {
          var deterministicFailure = CreateHostActionResult(
            action.Tool,
            "failed",
            failureOutput,
            action,
            execution.Result?.Code ?? exception.Stage,
            effectVerified: false,
            retryUnchanged: false,
            cause: CreateSanitizedCause(exception),
            evidenceId: lastToolEvidenceId,
            effectState: execution.Result?.EffectState
          );
          _executionSession.RecordDeterministicFailure(
            lastProposedTool,
            repeatArguments,
            deterministicFailure.Code,
            lastToolEvidenceId ?? action.ActionId,
            "Change the tool arguments or relevant workspace state before retrying.",
            deterministicFailure
          );
        }
        var failedProcess = execution.Result?.Process is null
          ? CreateFailedProcessReview(
            action,
            exception,
            execution.DurationMilliseconds,
            _executionSession
          )
          : null;

        if (failedProcess is not null)
        {
          _executionSession?.RecordProcess(
            failedProcess
          );
        }

        if (
          exception is LocalActionException terminalConflict
          && terminalConflict.Stage == "file-conflict"
        )
        {
          var conflictStepBlocked = _executionSession?.RecordPlanActionResult(
            action.ActionId,
            action.Tool,
            "blocked"
          ) == true;
          if (conflictStepBlocked)
          {
            yield return Event(
              requestId,
              "execution-step-blocked",
              $"Plan step blocked because the target changed outside this execution: {action.Summary}.",
              stopwatch,
              model,
              intention
            );
          }
          progress.Failure = ToChatException(
            terminalConflict,
            model,
            intention
          );
          yield break;
        }

        var recoveryLimitFailure = RecordRecoveryAttempt(
          progress,
          settings,
          failureOutput,
          model,
          intention
        );

        if (recoveryLimitFailure is not null)
        {
          var checkpoint = CreateRecoveryCheckpoint(
            executionRole,
            requestId,
            stopwatch,
            model,
            intention,
            recoveryLimitFailure.TechnicalMessage,
            cancellationToken
          );
          yield return checkpoint.Event;
          var resolution = await ResolveRecoveryDecisionAsync(
            checkpoint,
            baseUri,
            requestId,
            stopwatch,
            model,
            intention,
            progress,
            cancellationToken
          );

          foreach (var recoveryEvent in resolution.Events)
          {
            yield return recoveryEvent;
          }

          if (!resolution.ContinueExecution)
          {
            yield break;
          }

          planningFailures = 0;
          continue;
        }

        if (
          _executionSession is not null
          && _executionSession.CreateSummary().ConsecutiveToolFailureCount
            >= settings.MaxConsecutiveToolFailures
        )
        {
          progress.Failure = new ChatStageException(
            "local-action-failure-limit",
            $"The request reached the limit of {settings.MaxConsecutiveToolFailures} consecutive tool failures.",
            failureOutput,
            model,
            intention,
            400,
            true
          );
          yield break;
        }

        yield return Event(
          requestId,
          "action.recovery-planning",
          $"Execution failed for {action.Tool}; the result was returned to the active specialist for replanning. "
            + $"Recovery budget: {progress.RecoveryAttemptCount}/{settings.MaxRecoveryAttemptsPerTurn}.",
          stopwatch,
          model,
          intention
        );
        await DelayBeforeRecoveryRetryAsync(
          progress.RecoveryAttemptCount,
          cancellationToken
        );
      }
    }

  }

  private async Task StopInferenceProducerAsync(Task producer, CancellationTokenSource lifetime)
  {
    if (producer.IsCompletedSuccessfully) return;
    if (!producer.IsCompleted) await lifetime.CancelAsync();
    try { await producer; }
    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    catch (Exception failure)
    {
      _logger.LogDebug(failure, "Inference producer ended during stream cleanup.");
    }
  }

  private async IAsyncEnumerable<ChatStreamEvent> AddSlowRequestWarningsAsync(
    IAsyncEnumerable<ChatStreamEvent> source,
    ChatRequest request,
    string requestId,
    TimeSpan warningAfter,
    CancellationTokenSource requestLifetime,
    ExecutionContextRole executionRole,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    var progress = Channel.CreateBounded<InferenceProgressView>(new BoundedChannelOptions(1)
    {
      FullMode = BoundedChannelFullMode.DropOldest,
      SingleReader = true,
      SingleWriter = false
    });
    _inferenceProgressObserver = value => progress.Writer.TryWrite(value);
    var progressReady = progress.Reader.WaitToReadAsync(requestLifetime.Token).AsTask();
    var recoveryEvents = Channel.CreateUnbounded<ChatStreamEvent>(new UnboundedChannelOptions { SingleReader = true });
    var recoveryReady = recoveryEvents.Reader.WaitToReadAsync(requestLifetime.Token).AsTask();
    var stopwatch = Stopwatch.StartNew();
    var criticalAfter = TimeSpan.FromTicks(
      checked(warningAfter.Ticks * 2)
    );
    var startedAt = DateTimeOffset.UtcNow;
    var lastActivityAt = startedAt;
    var warningSent = false;
    var criticalSent = false;
    var inactivityRecoveryAttempted = false;
    using var steeringLifetime = CancellationTokenSource.CreateLinkedTokenSource(requestLifetime.Token);
    Task<HarnessSteerResult?>? pendingSteering = null;
    var heartbeatInterval = TimeSpan.FromSeconds(Math.Clamp(
      warningAfter.TotalSeconds / 3,
      1,
      30
    ));
    var selectedModel = string.IsNullOrWhiteSpace(request.Model)
      ? "auto"
      : request.Model;
    var selectedHarness = string.IsNullOrWhiteSpace(request.Harness)
      ? HarnessIds.Native
      : request.Harness;
    if (executionRole == ExecutionContextRole.Direct && !string.IsNullOrWhiteSpace(request.BrowserSessionId))
      _requestProviderRetry = RequestProviderRetryAsync;
    string? activeTool = null;
    long lastObservedOutputTokens = 0;
    CancellationTokenSource activityLifetime = CancellationTokenSource.CreateLinkedTokenSource(
      requestLifetime.Token
    );
    var warningDelay = Task.Delay(warningAfter, activityLifetime.Token);
    var criticalDelay = Task.Delay(criticalAfter, activityLifetime.Token);
    var heartbeatDelay = Task.Delay(heartbeatInterval, activityLifetime.Token);
    var safetyDelay = Task.Delay(ExtremeInactivityCeiling, activityLifetime.Token);
    var chatBudgetDelay = Task.Delay(_chatResponseBudget?.UntilNextTransition ?? Timeout.InfiniteTimeSpan, requestLifetime.Token);

    await using var enumerator = source.GetAsyncEnumerator(requestLifetime.Token);
    Task<bool>? moveNext = null;
    try
    {
      moveNext = enumerator.MoveNextAsync().AsTask();
      while (true)
      {
        var candidates = new List<Task> { recoveryReady, chatBudgetDelay, moveNext, heartbeatDelay, safetyDelay, progressReady };
        if (pendingSteering is not null) candidates.Insert(0, pendingSteering);
        if (!warningSent)
        {
          candidates.Add(warningDelay);
        }
        if (!criticalSent)
        {
          candidates.Add(criticalDelay);
        }
        var completed = await Task.WhenAny(candidates);
        if (completed == chatBudgetDelay && !cancellationToken.IsCancellationRequested && _chatResponseBudget is { } chatBudget)
        {
          if (chatBudget.Expired)
          {
            requestLifetime.Cancel();
            throw new ChatStageException("chat-response-deadline",
              "The Chat time limit was reached. The available answer and recorded activity have been preserved; unfinished work was stopped.",
              $"The configured Chat active-time deadline was reached after {chatBudget.ElapsedMilliseconds} ms.",
              selectedModel, null, 504, true);
          }
          if (chatBudget.ConclusionRequested && !chatBudget.ConclusionAnnounced)
          {
            chatBudget.ConclusionAnnounced = true;
            yield return Event(requestId, "chat.conclusion-requested",
              "The Host requested a final answer from the evidence collected so far. The current call may finish; no further Host tools will start.",
              stopwatch, selectedModel);
          }
          chatBudgetDelay = Task.Delay(chatBudget.UntilNextTransition, requestLifetime.Token);
          continue;
        }
        if (completed == recoveryReady)
        {
          if (await recoveryReady && recoveryEvents.Reader.TryRead(out var recoveryEvent))
          {
            if (_chatResponseBudget?.Observe(recoveryEvent.Type) == true)
              chatBudgetDelay = Task.Delay(_chatResponseBudget.UntilNextTransition, requestLifetime.Token);
            yield return recoveryEvent;
          }
          recoveryReady = recoveryEvents.Reader.WaitToReadAsync(requestLifetime.Token).AsTask();
          continue;
        }
        if (completed == progressReady)
        {
          if (await progressReady && progress.Reader.TryRead(out var currentProgress))
            yield return Event(requestId, "inference.progress", null, stopwatch, selectedModel)
              with
            { InferenceProgress = currentProgress };
          progressReady = progress.Reader.WaitToReadAsync(requestLifetime.Token).AsTask();
          continue;
        }
        if (completed == pendingSteering)
        {
          var result = await pendingSteering!;
          pendingSteering = null;
          if (result?.Accepted == true)
            yield return Event(requestId, "request.inactivity-recovery",
              $"The Host prompted {selectedHarness} to continue after sustained inactivity.",
              stopwatch, selectedModel);
          continue;
        }
        if (
          completed == heartbeatDelay
          && heartbeatDelay.Status == TaskStatus.RanToCompletion
        )
        {
          TryStartInactivityRecovery();
          yield return Event(
            requestId,
            "request.heartbeat",
            null,
            stopwatch,
            selectedModel
          );
          heartbeatDelay = Task.Delay(heartbeatInterval, activityLifetime.Token);
          continue;
        }
        if (
          completed == warningDelay
          && warningDelay.Status == TaskStatus.RanToCompletion
        )
        {
          if (_userInput.HasPendingForExecution(_executionSession?.Id))
          {
            warningDelay = Task.Delay(warningAfter, activityLifetime.Token);
            continue;
          }
          warningSent = true;
          yield return SlowRequestEvent(
            requestId,
            "request.slow-warning",
            "warning",
            selectedModel,
            selectedHarness,
            activeTool,
            startedAt,
            lastActivityAt,
            stopwatch.ElapsedMilliseconds
          );
          TryStartInactivityRecovery();
          continue;
        }
        if (
          completed == criticalDelay
          && criticalDelay.Status == TaskStatus.RanToCompletion
        )
        {
          if (_userInput.HasPendingForExecution(_executionSession?.Id))
          {
            criticalDelay = Task.Delay(criticalAfter, activityLifetime.Token);
            continue;
          }
          criticalSent = true;
          warningSent = true;
          yield return SlowRequestEvent(
            requestId,
            "request.slow-critical",
            "critical",
            selectedModel,
            selectedHarness,
            activeTool,
            startedAt,
            lastActivityAt,
            stopwatch.ElapsedMilliseconds
          );
          continue;
        }
        if (
          completed == safetyDelay
          && safetyDelay.Status == TaskStatus.RanToCompletion
        )
        {
          if (_userInput.HasPendingForExecution(_executionSession?.Id))
          {
            safetyDelay = Task.Delay(ExtremeInactivityCeiling, activityLifetime.Token);
            continue;
          }
          requestLifetime.Cancel();
          throw new ChatStageException(
            "extreme-inactivity-ceiling",
            "The request was stopped after 12 hours without Host-observed activity.",
            "The internal orphan-process ceiling was reached; no token, event, tool result, or observed effect crossed the Host boundary for 12 hours.",
            selectedModel,
            null,
            504,
            true,
            details: new Dictionary<string, string?>
            {
              ["harness"] = selectedHarness,
              ["tool"] = activeTool
            }
          );
        }

        if (!await moveNext)
        {
          yield break;
        }
        var streamEvent = enumerator.Current;
        if (_chatResponseBudget?.Observe(streamEvent.Type) == true)
          chatBudgetDelay = Task.Delay(_chatResponseBudget.UntilNextTransition, requestLifetime.Token);
        selectedModel = streamEvent.SelectedModel ?? selectedModel;
        const string harnessPrefix = "harness.";
        const string harnessSuffix = "-selected";
        if (
          streamEvent.Type.StartsWith(harnessPrefix, StringComparison.Ordinal)
          && streamEvent.Type.EndsWith(harnessSuffix, StringComparison.Ordinal)
        )
        {
          selectedHarness = streamEvent.Type[
            harnessPrefix.Length..^harnessSuffix.Length
          ];
        }
        if (streamEvent.LocalAction is { } action)
        {
          activeTool = action.State is "completed" or "failed" or "rejected" or "denied"
            ? null
            : action.Tool;
        }
        var outputAdvanced = streamEvent.ContextUsage?.OutputTokens
          > lastObservedOutputTokens;
        if (streamEvent.ContextUsage is not null)
        {
          lastObservedOutputTokens = Math.Max(
            lastObservedOutputTokens,
            streamEvent.ContextUsage.OutputTokens
          );
        }
        if (outputAdvanced || IsMeaningfulExecutionActivity(streamEvent))
        {
          lastActivityAt = DateTimeOffset.UtcNow;
          activityLifetime.Cancel();
          activityLifetime.Dispose();
          activityLifetime = CancellationTokenSource.CreateLinkedTokenSource(
            requestLifetime.Token
          );
          warningDelay = Task.Delay(warningAfter, activityLifetime.Token);
          criticalDelay = Task.Delay(criticalAfter, activityLifetime.Token);
          heartbeatDelay = Task.Delay(heartbeatInterval, activityLifetime.Token);
          safetyDelay = Task.Delay(
            ExtremeInactivityCeiling,
            activityLifetime.Token
          );
          warningSent = false;
          criticalSent = false;
        }
        yield return streamEvent;
        moveNext = enumerator.MoveNextAsync().AsTask();
      }
    }
    finally
    {
      // A progress wait can observe cancellation before the provider MoveNext.
      // Settle that operation before disposing its async iterator.
      if (moveNext is not null)
      {
        if (!moveNext.IsCompleted) requestLifetime.Cancel();
        try { await moveNext; }
        catch (Exception exception)
        {
          _logger.LogDebug(exception, "Pending stream read settled during request cleanup.");
        }
      }
      activityLifetime.Cancel();
      activityLifetime.Dispose();
      _inferenceProgressObserver = null;
      _requestProviderRetry = null;
      progress.Writer.TryComplete();
      recoveryEvents.Writer.TryComplete();
      steeringLifetime.Cancel();
      if (pendingSteering is not null) await pendingSteering;
    }

    async Task<bool> RequestProviderRetryAsync(bool sameResponse, CancellationToken token)
    {
      var checkpointId = Guid.NewGuid().ToString("N");
      var sessionId = _executionSession?.Id ?? requestId;
      var retry = sameResponse
        ? new RecoveryOptionView("retry", "Retry response retrieval", "Check the same OpenAI response again.")
        : new RecoveryOptionView("retry", "Start a new response", "Submit a new OpenAI generation. It may incur a separate charge.");
      RecoveryOptionView[] options = [retry, new("stop", "Stop", "End this request and keep any existing changes.")];
      var decision = _recoveryDecisions.WaitAsync(checkpointId, request.BrowserSessionId!, sessionId,
        new HashSet<string>(StringComparer.Ordinal) { "retry", "stop" }, token);
      var reason = sameResponse
        ? "The OpenAI response could not be retrieved within the automatic recovery budget."
        : "No retrievable OpenAI response is available. The outcome of the previous submission may be unknown.";
      await recoveryEvents.Writer.WriteAsync(
        Event(requestId, "action.recovery-decision-required", "Choose how to continue the OpenAI request.",
          stopwatch, selectedModel) with
        {
          RecoveryDecision = new RecoveryDecisionEvent(checkpointId, sessionId, reason, options)
        }, token);
      var accepted = await decision == "retry";
      await recoveryEvents.Writer.WriteAsync(
        Event(requestId, accepted ? "action.recovery-resumed" : "action.recovery-stopped",
          accepted ? retry.Description : "The OpenAI request was stopped.", stopwatch, selectedModel), token);
      return accepted;
    }

    void TryStartInactivityRecovery()
    {
      if (!warningSent || inactivityRecoveryAttempted || activeTool is not null
        || _userInput.HasPendingForExecution(_executionSession?.Id)
        || !TryResolveInactivitySteering(request, selectedHarness, executionRole,
          out var steering, out var steeringSessionId)
        || !steering.IsSteeringReady(steeringSessionId)) return;
      inactivityRecoveryAttempted = true;
      // Startup is not a consumed recovery attempt. Continue reading native
      // events while delivery is reconciled, including tool/terminal boundaries.
      pendingSteering = SendInactivitySteeringAsync(steering,
        new HarnessSteerRequest(steeringSessionId,
          "Host recovery: no meaningful progress crossed the Host boundary within the configured interval. Re-check the current objective and workspace state, then take the next concrete permitted action. Do not repeat completed actions. If progress is impossible, report the exact blocker and finish truthfully.",
          $"host-inactivity-{Guid.NewGuid():N}"));
    }

    async Task<HarnessSteerResult?> SendInactivitySteeringAsync(
      IAgentHarnessSteeringTransport transport, HarnessSteerRequest input)
    {
      try { return await transport.SteerTurnAsync(input, steeringLifetime.Token); }
      catch (HarnessException exception)
      {
        _logger.LogDebug(exception,
          "Harness {Harness} could not accept the bounded inactivity recovery prompt.", selectedHarness);
        return null;
      }
      catch (OperationCanceledException) when (steeringLifetime.IsCancellationRequested) { return null; }
    }
  }

  private bool TryResolveInactivitySteering(
    ChatRequest request,
    string harnessId,
    ExecutionContextRole executionRole,
    out IAgentHarnessSteeringTransport steering,
    out string sessionId
  )
  {
    steering = null!;
    sessionId = string.Empty;
    if (
      executionRole != ExecutionContextRole.Direct
      || harnessId == HarnessIds.Native
      || !string.Equals(request.InteractionMode, "execute", StringComparison.Ordinal)
      || request.ApprovalPolicy is not ("auto" or "autonomous")
    )
    {
      return false;
    }
    sessionId = request.BrowserSessionId
      ?? request.ConversationSessionId
      ?? string.Empty;
    if (
      string.IsNullOrWhiteSpace(sessionId)
      || !_harnesses.TryGetDefinition(harnessId, out var definition)
      || !definition.Capabilities.SupportsSteering
      || !_harnesses.TryGetAdapter(harnessId, out var adapter)
      || adapter is not IAgentHarnessSteeringTransport supportedSteering
    )
    {
      return false;
    }
    steering = supportedSteering;
    return true;
  }

  private ChatStreamEvent SlowRequestEvent(
    string requestId,
    string type,
    string level,
    string model,
    string harness,
    string? tool,
    DateTimeOffset startedAt,
    DateTimeOffset lastActivityAt,
    long elapsedMilliseconds
  )
  {
    var idleMilliseconds = Math.Max(
      0,
      (long)(DateTimeOffset.UtcNow - lastActivityAt).TotalMilliseconds
    );
    var subject = string.IsNullOrWhiteSpace(tool)
      ? $"Harness {harness} with model {model}"
      : $"Tool {tool} through harness {harness} with model {model}";
    var message = level switch
    {
      "critical" => $"{subject} is taking much longer than usual. Last meaningful Host activity: {FormatSlowDuration(idleMilliseconds)} ago. Consider Stop; the trace will remain available for investigation.",
      _ => $"{subject} is taking longer than usual. Last meaningful Host activity: {FormatSlowDuration(idleMilliseconds)} ago."
    };
    return new ChatStreamEvent(
      requestId,
      type,
      DateTimeOffset.UtcNow,
      message,
      null,
      model,
      null,
      elapsedMilliseconds,
      null,
      null,
      ExecutionSession: _executionSession?.CreateSummary(),
      Diagnostic: new TraceDiagnosticReference(
        _trace.TraceId,
        level == "critical" ? "slow-critical" : "slow-warning"
      ),
      SlowRequest: new SlowRequestStatusView(
        level,
        startedAt,
        lastActivityAt,
        elapsedMilliseconds,
        idleMilliseconds,
        harness,
        model,
        tool
      )
    );
  }

  private static string FormatSlowDuration(long milliseconds)
  {
    var duration = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
    if (duration.TotalMinutes >= 1)
    {
      return $"{Math.Floor(duration.TotalMinutes):0} min {duration.Seconds}s";
    }
    return $"{Math.Floor(duration.TotalSeconds):0}s";
  }

  private static bool IsMeaningfulExecutionActivity(ChatStreamEvent streamEvent)
  {
    if (
      streamEvent.Type is "request.heartbeat" or "context.usage"
      || streamEvent.Type.StartsWith("request.slow-", StringComparison.Ordinal)
    )
    {
      return false;
    }
    if (
      !string.IsNullOrEmpty(streamEvent.Delta)
      || !string.IsNullOrEmpty(streamEvent.ReasoningDelta)
      || streamEvent.LocalAction is not null
    )
    {
      return true;
    }
    return streamEvent.Type.StartsWith("action.", StringComparison.Ordinal)
      || streamEvent.Type.StartsWith("execution.", StringComparison.Ordinal)
      || streamEvent.Type.StartsWith("execution-", StringComparison.Ordinal)
      || IsMeaningfulHarnessStateChange(streamEvent.Type)
      || streamEvent.Type.Contains("tool", StringComparison.OrdinalIgnoreCase)
      || streamEvent.Type.Contains("stdout", StringComparison.OrdinalIgnoreCase)
      || streamEvent.Type.Contains("stderr", StringComparison.OrdinalIgnoreCase)
      || streamEvent.Type.Contains("files-changed", StringComparison.OrdinalIgnoreCase)
      || streamEvent.Type.Contains("edit-applied", StringComparison.OrdinalIgnoreCase);
  }

  private static bool IsMeaningfulHarnessStateChange(string eventType)
  {
    return eventType.StartsWith("harness.", StringComparison.Ordinal)
      && !eventType.EndsWith("-selected", StringComparison.Ordinal)
      && !eventType.EndsWith("-warning", StringComparison.Ordinal)
      && !eventType.EndsWith("-native-event-preserved", StringComparison.Ordinal);
  }

  private async IAsyncEnumerable<ChatStreamEvent> StreamDiagnosticInvestigationAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    string traceId,
    string requestId,
    string? intention,
    Stopwatch stopwatch,
    GenerationProgress progress,
    string modelRole,
    ProviderChatOptions options,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    yield return Event(
      requestId,
      "chat.diagnostic-read-started",
      $"Reading sanitized Host diagnostic trace {traceId}.",
      stopwatch,
      model,
      intention
    );
    var arguments = JsonSerializer.SerializeToElement(
      new
      {
        traceId
      }
    );
    var validation = await TryValidateAsync(
      () => _actionService.ValidateAsync(
        new LocalActionProposal(
          DiagnosticTraceCapability.ToolName,
          arguments,
          "Host-initiated read-only diagnostic investigation.",
          HostInitiated: true
        ),
        null,
        cancellationToken
      )
    );
    if (validation.Failure is not null || validation.Action is null)
    {
      progress.Failure = validation.Failure ?? new LocalActionException(
        "diagnostic-trace-read-failed",
        "The Host could not validate the exact diagnostic trace lookup."
      );
      yield return Event(
        requestId,
        "chat.diagnostic-read-failed",
        progress.Failure.Message,
        stopwatch,
        model,
        intention
      );
      yield break;
    }

    var execution = await TryExecuteAsync(
      () => _actionService.ExecuteAsync(
        validation.Action,
        null,
        cancellationToken
      )
    );
    if (execution.Failure is not null || execution.Result?.Succeeded != true)
    {
      progress.Failure = execution.Failure ?? new LocalActionException(
        "diagnostic-trace-read-failed",
        "The exact diagnostic trace lookup did not return Host evidence."
      );
      yield return Event(
        requestId,
        "chat.diagnostic-read-failed",
        progress.Failure.Message,
        stopwatch,
        model,
        intention
      );
      yield break;
    }

    var diagnosticCharacterBudget = DiagnosticEvidenceCharacterBudget(
      progress.ContextUsage
    );
    var diagnosticOutput = DiagnosticTraceCapability.CompactForModel(
      execution.Result.Output,
      diagnosticCharacterBudget
    );
    if (diagnosticOutput.Length < execution.Result.Output.Length)
    {
      yield return Event(
        requestId,
        "chat.diagnostic-context-compacted",
        $"Diagnostic evidence was compacted from {execution.Result.Output.Length} to {diagnosticOutput.Length} characters to fit the selected model context.",
        stopwatch,
        model,
        intention
      );
    }

    yield return Event(
      requestId,
      "chat.diagnostic-read-completed",
      $"Sanitized Host diagnostic trace {traceId} was supplied to the specialist.",
      stopwatch,
      model,
      intention
    );
    var groundedMessages = messages.Append(
      new ChatMessage(
        "system",
        "APPLICATION_OWNED_TRACE_DIAGNOSTIC_V1\n"
          + $"Exact trace: {traceId}\n"
          + "The following JSON is bounded, sanitized Host evidence. Distinguish its facts from inference. Do not retry the objective or change configuration in this investigation turn.\n"
          + diagnosticOutput
      )
    ).ToArray();
    await foreach (var streamEvent in StreamAttemptAsync(
      baseUri,
      model,
      groundedMessages,
      requestId,
      intention,
      stopwatch,
      progress,
      modelRole,
      options,
      cancellationToken
    ))
    {
      yield return streamEvent;
    }
  }

  private static int DiagnosticEvidenceCharacterBudget(ContextUsageView? contextUsage)
  {
    if (contextUsage is null)
    {
      return 48_000;
    }

    const int framingTokens = 256;
    var availableTokens = contextUsage.EffectiveLimitTokens
      - contextUsage.InputTokens
      - contextUsage.ReservedResponseTokens
      - framingTokens;
    return checked((int)Math.Clamp(
      availableTokens * ConservativeTokenEstimator.CharactersPerToken,
      2_048L,
      96_000L
    ));
  }

  private async IAsyncEnumerable<ChatStreamEvent> StreamChatWithWorkspaceReadsAsync(
    ChatRequest request,
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    IReadOnlyList<InstalledModel> models,
    ProviderModelCapabilities capabilities,
    string requestId,
    string? intention,
    Stopwatch stopwatch,
    GenerationProgress progress,
    string modelRole,
    ProviderChatOptions options,
    bool applicationWebSearchAvailable,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    var workspace = await _workspace.GetStatusAsync(
      cancellationToken
    );

    var workspaceReadsAvailable = workspace.Valid && workspace.Path is not null;
    if (!workspaceReadsAvailable && !applicationWebSearchAvailable && _toolWindow is null && !HasBrowserTool)
    {
      yield return Event(
        requestId,
        "chat.workspace-read-tools-unavailable",
        "No valid trusted workspace is active; continuing Chat without local reads.",
        stopwatch,
        model,
        intention
      );
      await foreach (var streamEvent in StreamAttemptAsync(
        baseUri,
        model,
        messages,
        requestId,
        intention,
        stopwatch,
        progress,
        modelRole,
        options,
        cancellationToken
      ))
      {
        yield return streamEvent;
      }
      yield break;
    }

    var availableTools = (workspaceReadsAvailable
        ? ChatWorkspaceReadOnlyTools
        : [])
      .Concat(
        applicationWebSearchAvailable
          ? [WebSearchCapability.ToolName]
          : []
      )
      .Concat(_toolWindow is null ? [] : new[] { ToolWindowTurn.ToolName })
      .Concat(HasBrowserTool ? new[] { AgenticRouter.Api.Browser.AgentBrowserService.ToolName } : [])
      .ToArray();
    var selectedReference = ProviderModelReference.Parse(
      model
    );
    var selectedIdentity = models.FirstOrDefault(
      installed => string.Equals(
        installed.Name,
        model,
        StringComparison.OrdinalIgnoreCase
      )
    );
    var toolingProfile = _toolingProfiles.Resolve(
      new SpecialistToolingIdentity(
        selectedReference.ProviderId,
        model,
        selectedIdentity?.Digest,
        capabilities.NativeTools,
        capabilities.StructuredOutput,
        capabilities.ToolProtocolConfirmed
      )
    );
    var canonicalDefinitions = LocalActionPlanner.GetToolDefinitions(
      availableTools
    );
    var toolDefinitions = _toolingProtocol.ToOllamaDefinitions(
      toolingProfile,
      canonicalDefinitions
    );
    var readSettings = await _settingsStore.GetAsync(cancellationToken);
    var readRuntime = selectedReference.ProviderId == ModelProviderIds.OllamaLocal
      ? OllamaRuntimeProfileResolver.Resolve(readSettings, model, selectedIdentity?.Digest,
        modelRole, capabilities.ContextTokens, 0, readSettings.Context.ReservedResponseTokens,
        options.EffectiveGenerationProfile.MaximumContextTokens,
        options.EffectiveGenerationProfile.MaximumOutputTokens) : null;
    var readContextLimit = ContextWindowOverrideFor(model) ?? new[]
    {
      _usageRuntimeContextTokens ?? int.MaxValue,
      readRuntime?.MaximumContextTokens ?? int.MaxValue,
      options.EffectiveGenerationProfile.MaximumContextTokens ?? int.MaxValue,
      capabilities.ContextTokens ?? int.MaxValue,
      readRuntime is null ? readSettings.Context.DefaultContextTokens : int.MaxValue,
      readRuntime is null ? readSettings.Context.ProviderContextTokens : int.MaxValue
    }.Min();
    var readOutputReserve = Math.Max(readSettings.Context.ReservedResponseTokens,
      readRuntime?.OutputTokenLimit ?? options.EffectiveGenerationProfile.MaximumOutputTokens ?? 0);
    var chatReadInstructions = ChatReadOnlyWorkspaceMarker + "\n" + HostFileReadPolicy.Guidance + "\n"
      + (HasBrowserTool ? "Use browser_action to read URLs and verify page evidence when search snippets are insufficient. The browser works with its panel closed. Use show when presenting a page helps the user. Browser interactions follow the selected approval policy. "
        : "Only the read-only tools supplied in this request are available. ")
      + (workspaceReadsAvailable
        ? "Workspace tools use paths relative to the trusted root; never request a mutation, process, shell, or external path. "
        : string.Empty)
      + (applicationWebSearchAvailable
        ? "web_search queries the public web through the Agentic Router Host and returns untrusted bounded evidence; call it only when current external information materially improves the answer. "
        : string.Empty)
      + "When requesting a tool, include a brief user-facing progress sentence in content describing what you will inspect. Keep internal reasoning separate. "
      + "After gathering enough evidence, return the final user-facing answer without a tool call.";
    var toolMessages = new[]
    {
      new OllamaToolMessage(
        "system",
        string.Join(
          "\n\n",
          new[]
          {
            chatReadInstructions
          }.Concat(
            messages.Where(
              message => string.Equals(
                message.Role,
                "system",
                StringComparison.Ordinal
              )
            ).Select(
              message => message.Content
            )
          )
        )
      )
    }.Concat(
      messages.Where(
        message => !string.Equals(
          message.Role,
          "system",
          StringComparison.Ordinal
        )
      ).Select(
        ToToolMessage
      )
    ).ToList();

    if (options.Images.Count > 0)
    {
      var userIndex = toolMessages.FindLastIndex(message => message.Role == "user");
      if (userIndex >= 0) toolMessages[userIndex] = toolMessages[userIndex] with { Images = options.Images };
    }

    yield return Event(
      requestId,
      "chat.read-only-tools-enabled",
      HasBrowserTool ? $"Chat Host tools available; browser interactions follow {request.ApprovalPolicy}: {string.Join(", ", availableTools)}."
        : $"Chat read-only Host tools available without mutation approval: {string.Join(", ", availableTools)}.",
      stopwatch,
      model,
      intention
    );

    var completionRequired = false;
    var protocolRepairAttempted = false;
    var browserCorrectionSent = false;
    var browserAttempted = false;
    var searchReturnedSources = false;
    var failedWebQueries = new HashSet<string>(StringComparer.Ordinal);
    var retryingTransientWebFailure = false;
    var webSearchClosed = false;
    NativeSteeringTurn.Delivery? steeringDelivery = null;
    for (var attempt = 1; ; attempt++)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!completionRequired && _chatResponseBudget?.ConclusionRequested == true)
      {
        toolMessages.Add(new OllamaToolMessage("system", HostChatResponseBudget.ConclusionInstruction));
        completionRequired = true;
      }
      var bufferedContent = new StringBuilder();
      var streamed = Channel.CreateUnbounded<ChatReadStreamDelta>(
        new UnboundedChannelOptions
        {
          SingleReader = true,
          SingleWriter = true
        }
      );

      using var inferenceLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      var steeringSignal = progress.Steering?.BeginInference();
      var delivery = steeringDelivery;
      Action? confirmSteering = delivery is null ? null : () => progress.Steering!.Confirm(delivery);
      async Task<ChatReadGenerationAttempt> RunGenerationAsync()
      {
        try
        {
          return new ChatReadGenerationAttempt(
            await _ollamaClient.GenerateToolCallAsync(
              baseUri,
              model,
              toolMessages,
              completionRequired
                ? []
                : toolDefinitions,
              "chat-read-only-tools",
              UsageContext(
                model,
                modelRole,
                 "target-response"
               ) with
              { FirstInferenceTokenObserver = confirmSteering },
              inferenceLifetime.Token,
              (
                delta,
                token
              ) => streamed.Writer.WriteAsync(
                new ChatReadStreamDelta(
                  delta,
                  true
                ),
                token
              ),
              (
                delta,
                token
              ) => streamed.Writer.WriteAsync(
                new ChatReadStreamDelta(
                  delta,
                  false
                ),
                token
              ),
              false,
              generationProfile: options.EffectiveGenerationProfile,
              options: completionRequired ? options with { WebSearchEnabled = false } : options
            ),
            null
          );
        }
        catch (Exception exception) when (
          exception is OllamaProviderException
          or OllamaRuntimeProfileException
        )
        {
          return new ChatReadGenerationAttempt(
            null,
            exception
          );
        }
        finally
        {
          streamed.Writer.TryComplete();
        }
      }

      var generationTask = RunGenerationAsync();
      ChatReadGenerationAttempt generation;
      NativeSteeringTurn.Delivery? redirected;
      try
      {
        while (true)
        {
          var ready = streamed.Reader.WaitToReadAsync(cancellationToken).AsTask();
          if (steeringSignal is not null && await Task.WhenAny(ready, steeringSignal) == steeringSignal) break;
          if (steeringSignal?.IsCompletedSuccessfully == true || !await ready) break;
          if (!streamed.Reader.TryRead(out var delta)) continue;
          if (delta.Reasoning)
          {
            yield return Event(
              requestId,
              "reasoning.delta",
              null,
              stopwatch,
              model,
              intention
            ) with
            {
              ReasoningDelta = delta.Value
            };
            continue;
          }
          bufferedContent.Append(
            delta.Value
          );
        }

        redirected = progress.Steering?.EndInference();
        generation = redirected is null ? await generationTask : null!;
      }
      finally
      {
        progress.Steering?.EndInference();
        await StopInferenceProducerAsync(generationTask, inferenceLifetime);
      }
      cancellationToken.ThrowIfCancellationRequested();
      if (redirected is not null)
      {
        steeringDelivery = redirected;
        toolMessages.Add(new OllamaToolMessage("user", NativeSteeringTurn.MessagePrefix + redirected.Request.Message));
        attempt--;
        continue;
      }
      if (generation.Response is not null)
      {
        confirmSteering?.Invoke();
        steeringDelivery = null;
      }
      if (generation.Failure is not null)
      {
        if (attempt == 1 && generation.Failure is ToolProtocolException protocolFailure)
        {
          protocolRepairAttempted = true;
          toolMessages.Add(new OllamaToolMessage("user", CreatePlanningCorrection("TOOL_PROTOCOL_CORRECTION", protocolFailure)));
          yield return Event(requestId, "chat.tool-protocol-repair-requested",
            "The selected model received one Host format correction after an invalid native tool call; the same tools and approval policy remain available.",
            stopwatch, model, intention);
          continue;
        }
        if (
          protocolRepairAttempted && attempt == 2
          && generation.Failure is ToolProtocolException
        )
        {
          yield return Event(
            requestId,
            "chat.workspace-read-tools-fallback",
            "The selected model/provider could not use the Host tool protocol after one format correction; continuing with the existing text Chat path.",
            stopwatch,
            model,
            intention
          );
          await foreach (var streamEvent in StreamAttemptAsync(
            baseUri,
            model,
            messages.Append(new ChatMessage("system",
              "HOST_TOOL_PROTOCOL_UNAVAILABLE_V1\nThe Host could not parse either native tool response. "
              + "No tool call from those rejected responses was executed. Tools are unavailable for the remainder of this turn. "
              + "Return a final user-facing answer explaining that the requested inspection or interaction could not be performed through tools. "
              + "Use only evidence already supplied when relevant; do not claim new page access, promise a pending action, fabricate results or emit tool-call markup.")).ToArray(),
            requestId,
            intention,
            stopwatch,
            progress,
            modelRole,
            options,
            cancellationToken
          ))
          {
            yield return streamEvent;
          }
        }
        else
        {
          progress.Failure = generation.Failure;
        }
        yield break;
      }

      var response = generation.Response!;
      progress.Usage = response.Usage;
      if (response.Citations is { Count: > 0 })
        progress.Citations = MergeCitations(progress.Citations, response.Citations);
      if (response.Activity is { HostedWebSearchCallCount: > 0 } hostedWeb)
        yield return Event(requestId, "web.search-completed",
          $"Provider-hosted web search observed: {hostedWeb.HostedWebSearchCallCount} tool call(s), {hostedWeb.SearchQueryCount} disclosed query(s), {hostedWeb.CitationCount} citation(s).",
          stopwatch, model, intention);
      if (!string.IsNullOrWhiteSpace(
        response.RetryActivity
      ))
      {
        yield return Event(
          requestId,
          "provider.retry",
          response.RetryActivity,
          stopwatch,
          model,
          intention
        );
      }
      if (progress.Failure is not null)
      {
        yield break;
      }
      if (response.ContextResolution is not null)
      {
        progress.ContextResolution = response.ContextResolution;
        if (progress.ContextUsage is not null)
          progress.ContextUsage = WithRuntimeContextUsage(progress.ContextUsage, response.ContextResolution);
      }
      if (
        !progress.RuntimeContextReported
        && response.ContextResolution is not null
      )
      {
        foreach (var contextEvent in RuntimeContextEvents(
          requestId,
          stopwatch,
          model,
          intention,
          response.ContextResolution
        ))
        {
          yield return contextEvent;
        }
        progress.RuntimeContextReported = true;
      }

      var turn = _toolingProtocol.Normalize(
        toolingProfile,
        response
      );
      if (
        completionRequired
        && turn.ToolCalls.Count > 0
      )
      {
        progress.Failure = new LocalActionException(
          "chat-read-finalization",
          "The selected model requested another tool after the Host requested a final Chat answer."
        );
        yield break;
      }
      if (
        turn.ToolCalls.Count > 0
        && (
          bufferedContent.Length > 0
          || !string.IsNullOrWhiteSpace(
            response.Content
          )
        )
      )
      {
        var commentary = response.Content?.Trim();
        if (!string.IsNullOrWhiteSpace(commentary))
        {
          yield return Event(requestId, "chat.model-progress",
            commentary.Length > 2_000 ? commentary[..2_000] : commentary,
            stopwatch, model, intention);
        }
        yield return Event(
          requestId,
          "chat.tool-preamble-withheld",
          "The Host kept tool-call commentary separate from the final Chat answer.",
          stopwatch,
          model,
          intention
        );
      }
      if (turn.ToolCalls.Count == 0)
      {
        if (progress.ReceivedFirstChunk)
        {
          yield break;
        }

        var completion = turn.Completion?.Content;
        if (
          string.IsNullOrWhiteSpace(
            completion
          )
          && bufferedContent.Length > 0
        )
        {
          completion = bufferedContent.ToString();
        }
        if (string.IsNullOrWhiteSpace(
          completion
        ))
        {
          if (!completionRequired)
          {
            toolMessages.Add(new OllamaToolMessage(
              "system",
              "The previous generation returned no tool call and no user-facing answer. "
                + "No more tools are available in this turn. Complete the user-facing answer now "
                + "using only the evidence already returned, and state any remaining evidence limitation."
            ));
            completionRequired = true;
            yield return Event(
              requestId,
              "chat.read-only-empty-response-finalization",
              "The model returned no read request or final answer; tools were closed and one final response synthesis was requested from the collected evidence.",
              stopwatch,
              model,
              intention
            );
            continue;
          }

          progress.Failure = new LocalActionException(
            "chat-read-completion",
            "The selected model returned neither a read request nor a final Chat response."
          );
          yield break;
        }

        var deniesBrowser = DeniesBrowserAccess(completion);
        if (HasBrowserTool && !browserAttempted && !completionRequired
          && _chatResponseBudget?.ConclusionRequested != true
          && (deniesBrowser || !browserCorrectionSent && searchReturnedSources && UnverifiedSearchAnswer().IsMatch(completion)))
        {
          if (browserCorrectionSent)
          {
            progress.Failure = new LocalActionException("browser-capability-unused",
              "The browser was available, but the specialist did not call it after the Host correction. Page access was not verified.");
            yield break;
          }
          browserCorrectionSent = true;
          toolMessages.Add(_toolingProtocol.CreateAssistantMessage(turn));
          toolMessages.Add(new OllamaToolMessage("system",
            "The current turn offers browser_action. If inspecting a source serves the user's request and respects its constraints, use navigate or snapshot, then verify the evidence. Report any actual tool error."));
          yield return Event(requestId, "chat.browser-capability-corrected",
            "The specialist reported a browsing or evidence limitation. The Host returned the available browser capability for one recovery attempt.",
            stopwatch, model, intention);
          continue;
        }
        progress.PrefixBuffer.Clear();
        progress.PrefixResolved = false;
        var accepted = TryAcceptResponseDelta(
          progress,
          completion,
          out var safeDelta,
          out var rejectedMarker
        );
        if (!accepted && rejectedMarker is null)
        {
          safeDelta = progress.PrefixBuffer.ToString();
          progress.PrefixBuffer.Clear();
          progress.PrefixResolved = true;
          accepted = safeDelta.Length > 0;
        }
        if (!accepted)
        {
          progress.Failure = new LocalActionException(
            "reserved-assistant-marker",
            rejectedMarker is null
              ? "The final Chat response was empty after validation."
              : $"The model response was rejected because it began with reserved Host marker '{rejectedMarker}'."
          );
          yield break;
        }

        progress.ReceivedFirstChunk = true;
        progress.Answer.Append(
          safeDelta
        );
        progress.ResponseSegment.Clear();
        progress.ResponseSegment.Append(
          safeDelta
        );
        progress.ResponseSegmentActive = true;
        yield return Event(
          requestId,
          "response.first-chunk",
          "First response chunk received.",
          stopwatch,
          model,
          intention
        );
        yield return new ChatStreamEvent(
          requestId,
          "response.delta",
          DateTimeOffset.UtcNow,
          null,
          safeDelta,
          model,
          intention,
          stopwatch.ElapsedMilliseconds,
          null,
          null,
          null,
          null,
          ResponseSegmentHtml: null
        );
        yield break;
      }

      var call = turn.ToolCalls[0];
      toolMessages.Add(
        _toolingProtocol.CreateAssistantMessage(
          turn
        )
      );

      if (_chatResponseBudget?.ConclusionRequested == true)
      {
        foreach (var pendingCall in turn.ToolCalls)
          toolMessages.Add(_toolingProtocol.CreateToolResultMessage(toolingProfile,
            new CanonicalToolResult(pendingCall.CallId, pendingCall.Name, "rejected",
              HostChatResponseBudget.ConclusionInstruction, false, false)));
        toolMessages.Add(new OllamaToolMessage("system", HostChatResponseBudget.ConclusionInstruction));
        completionRequired = true;
        continue;
      }

      if (call.Name == AgenticRouter.Api.Browser.AgentBrowserService.ToolName && HasBrowserTool)
      {
        browserAttempted = true;
        var browserResult = new BrowserToolResult();
        await foreach (var item in StreamBrowserActionAsync(request, call.Arguments, requestId, model, intention, stopwatch, browserResult, cancellationToken))
          yield return item;
        toolMessages.Add(_toolingProtocol.CreateToolResultMessage(toolingProfile,
          new CanonicalToolResult(call.CallId, call.Name, browserResult.Status,
            browserResult.Output, browserResult.Succeeded, browserResult.Result?.EffectVerified == true)));
        continue;
      }

      if (call.Name == ToolWindowTurn.ToolName && _toolWindow is not null)
      {
        var target = SelectToolWindowTarget(call.Arguments, requestId, model, intention);
        toolMessages.Add(_toolingProtocol.CreateToolResultMessage(toolingProfile,
          new CanonicalToolResult(call.CallId, call.Name, target.Succeeded ? "completed" : "rejected",
            target.Result, target.Succeeded, false)));
        yield return target.Event;
        continue;
      }

      if (string.Equals(
        call.Name,
        WebSearchCapability.ToolName,
        StringComparison.Ordinal
      ))
      {
        if (!applicationWebSearchAvailable || webSearchClosed)
        {
          const string unavailable = "Host web_search is unavailable for this model and configured integration.";
          toolMessages.Add(
            _toolingProtocol.CreateToolResultMessage(
              toolingProfile,
              new CanonicalToolResult(
                call.CallId,
                call.Name,
                "rejected",
                unavailable,
                false,
                false
              )
            )
          );
          yield return Event(
            requestId,
            "web.search-unavailable",
            unavailable,
            stopwatch,
            model,
            intention
          );
          if (webSearchClosed)
          {
            toolMessages.Add(new OllamaToolMessage("system", "Answer from the collected evidence and disclose the missing search results."));
            completionRequired = true;
          }
          continue;
        }

        yield return Event(
          requestId,
          "web.search-started",
          "Chat specialist requested Host web search.",
          stopwatch,
          model,
          intention
        ) with
        {
          LocalAction = new LocalActionEvent(call.CallId, call.Name, "Search public web",
            call.Arguments.GetRawText(), "executing", false)
        };
        var search = await TryWebSearchAsync(
          call.Arguments,
          model,
          "chat-host-web-search",
          cancellationToken,
          failedWebQueries
        );
        if (search.Context is not null)
        {
          retryingTransientWebFailure = false;
          var web = search.Context;
          searchReturnedSources |= web.Citations.Count > 0;
          progress.Citations = MergeCitations(
            progress.Citations,
            web.Citations
          );
          toolMessages.Add(
            _toolingProtocol.CreateToolResultMessage(
              toolingProfile,
              new CanonicalToolResult(
                call.CallId,
                call.Name,
                "completed",
                web.UntrustedContext,
                true,
                true
              )
            )
          );
          yield return Event(
            requestId,
            "web.search-completed",
            $"Host web search returned {web.Citations.Count} bounded HTTPS source(s) to Chat.",
            stopwatch,
            model,
            intention
          ) with
          {
            LocalAction = new LocalActionEvent(call.CallId, call.Name, "Search public web",
              null, "completed", false,
              ResultOutput: web.UntrustedContext.Length > 16_000
                ? web.UntrustedContext[..16_000] + "\n[tool result truncated]" : web.UntrustedContext)
          };
        }
        else
        {
          var failure = search.Failure ?? new LocalActionException(
            "web-search-failed",
            "Host web search did not return a result."
          );
          var capability = failure as CapabilityException;
          var code = capability?.Code ?? (failure as LocalActionException)?.Stage ?? "web-search-failed";
          if (search.Query is not null && capability?.Recoverable != true)
            failedWebQueries.Add(search.Query);
          var transient = capability?.Recoverable == true;
          webSearchClosed = (transient && retryingTransientWebFailure) || code == "web-search-repeated-failure"
            || capability?.HttpStatus is 401 or 402 or 403 or 429
            || capability is { Code: "web-search-unavailable", Recoverable: false, HttpStatus: not (400 or 422) };
          retryingTransientWebFailure = transient;
          var searchFeedback = webSearchClosed
            ? $"{failure.Message} Host web_search is closed for this turn. Use other available evidence and disclose the limitation."
            : failure.Message;
          if (webSearchClosed)
          {
            toolDefinitions = toolDefinitions.Where(tool => tool.Name != WebSearchCapability.ToolName).ToArray();
          }
          toolMessages.Add(
            _toolingProtocol.CreateToolResultMessage(
              toolingProfile,
              new CanonicalToolResult(
                call.CallId,
                call.Name,
                "failed",
                searchFeedback,
                false,
                false
              )
            )
          );
          yield return Event(
            requestId,
            "web.search-failed",
            searchFeedback,
            stopwatch,
            model,
            intention
          ) with
          {
            LocalAction = new LocalActionEvent(call.CallId, call.Name, "Search public web",
              null, "failed", false, ResultOutput: searchFeedback, Code: code)
          };
        }
        continue;
      }

      var proposalAttempt = TryResolveChatReadProposal(
        call
      );
      if (proposalAttempt.Failure is not null)
      {
        toolMessages.Add(
          _toolingProtocol.CreateToolResultMessage(
            toolingProfile,
            new CanonicalToolResult(
              call.CallId,
              call.Name,
              "rejected",
              proposalAttempt.Failure.Message,
              false,
              false
            )
          )
        );
        yield return Event(
          requestId,
          "chat.workspace-read-rejected",
          $"Chat read request rejected: {proposalAttempt.Failure.Message}",
          stopwatch,
          model,
          intention
        );
        continue;
      }

      var validation = await TryValidateAsync(
        () => _actionService.ValidateAsync(
          proposalAttempt.Proposal!,
          null,
          cancellationToken
        )
      );
      if (
        validation.Failure is not null
        || validation.Action is null
        || !validation.Action.ReadOnly
        || !workspaceReadsAvailable
        || !availableTools.Contains(
          validation.Action.Tool,
          StringComparer.OrdinalIgnoreCase
        )
      )
      {
        var failure = validation.Failure ?? new LocalActionException(
          "chat-read-only-boundary",
          "Chat mode rejected a local tool proposal because it was not validated as an offered read-only action."
        );
        toolMessages.Add(
          _toolingProtocol.CreateToolResultMessage(
            toolingProfile,
            new CanonicalToolResult(
              call.CallId,
              call.Name,
              "rejected",
              failure.Message,
              false,
              false
            )
          )
        );
        yield return Event(
          requestId,
          "chat.workspace-read-rejected",
          $"Chat read request rejected: {failure.Message}",
          stopwatch,
          model,
          intention
        );
        continue;
      }

      var action = validation.Action;
      var readContextFit = _fileReads.FitContextForRead(toolMessages, toolDefinitions, readContextLimit, readOutputReserve);
      if (readContextFit.Compacted)
      {
        toolMessages.Clear();
        toolMessages.AddRange(readContextFit.Messages);
        yield return Event(requestId, "chat.context-compacted",
          $"Host compacted active read context from {readContextFit.BeforeTokens} to {readContextFit.AfterTokens} estimated tokens; original activity remains available.",
          stopwatch, model, intention);
      }
      yield return Event(
        requestId,
        "chat.workspace-read-started",
        $"Reading from the trusted workspace: {action.Summary}.",
        stopwatch,
        model,
        intention
      ) with
      {
        LocalAction = new LocalActionEvent(call.CallId, action.Tool, action.Summary,
          null, "executing", false)
      };
      var execution = await TryExecuteAsync(
        () => _actionService.ExecuteAsync(
          action,
          null,
          cancellationToken,
          readContextFit.AvailableTokens
        )
      );
      var succeeded = execution.Failure is null
        && execution.Result?.Succeeded == true;
      var output = execution.Failure?.Message
        ?? execution.Result?.Output
        ?? "The workspace read returned no result.";
      toolMessages.Add(
        _toolingProtocol.CreateToolResultMessage(
          toolingProfile,
          new CanonicalToolResult(
            call.CallId,
            action.Tool,
            succeeded
              ? "completed"
              : "failed",
            output,
            succeeded,
            succeeded
          )
        )
      );
      yield return Event(
        requestId,
        succeeded
          ? "chat.workspace-read-completed"
          : "chat.workspace-read-failed",
        succeeded
          ? $"Trusted-workspace read completed: {action.Summary}."
          : $"Trusted-workspace read failed: {output}",
        stopwatch,
        model,
        intention
      ) with
      {
        LocalAction = new LocalActionEvent(call.CallId, action.Tool, action.Summary,
          null, succeeded ? "completed" : "failed", false,
          ResultOutput: action.Tool is "read_file" or "read_files" || output.Length <= 16_000
            ? output : output[..16_000] + "\n[tool result truncated]")
      };
    }

  }

  private async IAsyncEnumerable<ChatStreamEvent> StreamAttemptAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    string requestId,
    string? intention,
    Stopwatch stopwatch,
    GenerationProgress progress,
    string modelRole,
    ProviderChatOptions options,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    var priorAnswerLength = 0;
    await foreach (var item in StreamSteerableAsync(
      progress.Steering,
      (confirm, token) => StreamAttemptCoreAsync(baseUri, model, messages, requestId, intention,
        stopwatch, progress, modelRole, options, confirm, token),
      redirect =>
      {
        if (progress.Answer.Length > priorAnswerLength)
        {
          messages = messages.Append(new ChatMessage("assistant",
            progress.Answer.ToString(priorAnswerLength, progress.Answer.Length - priorAnswerLength))).ToArray();
          priorAnswerLength = progress.Answer.Length;
        }
        messages = messages.Append(new ChatMessage("user", NativeSteeringTurn.MessagePrefix + redirect)).ToArray();
        progress.ResponseSegment.Clear();
        progress.ResponseSegmentActive = false;
        progress.Failure = null;
      },
      cancellationToken))
    {
      yield return item;
    }
  }

  private static async IAsyncEnumerable<T> StreamSteerableAsync<T>(
    NativeSteeringTurn? steering,
    Func<Action?, CancellationToken, IAsyncEnumerable<T>> start,
    Action<string> redirect,
    [EnumeratorCancellation] CancellationToken cancellationToken,
    Func<bool>? canRedirect = null,
    Func<T, bool>? isTerminal = null)
  {
    NativeSteeringTurn.Delivery? delivery = null;
    while (true)
    {
      using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      var pending = delivery;
      var signal = steering?.BeginInference();
      await using (var stream = start(pending is null ? null : () => steering!.Confirm(pending), lifetime.Token)
        .GetAsyncEnumerator(lifetime.Token))
      {
        try
        {
          while (true)
          {
            var next = stream.MoveNextAsync().AsTask();
            while (signal is not null && await Task.WhenAny(next, signal) == signal)
            {
              if (canRedirect?.Invoke() == false)
              {
                steering!.Reject(steering.EndInference());
                signal = steering.BeginInference();
                continue;
              }
              await lifetime.CancelAsync();
              try { await next; }
              catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
              break;
            }
            if (lifetime.IsCancellationRequested) break;
            if (!await next) break;
            if (isTerminal?.Invoke(stream.Current) == true)
            {
              steering?.Reject(steering.EndInference());
              signal = null;
            }
            yield return stream.Current;
          }
        }
        finally
        {
          delivery = steering?.EndInference();
        }
      }
      cancellationToken.ThrowIfCancellationRequested();
      if (delivery is null) yield break;
      if (canRedirect?.Invoke() == false)
      {
        steering?.Reject(delivery);
        throw new HarnessException("steer-effect-unresolved", "Steering stopped because an action needs reconciliation.",
          "A governed effect was unresolved after the previous harness transport stopped.", false);
      }
      if (delivery.Pause is { } pause)
      {
        await pause.WaitForResumeAsync(cancellationToken);
        delivery = null;
        continue;
      }
      redirect(delivery.Request.Message);
    }
  }

  private async IAsyncEnumerable<ChatStreamEvent> StreamAttemptCoreAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    string requestId,
    string? intention,
    Stopwatch stopwatch,
    GenerationProgress progress,
    string modelRole,
    ProviderChatOptions options,
    Action? confirmSteering,
    [EnumeratorCancellation] CancellationToken cancellationToken)
  {
    if (_chatResponseBudget?.ConclusionRequested == true)
    {
      messages = messages.Append(new ChatMessage("system", HostChatResponseBudget.ConclusionInstruction)).ToArray();
      options = options with { WebSearchEnabled = false };
    }
    long liveOutputCharacters = 0;
    long lastLiveOutputTokens = 0;
    var lastLiveContextUpdate = TimeSpan.MinValue;
    await using var updates = _ollamaClient.StreamChatAsync(
      baseUri,
      model,
      messages,
      UsageContext(
        model,
        modelRole,
        "target-response"
      ) with
      { FirstInferenceTokenObserver = confirmSteering },
      options,
      cancellationToken
    ).GetAsyncEnumerator(
      cancellationToken
    );

    while (true)
    {
      OllamaChatUpdate update;

      try
      {
        if (!await updates.MoveNextAsync())
        {
          break;
        }

        update = updates.Current;
      }
      catch (OllamaProviderException exception)
      {
        progress.Failure = exception;
        yield break;
      }
      catch (OllamaRuntimeProfileException exception)
      {
        progress.Failure = exception;
        yield break;
      }

      if (update.Accepted && !progress.ReceivedFirstChunk)
      {
        yield return Event(
          requestId,
          "ollama.generation-accepted",
          "Generation accepted by Ollama.",
          stopwatch,
          model,
          intention
        );
      }

      if (update.ContextResolution is not null)
      {
        progress.ContextResolution = update.ContextResolution;
        if (progress.ContextUsage is not null)
          progress.ContextUsage = WithRuntimeContextUsage(progress.ContextUsage, update.ContextResolution);
      }
      if (
        !progress.RuntimeContextReported
        && update.ContextResolution is not null
      )
      {
        foreach (var contextEvent in RuntimeContextEvents(
          requestId,
          stopwatch,
          model,
          intention,
          update.ContextResolution
        ))
        {
          yield return contextEvent;
        }

        progress.RuntimeContextReported = true;
      }

      if (update.Citations is not null)
      {
        progress.Citations = update.Citations;
      }
      if (update.Activity is { HostedWebSearchCallCount: > 0 } hostedWeb)
        yield return Event(requestId, "web.search-completed",
          $"Provider-hosted web search observed: {hostedWeb.HostedWebSearchCallCount} tool call(s), {hostedWeb.SearchQueryCount} disclosed query(s), {hostedWeb.CitationCount} citation(s).",
          stopwatch, model, intention);

      if (update.Usage is not null)
      {
        progress.Usage = update.Usage;
      }

      if (!string.IsNullOrWhiteSpace(
        update.RetryActivity
      ))
      {
        yield return Event(
          requestId,
          "provider.retry",
          update.RetryActivity,
          stopwatch,
          model,
          intention
        );
      }

      liveOutputCharacters += (update.ThinkingDelta?.Length ?? 0)
        + (update.Delta?.Length ?? 0);
      var liveOutputTokens = Math.Max(
        1,
        (liveOutputCharacters + 2) / 3
      );
      if (
        liveOutputCharacters > 0
        && progress.ContextUsage is not null
        && (
          lastLiveOutputTokens == 0
          || liveOutputTokens - lastLiveOutputTokens >= 64
          || stopwatch.Elapsed - lastLiveContextUpdate >= TimeSpan.FromMilliseconds(500)
        )
      )
      {
        var liveContext = WithEstimatedLiveContextUsage(
          progress.ContextUsage,
          liveOutputTokens
        );
        lastLiveOutputTokens = liveOutputTokens;
        lastLiveContextUpdate = stopwatch.Elapsed;
        yield return new ChatStreamEvent(
          requestId,
          "context.usage",
          DateTimeOffset.UtcNow,
          $"Live estimated active context {liveContext.ActiveContextTokens} of {liveContext.EffectiveLimitTokens} tokens.",
          null,
          model,
          intention,
          stopwatch.ElapsedMilliseconds,
          null,
          null,
          ContextUsage: liveContext
        );
      }

      if (!string.IsNullOrEmpty(
        update.ThinkingDelta
      ))
      {
        progress.ResponseSegment.Clear();
        progress.ResponseSegmentActive = false;
        yield return Event(
          requestId,
          "reasoning.delta",
          null,
          stopwatch,
          model,
          intention
        ) with
        {
          ReasoningDelta = update.ThinkingDelta
        };
      }

      if (string.IsNullOrEmpty(
        update.Delta
      ))
      {
        continue;
      }

      if (!TryAcceptResponseDelta(
        progress,
        update.Delta,
        out var safeDelta,
        out var rejectedMarker
      ))
      {
        if (rejectedMarker is not null)
        {
          progress.Failure = new LocalActionException(
            "reserved-assistant-marker",
            $"The model response was rejected because it began with reserved Host marker '{rejectedMarker}'."
          );
          yield return Event(
            requestId,
            "response.reserved-marker-rejected",
            "A model response attempted to use a Host-reserved protocol marker and was not exposed as assistant content.",
            stopwatch,
            model,
            intention
          );
          yield break;
        }

        continue;
      }

      if (!progress.ReceivedFirstChunk)
      {
        progress.ReceivedFirstChunk = true;
        yield return Event(
          requestId,
          "response.first-chunk",
          "First response chunk received.",
          stopwatch,
          model,
          intention
        );
      }

      progress.Answer.Append(
        safeDelta
      );
      if (!progress.ResponseSegmentActive)
      {
        progress.ResponseSegment.Clear();
        progress.ResponseSegmentActive = true;
      }
      progress.ResponseSegment.Append(safeDelta);
      yield return new ChatStreamEvent(
        requestId,
        "response.delta",
        DateTimeOffset.UtcNow,
        null,
        safeDelta,
        model,
        intention,
        stopwatch.ElapsedMilliseconds,
        null,
        null,
        null,
        _executionSession?.CreateSummary(),
        ResponseSegmentHtml: null
      );
    }

    if (progress.PrefixBuffer.Length > 0 && !progress.PrefixResolved)
    {
      var finalPrefix = progress.PrefixBuffer.ToString();
      progress.PrefixBuffer.Clear();
      progress.PrefixResolved = true;
      progress.ReceivedFirstChunk = true;
      progress.Answer.Append(finalPrefix);
      if (!progress.ResponseSegmentActive)
      {
        progress.ResponseSegment.Clear();
        progress.ResponseSegmentActive = true;
      }
      progress.ResponseSegment.Append(finalPrefix);
      yield return new ChatStreamEvent(
        requestId,
        "response.delta",
        DateTimeOffset.UtcNow,
        null,
        finalPrefix,
        model,
        intention,
        stopwatch.ElapsedMilliseconds,
        null,
        null,
        null,
        _executionSession?.CreateSummary(),
        ResponseSegmentHtml: null
      );
    }
  }

  private async Task<IReadOnlyList<InstalledModel>> GetModelsAsync(
    Uri baseUri,
    CancellationToken cancellationToken
  )
  {
    try
    {
      return await _ollamaClient.GetModelsAsync(
        baseUri,
        cancellationToken
      );
    }
    catch (OllamaProviderException exception)
    {
      throw ToChatException(
        exception,
        null,
        null
      );
    }
  }

  private async Task<ProviderModelCapabilities> ResolveCapabilitiesAsync(
    Uri baseUri,
    string model,
    CancellationToken cancellationToken
  )
  {
    try
    {
      return await _ollamaClient.GetProviderModelCapabilitiesAsync(
        baseUri,
        model,
        cancellationToken
      );
    }
    catch (CapabilityException)
    {
      throw;
    }
    catch (OllamaProviderException exception)
    {
      throw new CapabilityException(
        "unknown-capability",
        "model-capabilities",
        "The selected model capabilities could not be verified.",
        exception.TechnicalMessage,
        ProviderModelReference.Parse(
          model
        ).ProviderId,
        ProviderModelReference.Parse(
          model
        ).ModelId,
        exception.HttpStatus,
        exception.Recoverable,
        exception
      );
    }
  }

  private async Task<(
    ProviderModelCapabilities Capabilities,
    CapabilityException? Warning
  )> ResolveTurnCapabilitiesAsync(
    Uri baseUri,
    string model,
    bool requiresVerifiedOptionalCapabilities,
    CancellationToken cancellationToken
  )
  {
    try
    {
      return (
        await ResolveCapabilitiesAsync(
          baseUri,
          model,
          cancellationToken
        ),
        null
      );
    }
    catch (CapabilityException exception) when (
      !requiresVerifiedOptionalCapabilities
    )
    {
      return (
        new ProviderModelCapabilities(
          Chat: true,
          Streaming: true,
          NativeTools: false,
          Vision: false,
          WebSearch: false,
          ContextTokens: null,
          Source: "unverified-conservative-text-only",
          Confirmed: false
        ),
        exception
      );
    }
  }

  private void ValidateRequestedCapabilities(
    ChatRequest request,
    string model,
    ProviderModelCapabilities capabilities,
    IReadOnlyList<ProviderImagePayload> images
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    if (images.Count > 0 && !capabilities.Vision)
    {
      throw new CapabilityException(
        "unsupported-vision",
        "capability-validation",
        "The selected model cannot receive image attachments.",
        $"Capability source '{capabilities.Source}' did not authorize vision input. Images were not stripped.",
        reference.ProviderId,
        reference.ModelId
      );
    }

    if (
      images.Count > capabilities.MaximumImageCount
      || images.Any(
        image => image.Bytes.LongLength > capabilities.MaximumImageBytes
      )
      || images.Any(
        image => !(capabilities.SupportedImageMimeTypes ?? []).Contains(
          image.MimeType,
          StringComparer.OrdinalIgnoreCase
        )
      )
    )
    {
      throw new CapabilityException(
        "unsupported-vision",
        "capability-validation",
        "The image attachments exceed the selected model capability contract.",
        "The count, byte limit, or MIME type is unsupported by the selected model.",
        reference.ProviderId,
        reference.ModelId
      );
    }

    if (
      images.Count > 0
      && !reference.IsLocalInference
      && (
        string.IsNullOrWhiteSpace(
          request.BrowserSessionId
        )
        || !_cloudImageApprovals.IsApproved(
          request.BrowserSessionId,
          reference.ProviderId
        )
      )
    )
    {
      throw new CapabilityException(
        "cloud-image-approval-required",
        "cloud-image-privacy",
        $"Confirm that {ModelProviderIds.DisplayName(reference.ProviderId)} may receive {images.Sum(image => image.Bytes.LongLength)} image bytes.",
        "Cloud image upload approval is required for the current browser session and provider.",
        reference.ProviderId,
        reference.ModelId
      );
    }
  }

  private static IReadOnlyList<string> CapabilityLabels(
    ProviderModelCapabilities capabilities
  )
  {
    var labels = new List<string>();

    if (capabilities.Chat)
    {
      labels.Add(
        "chat"
      );
    }

    if (capabilities.Streaming)
    {
      labels.Add(
        "streaming"
      );
    }

    if (capabilities.NativeTools)
    {
      labels.Add(
        "tools-advertised"
      );
    }

    if (capabilities.StructuredOutput)
    {
      labels.Add(
        "structured"
      );
    }

    if (capabilities.Reasoning)
    {
      labels.Add(
        "reasoning"
      );
    }

    if (capabilities.WebSearch)
    {
      labels.Add(
        "web"
      );
    }

    if (capabilities.Vision)
    {
      labels.Add(
        "vision"
      );
    }

    return labels;
  }

  private static ContextUsageView CreateContextUsage(
    ConversationContextResult context,
    ProviderModelCapabilities capabilities,
    ApplicationSettings settings,
    ProviderTokenUsage? providerUsage
  )
  {
    var providerLimit = capabilities.ContextTokens;
    var configuredProviderLimit = settings.Context.ProviderContextTokens;
    var effectiveProviderLimit = providerLimit
      ?? configuredProviderLimit;
    var effectiveLimit = Math.Min(
      settings.Context.DefaultContextTokens,
      effectiveProviderLimit
    );
    var inputTokens = providerUsage?.InputTokens
      ?? context.EstimatedInputTokens;
    var outputTokens = providerUsage?.OutputTokens ?? 0;
    var activeTokens = providerUsage is null
      ? 0
      : inputTokens + outputTokens;
    var required = activeTokens > 0
      ? activeTokens
      : inputTokens + settings.Context.ReservedResponseTokens;
    var percentage = required * 100d / Math.Max(1, effectiveLimit);
    var warning = percentage >= 95
      ? 95
      : percentage >= 85
        ? 85
        : percentage >= 70
          ? 70
          : 0;
    return new ContextUsageView(
      context.VisibleMessages,
      context.IncludedMessages,
      context.OmittedMessages,
      context.SystemInstructionTokens,
      context.CurrentUserMessageTokens,
      inputTokens,
      providerUsage is null
        ? "estimated"
        : "exact",
      providerLimit,
      configuredProviderLimit,
      settings.Context.DefaultContextTokens,
      settings.Context.ReservedResponseTokens,
      context.OmittedMessages > 0,
      warning
    ) with
    {
      ConversationTokens = context.EstimatedInputTokens,
      RequiredContextTokens = required,
      EffectiveLimitTokens = effectiveLimit,
      ActiveContextTokens = activeTokens,
      OutputTokens = outputTokens,
      TotalDurationNanoseconds = providerUsage?.TotalDurationNanoseconds,
      LoadDurationNanoseconds = providerUsage?.LoadDurationNanoseconds,
      PromptEvalDurationNanoseconds = providerUsage?.PromptEvalDurationNanoseconds,
      EvalDurationNanoseconds = providerUsage?.EvalDurationNanoseconds,
      PrefillTokens = providerUsage?.PrefillTokens,
      DraftTokens = providerUsage?.DraftTokens,
      AcceptedDraftTokens = providerUsage?.AcceptedDraftTokens
    };
  }

  private async Task<string?> TryCaptureNativeMutationAsync(string requestId, IReadOnlyList<string> targets,
    CancellationToken cancellationToken)
  {
    try
    {
      await _historyFiles.CaptureBeforeMutationAsync(requestId, targets, cancellationToken);
      return null;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WorkspaceProfileException)
    {
      _logger.LogWarning(exception, "Native mutation snapshot failed for {RequestId}; mutation was not approved.", requestId);
      return "snapshot-capture-failed: the original file bytes could not be persisted; mutation was declined. Try a different permitted action.";
    }
  }

  private OllamaContextResolution ResolveSeppiaHarnessContext(
    string model, ProviderModelCapabilities capabilities, ContextSettings context, int estimatedInput)
  {
    var window = ContextWindowOverrideFor(model) ?? capabilities.ContextTokens
      ?? Math.Min(context.DefaultContextTokens, context.ProviderContextTokens);
    var externallyServed = capabilities.Source == "seppia-http-catalog";
    var output = ExecutionProgressPolicy.OutputTokenLimit(window, estimatedInput);
    var maximum = externallyServed ? capabilities.ContextTokens : capabilities.ContextOverrideLimits?.MaximumTokens;
    return new OllamaContextResolution(
      ModelProviderIds.Seppia, model, null, UsageModelRoles.Specialist,
      capabilities.ContextOverrideLimits?.MinimumTokens ?? window, window, window, window,
      (int)Math.Min(int.MaxValue, (long)estimatedInput + output), output, 0, maximum,
      ContextWindowOverrideFor(model) is not null, false, false, false, null,
      externallyServed ? "The harness budget follows the configured Seppia connection."
        : "The Seppia worker and harness use the same Host-selected window.",
      RequestedContextTokens: externallyServed ? null : window
    );
  }

  private static ContextUsageView CreateExternalHarnessContextUsage(
    ConversationContextResult context,
    ProviderModelCapabilities capabilities,
    ApplicationSettings settings,
    int? runtimeContextTokens,
    OllamaContextResolution resolution
  )
  {
    var usage = WithRuntimeContextUsage(CreateContextUsage(context, capabilities, settings, null), resolution);
    var effectiveLimit = runtimeContextTokens ?? resolution.EffectiveContextTokens;
    return usage with
    {
      ConversationTokens = context.EstimatedInputTokens,
      ReservedResponseTokens = resolution.OutputTokenLimit,
      RequiredContextTokens = resolution.RequiredContextTokens,
      EffectiveLimitTokens = effectiveLimit,
      InferenceSequence = 1
    };
  }

  private static ContextUsageView WithRuntimeContextUsage(ContextUsageView usage, OllamaContextResolution? resolution)
  {
    if (resolution is null) return usage;
    var percentage = (usage.ActiveContextTokens > 0 ? usage.ActiveContextTokens : usage.InputTokens + resolution.OutputTokenLimit)
      * 100d / Math.Max(1, resolution.EffectiveContextTokens);
    return usage with
    {
      RequestedContextTokens = resolution.RequestedContextTokens ?? resolution.TargetContextTokens,
      ModelMaximumContextTokens = resolution.DeclaredModelMaximum,
      EffectiveLimitTokens = resolution.EffectiveContextTokens,
      ReservedResponseTokens = resolution.OutputTokenLimit,
      WarningThreshold = percentage >= 95 ? 95 : percentage >= 85 ? 85 : percentage >= 70 ? 70 : 0
    };
  }

  private static ContextUsageView WithExactContextUsage(
    ContextUsageView usage,
    long inputTokens,
    long? activeContextTokens = null,
    long? reportedContextWindowTokens = null
  )
  {
    var configuredEffectiveLimit = usage.EffectiveLimitTokens > 0
      ? usage.EffectiveLimitTokens
      : Math.Min(
        usage.ApplicationLimit,
        usage.ProviderMaximumTokens ?? usage.ConfiguredProviderLimit
      );
    var effectiveLimit = reportedContextWindowTokens is > 0
      ? (int)Math.Min(
        configuredEffectiveLimit,
        reportedContextWindowTokens.Value
      )
      : configuredEffectiveLimit;
    var activeTokens = activeContextTokens is > 0
      ? activeContextTokens.Value
      : inputTokens;
    var percentage = activeContextTokens is > 0
      ? activeTokens * 100d / Math.Max(1, effectiveLimit)
      : inputTokens * 100d / Math.Max(
        1,
        effectiveLimit - usage.ReservedResponseTokens
      );
    var warning = percentage >= 95
      ? 95
      : percentage >= 85
        ? 85
        : percentage >= 70
          ? 70
          : 0;
    return usage with
    {
      InputTokens = inputTokens,
      ActiveContextTokens = activeTokens,
      OutputTokens = Math.Max(
        0,
        activeTokens - inputTokens
      ),
      Accuracy = "exact",
      RequiredContextTokens = activeContextTokens is > 0
        ? activeTokens
        : inputTokens + usage.ReservedResponseTokens,
      EffectiveLimitTokens = effectiveLimit,
      WarningThreshold = warning
    };
  }

  private static ContextUsageView WithEstimatedLiveContextUsage(
    ContextUsageView usage,
    long outputTokens
  )
  {
    var effectiveLimit = usage.EffectiveLimitTokens > 0
      ? usage.EffectiveLimitTokens
      : Math.Min(
        usage.ApplicationLimit,
        usage.ProviderMaximumTokens ?? usage.ConfiguredProviderLimit
      );
    var totalOutputTokens = Math.Max(0, usage.OutputTokens)
      + Math.Max(0, outputTokens);
    var activeTokens = usage.InputTokens + totalOutputTokens;
    var percentage = activeTokens * 100d / Math.Max(1, effectiveLimit);
    var warning = percentage >= 95
      ? 95
      : percentage >= 85
        ? 85
        : percentage >= 70
          ? 70
          : 0;
    return usage with
    {
      ActiveContextTokens = activeTokens,
      OutputTokens = totalOutputTokens,
      Accuracy = "estimated",
      RequiredContextTokens = activeTokens,
      EffectiveLimitTokens = effectiveLimit,
      WarningThreshold = warning
    };
  }

  private static ContextUsageView CreateSpecialistContextUsage(
    SpecialistContextMeasurement measurement,
    CoordinatorInputBudget budget,
    ApplicationSettings settings,
    int? providerMaximumTokens,
    int visibleMessages,
    int conversationOmittedMessages,
    int inferenceSequence,
    bool compacted,
    long beforeCompactionTokens,
    long afterCompactionTokens,
    int omittedBlocks,
    ProviderTokenUsage? providerUsage = null
  )
  {
    var inputTokens = providerUsage?.InputTokens ?? measurement.InputTokens;
    var outputTokens = providerUsage?.OutputTokens ?? 0;
    var activeTokens = providerUsage is null
      ? 0
      : inputTokens + outputTokens;
    var required = activeTokens > 0
      ? activeTokens
      : inputTokens + budget.ReservedOutputTokens;
    var percentage = required * 100d / Math.Max(1, budget.MaximumContextTokens);
    var warning = percentage >= 95
      ? 95
      : percentage >= 85
        ? 85
        : percentage >= 70
          ? 70
          : 0;
    return new ContextUsageView(
      visibleMessages,
      measurement.IncludedMessages,
      conversationOmittedMessages,
      measurement.SystemInstructionTokens,
      measurement.CurrentUserMessageTokens,
      inputTokens,
      providerUsage is null
        ? "estimated"
        : "exact",
      providerMaximumTokens,
      settings.Context.ProviderContextTokens,
      settings.Context.DefaultContextTokens,
      budget.ReservedOutputTokens,
      conversationOmittedMessages > 0 || omittedBlocks > 0,
      warning,
      measurement.ConversationTokens,
      measurement.ProjectContextTokens,
      measurement.ToolDiscoveryTokens,
      measurement.GrantedToolSchemaTokens,
      measurement.HostStateTokens,
      measurement.StructuralOverheadTokens,
      required,
      budget.MaximumContextTokens,
      measurement.Estimator,
      inferenceSequence,
      compacted,
      measurement.CompactionEligible,
      beforeCompactionTokens,
      afterCompactionTokens,
      omittedBlocks,
      activeTokens,
      outputTokens,
      providerUsage?.TotalDurationNanoseconds,
      providerUsage?.LoadDurationNanoseconds,
      providerUsage?.PromptEvalDurationNanoseconds,
      providerUsage?.EvalDurationNanoseconds,
      RequestedContextTokens: budget.RequestedContextTokens,
      ModelMaximumContextTokens: providerMaximumTokens,
      PrefillTokens: providerUsage?.PrefillTokens,
      DraftTokens: providerUsage?.DraftTokens,
      AcceptedDraftTokens: providerUsage?.AcceptedDraftTokens
    );
  }

  private static bool ShouldCompactContext(
    SpecialistContextMeasurement measurement,
    CoordinatorInputBudget budget,
    ExecutionProgress progress
  )
  {
    var required = measurement.InputTokens + budget.ReservedOutputTokens;
    if (progress.LatestContextUsage is { Accuracy: "exact" } previous
      && (previous.Compacted ? previous.AfterCompactionTokens : previous.BeforeCompactionTokens) is { } previousEstimate
      && measurement.InputTokens >= previousEstimate)
    {
      var newEstimatedTokens = measurement.InputTokens - previousEstimate;
      required = Math.Max(required, previous.InputTokens + newEstimatedTokens + budget.ReservedOutputTokens);
    }
    var percentage = required * 100d / Math.Max(
      1,
      budget.MaximumContextTokens
    );
    return measurement.InputTokens > budget.MaximumInputTokens
      || progress.ManualCompactionPending
      || percentage >= 85;
  }

  private async Task<GuidanceAttempt> TryPrepareGuidanceAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    CancellationToken cancellationToken
  )
  {
    try
    {
      var settings = await _settingsStore.GetAsync(cancellationToken);
      var scope = ExecutionTurnToolPolicy.Resolve(
        messages.Select(message => (message.Role, (string?)message.Content))
      );
      var fileCreationOutputLimit = scope.Allows("create_file")
        || scope.Allows("create_files")
          ? settings.Execution.FileCreationOutputTokenLimit
          : null;
      return new GuidanceAttempt(
        await _expertGuidance.PrepareAsync(
          baseUri,
          model,
          messages,
          UsageContext(
            model,
            UsageModelRoles.Specialist,
            "expert-execution-guidance"
          ),
          cancellationToken,
          maximumOutputTokens: fileCreationOutputLimit
        ),
        null
      );
    }
    catch (LocalActionException exception)
    {
      return new GuidanceAttempt(
        null,
        exception
      );
    }
    catch (OllamaProviderException exception)
    {
      return new GuidanceAttempt(
        null,
        exception
      );
    }
    catch (OllamaRuntimeProfileException exception)
    {
      return new GuidanceAttempt(null, exception);
    }
  }

  private async Task<LocalActionPlanningResult> PlanStructuredActionAsync(
    Uri baseUri,
    string model,
    ExecutionProgress progress,
    string usageModelRole,
    CancellationToken cancellationToken,
    int? maximumOutputTokens = null,
    Action? firstInferenceTokenObserver = null,
    bool workerCheckIn = false
  )
  {
    ProviderTokenUsage? providerUsage = null;
    var guidance = await _expertGuidance.PrepareAsync(
      baseUri,
      model,
      progress.Messages,
      UsageContext(
        model,
        usageModelRole,
        "structured-action-coordination"
      ) with
      {
        ContextRecoveryOutputLimit = progress.ContextRecoveryOutputLimit,
        FirstInferenceTokenObserver = firstInferenceTokenObserver
      },
      cancellationToken,
      usage => providerUsage = usage,
      progress.ProviderOptions,
      maximumOutputTokens,
      toolScope: progress.ToolScope
    );
    progress.Guidance = guidance;
    var assistantMessage = new OllamaToolMessage(
      "assistant",
      ExpertExecutionGuidanceService.Serialize(
        guidance
      )
    );

    if (!guidance.ActionRequired)
    {
      return new LocalActionPlanningResult(
        null,
        _toolWindow is null && !workerCheckIn ? assistantMessage : assistantMessage with { Content = guidance.Objective },
        true,
        Usage: providerUsage
      );
    }

    var action = guidance.Actions.Single();
    var planStepId = action.Arguments.TryGetProperty(
      "stepId",
      out var stepIdElement
    ) && stepIdElement.ValueKind == JsonValueKind.String
      ? stepIdElement.GetString()
      : null;
    var structuredProposal = new LocalActionProposal(
      action.Tool,
      RemoveJsonProperty(
        action.Arguments,
        "stepId"
      ),
      action.Title,
      action.OriginalTool,
      action.ToolResolutionSource,
      planStepId
    );
    return new LocalActionPlanningResult(
      structuredProposal,
      assistantMessage,
      false,
      Usage: providerUsage,
      ActionIntroduction: guidance.Objective.Trim()
    );
  }

  private static JsonElement RemoveJsonProperty(
    JsonElement value,
    string propertyName
  )
  {
    if (!value.TryGetProperty(propertyName, out _))
    {
      return value.Clone();
    }
    var node = JsonNode.Parse(
      value.GetRawText()
    )!.AsObject();
    node.Remove(
      propertyName
    );
    return JsonSerializer.SerializeToElement(
      node
    );
  }

  private static bool TryPromoteNestedCreateFilesPlanStepId(
    JsonElement arguments,
    out JsonElement normalizedArguments,
    out string? planStepId
  )
  {
    normalizedArguments = arguments.Clone();
    planStepId = null;
    if (
      arguments.ValueKind != JsonValueKind.Object
      || !arguments.TryGetProperty("files", out var files)
      || files.ValueKind != JsonValueKind.Array
    )
    {
      return false;
    }

    var root = JsonNode.Parse(arguments.GetRawText())?.AsObject();
    var fileNodes = root?["files"] as JsonArray;
    if (fileNodes is null)
    {
      return false;
    }

    string? candidate = null;
    var found = false;
    foreach (var fileNode in fileNodes)
    {
      if (fileNode is not JsonObject file)
      {
        return false;
      }
      if (!file.TryGetPropertyValue("stepId", out var nestedValue))
      {
        continue;
      }
      if (
        nestedValue is not JsonValue value
        || !value.TryGetValue<string>(out var nestedStepId)
        || string.IsNullOrWhiteSpace(nestedStepId)
      )
      {
        return false;
      }
      if (
        candidate is not null
        && !string.Equals(candidate, nestedStepId, StringComparison.Ordinal)
      )
      {
        return false;
      }
      candidate = nestedStepId;
      found = true;
    }
    if (!found)
    {
      return false;
    }

    foreach (var fileNode in fileNodes)
    {
      fileNode!.AsObject().Remove("stepId");
    }
    normalizedArguments = JsonSerializer.SerializeToElement(root);
    planStepId = candidate;
    return true;
  }

  private static bool ContainsModel(
    IReadOnlyList<InstalledModel> models,
    string model
  )
  {
    return models.Any(
      installed => string.Equals(
        installed.Name,
        model,
        StringComparison.OrdinalIgnoreCase
      )
    );
  }

  private static string? ResolveLocalFallback(
    ApplicationSettings settings,
    string intention,
    IReadOnlyList<InstalledModel> models
  )
  {
    if (!settings.Intentions.TryGetValue(
      intention,
      out var intentionSettings
    ))
    {
      return null;
    }

    var fallback = CloudFallbackPolicy.ResolveFallback(
      intentionSettings,
      settings.DefaultModel
    );

    return ProviderModelReference.Parse(
      fallback
    ).IsLocal && ContainsModel(
      models,
      fallback
    )
      ? fallback
      : null;
  }

  private static bool CanUseLocalFallback(
    RoutedProviderException exception
  )
  {
    if (!exception.Recoverable)
    {
      return false;
    }

    return exception.Code is
      "provider-rate-limited"
      or "provider-timeout"
      or "provider-unavailable"
      or "provider-disconnected"
      or "provider-request-failed";
  }

  private async Task<PlanningAttempt> TryPlanAsync(
    Func<Task<LocalActionPlanningResult>> action
  )
  {
    try
    {
      return new PlanningAttempt(
        await action(),
        null
      );
    }
    catch (LocalActionException exception)
    {
      return new PlanningAttempt(
        null,
        exception
      );
    }
    catch (OllamaProviderException exception)
    {
      return new PlanningAttempt(
        null,
        exception
      );
    }
    catch (OllamaRuntimeProfileException exception)
    {
      return new PlanningAttempt(null, exception);
    }
  }

  private ToolsetGrantAttempt TryGrantToolset(
    LocalActionProposal proposal,
    ExecutionProgress progress
  )
  {
    try
    {
      if (progress.ToolsetRequestCount > MaximumToolsetRequestsPerTurn)
      {
        throw new LocalActionException(
          "toolset-negotiation-budget",
          $"The specialist exceeded the bounded allowance of {MaximumToolsetRequestsPerTurn} toolset requests for this turn."
        );
      }

      if (proposal.Arguments.ValueKind != JsonValueKind.Object)
      {
        throw new LocalActionException(
          "toolset-negotiation",
          "request_toolset arguments must be a JSON object."
        );
      }

      var unexpected = proposal.Arguments.EnumerateObject().Select(
        property => property.Name
      ).FirstOrDefault(
        property => property is not "tools" and not "reason"
      );
      if (unexpected is not null)
      {
        throw new LocalActionException(
          "toolset-negotiation",
          $"request_toolset does not accept property '{unexpected}'."
        );
      }

      if (
        !proposal.Arguments.TryGetProperty(
          "tools",
          out var tools
        )
        || tools.ValueKind != JsonValueKind.Array
      )
      {
        throw new LocalActionException(
          "toolset-negotiation",
          "request_toolset requires a tools array."
        );
      }

      var requested = tools.EnumerateArray().ToArray();
      if (requested.Length is < 1 or > 8)
      {
        throw new LocalActionException(
          "toolset-negotiation",
          "request_toolset must name between 1 and 8 tools."
        );
      }

      if (
        proposal.Arguments.TryGetProperty(
          "reason",
          out var reason
        )
        && (
          reason.ValueKind != JsonValueKind.String
          || (reason.GetString()?.Length ?? 0) > 1_000
        )
      )
      {
        throw new LocalActionException(
          "toolset-negotiation",
          "request_toolset reason must be a string of at most 1000 characters."
        );
      }

      var resolutions = new List<ToolNameResolution>();
      var requestedCanonical = new HashSet<string>(
        StringComparer.OrdinalIgnoreCase
      );

      foreach (var requestedTool in requested)
      {
        if (
          requestedTool.ValueKind != JsonValueKind.String
          || string.IsNullOrWhiteSpace(
            requestedTool.GetString()
          )
        )
        {
          throw new LocalActionException(
            "toolset-negotiation",
            "Every requested tool name must be a non-empty string."
          );
        }

        var resolution = _toolNames.Resolve(
          requestedTool.GetString()!,
          progress.ToolScope.AvailableTools
        );
        if (!requestedCanonical.Add(
          resolution.CanonicalName
        ))
        {
          throw new LocalActionException(
            "toolset-negotiation",
            $"Tool '{resolution.OriginalName}' duplicates canonical tool '{resolution.CanonicalName}' in the same request."
          );
        }
        resolutions.Add(
          resolution
        );
      }

      if (resolutions.All(
        resolution => progress.GrantedTools.Contains(
          resolution.CanonicalName
        )
      ))
      {
        throw new LocalActionException(
          "toolset-negotiation",
          "Every requested tool schema is already granted; request only a missing capability or continue with the enabled tools."
        );
      }

      foreach (var resolution in resolutions)
      {
        progress.GrantedTools.Add(
          resolution.CanonicalName
        );
      }

      return new ToolsetGrantAttempt(
        resolutions,
        null
      );
    }
    catch (LocalActionException exception)
    {
      return new ToolsetGrantAttempt(
        [],
        exception
      );
    }
  }

  private static async Task<ValidationAttempt> TryValidateAsync(
    Func<Task<ValidatedLocalAction>> action
  )
  {
    try
    {
      return new ValidationAttempt(
        await action(),
        null
      );
    }
    catch (LocalActionException exception)
    {
      return new ValidationAttempt(
        null,
        exception
      );
    }
  }

  private ChatReadProposalAttempt TryResolveChatReadProposal(
    CanonicalToolCall call
  )
  {
    try
    {
      var resolution = _toolNames.Resolve(
        call.Name,
        ChatWorkspaceReadOnlyTools
      );
      return new ChatReadProposalAttempt(
        new LocalActionProposal(
          resolution.CanonicalName,
          call.Arguments.Clone(),
          "Chat read-only workspace inspection.",
          resolution.OriginalName,
          resolution.Source
        ),
        null
      );
    }
    catch (LocalActionException exception)
    {
      return new ChatReadProposalAttempt(
        null,
        exception
      );
    }
  }

  private static async Task<ExecutionAttempt> TryExecuteAsync(
    Func<Task<LocalActionResult>> action
  )
  {
    var stopwatch = Stopwatch.StartNew();

    try
    {
      return new ExecutionAttempt(
        await action(),
        null,
        stopwatch.ElapsedMilliseconds
      );
    }
    catch (LocalActionException exception)
    {
      return new ExecutionAttempt(
        null,
        exception,
        stopwatch.ElapsedMilliseconds
      );
    }
  }

  private static ExecutionProcessReview? CreateFailedProcessReview(
    ValidatedLocalAction action,
    LocalActionException exception,
    long durationMilliseconds,
    ExecutionSession? executionSession
  )
  {
    if (action.Tool != "run_process")
    {
      return null;
    }

    var arguments = action.Arguments.TryGetProperty(
      "arguments",
      out var argumentElement
    ) && argumentElement.ValueKind == System.Text.Json.JsonValueKind.Array
      ? argumentElement.EnumerateArray()
        .Select(
          item => item.GetString() ?? string.Empty
        ).ToArray()
      : [];
    return new ExecutionProcessReview(
      action.Arguments.TryGetProperty(
        "executable",
        out var executableElement
      )
        ? executableElement.GetString() ?? string.Empty
        : string.Empty,
      arguments,
      executionSession is not null
        && action.WorkingDirectory is not null
        ? Path.GetRelativePath(
          executionSession.WorkspacePath,
          action.WorkingDirectory
        )
        : action.WorkingDirectory ?? string.Empty,
      null,
      durationMilliseconds,
      false,
      false,
      false,
      false,
      string.Empty,
      exception.Message
    );
  }

  private static ChatStageException ToChatException(
    OllamaProviderException exception,
    string? model,
    string? intention
  )
  {
    var routed = exception as RoutedProviderException;
    var capability = exception as CapabilityException;

    return new ChatStageException(
      exception.Stage,
      exception.Message,
      exception.TechnicalMessage,
      model,
      intention,
      exception.HttpStatus,
      exception.Recoverable,
      exception,
      routed is null && capability is null
        ? null
        : new Dictionary<string, string?>(
          StringComparer.Ordinal
        )
        {
          ["code"] = routed?.Code
            ?? capability!.Code,
          ["providerTraceId"] = routed?.TraceId
            ?? capability!.TraceId,
          ["requestRemaining"] = routed?.RateLimit?.RequestRemaining?.ToString(),
          ["tokenRemaining"] = routed?.RateLimit?.TokenRemaining?.ToString()
        },
      routed?.Provider
        ?? capability?.Provider
        ?? (model is null ? ModelProviderIds.OllamaLocal : ProviderModelReference.Parse(model).ProviderId)
    );
  }

  private static ChatStageException ToChatException(
    OllamaRuntimeProfileException exception,
    string? model,
    string? intention
  )
  {
    return new ChatStageException(
      exception.Error.Stage,
      exception.Error.Message,
      exception.Error.Diagnostic,
      model ?? exception.Error.Model,
      intention,
      exception.Error.Code == "request-context-does-not-fit"
        ? 413
        : 400,
      exception.Error.Retryable,
      exception,
      new Dictionary<string, string?>(
        StringComparer.Ordinal
      )
      {
        ["code"] = exception.Error.Code,
        ["providerTraceId"] = exception.Error.TraceId,
        ["role"] = exception.Error.Role,
        ["requestedContext"] = exception.Error.RequestedContext?.ToString(),
        ["actualContext"] = exception.Error.ActualContext?.ToString(),
        ["estimatedInputTokens"] = exception.Error.EstimatedInputTokens?.ToString(),
        ["reservedOutputTokens"] = exception.Error.ReservedOutputTokens?.ToString(),
        ["requiredContextTokens"] = exception.Error.RequiredContextTokens?.ToString(),
        ["maximumContextTokens"] = exception.Error.MaximumContextTokens?.ToString(),
        ["effectiveContextTokens"] = exception.Error.EffectiveContextTokens?.ToString()
      },
      exception.Error.Provider
    );
  }

  private static ChatStageException ToChatException(
    Exception exception,
    string? model,
    string? intention
  )
  {
    return exception switch
    {
      OllamaProviderException provider => ToChatException(
        provider,
        model,
        intention
      ),
      OllamaRuntimeProfileException runtime => ToChatException(
        runtime,
        model,
        intention
      ),
      LocalActionException local => ToChatException(
        local,
        model,
        intention
      ),
      ChatStageException stage => stage,
      _ => new ChatStageException(
        "generation",
        "The model request could not be completed.",
        exception.Message,
        model,
        intention,
        500,
        false,
        exception
      )
    };
  }

  private static ChatStageException ToChatException(
    LocalActionException exception,
    string? model,
    string? intention
  )
  {
    return new ChatStageException(
      exception.Stage,
      exception.Message,
      exception.InnerException?.Message ?? exception.Message,
      model,
      intention,
      400,
      true,
      exception
    );
  }

  private async Task<ApprovalRevisionValidation> ValidateApprovalRevisionAsync(
    ValidatedLocalAction currentAction,
    string editedText,
    ExecutionSession executionSession,
    CancellationToken cancellationToken
  )
  {
    if (currentAction.Tool is "download_file" or "download_files"
      && currentAction.DownloadConflicts?.Count > 0)
    {
      try
      {
        using var document = JsonDocument.Parse(editedText);
        if (document.RootElement.ValueKind != JsonValueKind.Object
          || !document.RootElement.TryGetProperty("decisions", out var entries)
          || entries.ValueKind != JsonValueKind.Array
          || entries.GetArrayLength() != currentAction.DownloadConflicts.Count)
        {
          throw new LocalActionException("download-decision", "Provide one keep-or-replace choice for each existing destination.");
        }
        var remaining = currentAction.DownloadConflicts
          .Select(conflict => conflict.RelativePath)
          .ToHashSet(FileSystemPathSemantics.Comparer);
        var decisions = new Dictionary<string, string>(FileSystemPathSemantics.Comparer);
        foreach (var entry in entries.EnumerateArray())
        {
          if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("path", out var pathElement)
            || pathElement.ValueKind != JsonValueKind.String
            || !entry.TryGetProperty("choice", out var choiceElement)
            || choiceElement.ValueKind != JsonValueKind.String)
          {
            throw new LocalActionException("download-decision", "Each existing destination needs a path and a keep-or-replace choice.");
          }
          var path = pathElement.GetString() ?? string.Empty;
          var choice = choiceElement.GetString() ?? string.Empty;
          if (!remaining.Remove(path) || choice is not "keep" and not "replace")
          {
            throw new LocalActionException("download-decision", "A download choice has an unknown path, duplicate path, or invalid value.");
          }
          decisions.Add(path, choice);
        }
        return new ApprovalRevisionValidation(
          true,
          currentAction with { DownloadDecisions = decisions }
        );
      }
      catch (LocalActionException exception)
      {
        return new ApprovalRevisionValidation(false, null, exception.Message);
      }
      catch (JsonException)
      {
        return new ApprovalRevisionValidation(false, null, "The download choices are not valid JSON.");
      }
    }

    if (!IsEditableApprovalAction(
      currentAction
    ))
    {
      return new ApprovalRevisionValidation(
        false,
        null,
        "This action does not expose an editable command contract."
      );
    }

    try
    {
      if (string.IsNullOrWhiteSpace(editedText) || editedText.Length > 64_000)
      {
        throw new LocalActionException(
          "approval-revision",
          "The edited action must contain between 1 and 64,000 characters."
        );
      }

      var revisedArguments = currentAction.Arguments.EnumerateObject().ToDictionary(
        property => property.Name,
        property => property.Value.Clone(),
        StringComparer.Ordinal
      );

      if (currentAction.Tool == "run_process")
      {
        var tokens = ParseApprovalTokens(
          editedText
        );

        if (tokens.Count == 0)
        {
          throw new LocalActionException(
            "approval-revision",
            "The edited command must include an executable."
          );
        }

        revisedArguments["executable"] = JsonSerializer.SerializeToElement(
          tokens[0]
        );
        revisedArguments["arguments"] = JsonSerializer.SerializeToElement(
          tokens.Skip(
            1
          ).ToArray()
        );
      }
      else if (IsPathListApprovalAction(currentAction))
      {
        var paths = editedText.Split(
          '\n',
          StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries
        );

        if (paths.Length == 0)
        {
          throw new LocalActionException(
            "approval-revision",
            "The edited Git action must include at least one repository-relative path."
          );
        }

        revisedArguments["paths"] = JsonSerializer.SerializeToElement(
          paths
        );
      }
      else
      {
        using var document = JsonDocument.Parse(editedText);

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
          throw new LocalActionException(
            "approval-revision",
            "The edited structured arguments must be a JSON object."
          );
        }

        revisedArguments = document.RootElement.EnumerateObject().ToDictionary(
          property => property.Name,
          property => property.Value.Clone(),
          StringComparer.Ordinal
        );
      }

      var proposal = new LocalActionProposal(
        currentAction.Tool,
        JsonSerializer.SerializeToElement(
          revisedArguments
        ),
        "Edited by the user before approval.",
        currentAction.OriginalTool,
        currentAction.ToolResolutionSource,
        currentAction.PlanStepId
      );
      var revised = await _actionService.ValidateAsync(
        proposal,
        executionSession,
        cancellationToken
      );
      return new ApprovalRevisionValidation(
        true,
        revised with
        {
          ActionId = currentAction.ActionId
        }
      );
    }
    catch (LocalActionException exception)
    {
      return new ApprovalRevisionValidation(
        false,
        null,
        exception.Message
      );
    }
    catch (JsonException exception)
    {
      return new ApprovalRevisionValidation(
        false,
        null,
        $"The edited structured arguments are not valid JSON: {exception.Message}"
      );
    }
  }

  private static IReadOnlyList<string> ParseApprovalTokens(
    string value
  )
  {
    if (
      string.IsNullOrWhiteSpace(
        value
      )
      || value.Length > 4_000
    )
    {
      throw new LocalActionException(
        "approval-revision",
        "The edited command must contain between 1 and 4,000 characters."
      );
    }

    var tokens = new List<string>();
    var current = new StringBuilder();
    char? quote = null;
    var tokenStarted = false;

    for (var index = 0; index < value.Length; index++)
    {
      var character = value[index];

      if (
        character == '\\'
        && index + 1 < value.Length
        && quote is not null
        && (value[index + 1] == quote || value[index + 1] == '\\')
      )
      {
        current.Append(
          value[index + 1]
        );
        tokenStarted = true;
        index++;
        continue;
      }

      if (character is '\'' or '"')
      {
        if (quote is null)
        {
          quote = character;
          tokenStarted = true;
          continue;
        }

        if (quote == character)
        {
          quote = null;
          continue;
        }
      }

      if (
        char.IsWhiteSpace(
          character
        )
        && quote is null
      )
      {
        if (tokenStarted)
        {
          tokens.Add(
            current.ToString()
          );
          current.Clear();
          tokenStarted = false;
        }
        continue;
      }

      current.Append(
        character
      );
      tokenStarted = true;
    }

    if (quote is not null)
    {
      throw new LocalActionException(
        "approval-revision",
        "The edited command contains an unterminated quoted argument."
      );
    }

    if (tokenStarted)
    {
      tokens.Add(
        current.ToString()
      );
    }

    if (tokens.Count > 128)
    {
      throw new LocalActionException(
        "approval-revision",
        "The edited command exceeds the 128-argument limit."
      );
    }

    return tokens;
  }

  private void ValidateInteractionMode(
    ChatRequest request
  )
  {
    if (
      !string.Equals(
        request.InteractionMode,
        "chat",
        StringComparison.Ordinal
      )
      && !string.Equals(
        request.InteractionMode,
        "execute",
        StringComparison.Ordinal
      )
    )
    {
      throw new ChatStageException(
        "request-validation",
        "Interaction mode must be chat or execute.",
        $"Unsupported interaction mode: {request.InteractionMode}.",
        request.Model,
        null,
        400,
        true
      );
    }

    if (
      !request.AutoModelHarness
      && (
        string.IsNullOrWhiteSpace(request.Harness)
        || !_harnesses.TryGetDefinition(request.Harness, out _)
      )
    )
    {
      throw new ChatStageException(
        "request-validation",
        "The selected harness is not registered.",
        $"Unsupported harness: {request.Harness}.",
        request.Model,
        null,
        400,
        true
      );
    }

    if (
      request.AutoModelHarness
      && !string.Equals(
        request.InteractionMode,
        "execute",
        StringComparison.Ordinal
      )
    )
    {
      throw new ChatStageException(
        "request-validation",
        "Auto Model × Harness is available in Execute mode only.",
        "The request enabled Auto Model × Harness outside Execute mode.",
        request.Model,
        null,
        400,
        true
      );
    }

    if (
      !string.Equals(
        request.ApprovalPolicy,
        "ask",
        StringComparison.Ordinal
      )
      && !string.Equals(
        request.ApprovalPolicy,
        "auto",
        StringComparison.Ordinal
      )
      && !string.Equals(
        request.ApprovalPolicy,
        "autonomous",
        StringComparison.Ordinal
      )
    )
    {
      throw new ChatStageException(
        "request-validation",
        "Approval policy must be ask, auto, or autonomous.",
        $"Unsupported approval policy: {request.ApprovalPolicy}.",
        request.Model,
        null,
        400,
        true
      );
    }
  }

  private static void ValidateDiagnosticTraceReference(
    ChatRequest request
  )
  {
    var traceId = request.DiagnosticTraceId;
    if (
      request.HideUserMessage
      && (
        string.IsNullOrWhiteSpace(traceId)
        || !string.Equals(
          request.InteractionMode,
          "chat",
          StringComparison.Ordinal
        )
      )
    )
    {
      throw new ChatStageException(
        "request-validation",
        "Hidden user messages are reserved for read-only diagnostic investigation.",
        "hideUserMessage requires Chat mode and one exact diagnosticTraceId.",
        request.Model,
        null,
        400,
        false,
        details: new Dictionary<string, string?>
        {
          ["code"] = "diagnostic-hidden-message-invalid"
        }
      );
    }
    if (string.IsNullOrWhiteSpace(traceId))
    {
      return;
    }

    try
    {
      JsonlIncidentJournal.ValidateTraceId(traceId);
    }
    catch (ArgumentException exception)
    {
      throw new ChatStageException(
        "request-validation",
        "The diagnostic trace identifier is invalid.",
        "diagnosticTraceId must contain one exact canonical trace identifier.",
        null,
        null,
        400,
        false,
        exception,
        new Dictionary<string, string?>
        {
          ["code"] = "diagnostic-trace-id-invalid"
        }
      );
    }
  }

  private HarnessDefinition GetHarnessDefinition(string harnessId)
  {
    if (_harnesses.TryGetDefinition(harnessId, out var definition))
    {
      return definition;
    }

    throw new ChatStageException(
      "request-validation",
      "The selected harness is not registered.",
      $"Unsupported harness: {harnessId}.",
      null,
      null,
      400,
      true
    );
  }

  private static string HarnessLabel(HarnessDefinition definition)
  {
    return definition.Experimental
      ? $"{definition.DisplayName} (Experimental)"
      : definition.DisplayName;
  }

  private static string HarnessProviderUnsupportedMessage(
    HarnessDefinition definition
  )
  {
    if (
      definition.SupportedProviders is [ModelProviderIds.OllamaLocal]
    )
    {
      return $"{HarnessLabel(definition)} supports Ollama Local models only.";
    }

    return $"{HarnessLabel(definition)} does not support the selected provider.";
  }

  private static bool HasMutationCapability(
    HostCapabilityProfile profile
  )
  {
    return profile.ToolScope.AvailableTools.Any(
      tool => tool is "create_file"
        or "create_files"
        or "download_file"
        or "download_files"
        or "write_file"
        or "replace_text"
        or "apply_patch"
        or "delete_paths"
        or "rename_path"
        or "create_directory"
        or "run_process"
        or "git_stage_files"
        or "git_unstage_files"
        or "git_create_commit"
        or "git_create_annotated_tag"
        or "git_push_current_branch"
        or "git_push_tag"
    );
  }

  private ChatStreamEvent ActionEvent(
    string requestId,
    string type,
    string message,
    Stopwatch stopwatch,
    string model,
    string intention,
    ValidatedLocalAction action,
    string state,
    bool requiresApproval,
    string? resultOutput = null,
    string? code = null
  )
  {
    return new ChatStreamEvent(
      requestId,
      type,
      DateTimeOffset.UtcNow,
      message,
      null,
      model,
      intention,
      stopwatch.ElapsedMilliseconds,
      null,
      null,
      new LocalActionEvent(
        action.ActionId,
        action.Tool,
        action.Summary,
        action.Preview,
        state,
        requiresApproval,
        _executionSession?.Id,
        action.PendingFileChange?.UndoAvailable == true
          || action.PendingFileChanges?.All(change => change.UndoAvailable) == true,
        action.PendingFileChange?.UndoDiagnostic
          ?? action.PendingFileChanges?.FirstOrDefault(
            change => !change.UndoAvailable
          )?.UndoDiagnostic,
        action.OriginalTool,
        action.ToolResolutionSource,
        IsEditableApprovalAction(
          action
        ),
        IsEditableApprovalAction(
          action
        )
          ? GetEditableApprovalText(
            action
          )
          : null,
        resultOutput,
        action.Tool == "run_process"
          && action.RequiresExplicitApproval
          && action.TargetPath is not null
          && Path.IsPathFullyQualified(
            action.TargetPath
          )
          && action.WorkingDirectory is not null,
        code ?? type switch
        {
          "action.awaiting-approval" => HostActionCodes.ApprovalPending,
          "action.rejected" => HostActionCodes.ApprovalRejected,
          _ => null
        },
        HostActionFingerprint.ArgumentsSha256(action.Arguments),
        HostActionFingerprint.Action(action.Tool, action.Arguments),
        RelativeActionPaths(action),
        action.DownloadConflicts
      ),
      _executionSession?.CreateSummary()
    );
  }

  private IReadOnlyList<string> RelativeActionPaths(ValidatedLocalAction action)
  {
    var paths = (action.PendingFileChanges ?? [])
      .Select(change => change.RelativePath)
      .Concat(action.PendingFileChange is null ? [] : [action.PendingFileChange.RelativePath])
      .ToList();
    if (action.Tool == "download_files"
      && action.Arguments.TryGetProperty("files", out var downloadFiles)
      && downloadFiles.ValueKind == JsonValueKind.Array)
    {
      paths.AddRange(downloadFiles.EnumerateArray()
        .Select(file => file.GetProperty("path").GetString())
        .OfType<string>());
    }
    if (paths.Count == 0
      && action.TargetPath is not null
      && _executionSession is not null)
    {
      var relative = Path.GetRelativePath(_executionSession.WorkspacePath, action.TargetPath);
      if (!Path.IsPathRooted(relative)
        && relative != ".."
        && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
      {
        paths.Add(BenchmarkWorkspaceFactory.NormalizeRelative(relative));
      }
    }
    return paths
      .Distinct(BenchmarkWorkspaceFactory.PathComparer)
      .OrderBy(path => path, StringComparer.Ordinal)
      .ToArray();
  }

  private static bool IsEditableApprovalAction(
    ValidatedLocalAction action
  )
  {
    return action.Tool is
      "create_file"
      or "create_files"
      or "write_file"
      or "replace_text"
      or "apply_patch"
      or "delete_paths"
      or "create_directory"
      or "run_process"
      or "git_stage_files"
      or "git_unstage_files";
  }

  private static bool IsPathListApprovalAction(
    ValidatedLocalAction action
  )
  {
    return action.Tool is "delete_paths" or "git_stage_files" or "git_unstage_files";
  }

  private static string GetEditableApprovalText(
    ValidatedLocalAction action
  )
  {
    if (action.Tool == "run_process")
    {
      var executable = action.Arguments.GetProperty(
        "executable"
      ).GetString() ?? string.Empty;
      var arguments = action.Arguments.TryGetProperty(
        "arguments",
        out var argumentElement
      )
        ? argumentElement.EnumerateArray().Select(
          argument => argument.GetString() ?? string.Empty
        )
        : [];
      return string.Join(
        " ",
        new[]
        {
          executable
        }.Concat(
          arguments
        ).Select(
          QuoteApprovalToken
        )
      );
    }

    if (IsPathListApprovalAction(action))
    {
      return action.Arguments.TryGetProperty(
        "paths",
        out var pathElement
      )
        ? string.Join(
          "\n",
          pathElement.EnumerateArray().Select(
            path => path.GetString() ?? string.Empty
          )
        )
        : action.Preview ?? string.Empty;
    }

    return JsonSerializer.Serialize(
      action.Arguments,
      new JsonSerializerOptions
      {
        WriteIndented = true
      }
    );
  }

  private static string QuoteApprovalToken(
    string value
  )
  {
    if (
      value.Length > 0
      && !value.Any(
        character => char.IsWhiteSpace(
          character
        ) || character is '\'' or '"'
      )
    )
    {
      return value;
    }

    return $"\"{value.Replace(
      "\\",
      "\\\\",
      StringComparison.Ordinal
    ).Replace(
      "\"",
      "\\\"",
      StringComparison.Ordinal
    )}\"";
  }

  private static string FormatToolResolutionSource(
    string source
  )
  {
    return source switch
    {
      ToolNameResolver.CuratedAliasSource => "curated alias",
      ToolNameResolver.CanonicalCaseSource => "ordinal case-insensitive canonical",
      _ => "canonical"
    };
  }

  private ChatMessage ToolResultMessage(
    ValidatedLocalAction action,
    string status,
    string output,
    string? code = null,
    bool effectVerified = true,
    bool? retryUnchanged = null,
    HostActionCause? cause = null,
    string? evidenceId = null,
    string? effectState = null,
    string? outcome = null,
    bool? changed = null,
    bool? postconditionSatisfied = null,
    IReadOnlyList<HostActionNextAction>? nextActions = null,
    IReadOnlyList<HostActionFact>? additionalFacts = null
  )
  {
    var result = CreateHostActionResult(
      action.Tool,
      status,
      output,
      action,
      code,
      effectVerified,
      retryUnchanged,
      cause,
      evidenceId,
      effectState: effectState,
      outcome: outcome,
      changed: changed,
      postconditionSatisfied: postconditionSatisfied,
      nextActions: nextActions,
      additionalFacts: additionalFacts
    );

    return new ChatMessage(
      "user",
      HostActionResultAdapter.LegacyCompatibleMessage(
        action.Tool,
        status,
        result
      )
    );
  }

  private OllamaToolMessage NativeToolResultMessage(
    ExecutionProgress progress,
    string tool,
    string status,
    string output,
    bool effectVerified = true,
    ValidatedLocalAction? action = null,
    string? code = null,
    bool? retryUnchanged = null,
    HostActionCause? cause = null,
    string? evidenceId = null,
    bool includeFullPlan = false,
    string? effectState = null,
    string? outcome = null,
    bool? changed = null,
    bool? postconditionSatisfied = null,
    IReadOnlyList<HostActionNextAction>? nextActions = null,
    IReadOnlyList<HostActionFact>? additionalFacts = null
  )
  {
    var succeeded = string.Equals(
      status,
      "completed",
      StringComparison.Ordinal
    );
    var hostResult = CreateHostActionResult(
      tool,
      status,
      output,
      action,
      code,
      effectVerified,
      retryUnchanged,
      cause,
      evidenceId,
      includeFullPlan,
      effectState,
      outcome,
      changed,
      postconditionSatisfied,
      nextActions,
      additionalFacts
    );
    _executionSession?.RecordNativeToolCall(progress.ActiveBatchId, progress.ActiveToolCallId,
      status, action?.ActionId, code, progress.ActiveToolDurationMilliseconds);
    // Recovery may refine a rejection. Keep exactly one result per emitted call.
    var assistantIndex = progress.ToolMessages.FindLastIndex(message => message.Role == "assistant"
      && message.ToolCalls?.Any(call => call.Id == progress.ActiveToolCallId) == true);
    if (assistantIndex >= 0)
      for (var index = progress.ToolMessages.Count - 1; index > assistantIndex; index--)
        if (progress.ToolMessages[index].Role == "tool" && progress.ToolMessages[index].ToolCallId == progress.ActiveToolCallId)
          progress.ToolMessages.RemoveAt(index);
    return _toolingProtocol.CreateToolResultMessage(
      progress.ToolingProfile,
      new CanonicalToolResult(
        progress.ActiveToolCallId ?? $"host_{Guid.NewGuid():N}",
        tool,
        status,
        hostResult.Serialize(),
        succeeded,
        succeeded && effectVerified
      )
    );
  }

  private HostActionResult CreateHostActionResult(
    string tool,
    string status,
    string output,
    ValidatedLocalAction? action = null,
    string? code = null,
    bool effectVerified = true,
    bool? retryUnchanged = null,
    HostActionCause? cause = null,
    string? evidenceId = null,
    bool includeFullPlan = false,
    string? effectState = null,
    string? outcome = null,
    bool? changed = null,
    bool? postconditionSatisfied = null,
    IReadOnlyList<HostActionNextAction>? nextActions = null,
    IReadOnlyList<HostActionFact>? additionalFacts = null
  )
  {
    var succeeded = string.Equals(
      status,
      "completed",
      StringComparison.Ordinal
    ) || string.Equals(
      status,
      "granted",
      StringComparison.Ordinal
    );
    var effectiveOutcome = outcome ?? status switch
    {
      "rejected" when code == "target-conflict" => HostActionOutcomes.Recoverable,
      "rejected" or "policy-denied" => HostActionOutcomes.Blocked,
      "cancelled" => HostActionOutcomes.Cancelled,
      "pending" => HostActionOutcomes.Pending,
      "failed" => HostActionOutcomes.Recoverable,
      _ when succeeded => HostActionOutcomes.Succeeded,
      _ => HostActionOutcomes.Recoverable
    };
    return HostActionResultAdapter.FromLegacy(
      output,
      succeeded,
      code ?? $"{tool}_{status}",
      _executionSession,
      action,
      effectVerified,
      retryUnchanged,
      effectiveOutcome,
      cause,
      nextActions,
      includeFullPlan: includeFullPlan,
      evidenceId: evidenceId,
      effectState: effectState,
      changed: changed,
      postconditionSatisfied: postconditionSatisfied,
      additionalFacts: additionalFacts
    );
  }

  private static ChatMessage GuidanceMessage(
    string specialistModel,
    ExpertExecutionGuidance guidance
  )
  {
    return new ChatMessage(
      "user",
      $"{ExpertExecutionGuidanceService.GuidanceMarker}\n"
        + $"Specialist model: {specialistModel}\n"
        + $"Structured guidance:\n{ExpertExecutionGuidanceService.Serialize(guidance)}"
    );
  }

  private long ExecutionFileReadBudget(ExecutionProgress progress, ApplicationSettings settings,
    string model, int? providerMaximumTokens, bool structured)
  {
    var budget = GetCoordinatorInputBudget(settings, model, providerMaximumTokens,
      contextRecoveryOutputLimit: progress.ContextRecoveryOutputLimit);
    var used = structured ? _expertGuidance.MeasureRequest(progress.Messages).InputTokens
      : _actionPlanner.MeasureRequest(progress.ToolMessages, progress.ToolingProfile,
        progress.GrantedTools, progress.ToolScope.HasExecutionPlan, 1).InputTokens;
    var available = _fileReads.AvailableTokens(budget.MaximumContextTokens, budget.ReservedOutputTokens, used);
    if (!structured && available < 1024)
    {
      var definitions = LocalActionPlanner.GetToolDefinitions(progress.GrantedTools);
      var plannerOverhead = Math.Max(0, used - _fileReads.MeasureRequest(progress.ToolMessages, definitions));
      var fit = _fileReads.FitContextForRead(progress.ToolMessages, definitions,
        Math.Max(0, budget.MaximumContextTokens - plannerOverhead), budget.ReservedOutputTokens);
      if (fit.Compacted)
      {
        progress.ToolMessages.Clear();
        progress.ToolMessages.AddRange(fit.Messages);
        used = _actionPlanner.MeasureRequest(progress.ToolMessages, progress.ToolingProfile,
          progress.GrantedTools, progress.ToolScope.HasExecutionPlan, 1).InputTokens;
        available = _fileReads.AvailableTokens(budget.MaximumContextTokens, budget.ReservedOutputTokens, used);
        _executionSession?.AddWarning($"Host compacted active file-read context from {fit.BeforeTokens} to {fit.AfterTokens} estimated tokens; original activity was retained.");
      }
    }
    return available;
  }

  private CoordinatorInputBudget GetCoordinatorInputBudget(
    ApplicationSettings settings,
    string model,
    int? providerMaximumTokens,
    int? outputTokenLimitOverride = null,
    int? contextRecoveryOutputLimit = null
  )
  {
    _usageModelRevisions.TryGetValue(model, out var digest);
    var usageRole = _usageModelRoleOverride ?? CoordinationUsageRole(settings, model);
    var resolution = OllamaRuntimeProfileResolver.Resolve(
      settings,
      model,
      digest,
      usageRole,
      null,
      0,
      settings.Execution.MaxToolOutputTokens,
      outputTokenLimitOverride: outputTokenLimitOverride,
      execution: true
    );
    var contextOverride = ContextWindowOverrideFor(model);
    var effectiveLimit = contextOverride ?? _usageRuntimeContextTokens ?? new[]
    {
      resolution.MaximumContextTokens,
      ProviderModelReference.Parse(model).ProviderId == ModelProviderIds.OllamaLocal ? int.MaxValue : settings.Context.DefaultContextTokens,
      ProviderModelReference.Parse(model).ProviderId == ModelProviderIds.OllamaLocal ? int.MaxValue : settings.Context.ProviderContextTokens,
      providerMaximumTokens ?? int.MaxValue
    }.Min();
    var reserved = Math.Min(settings.Context.ReservedResponseTokens, contextRecoveryOutputLimit ?? int.MaxValue);
    return new CoordinatorInputBudget(
      Math.Max(1, effectiveLimit - reserved),
      effectiveLimit,
      reserved,
      contextOverride is not null || _usageRuntimeContextTokens is not null
        ? effectiveLimit
        : Math.Min(
          resolution.EffectiveContextTokens,
          effectiveLimit
        ),
      contextOverride ?? resolution.RequestedContextTokens
    );
  }

  private static IncidentContextFitView ContextFitView(
    CoordinatorContextFit fit,
    CoordinatorInputBudget budget
  )
  {
    return ContextFitView(fit.AfterTokens, budget);
  }

  private static IncidentContextFitView ContextFitView(
    long inputTokens,
    CoordinatorInputBudget budget
  )
  {
    return new IncidentContextFitView(
      checked((int)Math.Min(int.MaxValue, inputTokens)),
      budget.ReservedOutputTokens,
      checked((int)Math.Min(int.MaxValue, inputTokens + budget.ReservedOutputTokens)),
      budget.MaximumContextTokens,
      budget.EffectiveContextTokens
    );
  }

  private static OllamaRuntimeProfileException ContextItemTooLarge(
    string model,
    long inputTokens,
    CoordinatorInputBudget budget,
    string usageModelRole
  )
  {
    return new OllamaRuntimeProfileException(
      "context-item-too-large",
      "A required coordinator context item does not fit the configured context budget.",
      "request-context-fit",
      model,
      null,
      usageModelRole,
      checked((int)Math.Min(int.MaxValue, inputTokens + budget.ReservedOutputTokens)),
      null,
      false,
      "Required coordinator state remained larger than the maximum after deterministic compaction.",
      estimatedInputTokens: checked((int)Math.Min(int.MaxValue, inputTokens)),
      reservedOutputTokens: budget.ReservedOutputTokens,
      requiredContextTokens: checked((int)Math.Min(int.MaxValue, inputTokens + budget.ReservedOutputTokens)),
      maximumContextTokens: budget.MaximumContextTokens,
      effectiveContextTokens: budget.MaximumContextTokens
    );
  }

  private static string CoordinationUsageRole(
    ApplicationSettings settings,
    string model
  ) => UsageModelRoles.Specialist;

  private static void ReplaceMessages(
    List<OllamaToolMessage> target,
    IReadOnlyList<OllamaToolMessage> replacement
  )
  {
    target.Clear();
    target.AddRange(replacement);
  }

  private static void ReplaceChatMessages(
    List<ChatMessage> target,
    IReadOnlyList<ChatMessage> replacement
  )
  {
    target.Clear();
    target.AddRange(replacement);
  }

  private IReadOnlyList<ChatStreamEvent> RuntimeContextEvents(
    string requestId,
    Stopwatch stopwatch,
    string model,
    string? intention,
    OllamaContextResolution resolution
  )
  {
    var events = new List<ChatStreamEvent>
    {
      Event(
        requestId,
        resolution.Overridden
          ? "runtime-profile-overridden"
          : "runtime-profile-inherited",
        resolution.Overridden
          ? $"Applied the exact {resolution.Model}@{resolution.Digest} override for role {resolution.Role}."
          : $"Inherited the {resolution.Role} runtime profile for {resolution.Model}.",
        stopwatch,
        model,
        intention
      ),
      Event(
        requestId,
        "request-context-fit-evaluated",
        $"Request fit: {resolution.RequiredContextTokens} required, "
          + $"{resolution.EffectiveContextTokens} context tokens selected, "
          + $"{resolution.OutputTokenLimit} output tokens reserved.",
        stopwatch,
        model,
        intention
      )
    };

    if (resolution.Performance is { } performance)
    {
      events.Add(RuntimePerformanceEvent(requestId, stopwatch, model, intention, performance));
    }

    if (resolution.Escalated)
    {
      events.Add(
        Event(
          requestId,
          "request-context-escalated",
          $"Context escalated from {resolution.TargetContextTokens} to "
            + $"{resolution.EffectiveContextTokens} tokens for this request.",
          stopwatch,
          model,
          intention
        )
      );
    }

    return events;
  }

  private ChatStreamEvent RuntimePerformanceEvent(
    string requestId, Stopwatch stopwatch, string model, string? intention,
    ModelRuntimePerformanceSettings performance
  ) => Event(
    requestId,
    "runtime.performance-configured",
    $"Model performance: draft tokens={performance.DraftTokens?.ToString() ?? "Auto"}; "
      + $"batch size={performance.BatchSize?.ToString() ?? "Auto"}; KV cache={performance.KvCacheType ?? "inherit"}. "
      + "Explicit draft/batch values were included in the native Ollama request; Auto is omitted. KV cache applies at AR-owned server startup only. Effective runner values are not independently confirmed.",
    stopwatch, model, intention
  );

  private static OllamaToolMessage ToToolMessage(
    ChatMessage message
  )
  {
    return new OllamaToolMessage(
      message.Role,
      message.Content
    );
  }

  private bool CanCompletePlanning(
    ExecutionProgress progress,
    bool allowReadOnlyCompletion = false
  )
  {
    if (allowReadOnlyCompletion)
    {
      return true;
    }
    var plan = _executionSession?.Plan;

    if (
      _executionSession?.RequiresMutation == true
      && _executionSession.HasVerifiedMutation == false
    )
    {
      return false;
    }

    if (
      _executionSession?.HasVerifiedChangedFiles == true
      && _executionSession.HasReviewedChangedFiles == false
    )
    {
      return false;
    }

    if (_executionSession?.UnresolvedChangedFileReferences.Count > 0)
    {
      return false;
    }

    if (_executionSession?.StaticCompletionIssues.Count > 0)
    {
      return false;
    }

    if (progress.Guidance?.ActionRequired == false)
    {
      return true;
    }

    if (plan is null)
    {
      return true;
    }

    if (
      plan.Steps.Count == 0
      || plan.Steps.Any(
        step => step.Status != "completed"
      )
    )
    {
      return false;
    }

    if (!_executionSession!.CanCompletePlan())
    {
      return false;
    }

    var completedActions = _executionSession.CompletedActionCount;
    return progress.Guidance is null
      ? completedActions > 0
      : completedActions >= progress.Guidance.Actions.Count;
  }

  private bool CanCompleteAfterRejectedUnavailableTool(
    Exception failure,
    ExecutionProgress progress
  )
  {
    if (
      failure is not LocalActionException localAction
      || !string.Equals(
        localAction.Stage,
        "tool-phase-validation",
        StringComparison.Ordinal
      )
      || string.IsNullOrWhiteSpace(localAction.ProposedCanonicalTool)
      || progress.ToolScope.Allows(localAction.ProposedCanonicalTool)
    )
    {
      return false;
    }

    var session = _executionSession;
    return session is not null
      && session.RequiresMutation
      && session.HasVerifiedMutation
      && session.HasReviewedChangedFiles
      && session.UnresolvedChangedFileReferences.Count == 0
      && session.StaticCompletionIssues.Count == 0
      && !session.HasPendingMutationPlanStep;
  }

  private bool CanCompleteAfterRedundantReadOnlyProposal(
    LocalActionProposal proposal,
    ExecutionProgress progress
  )
  {
    if (
      proposal.Tool is not ("read_file" or "get_file_info")
      || !proposal.Arguments.TryGetProperty("path", out var pathElement)
      || pathElement.ValueKind != JsonValueKind.String
      || string.IsNullOrWhiteSpace(pathElement.GetString())
    )
    {
      return false;
    }

    var session = _executionSession;
    var relativePath = BenchmarkWorkspaceFactory.NormalizeRelative(
      pathElement.GetString()!
    );
    return session is not null
      && session.TryGetObservedFile(relativePath, out _)
      && session.RequiresMutation
      && session.HasVerifiedMutation
      && session.HasReviewedChangedFiles
      && session.UnresolvedChangedFileReferences.Count == 0
      && session.StaticCompletionIssues.Count == 0
      && !session.HasPendingMutationPlanStep
      && CanCompletePlanning(progress);
  }

  private bool ShouldRejectReadOnlyProposalWhileCompletionBlocked(
    LocalActionProposal proposal
  )
  {
    var session = _executionSession;
    return session is not null
      && IsReadOnlyInspectionTool(proposal.Tool)
      && session.HasVerifiedChangedFiles
      && session.HasReviewedChangedFiles
      && (
        session.UnresolvedChangedFileReferences.Count > 0
          || session.StaticCompletionIssues.Count > 0
      );
  }

  private static bool IsReadOnlyInspectionTool(string tool)
  {
    return tool is "list_files"
      or "read_file"
      or "get_file_info"
      or "search_text"
      or DiagnosticTraceCapability.ToolName
      or "git_status"
      or "git_diff"
      or "git_log"
      or "git_show_commit";
  }

  private OllamaToolMessage CreateCompletionRejectedMessage()
  {
    var pendingSteps = _executionSession?.Plan?.Steps.Where(
      step => step.Status != "completed"
    ).Select(
      step => $"{step.Id}: {step.Title}"
    ).ToArray() ?? [];
    string requirement;
    if (pendingSteps.Length > 0)
    {
      requirement = $"The visible execution plan still has pending steps: {string.Join("; ", pendingSteps)}. "
        + "Use one available tool only if it can materially advance the next required step.";
    }
    else if (
      _executionSession?.RequiresMutation == true
      && _executionSession.HasVerifiedMutation == false
    )
    {
      requirement = "The objective requires a mutation, but the Host has no verified mutation effect. Use an available mutation tool only if the requested effect can be completed safely.";
    }
    else if (
      _executionSession?.HasVerifiedChangedFiles == true
      && _executionSession.HasReviewedChangedFiles == false
    )
    {
      requirement = "The latest changed files have not all been inspected after their latest mutation: "
        + string.Join(", ", _executionSession.UnreviewedChangedFiles)
        + ". Use read_file on one listed path, verify its explicit content and cross-file references against the objective, then continue any missing work.";
    }
    else if (_executionSession?.UnresolvedChangedFileReferences.Count > 0)
    {
      requirement = "Changed HTML contains unresolved local asset references: "
        + string.Join(", ", _executionSession.UnresolvedChangedFileReferences)
        + ". Create or correct one referenced HTML, CSS, or JavaScript asset, then inspect the latest changed file before completion.";
    }
    else if (_executionSession?.StaticCompletionIssues.Count > 0)
    {
      requirement = "Host static completion review found: "
        + string.Join(" ", _executionSession.StaticCompletionIssues)
        + " Correct one reported content or cross-file behavior issue, then inspect every latest changed file before completion.";
    }
    else
    {
      requirement = "The Host still lacks a required verified effect for this objective.";
    }
    return new OllamaToolMessage(
      "user",
      $"HOST_COMPLETION_FACTS\nCompletion accepted: false\nMissing requirement: {requirement} "
        + "Change strategy. Propose one available tool only if it materially advances the objective; otherwise return a concise final response that states the safe blocker."
    );
  }

  private void AddCompletionRejectedMessage(
    ExecutionProgress progress
  )
  {
    var message = CreateCompletionRejectedMessage();
    progress.ToolMessages.Add(
      message
    );
    progress.Messages.Add(
      new ChatMessage(
        message.Role,
        message.Content ?? string.Empty
      )
    );
  }

  private static string CreatePlanningCorrection(
    string marker,
    Exception failure
  )
  {
    var stage = failure is LocalActionException localAction
      ? localAction.Stage
      : failure is OllamaProviderException provider
        ? provider.Stage
        : "local-action-planning";
    var detail = failure.InnerException?.Message ?? failure.Message;
    var unavailableToolCorrection = failure is LocalActionException
    {
      Stage: "tool-phase-validation",
      ProposedCanonicalTool: not null
    } unavailableTool
        ? $" The specific tool '{BoundedCorrectionValue(unavailableTool.ProposedCanonicalTool)}' is not offered for this turn; do not call it again. Use only a native tool definition present in the current request."
        : string.Empty;
    return $"{marker}\n"
      + $"Rejected stage: {BoundedCorrectionValue(stage)}\n"
      + $"Exact correction: {BoundedCorrectionValue(detail)}\n"
      + "The rejected output was not executed. Keep the user objective, but change the proposal. "
      + unavailableToolCorrection
      + "Return one available native tool call in the provider's native format with complete arguments only when another action is necessary, "
      + "or return a concise final response without a tool call when the verified work is complete or no safe action remains. "
      + "Correct tool spelling, required fields, value types, and argument structure; do not emit the call as plain text or repeat the rejected output.";
  }

  private static string BoundedCorrectionValue(
    string value
  )
  {
    const int maximumLength = 1_000;
    var sanitized = new string(
      value.Select(
        character => char.IsControl(
          character
        )
          ? ' '
          : character
      ).ToArray()
    ).Trim();
    return sanitized.Length <= maximumLength
      ? sanitized
      : sanitized[..maximumLength] + "...";
  }

  private RecoveryCheckpoint CreateRecoveryCheckpoint(
    ExecutionContextRole executionRole,
    string requestId,
    Stopwatch stopwatch,
    string model,
    string intention,
    string reason,
    CancellationToken cancellationToken
  )
  {
    var executionSession = _executionSession
      ?? throw new InvalidOperationException(
        "A recovery checkpoint requires an active execution session."
      );
    var autonomous = executionSession.ApprovalPolicy == "autonomous";
    if (executionRole is ExecutionContextRole.Worker or ExecutionContextRole.Supervisor || autonomous)
    {
      var failure = new ChatStageException(
        autonomous ? "autonomous-recovery" : SupervisionExecutionEngine.RoleRecoveryRequired,
        autonomous ? "The autonomous worker reached a bounded recovery boundary and returned control to the supervisor." : reason,
        reason,
        model,
        intention,
        409,
        true
      );
      return new RecoveryCheckpoint(
        Event(
          requestId,
          autonomous ? "action.autonomous-recovery-escalated" : "action.supervised-recovery-escalated",
          $"The Host returned a recoverable action error to Supervision: {reason}",
          stopwatch,
          model,
          intention
        ),
        Task.FromException<string>(failure),
        reason
      );
    }
    var checkpointId = Guid.NewGuid().ToString(
      "N"
    );
    var options = new List<RecoveryOptionView>
    {
      new(
        "retry",
        "Try again",
        "Return the error and pending plan to the active agent with a new attempt limit."
      )
    };

    options.Add(
      new RecoveryOptionView(
        "specialist",
        "Request a new strategy",
        $"Ask model {model} for a revised strategy before resuming."
      )
    );

    options.Add(
      new RecoveryOptionView(
        "stop",
        "Stop and keep changes",
        "Stop new actions, preserve the current files, and produce a partial summary."
      )
    );
    var allowedOptions = options.Select(
      option => option.Id
    ).ToHashSet(
      StringComparer.Ordinal
    );
    var decisionTask = _recoveryDecisions.WaitAsync(
      checkpointId,
      executionSession.BrowserSessionId,
      executionSession.Id,
      allowedOptions,
      cancellationToken
    );
    var streamEvent = Event(
      requestId,
      "action.recovery-decision-required",
      "Automatic recovery reached its bounded limit. Choose how the agent should continue.",
      stopwatch,
      model,
      intention
    ) with
    {
      RecoveryDecision = new RecoveryDecisionEvent(
        checkpointId,
        executionSession.Id,
        reason,
        options
      )
    };

    return new RecoveryCheckpoint(
      streamEvent,
      decisionTask,
      reason
    );
  }

  private ChatMessage CreateRecoveryDecisionMessage(
    string option,
    RecoveryCheckpoint checkpoint,
    ExecutionProgress progress
  )
  {
    var pendingSteps = _executionSession?.Plan?.Steps.Where(
      step => step.Status != "completed"
    ).Select(
      step => $"{step.Id}: {step.Title} [{step.Status}]"
    ).ToArray() ?? [];
    var pendingPlan = pendingSteps.Length == 0
      ? "No accepted visible plan is currently available."
      : string.Join(
        "; ",
        pendingSteps
      );
    var previousGuidance = progress.Guidance is null
      ? "No previous specialist strategy is available."
      : TruncateRecoveryContext(
        ExpertExecutionGuidanceService.Serialize(
          progress.Guidance
        )
      );
    var marker = option == "specialist"
      ? "RECOVERY_STRATEGY_REVISION"
      : "RECOVERY_DECISION";

    return new ChatMessage(
      "user",
      $"{marker}\n"
        + $"Option: {option}\n"
        + $"Exact failure to correct:\n{TruncateRecoveryContext(checkpoint.Reason)}\n"
        + $"Pending visible plan:\n{pendingPlan}\n"
        + $"Previous specialist strategy:\n{previousGuidance}\n"
        + "Do not repeat the failed proposal. Address the exact failure before continuing. "
        + "When creating or revising an execution plan, every step must contain non-empty string id and title fields. "
        + (
          option == "specialist"
            ? "Return a materially revised structured strategy, not the previous strategy again."
            : "Propose a materially corrected next action."
        )
    );
  }

  private static bool IsGuidanceMessage(
    ChatMessage message
  )
  {
    return message.Content.StartsWith(
      ExpertExecutionGuidanceService.GuidanceMarker,
      StringComparison.Ordinal
    );
  }

  private static string TruncateRecoveryContext(
    string value
  )
  {
    const int maximumLength = 12_000;
    return value.Length <= maximumLength
      ? value
      : $"{value[..maximumLength]}\n[recovery context truncated]";
  }

  private async Task<RecoveryResolution> ResolveRecoveryDecisionAsync(
    RecoveryCheckpoint checkpoint,
    Uri baseUri,
    string requestId,
    Stopwatch stopwatch,
    string model,
    string intention,
    ExecutionProgress progress,
    CancellationToken cancellationToken
  )
  {
    var option = await checkpoint.DecisionTask;
    var events = new List<ChatStreamEvent>();

    if (option == "stop")
    {
      const string message =
        "Execution stopped by the user at the recovery checkpoint. Existing changes were preserved.";
      _executionSession?.AddWarning(
        message
      );
      progress.Messages.Add(
        new ChatMessage(
          "user",
          "RECOVERY_DECISION\nOption: stop\n"
            + "Stop proposing local actions. Preserve existing changes and report the partial result."
        )
      );
      events.Add(
        Event(
          requestId,
          "action.recovery-stopped",
          message,
          stopwatch,
          model,
          intention
        )
      );
      return new RecoveryResolution(
        false,
        events
      );
    }

    progress.RecoveryAttemptCount = 0;
    progress.PlanningFailure = null;
    var decisionMessage = CreateRecoveryDecisionMessage(
      option,
      checkpoint,
      progress
    );
    progress.Messages.Add(
      decisionMessage
    );
    progress.ToolMessages.Add(
      ToToolMessage(
        decisionMessage
      )
    );

    if (option == "specialist")
    {
      var recoveryAdvisorModel = model;
      events.Add(
        Event(
          requestId,
          "agent.execution-recovery-started",
          $"The user requested a revised strategy from model {recoveryAdvisorModel}.",
          stopwatch,
          recoveryAdvisorModel,
          intention
        )
      );
      var previousGuidance = progress.Guidance is null
        ? null
        : ExpertExecutionGuidanceService.Serialize(
          progress.Guidance
        );
      var revisionMessages = progress.Messages.Where(
        message => !message.Content.StartsWith(
          ExpertExecutionGuidanceService.GuidanceMarker,
          StringComparison.Ordinal
        )
      ).ToList();
      var guidance = await TryPrepareGuidanceAsync(
        baseUri,
        recoveryAdvisorModel,
        revisionMessages,
        cancellationToken
      );
      var rejectedUnchangedCandidate = false;

      if (
        guidance.Guidance is not null
        && previousGuidance is not null
        && string.Equals(
          ExpertExecutionGuidanceService.Serialize(
            guidance.Guidance
          ),
          previousGuidance,
          StringComparison.Ordinal
        )
      )
      {
        rejectedUnchangedCandidate = true;
        revisionMessages.Add(
          new ChatMessage(
            "user",
            "RECOVERY_STRATEGY_REVISION_REJECTED\n"
              + "The proposed strategy was identical to the previous strategy and was not accepted. "
              + "Return a materially revised brief that directly addresses the reported failure. "
              + "Change the action titles, sequence, tool choice, or arguments as needed; do not repeat the same JSON."
          )
        );
        guidance = await TryPrepareGuidanceAsync(
          baseUri,
          recoveryAdvisorModel,
          revisionMessages,
          cancellationToken
        );
      }

      if (guidance.Guidance is not null)
      {
        var revisedGuidance = ExpertExecutionGuidanceService.Serialize(
          guidance.Guidance
        );

        if (
          previousGuidance is not null
          && string.Equals(
            revisedGuidance,
            previousGuidance,
            StringComparison.Ordinal
          )
        )
        {
          events.Add(
            Event(
              requestId,
              "agent.execution-recovery-guidance-unchanged",
              $"Model {recoveryAdvisorModel} repeated the previous strategy after two bounded revision attempts. "
                + "The duplicate strategy was not accepted; the active coordinator will retry using the explicit failure context.",
              stopwatch,
              recoveryAdvisorModel,
              intention
            )
          );
        }
        else
        {
          progress.Messages.RemoveAll(
            IsGuidanceMessage
          );
          progress.ToolMessages.RemoveAll(
            message => message.Content?.StartsWith(
              ExpertExecutionGuidanceService.GuidanceMarker,
              StringComparison.Ordinal
            ) == true
          );
          var guidanceMessage = GuidanceMessage(
            recoveryAdvisorModel,
            guidance.Guidance
          );
          progress.Messages.Add(
            guidanceMessage
          );
          progress.ToolMessages.Add(
            ToToolMessage(
              guidanceMessage
            )
          );
          progress.Guidance = guidance.Guidance;
          events.Add(
            Event(
              requestId,
              "agent.execution-recovery-guidance-prepared",
              rejectedUnchangedCandidate
                ? $"A materially revised strategy was received from model {recoveryAdvisorModel} after rejecting an unchanged first response."
                : $"A materially revised strategy was received from model {recoveryAdvisorModel}.",
              stopwatch,
              recoveryAdvisorModel,
              intention
            )
          );
        }
      }
      else
      {
        _logger.LogWarning(
          guidance.Failure,
          "User-requested recovery guidance was unavailable for model {Model}; the coordinator will retry directly.",
          recoveryAdvisorModel
        );
        events.Add(
          Event(
            requestId,
            "agent.execution-recovery-guidance-unavailable",
            $"The requested specialist strategy was unavailable: {guidance.Failure!.Message} "
              + "The active coordinator will retry with the recorded failure context.",
            stopwatch,
            recoveryAdvisorModel,
            intention
          )
        );
      }
    }

    events.Add(
      Event(
        requestId,
        "action.recovery-resumed",
        option == "specialist"
          ? "Execution resumed with a fresh bounded recovery budget and explicit failure context."
          : "Execution resumed with a fresh bounded recovery budget and strengthened failure context.",
        stopwatch,
        model,
        intention
      )
    );
    return new RecoveryResolution(
      true,
      events
    );
  }

  private static ChatStageException? RecordRecoveryAttempt(
    ExecutionProgress progress,
    ExecutionSettings settings,
    string detail,
    string model,
    string intention
  )
  {
    progress.RecoveryAttemptCount++;

    if (
      progress.RecoveryAttemptCount
      < settings.MaxRecoveryAttemptsPerTurn
    )
    {
      return null;
    }

    return new ChatStageException(
      "local-action-recovery-limit",
      $"The request reached the limit of {settings.MaxRecoveryAttemptsPerTurn} recovery attempts.",
      detail,
      model,
      intention,
      400,
      true
    );
  }

  private static Task DelayBeforeRecoveryRetryAsync(
    int recoveryAttemptCount,
    CancellationToken cancellationToken
  )
  {
    var exponent = Math.Clamp(
      recoveryAttemptCount - 1,
      0,
      3
    );
    var delayMilliseconds = Math.Min(
      1_200,
      150 * (1 << exponent)
    );
    return Task.Delay(
      delayMilliseconds,
      cancellationToken
    );
  }

  private static string FormatActivityOutput(
    ValidatedLocalAction action,
    string output
  )
  {
    if (action.Tool == "read_file")
    {
      return $"Read file: {Path.GetFileName(action.TargetPath)}.";
    }

    if (action.Tool == "get_file_info")
    {
      return $"Inspected: {Path.GetFileName(action.TargetPath)}.";
    }

    if (action.Tool == "search_text")
    {
      return $"Search completed in '{action.Summary["search_text: ".Length..]}'";
    }

    if (action.Tool == "list_files")
    {
      var files = output.Split(
        [
          '\r',
          '\n'
        ],
        StringSplitOptions.RemoveEmptyEntries
      );
      const int maximumVisibleFiles = 50;
      var visibleFiles = files.Take(
        maximumVisibleFiles
      );
      var suffix = files.Length > maximumVisibleFiles
        ? $"\n… and {files.Length - maximumVisibleFiles} more."
        : string.Empty;

      return $"{action.Summary}\n{string.Join("\n", visibleFiles)}{suffix}";
    }

    const int limit = 8_000;
    var safeOutput = output.Length <= limit
      ? output
      : $"{output[..limit]}\n[activity output truncated]";

    return $"{action.Summary}\n{safeOutput}";
  }

  private static string FormatExecutionFailure(
    LocalActionException exception
  )
  {
    if (exception.InnerException is GitDeliveryException gitFailure)
    {
      var code = $" Code: {gitFailure.Code}.";
      return string.IsNullOrWhiteSpace(gitFailure.Diagnostic)
        ? $"{gitFailure.Message}{code}"
        : $"{gitFailure.Message}{code} Details: {gitFailure.Diagnostic}";
    }
    var technical = exception.InnerException?.Message;

    return string.IsNullOrWhiteSpace(
      technical
    ) || string.Equals(
      technical,
      exception.Message,
      StringComparison.Ordinal
    )
      ? exception.Message
      : $"{exception.Message} Details: {technical}";
  }

  private static HostActionCause CreateSanitizedCause(Exception exception)
  {
    var code = exception switch
    {
      LocalActionException local => local.Stage,
      HarnessException harness => harness.Code,
      _ => exception.GetType().Name
    };
    var source = exception.Message;
    var sanitized = new string(
      source.Where(
        character => !char.IsControl(character) || character is '\r' or '\n' or '\t'
      ).Take(1_000).ToArray()
    );
    return new HostActionCause(
      HostActionResultAdapter.StableCode(code),
      sanitized
    );
  }

  private static bool IsRetryableWithoutStateChange(
    LocalActionException exception
  )
  {
    return exception.Stage is "provider-failure"
      or "web-search-failed"
      or "harness-transport";
  }

  private static ChatStageException CreatePlanningNoProgressFailure(
    string model,
    string? intention,
    string message
  )
  {
    return new ChatStageException(
      "planning-no-progress",
      message,
      "The repeated proposal was not executed and the generic recovery budget was not consumed. Supervision must provide a materially different bounded recovery brief or stop.",
      model,
      intention,
      409,
      true
    );
  }

  private static JsonElement CreateRepeatArguments(
    LocalActionProposal proposal
  )
  {
    if (string.IsNullOrWhiteSpace(proposal.PlanStepId))
    {
      return proposal.Arguments.Clone();
    }
    var value = JsonNode.Parse(
      proposal.Arguments.GetRawText()
    )?.AsObject() ?? new JsonObject();
    value["stepId"] = proposal.PlanStepId;
    return JsonSerializer.SerializeToElement(value);
  }

  private ProviderCallContext UsageContext(
    string model,
    string modelRole,
    string requestPurpose
  )
  {
    _usageModelRevisions.TryGetValue(
      model,
      out var revision
    );

    return new ProviderCallContext(
      _usageWorkspaceId,
      _usageConversationId,
      _usageTurnId,
      _executionSession?.Id,
      _usageModelRoleOverride ?? modelRole,
      requestPurpose,
      revision,
      RuntimeContextTokens: _usageRuntimeContextTokens,
      TraceId: _trace.TraceId,
      ProviderAttemptId: Guid.NewGuid().ToString("N"),
      IncidentEventId: Guid.NewGuid().ToString("N"),
      IncidentSequence: _trace.NextSequence(),
      Gpu: _usageGpu,
      InferenceObserver: requestPurpose == "target-response" ? _chatInferenceObserver : null,
      ProgressObserver: _inferenceProgressObserver,
      MinimumKeepAliveSeconds: requestPurpose == "target-response" ? _minimumKeepAliveSeconds : null
    )
    {
      RequestProviderRetry = _requestProviderRetry,
      ContextWindowOverrideTokens = ContextWindowOverrideFor(model)
    };
  }

  private int? ContextWindowOverrideFor(string model) =>
    _contextWindowOverride is { } window && window.Model == model ? window.Tokens : null;

  private ChatStreamEvent InferenceProfileEvent(
    string requestId,
    Stopwatch stopwatch,
    string model,
    string intention,
    ProviderGenerationProfile profile,
    IReadOnlyList<string>? supportedParameters,
    IReadOnlyList<string>? supportedThinkingModes = null
  )
  {
    var configured = ProviderGenerationProfiles.ConfiguredParameters(profile);
    var unsupported = supportedParameters is null
      ? new List<string>()
      : configured.Except(supportedParameters, StringComparer.Ordinal).ToList();
    if (profile.Thinking != InferenceThinkingModes.Auto
      && supportedParameters?.Contains("thinking", StringComparer.Ordinal) == true
      && supportedThinkingModes is not null
      && !supportedThinkingModes.Contains(profile.Thinking, StringComparer.Ordinal))
    {
      unsupported.Add("thinking");
    }
    var message = supportedParameters is null
      ? $"Inference profile {profile.Id}: adapter parameter support is unverified."
      : $"Inference profile {profile.Id}: adapter-supported controls: "
        + string.Join(", ", configured.Except(unsupported))
        + (unsupported.Count > 0
          ? $"; unavailable controls: {string.Join(", ", unsupported)}."
          : ".");
    var seedSupported = supportedParameters?.Contains("seed", StringComparer.Ordinal) == true;
    return Event(requestId, "inference.profile-selected", message,
      stopwatch, model, intention) with
    {
      Inference = new InferenceRunMetadataView(
        profile.Id,
        profile.Temperature,
        profile.Thinking,
        seedSupported ? profile.Seed : null,
        seedSupported && profile.Seed.HasValue ? "requested" : "unavailable",
        profile.TopP,
        profile.TopK,
        profile.MinP,
        profile.RepeatPenalty,
        profile.RepeatLastN,
        unsupported
      )
    };
  }

  private ChatStreamEvent Event(
    string requestId,
    string type,
    string? message,
    Stopwatch stopwatch,
    string? model = null,
    string? intention = null
  )
  {
    return new ChatStreamEvent(
      requestId,
      type,
      DateTimeOffset.UtcNow,
      message,
      null,
      model,
      intention,
      stopwatch.ElapsedMilliseconds,
      null,
      null,
      null,
      _executionSession?.CreateSummary()
    );
  }

  private async Task<LocalActionException?> ApplyInstructionsForProposalAsync(
    LocalActionProposal proposal,
    CancellationToken cancellationToken
  )
  {
    if (
      proposal.Tool == "create_files"
      && proposal.Arguments.TryGetProperty("files", out var files)
      && files.ValueKind == JsonValueKind.Array
    )
    {
      try
      {
        foreach (var file in files.EnumerateArray())
        {
          if (
            file.ValueKind != JsonValueKind.Object
            || !file.TryGetProperty("path", out var path)
            || path.ValueKind != JsonValueKind.String
          )
          {
            continue;
          }
          var relativePath = (await _workspace.ResolveCreationPathAsync(
            path.GetString(),
            cancellationToken
          )).RelativePath;
          _executionSession?.ApplyInstructions(
            await _repositoryInstructions.ResolveAsync(relativePath, cancellationToken)
          );
        }
        return null;
      }
      catch (LocalActionException exception)
      {
        return exception;
      }
      catch (Exception exception) when (
        exception is IOException or UnauthorizedAccessException
      )
      {
        return new LocalActionException(
          "repository-instructions",
          $"Repository instructions could not be resolved for the proposed batch: {exception.Message}",
          exception
        );
      }
    }

    if (
      !proposal.Arguments.TryGetProperty(
        "path",
        out var pathElement
      )
      || pathElement.ValueKind != System.Text.Json.JsonValueKind.String
    )
    {
      return null;
    }

    try
    {
      var instructionPath = pathElement.GetString();

      if (proposal.Tool is "create_file" or "create_directory")
      {
        instructionPath = (await _workspace.ResolveCreationPathAsync(
          instructionPath,
          cancellationToken
        )).RelativePath;
      }

      var instructions = await _repositoryInstructions.ResolveAsync(
        instructionPath,
        cancellationToken
      );
      _executionSession?.ApplyInstructions(
        instructions
      );
      return null;
    }
    catch (LocalActionException exception)
    {
      return exception;
    }
    catch (Exception exception) when (
      exception is IOException
      or UnauthorizedAccessException
    )
    {
      return new LocalActionException(
        "repository-instructions",
        $"Repository instructions could not be resolved for the proposed path: {exception.Message}",
        exception
      );
    }
  }

  private LocalActionException? TryApplyExecutionPlan(
    LocalActionProposal proposal,
    ProjectAwarenessSettings projectAwareness,
    out ExecutionPlanView? plan
  )
  {
    try
    {
      var current = _executionSession?.Plan;

      if (proposal.Tool == "create_execution_plan")
      {
        if (current is not null)
        {
          throw new LocalActionException(
            "execution-plan",
            "Use revise_execution_plan because this session already has a plan."
          );
        }

        plan = _executionPlans.ValidateCreate(
          proposal.Arguments,
          projectAwareness.MaxPlanSteps
        );
        _executionSession?.CreatePlan(
          plan
        );
        return null;
      }

      if (current is null)
      {
        throw new LocalActionException(
          "execution-plan",
          "Create an execution plan before revising it."
        );
      }

      if (current.RevisionCount >= projectAwareness.MaxPlanRevisions)
      {
        throw new LocalActionException(
          "execution-plan",
          $"The execution plan revision limit of {projectAwareness.MaxPlanRevisions} was reached."
        );
      }

      plan = _executionPlans.ValidateRevision(
        proposal.Arguments,
        current,
        projectAwareness.MaxPlanSteps
      );
      _executionSession?.RevisePlan(
        plan
      );
      return null;
    }
    catch (LocalActionException failure)
    {
      plan = null;
      return failure;
    }
  }

  private static string CreateProjectContext(
    ProjectProfile project,
    RepositoryInstructionSet instructions,
    ExecutionTurnToolScope toolScope
  )
  {
    var markers = project.DetectedFiles.Count == 0
      ? "none"
      : string.Join(
        ", ",
        project.DetectedFiles
      );
    var dirty = project.Repository.DirtyPaths.Count == 0
      ? "none"
      : string.Join(
        ", ",
        project.Repository.DirtyPaths
      );
    return "APPLICATION_OWNED_PROJECT_CONTEXT\n"
      + $"Workspace display name: {project.DisplayName ?? "workspace"}\n"
      + $"Project types: {string.Join(", ", project.ProjectTypes.DefaultIfEmpty("none"))}\n"
      + $"Detected markers: {markers}\n"
      + $"Validation profile: {(toolScope.ValidationProfileAvailable ? "configured" : "none")}\n"
      + $"Git branch: {project.Repository.Branch ?? "unavailable"}\n"
      + $"Pre-existing dirty paths: {dirty}\n"
      + "The trusted workspace is already the existing project root. Do not create a wrapper project directory unless the user explicitly requested a subdirectory.\n"
      + (
        project.ProjectTypes.Contains("vanilla-web", StringComparer.OrdinalIgnoreCase)
          ? "This is a vanilla web project. Work with its HTML, CSS, and browser JavaScript directly; do not invent Node, npm, a build system, or a development server.\n"
          : string.Empty
      )
      + $"Host-owned turn constraints:\n{ExecutionTurnToolPolicy.Describe(toolScope)}\n"
      + "Pre-existing dirty files must not be claimed as changes made solely by this turn.\n"
      + "Existing files must be inspected before modification and may conflict if their hash changes.\n"
      + (
        string.IsNullOrWhiteSpace(
          instructions.Content
        )
          ? "No repository AGENTS.md instructions were loaded."
          : instructions.Content
      );
  }

  private static string CreateAuthoritativeStatus(
    string completionStatus
  )
  {
    var text = completionStatus switch
    {
      "implemented-and-validated" => "Implemented and validated.",
      "implemented" => "Requested file changes were verified by the Host.",
      "browser-result-verified" => "The expected page result was independently verified by the Host.",
      "browser-page-observed" => "Browser page state was observed; no result verification was recorded.",
      "blocked-browser-verification-failed" => "The expected page result could not be verified.",
      "implemented-and-validated-with-warnings" => "Implemented and validated with warnings.",
      "implemented-validation-failed" => "Implemented; validation failed.",
      "implemented-validation-cancelled" => "Implemented; validation was cancelled.",
      "implemented-validation-not-configured" => "Implemented; no validation profile is configured.",
      "implemented-validation-not-run" => "Implemented; validation was not run.",
      "verified-mutation-no-file-artifacts" => "A non-file workspace mutation was completed and verified.",
      "partial-context-exhausted" => "Execution stopped after bounded context compaction; completed work remains available for review.",
      "validation-passed-no-files-changed" => "Validation passed; no files were changed.",
      "blocked-validation-not-configured" => "Workspace validation was explicitly requested, but no validation profile is configured.",
      "blocked-validation-not-run" => "Validation was requested, but it did not run.",
      "blocked-mutation-not-performed" => "The objective required a mutation, but no verified mutation occurred.",
      _ => "Inspected only; no files were changed."
    };
    return $"**Authoritative execution status:** {text}";
  }

  private static string CreateHostExecutionResponse(
    ExecutionSessionReview review
  )
  {
    var builder = new StringBuilder();
    builder.AppendLine(CreateAuthoritativeStatus(review.Summary.CompletionStatus));
    builder.AppendLine();

    var browserOnly = review.Summary.CompletionStatus is "browser-result-verified" or "browser-page-observed" or "blocked-browser-verification-failed";
    if (!browserOnly && review.Files.Count == 0)
    {
      builder.AppendLine("No files were changed.");
    }
    else if (!browserOnly)
    {
      builder.AppendLine("Files verified by the Host:");
      foreach (var file in review.Files)
      {
        builder.AppendLine($"- {file.Operation}: `{file.RelativePath}`");
      }
    }

    builder.AppendLine();
    if (!browserOnly && (review.Validation is not null || review.ValidationProfile is not null || ExecutionTurnToolPolicy.RequestsWorkspaceValidation(review.Objective)))
      builder.AppendLine($"Validation: {review.Validation?.State ?? "not-run"}.");

    if (review.Warnings.Count > 0)
    {
      builder.AppendLine();
      builder.AppendLine("Warnings:");
      var downloadNotices = review.Warnings.Where(warning =>
        warning.StartsWith("Download kept existing:", StringComparison.Ordinal));
      var otherWarnings = review.Warnings.Where(warning =>
        !warning.StartsWith("Download kept existing:", StringComparison.Ordinal)).Take(10);
      foreach (var warning in downloadNotices.Concat(otherWarnings))
      {
        var lines = warning.Split('\n');
        builder.Append("- ").AppendLine(lines[0].TrimEnd('\r'));
        if (lines.Length == 1) continue;

        // Keep diagnostic text literal and inside the warning's list item.
        builder.AppendLine();
        foreach (var line in lines.Skip(1))
          builder.Append("      ").AppendLine(line.TrimEnd('\r'));
      }
    }

    return builder.ToString().TrimEnd();
  }

  private static string CreateVisibleExecutionResponse(
    string? specialistCompletion,
    string hostResponse
  )
  {
    return string.IsNullOrWhiteSpace(specialistCompletion)
      ? hostResponse
      : string.Concat(
        specialistCompletion.Trim(),
        "\n\n---\n",
        hostResponse
      );
  }

  private static bool TryAcceptResponseDelta(
    GenerationProgress progress,
    string delta,
    out string safeDelta,
    out string? rejectedMarker
  )
  {
    safeDelta = string.Empty;
    rejectedMarker = null;

    if (progress.PrefixResolved)
    {
      safeDelta = delta;
      return true;
    }

    progress.PrefixBuffer.Append(delta);
    var candidate = progress.PrefixBuffer.ToString();
    rejectedMarker = ReservedAssistantMarkers.FirstOrDefault(
      marker => candidate.StartsWith(marker, StringComparison.Ordinal)
    );

    if (rejectedMarker is not null)
    {
      progress.PrefixBuffer.Clear();
      return false;
    }

    if (ReservedAssistantMarkers.Any(
      marker => marker.StartsWith(candidate, StringComparison.Ordinal)
    ))
    {
      return false;
    }

    progress.PrefixResolved = true;
    safeDelta = candidate;
    progress.PrefixBuffer.Clear();
    return true;
  }

  private static readonly string[] ReservedAssistantMarkers =
  [
    "LOCAL_ACTION_RESULT",
    "STRUCTURED_ACTION_CORRECTION",
    "EXECUTION_COMPLETION_REJECTED",
    "HOST_COMPLETION_FACTS",
    "RECOVERY_",
    "RESIDENT_",
    "AUTHORITATIVE_EXECUTION_SESSION_FACTS"
  ];

  private sealed class GenerationProgress
  {
    public NativeSteeringTurn? Steering { get; init; }
    public GenerationProgress(ContextUsageView? contextUsage)
    {
      ContextUsage = contextUsage;
    }

    public ContextUsageView? ContextUsage { get; set; }

    public OllamaContextResolution? ContextResolution { get; set; }

    public StringBuilder Answer { get; } = new();

    public StringBuilder ResponseSegment { get; } = new();

    public bool ResponseSegmentActive { get; set; }

    public StringBuilder PrefixBuffer { get; } = new();

    public bool PrefixResolved { get; set; }

    public bool ReceivedFirstChunk { get; set; }

    public Exception? Failure { get; set; }

    public IReadOnlyList<ProviderCitation>? Citations { get; set; }

    public ProviderTokenUsage? Usage { get; set; }

    public bool RuntimeContextReported { get; set; }

  }

  private void ThrowIfAutomaticSupervisionRequired(
    ChatRequest request,
    ExecutionSession session,
    ExecutionPlanView plan,
    int maximumDirectPlanSteps
  )
  {
    _logger.LogInformation(
      "Automatic supervision evaluated accepted plan for execution session {ExecutionSessionId}: strategy {Strategy}, steps {StepCount}, direct limit {DirectLimit}.",
      session.Id,
      request.ExecutionStrategy,
      plan.Steps.Count,
      maximumDirectPlanSteps
    );
    if (
      !string.Equals(
        request.ExecutionStrategy,
        SupervisionExecutionStrategies.Auto,
        StringComparison.Ordinal
      )
      || plan.Steps.Count <= maximumDirectPlanSteps
    )
    {
      return;
    }

    var afterVerifiedMutation = session.HasVerifiedMutation;
    session.AddWarning(
      $"Automatic supervision takeover requested because the accepted plan contains {plan.Steps.Count} steps; the configured direct limit is {maximumDirectPlanSteps}."
    );
    session.Complete("handed-off-to-supervision");
    throw new SupervisionTakeoverRequiredException(
      session.Id,
      plan,
      maximumDirectPlanSteps,
      afterVerifiedMutation
    );
  }

  private sealed record SupervisedPreflightCache(
    ApplicationSettings Settings,
    Uri BaseUri,
    IReadOnlyList<InstalledModel> Models,
    string Model,
    ProviderModelCapabilities Capabilities,
    CapabilityException? CapabilityWarning,
    TrustedWorkspaceStatus Workspace,
    ProjectProfile Project,
    RepositoryInstructionSet RootInstructions,
    ValidationProfileSettings? ValidationProfile,
    HarnessDefinition HarnessDefinition,
    IAgentHarness Harness,
    string? WorkspaceId
  );

  private SupervisedPreflightCache? GetRunPreflight()
  {
    return _supervisedPreflights.Values.FirstOrDefault();
  }

  private SupervisedPreflightCache? GetRoutePreflight(
    ExecutionSpecialistTurnInvocation invocation,
    ChatRequest request
  )
  {
    if (_supervisedPreflights.TryGetValue(invocation.Role, out var rolePreflight))
    {
      return rolePreflight;
    }

    var matchingPreflight = _supervisedPreflights.Values.FirstOrDefault(item =>
      string.Equals(item.Model, request.Model, StringComparison.OrdinalIgnoreCase)
      && string.Equals(
        item.HarnessDefinition.Id,
        request.Harness,
        StringComparison.OrdinalIgnoreCase
      )
    );
    if (matchingPreflight is not null)
    {
      _supervisedPreflights[invocation.Role] = matchingPreflight;
    }

    return matchingPreflight;
  }

  private sealed class ExecutionProgress
  {
    public ExecutionProgress(
      List<ChatMessage> messages,
      SpecialistToolingProfile toolingProfile,
      ExpertExecutionGuidance? guidance = null,
      ExecutionTurnToolScope? toolScope = null,
      List<OllamaToolMessage>? toolMessages = null,
      int visibleMessages = 0,
      int omittedMessages = 0,
      bool manualCompactionRequested = false,
      ProviderChatOptions? providerOptions = null,
      string? requestedEffort = null
    )
    {
      Messages = messages;
      ToolingProfile = toolingProfile;
      Guidance = guidance;
      ToolScope = toolScope ?? ExecutionTurnToolPolicy.Resolve(
        messages.Select(message => (message.Role, (string?)message.Content))
      );
      GrantedTools = ToolScope.AvailableTools.Where(MinimalRecoveryTools.Contains)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
      ToolMessages = toolMessages ?? messages.Select(
        ToToolMessage
      ).ToList();
      ProviderOptions = providerOptions ?? ProviderChatOptions.Empty;
      RequestedEffort = requestedEffort;
      if (ProviderOptions.Images.Count > 0)
      {
        var lastUserIndex = ToolMessages.FindLastIndex(
          message => string.Equals(message.Role, "user", StringComparison.Ordinal)
        );
        if (lastUserIndex >= 0)
        {
          ToolMessages[lastUserIndex] = ToolMessages[lastUserIndex] with
          {
            Images = ProviderOptions.Images
          };
        }
      }
      VisibleMessages = visibleMessages;
      OmittedMessages = omittedMessages;
      ManualCompactionPending = manualCompactionRequested;
    }

    public List<ChatMessage> Messages { get; }

    public List<OllamaToolMessage> ToolMessages { get; }

    public ProviderChatOptions ProviderOptions { get; }

    public string? RequestedEffort { get; }

    public SpecialistToolingProfile ToolingProfile { get; }

    public string? ActiveToolCallId { get; set; }

    public Queue<LocalActionPlanningResult> PendingToolCalls { get; } = new();
    public string? ActiveBatchId { get; set; }
    public int ActiveBatchPosition { get; set; }
    public long? ActiveToolDurationMilliseconds { get; set; }

    public ExpertExecutionGuidance? Guidance { get; set; }

    public ExecutionTurnToolScope ToolScope { get; private set; }

    public HashSet<string> GrantedTools { get; }

    public void RefreshPlanManagementTools(bool hasExecutionPlan)
    {
      var planManagementWasGranted = GrantedTools.Contains("create_execution_plan")
        || GrantedTools.Contains("revise_execution_plan")
        || GrantedTools.Contains("get_execution_plan");
      ToolScope = ToolScope.WithPlanState(hasExecutionPlan);
      GrantedTools.Remove("create_execution_plan");
      GrantedTools.Remove("revise_execution_plan");
      GrantedTools.Remove("get_execution_plan");
      if (!planManagementWasGranted)
      {
        return;
      }

      GrantedTools.Add(
        hasExecutionPlan
          ? "revise_execution_plan"
          : "create_execution_plan"
      );
      if (hasExecutionPlan)
      {
        GrantedTools.Add("get_execution_plan");
      }
    }

    public int ToolsetRequestCount { get; set; }

    public int VisibleMessages { get; }

    public int OmittedMessages { get; }

    public bool ManualCompactionPending { get; set; }

    public long? LastUnproductiveCompactionTokens { get; set; }

    public int ContextInferenceSequence { get; set; }

    public ContextUsageView? LatestContextUsage { get; set; }

    public IReadOnlyList<ProviderCitation>? Citations { get; set; }

    public bool ToolingValidated { get; set; }

    public ChatStageException? Failure { get; set; }

    public Exception? PlanningFailure { get; set; }

    public int RecoveryAttemptCount { get; set; }

    public bool RuntimeContextReported { get; set; }

    public bool ContextFailureCompactionAttempted { get; set; }

    public int? ContextRecoveryOutputLimit { get; set; }

    public string? ContextExhaustionMessage { get; set; }

    public string? SpecialistCompletion { get; set; }

    public bool ActionIntroductionPublished { get; set; }

  }

  private sealed record PlanningAttempt(
    LocalActionPlanningResult? Result,
    Exception? Failure
  );

  private sealed record ToolsetGrantAttempt(
    IReadOnlyList<ToolNameResolution> Resolutions,
    LocalActionException? Failure
  );

  private sealed record CoordinatorInputBudget(
    int MaximumInputTokens,
    int MaximumContextTokens,
    int ReservedOutputTokens,
    int EffectiveContextTokens,
    int? RequestedContextTokens
  );

  private sealed record ValidationAttempt(
    ValidatedLocalAction? Action,
    LocalActionException? Failure
  );

  private sealed record WebSearchAttempt(
    string? Query,
    WebSearchContext? Context,
    Exception? Failure
  );

  private sealed record ChatReadGenerationAttempt(
    OllamaToolResponse? Response,
    Exception? Failure
  );

  private sealed record ChatReadStreamDelta(
    string Value,
    bool Reasoning
  );

  private sealed record ChatReadProposalAttempt(
    LocalActionProposal? Proposal,
    LocalActionException? Failure
  );

  private sealed record RecoveryCheckpoint(
    ChatStreamEvent Event,
    Task<string> DecisionTask,
    string Reason
  );

  private sealed record RecoveryResolution(
    bool ContinueExecution,
    IReadOnlyList<ChatStreamEvent> Events
  );

  private sealed record ExecutionAttempt(
    LocalActionResult? Result,
    LocalActionException? Failure,
    long DurationMilliseconds
  );

  private sealed record GuidanceAttempt(
    ExpertExecutionGuidance? Guidance,
    Exception? Failure
  );

}
