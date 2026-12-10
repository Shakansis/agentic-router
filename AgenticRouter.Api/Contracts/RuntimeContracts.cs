namespace AgenticRouter.Api.Contracts;

public sealed record RuntimeStatusResponse(
  DateTimeOffset CapturedAt,
  SystemMemoryStatus SystemMemory,
  IReadOnlyList<GpuMemoryStatus> Devices,
  string DevicesStatus,
  string? DevicesDiagnostic,
  IReadOnlyList<LoadedModelStatus> LoadedModels,
  string LoadedModelsStatus,
  string? LoadedModelsDiagnostic,
  ResidentModelStatus ResidentModel,
  bool Warning,
  IReadOnlyList<string> Warnings,
  IReadOnlyList<LocalRuntimeModelStatus>? LocalRuntimeModels = null
);

public sealed record LocalRuntimeModelStatus(string Model, string Provider, string? EngineVersion, string State,
  int? ContextTokens, bool Managed);

public sealed record SystemMemoryStatus(
  long? TotalBytes,
  long? UsedBytes,
  long? AvailableBytes,
  double? UsedPercent,
  string Status,
  string? Diagnostic
);

public sealed record GpuMemoryStatus(
  string Id,
  string Name,
  long? TotalDedicatedMemoryBytes,
  long? UsedDedicatedMemoryBytes,
  double? UsedPercent,
  string Status,
  string? Diagnostic,
  int? OllamaIndex = null,
  string? Manufacturer = null,
  string? Backend = null,
  int? BackendIndex = null
);

public sealed record LoadedModelStatus(
  string Name,
  string? Digest,
  string? Role,
  int? RequestedContextTokens,
  int? ActualContextTokens,
  long? TotalSizeBytes,
  long? VramSizeBytes,
  long? EstimatedRamSizeBytes,
  string Processor,
  DateTimeOffset? ExpiresAt,
  bool IsResidentModel,
  string ProfileStatus,
  bool SharedAcrossRoles,
  int? GpuIndex = null,
  string? GpuName = null,
  string? ConfiguredGpu = null,
  int? ConfiguredGpuIndex = null,
  string? ConfiguredGpuName = null,
  string? ObservedGpuId = null,
  string? ObservedBackend = null,
  int? ObservedBackendIndex = null,
  string PlacementStatus = "unavailable",
  string? PlacementDiagnostic = null
);

public sealed record ResidentModelStatus(
  string ConfiguredModel,
  string? Digest,
  string State,
  bool Loaded,
  string Policy,
  int? RequestedContextTokens,
  int? ActualContextTokens,
  long? TotalSizeBytes,
  long? VramSizeBytes,
  long? EstimatedRamSizeBytes,
  string? Operation,
  string? Diagnostic,
  string? TraceId
);
