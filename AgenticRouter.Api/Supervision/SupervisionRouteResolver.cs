using AgenticRouter.Api.Benchmarking;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Devices;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Providers.Cloud;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Routing;
using AgenticRouter.Api.Runtime;
using AgenticRouter.Api.WorkspaceProfiles;

namespace AgenticRouter.Api.Supervision;

public interface ISupervisionRouteResolver
{
  Task<SupervisionRouteResolution> ResolveAsync(
    PrepareSupervisionRunRequest request,
    CancellationToken cancellationToken
  );

  Task<SupervisionResumeEligibility> EvaluateResumeAsync(
    DurableSupervisionCheckpoint checkpoint,
    CancellationToken cancellationToken
  );

  Task<SupervisionResumeEligibility> EvaluateExecutionAsync(
    DurableSupervisionCheckpoint checkpoint,
    CancellationToken cancellationToken
  );
}

public sealed class SupervisionRouteResolver : ISupervisionRouteResolver
{
  private readonly IWorkspaceProfileService _workspaces;
  private readonly ISettingsStore _settings;
  private readonly IOllamaClient _ollama;
  private readonly ICloudProviderRegistry _cloudProviders;
  private readonly IHarnessRegistry _harnesses;
  private readonly IAutoModelHarnessRoutingService _autoRoutes;
  private readonly IIntentionRouter _intentionRouter;
  private readonly IModelResolver _modelResolver;
  private readonly IOllamaManagedServerManager _managedOllamaServers;
  private readonly IModelGpuAffinityResolver _modelGpuAffinities;
  private readonly StrataRuntime _strata;
  private readonly SeppiaConnection _seppia;
  private readonly ILogger<SupervisionRouteResolver> _logger;

  public SupervisionRouteResolver(
    IWorkspaceProfileService workspaces,
    ISettingsStore settings,
    IOllamaClient ollama,
    ICloudProviderRegistry cloudProviders,
    IHarnessRegistry harnesses,
    IAutoModelHarnessRoutingService autoRoutes,
    IIntentionRouter intentionRouter,
    IModelResolver modelResolver,
    IOllamaManagedServerManager managedOllamaServers,
    IModelGpuAffinityResolver modelGpuAffinities,
    StrataRuntime strata,
    SeppiaConnection seppia,
    ILogger<SupervisionRouteResolver> logger
  )
  {
    _workspaces = workspaces;
    _settings = settings;
    _ollama = ollama;
    _cloudProviders = cloudProviders;
    _harnesses = harnesses;
    _autoRoutes = autoRoutes;
    _intentionRouter = intentionRouter;
    _modelResolver = modelResolver;
    _managedOllamaServers = managedOllamaServers;
    _modelGpuAffinities = modelGpuAffinities;
    _strata = strata;
    _seppia = seppia;
    _logger = logger;
  }

  public async Task<SupervisionRouteResolution> ResolveAsync(
    PrepareSupervisionRunRequest request,
    CancellationToken cancellationToken
  )
  {
    var objective = request.Objective?.Trim();
    if (request.Specialist is not null && !SettingsDefaults.IntentionNames.Contains(request.Specialist, StringComparer.Ordinal))
    {
      throw new SupervisionException("supervision-specialist-invalid", "supervision-prepare",
        "Choose a known specialist or Automatic.", true);
    }
    if (string.IsNullOrEmpty(objective))
    {
      throw new SupervisionException(
        "supervision-objective-invalid",
        "supervision-prepare",
        "A supervision objective is required.",
        true
      );
    }

    if (
      string.IsNullOrWhiteSpace(
        request.BrowserSessionId
      )
      || request.BrowserSessionId.Length > 128
    )
    {
      throw new SupervisionException(
        "supervision-browser-session-invalid",
        "supervision-prepare",
        "A valid browser session identifier is required.",
        true
      );
    }

    var requestedModel = request.Model?.Trim() ?? string.Empty;
    var useAutoModel = string.IsNullOrWhiteSpace(requestedModel)
      || string.Equals(requestedModel, "auto", StringComparison.OrdinalIgnoreCase);
    var modelReference = ProviderModelReference.Parse(requestedModel);
    if (!useAutoModel && string.IsNullOrWhiteSpace(modelReference.ModelId))
    {
      throw new SupervisionException(
        "supervision-model-required",
        "supervision-route",
        "Durable Supervised Execute requires an exact configured model.",
        true
      );
    }

    var active = await _workspaces.GetActiveDataAsync(
      cancellationToken
    ) ?? throw new SupervisionException(
      "supervision-workspace-required",
      "supervision-route",
      "Durable Supervised Execute requires an active trusted workspace.",
      true
    );
    var workspaceInspection = WorkspacePathValidator.Inspect(
      active.Path
    );
    if (!workspaceInspection.Valid)
    {
      throw new SupervisionException(
        "supervision-workspace-invalid",
        "supervision-route",
        workspaceInspection.Diagnostic
          ?? "The active trusted workspace is unavailable.",
        true
      );
    }

    var resumePolicy = SupervisionRequestPolicy.NormalizeResumePolicy(
      request.ResumePolicy
    );
    if (
      string.Equals(
        resumePolicy,
        SupervisionResumePolicies.AutoSafe,
        StringComparison.Ordinal
      )
      && !active.HistoryEnabled
    )
    {
      throw new SupervisionException(
        "supervision-auto-resume-requires-history",
        "supervision-route",
        "Auto-safe restart requires local history for the active workspace.",
        true,
        409
      );
    }

    var settings = active.ApplyTo(await _settings.GetAsync(cancellationToken));
    if (!Uri.TryCreate(
      settings.OllamaUrl,
      UriKind.Absolute,
      out var ollamaEndpoint
    ))
    {
      throw new SupervisionException(
        "supervision-ollama-endpoint-invalid",
        "supervision-route",
        "The configured local Ollama endpoint is invalid.",
        false
      );
    }

    IReadOnlyList<InstalledModel> installed;
    try
    {
      installed = await _ollama.GetModelsAsync(
        ollamaEndpoint,
        cancellationToken
      );
    }
    catch (OllamaProviderException exception)
    {
      throw new SupervisionException(
        "supervision-local-model-discovery-failed",
        "supervision-route",
        "Installed local Ollama models could not be discovered.",
        exception.Recoverable,
        exception.HttpStatus ?? 503,
        exception
      );
    }

    var selectedModel = modelReference.Qualified;
    var selectedHarness = request.Harness;
    var workerRouteGpu = settings.DefaultGpu;
    if (useAutoModel)
    {
      var routing = _intentionRouter.Route(
        new ChatRequest(objective, "auto", [], request.WorkspaceId, InteractionMode: "execute", Specialist: request.Specialist)
      );
      var resolution = _modelResolver.Resolve(
        settings,
        routing.Decision.Intention,
        installed
      );
      selectedModel = resolution.Model ?? throw new SupervisionException(
        "supervision-auto-model-unavailable",
        "supervision-route",
        $"No installed local model could be resolved for '{routing.Decision.Intention}'.",
        true,
        409
      );
    }
    if (request.AutoModelHarness)
    {
      if (!ProviderModelReference.Parse(selectedModel).IsLocal)
        throw new SupervisionException("supervision-auto-route-provider-unsupported", "supervision-route",
          "Auto model/harness selection currently supports Ollama Local. Select the cloud model and harness explicitly.", false);
      var autoRoute = await _autoRoutes.RouteAsync(
        request.ClientRunId ?? request.BrowserSessionId,
        objective,
        selectedModel,
        installed,
        cancellationToken
      );
      if (
        autoRoute.Status != AutoModelHarnessRoutingStatusIds.Selected
        || autoRoute.SelectedCandidate is null
      )
      {
        throw new SupervisionException(
          "supervision-auto-route-unavailable",
          "supervision-route",
          autoRoute.Reason,
          true,
          409
        );
      }
      selectedModel = autoRoute.SelectedCandidate.Model;
      selectedHarness = autoRoute.SelectedCandidate.Harness;
    }

    var model = installed.SingleOrDefault(
      item => string.Equals(
        item.Name,
        selectedModel,
        StringComparison.OrdinalIgnoreCase
      )
    ) ?? throw new SupervisionException(
      modelReference.IsLocal ? "supervision-local-model-unavailable" : "supervision-model-unavailable",
      "supervision-route",
      $"The exact model '{selectedModel}' is not available from its configured provider.",
      true,
      409
    );
    if (request.ContextWindowOverrideTokens is int window)
    {
      if (model.Capabilities?.Source == "seppia-http-catalog")
      {
        if (window != model.Capabilities.ContextTokens || useAutoModel || request.AutoModelHarness)
          throw new SupervisionException("context-override-unavailable", "supervision-route",
            "The Seppia server controls its context window. Remove the saved override or use the server's fixed window.", true, 400);
        request = request with { ContextWindowOverrideTokens = null };
      }
      else
      {
        if (useAutoModel || request.AutoModelHarness
          || model.Capabilities?.ContextOverrideLimits is not { } limits)
          throw new SupervisionException("context-override-unavailable", "supervision-route",
            "Select a model and harness that support a context window override.", true, 400);
        if (!limits.Includes(window) || window <= settings.Context.ReservedResponseTokens)
          throw new SupervisionException("context-override-out-of-range", "supervision-route",
            $"Enter a context window between {limits.MinimumTokens} and {limits.MaximumTokens} tokens, above the {settings.Context.ReservedResponseTokens}-token response reserve.", true, 400);
      }
    }
    if (model.Provider == ModelProviderIds.OllamaLocal && string.IsNullOrWhiteSpace(
      model.Digest
    ))
    {
      throw new SupervisionException(
        "supervision-local-model-digest-unavailable",
        "supervision-route",
        "The exact local model digest is unavailable for durable route identity.",
        true,
        409
      );
    }

    var supervisorSameAsWorker = string.Equals(
      settings.SupervisorModel,
      SupervisorModelSelection.SameAsWorker,
      StringComparison.Ordinal
    );
    var supervisorModelName = supervisorSameAsWorker
      ? model.Name
      : ProviderModelReference.Parse(settings.SupervisorModel).Qualified;
    var supervisorModel = installed.SingleOrDefault(item =>
      string.Equals(
        item.Name,
        supervisorModelName,
        StringComparison.OrdinalIgnoreCase
      )
    ) ?? throw new SupervisionException(
      "supervision-supervisor-model-unavailable",
      "supervision-route",
      $"The configured Supervisor model '{supervisorModelName}' is not installed.",
      true,
      409
    );
    if (supervisorModel.Provider == ModelProviderIds.OllamaLocal && string.IsNullOrWhiteSpace(supervisorModel.Digest))
    {
      throw new SupervisionException(
        "supervision-supervisor-model-digest-unavailable",
        "supervision-route",
        "The configured Supervisor model digest is unavailable for durable route identity.",
        true,
        409
      );
    }

    var harness = await ResolveHarnessAsync(
      selectedHarness, model.Provider, cancellationToken
    );
    var supervisorHarness = SupportsProvider(harness.Definition, supervisorModel.Provider)
      ? harness
      : await ResolveHarnessAsync(HarnessIds.Native, supervisorModel.Provider, cancellationToken);
    if (string.IsNullOrWhiteSpace(harness.Availability.Version)
      || string.IsNullOrWhiteSpace(supervisorHarness.Availability.Version))
    {
      throw new SupervisionException(
        "supervision-harness-version-unavailable",
        "supervision-route",
        "The selected harness version is unavailable for durable route identity.",
        true,
        409
      );
    }
    var conversationSessionId = string.IsNullOrWhiteSpace(
      request.ConversationSessionId
    )
      ? Guid.NewGuid().ToString(
        "N"
      )
      : request.ConversationSessionId.Trim();
    SupervisionRequestPolicy.ValidateId(
      conversationSessionId,
      "conversation session"
    );
    ModelGpuAffinityResolution workerGpu;
    ModelGpuAffinityResolution supervisorGpu;
    try
    {
      workerGpu = await ResolveGpuAsync(
        settings,
        model,
        workerRouteGpu,
        cancellationToken
      );
      supervisorGpu = await ResolveGpuAsync(
        settings,
        supervisorModel,
        settings.DefaultGpu,
        cancellationToken
      );
    }
    catch (ModelGpuAffinityException exception)
    {
      throw new SupervisionException(
        "supervision-gpu-affinity-unavailable",
        "supervision-route",
        exception.Message,
        true,
        409,
        exception
      );
    }
    var workerEndpoint = await ResolveEndpointAsync(settings, model, workerGpu, cancellationToken);
    var supervisorEndpoint = await ResolveEndpointAsync(settings, supervisorModel, supervisorGpu, cancellationToken);
    var workerRuntime = ResolveRuntime(settings, model, workerGpu);
    var supervisorRuntime = ResolveRuntime(settings, supervisorModel, supervisorGpu);
    var gpuPlacementConflict = model.Provider == ModelProviderIds.OllamaLocal
      && supervisorModel.Provider == ModelProviderIds.OllamaLocal && !workerGpu.Explicit
      && workerGpu.UsesMultipleVulkanDevices
      && string.Equals(workerRuntime, "vulkan", StringComparison.Ordinal)
      && supervisorGpu.Explicit;
    _logger.LogInformation(
      "Supervision route resolved Worker {WorkerModel} to {WorkerGpu} ({WorkerDevice}, {WorkerRuntime}) and Supervisor {SupervisorModel} to {SupervisorGpu} ({SupervisorDevice}, {SupervisorRuntime}).",
      model.Name,
      workerGpu.GpuSelection,
      workerGpu.DeviceName ?? "runtime-managed",
      workerRuntime,
      supervisorModel.Name,
      supervisorGpu.GpuSelection,
      supervisorGpu.DeviceName ?? "runtime-managed",
      supervisorRuntime
    );

    return new SupervisionRouteResolution(
      active.Id,
      conversationSessionId,
      active.HistoryEnabled,
      new SupervisionRouteSnapshot(
        model.Provider,
        model.Name,
        RouteRevision(model),
        harness.Definition.Id,
        harness.Availability.Version,
        NormalizeEndpoint(
          workerEndpoint
        ),
        SupervisionRequestPolicy.WorkspacePathHash(active.Path),
        workerGpu.GpuSelection,
        workerGpu.DeviceId,
        workerGpu.DeviceName,
        workerRuntime,
        supervisorModel.Provider,
        supervisorModel.Name,
        RouteRevision(supervisorModel),
        NormalizeEndpoint(supervisorEndpoint),
        supervisorGpu.GpuSelection,
        supervisorGpu.DeviceId,
        supervisorGpu.DeviceName,
        supervisorRuntime,
        gpuPlacementConflict,
        workerRouteGpu,
        settings.DefaultGpu,
        WorkerContextWindowOverrideTokens: request.ContextWindowOverrideTokens,
        SupervisorHarness: supervisorHarness == harness ? null : supervisorHarness.Definition.Id,
        SupervisorHarnessVersion: supervisorHarness == harness ? null : supervisorHarness.Availability.Version
      )
    );
  }

  public Task<SupervisionResumeEligibility> EvaluateResumeAsync(
    DurableSupervisionCheckpoint checkpoint,
    CancellationToken cancellationToken
  )
  {
    return EvaluateRouteAsync(
      checkpoint,
      requireDurableHistory: true,
      cancellationToken
    );
  }

  public Task<SupervisionResumeEligibility> EvaluateExecutionAsync(
    DurableSupervisionCheckpoint checkpoint,
    CancellationToken cancellationToken
  )
  {
    return EvaluateRouteAsync(
      checkpoint,
      requireDurableHistory: false,
      cancellationToken
    );
  }

  private async Task<SupervisionResumeEligibility> EvaluateRouteAsync(
    DurableSupervisionCheckpoint checkpoint,
    bool requireDurableHistory,
    CancellationToken cancellationToken
  )
  {
    try
    {
      var active = await _workspaces.GetActiveDataAsync(
        cancellationToken
      );
      if (
        active is null
        || !string.Equals(
          active.Id,
          checkpoint.WorkspaceId,
          StringComparison.Ordinal
        )
      )
      {
        return Ineligible(
          "The checkpoint workspace is not the active trusted workspace."
        );
      }

      if (requireDurableHistory && !active.HistoryEnabled)
      {
        return Ineligible(
          "Local history is disabled for the checkpoint workspace."
        );
      }

      var pathHash = SupervisionRequestPolicy.WorkspacePathHash(active.Path);
      if (!string.Equals(
        pathHash,
        checkpoint.Route.WorkspacePathSha256,
        StringComparison.Ordinal
      ))
      {
        return Ineligible(
          "The canonical trusted workspace path changed."
        );
      }

      var settings = await _settings.GetAsync(
        cancellationToken
      );
      var endpoint = new Uri(
        settings.OllamaUrl,
        UriKind.Absolute
      );
      var expectedSupervisorModel = string.Equals(
        settings.SupervisorModel,
        SupervisorModelSelection.SameAsWorker,
        StringComparison.Ordinal
      )
        ? checkpoint.Route.Model
        : ProviderModelReference.Parse(settings.SupervisorModel).Qualified;
      if (!string.Equals(
        expectedSupervisorModel,
        checkpoint.Route.EffectiveSupervisorModel,
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return Ineligible(
          "The configured Supervisor model changed."
        );
      }
      var installed = await _ollama.GetModelsAsync(endpoint, cancellationToken);
      var model = installed.SingleOrDefault(item => item.Provider == checkpoint.Route.Provider
        && string.Equals(item.Name, checkpoint.Route.Model, StringComparison.OrdinalIgnoreCase));
      var supervisorModel = installed.SingleOrDefault(item => item.Provider == checkpoint.Route.EffectiveSupervisorProvider
        && string.Equals(item.Name, checkpoint.Route.EffectiveSupervisorModel, StringComparison.OrdinalIgnoreCase));
      if (model is null || RouteRevision(model) != checkpoint.Route.ModelDigest)
        return Ineligible("The exact Worker model or catalog revision is unavailable or changed.");
      if (supervisorModel is null || RouteRevision(supervisorModel) != checkpoint.Route.EffectiveSupervisorModelDigest)
        return Ineligible("The exact Supervisor model or catalog revision is unavailable or changed.");
      var workerGpu = await ResolveGpuAsync(settings, model,
        checkpoint.Route.WorkerInheritedGpuSelection ?? settings.DefaultGpu, cancellationToken);
      var supervisorGpu = await ResolveGpuAsync(settings, supervisorModel,
        checkpoint.Route.SupervisorInheritedGpuSelection ?? checkpoint.Route.WorkerInheritedGpuSelection ?? settings.DefaultGpu,
        cancellationToken);
      if (
        checkpoint.Route.WorkerInheritedGpuSelection is not null
        && (
          !string.Equals(
            workerGpu.GpuSelection,
            checkpoint.Route.WorkerGpuSelection,
            StringComparison.Ordinal
          )
          || !string.Equals(
            workerGpu.DeviceId,
            checkpoint.Route.WorkerGpuDeviceId,
            StringComparison.OrdinalIgnoreCase
          )
        )
      )
      {
        return Ineligible(
          "The resolved Worker GPU affinity changed."
        );
      }
      if (
        checkpoint.Route.SupervisorInheritedGpuSelection is not null
        && (
          !string.Equals(
            supervisorGpu.GpuSelection,
            checkpoint.Route.SupervisorGpuSelection,
            StringComparison.Ordinal
          )
          || !string.Equals(
            supervisorGpu.DeviceId,
            checkpoint.Route.SupervisorGpuDeviceId,
            StringComparison.OrdinalIgnoreCase
          )
        )
      )
      {
        return Ineligible(
          "The resolved Supervisor GPU affinity changed."
        );
      }
      var workerEndpoint = await ResolveEndpointAsync(settings, model, workerGpu, cancellationToken);
      var supervisorEndpoint = await ResolveEndpointAsync(settings, supervisorModel, supervisorGpu, cancellationToken);
      if (!string.Equals(
        NormalizeEndpoint(
          workerEndpoint
        ),
        checkpoint.Route.OllamaEndpoint,
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return Ineligible(
          "The configured Worker provider endpoint changed."
        );
      }
      if (!string.Equals(
        NormalizeEndpoint(supervisorEndpoint),
        checkpoint.Route.EffectiveSupervisorOllamaEndpoint,
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return Ineligible(
          "The configured Supervisor provider endpoint changed."
        );
      }

      var harness = await ResolveHarnessAsync(
        checkpoint.Route.Harness,
        checkpoint.Route.Provider, cancellationToken
      );
      if (!string.Equals(
        harness.Availability.Version ?? "unavailable",
        checkpoint.Route.HarnessVersion,
        StringComparison.Ordinal
      ))
      {
        return Ineligible(
          "The selected harness version changed."
        );
      }

      var supervisorHarness = checkpoint.Route.SupervisorHarness is { } supervisorHarnessId
        ? await ResolveHarnessAsync(supervisorHarnessId, checkpoint.Route.EffectiveSupervisorProvider, cancellationToken)
        : harness;
      if (!SupportsProvider(supervisorHarness.Definition, checkpoint.Route.EffectiveSupervisorProvider))
        return Ineligible("The recorded Supervisor harness no longer supports the Supervisor provider.");
      if (!string.Equals(supervisorHarness.Availability.Version, checkpoint.Route.EffectiveSupervisorHarnessVersion,
        StringComparison.Ordinal))
        return Ineligible("The recorded Supervisor harness version changed.");

      return new SupervisionResumeEligibility(
        true,
        null
      );
    }
    catch (Exception exception) when (
      exception is OllamaProviderException
      or CloudProviderException
      or SupervisionException
      or ModelGpuAffinityException
      or UriFormatException
      or IOException
      or UnauthorizedAccessException
    )
    {
      return Ineligible(
        $"Resume validation failed: {exception.Message}"
      );
    }
  }

  private async Task<HarnessStatus> ResolveHarnessAsync(
    string harnessId,
    string provider,
    CancellationToken cancellationToken
  )
  {
    if (
      string.IsNullOrWhiteSpace(
        harnessId
      )
      || !_harnesses.TryGetAdapter(
        harnessId.Trim(),
        out var adapter
      )
    )
    {
      throw new SupervisionException(
        "supervision-harness-unavailable",
        "supervision-route",
        "The selected harness is not registered.",
        true,
        409
      );
    }

    if (!SupportsProvider(adapter.Definition, provider))
    {
      throw new SupervisionException(
        "supervision-harness-provider-unsupported",
        "supervision-route",
        $"The {adapter.Definition.DisplayName} harness does not support {ModelProviderIds.DisplayName(provider)}. Choose a compatible model or harness.",
        false,
        409
      );
    }

    var availability = await adapter.GetAvailabilityAsync(
      cancellationToken
    );
    if (!availability.Available)
    {
      throw new SupervisionException(
        "supervision-harness-unavailable",
        "supervision-route",
        availability.Message
          ?? "The selected harness is unavailable.",
        true,
        409
      );
    }

    return new HarnessStatus(
      adapter.Definition,
      availability
    );
  }

  private static bool SupportsProvider(HarnessDefinition harness, string provider) =>
    (provider != ModelProviderIds.Strata || harness.Id == HarnessIds.Native)
    && (harness.SupportedProviders is not { Count: > 0 } supported || supported.Contains(provider, StringComparer.Ordinal));

  private static SupervisionResumeEligibility Ineligible(string reason)
  {
    return new SupervisionResumeEligibility(
      false,
      reason
    );
  }

  private Task<ModelGpuAffinityResolution> ResolveGpuAsync(ApplicationSettings settings, InstalledModel model,
    string inheritedGpu, CancellationToken cancellationToken) => model.Provider == ModelProviderIds.OllamaLocal
      ? _modelGpuAffinities.ResolveAsync(settings, model.Name, inheritedGpu, cancellationToken)
      : Task.FromResult(new ModelGpuAffinityResolution(model.Name, ModelGpuAffinitySelection.Auto, false,
        OllamaGpuSelection.Auto, null, null, "provider-managed", false));

  private async Task<Uri> ResolveEndpointAsync(ApplicationSettings settings, InstalledModel model,
    ModelGpuAffinityResolution gpu, CancellationToken cancellationToken)
  {
    if (model.Provider == ModelProviderIds.OllamaLocal)
      return _managedOllamaServers.Plan(new Uri(settings.OllamaUrl), gpu.GpuSelection, settings.DefaultGpu,
        ModelRuntimePerformance.ResolveKvCacheType(settings, model.Name, model.Digest)).Endpoint;
    if (model.Provider == ModelProviderIds.Strata)
      return await _strata.PlanEndpointAsync(ProviderModelReference.Parse(model.Name), cancellationToken);
    if (model.Provider == ModelProviderIds.Seppia)
      return (await _seppia.ResolveAsync(ProviderModelReference.Parse(model.Name), cancellationToken)).Endpoint;
    try
    {
      var provider = await _cloudProviders.OpenAsync(model.Provider, cancellationToken);
      return provider.Adapter.InferenceEndpoint;
    }
    catch (CloudProviderException exception)
    {
      throw new SupervisionException(exception.Code, "supervision-route", exception.Message,
        exception.Retryable, exception.HttpStatus ?? 409, exception);
    }
  }

  private string ResolveRuntime(ApplicationSettings settings, InstalledModel model, ModelGpuAffinityResolution gpu) =>
    model.Provider == ModelProviderIds.OllamaLocal
      ? _managedOllamaServers.Plan(new Uri(settings.OllamaUrl), gpu.GpuSelection, settings.DefaultGpu,
        ModelRuntimePerformance.ResolveKvCacheType(settings, model.Name, model.Digest)).Backend ?? gpu.Backend ?? "auto"
      : "provider-managed";

  private static string RouteRevision(InstalledModel model) => !string.IsNullOrWhiteSpace(model.Digest)
    ? model.Digest : model.Provider == ModelProviderIds.OllamaLocal ? "unavailable" : "catalog-unversioned";

  private static string NormalizeEndpoint(Uri endpoint)
  {
    return endpoint.AbsoluteUri.TrimEnd(
      '/'
    );
  }
}
