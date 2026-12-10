using System.Globalization;
using System.Text.RegularExpressions;
using AgenticRouter.Api.Runtime;
using AgenticRouter.Api.Usage;

namespace AgenticRouter.Api.Providers;

internal sealed partial class SeppiaProvider(IHttpClientFactory http, SeppiaRuntime runtime,
  SeppiaConnection.Target target, int? contextWindowOverrideTokens)
  : ManagedChatCompletionsProvider(http, target.Endpoint)
{
  public override string ProviderId => ModelProviderIds.Seppia;
  public override string DisplayName => "Seppia";
  public override string ProtocolVersion => "seppia-chat-completions-v1";
  protected override string InferenceHttpClientName => SeppiaHttp.InferenceClientName;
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
    AcquireAsync(runtime, target, contextWindowOverrideTokens, cancellationToken);

  internal static ValueTask<LocalInferenceLease> AcquireAsync(SeppiaRuntime runtime, SeppiaConnection.Target target,
    int? contextWindowOverrideTokens, CancellationToken cancellationToken)
  {
    if (target.Managed)
      return runtime.AcquireAsync(ProviderModelReference.Parse(target.Model.Name), contextWindowOverrideTokens, cancellationToken);
    if (contextWindowOverrideTokens is int requested && requested != target.Model.Capabilities!.ContextTokens)
      throw SeppiaHttp.Error("context-override-unavailable", "The Seppia server controls its context window.", 400);
    return ValueTask.FromResult(new LocalInferenceLease(null, target.WireModel, null));
  }

  protected override async ValueTask<ProviderTokenUsage?> CompleteUsageAsync(ProviderTokenUsage? usage, string? requestId,
    CancellationToken cancellationToken)
  {
    if (!target.Managed || usage is null || await runtime.ReadTimingAsync(requestId, cancellationToken) is not { } timing)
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
