using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgenticRouter.Api.Benchmarking;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;
using Microsoft.Playwright;
using Microsoft.Playwright.MSTest;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class ExecutionStateEndToEndTests : ChatEndToEndTestBase<ExecutionStateEndToEndTests>
{
  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  [DoNotParallelize]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task CompletionFooterAggregatesInferenceAndPreservesItInHistory(bool missingUsage)
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true });
    history.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("ask");
    await StartMessageAsync("footer inference metrics create file" + (missingUsage ? " missing usage" : ""));
    var approve = Page.Locator(".action-approval").GetByRole(AriaRole.Button,
      new() { Name = "Approve", Exact = true });
    await Expect(approve).ToBeVisibleAsync();
    var liveHeader = Page.Locator(".execution-session-header.is-live").Last;
    await Expect(liveHeader.Locator("[data-metric=tokens]")).ToBeVisibleAsync();
    await Expect(liveHeader.Locator("[data-metric=throughput]")).ToBeVisibleAsync();
    await Page.WaitForTimeoutAsync(1800);
    await approve.ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
    var footer = Page.Locator(".execution-session-footer").Last;
    await Expect(footer).ToBeVisibleAsync();
    await Expect(footer.Locator(".execution-footer-heading summary")).ToContainTextAsync("Host summary");
    await Expect(footer.Locator(".execution-footer-panel .execution-footer-state")).ToHaveTextAsync("completed");
    await Expect(footer.Locator(".execution-footer-bottom .review-changes")).ToBeVisibleAsync();
    await Expect(footer.Locator(".execution-footer-bottom .copy-message")).ToBeEnabledAsync();
    var executionId = await Page.EvaluateAsync<string>("() => state.latestExecutionSessionId");
    using var response = await _environment.HttpClient.GetAsync($"api/execution-sessions/{executionId}/review");
    response.EnsureSuccessStatusCode();
    var summary = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["summary"]!;
    var metrics = summary["inferenceMetrics"]!;
    if (missingUsage)
    {
      Assert.IsNull(metrics["outputTokens"]);
      Assert.IsNull(metrics["tokensPerSecond"]);
      await Expect(footer.Locator("[data-metric=tokens], [data-metric=throughput]")).ToHaveCountAsync(2);
      await Expect(footer.Locator("[data-metric=tokens]")).ToHaveAttributeAsync("data-metric-state", "unavailable");
      await Expect(footer.Locator("[data-metric=throughput]")).ToHaveAttributeAsync("title", "Provider token count unavailable.");
    }
    else
    {
      Assert.AreEqual(130L, metrics["outputTokens"]!.GetValue<long>());
      Assert.AreEqual(1900d, metrics["generationMilliseconds"]!.GetValue<double>());
      Assert.AreEqual(130_000d / 1900, metrics["tokensPerSecond"]!.GetValue<double>());
      await Expect(footer.Locator("[data-metric=tokens]")).ToContainTextAsync("130");
      await Expect(footer.Locator("[data-metric=throughput]")).ToContainTextAsync("68.42");
    }
    var ttft = metrics["timeToFirstTokenMilliseconds"]!.GetValue<double>();
    Assert.IsGreaterThanOrEqualTo(150d, ttft, "Empty metadata must not count as a token.");
    Assert.IsLessThan(600d, ttft, "TTFT must remain from the first inference.");
    await Expect(footer.Locator("[data-metric=ttft]")).ToBeVisibleAsync();
    await Expect(footer).ToContainTextAsync("Target:");
    await Expect(footer).ToContainTextAsync("Specialist:");
    await Expect(footer).ToContainTextAsync("1 files");
    foreach (var width in new[] { 1280, 760, 390 })
    {
      await Page.SetViewportSizeAsync(width, 800);
      Assert.IsTrue(await footer.EvaluateAsync<bool>("""
        footer => {
          const bounds = footer.getBoundingClientRect();
          return [...footer.querySelectorAll('.execution-footer-metric, .execution-footer-activity > span, button, summary')]
            .every(item => item.getBoundingClientRect().right <= bounds.right + 1)
            && !footer.querySelector('.divider')
            && ![...footer.children].some(item => /^[|·]$/.test(item.textContent.trim()));
        }
        """), "Wrapping must preserve complete badges/items without orphan separators or overflow.");
      await footer.ScreenshotAsync(new()
      {
        Path = Path.Combine(Path.GetTempPath(),
        $"ar-completion-footer-{missingUsage}-{width}.png")
      });
    }
    await Page.SetViewportSizeAsync(1280, 800);
    await footer.ScrollIntoViewIfNeededAsync();
    await Page.ScreenshotAsync(new()
    {
      Path = Path.Combine(Path.GetTempPath(),
      $"ar-completion-footer-{missingUsage}.png"),
      FullPage = true
    });
    var conversationId = await Page.EvaluateAsync<string>("() => state.conversationSessionId");
    var saved = JsonNode.Parse(await _environment.HttpClient.GetStringAsync(
      $"api/sessions/{conversationId}?workspaceId={workspaceId}"))!;
    var savedAssistant = saved["messages"]!.AsArray().Last(item => item!["role"]!.GetValue<string>() == "assistant")!;
    Assert.AreEqual("completed", saved["state"]!.GetValue<string>());
    Assert.AreEqual(1, saved["messages"]!.AsArray().Count(item => item!["role"]!.GetValue<string>() == "assistant"));
    var savedTerminal = savedAssistant["timeline"]!.AsArray().Single(item => item!["type"]!.GetValue<string>() == "response.completed")!;
    Assert.AreEqual(metrics.ToJsonString(), savedTerminal["executionSession"]!["inferenceMetrics"]!.ToJsonString());
    await _environment.RestartApplicationAsync();
    await Page.ReloadAsync();
    await Page.Locator("#recent-sessions").EvaluateAsync("element => element.open = true");
    await Page.Locator($".session-entry[data-session-id='{conversationId}'] .session-entry-content").ClickAsync();
    footer = Page.Locator(".execution-session-footer").Last;
    await Expect(footer.Locator("[data-metric=ttft]")).ToBeVisibleAsync();
    await Expect(footer.Locator("[data-metric=tokens]")).ToHaveCountAsync(1);
    await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(1);
    await Page.Locator(".review-changes").Last.ClickAsync();
    using var restored = await _environment.HttpClient.GetAsync($"api/execution-sessions/{executionId}/review");
    restored.EnsureSuccessStatusCode();
    Assert.AreEqual(metrics.ToJsonString(),
      JsonNode.Parse(await restored.Content.ReadAsStringAsync())!["summary"]!["inferenceMetrics"]!.ToJsonString());
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task DirectApprovalRetainsItsAuthorityAfterBrowserReload()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true });
    history.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("ask");
    await StartMessageAsync("execute create file");
    await Expect(Page.Locator(".action-approval")).ToBeVisibleAsync();
    await Page.ReloadAsync();
    var approve = Page.Locator(".action-approval").GetByRole(AriaRole.Button, new() { Name = "Approve", Exact = true });
    await Expect(approve).ToBeEnabledAsync();
    await approve.ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity")).ToHaveAttributeAsync("data-terminal", "true");
    await Expect(Page.Locator(".assistant-answer.error")).ToHaveCountAsync(0);
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(1);
  }

  [TestMethod]
  [DataRow(false, "completed", true)]
  [DataRow(true, "completed", true)]
  [DataRow(false, "cancelled", true)]
  [DataRow(false, "completed", false)]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task ActiveChatSurvivesBrowserLossAndReattachesWithoutResubmitting(bool closePage, string outcome, bool historyEnabled)
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = historyEnabled });
    history.EnsureSuccessStatusCode();
    var runtime = Path.Combine(_environment.DataDirectory, "qwen-code-runtime");
    var release = Path.Combine(runtime, "sticky-status-release.txt");
    if (File.Exists(release)) File.Delete(release);
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3.8:27b-gpu0");
    await Page.SelectComposerOptionAsync("#harness-selector", "qwen-code");
    await StartMessageAsync("sticky status fixture");
    await Expect(Page.Locator(".assistant-work")).ToContainTextAsync("Progress observation 90");
    var savedRun = await Page.EvaluateAsync<string>("JSON.parse(localStorage.getItem('agentic-router.live-chat-run')).id");
    using var duplicate = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
    {
      workspaceId = await ActiveWorkspaceIdAsync(),
      chatRunId = savedRun,
      message = "Must not be submitted twice",
      model = "qwen3.8:27b-gpu0"
    });
    Assert.AreEqual(HttpStatusCode.Conflict, duplicate.StatusCode);
    var promptBefore = await File.ReadAllTextAsync(Path.Combine(runtime, "fake-qwen-prompt.json"));
    var page = Page;
    try
    {
      if (closePage)
      {
        page = await Context.NewPageAsync();
        await Page.CloseAsync();
        await page.GotoAsync(_environment.BaseUri.ToString());
      }
      else await page.ReloadAsync();
      await Expect(page.Locator(".assistant-work")).ToContainTextAsync("Progress observation 90");
      await Expect(page.Locator("#cancel-request")).ToBeVisibleAsync();
      using var running = await _environment.HttpClient.GetAsync($"api/chat/runs/{savedRun}");
      running.EnsureSuccessStatusCode();
      Assert.IsFalse(JsonNode.Parse(await running.Content.ReadAsStringAsync())!["completed"]!.GetValue<bool>());
      Assert.AreEqual(promptBefore, await File.ReadAllTextAsync(Path.Combine(runtime, "fake-qwen-prompt.json")));
      if (outcome == "cancelled") await page.Locator("#cancel-request").ClickAsync();
      await File.WriteAllTextAsync(release, outcome);
      await Expect(page.Locator(".message.assistant .activity")).ToHaveAttributeAsync("data-terminal", "true");
      await Expect(page.Locator(".message.user")).ToHaveCountAsync(1);
      await Expect(page.Locator(".message.assistant")).ToHaveCountAsync(1);
      if (outcome == "completed") await Expect(page.Locator(".assistant-answer")).ToContainTextAsync("Final verified fixture response.");
      else await Expect(page.Locator(".activity > summary")).ToContainTextAsync("Canceled");
      Assert.AreEqual(promptBefore, await File.ReadAllTextAsync(Path.Combine(runtime, "fake-qwen-prompt.json")));
    }
    finally
    {
      await File.WriteAllTextAsync(release, outcome);
      using var cancelled = await _environment.HttpClient.PostAsync($"api/chat/runs/{savedRun}/cancel", null);
      if (page != Page) await page.CloseAsync();
    }
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task OpeningSavedConversationShowsChatLoaderUntilHistoryIsReady()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using (var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history",
      new { enabled = true }
    ))
    {
      history.EnsureSuccessStatusCode();
    }
    using (var saved = await _environment.HttpClient.PutAsJsonAsync(
      "api/sessions/current",
      new
      {
        sessionId = "history-loader-v1",
        messages = new object[]
        {
          new { role = "user", content = "Load this saved conversation." },
          new { role = "assistant", content = "Saved history is ready." }
        },
        interactionMode = "chat",
        selectedModel = "alpha:latest",
        state = "completed"
      }
    ))
    {
      saved.EnsureSuccessStatusCode();
    }
    await Page.RouteAsync(
      "**/api/sessions/history-loader-v1/open",
      async route =>
      {
        await Task.Delay(400);
        await route.ContinueAsync();
      }
    );
    await Page.GotoAsync("/");
    var open = Page.Locator(
      ".session-entry[data-session-id=\"history-loader-v1\"] .session-entry-content"
    );

    await open.ClickAsync();

    var loader = Page.Locator("#conversation-history-loader");
    await Expect(loader).ToBeVisibleAsync();
    await Expect(loader).ToContainTextAsync("Loading conversation…");
    await Expect(Page.Locator("#messages")).ToHaveAttributeAsync("aria-busy", "true");
    await Expect(Page.Locator("#message-input")).ToBeDisabledAsync();
    var loaderBounds = await loader.EvaluateAsync<double[]>(
      """
      loader => {
        const loaderRect = loader.getBoundingClientRect();
        const messagesRect = document.querySelector('#messages').getBoundingClientRect();
        return [
          Math.abs(loaderRect.top - messagesRect.top),
          Math.abs(loaderRect.bottom - messagesRect.bottom)
        ];
      }
      """
    );
    Assert.IsLessThanOrEqualTo(1d, loaderBounds[0]);
    Assert.IsLessThanOrEqualTo(1d, loaderBounds[1]);
    await Expect(Page.Locator(".message.user")).ToContainTextAsync(
      "Load this saved conversation."
    );
    await Expect(Page.Locator(".assistant-answer")).ToContainTextAsync(
      "Saved history is ready."
    );
    await Expect(loader).ToBeHiddenAsync();
    await Expect(Page.Locator("#messages")).Not.ToHaveAttributeAsync("aria-busy", "true");
    await Expect(Page.Locator("#message-input")).ToBeEnabledAsync();
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task LargeHistoryPagesByEventCountAndReplaysWithoutBlockingTheBrowser()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true });
    history.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute create file");
    using var listed = await _environment.HttpClient.GetAsync("api/sessions");
    var sessionId = JsonNode.Parse(await listed.Content.ReadAsStringAsync())!["recent"]![0]!["id"]!.GetValue<string>();
    var path = Path.Combine(_environment.DataDirectory, "workspaces", workspaceId, "sessions", sessionId + ".json");
    var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
    var messages = saved["messages"]!.AsArray();
    var timeline = messages[1]!["timeline"]!.AsArray();
    var originalTimeline = timeline.Select(item => item!.DeepClone()).ToArray();
    timeline.Clear();
    for (var index = 0; index < 30_000; index++)
    {
      timeline.Add(new JsonObject
      {
        ["requestId"] = "large-history",
        ["type"] = "reasoning.delta",
        ["timestamp"] = DateTimeOffset.UtcNow,
        ["contentBlockId"] = "large-thinking",
        ["reasoningDelta"] = $"Observation {index}. "
      });
      if (index % 20 == 19)
        timeline.Add(new JsonObject
        {
          ["requestId"] = "large-history",
          ["type"] = "target.model-resolved",
          ["timestamp"] = DateTimeOffset.UtcNow,
          ["selectedModel"] = "alpha:latest",
          ["message"] = "Target model: alpha:latest."
        });
    }
    foreach (var item in originalTimeline) timeline.Add(item);
    messages.Add(new JsonObject { ["role"] = "user", ["content"] = "Latest question" });
    messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = "Latest answer" });
    await File.WriteAllTextAsync(path, saved.ToJsonString());
    await _environment.RestartApplicationAsync();
    using var opened = await _environment.HttpClient.GetAsync($"api/sessions/{sessionId}?workspaceId={workspaceId}");
    opened.EnsureSuccessStatusCode();
    var view = JsonNode.Parse(await opened.Content.ReadAsStringAsync())!;
    Assert.AreEqual(2, view["presentationOffset"]!.GetValue<int>());
    Assert.IsNull(view["messages"]![1]!["timeline"]);
    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync("element => element.open = true");
    await Page.Locator($".session-entry[data-session-id=\"{sessionId}\"] .session-entry-content").ClickAsync();
    await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(1);
    await Expect(Page.Locator(".assistant-answer")).ToHaveTextAsync("Latest answer");
    await Page.EvaluateAsync("""
      () => {
        window.historyReplayFrames = 0;
        const sample = () => {
          const thinking = document.querySelector('[data-content-block-id="large-thinking"]');
          const count = Number(thinking?.dataset.deltaCount ?? 0);
          if (count > 0 && count < 30000) window.historyReplayFrames++;
          if (count < 30000) requestAnimationFrame(sample);
        };
        requestAnimationFrame(sample);
      }
      """);
    await Page.Locator(".see-more-history").ClickAsync();
    await Expect(Page.Locator(".see-more-history")).ToHaveCountAsync(0, new() { Timeout = 30_000 });
    var thinking = Page.Locator("[data-content-block-id=\"large-thinking\"]");
    await Expect(thinking).ToHaveAttributeAsync("data-delta-count", "30000");
    var text = await thinking.Locator(".assistant-reasoning-body").TextContentAsync();
    Assert.AreEqual(string.Concat(Enumerable.Range(0, 30_000).Select(index => $"Observation {index}. ")), text);
    Assert.IsLessThan(100, await thinking.Locator(".assistant-reasoning-body")
      .EvaluateAsync<int>("body => body.childNodes.length"),
      "Large reasoning streams should not create one DOM node per delta.");
    Assert.IsGreaterThan(1, await Page.EvaluateAsync<int>("window.historyReplayFrames"),
      "The browser must paint during a single large message replay, not only after it finishes.");
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(2);
    await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(2);
    await Expect(Page.Locator(".message.assistant .execution-session-footer").First).ToBeVisibleAsync();
    using var exported = await _environment.HttpClient.GetAsync($"api/sessions/{sessionId}/export");
    exported.EnsureSuccessStatusCode();
    var original = JsonNode.Parse(await exported.Content.ReadAsStringAsync())!;
    var exportedTimeline = original["messages"]![1]!["timeline"]!.AsArray();
    Assert.AreEqual(text, string.Concat(exportedTimeline
      .Where(item => item!["contentBlockId"]?.GetValue<string>() == "large-thinking")
      .Select(item => item!["reasoningDelta"]?.GetValue<string>())));
    Assert.HasCount(30_000, exportedTimeline.Where(item =>
      item!["contentBlockId"]?.GetValue<string>() == "large-thinking"));
    Assert.HasCount(1500, exportedTimeline.Where(item =>
      item!["requestId"]?.GetValue<string>() == "large-history"
      && item["type"]!.GetValue<string>() == "target.model-resolved"));
  }

  [TestMethod]
  [DataRow(1280, "completed")]
  [DataRow(390, "failed")]
  [DataRow(1280, "cancelled")]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExecutionStatusSticksWhileRunningAndClosesWithOneStaticCopy(int width, string outcome)
  {
    var release = Path.Combine(_environment.DataDirectory, "qwen-code-runtime", "sticky-status-release.txt");
    if (File.Exists(release)) File.Delete(release);
    await Page.SetViewportSizeAsync(width, 800);
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3.8:27b-gpu0");
    await Page.SelectComposerOptionAsync("#harness-selector", "qwen-code");
    await StartMessageAsync("sticky status fixture");
    var assistant = Page.Locator(".message.assistant").Last;
    var header = assistant.Locator(".execution-session-header");
    var footer = assistant.Locator(".execution-session-footer");
    try
    {
      await Expect(assistant.Locator(".assistant-work")).ToContainTextAsync("Progress observation 90");
      await Expect(header).ToHaveClassAsync(new Regex("is-live"));
      await Expect(footer).ToBeHiddenAsync();
      await Page.Locator("#messages").EvaluateAsync("element => element.scrollTop = 0");
      Assert.IsTrue(await header.EvaluateAsync<bool>("""
        header => {
          const viewport = document.querySelector('#messages');
          return header.getBoundingClientRect().top > viewport.getBoundingClientRect().top
            + parseFloat(getComputedStyle(viewport).paddingTop) + 2;
        }
        """), "Before scrolling, the header must remain in its original position.");
      await Page.Locator("#messages").EvaluateAsync("element => element.scrollTop = element.scrollHeight");
      await Expect(header).ToBeInViewportAsync();
      var metrics = await header.EvaluateAsync<double[]>("""
        header => {
          const rect = header.getBoundingClientRect();
          const messages = document.querySelector('#messages');
          const viewport = messages.getBoundingClientRect();
          const contentTop = viewport.top + parseFloat(getComputedStyle(messages).paddingTop);
          return [Math.abs(rect.top - contentTop), rect.right - viewport.right,
            document.querySelector('#messages').scrollWidth - document.querySelector('#messages').clientWidth];
        }
        """);
      var runningScreenshot = Path.Combine(TestContext.TestResultsDirectory!, $"execution-sticky-{width}-{outcome}.png");
      await Page.ScreenshotAsync(new() { Path = runningScreenshot });
      TestContext.AddResultFile(runningScreenshot);
      Assert.IsLessThanOrEqualTo(2d, metrics[0], "The running status must stay at the chat viewport top.");
      Assert.IsLessThanOrEqualTo(1d, metrics[1]);
      Assert.IsLessThanOrEqualTo(1d, metrics[2]);
      await Page.Locator("#runtime-details > summary").ClickAsync();
      await Expect(Page.Locator(".runtime-popover")).ToBeVisibleAsync();
      Assert.IsTrue(await header.EvaluateAsync<bool>("""
        header => {
          const popover = document.querySelector('.runtime-popover');
          const a = header.getBoundingClientRect(), b = popover.getBoundingClientRect();
          const left = Math.max(a.left, b.left), right = Math.min(a.right, b.right);
          const top = Math.max(a.top, b.top), bottom = Math.min(a.bottom, b.bottom);
          if (right <= left || bottom <= top) return false;
          return popover.contains(document.elementFromPoint((left + right) / 2, (top + bottom) / 2));
        }
        """), "The resource panel must receive pointer hits above the overlapping live execution header.");
      var layeringScreenshot = Path.Combine(TestContext.TestResultsDirectory!, $"resources-above-execution-{width}-{outcome}.png");
      await Page.ScreenshotAsync(new() { Path = layeringScreenshot });
      TestContext.AddResultFile(layeringScreenshot);
      await Page.Locator("#runtime-details > summary").ClickAsync();
      await Expect(assistant.Locator(".assistant-reasoning")).ToContainTextAsync("Preserved thinking content");
      if (outcome == "cancelled") await Page.Locator("#cancel-request").ClickAsync();
      await File.WriteAllTextAsync(release, outcome);
      await Expect(assistant.Locator(".activity")).ToHaveAttributeAsync("data-terminal", "true");
      await Expect(header).Not.ToHaveClassAsync(new Regex("is-live"));
      await Expect(footer).ToHaveCountAsync(1);
      await Expect(footer).ToBeVisibleAsync();
      foreach (var text in (await header.InnerTextAsync()).Split([" · ", "\n"], StringSplitOptions.RemoveEmptyEntries))
        await Expect(footer).ToContainTextAsync(text, new() { IgnoreCase = true });
      await Expect(footer.Locator(".execution-footer-state")).ToHaveTextAsync(outcome);
      Assert.AreEqual("static", await header.EvaluateAsync<string>("element => getComputedStyle(element).position"));
      Assert.AreEqual("static", await footer.EvaluateAsync<string>("element => getComputedStyle(element).position"));
      Assert.IsTrue(await footer.EvaluateAsync<bool>("element => element.previousElementSibling.classList.contains('activity') && element.querySelectorAll('.message-actions').length === 1"));
    }
    finally { await File.WriteAllTextAsync(release, "cancelled"); }
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitCardAndPanelExposeAuthoritativeBoundedRepositoryViews()
  {
    _ = await InitializeDeliveryRepositoryAsync();
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "baseline.txt"
      ),
      "working tree change"
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "staged.txt"
      ),
      "staged change"
    );
    await RunGitAsync(
      "add",
      "--",
      "staged.txt"
    );
    await RunGitAsync(
      "remote",
      "set-url",
      "origin",
      "https://remote-user:remote-secret@example.test/repository.git?token=hidden"
    );
    await File.WriteAllBytesAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "binary.dat"
      ),
      [
        0,
        1,
        2,
        3,
        255
      ]
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "large.txt"
      ),
      new string(
        'x',
        80_000
      )
    );

    await Page.GotoAsync(
      "/"
    );
    await Expect(
      Page.Locator(
        "#git-summary"
      )
    ).ToContainTextAsync(
      "main"
    );
    await Expect(
      Page.Locator(
        "#git-badge"
      )
    ).ToContainTextAsync(
      "changes"
    );
    await Expect(Page.Locator("#app-loader")).ToBeHiddenAsync();
    await Expect(Page.Locator("#message-input")).ToBeFocusedAsync();
    await Page.Locator(
      "#git-card"
    ).FocusAsync();
    await Page.Locator(
      "#git-card"
    ).PressAsync(
      "Enter"
    );
    await Expect(Page.Locator("#git-dialog")).ToBeVisibleAsync();
    await Expect(
      Page.Locator(
        "#git-overview-section"
      )
    ).ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Expect(
      Page.Locator(
        "#git-configuration-section"
      )
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Expect(
      Page.Locator(
        "#git-overview"
      )
    ).ToContainTextAsync(
      "Latest commit"
    );
    await Expect(
      Page.Locator(
        "#git-overview"
      )
    ).ToContainTextAsync(
      "test baseline"
    );
    await Expect(
      Page.Locator(
        "#git-overview"
      )
    ).ToContainTextAsync(
      "origin/main"
    );
    await Expect(
      Page.Locator(
        "#git-overview"
      )
    ).ToContainTextAsync(
      "Git version"
    );
    await Expect(
      Page.Locator(
        "#git-remotes"
      )
    ).ToContainTextAsync(
      "example.test/repository.git"
    );
    await Expect(
      Page.Locator(
        "#git-remotes"
      )
    ).Not.ToContainTextAsync(
      "remote-secret"
    );
    await Expect(
      Page.Locator(
        "#git-remotes"
      )
    ).Not.ToContainTextAsync(
      "token=hidden"
    );
    await Page.Locator(
      "#git-configuration-section > summary"
    ).ClickAsync();

    await Page.Locator(
      "[data-git-view=\"working-tree\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-file-list"
      )
    ).ToContainTextAsync(
      "baseline.txt"
    );
    await Expect(
      Page.Locator(
        "#git-file-list"
      )
    ).ToContainTextAsync(
      "binary.dat"
    );
    await Page.Locator(
      "#git-file-list button"
    ).Filter(
      new()
      {
        HasText = "binary.dat"
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-diff-metadata"
      )
    ).ToContainTextAsync(
      "binary"
    );
    await Page.Locator(
      "#git-file-list button"
    ).Filter(
      new()
      {
        HasText = "large.txt"
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-diff-metadata"
      )
    ).ToContainTextAsync(
      "truncated"
    );

    await Page.Locator(
      "[data-git-view=\"staged\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-file-list"
      )
    ).ToContainTextAsync(
      "staged.txt"
    );
    await Page.Locator(
      "[data-git-view=\"last-commit\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-file-list"
      )
    ).ToContainTextAsync(
      "baseline.txt"
    );

    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "external-refresh.txt"
      ),
      "external"
    );
    await Page.Locator(
      "#refresh-git"
    ).ClickAsync();
    await Page.Locator(
      "[data-git-view=\"working-tree\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-file-list"
      )
    ).ToContainTextAsync(
      "external-refresh.txt"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitCurrentSessionViewExcludesPreExistingWorkspaceChanges()
  {
    _ = await InitializeDeliveryRepositoryAsync();
    await File.AppendAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "preexisting.txt"
      ),
      "\nuser change"
    );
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
    await Page.Locator(
      "#git-card"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-file-list"
      )
    ).ToContainTextAsync(
      "hello.txt"
    );
    await Expect(
      Page.Locator(
        "#git-file-list"
      )
    ).Not.ToContainTextAsync(
      "preexisting.txt"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitInitializationAndIdentityRemainExplicitAndRepositoryScoped()
  {
    var globalBefore = await RunGitAllowFailureAsync(
      _environment.WorkspaceDirectory,
      "config",
      "--global",
      "--list"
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
    await Page.Locator(
      "#git-card"
    ).ClickAsync();
    await Expect(Page.Locator("#git-dialog")).ToBeVisibleAsync();
    await Page.Locator(
      "#initialize-git"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#app-modal"
      )
    ).ToContainTextAsync(
      "Execute mode"
    );
    Assert.IsFalse(
      Directory.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          ".git"
        )
      )
    );

    await Page.Locator(
      "#app-modal-confirm"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-dialog"
      )
    ).Not.ToBeVisibleAsync();
    await Expect(
      Page.Locator(
        ".mode-option[data-mode=\"execute\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-pressed",
      "true"
    );
    await Page.Locator(
      "#git-card"
    ).ClickAsync();
    await Page.Locator(
      "#initialize-git"
    ).ClickAsync();
    Assert.IsFalse(
      Directory.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          ".git"
        )
      )
    );

    await Expect(Page.Locator("#app-modal")).ToBeVisibleAsync();
    await Page.Locator("#app-modal-confirm").ClickAsync();
    await Expect(
      Page.Locator(
        "#git-action-status"
      )
    ).ToContainTextAsync(
      "Repository initialized on main"
    );
    Assert.AreEqual(
      "main",
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "symbolic-ref",
        "--short",
        "HEAD"
      )
    );
    var head = await RunGitAllowFailureAsync(
      _environment.WorkspaceDirectory,
      "rev-parse",
      "--verify",
      "HEAD"
    );
    Assert.AreNotEqual(
      0,
      head.ExitCode
    );
    Assert.AreEqual(
      string.Empty,
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "status",
        "--short"
      )
    );
    Assert.AreEqual(
      string.Empty,
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "remote"
      )
    );

    await Page.Locator("#git-configuration-section > summary").ClickAsync();
    await Expect(Page.Locator("#git-user-name")).ToHaveAttributeAsync("readonly", string.Empty);
    await Expect(Page.Locator("#git-origin-url")).ToHaveAttributeAsync("readonly", string.Empty);
    await Page.Locator("#edit-git-configuration").ClickAsync();
    await Expect(Page.Locator("#git-user-name")).Not.ToHaveAttributeAsync("readonly", string.Empty);
    await Page.Locator("#git-user-name").FillAsync("Repository User");
    await Page.Locator("#git-user-email").FillAsync("repository-user@example.invalid");
    await Page.Locator("#git-origin-url").FillAsync("https://example.invalid/owner/repository.git");
    await Page.Locator("#save-git-configuration").ClickAsync();
    await Expect(Page.Locator("#app-modal")).ToContainTextAsync("origin");
    await Page.Locator("#app-modal-confirm").ClickAsync();
    await Expect(
      Page.Locator(
        "#git-action-status"
      )
    ).ToContainTextAsync(
      "Local repository configuration saved.",
      new() { Timeout = 15_000 }
    );
    Assert.AreEqual(
      "Repository User",
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "config",
        "--local",
        "user.name"
      )
    );
    Assert.AreEqual(
      "repository-user@example.invalid",
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "config",
        "--local",
        "user.email"
      )
    );
    Assert.AreEqual(
      "https://example.invalid/owner/repository.git",
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "remote",
        "get-url",
        "origin"
      )
    );
    using (
      var rejectedRemote = await _environment.HttpClient.PostAsJsonAsync(
        "api/git/remote/preview",
        new
        {
          remoteName = "origin",
          url = "https://user:secret@example.invalid/repository.git"
        }
      )
    )
    {
      Assert.AreEqual(
        HttpStatusCode.BadRequest,
        rejectedRemote.StatusCode
      );
      Assert.Contains(
        "git-remote-url-invalid",
        await rejectedRemote.Content.ReadAsStringAsync()
      );
    }
    using (
      var rejectedQuery = await _environment.HttpClient.PostAsJsonAsync(
        "api/git/remote/preview",
        new
        {
          remoteName = "origin",
          url = "https://example.invalid/repository.git?token=secret"
        }
      )
    )
    {
      Assert.AreEqual(
        HttpStatusCode.BadRequest,
        rejectedQuery.StatusCode
      );
    }
    var globalAfter = await RunGitAllowFailureAsync(
      _environment.WorkspaceDirectory,
      "config",
      "--global",
      "--list"
    );
    Assert.AreEqual(
      globalBefore,
      globalAfter
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitCardSurfacesDetachedHeadAndMergeConflicts()
  {
    _ = await InitializeDeliveryRepositoryAsync();
    await RunGitAsync(
      "checkout",
      "--detach",
      "HEAD"
    );
    await Page.GotoAsync(
      "/"
    );
    await Expect(
      Page.Locator(
        "#git-card"
      )
    ).ToHaveAttributeAsync(
      "aria-label",
      new Regex(
        "detached",
        RegexOptions.IgnoreCase
      )
    );

    await RunGitAsync(
      "checkout",
      "main"
    );
    await RunGitAsync(
      "checkout",
      "-b",
      "conflict-side"
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "baseline.txt"
      ),
      "side"
    );
    await RunGitAsync(
      "add",
      "--",
      "baseline.txt"
    );
    await RunGitAsync(
      "commit",
      "-m",
      "side change"
    );
    await RunGitAsync(
      "checkout",
      "main"
    );
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "baseline.txt"
      ),
      "main"
    );
    await RunGitAsync(
      "add",
      "--",
      "baseline.txt"
    );
    await RunGitAsync(
      "commit",
      "-m",
      "main change"
    );
    var merge = await RunGitAllowFailureAsync(
      _environment.WorkspaceDirectory,
      "merge",
      "conflict-side"
    );
    Assert.AreNotEqual(
      0,
      merge.ExitCode
    );

    await Page.Locator(
      "#git-card"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#git-badge"
      )
    ).ToHaveTextAsync(
      "Conflicts"
    );
    await Expect(
      Page.Locator(
        "#git-overview"
      )
    ).ToContainTextAsync(
      "merge"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitBaselineDistinguishesPreExistingAndSessionChanges()
  {
    await RunGitAsync(
      "init"
    );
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
      "execute write file"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".change-review-context"
      ).First
    ).ToContainTextAsync(
      "Pre-existing changes: hello.txt"
    );
    await Expect(
      Page.Locator(
        ".preexisting-change"
      )
    ).ToContainTextAsync(
      "already had changes"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitDeliveryAskSeparatesSelectionAndRequiresStageAndUnstageApproval()
  {
    _ = await InitializeDeliveryRepositoryAsync();
    await File.AppendAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "preexisting.txt"
      ),
      "\nuser change"
    );
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await StartMessageAsync(
      "execute create file"
    );
    var createApproval = Page.Locator(".action-approval").Last;
    await Expect(createApproval).ToBeVisibleAsync();
    await createApproval.GetByRole(
      AriaRole.Button,
      new() { Name = "Approve", Exact = true }
    ).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    var panel = Page.Locator(
      ".git-delivery-panel"
    );
    await Expect(
      panel
    ).ToContainTextAsync(
      "main"
    );
    await Expect(
      panel.Locator(
        ".git-delivery-files"
      ).First
    ).ToContainTextAsync(
      "hello.txt"
    );
    await Expect(
      panel.Locator(
        ".git-delivery-files.preexisting"
      )
    ).ToContainTextAsync(
      "preexisting.txt"
    );
    await Expect(
      panel.Locator(
        ".delivery-file-selection[value=\"hello.txt\"]"
      )
    ).ToBeCheckedAsync();
    await Expect(
      panel.Locator(
        ".delivery-file-selection[value=\"preexisting.txt\"]"
      )
    ).Not.ToBeCheckedAsync();

    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Stage selected",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      panel.Locator(
        ".delivery-approval"
      )
    ).ToContainTextAsync(
      "Explicit approval required"
    );
    Assert.AreEqual(
      string.Empty,
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "diff",
        "--cached",
        "--name-only"
      )
    );
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Approve exact action",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      panel
    ).ToHaveAttributeAsync(
      "data-delivery-state",
      "validation-required"
    );
    Assert.AreEqual(
      "hello.txt",
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "diff",
        "--cached",
        "--name-only"
      )
    );

    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Unstage selected",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      panel.Locator(
        ".delivery-approval"
      )
    ).ToBeVisibleAsync();
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Approve exact action",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      panel
    ).ToHaveAttributeAsync(
      "data-delivery-state",
      "changes-selected"
    );
    Assert.AreEqual(
      string.Empty,
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "diff",
        "--cached",
        "--name-only"
      )
    );
    await panel.Locator(
      ".delivery-file-selection[value=\"preexisting.txt\"]"
    ).CheckAsync();
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Save selection",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "selection saved"
    );
    await Expect(
      panel.Locator(
        ".delivery-file-selection[value=\"preexisting.txt\"]"
      )
    ).ToBeCheckedAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitDeliveryAutoStagesAndUnstagesWithoutDuplicateApproval()
  {
    _ = await InitializeDeliveryRepositoryAsync();
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute create file");
    await Page.Locator(".review-changes").ClickAsync();
    var panel = Page.Locator(".git-delivery-panel");

    await panel.GetByRole(
      AriaRole.Button,
      new() { Name = "Stage selected", Exact = true }
    ).ClickAsync();
    await Expect(panel.Locator(".delivery-approval")).ToBeHiddenAsync();
    await Expect(panel).ToHaveAttributeAsync("data-delivery-state", "validation-required");
    Assert.AreEqual(
      "hello.txt",
      await RunGitTextAsync(_environment.WorkspaceDirectory, "diff", "--cached", "--name-only")
    );

    await panel.GetByRole(
      AriaRole.Button,
      new() { Name = "Unstage selected", Exact = true }
    ).ClickAsync();
    await Expect(panel.Locator(".delivery-approval")).ToBeHiddenAsync();
    await Expect(panel).ToHaveAttributeAsync("data-delivery-state", "changes-selected");
    Assert.AreEqual(
      string.Empty,
      await RunGitTextAsync(_environment.WorkspaceDirectory, "diff", "--cached", "--name-only")
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitDeliveryUnstagesExactFilesBeforeTheInitialCommit()
  {
    await RunGitAsync(
      "init",
      "-b",
      "main"
    );
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute create file");
    await Page.Locator(".review-changes").ClickAsync();
    var panel = Page.Locator(".git-delivery-panel");

    await panel.GetByRole(
      AriaRole.Button,
      new() { Name = "Stage selected", Exact = true }
    ).ClickAsync();
    await Expect(panel).ToHaveAttributeAsync("data-delivery-state", "validation-required");
    Assert.AreEqual(
      "hello.txt",
      await RunGitTextAsync(_environment.WorkspaceDirectory, "diff", "--cached", "--name-only")
    );

    await panel.GetByRole(
      AriaRole.Button,
      new() { Name = "Unstage selected", Exact = true }
    ).ClickAsync();
    await Expect(panel).ToHaveAttributeAsync("data-delivery-state", "changes-selected");
    Assert.AreEqual(
      "?? hello.txt",
      await RunGitTextAsync(_environment.WorkspaceDirectory, "status", "--short", "--", "hello.txt")
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitDeliveryCommitsTagsAndPushesExactFactsThroughDisposableRemote()
  {
    var remote = await InitializeDeliveryRepositoryAsync();
    using var save = await _environment.HttpClient.PutAsJsonAsync(
      "api/workspace/validation-profile",
      new
      {
        name = "Delivery validation",
        source = "user",
        steps = new[]
        {
          new
          {
            id = "version",
            label = "Check dotnet version",
            executable = "dotnet",
            arguments = new[]
            {
              "--version"
            },
            workingDirectory = ".",
            timeoutSeconds = 30,
            required = true
          }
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
    await SendMessageAsync(
      "execute create file validate"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    var panel = Page.Locator(
      ".git-delivery-panel"
    );
    await Expect(
      panel.Locator(
        ".delivery-validation"
      )
    ).ToContainTextAsync(
      "Validation bound"
    );
    await panel.Locator(
      ".delivery-commit-message"
    ).FillAsync(
      "feat: deliver hello"
    );
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Save selection",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "selection saved"
    );
    await StageDeliveryAsync(
      panel
    );
    await Expect(
      panel
    ).ToHaveAttributeAsync(
      "data-delivery-state",
      "ready-to-commit"
    );

    await ApproveDeliveryOperationAsync(
      panel,
      "Create commit"
    );
    await Expect(
      panel
    ).ToHaveAttributeAsync(
      "data-delivery-state",
      "committed"
    );
    await Expect(
      panel.Locator(
        ".delivery-facts"
      )
    ).ToContainTextAsync(
      "feat: deliver hello"
    );
    await Expect(
      Page.Locator(
        "#undo-execution"
      )
    ).ToBeDisabledAsync();
    await Expect(Page.Locator("#undo-execution")).ToBeHiddenAsync();
    await Expect(Page.Locator(".change-file-review"))
      .ToContainTextAsync("No pending Git change");
    var commit = await RunGitTextAsync(
      _environment.WorkspaceDirectory,
      "rev-parse",
      "HEAD"
    );
    Assert.AreEqual(
      "feat: deliver hello",
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "show",
        "-s",
        "--format=%s",
        "HEAD"
      )
    );

    await panel.Locator(
      ".delivery-tag-name"
    ).FillAsync(
      "v-test-0.9.0"
    );
    await panel.Locator(
      ".delivery-tag-annotation"
    ).FillAsync(
      "Disposable delivery tag"
    );
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Save selection",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "selection saved"
    );
    await ApproveDeliveryOperationAsync(
      panel,
      "Create annotated tag"
    );
    await Expect(
      panel
    ).ToHaveAttributeAsync(
      "data-delivery-state",
      "tagged"
    );
    Assert.AreEqual(
      "tag",
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "cat-file",
        "-t",
        "v-test-0.9.0"
      )
    );
    Assert.AreEqual(
      commit,
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "rev-list",
        "-n",
        "1",
        "v-test-0.9.0"
      )
    );

    await ApproveDeliveryOperationAsync(
      panel,
      "Push current branch"
    );
    await Expect(
      panel
    ).ToHaveAttributeAsync(
      "data-delivery-state",
      "partially-pushed"
    );
    await ApproveDeliveryOperationAsync(
      panel,
      "Push exact tag"
    );
    await Expect(
      panel
    ).ToHaveAttributeAsync(
      "data-delivery-state",
      "pushed"
    );
    Assert.AreEqual(
      commit,
      await RunGitTextAsync(
        remote,
        "rev-parse",
        "refs/heads/main"
      )
    );
    Assert.AreEqual(
      commit,
      await RunGitTextAsync(
        remote,
        "rev-list",
        "-n",
        "1",
        "refs/tags/v-test-0.9.0"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitDeliveryMarksValidationStaleAndBlocksCommit()
  {
    _ = await InitializeDeliveryRepositoryAsync();
    using var save = await _environment.HttpClient.PutAsJsonAsync(
      "api/workspace/validation-profile",
      new
      {
        name = "Delivery validation",
        source = "user",
        steps = new[]
        {
          new
          {
            id = "version",
            label = "Check dotnet version",
            executable = "dotnet",
            arguments = new[]
            {
              "--version"
            },
            workingDirectory = ".",
            timeoutSeconds = 30,
            required = true
          }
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
    await SendMessageAsync(
      "execute create file validate"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    var panel = Page.Locator(
      ".git-delivery-panel"
    );
    await panel.Locator(
      ".delivery-commit-message"
    ).FillAsync(
      "feat: stale delivery"
    );
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Save selection",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "selection saved"
    );
    await StageDeliveryAsync(
      panel
    );
    await File.AppendAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "hello.txt"
      ),
      "\nexternal edit"
    );
    await Page.Locator(
      "#close-change-review"
    ).ClickAsync();
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    panel = Page.Locator(
      ".git-delivery-panel"
    );
    await Expect(
      panel.Locator(
        ".delivery-validation"
      )
    ).ToContainTextAsync(
      "Validation stale"
    );
    await ApproveDeliveryOperationAsync(
      panel,
      "Create commit",
      false
    );
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "Validation is stale"
    );
    Assert.AreEqual(
      "1",
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "rev-list",
        "--count",
        "HEAD"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitDeliveryRejectsMissingApprovalStaleActionAndOutsidePath()
  {
    _ = await InitializeDeliveryRepositoryAsync();
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await StartMessageAsync(
      "execute create file"
    );
    var createApproval = Page.Locator(".action-approval").Last;
    await Expect(createApproval).ToBeVisibleAsync();
    await createApproval.GetByRole(
      AriaRole.Button,
      new() { Name = "Approve", Exact = true }
    ).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true");
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".git-delivery-panel"
      )
    ).ToBeVisibleAsync();
    var executionSessionId = await Page.EvaluateAsync<string>(
      "() => state.activeReview.summary.id"
    );
    var browserSessionId = await Page.EvaluateAsync<string>(
      "() => state.browserSessionId"
    );
    using var current = await _environment.HttpClient.GetAsync(
      $"api/execution-sessions/{executionSessionId}/delivery"
    );
    current.EnsureSuccessStatusCode();
    using var currentDocument = JsonDocument.Parse(
      await current.Content.ReadAsStringAsync()
    );
    var stageActionId = currentDocument.RootElement.GetProperty(
      "stageActionId"
    ).GetString()!;

    using var missingApproval = await _environment.HttpClient.PostAsJsonAsync(
      $"api/execution-sessions/{executionSessionId}/delivery/stage",
      new
      {
        browserSessionId,
        actionId = stageActionId,
        confirmed = false
      }
    );
    Assert.AreEqual(
      HttpStatusCode.Conflict,
      missingApproval.StatusCode
    );
    using var missingDocument = JsonDocument.Parse(
      await missingApproval.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "git-approval-required",
      missingDocument.RootElement.GetProperty(
        "code"
      ).GetString()
    );

    using var outside = await _environment.HttpClient.PostAsJsonAsync(
      $"api/execution-sessions/{executionSessionId}/delivery/diff",
      new
      {
        paths = new[]
        {
          "../outside.txt"
        },
        staged = false
      }
    );
    Assert.AreEqual(
      HttpStatusCode.Conflict,
      outside.StatusCode
    );
    using var outsideDocument = JsonDocument.Parse(
      await outside.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "git-selected-path-outside-repository",
      outsideDocument.RootElement.GetProperty(
        "code"
      ).GetString()
    );

    using var changed = await _environment.HttpClient.PostAsJsonAsync(
      $"api/execution-sessions/{executionSessionId}/delivery/selection",
      new
      {
        browserSessionId,
        selectedFiles = new[]
        {
          "hello.txt"
        },
        includePreExistingChanges = false,
        commitMessage = "changed after approval",
        tag = (string?)null,
        tagAnnotation = (string?)null,
        commitWithoutValidation = false
      }
    );
    changed.EnsureSuccessStatusCode();
    using var stale = await _environment.HttpClient.PostAsJsonAsync(
      $"api/execution-sessions/{executionSessionId}/delivery/stage",
      new
      {
        browserSessionId,
        actionId = stageActionId,
        confirmed = true
      }
    );
    Assert.AreEqual(
      HttpStatusCode.Conflict,
      stale.StatusCode
    );
    using var staleDocument = JsonDocument.Parse(
      await stale.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "git-approval-invalidated",
      staleDocument.RootElement.GetProperty(
        "code"
      ).GetString()
    );
    Assert.AreEqual(
      string.Empty,
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "diff",
        "--cached",
        "--name-only"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitPushPreflightBlocksDivergedDisposableRemoteWithoutRewriting()
  {
    var remote = await InitializeDeliveryRepositoryAsync();
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute create file"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    var panel = Page.Locator(
      ".git-delivery-panel"
    );
    await panel.Locator(
      ".delivery-commit-message"
    ).FillAsync(
      "feat: local delivery"
    );
    await panel.Locator(
      ".delivery-commit-override"
    ).CheckAsync();
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Save selection",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "selection saved"
    );
    await StageDeliveryAsync(
      panel
    );
    await ApproveDeliveryOperationAsync(
      panel,
      "Create commit"
    );
    var localCommit = await RunGitTextAsync(
      _environment.WorkspaceDirectory,
      "rev-parse",
      "HEAD"
    );

    var competingClone = _environment.CreateWorkspaceDirectory(
      $"delivery-clone-{Guid.NewGuid():N}"
    );
    _ = await RunGitTextAsync(
      competingClone,
      "clone",
      remote,
      "."
    );
    _ = await RunGitTextAsync(
      competingClone,
      "config",
      "user.name",
      "Competing E2E"
    );
    _ = await RunGitTextAsync(
      competingClone,
      "config",
      "user.email",
      "competing@example.invalid"
    );
    await File.AppendAllTextAsync(
      Path.Combine(
        competingClone,
        "baseline.txt"
      ),
      "\nremote change"
    );
    _ = await RunGitTextAsync(
      competingClone,
      "add",
      "--",
      "baseline.txt"
    );
    _ = await RunGitTextAsync(
      competingClone,
      "commit",
      "-m",
      "competing remote commit"
    );
    _ = await RunGitTextAsync(
      competingClone,
      "push",
      "origin",
      "main"
    );
    var remoteCommit = await RunGitTextAsync(
      remote,
      "rev-parse",
      "refs/heads/main"
    );

    await ApproveDeliveryOperationAsync(
      panel,
      "Push current branch",
      false
    );
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "diverged"
    );
    Assert.AreEqual(
      localCommit,
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "rev-parse",
        "HEAD"
      )
    );
    Assert.AreEqual(
      remoteCommit,
      await RunGitTextAsync(
        remote,
        "rev-parse",
        "refs/heads/main"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitDeliveryBoundsUntrackedDiffAndReportsTruncation()
  {
    using var settings = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        GitDelivery = new TestGitDeliverySettings
        {
          MaxDiffBytesPerFile = 4_096
        }
      }
    );
    settings.EnsureSuccessStatusCode();
    _ = await InitializeDeliveryRepositoryAsync();
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "large.txt"
      ),
      new string(
        'x',
        20_000
      )
    );
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute create file"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#change-review-body"
      )
    ).ToContainTextAsync(
      "large.txt"
    );
    var executionSessionId = await Page.EvaluateAsync<string>(
      "() => state.activeReview.summary.id"
    );
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      $"api/execution-sessions/{executionSessionId}/delivery/diff",
      new
      {
        paths = new[]
        {
          "large.txt"
        },
        staged = false
      }
    );
    response.EnsureSuccessStatusCode();
    using var document = JsonDocument.Parse(
      await response.Content.ReadAsStringAsync()
    );
    var file = document.RootElement.GetProperty(
      "files"
    )[0];
    Assert.IsTrue(
      file.GetProperty(
        "truncated"
      ).GetBoolean()
    );
    Assert.IsFalse(
      file.GetProperty(
        "binary"
      ).GetBoolean()
    );
    var content = file.GetProperty(
      "content"
    ).GetString()!;
    StringAssert.Contains(
      content,
      "[diff truncated]"
    );
    Assert.IsLessThan(
8_500,
      content.Length, $"Bounded diff was unexpectedly large: {content.Length}."
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GitCommitAndTagPreflightRejectsInvalidInputsAndDetachedHead()
  {
    _ = await InitializeDeliveryRepositoryAsync();
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute create file"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    var panel = Page.Locator(
      ".git-delivery-panel"
    );
    await panel.Locator(
      ".delivery-commit-message"
    ).FillAsync(
      string.Empty
    );
    await panel.Locator(
      ".delivery-commit-override"
    ).CheckAsync();
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Save selection",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "selection saved"
    );
    await StageDeliveryAsync(
      panel
    );
    await ApproveDeliveryOperationAsync(
      panel,
      "Create commit",
      false
    );
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "cannot be empty"
    );
    await panel.Locator(
      ".delivery-commit-message"
    ).FillAsync(
      "feat: guarded commit"
    );
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Save selection",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "selection saved"
    );
    await RunGitAsync(
      "checkout",
      "--detach"
    );
    await Page.Locator(
      "#close-change-review"
    ).ClickAsync();
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    panel = Page.Locator(
      ".git-delivery-panel"
    );
    await ApproveDeliveryOperationAsync(
      panel,
      "Create commit",
      false
    );
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "detached"
    );
    Assert.AreEqual(
      "1",
      await RunGitTextAsync(
        _environment.WorkspaceDirectory,
        "rev-list",
        "--count",
        "HEAD"
      )
    );
    await RunGitAsync(
      "checkout",
      "main"
    );
    await Page.Locator(
      "#close-change-review"
    ).ClickAsync();
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    panel = Page.Locator(
      ".git-delivery-panel"
    );
    await ApproveDeliveryOperationAsync(
      panel,
      "Create commit"
    );

    await panel.Locator(
      ".delivery-tag-name"
    ).FillAsync(
      "invalid tag"
    );
    await panel.Locator(
      ".delivery-tag-annotation"
    ).FillAsync(
      "Invalid tag test"
    );
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Save selection",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "selection saved"
    );
    await ApproveDeliveryOperationAsync(
      panel,
      "Create annotated tag",
      false
    );
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "tag name is invalid"
    );
    await RunGitAsync(
      "tag",
      "-a",
      "existing-tag",
      "-m",
      "External tag"
    );
    await panel.Locator(
      ".delivery-tag-name"
    ).FillAsync(
      "existing-tag"
    );
    await panel.Locator(
      ".delivery-tag-annotation"
    ).FillAsync(
      "Existing tag test"
    );
    await panel.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Save selection",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "selection saved"
    );
    await ApproveDeliveryOperationAsync(
      panel,
      "Create annotated tag",
      false
    );
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "already exists locally"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SpecialistInvestigatesEditsBuildsAndTestsInOneDirectLoop()
  {
    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "Sample.csproj"),
      "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"
    );
    await File.WriteAllTextAsync(
      Path.Combine(_environment.WorkspaceDirectory, "Program.cs"),
      "Console.WriteLine(\"broken\";\n"
    );
    using var save = await _environment.HttpClient.PutAsJsonAsync(
      "api/workspace/validation-profile",
      new
      {
        name = "Build and test",
        source = "user",
        steps = new[]
        {
          new
          {
            id = "build",
            label = "Build sample project",
            executable = "dotnet",
            arguments = new[]
            {
              "build",
              "Sample.csproj",
              "-c",
              "Release"
            },
            workingDirectory = ".",
            timeoutSeconds = 30,
            required = true
          },
          new
          {
            id = "test",
            label = "Test sample project",
            executable = "dotnet",
            arguments = new[]
            {
              "test",
              "Sample.csproj",
              "-c",
              "Release",
              "--no-build"
            },
            workingDirectory = ".",
            timeoutSeconds = 30,
            required = true
          }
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
    await SendMessageAsync(
      "execute write file coding task validate"
    );
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary']")).ToContainTextAsync("Modified: Program.cs");
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary']")).ToContainTextAsync("Validation: Build sample project · passed");
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary']")).ToContainTextAsync("Validation: Test sample project · passed");
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary'] li")).ToHaveCountAsync(3);
    await Expect(Page.Locator(".work-action-label", new() { HasText = "Write" })).ToHaveCountAsync(1);
    Assert.AreEqual(
      "Console.WriteLine(\"fixed\");\n",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "Program.cs")
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"validation-completed\"]"
      )
    ).ToContainTextAsync(
      "Validation passed"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".validation-results"
      )
    ).ToContainTextAsync(
      "Build sample project: passed"
    );
    await Expect(
      Page.Locator(
        ".validation-results"
      )
    ).ToContainTextAsync(
      "Test sample project: passed"
    );
    await Expect(
      Page.Locator(
        ".change-review-summary"
      )
    ).ToContainTextAsync(
      "implemented-and-validated"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RequiredValidationFailureBlocksSuccessfulCompletionClaim()
  {
    using var save = await _environment.HttpClient.PutAsJsonAsync(
      "api/workspace/validation-profile",
      new
      {
        name = "Required failure",
        source = "user",
        steps = new[]
        {
          new
          {
            id = "build",
            label = "Build missing project",
            executable = "dotnet",
            arguments = new[]
            {
              "build",
              "missing-project.csproj",
              "-c",
              "Release"
            },
            workingDirectory = ".",
            timeoutSeconds = 30,
            required = true
          }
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
    await SendMessageAsync(
      "execute create file validate"
    );
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary']")).ToContainTextAsync("Created: hello.txt");
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary']")).ToContainTextAsync("Validation: Build missing project · failed");
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary']")).Not.ToContainTextAsync("· passed");
    await Expect(
      Page.Locator(
        "[data-event-type=\"validation-completed\"]"
      )
    ).ToContainTextAsync(
      "Validation failed"
    );
    await Expect(
      Page.Locator(
        ".assistant-answer"
      ).Last
    ).ToContainTextAsync(
      "Implemented; validation failed."
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".change-review-summary"
      )
    ).ToContainTextAsync(
      "implemented-validation-failed"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExecutionSessionReviewsVerifiedChangeAndUndoesCreatedFile()
  {
    using var removed = await _environment.HttpClient.DeleteAsync("api/workspace/validation-profile");
    removed.EnsureSuccessStatusCode();
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute create file"
    );
    await Expect(Page.Locator(".message.assistant > .execution-session-header")).ToBeVisibleAsync();
    await Expect(Page.Locator(".activity .execution-session-header")).ToHaveCountAsync(0);
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary'] li")).ToHaveTextAsync(
      new[] { "Created: hello.txt" }
    );
    await Expect(Page.Locator(".assistant-running-indicator")).ToBeHiddenAsync();
    Assert.AreEqual("implemented", await Page.EvaluateAsync<string>("state.history.at(-1).timeline.findLast(e => e.executionSession).executionSession.completionStatus"));
    var file = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );
    Assert.IsTrue(
      File.Exists(
        file
      )
    );
    await Expect(
      Page.Locator(
        ".execution-session-header"
      )
    ).ToContainTextAsync(
      "1 files"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#change-review-dialog"
      )
    ).ToBeVisibleAsync();
    await Expect(
      Page.Locator(
        ".change-file-review"
      )
    ).ToContainTextAsync(
      "hello.txt"
    );
    await Expect(
      Page.Locator(
        ".change-file-review .verification-ok"
      ).First
    ).ToContainTextAsync(
      "Verified"
    );
    await Page.Locator(
      "#undo-execution"
    ).ClickAsync();
    await ConfirmAppModalAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "undone"
    );
    Assert.IsFalse(
      File.Exists(
        file
      )
    );
    await Expect(Page.Locator(".change-file-review"))
      .ToContainTextAsync("Changes rolled back");
    await Expect(Page.Locator("#undo-execution")).ToBeHiddenAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task UndoDetectsConflictBeforeChangingAnyFile()
  {
    await Page.GotoAsync(
      "/"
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
    await File.WriteAllTextAsync(
      file,
      "external change"
    );
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Expect(Page.Locator(".change-file-review"))
      .ToContainTextAsync("File changed again");
    await Expect(Page.Locator("#undo-execution")).ToBeHiddenAsync();
    Assert.AreEqual(
      "external change",
      await File.ReadAllTextAsync(
        file
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task UndoRestoresOriginalContentForModifiedFile()
  {
    var file = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );
    await File.WriteAllTextAsync(
      file,
      "original"
    );
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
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
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Page.Locator(
      "#undo-execution"
    ).ClickAsync();
    await ConfirmAppModalAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "undone"
    );
    Assert.AreEqual(
      "original",
      await File.ReadAllTextAsync(
        file
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ProcessJournalAppearsInChangeReview()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute run process"
    );
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary'] > details")).Not.ToHaveAttributeAsync(
      "open", string.Empty);
    await Page.Locator(".execution-completion-summary[aria-label='Host completion summary'] summary").ClickAsync();
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary']")).ToContainTextAsync("Processes: 1 run · 1 succeeded · 0 failed");
    var processAction = Page.Locator(".assistant-work .work-action", new() { HasText = "dotnet --version" });
    await processAction.Locator("summary").ClickAsync();
    await Expect(processAction.Locator(".work-action-preview")).ToContainTextAsync("dotnet --version");
    await Expect(processAction.Locator(".work-action-preview")).ToContainTextAsync("Exit code: 0");
    await Page.Locator(
      ".review-changes"
    ).ClickAsync();
    await Page.Locator(".process-review-entry summary").ClickAsync();
    await Page.Locator(".process-review-tabs button", new() { HasText = "Command" }).ClickAsync();
    await Expect(Page.Locator(".process-review-entry pre")).ToContainTextAsync("dotnet --version");
    await Page.Locator(".process-review-tabs button", new() { HasText = "Response" }).ClickAsync();
    await Expect(Page.Locator(".process-review-entry pre")).ToContainTextAsync("stdout:");
    await Expect(
      Page.Locator(
        "#undo-execution"
      )
    ).ToBeDisabledAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NodeProcessWarningPreservesUnicodeAndLiteralLogLines()
  {
    await File.WriteAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "unicode-process.js"), """
      console.log("sessão pronta");
      console.log("# ação concluída");
      console.error("validação falhou");
      console.error("- erro de execução");
      process.exitCode = 1;
      """);
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("Execute run_process for the unicode process output fixture.");

    var warning = Page.Locator(".assistant-response li", new() { HasText = "run_process failed: Exit code: 1" });
    var output = warning.Locator("pre code");
    await Expect(output).ToBeVisibleAsync();
    var text = await output.TextContentAsync();
    StringAssert.Contains(text, "stdout:\nsessão pronta\n# ação concluída");
    StringAssert.Contains(text, "stderr:\nvalidação falhou\n- erro de execução");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ApprovalFromWrongExecutionSessionIsRejected()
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
    var approval = Page.Locator(
      ".action-approval"
    );
    await Expect(
      approval
    ).ToBeVisibleAsync();
    var actionId = await approval.GetAttributeAsync(
      "data-action-id"
    );
    var status = await Page.EvaluateAsync<int>(
      """
      async actionId => {
        const response = await fetch(`/api/actions/${encodeURIComponent(actionId)}/decision`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            approved: true,
            browserSessionId: "wrong-browser",
            executionSessionId: "wrong-execution"
          })
        });
        return response.status;
      }
      """,
      actionId
    );
    Assert.AreEqual(
      404,
      status
    );
    var revisionStatus = await Page.EvaluateAsync<int>(
      """
      async actionId => {
        const response = await fetch(`/api/actions/${encodeURIComponent(actionId)}/revision`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            editedText: "dotnet --version",
            browserSessionId: "wrong-browser",
            executionSessionId: "wrong-execution"
          })
        });
        return response.status;
      }
      """,
      actionId
    );
    Assert.AreEqual(
      404,
      revisionStatus
    );
    Assert.IsFalse(
      File.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "hello.txt"
        )
      )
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
        "[data-event-type=\"action.edit-applied\"]"
      )
    ).ToBeAttachedAsync();
    await Expect(
      approval
    ).ToHaveAttributeAsync(
      "data-decision",
      "completed"
    );
    await Expect(
      approval
    ).ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Expect(
      approval.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Approve",
          Exact = true
        }
      )
    ).ToHaveCountAsync(
      0
    );
    var response = approval.Locator(
      ".action-response"
    );
    await Expect(
      response
    ).ToBeAttachedAsync();
    await Expect(
      response
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );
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
  public async Task ApprovalCardCollapsesAfterRejectionAndRemainsExpandable()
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
    var approval = Page.Locator(
      ".action-approval"
    );
    await Expect(
      approval
    ).ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    var approvalWidth = await approval.EvaluateAsync<double>(
      "element => element.getBoundingClientRect().width"
    );
    var approvalSummary = approval.Locator(
      ":scope > summary"
    );
    var summaryWidth = await approvalSummary.EvaluateAsync<double>(
      "element => element.getBoundingClientRect().width"
    );
    var summaryHeight = await approvalSummary.EvaluateAsync<double>(
      "element => element.getBoundingClientRect().height"
    );
    Assert.IsGreaterThanOrEqualTo(
      approvalWidth * 0.9,
      summaryWidth
    );
    Assert.IsLessThanOrEqualTo(
      80,
      summaryHeight
    );
    await approval.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Reject",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      approval
    ).ToHaveAttributeAsync(
      "data-decision",
      "rejected"
    );
    await Expect(
      approval
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    var activity = Page.Locator(
      ".message.assistant .activity"
    ).Last;
    await Expect(
      activity.Locator(":scope > summary")
    ).ToContainTextAsync("Blocked");
    var executionId = await Page.EvaluateAsync<string>("() => state.latestExecutionSessionId");
    var review = JsonNode.Parse(await _environment.HttpClient.GetStringAsync($"api/execution-sessions/{executionId}/review"))!;
    Assert.AreEqual("blocked", review["summary"]!["state"]!.GetValue<string>());
    if (await activity.GetAttributeAsync("open") is null)
    {
      await activity.Locator(":scope > summary").ClickAsync();
    }
    await approval.Locator(
      "summary"
    ).ClickAsync();
    await Expect(
      approval
    ).ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Expect(
      approval
    ).ToContainTextAsync(
      "Rejected"
    );
    await Expect(
      approval.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Reject",
          Exact = true
        }
      )
    ).ToHaveCountAsync(
      0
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
        "#send-button-label"
      )
    ).ToHaveTextAsync(
      "Send"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NewExecuteRequestCancelsOlderSessionBeforeItsApprovedActionRuns()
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
    await Expect(
      Page.Locator(
        ".action-approval"
      )
    ).ToBeVisibleAsync();
    var browserSessionId = await Page.EvaluateAsync<string>(
      "() => state.browserSessionId"
    );
    using (var invalid = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
    {
      workspaceId = await ActiveWorkspaceIdAsync(),
      message = "execute create file",
      model = "missing-replacement-model:latest",
      interactionMode = "execute",
      approvalPolicy = "auto",
      browserSessionId
    }))
    {
      invalid.EnsureSuccessStatusCode();
      Assert.HasCount(1, ParseSseEvents(await invalid.Content.ReadAsStringAsync())
        .Where(item => item["type"]!.GetValue<string>() == "error"));
      await Expect(Page.Locator(".action-approval")).ToBeVisibleAsync();
      await Expect(Page.Locator(".action-approval").GetByRole(AriaRole.Button,
        new() { Name = "Approve", Exact = true })).ToBeEnabledAsync();
      Assert.IsFalse(File.Exists(Path.Combine(_environment.WorkspaceDirectory, "hello.txt")));
    }
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "execute create file",
        model = "auto",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        approvalPolicy = "auto",
        browserSessionId
      }
    );
    response.EnsureSuccessStatusCode();
    await Expect(
      Page.Locator(
        ".assistant-answer.error"
      )
    ).ToContainTextAsync(
      "replaced by a newer request"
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
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CompletedWriteUsesHostTerminalResponseAndKeepsChangeReviewAvailable()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute create file cancel stream"
    );
    await Expect(
      Page.Locator(
        ".activity [data-event-type=\"action.edit-applied\"]"
      )
    ).ToBeAttachedAsync();
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Stream
          && request.Messages.Any(
            message => message.Content.Contains(
              "cancel stream",
              StringComparison.OrdinalIgnoreCase
            )
          )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"response.completed\"]"
      )
    ).ToHaveCountAsync(
      1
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
        ".change-file-review"
      )
    ).ToContainTextAsync(
      "hello.txt"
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
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task BoundedMetadataAndTextSearchUseInternalTools()
  {
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "hello.txt"
      ),
      "hello search"
    );
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute file info"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.output\"]"
      ).Last
    ).ToContainTextAsync(
      "Inspected: hello.txt."
    );
    await SendMessageAsync(
      "execute search text"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.output\"]"
      ).Last
    ).ToContainTextAsync(
      "Search completed in '.'"
    );
    var search = Page.Locator(".message.assistant").Last.Locator(".work-action", new() { HasText = "Search" });
    await search.Locator("summary").ClickAsync();
    await Expect(search.Locator(".work-action-preview")).ToContainTextAsync("Search for: hello");
    await Expect(search.Locator(".work-action-preview")).ToContainTextAsync("hello.txt:1: hello search");
    await File.WriteAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"), "different content");
    await SendMessageAsync("execute search text no matches");
    var emptySearch = Page.Locator(".message.assistant").Last.Locator(".work-action", new() { HasText = "Search" });
    await emptySearch.Locator("summary").ClickAsync();
    await Expect(emptySearch.Locator(".work-action-preview")).ToContainTextAsync("No matches found.");
    await Expect(emptySearch.Locator(".work-action-preview")).ToContainTextAsync("Search for: hello");
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Messages.Any(
          message => message.Content.Contains(
            "\"tool\":\"run_process\"",
            StringComparison.Ordinal
          )
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task FileMutationIsOneExpandableUserFacingAction()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await Page.EvaluateAsync(
      """
      () => {
        window.observedCurrentActivities = [];
        new MutationObserver(records => {
          for (const record of records) {
            if (record.target.matches?.('.assistant-current-activity')) {
              window.observedCurrentActivities.push(record.target.textContent);
              for (const node of record.removedNodes) {
                window.observedCurrentActivities.push(node.textContent);
              }
            }
          }
        }).observe(document.querySelector('#messages'), { childList: true, subtree: true });
      }
      """
    );
    await StartMessageAsync(
      "execute retry unknown tool create file"
    );

    var technicalDetails = Page.Locator(
      ".message.assistant .activity"
    );
    await Expect(
      technicalDetails
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    var action = Page.Locator(
      ".message.assistant .work-action:has(.work-action-file)"
    );
    await Expect(
      action
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      action
    ).ToHaveAttributeAsync(
      "data-state",
      "completed"
    );
    var observedActivities = await Page.EvaluateAsync<string[]>(
      "window.observedCurrentActivities"
    );
    Assert.IsTrue(
      observedActivities.Any(value =>
        value.StartsWith("Creating ", StringComparison.Ordinal)
        && value.Contains("hello.txt", StringComparison.Ordinal)
      ),
      $"Expected a creating-file activity with its Host-verified relative path. Observed: {string.Join(" | ", observedActivities)}"
    );
    Assert.IsTrue(
      observedActivities.Any(value =>
        value.StartsWith("Reviewing changes", StringComparison.Ordinal)
      ),
      $"Expected a post-action review activity. Observed: {string.Join(" | ", observedActivities)}"
    );
    await Expect(Page.Locator(".assistant-current-activity")).Not.ToContainTextAsync("Creating");
    await Expect(
      action.Locator(
        ":scope > summary"
      )
    ).ToContainTextAsync(
      "Create"
    );
    await Expect(
      action.Locator(
        ".work-action-file"
      )
    ).ToHaveTextAsync(
      "hello.txt"
    );
    await action.Locator(
      ".work-action-label"
    ).ClickAsync();
    await Expect(
      action.Locator(
        ".work-action-preview"
      )
    ).ToContainTextAsync(
      "hello from agent"
    );
    await Expect(
      action.Locator(
        ".work-action-path"
      )
    ).ToContainTextAsync(
      _environment.WorkspaceDirectory
    );
    await action.Locator(
      ".work-action-file"
    ).ClickAsync();
    var reviewedFile = Page.Locator(
      ".change-file-review[data-relative-path=\"hello.txt\"]"
    );
    await Expect(
      reviewedFile
    ).ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Page.Locator(
      "#close-change-review"
    ).ClickAsync();
    await Expect(technicalDetails).ToHaveAttributeAsync("data-terminal", "true");
    await Expect(Page.Locator("#cancel-request")).ToBeHiddenAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ToolActivityIsCollapsedAndLongDurationsRemainCompact()
  {
    await File.WriteAllTextAsync(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "hello.txt"
      ),
      "private file contents"
    );
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute read file"
    );

    var output = Page.Locator(
      "[data-event-type=\"action.output\"]"
    ).Last;
    var group = Page.Locator(
      ".activity-group"
    ).Filter(
      new()
      {
        Has = output
      }
    );
    await Expect(
      group
    ).Not.ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Expect(
      group.Locator(
        ":scope > summary"
      )
    ).ToContainTextAsync(
      "read_file: hello.txt"
    );
    Assert.AreEqual(
      "0px",
      await group.EvaluateAsync<string>(
        "element => getComputedStyle(element).borderTopWidth"
      )
    );
    await Expect(
      output
    ).Not.ToContainTextAsync(
      "private file contents"
    );
    Assert.AreEqual(
      "3 min 42 s",
      await Page.EvaluateAsync<string>(
        "() => formatElapsed(221793)"
      )
    );
    Assert.AreEqual(
      "nowrap",
      await Page.Locator(
        ".activity-time"
      ).First.EvaluateAsync<string>(
        "element => getComputedStyle(element).whiteSpace"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task PathValidationDenialIsReturnedForSafeReplanning()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute path traversal recover"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.security-denied\"]"
      )
    ).ToContainTextAsync(
      "was not permitted and was not executed"
    );
    await Expect(
      Page.Locator(
        ".activity [data-event-type=\"action.edit-applied\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    Assert.AreEqual(
      "recovered inside trusted workspace",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "safe.txt"
        )
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.recovery-limit\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RelativeTraversalCreationIsDeniedThenRecoveredInsideTrustedWorkspace()
  {
    var outsideCandidate = Path.GetFullPath(
      Path.Combine(
        _environment.WorkspaceDirectory,
        "..",
        "..",
        "rebased-create.txt"
      )
    );
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute path traversal create corrected"
    );

    Assert.AreEqual(
      "created inside the trusted workspace",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "rebased-create.txt"
        )
      )
    );
    Assert.IsFalse(
      File.Exists(
        outsideCandidate
      )
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.security-denied\"]"
      )
    ).ToContainTextAsync(
      "outside the trusted workspace"
    );

    var executionId = await Page.EvaluateAsync<string>(
      "() => state.latestExecutionSessionId"
    );
    using var review = await _environment.HttpClient.GetAsync(
      $"api/execution-sessions/{executionId}/review"
    );
    review.EnsureSuccessStatusCode();
    using var reviewDocument = JsonDocument.Parse(
      await review.Content.ReadAsStringAsync()
    );
    Assert.IsFalse(
      reviewDocument.RootElement.GetProperty("warnings")
        .EnumerateArray().Any(
          warning => warning.GetString()?.Contains(
            "rebased the creation inside its root",
            StringComparison.Ordinal
          ) == true
        )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task JsonEscapedControlCharacterInPathIsRejectedBeforeExecution()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute control character path recover"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.security-denied\"]"
      )
    ).ToContainTextAsync(
      "control character U+000C"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-error\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.AreEqual(
      "recovered after invalid control path",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "safe-control-path.txt"
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task JsonEscapedControlCharacterInProcessArgumentIsRejectedBeforeExecution()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await SendMessageAsync(
      "execute control character process recover"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.policy-denied\"]"
      ).Last
    ).ToContainTextAsync(
      "control character U+000C"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-error\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.AreEqual(
      "recovered after invalid process argument",
      await File.ReadAllTextAsync(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "safe-control-process.txt"
        )
      )
    );
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task VerifiedActionsContinuePastTheFormerTwentyActionLimit()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await StartMessageAsync("PROGRESSIVE_ACTION_BUDGET_V1 create 22 distinct files");

    await Expect(Page.Locator(".message.assistant .activity").Last)
      .ToHaveAttributeAsync("data-terminal", "true", new() { Timeout = 60_000 });
    var executionId = await Page.EvaluateAsync<string>("() => state.latestExecutionSessionId");
    var review = JsonNode.Parse(await _environment.HttpClient.GetStringAsync(
      $"api/execution-sessions/{executionId}/review"))!;
    Assert.AreEqual("completed", review["summary"]!["state"]!.GetValue<string>());
    Assert.AreEqual(22, review["files"]!.AsArray().Count);
    var actions = review["actions"]!.AsArray();
    Assert.AreEqual(22, actions.Count(action => action!["tool"]!.GetValue<string>() == "create_file"
      && action["state"]!.GetValue<string>() == "completed"));
    Assert.AreEqual(22, actions.Count(action => action!["tool"]!.GetValue<string>() == "read_file"
      && action["state"]!.GetValue<string>() == "completed"));
    for (var index = 1; index <= 22; index++)
      Assert.AreEqual($"verified={index:00}", await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, $"progress-{index:00}.txt")));
    await Expect(Page.Locator(
      "[data-event-type=\"action.recovery-decision-required\"]"
    )).ToHaveCountAsync(0);
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task RepeatedSuccessfulReadRequiresVisibleRecoveryDecision()
  {
    await File.WriteAllTextAsync(Path.Combine(
      _environment.WorkspaceDirectory, "loop.txt"), "unchanged");
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await StartMessageAsync("REPEATED_READ_NO_PROGRESS_V1 keep reading loop.txt");

    var decision = Page.Locator(
      "[data-event-type=\"action.recovery-decision-required\"]"
    );
    await Expect(decision).ToBeInViewportAsync(new() { Timeout = 60_000 });
    await Expect(Page.Locator(".assistant-current-activity"))
      .ToContainTextAsync("Awaiting your recovery decision");
    await Expect(decision).ToContainTextAsync(
      "consecutive attempts without a new verified effect or observation");
    await Page.ReloadAsync();
    await Expect(decision).ToBeInViewportAsync();
    await Expect(decision.Locator("[data-recovery-option=\"stop\"]"))
      .ToBeEnabledAsync();
    await decision.Locator("[data-recovery-option=\"stop\"]").ClickAsync();
    await Expect(Page.Locator(
      "[data-event-type=\"action.recovery-stopped\"]"
    )).ToBeAttachedAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task PathTraversalAndDestructiveCommandsAreBlocked()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await StartMessageAsync(
      "execute path traversal"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.security-denied\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.deterministic-repeat-suppressed\"]"
      ).Last
    ).ToContainTextAsync(
      "suppressed an unchanged repeat"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.security-denied\"]"
      ).First
    ).ToContainTextAsync(
      "outside the trusted workspace"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.recovery-decision-required\"]"
      )
    ).ToBeVisibleAsync();
    await Page.Locator(
      "[data-event-type=\"action.recovery-decision-required\"] "
        + "[data-recovery-option=\"stop\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.recovery-stopped\"]"
      )
    ).ToBeAttachedAsync();
    await Expect(
      Page.Locator(
        "[data-event-type=\"response.completed\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator("#send-button-label")
    ).ToHaveTextAsync("Send");
    await Page.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "New conversation",
        Exact = true
      }
    ).ClickAsync();
    var discard = Page.Locator(
      "#new-conversation-discard"
    );
    await Page.WaitForTimeoutAsync(100);
    if (await discard.IsVisibleAsync())
    {
      await discard.ClickAsync();
    }
    await Expect(
      Page.Locator("[data-mode=\"execute\"]")
    ).ToBeEnabledAsync();
    await SetExecuteModeAsync(
      "auto"
    );
    await StartMessageAsync(
      "execute destructive process"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.policy-denied\"]"
      ).Last
    ).ToContainTextAsync(
      "blocked"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-started\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task DirectGitMetadataMutationIsDeterministicallyBlocked()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await StartMessageAsync(
      "execute git metadata access"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.security-denied\"]"
      ).First
    ).ToContainTextAsync(
      "Direct filesystem access to .git metadata is not allowed"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-started\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.recovery-decision-required\"]"
      )
    ).ToBeVisibleAsync();
    await Page.Locator(
      "[data-event-type=\"action.recovery-decision-required\"] "
        + "[data-recovery-option=\"stop\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "[data-event-type=\"response.completed\"]"
      )
    ).ToHaveCountAsync(
      1
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RepeatedIdenticalPolicyDenialStopsWithoutPlanningFailure()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await StartMessageAsync(
      "execute repeat denied process"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.policy-denied\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.deterministic-repeat-suppressed\"]"
      ).Last
    ).ToContainTextAsync(
      "suppressed an unchanged repeat"
    );
    await Expect(
      Page.Locator(
        ".execution-session-header"
      )
    ).ToContainTextAsync(
      "planning 0"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-started\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Page.Locator(
      "[data-event-type=\"action.recovery-decision-required\"] "
        + "[data-recovery-option=\"stop\"]"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.recovery-stopped\"]"
      )
    ).ToBeAttachedAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ProviderPlanningFailureDoesNotIncrementOrTriggerHandoff()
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
    await StartMessageAsync(
      "execute planner provider failure"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.provider-error\"]"
      )
    ).ToBeAttachedAsync();
    await Expect(
      Page.Locator(
        ".execution-session-header"
      )
    ).ToContainTextAsync(
      "planning 0"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.tooling-fallback\"]"
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  [DataRow("Documente como testar o projeto.", "documentation")]
  [DataRow("Please document how to test the project.", "documentation")]
  [DataRow("Escreva um README sobre a arquitetura.", "documentation")]
  [DataRow("Write a guide to debugging the build.", "documentation")]
  [DataRow("Revise a documentação sobre os testes.", "review-and-testing")]
  [DataRow("Verify the README instructions.", "review-and-testing")]
  public async Task MixedChatRequestsRouteToTheRequestedDeliverable(string prompt, string expectedIntention)
  {
    await Page.GotoAsync("/");
    await SendMessageAsync(prompt);
    await Expect(Page.Locator("[data-event-type='router.classified']"))
      .ToContainTextAsync(expectedIntention);
    Assert.IsFalse(_environment.FakeOllama.Requests.Any(request =>
      request.Model is "router:latest" or "functiongemma:270m"));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  [DataRow("Revise isso e verifique os erros técnicos.", "review-and-testing")]
  [DataRow("Continue.", "documentation")]
  public async Task ChatFollowUpUsesCurrentDirectiveOrInheritsContext(string followUp, string expected)
  {
    await Page.GotoAsync("/");
    await SendMessageAsync("Documente como testar o projeto.");
    await SendMessageAsync(followUp);
    await Expect(Page.Locator("[data-event-type='router.classified']").Last)
      .ToContainTextAsync($"Intent: {expected}.");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task KeywordAutoRoutingSelectsConfiguredApplicationIntentionWithoutModelRouter()
  {
    _environment.FakeOllama.Reset();
    await Page.GotoAsync(
      "/"
    );
    await SendMessageAsync(
      "architect the service boundaries"
    );

    await Expect(
      Page.Locator(
        "[data-event-type=\"router.classified\"]"
      )
    ).ToContainTextAsync(
      "software-architecture"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"target.configuration\"]"
      )
    ).ToContainTextAsync(
      "software-architecture"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"target.model-resolved\"]"
      )
    ).ToContainTextAsync(
      "beta:code"
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(request =>
        request.Model is "router:latest" or "functiongemma:270m"
      )
    );
  }
  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExplicitExecuteModelIgnoresLegacyRouterSettingsAndNegotiatesMinimalToolSchemas()
  {
    using (
      var settings = await _environment.PutSettingsAsync(
        _environment.BaselineSettings with
        {
          RouterModel = "functiongemma:270m",
          ActionModel = "functiongemma:270m",
          CoordinatorModel = "router:latest"
        }
      )
    )
    {
      settings.EnsureSuccessStatusCode();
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
    await SendMessageAsync(
      "execute create file"
    );

    await Expect(
      Page.Locator(
        ".model-selection-note"
      )
    ).ToHaveTextAsync(
      "Model qwen3-coder:30b selected by the user."
    );
    await Expect(
      Page.Locator(
        "[data-event-type^=\"agent.functiongemma-routing\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.IsFalse(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "functiongemma:270m"
          && request.AvailableTools.Contains(
            "route_to_teacher",
            StringComparer.Ordinal
          )
      )
    );

    var plannerRequests = _environment.FakeOllama.Requests.Where(
      request => request.Model == "qwen3-coder:30b"
        && request.Messages.Any(
          message => message.Content.Contains(
            LocalActionPlanner.PlannerMarker,
            StringComparison.Ordinal
          )
        )
    ).ToArray();
    Assert.IsGreaterThanOrEqualTo(
      5,
      plannerRequests.Length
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
        "browser_action"
      },
      plannerRequests[0].AvailableTools.ToArray()
    );
    StringAssert.Contains(
      plannerRequests[0].Messages[0].Content,
      LocalActionPlanner.ToolCatalogMarker
    );
    StringAssert.Contains(
      plannerRequests[0].Messages[0].Content,
      "create_file(path, content)"
    );
    StringAssert.Contains(
      plannerRequests[0].Messages[0].Content,
      "unique insertion marker"
    );
    Assert.IsTrue(
      plannerRequests.Any(
        request => request.AvailableTools.SequenceEqual(
          [
            LocalActionPlanner.RequestToolsetTool,
            "list_files",
            "read_file",
            "read_files",
            "get_file_info",
            "search_text",
            "browser_action",
            "create_file"
          ]
        )
      )
    );
    Assert.IsTrue(
      plannerRequests.Any(
        request => request.AvailableTools.SequenceEqual(
          [
            LocalActionPlanner.RequestToolsetTool,
            "list_files",
            "read_file",
            "read_files",
            "get_file_info",
            "search_text",
            "browser_action",
            "create_file"
          ]
        )
      )
    );
    Assert.IsTrue(
      plannerRequests.All(
        request => request.AvailableTools.All(
          tool => tool is LocalActionPlanner.RequestToolsetTool
            or "list_files"
            or "get_file_info"
            or "search_text"
            or "browser_action"
            or "create_file"
            or "read_file"
            or "read_files"
        )
      )
    );
    await Expect(
      Page.Locator(
        ".assistant-toolset-request"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        ".assistant-toolset-request"
      ).Nth(0)
    ).ToContainTextAsync(
      "create_file"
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

    var usageDirectory = Path.Combine(
      _environment.DataDirectory,
      "usage"
    );
    var usageEvents = Directory.Exists(
      usageDirectory
    )
      ? Directory.GetFiles(
        usageDirectory,
        "*.jsonl"
      ).SelectMany(
        File.ReadAllLines
      ).Where(
        line => !string.IsNullOrWhiteSpace(
          line
        )
      ).Select(
        line => JsonNode.Parse(
          line
        )
      ).OfType<JsonObject>().ToArray()
      : [];
    Assert.IsFalse(
      usageEvents.Any(
        usage => usage["requestPurpose"]?.GetValue<string>() is
          "functiongemma-routing" or "functiongemma-routing-repair"
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NativeOutputLimitUsesOneIncrementalWriteCorrection()
  {
    // Leave room for the corrective tool result and the Host's follow-up read
    // while the provider fixture deliberately exhausts its generation budget.
    var specialist = new TestOllamaRoleRuntimeSettings(
      13_312,
      300,
      2_048
    );
    using (var saved = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        OllamaRuntime = _environment.BaselineSettings.OllamaRuntime with
        {
          ModelOverrides =
          [
            new TestOllamaModelRuntimeOverride(
              "ollama-local",
              "qwen3-coder:30b",
              "digest-qwen3-coder:30b",
              new Dictionary<string, TestOllamaRoleRuntimeSettings>(StringComparer.Ordinal)
              {
                ["specialist"] = specialist
              }
            )
          ]
        }
      }
    ))
    {
      saved.EnsureSuccessStatusCode();
    }

    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute output limit incremental recovery");

    var recoveredPath = Path.Combine(_environment.WorkspaceDirectory, "output-limit-recovered.txt");
    if (!File.Exists(recoveredPath))
    {
      TestContext.WriteLine(await Page.EvaluateAsync<string>("""
        () => JSON.stringify(state.history.at(-1).timeline
          .filter(event => event.type === "context.usage" || event.type.startsWith("request-context")
            || event.type === "action.planning-retry" || event.type === "error")
          .map(({type, message, contextUsage, incidentContextFit}) => ({type, message, contextUsage, incidentContextFit})))
        """));
    }
    Assert.AreEqual(
      "recovered incrementally",
      await File.ReadAllTextAsync(recoveredPath)
    );
    await Expect(Page.Locator(
      "[data-event-type=\"action.planning-retry\"]"
    ).Filter(new() { HasTextString = "output limit" })).ToHaveCountAsync(1);
    await Expect(Page.Locator(
      "[data-event-type=\"action.output-limit-exhausted\"]"
    )).ToHaveCountAsync(0);
    Assert.IsTrue(_environment.FakeOllama.Requests.Any(request =>
      request.Messages.Any(message => message.Content.Contains(
        "Do not call create_files for this recovery",
        StringComparison.Ordinal
      ))
    ));
    var planningRequests = _environment.FakeOllama.Requests.Where(request =>
      request.Messages.Any(message => message.Content.Contains(
        LocalActionPlanner.PlannerMarker,
        StringComparison.Ordinal
      ))).ToArray();
    Assert.IsTrue(planningRequests.Any(request =>
      request.AvailableTools.Contains("create_file", StringComparer.Ordinal)));
    Assert.IsTrue(planningRequests.Any(request =>
      !request.AvailableTools.Contains("create_file", StringComparer.Ordinal)));
    Assert.IsTrue(planningRequests.All(request =>
      request.ContextTokens == specialist.ContextTokens
      && request.PredictTokens is > 0
      && request.PredictTokens <= specialist.ContextTokens / 2));
    Assert.IsLessThan(planningRequests[0].PredictTokens!.Value,
      planningRequests[^1].PredictTokens!.Value,
      "Accumulated evidence must reduce the remaining output headroom.");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task UnknownToolsetNameIsRejectedExactlyWithoutWorkspaceAction()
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
      "execute unknown tool alias"
    );

    var rejection = Page.Locator(
      "[data-event-type=\"agent.toolset-request-rejected\"]"
    ).First;
    await Expect(
      rejection
    ).ToContainTextAsync(
      "open_file"
    );
    await Expect(
      rejection
    ).ToContainTextAsync(
      "no exact canonical name or registered alias matches"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-started\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.IsFalse(
      File.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
          "hello.txt"
        )
      )
    );
    var firstPlannerRequest = _environment.FakeOllama.Requests.First(
      request => request.Model == "qwen3-coder:30b"
        && request.Messages.Any(
          message => message.Content.Contains(
            LocalActionPlanner.PlannerMarker,
            StringComparison.Ordinal
          )
        )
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
        "browser_action"
      },
      firstPlannerRequest.AvailableTools.ToArray()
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
  public async Task ExecuteSpecialistCanCompleteWithoutRequestingAnyToolset()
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
    await SendMessageAsync(
      "explain why no local action is required"
    );

    var plannerRequests = _environment.FakeOllama.Requests.Where(
      request => request.Model == "qwen3-coder:30b"
        && request.Messages.Any(
          message => message.Content.Contains(
            LocalActionPlanner.PlannerMarker,
            StringComparison.Ordinal
          )
        )
    ).ToArray();
    Assert.HasCount(
      1,
      plannerRequests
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
        "browser_action"
      },
      plannerRequests[0].AvailableTools.ToArray()
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.toolset-requested\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-started\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Expect(
      Page.Locator(
        ".message.assistant > .execution-plan"
      )
    ).ToBeHiddenAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SpecialistProposedPlanRendersAuthoritativeProgressOutsideTechnicalDetails()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute specialist tracked plan create file");

    var plan = Page.Locator(".message.assistant > .execution-plan");
    await Expect(plan).ToHaveCountAsync(1);
    await Expect(plan).ToHaveClassAsync(
      new System.Text.RegularExpressions.Regex("docked")
    );
    await Expect(plan.Locator("summary")).ToContainTextAsync("Plan");
    await Expect(plan.Locator(".execution-plan-step-count"))
      .ToHaveTextAsync("2/2 steps");
    await Expect(plan.Locator(".execution-plan-progress-track"))
      .ToHaveAttributeAsync("aria-valuenow", "2");
    await Expect(plan.Locator(".plan-step")).ToHaveCountAsync(2);
    await Expect(plan.Locator(".execution-plan-body")).ToBeHiddenAsync();
    await plan.Locator(":scope > summary").ClickAsync();
    await Expect(plan.Locator(".execution-plan-body")).ToBeVisibleAsync();
    await Expect(plan.Locator(".plan-step").Nth(0)).ToContainTextAsync(
      "Create tracked fixture"
    );
    await Expect(plan.Locator(".plan-step").Nth(0)).ToHaveClassAsync(
      new System.Text.RegularExpressions.Regex("completed")
    );
    await Expect(plan.Locator(".plan-step").Nth(1)).ToHaveClassAsync(
      new System.Text.RegularExpressions.Regex("completed")
    );
    await Expect(plan.Locator(".execution-plan-progress"))
      .ToContainTextAsync("changed files");
    var placement = await plan.EvaluateAsync<bool>(
      """
      element => {
        const planRect = element.getBoundingClientRect();
        const composerRect = document.querySelector("#composer")
          .getBoundingClientRect();
        const workspaceRect = document.querySelector("#conversation-view")
          .getBoundingClientRect();
        const planCenter = planRect.left + planRect.width / 2;
        const workspaceCenter = workspaceRect.left + workspaceRect.width / 2;
        return planRect.bottom <= composerRect.top
          && Math.abs(planCenter - workspaceCenter) <= 1;
      }
      """
    );
    Assert.IsTrue(
      placement,
      "The latest plan must be centered immediately above the composer."
    );
    await Page.SetViewportSizeAsync(420, 720);
    await Page.WaitForFunctionAsync(
      """
      () => {
        const element = document.querySelector(".execution-plan.docked");
        const rect = element.getBoundingClientRect();
        return rect.left >= 0 && rect.right <= window.innerWidth;
      }
      """
    );
    await Expect(
      Page.Locator(".activity .execution-plan")
    ).ToHaveCountAsync(0);
    Assert.AreEqual(
      "created through a specialist-proposed plan",
      await File.ReadAllTextAsync(
        Path.Combine(_environment.WorkspaceDirectory, "tracked-plan.txt")
      )
    );

    await Page.EvaluateAsync(
      """
      async () => {
        const timeline = [...state.history].reverse().find(
          item => item.role === "assistant" && item.timeline?.length
        )?.timeline;
        if (!timeline) {
          throw new Error("Expected the completed turn timeline.");
        }
        const replayedAssistant = appendAssistantMessage({
          modelSelectionOrigin: "agent"
        });
        await replayConversationTimeline(timeline, replayedAssistant);
      }
      """
    );
    var replayedPlan = Page.Locator(
      ".message.assistant > .execution-plan.docked"
    );
    await Expect(replayedPlan).ToHaveCountAsync(1);
    await Expect(replayedPlan.Locator(".execution-plan-step-count"))
      .ToHaveTextAsync("2/2 steps");
    await Expect(replayedPlan.Locator(".execution-plan-body"))
      .ToBeHiddenAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExecuteContextUsesFinalSpecialistPayloadAndPublishesOrderedSnapshots()
  {
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    var response = await Page.RunAndWaitForResponseAsync(
      () => SendMessageAsync("execute create file"),
      response => response.Url.Contains("/api/chat/stream", StringComparison.Ordinal));

    await Expect(Page.Locator("#context-usage-summary")).ToContainTextAsync("exact");
    await Page.Locator("#context-usage > summary").ClickAsync();
    var details = Page.GetByRole(AriaRole.Region, new() { Name = "Context usage details", Exact = true });
    foreach (var category in new[]
    {
      "Current conversation",
      "System & instructions",
      "Project context",
      "Toolset discovery",
      "Granted schemas",
      "Host state/results",
      "Structural overhead",
      "Total input",
      "Output reserve",
      "Required context",
      "Effective limit",
      "Count source"
    })
    {
      await Expect(details).ToContainTextAsync(category);
    }
    await Page.Locator("#context-usage-advanced > summary").ClickAsync();
    await Expect(Page.Locator("[data-event-type=\"context.usage\"]")).ToHaveCountAsync(0);
    var contextEvents = ParseSseEvents(await response.TextAsync()).Where(item =>
      item["type"]!.GetValue<string>() == "context.usage" && item["message"] is not null).ToArray();
    Assert.IsGreaterThanOrEqualTo(4, contextEvents.Length);
    StringAssert.Contains(contextEvents.First()["message"]!.GetValue<string>(), "Specialist inference 1");
    StringAssert.Contains(contextEvents.Last()["message"]!.GetValue<string>(), "provider-reported input");
    Assert.IsGreaterThanOrEqualTo(
      2,
      _environment.FakeOllama.Requests.Where(
        request => request.Model == "qwen3-coder:30b"
          && request.Messages.Any(
            message => message.Content.Contains(
              LocalActionPlanner.PlannerMarker,
              StringComparison.Ordinal
            )
          )
      ).Select(
        request => string.Join(",", request.AvailableTools)
      ).Distinct(StringComparer.Ordinal).Count()
    );
    var visibleMessageCount = await Page.Locator(".message").CountAsync();
    await Expect(Page.Locator("#compact-context")).ToBeVisibleAsync();
    await Page.Locator("#compact-context").ClickAsync();
    await Expect(Page.Locator("#app-modal")).ToBeVisibleAsync();
    await Expect(Page.Locator("#app-modal-title")).ToHaveTextAsync(
      "Compact submitted context?"
    );
    await Expect(Page.Locator("#app-modal-message")).ToContainTextAsync(
      "will not delete saved messages"
    );
    await Page.Locator("#app-modal-confirm").ClickAsync();
    await Expect(Page.Locator("#app-modal")).ToBeHiddenAsync();
    await Expect(Page.Locator("#compact-context")).ToHaveTextAsync(
      "Compaction prepared"
    );
    Assert.AreEqual(
      visibleMessageCount,
      await Page.Locator(".message").CountAsync()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GrantedDeleteSchemaStillRequiresApprovalBeforeAnyEffect()
  {
    var file = Path.Combine(
      _environment.WorkspaceDirectory,
      "obsolete-a.txt"
    );
    await File.WriteAllTextAsync(
      file,
      "keep until approved"
    );
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "qwen3-coder:30b"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await StartMessageAsync(
      "execute delete files direct obsolete-a.txt"
    );

    var approval = Page.Locator(
      ".action-approval"
    );
    await Expect(
      approval
    ).ToBeVisibleAsync();
    await Expect(Page.Locator(".message.assistant > .execution-session-header")).ToBeVisibleAsync();
    await Expect(Page.Locator(".assistant-current-activity")).ToHaveTextAsync("Awaiting approval…");
    await Expect(Page.Locator(".execution-completion-summary[aria-label='Host completion summary']")).ToBeHiddenAsync();
    Assert.IsTrue(
      File.Exists(
        file
      )
    );
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
        request => request.AvailableTools.Contains(
          "delete_paths",
          StringComparer.Ordinal
        )
      )
    );
    await Expect(
      Page.Locator(
        ".assistant-toolset-request"
      ).Last
    ).ToContainTextAsync(
      "delete_paths"
    );
    await Page.Locator(
      "#send-button"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#send-button-label"
      )
    ).ToHaveTextAsync(
      "Send"
    );
    Assert.IsTrue(
      File.Exists(
        file
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AskPolicyPendingCommandCanBeEditedBeforeExecution()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await StartMessageAsync(
      "execute unknown process"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      )
    ).ToBeVisibleAsync();
    var approval = Page.Locator(
      ".action-approval"
    ).Last;
    await Expect(approval).ToHaveClassAsync(
      new System.Text.RegularExpressions.Regex("terminal-execution-approval")
    );
    await Expect(approval.Locator(":scope > summary"))
      .ToContainTextAsync("Action required: allow .NET execution");
    await Expect(approval.Locator(".terminal-command")).ToBeVisibleAsync();
    await Expect(approval.Locator(".approval-boundary-warning"))
      .ToContainTextAsync("Host user's authority");
    await Page.SetViewportSizeAsync(420, 720);
    var contained = await approval.EvaluateAsync<bool>(
      """
      element => {
        const rect = element.getBoundingClientRect();
        const command = element.querySelector(".terminal-command");
        return rect.left >= 0
          && rect.right <= window.innerWidth
          && command.scrollWidth <= command.clientWidth + 1;
      }
      """
    );
    Assert.IsTrue(
      contained,
      "The terminal permission panel must remain inside a compact viewport."
    );
    var editor = approval.GetByRole(
      AriaRole.Textbox,
      new()
      {
        Name = "Edit run_process command",
        Exact = true
      }
    );
    await Expect(
      editor
    ).ToHaveValueAsync(
      "dotnet --list-sdks"
    );
    await editor.FillAsync(
      "dotnet --version"
    );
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
    var response = approval.Locator(
      ".action-response"
    );
    await Expect(
      response
    ).ToBeAttachedAsync();
    await Expect(
      response
    ).ToHaveAttributeAsync(
      "open",
      string.Empty
    );
    await Expect(approval).ToHaveClassAsync(
      new System.Text.RegularExpressions.Regex("terminal-execution-completed")
    );
    await Expect(approval).Not.ToHaveAttributeAsync("open", string.Empty);
    await Expect(approval.Locator(":scope > summary"))
      .ToContainTextAsync("Executed command:");
    await Expect(approval.Locator(":scope > summary"))
      .ToContainTextAsync("dotnet --version");
    await Expect(approval.Locator(":scope > summary"))
      .ToContainTextAsync("View output");
    var completedActivity = Page.Locator(
      ".message.assistant .activity"
    ).Last;
    await Expect(
      completedActivity.Locator(":scope > summary")
    ).ToContainTextAsync("Completed");
    if (await completedActivity.GetAttributeAsync("open") is null)
    {
      await completedActivity.Locator(":scope > summary").ClickAsync();
    }
    await approval.Locator(":scope > summary").ClickAsync();
    await Expect(
      response.Locator(
        ".action-response-output"
      )
    ).ToContainTextAsync(
      "Exit code: 0"
    );
    await Expect(
      approval.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Approve",
          Exact = true
        }
      )
    ).ToHaveCountAsync(
      0
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RestoredPendingCommandApprovalIsVisibleButExpired()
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
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("ask");
    await StartMessageAsync("execute unknown process");
    await Expect(
      Page.Locator("[data-event-type=\"action.awaiting-approval\"]")
    ).ToBeVisibleAsync();
    await Page.Locator("#cancel-request").ClickAsync();
    await Expect(Page.Locator("#cancel-request")).ToBeHiddenAsync();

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
    var timelinePersisted = false;
    var persistenceDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
    while (!timelinePersisted && DateTimeOffset.UtcNow < persistenceDeadline)
    {
      using var sessionResponse = await _environment.HttpClient.GetAsync(
        $"api/sessions/{sessionId}?workspaceId={workspaceId}"
      );
      sessionResponse.EnsureSuccessStatusCode();
      using var sessionDocument = JsonDocument.Parse(
        await sessionResponse.Content.ReadAsStringAsync()
      );
      var messages = sessionDocument.RootElement.GetProperty("messages");
      timelinePersisted = messages.GetArrayLength() > 0
        && messages[0].TryGetProperty("timeline", out var timeline)
        && timeline.GetArrayLength() > 0;
      if (!timelinePersisted)
      {
        await Task.Delay(50);
      }
    }
    Assert.IsTrue(
      timelinePersisted,
      "The cancelled turn's visible approval timeline must be persisted before restore."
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

    var historicalApproval = Page.Locator(
      ".action-approval[data-event-type=\"action.awaiting-approval\"]"
    );
    await Expect(historicalApproval).ToBeVisibleAsync();
    await Expect(historicalApproval).ToHaveClassAsync(
      new System.Text.RegularExpressions.Regex("historical-approval")
    );
    await Expect(historicalApproval.Locator(".approval-status"))
      .ToContainTextAsync("Expired");
    await Expect(historicalApproval.Locator(".historical-approval-notice"))
      .ToContainTextAsync("cannot be executed now");
    await Expect(
      historicalApproval.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Approve",
          Exact = true
        }
      )
    ).ToBeDisabledAsync();
    await Expect(
      historicalApproval.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Reject",
          Exact = true
        }
      )
    ).ToBeDisabledAsync();
    await Expect(
      historicalApproval.GetByRole(
        AriaRole.Textbox,
        new()
        {
          Name = "Edit run_process command",
          Exact = true
        }
      )
    ).ToBeDisabledAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task AutoPolicyExecutesValidatedUntrustedCommandWithoutApproval()
  {
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await StartMessageAsync("execute unknown process");

    await Expect(
      Page.Locator("[data-event-type=\"action.process-output\"]")
    ).ToContainTextAsync("Exit code: 0");
    await Expect(
      Page.Locator("[data-event-type=\"action.awaiting-approval\"]")
    ).ToHaveCountAsync(0);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task PowerShellExactPermissionCanBeRememberedAndRevokedPerWorkspace()
  {
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("ask");
    await StartMessageAsync("execute powershell process");

    var approval = Page.Locator(".action-approval").Last;
    await Expect(approval).ToContainTextAsync(
      "may access files, processes, the registry, or the network outside the trusted workspace"
    );
    await approval.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Always allow exact command",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator("[data-event-type=\"action.process-output\"]").Last
    ).ToContainTextAsync("AR-POWERSHELL-OK");
    var approvalCount = await Page.Locator(
      "[data-event-type=\"action.awaiting-approval\"]"
    ).CountAsync();

    await SendMessageAsync("execute powershell process");
    Assert.AreEqual(
      approvalCount,
      await Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      ).CountAsync()
    );
    await Expect(
      Page.Locator("[data-event-type=\"action.process-output\"]").Last
    ).ToContainTextAsync("AR-POWERSHELL-OK");

    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator(
      "#settings-navigation [data-settings-target=\"execution\"]"
    ).ClickAsync();
    var permission = Page.Locator("#settings-process-permissions .settings-permission-row");
    await Expect(permission).ToHaveCountAsync(1);
    await Expect(permission).ToContainTextAsync("powershell");
    await Expect(permission).ToContainTextAsync("4 exact argument(s)");
    await Expect(permission).ToContainTextAsync("SHA-256");
    await permission.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Revoke",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator("#settings-process-permissions")
    ).ToContainTextAsync("No persistent process permissions");
    await Page.Locator("#close-settings").ClickAsync();

    await StartMessageAsync("execute powershell process");
    await Expect(
      Page.Locator("[data-event-type=\"action.awaiting-approval\"]")
    ).ToHaveCountAsync(approvalCount + 1);
    await Page.Locator(".action-approval").Last.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Reject",
        Exact = true
      }
    ).ClickAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExplicitWorkspaceApprovalPersistsOnlyInB()
  {
    var projectA = await ActiveWorkspaceIdAsync();
    var directory = _environment.CreateWorkspaceDirectory("permission-b");
    using var created = await _environment.HttpClient.PostAsJsonAsync("api/workspaces", new { name = "Permission B", path = directory });
    created.EnsureSuccessStatusCode();
    var projectB = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    await Page.GotoAsync("/");
    var approved = await Page.EvaluateAsync<bool>("""
      async workspaceId => {
        const browserSessionId = "explicit-approval";
        const response = await fetch("/api/chat/stream", {
          method: "POST", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ workspaceId, browserSessionId, message: "execute powershell process",
            model: "auto", interactionMode: "execute", approvalPolicy: "ask", executionStrategy: "direct" })
        });
        let remembered = false;
        for await (const event of readStreamEvents(response.body)) {
          if (event.type === "action.awaiting-approval") {
            const action = event.localAction;
            const decision = await fetch(`/api/actions/${action.actionId}/decision`, {
              method: "POST", headers: { "Content-Type": "application/json" },
              body: JSON.stringify({ browserSessionId, executionSessionId: action.executionSessionId,
                approved: true, rememberForWorkspace: true })
            });
            if (!decision.ok) throw new Error(await decision.text());
            remembered = (await decision.json()).rememberedForWorkspace;
          }
          if (event.type === "error") throw new Error(event.error.message);
        }
        return remembered;
      }
      """, projectB);
    Assert.IsTrue(approved);
    var projects = await _environment.HttpClient.GetFromJsonAsync<JsonObject>("api/workspaces");
    Assert.AreEqual(projectA, projects!["activeWorkspaceId"]?.ToString());
    var profiles = projects["profiles"]!.AsArray();
    Assert.IsEmpty(profiles.Single(profile => profile!["id"]?.ToString() == projectA)!["processPermissions"]!.AsArray());
    Assert.HasCount(1, profiles.Single(profile => profile!["id"]?.ToString() == projectB)!["processPermissions"]!.AsArray());
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task BareExecutableExactPermissionCanBeRemembered()
  {
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("ask");
    await StartMessageAsync("execute unknown process");

    var approval = Page.Locator(".action-approval").Last;
    await approval.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Always allow exact command",
        Exact = true
      }
    ).ClickAsync();
    await Expect(
      Page.Locator("[data-event-type=\"action.process-output\"]").Last
    ).ToContainTextAsync("Exit code: 0");
    var approvalCount = await Page.Locator(
      "[data-event-type=\"action.awaiting-approval\"]"
    ).CountAsync();

    await SendMessageAsync("execute unknown process");

    Assert.AreEqual(
      approvalCount,
      await Page.Locator(
        "[data-event-type=\"action.awaiting-approval\"]"
      ).CountAsync()
    );
    await Expect(
      Page.Locator("[data-event-type=\"action.process-output\"]").Last
    ).ToContainTextAsync("Exit code: 0");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task PendingStructuredFileActionRunsInlineEditedArgumentsOnApproval()
  {
    var originalPath = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );
    var correctedPath = Path.Combine(
      _environment.WorkspaceDirectory,
      "corrected.txt"
    );
    File.Delete(originalPath);
    File.Delete(correctedPath);
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await StartMessageAsync(
      "execute create file"
    );
    var approval = Page.Locator(
      ".action-approval"
    ).Last;
    var editor = approval.GetByRole(
      AriaRole.Textbox,
      new()
      {
        Name = "Edit create_file command",
        Exact = true
      }
    );
    await Expect(approval).ToContainTextAsync("create_file");
    await editor.FillAsync(
      """
      {
        "path": "corrected.txt",
        "content": "approved inline edit"
      }
      """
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
      Page.Locator("[data-event-type=\"action.edit-applied\"]")
    ).ToBeAttachedAsync();

    Assert.AreEqual(
      "approved inline edit",
      await File.ReadAllTextAsync(
        correctedPath
      )
    );
    Assert.IsFalse(
      File.Exists(
        originalPath
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ApprovalWaitUsesSeparateClockAndPersistsOriginalPendingAction()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using (var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history",
      new { enabled = true }
    ))
    {
      history.EnsureSuccessStatusCode();
    }
    var target = Path.Combine(_environment.WorkspaceDirectory, "hello.txt");
    File.Delete(target);
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("ask");
    await StartMessageAsync("execute create file");
    var approval = Page.Locator(".action-approval").Last;
    await Expect(approval).ToContainTextAsync("create_file");
    await Task.Delay(1_200);

    using var sessions = await _environment.HttpClient.GetAsync("api/sessions");
    sessions.EnsureSuccessStatusCode();
    using var sessionsDocument = JsonDocument.Parse(await sessions.Content.ReadAsStringAsync());
    var sessionId = sessionsDocument.RootElement.GetProperty("recent")[0].GetProperty("id").GetString()!;
    JsonElement[] pendingEvents = [];
    var pendingJson = "";
    var sessionPath = Path.Combine(_environment.DataDirectory, "workspaces", workspaceId,
      "sessions", sessionId + ".json");
    var timelineDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
    do
    {
      using var pendingDocument = JsonDocument.Parse(await File.ReadAllTextAsync(sessionPath));
      pendingJson = pendingDocument.RootElement.GetRawText();
      pendingEvents = pendingDocument.RootElement.GetProperty("messages")
        .EnumerateArray()
        .Where(message => message.TryGetProperty("timeline", out _))
        .SelectMany(message => message.GetProperty("timeline").EnumerateArray().Select(item => item.Clone()))
        .ToArray();
      if (pendingEvents.Any(item => item.GetProperty("type").GetString() == "action.awaiting-approval"))
        break;
      await Task.Delay(50);
    } while (DateTimeOffset.UtcNow < timelineDeadline);
    var awaitingEvents = pendingEvents.Where(item =>
      item.GetProperty("type").GetString() == "action.awaiting-approval").ToArray();
    Assert.HasCount(1, awaitingEvents,
      $"Persisted timeline event types: {string.Join(", ", pendingEvents.Select(item => item.GetProperty("type").GetString()))}. Session: {pendingJson[..Math.Min(3000, pendingJson.Length)]}");
    var awaiting = awaitingEvents[0];
    Assert.AreEqual(
      HostActionCodes.ApprovalPending,
      awaiting.GetProperty("localAction").GetProperty("code").GetString()
    );
    var pendingActionId = awaiting.GetProperty("localAction").GetProperty("actionId").GetString();

    await approval.GetByRole(
      AriaRole.Button,
      new() { Name = "Approve", Exact = true }
    ).ClickAsync();
    await Expect(Page.Locator("[data-event-type=\"action.edit-applied\"]").Last).ToBeAttachedAsync();
    var executionId = await Page.EvaluateAsync<string>("() => state.latestExecutionSessionId");
    using var review = await _environment.HttpClient.GetAsync(
      $"api/execution-sessions/{executionId}/review"
    );
    review.EnsureSuccessStatusCode();
    using var reviewDocument = JsonDocument.Parse(await review.Content.ReadAsStringAsync());
    var timing = reviewDocument.RootElement.GetProperty("summary").GetProperty("timing");
    Assert.IsGreaterThanOrEqualTo(1_000, timing.GetProperty("approvalWaitMilliseconds").GetInt64());
    Assert.IsLessThan(
      reviewDocument.RootElement.GetProperty("summary").GetProperty("elapsedMilliseconds").GetInt64(),
      timing.GetProperty("harnessActiveMilliseconds").GetInt64()
    );
    var action = reviewDocument.RootElement.GetProperty("actions").EnumerateArray()
      .Single(item => item.GetProperty("actionId").GetString() == pendingActionId);
    Assert.AreEqual(JsonValueKind.String, action.GetProperty("actionCreatedAt").ValueKind);
    Assert.AreEqual(JsonValueKind.String, action.GetProperty("approvalRequestedAt").ValueKind);
    Assert.AreEqual(JsonValueKind.String, action.GetProperty("approvalResolvedAt").ValueKind);
    Assert.AreEqual("completed", action.GetProperty("state").GetString());

    using var completedSession = await _environment.HttpClient.GetAsync(
      $"api/sessions/{sessionId}?workspaceId={workspaceId}"
    );
    completedSession.EnsureSuccessStatusCode();
    using var completedDocument = JsonDocument.Parse(await completedSession.Content.ReadAsStringAsync());
    var persistedEvents = completedDocument.RootElement.GetProperty("messages")
      .EnumerateArray()
      .Where(message => message.TryGetProperty("timeline", out _))
      .SelectMany(message => message.GetProperty("timeline").EnumerateArray().Select(item => item.Clone()))
      .ToArray();
    Assert.IsLessThanOrEqualTo(
      11,
      persistedEvents.Count(item => item.GetProperty("type").GetString() == "context.usage")
    );
    Assert.IsLessThanOrEqualTo(
      1,
      persistedEvents.Count(item => item.GetProperty("type").GetString() == "request.heartbeat")
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ApprovalResumeRevalidatesWorkspaceBeforeExecutingOriginalAction()
  {
    var target = Path.Combine(_environment.WorkspaceDirectory, "hello.txt");
    File.Delete(target);
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("ask");
    await StartMessageAsync("execute create file");
    var approval = Page.Locator(".action-approval").Last;
    await Expect(approval).ToContainTextAsync("create_file");
    await File.WriteAllTextAsync(target, "external change during approval");
    await approval.GetByRole(
      AriaRole.Button,
      new() { Name = "Approve", Exact = true }
    ).ClickAsync();
    await Expect(Page.Locator("[data-event-type=\"file-conflict-detected\"]").Last)
      .ToContainTextAsync("hello.txt: the file already exists with different content");
    Assert.AreEqual("external change during approval", await File.ReadAllTextAsync(target));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task EditedPendingCommandMustPassExistingProcessPolicy()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "ask"
    );
    await StartMessageAsync(
      "execute unknown process"
    );
    var approval = Page.Locator(
      ".action-approval"
    ).Last;
    var editor = approval.GetByRole(
      AriaRole.Textbox,
      new()
      {
        Name = "Edit run_process command",
        Exact = true
      }
    );
    await editor.FillAsync(
      "git clean -fd"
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
      editor
    ).ToHaveAttributeAsync(
      "aria-invalid",
      "true"
    );
    await Expect(
      approval.Locator(
        ".approval-status"
      )
    ).ToHaveTextAsync(
      "Invalid change"
    );
    await Expect(
      Page.Locator(
        "#toast-region .app-toast[data-tone=\"error\"]"
      ).Last
    ).ToBeVisibleAsync();
    await Expect(
      approval.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Approve",
          Exact = true
        }
      )
    ).ToBeEnabledAsync();
    await approval.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Reject",
        Exact = true
      }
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
  public async Task FailedProcessIsReturnedToSpecialistAndReplanned()
  {
    await Page.GotoAsync(
      "/"
    );
    await SetExecuteModeAsync(
      "auto"
    );
    await StartMessageAsync(
      "execute recover failed process"
    );

    await Expect(
      Page.Locator(
        "[data-event-type=\"action.execution-error\"]"
      )
    ).ToContainTextAsync(
      "could not be started"
    );
    var failedAction = Page.Locator(".work-action[data-state=\"failed\"]");
    await Expect(failedAction).ToHaveCountAsync(1);
    await Expect(failedAction).Not.ToHaveAttributeAsync("open", string.Empty);
    await failedAction.Locator(":scope > summary").ClickAsync();
    await Expect(failedAction.Locator(".work-action-preview")).ToBeVisibleAsync();
    await Expect(
      Page.Locator("[data-event-type=\"action.awaiting-approval\"]")
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.execution-recovery-started\"]"
      )
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator(
        "[data-event-type=\"agent.execution-recovery-guidance-prepared\"]"
      )
    ).ToHaveCountAsync(0);
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.recovery-planning\"]"
      )
    ).ToContainTextAsync(
      "returned to the active specialist"
    );
    await Expect(
      Page.Locator(
        ".activity-row[data-event-type=\"action.output\"]"
      )
    ).ToContainTextAsync(
      "list_files"
    );
    await Expect(
      Page.Locator(
        ".activity > summary"
      )
    ).ToContainTextAsync(
      "Completed"
    );
    await Expect(
      Page.Locator(
        "[data-event-type=\"action.validation-error\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
        request => request.Model == "alpha:latest"
          && request.Messages.Any(
            message => message.Content.StartsWith(
              "LOCAL_ACTION_RESULT",
              StringComparison.Ordinal
            ) && message.Content.Contains(
              "Tool: run_process",
              StringComparison.Ordinal
            ) && message.Content.Contains(
              "Status: failed",
              StringComparison.Ordinal
            )
          )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task MigratesTrustedWorkspaceOnceWithHistoryDisabled()
  {
    await Page.GotoAsync(
      "/"
    );
    await Expect(Page.Locator(".project-accordion")).ToHaveCountAsync(1);
    await Page.Locator(".project-accordion.active .project-menu-button").ClickAsync();
    await Page.Locator("#project-menu-edit").ClickAsync();
    await Expect(Page.Locator("#workspace-history-enabled")).Not.ToBeCheckedAsync();
    await Page.Locator("#close-workspace").ClickAsync();
    Assert.IsTrue(
      File.Exists(
        Path.Combine(
          _environment.DataDirectory,
          "workspaces.json"
        )
      )
    );
    using var first = await _environment.HttpClient.GetAsync(
      "api/workspaces"
    );
    using var second = await _environment.HttpClient.GetAsync(
      "api/workspaces"
    );
    first.EnsureSuccessStatusCode();
    second.EnsureSuccessStatusCode();
    using var firstDocument = JsonDocument.Parse(
      await first.Content.ReadAsStringAsync()
    );
    using var secondDocument = JsonDocument.Parse(
      await second.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      firstDocument.RootElement.GetProperty(
        "activeWorkspaceId"
      ).GetString(),
      secondDocument.RootElement.GetProperty(
        "activeWorkspaceId"
      ).GetString()
    );
    Assert.AreEqual(
      1,
      secondDocument.RootElement.GetProperty(
        "profiles"
      ).GetArrayLength()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task WorkspaceManagerAddsRenamesSwitchesAndResetsSessionAuthority()
  {
    await _environment.RestartApplicationAsync();
    var secondPath = _environment.CreateWorkspaceDirectory(
      $"second-workspace-{Guid.NewGuid():N}"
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
    await Page.Locator(
      "#open-workspace"
    ).ClickAsync();
    await Expect(Page.Locator("#new-workspace-section")).ToBeVisibleAsync();
    await Page.Locator(
      "#workspace-profile-name"
    ).FillAsync(
      "Second project"
    );
    await Page.Locator(
      "#trusted-workspace-path"
    ).FillAsync(
      secondPath
    );
    await Page.Locator("#workspace-submit").ClickAsync();

    await Expect(
      Page.Locator(
        ".project-accordion.active"
      )
    ).ToContainTextAsync(
      "Second project"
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

    await Page.Locator(".project-accordion.active .project-menu-button").ClickAsync();
    await Page.Locator("#project-menu-edit").ClickAsync();
    await Page.Locator("#rename-workspace").ClickAsync();
    await Page.Locator("#app-modal-input").FillAsync("Renamed project");
    await ConfirmAppModalAsync();
    await Expect(
      Page.Locator(
        ".project-accordion.active"
      )
    ).ToContainTextAsync(
      "Renamed project"
    );

    await Page.Locator("#close-workspace").ClickAsync();
    await Page.Locator("#open-workspace").ClickAsync();
    await Page.Locator(
      "#workspace-profile-name"
    ).FillAsync(
      "Duplicate"
    );
    await Page.Locator(
      "#trusted-workspace-path"
    ).FillAsync(
      secondPath
    );
    await Page.Locator("#workspace-submit").ClickAsync();
    await Expect(
      Page.Locator(
        "#workspace-validation"
      )
    ).ToContainTextAsync(
      "already uses"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ActiveExecutionBlocksWorkspaceActivation()
  {
    var secondPath = _environment.CreateWorkspaceDirectory(
      "blocked-switch"
    );
    using var created = await _environment.HttpClient.PostAsJsonAsync(
      "api/workspaces",
      new
      {
        name = "Blocked switch",
        path = secondPath
      }
    );
    created.EnsureSuccessStatusCode();
    using var createdDocument = JsonDocument.Parse(
      await created.Content.ReadAsStringAsync()
    );
    var secondId = createdDocument.RootElement.GetProperty(
      "id"
    ).GetString()!;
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
      Page.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Approve",
          Exact = true
        }
      )
    ).ToBeVisibleAsync();

    using var activation = await _environment.HttpClient.PostAsync(
      $"api/workspaces/{secondId}/activate",
      null
    );
    Assert.AreEqual(
      HttpStatusCode.BadRequest,
      activation.StatusCode
    );
    Assert.Contains(
      "workspace-activation-blocked",
      await activation.Content.ReadAsStringAsync()
    );
    await Page.Locator(
      "#send-button"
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
  public async Task HistoryOptInPersistsAndRestartReopensWithoutConfirmation()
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
    await SendMessageAsync(
      "Persist this explicit local conversation."
    );
    await Expect(
      Page.Locator(
        "#recent-sessions .session-entry"
      )
    ).ToHaveCountAsync(
      1
    );
    using (var sessions = await _environment.HttpClient.GetAsync("api/sessions"))
    {
      sessions.EnsureSuccessStatusCode();
      using var sessionsDocument = JsonDocument.Parse(
        await sessions.Content.ReadAsStringAsync()
      );
      var sessionId = sessionsDocument.RootElement.GetProperty(
        "recent"
      )[0].GetProperty(
        "id"
      ).GetString()!;
      using var stored = await _environment.HttpClient.GetAsync(
        $"api/sessions/{sessionId}?workspaceId={workspaceId}"
      );
      stored.EnsureSuccessStatusCode();
      using var storedDocument = JsonDocument.Parse(
        await stored.Content.ReadAsStringAsync()
      );
      var assistant = storedDocument.RootElement.GetProperty(
        "messages"
      ).EnumerateArray().Last(
        message => message.GetProperty(
          "role"
        ).GetString() == "assistant"
      );
      Assert.IsGreaterThan(
        0,
        assistant.GetProperty(
          "contentBlocks"
        ).GetArrayLength()
      );
      StringAssert.Contains(
        assistant.GetProperty(
          "renderedHtml"
        ).GetString(),
        "<p>"
      );
    }

    await _environment.RestartApplicationAsync();
    await Page.GotoAsync(
      "/"
    );
    await Expect(
      Page.Locator(
        ".message.user"
      )
    ).ToHaveCountAsync(
      0
    );
    await Page.Locator(
      "#session-history"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Page.Locator(
      "#recent-sessions .session-entry"
    ).Locator(".session-entry-content").ClickAsync();
    await Expect(Page.Locator("#app-modal")).Not.ToBeVisibleAsync();
    await Expect(
      Page.Locator(
        ".message.user"
      )
    ).ToContainTextAsync(
      "Persist this explicit local conversation."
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
        "[data-mode=\"chat\"]"
      )
    ).ToHaveAttributeAsync(
      "aria-pressed",
      "true"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ResumeRestoresPresentationAndOperationalState()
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
    using (
      var saved = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "presentation-restore-v0918",
          messages = new object[]
          {
            new
            {
              role = "user",
              content = "Restore the complete conversation presentation."
            },
            new
            {
              role = "assistant",
              content = "First block with **bold**.\n\nSecond block with `code`.",
              contentBlocks = new[]
              {
                new
                {
                  kind = "reasoning",
                  content = "I inspected the saved state.",
                  id = "reasoning-1"
                },
                new
                {
                  kind = "response",
                  content = "First block with **bold**.",
                  id = "response-1"
                },
                new
                {
                  kind = "response",
                  content = "Second block with `code`.",
                  id = "response-2"
                }
              }
            }
          },
          interactionMode = "execute",
          selectedModel = "command-r:latest",
          state = "completed",
          approvalPolicy = "ask",
          harness = "codex"
        }
      )
    )
    {
      saved.EnsureSuccessStatusCode();
    }

    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync(
      "element => element.open = true"
    );
    await Page.Locator(
      "#recent-sessions .session-entry[data-session-id=\"presentation-restore-v0918\"] .session-entry-content"
    ).ClickAsync();

    await Expect(Page.Locator("#app-modal")).Not.ToBeVisibleAsync();
    await Expect(Page.Locator("[data-mode=\"execute\"]")).ToHaveAttributeAsync(
      "aria-pressed",
      "true"
    );
    await Expect(Page.Locator("#approval-policy")).ToHaveValueAsync("ask");
    await Expect(Page.Locator("#model-selector")).ToHaveValueAsync(
      "command-r:latest"
    );
    await Expect(Page.Locator("#harness-selector")).ToHaveValueAsync("codex");
    await Expect(Page.Locator(".assistant-reasoning")).ToHaveCountAsync(1);
    await Expect(Page.Locator(".assistant-reasoning-body")).ToContainTextAsync(
      "I inspected the saved state."
    );
    await Expect(Page.Locator(".assistant-response")).ToHaveCountAsync(2);
    await Expect(Page.Locator(".assistant-response strong")).ToHaveTextAsync(
      "bold"
    );
    await Expect(Page.Locator(".assistant-response code")).ToHaveTextAsync(
      "code"
    );
    await Expect(Page.Locator(".activity > summary")).ToHaveTextAsync(
      "Completed"
    );
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task HistoricalTerminalResponseDoesNotRepeatStreamedReport(bool withTimeline)
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var enabled = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true });
    enabled.EnsureSuccessStatusCode();
    var sessionId = $"terminal-report-{withTimeline}";
    const string progress = "Inspection finished. ";
    const string report = "Final **report** with `evidence`.";
    const string thinking = "Thinking remains in its own block.";
    const string status = "**Authoritative execution status:** Inspected only; no files were changed.";
    var answer = progress + report;
    var tail = answer + "\n\n---\n" + status;
    var now = DateTimeOffset.UtcNow;
    using var saved = await _environment.HttpClient.PutAsJsonAsync("api/sessions/current", new
    {
      sessionId,
      messages = new object[]
      {
        new { role = "user", content = "Inspect and report." },
        new
        {
          role = "assistant",
          content = answer,
          contentBlocks = new[]
          {
            new { kind = "response", content = progress, id = "progress" },
            new { kind = "reasoning", content = thinking, id = "thinking" },
            new { kind = "response", content = report, id = "report" },
            new { kind = "response", content = tail, id = "terminal:fixture" }
          },
          timeline = withTimeline ? new object[]
          {
            new { requestId = "fixture", type = "response.delta", timestamp = now,
              delta = progress, contentBlockId = "progress", renderedHtml = "<p>Inspection finished.</p>" },
            new { requestId = "fixture", type = "reasoning.delta", timestamp = now,
              reasoningDelta = thinking, contentBlockId = "thinking" },
            new { requestId = "fixture", type = "response.delta", timestamp = now,
              delta = report, contentBlockId = "report",
              renderedHtml = "<p>Final <strong>report</strong> with <code>evidence</code>.</p>" },
            new { requestId = "fixture", type = "response.completed", timestamp = now,
              responseTail = tail, specialistCompletion = answer,
              responseTailHtml = "<p>Inspection finished. Final <strong>report</strong> with <code>evidence</code>.</p><hr><p>Authoritative execution status: Inspected only; no files were changed.</p>" }
          } : null
        }
      },
      interactionMode = "execute",
      selectedModel = "command-r:latest",
      state = "completed",
      approvalPolicy = "auto",
      harness = "codex"
    });
    saved.EnsureSuccessStatusCode();
    var sessionPath = Path.Combine(_environment.DataDirectory, "workspaces",
      workspaceId, "sessions", sessionId + ".json");
    var original = await File.ReadAllTextAsync(sessionPath);
    using var presented = await _environment.HttpClient.GetAsync(
      $"api/sessions/{sessionId}?workspaceId={workspaceId}");
    presented.EnsureSuccessStatusCode();
    Assert.AreEqual(original, await File.ReadAllTextAsync(sessionPath));

    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync("element => element.open = true");
    await Page.Locator($".session-entry[data-session-id=\"{sessionId}\"] .session-entry-content").ClickAsync();
    var assistant = Page.Locator(".message.assistant").Last;
    await Expect(assistant.Locator(".assistant-response strong", new() { HasText = "report" }))
      .ToHaveCountAsync(1);
    await Expect(assistant.Locator(".assistant-response code")).ToHaveTextAsync("evidence");
    await Expect(assistant.Locator(".assistant-response", new() { HasText = "Authoritative execution status:" }))
      .ToHaveCountAsync(1);
    await Expect(assistant.Locator(".assistant-reasoning-body")).ToHaveTextAsync(thinking);
    await Expect(assistant.Locator(".assistant-response")).ToHaveCountAsync(3);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NewExecuteHistoryRestoresTheCompleteVisibleTimeline()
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
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync(
      "command-r:latest"
    );
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute create file");

    var assistant = Page.Locator(".message.assistant").Last;
    await Expect(
      assistant.Locator("[data-event-type=\"response.completed\"]")
    ).ToHaveCountAsync(
      1,
      new() { Timeout = 20_000 }
    );
    await Expect(assistant.Locator("[data-event-type=\"context.usage\"]")).ToHaveCountAsync(0);
    var originalSummary = await assistant.Locator(
      ".activity > summary"
    ).InnerTextAsync();
    var originalModelNotice = await assistant.Locator(
      ".model-selection-note"
    ).InnerTextAsync();
    await assistant.Locator(".execution-completion-summary[aria-label='Host completion summary'] summary").ClickAsync();
    var originalHostSummary = await assistant.GetByRole(AriaRole.Region, new() { Name = "Host completion summary" }).InnerTextAsync();
    var originalStatus = await assistant.Locator(".execution-session-footer").InnerTextAsync();
    await Expect(assistant.Locator(".execution-session-header")).Not.ToHaveClassAsync(new Regex("is-live"));
    StringAssert.Contains(originalHostSummary, "Created: hello.txt");
    var originalWork = await assistant.Locator(
      ".assistant-work"
    ).InnerTextAsync();
    var originalActivityTypes = await assistant.Locator(
      "[data-event-type]"
    ).EvaluateAllAsync<string[]>(
      "elements => elements.map(element => element.dataset.eventType)"
    );
    var originalTimelineKinds = await assistant.Locator(
      "[data-timeline-kind]"
    ).EvaluateAllAsync<string[]>(
      "elements => elements.map(element => element.dataset.timelineKind)"
    );
    var originalReasoningOpenState = await assistant.Locator(
      ".assistant-reasoning"
    ).EvaluateAllAsync<bool[]>(
      "elements => elements.map(element => element.open)"
    );
    Assert.IsGreaterThan(0, originalWork.Length);
    Assert.IsGreaterThan(0, originalActivityTypes.Length);
    Assert.Contains("action", originalTimelineKinds);
    using var sessions = await _environment.HttpClient.GetAsync("api/sessions");
    sessions.EnsureSuccessStatusCode();
    using var sessionsDocument = JsonDocument.Parse(
      await sessions.Content.ReadAsStringAsync()
    );
    var sessionId = sessionsDocument.RootElement.GetProperty(
      "recent"
    )[0].GetProperty(
      "id"
    ).GetString()!;
    using var stored = await _environment.HttpClient.GetAsync(
      $"api/sessions/{sessionId}?workspaceId={workspaceId}"
    );
    stored.EnsureSuccessStatusCode();
    using var storedDocument = JsonDocument.Parse(
      await stored.Content.ReadAsStringAsync()
    );
    var storedAssistant = storedDocument.RootElement.GetProperty(
      "messages"
    ).EnumerateArray().Last(
      message => message.GetProperty("role").GetString() == "assistant"
    );
    var savedUsage = storedAssistant.GetProperty("timeline").EnumerateArray()
      .Last(item => item.TryGetProperty("contextUsage", out var usage)
        && usage.ValueKind == JsonValueKind.Object)
      .GetProperty("contextUsage");
    var savedContextTokens = savedUsage.GetProperty("activeContextTokens").GetInt64();
    if (savedContextTokens == 0)
    {
      savedContextTokens = savedUsage.GetProperty("inputTokens").GetInt64();
    }
    var persistedEventTypes = storedAssistant.GetProperty(
      "timeline"
    ).EnumerateArray().Select(
      streamEvent => streamEvent.GetProperty("type").GetString()
    ).OfType<string>().ToArray();
    Assert.Contains("response.completed", persistedEventTypes);
    Assert.Contains("context.usage", persistedEventTypes);
    Assert.IsTrue(
      persistedEventTypes.Any(type => type?.StartsWith(
        "action.",
        StringComparison.Ordinal
      ) == true)
    );
    string[] replaceableTimelineTypes =
    [
      "request.heartbeat",
      "usage.updated",
      "harness.progress"
    ];
    // The final save acknowledgement is sent after the durable timeline commits.
    Assert.HasCount(2, originalActivityTypes.Where(type => type == "session-persisted"));
    Assert.HasCount(1, persistedEventTypes.Where(type => type == "session-persisted"));
    var finalSaveAcknowledgement = Array.LastIndexOf(originalActivityTypes, "session-persisted");
    var originalSemanticEventTypes = originalActivityTypes.Where(
      (type, index) => index != finalSaveAcknowledgement && !replaceableTimelineTypes.Contains(type, StringComparer.Ordinal)
    ).ToArray();
    foreach (var replaceableType in replaceableTimelineTypes)
    {
      var originalCount = originalActivityTypes.Count(
        type => string.Equals(type, replaceableType, StringComparison.Ordinal)
      );
      var persistedCount = persistedEventTypes.Count(
        type => string.Equals(type, replaceableType, StringComparison.Ordinal)
      );
      Assert.IsLessThanOrEqualTo(
        originalCount,
        persistedCount
      );
      if (originalCount > 0)
      {
        Assert.IsGreaterThan(
          0,
          persistedCount
        );
      }
    }

    await _environment.RestartApplicationAsync();
    var savedReviewId = storedDocument.RootElement.GetProperty("executionReviews")
      .EnumerateArray().Last().GetProperty("summary").GetProperty("id").GetString()!;
    using (var historicalReview = await _environment.HttpClient.GetAsync(
      $"api/execution-sessions/{savedReviewId}/review?conversationSessionId={sessionId}"))
    {
      historicalReview.EnsureSuccessStatusCode();
    }
    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync(
      "element => element.open = true"
    );
    await Page.Locator(
      $"#recent-sessions .session-entry[data-session-id=\"{sessionId}\"] .session-entry-content"
    ).ClickAsync();
    assistant = Page.Locator(".message.assistant").Last;
    await assistant.Locator(".execution-completion-summary[aria-label='Host completion summary'] summary").ClickAsync();
    await Expect(assistant.Locator(".execution-session-footer")).ToHaveCountAsync(1);
    await Expect(assistant.Locator(".execution-session-footer")).ToHaveTextAsync(originalStatus, new() { UseInnerText = true });
    await Expect(assistant.Locator(".execution-session-header")).Not.ToHaveClassAsync(new Regex("is-live"));
    await Expect(assistant.GetByRole(AriaRole.Region, new() { Name = "Host completion summary" })).ToHaveTextAsync(
      originalHostSummary,
      new() { UseInnerText = true }
    );
    await Expect(Page.Locator("#context-usage-summary-text")).ToContainTextAsync("last recorded");
    await Expect(Page.Locator("#context-usage-progress")).ToHaveAttributeAsync(
      "aria-valuenow",
      savedContextTokens.ToString(System.Globalization.CultureInfo.InvariantCulture)
    );
    await Expect(assistant.Locator(".activity")).Not.ToHaveAttributeAsync(
      "open",
      string.Empty,
      new() { Timeout = 20_000 }
    );
    Assert.AreEqual(
      originalSummary,
      await assistant.Locator(
        ".activity > summary"
      ).InnerTextAsync()
    );
    Assert.AreEqual(
      originalModelNotice,
      await assistant.Locator(
        ".model-selection-note"
      ).InnerTextAsync()
    );
    Assert.AreEqual(
      originalWork,
      await assistant.Locator(
        ".assistant-work"
      ).InnerTextAsync()
    );
    await Expect(
      assistant.Locator(".activity")
    ).ToHaveAttributeAsync(
      "data-terminal",
      "true"
    );
    await Expect(assistant.Locator("[data-event-type=\"context.usage\"]")).ToHaveCountAsync(0);
    var restoredActivityTypes = await assistant.Locator(
      "[data-event-type]"
    ).EvaluateAllAsync<string[]>(
      "elements => elements.map(element => element.dataset.eventType)"
    );
    var restoredSemanticEventTypes = restoredActivityTypes.Where(
      type => !replaceableTimelineTypes.Contains(type, StringComparer.Ordinal)
    ).ToArray();
    CollectionAssert.AreEqual(
      originalSemanticEventTypes,
      restoredSemanticEventTypes,
      $"Live semantic events: {string.Join(", ", originalSemanticEventTypes)}{Environment.NewLine}Restored semantic events: {string.Join(", ", restoredSemanticEventTypes)}"
    );
    foreach (var replaceableType in replaceableTimelineTypes)
    {
      var originalCount = originalActivityTypes.Count(
        type => string.Equals(type, replaceableType, StringComparison.Ordinal)
      );
      var persistedCount = persistedEventTypes.Count(
        type => string.Equals(type, replaceableType, StringComparison.Ordinal)
      );
      var restoredCount = restoredActivityTypes.Count(
        type => string.Equals(type, replaceableType, StringComparison.Ordinal)
      );
      Assert.AreEqual(
        persistedCount,
        restoredCount
      );
      Assert.IsLessThanOrEqualTo(
        originalCount,
        restoredCount
      );
    }
    await Expect(
      assistant.Locator(
        "[data-timeline-kind]"
      )
    ).ToHaveCountAsync(
      originalTimelineKinds.Length
    );
    CollectionAssert.AreEqual(
      originalTimelineKinds,
      await assistant.Locator(
        "[data-timeline-kind]"
      ).EvaluateAllAsync<string[]>(
        "elements => elements.map(element => element.dataset.timelineKind)"
      )
    );
    await Expect(
      assistant.Locator(
        ".assistant-reasoning"
      )
    ).ToHaveCountAsync(
      originalReasoningOpenState.Length
    );
    CollectionAssert.AreEqual(
      originalReasoningOpenState,
      await assistant.Locator(
        ".assistant-reasoning"
      ).EvaluateAllAsync<bool[]>(
        "elements => elements.map(element => element.open)"
      )
    );
    await Expect(assistant.Locator(".review-changes")).ToHaveCountAsync(1);
    await assistant.Locator(".review-changes").ClickAsync();
    await Expect(Page.Locator(".change-file-review")).ToContainTextAsync("hello.txt");
    await Expect(Page.Locator("#change-review-body")).Not.ToContainTextAsync("HTTP 404");
    await Expect(
      Page.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Review completed changes",
          Exact = true
        }
      )
    ).ToHaveCountAsync(0);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ActiveResponseAllowsCrossWorkspaceReadOnlyHistory()
  {
    var activeWorkspaceId = await ActiveWorkspaceIdAsync();
    var otherPath = _environment.CreateWorkspaceDirectory(
      $"read-only-history-{Guid.NewGuid():N}"
    );
    using var created = await _environment.HttpClient.PostAsJsonAsync(
      "api/workspaces",
      new
      {
        name = "Read-only history project",
        path = otherPath
      }
    );
    created.EnsureSuccessStatusCode();
    using var createdDocument = JsonDocument.Parse(
      await created.Content.ReadAsStringAsync()
    );
    var otherWorkspaceId = createdDocument.RootElement.GetProperty(
      "id"
    ).GetString()!;
    using (
      var activated = await _environment.HttpClient.PostAsync(
        $"api/workspaces/{otherWorkspaceId}/activate",
        null
      )
    )
    {
      activated.EnsureSuccessStatusCode();
    }
    using (
      var history = await _environment.HttpClient.PutAsJsonAsync(
        $"api/workspaces/{otherWorkspaceId}/history",
        new
        {
          enabled = true
        }
      )
    )
    {
      history.EnsureSuccessStatusCode();
    }
    using (
      var saved = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "cross-workspace-read-only-v0918",
          messages = new[]
          {
            new
            {
              role = "user",
              content = "Inspect this other workspace result."
            },
            new
            {
              role = "assistant",
              content = "The preserved result remains available."
            }
          },
          interactionMode = "chat",
          selectedModel = "alpha:latest",
          state = "completed",
          approvalPolicy = "auto",
          harness = "native"
        }
      )
    )
    {
      saved.EnsureSuccessStatusCode();
    }
    using (
      var reactivated = await _environment.HttpClient.PostAsync(
        $"api/workspaces/{activeWorkspaceId}/activate",
        null
      )
    )
    {
      reactivated.EnsureSuccessStatusCode();
    }
    using (
      var activeHistory = await _environment.HttpClient.PutAsJsonAsync(
        $"api/workspaces/{activeWorkspaceId}/history",
        new
        {
          enabled = true
        }
      )
    )
    {
      activeHistory.EnsureSuccessStatusCode();
    }

    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    var streamingRequestsBefore = _environment.FakeOllama.Requests.Count(
      request => request.Stream
    );
    await StartMessageAsync("cancel stream");
    await WaitUntilAsync(
      () => _environment.FakeOllama.Requests.Count(
        request => request.Stream
      ) > streamingRequestsBefore,
      TimeSpan.FromSeconds(10)
    );
    var cancel = Page.GetByRole(
      AriaRole.Button,
      new()
      {
        Name = "Cancel active response",
        Exact = true
      }
    );
    await Expect(cancel).ToBeVisibleAsync();
    var otherProject = Page.Locator(
      $".project-accordion[data-workspace-id=\"{otherWorkspaceId}\"]"
    );
    await otherProject.EvaluateAsync("element => element.open = true");
    await otherProject.Locator(
      ".session-entry[data-session-id=\"cross-workspace-read-only-v0918\"] .session-entry-content"
    ).ClickAsync();

    await Expect(Page.Locator(".message.user")).ToContainTextAsync(
      "Inspect this other workspace result."
    );
    await Expect(Page.Locator(".assistant-answer")).ToContainTextAsync(
      "The preserved result remains available."
    );
    await Expect(Page.Locator("#message-input")).ToBeDisabledAsync();
    await Expect(Page.Locator("#composer-status")).ToContainTextAsync(
      "Read-only"
    );
    await Expect(Page.Locator("#composer-lock-reason")).ToBeVisibleAsync();
    await Expect(Page.Locator("#composer-lock-reason")).ToContainTextAsync("Another conversation is still running");
    await Expect(cancel).ToBeVisibleAsync();
    using var workspaces = await _environment.HttpClient.GetAsync(
      "api/workspaces"
    );
    workspaces.EnsureSuccessStatusCode();
    using var workspacesDocument = JsonDocument.Parse(
      await workspaces.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      activeWorkspaceId,
      workspacesDocument.RootElement.GetProperty(
        "activeWorkspaceId"
      ).GetString()
    );

    await cancel.ClickAsync();
    await Expect(cancel).ToBeHiddenAsync();
    await Page.ReloadAsync();
    var activeProject = Page.Locator(
      $".project-accordion[data-workspace-id=\"{activeWorkspaceId}\"]"
    );
    await activeProject.EvaluateAsync("element => element.open = true");
    var cancelledEntry = activeProject.Locator(
      ".session-entry",
      new()
      {
        HasText = "cancel stream"
      }
    );
    await Expect(cancelledEntry).ToBeVisibleAsync();
    var cancelledSessionId = await cancelledEntry.GetAttributeAsync(
      "data-session-id"
    ) ?? throw new AssertFailedException("Cancelled session id was not rendered.");
    using var cancelledSession = await _environment.HttpClient.GetAsync(
      $"api/sessions/{cancelledSessionId}?workspaceId={activeWorkspaceId}"
    );
    cancelledSession.EnsureSuccessStatusCode();
    using var cancelledDocument = JsonDocument.Parse(
      await cancelledSession.Content.ReadAsStringAsync()
    );
    var cancelledUser = cancelledDocument.RootElement.GetProperty(
      "messages"
    ).EnumerateArray().Last(
      message => message.GetProperty("role").GetString() == "user"
    );
    Assert.IsTrue(
      cancelledUser.GetProperty("timeline").EnumerateArray().Any(
        streamEvent => streamEvent.GetProperty("type").GetString()
          == "request.cancelled"
      )
    );
    await activeProject.Locator(
      $".session-entry[data-session-id=\"{cancelledSessionId}\"] .session-entry-content"
    ).ClickAsync();
    await Expect(Page.Locator(".activity > summary")).ToContainTextAsync(
      "Canceled"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RecentSessionCardOpensDirectlyAndDetailsModalOwnsManagementActions()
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
    using (
      var saved = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "compact-card-v0913",
          messages = new[]
          {
            new
            {
              role = "user",
              content = "Keep this compact conversation available."
            },
            new
            {
              role = "assistant",
              content = "The compact conversation is saved."
            }
          },
          interactionMode = "execute",
          selectedModel = "command-r:latest",
          state = "completed"
        }
      )
    )
    {
      saved.EnsureSuccessStatusCode();
    }
    using (
      var summary = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/compact-card-v0913/summary",
        new
        {
          content = new
          {
            objective = "Preserve the compact navigation contract.",
            decisions = new[]
            {
              "Keep secondary actions in the details modal."
            },
            filesChanged = Array.Empty<string>(),
            commandsAndValidation = new[]
            {
              "Browser interaction covered by Playwright."
            },
            unresolvedIssues = Array.Empty<string>(),
            nextSuggestedStep = "Resume only when more work is needed."
          }
        }
      )
    )
    {
      summary.EnsureSuccessStatusCode();
    }
    using (
      var withoutSummary = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "compact-card-without-summary-v0914",
          messages = new[]
          {
            new
            {
              role = "user",
              content = "Keep this conversation without a continuity summary."
            }
          },
          interactionMode = "chat",
          selectedModel = "command-r:latest",
          state = "completed"
        }
      )
    )
    {
      withoutSummary.EnsureSuccessStatusCode();
    }

    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync(
      "element => element.open = true"
    );
    await Expect(
      Page.Locator("#pinned-session-section")
    ).ToBeHiddenAsync();
    var summaryFreeCard = Page.Locator(
      "#recent-sessions .session-entry[data-session-id=\"compact-card-without-summary-v0914\"]"
    );
    await summaryFreeCard.Locator(".session-details-button").ClickAsync();
    await Expect(Page.Locator("#session-details-dialog")).ToBeVisibleAsync();
    var compactDetailsHeight = await Page.Locator(
      "#session-details-dialog .session-details-shell"
    ).EvaluateAsync<double>(
      "element => element.getBoundingClientRect().height"
    );
    Assert.IsLessThan(
      560,
      compactDetailsHeight
    );
    await Page.Locator("#dismiss-session-details").ClickAsync();
    var card = Page.Locator(
      "#recent-sessions .session-entry[data-session-id=\"compact-card-v0913\"]"
    );
    await Expect(card).ToBeVisibleAsync();
    await Expect(card.Locator("button")).ToHaveCountAsync(2);
    await Expect(card.Locator(".session-entry-content")).ToHaveAttributeAsync(
      "aria-label",
      "Open Keep this compact conversation available."
    );
    await Expect(card).Not.ToContainTextAsync("Rename");
    await Expect(card).Not.ToContainTextAsync("Summary");
    await Expect(card.Locator("small")).Not.ToBeEmptyAsync();

    await card.Locator(".session-details-button").ClickAsync();
    await Expect(Page.Locator("#session-details-dialog")).ToBeVisibleAsync();
    await Expect(Page.Locator("#session-details-title")).ToHaveTextAsync(
      "Conversation Details"
    );
    await Expect(Page.Locator("#session-details-conversation-title")).ToHaveTextAsync(
      "Keep this compact conversation available."
    );
    await Expect(Page.Locator("#session-details-summary")).ToContainTextAsync(
      "Preserve the compact navigation contract."
    );
    await Expect(Page.Locator("#session-details-summary")).ToContainTextAsync(
      "Keep secondary actions in the details modal."
    );
    await Expect(Page.Locator("#session-details-dialog textarea")).ToHaveCountAsync(0);
    await Expect(Page.Locator("#resume-session-details")).ToHaveCountAsync(0);
    await Expect(Page.Locator("#session-details-rename")).ToBeVisibleAsync();
    await Expect(Page.Locator("#edit-session-summary")).ToBeVisibleAsync();
    await Expect(Page.Locator("#session-details-dialog .dialog-footer > *")).ToHaveCountAsync(1);
    await Expect(Page.Locator("#dismiss-session-details")).ToHaveTextAsync("Close");
    await Expect(Page.Locator(".session-details-actions > *")).ToHaveCountAsync(5);
    await Expect(Page.Locator(".session-details-lifecycle-actions > *")).ToHaveCountAsync(2);
    await Expect(Page.Locator(".session-details-actions #session-details-archive")).ToHaveCountAsync(0);
    await Expect(Page.Locator(".session-details-actions #session-details-delete")).ToHaveCountAsync(0);
    var detailsHeight = await Page.Locator(
      "#session-details-dialog .session-details-shell"
    ).EvaluateAsync<double>(
      "element => element.getBoundingClientRect().height"
    );
    Assert.IsLessThanOrEqualTo(
      684,
      detailsHeight
    );
    var tallestAction = await Page.Locator(
      "#session-details-dialog .session-details-actions > *"
    ).EvaluateAllAsync<double>(
      "elements => Math.max(...elements.map(element => element.getBoundingClientRect().height))"
    );
    Assert.IsLessThanOrEqualTo(
      48,
      tallestAction
    );

    var header = Page.Locator("#session-details-dialog .dialog-header");
    var close = Page.Locator("#close-session-details");
    foreach (var width in new[] { 1280, 640 })
    {
      await Page.SetViewportSizeAsync(width, 720);
      var headerBounds = (await header.BoundingBoxAsync())!;
      var closeBounds = (await close.BoundingBoxAsync())!;
      var rightInset = headerBounds.X + headerBounds.Width - closeBounds.X - closeBounds.Width;
      var topInset = closeBounds.Y - headerBounds.Y;
      Assert.IsTrue(rightInset is >= 16 and <= 24, $"Close button right inset at {width}px: {rightInset}px.");
      Assert.IsTrue(topInset is >= 14 and <= 22, $"Close button top inset at {width}px: {topInset}px.");
    }
    await close.ClickAsync();
    await Expect(Page.Locator("#session-details-dialog")).ToBeHiddenAsync();
    await Page.SetViewportSizeAsync(1280, 720);
    var openResponse = Page.WaitForResponseAsync(
      response => response.Url.EndsWith(
        "/api/sessions/compact-card-v0913/open",
        StringComparison.Ordinal
      ) && response.Request.Method == "POST"
    );
    await card.Locator(".session-entry-content").ClickAsync();
    await openResponse;
    await Expect(Page.Locator(".message.user")).ToContainTextAsync(
      "Keep this compact conversation available."
    );
    await Expect(Page.Locator("#message-input")).ToBeEnabledAsync();
    await Expect(Page.Locator("#harness-selector")).ToHaveValueAsync("native");
    await Expect(Page.Locator("#approval-policy")).ToHaveValueAsync("auto");
    await Expect(Page.Locator("#send-strategy-toggle")).ToHaveAttributeAsync(
      "aria-label",
      "Choose Execute send strategy. Current: Auto"
    );
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task ActiveConversationPreservesIdentityAndSelectionsAcrossSwitchRestartAndArchive()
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
    using (
      var conversationA = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "active-conversation-a-v0913",
          messages = new object[]
          {
            new
            {
              role = "user",
              content = "Conversation A original message.",
              turnId = "turn-active-a-v0913"
            },
            new
            {
              role = "assistant",
              content = "Conversation A original answer.",
              contentBlocks = new[]
              {
                new
                {
                  kind = "response",
                  content = "Conversation A original answer.",
                  id = "response-active-a-v0913"
                }
              },
              turnId = "turn-active-a-v0913"
            }
          },
          interactionMode = "execute",
          selectedModel = "alpha:latest",
          state = "completed",
          approvalPolicy = "ask",
          harness = "opencode",
          executionStrategy = "direct"
        }
      )
    )
    {
      conversationA.EnsureSuccessStatusCode();
    }
    using (
      var conversationB = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "active-conversation-b-v0913",
          messages = new[]
          {
            new
            {
              role = "user",
              content = "Conversation B original message."
            },
            new
            {
              role = "assistant",
              content = "Conversation B original answer."
            }
          },
          interactionMode = "chat",
          selectedModel = "command-r:latest",
          state = "completed"
        }
      )
    )
    {
      conversationB.EnsureSuccessStatusCode();
    }

    async Task OpenConversationAsync(string sessionId)
    {
      var response = Page.WaitForResponseAsync(
        item => item.Url.EndsWith(
          $"/api/sessions/{sessionId}/open",
          StringComparison.Ordinal
        ) && item.Request.Method == "POST"
      );
      await Page.Locator(
        $"#recent-sessions [data-session-id=\"{sessionId}\"] .session-entry-content"
      ).ClickAsync();
      await response;
      await Expect(Page.Locator(
        $"#recent-sessions [data-session-id=\"{sessionId}\"]"
      )).ToHaveAttributeAsync("aria-current", "true");
      await Expect(Page.Locator("#new-conversation")).ToBeEnabledAsync();
    }

    async Task AssertConversationARestoredAsync()
    {
      await Expect(Page.Locator(".message.user")).ToHaveCountAsync(1);
      await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(1);
      await Expect(Page.Locator(".message.user")).ToContainTextAsync(
        "Conversation A original message."
      );
      await Expect(Page.Locator(".message.assistant")).ToContainTextAsync(
        "Conversation A original answer."
      );
      await Expect(Page.Locator("#model-selector")).ToHaveValueAsync("alpha:latest");
      await Expect(Page.Locator("#harness-selector")).ToHaveValueAsync("opencode");
      await Expect(Page.Locator("[data-mode=\"execute\"]")).ToHaveAttributeAsync(
        "aria-pressed",
        "true"
      );
      await Expect(Page.Locator("#approval-policy")).ToHaveValueAsync("ask");
      await Expect(Page.Locator("#send-strategy-toggle")).ToHaveAttributeAsync(
        "aria-label",
        "Choose Execute send strategy. Current: Direct"
      );
      await Expect(Page.Locator("#message-input")).ToBeEnabledAsync();
      await Expect(Page.Locator("#session-details-dialog")).Not.ToBeVisibleAsync();
    }

    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync(
      "element => element.open = true"
    );
    await OpenConversationAsync("active-conversation-a-v0913");
    await AssertConversationARestoredAsync();

    await OpenConversationAsync("active-conversation-b-v0913");
    await Expect(Page.Locator(".message.user")).ToContainTextAsync(
      "Conversation B original message."
    );
    await OpenConversationAsync("active-conversation-a-v0913");
    await AssertConversationARestoredAsync();

    var alternateDirectory = _environment.CreateWorkspaceDirectory(
      $"conversation-switch-{Guid.NewGuid():N}"
    );
    using var createdWorkspace = await _environment.HttpClient.PostAsJsonAsync(
      "api/workspaces",
      new
      {
        name = "Conversation switch target",
        path = alternateDirectory
      }
    );
    createdWorkspace.EnsureSuccessStatusCode();
    using var createdWorkspaceDocument = JsonDocument.Parse(
      await createdWorkspace.Content.ReadAsStringAsync()
    );
    var alternateWorkspaceId = createdWorkspaceDocument.RootElement.GetProperty("id").GetString()!;
    using (
      var activateAlternate = await _environment.HttpClient.PostAsync(
        $"api/workspaces/{alternateWorkspaceId}/activate",
        null
      )
    )
    {
      activateAlternate.EnsureSuccessStatusCode();
    }
    using (
      var activateOriginal = await _environment.HttpClient.PostAsync(
        $"api/workspaces/{workspaceId}/activate",
        null
      )
    )
    {
      activateOriginal.EnsureSuccessStatusCode();
    }

    await _environment.RestartApplicationAsync();
    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync(
      "element => element.open = true"
    );
    await Expect(Page.Locator(
      "#recent-sessions [data-session-id=\"active-conversation-a-v0913\"]"
    )).ToBeVisibleAsync();
    await OpenConversationAsync("active-conversation-a-v0913");
    await AssertConversationARestoredAsync();

    await Page.Locator("[data-mode=\"chat\"]").ClickAsync();
    await SendMessageAsync("Continue conversation A after restart.");
    using var continuedResponse = await _environment.HttpClient.GetAsync(
      $"api/sessions/active-conversation-a-v0913?workspaceId={workspaceId}"
    );
    continuedResponse.EnsureSuccessStatusCode();
    using var continuedDocument = JsonDocument.Parse(
      await continuedResponse.Content.ReadAsStringAsync()
    );
    var continued = continuedDocument.RootElement;
    Assert.AreEqual("active-conversation-a-v0913", continued.GetProperty("id").GetString());
    Assert.IsFalse(continued.GetProperty("archived").GetBoolean());
    Assert.HasCount(4, continued.GetProperty("messages").EnumerateArray().ToArray());
    Assert.AreEqual(
      "Continue conversation A after restart.",
      continued.GetProperty("messages")[2].GetProperty("content").GetString()
    );

    await Page.Locator("#session-history").EvaluateAsync(
      "element => element.open = true"
    );
    var activeCard = Page.Locator(
      "#recent-sessions [data-session-id=\"active-conversation-a-v0913\"]"
    );
    await activeCard.Locator(".session-details-button").ClickAsync();
    await Expect(Page.Locator("#session-details-dialog")).ToBeVisibleAsync();
    await Page.Locator("#session-details-archive").ClickAsync();
    await Expect(activeCard).ToHaveCountAsync(0);
    await Expect(Page.Locator("#archived-session-section")).ToBeVisibleAsync();
    await Page.Locator("#archived-session-section").EvaluateAsync(
      "element => element.open = true"
    );
    var archivedCard = Page.Locator(
      "#archived-sessions [data-session-id=\"active-conversation-a-v0913\"]"
    );
    await Expect(archivedCard).ToBeVisibleAsync();
    var archivedOpenResponse = Page.WaitForResponseAsync(
      response => response.Url.EndsWith(
        "/api/sessions/active-conversation-a-v0913/open",
        StringComparison.Ordinal
      ) && response.Request.Method == "POST"
    );
    await archivedCard.Locator(".session-entry-content").ClickAsync();
    await archivedOpenResponse;
    await Expect(Page.Locator(".message.user").Last).ToContainTextAsync(
      "Continue conversation A after restart."
    );
    using var archivedResponse = await _environment.HttpClient.GetAsync(
      $"api/sessions/active-conversation-a-v0913?workspaceId={workspaceId}"
    );
    archivedResponse.EnsureSuccessStatusCode();
    using var archivedDocument = JsonDocument.Parse(
      await archivedResponse.Content.ReadAsStringAsync()
    );
    Assert.IsTrue(archivedDocument.RootElement.GetProperty("archived").GetBoolean());
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task LegacyCompactionContextIsCollapsedAndSavedRouteIsRestored()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true }
    );
    history.EnsureSuccessStatusCode();
    const string marker = "AGENTIC_ROUTER_PERSISTED_HISTORY_COMPACTION_V1";
    const string sessionId = "legacy-compacted-presentation";
    using var save = await _environment.HttpClient.PutAsJsonAsync("api/sessions/current", new
    {
      sessionId,
      messages = new[]
      {
        new { role = "assistant", content = marker + "\nUnresolved work and failures:\nwrite_file: { content: raw diagnostic }" },
        new { role = "user", content = "Original latest request" },
        new { role = "assistant", content = "Original latest answer" }
      },
      interactionMode = "execute",
      selectedModel = "alpha:latest",
      harness = "qwen-code",
      approvalPolicy = "ask",
      executionStrategy = "direct",
      state = "completed"
    });
    save.EnsureSuccessStatusCode();
    await _environment.RestartApplicationAsync();
    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync("element => element.open = true");
    await Page.Locator($".session-entry[data-session-id=\"{sessionId}\"] .session-entry-content").ClickAsync();
    await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(1);
    await Expect(Page.Locator(".assistant-answer")).ToHaveTextAsync("Original latest answer");
    await Expect(Page.Locator(".persisted-continuity")).Not.ToHaveAttributeAsync("open", string.Empty);
    await Expect(Page.Locator(".persisted-continuity pre")).ToBeHiddenAsync();
    await Expect(Page.Locator(".execution-session-header")).ToBeHiddenAsync();
    await Expect(Page.Locator("#model-selector")).ToHaveValueAsync("alpha:latest");
    await Expect(Page.Locator("#harness-selector")).ToHaveValueAsync("qwen-code");
    await Expect(Page.Locator("#approval-policy")).ToHaveValueAsync("ask");
    await Page.Locator(".persisted-continuity > summary").ClickAsync();
    await Expect(Page.Locator(".persisted-continuity pre")).ToContainTextAsync(marker);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task StartupDeduplicatesLegacyTimelineWithoutChangingReplayOrExport()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true });
    history.EnsureSuccessStatusCode();

    const string sessionId = "legacy-repeated-activity";
    var now = DateTimeOffset.UtcNow;
    var output = "First line — exact output\n" + new string('x', 20_000) + "\nLast line";
    ChatStreamEvent Thinking(string role, string text) => new("request", "reasoning.delta", now,
      null, null, null, null, null, null, null,
      ReasoningDelta: text, ContentBlockId: role + "-thinking", AuthorRole: role);
    ChatStreamEvent Read(string id) => new("request", "action.output", now,
      null, null, null, null, null, null, null,
      LocalAction: new LocalActionEvent(id, "read_file", "Read file", null, "completed", false, ResultOutput: output),
      AuthorRole: "worker");
    ChatStreamEvent[] Timeline(string answer) =>
    [
      Thinking("supervisor", "Inspect the file."),
      Read("first-read"),
      Thinking("worker", "Verify the result."),
      Read("second-read"),
      new("request", "response.delta", now, null, answer, null, null, null, null, null, AuthorRole: "worker"),
      new("request", "response.completed", now, null, null, null, null, null, null, null)
    ];
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
    var path = Path.Combine(_environment.DataDirectory, "workspaces", workspaceId, "sessions", sessionId + ".json");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
    {
      schemaVersion = 1,
      id = sessionId,
      workspaceId,
      title = "Repeated activity",
      createdAt = now,
      updatedAt = now,
      state = "completed",
      lastInteractionMode = "execute",
      executionReviews = Array.Empty<object>(),
      messages = new object[]
      {
        new { role = "user", content = "Inspect this file" },
        new { role = "assistant", content = "Inspected the file.", timeline = Timeline("Inspected the file.") },
        new { role = "user", content = "Confirm the result" },
        new { role = "assistant", content = "Confirmed the result.", timeline = Timeline("Confirmed the result.") }
      }
    }, options));
    var legacySize = new FileInfo(path).Length;

    async Task<JsonNode> ExportAsync()
    {
      using var response = await _environment.HttpClient.GetAsync($"api/sessions/{sessionId}/export");
      response.EnsureSuccessStatusCode();
      return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    var before = await ExportAsync();
    await _environment.RestartApplicationAsync();
    Assert.IsLessThan(legacySize / 2, new FileInfo(path).Length);
    var stored = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
    Assert.IsInstanceOfType<JsonArray>(stored["messages"]![1]!["timeline"]![0]);

    var after = await ExportAsync();
    Assert.IsTrue(JsonNode.DeepEquals(before["messages"], after["messages"]));
    Assert.AreEqual(output, after["messages"]![3]!["timeline"]![3]!["localAction"]!["resultOutput"]!.GetValue<string>());

    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync("element => element.open = true");
    await Page.Locator($".session-entry[data-session-id=\"{sessionId}\"] .session-entry-content").ClickAsync();
    var assistant = Page.Locator(".message.assistant").Last;
    await Expect(assistant.Locator(".assistant-reasoning-body")).ToHaveTextAsync(["Inspect the file.", "Verify the result."]);
    var reads = assistant.Locator(".work-action[data-action-id]");
    await Expect(reads).ToHaveCountAsync(2);
    await Expect(reads.First).ToHaveAttributeAsync("data-action-id", "first-read");
    await Expect(reads.Last).ToHaveAttributeAsync("data-action-id", "second-read");
    await reads.Last.Locator("summary").ClickAsync();
    await Expect(reads.Last.Locator(".work-action-preview")).ToContainTextAsync("First line — exact output");
    await Expect(assistant.Locator(".assistant-answer")).ToHaveTextAsync("Confirmed the result.");
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task LosslessTranscriptRestoresOriginalTimelineThroughSeeMoreAndSurvivesContinuation()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true }
    );
    history.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute create file");
    var originalWork = await Page.Locator(".message.assistant .assistant-work").InnerTextAsync();
    using var listed = await _environment.HttpClient.GetAsync("api/sessions");
    var sessionId = JsonNode.Parse(await listed.Content.ReadAsStringAsync())!["recent"]![0]!["id"]!.GetValue<string>();
    var directory = Path.Combine(_environment.DataDirectory, "workspaces", workspaceId, "sessions");
    var path = Path.Combine(directory, sessionId + ".json");
    var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
    var messages = saved["messages"]!.AsArray();
    var paddingEvent = new JsonObject
    {
      ["requestId"] = "transcript-padding",
      ["type"] = "fixture.diagnostic",
      ["timestamp"] = DateTimeOffset.UtcNow,
      ["message"] = new string('x', 10_485_760)
    };
    for (var index = 0; index < 10; index++)
    {
      messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"Retained user {index}" });
      messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = $"Retained answer {index}" });
    }
    messages[3]!["timeline"] = new JsonArray(
      new JsonObject
      {
        ["requestId"] = "retained-answer",
        ["type"] = "response.delta",
        ["timestamp"] = DateTimeOffset.UtcNow,
        ["delta"] = "Retained answer 0"
      },
      paddingEvent
    );
    await File.WriteAllTextAsync(path, saved.ToJsonString());
    await _environment.RestartApplicationAsync();
    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync("element => element.open = true");
    await Page.Locator($".session-entry[data-session-id=\"{sessionId}\"] .session-entry-content").ClickAsync();
    await Expect(Page.Locator(".see-more-history")).ToBeVisibleAsync();
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(10);
    await Expect(Page.Locator(".persisted-continuity")).ToHaveCountAsync(0);
    await Page.Locator(".see-more-history").ClickAsync();
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(11);
    await Expect(Page.Locator(".see-more-history")).ToHaveCountAsync(0);
    await Expect(Page.Locator(".message.assistant .assistant-work").First).ToHaveTextAsync(
      originalWork, new() { UseInnerText = true }
    );
    await Expect(Page.Locator(".message.assistant .activity").First).Not.ToHaveAttributeAsync("open", string.Empty);
    Assert.IsFalse(File.Exists(path), "The original transcript has one permanent compressed representation.");
    Assert.IsLessThan(10_485_760L, new FileInfo(path + ".gz").Length);
    Assert.HasCount(0, Directory.GetFiles(directory, $"{sessionId}.*.history.gz"));
    Assert.IsTrue(File.Exists(path + ".gz"));

    await Page.GetByRole(AriaRole.Button, new() { Name = "Chat", Exact = true }).ClickAsync();
    await SendMessageAsync("Continue with the preserved transcript.");
    await Page.Locator("#new-conversation").ClickAsync();
    await _environment.RestartApplicationAsync();
    using var reopened = await _environment.HttpClient.GetAsync($"api/sessions/{sessionId}?workspaceId={workspaceId}");
    reopened.EnsureSuccessStatusCode();
    var reopenedSession = JsonNode.Parse(await reopened.Content.ReadAsStringAsync())!;
    Assert.AreEqual(24, reopenedSession["messages"]!.AsArray().Count);
    Assert.AreEqual("execute create file", reopenedSession["messages"]![0]!["content"]!.GetValue<string>());
    using var older = await _environment.HttpClient.GetAsync($"api/sessions/{sessionId}/history?workspaceId={workspaceId}&before=2");
    older.EnsureSuccessStatusCode();
    var olderMessages = JsonNode.Parse(await older.Content.ReadAsStringAsync())!["messages"]!;
    Assert.IsGreaterThan(0, olderMessages[1]!["timeline"]!.AsArray().Count);
    using var export = await _environment.HttpClient.GetAsync($"api/sessions/{sessionId}/export");
    export.EnsureSuccessStatusCode();
    var exported = JsonNode.Parse(await export.Content.ReadAsStringAsync())!;
    Assert.IsNull(exported["transcriptId"]);
    Assert.AreEqual(24, exported["messages"]!.AsArray().Count);
    Assert.IsGreaterThan(0, exported["messages"]![1]!["timeline"]!.AsArray().Count);
    using var duplicate = await _environment.HttpClient.PostAsync($"api/sessions/{sessionId}/duplicate", null);
    duplicate.EnsureSuccessStatusCode();
    var duplicateSession = JsonNode.Parse(await duplicate.Content.ReadAsStringAsync())!["session"]!;
    var duplicateId = duplicateSession["id"]!.GetValue<string>();
    var expectedDuplicateMessages = exported["messages"]!.AsArray()
      .Count(message => !string.IsNullOrWhiteSpace(message!["content"]!.GetValue<string>()));
    Assert.AreEqual(expectedDuplicateMessages, duplicateSession["messages"]!.AsArray().Count);
    Assert.IsTrue(File.Exists(Path.Combine(directory, duplicateId + ".json.gz")));
    using var deleteDuplicate = await _environment.HttpClient.DeleteAsync($"api/sessions/{duplicateId}?confirmed=true");
    deleteDuplicate.EnsureSuccessStatusCode();
    Assert.HasCount(0, Directory.GetFiles(directory, $"{duplicateId}.*.history.gz"));

    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync("element => element.open = true");
    await Page.Locator($".session-entry[data-session-id=\"{sessionId}\"] .session-entry-content").ClickAsync();
    await Page.Locator(".see-more-history").ClickAsync();
    await Expect(Page.Locator(".see-more-history")).ToHaveCountAsync(0);
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(12);
    await Page.Locator(".message.user").First.GetByRole(
      AriaRole.Button, new() { Name = "Rollback", Exact = true }
    ).ClickAsync();
    await Expect(Page.Locator("#message-input")).ToHaveJSPropertyAsync("value", "execute create file");
    await Expect(Page.Locator("#message-input")).ToBeEnabledAsync();
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(0);
    await Page.GetByRole(AriaRole.Button, new() { Name = "Chat", Exact = true }).ClickAsync();
    await StartMessageAsync("Edited original request after loading earlier history.");
    await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(1);
    await Expect(Page.Locator(".message.assistant .activity")).ToHaveAttributeAsync(
      "data-terminal", "true", new() { Timeout = 20_000 }
    );
    await Expect(Page.Locator(".assistant-answer.error")).ToHaveCountAsync(0);
    using var edited = await _environment.HttpClient.GetAsync($"api/sessions/{sessionId}?workspaceId={workspaceId}");
    edited.EnsureSuccessStatusCode();
    var editedSession = JsonNode.Parse(await edited.Content.ReadAsStringAsync())!;
    Assert.AreEqual(2, editedSession["messages"]!.AsArray().Count);
    Assert.AreEqual("Edited original request after loading earlier history.", editedSession["messages"]![0]!["content"]!.GetValue<string>());
    Assert.HasCount(0, Directory.GetFiles(directory, $"{sessionId}.*.history.gz"));
    using var deleted = await _environment.HttpClient.DeleteAsync($"api/sessions/{sessionId}?confirmed=true");
    deleted.EnsureSuccessStatusCode();
    Assert.HasCount(0, Directory.GetFiles(directory, $"{sessionId}.*.history.gz"));
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task StartupAndInitialHistoryLoadLeaveCompactedTranscriptUnopened()
  {
    const string sessionId = "startup-metadata-lazy";
    const string marker = "lazy-transcript-content-marker";
    var workspaceId = await ActiveWorkspaceIdAsync();
    using (var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true }))
    {
      history.EnsureSuccessStatusCode();
    }

    var settings = JsonNode.Parse(await File.ReadAllTextAsync(_environment.SettingsPath))!.AsObject();
    settings["sessionHistory"]!["sessionCompactionThresholdBytes"] = 262_144;
    settings["sessionHistory"]!["sessionCompactionTargetBytes"] = 131_072;
    await File.WriteAllTextAsync(_environment.SettingsPath, settings.ToJsonString());

    var directory = Path.Combine(_environment.DataDirectory, "workspaces", workspaceId, "sessions");
    Directory.CreateDirectory(directory);
    var transcript = JsonSerializer.SerializeToUtf8Bytes(new[]
    {
      new { role = "user", content = marker + Convert.ToBase64String(
        System.Security.Cryptography.RandomNumberGenerator.GetBytes(400_000)) }
    });
    var transcriptId = Convert.ToHexStringLower(
      System.Security.Cryptography.SHA256.HashData(transcript));
    var transcriptPath = Path.Combine(directory, $"{sessionId}.{transcriptId}.history.gz");
    await using (var output = File.Create(transcriptPath))
    {
      await using var compressed = new GZipStream(output, CompressionLevel.Optimal);
      await compressed.WriteAsync(transcript);
    }
    Assert.IsGreaterThan(262_144, new FileInfo(transcriptPath).Length);

    var now = DateTimeOffset.UtcNow;
    var sessionPath = Path.Combine(directory, $"{sessionId}.json");
    var record = new JsonObject
    {
      ["schemaVersion"] = 1,
      ["id"] = sessionId,
      ["workspaceId"] = workspaceId,
      ["title"] = "Lazily loaded conversation",
      ["createdAt"] = now,
      ["updatedAt"] = now,
      ["archived"] = false,
      ["state"] = "completed",
      ["lastInteractionMode"] = "chat",
      ["selectedModel"] = "alpha:latest",
      ["messages"] = new JsonArray(new JsonObject
      {
        ["role"] = "assistant",
        ["content"] = "Retained context"
      }),
      ["executionReviews"] = new JsonArray(),
      ["interrupted"] = false,
      ["contextTruncated"] = true,
      ["artifactsTruncated"] = false,
      ["storageBytes"] = 0,
      ["transcriptId"] = transcriptId
    };
    await File.WriteAllTextAsync(sessionPath, record.ToJsonString());
    var previousWrite = DateTime.UtcNow.AddMinutes(-5);
    File.SetLastWriteTimeUtc(sessionPath, previousWrite);
    previousWrite = File.GetLastWriteTimeUtc(sessionPath);

    await _environment.RestartApplicationAsync();
    Assert.AreEqual(previousWrite, File.GetLastWriteTimeUtc(sessionPath));
    using (var listing = await _environment.HttpClient.GetAsync("api/sessions"))
    {
      listing.EnsureSuccessStatusCode();
      StringAssert.Contains(await listing.Content.ReadAsStringAsync(), sessionId);
    }
    using (var search = await _environment.HttpClient.PostAsJsonAsync(
      "api/sessions/search",
      new
      {
        query = (string?)null,
        allWorkspaces = true,
        archived = false,
        limit = 100
      }))
    {
      search.EnsureSuccessStatusCode();
      StringAssert.Contains(await search.Content.ReadAsStringAsync(), sessionId);
    }
    Assert.AreEqual(previousWrite, File.GetLastWriteTimeUtc(sessionPath));
    await Page.GotoAsync("/");
    await Expect(Page.Locator($"[data-session-id=\"{sessionId}\"]")).ToBeVisibleAsync();
    Assert.AreEqual(previousWrite, File.GetLastWriteTimeUtc(sessionPath));

    using var fullSearch = await _environment.HttpClient.PostAsJsonAsync(
      "api/sessions/search", new { query = marker, allWorkspaces = true, limit = 100 });
    fullSearch.EnsureSuccessStatusCode();
    StringAssert.Contains(await fullSearch.Content.ReadAsStringAsync(), sessionId);
  }

  [TestMethod]
  [DoNotParallelize]
  [Timeout(120_000, CooperativeCancellation = true)]
  public async Task SessionCompactionHandlesBoundariesLifecycleCorruptionContinuationAndRestart()
  {
    const int thresholdBytes = 10_485_760;
    const int targetBytes = 5_242_880;
    const string marker = "AGENTIC_ROUTER_PERSISTED_HISTORY_COMPACTION_V1";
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
    var sessionDirectory = Path.Combine(
      _environment.DataDirectory,
      "workspaces",
      workspaceId,
      "sessions"
    );
    Directory.CreateDirectory(
      sessionDirectory
    );
    var jsonOptions = new JsonSerializerOptions(
      JsonSerializerDefaults.Web
    )
    {
      WriteIndented = true
    };

    async Task<string> WriteSizedSessionAsync(
      string id,
      int bytes,
      string state
    )
    {
      var now = DateTimeOffset.UtcNow;
      var olderAssistant = new JsonObject
      {
        ["role"] = "assistant",
        ["content"] = string.Empty,
        ["turnId"] = $"turn-old-{id}",
        ["timeline"] = new JsonArray(
          new JsonObject
          {
            ["requestId"] = $"request-{id}",
            ["type"] = "action.completed",
            ["timestamp"] = now,
            ["message"] = "Validated the historical workspace change.",
            ["localAction"] = new JsonObject
            {
              ["actionId"] = $"action-{id}",
              ["tool"] = "write_file",
              ["summary"] = "Updated src/continuity.txt with the accepted decision.",
              ["state"] = "completed",
              ["requiresApproval"] = false,
              ["relativePaths"] = new JsonArray("src/continuity.txt")
            }
          }
        )
      };
      var root = new JsonObject
      {
        ["schemaVersion"] = 1,
        ["id"] = id,
        ["workspaceId"] = workspaceId,
        ["title"] = $"Compaction boundary {id}",
        ["createdAt"] = now,
        ["updatedAt"] = now,
        ["archived"] = false,
        ["state"] = state,
        ["lastInteractionMode"] = "chat",
        ["selectedModel"] = "alpha:latest",
        ["messages"] = new JsonArray(
          new JsonObject
          {
            ["role"] = "user",
            ["content"] = "Constraint: preserve the approved workspace boundary and do not discard unresolved work.",
            ["turnId"] = $"turn-old-{id}"
          },
          olderAssistant,
          new JsonObject
          {
            ["role"] = "user",
            ["content"] = $"Newest user history for {id} must remain exact.",
            ["turnId"] = $"turn-new-{id}"
          },
          new JsonObject
          {
            ["role"] = "assistant",
            ["content"] = $"Newest assistant history for {id} remains exact and unresolved item NEXT-{id} stays visible.",
            ["turnId"] = $"turn-new-{id}"
          }
        ),
        ["executionReviews"] = new JsonArray(),
        ["interrupted"] = false,
        ["contextTruncated"] = false,
        ["artifactsTruncated"] = false,
        ["storageBytes"] = 0,
        ["executionRollbacks"] = new JsonArray(),
        ["pinned"] = false,
        ["pinnedAt"] = null,
        ["sessionSummary"] = new JsonObject
        {
          ["content"] = new JsonObject
          {
            ["objective"] = "Preserve continuity after semantic compaction.",
            ["decisions"] = new JsonArray("Decision: retain the trusted workspace boundary."),
            ["filesChanged"] = new JsonArray("src/continuity.txt"),
            ["commandsAndValidation"] = new JsonArray("Validation passed before compaction."),
            ["unresolvedIssues"] = new JsonArray($"NEXT-{id}"),
            ["nextSuggestedStep"] = "Continue using the newest retained turn."
          },
          ["model"] = "manual",
          ["provider"] = "local",
          ["estimatedInputTokens"] = 0,
          ["createdAt"] = now,
          ["updatedAt"] = now,
          ["generated"] = false
        },
        ["preferredModelProfileId"] = null,
        ["lastApprovalPolicy"] = "ask",
        ["selectedHarness"] = "native",
        ["lastExecutionStrategy"] = "auto"
      };
      var prefix = "Decision: keep the accepted constraint.\n"
        + "Relevant fact: the previous operation completed successfully.\n"
        + "Important file change: src/continuity.txt was updated.\n"
        + $"Unresolved work: NEXT-{id}.\n";
      if (id == "compaction-above-v0913")
        root["messages"]!.AsArray().Insert(0, new JsonObject
        {
          ["role"] = "assistant",
          ["content"] = marker + "\nPreviously compacted continuity context:\n"
            + marker + "\nRequirements and constraints:\n- Keep legacy requirement A.\n"
            + "Decisions and relevant facts:\n- Retain accepted design.\n"
            + "Requirements and constraints:\n- Keep legacy requirement B.\n- Keep legacy requirement A.\n"
        });
      olderAssistant["content"] = prefix;
      var initial = root.ToJsonString(
        jsonOptions
      ) + "\n";
      var paddingLength = bytes - Encoding.UTF8.GetByteCount(
        initial
      );
      Assert.IsGreaterThan(
        0,
        paddingLength
      );
      olderAssistant["content"] = prefix + new string(
        'x',
        paddingLength
      );
      var json = root.ToJsonString(
        jsonOptions
      ) + "\n";
      Assert.AreEqual(
        bytes,
        Encoding.UTF8.GetByteCount(
          json
        )
      );
      var path = Path.Combine(
        sessionDirectory,
        $"{id}.json"
      );
      await File.WriteAllTextAsync(
        path,
        json,
        new UTF8Encoding(
          false
        )
      );
      return path;
    }

    var belowPath = await WriteSizedSessionAsync(
      "compaction-below-v0913",
      thresholdBytes - 1,
      "completed"
    );
    var exactPath = await WriteSizedSessionAsync(
      "compaction-exact-v0913",
      thresholdBytes,
      "completed"
    );
    var abovePath = await WriteSizedSessionAsync(
      "compaction-above-v0913",
      thresholdBytes + 1,
      "completed"
    );
    var lifecyclePath = await WriteSizedSessionAsync(
      "compaction-lifecycle-v0913",
      thresholdBytes - 2,
      "running"
    );
    var corruptPath = Path.Combine(
      sessionDirectory,
      "compaction-corrupt-v0913.json"
    );
    await File.WriteAllTextAsync(
      corruptPath,
      "{ this is not a valid session record",
      new UTF8Encoding(
        false
      )
    );
    var legacySettings = JsonNode.Parse(
      await File.ReadAllTextAsync(
        _environment.SettingsPath
      )
    )!.AsObject();
    var legacySessionHistory = legacySettings["sessionHistory"]!.AsObject();
    legacySessionHistory.Remove(
      "sessionCompactionThresholdBytes"
    );
    legacySessionHistory.Remove(
      "sessionCompactionTargetBytes"
    );
    legacySessionHistory["maxSessionBytes"] = 5_242_880;
    await File.WriteAllTextAsync(
      _environment.SettingsPath,
      legacySettings.ToJsonString(
        jsonOptions
      ),
      new UTF8Encoding(
        false
      )
    );

    await _environment.RestartApplicationAsync();
    Assert.IsLessThan(thresholdBytes, new FileInfo(belowPath).Length);
    var belowJson = await File.ReadAllTextAsync(belowPath);
    Assert.IsFalse(belowJson.Contains(marker, StringComparison.Ordinal));
    Assert.AreEqual(0, JsonNode.Parse(belowJson)!["contextProjectionTargetBytes"]?.GetValue<int>() ?? 0);
    using (
      var settingsResponse = await _environment.HttpClient.GetAsync(
        "api/settings"
      )
    )
    {
      settingsResponse.EnsureSuccessStatusCode();
      using var settingsDocument = JsonDocument.Parse(
        await settingsResponse.Content.ReadAsStringAsync()
      );
      var migratedHistory = settingsDocument.RootElement.GetProperty(
        "sessionHistory"
      );
      Assert.AreEqual(
        thresholdBytes,
        migratedHistory.GetProperty("sessionCompactionThresholdBytes").GetInt32()
      );
      Assert.AreEqual(
        targetBytes,
        migratedHistory.GetProperty("sessionCompactionTargetBytes").GetInt32()
      );
      Assert.IsFalse(
        migratedHistory.TryGetProperty(
          "maxSessionBytes",
          out _
        )
      );
    }
    foreach (var compactedPath in new[]
      {
        exactPath,
        abovePath,
        lifecyclePath
      })
    {
      Assert.IsFalse(File.Exists(compactedPath), "Only the lossless compressed representation should remain.");
      Assert.IsLessThanOrEqualTo(
        targetBytes,
        new FileInfo(
          compactedPath + ".gz"
        ).Length,
        compactedPath
      );
      using var restoredFile = File.OpenRead(compactedPath + ".gz");
      using var restoredStream = new GZipStream(restoredFile, CompressionMode.Decompress);
      using var reader = new StreamReader(restoredStream);
      var canonicalJson = await reader.ReadToEndAsync();
      var canonical = JsonNode.Parse(canonicalJson)!;
      Assert.IsGreaterThan(thresholdBytes / 2, canonical["messages"]!.AsArray()
        .Max(item => item!["content"]!.GetValue<string>().Length));
      Assert.IsTrue(canonicalJson.Contains("action.completed", StringComparison.Ordinal));
      using var projected = await _environment.HttpClient.GetAsync(
        $"api/sessions/{Path.GetFileNameWithoutExtension(compactedPath)}?workspaceId={workspaceId}");
      projected.EnsureSuccessStatusCode();
      var projectedSession = JsonNode.Parse(await projected.Content.ReadAsStringAsync())!;
      var compactedJson = projectedSession["contextMessages"]!.ToJsonString();
      var continuity = projectedSession["contextMessages"]![0]!["content"]!.GetValue<string>();
      Assert.HasCount(1, Regex.Matches(continuity, marker));
      if (compactedPath == abovePath)
      {
        Assert.HasCount(1, Regex.Matches(continuity, "Keep legacy requirement A\\."));
        StringAssert.Contains(continuity, "Keep legacy requirement B.");
      }
      StringAssert.Contains(
        compactedJson,
        marker
      );
      StringAssert.Contains(
        compactedJson,
        "Decision: retain the trusted workspace boundary."
      );
      StringAssert.Contains(
        compactedJson,
        "Constraint: preserve the approved workspace boundary"
      );
      StringAssert.Contains(
        compactedJson,
        "Relevant fact: the previous operation completed successfully."
      );
      StringAssert.Contains(
        compactedJson,
        "src/continuity.txt"
      );
      StringAssert.Contains(
        compactedJson,
        "NEXT-"
      );
      StringAssert.Contains(
        compactedJson,
        "Continue using the newest retained turn."
      );
    }
    using (
      var lifecycleResponse = await _environment.HttpClient.GetAsync(
        $"api/sessions/compaction-lifecycle-v0913?workspaceId={workspaceId}"
      )
    )
    {
      lifecycleResponse.EnsureSuccessStatusCode();
      using var lifecycleDocument = JsonDocument.Parse(
        await lifecycleResponse.Content.ReadAsStringAsync()
      );
      Assert.AreEqual(
        "interrupted",
        lifecycleDocument.RootElement.GetProperty("state").GetString()
      );
      Assert.IsTrue(
        lifecycleDocument.RootElement.GetProperty("interrupted").GetBoolean()
      );
    }
    using (
      var sessionsResponse = await _environment.HttpClient.GetAsync(
        "api/sessions"
      )
    )
    {
      sessionsResponse.EnsureSuccessStatusCode();
      var sessionsJson = await sessionsResponse.Content.ReadAsStringAsync();
      StringAssert.Contains(
        sessionsJson,
        "compaction-exact-v0913"
      );
      Assert.IsFalse(
        sessionsJson.Contains(
          "compaction-corrupt-v0913",
          StringComparison.Ordinal
        )
      );
    }
    StringAssert.Contains(
      _environment.ApiOutput,
      "Skipping invalid persisted session compaction-corrupt-v0913"
    );
    using (
      var liveWrite = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "compaction-live-write-v0913",
          messages = new object[]
          {
            new
            {
              role = "user",
              content = "Older live-write requirement: preserve the accepted decision.",
              turnId = "turn-old-live-write-v0913"
            },
            new
            {
              role = "assistant",
              content = "Decision: live writes compact semantically.\n"
                + new string('y', thresholdBytes),
              turnId = "turn-old-live-write-v0913"
            },
            new
            {
              role = "user",
              content = "Newest live-write user message remains exact.",
              turnId = "turn-new-live-write-v0913"
            },
            new
            {
              role = "assistant",
              content = "Newest live-write assistant message remains exact.",
              turnId = "turn-new-live-write-v0913"
            }
          },
          interactionMode = "chat",
          selectedModel = "alpha:latest",
          state = "completed"
        }
      )
    )
    {
      liveWrite.EnsureSuccessStatusCode();
    }
    var liveWritePath = Path.Combine(
      sessionDirectory,
      "compaction-live-write-v0913.json"
    );
    Assert.IsLessThanOrEqualTo(
      targetBytes,
      new FileInfo(
        liveWritePath + ".gz"
      ).Length
    );
    Assert.IsFalse(File.Exists(liveWritePath));
    using var liveWriteResponse = await _environment.HttpClient.GetAsync(
      $"api/sessions/compaction-live-write-v0913?workspaceId={workspaceId}");
    liveWriteResponse.EnsureSuccessStatusCode();
    var liveWriteJson = await liveWriteResponse.Content.ReadAsStringAsync();
    Assert.IsGreaterThan(thresholdBytes, JsonNode.Parse(liveWriteJson)!["messages"]![1]!["content"]!.GetValue<string>().Length);
    StringAssert.Contains(
      liveWriteJson,
      marker
    );
    StringAssert.Contains(
      liveWriteJson,
      "Newest live-write assistant message remains exact."
    );

    await Page.GotoAsync("/");
    await Page.Locator("#session-history").EvaluateAsync(
      "element => element.open = true"
    );
    var openResponse = Page.WaitForResponseAsync(response =>
      response.Url.EndsWith(
        "/api/sessions/compaction-exact-v0913/open",
        StringComparison.Ordinal
      ) && response.Request.Method == "POST"
    );
    await Page.Locator(
      "#recent-sessions [data-session-id=\"compaction-exact-v0913\"] .session-entry-content"
    ).ClickAsync();
    await openResponse;
    await Expect(Page.Locator("#new-conversation")).ToBeEnabledAsync();
    await Expect(Page.Locator(".message.user").Last).ToContainTextAsync(
      "Newest user history for compaction-exact-v0913 must remain exact."
    );
    await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync(
      "Newest assistant history for compaction-exact-v0913 remains exact"
    );
    await Expect(Page.Locator("#messages .workspace-note")).ToContainTextAsync(
      "Model context was compacted. The original conversation history is preserved."
    );
    await Expect(Page.Locator(".persisted-continuity")).ToHaveCountAsync(0);
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(2);
    await Expect(Page.Locator(".message.assistant").First).Not.ToContainTextAsync(marker);
    await Expect(Page.Locator(".execution-session-header:visible")).ToHaveCountAsync(0);
    await SendMessageAsync(
      "Continue after persisted history compaction."
    );
    using (
      var continuedResponse = await _environment.HttpClient.GetAsync(
        $"api/sessions/compaction-exact-v0913?workspaceId={workspaceId}"
      )
    )
    {
      continuedResponse.EnsureSuccessStatusCode();
      var continuedJson = await continuedResponse.Content.ReadAsStringAsync();
      StringAssert.Contains(
        continuedJson,
        marker
      );
      StringAssert.Contains(
        continuedJson,
        "Continue after persisted history compaction."
      );
      StringAssert.Contains(
        continuedJson,
        "Newest assistant history for compaction-exact-v0913 remains exact"
      );
    }

    await _environment.RestartApplicationAsync();
    using var restartedResponse = await _environment.HttpClient.GetAsync(
      $"api/sessions/compaction-exact-v0913?workspaceId={workspaceId}"
    );
    restartedResponse.EnsureSuccessStatusCode();
    var restartedJson = await restartedResponse.Content.ReadAsStringAsync();
    StringAssert.Contains(
      restartedJson,
      marker
    );
    StringAssert.Contains(
      restartedJson,
      "Continue after persisted history compaction."
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RestartMarksRunningPersistentExecutionInterrupted()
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
      Page.GetByRole(
        AriaRole.Button,
        new()
        {
          Name = "Approve",
          Exact = true
        }
      )
    ).ToBeVisibleAsync();

    await _environment.RestartApplicationAsync();
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#session-history"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Page.Locator(
      "#recent-sessions .session-entry .session-details-button"
    ).ClickAsync();
    await Expect(Page.Locator("#session-details-state")).ToContainTextAsync(
      "Interrupted"
    );
    await Page.Locator("#dismiss-session-details").ClickAsync();
    await Page.Locator(
      "#recent-sessions .session-entry .session-entry-content"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        ".message.assistant"
      ).Last
    ).ToContainTextAsync(
      "No pending process or approval was resumed"
    );
    Assert.IsFalse(
      File.Exists(
        Path.Combine(
          _environment.WorkspaceDirectory,
        "generated.txt"
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SessionExportAndDeletionPreserveWorkspaceFiles()
  {
    var marker = Path.Combine(
      _environment.WorkspaceDirectory,
      "keep-project-file.txt"
    );
    await File.WriteAllTextAsync(
      marker,
      "keep"
    );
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
      "Create an exportable local record."
    );
    using var sessions = await _environment.HttpClient.GetAsync(
      "api/sessions"
    );
    sessions.EnsureSuccessStatusCode();
    using var sessionsDocument = JsonDocument.Parse(
      await sessions.Content.ReadAsStringAsync()
    );
    var sessionId = sessionsDocument.RootElement.GetProperty(
      "recent"
    )[0].GetProperty(
      "id"
    ).GetString()!;
    using var export = await _environment.HttpClient.GetAsync(
      $"api/sessions/{sessionId}/export"
    );
    export.EnsureSuccessStatusCode();
    var json = await export.Content.ReadAsStringAsync();
    Assert.Contains(
      "\"schemaVersion\": 1",
      json
    );
    Assert.DoesNotContain(
      "approvalToken",
      json
    );
    Assert.DoesNotContain(
      "processId",
      json
    );
    using var deleted = await _environment.HttpClient.DeleteAsync(
      "api/sessions?confirmed=true"
    );
    deleted.EnsureSuccessStatusCode();
    Assert.IsTrue(
      File.Exists(
        marker
      )
    );
    using var profiles = await _environment.HttpClient.GetAsync(
      "api/workspaces"
    );
    profiles.EnsureSuccessStatusCode();
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ReviewAndUndoRemainEligibleAfterExplicitResume(bool historicalReviewOnly)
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
    var changedFile = Path.Combine(
      _environment.WorkspaceDirectory,
      "hello.txt"
    );
    Assert.IsTrue(
      File.Exists(
        changedFile
      )
    );

    using (
      var legacySettings = await _environment.PutSettingsAsync(
        _environment.BaselineSettings with
        {
          TrustedWorkspacePath = null
        }
      )
    )
    {
      legacySettings.EnsureSuccessStatusCode();
    }

    var sessions = await _environment.HttpClient.GetFromJsonAsync<JsonObject>("api/sessions");
    var sessionId = sessions!["recent"]![0]!["id"]!.GetValue<string>();
    await _environment.RestartApplicationAsync(async () =>
    {
      if (historicalReviewOnly)
      {
        var path = Path.Combine(_environment.DataDirectory, "workspaces", activeId, "sessions", sessionId + ".json");
        var stored = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        stored["executionRollbacks"] = new JsonArray();
        foreach (var message in stored["messages"]!.AsArray())
        {
          message!["timeline"] = new JsonArray();
        }
        await File.WriteAllTextAsync(path, stored.ToJsonString());
      }
    });
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#session-history"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Page.Locator(
      "#recent-sessions .session-entry"
    ).Locator(".session-entry-content").ClickAsync();
    await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Review completed changes", Exact = true }))
      .ToHaveCountAsync(0);
    await Page.Locator("#git-card").ClickAsync();
    await Page.Locator("#git-open-review").ClickAsync();
    await Expect(
      Page.Locator(
        "#change-review-body"
      )
    ).ToContainTextAsync(
      "hello.txt"
    );
    if (historicalReviewOnly)
    {
      await Expect(Page.Locator("#undo-execution")).ToBeDisabledAsync();
      Assert.IsTrue(File.Exists(changedFile));
      return;
    }
    await Expect(
      Page.Locator(
        "#undo-execution"
      )
    ).ToBeEnabledAsync();
    await Page.Locator(
      "#undo-execution"
    ).ClickAsync();
    await ConfirmAppModalAsync();
    await Expect(
      Page.Locator(
        "#undo-status"
      )
    ).ToContainTextAsync(
      "undone"
    );
    Assert.IsFalse(
      File.Exists(
        changedFile
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task OpeningHistoryKeepsLatestChangingSessionUndoPrecedence()
  {
    var workspaceId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history", new { enabled = true }
    );
    history.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("command-r:latest");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("execute create file");

    var sessions = await _environment.HttpClient.GetFromJsonAsync<JsonObject>("api/sessions");
    var sessionId = sessions!["recent"]![0]!["id"]!.GetValue<string>();
    var directory = Path.Combine(_environment.DataDirectory, "workspaces", workspaceId, "sessions");
    var saved = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, sessionId + ".json")))!;
    Assert.IsGreaterThan(0, saved["executionRollbacks"]!.AsArray().Count);

    var newerId = Guid.NewGuid().ToString("N");
    var newer = saved.DeepClone();
    newer["id"] = newerId;
    newer["updatedAt"] = DateTimeOffset.UtcNow.AddMinutes(1);
    newer["executionRollbacks"] = new JsonArray();
    var newerPath = Path.Combine(directory, newerId + ".json");
    await File.WriteAllTextAsync(newerPath, newer.ToJsonString());

    async Task<bool> OpenAndCheckUndoAsync()
    {
      using var opened = await _environment.HttpClient.PostAsJsonAsync(
        $"api/sessions/{sessionId}/open", new { browserSessionId = Guid.NewGuid().ToString("N") }
      );
      opened.EnsureSuccessStatusCode();
      var view = JsonNode.Parse(await opened.Content.ReadAsStringAsync())!;
      return view["executionReviews"]!.AsArray().Any(
        review => review!["summary"]!["undoAvailable"]!.GetValue<bool>()
      );
    }

    Assert.IsTrue(await OpenAndCheckUndoAsync(),
      "A newer conversation without file changes must not take undo precedence.");
    newer.AsObject().Remove("executionRollbacks");
    newer["ExecutionRollbacks"] = saved["executionRollbacks"]!.DeepClone();
    await File.WriteAllTextAsync(newerPath, newer.ToJsonString());
    Assert.IsFalse(await OpenAndCheckUndoAsync(),
      "A newer changing conversation must take undo precedence.");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RetentionRemovesOldestUnpinnedSessionAndProtectsPinnedSessions()
  {
    using var settingsResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        SessionHistory = new TestSessionHistorySettings
        {
          MaxSessionsPerWorkspace = 1
        }
      }
    );
    settingsResponse.EnsureSuccessStatusCode();
    var activeId = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{activeId}/history",
      new
      {
        enabled = true
      }
    );
    history.EnsureSuccessStatusCode();
    foreach (var item in new[]
    {
      new
      {
        Id = "retention-first-v098",
        Message = "First retained conversation."
      },
      new
      {
        Id = "retention-second-v098",
        Message = "Second conversation beyond the retention limit."
      }
    })
    {
      using var saved = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = item.Id,
          messages = new[]
          {
            new
            {
              role = "user",
              content = item.Message
            }
          },
          interactionMode = "chat",
          selectedModel = "alpha:latest",
          state = "completed"
        }
      );
      saved.EnsureSuccessStatusCode();
    }
    using var sessions = await _environment.HttpClient.GetAsync(
      "api/sessions"
    );
    sessions.EnsureSuccessStatusCode();
    using var document = JsonDocument.Parse(
      await sessions.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      1,
      document.RootElement.GetProperty(
        "recent"
      ).GetArrayLength()
    );
    Assert.AreEqual(
      "Second conversation beyond the retention limit.",
      document.RootElement.GetProperty(
        "recent"
      )[0].GetProperty(
        "title"
      ).GetString()
    );

    var retainedId = document.RootElement.GetProperty(
      "recent"
    )[0].GetProperty(
      "id"
    ).GetString()!;
    using (
      var pinned = await _environment.HttpClient.PutAsJsonAsync(
        $"api/sessions/{retainedId}/pin",
        new
        {
          pinned = true
        }
      )
    )
    {
      pinned.EnsureSuccessStatusCode();
    }
    using var blocked = await _environment.HttpClient.PutAsJsonAsync(
      "api/sessions/current",
      new
      {
        sessionId = "pinned-retention-blocked",
        messages = new[]
        {
          new
          {
            role = "user",
            content = "Pinned sessions require an explicit deletion."
          }
        },
        interactionMode = "chat",
        selectedModel = "alpha:latest",
        state = "completed"
      }
    );
    Assert.AreEqual(
      HttpStatusCode.BadRequest,
      blocked.StatusCode
    );
    StringAssert.Contains(
      await blocked.Content.ReadAsStringAsync(),
      "history-retention-limit-reached"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ConversationSearchAndPinnedHistoryUseOnlySafeLocalFields()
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
    using (
      var saved = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "searchable-v098",
          messages = new[]
          {
            new
            {
              role = "user",
              content = "Investigate the cobalt indexing contract."
            },
            new
            {
              role = "assistant",
              content = "The visible cobalt result is ready."
            }
          },
          interactionMode = "chat",
          selectedModel = "command-r:latest",
          state = "completed"
        }
      )
    )
    {
      saved.EnsureSuccessStatusCode();
    }

    using (
      var pinned = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/searchable-v098/pin",
        new
        {
          pinned = true
        }
      )
    )
    {
      pinned.EnsureSuccessStatusCode();
    }
    using var search = await _environment.HttpClient.PostAsJsonAsync(
      "api/sessions/search",
      new
      {
        query = "cobalt",
        allWorkspaces = false,
        provider = "ollama-local",
        model = "command-r:latest",
        pinned = true,
        from = DateTimeOffset.UtcNow.AddMinutes(
          -5
        ),
        to = DateTimeOffset.UtcNow.AddMinutes(
          5
        ),
        limit = 10
      }
    );
    search.EnsureSuccessStatusCode();
    using var searchDocument = JsonDocument.Parse(
      await search.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "active-workspace",
      searchDocument.RootElement.GetProperty(
        "workspaceScope"
      ).GetString()
    );
    Assert.AreEqual(
      1,
      searchDocument.RootElement.GetProperty(
        "results"
      ).GetArrayLength()
    );
    var result = searchDocument.RootElement.GetProperty(
      "results"
    )[0];
    Assert.AreEqual(
      "searchable-v098",
      result.GetProperty(
        "id"
      ).GetString()
    );
    Assert.IsTrue(
      result.GetProperty(
        "snippet"
      ).GetString()!.Contains(
        "cobalt",
        StringComparison.OrdinalIgnoreCase
      )
    );
    Assert.IsGreaterThan(
      0,
      result.GetProperty(
        "highlights"
      ).GetArrayLength()
    );
    using var titleSearch = await _environment.HttpClient.PostAsJsonAsync(
      "api/sessions/search",
      new
      {
        query = "Investigate the cobalt",
        limit = 10
      }
    );
    titleSearch.EnsureSuccessStatusCode();
    using var titleDocument = JsonDocument.Parse(
      await titleSearch.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "title",
      titleDocument.RootElement.GetProperty(
        "results"
      )[0].GetProperty(
        "matchField"
      ).GetString()
    );

    using var noHiddenMatch = await _environment.HttpClient.PostAsJsonAsync(
      "api/sessions/search",
      new
      {
        query = "approvalToken",
        allWorkspaces = true,
        limit = 10
      }
    );
    noHiddenMatch.EnsureSuccessStatusCode();
    using var noHiddenDocument = JsonDocument.Parse(
      await noHiddenMatch.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      0,
      noHiddenDocument.RootElement.GetProperty(
        "results"
      ).GetArrayLength()
    );

    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#session-history"
    ).EvaluateAsync(
      "element => element.open = true"
    );
    await Expect(
      Page.Locator(
        "#pinned-sessions .session-entry"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      Page.Locator(
        "#pinned-sessions"
      )
    ).ToContainTextAsync(
      "Investigate the cobalt indexing contract."
    );
    await Page.Locator(
      "#open-session-search"
    ).ClickAsync();
    await Page.Locator(
      "#session-search-query"
    ).FillAsync(
      "cobalt"
    );
    await Page.Locator(
      "#run-session-search"
    ).ClickAsync();
    await Expect(
      Page.Locator(
        "#session-search-results"
      )
    ).ToContainTextAsync(
      "cobalt"
    );
    using (
      var unpinned = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/searchable-v098/pin",
        new
        {
          pinned = false
        }
      )
    )
    {
      unpinned.EnsureSuccessStatusCode();
    }
    using var afterUnpin = await _environment.HttpClient.GetAsync(
      "api/sessions"
    );
    afterUnpin.EnsureSuccessStatusCode();
    using var afterUnpinDocument = JsonDocument.Parse(
      await afterUnpin.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      0,
      afterUnpinDocument.RootElement.GetProperty(
        "pinned"
      ).GetArrayLength()
    );
    Assert.AreEqual(
      "searchable-v098",
      afterUnpinDocument.RootElement.GetProperty(
        "recent"
      )[0].GetProperty(
        "id"
      ).GetString()
    );

    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    await Assert.ThrowsExactlyAsync<TaskCanceledException>(
      () => _environment.HttpClient.PostAsJsonAsync(
        "api/sessions/search",
        new
        {
          query = "cobalt",
          allWorkspaces = true,
          limit = 100
        },
        cancellation.Token
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ConversationSearchFindsChangedFilesAndValidationFacts()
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
    using (
      var profile = await _environment.HttpClient.PutAsJsonAsync(
        "api/workspace/validation-profile",
        new
        {
          name = "Searchable validation",
          source = "user",
          steps = new[]
          {
            new
            {
              id = "version",
              label = "Searchable dotnet version",
              executable = "dotnet",
              arguments = new[]
              {
                "--version"
              },
              workingDirectory = ".",
              timeoutSeconds = 30,
              required = true
            }
          }
        }
      )
    )
    {
      profile.EnsureSuccessStatusCode();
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
      "execute create file validate"
    );

    using var search = await _environment.HttpClient.PostAsJsonAsync(
      "api/sessions/search",
      new
      {
        query = "hello.txt",
        fileChanged = "hello.txt",
        validationResult = "passed",
        limit = 10
      }
    );
    search.EnsureSuccessStatusCode();
    using var document = JsonDocument.Parse(
      await search.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      1,
      document.RootElement.GetProperty(
        "results"
      ).GetArrayLength()
    );
    Assert.AreEqual(
      "file-changed",
      document.RootElement.GetProperty(
        "results"
      )[0].GetProperty(
        "matchField"
      ).GetString()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SessionSummaryDuplicateAndMarkdownExportAreExplicitAndBounded()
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
    const string secret = "gsk_fake_secret_v098";
    using (
      var saved = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "summary-source-v098",
          messages = new[]
          {
            new
            {
              role = "user",
              content = $"Document the bounded result. Authorization: Bearer {secret}"
            },
            new
            {
              role = "assistant",
              content = "The tested conversation outcome is visible."
            }
          },
          interactionMode = "execute",
          selectedModel = "command-r:latest",
          state = "completed"
        }
      )
    )
    {
      saved.EnsureSuccessStatusCode();
    }
    var requestsBeforeEstimate = _environment.FakeOllama.AllRequests.Count;
    using var estimate = await _environment.HttpClient.GetAsync(
      "api/sessions/summary-source-v098/summary/estimate?model=command-r%3Alatest"
    );
    estimate.EnsureSuccessStatusCode();
    using var estimateDocument = JsonDocument.Parse(
      await estimate.Content.ReadAsStringAsync()
    );
    Assert.IsTrue(
      estimateDocument.RootElement.GetProperty(
        "permissionRequired"
      ).GetBoolean()
    );
    Assert.HasCount(
      requestsBeforeEstimate,
      _environment.FakeOllama.AllRequests);

    using var denied = await _environment.HttpClient.PostAsJsonAsync(
      "api/sessions/summary-source-v098/summary",
      new
      {
        model = "command-r:latest",
        confirmed = false,
        providerPermissionGranted = false
      }
    );
    Assert.AreEqual(
      HttpStatusCode.BadRequest,
      denied.StatusCode
    );
    Assert.HasCount(
      requestsBeforeEstimate,
      _environment.FakeOllama.AllRequests);

    using var generated = await _environment.HttpClient.PostAsJsonAsync(
      "api/sessions/summary-source-v098/summary",
      new
      {
        model = "command-r:latest",
        confirmed = true,
        providerPermissionGranted = true
      }
    );
    generated.EnsureSuccessStatusCode();
    using var generatedDocument = JsonDocument.Parse(
      await generated.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "Preserve the tested conversation outcome.",
      generatedDocument.RootElement.GetProperty(
        "content"
      ).GetProperty(
        "objective"
      ).GetString()
    );
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
        request => request.Messages.Any(
          message => message.Content.Contains(
            "SESSION_SUMMARY_V1",
            StringComparison.Ordinal
          )
        )
      )
    );

    using var edited = await _environment.HttpClient.PutAsJsonAsync(
      "api/sessions/summary-source-v098/summary",
      new
      {
        content = new
        {
          objective = "Keep the manually reviewed result.",
          decisions = new[]
          {
            "Retain only visible facts."
          },
          filesChanged = Array.Empty<string>(),
          commandsAndValidation = new[]
          {
            "Deterministic fake-provider test passed."
          },
          unresolvedIssues = Array.Empty<string>(),
          nextSuggestedStep = "Review the duplicate."
        }
      }
    );
    edited.EnsureSuccessStatusCode();

    using var duplicate = await _environment.HttpClient.PostAsync(
      "api/sessions/summary-source-v098/duplicate",
      null
    );
    duplicate.EnsureSuccessStatusCode();
    using var duplicateDocument = JsonDocument.Parse(
      await duplicate.Content.ReadAsStringAsync()
    );
    var duplicateSession = duplicateDocument.RootElement.GetProperty(
      "session"
    );
    Assert.AreEqual(
      "completed",
      duplicateSession.GetProperty(
        "state"
      ).GetString()
    );
    Assert.AreEqual(
      "chat",
      duplicateSession.GetProperty(
        "lastInteractionMode"
      ).GetString()
    );
    Assert.AreEqual(
      JsonValueKind.Null,
      duplicateSession.GetProperty(
        "selectedModel"
      ).ValueKind
    );
    Assert.AreEqual(
      0,
      duplicateSession.GetProperty(
        "executionReviews"
      ).GetArrayLength()
    );
    Assert.IsFalse(
      duplicateSession.GetProperty(
        "pinned"
      ).GetBoolean()
    );
    Assert.AreEqual(
      "Keep the manually reviewed result.",
      duplicateSession.GetProperty(
        "sessionSummary"
      ).GetProperty(
        "content"
      ).GetProperty(
        "objective"
      ).GetString()
    );

    using var markdownResponse = await _environment.HttpClient.GetAsync(
      "api/sessions/summary-source-v098/export/markdown"
        + "?includeSummary=true&includeModelMetadata=true"
    );
    markdownResponse.EnsureSuccessStatusCode();
    var markdown = await markdownResponse.Content.ReadAsStringAsync();
    StringAssert.Contains(
      markdown,
      "## Session summary"
    );
    StringAssert.Contains(
      markdown,
      "## Conversation"
    );
    StringAssert.Contains(
      markdown,
      "[secret redacted]"
    );
    Assert.DoesNotContain(
      secret,
      markdown
    );
    Assert.DoesNotContain(
      "approvalToken",
      markdown
    );
    Assert.DoesNotContain(
      _environment.WorkspaceDirectory,
      markdown
    );

    using var deleted = await _environment.HttpClient.DeleteAsync(
      "api/sessions/summary-source-v098/summary"
    );
    Assert.AreEqual(
      HttpStatusCode.NoContent,
      deleted.StatusCode
    );
    using var missing = await _environment.HttpClient.GetAsync(
      "api/sessions/summary-source-v098/summary"
    );
    missing.EnsureSuccessStatusCode();
    Assert.AreEqual(
      string.Empty,
      await missing.Content.ReadAsStringAsync()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ContextIndicatorWaitsForPayloadThenMovesFromEstimateToExact()
  {
    using var settingsResponse = await _environment.PutSettingsAsync(
      _environment.BaselineSettings with
      {
        Context = new TestContextSettings
        {
          MaxConversationMessages = 2
        }
      }
    );
    settingsResponse.EnsureSuccessStatusCode();
    await Page.GotoAsync(
      "/"
    );
    await Page.Locator(
      "#message-input"
    ).FillAsync(
      "Estimate this request."
    );
    await Expect(
      Page.Locator(
        "#context-usage-summary"
      )
    ).ToContainTextAsync(
      "calculated when sending"
    );

    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "Return exact provider usage after trimming.",
        model = "alpha:latest",
        history = new[]
        {
          new
          {
            role = "user",
            content = "Old visible user message."
          },
          new
          {
            role = "assistant",
            content = "Old visible assistant message."
          },
          new
          {
            role = "user",
            content = "Recent visible user message."
          },
          new
          {
            role = "assistant",
            content = "Recent visible assistant message."
          }
        },
        interactionMode = "chat",
        approvalPolicy = "ask",
        browserSessionId = "browser-context-v098",
        conversationSessionId = (string?)null,
        webSearchEnabled = false
      }
    );
    response.EnsureSuccessStatusCode();
    var stream = await response.Content.ReadAsStringAsync();
    var events = stream.Split(
      '\n',
      StringSplitOptions.RemoveEmptyEntries
    ).Where(
      line => line.StartsWith(
        "data: ",
        StringComparison.Ordinal
      )
    ).Select(
      line => JsonNode.Parse(
        line[6..]
      )!.AsObject()
    ).ToArray();
    var estimated = events.First(
      item => item["type"]!.GetValue<string>() == "context.usage"
    )["contextUsage"]!.AsObject();
    Assert.AreEqual(
      "estimated",
      estimated["accuracy"]!.GetValue<string>()
    );
    Assert.IsTrue(
      estimated["trimmed"]!.GetValue<bool>()
    );
    Assert.AreEqual(
      5,
      estimated["visibleMessages"]!.GetValue<int>()
    );
    Assert.AreEqual(
      3,
      estimated["includedMessages"]!.GetValue<int>()
    );
    Assert.AreEqual(
      2,
      estimated["omittedMessages"]!.GetValue<int>()
    );
    var completed = events.Last(
      item => item["type"]!.GetValue<string>() == "response.completed"
    )["contextUsage"]!.AsObject();
    Assert.AreEqual(
      "exact",
      completed["accuracy"]!.GetValue<string>()
    );
    Assert.AreEqual(
      120L,
      completed["inputTokens"]!.GetValue<long>()
    );
    Assert.AreEqual(
      4_096,
      completed["reservedResponseTokens"]!.GetValue<int>()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task FullBackupUsesHashesAndIncludesConversationsOnlyWhenSelected()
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
    using (
      var saved = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/current",
        new
        {
          sessionId = "backup-session-v099",
          messages = new[]
          {
            new
            {
              role = "user",
              content = "Conversation selected for local recovery."
            },
            new
            {
              role = "assistant",
              content = "Visible recovery fact."
            }
          },
          interactionMode = "chat",
          selectedModel = "alpha:latest",
          state = "completed"
        }
      )
    )
    {
      saved.EnsureSuccessStatusCode();
    }
    using (
      var summary = await _environment.HttpClient.PutAsJsonAsync(
        "api/sessions/backup-session-v099/summary",
        new
        {
          content = new
          {
            objective = "Recover the selected conversation.",
            decisions = Array.Empty<string>(),
            filesChanged = Array.Empty<string>(),
            commandsAndValidation = Array.Empty<string>(),
            unresolvedIssues = Array.Empty<string>(),
            nextSuggestedStep = "Inspect the manifest."
          }
        }
      )
    )
    {
      summary.EnsureSuccessStatusCode();
    }
    var secretDirectory = Path.Combine(
      _environment.DataDirectory,
      "secrets"
    );
    Directory.CreateDirectory(
      secretDirectory
    );
    const string secret = "gsk_never_export_this_v099";
    await File.WriteAllTextAsync(
      Path.Combine(
        secretDirectory,
        "test.protected"
      ),
      secret
    );

    using var baseBackup = await _environment.HttpClient.PostAsJsonAsync(
      "api/recovery/backup",
      new
      {
        includeConversations = false,
        includeSessionSummaries = false,
        includeUsageHistory = false,
        includeReviewData = false
      }
    );
    baseBackup.EnsureSuccessStatusCode();
    var baseBytes = await baseBackup.Content.ReadAsByteArrayAsync();
    using (
      var archive = new ZipArchive(
        new MemoryStream(
          baseBytes
        ),
        ZipArchiveMode.Read
      )
    )
    {
      Assert.IsNull(
        archive.Entries.FirstOrDefault(
          entry => entry.FullName.Contains(
            "sessions/",
            StringComparison.Ordinal
          )
        )
      );
      Assert.IsNotNull(
        archive.GetEntry(
          "data/catalog/pricing-catalog.json"
        )
      );
    }
    Assert.DoesNotContain(
      secret,
      Encoding.UTF8.GetString(
        baseBytes
      )
    );

    using var completeBackup = await _environment.HttpClient.PostAsJsonAsync(
      "api/recovery/backup",
      new
      {
        includeConversations = true,
        includeSessionSummaries = true,
        includeUsageHistory = false,
        includeReviewData = false
      }
    );
    completeBackup.EnsureSuccessStatusCode();
    var completeBytes = await completeBackup.Content.ReadAsByteArrayAsync();
    using var completeArchive = new ZipArchive(
      new MemoryStream(
        completeBytes
      ),
      ZipArchiveMode.Read
    );
    var manifestEntry = completeArchive.GetEntry(
      "manifest.json"
    );
    Assert.IsNotNull(
      manifestEntry
    );
    using var manifestDocument = JsonDocument.Parse(
      manifestEntry.Open()
    );
    var entries = manifestDocument.RootElement.GetProperty(
      "entries"
    ).EnumerateArray().ToArray();
    var sessionEntry = entries.Single(
      entry => entry.GetProperty(
        "path"
      ).GetString()!.EndsWith(
        "/backup-session-v099.json",
        StringComparison.Ordinal
      )
    );
    var sessionArchiveEntry = completeArchive.GetEntry(
      $"data/{sessionEntry.GetProperty("path").GetString()}"
    )!;
    using var sessionBuffer = new MemoryStream();
    await sessionArchiveEntry.Open().CopyToAsync(
      sessionBuffer
    );
    Assert.AreEqual(
      sessionEntry.GetProperty(
        "sha256"
      ).GetString(),
      Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(
          sessionBuffer.ToArray()
        )
      ).ToLowerInvariant()
    );
    StringAssert.Contains(
      Encoding.UTF8.GetString(
        sessionBuffer.ToArray()
      ),
      "sessionSummary"
    );

    using var inspected = await _environment.HttpClient.PostAsJsonAsync(
      "api/recovery/backup/inspect",
      new
      {
        archiveBase64 = Convert.ToBase64String(
          completeBytes
        )
      }
    );
    inspected.EnsureSuccessStatusCode();
    using var inspection = JsonDocument.Parse(
      await inspected.Content.ReadAsStringAsync()
    );
    Assert.IsTrue(
      inspection.RootElement.GetProperty(
        "hashesValid"
      ).GetBoolean()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task BackupRejectsCorruptionAndSelectiveRestoreCreatesCurrentDataBackup()
  {
    using var created = await _environment.HttpClient.PostAsJsonAsync(
      "api/recovery/backup",
      new
      {
        includeConversations = false,
        includeSessionSummaries = false,
        includeUsageHistory = false,
        includeReviewData = false
      }
    );
    created.EnsureSuccessStatusCode();
    var archive = await created.Content.ReadAsByteArrayAsync();
    var corrupted = archive.ToArray();
    corrupted[corrupted.Length / 2] ^= 0x5A;
    using var rejected = await _environment.HttpClient.PostAsJsonAsync(
      "api/recovery/backup/inspect",
      new
      {
        archiveBase64 = Convert.ToBase64String(
          corrupted
        )
      }
    );
    Assert.AreEqual(
      HttpStatusCode.BadRequest,
      rejected.StatusCode
    );

    var changed = _environment.BaselineSettings with
    {
      DefaultModel = "docs:latest"
    };
    using (
      var saved = await _environment.PutSettingsAsync(
        changed
      )
    )
    {
      saved.EnsureSuccessStatusCode();
    }
    await using (
      var workspaceLock = new FileStream(
        Path.Combine(
          _environment.DataDirectory,
          "workspaces.json"
        ),
        FileMode.Open,
        FileAccess.Read,
        FileShare.None
      )
    )
    {
      using var failedRestore = await _environment.HttpClient.PostAsJsonAsync(
        "api/recovery/backup/restore",
        new
        {
          archiveBase64 = Convert.ToBase64String(
            archive
          ),
          categories = new[]
          {
            "settings",
            "workspaces"
          },
          confirmed = true
        }
      );
      Assert.AreEqual(
        HttpStatusCode.BadRequest,
        failedRestore.StatusCode
      );
    }
    using (
      var afterRollback = await _environment.HttpClient.GetAsync(
        "api/settings"
      )
    )
    {
      afterRollback.EnsureSuccessStatusCode();
      using var afterRollbackDocument = JsonDocument.Parse(
        await afterRollback.Content.ReadAsStringAsync()
      );
      Assert.AreEqual(
        "docs:latest",
        afterRollbackDocument.RootElement.GetProperty(
          "defaultModel"
        ).GetString()
      );
    }
    using var restored = await _environment.HttpClient.PostAsJsonAsync(
      "api/recovery/backup/restore",
      new
      {
        archiveBase64 = Convert.ToBase64String(
          archive
        ),
        categories = new[]
        {
          "settings"
        },
        confirmed = true
      }
    );
    restored.EnsureSuccessStatusCode();
    using var restoreDocument = JsonDocument.Parse(
      await restored.Content.ReadAsStringAsync()
    );
    var currentBackup = restoreDocument.RootElement.GetProperty(
      "currentDataBackup"
    ).GetString()!;
    Assert.IsTrue(
      File.Exists(
        Path.Combine(
          _environment.DataDirectory,
          currentBackup.Replace(
            '/',
            Path.DirectorySeparatorChar
          )
        )
      )
    );
    using var settings = await _environment.HttpClient.GetAsync(
      "api/settings"
    );
    settings.EnsureSuccessStatusCode();
    using var settingsDocument = JsonDocument.Parse(
      await settings.Content.ReadAsStringAsync()
    );
    Assert.AreEqual(
      "alpha:latest",
      settingsDocument.RootElement.GetProperty(
        "defaultModel"
      ).GetString()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task MigrationBacksUpLegacyStoreAndFailureStartsSafeMode()
  {
    var settingsNode = JsonNode.Parse(
      await File.ReadAllTextAsync(
        _environment.SettingsPath
      )
    )!.AsObject();
    settingsNode.Remove(
      "schemaVersion"
    );
    await _environment.RestartApplicationAsync(
      () => File.WriteAllTextAsync(
        _environment.SettingsPath,
        settingsNode.ToJsonString(
          TestJson.Options
        )
      )
    );
    var migratedNode = JsonNode.Parse(
      await File.ReadAllTextAsync(
        _environment.SettingsPath
      )
    )!.AsObject();
    Assert.AreEqual(
      1,
      migratedNode["schemaVersion"]!.GetValue<int>()
    );
    Assert.IsTrue(
      Directory.EnumerateFiles(
        Path.Combine(
          _environment.DataDirectory,
          "migration-backups"
        ),
        "settings.json",
        SearchOption.AllDirectories
      ).Any()
    );

    migratedNode["schemaVersion"] = 99;
    try
    {
      await _environment.RestartApplicationAsync(
        () => File.WriteAllTextAsync(
          _environment.SettingsPath,
          migratedNode.ToJsonString(
            TestJson.Options
          )
        )
      );
      using var status = await _environment.HttpClient.GetAsync(
        "api/recovery/status"
      );
      status.EnsureSuccessStatusCode();
      using var statusDocument = JsonDocument.Parse(
        await status.Content.ReadAsStringAsync()
      );
      Assert.IsTrue(
        statusDocument.RootElement.GetProperty(
          "safeMode"
        ).GetBoolean()
      );
      Assert.IsTrue(
        statusDocument.RootElement.GetProperty(
          "executeDisabled"
        ).GetBoolean()
      );
      using var blocked = await _environment.HttpClient.PutAsJsonAsync(
        "api/settings",
        _environment.BaselineSettings
      );
      Assert.AreEqual(
        HttpStatusCode.Locked,
        blocked.StatusCode
      );
      using var cloudBlocked = await _environment.HttpClient.PostAsync(
        "api/cloud-providers/groq/test",
        null
      );
      Assert.AreEqual(
        HttpStatusCode.Locked,
        cloudBlocked.StatusCode
      );
      using var safeBackup = await _environment.HttpClient.PostAsJsonAsync(
        "api/recovery/backup",
        new
        {
          includeConversations = false,
          includeSessionSummaries = false,
          includeUsageHistory = false,
          includeReviewData = false
        }
      );
      safeBackup.EnsureSuccessStatusCode();
      Assert.IsGreaterThan(
        0,
        (
          await safeBackup.Content.ReadAsByteArrayAsync()
        ).Length
      );
      var preservedFailure = JsonNode.Parse(
        await File.ReadAllTextAsync(
          _environment.SettingsPath
        )
      )!.AsObject();
      Assert.AreEqual(
        99,
        preservedFailure["schemaVersion"]!.GetValue<int>()
      );
      Assert.IsEmpty(
        _environment.FakeOllama.Requests);
      await Page.GotoAsync(
        "/"
      );
      await Expect(
        Page.Locator(
          "#safe-mode-banner"
        )
      ).ToBeVisibleAsync();
      await Expect(
        Page.Locator(
          "[data-mode=\"execute\"]"
        )
      ).ToBeDisabledAsync();
      await Expect(
        Page.Locator(
          "#save-settings"
        )
      ).ToBeDisabledAsync();
      await Expect(
        Page.Locator(
          "body"
        )
      ).ToHaveAttributeAsync(
        "data-history-autoload",
        "disabled"
      );
    }
    finally
    {
      await _environment.RestartApplicationAsync(
        async () =>
        {
          await File.WriteAllTextAsync(
            _environment.SettingsPath,
            _environment.BaselineSettings.ToJson()
          );
          var failure = Path.Combine(
            _environment.DataDirectory,
            "migration-failure.json"
          );

          if (File.Exists(
            failure
          ))
          {
            File.Delete(
              failure
            );
          }
        }
      );
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ModelOrganizationFiltersProfilesAndWorkspaceReferencesAreAuthoritative()
  {
    const string groqKey = "gsk_fake_organization_097";
    await ConnectFakeCloudAsync(
      "groq",
      groqKey
    );

    foreach (var preference in new[]
    {
      new
      {
        providerId = "ollama-local",
        modelId = "command-r:latest",
        alias = "A Tools",
        favorite = true,
        hidden = false,
        note = "Preferred local tool model"
      },
      new
      {
        providerId = "ollama-local",
        modelId = "alpha:latest",
        alias = "Z Vision",
        favorite = true,
        hidden = false,
        note = "Preferred visual model"
      },
      new
      {
        providerId = "ollama-local",
        modelId = "docs:latest",
        alias = "Docs Hidden",
        favorite = true,
        hidden = true,
        note = "Repairable hidden selection"
      }
    })
    {
      using var saved = await _environment.HttpClient.PutAsJsonAsync(
        "api/model-organization/preference",
        preference
      );
      saved.EnsureSuccessStatusCode();
    }

    using (
      var conformance = await _environment.HttpClient.PostAsJsonAsync(
        "api/models/conformance",
        new
        {
          model = "alpha:latest",
          restoreResidentModel = false
        }
      )
    )
    {
      conformance.EnsureSuccessStatusCode();
    }

    using (
      var response = await _environment.HttpClient.GetAsync(
        "api/model-organization"
      )
    )
    {
      response.EnsureSuccessStatusCode();
      using var organization = JsonDocument.Parse(
        await response.Content.ReadAsStringAsync()
      );
      var models = organization.RootElement.GetProperty(
        "models"
      ).EnumerateArray().ToArray();
      var alpha = models.Single(
        model => model.GetProperty(
          "qualifiedId"
        ).GetString() == "alpha:latest"
      );
      var tools = models.Single(
        model => model.GetProperty(
          "qualifiedId"
        ).GetString() == "command-r:latest"
      );
      var hidden = models.Single(
        model => model.GetProperty(
          "qualifiedId"
        ).GetString() == "docs:latest"
      );
      Assert.AreEqual(
        "Z Vision",
        alpha.GetProperty(
          "alias"
        ).GetString()
      );
      Assert.AreEqual(
        "alpha:latest",
        alpha.GetProperty(
          "modelId"
        ).GetString()
      );
      Assert.IsTrue(
        alpha.GetProperty(
          "capabilities"
        ).GetProperty(
          "vision"
        ).GetBoolean()
      );
      Assert.IsTrue(
        alpha.GetProperty(
          "capabilities"
        ).GetProperty(
          "structuredOutput"
        ).GetBoolean()
      );
      Assert.IsTrue(
        alpha.GetProperty(
          "conformanceApproved"
        ).GetBoolean()
      );
      StringAssert.Contains(
        alpha.GetProperty(
          "conformanceIdentity"
        ).GetString(),
        "0.13.5-test"
      );
      Assert.IsTrue(
        tools.GetProperty(
          "capabilities"
        ).GetProperty(
          "nativeTools"
        ).GetBoolean()
      );
      Assert.IsTrue(
        hidden.GetProperty(
          "hidden"
        ).GetBoolean()
      );
      var localModels = models.Where(
        model => model.GetProperty(
          "providerId"
        ).GetString() == "ollama-local"
      ).ToArray();
      var toolsIndex = Array.FindIndex(
        localModels,
        model => model.GetProperty(
          "qualifiedId"
        ).GetString() == "command-r:latest"
      );
      var alphaIndex = Array.FindIndex(
        localModels,
        model => model.GetProperty(
          "qualifiedId"
        ).GetString() == "alpha:latest"
      );
      Assert.IsTrue(
        toolsIndex >= 0 && toolsIndex < alphaIndex
      );
    }

    using (
      var unavailable = await _environment.HttpClient.PostAsJsonAsync(
        "api/model-organization/profiles",
        new
        {
          id = "unavailable-profile",
          name = "Unavailable",
          primaryModel = "missing:latest",
          fallbackModel = "none",
          routerModel = "router:latest",
          coordinatorModel = "router:latest",
          webPreference = "off",
          comparisonModel = (string?)null,
          usageWindow = (string?)null
        }
      )
    )
    {
      Assert.AreEqual(
        HttpStatusCode.BadRequest,
        unavailable.StatusCode
      );
      StringAssert.Contains(
        await unavailable.Content.ReadAsStringAsync(),
        "primary model 'missing:latest' is unavailable"
      );
    }

    using (
      var cloudWithoutFallback = await _environment.HttpClient.PostAsJsonAsync(
        "api/model-organization/profiles",
        new
        {
          id = "unsafe-cloud-profile",
          name = "Unsafe cloud",
          primaryModel = "groq::openai/gpt-oss-120b",
          fallbackModel = "none",
          routerModel = "router:latest",
          coordinatorModel = "router:latest",
          webPreference = "available",
          comparisonModel = (string?)null,
          usageWindow = "rolling-hour"
        }
      )
    )
    {
      Assert.AreEqual(
        HttpStatusCode.BadRequest,
        cloudWithoutFallback.StatusCode
      );
      StringAssert.Contains(
        await cloudWithoutFallback.Content.ReadAsStringAsync(),
        "cloud primary requires one available Ollama Local fallback"
      );
    }

    var inferenceRequestsBeforeProfileSave =
      _environment.FakeOllama.AllRequests.Count(request => request.Stream);
    using var savedProfile = await _environment.HttpClient.PostAsJsonAsync(
      "api/model-organization/profiles",
      new
      {
        id = "balanced-cloud",
        name = "Balanced Cloud",
        primaryModel = "groq::openai/gpt-oss-120b",
        fallbackModel = "alpha:latest",
        routerModel = "command-r:latest",
        coordinatorModel = "router:latest",
        webPreference = "available",
        comparisonModel = "groq::openai/gpt-oss-120b",
        usageWindow = "rolling-seven-days"
      }
    );
    savedProfile.EnsureSuccessStatusCode();
    using var savedProfileDocument = JsonDocument.Parse(
      await savedProfile.Content.ReadAsStringAsync()
    );
    Assert.IsTrue(
      savedProfileDocument.RootElement.GetProperty(
        "localFallbackValid"
      ).GetBoolean()
    );
    Assert.HasCount(
      inferenceRequestsBeforeProfileSave,
      _environment.FakeOllama.AllRequests.Where(request => request.Stream));

    var workspaceId = await ActiveWorkspaceIdAsync();
    string workspaceName;
    using (
      var preferred = await _environment.HttpClient.PutAsJsonAsync(
        $"api/model-organization/workspaces/{workspaceId}/preferred-profile",
        new
        {
          profileId = "balanced-cloud"
        }
      )
    )
    {
      preferred.EnsureSuccessStatusCode();
      using var workspace = JsonDocument.Parse(
        await preferred.Content.ReadAsStringAsync()
      );
      var active = workspace.RootElement.GetProperty(
        "profiles"
      ).EnumerateArray().Single(
        item => item.GetProperty(
          "id"
        ).GetString() == workspaceId
      );
      Assert.AreEqual(
        "balanced-cloud",
        active.GetProperty(
          "preferredModelProfileId"
        ).GetString()
      );
      workspaceName = active.GetProperty(
        "name"
      ).GetString()!;
    }

    using (
      var preview = await _environment.HttpClient.GetAsync(
        "api/model-organization/profiles/balanced-cloud/preview"
      )
    )
    {
      preview.EnsureSuccessStatusCode();
      using var document = JsonDocument.Parse(
        await preview.Content.ReadAsStringAsync()
      );
      CollectionAssert.Contains(
        document.RootElement.GetProperty(
          "affectedWorkspaces"
        ).EnumerateArray().Select(
          item => item.GetString()
        ).ToArray(),
        workspaceName
      );
      CollectionAssert.AreEquivalent(
        new[]
        {
          "primary",
          "fallback",
          "router",
          "coordinator"
        },
        document.RootElement.GetProperty(
          "chain"
        ).EnumerateArray().Select(
          item => item.GetProperty(
            "role"
          ).GetString()
        ).ToArray()
      );
    }

    using (
      var unconfirmed = await _environment.HttpClient.PostAsJsonAsync(
        "api/model-organization/profiles/balanced-cloud/apply",
        new
        {
          confirmed = false
        }
      )
    )
    {
      Assert.AreEqual(
        HttpStatusCode.BadRequest,
        unconfirmed.StatusCode
      );
    }

    using (
      var applied = await _environment.HttpClient.PostAsJsonAsync(
        "api/model-organization/profiles/balanced-cloud/apply",
        new
        {
          confirmed = true
        }
      )
    )
    {
      applied.EnsureSuccessStatusCode();
      using var document = JsonDocument.Parse(
        await applied.Content.ReadAsStringAsync()
      );
      Assert.IsTrue(
        document.RootElement.GetProperty(
          "applied"
        ).GetBoolean()
      );
    }
    Assert.HasCount(
      inferenceRequestsBeforeProfileSave,
      _environment.FakeOllama.AllRequests.Where(request => request.Stream));

    var settings = await GetSettingsJsonAsync();
    Assert.AreEqual(
      "groq::openai/gpt-oss-120b",
      settings["defaultModel"]!.GetValue<string>()
    );
    Assert.AreEqual(
      "command-r:latest",
      settings["routerModel"]!.GetValue<string>()
    );
    Assert.AreEqual(
      "router:latest",
      settings["coordinatorModel"]!.GetValue<string>()
    );

    foreach (var intention in settings["intentions"]!.AsObject())
    {
      Assert.AreEqual(
        "groq::openai/gpt-oss-120b",
        intention.Value!["model"]!.GetValue<string>()
      );
      Assert.AreEqual(
        "alpha:latest",
        intention.Value["fallbackModel"]!.GetValue<string>()
      );
    }

    Assert.AreEqual(
      "rolling-seven-days",
      settings["usage"]!["selectedWindow"]!.GetValue<string>()
    );

    using (
      var yamlResponse = await _environment.HttpClient.GetAsync(
        "api/settings/yaml"
      )
    )
    {
      yamlResponse.EnsureSuccessStatusCode();
      var yaml = await yamlResponse.Content.ReadAsStringAsync();
      Assert.DoesNotContain(
        groqKey,
        yaml
      );
      Assert.DoesNotContain(
        "Z Vision",
        yaml
      );
      Assert.DoesNotContain(
        "Balanced Cloud",
        yaml
      );
      Assert.DoesNotContain(
        "Preferred visual model",
        yaml
      );
      Assert.DoesNotContain(
        "private-history-marker-v097",
        yaml
      );
    }

    var storedOrganization = await File.ReadAllTextAsync(
      Path.Combine(
        _environment.DataDirectory,
        "model-organization.json"
      )
    );
    StringAssert.Contains(
      storedOrganization,
      "\"alias\": \"Z Vision\""
    );
    StringAssert.Contains(
      storedOrganization,
      "\"favorite\": true"
    );
    StringAssert.Contains(
      storedOrganization,
      "\"id\": \"balanced-cloud\""
    );

    await Page.GotoAsync(
      "/"
    );
    await Expect(
      Page.Locator(
        "#model-selector option[value=\"docs:latest\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Page.Locator(
      "#model-selector"
    ).SelectOptionAsync(
      "alpha:latest"
    );
    await OpenSettingsAsync();
    await Page.Locator(
      "[data-settings-target=\"models-routing\"]"
    ).ClickAsync();
    await Page.Locator(
      "#settings-models details:has(#model-organization-list) > summary"
    ).ClickAsync();

    var organizationCards = Page.Locator(
      "#model-organization-list .model-organization-card"
    );
    await Expect(
      Page.Locator(
        "#model-organization-list "
          + ".model-organization-card[data-model-identity=\"docs:latest\"]"
      )
    ).ToHaveCountAsync(
      0
    );
    await Page.Locator(
      "#model-filter-location"
    ).SelectOptionAsync(
      "local"
    );
    await Page.Locator(
      "#model-filter-tools"
    ).CheckAsync();
    await Expect(
      organizationCards
    ).ToHaveCountAsync(
      6
    );
    await Expect(
      Page.Locator(
        "#model-organization-list "
          + ".model-organization-card[data-model-identity=\"qwen3-coder:30b\"]"
      )
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      organizationCards.Filter(
        new()
        {
          HasText = "A Tools"
        }
      )
    ).ToHaveCountAsync(
      1
    );
    await Page.Locator(
      "#model-filter-tools"
    ).UncheckAsync();
    await Page.Locator(
      "#model-filter-vision"
    ).CheckAsync();
    await Page.Locator(
      "#model-filter-conformance"
    ).CheckAsync();
    await Expect(
      organizationCards
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      organizationCards
    ).ToContainTextAsync(
      "Z Vision"
    );
    await Expect(
      organizationCards
    ).ToContainTextAsync(
      "alpha:latest"
    );
    await Page.Locator(
      "#model-filter-vision"
    ).UncheckAsync();
    await Page.Locator(
      "#model-filter-conformance"
    ).UncheckAsync();
    await Page.Locator(
      "#model-filter-hidden"
    ).CheckAsync();
    await Page.Locator(
      "#model-filter-search"
    ).FillAsync(
      "Docs Hidden"
    );
    await Expect(
      organizationCards
    ).ToHaveCountAsync(
      1
    );
    await Expect(
      organizationCards
    ).ToContainTextAsync(
      "docs:latest"
    );

    await Page.Locator(
      "#settings-models details:has(#model-profile-selector) > summary"
    ).ClickAsync();
    await Page.Locator(
      "#model-profile-selector"
    ).SelectOptionAsync(
      "balanced-cloud"
    );
    await Expect(
      Page.Locator(
        "#model-profile-preview"
      )
    ).ToContainTextAsync(
      "PRIMARY"
    );
    await Expect(
      Page.Locator(
        "#model-profile-preview"
      )
    ).ToContainTextAsync(
      "Groq · openai/gpt-oss-120b"
    );
    await Expect(
      Page.Locator(
        "#model-chain-preview"
      )
    ).ToContainTextAsync(
      "Groq · openai/gpt-oss-120b"
    );

    await Page.Locator(
      "#apply-model-profile"
    ).ClickAsync();
    await ConfirmAppModalAsync();
    await Expect(
      Page.Locator(
        "#model-profile-status"
      )
    ).ToContainTextAsync(
      "current conversation selection was preserved"
    );
    await Expect(
      Page.Locator(
        "#harness-selector"
      )
    ).ToHaveValueAsync("native");
    await Expect(
      Page.Locator(
        "#model-selector"
      )
    ).ToHaveValueAsync(
      "alpha:latest"
    );
    Assert.HasCount(
      inferenceRequestsBeforeProfileSave,
      _environment.FakeOllama.AllRequests.Where(request => request.Stream));

    settings = await GetSettingsJsonAsync();
    settings["defaultModel"] = "docs:latest";
    using (
      var saved = await PutSettingsJsonAsync(
        settings
      )
    )
    {
      saved.EnsureSuccessStatusCode();
    }
    await Page.ReloadAsync();
    await OpenSettingsAsync();
    await Expect(
      Page.Locator(
        "#default-model"
      )
    ).ToHaveValueAsync(
      "docs:latest"
    );
    await Expect(
      Page.Locator(
        "#default-model option[value=\"docs:latest\"]"
      )
    ).ToContainTextAsync(
      "unavailable"
    );

    var routed = await PostChatStreamAsync(
      "Route normally after model organization.",
      "alpha:latest",
      "browser-organization-v097"
    );
    StringAssert.Contains(
      routed,
      "Hello from alpha:latest"
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CanonicalTracePersistsSanitizedFailureAndUsageAcrossRestart()
  {
    const string secretMarker = "PROMPT-MUST-NOT-ENTER-INCIDENT-JOURNAL";
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = secretMarker + new string('x', 132_000),
        model = "alpha:latest",
        history = Array.Empty<object>(),
        interactionMode = "chat",
        approvalPolicy = "ask",
        browserSessionId = "browser-trace-v0913"
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    var error = events.Last(item => item["type"]!.GetValue<string>() == "error")["error"]!.AsObject();
    var traceId = error["traceId"]!.GetValue<string>();
    var diagnostic = events.Last(item => item["type"]!.GetValue<string>() == "error")["diagnostic"]!.AsObject();
    Assert.AreEqual(traceId, diagnostic["traceId"]!.GetValue<string>());
    Assert.AreEqual("failed", diagnostic["terminalState"]!.GetValue<string>());
    Assert.IsTrue(diagnostic["persisted"]!.GetValue<bool>());
    Assert.AreEqual("request-context-does-not-fit", error["code"]!.GetValue<string>());
    Assert.IsTrue(error["diagnosticsPersisted"]!.GetValue<bool>());

    using (var lookup = await _environment.HttpClient.GetAsync($"api/diagnostics/traces/{Uri.EscapeDataString(traceId)}"))
    {
      lookup.EnsureSuccessStatusCode();
      var report = await lookup.Content.ReadFromJsonAsync<JsonElement>(TestJson.Options);
      Assert.AreEqual(traceId, report.GetProperty("traceId").GetString());
      Assert.AreEqual("request-context-does-not-fit", report.GetProperty("failureCode").GetString());
      Assert.IsGreaterThan(
        report.GetProperty("contextFit").GetProperty("maximumContextTokens").GetInt32(),
        report.GetProperty("contextFit").GetProperty("requiredContextTokens").GetInt32()
      );
    }

    var incidentText = string.Join("\n", Directory.GetFiles(Path.Combine(_environment.DataDirectory, "incidents"), "*.jsonl").Select(File.ReadAllText));
    Assert.DoesNotContain(secretMarker, incidentText);
    Assert.DoesNotContain(new string('x', 1_000), incidentText);

    var usageText = string.Join("\n", Directory.GetFiles(Path.Combine(_environment.DataDirectory, "usage"), "*.jsonl").Select(File.ReadAllText));
    StringAssert.Contains(usageText, $"\"traceId\":\"{traceId}\"");
    StringAssert.Contains(usageText, "\"errorCode\":\"request-context-does-not-fit\"");
    StringAssert.Contains(usageText, "\"requiredContextTokens\":");
    using var usageDocument = JsonDocument.Parse(
      usageText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .First(line => line.Contains($"\"traceId\":\"{traceId}\"", StringComparison.Ordinal))
    );
    var linkedIncidentEventId = usageDocument.RootElement.GetProperty("incidentEventId").GetString();
    Assert.IsFalse(string.IsNullOrWhiteSpace(linkedIncidentEventId));
    StringAssert.Contains(incidentText, $"\"eventId\":\"{linkedIncidentEventId}\"");

    var diagnosticTool = await RunPowerShellAsync(
      Path.Combine(_environment.RepositoryRoot, "tools", "diagnostics", "Find-AgenticRouterTrace.ps1"),
      "-TraceId",
      traceId,
      "-DataDirectory",
      _environment.DataDirectory,
      "-Format",
      "Json"
    );
    Assert.AreEqual(0, diagnosticTool.ExitCode, diagnosticTool.Error);
    using var diagnosticDocument = JsonDocument.Parse(diagnosticTool.Output);
    Assert.AreEqual(traceId, diagnosticDocument.RootElement.GetProperty("traceId").GetString());
    StringAssert.Contains(diagnosticTool.Output, "request-context-does-not-fit");

    await _environment.RestartApplicationAsync();
    using var restarted = await _environment.HttpClient.GetAsync($"api/diagnostics/traces/{Uri.EscapeDataString(traceId)}");
    restarted.EnsureSuccessStatusCode();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task TraceLookupIsExactBoundedAndToleratesMalformedTail()
  {
    var stream = await PostChatStreamAsync("Create trace evidence.", "alpha:latest", "browser-trace-lookup-v0913");
    var events = ParseSseEvents(stream);
    var completedEvent = events.Last(item => item["type"]!.GetValue<string>() == "response.completed");
    var traceId = completedEvent["requestId"]!.GetValue<string>();
    var canonicalTrace = completedEvent["diagnostic"]!["traceId"]!.GetValue<string>();
    Assert.AreEqual("completed", completedEvent["diagnostic"]!["terminalState"]!.GetValue<string>());
    Assert.IsTrue(completedEvent["diagnostic"]!["persisted"]!.GetValue<bool>());

    var incidentFile = Directory.GetFiles(Path.Combine(_environment.DataDirectory, "incidents"), "*.jsonl").OrderBy(path => path, StringComparer.Ordinal).Last();
    var persisted = File.ReadLines(incidentFile).Select(line => JsonNode.Parse(line)!.AsObject()).Last(item => item["requestId"]?.GetValue<string>() == traceId);
    Assert.AreEqual(canonicalTrace, persisted["traceId"]!.GetValue<string>());
    await File.AppendAllTextAsync(incidentFile, $"{{\"traceId\":\"{canonicalTrace}\"\n");

    using var lookup = await _environment.HttpClient.GetAsync($"api/diagnostics/traces/{Uri.EscapeDataString(canonicalTrace)}");
    var lookupText = await lookup.Content.ReadAsStringAsync();
    Assert.AreEqual(HttpStatusCode.OK, lookup.StatusCode, lookupText + Environment.NewLine + _environment.ApiOutput);
    using var reportDocument = JsonDocument.Parse(lookupText);
    var report = reportDocument.RootElement;
    Assert.IsGreaterThanOrEqualTo(1, report.GetProperty("malformedRecordCount").GetInt32());
    Assert.IsGreaterThan(0, report.GetProperty("totalEvents").GetInt32());

    using var wildcard = await _environment.HttpClient.GetAsync("api/diagnostics/traces/%2A");
    Assert.AreEqual(HttpStatusCode.BadRequest, wildcard.StatusCode);
    using var unknown = await _environment.HttpClient.GetAsync("api/diagnostics/traces/unknown-valid-trace");
    Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    StringAssert.Contains(await unknown.Content.ReadAsStringAsync(), "diagnostic-trace-not-found");

    var repeatedNativeEvents = Enumerable.Range(1, 220).Select(index =>
    {
      var item = persisted.DeepClone().AsObject();
      item["eventId"] = Guid.NewGuid().ToString("N");
      item["sequence"] = 10_000 + index;
      item["category"] = "harness";
      item["stage"] = "harness.opencode-native-event-preserved";
      item["code"] = "harness.opencode-native-event-preserved";
      item["status"] = "observed";
      item["summary"] = new string('n', 512);
      item["completed"] = false;
      item["reviewAvailable"] = false;
      return item.ToJsonString();
    });
    await File.AppendAllLinesAsync(incidentFile, repeatedNativeEvents);

    using var investigation = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "TRACE_DIAGNOSTIC_INVESTIGATION_V1\n"
          + $"Trace ID: {canonicalTrace}\n"
          + "Analyze only the sanitized Host evidence.",
        model = "alpha:latest",
        history = Array.Empty<object>(),
        interactionMode = "chat",
        approvalPolicy = "auto",
        browserSessionId = "browser-trace-investigation-v61",
        diagnosticTraceId = canonicalTrace,
        hideUserMessage = true
      }
    );
    investigation.EnsureSuccessStatusCode();
    var investigationEvents = ParseSseEvents(
      await investigation.Content.ReadAsStringAsync()
    );
    Assert.IsTrue(
      investigationEvents.Any(
        item => item["type"]!.GetValue<string>() == "chat.diagnostic-read-completed"
      )
    );
    Assert.IsTrue(
      investigationEvents.Any(
        item => item["type"]!.GetValue<string>() == "chat.diagnostic-context-compacted"
      )
    );
    Assert.AreEqual(
      "response.completed",
      investigationEvents.Last()["type"]!.GetValue<string>()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ChatHistoryIsTrimmedToTheSelectedModelsDeclaredContext()
  {
    var settings = await GetSettingsJsonAsync();
    settings["context"]!["defaultContextTokens"] = 131_072;
    settings["context"]!["providerContextTokens"] = 131_072;
    var primary = settings["ollamaRuntime"]!["roleDefaults"]!["primary"]!.AsObject();
    primary["contextTokens"] = 131_072;
    using (var saved = await PutSettingsJsonAsync(settings))
    {
      saved.EnsureSuccessStatusCode();
    }

    const string oldMarker = "OLD-TURN-MUST-BE-OMITTED";
    const string recentMarker = "RECENT-TURN-MUST-BE-INCLUDED";
    var history = new object[]
    {
      new { role = "user", content = oldMarker + new string('o', 60_000) },
      new { role = "assistant", content = new string('p', 60_000) },
      new { role = "user", content = recentMarker + new string('r', 60_000) },
      new { role = "assistant", content = new string('s', 60_000) }
    };
    _environment.FakeOllama.Reset();
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "Answer using the retained recent turn.",
        model = "alpha:latest",
        history,
        interactionMode = "chat",
        approvalPolicy = "auto",
        browserSessionId = "browser-model-context-trim-v1"
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.AreEqual(
      "response.completed",
      events.Last()["type"]!.GetValue<string>(),
      events.Last().ToJsonString()
    );
    Assert.IsTrue(events.Any(item => item["type"]!.GetValue<string>() == "context.trimmed"));
    var providerRequest = _environment.FakeOllama.Requests.Last(request => request.Messages.Any(message => message.Content.Contains(recentMarker, StringComparison.Ordinal)));
    Assert.IsFalse(providerRequest.Messages.Any(message => message.Content.Contains(oldMarker, StringComparison.Ordinal)));
    Assert.IsTrue(providerRequest.Messages.Any(message => message.Content.Contains(recentMarker, StringComparison.Ordinal)));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task IncidentSettingsRejectInvalidLimitsAtomically()
  {
    var before = await GetSettingsJsonAsync();
    var invalid = before.DeepClone().AsObject();
    invalid["incidents"]!["maximumFileBytes"] = 8_388_608;
    invalid["incidents"]!["maximumTotalBytes"] = 65_536;
    using var save = await PutSettingsJsonAsync(invalid);
    Assert.AreEqual(HttpStatusCode.BadRequest, save.StatusCode);
    StringAssert.Contains(await save.Content.ReadAsStringAsync(), "incidents.maximumTotalBytes");
    var after = await GetSettingsJsonAsync();
    Assert.AreEqual(
      before["incidents"]!["maximumTotalBytes"]!.GetValue<long>(),
      after["incidents"]!["maximumTotalBytes"]!.GetValue<long>()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task BrowserErrorOffersOneTransparentDiagnosticInvestigation()
  {
    await Page.GotoAsync("/");
    await SelectFixtureModelAsync("alpha:latest");
    await StartMessageAsync("generic HTTP failure");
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
    await Expect(Page.Locator(".trace-diagnostic-actions")).ToBeVisibleAsync();
    var buttons = Page.Locator(".trace-diagnostic-actions button");
    await Expect(buttons).ToHaveCountAsync(1);
    await Expect(buttons).ToHaveTextAsync("Investigate error");
    await Expect(buttons).ToHaveClassAsync(
      new Regex("(^|\\s)trace-diagnostic-investigate(\\s|$)")
    );
    await Expect(buttons).ToBeEnabledAsync();
    await Expect(Page.Locator(".message.assistant .execution-footer-metadata").Last).ToContainTextAsync("Trace:");
    var visibleUserMessages = Page.Locator(".message.user");
    await Expect(visibleUserMessages).ToHaveCountAsync(1);

    await buttons.ClickAsync();

    await Expect(
      Page.Locator(".message.assistant .assistant-answer").Last
    ).ToContainTextAsync(
      "Diagnostic investigation completed from sanitized Host evidence"
    );
    await Expect(visibleUserMessages).ToHaveCountAsync(1);
    await Expect(Page.Locator(".trace-diagnostic-actions")).ToHaveCountAsync(1);
    Assert.IsTrue(
      _environment.FakeOllama.Requests.Any(
        request => request.Messages.Any(
          message => message.Role == "system"
            && message.Content.Contains(
              "APPLICATION_OWNED_TRACE_DIAGNOSTIC_V1",
              StringComparison.Ordinal
            )
            && message.Content.Contains(
              "\"failureCode\"",
              StringComparison.Ordinal
            )
        )
      )
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task BrowserCompletedTurnShowsTraceWithoutInvestigationAction()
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
              window.__copiedTraceId = text;
            }
          }
        }
      );
      """
    );
    await Page.GotoAsync("/");
    await SelectFixtureModelAsync("alpha:latest");
    await SendMessageAsync("Completed trace presentation.");

    var assistant = Page.Locator(".message.assistant").Last;
    await Expect(assistant.Locator(".activity > summary")).ToContainTextAsync("Completed");
    await Expect(assistant.Locator(".activity > summary")).ToContainTextAsync(
      "Model: alpha:latest"
    );
    await Expect(assistant.Locator(".execution-footer-metadata")).ToContainTextAsync("Trace:");
    var traceCopy = assistant.Locator(".activity-trace-copy");
    await Expect(traceCopy).ToBeVisibleAsync();
    await Expect(traceCopy).ToHaveAccessibleNameAsync("Copy trace ID");
    var details = assistant.Locator(".activity");
    await Expect(details).Not.ToHaveAttributeAsync("open", "");
    await traceCopy.ClickAsync();
    await Expect(traceCopy).ToHaveAccessibleNameAsync("Trace ID copied");
    var copiedTrace = await Page.EvaluateAsync<string>(
      "() => window.__copiedTraceId"
    );
    StringAssert.StartsWith(copiedTrace, "0H");
    await Expect(details).Not.ToHaveAttributeAsync("open", "");
    await Expect(assistant.Locator(".trace-diagnostic-actions")).ToHaveCountAsync(0);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task DiagnosticReferencesAndHiddenInvestigationPersistAcrossResume()
  {
    using var profiles = await _environment.HttpClient.GetAsync(
      "api/workspaces"
    );
    profiles.EnsureSuccessStatusCode();
    using var profilesDocument = JsonDocument.Parse(
      await profiles.Content.ReadAsStringAsync()
    );
    var matching = profilesDocument.RootElement.GetProperty("profiles")
      .EnumerateArray()
      .FirstOrDefault(
        profile => string.Equals(
          Path.GetFullPath(profile.GetProperty("path").GetString()!),
          Path.GetFullPath(_environment.WorkspaceDirectory),
          StringComparison.OrdinalIgnoreCase
        )
      );
    string workspaceId;
    if (matching.ValueKind == JsonValueKind.Object)
    {
      workspaceId = matching.GetProperty("id").GetString()!;
      using var activated = await _environment.HttpClient.PostAsync(
        $"api/workspaces/{workspaceId}/activate",
        null
      );
      activated.EnsureSuccessStatusCode();
    }
    else
    {
      using var workspace = await _environment.HttpClient.PostAsJsonAsync(
        "api/workspaces",
        new
        {
          name = "Trace persistence",
          path = _environment.WorkspaceDirectory
        }
      );
      workspace.EnsureSuccessStatusCode();
      using var workspaceDocument = JsonDocument.Parse(
        await workspace.Content.ReadAsStringAsync()
      );
      workspaceId = workspaceDocument.RootElement.GetProperty("id").GetString()!;
    }
    using (var history = await _environment.HttpClient.PutAsJsonAsync(
      $"api/workspaces/{workspaceId}/history",
      new
      {
        enabled = true
      }
    ))
    {
      history.EnsureSuccessStatusCode();
    }

    var firstStream = await PostChatStreamAsync(
      "Persist completed trace metadata.",
      "alpha:latest",
      "browser-trace-persistence-v61"
    );
    var firstEvents = ParseSseEvents(firstStream);
    var firstCompleted = firstEvents.Last(
      item => item["type"]!.GetValue<string>() == "response.completed"
    );
    var traceId = firstCompleted["diagnostic"]!["traceId"]!.GetValue<string>();
    var sessionId = firstCompleted["conversationSessionId"]!.GetValue<string>();

    using var investigation = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "TRACE_DIAGNOSTIC_INVESTIGATION_V1\n"
          + $"Trace ID: {traceId}\n"
          + "Analyze only the sanitized Host evidence.",
        model = "alpha:latest",
        history = Array.Empty<object>(),
        interactionMode = "chat",
        approvalPolicy = "auto",
        browserSessionId = "browser-trace-persistence-v61",
        conversationSessionId = sessionId,
        diagnosticTraceId = traceId,
        hideUserMessage = true
      }
    );
    investigation.EnsureSuccessStatusCode();
    Assert.AreEqual(
      "response.completed",
      ParseSseEvents(await investigation.Content.ReadAsStringAsync())
        .Last()["type"]!.GetValue<string>()
    );

    using var resumed = await _environment.HttpClient.PostAsJsonAsync(
      $"api/sessions/{sessionId}/resume",
      new
      {
        browserSessionId = "browser-trace-persistence-resume-v61"
      }
    );
    resumed.EnsureSuccessStatusCode();
    using var resumedDocument = JsonDocument.Parse(
      await resumed.Content.ReadAsStringAsync()
    );
    var messages = resumedDocument.RootElement.GetProperty("messages")
      .EnumerateArray()
      .ToArray();
    Assert.HasCount(4, messages);
    Assert.AreEqual(
      traceId,
      messages[1].GetProperty("diagnostic").GetProperty("traceId").GetString()
    );
    Assert.IsTrue(messages[2].GetProperty("hidden").GetBoolean());
    StringAssert.Contains(
      messages[2].GetProperty("content").GetString()!,
      "TRACE_DIAGNOSTIC_INVESTIGATION_V1"
    );
    Assert.IsFalse(
      messages[3].TryGetProperty("hidden", out var hidden)
        && hidden.GetBoolean()
    );
  }

  private async Task SelectFixtureModelAsync(string model)
  {
    await Page.EvaluateAsync(
      "if (!resizeObserver) initializeScrollFollowing();"
    );
    await Page.Locator("#model-selector").EvaluateAsync(
      "(select, model) => { const option = document.createElement('option'); option.value = model; option.textContent = model; select.append(option); select.value = model; select.dispatchEvent(new Event('change', { bubbles: true })); }",
      model
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task OversizedCoordinatorHistoryIsCompactedBeforeNativePlanning()
  {
    await File.WriteAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "hello.txt"), "hello");
    var settings = await GetSettingsJsonAsync();
    foreach (var role in new[] { "specialist", "primary", "fallback" })
    {
      var profile = settings["ollamaRuntime"]!["roleDefaults"]![role]!.AsObject();
      // Half of 12k remains sufficient for mandatory guidance while old history must compact.
      profile["contextTokens"] = 12_288;
    }
    using (var saved = await PutSettingsJsonAsync(settings))
    {
      saved.EnsureSuccessStatusCode();
    }

    var history = Enumerable.Range(0, 24).Select(index => new
    {
      role = index % 2 == 0 ? "user" : "assistant",
      content = $"OLD-CONTEXT-{index:D2}-MUST-BE-COMPACTED " + new string((char)('a' + index % 20), 700)
    }).ToArray();
    _environment.FakeOllama.Reset();
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "execute read file",
        model = "command-r:latest",
        history,
        interactionMode = "execute",
        approvalPolicy = "auto",
        browserSessionId = "browser-context-compaction-v0913"
      }
    );
    response.EnsureSuccessStatusCode();
    var stream = await response.Content.ReadAsStringAsync();
    StringAssert.Contains(stream, "request-context-compacted");
    StringAssert.Contains(stream, "response.completed");
    var planningRequests = _environment.FakeOllama.Requests.Where(
      request => request.Model == "command-r:latest"
        && request.HasTools
        && request.Messages.Any(message => message.Content.Contains("SPECIALIST_TOOL_LOOP_V2", StringComparison.Ordinal))
    ).ToArray();
    Assert.IsNotEmpty(planningRequests);
    Assert.IsFalse(planningRequests.Any(request => request.Messages.Any(message => message.Content.Contains("OLD-CONTEXT-00-MUST-BE-COMPACTED", StringComparison.Ordinal))));
    Assert.IsTrue(planningRequests.Any(request => request.Messages.Any(message => message.Content.Contains("APPLICATION_OWNED_EXECUTION_STATE_V1", StringComparison.Ordinal))));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task RequiredOversizedCoordinatorItemFailsTypedWithoutPlannerRetry()
  {
    var settings = await GetSettingsJsonAsync();
    foreach (var role in new[] { "specialist", "primary", "fallback" })
    {
      var profile = settings["ollamaRuntime"]!["roleDefaults"]![role]!.AsObject();
      profile["contextTokens"] = 8_192;
    }
    using (var saved = await PutSettingsJsonAsync(settings))
    {
      saved.EnsureSuccessStatusCode();
    }

    _environment.FakeOllama.Reset();
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "execute " + new string('q', 30_000),
        model = "command-r:latest",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        approvalPolicy = "auto",
        browserSessionId = "browser-context-item-v0913"
      }
    );
    response.EnsureSuccessStatusCode();
    var stream = await response.Content.ReadAsStringAsync();
    var failure = ParseSseEvents(stream).Single(item => item["type"]!.GetValue<string>() == "error")["error"]!;
    Assert.AreEqual("request-context-does-not-fit", failure["code"]!.GetValue<string>());
    Assert.AreEqual(413, failure["httpStatus"]!.GetValue<int>());
    Assert.IsGreaterThan(8_192L, failure["contextFit"]!["requiredContextTokens"]!.GetValue<long>());
    Assert.IsFalse(_environment.FakeOllama.Requests.Any(
      request => request.HasTools
        && request.Messages.Any(message => message.Content.Contains("SPECIALIST_TOOL_LOOP_V2", StringComparison.Ordinal))
    ));
  }

  [TestMethod]
  [DataRow("opencode", "plan host bridge opencode", "opencode-runtime", "fake-opencode-host-plan.json")]
  [DataRow("qwen-code", "plan host bridge qwen code", "qwen-code-runtime", "fake-qwen-host-plan.json")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExternalHarnessHostBridgeSupportsOptionalVisiblePlan(
    string harness,
    string prompt,
    string runtimeName,
    string markerName
  )
  {
    var events = await ExecuteHarnessStreamAsync(
      harness,
      prompt,
      $"browser-{harness}-host-bridge-plan",
      "qwen3.8:27b-gpu0"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    Assert.IsEmpty(events.Where(item => item["type"]!.GetValue<string>() == "error"));
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "execution-plan-created")
    );
    Assert.IsEmpty(
      events.Where(item => item["type"]!.GetValue<string>() == "action.input-rejected")
    );
    Assert.HasCount(
      2,
      events.Where(item => item["type"]!.GetValue<string>() == "execution-step-started")
    );
    Assert.HasCount(
      2,
      events.Where(item => item["type"]!.GetValue<string>() == "execution-step-completed")
    );
    Assert.IsTrue(
      events.Any(item => item["type"]!.GetValue<string>() == "action.completed")
    );
    using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
      _environment.DataDirectory,
      runtimeName,
      markerName
    )));
    Assert.IsTrue(marker.RootElement.GetProperty("succeeded").GetBoolean());
    var unboundAction = marker.RootElement.GetProperty("unboundAction");
    Assert.IsTrue(unboundAction.GetProperty("succeeded").GetBoolean());
    var unboundOutput = unboundAction.GetProperty("output").GetString()!;
    AssertTypedHostActionResult(unboundOutput);
    StringAssert.Contains(unboundOutput, "\"schemaVersion\":1");
    StringAssert.Contains(unboundOutput, "\"state\":\"auto\"");
    Assert.IsFalse(unboundOutput.Contains("HOST_OWNED_PLAN_STATE", StringComparison.Ordinal));
    var firstAction = marker.RootElement.GetProperty("firstAction");
    Assert.IsTrue(firstAction.GetProperty("succeeded").GetBoolean());
    var firstOutput = firstAction.GetProperty("output").GetString()!;
    AssertTypedHostActionResult(firstOutput);
    StringAssert.Contains(firstOutput, "\"state\":\"corrected\"");
    StringAssert.Contains(firstOutput, "\"requestedStepId\":\"step-1\"");
    StringAssert.Contains(firstOutput, "\"effectiveStepId\":\"step-2\"");
    Assert.IsFalse(firstOutput.Contains("HOST_OWNED_PLAN_STATE", StringComparison.Ordinal));
    var secondAction = marker.RootElement.GetProperty("secondAction");
    Assert.IsTrue(secondAction.GetProperty("succeeded").GetBoolean());
    var secondOutput = secondAction.GetProperty("output").GetString()!;
    AssertTypedHostActionResult(secondOutput);
    Assert.IsFalse(secondOutput.Contains("\"full\":", StringComparison.Ordinal));
    var fullPlanOutput = marker.RootElement.GetProperty("fullPlan").GetProperty("output").GetString()!;
    AssertTypedHostActionResult(fullPlanOutput);
    StringAssert.Contains(fullPlanOutput, "\"full\":");
    StringAssert.Contains(fullPlanOutput, "\"id\":\"step-1\"");
    StringAssert.Contains(fullPlanOutput, "\"id\":\"step-2\"");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExternalHarnessSuppressesExactDeterministicRepeat()
  {
    var events = await ExecuteHarnessStreamAsync(
      "opencode",
      "repeat guard host bridge opencode",
      "browser-opencode-host-repeat-guard",
      "qwen3.8:27b-gpu0"
    );

    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
      _environment.DataDirectory,
      "opencode-runtime",
      "fake-opencode-host-repeat-guard.json"
    )));
    var firstOutput = marker.RootElement.GetProperty("first").GetProperty("output").GetString()!;
    var secondOutput = marker.RootElement.GetProperty("second").GetProperty("output").GetString()!;
    Assert.IsTrue(
      marker.RootElement.GetProperty("succeeded").GetBoolean(),
      $"First output: {firstOutput}{Environment.NewLine}Second output: {secondOutput}"
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "action.execution-error"),
      $"Observed events: {string.Join(", ", events.Select(item => item["type"]!.GetValue<string>()))}"
    );
    Assert.HasCount(
      1,
      events.Where(item => item["type"]!.GetValue<string>() == "action.deterministic-repeat-suppressed")
    );
    StringAssert.Contains(
      secondOutput,
      "\"code\":\"DETERMINISTIC_REPEAT\""
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExternalHarnessVerticalTwoConvergesAndPreservesPartialEffects()
  {
    using var client = new HttpClient
    {
      BaseAddress = _environment.BaseUri,
      Timeout = TimeSpan.FromSeconds(20)
    };
    HttpResponseMessage response;
    try
    {
      response = await client.PostAsJsonAsync(
        "api/chat/stream",
        new
        {
          workspaceId = await ActiveWorkspaceIdAsync(),
          message = "vertical two host bridge opencode",
          model = "qwen3.8:27b-gpu0",
          history = Array.Empty<object>(),
          interactionMode = "execute",
          harness = "opencode",
          approvalPolicy = "auto",
          browserSessionId = "browser-opencode-host-vertical-two"
        }
      );
    }
    catch (TaskCanceledException)
    {
      var checkpointPath = Path.Combine(
        _environment.DataDirectory,
        "opencode-runtime",
        "fake-opencode-host-vertical-two.checkpoint"
      );
      var checkpoint = File.Exists(checkpointPath)
        ? await File.ReadAllTextAsync(checkpointPath)
        : "not-started";
      Assert.Fail(
        $"Vertical 2 replay timed out after checkpoint: {checkpoint}{Environment.NewLine}{_environment.ApiOutput}"
      );
      throw;
    }
    using (response)
    {
      response.EnsureSuccessStatusCode();
      var events = ParseSseEvents(await response.Content.ReadAsStringAsync());

      Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
      using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
        _environment.DataDirectory,
        "opencode-runtime",
        "fake-opencode-host-vertical-two.json"
      )));
      JsonObject Result(string name) => JsonNode.Parse(
        marker.RootElement.GetProperty(name).GetProperty("Output").GetString()!
      )!.AsObject();

      var directoryAgain = Result("directoryAgain");
      Assert.AreEqual("no_op", directoryAgain["outcome"]!.GetValue<string>());
      Assert.AreEqual("ALREADY_PRESENT", directoryAgain["code"]!.GetValue<string>());
      Assert.IsFalse(directoryAgain["effect"]!["changed"]!.GetValue<bool>());
      Assert.IsTrue(directoryAgain["effect"]!["postconditionSatisfied"]!.GetValue<bool>());

      var createAgain = Result("createAgain");
      Assert.AreEqual("no_op", createAgain["outcome"]!.GetValue<string>());
      Assert.AreEqual("ALREADY_PRESENT", createAgain["code"]!.GetValue<string>());
      Assert.AreEqual("TARGET_CONFLICT", Result("conflict")["code"]!.GetValue<string>());
      Assert.AreEqual("RENAME_COMPLETED", Result("rename")["code"]!.GetValue<string>());
      Assert.AreEqual("no_op", Result("renameAgain")["outcome"]!.GetValue<string>());
      Assert.AreEqual("ALREADY_APPLIED", Result("renameAgain")["code"]!.GetValue<string>());
      StringAssert.Contains(Result("emptyList").ToJsonString(), "entries");
      StringAssert.Contains(Result("emptySearch").ToJsonString(), "results");

      var largeRead = Result("largeRead");
      Assert.AreEqual("succeeded", largeRead["outcome"]!.GetValue<string>());
      var largeRange = JsonNode.Parse(largeRead["facts"]!.AsArray()
        .Single(fact => fact!["name"]!.GetValue<string>() == "message")!["value"]!.GetValue<string>())!;
      Assert.IsTrue(largeRange["truncated"]!.GetValue<bool>());
      Assert.IsGreaterThan(0L, largeRange["nextOffsetBytes"]!.GetValue<long>());
      var batch = JsonNode.Parse(Result("batchRead")["facts"]!.AsArray()
        .Single(fact => fact!["name"]!.GetValue<string>() == "message")!["value"]!.GetValue<string>())!;
      Assert.AreEqual("alpha beta", batch["files"]![0]!["content"]!.GetValue<string>());
      Assert.AreEqual("rename me", batch["files"]![1]!["content"]!.GetValue<string>());
      var ranged = Result("rangedRead");
      Assert.AreEqual("FILE_READ_CONTEXT_EXHAUSTED", ranged["code"]!.GetValue<string>());
      Assert.IsFalse(marker.RootElement.GetProperty("rangedRead").GetProperty("Succeeded").GetBoolean());

      var deleteAgain = Result("deleteAgain");
      Assert.AreEqual("no_op", deleteAgain["outcome"]!.GetValue<string>());
      Assert.AreEqual("ALREADY_ABSENT", deleteAgain["code"]!.GetValue<string>());
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExternalHarnessVerticalTwoProcessFailurePreservesPartialEffects()
  {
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
        message = "vertical two process host bridge opencode",
        model = "qwen3.8:27b-gpu0",
        history = Array.Empty<object>(),
        interactionMode = "execute",
        harness = "opencode",
        approvalPolicy = "auto",
        browserSessionId = "browser-opencode-host-vertical-two-process"
      }
    );
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
      _environment.DataDirectory,
      "opencode-runtime",
      "fake-opencode-host-vertical-two-process.json"
    )));
    JsonObject Result(string name) => JsonNode.Parse(
      marker.RootElement.GetProperty(name).GetProperty("Output").GetString()!
    )!.AsObject();
    var process = Result("process");
    Assert.AreEqual("PROCESS_EXIT_NONZERO", process["code"]!.GetValue<string>());
    Assert.AreEqual("partial", process["effect"]!["state"]!.GetValue<string>());
    Assert.IsTrue(process["effect"]!["changed"]!.GetValue<bool>());
    StringAssert.Contains(process.ToJsonString(), "The Host inspected the workspace and listed observed changes");
    Assert.AreEqual(
      "DETERMINISTIC_REPEAT",
      Result("processWithoutRefresh")["code"]!.GetValue<string>()
    );
    Assert.AreEqual("PROCESS_COMPLETED", Result("recoveryProcess")["code"]!.GetValue<string>());
    Assert.IsTrue(marker.RootElement.GetProperty("refresh").GetProperty("Succeeded").GetBoolean());
    Assert.AreEqual(
      "PROCESS_EXIT_NONZERO",
      Result("processAfterRefresh")["code"]!.GetValue<string>()
    );
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExternalHarnessVerticalTwoTreatsUnbornGitLogAsEmptySuccess()
  {
    await RunGitAsync("init");
    var events = await ExecuteHarnessStreamAsync(
      "opencode",
      "vertical two unborn git host bridge opencode",
      "browser-opencode-host-vertical-two-unborn",
      "qwen3.8:27b-gpu0"
    );
    Assert.HasCount(1, events.Where(IsTerminalStreamEvent));
    using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
      _environment.DataDirectory,
      "opencode-runtime",
      "fake-opencode-host-vertical-two-unborn.json"
    )));
    Assert.IsTrue(marker.RootElement.GetProperty("log").GetProperty("Succeeded").GetBoolean());
    var result = JsonNode.Parse(
      marker.RootElement.GetProperty("log").GetProperty("Output").GetString()!
    )!.AsObject();
    Assert.AreEqual("succeeded", result["outcome"]!.GetValue<string>());
    StringAssert.Contains(result.ToJsonString(), "unborn");
    StringAssert.Contains(result.ToJsonString(), "commits");
  }

  private static void AssertTypedHostActionResult(string output)
  {
    using var result = JsonDocument.Parse(output);
    Assert.AreEqual(
      1,
      result.RootElement.GetProperty("schemaVersion").GetInt32()
    );
    Assert.IsTrue(result.RootElement.TryGetProperty("outcome", out _));
    Assert.IsTrue(result.RootElement.TryGetProperty("code", out _));
    Assert.IsTrue(result.RootElement.TryGetProperty("effect", out _));
    Assert.IsTrue(result.RootElement.TryGetProperty("workspaceRevision", out _));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ConcurrentTraceWritesRemainValidOrderedAndRotateBySize()
  {
    var settings = await GetSettingsJsonAsync();
    settings["incidents"]!["maximumFileBytes"] = 65_536;
    settings["incidents"]!["maximumTotalBytes"] = 1_048_576;
    using (var saved = await PutSettingsJsonAsync(settings))
    {
      saved.EnsureSuccessStatusCode();
    }
    var incidentDirectory = Path.Combine(_environment.DataDirectory, "incidents");
    var malformedBefore = Directory.Exists(incidentDirectory)
      ? Directory.GetFiles(incidentDirectory, "*.jsonl")
        .SelectMany(File.ReadLines)
        .Count(line => !TryParseJsonObject(line, out _))
      : 0;

    var requests = Enumerable.Range(0, 20).Select(async index =>
    {
      using var response = await _environment.HttpClient.PostAsJsonAsync(
        "api/chat/stream",
        new
        {
          workspaceId = await ActiveWorkspaceIdAsync(),
          message = $"Concurrent trace request {index}.",
          model = "alpha:latest",
          history = Array.Empty<object>(),
          interactionMode = "chat",
          approvalPolicy = "ask",
          browserSessionId = $"browser-concurrent-v0913-{index}"
        }
      );
      response.EnsureSuccessStatusCode();
      return ParseSseEvents(await response.Content.ReadAsStringAsync())
        .Last(item => item["type"]!.GetValue<string>() == "response.completed")["requestId"]!.GetValue<string>();
    });
    var requestIds = await Task.WhenAll(requests);
    var files = Directory.GetFiles(incidentDirectory, "*.jsonl");
    Assert.IsGreaterThanOrEqualTo(2, files.Length);
    var allLines = files.SelectMany(File.ReadLines).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
    var records = allLines.Select(line => TryParseJsonObject(line, out var item) ? item : null).OfType<JsonObject>().ToArray();
    Assert.IsLessThanOrEqualTo(malformedBefore, allLines.Length - records.Length);
    foreach (var requestId in requestIds)
    {
      var traceRecords = records.Where(item => item["requestId"]?.GetValue<string>() == requestId).OrderBy(item => item["sequence"]!.GetValue<long>()).ToArray();
      Assert.IsNotEmpty(traceRecords);
      var sequences = traceRecords.Select(item => item["sequence"]!.GetValue<long>()).ToArray();
      Assert.HasCount(sequences.Length, sequences.Distinct().ToArray());
      Assert.IsTrue(sequences.Zip(sequences.Skip(1), (previous, next) => next > previous).All(value => value));
      Assert.HasCount(1, traceRecords.Select(item => item["traceId"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToArray());
    }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task StructuredSpecialistHistoryUsesTheSameTokenBudget()
  {
    var settings = await GetSettingsJsonAsync();
    foreach (var role in new[] { "specialist", "primary", "fallback" })
    {
      var profile = settings["ollamaRuntime"]!["roleDefaults"]![role]!.AsObject();
      profile["contextTokens"] = 8_192;
    }
    using (var saved = await PutSettingsJsonAsync(settings))
    {
      saved.EnsureSuccessStatusCode();
    }
    var history = Enumerable.Range(0, 40).Select(index => new
    {
      role = index % 2 == 0 ? "user" : "assistant",
      content = $"STRUCTURED-OLD-{index:D2} " + new string('s', 1_200)
    }).ToArray();
    _environment.FakeOllama.Reset();
    using var response = await _environment.HttpClient.PostAsJsonAsync(
      "api/chat/stream",
      new
      {
        workspaceId = await ActiveWorkspaceIdAsync(),
        message = "execute create file",
        model = "alpha:latest",
        history,
        interactionMode = "execute",
        approvalPolicy = "auto",
        browserSessionId = "browser-structured-context-v0913"
      }
    );
    response.EnsureSuccessStatusCode();
    var stream = await response.Content.ReadAsStringAsync();
    StringAssert.Contains(stream, "request-context-compacted");
    StringAssert.Contains(stream, "direct-structured");
    Assert.IsTrue(_environment.FakeOllama.Requests.Any(
      request => request.Model == "alpha:latest"
        && request.Messages.Any(message => message.Content.Contains("EXPERT_EXECUTION_GUIDANCE_V1", StringComparison.Ordinal))
        && request.Messages.Any(message => message.Content.Contains("APPLICATION_OWNED_EXECUTION_STATE_V1", StringComparison.Ordinal))
        && !request.Messages.Any(message => message.Content.Contains("STRUCTURED-OLD-00", StringComparison.Ordinal))
    ));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task JournalWriteFailureDoesNotReplacePrimaryChatFailure()
  {
    var incidentDirectory = Path.Combine(_environment.DataDirectory, "incidents");
    var retainedDirectory = incidentDirectory + ".retained-v0913";
    if (Directory.Exists(retainedDirectory))
    {
      Directory.Delete(retainedDirectory, true);
    }
    if (Directory.Exists(incidentDirectory))
    {
      Directory.Move(incidentDirectory, retainedDirectory);
    }
    await File.WriteAllTextAsync(incidentDirectory, "block directory creation");

    try
    {
      using var response = await _environment.HttpClient.PostAsJsonAsync(
        "api/chat/stream",
        new
        {
          workspaceId = await ActiveWorkspaceIdAsync(),
          message = "",
          model = "alpha:latest",
          history = Array.Empty<object>(),
          interactionMode = "chat",
          approvalPolicy = "ask"
        }
      );
      response.EnsureSuccessStatusCode();
      var error = ParseSseEvents(await response.Content.ReadAsStringAsync())
        .Single(item => item["type"]!.GetValue<string>() == "error")["error"]!.AsObject();
      Assert.AreEqual("Enter a message before sending.", error["message"]!.GetValue<string>());
      Assert.IsFalse(error["diagnosticsPersisted"]!.GetValue<bool>());
      StringAssert.Contains(_environment.ApiOutput, "Incident journal append failed");
    }
    finally
    {
      File.Delete(incidentDirectory);
      if (Directory.Exists(retainedDirectory))
      {
        Directory.Move(retainedDirectory, incidentDirectory);
      }
    }
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task CompactProjectGitCommitsExplicitAndGeneratedMessagesAndReportsMissingUpstream()
  {
    var workspace = _environment.CreateWorkspaceDirectory(
      $"compact-project-git-{Guid.NewGuid():N}"
    );
    _ = await RunGitTextAsync(workspace, "init", "-b", "main");
    _ = await RunGitTextAsync(workspace, "config", "user.name", "Project Git E2E");
    _ = await RunGitTextAsync(
      workspace,
      "config",
      "user.email",
      "project-git@example.invalid"
    );
    await File.WriteAllTextAsync(
      Path.Combine(workspace, "baseline.txt"),
      "baseline"
    );
    _ = await RunGitTextAsync(workspace, "add", "--", "baseline.txt");
    _ = await RunGitTextAsync(workspace, "commit", "-m", "baseline");
    using var createdResponse = await _environment.HttpClient.PostAsJsonAsync(
      "api/workspaces",
      new
      {
        name = "Compact project Git",
        path = workspace
      }
    );
    createdResponse.EnsureSuccessStatusCode();
    using var createdDocument = JsonDocument.Parse(
      await createdResponse.Content.ReadAsStringAsync()
    );
    var workspaceId = createdDocument.RootElement.GetProperty("id").GetString()!;
    using (
      var activateResponse = await _environment.HttpClient.PostAsync(
        $"api/workspaces/{workspaceId}/activate",
        null
      )
    )
    {
      activateResponse.EnsureSuccessStatusCode();
    }
    await File.WriteAllTextAsync(
      Path.Combine(workspace, "explicit.txt"),
      "explicit"
    );

    await Page.GotoAsync("/");
    await SetExecuteModeAsync("auto");
    await Expect(Page.Locator("#git-summary")).ToContainTextAsync("1 changes");
    await Page.Locator("#git-commit-quick").ClickAsync();
    await Page.Locator("#app-modal-input").FillAsync("feat: exact sidebar commit");
    await Page.Locator("#app-modal-confirm").ClickAsync();
    await Expect(Page.Locator("#git-quick-status")).ToContainTextAsync(
      "feat: exact sidebar commit",
      new() { Timeout = 25_000 }
    );
    Assert.AreEqual(
      "feat: exact sidebar commit",
      await RunGitTextAsync(workspace, "log", "-1", "--pretty=%s")
    );

    await File.WriteAllTextAsync(
      Path.Combine(workspace, "generated.txt"),
      "generated"
    );
    await Page.Locator("#git-card").ClickAsync();
    await Page.Locator("#dismiss-git").ClickAsync();
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await Page.Locator("#git-commit-quick").ClickAsync();
    await Page.Locator("#app-modal-confirm").ClickAsync();
    await Expect(Page.Locator("#git-quick-status")).ToContainTextAsync(
      "chore: update project changes",
      new() { Timeout = 25_000 }
    );
    Assert.AreEqual(
      "chore: update project changes",
      await RunGitTextAsync(workspace, "log", "-1", "--pretty=%s")
    );
    var generationRequest = _environment.FakeOllama.Requests.Last(
      request => request.Messages.Any(
        message => message.Content.Contains(
          "GIT_COMMIT_SUBJECT_V1",
          StringComparison.Ordinal
        )
      )
    );
    StringAssert.Contains(
      generationRequest.Messages.Last().Content,
      "generated.txt"
    );
    StringAssert.Contains(
      generationRequest.Messages.Last().Content,
      "+generated"
    );

    await Page.Locator("#git-push-quick").ClickAsync();
    await Page.Locator("#app-modal-confirm").ClickAsync();
    await Expect(Page.Locator("#git-quick-status")).ToContainTextAsync(
      "no configured upstream",
      new() { Timeout = 25_000 }
    );
  }
}
