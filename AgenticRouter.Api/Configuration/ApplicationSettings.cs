namespace AgenticRouter.Api.Configuration;

public sealed record ApplicationSettings
{
  public int SchemaVersion { get; init; } = 1;

  public string OllamaUrl { get; init; } = "http://localhost:11434";

  public string StrataUrl { get; init; } = "";

  public string StrataCliPath { get; init; } = "";

  public string StrataInstallDirectory { get; init; } = "";

  public string SeppiaUrl { get; init; } = "";

  public int? SeppiaContextTokens { get; init; }

  public SeppiaManagedSettings? SeppiaManaged { get; init; }

  public string RouterModel { get; init; } = "none";

  public string RouterGpu { get; init; } = "default";

  public string ActionModel { get; init; } = "none";

  public string ActionGpu { get; init; } = "default";

  public string CoordinatorModel { get; init; } = "configure-model";

  public string CoordinatorGpu { get; init; } = "default";

  public string DefaultModel { get; init; } = "configure-model";

  public string DefaultGpu { get; init; } = "auto";

  public string SupervisorModel { get; init; } = SupervisorModelSelection.SameAsWorker;

  public bool ShowTechnicalDetails { get; init; }

  public Dictionary<string, string> ModelGpuAffinities { get; init; } = [];

  public string? TrustedWorkspacePath { get; init; }

  public Dictionary<string, IntentionSettings> Intentions { get; init; } = [];

  public Dictionary<string, InferenceProfileSettings> InferenceProfiles { get; init; } =
    InferenceProfileDefaults.Create();

  public ContextSettings Context { get; init; } = new();

  public RuntimeSettings Runtime { get; init; } = new();

  public OllamaRuntimeSettings OllamaRuntime { get; init; } = new();

  public ExecutionSettings Execution { get; init; } = new();

  public ProjectAwarenessSettings ProjectAwareness { get; init; } = new();

  public ValidationProfileSettings? ValidationProfile { get; init; }

  public SessionHistorySettings SessionHistory { get; init; } = new();

  public GitDeliverySettings GitDelivery { get; init; } = new();

  public UsageSettings Usage { get; init; } = new();

  public IncidentJournalSettings Incidents { get; init; } = new();

  public CloudProvidersSettings CloudProviders { get; init; } = new();

  public WebSearchSettings WebSearch { get; init; } = new();

  public KnowledgeProvidersSettings KnowledgeProviders { get; init; } = new();

  public ModelOrganizationSettings ModelOrganization { get; init; } = new();

  public OnboardingSettings Onboarding { get; init; } = new();
}

public static class SupervisorModelSelection
{
  public const string SameAsWorker = "same-as-worker";
}

public static class ModelGpuAffinitySelection
{
  public const string Auto = "auto";
  public const string DevicePrefix = "device:";

  public static string ForDevice(string deviceId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
    return DevicePrefix + deviceId.Trim();
  }

  public static bool TryGetDeviceId(
    string? affinity,
    out string deviceId
  )
  {
    deviceId = string.Empty;
    if (
      affinity is null
      || !affinity.StartsWith(DevicePrefix, StringComparison.Ordinal)
    )
    {
      return false;
    }

    deviceId = affinity[DevicePrefix.Length..].Trim();
    return deviceId.Length > 0;
  }

  public static string GetForModel(
    ApplicationSettings settings,
    string model
  )
  {
    var configured = settings.ModelGpuAffinities.FirstOrDefault(
      pair => string.Equals(
        pair.Key,
        model,
        StringComparison.OrdinalIgnoreCase
      )
    );
    return string.IsNullOrWhiteSpace(configured.Key)
      ? Auto
      : configured.Value;
  }
}

public sealed record OnboardingSettings
{
  public bool ShowBeforeNewConversation { get; init; } = true;
}

public sealed record IncidentJournalSettings
{
  public bool Enabled { get; init; } = true;

  public int RetentionDays { get; init; } = 14;

  public long MaximumFileBytes { get; init; } = 8_388_608;

  public long MaximumTotalBytes { get; init; } = 67_108_864;

  public int MaximumEventsPerTrace { get; init; } = 500;

  public int BrowserMaximumEvents { get; init; } = 200;

  public long BrowserMaximumBytes { get; init; } = 262_144;
}

public sealed record ModelOrganizationSettings
{
  public int MaximumProfiles { get; init; } = 20;
}

public sealed record WebSearchSettings
{
  public string SearxngBaseUrl { get; init; } = "";
  public string[] SearxngEngines { get; init; } = [];

  public static bool IsLocalInstance(string? address) =>
    Uri.TryCreate(address, UriKind.Absolute, out var uri)
    && uri.Scheme is "http" or "https" && uri.IsLoopback && uri.UserInfo.Length == 0
    && uri.Query.Length == 0 && uri.Fragment.Length == 0
    && (uri.Host == "localhost" || System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out _));

  public static bool IsEngineName(string? name) => !string.IsNullOrWhiteSpace(name)
    && name.Length <= 128 && name == name.Trim() && !name.Contains(',') && !name.Any(char.IsControl);

  public bool OllamaEnabled { get; init; }

  public string? OllamaSecretReference { get; init; }

  public int MaxResults { get; init; } = 5;

  public int TimeoutSeconds { get; init; } = 15;
}

public sealed record KnowledgeProvidersSettings
{
  public int MaxContextCharacters { get; init; } = 24_000;

  public AnythingLlmKnowledgeSettings AnythingLlm { get; init; } = new();
}

public sealed record AnythingLlmKnowledgeSettings
{
  public string BaseUrl { get; init; } = "http://localhost:3001";

  public string? SecretReference { get; init; }

  public int TopN { get; init; } = 4;

  public double ScoreThreshold { get; init; } = 0.25;

  public int TimeoutSeconds { get; init; } = 10;

}

public sealed record CloudProvidersSettings
{
  public CloudProviderIntegrationSettings OpenAi { get; init; } = new();

  public OpenAiRequestSettings OpenAiOptions { get; init; } = new();

  public CloudProviderIntegrationSettings Groq { get; init; } = new();

  public CloudProviderIntegrationSettings GoogleAiStudio { get; init; } = new();

  public CloudProviderIntegrationSettings Cerebras { get; init; } = new();
}

public sealed record OpenAiRequestSettings
{
  public string? OrganizationId { get; init; }

  public string? ProjectId { get; init; }

  public string ServiceTier { get; init; } = "auto";

  public string Verbosity { get; init; } = "auto";

  public int? MaximumOutputTokens { get; init; }
}

public sealed record CloudProviderIntegrationSettings
{
  public bool Enabled { get; init; }

  public string? SecretReference { get; init; }

  public string ExpectedBillingMode { get; init; } = "unknown";

  public IReadOnlyDictionary<string, CloudModelQuotaSettings> ModelQuotas
  {
    get;
    init;
  } = new Dictionary<string, CloudModelQuotaSettings>(
    StringComparer.Ordinal
  );
}

public sealed record CloudModelQuotaSettings
{
  public long? ShortWindowTokenLimit { get; init; }

  public int ShortWindowMinutes { get; init; } = 1;

  public long? LongWindowTokenLimit { get; init; }

  public int LongWindowMinutes { get; init; } = 1_440;
}

public sealed record UsageSettings
{
  public int RetentionDays { get; init; } = 90;

  public int MaxEventBytes { get; init; } = 16_384;

  public string SelectedWindow { get; init; } = "rolling-hour";

  public IReadOnlyList<string> PinnedWindows { get; init; } =
  [
    "rolling-hour",
    "day",
    "rolling-seven-days",
    "calendar-month"
  ];

  public int ProviderShortWindowMinutes { get; init; } = 300;

  public int ProviderLongWindowMinutes { get; init; } = 10_080;

  public int CustomRollingWindowMinutes { get; init; } = 1_440;

  public string ComparisonProvider { get; init; } = "google-ai-studio";

  public string ComparisonModel { get; init; } = "gemini-3.5-flash-lite";

  public string OllamaPlanReference { get; init; } = "Free";

  public IReadOnlyList<int> AlertThresholds { get; init; } =
  [
    70,
    85,
    95
  ];
}

public sealed record GitDeliverySettings
{
  public bool Enabled { get; init; } = true;

  public bool RequireValidationBeforeCommit { get; init; } = true;

  public bool AllowExplicitCommitWithoutValidation { get; init; } = true;

  public int MaxDiffBytesPerFile { get; init; } = 262_144;

  public int MaxLogEntries { get; init; } = 50;
}

public sealed record SessionHistorySettings
{
  public const int DefaultCompactionThresholdBytes = 10_485_760;

  public const int DefaultCompactionTargetBytes = 5_242_880;

  public int MaxSessionsPerWorkspace { get; init; } = 50;

  public int SessionCompactionThresholdBytes { get; init; } = DefaultCompactionThresholdBytes;

  public int SessionCompactionTargetBytes { get; init; } = DefaultCompactionTargetBytes;

  public int MaxStoredProcessOutputBytesPerTurn { get; init; } = 65_536;

  public int MaxStoredDiffBytesPerTurn { get; init; } = 262_144;
}

public sealed record IntentionSettings
{
  public string Model { get; init; } = "default";

  public string FallbackModel { get; init; } = "none";

  public string Gpu { get; init; } = "default";

  public string SystemPrompt { get; init; } = string.Empty;
}

public sealed record InferenceProfileSettings
{
  public double Temperature { get; init; }

  public string Thinking { get; init; } = InferenceThinkingModes.Auto;

  public int? Seed { get; init; }

  public double? TopP { get; init; }

  public int? TopK { get; init; }

  public double? MinP { get; init; }

  public double? RepeatPenalty { get; init; }

  public int? RepeatLastN { get; init; }
}

public static class InferenceThinkingModes
{
  public const string Auto = "auto";
  public const string Disabled = "disabled";
  public const string Enabled = "enabled";
  public const string Low = "low";
  public const string Medium = "medium";
  public const string High = "high";
  public const string Max = "max";

  public static readonly IReadOnlySet<string> All = new HashSet<string>(
    [Auto, Disabled, Enabled, Low, Medium, High, Max], StringComparer.Ordinal
  );
}

public static class InferenceProfileDefaults
{
  public const string Supervisor = "supervisor";

  public static readonly IReadOnlyList<string> Names =
    SettingsDefaults.IntentionNames.Concat([Supervisor]).ToArray();

  public static Dictionary<string, InferenceProfileSettings> Create()
  {
    return Names.ToDictionary<string, string, InferenceProfileSettings>(
      name => name,
      name => name switch
      {
        "general-chat" => new() { Temperature = 0.6 },
        "documentation" => new() { Temperature = 0.25 },
        "software-development" => new() { Temperature = 0.2 },
        "software-architecture" => new() { Temperature = 0.35 },
        "rpg-storytelling" => new()
        {
          Temperature = 0.8,
          TopP = 0.92,
          RepeatPenalty = 1.05
        },
        "review-and-testing" => new() { Temperature = 0.1 },
        Supervisor => new() { Temperature = 0.1 },
        _ => new()
      },
      StringComparer.Ordinal
    );
  }

  public static bool MatchesLegacyDefaults(
    IReadOnlyDictionary<string, InferenceProfileSettings>? profiles
  )
  {
    if (profiles?.Count != Names.Count)
    {
      return false;
    }

    return Names.All(name => profiles.TryGetValue(name, out var profile)
      && profile == (name == "rpg-storytelling"
        ? new InferenceProfileSettings
        {
          Temperature = 0.8,
          TopP = 0.92,
          RepeatPenalty = 1.05
        }
        : new InferenceProfileSettings()));
  }
}

public static class OllamaGpuSelection
{
  public const string Auto = "auto";
  public const string Default = "default";
  public const string RuntimePrefix = "ollama:";
  public const string RocmPrefix = "rocm:";
  public const string VulkanPrefix = "vulkan:";
  public const string VulkanAll = "vulkan:all";
  public const string VulkanPreferPrefix = "vulkan:prefer:";

  public static int? Resolve(
    string? selection,
    string defaultSelection
  )
  {
    var target = ResolveTarget(selection, defaultSelection);
    return target is { AllDevices: false }
      ? target.Index
      : null;
  }

  public static OllamaGpuTarget? ResolveTarget(
    string? selection,
    string defaultSelection
  )
  {
    var effective = string.IsNullOrWhiteSpace(selection)
      || string.Equals(selection, Default, StringComparison.Ordinal)
        ? defaultSelection
        : selection;
    if (string.Equals(effective, Auto, StringComparison.Ordinal))
    {
      return null;
    }
    if (string.Equals(effective, VulkanAll, StringComparison.Ordinal))
    {
      return new OllamaGpuTarget(VulkanAll, "vulkan", 0, true, null);
    }
    if (
      effective.StartsWith(VulkanPreferPrefix, StringComparison.Ordinal)
      && TryReadPreferredDevice(
        effective.AsSpan(VulkanPreferPrefix.Length),
        out var preferredDevice
      )
    )
    {
      return new OllamaGpuTarget(
        effective,
        "vulkan",
        0,
        true,
        preferredDevice
      );
    }
    if (TryReadIndex(effective, RuntimePrefix, out var cudaIndex))
    {
      return new OllamaGpuTarget(effective, "cuda", cudaIndex, false, null);
    }
    if (TryReadIndex(effective, RocmPrefix, out var rocmIndex))
    {
      return new OllamaGpuTarget(effective, "rocm", rocmIndex, false, null);
    }
    if (TryReadIndex(effective, VulkanPrefix, out var vulkanIndex))
    {
      return new OllamaGpuTarget(effective, "vulkan", vulkanIndex, false, null);
    }
    return null;
  }

  public static bool IsValid(
    string? selection,
    bool allowDefault
  )
  {
    if (string.Equals(
      selection,
      Auto,
      StringComparison.Ordinal
    ))
    {
      return true;
    }

    if (
      allowDefault
      && string.Equals(
        selection,
        Default,
        StringComparison.Ordinal
      )
    )
    {
      return true;
    }

    return string.Equals(selection, VulkanAll, StringComparison.Ordinal)
      || (selection is not null
        && selection.StartsWith(VulkanPreferPrefix, StringComparison.Ordinal)
        && TryReadPreferredDevice(
          selection.AsSpan(VulkanPreferPrefix.Length),
          out _
        ))
      || TryReadIndex(selection, RuntimePrefix, out _)
      || TryReadIndex(selection, RocmPrefix, out _)
      || TryReadIndex(selection, VulkanPrefix, out _);
  }

  private static bool TryReadIndex(
    string? selection,
    string prefix,
    out int index
  )
  {
    index = 0;
    return selection is not null
      && selection.StartsWith(prefix, StringComparison.Ordinal)
      && int.TryParse(selection.AsSpan(prefix.Length), out index)
      && index >= 0;
  }

  private static bool TryReadPreferredDevice(
    ReadOnlySpan<char> selection,
    out OllamaGpuPreference preference
  )
  {
    preference = null!;
    var separator = selection.IndexOf(':');
    if (separator <= 0)
    {
      return false;
    }
    var backend = selection[..separator];
    if (
      backend is not "cuda" and not "rocm"
      || !int.TryParse(selection[(separator + 1)..], out var index)
      || index < 0
    )
    {
      return false;
    }
    preference = new OllamaGpuPreference(backend.ToString(), index);
    return true;
  }
}

public sealed record OllamaGpuPreference(string Backend, int Index);

public sealed record OllamaGpuTarget(
  string Selection,
  string Backend,
  int Index,
  bool AllDevices,
  OllamaGpuPreference? PreferredDevice
);

public sealed record ContextSettings
{
  public const int MaximumSupportedTokens = int.MaxValue;

  public int DefaultContextTokens { get; init; } = 32_768;

  public int ProviderContextTokens { get; init; } = 40_960;

  public int ReservedResponseTokens { get; init; } = 4_096;

  public int MaxConversationMessages { get; init; } = 40;
}

public sealed record RuntimeSettings
{
  public string ResidentModelPolicy { get; init; } = "adaptive";

  public int ResidentModelVerificationIntervalSeconds { get; init; } = 30;

  public int RuntimeStatusIdleRefreshSeconds { get; init; } = 5;

  public int RuntimeStatusActiveRefreshSeconds { get; init; } = 2;

  public int GenerationTimeoutSeconds { get; init; } = 300;

  public int ChatConclusionAfterSeconds { get; init; } = 300;

  public int ChatResponseTimeoutSeconds { get; init; } = 600;
}

public sealed record OllamaRuntimeSettings
{
  public string ManagedKvCacheType { get; init; } = "auto";

  public int ProfileSchemaVersion { get; init; } =
    OllamaRuntimeDefaults.CurrentProfileSchemaVersion;

  public Dictionary<string, OllamaRoleRuntimeSettings> RoleDefaults
  {
    get;
    init;
  } = OllamaRuntimeDefaults.CreateRoleDefaults();

  public IReadOnlyList<OllamaModelRuntimeOverride> ModelOverrides
  {
    get;
    init;
  } = [];

  public IReadOnlyList<int> ContextEscalationLadder { get; init; } =
  [
    4_096,
    8_192,
    12_288,
    16_384,
    24_576,
    32_768,
    40_960
  ];

  public OllamaRuntimeMemoryPolicy Memory { get; init; } = new();
}

[System.Text.Json.Serialization.JsonConverter(typeof(OllamaRoleRuntimeSettingsJsonConverter))]
public sealed record OllamaRoleRuntimeSettings
{
  public int ContextTokens { get; init; } = 8_192;

  internal bool IsLegacyBenchmarkDefault { get; init; }

  public int KeepAlive { get; init; } = 300;

  public int OutputTokenLimit { get; init; } = 4_096;

}

public sealed record OllamaModelRuntimeOverride
{
  public string Provider { get; init; } = "ollama-local";

  public string Model { get; init; } = string.Empty;

  public string Digest { get; init; } = string.Empty;

  public ModelRuntimePerformanceSettings? Performance { get; init; }

  public Dictionary<string, OllamaRoleRuntimeSettings> Overrides
  {
    get;
    init;
  } = [];
}

public sealed record OllamaRuntimeMemoryPolicy
{
  public int TargetMaximumGpuUsagePercent { get; init; } = 90;

  public long MinimumFreeVramBytes { get; init; } = 2_147_483_648;

  public long MinimumFreeSystemRamBytes { get; init; } = 4_294_967_296;

  public bool AllowCpuOffload { get; init; } = true;

  public bool PreferFullGpuForActivePrimary { get; init; } = true;

  public IReadOnlyDictionary<string, OllamaGpuMemoryPolicy> Devices
  {
    get;
    init;
  } = new Dictionary<string, OllamaGpuMemoryPolicy>(
    StringComparer.Ordinal
  );
}

public sealed record OllamaGpuMemoryPolicy
{
  public int TargetMaximumUsagePercent { get; init; } = 90;

  public long MinimumFreeVramBytes { get; init; } = 2_147_483_648;
}

public static class OllamaRuntimeRoleIds
{
  public const string Router = "router";
  public const string ResidentCoordinator = "residentCoordinator";
  public const string Specialist = "specialist";
  public const string Primary = "primary";
  public const string Fallback = "fallback";
  public const string Benchmark = "benchmark";
  public const string ModelTest = "modelTest";
  public const string WebSearchSynthesis = "webSearchSynthesis";
  public const string VisionRequest = "visionRequest";

  public static readonly IReadOnlyList<string> All =
  [
    Router,
    ResidentCoordinator,
    Specialist,
    Primary,
    Fallback,
    Benchmark,
    ModelTest,
    WebSearchSynthesis,
    VisionRequest
  ];
}

public static class OllamaRuntimeDefaults
{
  public const int CurrentProfileSchemaVersion = 3;

  public static Dictionary<string, OllamaRoleRuntimeSettings> CreateRoleDefaults()
  {
    return new Dictionary<string, OllamaRoleRuntimeSettings>(StringComparer.Ordinal)
    {
      [OllamaRuntimeRoleIds.Router] = Profile(8_192, 1_024),
      [OllamaRuntimeRoleIds.ResidentCoordinator] = Profile(8_192, 1_024, -1),
      [OllamaRuntimeRoleIds.Specialist] = Profile(32_768, 4_096),
      [OllamaRuntimeRoleIds.Primary] = Profile(32_768, 4_096),
      [OllamaRuntimeRoleIds.Fallback] = Profile(32_768, 4_096),
      [OllamaRuntimeRoleIds.Benchmark] = Profile(32_768, 4_096),
      [OllamaRuntimeRoleIds.ModelTest] = Profile(16_384, 8_192),
      [OllamaRuntimeRoleIds.WebSearchSynthesis] = Profile(32_768, 4_096),
      [OllamaRuntimeRoleIds.VisionRequest] = Profile(32_768, 4_096)
    };
  }

  public static OllamaRuntimeSettings Upgrade(OllamaRuntimeSettings runtime)
  {
    if (runtime.ProfileSchemaVersion is not (1 or 2))
    {
      return runtime;
    }

    var roles = new Dictionary<string, OllamaRoleRuntimeSettings>(runtime.RoleDefaults, StringComparer.Ordinal);
    if (runtime.ProfileSchemaVersion == 1
        && roles.TryGetValue(OllamaRuntimeRoleIds.Benchmark, out var benchmark)
        && benchmark.IsLegacyBenchmarkDefault)
    {
      roles[OllamaRuntimeRoleIds.Benchmark] = CreateRoleDefaults()[OllamaRuntimeRoleIds.Benchmark];
    }

    return runtime with
    {
      ProfileSchemaVersion = CurrentProfileSchemaVersion,
      RoleDefaults = roles
    };
  }

  internal static OllamaRoleRuntimeSettings ReadRoleProfile(
    OllamaRoleRuntimeSettings fallback,
    int? context,
    int? legacyTarget,
    int? legacyMaximum,
    int? legacyMinimum,
    int output,
    int keepAlive
  )
  {
    var window = context ?? legacyTarget ?? legacyMaximum ?? fallback.ContextTokens;
    if (context is null && legacyTarget is >= 1_024 && output >= window && legacyMaximum > output)
    {
      output = window - 1;
    }

    return new OllamaRoleRuntimeSettings
    {
      ContextTokens = window,
      OutputTokenLimit = output,
      KeepAlive = keepAlive,
      IsLegacyBenchmarkDefault = context is null && legacyTarget == 8_192 && legacyMaximum == 16_384
        && legacyMinimum == 4_096 && output == 1_024 && keepAlive == 300
    };
  }

  private static OllamaRoleRuntimeSettings Profile(int context, int output, int keepAlive = 300)
  {
    return new OllamaRoleRuntimeSettings
    {
      ContextTokens = context,
      OutputTokenLimit = output,
      KeepAlive = keepAlive
    };
  }
}

public sealed record ExecutionSettings
{
  public string ParallelToolExecution { get; init; } = "off";

  public int MaxConcurrentToolCalls { get; init; } = 4;

  public int MaxDirectPlanSteps { get; init; } = 5;

  public int? FileCreationOutputTokenLimit { get; init; }

  public PhaseEffortSettings PhaseEffort { get; init; } = new();

  public int DirectCoordinatorPlanningFailuresBeforeHandoff { get; init; } = 5;

  public int ResidentCoordinatorPlanningFailuresBeforeFailure { get; init; } = 5;

  public int MaxCoordinatorHandoffsPerTurn { get; init; } = 1;

  public int MaxToolCallsPerTurn { get; init; } = 20;

  public int MaxConsecutiveToolFailures { get; init; } = 5;

  public int MaxRecoveryAttemptsPerTurn { get; init; } = 10;

  public int MaxTrackedFilesPerSession { get; init; } = 50;

  public int MaxRollbackBytesPerFile { get; init; } = 1_048_576;

  public int MaxRollbackBytesPerSession { get; init; } = 10_485_760;

  public int MaxSearchFiles { get; init; } = 500;

  public int MaxSearchMatches { get; init; } = 200;

  public int MaxToolOutputTokens { get; init; } = 2_048;
}

public sealed record PhaseEffortSettings
{
  public string Plan { get; init; } = Providers.ModelEffortLevels.High;

  public string Work { get; init; } = Providers.ModelEffortLevels.Medium;

  public string Verify { get; init; } = Providers.ModelEffortLevels.Medium;

  public string Complete { get; init; } = Providers.ModelEffortLevels.Low;

  public string Recovery { get; init; } = Providers.ModelEffortLevels.High;
}

public sealed record ProjectAwarenessSettings
{
  public const int CurrentPlanLimitsSchemaVersion = 2;
  public const int MaximumPlanSteps = 20;
  public const int MaximumPlanRevisions = 6;
  public const int MaximumPlanObjectiveCharacters = 500;
  public const int MaximumPlanStepTitleCharacters = 160;

  public int MaxProjectMarkers { get; init; } = 100;

  public int MaxInstructionBytes { get; init; } = 131_072;

  public int PlanLimitsSchemaVersion { get; init; } = CurrentPlanLimitsSchemaVersion;

  public int MaxPlanSteps { get; init; } = MaximumPlanSteps;

  public int MaxPlanRevisions { get; init; } = MaximumPlanRevisions;
}

public sealed record ValidationProfileSettings
{
  public string Name { get; init; } = string.Empty;

  public string Source { get; init; } = "user";

  public IReadOnlyList<ValidationStepSettings> Steps { get; init; } = [];
}

public sealed record ValidationStepSettings
{
  public string Id { get; init; } = string.Empty;

  public string Label { get; init; } = string.Empty;

  public string Executable { get; init; } = string.Empty;

  public IReadOnlyList<string> Arguments { get; init; } = [];

  public string WorkingDirectory { get; init; } = ".";

  public int TimeoutSeconds { get; init; } = 60;

  public bool Required { get; init; } = true;
}

public static class SettingsDefaults
{
  public const string GlobalTargetInstruction =
    "The latest user instruction has priority over earlier conversational patterns. "
    + "Do not continue a previous task when the user explicitly changes the objective. "
    + "Do not claim that you executed, tested, opened, accessed, or verified something "
    + "unless the application actually performed that action.";

  public static readonly IReadOnlyList<string> IntentionNames =
  [
    "general-chat",
    "documentation",
    "software-development",
    "software-architecture",
    "rpg-storytelling",
    "review-and-testing"
  ];

  public static ApplicationSettings Create()
  {
    return new ApplicationSettings
    {
      Intentions = IntentionNames.ToDictionary(
        name => name,
        name => new IntentionSettings
        {
          SystemPrompt = GetDefaultPrompt(
            name
          )
        },
        StringComparer.Ordinal
      )
    };
  }

  private static string GetDefaultPrompt(
    string intention
  )
  {
    return intention switch
    {
      "general-chat" => "You are a clear, helpful local assistant.",
      "documentation" => "You write concise and accurate technical documentation.",
      "software-development" => "You are a pragmatic senior software developer.",
      "software-architecture" => "You are a pragmatic software architect.",
      "rpg-storytelling" => "You are an imaginative RPG storyteller.",
      "review-and-testing" => "You review software carefully and focus on verifiable quality.",
      _ => string.Empty
    };
  }
}

public sealed record ModelRuntimePerformanceSettings
{
  public int? DraftTokens { get; init; }

  public int? BatchSize { get; init; }

  // Null inherits the global managed-server default.
  public string? KvCacheType { get; init; }

  [System.Text.Json.Serialization.JsonIgnore]
  public bool HasRequestOptions => DraftTokens is not null || BatchSize is not null;

  [System.Text.Json.Serialization.JsonIgnore]
  public bool HasExplicitValues => HasRequestOptions || KvCacheType is not null;
}
