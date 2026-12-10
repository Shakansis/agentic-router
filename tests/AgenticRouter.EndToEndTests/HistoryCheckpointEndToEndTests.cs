using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class HistoryCheckpointEndToEndTests : ChatEndToEndTestBase<HistoryCheckpointEndToEndTests>
{
  private const string FixturePrompt = "history-checkpoint read fixture. Only inspect the file and report the findings.";
  private const string FixtureText = "checkpoint fixture — preserve this result and its position.";
  private static readonly string[] ReadTools = ["search_text", "read_file", "read_files"];

  [TestMethod]
  [Timeout(300_000, CooperativeCancellation = true)]
  public async Task ReadOnlyToolsDoNotRewriteTheConversationAndReplayLosslessly()
  {
    var benchmark = Environment.GetEnvironmentVariable("AR_E2E_HISTORY_CHECKPOINT_BENCHMARK");
    var fixtureMiB = benchmark is null or "before-small" ? 0 : 74;
    var environment = _environment;
    var parallelMode = benchmark is null or "before-auto" or "after-auto" ? "auto" : "off";
    using var settings = await environment.HttpClient.GetAsync("api/settings");
    settings.EnsureSuccessStatusCode();
    var configuration = JsonNode.Parse(await settings.Content.ReadAsStringAsync())!;
    configuration["execution"]!["parallelToolExecution"] = parallelMode;
    using var configured = await environment.HttpClient.PutAsJsonAsync("api/settings", configuration);
    configured.EnsureSuccessStatusCode();
    var fixture = await PrepareConversationAsync(environment, fixtureMiB);
    var snapshots = new List<CanonicalRecordVersion>();
    environment.FakeOllama.BeforeChatResponse = request =>
    {
      if (request.Messages.Any(message => message.Content.Contains(FixturePrompt, StringComparison.Ordinal)))
        snapshots.Add(ReadCanonicalVersion(fixture.CanonicalPath));
      return Task.CompletedTask;
    };

    var traffic = Stopwatch.StartNew();
    using var streaming = new HttpClient { BaseAddress = environment.BaseUri, Timeout = TimeSpan.FromMinutes(4) };
    using var response = await streaming.PostAsJsonAsync("api/chat/stream", CreateRequest(fixture));
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    traffic.Stop();
    environment.FakeOllama.BeforeChatResponse = null;
    Assert.HasCount(4, snapshots, string.Join(", ", events.Select(item => (string?)item["type"])));

    var recorded = events.Where(item => (string?)item["type"] == "tools.call-recorded").ToArray();
    Assert.HasCount(ReadTools.Length, recorded);
    var intervals = ReadTools.Select(tool => MeasureToolInterval(events, tool)).ToArray();
    var save = events.Last(item => (string?)item["hostFileProgress"]?["action"] == "Saving conversation"
      && (string?)item["hostFileProgress"]?["state"] == "completed")["hostFileProgress"]!;
    TestContext.WriteLine($"CHECKPOINT_BENCHMARK fixture_mib={fixtureMiB} parallel={parallelMode} host={string.Join(",", intervals.Select(item => $"{item.Tool}:{item.Host:F1}ms"))} final_save_ms={(long?)save["elapsedMilliseconds"]} traffic_ms={traffic.ElapsedMilliseconds} versions={snapshots.Distinct().Count()}");
    var latency = environment.ApiOutput.Split('\n')
      .LastOrDefault(line => line.Contains("history_journal_ms=", StringComparison.Ordinal));
    if (latency is not null) TestContext.WriteLine(latency);

    if (benchmark is "before" or "before-small" or "before-auto") return;
    Assert.HasCount(1, snapshots.Distinct(),
      "Search and read-only results must not rewrite the canonical conversation between inferences.");
    if (benchmark is not null) return;
    var completed = await ReadTimelineAsync(environment, fixture);
    AssertSameTimeline(
      VisibleFacts(events).ToArray(),
      VisibleFacts(completed).ToArray());
    Assert.IsTrue(completed.Any(item => ((string?)item["localAction"]?["resultOutput"])?
      .Contains(FixtureText, StringComparison.Ordinal) == true));
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task RestartRestoresAlreadyPublishedToolEventsInTheirOriginalOrder(bool mutation)
  {
    var environment = _environment;
    var fixture = await PrepareConversationAsync(environment, fixtureMiB: 0);
    var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var tool = mutation ? "create_file" : "search_text";
    environment.FakeOllama.BeforeChatResponse = request => request.Messages.Any(message => message.ToolName == tool)
      ? pause.Task : Task.CompletedTask;

    var published = new List<JsonObject>();
    JsonObject? completedAction = null;
    try
    {
      using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat/stream")
      {
        Content = JsonContent.Create(CreateRequest(fixture, mutation ? "execute create file" : FixturePrompt))
      };
      using var response = await environment.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
        TestContext.CancellationToken);
      response.EnsureSuccessStatusCode();
      using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(TestContext.CancellationToken));
      while (await reader.ReadLineAsync(TestContext.CancellationToken) is { } line)
      {
        if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
        var item = JsonNode.Parse(line[6..])!.AsObject();
        published.Add(item);
        if ((string?)item["localAction"]?["tool"] == tool && (string?)item["localAction"]?["state"] == "completed")
          completedAction = item;
        if (completedAction is not null && (!mutation || (string?)item["type"] == "tools.call-recorded"))
          break;
      }
      Assert.IsNotNull(completedAction, $"The Host never published a result for {tool}.");
      if (!mutation) Assert.Contains("checkpoint", (string)completedAction["localAction"]!["resultOutput"]!);
      await environment.RestartApplicationAsync();
    }
    finally
    {
      pause.TrySetResult();
      environment.FakeOllama.BeforeChatResponse = null;
    }

    var restored = await ReadTimelineAsync(environment, fixture, interrupted: true);
    var visible = VisibleFacts(published).ToArray();
    AssertSameTimeline(visible, VisibleFacts(restored).Take(visible.Length).ToArray());
    Assert.HasCount(1, restored.Where(item => (string?)item["localAction"]?["tool"] == tool
      && (string?)item["localAction"]?["state"] == "completed"));
    if (mutation)
    {
      var executionId = completedAction["localAction"]!["executionSessionId"]!.GetValue<string>();
      using var review = await environment.HttpClient.GetAsync(
        $"api/execution-sessions/{executionId}/review?conversationSessionId={fixture.SessionId}&workspaceId={fixture.WorkspaceId}");
      review.EnsureSuccessStatusCode();
      var savedReview = JsonNode.Parse(await review.Content.ReadAsStringAsync())!;
      Assert.IsTrue(savedReview["files"]!.AsArray().Any(file => (string?)file?["relativePath"] == "hello.txt"
        && (bool?)file?["verified"] == true), "The verified mutation review must survive the restart.");
      var record = JsonNode.Parse(await File.ReadAllTextAsync(fixture.CanonicalPath))!;
      Assert.IsTrue(record["executionRollbacks"]!.AsArray().Any(snapshot => (string?)snapshot?["id"] == executionId
        && snapshot?["files"]?.AsArray().Any(file => (string?)file?["relativePath"] == "hello.txt") == true),
        "The mutation's rollback snapshot must be durably folded into the conversation.");
      Assert.IsTrue(File.Exists(Path.Combine(environment.WorkspaceDirectory, "hello.txt")));
    }
  }

  private static async Task<Fixture> PrepareConversationAsync(TestEnvironment environment, int fixtureMiB)
  {
    using var workspaces = await environment.HttpClient.GetAsync("api/workspaces");
    workspaces.EnsureSuccessStatusCode();
    var workspaceId = JsonNode.Parse(await workspaces.Content.ReadAsStringAsync())!["activeWorkspaceId"]!.GetValue<string>();
    using var history = await environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true });
    history.EnsureSuccessStatusCode();
    var sessionId = Guid.NewGuid().ToString("N");
    using var saved = await environment.HttpClient.PutAsJsonAsync("api/sessions/current", new
    {
      sessionId,
      interactionMode = "execute",
      selectedModel = "qwen3-coder:30b",
      state = "completed",
      messages = new[]
      {
        new { role = "user", content = "Previous question." },
        new { role = "assistant", content = "Previous answer." }
      }
    });
    saved.EnsureSuccessStatusCode();
    await File.WriteAllTextAsync(Path.Combine(environment.WorkspaceDirectory, "history-checkpoint.txt"), FixtureText);
    var canonicalPath = Path.Combine(environment.DataDirectory, "workspaces", workspaceId, "sessions", sessionId + ".json");
    if (fixtureMiB > 0)
    {
      await environment.RestartApplicationAsync(async () =>
      {
        var canonical = JsonNode.Parse(await File.ReadAllTextAsync(canonicalPath))!;
        var random = new Random(40302);
        var motif = new byte[1850];
        var unique = new byte[144_000];
        random.NextBytes(motif);
        var block = Convert.ToBase64String(motif);
        var timeline = new JsonArray();
        for (var index = 0; index < fixtureMiB; index++)
        {
          random.NextBytes(unique);
          timeline.Add(new JsonObject
          {
            ["requestId"] = "seeded-history",
            ["type"] = "fixture.diagnostic",
            ["timestamp"] = DateTimeOffset.UtcNow,
            ["message"] = $"{index:D3}:" + Convert.ToBase64String(unique) + string.Concat(Enumerable.Repeat(block, 347))
          });
        }
        canonical["messages"]![1]!["timeline"] = timeline;
        await File.WriteAllTextAsync(canonicalPath, canonical.ToJsonString());
      });
    }
    return new(sessionId, workspaceId, canonicalPath);
  }

  private static object CreateRequest(Fixture fixture, string prompt = FixturePrompt) => new
  {
    workspaceId = fixture.WorkspaceId,
    conversationSessionId = fixture.SessionId,
    browserSessionId = Guid.NewGuid().ToString("N"),
    message = prompt,
    model = "qwen3-coder:30b",
    history = Array.Empty<object>(),
    harness = "native",
    interactionMode = "execute",
    executionStrategy = "direct",
    approvalPolicy = "auto"
  };

  private static CanonicalRecordVersion ReadCanonicalVersion(string path)
  {
    var file = new FileInfo(File.Exists(path) ? path : path + ".gz");
    return new(file.Length, file.LastWriteTimeUtc);
  }

  private static (string Tool, double Host) MeasureToolInterval(JsonObject[] events, string tool)
  {
    var started = Array.FindIndex(events,
      item => (string?)item["type"] == "action.execution-started" && (string?)item["localAction"]?["tool"] == tool);
    Assert.IsGreaterThanOrEqualTo(0, started, $"Missing execution start for {tool}.");
    var batch = Array.FindLastIndex(events, started, item => (string?)item["type"] == "tools.batch-created");
    var next = Array.FindIndex(events, started + 1,
      item => (string?)item["type"] == "inference.progress" && (string?)item["inferenceProgress"]?["stage"] == "waiting");
    Assert.IsTrue(started >= 0 && batch >= 0 && next >= 0, $"Missing tool boundaries for {tool}.");
    return (tool, ((DateTimeOffset)events[next]["timestamp"]! - (DateTimeOffset)events[batch]["timestamp"]!).TotalMilliseconds);
  }

  private static async Task<JsonObject[]> ReadTimelineAsync(TestEnvironment environment, Fixture fixture, bool interrupted = false)
  {
    using var stored = await environment.HttpClient.GetAsync($"api/sessions/{fixture.SessionId}?workspaceId={fixture.WorkspaceId}");
    stored.EnsureSuccessStatusCode();
    var messages = JsonNode.Parse(await stored.Content.ReadAsStringAsync())!["messages"]!.AsArray();
    var timelineOwner = interrupted
      ? messages.Last(item => item?["timeline"] is JsonArray { Count: > 0 })
      : messages.Last(item => (string?)item?["role"] == "assistant");
    return timelineOwner!["timeline"]!.AsArray().Select(item => item!.AsObject()).ToArray();
  }

  private static IEnumerable<string> VisibleFacts(IEnumerable<JsonObject> events)
  {
    // The browser transport may join consecutive deltas. Compare the exact resulting text and tool boundaries.
    (string? Type, string? Block, string? Role) pending = default;
    var text = new StringBuilder();
    foreach (var item in events)
    {
      var type = (string?)item["type"];
      if (type is "reasoning.delta" or "response.delta")
      {
        var current = (type, (string?)item["contentBlockId"], (string?)item["authorRole"]);
        if (current != pending && text.Length > 0)
        {
          yield return $"{pending}|{text}";
          text.Clear();
        }
        pending = current;
        text.Append((string?)item[type == "reasoning.delta" ? "reasoningDelta" : "delta"]);
        continue;
      }
      if (type is not ("action.proposed" or "action.approved" or "action.execution-started"
        or "action.output" or "action.edit-applied" or "response.completed"))
        continue;
      if (text.Length > 0)
      {
        yield return $"{pending}|{text}";
        text.Clear();
      }
      pending = default;
      var action = item["localAction"];
      yield return string.Join('|', type, (string?)action?["tool"], (string?)action?["state"],
        (string?)action?["actionId"], (string?)action?["resultOutput"], (string?)item["responseTail"]);
    }
    if (text.Length > 0) yield return $"{pending}|{text}";
  }

  private static void AssertSameTimeline(string[] expected, string[] actual)
  {
    var differences = Enumerable.Range(0, Math.Max(expected.Length, actual.Length))
      .Where(index => expected.ElementAtOrDefault(index) != actual.ElementAtOrDefault(index))
      .Select(index => $"{index}: expected {expected.ElementAtOrDefault(index)}, actual {actual.ElementAtOrDefault(index)}");
    Assert.IsTrue(expected.SequenceEqual(actual),
      "Replay must preserve the order and content of visible events.\n" + string.Join('\n', differences));
  }

  private sealed record Fixture(string SessionId, string WorkspaceId, string CanonicalPath);
  private sealed record CanonicalRecordVersion(long Bytes, DateTime LastWriteTimeUtc);
}
