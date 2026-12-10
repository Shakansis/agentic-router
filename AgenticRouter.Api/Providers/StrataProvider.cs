using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgenticRouter.Api.Runtime;
using AgenticRouter.Api.Usage;

namespace AgenticRouter.Api.Providers;

internal sealed partial class StrataProvider(IHttpClientFactory http, StrataRuntime runtime, StrataRuntime.Target target)
  : ManagedChatCompletionsProvider(http, target.Endpoint)
{
  public override string ProviderId => ModelProviderIds.Strata;
  public override string DisplayName => "Strata";
  public override string ProtocolVersion => "strata-chat-completions-v1";
  protected override string InferenceHttpClientName => StrataRuntime.InferenceHttpClientName;

  protected override IReadOnlyList<string> SupportedThinkingModes(string? modelId) => ["disabled", "low", "medium", "high"];

  protected override int? ReadRejectedContextWindow(string diagnostic)
  {
    var match = ContextOverflow().Match(diagnostic);
    return int.TryParse(match.Groups["window"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var window)
      && window > 0 ? window : null;
  }

  [GeneratedRegex(@"\Arequest exceeds the context window: (?:the )?prompt \([0-9]+ tokens\) (?:leaves no room to answer in the context \((?<window>[0-9]+)\);|\+ max tokens \([0-9]+\) exceeds the context \((?<window>[0-9]+)\);|leaves [0-9]+ of the (?<window>[0-9]+)-token context,)")]
  private static partial Regex ContextOverflow();

  protected override ProviderTokenUsage? ReadUsage(JsonElement response)
  {
    var usage = base.ReadUsage(response);
    if (usage is null || !response.TryGetProperty("timings", out var timings) || timings.ValueKind != JsonValueKind.Object)
      return usage;
    long? Milliseconds(string key) => timings.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
      && value.TryGetDouble(out var number) && number >= 0 && number < 1e9 ? (long)(number * 1_000_000) : null;
    long? Count(string key) => timings.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
      && value.TryGetInt64(out var number) && number >= 0 ? number : null;
    var offered = Count("draft_n");
    var accepted = Count("draft_n_accepted");
    return usage with
    {
      CachedInputTokens = Count("cache_n") ?? usage.CachedInputTokens,
      PrefillTokens = Count("prompt_n"),
      PromptEvalDurationNanoseconds = Milliseconds("prompt_ms"),
      EvalDurationNanoseconds = Milliseconds("predicted_ms"),
      DraftTokens = accepted <= offered ? offered : null,
      AcceptedDraftTokens = accepted <= offered ? accepted : null
    };
  }

  protected override async ValueTask<LocalInferenceLease> AcquireAsync(CancellationToken cancellationToken)
  {
    var lease = await runtime.AcquireInferenceAsync(target, cancellationToken);
    return new(lease, target.Profile.WireModel, lease.LoadNanoseconds);
  }
}
