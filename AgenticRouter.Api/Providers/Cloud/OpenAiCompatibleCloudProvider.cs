using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Usage;

namespace AgenticRouter.Api.Providers.Cloud;

public abstract class OpenAiCompatibleCloudProvider : ICloudProviderAdapter
{
  private static readonly JsonSerializerOptions JsonOptions = new(
    JsonSerializerDefaults.Web
  )
  {
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
  };

  private readonly IHttpClientFactory _httpClientFactory;
  private readonly Uri _baseUri;
  public Uri InferenceEndpoint => _baseUri;

  protected OpenAiCompatibleCloudProvider(
    IHttpClientFactory httpClientFactory,
    Uri baseUri
  )
  {
    _httpClientFactory = httpClientFactory;
    _baseUri = baseUri;
  }

  public abstract string ProviderId { get; }

  public abstract string DisplayName { get; }

  public abstract string ProtocolVersion { get; }

  private bool SupportsSeed => ProviderId is ModelProviderIds.Groq or ModelProviderIds.Strata or ModelProviderIds.Seppia;
  private bool SupportsStrataSampling => ProviderId == ModelProviderIds.Strata;
  private bool SupportsExtendedSampling => SupportsStrataSampling || ProviderId == ModelProviderIds.Seppia;
  private bool? EnableSeppiaThinking(string thinking) =>
    ProviderId == ModelProviderIds.Seppia && thinking == "disabled" ? false : null;

  protected virtual bool RequireCompleteStream => false;
  protected virtual string? InferenceHttpClientName => null;

  protected virtual ProviderTokenUsage? ReadUsage(JsonElement response) => ProviderUsageMapper.FromOpenAiCompatible(response);

  protected virtual IReadOnlyList<string> SupportedThinkingModes(string? modelId)
  {
    if (ProviderId == ModelProviderIds.Groq && modelId is not null)
    {
      if (modelId.StartsWith("openai/gpt-oss-", StringComparison.Ordinal))
      {
        return ["enabled", "low", "medium", "high"];
      }
      if (modelId == "qwen/qwen3.8-27b")
      {
        return ["disabled", "enabled", "low", "medium", "high"];
      }
      if (modelId.StartsWith("qwen/qwen3-", StringComparison.Ordinal))
      {
        return ["disabled", "enabled"];
      }
    }
    if (ProviderId == ModelProviderIds.Cerebras && modelId == "zai-glm-4.7")
    {
      return ["disabled"];
    }
    return [];
  }

  private string? ResolveThinking(string modelId, string thinking)
  {
    if (!SupportedThinkingModes(modelId).Contains(thinking, StringComparer.Ordinal))
    {
      return null;
    }
    if (thinking == "disabled") return "none";
    if (thinking == "enabled")
    {
      return modelId.StartsWith("openai/gpt-oss-", StringComparison.Ordinal)
        ? "medium"
        : modelId == "qwen/qwen3.8-27b" ? "low" : "default";
    }
    return thinking;
  }

  public virtual async Task<IReadOnlyList<InstalledModel>> ListModelsAsync(
    string apiKey,
    CancellationToken cancellationToken
  )
  {
    using var request = CreateRequest(
      HttpMethod.Get,
      "models",
      apiKey
    );
    using var response = await SendAsync(
      request,
      "cloud-model-list",
      null,
      cancellationToken
    );
    using var document = await ReadDocumentAsync(
      response,
      "cloud-model-list",
      null,
      cancellationToken
    );

    if (
      !document.RootElement.TryGetProperty(
        "data",
        out var data
      )
      || data.ValueKind != JsonValueKind.Array
    )
    {
      throw Error(
        "provider-contract-invalid",
        "cloud-model-list",
        null,
        "The provider returned an invalid model list.",
        response.StatusCode,
        false,
        response
      );
    }

    var models = new List<InstalledModel>();

    foreach (var item in data.EnumerateArray())
    {
      if (
        !item.TryGetProperty(
          "id",
          out var idElement
        )
        || string.IsNullOrWhiteSpace(
          idElement.GetString()
        )
      )
      {
        continue;
      }

      var id = idElement.GetString()!;
      var reference = new ProviderModelReference(
        ProviderId,
        id
      );
      var created = ReadInt64(
        item,
        "created"
      );
      var revision = created is null
        ? ReadString(
          item,
          "version"
        )
        : created.Value.ToString(
          CultureInfo.InvariantCulture
        );
      models.Add(
        new InstalledModel(
          reference.Qualified,
          null,
          created is > 0
            ? DateTimeOffset.FromUnixTimeSeconds(
              created.Value
            )
            : null,
          revision,
          ProviderId,
          reference.Display,
          ReadCapabilities(
            item
          )
        )
      );
    }

    return await EnrichModelsAsync(
      models,
      apiKey,
      cancellationToken
    );
  }

  public virtual async Task<CloudCallResult<string>> GenerateStructuredAsync(
    string apiKey,
    string modelId,
    IReadOnlyList<ChatMessage> messages,
    JsonElement? schema,
    string stage,
    ProviderChatOptions? options,
    CancellationToken cancellationToken
  )
  {
    options ??= ProviderChatOptions.Empty;
    Dictionary<string, object?> responseFormat = schema is null
      ? new()
      {
        ["type"] = "json_object"
      }
      : new()
      {
        ["type"] = "json_schema",
        ["json_schema"] = new
        {
          name = "agentic_router_response",
          strict = true,
          schema
        }
      };
    using var request = CreateJsonRequest(
      "chat/completions",
      apiKey,
      new
      {
        model = modelId,
        messages = options.Images.Count == 0
          ? messages
          : ToMultimodalMessages(messages, options.Images),
        temperature = options.EffectiveGenerationProfile.Temperature,
        top_p = options.EffectiveGenerationProfile.TopP,
        top_k = SupportsExtendedSampling ? options.EffectiveGenerationProfile.TopK : null,
        min_p = SupportsExtendedSampling ? options.EffectiveGenerationProfile.MinP : null,
        repetition_penalty = SupportsStrataSampling ? options.EffectiveGenerationProfile.RepeatPenalty : null,
        penalty_last_n = SupportsStrataSampling ? options.EffectiveGenerationProfile.RepeatLastN : null,
        seed = SupportsSeed ? options.EffectiveGenerationProfile.Seed : null,
        reasoning_effort = ResolveThinking(modelId, options.EffectiveGenerationProfile.Thinking),
        enable_thinking = EnableSeppiaThinking(options.EffectiveGenerationProfile.Thinking),
        max_tokens = options.EffectiveGenerationProfile.MaximumOutputTokens,
        stream = false,
        response_format = responseFormat
      }
    );
    using var response = await SendAsync(
      request,
      stage,
      modelId,
      cancellationToken
    );
    using var document = await ReadDocumentAsync(
      response,
      stage,
      modelId,
      cancellationToken
    );
    var content = ReadAssistantContent(
      document.RootElement
    );

    if (content is null)
    {
      throw Error(
        "provider-contract-invalid",
        stage,
        modelId,
        "The provider returned no assistant content.",
        response.StatusCode,
        false,
        response
      );
    }

    return new CloudCallResult<string>(
      content,
      ReadUsage(
        document.RootElement
      ),
      ReadRateLimit(
        response
      )
    );
  }

  public virtual async Task<CloudCallResult<OllamaToolResponse>> GenerateToolCallAsync(
    string apiKey,
    string modelId,
    IReadOnlyList<OllamaToolMessage> messages,
    IReadOnlyList<OllamaToolDefinition> tools,
    string stage,
    ProviderGenerationProfile? generationProfile,
    CancellationToken cancellationToken,
    ProviderChatOptions? options = null
  )
  {
    generationProfile ??= ProviderGenerationProfiles.Deterministic;
    using var request = CreateJsonRequest(
      "chat/completions",
      apiKey,
      CreateToolPayload(modelId, messages, tools, generationProfile, false)
    );
    using var response = await SendAsync(
      request,
      stage,
      modelId,
      cancellationToken
    );
    using var document = await ReadDocumentAsync(
      response,
      stage,
      modelId,
      cancellationToken
    );
    var message = ReadAssistantMessage(
      document.RootElement
    );

    if (message is null)
    {
      throw Error(
        "provider-contract-invalid",
        stage,
        modelId,
        "The provider returned no assistant tool message.",
        response.StatusCode,
        false,
        response
      );
    }

    return new CloudCallResult<OllamaToolResponse>(
      new OllamaToolResponse(
        ReadString(
          message.Value,
          "content"
        ),
        ReadString(
          message.Value,
          "reasoning"
        ) ?? ReadString(
          message.Value,
          "reasoning_content"
        ),
        ReadToolCalls(
          message.Value
        )
      ),
      ReadUsage(
        document.RootElement
      ),
      ReadRateLimit(
        response
      )
    );
  }

  protected object CreateToolPayload(string modelId, IReadOnlyList<OllamaToolMessage> messages,
    IReadOnlyList<OllamaToolDefinition> tools, ProviderGenerationProfile profile, bool stream) => new
    {
      model = modelId,
      messages = ToOpenAiMessages(messages),
      tools = tools.Count == 0 ? null : tools.Select(tool => new
      {
        type = "function",
        function = new { name = tool.Name, description = tool.Description, parameters = tool.Parameters }
      }),
      tool_choice = tools.Count == 0 ? null : "auto",
      temperature = profile.Temperature,
      top_p = profile.TopP,
      top_k = SupportsExtendedSampling ? profile.TopK : null,
      min_p = SupportsExtendedSampling ? profile.MinP : null,
      repetition_penalty = SupportsStrataSampling ? profile.RepeatPenalty : null,
      penalty_last_n = SupportsStrataSampling ? profile.RepeatLastN : null,
      seed = SupportsSeed ? profile.Seed : null,
      reasoning_effort = ResolveThinking(modelId, profile.Thinking),
      enable_thinking = EnableSeppiaThinking(profile.Thinking),
      max_tokens = profile.MaximumOutputTokens,
      stream_options = stream && ProviderId == ModelProviderIds.Seppia ? new { include_usage = true } : null,
      stream
    };

  public virtual async IAsyncEnumerable<OllamaChatUpdate> StreamChatAsync(
    string apiKey,
    string modelId,
    IReadOnlyList<ChatMessage> messages,
    ProviderChatOptions? options,
    [EnumeratorCancellation] CancellationToken cancellationToken
  )
  {
    options ??= ProviderChatOptions.Empty;
    using var request = CreateJsonRequest(
      "chat/completions",
      apiKey,
      new
      {
        model = modelId,
        messages = ToMultimodalMessages(
          messages,
          options.Images
        ),
        temperature = options.EffectiveGenerationProfile.Temperature,
        top_p = options.EffectiveGenerationProfile.TopP,
        top_k = SupportsExtendedSampling ? options.EffectiveGenerationProfile.TopK : null,
        min_p = SupportsExtendedSampling ? options.EffectiveGenerationProfile.MinP : null,
        repetition_penalty = SupportsStrataSampling ? options.EffectiveGenerationProfile.RepeatPenalty : null,
        penalty_last_n = SupportsStrataSampling ? options.EffectiveGenerationProfile.RepeatLastN : null,
        seed = SupportsSeed ? options.EffectiveGenerationProfile.Seed : null,
        reasoning_effort = ResolveThinking(modelId, options.EffectiveGenerationProfile.Thinking),
        enable_thinking = EnableSeppiaThinking(options.EffectiveGenerationProfile.Thinking),
        max_tokens = options.EffectiveGenerationProfile.MaximumOutputTokens,
        stream = true,
        citation_options = options.WebSearchEnabled
          ? "enabled"
          : "disabled",
        stream_options = new
        {
          include_usage = !SupportsStrataSampling
        }
      }
    );
    using var response = await SendAsync(
      request,
      "generation",
      modelId,
      cancellationToken,
      HttpCompletionOption.ResponseHeadersRead
    );
    var rateLimit = ReadRateLimit(
      response
    );
    await using var stream = await response.Content.ReadAsStreamAsync(
      cancellationToken
    );
    using var reader = new StreamReader(
      stream,
      Encoding.UTF8,
      true,
      16_384,
      false
    );
    ProviderTokenUsage? finalUsage = null;
    var accepted = false;
    var finished = false;
    var citations = new Dictionary<string, ProviderCitation>(
      StringComparer.Ordinal
    );
    var searchQueries = 0;

    while (true)
    {
      string? line;
      try { line = await reader.ReadLineAsync(cancellationToken); }
      catch (IOException failure) when (RequireCompleteStream && !cancellationToken.IsCancellationRequested)
      {
        throw Error("provider-stream-invalid", "generation", modelId, "The provider connection ended during streaming.",
          response.StatusCode, false, response, failure);
      }

      if (line is null)
      {
        break;
      }

      if (!line.StartsWith(
        "data:",
        StringComparison.Ordinal
      ))
      {
        continue;
      }

      var payload = line[5..].Trim();

      if (string.Equals(
        payload,
        "[DONE]",
        StringComparison.Ordinal
      ))
      {
        if (RequireCompleteStream && !finished)
          throw Error("provider-stream-incomplete", "generation", modelId, "The provider did not confirm a finish reason.",
            response.StatusCode, false, response);
        yield return new OllamaChatUpdate(
          false,
          null,
          true,
          finalUsage,
          rateLimit,
          citations.Values.ToArray(),
          new ProviderActivityMetadata(
            ImageCount: options.Images.Count,
            ImageBytes: options.Images.Sum(
              image => image.Bytes.LongLength
            ),
            SearchQueryCount: searchQueries,
            GroundedRequestCount: options.WebSearchEnabled
              ? 1
              : 0,
            CitationCount: citations.Count,
            Accuracy: UsageAccuracy.Exact
          )
        );
        yield break;
      }

      JsonDocument document;

      try
      {
        document = JsonDocument.Parse(
          payload
        );
      }
      catch (JsonException exception)
      {
        throw Error(
          "provider-stream-invalid",
          "generation",
          modelId,
          "The provider returned an invalid streaming event.",
          response.StatusCode,
          false,
          response,
          exception
        );
      }

      using (document)
      {
        if (RequireCompleteStream && (document.RootElement.ValueKind != JsonValueKind.Object
          || document.RootElement.TryGetProperty("error", out _)))
        {
          throw Error("provider-stream-invalid", "generation", modelId,
            "The runtime reported a failure during streaming.", response.StatusCode, false, response);
        }
        finalUsage = ReadUsage(
          document.RootElement
        ) ?? finalUsage;
        foreach (var citation in ReadCitations(
          document.RootElement
        ))
        {
          citations[citation.Url] = citation;
        }
        searchQueries += ReadSearchQueryCount(
          document.RootElement
        );
        if (RequireCompleteStream && document.RootElement.TryGetProperty("choices", out var frames)
          && frames.ValueKind == JsonValueKind.Array && frames.GetArrayLength() > 0 && frames[0].ValueKind == JsonValueKind.Object)
          finished |= !string.IsNullOrEmpty(ReadString(frames[0], "finish_reason"));
        var delta = ReadDeltaContent(
          document.RootElement
        );
        var thinking = RequireCompleteStream && document.RootElement.TryGetProperty("choices", out var choices)
          && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
          && choices[0].TryGetProperty("delta", out var choiceDelta)
          ? ReadString(choiceDelta, "reasoning_content") : null;

        if (!string.IsNullOrEmpty(
          delta
        ) || !string.IsNullOrEmpty(thinking))
        {
          if (!accepted)
          {
            accepted = true;
            yield return new OllamaChatUpdate(
              true,
              null
            );
          }

          yield return new OllamaChatUpdate(
            false,
            delta,
            ThinkingDelta: thinking
          );
        }
      }
    }

    if (RequireCompleteStream)
    {
      throw Error("provider-stream-incomplete", "generation", modelId,
        "The runtime closed the stream before its completion marker.", response.StatusCode, false, response);
    }

    yield return new OllamaChatUpdate(
      false,
      null,
      true,
      finalUsage,
      rateLimit,
      citations.Values.ToArray(),
      new ProviderActivityMetadata(
        ImageCount: options.Images.Count,
        ImageBytes: options.Images.Sum(
          image => image.Bytes.LongLength
        ),
        SearchQueryCount: searchQueries,
        GroundedRequestCount: options.WebSearchEnabled
          ? 1
          : 0,
        CitationCount: citations.Count,
        Accuracy: UsageAccuracy.Exact
      )
    );
  }

  private static IReadOnlyList<object> ToMultimodalMessages(
    IReadOnlyList<ChatMessage> messages,
    IReadOnlyList<ProviderImagePayload> images
  )
  {
    var lastUserIndex = -1;

    for (var index = 0; index < messages.Count; index++)
    {
      if (string.Equals(
        messages[index].Role,
        "user",
        StringComparison.Ordinal
      ))
      {
        lastUserIndex = index;
      }
    }

    return messages.Select(
      (
        message,
        index
      ) =>
      {
        if (index != lastUserIndex || images.Count == 0)
        {
          return (object)new
          {
            message.Role,
            message.Content
          };
        }

        var parts = new List<object>
        {
          new
          {
            type = "text",
            text = message.Content
          }
        };
        parts.AddRange(
          images.Select(
            image => (object)new
            {
              type = "image_url",
              image_url = new
              {
                url = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Bytes)}"
              }
            }
          )
        );
        return new
        {
          message.Role,
          content = parts
        };
      }
    ).ToArray();
  }

  private static IReadOnlyList<ProviderCitation> ReadCitations(
    JsonElement root
  )
  {
    var result = new List<ProviderCitation>();
    ReadCitationArray(
      root,
      "citations",
      result
    );

    if (
      root.TryGetProperty(
        "choices",
        out var choices
      )
      && choices.ValueKind == JsonValueKind.Array
    )
    {
      foreach (var choice in choices.EnumerateArray())
      {
        if (
          choice.TryGetProperty(
            "delta",
            out var delta
          )
        )
        {
          ReadCitationArray(
            delta,
            "citations",
            result
          );
        }

        if (
          choice.TryGetProperty(
            "message",
            out var message
          )
        )
        {
          ReadCitationArray(
            message,
            "citations",
            result
          );
        }
      }
    }

    return result;
  }

  private static void ReadCitationArray(
    JsonElement parent,
    string propertyName,
    List<ProviderCitation> result
  )
  {
    if (
      parent.ValueKind != JsonValueKind.Object
      || !parent.TryGetProperty(
        propertyName,
        out var citations
      )
      || citations.ValueKind != JsonValueKind.Array
    )
    {
      return;
    }

    foreach (var item in citations.EnumerateArray())
    {
      var url = item.ValueKind == JsonValueKind.String
        ? item.GetString()
        : ReadString(
          item,
          "url"
        );

      if (
        !Uri.TryCreate(
          url,
          UriKind.Absolute,
          out var uri
        )
        || !string.Equals(
          uri.Scheme,
          Uri.UriSchemeHttps,
          StringComparison.Ordinal
        )
      )
      {
        throw new CapabilityException(
          "invalid-citation",
          "provider-citations",
          "The provider returned an unsafe citation URL.",
          "Provider citations must use absolute HTTPS URLs.",
          null,
          null
        );
      }

      result.Add(
        new ProviderCitation(
          $"source-{result.Count + 1}",
          item.ValueKind == JsonValueKind.Object
            ? ReadString(
              item,
              "title"
            ) ?? uri.Host
            : uri.Host,
          uri.AbsoluteUri
        )
      );
    }
  }

  private static int ReadSearchQueryCount(
    JsonElement root
  )
  {
    if (
      root.TryGetProperty(
        "search_query_count",
        out var count
      )
      && count.TryGetInt32(
        out var parsed
      )
    )
    {
      return Math.Max(
        0,
        parsed
      );
    }

    return 0;
  }

  protected virtual Task<IReadOnlyList<InstalledModel>> EnrichModelsAsync(
    IReadOnlyList<InstalledModel> models,
    string apiKey,
    CancellationToken cancellationToken
  )
  {
    return Task.FromResult(
      models
    );
  }

  protected HttpRequestMessage CreateRequest(
    HttpMethod method,
    string path,
    string apiKey
  )
  {
    var request = new HttpRequestMessage(
      method,
      new Uri(
        _baseUri,
        path
      )
    );
    if (apiKey.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    request.Headers.Accept.Add(
      new MediaTypeWithQualityHeaderValue(
        "application/json"
      )
    );
    return request;
  }

  protected HttpRequestMessage CreateJsonRequest(
    string path,
    string apiKey,
    object payload
  )
  {
    var request = CreateRequest(
      HttpMethod.Post,
      path,
      apiKey
    );
    request.Content = JsonContent.Create(
      payload,
      options: JsonOptions
    );
    return request;
  }

  protected async Task<HttpResponseMessage> SendAsync(
    HttpRequestMessage request,
    string stage,
    string? modelId,
    CancellationToken cancellationToken,
    HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
    string? clientName = null,
    bool retryAmbiguousFailure = true
  )
  {
    HttpResponseMessage response;

    try
    {
      await ConfigureRequestAsync(request, cancellationToken);
      clientName ??= InferenceHttpClientName;
      using var client = clientName is null
        ? _httpClientFactory.CreateClient()
        : _httpClientFactory.CreateClient(clientName);
      response = await client
        .SendAsync(
          request,
          completionOption,
          cancellationToken
        );
    }
    catch (OperationCanceledException exception) when (
      !cancellationToken.IsCancellationRequested
    )
    {
      throw new CloudProviderException(
        "provider-timeout",
        stage,
        ProviderId,
        modelId,
        $"{DisplayName} did not complete the request in time.",
        504,
        retryAmbiguousFailure,
        null,
        exception
      );
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (HttpRequestException exception)
    {
      throw new CloudProviderException(
        "provider-disconnected",
        stage,
        ProviderId,
        modelId,
        $"{DisplayName} could not be reached.",
        null,
        retryAmbiguousFailure,
        null,
        exception
      );
    }

    if (!response.IsSuccessStatusCode)
    {
      using var rejected = response;
      var error = await ReadSanitizedErrorAsync(
        response,
        request.Headers.Authorization?.Parameter,
        cancellationToken
      );
      var rateLimit = ReadRateLimit(
        response
      );
      var retryAfter = ReadRetryAfter(
        response
      );
      var status = (int)response.StatusCode;
      var contextWindow = response.StatusCode == HttpStatusCode.BadRequest
        ? ReadRejectedContextWindow(error)
        : null;
      var code = contextWindow is not null
        ? CloudProviderException.ContextWindowExceeded
        : response.StatusCode == HttpStatusCode.TooManyRequests
        ? "provider-rate-limited"
        : response.StatusCode is HttpStatusCode.Unauthorized
          or HttpStatusCode.Forbidden
          ? "provider-key-invalid"
          : response.StatusCode == HttpStatusCode.NotFound
            ? "provider-model-unavailable"
            : "provider-request-failed";
      throw new CloudProviderException(
        code,
        stage,
        ProviderId,
        modelId,
        $"{DisplayName} rejected the request. {error}",
        status,
        status == 429 || (retryAmbiguousFailure && status is 408 or >= 500),
        rateLimit,
        retryAfter: retryAfter
      )
      {
        ContextWindowTokens = contextWindow
      };
    }

    return response;
  }

  protected virtual Task ConfigureRequestAsync(
    HttpRequestMessage request,
    CancellationToken cancellationToken
  ) => Task.CompletedTask;

  protected virtual int? ReadRejectedContextWindow(string diagnostic) => null;

  protected ProviderRateLimitSnapshot? ReadRateLimit(
    HttpResponseMessage response
  )
  {
    var requestLimit = ReadHeaderLong(
      response,
      "x-ratelimit-limit-requests"
    );
    var requestRemaining = ReadHeaderLong(
      response,
      "x-ratelimit-remaining-requests"
    );
    var tokenLimit = ReadHeaderLong(
      response,
      "x-ratelimit-limit-tokens"
    );
    var tokenRemaining = ReadHeaderLong(
      response,
      "x-ratelimit-remaining-tokens"
    );
    var requestReset = ReadReset(
      response,
      "x-ratelimit-reset-requests"
    );
    var tokenReset = ReadReset(
      response,
      "x-ratelimit-reset-tokens"
    );

    if (
      requestLimit is null
      && requestRemaining is null
      && tokenLimit is null
      && tokenRemaining is null
      && requestReset is null
      && tokenReset is null
    )
    {
      return null;
    }

    return new ProviderRateLimitSnapshot(
      requestLimit,
      requestRemaining,
      requestReset,
      tokenLimit,
      tokenRemaining,
      tokenReset,
      "provider-headers",
      DateTimeOffset.UtcNow
    );
  }

  protected ProviderModelCapabilities ReadCapabilities(
    JsonElement model
  )
  {
    var advertisedWindow = ReadInt64(model, "context_window");
    var maximumWindow = ReadNestedInt64(model, "limits", "max_context_length");
    var context = advertisedWindow is > 0 and <= int.MaxValue ? advertisedWindow : maximumWindow;
    var tokens = context is > 0 and <= int.MaxValue ? (int?)context.Value : null;
    var capabilities = model.TryGetProperty(
      "capabilities",
      out var value
    )
      ? value
      : default;
    var tools = ReadCapability(
      capabilities,
      "tools",
      "tool_use",
      "function_calling"
    );
    var vision = ReadCapability(
      capabilities,
      "vision",
      "image"
    );
    var webSearch = ReadCapability(
      capabilities,
      "web_search",
      "browser_search"
    );
    var structured = ReadCapability(
      capabilities,
      "structured_output",
      "json_schema"
    );
    var reasoning = ReadCapability(
      capabilities,
      "reasoning",
      "thinking"
    );
    var modelId = ReadString(model, "id");
    var thinkingModes = SupportedThinkingModes(modelId);
    var generationParameters = new List<string>
    {
      "temperature", "topP", "maximumOutputTokens"
    };
    if (SupportsSeed) generationParameters.Add("seed");
    if (thinkingModes.Count > 0) generationParameters.Add("thinking");
    var streaming = capabilities.ValueKind == JsonValueKind.Undefined
      || ReadCapability(
        capabilities,
        "streaming"
      );
    var confirmed = capabilities.ValueKind is
      JsonValueKind.Object
      or JsonValueKind.Array;

    return new ProviderModelCapabilities(
      true,
      streaming,
      tools,
      vision,
      webSearch,
      tokens,
      confirmed
        ? "provider-model-metadata"
        : "provider-adapter-default",
      confirmed,
      StructuredOutput: structured,
      Reasoning: reasoning || thinkingModes.Count > 0,
      ProviderNativeWebSearch: webSearch,
      Citations: webSearch,
      MaximumImageCount: vision
        ? CapabilityLimits.MaximumImageCount
        : 0,
      MaximumImageBytes: vision
        ? CapabilityLimits.MaximumImageBytes
        : 0,
      SupportedImageMimeTypes: vision
        ? CapabilityLimits.ImageMimeTypes
        : [],
      AdapterGenerationParameters: generationParameters,
      ThinkingModes: thinkingModes,
      ContextLimit: tokens is int limit ? new(limit, ProviderContextLimit.ModelWindow,
        advertisedWindow is > 0 and <= int.MaxValue ? "context_window" : "limits.max_context_length") : null
    );
  }

  protected CloudProviderException Error(
    string code,
    string stage,
    string? modelId,
    string message,
    HttpStatusCode statusCode,
    bool retryable,
    HttpResponseMessage response,
    Exception? innerException = null
  )
  {
    return new CloudProviderException(
      code,
      stage,
      ProviderId,
      modelId,
      message,
      (int)statusCode,
      retryable,
      ReadRateLimit(
        response
      ),
      innerException,
      ReadRetryAfter(
        response
      )
    );
  }

  private static TimeSpan? ReadRetryAfter(
    HttpResponseMessage response
  )
  {
    var value = response.Headers.RetryAfter;

    if (value?.Delta is not null)
    {
      return value.Delta.Value;
    }

    if (value?.Date is null)
    {
      return null;
    }

    var delay = value.Date.Value - DateTimeOffset.UtcNow;
    return delay > TimeSpan.Zero
      ? delay
      : TimeSpan.Zero;
  }

  protected static string? ReadString(
    JsonElement parent,
    string propertyName
  )
  {
    return parent.TryGetProperty(
        propertyName,
        out var value
      ) && value.ValueKind == JsonValueKind.String
        ? value.GetString()
        : null;
  }

  protected static long? ReadInt64(
    JsonElement parent,
    string propertyName
  )
  {
    return parent.TryGetProperty(
        propertyName,
        out var value
      ) && value.TryGetInt64(
        out var parsed
      )
        ? parsed
        : null;
  }

  private static IReadOnlyList<object> ToOpenAiMessages(
    IReadOnlyList<OllamaToolMessage> messages
  )
  {
    var result = new List<object>();
    var latestCallIds = new Dictionary<string, string>(
      StringComparer.Ordinal
    );

    for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
    {
      var message = messages[messageIndex];
      var calls = message.ToolCalls?.Select(
        call => new
        {
          id = call.Id
            ?? $"call_{messageIndex}_{call.Name}",
          type = "function",
          function = new
          {
            name = call.Name,
            arguments = call.Arguments.GetRawText()
          }
        }
      ).ToArray();

      if (calls is not null)
      {
        foreach (var call in calls)
        {
          latestCallIds[call.function.name] = call.id;
        }
      }

      var toolCallId = message.ToolCallId
        ?? (message.ToolName is not null
        && latestCallIds.TryGetValue(
          message.ToolName,
          out var matchedId
        )
          ? matchedId
          : message.ToolName);
      object? content = message.Content;
      if (
        string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase)
        && message.Images is { Count: > 0 }
      )
      {
        var parts = new List<object>
        {
          new { type = "text", text = message.Content ?? string.Empty }
        };
        parts.AddRange(
          message.Images.Select(
            image => (object)new
            {
              type = "image_url",
              image_url = new
              {
                url = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Bytes)}"
              }
            }
          )
        );
        content = parts;
      }
      result.Add(
        new
        {
          role = message.Role,
          content,
          tool_call_id = toolCallId,
          tool_calls = calls
        }
      );
    }

    return result;
  }

  protected IReadOnlyList<OllamaToolCall> ReadToolCalls(
    JsonElement message
  )
  {
    if (
      !message.TryGetProperty(
        "tool_calls",
        out var calls
      )
      || calls.ValueKind != JsonValueKind.Array
    )
    {
      return [];
    }

    var result = new List<OllamaToolCall>();

    foreach (var call in calls.EnumerateArray())
    {
      var hasFunction = call.ValueKind == JsonValueKind.Object && call.TryGetProperty("function", out _);
      var function = hasFunction ? call.GetProperty("function") : default;
      var name = function.ValueKind == JsonValueKind.Object ? ReadString(function, "name") : null;
      var arguments = function.ValueKind == JsonValueKind.Object ? ReadString(function, "arguments") : null;
      JsonElement parsed;
      try
      {
        using var document = JsonDocument.Parse(arguments ?? "null");
        parsed = document.RootElement.Clone();
      }
      catch (JsonException)
      {
        // Preserve the invalid call for individual Host rejection alongside valid siblings.
        parsed = JsonSerializer.SerializeToElement(arguments);
      }
      result.Add(new OllamaToolCall(name ?? string.Empty, parsed,
        call.ValueKind == JsonValueKind.Object ? ReadString(call, "id") : null));
    }

    return result;
  }

  private static JsonElement? ReadAssistantMessage(
    JsonElement root
  )
  {
    if (
      root.TryGetProperty(
        "choices",
        out var choices
      )
      && choices.ValueKind == JsonValueKind.Array
    )
    {
      var first = choices.EnumerateArray().FirstOrDefault();

      if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty(
        "message",
        out var message
      ))
      {
        return message;
      }
    }

    return null;
  }

  private static string? ReadAssistantContent(
    JsonElement root
  )
  {
    var message = ReadAssistantMessage(
      root
    );

    return message is null
      ? null
      : ReadString(
        message.Value,
        "content"
      );
  }

  private static string? ReadDeltaContent(
    JsonElement root
  )
  {
    if (
      !root.TryGetProperty(
        "choices",
        out var choices
      )
      || choices.ValueKind != JsonValueKind.Array
    )
    {
      return null;
    }

    var first = choices.EnumerateArray().FirstOrDefault();

    return first.ValueKind == JsonValueKind.Object && first.TryGetProperty(
      "delta",
      out var delta
    )
      ? ReadString(
        delta,
        "content"
      )
      : null;
  }

  protected async Task<JsonDocument> ReadDocumentAsync(
    HttpResponseMessage response,
    string stage,
    string? modelId,
    CancellationToken cancellationToken
  )
  {
    try
    {
      return await JsonDocument.ParseAsync(
        await response.Content.ReadAsStreamAsync(
          cancellationToken
        ),
        cancellationToken: cancellationToken
      );
    }
    catch (JsonException exception)
    {
      throw new CloudProviderException(
        "provider-contract-invalid",
        stage,
        ProviderId,
        modelId,
        "The provider returned invalid JSON.",
        (int)response.StatusCode,
        false,
        null,
        exception
      );
    }
  }

  private static async Task<string> ReadSanitizedErrorAsync(
    HttpResponseMessage response,
    string? apiKey,
    CancellationToken cancellationToken
  )
  {
    var body = await response.Content.ReadAsStringAsync(
      cancellationToken
    );

    if (body.Length > 2_048)
    {
      body = body[..2_048];
    }

    try
    {
      using var document = JsonDocument.Parse(
        body
      );

      if (
        document.RootElement.TryGetProperty(
          "error",
          out var error
        )
      )
      {
        var diagnostic = ReadString(
          error,
          "message"
        )
          ?? (
            error.ValueKind == JsonValueKind.String
              ? error.GetString()
              : null
          )
          ?? "No provider diagnostic was available.";
        return string.IsNullOrEmpty(
          apiKey
        )
          ? diagnostic
          : diagnostic.Replace(
            apiKey,
            "[redacted]",
            StringComparison.Ordinal
          );
      }
    }
    catch (JsonException)
    {
    }

    return "No provider diagnostic was available.";
  }

  private static long? ReadHeaderLong(
    HttpResponseMessage response,
    string name
  )
  {
    return response.Headers.TryGetValues(
        name,
        out var values
      ) && long.TryParse(
        values.FirstOrDefault(),
        NumberStyles.Integer,
        CultureInfo.InvariantCulture,
        out var parsed
      )
        ? parsed
        : null;
  }

  private static DateTimeOffset? ReadReset(
    HttpResponseMessage response,
    string name
  )
  {
    if (!response.Headers.TryGetValues(
      name,
      out var values
    ))
    {
      return null;
    }

    var value = values.FirstOrDefault();

    if (DateTimeOffset.TryParse(
      value,
      CultureInfo.InvariantCulture,
      DateTimeStyles.AssumeUniversal,
      out var date
    ))
    {
      return date.ToUniversalTime();
    }

    if (
      double.TryParse(
        value?.TrimEnd(
          's'
        ),
        NumberStyles.Float,
        CultureInfo.InvariantCulture,
        out var seconds
      )
    )
    {
      return DateTimeOffset.UtcNow.AddSeconds(
        seconds
      );
    }

    return null;
  }

  private static long? ReadNestedInt64(
    JsonElement parent,
    string containerName,
    string propertyName
  )
  {
    return parent.TryGetProperty(
        containerName,
        out var container
      )
      ? ReadInt64(
        container,
        propertyName
      )
      : null;
  }

  private static bool ReadCapability(
    JsonElement capabilities,
    params string[] names
  )
  {
    if (capabilities.ValueKind == JsonValueKind.Object)
    {
      return names.Any(
        name => capabilities.TryGetProperty(
          name,
          out var value
        ) && value.ValueKind == JsonValueKind.True
      );
    }

    if (capabilities.ValueKind == JsonValueKind.Array)
    {
      return capabilities.EnumerateArray().Any(
        item => item.ValueKind == JsonValueKind.String
          && names.Contains(
            item.GetString(),
            StringComparer.OrdinalIgnoreCase
          )
      );
    }

    return false;
  }
}

public sealed class GroqCloudProvider : OpenAiCompatibleCloudProvider
{
  public GroqCloudProvider(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration
  )
    : base(
      httpClientFactory,
      new Uri(
        configuration["AgenticRouter:Providers:GroqBaseUrl"]
          ?? "https://api.groq.com/openai/v1/",
        UriKind.Absolute
      )
    )
  {
  }

  public override string ProviderId => ModelProviderIds.Groq;

  public override string DisplayName => "Groq";

  public override string ProtocolVersion => "groq-openai-v1";

  protected override Task<IReadOnlyList<InstalledModel>> EnrichModelsAsync(
    IReadOnlyList<InstalledModel> models,
    string apiKey,
    CancellationToken cancellationToken
  )
  {
    cancellationToken.ThrowIfCancellationRequested();

    return Task.FromResult<IReadOnlyList<InstalledModel>>(
      models.Select(
        model =>
        {
          var reference = ProviderModelReference.Parse(
            model.Name
          );
          var webSearch = string.Equals(
            reference.ModelId,
            "groq/compound",
            StringComparison.Ordinal
          ) || string.Equals(
            reference.ModelId,
            "groq/compound-mini",
            StringComparison.Ordinal
          );
          var capabilities = model.Capabilities;

          return capabilities is null
            ? model
            : model with
            {
              Capabilities = capabilities with
              {
                WebSearch = webSearch,
                ProviderNativeWebSearch = webSearch,
                Citations = webSearch,
                Source = webSearch
                  ? "provider-adapter-official-compatibility"
                  : capabilities.Source
              }
            };
        }
      ).ToArray()
    );
  }
}

public sealed class CerebrasCloudProvider : OpenAiCompatibleCloudProvider
{
  private readonly IHttpClientFactory _httpClientFactory;
  private readonly Uri _publicBaseUri;

  public CerebrasCloudProvider(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration
  )
    : base(
      httpClientFactory,
      new Uri(
        configuration["AgenticRouter:Providers:CerebrasBaseUrl"]
          ?? "https://api.cerebras.ai/v1/",
        UriKind.Absolute
      )
    )
  {
    _httpClientFactory = httpClientFactory;
    _publicBaseUri = new Uri(
      configuration["AgenticRouter:Providers:CerebrasPublicBaseUrl"]
        ?? "https://api.cerebras.ai/public/v1/",
      UriKind.Absolute
    );
  }

  public override string ProviderId => ModelProviderIds.Cerebras;

  public override string DisplayName => "Cerebras";

  public override string ProtocolVersion => "cerebras-openai-v2";

  protected override async Task<IReadOnlyList<InstalledModel>> EnrichModelsAsync(
    IReadOnlyList<InstalledModel> models,
    string apiKey,
    CancellationToken cancellationToken
  )
  {
    var enriched = new List<InstalledModel>();

    foreach (var model in models)
    {
      var reference = ProviderModelReference.Parse(
        model.Name
      );
      using var response = await _httpClientFactory.CreateClient().GetAsync(
        new Uri(
          _publicBaseUri,
          $"models/{Uri.EscapeDataString(reference.ModelId)}"
        ),
        cancellationToken
      );

      if (!response.IsSuccessStatusCode)
      {
        enriched.Add(
          model
        );
        continue;
      }

      using var document = await JsonDocument.ParseAsync(
        await response.Content.ReadAsStreamAsync(
          cancellationToken
        ),
        cancellationToken: cancellationToken
      );
      var capabilities = ReadCapabilities(document.RootElement);
      enriched.Add(
        model with
        {
          Capabilities = capabilities with
          {
            ContextTokens = capabilities.ContextTokens ?? model.Capabilities?.ContextTokens,
            ContextLimit = capabilities.ContextLimit ?? model.Capabilities?.ContextLimit
          },
          Pricing = ReadPublicPricing(
            document.RootElement
          )
        }
      );
    }

    return enriched;
  }

  private static ProviderModelPricing? ReadPublicPricing(
    JsonElement model
  )
  {
    if (
      !model.TryGetProperty(
        "pricing",
        out var pricing
      )
      || pricing.ValueKind != JsonValueKind.Object
    )
    {
      return null;
    }

    var input = ReadDecimal(
      pricing,
      "prompt"
    );
    var output = ReadDecimal(
      pricing,
      "completion"
    );

    return input is null && output is null
      ? null
      : new ProviderModelPricing(
        input,
        output,
        "USD",
        "provider-public-model-metadata"
      );
  }

  private static decimal? ReadDecimal(
    JsonElement parent,
    string propertyName
  )
  {
    if (!parent.TryGetProperty(
      propertyName,
      out var value
    ))
    {
      return null;
    }

    return value.ValueKind switch
    {
      JsonValueKind.Number when value.TryGetDecimal(
        out var numeric
      ) => numeric,
      JsonValueKind.String when decimal.TryParse(
        value.GetString(),
        NumberStyles.Float,
        CultureInfo.InvariantCulture,
        out var text
      ) => text,
      _ => null
    };
  }
}
