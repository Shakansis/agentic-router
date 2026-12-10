using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Providers.Cloud;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Usage;

namespace AgenticRouter.Api.Providers;

internal abstract class ManagedChatCompletionsProvider(IHttpClientFactory http, Uri endpoint)
  : OpenAiCompatibleCloudProvider(http, new Uri(endpoint, "/v1/"))
{
  protected override bool RequireCompleteStream => true;

  protected abstract ValueTask<LocalInferenceLease> AcquireAsync(CancellationToken cancellationToken);

  protected virtual ValueTask<ProviderTokenUsage?> CompleteUsageAsync(ProviderTokenUsage? usage, string? requestId,
    CancellationToken cancellationToken) => ValueTask.FromResult(usage);

  public override async Task<CloudCallResult<string>> GenerateStructuredAsync(string apiKey, string modelId,
    IReadOnlyList<ChatMessage> messages, JsonElement? schema, string stage, ProviderChatOptions? options,
    CancellationToken cancellationToken)
  {
    var started = Stopwatch.GetTimestamp();
    await using var reservation = await AcquireAsync(cancellationToken);
    reservation.BeginInference(cancellationToken);
    var result = await base.GenerateStructuredAsync(apiKey, reservation.WireModel, messages, schema, stage, options, cancellationToken);
    reservation.CompleteInference();
    return result with { Usage = AddHostTiming(result.Usage, started, reservation.LoadNanoseconds) };
  }

  public override async Task<CloudCallResult<OllamaToolResponse>> GenerateToolCallAsync(string apiKey, string modelId,
    IReadOnlyList<OllamaToolMessage> messages, IReadOnlyList<OllamaToolDefinition> tools, string stage,
    ProviderGenerationProfile? generationProfile, CancellationToken cancellationToken, ProviderChatOptions? options = null)
  {
    var started = Stopwatch.GetTimestamp();
    await using var reservation = await AcquireAsync(cancellationToken);
    reservation.BeginInference(cancellationToken);
    var result = await base.GenerateToolCallAsync(apiKey, reservation.WireModel, messages, tools, stage, generationProfile,
      cancellationToken, options);
    reservation.CompleteInference();
    return result with { Usage = AddHostTiming(result.Usage, started, reservation.LoadNanoseconds) };
  }

  public override async IAsyncEnumerable<OllamaChatUpdate> StreamChatAsync(string apiKey, string modelId,
    IReadOnlyList<ChatMessage> messages, ProviderChatOptions? options,
    [EnumeratorCancellation] CancellationToken cancellationToken)
  {
    var started = Stopwatch.GetTimestamp();
    await using var reservation = await AcquireAsync(cancellationToken);
    reservation.BeginInference(cancellationToken);
    await foreach (var update in base.StreamChatAsync(apiKey, reservation.WireModel, messages, options, cancellationToken))
    {
      if (update.Done) reservation.CompleteInference();
      yield return update.Done ? update with { Usage = AddHostTiming(update.Usage, started, reservation.LoadNanoseconds) } : update;
    }
  }

  internal async Task<CloudCallResult<OllamaToolResponse>> StreamToolCallAsync(string apiKey,
    IReadOnlyList<OllamaToolMessage> messages, IReadOnlyList<OllamaToolDefinition> tools, string stage,
    ProviderGenerationProfile profile, Func<string, CancellationToken, ValueTask>? onThinking,
    Func<string, CancellationToken, ValueTask>? onContent, InferenceObservation inference, CancellationToken cancellationToken)
  {
    var started = Stopwatch.GetTimestamp();
    await using var reservation = await AcquireAsync(cancellationToken);
    var model = reservation.WireModel;
    using var request = CreateJsonRequest("chat/completions", apiKey, CreateToolPayload(model, messages, tools, profile, true));
    reservation.BeginInference(cancellationToken);
    using var response = await SendAsync(request, stage, model, cancellationToken, HttpCompletionOption.ResponseHeadersRead);
    await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
    using var reader = new StreamReader(body);
    var content = new StringBuilder();
    var thinking = new StringBuilder();
    var calls = new SortedDictionary<int, ToolFragments>();
    ProviderTokenUsage? usage = null;
    string? finishReason = null;
    string? requestId = null;

    try
    {
      while (await reader.ReadLineAsync(cancellationToken) is { } line)
      {
        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
        var data = line[5..].Trim();
        if (data == "[DONE]")
        {
          if (finishReason is null || (calls.Count != 0) != (finishReason == "tool_calls"))
            throw Error($"{ProviderId}-tool-stream-incomplete", stage, model,
              $"{DisplayName} did not confirm a complete response and tool-call set.", response.StatusCode, false, response);
          reservation.CompleteInference();
          inference.CompleteRequest();
          usage = await CompleteUsageAsync(usage, requestId, cancellationToken);
          var message = JsonSerializer.SerializeToElement(new
          {
            tool_calls = calls.Values.Select(call => new
            {
              id = call.Id.ToString(),
              function = new { name = call.Name.ToString(), arguments = call.Arguments.ToString() }
            })
          });
          return new(new(content.ToString(), thinking.ToString(), ReadToolCalls(message)),
            AddHostTiming(usage, started, reservation.LoadNanoseconds), null);
        }

        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
          throw Error($"{ProviderId}-stream-failed", stage, model, $"{DisplayName} reported a streaming failure.", response.StatusCode, false, response);
        requestId ??= ReadString(root, "id");
        usage = ReadUsage(root) ?? usage;
        var choices = Child(root, "choices");
        if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) continue;
        finishReason = ReadString(choices[0], "finish_reason") ?? finishReason;
        var delta = Child(choices[0], "delta");
        await ObserveDeltaAsync("reasoning_content", thinking, onThinking);
        await ObserveDeltaAsync("content", content, onContent);
        var toolCalls = Child(delta, "tool_calls");
        if (toolCalls.ValueKind != JsonValueKind.Array) continue;
        foreach (var call in toolCalls.EnumerateArray())
        {
          var index = Child(call, "index");
          if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var slot) || slot < 0)
            throw new JsonException($"{DisplayName} tool call has no valid index.");
          if (!calls.TryGetValue(slot, out var fragments)) calls[slot] = fragments = new();
          fragments.Id.Append(ReadString(call, "id"));
          var function = Child(call, "function");
          fragments.Name.Append(ReadString(function, "name"));
          fragments.Arguments.Append(ReadString(function, "arguments"));
          inference.ObserveToken();
        }

        async ValueTask ObserveDeltaAsync(string key, StringBuilder output, Func<string, CancellationToken, ValueTask>? handler)
        {
          var text = ReadString(delta, key);
          if (string.IsNullOrEmpty(text)) return;
          inference.ObserveToken();
          output.Append(text);
          if (handler is not null) await handler(text, cancellationToken);
        }
      }
    }
    catch (Exception failure) when (failure is JsonException or IOException)
    {
      throw Error($"{ProviderId}-stream-invalid", stage, model, $"{DisplayName} returned an invalid or interrupted streaming response.",
        response.StatusCode, false, response, failure);
    }
    throw Error($"{ProviderId}-stream-incomplete", stage, model, $"{DisplayName} closed the stream before its completion marker.",
      response.StatusCode, false, response);
  }

  private static JsonElement Child(JsonElement parent, string name) => parent.ValueKind == JsonValueKind.Object
    && parent.TryGetProperty(name, out var child) ? child : default;

  private sealed class ToolFragments
  {
    public StringBuilder Id { get; } = new();
    public StringBuilder Name { get; } = new();
    public StringBuilder Arguments { get; } = new();
  }

  private static ProviderTokenUsage? AddHostTiming(ProviderTokenUsage? usage, long started, long? loadNanoseconds) =>
    usage is null ? null : usage with
    {
      TotalDurationNanoseconds = Stopwatch.GetElapsedTime(started).Ticks * 100,
      LoadDurationNanoseconds = loadNanoseconds
    };
}

internal sealed record LocalInferenceLease(IAsyncDisposable? Reservation, string WireModel, long? LoadNanoseconds,
  Func<ValueTask>? OnCancelled = null)
  : IAsyncDisposable
{
  private CancellationToken _inFlight;

  internal void BeginInference(CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    _inFlight = cancellationToken;
  }

  internal void CompleteInference() => _inFlight = default;

  public async ValueTask DisposeAsync()
  {
    try
    {
      if (_inFlight.IsCancellationRequested && OnCancelled is not null) await OnCancelled();
    }
    finally { if (Reservation is not null) await Reservation.DisposeAsync(); }
  }
}
