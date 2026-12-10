using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Providers.Cloud;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Runtime;
using AgenticRouter.Api.Usage;

namespace AgenticRouter.Api.Providers;

public sealed class ProviderDispatchClient : IOllamaClient
{
  private readonly OllamaClient _ollama;
  private readonly ICloudProviderRegistry _cloudProviders;
  private readonly IUsageRecorder _usageRecorder;
  private readonly ITokenEstimator _tokenEstimator;
  private readonly IHostWebSearchService _webSearch;
  private readonly IProviderRetryPolicy _retryPolicy;
  private readonly IProviderHealthMonitor _health;
  private readonly ISettingsStore _settingsStore;
  private readonly StrataRuntime _strata;
  private readonly SeppiaConnection _seppia;
  private readonly SeppiaRuntime _seppiaRuntime;
  private readonly IHttpClientFactory _http;

  public ProviderDispatchClient(
    OllamaClient ollama,
    ICloudProviderRegistry cloudProviders,
    IUsageRecorder usageRecorder,
    ITokenEstimator tokenEstimator,
    IHostWebSearchService webSearch,
    IProviderRetryPolicy retryPolicy,
    IProviderHealthMonitor health,
    ISettingsStore settingsStore,
    StrataRuntime strata,
    SeppiaConnection seppia,
    SeppiaRuntime seppiaRuntime,
    IHttpClientFactory http
  )
  {
    _ollama = ollama;
    _cloudProviders = cloudProviders;
    _usageRecorder = usageRecorder;
    _tokenEstimator = tokenEstimator;
    _webSearch = webSearch;
    _retryPolicy = retryPolicy;
    _health = health;
    _settingsStore = settingsStore;
    _strata = strata;
    _seppia = seppia;
    _seppiaRuntime = seppiaRuntime;
    _http = http;
  }

  public async Task<IReadOnlyList<InstalledModel>> GetModelsAsync(
    Uri baseUri,
    CancellationToken cancellationToken
  )
  {
    var cloud = await _cloudProviders.GetSelectableModelsAsync(
      cancellationToken
    );
    var strata = await _strata.GetProfilesAsync(cancellationToken);
    var seppia = await _seppia.GetModelsAsync(cancellationToken);
    IReadOnlyList<InstalledModel> local;

    try
    {
      local = await _ollama.GetModelsAsync(
        baseUri,
        cancellationToken
      );
      _health.ObserveModelRefresh(
        ModelProviderIds.OllamaLocal,
        true,
        "ollama-api",
        200,
        null
      );
    }
    catch (OllamaProviderException exception)
    {
      _health.ObserveModelRefresh(
        ModelProviderIds.OllamaLocal,
        false,
        "ollama-api",
        exception.HttpStatus,
        exception.Stage
      );
      if (cloud.Count == 0 && strata.Count == 0 && seppia.Count == 0)
      {
        throw;
      }
      local = [];
    }

    var installed = local.Concat(strata.Select(profile => profile.Model)).Concat(seppia);
    return installed.Concat(cloud).ToArray();
  }

  private async Task<CloudProviderSession> OpenInferenceAsync(ProviderModelReference reference,
    ProviderCallContext usageContext, CancellationToken cancellationToken)
  {
    if (reference.ProviderId == ModelProviderIds.Seppia)
    {
      var seppia = await _seppia.ResolveAsync(reference, cancellationToken);
      return new(new SeppiaProvider(_http, _seppiaRuntime, seppia, usageContext.ContextWindowOverrideTokens), "");
    }
    if (reference.ProviderId != ModelProviderIds.Strata)
      return await _cloudProviders.OpenAsync(reference.ProviderId, cancellationToken);
    var target = await _strata.ResolveAsync(reference, cancellationToken);
    return new(new StrataProvider(_http, _strata, target), target.Profile.Key ?? "");
  }

  public Task<string> ClassifyAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    return reference.IsLocal
      ? _ollama.ClassifyAsync(
        baseUri,
        model,
        messages,
        usageContext,
        cancellationToken
      )
      : GenerateCloudStructuredAsync(
        reference,
        messages,
        null,
        "router-classification",
        usageContext,
        cancellationToken
      );
  }

  public Task<string> GenerateJsonAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    string stage,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    return reference.IsLocal
      ? _ollama.GenerateJsonAsync(
        baseUri,
        model,
        messages,
        stage,
        usageContext,
        cancellationToken
      )
      : GenerateCloudStructuredAsync(
        reference,
        messages,
        null,
        stage,
        usageContext,
        cancellationToken
      );
  }

  public async Task<string> GenerateTextAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    string stage,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    if (reference.UsesManagedLocalProvider)
    {
      var response = await GenerateToolCallAsync(baseUri, model,
        messages.Select(message => new OllamaToolMessage(message.Role, message.Content)).ToArray(), [],
        stage, usageContext, cancellationToken);
      return response.Content ?? "";
    }
    return await (reference.IsLocal
      ? _ollama.GenerateTextAsync(
        baseUri,
        model,
        messages,
        stage,
        usageContext,
        cancellationToken
      )
      : GenerateCloudStructuredAsync(
        reference,
        messages,
        null,
        stage,
        usageContext,
        cancellationToken
      ));
  }

  public Task<string> GenerateStructuredAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    JsonElement schema,
    string stage,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken,
    Action<ProviderTokenUsage?>? usageObserver = null,
    ProviderChatOptions? options = null
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    return reference.IsLocal
      ? _ollama.GenerateStructuredAsync(
        baseUri,
        model,
        messages,
        schema,
        stage,
        usageContext,
        cancellationToken,
        usageObserver,
        options
      )
      : GenerateCloudStructuredAsync(
        reference,
        messages,
        schema,
        stage,
        usageContext,
        cancellationToken,
        usageObserver,
        options
      );
  }

  public async Task<OllamaToolResponse> GenerateToolCallAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<OllamaToolMessage> messages,
    IReadOnlyList<OllamaToolDefinition> tools,
    string stage,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken,
    Func<string, CancellationToken, ValueTask>? onThinkingDelta = null,
    Func<string, CancellationToken, ValueTask>? onContentDelta = null,
    bool toolOutput = true,
    string? requestedEffort = null,
    ProviderGenerationProfile? generationProfile = null,
    ProviderChatOptions? options = null
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    if (reference.IsLocal)
    {
      return await _ollama.GenerateToolCallAsync(
        baseUri,
        model,
        messages,
        tools,
        stage,
        usageContext,
        cancellationToken,
        onThinkingDelta,
        onContentDelta,
        toolOutput,
        requestedEffort,
        generationProfile
      );
    }

    var operationStopwatch = Stopwatch.StartNew();
    generationProfile = await ApplyExecutionOutputBudgetAsync(reference, usageContext,
      generationProfile ?? ProviderGenerationProfiles.Deterministic, cancellationToken);
    if (reference.UsesManagedLocalProvider && generationProfile.Thinking == InferenceThinkingModes.Auto
      && requestedEffort is not null)
    {
      generationProfile = generationProfile with
      {
        Thinking = requestedEffort == ModelEffortLevels.None ? InferenceThinkingModes.Disabled : requestedEffort
      };
    }
    var estimatedInput = _tokenEstimator.EstimateToolMessages(
      messages
    ) + tools.Sum(
      tool => _tokenEstimator.EstimateText(
        tool.Name
      ) + _tokenEstimator.EstimateText(
        tool.Description
      ) + _tokenEstimator.EstimateText(
        tool.Parameters.GetRawText()
      )
    );
    CloudProviderSession? session = null;
    string? retryActivity = null;

    for (var attempt = 1; ; attempt++)
    {
      var attemptStopwatch = Stopwatch.StartNew();
      using var inference = new InferenceObservation(usageContext.ProgressObserver, usageContext.FirstInferenceTokenObserver);
      CloudCallResult<OllamaToolResponse>? result = null;

      try
      {
        session ??= await OpenInferenceAsync(
          reference,
          usageContext,
          cancellationToken
        );
        inference.Dispatch();
        var streamed = session.Adapter is ManagedChatCompletionsProvider && (onThinkingDelta is not null || onContentDelta is not null);
        result = streamed && session.Adapter is ManagedChatCompletionsProvider managed
          ? await managed.StreamToolCallAsync(session.ApiKey, messages, tools, stage, generationProfile,
            onThinkingDelta, onContentDelta, inference, cancellationToken)
          : await session.Adapter.GenerateToolCallAsync(
          session.ApiKey,
          reference.ModelId,
          messages,
          tools,
          stage,
          generationProfile,
          cancellationToken,
          (options ?? ProviderChatOptions.Empty) with
          {
            ProviderProgress = usageContext.ProgressObserver,
            RequestProviderRetry = usageContext.RequestProviderRetry
          }
        );
        if (reference.ProviderId == ModelProviderIds.OpenAi) inference.CompleteRequest();
        await RecordAsync(
          usageContext,
          reference,
          attemptStopwatch,
          UsageStatuses.Success,
          result.Usage,
          estimatedInput,
          _tokenEstimator.EstimateToolResponse(
            result.Value
          ),
          result.RateLimit,
          activity: result.Activity,
          inference: inference
        );
        _health.ObserveSuccess(
          reference.ProviderId,
          reference.ModelId,
          attemptStopwatch.Elapsed,
          attemptStopwatch.Elapsed,
          result.Usage,
          result.RateLimit,
          session.Adapter.ProtocolVersion,
          "provider-request"
        );
        var response = result.Value with
        {
          Usage = result.Usage,
          RetryActivity = retryActivity,
          Citations = result.Citations,
          Activity = result.Activity
        };
        if (
          !streamed && onContentDelta is not null
          && response.ToolCalls.Count == 0
          && !string.IsNullOrEmpty(
            response.Content
          )
        )
        {
          await onContentDelta(
            response.Content,
            cancellationToken
          );
        }
        return response;
      }
      catch (CloudProviderException exception)
      {
        var decision = _retryPolicy.Decide(
          exception,
          attempt,
          operationStopwatch.Elapsed,
          cancellationToken
        );
        await RecordAsync(
          usageContext,
          reference,
          attemptStopwatch,
          cancellationToken.IsCancellationRequested
            ? UsageStatuses.Cancellation
            : UsageStatuses.Failure,
          result?.Usage,
          estimatedInput,
          0,
          exception.RateLimit,
          exception.Code,
          exception.HttpStatus,
          inference: inference
        );
        _health.ObserveFailure(
          reference.ProviderId,
          reference.ModelId,
          attemptStopwatch.Elapsed,
          exception,
          decision,
          session?.Adapter.ProtocolVersion ?? "provider-resolution",
          "provider-request"
        );

        if (
          !decision.Retry
          || string.Equals(
            stage,
            "chat-read-only-tools",
            StringComparison.Ordinal
          )
            && exception.HttpStatus == (int)HttpStatusCode.TooManyRequests
            && exception.RetryAfter is null
        )
        {
          throw new RoutedProviderException(
            exception
          );
        }

        await Task.Delay(
          decision.Delay,
          cancellationToken
        );
        retryActivity =
          $"Provider retry {decision.Attempt + 1} of {decision.MaximumAttempts}: "
          + $"{decision.Category}; waited {Math.Ceiling(decision.Delay.TotalMilliseconds)} ms.";
      }
      catch (OperationCanceledException)
      {
        await RecordAsync(
          usageContext,
          reference,
          attemptStopwatch,
          UsageStatuses.Cancellation,
          result?.Usage,
          estimatedInput,
          0,
          result?.RateLimit,
          inference: inference
        );
        throw;
      }
    }
  }

  public async Task<OllamaModelCapabilities> GetModelCapabilitiesAsync(
    Uri baseUri,
    string model,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    if (reference.IsLocal)
    {
      return await _ollama.GetModelCapabilitiesAsync(
        baseUri,
        model,
        cancellationToken
      );
    }

    if (reference.UsesManagedLocalProvider)
    {
      var caps = await ManagedCapabilitiesAsync(reference, cancellationToken);
      var labels = new List<string> { "chat", "streaming" };
      if (caps.NativeTools) labels.Add("tools");
      if (caps.Reasoning) labels.Add("thinking");
      if (caps.Vision) labels.Add("vision");
      return new(model, labels, caps.NativeTools, caps.ContextTokens, caps.ThinkingModes);
    }

    var installed = await _cloudProviders.GetSelectableModelsAsync(
      cancellationToken
    );
    var match = installed.FirstOrDefault(
      candidate => string.Equals(
        candidate.Name,
        model,
        StringComparison.Ordinal
      )
    );

    if (match is null)
    {
      throw new RoutedProviderException(
        new CloudProviderException(
          "model-unavailable",
          "model-capabilities",
          reference.ProviderId,
          reference.ModelId,
          "The cloud model is unavailable or the provider has not been refreshed.",
          404,
          false
        )
      );
    }

    var capabilities = new List<string>();

    if (match.Capabilities?.Chat == true)
    {
      capabilities.Add(
        "chat"
      );
    }

    if (match.Capabilities?.Streaming == true)
    {
      capabilities.Add(
        "streaming"
      );
    }

    if (match.Capabilities?.NativeTools == true)
    {
      capabilities.Add(
        "tools"
      );
    }

    if (match.Capabilities?.Vision == true)
    {
      capabilities.Add(
        "vision"
      );
    }

    return new OllamaModelCapabilities(
      model,
      capabilities,
      match.Capabilities?.NativeTools == true
    );
  }

  public async Task<OllamaModelMetadata> GetModelMetadataAsync(
    Uri baseUri,
    string model,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    if (reference.UsesManagedLocalProvider)
    {
      var caps = await ManagedCapabilitiesAsync(reference, cancellationToken);
      return new(model, caps.ContextTokens, null, null, null, null, [], caps.Reasoning, caps.ThinkingModes);
    }

    if (!reference.IsLocal)
    {
      throw new OllamaRuntimeProfileException(
        "model-metadata-unavailable",
        "Runtime profile metadata is available only for Ollama Local models.",
        "model-metadata-inspection",
        model,
        null,
        "unknown",
        null,
        null,
        false,
        "The selected provider is not ollama-local."
      );
    }

    return await _ollama.GetModelMetadataAsync(
      baseUri,
      reference.ModelId,
      cancellationToken
    );
  }

  public async Task<ProviderModelCapabilities> GetProviderModelCapabilitiesAsync(
    Uri baseUri,
    string model,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    if (reference.UsesManagedLocalProvider)
      return await ManagedCapabilitiesAsync(reference, cancellationToken);

    if (reference.IsLocal)
    {
      var capabilities = await _ollama.GetProviderModelCapabilitiesAsync(
        baseUri,
        model,
        cancellationToken
      );
      var applicationWebSearch = capabilities.NativeTools
        && await _webSearch.IsAvailableAsync(
          cancellationToken
        );
      return capabilities with
      {
        WebSearch = applicationWebSearch,
        ApplicationWebSearch = applicationWebSearch,
        Citations = applicationWebSearch
      };
    }

    var installed = await _cloudProviders.GetSelectableModelsAsync(
      cancellationToken
    );
    var match = installed.FirstOrDefault(
      candidate => string.Equals(
        candidate.Name,
        model,
        StringComparison.Ordinal
      )
    );

    if (match?.Capabilities is null)
    {
      throw new CapabilityException(
        "unknown-capability",
        "model-capabilities",
        "The selected model does not expose authoritative capability metadata.",
        "The cached provider model entry has no capability contract.",
        reference.ProviderId,
        reference.ModelId,
        400,
        false
      );
    }

    return match.Capabilities;
  }

  public Task<string> GetVersionAsync(
    Uri baseUri,
    CancellationToken cancellationToken
  )
  {
    return _ollama.GetVersionAsync(
      baseUri,
      cancellationToken
    );
  }

  public async Task<string> GetProtocolVersionAsync(
    Uri baseUri,
    string model,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    if (reference.ProviderId == ModelProviderIds.Seppia)
    {
      var seppia = await _seppia.ResolveAsync(reference, cancellationToken);
      return seppia.Managed ? _seppiaRuntime.EngineVersion ?? "seppia-version-unavailable" : "seppia-chat-completions-v1";
    }
    if (reference.ProviderId == ModelProviderIds.Strata)
      return await _strata.GetVersionAsync(reference, cancellationToken) ?? "strata-version-unavailable";

    if (reference.IsLocal)
    {
      return await _ollama.GetProtocolVersionAsync(
        baseUri,
        model,
        cancellationToken
      );
    }

    var session = await _cloudProviders.OpenAsync(
      reference.ProviderId,
      cancellationToken
    );
    return session.Adapter.ProtocolVersion;
  }

  public Task<IReadOnlyList<OllamaRunningModel>> GetRunningModelsAsync(
    Uri baseUri,
    CancellationToken cancellationToken
  )
  {
    return _ollama.GetRunningModelsAsync(
      baseUri,
      cancellationToken
    );
  }

  public Task UnloadModelAtEndpointAsync(Uri endpoint, string model, CancellationToken cancellationToken)
    => _ollama.UnloadModelAtEndpointAsync(endpoint, model, cancellationToken);

  public Task<IAsyncDisposable> ReserveInferenceAsync(Uri endpoint, string model, CancellationToken cancellationToken) =>
    _ollama.ReserveInferenceAsync(endpoint, model, cancellationToken);

  public Task SetModelResidencyAsync(
    Uri baseUri,
    string model,
    int keepAlive,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    return reference.IsLocal
      ? _ollama.SetModelResidencyAsync(
        baseUri,
        reference.ModelId,
        keepAlive,
        cancellationToken
      )
      : Task.CompletedTask;
  }

  public Task SetModelResidencyAsync(
    Uri baseUri,
    string model,
    int keepAlive,
    int? contextTokens,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    return reference.IsLocal
      ? _ollama.SetModelResidencyAsync(
        baseUri,
        reference.ModelId,
        keepAlive,
        contextTokens,
        cancellationToken
      )
      : Task.CompletedTask;
  }

  public Task SetModelResidencyAsync(
    Uri baseUri,
    string model,
    int keepAlive,
    int? contextTokens,
    int? mainGpu,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(
      model
    );

    return reference.IsLocal
      ? _ollama.SetModelResidencyAsync(
        baseUri,
        reference.ModelId,
        keepAlive,
        contextTokens,
        mainGpu,
        cancellationToken
      )
      : Task.CompletedTask;
  }

  public Task SetModelResidencyAsync(
    Uri baseUri,
    string model,
    int keepAlive,
    int? contextTokens,
    int? mainGpu,
    string? gpuSelection,
    CancellationToken cancellationToken
  )
  {
    var reference = ProviderModelReference.Parse(model);
    return reference.IsLocal
      ? _ollama.SetModelResidencyAsync(
        baseUri,
        reference.ModelId,
        keepAlive,
        contextTokens,
        mainGpu,
        gpuSelection,
        cancellationToken
      )
      : Task.CompletedTask;
  }

  public async IAsyncEnumerable<OllamaChatUpdate> StreamChatAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    ProviderCallContext usageContext,
    ProviderChatOptions? options,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    options ??= ProviderChatOptions.Empty;
    var reference = ProviderModelReference.Parse(
      model
    );

    if (reference.IsLocal)
    {
      WebSearchContext? web = null;

      if (options.WebSearchEnabled)
      {
        web = await _webSearch.SearchAsync(
          messages.LastOrDefault(
            message => string.Equals(
              message.Role,
              "user",
              StringComparison.Ordinal
            )
          )?.Content ?? string.Empty,
          usageContext,
          cancellationToken
        );
        messages = messages.Concat(
          [
            new ChatMessage(
              "system",
              web.UntrustedContext
            )
          ]
        ).ToArray();
      }

      await foreach (var update in _ollama.StreamChatAsync(
        baseUri,
        model,
        messages,
        usageContext,
        options,
        cancellationToken
      ))
      {
        yield return update.Done && web is not null
          ? update with
          {
            Citations = web.Citations,
            Activity = web.Activity
          }
          : update;
      }

      yield break;
    }

    options = options with
    {
      GenerationProfile = await ApplyExecutionOutputBudgetAsync(
      reference, usageContext, options.EffectiveGenerationProfile, cancellationToken)
    };
    var operationStopwatch = Stopwatch.StartNew();
    var estimatedInput = _tokenEstimator.EstimateMessages(
      messages
    ) + options.Images.Sum(
      image => Math.Max(1_024L, (long)Math.Ceiling(image.Bytes.LongLength / 512d))
    );
    CloudProviderSession? session = null;

    for (var attempt = 1; ; attempt++)
    {
      var attemptStopwatch = Stopwatch.StartNew();
      using var inference = new InferenceObservation(usageContext.ProgressObserver, usageContext.FirstInferenceTokenObserver);
      var output = new System.Text.StringBuilder();
      ProviderTokenUsage? providerUsage = null;
      ProviderRateLimitSnapshot? rateLimit = null;
      ProviderActivityMetadata? activity = null;
      TimeSpan? timeToFirstChunk = null;
      var emitted = false;
      IAsyncEnumerator<OllamaChatUpdate>? updates = null;
      CloudProviderException? failure = null;
      var completed = false;

      try
      {
        session ??= await OpenInferenceAsync(
          reference,
          usageContext,
          cancellationToken
        );
        updates = session.Adapter.StreamChatAsync(
          session.ApiKey,
          reference.ModelId,
          messages,
          options,
          cancellationToken
        ).GetAsyncEnumerator(
          cancellationToken
        );
      }
      catch (CloudProviderException exception)
      {
        failure = exception;
      }

      await using (updates)
      {
        while (failure is null && !completed)
        {
          OllamaChatUpdate? update = null;

          try
          {
            if (updates is not null) inference.Dispatch();
            if (updates is null || !await updates.MoveNextAsync())
            {
              completed = true;
            }
            else
            {
              update = updates.Current;
            }
          }
          catch (CloudProviderException exception)
          {
            failure = exception;
          }
          catch (OperationCanceledException)
          {
            await RecordAsync(
              usageContext,
              reference,
              attemptStopwatch,
              UsageStatuses.Cancellation,
              providerUsage,
              estimatedInput,
              _tokenEstimator.EstimateText(
                output.ToString()
              ),
              rateLimit,
              inference: inference
            );
            throw;
          }

          if (update is null)
          {
            continue;
          }

          if (update.Done && (reference.ProviderId == ModelProviderIds.OpenAi || reference.UsesManagedLocalProvider))
            inference.CompleteRequest();

          timeToFirstChunk ??= attemptStopwatch.Elapsed;
          if (!string.IsNullOrEmpty(update.Delta) || !string.IsNullOrEmpty(update.ThinkingDelta))
            inference.ObserveToken();

          if (!string.IsNullOrEmpty(
            update.Delta
          ))
          {
            output.Append(
              update.Delta
            );
          }

          providerUsage = update.Usage
            ?? providerUsage;
          rateLimit = update.RateLimit
            ?? rateLimit;
          activity = update.Activity
            ?? activity;
          emitted = true;
          yield return update;
        }
      }

      if (failure is not null)
      {
        var evaluated = _retryPolicy.Decide(
          failure,
          attempt,
          operationStopwatch.Elapsed,
          cancellationToken
        );
        var decision = emitted
          ? evaluated with
          {
            Retry = false,
            Delay = TimeSpan.Zero,
            Reason = "A streaming response already emitted content; replay is unsafe."
          }
          : evaluated;
        await RecordFailureAsync(
          usageContext,
          reference,
          attemptStopwatch,
          estimatedInput,
          _tokenEstimator.EstimateText(
            output.ToString()
          ),
          providerUsage,
          failure,
          cancellationToken,
          rateLimit,
          inference: inference
        );
        _health.ObserveFailure(
          reference.ProviderId,
          reference.ModelId,
          attemptStopwatch.Elapsed,
          failure,
          decision,
          session?.Adapter.ProtocolVersion ?? "provider-resolution",
          "provider-stream"
        );

        if (!decision.Retry)
        {
          throw new RoutedProviderException(
            failure
          );
        }

        yield return new OllamaChatUpdate(
          false,
          null,
          RetryActivity:
          $"Provider retry {decision.Attempt + 1} of {decision.MaximumAttempts}: "
            + $"{decision.Category}; waiting {Math.Ceiling(decision.Delay.TotalMilliseconds)} ms."
        );
        await Task.Delay(
          decision.Delay,
          cancellationToken
        );
        continue;
      }

      await RecordAsync(
        usageContext,
        reference,
        attemptStopwatch,
        UsageStatuses.Success,
        providerUsage,
        estimatedInput,
        _tokenEstimator.EstimateText(
          output.ToString()
        ),
        rateLimit,
        activity: MergeActivity(
          activity,
          options
        ),
        inference: inference
      );
      _health.ObserveSuccess(
        reference.ProviderId,
        reference.ModelId,
        attemptStopwatch.Elapsed,
        timeToFirstChunk,
        providerUsage,
        rateLimit,
        session!.Adapter.ProtocolVersion,
        "provider-stream"
      );
      yield break;
    }
  }

  private async Task<ProviderModelCapabilities> ManagedCapabilitiesAsync(ProviderModelReference reference, CancellationToken cancellationToken) =>
    reference.ProviderId == ModelProviderIds.Seppia
      ? (await _seppia.ResolveAsync(reference, cancellationToken)).Model.Capabilities!
      : await _strata.GetCapabilitiesAsync(reference, cancellationToken);

  private async Task<ProviderGenerationProfile> ApplyExecutionOutputBudgetAsync(
    ProviderModelReference reference, ProviderCallContext usageContext,
    ProviderGenerationProfile profile, CancellationToken cancellationToken)
  {
    if (usageContext.ExecutionSessionId is null) return profile;
    var settings = await _settingsStore.GetAsync(cancellationToken);
    var declaredContext = reference.UsesManagedLocalProvider
      ? (await ManagedCapabilitiesAsync(reference, cancellationToken)).ContextTokens
      : (await _cloudProviders.GetCachedModelsAsync(reference.ProviderId, cancellationToken))
        .FirstOrDefault(model => model.Name == reference.Qualified)?.Capabilities?.ContextTokens;
    var contextTokens = new[] { usageContext.RuntimeContextTokens ?? settings.Context.DefaultContextTokens,
      settings.Context.ProviderContextTokens, declaredContext ?? int.MaxValue,
      profile.MaximumContextTokens ?? int.MaxValue, usageContext.ContextWindowOverrideTokens ?? int.MaxValue }.Min();
    return profile with
    {
      MaximumOutputTokens = Math.Min(
        ExecutionProgressPolicy.OutputTokenLimit(contextTokens),
        usageContext.ContextRecoveryOutputLimit ?? int.MaxValue
      )
    };
  }

  private async Task<string> GenerateCloudStructuredAsync(
    ProviderModelReference reference,
    IReadOnlyList<ChatMessage> messages,
    JsonElement? schema,
    string stage,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken,
    Action<ProviderTokenUsage?>? usageObserver = null,
    ProviderChatOptions? options = null
  )
  {
    options ??= ProviderChatOptions.Empty;
    options = options with
    {
      GenerationProfile = await ApplyExecutionOutputBudgetAsync(
        reference, usageContext, options.EffectiveGenerationProfile, cancellationToken),
      ProviderProgress = usageContext.ProgressObserver,
      RequestProviderRetry = usageContext.RequestProviderRetry
    };
    var operationStopwatch = Stopwatch.StartNew();
    var estimatedInput = _tokenEstimator.EstimateMessages(
      messages
    );
    CloudProviderSession? session = null;

    for (var attempt = 1; ; attempt++)
    {
      var attemptStopwatch = Stopwatch.StartNew();
      using var inference = new InferenceObservation(usageContext.ProgressObserver, usageContext.FirstInferenceTokenObserver);
      CloudCallResult<string>? result = null;

      try
      {
        session ??= await OpenInferenceAsync(
          reference,
          usageContext,
          cancellationToken
        );
        inference.Dispatch();
        result = await session.Adapter.GenerateStructuredAsync(
          session.ApiKey,
          reference.ModelId,
          messages,
          schema,
          stage,
          options,
          cancellationToken
        );
        if (reference.ProviderId == ModelProviderIds.OpenAi) inference.CompleteRequest();
        await RecordAsync(
          usageContext,
          reference,
          attemptStopwatch,
          UsageStatuses.Success,
          result.Usage,
          estimatedInput,
          _tokenEstimator.EstimateText(
            result.Value
          ),
          result.RateLimit,
          activity: result.Activity,
          inference: inference
        );
        _health.ObserveSuccess(
          reference.ProviderId,
          reference.ModelId,
          attemptStopwatch.Elapsed,
          attemptStopwatch.Elapsed,
          result.Usage,
          result.RateLimit,
          session.Adapter.ProtocolVersion,
          "provider-request"
        );
        usageObserver?.Invoke(
          result.Usage
        );
        return result.Value;
      }
      catch (CloudProviderException exception)
      {
        var decision = _retryPolicy.Decide(
          exception,
          attempt,
          operationStopwatch.Elapsed,
          cancellationToken
        );
        await RecordAsync(
          usageContext,
          reference,
          attemptStopwatch,
          cancellationToken.IsCancellationRequested
            ? UsageStatuses.Cancellation
            : UsageStatuses.Failure,
          result?.Usage,
          estimatedInput,
          0,
          exception.RateLimit,
          exception.Code,
          exception.HttpStatus,
          inference: inference
        );
        _health.ObserveFailure(
          reference.ProviderId,
          reference.ModelId,
          attemptStopwatch.Elapsed,
          exception,
          decision,
          session?.Adapter.ProtocolVersion ?? "provider-resolution",
          "provider-request"
        );

        if (!decision.Retry)
        {
          throw new RoutedProviderException(
            exception
          );
        }

        await Task.Delay(
          decision.Delay,
          cancellationToken
        );
      }
      catch (OperationCanceledException)
      {
        await RecordAsync(
          usageContext,
          reference,
          attemptStopwatch,
          UsageStatuses.Cancellation,
          result?.Usage,
          estimatedInput,
          0,
          result?.RateLimit,
          inference: inference
        );
        throw;
      }
    }
  }

  private Task RecordAsync(
    ProviderCallContext context,
    ProviderModelReference reference,
    Stopwatch stopwatch,
    string status,
    ProviderTokenUsage? usage,
    long estimatedInput,
    long estimatedOutput,
    ProviderRateLimitSnapshot? rateLimit,
    string? errorCode = null,
    int? httpStatus = null,
    ProviderActivityMetadata? activity = null,
    InferenceObservation? inference = null
  )
  {
    return _usageRecorder.RecordAsync(
      new UsageRecordRequest(
        context,
        reference.ProviderId,
        reference.ModelId,
        stopwatch.ElapsedMilliseconds,
        status,
        usage,
        estimatedInput,
        estimatedOutput,
        rateLimit,
        errorCode,
        httpStatus,
        activity,
        Inference: inference
      ),
      CancellationToken.None
    );
  }

  private static ProviderActivityMetadata MergeActivity(
    ProviderActivityMetadata? activity,
    ProviderChatOptions options
  )
  {
    return new ProviderActivityMetadata(
      ImageCount: options.Images.Count,
      ImageBytes: options.Images.Sum(
        image => image.Bytes.LongLength
      ),
      SearchQueryCount: activity?.SearchQueryCount ?? 0,
      GroundedRequestCount: activity?.GroundedRequestCount ?? 0,
      CitationCount: activity?.CitationCount ?? 0,
      ProviderSearchCost: activity?.ProviderSearchCost,
      Accuracy: activity?.Accuracy ?? UsageAccuracy.Exact,
      HostedWebSearchCallCount: activity?.HostedWebSearchCallCount ?? 0
    );
  }

  private Task RecordFailureAsync(
    ProviderCallContext context,
    ProviderModelReference reference,
    Stopwatch stopwatch,
    long estimatedInput,
    long estimatedOutput,
    ProviderTokenUsage? usage,
    CloudProviderException exception,
    CancellationToken cancellationToken,
    ProviderRateLimitSnapshot? observedRateLimit = null,
    InferenceObservation? inference = null
  )
  {
    return RecordAsync(
      context,
      reference,
      stopwatch,
      cancellationToken.IsCancellationRequested
        ? UsageStatuses.Cancellation
        : UsageStatuses.Failure,
      usage,
      estimatedInput,
      estimatedOutput,
      exception.RateLimit
        ?? observedRateLimit,
      exception.Code,
      exception.HttpStatus,
      inference: inference
    );
  }
}
