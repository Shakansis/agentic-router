using AgenticRouter.Api.Chat;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Supervision;
using AgenticRouter.Api.WorkspaceProfiles;

namespace AgenticRouter.Api.Sessions;

public interface IPersistentSessionService
{
  string CreationVersion { get; }
  Task<ConversationSessionRecord> RewindAsync(string sessionId, string turnId, int index,
    SessionSummaryRecord? priorSummary, CancellationToken cancellationToken);
  Task SaveCompletionReportAsync(string workspaceId, string sessionId, string checkId,
    ExecutionCompletionReport report, CancellationToken cancellationToken);

  Task RecoverInterruptedAsync(
    CancellationToken cancellationToken
  );

  Task<ConversationSessionListResponse> ListAsync(
    CancellationToken cancellationToken
  );

  Task<ConversationPersistenceView> CreateAsync(
    string browserSessionId,
    CancellationToken cancellationToken
  );

  Task<ConversationPersistenceView> SaveAsync(
    SaveConversationSessionRequest request,
    CancellationToken cancellationToken
  );

  Task EnsureSessionIdAvailableAsync(string activeWorkspaceId, string sessionId, CancellationToken cancellationToken);

  Task<ConversationSessionRecord?> BeginTurnAsync(
    string? sessionId,
    string turnId,
    string message,
    string interactionMode,
    string? model,
    string approvalPolicy,
    string harness,
    string executionStrategy,
    IReadOnlyList<ChatImageAttachment>? images,
    bool hidden,
    int? replaceFromMessageIndex,
    CancellationToken cancellationToken,
    string? specialist = null,
    int? contextWindowOverrideTokens = null
  );

  Task<ConversationSessionRecord?> CompleteTurnAsync(
    string? sessionId,
    string? turnId,
    string answer,
    string interactionMode,
    string? model,
    ExecutionSessionReview? review,
    CancellationToken cancellationToken,
    TraceDiagnosticReference? diagnostic = null,
    IReadOnlyList<ChatMessageContentBlock>? contentBlocks = null,
    IReadOnlyList<ChatStreamEvent>? timeline = null
  );

  Task MarkTerminalAsync(
    string? sessionId,
    string? turnId,
    string state,
    ExecutionSessionReview? review,
    CancellationToken cancellationToken,
    ChatMessage? terminalMessage = null
  );

  Task PersistTimelineAsync(
    string sessionId,
    string? turnId,
    IReadOnlyList<ChatStreamEvent> timeline,
    CancellationToken cancellationToken
  );

  Task<bool> AppendTurnEventsAsync(string workspaceId, string sessionId, string turnId,
    IReadOnlyList<ChatStreamEvent> events, CancellationToken cancellationToken);

  Task WriteTurnCheckpointAsync(string workspaceId, string sessionId, string turnId,
    ExecutionSessionReview review, CancellationToken cancellationToken);

  Task<ConversationSessionRecord> ResumeAsync(
    string sessionId,
    string browserSessionId,
    CancellationToken cancellationToken
  );

  Task<ConversationSessionRecord> OpenAsync(
    string sessionId,
    string browserSessionId,
    CancellationToken cancellationToken
  );

  Task<ConversationSessionRecord> OpenReadOnlyAsync(
    string workspaceId,
    string sessionId,
    CancellationToken cancellationToken
  );

  Task<ConversationSessionRecord> RenameAsync(
    string sessionId,
    string title,
    CancellationToken cancellationToken
  );

  Task<ConversationSessionRecord> ArchiveAsync(
    string sessionId,
    CancellationToken cancellationToken
  );

  Task DeleteAsync(
    string sessionId,
    CancellationToken cancellationToken
  );

  Task DeleteArchivedAsync(
    CancellationToken cancellationToken
  );

  Task DeleteAllAsync(
    CancellationToken cancellationToken
  );

  Task<byte[]> ExportAsync(
    string sessionId,
    CancellationToken cancellationToken
  );
}

public sealed class PersistentSessionService : IPersistentSessionService
{
  private readonly LiveChatRuns _chatRuns;
  private readonly HistoryContentStore _historyContent;
  private readonly IPersistentSessionStore _store;
  private readonly IWorkspaceProfileService _profiles;
  private readonly ISettingsStore _settings;
  private readonly IExecutionSessionStore _executionSessions;
  private readonly IDurableSupervisionRunCoordinator _supervisionRuns;
  private readonly ILogger<PersistentSessionService> _logger;
  private readonly SemaphoreSlim _gate = new(
    1,
    1
  );

  public PersistentSessionService(
    IPersistentSessionStore store,
    HistoryContentStore historyContent,
    LiveChatRuns chatRuns,
    IWorkspaceProfileService profiles,
    ISettingsStore settings,
    IExecutionSessionStore executionSessions,
    IDurableSupervisionRunCoordinator supervisionRuns,
    ILogger<PersistentSessionService> logger
  )
  {
    _store = store;
    _historyContent = historyContent;
    _chatRuns = chatRuns;
    _profiles = profiles;
    _settings = settings;
    _executionSessions = executionSessions;
    _supervisionRuns = supervisionRuns;
    _logger = logger;
  }

  public async Task RecoverInterruptedAsync(
    CancellationToken cancellationToken
  )
  {
    var workspaces = await _profiles.GetAllAsync(
      cancellationToken
    );
    var limits = (
      await _settings.GetAsync(
        cancellationToken
      )
    ).SessionHistory;

    foreach (var workspace in workspaces.Profiles)
    {
      var sessions = await _store.ReadAllMetadataAsync(
        workspace.Id,
        cancellationToken
      );

      foreach (var session in sessions)
      {
        var interrupted = session.State == "running";
        var hasDraft = _store.HasTurnJournal(workspace.Id, session.Id);
        // Keep small split transcripts lazy. They join the canonical format on their next save.
        var needsUpgrade = session.HistoryFormat < StoredTimelineJsonConverter.FormatVersion
          && (session.TranscriptId is null || session.RecordBytes >= limits.SessionCompactionThresholdBytes);
        if (!interrupted && !needsUpgrade && !hasDraft)
        {
          continue;
        }

        ConversationSessionRecord? fullSession;
        try
        {
          fullSession = await _store.ReadAsync(
            workspace.Id,
            session.Id,
            cancellationToken,
            includeContextProjection: false
          );
        }
        catch (WorkspaceProfileException exception) when (exception.Code == "session-file-invalid")
        {
          _logger.LogWarning(exception,
            "Skipping invalid persisted session {SessionId} in workspace {WorkspaceId} during startup recovery.",
            session.Id, workspace.Id);
          continue;
        }
        if (fullSession is null) continue;
        try
        {
          await _store.WriteAsync(
            interrupted
              ? fullSession with
              {
                State = "interrupted",
                Interrupted = true,
                UpdatedAt = DateTimeOffset.UtcNow
              }
              : fullSession,
            limits.SessionCompactionThresholdBytes,
            limits.SessionCompactionTargetBytes,
            cancellationToken,
            includeContextProjection: false,
            preserveContextProjection: !interrupted && session.RecordBytes < limits.SessionCompactionThresholdBytes
          );
          if (hasDraft) await DeleteCommittedTurnJournalAsync(workspace.Id, session.Id, null);
        }
        catch (WorkspaceProfileException exception) when (!interrupted && exception.Code == "session-persistence-failed")
        {
          _logger.LogWarning(exception, "Could not upgrade session {SessionId} in workspace {WorkspaceId}; it remains readable.",
            session.Id, workspace.Id);
        }
      }
    }
  }

  public async Task<ConversationSessionListResponse> ListAsync(
    CancellationToken cancellationToken
  )
  {
    var creationVersion = CreationVersion;
    var active = await RequireActiveAsync(
      cancellationToken
    );
    var sessions = await _store.ReadAllMetadataAsync(
      active.Id,
      cancellationToken
    );
    var summaries = sessions.Select(
      ToSummary
    ).ToArray();
    var pinned = summaries.Where(
      session => session.Pinned && !session.Archived
    ).OrderByDescending(
      session => session.PinnedAt
    ).ThenByDescending(
      session => session.UpdatedAt
    ).ThenBy(
      session => session.Id,
      StringComparer.Ordinal
    ).ToArray();
    var recent = summaries.Where(
      session => !session.Archived && !session.Pinned
    ).OrderByDescending(
      session => session.UpdatedAt
    ).ThenBy(
      session => session.Id,
      StringComparer.Ordinal
    ).Take(
      20
    ).ToArray();
    var archived = summaries.Where(
      session => session.Archived
    ).OrderByDescending(
      session => session.UpdatedAt
    ).ThenBy(
      session => session.Id,
      StringComparer.Ordinal
    ).Take(
      20
    ).ToArray();
    return new ConversationSessionListResponse(
      recent,
      pinned,
      archived,
      CreateUsage(
        active,
        sessions
      ),
      creationVersion
    );
  }

  public string CreationVersion => _store.CreationVersion;

  public async Task<ConversationPersistenceView> CreateAsync(
    string browserSessionId,
    CancellationToken cancellationToken
  )
  {
    if (
      string.IsNullOrWhiteSpace(
        browserSessionId
      )
      || browserSessionId.Length > 128
    )
    {
      throw new WorkspaceProfileException(
        "conversation-identity-invalid",
        "conversation-create",
        "A valid browser session identifier is required.",
        false
      );
    }

    if (_executionSessions.GetActive(
      browserSessionId
    )?.IsActive == true)
    {
      throw new WorkspaceProfileException(
        "conversation-switch-blocked",
        "conversation-create",
        "Finish or cancel the active execution before starting another conversation.",
        true
      );
    }

    var active = await _profiles.GetActiveDataAsync(
      cancellationToken
    );
    if (active is null)
    {
      return new ConversationPersistenceView(
        Guid.NewGuid().ToString(
          "N"
        ),
        false,
        false,
        "History disabled",
        null
      );
    }
    return new ConversationPersistenceView(
      Guid.NewGuid().ToString(
        "N"
      ),
      active.HistoryEnabled,
      false,
      active.HistoryEnabled
        ? "Unsaved"
        : "History disabled",
      null
    );
  }

  public async Task<ConversationPersistenceView> SaveAsync(
    SaveConversationSessionRequest request,
    CancellationToken cancellationToken
  )
  {
    var active = await RequireActiveAsync(
      cancellationToken
    );

    if (!active.HistoryEnabled)
    {
      throw new WorkspaceProfileException(
        "history-disabled",
        "session-persistence",
        "Local history is disabled for the active workspace.",
        false
      );
    }

    ValidateSnapshot(
      request
    );
    await _gate.WaitAsync(
      cancellationToken
    );

    try
    {
      var limits = (
        await _settings.GetAsync(
          cancellationToken
        )
      ).SessionHistory;
      var existing = await _store.ReadAsync(
        active.Id,
        request.SessionId,
        cancellationToken
      );

      if (
        existing is null
        && request.Messages.Count == 0
      )
      {
        return new ConversationPersistenceView(
          request.SessionId,
          true,
          false,
          "Saved locally",
          null
        );
      }

      if (existing is null)
      {
        await EnsureSessionIdAvailableAsync(
          active.Id,
          request.SessionId,
          cancellationToken
        );
        await EnsureRetentionAvailableAsync(
          active,
          limits,
          cancellationToken
        );
        var now = DateTimeOffset.UtcNow;
        existing = new ConversationSessionRecord(
          1,
          request.SessionId,
          active.Id,
          CreateTitle(
            request.Messages.First(
              message => message.Role == "user"
            ).Content
          ),
          now,
          now,
          false,
          request.State,
          request.InteractionMode,
          NormalizeModel(
            request.SelectedModel
          ),
          [],
          [],
          request.State == "interrupted",
          false,
          false,
          0
        )
        {
          PreferredModelProfileId = active.PreferredModelProfileId,
          LastApprovalPolicy = request.ApprovalPolicy,
          SelectedHarness = request.Harness,
          LastExecutionStrategy = request.ExecutionStrategy,
          Specialist = request.Specialist
        };
      }

      if (request.PreservedMessageCount < 0 || request.PreservedMessageCount > existing.Messages.Count)
      {
        throw new WorkspaceProfileException(
          "session-edit-conflict", "session-persistence",
          "The saved conversation changed before the snapshot could be applied.", true
        );
      }
      var snapshotMessages = existing.Messages.Take(request.PreservedMessageCount)
        .Concat(request.Messages).ToArray();
      var saved = await _store.WriteAsync(
        existing with
        {
          State = request.State,
          Interrupted = request.State == "interrupted",
          UpdatedAt = DateTimeOffset.UtcNow,
          LastInteractionMode = request.InteractionMode,
          SelectedModel = NormalizeModel(
            request.SelectedModel
          ) ?? existing.SelectedModel,
          LastApprovalPolicy = request.ApprovalPolicy,
          SelectedHarness = request.Harness,
          LastExecutionStrategy = request.ExecutionStrategy,
          Specialist = request.Specialist,
          Messages = SanitizeMessages(
            snapshotMessages,
            existing.Messages
          )
        },
        limits.SessionCompactionThresholdBytes,
        limits.SessionCompactionTargetBytes,
        cancellationToken
      );
      return new ConversationPersistenceView(
        saved.Id,
        true,
        true,
        saved.Interrupted
          ? "Interrupted"
          : "Saved locally",
        saved.UpdatedAt
      );
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task<ConversationSessionRecord?> BeginTurnAsync(
    string? sessionId,
    string turnId,
    string message,
    string interactionMode,
    string? model,
    string approvalPolicy,
    string harness,
    string executionStrategy,
    IReadOnlyList<ChatImageAttachment>? images,
    bool hidden,
    int? replaceFromMessageIndex,
    CancellationToken cancellationToken,
    string? specialist = null,
    int? contextWindowOverrideTokens = null
  )
  {
    if (sessionId is not null && _chatRuns.IsRewinding(sessionId))
      throw new WorkspaceProfileException("session-rewind-in-progress", "session-edit", "Conversation rollback is still running. Retry after it settles.", true);
    var active = await RequireActiveAsync(
      cancellationToken
    );

    if (!active.HistoryEnabled)
    {
      return null;
    }

    await _gate.WaitAsync(
      cancellationToken
    );

    try
    {
      var limits = (
        await _settings.GetAsync(
          cancellationToken
        )
      ).SessionHistory;
      ConversationSessionRecord session;

      if (string.IsNullOrWhiteSpace(
        sessionId
      ))
      {
        await EnsureRetentionAvailableAsync(
          active,
          limits,
          cancellationToken
        );

        var now = DateTimeOffset.UtcNow;
        session = new ConversationSessionRecord(
          1,
          Guid.NewGuid().ToString(
            "N"
          ),
          active.Id,
          CreateTitle(
            message
          ),
          now,
          now,
          false,
          "running",
          interactionMode,
          NormalizeModel(
            model
          ),
          [],
          [],
          false,
          false,
          false,
          0
        )
        {
          PreferredModelProfileId = active.PreferredModelProfileId,
          LastApprovalPolicy = approvalPolicy,
          SelectedHarness = harness,
          LastExecutionStrategy = executionStrategy
        };
      }
      else
      {
        var stored = await _store.ReadAsync(
          active.Id,
          sessionId,
          cancellationToken
        );

        if (stored is null)
        {
          await EnsureSessionIdAvailableAsync(
            active.Id,
            sessionId,
            cancellationToken
          );
          await EnsureRetentionAvailableAsync(
            active,
            limits,
            cancellationToken
          );
          var now = DateTimeOffset.UtcNow;
          session = new ConversationSessionRecord(
            1,
            sessionId,
            active.Id,
            CreateTitle(
              message
            ),
            now,
            now,
            false,
            "running",
            interactionMode,
            NormalizeModel(
              model
            ),
            [],
            [],
            false,
            false,
            false,
            0
          )
          {
            PreferredModelProfileId = active.PreferredModelProfileId,
            LastApprovalPolicy = approvalPolicy,
            SelectedHarness = harness,
            LastExecutionStrategy = executionStrategy
          };
        }
        else
        {
          session = stored;
        }
      }

      if (replaceFromMessageIndex is { } replaceIndex)
      {
        session = RewindForEditedMessage(
          session,
          replaceIndex,
          message
        );
      }

      var updatedAt = DateTimeOffset.UtcNow;
      var selectedModel = NormalizeModel(model);
      session = session with
      {
        State = "running",
        Interrupted = false,
        UpdatedAt = updatedAt,
        LastInteractionMode = interactionMode,
        SelectedModel = selectedModel ?? session.SelectedModel,
        ComposerContextWindow = !hidden && selectedModel is not null
          ? new ConversationContextWindow(selectedModel, contextWindowOverrideTokens is > 0 ? contextWindowOverrideTokens : null)
          : session.ComposerContextWindow,
        LastApprovalPolicy = approvalPolicy,
        SelectedHarness = harness,
        LastExecutionStrategy = executionStrategy,
        Specialist = specialist,
        Messages = session.Messages.Append(
          new ChatMessage(
            "user",
            message,
            updatedAt,
            Hidden: hidden,
            TurnId: turnId,
            InteractionMode: interactionMode
          )
        ).ToArray()
      };
      return await _store.WriteAsync(
        session,
        limits.SessionCompactionThresholdBytes,
        limits.SessionCompactionTargetBytes,
        cancellationToken
      );
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task<ConversationSessionRecord> RewindAsync(string sessionId, string turnId, int index,
    SessionSummaryRecord? priorSummary, CancellationToken cancellationToken)
  {
    var active = await RequireActiveAsync(cancellationToken);
    await _gate.WaitAsync(cancellationToken);
    try
    {
      if (_chatRuns.FindConversation(sessionId) is not null)
        throw new WorkspaceProfileException("session-edit-conflict", "session-edit", "The conversation is still running.", true);
      var stored = await _store.ReadAsync(active.Id, sessionId, cancellationToken, includeContextProjection: false)
        ?? throw new WorkspaceProfileException("session-not-found", "session-edit", "The conversation is unavailable.", false);
      if (index < 0 || index >= stored.Messages.Count || stored.Messages[index].TurnId != turnId)
        throw new WorkspaceProfileException("session-edit-conflict", "session-edit", "The conversation changed before rollback.", true);
      await _supervisionRuns.DiscardConversationAsync(active.Id, sessionId, cancellationToken);
      var session = RewindForEditedMessage(stored, index, stored.Messages[index].Content) with
      {
        State = "idle",
        UpdatedAt = DateTimeOffset.UtcNow,
        SessionSummary = priorSummary,
        ContextMessages = null,
        TranscriptId = null,
        LastContextUsage = null
      };
      var limits = (await _settings.GetAsync(cancellationToken)).SessionHistory;
      return await _store.WriteAsync(session, limits.SessionCompactionThresholdBytes,
        limits.SessionCompactionTargetBytes, cancellationToken);
    }
    finally { _gate.Release(); }
  }

  private static ConversationSessionRecord RewindForEditedMessage(
    ConversationSessionRecord session,
    int replaceFromMessageIndex,
    string replacementMessage
  )
  {
    if (
      replaceFromMessageIndex < 0
      || replaceFromMessageIndex >= session.Messages.Count
      || session.Messages[replaceFromMessageIndex].Role != "user"
    )
    {
      throw new WorkspaceProfileException(
        "session-edit-conflict",
        "session-edit",
        "The conversation changed before the edited message could replace its original turn.",
        true
      );
    }

    var removedExecutionIds = session.Messages.Skip(
      replaceFromMessageIndex
    ).SelectMany(
      message => message.Timeline ?? []
    ).Select(
      streamEvent => streamEvent.ExecutionSession?.Id
    ).Where(
      id => !string.IsNullOrWhiteSpace(id)
    ).ToHashSet(
      StringComparer.Ordinal
    );
    var retainedMessages = session.Messages.Take(
      replaceFromMessageIndex
    ).ToArray();
    return session with
    {
      Title = replaceFromMessageIndex == 0
        ? CreateTitle(replacementMessage)
        : session.Title,
      State = "running",
      Interrupted = false,
      Messages = retainedMessages,
      ExecutionReviews = session.ExecutionReviews.Where(
        review => !removedExecutionIds.Contains(review.Summary.Id)
      ).ToArray(),
      ExecutionRollbacks = session.ExecutionRollbacks?.Where(
        rollback => !removedExecutionIds.Contains(rollback.Id)
      ).ToArray(),
      SessionSummary = null
    };
  }

  private static int FindTurnIndex(
    IReadOnlyList<ChatMessage> messages,
    string? turnId
  )
  {
    if (turnId is null)
    {
      return -1;
    }

    for (var index = 0; index < messages.Count; index++)
    {
      if (
        messages[index].Role == "user"
        && string.Equals(
          messages[index].TurnId,
          turnId,
          StringComparison.Ordinal
        )
      )
      {
        return index;
      }
    }

    return -1;
  }

  private static int FindLastUserIndex(
    IReadOnlyList<ChatMessage> messages
  )
  {
    for (var index = messages.Count - 1; index >= 0; index--)
    {
      if (messages[index].Role == "user")
      {
        return index;
      }
    }

    return -1;
  }

  private static int FindTimelineTargetIndex(
    IReadOnlyList<ChatMessage> messages,
    string? turnId
  )
  {
    if (turnId is null)
    {
      var lastUserIndex = FindLastUserIndex(messages);
      return messages.Count - 1 > lastUserIndex
        && messages[^1].Role == "assistant"
          ? messages.Count - 1
          : lastUserIndex;
    }

    for (var index = 0; index < messages.Count; index++)
    {
      if (
        messages[index].Role == "assistant"
        && string.Equals(messages[index].TurnId, turnId, StringComparison.Ordinal)
      )
      {
        return index;
      }
    }

    return FindTurnIndex(
      messages,
      turnId
    );
  }

  private static string PersistedUserMessage(
    string message,
    IReadOnlyList<ChatImageAttachment>? images
  )
  {
    if (images is null || images.Count == 0)
    {
      return message;
    }

    var metadata = images.Select(
      image =>
        $"- {Path.GetFileName(image.FileName)} ({image.MimeType}, {Math.Max(0, image.DeclaredBytes)} bytes, missing-attachment)"
    );
    return string.Concat(
      message,
      "\n\n[Attachment metadata; image bytes were not persisted]\n",
      string.Join(
        "\n",
        metadata
      )
    );
  }

  public async Task<ConversationSessionRecord?> CompleteTurnAsync(
    string? sessionId,
    string? turnId,
    string answer,
    string interactionMode,
    string? model,
    ExecutionSessionReview? review,
    CancellationToken cancellationToken,
    TraceDiagnosticReference? diagnostic = null,
    IReadOnlyList<ChatMessageContentBlock>? contentBlocks = null,
    IReadOnlyList<ChatStreamEvent>? timeline = null
  )
  {
    if (string.IsNullOrWhiteSpace(
      sessionId
    ))
    {
      return null;
    }

    await _gate.WaitAsync(
      cancellationToken
    );

    try
    {
      var active = await RequireActiveAsync(
        cancellationToken
      );
      if (!active.HistoryEnabled) return null;
      var session = await RequireSessionAsync(
        active,
        sessionId,
        cancellationToken,
        includeContextProjection: false
      );
      var turnIndex = FindTurnIndex(
        session.Messages,
        turnId
      );
      if (turnId is not null && turnIndex < 0)
      {
        return session;
      }
      if (
        session.State == "completed"
        && !session.Interrupted
        && session.Messages.LastOrDefault() is { Role: "assistant" } last
        && string.Equals(last.Content, answer, StringComparison.Ordinal)
        && (turnId is null || string.Equals(last.TurnId, turnId, StringComparison.Ordinal))
      )
      {
        return session;
      }
      var limits = (
        await _settings.GetAsync(
          cancellationToken
        )
      ).SessionHistory;
      var artifactsTruncated = false;
      var bounded = review is null
        ? null
        : BoundReview(
          review,
          limits,
          out artifactsTruncated
        );
      var snapshot = review is null
        ? null
        : _executionSessions.CapturePersistenceSnapshot(
          review.Summary.Id
        );
      var rollbackTruncated = snapshot is not null
        && snapshot.Files.Sum(
          file => file.RollbackBytes
        ) > limits.SessionCompactionTargetBytes / 2;

      if (rollbackTruncated)
      {
        snapshot = null;
        artifactsTruncated = true;
        bounded = DisableUndo(
          bounded,
          "Undo metadata is unavailable because retained rollback content exceeded the session limit."
        );
      }
      var updatedAt = DateTimeOffset.UtcNow;
      var assistantMessage = new ChatMessage(
        "assistant",
        answer,
        updatedAt,
        diagnostic,
        ContentBlocks: contentBlocks,
        Timeline: timeline,
        TurnId: turnId
      );
      var messages = session.Messages.ToList();
      if (turnIndex >= 0)
      {
        // The completed assistant now owns the timeline formerly saved on the pending user turn.
        messages[turnIndex] = messages[turnIndex] with { Timeline = null };
        var existingAssistantIndex = messages.FindIndex(
          turnIndex + 1,
          candidate => candidate.Role == "assistant"
            && string.Equals(candidate.TurnId, turnId, StringComparison.Ordinal)
        );
        if (existingAssistantIndex >= 0)
        {
          messages[existingAssistantIndex] = assistantMessage;
        }
        else
        {
          messages.Insert(
            turnIndex + 1,
            assistantMessage
          );
        }
      }
      else
      {
        messages.Add(
          assistantMessage
        );
      }
      var isLatestTurn = turnId is null
        || turnIndex == FindLastUserIndex(session.Messages);
      var completed = session with
      {
        State = isLatestTurn ? diagnostic?.TerminalState == "blocked" ? "failed" : "completed" : session.State,
        Interrupted = isLatestTurn ? false : session.Interrupted,
        UpdatedAt = updatedAt,
        LastInteractionMode = isLatestTurn
          ? interactionMode
          : session.LastInteractionMode,
        SelectedModel = isLatestTurn
          ? NormalizeModel(model) ?? session.SelectedModel
          : session.SelectedModel,
        Messages = messages.ToArray(),
        ExecutionReviews = bounded is null
          ? session.ExecutionReviews
          : MergeReview(
            session.ExecutionReviews,
            bounded
          ),
        ArtifactsTruncated = session.ArtifactsTruncated
          || (
            review is not null
            && artifactsTruncated
          ),
        ExecutionRollbacks = MergeSnapshot(
          session.ExecutionRollbacks,
          snapshot
        )
      };
      var saved = await _store.WriteAsync(
        completed,
        limits.SessionCompactionThresholdBytes,
        limits.SessionCompactionTargetBytes,
        cancellationToken,
        includeContextProjection: false
      );
      if (turnId is not null) await DeleteCommittedTurnJournalAsync(active.Id, session.Id, turnId);
      return saved;
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task MarkTerminalAsync(
    string? sessionId,
    string? turnId,
    string state,
    ExecutionSessionReview? review,
    CancellationToken cancellationToken,
    ChatMessage? terminalMessage = null
  )
  {
    if (string.IsNullOrWhiteSpace(
      sessionId
    ))
    {
      return;
    }

    await _gate.WaitAsync(
      cancellationToken
    );

    try
    {
      var active = await RequireActiveAsync(
        cancellationToken
      );
      if (!active.HistoryEnabled) return;
      var session = await RequireSessionAsync(
        active,
        sessionId,
        cancellationToken
      );
      var turnIndex = FindTurnIndex(
        session.Messages,
        turnId
      );
      if (turnId is not null && turnIndex < 0)
      {
        return;
      }
      var limits = (
        await _settings.GetAsync(
          cancellationToken
        )
      ).SessionHistory;
      var bounded = review is null
        ? null
        : BoundReview(
          review,
          limits,
          out _
        );
      var snapshot = review is null
        ? null
        : _executionSessions.CapturePersistenceSnapshot(
          review.Summary.Id
        );

      if (
        snapshot is not null
        && snapshot.Files.Sum(
          file => file.RollbackBytes
        ) > limits.SessionCompactionTargetBytes / 2
      )
      {
        snapshot = null;
        bounded = DisableUndo(
          bounded,
          "Undo metadata is unavailable because retained rollback content exceeded the session limit."
        );
      }
      var latestTurnIndex = FindLastUserIndex(
        session.Messages
      );
      var isLatestTurn = turnId is null || turnIndex == latestTurnIndex;
      await _store.WriteAsync(
        session with
        {
          State = isLatestTurn ? state : session.State,
          Interrupted = isLatestTurn
            ? state == "interrupted"
            : session.Interrupted,
          UpdatedAt = DateTimeOffset.UtcNow,
          Messages = AppendTerminalMessage(
            session.Messages,
            terminalMessage is null
              ? null
              : terminalMessage with { TurnId = turnId }
          ),
          ExecutionReviews = MergeReview(
            session.ExecutionReviews,
            bounded
          ),
          ExecutionRollbacks = MergeSnapshot(
            session.ExecutionRollbacks,
            snapshot
          )
        },
        limits.SessionCompactionThresholdBytes,
        limits.SessionCompactionTargetBytes,
        cancellationToken
      );
    }
    finally
    {
      _gate.Release();
    }
  }

  private static IReadOnlyList<ChatMessage> AppendTerminalMessage(
    IReadOnlyList<ChatMessage> messages,
    ChatMessage? terminalMessage
  )
  {
    if (terminalMessage is null)
    {
      return messages;
    }

    var traceId = terminalMessage.Diagnostic?.TraceId;
    if (
      traceId is not null
      && messages.LastOrDefault()?.Diagnostic?.TraceId is { } lastTraceId
      && string.Equals(traceId, lastTraceId, StringComparison.Ordinal)
    )
    {
      return messages;
    }

    if (terminalMessage.TurnId is null)
    {
      return messages.Append(terminalMessage).ToArray();
    }

    var turnIndex = FindTurnIndex(
      messages,
      terminalMessage.TurnId
    );
    if (turnIndex < 0)
    {
      return messages;
    }
    var updated = messages.ToList();
    var assistantIndex = updated.FindIndex(
      turnIndex + 1,
      candidate => candidate.Role == "assistant"
        && string.Equals(
          candidate.TurnId,
          terminalMessage.TurnId,
          StringComparison.Ordinal
        )
    );
    if (assistantIndex >= 0)
    {
      updated[assistantIndex] = terminalMessage;
    }
    else
    {
      updated.Insert(
        turnIndex + 1,
        terminalMessage
      );
    }
    return updated;
  }

  public async Task PersistTimelineAsync(
    string sessionId,
    string? turnId,
    IReadOnlyList<ChatStreamEvent> timeline,
    CancellationToken cancellationToken
  )
  {
    if (timeline.Count == 0)
    {
      return;
    }

    var active = await RequireActiveAsync(
      cancellationToken
    );
    if (!active.HistoryEnabled) return;
    await _gate.WaitAsync(
      cancellationToken
    );

    try
    {
      var session = await RequireSessionAsync(
        active,
        sessionId,
        cancellationToken
      );
      var messages = session.Messages.ToArray();
      var targetIndex = FindTimelineTargetIndex(
        messages,
        turnId
      );

      if (targetIndex < 0)
      {
        return;
      }

      messages[targetIndex] = messages[targetIndex] with
      {
        Timeline = timeline.ToArray()
      };
      var limits = (
        await _settings.GetAsync(
          cancellationToken
        )
      ).SessionHistory;
      await _store.WriteAsync(
        session with
        {
          Messages = messages,
          UpdatedAt = DateTimeOffset.UtcNow
        },
        limits.SessionCompactionThresholdBytes,
        limits.SessionCompactionTargetBytes,
        cancellationToken
      );
      if (turnId is not null) await DeleteCommittedTurnJournalAsync(active.Id, session.Id, turnId);
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task<bool> AppendTurnEventsAsync(string workspaceId, string sessionId, string turnId,
    IReadOnlyList<ChatStreamEvent> events, CancellationToken cancellationToken)
  {
    if (!(await _profiles.ResolveTargetAsync(workspaceId, cancellationToken)).HistoryEnabled) return false;
    await _store.AppendTurnEventsAsync(workspaceId, sessionId, turnId, events, cancellationToken);
    return true;
  }

  public async Task WriteTurnCheckpointAsync(string workspaceId, string sessionId, string turnId,
    ExecutionSessionReview review, CancellationToken cancellationToken)
  {
    if (!(await _profiles.ResolveTargetAsync(workspaceId, cancellationToken)).HistoryEnabled) return;
    var limits = (await _settings.GetAsync(cancellationToken)).SessionHistory;
    var bounded = BoundReview(review, limits, out _);
    var snapshot = _executionSessions.CapturePersistenceSnapshot(review.Summary.Id);
    if (snapshot is not null && snapshot.Files.Sum(file => file.RollbackBytes) > limits.SessionCompactionTargetBytes / 2)
    {
      snapshot = null;
      bounded = DisableUndo(bounded, "Undo metadata is unavailable because retained rollback content exceeded the session limit.");
    }
    await _store.WriteTurnCheckpointAsync(workspaceId, sessionId, turnId, bounded, snapshot, cancellationToken);
  }

  private async Task DeleteCommittedTurnJournalAsync(string workspaceId, string sessionId, string? turnId)
  {
    try { await _store.DeleteTurnJournalAsync(workspaceId, sessionId, turnId, CancellationToken.None); }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WorkspaceProfileException)
    {
      _logger.LogWarning(exception, "Committed session {SessionId} retains a recoverable journal for turn {TurnId}.", sessionId, turnId);
    }
  }

  public async Task SaveCompletionReportAsync(string workspaceId, string sessionId, string checkId,
    ExecutionCompletionReport report, CancellationToken cancellationToken)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      var workspaces = await _profiles.GetAllAsync(cancellationToken);
      if (!workspaces.Profiles.Any(workspace => workspace.Id == workspaceId && workspace.HistoryEnabled)) return;
      var session = await _store.ReadAsync(workspaceId, sessionId, cancellationToken);
      if (session is null) return;
      var messages = session.Messages.Select(message => message with
      {
        Timeline = message.Timeline?.Select(item => item.Type == "response.completed" && item.CompletionCheckId == checkId
          ? item with { CompletionReport = report } : item).ToArray()
      }).ToArray();
      var limits = (await _settings.GetAsync(cancellationToken)).SessionHistory;
      await _store.WriteAsync(session with { Messages = messages, UpdatedAt = DateTimeOffset.UtcNow },
        limits.SessionCompactionThresholdBytes, limits.SessionCompactionTargetBytes, cancellationToken);
    }
    finally { _gate.Release(); }
  }

  public Task<ConversationSessionRecord> ResumeAsync(
    string sessionId,
    string browserSessionId,
    CancellationToken cancellationToken
  )
  {
    return OpenAsync(
      sessionId,
      browserSessionId,
      cancellationToken
    );
  }

  public async Task<ConversationSessionRecord> OpenAsync(
    string sessionId,
    string browserSessionId,
    CancellationToken cancellationToken
  )
  {
    if (string.IsNullOrWhiteSpace(
      browserSessionId
    ) || browserSessionId.Length > 128)
    {
      throw new WorkspaceProfileException(
        "session-resume-blocked",
        "session-resume",
        "A valid browser session identifier is required.",
        false
      );
    }

    var active = await RequireActiveAsync(
      cancellationToken
    );
    _ = WorkspacePathValidator.Inspect(
      active.Path
    ) is
    {
      Valid: true
    } valid
      ? valid
      : throw new WorkspaceProfileException(
        "session-resume-blocked",
        "session-resume",
        "The active workspace is unavailable.",
        true
      );
    var session = await RequireSessionAsync(
      active,
      sessionId,
      cancellationToken
    );

    if (session.State == "running" && _chatRuns.FindConversation(sessionId) is null)
    {
      await MarkTerminalAsync(
        sessionId,
        null,
        "interrupted",
        null,
        cancellationToken
      );
      session = session with
      {
        State = "interrupted",
        Interrupted = true
      };
    }

    var maximumMessages = (
      await _settings.GetAsync(
        cancellationToken
      )
    ).Context.MaxConversationMessages;
    var settings = await _settings.GetAsync(
      cancellationToken
    );
    var latestChangingSessionId = await _store.FindLatestChangingSessionIdAsync(
      active.Id,
      session,
      cancellationToken
    );
    var reviews = session.ExecutionReviews;

    if (
      string.Equals(
      latestChangingSessionId,
        session.Id,
        StringComparison.Ordinal
      )
      && session.ExecutionRollbacks?.LastOrDefault() is
      {
        State: "completed" or "completed-with-warnings"
      } snapshot
    )
    {
      var restored = _executionSessions.RestorePersistenceSnapshot(
        snapshot,
        browserSessionId,
        active.Path,
        active.Id,
        settings.Execution
      );
      reviews = MergeReview(
        reviews,
        restored
      );
    }
    else
    {
      reviews = reviews.Select(
        review => DisableUndo(
          review,
          "Undo is unavailable because this is not the latest eligible changing session."
        )!
      ).ToArray();
    }

    return session with
    {
      ContextTruncated = session.ContextTruncated
        || session.Messages.Count > maximumMessages,
      ExecutionReviews = reviews
    };
  }

  public async Task<ConversationSessionRecord> OpenReadOnlyAsync(
    string workspaceId,
    string sessionId,
    CancellationToken cancellationToken
  )
  {
    var profiles = await _profiles.GetAllAsync(
      cancellationToken
    );

    if (!profiles.Profiles.Any(
      profile => string.Equals(
        profile.Id,
        workspaceId,
        StringComparison.Ordinal
      )
    ))
    {
      throw new WorkspaceProfileException(
        "workspace-profile-not-found",
        "session-read-only",
        "The requested workspace profile was not found.",
        false
      );
    }

    return await _store.ReadAsync(
      workspaceId,
      sessionId,
      cancellationToken
    ) ?? throw new WorkspaceProfileException(
      "session-not-found",
      "session-read-only",
      "The requested session was not found in that workspace.",
      false
    );
  }

  public Task<ConversationSessionRecord> RenameAsync(
    string sessionId,
    string title,
    CancellationToken cancellationToken
  )
  {
    var value = title.Trim();

    if (value.Length is < 1 or > 100)
    {
      throw new WorkspaceProfileException(
        "session-title-invalid",
        "session-rename",
        "Session title must contain between 1 and 100 characters.",
        false
      );
    }

    return UpdateAsync(
      sessionId,
      session => session with
      {
        Title = value
      },
      cancellationToken
    );
  }

  public Task<ConversationSessionRecord> ArchiveAsync(
    string sessionId,
    CancellationToken cancellationToken
  )
  {
    return UpdateAsync(
      sessionId,
      session => session with
      {
        Archived = true
      },
      cancellationToken
    );
  }

  public async Task DeleteAsync(
    string sessionId,
    CancellationToken cancellationToken
  )
  {
    var active = await RequireActiveAsync(
      cancellationToken
    );
    _ = await RequireSessionAsync(
      active,
      sessionId,
      cancellationToken
    );
    await _store.DeleteAsync(
      active.Id,
      sessionId,
      cancellationToken
    );
    await DeleteSupervisionAsync(
      active.Id,
      sessionId,
      cancellationToken
    );
  }

  public async Task DeleteArchivedAsync(
    CancellationToken cancellationToken
  )
  {
    var active = await RequireActiveAsync(
      cancellationToken
    );
    var sessions = await _store.ReadAllMetadataAsync(
      active.Id,
      cancellationToken
    );

    foreach (var session in sessions.Where(
      item => item.Archived
    ))
    {
      await _store.DeleteAsync(
        active.Id,
        session.Id,
        cancellationToken
      );
      await DeleteSupervisionAsync(
        active.Id,
        session.Id,
        cancellationToken
      );
    }
  }

  public async Task DeleteAllAsync(
    CancellationToken cancellationToken
  )
  {
    var active = await RequireActiveAsync(
      cancellationToken
    );
    var sessions = await _store.ReadAllMetadataAsync(
      active.Id,
      cancellationToken
    );

    foreach (var session in sessions)
    {
      await _store.DeleteAsync(
        active.Id,
        session.Id,
        cancellationToken
      );
      await DeleteSupervisionAsync(
        active.Id,
        session.Id,
        cancellationToken
      );
    }
  }

  public async Task<byte[]> ExportAsync(
    string sessionId,
    CancellationToken cancellationToken
  )
  {
    var active = await RequireActiveAsync(
      cancellationToken
    );
    var session = await RequireSessionAsync(
      active,
      sessionId,
      cancellationToken
    );
    return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
      session with
      {
        ExecutionRollbacks = [],
        TranscriptId = null,
        ContextMessages = null
      },
      new System.Text.Json.JsonSerializerOptions(
        System.Text.Json.JsonSerializerDefaults.Web
      )
      {
        WriteIndented = true
      }
    );
  }

  private async Task<ConversationSessionRecord> UpdateAsync(
    string sessionId,
    Func<ConversationSessionRecord, ConversationSessionRecord> update,
    CancellationToken cancellationToken
  )
  {
    var active = await RequireActiveAsync(
      cancellationToken
    );
    var session = await RequireSessionAsync(
      active,
      sessionId,
      cancellationToken
    );
    var limits = (
      await _settings.GetAsync(
        cancellationToken
      )
    ).SessionHistory;
    return await _store.WriteAsync(
      update(
        session
      ) with
      {
        UpdatedAt = DateTimeOffset.UtcNow
      },
      limits.SessionCompactionThresholdBytes,
      limits.SessionCompactionTargetBytes,
      cancellationToken
    );
  }

  private async Task<WorkspaceProfileData> RequireActiveAsync(
    CancellationToken cancellationToken
  )
  {
    return await _profiles.GetActiveDataAsync(
      cancellationToken
    ) ?? throw new WorkspaceProfileException(
      "workspace-profile-unavailable",
      "session-workspace",
      "No active workspace profile is available.",
      false
    );
  }

  private async Task<ConversationSessionRecord> RequireSessionAsync(
    WorkspaceProfileData active,
    string sessionId,
    CancellationToken cancellationToken,
    bool includeContextProjection = true
  )
  {
    var session = await _store.ReadAsync(
      active.Id,
      sessionId,
      cancellationToken,
      includeContextProjection
    );

    if (session is not null)
    {
      return session;
    }

    var profiles = await _profiles.GetAllAsync(
      cancellationToken
    );

    foreach (var profile in profiles.Profiles.Where(
      profile => !string.Equals(
        profile.Id,
        active.Id,
        StringComparison.Ordinal
      )
    ))
    {
      if (await _store.ReadAsync(
        profile.Id,
        sessionId,
        cancellationToken
      ) is not null)
      {
        throw new WorkspaceProfileException(
          "session-belongs-to-another-workspace",
          "session-workspace",
          "The requested session belongs to another workspace.",
          false
        );
      }
    }

    throw new WorkspaceProfileException(
      "session-not-found",
      "session-storage",
      "The session was not found in the active workspace.",
      false
    );
  }

  public async Task EnsureSessionIdAvailableAsync(
    string activeWorkspaceId,
    string sessionId,
    CancellationToken cancellationToken
  )
  {
    if (_chatRuns.BelongsToAnotherWorkspace(sessionId, activeWorkspaceId))
      throw new WorkspaceProfileException("duplicate-session-id", "session-persistence",
        "The conversation identifier is already used by another workspace.", false);
    var profiles = await _profiles.GetAllAsync(
      cancellationToken
    );

    foreach (var profile in profiles.Profiles.Where(
      profile => !string.Equals(
        profile.Id,
        activeWorkspaceId,
        StringComparison.Ordinal
      )
    ))
    {
      if (_store.Contains(profile.Id, sessionId))
      {
        throw new WorkspaceProfileException(
          "duplicate-session-id",
          "session-persistence",
          "The conversation identifier is already used by another workspace.",
          false
        );
      }
    }
  }

  private async Task EnsureRetentionAvailableAsync(
    WorkspaceProfileData active,
    SessionHistorySettings limits,
    CancellationToken cancellationToken
  )
  {
    var existing = await _store.ReadAllMetadataAsync(
      active.Id,
      cancellationToken
    );

    while (existing.Count >= limits.MaxSessionsPerWorkspace)
    {
      var removable = existing.Where(
        session => !session.Pinned
      ).OrderBy(
        session => session.UpdatedAt
      ).ThenBy(
        session => session.Id,
        StringComparer.Ordinal
      ).FirstOrDefault();

      if (removable is null)
      {
        throw new WorkspaceProfileException(
          "history-retention-limit-reached",
          "session-retention",
          "The workspace reached its session-history limit and every retained session is pinned.",
          false
        );
      }

      await _store.DeleteAsync(
        active.Id,
        removable.Id,
        cancellationToken
      );
      await DeleteSupervisionAsync(
        active.Id,
        removable.Id,
        cancellationToken
      );
      existing = existing.Where(
        session => !string.Equals(
          session.Id,
          removable.Id,
          StringComparison.Ordinal
        )
      ).ToArray();
    }
  }

  private async Task DeleteSupervisionAsync(
    string workspaceId,
    string sessionId,
    CancellationToken cancellationToken
  )
  {
    try
    {
      await _supervisionRuns.DiscardConversationAsync(
        workspaceId,
        sessionId,
        cancellationToken
      );
    }
    catch (SupervisionException exception)
    {
      throw new WorkspaceProfileException(
        exception.Code,
        "session-deletion",
        exception.Message,
        exception.Retryable,
        exception
      );
    }
  }

  private static void ValidateSnapshot(
    SaveConversationSessionRequest request
  )
  {
    if (
      string.IsNullOrWhiteSpace(
        request.SessionId
      )
      || request.SessionId.Length > 64
      || request.SessionId.Any(
        character => !char.IsAsciiLetterOrDigit(
          character
        ) && character is not '-' and not '_'
      )
      || request.Messages.Count > 400
      || request.Messages.Any(
        message => message.Role is not "user" and not "assistant"
          || string.IsNullOrWhiteSpace(
            message.Content
          )
          || message.ContentBlocks?.Any(
            block => block.Kind is not "reasoning" and not "response"
              || string.IsNullOrWhiteSpace(
                block.Content
              )
          ) == true
          || message.ContentBlocks is { Count: > 0 } && message.Role != "assistant"
          || message.ContentBlocks?.Count > 4_000
          || message.Timeline is { Count: > 0 } && message.Role != "assistant"
          || message.Timeline?.Count > 10_000
          || (
            message.Hidden
            && (
              message.Role != "user"
              || !message.Content.StartsWith(
                "TRACE_DIAGNOSTIC_INVESTIGATION_V1",
                StringComparison.Ordinal
              )
            )
          )
      )
      || (
        request.Messages.Count > 0
        && request.Messages.All(
          message => message.Role != "user"
        )
      )
      || (request.Specialist is not null && !SettingsDefaults.IntentionNames.Contains(request.Specialist, StringComparer.Ordinal))
      || request.InteractionMode is not "chat" and not "execute"
      || request.ApprovalPolicy is not "ask" and not "auto"
      || request.ExecutionStrategy is not "auto"
        and not "direct"
        and not "supervised"
        and not "autonomous"
      || string.IsNullOrWhiteSpace(
        request.Harness
      )
      || request.Harness.Length > 80
      || request.State is not "completed"
        and not "failed"
        and not "cancelled"
        and not "interrupted"
    )
    {
      throw new WorkspaceProfileException(
        "session-record-invalid",
        "session-persistence",
        "The conversation snapshot is invalid.",
        false
      );
    }
  }

  private static IReadOnlyList<ChatMessage> SanitizeMessages(
    IReadOnlyList<ChatMessage> messages,
    IReadOnlyList<ChatMessage> storedMessages
  )
  {
    return messages.Select(
      (message, index) =>
      {
        var stored = index < storedMessages.Count
          && storedMessages[index].Role == message.Role
          && storedMessages[index].Content == message.Content
            ? storedMessages[index]
            : null;
        return message with
        {
          Diagnostic = stored?.Diagnostic ?? message.Diagnostic,
          RenderedHtml = null,
          ContentBlocks = (stored?.ContentBlocks ?? message.ContentBlocks)?.Select(
          block => block with
          {
            RenderedHtml = null
          }
          ).ToArray(),
          Timeline = stored?.Timeline,
          TurnId = stored?.TurnId ?? message.TurnId,
          InteractionMode = stored?.InteractionMode ?? message.InteractionMode,
          Attachments = stored?.Attachments
        };
      }
    ).ToArray();
  }

  private static ConversationSessionSummary ToSummary(
    ConversationSessionMetadata session
  )
  {
    return new ConversationSessionSummary(
      session.Id,
      session.WorkspaceId,
      session.Title,
      session.CreatedAt,
      session.UpdatedAt,
      session.Archived,
      session.LastInteractionMode,
      session.Interrupted,
      session.StorageBytes,
      session.Pinned,
      session.PinnedAt,
      session.HasSessionSummary,
      session.PreferredModelProfileId,
      session.SelectedModel,
      session.SelectedHarness,
      session.LastApprovalPolicy,
      session.LastExecutionStrategy
    );
  }

  private static IReadOnlyList<ExecutionSessionReview> MergeReview(
    IReadOnlyList<ExecutionSessionReview> reviews,
    ExecutionSessionReview? review
  )
  {
    if (review is null)
    {
      return reviews;
    }

    return reviews.Where(
      existing => !string.Equals(
        existing.Summary.Id,
        review.Summary.Id,
        StringComparison.Ordinal
      )
    ).Append(
      review
    ).ToArray();
  }

  private static IReadOnlyList<ExecutionSessionPersistenceSnapshot> MergeSnapshot(
    IReadOnlyList<ExecutionSessionPersistenceSnapshot>? snapshots,
    ExecutionSessionPersistenceSnapshot? snapshot
  )
  {
    var existing = snapshots
      ?? [];

    if (snapshot is null)
    {
      return existing;
    }

    return existing.Where(
      item => !string.Equals(
        item.Id,
        snapshot.Id,
        StringComparison.Ordinal
      )
    ).Append(
      snapshot
    ).ToArray();
  }

  private static ExecutionSessionReview? DisableUndo(
    ExecutionSessionReview? review,
    string diagnostic
  )
  {
    return review is null
      ? null
      : review with
      {
        Summary = review.Summary with
        {
          UndoAvailable = false,
          UndoDiagnostic = diagnostic
        }
      };
  }

  private WorkspaceHistoryUsage CreateUsage(
    WorkspaceProfileData workspace,
    IReadOnlyList<ConversationSessionMetadata> sessions
  )
  {
    return new WorkspaceHistoryUsage(
      workspace.Id,
      workspace.HistoryEnabled,
      sessions.Count,
      sessions.Sum(
        session => session.StorageBytes
      ) + _historyContent.SavedBytes(workspace.Id),
      sessions.Count == 0
        ? null
        : sessions.Min(
          session => session.CreatedAt
        ),
      sessions.Count == 0
        ? null
        : sessions.Max(
          session => session.UpdatedAt
        )
    );
  }

  private static string CreateTitle(
    string message
  )
  {
    var normalized = string.Join(
      " ",
      message.Split(
        (char[]?)null,
        StringSplitOptions.RemoveEmptyEntries
      )
    );
    return normalized.Length <= 80
      ? normalized
      : string.Concat(
        normalized.AsSpan(
          0,
          77
        ),
        "..."
      );
  }

  private static string? NormalizeModel(
    string? model
  )
  {
    return string.IsNullOrWhiteSpace(
      model
    ) || model == "auto"
      ? null
      : model;
  }

  private static ExecutionSessionReview BoundReview(
    ExecutionSessionReview review,
    SessionHistorySettings limits,
    out bool truncated
  )
  {
    var wasTruncated = false;
    var files = new List<ExecutionFileReview>();

    foreach (var file in review.Files)
    {
      files.Add(
        file with
        {
          UnifiedDiff = Truncate(
            file.UnifiedDiff,
            limits.MaxStoredDiffBytesPerTurn,
            ref wasTruncated
          )
        }
      );
    }

    var perProcess = Math.Max(
      512,
      limits.MaxStoredProcessOutputBytesPerTurn
        / Math.Max(
          1,
          review.Processes.Count
        )
    );
    var processes = new List<ExecutionProcessReview>();

    foreach (var process in review.Processes)
    {
      processes.Add(
        process with
        {
          StandardOutput = Truncate(
            process.StandardOutput,
            perProcess,
            ref wasTruncated
          ) ?? string.Empty,
          StandardError = Truncate(
            process.StandardError,
            perProcess,
            ref wasTruncated
          ) ?? string.Empty
        }
      );
    }

    truncated = wasTruncated;
    return review with
    {
      WorkspacePath = ".",
      Files = files.ToArray(),
      Processes = processes.ToArray()
    };
  }

  private static string? Truncate(
    string? value,
    int maximumCharacters,
    ref bool truncated
  )
  {
    if (
      value is null
      || value.Length <= maximumCharacters
    )
    {
      return value;
    }

    truncated = true;
    return string.Concat(
      value.AsSpan(
        0,
        maximumCharacters
      ),
      "\n[truncated in persistent history]"
    );
  }
}
