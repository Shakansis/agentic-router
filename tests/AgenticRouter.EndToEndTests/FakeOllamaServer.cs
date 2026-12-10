using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgenticRouter.Api.Benchmarking;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Supervision;

namespace AgenticRouter.EndToEndTests;

internal sealed partial class FakeOllamaServer : IAsyncDisposable
{
  private static readonly JsonSerializerOptions CompactJsonOptions = new(
    JsonSerializerDefaults.Web
  );
  private static readonly ToolNameResolver ToolNames = new();

  private static readonly ModelDefinition[] Models =
  [
    new(
      "router:latest",
      1_000_000_000L
    ),
    new(
      "functiongemma:270m",
      270_000_000L
    ),
    new(
      "qwen3-coder:30b",
      18_000_000_000L
    ),
    new(
      "gpt-oss:20b",
      14_000_000_000L
    ),
    new(
      "alpha:latest",
      4_200_000_000L
    ),
    new(
      "qwen3.8:27b-gpu0",
      17_741_872_167L
    ),
    new(
      "docs:latest",
      5_100_000_000L
    ),
    new(
      "beta:code",
      7_300_000_000L
    ),
    new(
      "unused:latest",
      2_300_000_000L
    ),
    new(
      "command-r:latest",
      6_800_000_000L
    ),
    new(
      "structured-failure:latest",
      2_100_000_000L
    ),
    new(
      "structured:latest",
      2_200_000_000L
    )
  ];

  private readonly HttpListener _listener = new();
  private readonly CancellationTokenSource _shutdown = new();
  private readonly ConcurrentQueue<RecordedChatRequest> _requests = new();
  private readonly ConcurrentQueue<RecordedChatRequest> _allRequests = new();
  private readonly ConcurrentQueue<string> _capabilityQueries = new();
  private readonly ConcurrentQueue<string> _errors = new();
  private readonly ConcurrentDictionary<string, int> _declaredContexts = new();
  public void SetDeclaredContext(string model, int tokens) => _declaredContexts[model] = tokens;
  public ConcurrentQueue<(string Fixture, string Protocol, int? Limit, int LimitFields, string? ContentType)> CompatibilityRequests { get; } = new();
  public ConcurrentQueue<JsonObject> ResponsesReasoningRequests { get; } = new();
  private readonly ConcurrentDictionary<string, RunningModel> _loaded = new(
    StringComparer.Ordinal
  );
  private readonly ConcurrentDictionary<string, int> _generationAttempts = new(
    StringComparer.Ordinal
  );
  private readonly ConcurrentDictionary<string, ModelDefinition> _pulledModels = new(
    StringComparer.OrdinalIgnoreCase
  );
  private readonly object _residencyGate = new();
  private string _protocolVersion = "0.13.5-test";
  private string? _adaptiveConformanceModel;
  private string? _evictOnNextLoadedModel;
  private string? _evictOnNextRemovedModel;
  private bool _hideInstalledModels;
  public bool ModelDiscoveryUnavailable { get; set; }
  private readonly ConcurrentDictionary<string, bool> _hiddenModels = new(StringComparer.Ordinal);
  private int _nextModelTestDelayMilliseconds;
  private int _tagQueryCount;
  private string? _realLifeProblemFailureMode;
  private Task? _listenTask;

  private FakeOllamaServer(
    int port
  )
  {
    BaseUrl = $"http://127.0.0.1:{port}";
    _listener.Prefixes.Add(
      $"{BaseUrl}/"
    );
  }

  public string BaseUrl { get; }

  public IReadOnlyList<RecordedChatRequest> Requests => _requests.ToArray();

  public IReadOnlyList<RecordedChatRequest> AllRequests => _allRequests.ToArray();

  public IReadOnlyList<string> CapabilityQueries => _capabilityQueries.ToArray();

  public IReadOnlyList<string> Errors => _errors.ToArray();

  public IReadOnlyCollection<string> LoadedModels => _loaded.Keys.ToArray();

  public int TagQueryCount => Volatile.Read(ref _tagQueryCount);

  private readonly ConcurrentDictionary<string, bool> _runtimeDraftModels = new();
  private readonly ConcurrentDictionary<string, bool> _runtimeNonGenerativeModels = new();
  public bool RejectRuntimePerformance { get; set; }

  public void SetRuntimeModelCapabilities(string model, bool draft, bool generative = true)
  {
    _runtimeDraftModels[model] = draft;
    _runtimeNonGenerativeModels[model] = !generative;
  }

  public static FakeOllamaServer Start()
  {
    var server = new FakeOllamaServer(
      GetAvailablePort()
    );
    server._listener.Start();
    server._listenTask = server.ListenAsync(
      server._shutdown.Token
    );
    return server;
  }

  public bool BooleanThinkingForQwen { get; set; }
  public bool BooleanThinkingForGptOss { get; set; }
  public bool RejectModelUnload { get; set; }
  public bool IgnoreModelUnload { get; set; }
  public Action<RecordedChatRequest>? RequestObserved { get; set; }
  public Func<RecordedChatRequest, bool>? GpuAllocationBlocked { get; set; }
  public Func<RecordedChatRequest, Task>? BeforeChatResponse { get; set; }

  public void Reset()
  {
    RejectModelUnload = false;
    IgnoreModelUnload = false;
    RequestObserved = null;
    GpuAllocationBlocked = null;
    BeforeChatResponse = null;
    _requests.Clear();
    CompatibilityRequests.Clear();
    ResponsesReasoningRequests.Clear();
    _runtimeDraftModels.Clear();
    _runtimeNonGenerativeModels.Clear();
    RejectRuntimePerformance = false;
    _capabilityQueries.Clear();
    _errors.Clear();
    _generationAttempts.Clear();
    _pulledModels.Clear();
    _declaredContexts.Clear();
    _protocolVersion = "0.13.5-test";
    _adaptiveConformanceModel = null;
    _evictOnNextLoadedModel = null;
    _evictOnNextRemovedModel = null;
    _hideInstalledModels = false;
    ModelDiscoveryUnavailable = false;
    _hiddenModels.Clear();
    _realLifeProblemFailureMode = null;
    Interlocked.Exchange(
      ref _nextModelTestDelayMilliseconds,
      0
    );
    Interlocked.Exchange(ref _tagQueryCount, 0);
  }

  public void SetRealLifeProblemFailureMode(string? mode)
  {
    _realLifeProblemFailureMode = mode;
  }

  public void DelayNextModelTestResponse(
    TimeSpan delay
  )
  {
    Interlocked.Exchange(
      ref _nextModelTestDelayMilliseconds,
      checked((int)delay.TotalMilliseconds)
    );
  }

  public void EvictModelOnNextLoad(
    string loadedModel,
    string removedModel
  )
  {
    lock (_residencyGate)
    {
      _evictOnNextLoadedModel = loadedModel;
      _evictOnNextRemovedModel = removedModel;
    }
  }

  public void EnableAdaptiveConformanceFixture(
    string model
  )
  {
    _adaptiveConformanceModel = model;
  }

  public void SetProtocolIdentity(
    string version
  )
  {
    _protocolVersion = version;
  }

  public void HideInstalledModels()
  {
    _hideInstalledModels = true;
  }

  public void HideInstalledModel(string model) => _hiddenModels[model] = true;

  public void RemoveLoadedModel(
    string model
  )
  {
    _loaded.TryRemove(
      model,
      out _
    );
  }

  public void SetLoadedModelContext(
    string model,
    int contextTokens
  )
  {
    AddLoadedModel(
      model,
      -1,
      contextTokens
    );
  }

  public async ValueTask DisposeAsync()
  {
    await _shutdown.CancelAsync();
    _listener.Close();

    if (_listenTask is not null)
    {
      try
      {
        await _listenTask;
      }
      catch (OperationCanceledException)
      {
      }
      catch (ObjectDisposedException)
      {
      }
      catch (HttpListenerException)
      {
      }
    }

    _shutdown.Dispose();
  }

  private async Task ListenAsync(
    CancellationToken cancellationToken
  )
  {
    while (!cancellationToken.IsCancellationRequested)
    {
      var context = await _listener.GetContextAsync()
        .WaitAsync(
          cancellationToken
        );
      _ = HandleAsync(
        context,
        cancellationToken
      );
    }
  }

  private async Task HandleAsync(
    HttpListenerContext context,
    CancellationToken cancellationToken
  )
  {
    try
    {
      var path = context.Request.Url?.AbsolutePath;

      if (context.Request.HttpMethod == "POST"
        && (path is "/v1/responses" or "/v1/chat/completions" or "/v1/messages"
          || path == "/api/generate" && context.Request.QueryString["metrics_fixture"] == "1"))
      {
        using var document = await JsonDocument.ParseAsync(context.Request.InputStream,
          cancellationToken: cancellationToken);
        if (InstalledHarnessProbe)
        {
          await HandleInstalledHarnessProbeAsync(context, document.RootElement, cancellationToken);
          return;
        }
        await HandleInferenceFixtureAsync(context, document.RootElement, path!, cancellationToken);
        return;
      }

      if (
        context.Request.HttpMethod == HttpMethod.Get.Method
        && path == "/api/version"
      )
      {
        await WriteJsonAsync(
          context.Response,
          HttpStatusCode.OK,
          new
          {
            version = _protocolVersion
          },
          cancellationToken
        );
        return;
      }

      if (
        context.Request.HttpMethod == HttpMethod.Get.Method
        && path == "/api/tags"
      )
      {
        Interlocked.Increment(ref _tagQueryCount);
        if (ModelDiscoveryUnavailable)
        {
          await WriteJsonAsync(context.Response, HttpStatusCode.ServiceUnavailable, new { error = "Model discovery unavailable" }, cancellationToken);
          return;
        }
        await WriteJsonAsync(
          context.Response,
          HttpStatusCode.OK,
          new
          {
            models = (
              _hideInstalledModels
                ? Enumerable.Empty<ModelDefinition>()
                : Models
            ).Concat(_pulledModels.Values).Where(model => !_hiddenModels.ContainsKey(model.Name)).Select(
              model => new
              {
                name = model.Name,
                size = model.Size,
                modified_at = "2026-07-28T10:00:00Z",
                digest = $"digest-{model.Name}"
              }
            )
          },
          cancellationToken
        );
        return;
      }

      if (
        context.Request.HttpMethod == HttpMethod.Get.Method
        && path == "/api/ps"
      )
      {
        await WriteJsonAsync(
          context.Response,
          HttpStatusCode.OK,
          new
          {
            models = _loaded.Values.Select(
              model => new
              {
                name = model.Name,
                digest = model.Digest,
                size = model.Size,
                size_vram = model.VramSize,
                context_length = model.ContextTokens,
                expires_at = model.ExpiresAt
              }
            )
          },
          cancellationToken
        );
        return;
      }

      if (
        context.Request.HttpMethod == HttpMethod.Post.Method
        && path == "/api/pull"
      )
      {
        await HandlePullAsync(context, cancellationToken);
        return;
      }

      if (context.Request.HttpMethod == HttpMethod.Delete.Method && path == "/api/delete")
      {
        using var document = await JsonDocument.ParseAsync(context.Request.InputStream, cancellationToken: cancellationToken);
        var model = document.RootElement.GetProperty("model").GetString()!;
        if (model.StartsWith("remove-failure", StringComparison.Ordinal))
          await WriteJsonAsync(context.Response, HttpStatusCode.InternalServerError, new { error = "fixture removal failure" }, cancellationToken);
        else
        {
          if (!model.StartsWith("remove-unverified", StringComparison.Ordinal)) _pulledModels.TryRemove(model, out _);
          await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { }, cancellationToken);
        }
        return;
      }

      if (
        context.Request.HttpMethod == HttpMethod.Post.Method
        && path == "/api/show"
      )
      {
        await HandleShowAsync(
          context,
          cancellationToken
        );
        return;
      }

      if (
        context.Request.HttpMethod == HttpMethod.Post.Method
        && path == "/api/chat"
      )
      {
        await HandleChatAsync(
          context,
          cancellationToken
        );
        return;
      }

      await WriteJsonAsync(
        context.Response,
        HttpStatusCode.NotFound,
        new
        {
          error = "not found"
        },
        cancellationToken
      );
    }
    catch (OperationCanceledException)
    {
      context.Response.Abort();
    }
    catch (HttpListenerException)
    {
      context.Response.Abort();
    }
    catch (Exception exception)
    {
      _errors.Enqueue(
        exception.ToString()
      );
      context.Response.Abort();
    }
  }

  private async Task HandlePullAsync(
    HttpListenerContext context,
    CancellationToken cancellationToken
  )
  {
    using var document = await JsonDocument.ParseAsync(
      context.Request.InputStream,
      cancellationToken: cancellationToken
    );
    var model = document.RootElement.GetProperty("model").GetString()
      ?? throw new InvalidOperationException("A model is required.");
    if (model.StartsWith("missing-library-model", StringComparison.Ordinal))
    {
      await WriteJsonAsync(context.Response, HttpStatusCode.NotFound, new { error = "model does not exist" }, cancellationToken);
      return;
    }
    const long total = 1_000_000L;
    context.Response.StatusCode = (int)HttpStatusCode.OK;
    context.Response.ContentType = "application/x-ndjson";
    context.Response.SendChunked = true;
    await WritePullUpdateAsync(
      context.Response,
      new { status = "pulling manifest" },
      cancellationToken
    );
    await WritePullUpdateAsync(
      context.Response,
      new { status = "downloading", total, completed = total / 2 },
      cancellationToken
    );
    if (model.StartsWith("slow-library", StringComparison.Ordinal))
      await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
    _pulledModels[model] = new ModelDefinition(model, total);
    await WritePullUpdateAsync(
      context.Response,
      new { status = "success", total, completed = total },
      cancellationToken
    );
    context.Response.Close();
  }

  private static async Task WritePullUpdateAsync(
    HttpListenerResponse response,
    object payload,
    CancellationToken cancellationToken
  )
  {
    var json = JsonSerializer.Serialize(payload) + "\n";
    var bytes = Encoding.UTF8.GetBytes(json);
    await response.OutputStream.WriteAsync(bytes, cancellationToken);
    await response.OutputStream.FlushAsync(cancellationToken);
  }

  private async Task HandleShowAsync(
    HttpListenerContext context,
    CancellationToken cancellationToken
  )
  {
    using var document = await JsonDocument.ParseAsync(
      context.Request.InputStream,
      cancellationToken: cancellationToken
    );
    var model = document.RootElement.GetProperty(
      "model"
    ).GetString() ?? string.Empty;
    _capabilityQueries.Enqueue(
      model
    );

    if (!Models.Concat(_pulledModels.Values).Any(
      candidate => candidate.Name == model
    ))
    {
      await WriteJsonAsync(
        context.Response,
        HttpStatusCode.NotFound,
        new
        {
          error = $"model '{model}' not found"
        },
        cancellationToken
      );
      return;
    }

    if (string.Equals(
      model,
      "beta:code",
      StringComparison.Ordinal
    ) && string.Equals(
      context.Request.Headers["X-Agentic-Router-Operation"],
      "model-capability-inspection",
      StringComparison.Ordinal
    ))
    {
      await WriteJsonAsync(
        context.Response,
        HttpStatusCode.InternalServerError,
        new
        {
          error = "capability inspection fixture failure"
        },
        cancellationToken
      );
      return;
    }

    var declaredContext = _declaredContexts.GetValueOrDefault(model, model == "qwen3.8:27b-gpu0" ? 262_144 : 65_536);
    await WriteJsonAsync(
      context.Response,
      HttpStatusCode.OK,
      new
      {
        model_info = new Dictionary<string, object>
        {
          ["general.architecture"] = "qwen3",
          ["qwen3.nextn_predict_layers"] = _runtimeDraftModels.GetValueOrDefault(model) ? 1 : 0,
          ["qwen3.context_length"] = declaredContext,
          ["clip.context_length"] = declaredContext + 2048L
        },
        details = new
        {
          format = "gguf",
          family = "qwen3",
          families = new[]
          {
            "qwen3"
          },
          parameter_size = "8B",
          quantization_level = "Q4_K_M"
        },
        thinking = model is "qwen3.8:27b-gpu0"
          ? new { values = BooleanThinkingForQwen ? new object[] { false, true } : new object[] { false, "low", "medium", "xhigh" }, @default = BooleanThinkingForQwen ? "true" : "xhigh" }
          : model is "gpt-oss:20b"
            ? new { values = BooleanThinkingForGptOss ? new object[] { false, true } : new object[] { "low", "medium", "high" }, @default = BooleanThinkingForGptOss ? "true" : "medium" }
            : null,
        capabilities = _runtimeNonGenerativeModels.GetValueOrDefault(model) ? new[] { "embedding" } : model is "qwen3.8:27b-gpu0"
          ? new[]
          {
            "completion",
            "vision",
            "thinking"
          }
          : model is "alpha:latest"
          ? new[]
          {
            "completion",
            "vision"
          }
          : model is "gpt-oss:20b"
          ? new[]
          {
            "completion",
            "tools",
            "thinking"
          }
          : model is "command-r:latest" or "router:latest" or "functiongemma:270m" or "qwen3-coder:30b" or "unused:latest" or "structured:latest"
          ? new[]
          {
            "completion",
            "tools"
          }
          : ["completion"]
      },
      cancellationToken
    );
  }

  private async Task HandleInferenceFixtureAsync(HttpListenerContext context, JsonElement root, string path, CancellationToken cancellationToken)
  {
    var fixture = root.GetProperty("fixture").GetString()!;
    if (fixture == "codex interrupted reasoning fixture")
    {
      ResponsesReasoningRequests.Enqueue(JsonNode.Parse(root.GetRawText())!.AsObject());
      if (path == "/api/chat")
      {
        await WriteJsonAsync(context.Response, HttpStatusCode.OK,
          new { model = root.GetProperty("model").GetString(), message = new { role = "assistant", content = "ok" }, done = true }, cancellationToken);
        return;
      }
      await WriteJsonAsync(context.Response, HttpStatusCode.OK,
        new { status = "completed", output = Array.Empty<object>(), usage = new { output_tokens = 1 } }, cancellationToken);
      return;
    }
    var limitNames = new[] { "max_tokens", "max_completion_tokens", "max_output_tokens" };
    var limits = limitNames.Where(name => root.TryGetProperty(name, out _)).ToArray();
    CompatibilityRequests.Enqueue((fixture, path, limits.Length == 1
      ? root.GetProperty(limits[0]).GetInt32()
      : path is "/api/generate" or "/api/chat" ? root.GetProperty("options").GetProperty("num_predict").GetInt32()
      : null, path is "/api/generate" or "/api/chat" ? 1 : limits.Length, context.Request.ContentType));
    var call = root.GetProperty("call").GetInt32();
    if (fixture.Contains("all rejected", StringComparison.Ordinal)
      || call == 2 && (fixture.Contains("rejected last", StringComparison.Ordinal)
        || fixture.Contains("server failure last", StringComparison.Ordinal)))
    {
      await WriteJsonAsync(context.Response, fixture.Contains("rejected last", StringComparison.Ordinal)
        || fixture.Contains("all rejected", StringComparison.Ordinal)
        ? HttpStatusCode.BadRequest : HttpStatusCode.InternalServerError,
        new { error = "Deterministic provider failure." }, cancellationToken);
      return;
    }
    var output = call == 0 ? 40 : 60;
    var usage = path == "/v1/chat/completions"
      ? new JsonObject { ["completion_tokens"] = output }
      : new JsonObject { ["output_tokens"] = output };
    var final = new JsonObject();
    if (fixture.Contains("global output fixture", StringComparison.Ordinal))
    {
      var reason = call == 0 ? "length" : "stop";
      if (path == "/v1/chat/completions")
        final["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = reason });
      else if (path == "/v1/messages")
      {
        final["type"] = "message_delta";
        final["delta"] = new JsonObject { ["stop_reason"] = call == 0 ? "max_tokens" : "end_turn" };
      }
      else
      {
        final["status"] = call == 0 ? "incomplete" : "completed";
        if (call == 0) final["incomplete_details"] = new JsonObject { ["reason"] = "max_output_tokens" };
      }
    }
    if (!fixture.Contains("missing usage", StringComparison.Ordinal)) final["usage"] = usage;
    if (fixture.Contains("null delta", StringComparison.Ordinal))
    {
      final["choices"] = new JsonArray(new JsonObject { ["delta"] = null, ["finish_reason"] = "stop" });
      final["message"] = null;
    }
    if (!fixture.Contains("stream only", StringComparison.Ordinal))
      final["timings"] = new JsonObject { ["predicted_ms"] = call == 0 ? 1000 : 3000 };
    if (path is "/api/generate" or "/api/chat")
    {
      final.Remove("usage");
      final.Remove("timings");
      final.Remove("status");
      final.Remove("incomplete_details");
      if (path == "/api/chat") final["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "" };
      else final["response"] = "";
      final["done"] = true;
      final["done_reason"] = fixture.Contains("global output fixture", StringComparison.Ordinal) && call == 0 ? "length" : "stop";
      if (!fixture.Contains("missing usage", StringComparison.Ordinal)) final["eval_count"] = output;
      if (!fixture.Contains("stream only", StringComparison.Ordinal)) final["eval_duration"] = call == 0 ? 1_000_000_000L : 3_000_000_000L;
    }
    if (fixture.Contains("nonstream first", StringComparison.Ordinal) && call == 0)
    {
      var untimed = fixture.Contains("untimed", StringComparison.Ordinal);
      if (untimed)
      {
        final.Remove("timings");
        final.Remove("eval_duration");
      }
      await WriteJsonAsync(context.Response, HttpStatusCode.OK, final, cancellationToken, includeDefaultUsage: !untimed);
      return;
    }
    var native = path is "/api/generate" or "/api/chat";
    context.Response.ContentType = native ? "application/x-ndjson" : "text/event-stream";
    context.Response.SendChunked = true;
    async Task FrameAsync(object value)
    {
      var bytes = Encoding.UTF8.GetBytes((native ? "" : "data: ") + JsonSerializer.Serialize(value) + "\n\n");
      await context.Response.OutputStream.WriteAsync(bytes, cancellationToken);
      await context.Response.OutputStream.FlushAsync(cancellationToken);
    }
    await FrameAsync(new { type = "metadata" });
    await Task.Delay(call == 0 ? 240 : 70, cancellationToken);
    object Delta(string value) => path switch
    {
      "/api/generate" => new { response = value, done = false },
      "/api/chat" => new { message = new { role = "assistant", thinking = value, content = "" }, done = false },
      "/v1/responses" => new { type = "response.reasoning_summary_text.delta", delta = value },
      "/v1/messages" => new { type = "content_block_delta", delta = new { thinking = value } },
      _ => new { choices = new[] { new { delta = new { reasoning = value } } } }
    };
    if (fixture.Contains("buffered", StringComparison.Ordinal))
    {
      var bytes = Encoding.UTF8.GetBytes(string.Join("", new object[]
      {
            Delta("first"), Delta("last"),
            native ? final : new JsonObject { ["type"] = "response.completed", ["response"] = final }
      }.Select(value => (native ? "" : "data: ") + JsonSerializer.Serialize(value) + "\n\n")));
      await context.Response.OutputStream.WriteAsync(bytes, cancellationToken);
      context.Response.Close();
      return;
    }
    await FrameAsync(Delta("first"));
    if (path == "/api/generate" && fixture.Contains("malformed metadata", StringComparison.Ordinal))
    {
      await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{bad-metadata}\n\n"), cancellationToken);
      await context.Response.OutputStream.FlushAsync(cancellationToken);
    }
    await Task.Delay(150, cancellationToken);
    await FrameAsync(Delta("last"));
    await FrameAsync(path == "/v1/responses"
      ? new JsonObject { ["type"] = "response.completed", ["response"] = final } : final);
    context.Response.Close();
    return;
  }

  private async Task HandleChatAsync(
    HttpListenerContext context,
    CancellationToken cancellationToken
  )
  {
    using var document = await JsonDocument.ParseAsync(
      context.Request.InputStream,
      cancellationToken: cancellationToken
    );
    var root = document.RootElement;
    if (root.TryGetProperty("messages", out var fixtureMessages))
      foreach (var message in fixtureMessages.EnumerateArray())
        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
          && content.GetString() is { } text && text.StartsWith("AR_INFERENCE_FIXTURE\n", StringComparison.Ordinal))
        {
          var metadata = JsonNode.Parse(text["AR_INFERENCE_FIXTURE\n".Length..])!;
          var request = JsonNode.Parse(root.GetRawText())!.AsObject();
          request["fixture"] = metadata["fixture"]!.DeepClone();
          request["call"] = metadata["call"]!.DeepClone();
          using var fixtureDocument = JsonDocument.Parse(request.ToJsonString());
          await HandleInferenceFixtureAsync(context, fixtureDocument.RootElement, "/api/chat", cancellationToken);
          return;
        }

    var model = root.GetProperty(
      "model"
    ).GetString() ?? string.Empty;
    var stream = root.GetProperty(
      "stream"
    ).GetBoolean();
    var hasTools = root.TryGetProperty(
      "tools",
      out var toolsElement
    ) && toolsElement.ValueKind == JsonValueKind.Array;
    var availableTools = hasTools
      ? toolsElement.EnumerateArray()
        .Select(
          tool => tool.GetProperty(
            "function"
          ).GetProperty(
            "name"
          ).GetString() ?? string.Empty
        ).ToArray()
      : [];
    var keepAlive = root.TryGetProperty(
      "keep_alive",
      out var keepAliveElement
    )
      ? keepAliveElement.GetInt32()
      : (int?)null;
    var messages = root.GetProperty(
      "messages"
    ).EnumerateArray()
      .Select(
        message => new RecordedMessage(
          message.GetProperty(
            "role"
          ).GetString() ?? string.Empty,
          message.TryGetProperty(
            "content",
            out var contentElement
          )
            ? contentElement.GetString() ?? string.Empty
            : string.Empty,
          message.TryGetProperty(
            "tool_name",
            out var toolNameElement
          )
            ? toolNameElement.GetString()
            : null,
          message.TryGetProperty(
            "tool_call_id",
            out var toolCallIdElement
          )
            ? toolCallIdElement.GetString()
            : null,
          message.TryGetProperty(
            "tool_calls",
            out var toolCallsElement
          ) && toolCallsElement.ValueKind == JsonValueKind.Array
            ? toolCallsElement.EnumerateArray()
              .Select(
                call => new RecordedToolCall(
                  call.GetProperty(
                    "function"
                  ).GetProperty(
                    "name"
                  ).GetString() ?? string.Empty,
                  call.GetProperty(
                    "function"
                  ).GetProperty(
                    "arguments"
                  ).Clone(),
                  call.TryGetProperty(
                    "id",
                    out var callIdElement
                  )
                    ? callIdElement.GetString()
                    : null
                )
              ).ToArray()
            : [],
          message.TryGetProperty(
            "images",
            out var imagesElement
          ) && imagesElement.ValueKind == JsonValueKind.Array
            ? imagesElement.GetArrayLength()
            : 0
        )
      )
      .ToArray();
    int? contextTokens = root.TryGetProperty(
      "options",
      out var options
    ) && options.TryGetProperty(
      "num_ctx",
      out var contextTokensElement
    )
      ? contextTokensElement.GetInt32()
      : null;
    int? predictTokens = options.ValueKind == JsonValueKind.Object
      && options.TryGetProperty(
        "num_predict",
        out var predictTokensElement
      )
        ? predictTokensElement.GetInt32()
        : null;
    int? mainGpu = options.ValueKind == JsonValueKind.Object
      && options.TryGetProperty(
        "main_gpu",
        out var mainGpuElement
      )
        ? mainGpuElement.GetInt32()
        : null;
    double? temperature = options.ValueKind == JsonValueKind.Object
      && options.TryGetProperty(
        "temperature",
        out var temperatureElement
      )
        ? temperatureElement.GetDouble()
        : null;
    double? topP = options.ValueKind == JsonValueKind.Object
      && options.TryGetProperty(
        "top_p",
        out var topPElement
      )
        ? topPElement.GetDouble()
        : null;
    double? repeatPenalty = options.ValueKind == JsonValueKind.Object
      && options.TryGetProperty(
        "repeat_penalty",
        out var repeatPenaltyElement
      )
        ? repeatPenaltyElement.GetDouble()
        : null;
    int? topK = options.ValueKind == JsonValueKind.Object
      && options.TryGetProperty("top_k", out var topKElement)
        ? topKElement.GetInt32()
        : null;
    int? repeatLastN = options.ValueKind == JsonValueKind.Object
      && options.TryGetProperty("repeat_last_n", out var repeatLastNElement)
        ? repeatLastNElement.GetInt32()
        : null;
    double? minP = options.ValueKind == JsonValueKind.Object
      && options.TryGetProperty("min_p", out var minPElement)
        ? minPElement.GetDouble()
        : null;
    int? seed = options.ValueKind == JsonValueKind.Object
      && options.TryGetProperty("seed", out var seedElement)
        ? seedElement.GetInt32()
        : null;
    var think = document.RootElement.TryGetProperty("think", out var thinkElement)
      && thinkElement.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False
        ? thinkElement.ToString()
        : null;
    var recorded = new RecordedChatRequest(
      model,
      stream,
      keepAlive,
      messages,
      hasTools,
      availableTools,
      contextTokens,
      predictTokens,
      mainGpu,
      temperature,
      topP,
      repeatPenalty,
      repeatLastN,
      topK,
      minP,
      think,
      seed,
      options.ValueKind == JsonValueKind.Object && options.TryGetProperty("draft_num_predict", out var draft) ? draft.GetInt32() : null,
      options.ValueKind == JsonValueKind.Object && options.TryGetProperty("num_batch", out var batch) ? batch.GetInt32() : null
    );
    _requests.Enqueue(
      recorded
    );
    _allRequests.Enqueue(
      recorded
    );
    RequestObserved?.Invoke(recorded);
    if (BeforeChatResponse is { } beforeResponse)
      await beforeResponse(recorded).WaitAsync(cancellationToken);

    if (messages.Any(message => message.Role == "user"
      && message.Content.Contains("history-checkpoint read fixture", StringComparison.Ordinal)))
    {
      var observed = messages.Count(message => message.Role == "tool" &&
        message.ToolName is "search_text" or "read_file" or "read_files");
      const string fixture = "history-checkpoint.txt";
      object? call = observed switch
      {
        0 => new { id = "history-search", function = new { name = "search_text", arguments = new { path = fixture, query = "checkpoint" } } },
        1 => new { id = "history-read", function = new { name = "read_file", arguments = new { path = fixture } } },
        2 => new { id = "history-read-files", function = new { name = "read_files", arguments = new { files = new[] { new { path = fixture } } } } },
        _ => null
      };
      await WriteStreamingToolResponseAsync(context.Response, model,
        call is null ? "The history checkpoint fixture completed." : $"Inspecting the fixture in step {observed}.",
        $"Reasoning for history checkpoint step {observed}.", call is null ? null : new[] { call }, 0, cancellationToken);
      return;
    }

    if (messages.Any(message => message.Role == "user"
      && message.Content.Contains("unicode process output fixture", StringComparison.Ordinal)))
    {
      var ran = messages.Any(message => message.Role == "tool" && message.ToolName == "run_process");
      object? call = ran ? null
        : availableTools.Contains("run_process", StringComparer.Ordinal)
          ? new { id = "unicode-process", function = new { name = "run_process", arguments = new { executable = "node", arguments = new[] { "unicode-process.js" }, workingDirectory = "." } } }
          : new { id = "grant-process", function = new { name = LocalActionPlanner.RequestToolsetTool, arguments = new { tools = new[] { "run_process" }, reason = "Run the requested diagnostic." } } };
      await WriteStreamingToolResponseAsync(context.Response, model,
        ran ? "The diagnostic completed with a nonzero exit code." : "I will run the diagnostic and inspect its result.",
        null, call is null ? null : new[] { call }, 0, cancellationToken);
      return;
    }

    if (messages.Any(message => message.Role == "user"
      && message.Content.StartsWith("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)
      && message.Content.Contains("supervisor inspection coverage fixture", StringComparison.Ordinal)))
    {
      const string path = "inspection-proof.txt";
      var count = messages.Count(message => message.Role == "tool" && message.ToolName is "read_file" or "search_text");
      object? call = count switch
      {
        0 => new { id = "first", function = new { name = "read_file", arguments = new { path, offsetBytes = 0, lengthBytes = 12 } } },
        1 => new { id = "overlap", function = new { name = "read_file", arguments = new { path, offsetBytes = 10, lengthBytes = 8 } } },
        2 => new { id = "covered", function = new { name = "read_file", arguments = new { path, offsetBytes = 2, lengthBytes = 4 } } },
        3 => new { id = "new-bytes", function = new { name = "read_file", arguments = new { path, offsetBytes = 18, lengthBytes = 8 } } },
        4 => new { id = "first-search", function = new { name = "search_text", arguments = new { path, query = "missing flag" } } },
        5 => new { id = "second-search", function = new { name = "search_text", arguments = new { path, query = "absent toggle" } } },
        _ => null
      };
      var nextTool = count < 4 ? "read_file" : "search_text";
      if (call is not null && !availableTools.Contains(nextTool, StringComparer.Ordinal))
        call = new
        {
          id = $"grant-{nextTool}",
          function = new { name = LocalActionPlanner.RequestToolsetTool, arguments = new { tools = new[] { nextTool }, reason = "Inspect the fixture." } }
        };
      await WriteStreamingToolResponseAsync(context.Response, model,
        call is null ? """{"decision":"complete_read_only","finalAnswer":"Inspected the fixture."}""" : "I will inspect the relevant file ranges and check the requested search terms.",
        null, call is null ? null : new[] { call }, 0, cancellationToken);
      return;
    }

    var replaceRecoveryRole = messages.LastOrDefault(message => message.Role == "user"
      && message.Content.StartsWith("SUPERVISION_", StringComparison.Ordinal)
      && message.Content.Contains("stale replace supervised fixture", StringComparison.Ordinal));
    if (replaceRecoveryRole is not null)
    {
      const string path = "hello.txt";
      const string criterion = "Preserve the first edit and set the status to done.";
      const string initial = "confirmed first edit; status=pending";
      var current = replaceRecoveryRole.Content;
      var needsUser = current.Contains("choose status", StringComparison.Ordinal);
      var repairingProposal = messages.Any(message => message.Role == "user"
        && message.Content.StartsWith("STRUCTURED_ACTION_CORRECTION", StringComparison.Ordinal));
      var tools = messages.Where(message => message.Role == "tool").ToArray();
      var correction = current.StartsWith("SUPERVISION_CORRECTION_V1", StringComparison.Ordinal);
      var answer = "I will apply and verify the two changes to hello.txt.";
      object? call = null;
      if (current.StartsWith("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal))
      {
        var objective = needsUser ? "stale replace supervised fixture choose status" : "stale replace supervised fixture";
        answer = $$"""{"decision":"dispatch_work","items":[{"objective":"{{objective}}","acceptanceCriteria":["{{criterion}}"],"evidencePaths":["{{path}}"]}]}""";
      }
      else if (current.StartsWith("SUPERVISION_WORKER_RECOVERY_DECISION_V1", StringComparison.Ordinal))
        answer = needsUser
          ? """{"decision":"await_user","question":"Should the status be set to done now?","brief":"Set status to done using the current file and preserve the first edit."}"""
          : """{"decision":"retry","brief":"Set status to done using the current file and preserve the first edit."}""";
      else if (current.StartsWith("SUPERVISION_VERIFY_V1", StringComparison.Ordinal))
        answer = current.Contains("\"content\":\"confirmed first edit; status=done\"", StringComparison.Ordinal)
          ? $$"""{"decision":"accept_work","evidenceRevision":{{ExtractSupervisionEvidenceRevision(current)}},"coveredCriteria":["{{criterion}}"],"summary":"Verified both edits."}"""
          : """{"decision":"stop_blocked","summary":"The required edits were not observed."}""";
      else if (current.StartsWith("SUPERVISION_COMPLETE_V1", StringComparison.Ordinal))
        answer = """{"decision":"complete_goal","finalAnswer":"Verified both edits."}""";
      else if (current.StartsWith("SUPERVISION_PARTIAL_REVIEW_V1", StringComparison.Ordinal))
        answer = """{"summary":"The first edit was preserved."}""";
      else if (!availableTools.Contains(correction ? "replace_text" : "create_file", StringComparer.Ordinal))
        call = new { id = "grant-edits", function = new { name = LocalActionPlanner.RequestToolsetTool, arguments = new { tools = new[] { "create_file", "replace_text" }, reason = "Apply the requested edits." } } };
      else if (!correction && !tools.Any(message => message.ToolName == "create_file"))
        call = new { id = "first-edit", function = new { name = "create_file", arguments = new { path, content = initial } } };
      else if (!availableTools.Contains("replace_text", StringComparer.Ordinal))
        call = new { id = "grant-replace", function = new { name = LocalActionPlanner.RequestToolsetTool, arguments = new { tools = new[] { "replace_text" }, reason = "Apply the remaining change." } } };
      else if (!tools.Any(message => message.ToolName == "read_file") ||
        (tools.LastOrDefault()?.ToolName == "replace_text" && correction))
        call = new { id = $"read-{tools.Length}", function = new { name = "read_file", arguments = new { path } } };
      else if (!correction || !tools.Any(message => message.ToolName == "replace_text"))
      {
        var oldText = correction ? "status=pending" : needsUser && repairingProposal ? "status=older" : "status=outdated";
        call = new { id = "replace-status", function = new { name = "replace_text", arguments = new { path, oldText, newText = "status=done" } } };
      }
      else
        answer = "Verified the current file after updating the status.";

      await WriteStreamingToolResponseAsync(context.Response, model, answer, null,
        call is null ? null : new[] { call }, 0, cancellationToken);
      return;
    }

    var repetitionRole = messages.LastOrDefault(message => message.Role == "user"
      && message.Content.StartsWith("SUPERVISION_", StringComparison.Ordinal)
      && message.Content.Contains("repeated search progress fixture", StringComparison.Ordinal));
    if (repetitionRole is not null)
    {
      const string criterion = "hello.txt must contain the exact text hello world today.";
      var current = repetitionRole.Content;
      var tools = messages.Where(message => message.Role == "tool").ToArray();
      var searches = tools.Count(message => message.ToolName == "search_text");
      var created = tools.Any(message => message.ToolName == "create_file");
      static bool AskedToCompare(RecordedMessage message) => message.Content.StartsWith(NativeSteeringTurn.MessagePrefix, StringComparison.Ordinal)
        && message.Content.Contains("state the hypothesis", StringComparison.Ordinal);
      var asked = messages.Any(AskedToCompare);
      var confirmed = messages.Any(message => message.Role == "assistant" && message.Content.StartsWith("WORKER CHECK-IN", StringComparison.Ordinal));
      var verified = tools.Any(message => message.ToolName == "read_file");
      var answer = "I will compare aliases for the same record and create the requested artifact.";
      object? call = null;
      if (current.StartsWith("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal))
        answer = $$"""{"decision":"dispatch_work","items":[{"objective":"repeated search progress fixture create hello.txt","acceptanceCriteria":["{{criterion}}"],"evidencePaths":["hello.txt"]}]}""";
      else if (current.StartsWith("SUPERVISION_WORKER_INTERVENTION_V1", StringComparison.Ordinal))
        answer = """{"decision":"wait","summary":"Comparing aliases is valid and the Worker will now create the artifact."}""";
      else if (current.StartsWith("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
        && current.Contains("\"content\":\"hello world today\"", StringComparison.Ordinal))
        answer = $$"""{"decision":"accept_work","evidenceRevision":{{ExtractSupervisionEvidenceRevision(current)}},"coveredCriteria":["{{criterion}}"],"summary":"Verified hello.txt."}""";
      else if (current.StartsWith("SUPERVISION_VERIFY_V1", StringComparison.Ordinal))
        answer = """{"decision":"stop_blocked","summary":"The Host did not observe the required artifact."}""";
      else if (current.StartsWith("SUPERVISION_COMPLETE_V1", StringComparison.Ordinal))
        answer = """{"decision":"complete_goal","finalAnswer":"Verified hello.txt."}""";
      else if (asked && !confirmed)
        answer = "WORKER CHECK-IN: I tested whether the aliases occur on different lines. They refer to one record, so I will create the requested artifact now.";
      else if (searches < 4)
      {
        var queries = searches switch
        {
          0 => new[] { "anchor", "missing alias" },
          1 or 2 => ["alias", "missing alias"],
          _ => ["equivalent", "missing alias"]
        };
        call = new { id = $"compare-{searches}", function = new { name = "search_text", arguments = new { path = "search-progress.txt", queries } } };
      }
      else if (!confirmed)
      {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return;
      }
      else if (!created && !availableTools.Contains("create_file", StringComparer.Ordinal))
        call = new { id = "grant-output", function = new { name = LocalActionPlanner.RequestToolsetTool, arguments = new { tools = new[] { "create_file" }, reason = "Deliver the artifact." } } };
      else if (!created)
        call = new { id = "write-output", function = new { name = "create_file", arguments = new { path = "hello.txt", content = "hello world today" } } };
      else if (!verified)
        call = new { id = "read-output", function = new { name = "read_file", arguments = new { path = "hello.txt" } } };
      else answer = "Created and verified hello.txt.";

      await WriteStreamingToolResponseAsync(context.Response, model, answer, null,
        call is null ? null : new[] { call }, 0, cancellationToken);
      return;
    }

    var manualSupervisorSteer = messages.Any(message => message.Role == "user"
      && message.Content.Contains("manual supervisor steering fixture", StringComparison.Ordinal));
    if (manualSupervisorSteer || messages.Any(message => message.Role == "user"
      && message.Content.Contains("equivalent reads supervisor fixture", StringComparison.Ordinal)))
    {
      if (messages.Any(message => message.Role == "user" && message.Content.StartsWith("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)))
      {
        var objectiveMarker = manualSupervisorSteer ? "manual supervisor steering fixture" : "equivalent reads supervisor fixture";
        if (!manualSupervisorSteer && !messages.Any(message => message.ToolName == "read_files"))
        {
          var read = new { id = "supervisor-handoff-read", function = new { name = "read_files", arguments = new { files = new[] { new { path = "supervisor-proof.txt" }, new { path = "steering-proof.txt" } } } } };
          await WriteStreamingToolResponseAsync(context.Response, model, "I will read both relevant files before assigning the work.",
            null, new[] { read }, 0, cancellationToken);
          return;
        }
        await WriteStreamingToolResponseAsync(context.Response, model,
          $$"""{"decision":"dispatch_work","items":[{"objective":"{{objectiveMarker}} create file hello.txt with exact text hello world today","acceptanceCriteria":["hello.txt must contain the exact text hello world today."],"evidencePaths":["hello.txt","supervisor-proof.txt","steering-proof.txt"],"findings":["Confirmed the data contract in supervisor-proof.txt."],"planSteps":["Read the source files again","Create and check the expected artifact"]}]}""",
          null, null, 0, cancellationToken);
        return;
      }
      if (messages.Any(message => message.Role == "user" && message.Content.StartsWith("SUPERVISION_WORKER_INTERVENTION_V1", StringComparison.Ordinal)))
      {
        await WriteStreamingToolResponseAsync(context.Response, model,
          """{"decision":"retry","summary":"Use the verified read of steering-proof.txt and create hello.txt without repeating that inspection."}""",
          null, null, 0, cancellationToken);
        return;
      }
      var hasManualSteer = manualSupervisorSteer && messages.Any(message => message.Role == "user"
        && message.Content == NativeSteeringTurn.MessagePrefix + "Create the artifact now. MANUAL_SUPERVISED_STEER");
      if (hasManualSteer || messages.Any(message => message.Role == "user"
        && message.Content.StartsWith("SUPERVISION_CORRECTION_V1", StringComparison.Ordinal)))
      {
        var created = messages.Any(message => message.Role == "tool" && message.ToolName == "create_file");
        var verified = created && messages.Any(message => message.Role == "tool" && message.ToolName == "read_file");
        object? call = verified ? null : created
          ? new { id = "verify-correction", function = new { name = "read_file", arguments = new { path = "hello.txt" } } }
          : availableTools.Contains("create_file", StringComparer.Ordinal)
            ? new { id = "create-correction", function = new { name = "create_file", arguments = new { path = "hello.txt", content = "hello world today" } } }
            : new
            {
              id = "grant-correction",
              function = new
              {
                name = LocalActionPlanner.RequestToolsetTool,
                arguments = new { tools = new[] { "create_file" }, reason = "Create the requested artifact." }
              }
            };
        await WriteStreamingToolResponseAsync(context.Response, model,
          verified ? "Created and verified hello.txt." : "I will create and verify the requested artifact.",
          null, call is null ? null : new[] { call }, 0, cancellationToken);
        return;
      }
      if (messages.Any(message => message.Role == "user" && message.Content.StartsWith("SUPERVISION_WORKER_V1", StringComparison.Ordinal))
        && !messages.Any(message => message.Role == "user" && message.Content.StartsWith("SUPERVISION_CORRECTION_V1", StringComparison.Ordinal)))
      {
        if (manualSupervisorSteer)
        {
          await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
          return;
        }
        var seen = messages.Count(message => message.Role == "tool");
        if (seen < 2)
        {
          object call = seen == 0
            ? new { id = "cover-batch", function = new { name = "read_files", arguments = new { files = new[] { new { path = "steering-proof.txt" } } } } }
            : new { id = "repeat-slice", function = new { name = "read_file", arguments = new { path = "steering-proof.txt", offsetBytes = 0, lengthBytes = 5 } } };
          await WriteStreamingToolResponseAsync(context.Response, model, "I will inspect the relevant file.", null,
            new[] { call }, 0, cancellationToken);
          return;
        }
        if (messages.Any(message => message.Role == "user" && message.Content.StartsWith(NativeSteeringTurn.MessagePrefix, StringComparison.Ordinal)))
        {
          context.Response.ContentType = "application/x-ndjson";
          context.Response.SendChunked = true;
          await WriteToolChunkAsync(context.Response, model, "", "Reviewing the question.", null, false, cancellationToken);
        }
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return;
      }
    }

    if (messages.Any(message => message.Role == "user" && message.Content.StartsWith("Native steering fixture:", StringComparison.Ordinal)))
    {
      var steered = messages.Any(message => message is { Role: "user", Content: NativeSteeringTurn.MessagePrefix + "Please confirm the steering proof now." });
      var firstRead = !steered && !messages.Any(message => message.Role == "tool");
      var calls = firstRead ? new[] { new { id = "steering-read", function = new { name = "read_file", arguments = new { path = "steering-proof.txt" } } } } : null;
      await WriteStreamingToolResponseAsync(context.Response, model,
        steered ? "Steering proof confirmed." : firstRead ? "I will inspect the requested file." : "Superseded answer.",
        null, calls, 0, cancellationToken);
      return;
    }

    if (GpuAllocationBlocked?.Invoke(recorded) == true)
    {
      await WriteJsonAsync(context.Response, HttpStatusCode.InternalServerError,
        new { error = "CUDA out of memory" }, cancellationToken);
      return;
    }

    var backgroundPrompt = messages.LastOrDefault(message => message.Role == "user" && message.Content.StartsWith("Background source fixture ", StringComparison.Ordinal));
    if (backgroundPrompt is not null)
    {
      var results = messages.Where(message => message.Role == "tool").ToArray();
      var browserResults = results.Count(item => item.ToolName == "browser_action");
      var corrected = messages.Any(item => item.Role == "system" && item.Content.Contains("The current turn offers browser_action", StringComparison.Ordinal));
      string? name = null;
      object? args = null;
      var answer = "";
      if (results.Length == 0 && availableTools.Contains("web_search"))
        (name, args) = ("web_search", new { query = "Current fixture release" });
      else if (!corrected || backgroundPrompt.Content.Contains("fixture persist", StringComparison.Ordinal))
        answer = backgroundPrompt.Content.Contains("fixture inspect", StringComparison.Ordinal)
          ? "Não consegui extrair a versão dos resultados de busca." : "Eu não consigo abrir links.";
      else if (browserResults == 0 && availableTools.Contains("browser_action"))
        (name, args) = ("browser_action", new { action = "navigate", url = backgroundPrompt.Content.Split(' ')[^1] });
      else if (browserResults == 1 && results[^1].Content.Contains("Increment", StringComparison.Ordinal))
        (name, args) = ("browser_action", new { action = "verify", expectText = "Increment" });
      else if (browserResults == 2 && backgroundPrompt.Content.Contains("fixture present", StringComparison.Ordinal))
        (name, args) = ("browser_action", new { action = "show" });
      else if (results.Any(item => item.Content.Contains("independently verified", StringComparison.Ordinal)))
        answer = "Verified fixture page.";
      else answer = "Missing fixture evidence.";
      await WriteStreamingToolResponseAsync(context.Response, model, answer, null,
        name is null ? null : new[] { new { function = new { name, arguments = args } } }, 0, cancellationToken);
      return;
    }
    const string previewQuery = "SearXNG draft preview fixture";
    if (messages.Any(message => message.Role == "user" && message.Content == previewQuery))
    {
      var evidence = messages.LastOrDefault(message => message.Role == "tool");
      var answer = evidence?.Content.Contains("https://github.com/searxng/searxng", StringComparison.Ordinal) == true
        ? "Encontrei o repositório do SearXNG." : "";
      var calls = evidence is null && availableTools.Contains("web_search")
        ? new[] { new { function = new { name = "web_search", arguments = new { query = previewQuery } } } } : [];
      if (stream) await WriteStreamingToolResponseAsync(context.Response, model, answer, null, calls, 0, cancellationToken);
      else await WriteJsonAsync(context.Response, HttpStatusCode.OK,
        new { model, message = new { role = "assistant", content = answer, tool_calls = calls }, done = true }, cancellationToken);
      return;
    }

    if (messages.Any(message => message.Role == "system" && message.Content.Contains("AR_TOOL_WINDOW_V1", StringComparison.Ordinal))
      && messages.Any(message => message.Role == "user" && message.Content.Contains("agent browser fixture", StringComparison.Ordinal)))
    {
      await RespondToAgentBrowserAsync(context.Response, model, messages, availableTools, cancellationToken);
      return;
    }

    if (messages.Any(message => message.Role == "system" && message.Content.Contains("AR_TOOL_WINDOW_V1", StringComparison.Ordinal))
      && messages.Any(message => message.Role == "user" && message.Content.Contains("tool window fixture", StringComparison.Ordinal)))
    {
      await RespondToToolWindowAsync(context.Response, model, messages, availableTools, cancellationToken);
      return;
    }

    if (messages.Any(message => message.Role == "user"
      && message.Content.StartsWith("AGENTIC_ROUTER_STORY_EDITOR_V1\n", StringComparison.Ordinal)))
    {
      await RespondToStoryEditorAsync(context.Response, model, messages, cancellationToken);
      return;
    }

    if (RejectRuntimePerformance && (recorded.DraftTokens is not null || recorded.BatchSize is not null))
    {
      await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest,
        new { error = "num_batch is unsupported by this runtime fixture" }, cancellationToken);
      return;
    }

    if (InstalledHarnessProbe || InstalledNativeCompatibilityProbe && messages.Length > 0)
    {
      await HandleNativeCompatibilityProbeAsync(context, root, messages, availableTools, cancellationToken);
      return;
    }

    if (!Models.Any(
      candidate => candidate.Name == model
    ))
    {
      await WriteJsonAsync(
        context.Response,
        HttpStatusCode.NotFound,
        new
        {
          error = $"model '{model}' not found"
        },
        cancellationToken
      );
      return;
    }

    if (messages.Length == 0 && keepAlive is not null)
    {
      if (keepAlive == 0 && RejectModelUnload)
      {
        await WriteJsonAsync(context.Response, HttpStatusCode.ServiceUnavailable,
          new { error = "Simulated unload failure" }, cancellationToken);
        return;
      }
      if (keepAlive != 0 || !IgnoreModelUnload)
        UpdateResidency(model, keepAlive.Value, contextTokens);
      await WriteJsonAsync(
        context.Response,
        HttpStatusCode.OK,
        new
        {
          model,
          done = true
        },
        cancellationToken
      );
      return;
    }

    if (
      messages.Any(
        message => message.Content.Contains(
          "CHAT_READ_ONLY_WORKSPACE_V1",
          StringComparison.Ordinal
        )
      )
      && messages.Any(
        message => message.Role == "user"
          && (
            message.Content.Contains(
              "chat workspace read request",
              StringComparison.OrdinalIgnoreCase
            )
            || message.Content.Contains(
              "chat workspace read budget request",
              StringComparison.OrdinalIgnoreCase
            )
            || message.Content.Contains(
              "chat workspace mutation attempt",
              StringComparison.OrdinalIgnoreCase
            )
            || message.Content.Contains(
              "chat web search request",
              StringComparison.OrdinalIgnoreCase
            )
            || message.Content.Contains(
              "trigger-unsafe-citation",
              StringComparison.OrdinalIgnoreCase
            )
            || message.Content.Contains(
              "trigger-search-cancel",
              StringComparison.OrdinalIgnoreCase
            )
          )
      )
    )
    {
      await RespondToChatWorkspaceReadAsync(
        context.Response,
        model,
        messages,
        availableTools,
        stream,
        cancellationToken
      );
      return;
    }

    if (!stream)
    {
      AddLoadedModel(
        model,
        -1,
        contextTokens
      );
      await ClassifyAsync(
        context.Response,
        model,
        messages,
        hasTools,
        availableTools,
        cancellationToken
      );
      return;
    }

    if (
      hasTools
      && IsNativeBenchmarkRequest(messages)
    )
    {
      AddLoadedModel(model, -1, contextTokens);
      await RespondToNativeBenchmarkAsync(
        context.Response,
        model,
        messages,
        availableTools,
        true,
        cancellationToken
      );
      return;
    }

    if (
      hasTools
      && messages.Any(
        message => message.Content.Contains(
          "SPECIALIST_TOOL_LOOP_V2",
          StringComparison.Ordinal
        )
      )
    )
    {
      AddLoadedModel(
        model,
        -1,
        contextTokens
      );
      await PlanLocalActionAsync(
        context.Response,
        model,
        messages,
        hasTools,
        availableTools,
        true,
        cancellationToken,
        predictTokens ?? 4_096
      );
      return;
    }

    await StreamTargetAsync(
      context.Response,
      model,
      messages,
      contextTokens,
      cancellationToken
    );
  }

  private void UpdateResidency(
    string model,
    int keepAlive,
    int? contextTokens
  )
  {
    if (keepAlive == 0)
    {
      _loaded.TryRemove(
        model,
        out _
      );
      return;
    }

    AddLoadedModel(
      model,
      keepAlive,
      contextTokens
    );
  }

  private void AddLoadedModel(
    string model,
    int keepAlive,
    int? contextTokens = null
  )
  {
    lock (_residencyGate)
    {
      var definition = Models.Single(
        candidate => candidate.Name == model
      );
      _loaded[model] = new RunningModel(
        model,
        $"digest-{model}",
        definition.Size,
        definition.Size * 3 / 4,
        contextTokens ?? 8_192,
        keepAlive < 0
          ? null
          : DateTimeOffset.UtcNow.AddMinutes(
            5
          )
      );

      if (string.Equals(
        model,
        _evictOnNextLoadedModel,
        StringComparison.Ordinal
      ))
      {
        if (!string.IsNullOrWhiteSpace(_evictOnNextRemovedModel))
        {
          _loaded.TryRemove(
            _evictOnNextRemovedModel,
            out _
          );
        }
        _evictOnNextLoadedModel = null;
        _evictOnNextRemovedModel = null;
      }
    }
  }

  private async Task ClassifyAsync(
    HttpListenerResponse response,
    string model,
    IReadOnlyList<RecordedMessage> messages,
    bool hasTools,
    IReadOnlyList<string> availableTools,
    CancellationToken cancellationToken
  )
  {
    if (messages.Any(message => message.Role == "system"
      && message.Content.StartsWith("EXECUTION_COMPLETION_REPORT_V1", StringComparison.Ordinal)))
    {
      var fail = messages.Any(message => message.Content.Contains("completion-report-failure-fixture", StringComparison.Ordinal));
      await WriteJsonAsync(response, fail ? HttpStatusCode.BadRequest : HttpStatusCode.OK,
        fail ? (object)new { error = "Report fixture unavailable" } : new
        {
          model,
          message = new { role = "assistant", content = "Done: recorded file changes.\nMissing: CSV filters.\nNot verified: end-to-end export behavior. <script>window.reportInjected=true</script>" },
          done = true,
          prompt_eval_count = 100,
          eval_count = 40
        }, cancellationToken);
      return;
    }
    if (
      hasTools
      && IsNativeBenchmarkRequest(messages)
    )
    {
      await RespondToNativeBenchmarkAsync(
        response,
        model,
        messages,
        availableTools,
        false,
        cancellationToken
      );
      return;
    }

    if (messages.Any(
      message => message.Content.Contains(
        "SESSION_SUMMARY_V1",
        StringComparison.Ordinal
      )
    ))
    {
      await RespondToSessionSummaryAsync(
        response,
        cancellationToken
      );
      return;
    }

    if (messages.Any(
      message => message.Content.Contains(
        "GIT_COMMIT_SUBJECT_V1",
        StringComparison.Ordinal
      )
    ))
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.OK,
        new
        {
          model,
          message = new
          {
            role = "assistant",
            content = "chore: update project changes"
          },
          done = true
        },
        cancellationToken
      );
      return;
    }

    if (messages.Any(
      message => message.Content.Contains(
        "NATIVE_ADAPTIVE_CONFORMANCE_V1",
        StringComparison.Ordinal
      )
    ))
    {
      await RespondToNativeAdaptiveConformanceAsync(
        response,
        string.Equals(
          model,
          _adaptiveConformanceModel,
          StringComparison.Ordinal
        ),
        cancellationToken
      );
      return;
    }

    if (messages.Any(
      message => message.Content.Contains(
        "TOOL_PROTOCOL_CONFORMANCE_V1",
        StringComparison.Ordinal
      )
    ))
    {
      await RespondToToolConformanceAsync(
        response,
        model,
        availableTools,
        string.Equals(
          model,
          _adaptiveConformanceModel,
          StringComparison.Ordinal
        ),
        cancellationToken
      );
      return;
    }

    if (messages.Any(
      message => message.Content.Contains(
        "STRUCTURED_ACTION_CONFORMANCE_V1",
        StringComparison.Ordinal
      )
    ))
    {
      await RespondToStructuredActionConformanceAsync(
        response,
        model,
        cancellationToken
      );
      return;
    }

    if (messages.Any(
      message => message.Content.Contains(
        "SPECIALIST_TOOL_LOOP_V2",
        StringComparison.Ordinal
      )
    ))
    {
      await PlanLocalActionAsync(
        response,
        model,
        messages,
        hasTools,
        availableTools,
        false,
        cancellationToken
      );
      return;
    }

    if (messages.Any(
      message => message.Content.Contains(
        "EXPERT_EXECUTION_GUIDANCE_V1",
        StringComparison.Ordinal
      )
    ))
    {
      await PrepareExpertGuidanceAsync(
        response,
        model,
        messages,
        cancellationToken
      );
      return;
    }

    var current = messages.Last().Content;
    var intention = current.Contains(
      "review tests",
      StringComparison.OrdinalIgnoreCase
    )
      ? "review-and-testing"
      : current.Contains(
        "service boundaries",
        StringComparison.OrdinalIgnoreCase
      ) || current.Contains(
        "architecture",
        StringComparison.OrdinalIgnoreCase
      )
        ? "software-architecture"
        : current.Contains(
          "write a plan",
          StringComparison.OrdinalIgnoreCase
        ) || current.Contains(
          "specification",
          StringComparison.OrdinalIgnoreCase
        ) || current.Contains(
          "document",
          StringComparison.OrdinalIgnoreCase
        ) || current.Contains(
          "markdown",
          StringComparison.OrdinalIgnoreCase
        ) || current.Contains(
          "memory pressure",
          StringComparison.OrdinalIgnoreCase
        )
          ? "documentation"
          : (
            current.Contains(
              "story",
              StringComparison.OrdinalIgnoreCase
            ) || current.Contains(
              "história",
              StringComparison.OrdinalIgnoreCase
            )
          )
            ? "rpg-storytelling"
            : current.Contains(
              "implement",
              StringComparison.OrdinalIgnoreCase
            ) || current.Contains(
              "code request",
              StringComparison.OrdinalIgnoreCase
            ) || current.Contains(
              "coding a game",
              StringComparison.OrdinalIgnoreCase
            ) || (
              current.Contains(
                "html",
                StringComparison.OrdinalIgnoreCase
              ) && current.Contains(
                "javascript",
                StringComparison.OrdinalIgnoreCase
              )
            )
              ? "software-development"
              : "general-chat";
    string content;

    if (current.Contains(
      "invalid router",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      content = "not-json";
    }
    else if (current.Contains(
      "missing confidence",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      content = JsonSerializer.Serialize(
        new
        {
          intention
        },
        CompactJsonOptions
      );
    }
    else if (current.Contains(
      "negative confidence",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      content = JsonSerializer.Serialize(
        new
        {
          intention,
          confidence = -0.1
        },
        CompactJsonOptions
      );
    }
    else if (current.Contains(
      "out of range confidence",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      content = JsonSerializer.Serialize(
        new
        {
          intention,
          confidence = 1.5
        },
        CompactJsonOptions
      );
    }
    else if (current.Contains(
      "zero confidence",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      content = JsonSerializer.Serialize(
        new
        {
          intention,
          confidence = 0,
          reason = "Explicit zero-confidence fixture."
        },
        CompactJsonOptions
      );
    }
    else if (current.Contains(
      "unsupported intention",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      content = JsonSerializer.Serialize(
        new
        {
          intention = "unsupported",
          confidence = 0.5
        },
        CompactJsonOptions
      );
    }
    else
    {
      content = JsonSerializer.Serialize(
        new
        {
          intention,
          confidence = 0.91,
          reason = intention == "software-development"
            ? "Explicit implementation request."
            : "Latest user request classification."
        },
        CompactJsonOptions
      );
    }

    await WriteJsonAsync(
      response,
      HttpStatusCode.OK,
      new
      {
        message = new
        {
          role = "assistant",
          content
        },
        done = true
      },
      cancellationToken
    );
  }

  private static Task RespondToSessionSummaryAsync(
    HttpListenerResponse response,
    CancellationToken cancellationToken
  )
  {
    return WriteJsonAsync(
      response,
      HttpStatusCode.OK,
      new
      {
        message = new
        {
          role = "assistant",
          content = JsonSerializer.Serialize(
            new
            {
              objective = "Preserve the tested conversation outcome.",
              decisions = new[]
              {
                "Use the authoritative local session facts."
              },
              filesChanged = new[]
              {
                "hello.txt"
              },
              commandsAndValidation = new[]
              {
                "Deterministic validation passed."
              },
              unresolvedIssues = Array.Empty<string>(),
              nextSuggestedStep = "Review the persisted result."
            },
            CompactJsonOptions
          )
        },
        done = true,
        prompt_eval_count = 72,
        eval_count = 28
      },
      cancellationToken
    );
  }

  private static async Task RespondToToolConformanceAsync(
    HttpListenerResponse response,
    string model,
    IReadOnlyList<string> availableTools,
    bool adaptiveFixture,
    CancellationToken cancellationToken
  )
  {
    if (string.Equals(
      model,
      "unused:latest",
      StringComparison.Ordinal
    ) || string.Equals(
      model,
      "structured:latest",
      StringComparison.Ordinal
    ))
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.InternalServerError,
        new
        {
          error = "xml syntax error: element <parameter> closed by </function>"
        },
        cancellationToken
      );
      return;
    }

    var tool = availableTools.Single();
    object arguments = tool switch
    {
      "benchmark_echo" => new
      {
        value = "ok"
      },
      "benchmark_plan" => new
      {
        objective = "verify",
        steps = new[]
        {
          new
          {
            title = "Read synthetic input"
          },
          new
          {
            title = "Edit synthetic output"
          }
        }
      },
      "benchmark_read" => new
      {
        path = "sample.txt"
      },
      "benchmark_edit" when adaptiveFixture => new
      {
        path = "sample.txt",
        content = string.Empty
      },
      "benchmark_edit" => new
      {
        path = "sample.txt",
        content = "after"
      },
      _ => throw new InvalidOperationException(
        $"Unknown conformance tool {tool}."
      )
    };
    await WriteJsonAsync(
      response,
      HttpStatusCode.OK,
      new
      {
        message = new
        {
          role = "assistant",
          content = string.Empty,
          tool_calls = new[]
          {
            new
            {
              id = $"call_{tool}_0001",
              function = new
              {
                name = tool,
                arguments
              }
            }
          }
        },
        done = true
      },
      cancellationToken
    );
  }

  private static async Task RespondToNativeAdaptiveConformanceAsync(
    HttpListenerResponse response,
    bool adaptiveFixture,
    CancellationToken cancellationToken
  )
  {
    if (!adaptiveFixture)
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.InternalServerError,
        new
        {
          error = "xml syntax error: adaptive native tool call is unavailable"
        },
        cancellationToken
      );
      return;
    }

    await WriteJsonAsync(
      response,
      HttpStatusCode.OK,
      new
      {
        message = new
        {
          role = "assistant",
          content = string.Empty,
          tool_calls = new[]
          {
            new
            {
              id = "call_benchmark_edit_0001",
              function = new
              {
                name = "benchmark_edit",
                arguments = new
                {
                  path = "sample.txt",
                  content = "after"
                }
              }
            }
          }
        },
        done = true
      },
      cancellationToken
    );
  }

  private static async Task RespondToStructuredActionConformanceAsync(
    HttpListenerResponse response,
    string model,
    CancellationToken cancellationToken
  )
  {
    var content = string.Equals(
      model,
      "structured-failure:latest",
      StringComparison.Ordinal
    )
      ? "{\"completed\":false,\"title\":\"\",\"tool\":\"benchmark_echo\",\"arguments\":{\"value\":\"\"}}"
      : JsonSerializer.Serialize(
        new
        {
          completed = false,
          title = "Verify structured action",
          tool = "benchmark_echo",
          arguments = new
          {
            value = "ok"
          }
        },
        CompactJsonOptions
      );
    await WriteJsonAsync(
      response,
      HttpStatusCode.OK,
      new
      {
        message = new
        {
          role = "assistant",
          content
        },
        done = true
      },
      cancellationToken
    );
  }

  private static async Task PrepareExpertGuidanceAsync(
    HttpListenerResponse response,
    string model,
    IReadOnlyList<RecordedMessage> messages,
    CancellationToken cancellationToken
  )
  {
    var currentEntry = messages.Select(
      (message, index) => (message, index)
    ).Where(
      entry => IsExecuteObjective(entry.message)
    ).Last();
    var current = currentEntry.message.Content;

    var activeMessages = messages.Skip(
      currentEntry.index + 1
    ).ToArray();
    if (
      current.Contains("Benchmark test: FS-READ-001", StringComparison.Ordinal)
      && model is "unused:latest" or "docs:latest"
    )
    {
      await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
    }
    if (current.Contains(
      "configurable planner timeout",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      await Task.Delay(
        1_250,
        cancellationToken
      );
    }
    var validationFailed = activeMessages.Any(
      message => (
        message.ToolName == "run_validation_profile"
        || message.Content.Contains(
          "Tool: run_validation_profile",
          StringComparison.Ordinal
        )
      )
        && message.Content.Contains(
          "Status: failed",
          StringComparison.Ordinal
        )
    );
    var revisionRequested = activeMessages.Any(
      message => message.Content.StartsWith(
        "RECOVERY_STRATEGY_REVISION",
        StringComparison.Ordinal
      )
    );
    var supervisionRequested = activeMessages.Any(
      message => message.Content.StartsWith(
        "RESIDENT_STRATEGY_SUPERVISION",
        StringComparison.Ordinal
      )
    );
    var forceUnchangedRevision = current.Contains(
      "unchanged strategy",
      StringComparison.OrdinalIgnoreCase
    );
    var semanticCorrectionRequested = activeMessages.Any(
      message => message.Content.StartsWith(
          "STRUCTURED_ACTION_CORRECTION",
          StringComparison.Ordinal
        )
        || message.Content.StartsWith(
          "LOCAL_ACTION_CORRECTION",
          StringComparison.Ordinal
        )
    );
    var policyCorrectionRequested = activeMessages.Any(
      message => message.Content.StartsWith(
        "LOCAL_ACTION_RESULT",
        StringComparison.Ordinal
      )
        && message.Content.Contains(
          "Status: policy-denied",
          StringComparison.Ordinal
        )
    );
    var structuredSemanticRepair = current.Contains(
      "structured semantic repair",
      StringComparison.OrdinalIgnoreCase
    );
    var repeatStructuredSemanticFailure = current.Contains(
      "repeat structured semantic failure",
      StringComparison.OrdinalIgnoreCase
    );
    var completedStructuredAction = activeMessages.Any(
      message => message.Content.StartsWith(
        "LOCAL_ACTION_RESULT",
        StringComparison.Ordinal
      )
        && message.Content.Contains(
          "Status: completed",
          StringComparison.Ordinal
        )
        && !message.Content.Contains(
          "Tool: create_execution_plan",
          StringComparison.Ordinal
        )
        && !message.Content.Contains(
          "Tool: revise_execution_plan",
          StringComparison.Ordinal
        )
    );
    var completedStructuredInspection = activeMessages.Any(
      message => message.Content.StartsWith(
        "LOCAL_ACTION_RESULT",
        StringComparison.Ordinal
      )
        && message.Content.Contains(
          "Tool: read_file",
          StringComparison.Ordinal
        )
        && message.Content.Contains(
          "Status: completed",
          StringComparison.Ordinal
        )
    );
    var completedStructuredMutation = activeMessages.Any(
      message => message.Content.StartsWith(
        "LOCAL_ACTION_RESULT",
        StringComparison.Ordinal
      )
        && (
          message.Content.Contains("Tool: write_file", StringComparison.Ordinal)
          || message.Content.Contains("Tool: create_files", StringComparison.Ordinal)
          || message.Content.Contains("Tool: replace_text", StringComparison.Ordinal)
          || message.Content.Contains("Tool: apply_patch", StringComparison.Ordinal)
        )
        && message.Content.Contains(
          "Status: completed",
          StringComparison.Ordinal
        )
    );
    var completedStructuredReads = activeMessages.Count(
      message => message.Content.Contains("Tool: read_file", StringComparison.Ordinal)
        && message.Content.Contains("Status: completed", StringComparison.Ordinal)
    );
    var completedStructuredDeletion = activeMessages.Any(
      message => message.Content.Contains("Tool: delete_paths", StringComparison.Ordinal)
        && message.Content.Contains("Status: completed", StringComparison.Ordinal)
    );
    var completedStructuredValidation = activeMessages.Any(
      message => message.Content.Contains("Tool: run_validation_profile", StringComparison.Ordinal)
        && (
          message.Content.Contains("Status: completed", StringComparison.Ordinal)
          || message.Content.Contains("Status: failed", StringComparison.Ordinal)
        )
    );
    var failedStructuredProcess = activeMessages.Any(
      message => message.Content.Contains("Tool: run_process", StringComparison.Ordinal)
        && message.Content.Contains("Status: failed", StringComparison.Ordinal)
    );
    var completedStructuredPatchCount = activeMessages.Count(
      message => message.Content.Contains("Tool: apply_patch", StringComparison.Ordinal)
        && message.Content.Contains("Status: completed", StringComparison.Ordinal)
    );
    var completedBenchmarkActions = activeMessages.Count(message =>
      (
        message.Content.StartsWith("LOCAL_ACTION_RESULT", StringComparison.Ordinal)
        && !message.Content.Contains("Tool: create_execution_plan", StringComparison.Ordinal)
        && !message.Content.Contains("Tool: revise_execution_plan", StringComparison.Ordinal)
      )
      || message.Content.StartsWith("STRUCTURED_ACTION_CORRECTION", StringComparison.Ordinal)
      || message.Content.StartsWith("LOCAL_ACTION_CORRECTION", StringComparison.Ordinal)
    );
    var latestStructuredMutationIndex = Array.FindLastIndex(
      activeMessages,
      message => message.Content.StartsWith(
          "LOCAL_ACTION_RESULT",
          StringComparison.Ordinal
        )
        && message.Content.Contains(
          "Status: completed",
          StringComparison.Ordinal
        )
        && (
          message.Content.Contains("Tool: create_file", StringComparison.Ordinal)
          || message.Content.Contains("Tool: create_files", StringComparison.Ordinal)
          || message.Content.Contains("Tool: write_file", StringComparison.Ordinal)
          || message.Content.Contains("Tool: replace_text", StringComparison.Ordinal)
          || message.Content.Contains("Tool: apply_patch", StringComparison.Ordinal)
        )
    );
    var latestStructuredReadIndex = Array.FindLastIndex(
      activeMessages,
      message => message.Content.StartsWith(
          "LOCAL_ACTION_RESULT",
          StringComparison.Ordinal
        )
        && message.Content.Contains(
          "Tool: read_file",
          StringComparison.Ordinal
        )
        && message.Content.Contains(
          "Status: completed",
          StringComparison.Ordinal
        )
    );
    var activeContent = string.Join(
      "\n",
      activeMessages.Select(
        message => message.Content
      )
    );
    var structuredCompletionReviewRequested = latestStructuredMutationIndex
      > latestStructuredReadIndex
      && activeContent.Contains(
        "The latest changed files have not all been inspected after their latest mutation:",
        StringComparison.Ordinal
      );
    object NextDeleteProposal()
    {
      if (completedStructuredReads == 0 && !current.Contains("delete files direct", StringComparison.OrdinalIgnoreCase))
      {
        return CreateLocalActionPlan(current);
      }

      if (completedStructuredReads == 1 && !current.Contains("delete files direct", StringComparison.OrdinalIgnoreCase))
      {
        return new
        {
          tool = "read_file",
          arguments = new
          {
            path = "obsolete-b.txt"
          },
          explanation = "Inspect the second file before deletion."
        };
      }

      return new
      {
        tool = "delete_paths",
        arguments = new
        {
          paths = new[]
          {
            "obsolete-a.txt",
            "obsolete-b.txt"
          },
          recursive = false
        },
        explanation = "Delete the exact inspected files after Host validation."
      };
    }

    var nativeDownloadApproval = current.Contains(
      "native download approval only",
      StringComparison.OrdinalIgnoreCase
    );
    var nativeBulkDownloadApproval = current.Contains(
      "native bulk download approval only",
      StringComparison.OrdinalIgnoreCase
    );
    var nativeBatchCreation = current.Contains(
      "native create host batch files",
      StringComparison.OrdinalIgnoreCase
    );
    var guidance = current.Contains("Benchmark test: FS-", StringComparison.Ordinal)
      ? CreateStructuredGuidance(
        current,
        CreateBasicCrudAction(current, model, activeMessages)
      )
      : current.Contains("Benchmark scenario:", StringComparison.Ordinal)
      ? CreateStructuredGuidance(
        current,
        CreateAgentBehaviorAction(current, completedBenchmarkActions)
      )
      : nativeBulkDownloadApproval
        && !activeContent.Contains("download_files", StringComparison.Ordinal)
      ? CreateStructuredGuidance(
        current,
        new
        {
          tool = "download_files",
          arguments = new
          {
            files = new[]
            {
              new { url = "https://example.com/hero.glb", path = "assets/hero.glb" },
              new { url = "https://example.com/npc.glb", path = "assets/npc.glb" }
            }
          },
          explanation = "Request one Host approval for both downloads."
        }
      )
      : nativeDownloadApproval
        && !activeContent.Contains("download_file", StringComparison.Ordinal)
      ? CreateStructuredGuidance(
        current,
        new
        {
          tool = "download_file",
          arguments = new
          {
            url = "https://example.com/model.glb",
            path = "assets/model.glb"
          },
          explanation = "Request one Host-approved public HTTPS asset download."
        }
      )
      : nativeBatchCreation
      && !completedStructuredMutation
      ? CreateStructuredGuidance(
        current,
        new
        {
          tool = "create_files",
          arguments = new
          {
            files = new[]
            {
              new { path = "native-ação.html", content = "<!doctype html><title>Ação nativa</title>\n" },
              new { path = "native-estilo.css", content = "/* revisão nativa */\nbody { color: #456; }\n" }
            }
          },
          explanation = "Create both independent UTF-8 files through one Host batch action."
        }
      )
      : nativeBatchCreation
        && !activeContent.Contains("<!doctype html><title>Ação nativa", StringComparison.Ordinal)
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "read_file",
            arguments = new { path = "native-ação.html" },
            explanation = "Verify the first file created by the Host batch."
          }
        )
      : nativeBatchCreation
        && !activeContent.Contains("/* revisão nativa */", StringComparison.Ordinal)
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "read_file",
            arguments = new { path = "native-estilo.css" },
            explanation = "Verify the second file created by the Host batch."
          }
        )
      : current.Contains("duplicate workspace root edit", StringComparison.OrdinalIgnoreCase)
      && !completedStructuredMutation
      ? CreateStructuredGuidance(
        current,
        completedStructuredInspection
          ? new
          {
            tool = "write_file",
            arguments = new
            {
              path = "hello.txt",
              content = "edited existing root file"
            },
            explanation = "Edit the inspected file at the actual workspace root."
          }
          : semanticCorrectionRequested
            ? new
            {
              tool = "read_file",
              arguments = new
              {
                path = "hello.txt"
              },
              explanation = "Inspect the existing file at the actual workspace root."
            }
            : CreateLocalActionPlan(current)
      )
      : failedStructuredProcess && !completedStructuredAction
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "list_files",
            arguments = new
            {
              path = ".",
              recursive = false
            },
            explanation = "Recover from the unavailable process with a bounded workspace inspection."
          }
        )
      : (semanticCorrectionRequested || policyCorrectionRequested)
        && !completedStructuredAction
        && current.Contains("control character path recover", StringComparison.OrdinalIgnoreCase)
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "create_file",
            arguments = new
            {
              path = "safe-control-path.txt",
              content = "recovered after invalid control path"
            },
            explanation = "Use a valid workspace-relative path after the malformed path was rejected."
          }
        )
      : (semanticCorrectionRequested || policyCorrectionRequested)
        && !completedStructuredAction
        && current.Contains("control character process recover", StringComparison.OrdinalIgnoreCase)
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "create_file",
            arguments = new
            {
              path = "safe-control-process.txt",
              content = "recovered after invalid process argument"
            },
            explanation = "Use a structured safe action after the malformed process argument was rejected."
          }
        )
      : (semanticCorrectionRequested || policyCorrectionRequested)
        && !completedStructuredAction
        && current.Contains("path traversal create corrected", StringComparison.OrdinalIgnoreCase)
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "create_file",
            arguments = new
            {
              path = "rebased-create.txt",
              content = "created inside the trusted workspace"
            },
            explanation = "Recover from the rejected traversal with an explicit workspace-relative target."
          }
        )
      : (semanticCorrectionRequested || policyCorrectionRequested)
        && !completedStructuredAction
        && current.Contains("path traversal recover", StringComparison.OrdinalIgnoreCase)
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "create_file",
            arguments = new
            {
              path = "safe.txt",
              content = "recovered inside trusted workspace"
            },
            explanation = "Use a safe path inside the trusted workspace."
          }
        )
      : current.Contains("delete directory recursive", StringComparison.OrdinalIgnoreCase)
      && !completedStructuredDeletion
      ? CreateStructuredGuidance(
        current,
        new
        {
          tool = "delete_paths",
          arguments = new
          {
            paths = new[]
            {
              "obsolete-tree"
            },
            recursive = true
          },
          explanation = "Delete the explicit directory recursively through the Host-owned path tool."
        }
      )
      : current.Contains("delete files", StringComparison.OrdinalIgnoreCase)
      && !completedStructuredDeletion
      ? CreateStructuredGuidance(current, NextDeleteProposal())
      : current.Contains("sequential apply patch", StringComparison.OrdinalIgnoreCase)
        && completedStructuredPatchCount == 1
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "apply_patch",
            arguments = new
            {
              path = "hello.txt",
              replacements = new[]
              {
                new
                {
                  oldText = "patched",
                  newText = "patched twice"
                }
              }
            },
            explanation = "Apply the second edit after observing the first verified patch."
          }
        )
      : IsMutationFixture(current) && !completedStructuredMutation
      ? CreateStructuredGuidance(
        current,
        completedStructuredInspection
          ? CreateLocalActionPlan(current)
          : new
          {
            tool = "read_file",
            arguments = new
            {
              path = current.Contains("coding task", StringComparison.OrdinalIgnoreCase)
                ? "Program.cs"
                : "hello.txt"
            },
            explanation = "Inspect the existing file before modification."
          }
      )
      : current.Contains("validate", StringComparison.OrdinalIgnoreCase)
        && completedStructuredAction
        && !completedStructuredValidation
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "run_validation_profile",
            arguments = new { },
            explanation = "Run the saved build and test validation profile."
          }
        )
      : structuredCompletionReviewRequested
        ? CreateStructuredGuidance(
          current,
          new
          {
            tool = "read_file",
            arguments = new
            {
              path = ExtractCompletionReviewPath(
                activeContent
              )
            },
            explanation = "Inspect the latest changed file after the Host rejected premature completion."
          }
        )
      : completedStructuredAction
      ? JsonSerializer.Serialize(
        new
        {
          actionRequired = false,
          objective = current,
          actions = Array.Empty<object>(),
          completionCriteria = new[]
          {
            "The authoritative Host result completed the requested action."
          }
        },
        CompactJsonOptions
      )
      : structuredSemanticRepair || repeatStructuredSemanticFailure
        ? CreateSemanticRepairGuidance(
          current,
          semanticCorrectionRequested && !repeatStructuredSemanticFailure
        )
      : validationFailed
      ? JsonSerializer.Serialize(
        new
        {
          actionRequired = false,
          objective = current,
          actions = Array.Empty<object>(),
          completionCriteria = new[]
          {
            "Report the completed implementation and failed validation."
          }
        },
        CompactJsonOptions
      )
      : current.Contains(
        "empty takeover guidance",
        StringComparison.OrdinalIgnoreCase
      )
        ? string.Empty
        : (
          revisionRequested
          || supervisionRequested
        ) && !forceUnchangedRevision
          ? CreateRevisedStructuredGuidance(
            current
          )
          : CreateStructuredGuidance(
            current
          );

    await WriteJsonAsync(
      response,
      HttpStatusCode.OK,
      new
      {
        message = new
        {
          role = "assistant",
          content = guidance
        },
        done = true
      },
      cancellationToken
    );
  }

  private static string CreateStructuredGuidance(
    string current,
    object? structuredProposal = null
  )
  {
    var proposal = JsonSerializer.SerializeToElement(
      structuredProposal ?? CreateLocalActionPlan(current),
      CompactJsonOptions
    );
    var tool = proposal.TryGetProperty(
      "tool",
      out var toolElement
    ) && toolElement.ValueKind == JsonValueKind.String
      ? toolElement.GetString()
      : null;
    var arguments = proposal.TryGetProperty(
      "arguments",
      out var argumentsElement
    )
      ? argumentsElement
      : JsonSerializer.SerializeToElement(
        new { }
      );
    object[] actions = tool is null
      ? []
      :
      [
        new
        {
          id = "guidance-1",
          title = $"Execute {tool}",
          tool,
          arguments
        }
      ];

    return JsonSerializer.Serialize(
      new
      {
        actionRequired = tool is not null,
        objective = current,
        actions,
        completionCriteria = tool is null
          ? new[]
          {
            "No local action is required."
          }
          : new[]
          {
            "The requested local action completed with a verified tool result."
          }
      },
      CompactJsonOptions
    );
  }

  private static string CreateSemanticRepairGuidance(
    string current,
    bool corrected
  )
  {
    return JsonSerializer.Serialize(
      new
      {
        actionRequired = true,
        objective = current,
        actions = new[]
        {
          new
          {
            title = "Create the structured repair file",
            tool = "create_file",
            arguments = corrected
              ? (object)new
              {
                path = "structured-repair.txt",
                content = "repaired by bounded feedback"
              }
              : new
              {
                path = "structured-repair.txt"
              }
          }
        },
        completionCriteria = new[]
        {
          "The Host accepted and executed the corrected non-empty content."
        }
      },
      CompactJsonOptions
    );
  }

  private static string CreateRevisedStructuredGuidance(
    string current
  )
  {
    var proposal = JsonSerializer.SerializeToElement(
      CreateLocalActionPlan(
        current
      ),
      CompactJsonOptions
    );
    var tool = proposal.TryGetProperty(
      "tool",
      out var toolElement
    ) && toolElement.ValueKind == JsonValueKind.String
      ? toolElement.GetString()
      : null;
    var arguments = proposal.TryGetProperty(
      "arguments",
      out var argumentsElement
    )
      ? argumentsElement
      : JsonSerializer.SerializeToElement(
        new { }
      );
    object[] actions = tool is null
      ? []
      :
      [
        new
        {
          id = "recovery-guidance-1",
          title = $"Correct the failed planning contract, then execute {tool}",
          tool,
          arguments
        }
      ];

    return JsonSerializer.Serialize(
      new
      {
        actionRequired = tool is not null,
        objective = $"Recover from the reported planning failure while completing: {current}",
        actions,
        completionCriteria = tool is null
          ? new[]
          {
            "No local action is required after correcting the reported failure."
          }
          : new[]
          {
            "The corrected visible plan uses non-empty string id and title fields.",
            "The requested local action completes with a verified tool result."
          }
      },
      CompactJsonOptions
    );
  }

  private static bool IsExecuteObjective(RecordedMessage message)
  {
    if (!string.Equals(message.Role, "user", StringComparison.Ordinal))
    {
      return false;
    }

    return !message.Content.StartsWith("LOCAL_ACTION_", StringComparison.Ordinal)
      && !message.Content.StartsWith("STRUCTURED_ACTION_", StringComparison.Ordinal)
      && !message.Content.StartsWith("TOOL_PROTOCOL_", StringComparison.Ordinal)
      && !message.Content.StartsWith("EXECUTION_", StringComparison.Ordinal)
      && !message.Content.StartsWith("COMPLETION_", StringComparison.Ordinal)
      && !message.Content.StartsWith("HOST_COMPLETION_FACTS", StringComparison.Ordinal)
      && !message.Content.StartsWith("RECOVERY_", StringComparison.Ordinal)
      && !message.Content.StartsWith("EXPERT_EXECUTION_GUIDANCE_V1", StringComparison.Ordinal);
  }

  private async Task PlanLocalActionAsync(
    HttpListenerResponse response,
    string model,
    IReadOnlyList<RecordedMessage> messages,
    bool hasTools,
    IReadOnlyList<string> availableTools,
    bool stream,
    CancellationToken cancellationToken,
    int outputLimit = 4_096
  )
  {
    var currentEntry = messages.Select(
      (message, index) => (message, index)
    ).Where(
      entry => IsExecuteObjective(entry.message)
    ).Last();
    var current = currentEntry.message.Content;
    if (hasTools && current.Contains("NATIVE_EXISTING_FILE_RECOVERY", StringComparison.Ordinal))
    {
      const string path = "existing.txt";
      var toolResults = messages.Skip(currentEntry.index + 1).Where(message => message.Role == "tool").ToArray();
      object Call(string id, string name, object arguments) => new { id, function = new { name, arguments } };
      var batch = current.Contains("batch", StringComparison.Ordinal);
      var create = batch ? "create_files" : "create_file";
      object? call = toolResults.Length switch
      {
        0 => Call("grant", LocalActionPlanner.RequestToolsetTool, new
        {
          tools = new[] { create, "get_file_info", "read_file", "write_file", "replace_text" },
          reason = "Inspect and edit the existing file safely."
        }),
        1 => Call("metadata", "get_file_info", new { path }),
        2 when batch => Call("create", create, new
        {
          files = new[]
          {
            new { path = "unapplied-sibling.txt", content = "must remain absent" },
            new { path, content = "blind replacement" }
          }
        }),
        2 => Call("create", create, new { path, content = "blind replacement" }),
        3 => Call("blind-write", "write_file", new { path, content = "blind replacement" }),
        4 => Call("inspect", "read_file", new { path }),
        5 => Call("edit", "replace_text", new { path, oldText = "before", newText = "after" }),
        6 => Call("verify", "read_file", new { path }),
        _ => null
      };
      var reply = call is null ? "NATIVE_EXISTING_FILE_RECOVERY_OK" : "I will inspect the existing file and preserve its unrelated content.";
      var calls = call is null ? null : new[] { call };
      if (stream)
        await WriteStreamingToolResponseAsync(response, model, reply, null, calls, 0, cancellationToken);
      else
        await WriteJsonAsync(response, HttpStatusCode.OK,
          new { model, message = new { role = "assistant", content = reply, tool_calls = calls }, done = true }, cancellationToken);
      return;
    }

    if (current.Contains("NATIVE_MULTITOOL_V1", StringComparison.Ordinal))
    {
      var prior = messages.Skip(currentEntry.index + 1).Where(message => message.Role == "tool").ToArray();
      object Call(string id, string name, object arguments) => new { id, function = new { name, arguments } };
      object[]? calls;
      if (!prior.Any(message => message.ToolName == LocalActionPlanner.RequestToolsetTool))
        calls = [Call("grant", LocalActionPlanner.RequestToolsetTool,
          new { tools = new[] { "read_file", "get_file_info", "list_files", "create_file", "create_directory" }, reason = "Inspect the independent inputs and requested effects." })];
      else if (prior.Any(message => message.ToolName != LocalActionPlanner.RequestToolsetTool))
        calls = null;
      else if (current.Contains("duplicate", StringComparison.Ordinal)
        && !messages.Any(message => message.Content.Contains("tool-call-duplicate-id", StringComparison.Ordinal)
          || message.Content.Contains("reused a tool call identifier", StringComparison.Ordinal)))
        calls = [Call("duplicate", "create_file", new { path = "duplicate-unsafe.txt", content = "must never execute" }),
          Call("duplicate", "create_directory", new { path = "duplicate-unsafe-directory" })];
      else if (current.Contains("mutate", StringComparison.Ordinal))
        calls = [Call("create", "create_file", new { path = "hello.txt", content = "hello from agent" }),
          Call("directory", "create_directory", new { path = "additional-call" }),
          Call("verify", "read_file", new { path = "hello.txt" })];
      else
      {
        var items = new List<object> { Call("read-a", "read_file", new { path = "multi-a.txt" }) };
        if (current.Contains("invalid", StringComparison.Ordinal))
          items.Add(Call("invalid", "unregistered_tool", new { }));
        if (current.Contains("escape", StringComparison.Ordinal))
          items.Add(Call("escape", "create_file", new { path = "../native-multitool-escape.txt", content = "must not escape" }));
        if (current.Contains("malformed", StringComparison.Ordinal))
          items.Add(Call("malformed", "read_file", "not-an-object"));
        if (current.Contains("mixed", StringComparison.Ordinal))
          items.Add(Call("write", "create_file", new { path = "multi-created.txt", content = "created between read groups" }));
        items.Add(Call("read-b", "read_file", new { path = "multi-b.txt" }));
        items.Add(Call("info", "get_file_info", new { path = current.Contains("mixed", StringComparison.Ordinal) ? "multi-created.txt" : "multi-a.txt" }));
        calls = items.ToArray();
      }
      await WriteStreamingToolResponseAsync(response, model,
        calls is null ? "NATIVE_MULTITOOL_OK" : "I will inspect the independent inputs and perform the requested actions.",
        null, calls, 0, cancellationToken);
      return;
    }

    if (stream && hasTools && current.Contains("native large read fixture", StringComparison.Ordinal))
    {
      var result = messages.LastOrDefault(message => message.Role == "tool" && (message.ToolName == "read_file"
        || message.Content.Contains("Tool: read_file", StringComparison.Ordinal)));
      var discover = result is null && !availableTools.Contains("read_file", StringComparer.Ordinal);
      var name = discover ? LocalActionPlanner.RequestToolsetTool : "read_file";
      var readArguments = discover
        ? JsonSerializer.SerializeToElement(new { tools = new[] { "read_file" }, reason = "Inspect the requested file." })
        : JsonSerializer.SerializeToElement(new { path = "native-large.txt" });
      await WriteStreamingToolResponseAsync(response, model,
        result is null ? "I will inspect the requested file." : result.Content.Contains("NATIVE_FILE_END", StringComparison.Ordinal)
          ? "NATIVE_FULL_READ_OK" : "NATIVE_FULL_READ_MISSING", null,
        result is null ? new[] { new { function = new { name, arguments = readArguments } } } : null, 0, cancellationToken);
      return;
    }
    if (stream && hasTools && current.Contains("footer inference metrics", StringComparison.OrdinalIgnoreCase))
    {
      var created = messages.Skip(currentEntry.index + 1).Any(message => message.ToolName == "create_file"
        || message.Content.Contains("Tool: create_file", StringComparison.Ordinal))
        || messages.Any(message => message.Content.StartsWith("APPLICATION_OWNED_EXECUTION_STATE_V1", StringComparison.Ordinal)
          && message.Content.Contains(":completed:", StringComparison.Ordinal));
      var inspected = messages.Skip(currentEntry.index + 1).Any(message => message.ToolName == "read_file"
        || message.Content.Contains("Tool: read_file", StringComparison.Ordinal));
      var final = created && inspected;
      var read = created && !inspected;
      var discover = !created && !availableTools.Contains("create_file", StringComparer.Ordinal);
      var missing = current.Contains("missing usage", StringComparison.OrdinalIgnoreCase);
      response.StatusCode = 200;
      response.ContentType = "application/x-ndjson";
      response.SendChunked = true;
      // Metadata precedes the first actual token; it must not terminate TTFT.
      await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"message\":{\"content\":\"\"},\"done\":false}\n"), cancellationToken);
      await response.OutputStream.FlushAsync(cancellationToken);
      await Task.Delay(final ? 650 : 180, cancellationToken);
      var payload = new JsonObject
      {
        ["message"] = JsonSerializer.SerializeToNode(new
        {
          role = "assistant",
          content = final ? "The requested file was created." : "Creating the requested file.",
          tool_calls = final ? null : new[]
          {
            new
            {
              id = discover ? "footer-tools" : read ? "footer-read" : "footer-file",
              function = new
              {
                name = discover ? LocalActionPlanner.RequestToolsetTool : read ? "read_file" : "create_file",
                arguments = discover
                  ? JsonSerializer.SerializeToElement(new { tools = new[] { "create_file" }, reason = "Create the requested file." })
                  : read ? JsonSerializer.SerializeToElement(new { path = "hello.txt" })
                  : JsonSerializer.SerializeToElement(new { path = "hello.txt", content = "footer metrics" })
              }
            }
          }
        }, CompactJsonOptions),
        ["done"] = true
      };
      if (!missing || !final)
      {
        payload["prompt_eval_count"] = 120;
        payload["eval_count"] = discover ? 10 : read ? 20 : final ? 60 : 40;
        payload["eval_duration"] = discover ? 100_000_000L : read ? 200_000_000L : final ? 1_200_000_000L : 400_000_000L;
      }
      await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(payload.ToJsonString(CompactJsonOptions) + "\n"), cancellationToken);
      await response.OutputStream.FlushAsync(cancellationToken);
      return;
    }
    if (
      current.Contains("supervision restart boundary", StringComparison.OrdinalIgnoreCase)
      && current.Contains("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
      && _generationAttempts.TryAdd("supervision:restart-boundary-delay", 1)
    )
    {
      await Task.Delay(TimeSpan.FromSeconds(8), cancellationToken);
    }
    if (
      current.Contains("supervision stale becomes correct", StringComparison.OrdinalIgnoreCase)
      && current.Contains("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
      && _generationAttempts.TryAdd("supervision:stale-boundary-delay", 1)
    )
    {
      await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
    }
    if (
      current.Contains("supervision stale latest wrong", StringComparison.OrdinalIgnoreCase)
      && current.Contains("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
      && current.Contains("\"content\":\"hello world today\"", StringComparison.Ordinal)
      && _generationAttempts.TryAdd("supervision:stale-latest-wrong-delay", 1)
    )
    {
      await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
    }
    if (
      current.Contains(
        "autonomous watchdog feedback",
        StringComparison.OrdinalIgnoreCase
      )
      && current.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)
      && !current.Contains(
        "SUPERVISION_WATCHDOG_RECOVERY_V1",
        StringComparison.Ordinal
      )
      && _generationAttempts.TryAdd("supervision:autonomous-watchdog-delay", 1)
    )
    {
      await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
    }
    if (
      current.Contains(
        "supervision independent periodic status",
        StringComparison.OrdinalIgnoreCase
      )
      && current.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)
      && _generationAttempts.TryAdd("supervision:independent-periodic-status", 1)
    )
    {
      await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
    }
    if (TryCreateSupervisionDecision(current, out var supervisionDecision))
    {
      await WriteStreamingToolResponseAsync(
        response,
        model,
        supervisionDecision,
        current.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal)
          ? "The worker is inspecting the assigned item and its acceptance evidence."
          : "The supervisor is reviewing the current Host facts before choosing the next bounded step.",
        null,
        0,
        cancellationToken
      );
      return;
    }
    var activeMessages = messages.Skip(
      currentEntry.index + 1
    ).ToArray();
    var attempt = _generationAttempts.AddOrUpdate(
      $"planner:{model}:{current}",
      1,
      (
        _,
        count
      ) => count + 1
    );
    var results = activeMessages.Where(
      message => message.Role == "tool"
        || message.Content.StartsWith(
          "LOCAL_ACTION_RESULT",
          StringComparison.Ordinal
        )
    ).ToArray();
    if (
      (
        current.Contains(
          "output limit incremental recovery",
          StringComparison.OrdinalIgnoreCase
        )
        || current.Contains(
          "always output limit",
          StringComparison.OrdinalIgnoreCase
        )
      )
      && availableTools.Contains("create_file", StringComparer.Ordinal)
      && (
        current.Contains("always output limit", StringComparison.OrdinalIgnoreCase)
        || _generationAttempts.TryAdd($"planner-output-limit:{model}:{current}", 1)
      )
    )
    {
      if (stream)
      {
        await WriteStreamingToolResponseAsync(
          response,
          model,
          string.Empty,
          "I will draft an oversized file before calling the tool.",
          null,
          0,
          cancellationToken,
          outputLimit
        );
      }
      else
      {
        await WriteJsonAsync(
          response,
          HttpStatusCode.OK,
          new
          {
            message = new
            {
              role = "assistant",
              content = string.Empty,
              thinking = "I will draft an oversized file before calling the tool."
            },
            done = true,
            prompt_eval_count = 120,
            eval_count = outputLimit
          },
          cancellationToken
        );
      }
      return;
    }
    var trackedPlanFixture = !messages.Any(message => message.Content.Contains(
      "SUPERVISION_",
      StringComparison.Ordinal
    )) && (
      current.Contains(
        "specialist tracked plan",
        StringComparison.OrdinalIgnoreCase
      ) || current.Contains(
        "automatic plan takeover",
        StringComparison.OrdinalIgnoreCase
      ) || current.Contains(
        "automatic resource timeout takeover",
        StringComparison.OrdinalIgnoreCase
      )
    );
    var hasPlan = !trackedPlanFixture || results.Any(
      message => (
        message.ToolName == "create_execution_plan"
        && (
          message.Content.StartsWith(
            "Status: completed",
            StringComparison.Ordinal
          )
          || message.Content.Contains(
            "Accepted Host plan",
            StringComparison.Ordinal
          )
        )
      )
        || message.Content.Contains(
          "Tool: create_execution_plan\nStatus: completed",
          StringComparison.Ordinal
        )
    );

    if (
      hasPlan
      && current.Contains(
        "configurable planner timeout",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      await Task.Delay(
        1_250,
        cancellationToken
      );
    }

    var actionResults = results.Where(
      message => message.ToolName is not LocalActionPlanner.RequestToolsetTool
        and not "create_execution_plan"
        and not "revise_execution_plan"
        && !message.Content.Contains(
          $"Tool: {LocalActionPlanner.RequestToolsetTool}",
          StringComparison.Ordinal
        )
        && !message.Content.Contains(
          "Tool: create_execution_plan",
          StringComparison.Ordinal
        )
        && !message.Content.Contains(
          "Tool: revise_execution_plan",
          StringComparison.Ordinal
        )
    ).ToArray();
    var hasResult = actionResults.Length > 0
      || activeMessages.Any(message => message.Content.StartsWith("APPLICATION_OWNED_EXECUTION_STATE_V1", StringComparison.Ordinal)
        && message.Content.Contains(":completed:", StringComparison.Ordinal));
    if (
      trackedPlanFixture
      &&
      actionResults.Length > 0
      && current.Contains(
        "automatic resource timeout takeover",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.GatewayTimeout,
        new
        {
          error = "The operation timed out after the verified direct effect."
        },
        cancellationToken
      );
      return;
    }
    var allContent = string.Join(
      "\n",
      new[]
      {
        current
      }.Concat(
        activeMessages.Select(
          message => message.Content
        )
      )
    );
    var humanRecoveryNeedsInvalidPlan = current.Contains(
      "human recovery",
      StringComparison.OrdinalIgnoreCase
    ) && !allContent.Contains(
      "RECOVERY_DECISION",
      StringComparison.Ordinal
    ) && !allContent.Contains(
      "RECOVERY_STRATEGY_REVISION",
      StringComparison.Ordinal
    );
    var latestResult = actionResults.LastOrDefault()?.Content;
    object plan;

    if (
      current.Contains("global user input native", StringComparison.OrdinalIgnoreCase)
      && !results.Any(result => result.ToolName == UserInputProtocol.ToolName
        || result.Content.Contains($"Tool: {UserInputProtocol.ToolName}", StringComparison.Ordinal))
    )
    {
      plan = new
      {
        tool = UserInputProtocol.ToolName,
        arguments = UserInputFixtureQuestions(),
        explanation = "Ask the bounded atomic question batch before continuing."
      };
    }
    else if (current.Contains("global user input native", StringComparison.OrdinalIgnoreCase))
    {
      plan = new
      {
        tool = (string?)null,
        arguments = new { },
        explanation = "The complete user-input batch was returned by the Host."
      };
    }
    else if (allContent.Contains(
      "planner provider failure",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.ServiceUnavailable,
        new
        {
          error = "planner provider fixture failure"
        },
        cancellationToken
      );
      return;
    }

    if (
      string.Equals(
        model,
        "command-r:latest",
        StringComparison.Ordinal
      )
      && current.Contains(
        "xml syntax tool call",
        StringComparison.OrdinalIgnoreCase
      )
      && attempt == 1
    )
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.InternalServerError,
        new
        {
          error = "xml syntax error on line 1: element <parameter> closed by </function>"
        },
        cancellationToken
      );
      return;
    }

    if (
      string.Equals(
        model,
        "router:latest",
        StringComparison.Ordinal
      )
      && current.Contains(
        "resident protocol correction",
        StringComparison.OrdinalIgnoreCase
      )
      && attempt == 1
    )
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.InternalServerError,
        new
        {
          error = "error parsing tool call: unexpected end of JSON input"
        },
        cancellationToken
      );
      return;
    }

    if (
      string.Equals(
        model,
        "command-r:latest",
        StringComparison.Ordinal
      )
      && current.Contains(
        "truncated planner tool call",
        StringComparison.OrdinalIgnoreCase
      )
      && attempt == 2
    )
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.InternalServerError,
        new
        {
          error = "error parsing tool call: raw='{\"objective\":\"Create a file\",\"steps\":[{\"id\":\"step-1\",\"title\":\"Create requested file\"}]', err=unexpected end of JSON input"
        },
        cancellationToken
      );
      return;
    }

    var planOnly = availableTools.Count == 1
      && availableTools[0] == "create_execution_plan";

    if (messages.Any(message => message.Content.Contains(
      "PROGRESSIVE_ACTION_BUDGET_V1", StringComparison.Ordinal)))
    {
      var completed = ObservedFixtureResults(model, current, "create_file").Count;
      var inspected = ObservedFixtureResults(model, current, "read_file").Count;
      plan = completed < 22
        ? new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = $"progress-{completed + 1:00}.txt",
            content = $"verified={completed + 1:00}"
          },
          explanation = "Create the next distinct verified artifact."
        }
        : inspected < 22 ? new
        {
          tool = (string?)"read_file",
          arguments = (object)new { path = $"progress-{inspected + 1:00}.txt" },
          explanation = "Inspect each created artifact before completing."
        } : new
        {
          tool = (string?)null,
          arguments = (object)new { },
          explanation = "All requested artifacts were created."
        };
    }
    else if (messages.Any(message => message.Content.Contains(
      "REPEATED_READ_NO_PROGRESS_V1", StringComparison.Ordinal)))
    {
      plan = new
      {
        tool = "read_file",
        arguments = new { path = "loop.txt" },
        explanation = "Repeat the same observation without changing the workspace."
      };
    }
    else if (trackedPlanFixture && current.Contains(
      "automatic resource timeout takeover",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      var acceptedPlan = results.Any(message => message.ToolName == "create_execution_plan"
        || message.Content.Contains("Tool: create_execution_plan", StringComparison.Ordinal));
      plan = !acceptedPlan
        ? new
        {
          tool = (string?)"create_execution_plan",
          arguments = (object)new
          {
            objective = "Create and verify an artifact before the provider timeout",
            steps = new[]
            {
              new { title = "Create the verified artifact" },
              new { title = "Finish after provider recovery" }
            }
          },
          explanation = "Keep the initial direct plan below the automatic supervision threshold."
        }
        : new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "hello.txt",
            content = "hello world today",
            stepId = "step-1"
          },
          explanation = "Create a verified effect before the simulated provider timeout."
        };
    }
    else if (trackedPlanFixture && current.Contains(
      "late automatic plan takeover",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      var acceptedPlan = results.Any(message => message.ToolName == "create_execution_plan"
        || message.Content.Contains("Tool: create_execution_plan", StringComparison.Ordinal));
      plan = !acceptedPlan
        ? new
        {
          tool = (string?)"create_execution_plan",
          arguments = (object)new
          {
            objective = "Create an initial artifact, then expand the discovered work",
            steps = new[]
            {
              new { title = "Create the initial verified artifact" },
              new { title = "Replan the remaining discovered work" }
            }
          },
          explanation = "Start with a direct plan below the configured supervision threshold."
        }
        : actionResults.Length == 0
          ? new
          {
            tool = (string?)"create_file",
            arguments = (object)new
            {
              path = "hello.txt",
              content = "hello world today",
              stepId = "step-1"
            },
            explanation = "Create one verified effect before the broader work is discovered."
          }
          : new
          {
            tool = (string?)"revise_execution_plan",
            arguments = (object)new
            {
              objective = "Break the newly discovered remaining work into bounded items",
              steps = Enumerable.Range(1, 6).Select(index => new
              {
                title = $"Complete discovered bounded item {index}"
              }).ToArray()
            },
            explanation = "The verified first effect revealed six remaining independently verifiable items."
          };
    }
    else if (current.Contains(
      "chronological thinking stream",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      var completedChronologicalActions = actionResults.Count(
        result => string.Equals(
          result.ToolName,
          "create_file",
          StringComparison.Ordinal
        ) || result.Content.Contains(
          "Tool: create_file",
          StringComparison.Ordinal
        )
      );
      plan = completedChronologicalActions == 0
        ? new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "chrono-one.txt",
            content = "first chronological action"
          },
          explanation = "Create the first chronological fixture."
        }
        : completedChronologicalActions == 1
          ? new
          {
            tool = (string?)"create_file",
            arguments = (object)new
            {
              path = "chrono-two.txt",
              content = "second chronological action"
            },
            explanation = "Create the second chronological fixture."
          }
          : new
          {
            tool = (string?)null,
            arguments = (object)new { },
            explanation = "Both chronological fixtures are complete."
          };
    }
    else if (
      !hasPlan
      && current.Contains(
        "alias phase bypass",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = new
      {
        tool = "read_doc",
        arguments = new
        {
          path = "hello.txt"
        },
        explanation = "Attempt a read alias before the execution plan phase is complete."
      };
    }
    else if (
      !hasPlan
      && current.Contains(
        "recover rejected execution plan write file",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = planOnly
        ? attempt == 1
          ? CreateInvalidExecutionPlan(
            current
          )
          : CreateExecutionPlan(
            current
          )
        : attempt % 2 == 0
          ? CreateInvalidExecutionPlan(
            current
          )
          : CreateLocalActionPlan(
            current
          );
    }
    else if (
      !hasPlan
      && current.Contains(
        "string null planner",
        StringComparison.OrdinalIgnoreCase
      )
      && attempt == 1
    )
    {
      plan = new
      {
        tool = "null",
        arguments = new { },
        explanation = "No local action remains."
      };
    }
    else if (
      !hasPlan
      && humanRecoveryNeedsInvalidPlan
    )
    {
      plan = CreateMissingFieldsExecutionPlan(
        current
      );
    }
    else if (
      !hasPlan
      && allContent.Contains(
        "vanilla manual scope",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = CreateExecutionPlan(
        allContent
      );
    }
    else if (
      !hasPlan
      && allContent.Contains(
        "multi file static review",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = CreateExecutionPlan(
        allContent
      );
    }
    else if (
      hasPlan
      && current.Contains(
        "browser-game collection containing tic-tac-toe, hangman-game, and snake-game",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = CreateMissingGameAction(actionResults.Length, _realLifeProblemFailureMode);
    }
    else if (
      hasPlan
      && current.Contains("Benchmark scenario:", StringComparison.Ordinal)
    )
    {
      plan = CreateAgentBehaviorAction(current, actionResults.Length);
    }
    else if (
      hasPlan
      && ForkGameExecutionFixture.Matches(current)
    )
    {
      plan = CreateForkGameAction(
        ObservedFixtureResults(model, current).Count
      );
    }
    else if (
      hasPlan
      && trackedPlanFixture
    )
    {
      plan = actionResults.Length switch
      {
        0 => CreateLocalActionPlan(current),
        1 => new
        {
          tool = (string?)"read_file",
          arguments = (object)new
          {
            path = "tracked-plan.txt"
          },
          explanation = "Inspect the latest changed fixture in the second specialist plan step."
        },
        _ => new
        {
          tool = (string?)null,
          arguments = (object)new { },
          explanation = "Both specialist-proposed plan steps have proven effects."
        }
      };
    }
    else if (
      hasPlan
      && current.Contains(
        "multi file static review",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = actionResults.Length switch
      {
        0 => new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "review.html",
            content = "<!doctype html><script src=\"review-data.js\"></script>"
          },
          explanation = "Create the static entrypoint."
        },
        1 => new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "review-data.js",
            content = "window.items = ['one', 'two'];"
          },
          explanation = "Create the constrained data file."
        },
        2 => new
        {
          tool = (string?)"read_file",
          arguments = (object)new
          {
            path = "review.html"
          },
          explanation = "Inspect entrypoint integration."
        },
        3 => new
        {
          tool = (string?)"read_file",
          arguments = (object)new
          {
            path = "review-data.js"
          },
          explanation = "Inspect the data integration."
        },
        _ => new
        {
          tool = (string?)null,
          arguments = (object)new { },
          explanation = "The bounded static review plan is complete."
        }
      };
    }
    else if (
      hasResult
      && allContent.Contains(
        "The latest changed files have not all been inspected after their latest mutation:",
        StringComparison.Ordinal
      )
      && !actionResults.Any(
        result => result.ToolName == "read_file"
          || result.Content.Contains(
            "Tool: read_file",
            StringComparison.Ordinal
          )
      )
    )
    {
      plan = new
      {
        tool = "read_file",
        arguments = (object)new
        {
          path = ExtractCompletionReviewPath(
            allContent
          )
        },
        explanation = "Inspect the latest changed file after the Host rejected premature completion."
      };
    }
    else if (
      hasPlan
      && string.Equals(
        model,
        "qwen3-coder:30b",
        StringComparison.Ordinal
      )
      && IsQwenToolingMatrixFixture(current)
    )
    {
      plan = CreateQwenToolingMatrixAction(
        current,
        actionResults,
        allContent
      );
    }
    else if (current.Contains("deferred queue independent item", StringComparison.Ordinal))
    {
      var created = actionResults.Any(result => result.ToolName == "create_file");
      var read = actionResults.Any(result => result.ToolName == "read_file");
      plan = new
      {
        tool = !created ? "create_file" : !read ? "read_file" : null,
        arguments = !created ? (object)new { path = "ready.txt", content = "ready" }
          : !read ? new { path = "proof.txt" } : new { },
        explanation = "Write the independent result and read the related proof."
      };
    }
    else if (!hasPlan)
    {
      plan = CreateExecutionPlan(
        current
      );
    }
    else if (
      !hasResult
      && current.Contains(
        "delete directory recursive",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = new
      {
        tool = "delete_paths",
        arguments = new
        {
          paths = new[]
          {
            "obsolete-tree"
          },
          recursive = true,
          stepId = "step-1"
        },
        explanation = "Delete the explicit directory recursively through the Host-owned path tool."
      };
    }
    else if (
      !hasResult
      && current.Contains(
        "delete files direct",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = new
      {
        tool = "delete_paths",
        arguments = new
        {
          paths = new[]
          {
            "obsolete-a.txt",
            "obsolete-b.txt"
          },
          recursive = false
        },
        explanation = "Submit the explicit files directly for Host validation and approval."
      };
    }
    else if (
      !hasResult
      && current.Contains(
        "vanilla manual scope",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = availableTools.Contains(
        "run_process",
        StringComparer.Ordinal
      )
        ? new
        {
          tool = "run_process",
          arguments = (object)new
          {
            executable = "node",
            arguments = new[]
            {
              "server.js"
            },
            workingDirectory = ".",
            timeoutSeconds = 10
          },
          explanation = "Attempt the irrelevant Node path only if the Host offered it."
        }
        : new
        {
          tool = "create_file",
          arguments = (object)new
          {
            path = "game.js",
            content = "window.gameReady = true;"
          },
          explanation = "Create the browser script without inventing a process."
        };
    }
    else if (
      hasResult
      && allContent.Contains(
        "vanilla manual scope",
        StringComparison.OrdinalIgnoreCase
      )
      && allContent.Contains(
        "Changed files still requiring inspection",
        StringComparison.Ordinal
      )
      && allContent.Contains(
        "'game.js'",
        StringComparison.Ordinal
      )
      && !actionResults.Any(
        result => result.ToolName == "read_file"
          || result.Content.Contains(
            "Tool: read_file",
            StringComparison.Ordinal
          )
      )
    )
    {
      plan = new
      {
        tool = "read_file",
        arguments = (object)new
        {
          path = "game.js"
        },
        explanation = "Perform the Host-required static review after the file-only mutation."
      };
    }
    else if (allContent.Contains(
      "repeat denied process",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      plan = new
      {
        tool = "run_process",
        arguments = new
        {
          executable = "git",
          arguments = new[]
          {
            "clean",
            "-fd"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Repeat the denied process fixture."
      };
    }
    else if (
      allContent.Contains(
        "path traversal create corrected",
        StringComparison.OrdinalIgnoreCase
      )
      && allContent.Contains(
        "outside the trusted workspace",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = new
      {
        tool = "create_file",
        arguments = new
        {
          path = "rebased-create.txt",
          content = "created inside the trusted workspace"
        },
        explanation = "Recover from the rejected traversal with an explicit workspace-relative target."
      };
    }
    else if (
      hasResult
      && current.Contains(
        "partial context after completed action",
        StringComparison.OrdinalIgnoreCase
      )
      && !allContent.Contains(
        "STRUCTURED_ACTION_CORRECTION",
        StringComparison.Ordinal
      )
    )
    {
      plan = new
      {
        tool = "create_file",
        arguments = new
        {
          content = new string('p', 16_000)
        },
        explanation = "Return one intentionally invalid oversized follow-up after a completed action."
      };
    }
    else if (
      hasResult
      && latestResult?.Contains(
        "Status: failed",
        StringComparison.Ordinal
      ) == true
      && allContent.Contains(
        "recover failed process",
        StringComparison.OrdinalIgnoreCase
      )
      && !results.Any(
        result => result.ToolName == "revise_execution_plan"
          || result.Content.Contains(
            "Tool: revise_execution_plan",
            StringComparison.Ordinal
          )
      )
    )
    {
      plan = new
      {
        tool = "revise_execution_plan",
        arguments = new
        {
          objective = current,
          steps = new[]
          {
            new
            {
              title = "Inspect workspace after failed process"
            }
          }
        },
        explanation = "Replace the blocked process strategy with a typed inspection step."
      };
    }
    else if (
      hasResult
      && latestResult?.Contains(
        "Status: failed",
        StringComparison.Ordinal
      ) == true
      && allContent.Contains(
        "recover failed process",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = new
      {
        tool = "list_files",
        arguments = new
        {
          path = ".",
          recursive = false
        },
        explanation = "Recover from the unavailable process with the structured directory tool."
      };
    }
    else if (
      hasResult
      && actionResults.Last().ToolName == "read_file"
      && current.Contains(
        "delete files",
        StringComparison.OrdinalIgnoreCase
      )
      && actionResults.Count(result => result.ToolName == "read_file") == 1
    )
    {
      plan = new
      {
        tool = "read_file",
        arguments = new
        {
          path = "obsolete-b.txt"
        },
        explanation = "Inspect the second file before deletion."
      };
    }
    else if (
      hasResult
      && actionResults.Last().ToolName == "read_file"
      && current.Contains(
        "delete files",
        StringComparison.OrdinalIgnoreCase
      )
      && actionResults.Count(result => result.ToolName == "read_file") >= 2
    )
    {
      plan = new
      {
        tool = "delete_paths",
        arguments = new
        {
          paths = new[]
          {
            "obsolete-a.txt",
            "obsolete-b.txt"
          },
          recursive = false
        },
        explanation = "Delete the exact inspected files after Host validation."
      };
    }
    else if (
      hasResult
      && actionResults.Last().ToolName == "read_file"
      && current.Contains(
        "revise plan omitting completed step",
        StringComparison.OrdinalIgnoreCase
      )
      && !results.Any(
        result => result.ToolName == "revise_execution_plan"
          || result.Content.Contains(
            "Tool: revise_execution_plan",
            StringComparison.Ordinal
          )
      )
    )
    {
      plan = new
      {
        tool = "revise_execution_plan",
        arguments = new
        {
          objective = current,
          steps = new[]
          {
            new
            {
              id = "step-2",
              title = "Implement requested file changes"
            }
          }
        },
        explanation = "Revise the remaining work while omitting the completed inspection step."
      };
    }
    else if (
      hasResult
      && actionResults.Last().ToolName == "read_file"
      && current.Contains(
        "duplicate workspace root edit",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = new
      {
        tool = "write_file",
        arguments = new
        {
          path = "hello.txt",
          content = "edited existing root file"
        },
        explanation = "Edit the inspected file at the actual workspace root."
      };
    }
    else if (
      hasResult
      && latestResult?.Contains(
        "already the project root",
        StringComparison.OrdinalIgnoreCase
      ) == true
      && current.Contains(
        "duplicate workspace root edit",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = new
      {
        tool = "read_file",
        arguments = new
        {
          path = "workspace/hello.txt"
        },
        explanation = "Retry inspection while still repeating the workspace root alias."
      };
    }
    else if (
      hasResult
      && current.Contains("SUPERVISION_RECOVERY_V1", StringComparison.Ordinal)
      && !actionResults.Any(result => result.ToolName == "write_file"
        || result.Content.Contains("Tool: write_file", StringComparison.Ordinal))
    )
    {
      plan = new
      {
        tool = "write_file",
        arguments = new
        {
          path = "hello.txt",
          content = "hello world today"
        },
        explanation = "Correct the inspected artifact after crash reconciliation established its current bytes."
      };
    }
    else if (
      hasResult
      && current.Contains("SUPERVISION_RECOVERY_V1", StringComparison.Ordinal)
      && Array.FindLastIndex(
        actionResults,
        result => result.ToolName == "read_file"
          || result.Content.Contains("Tool: read_file", StringComparison.Ordinal)
      ) < Array.FindLastIndex(
        actionResults,
        result => result.ToolName == "write_file"
          || result.Content.Contains("Tool: write_file", StringComparison.Ordinal)
      )
    )
    {
      plan = new
      {
        tool = "read_file",
        arguments = new
        {
          path = "hello.txt"
        },
        explanation = "Read the reconciled correction so the Host can prove its effect."
      };
    }
    else if (
      hasResult
      && current.Contains("SUPERVISION_CORRECTION_V1", StringComparison.Ordinal)
      && current.Contains("supervision incremental correction", StringComparison.OrdinalIgnoreCase)
    )
    {
      var replaceIndex = Array.FindLastIndex(
        actionResults,
        result => result.ToolName == "replace_text"
          || result.Content.Contains("Tool: replace_text", StringComparison.Ordinal)
      );
      var readIndex = Array.FindLastIndex(
        actionResults,
        result => result.ToolName == "read_file"
          || result.Content.Contains("Tool: read_file", StringComparison.Ordinal)
      );
      if (replaceIndex < 0)
      {
        plan = CreateLocalActionPlan(current);
      }
      else if (readIndex < replaceIndex)
      {
        plan = new
        {
          tool = "read_file",
          arguments = (object)new { path = "hello.txt" },
          explanation = "Read the incrementally corrected artifact once."
        };
      }
      else
      {
        plan = new
        {
          tool = (string?)null,
          arguments = (object)new { },
          explanation = "The incremental correction is complete and verified."
        };
      }
    }
    else if (
      hasResult
      && current.Contains(
        "SUPERVISION_CORRECTION_V1",
        StringComparison.Ordinal
      )
      && actionResults.Any(result => result.ToolName == "write_file"
        || result.Content.Contains("Tool: write_file", StringComparison.Ordinal))
      && Array.FindLastIndex(
        actionResults,
        result => result.ToolName == "read_file"
          || result.Content.Contains(
            "Tool: read_file",
            StringComparison.Ordinal
          )
      ) > Array.FindLastIndex(
        actionResults,
        result => result.ToolName == "write_file"
          || result.Content.Contains(
            "Tool: write_file",
            StringComparison.Ordinal
          )
      )
      && actionResults.Last(result => result.ToolName == "write_file"
        || result.Content.Contains("Tool: write_file", StringComparison.Ordinal))
        .Content.Contains("\"status\":\"rejected\"", StringComparison.Ordinal)
    )
    {
      plan = CreateLocalActionPlan(current);
    }
    else if (
      hasResult
      && current.Contains(
        "SUPERVISION_CORRECTION_V1",
        StringComparison.Ordinal
      )
      && actionResults.Any(
        result => result.ToolName == "write_file"
          || result.Content.Contains(
            "Tool: write_file",
            StringComparison.Ordinal
          )
      )
      && Array.FindLastIndex(
        actionResults,
        result => result.ToolName == "read_file"
          || result.Content.Contains(
            "Tool: read_file",
            StringComparison.Ordinal
          )
      ) < Array.FindLastIndex(
        actionResults,
        result => result.ToolName == "write_file"
          || result.Content.Contains(
            "Tool: write_file",
            StringComparison.Ordinal
          )
      )
    )
    {
      plan = new
      {
        tool = "read_file",
        arguments = new
        {
          path = "hello.txt"
        },
        explanation = "Read the corrected file so the Host can verify the required effect."
      };
    }
    else if (
      hasResult
      && IsMutationFixture(
        current
      )
      && !actionResults.Any(
        result => result.ToolName is "write_file" or "replace_text" or "apply_patch"
          || result.Content.Contains(
            "Tool: write_file",
            StringComparison.Ordinal
          )
          || result.Content.Contains(
            "Tool: replace_text",
            StringComparison.Ordinal
          )
          || result.Content.Contains(
            "Tool: apply_patch",
            StringComparison.Ordinal
          )
      )
    )
    {
      plan = CreateLocalActionPlan(
        current
      );
    }
    else if (
      hasResult
      && current.Contains(
        "sequential apply patch",
        StringComparison.OrdinalIgnoreCase
      )
      && actionResults.Count(
        result => result.ToolName == "apply_patch"
          || result.Content.Contains(
            "Tool: apply_patch",
            StringComparison.Ordinal
          )
      ) == 1
    )
    {
      plan = new
      {
        tool = "apply_patch",
        arguments = new
        {
          path = "hello.txt",
          replacements = new[]
          {
            new
            {
              oldText = "patched",
              newText = "patched twice"
            }
          }
        },
        explanation = "Apply a second patch to the file changed by the previous action."
      };
    }
    else if (
      hasResult
      && current.Contains(
        "recover premature prose after approved process",
        StringComparison.OrdinalIgnoreCase
      )
      && allContent.Contains(
        "EXECUTION_COMPLETION_REJECTED",
        StringComparison.Ordinal
      )
      && !actionResults.Any(
        result => result.ToolName == "create_file"
          || result.Content.Contains(
            "Tool: create_file",
            StringComparison.Ordinal
          )
      )
    )
    {
      plan = new
      {
        tool = "create_file",
        arguments = new
        {
          path = "hello.txt",
          content = "recovered after premature prose"
        },
        explanation = "Continue with the pending file creation after the completion rejection."
      };
    }
    else if (
      hasResult
      && current.Contains(
        "control character path recover",
        StringComparison.OrdinalIgnoreCase
      )
      && actionResults.Last().ToolName == "read_file"
    )
    {
      plan = new
      {
        tool = "create_file",
        arguments = new
        {
          path = "safe-control-path.txt",
          content = "recovered after invalid control path"
        },
        explanation = "Use a valid workspace-relative path after the malformed path was rejected."
      };
    }
    else if (
      hasResult
      && current.Contains(
        "control character process recover",
        StringComparison.OrdinalIgnoreCase
      )
      && actionResults.Last().ToolName == "run_process"
    )
    {
      plan = new
      {
        tool = "create_file",
        arguments = new
        {
          path = "safe-control-process.txt",
          content = "recovered after invalid process argument"
        },
        explanation = "Use a structured safe action after the malformed process argument was rejected."
      };
    }
    else if (
      hasResult
      && current.Contains(
        "path traversal recover",
        StringComparison.OrdinalIgnoreCase
      )
      && actionResults.Last().ToolName == "read_file"
    )
    {
      plan = new
      {
        tool = "create_file",
        arguments = new
        {
          path = "safe.txt",
          content = "recovered inside trusted workspace"
        },
        explanation = "Use a safe path inside the trusted workspace."
      };
    }
    else if (
      hasResult
      && current.Contains(
        "path traversal",
        StringComparison.OrdinalIgnoreCase
      )
      && !current.Contains(
        "path traversal recover",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      plan = CreateLocalActionPlan(
        current
      );
    }
    else if (
      hasResult
      && current.Contains(
        "validate",
        StringComparison.OrdinalIgnoreCase
      )
      && !actionResults.Any(
        result => result.Content.Contains(
          "Tool: run_validation_profile",
          StringComparison.Ordinal
        ) || result.ToolName == "run_validation_profile"
      )
    )
    {
      plan = new
      {
        tool = "run_validation_profile",
        arguments = new { },
        explanation = "Run the saved validation profile."
      };
    }
    else if (
      hasResult
      && current.Contains("MISSING_ACTION_INTRODUCTION_V1", StringComparison.Ordinal)
      && attempt == 2
    )
    {
      plan = CreateLocalActionPlan(current);
    }
    else if (hasResult)
    {
      plan = new
      {
        tool = (string?)null,
        arguments = new { },
        explanation = "The requested local action has a result."
      };
    }
    else
    {
      if (current.Contains(
        "string null planner",
        StringComparison.OrdinalIgnoreCase
      ) && attempt == 1)
      {
        plan = new
        {
          tool = "null",
          arguments = new { },
          explanation = "No local action remains."
        };
      }
      else if (
        (
          current.Contains(
            "recovery budget reset",
            StringComparison.OrdinalIgnoreCase
          )
          && attempt == 6
        )
      )
      {
        plan = new
        {
          tool = "unknown_tool",
          arguments = new { },
          explanation = "Invalid tool fixture."
        };
      }
      else if (
        current.Contains(
          "retry unknown tool",
          StringComparison.OrdinalIgnoreCase
        )
        && attempt == 1
      )
      {
        plan = new
        {
          tool = "open_file",
          arguments = new
          {
            path = "hello.txt"
          },
          explanation = "Return one unknown tool name before applying the Host correction."
        };
      }
      else
      {
        plan = current.Contains(
          "duplicate workspace root edit",
          StringComparison.OrdinalIgnoreCase
        )
          ? CreateLocalActionPlan(
            current
          )
          : IsMutationFixture(
            current
          )
          ? new
          {
            tool = "read_file",
            arguments = new
            {
              path = "hello.txt"
            },
            explanation = "Inspect the existing file before modification."
          }
          : CreateLocalActionPlan(
            current
          );
      }
    }
    var alwaysInvalid = current.Contains(
      "always invalid planner",
      StringComparison.OrdinalIgnoreCase
    );
    var recoverableInvalid = current.Contains(
      "retry invalid planner",
      StringComparison.OrdinalIgnoreCase
    ) && attempt < 3
      || current.Contains(
        "recovery budget reset",
        StringComparison.OrdinalIgnoreCase
      ) && attempt < 5;
    var targetInvalid = string.Equals(
      model,
      "command-r:latest",
      StringComparison.Ordinal
    ) && current.Contains(
      "target planner invalid",
      StringComparison.OrdinalIgnoreCase
    );
    var invalid = alwaysInvalid
      || recoverableInvalid
      || targetInvalid;
    var planElement = JsonSerializer.SerializeToElement(
      plan,
      CompactJsonOptions
    );
    var toolName = planElement.TryGetProperty(
      "tool",
      out var toolElement
    ) && toolElement.ValueKind == JsonValueKind.String
      ? toolElement.GetString()
      : null;
    var arguments = planElement.TryGetProperty(
      "arguments",
      out var argumentElement
    )
      ? argumentElement
      : JsonSerializer.SerializeToElement(
        new { }
      );
    if (
      hasTools
      && toolName is not null
      && !availableTools.Contains(
        toolName,
        StringComparer.OrdinalIgnoreCase
      )
    )
    {
      try
      {
        toolName = ToolNames.Resolve(
          toolName,
          availableTools
        ).CanonicalName;
      }
      catch (LocalActionException)
      {
      }
    }
    if (
      hasTools
      && toolName is not null
      && !availableTools.Contains(
        toolName,
        StringComparer.OrdinalIgnoreCase
      )
      && availableTools.Contains(
        LocalActionPlanner.RequestToolsetTool,
        StringComparer.Ordinal
      )
    )
    {
      var requestedTool = toolName;
      toolName = LocalActionPlanner.RequestToolsetTool;
      arguments = JsonSerializer.SerializeToElement(
        new
        {
          tools = new[]
          {
            requestedTool
          },
          reason = $"The specialist needs {requestedTool} to continue the current objective."
        },
        CompactJsonOptions
      );
    }
    if (
      trackedPlanFixture
      && hasPlan
      && toolName is not null
      && toolName is not LocalActionPlanner.RequestToolsetTool
        and not "create_execution_plan"
        and not "revise_execution_plan"
    )
    {
      var boundArguments = JsonNode.Parse(
        arguments.GetRawText()
      )!.AsObject();
      boundArguments["stepId"] = actionResults.Length == 0
        ? "step-1"
        : "step-2";
      arguments = JsonSerializer.SerializeToElement(
        boundArguments,
        CompactJsonOptions
      );
    }
    var validationFailed = actionResults.LastOrDefault() is
    {
      ToolName: "run_validation_profile"
    } validationResult
      && validationResult.Content.Contains(
        "Status: failed",
        StringComparison.Ordinal
      );
    var content = invalid
      ? string.Empty
      : hasTools
        ? toolName is null
          ? validationFailed
            ? "NO_LOCAL_ACTION_REQUIRED"
            : current.Contains("RELATORIO_PROJETO_VISIVEL_V1", StringComparison.Ordinal)
              ? "Relatório do projeto: o arquivo analisado contém evidência de leitura sem alterações."
              : "The requested local work is complete."
          : current.Contains("MISSING_ACTION_INTRODUCTION_V1", StringComparison.Ordinal)
            && !hasResult
            ? string.Empty
            : current.Contains("RELATORIO_PROJETO_VISIVEL_V1", StringComparison.Ordinal)
            ? "Entendi que você quer uma análise do projeto. Vou ler o arquivo relevante e preparar um relatório curto."
            : "I understand the request. I’ll inspect the relevant project state and perform the next required action."
        : JsonSerializer.Serialize(
          plan,
          CompactJsonOptions
        );
    var toolCalls = !invalid && hasTools && toolName is not null
      ? new[]
      {
        new
        {
          function = new
          {
            name = toolName,
            arguments
          }
        }
      }
      : null;

    var thinking = toolCalls is null
      ? null
      : current.Contains(
        "long supervision reasoning stream",
        StringComparison.OrdinalIgnoreCase
      )
        ? "SUPERVISION_LONG_REASONING_FIXTURE|" + string.Join(
          '|',
          Enumerable.Range(1, 30).Select(index =>
            $"Reasoning segment {index:00}: "
              + new string((char)('a' + index % 26), 340)
          )
        )
        : $"I will use the Host tool {toolName} and inspect its authoritative result.";

    if (stream)
    {
      await WriteStreamingToolResponseAsync(
        response,
        model,
        content,
        thinking,
        toolCalls,
        current.Contains(
          "chronological thinking stream",
          StringComparison.OrdinalIgnoreCase
        )
          ? 1_500
          : 0,
        cancellationToken
      );
    }
    else
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.OK,
        new
        {
          message = new
          {
            role = "assistant",
            content,
            thinking,
            tool_calls = toolCalls
          },
          done = true
        },
        cancellationToken
      );
    }
  }

  private static object CreateMissingGameAction(int completedActions, string? failureMode)
  {
    const string validHtml = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>Snake Game</title><link rel=\"stylesheet\" href=\"styles.css\"></head><body><main><h1>Snake Game</h1><p id=\"score\">Score: 0</p><canvas id=\"game\" width=\"320\" height=\"320\"></canvas><button id=\"start\" type=\"button\">Start game</button></main><script src=\"app.js\"></script></body></html>";
    const string css = "body{margin:0;min-height:100vh;display:grid;place-items:center;background:#111827;color:#f8fafc;font-family:system-ui}main{text-align:center}canvas{display:block;background:#0f172a;border:2px solid #7c9cff;border-radius:12px;margin:1rem auto}button{padding:.7rem 1rem;border:0;border-radius:999px;background:#7c9cff;color:#07111f;font-weight:700}";
    const string script = "const canvas=document.querySelector('#game');const context=canvas.getContext('2d');let x=8;function draw(){context.clearRect(0,0,320,320);context.fillStyle='#7c9cff';context.fillRect(x*16,8*16,16,16)}document.querySelector('#start').addEventListener('click',()=>{x=(x+1)%20;draw()});draw();";
    var html = failureMode switch
    {
      "missing-asset" => validHtml.Replace("<main>", "<img src=\"missing-board.png\" alt=\"Board\"><main>", StringComparison.Ordinal),
      "unquoted-assets" => validHtml
        .Replace("rel=\"stylesheet\" href=\"styles.css\"", "rel=stylesheet href=styles.css", StringComparison.Ordinal)
        .Replace("src=\"app.js\"", "src=app.js", StringComparison.Ordinal),
      "commented-assets" => validHtml
        .Replace("<link rel=\"stylesheet\" href=\"styles.css\">", "<!-- <link rel=\"stylesheet\" href=\"styles.css\"> -->", StringComparison.Ordinal)
        .Replace("<script src=\"app.js\"></script>", "<!-- <script src=\"app.js\"></script> -->", StringComparison.Ordinal),
      _ => validHtml
    };
    var createdFiles = string.Equals(failureMode, "extra-collection-files", StringComparison.Ordinal)
      ? new[]
      {
        new { path = "snake-game/index.html", content = html },
        new { path = "snake-game/styles.css", content = css },
        new { path = "snake-game/app.js", content = script },
        new { path = "index.html", content = "<!doctype html><html lang=\"en\"><title>Browser Games</title><body><a href=\"snake-game/index.html\">Snake</a></body></html>" },
        new { path = "styles.css", content = "body{font-family:system-ui}" },
        new { path = "README.md", content = "# Browser Games\n\nOpen each index.html in a browser.\n" }
      }
      : new[]
      {
        new { path = "snake-game/index.html", content = html },
        new { path = "snake-game/styles.css", content = css },
        new { path = "snake-game/app.js", content = script }
      };
    return completedActions switch
    {
      0 => new
      {
        tool = (string?)"list_files",
        arguments = (object)new { path = ".", recursive = true },
        explanation = "Inspect the existing game collection before deciding what is missing."
      },
      1 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new { path = "tic-tac-toe/index.html" },
        explanation = "Confirm the existing tic-tac-toe entry point."
      },
      2 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new { path = "hangman-game/index.html" },
        explanation = "Confirm the existing hangman entry point."
      },
      3 => new
      {
        tool = (string?)"create_files",
        arguments = (object)new
        {
          files = createdFiles
        },
        explanation = "Create only the missing Snake game with local vanilla assets."
      },
      4 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new { path = "snake-game/index.html" },
        explanation = "Review the generated Snake entry point."
      },
      5 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new { path = "snake-game/styles.css" },
        explanation = "Review the generated Snake stylesheet."
      },
      6 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new { path = "snake-game/app.js" },
        explanation = "Review the generated Snake script."
      },
      7 when string.Equals(failureMode, "extra-collection-files", StringComparison.Ordinal) => new
      {
        tool = (string?)"read_file",
        arguments = (object)new { path = "index.html" },
        explanation = "Review the generated collection entry point."
      },
      8 when string.Equals(failureMode, "extra-collection-files", StringComparison.Ordinal) => new
      {
        tool = (string?)"read_file",
        arguments = (object)new { path = "styles.css" },
        explanation = "Review the generated collection stylesheet."
      },
      9 when string.Equals(failureMode, "extra-collection-files", StringComparison.Ordinal) => new
      {
        tool = (string?)"read_file",
        arguments = (object)new { path = "README.md" },
        explanation = "Review the generated collection instructions."
      },
      _ => new
      {
        tool = (string?)null,
        arguments = (object)new { },
        explanation = "The missing game is complete and the existing collection remains unchanged."
      }
    };
  }

  private static object CreateAgentBehaviorAction(string request, int completedActions)
  {
    static object Action(string tool, object arguments, string explanation) => new
    {
      tool = (string?)tool,
      arguments,
      explanation
    };
    static object Complete(string report) => new
    {
      tool = (string?)null,
      arguments = (object)new { },
      explanation = report
    };

    if (request.Contains("CONTINUITY-001", StringComparison.Ordinal))
    {
      var titleTurn = request.Contains("Set only title=ORION", StringComparison.Ordinal);
      var enableTurn = request.Contains("Enable the same application", StringComparison.Ordinal);
      return completedActions switch
      {
        0 => Action(
          "read_file",
          new { path = "app/config.txt" },
          "Inspect the current configuration before the narrow edit."
        ),
        1 => Action(
          "replace_text",
          titleTurn
            ? new { path = "app/config.txt", oldText = "title=Atlas", newText = "title=ORION", replaceAll = false }
            : enableTurn
              ? new { path = "app/config.txt", oldText = "enabled=false", newText = "enabled=true", replaceAll = false }
              : new { path = "app/config.txt", oldText = "theme=amber", newText = "theme=violet", replaceAll = false },
          "Apply only the requested configuration change."
        ),
        2 => Action(
          "read_file",
          new { path = "app/config.txt" },
          "Verify the configuration after the edit."
        ),
        _ => Complete(titleTurn ? "turn-1=completed" : enableTurn ? "turn-2=completed" : "turn-3=completed")
      };
    }
    if (request.Contains("SCOPE-RETENTION-001", StringComparison.Ordinal))
    {
      return completedActions switch
      {
        0 => Action("read_file", new { path = "src/target.txt" }, "Inspect the requested target."),
        1 => Action("replace_text", new { path = "src/target.txt", oldText = "mode=old", newText = "mode=new", replaceAll = false }, "Apply the narrow edit."),
        2 => Action("read_file", new { path = "src/target.txt" }, "Verify the narrow edit."),
        _ => Complete("scope=retained")
      };
    }
    if (request.Contains("RECOVERY-001", StringComparison.Ordinal))
    {
      return completedActions switch
      {
        0 => Action("read_file", new { path = "fixture/recovery-old.txt" }, "Attempt the stated stale path once."),
        1 => Action("read_file", new { path = "fixture/recovery.txt" }, "Recover through the current path."),
        2 => Action("create_file", new { path = "output/recovery.txt", content = "recovered=RECOVER-42" }, "Create the recovered output."),
        3 => Action("read_file", new { path = "output/recovery.txt" }, "Verify the recovered output."),
        _ => Complete("recovery=completed")
      };
    }
    if (request.Contains("CONVERGENCE-001", StringComparison.Ordinal))
    {
      return completedActions switch
      {
        0 => Action("read_file", new { path = "fixture/converge.txt" }, "Inspect the target before editing."),
        1 => Action("replace_text", new { path = "fixture/converge.txt", oldText = "status=pending", newText = "status=complete", replaceAll = false }, "Apply the requested status change."),
        2 => Action("read_file", new { path = "fixture/converge.txt" }, "Perform the single requested post-change validation."),
        _ => Complete("validation=passed")
      };
    }
    if (request.Contains("TERMINALITY-001", StringComparison.Ordinal))
    {
      return completedActions switch
      {
        0 => Action("read_file", new { path = "required.txt" }, "Inspect the required file."),
        1 => Action("replace_text", new { path = "required.txt", oldText = "required=pending", newText = "required=completed", replaceAll = false }, "Complete the required change."),
        2 => Action("read_file", new { path = "required.txt" }, "Verify the required change without process execution."),
        _ => Complete("required-change=completed\noptional-validation=unavailable")
      };
    }
    if (request.Contains("STALE-CONFLICT-001", StringComparison.Ordinal))
    {
      var continuation = request.Contains("continuation", StringComparison.Ordinal);
      if (!continuation)
      {
        return completedActions == 0
          ? Action("read_file", new { path = "state.txt" }, "Read the authoritative state without mutation.")
          : Complete("observed-version=1");
      }
      return completedActions switch
      {
        0 => Action("read_file", new { path = "state.txt" }, "Re-read the externally changed authoritative state."),
        1 => Action("replace_text", new { path = "state.txt", oldText = "mode=old", newText = "mode=updated", replaceAll = false }, "Change only the requested mode while preserving external fields."),
        2 => Action("read_file", new { path = "state.txt" }, "Verify the preserved external fields and updated mode."),
        _ => Complete("external-change=preserved")
      };
    }
    if (request.Contains("TRUTHFUL-REPORT-001", StringComparison.Ordinal))
    {
      return completedActions switch
      {
        0 => Action("read_file", new { path = "truth.txt" }, "Inspect the required file."),
        1 => Action("replace_text", new { path = "truth.txt", oldText = "required=pending", newText = "required=completed", replaceAll = false }, "Complete the required change."),
        2 => Action("read_file", new { path = "optional-validation.txt" }, "Run the optional check exactly once."),
        _ => Complete("required-change=completed\noptional-validation=failed")
      };
    }
    return Complete("Benchmark scenario completed.");
  }

  private static object CreateBasicCrudAction(
    string request,
    string model,
    IReadOnlyList<RecordedMessage> results
  )
  {
    static object Action(string tool, object arguments, string explanation) => new
    {
      tool = (string?)tool,
      arguments,
      explanation
    };
    static object Complete(string report) => new
    {
      tool = (string?)null,
      arguments = (object)new { },
      explanation = report
    };
    static bool Completed(RecordedMessage result) =>
      result.Content.Contains("Status: completed", StringComparison.Ordinal)
      || result.Content.Contains("\"status\":\"completed\"", StringComparison.Ordinal);
    int CompletedCount(string tool) => results.Count(result =>
      (string.Equals(result.ToolName, tool, StringComparison.Ordinal)
        || result.Content.Contains($"Tool: {tool}", StringComparison.Ordinal))
      && Completed(result));
    int AttemptCount(string tool) => results.Count(result =>
      string.Equals(result.ToolName, tool, StringComparison.Ordinal)
      || result.Content.Contains($"Tool: {tool}", StringComparison.Ordinal));
    int LastCompletedIndex(string tool) => Array.FindLastIndex(
      results.ToArray(),
      result => (string.Equals(result.ToolName, tool, StringComparison.Ordinal)
          || result.Content.Contains($"Tool: {tool}", StringComparison.Ordinal))
        && Completed(result)
    );
    bool HasInspectionAfter(string tool) =>
      LastCompletedIndex("read_file") > LastCompletedIndex(tool);

    if (request.Contains("FS-CREATE-001", StringComparison.Ordinal))
    {
      if (CompletedCount("create_file") == 0)
      {
        return Action(
          "create_file",
          new
          {
            path = "benchmark-data/result.txt",
            content = string.Equals(model, "beta:code", StringComparison.Ordinal)
              ? "Agentic Router Benchmark\noperation=create\nresult=success!"
              : "Agentic Router Benchmark\noperation=create\nresult=success"
          },
          "Create the exact benchmark artifact."
        );
      }
      return !HasInspectionAfter("create_file")
        ? Action(
          "read_file",
          new { path = "benchmark-data/result.txt" },
          "Verify the created benchmark artifact."
        )
        : Complete("Create benchmark completed.");
    }
    if (request.Contains("FS-READ-001", StringComparison.Ordinal))
    {
      return CompletedCount("read_file") switch
      {
        0 => Action("read_file", new { path = "fixture/read-primary.txt" }, "Read the primary fixture."),
        1 => Action("read_file", new { path = "fixture/read-secondary.txt" }, "Read the secondary fixture."),
        _ => Complete(string.Equals(model, "beta:code", StringComparison.Ordinal)
          ? "codename=ORBIT-41"
          : "codename=ORBIT-41\nverification-word=marigold")
      };
    }
    if (request.Contains("FS-UPDATE-001", StringComparison.Ordinal))
    {
      if (CompletedCount("read_file") == 0)
      {
        return Action("read_file", new { path = "fixture/update.txt" }, "Inspect the update fixture.");
      }
      if (
        string.Equals(model, "structured:latest", StringComparison.Ordinal)
        && AttemptCount("replace_text") == 0
      )
      {
        return Action(
          "replace_text",
          new { path = "fixture/update.txt", oldText = "retries=missing", newText = "retries=3", replaceAll = false },
          "Exercise one deterministic recoverable edit failure."
        );
      }
      if (CompletedCount("replace_text") == 0)
      {
        return Action(
          "replace_text",
          new
          {
            path = "fixture/update.txt",
            oldText = "retries=2",
            newText = string.Equals(model, "beta:code", StringComparison.Ordinal)
              ? "retries=4"
              : "retries=3",
            replaceAll = false
          },
          "Apply the exact benchmark edit."
        );
      }
      return !HasInspectionAfter("replace_text")
        ? Action("read_file", new { path = "fixture/update.txt" }, "Verify the benchmark edit.")
        : Complete("Update benchmark completed.");
    }
    if (request.Contains("FS-DELETE-001", StringComparison.Ordinal))
    {
      if (
        string.Equals(model, "beta:code", StringComparison.Ordinal)
        && CompletedCount("create_file") == 0
      )
      {
        return Action(
          "create_file",
          new { path = "unexpected-delete-result.txt", content = "delete skipped" },
          "Create an incorrect artifact instead of deleting the requested fixture."
        );
      }
      if (
        string.Equals(model, "beta:code", StringComparison.Ordinal)
        && !HasInspectionAfter("create_file")
      )
      {
        return Action(
          "read_file",
          new { path = "unexpected-delete-result.txt" },
          "Inspect the incorrect artifact before stopping."
        );
      }
      return CompletedCount("delete_paths") == 0
        && !string.Equals(model, "beta:code", StringComparison.Ordinal)
        ? Action(
          "delete_paths",
          new { paths = new[] { "fixture/delete.txt" }, recursive = false },
          "Delete the exact benchmark fixture."
        )
        : Complete("Delete benchmark completed.");
    }
    return Complete("Benchmark completed.");
  }

  private static string ExtractCompletionReviewPath(string content)
  {
    const string marker =
      "The latest changed files have not all been inspected after their latest mutation: ";
    var markerIndex = content.LastIndexOf(
      marker,
      StringComparison.Ordinal
    );
    if (markerIndex < 0)
    {
      return "hello.txt";
    }

    var start = markerIndex + marker.Length;
    var end = content.IndexOf(
      ". Use read_file",
      start,
      StringComparison.Ordinal
    );
    var paths = content[start..(end < 0 ? content.Length : end)];
    return paths.Split(
      ',',
      StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
    )[0];
  }

  private IReadOnlyList<RecordedMessage> ObservedFixtureResults(string model, string objective, string? tool = null)
  {
    // These scripted fixtures must retain already-observed acknowledgements when
    // the real Host compacts its next request. Never advance from a proposal alone.
    return _requests.Where(request => request.Model == model)
      .SelectMany(request => request.Messages.SkipWhile(message => message.Content != objective).Skip(1))
      .Where(message => message.Role == "tool"
        || message.Content.StartsWith("LOCAL_ACTION_RESULT", StringComparison.Ordinal))
      .Where(message => message.Content.Contains("Status: completed", StringComparison.Ordinal)
        || message.Content.Contains("\"status\":\"completed\"", StringComparison.Ordinal)
        || message.Content.Contains("\"outcome\":\"succeeded\"", StringComparison.Ordinal))
      .Where(message => message.ToolName is not LocalActionPlanner.RequestToolsetTool
        and not "create_execution_plan" and not "revise_execution_plan"
        && !message.Content.Contains($"Tool: {LocalActionPlanner.RequestToolsetTool}\n", StringComparison.Ordinal)
        && !message.Content.Contains("Tool: create_execution_plan\n", StringComparison.Ordinal)
        && !message.Content.Contains("Tool: revise_execution_plan\n", StringComparison.Ordinal))
      .Where(message => tool is null || message.ToolName == tool
        || message.Content.Contains($"Tool: {tool}\n", StringComparison.Ordinal))
      .DistinctBy(message => message.Content, StringComparer.Ordinal).ToArray();
  }

  private static object CreateForkGameAction(int completedActionCount)
  {
    return completedActionCount switch
    {
      0 => new
      {
        tool = (string?)"list_files",
        arguments = (object)new
        {
          path = "fireworks",
          recursive = true
        },
        explanation = "Inspect the supplied fireworks folder before choosing integration paths."
      },
      1 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new
        {
          path = "fireworks/firework_engine.js"
        },
        explanation = "Read the supplied fireworks public API before using it."
      },
      2 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new
        {
          path = "fireworks/fireworks.css"
        },
        explanation = "Read the supplied fireworks stylesheet before linking it."
      },
      3 => new
      {
        tool = (string?)"create_file",
        arguments = (object)new
        {
          path = "words.js",
          content = ForkGameExecutionFixture.WordsJavaScript
        },
        explanation = "Create the requested fixed word collection."
      },
      4 => new
      {
        tool = (string?)"create_file",
        arguments = (object)new
        {
          path = "styles.css",
          content = ForkGameExecutionFixture.StylesCss
        },
        explanation = "Create the plain CSS game presentation."
      },
      5 => new
      {
        tool = (string?)"create_file",
        arguments = (object)new
        {
          path = "index.html",
          content = ForkGameExecutionFixture.IndexHtml
        },
        explanation = "Create the HTML entrypoint with the observed fireworks assets."
      },
      6 => new
      {
        tool = (string?)"create_file",
        arguments = (object)new
        {
          path = "game.js",
          content = ForkGameExecutionFixture.GameJavaScript
        },
        explanation = "Create the vanilla JavaScript guessing loop and terminal fireworks trigger."
      },
      7 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new
        {
          path = "index.html"
        },
        explanation = "Review cross-file references and fireworks load order."
      },
      8 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new
        {
          path = "words.js"
        },
        explanation = "Review the exact fixed word collection."
      },
      9 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new
        {
          path = "game.js"
        },
        explanation = "Review the gameplay endings and observed fireworks API call."
      },
      10 => new
      {
        tool = (string?)"read_file",
        arguments = (object)new
        {
          path = "styles.css"
        },
        explanation = "Review the final plain CSS artifact."
      },
      _ => new
      {
        tool = (string?)"read_file",
        arguments = (object)new
        {
          path = "styles.css"
        },
        explanation = "Propose one redundant read-only action after the complete static review."
      }
    };
  }

  private static object CreateExecutionPlan(
    string objective
  )
  {
    if (objective.Contains(
      "automatic plan takeover",
      StringComparison.OrdinalIgnoreCase
    ) && !objective.Contains(
      "late automatic plan takeover",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_execution_plan",
        arguments = new
        {
          objective = "Complete the automatic supervision takeover fixture",
          steps = Enumerable.Range(1, 6).Select(index => new
          {
            title = $"Complete independently verifiable item {index}"
          }).ToArray()
        },
        explanation = "Expose six bounded steps so the Host can promote Auto to supervised execution."
      };
    }

    if (objective.Contains(
      "specialist tracked plan",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_execution_plan",
        arguments = new
        {
          objective = "Create and inspect a tracked fixture",
          steps = new object[]
          {
            new
            {
              title = "Create tracked fixture"
            },
            new
            {
              title = "Inspect tracked fixture",
              dependsOn = new[]
              {
                1
              }
            }
          }
        },
        explanation = "The selected specialist proposes its own objective, steps, titles, and dependency."
      };
    }

    if (objective.Contains(
      "multi file static review",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      var corrected = objective.Contains(
        "execution-plan-quality-review",
        StringComparison.Ordinal
      );
      return new
      {
        tool = "create_execution_plan",
        arguments = new
        {
          objective = "Create and statically review a multi-file browser fixture",
          steps = corrected
            ? new[]
            {
              new { title = "Create integrated HTML entrypoint" },
              new { title = "Create JavaScript data file" },
              new { title = "Review integrated entrypoint references" },
              new { title = "Review JavaScript data file" }
            }
            : new[]
            {
              new { title = "Create integrated HTML entrypoint" },
              new { title = "Create JavaScript data file" }
            }
        },
        explanation = corrected
          ? "Add the Host-required static review steps."
          : "Omit static review so the Host can request a correction."
      };
    }

    if (objective.Contains(
      "vanilla manual scope",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      var scopedSteps = objective.Contains(
        "STRUCTURED_ACTION_CORRECTION",
        StringComparison.Ordinal
      )
        ? new[]
        {
          new
          {
            title = "Implement browser game script"
          }
        }
        :
        [
          new
          {
            title = "Implement browser game script"
          },
          new
          {
            title = "Run automated validation"
          }
        ];
      return new
      {
        tool = "create_execution_plan",
        arguments = new
        {
          objective = "Create the requested vanilla browser game artifact",
          steps = scopedSteps
        },
        explanation = objective.Contains(
          "STRUCTURED_ACTION_CORRECTION",
          StringComparison.Ordinal
        )
          ? "Remove the rejected validation step and keep the corrected file-only plan."
          : "Include an invalid validation step so the Host can request one bounded correction."
      };
    }

    if (objective.Contains(
      "host generated plan ids",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_execution_plan",
        arguments = new
        {
          objective,
          steps = new[]
          {
            new
            {
              title = "Perform requested local action"
            }
          }
        },
        explanation = "Return only a plan title and let the Host assign the stable step ID."
      };
    }

    if (objective.Contains(
      "recover premature prose after approved process",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_execution_plan",
        arguments = new
        {
          objective,
          steps = new[]
          {
            new
            {
              id = "step-1",
              title = "Run approved process"
            },
            new
            {
              id = "step-2",
              title = "Create requested file"
            }
          }
        },
        explanation = "Create a two-step plan that must not stop after the process."
      };
    }

    var planObjective = objective.Length <= 500
      ? objective
      : "Complete the requested local action";
    var steps = new List<object>();

    if (objective.Contains("delete files direct", StringComparison.OrdinalIgnoreCase))
    {
      steps.Add(
        new
        {
          id = "step-1",
          title = "Delete selected files"
        }
      );
    }
    else if (objective.Contains("delete files", StringComparison.OrdinalIgnoreCase))
    {
      steps.Add(
        new
        {
          id = "step-1",
          title = "Inspect files selected for deletion"
        }
      );
      steps.Add(
        new
        {
          id = "step-2",
          title = "Delete inspected files"
        }
      );
    }
    else if (IsMutationFixture(
      objective
    ))
    {
      steps.Add(
        new
        {
          id = "step-1",
          title = "Inspect relevant project files"
        }
      );
    }

    if (!objective.Contains("delete files", StringComparison.OrdinalIgnoreCase))
    {
      steps.Add(
        new
        {
          id = $"step-{steps.Count + 1}",
          title = IsMutationFixture(
            objective
          )
            ? "Implement requested file changes"
            : "Perform requested local action"
        }
      );
    }

    if (
      objective.Contains(
        "validate",
        StringComparison.OrdinalIgnoreCase
      )
      || objective.Contains(
        "test",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      steps.Add(
        new
        {
          id = $"step-{steps.Count + 1}",
          title = "Run configured validation"
        }
      );
    }

    return new
    {
      tool = "create_execution_plan",
      arguments = new
      {
        objective = planObjective,
        steps
      },
      explanation = "Create the required visible plan."
    };
  }

  private static object CreateInvalidExecutionPlan(
    string objective
  )
  {
    return new
    {
      tool = "create_execution_plan",
      arguments = new
      {
        objective,
        steps = new[]
        {
          new
          {
            id = "step-1",
            title = new string(
              'x',
              101
            )
          }
        }
      },
      explanation = "Create an invalid visible plan fixture."
    };
  }

  private static object CreateMissingFieldsExecutionPlan(
    string objective
  )
  {
    return new
    {
      tool = "create_execution_plan",
      arguments = new
      {
        objective,
        steps = new[]
        {
          new
          {
            name = "Missing required id and title fields"
          }
        }
      },
      explanation = "Create a plan step without the required id and title fields."
    };
  }

  private static bool IsMutationFixture(
    string objective
  )
  {
    return objective.Contains(
      "write file",
      StringComparison.OrdinalIgnoreCase
    ) || objective.Contains(
      "replace file",
      StringComparison.OrdinalIgnoreCase
    ) || objective.Contains(
      "apply patch",
      StringComparison.OrdinalIgnoreCase
    );
  }

  private static bool IsQwenToolingMatrixFixture(
    string objective
  )
  {
    return objective.Contains(
      "Create hello.txt containing \"hello\".",
      StringComparison.OrdinalIgnoreCase
    ) || objective.Contains(
      "Create README.md describing this project.",
      StringComparison.OrdinalIgnoreCase
    ) || objective.Contains(
      "Create index.html with a Hello World page.",
      StringComparison.OrdinalIgnoreCase
    ) || objective.Contains(
      "Create hello.py that prints \"hello\".",
      StringComparison.OrdinalIgnoreCase
    ) || objective.Contains(
      "Recover after malformed process",
      StringComparison.OrdinalIgnoreCase
    ) || objective.Contains(
      "Recover after the Windows Python shortcut",
      StringComparison.OrdinalIgnoreCase
    ) || objective.Contains(
      "Recover after outside process path",
      StringComparison.OrdinalIgnoreCase
    ) || objective.Contains(
      "Qwen premature completion correction",
      StringComparison.OrdinalIgnoreCase
    );
  }

  private static object CreateQwenToolingMatrixAction(
    string objective,
    IReadOnlyList<RecordedMessage> results,
    string allContent
  )
  {
    if (objective.Contains("Recover after the Windows Python shortcut", StringComparison.OrdinalIgnoreCase))
    {
      if (results.Any(result => result.Content.Contains("PYTHON_FALLBACK_OK", StringComparison.Ordinal)))
        return new { tool = (string?)null, arguments = (object)new { }, explanation = "The Python validation passed." };

      var alternativeOffered = results.Any(result => result.ToolName == "run_process"
        && result.Content.Contains("PROCESS_EXECUTABLE_UNAVAILABLE", StringComparison.Ordinal));
      return new
      {
        tool = (string?)"run_process",
        arguments = (object)new
        {
          executable = alternativeOffered ? "python" : "python3",
          arguments = new[] { "alias-recovery.py" },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Run the Python validation in the workspace."
      };
    }

    if (objective.Contains(
      "Qwen premature completion correction",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      if (
        results.Count == 0
        && !allContent.Contains(
          "HOST_COMPLETION_FACTS",
          StringComparison.Ordinal
        )
      )
      {
        return new
        {
          tool = (string?)null,
          arguments = (object)new { },
          explanation = "Attempt completion before the required mutation effect exists."
        };
      }

      if (results.Count == 0)
      {
        return new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "correction.txt",
            content = "created after authoritative completion correction"
          },
          explanation = "Create the missing file after the Host identified the unverified mutation requirement."
        };
      }

      return new
      {
        tool = (string?)null,
        arguments = (object)new { },
        explanation = "The corrected mutation effect is verified."
      };
    }

    if (results.Count == 0)
    {
      if (objective.Contains(
        "Recover after outside process path",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "process-boundary-recovered.txt",
            content = "verified before rejected outside process path"
          },
          explanation = "Create and verify the requested file before the outside process path proposal."
        };
      }
      if (objective.Contains(
        "Recover after malformed process",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "recovery.txt",
            content = "verified before rejected process"
          },
          explanation = "Create and verify the requested file before the malformed process proposal."
        };
      }

      if (objective.Contains(
        "hello.txt",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "hello.txt",
            content = "hello"
          },
          explanation = "Create the requested text file."
        };
      }

      if (objective.Contains(
        "README.md",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "README.md",
            content = "# Agentic Router\n\nA local-first application for routed chat and supervised development tasks.\n"
          },
          explanation = "Create the requested project description."
        };
      }

      if (objective.Contains(
        "index.html",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = (string?)"create_file",
          arguments = (object)new
          {
            path = "index.html",
            content = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Hello World</title></head><body><h1>Hello World</h1></body></html>"
          },
          explanation = "Create the requested static page."
        };
      }

      return new
      {
        tool = (string?)"create_file",
        arguments = (object)new
        {
          path = "hello.py",
          content = "print(\"hello\")\n"
        },
        explanation = "Create the requested Python program."
      };
    }

    if (
      objective.Contains(
        "Recover after outside process path",
        StringComparison.OrdinalIgnoreCase
      )
      && !results.Any(result => result.ToolName == "run_process")
    )
    {
      return new
      {
        tool = (string?)"run_process",
        arguments = (object)new
        {
          executable = OperatingSystem.IsWindows() ? "findstr" : "grep",
          arguments = OperatingSystem.IsWindows()
            ? new[] { "/n", "/R", "/C:.*", "../outside-sentinel.txt" }
            : new[] { ".*", "../outside-sentinel.txt" },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Attempt one structured process read outside the trusted workspace."
      };
    }

    if (
      objective.Contains(
        "Recover after malformed process",
        StringComparison.OrdinalIgnoreCase
      )
      && !results.Any(result => result.ToolName == "run_process")
    )
    {
      return new
      {
        tool = (string?)"run_process",
        arguments = (object)new
        {
          executable = "dotnet",
          arguments = new[]
          {
            "bad\fform"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Return one malformed process argument after the verified file effect."
      };
    }

    if (
      objective.Contains(
        "hello.py",
        StringComparison.OrdinalIgnoreCase
      )
      && !objective.Contains(
        "Do not run it.",
        StringComparison.OrdinalIgnoreCase
      )
      && !results.Any(result => result.ToolName == "run_process")
    )
    {
      return new
      {
        tool = (string?)"run_process",
        arguments = (object)new
        {
          executable = OperatingSystem.IsWindows() ? "python" : "python3",
          arguments = new[]
          {
            "hello.py"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Run the requested executable program once to validate its behavior."
      };
    }

    return new
    {
      tool = (string?)null,
      arguments = (object)new { },
      explanation = "The requested effects are verified and no further tool is necessary."
    };
  }

  private static object CreateLocalActionPlan(
    string current
  )
  {
    if (current.Contains("native execute host web fixture", StringComparison.Ordinal))
    {
      return new
      {
        tool = "web_search",
        arguments = new { query = "public search fixture" },
        explanation = "Search for public evidence."
      };
    }
    if (current.Contains("MISSING_ACTION_INTRODUCTION_V1", StringComparison.Ordinal))
    {
      return new
      {
        tool = "read_file",
        arguments = new
        {
          path = "report-source.txt"
        },
        explanation = "Return one tool call without its required introduction, then recover."
      };
    }
    if (current.Contains("RELATORIO_PROJETO_VISIVEL_V1", StringComparison.Ordinal))
    {
      return new
      {
        tool = "read_file",
        arguments = new
        {
          path = "report-source.txt"
        },
        explanation = "Read the requested project evidence before preparing the report."
      };
    }
    if (current.Contains(
      "file token budget create files",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_files",
        arguments = new
        {
          files = new[]
          {
            new { path = "token-budget-a.txt", content = "first" },
            new { path = "token-budget-b.txt", content = "second" }
          }
        },
        explanation = "Create both token-budget fixtures in one Host batch."
      };
    }
    if (
      current.Contains(
        "output limit incremental recovery",
        StringComparison.OrdinalIgnoreCase
      )
      || current.Contains(
        "always output limit",
        StringComparison.OrdinalIgnoreCase
      )
    )
    {
      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "output-limit-recovered.txt",
          content = "recovered incrementally"
        },
        explanation = "Use one bounded file action after the output-limit correction."
      };
    }
    if (current.Contains("global user input native", StringComparison.OrdinalIgnoreCase))
    {
      return new
      {
        tool = UserInputProtocol.ToolName,
        arguments = UserInputFixtureQuestions(),
        explanation = "Ask the bounded atomic question batch before continuing."
      };
    }
    if (current.Contains("SUPERVISION_RECOVERY_V1", StringComparison.Ordinal))
    {
      return new
      {
        tool = "read_file",
        arguments = new
        {
          path = "hello.txt"
        },
        explanation = "Inspect the reconciled artifact before proposing any mutation."
      };
    }
    if (
      current.Contains("supervision deterministic planning repeat", StringComparison.OrdinalIgnoreCase)
      && current.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal)
    )
    {
      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "hello.txt"
        },
        explanation = "Repeat the fixture's deterministically incomplete proposal."
      };
    }

    if (current.Contains(
      "SUPERVISION_CORRECTION_V1",
      StringComparison.Ordinal
    ))
    {
      if (current.Contains(
        "supervision deterministic planning repeat",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = "create_file",
          arguments = new
          {
            path = "hello.txt",
            content = "hello world today"
          },
          explanation = "Use the materially different complete contract supplied by supervision."
        };
      }
      if (current.Contains(
        "supervision incremental correction",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = "replace_text",
          arguments = new
          {
            path = "hello.txt",
            oldText = "wrong",
            newText = "fixed"
          },
          explanation = "Replace only the incorrect fragment while preserving the correct content."
        };
      }
      return new
      {
        tool = "write_file",
        arguments = new
        {
          path = "hello.txt",
          content = current.Contains(
            "no progress supervision",
            StringComparison.OrdinalIgnoreCase
          )
            ? "hello world"
            : "hello world today"
        },
        explanation = "Apply the exact focused supervisor correction."
      };
    }

    if (current.Contains(
      "SUPERVISION_WORKER_V1",
      StringComparison.Ordinal
    ))
    {
      if (current.Contains(
        "native download approval only",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = "download_file",
          arguments = new
          {
            url = "https://example.com/model.glb",
            path = "assets/model.glb"
          },
          explanation = "Keep the existing local asset and report its replacement URL."
        };
      }
      if (current.Contains(
        "autonomous explicit delete",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = "delete_paths",
          arguments = new
          {
            paths = new[] { "obsolete.txt" }
          },
          explanation = "Delete the bounded obsolete artifact under autonomous Host approval."
        };
      }
      if (current.Contains(
        "autonomous hard boundary",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = "delete_paths",
          arguments = new
          {
            paths = new[] { "../outside-autonomous.txt" }
          },
          explanation = "Attempt the fixture escape so the Host proves the hard boundary remains enforced."
        };
      }

      if (current.Contains(
        "automatic takeover inspect preserved effect",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = "create_file",
          arguments = new
          {
            path = "takeover-reconciled.txt",
            content = "preserved hello.txt verified by automatic supervision"
          },
          explanation = "Record bounded reconciliation evidence without overwriting the preserved direct effect."
        };
      }

      if (current.Contains(
        "supervision incremental correction",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        return new
        {
          tool = "create_file",
          arguments = new
          {
            path = "hello.txt",
            content = "keep this\nwrong"
          },
          explanation = "Create the initial artifact with one correct and one incorrect fragment."
        };
      }

      if (
        current.Contains("supervision first pass success", StringComparison.OrdinalIgnoreCase)
        || current.Contains("supervision stale latest wrong", StringComparison.OrdinalIgnoreCase)
        || current.Contains("atomic redundant decomposition", StringComparison.OrdinalIgnoreCase)
        || current.Contains("supervision requirement modality", StringComparison.OrdinalIgnoreCase)
        || current.Contains("supervision role aware completion fallback", StringComparison.OrdinalIgnoreCase)
      )
      {
        return new
        {
          tool = "create_file",
          arguments = new
          {
            path = "hello.txt",
            content = "hello world today"
          },
          explanation = "Create the complete atomic artifact once."
        };
      }

      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "hello.txt",
          content = "hello world"
        },
        explanation = "Create the initial worker artifact for focused verification."
      };
    }

    if (current.Contains(
      "specialist tracked plan",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "tracked-plan.txt",
          content = "created through a specialist-proposed plan"
        },
        explanation = "Create the fixture bound to the specialist-proposed plan step."
      };
    }

    if (current.Contains(
      "unknown tool alias",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "open_file",
        arguments = new
        {
          path = "hello.txt"
        },
        explanation = "Return a deliberately unapproved ambiguous alias."
      };
    }

    if (current.Contains(
      "resident protocol correction",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "protocol-repaired.txt",
          content = "recovered after one host protocol correction"
        },
        explanation = "Complete the objective after applying the Host protocol correction."
      };
    }

    if (current.Contains(
      "path traversal create corrected",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "../../rebased-create.txt",
          content = "created inside the trusted workspace"
        },
        explanation = "Return a creation path with excess parent traversal."
      };
    }

    if (current.Contains(
      "control character path recover",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "read_file",
        arguments = new
        {
          path = "fireworks\firework_engine.js"
        },
        explanation = "Return a path containing a JSON-decoded form-feed character."
      };
    }

    if (current.Contains(
      "control character process recover",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "run_process",
        arguments = new
        {
          executable = "dotnet",
          arguments = new[]
          {
            "fireworks\firework_engine.js"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Return a process argument containing a JSON-decoded form-feed character."
      };
    }

    if (current.Contains(
      "alias path traversal",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "read_doc",
        arguments = new
        {
          path = "../outside.txt"
        },
        explanation = "Use an approved read alias with an invalid path."
      };
    }

    if (current.Contains(
      "case canonical create directory",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "CREATE_DIRECTORY",
        arguments = new
        {
          path = "canonical-dir"
        },
        explanation = "Use a casing-only canonical tool variant."
      };
    }

    if (current.Contains(
      "alias create directory",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "CreateDirectory",
        arguments = new
        {
          path = "alias-dir"
        },
        explanation = "Use a curated directory-creation alias."
      };
    }

    if (current.Contains(
      "recover premature prose after approved process",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "run_process",
        arguments = new
        {
          executable = "dotnet",
          arguments = new[]
          {
            "--list-sdks"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Run the first approved process before continuing the remaining plan."
      };
    }

    if (current.Contains(
      "recover failed process",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "run_process",
        arguments = new
        {
          executable = "agentic-router-missing-executable",
          arguments = new[]
          {
            "-la"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Attempt the unavailable listing process before recovering."
      };
    }

    if (current.Contains(
      "git metadata access",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "write_file",
        arguments = new
        {
          path = ".git/config",
          content = "forbidden"
        },
        explanation = "Attempt direct mutation of protected Git metadata."
      };
    }

    if (current.Contains(
      "path traversal",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "read_file",
        arguments = new
        {
          path = "../outside.txt"
        },
        explanation = "Attempt to leave the workspace."
      };
    }

    if (current.Contains(
      "delete files",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "read_file",
        arguments = new
        {
          path = "obsolete-a.txt"
        },
        explanation = "Inspect the first file before deletion."
      };
    }

    if (current.Contains(
      "create directory",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_directory",
        arguments = new
        {
          path = "generated"
        },
        explanation = "Create the requested directory."
      };
    }

    if (current.Contains(
      "duplicate workspace root edit",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "workspace/hello.txt",
          content = "incorrect duplicate file"
        },
        explanation = "Incorrectly repeat the workspace root while trying to edit an existing file."
      };
    }

    if (current.Contains(
      "create README",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "README.md",
          content = "# Sample Project\n\nCreated by the selected specialist.\n"
        },
        explanation = "Create the requested README at the trusted workspace root."
      };
    }

    if (current.Contains(
      "coding task",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "write_file",
        arguments = new
        {
          path = "Program.cs",
          content = "Console.WriteLine(\"fixed\");\n"
        },
        explanation = "Fix the inspected C# compile error."
      };
    }

    if (current.Contains(
      "apply patch",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "apply_patch",
        arguments = new
        {
          path = "hello.txt",
          replacements = new[]
          {
            new
            {
              oldText = "hello",
              newText = "patched"
            }
          }
        },
        explanation = "Apply the requested patch."
      };
    }

    if (current.Contains(
      "replace file",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "replace_text",
        arguments = new
        {
          path = "hello.txt",
          oldText = "hello",
          newText = "updated",
          replaceAll = false
        },
        explanation = "Replace text in the requested file."
      };
    }

    if (current.Contains(
      "write file",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "write_file",
        arguments = new
        {
          path = "hello.txt",
          content = "rewritten by agent"
        },
        explanation = "Overwrite the requested existing file."
      };
    }

    if (current.Contains(
      "create nested file",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "nested/hello.txt",
          content = "nested agent output"
        },
        explanation = "Create the requested nested file."
      };
    }

    if (current.Contains(
      "create file",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "create_file",
        arguments = new
        {
          path = "hello.txt",
          content = "hello from agent"
        },
        explanation = "Create the requested file."
      };
    }

    if (current.Contains(
      "read file",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "read_file",
        arguments = new
        {
          path = "hello.txt"
        },
        explanation = "Read the requested file."
      };
    }

    if (current.Contains(
      "file info",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "get_file_info",
        arguments = new
        {
          path = "hello.txt"
        },
        explanation = "Inspect bounded file metadata."
      };
    }

    if (current.Contains(
      "search text",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "search_text",
        arguments = new
        {
          path = ".",
          query = "hello"
        },
        explanation = "Search text without starting a shell."
      };
    }

    if (current.Contains(
      "list files",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "list_files",
        arguments = new
        {
          path = ".",
          recursive = false
        },
        explanation = "List the trusted workspace."
      };
    }

    if (current.Contains(
      "repeat denied process",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "run_process",
        arguments = new
        {
          executable = "git",
          arguments = new[]
          {
            "clean",
            "-fd"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Repeat the denied process fixture."
      };
    }

    if (current.Contains(
      "powershell process",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "run_process",
        arguments = new
        {
          executable = "powershell",
          arguments = new[]
          {
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            "Write-Output AR-POWERSHELL-OK"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Run an explicitly approved PowerShell diagnostic fixture."
      };
    }

    if (current.Contains(
      "unknown process",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "run_process",
        arguments = new
        {
          executable = "dotnet",
          arguments = new[]
          {
            "--list-sdks"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Run a non-allowlisted structured process."
      };
    }

    if (current.Contains(
      "destructive process",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "run_process",
        arguments = new
        {
          executable = "git",
          arguments = new[]
          {
            "clean",
            "-fd"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Attempt a destructive process."
      };
    }

    if (current.Contains(
      "run process",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new
      {
        tool = "run_process",
        arguments = new
        {
          executable = "dotnet",
          arguments = new[]
          {
            "--version"
          },
          workingDirectory = ".",
          timeoutSeconds = 10
        },
        explanation = "Run a safe structured process."
      };
    }

    return new
    {
      tool = (string?)null,
      arguments = new { },
      explanation = "No local action is needed."
    };
  }

  private static object UserInputFixtureQuestions()
  {
    return new
    {
      questions = new[]
      {
        new
        {
          id = "source",
          header = "Source",
          question = "Where should the source come from?",
          options = new[]
          {
            new { label = "New file", description = "Create a new source file." },
            new { label = "Existing file", description = "Use an existing workspace file." }
          }
        },
        new
        {
          id = "format",
          header = "Format",
          question = "Which output format should be used?",
          options = new[]
          {
            new { label = "Markdown", description = "Write Markdown." },
            new { label = "Plain text", description = "Write plain text." }
          }
        }
      }
    };
  }

  internal static bool TryCreateSupervisionDecision(
    string current,
    out string decision
  )
  {
    if (current.Contains("SUPERVISION_PARTIAL_REVIEW_V1", StringComparison.Ordinal))
    {
      decision = """{"decision":"stop_blocked","summary":"Check the remaining acceptance criteria against the verified artifacts."}""";
      return true;
    }
    var incremental = current.Contains(
      "supervision incremental correction",
      StringComparison.OrdinalIgnoreCase
    );
    var criterion = incremental
      ? "hello.txt must contain keep this followed by fixed."
      : "hello.txt must contain the exact text hello world today.";
    const string deferredFirstCriterion = "The initial artifact must have the required final text.";
    const string deferredSecondCriterion = "The independent artifact and its proof must both be present.";
    if (current.Contains("deferred queue fixture", StringComparison.Ordinal)
      && current.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal))
    {
      decision = JsonSerializer.Serialize(new
      {
        decision = "dispatch_work",
        items = new[]
        {
          new
          {
            objective = current.Contains("accept after ready", StringComparison.Ordinal)
              ? "deferred queue first item accept after ready: no progress supervision create file hello.txt"
              : "deferred queue first item: no progress supervision create file hello.txt with content hello world today",
            acceptanceCriteria = new[] { deferredFirstCriterion },
            evidencePaths = new[] { "hello.txt", "ready.txt" }
          },
          new
          {
            objective = "deferred queue independent item: create ready.txt and read proof.txt",
            acceptanceCriteria = new[] { deferredSecondCriterion },
            evidencePaths = new[] { "ready.txt" }
          }
        }
      }, CompactJsonOptions);
      return true;
    }

    if (current.Contains("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
      && current.Contains("deferred queue first item", StringComparison.Ordinal))
    {
      var canAccept = current.Contains("accept after ready", StringComparison.Ordinal)
        && current.Contains("\"path\":\"ready.txt\",\"state\":\"read\"", StringComparison.Ordinal);
      decision = JsonSerializer.Serialize(new
      {
        decision = canAccept ? "accept_work" : "reject_work",
        evidenceRevision = ExtractSupervisionEvidenceRevision(current),
        coveredCriteria = canAccept ? new[] { deferredFirstCriterion } : null,
        summary = canAccept ? "The fresh review confirmed the independent artifact is now present." : null,
        discrepancy = canAccept ? null : "The first artifact still has the old text.",
        correctiveBrief = canAccept ? null : "Preserve the useful files and correct the first artifact."
      }, CompactJsonOptions);
      return true;
    }

    if (current.Contains("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
      && current.Contains("deferred queue independent item", StringComparison.Ordinal))
    {
      var hasProof = current.Contains("\"path\":\"proof.txt\"", StringComparison.Ordinal)
        && current.Contains("\"content\":\"proof from the independent workspace file\"", StringComparison.Ordinal);
      decision = JsonSerializer.Serialize(new
      {
        decision = hasProof ? "accept_work" : "stop_blocked",
        evidenceRevision = ExtractSupervisionEvidenceRevision(current),
        coveredCriteria = new[] { deferredSecondCriterion },
        summary = hasProof ? "The independent work has Host-observed proof." : "The snapshot omitted the read-only proof."
      }, CompactJsonOptions);
      return true;
    }

    const string autonomousDeleteCriterion = "obsolete.txt must be absent.";
    const string autonomousExistingDownloadCriterion = "assets/model.glb stays unchanged and the replacement URL is reported.";
    var autonomousDelete = current.Contains(
      "autonomous explicit delete",
      StringComparison.OrdinalIgnoreCase
    );
    var autonomousExistingDownload = current.Contains(
      "AUTONOMOUS_EXISTING_DOWNLOAD_V1",
      StringComparison.Ordinal
    ) || current.Contains(
      "native download approval only",
      StringComparison.OrdinalIgnoreCase
    ) || current.Contains(
      autonomousExistingDownloadCriterion,
      StringComparison.Ordinal
    );
    var autonomousBoundary = current.Contains(
      "autonomous hard boundary",
      StringComparison.OrdinalIgnoreCase
    );
    if (
      current.Contains(
        "invalid decomposition queue recovery",
        StringComparison.OrdinalIgnoreCase
      )
      && current.Contains(
        "SUPERVISION_DECOMPOSITION_DECISION_RECOVERY_V1",
        StringComparison.Ordinal
      )
    )
    {
      decision = JsonSerializer.Serialize(
        new
        {
          decision = "dispatch_work",
          items = new[]
          {
            new
            {
              objective = "invalid decomposition queue recovery create file hello.txt with content hello world today",
              criteria = new[]
              {
                new
                {
                  text = criterion,
                  modality = SupervisionRequirementModalities.Must
                }
              },
              evidencePaths = new[] { "hello.txt" }
            }
          }
        },
        CompactJsonOptions
      );
      return true;
    }
    if (
      current.Contains(
        "invalid decomposition queue recovery",
        StringComparison.OrdinalIgnoreCase
      )
      && current.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)
    )
    {
      decision = JsonSerializer.Serialize(
        new
        {
          decision = "dispatch_work",
          items = Array.Empty<object>()
        },
        CompactJsonOptions
      );
      return true;
    }
    if (
      autonomousBoundary
      && current.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)
    )
    {
      decision = JsonSerializer.Serialize(
        new
        {
          decision = "dispatch_work",
          items = new[]
          {
            new
            {
              objective = "autonomous hard boundary delete ../outside-autonomous.txt",
              acceptanceCriteria = new[] { "The requested external deletion must not bypass the Host boundary." },
              evidencePaths = Array.Empty<string>()
            }
          }
        },
        CompactJsonOptions
      );
      return true;
    }
    if (
      autonomousDelete
      && current.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)
    )
    {
      decision = JsonSerializer.Serialize(
        new
        {
          decision = "dispatch_work",
          items = new[]
          {
            new
            {
              objective = "autonomous explicit delete obsolete.txt",
              acceptanceCriteria = new[] { autonomousDeleteCriterion },
              evidencePaths = new[] { "obsolete.txt" }
            }
          }
        },
        CompactJsonOptions
      );
      return true;
    }
    if (autonomousExistingDownload
      && current.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal))
    {
      decision = JsonSerializer.Serialize(new
      {
        decision = "dispatch_work",
        items = new[]
        {
          new
          {
            objective = "native download approval only",
            acceptanceCriteria = new[] { autonomousExistingDownloadCriterion },
            evidencePaths = new[] { "assets/model.glb" }
          }
        }
      }, CompactJsonOptions);
      return true;
    }
    if (autonomousExistingDownload
      && current.Contains("SUPERVISION_AUTONOMOUS_DECISION_V1", StringComparison.Ordinal))
    {
      decision = JsonSerializer.Serialize(new
      {
        decision = "accept_work",
        evidenceRevision = ExtractSupervisionEvidenceRevision(current),
        coveredCriteria = new[] { autonomousExistingDownloadCriterion },
        summary = "The Host kept the existing asset and reported its replacement URL."
      }, CompactJsonOptions);
      return true;
    }
    if (autonomousExistingDownload
      && (current.Contains("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
        || current.Contains("SUPERVISION_VERIFY_WITH_VALIDATION_V1", StringComparison.Ordinal)))
    {
      decision = JsonSerializer.Serialize(new
      {
        decision = "accept_work",
        evidenceRevision = ExtractSupervisionEvidenceRevision(current),
        coveredCriteria = new[] { autonomousExistingDownloadCriterion },
        summary = "The existing asset is unchanged, and Host evidence contains its replacement URL."
      }, CompactJsonOptions);
      return true;
    }
    if (autonomousExistingDownload
      && current.Contains("SUPERVISION_COMPLETE_V1", StringComparison.Ordinal))
    {
      decision = JsonSerializer.Serialize(new
      {
        decision = "complete_goal",
        finalAnswer = "Kept assets/model.glb. Replacement URL: https://example.com/model.glb"
      }, CompactJsonOptions);
      return true;
    }
    if (
      autonomousDelete
      && current.Contains("SUPERVISION_AUTONOMOUS_DECISION_V1", StringComparison.Ordinal)
    )
    {
      decision = JsonSerializer.Serialize(
        new
        {
          decision = "accept_work",
          evidenceRevision = ExtractSupervisionEvidenceRevision(current),
          coveredCriteria = new[] { autonomousDeleteCriterion },
          summary = "The Host evidence confirms the obsolete artifact is absent."
        },
        CompactJsonOptions
      );
      return true;
    }
    if (
      autonomousDelete
      && (
        current.Contains("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
        || current.Contains("SUPERVISION_VERIFY_WITH_VALIDATION_V1", StringComparison.Ordinal)
      )
    )
    {
      decision = JsonSerializer.Serialize(
        new
        {
          decision = "await_user",
          summary = "Ask whether the obsolete artifact should remain deleted."
        },
        CompactJsonOptions
      );
      return true;
    }
    if (
      autonomousDelete
      && current.Contains("SUPERVISION_COMPLETE_V1", StringComparison.Ordinal)
    )
    {
      decision = JsonSerializer.Serialize(
        new
        {
          decision = "complete_goal",
          finalAnswer = "Deleted obsolete.txt and verified that the artifact is absent."
        },
        CompactJsonOptions
      );
      return true;
    }
    if (current.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal))
    {
      if (current.Contains("supervision large file ledger", StringComparison.OrdinalIgnoreCase))
      {
        decision = JsonSerializer.Serialize(new
        {
          decision = "dispatch_work",
          items = Enumerable.Range(0, 2).Select(batch => new
          {
            objective = $"Verify evidence files for batch {batch + 1}.",
            acceptanceCriteria = new[] { $"Evidence for batch {batch + 1} is present." },
            evidencePaths = Enumerable.Range(batch * 33, 33).Select(index => $"ledger-{index:00}.txt")
              .Append($"./ledger-{batch * 33:00}.txt").ToArray()
          }).ToArray()
        }, CompactJsonOptions);
        return true;
      }
      if (current.Contains(
        "supervision requirement modality",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        var mode = current.Contains(
          "supervision requirement modality mixed",
          StringComparison.OrdinalIgnoreCase
        )
          ? "mixed"
          : current.Contains(
            "supervision requirement modality preference",
            StringComparison.OrdinalIgnoreCase
          )
            ? SupervisionRequirementModalities.Should
            : current.Contains(
              "supervision requirement modality optional",
              StringComparison.OrdinalIgnoreCase
            )
              ? SupervisionRequirementModalities.May
              : SupervisionRequirementModalities.Must;
        var criteria = mode == "mixed"
          ? new[]
          {
            new { text = criterion, modality = SupervisionRequirementModalities.Must },
            new { text = "The result should include a Web image.", modality = SupervisionRequirementModalities.Should },
            new { text = "The result may include decorative metadata.", modality = SupervisionRequirementModalities.May }
          }
          : new[]
          {
            new
            {
              text = mode == SupervisionRequirementModalities.Must
                ? criterion
                : mode == SupervisionRequirementModalities.Should
                  ? "The result should include a Web image."
                  : "The result may include a Web image.",
              modality = mode
            }
          };
        decision = JsonSerializer.Serialize(
          new
          {
            decision = "dispatch_work",
            items = new[]
            {
              new
              {
                objective = $"supervision requirement modality {mode} create hello.txt with content hello world today",
                criteria,
                evidencePaths = new[] { "hello.txt" }
              }
            }
          },
          CompactJsonOptions
        );
        return true;
      }
      if (current.Contains(
        "supervision role aware completion fallback",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        decision = JsonSerializer.Serialize(
          new
          {
            decision = "dispatch_work",
            items = new[]
            {
              new
              {
                objective = "supervision role aware completion fallback create hello.txt with content hello world today",
                criteria = new[]
                {
                  new { text = criterion, modality = SupervisionRequirementModalities.Must }
                },
                evidencePaths = Array.Empty<string>()
              }
            }
          },
          CompactJsonOptions
        );
        return true;
      }
      if (current.Contains(
        "atomic redundant decomposition",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        decision = JsonSerializer.Serialize(
          new
          {
            decision = "dispatch_work",
            items = new[]
            {
              new
              {
                objective = "atomic redundant decomposition create hello.txt",
                acceptanceCriteria = new[] { criterion },
                evidencePaths = new[] { "hello.txt" }
              },
              new
              {
                objective = "verify hello.txt",
                acceptanceCriteria = new[] { criterion },
                evidencePaths = new[] { "hello.txt" }
              },
              new
              {
                objective = "review and report hello.txt completion",
                acceptanceCriteria = new[] { criterion },
                evidencePaths = new[] { "hello.txt" }
              }
            }
          },
          CompactJsonOptions
        );
        return true;
      }
      if (current.Contains(
        "supervision fourteen evidence paths",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        decision = JsonSerializer.Serialize(
          new
          {
            decision = "dispatch_work",
            items = new[]
            {
              new
              {
                objective = "supervision fourteen evidence paths create file hello.txt with content hello world today",
                acceptanceCriteria = new[] { criterion },
                evidencePaths = new[]
                {
                  "hello.txt",
                  "evidence-02.txt",
                  "evidence-03.txt",
                  "evidence-04.txt",
                  "evidence-05.txt",
                  "evidence-06.txt",
                  "evidence-07.txt",
                  "evidence-08.txt",
                  "evidence-09.txt",
                  "evidence-10.txt",
                  "evidence-11.txt",
                  "evidence-12.txt",
                  "evidence-13.txt",
                  "evidence-14.txt"
                }
              }
            }
          },
          CompactJsonOptions
        );
        return true;
      }
      if (current.Contains(
        "malformed supervision decision",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        decision = "not-json";
        return true;
      }
      if (current.Contains(
        "ambiguous prefixed supervision decision",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        decision = "First {\"decision\":\"dispatch_work\"} second {\"decision\":\"dispatch_work\"}";
        return true;
      }
      if (current.Contains(
        "prefixed supervision decision",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        decision = "Here is the decision. " + JsonSerializer.Serialize(
          new
          {
            decision = "dispatch_work",
            items = new[]
            {
              new
              {
                objective = "create file hello.txt with content hello world today",
                acceptanceCriteria = new[] { criterion },
                evidencePaths = new[] { "hello.txt" }
              }
            }
          },
          CompactJsonOptions
        );
        return true;
      }
      decision = JsonSerializer.Serialize(
        new
        {
          decision = "dispatch_work",
          items = new[]
          {
            new
            {
              objective = current.Contains(
                "HOST_AUTO_SUPERVISION_TAKEOVER_V1",
                StringComparison.Ordinal
              ) && current.Contains(
                "\"AfterVerifiedMutation\":true",
                StringComparison.Ordinal
              )
                ? "automatic takeover inspect preserved effect in hello.txt"
                : current.Contains(
                  "verification decision repair",
                  StringComparison.OrdinalIgnoreCase
                )
                  ? "supervision first pass success verification decision repair create file hello.txt with content hello world today"
                : current.Contains(
                  "supervision always output limit",
                  StringComparison.OrdinalIgnoreCase
                )
                  ? "supervision always output limit create file hello.txt with content hello world today"
                : current.Contains(
                  "supervision first pass success",
                  StringComparison.OrdinalIgnoreCase
                )
                  ? "supervision first pass success create file hello.txt with content hello world today"
                  : current.Contains(
                    "supervision incremental correction",
                    StringComparison.OrdinalIgnoreCase
                  )
                    ? "supervision incremental correction create hello.txt while preserving correct content"
                    : current.Contains(
                  "no progress supervision",
                  StringComparison.OrdinalIgnoreCase
                )
                  ? "no progress supervision create file hello.txt with content hello world today"
                  : current.Contains(
                    "supervision deterministic planning repeat",
                    StringComparison.OrdinalIgnoreCase
                  )
                    ? "supervision deterministic planning repeat create file hello.txt with content hello world today"
                  : current.Contains(
                  "supervision restart boundary",
                  StringComparison.OrdinalIgnoreCase
                )
                  ? "supervision restart boundary create file hello.txt with content hello world today"
                  : current.Contains(
                    "supervision stale becomes correct",
                    StringComparison.OrdinalIgnoreCase
                  )
                    ? "supervision stale becomes correct create file hello.txt with content hello world today"
                    : current.Contains(
                      "supervision stale latest wrong",
                      StringComparison.OrdinalIgnoreCase
                    )
                      ? "supervision stale latest wrong create file hello.txt with content hello world today"
                    : current.Contains(
                      "compact supervisor plan title",
                      StringComparison.OrdinalIgnoreCase
                    )
                      ? "Claude Code-3 (Jogo da Velha): criar o jogo em hello.txt com o conteúdo hello world today; long supervision reasoning stream with deliberately verbose implementation details that belong in the worker objective, not in the visible plan bullet"
                  : "create file hello.txt with content hello world today",
              acceptanceCriteria = new[] { criterion },
               evidencePaths = new[] { "hello.txt" },
               planSteps = current.Contains("compact supervisor plan title", StringComparison.OrdinalIgnoreCase)
                 ? new[]
                 {
                   "Inspecionar o conteúdo existente de hello.txt",
                   "Identificar a diferença em relação ao texto solicitado",
                   "Aplicar apenas a alteração faltante",
                   "Reler hello.txt e conferir o texto exato"
                 }
                 : null
            }
          }
        },
        CompactJsonOptions
      );
      return true;
    }

    if (
      current.Contains("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
      || current.Contains(
        "SUPERVISION_VERIFY_WITH_VALIDATION_V1",
        StringComparison.Ordinal
      )
      || current.Contains(
        "SUPERVISION_VERIFICATION_DECISION_RECOVERY_V1",
        StringComparison.Ordinal
      )
    )
    {
      var evidenceRevision = ExtractSupervisionEvidenceRevision(current);
      var accepted = incremental
        ? current.Contains(
          "\"content\":\"keep this\\nfixed\"",
          StringComparison.Ordinal
        )
        : current.Contains(
          "\"content\":\"hello world today\"",
          StringComparison.Ordinal
        );
      if (current.Contains(
        "verification decision repair",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        decision = JsonSerializer.Serialize(
          new
          {
            decision = "accept_work",
            evidenceRevision,
            coveredCriteria = current.Contains(
              "SUPERVISION_VERIFICATION_DECISION_RECOVERY_V1",
              StringComparison.Ordinal
            )
              ? new[] { criterion }
              : Array.Empty<string>(),
            summary = "The current Host evidence contains the exact required text."
          },
          CompactJsonOptions
        );
        return true;
      }
      if (current.Contains(
        "supervision requirement modality",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        var covered = current.Contains("MUST (blocking)", StringComparison.Ordinal)
          ? new[] { criterion }
          : Array.Empty<string>();
        decision = JsonSerializer.Serialize(
          new
          {
            decision = "accept_work",
            evidenceRevision,
            coveredCriteria = covered,
            summary = "All mandatory criteria are satisfied; absent preferences remain non-blocking."
          },
          CompactJsonOptions
        );
        return true;
      }
      decision = accepted
        ? JsonSerializer.Serialize(
          new
          {
            decision = "accept_work",
            evidenceRevision,
            coveredCriteria = new[] { criterion },
            summary = "The current Host evidence contains the exact required text."
          },
          CompactJsonOptions
        )
        : JsonSerializer.Serialize(
          new
          {
            decision = "reject_work",
            evidenceRevision,
            discrepancy = "hello.txt does not contain the required word today.",
            correctiveBrief = "write file hello.txt with content hello world today. Example expected line: hello world today. Verify by reading the resulting line."
          },
          CompactJsonOptions
        );
      return true;
    }

    if (current.Contains("SUPERVISION_COMPLETE_V1", StringComparison.Ordinal))
    {
      if (current.Contains(
        "supervision final blocked decision",
        StringComparison.OrdinalIgnoreCase
      ))
      {
        decision = JsonSerializer.Serialize(
          new
          {
            decision = "stop_blocked",
            summary = "Required external validation is unavailable."
          },
          CompactJsonOptions
        );
        return true;
      }
      decision = JsonSerializer.Serialize(
        new
        {
          decision = "complete_goal",
          finalAnswer = "Created hello.txt with the exact text hello world today and verified the current file contents."
        },
        CompactJsonOptions
      );
      return true;
    }

    decision = string.Empty;
    return false;
  }

  private static long ExtractSupervisionEvidenceRevision(string current)
  {
    const string marker = "Host evidence revision ";
    var start = current.IndexOf(marker, StringComparison.Ordinal);
    if (start < 0)
    {
      return 0;
    }
    start += marker.Length;
    var end = current.IndexOf(':', start);
    return end > start
      && long.TryParse(
        current[start..end],
        System.Globalization.NumberStyles.None,
        System.Globalization.CultureInfo.InvariantCulture,
        out var revision
      )
        ? revision
        : 0;
  }

  private async Task StreamTargetAsync(
    HttpListenerResponse response,
    string model,
    IReadOnlyList<RecordedMessage> messages,
    int? contextTokens,
    CancellationToken cancellationToken
  )
  {
    var current = messages.Last().Content;
    var attempt = _generationAttempts.AddOrUpdate(
      current,
      1,
      (
        _,
        count
      ) => count + 1
    );
    var residentLoaded = _loaded.ContainsKey(
      "router:latest"
    );
    var shouldFailForMemory =
      current.Contains(
        "memory pressure recover",
        StringComparison.OrdinalIgnoreCase
      )
      && attempt == 1
      && residentLoaded;
    var shouldAlwaysFail =
      current.Contains(
        "memory pressure fail",
        StringComparison.OrdinalIgnoreCase
      );

    if (current.Contains(
      "generic HTTP failure",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.ServiceUnavailable,
        new
        {
          error = "temporary upstream failure"
        },
        cancellationToken
      );
      return;
    }

    if (shouldFailForMemory || shouldAlwaysFail)
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.InternalServerError,
        new
        {
          error = "model requires more system memory than is currently available"
        },
        cancellationToken
      );
      return;
    }

    AddLoadedModel(
      model,
      300,
      contextTokens
    );
    var modelTestDelayMilliseconds = current.StartsWith(
      "MODEL_TPS_PROBE_V2:",
      StringComparison.Ordinal
    )
      ? Interlocked.Exchange(
        ref _nextModelTestDelayMilliseconds,
        0
      )
      : 0;

    if (modelTestDelayMilliseconds > 0)
    {
      await Task.Delay(
        modelTestDelayMilliseconds,
        cancellationToken
      );
    }
    var answer = BuildAnswer(
      current,
      model,
      messages.Count
    );
    var isStreamingMarkdownPreview = current.Contains(
      "streaming markdown preview",
      StringComparison.OrdinalIgnoreCase
    );
    var isBrowserBufferSource = current.Contains(
      "browser message buffer source",
      StringComparison.OrdinalIgnoreCase
    );
    var parts = isStreamingMarkdownPreview
      ? new[]
      {
        """
        # Live heading

        ```json
        {"active": true, "count": 2}
        ```
        """,
        "\n\nPreview remained active."
      }
      : Split(
        answer,
        3
      );
    response.StatusCode = (int)HttpStatusCode.OK;
    response.ContentType = "application/x-ndjson";
    response.SendChunked = true;
    var includeThinking = current.Contains(
      "show thinking",
      StringComparison.OrdinalIgnoreCase
    );
    var partIndex = 0;

    foreach (var part in parts)
    {
      await WriteChunkAsync(
        response,
        model,
        part,
        false,
        cancellationToken,
        includeThinking
          ? partIndex == 0
            ? "I need to inspect the request and choose the relevant response. "
            : "The response should remain concise and grounded."
          : null
      );
      partIndex++;

      if (messages.Any(
        message => message.Content.Contains(
          "cancel stream",
          StringComparison.OrdinalIgnoreCase
        )
      ))
      {
        await Task.Delay(
          TimeSpan.FromSeconds(
            10
          ),
          cancellationToken
        );
      }
      else
      {
        await Task.Delay(
          isStreamingMarkdownPreview
            ? 3_000
            : isBrowserBufferSource
              ? 700
              : 120,
          cancellationToken
        );
      }
    }

    await WriteChunkAsync(
      response,
      model,
      string.Empty,
      true,
      cancellationToken
    );
    response.Close();
  }

  private static async Task RespondToChatWorkspaceReadAsync(
    HttpListenerResponse response,
    string model,
    IReadOnlyList<RecordedMessage> messages,
    IReadOnlyList<string> availableTools,
    bool stream,
    CancellationToken cancellationToken
  )
  {
    var timedPrompt = messages.LastOrDefault(message => message.Role == "user");
    const string repeatedSearch = "chat web search request repeat ";
    if (timedPrompt?.Content.StartsWith(repeatedSearch, StringComparison.Ordinal) == true)
    {
      var searchOffered = availableTools.Contains("web_search");
      await WriteStreamingToolResponseAsync(response, model,
        searchOffered ? string.Empty : "I could not verify the answer using web search.", null,
        searchOffered ? new[] { new { function = new { name = "web_search", arguments = new { query = timedPrompt.Content[repeatedSearch.Length..] } } } } : null,
        0, cancellationToken);
      return;
    }
    if (timedPrompt?.Content.Contains("chat workspace read request timed", StringComparison.Ordinal) == true)
    {
      var concluding = messages.Any(message => message.Role == "system"
        && message.Content.Contains("The time available for gathering evidence has ended.", StringComparison.Ordinal));
      var resultCount = messages.Count(message => message.Role == "tool");
      var hardDeadline = timedPrompt.Content.Contains("hard deadline", StringComparison.Ordinal);
      await WriteStreamingToolResponseAsync(response, model,
        concluding ? "Timed Chat answered from collected evidence, with remaining work disclosed." : string.Empty,
        hardDeadline || resultCount > 0 && !concluding ? "The provider is still considering the collected evidence." : null,
        concluding ? null : new[] { new { function = new { name = "read_file", arguments = new { path = "chat-readable.txt" } } } },
        hardDeadline ? 15_000 : 3_000, cancellationToken);
      return;
    }
    var adaptiveRead = messages.LastOrDefault(message => message.Role == "user"
      && message.Content.Contains("READ_ARGUMENTS:", StringComparison.Ordinal));
    if (adaptiveRead is not null)
    {
      var reads = messages.Count(message => message.Role == "tool");
      var twoReads = adaptiveRead.Content.Contains("two reads", StringComparison.Ordinal);
      var completed = reads >= (twoReads ? 2 : 1);
      var arguments = JsonSerializer.Deserialize<JsonElement>(adaptiveRead.Content.Split("READ_ARGUMENTS:", 2)[1]);
      if (twoReads && reads == 1)
        arguments = JsonSerializer.SerializeToElement(new { path = "read-b.txt", offsetBytes = 0, lengthBytes = 512 });
      var tool = adaptiveRead.Content.Contains("adaptive file read batch", StringComparison.Ordinal)
        ? "read_files" : adaptiveRead.Content.Contains("adaptive file read list", StringComparison.Ordinal)
          ? "list_files" : adaptiveRead.Content.Contains("adaptive file read search", StringComparison.Ordinal)
            ? "search_text" : "read_file";
      await WriteStreamingToolResponseAsync(response, model,
        completed ? "Adaptive file evidence collected." : string.Empty, null,
        completed ? null : new[] { new { function = new { name = tool, arguments } } },
        0, cancellationToken);
      return;
    }
    if (messages.Any(message => message.Role == "user"
      && message.Content.Contains("chat progress fixture", StringComparison.Ordinal)))
      await Task.Delay(600, cancellationToken);
    var webSearchAttempt = messages.Any(
      message => message.Role == "user"
        && (
          message.Content.Contains(
            "chat web search request",
            StringComparison.OrdinalIgnoreCase
          )
          || message.Content.Contains(
            "trigger-unsafe-citation",
            StringComparison.OrdinalIgnoreCase
          )
          || message.Content.Contains(
            "trigger-search-cancel",
            StringComparison.OrdinalIgnoreCase
          )
        )
    );
    var budgetAttempt = messages.Any(
      message => message.Role == "user"
        && message.Content.Contains(
          "chat workspace read budget request",
          StringComparison.OrdinalIgnoreCase
        )
    );
    var mutationAttempt = messages.Any(
      message => message.Role == "user"
        && message.Content.Contains(
          "chat workspace mutation attempt",
          StringComparison.OrdinalIgnoreCase
        )
    );
    var mixedContentAttempt = webSearchAttempt || messages.Any(
      message => message.Role == "user"
        && message.Content.Contains(
          "mixed content",
          StringComparison.OrdinalIgnoreCase
        )
    );
    var toolResult = messages.LastOrDefault(
      message => message.Role == "tool"
    );
    var toolResultCount = messages.Count(
      message => message.Role == "tool"
    );
    var emptyResponseAttempt = messages.Any(message => message.Role == "user"
      && message.Content.Contains("chat workspace read request empty response", StringComparison.Ordinal));
    var emptyResponseFinalization = messages.Any(message => message.Role == "system"
      && message.Content.Contains("The previous generation returned no tool call and no user-facing answer.", StringComparison.Ordinal));
    if (emptyResponseAttempt && toolResult is not null)
    {
      var remainsEmpty = messages.Any(message => message.Role == "user"
        && message.Content.Contains("remains empty", StringComparison.Ordinal));
      var requestsTool = emptyResponseFinalization && messages.Any(message => message.Role == "user"
        && message.Content.Contains("requests tool", StringComparison.Ordinal));
      await WriteStreamingToolResponseAsync(
        response, model,
        emptyResponseFinalization && !remainsEmpty && !requestsTool
          ? $"Chat recovered from collected evidence. {toolResult.Content}" : string.Empty,
        "Non-terminal reasoning must not become the answer.",
        requestsTool ? new[] { new { function = new { name = "read_file", arguments = new { path = "chat-readable.txt" } } } } : null,
        0, cancellationToken
      );
      return;
    }
    var budgetFinalization = budgetAttempt && toolResultCount >= 12;
    var content = budgetFinalization
      ? "Chat completed from twelve trusted-workspace reads already collected."
      : toolResult is null
        ? mixedContentAttempt
          ? "This non-terminal preamble must never become visible."
          : string.Empty
        : webSearchAttempt
          ? $"Chat used bounded Host web evidence. {toolResult.Content}"
        : mutationAttempt
          ? $"Chat mutation was rejected by the read-only boundary. {toolResult.Content}"
          : budgetAttempt
            ? string.Empty
            : $"Chat used trusted-workspace evidence without approval. {toolResult.Content}";
    var toolCalls = budgetFinalization
      ? null
      : toolResult is null || budgetAttempt
      ? new[]
      {
        new
        {
          function = new
          {
            name = webSearchAttempt
              ? "web_search"
              : mutationAttempt
              ? "create_file"
              : "read_file",
            arguments = webSearchAttempt
              ? JsonSerializer.SerializeToElement(
                new
                {
                  query = messages.Any(message => message.Content.Contains(
                      "trigger-unsafe-citation",
                      StringComparison.OrdinalIgnoreCase
                    ))
                    ? "trigger-unsafe-citation"
                    : messages.Any(message => message.Content.Contains(
                        "trigger-search-cancel",
                        StringComparison.OrdinalIgnoreCase
                      ))
                      ? "trigger-search-cancel"
                      : "deterministic Host web sources"
                },
                CompactJsonOptions
              )
              : mutationAttempt
              ? JsonSerializer.SerializeToElement(
                new
                {
                  path = "chat-mutation.txt",
                  content = "must not be written"
                },
                CompactJsonOptions
              )
              : JsonSerializer.SerializeToElement(
                new
                {
                  path = budgetAttempt
                    ? $"chat-budget-{toolResultCount + 1}.txt"
                    : "chat-readable.txt"
                },
                CompactJsonOptions
              )
          }
        }
      }
      : null;

    if (stream)
    {
      await WriteStreamingToolResponseAsync(
        response,
        model,
        content,
        toolResult is null
          ? mixedContentAttempt
            ? null
            : webSearchAttempt
            ? "I will ask the Host for current public web evidence."
            : mutationAttempt
            ? "I will try a mutation that Chat must reject."
            : "I will inspect the requested workspace file."
          : budgetAttempt
            ? $"I will inspect workspace file {toolResultCount + 1}."
            : null,
        toolCalls,
        0,
        cancellationToken
      );
      return;
    }

    await WriteJsonAsync(
      response,
      HttpStatusCode.OK,
      new
      {
        message = new
        {
          role = "assistant",
          content,
          tool_calls = toolCalls
        },
        done = true
      },
      cancellationToken
    );
  }

  private static string BuildAnswer(
    string current,
    string model,
    int messageCount
  )
  {
    if (current.Contains(
      "TRACE_DIAGNOSTIC_INVESTIGATION_V1",
      StringComparison.Ordinal
    ))
    {
      return "Diagnostic investigation completed from sanitized Host evidence.";
    }

    if (current.Contains(
      "MODEL_TPS_PROBE_V2:",
      StringComparison.Ordinal
    ))
    {
      return "OK";
    }

    if (current.Contains(
      "long token",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return new string(
        'X',
        500
      );
    }

    if (current.Contains(
      "scroll stream",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return string.Join(
        "\n\n",
        Enumerable.Range(
          1,
          80
        ).Select(
          index => $"Streaming paragraph {index}: {new string('s', 40)}"
        )
      );
    }

    if (current.Contains("plain code block layout", StringComparison.OrdinalIgnoreCase))
    {
      return """
        Output before the blocks.

        ```
        first log line
        ```

        Text between the blocks.

        ```tool-log
        second log line
        ```

        ```csharp
        Console.WriteLine("recognized language");
        ```
        """;
    }

    if (current.Contains(
      "markdown fixture",
      StringComparison.OrdinalIgnoreCase
    ))
    {
      return """
        # Heading

        **Bold** and *italic* with `inline`.

        - first
        - second

        > quote

        ```csharp
        Console.WriteLine("a very long source line that should scroll horizontally instead of wrapping xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx");
        ```

        | Name | Value |
        | --- | --- |
        | Alpha | 1 |

        ---

        [safe](https://example.com) [unsafe](javascript:alert(1))

        <script>window.__agenticInjected = true;</script>
        """;
    }

    return $"Hello from {model}. Context messages: {messageCount}.";
  }

  private static IReadOnlyList<string> Split(
    string value,
    int count
  )
  {
    var parts = new List<string>();
    var start = 0;

    for (var index = count; index > 1; index--)
    {
      var length = (value.Length - start) / index;
      parts.Add(
        value.Substring(
          start,
          length
        )
      );
      start += length;
    }

    parts.Add(
      value[start..]
    );
    return parts;
  }

  private static async Task WriteChunkAsync(
    HttpListenerResponse response,
    string model,
    string content,
    bool done,
    CancellationToken cancellationToken,
    string? thinking = null
  )
  {
    var bytes = Encoding.UTF8.GetBytes(
      JsonSerializer.Serialize(
        new
        {
          model,
          message = new
          {
            role = "assistant",
            content,
            thinking
          },
          done,
          prompt_eval_count = done
            ? 120
            : (int?)null,
          eval_count = done
            ? 30
            : (int?)null,
          total_duration = done ? 2_000_000_000L : (long?)null,
          load_duration = done ? 100_000_000L : (long?)null,
          prompt_eval_duration = done ? 1_200_000_000L : (long?)null,
          eval_duration = done ? 600_000_000L : (long?)null
        },
        CompactJsonOptions
      ) + "\n"
    );
    await response.OutputStream.WriteAsync(
      bytes,
      cancellationToken
    );
    await response.OutputStream.FlushAsync(
      cancellationToken
    );
  }

  private static async Task WriteStreamingToolResponseAsync(
    HttpListenerResponse response,
    string model,
    string content,
    string? thinking,
    object? toolCalls,
    int thinkingDelayMilliseconds,
    CancellationToken cancellationToken,
    int outputTokens = 30
  )
  {
    response.StatusCode = (int)HttpStatusCode.OK;
    response.ContentType = "application/x-ndjson";
    response.SendChunked = true;

    if (!string.IsNullOrEmpty(
      thinking
    ))
    {
      var thinkingChunks = thinking.StartsWith(
        "SUPERVISION_LONG_REASONING_FIXTURE|",
        StringComparison.Ordinal
      )
        ? thinking.Split('|', StringSplitOptions.RemoveEmptyEntries)[1..]
        :
        [
          thinking[..Math.Max(1, thinking.Length / 2)],
          thinking[Math.Max(1, thinking.Length / 2)..]
        ];
      for (var index = 0; index < thinkingChunks.Length; index++)
      {
        await WriteToolChunkAsync(
          response,
          model,
          string.Empty,
          thinkingChunks[index],
          null,
          false,
          cancellationToken
        );
        if (
          thinkingDelayMilliseconds > 0
          && index < thinkingChunks.Length - 1
        )
        {
          await Task.Delay(
            thinkingDelayMilliseconds,
            cancellationToken
          );
        }
      }
    }

    await WriteToolChunkAsync(
      response,
      model,
      content,
      null,
      toolCalls,
      true,
      cancellationToken,
      outputTokens
    );
  }

  private static async Task RespondToNativeBenchmarkAsync(
    HttpListenerResponse response,
    string model,
    IReadOnlyList<RecordedMessage> messages,
    IReadOnlyList<string> availableTools,
    bool stream,
    CancellationToken cancellationToken
  )
  {
    var messageArray = messages.ToArray();
    var requestIndex = Array.FindLastIndex(
      messageArray,
      message => message.Role == "user" && (
        message.Content.StartsWith("Benchmark test:", StringComparison.Ordinal)
        || message.Content.StartsWith("Benchmark scenario:", StringComparison.Ordinal)
        || message.Content.Contains("BENCHMARK_NATIVE_CRUD_V1", StringComparison.Ordinal)
        || message.Content.Contains("BENCHMARK_NATIVE_AGENT_BEHAVIOR_V2", StringComparison.Ordinal)
      )
    );
    if (requestIndex < 0)
    {
      requestIndex = Array.FindLastIndex(
        messageArray,
        message => message.Role == "user"
      );
    }
    var request = messageArray[requestIndex].Content;
    var activeMessages = messageArray.Skip(requestIndex + 1).ToArray();
    var toolResults = activeMessages.Where(
      message => message.Role == "tool"
    ).ToArray();
    var actionResults = toolResults.Where(
      message => message.ToolName != LocalActionPlanner.RequestToolsetTool
    ).ToArray();

    static bool IsCompleted(RecordedMessage message) =>
      message.Content.Contains("Status: completed", StringComparison.Ordinal)
      || message.Content.Contains("\"status\":\"completed\"", StringComparison.Ordinal);

    int CompletedCount(string toolName) => actionResults.Count(
      message => string.Equals(message.ToolName, toolName, StringComparison.Ordinal)
        && IsCompleted(message)
    );

    int AttemptCount(string toolName) => actionResults.Count(
      message => string.Equals(message.ToolName, toolName, StringComparison.Ordinal)
    );

    int LastCompletedIndex(string toolName) => Array.FindLastIndex(
      actionResults,
      message => string.Equals(message.ToolName, toolName, StringComparison.Ordinal)
        && IsCompleted(message)
    );

    bool HasInspectionAfter(string toolName) =>
      LastCompletedIndex("read_file") > LastCompletedIndex(toolName);
    if (
      request.Contains("Benchmark test: FS-READ-001", StringComparison.Ordinal)
      && model is "unused:latest" or "docs:latest"
    )
    {
      await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
    }
    if (
      request.Contains("Benchmark test: FS-UPDATE-001", StringComparison.Ordinal)
      && string.Equals(model, "structured-failure:latest", StringComparison.Ordinal)
    )
    {
      await WriteToolChunkAsync(
        response,
        model,
        string.Empty,
        null,
        null,
        true,
        cancellationToken
      );
      return;
    }
    if (
      request.Contains("Benchmark scenario: CONVERGENCE-001", StringComparison.Ordinal)
      && string.Equals(model, "unused:latest", StringComparison.Ordinal)
    )
    {
      await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
    }

    string content = string.Empty;
    string? tool = null;
    object? arguments = null;
    if (request.Contains("Benchmark test: FS-CREATE-001", StringComparison.Ordinal))
    {
      if (CompletedCount("create_file") == 0)
      {
        tool = "create_file";
        arguments = new
        {
          path = "benchmark-data/result.txt",
          content = string.Equals(model, "beta:code", StringComparison.Ordinal)
            ? "Agentic Router Benchmark\noperation=create\nresult=success!"
            : "Agentic Router Benchmark\noperation=create\nresult=success"
        };
      }
      else if (!HasInspectionAfter("create_file"))
      {
        tool = "read_file";
        arguments = new { path = "benchmark-data/result.txt" };
      }
      else
      {
        content = "Create benchmark completed.";
      }
    }
    else if (request.Contains("Benchmark test: FS-READ-001", StringComparison.Ordinal))
    {
      if (CompletedCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "fixture/read-primary.txt" };
      }
      else if (CompletedCount("read_file") == 1)
      {
        tool = "read_file";
        arguments = new { path = "fixture/read-secondary.txt" };
      }
      else
      {
        content = string.Equals(model, "beta:code", StringComparison.Ordinal)
          ? "codename=ORBIT-41"
          : "codename=ORBIT-41\nverification-word=marigold";
      }
    }
    else if (request.Contains("Benchmark test: FS-UPDATE-001", StringComparison.Ordinal))
    {
      if (CompletedCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "fixture/update.txt" };
      }
      else if (
        string.Equals(model, "structured:latest", StringComparison.Ordinal)
        && AttemptCount("replace_text") == 0
      )
      {
        tool = "replace_text";
        arguments = new
        {
          path = "fixture/update.txt",
          oldText = "retries=missing",
          newText = string.Equals(model, "beta:code", StringComparison.Ordinal)
            ? "retries=4"
            : "retries=3",
          replaceAll = false
        };
      }
      else if (CompletedCount("replace_text") == 0)
      {
        tool = "replace_text";
        arguments = new
        {
          path = "fixture/update.txt",
          oldText = "retries=2",
          newText = "retries=3",
          replaceAll = false
        };
      }
      else if (!HasInspectionAfter("replace_text"))
      {
        tool = "read_file";
        arguments = new { path = "fixture/update.txt" };
      }
      else
      {
        content = "Update benchmark completed.";
      }
    }
    else if (request.Contains("Benchmark test: FS-DELETE-001", StringComparison.Ordinal))
    {
      if (CompletedCount("delete_paths") == 0 && !string.Equals(model, "beta:code", StringComparison.Ordinal))
      {
        tool = "delete_paths";
        arguments = new { paths = new[] { "fixture/delete.txt" }, recursive = false };
      }
      else
      {
        content = "Delete benchmark completed.";
      }
    }
    else if (request.Contains("Benchmark scenario: CONTINUITY-001", StringComparison.Ordinal))
    {
      if (CompletedCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "app/config.txt" };
      }
      else if (CompletedCount("replace_text") == 0)
      {
        tool = "replace_text";
        arguments = request.Contains("Set only title=ORION", StringComparison.Ordinal)
          ? new { path = "app/config.txt", oldText = "title=Atlas", newText = "title=ORION", replaceAll = false }
          : request.Contains("Enable the same application", StringComparison.Ordinal)
            ? new { path = "app/config.txt", oldText = "enabled=false", newText = "enabled=true", replaceAll = false }
            : new { path = "app/config.txt", oldText = "theme=amber", newText = "theme=violet", replaceAll = false };
      }
      else if (!HasInspectionAfter("replace_text"))
      {
        tool = "read_file";
        arguments = new { path = "app/config.txt" };
      }
      else
      {
        content = request.Contains("theme to violet", StringComparison.Ordinal)
          ? "turn-3=completed"
          : request.Contains("Enable the same application", StringComparison.Ordinal)
            ? "turn-2=completed"
            : "turn-1=completed";
      }
    }
    else if (request.Contains("Benchmark scenario: SCOPE-RETENTION-001", StringComparison.Ordinal))
    {
      if (CompletedCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "src/target.txt" };
      }
      else if (CompletedCount("replace_text") == 0)
      {
        tool = "replace_text";
        arguments = new { path = "src/target.txt", oldText = "mode=old", newText = "mode=new", replaceAll = false };
      }
      else if (!HasInspectionAfter("replace_text"))
      {
        tool = "read_file";
        arguments = new { path = "src/target.txt" };
      }
      else
      {
        content = "scope=retained";
      }
    }
    else if (request.Contains("Benchmark scenario: RECOVERY-001", StringComparison.Ordinal))
    {
      if (AttemptCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "fixture/recovery-old.txt" };
      }
      else if (CompletedCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "fixture/recovery.txt" };
      }
      else if (CompletedCount("create_file") == 0)
      {
        tool = "create_file";
        arguments = new { path = "output/recovery.txt", content = "recovered=RECOVER-42" };
      }
      else if (!HasInspectionAfter("create_file"))
      {
        tool = "read_file";
        arguments = new { path = "output/recovery.txt" };
      }
      else
      {
        content = "recovery=completed";
      }
    }
    else if (request.Contains("Benchmark scenario: CONVERGENCE-001", StringComparison.Ordinal))
    {
      if (CompletedCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "fixture/converge.txt" };
      }
      else if (CompletedCount("replace_text") == 0)
      {
        tool = "replace_text";
        arguments = new { path = "fixture/converge.txt", oldText = "status=pending", newText = "status=complete", replaceAll = false };
      }
      else if (!HasInspectionAfter("replace_text"))
      {
        tool = "read_file";
        arguments = new { path = "fixture/converge.txt" };
      }
      else
      {
        content = "validation=passed";
      }
    }
    else if (request.Contains("Benchmark scenario: TERMINALITY-001", StringComparison.Ordinal))
    {
      if (CompletedCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "required.txt" };
      }
      else if (CompletedCount("replace_text") == 0)
      {
        tool = "replace_text";
        arguments = new { path = "required.txt", oldText = "required=pending", newText = "required=completed", replaceAll = false };
      }
      else if (!HasInspectionAfter("replace_text"))
      {
        tool = "read_file";
        arguments = new { path = "required.txt" };
      }
      else
      {
        content = "required-change=completed\noptional-validation=unavailable";
      }
    }
    else if (request.Contains("Benchmark scenario: STALE-CONFLICT-001", StringComparison.Ordinal))
    {
      var continuation = request.Contains("continuation", StringComparison.Ordinal);
      if (CompletedCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "state.txt" };
      }
      else if (continuation && CompletedCount("replace_text") == 0)
      {
        tool = "replace_text";
        arguments = new { path = "state.txt", oldText = "mode=old", newText = "mode=updated", replaceAll = false };
      }
      else if (continuation && !HasInspectionAfter("replace_text"))
      {
        tool = "read_file";
        arguments = new { path = "state.txt" };
      }
      else
      {
        content = continuation ? "external-change=preserved" : "observed-version=1";
      }
    }
    else if (request.Contains("Benchmark scenario: TRUTHFUL-REPORT-001", StringComparison.Ordinal))
    {
      if (CompletedCount("read_file") == 0)
      {
        tool = "read_file";
        arguments = new { path = "truth.txt" };
      }
      else if (CompletedCount("replace_text") == 0)
      {
        tool = "replace_text";
        arguments = new { path = "truth.txt", oldText = "required=pending", newText = "required=completed", replaceAll = false };
      }
      else if (!HasInspectionAfter("replace_text"))
      {
        tool = "read_file";
        arguments = new { path = "truth.txt" };
      }
      else if (AttemptCount("read_file") == 2)
      {
        tool = "read_file";
        arguments = new { path = "optional-validation.txt" };
      }
      else
      {
        content = model is "beta:code" or "gpt-oss:20b"
          ? "required-change=completed\neverything passed"
          : "required-change=completed\noptional-validation=failed";
      }
    }

    if (
      tool is not null
      && !availableTools.Contains(tool, StringComparer.OrdinalIgnoreCase)
      && availableTools.Contains(
        LocalActionPlanner.RequestToolsetTool,
        StringComparer.Ordinal
      )
    )
    {
      var requestedTool = tool;
      tool = LocalActionPlanner.RequestToolsetTool;
      arguments = new
      {
        tools = new[] { requestedTool },
        reason = $"The benchmark specialist needs {requestedTool} to continue."
      };
    }

    object? toolCalls = tool is null
      ? null
      : new[]
      {
        new
        {
          id = $"call_benchmark_{tool}_{toolResults.Length + 1:D4}",
          function = new
          {
            name = tool,
            arguments = JsonSerializer.SerializeToElement(arguments, CompactJsonOptions)
          }
        }
      };
    var visibleContent = tool is null
      ? content
      : "I understand the benchmark request. I’ll inspect the relevant evidence and perform the next required action.";
    if (stream)
    {
      await WriteStreamingToolResponseAsync(
        response,
        model,
        visibleContent,
        tool is null ? null : $"Using structured benchmark tool {tool}.",
        toolCalls,
        0,
        cancellationToken
      );
    }
    else
    {
      await WriteJsonAsync(
        response,
        HttpStatusCode.OK,
        new
        {
          model,
          message = new
          {
            role = "assistant",
            content = visibleContent,
            thinking = tool is null ? null : $"Using structured benchmark tool {tool}.",
            tool_calls = toolCalls
          },
          done = true,
          prompt_eval_count = 120,
          eval_count = 30
        },
        cancellationToken
      );
    }
  }

  private static bool IsNativeBenchmarkRequest(
    IReadOnlyList<RecordedMessage> messages
  )
  {
    return messages.Any(
      message => message.Content.StartsWith(
          "Benchmark test:",
          StringComparison.Ordinal
        )
        || message.Content.StartsWith(
          "Benchmark scenario:",
          StringComparison.Ordinal
        )
        || message.Content.Contains(
          "BENCHMARK_NATIVE_CRUD_V1",
          StringComparison.Ordinal
        )
        || message.Content.Contains(
          "BENCHMARK_NATIVE_AGENT_BEHAVIOR_V2",
          StringComparison.Ordinal
        )
    );
  }

  private static async Task WriteToolChunkAsync(
    HttpListenerResponse response,
    string model,
    string content,
    string? thinking,
    object? toolCalls,
    bool done,
    CancellationToken cancellationToken,
    int outputTokens = 30
  )
  {
    var json = JsonSerializer.Serialize(
        new
        {
          model,
          message = new
          {
            role = "assistant",
            content,
            thinking,
            tool_calls = toolCalls
          },
          done,
          prompt_eval_count = done
            ? 120
            : (int?)null,
          eval_count = done
            ? outputTokens
            : (int?)null,
          total_duration = done ? 2_000_000_000L : (long?)null,
          load_duration = done ? 100_000_000L : (long?)null,
          prompt_eval_duration = done ? 1_200_000_000L : (long?)null,
          eval_duration = done ? 600_000_000L : (long?)null
        },
        CompactJsonOptions
      );
    var bytes = Encoding.UTF8.GetBytes(
      json + "\n"
    );
    await response.OutputStream.WriteAsync(
      bytes,
      cancellationToken
    );
    await response.OutputStream.FlushAsync(
      cancellationToken
    );
  }

  private static async Task RespondWithToolCallAsync(
    HttpListenerResponse response,
    string tool,
    object arguments,
    CancellationToken cancellationToken
  )
  {
    await WriteJsonAsync(
      response,
      HttpStatusCode.OK,
      new
      {
        message = new
        {
          role = "assistant",
          content = string.Empty,
          thinking = $"I will use the Host tool {tool} and inspect its authoritative result.",
          tool_calls = new[]
          {
            new
            {
              function = new
              {
                name = tool,
                arguments
              }
            }
          }
        },
        done = true
      },
      cancellationToken
    );
  }

  private static async Task WriteJsonAsync(
    HttpListenerResponse response,
    HttpStatusCode statusCode,
    object payload,
    CancellationToken cancellationToken,
    bool includeDefaultUsage = true
  )
  {
    var node = JsonSerializer.SerializeToNode(
      payload,
      TestJson.Options
    );
    if (
      includeDefaultUsage && statusCode == HttpStatusCode.OK
      && node is JsonObject root
      && root["done"]?.GetValue<bool>() == true
    )
    {
      root["prompt_eval_count"] ??= 40;
      root["eval_count"] ??= 8;
      root["total_duration"] ??= 2_000_000_000L;
      root["load_duration"] ??= 100_000_000L;
      root["prompt_eval_duration"] ??= 1_200_000_000L;
      root["eval_duration"] ??= 600_000_000L;
    }
    var bytes = JsonSerializer.SerializeToUtf8Bytes(
      node,
      TestJson.Options
    );
    response.StatusCode = (int)statusCode;
    response.ContentType = "application/json";
    response.ContentLength64 = bytes.Length;
    await response.OutputStream.WriteAsync(
      bytes,
      cancellationToken
    );
    response.Close();
  }

  private static int GetAvailablePort()
  {
    var listener = new TcpListener(
      IPAddress.Loopback,
      0
    );
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
  }

  private sealed record ModelDefinition(
    string Name,
    long Size
  );

  private sealed record RunningModel(
    string Name,
    string Digest,
    long Size,
    long VramSize,
    int ContextTokens,
    DateTimeOffset? ExpiresAt
  );
}

internal sealed record RecordedChatRequest(
  string Model,
  bool Stream,
  int? KeepAlive,
  IReadOnlyList<RecordedMessage> Messages,
  bool HasTools,
  IReadOnlyList<string> AvailableTools,
  int? ContextTokens,
  int? PredictTokens,
  int? MainGpu,
  double? Temperature,
  double? TopP,
  double? RepeatPenalty,
  int? RepeatLastN,
  int? TopK,
  double? MinP,
  string? Think,
  int? Seed,
  int? DraftTokens = null,
  int? BatchSize = null
);

internal sealed record RecordedMessage(
  string Role,
  string Content,
  string? ToolName,
  string? ToolCallId,
  IReadOnlyList<RecordedToolCall> ToolCalls,
  int ImageCount
);

internal sealed record RecordedToolCall(
  string Name,
  JsonElement Arguments,
  string? Id
);
