using System.Text.Json.Serialization;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.GitDelivery;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Runtime;

namespace AgenticRouter.Api.Contracts;

public sealed record InstalledModel(
  string Name,
  long? SizeBytes,
  DateTimeOffset? ModifiedAt,
  string? Digest = null,
  string Provider = ModelProviderIds.OllamaLocal,
  string? DisplayName = null,
  ProviderModelCapabilities? Capabilities = null,
  bool Selectable = true,
  ProviderModelPricing? Pricing = null,
  IReadOnlyList<string>? AdapterGenerationParameters = null
);

public sealed record ProviderError(
  string Stage,
  string Message,
  string? TechnicalMessage,
  string TraceId,
  string Provider,
  string? Model,
  string? Intention,
  int? HttpStatus,
  bool Recoverable,
  IReadOnlyDictionary<string, string?>? Details = null,
  string? Code = null,
  bool DiagnosticsPersisted = false,
  IncidentContextFitView? ContextFit = null
);

public sealed record IncidentContextFitView(
  int? EstimatedInputTokens,
  int? ReservedOutputTokens,
  int? RequiredContextTokens,
  int? MaximumContextTokens,
  int? EffectiveContextTokens
);

public sealed record ModelsResponse(
  string Provider,
  bool Available,
  IReadOnlyList<InstalledModel> Models,
  ProviderError? Error
);

public sealed record GraphicsDevice(
  string Id,
  string Name,
  string? Manufacturer,
  long? MemoryBytes,
  bool Available,
  bool IsAuto,
  int? OllamaIndex = null,
  string? Backend = null,
  int? BackendIndex = null,
  bool AffinitySelectable = false
);

public sealed record DevicesResponse(
  IReadOnlyList<GraphicsDevice> Devices,
  string? Diagnostic
);

public sealed record ChatMessage(
  string Role,
  string Content,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  DateTimeOffset? CreatedAt = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  TraceDiagnosticReference? Diagnostic = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  bool Hidden = false,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  IReadOnlyList<ChatMessageContentBlock>? ContentBlocks = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? RenderedHtml = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  IReadOnlyList<ChatStreamEvent>? Timeline = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? TurnId = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? InteractionMode = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  IReadOnlyList<AgenticRouter.Api.Sessions.HistoryAttachment>? Attachments = null
);

public sealed record ChatMessageContentBlock(
  string Kind,
  string Content,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? Id = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? RenderedHtml = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? AuthorRole = null
);

public sealed record TraceDiagnosticReference(
  string TraceId,
  string TerminalState,
  bool? Persisted = null
);

public sealed record SlowRequestStatusView(
  string Level,
  DateTimeOffset StartedAt,
  DateTimeOffset LastActivityAt,
  long RunningMilliseconds,
  long IdleMilliseconds,
  string Harness,
  string Model,
  string? Tool = null
);

public sealed record ChatImageAttachment(
  string Id,
  string FileName,
  string MimeType,
  string Base64Data,
  long DeclaredBytes
);

public sealed record ChatRequest(
  string Message,
  string Model,
  IReadOnlyList<ChatMessage>? History,
  string WorkspaceId,
  string InteractionMode = "chat",
  string Harness = "native",
  string ApprovalPolicy = "auto",
  string? BrowserSessionId = null,
  string? ConversationSessionId = null,
  bool WebSearchEnabled = false,
  IReadOnlyList<ChatImageAttachment>? Images = null,
  bool CompactContext = false,
  bool AutoModelHarness = false,
  string ExecutionStrategy = "auto",
  string SupervisionResumePolicy = "manual",
  string? DiagnosticTraceId = null,
  bool HideUserMessage = false,
  int? ReplaceFromMessageIndex = null,
  string? SupervisionRunId = null,
  bool PreserveExactUserMessage = false,
  string? ChatRunId = null,
  string? Thinking = null,
  string? HistoryWindowId = null,
  int? HistoryMessageIndex = null,
  string? Specialist = null,
  AgenticRouter.Api.Chat.ToolWindowContext? ToolWindow = null,
  BackgroundBrowserReference? BackgroundBrowser = null,
  int? Seed = null,
  int? ContextWindowOverrideTokens = null
)
{
  [JsonIgnore]
  public int? MinimumKeepAliveSeconds { get; init; }
}

public sealed record BackgroundBrowserReference(string Id, string OwnerId, int Revision);

public sealed record HarnessSteerInput(
  string SessionId,
  string Message,
  string MessageId
);

public sealed record ModelCapabilityView(
  string Model,
  string Provider,
  string ProviderDisplayName,
  string Role,
  ProviderModelCapabilities Capabilities,
  bool WebAvailable,
  string? WebUnavailableReason,
  string? WebSource
);

public sealed record CloudImageApprovalRequest(
  string BrowserSessionId,
  string Provider
);

public sealed record CloudImageApprovalView(
  string BrowserSessionId,
  string Provider,
  bool Approved
);

public sealed record CloudImageApprovalResetRequest(
  string BrowserSessionId
);

public sealed record WorkspaceProfileView(
  string Id,
  string Name,
  string Path,
  bool Active,
  bool HistoryEnabled,
  DateTimeOffset CreatedAt,
  DateTimeOffset LastOpenedAt,
  ProjectProfile? ProjectProfile,
  string? DefaultModel,
  ValidationProfileSettings? ValidationProfile,
  bool Available,
  string? Diagnostic,
  string? PreferredModelProfileId = null,
  IReadOnlyList<WorkspaceProcessPermissionView>? ProcessPermissions = null,
  ProjectKnowledgeSettings? Knowledge = null
);

public sealed record ProjectKnowledgeSettings
{
  public bool Enabled { get; init; }

  public string? ProviderId { get; init; }

  public IReadOnlyList<string> LibraryIds { get; init; } = [];
}

public sealed record WorkspaceProcessPermissionView(
  string Id,
  string Executable,
  string ArgumentsDigest,
  int ArgumentCount,
  string WorkingDirectory,
  DateTimeOffset CreatedAt
);

public sealed record WorkspaceProfilesResponse(
  int SchemaVersion,
  IReadOnlyList<WorkspaceProfileView> Profiles,
  string? ActiveWorkspaceId
);

public sealed record CreateWorkspaceProfileRequest(
  string Name,
  string Path
);

public sealed record RenameWorkspaceProfileRequest(
  string Name
);

public sealed record SetWorkspaceHistoryRequest(
  bool Enabled
);

public sealed record SetWorkspaceKnowledgeRequest(
  bool Enabled,
  string? ProviderId,
  IReadOnlyList<string>? LibraryIds
);

public sealed record WorkspaceHistoryUsage(
  string WorkspaceId,
  bool Enabled,
  int SessionCount,
  long StorageBytes,
  DateTimeOffset? OldestSessionAt,
  DateTimeOffset? NewestSessionAt
);

public sealed record ConversationSessionSummary(
  string Id,
  string WorkspaceId,
  string Title,
  DateTimeOffset CreatedAt,
  DateTimeOffset UpdatedAt,
  bool Archived,
  string LastInteractionMode,
  bool Interrupted,
  long StorageBytes,
  bool Pinned = false,
  DateTimeOffset? PinnedAt = null,
  bool HasSummary = false,
  string? PreferredModelProfileId = null,
  string? SelectedModel = null,
  string SelectedHarness = "native",
  string LastApprovalPolicy = "auto",
  string LastExecutionStrategy = "auto"
);

public sealed record ConversationHistoryPage(
  int StartIndex,
  IReadOnlyList<ChatMessage> Messages
);

public sealed record SessionSummaryContent(
  string Objective,
  IReadOnlyList<string> Decisions,
  IReadOnlyList<string> FilesChanged,
  IReadOnlyList<string> CommandsAndValidation,
  IReadOnlyList<string> UnresolvedIssues,
  string NextSuggestedStep
);

public sealed record SessionSummaryRecord(
  SessionSummaryContent Content,
  string Model,
  string Provider,
  long EstimatedInputTokens,
  DateTimeOffset CreatedAt,
  DateTimeOffset UpdatedAt,
  bool Generated
);

public sealed record ConversationContextWindow(string Model, int? Tokens);

public sealed record ConversationSessionRecord(
  int SchemaVersion,
  string Id,
  string WorkspaceId,
  string Title,
  DateTimeOffset CreatedAt,
  DateTimeOffset UpdatedAt,
  bool Archived,
  string State,
  string LastInteractionMode,
  string? SelectedModel,
  IReadOnlyList<ChatMessage> Messages,
  IReadOnlyList<ExecutionSessionReview> ExecutionReviews,
  bool Interrupted,
  bool ContextTruncated,
  bool ArtifactsTruncated,
  long StorageBytes,
  IReadOnlyList<ExecutionSessionPersistenceSnapshot>? ExecutionRollbacks = null,
  bool Pinned = false,
  DateTimeOffset? PinnedAt = null,
  SessionSummaryRecord? SessionSummary = null,
  string? PreferredModelProfileId = null,
  string LastApprovalPolicy = "auto",
  string SelectedHarness = "native",
  string LastExecutionStrategy = "auto",
  string? TranscriptId = null,
  IReadOnlyList<ChatMessage>? ContextMessages = null,
  int PresentationOffset = 0,
  ContextUsageView? LastContextUsage = null,
  AgenticRouter.Api.Chat.LiveChatRunView? ActiveChatRun = null,
  int ContextProjectionTargetBytes = 0,
  [property: JsonIgnore]
  long LastHistoryWriteBytes = 0,
  string? Specialist = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  ConversationContextWindow? ComposerContextWindow = null
);

public sealed record RenameConversationSessionRequest(
  string Title
);

public sealed record ResumeConversationSessionRequest(
  string BrowserSessionId
);

public sealed record CreateConversationSessionRequest(
  string BrowserSessionId
);

public sealed record SaveConversationSessionRequest(
  string SessionId,
  IReadOnlyList<ChatMessage> Messages,
  string InteractionMode,
  string? SelectedModel,
  string State,
  string ApprovalPolicy = "auto",
  string Harness = "native",
  string ExecutionStrategy = "auto",
  int PreservedMessageCount = 0,
  string? Specialist = null
);

public sealed record ConversationPersistenceView(
  string SessionId,
  bool HistoryEnabled,
  bool Persisted,
  string Status,
  DateTimeOffset? UpdatedAt
);

public sealed record ConversationSessionListResponse(
  IReadOnlyList<ConversationSessionSummary> Recent,
  IReadOnlyList<ConversationSessionSummary> Pinned,
  IReadOnlyList<ConversationSessionSummary> Archived,
  WorkspaceHistoryUsage Usage,
  string CreationVersion
);

public sealed record ConversationSearchRequest(
  string? Query,
  bool AllWorkspaces = false,
  string? Provider = null,
  string? Model = null,
  string? FileChanged = null,
  string? ValidationResult = null,
  DateTimeOffset? From = null,
  DateTimeOffset? To = null,
  bool? Archived = null,
  bool? Pinned = null,
  int Limit = 50
);

public sealed record SearchHighlightRange(
  int Start,
  int Length
);

public sealed record ConversationSearchResult(
  string Id,
  string WorkspaceId,
  string WorkspaceName,
  string Title,
  DateTimeOffset UpdatedAt,
  bool Archived,
  bool Pinned,
  bool HasSummary,
  string? Provider,
  string? Model,
  string MatchField,
  string Snippet,
  IReadOnlyList<SearchHighlightRange> Highlights
);

public sealed record ConversationSearchResponse(
  IReadOnlyList<ConversationSearchResult> Results,
  bool Truncated,
  int ScannedSessions,
  string WorkspaceScope
);

public sealed record SetConversationPinnedRequest(
  bool Pinned
);

public sealed record DuplicateConversationResponse(
  ConversationSessionRecord Session,
  string SourceSessionId
);

public sealed record SessionSummaryEstimate(
  string SessionId,
  string Model,
  string Provider,
  string ProviderDisplayName,
  long EstimatedInputTokens,
  int IncludedMessages,
  int OmittedMessages,
  bool PermissionRequired
);

public sealed record GenerateSessionSummaryRequest(
  string Model,
  bool Confirmed,
  bool ProviderPermissionGranted
);

public sealed record UpdateSessionSummaryRequest(
  SessionSummaryContent Content
);

public sealed record ContextUsageView(
  int VisibleMessages,
  int IncludedMessages,
  int OmittedMessages,
  long SystemInstructionTokens,
  long CurrentUserMessageTokens,
  long InputTokens,
  string Accuracy,
  int? ProviderMaximumTokens,
  int ConfiguredProviderLimit,
  int ApplicationLimit,
  int ReservedResponseTokens,
  bool Trimmed,
  int WarningThreshold,
  long ConversationTokens = 0,
  long ProjectContextTokens = 0,
  long ToolDiscoveryTokens = 0,
  long GrantedToolSchemaTokens = 0,
  long HostStateTokens = 0,
  long StructuralOverheadTokens = 0,
  long RequiredContextTokens = 0,
  int EffectiveLimitTokens = 0,
  string Estimator = "conservative-char-v1",
  int InferenceSequence = 0,
  bool Compacted = false,
  bool CompactionEligible = false,
  long? BeforeCompactionTokens = null,
  long? AfterCompactionTokens = null,
  int OmittedBlocks = 0,
  long ActiveContextTokens = 0,
  long OutputTokens = 0,
  long? TotalDurationNanoseconds = null,
  long? LoadDurationNanoseconds = null,
  long? PromptEvalDurationNanoseconds = null,
  long? EvalDurationNanoseconds = null,
  int? RequestedContextTokens = null,
  int? ModelMaximumContextTokens = null,
  long? PrefillTokens = null,
  long? DraftTokens = null,
  long? AcceptedDraftTokens = null
);

public sealed record TrustedWorkspaceRequest(
  string Path
);

public sealed record TrustedWorkspaceStatus(
  bool Configured,
  bool Valid,
  string? Path,
  string Status,
  string? Diagnostic
);

public sealed record FolderPickerResult(
  bool Selected,
  bool Cancelled,
  string? Path,
  string? Error
);

public sealed record FolderOpenResult(
  bool Opened,
  string? Error
);

public sealed record ProjectRepositoryProfile(
  bool IsGitRepository,
  string? RootRelativePath,
  string? Branch,
  bool HasUncommittedChanges,
  IReadOnlyList<string> DirtyPaths,
  GitRepositoryStatusView? Status = null
);

public sealed record ValidationProfileReference(
  string Name,
  string Source
);

public sealed record ProjectProfile(
  string? WorkspacePath,
  string? DisplayName,
  ProjectRepositoryProfile Repository,
  IReadOnlyList<string> ProjectTypes,
  IReadOnlyList<string> DetectedFiles,
  IReadOnlyList<string> InstructionFiles,
  ValidationProfileReference? ValidationProfile,
  ValidationProfileSettings? DetectedValidationProfile,
  string Status,
  string? Diagnostic,
  bool Truncated
);

public sealed record RepositoryInstructionSet(
  IReadOnlyList<string> AppliedFiles,
  string Content,
  bool Truncated,
  string? Diagnostic
);

public sealed record ExecutionPlanStep(
  string Id,
  string Title,
  string Status,
  IReadOnlyList<string>? Dependencies = null
);

public sealed record ExecutionPlanView(
  string Objective,
  IReadOnlyList<ExecutionPlanStep> Steps,
  string? CurrentStepId,
  int CompletedStepCount,
  int RevisionCount
);

public sealed record WorkspaceBaselineView(
  string? Branch,
  IReadOnlyList<string> PreExistingDirtyPaths,
  DateTimeOffset CapturedAt,
  bool GitAvailable,
  string? Diagnostic
);

public sealed record ObservedFileView(
  string RelativePath,
  string Hash,
  long SizeBytes,
  DateTimeOffset LastWriteTimeUtc,
  bool PreExistingChange
);

public sealed record FileConflictView(
  string RelativePath,
  string ExpectedHash,
  string CurrentHash,
  string Stage,
  bool Retryable,
  string? TraceId
);

public sealed record ValidationStepResultView(
  string Id,
  string Label,
  string Executable,
  IReadOnlyList<string> Arguments,
  string WorkingDirectory,
  bool Required,
  DateTimeOffset StartedAt,
  DateTimeOffset EndedAt,
  int? ExitCode,
  long DurationMilliseconds,
  bool TimedOut,
  bool Cancelled,
  bool StandardOutputTruncated,
  bool StandardErrorTruncated,
  string Status,
  string StandardOutput,
  string StandardError
);

public sealed record ValidationRunView(
  string State,
  string? ProfileName,
  DateTimeOffset StartedAt,
  DateTimeOffset EndedAt,
  IReadOnlyList<ValidationStepResultView> Steps,
  IReadOnlyList<ValidationRunView> PriorAttempts
);

public sealed record ValidationProfileState(
  ValidationProfileSettings? Active,
  ValidationProfileSettings? Detected
);

public sealed record RunValidationRequest(
  string BrowserSessionId,
  bool Confirmed
);

public sealed record ApprovalDecisionRequest(
  bool Approved,
  string BrowserSessionId,
  string ExecutionSessionId,
  string? EditedText = null,
  bool RememberForWorkspace = false
);

public sealed record ApprovalDecisionResponse(
  string ActionId,
  bool Accepted,
  bool Approved,
  string? Diagnostic = null,
  string? Summary = null,
  string? Preview = null,
  bool RememberedForWorkspace = false
);

public sealed record ApprovalRevisionRequest(
  string EditedText,
  string BrowserSessionId,
  string ExecutionSessionId
);

public sealed record ApprovalRevisionResponse(
  string ActionId,
  bool Accepted,
  string? Summary,
  string? Preview,
  string? Diagnostic = null
);

public sealed record RecoveryDecisionRequest(
  string Option,
  string BrowserSessionId,
  string ExecutionSessionId
);

public sealed record RecoveryDecisionResponse(
  string CheckpointId,
  bool Accepted,
  string Option,
  string? Diagnostic = null
);

public sealed record RecoveryOptionView(
  string Id,
  string Label,
  string Description
);

public sealed record RecoveryDecisionEvent(
  string CheckpointId,
  string ExecutionSessionId,
  string Reason,
  IReadOnlyList<RecoveryOptionView> Options
);

public sealed record UserInputOptionView(
  string Label,
  string? Description = null
);

public sealed record UserInputQuestionView(
  string Id,
  string Header,
  string Question,
  IReadOnlyList<UserInputOptionView> Options,
  bool AllowsCustomAnswer = true
);

public sealed record UserInputAnswerView(
  string QuestionId,
  string Answer
);

public sealed record UserInputRequestView(
  string Id,
  string ExecutionSessionId,
  string Harness,
  IReadOnlyList<UserInputQuestionView> Questions,
  int CurrentQuestionIndex,
  IReadOnlyList<UserInputAnswerView> Answers,
  bool Resumable = true
);

public sealed record UserInputDraftRequest(
  string BrowserSessionId,
  string ExecutionSessionId,
  int CurrentQuestionIndex,
  IReadOnlyList<UserInputAnswerView> Answers
);

public sealed record UserInputDecisionRequest(
  string BrowserSessionId,
  string ExecutionSessionId,
  IReadOnlyList<UserInputAnswerView> Answers,
  bool Cancelled = false
);

public sealed record UserInputDecisionResponse(
  string UserInputId,
  bool Accepted,
  bool Cancelled,
  string? Diagnostic = null
);

public sealed record LocalActionEvent(
  string ActionId,
  string Tool,
  string Summary,
  string? Preview,
  string State,
  bool RequiresApproval,
  string? ExecutionSessionId = null,
  bool Undoable = false,
  string? UndoWarning = null,
  string? OriginalTool = null,
  string ToolResolutionSource = ToolNameResolver.CanonicalSource,
  bool Editable = false,
  string? EditableText = null,
  string? ResultOutput = null,
  bool CanRememberApproval = false,
  string? Code = null,
  string? ArgumentsSha256 = null,
  string? ActionFingerprint = null,
  IReadOnlyList<string>? RelativePaths = null,
  IReadOnlyList<DownloadConflict>? DownloadConflicts = null
);

public sealed record ToolNameResolutionEvidence(
  string OriginalTool,
  string CanonicalTool,
  string Source,
  string ValidationOutcome,
  DateTimeOffset Timestamp
);

public sealed record ToolNameRegistryView(
  string Comparison,
  bool CollisionFree,
  IReadOnlyList<string> CanonicalTools,
  IReadOnlyList<ToolAliasRegistration> Aliases,
  IReadOnlyList<CanonicalToolRegistration>? Registrations = null
);

public sealed record ExecutionSessionSummary(
  string Id,
  string BrowserSessionId,
  string State,
  string CoordinatorModel,
  string ExecutionPath,
  int PlanningFailureCount,
  int ConsecutiveToolFailureCount,
  int HandoffCount,
  int ActionCount,
  int ChangedFileCount,
  long ElapsedMilliseconds,
  bool ReviewAvailable,
  bool UndoAvailable,
  string? UndoDiagnostic,
  ExecutionPlanView? Plan = null,
  string CompletionStatus = "not-evaluated",
  GitDeliveryStateView? Delivery = null,
  string? SelectedModel = null,
  string? ResidentModel = null,
  string? ConformanceIdentity = null,
  string? HandoffReason = null,
  ExecutionRoutingEvidence? RoutingEvidence = null,
  ExecutionTimingView? Timing = null,
  IReadOnlyList<string>? CompletionSummary = null,
  ExecutionInferenceMetrics? InferenceMetrics = null
);

public sealed record ExecutionInferenceMetrics(
  long? OutputTokens,
  double? GenerationMilliseconds,
  DateTimeOffset? FirstInferenceDispatchedAt,
  double? TimeToFirstTokenMilliseconds,
  string? GenerationTimingSource = null,
  double? DispatchToFirstTokenMilliseconds = null,
  double? ModelLoadMilliseconds = null,
  string? FirstTokenTimingSource = null,
  double? PrefillMilliseconds = null,
  string? TelemetryError = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  PartialExecutionInferenceMetrics? Partial = null
)
{
  public double? TokensPerSecond => OutputTokens is > 0 && GenerationMilliseconds is > 0
    ? OutputTokens.Value * 1000d / GenerationMilliseconds.Value
    : null;

  public static ExecutionInferenceMetrics? Combine(
    ExecutionInferenceMetrics? previous,
    ExecutionInferenceMetrics? next
  )
  {
    if (previous is null) return next;
    if (next is null) return previous;
    var first = previous.FirstInferenceDispatchedAt is null
      || previous.FirstInferenceDispatchedAt <= next.FirstInferenceDispatchedAt
      || next.FirstInferenceDispatchedAt is null ? previous : next;
    var outputTokens = previous.OutputTokens + next.OutputTokens;
    var generationMilliseconds = previous.GenerationMilliseconds + next.GenerationMilliseconds;
    return new ExecutionInferenceMetrics(
      outputTokens,
      generationMilliseconds,
      first.FirstInferenceDispatchedAt,
      first.TimeToFirstTokenMilliseconds,
      CombineTimingSources(previous.GenerationTimingSource, next.GenerationTimingSource),
      first.DispatchToFirstTokenMilliseconds,
      first.ModelLoadMilliseconds,
      first.FirstTokenTimingSource,
      previous.PrefillMilliseconds + next.PrefillMilliseconds,
      previous.TelemetryError ?? next.TelemetryError,
      outputTokens is null || generationMilliseconds is null ? CombinePartial(previous, next) : null
    );
  }

  private static PartialExecutionInferenceMetrics? CombinePartial(ExecutionInferenceMetrics previous, ExecutionInferenceMetrics next)
  {
    var first = previous.GetMeasuredMetrics();
    var second = next.GetMeasuredMetrics();
    if (first is null || second is null) return first ?? second;
    return new(
      first.OutputTokens + second.OutputTokens,
      first.TimedOutputTokens + second.TimedOutputTokens,
      (first.GenerationMilliseconds + second.GenerationMilliseconds) ?? first.GenerationMilliseconds ?? second.GenerationMilliseconds,
      first.GenerationMilliseconds is null ? second.GenerationTimingSource
        : second.GenerationMilliseconds is null ? first.GenerationTimingSource
        : CombineTimingSources(first.GenerationTimingSource, second.GenerationTimingSource)
    );
  }

  private PartialExecutionInferenceMetrics? GetMeasuredMetrics()
  {
    if (Partial is not null || OutputTokens is not >= 0) return Partial;
    return GenerationMilliseconds is >= 0
      ? new(OutputTokens.Value, OutputTokens.Value, GenerationMilliseconds.Value, GenerationTimingSource)
      : new(OutputTokens.Value, 0, null, null);
  }

  private static string? CombineTimingSources(string? first, string? second) => first == second ? first
    : first is "request-estimate" or "mixed-estimate" || second is "request-estimate" or "mixed-estimate"
      ? "mixed-estimate" : "mixed";
}

public sealed record PartialExecutionInferenceMetrics(
  long OutputTokens,
  long TimedOutputTokens,
  double? GenerationMilliseconds,
  string? GenerationTimingSource
)
{
  public double? TokensPerSecond => TimedOutputTokens > 0 && GenerationMilliseconds is > 0
    ? TimedOutputTokens * 1000d / GenerationMilliseconds.Value : null;
}

public sealed record ExecutionTimingView(
  DateTimeOffset StartedAt,
  DateTimeOffset? CompletedAt,
  DateTimeOffset? LastHarnessActivityAt,
  long HarnessActiveMilliseconds,
  long ApprovalWaitMilliseconds,
  long ProcessMilliseconds,
  long HostOrchestrationMilliseconds
);

public sealed record ExecutionRoutingEvidence(
  string RouterVersion,
  string TaskCategory,
  string RecommendationId,
  string RecommendationVersion,
  string ScoringProfileId,
  int ScoringProfileVersion,
  string SelectedModel,
  string SelectedHarness,
  string Confidence,
  string Reason,
  bool Fallback,
  string? FallbackReason,
  IReadOnlyList<string> SupportingRunIds,
  string? SelectionBasis = null
);

public sealed record ExecutionFileReview(
  string RelativePath,
  string Operation,
  bool ExistedBefore,
  string OriginalHash,
  string FinalHash,
  long FinalSizeBytes,
  bool Verified,
  bool UndoAvailable,
  string? UndoDiagnostic,
  string? UnifiedDiff,
  bool PreExistingChange = false,
  string? CurrentGitStatus = null
);

public sealed record ExecutionProcessReview(
  string Executable,
  IReadOnlyList<string> Arguments,
  string WorkingDirectory,
  int? ExitCode,
  long DurationMilliseconds,
  bool TimedOut,
  bool Cancelled,
  bool StandardOutputTruncated,
  bool StandardErrorTruncated,
  string StandardOutput,
  string StandardError
);

public sealed record BrowserVerificationView(string State, int? Revision, IReadOnlyList<string> Checks);

public sealed record ExecutionSessionReview(
  ExecutionSessionSummary Summary,
  string Objective,
  string WorkspacePath,
  IReadOnlyList<ExecutionFileReview> Files,
  IReadOnlyList<ExecutionProcessReview> Processes,
  IReadOnlyList<string> Warnings,
  ProjectProfile? Project = null,
  IReadOnlyList<string>? AppliedInstructionFiles = null,
  WorkspaceBaselineView? Baseline = null,
  IReadOnlyList<FileConflictView>? Conflicts = null,
  ValidationProfileSettings? ValidationProfile = null,
  ValidationRunView? Validation = null,
  GitDeliveryStateView? Delivery = null,
  IReadOnlyList<ToolNameResolutionEvidence>? ToolNameResolutions = null,
  IReadOnlyList<ExecutionActionRecord>? Actions = null,
  bool Historical = false,
  IReadOnlyList<NativeToolBatchSnapshot>? NativeToolBatches = null,
  BrowserVerificationView? BrowserVerification = null
);

public sealed record UndoExecutionRequest(
  bool Confirmed,
  string BrowserSessionId
);

public sealed record UndoExecutionResponse(
  bool Succeeded,
  string ExecutionSessionId,
  string Message,
  IReadOnlyList<string> RestoredFiles,
  IReadOnlyList<string> Warnings
);

public sealed record RouterDecision(
  string Intention,
  double? Confidence,
  string? Reason
);

public sealed record ModelDiagnostic(
  string Configuration,
  string ConfiguredValue,
  string? ResolvedModel,
  string Status
);

public sealed record ModelDiagnosticsResponse(
  IReadOnlyList<ModelDiagnostic> Models,
  string ContextDiagnostic
);

public sealed record ModelTestRequest(
  string Model,
  ApplicationSettings? Settings = null,
  string Profile = "general-chat"
);

public sealed record ModelTestProgress(
  string Stage,
  long ElapsedMilliseconds,
  long ReceivedCharacters = 0
);

public sealed record ModelConformanceBenchmarkRequest(
  string Model,
  bool RestoreResidentModel = true,
  bool ExternalProviderPermissionGranted = false,
  string Profile = "native-strict"
);

public sealed record PortableYamlSettingsRequest(
  string Yaml
);

public sealed record ModelTestResult(
  string Model,
  bool Connected,
  long? TimeToFirstChunkMilliseconds,
  long TotalDurationMilliseconds,
  string CompletionStatus,
  string? TraceId,
  string? Error,
  ExecutionInferenceMetrics? InferenceMetrics = null,
  OllamaContextResolution? Runtime = null,
  string? Profile = null,
  string? Thinking = null,
  long? InputTokens = null,
  double? LoadMilliseconds = null,
  double? PrefillMilliseconds = null,
  int OutputTokenBudget = 8192,
  string? SettingsField = null
);

public sealed record ModelConformanceBenchmarkResult(
  bool Passed,
  string Model,
  string Digest,
  string OllamaVersion,
  long DurationMilliseconds,
  string? Failure,
  string Profile = "native-strict",
  string Status = "unknown",
  string Provider = "ollama-local",
  string AdapterVersion = "",
  string BenchmarkVersion = "",
  string Identity = ""
);

public sealed record SupervisionWorkItemProgressView(
  string Id,
  string Objective,
  string Status,
  int AttemptCount,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? LastDiscrepancy = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? PlanOutline = null
);

public sealed record SupervisionProgressView(
  string RunId,
  string Objective,
  string ExecutionStrategy,
  string State,
  string Phase,
  string? Role,
  string? WorkItemId,
  int CompletedItems,
  int TotalItems,
  long EventSequence,
  bool TurnInFlight,
  IReadOnlyList<SupervisionWorkItemProgressView> WorkItems,
  string? Model = null,
  string? Harness = null,
  string? ApprovalPolicy = null,
  string? ContextId = null,
  string? WorkerModel = null,
  string? WorkerGpu = null,
  string? WorkerRuntime = null,
  string? SupervisorModel = null,
  string? SupervisorGpu = null,
  string? SupervisorRuntime = null,
  IReadOnlyList<string>? CompletionSummary = null,
  ExecutionInferenceMetrics? InferenceMetrics = null,
  string? SupervisorHarness = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  ExecutionInferenceMetrics? WorkerInferenceMetrics = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  ExecutionInferenceMetrics? SupervisorInferenceMetrics = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? WaitCode = null
);

public sealed record ExecutionCompletionReport(string Status, string Model, string Text);

public sealed record ChatStreamEvent(
  string RequestId,
  string Type,
  DateTimeOffset Timestamp,
  string? Message,
  string? Delta,
  string? SelectedModel,
  string? Intention,
  long? ElapsedMilliseconds,
  string? RenderedHtml,
  ProviderError? Error,
  LocalActionEvent? LocalAction = null,
  ExecutionSessionSummary? ExecutionSession = null,
  string? ConversationSessionId = null,
  RecoveryDecisionEvent? RecoveryDecision = null,
  IReadOnlyList<ProviderCitation>? Citations = null,
  ContextUsageView? ContextUsage = null,
  IncidentContextFitView? IncidentContextFit = null,
  string? ReasoningDelta = null,
  string? ContentBlockId = null,
  string? ResponseSegmentHtml = null,
  string? ResponseTail = null,
  string? ResponseTailHtml = null,
  TraceDiagnosticReference? Diagnostic = null,
  SlowRequestStatusView? SlowRequest = null,
  SupervisionProgressView? SupervisionProgress = null,
  string? SpecialistCompletion = null,
  UserInputRequestView? UserInput = null,
  string? ChatRunId = null,
  long? ChatRunSequence = null,
  InferenceRunMetadataView? Inference = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  ExecutionCompletionReport? CompletionReport = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  ChatTurnSummary? ChatSummary = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? CompletionCheckId = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  InferenceProgressView? InferenceProgress = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  AgenticRouter.Api.Sessions.HostFileProgress? HostFileProgress = null,
  NativeToolExecutionTelemetry? ToolExecution = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  AgenticRouter.Api.Chat.ToolWindowOutput? ToolWindow = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? AuthorRole = null
);

public sealed record NativeToolExecutionTelemetry(
  string? BatchId, string? CallId, int Position, string Status,
  int Active, int Peak, int Limit, long? DurationMilliseconds = null,
  string? Reason = null
);

public sealed record InferenceProgressView(
  string Stage,
  double? Percent,
  string Source,
  string? UnavailableReason = null
);

public sealed record ChatTurnSummary(
  string State,
  string? Model,
  int ReadCount,
  int SearchCount,
  int ToolFailureCount,
  long ElapsedMilliseconds,
  ExecutionInferenceMetrics? InferenceMetrics,
  int BrowserActionCount = 0
);

public sealed record InferenceRunMetadataView(
  string ProfileId,
  double Temperature,
  string Thinking,
  int? Seed,
  string SeedStatus,
  double? TopP,
  int? TopK,
  double? MinP,
  double? RepeatPenalty,
  int? RepeatLastN,
  IReadOnlyList<string> UnavailableControls
);

public sealed record ValidationErrorsResponse(
  string Message,
  IReadOnlyDictionary<string, string[]> Errors
);
