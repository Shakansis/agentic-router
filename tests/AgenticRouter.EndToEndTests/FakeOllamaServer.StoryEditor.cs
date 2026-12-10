using System.Net;
using System.Text.Json;

namespace AgenticRouter.EndToEndTests;

internal sealed partial class FakeOllamaServer
{
  private static async Task RespondToToolWindowAsync(HttpListenerResponse response, string model,
    IReadOnlyList<RecordedMessage> messages, IReadOnlyList<string> tools, CancellationToken token)
  {
    var prompt = messages.Last(message => message.Role == "user").Content;
    var priorCall = messages.Any(message => message.ToolCalls.Any(call => call.Name == "set_response_target")
      || message.Role == "user" && message.Content.Contains("TOOL_WINDOW_TARGET_SELECTED", StringComparison.Ordinal));
    var structured = messages.Any(message => message.Role == "system" && message.Content.StartsWith("EXPERT_EXECUTION_GUIDANCE_V1", StringComparison.Ordinal))
      && !messages.Any(message => message.Role == "system" && message.Content.Contains("Answer with a concise summary of what was actually completed", StringComparison.Ordinal));
    if (structured)
    {
      var sourceMessage = messages.First(message => message.Role == "system" && message.Content.Contains("AR_TOOL_WINDOW_V1", StringComparison.Ordinal)).Content;
      using var source = JsonDocument.Parse(sourceMessage.Split('\n').First(line => line.StartsWith("{\"toolId\":", StringComparison.Ordinal)));
      var guidance = JsonSerializer.Serialize(new
      {
        objective = priorCall ? "Tool window fixture response." : "I will review the passage in the active tool.",
        actionRequired = !priorCall,
        actions = priorCall ? Array.Empty<object>() : new object[] { new
        {
          title = "Propose a replacement in the editor", tool = "set_response_target",
          arguments = new { target = "story-editor", reason = "Revise the active draft.",
            replacement = source.RootElement.GetProperty("selection").GetString() + " — composer revision" }
        } },
        completionCriteria = new[] { "A reviewable proposal exists; the draft has not been applied." }
      });
      await WriteJsonAsync(response, HttpStatusCode.OK, new { model, message = new { role = "assistant", content = guidance }, done = true }, token);
      return;
    }
    if (!priorCall && !prompt.Contains("analysis tool window fixture", StringComparison.Ordinal)
      && tools.Contains("set_response_target"))
    {
      var chat = prompt.Contains("chat tool window fixture", StringComparison.Ordinal);
      var sourceMessage = messages.First(message => message.Role == "system" && message.Content.Contains("AR_TOOL_WINDOW_V1", StringComparison.Ordinal)).Content;
      using var source = JsonDocument.Parse(sourceMessage.Split('\n').First(line => line.StartsWith("{\"toolId\":", StringComparison.Ordinal)));
      object arguments = chat
        ? new { target = "chat", reason = "The user explicitly requested an answer in Chat." }
        : new { target = "story-editor", reason = "Revise the passage in the active editor.", replacement = source.RootElement.GetProperty("selection").GetString() + " — composer revision" };
      await WriteStreamingToolResponseAsync(response, model, "I will review the passage in the active tool.", null,
        new[] { new { id = "tool-window-call", function = new { name = "set_response_target", arguments } } }, 0, token);
      return;
    }
    await WriteStreamingToolResponseAsync(response, model, "Tool window fixture response.", null, null, 0, token);
  }

  private static async Task RespondToStoryEditorAsync(HttpListenerResponse response, string model,
    IReadOnlyList<RecordedMessage> messages, CancellationToken token)
  {
    var prompt = messages.Last(message => message.Role == "user").Content;
    if (prompt.Contains("editor provider failure fixture", StringComparison.Ordinal))
    {
      await WriteJsonAsync(response, HttpStatusCode.ServiceUnavailable,
        new { error = "Story editor provider unavailable fixture" }, token);
      return;
    }
    using var source = JsonDocument.Parse(prompt[(prompt.LastIndexOf('\n') + 1)..]);
    if (source.RootElement.TryGetProperty("targets", out var targets))
    {
      var spelling = prompt.Contains("CONTEXTUAL_REVIEW_spelling", StringComparison.Ordinal);
      var selected = targets.EnumerateArray().Select(i => i.GetInt32()).ToHashSet();
      var findings = new List<object>();
      var passages = source.RootElement.GetProperty("passages").EnumerateArray().ToArray();
      foreach (var block in passages)
      {
        var index = block.GetProperty("block").GetInt32();
        var text = block.GetProperty("text").GetString()!;
        if (!selected.Contains(index)) continue;
        if (spelling && text.Contains("cagé", StringComparison.Ordinal))
          findings.Add(new { block = index, quote = "cagé", kind = "spelling", reason = "Provável troca de letra.", replacement = "café" });
        if (!spelling && text == "O farol rangeu.")
        {
          foreach (var related in passages.Where(p => p.GetProperty("text").GetString() == "A luz do farol."))
            findings.Add(new
            {
              block = index,
              quote = "farol",
              kind = "word",
              reason = "Eco da descrição.",
              relatedBlock = related.GetProperty("block").GetInt32(),
              relatedQuote = "A luz do farol."
            });
        }
        if (!spelling && text.Contains("Ela abriu. Ela saiu.", StringComparison.Ordinal))
        {
          var finding = new { block = index, quote = "Ela abriu. Ela saiu.", kind = "structure", reason = "Aberturas paralelas.", replacement = "Ela abriu e saiu." };
          findings.Add(finding);
          findings.Add(finding);
          findings.Add(new { block = index, quote = "trecho inexistente", kind = "word", reason = "unsupported" });
        }
      }
      response.StatusCode = 200;
      response.ContentType = "application/x-ndjson";
      await WriteChunkAsync(response, model, JsonSerializer.Serialize(new { findings }), false, token);
      await WriteChunkAsync(response, model, "", true, token);
      response.Close();
      return;
    }
    var original = source.RootElement.GetProperty("selection").GetString()!;
    var output = prompt.Contains("Suggest 2–6 synonyms", StringComparison.Ordinal)
      ? prompt.Contains("editor malformed synonyms fixture", StringComparison.Ordinal)
        ? "These suggestions are not valid JSON."
        : JsonSerializer.Serialize(new
        {
          alternatives = new[]
        {
          new { text = "ancestral", explanation = "Suggests a distant origin." },
          new { text = "vetusto", explanation = "A more solemn narrative register." }
        }
        })
      : prompt.Contains("Rewrite ONLY the selection", StringComparison.Ordinal)
        ? "O velho mago cruzou a porta."
      : prompt.Contains("Check grammatical agreement ONLY", StringComparison.Ordinal)
        ? original.Replace("As menina estava cansado.", "As meninas estavam cansadas.", StringComparison.Ordinal)
        : original + " — revisado";
    response.StatusCode = 200;
    response.ContentType = "application/x-ndjson";
    response.SendChunked = true;
    await WriteChunkAsync(response, model, output, false, token, "Private editor reasoning.");
    await WriteChunkAsync(response, model, "", true, token);
    response.Close();
  }
}
