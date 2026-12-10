using System.Text.Json;
using System.Text.Json.Nodes;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Runtime;
using AgenticRouter.Api.Usage;

namespace AgenticRouter.Api.Execution;

public sealed record CoordinatorContextFit(
  IReadOnlyList<OllamaToolMessage> Messages,
  long BeforeTokens,
  long AfterTokens,
  bool Compacted,
  bool TooLarge,
  string Outcome
);

public interface ILocalActionPlanner
{
  CoordinatorContextFit FitToBudget(
    IReadOnlyList<OllamaToolMessage> messages,
    SpecialistToolingProfile toolingProfile,
    IReadOnlyCollection<string> grantedTools,
    string hostStateSummary,
    long maximumInputTokens,
    bool planRequired,
    int attemptNumber,
    bool completionAllowed,
    bool forceCompaction = false
  );

  SpecialistContextMeasurement MeasureRequest(
    IReadOnlyList<OllamaToolMessage> messages,
    SpecialistToolingProfile toolingProfile,
    IReadOnlyCollection<string> grantedTools,
    bool planRequired,
    int attemptNumber
  );

  Task<LocalActionPlanningResult> PlanAsync(
    Uri baseUri,
    string model,
    SpecialistToolingProfile toolingProfile,
    IReadOnlyList<OllamaToolMessage> messages,
    IReadOnlyCollection<string> grantedTools,
    bool planRequired,
    int attemptNumber,
    bool completionAllowed,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken,
    Func<string, CancellationToken, ValueTask>? onThinkingDelta = null,
    string? requestedEffort = null,
    int? maximumOutputTokens = null,
    ProviderGenerationProfile? generationProfile = null
  );
}

public sealed class LocalActionPlanner : ILocalActionPlanner
{
  public const string PlannerMarker = "SPECIALIST_TOOL_LOOP_V2";
  public const string RequestToolsetTool = "request_toolset";
  public const string ToolCatalogMarker = "HOST_TOOL_CATALOG_V1";
  public const string OutputLimitStage = "local-action-output-limit";
  private const int RetainedToolPairs = 4;

  private const string PlannerPrompt =
    PlannerMarker + "\n"
    + "You are the selected specialist and retain ownership of this task. When another local "
    + "action is necessary, return one or more tool calls, observe their authoritative results, and decide the "
    + "next action yourself. The Host executes tools and enforces deterministic boundaries; "
    + "it does not reinterpret your intent through another model. "
    + "Treat minor spelling and grammar mistakes as recoverable input. When a phrase is "
    + "ambiguous or unfamiliar, use the surrounding requested assets and constraints to choose "
    + "the most conventional coherent interpretation, keep that assumption visible in the final result, "
    + "and continue without inventing unrelated behavior. "
    + "Re-evaluate the remaining work after every authoritative tool result. Reuse completed evidence. Repeat an inspection when testing a distinct hypothesis or checking a changed revision. "
    + "Group independent actions in one native response. Preserve dependent action order; never guess arguments that require an earlier result. Prefer read_files for multiple files, search_text with queries for multiple terms in the same scope, and create_files for independent new files. "
    + ExecutionProgressPolicy.ActionIntroductionGuidance
    + ExecutionProgressPolicy.ImmediateToolGuidance
    + ExecutionProgressPolicy.EarlyWriteGuidance
    + "When the user says to use, reuse, integrate, or inspect an existing file, dependency, or "
    + "asset, inspect it instead of creating or overwriting it. If the stated path does not "
    + "exist, list its parent directory and inspect the actual candidate. Never create a "
    + "duplicate file merely to make a mistaken name true. For a referenced existing folder, "
    + "list the folder and read the relevant implementation files before integration; preserve "
    + "them and use only public names and paths observed in their contents. Review cross-file "
    + "references and every explicit content or behavior constraint before completion. "
    + "A response without a tool call is a completion proposal. Return a concise final response "
    + "without a tool call when the requested work is complete or no safe action remains. "
    + "The Host supplies a compact catalog of available capabilities. Request the smallest set "
    + "of schemas needed through request_toolset before calling an executable tool. A catalog "
    + "entry is discoverable but cannot be called until its schema is granted. Requesting a "
    + "schema performs no workspace action and grants no approval to execute it. "
    + "An execution plan is optional. For a task that benefits from visible multi-step tracking, "
    + "you may request and call create_execution_plan with your own objective, titles, steps, and "
    + "dependencies. For a simple task, continue without a plan. The Host never invents plan steps. "
    + "When genuinely blocked on missing user information, request one atomic batch of 1 to 4 questions through request_user_input. Each question may provide up to 4 predefined options and always permits a custom answer. Wait for the complete batch response before continuing. "
    + "The Host owns approval. Under ask, every mutation waits for approval; under auto, requested in-scope mutations execute after Host validation without a duplicate approval except download_file and download_files, which always require one explicit approval per call. "
    + "web_search finds public links but does not save binary files. When downloads are needed, request download_file or download_files from the Host catalog; do not claim web access is unavailable when web_search is offered. If a download target already exists, the Host asks the user whether to keep or replace it; Autonomous keeps it and reports the replacement URL. "
    + "The application host is Windows. Use list_files to inspect directories; do not use "
    + "Unix commands such as ls, and do not invoke dir through a shell. Shell interpreters "
    + "are intentionally unavailable. "
    + "The trusted workspace is already the project root. Use paths relative to it and "
    + "always use '/' as the path separator in tool arguments; never place an unescaped "
    + "backslash in JSON paths. "
    + "Never prefix a path with the workspace display name or root directory name. Before "
    + "editing, fixing, or updating existing files, inspect their real paths and contents. "
    + "Never use create_file as a substitute for editing an existing file. "
    + "Deletion is available only through delete_paths with an explicit list of existing paths and an explicit recursive flag. "
    + "Never request moving, "
    + "a shell interpreter, command chaining, or access outside the workspace. "
    + "Do not return a prose plan and do not claim execution without an authoritative tool result.";

  private static readonly IReadOnlyList<CanonicalToolDefinition> ToolDefinitions =
    CreateToolDefinitions();

  public static IReadOnlyList<CanonicalToolDefinition> GetToolDefinitions(
    IEnumerable<string> names
  )
  {
    var requested = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
    return ToolDefinitions.Where(tool => requested.Contains(tool.Name))
      .Select(tool => tool.Name is "create_execution_plan" or "revise_execution_plan" or "get_execution_plan"
        ? tool
        : AddPlanStepBinding(tool, required: false))
      .ToArray();
  }

  private static readonly CanonicalToolDefinition RequestToolsetDefinition =
    CreateRequestToolsetDefinition();

  private readonly IOllamaClient _ollamaClient;
  private readonly IToolNameResolver _toolNames;
  private readonly ITokenEstimator _tokenEstimator;
  private readonly ISpecialistToolingProtocol _toolingProtocol;

  public LocalActionPlanner(
    IOllamaClient ollamaClient,
    IToolNameResolver toolNames,
    ITokenEstimator tokenEstimator,
    ISpecialistToolingProtocol toolingProtocol
  )
  {
    _ollamaClient = ollamaClient;
    _toolNames = toolNames;
    _tokenEstimator = tokenEstimator;
    _toolingProtocol = toolingProtocol;
  }

  public CoordinatorContextFit FitToBudget(
    IReadOnlyList<OllamaToolMessage> messages,
    SpecialistToolingProfile toolingProfile,
    IReadOnlyCollection<string> grantedTools,
    string hostStateSummary,
    long maximumInputTokens,
    bool planRequired,
    int attemptNumber,
    bool completionAllowed,
    bool forceCompaction = false
  )
  {
    var before = EstimateRequest(
      messages,
      toolingProfile,
      grantedTools,
      planRequired,
      attemptNumber
    );
    if (before <= maximumInputTokens && !forceCompaction)
    {
      return new CoordinatorContextFit(messages.ToArray(), before, before, false, false, "already-fits");
    }

    var compact = new List<OllamaToolMessage>();
    AddLast(compact, messages, item => item.Role == "system" && item.Content?.StartsWith("APPLICATION_OWNED_PROJECT_CONTEXT", StringComparison.Ordinal) == true);
    AddLast(compact, messages, item => item.Role == "system" && AgenticRouter.Api.Chat.ToolWindowTurn.IsContextMessage(item.Content));
    AddLast(compact, messages, item => item.Role == "user" && item.Content?.StartsWith(ExpertExecutionGuidanceService.GuidanceMarker, StringComparison.Ordinal) != true && !IsControlMessage(item.Content) && !NativeSteeringTurn.IsMessage(item.Content));
    AddLast(compact, messages, item => item.Content?.StartsWith(ExpertExecutionGuidanceService.GuidanceMarker, StringComparison.Ordinal) == true);
    compact.Add(new OllamaToolMessage("system", $"APPLICATION_OWNED_EXECUTION_STATE_V1\n{hostStateSummary}"));

    var retainedAssistantIndexes = messages.Select((item, index) => (item, index))
      .Where(pair => pair.item.Role == "assistant" && pair.item.ToolCalls?.Count > 0)
      .TakeLast(RetainedToolPairs).Select(pair => pair.index).ToArray();
    foreach (var assistantIndex in retainedAssistantIndexes)
    {
      var assistant = messages[assistantIndex];
      compact.Add(assistant with { Thinking = null });
      var ids = assistant.ToolCalls!.Select(call => call.Id).ToHashSet(StringComparer.Ordinal);
      compact.AddRange(messages.Skip(assistantIndex + 1).TakeWhile(item => item.Role != "assistant")
        .Where(item => item.Role == "tool" && ids.Contains(item.ToolCallId)));
    }

    var latestControl = messages.LastOrDefault(item => IsControlMessage(item.Content));
    if (latestControl is not null)
    {
      compact.Add(latestControl);
    }
    AddLast(compact, messages, item => item.Role == "user" && NativeSteeringTurn.IsMessage(item.Content));

    compact = compact.DistinctBy(MessageFingerprint, StringComparer.Ordinal).ToList();
    var after = EstimateRequest(
      compact,
      toolingProfile,
      grantedTools,
      planRequired,
      attemptNumber
    );
    var tooLarge = after > maximumInputTokens;
    var materiallySmaller = after <= before - Math.Max(256, before / 10);
    return new CoordinatorContextFit(
      compact,
      before,
      after,
      true,
      tooLarge,
      tooLarge ? "required-context-item-too-large" : materiallySmaller ? "compacted" : "not-materially-smaller"
    );
  }

  public async Task<LocalActionPlanningResult> PlanAsync(
    Uri baseUri,
    string model,
    SpecialistToolingProfile toolingProfile,
    IReadOnlyList<OllamaToolMessage> messages,
    IReadOnlyCollection<string> grantedTools,
    bool planRequired,
    int attemptNumber,
    bool completionAllowed,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken,
    Func<string, CancellationToken, ValueTask>? onThinkingDelta = null,
    string? requestedEffort = null,
    int? maximumOutputTokens = null,
    ProviderGenerationProfile? generationProfile = null
  )
  {
    var request = CreatePlanningRequest(
      messages,
      toolingProfile,
      grantedTools,
      planRequired,
      attemptNumber
    );
    var availableTools = request.Tools;
    var plannerMessages = request.Messages;
    var response = await _ollamaClient.GenerateToolCallAsync(
      baseUri,
      model,
      plannerMessages,
      availableTools,
      "local-action-planning",
      usageContext,
      cancellationToken,
      onThinkingDelta,
      requestedEffort: requestedEffort,
      generationProfile: maximumOutputTokens is null
        ? generationProfile
        : (generationProfile ?? ProviderGenerationProfiles.Deterministic) with
        {
          MaximumOutputTokens = Math.Min(
            maximumOutputTokens.Value,
            generationProfile?.MaximumOutputTokens ?? maximumOutputTokens.Value
          )
        }
    );
    var canonicalTurn = _toolingProtocol.Normalize(toolingProfile, response);
    var assistantMessage = _toolingProtocol.CreateAssistantMessage(canonicalTurn);

    try
    {
      if (canonicalTurn.ToolCalls.Count == 0)
        return ParseResponse(completionAllowed, response, canonicalTurn, assistantMessage, availableTools);

      var batchId = Guid.NewGuid().ToString("N");
      if (canonicalTurn.ToolCalls.GroupBy(call => call.CallId, StringComparer.Ordinal).Any(group => group.Count() > 1))
        throw new LocalActionException("tool-call-duplicate-id", "The model reused a tool call identifier. No calls from this ambiguous batch were executed; use distinct identifiers.");
      var calls = new List<LocalActionPlanningResult>();
      foreach (var call in canonicalTurn.ToolCalls)
      {
        LocalActionPlanningResult planned;
        try
        {
          planned = ParseResponse(completionAllowed, response, canonicalTurn with { ToolCalls = [call] }, assistantMessage, availableTools);
        }
        catch (LocalActionException failure)
        {
          if (canonicalTurn.ToolCalls.Count == 1) throw;
          planned = new LocalActionPlanningResult(
            new LocalActionProposal(call.Name, call.Arguments, null), assistantMessage, false,
            CallId: call.CallId, ActionIntroduction: canonicalTurn.ActionIntroduction, CallFailure: failure);
        }
        calls.Add(planned with { BatchId = batchId, BatchPosition = calls.Count });
      }
      var batch = new ToolExecutionBatch(batchId, calls);
      return calls[0] with { Batch = batch, ContextResolution = response.ContextResolution, Usage = response.Usage };
    }
    catch (JsonException exception)
    {
      throw new LocalActionException(
        "local-action-planning",
        "The model returned an invalid local action proposal.",
        exception
      );
    }
  }

  private PlanningRequest CreatePlanningRequest(
    IReadOnlyList<OllamaToolMessage> messages,
    SpecialistToolingProfile toolingProfile,
    IReadOnlyCollection<string> grantedTools,
    bool planRequired,
    int attemptNumber
  )
  {
    var scope = ExecutionTurnToolPolicy.Resolve(
      messages.Select(message => (message.Role, message.Content)),
      hasExecutionPlan: !planRequired
    );
    // Auxiliary tool authority comes from the Host grant, not objective text.
    foreach (var tool in new[] { AgenticRouter.Api.Chat.ToolWindowTurn.ToolName, AgenticRouter.Api.Browser.AgentBrowserService.ToolName })
      if (grantedTools.Contains(tool, StringComparer.Ordinal))
        scope = scope with { AvailableTools = scope.AvailableTools.Append(tool).ToArray() };
    var catalogTools = ToolDefinitions.Where(
      tool => scope.Allows(tool.Name)
    ).ToArray();
    var granted = new HashSet<string>(
      grantedTools,
      StringComparer.OrdinalIgnoreCase
    );
    var canonicalTools = new[]
    {
      RequestToolsetDefinition
    }.Concat(
      catalogTools.Where(
        tool => granted.Contains(
          tool.Name
        )
      ).Select(
        tool => !planRequired && tool.Name is not "create_execution_plan" and not "revise_execution_plan" and not "get_execution_plan"
          ? AddPlanStepBinding(tool, required: false)
          : tool
      )
    ).ToArray();
    var availableTools = _toolingProtocol.ToOllamaDefinitions(
      toolingProfile,
      canonicalTools
    );
    var instructionText = PlannerPrompt
      + $"\n{toolingProfile.PromptInstructions}"
      + $"\nHost-owned turn constraints:\n{ExecutionTurnToolPolicy.Describe(scope)}"
      + $"\nNative schemas enabled now: {string.Join(", ", availableTools.Select(tool => tool.Name))}."
      + (
        attemptNumber > 1
          ? $"\nThis is retry attempt {attemptNumber}. The previous response was empty, invalid, "
            + "unavailable, or rejected during action validation. Change strategy: return one valid "
            + "available tool call when another action is necessary, or a final response without a "
            + "tool call when the verified work is complete or no safe action remains. Do not narrate "
            + "or precompose the intended action in reasoning; emit the native call now."
          : string.Empty
      )
      + (!planRequired
        ? "\nAn accepted Host plan exists. stepId is optional metadata for ordinary actions: the Host may bind the sole actionable step, correct a terminal binding when exactly one step is actionable, or execute unbound when no unique association exists."
        : string.Empty);
    var toolCatalogText = $"{ToolCatalogMarker}\n{CreateCompactCatalog(catalogTools)}";
    var prompt = $"{instructionText}\n{toolCatalogText}";
    var systemPrompt = string.Join(
      "\n\n",
      new[]
      {
        prompt
      }.Concat(
        messages.Where(
          message => string.Equals(
            message.Role,
            "system",
            StringComparison.Ordinal
          ) && !string.IsNullOrWhiteSpace(
            message.Content
          )
        ).Select(
          message => message.Content!
        )
      )
    );
    var plannerMessages = new[]
    {
      new OllamaToolMessage(
        "system",
        systemPrompt
      )
    }.Concat(
      messages.Where(
        message => !string.Equals(
          message.Role,
          "system",
          StringComparison.Ordinal
        )
      ).Select(
        message => message.Thinking is null
          ? message
          : message with
          {
            Thinking = null
          }
      )
    ).ToArray();
    return new PlanningRequest(
      plannerMessages,
      availableTools,
      instructionText,
      toolCatalogText
    );
  }

  private long EstimateRequest(
    IReadOnlyList<OllamaToolMessage> messages,
    SpecialistToolingProfile toolingProfile,
    IReadOnlyCollection<string> grantedTools,
    bool planRequired,
    int attemptNumber
  )
  {
    var request = CreatePlanningRequest(
      messages,
      toolingProfile,
      grantedTools,
      planRequired,
      attemptNumber
    );
    return _tokenEstimator.EstimateToolMessages(request.Messages)
      + _tokenEstimator.EstimateText(JsonSerializer.Serialize(request.Tools));
  }

  public SpecialistContextMeasurement MeasureRequest(
    IReadOnlyList<OllamaToolMessage> messages,
    SpecialistToolingProfile toolingProfile,
    IReadOnlyCollection<string> grantedTools,
    bool planRequired,
    int attemptNumber
  )
  {
    var request = CreatePlanningRequest(
      messages,
      toolingProfile,
      grantedTools,
      planRequired,
      attemptNumber
    );
    var total = _tokenEstimator.EstimateToolMessages(request.Messages)
      + _tokenEstimator.EstimateText(JsonSerializer.Serialize(request.Tools));
    var sourceMessages = request.Messages.Skip(1).ToArray();
    var project = sourceMessages.Where(
      message => message.Role == "system"
        && message.Content?.StartsWith(
          "APPLICATION_OWNED_PROJECT_CONTEXT",
          StringComparison.Ordinal
        ) == true
    ).Sum(
      message => _tokenEstimator.EstimateText(message.Content)
    );
    var host = sourceMessages.Where(
      message => message.Role == "tool" || IsControlMessage(message.Content)
    ).Sum(
      message => _tokenEstimator.EstimateText(message.Content)
        + _tokenEstimator.EstimateText(message.ToolName)
        + _tokenEstimator.EstimateText(message.ToolCallId)
        + (message.ToolCalls?.Sum(
          call => _tokenEstimator.EstimateText(call.Name)
            + _tokenEstimator.EstimateText(call.Arguments.GetRawText())
        ) ?? 0)
    );
    var conversation = sourceMessages.Where(
      message => message.Role != "system"
        && message.Role != "tool"
        && !IsControlMessage(message.Content)
    ).Sum(
      message => _tokenEstimator.EstimateText(message.Content)
        + (message.ToolCalls?.Sum(
          call => _tokenEstimator.EstimateText(call.Name)
            + _tokenEstimator.EstimateText(call.Arguments.GetRawText())
        ) ?? 0)
    );
    var currentUser = sourceMessages.LastOrDefault(
      message => message.Role == "user" && !IsControlMessage(message.Content)
    );
    var requestTool = request.Tools.First(
      tool => tool.Name == RequestToolsetTool
    );
    var discovery = _tokenEstimator.EstimateText(request.ToolCatalogText)
      + EstimateToolDefinition(requestTool);
    var grantedSchemas = request.Tools.Where(
      tool => tool.Name != RequestToolsetTool
    ).Sum(
      EstimateToolDefinition
    );
    var additionalSystem = sourceMessages.Where(
      message => message.Role == "system"
        && message.Content?.StartsWith(
          "APPLICATION_OWNED_PROJECT_CONTEXT",
          StringComparison.Ordinal
        ) != true
        && !IsControlMessage(message.Content)
    ).Sum(
      message => _tokenEstimator.EstimateText(message.Content)
    );
    var system = _tokenEstimator.EstimateText(request.InstructionText)
      + additionalSystem;
    var categorized = conversation + system + project + discovery + grantedSchemas + host;
    return new SpecialistContextMeasurement(
      conversation,
      system,
      _tokenEstimator.EstimateText(currentUser?.Content),
      project,
      discovery,
      grantedSchemas,
      host,
      Math.Max(0, total - categorized),
      total,
      request.Messages.Count,
      0,
      messages.Count(message => message.Role == "tool") > 1
        || messages.Count(message => message.Role == "user" && !IsControlMessage(message.Content)) > 1,
      "conservative-char-v1"
    );
  }

  private long EstimateToolDefinition(
    OllamaToolDefinition tool
  )
  {
    return _tokenEstimator.EstimateText(tool.Name)
      + _tokenEstimator.EstimateText(tool.Description)
      + _tokenEstimator.EstimateText(tool.Parameters.GetRawText());
  }

  private static void AddLast(
    List<OllamaToolMessage> target,
    IReadOnlyList<OllamaToolMessage> messages,
    Func<OllamaToolMessage, bool> predicate
  )
  {
    var item = messages.LastOrDefault(predicate);
    if (item is not null) target.Add(item);
  }

  private static bool IsControlMessage(string? content)
  {
    return content?.StartsWith("LOCAL_ACTION_RESULT", StringComparison.Ordinal) == true
      || content?.StartsWith("STRUCTURED_ACTION_CORRECTION", StringComparison.Ordinal) == true
      || content?.StartsWith("LOCAL_ACTION_PLANNING_CORRECTION", StringComparison.Ordinal) == true
      || content?.StartsWith("TOOL_PROTOCOL_CORRECTION", StringComparison.Ordinal) == true
      || content?.StartsWith("LOCAL_ACTION_CORRECTION", StringComparison.Ordinal) == true
      || content?.StartsWith("HOST_REVIEW_EVIDENCE_REJECTED", StringComparison.Ordinal) == true
      || content?.StartsWith("PLAN_ACTION_NOT_BOUND", StringComparison.Ordinal) == true
      || content?.StartsWith("EXECUTION_COMPLETION_REJECTED", StringComparison.Ordinal) == true
      || content?.StartsWith("COMPLETION_REJECTED", StringComparison.Ordinal) == true
      || content?.StartsWith("HOST_COMPLETION_FACTS", StringComparison.Ordinal) == true
      || content?.StartsWith("RECOVERY_", StringComparison.Ordinal) == true
      || content?.StartsWith("RESIDENT_", StringComparison.Ordinal) == true
      || content?.StartsWith("AUTHORITATIVE_EXECUTION_SESSION_FACTS", StringComparison.Ordinal) == true;
  }

  private static string MessageFingerprint(OllamaToolMessage message)
  {
    return $"{message.Role}:{message.ToolCallId}:{message.ToolName}:{message.Content}:{string.Join(",", message.ToolCalls?.Select(call => call.Id) ?? [])}";
  }

  private sealed record PlanningRequest(
    IReadOnlyList<OllamaToolMessage> Messages,
    IReadOnlyList<OllamaToolDefinition> Tools,
    string InstructionText,
    string ToolCatalogText
  );

  private LocalActionPlanningResult ParseResponse(
    bool completionAllowed,
    OllamaToolResponse response,
    CanonicalSpecialistTurn canonicalTurn,
    OllamaToolMessage assistantMessage,
    IReadOnlyList<OllamaToolDefinition> availableTools
  )
  {
    if (
      canonicalTurn.ToolCalls.Count == 0
      && ExhaustedOutputLimit(response)
    )
    {
      var outputLimit = response.ContextResolution!.OutputTokenLimit;
      throw new LocalActionException(
        OutputLimitStage,
        $"The model exhausted the configured {outputLimit}-token output limit before emitting a valid native tool call or final response.",
        new JsonException(ExecutionProgressPolicy.Correction(
          availableTools.Any(tool => tool.Name == "create_file"), outputLimit))
      );
    }

    try
    {
      if (canonicalTurn.ToolCalls.Count == 0)
      {
        if (
          completionAllowed
          && canonicalTurn.Completion is not null
        )
        {
          return new LocalActionPlanningResult(
            null,
            assistantMessage,
            false,
            ContextResolution: response.ContextResolution,
            CallId: null,
            Usage: response.Usage
          );
        }

        throw new JsonException(
          canonicalTurn.Completion is null
            ? "The coordinator returned neither a native tool call nor a usable final response."
            : "The specialist proposed completion before the Host verified the required effects. "
              + "It must call one available tool that materially advances the objective."
        );
      }

      var call = canonicalTurn.ToolCalls[0];
      var tool = call.Name;

      if (string.IsNullOrWhiteSpace(
        tool
      ))
      {
        throw new JsonException(
          "The planner tool name cannot be empty."
        );
      }

      var resolution = _toolNames.Resolve(
        tool,
        availableTools.Select(
          available => available.Name
        )
      );

      if (call.Arguments.ValueKind != JsonValueKind.Object)
      {
        throw new JsonException(
          "Native tool-call arguments must be a JSON object."
        );
      }

      var planStepId = call.Arguments.TryGetProperty(
        "stepId",
        out var stepIdElement
      ) && stepIdElement.ValueKind == JsonValueKind.String
        ? stepIdElement.GetString()
        : null;
      var actionArguments = RemoveProperty(
        call.Arguments,
        "stepId"
      );

      return new LocalActionPlanningResult(
        new LocalActionProposal(
          resolution.CanonicalName,
          actionArguments,
          null,
          resolution.OriginalName,
          resolution.Source,
          planStepId
        ),
        assistantMessage,
        false,
        response.ContextResolution,
        call.CallId,
        response.Usage,
        canonicalTurn.ActionIntroduction
      );
    }
    catch (JsonException exception)
    {
      throw new LocalActionException(
        "local-action-planning",
        "The model returned an invalid local action proposal.",
        exception
      );
    }
  }

  private static bool ExhaustedOutputLimit(OllamaToolResponse response)
  {
    return response.ContextResolution is
    {
      OutputTokenLimit: > 0
    } resolution
      && response.Usage is
      {
        OutputTokens: > 0
      } usage
      && usage.OutputTokens >= resolution.OutputTokenLimit;
  }

  private static IReadOnlyList<CanonicalToolDefinition> CreateToolDefinitions()
  {
    return
    [
      Tool(
        "create_execution_plan",
        "Optionally propose a visible bounded checklist for a multi-step task.",
        PlanProperties(),
        [
          "objective",
          "steps"
        ]
      ),
      Tool(
        "revise_execution_plan",
        "Revise only remaining plan steps while preserving completed or failed steps.",
        PlanProperties(),
        [
          "objective",
          "steps"
        ]
      ),
      Tool(
        "get_execution_plan",
        "Read the current authoritative Host plan when an explicit full snapshot is required.",
        new
        {
        },
        []
      ),
      UserInputProtocol.ToolDefinition,
      Tool(
        "list_files",
        "List bounded entries inside the trusted workspace.",
        new
        {
          path = StringProperty(),
          recursive = BooleanProperty()
        },
        ["path"]
      ),
      Tool(
        "read_file",
        HostFileReadPolicy.Guidance + " Read a text file or an explicit byte range inside the trusted workspace.",
        new
        {
          path = StringProperty(),
          offsetBytes = new { type = "integer", minimum = 0 },
          lengthBytes = new { type = "integer", minimum = 1, maximum = HostFileReadPolicy.MaximumReadBytes }
        },
        ["path"]
      ),
      Tool(
        "read_files",
        HostFileReadPolicy.Guidance + " Supply files in priority order; contents are identified by path.",
        new
        {
          files = new
          {
            type = "array", minItems = 1, maxItems = HostFileReadPolicy.MaximumBatchFiles,
            items = new
            {
              type = "object",
              properties = new
              {
                path = StringProperty(),
                offsetBytes = new { type = "integer", minimum = 0 },
                lengthBytes = new { type = "integer", minimum = 1, maximum = HostFileReadPolicy.MaximumReadBytes }
              },
              required = new[] { "path" }
            }
          }
        },
        ["files"]
      ),
      Tool(
        "get_file_info",
        "Get bounded file or directory metadata.",
        new
        {
          path = StringProperty()
        },
        ["path"]
      ),
      Tool(
        "search_text",
        "Search text internally. Supply query for one term or queries for several independent terms in one pass. If the result returns a continuation, repeat the scope and terms with its startAtPath and startAtLine.",
        new
        {
          path = StringProperty(),
          query = StringProperty(),
          queries = new { type = "array", items = StringProperty() },
          startAtPath = StringProperty(),
          startAtLine = new { type = "integer", minimum = 1 }
        },
        ["path"]
      ),
      DiagnosticTraceCapability.ToolDefinition,
      WebSearchCapability.ToolDefinition,
      AgenticRouter.Api.Chat.ToolWindowTurn.Definition,
      AgenticRouter.Api.Browser.AgentBrowserService.Definition,
      Tool(
        "create_file",
        "Create a new UTF-8 text file.",
        new
        {
          path = StringProperty(),
          content = StringProperty()
        },
        ["path", "content"]
      ),
      Tool(
        "create_files",
        "Create between 1 and 50 new UTF-8 text files as one Host-validated batch. Required parent directories are created automatically. Every target must be new; the Host verifies every result and rolls back files created by a failed batch.",
        new
        {
          files = FileCreationArrayProperty()
        },
        ["files"]
      ),
      Tool(
        "download_file",
        "Download one HTTPS URL resolving to a public IPv4 address to a binary file in the trusted workspace. The Host shows URL and destination for explicit approval. For an existing file, the user chooses keep or replace; Autonomous keeps it and reports the source URL.",
        new
        {
          url = StringProperty(),
          path = StringProperty()
        },
        ["url", "path"]
      ),
      Tool(
        "download_files",
        "Download up to 50 HTTPS URLs resolving to public IPv4 addresses to files in the trusted workspace, with a combined 1 GiB limit. One explicit approval shows every URL, destination, and existing-file choice. Completed files are kept and failures are reported per item.",
        new
        {
          files = new
          {
            type = "array",
            minItems = 1,
            maxItems = 50,
            items = new
            {
              type = "object",
              properties = new
              {
                url = StringProperty(),
                path = StringProperty()
              },
              required = new[] { "url", "path" },
              additionalProperties = false
            }
          }
        },
        ["files"]
      ),
      Tool(
        "write_file",
        "Replace an existing UTF-8 text file.",
        new
        {
          path = StringProperty(),
          content = StringProperty()
        },
        ["path", "content"]
      ),
      Tool(
        "replace_text",
        "Replace exact text in an existing file.",
        new
        {
          path = StringProperty(),
          oldText = StringProperty(),
          newText = StringProperty(),
          replaceAll = BooleanProperty()
        },
        ["path", "oldText", "newText"]
      ),
      Tool(
        "apply_patch",
        "Apply bounded exact search and replacement blocks to one file.",
        new
        {
          path = StringProperty(),
          replacements = new
          {
            type = "array",
            items = new
            {
              type = "object",
              properties = new
              {
                oldText = StringProperty(),
                newText = StringProperty()
              },
              required = new[]
              {
                "oldText",
                "newText"
              },
              additionalProperties = false
            }
          }
        },
        ["path", "replacements"]
      ),
      Tool(
        "delete_paths",
        "Delete an explicit bounded list of existing files or directories. Recursive directory deletion requires recursive=true. The Host validates, snapshots, executes, and verifies every path.",
        new
        {
          paths = StringArrayProperty(),
          recursive = BooleanProperty()
        },
        ["paths", "recursive"]
      ),
      Tool(
        "rename_path",
        "Rename one previously inspected file inside the trusted workspace. The Host verifies the destination hash and detects an already-completed rename.",
        new
        {
          sourcePath = StringProperty(),
          destinationPath = StringProperty()
        },
        ["sourcePath", "destinationPath"]
      ),
      Tool(
        "create_directory",
        "Create one directory inside the trusted workspace.",
        new
        {
          path = StringProperty()
        },
        ["path"]
      ),
      Tool(
        "run_process",
        "Run one structured executable and argument list without a shell only when process execution materially advances or validates the requested goal.",
        new
        {
          executable = StringProperty(),
          arguments = new
          {
            type = "array",
            items = StringProperty()
          },
          workingDirectory = StringProperty(),
          timeoutSeconds = new
          {
            type = "integer"
          }
        },
        ["executable", "arguments", "workingDirectory"]
      ),
      Tool(
        "run_validation_profile",
        "Run the already saved active validation profile.",
        new
        {
        },
        []
      ),
      Tool(
        "git_status",
        "Refresh structured Git status for the trusted repository.",
        new
        {
        },
        []
      ),
      Tool(
        "git_diff",
        "Read bounded authoritative Git diffs for explicit repository paths.",
        new
        {
          paths = StringArrayProperty(),
          staged = BooleanProperty()
        },
        ["paths"]
      ),
      Tool(
        "git_log",
        "Read a bounded structured Git log.",
        new
        {
          maxEntries = new
          {
            type = "integer"
          }
        },
        []
      ),
      Tool(
        "git_show_commit",
        "Read one structured Git commit.",
        new
        {
          commit = StringProperty()
        },
        ["commit"]
      ),
      Tool(
        "git_stage_files",
        "Stage only explicit repository-relative files after user approval.",
        new
        {
          paths = StringArrayProperty()
        },
        ["paths"]
      ),
      Tool(
        "git_unstage_files",
        "Unstage only explicit repository-relative files after user approval.",
        new
        {
          paths = StringArrayProperty()
        },
        ["paths"]
      ),
      Tool(
        "git_create_commit",
        "Create one commit from the exact approved staged set.",
        new
        {
          message = StringProperty(),
          commitWithoutValidation = BooleanProperty()
        },
        ["message"]
      ),
      Tool(
        "git_create_annotated_tag",
        "Create one annotated tag on the delivery commit.",
        new
        {
          tag = StringProperty(),
          annotation = StringProperty()
        },
        [
          "tag",
          "annotation"
        ]
      ),
      Tool(
        "git_push_current_branch",
        "Push only the current branch to its existing upstream after guarded preflight.",
        new
        {
        },
        []
      ),
      Tool(
        "git_push_tag",
        "Push only the exact annotated tag created for this delivery.",
        new
        {
        },
        []
      )
    ];
  }

  private static JsonElement RemoveProperty(
    JsonElement arguments,
    string propertyName
  )
  {
    if (!arguments.TryGetProperty(propertyName, out _))
    {
      return arguments.Clone();
    }
    var value = JsonNode.Parse(
      arguments.GetRawText()
    )!.AsObject();
    value.Remove(
      propertyName
    );
    return JsonSerializer.SerializeToElement(
      value
    );
  }

  private static CanonicalToolDefinition CreateRequestToolsetDefinition()
  {
    return Tool(
      RequestToolsetTool,
      "Request the smallest set of Host tools needed to continue the current objective. This enables schemas but performs no workspace action.",
      new
      {
        tools = new
        {
          type = "array",
          minItems = 1,
          maxItems = 8,
          uniqueItems = true,
          items = StringProperty()
        },
        reason = StringProperty()
      },
      ["tools"]
    );
  }

  private static CanonicalToolDefinition AddPlanStepBinding(
    CanonicalToolDefinition definition,
    bool required = false
  )
  {
    var parameters = JsonNode.Parse(
      definition.Parameters.GetRawText()
    )!.AsObject();
    parameters["properties"]!.AsObject()["stepId"] = new JsonObject
    {
      ["type"] = "string",
      ["description"] = required
        ? "Top-level tool input property containing the exact Host-owned ID of the accepted plan step this action advances. Never place stepId inside a nested array item or object."
        : "Optional top-level Host plan-step association. The Host may bind, correct, or leave the action unbound without changing authorization or blocking an otherwise valid ordinary action."
    };
    if (required)
    {
      parameters["required"]!.AsArray().Add(
        "stepId"
      );
    }
    return definition with
    {
      Parameters = JsonSerializer.SerializeToElement(
        parameters
      )
    };
  }

  private static string CreateCompactCatalog(
    IReadOnlyList<CanonicalToolDefinition> tools
  )
  {
    return string.Join(
      "\n",
      tools.Select(
        tool => $"{tool.Name}({string.Join(", ", tool.Parameters.GetProperty("properties").EnumerateObject().Select(property => property.Name))}) - {CompactDescription(tool.Description)}"
      )
    );
  }

  private static string CompactDescription(string description)
  {
    var sentenceEnd = description.IndexOf(
      '.',
      StringComparison.Ordinal
    );
    var compact = sentenceEnd >= 0
      ? description[..sentenceEnd]
      : description;
    return compact.Length <= 140
      ? compact
      : compact[..140];
  }

  private static CanonicalToolDefinition Tool(
    string name,
    string description,
    object properties,
    IReadOnlyList<string> required
  )
  {
    return new CanonicalToolDefinition(
      name,
      description,
      JsonSerializer.SerializeToElement(
        new
        {
          type = "object",
          properties,
          required,
          additionalProperties = false
        }
      )
    );
  }

  private static object StringProperty()
  {
    return new
    {
      type = "string"
    };
  }

  private static object BooleanProperty()
  {
    return new
    {
      type = "boolean"
    };
  }

  private static object StringArrayProperty()
  {
    return new
    {
      type = "array",
      minItems = 1,
      maxItems = 100,
      items = StringProperty()
    };
  }

  private static object FileCreationArrayProperty()
  {
    return new
    {
      type = "array",
      minItems = 1,
      maxItems = 50,
      items = new
      {
        type = "object",
        properties = new
        {
          path = StringProperty(),
          content = StringProperty()
        },
        required = new[]
        {
          "path",
          "content"
        },
        additionalProperties = false
      }
    };
  }

  private static object PlanProperties()
  {
    return new
    {
      objective = PlanStringProperty(
        ProjectAwarenessSettings.MaximumPlanObjectiveCharacters,
        "Short textual objective."
      ),
      steps = new
      {
        type = "array",
        minItems = 1,
        maxItems = ProjectAwarenessSettings.MaximumPlanSteps,
        items = new
        {
          type = "object",
          properties = new
          {
            title = PlanStringProperty(
              ProjectAwarenessSettings.MaximumPlanStepTitleCharacters,
              "Short single-line description only; do not include commands, code, or executable content."
            ),
            dependsOn = new
            {
              type = "array",
              maxItems = ProjectAwarenessSettings.MaximumPlanSteps,
              uniqueItems = true,
              items = new
              {
                type = "integer",
                minimum = 1
              },
              description = "Optional one-based indexes of earlier proposed steps that must complete first."
            }
          },
          required = new[]
          {
            "title"
          },
          additionalProperties = false
        }
      }
    };
  }

  private static object PlanStringProperty(
    int maximumLength,
    string description
  )
  {
    return new
    {
      type = "string",
      minLength = 1,
      maxLength = maximumLength,
      description
    };
  }

}

public sealed record LocalActionPlanningResult(
  LocalActionProposal? Proposal,
  OllamaToolMessage AssistantMessage,
  bool ExplicitNoAction,
  OllamaContextResolution? ContextResolution = null,
  string? CallId = null,
  ProviderTokenUsage? Usage = null,
  string? ActionIntroduction = null,
  ToolExecutionBatch? Batch = null,
  string? BatchId = null,
  int BatchPosition = 0,
  LocalActionException? CallFailure = null
);
