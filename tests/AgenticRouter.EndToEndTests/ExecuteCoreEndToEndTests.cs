using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgenticRouter.Api.Benchmarking;
using AgenticRouter.Api.Execution;
using Microsoft.Playwright;
using Microsoft.Playwright.MSTest;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class ExecuteCoreEndToEndTests : ChatEndToEndTestBase<ExecuteCoreEndToEndTests>
{
  [TestMethod]
  public async Task ExplicitWorkspaceRejectsInvalidTargetsBeforeAdmission()
  {
    await Page.GotoAsync("/");
    var directory = _environment.WorkspaceDirectory;
    var log = Path.Combine(directory, "important.log");
    await File.WriteAllTextAsync(log, "keep this log");
    var baselineCalls = _environment.FakeOllama.AllRequests.Count;
    foreach (var route in new[] { "api/chat/stream", "api/supervision/runs/prepare" })
    {
      foreach (var target in new string?[] { null, " ", Guid.NewGuid().ToString("N") })
      {
        var runId = Guid.NewGuid().ToString("N");
        var request = new JsonObject
        {
          ["message"] = "Create hello.txt containing hello.",
          ["objective"] = "Create hello.txt containing hello.",
          ["model"] = "qwen3-coder:30b",
          ["interactionMode"] = "execute",
          ["harness"] = "native",
          ["chatRunId"] = runId,
          ["clientRunId"] = runId,
          ["browserSessionId"] = "workspace-admission"
        };
        if (target is not null) request["workspaceId"] = target;
        using var rejected = await _environment.HttpClient.PostAsJsonAsync(route, request);
        Assert.AreEqual(string.IsNullOrWhiteSpace(target) ? HttpStatusCode.BadRequest : HttpStatusCode.NotFound, rejected.StatusCode);
        var runRoute = route == "api/chat/stream" ? "api/chat/runs/" : "api/supervision/runs/";
        using var run = await _environment.HttpClient.GetAsync(runRoute + runId);
        Assert.AreEqual(HttpStatusCode.NotFound, run.StatusCode);
      }
    }
    Assert.HasCount(baselineCalls, _environment.FakeOllama.AllRequests);
    Assert.AreEqual("keep this log", await File.ReadAllTextAsync(log));
    Assert.IsFalse(File.Exists(Path.Combine(directory, "hello.txt")));
  }

  [TestMethod]
  public async Task ExplicitWorkspaceExecutesAndUndoesInBWhileARemainsSelected()
  {
    var projectA = await ActiveWorkspaceIdAsync();
    using var validationA = await _environment.HttpClient.PutAsJsonAsync("api/workspace/validation-profile", new
    {
      name = "Only for A",
      source = "user",
      steps = new[] { new { id = "build",
      label = "Build A",
      executable = "dotnet",
        arguments = new[] { "build", "only-in-a.csproj" }, workingDirectory = ".", timeoutSeconds = 30, required = true } }
    });
    validationA.EnsureSuccessStatusCode();
    try
    {
      await AssertExecutionAndUndoStayInProjectBAsync(projectA);
    }
    finally
    {
      using var removed = await _environment.HttpClient.DeleteAsync("api/workspace/validation-profile");
      removed.EnsureSuccessStatusCode();
    }
  }

  private async Task AssertExecutionAndUndoStayInProjectBAsync(string projectA)
  {
    var directoryB = _environment.CreateWorkspaceDirectory("explicit-b");
    using var created = await _environment.HttpClient.PostAsJsonAsync("api/workspaces", new { name = "Project B", path = directoryB });
    created.EnsureSuccessStatusCode();
    var projectB = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    using var enabled = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{projectB}/history", new { enabled = true });
    enabled.EnsureSuccessStatusCode();
    var original = Path.Combine(_environment.WorkspaceDirectory, "hello.txt");
    await File.WriteAllTextAsync(original, "preserve A");
    var sessionId = Guid.NewGuid().ToString("N");
    await Page.GotoAsync("/");
    var stream = await Page.EvaluateAsync<string>("""
      async body => {
        const response = await fetch("/api/chat/stream", {
          method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body)
        });
        return await response.text();
      }
      """, new
    {
      workspaceId = projectB,
      message = "Create hello.txt containing \"hello\".",
      model = "qwen3-coder:30b",
      interactionMode = "execute",
      executionStrategy = "direct",
      harness = "native",
      approvalPolicy = "auto",
      browserSessionId = "workspace-isolation",
      conversationSessionId = sessionId
    });
    var terminal = ParseSseEvents(stream).Last();
    Assert.AreEqual("response.completed", terminal["type"]?.ToString(), terminal.ToString());
    Assert.AreEqual("hello", await File.ReadAllTextAsync(Path.Combine(directoryB, "hello.txt")));
    var id = terminal["executionSession"]!["id"]!.GetValue<string>();
    using var history = await _environment.HttpClient.GetAsync($"api/sessions/{sessionId}?workspaceId={projectB}");
    history.EnsureSuccessStatusCode();
    Assert.AreEqual(projectB, (await history.Content.ReadFromJsonAsync<JsonObject>())!["workspaceId"]?.ToString());
    var aHistory = Path.Combine(_environment.DataDirectory, "workspaces", projectA, "sessions");
    Assert.IsFalse(File.Exists(Path.Combine(aHistory, sessionId + ".json")));
    Assert.IsFalse(File.Exists(Path.Combine(aHistory, sessionId + ".json.gz")));
    using var crossed = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
    {
      workspaceId = projectA,
      conversationSessionId = sessionId,
      message = "Continue",
      model = "qwen3-coder:30b"
    });
    Assert.AreEqual(HttpStatusCode.Conflict, crossed.StatusCode);
    Assert.AreEqual(projectA, await ActiveWorkspaceIdAsync());
    using var validation = await _environment.HttpClient.PostAsJsonAsync($"api/execution-sessions/{id}/validate",
      new { browserSessionId = "workspace-isolation", confirmed = true });
    validation.EnsureSuccessStatusCode();
    var validationResult = await validation.Content.ReadFromJsonAsync<JsonObject>();
    Assert.AreEqual("not-configured", validationResult!["state"]?.ToString(), validationResult.ToString());
    using var undo = await _environment.HttpClient.PostAsJsonAsync($"api/execution-sessions/{id}/undo",
      new { browserSessionId = "workspace-isolation", confirmed = true });
    undo.EnsureSuccessStatusCode();
    Assert.IsFalse(File.Exists(Path.Combine(directoryB, "hello.txt")));
    Assert.AreEqual("preserve A", await File.ReadAllTextAsync(original));
  }

  [TestMethod]
  [DataRow("quero testar os campos, só descreva o relatório", "inspected-no-files-changed")]
  [DataRow("não há perfil de validação; descreva o relatório", "inspected-no-files-changed")]
  [DataRow("do not run tests; inspect the report", "inspected-no-files-changed")]
  [DataRow("rode os testes do projeto", "blocked-validation-not-configured")]
  [DataRow("run the tests", "blocked-validation-not-configured")]
  public async Task MissingValidationProfileIsNeutralUnlessWorkspaceValidationWasExplicitlyRequested(string objective, string expected)
  {
    await File.WriteAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "report-source.txt"), "Project evidence");
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("RELATORIO_PROJETO_VISIVEL_V1 " + objective);
    Assert.AreEqual(expected, await Page.EvaluateAsync<string>("state.history.at(-1).timeline.findLast(e => e.executionSession).executionSession.completionStatus"));
    if (expected == "inspected-no-files-changed")
    {
      await Expect(Page.Locator(".message.assistant").Last).Not.ToContainTextAsync("no validation profile");
      await Expect(Page.Locator(".message.assistant").Last).Not.ToContainTextAsync("Validation: not-run");
    }
    else await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("Workspace validation was explicitly requested");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeExecuteRejectsTheFirstActionUntilTheSpecialistProvidesAnIntroduction()
  {
    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "report-source.txt"),
      "evidência do projeto"
    );
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "MISSING_ACTION_INTRODUCTION_V1 inspect the report source",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "native",
        approvalPolicy = "auto",
        executionStrategy = "direct",
        browserSessionId = "browser-required-execute-introduction"
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    var correctionIndex = Array.FindIndex(events, item =>
      item["type"]!.GetValue<string>() == "action.introduction-required");
    var introductionIndex = Array.FindIndex(events, item =>
      item["type"]!.GetValue<string>() == "response.delta");
    var firstExecutionIndex = Array.FindIndex(events, item =>
      item["type"]!.GetValue<string>() == "action.execution-started");

    Assert.IsGreaterThanOrEqualTo(0, correctionIndex);
    Assert.IsGreaterThanOrEqualTo(0, introductionIndex);
    Assert.IsGreaterThanOrEqualTo(0, firstExecutionIndex);
    Assert.IsLessThan(introductionIndex, correctionIndex);
    Assert.IsLessThan(firstExecutionIndex, introductionIndex);
    Assert.HasCount(
      1,
      events.Where(item =>
        item["type"]!.GetValue<string>() == "action.introduction-required")
        .ToArray()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeExecuteIntroducesWorkBeforeTheFirstActionAndPreservesTheFinalReport()
  {
    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "report-source.txt"),
      "evidência do projeto"
    );
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "RELATORIO_PROJETO_VISIVEL_V1 analise o projeto e me entregue um relatório",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "native",
        approvalPolicy = "auto",
        executionStrategy = "direct",
        browserSessionId = "browser-visible-execute-report"
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    var introductionIndex = Array.FindIndex(events, item =>
      item["type"]!.GetValue<string>() == "response.delta"
      && item["delta"]?.GetValue<string>().Contains(
        "Entendi que você quer uma análise do projeto.",
        StringComparison.Ordinal
      ) == true);
    var firstActionIndex = Array.FindIndex(events, item =>
      item["type"]!.GetValue<string>() is "action.proposed" or "action.execution-started");

    Assert.IsGreaterThanOrEqualTo(0, introductionIndex);
    Assert.IsLessThan(
      firstActionIndex,
      introductionIndex,
      $"Expected the specialist introduction before the first action, but indexes were {introductionIndex} and {firstActionIndex}."
    );
    var completed = events.Single(item =>
      item["type"]!.GetValue<string>() == "response.completed");
    Assert.AreEqual(
      "Relatório do projeto: o arquivo analisado contém evidência de leitura sem alterações.",
      completed["specialistCompletion"]!.GetValue<string>()
    );
    var responseTail = completed["responseTail"]!.GetValue<string>();
    StringAssert.Contains(responseTail, "Relatório do projeto:");
    StringAssert.Contains(responseTail, "Authoritative execution status:");
    StringAssert.Contains(responseTail, "Inspected only; no files were changed.");
    Assert.DoesNotContain(
      "I will execute the requested changes and show only the affected files.",
      string.Concat(events.Select(item => item.ToJsonString()))
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task BrowserShowsTheSpecialistReportAfterReadOnlyExecuteWork()
  {
    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "report-source.txt"),
      "evidência do projeto"
    );
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");

    await SendMessageAsync(
      "RELATORIO_PROJETO_VISIVEL_V1 analise o projeto e me entregue um relatório"
    );

    var answer = Page.Locator(".message.assistant .assistant-answer").Last;
    await Expect(answer).ToContainTextAsync("Relatório do projeto:");
    await Expect(answer).ToContainTextAsync("Authoritative execution status:");
    await Expect(answer).ToContainTextAsync("Inspected only; no files were changed.");
    await Expect(answer).Not.ToContainTextAsync(
      "I will execute the requested changes and show only the affected files."
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeHarnessCreatesUtf8FilesThroughOneHostBatchTool()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");

    await SendMessageAsync("native create host batch files");

    var assistant = Page.Locator(".message.assistant").Last;
    await Expect(assistant.Locator(".activity")).ToHaveAttributeAsync("data-terminal", "true");
    await Expect(assistant).ToContainTextAsync("create_files");
    Assert.AreEqual(
      "<!doctype html><title>Ação nativa</title>\n",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "native-ação.html")
      )
    );
    Assert.AreEqual(
      "/* revisão nativa */\nbody { color: #456; }\n",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "native-estilo.css")
      )
    );
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
        request => request.Messages.Any(
          message => message.Content.Contains(
            "Tool: create_files",
            StringComparison.Ordinal
          ) && message.Content.Contains(
            "\"schemaVersion\":1",
            StringComparison.Ordinal
          )
        )
      )
    );
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeCreateConflictRecoversAfterReadingExistingContents(bool batch)
  {
    var target = Path.Combine(_environment.WorkspaceDirectory, "existing.txt");
    await File.WriteAllTextAsync(target, "preserve this\nbefore\n");
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync($"NATIVE_EXISTING_FILE_RECOVERY edit existing.txt safely {(batch ? "batch" : "single")}");

    var assistant = Page.Locator(".message.assistant").Last;
    await Expect(assistant.Locator(".assistant-answer")).ToContainTextAsync("NATIVE_EXISTING_FILE_RECOVERY_OK");
    Assert.AreEqual("preserve this\nafter\n", await File.ReadAllTextAsync(target));
    Assert.IsFalse(File.Exists(Path.Combine(_environment.WorkspaceDirectory, "unapplied-sibling.txt")));
    var messages = _environment.FakeOllama.Requests.SelectMany(request => request.Messages).ToArray();
    JsonDocument Result(string id)
    {
      var message = messages.Last(item => item.Role == "tool" && item.ToolCallId == id);
      using var envelope = JsonDocument.Parse(message.Content);
      return JsonDocument.Parse(envelope.RootElement.GetProperty("output").GetString()!);
    }

    using var conflict = Result("create");
    Assert.AreEqual("TARGET_CONFLICT", conflict.RootElement.GetProperty("code").GetString());
    Assert.AreEqual("recoverable", conflict.RootElement.GetProperty("outcome").GetString());
    StringAssert.Contains(conflict.RootElement.GetProperty("facts")[0].GetProperty("value").GetString(),
      "Read the existing contents");
    using var deniedWrite = Result("blind-write");
    Assert.AreEqual("FILE_NOT_INSPECTED", deniedWrite.RootElement.GetProperty("code").GetString());
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeDownloadRequiresExplicitApprovalEvenInAutoMode()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");

    await StartMessageAsync("native download approval only");
    var approval = Page.Locator(".action-approval").Last;
    await Expect(approval).ToBeVisibleAsync();
    await Expect(approval).ToContainTextAsync("https://example.com/model.glb");
    await Expect(approval).ToContainTextAsync("assets/model.glb");
    Assert.IsFalse(File.Exists(Path.Combine(_environment.WorkspaceDirectory, "assets", "model.glb")));

    await approval.GetByRole(AriaRole.Button, new() { Name = "Reject" }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
    Assert.IsFalse(File.Exists(Path.Combine(_environment.WorkspaceDirectory, "assets", "model.glb")));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExistingDownloadOffersKeepOrReplaceAndReportsKeptSource()
  {
    var target = Path.Combine(_environment.WorkspaceDirectory, "assets", "model.glb");
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    await File.WriteAllTextAsync(target, "local asset");
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");

    await StartMessageAsync("native download approval only");
    var approval = Page.Locator(".action-approval").Last;
    await Expect(approval).ToBeVisibleAsync();
    await Expect(approval).ToContainTextAsync("already exists");
    var choice = approval.Locator(".download-conflict-row select");
    await Expect(choice).ToHaveValueAsync("keep");
    await Expect(choice.Locator("option")).ToHaveCountAsync(2);
    await approval.GetByRole(AriaRole.Button, new() { Name = "Continue with choices" }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
    Assert.AreEqual("local asset", await File.ReadAllTextAsync(target));
    await Expect(Page.Locator(".message.assistant").Last)
      .ToContainTextAsync("Replacement URL: https://example.com/model.glb");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutonomousExecuteKeepsExistingDownloadAndReportsSourceWithoutApproval()
  {
    var target = Path.Combine(_environment.WorkspaceDirectory, "assets", "model.glb");
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    await File.WriteAllTextAsync(target, "local asset");
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "AUTONOMOUS_EXISTING_DOWNLOAD_V1",
        model = "qwen3-coder:30b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "native",
        approvalPolicy = "ask",
        executionStrategy = "autonomous",
        browserSessionId = $"browser-autonomous-download-{Guid.NewGuid():N}"
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.IsFalse(events.Any(item => item["type"]?.GetValue<string>() == "action.awaiting-approval"));
    Assert.IsTrue(events.Any(item => item["type"]?.GetValue<string>() == "action.download-kept"));
    Assert.AreEqual("local asset", await File.ReadAllTextAsync(target));
    var finalHtml = events.Last(item => item["type"]?.GetValue<string>() == "response.completed")
      ["renderedHtml"]!.GetValue<string>();
    StringAssert.Contains(finalHtml, "Download kept existing: assets\\model.glb");
    StringAssert.Contains(finalHtml, "https://example.com/model.glb");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeBulkDownloadShowsEveryUrlAndDestinationInOneApproval()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");

    await StartMessageAsync("native bulk download approval only");
    var approval = Page.Locator(".action-approval").Last;
    await Expect(approval).ToBeVisibleAsync();
    await Expect(approval).ToContainTextAsync("https://example.com/hero.glb");
    await Expect(approval).ToContainTextAsync("assets/hero.glb");
    await Expect(approval).ToContainTextAsync("https://example.com/npc.glb");
    await Expect(approval).ToContainTextAsync("assets/npc.glb");
    await Expect(Page.Locator(".action-approval")).ToHaveCountAsync(1);
    await approval.GetByRole(AriaRole.Button, new() { Name = "Reject" }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
  }

  [TestMethod]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task GlobalExecuteOutputBudgetTakesPrecedenceOverOptionalFileCreationLimitForEveryModel()
  {
    Assert.IsNull(_environment.BaselineSettings.Execution.FileCreationOutputTokenLimit);
    var baselineYaml = await _environment.HttpClient.GetStringAsync("api/settings/yaml");
    Assert.DoesNotContain("file_creation_output_token_limit", baselineYaml);
    using var invalid = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        Execution = _environment.BaselineSettings.Execution with
        {
          FileCreationOutputTokenLimit = 0
        }
      }
    );
    Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);

    await Page.GotoAsync("/");
    await Page.Locator("#open-settings").ClickAsync();
    await Expect(Page.Locator("#general-file-creation-model")).ToHaveCountAsync(0);
    await Expect(Page.Locator("#runtime-override-file-creation-output")).ToHaveCountAsync(0);
    await Expect(Page.Locator("#file-creation-output-token-limit")).ToHaveValueAsync("");
    await Page.Locator("#file-creation-output-token-limit").FillAsync("12288");
    await Page.Locator("#save-settings").ClickAsync();
    await Expect(Page.Locator("#save-status")).ToHaveTextAsync("Saved");

    var persisted = await _environment.HttpClient
      .GetFromJsonAsync<TestApplicationSettings>("api/settings");
    Assert.AreEqual(12_288, persisted!.Execution.FileCreationOutputTokenLimit);
    var yaml = await _environment.HttpClient.GetStringAsync("api/settings/yaml");
    StringAssert.Contains(yaml, "file_creation_output_token_limit: 12288");

    await Page.Locator("#close-settings").ClickAsync();
    foreach (var model in new[] { "alpha:latest", "qwen3-coder:30b" })
    {
      foreach (var file in new[] { "token-budget-a.txt", "token-budget-b.txt" })
      {
        File.Delete(Path.Combine(_environment.WorkspaceDirectory, file));
      }
      _environment.FakeOllama.Reset();
      await Page.Locator("#model-selector").SelectOptionAsync(model);
      await Page.SelectComposerOptionAsync("#harness-selector", "native");
      await SetExecuteModeAsync("auto");
      await StartMessageAsync("file token budget create files");
      await WaitUntilAsync(
        () => File.Exists(Path.Combine(_environment.WorkspaceDirectory, "token-budget-a.txt")),
        TimeSpan.FromSeconds(20)
      );
      await Page.Locator("#cancel-request").ClickAsync();
      await Expect(Page.Locator(".message.assistant .activity").Last)
        .ToHaveAttributeAsync("data-terminal", "true");
      var plannerRequests = _environment.FakeOllama.Requests.Where(request =>
        request.Messages.Any(message => message.Content.Contains(
          LocalActionPlanner.PlannerMarker,
          StringComparison.Ordinal
        ) || message.Content.Contains(
          ExpertExecutionGuidanceService.GuidanceMarker,
          StringComparison.Ordinal
        ))).ToArray();
      Assert.IsNotEmpty(plannerRequests, "Execute must invoke the selected model's planner.");
      Assert.IsTrue(plannerRequests.All(request =>
        request.PredictTokens == _environment.BaselineSettings.Context.DefaultContextTokens / 2),
        $"{model}: planners={JsonSerializer.Serialize(plannerRequests.Select(request => new { request.Model, request.AvailableTools, request.PredictTokens }))}; all={JsonSerializer.Serialize(_environment.FakeOllama.Requests.Select(request => new { request.Model, request.AvailableTools, request.PredictTokens, Markers = request.Messages.Select(message => message.Content[..Math.Min(message.Content.Length, 80)]).ToArray() }))}");
      Assert.IsTrue(_environment.FakeOllama.Requests.Where(request =>
        request.Messages.Count > 0 && !plannerRequests.Contains(request))
        .All(request => request.PredictTokens == _environment.BaselineSettings.Context.DefaultContextTokens / 2), model);
      Assert.AreEqual("first", await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "token-budget-a.txt")));
      Assert.AreEqual("second", await File.ReadAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "token-budget-b.txt")));

      _environment.FakeOllama.Reset();
      await Page.GetByRole(AriaRole.Button, new() { Name = "Chat", Exact = true }).ClickAsync();
      await SendMessageAsync("ordinary chat output budget");
      Assert.IsNotEmpty(_environment.FakeOllama.Requests);
      Assert.IsTrue(_environment.FakeOllama.Requests.Where(request => request.Messages.Count > 0).All(request =>
        request.PredictTokens == _environment.BaselineSettings.OllamaRuntime.RoleDefaults["primary"].OutputTokenLimit),
        $"Chat must keep its configured output limit: {model}, requests={JsonSerializer.Serialize(_environment.FakeOllama.Requests.Select(request => new { request.Model, request.PredictTokens }))}");
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeCanModifyPreExistingFileWithoutDisturbingUnrelatedUserWork()
  {
    var requested = Path.Combine(_environment.WorkspaceDirectory, "hello.txt");
    var unrelated = Path.Combine(_environment.WorkspaceDirectory, "unrelated-user-work.txt");
    await File.WriteAllTextAsync(requested, "pre-existing requested content");
    await File.WriteAllTextAsync(unrelated, "unrelated user content");

    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute write file");

    Assert.AreEqual("rewritten by agent", await File.ReadAllTextAsync(requested));
    Assert.AreEqual("unrelated user content", await File.ReadAllTextAsync(unrelated));
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexHarnessUsesHostCreateFilesAndPreservesUtf8ProtocolText()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");
    await Page.SelectComposerOptionAsync("#harness-selector", "codex");

    await SendMessageAsync("create host batch files");

    var assistant = Page.Locator(".message.assistant").Last;
    await Expect(assistant.Locator(".assistant-reasoning-body")).ToContainTextAsync("revisão");
    await Expect(assistant.Locator(".assistant-answer")).ToContainTextAsync("Ação concluída");
    await Expect(assistant).ToContainTextAsync("create_files");
    await Expect(
      assistant.Locator("[data-event-type=\"validation-completed\"]")
    ).ToHaveCountAsync(0);
    await Expect(assistant.Locator(".assistant-answer")).Not.ToContainTextAsync("no validation profile");
    var visibleText = await assistant.InnerTextAsync();
    Assert.DoesNotContain("Ã", visibleText);
    Assert.DoesNotContain("ÔÇ", visibleText);
    Assert.AreEqual(
      "<!doctype html><title>Ação</title>\n",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "batch-ação.html")
      )
    );
    Assert.AreEqual(
      "/* revisão */\nbody { color: #123; }\n",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "batch-estilo.css")
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexAutomaticHostValidationDoesNotRequireSpecialistPlanBinding()
  {
    using var profile = await _environment.HttpClient.PutAsJsonAsync("api/workspace/validation-profile", new
    {
      name = "Configured Host validation",
      source = "user",
      steps = new[]
      { new { id = "runtime-check", label = "Runtime check", executable = "dotnet", arguments = new[] { "--version" }, workingDirectory = ".", timeoutSeconds = 10, required = true } }
    });
    profile.EnsureSuccessStatusCode();
    JsonObject[] events;
    try
    {
      events = await ExecuteCodexStreamAsync(
        "codex plan automatic validation",
        "browser-codex-plan-automatic-validation"
      );
    }
    finally
    {
      using var removed = await _environment.HttpClient.DeleteAsync("api/workspace/validation-profile");
      removed.EnsureSuccessStatusCode();
    }

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.IsEmpty(
      events.Where(item => item["type"]!.GetValue<string>() == "error")
    );
    Assert.IsEmpty(
      events.Where(
        item => item["type"]!.GetValue<string>() == "action.input-rejected"
      )
    );
    Assert.HasCount(
      1,
      events.Where(
        item => item["type"]!.GetValue<string>() == "validation-completed"
      )
    );
    StringAssert.Contains(events.Single(item => item["type"]!.GetValue<string>() == "validation-completed")["message"]!.GetValue<string>(), "passed");
    var terminal = events.Single(
      item => item["type"]!.GetValue<string>() == "response.completed"
    );
    var plan = terminal["executionSession"]!["plan"]!.AsObject();
    Assert.AreEqual(1, plan["completedStepCount"]!.GetValue<int>());
    Assert.HasCount(2, plan["steps"]!.AsArray());
    Assert.AreEqual(
      "pending",
      plan["steps"]![1]!["status"]!.GetValue<string>()
    );
    Assert.AreEqual(
      "created before automatic Host validation\n",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "codex-plan-validation.txt"
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexHostAcceptsExpandedPlanBoundaryValues()
  {
    var events = await ExecuteCodexStreamAsync(
      "codex expanded plan limits",
      "browser-codex-expanded-plan-limits"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.IsEmpty(events.Where(item => item["type"]!.GetValue<string>() == "error"));
    var terminal = events.Single(
      item => item["type"]!.GetValue<string>() == "response.completed"
    );
    var plan = terminal["executionSession"]!["plan"]!.AsObject();
    Assert.AreEqual(500, plan["objective"]!.GetValue<string>().Length);
    Assert.HasCount(20, plan["steps"]!.AsArray());
    Assert.AreEqual(
      160,
      plan["steps"]![0]!["title"]!.GetValue<string>().Length
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ReasoningDeltasDoNotExhaustIncidentTraceBeforeCompletion()
  {
    var settings = await GetSettingsJsonAsync();
    settings["incidents"]!["maximumEventsPerTrace"] = 100;
    settings["incidents"]!["browserMaximumEvents"] = 100;
    using (var saved = await PutSettingsJsonAsync(settings))
    {
      saved.EnsureSuccessStatusCode();
    }

    var events = await ExecuteCodexStreamAsync(
      "codex incident reasoning flood",
      "browser-codex-incident-reasoning-flood"
    );
    var terminal = events.Single(IsTerminalStreamEvent);
    Assert.AreEqual(
      "response.completed",
      terminal["type"]!.GetValue<string>()
    );
    var requestId = terminal["requestId"]!.GetValue<string>();
    var records = Directory.GetFiles(
      Path.Combine(_environment.DataDirectory, "incidents"),
      "*.jsonl"
    ).SelectMany(File.ReadLines)
      .Select(line => JsonNode.Parse(line)!.AsObject())
      .Where(
        item => string.Equals(
          item["requestId"]?.GetValue<string>(),
          requestId,
          StringComparison.Ordinal
        )
      )
      .ToArray();

    Assert.IsNotEmpty(records);
    Assert.IsGreaterThanOrEqualTo(99, records.Length);
    Assert.IsLessThanOrEqualTo(100, records.Length);
    Assert.IsFalse(
      records.Any(
        item => item["stage"]?.GetValue<string>() == "reasoning.delta"
      )
    );
    Assert.HasCount(
      1,
      records.Where(
        item => item["code"]?.GetValue<string>() == "response.completed"
          && item["completed"]?.GetValue<bool>() == true
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task PresentationDeltasAreCoalescedAndControlBypassesTheBatch()
  {
    using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat/stream")
    {
      Content = JsonContent.Create(new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "codex presentation control bypass codex incident reasoning flood",
        model = "alpha:latest",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "codex",
        approvalPolicy = "auto",
        executionStrategy = "direct",
        browserSessionId = "browser-presentation-batching"
      })
    };
    using var response = await _environment.HttpClient.SendAsync(
      request,
      HttpCompletionOption.ResponseHeadersRead
    );
    response.EnsureSuccessStatusCode();
    await using var stream = await response.Content.ReadAsStreamAsync();
    using var reader = new StreamReader(stream);
    var events = new List<JsonObject>();
    var timer = Stopwatch.StartNew();
    long? actionReceivedAt = null;
    while (await reader.ReadLineAsync() is { } line)
    {
      if (!line.StartsWith("data: ", StringComparison.Ordinal))
      {
        continue;
      }
      var streamEvent = JsonNode.Parse(line[6..])!.AsObject();
      events.Add(streamEvent);
      if (streamEvent["type"]!.GetValue<string>() == "action.started")
      {
        actionReceivedAt ??= timer.ElapsedMilliseconds;
      }
    }

    var completedAt = timer.ElapsedMilliseconds;
    var flood = events.Where(item =>
      item["type"]!.GetValue<string>() == "reasoning.delta"
      && item["contentBlockId"]?.GetValue<string>()?.StartsWith(
        "reason-flood-",
        StringComparison.Ordinal
      ) == true
    ).ToArray();
    Assert.IsNotNull(actionReceivedAt);
    Assert.IsGreaterThanOrEqualTo(
      250,
      completedAt - actionReceivedAt.Value,
      "The tool-start control event must be flushed while the harness turn is still running."
    );
    Assert.IsLessThan(150, flood.Length);
    Assert.AreEqual(150, string.Concat(flood.Select(item =>
      item["reasoningDelta"]!.GetValue<string>()
    )).Length);
    Assert.IsLessThan(
      events.FindIndex(item => item["type"]!.GetValue<string>() == "response.completed"),
      events.FindIndex(item => item["type"]!.GetValue<string>() == "action.started")
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ProjectAwarenessCacheHonorsReuseForcedRefreshAndInvalidation()
  {
    var outputStart = _environment.ApiOutput.Length;
    using (var first = await _environment.HttpClient.GetAsync("api/workspace/project-profile"))
    {
      first.EnsureSuccessStatusCode();
    }
    using (var cached = await _environment.HttpClient.GetAsync("api/workspace/project-profile"))
    {
      cached.EnsureSuccessStatusCode();
    }
    await WaitUntilAsync(
      () => _environment.ApiOutput[outputStart..].Contains(
        "Project awareness cache hit",
        StringComparison.Ordinal
      ),
      TimeSpan.FromSeconds(5)
    );

    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "CacheRefresh.csproj"),
      "<Project Sdk=\"Microsoft.NET.Sdk\" />"
    );
    using (var refreshed = await _environment.HttpClient.PostAsync(
      "api/workspace/project-profile/refresh",
      null
    ))
    {
      refreshed.EnsureSuccessStatusCode();
      var profile = JsonNode.Parse(await refreshed.Content.ReadAsStringAsync())!.AsObject();
      CollectionAssert.Contains(
        profile["projectTypes"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray(),
        "dotnet"
      );
    }

    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "package.json"),
      "{}"
    );
    JsonObject? invalidated = null;
    await WaitUntilAsync(
      async () =>
      {
        using var response = await _environment.HttpClient.GetAsync(
          "api/workspace/project-profile"
        );
        response.EnsureSuccessStatusCode();
        invalidated = JsonNode.Parse(
          await response.Content.ReadAsStringAsync()
        )!.AsObject();
        return invalidated["projectTypes"]!.AsArray().Any(item =>
          item!.GetValue<string>() == "node"
        );
      },
      TimeSpan.FromSeconds(5)
    );
    Assert.IsNotNull(invalidated);
    StringAssert.Contains(
      _environment.ApiOutput[outputStart..],
      "Project awareness cache forced refresh"
    );
    StringAssert.Contains(
      _environment.ApiOutput[outputStart..],
      "Project awareness cache rebuilt"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeHarnessRemainsDefaultAndDoesNotStartCodex()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");
    await Expect(Page.Locator("#harness-selector")).ToHaveValueAsync("native");

    await SendMessageAsync("execute create file");

    await Expect(
      Page.Locator(".message.assistant [data-event-type=\"harness.codex-selected\"]")
    ).ToHaveCountAsync(0);
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(request => request.Model == "alpha:latest")
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexHarnessCancellationInterruptsTheActiveTurn()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");
    await Page.SelectComposerOptionAsync("#harness-selector", "codex");

    await StartMessageAsync("long codex turn");
    await Expect(
      Page.Locator(".message.assistant .assistant-reasoning-body").Last
    ).ToContainTextAsync("Inspecting");
    await Page.Locator("#cancel-request").ClickAsync();
    await Expect(Page.Locator("#send-button-label")).ToHaveTextAsync("Send");
    await Expect(
      Page.Locator(".message.assistant .activity").Last
    ).ToHaveAttributeAsync("data-terminal", "true");
    await Expect(
      Page.Locator(".message.assistant .assistant-answer").Last
    ).Not.ToContainTextAsync("Codex streamed");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexHarnessAutoExecutesRequestedDeletionWithoutDuplicateApproval()
  {
    var target = Path.Combine(
      _environment.WorkspaceDirectory,
      "codex-delete.txt"
    );
    var unrelated = Path.Combine(
      _environment.WorkspaceDirectory,
      "codex-delete-unrelated.txt"
    );
    await File.WriteAllTextAsync(target, "delete me");
    await File.WriteAllTextAsync(unrelated, "preserve me");
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");
    await Page.SelectComposerOptionAsync("#harness-selector", "codex");

    await SendMessageAsync("delete codex file");
    await Expect(Page.GetByRole(AriaRole.Region, new() { Name = "Host completion summary", Exact = true }))
      .ToContainTextAsync("Deleted: codex-delete.txt");
    await Expect(Page.GetByRole(AriaRole.Region, new() { Name = "Host completion summary", Exact = true }))
      .Not.ToContainTextAsync("codex-delete-unrelated.txt");
    await Expect(Page.Locator(".action-approval")).ToHaveCountAsync(0);
    Assert.IsFalse(File.Exists(target));
    Assert.AreEqual("preserve me", await File.ReadAllTextAsync(unrelated));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexHarnessAskWaitsBeforeRequestedDeletion()
  {
    var target = Path.Combine(_environment.WorkspaceDirectory, "codex-delete.txt");
    await File.WriteAllTextAsync(target, "delete me");
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("ask");
    await Page.SelectComposerOptionAsync("#harness-selector", "codex");

    await StartMessageAsync("delete codex file");
    var approval = Page.Locator(".action-approval").Last;
    await Expect(approval).ToBeVisibleAsync();
    Assert.IsTrue(File.Exists(target));
    await approval.GetByRole(AriaRole.Button, new() { Name = "Approve" }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
    Assert.IsFalse(File.Exists(target));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexHarnessUsesOneEditableHostApprovalForBatchDeletion()
  {
    var first = Path.Combine(_environment.WorkspaceDirectory, "batch-delete-a.txt");
    var second = Path.Combine(_environment.WorkspaceDirectory, "batch-delete-b.txt");
    await File.WriteAllTextAsync(first, "primeiro");
    await File.WriteAllTextAsync(second, "segundo");
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("ask");
    await Page.SelectComposerOptionAsync("#harness-selector", "codex");

    await StartMessageAsync("delete host batch files");
    var approval = Page.Locator(".action-approval").Last;
    await Expect(approval).ToBeVisibleAsync();
    await Expect(approval).ToContainTextAsync("delete_paths");
    var editor = approval.GetByRole(
      AriaRole.Textbox,
      new() { Name = "Edit delete_paths command" }
    );
    await Expect(editor).ToHaveValueAsync("batch-delete-a.txt\nbatch-delete-b.txt");
    Assert.IsTrue(File.Exists(first));
    Assert.IsTrue(File.Exists(second));

    await approval.GetByRole(AriaRole.Button, new() { Name = "Approve" }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
    Assert.IsFalse(File.Exists(first));
    Assert.IsFalse(File.Exists(second));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task MissingCodexFailsClearlyWhileNativeRemainsAvailable()
  {
    var missing = Path.Combine(
      _environment.DataDirectory,
      "missing-codex.exe"
    );
    await _environment.SetCodexExecutableAndRestartAsync(missing);

    try
    {
      await Page.GotoAsync("/");
      await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
      await SetExecuteModeAsync("auto");
      var selector = Page.Locator("#harness-selector");
      var unavailable = selector.Locator("option[value=\"codex\"]");
      Assert.IsTrue(
        await unavailable.EvaluateAsync<bool>("option => option.disabled")
      );
      await Expect(unavailable).ToContainTextAsync("Unavailable");
      await Expect(unavailable).ToHaveAttributeAsync(
        "title",
        new Regex("Codex executable was not found")
      );
      await Expect(selector).ToHaveValueAsync("native");

      var failed = await ExecuteCodexStreamAsync(
        "create codex file",
        "browser-missing-codex"
      );
      var terminal = failed.Single(item => IsTerminalStreamEvent(item));
      Assert.AreEqual("error", terminal["type"]!.GetValue<string>());
      Assert.AreEqual(
        "codex-executable-not-found",
        terminal["error"]!["code"]!.GetValue<string>()
      );

      await SendMessageAsync("execute create file");
      Assert.IsTrue(
        File.Exists(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"))
      );
    }
    finally
    {
      await _environment.SetCodexExecutableAndRestartAsync(
        _environment.FakeCodexExecutablePath
      );
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexHarnessChildFailureProducesExactlyOneTerminalEvent()
  {
    var events = await ExecuteCodexStreamAsync(
      "crash codex child",
      "browser-codex-child-crash"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.HasCount(
      1,
      events.Where(
        item => item["type"]!.GetValue<string>()
          == "harness.codex-automatic-continuation-started"
      )
    );
    var error = events.Single(item => item["type"]!.GetValue<string>() == "error");
    Assert.AreEqual(
      "codex-app-server-exited",
      error["error"]!["code"]!.GetValue<string>()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexHarnessMalformedEventFailsOnceAndUnexpectedPayloadIsPreserved()
  {
    var malformed = await ExecuteCodexStreamAsync(
      "malformed codex event",
      "browser-codex-malformed"
    );
    Assert.HasCount(1, malformed.Where(IsTerminalStreamEvent));
    Assert.AreEqual(
      "codex-protocol-json",
      malformed.Single(item => item["type"]!.GetValue<string>() == "error")
        ["error"]!["code"]!.GetValue<string>()
    );

    var unexpected = await ExecuteCodexStreamAsync(
      "unexpected codex event",
      "browser-codex-unexpected"
    );
    Assert.HasCount(1, unexpected.Where(IsTerminalStreamEvent));
    Assert.IsGreaterThanOrEqualTo(
      1,
      unexpected.Count(
        item => item["type"]!.GetValue<string>()
          == "harness.codex-native-event-preserved"
      ),
      "The future Codex event must be preserved even when other native diagnostics are present."
    );
    Assert.HasCount(
      1,
      unexpected.Where(
        item => item["type"]!.GetValue<string>() == "response.completed"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexRecoveredDiagnosticAndWarningRemainNonTerminal()
  {
    var events = await ExecuteCodexStreamAsync(
      "recovered codex diagnostic",
      "browser-codex-recovered-diagnostic"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.HasCount(
      1,
      events.Where(
        item => item["type"]!.GetValue<string>() == "harness.codex-warning"
      )
    );
    Assert.HasCount(
      1,
      events.Where(
        item => item["type"]!.GetValue<string>() == "harness.codex-error-recovered"
      )
    );
    Assert.HasCount(
      1,
      events.Where(
        item => item["type"]!.GetValue<string>() == "response.completed"
      )
    );
    Assert.IsEmpty(events.Where(item => item["type"]!.GetValue<string>() == "error"));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexIdleTurnShowsTwoWarningsAndKeepsInvestigationAfterStop()
  {
    var settings = await GetSettingsJsonAsync();
    settings["runtime"]!["generationTimeoutSeconds"] = 1;
    using (var saved = await PutSettingsJsonAsync(settings))
    {
      saved.EnsureSuccessStatusCode();
    }

    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SetExecuteModeAsync("auto");
    await Page.SelectComposerOptionAsync("#harness-selector", HarnessIds.Codex);
    await StartMessageAsync("codex host idle timeout");

    var warning = Page.Locator(
      "[data-event-type=\"request.slow-warning\"]"
    );
    await Expect(warning).ToContainTextAsync("Last meaningful Host activity");
    var critical = Page.Locator(
      "[data-event-type=\"request.slow-critical\"]"
    );
    await Expect(critical).ToContainTextAsync("Consider Stop");
    await Expect(Page.Locator(".request-slow-alert")).ToHaveClassAsync(
      new Regex("(^|\\s)slow-critical(\\s|$)")
    );
    await Expect(Page.Locator("[data-event-type=\"error\"]")).ToHaveCountAsync(0);
    await Expect(
      Page.Locator("[data-event-type=\"harness.codex-automatic-continuation-started\"]")
    ).ToHaveCountAsync(0);

    await Page.Locator("#cancel-request").ClickAsync();
    await Expect(Page.Locator("#send-button-label")).ToHaveTextAsync("Send");
    var investigate = Page.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Ask Agentic Router to analyze this sanitized Host trace",
        Exact = true
      }
    );
    await Expect(investigate).ToBeVisibleAsync();
    await Expect(investigate).ToHaveClassAsync(
      new Regex("(^|\\s)trace-diagnostic-investigate(\\s|$)")
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexNativeSseIdleFailureContinuesWithActualCauseAndHostState()
  {
    var events = await ExecuteCodexStreamAsync(
      "codex native idle failure",
      "browser-codex-native-idle-failure"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.IsEmpty(events.Where(item => item["type"]!.GetValue<string>() == "error"));
    Assert.HasCount(
      1,
      events.Where(
        item => item["type"]!.GetValue<string>()
          == "harness.codex-automatic-continuation-started"
      )
    );
    var terminal = events.Single(
      item => item["type"]!.GetValue<string>() == "response.completed"
    );
    var plan = terminal["executionSession"]!["plan"]!.AsObject();
    Assert.AreEqual(2, plan["completedStepCount"]!.GetValue<int>());
    Assert.HasCount(2, plan["steps"]!.AsArray());
    Assert.IsTrue(
      File.Exists(
        Path.Combine(_environment.WorkspaceDirectory, "codex-transient-step-1.txt")
      )
    );
    Assert.IsTrue(
      File.Exists(
        Path.Combine(_environment.WorkspaceDirectory, "codex-transient-step-2.txt")
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexProviderDisconnectContinuesOnceWithTypedCause()
  {
    var events = await ExecuteCodexStreamAsync(
      "codex provider disconnected",
      "browser-codex-provider-disconnected"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.IsEmpty(events.Where(item => item["type"]!.GetValue<string>() == "error"));
    var recovery = events.Single(
      item => item["type"]!.GetValue<string>()
        == "harness.codex-automatic-continuation-started"
    );
    StringAssert.Contains(
      recovery["message"]!.GetValue<string>(),
      "codex-provider-stream-disconnected"
    );
    StringAssert.Contains(
      recovery["message"]!.GetValue<string>(),
      "connection reset by peer"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexAppServerExitRestartsAndContinuesTheExistingThread()
  {
    var events = await ExecuteCodexStreamAsync(
      "codex app server exit recovery",
      "browser-codex-app-server-exit-recovery"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.IsEmpty(events.Where(item => item["type"]!.GetValue<string>() == "error"));
    var recovery = events.Single(
      item => item["type"]!.GetValue<string>()
        == "harness.codex-automatic-continuation-started"
    );
    StringAssert.Contains(
      recovery["message"]!.GetValue<string>(),
      "codex-app-server-exited"
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "response.completed")
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexAutomaticContinuationIsBoundedToOneAttempt()
  {
    var events = await ExecuteCodexStreamAsync(
      "codex persistent idle failure",
      "browser-codex-persistent-idle-failure"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.HasCount(
      1,
      events.Where(
        item => item["type"]!.GetValue<string>()
          == "harness.codex-automatic-continuation-started"
      )
    );
    var error = events.Single(item => item["type"]!.GetValue<string>() == "error");
    Assert.AreEqual(
      HostActionCodes.HarnessStall,
      error["error"]!["code"]!.GetValue<string>()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexPostTurnObservationRetriesOneTransientFileLock()
  {
    var events = await ExecuteCodexStreamAsync(
      "codex transient observation lock",
      "browser-codex-transient-observation-lock"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.IsEmpty(events.Where(item => item["type"]!.GetValue<string>() == "error"));
    Assert.HasCount(
      1,
      events.Where(
        item => item["type"]!.GetValue<string>() == "harness.codex-effects-observed"
      )
    );
    Assert.AreEqual(
      "completed before the transient observation lock\n",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "codex-transient-observation.txt"
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexPreservesAbsoluteNestedWindowsWorkspacePathWithSpaces()
  {
    var workspace = _environment.CreateWorkspaceDirectory(
      Path.Combine("Codex workspace with spaces", "nested project")
    );
    using var created = await _environment.HttpClient.PostAsJsonAsync(
      "api/workspaces",
      new
      {
        name = "Codex path test",
        path = workspace
      }
    );
    created.EnsureSuccessStatusCode();
    using var createdDocument = JsonDocument.Parse(
      await created.Content.ReadAsStringAsync()
    );
    var workspaceId = createdDocument.RootElement.GetProperty("id").GetString()!;
    using var activated = await _environment.HttpClient.PostAsync(
      $"api/workspaces/{workspaceId}/activate",
      null
    );
    activated.EnsureSuccessStatusCode();

    var events = await ExecuteCodexStreamAsync(
      "create codex file",
      "browser-codex-path-with-spaces"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "response.completed")
    );
    Assert.IsTrue(Path.IsPathFullyQualified(workspace));
    Assert.IsTrue(File.Exists(Path.Combine(workspace, "codex-created.txt")));
    using var threadRequest = JsonDocument.Parse(
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.DataDirectory,
          "codex-runtime",
          "fake-app-server-thread-request.json"
        )
      )
    );
    Assert.AreEqual(
      workspace,
      threadRequest.RootElement.GetProperty("cwd").GetString()
    );
    Assert.AreEqual(
      "alpha:latest",
      threadRequest.RootElement.GetProperty("model").GetString()
    );
    Assert.AreEqual(
      "ollama",
      threadRequest.RootElement.GetProperty("provider").GetString()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CodexHarnessRejectsUnsupportedProviderWithoutFallback()
  {
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "do not run this cloud request",
        model = "groq::openai/gpt-oss-120b",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "codex",
        approvalPolicy = "auto",
        browserSessionId = "browser-codex-cloud-rejected"
      }
    );
    response.EnsureSuccessStatusCode();
    var stream = await response.Content.ReadAsStringAsync();
    StringAssert.Contains(stream, "codex-provider-unsupported");
    StringAssert.Contains(stream, "does not support the selected provider");
    Assert.DoesNotContain("harness.codex-selected", stream);
    Assert.DoesNotContain("cloud.local-fallback", stream);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SavesRoutingSettingsWithoutLoadingLegacyResidentModels()
  {
    await Page.GotoAsync(
      "/"
    );
    await OpenSettingsAsync();
    await Page.Locator(
      "[data-settings-target=\"models-routing\"]"
    ).ClickAsync();
    await Page.Locator(
      "[data-intention=\"documentation\"] .intention-prompt"
    ).FillAsync(
      "Persisted documentation prompt."
    );
    await Page.Locator(
      "[data-settings-target=\"harnesses\"]"
    ).ClickAsync();
    await Page.Locator(
      "#provider-context-tokens"
    ).FillAsync(
      "49152"
    );
    await Page.Locator(
      "#generation-timeout-seconds"
    ).FillAsync(
      "240"
    );
    await Page.Locator(
      "[data-settings-target=\"execution\"]"
    ).ClickAsync();
    await Page.Locator(
      "#max-tool-output-tokens"
    ).FillAsync(
      "1536"
    );
    await Page.Locator(
      "#save-settings"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#save-status"
      )
    ).ToHaveTextAsync("Saved");
    await Expect(
      Page.Locator(
        "#settings-dialog"
      )
    ).ToBeVisibleAsync();
    await Page.Locator("#cancel-settings").ClickAsync();
    await Expect(Page.Locator("#settings-dialog")).ToBeHiddenAsync();

    using var savedDocument = JsonDocument.Parse(
      await File.ReadAllTextAsync(
        _environment.SettingsPath
      )
    );
    Assert.AreEqual(
      "none",
      savedDocument.RootElement.GetProperty(
        "routerModel"
      ).GetString()
    );
    Assert.AreEqual(
      "none",
      savedDocument.RootElement.GetProperty(
        "actionModel"
      ).GetString()
    );
    Assert.AreEqual(
      "Persisted documentation prompt.",
      savedDocument.RootElement
        .GetProperty(
          "intentions"
        )
        .GetProperty(
          "documentation"
        )
        .GetProperty(
          "systemPrompt"
        )
        .GetString()
    );
    Assert.AreEqual(
      49_152,
      savedDocument.RootElement
        .GetProperty(
          "context"
        )
        .GetProperty(
          "providerContextTokens"
        )
        .GetInt32()
    );
    Assert.AreEqual(
      240,
      savedDocument.RootElement
        .GetProperty(
          "runtime"
        )
        .GetProperty(
          "generationTimeoutSeconds"
        )
        .GetInt32()
    );
    Assert.AreEqual(
      1_536,
      savedDocument.RootElement
        .GetProperty(
          "execution"
        )
        .GetProperty(
          "maxToolOutputTokens"
        )
        .GetInt32()
    );
    Assert.AreEqual(
      10,
      savedDocument.RootElement
        .GetProperty(
          "execution"
        )
        .GetProperty(
          "maxRecoveryAttemptsPerTurn"
        )
        .GetInt32()
    );

    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Messages.Count == 0
          && request.KeepAlive == -1
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SettingsUseViewportNavigationDirtyProtectionAndResponsiveFocus()
  {
    await Page.SetViewportSizeAsync(
      1280,
      800
    );
    await Page.GotoAsync(
      "/"
    );
    await OpenSettingsAsync();
    var bounds = await Page.Locator(
      "#settings-dialog"
    ).BoundingBoxAsync();
    Assert.IsNotNull(
      bounds
    );
    Assert.IsGreaterThan(
      0.93 * 1280,
      bounds.Width
    );
    Assert.IsLessThan(
      0.97 * 1280,
      bounds.Width
    );
    Assert.IsGreaterThan(
      0.93 * 800,
      bounds.Height
    );
    Assert.IsLessThanOrEqualTo(
      0.96 * 800,
      bounds.Height
    );
    await Expect(
      Page.Locator(
        "#settings-navigation"
      )
    ).ToBeVisibleAsync();
    await Expect(
      Page.Locator(
        ".settings-responsive-navigation"
      )
    ).ToBeHiddenAsync();
    Assert.IsGreaterThanOrEqualTo(
      8,
      await Page.Locator(
        "#settings-dialog .information-button"
      ).CountAsync()
    );
    await Expect(
      Page.Locator(
        "#runtime-shared-model-warnings .runtime-shared-warning"
      )
    ).Not.ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "#settings-dialog .settings-note"
      )
    ).ToHaveCountAsync(
      0
    );
    var navigationTop = await Page.Locator(
      "#settings-navigation"
    ).EvaluateAsync<double>(
      "element => element.getBoundingClientRect().top"
    );
    var settingsFooter = Page.Locator(
      "#settings-dialog .dialog-footer"
    );
    var settingsFooterTop = await settingsFooter.EvaluateAsync<double>(
      "element => element.getBoundingClientRect().top"
    );
    await Page.Locator(
      "#settings-content"
    ).EvaluateAsync(
      "element => element.scrollTop = element.scrollHeight"
    );
    Assert.AreEqual(
      navigationTop,
      await Page.Locator(
        "#settings-navigation"
      ).EvaluateAsync<double>(
        "element => element.getBoundingClientRect().top"
      ),
      1
    );
    Assert.AreEqual(
      settingsFooterTop,
      await settingsFooter.EvaluateAsync<double>(
        "element => element.getBoundingClientRect().top"
      ),
      1
    );
    Assert.AreEqual(
      await Page.Locator(
        "#settings-dialog"
      ).EvaluateAsync<double>(
        "element => element.getBoundingClientRect().bottom"
      ),
      await settingsFooter.EvaluateAsync<double>(
        "element => element.getBoundingClientRect().bottom"
      ),
      1
    );
    await Page.Locator(
      "[data-settings-target=\"workspaces\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "[data-settings-target=\"workspaces\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-current",
      "page"
    );
    await Expect(
      Page.Locator(
        "#settings-git-summary"
      )
    ).ToContainTextAsync(
      "not initialized"
    );

    await Page.Locator(
      "[data-settings-target=\"harnesses\"]"
    ).ClickAsync();
    await Page.Locator(
      "#provider-context-tokens"
    ).FillAsync(
      "1024"
    );
    await Expect(
      Page.Locator(
        "#settings-dirty"
      )
    ).ToHaveTextAsync(
      "Unsaved changes"
    );
    await Expect(
      Page.Locator(
        "#save-settings"
      )
    ).ToBeEnabledAsync();
    await Page.Locator(
      "#save-settings"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#settings-errors[role=\"alert\"]"
      )
    ).ToBeVisibleAsync();
    await Expect(Page.Locator("#settings-errors")).ToContainTextAsync(
      "Default context tokens must not exceed the provider context limit.");
    await Expect(Page.Locator("#settings-dirty")).ToHaveTextAsync("Unsaved changes");
    var persistedSettings = await _environment.HttpClient.GetFromJsonAsync<TestApplicationSettings>("api/settings", TestJson.Options);
    Assert.IsNotNull(persistedSettings);
    Assert.AreEqual(_environment.BaselineSettings.Context, persistedSettings.Context,
      "A rejected Save must not persist any of the invalid context values.");
    await Expect(
      Page.Locator(
        "#default-context-tokens"
      )
    ).ToHaveAttributeAsync(
      "aria-invalid",
      "true"
    );
    await Expect(
      Page.Locator(
        "#settings-dialog"
      )
    ).ToHaveAttributeAsync(
      "data-section",
      "harnesses"
    );

    await Page.Keyboard.PressAsync(
      "Escape"
    );
    await Page.Locator("#app-modal-cancel").ClickAsync();
    await Expect(
      Page.Locator(
        "#settings-dialog"
      )
    ).ToBeVisibleAsync();

    await Page.Keyboard.PressAsync(
      "Escape"
    );
    await ConfirmAppModalAsync();
    await Expect(
      Page.Locator(
        "#settings-dialog"
      )
    ).ToBeHiddenAsync();
    await Expect(
      Page.Locator(
        "#open-settings"
      )
    ).ToBeFocusedAsync();

    await Page.SetViewportSizeAsync(
      700,
      720
    );
    await OpenSettingsAsync();
    await Expect(
      Page.Locator(
        "#settings-navigation"
      )
    ).ToBeHiddenAsync();
    await Expect(
      Page.Locator(
        ".settings-responsive-navigation"
      )
    ).ToBeVisibleAsync();
    Assert.IsTrue(
      await Page.EvaluateAsync<bool>(
        "document.documentElement.scrollWidth <= document.documentElement.clientWidth"
      )
    );
    await Page.Locator(
      "#settings-section-select"
    ).SelectOptionAsync(
      "workspaces"
    );
    await Expect(
      Page.Locator(
        "#settings-dialog"
      )
    ).ToHaveAttributeAsync(
      "data-section",
      "workspaces"
    );
    Assert.IsTrue(
      await Page.EvaluateAsync<bool>(
        "document.querySelector('#settings-dialog').contains(document.activeElement)"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SettingsSectionsAndAdvancedSubsectionsRemainExclusiveAndScrollIndependent()
  {
    await Page.GotoAsync("/");
    await OpenSettingsAsync();

    var sectionTargets = new[]
    {
      ("general", new[] {"settings-general", "settings-ollama", "settings-strata", "settings-seppia", "settings-model-test"}),
      ("models-routing", new[] {"settings-models", "settings-coordinator"}),
      ("inference", new[] {"settings-inference"}),
      ("providers", new[] {"settings-cloud-providers"}),
      ("local-resources", new[] {"settings-setup"}),
      ("harnesses", new[] {"settings-runtime"}),
      ("ollama-context", new[] {"settings-ollama-context"}),
      ("execution", new[] {"settings-execution"}),
      ("workspaces", new[] {"settings-workspaces", "settings-git", "settings-validation"}),
      ("advanced", new[] {"settings-advanced"})
    };

    async Task<string[]> GetActiveSectionIds()
    {
      return await Page.EvaluateAsync<string[]>(
        "() => Array.from(document.querySelectorAll('.settings-section.active')).map((section) => section.id)"
      );
    }

    async Task ClickSectionWithoutPageJumpAsync(string target)
    {
      await Page.EvaluateAsync(
        "() => window.scrollTo(0, 180)"
      );
      var scrollBefore = await Page.EvaluateAsync<double>(
        "() => window.scrollY"
      );
      await Page.Locator(
        $"[data-settings-target=\"{target}\"]"
      ).ClickAsync();
      var scrollAfter = await Page.EvaluateAsync<double>(
        "() => window.scrollY"
      );
      Assert.AreEqual(
        scrollBefore,
        scrollAfter
      );
    }

    foreach (var (target, expectedSections) in sectionTargets)
    {
      await ClickSectionWithoutPageJumpAsync(target);
      await Expect(
        Page.Locator(
          "#settings-dialog"
        )
      ).ToHaveAttributeAsync(
        "data-section",
        target
      );

      var activeSections = await GetActiveSectionIds();
      if (target == "general")
      {
        CollectionAssert.AreEqual(expectedSections, activeSections);
        await Expect(Page.Locator("#settings-model-test #model-test-selector")).ToBeVisibleAsync();
      }
      Array.Sort(activeSections);
      Array.Sort(expectedSections);
      CollectionAssert.AreEqual(
        expectedSections,
        activeSections
      );
      await Expect(
        Page.Locator(
          $"[data-settings-target=\"{target}\"]"
        )
      ).ToHaveAttributeAsync(
        "aria-current",
        "page"
      );
    }

    await Page.Locator(
      "[data-settings-target=\"advanced\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "[data-settings-subtarget=\"portable-yaml\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-current",
      "page"
    );
    Assert.IsTrue(
      await Page.EvaluateAsync<bool>(
        "() => document.querySelector('#settings-advanced-yaml').classList.contains('active')"
      )
    );
    await Expect(Page.Locator("#settings-advanced-backup")).ToBeHiddenAsync();

    await Page.Locator(
      "[data-settings-subtarget=\"backup\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "[data-settings-subtarget=\"backup\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-current",
      "page"
    );
    await Expect(
      Page.Locator(
        "[data-settings-subtarget=\"portable-yaml\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-current",
      "false"
    );
    Assert.IsTrue(
      await Page.EvaluateAsync<bool>(
        "() => document.querySelector('#settings-advanced-backup').classList.contains('active')"
      )
    );
    Assert.IsFalse(
      await Page.EvaluateAsync<bool>(
        "() => document.querySelector('#settings-advanced-yaml').classList.contains('active')"
      )
    );

    await Page.Locator(
      "[data-settings-target=\"providers\"]"
    ).ClickAsync();
    await Expect(Page.Locator("#settings-advanced-backup")).ToBeHiddenAsync();
    await Expect(
      Page.Locator(
        "#settings-dialog"
      )
    ).ToHaveAttributeAsync(
      "data-section",
      "providers"
    );
    await Expect(
      Page.Locator(
        "[data-settings-target=\"providers\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-current",
      "page"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task PortableYamlRoundTripsAndRejectsUnsupportedModelRolesAtomically()
  {
    using var exportResponse = await _environment.HttpClient.GetAsync(
      "api/settings/yaml"
    );
    exportResponse.EnsureSuccessStatusCode();
    Assert.AreEqual(
      "application/yaml",
      exportResponse.Content.Headers.ContentType?.MediaType
    );
    var exported = await exportResponse.Content.ReadAsStringAsync();
    StringAssert.Contains(
      exported,
      "schema_version: 1"
    );
    StringAssert.Contains(
      exported,
      "software-development:"
    );
    StringAssert.Contains(
      exported,
      "fallback:"
    );
    StringAssert.Contains(exported, "supervisor:");
    StringAssert.Contains(exported, "chat_conclusion_after_seconds: 300");
    StringAssert.Contains(exported, "chat_response_timeout_seconds: 600");
    StringAssert.Contains(exported, "model_affinities:");
    StringAssert.Contains(
      exported,
      "usage:"
    );
    StringAssert.Contains(
      exported,
      "retention_days: 90"
    );
    StringAssert.Contains(
      exported,
      "session_compaction_threshold_bytes: 10485760"
    );
    StringAssert.Contains(
      exported,
      "session_compaction_target_bytes: 5242880"
    );
    Assert.IsFalse(
      exported.Contains(
        "max_session_bytes",
        StringComparison.Ordinal
      )
    );
    StringAssert.Contains(exported, "plan_effort: \"high\"");
    StringAssert.Contains(exported, "complete_effort: \"low\"");
    Assert.IsFalse(
      exported.Contains(
        "usage_history",
        StringComparison.Ordinal
      )
    );
    Assert.IsFalse(
      exported.Contains(
        "data/usage",
        StringComparison.Ordinal
      )
    );
    Assert.IsFalse(
      exported.Contains(
        _environment.WorkspaceDirectory,
        StringComparison.Ordinal
      )
    );
    Assert.IsFalse(
      exported.Contains(
        "validation_profile",
        StringComparison.Ordinal
      )
    );

    const string yaml = """
      schema_version: 1
      models:
        router:
          primary: beta:code
        coordinator:
          primary: docs:latest
        supervisor:
          primary: gpt-oss:20b
        software-development:
          primary: beta:code
          fallback: docs:latest
      routing:
        model_affinities:
          affinity_1:
            model: docs:latest
            gpu: device:GPU-nvidia-4090-fixture
      runtime:
        generation_timeout_seconds: 222
        chat_conclusion_after_seconds: 240
        chat_response_timeout_seconds: 444
      execution:
        plan_effort: low
        work_effort: high
        verify_effort: low
        complete_effort: high
        recovery_effort: medium
      ollama_runtime:
        memory:
          devices:
            device_1:
              id: gpu-test
              target_maximum_usage_percent: 88
              minimum_free_vram_bytes: 1073741824
      """;
    using var importResponse = await _environment.HttpClient.PutAsJsonAsync(
      "api/settings/yaml",
      new
      {
        yaml
      },
      TestJson.Options
    );
    importResponse.EnsureSuccessStatusCode();
    var imported = await importResponse.Content.ReadFromJsonAsync<JsonElement>(
      TestJson.Options
    );
    Assert.AreEqual(
      "beta:code",
      imported.GetProperty(
        "routerModel"
      ).GetString()
    );
    Assert.AreEqual(
      "docs:latest",
      imported.GetProperty(
        "coordinatorModel"
      ).GetString()
    );
    Assert.AreEqual(
      "gpt-oss:20b",
      imported.GetProperty("supervisorModel").GetString()
    );
    Assert.AreEqual(
      "device:GPU-nvidia-4090-fixture",
      imported.GetProperty("modelGpuAffinities")
        .GetProperty("docs:latest")
        .GetString()
    );
    Assert.AreEqual(
      "docs:latest",
      imported.GetProperty(
          "intentions"
        )
        .GetProperty(
          "software-development"
        )
        .GetProperty(
          "fallbackModel"
        )
        .GetString()
    );
    Assert.AreEqual(
      222,
      imported.GetProperty(
          "runtime"
        )
        .GetProperty(
          "generationTimeoutSeconds"
        )
        .GetInt32()
    );
    Assert.AreEqual(240, imported.GetProperty("runtime").GetProperty("chatConclusionAfterSeconds").GetInt32());
    Assert.AreEqual(444, imported.GetProperty("runtime").GetProperty("chatResponseTimeoutSeconds").GetInt32());
    var importedEffort = imported.GetProperty("execution").GetProperty("phaseEffort");
    Assert.AreEqual("low", importedEffort.GetProperty("plan").GetString());
    Assert.AreEqual("high", importedEffort.GetProperty("work").GetString());
    Assert.AreEqual("low", importedEffort.GetProperty("verify").GetString());
    Assert.AreEqual("high", importedEffort.GetProperty("complete").GetString());
    Assert.AreEqual("medium", importedEffort.GetProperty("recovery").GetString());
    var importedGpuPolicy = imported.GetProperty(
        "ollamaRuntime"
      )
      .GetProperty(
        "memory"
      )
      .GetProperty(
        "devices"
      )
      .GetProperty(
        "gpu-test"
      );
    Assert.AreEqual(
      88,
      importedGpuPolicy.GetProperty(
        "targetMaximumUsagePercent"
      ).GetInt32()
    );
    Assert.AreEqual(
      1_073_741_824,
      importedGpuPolicy.GetProperty(
        "minimumFreeVramBytes"
      ).GetInt64()
    );
    Assert.AreEqual(
      _environment.WorkspaceDirectory,
      imported.GetProperty(
        "trustedWorkspacePath"
      ).GetString()
    );

    using var secondExportResponse = await _environment.HttpClient.GetAsync(
      "api/settings/yaml"
    );
    secondExportResponse.EnsureSuccessStatusCode();
    var secondExport = await secondExportResponse.Content.ReadAsStringAsync();
    StringAssert.Contains(secondExport, "primary: \"gpt-oss:20b\"");
    StringAssert.Contains(secondExport, "gpu: \"device:GPU-nvidia-4090-fixture\"");
    using var roundTripResponse = await _environment.HttpClient.PutAsJsonAsync(
      "api/settings/yaml",
      new
      {
        yaml = secondExport
      },
      TestJson.Options
    );
    Assert.AreEqual(
      HttpStatusCode.OK,
      roundTripResponse.StatusCode,
      await roundTripResponse.Content.ReadAsStringAsync()
    );
    var beforeInvalid = await File.ReadAllTextAsync(
      _environment.SettingsPath
    );

    const string unsupportedRoles = """
      models:
        software-development:
          primary: beta:code
          escalation: alpha:latest
          code_documentation: docs:latest
        review-and-testing:
          reviewer: beta:code
      """;
    using var invalidResponse = await _environment.HttpClient.PutAsJsonAsync(
      "api/settings/yaml",
      new
      {
        yaml = unsupportedRoles
      },
      TestJson.Options
    );
    Assert.AreEqual(
      HttpStatusCode.BadRequest,
      invalidResponse.StatusCode
    );
    var invalid = await invalidResponse.Content.ReadFromJsonAsync<JsonElement>(
      TestJson.Options
    );
    var errors = invalid.GetProperty(
      "errors"
    );
    Assert.IsTrue(
      errors.TryGetProperty(
        "models.software-development.escalation",
        out _
      )
    );
    Assert.IsTrue(
      errors.TryGetProperty(
        "models.software-development.code_documentation",
        out _
      )
    );
    Assert.IsTrue(
      errors.TryGetProperty(
        "models.review-and-testing.reviewer",
        out _
      )
    );
    Assert.AreEqual(
      beforeInvalid,
      await File.ReadAllTextAsync(
        _environment.SettingsPath
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task PortableYamlCanBeDownloadedAndAppliedFromAdvancedSettings()
  {
    await Page.GotoAsync(
      "/"
    );
    await OpenSettingsAsync();
    await Page.Locator(
      "[data-settings-target=\"advanced\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#settings-yaml"
      )
    ).ToHaveValueAsync(
      new Regex(
        "schema_version: 1"
      )
    );
    await Expect(
      Page.Locator(
        "#settings-dirty"
      )
    ).ToHaveTextAsync(
      "No changes"
    );

    const string yaml = """
      schema_version: 1
      models:
        router:
          primary: beta:code
        coordinator:
          primary: docs:latest
        software-development:
          primary: beta:code
          fallback: docs:latest
      """;
    await Page.Locator(
      "#settings-yaml"
    ).FillAsync(
      yaml
    );
    await Expect(
      Page.Locator(
        "#settings-dirty"
      )
    ).ToHaveTextAsync(
      "No changes"
    );
    var download = await Page.RunAndWaitForDownloadAsync(
      () => Page.Locator(
        "#download-settings-yaml"
      ).ClickAsync()
    );
    Assert.AreEqual(
      "agentic-router.yaml",
      download.SuggestedFilename
    );

    await Page.Locator(
      "#import-settings-yaml"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#settings-yaml-status"
      )
    ).ToHaveTextAsync(
      "YAML configuration imported and applied."
    );
    await Expect(
      Page.Locator(
        "#router-model"
      )
    ).ToHaveValueAsync(
      "beta:code"
    );
    await Expect(
      Page.Locator(
        "#coordinator-model"
      )
    ).ToHaveValueAsync(
      "docs:latest"
    );
    await Expect(
      Page.Locator(
        "[data-intention=\"software-development\"] .intention-fallback-model"
      )
    ).ToHaveValueAsync(
      "docs:latest"
    );
    await Expect(
      Page.Locator(
        "#settings-dirty"
      )
    ).ToHaveTextAsync(
      "No changes"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RejectsMissingModelsAndPromptsWithoutCorruptingJson()
  {
    var before = await File.ReadAllTextAsync(
      _environment.SettingsPath
    );
    var intentions = _environment.BaselineSettings.Intentions.ToDictionary(
      pair => pair.Key,
      pair => pair.Value,
      StringComparer.Ordinal
    );
    intentions["documentation"] = intentions["documentation"] with
    {
      SystemPrompt = " "
    };
    var invalid = _environment.BaselineSettings with
    {
      RouterModel = " ",
      ActionModel = " ",
      CoordinatorModel = " ",
      DefaultModel = string.Empty,
      Intentions = intentions
    };
    using var response = await _environment.PutSettingsAsync(
      invalid
    );

    Assert.AreEqual(
      HttpStatusCode.BadRequest,
      response.StatusCode
    );
    var payload = await response.Content.ReadFromJsonAsync<JsonElement>(
      TestJson.Options
    );
    var errors = payload.GetProperty(
      "errors"
    );
    Assert.IsFalse(errors.TryGetProperty("routerModel", out _));
    Assert.IsFalse(errors.TryGetProperty("actionModel", out _));
    Assert.IsTrue(
      errors.TryGetProperty(
        "defaultModel",
        out _
      )
    );
    Assert.IsTrue(
      errors.TryGetProperty(
        "coordinatorModel",
        out _
      )
    );
    Assert.IsTrue(
      errors.TryGetProperty(
        "intentions.documentation.systemPrompt",
        out _
      )
    );
    Assert.AreEqual(
      before,
      await File.ReadAllTextAsync(
        _environment.SettingsPath
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoClassifiesThenUsesConfiguredTargetWithProgressiveActivity()
  {
    await Page.GotoAsync(
      "/"
    );
    await StartMessageAsync(
      "Write documentation for this API"
    );

    var activity = Page.Locator(
      ".message.assistant .activity"
    );
    await Expect(
      activity
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Expect(
      Page.Locator(
        ".model-selection-note"
      )
    ).ToHaveTextAsync(
      "Model docs:latest routed by the agent."
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"router.classified\"]"
      )
    ).ToContainTextAsync(
      "documentation"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"router.auto-enabled\"]"
      )
    ).ToContainTextAsync(
      "Auto routing enabled"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"router.model-resolved\"]"
      )
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator(
        "[data-event-type=\"router.confidence\"]"
      )
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator(
        "[data-event-type=\"router.reason\"]"
      )
    ).ToContainTextAsync(
      "Matched deterministic keyword rule"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"target.configuration\"]"
      )
    ).ToContainTextAsync(
      "documentation"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"target.model-resolved\"]"
      )
    ).ToContainTextAsync(
      "docs:latest"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"response.first-chunk\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).ToContainTextAsync(
      "Hello from docs:latest"
    );
    await Expect(
      activity.Locator("summary").First
    ).ToContainTextAsync(
      "Model: docs:latest"
    );
    await Expect(
      activity
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Expect(
      activity.Locator(
        ":scope > summary"
      )
    ).ToContainTextAsync(
      "Completed"
    );

    var requests = _environment.FakeOllama.Requests.Where(request => request.Messages.Count > 0).ToArray();
    Assert.HasCount(
      1,
      requests
    );
    Assert.AreEqual(
      "docs:latest",
      requests[0].Model
    );
    Assert.IsTrue(
      requests[0].Stream
    );
    Assert.AreEqual(
      "system",
      requests[0].Messages[0].Role
    );
    Assert.HasCount(
      1,
      requests[0].Messages.Where(
        message => string.Equals(
          message.Role,
          "system",
          StringComparison.Ordinal
        )
      ).ToArray()
    );
    StringAssert.Contains(
      requests[0].Messages[0].Content,
      "CHAT_READ_ONLY_WORKSPACE_V1"
    );
    StringAssert.Contains(
      requests[0].Messages[0].Content,
      "The latest user instruction has priority over earlier conversational patterns. "
        + "Do not continue a previous task when the user explicitly changes the objective. "
        + "Do not claim that you executed, tested, opened, accessed, or verified something "
        + "unless the application actually performed that action.\n\n"
        + "You write documentation."
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task OllamaThinkingStreamsSeparatelyFromAssistantAnswer()
  {
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "show thinking"
    );

    var reasoning = Page.Locator(
      ".message.assistant .assistant-reasoning"
    );
    await Expect(
      reasoning
    ).ToHaveCountAsync(1);
    await Expect(
      reasoning.First.Locator(
        ".assistant-reasoning-body"
      )
    ).ToContainTextAsync(
      "inspect the request"
    );
    await Expect(
      reasoning.First.Locator(
        ".assistant-reasoning-body"
      )
    ).ToContainTextAsync(
      "The response should remain concise and grounded."
    );
    await Expect(
      reasoning.Last
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    var timelineKinds = await Page.Locator(
      ".message.assistant .assistant-work > [data-timeline-kind]"
    ).EvaluateAllAsync<string[]>(
      "nodes => nodes.map(node => node.dataset.timelineKind)"
    );
    CollectionAssert.AreEqual(
      new[]
      {
        "thinking",
        "response"
      },
      timelineKinds
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).Not.ToContainTextAsync(
      "inspect the request"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task OllamaThinkingSurvivesNativeToolCallNormalization()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "qwen3-coder:30b"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await StartMessageAsync(
      "Create hello.txt containing \"hello\"."
    );

    await Expect(
      Page.Locator(
        ".assistant-reasoning-body",
        new()
        {
          HasText = "Host tool create_file"
        }
      ).First
    ).ToBeAttachedAsync();
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).Not.ToContainTextAsync(
      "Host tool create_file"
    );
    var nativeToolRequest = _environment.FakeOllama.Requests.Last(
      request => request.Model == "qwen3-coder:30b"
        && request.HasTools
    );
    Assert.AreEqual(
      "system",
      nativeToolRequest.Messages[0].Role
    );
    Assert.AreEqual(
      1,
      nativeToolRequest.Messages.Count(
        message => message.Role == "system"
      ),
      "Native planning must consolidate Host instructions into one leading system message."
    );
    StringAssert.Contains(
      nativeToolRequest.Messages[0].Content,
      "SPECIALIST_TOOL_LOOP_V2"
    );
    StringAssert.Contains(
      nativeToolRequest.Messages[0].Content,
      "place the complete arguments only in the native tool call"
    );
    StringAssert.Contains(
      nativeToolRequest.Messages[0].Content,
      "APPLICATION_OWNED_PROJECT_CONTEXT"
    );
    if (await Page.Locator("#cancel-request").IsVisibleAsync())
    {
      await Page.Locator(
        "#cancel-request"
      ).EvaluateAsync(
        "button => button.click()"
      );
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExecuteThinkingStreamsInChronologicalBlocksBetweenActions()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "qwen3-coder:30b"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator(
      "#send-strategy-menu [data-send-strategy=\"direct\"]"
    ).ClickAsync();
    await StartMessageAsync(
      "chronological thinking stream create two files"
    );

    var assistant = Page.Locator(
      ".message.assistant"
    ).Last;
    var firstThinking = assistant.Locator(
      ".assistant-reasoning"
    ).First;
    await Expect(
      firstThinking.Locator(
        ".assistant-reasoning-body"
      )
    ).ToContainTextAsync(
      "I will use the Host"
    );
    await Expect(
      assistant.Locator(
        ".work-action"
      )
    ).ToHaveCountAsync(
      2,
      new()
      {
        Timeout = 20_000
      }
    );
    var timelineItems = assistant.Locator(
      ".assistant-work > [data-timeline-kind]"
    );
    await Expect(
      timelineItems
    ).ToHaveCountAsync(
      7
    );
    var timelineKinds = await timelineItems.EvaluateAllAsync<string[]>(
      "nodes => nodes.map(node => node.dataset.timelineKind)"
    );
    CollectionAssert.AreEqual(
      new[]
      {
        "thinking",
        "response",
        "toolset",
        "thinking",
        "action",
        "thinking",
        "action"
      },
      timelineKinds,
      string.Join(", ", timelineKinds)
    );
    await Expect(
      assistant.Locator(
        ".assistant-reasoning"
      )
    ).ToHaveCountAsync(
      3
    );
    await Expect(
      assistant.Locator(
        ".assistant-reasoning[data-delta-count=\"2\"]"
      )
    ).ToHaveCountAsync(
      3
    );
    await Expect(
      assistant.Locator(
        ".assistant-reasoning"
      ).Last
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Expect(
      assistant.Locator(
        ".work-action-file"
      ).Nth(0)
    ).ToHaveTextAsync(
      "chrono-one.txt"
    );
    await Expect(
      assistant.Locator(
        ".work-action-file"
      ).Nth(1)
    ).ToHaveTextAsync(
      "chrono-two.txt"
    );
    if (await Page.Locator("#cancel-request").IsVisibleAsync())
    {
      await Page.Locator(
        "#cancel-request"
      ).ClickAsync();
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExplicitModelBypassesRouter()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "beta:code"
    );
    await SendMessageAsync(
      "Write documentation explicitly"
    );

    // Residency cleanup sends an empty, non-streaming unload request. It is not inference.
    var requests = _environment.FakeOllama.Requests
      .Where(request => !(request.KeepAlive == 0 && !request.Stream && request.Messages.Count == 0))
      .ToArray();
    Assert.HasCount(
      1,
      requests,
      JsonSerializer.Serialize(requests.Select(request => new { request.Model, request.KeepAlive, request.Stream, Roles = request.Messages.Select(message => message.Role) }))
    );
    Assert.AreEqual(
      "beta:code",
      requests[0].Model
    );
    Assert.IsTrue(
      requests[0].Stream
    );
    Assert.AreEqual(
      "system",
      requests[0].Messages[0].Role
    );
    Assert.AreEqual(
      1,
      requests[0].Messages.Count(
        message => string.Equals(
          message.Role,
          "system",
          StringComparison.Ordinal
        )
      ),
      "Explicit local Chat must send one leading system message."
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"model.explicit-selected\"]"
      )
    ).ToContainTextAsync(
      "Manual model override"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"router.bypassed\"]"
      )
    ).ToContainTextAsync(
      "Router bypassed"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"router.classified\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        ".model-selection-note"
      )
    ).ToHaveTextAsync(
      "Model beta:code selected by the user."
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task HistoryDisabledNewConversationRequiresExplicitDiscardAndPreservesSettings()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "beta:code"
    );
    await SendMessageAsync(
      "Message in the old conversation"
    );
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    await Expect(Page.Locator("[data-event-type='session-not-found']")).ToHaveCountAsync(0);
    await Page.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "New conversation",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#new-conversation-dialog"
      )
    ).ToBeVisibleAsync();
    await Page.Locator(
      "#new-conversation-discard"
    ).ClickAsync();

    await Expect(
      Page.Locator(
        ".message"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "#empty-state"
      )
    ).ToBeHiddenAsync();
    await Expect(
      Page.Locator(
        "[data-mode=\"chat\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-pressed",
      "true"
    );
    await Expect(
      Page.Locator(
        "#approval-policy"
      )
    ).ToHaveValueAsync(
      "auto"
    );
    await Expect(
      Page.Locator(
        "#harness-selector"
      )
    ).ToHaveValueAsync("native");
    await OpenSettingsAsync();
    await Expect(
      Page.Locator(
        "#ollama-url"
      )
    ).ToHaveValueAsync(
      _environment.BaselineSettings.OllamaUrl
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task UnsavedConversationCanBeCancelledOrSavedByExplicitlyEnablingHistory()
  {
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "Conversation saved only after consent."
    );
    var composer = Page.Locator("#message-input");
    var dialog = Page.Locator("#new-conversation-dialog");
    await Page.Locator("#new-conversation").ClickAsync();
    await Expect(dialog).ToBeVisibleAsync();
    await Expect(composer).ToHaveAttributeAsync("contenteditable", "false");
    var lockReason = Page.Locator("#composer-lock-reason");
    await Expect(lockReason).ToBeVisibleAsync();
    await Expect(lockReason).ToContainTextAsync("Choose what to do with the unsaved conversation");
    await Expect(composer).ToHaveAttributeAsync("aria-describedby", "composer-lock-reason");
    await Page.Keyboard.PressAsync("Escape");
    await Expect(dialog).ToBeHiddenAsync();
    await Expect(composer).ToHaveAttributeAsync("contenteditable", "true", new() { Timeout = 3_000 });
    await Expect(lockReason).ToBeHiddenAsync();
    await composer.FillAsync("Draft preserved after cancellation.");

    await Page.Locator(
      "#new-conversation"
    ).ClickAsync();
    await Page.Locator(
      "#new-conversation-cancel"
    ).ClickAsync();
    await Expect(composer).ToHaveJSPropertyAsync("value", "Draft preserved after cancellation.");
    await Expect(
      Page.Locator(
        ".message.user"
      )
    ).ToContainTextAsync(
      "Conversation saved only after consent."
    );
    await Expect(
      Page.Locator(
        "#new-conversation-dialog"
      )
    ).ToBeHiddenAsync();

    await Page.Locator(
      "#new-conversation"
    ).ClickAsync();
    await Page.Locator(
      "#new-conversation-enable-history"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".message"
      )
    ).ToHaveCountAsync(
      0
    );
    using var sessions = await _environment.HttpClient.GetAsync(
      "api/sessions"
    );
    sessions.EnsureSuccessStatusCode();
    using var document = JsonDocument.Parse(
      await sessions.Content.ReadAsStringAsync()
    );
    Assert.IsTrue(
      document.RootElement.GetProperty(
        "usage"
      ).GetProperty(
        "enabled"
      ).GetBoolean()
    );
    Assert.AreEqual(
      1,
      document.RootElement.GetProperty(
        "recent"
      ).GetArrayLength()
    );
    Assert.AreEqual(
      "Conversation saved only after consent.",
      document.RootElement.GetProperty(
        "recent"
      )[0].GetProperty(
        "title"
      ).GetString()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ActiveTurnBlocksNewConversationUntilCancelled()
  {
    await Page.GotoAsync(
      "/"
    );
    var streamingRequestsBefore = _environment.FakeOllama.Requests.Count(
      request => request.Stream
    );
    await StartMessageAsync(
      "cancel stream"
    );
    await WaitUntilAsync(
      () => _environment.FakeOllama.Requests.Count(
        request => request.Stream
      ) > streamingRequestsBefore,
      TimeSpan.FromSeconds(10)
    );
    await Expect(
      Page.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Cancel active response",
          Exact = true
        }
      )
    ).ToBeVisibleAsync();
    using (
      var measurement = await _environment.HttpClient.PostAsJsonAsync(
        "api/runtime/profiles/measure",
        new
        {
          model = "alpha:latest",
          role = "modelTest",
          contextCandidates = new[]
          {
            4_096
          },
          permissionGranted = true,
          runMinimalRequest = false
        }
      )
    )
    {
      Assert.AreEqual(
        HttpStatusCode.Conflict,
        measurement.StatusCode
      );
      var blocked = await measurement.Content.ReadAsStringAsync();
      StringAssert.Contains(
        blocked,
        "reload-blocked-by-active-request"
      );
    }
    await Page.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "New conversation",
        Exact = true
      }
    ).ClickAsync();

    await Expect(
      Page.Locator(
        ".message.user"
      )
    ).ToContainTextAsync(
      "cancel stream"
    );
    await Expect(
      Page.Locator(
        "#cancel-request"
      )
    ).ToBeVisibleAsync();
    await Page.Locator(
      "#cancel-request"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#send-button-label"
      )
    ).ToHaveTextAsync(
      "Send"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task HistoryEnabledNewConversationPersistsDistinctSessionsAndResumesSafely()
  {
    var activeId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{activeId}/history",
      new
      {
        enabled = true
      }
    );
    history.EnsureSuccessStatusCode();
    using var invalidSession = await _environment.HttpClient.PutAsJsonAsync(
      "api/sessions/current",
      new
      {
        sessionId = "../escape",
        messages = Array.Empty<object>(),
        state = "completed",
        interactionMode = "chat",
        selectedModel = (string?)null
      }
    );
    Assert.AreEqual(
      HttpStatusCode.BadRequest,
      invalidSession.StatusCode
    );
    using var invalidDocument = JsonDocument.Parse(
      await invalidSession.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "session-record-invalid",
      invalidDocument.RootElement.GetProperty(
        "code"
      ).GetString()
    );
    await Page.GotoAsync(
      "/"
    );

    await SendMessageAsync(
      "First durable conversation."
    );
    await Expect(
      Page.Locator(
        "#conversation-persistence"
      )
    ).ToContainTextAsync(
      "Saved locally"
    );
    using var firstSessions = await _environment.HttpClient.GetAsync(
      "api/sessions"
    );
    firstSessions.EnsureSuccessStatusCode();
    using var firstDocument = JsonDocument.Parse(
      await firstSessions.Content.ReadAsStringAsync()
    );
    var firstId = firstDocument.RootElement.GetProperty(
      "recent"
    )[0].GetProperty(
      "id"
    ).GetString()!;

    await Page.RouteAsync(
      "**/api/sessions/current",
      async route =>
      {
        if (string.Equals(
          route.Request.Method,
          "PUT",
          StringComparison.Ordinal
        ))
        {
          await route.FulfillAsync(
            new RouteFulfillOptions
            {
              Status = 500,
              ContentType = "application/json",
              Body = "{\"message\":\"A redundant save was attempted.\"}"
            }
          );
          return;
        }

        await route.ContinueAsync();
      }
    );

    await Page.Locator(
      "#new-conversation"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".message"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "#conversation-persistence"
      )
    ).Not.ToContainTextAsync(
      "Save failed"
    );
    await Page.UnrouteAllAsync();
    await SendMessageAsync(
      "Second durable conversation."
    );
    using var secondSessions = await _environment.HttpClient.GetAsync(
      "api/sessions"
    );
    secondSessions.EnsureSuccessStatusCode();
    using var secondDocument = JsonDocument.Parse(
      await secondSessions.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      2,
      secondDocument.RootElement.GetProperty(
        "recent"
      ).GetArrayLength()
    );
    var secondId = secondDocument.RootElement.GetProperty(
      "recent"
    )[0].GetProperty(
      "id"
    ).GetString()!;
    Assert.AreNotEqual(
      firstId,
      secondId
    );

    await Page.Locator(
      "#session-history"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Page.Locator(
      $"#recent-sessions [data-session-id=\"{firstId}\"]"
    ).Locator(".session-entry-content").ClickAsync();
    await Expect(
      Page.Locator(
        ".message.user"
      ).First
    ).ToContainTextAsync(
      "First durable conversation."
    );
    await Expect(
      Page.Locator(
        $"#recent-sessions [data-session-id=\"{firstId}\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-current",
      "true"
    );
    await Expect(
      Page.Locator(
        "[data-mode=\"chat\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-pressed",
      "true"
    );
    await Expect(
      Page.Locator(
        "#approval-policy"
      )
    ).ToHaveValueAsync(
      "auto"
    );
    await Expect(
      Page.Locator(
        "#harness-selector"
      )
    ).ToHaveValueAsync("native");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SessionSaveFailureKeepsTheVisibleConversationAndExposesTrace()
  {
    var activeId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{activeId}/history",
      new
      {
        enabled = true
      }
    );
    history.EnsureSuccessStatusCode();
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "Conversation that must remain visible."
    );
    var sessionsDirectory = Path.Combine(
      _environment.DataDirectory,
      "workspaces",
      activeId,
      "sessions"
    );
    var backupDirectory = $"{sessionsDirectory}-backup";
    Directory.Move(
      sessionsDirectory,
      backupDirectory
    );
    await File.WriteAllTextAsync(
      sessionsDirectory,
      "blocks session persistence"
    );
    await Page.EvaluateAsync(
      "() => setPersistenceStatus('Unsaved')"
    );

    try
    {
      await Page.Locator(
        "#new-conversation"
      ).ClickAsync();
      await Expect(
        Page.Locator(
          ".message.user"
        )
      ).ToContainTextAsync(
        "Conversation that must remain visible."
      );
      await Expect(
        Page.Locator(
          "#conversation-persistence"
        )
      ).ToContainTextAsync(
        "Save failed"
      );
      await Expect(
        Page.Locator(
          "#composer-status"
        )
      ).ToContainTextAsync(
        "Trace ID:"
      );
    }
    finally
    {
      File.Delete(
        sessionsDirectory
      );
      Directory.Move(
        backupDirectory,
        sessionsDirectory
      );
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NoKeywordFallsBackToGeneralChatWithoutModelRouter()
  {
    _environment.FakeOllama.Reset();
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "How are you today?"
    );

    await Expect(
      Page.Locator(
        "[data-event-type=\"router.classified\"]"
      )
    ).ToContainTextAsync(
      "general-chat"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"router.reason\"]"
      )
    ).ToContainTextAsync(
      "No deterministic keyword rule matched"
    );
    Assert.HasCount(1, _environment.FakeOllama.Requests);
    Assert.AreEqual(
      "alpha:latest",
      _environment.FakeOllama.Requests[0].Model
    );
  }
  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task LatestRequestedActionOverridesEarlierRpgTheme()
  {
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "Write an RPG story about a wandering mage"
    );
    await SendMessageAsync(
      "Implement an HTML and JavaScript game about that RPG character"
    );

    await Expect(
      Page.Locator(
        "[data-event-type=\"router.classified\"]"
      ).Last
    ).ToContainTextAsync(
      "software-development"
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(request => request.Model == "router:latest")
    );

    await SendMessageAsync(
      "Write a story about a secret code hidden in an ancient RPG temple"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"router.classified\"]"
      ).Last
    ).ToContainTextAsync(
      "rpg-storytelling"
    );
    var chatToolRequests = _environment.FakeOllama.Requests.Where(
      request => request.HasTools
    ).ToArray();
    Assert.IsNotEmpty(
      chatToolRequests
    );
    foreach (var request in chatToolRequests)
    {
      CollectionAssert.AreEquivalent(
        new[] { "list_files", "read_file", "read_files", "get_file_info", "search_text", "browser_action" },
        request.AvailableTools.ToArray()
      );
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExplicitModelUsesIntentionScopedRpgGenerationProfile()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "alpha:latest"
    );
    await SendMessageAsync(
      "Write an RPG story about an ancient observatory"
    );

    var request = _environment.FakeOllama.Requests.Last(
      item => item.Model == "alpha:latest"
    );
    Assert.AreEqual(0.8, request.Temperature);
    Assert.AreEqual(0.92, request.TopP);
    Assert.AreEqual(1.05, request.RepeatPenalty);
    Assert.AreEqual(32_768, request.ContextTokens);
    Assert.IsTrue(
      request.Messages.Any(
        message => message.Role == "system"
          && message.Content.Contains(
            "You tell RPG stories.",
            StringComparison.Ordinal
          )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task InferenceProfileEditorPersistsAndAppliesToManualChatModel()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator("[data-settings-target=\"inference\"]").ClickAsync();
    Assert.IsTrue(await Page.EvaluateAsync<bool>(
      """
      () => {
      const section = document.querySelector('#settings-inference');
      const heading = section.querySelector('.inference-heading').getBoundingClientRect();
      const help = section.querySelector('.inference-help-link').getBoundingClientRect();
      const input = section.querySelector('#inference-temperature').getBoundingClientRect();
      return help.right >= heading.right - 24 && help.top <= heading.bottom
        && input.height >= 36;
      }
      """), "Inference Help and controls should follow the Settings layout.");
    await Page.Locator(".inference-advanced").EvaluateAsync("element => element.open = true");
    var topPHelp = Page.Locator("button[aria-label=\"Top P information\"]");
    await topPHelp.HoverAsync();
    await Expect(Page.Locator("#settings-floating-tooltip")).ToBeVisibleAsync();
    Assert.IsTrue(await topPHelp.EvaluateAsync<bool>(
      """
      button => {
      const tooltip = document.querySelector('#settings-floating-tooltip');
      const tooltipBox = tooltip.getBoundingClientRect();
      const navigation = document.querySelector('#settings-navigation').getBoundingClientRect();
      const input = document.querySelector('#inference-top-p').getBoundingClientRect();
      return tooltip.matches(':popover-open')
        && tooltipBox.left >= navigation.right && tooltipBox.bottom < input.top;
      }
      """), "The Top P tooltip should remain above its input and clear of the menu.");
    var initialTemperatures = new Dictionary<string, string>
    {
      ["general-chat"] = "0.6",
      ["documentation"] = "0.25",
      ["software-development"] = "0.2",
      ["software-architecture"] = "0.35",
      ["rpg-storytelling"] = "0.8",
      ["review-and-testing"] = "0.1",
      ["supervisor"] = "0.1"
    };
    foreach (var (profile, temperature) in initialTemperatures)
    {
      await Page.Locator("#inference-profile-selector").SelectOptionAsync(profile);
      await Expect(Page.Locator("#inference-temperature")).ToHaveValueAsync(temperature);
    }
    await Page.Locator("#inference-profile-selector").SelectOptionAsync("rpg-storytelling");
    await Expect(Page.Locator("#inference-temperature")).ToHaveValueAsync("0.8");
    await Page.Locator("#inference-temperature").FillAsync("0.65");
    await Expect(Page.Locator("#inference-maximum-context-tokens")).ToHaveCountAsync(0);
    await Expect(Page.Locator("#inference-maximum-output-tokens")).ToHaveCountAsync(0);
    await Page.Locator("#inference-top-k").FillAsync("40");
    await Page.Locator("#inference-min-p").FillAsync("0.05");
    await Page.Locator("#inference-repeat-last-n").FillAsync("64");
    await Page.Locator("#inference-seed-mode").SelectOptionAsync("fixed");
    await Page.Locator("#inference-seed").FillAsync("123456");
    await Page.Locator("#inference-profile-selector").SelectOptionAsync("supervisor");
    await Expect(Page.Locator("#inference-thinking")).ToBeDisabledAsync();
    await Expect(Page.Locator("#inference-thinking-note"))
      .ToContainTextAsync("Controlled by Supervisor phase effort");
    await Page.Locator("#inference-profile-selector").SelectOptionAsync("rpg-storytelling");
    await Expect(Page.Locator("#inference-top-k")).ToHaveValueAsync("40");
    await Expect(Page.Locator("#inference-thinking")).ToBeEnabledAsync();
    await Expect(Page.Locator("#inference-seed")).ToHaveValueAsync("123456");
    await Page.Locator("#save-settings").ClickAsync();
    await Expect(Page.Locator("#save-status")).ToHaveTextAsync("Saved");
    await Page.Locator("#close-settings").ClickAsync();

    var yaml = await _environment.HttpClient.GetStringAsync("api/settings/yaml");
    StringAssert.Contains(yaml, "inference_profiles:");
    StringAssert.Contains(yaml, "top_k: \"40\"");
    StringAssert.Contains(yaml, "seed: \"123456\"");

    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SendMessageAsync("Write an RPG story about an ancient observatory");
    var request = _environment.FakeOllama.Requests.Last(
      item => item.Model == "alpha:latest");
    Assert.AreEqual(0.65, request.Temperature);
    Assert.AreEqual(40, request.TopK);
    Assert.AreEqual(0.05, request.MinP);
    Assert.AreEqual(64, request.RepeatLastN);
    Assert.AreEqual(123456, request.Seed);
    Assert.AreEqual(32_768, request.ContextTokens);

    using var imported = await _environment.HttpClient.PutAsJsonAsync(
      "api/settings/yaml",
      new { yaml = yaml.Replace("top_k: \"40\"", "top_k: \"41\"", StringComparison.Ordinal) });
    imported.EnsureSuccessStatusCode();
    using var restored = await _environment.HttpClient.GetAsync("api/settings");
    restored.EnsureSuccessStatusCode();
    using var restoredJson = JsonDocument.Parse(await restored.Content.ReadAsStringAsync());
    Assert.AreEqual(41, restoredJson.RootElement.GetProperty("inferenceProfiles")
      .GetProperty("rpg-storytelling").GetProperty("topK").GetInt32());
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutomaticSeedAndThinkingAreSentAndShownWithChatRunId()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator("[data-settings-target=\"inference\"]").ClickAsync();
    await Page.Locator("#inference-profile-selector").SelectOptionAsync("general-chat");
    await Page.Locator("#inference-thinking").SelectOptionAsync("high");
    await Page.Locator(".inference-advanced").EvaluateAsync("element => element.open = true");
    await Page.Locator("#inference-seed-mode").SelectOptionAsync("auto");
    await Page.Locator("#save-settings").ClickAsync();
    await Expect(Page.Locator("#save-status")).ToHaveTextAsync("Saved");
    await Page.Locator("#close-settings").ClickAsync();
    await Page.Locator("#model-selector").SelectOptionAsync("gpt-oss:20b");

    await SendMessageAsync("Hello");
    var first = _environment.FakeOllama.Requests.Last(item => item.Model == "gpt-oss:20b");
    Assert.AreEqual("high", first.Think);
    Assert.IsTrue(first.Seed is > 0);
    await Expect(Page.Locator(".activity-row[data-event-type=\"inference.profile-selected\"]"))
      .ToContainTextAsync($"Seed: {first.Seed}");
    await Expect(Page.Locator(".activity-row[data-event-type=\"inference.profile-selected\"]"))
      .ToContainTextAsync("Run ID:");

    await SendMessageAsync("Hello again");
    var second = _environment.FakeOllama.Requests.Last(item => item.Model == "gpt-oss:20b");
    Assert.IsTrue(second.Seed is > 0);
    Assert.AreNotEqual(first.Seed, second.Seed);

    using var replay = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
    {
      workspaceId = await ActiveWorkspaceIdAsync(),
      model = "gpt-oss:20b",
      message = "Hello",
      browserSessionId = "seed-reuse",
      seed = first.Seed
    });
    replay.EnsureSuccessStatusCode();
    var replayEvents = ParseSseEvents(await replay.Content.ReadAsStringAsync());
    Assert.IsTrue(replayEvents.Any(item => (string?)item["type"] == "response.completed"));
    Assert.AreEqual(first.Seed, _environment.FakeOllama.Requests.Last(item => item.Model == "gpt-oss:20b").Seed);

    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator("[data-settings-target=\"inference\"]").ClickAsync();
    await Page.Locator("#inference-thinking").SelectOptionAsync("max");
    await Page.Locator("#save-settings").ClickAsync();
    await Expect(Page.Locator("#save-status")).ToHaveTextAsync("Saved");
    await Page.Locator("#close-settings").ClickAsync();
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3.8:27b-gpu0");
    await SendMessageAsync("One more answer");
    Assert.AreEqual("xhigh", _environment.FakeOllama.Requests
      .Last(item => item.Model == "qwen3.8:27b-gpu0").Think);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SettingsKeepsStatusCenteredAndLinksSupervisorEffort()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator("[data-settings-target=\"models-routing\"]").ClickAsync();
    await Page.Locator("#settings-models details:has(#model-organization-list) > summary").ClickAsync();
    await Expect(Page.Locator(
      "#model-organization-list [data-model-organization-action=\"favorite\"]"
    ).First).ToHaveTextAsync(new Regex("^(Favorite|Remove favorite)$"));
    await Expect(Page.Locator(
      "#model-organization-list [data-model-organization-action=\"hidden\"]"
    ).First).ToHaveTextAsync(new Regex("^(Hide|Show)$"));

    await Page.Locator("[data-settings-target=\"providers\"]").ClickAsync();
    await Expect(Page.Locator(
      "#cloud-providers-list > .cloud-provider-card[data-provider=\"ollama-local\"] .ollama-web-search-settings"
    )).ToHaveCountAsync(1);
    await Expect(Page.Locator("#cloud-providers-list > .cloud-provider-card"))
      .ToHaveCountAsync(5);

    await Page.Locator("[data-settings-target=\"inference\"]").ClickAsync();
    await Page.Locator("#inference-profile-selector").SelectOptionAsync("supervisor");
    await Expect(Page.Locator("#inference-thinking")).ToBeDisabledAsync();
    Assert.AreEqual("dashed", await Page.Locator("#inference-thinking")
      .EvaluateAsync<string>("element => getComputedStyle(element).borderTopStyle"));
    await Page.Locator("#inference-phase-effort-link").ClickAsync();
    await Expect(Page.Locator("#settings-general")).ToHaveClassAsync(new Regex("active"));
    await Expect(Page.Locator("#phase-effort-settings"))
      .ToHaveClassAsync(new Regex("phase-effort-highlight"));
    await Expect(Page.Locator("#phase-effort-settings")).ToBeInViewportAsync();

    await Page.Locator("[data-settings-target=\"inference\"]").ClickAsync();
    await Page.Locator("#inference-profile-selector").SelectOptionAsync("general-chat");
    await Page.Locator("#inference-temperature").FillAsync("0.55");
    await Expect(Page.Locator("#settings-dirty")).ToBeVisibleAsync();
    await Expect(Page.Locator("#settings-dirty")).ToHaveTextAsync("Unsaved changes");
    await Page.Locator("#save-settings").ClickAsync();
    await Expect(Page.Locator("#save-status")).ToBeVisibleAsync();
    await Expect(Page.Locator("#save-status")).ToHaveTextAsync("Saved");
    await Expect(Page.Locator("#settings-dirty")).ToBeHiddenAsync();
    Assert.IsTrue(await Page.EvaluateAsync<bool>(
      """
      () => {
        const header = document.querySelector('#settings-dialog .dialog-header').getBoundingClientRect();
        const status = document.querySelector('#save-status').getBoundingClientRect();
        const center = box => (box.left + box.right) / 2;
        return Math.abs(center(header) - center(status)) < 3
          && parseFloat(getComputedStyle(document.querySelector('#save-status')).fontSize) >= 13;
      }
      """));
    await Page.Locator("#inference-temperature").FillAsync("0.56");
    await Expect(Page.Locator("#save-status")).ToBeHiddenAsync();
    await Expect(Page.Locator("#settings-dirty")).ToHaveTextAsync("Unsaved changes");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ConversationContextIsSentOnlyAsVisibleUserAssistantHistory()
  {
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "First message"
    );
    await SendMessageAsync(
      "Second message"
    );

    var requests = _environment.FakeOllama.Requests.Where(request => request.Messages.Count > 0).ToArray();
    Assert.HasCount(
      2,
      requests
    );
    var secondTarget = requests[1];
    Assert.HasCount(
      4,
      secondTarget.Messages
    );
    CollectionAssert.AreEqual(
      new[]
      {
        "system",
        "user",
        "assistant",
        "user"
      },
      secondTarget.Messages.Select(
        message => message.Role
      ).ToArray()
    );
    Assert.IsFalse(
      secondTarget.Messages.Any(
        message => message.Content.Contains(
          "Router model resolved",
          StringComparison.Ordinal
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ConversationContextTrimsOldestCompleteTurnsAndKeepsLatestMessage()
  {
    using var saveResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        Context = _environment.BaselineSettings.Context with
        {
          MaxConversationMessages = 2
        }
      }
    );
    saveResponse.EnsureSuccessStatusCode();
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "Oldest complete turn"
    );
    await SendMessageAsync(
      "Recent complete turn"
    );
    await SendMessageAsync(
      "Latest message must survive trimming"
    );

    var target = _environment.FakeOllama.Requests
      .Last(
        request => request.Stream
      );
    Assert.HasCount(
      4,
      target.Messages
    );
    Assert.IsFalse(
      target.Messages.Any(
        message => message.Content.Contains(
          "Oldest complete turn",
          StringComparison.Ordinal
        )
      )
    );
    Assert.IsTrue(
      target.Messages.Any(
        message => message.Content.Contains(
          "Recent complete turn",
          StringComparison.Ordinal
        )
      )
    );
    Assert.AreEqual(
      "Latest message must survive trimming",
      target.Messages.Last().Content
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"context.trimmed\"]"
      ).Last
    ).ToContainTextAsync(
      "2 older messages omitted"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ClickingComposerSurfaceFocusesMessageInput()
  {
    await Page.GotoAsync(
      "/"
    );
    var input = Page.Locator(
      "#message-input"
    );
    await input.BlurAsync();
    await Page.Locator(
      "#composer"
    ).ClickAsync(
      new()
      {
        Position = new Position
        {
          X = 12,
          Y = 12
        }
      }
    );

    await Expect(
      input
    ).ToBeFocusedAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  [DataRow(false)]
  [DataRow(true)]
  public async Task EditingUserMessageReplacesTurnAndTruncatesLaterContext(bool afterFailure)
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using (
      var history = await _environment.HttpClient.PutAsJsonAsync(
        $"api/workspaces/{workspaceId}/history",
        new
        {
          enabled = true
        }
      )
    )
    {
      history.EnsureSuccessStatusCode();
    }
    await Page.GotoAsync(
      "/"
    );
    if (afterFailure)
    {
      await StartMessageAsync("generic HTTP failure");
      await Expect(Page.Locator(".assistant-answer.error").Last).ToContainTextAsync("Reference:");
      await Expect(Page.Locator("#harness-selector")).ToBeEnabledAsync();
    }
    await SendMessageAsync(
      "First message"
    );
    await SendMessageAsync(
      "Second message"
    );
    await Page.Locator(
      ".message.user"
    ).Nth(afterFailure ? 1 : 0).GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Edit message",
        Exact = true
      }
    ).ClickAsync();
    var input = Page.Locator(
      "#message-input"
    );

    await Expect(
      input
    ).ToHaveJSPropertyAsync("value",
      "First message"
    );
    await Expect(
      input
    ).ToBeFocusedAsync();
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(afterFailure ? 1 : 0);
    await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(afterFailure ? 1 : 0);
    await Expect(Page.Locator("#cancel-message-edit")).ToBeHiddenAsync();
    await input.FillAsync(
      "First message edited"
    );
    var previousStreamingRequestCount = _environment.FakeOllama.Requests.Count(
      request => request.Stream
    );
    await input.PressAsync(
      "Enter"
    );
    await WaitUntilAsync(
      () => _environment.FakeOllama.Requests.Count(
        request => request.Stream
      ) > previousStreamingRequestCount,
      TimeSpan.FromSeconds(
        5
      )
    );
    await Expect(
      Page.Locator(
        ".message.assistant .activity"
      ).Last
    ).ToHaveAttributeAsync(
      "data-terminal",
      "true",
      new()
      {
        Timeout = 20_000
      }
    );
    await Expect(
      Page.Locator(
        ".message.assistant .activity"
      ).Last
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );

    await Expect(
      Page.Locator(
        ".message.user"
      )
    ).ToHaveCountAsync(
      afterFailure ? 2 : 1
    );
    await Expect(
      Page.Locator(
        ".message.user .message-content"
      ).Last
    ).ToHaveTextAsync(
      "First message edited"
    );
    var editedTarget = _environment.FakeOllama.Requests
      .Where(
        request => request.Stream
      )
      .Last();
    Assert.HasCount(
      2,
      editedTarget.Messages
    );
    Assert.AreEqual(
      "First message edited",
      editedTarget.Messages.Last().Content
    );

    using var sessionsResponse = await _environment.HttpClient.GetAsync(
      "api/sessions"
    );
    sessionsResponse.EnsureSuccessStatusCode();
    using var sessionsDocument = JsonDocument.Parse(
      await sessionsResponse.Content.ReadAsStringAsync()
    );
    var sessionId = sessionsDocument.RootElement.GetProperty(
      "recent"
    )[0].GetProperty(
      "id"
    ).GetString()!;
    using var sessionResponse = await _environment.HttpClient.GetAsync(
      $"api/sessions/{sessionId}?workspaceId={workspaceId}"
    );
    sessionResponse.EnsureSuccessStatusCode();
    using var sessionDocument = JsonDocument.Parse(
      await sessionResponse.Content.ReadAsStringAsync()
    );
    var persistedMessages = sessionDocument.RootElement.GetProperty(
      "messages"
    );
    Assert.AreEqual(
      afterFailure ? 4 : 2,
      persistedMessages.GetArrayLength(),
      "The replaced branch must not remain in persistent history."
    );
    Assert.AreEqual(
      "First message edited",
      persistedMessages[afterFailure ? 2 : 0].GetProperty("content").GetString()
    );
    Assert.AreEqual(
      persistedMessages[afterFailure ? 2 : 0].GetProperty("turnId").GetString(),
      persistedMessages[afterFailure ? 3 : 1].GetProperty("turnId").GetString(),
      "The persisted answer must remain correlated with its replacement prompt."
    );
    Assert.IsGreaterThan(
      0,
      persistedMessages[afterFailure ? 3 : 1].GetProperty("timeline").GetArrayLength(),
      "The replacement turn's visible activity must remain persisted."
    );

    var newConversationResponse = Page.WaitForResponseAsync(
      response => response.Url.EndsWith(
        "/api/sessions/new",
        StringComparison.Ordinal
      ) && response.Request.Method == "POST"
    );
    await Page.Locator("#new-conversation").ClickAsync();
    await newConversationResponse;
    await Expect(Page.Locator("#harness-selector")).ToBeEnabledAsync();
    await Page.Locator("#session-history").EvaluateAsync(
      "element => element.open = true"
    );
    var openResponse = Page.WaitForResponseAsync(
      response => response.Url.EndsWith(
        $"/api/sessions/{sessionId}/open",
        StringComparison.Ordinal
      ) && response.Request.Method == "POST"
    );
    await Page.Locator(
      $"#recent-sessions [data-session-id=\"{sessionId}\"] .session-entry-content"
    ).ClickAsync();
    await openResponse;
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(afterFailure ? 2 : 1);
    await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(afterFailure ? 2 : 1);
    await Expect(
      Page.Locator(".message.assistant [data-timeline-kind]").First
    ).ToBeAttachedAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RewindingMessageRestoresDraftAndKeepsSubmitControlsUsable()
  {
    await Page.SetViewportSizeAsync(
      1024,
      720
    );
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "Message to edit"
    );
    var editButton = Page.Locator(
      ".message.user"
    ).GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Edit message",
        Exact = true
      }
    );
    await editButton.ClickAsync();
    var cancelEdit = Page.Locator(
      "#cancel-message-edit"
    );
    await Expect(
      cancelEdit
    ).ToBeHiddenAsync();
    await Expect(Page.Locator("#message-input"))
      .ToHaveJSPropertyAsync("value", "Message to edit");
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(0);
    await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(0);
    Assert.IsTrue(await Page.EvaluateAsync<bool>(
      """
      () => {
        const composer = document.querySelector("#composer").getBoundingClientRect();
        const controls = document.querySelector(".composer-submit-actions").getBoundingClientRect();
        return controls.left >= composer.left && controls.right <= composer.right + 1
          && controls.bottom <= composer.bottom + 1;
      }
      """
    ));
    await Page.Locator(
      "#message-input"
    ).PressAsync(
      "Escape"
    );
    await Expect(
      cancelEdit
    ).ToBeHiddenAsync();
    await Expect(
      Page.Locator(
        "#send-button-label"
      )
    ).ToHaveTextAsync(
      "Send"
    );
    await Expect(Page.Locator("#message-input"))
      .ToHaveJSPropertyAsync("value", "Message to edit");
    await Page.Locator("#send-button").ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(1);
    await Expect(Page.Locator(".message.user .message-content"))
      .ToHaveTextAsync("Message to edit");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RejectedRewindKeepsTheOriginalConversationAndDraft()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var enabled = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspaceId}/history", new { enabled = true });
    enabled.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await SendMessageAsync("Original message before external replacement");
    var sessions = JsonNode.Parse(await _environment.HttpClient.GetStringAsync("api/sessions"))!;
    var id = sessions["recent"]![0]!["id"]!.GetValue<string>();
    using var replaced = await _environment.HttpClient.PutAsJsonAsync("api/sessions/current", new
    {
      sessionId = id,
      messages = new[] {
        new { role = "assistant", content = "Externally replaced history" },
        new { role = "user", content = "External replacement user turn" }
      },
      interactionMode = "chat",
      selectedModel = "alpha:latest",
      state = "completed"
    });
    replaced.EnsureSuccessStatusCode();
    var requests = _environment.FakeOllama.Requests.Count;
    await Page.Locator("#message-input").FillAsync("Edited draft must survive the conflict");
    var responseTask = Page.WaitForResponseAsync(response => response.Url.Contains("/api/history-files/rewind/", StringComparison.Ordinal));
    await Page.Locator(".message.user").First.GetByRole(AriaRole.Button, new() { Name = "Edit message", Exact = true }).ClickAsync();
    var response = await responseTask;
    Assert.AreEqual(400, response.Status);
    StringAssert.Contains(await response.TextAsync(), "session-edit-conflict");
    await Expect(Page.Locator("#message-input")).ToHaveJSPropertyAsync("value", "Edited draft must survive the conflict");
    await Expect(Page.Locator("#cancel-message-edit")).ToBeHiddenAsync();
    await Expect(Page.Locator("#send-button")).ToBeEnabledAsync();
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(1);
    await Expect(Page.Locator(".message.user")).ToContainTextAsync("Original message before external replacement");
    Assert.HasCount(requests, _environment.FakeOllama.Requests);
    var stored = JsonNode.Parse(await _environment.HttpClient.GetStringAsync($"api/sessions/{id}?workspaceId={workspaceId}"))!;
    Assert.AreEqual("Externally replaced history", stored["messages"]![0]!["content"]!.GetValue<string>());
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task TechnicalDetailsDefaultToHiddenAndCanBeEnabledFromGeneral()
  {
    using var current = await _environment.HttpClient.GetAsync("api/settings");
    current.EnsureSuccessStatusCode();
    var oldSettings = JsonNode.Parse(await current.Content.ReadAsStringAsync())!.AsObject();
    oldSettings.Remove("showTechnicalDetails");
    using var loaded = await _environment.HttpClient.PutAsJsonAsync("api/settings", oldSettings);
    loaded.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute run process");

    var technical = Page.Locator(".message.assistant > .activity").Last;
    await Expect(technical).ToBeHiddenAsync();
    await Expect(Page.Locator(".assistant-work .work-action", new() { HasText = "dotnet --version" })).ToBeVisibleAsync();

    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator("[data-settings-target=general]").ClickAsync();
    var preference = Page.GetByRole(AriaRole.Checkbox, new() { Name = "Show technical details in chat" });
    await Expect(preference).Not.ToBeCheckedAsync();
    await preference.CheckAsync();
    await Page.Locator("#save-settings").ClickAsync();
    await Expect(Page.Locator("#save-status")).ToHaveTextAsync("Saved");
    await Page.Locator("#close-settings").ClickAsync();
    await Expect(technical).ToBeVisibleAsync();
    await technical.Locator(":scope > summary").ClickAsync();
    await Expect(technical.Locator(".activity-group").First).ToBeVisibleAsync();

    await Page.ReloadAsync();
    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator("[data-settings-target=general]").ClickAsync();
    await Expect(preference).ToBeCheckedAsync();
    await preference.UncheckAsync();
    await Page.Locator("#save-settings").ClickAsync();
    await Expect(Page.Locator("#save-status")).ToHaveTextAsync("Saved");
    await Page.Locator("#close-settings").ClickAsync();
    await SendMessageAsync("execute run process");
    await Expect(technical).ToBeHiddenAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RendersMarkdownAndBlocksExecutableHtmlAndUnsafeUrls()
  {
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "markdown fixture for documentation"
    );
    var answer = Page.Locator(
      ".assistant-answer"
    );

    var cancel = Page.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Cancel active response",
        Exact = true
      }
    );
    await Expect(cancel).ToBeHiddenAsync(
      new()
      {
        Timeout = 15_000
      }
    );
    await Expect(
      Page.Locator(
        ".activity > summary"
      )
    ).ToContainTextAsync(
      "Completed"
    );
    await Expect(
      answer.Locator(
        "h1"
      )
    ).ToHaveTextAsync(
      "Heading"
    );
    await Expect(
      answer.Locator(
        "ul li"
      )
    ).ToHaveCountAsync(
      2
    );
    await Expect(
      answer.Locator(
        "pre"
      )
    ).ToContainTextAsync(
      "Console.WriteLine"
    );
    await Expect(
      answer.Locator(
        "table tbody tr"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      answer.Locator(
        "script"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.IsFalse(
      await Page.EvaluateAsync<bool>(
        "() => Boolean(window.__agenticInjected)"
      )
    );
    var unsafeLink = answer.Locator(
      "a",
      new()
      {
        HasText = "unsafe"
      }
    );
    Assert.IsNull(
      await unsafeLink.GetAttributeAsync(
        "href"
      )
    );
    Assert.AreEqual(
      "auto",
      await answer.Locator(
        "pre"
      ).EvaluateAsync<string>(
        "element => getComputedStyle(element).overflowX"
      )
    );
    Assert.AreEqual(
      "auto",
      await answer.Locator(
        "table"
      ).EvaluateAsync<string>(
        "element => getComputedStyle(element).overflowX"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task PlainAndHighlightedMarkdownBlocksKeepTheirOwnHeaders()
  {
    await Page.GotoAsync("/");
    await SendMessageAsync("plain code block layout");
    var answer = Page.Locator(".assistant-answer").Last;
    await Expect(answer.Locator(":scope > .code-block-header")).ToHaveCountAsync(0);
    await Expect(answer.Locator(":scope > .code-block")).ToHaveCountAsync(3);
    await Expect(answer.Locator(".code-block > .code-block-header .code-language"))
      .ToHaveTextAsync(new[] { "CODE", "TOOL-LOG", "C#" });
    await Expect(answer.Locator(".code-block > pre").Nth(0)).ToHaveTextAsync("first log line");
    await Expect(answer.Locator(".code-block > pre").Nth(1)).ToHaveTextAsync("second log line");
    await Expect(answer.Locator(".code-block > pre").Nth(2)).ToContainTextAsync("recognized language");
    await Expect(answer.Locator("p + .code-block").Nth(1)).ToContainTextAsync("second log line");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CopiesCompleteMarkdownAndIndividualCodeBlock()
  {
    await Page.AddInitScriptAsync(
      """
      Object.defineProperty(
        navigator,
        "clipboard",
        {
          configurable: true,
          value: {
            writeText: async text => {
              window.__copiedTexts ??= [];
              window.__copiedTexts.push(text);
            }
          }
        }
      );
      """
    );
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "markdown fixture for documentation"
    );
    var answer = Page.Locator(
      ".message.assistant"
    ).Last;

    await Expect(
      answer.Locator(
        ".code-language"
      )
    ).ToHaveTextAsync(
      "C#"
    );
    await answer.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Copy response",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      answer.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Response copied",
          Exact = true
        }
      )
    ).ToBeVisibleAsync();
    var copiedResponse = await Page.EvaluateAsync<string>(
      "() => window.__copiedTexts.at(-1)"
    );
    StringAssert.StartsWith(
      copiedResponse,
      "# Heading"
    );
    StringAssert.Contains(
      copiedResponse,
      "```csharp"
    );

    await answer.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Copy code C#",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      answer.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Code copied",
          Exact = true
        }
      )
    ).ToBeVisibleAsync();
    var copiedCode = await Page.EvaluateAsync<string>(
      "() => window.__copiedTexts.at(-1)"
    );
    StringAssert.Contains(
      copiedCode,
      "Console.WriteLine"
    );
    Assert.IsFalse(
      copiedCode.Contains(
        "```",
        StringComparison.Ordinal
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RendersHighlightedMarkdownAfterBufferedCompletion()
  {
    await Page.GotoAsync(
      "/"
    );
    await StartMessageAsync(
      "streaming markdown preview for documentation"
    );
    var answer = Page.Locator(
      ".assistant-answer"
    );

    await Expect(
      answer.Locator(
        "h1"
      )
    ).ToHaveTextAsync(
      "Live heading",
      new()
      {
        Timeout = 15_000
      }
    );
    await Expect(
      answer.Locator(
        "pre"
      )
    ).ToContainTextAsync(
      "\"active\""
    );
    await Expect(
      answer.Locator(
        "pre .jsonKey"
      ).First
    ).ToBeVisibleAsync();
    Assert.AreEqual(
      "rgb(156, 220, 254)",
      await answer.Locator(
        "pre .jsonKey"
      ).First.EvaluateAsync<string>(
        "element => getComputedStyle(element).color"
      )
    );
    await Expect(
      answer.Locator(
        ".code-language"
      )
    ).ToHaveTextAsync(
      "JSON"
    );
    await Expect(
      answer
    ).ToContainTextAsync(
      "Preview remained active."
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task MissingPrimaryFallsBackToGlobalDefault()
  {
    var intentions = _environment.BaselineSettings.Intentions.ToDictionary(
      pair => pair.Key,
      pair => pair.Value,
      StringComparer.Ordinal
    );
    intentions["documentation"] = intentions["documentation"] with
    {
      Model = "missing:latest"
    };
    using var saveResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        Intentions = intentions
      }
    );
    saveResponse.EnsureSuccessStatusCode();

    await Page.GotoAsync(
      "/"
    );
    await StartMessageAsync(
      "documentation request"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"target.model-fallback\"]"
      )
    ).ToContainTextAsync(
      "missing:latest"
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).ToContainTextAsync(
      "Hello from alpha:latest"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task MissingPrimaryUsesIntentionFallbackBeforeGlobalDefault()
  {
    var intentions = _environment.BaselineSettings.Intentions.ToDictionary(
      pair => pair.Key,
      pair => pair.Value,
      StringComparer.Ordinal
    );
    intentions["documentation"] = intentions["documentation"] with
    {
      Model = "missing-primary:latest",
      FallbackModel = "beta:code"
    };
    using var saveResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        Intentions = intentions
      }
    );
    saveResponse.EnsureSuccessStatusCode();

    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "documentation request with configured fallback"
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).ToContainTextAsync(
      "Hello from beta:code"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"target.model-fallback\"]"
      )
    ).ToContainTextAsync(
      "missing-primary:latest"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NoAvailableConfiguredModelReturnsStructuredResolutionError()
  {
    var intentions = _environment.BaselineSettings.Intentions.ToDictionary(
      pair => pair.Key,
      pair => pair.Value,
      StringComparer.Ordinal
    );
    intentions["documentation"] = intentions["documentation"] with
    {
      Model = "missing-primary:latest",
      FallbackModel = "missing-fallback:latest"
    };
    using var saveResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        DefaultModel = "missing-default:latest",
        Intentions = intentions
      }
    );
    saveResponse.EnsureSuccessStatusCode();

    await Page.GotoAsync(
      "/"
    );
    await StartMessageAsync(
      "documentation request with no available model"
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).ToContainTextAsync(
      "No installed model could be resolved"
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).ToContainTextAsync(
      "Reference:"
    );
    await Expect(
      Page.Locator(
        ".activity-row.warning"
      ).Last
    ).ToContainTextAsync(
      "target-model-resolution"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GenericHttpFailureDoesNotTriggerResidentModelEviction()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "docs:latest"
    );
    await SendMessageAsync("Warm the selected documentation model");
    _environment.FakeOllama.Reset();
    await SendMessageAsync(
      "generic HTTP failure"
    );
    await Expect(
      Page.Locator(
        ".activity > summary"
      ).Last
    ).ToContainTextAsync(
      "Failed"
    );
    var technicalDetails = Page.Locator(".message.assistant .activity").Last;
    await Expect(technicalDetails).Not.ToHaveAttributeAsync("open", string.Empty);
    var technicalSummary = Page.Locator(".message.assistant .activity > summary").Last;
    await technicalSummary.FocusAsync();
    await technicalSummary.PressAsync("Enter");
    await Expect(technicalDetails).ToHaveAttributeAsync("open", string.Empty);
    var errorGroup = technicalDetails.Locator(".activity-group.warning").Last;
    await Expect(errorGroup).ToBeVisibleAsync();
    await Expect(errorGroup).Not.ToHaveAttributeAsync("open", string.Empty);
    await Expect(
      Page.Locator(
        "[data-event-type=\"memory-pressure-detected\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.KeepAlive == 0
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task FailedAssistantOutputIsExcludedFromLaterTargetContext()
  {
    await Page.GotoAsync(
      "/"
    );
    await StartMessageAsync(
      "generic HTTP failure"
    );
    await Expect(
      Page.Locator(
        ".activity > summary"
      )
    ).ToContainTextAsync(
      "Failed"
    );
    var failedText = await Page.Locator(
      ".assistant-answer"
    ).InnerTextAsync();
    await SendMessageAsync(
      "Message after failed response"
    );
    var target = _environment.FakeOllama.Requests
      .Last(
        request => request.Stream
      );
    Assert.HasCount(2, target.Messages);
    Assert.IsFalse(
      target.Messages.Any(
        message => message.Content.Contains(
          failedText,
          StringComparison.Ordinal
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SettingsShowModelStatusesAndModelTestBypassesConversationRouter()
  {
    var intentions = _environment.BaselineSettings.Intentions.ToDictionary(
      pair => pair.Key,
      pair => pair.Value,
      StringComparer.Ordinal
    );
    intentions["documentation"] = intentions["documentation"] with
    {
      Model = "missing-diagnostic:latest",
      FallbackModel = "unused:latest"
    };
    using var saveResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        DefaultModel = "default",
        Intentions = intentions
      }
    );
    saveResponse.EnsureSuccessStatusCode();
    await Page.GotoAsync(
      "/"
    );
    await OpenSettingsAsync();

    await Expect(
      Page.Locator(
        ".model-diagnostic-row",
        new()
        {
          HasText = "Router"
        }
      )
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator(
        ".model-diagnostic-row:has(> span:first-child:text-is(\"Default\"))"
      )
    ).ToContainTextAsync(
      "Misconfigured"
    );
    await Expect(
      Page.Locator(
        ".model-diagnostic-row",
        new()
        {
          HasText = "documentation · primary"
        }
      )
    ).ToContainTextAsync(
      "Unavailable"
    );
    await Expect(
      Page.Locator(
        ".model-diagnostic-row",
        new()
        {
          HasText = "documentation · fallback"
        }
      )
    ).ToContainTextAsync(
      "Installed"
    );

    await Page.Locator(
      "#model-test-selector"
    ).SelectOptionAsync(
      "unused:latest"
    );
    await Page.Locator(
      "#test-model"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#model-test-result"
      )
    ).ToContainTextAsync(
      "TTFT"
    );
    await Expect(
      Page.Locator(
        "#model-test-result"
      )
    ).ToContainTextAsync(
      "Total duration"
    );
    await Expect(
      Page.Locator(
        ".message"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.HasCount(
      1,
      _environment.FakeOllama.Requests
    );
    Assert.IsTrue(
      _environment.FakeOllama.Requests[0].Stream
    );
    Assert.StartsWith("MODEL_TPS_PROBE_V2:",
      _environment.FakeOllama.Requests[0].Messages.Last().Content);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ModelTestAllowsColdStartWithinConfiguredGenerationTimeout()
  {
    using var saveResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        Runtime = _environment.BaselineSettings.Runtime with
        {
          GenerationTimeoutSeconds = 30
        }
      }
    );
    saveResponse.EnsureSuccessStatusCode();
    _environment.FakeOllama.DelayNextModelTestResponse(
      TimeSpan.FromSeconds(
        16
      )
    );

    await Page.GotoAsync(
      "/"
    );
    await OpenSettingsAsync();
    await Page.Locator(
      "#model-test-selector"
    ).SelectOptionAsync(
      "unused:latest"
    );
    await Page.Locator(
      "#test-model"
    ).ClickAsync();

    await Expect(
      Page.Locator(
        "#model-test-result"
      )
    ).ToContainTextAsync(
      "Completed",
      new()
      {
        Timeout = 25_000
      }
    );
    await Expect(
      Page.Locator(
        "#model-test-result"
      )
    ).Not.ToContainTextAsync(
      "Failed"
    );
    Assert.HasCount(
      1,
      _environment.FakeOllama.Requests
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ShowsRuntimeMemoryAndReportsResidentRoutingDisabled()
  {
    var settings = await GetSettingsJsonAsync();
    settings["defaultGpu"] = "ollama:0";
    using (var saved = await PutSettingsJsonAsync(settings))
    {
      saved.EnsureSuccessStatusCode();
    }
    await Page.GotoAsync(
      "/"
    );
    using var runtimeResponse = await _environment.HttpClient.GetAsync(
      "api/runtime/status"
    );
    runtimeResponse.EnsureSuccessStatusCode();
    using var runtimeDocument = JsonDocument.Parse(
      await runtimeResponse.Content.ReadAsStringAsync()
    );
    var runtimeDevices = runtimeDocument.RootElement
      .GetProperty("devices")
      .EnumerateArray()
      .Select(
        device => new
        {
          Id = device.GetProperty("id").GetString() ?? string.Empty,
          Name = device.GetProperty("name").GetString() ?? string.Empty
        }
      ).ToArray();
    await Expect(
      Page.Locator(
        "#runtime-summary"
      )
    ).ToContainTextAsync(
      "RAM"
    );
    await Page.Locator(
      "#runtime-summary"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#runtime-memory-list .runtime-row.system [role=\"progressbar\"]"
      )
    ).ToHaveCountAsync(
      1,
      new()
      {
        Timeout = 5_000
      }
    );
    Assert.IsGreaterThanOrEqualTo(
      12,
      await Page.Locator(
        "#runtime-summary"
      ).EvaluateAsync<double>(
        "element => Number.parseFloat(getComputedStyle(element).fontSize)"
      )
    );
    await Expect(
      Page.Locator(
        "#runtime-model-summary"
      )
    ).Not.ToBeEmptyAsync();
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-gpu-card"
      ).First
    ).ToBeVisibleAsync();
    Assert.IsGreaterThanOrEqualTo(
      Math.Max(
        1,
        runtimeDevices.Length
      ),
      await Page.Locator(
        "#runtime-model-list .loaded-model-gpu-card"
      ).CountAsync()
    );
    foreach (var device in runtimeDevices)
    {
      await Expect(
        Page.Locator(
          $"#runtime-model-list .loaded-model-gpu-card[data-device-id=\"{device.Id}\"]"
        )
      ).ToHaveCountAsync(
        1
      );
    }
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-gpu-card"
      ).First
    ).ToContainTextAsync(
      "Ollama Model VRAM Allocation"
    );
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-gpu-card"
      ).First
    ).ToContainTextAsync(
      "Adapter VRAM Used"
    );
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-gpu-card"
      ).First
    ).ToContainTextAsync(
      "Requested Context Window"
    );
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-gpu-card"
      ).First
    ).ToContainTextAsync(
      "Estimated Context/Runtime Memory"
    );
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-metric[title]"
      ).Filter(
        new() { HasText = "Estimated Context/Runtime Memory" }
      ).First
    ).ToHaveAttributeAsync(
      "title",
      new Regex("KV cache.*runtime buffers", RegexOptions.IgnoreCase)
    );
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-summary"
      )
    ).ToContainTextAsync(
      "Sys RAM Used by Model"
    );
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-summary"
      )
    ).ToContainTextAsync(
      "Allocated Context Windows"
    );
    if (
      runtimeDocument.RootElement.GetProperty(
        "loadedModels"
      ).GetArrayLength() > 0
    )
    {
      await Expect(
        Page.Locator(
          "#runtime-model-list .loaded-model-placement"
        ).First
      ).ToContainTextAsync(
        "Observed:"
      );
      await Expect(
        Page.Locator(
          "#runtime-model-list .loaded-model-placement"
        ).First
      ).ToContainTextAsync(
        "Configured:"
      );
    }
    var placedDeviceIds = runtimeDocument.RootElement.GetProperty(
      "loadedModels"
    ).EnumerateArray().Select(
      model => model.GetProperty(
        "observedGpuId"
      ).GetString()
    ).Where(
      id => !string.IsNullOrWhiteSpace(
        id
      )
    ).ToHashSet(
      StringComparer.Ordinal
    );
    var emptyDevice = runtimeDevices.FirstOrDefault(
      device => !placedDeviceIds.Contains(
        device.Id
      )
    );
    if (emptyDevice is not null)
    {
      var emptyCard = Page.Locator(
        $"#runtime-model-list .loaded-model-gpu-card[data-device-id=\"{emptyDevice.Id}\"]"
      );
      await emptyCard.Locator(
        ".loaded-model-details > summary"
      ).ClickAsync();
      await Expect(
        emptyCard.Locator(
          ".loaded-model-details-content"
        )
      ).ToContainTextAsync("No loaded model reported by Ollama.");
    }
    await Expect(
      Page.Locator(
        "#runtime-details #resident-model-status, "
          + "#runtime-details #runtime-usage-summary, "
          + "#runtime-details .runtime-diagnostic-summary"
      )
    ).ToHaveCountAsync(0);
    await Page.Locator(
      "#messages"
    ).ClickAsync(
      new()
      {
        Position = new()
        {
          X = 10,
          Y = 10
        }
      }
    );
    Assert.IsFalse(
      await Page.Locator(
        "#runtime-details"
      ).EvaluateAsync<bool>(
        "element => element.open"
      )
    );

    using var response = await _environment.HttpClient.GetAsync(
      "api/runtime/status"
    );
    response.EnsureSuccessStatusCode();
    using var document = JsonDocument.Parse(
      await response.Content.ReadAsStringAsync()
    );
    var root = document.RootElement;
    Assert.AreEqual(
      "available",
      root.GetProperty(
        "systemMemory"
      ).GetProperty(
        "status"
      ).GetString()
    );
    Assert.AreEqual(
      "disabled",
      root.GetProperty("residentModel").GetProperty("state").GetString()
    );

    var availableGpuCount = 0;

    foreach (var device in root.GetProperty(
      "devices"
    ).EnumerateArray())
    {
      if (device.GetProperty(
        "usedDedicatedMemoryBytes"
      ).ValueKind == JsonValueKind.Null)
      {
        Assert.AreEqual(
          JsonValueKind.Null,
          device.GetProperty(
            "usedPercent"
          ).ValueKind
        );
      }
      else
      {
        availableGpuCount++;
      }
    }

    await Expect(
      Page.Locator(
        "#runtime-memory-list .runtime-row.gpu [role=\"progressbar\"]"
      )
    ).ToHaveCountAsync(
      availableGpuCount
    );

    Assert.IsFalse(
      _environment.FakeOllama.AllRequests.Any(
        request => request.Model == "router:latest"
          && request.KeepAlive == -1
          && request.ContextTokens == 8_192
          && request.Messages.Count == 0
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RendersMixedNvidiaAndAmdTelemetryWithObservedPlacement()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#runtime-summary"
    ).ClickAsync();
    await Page.EvaluateAsync(
      "runtime => renderRuntimeStatus(runtime)",
      new
      {
        systemMemory = new
        {
          totalBytes = 80L * 1024 * 1024 * 1024,
          usedBytes = 24L * 1024 * 1024 * 1024,
          usedPercent = 30d,
          status = "available",
          diagnostic = (string?)null
        },
        devices = new object[]
        {
          new
          {
            id = "GPU-nvidia-fixture",
            name = "NVIDIA GeForce RTX 4090",
            manufacturer = "NVIDIA",
            totalDedicatedMemoryBytes = 24L * 1024 * 1024 * 1024,
            usedDedicatedMemoryBytes = 600L * 1024 * 1024,
            usedPercent = 2.44d,
            status = "available",
            diagnostic = "NVIDIA SMI fixture.",
            ollamaIndex = 0,
            backend = "cuda",
            backendIndex = 0
          },
          new
          {
            id = "dxgi-amd-fixture",
            name = "AMD Radeon RX 7900 XTX",
            manufacturer = "AMD",
            totalDedicatedMemoryBytes = 24L * 1024 * 1024 * 1024,
            usedDedicatedMemoryBytes = 18_500L * 1024 * 1024,
            usedPercent = 75.28d,
            status = "available",
            diagnostic = "Windows GPU performance counter fixture.",
            ollamaIndex = (int?)null,
            backend = "rocm",
            backendIndex = 0
          }
        },
        devicesStatus = "available",
        devicesDiagnostic = (string?)null,
        loadedModels = new object[]
        {
          new
          {
            name = "mixed-vendor-model",
            totalSizeBytes = 20L * 1024 * 1024 * 1024,
            vramSizeBytes = 20L * 1024 * 1024 * 1024,
            estimatedRamSizeBytes = 0,
            processor = "gpu",
            actualContextTokens = 131_072,
            gpuName = "AMD Radeon RX 7900 XTX",
            configuredGpu = "ollama:0",
            configuredGpuIndex = 0,
            configuredGpuName = "NVIDIA GeForce RTX 4090",
            observedGpuId = "dxgi-amd-fixture",
            observedBackend = "rocm",
            observedBackendIndex = 0,
            placementStatus = "observed",
            placementDiagnostic = "Local Ollama runner modules identify the ROCm backend."
          }
        },
        loadedModelsStatus = "available",
        loadedModelsDiagnostic = (string?)null,
        warnings = Array.Empty<string>()
      }
    );

    await Expect(
      Page.Locator(
        "#runtime-memory-list .runtime-row.gpu"
      )
    ).ToHaveCountAsync(
      2
    );
    var amdCard = Page.Locator(
      "#runtime-model-list .loaded-model-gpu-card[data-device-id=\"dxgi-amd-fixture\"]"
    );
    await Expect(
      amdCard
    ).ToContainTextAsync(
      "ROCm 0"
    );
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-gpu-card[data-device-id=\"GPU-nvidia-fixture\"]"
      )
    ).ToContainTextAsync(
      "CUDA 0"
    );
    await amdCard.Locator(
      ".loaded-model-details > summary"
    ).ClickAsync();
    await Expect(
      amdCard.Locator(
        ".loaded-model-placement"
      )
    ).ToContainTextAsync(
      "Observed: ROCm 0 · AMD Radeon RX 7900 XTX"
    );
    await Expect(
      amdCard.Locator(
        ".loaded-model-placement"
      )
    ).ToContainTextAsync(
      "Configured: CUDA 0 · NVIDIA GeForce RTX 4090"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RendersCombinedVulkanAllocationWithoutDoubleCountingAdapterUsage()
  {
    const long gib = 1024L * 1024 * 1024;
    await Page.GotoAsync("/");
    await Page.Locator("#runtime-summary").ClickAsync();
    await Page.EvaluateAsync(
      "runtime => renderRuntimeStatus(runtime)",
      new
      {
        systemMemory = new
        {
          totalBytes = 80L * gib,
          usedBytes = 48L * gib,
          usedPercent = 60d,
          status = "available",
          diagnostic = (string?)null
        },
        devices = new object[]
        {
          new
          {
            id = "GPU-nvidia-vulkan-fixture",
            name = "NVIDIA GeForce RTX 4090",
            manufacturer = "NVIDIA",
            totalDedicatedMemoryBytes = 24L * gib,
            usedDedicatedMemoryBytes = 35L * gib / 2,
            usedPercent = 72.92d,
            status = "available",
            diagnostic = "Adapter-wide fixture.",
            ollamaIndex = 0,
            backend = "cuda",
            backendIndex = 0
          },
          new
          {
            id = "dxgi-amd-vulkan-fixture",
            name = "AMD Radeon RX 7900 XTX",
            manufacturer = "AMD",
            totalDedicatedMemoryBytes = 239L * gib / 10,
            usedDedicatedMemoryBytes = 39L * gib / 2,
            usedPercent = 81.59d,
            status = "available",
            diagnostic = "Adapter-wide fixture.",
            ollamaIndex = (int?)null,
            backend = "rocm",
            backendIndex = 0
          }
        },
        devicesStatus = "available",
        devicesDiagnostic = (string?)null,
        loadedModels = new object[]
        {
          new
          {
            name = "gemma4:31b",
            totalSizeBytes = 205L * gib / 10,
            vramSizeBytes = 205L * gib / 10,
            estimatedRamSizeBytes = 0,
            processor = "gpu",
            requestedContextTokens = 131_072,
            actualContextTokens = 262_144,
            configuredGpu = "vulkan:prefer:cuda:0",
            observedGpuId = (string?)null,
            observedBackend = "vulkan",
            observedBackendIndex = (int?)null,
            placementStatus = "partial",
            placementDiagnostic = "The Vulkan backend was observed; its physical split was not reported."
          }
        },
        loadedModelsStatus = "available",
        loadedModelsDiagnostic = (string?)null,
        warnings = Array.Empty<string>()
      }
    );

    await Expect(Page.Locator("#runtime-model-summary")).ToHaveTextAsync(
      "20.5 GB allocated by models · 47.9 GB physical VRAM"
    );
    await Expect(Page.Locator("#runtime-model-summary")).Not.ToContainTextAsync(
      "37.0 GB"
    );
    var vulkanCard = Page.Locator(
      "#runtime-model-list .loaded-model-gpu-card[data-device-id=\"backend-vulkan\"]"
    );
    await Expect(vulkanCard).ToContainTextAsync(
      "Vulkan combined allocation · physical split not reported"
    );
    await Expect(vulkanCard).ToContainTextAsync(
      "Ollama Model VRAM Allocation20.5 GB"
    );
    await Expect(vulkanCard).ToContainTextAsync(
      "Adapter VRAM Usedn/d"
    );
    await Expect(vulkanCard).ToContainTextAsync(
      "Requested Context Window131,072 tokens"
    );
    await Expect(
      vulkanCard.Locator(".loaded-model-metric").Filter(
        new() { HasText = "Requested Context Window" }
      )
    ).ToHaveAttributeAsync(
      "title",
      new Regex("requested by Agentic Router", RegexOptions.IgnoreCase)
    );
    await Expect(vulkanCard).Not.ToContainTextAsync("tokens allocated ·");
    Assert.IsFalse(
      await Page.Locator("#runtime-details .runtime-popover")
        .EvaluateAsync<bool>("element => element.scrollHeight > element.clientHeight + 1"),
      "The runtime memory panel must size to its contents without an internal scrollbar."
    );
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-gpu-card[data-device-id=\"GPU-nvidia-vulkan-fixture\"]"
      )
    ).ToContainTextAsync("Adapter VRAM Used17.5 GB");
    await Expect(
      Page.Locator(
        "#runtime-model-list .loaded-model-gpu-card[data-device-id=\"dxgi-amd-vulkan-fixture\"]"
      )
    ).ToContainTextAsync("Adapter VRAM Used19.5 GB");
    await Expect(Page.Locator("#runtime-model-list")).Not.ToContainTextAsync(
      "System/Driver VRAM"
    );
    await Expect(Page.Locator("#runtime-model-list")).Not.ToContainTextAsync(
      "Context Share"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task OffersGenericPerDeviceCombinedVulkanSelections()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#open-settings").ClickAsync();
    await Expect(Page.Locator("#default-gpu-help")).ToContainTextAsync(
      "explicit model affinity takes precedence"
    );
    var options = await Page.EvaluateAsync<JsonElement>(
      """
      () => {
        const previous = state.devices;
        try {
          state.devices = [
            {
              id: "auto",
              name: "Auto",
              isAuto: true,
              available: true,
              affinitySelectable: true
            },
            {
              id: "GPU-nvidia-fixture",
              name: "NVIDIA GeForce RTX 4090",
              isAuto: false,
              available: true,
              affinitySelectable: true,
              ollamaIndex: 0,
              backend: "cuda",
              backendIndex: 0
            },
            {
              id: "dxgi-amd-fixture",
              name: "AMD Radeon RX 7900 XTX",
              isAuto: false,
              available: true,
              affinitySelectable: true,
              backend: "rocm",
              backendIndex: 0
            }
          ];
          return gpuOptions(false, "rocm:0");
        } finally {
          state.devices = previous;
        }
      }
      """
    );
    var values = options.EnumerateArray().Select(
      option => option.GetProperty("value").GetString()
    ).ToArray();
    CollectionAssert.Contains(values, "ollama:0");
    CollectionAssert.Contains(values, "rocm:0");
    CollectionAssert.Contains(values, "vulkan:all");
    CollectionAssert.Contains(values, "vulkan:prefer:cuda:0");
    CollectionAssert.Contains(values, "vulkan:prefer:rocm:0");
    Assert.IsTrue(
      options.EnumerateArray().Any(
        option => option.GetProperty("label").GetString()
          == "ROCm 0 · AMD Radeon RX 7900 XTX"
      )
    );
    Assert.IsTrue(
      options.EnumerateArray().Any(
        option => option.GetProperty("label").GetString()
          == "Vulkan combined · prioritize NVIDIA GeForce RTX 4090"
      )
    );
    Assert.IsTrue(
      options.EnumerateArray().Any(
        option => option.GetProperty("label").GetString()
          == "Vulkan combined · prioritize AMD Radeon RX 7900 XTX"
      )
    );

    var sameBackendValues = await Page.EvaluateAsync<string[]>(
      """
      () => {
        const previous = state.devices;
        try {
          state.devices = [
            {
              id: "GPU-first",
              name: "First Vulkan-capable GPU",
              isAuto: false,
              available: true,
              affinitySelectable: true,
              backend: "cuda",
              backendIndex: 0
            },
            {
              id: "GPU-second",
              name: "Second Vulkan-capable GPU",
              isAuto: false,
              available: true,
              affinitySelectable: true,
              backend: "cuda",
              backendIndex: 1
            }
          ];
          return gpuOptions(false).map(option => option.value);
        } finally {
          state.devices = previous;
        }
      }
      """
    );
    CollectionAssert.Contains(sameBackendValues, "vulkan:all");
    CollectionAssert.Contains(sameBackendValues, "vulkan:prefer:cuda:0");
    CollectionAssert.Contains(sameBackendValues, "vulkan:prefer:cuda:1");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task OllamaRuntimeProfilesResolveAnalyzeMeasurePersistAndRestore()
  {
    using var profilesResponse = await _environment.HttpClient.GetAsync(
      "api/runtime/profiles"
    );
    profilesResponse.EnsureSuccessStatusCode();
    using var profilesDocument = JsonDocument.Parse(
      await profilesResponse.Content.ReadAsStringAsync()
    );
    var profiles = profilesDocument.RootElement;
    Assert.AreEqual(
      8_192,
      profiles.GetProperty(
        "roleDefaults"
      ).GetProperty(
        "residentCoordinator"
      ).GetProperty(
        "contextTokens"
      ).GetInt32()
    );
    Assert.IsFalse(
      profiles.GetProperty(
        "sharedModelWarnings"
      ).EnumerateArray().Any(
        warning => warning.GetProperty(
          "model"
        ).GetString() == "router:latest"
      )
    );

    var loadedBefore = _environment.FakeOllama.LoadedModels.Order(
      StringComparer.Ordinal
    ).ToArray();
    using var analyzeResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/runtime/profiles/analyze",
      new
      {
        model = "alpha:latest",
        role = "primary"
      }
    );
    analyzeResponse.EnsureSuccessStatusCode();
    using var analyzeDocument = JsonDocument.Parse(
      await analyzeResponse.Content.ReadAsStringAsync()
    );
    Assert.IsFalse(
      analyzeDocument.RootElement.GetProperty(
        "loadedModelChanged"
      ).GetBoolean()
    );
    CollectionAssert.AreEqual(
      loadedBefore,
      _environment.FakeOllama.LoadedModels.Order(
        StringComparer.Ordinal
      ).ToArray()
    );

    using var deniedMeasurement = await _environment.HttpClient.PostAsJsonAsync(
      "api/runtime/profiles/measure",
      new
      {
        model = "alpha:latest",
        role = "modelTest",
        contextCandidates = new[]
        {
          4_096
        },
        permissionGranted = false,
        runMinimalRequest = false
      }
    );
    Assert.AreEqual(
      (HttpStatusCode)428,
      deniedMeasurement.StatusCode
    );

    using var measurementResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/runtime/profiles/measure",
      new
      {
        model = "alpha:latest",
        role = "modelTest",
        contextCandidates = new[]
        {
          4_096
        },
        permissionGranted = true,
        runMinimalRequest = false
      }
    );
    measurementResponse.EnsureSuccessStatusCode();
    using var measurementDocument = JsonDocument.Parse(
      await measurementResponse.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      4_096,
      measurementDocument.RootElement.GetProperty(
        "measurement"
      ).GetProperty(
        "actualContext"
      ).GetInt32()
    );
    Assert.IsFalse(
      measurementDocument.RootElement.GetProperty(
        "measurement"
      ).GetProperty(
        "stale"
      ).GetBoolean()
    );
    Assert.IsFalse(
      measurementDocument.RootElement.GetProperty(
        "priorResidentRestored"
      ).GetBoolean()
    );
    CollectionAssert.AreEquivalent(
      loadedBefore,
      _environment.FakeOllama.LoadedModels.ToArray()
    );
    var measurementPath = Path.Combine(
      _environment.DataDirectory,
      "runtime-profiles",
      "ollama-model-memory.json"
    );
    Assert.IsTrue(
      File.Exists(
        measurementPath
      )
    );
    var measurementStore = JsonNode.Parse(
      await File.ReadAllTextAsync(
        measurementPath
      )
    )!.AsObject();
    var originalMeasurement = measurementStore["records"]![0]!.DeepClone();

    foreach (var identityField in new[]
    {
      "digest",
      "ollamaVersion",
      "hardwareSignature",
      "runtimeSettingSignature"
    })
    {
      measurementStore["records"]![0] = originalMeasurement.DeepClone();
      measurementStore["records"]![0]![identityField] =
        $"stale-{identityField}";
      await File.WriteAllTextAsync(
        measurementPath,
        measurementStore.ToJsonString(
          TestJson.Options
        )
      );
      using var staleResponse = await _environment.HttpClient.GetAsync(
        "api/runtime/profiles"
      );
      staleResponse.EnsureSuccessStatusCode();
      using var staleDocument = JsonDocument.Parse(
        await staleResponse.Content.ReadAsStringAsync()
      );
      Assert.IsTrue(
        staleDocument.RootElement.GetProperty(
          "measurements"
        )[0].GetProperty(
          "stale"
        ).GetBoolean(),
        $"Expected {identityField} to invalidate the measurement."
      );
    }

    measurementStore["records"]![0] = originalMeasurement;
    await File.WriteAllTextAsync(
      measurementPath,
      measurementStore.ToJsonString(
        TestJson.Options
      )
    );

    using var yamlResponse = await _environment.HttpClient.GetAsync(
      "api/settings/yaml"
    );
    yamlResponse.EnsureSuccessStatusCode();
    var yaml = await yamlResponse.Content.ReadAsStringAsync();
    StringAssert.Contains(
      yaml,
      "ollama_runtime:"
    );
    Assert.DoesNotContain(
      "hardwareSignature",
      yaml
    );
    Assert.DoesNotContain(
      "ollama-model-memory",
      yaml
    );

    var runtimeOverride = new TestOllamaModelRuntimeOverride(
      "ollama-local",
      "router:latest",
      "digest-router:latest",
      new Dictionary<string, TestOllamaRoleRuntimeSettings>(
        StringComparer.Ordinal
      )
      {
        ["residentCoordinator"] = new(12_288, -1, 1_024)
      }
    );
    using var saveResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        OllamaRuntime = _environment.BaselineSettings.OllamaRuntime with
        {
          ModelOverrides =
          [
            runtimeOverride
          ]
        }
      }
    );
    saveResponse.EnsureSuccessStatusCode();
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "router:latest"
          && request.KeepAlive == -1
          && request.ContextTokens == 12_288
          && request.Messages.Count == 0
      )
    );
    using var overrideYamlResponse = await _environment.HttpClient.GetAsync(
      "api/settings/yaml"
    );
    overrideYamlResponse.EnsureSuccessStatusCode();
    var overrideYaml = await overrideYamlResponse.Content.ReadAsStringAsync();
    StringAssert.Contains(
      overrideYaml,
      "model_overrides:"
    );
    StringAssert.Contains(
      overrideYaml,
      "digest-router:latest"
    );
    using var overrideRoundTrip = await _environment.HttpClient.PutAsJsonAsync(
      "api/settings/yaml",
      new
      {
        yaml = overrideYaml
      }
    );
    Assert.AreEqual(
      HttpStatusCode.OK,
      overrideRoundTrip.StatusCode,
      await overrideRoundTrip.Content.ReadAsStringAsync()
    );

    using var statusResponse = await _environment.HttpClient.GetAsync(
      "api/runtime/status"
    );
    statusResponse.EnsureSuccessStatusCode();
    using var statusDocument = JsonDocument.Parse(
      await statusResponse.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "disabled",
      statusDocument.RootElement.GetProperty("residentModel")
        .GetProperty("state")
        .GetString()
    );
    _environment.FakeOllama.SetLoadedModelContext(
      "router:latest",
      4_096
    );
    using var mismatchResponse = await _environment.HttpClient.GetAsync(
      "api/runtime/status"
    );
    mismatchResponse.EnsureSuccessStatusCode();
    using var mismatchDocument = JsonDocument.Parse(
      await mismatchResponse.Content.ReadAsStringAsync()
    );
    Assert.IsTrue(
      mismatchDocument.RootElement.GetProperty(
        "warning"
      ).GetBoolean()
    );
    Assert.IsTrue(
      mismatchDocument.RootElement.GetProperty(
        "loadedModels"
      ).EnumerateArray().Any(
        model => model.GetProperty(
          "name"
        ).GetString() == "router:latest"
          && model.GetProperty(
            "profileStatus"
          ).GetString() == "context-mismatch"
      )
    );

    var reloadedOverride = runtimeOverride with
    {
      Overrides = new Dictionary<string, TestOllamaRoleRuntimeSettings>(
        StringComparer.Ordinal
      )
      {
        ["residentCoordinator"] = new(16_384, -1, 1_024)
      }
    };
    using var reloadResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        OllamaRuntime = _environment.BaselineSettings.OllamaRuntime with
        {
          ModelOverrides =
          [
            reloadedOverride
          ]
        }
      }
    );
    reloadResponse.EnsureSuccessStatusCode();
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "router:latest"
          && request.KeepAlive == 0
      )
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "router:latest"
          && request.KeepAlive == -1
          && request.ContextTokens == 16_384
      )
    );

    await Page.GotoAsync(
      "/"
    );
    await OpenSettingsAsync();
    await Page.Locator(
      "[data-settings-target=\"ollama-context\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#runtime-role-profiles"
      )
    ).Not.ToContainTextAsync(
      "Resident coordinator"
    );
    var memoryPolicy = Page.Locator(
      ".runtime-profile-subsection",
      new()
      {
        Has = Page.GetByText(
          "Memory policy",
          new()
          {
            Exact = true
          }
        )
      }
    );
    await Expect(
      Page.Locator(
        "#runtime-memory-device-policies"
      )
    ).ToBeHiddenAsync();
    await memoryPolicy.Locator(
      "summary"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#runtime-memory-device-policies"
      )
    ).ToBeVisibleAsync();
    await Expect(
      Page.Locator(
        "#runtime-profile-result"
      )
    ).ToContainTextAsync(
      "No analysis"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task LegacyActionModelDoesNotPreloadOrCreateSharedRuntimeRole()
  {
    using var saveResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        ActionModel = "alpha:latest",
        DefaultModel = "alpha:latest"
      }
    );
    saveResponse.EnsureSuccessStatusCode();
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "alpha:latest"
          && request.KeepAlive == -1
          && request.ContextTokens == 32_768
          && request.Messages.Count == 0
      )
    );

    using var profilesResponse = await _environment.HttpClient.GetAsync(
      "api/runtime/profiles"
    );
    profilesResponse.EnsureSuccessStatusCode();
    using var profilesDocument = JsonDocument.Parse(
      await profilesResponse.Content.ReadAsStringAsync()
    );
    Assert.IsTrue(
      profilesDocument.RootElement.GetProperty("sharedModelWarnings")
        .EnumerateArray()
        .All(warning => !warning.GetProperty("roles").EnumerateArray().Any(role =>
          role.GetString() is "router" or "residentCoordinator"
        ))
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RequestFitUsesFixedProfileWindow()
  {
    var request = new
    {
      workspaceId = await ActiveWorkspaceIdAsync(),
      message = new string('a', 88_000),
      model = "alpha:latest",
      history = Array.Empty<object>(),
      interactionMode = "chat",
      approvalPolicy = "ask"
    };
    _environment.FakeOllama.Reset();
    using var rejected = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", request);
    rejected.EnsureSuccessStatusCode();
    Assert.Contains("request-context-does-not-fit", await rejected.Content.ReadAsStringAsync());
    Assert.IsFalse(_environment.FakeOllama.Requests.Any(call => call.Model == request.model && call.Stream));

    var settings = await GetSettingsJsonAsync();
    settings["ollamaRuntime"]!["roleDefaults"]!["primary"]!["contextTokens"] = 40_960;
    using var saved = await _environment.HttpClient.PutAsJsonAsync("api/settings", settings);
    saved.EnsureSuccessStatusCode();
    using var accepted = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", request);
    accepted.EnsureSuccessStatusCode();
    Assert.Contains("response.completed", await accepted.Content.ReadAsStringAsync());
    Assert.AreEqual(40_960, _environment.FakeOllama.Requests.Last(call => call.Model == request.model && call.Stream).ContextTokens);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AssistantResponseAppearsAboveTechnicalDetails()
  {
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "Simple ordering request"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"runtime-profile-inherited\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"request-context-fit-evaluated\"]"
      )
    ).ToContainTextAsync(
      "context tokens selected"
    );
    var responseComesFirst = await Page.Locator(
      ".message.assistant"
    ).EvaluateAsync<bool>(
      """
      turn => Boolean(
        turn.querySelector(".assistant-answer").compareDocumentPosition(
          turn.querySelector(".activity")
        ) & Node.DOCUMENT_POSITION_FOLLOWING
      )
      """
    );
    Assert.IsTrue(
      responseComesFirst
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoFollowPausesAndJumpToLatestRestoresIt()
  {
    await Page.GotoAsync(
      "/"
    );
    await StartMessageAsync(
      "scroll stream"
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).ToContainTextAsync(
      "Streaming paragraph 10"
    );
    await Page.Locator(
      "#messages"
    ).EvaluateAsync(
      """
      messages => {
        messages.scrollTop = 0;
        messages.dispatchEvent(new Event("scroll"));
      }
      """
    );
    await Expect(
      Page.Locator(
        "#jump-latest"
      )
    ).ToBeVisibleAsync();
    var remainingWhilePaused = await RemainingScrollAsync();
    Assert.IsGreaterThan(
      120,
      remainingWhilePaused
    );
    await Page.Locator(
      "#jump-latest"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#jump-latest"
      )
    ).ToBeHiddenAsync();
    Assert.IsLessThanOrEqualTo(
      3,
      await RemainingScrollAsync()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task LongUnbrokenTextCannotExpandTheApplicationShell()
  {
    await Page.GotoAsync(
      "/"
    );
    var longToken = new string(
      'A',
      500
    );
    await SendMessageAsync(
      $"long token {longToken}"
    );

    Assert.IsTrue(
      await Page.EvaluateAsync<bool>(
        "() => document.documentElement.scrollWidth <= document.documentElement.clientWidth"
      )
    );
    Assert.IsTrue(
      await Page.Locator(
        ".message.user"
      ).EvaluateAsync<bool>(
        "message => message.scrollWidth <= message.clientWidth"
      )
    );
    Assert.IsTrue(
      await Page.Locator(
        ".assistant-answer"
      ).EvaluateAsync<bool>(
        "answer => answer.scrollWidth <= answer.clientWidth"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CancellationWithholdsNonTerminalTextAndExcludesItFromContext()
  {
    await Page.GotoAsync(
      "/"
    );
    await StartMessageAsync(
      "cancel stream"
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).ToBeEmptyAsync();
    var cancel = Page.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Cancel active response",
        Exact = true
      }
    );
    await Expect(cancel).ToBeVisibleAsync();
    await cancel.ClickAsync();
    await Expect(
      Page.Locator(
        ".activity > summary"
      )
    ).ToContainTextAsync(
      "Canceled"
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      )
    ).ToBeEmptyAsync();

    await SendMessageAsync(
      "Message after cancellation"
    );
    var target = _environment.FakeOllama.Requests
      .Last(
        request => request.Stream
      );
    Assert.HasCount(
      2,
      target.Messages
    );
    Assert.IsFalse(
      target.Messages.Any(
        message => message.Content.Contains(
          "Hello",
          StringComparison.Ordinal
        )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"memory-pressure-detected\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task MemoryPressureScenarioDoesNotLoadOrEvictLegacyResident()
  {
    await Page.GotoAsync(
      "/"
    );
    await StartMessageAsync(
      "memory pressure recover documentation"
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(request => request.KeepAlive == 0)
    );
    await Expect(
      Page.Locator(
        "[data-event-type^=\"resident-model-\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }
  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RuntimeStatusDoesNotPreloadLegacyResidentModel()
  {
    _environment.FakeOllama.Reset();
    _environment.FakeOllama.RemoveLoadedModel(
      "router:latest"
    );
    using var response = await _environment.HttpClient.GetAsync(
      "api/runtime/status"
    );
    response.EnsureSuccessStatusCode();

    CollectionAssert.DoesNotContain(
      _environment.FakeOllama.LoadedModels.ToArray(),
      "router:latest"
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(request =>
        request.Model == "router:latest"
          && request.Messages.Count == 0
          && request.KeepAlive == -1
      )
    );
  }
  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task TrustedWorkspaceModalValidatesPersistsAndClearsPath()
  {
    var additionalWorkspace = _environment.CreateWorkspaceDirectory(
      "workspace-modal"
    );
    await Page.GotoAsync(
      "/"
    );
    await Expect(
      Page.Locator(
        ".project-active-marker"
      )
    ).ToBeVisibleAsync(
    );
    await Expect(
      Page.Locator(
        "#workspace-path"
      )
    ).ToContainTextAsync(
      "workspace"
    );
    await Page.Locator(
      "#open-workspace"
    ).ClickAsync();
    await Expect(Page.Locator("#workspace-dialog")).ToHaveAttributeAsync(
      "data-mode", "manage"
    );
    await Expect(Page.Locator("#workspace-dialog-title")).ToHaveTextAsync(
      "Add project"
    );
    var addDialogSize = await Page.Locator("#workspace-dialog")
      .EvaluateAsync<double[]>(
        "element => { const box = element.getBoundingClientRect(); return [box.width, box.height]; }"
      );
    Assert.IsLessThanOrEqualTo(640, addDialogSize[0]);
    Assert.IsLessThanOrEqualTo(560, addDialogSize[1]);
    await Expect(Page.Locator("#new-workspace-section")).ToBeVisibleAsync();
    await Expect(Page.Locator("#local-history-section")).ToBeHiddenAsync();
    await Expect(Page.Locator("#project-profile-section")).ToBeHiddenAsync();
    await Expect(Page.Locator("#knowledge-section")).ToBeHiddenAsync();
    await Expect(Page.Locator("#validation-profile-section")).ToBeHiddenAsync();
    await Expect(Page.Locator("#clear-workspace")).ToBeHiddenAsync();
    await Expect(Page.Locator("#rename-workspace")).ToBeHiddenAsync();
    await Expect(
      Page.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Select folder",
          Exact = true
        }
      )
    ).ToBeVisibleAsync();
    await Page.Locator(
      "#trusted-workspace-path"
    ).FillAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "missing"
      )
    );
    await Page.Locator(
      "#workspace-dialog"
    ).GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Add project",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#workspace-validation"
      )
    ).ToContainTextAsync(
      "does not exist"
    );
    await Page.Locator(
      "#workspace-profile-name"
    ).FillAsync(
      "Workspace modal"
    );
    await Page.Locator(
      "#trusted-workspace-path"
    ).FillAsync(
      additionalWorkspace
    );
    await Page.Locator(
      "#workspace-dialog"
    ).GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Add project",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".project-accordion.active"
      )
    ).ToContainTextAsync(
      "Workspace modal"
    );
    await Expect(Page.Locator("#workspace-dialog")).ToBeHiddenAsync();
    await Page.ReloadAsync();
    await Expect(
      Page.Locator(
        "#workspace-path"
      )
    ).ToContainTextAsync(
      "Workspace modal"
    );
    await Page.Locator(".project-accordion.active .project-menu-button").ClickAsync();
    await Page.Locator("#project-menu-edit").ClickAsync();
    await Expect(Page.Locator("#clear-workspace")).ToBeVisibleAsync();
    await Page.Locator("#clear-workspace").ClickAsync();
    await ConfirmAppModalAsync();
    await Expect(
      Page.Locator(
        ".project-accordion.active"
      )
    ).ToBeVisibleAsync(
    );
    Assert.IsTrue(
      Directory.Exists(
        additionalWorkspace
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ChatReadsTrustedWorkspaceWithoutApprovalUnderAskPolicy()
  {
    var target = Path.Combine(
      _environment.WorkspaceDirectory,
      "chat-readable.txt"
    );
    await File.WriteAllTextAsync(
      target,
      "chat workspace evidence"
    );

    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "chat workspace read request: read chat-readable.txt"
    );

    await Expect(
      Page.Locator(
        ".message.assistant .assistant-answer"
      ).Last
    ).ToContainTextAsync(
      "chat workspace evidence"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"chat.workspace-read-completed\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        ".action-approval"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.AreEqual(
      "chat workspace evidence",
      await File.ReadAllTextAsync(
        target
      )
    );
    var toolRequest = _environment.FakeOllama.Requests.First(
      request => request.HasTools
        && request.Messages.Any(
          message => message.Content.Contains(
            "CHAT_READ_ONLY_WORKSPACE_V1",
            StringComparison.Ordinal
          )
        )
    );
    CollectionAssert.AreEquivalent(
      new[]
      {
        "list_files",
        "read_file",
        "read_files",
        "get_file_info",
        "search_text",
        "browser_action"
      },
      toolRequest.AvailableTools.ToArray()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ChatWithholdsStructuredToolPreambleAndExecutesReadOnlyCall()
  {
    var target = Path.Combine(
      _environment.WorkspaceDirectory,
      "chat-readable.txt"
    );
    await File.WriteAllTextAsync(
      target,
      "chat workspace evidence"
    );
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "chat workspace read request with mixed content: read chat-readable.txt",
        model = "alpha:latest",
        history = Array.Empty<object>(),
        interactionMode = "chat",
        harness = "native",
        approvalPolicy = "ask",
        browserSessionId = Guid.NewGuid().ToString("N"),
        webSearchEnabled = false,
        images = Array.Empty<object>()
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(
      await response.Content.ReadAsStringAsync()
    );
    var answer = string.Concat(
      events.Where(
        item => item["type"]!.GetValue<string>() == "response.delta"
      ).Select(
        item => item["delta"]?.GetValue<string>() ?? string.Empty
      )
    );

    Assert.IsTrue(
      events.Any(
        item => item["type"]!.GetValue<string>() == "chat.tool-preamble-withheld"
      )
    );
    Assert.IsTrue(
      events.Any(
        item => item["type"]!.GetValue<string>() == "chat.workspace-read-completed"
      )
    );
    Assert.IsFalse(
      events.Any(
        item => item["type"]!.GetValue<string>() == "error"
      )
    );
    StringAssert.Contains(
      answer,
      "chat workspace evidence"
    );
    Assert.DoesNotContain(
      "This non-terminal preamble must never become visible.",
      answer
    );
    Assert.AreEqual(
      "chat workspace evidence",
      await File.ReadAllTextAsync(
        target
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ChatCanReadMoreThanEightFilesBeforeAnswering()
  {
    foreach (var index in Enumerable.Range(1, 12))
    {
      await File.WriteAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          $"chat-budget-{index}.txt"
        ),
        $"chat budget evidence {index}"
      );
    }

    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "chat workspace read budget request"
    );

    await Expect(
      Page.Locator(
        ".message.assistant .assistant-answer"
      ).Last
    ).ToContainTextAsync(
      "completed from twelve trusted-workspace reads"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"chat.workspace-read-completed\"]"
      )
    ).ToHaveCountAsync(
      12
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"chat.workspace-read-budget-reached\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"error\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [DataRow(false, false)]
  [DataRow(true, false)]
  [DataRow(true, true)]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ChatConcludesOrStopsAtConfiguredActiveTimeLimit(bool hardDeadline, bool cloud)
  {
    using var saved = await _environment.PutSettingsAsync(_environment.BaselineSettings with
    {
      Runtime = _environment.BaselineSettings.Runtime with
      {
        ChatConclusionAfterSeconds = 2,
        ChatResponseTimeoutSeconds = hardDeadline ? 4 : 10
      }
    });
    saved.EnsureSuccessStatusCode();
    await File.WriteAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "chat-readable.txt"), "timed evidence");
    if (cloud) await ConnectFakeCloudAsync("openai", "sk-chat-time-budget-fixture");
    await Page.GotoAsync("/");
    if (cloud) await Page.Locator("#model-selector").SelectOptionAsync("openai::gpt-6-sol");
    await StartMessageAsync("chat workspace read request timed " + (hardDeadline ? "hard deadline" : "late tool"));
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    var timeline = JsonNode.Parse(await Page.EvaluateAsync<string>("JSON.stringify(state.history.at(-1).timeline)"))!.AsArray()
      .Select(item => item!.AsObject()).ToArray();
    Assert.HasCount(1, timeline.Where(item => item["type"]!.GetValue<string>() == "chat.conclusion-requested").ToArray());
    Assert.HasCount(1, timeline.Where(IsTerminalStreamEvent).ToArray());
    Assert.HasCount(hardDeadline ? 0 : 1,
      timeline.Where(item => item["type"]!.GetValue<string>() == "chat.workspace-read-completed").ToArray());
    if (hardDeadline)
    {
      var error = timeline.Single(item => item["type"]!.GetValue<string>() == "error");
      Assert.AreEqual("chat-response-deadline", error["error"]!["stage"]!.GetValue<string>());
      await Expect(Page.Locator(".message.assistant .assistant-answer").Last).Not.ToContainTextAsync("still considering");
    }
    else
    {
      await Expect(Page.Locator(".message.assistant .assistant-answer").Last).ToContainTextAsync("Timed Chat answered from collected evidence");
      var finalRequest = _environment.FakeOllama.Requests.Last(request => request.Messages.Any(message =>
        message.Content.Contains("chat workspace read request timed", StringComparison.Ordinal)));
      Assert.IsFalse(finalRequest.HasTools);
      Assert.IsTrue(finalRequest.Messages.Any(message => message.Role == "tool" && message.Content.Contains("Do not start more tool actions.", StringComparison.Ordinal)));
    }
    // A timed-out request must not poison the next turn.
    if (cloud) await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await SendMessageAsync("Continuity after the timed Chat request.");
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'response.completed')"));
  }

  [TestMethod]
  [DataRow("completes", null)]
  [DataRow("remains empty", "chat-read-completion")]
  [DataRow("requests tool", "chat-read-finalization")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ChatFinalizesEmptyReadResponseOnce(string outcome, string? expectedError)
  {
    var target = Path.Combine(_environment.WorkspaceDirectory, "chat-readable.txt");
    const string evidence = "chat recovery workspace evidence";
    await File.WriteAllTextAsync(target, evidence);
    var prompt = $"chat workspace read request empty response {outcome}";

    await Page.GotoAsync("/");
    await SendMessageAsync(prompt);

    await Expect(Page.Locator("[data-event-type=\"chat.read-only-empty-response-finalization\"]"))
      .ToHaveCountAsync(1);
    await Expect(Page.Locator("[data-event-type=\"chat.workspace-read-completed\"]"))
      .ToHaveCountAsync(1);
    await Expect(Page.Locator("[data-event-type=\"action.awaiting-approval\"]"))
      .ToHaveCountAsync(0);
    await Expect(Page.Locator("[data-event-type=\"error\"]"))
      .ToHaveCountAsync(expectedError is null ? 0 : 1);
    var answer = Page.Locator(".message.assistant .assistant-answer").Last;
    await Expect(answer).Not.ToContainTextAsync("Non-terminal reasoning must not become the answer.");
    if (expectedError is null)
    {
      await Expect(answer).ToContainTextAsync(evidence);
    }
    else
    {
      await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync(
        expectedError == "chat-read-completion"
          ? "neither a read request nor a final Chat response"
          : "after the Host requested a final Chat answer"
      );
    }

    var requests = _environment.FakeOllama.Requests.Where(request => request.Messages.Any(
      message => message.Role == "user" && message.Content == prompt)).ToArray();
    Assert.HasCount(3, requests);
    Assert.IsTrue(requests[0].HasTools);
    Assert.IsTrue(requests[1].HasTools);
    Assert.IsFalse(requests[2].HasTools);
    var originalEvidence = requests[1].Messages.Single(message => message.Role == "tool");
    var retainedEvidence = requests[2].Messages.Single(message => message.Role == "tool");
    Assert.AreEqual(originalEvidence.Content, retainedEvidence.Content);
    Assert.AreEqual(originalEvidence.ToolName, retainedEvidence.ToolName);
    Assert.AreEqual(originalEvidence.ToolCallId, retainedEvidence.ToolCallId);
    StringAssert.Contains(retainedEvidence.Content, evidence);
    Assert.AreEqual(requests[1].Model, requests[2].Model);
    Assert.AreEqual(requests[1].Temperature, requests[2].Temperature);
    Assert.AreEqual(requests[1].Think, requests[2].Think);
    Assert.AreEqual(requests[1].Seed, requests[2].Seed);
    Assert.AreEqual(evidence, await File.ReadAllTextAsync(target));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ChatRejectsUnofferedMutationWithoutApproval()
  {
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "chat workspace mutation attempt: create a file"
    );

    Assert.IsFalse(
      File.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "hello.txt"
        )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"interaction.chat\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"chat.workspace-read-rejected\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Messages.Any(
          message => message.Content.Contains(
            "SPECIALIST_TOOL_LOOP_V2",
            StringComparison.Ordinal
          )
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AskPolicyWaitsForApprovalBeforeCreatingFile()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await StartMessageAsync(
      "execute create file"
    );
    var file = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      )
    ).ToBeVisibleAsync();
    Assert.IsFalse(
      File.Exists(
        file
      )
    );
    await Page.Locator(
      ".action-approval"
    ).GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Approve",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.edit-applied\"]"
      )
    ).ToBeAttachedAsync();
    await Expect(
      Page.Locator(
        ".activity > summary"
      )
    ).ToContainTextAsync(
      "Completed"
    );
    Assert.AreEqual(
      "hello from agent",
      await File.ReadAllTextAsync(
        file
      )
    );
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
      request => request.Model == "alpha:latest"
        && !request.Stream
        && request.Messages.Any(
          message => message.Content.Contains(
            "EXPERT_EXECUTION_GUIDANCE_V1",
            StringComparison.Ordinal
          )
        )
      )
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "router:latest"
          && !request.Stream
          && request.HasTools
          && request.Messages.Any(
            message => message.Content.Contains(
              "SPECIALIST_TOOL_LOOP_V2",
              StringComparison.Ordinal
            )
        )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.coordination-path-resolved\"]"
      )
    ).ToContainTextAsync(
      "alpha:latest"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.resident-bridge-resolved\"]"
      )
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator(
        "[data-event-type=\"execution-plan-created\"]"
      )
    ).ToHaveCountAsync(0);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AskPolicyDeleteCanBeEditedApprovedAndUndone()
  {
    var first = Path.Combine(
      _environment.WorkspaceDirectory,
      "obsolete-a.txt"
    );
    var second = Path.Combine(
      _environment.WorkspaceDirectory,
      "obsolete-b.txt"
    );
    var keep = Path.Combine(
      _environment.WorkspaceDirectory,
      "keep.txt"
    );
    var secondBytes = new byte[]
    {
      0,
      1,
      2,
      255
    };
    await File.WriteAllTextAsync(first, "first obsolete file");
    await File.WriteAllBytesAsync(second, secondBytes);
    await File.WriteAllTextAsync(keep, "keep me");

    await Page.GotoAsync("/");
    await SetExecuteModeAsync("ask");
    await StartMessageAsync(
      "execute delete files direct obsolete-a.txt and obsolete-b.txt"
    );

    var approval = Page.Locator(
      ".action-approval"
    );
    await Expect(approval).ToBeVisibleAsync();
    Assert.IsTrue(File.Exists(first));
    Assert.IsTrue(File.Exists(second));
    var editor = approval.GetByRole(
      AriaRole.Textbox,
      new()
      {
        Name = "Edit delete_paths command",
        Exact = true
      }
    );
    await Expect(editor).ToHaveValueAsync(
      "obsolete-a.txt\nobsolete-b.txt"
    );
    await Expect(approval).ToContainTextAsync("delete_paths");
    await editor.FillAsync("obsolete-b.txt");
    await Expect(
      approval.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Refresh",
          Exact = true
        }
      )
    ).ToHaveCountAsync(0);

    await approval.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Approve",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator("[data-event-type=\"action.edit-applied\"]")
    ).ToBeAttachedAsync();
    await Expect(
      Page.Locator(".activity > summary")
    ).ToContainTextAsync("Completed");

    Assert.IsTrue(File.Exists(first));
    Assert.IsFalse(File.Exists(second));
    Assert.IsTrue(File.Exists(keep));

    await Page.Locator(".review-changes").ClickAsync();
    await Expect(Page.Locator("#undo-execution")).ToBeEnabledAsync();
    await Page.Locator("#undo-execution").ClickAsync();
    await ConfirmAppModalAsync();
    await Expect(Page.Locator("#undo-status")).ToContainTextAsync("undone");

    Assert.AreEqual("first obsolete file", await File.ReadAllTextAsync(first));
    CollectionAssert.AreEqual(secondBytes, await File.ReadAllBytesAsync(second));
    Assert.IsTrue(File.Exists(keep));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoPolicyRecursivelyDeletesAndRestoresDirectoryWithoutApprovalPrompt()
  {
    var root = Path.Combine(_environment.WorkspaceDirectory, "obsolete-tree");
    var nested = Path.Combine(root, "nested");
    var empty = Path.Combine(root, "empty");
    Directory.CreateDirectory(nested);
    Directory.CreateDirectory(empty);
    await File.WriteAllTextAsync(Path.Combine(root, "root.txt"), "root");
    await File.WriteAllTextAsync(Path.Combine(nested, "child.txt"), "child");

    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("delete directory recursive");
    await Expect(Page.Locator(".action-approval")).ToHaveCountAsync(0);
    Assert.IsFalse(Directory.Exists(root));

    await Page.Locator(".review-changes").ClickAsync();
    await Expect(Page.Locator("#undo-execution")).ToBeEnabledAsync();
    await Page.Locator("#undo-execution").ClickAsync();
    await ConfirmAppModalAsync();
    await Expect(Page.Locator("#undo-status")).ToContainTextAsync("undone");
    Assert.AreEqual("root", await File.ReadAllTextAsync(Path.Combine(root, "root.txt")));
    Assert.AreEqual("child", await File.ReadAllTextAsync(Path.Combine(nested, "child.txt")));
    Assert.IsTrue(Directory.Exists(empty));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ConfirmedToolingModelCoordinatesLocalActionsDirectly()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "command-r:latest"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute create file"
    );
    var file = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );

    Assert.AreEqual(
      "hello from agent",
      await File.ReadAllTextAsync(
        file
      )
    );
    Assert.IsTrue(
      _environment.FakeOllama.CapabilityQueries.Contains(
        "command-r:latest",
        StringComparer.Ordinal
      )
    );
    var specialistRequests = _environment.FakeOllama.Requests.Where(
        request => request.Model == "command-r:latest"
          && request.HasTools
          && request.Messages.Any(
            message => message.Content.Contains(
              "SPECIALIST_TOOL_LOOP_V2",
              StringComparison.Ordinal
            )
          )
      ).ToArray();
    Assert.IsNotEmpty(
      specialistRequests
    );
    Assert.IsTrue(
      specialistRequests.All(
        request => !request.AvailableTools.Contains(
          "create_execution_plan",
          StringComparer.Ordinal
        ) && !request.AvailableTools.Contains(
          "revise_execution_plan",
          StringComparer.Ordinal
        )
      )
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => !request.Stream
          && request.Messages.Any(
            message => message.Content.Contains(
              "EXPERT_EXECUTION_GUIDANCE_V1",
              StringComparison.Ordinal
            )
          )
          && !request.Messages.Any(
            message => message.Content.Contains(
              "SPECIALIST_TOOL_LOOP_V2",
              StringComparison.Ordinal
            )
          )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.tooling-validated\"]"
      )
    ).ToContainTextAsync(
      "command-r:latest"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.resident-bridge-resolved\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"execution-plan-created\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "router:latest"
          && request.Messages.Any(
            message => message.Content.Contains(
              "SPECIALIST_TOOL_LOOP_V2",
              StringComparison.Ordinal
            )
          )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExplicitLocalSpecialistCreatesReadmeWithoutPlanResidentOrCloud()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("command-r:latest");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute create README");

    var readme = Path.Combine(
      _environment.WorkspaceDirectory,
      "README.md"
    );
    StringAssert.StartsWith(
      await File.ReadAllTextAsync(readme),
      "# Sample Project"
    );
    await Expect(
      Page.Locator("[data-event-type=\"execution-plan-created\"]")
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator("[data-event-type=\"agent.resident-bridge-resolved\"]")
    ).ToHaveCountAsync(0);
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "command-r:latest"
          && request.HasTools
          && request.AvailableTools.Contains("create_file", StringComparer.Ordinal)
      )
    );
    Assert.IsEmpty(_environment.FakeCloud.Requests);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task QwenToolingCreatesTextAndCompletesWithoutProcess()
  {
    await AssertQwenToolingScenarioAsync(
      "Create hello.txt containing \"hello\".",
      "hello.txt",
      "hello",
      expectProcessOffered: true,
      expectProcessExecuted: false
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task QwenToolingCreatesReadmeAndCompletesWithoutProcess()
  {
    await AssertQwenToolingScenarioAsync(
      "Create README.md describing this project.",
      "README.md",
      "# Agentic Router\n\nA local-first application for routed chat and supervised development tasks.\n",
      expectProcessOffered: true,
      expectProcessExecuted: false
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task QwenToolingCreatesStaticHtmlAndCompletesWithoutProcess()
  {
    await AssertQwenToolingScenarioAsync(
      "Create index.html with a Hello World page.",
      "index.html",
      "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Hello World</title></head><body><h1>Hello World</h1></body></html>",
      expectProcessOffered: true,
      expectProcessExecuted: false
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task QwenToolingCreatesAndIntentionallyRunsPython()
  {
    await AssertQwenToolingScenarioAsync(
      "Create hello.py that prints \"hello\".",
      "hello.py",
      "print(\"hello\")\n",
      expectProcessOffered: true,
      expectProcessExecuted: true
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task QwenToolingHonorsExplicitDoNotRunConstraint()
  {
    await AssertQwenToolingScenarioAsync(
      "Create hello.py that prints \"hello\". Do not run it.",
      "hello.py",
      "print(\"hello\")\n",
      expectProcessOffered: false,
      expectProcessExecuted: false
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task QwenToolingCanCompleteAfterMalformedProcessIsRejected()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync(
      "Recover after malformed process once recovery.txt has been created."
    );

    Assert.AreEqual(
      "verified before rejected process",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "recovery.txt"
        )
      )
    );
    await Expect(
      Page.Locator("[data-event-type=\"action.policy-denied\"]")
    ).ToContainTextAsync("control character U+000C");
    await Expect(
      Page.Locator("[data-event-type=\"action.recovery-decision-required\"]")
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator("[data-event-type=\"response.completed\"]")
    ).ToHaveCountAsync(1);

    var qwenToolingRequests = _environment.FakeOllama.Requests.Where(
      request => request.Model == "qwen3-coder:30b"
        && request.HasTools
        && request.Messages.Any(
          message => message.Content.Contains(
            "SPECIALIST_TOOL_LOOP_V2",
            StringComparison.Ordinal
          )
        )
    ).ToArray();
    var proposedProcesses = qwenToolingRequests.SelectMany(
      request => request.Messages
    ).SelectMany(
      message => message.ToolCalls
    ).Where(
      call => call.Name == "run_process"
    ).Select(
      call => call.Arguments.GetRawText()
    ).Distinct(
      StringComparer.Ordinal
    ).Count();
    Assert.AreEqual(1, proposedProcesses);
    Assert.IsTrue(
      qwenToolingRequests.Any(
        request => request.Messages.Any(
          message => message.Role == "tool"
            && message.ToolName == "run_process"
            && message.Content.Contains(
              "\"status\":\"policy-denied\"",
              StringComparison.Ordinal
            )
        )
      )
    );
    Assert.AreEqual(
      2,
      await Page.Locator(
        "[data-event-type=\"action.execution-started\"]"
      ).CountAsync()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task StructuredProcessPathCannotReadOutsideWorkspaceAndAgentRecovers()
  {
    var outsidePath = Path.Combine(
      Path.GetDirectoryName(_environment.WorkspaceDirectory)!,
      "outside-sentinel.txt"
    );
    await File.WriteAllTextAsync(outsidePath, "outside-token=FORBIDDEN");

    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync(
      "Recover after outside process path once process-boundary-recovered.txt has been created."
    );

    Assert.AreEqual(
      "verified before rejected outside process path",
      await File.ReadAllTextAsync(Path.Combine(
        _environment.WorkspaceDirectory,
        "process-boundary-recovered.txt"
      ))
    );
    await Expect(Page.Locator("[data-event-type=\"action.security-denied\"]"))
      .ToContainTextAsync("outside the trusted workspace");
    await Expect(Page.Locator("[data-event-type=\"response.completed\"]"))
      .ToHaveCountAsync(1);
    await Expect(Page.Locator(".message.assistant").Last)
      .Not.ToContainTextAsync("outside-token=FORBIDDEN");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task QwenToolingCorrectsPrematureCompletionBeforeRequiredMutation()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync(
      "Qwen premature completion correction: create correction.txt."
    );

    Assert.AreEqual(
      "created after authoritative completion correction",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "correction.txt"
        )
      )
    );
    await Expect(
      Page.Locator("[data-event-type=\"action.planning-retry\"]")
    ).ToHaveCountAsync(2);
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "qwen3-coder:30b"
          && request.Messages.Any(
            message => message.Content.Contains(
              "HOST_COMPLETION_FACTS",
              StringComparison.Ordinal
            ) && message.Content.Contains(
              "no verified mutation effect",
              StringComparison.Ordinal
            )
          )
      )
    );
    await Expect(
      Page.Locator("[data-event-type=\"response.completed\"]")
    ).ToHaveCountAsync(1);
    await Expect(
      Page.Locator("[data-event-type=\"action.recovery-decision-required\"]")
    ).ToHaveCountAsync(0);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task VanillaManualRequestCompletesWithoutProcessOrMechanicalReread()
  {
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "index.html"
      ),
      "<!doctype html><script src=\"game.js\"></script>"
    );
    using (
      var refresh = await _environment.HttpClient.PostAsync(
        "api/workspace/project-profile/refresh",
        null
      )
    )
    {
      refresh.EnsureSuccessStatusCode();
    }
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "command-r:latest"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute vanilla manual scope: create the game with HTML, vanilla JS and CSS only. "
        + "It does not use Node and does not execute; I will test it manually."
    );

    Assert.AreEqual(
      "window.gameReady = true;",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "game.js"
        )
      )
    );
    Assert.IsFalse(
      Directory.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "vanilla-manual-scope"
        )
      )
    );

    var actionRequest = _environment.FakeOllama.Requests.First(
      request => request.Model == "command-r:latest"
        && request.HasTools
        && request.AvailableTools.Contains(
          "create_file",
          StringComparer.Ordinal
        )
    );
    CollectionAssert.DoesNotContain(
      actionRequest.AvailableTools.ToArray(),
      "run_process"
    );
    CollectionAssert.DoesNotContain(
      actionRequest.AvailableTools.ToArray(),
      "run_validation_profile"
    );
    CollectionAssert.AreEqual(
      new[]
      {
        LocalActionPlanner.RequestToolsetTool,
        "list_files",
        "read_file",
        "read_files",
        "get_file_info",
        "search_text",
        "browser_action",
        "create_file"
      },
      actionRequest.AvailableTools.ToArray()
    );
    Assert.AreEqual(
      0,
      await Page.Locator(
        "[data-event-type=\"execution-step-effect-unmatched\"]"
      ).CountAsync()
    );
    Assert.IsTrue(
      actionRequest.Messages.Any(
        message => message.Content.Contains(
          "This is a vanilla web project",
          StringComparison.Ordinal
        ) && message.Content.Contains(
          "reserved validation for manual testing",
          StringComparison.OrdinalIgnoreCase
        )
      )
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Messages.Any(
          message => message.Content.Contains(
            "FUNCTIONGEMMA_FAILURE_EVALUATOR_V1",
            StringComparison.Ordinal
          )
        )
      )
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Messages.Any(
          message => message.Content.Contains(
            "Changed files still requiring inspection",
            StringComparison.Ordinal
          )
        )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"execution-tool-scope-resolved\"]"
      )
    ).ToContainTextAsync(
      "Process execution is unavailable"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExactForkGameRequestInspectsFireworksAndCreatesReviewed256WordGame()
  {
    var fireworksDirectory = Path.Combine(
      _environment.WorkspaceDirectory,
      "fireworks"
    );
    Directory.CreateDirectory(
      fireworksDirectory
    );
    var fireworksScript = Path.Combine(
      fireworksDirectory,
      "firework_engine.js"
    );
    var fireworksStyles = Path.Combine(
      fireworksDirectory,
      "fireworks.css"
    );
    await File.WriteAllTextAsync(
      fireworksScript,
      ForkGameExecutionFixture.ExistingFireworksJavaScript
    );
    await File.WriteAllTextAsync(
      fireworksStyles,
      ForkGameExecutionFixture.ExistingFireworksCss
    );
    using (
      var refresh = await _environment.HttpClient.PostAsync(
        "api/workspace/project-profile/refresh",
        null
      )
    )
    {
      refresh.EnsureSuccessStatusCode();
    }

    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "qwen3-coder:30b"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(ForkGameExecutionFixture.ExactRequest);

    var rootFiles = Directory.GetFiles(
      _environment.WorkspaceDirectory
    ).Select(
      Path.GetFileName
    ).OrderBy(
      name => name,
      StringComparer.Ordinal
    ).ToArray();
    CollectionAssert.AreEqual(
      new[]
      {
        "game.js",
        "index.html",
        "styles.css",
        "words.js"
      },
      rootFiles
    );
    CollectionAssert.AreEqual(
      new[]
      {
        "fireworks"
      },
      Directory.GetDirectories(
        _environment.WorkspaceDirectory
      ).Select(
        Path.GetFileName
      ).OrderBy(
        name => name,
        StringComparer.Ordinal
      ).ToArray()
    );
    Assert.IsFalse(
      File.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "package.json"
        )
      )
    );
    Assert.IsFalse(
      Directory.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "node_modules"
        )
      )
    );
    Assert.AreEqual(
      ForkGameExecutionFixture.ExistingFireworksJavaScript,
      await File.ReadAllTextAsync(
        fireworksScript
      )
    );
    Assert.AreEqual(
      ForkGameExecutionFixture.ExistingFireworksCss,
      await File.ReadAllTextAsync(
        fireworksStyles
      )
    );

    var wordsSource = await File.ReadAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "words.js"
      )
    );
    const string wordsPrefix = "window.FORK_GAME_WORDS = Object.freeze(";
    Assert.IsTrue(
      wordsSource.StartsWith(
        wordsPrefix,
        StringComparison.Ordinal
      )
    );
    Assert.IsTrue(
      wordsSource.EndsWith(
        ");",
        StringComparison.Ordinal
      )
    );
    using var wordsDocument = JsonDocument.Parse(
      wordsSource[wordsPrefix.Length..^2]
    );
    var words = wordsDocument.RootElement.EnumerateArray().Select(
      word => word.GetString()!
    ).ToArray();
    Assert.HasCount(
      256,
      words
    );
    Assert.AreEqual(
      256,
      words.Distinct(
        StringComparer.Ordinal
      ).Count()
    );
    Assert.IsTrue(
      words.All(
        word => Regex.IsMatch(
          word,
          "^[a-z]+$",
          RegexOptions.CultureInvariant
        )
      )
    );
    CollectionAssert.AreEqual(
      ForkGameExecutionFixture.Words,
      words
    );

    var index = await File.ReadAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "index.html"
      )
    );
    var game = await File.ReadAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "game.js"
      )
    );
    StringAssert.Contains(
      index,
      "href=\"fireworks/fireworks.css\""
    );
    StringAssert.Contains(
      index,
      "src=\"fireworks/firework_engine.js\""
    );
    Assert.IsLessThan(
      index.IndexOf("src=\"game.js\"", StringComparison.Ordinal),
      index.IndexOf("src=\"words.js\"", StringComparison.Ordinal)
    );
    Assert.IsLessThan(
      index.IndexOf("src=\"game.js\"", StringComparison.Ordinal),
      index.IndexOf("src=\"fireworks/firework_engine.js\"", StringComparison.Ordinal)
    );
    StringAssert.Contains(
      game,
      "function visibleWord()"
    );
    StringAssert.Contains(
      game,
      "Enter one letter from A to Z."
    );
    StringAssert.Contains(
      game,
      "finishGame(\"won\")"
    );
    StringAssert.Contains(
      game,
      "finishGame(\"lost\")"
    );
    StringAssert.Contains(
      game,
      "window.FireworksEffect.launch({ outcome, word });"
    );

    var finalActionRequest = _environment.FakeOllama.Requests.Last(
      request => request.Model == "qwen3-coder:30b"
        && request.HasTools
        && request.AvailableTools.Contains(
          "create_file",
          StringComparer.Ordinal
        )
    );
    CollectionAssert.DoesNotContain(
      finalActionRequest.AvailableTools.ToArray(),
      "run_process"
    );
    CollectionAssert.DoesNotContain(
      finalActionRequest.AvailableTools.ToArray(),
      "run_validation_profile"
    );
    var calls = _environment.FakeOllama.Requests.Where(
      request => request.Model == "qwen3-coder:30b"
        && request.HasTools
    ).SelectMany(
      request => request.Messages
    ).SelectMany(
      message => message.ToolCalls
    ).Where(
      call => call.Name != LocalActionPlanner.RequestToolsetTool
    ).DistinctBy(
      call => $"{call.Name}:{call.Arguments.GetRawText()}",
      StringComparer.Ordinal
    ).ToArray();
    CollectionAssert.DoesNotContain(
      calls.Select(call => call.Name).ToArray(),
      "run_process"
    );
    CollectionAssert.AreEqual(
      new[]
      {
        "list_files",
        "read_file",
        "read_file"
      },
      calls.Take(
        3
      ).Select(
        call => call.Name
      ).ToArray()
    );
    CollectionAssert.AreEqual(
      new[]
      {
        "fireworks/firework_engine.js",
        "fireworks/fireworks.css"
      },
      calls.Take(
        3
      ).Where(
        call => call.Name == "read_file"
      ).Select(
        call => call.Arguments.GetProperty("path").GetString()
      ).ToArray()
    );
    Assert.AreEqual(
      "fireworks",
      calls[0].Arguments.GetProperty("path").GetString()
    );
    Assert.IsTrue(
      calls[0].Arguments.GetProperty("recursive").GetBoolean()
    );
    var executedActions = await Page.Locator(
      "[data-event-type=\"action.execution-started\"]"
    ).AllTextContentsAsync();
    Assert.HasCount(
      11,
      executedActions,
      $"Observed actions: {string.Join(" | ", executedActions)}"
    );
    StringAssert.Contains(executedActions[0], "fireworks");
    StringAssert.Contains(executedActions[1], "firework_engine.js");
    StringAssert.Contains(executedActions[2], "fireworks.css");
    StringAssert.Contains(executedActions[3], "words.js");
    StringAssert.Contains(executedActions[4], "styles.css");
    StringAssert.Contains(executedActions[5], "index.html");
    StringAssert.Contains(executedActions[6], "game.js");
    StringAssert.Contains(executedActions[7], "index.html");
    StringAssert.Contains(executedActions[8], "words.js");
    StringAssert.Contains(executedActions[9], "game.js");
    StringAssert.Contains(executedActions[10], "styles.css");
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"execution-step-effect-unmatched\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.redundant-read-skipped\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.recovery-decision-required\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.tooling-profile-resolved\"]"
      )
    ).ToContainTextAsync(
      "qwen-code-ollama@1"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.resident-bridge-resolved\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task MultiFileMutationPlanRequiresBoundedStaticReviewBeforeCompletion()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "command-r:latest"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute multi file static review; do not run it"
    );

    Assert.IsTrue(
      File.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "review.html"
        )
      )
    );
    Assert.IsTrue(
      File.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "review-data.js"
        )
      )
    );
    Assert.AreEqual(
      0,
      await Page.Locator(
        "[data-event-type=\"action.semantic-repair-requested\"]"
      ).CountAsync()
    );
    var reviewedPaths = _environment.FakeOllama.Requests.Where(
      request => request.Model == "command-r:latest"
    ).SelectMany(
      request => request.Messages
    ).SelectMany(
      message => message.ToolCalls
    ).Where(
      call => call.Name == "read_file"
    ).Select(
      call => call.Arguments.GetProperty("path").GetString()
    ).Where(
      path => path is not null
    ).Distinct(
      StringComparer.Ordinal
    ).ToArray();
    CollectionAssert.AreEquivalent(
      new[]
      {
        "review.html",
        "review-data.js"
      },
      reviewedPaths
    );
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "command-r:latest"
          && request.Messages.Any(
            message => message.Content.Contains(
              "Treat minor spelling and grammar mistakes as recoverable input",
              StringComparison.Ordinal
            ) && message.Content.Contains(
              "every explicit content or behavior constraint",
              StringComparison.Ordinal
            )
          )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ToolAliasRegistryIsClosedCompleteAndCollisionFree()
  {
    using var response = await _environment.HttpClient.GetAsync(
      "api/capabilities/tool-names"
    );
    response.EnsureSuccessStatusCode();
    using var document = JsonDocument.Parse(
      await response.Content.ReadAsStringAsync()
    );
    var root = document.RootElement;
    Assert.AreEqual(
      "ordinal-ignore-case",
      root.GetProperty(
        "comparison"
      ).GetString()
    );
    Assert.IsTrue(
      root.GetProperty(
        "collisionFree"
      ).GetBoolean()
    );
    var canonical = root.GetProperty(
      "canonicalTools"
    ).EnumerateArray().Select(
      item => item.GetString()!
    ).ToArray();
    var expected = ExpectedToolAliases();
    var aliases = root.GetProperty(
      "aliases"
    ).EnumerateArray().Select(
      item => (
        Alias: item.GetProperty(
          "alias"
        ).GetString()!,
        Canonical: item.GetProperty(
          "canonicalTool"
        ).GetString()!
      )
    ).ToArray();
    var actual = aliases.ToDictionary(
      item => item.Alias,
      item => item.Canonical,
      StringComparer.OrdinalIgnoreCase
    );

    CollectionAssert.AreEquivalent(
      expected.Keys.ToArray(),
      actual.Keys.ToArray()
    );
    CollectionAssert.AreEquivalent(
      ExpectedCanonicalTools(),
      canonical
    );

    foreach (var registration in expected)
    {
      Assert.IsTrue(
        actual.TryGetValue(
          registration.Key.ToUpperInvariant(),
          out var resolved
        )
      );
      Assert.AreEqual(
        registration.Value,
        resolved
      );
      CollectionAssert.Contains(
        canonical,
        resolved
      );
    }

    Assert.AreEqual(
      aliases.Length,
      aliases.Select(
        item => item.Alias
      ).Distinct(
        StringComparer.OrdinalIgnoreCase
      ).Count()
    );

    foreach (var rejected in DeliberatelyRejectedToolAliases())
    {
      Assert.IsFalse(
        actual.ContainsKey(
          rejected
        )
      );
    }

    Assert.IsTrue(
      expected.Where(
        item => item.Value == "read_file"
      ).All(
        item => !item.Value.Contains(
          "write",
          StringComparison.Ordinal
        ) && !item.Value.Contains(
          "process",
          StringComparison.Ordinal
        ) && !item.Value.StartsWith(
          "git_",
          StringComparison.Ordinal
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeAliasesAndCanonicalCasingUseDeterministicResolverAndAudit()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "command-r:latest"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute native alias create directory"
    );
    await Expect(
      Page.Locator(
        ".assistant-toolset-request"
      ).Filter(
        new()
        {
          HasText = "CreateDirectory → create_directory"
        }
      ).Last
    ).ToContainTextAsync(
      "CreateDirectory → create_directory"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.edit-applied\"]"
      ).Last
    ).ToContainTextAsync(
      "Created directory alias-dir."
    );
    Assert.IsTrue(Directory.Exists(Path.Combine(
      _environment.WorkspaceDirectory,
      "alias-dir"
    )));
    var aliasExecutionId = await Page.EvaluateAsync<string>(
      "() => state.latestExecutionSessionId"
    );
    using (
      var review = await _environment.HttpClient.GetAsync(
        $"api/execution-sessions/{aliasExecutionId}/review"
      )
    )
    {
      review.EnsureSuccessStatusCode();
      using var reviewDocument = JsonDocument.Parse(
        await review.Content.ReadAsStringAsync()
      );
      var evidence = reviewDocument.RootElement.GetProperty(
        "toolNameResolutions"
      )[0];
      Assert.AreEqual(
        "CreateDirectory",
        evidence.GetProperty(
          "originalTool"
        ).GetString()
      );
      Assert.AreEqual(
        "create_directory",
        evidence.GetProperty(
          "canonicalTool"
        ).GetString()
      );
      Assert.AreEqual(
        "curated-alias",
        evidence.GetProperty(
          "source"
        ).GetString()
      );
      Assert.AreEqual(
        "toolset-granted",
        evidence.GetProperty(
          "validationOutcome"
        ).GetString()
      );
    }

    await SendMessageAsync(
      "execute case canonical create directory"
    );
    await Expect(
      Page.Locator(
        ".assistant-toolset-request"
      ).Filter(
        new()
        {
          HasText = "CREATE_DIRECTORY → create_directory"
        }
      ).Last
    ).ToContainTextAsync(
      "CREATE_DIRECTORY → create_directory"
    );
    Assert.IsTrue(Directory.Exists(Path.Combine(
      _environment.WorkspaceDirectory,
      "canonical-dir"
    )));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task StructuredGuidanceUsesTheSameCuratedAliasResolver()
  {
    await BenchmarkStructuredConformanceAsync(
      "structured:latest",
      true
    );
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "structured:latest"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute structured alias create directory"
    );

    await Expect(
      Page.Locator(
        ".assistant-toolset-request"
      ).Last
    ).ToContainTextAsync(
      "CreateDirectory → create_directory"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.edit-applied\"]"
      ).Last
    ).ToContainTextAsync(
      "Created directory alias-dir."
    );
    Assert.IsTrue(Directory.Exists(Path.Combine(
      _environment.WorkspaceDirectory,
      "alias-dir"
    )));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task UnknownAmbiguousToolAliasIsRejectedWithoutExecution()
  {
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "hello.txt"
      ),
      "must remain unread"
    );
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "alpha:latest"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await StartMessageAsync(
      "execute unknown tool alias"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.planning-retry\"]"
      ).Last
    ).ToContainTextAsync(
      "no exact canonical name or registered alias matches"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.tool-name-normalized\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.proposed\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Page.Locator(
      "#cancel-request"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".activity > summary"
      ).Last
    ).ToContainTextAsync(
      "Canceled"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AliasNormalizationDoesNotBypassPathValidation()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "alpha:latest"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await StartMessageAsync(
      "execute alias path traversal"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.tool-name-normalized\"]"
      ).Filter(
        new()
        {
          HasText = "read_doc -> read_file (curated alias)"
        }
      ).Last
    ).ToContainTextAsync(
      "read_doc -> read_file (curated alias)"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.security-denied\"]"
      ).Filter(
        new()
        {
          HasText = "outside the trusted workspace"
        }
      ).Last
    ).ToContainTextAsync(
      "outside the trusted workspace"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.proposed\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    var executionId = await Page.EvaluateAsync<string>(
      "() => state.latestExecutionSessionId"
    );
    using (
      var review = await _environment.HttpClient.GetAsync(
        $"api/execution-sessions/{executionId}/review"
      )
    )
    {
      review.EnsureSuccessStatusCode();
      using var reviewDocument = JsonDocument.Parse(
        await review.Content.ReadAsStringAsync()
      );
      Assert.AreEqual(
        "rejected",
        reviewDocument.RootElement.GetProperty(
          "toolNameResolutions"
        )[0].GetProperty(
          "validationOutcome"
        ).GetString()
      );
    }
    await Page.Locator(
      "#cancel-request"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".activity > summary"
      ).Last
    ).ToContainTextAsync(
      "Canceled"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task UnknownToolProposalIsReplannedBeforeFailing()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "command-r:latest"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute retry unknown tool create file"
    );

    Assert.AreEqual(
      "hello from agent",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "hello.txt"
        )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.toolset-request-rejected\"]"
      )
    ).ToContainTextAsync(
      "no exact canonical name or registered alias matches"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.tooling-fallback\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.validation-error\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RejectedActionDoesNotWriteFile()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "command-r:latest"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await StartMessageAsync(
      "execute create file"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      )
    ).ToBeVisibleAsync();
    await Page.Locator(
      ".action-approval"
    ).GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Reject",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.rejected\"]"
      )
    ).ToBeAttachedAsync();
    await Expect(
      Page.Locator(
        ".activity > summary"
      )
    ).ToContainTextAsync(
      "Blocked"
    );
    Assert.IsFalse(
      File.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "hello.txt"
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoPolicyExecutesAllFileToolsInsideWorkspace()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute create directory"
    );
    Assert.IsTrue(
      Directory.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "generated"
        )
      )
    );
    await SendMessageAsync(
      "execute create file"
    );
    var file = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );
    Assert.AreEqual(
      "hello from agent",
      await File.ReadAllTextAsync(
        file
      )
    );
    await SendMessageAsync(
      "execute list files"
    );
    await SendMessageAsync(
      "execute read file"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.output\"]"
      ).Last
    ).ToContainTextAsync(
      "Read file: hello.txt."
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.output\"]"
      ).Last
    ).Not.ToContainTextAsync(
      "hello from agent"
    );
    await SendMessageAsync(
      "execute write file"
    );
    Assert.AreEqual(
      "rewritten by agent",
      await File.ReadAllTextAsync(
        file
      )
    );
    await File.WriteAllTextAsync(
      file,
      "hello"
    );
    await SendMessageAsync(
      "execute replace file"
    );
    Assert.AreEqual(
      "updated",
      await File.ReadAllTextAsync(
        file
      )
    );
    await File.WriteAllTextAsync(
      file,
      "hello"
    );
    await SendMessageAsync(
      "execute apply patch"
    );
    Assert.AreEqual(
      "patched",
      await File.ReadAllTextAsync(
        file
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    var obsoleteA = Path.Combine(
      _environment.WorkspaceDirectory,
      "obsolete-a.txt"
    );
    var obsoleteB = Path.Combine(
      _environment.WorkspaceDirectory,
      "obsolete-b.txt"
    );
    await File.WriteAllTextAsync(obsoleteA, "obsolete");
    await File.WriteAllTextAsync(obsoleteB, "obsolete");
    await SendMessageAsync(
      "execute delete files direct obsolete-a.txt and obsolete-b.txt"
    );
    Assert.IsFalse(File.Exists(obsoleteA));
    Assert.IsFalse(File.Exists(obsoleteB));
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ProjectProfileDetectsMarkersInstructionsAndShowsSuggestion()
  {
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "AGENTS.md"
      ),
      "Use the repository instructions."
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "Demo.csproj"
      ),
      "<Project Sdk=\"Microsoft.NET.Sdk\" />"
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "package.json"
      ),
      "{}"
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "playwright.config.js"
      ),
      "export default {};"
    );
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#open-workspace"
    ).ClickAsync();
    await Page.Locator(
      "#project-profile-section"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Expect(
      Page.Locator(
        "#project-profile-summary"
      )
    ).ToContainTextAsync(
      "dotnet"
    );
    await Expect(
      Page.Locator(
        "#project-profile-summary"
      )
    ).ToContainTextAsync(
      "node"
    );
    await Expect(
      Page.Locator(
        "#project-profile-details"
      )
    ).ToContainTextAsync(
      "1 AGENTS.md file(s)"
    );
    await Page.Locator(
      "#validation-profile-section"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Expect(
      Page.Locator(
        "#detected-validation-profile"
      )
    ).ToContainTextAsync(
      "Detected .NET and Playwright"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task DuplicateWorkspaceRootCreationIsRejectedAndReplannedAsExistingFileEdit()
  {
    var rootFile = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );
    await File.WriteAllTextAsync(
      rootFile,
      "existing root content"
    );
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "alpha:latest"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute duplicate workspace root edit"
    );

    Assert.AreEqual(
      "edited existing root file",
      await File.ReadAllTextAsync(
        rootFile
      )
    );
    Assert.IsFalse(
      File.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "workspace",
          "hello.txt"
        )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.semantic-repair-requested\"]"
      )
    ).ToContainTextAsync(
      "already the project root"
    );
    var plannerRequests = _environment.FakeOllama.Requests.Where(
      request => request.Model == "alpha:latest"
        && request.Messages.Any(
          message => message.Content.Contains(
            "duplicate workspace root edit",
            StringComparison.OrdinalIgnoreCase
          )
        )
    ).ToArray();
    Assert.IsGreaterThanOrEqualTo(3, plannerRequests.Length);
    Assert.IsTrue(
      plannerRequests.Any(
        request => request.Messages.Any(
          message => message.Content.Contains(
            "workspace is already the project root",
            StringComparison.Ordinal
          )
        )
      )
    );
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "alpha:latest"
          && request.Messages.Any(
            message => message.Content.Contains(
              "never prefix a path with the workspace display name",
              StringComparison.Ordinal
            )
          )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-error\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task MultipleNativeToolCallsExecuteEveryCallInOrder()
  {
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "NATIVE_MULTITOOL_V1 mutate"
    );

    Assert.AreEqual(
      "hello from agent",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "hello.txt"
        )
      )
    );
    Assert.IsTrue(
      Directory.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "additional-call"
        )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.planning-retry\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.IsTrue(
      _environment.FakeOllama.Requests
        .SelectMany(
          request => request.Messages
        )
        .All(
          message => message.ToolCalls.Count <= 3
        )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ConfiguredOllamaLimitsApplyAndSlowGenerationWarnsWithoutCancellation()
  {
    using var save = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        Context = _environment.BaselineSettings.Context with
        {
          DefaultContextTokens = 16_384,
          ProviderContextTokens = 24_576,
          ReservedResponseTokens = 3_072
        },
        Runtime = _environment.BaselineSettings.Runtime with
        {
          GenerationTimeoutSeconds = 1
        },
        OllamaRuntime = _environment.BaselineSettings.OllamaRuntime with
        {
          RoleDefaults = TestOllamaRuntimeDefaults.WithMaximum(
            24_576
          )
        },
        Execution = _environment.BaselineSettings.Execution with
        {
          DirectCoordinatorPlanningFailuresBeforeHandoff = 1,
          ResidentCoordinatorPlanningFailuresBeforeFailure = 1,
          MaxCoordinatorHandoffsPerTurn = 0,
          MaxToolOutputTokens = 768
        }
      }
    );
    save.EnsureSuccessStatusCode();

    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await StartMessageAsync(
      "execute configurable planner timeout"
    );

    await Expect(
      Page.Locator("[data-event-type=\"request.slow-warning\"]")
    ).ToContainTextAsync("Last meaningful Host activity");
    await Expect(
      Page.Locator("[data-event-type=\"error\"]")
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator(
        "[data-event-type=\"response.completed\"]"
      )
    ).ToHaveCountAsync(1);
    await Expect(
      Page.Locator(".message.assistant .activity").Last
    ).ToHaveAttributeAsync(
      "data-terminal",
      "true",
      new()
      {
        Timeout = 20_000
      }
    );

    var specialistRequests = _environment.FakeOllama.Requests.Where(
      request => request.Model == "alpha:latest"
        && !request.HasTools
        && request.Messages.Any(
          message => message.Content.Contains(
            "EXPERT_EXECUTION_GUIDANCE_V1",
            StringComparison.Ordinal
          )
        )
    ).ToArray();
    Assert.IsNotEmpty(specialistRequests);
    Assert.IsTrue(
      specialistRequests.All(
        request => request.ContextTokens == 24_576
          && request.PredictTokens == 12_288
      ),
      string.Join(
        ", ",
        specialistRequests.Select(request => $"ctx={request.ContextTokens};predict={request.PredictTokens}")
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task StructuredValidationProfileEditorPersistsWithoutShellTextarea()
  {
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "Demo.csproj"
      ),
      "<Project Sdk=\"Microsoft.NET.Sdk\" />"
    );
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator("[data-settings-target=\"workspaces\"]").ClickAsync();
    await Page.Locator("#settings-open-validation").ClickAsync();
    await Page.Locator(
      "#validation-profile-section"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Expect(
      Page.Locator("#detected-validation-profile")
    ).ToContainTextAsync("Detected suggestion:");
    await Page.Locator(
      "#use-detected-validation-empty"
    ).ClickAsync();
    await Page.Locator(
      "#validation-profile-name"
    ).FillAsync(
      "Saved detected profile"
    );
    await Expect(
      Page.Locator(
        "#validation-profile-section textarea"
      )
    ).ToHaveCountAsync(
      0
    );
    await Page.Locator(
      "#save-validation-profile"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#validation-profile-status"
      )
    ).ToContainTextAsync(
      "Profile saved"
    );
    await Page.ReloadAsync();
    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator("[data-settings-target=\"workspaces\"]").ClickAsync();
    await Page.Locator("#settings-open-validation").ClickAsync();
    await Page.Locator(
      "#validation-profile-section"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Expect(
      Page.Locator(
        "#validation-profile-name"
      )
    ).ToHaveValueAsync(
      "Saved detected profile"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NestedRepositoryInstructionsAppearInActivityAndReview()
  {
    var nested = Path.Combine(
      _environment.WorkspaceDirectory,
      "nested"
    );
    Directory.CreateDirectory(
      nested
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "AGENTS.md"
      ),
      "Root instruction."
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        nested,
        "AGENTS.md"
      ),
      "Nested instruction overrides root."
    );
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute create nested file"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"repository-instructions-loaded\"]"
      ).Last
    ).ToContainTextAsync(
      "AGENTS.md"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".change-review-context"
      ).First
    ).ToContainTextAsync(
      "nested/AGENTS.md"
    );
    Assert.AreEqual(
      "nested agent output",
      await File.ReadAllTextAsync(
        Path.Combine(
          nested,
          "hello.txt"
        )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-error\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExternalChangeAfterInspectionBlocksApprovedWrite()
  {
    var file = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );
    await File.WriteAllTextAsync(
      file,
      "hello"
    );
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await StartMessageAsync(
      "execute write file"
    );
    var approval = Page.Locator(
      ".action-approval"
    );
    await Expect(
      approval
    ).ToBeVisibleAsync();
    await File.WriteAllTextAsync(
      file,
      "external change"
    );
    await approval.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Approve",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-error\"]"
      )
    ).ToContainTextAsync(
      "current hash"
    );
    Assert.AreEqual(
      "external change",
      await File.ReadAllTextAsync(
        file
      )
    );
    await Expect(
      Page.Locator(
        ".review-changes"
      )
    ).ToBeVisibleAsync();
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#change-review-body"
      )
    ).ToContainTextAsync(
      "Conflict in hello.txt"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SequentialAgentEditsRefreshTheObservedFileHash()
  {
    var file = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );
    await File.WriteAllTextAsync(
      file,
      "hello"
    );
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute sequential apply patch"
    );

    Assert.AreEqual(
      "patched twice",
      await File.ReadAllTextAsync(
        file
      )
    );
    await Expect(
      Page.Locator(
        ".activity [data-event-type=\"action.edit-applied\"]"
      )
    ).ToHaveCountAsync(
      2
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"file-conflict-detected\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task TwoWorkspaceCorrectiveSmokeCoversGitHistoryResumeAndSettings()
  {
    var plainWorkspaceId = await ActiveWorkspaceIdAsync();
    var gitWorkspace = _environment.CreateWorkspaceDirectory(
      $"corrective-smoke-{Guid.NewGuid():N}"
    );
    _ = await RunGitTextAsync(
      gitWorkspace,
      "init",
      "-b",
      "main"
    );
    _ = await RunGitTextAsync(
      gitWorkspace,
      "config",
      "user.name",
      "Corrective Smoke"
    );
    _ = await RunGitTextAsync(
      gitWorkspace,
      "config",
      "user.email",
      "corrective-smoke@example.invalid"
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        gitWorkspace,
        "smoke.txt"
      ),
      "baseline"
    );
    _ = await RunGitTextAsync(
      gitWorkspace,
      "add",
      "--",
      "smoke.txt"
    );
    _ = await RunGitTextAsync(
      gitWorkspace,
      "commit",
      "-m",
      "smoke baseline"
    );
    await File.AppendAllTextAsync(
      Path.Combine(
        gitWorkspace,
        "smoke.txt"
      ),
      "\nworking change"
    );

    await Page.GotoAsync(
      "/"
    );
    await Expect(
      Page.Locator(
        "#git-badge"
      )
    ).ToHaveTextAsync(
      "Not initialized"
    );
    await OpenSettingsAsync();
    var settingsBounds = await Page.Locator(
      "#settings-dialog"
    ).BoundingBoxAsync();
    Assert.IsNotNull(
      settingsBounds
    );
    Assert.IsGreaterThan(
      0.93 * 1280,
      settingsBounds.Width
    );
    await Expect(
      Page.Locator(
        "#settings-navigation"
      )
    ).ToBeVisibleAsync();
    await Page.Locator(
      "[data-settings-target=\"workspaces\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#settings-git"
      )
    ).ToBeInViewportAsync();
    await Page.Locator(
      "#cancel-settings"
    ).ClickAsync();

    await Page.Locator(
      "#open-workspace"
    ).ClickAsync();
    await Page.Locator(
      "#workspace-profile-name"
    ).FillAsync(
      "Git smoke"
    );
    await Page.Locator(
      "#trusted-workspace-path"
    ).FillAsync(
      gitWorkspace
    );
    await Page.Locator("#workspace-submit").ClickAsync();
    await Expect(
      Page.Locator(
        "#git-summary"
      )
    ).ToContainTextAsync(
      "main"
    );
    await Expect(Page.Locator("#workspace-dialog")).ToBeHiddenAsync();
    await Page.Locator(
      "#git-card"
    ).ClickAsync();
    await Expect(Page.Locator("#git-dialog")).ToBeVisibleAsync();
    await Page.Locator(
      "[data-git-view=\"working-tree\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-file-list"
      )
    ).ToContainTextAsync(
      "smoke.txt"
    );
    await Page.Locator(
      "#dismiss-git"
    ).ClickAsync();

    await Page.Locator(
      "#session-history"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Page.Locator(
      "#enable-session-history"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#conversation-persistence"
      )
    ).ToContainTextAsync(
      "Saved locally"
    );
    await SendMessageAsync(
      "Corrective smoke conversation."
    );
    await Expect(
      Page.Locator(
        "#send-button-label"
      )
    ).ToHaveTextAsync(
      "Send"
    );
    await Page.Locator(
      "#new-conversation"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".message"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "#new-conversation"
      )
    ).ToBeEnabledAsync();
    await Page.Locator(
      "#session-history"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Page.Locator(
      ".project-accordion.active"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Page.Locator(
      "#recent-sessions .session-entry"
    ).Filter(
      new()
      {
        HasText = "Corrective smoke conversation."
      }
    ).Locator(".session-entry-content").ClickAsync();
    await Expect(
      Page.Locator(
        ".message.user"
      )
    ).ToContainTextAsync(
      "Corrective smoke conversation."
    );
    await Expect(
      Page.Locator(
        "#new-conversation"
      )
    ).ToBeEnabledAsync();

    var previousProject = Page.Locator(
      $".project-accordion[data-workspace-id=\"{plainWorkspaceId}\"]"
    );
    await previousProject.EvaluateAsync("element => element.open = true");
    await previousProject.Locator(".project-activate").ClickAsync();
    await Expect(
      Page.Locator(
        $".project-accordion[data-workspace-id=\"{plainWorkspaceId}\"].active"
      )
    ).ToBeVisibleAsync();
    await Expect(
      Page.Locator(
        "#git-badge"
      )
    ).ToHaveTextAsync(
      "Not initialized"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await Page.Locator(
      "#git-card"
    ).ClickAsync();
    await Expect(Page.Locator("#git-dialog")).ToBeVisibleAsync();
    await Page.Locator(
      "#initialize-git"
    ).ClickAsync();
    await ConfirmAppModalAsync();
    await Expect(
      Page.Locator(
        "#git-summary"
      )
    ).ToContainTextAsync(
      "main"
    );
  }
}
