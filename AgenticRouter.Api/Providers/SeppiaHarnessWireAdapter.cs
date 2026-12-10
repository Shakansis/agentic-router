using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Runtime;

namespace AgenticRouter.Api.Providers;

internal sealed class SeppiaHarnessWireAdapter(string protocol, JsonObject original, CodexApplyPatchWireAdapter? patch = null)
{
  private readonly OllamaHarnessWireAdapter _compatibility = new(protocol, original, patch);

  public bool Streaming => _compatibility.Streaming;

  public JsonObject Request(OllamaContextResolution runtime, string workerModel, bool disableThinking)
  {
    var normalized = _compatibility.Request(runtime, disableThinking);
    var messages = normalized["messages"]!.AsArray();
    foreach (var message in messages.Select(item => item!.AsObject()))
    {
      if (message.Remove("images", out var attached) && attached is JsonArray images)
      {
        var parts = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message["content"]?.DeepClone() });
        foreach (var image in images)
        {
          var encoded = image!.GetValue<string>();
          var mime = ImageAttachmentValidator.ReadMimeType(Convert.FromBase64String(encoded));
          if (mime is not ("image/png" or "image/jpeg" or "image/webp"))
            throw new JsonException("Seppia requires an inline PNG, JPEG or WebP image.");
          parts.Add(new JsonObject
          {
            ["type"] = "image_url",
            ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{encoded}" }
          });
        }
        message["content"] = parts;
      }
      if (message.Remove("thinking", out var reasoning)) message["reasoning_content"] = reasoning;
      foreach (var call in message["tool_calls"] as JsonArray ?? [])
      {
        var function = call!["function"]!.AsObject();
        function["arguments"] = (function["arguments"] ?? new JsonObject()).ToJsonString();
      }
    }

    var request = new JsonObject
    {
      ["model"] = workerModel,
      ["messages"] = messages.DeepClone(),
      ["max_tokens"] = runtime.OutputTokenLimit,
      ["stream"] = Streaming
    };
    if (normalized["tools"] is JsonArray { Count: > 0 } tools) request["tools"] = tools.DeepClone();
    if (Streaming) request["stream_options"] = new JsonObject { ["include_usage"] = true };

    var options = normalized["options"]!;
    foreach (var name in new[] { "temperature", "top_p", "top_k", "seed", "stop" })
      if (options[name] is { } value) request[name] = value.DeepClone();
    if (original["min_p"] is { } minP) request["min_p"] = minP.DeepClone();
    if (normalized["think"] is JsonValue think)
    {
      if (think.TryGetValue<bool>(out var enabled)) request["enable_thinking"] = enabled;
      else if (think.TryGetValue<string>(out var effort) && effort is "low" or "medium" or "high")
        request["reasoning_effort"] = effort;
    }
    if (original["tool_choice"] is JsonValue choice && choice.TryGetValue<string>(out var selected)
      && selected is "auto" or "none" or "required")
      request["tool_choice"] = selected;
    if (normalized["format"] is JsonValue format && format.TryGetValue<string>(out var formatName) && formatName == "json")
      request["response_format"] = new JsonObject { ["type"] = "json_object" };
    else if (normalized["format"] is JsonObject schema)
      request["response_format"] = new JsonObject
      {
        ["type"] = "json_schema",
        ["json_schema"] = new JsonObject { ["name"] = "harness_response", ["schema"] = schema.DeepClone() }
      };
    return request;
  }

  public Task ForwardAsync(Stream input, Stream output, Action<byte[], double> observe,
    Func<double> elapsedMilliseconds, Action inferenceCompleted, CancellationToken token) =>
    _compatibility.ForwardFramesAsync(ReadFramesAsync(input, observe, elapsedMilliseconds, inferenceCompleted, token), output, token);

  private async IAsyncEnumerable<JsonObject> ReadFramesAsync(Stream input, Action<byte[], double> observe,
    Func<double> elapsedMilliseconds, Action inferenceCompleted, [EnumeratorCancellation] CancellationToken token)
  {
    using var reader = new StreamReader(input, Encoding.UTF8, leaveOpen: true);
    var toolCalls = new SortedDictionary<int, ToolCall>();
    JsonObject? usage = null;
    string? finish = null;

    if (Streaming)
    {
      var completed = false;
      while (await reader.ReadLineAsync(token) is { } line)
      {
        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
        var payload = line[5..].Trim();
        if (payload == "[DONE]")
        {
          completed = true;
          break;
        }
        if (payload.Length > 2_097_152) throw new JsonException("Seppia frame exceeds the transport limit.");
        var frame = JsonNode.Parse(payload)?.AsObject() ?? throw new JsonException("Invalid Seppia frame.");
        if (frame["error"] is not null) throw new JsonException("Seppia inference failed.");
        observe(Encoding.UTF8.GetBytes(payload), elapsedMilliseconds());
        usage = frame["usage"] as JsonObject ?? usage;
        if (frame["choices"] is not JsonArray { Count: > 0 } choices) continue;
        var choice = choices[0]!;
        finish = choice["finish_reason"]?.GetValue<string>() ?? finish;
        var delta = choice["delta"];
        AddToolCalls(delta?["tool_calls"] as JsonArray, toolCalls);
        yield return new JsonObject { ["message"] = Message(delta) };
      }
      if (!completed || finish is null) throw new JsonException("Seppia closed the stream before its completion marker.");
      var finalFrame = Completed(finish, usage, toolCalls, null);
      // Qwen Code can close the turn while the Host sends the final frames.
      inferenceCompleted();
      yield return finalFrame;
      yield break;
    }

    var body = (await JsonNode.ParseAsync(input, cancellationToken: token))?.AsObject()
      ?? throw new JsonException("Invalid Seppia response.");
    if (body["error"] is not null) throw new JsonException("Seppia inference failed.");
    var response = body["choices"]?[0] ?? throw new JsonException("Seppia returned no choice.");
    var reply = response["message"];
    finish = response["finish_reason"]?.GetValue<string>() ?? throw new JsonException("Seppia returned no finish reason.");
    AddToolCalls(reply?["tool_calls"] as JsonArray, toolCalls);
    observe(Encoding.UTF8.GetBytes(body.ToJsonString()), elapsedMilliseconds());
    var finalResponse = Completed(finish, body["usage"] as JsonObject, toolCalls, reply);
    inferenceCompleted();
    yield return finalResponse;
  }

  private static JsonObject Message(JsonNode? message) => new()
  {
    ["content"] = message?["content"]?.DeepClone(),
    ["thinking"] = (message?["reasoning_content"] ?? message?["reasoning"])?.DeepClone()
  };

  private static JsonObject Completed(string finish, JsonObject? usage, SortedDictionary<int, ToolCall> calls, JsonNode? message)
  {
    if ((calls.Count > 0) != (finish == "tool_calls"))
      throw new JsonException("Seppia did not confirm a complete tool call set.");
    var completed = Message(message);
    var toolCalls = new JsonArray();
    foreach (var call in calls.Values)
    {
      if (call.Id.Length == 0 || call.Name.Length == 0)
        throw new JsonException("Seppia returned an incomplete tool call.");
      toolCalls.Add(new JsonObject
      {
        ["id"] = call.Id.ToString(),
        ["function"] = new JsonObject
        {
          ["name"] = call.Name.ToString(),
          ["arguments"] = JsonNode.Parse(call.Arguments.ToString()) as JsonObject
            ?? throw new JsonException("Seppia tool call arguments must be a JSON object.")
        }
      });
    }
    completed["tool_calls"] = toolCalls;
    return new JsonObject
    {
      ["message"] = completed,
      ["done"] = true,
      ["done_reason"] = finish,
      ["prompt_eval_count"] = usage?["prompt_tokens"]?.DeepClone(),
      ["eval_count"] = usage?["completion_tokens"]?.DeepClone()
    };
  }

  private static void AddToolCalls(JsonArray? updates, SortedDictionary<int, ToolCall> calls)
  {
    foreach (var update in updates ?? [])
    {
      var index = update?["index"]?.GetValue<int>() ?? calls.Count;
      if (!calls.TryGetValue(index, out var call)) calls.Add(index, call = new());
      call.Id.Append(update?["id"]?.GetValue<string>());
      call.Name.Append(update?["function"]?["name"]?.GetValue<string>());
      call.Arguments.Append(update?["function"]?["arguments"]?.GetValue<string>());
    }
  }

  private sealed class ToolCall
  {
    public StringBuilder Id { get; } = new();
    public StringBuilder Name { get; } = new();
    public StringBuilder Arguments { get; } = new();
  }
}
