using System.Globalization;
using System.Text.RegularExpressions;
using AgenticRouter.Api.Runtime;
using AgenticRouter.Api.Usage;

namespace AgenticRouter.Api.Providers;

internal sealed partial class SeppiaProvider(IHttpClientFactory http, SeppiaRuntime runtime,
  ProviderModelReference reference, int? contextWindowOverrideTokens)
  : ManagedChatCompletionsProvider(http, runtime.Endpoint)
{
  public override string ProviderId => ModelProviderIds.Seppia;
  public override string DisplayName => "Seppia";
  public override string ProtocolVersion => "seppia-chat-completions-v1";
  protected override string InferenceHttpClientName => SeppiaRuntime.InferenceHttpClientName;
  protected override IReadOnlyList<string> SupportedThinkingModes(string? modelId) => ["disabled", "low", "medium", "high"];

  protected override int? ReadRejectedContextWindow(string diagnostic)
  {
    var match = ContextOverflow().Match(diagnostic);
    return int.TryParse(match.Groups["window"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var window)
      && window > 0 ? window : null;
  }

  [GeneratedRegex(@"\Aprompt has [0-9]+ tokens; the model context is (?<window>[0-9]+)\z")]
  private static partial Regex ContextOverflow();

  protected override ValueTask<LocalInferenceLease> AcquireAsync(CancellationToken cancellationToken) =>
    runtime.AcquireAsync(reference, contextWindowOverrideTokens, cancellationToken);

  protected override async ValueTask<ProviderTokenUsage?> CompleteUsageAsync(ProviderTokenUsage? usage, string? requestId,
    CancellationToken cancellationToken)
  {
    if (usage is null || await runtime.ReadTimingAsync(requestId, cancellationToken) is not { } timing)
      return usage;
    return usage with
    {
      PrefillTokens = timing.Prefilled,
      CachedInputTokens = timing.Reused,
      GeneratedOutputTokens = timing.Generated,
      PromptEvalDurationNanoseconds = timing.PrefillNanoseconds,
      EvalDurationNanoseconds = timing.DecodeNanoseconds
    };
  }
}
