using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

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
    if (prompt.Contains("long browser sequence", StringComparison.Ordinal))
    {
      if (!structured && !tools.Contains("browser_action") && tools.Contains("request_toolset"))
      {
        await WriteStreamingToolResponseAsync(response, model, "Request the attached browser tool.", null,
          new[] { new { id = "long-browser-schema", function = new { name = "request_toolset", arguments = new { tools = new[] { "browser_action" }, reason = "Inspect successive page states." } } } }, 0, token);
        return;
      }
      var latest = LastBrowserPayload(messages);
      var observed = (latest?["view"] ?? latest?["observation"]) as JsonObject;
      var url = observed?["url"]?.GetValue<string>() ?? view.GetProperty("Url").GetString()!;
      var uri = new Uri(url);
      var step = uri.Query.StartsWith("?step=", StringComparison.Ordinal) && int.TryParse(uri.Query[6..], out var parsed) ? parsed : 0;
      var done = latest?["verification"]?["state"]?.GetValue<string>() == "passed";
      object next = step < 25
        ? new { action = "navigate", revision = observed?["revision"]?.GetValue<int>() ?? view.GetProperty("Revision").GetInt32(), url = uri.GetLeftPart(UriPartial.Path) + "?step=" + (step + 1) }
        : new { action = "verify", expectText = "Counter: 0", expectUrl = url };
      var answer = done ? "Long browser sequence completed and verified from Host evidence." : "Inspect the next page state.";
      if (structured)
      {
        var guidance = JsonSerializer.Serialize(new
        {
          objective = answer,
          actionRequired = !done,
          actions = done ? Array.Empty<object>() : new object[] { new { title = "Inspect successive browser states", tool = "browser_action", arguments = next } },
          completionCriteria = new[] { "The final page is independently verified." }
        });
        await WriteJsonAsync(response, HttpStatusCode.OK, new { model, message = new { role = "assistant", content = guidance }, done = true }, token);
      }
      else await WriteStreamingToolResponseAsync(response, model, answer, null,
        done ? null : new[] { new { id = $"long-browser-{messages.Count}", function = new { name = "browser_action", arguments = next } } }, 0, token);
      return;
    }
    object arguments = messages.Any(message => message.Role == "user" && message.Content.Contains("routine scroll", StringComparison.Ordinal))
      ? new { action = "scroll", revision = view.GetProperty("Revision").GetInt32(), deltaY = 400 }
      : new { action = "click", revision = view.GetProperty("Revision").GetInt32(), @ref = reference };
    if (prompt.Contains("browser verification fixture", StringComparison.Ordinal))
    {
      if (!structured && !tools.Contains("browser_action") && tools.Contains("request_toolset"))
      {
        await WriteStreamingToolResponseAsync(response, model, "Request the attached browser tool.", null,
          new[] { new { id = "verification-schema", function = new { name = "request_toolset", arguments = new { tools = new[] { "browser_action" }, reason = "Check the page result." } } } }, 0, token);
        return;
      }
      var latest = LastBrowserPayload(messages);
      var observed = (latest?["view"] ?? latest?["observation"]) as JsonObject;
      var revision = observed?["revision"]?.GetValue<int>() ?? view.GetProperty("Revision").GetInt32();
      var dom = observed?["dom"]?.GetValue<string>() ?? view.GetProperty("Dom").GetString()!;
      var failed = messages.Any(message => message.Content.Contains("browser-verification-failed", StringComparison.Ordinal));
      var done = latest?["verification"]?["state"]?.GetValue<string>() == "passed"
        || failed && prompt.Contains("terminal failure", StringComparison.Ordinal);
      if (prompt.Contains("failed assertion", StringComparison.Ordinal) && !failed)
        arguments = new { action = "verify", revision, expectText = "Counter: 1" };
      else if (dom.Contains("Counter: 1", StringComparison.Ordinal))
        arguments = new { action = "verify", revision, expectText = "Counter: 1", expectUrl = observed!["url"]!.GetValue<string>() };
      else
      {
        var elements = observed?["elements"]?.AsArray() ?? JsonNode.Parse(view.GetProperty("Elements").GetRawText())!.AsArray();
        var increment = elements.First(item => (item?["name"] ?? item?["Name"])?.GetValue<string>() == "Increment");
        arguments = new { action = "click", revision, @ref = (increment!["ref"] ?? increment["Ref"])!.GetValue<string>() };
      }
      if (structured)
      {
        await WriteJsonAsync(response, HttpStatusCode.OK, new
        {
          model,
          message = new
          {
            role = "assistant",
            content = JsonSerializer.Serialize(new
            {
              objective = done ? "Browser verification fixture finished from Host facts." : "Check the browser result.",
              actionRequired = !done,
              actions = done ? Array.Empty<object>() : new object[] { new { title = "Inspect the page result", tool = "browser_action", arguments } },
              completionCriteria = new[] { "Expected page state is independently checked." }
            })
          },
          done = true
        }, token);
      }
      else await WriteStreamingToolResponseAsync(response, model, done ? "Browser verification fixture finished from Host facts." : "Check the page result.", null,
        done ? null : new[] { new { id = $"verification-{messages.Count}", function = new { name = "browser_action", arguments } } }, 0, token);
      return;
    }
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
    if (prompt.Contains("modal recovery", StringComparison.Ordinal))
    {
      JsonObject? observed = null;
      foreach (var message in messages.Reverse().Where(message => message.Role == "tool"))
      {
        try
        {
          var raw = message.Content;
          var outputIndex = raw.IndexOf("\nOutput:\n", StringComparison.Ordinal);
          if (outputIndex >= 0) raw = raw[(outputIndex + "\nOutput:\n".Length)..];
          var result = JsonNode.Parse(raw);
          if (result?["output"]?.GetValue<string>() is { } output) result = JsonNode.Parse(output);
          if (result?["facts"] is JsonArray facts)
            result = JsonNode.Parse(facts.First(item => item?["name"]?.GetValue<string>() == "message")!["value"]!.GetValue<string>());
          observed = (result?["observation"] ?? result?["view"]) as JsonObject;
          if (observed is not null) break;
        }
        catch (JsonException) { }
      }
      var dom = observed?["dom"]?.GetValue<string>() ?? view.GetProperty("Dom").GetString()!;
      if (dom.Contains("Counter: 1", StringComparison.Ordinal))
      {
        await WriteStreamingToolResponseAsync(response, model, "Agent browser fixture finished from Host evidence.", null, null, 0, token);
        return;
      }
      var observedElements = observed?["elements"]?.AsArray() ?? JsonNode.Parse(view.GetProperty("Elements").GetRawText())!.AsArray();
      var close = observedElements.FirstOrDefault(item => (item?["name"] ?? item?["Name"])?.GetValue<string>() == "Close reader");
      var element = close ?? observedElements.First(item => (item?["name"] ?? item?["Name"])?.GetValue<string>() == "Increment");
      await WriteStreamingToolResponseAsync(response, model, close is null ? "Click the available button." : "Close the active reader before using the background.", null,
        new[] { new { id = $"modal-{messages.Count}", function = new { name = "browser_action", arguments = new
        { action = "click", revision = observed?["revision"]?.GetValue<int>() ?? view.GetProperty("Revision").GetInt32(), @ref = (element!["ref"] ?? element["Ref"])!.GetValue<string>() } } } }, 0, token);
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

  private static JsonObject? LastBrowserPayload(IReadOnlyList<RecordedMessage> messages)
  {
    foreach (var message in messages.Reverse().Where(message => message.Role == "tool" || message.Role == "user" && message.Content.StartsWith("LOCAL_ACTION_RESULT\n", StringComparison.Ordinal)))
    {
      try
      {
        var raw = message.Content;
        var outputIndex = raw.IndexOf("\nOutput:\n", StringComparison.Ordinal);
        if (outputIndex >= 0) raw = raw[(outputIndex + "\nOutput:\n".Length)..];
        var brace = raw.IndexOf('{');
        if (brace < 0) continue;
        var result = JsonNode.Parse(raw[brace..]);
        if (result?["output"]?.GetValue<string>() is { } output) result = JsonNode.Parse(output);
        if (result?["facts"] is JsonArray facts)
          result = JsonNode.Parse(facts.First(item => item?["name"]?.GetValue<string>() == "message")!["value"]!.GetValue<string>());
        if (result?["view"] is not null || result?["observation"] is not null) return result.AsObject();
      }
      catch (JsonException) { }
    }
    return null;
  }
}
