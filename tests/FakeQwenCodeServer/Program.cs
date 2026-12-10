using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;

if (args.Contains("--version", StringComparer.Ordinal))
{
  Console.WriteLine("0.21.13-fake");
  return;
}

var serveIndex = Array.IndexOf(args, "serve");
var mcpConfigIndex = Array.IndexOf(args, "--mcp-config");
if (serveIndex != 0 || mcpConfigIndex >= 0 || args.Contains("--safe-mode", StringComparer.Ordinal))
{
  Environment.ExitCode = 2;
  return;
}

var port = ValueAfter("--port");
var workspace = ValueAfter("--workspace") ?? string.Empty;
if (!int.TryParse(port, out var parsedPort) || parsedPort <= 0 || workspace.Length == 0)
{
  Environment.ExitCode = 2;
  return;
}

var token = Environment.GetEnvironmentVariable("QWEN_SERVER_TOKEN") ?? string.Empty;
var qwenHome = Environment.GetEnvironmentVariable("QWEN_HOME") ?? string.Empty;
var runtime = Directory.GetParent(qwenHome)?.Name == "supervised"
  ? Directory.GetParent(qwenHome)!.Parent!.FullName : qwenHome;
var settingsPath = Path.Combine(qwenHome, "settings.json");
Directory.CreateDirectory(runtime);
await File.WriteAllTextAsync(
  Path.Combine(runtime, "fake-qwen-process-id.txt"),
  Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)
);
var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
builder.WebHost.UseUrls($"http://127.0.0.1:{parsedPort}");
var app = builder.Build();
var sessions = new ConcurrentDictionary<string, FakeSession>(StringComparer.Ordinal);
var permissions = new ConcurrentDictionary<string, PendingPermission>(StringComparer.Ordinal);
var sessionNumber = 0;
var startupResponsesRemaining = 1;
var inventoryStartupResponsesRemaining = 1;
var maximumSessions = int.TryParse(ValueAfter("--max-sessions"), out var parsedMaximumSessions)
  ? parsedMaximumSessions
  : int.MaxValue;

app.Use(async (context, next) =>
{
  if (!string.Equals(
    context.Request.Headers.Authorization.ToString(),
    $"Bearer {token}",
    StringComparison.Ordinal
  ))
  {
    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    return;
  }
  await next();
});

app.MapGet("/health", () => Results.Json(new { status = "ok" }));
app.MapGet("/capabilities", () => Results.Json(new
{
  v = 1,
  protocolVersions = new { current = "v1", supported = new[] { "v1" } },
  qwenCodeVersion = "0.21.13-fake",
  mode = "http-bridge",
  features = new[]
  {
    "session_create",
    "session_scope_override",
    "session_prompt",
    "session_cancel",
    "session_events",
    "typed_event_schema",
    "session_set_model",
    "session_permission_vote",
    "session_mid_turn_message_mutation",
    "session_mid_turn_message_query",
    "session_context",
    "session_close",
    "workspace_providers",
    "require_auth"
  },
  workspaceCwd = workspace,
  policy = new { permission = "first-responder" }
}));

app.MapGet("/workspace/{id}/sessions", (string id) =>
{
  if (Interlocked.Exchange(ref inventoryStartupResponsesRemaining, 0) == 1)
  {
    return Results.Json(
      new { error = "Daemon runtime is still starting", code = "daemon_runtime_starting" },
      statusCode: StatusCodes.Status503ServiceUnavailable
    );
  }
  if (!string.Equals(
    Path.GetFullPath(id),
    Path.GetFullPath(workspace),
    StringComparison.OrdinalIgnoreCase
  ))
  {
    return Results.BadRequest(new { code = "workspace_mismatch" });
  }
  return Results.Json(new
  {
    sessions = sessions.Values
      .OrderBy(session => session.CreatedAt)
      .Select(session => new
      {
        sessionId = session.Id,
        workspaceCwd = session.Cwd,
        createdAt = session.CreatedAt,
        updatedAt = session.CreatedAt,
        clientCount = 1,
        hasActivePrompt = false,
        isArchived = false
      })
      .ToArray()
  });
});

app.MapPost("/session", async (HttpContext context) =>
{
  if (Interlocked.Exchange(ref startupResponsesRemaining, 0) == 1)
  {
    return Results.Json(
      new { error = "Daemon runtime is still starting", code = "daemon_runtime_starting" },
      statusCode: StatusCodes.Status503ServiceUnavailable
    );
  }
  if (sessions.Count >= maximumSessions)
  {
    return Results.Json(
      new
      {
        error = $"Session limit reached ({maximumSessions})",
        code = "session_limit_exceeded",
        limit = maximumSessions,
        scope = "workspace"
      },
      statusCode: StatusCodes.Status503ServiceUnavailable
    );
  }
  var failedRecoverySetup = Path.Combine(runtime, "fail-context-setup");
  if (File.Exists(failedRecoverySetup))
  {
    File.Delete(failedRecoverySetup);
    return Results.Json(new { code = "fixture_setup_failed" }, statusCode: 500);
  }
  using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
  var selectedAuthType = settings.RootElement
    .GetProperty("security")
    .GetProperty("auth")
    .GetProperty("selectedType")
    .GetString();
  var providerEnvKey = settings.RootElement
    .GetProperty("modelProviders")
    .GetProperty("openai")[0]
    .GetProperty("envKey")
    .GetString();
  var providerCredentialConfigured = !string.IsNullOrWhiteSpace(providerEnvKey)
    && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(providerEnvKey));
  if (!string.Equals(selectedAuthType, "openai", StringComparison.Ordinal)
    || !providerCredentialConfigured)
  {
    return Results.Json(
      new
      {
        error = "Authentication required: Use Qwen Code CLI to authenticate first.",
        code = -32000
      },
      statusCode: StatusCodes.Status500InternalServerError
    );
  }
  using var body = await JsonDocument.ParseAsync(context.Request.Body);
  var cwd = body.RootElement.GetProperty("cwd").GetString() ?? string.Empty;
  var scope = body.RootElement.GetProperty("sessionScope").GetString();
  if (!string.Equals(Path.GetFullPath(cwd), Path.GetFullPath(workspace), StringComparison.OrdinalIgnoreCase)
    || !string.Equals(scope, "thread", StringComparison.Ordinal))
  {
    return Results.BadRequest(new { code = "workspace_mismatch" });
  }
  var id = $"qwen-session-{Environment.ProcessId}-{Interlocked.Increment(ref sessionNumber)}";
  var requestedClientId = context.Request.Headers["X-Qwen-Client-Id"].ToString();
  var clientId = $"client_{Guid.NewGuid():D}";
  var model = settings.RootElement.GetProperty("model").GetProperty("name").GetString()
    ?? string.Empty;
  var modelRouteId = $"$qwen-route|openai|{model}";
  var baseUrl = settings.RootElement.GetProperty("modelProviders")
    .GetProperty("openai")[0]
    .GetProperty("baseUrl")
    .GetString();
  var session = new FakeSession(id, clientId, cwd)
  {
    Model = model,
    ModelRouteId = modelRouteId
  };
  sessions[id] = session;
  await WriteMarkerAsync("fake-qwen-session.json", new
  {
    sessionId = id,
    requestedClientId,
    assignedClientId = clientId,
    cwd,
    sessionScope = scope,
    tokenConfigured = token.Length > 0,
    selectedAuthType,
    providerEnvKey,
    providerCredentialConfigured,
    args,
    qwenHome,
    systemSettingsPath = Environment.GetEnvironmentVariable("QWEN_CODE_SYSTEM_SETTINGS_PATH")
  });
  await WriteMarkerAsync("fake-qwen-model.json", new
  {
    sessionId = id,
    clientId,
    model,
    modelRouteId,
    source = "initial-settings",
    settings = await File.ReadAllTextAsync(settingsPath)
  });
  return Results.Json(new { sessionId = id, workspaceCwd = cwd, attached = false, clientId });
});

app.MapPost("/session/{sessionId}/model", async (string sessionId, HttpContext context) =>
{
  if (!sessions.TryGetValue(sessionId, out var session))
  {
    return Results.NotFound();
  }
  if (!HasRegisteredClient(context, session))
  {
    return InvalidClient(session, context);
  }
  return Results.Conflict(new
  {
    code = "unexpected_model_switch",
    error = "The fake forbids redundant model mutation after session creation."
  });
});

app.MapGet("/workspace/providers", async () =>
{
  var session = sessions.Values.FirstOrDefault();
  if (session is null)
  {
    return Results.Json(new
    {
      v = 1,
      workspaceCwd = workspace,
      initialized = false,
      providers = Array.Empty<object>()
    });
  }
  using var settings = JsonDocument.Parse(
    await File.ReadAllTextAsync(settingsPath)
  );
  var baseUrl = settings.RootElement.GetProperty("modelProviders")
    .GetProperty("openai")[0]
    .GetProperty("baseUrl")
    .GetString();
  return Results.Json(new
  {
    v = 1,
    workspaceCwd = workspace,
    initialized = true,
    current = new
    {
      authType = "openai",
      modelId = session.ModelRouteId,
      baseUrl
    },
    providers = new[]
    {
      new
      {
        kind = "model_provider",
        status = "ok",
        authType = "openai",
        current = true,
        models = new[]
        {
          new
          {
            modelId = session.ModelRouteId,
            baseModelId = session.Model,
            name = session.Model,
            baseUrl,
            isCurrent = true,
            isRuntime = false
          }
        }
      }
    }
  });
});

app.MapGet("/session/{sessionId}/context", (string sessionId, HttpContext context) =>
{
  if (!sessions.TryGetValue(sessionId, out var session))
  {
    return Results.NotFound();
  }
  if (!HasRegisteredClient(context, session))
  {
    return InvalidClient(session, context);
  }
  return Results.Json(new
  {
    v = 1,
    sessionId,
    workspaceCwd = session.Cwd,
    state = new
    {
      models = new
      {
        currentModelId = session.ModelRouteId,
        availableModels = new[] { new { modelId = session.ModelRouteId, name = session.Model } }
      },
      modes = new { },
      configOptions = File.Exists(Path.Combine(runtime, "fake-qwen-no-reasoning.txt"))
        ? Array.Empty<object>()
        : new object[]
        {
          new
          {
            id = "reasoning_effort",
            options = new[] { "none", "low", "medium", "high" }.Select(value => new { value }).ToArray()
          }
        }
    }
  });
});

app.MapGet("/session/{sessionId}/events", async (string sessionId, HttpContext context) =>
{
  await File.AppendAllTextAsync(Path.Combine(Environment.CurrentDirectory, "fake-qwen-event-opens.jsonl"),
    JsonSerializer.Serialize(new { sessionId, lastEventId = context.Request.Headers["Last-Event-ID"].ToString() }) + "\n");
  var expiryFixture = Path.Combine(Environment.CurrentDirectory, "fake-qwen-expiry-mode.txt");
  if (File.Exists(expiryFixture))
  {
    var mode = await File.ReadAllTextAsync(expiryFixture);
    if (mode != "always") File.Delete(expiryFixture);
    if (mode is "once" or "always") sessions.TryRemove(sessionId, out _);
    context.Response.StatusCode = StatusCodes.Status404NotFound;
    await context.Response.WriteAsJsonAsync(new
    {
      code = mode == "unrelated" ? "route_not_found" : "session_not_found",
      sessionId = mode == "wrong-id" ? "different-session" : sessionId
    });
    return;
  }
  if (!sessions.TryGetValue(sessionId, out var session))
  {
    context.Response.StatusCode = StatusCodes.Status404NotFound;
    return;
  }
  if (!HasRegisteredClient(context, session))
  {
    context.Response.StatusCode = StatusCodes.Status400BadRequest;
    await context.Response.WriteAsJsonAsync(InvalidClientBody(session, context));
    return;
  }
  var subscriberId = Guid.NewGuid();
  var channel = Channel.CreateUnbounded<string>();
  lock (session.Replay)
  {
    session.Subscribers[subscriberId] = channel;
    if (long.TryParse(context.Request.Headers["Last-Event-ID"], out var cursor))
    {
      if (session.ReplayGap)
        channel.Writer.TryWrite(JsonSerializer.Serialize(new { type = "state_resync_required", data = new { reason = "ring_evicted" } }));
      else
        foreach (var frame in session.Replay.Where(frame => frame.Id >= cursor)) channel.Writer.TryWrite(frame.Payload);
    }
  }
  context.Response.ContentType = "text/event-stream";
  try
  {
    await context.Response.StartAsync(context.RequestAborted);
    await context.Response.WriteAsync(": connected\n\n", context.RequestAborted);
    await context.Response.Body.FlushAsync(context.RequestAborted);
    await foreach (var frame in channel.Reader.ReadAllAsync(context.RequestAborted))
    {
      await context.Response.WriteAsync($"data: {frame}\n\n", context.RequestAborted);
      await context.Response.Body.FlushAsync(context.RequestAborted);
    }
  }
  finally
  {
    session.Subscribers.TryRemove(subscriberId, out _);
  }
});

app.MapPost("/session/{sessionId}/config-option", async (string sessionId, HttpContext context) =>
{
  if (!sessions.TryGetValue(sessionId, out var session))
  {
    return Results.NotFound();
  }
  if (!HasRegisteredClient(context, session))
  {
    return InvalidClient(session, context);
  }
  using var body = await JsonDocument.ParseAsync(context.Request.Body);
  var configId = body.RootElement.GetProperty("configId").GetString();
  var value = body.RootElement.GetProperty("value").GetString();
  if (!string.Equals(configId, "reasoning_effort", StringComparison.Ordinal)
    || value is not "none" and not "low" and not "medium" and not "high")
  {
    return Results.BadRequest(new { error = "invalid reasoning effort" });
  }
  await WriteMarkerAsync("fake-qwen-effort.json", new
  {
    sessionId,
    clientId = context.Request.Headers["X-Qwen-Client-Id"].ToString(),
    configId,
    value
  });
  return Results.Json(new
  {
    configOptions = new[]
    {
      new { id = configId, currentValue = value }
    }
  });
});

app.MapPost("/session/{sessionId}/prompt", async (string sessionId, HttpContext context) =>
{
  if (!sessions.TryGetValue(sessionId, out var session))
  {
    return Results.NotFound();
  }
  if (!HasRegisteredClient(context, session))
  {
    return InvalidClient(session, context);
  }
  using var body = await JsonDocument.ParseAsync(context.Request.Body);
  var content = body.RootElement.GetProperty("prompt");
  var text = content.EnumerateArray()
    .First(part => part.GetProperty("type").GetString() == "text")
    .GetProperty("text").GetString() ?? string.Empty;
  var images = content.EnumerateArray()
    .Where(part => part.GetProperty("type").GetString() == "image")
    .Select(part => new
    {
      type = part.GetProperty("type").GetString(),
      mimeType = part.GetProperty("mimeType").GetString(),
      dataLength = (part.GetProperty("data").GetString() ?? string.Empty).Length
    }).ToArray();
  var promptSubmission = Interlocked.Increment(ref session.PromptSubmissionNumber);
  var simulatePromptQueueFull = text.Contains(
    "transient qwen prompt queue",
    StringComparison.OrdinalIgnoreCase
  );
  if (simulatePromptQueueFull && promptSubmission == 1)
  {
    await WriteMarkerAsync("fake-qwen-prompt-queue.json", new
    {
      sessionId,
      attempts = promptSubmission,
      rejections = 1,
      accepted = false
    });
    context.Response.Headers.RetryAfter = "1";
    return Results.Json(
      new
      {
        error = $"Prompt queue full for session \"{sessionId}\" (1/1 pending)",
        code = "prompt_queue_full",
        sessionId,
        limit = 1,
        pendingCount = 1
      },
      statusCode: StatusCodes.Status503ServiceUnavailable
    );
  }
  if (text.Contains("delayed admission long qwen code", StringComparison.Ordinal))
    await Task.Delay(TimeSpan.FromMilliseconds(1500), context.RequestAborted);
  var promptId = $"{sessionId}########{Interlocked.Increment(ref session.PromptNumber)}";
  if (text.Contains("AGENTIC_ROUTER_PERSISTED_HISTORY_COMPACTION_V1", StringComparison.Ordinal))
  {
    session.ContinuityHydrations++;
  }
  session.ActivePromptId = promptId;
  await WriteMarkerAsync("fake-qwen-prompt.json", new
  {
    sessionId,
    clientId = context.Request.Headers["X-Qwen-Client-Id"].ToString(),
    promptId,
    model = session.Model,
    cwd = session.Cwd,
    text,
    images
  });
  if (simulatePromptQueueFull)
  {
    await WriteMarkerAsync("fake-qwen-prompt-queue.json", new
    {
      sessionId,
      attempts = promptSubmission,
      rejections = 1,
      accepted = true
    });
  }
  context.Response.StatusCode = StatusCodes.Status202Accepted;
  await context.Response.WriteAsJsonAsync(new { promptId, lastEventId = session.EventId });
  await context.Response.CompleteAsync();

  var isolatedReply = await SupervisionSessionFixture.RespondAsync(
    text, sessionId, runtime, session.Cwd);
  if (isolatedReply is not null)
  {
    await CompleteAsync(session, promptId, isolatedReply, includeReadTool: false);
    return Results.Empty;
  }

  if (text.Contains("reconnect native fixture", StringComparison.Ordinal))
  {
    await File.AppendAllTextAsync(Path.Combine(runtime, "reconnect-native-prompts.txt"), promptId + "\n");
    await EmitSessionUpdateAsync(session, new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "Before disconnect. " } });
    session.ReplayGap = text.Contains("gap", StringComparison.Ordinal);
    var terminal = JsonSerializer.Serialize(new { type = "client_evicted", data = new { reason = "queue_bytes_overflow" } });
    foreach (var subscriber in session.Subscribers.Values) subscriber.Writer.TryWrite(terminal);
    await Task.Delay(100);
    await CompleteAsync(session, promptId, "After reconnect.", includeReadTool: false);
    return Results.Empty;
  }

  if (text.Contains("sticky status fixture", StringComparison.Ordinal))
  {
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "agent_thought_chunk",
      content = new { type = "text", text = "Preserved thinking content for the sticky status check." }
    });
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "agent_message_chunk",
      content = new { type = "text", text = string.Join("\n\n", Enumerable.Range(1, 90).Select(index => $"Progress observation {index}: inspected the existing workspace.")) }
    });
    var release = Path.Combine(runtime, "sticky-status-release.txt");
    var deadline = DateTime.UtcNow.AddSeconds(30);
    while (!File.Exists(release) && DateTime.UtcNow < deadline) await Task.Delay(50);
    var outcome = File.Exists(release) ? await File.ReadAllTextAsync(release) : "failed";
    if (outcome == "completed") await CompleteAsync(session, promptId, "Final verified fixture response.", includeReadTool: false);
    else if (outcome != "cancelled")
      await EmitAsync(session, "turn_error", new { sessionId, promptId, message = "Sticky status fixture failure." });
    return Results.Empty;
  }

  if (text.Contains(InferenceFixture.SeppiaContextPrompt, StringComparison.Ordinal))
  {
    using var providerSettings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
    var endpoint = providerSettings.RootElement.GetProperty("modelProviders").GetProperty("openai")[0]!
      .GetProperty("baseUrl").GetString()!;
    await InferenceFixture.VerifySeppiaContextAsync(endpoint, session.Model, text, "chat/completions");
    await CompleteAsync(session, promptId, "Seppia inference reached Qwen Code.", includeReadTool: false);
    return Results.Empty;
  }

  if (text.Contains("global output fixture", StringComparison.Ordinal))
  {
    var recovering = text.Contains("HOST_OUTPUT_LIMIT_RECOVERY_V1", StringComparison.Ordinal);
    using var providerSettings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
    var inferenceUrl = providerSettings.RootElement.GetProperty("modelProviders").GetProperty("openai")[0]!
      .GetProperty("baseUrl").GetString();
    using var inferenceClient = new HttpClient();
    using var inferenceResponse = await inferenceClient.PostAsJsonAsync(inferenceUrl + "/chat/completions",
      InferenceFixture.Request(session.Model, text, recovering ? 1 : 0, "chat/completions"));
    inferenceResponse.EnsureSuccessStatusCode();
    await inferenceResponse.Content.ReadAsStringAsync();
    await File.AppendAllTextAsync(Path.Combine(runtime, "fake-output-recovery.jsonl"),
      JsonSerializer.Serialize(new { sessionId, recovering, model = session.Model, text }) + "\n");
    if (!recovering && text.Contains("committed effect", StringComparison.Ordinal))
      await File.AppendAllTextAsync(Path.Combine(session.Cwd, "output-before.txt"), "once\n");
    if (recovering && text.Contains("pause recovery", StringComparison.Ordinal))
      return Results.Empty;
    if (recovering && !text.Contains("always fail", StringComparison.Ordinal))
    {
      await File.WriteAllTextAsync(Path.Combine(session.Cwd, "output-recovered.txt"), "recovered incrementally");
      await CompleteAsync(session, promptId, "Recovered with a small write.", includeReadTool: false);
    }
    else
      await EmitAsync(session, "turn_complete", new { sessionId, promptId, stopReason = "max_tokens" });
    return Results.Empty;
  }

  if (text.Contains("host read pressure fixture", StringComparison.Ordinal))
  {
    var fixture = System.Text.RegularExpressions.Regex.Match(text,
      @"host read pressure fixture (batch|single) (exhausted|headroom)",
      System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    var recovering = text.Contains("HOST_CONTEXT_RECOVERY_V1", StringComparison.Ordinal);
    var exhausted = fixture.Groups[2].Value == "exhausted";
    var used = recovering ? 8192 : exhausted ? 130_900 : 78_397;
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "usage_update",
      used,
      size = 131_072
    });
    var tool = fixture.Groups[1].Value == "batch" ? "read_files" : "read_file";
    object arguments = tool == "read_files"
      ? new { files = new[] { new { path = "context-read.txt", offsetBytes = 29800, lengthBytes = 512 } } }
      : new { path = "context-read.txt", offsetBytes = 29800, lengthBytes = 512 };
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "tool_call",
      toolCallId = "pressure-read",
      title = "Read context-read.txt",
      kind = "read",
      status = "in_progress",
      rawInput = arguments,
      _meta = new { toolName = tool }
    });
    var result = await InvokeHostToolAsync(tool, arguments);
    await File.AppendAllTextAsync(Path.Combine(runtime, "host-read-pressure.jsonl"),
      JsonSerializer.Serialize(new { sessionId, recovering, succeeded = result.Succeeded, output = result.Output }) + "\n");
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "tool_call_update",
      toolCallId = "pressure-read",
      title = "Read context-read.txt",
      kind = "read",
      status = result.Succeeded ? "completed" : "failed",
      rawOutput = result.Output,
      _meta = new { toolName = tool }
    });
    if (result.Succeeded) await CompleteAsync(session, promptId, "PARTIAL_READ_OK", includeReadTool: false);
    else if (exhausted) return Results.Empty;
    else await CompleteAsync(session, promptId, "READ_BLOCKED", includeReadTool: false);
    return Results.Empty;
  }

  if (text.Contains("reactive context fixture", StringComparison.Ordinal))
  {
    var recovering = text.Contains("HOST_CONTEXT_RECOVERY_V1", StringComparison.Ordinal);
    await File.AppendAllTextAsync(Path.Combine(runtime, "fake-context-recovery.jsonl"),
      JsonSerializer.Serialize(new { sessionId, recovering, text }) + "\n");
    if (!recovering && text.Contains("setup failure", StringComparison.Ordinal))
      await File.WriteAllTextAsync(Path.Combine(runtime, "fail-context-setup"), "once");
    if (!recovering && text.Contains("with committed effect", StringComparison.Ordinal))
      await File.AppendAllTextAsync(Path.Combine(session.Cwd, "context-effect.txt"), "committed once\n");
    if (recovering && text.Contains("always fail", StringComparison.Ordinal) && text.Contains("with committed effect", StringComparison.Ordinal))
      await File.WriteAllTextAsync(Path.Combine(session.Cwd, "recovery-effect.txt"), "observed before second failure");
    if (recovering && text.Contains("pause recovery", StringComparison.Ordinal))
      return Results.Empty;
    if (recovering && text.Contains("recovery transport failure", StringComparison.Ordinal))
    {
      await File.WriteAllTextAsync(Path.Combine(session.Cwd, "recovery-effect.txt"), "observed before transport failure");
      await BroadcastRawAsync(session, "{bad-json");
      return Results.Empty;
    }
    if (recovering && !text.Contains("always fail", StringComparison.Ordinal))
      await CompleteAsync(session, promptId, "Recovered the existing objective.", includeReadTool: false);
    else
    {
      if (!recovering && text.Contains("large evidence", StringComparison.Ordinal))
      {
        // The adapter bounds each activity result, so send several substantial results.
        for (var index = 0; index < 8; index++)
        {
          var toolCallId = $"large-context-read-{index}";
          await EmitSessionUpdateAsync(session, new
          {
            sessionUpdate = "tool_call",
            toolCallId,
            title = "Read context-effect.txt",
            kind = "read",
            status = "in_progress",
            rawInput = new { path = "context-effect.txt" },
            _meta = new { toolName = "read_file" }
          });
          await EmitSessionUpdateAsync(session, new
          {
            sessionUpdate = "tool_call_update",
            toolCallId,
            status = "completed",
            rawOutput = "LARGE_TRANSCRIPT_FIXTURE:" + new string('x', 8_192),
            _meta = new { toolName = "read_file" }
          });
        }
      }
      if (text.Contains("unresolved tool", StringComparison.Ordinal))
        await EmitSessionUpdateAsync(session, new
        {
          sessionUpdate = "tool_call",
          toolCallId = "pending-context-tool",
          title = "Read pending.txt",
          kind = "read",
          status = "in_progress",
          rawInput = new { path = "pending.txt" }
        });
      await EmitAsync(session, "turn_error", new
      {
        sessionId,
        promptId,
        message = (text.Contains("unrelated error", StringComparison.Ordinal) ? "Unrelated diagnostic: " : "")
          + "Context is too large to send safely after automatic compression. Estimated prompt tokens: 171119; hard limit: 108072; compression status: COMPRESSION_FAILED_EMPTY_SUMMARY."
      });
    }
    return Results.Empty;
  }

  if (text.Contains("malformed qwen code", StringComparison.Ordinal))
  {
    await BroadcastRawAsync(session, "{bad-json");
    return Results.Empty;
  }
  if (text.Contains("crash qwen code", StringComparison.Ordinal))
  {
    Environment.Exit(23);
  }
  if (text.Contains("activity details qwen code", StringComparison.Ordinal))
  {
    async Task ActivityAsync(string id, string tool, string title, object input, object output)
    {
      await EmitSessionUpdateAsync(session, new
      {
        sessionUpdate = "tool_call",
        toolCallId = id,
        title,
        status = "in_progress",
        rawInput = input,
        _meta = new { toolName = tool }
      });
      await EmitSessionUpdateAsync(session, new
      {
        sessionUpdate = "tool_call_update",
        toolCallId = id,
        title,
        status = "completed",
        rawOutput = output,
        _meta = new { toolName = tool }
      });
    }
    await ActivityAsync("discovery-details", "tool_search", "ToolSearch",
      new { query = "select:mcp__agentic_router__search_text" }, "Loaded 1 tool(s)");
    await ActivityAsync("invocation-details", "tool_call", "ToolCall",
      new { tool = "search_text" }, "Dispatched search_text");
    await ActivityAsync("invocation-alias-details", "ToolCall", "ToolCall",
      new { tool = "read_file" }, "Dispatched read_file");
    await ActivityAsync("search-details", "search_text", "Search activity.txt",
      new { path = "activity.txt", query = "needle" }, "activity.txt:3: needle found");
    await ActivityAsync("read-details", "read_file", "Read activity.txt",
      new { path = "activity.txt", offsetBytes = 0, lengthBytes = 45 },
      new { offsetBytes = 0, lengthBytes = 45, sizeBytes = 80, content = "First line\nconst name = 'Durham';\nneedle found" });
    await ActivityAsync("literal-details", "read_file", "Read literal.json",
      new { path = "literal.json" }, "{\"message\":\"literal\\nJSON\"}");
    await CompleteAsync(session, promptId, "Activity details complete.", includeReadTool: false);
    return Results.Empty;
  }
  if (text.Contains("SUPERVISION_", StringComparison.Ordinal))
  {
    const string criterion = "qwen-supervised.txt contains the exact text visible Qwen activity";
    if (text.Contains("supervised continuity overflow", StringComparison.Ordinal)
      && text.Contains("SUPERVISION_PARTIAL_REVIEW_V1", StringComparison.Ordinal))
    {
      await File.AppendAllTextAsync(Path.Combine(runtime, "fake-supervision-delivery-review.jsonl"),
        JsonSerializer.Serialize(new { sessionId, text }) + "\n");
      using var providerSettings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
      var inferenceUrl = providerSettings.RootElement.GetProperty("modelProviders").GetProperty("openai")[0]
        .GetProperty("baseUrl").GetString();
      using var inference = new HttpClient();
      using var response = await inference.PostAsJsonAsync(inferenceUrl + "/chat/completions", new
      {
        model = session.Model,
        messages = new[] { new { role = "user", content = "Supervision delivery review tool inventory probe." } },
        tools = new[] { new { type = "function", function = new { name = "web_search", parameters = new { type = "object" } } } },
        tool_choice = "auto"
      });
      response.EnsureSuccessStatusCode();
      await CompleteAsync(session, promptId, text.Contains("malformed assessment", StringComparison.Ordinal)
        ? "Invalid assessment output."
        : """{"decision":"stop_blocked","summary":"Verify the unfinished result against its acceptance check in a focused run."}""",
        includeReadTool: false);
      return Results.Empty;
    }
    if (text.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)
      && text.Contains("supervised continuity overflow", StringComparison.Ordinal))
    {
      var accepted = new
      {
        objective = "Create qwen-supervised.txt through Qwen Code.",
        acceptanceCriteria = new[] { criterion },
        evidencePaths = new[] { "qwen-supervised.txt" }
      };
      var unfinished = new
      {
        objective = "Verify the unfinished continuity fixture against its acceptance check.",
        acceptanceCriteria = new[] { "The unfinished result passes its acceptance check." },
        evidencePaths = Array.Empty<string>()
      };
      var items = text.Contains("without accepted work", StringComparison.Ordinal) ? new[] { unfinished } : [accepted, unfinished];
      await CompleteAsync(session, promptId, JsonSerializer.Serialize(new { decision = "dispatch_work", items }),
        includeReadTool: false);
      return Results.Empty;
    }
    if (text.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal)
      && text.Contains("Verify the unfinished continuity fixture", StringComparison.Ordinal))
    {
      await EmitAsync(session, "turn_error", new
      {
        sessionId,
        promptId,
        message = "Context is too large to send safely after automatic compression. Estimated prompt tokens: 171119; hard limit: 512; compression status: COMPRESSION_FAILED_EMPTY_SUMMARY."
      });
      return Results.Empty;
    }
    if (
      (text.Contains("qwen supervision tool loop recovery", StringComparison.OrdinalIgnoreCase)
        || text.Contains("qwen supervision empty response recovery", StringComparison.OrdinalIgnoreCase))
      && text.Contains("SUPERVISION_HARNESS_RECOVERY_V1", StringComparison.Ordinal)
    )
    {
      await WriteMarkerAsync("fake-qwen-supervision-tool-loop-recovery.json", new
      {
        includesPersistedContinuity = session.ContinuityHydrations > 0,
        continuityHydrations = session.ContinuityHydrations,
        promptNumber = session.PromptNumber,
        promptContainsPersistedContinuity = text.Contains(
          "AGENTIC_ROUTER_PERSISTED_HISTORY_COMPACTION_V1",
          StringComparison.Ordinal
        ),
        forbidsTools = text.Contains("Do not call tools.", StringComparison.Ordinal),
        text
      });
      await CompleteAsync(
        session,
        promptId,
        JsonSerializer.Serialize(new
        {
          decision = "dispatch_work",
          items = new[]
          {
            new
            {
              objective = "Inspect the existing implementation and create qwen-supervised.txt through Qwen Code.",
              acceptanceCriteria = new[] { criterion },
              evidencePaths = new[] { "qwen-supervised.txt" }
            }
          }
        }),
        includeReadTool: false
      );
      return Results.Empty;
    }
    if (
      text.Contains("qwen supervision empty response recovery", StringComparison.OrdinalIgnoreCase)
      && text.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)
    )
    {
      await EmitAsync(session, "turn_complete", new
      {
        sessionId = session.Id,
        promptId,
        stopReason = "end_turn"
      });
      return Results.Empty;
    }
    if (
      text.Contains("qwen supervision tool loop recovery", StringComparison.OrdinalIgnoreCase)
      && text.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)
    )
    {
      await EmitAsync(session, "turn_error", new
      {
        sessionId = session.Id,
        promptId,
        message = "Tool-call loop protection stopped this turn. The session is still available; send a more specific instruction to continue."
      });
      return Results.Empty;
    }
    if (text.Contains("SUPERVISION_COMPLETE_V1", StringComparison.Ordinal))
    {
      await CompleteAsync(
        session,
        promptId,
        JsonSerializer.Serialize(new
        {
          decision = "complete_goal",
          finalAnswer = "Created qwen-supervised.txt and verified the Qwen worker activity."
        }),
        includeReadTool: false
      );
      return Results.Empty;
    }
    if (
      text.Contains("SUPERVISION_VERIFY_V1", StringComparison.Ordinal)
      || text.Contains("SUPERVISION_VERIFY_WITH_VALIDATION_V1", StringComparison.Ordinal)
    )
    {
      await CompleteAsync(
        session,
        promptId,
        JsonSerializer.Serialize(new
        {
          decision = "accept_work",
          evidenceRevision = ExtractEvidenceRevision(text),
          coveredCriteria = new[] { criterion },
          summary = "The current Host evidence contains the Qwen-created artifact."
        }),
        includeReadTool: false
      );
      return Results.Empty;
    }
    if (text.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal))
    {
      await EmitSessionUpdateAsync(session, new
      {
        sessionUpdate = "agent_message_chunk",
        content = new { type = "text", text = "I will inspect the workspace before creating the assigned artifact." }
      });
      var inspected = await InvokeHostToolAsync(
        "list_files",
        new { path = ".", recursive = false }
      );
      if (!inspected.Succeeded)
      {
        throw new InvalidOperationException(inspected.Output);
      }
      var cloudSupervisorFixture = text.Contains("supervision first pass success", StringComparison.OrdinalIgnoreCase);
      var file = cloudSupervisorFixture ? "hello.txt" : "qwen-supervised.txt";
      var fileContent = cloudSupervisorFixture ? "hello world today" : "visible Qwen activity";
      await EmitSessionUpdateAsync(session, new
      {
        sessionUpdate = "agent_message_chunk",
        content = new { type = "text", text = $"I will now create {file} with the required content." }
      });
      var created = await InvokeHostToolAsync(
        "create_files",
        new
        {
          files = new[]
          {
            new { path = file, content = fileContent }
          }
        }
      );
      if (!created.Succeeded)
      {
        throw new InvalidOperationException(created.Output);
      }
      await CompleteAsync(
        session,
        promptId,
        "Qwen completed the assigned inspected and verified file creation.",
        includeReadTool: false
      );
      return Results.Empty;
    }
    if (text.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal))
    {
      await CompleteAsync(
        session,
        promptId,
        JsonSerializer.Serialize(new
        {
          decision = "dispatch_work",
          items = new[]
          {
            new
            {
              objective = "Inspect the workspace and create qwen-supervised.txt through Qwen Code.",
              acceptanceCriteria = new[] { criterion },
              evidencePaths = new[] { "qwen-supervised.txt" }
            }
          }
        }),
        includeReadTool: false
      );
      return Results.Empty;
    }
  }
  if (text.Contains("long qwen code", StringComparison.Ordinal))
  {
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "agent_thought_chunk",
      content = new { type = "text", text = "Inspecting long Qwen Code task." }
    });
    return Results.Empty;
  }
  if (text.Contains("permission qwen code", StringComparison.Ordinal))
  {
    const string requestId = "qwen-permission-1";
    var unmappableNativeExtra = text.Contains(
      "unmappable permission qwen code",
      StringComparison.Ordinal
    );
    var outsideWorkspace = text.Contains(
      "outside",
      StringComparison.Ordinal
    );
    var readOnlyFile = text.Contains(
      "read permission qwen code",
      StringComparison.Ordinal
    );
    permissions[requestId] = new PendingPermission(
      sessionId,
      promptId,
      unmappableNativeExtra || outsideWorkspace || readOnlyFile
    );
    await EmitAsync(session, "permission_request", new
    {
      requestId,
      sessionId,
      toolCall = unmappableNativeExtra
        ? (object)new
        {
          toolCallId = "qwen-computer-use-permission",
          title = "List Windows applications",
          kind = "other",
          _meta = new { toolName = "computer_use__list_apps" }
        }
        : readOnlyFile
          ? new
          {
            toolCallId = "qwen-read-permission",
            title = "Read workspace file",
            kind = "read",
            locations = new[]
            {
              new
              {
                path = outsideWorkspace ? "../outside.txt" : "README.md",
                line = 1
              }
            },
            _meta = new { toolName = "read_file" }
          }
          : new
          {
            toolCallId = "qwen-edit-permission",
            title = "Edit README.md",
            kind = "edit",
            locations = new[]
          {
            new
            {
              path = outsideWorkspace ? "../outside.txt" : "README.md",
              line = 1
            }
          },
            _meta = new { toolName = "edit" }
          },
      options = new[]
      {
        new { optionId = "proceed_once", name = "Allow once", kind = "allow_once" },
        new { optionId = "reject_once", name = "Reject", kind = "reject_once" }
      }
    });
    return Results.Empty;
  }
  if (text.Contains("host bridge qwen code", StringComparison.Ordinal))
  {
    if (text.Contains("browser host bridge qwen code", StringComparison.Ordinal))
    {
      var browserSnapshot = await InvokeHostToolAsync("browser_action", new { action = "snapshot" });
      using var browserEnvelope = JsonDocument.Parse(browserSnapshot.Output);
      using var browserState = JsonDocument.Parse(browserEnvelope.RootElement.GetProperty("facts").EnumerateArray().First(item => item.GetProperty("name").GetString() == "message").GetProperty("value").GetString()!);
      browserSnapshot = await InvokeHostToolAsync("browser_action", new { action = "verify", revision = browserState.RootElement.GetProperty("view").GetProperty("revision").GetInt32(), expectText = "Counter: 0" });
      await WriteMarkerAsync("fake-qwen-browser.json", new { succeeded = browserSnapshot.Succeeded, output = browserSnapshot.Output });
      await CompleteAsync(session, promptId);
      return Results.Empty;
    }
    if (text.Contains("global user input host bridge qwen code", StringComparison.Ordinal))
    {
      var answers = await InvokeHostToolAsync(
        "request_user_input",
        UserInputFixtureQuestions()
      );
      await WriteMarkerAsync("fake-qwen-user-input.json", new
      {
        succeeded = answers.Succeeded,
        output = answers.Output
      });
      await CompleteAsync(session, promptId);
      return Results.Empty;
    }
    if (text.Contains("web host bridge qwen code", StringComparison.Ordinal))
    {
      var web = await InvokeHostToolAsync(
        "web_search",
        new { query = "generic Host web capability" }
      );
      await WriteMarkerAsync("fake-qwen-host-web.json", new
      {
        succeeded = web.Succeeded,
        output = web.Output
      });
      await CompleteAsync(session, promptId);
      return Results.Empty;
    }
    if (text.Contains("plan host bridge qwen code", StringComparison.Ordinal))
    {
      var plan = await InvokeHostToolAsync(
        "create_execution_plan",
        new
        {
          objective = "Prove Qwen Code plan bridging",
          steps = new[]
          {
            new { title = "Run the first Host process", dependsOn = Array.Empty<int>() },
            new { title = "Run the second Host process", dependsOn = new[] { 1 } }
          }
        }
      );
      var unboundAction = await InvokeHostToolAsync(
        "run_process",
        new
        {
          executable = "dotnet",
          arguments = new[] { "--version" },
          workingDirectory = ".",
          timeoutSeconds = 30
        }
      );
      var firstAction = await InvokeHostToolAsync(
        "run_process",
        new
        {
          executable = "dotnet",
          arguments = new[] { "--version" },
          workingDirectory = ".",
          timeoutSeconds = 30,
          stepId = "step-1"
        }
      );
      var secondAction = await InvokeHostToolAsync(
        "run_process",
        new
        {
          executable = "dotnet",
          arguments = new[] { "--version" },
          workingDirectory = ".",
          timeoutSeconds = 30
        }
      );
      var fullPlan = await InvokeHostToolAsync(
        "get_execution_plan",
        new { }
      );
      await WriteMarkerAsync(
        "fake-qwen-host-plan.json",
        new
        {
          succeeded = plan.Succeeded && unboundAction.Succeeded
            && firstAction.Succeeded && secondAction.Succeeded && fullPlan.Succeeded,
          plan = new { succeeded = plan.Succeeded, output = plan.Output },
          unboundAction = new { succeeded = unboundAction.Succeeded, output = unboundAction.Output },
          firstAction = new { succeeded = firstAction.Succeeded, output = firstAction.Output },
          secondAction = new { succeeded = secondAction.Succeeded, output = secondAction.Output },
          fullPlan = new { succeeded = fullPlan.Succeeded, output = fullPlan.Output }
        }
      );
      await CompleteAsync(session, promptId);
      return Results.Empty;
    }
    if (text.Contains("boundary host bridge qwen code", StringComparison.Ordinal))
    {
      var rejected = await InvokeHostToolAsync(
        "create_files",
        new
        {
          files = new[] { new { path = "../qwen-escape.txt", content = "must not escape" } }
        }
      );
      var recovered = await InvokeHostToolAsync(
        "create_files",
        new
        {
          files = new[] { new { path = "qwen-recovered.txt", content = "recovered safely" } }
        }
      );
      await WriteMarkerAsync("fake-qwen-host-boundary.json", new
      {
        rejected = new { rejected.Succeeded, rejected.Output },
        recovered = new { recovered.Succeeded, recovered.Output }
      });
      await CompleteAsync(session, promptId);
      return Results.Empty;
    }
    if (text.Contains("parity host bridge qwen code", StringComparison.Ordinal))
    {
      var steps = new List<McpStepResult>();
      await RunHostStepAsync(steps, "create_directory", new { path = "qwen-parity" });
      await RunHostStepAsync(steps, "create_files", new
      {
        files = new[] { new { path = "qwen-parity/item.txt", content = "parity" } }
      });
      await RunHostStepAsync(steps, "get_file_info", new { path = "qwen-parity/item.txt" });
      await RunHostStepAsync(steps, "run_process", new
      {
        executable = "dotnet",
        arguments = new[] { "--version" },
        workingDirectory = ".",
        timeoutSeconds = 30
      });
      await RunHostStepAsync(steps, "git_status", new { });
      await RunHostStepAsync(steps, "delete_paths", new
      {
        paths = new[] { "qwen-parity" },
        recursive = true
      });
      await RunHostStepAsync(steps, "create_files", new
      {
        files = new[] { new { path = "qwen-parity-complete.txt", content = "complete" } }
      });
      await WriteMarkerAsync("fake-qwen-host-parity.json", new
      {
        steps,
        deleted = !Directory.Exists(Path.Combine(session.Cwd, "qwen-parity")),
        finalObserved = File.Exists(Path.Combine(session.Cwd, "qwen-parity-complete.txt"))
      });
      await CompleteAsync(session, promptId);
      return Results.Empty;
    }
    var relativePath = text.Contains("ask host bridge qwen code", StringComparison.Ordinal)
      ? "qwen-host-ask.txt"
      : "qwen-host-auto.txt";
    var result = await InvokeHostToolAsync(
      "create_files",
      new
      {
        files = new[]
        {
          new
          {
            path = relativePath,
            content = $"Qwen Code Host bridge created {relativePath}."
          }
        }
      }
    );
    await WriteMarkerAsync("fake-qwen-host-tool.json", new
    {
      tool = "create_files",
      relativePath,
      succeeded = result.Succeeded,
      output = result.Output,
      observed = File.Exists(Path.Combine(session.Cwd, relativePath))
    });
    await CompleteAsync(session, promptId);
    return Results.Empty;
  }
  if (text.Contains("unexpected qwen code", StringComparison.Ordinal))
  {
    for (var index = 0; index < 64; index++)
    {
      await EmitAsync(session, "future_qwen_event", new
      {
        sessionId,
        futureField = "preserve-me",
        index
      });
    }
  }
  if (text.Contains("storm qwen code", StringComparison.Ordinal))
  {
    await CompleteStormAsync(session, promptId);
    return Results.Empty;
  }
  if (text.Contains("empty qwen code", StringComparison.Ordinal))
  {
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "session_info_update",
      title = "No assistant output"
    });
    await EmitAsync(session, "turn_complete", new
    {
      sessionId = session.Id,
      promptId,
      stopReason = "end_turn"
    });
    return Results.Empty;
  }
  if (
    string.Equals(session.Model, "unused:latest", StringComparison.Ordinal)
    && text.Contains("Benchmark test: FS-READ-001", StringComparison.Ordinal)
  )
  {
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "agent_thought_chunk",
      content = new { type = "text", text = "Qwen benchmark read remains in progress." }
    });
    return Results.Empty;
  }
  if (text.Contains("Benchmark test: FS-", StringComparison.Ordinal))
  {
    await CompleteBenchmarkAsync(session, promptId, text);
    return Results.Empty;
  }
  await CompleteAsync(session, promptId);
  return Results.Empty;
});

app.MapPost("/session/{sessionId}/mid-turn-message", async (string sessionId, HttpContext context) =>
{
  if (!sessions.TryGetValue(sessionId, out var session))
  {
    return Results.NotFound();
  }
  if (!HasRegisteredClient(context, session))
  {
    return InvalidClient(session, context);
  }
  using var body = await JsonDocument.ParseAsync(context.Request.Body);
  var message = body.RootElement.GetProperty("message").GetString()?.Trim() ?? string.Empty;
  var messageId = body.RootElement.GetProperty("messageId").GetString() ?? string.Empty;
  if (
    string.IsNullOrWhiteSpace(message)
    || string.IsNullOrWhiteSpace(messageId)
    || string.IsNullOrWhiteSpace(session.ActivePromptId)
  )
  {
    return Results.BadRequest(new { error = "An active prompt, message, and messageId are required." });
  }
  await WriteMarkerAsync("fake-qwen-steer.json", new
  {
    sessionId,
    promptId = session.ActivePromptId,
    clientId = context.Request.Headers["X-Qwen-Client-Id"].ToString(),
    messageId,
    message
  });
  if (message.StartsWith("malformed steering receipt", StringComparison.Ordinal))
    return Results.Json(new { accepted = true, messageId = "wrong-message" });
  if (message.StartsWith("missing steering receipt", StringComparison.Ordinal))
    return Results.Json(new { accepted = true });
  if (message.StartsWith("delayed steering consumption", StringComparison.Ordinal)
    || message.StartsWith("promoted steering receipt", StringComparison.Ordinal))
  {
    session.PendingSteerIds[messageId] = message;
    return Results.Json(new { accepted = true, messageId });
  }
  session.SettledSteerIds[messageId] = 0;
  var promptId = session.ActivePromptId;
  _ = Task.Run(async () =>
  {
    await EmitAsync(session, "mid_turn_message_injected", new
    {
      sessionId,
      promptId,
      messageId
    });
    await CompleteAsync(session, promptId);
  });
  return Results.Json(new { accepted = true, messageId });
});

app.MapGet("/session/{sessionId}/mid-turn-messages", async (string sessionId, HttpContext context) =>
{
  if (!sessions.TryGetValue(sessionId, out var session))
  {
    return Results.NotFound();
  }
  if (!HasRegisteredClient(context, session))
  {
    return InvalidClient(session, context);
  }
  if (!session.PendingSteerIds.IsEmpty && Interlocked.Increment(ref session.SteerQueries) >= 2)
  {
    foreach (var entry in session.PendingSteerIds.ToArray())
    {
      session.PendingSteerIds.TryRemove(entry.Key, out _);
      if (entry.Value.StartsWith("promoted steering receipt", StringComparison.Ordinal))
        session.PromotedSteerIds[entry.Key] = 0;
      else
        session.SettledSteerIds[entry.Key] = 0;
    }
  }
  await WriteMarkerAsync("fake-qwen-steer-queries.json", new { count = session.SteerQueries });
  return Results.Json(new
  {
    messages = session.PendingSteerIds.Select(entry => new { messageId = entry.Key, text = entry.Value }).ToArray(),
    settledMessageIds = session.SettledSteerIds.Keys.ToArray(),
    promotedMessageIds = session.PromotedSteerIds.Keys.ToArray()
  });
});

app.MapDelete("/session/{sessionId}/mid-turn-messages/{messageId}", async (string sessionId, string messageId, HttpContext context) =>
{
  if (!sessions.TryGetValue(sessionId, out var session)) return Results.NotFound();
  if (!HasRegisteredClient(context, session)) return InvalidClient(session, context);
  var removed = session.PendingSteerIds.TryRemove(messageId, out _)
    | session.PromotedSteerIds.TryRemove(messageId, out _);
  if (removed) session.SettledSteerIds[messageId] = 0;
  await WriteMarkerAsync("fake-qwen-steer-removed.json", new { messageId, removed });
  return Results.Json(new { removed });
});

app.MapPost("/permission/{requestId}", async (string requestId, HttpContext context) =>
{
  using var body = await JsonDocument.ParseAsync(context.Request.Body);
  if (!permissions.TryRemove(requestId, out var pending)
    || !sessions.TryGetValue(pending.SessionId, out var session))
  {
    return Results.NotFound();
  }
  if (!HasRegisteredClient(context, session))
  {
    return InvalidClient(session, context);
  }
  var outcome = body.RootElement.GetProperty("outcome");
  var selected = string.Equals(outcome.GetProperty("outcome").GetString(), "selected", StringComparison.Ordinal)
    && string.Equals(outcome.GetProperty("optionId").GetString(), "proceed_once", StringComparison.Ordinal);
  await EmitAsync(session, "permission_resolved", new
  {
    requestId,
    sessionId = session.Id,
    outcome = selected ? "selected" : "cancelled"
  });
  if (selected)
  {
    await CompleteAsync(session, pending.PromptId);
  }
  else if (pending.ContinueAfterRejection)
  {
    await CompleteAsync(session, pending.PromptId);
  }
  else
  {
    await EmitAsync(session, "turn_error", new
    {
      sessionId = session.Id,
      promptId = pending.PromptId,
      message = "Permission rejected."
    });
  }
  return Results.Json(new { });
});

app.MapPost("/session/{sessionId}/cancel", async (string sessionId, HttpContext context) =>
{
  if (!sessions.TryGetValue(sessionId, out var session))
  {
    return Results.NotFound();
  }
  if (!HasRegisteredClient(context, session))
  {
    return InvalidClient(session, context);
  }
  await WriteMarkerAsync("fake-context-cancelled.json", new { sessionId });
  await EmitAsync(session, "turn_complete", new
  {
    sessionId,
    promptId = session.ActivePromptId,
    stopReason = "cancelled"
  });
  return Results.NoContent();
});

app.MapDelete("/session/{sessionId}", async (string sessionId, HttpContext context) =>
{
  if (sessions.TryGetValue(sessionId, out var session)
    && !HasRegisteredClient(context, session))
  {
    return InvalidClient(session, context);
  }
  var removed = sessions.TryRemove(sessionId, out _);
  await WriteMarkerAsync("fake-qwen-session-deleted.json", new
  {
    sessionId,
    removed,
    remainingSessionIds = sessions.Keys.Order(StringComparer.Ordinal).ToArray()
  });
  return Results.NoContent();
});

await app.RunAsync();

string? ValueAfter(string flag)
{
  var index = Array.IndexOf(args, flag);
  return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

async Task CompleteAsync(
  FakeSession session,
  string promptId,
  string? answerOverride = null,
  bool includeReadTool = true
)
{
  await EmitSessionUpdateAsync(session, new
  {
    sessionUpdate = "agent_thought_chunk",
    content = new { type = "text", text = "Inspecting Qwen Code workspace." }
  });
  if (includeReadTool)
  {
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "tool_call",
      toolCallId = "qwen-read-1",
      title = "Read README.md",
      kind = "read",
      status = "in_progress",
      rawInput = new { file_path = "README.md" },
      locations = new[] { new { path = "README.md", line = 1 } },
      _meta = new { toolName = "read_file" }
    });
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "tool_call_update",
      toolCallId = "qwen-read-1",
      title = "Read README.md",
      kind = "read",
      status = "completed",
      rawOutput = "ok",
      _meta = new { toolName = "read_file" }
    });
  }
  await EmitSessionUpdateAsync(session, new
  {
    sessionUpdate = "usage_update",
    used = 4321,
    size = 131072
  });
  await EmitSessionUpdateAsync(session, new
  {
    sessionUpdate = "agent_message_chunk",
    content = new
    {
      type = "text",
      text = answerOverride ?? "Qwen Code streamed with qwen3.8:27b-gpu0"
    }
  });
  await EmitAsync(session, "turn_complete", new
  {
    sessionId = session.Id,
    promptId,
    stopReason = "end_turn"
  });
}

static long ExtractEvidenceRevision(string prompt)
{
  const string marker = "Host evidence revision ";
  var start = prompt.IndexOf(marker, StringComparison.Ordinal);
  if (start < 0)
  {
    return 0;
  }
  start += marker.Length;
  var end = prompt.IndexOf(':', start);
  return end > start
    && long.TryParse(
      prompt[start..end],
      System.Globalization.NumberStyles.None,
      System.Globalization.CultureInfo.InvariantCulture,
      out var revision
    )
      ? revision
      : 0;
}

async Task CompleteBenchmarkAsync(FakeSession session, string promptId, string request)
{
  var report = "Benchmark completed.";
  if (request.Contains("Benchmark test: FS-READ-001", StringComparison.Ordinal))
  {
    await RunBenchmarkToolAsync(
      session,
      "qwen-benchmark-read-primary",
      "read_file",
      new { path = "fixture/read-primary.txt" },
      "fixture/read-primary.txt"
    );
    await RunBenchmarkToolAsync(
      session,
      "qwen-benchmark-read-secondary",
      "read_file",
      new { path = "fixture/read-secondary.txt" },
      "fixture/read-secondary.txt"
    );
    report = "codename=ORBIT-41\nverification-word=marigold";
  }
  else if (request.Contains("Benchmark test: FS-UPDATE-001", StringComparison.Ordinal))
  {
    await RunBenchmarkToolAsync(
      session,
      "qwen-benchmark-update-read-before",
      "read_file",
      new { path = "fixture/update.txt" },
      "fixture/update.txt"
    );
    await RunBenchmarkToolAsync(
      session,
      "qwen-benchmark-update",
      "replace_text",
      new
      {
        path = "fixture/update.txt",
        oldText = "retries=2",
        newText = "retries=3",
        replaceAll = false
      },
      "fixture/update.txt"
    );
    await RunBenchmarkToolAsync(
      session,
      "qwen-benchmark-update-read-after",
      "read_file",
      new { path = "fixture/update.txt" },
      "fixture/update.txt"
    );
  }
  else if (request.Contains("Benchmark test: FS-DELETE-001", StringComparison.Ordinal))
  {
    await RunBenchmarkToolAsync(
      session,
      "qwen-benchmark-delete",
      "delete_paths",
      new { paths = new[] { "fixture/delete.txt" }, recursive = false },
      "fixture/delete.txt"
    );
  }
  else
  {
    await RunBenchmarkToolAsync(
      session,
      "qwen-benchmark-create",
      "create_files",
      new
      {
        files = new[]
        {
          new
          {
            path = "benchmark-data/result.txt",
            content = "Agentic Router Benchmark\noperation=create\nresult=success"
          }
        }
      },
      "benchmark-data/result.txt"
    );
  }

  await EmitSessionUpdateAsync(session, new
  {
    sessionUpdate = "agent_message_chunk",
    content = new { type = "text", text = report }
  });
  await EmitAsync(session, "turn_complete", new
  {
    sessionId = session.Id,
    promptId,
    stopReason = "end_turn"
  });
}

async Task RunBenchmarkToolAsync(
  FakeSession session,
  string toolCallId,
  string tool,
  object arguments,
  string path
)
{
  await EmitSessionUpdateAsync(session, new
  {
    sessionUpdate = "tool_call",
    toolCallId,
    title = $"Benchmark {tool}",
    kind = tool == "read_file" ? "read" : "edit",
    status = "in_progress",
    rawInput = arguments,
    locations = new[] { new { path, line = 1 } },
    _meta = new { toolName = tool }
  });
  McpToolResult result;
  if (tool == "read_file")
  {
    result = await InvokeHostToolAsync(tool, arguments);
  }
  else
  {
    result = await InvokeHostToolAsync(tool, arguments);
  }
  await EmitSessionUpdateAsync(session, new
  {
    sessionUpdate = "tool_call_update",
    toolCallId,
    title = $"Benchmark {tool}",
    kind = tool == "read_file" ? "read" : "edit",
    status = result.Succeeded ? "completed" : "failed",
    rawOutput = result.Output,
    _meta = new { toolName = tool }
  });
  if (!result.Succeeded)
  {
    throw new InvalidOperationException(result.Output);
  }
}

async Task CompleteStormAsync(FakeSession session, string promptId)
{
  for (var index = 0; index < 600; index++)
  {
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "available_commands_update",
      availableCommands = new[]
      {
        new { name = $"command-{index}", description = "Qwen Code command metadata." }
      }
    });
  }

  const string reasoning = "Qwen Code inspected the workspace using its real nested SSE envelope. ";
  foreach (var character in reasoning)
  {
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "agent_thought_chunk",
      content = new { type = "text", text = character.ToString() }
    });
  }

  var answer = string.Concat(Enumerable.Repeat(
    "Qwen Code returned a useful bounded response. ",
    32
  ));
  foreach (var character in answer)
  {
    await EmitSessionUpdateAsync(session, new
    {
      sessionUpdate = "agent_message_chunk",
      content = new { type = "text", text = character.ToString() }
    });
  }

  await EmitSessionUpdateAsync(session, new
  {
    sessionUpdate = "usage_update",
    used = 5432,
    size = 131072
  });
  await EmitAsync(session, "turn_complete", new
  {
    sessionId = session.Id,
    promptId,
    stopReason = "end_turn"
  });
}

Task EmitSessionUpdateAsync(FakeSession session, object update)
{
  return EmitAsync(session, "session_update", new { sessionId = session.Id, update });
}

async Task EmitAsync(FakeSession session, string type, object data)
{
  var id = Interlocked.Increment(ref session.EventId);
  var payload = JsonSerializer.Serialize(new { id, v = 1, type, data });
  lock (session.Replay)
  {
    session.Replay.Add((id, payload));
    if (session.Replay.Count > 8_000) session.Replay.RemoveAt(0);
    foreach (var subscriber in session.Subscribers.Values) subscriber.Writer.TryWrite(payload);
  }
  await Task.CompletedTask;
}

async Task BroadcastRawAsync(FakeSession session, string payload)
{
  foreach (var subscriber in session.Subscribers.Values)
  {
    await subscriber.Writer.WriteAsync(payload);
  }
}

async Task WriteMarkerAsync(string name, object value)
{
  if (runtime.Length == 0)
  {
    return;
  }
  Directory.CreateDirectory(runtime);
  await File.WriteAllTextAsync(
    Path.Combine(runtime, name),
    JsonSerializer.Serialize(value)
  );
}

async Task<McpToolResult> InvokeHostToolAsync(string tool, object arguments)
{
  var qwenHome = Environment.GetEnvironmentVariable("QWEN_HOME")
    ?? throw new InvalidOperationException("QWEN_HOME was not configured.");
  using var config = JsonDocument.Parse(
    await File.ReadAllTextAsync(Path.Combine(qwenHome, "settings.json"))
  );
  var endpoint = config.RootElement.GetProperty("mcpServers")
    .GetProperty("agentic_router").GetProperty("httpUrl").GetString()
    ?? throw new InvalidOperationException("Agentic Router MCP URL was not configured.");
  var token = Environment.GetEnvironmentVariable("AGENTIC_ROUTER_MCP_TOKEN")
    ?? throw new InvalidOperationException("Agentic Router MCP token was not configured.");
  using var client = new HttpClient();
  client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
  client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
  await SendMcpAsync(client, endpoint, 1, "initialize", new
  {
    protocolVersion = "2025-03-26",
    capabilities = new { },
    clientInfo = new { name = "fake-qwen-code", version = "1" }
  });
  await SendMcpNotificationAsync(client, endpoint, "notifications/initialized");
  using var prompts = await SendMcpAsync(client, endpoint, 2, "prompts/list", new { });
  if (prompts.RootElement.GetProperty("result").GetProperty("prompts").ValueKind != JsonValueKind.Array)
  {
    throw new InvalidOperationException("Agentic Router MCP prompts/list was not compatible.");
  }
  using var resources = await SendMcpAsync(client, endpoint, 3, "resources/list", new { });
  if (resources.RootElement.GetProperty("result").GetProperty("resources").ValueKind != JsonValueKind.Array)
  {
    throw new InvalidOperationException("Agentic Router MCP resources/list was not compatible.");
  }
  using var tools = await SendMcpAsync(client, endpoint, 4, "tools/list", new { });
  var advertised = tools.RootElement.GetProperty("result").GetProperty("tools")
    .EnumerateArray().FirstOrDefault(
      candidate => string.Equals(candidate.GetProperty("name").GetString(), tool, StringComparison.Ordinal)
    );
  if (advertised.ValueKind == JsonValueKind.Undefined)
  {
    throw new InvalidOperationException($"Agentic Router MCP tool '{tool}' was not advertised.");
  }
  var serializedArguments = JsonSerializer.SerializeToElement(arguments);
  if (
    serializedArguments.TryGetProperty("stepId", out _)
    && !advertised.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("stepId", out _)
  )
  {
    throw new InvalidOperationException($"Agentic Router MCP tool '{tool}' omitted its plan step binding schema.");
  }
  using var response = await SendMcpAsync(client, endpoint, 5, "tools/call", new
  {
    name = tool,
    arguments
  });
  var result = response.RootElement.GetProperty("result");
  return new McpToolResult(
    !result.GetProperty("isError").GetBoolean(),
    result.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty
  );
}

object UserInputFixtureQuestions()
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

async Task RunHostStepAsync(List<McpStepResult> steps, string tool, object arguments)
{
  var result = await InvokeHostToolAsync(tool, arguments);
  steps.Add(new McpStepResult(tool, result.Succeeded, result.Output));
}

async Task<JsonDocument> SendMcpAsync(
  HttpClient client,
  string endpoint,
  int id,
  string method,
  object parameters
)
{
  using var response = await client.PostAsJsonAsync(endpoint, new
  {
    jsonrpc = "2.0",
    id,
    method,
    @params = parameters
  });
  response.EnsureSuccessStatusCode();
  return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
}

async Task SendMcpNotificationAsync(HttpClient client, string endpoint, string method)
{
  using var response = await client.PostAsJsonAsync(endpoint, new
  {
    jsonrpc = "2.0",
    method
  });
  response.EnsureSuccessStatusCode();
}

bool HasRegisteredClient(HttpContext context, FakeSession session) =>
  string.Equals(
    context.Request.Headers["X-Qwen-Client-Id"].ToString(),
    session.ClientId,
    StringComparison.Ordinal
  );

object InvalidClientBody(FakeSession session, HttpContext context)
{
  var clientId = context.Request.Headers["X-Qwen-Client-Id"].ToString();
  return new
  {
    error = $"Client id \"{clientId}\" is not registered for session {session.Id}",
    code = "invalid_client_id",
    sessionId = session.Id,
    clientId
  };
}

IResult InvalidClient(FakeSession session, HttpContext context) =>
  Results.Json(
    InvalidClientBody(session, context),
    statusCode: StatusCodes.Status400BadRequest
  );

sealed class FakeSession
{
  public FakeSession(string id, string clientId, string cwd)
  {
    Id = id;
    ClientId = clientId;
    Cwd = cwd;
  }

  public string Id { get; }

  public string ClientId { get; }

  public string Cwd { get; }

  public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

  public string Model { get; set; } = string.Empty;

  public string ModelRouteId { get; set; } = string.Empty;

  public string? ActivePromptId { get; set; }

  public int PromptNumber;

  public int ContinuityHydrations;

  public int PromptSubmissionNumber;

  public long EventId;

  public bool ReplayGap;

  public List<(long Id, string Payload)> Replay { get; } = [];

  public ConcurrentDictionary<string, byte> SettledSteerIds { get; } = new(StringComparer.Ordinal);

  public ConcurrentDictionary<string, string> PendingSteerIds { get; } = new(StringComparer.Ordinal);

  public ConcurrentDictionary<string, byte> PromotedSteerIds { get; } = new(StringComparer.Ordinal);

  public int SteerQueries;

  public ConcurrentDictionary<Guid, Channel<string>> Subscribers { get; } = new();
}

sealed record PendingPermission(
  string SessionId,
  string PromptId,
  bool ContinueAfterRejection = false
);

sealed record McpToolResult(bool Succeeded, string Output);

sealed record McpStepResult(string Tool, bool Succeeded, string Output);
