using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgenticRouter.Api.Providers.Ollama;

namespace AgenticRouter.Api.Providers;

public sealed class SeppiaHttp(IHttpClientFactory http)
{
  internal const string CatalogClientName = "seppia-catalog";
  internal const string StartupClientName = "seppia-startup";
  internal const string InferenceClientName = "seppia-inference";

  internal sealed record ModelCard(string Id,
    [property: JsonPropertyName("max_model_len")] int? ContextTokens,
    [property: JsonPropertyName("input_modalities")] string[]? InputModalities);

  private sealed record Catalog(ModelCard[]? Data);

  internal async Task<IReadOnlyList<ModelCard>> ReadModelsAsync(Uri endpoint, CancellationToken cancellationToken,
    string clientName = CatalogClientName)
  {
    using var client = http.CreateClient(clientName);
    try
    {
      using var response = await client.GetAsync(new Uri(endpoint, "v1/models"), cancellationToken);
      if (!response.IsSuccessStatusCode)
        throw Error("catalog-rejected", $"Seppia rejected model discovery (HTTP {(int)response.StatusCode}).",
          (int)response.StatusCode);
      var catalog = await response.Content.ReadFromJsonAsync<Catalog>(cancellationToken);
      if (catalog?.Data is not { } models || models.Any(model => model is null || string.IsNullOrWhiteSpace(model.Id)))
        throw Error("catalog-invalid", "Seppia returned an invalid model catalog.", 502);
      return models.DistinctBy(model => model.Id, StringComparer.Ordinal).ToArray();
    }
    catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
    {
      throw Error("catalog-timeout", "Seppia did not answer model discovery in time.", 504, failure);
    }
    catch (JsonException failure)
    {
      throw Error("catalog-invalid", "Seppia returned an invalid model catalog.", 502, failure);
    }
    catch (Exception failure) when (failure is HttpRequestException or IOException)
    {
      throw Error("catalog-unavailable", "The configured Seppia server could not be reached.", 502, failure);
    }
  }

  internal static OllamaProviderException Error(string stage, string message, int status, Exception? cause = null) =>
    new($"seppia-{stage}", message, message, status, true, cause);
}
