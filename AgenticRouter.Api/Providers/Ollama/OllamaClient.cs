using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Devices;
using AgenticRouter.Api.Runtime;
using AgenticRouter.Api.Usage;

namespace AgenticRouter.Api.Providers.Ollama;

public sealed class OllamaClient : IOllamaClient
{
  private static readonly TimeSpan DefaultProviderTimeout = TimeSpan.FromSeconds(
    100
  );

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
  };

  private readonly HttpClient _httpClient;
  private readonly ISettingsStore _settingsStore;
  private readonly ITokenEstimator _tokenEstimator;
  private readonly IUsageRecorder _usageRecorder;
  private readonly IOllamaManagedServerManager _managedServers;
  private readonly IModelGpuAffinityResolver _modelGpuAffinities;
  private readonly DirectModelResidency _residency;
  private readonly ILogger<OllamaClient> _logger;

  public OllamaClient(
    HttpClient httpClient,
    ISettingsStore settingsStore,
    ITokenEstimator tokenEstimator,
    IUsageRecorder usageRecorder,
    IOllamaManagedServerManager managedServers,
    IModelGpuAffinityResolver modelGpuAffinities,
    DirectModelResidency residency,
    ILogger<OllamaClient> logger
  )
  {
    _httpClient = httpClient;
    _settingsStore = settingsStore;
    _tokenEstimator = tokenEstimator;
    _usageRecorder = usageRecorder;
    _managedServers = managedServers;
    _modelGpuAffinities = modelGpuAffinities;
    _residency = residency;
    _logger = logger;
  }

  public Task<IReadOnlyList<InstalledModel>> GetModelsAsync(
    Uri baseUri,
    CancellationToken cancellationToken
  ) => ReadInstalledModelsAsync(baseUri, false, cancellationToken);

  internal Task<IReadOnlyList<InstalledModel>> GetInstalledModelIdentitiesAsync(
    Uri baseUri, CancellationToken cancellationToken
  ) => ReadInstalledModelsAsync(baseUri, true, cancellationToken);

  private async Task<IReadOnlyList<InstalledModel>> ReadInstalledModelsAsync(
    Uri baseUri, bool includeNonSelectable, CancellationToken cancellationToken
  )
  {
    using var request = new HttpRequestMessage(
      HttpMethod.Get,
      new Uri(
        baseUri,
        "/api/tags"
      )
    );
    using var response = await SendAsync(
      request,
      "model-discovery",
      cancellationToken
    );
    var payload = await response.Content.ReadFromJsonAsync<OllamaTagsResponse>(
      JsonOptions,
      cancellationToken
    ) ?? throw ProviderError(
      "model-discovery",
      "Ollama returned an empty model list.",
      "The /api/tags response body was empty.",
      (int)response.StatusCode
    );

    return payload.Models
      .Where(
        model => !string.IsNullOrWhiteSpace(
          model.Name
        ) && (includeNonSelectable || !model.Name.StartsWith(
          "functiongemma",
          StringComparison.OrdinalIgnoreCase
        ))
      )
      .Select(
        model => new InstalledModel(
          model.Name!,
          model.Size,
          model.ModifiedAt,
          model.Digest,
          AdapterGenerationParameters:
          [
            "temperature", "topP", "topK", "minP", "repeatPenalty", "repeatLastN", "seed",
            "maximumContextTokens", "maximumOutputTokens"
          ]
        )
      )
      .OrderBy(
        model => model.Name,
        StringComparer.OrdinalIgnoreCase
      )
      .ToArray();
  }

  public async IAsyncEnumerable<OllamaPullProgress> PullModelAsync(
    Uri baseUri,
    string model,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    var settings = await _settingsStore.GetAsync(cancellationToken);
    baseUri = (await _managedServers.ResolveAsync(
      baseUri,
      settings.DefaultGpu,
      settings.DefaultGpu,
      cancellationToken
    )).Endpoint;
    var payload = JsonSerializer.Serialize(
      new
      {
        model,
        stream = true
      },
      JsonOptions
    );
    using var request = new HttpRequestMessage(
      HttpMethod.Post,
      new Uri(
        baseUri,
        "/api/pull"
      )
    )
    {
      Content = new StringContent(
        payload,
        Encoding.UTF8,
        "application/json"
      )
    };
    using var response = await SendAsync(
      request,
      "model-pull",
      cancellationToken,
      HttpCompletionOption.ResponseHeadersRead,
      Timeout.InfiniteTimeSpan
    );
    await using var stream = await response.Content.ReadAsStreamAsync(
      cancellationToken
    );
    using var reader = new StreamReader(stream);

    while (await reader.ReadLineAsync(cancellationToken) is { } line)
    {
      if (string.IsNullOrWhiteSpace(line))
      {
        continue;
      }

      OllamaPullResponse update;
      try
      {
        update = JsonSerializer.Deserialize<OllamaPullResponse>(
          line,
          JsonOptions
        ) ?? throw new JsonException("The pull update was empty.");
      }
      catch (JsonException exception)
      {
        throw new OllamaProviderException(
          "model-pull",
          "Ollama returned an invalid model download update.",
          exception.Message,
          (int)response.StatusCode,
          false,
          exception
        );
      }

      if (!string.IsNullOrWhiteSpace(update.Error))
      {
        throw new OllamaProviderException(
          "model-pull",
          "Ollama could not download the selected model.",
          update.Error,
          (int)response.StatusCode,
          true
        );
      }

      yield return new OllamaPullProgress(
        update.Status ?? "Downloading",
        update.Digest,
        update.Total,
        update.Completed
      );
    }
  }

  public async Task<string> ClassifyAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken
  )
  {
    return await GenerateJsonAsync(
      baseUri,
      model,
      messages,
      "router-classification",
      usageContext,
      cancellationToken
    );
  }

  public async Task<string> GenerateJsonAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    string stage,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken
  )
  {
    return await GenerateAsync(
      baseUri,
      model,
      messages,
      stage,
      JsonSerializer.SerializeToElement(
        "json"
      ),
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
    return await GenerateAsync(
      baseUri,
      model,
      messages,
      stage,
      null,
      usageContext,
      cancellationToken
    );
  }

  public async Task<string> GenerateStructuredAsync(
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
    return await GenerateAsync(
      baseUri,
      model,
      messages,
      stage,
      schema,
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
    generationProfile ??= ProviderGenerationProfiles.Deterministic;
    var stopwatch = Stopwatch.StartNew();
    using var inference = new InferenceObservation(usageContext.ProgressObserver, usageContext.FirstInferenceTokenObserver);
    var estimatedInput = _tokenEstimator.EstimateToolMessages(
      messages
    ) + _tokenEstimator.EstimateText(
      JsonSerializer.Serialize(
        tools,
        JsonOptions
      )
    );
    long estimatedOutput = 0;
    ProviderTokenUsage? providerUsage = null;
    var status = UsageStatuses.Failure;
    OllamaRuntimeProfileError? runtimeFailure = null;

    try
    {
      var policy = await GetGenerationPolicyAsync(
        baseUri,
        model,
        usageContext,
        estimatedInput,
        toolOutput,
        generationProfile.MaximumContextTokens,
        generationProfile.MaximumOutputTokens,
        cancellationToken
      );
      var payload = CreateRequest(
        model,
        messages,
        onThinkingDelta is not null || onContentDelta is not null,
        null,
        new OllamaOptions(
          generationProfile.Temperature,
          policy.Resolution.EffectiveContextTokens,
          policy.OutputTokens,
          policy.MainGpu,
          generationProfile.TopP,
          generationProfile.RepeatPenalty,
          generationProfile.TopK,
          generationProfile.MinP,
          generationProfile.RepeatLastN,
          generationProfile.Seed,
          policy.Resolution.Performance?.DraftTokens,
          policy.Resolution.Performance?.BatchSize
        ),
        usageContext.MinimumKeepAliveSeconds is null ? null : policy.KeepAlive,
        tools.Count == 0
          ? null
          : tools.Select(
            tool => new OllamaApiTool(
              "function",
              new OllamaFunctionDefinition(
                tool.Name,
                tool.Description,
                tool.Parameters
              )
            )
          ).ToArray(),
        requestedEffort: ResolveThinking(generationProfile, requestedEffort,
          policy.SupportsThinking, model, policy.ThinkingValues, policy.ThinkingDefault)
      );
      await using var reservation = await ReserveInferenceAsync(policy.Endpoint, model, cancellationToken);
      using var response = await SendChatAsync(
        policy.Endpoint,
        payload,
        stage,
        cancellationToken,
        onThinkingDelta is null && onContentDelta is null
          ? HttpCompletionOption.ResponseContentRead
          : HttpCompletionOption.ResponseHeadersRead,
        requestTimeout: Timeout.InfiniteTimeSpan,
        inference: inference
      );
      OllamaToolResponse toolResponse;

      if (onThinkingDelta is null && onContentDelta is null)
      {
        OllamaChatChunk result;

        try
        {
          result = await response.Content.ReadFromJsonAsync<OllamaChatChunk>(
            JsonOptions,
            cancellationToken
          ) ?? throw new JsonException(
            "The non-streaming /api/chat response body was empty."
          );
        }
        catch (JsonException exception)
        {
          throw new ToolProtocolException(
            stage,
            Sanitize(
              exception.Message
            ),
            (int)response.StatusCode,
            exception
          );
        }

        if (!string.IsNullOrWhiteSpace(
          result.Error
        ))
        {
          throw ProviderError(
            stage,
            "The model could not produce a response.",
            result.Error,
            (int)response.StatusCode
          );
        }

        toolResponse = new OllamaToolResponse(
          result.Message?.Content,
          result.Message?.Thinking,
          result.Message?.ToolCalls?.Select(
            call => new OllamaToolCall(
              call.Function?.Name ?? string.Empty,
              call.Function is { Arguments.ValueKind: not JsonValueKind.Undefined } function
                ? function.Arguments.Clone() : JsonSerializer.SerializeToElement<object?>(null),
              call.Id
            )
          ).ToArray() ?? [],
          policy.Resolution
        );
        providerUsage = ReadUsage(
          result
        );
      }
      else
      {
        var streamed = await ReadStreamingToolResponseAsync(
          response,
          stage,
          policy.Resolution,
          onThinkingDelta,
          onContentDelta,
          inference,
          cancellationToken
        );
        toolResponse = streamed.Response;
        providerUsage = streamed.Usage;
      }

      estimatedOutput = _tokenEstimator.EstimateToolResponse(
        toolResponse
      );
      status = UsageStatuses.Success;
      return toolResponse with
      {
        Usage = providerUsage
      };
    }
    catch (OllamaRuntimeProfileException exception)
    {
      runtimeFailure = exception.Error;
      throw;
    }
    finally
    {
      if (cancellationToken.IsCancellationRequested)
      {
        status = UsageStatuses.Cancellation;
      }

      await RecordUsageAsync(
        usageContext,
        model,
        stopwatch,
        status,
        providerUsage,
        estimatedInput,
        estimatedOutput,
        runtimeFailure: runtimeFailure,
        inference: inference
      );
    }
  }

  private static async Task<StreamingToolResponse> ReadStreamingToolResponseAsync(
    HttpResponseMessage response,
    string stage,
    OllamaContextResolution contextResolution,
    Func<string, CancellationToken, ValueTask>? onThinkingDelta,
    Func<string, CancellationToken, ValueTask>? onContentDelta,
    InferenceObservation inference,
    CancellationToken cancellationToken
  )
  {
    var content = new StringBuilder();
    var thinking = new StringBuilder();
    var toolCalls = new List<OllamaToolCall>();
    await using var stream = await response.Content.ReadAsStreamAsync(
      cancellationToken
    );
    using var reader = new StreamReader(
      stream
    );

    while (true)
    {
      var line = await reader.ReadLineAsync(
        cancellationToken
      );

      if (line is null)
      {
        break;
      }

      if (string.IsNullOrWhiteSpace(
        line
      ))
      {
        continue;
      }

      OllamaChatChunk chunk;

      try
      {
        chunk = JsonSerializer.Deserialize<OllamaChatChunk>(
          line,
          JsonOptions
        ) ?? throw new JsonException(
          "The streaming tool response chunk was empty."
        );
      }
      catch (JsonException exception)
      {
        throw new ToolProtocolException(
          stage,
          Sanitize(
            exception.Message
          ),
          (int)response.StatusCode,
          exception
        );
      }

      if (!string.IsNullOrWhiteSpace(
        chunk.Error
      ))
      {
        throw ProviderError(
          stage,
          "The model could not produce a response.",
          chunk.Error,
          (int)response.StatusCode
        );
      }

      if (!string.IsNullOrEmpty(chunk.Message?.Thinking)
        || !string.IsNullOrEmpty(chunk.Message?.Content)
        || chunk.Message?.ToolCalls?.Count > 0)
        inference.ObserveToken();

      if (!string.IsNullOrEmpty(
        chunk.Message?.Thinking
      ))
      {
        thinking.Append(
          chunk.Message.Thinking
        );
        if (onThinkingDelta is not null)
        {
          await onThinkingDelta(
            chunk.Message.Thinking,
            cancellationToken
          );
        }
      }

      if (!string.IsNullOrEmpty(
        chunk.Message?.Content
      ))
      {
        content.Append(
          chunk.Message.Content
        );
        if (onContentDelta is not null)
        {
          await onContentDelta(
            chunk.Message.Content,
            cancellationToken
          );
        }
      }

      if (chunk.Message?.ToolCalls is not null)
      {
        toolCalls.AddRange(
          chunk.Message.ToolCalls.Select(
            call => new OllamaToolCall(
              call.Function?.Name ?? string.Empty,
              call.Function is { Arguments.ValueKind: not JsonValueKind.Undefined } function
                ? function.Arguments.Clone() : JsonSerializer.SerializeToElement<object?>(null),
              call.Id
            )
          )
        );
      }

      if (chunk.Done)
      {
        return new StreamingToolResponse(
          new OllamaToolResponse(
            content.Length == 0
              ? null
              : content.ToString(),
            thinking.Length == 0
              ? null
              : thinking.ToString(),
            toolCalls,
            contextResolution
          ),
          ReadUsage(
            chunk
          )
        );
      }
    }

    throw new ToolProtocolException(
      stage,
      "The streaming tool response ended before Ollama sent a terminal chunk.",
      (int)response.StatusCode
    );
  }

  private async Task<string> GenerateAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    string stage,
    JsonElement? format,
    ProviderCallContext usageContext,
    CancellationToken cancellationToken,
    Action<ProviderTokenUsage?>? usageObserver = null,
    ProviderChatOptions? options = null
  )
  {
    options ??= ProviderChatOptions.Empty;
    var stopwatch = Stopwatch.StartNew();
    using var inference = new InferenceObservation(usageContext.ProgressObserver, usageContext.FirstInferenceTokenObserver);
    var estimatedInput = _tokenEstimator.EstimateMessages(
      messages
    ) + options.Images.Sum(
      image => Math.Max(1_024L, (long)Math.Ceiling(image.Bytes.LongLength / 512d))
    ) + (format is null ? 0 : _tokenEstimator.EstimateText(format.Value.GetRawText()));
    long estimatedOutput = 0;
    ProviderTokenUsage? providerUsage = null;
    var status = UsageStatuses.Failure;
    OllamaRuntimeProfileError? runtimeFailure = null;

    try
    {
      var policy = await GetGenerationPolicyAsync(
        baseUri,
        model,
        usageContext,
        estimatedInput,
        false,
        options.EffectiveGenerationProfile.MaximumContextTokens,
        options.EffectiveGenerationProfile.MaximumOutputTokens,
        cancellationToken
      );
      var payload = CreateRequest(
        model,
        messages,
        false,
        format,
        new OllamaOptions(
          options.EffectiveGenerationProfile.Temperature,
          policy.Resolution.EffectiveContextTokens,
          policy.OutputTokens,
          policy.MainGpu,
          options.EffectiveGenerationProfile.TopP,
          options.EffectiveGenerationProfile.RepeatPenalty,
          options.EffectiveGenerationProfile.TopK,
          options.EffectiveGenerationProfile.MinP,
          options.EffectiveGenerationProfile.RepeatLastN,
          options.EffectiveGenerationProfile.Seed,
          policy.Resolution.Performance?.DraftTokens,
          policy.Resolution.Performance?.BatchSize
        ),
        usageContext.MinimumKeepAliveSeconds is null ? null : policy.KeepAlive,
        images: options.Images,
        requestedEffort: ResolveThinking(options.EffectiveGenerationProfile,
          options.RequestedEffort, policy.SupportsThinking, model,
          policy.ThinkingValues, policy.ThinkingDefault)
      );
      await using var reservation = await ReserveInferenceAsync(policy.Endpoint, model, cancellationToken);
      using var response = await SendChatAsync(
        policy.Endpoint,
        payload,
        stage,
        cancellationToken,
        requestTimeout: Timeout.InfiniteTimeSpan,
        inference: inference
      );
      var result = await response.Content.ReadFromJsonAsync<OllamaChatChunk>(
        JsonOptions,
        cancellationToken
      ) ?? throw ProviderError(
        stage,
        "The model returned an empty response.",
        "The non-streaming /api/chat response body was empty.",
        (int)response.StatusCode
      );

      if (!string.IsNullOrWhiteSpace(
        result.Error
      ))
      {
        throw ProviderError(
          stage,
          "The model could not produce a response.",
          result.Error,
          (int)response.StatusCode
        );
      }

      var content = result.Message?.Content ?? string.Empty;
      estimatedOutput = _tokenEstimator.EstimateText(
        content
      );
      providerUsage = ReadUsage(
        result
      );
      status = UsageStatuses.Success;
      usageObserver?.Invoke(
        providerUsage
      );
      return content;
    }
    catch (OllamaRuntimeProfileException exception)
    {
      runtimeFailure = exception.Error;
      throw;
    }
    finally
    {
      if (cancellationToken.IsCancellationRequested)
      {
        status = UsageStatuses.Cancellation;
      }

      await RecordUsageAsync(
        usageContext,
        model,
        stopwatch,
        status,
        providerUsage,
        estimatedInput,
        estimatedOutput,
        runtimeFailure: runtimeFailure,
        inference: inference
      );
    }
  }

  public async Task<OllamaModelCapabilities> GetModelCapabilitiesAsync(
    Uri baseUri,
    string model,
    CancellationToken cancellationToken
  )
  {
    var json = JsonSerializer.Serialize(
      new OllamaShowRequest(
        model
      ),
      JsonOptions
    );
    using var request = new HttpRequestMessage(
      HttpMethod.Post,
      new Uri(
        baseUri,
        "/api/show"
      )
    )
    {
      Content = new StringContent(
        json,
        Encoding.UTF8,
        "application/json"
      )
    };
    request.Headers.TryAddWithoutValidation(
      "X-Agentic-Router-Operation",
      "model-capability-inspection"
    );
    using var response = await SendAsync(
      request,
      "model-capability-inspection",
      cancellationToken
    );
    OllamaShowResponse payload;

    try
    {
      payload = await response.Content.ReadFromJsonAsync<OllamaShowResponse>(
        JsonOptions,
        cancellationToken
      ) ?? throw new JsonException(
        "The /api/show response body was empty."
      );
    }
    catch (JsonException exception)
    {
      throw ProviderError(
        "model-capability-inspection",
        "Ollama returned an invalid model capability response.",
        exception.Message,
        (int)response.StatusCode
      );
    }

    var capabilities = payload.Capabilities?
      .Where(
        capability => !string.IsNullOrWhiteSpace(
          capability
        )
      )
      .Distinct(
        StringComparer.OrdinalIgnoreCase
      )
      .ToArray() ?? [];

    return new OllamaModelCapabilities(
      model,
      capabilities,
      capabilities.Contains(
        "tools",
        StringComparer.OrdinalIgnoreCase
      ),
      ReadDeclaredContextTokens(payload.ModelInfo),
      ReadThinkingValues(payload.Thinking),
      ReadThinkingDefault(payload.Thinking),
      HasDraftLayers(payload.ModelInfo)
    );
  }

  public async Task<OllamaModelMetadata> GetModelMetadataAsync(
    Uri baseUri,
    string model,
    CancellationToken cancellationToken
  )
  {
    var payload = await GetShowResponseAsync(
      baseUri,
      model,
      "model-metadata-inspection",
      cancellationToken
    );
    var declaredContext = ReadDeclaredContextTokens(payload.ModelInfo);

    return new OllamaModelMetadata(
      model,
      declaredContext,
      payload.Details?.ParameterSize,
      payload.Details?.QuantizationLevel,
      payload.Details?.Format,
      payload.Details?.Family,
      payload.Details?.Families ?? [],
      ReadThinkingValues(payload.Thinking) is { } metadataThinkingValues
        ? metadataThinkingValues.Any(value => value != "false")
        : payload.Capabilities?.Any(capability => capability is "thinking" or "reasoning") == true,
      ReadThinkingValues(payload.Thinking),
      ReadThinkingDefault(payload.Thinking),
      HasDraftLayers(payload.ModelInfo)
    );
  }

  private static bool? HasDraftLayers(IReadOnlyDictionary<string, JsonElement>? modelInfo)
  {
    return modelInfo?.Any(pair => pair.Key.EndsWith(".nextn_predict_layers", StringComparison.Ordinal)
      && pair.Value.ValueKind == JsonValueKind.Number
      && pair.Value.TryGetInt32(out var layers) && layers > 0) == true ? true : null;
  }

  private static int? ReadDeclaredContextTokens(
    IReadOnlyDictionary<string, JsonElement>? modelInfo
  )
  {
    if (modelInfo is null) return null;
    var architecture = modelInfo.TryGetValue("general.architecture", out var value) && value.ValueKind == JsonValueKind.String
      ? value.GetString() : null;
    if (!string.IsNullOrWhiteSpace(architecture))
      return ReadContext(architecture + ".context_length") ?? ReadContext("context_length") ?? ReadContext("general.context_length");

    if ((ReadContext("context_length") ?? ReadContext("general.context_length")) is int reported) return reported;
    var lengths = modelInfo.Where(pair => pair.Key.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase))
      .Select(pair => ReadContext(pair.Key)).OfType<int>().Distinct().Take(2).ToArray();
    return lengths.Length == 1 ? lengths[0] : null;

    int? ReadContext(string key) => modelInfo.TryGetValue(key, out var item) && item.ValueKind == JsonValueKind.Number
      && item.TryGetInt32(out var length) && length > 0 ? length : null;
  }

  private async Task<OllamaShowResponse> GetShowResponseAsync(
    Uri baseUri,
    string model,
    string stage,
    CancellationToken cancellationToken
  )
  {
    var json = JsonSerializer.Serialize(
      new OllamaShowRequest(
        model
      ),
      JsonOptions
    );
    using var request = new HttpRequestMessage(
      HttpMethod.Post,
      new Uri(
        baseUri,
        "/api/show"
      )
    )
    {
      Content = new StringContent(
        json,
        Encoding.UTF8,
        "application/json"
      )
    };
    using var response = await SendAsync(
      request,
      stage,
      cancellationToken
    );

    try
    {
      return await response.Content.ReadFromJsonAsync<OllamaShowResponse>(
        JsonOptions,
        cancellationToken
      ) ?? throw new JsonException(
        "The /api/show response body was empty."
      );
    }
    catch (JsonException exception)
    {
      throw ProviderError(
        stage,
        "Ollama returned invalid model metadata.",
        exception.Message,
        (int)response.StatusCode
      );
    }
  }

  public async Task<ProviderModelCapabilities> GetProviderModelCapabilitiesAsync(
    Uri baseUri,
    string model,
    CancellationToken cancellationToken
  )
  {
    var inspected = await GetModelCapabilitiesAsync(
      baseUri,
      model,
      cancellationToken
    );
    var capabilities = inspected.Capabilities;
    var chat = capabilities.Contains(
      "completion",
      StringComparer.OrdinalIgnoreCase
    ) || capabilities.Contains(
      "chat",
      StringComparer.OrdinalIgnoreCase
    );
    var vision = capabilities.Contains(
      "vision",
      StringComparer.OrdinalIgnoreCase
    );

    var reasoning = inspected.ThinkingValues is { } thinkingValues
      ? thinkingValues.Any(value => value != "false")
      : capabilities.Contains("thinking", StringComparer.OrdinalIgnoreCase)
        || capabilities.Contains("reasoning", StringComparer.OrdinalIgnoreCase);
    var generationParameters = new List<string>
    {
      "temperature", "topP", "topK", "minP", "repeatPenalty",
      "repeatLastN", "seed", "maximumContextTokens", "maximumOutputTokens"
    };
    if (reasoning)
    {
      generationParameters.Add("thinking");
    }
    return new ProviderModelCapabilities(
      chat,
      chat,
      inspected.AdvertisedTools,
      vision,
      false,
      inspected.DeclaredContextTokens,
      "ollama-api-show",
      true,
      StructuredOutput: chat,
      Reasoning: reasoning,
      MaximumImageCount: vision
        ? CapabilityLimits.MaximumImageCount
        : 0,
      MaximumImageBytes: vision
        ? CapabilityLimits.MaximumImageBytes
        : 0,
      SupportedImageMimeTypes: vision
        ? CapabilityLimits.ImageMimeTypes
        : [],
      ToolProtocolConfirmed: false,
      AdapterGenerationParameters: generationParameters,
      ThinkingModes: SupportedThinkingModes(model, reasoning, inspected.ThinkingValues),
      ContextLimit: inspected.DeclaredContextTokens is int tokens ? new(tokens, ProviderContextLimit.ModelWindow, "ollama-api-show") : null,
      RuntimeOptions:
      [
        new ProviderRuntimeOptionCapability(
          "draftTokens", "request", "model-load",
          !chat ? "unsupported" : inspected.HasDraftLayers == true ? "supported" : "unknown",
          "ollama-api-show",
          !chat ? "Draft tokens are unavailable for this non-generative model."
            : inspected.HasDraftLayers == true
              ? "Model metadata declares draft prediction layers. Activation still depends on the Ollama runtime."
              : "Model metadata does not confirm draft support. You may configure it; the runtime can reject or ignore the option."
        ),
        new ProviderRuntimeOptionCapability(
          "batchSize", "request", "model-load", chat ? "supported" : "unsupported",
          "ollama-native-api",
          chat ? "Batch size can be configured for this model. The effective runner value cannot be independently confirmed."
            : "This LLM performance editor is unavailable for non-generative models."
        )
      ]
    );
  }

  public async Task<string> GetVersionAsync(
    Uri baseUri,
    CancellationToken cancellationToken
  )
  {
    using var request = new HttpRequestMessage(
      HttpMethod.Get,
      new Uri(
        baseUri,
        "/api/version"
      )
    );
    using var response = await SendAsync(
      request,
      "provider-version-inspection",
      cancellationToken
    );
    var payload = await response.Content.ReadFromJsonAsync<OllamaVersionResponse>(
      JsonOptions,
      cancellationToken
    ) ?? throw ProviderError(
      "provider-version-inspection",
      "Ollama returned an empty version response.",
      "The /api/version response body was empty.",
      (int)response.StatusCode
    );

    if (string.IsNullOrWhiteSpace(
      payload.Version
    ))
    {
      throw ProviderError(
        "provider-version-inspection",
        "Ollama returned an invalid version response.",
        "The /api/version response did not contain a version.",
        (int)response.StatusCode
      );
    }

    return payload.Version;
  }

  public Task<string> GetProtocolVersionAsync(
    Uri baseUri,
    string model,
    CancellationToken cancellationToken
  )
  {
    return GetVersionAsync(
      baseUri,
      cancellationToken
    );
  }

  public async Task<IReadOnlyList<OllamaRunningModel>> GetRunningModelsAsync(
    Uri baseUri,
    CancellationToken cancellationToken
  )
  {
    using var request = new HttpRequestMessage(
      HttpMethod.Get,
      new Uri(
        baseUri,
        "/api/ps"
      )
    );
    using var response = await SendAsync(
      request,
      "runtime-model-inspection",
      cancellationToken
    );
    var payload = await response.Content.ReadFromJsonAsync<OllamaPsResponse>(
      JsonOptions,
      cancellationToken
    ) ?? throw ProviderError(
      "runtime-model-inspection",
      "Ollama returned an empty running-model response.",
      "The /api/ps response body was empty.",
      (int)response.StatusCode
    );

    return payload.Models
      .Where(
        model => !string.IsNullOrWhiteSpace(
          model.Name
        )
      )
      .Select(
        model => new OllamaRunningModel(
          model.Name!,
          model.Digest,
          model.Size,
          model.SizeVram,
          model.ContextLength,
          model.ExpiresAt
        )
      )
      .ToArray();
  }

  public async Task UnloadModelAtEndpointAsync(Uri endpoint, string model, CancellationToken cancellationToken)
  {
    // The endpoint is an observed residency, not a new GPU-affinity selection.
    var settings = await _settingsStore.GetAsync(cancellationToken);
    using var response = await SendChatAsync(
      endpoint,
      CreateRequest(model, Array.Empty<ChatMessage>(), false, null, null, 0),
      "model-unload",
      cancellationToken,
      requestTimeout: TimeSpan.FromSeconds(settings.Runtime.GenerationTimeoutSeconds)
    );
  }

  public async Task SetModelResidencyAsync(
    Uri baseUri,
    string model,
    int keepAlive,
    CancellationToken cancellationToken
  )
  {
    await SetModelResidencyAsync(
      baseUri,
      model,
      keepAlive,
      null,
      null,
      cancellationToken
    );
  }

  public async Task SetModelResidencyAsync(
    Uri baseUri,
    string model,
    int keepAlive,
    int? contextTokens,
    CancellationToken cancellationToken
  )
  {
    await SetModelResidencyAsync(
      baseUri,
      model,
      keepAlive,
      contextTokens,
      null,
      cancellationToken
    );
  }

  public async Task SetModelResidencyAsync(
    Uri baseUri,
    string model,
    int keepAlive,
    int? contextTokens,
    int? mainGpu,
    CancellationToken cancellationToken
  )
  {
    await SetModelResidencyAsync(
      baseUri,
      model,
      keepAlive,
      contextTokens,
      mainGpu,
      null,
      cancellationToken
    );
  }

  public async Task SetModelResidencyAsync(
    Uri baseUri,
    string model,
    int keepAlive,
    int? contextTokens,
    int? mainGpu,
    string? gpuSelection,
    CancellationToken cancellationToken
  )
  {
    var settings = await _settingsStore.GetAsync(
      cancellationToken
    );
    var resolvedGpu = await ResolveModelGpuSelectionAsync(
      settings,
      model,
      gpuSelection ?? settings.DefaultGpu,
      cancellationToken
    );
    string? digest = null;
    if (settings.OllamaRuntime.ModelOverrides.Any(candidate => candidate.Model == model && candidate.Performance is not null))
      digest = (await GetModelsAsync(baseUri, cancellationToken)).FirstOrDefault(candidate => candidate.Name == model)?.Digest;
    var performance = ModelRuntimePerformance.Resolve(settings, ModelProviderIds.OllamaLocal, model, digest);
    var endpoint = await _managedServers.ResolveAsync(
      baseUri, resolvedGpu, settings.DefaultGpu, cancellationToken,
      ModelRuntimePerformance.ResolveKvCacheType(settings, model, digest)
    );
    var payload = CreateRequest(
      model,
      Array.Empty<ChatMessage>(),
      false,
      null,
      keepAlive == 0 || (contextTokens is null && performance?.HasRequestOptions != true)
        ? null
        : new OllamaOptions(
          0,
          contextTokens,
          null,
          endpoint.MainGpu,
          DraftNumPredict: performance?.DraftTokens,
          NumBatch: performance?.BatchSize
        ),
      keepAlive
    );
    await using var reservation = keepAlive == 0 ? null
      : await ReserveInferenceAsync(endpoint.Endpoint, model, cancellationToken);
    using var response = await SendChatAsync(
      endpoint.Endpoint,
      payload,
      keepAlive == 0
        ? "model-unload"
        : "model-preload",
      cancellationToken,
      requestTimeout: TimeSpan.FromSeconds(
        settings.Runtime.GenerationTimeoutSeconds
      )
    );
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
    var stopwatch = Stopwatch.StartNew();
    using var inference = new InferenceObservation(usageContext.ProgressObserver, usageContext.FirstInferenceTokenObserver);
    var estimatedInput = _tokenEstimator.EstimateMessages(
      messages
    ) + options.Images.Sum(
      image => Math.Max(
        1_024L,
        (long)Math.Ceiling(
          image.Bytes.LongLength / 512d
        )
      )
    );
    long estimatedOutput = 0;
    ProviderTokenUsage? providerUsage = null;
    var status = UsageStatuses.Failure;
    GenerationPolicy policy;
    try
    {
      policy = await GetGenerationPolicyAsync(
        baseUri,
        model,
        options.Images.Count > 0
          ? usageContext with
          {
            ModelRole = UsageModelRoles.VisionRequest
          }
          : usageContext,
        estimatedInput,
        false,
        options.EffectiveGenerationProfile.MaximumContextTokens,
        options.EffectiveGenerationProfile.MaximumOutputTokens,
        cancellationToken
      );
    }
    catch (OllamaRuntimeProfileException exception)
    {
      await RecordUsageAsync(
        usageContext,
        model,
        stopwatch,
        status,
        providerUsage,
        estimatedInput,
        estimatedOutput,
        runtimeFailure: exception.Error
      );
      throw;
    }

    await using var enumerator = StreamChatCoreAsync(
      policy.Endpoint,
      model,
      messages,
      policy,
      options,
      inference,
      cancellationToken
    ).GetAsyncEnumerator(cancellationToken);

    try
    {
      var resolutionEmitted = false;

      while (true)
      {
        bool hasNext;

        hasNext = await enumerator.MoveNextAsync();
        if (!hasNext)
        {
          break;
        }

        var update = enumerator.Current;
        estimatedOutput += _tokenEstimator.EstimateText(
          update.Delta
        );
        providerUsage = update.Usage
          ?? providerUsage;

        if (update.Done)
        {
          status = UsageStatuses.Success;
        }

        yield return !resolutionEmitted
          ? update with
          {
            ContextResolution = policy.Resolution
          }
          : update;
        resolutionEmitted = true;
      }
    }
    finally
    {
      if (cancellationToken.IsCancellationRequested)
      {
        status = UsageStatuses.Cancellation;
      }

      await RecordUsageAsync(
        usageContext,
        model,
        stopwatch,
        status,
        providerUsage,
        estimatedInput,
        estimatedOutput,
        new ProviderActivityMetadata(
          ImageCount: options.Images.Count,
          ImageBytes: options.Images.Sum(
            image => image.Bytes.LongLength
          ),
          Accuracy: UsageAccuracy.Exact
        ),
        inference: inference
      );
    }
  }

  private async IAsyncEnumerable<OllamaChatUpdate> StreamChatCoreAsync(
    Uri baseUri,
    string model,
    IReadOnlyList<ChatMessage> messages,
    GenerationPolicy policy,
    ProviderChatOptions options,
    InferenceObservation inference,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    var payload = CreateRequest(
      model,
      messages,
      true,
      null,
      new OllamaOptions(
        options.EffectiveGenerationProfile.Temperature,
        policy.Resolution.EffectiveContextTokens,
        policy.OutputTokens,
        policy.MainGpu,
        options.EffectiveGenerationProfile.TopP,
        options.EffectiveGenerationProfile.RepeatPenalty,
        options.EffectiveGenerationProfile.TopK,
        options.EffectiveGenerationProfile.MinP,
        options.EffectiveGenerationProfile.RepeatLastN,
        options.EffectiveGenerationProfile.Seed,
        policy.Resolution.Performance?.DraftTokens,
        policy.Resolution.Performance?.BatchSize
      ),
      policy.KeepAlive,
      images: options.Images,
      requestedEffort: ResolveThinking(options.EffectiveGenerationProfile,
        options.RequestedEffort, policy.SupportsThinking, model,
        policy.ThinkingValues, policy.ThinkingDefault)
    );
    await using var reservation = await ReserveInferenceAsync(baseUri, model, cancellationToken);
    using var response = await SendChatAsync(
      baseUri,
      payload,
      "generation",
      cancellationToken,
      HttpCompletionOption.ResponseHeadersRead,
      Timeout.InfiniteTimeSpan,
      inference
    );
    yield return new OllamaChatUpdate(
      true,
      null
    );
    await using var stream = await response.Content.ReadAsStreamAsync(
      cancellationToken
    );
    using var reader = new StreamReader(
      stream
    );

    while (true)
    {
      var line = await reader.ReadLineAsync(
        cancellationToken
      );

      if (line is null)
      {
        break;
      }

      if (string.IsNullOrWhiteSpace(
        line
      ))
      {
        continue;
      }

      OllamaChatChunk chunk;

      try
      {
        chunk = JsonSerializer.Deserialize<OllamaChatChunk>(
          line,
          JsonOptions
        ) ?? throw new JsonException(
          "The stream chunk was empty."
        );
      }
      catch (JsonException exception)
      {
        throw new OllamaProviderException(
          "generation",
          "Ollama returned an invalid streaming response.",
          exception.Message,
          (int)response.StatusCode,
          true,
          exception
        );
      }

      if (!string.IsNullOrWhiteSpace(
        chunk.Error
      ))
      {
        throw ProviderError(
          "generation",
          "Ollama could not generate the response.",
          chunk.Error,
          (int)response.StatusCode
        );
      }

      if (!string.IsNullOrEmpty(chunk.Message?.Thinking)
        || !string.IsNullOrEmpty(chunk.Message?.Content))
        inference.ObserveToken();

      if (!string.IsNullOrEmpty(
        chunk.Message?.Thinking
      ))
      {
        yield return new OllamaChatUpdate(
          false,
          null,
          ThinkingDelta: chunk.Message.Thinking
        );
      }

      if (!string.IsNullOrEmpty(
        chunk.Message?.Content
      ))
      {
        yield return new OllamaChatUpdate(
          false,
          chunk.Message.Content
        );
      }

      if (chunk.Done)
      {
        yield return new OllamaChatUpdate(
          false,
          null,
          true,
          ReadUsage(
            chunk
          )
        );
        break;
      }
    }
  }

  private async Task<HttpResponseMessage> SendChatAsync(
    Uri baseUri,
    OllamaChatRequest payload,
    string stage,
    CancellationToken cancellationToken,
    HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
    TimeSpan? requestTimeout = null,
    InferenceObservation? inference = null
  )
  {
    var json = JsonSerializer.Serialize(
      payload,
      JsonOptions
    );
    try
    {
      if (inference is not null)
        inference.Progress ??= _managedServers.ObserveInference(baseUri, inference.ProgressObserver);
      var attempted = new HashSet<(Uri, string)>();
      while (true)
      {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/api/chat"))
        {
          Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        try
        {
          return await SendAsync(request, stage, cancellationToken, completionOption, requestTimeout, inference);
        }
        catch (OllamaProviderException failure) when (stage != "model-unload" && IsGpuAllocationFailure(failure))
        {
          var target = GetOwnedEndpoint(baseUri);
          if (target is null || !await _residency.ReleaseIdleModelAsync(target, payload.Model, null,
            attempted, cancellationToken))
          {
            throw new OllamaProviderException("runtime-vram-unavailable",
              "Ollama could not load the model with the available GPU memory.", failure.TechnicalMessage,
              failure.HttpStatus, true, failure, isMemoryPressure: true);
          }
          inference?.ProgressObserver?.Invoke(new("gpu-memory-released", null, "host"));
        }
      }
    }
    catch (OllamaProviderException exception) when (
      (payload.Options?.DraftNumPredict is not null || payload.Options?.NumBatch is not null)
      && (exception.TechnicalMessage.Contains("draft_num_predict", StringComparison.OrdinalIgnoreCase)
        || exception.TechnicalMessage.Contains("num_batch", StringComparison.OrdinalIgnoreCase)))
    {
      throw new OllamaRuntimeProfileException(
        "runtime-performance-rejected",
        "Ollama rejected a configured model performance option. Review draft tokens and batch size.",
        stage, payload.Model, null, "model", null, null, exception.Recoverable,
        "A draft_num_predict or num_batch option was rejected by the runtime; saved settings were preserved.",
        exception
      );
    }
  }

  public Task<IAsyncDisposable> ReserveInferenceAsync(Uri endpoint, string model, CancellationToken cancellationToken) =>
    _residency.ReserveAsync(endpoint, model, GetOwnedEndpoint(endpoint), cancellationToken);

  private DirectModelResidency.ResidentEndpoint? GetOwnedEndpoint(Uri endpoint)
  {
    var managed = _managedServers.GetActiveServers().FirstOrDefault(server => server.Endpoint == endpoint);
    return managed is null ? null : new(endpoint, managed.Backend, managed.BackendIndex, async token =>
    {
      if (!_managedServers.GetActiveServers().Any(server => server.Endpoint == endpoint && server.ProcessId == managed.ProcessId))
        return [];
      return (await GetRunningModelsAsync(endpoint, token)).Select(model => model.Name).ToArray();
    }, UnloadModelAtEndpointAsyncForRuntime);

    Task UnloadModelAtEndpointAsyncForRuntime(string model, CancellationToken token) =>
      UnloadModelAtEndpointAsync(endpoint, model, token);
  }

  private static bool IsGpuAllocationFailure(OllamaProviderException failure) => failure.HttpStatus is >= 500
    && (failure.TechnicalMessage.Contains("requires more GPU memory", StringComparison.OrdinalIgnoreCase)
      || failure.TechnicalMessage.Contains("CUDA out of memory", StringComparison.OrdinalIgnoreCase)
      || failure.TechnicalMessage.Contains("HIP out of memory", StringComparison.OrdinalIgnoreCase)
      || failure.TechnicalMessage.Contains("VK_ERROR_OUT_OF_DEVICE_MEMORY", StringComparison.OrdinalIgnoreCase));

  private async Task<HttpResponseMessage> SendAsync(
    HttpRequestMessage request,
    string stage,
    CancellationToken cancellationToken,
    HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
    TimeSpan? requestTimeout = null,
    InferenceObservation? inference = null
  )
  {
    HttpResponseMessage response;
    var effectiveTimeout = requestTimeout ?? DefaultProviderTimeout;
    CancellationTokenSource? timeout = null;
    var requestCancellationToken = cancellationToken;

    if (effectiveTimeout != Timeout.InfiniteTimeSpan)
    {
      timeout = CancellationTokenSource.CreateLinkedTokenSource(
        cancellationToken
      );
      timeout.CancelAfter(
        effectiveTimeout
      );
      requestCancellationToken = timeout.Token;
    }

    try
    {
      inference?.Dispatch();
      response = await _httpClient.SendAsync(
        request,
        completionOption,
        requestCancellationToken
      );
    }
    catch (OperationCanceledException exception) when (
      !cancellationToken.IsCancellationRequested
      && timeout?.IsCancellationRequested == true
    )
    {
      _logger.LogWarning("ollama-timeout at {Stage}: Ollama did not respond in time. Check that it is running and review its address in settings.", stage);
      _logger.LogDebug(exception, "Ollama transport timeout cause at {Stage}.", stage);
      throw ProviderTimeout(
        stage,
        effectiveTimeout,
        exception
      );
    }
    catch (HttpRequestException exception)
    {
      _logger.LogWarning("ollama-unavailable at {Stage}: Ollama could not be reached. Start Ollama or check its address in settings.", stage);
      _logger.LogDebug(exception, "Ollama transport failure cause at {Stage}.", stage);
      throw new OllamaProviderException(
        stage,
        "Ollama is unavailable. Check that it is running and that the saved URL is correct.",
        exception.Message,
        null,
        true,
        exception
      );
    }
    finally
    {
      timeout?.Dispose();
    }

    if (response.IsSuccessStatusCode)
    {
      return response;
    }

    var details = await response.Content.ReadAsStringAsync(
      cancellationToken
    );
    var status = (int)response.StatusCode;
    response.Dispose();

    throw ProviderError(
      stage,
      $"Ollama returned HTTP {status}.",
      details,
      status
    );
  }

  private async Task<GenerationPolicy> GetGenerationPolicyAsync(
    Uri baseUri,
    string model,
    ProviderCallContext usageContext,
    long estimatedInputTokens,
    bool toolOutput,
    int? generationMaximumContextTokens,
    int? generationMaximumOutputTokens,
    CancellationToken cancellationToken
  )
  {
    var settings = usageContext.RuntimeSettingsOverride ?? await _settingsStore.GetAsync(
      cancellationToken
    );

    var requestedOutput = generationMaximumOutputTokens
      ?? (toolOutput
        ? settings.Execution.MaxToolOutputTokens
        : settings.Context.ReservedResponseTokens);
    var roleGpuSelection = ResolveRoleGpuSelection(settings, usageContext);
    var gpuSelection = await ResolveModelGpuSelectionAsync(
      settings,
      model,
      roleGpuSelection,
      cancellationToken
    );
    var digest = usageContext.ModelRevision;
    if (digest is null && settings.OllamaRuntime.ModelOverrides.Any(
      candidate => candidate.Model == model && candidate.Performance is not null))
    {
      digest = (await GetModelsAsync(baseUri, cancellationToken)).FirstOrDefault(
        candidate => candidate.Name == model)?.Digest;
    }
    var endpoint = await _managedServers.ResolveAsync(
      baseUri, gpuSelection, settings.DefaultGpu, cancellationToken,
      ModelRuntimePerformance.ResolveKvCacheType(settings, model, digest)
    );
    OllamaModelMetadata metadata;

    try
    {
      metadata = await GetModelMetadataAsync(
        endpoint.Endpoint,
        model,
        cancellationToken
      );
    }
    catch (OllamaProviderException exception)
    {
      throw new OllamaRuntimeProfileException(
        "model-metadata-unavailable",
        "Ollama model metadata is unavailable for runtime context resolution.",
        usageContext.RequestPurpose,
        model,
        usageContext.ModelRevision,
        OllamaRuntimeProfileResolver.NormalizeRole(
          usageContext.ModelRole
        ),
        null,
        null,
        true,
        exception.Message,
        exception
      );
    }

    if (metadata.DeclaredContextTokens is null)
    {
      throw new OllamaRuntimeProfileException(
        "declared-context-unavailable",
        "Ollama did not declare a maximum context for this model.",
        usageContext.RequestPurpose,
        model,
        usageContext.ModelRevision,
        OllamaRuntimeProfileResolver.NormalizeRole(
          usageContext.ModelRole
        ),
        null,
        null,
        false,
        "The native /api/show response did not contain a positive context_length."
      );
    }

    var benchmarkOverride = usageContext.RuntimeContextTokens is not null
      && string.Equals(usageContext.ModelRole, UsageModelRoles.Benchmark, StringComparison.Ordinal);
    var resolution = OllamaRuntimeProfileResolver.Resolve(
      settings,
      model,
      digest,
      usageContext.ModelRole,
      metadata.DeclaredContextTokens,
      estimatedInputTokens,
      requestedOutput,
      usageContext.ExecutionSessionId is not null && usageContext.RuntimeContextTokens is int executionContext
        ? Math.Min(generationMaximumContextTokens ?? int.MaxValue, executionContext)
        : generationMaximumContextTokens,
      generationMaximumOutputTokens,
      execution: usageContext.ExecutionSessionId is not null,
      benchmarkContextOverride: benchmarkOverride ? usageContext.RuntimeContextTokens : null,
      executionRecoveryOutputLimit: usageContext.ContextRecoveryOutputLimit
    );

    if (usageContext.RuntimeContextTokens is not null)
    {
      var explicitContext = usageContext.RuntimeContextTokens.Value;
      var explicitMaximum = benchmarkOverride
        ? Math.Min(
          settings.Context.ProviderContextTokens,
          metadata.DeclaredContextTokens.Value
        )
        : resolution.MaximumContextTokens;
      var explicitMinimum = benchmarkOverride
        ? settings.OllamaRuntime.ContextEscalationLadder.Min()
        : resolution.MinimumContextTokens;

      if (
        explicitContext < resolution.RequiredContextTokens
        || explicitContext < explicitMinimum
        || explicitContext > explicitMaximum
      )
      {
        throw new OllamaRuntimeProfileException(
          "invalid-runtime-context-override",
          "The request-specific runtime context does not fit the resolved profile.",
          usageContext.RequestPurpose,
          model,
          usageContext.ModelRevision,
          resolution.Role,
          explicitContext,
          null,
          false,
          $"Required={resolution.RequiredContextTokens}; minimum={explicitMinimum}; maximum={explicitMaximum}."
        );
      }

      resolution = resolution with
      {
        TargetContextTokens = explicitContext,
        MaximumContextTokens = explicitContext,
        EffectiveContextTokens = explicitContext,
        Reason = benchmarkOverride
          ? $"The Benchmark Lab selected an explicit runtime context of {explicitContext} tokens."
          : $"An explicit bounded runtime context of {explicitContext} tokens was requested."
      };
    }

    if (usageContext.MinimumKeepAliveSeconds is > 0 && resolution.KeepAlive >= 0)
      resolution = resolution with { KeepAlive = Math.Max(resolution.KeepAlive, usageContext.MinimumKeepAliveSeconds.Value) };

    return new GenerationPolicy(
      resolution,
      resolution.OutputTokenLimit,
      endpoint.MainGpu,
      endpoint.Endpoint,
      metadata.SupportsThinking,
      metadata.ThinkingValues,
      metadata.ThinkingDefault,
      usageContext.RuntimeSettingsOverride is null && usageContext.MinimumKeepAliveSeconds is null ? null : resolution.KeepAlive
    );
  }

  private static string ResolveRoleGpuSelection(
    ApplicationSettings settings,
    ProviderCallContext usageContext
  )
  {
    return usageContext.ModelRole switch
    {
      UsageModelRoles.Router => settings.RouterGpu,
      UsageModelRoles.Action => settings.ActionGpu,
      UsageModelRoles.Coordinator => settings.CoordinatorGpu,
      _ => usageContext.Gpu ?? settings.DefaultGpu
    };
  }

  private async Task<string> ResolveModelGpuSelectionAsync(
    ApplicationSettings settings,
    string model,
    string inheritedGpuSelection,
    CancellationToken cancellationToken
  )
  {
    try
    {
      return (await _modelGpuAffinities.ResolveAsync(
        settings,
        model,
        inheritedGpuSelection,
        cancellationToken
      )).GpuSelection;
    }
    catch (ModelGpuAffinityException exception)
    {
      throw new OllamaProviderException(
        "gpu-affinity-resolution",
        exception.Message,
        exception.Message,
        409,
        true,
        exception
      );
    }
  }

  private static OllamaProviderException ProviderTimeout(
    string stage,
    TimeSpan timeout,
    OperationCanceledException exception
  )
  {
    var seconds = Convert.ToInt32(
      timeout.TotalSeconds
    );

    return new OllamaProviderException(
      stage,
      $"Ollama did not complete the request within the configured generation timeout of {seconds} second{(seconds == 1 ? string.Empty : "s")}.",
      $"The configured generation timeout of {seconds} second{(seconds == 1 ? string.Empty : "s")} elapsed.",
      504,
      true,
      exception
    );
  }

  private async Task RecordUsageAsync(
    ProviderCallContext context,
    string model,
    Stopwatch stopwatch,
    string status,
    ProviderTokenUsage? providerUsage,
    long estimatedInput,
    long estimatedOutput,
    ProviderActivityMetadata? activity = null,
    OllamaRuntimeProfileError? runtimeFailure = null,
    InferenceObservation? inference = null
  )
  {
    await _usageRecorder.RecordAsync(
      new UsageRecordRequest(
        context,
        "ollama-local",
        model,
        stopwatch.ElapsedMilliseconds,
        status,
        providerUsage,
        estimatedInput,
        estimatedOutput,
        ErrorCode: runtimeFailure?.Code,
        Activity: activity,
        ErrorStage: runtimeFailure?.Stage,
        EstimatedInputContextTokens: runtimeFailure?.EstimatedInputTokens,
        ReservedOutputTokens: runtimeFailure?.ReservedOutputTokens,
        RequiredContextTokens: runtimeFailure?.RequiredContextTokens,
        MaximumContextTokens: runtimeFailure?.MaximumContextTokens,
        EffectiveContextTokens: runtimeFailure?.EffectiveContextTokens,
        Inference: inference
      ),
      CancellationToken.None
    );
  }

  private static ProviderTokenUsage? ReadUsage(
    OllamaChatChunk chunk
  )
  {
    return chunk.PromptEvalCount is null
      || chunk.EvalCount is null
        ? null
        : new ProviderTokenUsage(
          chunk.PromptEvalCount.Value,
          chunk.EvalCount.Value,
          TotalDurationNanoseconds: chunk.TotalDurationNanoseconds,
          LoadDurationNanoseconds: chunk.LoadDurationNanoseconds,
          PromptEvalDurationNanoseconds: chunk.PromptEvalDurationNanoseconds,
          EvalDurationNanoseconds: chunk.EvalDurationNanoseconds
        );
  }

  private static OllamaProviderException ProviderError(
    string stage,
    string message,
    string details,
    int? status
  )
  {
    var sanitized = Sanitize(
      details
    );

    if (IsToolProtocolFailure(
      stage,
      sanitized
    ))
    {
      return new ToolProtocolException(
        stage,
        sanitized,
        status
      );
    }

    return new OllamaProviderException(
      stage,
      message,
      sanitized,
      status,
      status is null || status >= 500,
      isMemoryPressure: IsMemoryPressure(
        sanitized
      )
    );
  }

  private static bool IsToolProtocolFailure(
    string stage,
    string details
  )
  {
    if (
      !string.Equals(
        stage,
        "local-action-planning",
        StringComparison.Ordinal
      )
      && !stage.StartsWith(
        "tool-conformance-",
        StringComparison.Ordinal
      )
      && !string.Equals(stage, "chat-read-only-tools", StringComparison.Ordinal)
    )
    {
      return false;
    }

    var protocolMarkers = new[]
    {
      "error parsing tool call",
      "tool call parse",
      "tool call parser",
      "tool call syntax",
      "malformed tool call",
      "parse Glimmer call to ",
      "Glimmer recipient ",
      "undeclared Glimmer function ",
      "empty Glimmer function name",
      "invalid tool call",
      "xml syntax error",
      "invalid xml",
      "json syntax error",
      "unexpected end of json",
      "unexpected end of data",
      "harmony parser"
    };

    return protocolMarkers.Any(
      marker => details.Contains(
        marker,
        StringComparison.OrdinalIgnoreCase
      )
    ) || (
      details.Contains(
        "<parameter>",
        StringComparison.OrdinalIgnoreCase
      )
      && details.Contains(
        "</function>",
        StringComparison.OrdinalIgnoreCase
      )
    );
  }

  private static bool IsMemoryPressure(
    string value
  )
  {
    return new[]
    {
      "out of memory",
      "insufficient memory",
      "requires more system memory",
      "requires more gpu memory",
      "failed to load model",
      "model loading failed"
    }.Any(
      marker => value.Contains(
        marker,
        StringComparison.OrdinalIgnoreCase
      )
    );
  }

  internal static string Sanitize(
    string value
  )
  {
    var singleLine = value
      .Replace(
        "\r",
        " ",
        StringComparison.Ordinal
      )
      .Replace(
        "\n",
        " ",
        StringComparison.Ordinal
      )
      .Trim();

    return singleLine.Length <= 1_000
      ? singleLine
      : singleLine[..1_000];
  }

  private static IReadOnlyList<string>? ReadThinkingValues(OllamaThinkingMetadata? thinking) =>
    thinking?.Values?.Select(value => value.ToString().ToLowerInvariant()).ToArray();

  private static string? ReadThinkingDefault(OllamaThinkingMetadata? thinking) =>
    thinking?.Default?.ToString().ToLowerInvariant();

  private static IReadOnlyList<string> SupportedThinkingModes(
    string model,
    bool reasoning,
    IReadOnlyList<string>? values
  )
  {
    if (!reasoning) return [];
    if (values is not null)
    {
      var modes = new List<string>();
      if (values.Contains("false", StringComparer.Ordinal)) modes.Add("disabled");
      if (values.Any(value => value != "false")) modes.Add("enabled");
      foreach (var level in new[] { "low", "medium", "high" })
      {
        if (values.Contains(level, StringComparer.Ordinal)) modes.Add(level);
      }
      if (values.Contains("max", StringComparer.Ordinal)
        || values.Contains("xhigh", StringComparer.Ordinal)) modes.Add("max");
      return modes;
    }
    return model.StartsWith("gpt-oss:", StringComparison.OrdinalIgnoreCase)
      ? ["enabled", "low", "medium", "high"]
      : ["disabled", "enabled"];
  }

  private static object? ResolveThinking(
    ProviderGenerationProfile profile,
    string? requestedEffort,
    bool supported,
    string model,
    IReadOnlyList<string>? values,
    string? defaultValue
  )
  {
    var modes = SupportedThinkingModes(model, supported, values);
    if (requestedEffort == ModelEffortLevels.None) requestedEffort = InferenceThinkingModes.Disabled;
    if (modes.Count == 0)
    {
      return null;
    }
    var booleanOnly = modes.All(mode => mode is "disabled" or "enabled");
    if (profile.Id == ProviderGenerationProfiles.Deterministic.Id
      || profile.Id == InferenceProfileDefaults.Supervisor)
    {
      return requestedEffort is not null && modes.Contains(requestedEffort, StringComparer.Ordinal)
        ? MapRequestedEffort(requestedEffort, values)
        : booleanOnly && requestedEffort is "low" or "medium" or "high" ? true : null;
    }
    if (!modes.Contains(profile.Thinking, StringComparer.Ordinal))
      return profile.Thinking is "low" or "medium" or "high" && booleanOnly && modes.Contains("enabled")
        ? ResolveEnabledThinking(values, defaultValue, model) : null;
    return profile.Thinking switch
    {
      InferenceThinkingModes.Auto => null,
      InferenceThinkingModes.Disabled => false,
      InferenceThinkingModes.Enabled => ResolveEnabledThinking(values, defaultValue, model),
      InferenceThinkingModes.Max => values?.Contains("xhigh", StringComparer.Ordinal) == true
        ? "xhigh" : "max",
      _ => profile.Thinking
    };
  }

  private static object MapRequestedEffort(string effort, IReadOnlyList<string>? values) =>
    effort == InferenceThinkingModes.Disabled ? false : effort == "max" && values?.Contains("xhigh", StringComparer.Ordinal) == true
      ? "xhigh" : effort;

  private static object ResolveEnabledThinking(
    IReadOnlyList<string>? values,
    string? defaultValue,
    string model
  )
  {
    if (values?.Contains("true", StringComparer.Ordinal) == true) return true;
    if (defaultValue is not null && defaultValue != "false") return defaultValue;
    var firstEnabled = values?.FirstOrDefault(value => value != "false");
    if (firstEnabled is not null) return firstEnabled;
    return model.StartsWith("gpt-oss:", StringComparison.OrdinalIgnoreCase)
      ? "medium" : true;
  }

  private static OllamaChatRequest CreateRequest(
    string model,
    IReadOnlyList<ChatMessage> messages,
    bool stream,
    JsonElement? format,
    OllamaOptions? options,
    int? keepAlive,
    IReadOnlyList<OllamaApiTool>? tools = null,
    IReadOnlyList<ProviderImagePayload>? images = null,
    object? requestedEffort = null
  )
  {
    var normalizedMessages = NormalizeSystemMessages(
      messages
    );
    var lastUserIndex = -1;

    for (var index = 0; index < normalizedMessages.Count; index++)
    {
      if (string.Equals(
        normalizedMessages[index].Role,
        "user",
        StringComparison.Ordinal
      ))
      {
        lastUserIndex = index;
      }
    }

    return new OllamaChatRequest(
      model,
      normalizedMessages.Select(
        (
          message,
          index
        ) => new OllamaChatMessage(
          message.Role,
          message.Content,
          Images: index == lastUserIndex && images is not null
            ? images.Select(
              image => Convert.ToBase64String(
                image.Bytes
              )
            ).ToArray()
            : null
        )
      ).ToArray(),
      stream,
      format,
      options,
      keepAlive,
      tools,
      requestedEffort
    );
  }

  private static IReadOnlyList<ChatMessage> NormalizeSystemMessages(
    IReadOnlyList<ChatMessage> messages
  )
  {
    var systemMessages = messages.Where(
      message => string.Equals(
        message.Role,
        "system",
        StringComparison.Ordinal
      )
    ).ToArray();

    if (
      systemMessages.Length == 0
      || systemMessages.Length == 1
        && ReferenceEquals(
          systemMessages[0],
          messages[0]
        )
    )
    {
      return messages;
    }

    return
    [
      new ChatMessage(
        "system",
        string.Join(
          "\n\n",
          systemMessages.Select(
            message => message.Content
          )
        )
      ),
      .. messages.Where(
        message => !string.Equals(
          message.Role,
          "system",
          StringComparison.Ordinal
        )
      )
    ];
  }

  private static OllamaChatRequest CreateRequest(
    string model,
    IReadOnlyList<OllamaToolMessage> messages,
    bool stream,
    JsonElement? format,
    OllamaOptions? options,
    int? keepAlive,
    IReadOnlyList<OllamaApiTool>? tools = null,
    object? requestedEffort = null
  )
  {
    return new OllamaChatRequest(
      model,
      messages.Select(
        message => new OllamaChatMessage(
          message.Role,
          message.Content,
          message.Thinking,
          message.ToolCalls?.Select(
            call => new OllamaApiToolCall(
              "function",
              new OllamaApiFunctionCall(
                call.Name,
                call.Arguments
              ),
              call.Id
            )
          ).ToArray(),
          message.ToolName,
          message.ToolCallId,
          Images: message.Images?.Select(
            image => Convert.ToBase64String(image.Bytes)
          ).ToArray()
        )
      ).ToArray(),
      stream,
      format,
      options,
      keepAlive,
      tools,
      requestedEffort
    );
  }

  private sealed record OllamaTagsResponse(
    IReadOnlyList<OllamaModel> Models
  );

  private sealed record OllamaModel(
    string? Name,
    long? Size,
    [property: JsonPropertyName("modified_at")] DateTimeOffset? ModifiedAt,
    string? Digest
  );

  private sealed record OllamaVersionResponse(
    string? Version
  );

  private sealed record OllamaPullResponse(
    string? Status,
    string? Digest,
    long? Total,
    long? Completed,
    string? Error
  );

  private sealed record OllamaPsResponse(
    IReadOnlyList<OllamaPsModel> Models
  );

  private sealed record OllamaShowRequest(
    string Model
  );

  private sealed record OllamaShowResponse(
    IReadOnlyList<string>? Capabilities,
    [property: JsonPropertyName("model_info")]
    IReadOnlyDictionary<string, JsonElement>? ModelInfo,
    OllamaModelDetails? Details,
    OllamaThinkingMetadata? Thinking
  );

  private sealed record OllamaThinkingMetadata(
    IReadOnlyList<JsonElement>? Values,
    JsonElement? Default
  );

  private sealed record OllamaModelDetails(
    string? Format,
    string? Family,
    IReadOnlyList<string>? Families,
    [property: JsonPropertyName("parameter_size")] string? ParameterSize,
    [property: JsonPropertyName("quantization_level")] string? QuantizationLevel
  );

  private sealed record OllamaPsModel(
    string? Name,
    string? Digest,
    long? Size,
    [property: JsonPropertyName("size_vram")] long? SizeVram,
    [property: JsonPropertyName("context_length")] int? ContextLength,
    [property: JsonPropertyName("expires_at")] DateTimeOffset? ExpiresAt
  );

  private sealed record OllamaChatRequest(
    string Model,
    IReadOnlyList<OllamaChatMessage> Messages,
    bool Stream,
    JsonElement? Format,
    OllamaOptions? Options,
    [property: JsonPropertyName("keep_alive")] int? KeepAlive,
    IReadOnlyList<OllamaApiTool>? Tools,
    object? Think
  );

  private sealed record OllamaOptions(
    double? Temperature,
    int? NumCtx,
    int? NumPredict,
    int? MainGpu,
    double? TopP = null,
    double? RepeatPenalty = null,
    int? TopK = null,
    double? MinP = null,
    int? RepeatLastN = null,
    int? Seed = null,
    int? DraftNumPredict = null,
    int? NumBatch = null
  );

  private sealed record GenerationPolicy(
    OllamaContextResolution Resolution,
    int OutputTokens,
    int? MainGpu,
    Uri Endpoint,
    bool SupportsThinking,
    IReadOnlyList<string>? ThinkingValues,
    string? ThinkingDefault,
    int? KeepAlive = null
  );

  private sealed record StreamingToolResponse(
    OllamaToolResponse Response,
    ProviderTokenUsage? Usage
  );

  private sealed record OllamaChatMessage(
    string Role,
    string? Content,
    string? Thinking = null,
    [property: JsonPropertyName("tool_calls")]
    IReadOnlyList<OllamaApiToolCall>? ToolCalls = null,
    [property: JsonPropertyName("tool_name")]
    string? ToolName = null,
    [property: JsonPropertyName("tool_call_id")]
    string? ToolCallId = null,
    IReadOnlyList<string>? Images = null
  );

  private sealed record OllamaApiTool(
    string Type,
    OllamaFunctionDefinition Function
  );

  private sealed record OllamaFunctionDefinition(
    string Name,
    string Description,
    JsonElement Parameters
  );

  private sealed record OllamaApiToolCall(
    string? Type,
    OllamaApiFunctionCall? Function,
    string? Id = null
  );

  private sealed record OllamaApiFunctionCall(
    string Name,
    JsonElement Arguments
  );

  private sealed record OllamaChatChunk(
    OllamaChatMessage? Message,
    bool Done,
    string? Error,
    [property: JsonPropertyName("prompt_eval_count")] long? PromptEvalCount,
    [property: JsonPropertyName("eval_count")] long? EvalCount,
    [property: JsonPropertyName("total_duration")] long? TotalDurationNanoseconds,
    [property: JsonPropertyName("load_duration")] long? LoadDurationNanoseconds,
    [property: JsonPropertyName("prompt_eval_duration")] long? PromptEvalDurationNanoseconds,
    [property: JsonPropertyName("eval_duration")] long? EvalDurationNanoseconds
  );
}

public sealed record OllamaPullProgress(
  string Status,
  string? Digest,
  long? TotalBytes,
  long? CompletedBytes
);
