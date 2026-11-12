using System.Net;
using System.Text.Json;

namespace AgenticRouter.EndToEndTests;

internal sealed partial class FakeOllamaServer
{
  private static async Task RespondToAgentBrowserAsync(HttpListenerResponse response, string model,
    IReadOnlyList<RecordedMessage> messages, IReadOnlyList<string> tools, CancellationToken token)
  {
    var prompt = messages.Last(message => IsExecuteObjective(message)).Content;
    var protocolFixture = prompt.Contains("glimmer protocol", StringComparison.Ordinal);
    var corrected = messages.Any(message => message.Role == "user" && message.Content.StartsWith("TOOL_PROTOCOL_CORRECTION\n", StringComparison.Ordinal));
    if (tools.Count > 0 && (prompt.Contains("provider failure", StringComparison.Ordinal)
      || protocolFixture && (!corrected || prompt.Contains("persistent", StringComparison.Ordinal))))
    {
      var recipientError = prompt.Contains("recipient error", StringComparison.Ordinal)
        && (corrected || !prompt.Contains("persistent", StringComparison.Ordinal));
      var detail = !protocolFixture ? "fixture backend unavailable" : recipientError
        ? "Glimmer recipient \"browser_action\" does not match ATEM invoke \"browser_action.action\"" : corrected
        ? "parse Glimmer call to browser_action: missing ATEM function_calls wrapper"
        : "parse Glimmer call to browser_action: malformed ATEM parameter";
      var error = JsonSerializer.SerializeToUtf8Bytes(new
      {
        error = detail
      }, CompactJsonOptions);
      response.StatusCode = corrected || recipientError ? (int)HttpStatusCode.InternalServerError : (int)HttpStatusCode.OK;
      response.ContentType = "application/x-ndjson";
      response.ContentLength64 = error.Length;
      await response.OutputStream.WriteAsync(error, token);
      response.Close();
      return;
    }
    if (protocolFixture && tools.Count == 0)
    {
      await WriteStreamingToolResponseAsync(response, model, "Browser fixture text fallback; browser interaction was not executed.", null, null, 0, token);
      return;
    }
    var source = messages.First(message => message.Role == "system" && message.Content.Contains("AR_TOOL_WINDOW_V1", StringComparison.Ordinal)).Content;
    using var document = JsonDocument.Parse(source.Split('\n').First(line => line.StartsWith("{\"Id\":", StringComparison.Ordinal)));
    var view = document.RootElement;
    var reference = view.GetProperty("Elements").EnumerateArray().First(item => item.GetProperty("Name").GetString() == "Increment").GetProperty("Ref").GetString();
    var prior = messages.Any(message => message.ToolCalls.Any(call => call.Name == "browser_action")
      || message.Role == "user" && (message.Content.Contains("BROWSER_OBSERVED", StringComparison.Ordinal)
        || message.Content.Contains("browser-approval-rejected", StringComparison.Ordinal)
        || message.Content.Contains("browser-snapshot-stale", StringComparison.Ordinal)
        || message.Content.Contains("browser-reference-stale", StringComparison.Ordinal)));
    var structured = messages.Any(message => message.Role == "system" && message.Content.StartsWith("EXPERT_EXECUTION_GUIDANCE_V1", StringComparison.Ordinal));
    object arguments = messages.Any(message => message.Role == "user" && message.Content.Contains("routine scroll", StringComparison.Ordinal))
      ? new { action = "scroll", revision = view.GetProperty("Revision").GetInt32(), deltaY = 400 }
      : new { action = "click", revision = view.GetProperty("Revision").GetInt32(), @ref = reference };
    if (structured)
    {
      var guidance = JsonSerializer.Serialize(new
      {
        objective = prior ? "Agent browser fixture finished from Host evidence." : "Interact with the observed page.",
        actionRequired = !prior,
        actions = prior ? Array.Empty<object>() : new object[] { new { title = "Click observed Increment", tool = "browser_action", arguments } },
        completionCriteria = new[] { "The browser observation records the interaction outcome." }
      });
      await WriteJsonAsync(response, HttpStatusCode.OK, new { model, message = new { role = "assistant", content = guidance }, done = true }, token);
      return;
    }
    if (!prior && !tools.Contains("browser_action") && tools.Contains("request_toolset"))
    {
      await WriteStreamingToolResponseAsync(response, model, "Request the browser capability.", null,
        new[] { new { id = "browser-schema", function = new { name = "request_toolset", arguments = new { tools = new[] { "browser_action" }, reason = "Interact with the attached browser." } } } }, 0, token);
      return;
    }
    var browserTarget = messages.Any(message => message.Role == "user" && message.Content.Contains("browser target", StringComparison.Ordinal));
    if ((browserTarget || messages.Any(message => message.Role == "user" && message.Content.Contains("chat target", StringComparison.Ordinal)))
      && !messages.Any(message => message.ToolCalls.Any(call => call.Name == "set_response_target")))
    {
      await WriteStreamingToolResponseAsync(response, model, "Select the requested output.", null,
        new[] { new { id = "browser-target", function = new { name = "set_response_target", arguments = new { target = browserTarget ? "agent-browser" : "chat", reason = "Choose the requested output." } } } }, 0, token);
      return;
    }
    if (!prior && tools.Contains("browser_action"))
    {
      await WriteStreamingToolResponseAsync(response, model, "I will click the observed Increment button.", null,
        new[] { new { id = "browser-click", function = new { name = "browser_action", arguments } } }, 0, token);
      return;
    }
    await WriteStreamingToolResponseAsync(response, model, "Agent browser fixture finished from Host evidence.", null, null, 0, token);
  }
}
