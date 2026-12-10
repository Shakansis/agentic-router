using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Runtime;

namespace AgenticRouter.Api.Providers;

public sealed class SeppiaConnection(ISettingsStore settings, SeppiaHttp http, SeppiaRuntime runtime,
  ILogger<SeppiaConnection> logger)
{
  private readonly SemaphoreSlim _refresh = new(1, 1);
  private Catalog? _catalog;

  private sealed record Catalog(Uri Endpoint, int? Fallback, DateTimeOffset Expires, IReadOnlyList<InstalledModel> Models);

  internal sealed record Target(Uri Endpoint, InstalledModel Model, bool Managed)
  {
    public string WireModel => ProviderModelReference.Parse(Model.Name).ModelId;
  }

  internal async Task<IReadOnlyList<InstalledModel>> GetModelsAsync(CancellationToken cancellationToken)
  {
    var configured = await settings.GetAsync(cancellationToken);
    if (configured.SeppiaUrl.Length == 0)
      return await runtime.GetModelAsync(configured.SeppiaManaged, cancellationToken) is { } model ? [model] : [];

    try
    {
      return await GetExternalModelsAsync(new Uri(configured.SeppiaUrl), configured.SeppiaContextTokens, cancellationToken);
    }
    catch (OllamaProviderException failure)
    {
      logger.LogDebug(failure, "Seppia endpoint discovery failed with {Stage}.", failure.Stage);
      return [];
    }
  }

  internal async Task<Target> ResolveAsync(ProviderModelReference reference, CancellationToken cancellationToken)
  {
    var configured = await settings.GetAsync(cancellationToken);
    if (configured.SeppiaUrl.Length == 0)
    {
      if (await runtime.GetModelAsync(configured.SeppiaManaged, cancellationToken) is { } managed
        && managed.Name == reference.Qualified)
        return new(runtime.Endpoint, managed, true);
    }
    else
    {
      var endpoint = new Uri(configured.SeppiaUrl);
      var models = await GetExternalModelsAsync(endpoint, configured.SeppiaContextTokens, cancellationToken);
      if (models.FirstOrDefault(model => model.Name == reference.Qualified) is { } external)
        return new(endpoint, external, false);
    }
    throw SeppiaHttp.Error("model-unavailable", "The configured Seppia connection does not list the selected model.", 404);
  }

  private async Task<IReadOnlyList<InstalledModel>> GetExternalModelsAsync(Uri endpoint, int? fallback,
    CancellationToken cancellationToken)
  {
    await _refresh.WaitAsync(cancellationToken);
    try
    {
      if (_catalog is { } current && current.Endpoint == endpoint && current.Fallback == fallback
        && current.Expires > DateTimeOffset.UtcNow)
        return current.Models;
      var models = await ProbeAsync(endpoint, fallback, cancellationToken);
      _catalog = new(endpoint, fallback, DateTimeOffset.UtcNow.AddSeconds(5), models);
      return models;
    }
    finally { _refresh.Release(); }
  }

  internal async Task<IReadOnlyList<InstalledModel>> ProbeAsync(Uri endpoint, int? fallback,
    CancellationToken cancellationToken)
  {
    var cards = await http.ReadModelsAsync(endpoint, cancellationToken);
    return cards.Select(card =>
    {
      var source = card.ContextTokens is > 0 ? "seppia-max-model-len" : "seppia-configured-context";
      var window = card.ContextTokens is > 0 ? card.ContextTokens : fallback;
      var reference = new ProviderModelReference(ModelProviderIds.Seppia, card.Id);
      var capabilities = Capabilities(window, "seppia-http-catalog", card.InputModalities?.Contains("image") == true)
        with
      { ContextLimit = window is int count ? new(count, ProviderContextLimit.RuntimeWindow, source) : null };
      return new InstalledModel(reference.Qualified, null, null, Provider: ModelProviderIds.Seppia,
        DisplayName: $"{card.Id} (Seppia)", Capabilities: capabilities);
    }).ToArray();
  }

  internal static ProviderModelCapabilities Capabilities(int? window, string source, bool vision) =>
    new(true, true, true, vision, false, window, source, true, Reasoning: true,
      MaximumImageCount: vision ? 16 : 0, MaximumImageBytes: vision ? 20 * 1024 * 1024 : 0,
      SupportedImageMimeTypes: vision ? ["image/png", "image/jpeg", "image/webp"] : [],
      ToolProtocolConfirmed: true, AdapterGenerationParameters: ["temperature", "top_p", "top_k", "min_p", "seed"],
      ThinkingModes: ["disabled", "low", "medium", "high"]);

  internal async Task<IReadOnlyList<LocalRuntimeModelStatus>> GetStatusAsync(CancellationToken cancellationToken)
  {
    var configured = await settings.GetAsync(cancellationToken);
    if (configured.SeppiaUrl.Length == 0)
      return runtime.Status is { } local ? [local] : [];
    var models = await GetModelsAsync(cancellationToken);
    return models.Select(model => new LocalRuntimeModelStatus(model.Name, ModelProviderIds.Seppia, null, "available",
      model.Capabilities?.ContextTokens, false)).ToArray();
  }
}
