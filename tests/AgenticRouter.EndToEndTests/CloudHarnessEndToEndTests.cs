using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class CloudHarnessEndToEndTests : ChatEndToEndTestBase<CloudHarnessEndToEndTests>
{
  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexOpenAiUsesProtectedHostTransportAndRecordsUsage(bool streaming)
  {
    const string key = "sk-codex-host-transport-test";
    await ConnectFakeCloudAsync("openai", key);
    var settings = await GetSettingsJsonAsync();
    var options = settings["cloudProviders"]!["openAiOptions"]!;
    options["organizationId"] = "org-harness-test";
    options["projectId"] = "proj-harness-test";
    options["maximumOutputTokens"] = 1024;
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    _environment.FakeCloud.Reset();
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await Page.Locator("#model-selector").SelectOptionAsync("openai::gpt-6-sol");
    await Page.SelectComposerOptionAsync("#harness-selector", "codex");
    var logOffset = _environment.ApiOutput.Length;
    await SendMessageAsync(streaming
      ? "cloud transport fixture streaming: inspect the page without making changes."
      : "cloud transport fixture: inspect the page without making changes.");
    await Expect(Page.Locator(".message.assistant .assistant-answer").Last).ToContainTextAsync("openai cloud answer");
    var calls = _environment.FakeCloud.Requests.Where(item => item.Method == "POST").ToArray();
    Assert.HasCount(1, calls);
    Assert.AreEqual("/openai/v1/responses", calls[0].Path);
    Assert.AreEqual("Bearer " + key, calls[0].Authorization);
    Assert.AreEqual("org-harness-test", calls[0].OpenAiOrganization);
    Assert.AreEqual("proj-harness-test", calls[0].OpenAiProject);
    var payload = JsonNode.Parse(calls[0].Body)!;
    Assert.AreEqual("gpt-6-sol", (string?)payload["model"]);
    Assert.IsFalse(payload["store"]!.GetValue<bool>());
    Assert.IsFalse(payload["background"]!.GetValue<bool>());
    Assert.AreEqual(1024, (int?)payload["max_output_tokens"]);
    var runtime = Path.Combine(_environment.DataDirectory, "codex-runtime");
    var marker = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(runtime, "fake-cloud-transport.json")))!;
    Assert.AreEqual("host-managed", (string?)marker["token"]);
    Assert.IsNull(marker["openAiEnvironmentKey"]);
    foreach (var path in Directory.EnumerateFiles(runtime, "*", SearchOption.AllDirectories))
      Assert.DoesNotContain(key, await File.ReadAllTextAsync(path));
    Assert.DoesNotContain(key, await Page.Locator("body").InnerTextAsync());
    var records = Directory.GetFiles(Path.Combine(_environment.DataDirectory, "usage"), "*.jsonl")
      .SelectMany(File.ReadAllLines).Where(line => !string.IsNullOrWhiteSpace(line))
      .Select(line => JsonNode.Parse(line)!).Where(item => (string?)item["requestPurpose"] == "harness-inference").ToArray();
    Assert.HasCount(1, records);
    Assert.AreEqual("openai", (string?)records[0]["providerId"]);
    Assert.AreEqual("gpt-6-sol", (string?)records[0]["modelId"]);
    Assert.AreEqual(12L, (long?)records[0]["inputTokens"]);
    Assert.AreEqual(8L, (long?)records[0]["outputTokens"]);
    Assert.AreEqual(2L, (long?)records[0]["cachedInputTokens"]);
    Assert.AreEqual(5L, (long?)records[0]["reasoningTokens"]);
    Assert.AreEqual("success", (string?)records[0]["status"]);
    Assert.DoesNotContain("Harness inference transport ended", _environment.ApiOutput[logOffset..]);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexCloudCancellationBeforeFinalResponseRemainsCancellation()
  {
    await ConnectFakeCloudAsync("openai", "sk-cloud-cancellation-test");
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await Page.Locator("#model-selector").SelectOptionAsync("openai::gpt-6-sol");
    await Page.SelectComposerOptionAsync("#harness-selector", "codex");
    await StartMessageAsync("cloud transport fixture streaming: cancel before completion");
    await Expect(Page.Locator(".message.assistant .assistant-answer").Last)
      .ToContainTextAsync("Partial cloud response; waiting for cancellation.");
    await Page.Locator("#cancel-request").ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
    JsonNode[] records;
    do
    {
      var directory = Path.Combine(_environment.DataDirectory, "usage");
      records = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.jsonl")
        .SelectMany(File.ReadAllLines).Where(line => !string.IsNullOrWhiteSpace(line))
        .Select(line => JsonNode.Parse(line)!).Where(item => (string?)item["requestPurpose"] == "harness-inference").ToArray() : [];
      if (records.Length > 0) break;
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < deadline);
    Assert.HasCount(1, records);
    Assert.AreEqual("cancellation", (string?)records[0]["status"]);
    Assert.AreEqual("estimated", (string?)records[0]["accuracy"]);
  }

  [TestMethod]
  [DataRow("cloud wrong model")]
  [DataRow("cloud wrong path")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexCloudRejectsRouteSubstitutionBeforeForwarding(string scenario)
  {
    await ConnectFakeCloudAsync("openai", "sk-cloud-substitution-test");
    _environment.FakeCloud.Reset();
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await Page.Locator("#model-selector").SelectOptionAsync("openai::gpt-6-sol");
    await Page.SelectComposerOptionAsync("#harness-selector", "codex");
    await SendMessageAsync(scenario);
    await Expect(Page.Locator(".message.assistant .assistant-answer").Last).ToContainTextAsync("Cloud transport rejected");
    Assert.HasCount(0, _environment.FakeCloud.Requests);
  }

  [TestMethod]
  [DataRow("auto", true)]
  [DataRow("ask", true)]
  [DataRow("ask", false)]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexCloudPreservesHostApprovals(string policy, bool approve)
  {
    await ConnectFakeCloudAsync("openai", "sk-cloud-approval-test");
    var target = Path.Combine(_environment.WorkspaceDirectory, "codex-delete.txt");
    await File.WriteAllTextAsync(target, "delete me");
    await Page.GotoAsync("/");
    await SetExecuteModeAsync(policy);
    await Page.Locator("#model-selector").SelectOptionAsync("openai::gpt-6-sol");
    await Page.SelectComposerOptionAsync("#harness-selector", "codex");
    await StartMessageAsync("delete codex file");
    if (policy == "ask")
    {
      var approval = Page.Locator(".action-approval").Last;
      await Expect(approval).ToBeVisibleAsync();
      Assert.IsTrue(File.Exists(target));
      await approval.GetByRole(AriaRole.Button, new() { Name = approve ? "Approve" : "Reject", Exact = true }).ClickAsync();
    }
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    Assert.AreEqual(!approve, File.Exists(target));
    Assert.IsTrue(_environment.FakeCloud.Requests.Any(item => item.Path == "/openai/v1/responses"));
  }

  [TestMethod]
  [DataRow("qwen3-coder:30b", "openai::gpt-6-sol")]
  [DataRow("openai::gpt-6-sol", "qwen3-coder:30b")]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task HybridSupervisionRunsBothProvidersAndVerifiesEffects(string worker, string supervisor)
  {
    await ConnectFakeCloudAsync("openai", "sk-hybrid-supervision-test");
    var settings = await GetSettingsJsonAsync();
    settings["supervisorModel"] = supervisor;
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await Page.Locator("#open-settings").ClickAsync();
    await Expect(Page.Locator("#supervisor-model option[value='openai::gpt-6-sol']")).ToHaveCountAsync(1);
    await Page.Locator("#cancel-settings").ClickAsync();
    var run = await PrepareAsync(worker, "native");
    var id = (string)run["runId"]!;
    using (var started = await _environment.HttpClient.PostAsJsonAsync($"api/supervision/runs/{id}/start", new { }))
      started.EnsureSuccessStatusCode();
    run = await WaitForTerminalAsync(id);
    Assert.AreEqual("completed", (string?)run["state"], run.ToJsonString());
    var route = run["route"]!;
    Assert.AreEqual(worker, (string?)route["model"]);
    Assert.AreEqual(supervisor, (string?)route["supervisorModel"]);
    Assert.AreEqual(worker.StartsWith("openai::", StringComparison.Ordinal) ? "openai" : "ollama-local", (string?)route["provider"]);
    Assert.AreEqual("hello world today", await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt")));
    Assert.IsTrue(_environment.FakeCloud.Requests.Any(item => item.Method == "POST"));
    Assert.IsTrue(_environment.FakeOllama.Requests.Any());
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task CloudSupervisorUsesNativeWithQwenWorkerAfterRestart()
  {
    const string model = "openai::gpt-6-sol";
    await ConnectFakeCloudAsync("openai", "sk-hybrid-harness-test");
    var settings = await GetSettingsJsonAsync();
    settings["supervisorModel"] = model;
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    var directory = _environment.CreateWorkspaceDirectory("mixed-harness");
    using var created = await _environment.HttpClient.PostAsJsonAsync("api/workspaces", new { name = "Mixed harness", path = directory });
    created.EnsureSuccessStatusCode();
    var workspace = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    using (var history = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspace}/history", new { enabled = true }))
      history.EnsureSuccessStatusCode();
    _environment.FakeCloud.Reset();

    var prepared = await PrepareAsync("qwen3-coder:30b", "qwen-code", resumePolicy: "auto-safe", workspaceId: workspace);
    var runId = (string)prepared["runId"]!;
    var run = await _environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/supervision/runs/{runId}");
    var route = run!["route"]!;
    Assert.AreEqual("qwen-code", (string?)route["harness"]);
    Assert.AreEqual("native", (string?)route["supervisorHarness"]);
    Assert.AreEqual("built-in", (string?)route["supervisorHarnessVersion"]);
    Assert.AreEqual(model, (string?)route["supervisorModel"]);

    await _environment.RestartApplicationAsync();

    var completed = await WaitForTerminalAsync(runId);
    Assert.AreEqual("completed", (string?)completed["state"], completed.ToJsonString());
    Assert.AreEqual("native", (string?)completed["route"]?["supervisorHarness"]);
    Assert.AreEqual("qwen-code", (string?)completed["route"]?["harness"]);
    Assert.AreEqual("hello world today", await File.ReadAllTextAsync(Path.Combine(directory, "hello.txt")));
    Assert.IsTrue(_environment.FakeCloud.Requests.Any(request => request.Method == "POST"
      && request.Body.Contains("SUPERVISION_DECOMPOSE_V1", StringComparison.Ordinal)));
    Assert.IsFalse(_environment.FakeCloud.Requests.Any(request =>
      request.Body.Contains("SUPERVISION_WORKER_V1", StringComparison.Ordinal)));
    var qwenPrompt = await File.ReadAllTextAsync(Path.Combine(_environment.DataDirectory, "qwen-code-runtime", "fake-qwen-prompt.json"));
    StringAssert.Contains(qwenPrompt, "SUPERVISION_WORKER_V1");
  }

  [TestMethod]
  [DataRow("O launcher chegou a ser criado?")]
  [DataRow("Was the launcher created?")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SupervisedLauncherConsultationAnswersInChatWithoutStartingQwenWorker(string prompt)
  {
    await ConnectFakeCloudAsync("openai", "sk-hybrid-consultation-test");
    var settings = await GetSettingsJsonAsync();
    settings["supervisorModel"] = "openai::gpt-6-sol";
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    var workspace = await ActiveWorkspaceIdAsync();
    using (var history = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspace}/history", new { enabled = true }))
      history.EnsureSuccessStatusCode();
    const string launcher = "@echo off\r\npython -m http.server 8000\r\n";
    var path = Path.Combine(_environment.WorkspaceDirectory, "iniciar-jogo.bat");
    await File.WriteAllTextAsync(path, launcher);
    _environment.FakeCloud.Reset();

    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await Page.SelectComposerOptionAsync("#harness-selector", "qwen-code");
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator("#send-strategy-menu [data-send-strategy='supervised']").ClickAsync();
    var streamResponse = Page.WaitForResponseAsync(response => response.Request.Method == "POST"
      && response.Url.EndsWith("/api/chat/stream", StringComparison.Ordinal));
    await SendMessageAsync(prompt);
    var events = ParseSseEvents(await (await streamResponse).TextAsync());
    var saving = events.Where(item => (string?)item["hostFileProgress"]?["action"] == "Saving conversation").ToArray();
    CollectionAssert.AreEqual(new[] { "running", "completed" }, saving.Select(item => (string?)item["hostFileProgress"]?["state"]).ToArray());
    var terminal = events.Single(item => (string?)item["type"] == "response.completed");
    Assert.IsTrue(Array.IndexOf(events, events.Last(item => (string?)item["type"] == "response.delta")) < Array.IndexOf(events, saving[0]));
    Assert.IsTrue(Array.IndexOf(events, saving[1]) < Array.IndexOf(events, terminal));
    var results = _environment.FakeCloud.Requests.Where(request => request.Body.Contains("function_call_output", StringComparison.Ordinal))
      .SelectMany(request => JsonNode.Parse(request.Body)!["input"]!.AsArray())
      .Where(item => (string?)item?["type"] == "function_call_output").ToArray();
    Assert.IsTrue(results.Any(item => ((string?)item?["output"])?.Contains("python -m http.server", StringComparison.Ordinal) == true),
      string.Join("\n", results.Select(item => item!.ToJsonString())));
    var answer = Page.Locator(".message.assistant .assistant-answer").Last;
    await Expect(answer).ToContainTextAsync("Sim, encontrei iniciar-jogo.bat.");
    await Expect(answer).ToContainTextAsync("A abertura do jogo ficou sem teste.");
    await Expect(Page.Locator("#cancel-request")).ToBeHiddenAsync();
    await Expect(Page.Locator("#message-input")).ToBeEnabledAsync();

    var runs = (await _environment.HttpClient.GetFromJsonAsync<JsonObject>("api/supervision/runs"))!["runs"]!.AsArray();
    var run = runs.Single(item => (string?)item?["objective"] == prompt)!;
    Assert.AreEqual("completed", (string?)run["state"]);
    var details = await _environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/supervision/runs/{(string)run["runId"]!}");
    Assert.AreEqual("qwen-code", (string?)details!["route"]?["harness"]);
    Assert.AreEqual("supervisor", (string?)details["runtime"]?["finalAnswerRole"]);
    Assert.HasCount(0, details["runtime"]!["workItems"]!.AsArray());
    using var opened = await _environment.HttpClient.PostAsJsonAsync($"api/sessions/{(string)run["conversationSessionId"]!}/open",
      new { browserSessionId = Guid.NewGuid().ToString("N") });
    opened.EnsureSuccessStatusCode();
    var session = (await opened.Content.ReadFromJsonAsync<JsonObject>())!;
    var savedAnswer = session["messages"]!.AsArray().Single(item => (string?)item?["role"] == "assistant")!;
    StringAssert.Contains((string)savedAnswer["content"]!, "Sim, encontrei iniciar-jogo.bat.");
    var savedTerminal = savedAnswer["timeline"]!.AsArray().Single(item => (string?)item?["type"] == "response.completed")!;
    Assert.AreEqual((bool?)terminal["diagnostic"]?["persisted"], (bool?)savedTerminal["diagnostic"]?["persisted"]);
    Assert.AreEqual(launcher, await File.ReadAllTextAsync(path));
    Assert.IsFalse(File.Exists(Path.Combine(_environment.WorkspaceDirectory, "README.md")));
    Assert.IsFalse(File.Exists(Path.Combine(_environment.DataDirectory, "qwen-code-runtime", "fake-qwen-prompt.json")));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ReadOnlySupervisorDecisionCannotClaimARequestedFileChange()
  {
    await ConnectFakeCloudAsync("openai", "sk-hybrid-consultation-guard-test");
    var settings = await GetSettingsJsonAsync();
    settings["supervisorModel"] = "openai::gpt-6-sol";
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    _environment.FakeCloud.Reset();

    const string objective = "Create hello.txt for read-only decision guard";
    var prepared = await PrepareAsync("qwen3-coder:30b", "qwen-code", objective: objective);
    var id = (string)prepared["runId"]!;
    using var started = await _environment.HttpClient.PostAsync($"api/supervision/runs/{id}/start", null);
    started.EnsureSuccessStatusCode();
    var run = await WaitForTerminalAsync(id);
    Assert.AreEqual("blocked", (string?)run["state"]);
    Assert.AreEqual("supervision-decision-invalid", (string?)run["waitCode"]);
    Assert.IsFalse(File.Exists(Path.Combine(_environment.WorkspaceDirectory, "hello.txt")));
    Assert.IsTrue(_environment.FakeCloud.Requests.Any(request => request.Body.Contains(
      "A read-only answer cannot complete requested workspace changes", StringComparison.Ordinal)));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task BlockedExternalWorkerReportsTheExactWorkspaceEntryToTheSupervisor()
  {
    await ConnectFakeCloudAsync("openai", "sk-hybrid-reparse-test");
    var settings = await GetSettingsJsonAsync();
    settings["supervisorModel"] = "openai::gpt-6-sol";
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    _environment.FakeCloud.Reset();

    const string entry = "Project Space Test Junction";
    var root = _environment.WorkspaceDirectory;
    var link = Path.Combine(root, entry);
    if (OperatingSystem.IsWindows())
    {
      using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
      {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardError = true,
        ArgumentList = { "/c", "mklink", "/J", link, root }
      })!;
      await process.WaitForExitAsync();
      Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
    }
    else Directory.CreateSymbolicLink(link, root);
    try
    {
      var prepared = await PrepareAsync("qwen3-coder:30b", "qwen-code");
      var id = (string)prepared["runId"]!;
      using var started = await _environment.HttpClient.PostAsync($"api/supervision/runs/{id}/start", null);
      started.EnsureSuccessStatusCode();
      var run = await WaitForTerminalAsync(id);
      Assert.AreEqual("blocked", (string?)run["state"]);
      Assert.AreEqual("codex-workspace-reparse-point", (string?)run["waitCode"]);
      var report = (string)run["runtime"]!["finalAnswer"]!;
      StringAssert.Contains(report, entry);
      Assert.IsFalse(report.Contains(link, StringComparison.Ordinal));
      var review = _environment.FakeCloud.Requests.Single(item =>
        item.Body.Contains("SUPERVISION_PARTIAL_REVIEW_V1", StringComparison.Ordinal));
      StringAssert.Contains(review.Body, entry);
    }
    finally
    {
      Directory.Delete(link);
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task HybridSupervisionRejectsIncompatibleWorkerHarnessWithoutInference()
  {
    await ConnectFakeCloudAsync("openai", "sk-hybrid-incompatible-test");
    var settings = await GetSettingsJsonAsync();
    settings["supervisorModel"] = "openai::gpt-6-sol";
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    _environment.FakeCloud.Reset();
    using var result = await _environment.HttpClient.PostAsJsonAsync("api/supervision/runs/prepare", new
    {
      workspaceId = await ActiveWorkspaceIdAsync(),
      objective = "Create the requested file.",
      model = "openai::gpt-6-sol",
      harness = "qwen-code",
      browserSessionId = "incompatible-hybrid",
      approvalPolicy = "auto",
      resumePolicy = "manual"
    });
    Assert.AreEqual(HttpStatusCode.Conflict, result.StatusCode);
    StringAssert.Contains(await result.Content.ReadAsStringAsync(), "supervision-harness-provider-unsupported");
    Assert.HasCount(0, _environment.FakeCloud.Requests);
  }

  [TestMethod]
  [DataRow("qwen3-coder:30b", "openai::gpt-6-sol", false)]
  [DataRow("openai::gpt-6-sol", "qwen3-coder:30b", false)]
  [DataRow("qwen3-coder:30b", "openai::gpt-6-sol", true)]
  [DataRow("openai::gpt-6-sol", "qwen3-coder:30b", true)]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task HybridCheckpointRechecksBothProvidersAfterRestart(string worker, string supervisor, bool removeKey)
  {
    await ConnectFakeCloudAsync("openai", "sk-hybrid-resume-test");
    var settings = await GetSettingsJsonAsync();
    settings["supervisorModel"] = supervisor;
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    var workspace = await ActiveWorkspaceIdAsync();
    using (var enabled = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspace}/history", new { enabled = true }))
      enabled.EnsureSuccessStatusCode();
    var prepared = await PrepareAsync(worker, "native");
    var id = (string)prepared["runId"]!;
    if (removeKey)
    {
      using var removed = await _environment.HttpClient.DeleteAsync("api/cloud-providers/openai/key?confirmed=true");
      removed.EnsureSuccessStatusCode();
    }
    _environment.FakeCloud.Reset();
    _environment.FakeOllama.Reset();
    await _environment.RestartApplicationAsync();
    if (removeKey)
    {
      using var resumed = await _environment.HttpClient.PostAsJsonAsync($"api/supervision/runs/{id}/resume", new
      { browserSessionId = Guid.NewGuid().ToString("N"), history = Array.Empty<object>() });
      Assert.AreEqual(HttpStatusCode.Conflict, resumed.StatusCode, await resumed.Content.ReadAsStringAsync());
      var blocked = JsonNode.Parse(await resumed.Content.ReadAsStringAsync())!;
      Assert.AreEqual("awaiting-user", (string?)blocked["state"], blocked.ToJsonString());
      Assert.AreEqual(worker.StartsWith("openai::", StringComparison.Ordinal)
        ? "The exact Worker model or catalog revision is unavailable or changed."
        : "The exact Supervisor model or catalog revision is unavailable or changed.", (string?)blocked["waitReason"]);
      Assert.HasCount(0, _environment.FakeCloud.Requests);
      Assert.HasCount(0, _environment.FakeOllama.Requests);
      Assert.IsFalse(File.Exists(Path.Combine(_environment.WorkspaceDirectory, "hello.txt")));
    }
    else
    {
      var run = await WaitForTerminalAsync(id);
      Assert.AreEqual("completed", (string?)run["state"], run.ToJsonString());
      Assert.AreEqual(worker, (string?)run["route"]!["model"]);
      Assert.AreEqual(supervisor, (string?)run["route"]!["supervisorModel"]);
      Assert.AreEqual("hello world today", await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt")));
    }
  }

  [TestMethod]
  [DataRow("qwen3-coder:30b", "openai::gpt-6-sol")]
  [DataRow("openai::gpt-6-sol", "qwen3-coder:30b")]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task CodexHybridKeepsSupervisorAndWorkerSessionsSeparate(string worker, string supervisor)
  {
    await ConnectFakeCloudAsync("openai", "sk-codex-hybrid-test");
    var settings = await GetSettingsJsonAsync();
    settings["supervisorModel"] = supervisor;
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    var prepared = await PrepareAsync(worker, "codex", "session isolation fixture: create and verify both isolated artifacts.");
    var id = (string)prepared["runId"]!;
    using (var started = await _environment.HttpClient.PostAsJsonAsync($"api/supervision/runs/{id}/start", new { }))
      started.EnsureSuccessStatusCode();
    var run = await WaitForTerminalAsync(id);
    Assert.AreEqual("completed", (string?)run["state"], run.ToJsonString());
    for (var index = 1; index <= 2; index++)
      Assert.AreEqual("isolated", await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, $"isolation-{index:000}.txt")));
    var sessions = (await File.ReadAllLinesAsync(Path.Combine(_environment.DataDirectory, "codex-runtime", "fake-session-isolation.jsonl")))
      .Select(line => JsonNode.Parse(line)!).ToArray();
    var supervisorIds = sessions.Where(item => (string?)item["phase"] is "decompose" or "verify" or "complete")
      .Select(item => (string)item["sessionId"]!).ToHashSet(StringComparer.Ordinal);
    var workerIds = sessions.Where(item => (string?)item["phase"] == "worker").Select(item => (string)item["sessionId"]!).ToArray();
    Assert.IsTrue(workerIds.All(id => !supervisorIds.Contains(id)));
    Assert.IsTrue(_environment.FakeCloud.Requests.Any(item => item.Path == "/openai/v1/responses"));
  }

  private static async Task<JsonObject> WaitForTerminalAsync(string id)
  {
    var deadline = DateTimeOffset.UtcNow.AddSeconds(35);
    JsonObject run;
    do
    {
      run = (await _environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/supervision/runs/{id}"))!;
      if (run["terminal"]!.GetValue<bool>()) return run;
      await Task.Delay(100);
    } while (DateTimeOffset.UtcNow < deadline);
    using var cancelled = await _environment.HttpClient.PostAsJsonAsync($"api/supervision/runs/{id}/cancel", new { });
    Assert.Fail(run.ToJsonString());
    return run;
  }

  private static async Task<JsonObject> PrepareAsync(string model, string harness,
    string objective = "supervision first pass success create hello.txt with content hello world today",
    string resumePolicy = "manual", string? workspaceId = null)
  {
    using var response = await _environment.HttpClient.PostAsJsonAsync("api/supervision/runs/prepare", new
    {
      workspaceId = workspaceId ?? await ActiveWorkspaceIdAsync(),
      objective,
      model,
      harness,
      browserSessionId = Guid.NewGuid().ToString("N"),
      approvalPolicy = "auto",
      resumePolicy
    });
    Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
    return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
  }
}
