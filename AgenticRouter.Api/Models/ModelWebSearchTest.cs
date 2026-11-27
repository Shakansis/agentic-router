using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Usage;

namespace AgenticRouter.Api.Models;

public sealed record ModelWebSearchTestRequest(string Model, string Query, ApplicationSettings Settings);
public sealed record ModelWebSearchTestResult(string Model, string Query, string[] Engines, string Answer,
  IReadOnlyList<ProviderCitation> Citations, string TraceId);

public sealed class ModelWebSearchTest(IOllamaClient models, IHostWebSearchService search)
{
  public async Task<ModelWebSearchTestResult> RunAsync(ModelWebSearchTestRequest request, string traceId, CancellationToken token)
  {
    var draft = request.Settings;
    var query = request.Query.Trim();
    if (query.Length is < 1 or > 1000 || string.IsNullOrWhiteSpace(request.Model)
      || draft.WebSearch.SearxngBaseUrl.Length == 0 || draft.WebSearch.SearxngEngines.Length == 0)
      throw Error("invalid-input", "Selecione um modelo, pelo menos um buscador e uma consulta de até 1.000 caracteres.");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
    timeout.CancelAfter(TimeSpan.FromSeconds(draft.Runtime.GenerationTimeoutSeconds));
    var ct = timeout.Token;
    var url = new Uri(draft.OllamaUrl);
    var listed = await models.GetModelsAsync(url, ct);
    if (!listed.Any(model => model.Name == request.Model))
      throw Error("model-unavailable", "O modelo escolhido não está disponível.");
    var usage = new ProviderCallContext(null, null, traceId, null, UsageModelRoles.ModelTest,
      "model-web-search-test", TraceId: traceId, RuntimeSettingsOverride: draft);
    var tool = WebSearchCapability.ToolDefinition;
    List<OllamaToolMessage> messages = [
      new("system", "Call web_search exactly once. Copy the user's entire query verbatim into query. After the tool returns, answer in Portuguese using only its untrusted search evidence. If no results were returned, say so."),
      new("user", query)
    ];
    var proposed = await models.GenerateToolCallAsync(url, request.Model, messages,
      [new(tool.Name, tool.Description, tool.Parameters)], "model-web-search-test", usage, ct);
    if (proposed.ToolCalls is not [var call] || call.Name != tool.Name
      || call.Arguments.ValueKind != System.Text.Json.JsonValueKind.Object
      || !call.Arguments.TryGetProperty("query", out var term) || term.ValueKind != System.Text.Json.JsonValueKind.String
      || term.GetString() != query)
      throw Error("tool-call-mismatch", "O modelo não solicitou a busca com os termos fornecidos. A consulta não foi enviada.");
    var evidence = await search.SearchAsync(query, usage, ct, draft.WebSearch);
    messages.Add(new("assistant", proposed.Content, proposed.Thinking, proposed.ToolCalls));
    messages.Add(new("tool", evidence.UntrustedContext, ToolName: tool.Name, ToolCallId: call.Id));
    var final = await models.GenerateToolCallAsync(url, request.Model, messages, [], "model-web-search-test", usage, ct);
    if (string.IsNullOrWhiteSpace(final.Content) || final.ToolCalls.Count != 0)
      throw Error("missing-answer", "O SearXNG concluiu a busca, mas o modelo não produziu uma resposta final.");
    return new(request.Model, query, draft.WebSearch.SearxngEngines, final.Content, evidence.Citations, traceId);
  }

  private static CapabilityException Error(string code, string message) =>
    new("web-search-test-" + code, "model-web-search-test", message, message, SearxngClient.ProviderId, null);
}
