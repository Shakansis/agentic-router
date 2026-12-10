using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgenticRouter.Api.Execution;

public sealed record ExecutionTurnToolScope(
  IReadOnlyList<string> AvailableTools,
  bool ProcessExecutionAllowed,
  bool ManualValidationRequested,
  bool ValidationProfileAvailable,
  bool GitToolsAvailable,
  bool DirectoryCreationAvailable,
  bool DeletionAvailable,
  bool HasExecutionPlan = false,
  bool DisableInferenceTools = false
)
{
  public bool Allows(string canonicalTool)
  {
    return AvailableTools.Contains(
      canonicalTool,
      StringComparer.OrdinalIgnoreCase
    );
  }

  public ExecutionTurnToolScope WithPlanState(bool hasExecutionPlan)
  {
    var tools = AvailableTools.Where(
      tool => tool is not "create_execution_plan"
        and not "revise_execution_plan"
        and not "get_execution_plan"
    ).ToList();
    tools.Add(
      hasExecutionPlan
        ? "revise_execution_plan"
        : "create_execution_plan"
    );
    if (hasExecutionPlan)
    {
      tools.Add("get_execution_plan");
    }
    return this with
    {
      AvailableTools = tools,
      HasExecutionPlan = hasExecutionPlan
    };
  }
}

public static class ExecutionTurnToolPolicy
{
  private static readonly string[] CoreTools =
  [
    "list_files",
    "read_file",
    "read_files",
    "get_file_info",
    "search_text",
    UserInputProtocol.ToolName,
    "create_file",
    "create_files",
    "download_file",
    "download_files",
    "write_file",
    "replace_text",
    "apply_patch",
    "rename_path"
  ];

  private static readonly string[] GitTools =
  [
    "git_status",
    "git_diff",
    "git_log",
    "git_show_commit",
    "git_stage_files",
    "git_unstage_files",
    "git_create_commit",
    "git_create_annotated_tag",
    "git_push_current_branch",
    "git_push_tag"
  ];

  public static ExecutionTurnToolScope Resolve(
    string objective,
    bool validationProfileAvailable,
    bool webSearchAvailable = false,
    bool diagnosticTraceAvailable = false,
    bool hasExecutionPlan = false
  )
  {
    var normalized = Normalize(objective);
    var manualValidation = ContainsAny(
      normalized,
      "manual test",
      "test manually",
      "test it manually",
      "will test manually",
      "will test it manually",
      "i will test",
      "eu vou testar",
      "vou testar manualmente",
      "teste manual",
      "testar manualmente"
    );
    var processDenied = manualValidation || ContainsAny(
      normalized,
      "do not execute",
      "does not execute",
      "does not executes",
      "don't execute",
      "do not run",
      "don't run",
      "no execution",
      "without executing",
      "without running",
      "nao execute",
      "nao executar",
      "nao rode",
      "nao rodar",
      "sem executar",
      "sem rodar",
      "no node",
      "do not use node",
      "does not use node",
      "nao use node",
      "sem node"
    );
    var processAllowed = !processDenied;
    const bool gitToolsAvailable = true;
    const bool directoryCreationAvailable = true;
    const bool deletionAvailable = true;

    var tools = new List<string>(CoreTools);
    tools.Add(
      hasExecutionPlan
        ? "revise_execution_plan"
        : "create_execution_plan"
    );
    if (hasExecutionPlan) tools.Add("get_execution_plan");
    if (deletionAvailable) tools.Add("delete_paths");
    if (directoryCreationAvailable) tools.Add("create_directory");
    if (processAllowed) tools.Add("run_process");
    if (validationProfileAvailable && !manualValidation)
    {
      tools.Add("run_validation_profile");
    }
    if (gitToolsAvailable) tools.AddRange(GitTools);
    if (webSearchAvailable) tools.Add(WebSearchCapability.ToolName);
    if (diagnosticTraceAvailable) tools.Add(DiagnosticTraceCapability.ToolName);

    return new ExecutionTurnToolScope(
      tools,
      processAllowed,
      manualValidation,
      validationProfileAvailable,
      gitToolsAvailable,
      directoryCreationAvailable,
      deletionAvailable,
      hasExecutionPlan
    );
  }

  public static ExecutionTurnToolScope Resolve(
    IEnumerable<(string Role, string? Content)> messages,
    bool hasExecutionPlan = false
  )
  {
    var materialized = messages.ToArray();
    var objective = materialized.LastOrDefault(
      message => string.Equals(message.Role, "user", StringComparison.Ordinal)
        && !IsControlMessage(message.Content)
    ).Content ?? string.Empty;
    var projectContext = materialized.LastOrDefault(
      message => string.Equals(message.Role, "system", StringComparison.Ordinal)
        && message.Content?.StartsWith(
          "APPLICATION_OWNED_PROJECT_CONTEXT",
          StringComparison.Ordinal
        ) == true
    ).Content;
    var validationProfileAvailable = projectContext?.Contains(
      "Validation profile: configured",
      StringComparison.Ordinal
    ) == true;
    return Resolve(
      objective,
      validationProfileAvailable,
      hasExecutionPlan: hasExecutionPlan
    );
  }

  public static string Describe(ExecutionTurnToolScope scope)
  {
    var process = scope.ProcessExecutionAllowed
      ? "Structured process execution is available but optional. Availability does not mean the user requested it; propose run_process only when execution materially fulfills or validates the request."
      : "Process execution is not allowed for this turn; run_process is unavailable.";
    var validation = scope.ManualValidationRequested
      ? "The user reserved validation for manual testing; do not run a server, Node, build, test, or validation process."
      : scope.ValidationProfileAvailable
        ? "A Host validation profile is available through run_validation_profile."
        : "No Host validation profile is configured; do not invent validation commands or a development server.";
    return $"{process}\n{validation}\n"
      + (scope.HasExecutionPlan
        ? "An accepted Host plan exists; revise_execution_plan and get_execution_plan are available, while create_execution_plan is not. "
        : "No Host plan exists; create_execution_plan is available, while revise_execution_plan and get_execution_plan are not. ")
      + "Only tools offered by the Host in the current request are valid. "
      + "The approval selector is authoritative: ask requires approval before every mutation; auto executes a requested in-scope mutation after Host validation without a duplicate prompt, except downloads always need one explicit approval per call. "
      + "create_file and create_files create required parent directories, so do not create a directory solely as a file parent. "
      + "Use create_files for two or more independent new text files so the Host can validate and apply the batch as one action. "
      + "web_search finds links; download_file and download_files save public HTTPS files after explicit approval. Existing destinations require a keep-or-replace choice; Autonomous keeps them and reports their source URLs.";
  }

  public static bool RequestsWorkspaceValidation(string objective, bool browserOnly = false)
  {
    var normalized = Normalize(objective);
    if (Resolve(objective, false).ManualValidationRequested) return false;
    normalized = Regex.Replace(normalized, @"\b(?:do\s+not|don't|never|nao|sem)\b[^.,!?;\r\n]*", string.Empty, RegexOptions.CultureInvariant);
    // Validation is a requested operation, not a substring in "test the fields",
    // a model-authored plan, "contest", or ordinary page content.
    if (Regex.IsMatch(normalized,
      @"\b(?:run_validation_profile|dotnet\s+(?:test|build)|npm\s+(?:test|run\s+build)|pytest|cargo\s+(?:test|build))\b",
      RegexOptions.CultureInvariant)) return true;
    // In a browser-only turn, unqualified "run tests" belongs to the page.
    // Workspace validation must name that domain or an explicit build/test command.
    if (browserOnly && !Regex.IsMatch(normalized,
      @"\b(?:workspace|project|projeto|repositorio|repository|validation\s+profile|perfil\s+de\s+validacao)\b",
      RegexOptions.CultureInvariant)) return false;
    return Regex.IsMatch(normalized,
      @"\b(?:run|execute|rode|rodar|executar|faca)\s+(?:(?:the|os|um|uma|o|a)\s+)?(?:tests?|testes|build|compilacao|validation\s+profile|perfil\s+de\s+validacao|validacao\s+(?:do|de)\s+(?:workspace|projeto|repositorio))\b|\b(?:validate|validar|valide|test|teste|compile|compilar)\s+(?:(?:the|o|a|este|esse|this)\s+)?(?:workspace|project|projeto|repositorio|repository)\b",
      RegexOptions.CultureInvariant);
  }

  internal static bool RequestsWorkspaceMutation(string objective, bool ignoreRetrospectiveQuestions = false)
  {
    var affirmative = Regex.Replace(objective, @"\b(?:do\s+not|don't|never|without|n[aã]o)\b[^.!?;\r\n]*",
      string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    if (ignoreRetrospectiveQuestions)
      // A question about a past change can use the same verbs as a new work request.
      affirmative = Regex.Replace(affirmative,
        @"(?<prefix>(?:^|(?<=[.!?;\r\n]))\s*(?:was|were|has|have|what|which|when|who)\b[^,;.!?\r\n]*?)\b(?:created|edited|updated|changed|fixed|deleted|removed|modified|implemented|altered)\b(?=[^,;.!?\r\n]*\?)",
        "${prefix}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    return Regex.IsMatch(affirmative,
      @"\b(?:implement(?:s|ed|ing|ation)?|chang(?:e|es|ed|ing)|edit(?:s|ed|ing)?|updat(?:e|es|ed|ing)|fix(?:es|ed|ing)?|creat(?:e|es|ed|ing)|delet(?:e|es|ed|ing)|remov(?:e|es|ed|ing)|modif(?:y|ies|ied|ying|ication)|alter(?:s|ed|ing)?|corrig\w*|criar|cri(?:e|a|em|ando)|exclu\w*|apag\w*|adicion\w*)\b",
      RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  }

  private static bool IsControlMessage(string? content)
  {
    if (string.IsNullOrWhiteSpace(content)) return true;
    return content.StartsWith("LOCAL_ACTION_", StringComparison.Ordinal)
      || content.StartsWith("STRUCTURED_ACTION_", StringComparison.Ordinal)
      || content.StartsWith("TOOL_PROTOCOL_", StringComparison.Ordinal)
      || content.StartsWith("EXECUTION_", StringComparison.Ordinal)
      || content.StartsWith("COMPLETION_", StringComparison.Ordinal)
      || content.StartsWith("RECOVERY_", StringComparison.Ordinal)
      || content.StartsWith("RESIDENT_STRATEGY_", StringComparison.Ordinal)
      || content.StartsWith(
        ExpertExecutionGuidanceService.GuidanceMarker,
        StringComparison.Ordinal
      );
  }

  private static bool ContainsAny(string value, params string[] fragments)
  {
    return fragments.Any(fragment => value.Contains(fragment, StringComparison.Ordinal));
  }

  private static string Normalize(string value)
  {
    var decomposed = value.Normalize(NormalizationForm.FormD);
    var builder = new StringBuilder(decomposed.Length);
    foreach (var character in decomposed)
    {
      if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
      {
        builder.Append(char.ToLowerInvariant(character));
      }
    }
    return builder.ToString().Normalize(NormalizationForm.FormC);
  }
}
