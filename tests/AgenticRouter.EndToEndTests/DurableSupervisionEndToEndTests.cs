using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class DurableSupervisionEndToEndTests
  : ChatEndToEndTestBase<DurableSupervisionEndToEndTests>
{
  [TestMethod]
  [DataRow(false, false)]
  [DataRow(false, true)]
  [DataRow(true, false)]
  [DataRow(true, true)]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task OversizedSupervisionHistoryRecoversAtAdmission(bool resume, bool manyMessages)
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    const string marker = "AGENTIC_ROUTER_PERSISTED_HISTORY_COMPACTION_V1";
    const string requirement = "ADMISSION-CONSTRAINT: preserve existing configuration.";
    var history = manyMessages
      ? Enumerable.Range(0, 120).Select(index => new
      {
        role = index % 2 == 0 ? "user" : "assistant",
        content = index % 2 == 0 ? requirement : "Accepted constraint."
      }).ToArray()
      : [new { role = "assistant", content = string.Concat(Enumerable.Range(0, 8).Select(index =>
          marker + "\nPreviously compacted continuity context:\n"
          + "Requirements and constraints:\n- " + requirement
          + "\n" + string.Join("\n", Enumerable.Range(0, 80).Select(item => $"- REQUIRED-{item:D2}: retain this distinct restriction."))
          + "\nDecisions and relevant facts:\n- Historical tool diagnostic " + new string('x', 40_000)
          + "\nImportant file and workspace changes:\n- Verified edit: preserved.txt"
          + "\nUnresolved work and failures:\n- Recheck outstanding validation.\n")) }];
    string runId;
    if (resume)
    {
      _ = await EnableHistoryAsync();
      var prepared = await PrepareAsync("manual");
      runId = prepared["runId"]!.GetValue<string>();
      var instructionsPath = Path.Combine(_environment.WorkspaceDirectory, "AGENTS.md");
      await File.WriteAllTextAsync(instructionsPath, "# Changed after checkpoint\n");
      await _environment.RestartApplicationAsync();
      await WaitForStateAsync(runId, "awaiting-user", TimeSpan.FromSeconds(10));
      File.Delete(instructionsPath);
      await Page.GotoAsync("/");
      await PostFromBrowserAsync($"/api/supervision/runs/{runId}/resume", new
      {
        browserSessionId = Guid.NewGuid().ToString("N"),
        history
      });
    }
    else
    {
      await Page.GotoAsync("/");
      var prepared = await PostFromBrowserAsync("/api/supervision/runs/prepare", new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "Build the complete local application in bounded steps",
        model = "qwen3-coder:30b",
        harness = "native",
        browserSessionId = Guid.NewGuid().ToString("N"),
        approvalPolicy = "auto",
        resumePolicy = "manual",
        history
      });
      runId = prepared["runId"]!.GetValue<string>();
      Assert.HasCount(0, _environment.FakeOllama.Requests, "Admission must not invoke a summarizing model.");
      await PostFromBrowserAsync($"/api/supervision/runs/{runId}/start", new { });
    }
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>(), completed.ToJsonString());
    var prompts = _environment.FakeOllama.Requests.SelectMany(request => request.Messages).Select(message => message.Content).ToArray();
    Assert.IsTrue(prompts.Any(content => content.Contains(requirement, StringComparison.Ordinal)));
    if (!manyMessages)
    {
      var summaries = prompts.Where(content => content.Contains(marker, StringComparison.Ordinal)).ToArray();
      Assert.IsNotEmpty(summaries);
      Assert.IsTrue(summaries.All(content => Regex.Matches(content, marker).Count == 1));
      Assert.IsTrue(summaries.Any(content => content.Contains("preserved.txt", StringComparison.Ordinal)));
      Assert.IsTrue(summaries.Any(content => content.Contains("Recheck outstanding validation.", StringComparison.Ordinal)));
      Assert.IsTrue(summaries.Any(content => content.Contains("REQUIRED-00", StringComparison.Ordinal)
        && content.Contains("REQUIRED-79", StringComparison.Ordinal)));
      var activity = await Page.EvaluateAsync<string>(
        "async url => await (await fetch(url)).text()", $"/api/supervision/runs/{runId}/events?follow=false");
      StringAssert.Contains(activity, "Host history compacted for inference");
    }
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task LongSupervisionObjectiveReachesTheModelIntactAfterRestart()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    _ = await EnableHistoryAsync();
    var objective = "Build the complete local application in bounded steps.\n"
      + string.Concat(Enumerable.Range(1, 400).Select(index => $"Requirement {index}: preserve the existing application behavior.\n"))
      + "FINAL REQUIRED CONSTRAINT: keep the existing configuration.";
    Assert.IsGreaterThan(16_384, objective.Length);

    var prepared = await PrepareAsync("auto-safe", objective: objective);
    var runId = prepared["runId"]!.GetValue<string>();
    await _environment.RestartApplicationAsync();

    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>(), completed.ToJsonString());
    Assert.AreEqual(objective, completed["objective"]!.GetValue<string>());
    Assert.IsTrue(_environment.FakeOllama.Requests.SelectMany(request => request.Messages)
      .Any(message => message.Content.Contains(objective, StringComparison.Ordinal)),
      "The supervisor must receive the original objective after the checkpoint is restored.");
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task OversizedRequiredSupervisionConstraintsFailWithoutInference()
  {
    _environment.FakeOllama.Reset();
    await Page.GotoAsync("/");
    var result = await Page.EvaluateAsync<string>("""
      async workspaceId => {
        const response = await fetch('/api/supervision/runs/prepare', {
          method: 'POST', headers: {'Content-Type': 'application/json'},
          body: JSON.stringify({ workspaceId, objective: 'Keep all specified requirements.', model: 'qwen3-coder:30b',
            harness: 'native', browserSessionId: 'oversized-required-context',
            history: [{role: 'user', content: 'Mandatory constraint '.repeat(20000)}]})
        });
        return JSON.stringify({status: response.status, error: await response.json()});
      }
      """, await ActiveWorkspaceIdAsync());
    var error = JsonNode.Parse(result)!;
    Assert.AreEqual(413, error["status"]!.GetValue<int>());
    Assert.AreEqual("supervision-history-too-large", error["error"]!["code"]!.GetValue<string>());
    StringAssert.Contains(error["error"]!["message"]!.GetValue<string>(), "required constraints");
    Assert.HasCount(0, _environment.FakeOllama.Requests);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ContinuityProjectionDoesNotMoveTheNativeHistoryCursorBackwards()
  {
    await Page.GotoAsync("/");
    var history = new List<object>
    {
      new { role = "assistant", content = "AGENTIC_ROUTER_PERSISTED_HISTORY_COMPACTION_V1\nRequirements and constraints:\n- CURSOR-CONSTRAINT: preserve config.\n" }
    };
    for (var index = 0; index < 10; index++)
    {
      history.Add(new { role = "user", content = $"CURSOR-USER-{index}: inspect the existing artifact." });
      history.Add(new { role = "assistant", content = new string('x', 20_000) });
    }
    var browserId = Guid.NewGuid().ToString("N");
    async Task SendAsync(IReadOnlyList<object> messages)
    {
      var stream = await Page.EvaluateAsync<string>("""
        async request => await (await fetch('/api/chat/stream', {
          method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(request)
        })).text()
        """, new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "Inspect the existing workspace.",
        history = messages,
        model = "qwen3.8:27b-gpu0",
        harness = "qwen-code",
        browserSessionId = browserId,
        interactionMode = "execute",
        executionStrategy = "direct",
        approvalPolicy = "auto"
      });
      Assert.IsFalse(ParseSseEvents(stream).Any(item => item["type"]!.GetValue<string>() == "error"), stream);
    }
    await SendAsync(history);
    var promptPath = Path.Combine(_environment.DataDirectory, "qwen-code-runtime", "fake-qwen-prompt.json");
    var first = JsonNode.Parse(await File.ReadAllTextAsync(promptPath))!;
    StringAssert.Contains(first["text"]!.GetValue<string>(), "CURSOR-CONSTRAINT");
    // Same canonical positions, with previously large optional observations reduced.
    for (var index = 2; index < history.Count; index += 2)
      history[index] = new { role = "assistant", content = "Recorded observation." };
    await SendAsync(history);
    var second = JsonNode.Parse(await File.ReadAllTextAsync(promptPath))!;
    Assert.AreEqual(first["sessionId"]!.GetValue<string>(), second["sessionId"]!.GetValue<string>());
    Assert.IsFalse(second["text"]!.GetValue<string>().Contains("CURSOR-USER", StringComparison.Ordinal));
    Assert.IsFalse(second["text"]!.GetValue<string>().Contains("Canonical Agentic Router conversation", StringComparison.Ordinal));
  }

  private async Task<JsonNode> PostFromBrowserAsync(string url, object body)
  {
    var result = await Page.EvaluateAsync<string>("""
      async ({url, body}) => {
        const response = await fetch(url, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)});
        const text = await response.text();
        if (!response.ok) throw new Error(text);
        return text;
      }
      """, new { url, body });
    return JsonNode.Parse(result)!;
  }

  [TestMethod]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task SupervisionDirectiveInChatAndUnavailableCloudRouteFailBeforeInference()
  {
    _environment.FakeOllama.Reset();
    _environment.FakeCloud.Reset();

    using var chatResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "/supervisor build the complete local application",
        model = "alpha:latest",
        history = Array.Empty<object>(),
        interactionMode = "chat",
        harness = "native",
        approvalPolicy = "auto",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    chatResponse.EnsureSuccessStatusCode();
    var chatEvents = ParseSseEvents(
      await chatResponse.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "supervision-execute-required",
      chatEvents.Single(
        item => item["type"]!.GetValue<string>() == "error"
      )["error"]!["code"]!.GetValue<string>()
    );

    using var cloudResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "Build the complete application",
        model = "groq::openai/gpt-oss-120b",
        harness = "native",
        browserSessionId = Guid.NewGuid().ToString("N"),
        approvalPolicy = "auto",
        resumePolicy = "manual"
      }
    );
    Assert.AreEqual(
      HttpStatusCode.Conflict,
      cloudResponse.StatusCode
    );
    var cloudError = JsonNode.Parse(
      await cloudResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    Assert.AreEqual(
      "supervision-model-unavailable",
      cloudError["code"]!.GetValue<string>()
    );
    using var contradictoryAutoResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "Build the complete application",
        model = "groq::openai/gpt-oss-120b",
        harness = "native",
        autoModelHarness = true,
        browserSessionId = Guid.NewGuid().ToString("N"),
        approvalPolicy = "auto",
        resumePolicy = "manual"
      }
    );
    Assert.AreEqual(
      HttpStatusCode.BadRequest,
      contradictoryAutoResponse.StatusCode
    );
    var contradictoryAutoError = JsonNode.Parse(
      await contradictoryAutoResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    Assert.AreEqual(
      "supervision-auto-route-provider-unsupported",
      contradictoryAutoError["code"]!.GetValue<string>()
    );
    Assert.HasCount(
      0,
      _environment.FakeOllama.Requests
    );
    Assert.HasCount(
      0,
      _environment.FakeCloud.Requests
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoKeepsFiveStructuredItemsInDirectExecution()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var client = new HttpClient
    {
      BaseAddress = _environment.BaseUri,
      Timeout = TimeSpan.FromSeconds(45)
    };
    const string fiveItemObjective = """
      inspect the project without changing files
      - inspect item one
      - inspect item two
      - inspect item three
      - inspect item four
      - inspect item five
      """;
    using var fiveItemResponse = await client.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = fiveItemObjective,
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "native",
        approvalPolicy = "auto",
        executionStrategy = "auto",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    fiveItemResponse.EnsureSuccessStatusCode();
    var fiveItemEvents = ParseSseEvents(
      await fiveItemResponse.Content.ReadAsStringAsync()
    );
    Assert.HasCount(
      0,
      fiveItemEvents.Where(item => item["type"]!.GetValue<string>().StartsWith(
        "supervision.",
        StringComparison.Ordinal
      ))
    );
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  [DataRow("low")]
  [DataRow("auto")]
  public async Task AutoPromotesSixStructuredItemsWhileDirectOverrideKeepsThemDirect(string workerThinking)
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var inferenceProfiles = _environment.BaselineSettings.InferenceProfiles.ToDictionary(
      pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    inferenceProfiles["supervisor"] = inferenceProfiles["supervisor"] with
    {
      Temperature = 0.25,
      TopK = 28,
      Thinking = "max"
    };
    inferenceProfiles["software-development"] = inferenceProfiles["software-development"] with
    {
      Temperature = 0.57,
      TopP = 0.81,
      TopK = 17,
      MinP = 0.04,
      RepeatPenalty = 1.13,
      RepeatLastN = 96,
      Seed = 271828,
      Thinking = workerThinking
    };
    using var configured = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with { InferenceProfiles = inferenceProfiles });
    configured.EnsureSuccessStatusCode();
    using var client = new HttpClient
    {
      BaseAddress = _environment.BaseUri,
      Timeout = TimeSpan.FromSeconds(45)
    };
    const string objective = """
      create file hello.txt with exact text hello world today
      - inspect the current artifact
      - implement the first bounded component
      - implement the second bounded component
      - implement the third bounded component
      - validate the integrated result
      - review the final artifact
      """;

    HttpResponseMessage automaticResponse;
    try
    {
      automaticResponse = await client.PostAsJsonAsync(
        "api/chat/stream",
        new
        {
          workspaceId = await ActiveWorkspaceIdAsync(),
          message = objective,
          model = "gpt-oss:20b",
          history = Array.Empty<object>(),
          interactionMode = "execute",
          harness = "native",
          approvalPolicy = "auto",
          executionStrategy = "auto",
          browserSessionId = Guid.NewGuid().ToString("N")
        }
      );
    }
    catch (Exception exception)
    {
      Assert.Fail($"{exception}{Environment.NewLine}API output:{Environment.NewLine}{_environment.ApiOutput}");
      throw;
    }
    using var automaticResponseOwner = automaticResponse;
    automaticResponse.EnsureSuccessStatusCode();
    var automaticEvents = ParseSseEvents(
      await automaticResponse.Content.ReadAsStringAsync()
    );
    Assert.HasCount(
      1,
      automaticEvents.Where(item => item["type"]!.GetValue<string>() == "supervision.auto-selected")
    );
    Assert.HasCount(
      1,
      automaticEvents.Where(item => item["type"]!.GetValue<string>() == "response.completed")
    );
    Assert.IsTrue(automaticEvents.Any(item =>
      item["type"]?.GetValue<string>() == "inference.profile-selected"
      && item["message"]?.GetValue<string>()?.Contains("supervisor", StringComparison.Ordinal) == true));
    Assert.IsTrue(_environment.FakeOllama.Requests.Any(request =>
      request.Temperature == 0.25 && request.TopK == 28),
      string.Join("; ", _environment.FakeOllama.Requests.Select(request =>
        $"{request.Model}: temperature={request.Temperature}, topK={request.TopK}")));

    var workers = _environment.FakeOllama.Requests.Where(request => request.Messages.Any(message =>
      message.Content.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal))).ToArray();
    Assert.IsNotEmpty(workers);
    foreach (var worker in workers)
    {
      Assert.AreEqual(0.57, worker.Temperature);
      Assert.AreEqual(0.81, worker.TopP);
      Assert.AreEqual(17, worker.TopK);
      Assert.AreEqual(0.04, worker.MinP);
      Assert.AreEqual(1.13, worker.RepeatPenalty);
      Assert.AreEqual(96, worker.RepeatLastN);
      Assert.AreEqual(271828, worker.Seed);
      Assert.AreEqual(workerThinking == "auto" ? null : workerThinking, worker.Think);
    }

    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    const string directObjective = """
      inspect the project without changing files
      - inspect item one
      - inspect item two
      - inspect item three
      - inspect item four
      - inspect item five
      - inspect item six
      """;
    using var directResponse = await client.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "/direct " + directObjective,
        model = "gpt-oss:20b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "native",
        approvalPolicy = "auto",
        executionStrategy = "auto",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    directResponse.EnsureSuccessStatusCode();
    var directEvents = ParseSseEvents(
      await directResponse.Content.ReadAsStringAsync()
    );
    Assert.HasCount(
      0,
      directEvents.Where(item => item["type"]!.GetValue<string>().StartsWith(
        "supervision.",
        StringComparison.Ordinal
      ))
    );
    Assert.IsFalse(_environment.FakeOllama.Requests.Any(request => request.Messages.Any(
      message => message.Content.Contains("/direct", StringComparison.OrdinalIgnoreCase)
    )));
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task AutoTakesOverAcceptedPlanAboveConfiguredDirectLimit()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var workspaceId = await EnableHistoryAsync();
    using var client = new HttpClient
    {
      BaseAddress = _environment.BaseUri,
      Timeout = TimeSpan.FromSeconds(45)
    };
    HttpResponseMessage response;
    try
    {
      response = await client.PostAsJsonAsync(
        "api/chat/stream",
        new
        {
          workspaceId = await ActiveWorkspaceIdAsync(),
          message = "automatic plan takeover create file hello.txt with exact text hello world today",
          model = "qwen3-coder:30b",
          history = Array.Empty<object>(),
          interactionMode = "execute",
          harness = "native",
          approvalPolicy = "auto",
          executionStrategy = "auto",
          browserSessionId = Guid.NewGuid().ToString("N")
        }
      );
    }
    catch (Exception exception)
    {
      Assert.Fail($"{exception}{Environment.NewLine}API output:{Environment.NewLine}{_environment.ApiOutput}");
      throw;
    }
    using (response)
    {
      response.EnsureSuccessStatusCode();
      var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
      var eventTypes = events.Select(item => item["type"]!.GetValue<string>()).ToArray();
      Assert.IsLessThan(
        Array.IndexOf(eventTypes, "supervision.auto-selected"),
        Array.IndexOf(eventTypes, "execution-plan-created"),
        string.Join(", ", eventTypes)
      );
      Assert.HasCount(1, eventTypes.Where(type => type == "response.completed"));
    }

    using var runsResponse = await _environment.HttpClient.GetAsync("api/supervision/runs");
    runsResponse.EnsureSuccessStatusCode();
    var run = JsonNode.Parse(
      await runsResponse.Content.ReadAsStringAsync()
    )!["runs"]!.AsArray().Select(item => item!.AsObject()).Single(item =>
      item["objective"]!.GetValue<string>().Contains(
        "automatic plan takeover",
        StringComparison.OrdinalIgnoreCase
      )
    );
    Assert.IsTrue(run["durable"]!.GetValue<bool>());
    Assert.IsNull(run["takeover"]!["validationStatus"]);
    var checkpointPath = Path.Combine(_environment.DataDirectory, "workspaces", workspaceId,
      "supervision", run["conversationSessionId"]!.GetValue<string>(), run["runId"]!.GetValue<string>() + ".json");
    Assert.IsTrue(File.Exists(checkpointPath), "The takeover must pass checkpoint validation and persist.");
    Assert.AreEqual(6, run["takeover"]!["detectedPlanSteps"]!.GetValue<int>());
    Assert.AreEqual(5, run["takeover"]!["maximumDirectPlanSteps"]!.GetValue<int>());
    Assert.AreEqual(
      "accepted-plan-step-limit",
      run["takeover"]!["trigger"]!.GetValue<string>()
    );
    Assert.AreEqual(
      "completed",
      run["state"]!.GetValue<string>(),
      run.ToJsonString()
    );
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task AutoTakesOverRevisedLargePlanAfterVerifiedMutation()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var client = new HttpClient
    {
      BaseAddress = _environment.BaseUri,
      Timeout = TimeSpan.FromSeconds(45)
    };
    HttpResponseMessage response;
    try
    {
      response = await client.PostAsJsonAsync(
        "api/chat/stream",
        new
        {
          workspaceId = await ActiveWorkspaceIdAsync(),
          message = "late automatic plan takeover create file hello.txt with exact text hello world today",
          model = "qwen3-coder:30b",
          history = Array.Empty<object>(),
          interactionMode = "execute",
          harness = "native",
          approvalPolicy = "auto",
          executionStrategy = "auto",
          browserSessionId = Guid.NewGuid().ToString("N")
        }
      );
    }
    catch (Exception exception)
    {
      Assert.Fail($"{exception}{Environment.NewLine}API output:{Environment.NewLine}{_environment.ApiOutput}");
      throw;
    }
    using var responseOwner = response;
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.auto-selected"),
      string.Join(", ", events.Select(item => item["type"]!.GetValue<string>()))
    );
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
    );

    using var runsResponse = await _environment.HttpClient.GetAsync("api/supervision/runs");
    runsResponse.EnsureSuccessStatusCode();
    var run = JsonNode.Parse(
      await runsResponse.Content.ReadAsStringAsync()
    )!["runs"]!.AsArray().Select(item => item!.AsObject()).Single(item =>
      item["objective"]!.GetValue<string>().Contains(
        "late automatic plan takeover",
        StringComparison.OrdinalIgnoreCase
      )
    );
    var takeover = run["takeover"]!.AsObject();
    Assert.IsTrue(takeover["afterVerifiedMutation"]!.GetValue<bool>());
    Assert.IsTrue(takeover["files"]!.AsArray().Any(file =>
      file!["relativePath"]!.GetValue<string>() == "hello.txt"
      && file["verified"]!.GetValue<bool>()
    ));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>());
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task AutoRecoversProviderTimeoutAfterVerifiedDirectEffectThroughSupervisor()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var client = new HttpClient
    {
      BaseAddress = _environment.BaseUri,
      Timeout = TimeSpan.FromSeconds(45)
    };
    using var response = await client.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "automatic resource timeout takeover create file hello.txt with exact text hello world today",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "native",
        approvalPolicy = "auto",
        executionStrategy = "auto",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.auto-selected"),
      string.Join(", ", events.Select(item => item["type"]!.GetValue<string>()))
    );
    StringAssert.Contains(
      events.Single(item => item["type"]!.GetValue<string>() == "supervision.auto-selected")["message"]!.GetValue<string>(),
      "recoverable resource failure"
    );
    Assert.HasCount(
      0,
      events.Where(item => item["type"]!.GetValue<string>() == "error")
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "response.completed"),
      string.Join(Environment.NewLine, events.Select(item => item.ToJsonString()))
    );

    using var runsResponse = await _environment.HttpClient.GetAsync("api/supervision/runs");
    runsResponse.EnsureSuccessStatusCode();
    var run = JsonNode.Parse(
      await runsResponse.Content.ReadAsStringAsync()
    )!["runs"]!.AsArray().Select(item => item!.AsObject()).Single(item =>
      item["objective"]!.GetValue<string>().Contains(
        "automatic resource timeout takeover",
        StringComparison.OrdinalIgnoreCase
      )
    );
    Assert.IsTrue(run["takeover"]!["afterVerifiedMutation"]!.GetValue<bool>());
    Assert.AreEqual("completed", run["state"]!.GetValue<string>());
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task AutonomousApprovesExplicitDeleteAndCorrectsAwaitUserWithoutPausing()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    _ = await EnableHistoryAsync();
    var obsoletePath = Path.Combine(_environment.WorkspaceDirectory, "obsolete.txt");
    await File.WriteAllTextAsync(obsoletePath, "obsolete");

    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "autonomous explicit delete obsolete.txt and resolve ordinary ambiguity yourself",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "native",
        approvalPolicy = "ask",
        executionStrategy = "autonomous",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());

    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.autonomous-selected")
    );
    Assert.HasCount(
      0,
      events.Where(item => item["type"]!.GetValue<string>() is
        "action.awaiting-approval" or "supervision.action-awaiting-approval")
    );
    Assert.HasCount(
      0,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.awaiting-user")
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "response.completed"),
      string.Join(Environment.NewLine, events.Select(item => item.ToJsonString()))
    );
    Assert.IsFalse(File.Exists(obsoletePath));
    Assert.IsTrue(_environment.FakeOllama.Requests.Any(request =>
      request.Messages.Any(message => message.Content.Contains(
        "SUPERVISION_AUTONOMOUS_DECISION_V1",
        StringComparison.Ordinal
      ))
    ));

    using var runsResponse = await _environment.HttpClient.GetAsync("api/supervision/runs");
    runsResponse.EnsureSuccessStatusCode();
    var run = JsonNode.Parse(
      await runsResponse.Content.ReadAsStringAsync()
    )!["runs"]!.AsArray().Select(item => item!.AsObject()).Single(item =>
      item["objective"]!.GetValue<string>().Contains(
        "autonomous explicit delete",
        StringComparison.OrdinalIgnoreCase
      )
    );
    Assert.AreEqual("autonomous", run["executionStrategy"]!.GetValue<string>());
    Assert.AreEqual("ask", run["approvalPolicy"]!.GetValue<string>());
    Assert.AreEqual("auto-safe", run["resumePolicy"]!.GetValue<string>());
    Assert.AreEqual("completed", run["state"]!.GetValue<string>());
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task AutonomousCannotBypassTrustedWorkspaceBoundary()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var client = new HttpClient
    {
      BaseAddress = _environment.BaseUri,
      Timeout = TimeSpan.FromSeconds(45)
    };
    var outsidePath = Path.GetFullPath(Path.Combine(
      _environment.WorkspaceDirectory,
      "..",
      "outside-autonomous.txt"
    ));
    await File.WriteAllTextAsync(outsidePath, "must remain");
    try
    {
      using var response = await client.PostAsJsonAsync(
        "api/chat/stream",
        new
        {
          workspaceId = await ActiveWorkspaceIdAsync(),
          message = "autonomous hard boundary",
          model = "qwen3-coder:30b",
          history = Array.Empty<object>(),
          interactionMode = "execute",
          harness = "native",
          approvalPolicy = "auto",
          executionStrategy = "autonomous",
          browserSessionId = Guid.NewGuid().ToString("N")
        }
      );
      response.EnsureSuccessStatusCode();
      var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
      Assert.HasCount(
        1,
        events.Where(item => item["type"]!.GetValue<string>() == "supervision.blocked"),
        string.Join(Environment.NewLine, events.Select(item => item.ToJsonString()))
      );
      Assert.HasCount(
        0,
        events.Where(item => item["type"]!.GetValue<string>() is
          "action.awaiting-approval" or "supervision.action-awaiting-approval")
      );
      Assert.AreEqual("must remain", await File.ReadAllTextAsync(outsidePath));
    }
    finally
    {
      if (File.Exists(outsidePath))
      {
        File.Delete(outsidePath);
      }
    }
  }

  [TestMethod]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task AutonomousApprovalAuthorityIsRejectedOutsideAutonomousSupervision()
  {
    _environment.FakeOllama.Reset();
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "do not execute",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "native",
        approvalPolicy = "autonomous",
        executionStrategy = "direct",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    response.EnsureSuccessStatusCode();
    var error = ParseSseEvents(await response.Content.ReadAsStringAsync())
      .Single(item => item["type"]!.GetValue<string>() == "error");
    Assert.AreEqual(
      "autonomous-approval-requires-supervision",
      error["error"]!["code"]!.GetValue<string>()
    );
    Assert.HasCount(0, _environment.FakeOllama.Requests);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(45_000, CooperativeCancellation = true)]
  public async Task AutonomousShowsPrimaryProgressAndRecoversOneInactiveTurn()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var originalResponse = await _environment.HttpClient.GetAsync("api/settings");
    originalResponse.EnsureSuccessStatusCode();
    var original = JsonNode.Parse(
      await originalResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var updated = original.DeepClone().AsObject();
    updated["runtime"]!["generationTimeoutSeconds"] = 2;
    using var updateResponse = await _environment.HttpClient.PutAsJsonAsync(
      "api/settings",
      updated
    );
    updateResponse.EnsureSuccessStatusCode();

    try
    {
      await Page.GotoAsync("/");
      await Page.GetByRole(
        AriaRole.Button,
        new() { Name = "Execute", Exact = true }
      ).ClickAsync();
      await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
      await Page.SelectComposerOptionAsync("#harness-selector", "native");
      await Page.Locator("#send-strategy-toggle").ClickAsync();
      await Page.Locator(
        "#send-strategy-menu [data-send-strategy=\"autonomous\"]"
      ).ClickAsync();
      await Page.Locator("#message-input").FillAsync(
        "autonomous watchdog feedback compact supervisor plan title create file hello.txt with exact text hello world today"
      );
      await Page.EvaluateAsync(
        """
        () => {
          const summary = document.querySelector('#context-usage-summary-text');
          const markObserved = () => {
            if (summary.textContent?.startsWith('Context ')
              && summary.textContent !== 'Context will be calculated when sending') {
              summary.dataset.contextObserved = 'true';
            }
          };
          new MutationObserver(markObserved).observe(summary,
            { childList: true, characterData: true, subtree: true });
        }
        """
      );
      await Page.Locator("#send-button").ClickAsync();

      var assistant = Page.Locator(".message.assistant").Last;
      await Page.Locator("#snapshot-git-dialog").GetByRole(AriaRole.Button,
        new() { Name = "Continue without file rollback", Exact = true }).ClickAsync();
      await Expect(
        assistant.Locator(".supervision-progress-panel")
      ).ToHaveCountAsync(0);
      await Expect(assistant.Locator(".assistant-progress")).ToContainTextAsync(
        "Autonomous"
      );
      var sessionHeader = assistant.Locator(".execution-session-header");
      await Expect(sessionHeader).Not.ToHaveAttributeAsync("hidden", string.Empty);
      await Expect(sessionHeader).ToBeVisibleAsync();
      await Expect(assistant.Locator(".activity .execution-session-header")).ToHaveCountAsync(0);
      await Expect(assistant.Locator(".assistant-current-activity")).ToContainTextAsync("Planning work");
      await Expect(assistant.Locator(".assistant-current-activity")).ToContainTextAsync(
        "autonomous watchdog feedback"
      );
      await assistant.Locator(".activity > summary").ClickAsync();
      await Expect(sessionHeader).ToBeVisibleAsync();
      await Expect(sessionHeader).ToContainTextAsync("qwen3-coder:30b");
      await Expect(sessionHeader).ToContainTextAsync("native");
      await Expect(sessionHeader).ToContainTextAsync("Autonomous");
      await Expect(sessionHeader).ToContainTextAsync("approval auto");
      await Expect(assistant.Locator(".assistant-work-narrative")).ToContainTextAsync(
        "Supervisor: Planning the work queue for:",
        new() { Timeout = 1_800 }
      );
      await Expect(assistant.Locator(".request-slow-alert")).ToBeVisibleAsync(
        new() { Timeout = 6_000 }
      );
      await Expect(
        assistant.Locator(
          "[data-event-type=\"supervision.turn-slow-warning\"]"
        )
      ).ToHaveCountAsync(1);
      Assert.IsGreaterThan(
        0,
        await assistant.Locator(
          "[data-event-type=\"supervision.turn-status\"]"
        ).CountAsync()
      );
      await Expect(
        assistant.Locator(
          "[data-event-type=\"supervision.turn-slow-critical\"]"
        )
      ).ToHaveCountAsync(1);
      var recoveryEvent = assistant.Locator(
        "[data-event-type=\"supervision.turn-watchdog-recovery\"]"
      );
      try
      {
        await Expect(recoveryEvent).ToHaveCountAsync(1);
      }
      catch (PlaywrightException)
      {
        var activity = await assistant.Locator(".activity-row").AllTextContentsAsync();
        Assert.Fail(
          "Autonomous watchdog recovery was not observed. "
            + $"Narrative: {await assistant.Locator(".assistant-work-narrative").TextContentAsync()} "
            + $"Answer: {await assistant.Locator(".assistant-response").TextContentAsync()} "
            + $"Activity: {string.Join(" | ", activity)} "
            + $"API output: {_environment.ApiOutput}"
        );
      }
      var plan = assistant.Locator(".execution-plan");
      await Expect(plan).ToBeVisibleAsync(
        new() { Timeout = 25_000 }
      );
      await Expect(plan.Locator(".execution-plan-title")).ToHaveTextAsync(
        "Plan"
      );
      await Expect(plan.Locator(".plan-step")).ToHaveCountAsync(1);
      await Expect(plan.Locator(".execution-plan-step-count")).ToContainTextAsync("/1 items");
      var planStepTitle = plan.Locator(".plan-step > span").Nth(1);
      await Expect(planStepTitle).ToHaveTextAsync(
        "Claude Code-3 (Jogo da Velha) · criar o jogo em hello.txt com o conteúdo…"
      );
      await Expect(planStepTitle).ToHaveAttributeAsync(
        "title",
        new System.Text.RegularExpressions.Regex("deliberately verbose implementation details")
      );
      await Expect(Page.Locator("#context-usage-summary-text")).ToHaveAttributeAsync(
        "data-context-observed",
        "true",
        new() { Timeout = 25_000 }
      );
      await plan.Locator("summary").ClickAsync();
      await Expect(plan).ToHaveAttributeAsync("open", string.Empty);
      await Expect(plan.Locator(".plan-item-steps li")).ToHaveTextAsync([
        "Inspecionar o conteúdo existente de hello.txt",
        "Identificar a diferença em relação ao texto solicitado",
        "Aplicar apenas a alteração faltante",
        "Reler hello.txt e conferir o texto exato"
      ]);
      Assert.AreEqual(
        "auto",
        await plan.Locator(".execution-plan-body").EvaluateAsync<string>(
          "element => getComputedStyle(element).overflowY"
        )
      );
      await Page.Locator(".chat-header").ClickAsync();
      await Expect(plan).Not.ToHaveAttributeAsync("open", string.Empty);
      var reasoning = assistant.Locator(".assistant-reasoning").First;
      await Expect(reasoning).ToBeVisibleAsync();
      await Expect(reasoning.Locator(".assistant-reasoning-body")).ToContainTextAsync(
        "The supervisor is reviewing"
      );
      await Expect(reasoning).Not.ToHaveAttributeAsync("open", string.Empty);
      var workerReasoning = assistant.Locator(
        ".assistant-reasoning-body",
        new() { HasText = "Reasoning segment 30" }
      );
      await Expect(workerReasoning.First).ToBeAttachedAsync(
        new() { Timeout = 25_000 }
      );
      Assert.IsGreaterThan(
        0,
        await workerReasoning.CountAsync(),
        "Worker reasoning must remain available beyond the former 24-update cutoff."
      );
      Assert.IsFalse(
        await assistant.Locator(".assistant-reasoning").EvaluateAllAsync<bool>(
          "nodes => nodes.some(node => node.open)"
        ),
        "Supervisor and worker reasoning must remain available but start collapsed."
      );
      await Expect(
        assistant.Locator(
          ".work-action[data-state=\"completed\"] .work-action-file",
          new() { HasText = "hello.txt" }
        ).First
      ).ToBeVisibleAsync();
      var workerCommentary = assistant.Locator(".supervision-update[data-supervision-event='supervision.turn-commentary']")
        .Filter(new() { HasText = "Worker:" }).First;
      await Expect(workerCommentary).ToBeVisibleAsync();
      await Expect(workerCommentary.Locator("time")).ToHaveAttributeAsync("datetime",
        new System.Text.RegularExpressions.Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}"));
      Assert.IsTrue(await assistant.Locator(".assistant-work").EvaluateAsync<bool>("""
        work => {
          const thinking = [...work.querySelectorAll("[data-author-role=worker]")].find(node =>
            node.textContent.includes("Reasoning segment 30"));
          const tool = work.querySelector(".work-action[data-state=completed] .work-action-file");
          return Boolean(thinking && tool && (thinking.compareDocumentPosition(tool) & Node.DOCUMENT_POSITION_FOLLOWING));
        }
        """), "The Worker thinking must precede the tool call it led to.");
      await Expect(assistant.Locator(".assistant-response")).ToContainTextAsync(
        "Completed and verified from current Host evidence",
        new() { Timeout = 25_000 }
      );
      await Expect(
        assistant.Locator(
          ".activity-message",
          new() { HasText = "The active supervised context usage changed." }
        )
      ).ToHaveCountAsync(0);
      Assert.IsTrue(_environment.FakeOllama.Requests.Any(request =>
        request.Messages.Any(message => message.Content.Contains(
          "SUPERVISION_WATCHDOG_RECOVERY_V1",
          StringComparison.Ordinal
        ))
      ));
      Assert.IsTrue(_environment.FakeOllama.Requests.SelectMany(request => request.Messages)
        .Any(message => message.Content.StartsWith("SUPERVISION_WORKER_V1", StringComparison.Ordinal)
          && message.Content.Contains("Planned approach:\nInspecionar o conteúdo existente de hello.txt", StringComparison.Ordinal)));
    }
    finally
    {
      using var restoreResponse = await _environment.HttpClient.PutAsJsonAsync(
        "api/settings",
        original
      );
      restoreResponse.EnsureSuccessStatusCode();
    }
  }

  [TestMethod]
  [DataRow(
    "opencode",
    "opencode-supervised.txt",
    "Created opencode-supervised.txt",
    "Edit",
    null
  )]
  [DataRow(
    "qwen-code",
    "qwen-supervised.txt",
    "Created qwen-supervised.txt and verified the Qwen worker activity.",
    "Create files",
    "List files"
  )]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExternalAutonomousHarnessShowsCommentaryActionsAndExistingProgressSurfaces(
    string harness,
    string relativePath,
    string finalAnswer,
    string mutationLabel,
    string? inspectionLabel
  )
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var targetPath = Path.Combine(_environment.WorkspaceDirectory, relativePath);
    if (File.Exists(targetPath))
    {
      File.Delete(targetPath);
    }
    await Page.GotoAsync("/");
    await Page.GetByRole(
      AriaRole.Button,
      new() { Name = "Execute", Exact = true }
    ).ClickAsync();
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3.8:27b-gpu0");
    await Page.SelectComposerOptionAsync("#harness-selector", harness);
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator(
      "#send-strategy-menu [data-send-strategy=\"autonomous\"]"
    ).ClickAsync();
    using var profile = await _environment.HttpClient.PutAsJsonAsync("api/workspace/validation-profile", new
    {
      name = "Validation activity",
      source = "user",
      steps = new[] { new { id = "runtime", label = "Runtime", executable = "dotnet", arguments = new[] { "--version" }, workingDirectory = ".", timeoutSeconds = 10, required = true } }
    });
    profile.EnsureSuccessStatusCode();
    try
    {
      await Page.Locator("#message-input").FillAsync(
        $"Use {harness} autonomous supervision and expose generic worker activity."
      );
      await Page.Locator("#send-button").ClickAsync();
      await Page.Locator("#snapshot-git-dialog").GetByRole(AriaRole.Button,
        new() { Name = "Continue without file rollback", Exact = true }).ClickAsync();
      await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    }
    finally
    {
      using var removed = await _environment.HttpClient.DeleteAsync("api/workspace/validation-profile");
      removed.EnsureSuccessStatusCode();
    }
    var assistant = Page.Locator(".message.assistant").Last;
    var plan = assistant.Locator(".execution-plan");
    await Expect(plan).ToBeVisibleAsync();
    await Expect(plan.Locator(".plan-step")).ToHaveCountAsync(1);
    var mutation = assistant.Locator(
      ".work-action[data-state=\"completed\"]",
      new() { HasText = relativePath }
    );
    await Expect(mutation).ToBeVisibleAsync();
    await Expect(mutation.Locator(".work-action-label")).ToHaveTextAsync(mutationLabel);
    if (inspectionLabel is not null)
    {
      var inspection = assistant.Locator(
        ".work-action[data-state=\"completed\"]",
        new() { HasText = inspectionLabel }
      );
      await Expect(inspection).ToHaveCountAsync(1);
      await Expect(inspection).ToBeVisibleAsync();
    }
    await Expect(assistant.Locator(".assistant-reasoning").First).ToBeVisibleAsync();
    await Expect(assistant.Locator(".assistant-response")).ToContainTextAsync(
      finalAnswer
    );
    await Expect(assistant.Locator(".execution-completion-summary[aria-label='Host completion summary']")).ToContainTextAsync($"Created: {relativePath}");
    var commentary = assistant.Locator(
      ".activity-row[data-event-type=\"supervision.turn-commentary\"]"
    );
    Assert.IsGreaterThan(0, await commentary.CountAsync());
    await Expect(commentary.First).ToContainTextAsync("I will");
    Assert.IsGreaterThan(
      0,
      await assistant.Locator(
        $"[data-event-type=\"harness.{harness}-effects-observed\"]"
      ).CountAsync()
    );
    Assert.IsGreaterThan(0, await assistant.Locator("[data-event-type=\"validation-started\"]").CountAsync());
    Assert.IsTrue(File.Exists(targetPath));
  }

  [TestMethod]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task ComposerExposesIntegratedCompactStrategySplitButtonIncludingAutonomous()
  {
    await Page.GotoAsync("/");
    await Page.GetByRole(
      AriaRole.Button,
      new() { Name = "Execute", Exact = true }
    ).ClickAsync();
    await Expect(Page.Locator("#send-strategy-toggle")).ToBeVisibleAsync();
    await Expect(Page.Locator("#send-strategy-indicator")).ToHaveTextAsync("A");
    var send = Page.Locator("#send-button");
    var toggle = Page.Locator("#send-strategy-toggle");
    Assert.AreEqual(
      await send.EvaluateAsync<string>("element => getComputedStyle(element).backgroundColor"),
      await toggle.EvaluateAsync<string>("element => getComputedStyle(element).backgroundColor")
    );
    var sendBox = await send.BoundingBoxAsync();
    var toggleBox = await toggle.BoundingBoxAsync();
    Assert.IsNotNull(sendBox);
    Assert.IsNotNull(toggleBox);
    Assert.AreEqual(sendBox.X + sendBox.Width, toggleBox.X, 1);

    await toggle.ClickAsync();
    var menu = Page.Locator("#send-strategy-menu");
    await Expect(menu).ToBeVisibleAsync();
    Assert.IsLessThanOrEqualTo(260, (await menu.BoundingBoxAsync())!.Width);
    Assert.AreEqual(
      "1",
      await menu.EvaluateAsync<string>("element => getComputedStyle(element).opacity")
    );
    await menu.Locator("[data-send-strategy=\"direct\"]").ClickAsync();
    await Expect(Page.Locator("#send-strategy-indicator")).ToHaveTextAsync("D");
    await Expect(Page.Locator("#send-button")).ToHaveAttributeAsync(
      "aria-label",
      "Send message using Direct execution strategy"
    );

    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await menu.Locator("[data-send-strategy=\"autonomous\"]").ClickAsync();
    await Expect(Page.Locator("#send-strategy-indicator")).ToHaveTextAsync("∞");
    await Expect(Page.Locator("#approval-policy")).ToBeDisabledAsync();
    await Expect(Page.Locator("#approval-policy")).ToHaveAttributeAsync(
      "title",
      "Autonomous supervision approves every action the user could permit; hard Host boundaries remain enforced."
    );

    await toggle.ClickAsync();
    await menu.Locator("[data-send-strategy=\"auto\"]").ClickAsync();
    await Expect(Page.Locator("#send-strategy-indicator")).ToHaveTextAsync("A");
    await Expect(Page.Locator("#approval-policy")).ToBeEnabledAsync();
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task GeneralSettingsPersistsDirectLimitAndPhaseEffortProfile()
  {
    using var originalResponse = await _environment.HttpClient.GetAsync("api/settings");
    originalResponse.EnsureSuccessStatusCode();
    var original = JsonNode.Parse(
      await originalResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    try
    {
      await Page.GotoAsync("/");
      await Page.Locator("#open-settings").ClickAsync();
      var limit = Page.Locator("#max-direct-plan-steps");
      await Expect(limit).ToHaveValueAsync("5");
      await Expect(Page.Locator("#phase-effort-plan")).ToHaveValueAsync("high");
      await Expect(Page.Locator("#phase-effort-work")).ToHaveCountAsync(0);
      await Expect(Page.Locator("#phase-effort-verify")).ToHaveValueAsync("medium");
      await Expect(Page.Locator("#phase-effort-complete")).ToHaveValueAsync("low");
      await Expect(Page.Locator("#phase-effort-recovery")).ToHaveValueAsync("high");
      await limit.FillAsync("6");
      await Page.Locator("#phase-effort-plan").SelectOptionAsync("low");
      await Page.Locator("#phase-effort-verify").SelectOptionAsync("low");
      await Page.Locator("#phase-effort-complete").SelectOptionAsync("high");
      await Page.Locator("#phase-effort-recovery").SelectOptionAsync("medium");
      await Page.Locator("#save-settings").ClickAsync();
      await Expect(Page.Locator("#save-status")).ToHaveTextAsync("Saved");

      using var savedResponse = await _environment.HttpClient.GetAsync("api/settings");
      savedResponse.EnsureSuccessStatusCode();
      var saved = JsonNode.Parse(
        await savedResponse.Content.ReadAsStringAsync()
      )!.AsObject();
      Assert.AreEqual(
        6,
        saved["execution"]!["maxDirectPlanSteps"]!.GetValue<int>()
      );
      var effort = saved["execution"]!["phaseEffort"]!;
      Assert.AreEqual("low", effort["plan"]!.GetValue<string>());
      Assert.AreEqual(original["execution"]!["phaseEffort"]!["work"]!.GetValue<string>(), effort["work"]!.GetValue<string>());
      Assert.AreEqual("low", effort["verify"]!.GetValue<string>());
      Assert.AreEqual("high", effort["complete"]!.GetValue<string>());
      Assert.AreEqual("medium", effort["recovery"]!.GetValue<string>());
    }
    finally
    {
      using var restoreResponse = await _environment.HttpClient.PutAsJsonAsync(
        "api/settings",
        original
      );
      restoreResponse.EnsureSuccessStatusCode();
    }
  }

  [TestMethod]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task SettingsRejectsUnknownPhaseEffortAtomically()
  {
    using var originalResponse = await _environment.HttpClient.GetAsync("api/settings");
    originalResponse.EnsureSuccessStatusCode();
    var candidate = JsonNode.Parse(
      await originalResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    candidate["execution"]!["phaseEffort"]!["verify"] = "extreme";

    using var response = await _environment.HttpClient.PutAsJsonAsync(
      "api/settings",
      candidate
    );

    Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    var problem = await response.Content.ReadAsStringAsync();
    StringAssert.Contains(problem, "execution.phaseEffort.verify");
    using var unchangedResponse = await _environment.HttpClient.GetAsync("api/settings");
    unchangedResponse.EnsureSuccessStatusCode();
    var unchanged = JsonNode.Parse(
      await unchangedResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    Assert.AreNotEqual(
      "extreme",
      unchanged["execution"]!["phaseEffort"]!["verify"]!.GetValue<string>()
    );
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task SupervisorPhaseEffortAndWorkerTaskThinkingStaySeparateDuringRecovery(bool none)
  {
    using var originalResponse = await _environment.HttpClient.GetAsync("api/settings");
    originalResponse.EnsureSuccessStatusCode();
    var original = JsonNode.Parse(
      await originalResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var configured = original.DeepClone().AsObject();
    configured["execution"]!["phaseEffort"] = new JsonObject
    {
      ["plan"] = none ? "none" : "low",
      ["work"] = "high",
      ["verify"] = none ? "none" : "low",
      ["complete"] = "high",
      ["recovery"] = none ? "none" : "medium"
    };
    configured["inferenceProfiles"]!["supervisor"]!["thinking"] = "max";
    configured["inferenceProfiles"]!["software-development"]!["thinking"] = "low";
    configured["inferenceProfiles"]!["software-development"]!["temperature"] = 0.47;

    try
    {
      using var saveResponse = await _environment.HttpClient.PutAsJsonAsync(
        "api/settings",
        configured
      );
      saveResponse.EnsureSuccessStatusCode();
      _environment.FakeOllama.Reset();
      ResetSupervisionFixture();
      _environment.FakeOllama.BooleanThinkingForGptOss = none;
      using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
        "api/supervision/runs/prepare",
        new
        {
          workspaceId = await ActiveWorkspaceIdAsync(),
          objective = "create file hello.txt with exact text hello world today",
          model = "gpt-oss:20b",
          thinking = none ? "none" : (string?)null,
          harness = "native",
          approvalPolicy = "auto",
          resumePolicy = "manual",
          browserSessionId = Guid.NewGuid().ToString("N")
        }
      );
      prepareResponse.EnsureSuccessStatusCode();
      var prepared = JsonNode.Parse(
        await prepareResponse.Content.ReadAsStringAsync()
      )!.AsObject();
      var runId = prepared["runId"]!.GetValue<string>();
      using var startResponse = await _environment.HttpClient.PostAsync(
        $"api/supervision/runs/{runId}/start",
        null
      );
      startResponse.EnsureSuccessStatusCode();

      JsonObject run;
      var deadline = DateTimeOffset.UtcNow.AddSeconds(40);
      do
      {
        await Task.Delay(100);
        run = await GetRunAsync(runId);
        if (run["terminal"]!.GetValue<bool>())
        {
          break;
        }
      } while (DateTimeOffset.UtcNow < deadline);

      Assert.IsTrue(run["terminal"]!.GetValue<bool>(), run.ToJsonString());
      Assert.AreEqual("completed", run["state"]!.GetValue<string>());
      var requests = _environment.FakeOllama.Requests;
      AssertEffort("SUPERVISION_DECOMPOSE_V1", none ? "False" : "low");
      AssertEffort("SUPERVISION_WORKER_V1", none ? "False" : "low");
      AssertEffort("SUPERVISION_VERIFY_V1", none ? "False" : "low");
      AssertEffort("SUPERVISION_CORRECTION_V1", none ? "False" : "low");
      Assert.IsTrue(requests.Where(request => request.Messages.Any(message =>
        message.Content.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal)
          || message.Content.Contains("SUPERVISION_CORRECTION_V1", StringComparison.Ordinal)))
        .All(request => request.Temperature == 0.47));
      Assert.IsFalse(requests.Any(request => request.Messages.Any(message =>
        message.Content.Contains("SUPERVISION_COMPLETE_V1", StringComparison.Ordinal)
      )));

      void AssertEffort(string marker, string expected)
      {
        Assert.IsTrue(
          requests.Any(request =>
            string.Equals(request.Think, expected, StringComparison.Ordinal)
            && request.Messages.Any(message => message.Content.Contains(
              marker,
              StringComparison.Ordinal
            ))),
          $"No Ollama request applied effort '{expected}' for marker '{marker}'."
        );
      }
    }
    finally
    {
      _environment.FakeOllama.BooleanThinkingForGptOss = false;
      using var restoreResponse = await _environment.HttpClient.PutAsJsonAsync(
        "api/settings",
        original
      );
      restoreResponse.EnsureSuccessStatusCode();
    }
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task CorrectAtomicWorkConvergesOnFirstWorkerAttempt()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync("supervision first pass success");

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    Assert.AreEqual(1, run["runtime"]!["totalItems"]!.GetValue<int>());
    Assert.AreEqual(
      1,
      run["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>()
    );
    var telemetry = run["runtime"]!["telemetry"]!.AsObject();
    Assert.AreEqual(1, telemetry["workerAttemptCount"]!.GetValue<int>());
    Assert.AreEqual(1, telemetry["actualWorkspaceMutationCount"]!.GetValue<int>());
    Assert.IsNull(telemetry["rejectionReason"]);
    Assert.IsNull(telemetry["retryReason"]);
    Assert.IsGreaterThanOrEqualTo(0, telemetry["decompositionDurationMilliseconds"]!.GetValue<long>());
    Assert.IsGreaterThanOrEqualTo(0, telemetry["workerDurationMilliseconds"]!.GetValue<long>());
    Assert.IsGreaterThanOrEqualTo(0, telemetry["verificationDurationMilliseconds"]!.GetValue<long>());
    Assert.IsGreaterThanOrEqualTo(0, telemetry["finalCompletionDurationMilliseconds"]!.GetValue<long>());

    using var eventsResponse = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventsResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await eventsResponse.Content.ReadAsStringAsync());
    Assert.HasCount(0, events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.work-rejected"
    ));
    Assert.HasCount(1, events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.worker-started"
    ));
    var preflights = events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.preflight-completed"
    ).ToArray();
    Assert.HasCount(3, preflights);
    StringAssert.Contains(preflights[0]["message"]!.GetValue<string>(), "prepared immutable");
    Assert.HasCount(2, preflights.Where(item =>
      item["message"]!.GetValue<string>().Contains("reused immutable", StringComparison.Ordinal)
    ));
    Assert.IsTrue(preflights.All(item =>
      item["durationMilliseconds"]!.GetValue<long>() >= 0
    ));
    Assert.IsNotEmpty(_environment.FakeOllama.CapabilityQueries);
    Assert.AreEqual(3, _environment.FakeOllama.TagQueryCount);
    Assert.IsEmpty(events.Where(item =>
      item["role"]?.GetValue<string>() == "supervisor"
      && item["message"]?.GetValue<string>().Contains(
        "blocked-mutation-not-performed",
        StringComparison.Ordinal
      ) == true
    ));
    Assert.HasCount(1, events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.deterministic-completion"
    ));
    Assert.AreEqual(
      events.Count(item => item["type"]!.GetValue<string>() is
        "supervision.supervisor-started" or "supervision.verification-started"),
      telemetry["supervisorTransitionCount"]!.GetValue<int>()
    );
    Assert.AreEqual(
      events.Single(item =>
        item["type"]!.GetValue<string>() == "supervision.work-queued"
      )["durationMilliseconds"]!.GetValue<long>(),
      telemetry["decompositionDurationMilliseconds"]!.GetValue<long>()
    );
    Assert.AreEqual(
      events.Single(item =>
        item["type"]!.GetValue<string>() == "supervision.worker-claimed"
      )["durationMilliseconds"]!.GetValue<long>(),
      telemetry["workerDurationMilliseconds"]!.GetValue<long>()
    );
    Assert.AreEqual(
      events.Single(item =>
        item["type"]!.GetValue<string>() == "supervision.work-accepted"
      )["durationMilliseconds"]!.GetValue<long>(),
      telemetry["verificationDurationMilliseconds"]!.GetValue<long>()
    );
    Assert.AreEqual(
      events.Single(item =>
        item["type"]!.GetValue<string>() == "supervision.completed"
      )["durationMilliseconds"]!.GetValue<long>(),
      telemetry["finalCompletionDurationMilliseconds"]!.GetValue<long>()
    );
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
    );
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task ExplicitSupervisorKeepsRouterSelectedWorkerAndUsesEachModelGpuAffinity()
  {
    var configured = _environment.BaselineSettings with
    {
      SupervisorModel = "gpt-oss:20b",
      DefaultGpu = "ollama:1",
      ModelGpuAffinities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
      {
        ["docs:latest"] = "device:GPU-nvidia-4090-fixture",
        ["gpt-oss:20b"] = "device:GPU-nvidia-2070-fixture"
      }
    };
    using var saved = await _environment.PutSettingsAsync(configured);
    Assert.AreEqual(
      HttpStatusCode.OK,
      saved.StatusCode,
      await saved.Content.ReadAsStringAsync()
    );

    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "write documentation supervision first pass success",
        model = "auto",
        harness = "native",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    var preparedRun = await GetRunAsync(runId);
    var route = preparedRun["route"]!.AsObject();
    Assert.AreEqual("docs:latest", route["model"]!.GetValue<string>());
    Assert.AreEqual("gpt-oss:20b", route["supervisorModel"]!.GetValue<string>());
    Assert.AreEqual(
      "NVIDIA GeForce RTX 4090",
      route["workerGpuDeviceName"]!.GetValue<string>()
    );
    Assert.AreEqual(
      "NVIDIA GeForce RTX 2070 SUPER",
      route["supervisorGpuDeviceName"]!.GetValue<string>()
    );
    Assert.IsFalse(route["gpuPlacementConflict"]!.GetValue<bool>());

    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual(
      "completed",
      completed["state"]!.GetValue<string>(),
      completed.ToJsonString()
    );

    var turns = _environment.FakeOllama.Requests.Where(
      request => request.Messages.Count > 0
    ).ToArray();
    var turnPlacements = string.Join(
      ", ",
      turns.Select(request => $"{request.Model}:main_gpu={request.MainGpu?.ToString() ?? "null"}")
    );
    Assert.IsTrue(turns.Any(request =>
      request.Model == "docs:latest" && request.MainGpu == 0
    ), $"The Router-selected Worker must use its explicit model affinity. {turnPlacements}");
    Assert.IsTrue(turns.Any(request =>
      request.Model == "gpt-oss:20b" && request.MainGpu == 1
    ), $"Supervisor turns must use the configured Supervisor model and its affinity. {turnPlacements}");
    Assert.IsFalse(turns.Any(request =>
      request.Model == "gpt-oss:20b" && request.MainGpu != 1
    ));
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task AutomaticSupervisorAndWorkerAffinityUseGeneralDefaultDespiteLegacyRoleGpus()
  {
    var settings = JsonSerializer.SerializeToNode(_environment.BaselineSettings, TestJson.Options)!;
    settings["supervisorModel"] = "gpt-oss:20b";
    settings["defaultGpu"] = "ollama:1";
    settings["coordinatorGpu"] = "ollama:0";
    settings["intentions"]!["documentation"]!["gpu"] = "ollama:0";
    using var saved = await _environment.HttpClient.PutAsJsonAsync("api/settings", settings);
    saved.EnsureSuccessStatusCode();
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    await Page.GotoAsync("/");
    using var prepare = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "write documentation supervision first pass success",
        model = "auto",
        harness = "native",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    prepare.EnsureSuccessStatusCode();
    var runId = JsonNode.Parse(await prepare.Content.ReadAsStringAsync())!["runId"]!.GetValue<string>();
    var prepared = await GetRunAsync(runId);
    Assert.AreEqual("ollama:1", prepared["route"]!["workerGpuSelection"]!.GetValue<string>());
    Assert.AreEqual("ollama:1", prepared["route"]!["supervisorGpuSelection"]!.GetValue<string>());
    using var start = await _environment.HttpClient.PostAsync($"api/supervision/runs/{runId}/start", null);
    start.EnsureSuccessStatusCode();
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>(), completed.ToJsonString());
    var turns = _environment.FakeOllama.Requests.Where(request => request.Messages.Count > 0).ToArray();
    foreach (var model in new[] { "docs:latest", "gpt-oss:20b" })
    {
      var requests = turns.Where(request => request.Model == model).ToArray();
      Assert.IsNotEmpty(requests);
      Assert.IsTrue(requests.All(request => request.MainGpu == 1));
    }
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task VulkanAutoWorkerAndSameWorkerSupervisorDoesNotWarn()
  {
    var configured = _environment.BaselineSettings with
    {
      DefaultGpu = "vulkan:all"
    };
    using var saved = await _environment.PutSettingsAsync(configured);
    Assert.AreEqual(
      HttpStatusCode.OK,
      saved.StatusCode,
      await saved.Content.ReadAsStringAsync()
    );

    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "supervision auto affinity compatibility",
        model = "qwen3-coder:30b",
        harness = "native",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    var run = await GetRunAsync(runId);
    var route = run["route"]!.AsObject();
    Assert.AreEqual("qwen3-coder:30b", route["model"]!.GetValue<string>());
    Assert.AreEqual(
      "qwen3-coder:30b",
      route["supervisorModel"]!.GetValue<string>()
    );
    Assert.AreEqual("vulkan:all", route["workerGpuSelection"]!.GetValue<string>());
    Assert.IsFalse(route["gpuPlacementConflict"]!.GetValue<bool>());
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task VulkanMultiGpuWorkerAndPinnedSupervisorWarnsOnceAndSupportsCancelOrContinue()
  {
    var configured = _environment.BaselineSettings with
    {
      SupervisorModel = "gpt-oss:20b",
      DefaultGpu = "vulkan:all",
      ModelGpuAffinities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
      {
        ["gpt-oss:20b"] = "device:GPU-nvidia-4090-fixture"
      }
    };
    using var saved = await _environment.PutSettingsAsync(configured);
    Assert.AreEqual(
      HttpStatusCode.OK,
      saved.StatusCode,
      await saved.Content.ReadAsStringAsync()
    );

    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    await Page.GotoAsync("/");
    await Page.GetByRole(
      AriaRole.Button,
      new() { Name = "Execute", Exact = true }
    ).ClickAsync();
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator(
      "#send-strategy-menu [data-send-strategy=\"supervised\"]"
    ).ClickAsync();

    await StartMessageAsync("supervision first pass success");
    await Expect(Page.Locator("#app-modal")).ToBeVisibleAsync();
    await Expect(Page.Locator("#app-modal-title")).ToHaveTextAsync(
      "Potential GPU placement conflict"
    );
    await Expect(Page.Locator("#app-modal-message")).ToContainTextAsync(
      "multiple GPUs through Vulkan"
    );
    await Page.Locator("#app-modal-cancel").ClickAsync();
    await Expect(Page.Locator("#send-button-label")).ToHaveTextAsync(
      "Send",
      new() { Timeout = 20_000 }
    );
    Assert.HasCount(
      0,
      _environment.FakeOllama.Requests.Where(request => request.Stream)
    );

    await StartMessageAsync("supervision first pass success");
    await Expect(Page.Locator("#app-modal")).ToBeVisibleAsync();
    await Page.Locator("#app-modal-confirm").ClickAsync();
    var assistant = Page.Locator(".message.assistant").Last;
    await Expect(assistant.Locator(".activity")).ToHaveAttributeAsync(
      "data-terminal",
      "true",
      new() { Timeout = 60_000 }
    );
    await Expect(assistant.Locator(
      "[data-event-type=\"supervision.gpu-placement-warning\"]"
    )).ToHaveCountAsync(1);
    Assert.IsTrue(_environment.FakeOllama.Requests.Any(request =>
      request.Stream
      && request.Model == "gpt-oss:20b"
      && request.MainGpu == 0
    ));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ReadOnlySupervisorRolesIgnoreWorkerMutationCompletionGate()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync(
      "supervision role aware completion fallback"
    );

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    using var response = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    var supervisorGates = events.Where(item =>
      item["role"]?.GetValue<string>() == "supervisor"
      && item["type"]!.GetValue<string>() == "completion-gate-evaluated"
    ).ToArray();
    Assert.IsGreaterThanOrEqualTo(2, supervisorGates.Length);
    Assert.IsEmpty(supervisorGates.Where(item =>
      item["message"]!.GetValue<string>().Contains(
        "blocked-mutation-not-performed",
        StringComparison.Ordinal
      )
    ));
    foreach (var marker in new[]
    {
      "SUPERVISION_DECOMPOSE_V1",
      "SUPERVISION_VERIFY_V1",
      "SUPERVISION_COMPLETE_V1"
    })
    {
      Assert.IsTrue(_environment.FakeOllama.Requests.Any(request =>
        request.Messages.Any(message => message.Content.Contains(
          marker,
          StringComparison.Ordinal
        ))
      ), $"Expected role marker {marker}.");
    }
    var decompositionRequest = _environment.FakeOllama.Requests.Single(request =>
      request.Messages.Any(message => message.Content.Contains(
        "SUPERVISION_DECOMPOSE_V1",
        StringComparison.Ordinal
      ))
    );
    var decompositionPrompt = decompositionRequest.Messages.Single(message =>
      message.Content.Contains(
        "SUPERVISION_DECOMPOSE_V1",
        StringComparison.Ordinal
      )
    );
    StringAssert.Contains(
      decompositionPrompt.Content,
      "Never dispatch directory-only scaffolding"
    );
    StringAssert.Contains(
      decompositionPrompt.Content,
      "Empty evidencePaths and directory paths are not valid evidence"
    );
    StringAssert.Contains(
      decompositionPrompt.Content,
      "Leave enough of the bounded output budget to return one complete, concise JSON decision"
    );
    StringAssert.Contains(
      decompositionPrompt.Content,
      "A tool call is needed only when current workspace evidence must be inspected"
    );
    Assert.IsEmpty(events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.deterministic-completion"
    ));
    Assert.AreEqual("supervisor", (string?)run["runtime"]?["finalAnswerRole"]);
  }

  [TestMethod]
  [DataRow("required", "MUST:")]
  [DataRow("preference", "SHOULD:")]
  [DataRow("optional", "MAY:")]
  [DataRow("mixed", "MUST:")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task DecompositionPreservesRequirementModality(
    string modality,
    string expectedPrefix
  )
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync(
      $"supervision requirement modality {modality}"
    );

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    var criteria = run["runtime"]!["workItems"]![0]!["acceptanceCriteria"]!
      .AsArray()
      .Select(item => item!.GetValue<string>())
      .ToArray();
    Assert.IsTrue(criteria.Any(criterion =>
      criterion.StartsWith(expectedPrefix, StringComparison.Ordinal)
    ));
    if (modality == "mixed")
    {
      Assert.IsTrue(criteria.Any(value => value.StartsWith("SHOULD:", StringComparison.Ordinal)));
      Assert.IsTrue(criteria.Any(value => value.StartsWith("MAY:", StringComparison.Ordinal)));
    }
    using var response = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.HasCount(1, events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.work-accepted"
    ));
    Assert.IsEmpty(events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.work-rejected"
    ));
    if (modality == "mixed")
    {
      Assert.AreEqual(
        "hello world today",
        await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
      );
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RepeatedInvalidWorkerProposalReturnsTypedNoProgressThenRecoversDifferently()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync(
      "supervision deterministic planning repeat"
    );

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    Assert.AreEqual(
      2,
      run["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>()
    );
    Assert.AreEqual(
      1,
      run["runtime"]!["telemetry"]!["actualWorkspaceMutationCount"]!.GetValue<int>()
    );
    using var response = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.HasCount(1, events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.retry-started"
      && item["retryReason"]?.GetValue<string>() == "planning-no-progress"
    ));
    Assert.IsEmpty(events.Where(item =>
      item["type"]!.GetValue<string>() == "recovery.requested"
    ));
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
    );
  }

  [TestMethod]
  [DataRow("automatic")]
  [DataRow("continue")]
  [DataRow("stop")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SupervisedStaleReplaceRecoversWithConfirmedEdits(string choice)
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await Page.SelectComposerOptionAsync("#harness-selector", "native");
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator("#send-strategy-menu [data-send-strategy=supervised]").ClickAsync();
    var stream = Page.WaitForResponseAsync(response => response.Request.Method == "POST"
      && response.Url.EndsWith("/api/chat/stream", StringComparison.Ordinal));
    var objective = "stale replace supervised fixture";
    if (choice != "automatic") objective += " choose status";
    await StartMessageAsync(objective);
    var path = Path.Combine(_environment.WorkspaceDirectory, "hello.txt");

    if (choice != "automatic")
    {
      var panel = Page.Locator(".recovery-decision");
      await Expect(panel).ToContainTextAsync("Should the status be set to done now?", new() { Timeout = 25_000 });
      await Expect(Page.Locator("#messages").GetByText("Awaiting user", new() { Exact = true })).ToBeVisibleAsync();
      Assert.AreEqual("confirmed first edit; status=pending", await File.ReadAllTextAsync(path));
      await Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Continue with this approach" })).ToBeEnabledAsync();
      var decision = await Page.RunAndWaitForResponseAsync(() => panel.GetByRole(AriaRole.Button, new()
      {
        Name = choice == "stop" ? "Stop and keep changes" : "Continue with this approach"
      }).ClickAsync(), response => response.Request.Method == "POST" && response.Url.Contains("/api/recovery/", StringComparison.Ordinal));
      Assert.AreEqual(200, decision.Status, await decision.TextAsync());
    }

    var events = ParseSseEvents(await (await stream).TextAsync());
    var types = events.Select(item => (string?)item["type"]).ToArray();
    CollectionAssert.Contains(types, "action.semantic-repair-requested");
    CollectionAssert.Contains(types, choice == "automatic"
      ? "action.deterministic-repeat-suppressed" : "agent.coordination-path-change-required");
    CollectionAssert.Contains(types, "supervision.worker-recovery-started");
    var wait = events.SingleOrDefault(item => (string?)item["type"] == "action.recovery-decision-required");
    if (choice == "automatic")
      Assert.IsNull(wait, "A stale replace with a known recovery should not require user input.");
    else
      Assert.AreEqual("awaiting-user", (string?)wait?["supervisionProgress"]?["state"]);
    var advisorPrompt = _environment.FakeOllama.Requests.SelectMany(request => request.Messages)
      .First(message => message.Content.StartsWith("SUPERVISION_WORKER_RECOVERY_DECISION_V1", StringComparison.Ordinal)).Content;
    StringAssert.Contains(advisorPrompt, "The requested text was not found");
    StringAssert.Contains(advisorPrompt, "confirmed first edit; status=pending");

    if (choice == "stop")
    {
      CollectionAssert.Contains(types, "action.recovery-stopped");
      Assert.IsTrue(events.Any(item => (string?)item["supervisionProgress"]?["state"] == "partial"));
      Assert.AreEqual("confirmed first edit; status=pending", await File.ReadAllTextAsync(path));
      Assert.IsFalse(events.Any(item => (string?)item["type"] == "supervision.retry-started"));
    }
    else
    {
      Assert.AreEqual("confirmed first edit; status=done", await File.ReadAllTextAsync(path));
      Assert.IsTrue(events.Any(item => (string?)item["supervisionProgress"]?["state"] == "completed"));
      var retryPrompt = _environment.FakeOllama.Requests.SelectMany(request => request.Messages)
        .First(message => message.Content.StartsWith("SUPERVISION_CORRECTION_V1", StringComparison.Ordinal)).Content;
      StringAssert.Contains(retryPrompt, "Set status to done using the current file and preserve the first edit.");
      StringAssert.Contains(retryPrompt, "Verified effects: hello.txt");
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RepeatedNativeOutputLimitBlocksWithoutRepeatingWorkerAttempt()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync(
      "supervision always output limit"
    );

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("blocked", run["state"]!.GetValue<string>(), run.ToJsonString());
    Assert.AreEqual(
      "local-action-output-limit",
      run["waitCode"]!.GetValue<string>()
    );
    Assert.AreEqual(
      1,
      run["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>()
    );
    StringAssert.Contains(
      run["runtime"]!["lastFailure"]!.GetValue<string>(),
      "bounded Host correction budget"
    );
    Assert.HasCount(
      2,
      _environment.FakeOllama.Requests.Where(request =>
        request.Messages.Any(message => message.Content.Contains(
          "supervision always output limit",
          StringComparison.OrdinalIgnoreCase
        ))
        && request.AvailableTools.Contains("create_file", StringComparer.Ordinal)
      )
    );
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task AtomicDecompositionCoalescesRedundantVerifyAndReviewItems()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync("atomic redundant decomposition");

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    Assert.AreEqual(1, run["runtime"]!["totalItems"]!.GetValue<int>());
    Assert.AreEqual(1, run["runtime"]!["completedItems"]!.GetValue<int>());
    Assert.AreEqual(
      1,
      run["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>()
    );
    Assert.AreEqual(
      1,
      run["runtime"]!["telemetry"]!["actualWorkspaceMutationCount"]!.GetValue<int>()
    );
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task CorrectionChangesOnlyIncorrectContentAndPreservesCorrectEffect()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync("supervision incremental correction");

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    Assert.AreEqual(
      "keep this\nfixed",
      await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
    );
    Assert.AreEqual(
      2,
      run["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>()
    );
    Assert.AreEqual(
      2,
      run["runtime"]!["telemetry"]!["actualWorkspaceMutationCount"]!.GetValue<int>()
    );
    var committedTools = run["recovery"]!["actions"]!.AsArray()
      .Where(action => action!["phase"]!.GetValue<string>() == "committed")
      .Select(action => action!["tool"]!.GetValue<string>())
      .ToArray();
    CollectionAssert.Contains(committedTools, "create_file");
    CollectionAssert.Contains(committedTools, "replace_text");
    CollectionAssert.DoesNotContain(committedTools, "write_file");
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task SupervisedExecuteRejectsCorrectsVerifiesAndCompletesOnce()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var client = new HttpClient
    {
      BaseAddress = _environment.BaseUri,
      Timeout = TimeSpan.FromSeconds(45)
    };
    using var prepareResponse = await client.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "create file hello.txt with exact text hello world today",
        model = "qwen3-coder:30b",
        harness = "native",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    using var startResponse = await client.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();

    JsonObject run;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(40);
    do
    {
      await Task.Delay(100);
      run = await GetRunAsync(runId);
      if (run["terminal"]!.GetValue<bool>())
      {
        break;
      }
    } while (DateTimeOffset.UtcNow < deadline);

    Assert.IsTrue(
      run["terminal"]!.GetValue<bool>(),
      $"Last run view: {run}{Environment.NewLine}API output: {_environment.ApiOutput}"
    );
    using var eventResponse = await client.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(
      await eventResponse.Content.ReadAsStringAsync()
    );

    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.work-rejected"),
      string.Join(
        Environment.NewLine,
        events.Select(item => $"{item["type"]}: {item["message"]}")
      )
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.work-accepted")
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.completed")
    );
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "hello.txt")
      )
    );

    var correction = _environment.FakeOllama.Requests.SelectMany(request => request.Messages)
      .First(message => message.Content.Contains("SUPERVISION_CORRECTION_V1", StringComparison.Ordinal)).Content;
    StringAssert.Contains(correction, "Example expected line: hello world today.");
    StringAssert.Contains(correction, "Verify by reading the resulting line.");
    StringAssert.Contains(correction, "Current Host evidence revision 1, relevant paths: hello.txt.");

    var supervisorRequests = _environment.FakeOllama.Requests.Where(
      request => request.Messages.Any(message =>
        message.Content.Contains("SUPERVISION_", StringComparison.Ordinal)
        && !message.Content.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal)
        && !message.Content.Contains("SUPERVISION_CORRECTION_V1", StringComparison.Ordinal)
      )
    ).ToArray();
    Assert.HasCount(3, supervisorRequests);
    foreach (var supervisorRequest in supervisorRequests)
    {
      Assert.DoesNotContain("create_file", supervisorRequest.AvailableTools);
      Assert.DoesNotContain("write_file", supervisorRequest.AvailableTools);
      Assert.DoesNotContain("apply_patch", supervisorRequest.AvailableTools);
      Assert.DoesNotContain("run_process", supervisorRequest.AvailableTools);
    }

    Assert.AreEqual("completed", run["state"]!.GetValue<string>());
    Assert.AreEqual(1, run["runtime"]!["completedItems"]!.GetValue<int>());
    Assert.AreEqual(1, run["runtime"]!["totalItems"]!.GetValue<int>());
    Assert.AreEqual(2, run["runtime"]!["contexts"]!.AsArray().Count);
    Assert.AreEqual(
      2,
      run["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SupervisionDirectiveExecuteStreamsOnlyAcceptedTerminalAnswer()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var client = new HttpClient
    {
      BaseAddress = _environment.BaseUri,
      Timeout = TimeSpan.FromSeconds(45)
    };
    using var response = await client.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "/supervisor create file hello.txt with exact text hello world today",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "native",
        approvalPolicy = "auto",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(
      await response.Content.ReadAsStringAsync()
    );

    Assert.HasCount(
      0,
      events.Where(item => item["type"]!.GetValue<string>() == "error")
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.work-rejected")
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.work-accepted")
    );
    var deltas = events.Where(
      item => item["type"]!.GetValue<string>() == "response.delta"
    ).ToArray();
    Assert.HasCount(1, deltas);
    Assert.AreEqual(
      "Completed and verified from current Host evidence: create file hello.txt with content hello world today.",
      deltas[0]["delta"]!.GetValue<string>()
    );
    Assert.HasCount(
      1,
      events.Where(item =>
        item["type"]!.GetValue<string>() == "supervision.deterministic-completion"
      )
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "response.completed")
    );
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "hello.txt")
      )
    );
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task BrowserReloadReattachesDurableSupervisionAndPersistsCompletion()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    _ = await EnableHistoryAsync();
    await Page.GotoAsync("/");
    await Page.GetByRole(
      AriaRole.Button,
      new() { Name = "Execute", Exact = true }
    ).ClickAsync();
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await StartMessageAsync("/supervisor supervision restart boundary");

    JsonObject? activeRun = null;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    do
    {
      using var response = await _environment.HttpClient.GetAsync(
        "api/supervision/runs"
      );
      response.EnsureSuccessStatusCode();
      var runs = JsonNode.Parse(
        await response.Content.ReadAsStringAsync()
      )!["runs"]!.AsArray();
      activeRun = runs.Select(item => item!.AsObject()).FirstOrDefault(run =>
        run["objective"]!.GetValue<string>() == "supervision restart boundary"
        && run["phase"]!.GetValue<string>() == "verifying"
      );
      if (activeRun is not null)
      {
        break;
      }
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.IsNotNull(activeRun);
    var runId = activeRun["runId"]!.GetValue<string>();
    var conversationSessionId = activeRun["conversationSessionId"]!.GetValue<string>();
    var revisionBeforeReload = activeRun["revision"]!.GetValue<long>();
    var workerStarted = Page.Locator(".supervision-update[data-supervision-event='supervision.worker-started'] time").First;
    await Expect(workerStarted).ToBeVisibleAsync();
    var workerStartedAt = await workerStarted.GetAttributeAsync("datetime");
    await Expect(Page.Locator(".execution-plan-title").Last).ToHaveTextAsync("Work queue");

    await Page.ReloadAsync();
    var afterReload = await GetRunAsync(runId);
    Assert.AreNotEqual("cancelled", afterReload["state"]!.GetValue<string>());
    Assert.IsGreaterThanOrEqualTo(
      revisionBeforeReload,
      afterReload["revision"]!.GetValue<long>()
    );

    var sessionButton = Page.Locator(
      $".session-entry[data-session-id=\"{conversationSessionId}\"] .session-entry-content"
    );
    await Expect(sessionButton).ToBeVisibleAsync(new() { Timeout = 10_000 });
    await sessionButton.ClickAsync();
    await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync(
      "Completed and verified from current Host evidence",
      new() { Timeout = 40_000 }
    );

    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>());
    var inferenceBySession = completed["runtime"]!["inferenceMetricsBySession"]!.AsObject();
    Assert.IsGreaterThanOrEqualTo(3, inferenceBySession.Count,
      "Decomposition, worker and verification inference must all contribute.");
    var roleBySession = completed["runtime"]!["inferenceRoleBySession"]!.AsObject();
    CollectionAssert.AreEquivalent(inferenceBySession.Select(item => item.Key).ToArray(),
      roleBySession.Select(item => item.Key).ToArray());
    var footer = Page.Locator(".execution-session-footer").Last;
    await Expect(footer.Locator("[data-metric-role]")).ToHaveCountAsync(2);
    foreach (var role in new[] { "supervisor", "worker" })
    {
      var sessionsForRole = inferenceBySession.Where(item => (string?)roleBySession[item.Key] == role).ToArray();
      Assert.IsNotEmpty(sessionsForRole);
      var outputTokens = sessionsForRole.Sum(item => item.Value!["outputTokens"]!.GetValue<long>());
      var generationMilliseconds = sessionsForRole.Sum(item => item.Value!["generationMilliseconds"]!.GetValue<double>());
      var expectedThroughput = (outputTokens * 1000d / generationMilliseconds)
        .ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
      var roleMetrics = footer.Locator($"[data-metric-role={role}]");
      await Expect(roleMetrics.Locator("[data-metric=tokens] strong")).ToHaveTextAsync(
        outputTokens.ToString("N0", System.Globalization.CultureInfo.InvariantCulture));
      await Expect(roleMetrics.Locator("[data-metric=throughput] strong")).ToContainTextAsync(expectedThroughput);
    }
    await Expect(footer.Locator("[data-metric=tokens]")).ToHaveCountAsync(2);
    await Expect(Page.Locator(".assistant-response-author").Last).ToHaveTextAsync("Host");
    using var sessionsResponse = await _environment.HttpClient.GetAsync("api/sessions");
    sessionsResponse.EnsureSuccessStatusCode();
    var sessions = JsonNode.Parse(
      await sessionsResponse.Content.ReadAsStringAsync()
    )!["recent"]!.AsArray();
    var persisted = sessions.Select(item => item!.AsObject()).Single(session =>
      session["id"]!.GetValue<string>() == conversationSessionId
    );
    Assert.IsFalse(persisted["interrupted"]!.GetValue<bool>());
    await Expect(Page.Locator("#cancel-request")).ToBeHiddenAsync();
    await Expect(Page.Locator("#send-button-label")).ToHaveTextAsync("Send");

    var newConversationResponse = Page.WaitForResponseAsync(response =>
      response.Url.EndsWith("/api/sessions/new", StringComparison.Ordinal)
      && response.Request.Method == "POST"
    );
    await Page.Locator("#new-conversation").ClickAsync();
    await newConversationResponse;
    await Expect(Page.Locator("#new-conversation")).ToBeEnabledAsync();
    var completedOpenResponse = Page.WaitForResponseAsync(response =>
      response.Url.EndsWith(
        $"/api/sessions/{conversationSessionId}/open",
        StringComparison.Ordinal
      ) && response.Request.Method == "POST"
    );
    await Page.Locator(
      $".session-entry[data-session-id=\"{conversationSessionId}\"] .session-entry-content"
    ).ClickAsync();
    await completedOpenResponse;
    await Expect(Page.Locator("#new-conversation")).ToBeEnabledAsync();
    await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync(
      "Completed and verified from current Host evidence"
    );
    await Expect(Page.Locator("#conversation-persistence")).ToContainTextAsync("Saved locally");
    await Expect(Page.Locator("#supervision-recovery")).ToBeHiddenAsync();
    await Expect(Page.Locator(".assistant-reasoning[data-author-role=supervisor] > summary").First)
      .ToHaveAttributeAsync("aria-label", "Supervisor reasoning");
    await Expect(Page.Locator(".assistant-reasoning[data-author-role=worker] > summary").First)
      .ToHaveAttributeAsync("aria-label", "Worker reasoning");
    await Expect(Page.Locator(".supervision-update[data-supervision-event='supervision.worker-started'] time").First)
      .ToHaveAttributeAsync("datetime", workerStartedAt!);
    await Expect(Page.Locator(".assistant-response-author").Last).ToHaveTextAsync("Host");
    await Expect(Page.Locator(".execution-session-footer").Last.Locator("[data-metric-role]")).ToHaveCountAsync(2);
    using var completedRunsResponse = await _environment.HttpClient.GetAsync(
      "api/supervision/runs"
    );
    completedRunsResponse.EnsureSuccessStatusCode();
    var completedRuns = JsonNode.Parse(
      await completedRunsResponse.Content.ReadAsStringAsync()
    )!["runs"]!.AsArray().Select(item => item!.AsObject()).Where(run =>
      run["conversationSessionId"]!.GetValue<string>() == conversationSessionId
    ).ToArray();
    Assert.HasCount(1, completedRuns);
    Assert.AreEqual(runId, completedRuns[0]["runId"]!.GetValue<string>());
    Assert.AreEqual("completed", completedRuns[0]["state"]!.GetValue<string>());
    Assert.IsTrue(completedRuns[0]["terminal"]!.GetValue<bool>());
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task BrowserReattachesDurableSupervisionAfterHostRestart()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    _ = await EnableHistoryAsync();
    await Page.GotoAsync("/");
    await Page.GetByRole(AriaRole.Button, new() { Name = "Execute", Exact = true })
      .ClickAsync();
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await StartMessageAsync("/supervisor supervision restart boundary");

    JsonObject? active = null;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    do
    {
      var runs = await _environment.HttpClient.GetFromJsonAsync<JsonObject>(
        "api/supervision/runs"
      );
      active = runs?["runs"]?.AsArray().Select(item => item!.AsObject())
        .FirstOrDefault(run => run["objective"]?.GetValue<string>()
          == "supervision restart boundary"
          && run["phase"]?.GetValue<string>() == "verifying");
      if (active is not null) break;
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.IsNotNull(active);
    var runId = active["runId"]!.GetValue<string>();

    await _environment.RestartApplicationAsync();
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(40));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>());
    await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync(
      "Completed and verified from current Host evidence",
      new() { Timeout = 40_000 }
    );
    await Expect(Page.Locator("#server-connection-status")).ToBeHiddenAsync();
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task BrowserReloadPreservesPendingApprovalAuthorityForActiveSupervision()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    _ = await EnableHistoryAsync();
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("ask");
    await Page.Locator("#message-input").FillAsync(
      "/supervisor supervision restart boundary"
    );
    await Page.Locator("#send-button").ClickAsync();
    await Page.Locator("#snapshot-git-dialog").GetByRole(AriaRole.Button,
      new() { Name = "Continue without file rollback", Exact = true }).ClickAsync();
    await Expect(
      Page.Locator("[data-event-type=\"action.awaiting-approval\"]")
    ).ToBeVisibleAsync(new() { Timeout = 30_000 });

    using var runsResponse = await _environment.HttpClient.GetAsync(
      "api/supervision/runs"
    );
    runsResponse.EnsureSuccessStatusCode();
    var run = JsonNode.Parse(
      await runsResponse.Content.ReadAsStringAsync()
    )!["runs"]!.AsArray().Select(item => item!.AsObject()).Single(item =>
      item["objective"]!.GetValue<string>() == "supervision restart boundary"
      && item["state"]!.GetValue<string>() == "running"
    );
    var conversationSessionId = run["conversationSessionId"]!.GetValue<string>();
    var browserSessionId = await Page.EvaluateAsync<string>(
      "sessionStorage.getItem('agentic-router.browser-session-id')"
    );
    Assert.IsFalse(string.IsNullOrWhiteSpace(browserSessionId));

    await Page.ReloadAsync();
    Assert.AreEqual(
      browserSessionId,
      await Page.EvaluateAsync<string>(
        "sessionStorage.getItem('agentic-router.browser-session-id')"
      )
    );
    var sessionButton = Page.Locator(
      $".session-entry[data-session-id=\"{conversationSessionId}\"] .session-entry-content"
    );
    await Expect(sessionButton).ToBeVisibleAsync(new() { Timeout = 10_000 });
    await sessionButton.ClickAsync();

    var approval = Page.Locator(
      "[data-event-type=\"action.awaiting-approval\"]"
    ).Last;
    var reject = approval.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Reject",
        Exact = true
      }
    );
    await Expect(reject).ToBeEnabledAsync(new() { Timeout = 10_000 });
    var decisionResponseTask = Page.WaitForResponseAsync(response =>
      response.Url.Contains("/api/actions/", StringComparison.Ordinal)
      && response.Url.EndsWith("/decision", StringComparison.Ordinal)
      && response.Request.Method == "POST"
    );
    await reject.ClickAsync();
    var decisionResponse = await decisionResponseTask;
    Assert.AreEqual(
      HttpStatusCode.OK,
      (HttpStatusCode)decisionResponse.Status,
      await decisionResponse.TextAsync()
    );
    await Expect(Page.Locator(".app-toast[data-tone=\"error\"]"))
      .ToHaveCountAsync(0);
  }

  [TestMethod]
  [DataRow("autonomous")]
  [DataRow("supervised")]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task ExplicitCancelAllowsRollbackAndResendInBothSupervisedStrategies(string strategy)
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var workspaceId = await EnableHistoryAsync();
    await Page.GotoAsync("/");
    const string retainedPrompt = "Keep this earlier chat turn visible";
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SendMessageAsync(retainedPrompt);
    await Page.GetByRole(
      AriaRole.Button,
      new() { Name = "Execute", Exact = true }
    ).ClickAsync();
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await Page.SelectComposerOptionAsync("#harness-selector", "native");
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator($"#send-strategy-menu [data-send-strategy='{strategy}']").ClickAsync();
    const string prompt = "supervision restart boundary";
    await StartMessageAsync(prompt);

    JsonObject? firstRun = null;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    do
    {
      using var response = await _environment.HttpClient.GetAsync(
        "api/supervision/runs"
      );
      response.EnsureSuccessStatusCode();
      firstRun = JsonNode.Parse(
        await response.Content.ReadAsStringAsync()
      )!["runs"]!.AsArray().Select(item => item!.AsObject()).Where(run =>
        run["objective"]!.GetValue<string>() == prompt
        && run["executionStrategy"]!.GetValue<string>() == strategy
        && !run["terminal"]!.GetValue<bool>()
      ).OrderByDescending(run => run["createdAt"]!.GetValue<DateTimeOffset>())
        .FirstOrDefault();
      if (firstRun?["phase"]!.GetValue<string>() == "verifying")
      {
        break;
      }
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.IsNotNull(firstRun);
    Assert.AreEqual("verifying", firstRun["phase"]!.GetValue<string>());
    var firstRunId = firstRun["runId"]!.GetValue<string>();
    var conversationSessionId = firstRun["conversationSessionId"]!.GetValue<string>();

    await Page.Locator("#cancel-request").ClickAsync();
    var cancelled = await WaitForStateAsync(
      firstRunId,
      "cancelled",
      TimeSpan.FromSeconds(10)
    );
    Assert.IsTrue(cancelled["terminal"]!.GetValue<bool>());
    await Expect(Page.Locator("#cancel-request")).ToBeHiddenAsync();
    using (var sessionResponse = await _environment.HttpClient.GetAsync(
      $"api/sessions/{conversationSessionId}?workspaceId={workspaceId}"
    ))
    {
      sessionResponse.EnsureSuccessStatusCode();
      var persisted = JsonNode.Parse(
        await sessionResponse.Content.ReadAsStringAsync()
      )!.AsObject();
      Assert.AreEqual("cancelled", persisted["state"]!.GetValue<string>());
      Assert.IsFalse(persisted["interrupted"]!.GetValue<bool>());
    }

    var rewindResponse = Page.WaitForResponseAsync(response => response.Request.Method == "POST"
      && response.Url.Contains("/api/history-files/rewind/", StringComparison.Ordinal));
    await Page.Locator(".message.user").Last.GetByRole(
      AriaRole.Button,
      new() { Name = "Rollback", Exact = true }
    ).ClickAsync();
    var rewind = await rewindResponse;
    Assert.AreEqual(200, rewind.Status);
    var rewindResult = JsonNode.Parse(await rewind.TextAsync())!;
    Assert.AreEqual("completed", (string?)rewindResult["progress"]?["state"]);
    Assert.IsNull(rewindResult["session"]);
    Assert.AreEqual(2, (int?)rewindResult["persistedMessageCount"]);
    await Expect(Page.Locator(".host-file-operation")).ToContainTextAsync("Rollback complete");
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(1);
    await Expect(Page.Locator(".message.user")).ToContainTextAsync(retainedPrompt);
    await Expect(Page.Locator("#message-input")).ToHaveJSPropertyAsync("value", prompt);
    await Expect(Page.Locator("#message-input")).ToBeEnabledAsync();
    await StartMessageAsync(prompt);

    JsonObject? replacement = null;
    deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    do
    {
      using var response = await _environment.HttpClient.GetAsync(
        "api/supervision/runs"
      );
      response.EnsureSuccessStatusCode();
      replacement = JsonNode.Parse(
        await response.Content.ReadAsStringAsync()
      )!["runs"]!.AsArray().Select(item => item!.AsObject()).FirstOrDefault(run =>
        run["conversationSessionId"]!.GetValue<string>() == conversationSessionId
        && run["objective"]!.GetValue<string>() == prompt
        && run["runId"]!.GetValue<string>() != firstRunId
      );
      if (replacement is not null)
      {
        break;
      }
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.IsNotNull(replacement);
    var replacementRunId = replacement["runId"]!.GetValue<string>();
    var completed = await WaitForTerminalAsync(
      replacementRunId,
      TimeSpan.FromSeconds(30)
    );
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>());
    Assert.AreNotEqual(
      "supervision-recovery-workspace-busy",
      completed["waitCode"]?.GetValue<string>()
    );
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ChangedEvidenceThatIsNowCorrectIsReverifiedWithoutWorkerRetry()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync("supervision stale becomes correct");

    JsonObject verifying;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    do
    {
      verifying = await GetRunAsync(runId);
      if (
        verifying["phase"]!.GetValue<string>() == "verifying"
        && verifying["runtime"]!["activeRole"]!.GetValue<string>() == "supervisor"
        && verifying["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>() == 1
      )
      {
        break;
      }
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.AreEqual(
      1,
      verifying["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>(),
      verifying.ToJsonString()
    );
    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "hello.txt"),
      "hello world today"
    );

    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(40));
    Assert.AreEqual(
      "completed",
      completed["state"]!.GetValue<string>(),
      completed.ToJsonString()
    );
    Assert.AreEqual(
      1,
      completed["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>()
    );
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
    );
    using var eventsResponse = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventsResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await eventsResponse.Content.ReadAsStringAsync());
    Assert.HasCount(
      0,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.work-rejected")
    );
    Assert.HasCount(
      1,
      events.Where(item =>
        item["retryReason"]?.GetValue<string>() == "stale-evidence-reverification"
      )
    );
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ChangedEvidenceThatIsWrongReceivesOneBoundedCorrection()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync("supervision stale latest wrong");

    JsonObject verifying;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    do
    {
      verifying = await GetRunAsync(runId);
      if (
        verifying["phase"]!.GetValue<string>() == "verifying"
        && verifying["runtime"]!["activeRole"]!.GetValue<string>() == "supervisor"
        && verifying["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>() == 1
      )
      {
        break;
      }
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.AreEqual(
      1,
      verifying["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>(),
      verifying.ToJsonString()
    );
    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "hello.txt"),
      "externally changed and wrong"
    );

    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(40));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>(), completed.ToJsonString());
    Assert.AreEqual(
      2,
      completed["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>()
    );
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
    );
    using var eventsResponse = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventsResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await eventsResponse.Content.ReadAsStringAsync());
    Assert.HasCount(1, events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.work-rejected"
    ));
    Assert.HasCount(1, events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.retry-started"
      && item["retryReason"]?.GetValue<string>() == "acceptance-mismatch"
    ));
    Assert.AreEqual(
      2,
      completed["runtime"]!["telemetry"]!["actualWorkspaceMutationCount"]!.GetValue<int>()
    );
  }

  [TestMethod]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task MalformedSupervisorDecisionUsesOneDifferentRecoveryThenBlocks()
  {
    _environment.FakeOllama.Reset();
    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "malformed supervision decision",
        model = "qwen3-coder:30b",
        harness = "native",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();

    JsonObject run;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
    do
    {
      await Task.Delay(100);
      run = await GetRunAsync(runId);
      if (run["terminal"]!.GetValue<bool>())
      {
        break;
      }
    } while (DateTimeOffset.UtcNow < deadline);

    Assert.IsTrue(run["terminal"]!.GetValue<bool>(), run.ToJsonString());
    Assert.AreEqual("blocked", run["state"]!.GetValue<string>());
    StringAssert.Contains(
      run["runtime"]!["lastFailure"]!.GetValue<string>(),
      "malformed canonical JSON"
    );
    var decompositionRequests = _environment.FakeOllama.Requests.Where(
      request => request.Messages.Any(message => message.Content.Contains(
        "SUPERVISION_DECOMPOSE_V1",
        StringComparison.Ordinal
      ))
    ).ToArray();
    Assert.HasCount(2, decompositionRequests);
    Assert.IsTrue(
      decompositionRequests.Any(request => request.Messages.Any(message =>
        message.Content.Contains(
          "SUPERVISION_CANONICAL_RECOVERY_V1",
          StringComparison.Ordinal
        )
      ))
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Messages.Any(message => message.Content.Contains(
          "SUPERVISION_WORKER_V1",
          StringComparison.Ordinal
        ))
      )
    );
    using var eventResponse = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await eventResponse.Content.ReadAsStringAsync());
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.blocked")
    );
    Assert.HasCount(
      1,
      events.Where(item => item["terminal"]!.GetValue<bool>())
    );
  }

  [TestMethod]
  [Timeout(40_000, CooperativeCancellation = true)]
  public async Task BriefPreambleBeforeOneCanonicalDecisionIsAccepted()
  {
    _environment.FakeOllama.Reset();
    var runId = await StartNativeSupervisionAsync("prefixed supervision decision");
    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));

    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    using var eventResponse = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await eventResponse.Content.ReadAsStringAsync());
    Assert.IsFalse(events.Any(item => item["type"]!.GetValue<string>()
      == "supervision.turn-canonical-recovery"));
  }

  [TestMethod]
  [Timeout(40_000, CooperativeCancellation = true)]
  public async Task MultipleObjectsAfterPreambleRemainMalformed()
  {
    _environment.FakeOllama.Reset();
    var runId = await StartNativeSupervisionAsync("ambiguous prefixed supervision decision");
    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));

    Assert.AreEqual("blocked", run["state"]!.GetValue<string>());
    Assert.AreEqual("supervision-decision-malformed", run["waitCode"]!.GetValue<string>());
    var decompositionRequests = _environment.FakeOllama.Requests.Count(request =>
      request.Messages.Any(message => message.Content.Contains(
        "SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)));
    Assert.AreEqual(2, decompositionRequests);
  }

  [TestMethod]
  [Timeout(40_000, CooperativeCancellation = true)]
  public async Task InvalidVerificationDecisionUsesOneCanonicalCorrection()
  {
    _environment.FakeOllama.Reset();
    var runId = await StartNativeSupervisionAsync(
      "supervision first pass success with verification decision repair"
    );

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    Assert.AreEqual(
      1,
      run["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>()
    );
    using var response = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.IsFalse(events.Any(item =>
      item["type"]!.GetValue<string>() == "supervision.blocked"
    ));
    Assert.IsTrue(_environment.FakeOllama.Requests.Any(request =>
      request.Messages.Any(message => message.Content.Contains(
        "SUPERVISION_VERIFICATION_DECISION_RECOVERY_V1",
        StringComparison.Ordinal
      ))
    ));
  }

  [TestMethod]
  [Timeout(40_000, CooperativeCancellation = true)]
  public async Task InvalidDecompositionQueueUsesOneBoundedSemanticCorrection()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var runId = await StartNativeSupervisionAsync(
      "invalid decomposition queue recovery"
    );

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    Assert.AreEqual(1, run["runtime"]!["totalItems"]!.GetValue<int>());
    Assert.AreEqual(4, run["runtime"]!["supervisorTransitionCount"]!.GetValue<int>());
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
    );

    using var response = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.HasCount(1, events.Where(item =>
      item["type"]!.GetValue<string>()
        == "supervision.turn-decomposition-decision-recovery"
      && item["retryReason"]!.GetValue<string>()
        == "decomposition-decision-recovery"
    ));
    Assert.IsFalse(events.Any(item =>
      item["type"]!.GetValue<string>() == "supervision.blocked"
    ));
    var recoveryRequests = _environment.FakeOllama.Requests.Where(request =>
      request.Messages.Any(message => message.Content.Contains(
        "SUPERVISION_DECOMPOSITION_DECISION_RECOVERY_V1",
        StringComparison.Ordinal
      ))
    ).ToArray();
    Assert.HasCount(1, recoveryRequests);
  }

  [TestMethod]
  [DataRow(true)]
  [DataRow(false)]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task QwenSupervisorRecoveryKeepsCompactedContinuityWithoutDuplicatingNativeHistory(bool toolLoop)
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var targetPath = Path.Combine(_environment.WorkspaceDirectory, "qwen-supervised.txt");
    if (File.Exists(targetPath))
    {
      File.Delete(targetPath);
    }
    var markerPath = Path.Combine(
      _environment.DataDirectory,
      "qwen-code-runtime",
      "fake-qwen-supervision-tool-loop-recovery.json"
    );
    if (File.Exists(markerPath))
    {
      File.Delete(markerPath);
    }

    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = toolLoop ? "qwen supervision tool loop recovery" : "qwen supervision empty response recovery",
        model = "qwen3.8:27b-gpu0",
        harness = "qwen-code",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        browserSessionId = Guid.NewGuid().ToString("N"),
        history = new object[]
        {
          new
          {
            role = "assistant",
            content = "AGENTIC_ROUTER_PERSISTED_HISTORY_COMPACTION_V1\nRequirements and constraints:\n- Preserve the prior implementation objective."
          },
          new { role = "user", content = "try again" },
          new { role = "assistant", content = "The previous supervised attempt failed." }
        }
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var runId = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!["runId"]!.GetValue<string>();
    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(45));
    Assert.AreEqual("completed", run["state"]!.GetValue<string>(), run.ToJsonString());
    Assert.AreEqual("visible Qwen activity", await File.ReadAllTextAsync(targetPath));
    using var eventsResponse = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventsResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await eventsResponse.Content.ReadAsStringAsync());
    Assert.HasCount(1, events.Where(item =>
      item["type"]!.GetValue<string>() == "supervision.turn-harness-recovery"
      && item["retryReason"]!.GetValue<string>() == (toolLoop ? "tool-loop-recovery" : "harness-recovery")
    ));

    using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(markerPath));
    Assert.IsTrue(marker.RootElement.GetProperty("includesPersistedContinuity").GetBoolean());
    Assert.AreEqual(1, marker.RootElement.GetProperty("continuityHydrations").GetInt32());
    Assert.AreEqual(toolLoop, marker.RootElement.GetProperty("forbidsTools").GetBoolean());
    Assert.AreEqual(toolLoop, marker.RootElement.GetProperty("promptContainsPersistedContinuity").GetBoolean());
    Assert.AreEqual(toolLoop ? 1 : 2, marker.RootElement.GetProperty("promptNumber").GetInt32());
    Assert.IsFalse(events.Any(item => item["message"]?.GetValue<string>().Contains(
      "reset its native session", StringComparison.Ordinal
    ) == true));
  }

  [TestMethod]
  [Timeout(40_000, CooperativeCancellation = true)]
  public async Task FinalSupervisorStopBlockedDeliversAcceptedWorkAndPreservesItsTypedReason()
  {
    _environment.FakeOllama.Reset();
    var runId = await StartNativeSupervisionAsync(
      "supervision role aware completion fallback with supervision final blocked decision"
    );

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("partial", run["state"]!.GetValue<string>(), run.ToJsonString());
    StringAssert.Contains(run["runtime"]!["finalAnswer"]!.GetValue<string>(), "### Accepted");
    Assert.AreEqual(
      "supervision-completion-blocked",
      run["waitCode"]!.GetValue<string>()
    );
    Assert.AreEqual(
      "Required external validation is unavailable.",
      run["runtime"]!["lastFailure"]!.GetValue<string>()
    );
  }

  [TestMethod]
  [Timeout(45_000, CooperativeCancellation = true)]
  public async Task ClaudeCodeSupervisorParsesOnlyCanonicalTextAfterLastToolCall()
  {
    ResetSupervisionFixture();
    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "claude supervision canonical after tool preamble",
        model = "qwen3-coder:30b",
        harness = "claude-code",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    Assert.AreEqual(
      HttpStatusCode.Accepted,
      prepareResponse.StatusCode,
      await prepareResponse.Content.ReadAsStringAsync()
    );
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));

    Assert.AreEqual(
      "completed",
      run["state"]!.GetValue<string>(),
      run.ToJsonString()
    );
    Assert.IsNull(run["runtime"]!["lastFailure"]);
    Assert.AreEqual(
      "Completed and verified from current Host evidence: claude supervision canonical after tool preamble; create file hello.txt with content hello world today.",
      run["runtime"]!["finalAnswer"]!.GetValue<string>()
    );
    using var eventResponse = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(
      await eventResponse.Content.ReadAsStringAsync()
    );
    Assert.HasCount(
      1,
      events.Where(item =>
        item["type"]!.GetValue<string>() == "supervision.turn-canonical-recovery"
      )
    );
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "hello.txt")
      )
    );
  }

  [TestMethod]
  [Timeout(45_000, CooperativeCancellation = true)]
  public async Task ClaudeCodeAutonomousContextSnapshotsStaySilentAndRetainTerminalFit()
  {
    ResetSupervisionFixture();
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "claude supervision canonical after tool preamble",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "claude-code",
        approvalPolicy = "auto",
        executionStrategy = "autonomous",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    var contextEvents = events.Where(item =>
      item["type"]!.GetValue<string>() == "context.usage"
    ).ToArray();
    Assert.IsNotEmpty(contextEvents);
    Assert.IsTrue(contextEvents.All(item =>
      string.IsNullOrWhiteSpace(item["message"]?.GetValue<string>())
      && item["supervisionProgress"] is null
      && item["contextUsage"] is JsonObject
    ), string.Join(
      Environment.NewLine,
      contextEvents.Select(item =>
        $"message={item["message"]?.GetValue<string>() ?? "<null>"}; "
        + $"supervisionProgress={item["supervisionProgress"] is not null}; "
        + $"contextUsage={item["contextUsage"] is JsonObject}"
      )
    ));
    var terminal = events.Single(item =>
      item["type"]!.GetValue<string>() == "response.completed"
    );
    Assert.IsInstanceOfType<JsonObject>(terminal["contextUsage"]);
    var traceId = terminal["diagnostic"]!["traceId"]!.GetValue<string>();

    using var traceResponse = await _environment.HttpClient.GetAsync(
      $"api/diagnostics/traces/{Uri.EscapeDataString(traceId)}"
    );
    traceResponse.EnsureSuccessStatusCode();
    var report = JsonNode.Parse(
      await traceResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    Assert.IsInstanceOfType<JsonObject>(report["contextFit"]);
    Assert.IsFalse(report["events"]!.AsArray().Any(item =>
      item?["stage"]?.GetValue<string>() == "context.usage"
    ));
  }

  [TestMethod]
  [Timeout(45_000, CooperativeCancellation = true)]
  public async Task ClaudeCodeSupervisorRecoversOutputTokenLimitInTheSameNativeSession()
  {
    ResetSupervisionFixture();
    var promptLog = Path.Combine(_environment.DataDirectory, "claude-code-runtime", "fake-claude-supervisor-output.jsonl");
    if (File.Exists(promptLog)) File.Delete(promptLog);
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "claude supervision recovers output ceiling",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "claude-code",
        approvalPolicy = "auto",
        executionStrategy = "autonomous",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());

    Assert.HasCount(
      0,
      events.Where(item =>
        item["type"]!.GetValue<string>() == "supervision.turn-harness-recovery"
      )
    );
    Assert.HasCount(1, events.Where(item => item["type"]!.GetValue<string>() == "harness.output-limit-recovery-started"));
    Assert.HasCount(1, events.Where(item => item["type"]!.GetValue<string>() == "harness.output-limit-recovery-completed"));
    Assert.HasCount(0, events.Where(item => item["type"]!.GetValue<string>() == "error"));
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "response.completed")
    );
    Assert.AreEqual(
      "recovered",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "output-recovery.txt")
      )
    );
    using var recoveryMarker = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
      _environment.DataDirectory,
      "claude-code-runtime",
      "fake-claude-harness-recovery.json"
    )));
    Assert.IsTrue(recoveryMarker.RootElement.GetProperty("resumed").GetBoolean());
    Assert.IsTrue(
      recoveryMarker.RootElement.GetProperty("promptContainsRecoveryMarker").GetBoolean()
    );
    var prompts = (await File.ReadAllLinesAsync(promptLog)).Select(line => JsonNode.Parse(line)!).ToArray();
    Assert.HasCount(1, events.Where(item => item["type"]!.GetValue<string>() == "supervision.deterministic-completion"));
    Assert.HasCount(4, prompts, "One worker and three supervisor turns, including the bounded continuation. The Host verifies the final evidence.");
    Assert.HasCount(1, prompts.Where(prompt => prompt["worker"]!.GetValue<bool>()));
    Assert.HasCount(1, prompts.Where(prompt => prompt["outputRecovery"]!.GetValue<bool>()));
    var supervisors = prompts.Where(prompt => !prompt["worker"]!.GetValue<bool>()).ToArray();
    Assert.HasCount(1, supervisors.Select(prompt => prompt["nativeSessionId"]!.GetValue<string>()).Distinct());
    Assert.AreNotEqual(supervisors[0]["nativeSessionId"]!.GetValue<string>(),
      prompts.Single(prompt => prompt["worker"]!.GetValue<bool>())["nativeSessionId"]!.GetValue<string>());
  }

  [TestMethod]
  [Timeout(45_000, CooperativeCancellation = true)]
  public async Task RepeatedClaudeCodeOutputTokenLimitUsesGlobalRecoveryAndTypedTerminalCode()
  {
    ResetSupervisionFixture();
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "claude supervision repeats output ceiling",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "claude-code",
        approvalPolicy = "auto",
        executionStrategy = "autonomous",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());

    Assert.HasCount(
      0,
      events.Where(item =>
        item["type"]!.GetValue<string>() == "supervision.turn-harness-recovery"
      )
    );
    Assert.IsFalse(events.Any(item => (string?)item["type"] == "error"));
    var terminal = events.Single(item => (string?)item["type"] == "response.completed");
    Assert.AreEqual("partial", (string?)terminal["supervisionProgress"]?["state"]);
    StringAssert.Contains(
      events.Single(item => (string?)item["type"] == "response.delta")["delta"]!.GetValue<string>(),
      "recovery budget was consumed"
    );
    var runId = terminal["supervisionProgress"]!["runId"]!.GetValue<string>();
    var run = await GetRunAsync(runId);
    Assert.AreEqual(
      "harness-output-limit-exhausted",
      run["waitCode"]!.GetValue<string>()
    );
    using var traceResponse = await _environment.HttpClient.GetAsync(
      $"api/diagnostics/traces/{Uri.EscapeDataString(terminal["diagnostic"]!["traceId"]!.GetValue<string>())}"
    );
    traceResponse.EnsureSuccessStatusCode();
    var trace = JsonNode.Parse(await traceResponse.Content.ReadAsStringAsync())!.AsObject();
    Assert.AreEqual(
      "harness-output-limit-exhausted",
      trace["failureCode"]!.GetValue<string>()
    );
  }

  [TestMethod]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task ConfiguredEvidencePathLimitAllowsFourteenDeclaredPaths()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "supervision fourteen evidence paths",
        model = "qwen3-coder:30b",
        harness = "native",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();

    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(20));

    Assert.AreEqual(
      "completed",
      run["state"]!.GetValue<string>(),
      run.ToJsonString()
    );
    Assert.HasCount(
      14,
      run["runtime"]!["workItems"]![0]!["evidencePaths"]!.AsArray()
    );
    Assert.IsNull(run["runtime"]!["lastFailure"]);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task SupervisionTurnStatusDoesNotDependOnProviderFrames()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var originalResponse = await _environment.HttpClient.GetAsync("api/settings");
    originalResponse.EnsureSuccessStatusCode();
    var original = JsonNode.Parse(
      await originalResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var updated = original.DeepClone().AsObject();
    updated["runtime"]!["generationTimeoutSeconds"] = 6;
    using var updateResponse = await _environment.HttpClient.PutAsJsonAsync(
      "api/settings",
      updated
    );
    updateResponse.EnsureSuccessStatusCode();

    try
    {
      using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
        "api/supervision/runs/prepare",
        new
        {
          workspaceId = await ActiveWorkspaceIdAsync(),
          objective = "supervision independent periodic status create file hello.txt",
          model = "qwen3-coder:30b",
          harness = "native",
          approvalPolicy = "auto",
          resumePolicy = "manual",
          browserSessionId = Guid.NewGuid().ToString("N")
        }
      );
      prepareResponse.EnsureSuccessStatusCode();
      var prepared = JsonNode.Parse(
        await prepareResponse.Content.ReadAsStringAsync()
      )!.AsObject();
      var runId = prepared["runId"]!.GetValue<string>();
      using var startResponse = await _environment.HttpClient.PostAsync(
        $"api/supervision/runs/{runId}/start",
        null
      );
      startResponse.EnsureSuccessStatusCode();

      IReadOnlyList<JsonObject> events = [];
      var deadline = DateTimeOffset.UtcNow.AddSeconds(3.5);
      do
      {
        await Task.Delay(100);
        using var eventResponse = await _environment.HttpClient.GetAsync(
          $"api/supervision/runs/{runId}/events?follow=false"
        );
        eventResponse.EnsureSuccessStatusCode();
        events = ParseSseEvents(
          await eventResponse.Content.ReadAsStringAsync()
        );
        if (events.Any(item =>
          item["type"]!.GetValue<string>() == "supervision.turn-status"
        ))
        {
          break;
        }
      } while (DateTimeOffset.UtcNow < deadline);

      Assert.HasCount(
        1,
        events.Where(item =>
          item["type"]!.GetValue<string>() == "supervision.turn-status"
        )
      );
      Assert.HasCount(
        0,
        events.Where(item =>
          item["type"]!.GetValue<string>() is "supervision.turn-slow-warning"
            or "supervision.turn-slow-critical"
        )
      );
      var active = await GetRunAsync(runId);
      Assert.IsFalse(active["terminal"]!.GetValue<bool>());
      _ = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(15));
    }
    finally
    {
      using var restoreResponse = await _environment.HttpClient.PutAsJsonAsync(
        "api/settings",
        original
      );
      restoreResponse.EnsureSuccessStatusCode();
    }
  }

  [TestMethod]
  [DataRow("supervised")]
  [DataRow("autonomous")]
  [Timeout(45_000, CooperativeCancellation = true)]
  public async Task UserSteersTheActiveWorkerFromTheComposer(string strategy)
  {
    const string objective = "manual supervisor steering fixture create file hello.txt with exact text hello world today";
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await Page.SelectComposerOptionAsync("#harness-selector", "native");
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator($"#send-strategy-menu [data-send-strategy={strategy}]").ClickAsync();
    var stream = Page.WaitForResponseAsync(item => item.Request.Method == "POST"
      && item.Url.EndsWith("/api/chat/stream", StringComparison.Ordinal));
    await StartMessageAsync(objective);
    await WaitUntilAsync(() => _environment.FakeOllama.Requests.Any(request => request.Messages.Any(message =>
      message.Content.StartsWith("SUPERVISION_WORKER_V1", StringComparison.Ordinal)
      && message.Content.Contains("manual supervisor steering fixture", StringComparison.Ordinal))), TimeSpan.FromSeconds(15));

    await Page.Locator("#message-input").FillAsync("Create the artifact now. MANUAL_SUPERVISED_STEER");
    await Page.Locator("#send-button").ClickAsync();
    var receipt = await Page.RunAndWaitForResponseAsync(
      () => Page.Locator(".message-buffer-action[data-action=steer]").ClickAsync(),
      item => item.Url.EndsWith("/api/harnesses/active/steer", StringComparison.Ordinal));
    Assert.AreEqual(200, receipt.Status, await receipt.TextAsync());
    await Expect(Page.Locator("#messages")).ToContainTextAsync("Completed and verified from current Host evidence");
    Assert.AreEqual("hello world today", await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt")));

    var events = ParseSseEvents(await (await stream).TextAsync());
    var metrics = events.Last(item => item["supervisionProgress"]?["workerInferenceMetrics"] is not null)
      ["supervisionProgress"]!["workerInferenceMetrics"]!;
    Assert.IsNull(metrics["outputTokens"], "The cancelled inference did not report its final usage.");
    Assert.IsNull(metrics["tokensPerSecond"]);
    StringAssert.Contains(metrics["telemetryError"]!.GetValue<string>(), "cancelled before final usage");
    var partial = metrics["partial"]!;
    var output = partial["outputTokens"]!.GetValue<long>();
    Assert.IsTrue(output > 0 && output % 30 == 0, partial.ToJsonString());
    Assert.AreEqual(output, partial["timedOutputTokens"]!.GetValue<long>());
    Assert.AreEqual(50d, partial["tokensPerSecond"]!.GetValue<double>());
    var worker = Page.Locator(".execution-session-footer [data-metric-role=worker]").Last;
    await Expect(worker.Locator("[data-metric=tokens][data-metric-state=partial]")).ToContainTextAsync("tokens · partial");
    await Expect(worker.Locator("[data-metric=throughput][data-metric-state=partial]")).ToContainTextAsync("50.00tok/s · partial");
  }

  [TestMethod]
  [Timeout(45_000, CooperativeCancellation = true)]
  public async Task SupervisorReceivesCoverageForOverlappingReadsAndEmptySearches()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    await File.WriteAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "inspection-proof.txt"), "abcdefghijklmnopqrstuvwxyz");
    var runId = await StartNativeSupervisionAsync("Read inspection-proof.txt for the supervisor inspection coverage fixture.");
    var terminal = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(25));
    Assert.AreEqual("completed", terminal["state"]!.GetValue<string>(), terminal.ToJsonString());

    static bool IsInspection(RecordedMessage message) => message.Role == "tool" && message.ToolName is "read_file" or "search_text";
    var request = _environment.FakeOllama.Requests.Last(item => item.Messages.Count(IsInspection) == 6);
    var results = request.Messages.Where(IsInspection).Select(message =>
      JsonNode.Parse(JsonNode.Parse(message.Content)!["output"]!.GetValue<string>())!["facts"]!.AsArray()
        .ToDictionary(fact => (string)fact!["name"]!, fact => (string)fact!["value"]!)).ToArray();
    Assert.IsFalse(results[0].ContainsKey("readCoverage"));
    StringAssert.Contains(results[1]["readCoverage"], "2 of 8 returned bytes were already read");
    StringAssert.Contains(results[1]["readCoverage"], "offsetBytes 18");
    Assert.AreEqual("klmnopqr", (string?)JsonNode.Parse(results[1]["message"])!["content"]);
    StringAssert.Contains(results[2]["readCoverage"], "4 of 4 returned bytes were already read");
    StringAssert.Contains(results[2]["readCoverage"], "offsetBytes 18");
    Assert.IsFalse(results[3].ContainsKey("readCoverage"));
    Assert.AreEqual("stuvwxyz", (string?)JsonNode.Parse(results[3]["message"])!["content"]);
    Assert.IsFalse(results[4].ContainsKey("searchCoverage"));
    StringAssert.Contains(results[5]["searchCoverage"], "previous search in this scope also returned no matches");
    Assert.AreEqual(results[4]["message"], results[5]["message"]);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RepeatedSuccessfulSearchPromptsACheckInAndKeepsTheValidWorkerAttempt()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    await File.WriteAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "search-progress.txt"), "anchor alias equivalent");
    var runId = await StartNativeSupervisionAsync("repeated search progress fixture create hello.txt with exact text hello world today");
    var run = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(35));
    Assert.AreEqual("completed", (string?)run["state"], run.ToJsonString());
    Assert.AreEqual(1, run["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>());
    Assert.AreEqual("hello world today", await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt")));

    var comparison = _environment.FakeOllama.Requests.Select(request => request.Messages
      .Where(message => message.Role == "tool" && message.ToolName == "search_text").ToArray()).Last(results => results.Length == 4);
    var answers = comparison.Select(message => JsonNode.Parse(message.Content)!).ToArray();
    Assert.IsTrue(answers.All(answer => (string?)answer["status"] == "completed"));
    static string HostOutput(JsonNode response) => response["output"]!.GetValue<string>();
    Assert.DoesNotContain("searchCoverage", HostOutput(answers[0]));
    Assert.IsTrue(answers.Skip(1).All(answer => HostOutput(answer).Contains("no new matching locations or excerpts", StringComparison.Ordinal)));
    using var response = await _environment.HttpClient.GetAsync($"api/supervision/runs/{runId}/events?follow=false");
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.HasCount(4, events.Where(item => (string?)item["type"] == "tools.call-recorded"
      && (string?)item["message"] == "search_text: completed."));
    var actionCheckpoints = events.Where(item => ((string?)item["type"])?.StartsWith("supervision.action-", StringComparison.Ordinal) == true);
    Assert.IsFalse(actionCheckpoints.Select(item => (string?)item["message"] ?? string.Empty).Any(message =>
      message.Contains("(search_text)", StringComparison.Ordinal) || message.Contains("(read_file)", StringComparison.Ordinal)));
    Assert.IsTrue(events.Any(item => (string?)item["type"] == "supervision.action-committed"
      && ((string?)item["message"])?.Contains("(create_file)", StringComparison.Ordinal) == true));
    Assert.IsTrue(events.Any(item => (string?)item["type"] == "supervision.worker-check-in"
      && ((string?)item["message"])?.Contains("Several successful searches returned the same evidence", StringComparison.Ordinal) == true));
    Assert.IsTrue(events.Any(item => (string?)item["type"] == "supervision.worker-intervention"
      && ((string?)item["message"])?.Contains("leaving the current Worker attempt active", StringComparison.Ordinal) == true));
  }

  [TestMethod]
  [Timeout(45_000, CooperativeCancellation = true)]
  public async Task SupervisorSteersEquivalentReadsAndRestartsFromAStoredCheckpoint()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    await File.WriteAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "steering-proof.txt"), "Referenced by both read calls.");
    var supervisorPath = Path.Combine(_environment.WorkspaceDirectory, "supervisor-proof.txt");
    await File.WriteAllTextAsync(supervisorPath, "Supervisor-only evidence before the first Worker attempt.");
    _environment.FakeOllama.BeforeChatResponse = request => request.Messages.Any(message =>
      message.Content.StartsWith("SUPERVISION_WORKER_INTERVENTION_V1", StringComparison.Ordinal))
      ? File.WriteAllTextAsync(supervisorPath, "Supervisor source changed during recovery.") : Task.CompletedTask;
    using var originalResponse = await _environment.HttpClient.GetAsync("api/settings");
    var original = JsonNode.Parse(await originalResponse.Content.ReadAsStringAsync())!.AsObject();
    var changed = original.DeepClone().AsObject();
    changed["runtime"]!["generationTimeoutSeconds"] = 3;
    using var save = await _environment.HttpClient.PutAsJsonAsync("api/settings", changed);
    save.EnsureSuccessStatusCode();
    try
    {
      using var prepare = await _environment.HttpClient.PostAsJsonAsync("api/supervision/runs/prepare", new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "equivalent reads supervisor fixture create file hello.txt with exact text hello world today",
        model = "qwen3-coder:30b",
        harness = "native",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        executionStrategy = "supervised",
        browserSessionId = Guid.NewGuid().ToString("N")
      });
      prepare.EnsureSuccessStatusCode();
      var runId = JsonNode.Parse(await prepare.Content.ReadAsStringAsync())!["runId"]!.GetValue<string>();
      using var start = await _environment.HttpClient.PostAsync($"api/supervision/runs/{runId}/start", null);
      start.EnsureSuccessStatusCode();
      var terminal = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(25));
      Assert.AreEqual("completed", terminal["state"]!.GetValue<string>(), terminal.ToJsonString());
      Assert.AreEqual(2, terminal["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>());
      Assert.IsTrue(_environment.FakeOllama.Requests.Any(request => request.Messages.Any(message =>
          message.Content.StartsWith(AgenticRouter.Api.Execution.NativeSteeringTurn.MessagePrefix, StringComparison.Ordinal)
          && message.Content.Contains("unchanged revision", StringComparison.Ordinal))));
      Assert.IsTrue(_environment.FakeOllama.Requests.Any(request => request.Messages.Any(message =>
        message.Content.Contains("Resume from this checkpoint:", StringComparison.Ordinal)
        && message.Content.Contains("without repeating that inspection", StringComparison.Ordinal))));
      var first = _environment.FakeOllama.Requests.SelectMany(request => request.Messages)
        .First(message => message.Content.StartsWith("SUPERVISION_WORKER_V1", StringComparison.Ordinal)).Content;
      StringAssert.Contains(first, "Priority files and evidence paths: hello.txt, supervisor-proof.txt, steering-proof.txt");
      StringAssert.Contains(first, "Confirmed the data contract in supervisor-proof.txt.");
      StringAssert.Contains(first, "Supervisor-only evidence before the first Worker attempt.");
      StringAssert.Contains(first, "If the evidence supports a better approach, use it");
      var retry = _environment.FakeOllama.Requests.SelectMany(request => request.Messages)
        .First(message => message.Content.StartsWith("SUPERVISION_CORRECTION_V1", StringComparison.Ordinal)).Content;
      StringAssert.Contains(retry, "Referenced by both read calls.");
      StringAssert.Contains(retry, "The observed file revision changed or is unavailable.");
      Assert.DoesNotContain("Supervisor-only evidence before the first Worker attempt.", retry);
    }
    finally
    {
      _environment.FakeOllama.BeforeChatResponse = null;
      using var restore = await _environment.HttpClient.PutAsJsonAsync("api/settings", original);
      restore.EnsureSuccessStatusCode();
    }
  }

  [TestMethod]
  [Timeout(45_000, CooperativeCancellation = true)]
  public async Task RepeatedIdenticalCorrectionGetsOneCleanAttemptAndKeepsPartialWork()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "no progress supervision",
        model = "qwen3-coder:30b",
        harness = "native",
        approvalPolicy = "auto",
        resumePolicy = "manual",
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();

    JsonObject run;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(25);
    do
    {
      await Task.Delay(100);
      run = await GetRunAsync(runId);
      if (run["terminal"]!.GetValue<bool>())
      {
        break;
      }
    } while (DateTimeOffset.UtcNow < deadline);

    Assert.IsTrue(run["terminal"]!.GetValue<bool>(), run.ToJsonString());
    Assert.AreEqual("partial", run["state"]!.GetValue<string>(), run.ToJsonString());
    Assert.AreEqual(3, run["runtime"]!["workItems"]![0]!["attemptCount"]!.GetValue<int>());
    StringAssert.Contains(run["runtime"]!["finalAnswer"]!.GetValue<string>(), "### Remaining");
    Assert.IsGreaterThan(
      0,
      run["runtime"]!["noProgressCount"]!.GetValue<int>()
    );
    Assert.AreEqual(
      "hello world",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "hello.txt")
      )
    );
    using var eventResponse = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await eventResponse.Content.ReadAsStringAsync());
    Assert.IsGreaterThanOrEqualTo(
      1,
      events.Count(item => item["type"]!.GetValue<string>() == "supervision.no-progress")
    );
    Assert.HasCount(1, events.Where(item => (string?)item["type"] == "supervision.work-deferred"));
    Assert.HasCount(1, events.Where(item => (string?)item["type"] == "supervision.work-unresolved"));
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task AutoApprovalCompletesIndependentWorkBeforeCleanRetryAndDeliversReport(bool cleanRetrySucceeds)
  {
    _environment.FakeOllama.Reset();
    var directory = _environment.CreateWorkspaceDirectory($"deferred-work-{Guid.NewGuid():N}");
    using var created = await _environment.HttpClient.PostAsJsonAsync("api/workspaces",
      new { name = "Deferred work", path = directory });
    created.EnsureSuccessStatusCode();
    var workspaceId = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    using var history = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspaceId}/history", new { enabled = true });
    history.EnsureSuccessStatusCode();
    await File.WriteAllTextAsync(Path.Combine(directory, "proof.txt"), "proof from the independent workspace file");
    using var stream = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
    {
      workspaceId,
      message = cleanRetrySucceeds ? "/supervisor deferred queue fixture accept after ready" : "/supervisor deferred queue fixture",
      model = "qwen3-coder:30b",
      harness = "native",
      interactionMode = "execute",
      executionStrategy = "supervised",
      approvalPolicy = "auto",
      browserSessionId = Guid.NewGuid().ToString("N")
    });
    stream.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await stream.Content.ReadAsStringAsync());
    var final = events.Single(item => (string?)item["type"] == "response.completed");
    var deferred = events.Single(item => (string?)item["type"] == "supervision.work-deferred")["supervisionProgress"]!;
    var accepted = events.Single(item => (string?)item["type"] == "supervision.work-accepted"
      && (string?)item["supervisionProgress"]?["workItemId"] == "work-002")["supervisionProgress"]!;
    var fresh = events.Single(item => (string?)item["type"] == "supervision.worker-started"
      && ((string?)item["supervisionProgress"]?["contextId"])?.Contains("-fresh-", StringComparison.Ordinal) == true)
      ["supervisionProgress"]!;
    Assert.IsTrue((long)deferred["eventSequence"]! < (long)accepted["eventSequence"]!
      && (long)accepted["eventSequence"]! < (long)fresh["eventSequence"]!);
    Assert.AreEqual("work-001", (string?)fresh["workItemId"]);

    var run = await GetRunAsync((string)deferred["runId"]!);
    Assert.AreEqual(cleanRetrySucceeds ? "completed" : "partial", (string?)run["state"], run.ToJsonString());
    var runtime = run["runtime"]!;
    Assert.AreEqual(cleanRetrySucceeds ? 2 : 1, (int?)runtime["completedItems"]);
    Assert.AreEqual(cleanRetrySucceeds ? "completed" : "blocked", (string?)runtime["workItems"]?[0]?["status"]);
    Assert.AreEqual("completed", (string?)runtime["workItems"]?[1]?["status"]);
    Assert.IsTrue(runtime["workItems"]?[1]?["evidencePaths"]?.AsArray().Any(path => (string?)path == "proof.txt"));
    Assert.AreEqual("ready", await File.ReadAllTextAsync(Path.Combine(directory, "ready.txt")));
    var path = Path.Combine(_environment.DataDirectory, "workspaces", workspaceId, "supervision",
      (string)run["conversationSessionId"]!, (string)run["runId"]! + ".json");
    var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
    Assert.AreEqual((string?)run["state"], (string?)checkpoint["state"]);
    if (!cleanRetrySucceeds)
    {
      StringAssert.Contains(final["renderedHtml"]!.GetValue<string>(), "The first artifact still has the old text");
      await Page.GotoAsync("/");
      await Page.EvaluateAsync("""
        async json => {
          const events = JSON.parse(json);
          await consumeEventStream(null, appendAssistantMessage(), {
            events, historical: true, conversationVersion: state.conversationVersion
          });
        }
        """, JsonSerializer.Serialize(events));
      await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Partial delivery");
      await Expect(Page.Locator(".plan-step[data-step-id=work-001]")).ToContainTextAsync("The first artifact still has the old text");
      await Expect(Page.Locator(".plan-step[data-step-id=work-002]")).ToHaveClassAsync(new Regex("completed"));
    }
  }

  [TestMethod]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task VolatileRunSupportsBrowserObservationCursorReplayAndTerminalOnce()
  {
    _environment.FakeOllama.Reset();
    var prepared = await PrepareAsync(
      "manual"
    );
    var runId = prepared["runId"]!.GetValue<string>();
    Assert.IsFalse(
      prepared["durable"]!.GetValue<bool>()
    );

    await Page.GotoAsync(
      "/"
    );
    var browserViewJson = await Page.EvaluateAsync<string>(
      """
      async runId => {
        const response = await fetch(`/api/supervision/runs/${runId}`);
        return JSON.stringify(await response.json());
      }
      """,
      runId
    );
    var browserView = JsonNode.Parse(
      browserViewJson
    )!.AsObject();
    Assert.AreEqual(
      "prepared",
      browserView["state"]!.GetValue<string>()
    );

    using var initialEvents = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    initialEvents.EnsureSuccessStatusCode();
    var initial = ParseSseEvents(
      await initialEvents.Content.ReadAsStringAsync()
    );
    Assert.HasCount(
      1,
      initial
    );
    Assert.AreEqual(
      1L,
      initial[0]["sequence"]!.GetValue<long>()
    );

    using var cancelled = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/cancel",
      null
    );
    Assert.AreEqual(
      HttpStatusCode.Accepted,
      cancelled.StatusCode
    );
    var cancelledView = JsonNode.Parse(
      await cancelled.Content.ReadAsStringAsync()
    )!.AsObject();
    Assert.AreEqual(
      "cancelled",
      cancelledView["state"]!.GetValue<string>()
    );

    using var replayRequest = new HttpRequestMessage(
      HttpMethod.Get,
      $"api/supervision/runs/{runId}/events?after=0"
    );
    replayRequest.Headers.Add(
      "Last-Event-ID",
      "1"
    );
    using var replayResponse = await _environment.HttpClient.SendAsync(
      replayRequest
    );
    replayResponse.EnsureSuccessStatusCode();
    var replay = ParseSseEvents(
      await replayResponse.Content.ReadAsStringAsync()
    );
    CollectionAssert.AreEqual(
      new long[]
      {
        2,
        3
      },
      replay.Select(
        item => item["sequence"]!.GetValue<long>()
      ).ToArray()
    );
    Assert.AreEqual(
      1,
      replay.Count(
        item => item["terminal"]!.GetValue<bool>()
      )
    );

    using var repeatedCancel = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/cancel",
      null
    );
    Assert.AreEqual(
      HttpStatusCode.NotFound,
      repeatedCancel.StatusCode
    );
    await DiscardAsync(
      runId
    );
    Assert.HasCount(
      0,
      _environment.FakeOllama.Requests
    );
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task DurableManualRunAutoResumesWhenReconciliationIsSafe()
  {
    _environment.FakeOllama.Reset();
    var workspaceId = await EnableHistoryAsync();
    var conversationId = Guid.NewGuid().ToString(
      "N"
    );
    var prepared = await PrepareAsync(
      "manual",
      conversationId
    );
    var runId = prepared["runId"]!.GetValue<string>();
    Assert.IsTrue(
      prepared["durable"]!.GetValue<bool>()
    );
    var checkpointPath = Path.Combine(
      _environment.DataDirectory,
      "workspaces",
      workspaceId,
      "supervision",
      conversationId,
      $"{runId}.json"
    );
    Assert.IsTrue(
      File.Exists(
        checkpointPath
      )
    );
    var checkpointText = await File.ReadAllTextAsync(
      checkpointPath
    );
    using var checkpointDocument = JsonDocument.Parse(
      checkpointText
    );
    Assert.AreEqual(
      5,
      checkpointDocument.RootElement.GetProperty("schemaVersion").GetInt32()
    );
    Assert.AreEqual(
      "supervised",
      checkpointDocument.RootElement.GetProperty("executionStrategy").GetString()
    );
    Assert.IsTrue(checkpointDocument.RootElement.TryGetProperty("runtime", out _));
    Assert.IsTrue(checkpointDocument.RootElement.TryGetProperty("recovery", out _));
    Assert.IsFalse(
      string.IsNullOrWhiteSpace(
        checkpointDocument.RootElement.GetProperty(
          "integritySha256"
        ).GetString()
      )
    );
    Assert.IsFalse(
      checkpointText.Contains(
        "systemPrompt",
        StringComparison.OrdinalIgnoreCase
      )
    );
    Assert.IsFalse(
      checkpointText.Contains(
        "providerPayload",
        StringComparison.OrdinalIgnoreCase
      )
    );
    Assert.IsFalse(checkpointText.Contains("finalContent", StringComparison.OrdinalIgnoreCase));
    Assert.IsFalse(checkpointText.Contains("originalContent", StringComparison.OrdinalIgnoreCase));

    await _environment.RestartApplicationAsync();
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>());
    Assert.IsGreaterThan(0, _environment.FakeOllama.Requests.Count);
    await DiscardAsync(
      runId
    );
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoSafeRestartContinuesFromCommittedBoundary()
  {
    _environment.FakeOllama.Reset();
    _ = await EnableHistoryAsync();
    var prepared = await PrepareAsync(
      "auto-safe"
    );
    var runId = prepared["runId"]!.GetValue<string>();

    await _environment.RestartApplicationAsync();
    var restored = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", restored["state"]!.GetValue<string>());
    Assert.IsGreaterThan(0, _environment.FakeOllama.Requests.Count);
    await DiscardAsync(
      runId
    );
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task AutoSafeRestartsMidGoalFromCommittedBoundaryAndFinishes()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    _ = await EnableHistoryAsync();
    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "supervision restart boundary",
        model = "qwen3-coder:30b",
        harness = "native",
        browserSessionId = Guid.NewGuid().ToString("N"),
        approvalPolicy = "auto",
        resumePolicy = "auto-safe"
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();

    JsonObject boundary;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
    do
    {
      boundary = await GetRunAsync(runId);
      var committed = boundary["recovery"]?["actions"]?.AsArray().Any(action =>
        action?["phase"]?.GetValue<string>() == "committed"
      ) == true;
      if (
        committed
        && boundary["phase"]!.GetValue<string>() == "verifying"
        && boundary["runtime"]?["activeRole"]?.GetValue<string>() == "supervisor"
      )
      {
        break;
      }
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.AreEqual("verifying", boundary["phase"]!.GetValue<string>(), boundary.ToJsonString());
    Assert.IsTrue(
      boundary["recovery"]!["actions"]!.AsArray().Any(action =>
        action?["phase"]?.GetValue<string>() == "committed"
      ),
      boundary.ToJsonString()
    );

    await _environment.RestartApplicationAsync();
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(40));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>(), completed.ToJsonString());
    Assert.AreEqual(
      "hello world today",
      await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
    );
    Assert.IsTrue(
      completed["recovery"]!["actions"]!.AsArray().Any(action =>
        action?["phase"]?.GetValue<string>() == "committed"
      )
    );
    using var eventsResponse = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}/events?follow=false"
    );
    eventsResponse.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await eventsResponse.Content.ReadAsStringAsync());
    Assert.IsTrue(events.Any(item =>
      item["type"]!.GetValue<string>() == "supervision.recovery-eligible"
    ));
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "supervision.completed")
    );
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoSafeRestartPreservesPendingWorkerRecoveryChoice()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    _ = await EnableHistoryAsync();
    var runId = await StartNativeSupervisionAsync("stale replace supervised fixture choose status", resumePolicy: "auto-safe");
    var pending = await WaitForStateAsync(runId, "awaiting-user", TimeSpan.FromSeconds(20));
    Assert.AreEqual("supervision-worker-recovery-choice-required", (string?)pending["waitCode"]);
    var inferenceRequests = _environment.FakeOllama.Requests.Count;

    await _environment.RestartApplicationAsync();
    var restored = await WaitForStateAsync(runId, "awaiting-user", TimeSpan.FromSeconds(10));
    Assert.AreEqual("supervision-worker-recovery-choice-required", (string?)restored["waitCode"]);
    Assert.IsFalse(restored["executionActive"]!.GetValue<bool>());
    Assert.AreEqual(inferenceRequests, _environment.FakeOllama.Requests.Count);
    var path = Path.Combine(_environment.WorkspaceDirectory, "hello.txt");
    Assert.AreEqual("confirmed first edit; status=pending", await File.ReadAllTextAsync(path));

    await Page.GotoAsync("/");
    await PostFromBrowserAsync($"/api/supervision/runs/{runId}/resume", new { browserSessionId = Guid.NewGuid().ToString("N") });
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(25));
    Assert.AreEqual("completed", (string?)completed["state"], completed.ToJsonString());
    Assert.AreEqual("confirmed first edit; status=done", await File.ReadAllTextAsync(path));
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoSafeRestartWaitsForPendingApprovalWithoutNewInference()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    _ = await EnableHistoryAsync();
    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "create file hello.txt with exact text hello world today",
        model = "qwen3-coder:30b",
        harness = "native",
        browserSessionId = Guid.NewGuid().ToString("N"),
        approvalPolicy = "ask",
        resumePolicy = "auto-safe"
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();

    JsonObject pending;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
    do
    {
      pending = await GetRunAsync(runId);
      if (pending["recovery"]?["actions"]?.AsArray().Any(action =>
        action?["phase"]?.GetValue<string>() == "awaiting-approval"
      ) == true)
      {
        break;
      }
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.IsTrue(
      pending["recovery"]!["actions"]!.AsArray().Any(action =>
        action?["phase"]?.GetValue<string>() == "awaiting-approval"
      ),
      pending.ToJsonString()
    );
    var inferenceRequestsBeforeRestart = _environment.FakeOllama.Requests.Count(
      request => request.Messages.Count > 0
    );

    await _environment.RestartApplicationAsync();
    var restored = await WaitForStateAsync(
      runId,
      "awaiting-user",
      TimeSpan.FromSeconds(10)
    );
    Assert.AreEqual("awaiting-user", restored["state"]!.GetValue<string>());
    Assert.AreEqual(
      "supervision-recovery-approval-pending",
      restored["waitCode"]!.GetValue<string>()
    );
    Assert.AreEqual(
      inferenceRequestsBeforeRestart,
      _environment.FakeOllama.Requests.Count(request => request.Messages.Count > 0)
    );
    Assert.IsFalse(File.Exists(Path.Combine(_environment.WorkspaceDirectory, "hello.txt")));
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoSafeRestartReportsTrackedWorkspaceDriftAndPreservesIt()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    _ = await EnableHistoryAsync();
    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective = "supervision restart boundary",
        model = "qwen3-coder:30b",
        harness = "native",
        browserSessionId = Guid.NewGuid().ToString("N"),
        approvalPolicy = "auto",
        resumePolicy = "auto-safe"
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();

    JsonObject boundary;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
    do
    {
      boundary = await GetRunAsync(runId);
      if (
        boundary["phase"]!.GetValue<string>() == "verifying"
        && boundary["recovery"]?["trackedFiles"]?.AsArray().Any(file =>
          file?["relativePath"]?.GetValue<string>() == "hello.txt"
        ) == true
      )
      {
        break;
      }
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.AreEqual("verifying", boundary["phase"]!.GetValue<string>(), boundary.ToJsonString());
    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "hello.txt"),
      "external user drift"
    );
    var requestsWhileStopped = -1;
    await _environment.RestartApplicationAsync(
      () =>
      {
        requestsWhileStopped = _environment.FakeOllama.Requests.Count;
        return Task.CompletedTask;
      }
    );
    var restored = await WaitForStateAsync(
      runId,
      "awaiting-user",
      TimeSpan.FromSeconds(10)
    );
    Assert.AreEqual("awaiting-user", restored["state"]!.GetValue<string>());
    Assert.AreEqual(
      "supervision-recovery-workspace-drift",
      restored["waitCode"]!.GetValue<string>()
    );
    Assert.HasCount(requestsWhileStopped, _environment.FakeOllama.Requests);
    Assert.AreEqual(
      "external user drift",
      await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
    );
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoSafeRestartDeduplicatesEvidenceAliasesAndDetectsDriftBeyondSixtyFourFiles()
  {
    var directory = _environment.CreateWorkspaceDirectory("large-file-ledger");
    using var created = await _environment.HttpClient.PostAsJsonAsync("api/workspaces",
      new { name = "Large file ledger", path = directory });
    created.EnsureSuccessStatusCode();
    var workspace = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    using var history = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspace}/history", new { enabled = true });
    history.EnsureSuccessStatusCode();
    for (var index = 0; index < 66; index++)
    {
      await File.WriteAllTextAsync(Path.Combine(directory, $"ledger-{index:00}.txt"), "original");
    }

    _environment.FakeOllama.Reset();
    var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    _environment.FakeOllama.BeforeChatResponse = request => request.Messages.Any(message =>
      message.Content.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal)
      && message.Content.Contains("Verify evidence files for batch 1.", StringComparison.Ordinal))
        ? releaseWorker.Task : Task.CompletedTask;

    try
    {
      using var prepared = await _environment.HttpClient.PostAsJsonAsync("api/supervision/runs/prepare", new
      {
        workspaceId = workspace,
        objective = "supervision large file ledger",
        model = "qwen3-coder:30b",
        harness = "native",
        browserSessionId = Guid.NewGuid().ToString("N"),
        approvalPolicy = "auto",
        resumePolicy = "auto-safe"
      });
      Assert.AreEqual(HttpStatusCode.Accepted, prepared.StatusCode, await prepared.Content.ReadAsStringAsync());
      var runId = (await prepared.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<string>();
      using var started = await _environment.HttpClient.PostAsync($"api/supervision/runs/{runId}/start", null);
      started.EnsureSuccessStatusCode();
      await WaitUntilAsync(async () =>
      {
        var run = await GetRunAsync(runId);
        Assert.IsFalse(run["terminal"]!.GetValue<bool>(), run.ToJsonString());
        return run["recovery"]?["trackedFiles"]?.AsArray().Count == 66;
      }, TimeSpan.FromSeconds(15));
      var tracking = (await GetRunAsync(runId))["recovery"]!["trackedFiles"]!.AsArray();
      Assert.AreEqual(1, tracking.Count(file => (string?)file!["relativePath"] == "ledger-00.txt"));
      Assert.AreEqual(1, tracking.Count(file => (string?)file!["relativePath"] == "ledger-33.txt"));

      var modified = Path.Combine(directory, "ledger-65.txt");
      await File.WriteAllTextAsync(modified, "changed outside the Router");
      await _environment.RestartApplicationAsync();

      var restored = await WaitForStateAsync(runId, "awaiting-user", TimeSpan.FromSeconds(10));
      Assert.AreEqual("supervision-recovery-workspace-drift", (string?)restored["waitCode"], restored.ToJsonString());
      StringAssert.Contains(restored["waitReason"]!.GetValue<string>(), "ledger-65.txt");
      Assert.HasCount(66, restored["recovery"]!["trackedFiles"]!.AsArray());
      Assert.AreEqual("changed outside the Router", await File.ReadAllTextAsync(modified));
      await DiscardAsync(runId);
    }
    finally
    {
      releaseWorker.TrySetResult();
      _environment.FakeOllama.BeforeChatResponse = null;
    }
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoSafeRestartReportsRepositoryInstructionDrift()
  {
    _environment.FakeOllama.Reset();
    _ = await EnableHistoryAsync();
    var prepared = await PrepareAsync("auto-safe");
    var runId = prepared["runId"]!.GetValue<string>();
    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "AGENTS.md"),
      "# Changed after checkpoint\n"
    );

    await _environment.RestartApplicationAsync();
    var restored = await WaitForStateAsync(
      runId,
      "awaiting-user",
      TimeSpan.FromSeconds(10)
    );
    Assert.AreEqual("awaiting-user", restored["state"]!.GetValue<string>());
    Assert.AreEqual(
      "supervision-recovery-instructions-changed",
      restored["waitCode"]!.GetValue<string>()
    );
    Assert.HasCount(0, _environment.FakeOllama.Requests);
    using var resumeResponse = await _environment.HttpClient.PostAsJsonAsync(
      $"api/supervision/runs/{runId}/resume",
      new
      {
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    resumeResponse.EnsureSuccessStatusCode();
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>());
    File.Delete(Path.Combine(_environment.WorkspaceDirectory, "AGENTS.md"));
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DataRow(true)]
  [DataRow(false)]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ResumeShowsProgressOrRecoversAnUnshownResultInTheOriginalChat(bool useButton)
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var workspaceId = await EnableHistoryAsync();
    var conversationId = Guid.NewGuid().ToString("N");
    const string objective = "Create file hello.txt with exact text hello world today.";
    using var saved = await _environment.HttpClient.PutAsJsonAsync("api/sessions/current", new
    {
      sessionId = conversationId,
      messages = new[] { new { role = "user", content = objective, createdAt = DateTimeOffset.UtcNow } },
      interactionMode = "execute",
      selectedModel = "qwen3-coder:30b",
      state = "interrupted"
    });
    saved.EnsureSuccessStatusCode();
    var prepared = await PrepareAsync("manual", conversationId, objective);
    var runId = (string)prepared["runId"]!;
    var instructions = Path.Combine(_environment.WorkspaceDirectory, "AGENTS.md");
    await File.WriteAllTextAsync(instructions, "# Changed before recovery\n");
    var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    try
    {
      await _environment.RestartApplicationAsync();
      await WaitForStateAsync(runId, "awaiting-user", TimeSpan.FromSeconds(10));
      if (useButton)
      {
        _environment.FakeOllama.BeforeChatResponse = request => request.Messages.Any(message =>
          message.Content.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal))
          ? releaseWorker.Task : Task.CompletedTask;
        await Page.GotoAsync("/");
        var resumeButton = Page.Locator("#supervision-recovery-resume");
        await Expect(resumeButton).ToBeVisibleAsync();
        await Page.EvaluateAsync("""
          () => {
            window.resumeStatuses = [];
            const status = document.querySelector('#supervision-recovery-instructions');
            new MutationObserver(() => window.resumeStatuses.push(status.textContent))
              .observe(status, { childList: true, subtree: true, characterData: true });
          }
          """);
        await resumeButton.ClickAsync();
        await Expect(Page.Locator("#messages")).ToContainTextAsync(objective);
        await Expect(Page.Locator(".assistant-work-narrative").Last).ToContainTextAsync("Worker:");
        await Expect(Page.Locator("#cancel-request")).ToBeVisibleAsync();
        var statusHistory = await Page.EvaluateAsync<string[]>("() => window.resumeStatuses");
        Assert.IsTrue(statusHistory.Any(status => status.Contains("Opening the conversation", StringComparison.Ordinal)));
        Assert.IsTrue(statusHistory.Any(status => status.Contains("Checking the saved progress", StringComparison.Ordinal)));
        releaseWorker.TrySetResult();
      }
      else
      {
        using var resumed = await _environment.HttpClient.PostAsJsonAsync($"api/supervision/runs/{runId}/resume",
          new { browserSessionId = Guid.NewGuid().ToString("N") });
        resumed.EnsureSuccessStatusCode();
        await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(20));
        var before = (await _environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/sessions/{conversationId}?workspaceId={workspaceId}"))!;
        Assert.HasCount(1, before["messages"]!.AsArray());
        await Page.GotoAsync("/");
        await Page.Locator("#recent-sessions").EvaluateAsync("element => element.open = true");
        await Page.Locator($".session-entry[data-session-id='{conversationId}'] .session-entry-content").ClickAsync();
      }
      await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Completed and verified from current Host evidence");
      await Expect(Page.Locator("#cancel-request")).ToBeHiddenAsync();
      var session = (await _environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/sessions/{conversationId}?workspaceId={workspaceId}"))!;
      var messages = session["messages"]!.AsArray();
      Assert.HasCount(1, messages.Where(message => (string?)message?["role"] == "user"));
      Assert.HasCount(1, messages.Where(message => (string?)message?["role"] == "assistant"));
      Assert.AreEqual("completed", (string?)(await GetRunAsync(runId))["state"]);
      await DiscardAsync(runId);
    }
    finally
    {
      releaseWorker.TrySetResult();
      _environment.FakeOllama.BeforeChatResponse = null;
      File.Delete(instructions);
    }
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ResumeButtonExplainsInChatWhenTheHostStillNeedsTheOriginalImages()
  {
    _environment.FakeOllama.Reset();
    var workspaceId = await EnableHistoryAsync();
    const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    using var prepared = await _environment.HttpClient.PostAsJsonAsync("api/supervision/runs/prepare", new
    {
      workspaceId,
      objective = "Review the attached image before creating the layout.",
      model = "qwen3-coder:30b",
      harness = "native",
      browserSessionId = Guid.NewGuid().ToString("N"),
      images = new[] { new { id = "image", fileName = "layout.png", mimeType = "image/png", base64Data = png, declaredBytes = Convert.FromBase64String(png).Length } }
    });
    prepared.EnsureSuccessStatusCode();
    var runId = (string)(await prepared.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!;
    await _environment.RestartApplicationAsync();
    await WaitForStateAsync(runId, "awaiting-user", TimeSpan.FromSeconds(10));
    await Page.GotoAsync("/");

    var resumeButton = Page.Locator("#supervision-recovery-resume");
    var response = await Page.RunAndWaitForResponseAsync(() => resumeButton.ClickAsync(), item =>
      item.Request.Method == "POST" && item.Url.EndsWith($"/api/supervision/runs/{runId}/resume", StringComparison.Ordinal));
    Assert.AreEqual((int)HttpStatusCode.Conflict, response.Status);
    await Expect(Page.Locator("#messages .assistant-work-narrative").Last).ToContainTextAsync("Attach the original images");
    await Expect(resumeButton).ToBeEnabledAsync();
    await Expect(Page.Locator("#cancel-request")).ToBeHiddenAsync();
    Assert.HasCount(0, _environment.FakeOllama.Requests);
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task BrowserShowsRecoverableRunAndUsesStyledDiscardConfirmation()
  {
    _environment.FakeOllama.Reset();
    _ = await EnableHistoryAsync();
    var prepared = await PrepareAsync("manual");
    var runId = prepared["runId"]!.GetValue<string>();
    var instructionsPath = Path.Combine(_environment.WorkspaceDirectory, "AGENTS.md");
    await File.WriteAllTextAsync(instructionsPath, "# Changed after checkpoint\n");

    await _environment.RestartApplicationAsync();
    var restored = await WaitForStateAsync(
      runId,
      "awaiting-user",
      TimeSpan.FromSeconds(10)
    );
    Assert.AreEqual("awaiting-user", restored["state"]!.GetValue<string>());
    await Page.GotoAsync("/");

    var browserRuns = await Page.EvaluateAsync<string>(
      "async () => JSON.stringify(await (await fetch('/api/supervision/runs')).json())"
    );
    Assert.IsTrue(browserRuns.Contains(runId, StringComparison.Ordinal), browserRuns);

    var recovery = Page.Locator("#supervision-recovery");
    var card = recovery.Locator($"[data-run-id=\"{runId}\"]");
    await Expect(recovery).ToBeVisibleAsync(new() { Timeout = 10_000 });
    await Expect(card).ToContainTextAsync("Build the complete local application");
    await Expect(card).ToContainTextAsync("qwen3-coder:30b × Native");
    await Expect(card.GetByRole(AriaRole.Button, new() { Name = "Resume" }))
      .ToBeVisibleAsync();
    await Expect(Page.Locator("#supervision-recovery-notice")).ToBeVisibleAsync();
    await Expect(Page.Locator("#supervision-recovery-instructions"))
      .ToContainTextAsync("Review the changed files or repository instructions");
    await Page.Locator("#toggle-sidebar").ClickAsync();
    await Expect(Page.Locator("#supervision-recovery-notice")).ToBeVisibleAsync();
    await Page.Locator("#toggle-sidebar").ClickAsync();

    await card.GetByRole(AriaRole.Button, new() { Name = "Discard" }).ClickAsync();
    await Expect(Page.Locator("#app-modal")).ToBeVisibleAsync();
    await Expect(Page.Locator("#app-modal-title"))
      .ToHaveTextAsync("Discard supervised recovery?");
    await Expect(Page.Locator("#app-modal-message")).ToContainTextAsync(
      "Workspace files will be preserved"
    );
    await Page.Locator("#app-modal-confirm").ClickAsync();

    await Expect(card).ToHaveCountAsync(0);
    using var missing = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}"
    );
    Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
    Assert.HasCount(0, _environment.FakeOllama.Requests);
    File.Delete(instructionsPath);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task BrowserRetriesServerFiveTimesThenHealthChecksAndReconnects()
  {
    await Page.GotoAsync("/");
    const string path = "**/api/recovery/status";
    await Page.RouteAsync(path, route => route.AbortAsync());
    await Page.ReloadAsync();

    await Expect(Page.Locator("#app-loader-detail"))
      .ToContainTextAsync("1/5", new() { Timeout = 10_000 });
    await Expect(Page.Locator("#app-loader-detail"))
      .ToContainTextAsync("5/5", new() { Timeout = 30_000 });
    await Expect(Page.Locator("#app-loader-detail"))
      .ToContainTextAsync("every 30 seconds", new() { Timeout = 10_000 });

    await Page.UnrouteAsync(path);
    await Expect(Page.Locator("#app-loader"))
      .ToBeHiddenAsync(new() { Timeout = 45_000 });
    await Expect(Page.Locator("#server-connection-status")).ToBeHiddenAsync();
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task VersionFourCheckpointMigratesWithoutLosingRecoveryState()
  {
    _environment.FakeOllama.Reset();
    ResetSupervisionFixture();
    var workspaceId = await EnableHistoryAsync();
    var conversationId = Guid.NewGuid().ToString("N");
    var prepared = await PrepareAsync("manual", conversationId);
    var runId = prepared["runId"]!.GetValue<string>();
    var checkpointPath = Path.Combine(
      _environment.DataDirectory,
      "workspaces",
      workspaceId,
      "supervision",
      conversationId,
      $"{runId}.json"
    );
    var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(checkpointPath))!.AsObject();
    checkpoint["schemaVersion"] = 4;
    checkpoint["runtime"]!.AsObject().Remove("telemetry");
    foreach (var item in checkpoint["runtime"]!["workItems"]!.AsArray())
    {
      item!.AsObject().Remove("rejectionReason");
      item.AsObject().Remove("retryReason");
    }
    foreach (var item in checkpoint["events"]!.AsArray())
    {
      item!.AsObject().Remove("rejectionReason");
      item.AsObject().Remove("retryReason");
      item.AsObject().Remove("durationMilliseconds");
    }
    checkpoint["integritySha256"] = string.Empty;
    var canonical = RestoreLegacyDateTimeOffsetTokens(checkpoint.ToJsonString(
      new JsonSerializerOptions(JsonSerializerDefaults.Web)
    ));
    checkpoint["integritySha256"] = Convert.ToHexString(
      SHA256.HashData(Encoding.UTF8.GetBytes(canonical))
    ).ToLowerInvariant();
    var persisted = RestoreLegacyDateTimeOffsetTokens(checkpoint.ToJsonString(
      new JsonSerializerOptions(JsonSerializerDefaults.Web)
      {
        WriteIndented = true
      }
    ));
    StringAssert.Contains(persisted, "+00:00");
    var instructionsPath = Path.Combine(_environment.WorkspaceDirectory, "AGENTS.md");
    var originalInstructions = File.Exists(instructionsPath) ? await File.ReadAllBytesAsync(instructionsPath) : null;
    JsonObject restored;
    try
    {
      await _environment.RestartApplicationAsync(async () =>
      {
        await File.WriteAllTextAsync(checkpointPath, persisted);
        // Stop at an existing instruction-drift boundary so migration can be
        // checked before automatic resume legitimately increments telemetry.
        await File.WriteAllTextAsync(instructionsPath, "# Changed at migration verification boundary\n");
      });
      restored = await WaitForStateAsync(runId, "awaiting-user", TimeSpan.FromSeconds(10));
      Assert.AreEqual("supervision-recovery-instructions-changed", restored["waitCode"]!.GetValue<string>());
      Assert.AreEqual(runId, restored["runId"]!.GetValue<string>());
      Assert.AreEqual(conversationId, restored["conversationSessionId"]!.GetValue<string>());
      Assert.IsNotNull(restored["runtime"]!["telemetry"]);
      Assert.AreEqual(0, restored["runtime"]!["telemetry"]!["workerAttemptCount"]!.GetValue<int>());
      Assert.HasCount(0, _environment.FakeOllama.Requests);
      var migrated = JsonNode.Parse(await File.ReadAllTextAsync(checkpointPath))!;
      Assert.AreEqual(5, migrated["schemaVersion"]!.GetValue<int>());
      Assert.IsFalse(string.IsNullOrWhiteSpace(migrated["integritySha256"]!.GetValue<string>()));
    }
    finally
    {
      if (originalInstructions is null) File.Delete(instructionsPath);
      else await File.WriteAllBytesAsync(instructionsPath, originalInstructions);
    }

    using var resumed = await _environment.HttpClient.PostAsJsonAsync($"api/supervision/runs/{runId}/resume",
      new { browserSessionId = Guid.NewGuid().ToString("N") });
    resumed.EnsureSuccessStatusCode();
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", completed["state"]!.GetValue<string>(), completed.ToJsonString());
    Assert.IsTrue(File.Exists(Path.Combine(_environment.WorkspaceDirectory, "hello.txt")));
    await DiscardAsync(runId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task InvalidCheckpointDoesNotPreventStartup()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    var conversationId = Guid.NewGuid().ToString(
      "N"
    );
    var runId = Guid.NewGuid().ToString(
      "N"
    );
    var directory = Path.Combine(
      _environment.DataDirectory,
      "workspaces",
      workspaceId,
      "supervision",
      conversationId
    );
    Directory.CreateDirectory(
      directory
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        directory,
        $"{runId}.json"
      ),
      "{ invalid-json"
    );

    await _environment.RestartApplicationAsync();
    using var settings = await _environment.HttpClient.GetAsync(
      "api/settings"
    );
    settings.EnsureSuccessStatusCode();
    using var missing = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}"
    );
    Assert.AreEqual(
      HttpStatusCode.NotFound,
      missing.StatusCode
    );
    Assert.IsTrue(
      _environment.ApiOutput.Contains(
        "supervision-checkpoint-invalid",
        StringComparison.OrdinalIgnoreCase
      )
    );

    Directory.Delete(
      directory,
      true
    );
  }

  [TestMethod]
  [Timeout(30_000, CooperativeCancellation = true)]
  public async Task ConversationDeletionRemovesDurableRunAndCheckpoint()
  {
    var workspaceId = await EnableHistoryAsync();
    var conversationId = Guid.NewGuid().ToString(
      "N"
    );
    using var savedSession = await _environment.HttpClient.PutAsJsonAsync(
      "api/sessions/current",
      new
      {
        sessionId = conversationId,
        messages = new[]
        {
          new
          {
            role = "user",
            content = "Prepare durable supervised work"
          }
        },
        interactionMode = "execute",
        selectedModel = "alpha:latest",
        state = "completed"
      }
    );
    savedSession.EnsureSuccessStatusCode();
    var prepared = await PrepareAsync(
      "manual",
      conversationId
    );
    var runId = prepared["runId"]!.GetValue<string>();
    var checkpointPath = Path.Combine(
      _environment.DataDirectory,
      "workspaces",
      workspaceId,
      "supervision",
      conversationId,
      $"{runId}.json"
    );
    Assert.IsTrue(
      File.Exists(
        checkpointPath
      )
    );

    using var deleted = await _environment.HttpClient.DeleteAsync(
      $"api/sessions/{conversationId}?confirmed=true"
    );
    Assert.AreEqual(
      HttpStatusCode.NoContent,
      deleted.StatusCode
    );
    Assert.IsFalse(
      File.Exists(
        checkpointPath
      )
    );
    using var missing = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}"
    );
    Assert.AreEqual(
      HttpStatusCode.NotFound,
      missing.StatusCode
    );
  }

  private static async Task<JsonObject> PrepareAsync(
    string resumePolicy,
    string? conversationSessionId = null,
    string objective = "Build the complete local application in bounded steps"
  )
  {
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        objective,
        model = "qwen3-coder:30b",
        harness = "native",
        browserSessionId = Guid.NewGuid().ToString("N"),
        conversationSessionId,
        approvalPolicy = "auto",
        resumePolicy
      }
    );
    Assert.AreEqual(
      HttpStatusCode.Accepted,
      response.StatusCode,
      await response.Content.ReadAsStringAsync()
    );
    return JsonNode.Parse(
      await response.Content.ReadAsStringAsync()
    )!.AsObject();
  }

  [TestMethod]
  public async Task ExplicitWorkspaceSupervisionStartsInBWhileARemainsSelected()
  {
    await Page.GotoAsync("/");
    var projectA = await ActiveWorkspaceIdAsync();
    var directoryB = _environment.CreateWorkspaceDirectory("supervised-b");
    using var created = await _environment.HttpClient.PostAsJsonAsync("api/workspaces", new { name = "Supervised B", path = directoryB });
    created.EnsureSuccessStatusCode();
    var projectB = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    using var enabled = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{projectB}/history", new { enabled = true });
    enabled.EnsureSuccessStatusCode();
    var original = Path.Combine(_environment.WorkspaceDirectory, "hello.txt");
    await File.WriteAllTextAsync(original, "preserve A");
    var runId = await StartNativeSupervisionAsync("supervision first pass success", projectB);
    var completed = await WaitForTerminalAsync(runId, TimeSpan.FromSeconds(30));
    Assert.AreEqual("completed", completed["state"]?.ToString(), completed.ToString());
    Assert.AreEqual(projectB, completed["workspaceId"]?.ToString());
    StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(directoryB, "hello.txt")), "hello");
    Assert.AreEqual("preserve A", await File.ReadAllTextAsync(original));
    Assert.AreEqual(projectA, await ActiveWorkspaceIdAsync());
  }

  private static async Task<string> StartNativeSupervisionAsync(string objective, string? workspaceId = null, string resumePolicy = "manual")
  {
    using var prepareResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/supervision/runs/prepare",
      new
      {
        workspaceId = workspaceId ?? await ActiveWorkspaceIdAsync(),
        objective,
        model = "qwen3-coder:30b",
        harness = "native",
        approvalPolicy = "auto",
        resumePolicy,
        browserSessionId = Guid.NewGuid().ToString("N")
      }
    );
    prepareResponse.EnsureSuccessStatusCode();
    var prepared = JsonNode.Parse(
      await prepareResponse.Content.ReadAsStringAsync()
    )!.AsObject();
    var runId = prepared["runId"]!.GetValue<string>();
    using var startResponse = await _environment.HttpClient.PostAsync(
      $"api/supervision/runs/{runId}/start",
      null
    );
    startResponse.EnsureSuccessStatusCode();
    return runId;
  }

  private static string RestoreLegacyDateTimeOffsetTokens(string json)
  {
    return Regex.Replace(
      json,
      "(\\\"(?:timestamp|createdAt|updatedAt|preparedAt|capturedAt)\\\"\\s*:\\s*\\\"[^\\\"]*)\\\\u002B([^\\\"]*\\\")",
      "$1+$2",
      RegexOptions.CultureInvariant
    );
  }

  private static async Task<JsonObject> GetRunAsync(string runId)
  {
    using var response = await _environment.HttpClient.GetAsync(
      $"api/supervision/runs/{runId}"
    );
    response.EnsureSuccessStatusCode();
    return JsonNode.Parse(
      await response.Content.ReadAsStringAsync()
    )!.AsObject();
  }

  private static async Task<JsonObject> WaitForTerminalAsync(
    string runId,
    TimeSpan timeout
  )
  {
    var deadline = DateTimeOffset.UtcNow.Add(timeout);
    JsonObject run;
    do
    {
      run = await GetRunAsync(runId);
      if (run["terminal"]!.GetValue<bool>())
      {
        return run;
      }
      await Task.Delay(100);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.Fail($"Run {runId} did not become terminal. Last view: {run}");
    return run;
  }

  private static async Task<JsonObject> WaitForStateAsync(
    string runId,
    string expectedState,
    TimeSpan timeout
  )
  {
    var deadline = DateTimeOffset.UtcNow.Add(timeout);
    JsonObject run;
    do
    {
      run = await GetRunAsync(runId);
      if (string.Equals(
        run["state"]!.GetValue<string>(),
        expectedState,
        StringComparison.Ordinal
      ))
      {
        return run;
      }
      await Task.Delay(100);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.Fail(
      $"Run {runId} did not reach state {expectedState}. Last view: {run}"
    );
    return run;
  }

  private static async Task<string> EnableHistoryAsync()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var response = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history",
      new
      {
        enabled = true
      }
    );
    response.EnsureSuccessStatusCode();
    return workspaceId;
  }

  private static async Task DiscardAsync(string runId)
  {
    using var discarded = await _environment.HttpClient.DeleteAsync(
      $"api/supervision/runs/{runId}?confirmed=true"
    );
    Assert.AreEqual(
      HttpStatusCode.NoContent,
      discarded.StatusCode
    );
  }

  private static void ResetSupervisionFixture()
  {
    var path = Path.Combine(_environment.WorkspaceDirectory, "hello.txt");
    if (File.Exists(path))
    {
      File.Delete(path);
    }
  }
}
