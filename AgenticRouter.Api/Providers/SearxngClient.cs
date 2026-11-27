using System.Text.Json;
using AgenticRouter.Api.Configuration;

namespace AgenticRouter.Api.Providers;

public sealed class SearxngClient(IHttpClientFactory clients, ManagedSearxng managed)
{
  public const string ProviderId = "searxng";

  public Task<string> ResolveAsync(string instance, CancellationToken cancellationToken) =>
    instance == ManagedSearxng.Instance ? managed.EndpointAsync(cancellationToken) : Task.FromResult(instance);

  private static Uri Endpoint(string baseUrl, string path)
  {
    if (!WebSearchSettings.IsLocalInstance(baseUrl))
      throw new CapabilityException("searxng-invalid-instance", "web-search",
        "Enter a loopback SearXNG HTTP(S) URL.", "Invalid local instance address.", ProviderId, null, 400);
    return new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), path);
  }

  public async Task<string[]> ListEnginesAsync(string baseUrl, CancellationToken cancellationToken)
  {
    baseUrl = await ResolveAsync(baseUrl, cancellationToken);
    using var client = clients.CreateClient(ProviderId);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(10));
    using var response = await client.GetAsync(Endpoint(baseUrl, "config"),
      HttpCompletionOption.ResponseHeadersRead, timeout.Token);
    response.EnsureSuccessStatusCode();
    var configuration = await HostWebSearchService.ReadBoundedResponseAsync<JsonElement>(response, timeout.Token);
    if (configuration.ValueKind != JsonValueKind.Object || !configuration.TryGetProperty("engines", out var engines)
      || engines.ValueKind != JsonValueKind.Array)
      throw new JsonException("Missing SearXNG engine catalog.");
    return engines.EnumerateArray().Where(engine => engine.ValueKind == JsonValueKind.Object
      && engine.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
      .Select(engine => engine.GetProperty("name").GetString()!).Where(WebSearchSettings.IsEngineName)
      .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
  }

  public static HttpRequestMessage CreateSearchRequest(WebSearchSettings settings, string query)
  {
    // SearXNG bang syntax takes precedence over the form's engines parameter.
    if (query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(word => word.StartsWith('!')))
      throw new CapabilityException("web-search-query-invalid", "web-search",
        "Use plain search terms without SearXNG engine overrides.", "The query contains a bang directive.", ProviderId, null, 400);
    return new HttpRequestMessage(HttpMethod.Post, Endpoint(settings.SearxngBaseUrl, "search"))
    {
      Content = new FormUrlEncodedContent(new Dictionary<string, string>
      {
        ["q"] = query,
        ["format"] = "json",
        ["engines"] = string.Join(",", settings.SearxngEngines)
      })
    };
  }
}
