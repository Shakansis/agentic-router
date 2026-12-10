using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

// Valid wire messages keep deterministic provider scenarios intact through Host translation.
internal static class InferenceFixture
{
  public const string SeppiaContextPrompt = "Seppia harness context fixture";

  public static async Task VerifySeppiaContextAsync(string endpoint, string model, string prompt, string protocol,
    CancellationToken cancellationToken = default)
  {
    using var client = new HttpClient();
    using var response = await client.PostAsJsonAsync(endpoint.TrimEnd('/') + "/" + protocol,
      Request(model, prompt, 0, protocol), cancellationToken);
    response.EnsureSuccessStatusCode();
    var wire = await response.Content.ReadAsStringAsync(cancellationToken);
    var completion = protocol switch
    {
      "responses" => "response.completed",
      "messages" => "message_stop",
      _ => "data: [DONE]"
    };
    if (!wire.Contains("Answer streamed", StringComparison.Ordinal) ||
        !wire.Contains(completion, StringComparison.Ordinal))
      throw new InvalidOperationException("The Seppia inference response was not delivered in the harness protocol.");
  }

  public static JsonObject Request(string model, string fixture, int call, string protocol, string? prompt = null)
  {
    var request = new JsonObject
    {
      ["model"] = model,
      ["fixture"] = fixture,
      ["call"] = call,
      ["stream"] = !(fixture.Contains("nonstream first", StringComparison.Ordinal) && call == 0)
    };
    var content = "AR_INFERENCE_FIXTURE\n" + JsonSerializer.Serialize(new { fixture, call, prompt });
    if (protocol.Contains("generate", StringComparison.Ordinal)) request["prompt"] = prompt ?? content;
    else if (protocol.Contains("responses", StringComparison.Ordinal)) request["input"] = content;
    else request["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content });
    return request;
  }
}
