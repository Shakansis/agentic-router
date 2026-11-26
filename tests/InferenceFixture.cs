using System.Text.Json;
using System.Text.Json.Nodes;

// Valid wire messages keep deterministic provider scenarios intact through Host translation.
internal static class InferenceFixture
{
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
