using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Playwright;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class AgentBrowserEndToEndTests : ChatEndToEndTestBase<AgentBrowserEndToEndTests>
{
  private JsonObject? _view;
  private string? _owner;
  private bool _validationProfileAdded;

  [TestCleanup]
  public async Task CloseOwnedBrowserAsync()
  {
    if (_validationProfileAdded)
    {
      using var removed = await _environment.HttpClient.DeleteAsync("api/workspace/validation-profile");
      removed.EnsureSuccessStatusCode();
    }
    if (_view is not null && _owner is not null)
    {
      using var closed = await _environment.HttpClient.DeleteAsync($"api/agent-browser/{_view["id"]}?browserSessionId={_owner}");
    }
    if (TestContext.CurrentTestOutcome == UnitTestOutcome.Failed)
    {
      TestContext.WriteLine(await Page.EvaluateAsync<string>("""
        JSON.stringify({view: agentBrowser.view && {width: agentBrowser.view.viewportWidth, height: agentBrowser.view.viewportHeight},
          image: {width: document.getElementById('browser-screen').naturalWidth, height: document.getElementById('browser-screen').naturalHeight,
            busy: document.getElementById('browser-screen').getAttribute('aria-busy'), pointer: document.getElementById('browser-screen').style.pointerEvents},
          area: {width: document.querySelector('.browser-viewport').clientWidth, height: document.querySelector('.browser-viewport').clientHeight}})
        """));
      TestContext.WriteLine(await Page.Locator("#browser-status").TextContentAsync());
      if (await Page.Locator(".activity-list").CountAsync() > 0)
        TestContext.WriteLine(await Page.Locator(".activity-list").Last.TextContentAsync(new() { Timeout = 1000 }));
    }
  }

  [TestMethod]
  public async Task CaretOpensToolsWithoutResetAndStorytellingSelectsItsSpecialist()
  {
    await Page.GotoAsync("/");
    await Expect(Page.Locator("#tool-pane")).ToBeHiddenAsync();
    await Page.Locator("#message-input").FillAsync("Keep this shared draft.");
    await Page.Locator("#new-conversation-tools").FocusAsync();
    await Page.Keyboard.PressAsync("ArrowDown");
    await Expect(Page.Locator("#open-agent-browser")).ToBeFocusedAsync();
    await Expect(Page.Locator("#tool-pane")).ToBeHiddenAsync();
    await Page.Keyboard.PressAsync("ArrowDown");
    await Page.Keyboard.PressAsync("Enter");
    await Expect(Page.Locator("#specialist-selector")).ToHaveValueAsync("rpg-storytelling");
    await Expect(Page.Locator("#story-editor")).ToBeVisibleAsync();
    await Expect(Page.Locator("#message-input")).ToHaveTextAsync("Keep this shared draft.");
    await Page.Locator("#story-document").FillAsync("Retained story draft.");
    await OpenBrowserAsync(false);
    await Expect(Page.Locator("#browser-tool-tab")).ToBeVisibleAsync();
    await Expect(Page.Locator("#story-tool-tab")).ToBeVisibleAsync();
    await Expect(Page.Locator("#story-editor")).ToBeHiddenAsync();
    await Page.Locator("#story-tool-tab").ClickAsync();
    await Expect(Page.Locator("#story-document")).ToHaveValueAsync("Retained story draft.");
    await Page.SetViewportSizeAsync(390, 844);
    await Page.Locator("#browser-tool-tab").ClickAsync();
    await Expect(Page.Locator("#agent-browser")).ToBeVisibleAsync();
    await Expect(Page.Locator("#composer-shell")).ToBeVisibleAsync();
    Assert.IsTrue(await Page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
    await Page.Locator("#close-agent-browser").ClickAsync();
    await Expect(Page.Locator("#tool-pane")).ToBeVisibleAsync();
    await Page.Locator("#story-tool-tab").ClickAsync();
    await Page.Locator("#close-story-editor").ClickAsync();
    await Expect(Page.Locator("#tool-pane")).ToBeHiddenAsync();
  }

  [TestMethod]
  public async Task HostControlsRealPageDomFieldsFramesAndScreenshotWithoutEmbeddingIt()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Expect(Page.Locator("#browser-screen")).ToBeVisibleAsync();
    await WaitForBrowserFrameAsync();
    Assert.AreEqual(0, await Page.Locator("#agent-browser iframe").CountAsync());
    var screen = Page.Locator("#browser-screen");
    var bounds = (await screen.BoundingBoxAsync())!;
    await screen.ClickAsync(new() { Position = new() { X = 30 * bounds.Width / _view!["viewportWidth"]!.GetValue<int>(), Y = 90 * bounds.Height / _view["viewportHeight"]!.GetValue<int>() } });
    await Page.WaitForFunctionAsync("agentBrowser.view?.dom.includes('Counter: 1')");
    _view = JsonNode.Parse(await Page.EvaluateAsync<string>("JSON.stringify(agentBrowser.view)"))!.AsObject();
    StringAssert.Contains(_view!["dom"]!.GetValue<string>(), "Counter: 1");
    const string value = "synthetic private field value";
    var result = await ActAsync(new { action = "fill", revision = Revision(), @ref = Ref("Note"), text = value });
    Assert.IsTrue(result["effectVerified"]!.GetValue<bool>());
    Assert.IsFalse(_view!.ToJsonString().Contains(value, StringComparison.Ordinal));
    result = await ActAsync(new { action = "select", revision = Revision(), @ref = Ref("Choice"), text = "two" });
    Assert.IsTrue(result["effectVerified"]!.GetValue<bool>());
    await ActAsync(new { action = "press", revision = Revision(), @ref = Ref("Note"), key = "Enter", text = "ignored keyboard metadata" });
    StringAssert.Contains(_view!["dom"]!.GetValue<string>(), value);
    Assert.IsFalse(_view["dom"]!.GetValue<string>().Contains("ignored keyboard metadata", StringComparison.Ordinal));
    var frameRef = _view["elements"]!.AsArray().First(item => item!["name"]!.GetValue<string>() == "Frame increment")!["ref"]!.GetValue<string>();
    await ActAsync(new { action = "click", revision = Revision(), @ref = frameRef });
    StringAssert.Contains(_view!["dom"]!.GetValue<string>(), "Frame counter: 1");
    await ActAsync(new { action = "navigate", revision = Revision(), url = site.Url + "second" });
    await ActAsync(new { action = "back", revision = Revision() });
    StringAssert.Contains(_view!["title"]!.GetValue<string>(), "Browser fixture");
    await ActAsync(new { action = "forward", revision = Revision() });
    StringAssert.Contains(_view!["dom"]!.GetValue<string>(), "Second page");
    await ActAsync(new { action = "reload", revision = Revision() });
    await CaptureAsync("browser-desktop");
  }

  [TestMethod]
  public async Task BrowserViewportFillsAvailableHeightAndTracksPanelAndWindowResize()
  {
    await Page.SetViewportSizeAsync(1280, 1000);
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await WaitForBrowserFrameAsync();
    var initialWidth = _view!["viewportWidth"]!.GetValue<int>();
    var initialHeight = _view["viewportHeight"]!.GetValue<int>();
    Assert.IsGreaterThan(500, initialHeight);
    // Check actual page pixels as well as DOM/geometry; a stale blank frame is insufficient.
    await Page.WaitForFunctionAsync("""
      () => { const image = document.getElementById('browser-screen'); if (!image.complete || !image.naturalWidth) return false;
        const canvas = document.createElement('canvas'); canvas.width = image.naturalWidth; canvas.height = Math.min(150, image.naturalHeight);
        const context = canvas.getContext('2d'); context.drawImage(image, 0, 0);
        const pixels = context.getImageData(0, 0, canvas.width, canvas.height).data;
        for (let index = 0; index < pixels.length; index += 4) if (pixels[index] < 100 && pixels[index + 1] < 100 && pixels[index + 2] < 100) return true;
        return false; }
      """);
    await CaptureAsync("browser-responsive-tall");
    await Page.Locator("#tool-divider").PressAsync("End");
    await WaitForBrowserFrameAsync();
    Assert.IsLessThan(initialWidth, _view!["viewportWidth"]!.GetValue<int>());
    var area = (await Page.Locator(".browser-reading-area").BoundingBoxAsync())!;
    var image = (await Page.Locator("#browser-screen").BoundingBoxAsync())!;
    Assert.AreEqual(area.Height, image.Height, 1);
    Assert.AreEqual(area.Width, image.Width, 1);
    await Page.SetViewportSizeAsync(1500, 720);
    await WaitForBrowserFrameAsync();
    Assert.IsLessThan(initialHeight, _view!["viewportHeight"]!.GetValue<int>());
    using var denied = await _environment.HttpClient.PutAsJsonAsync($"api/agent-browser/{_view["id"]}/viewport",
      new { browserSessionId = "another-window", width = 600, height = 800 });
    Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
    using var invalid = await _environment.HttpClient.PutAsJsonAsync($"api/agent-browser/{_view["id"]}/viewport",
      new { browserSessionId = _owner, width = 4097, height = 800 });
    Assert.AreEqual(HttpStatusCode.Conflict, invalid.StatusCode);
    StringAssert.Contains(await invalid.Content.ReadAsStringAsync(), "browser-viewport-invalid");
  }

  [TestMethod]
  [DataRow("qwen3-coder:30b")]
  [DataRow("alpha:latest")]
  public async Task BrowserActionsWithProgressCanExceedThePlanningCycleLimit(string model)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("agent browser fixture long browser sequence: inspect successive pages and verify the final page");
    await Expect(Page.Locator(".message.assistant .assistant-answer").Last).ToContainTextAsync("Long browser sequence completed and verified");
    Assert.IsTrue(await Page.EvaluateAsync<bool>("""
      state.history.at(-1).timeline.filter(e => e.type === 'action.completed' && e.localAction?.tool === 'browser_action').length === 26
      """));
    Assert.IsFalse(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'error')"));
    Assert.AreEqual("browser-result-verified", await Page.EvaluateAsync<string>("state.history.at(-1).timeline.findLast(e => e.executionSession).executionSession.completionStatus"));
    Assert.AreEqual(0, site.Effects);
  }

  [TestMethod]
  public async Task HostRejectsOtherOwnersStaleSnapshotsAndFileNavigation()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    using var denied = await _environment.HttpClient.GetAsync($"api/agent-browser/{_view!["id"]}?browserSessionId=another-window");
    Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
    var revision = Revision();
    var reference = Ref("Increment");
    await ActAsync(new { action = "snapshot" });
    using var stale = await _environment.HttpClient.PostAsJsonAsync($"api/agent-browser/{_view["id"]}/actions",
      new { browserSessionId = _owner, command = new { action = "click", revision, @ref = reference } });
    Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
    StringAssert.Contains(await stale.Content.ReadAsStringAsync(), "browser-snapshot-stale");
    using var file = await _environment.HttpClient.PostAsJsonAsync($"api/agent-browser/{_view["id"]}/actions",
      new { browserSessionId = _owner, command = new { action = "navigate", revision = Revision(), url = "file:///C:/Windows/win.ini" } });
    Assert.AreEqual(HttpStatusCode.Conflict, file.StatusCode);
    StringAssert.Contains(await file.Content.ReadAsStringAsync(), "browser-url-invalid");
    Assert.AreEqual(0, site.Effects);
  }

  [TestMethod]
  [DataRow("chat", "qwen3-coder:30b")]
  [DataRow("execute", "qwen3-coder:30b")]
  [DataRow("execute", "alpha:latest")]
  public async Task RewindKeepsTheLiveBrowserAndUsesTheNewChatIdentityForApproval(string mode, string model)
  {
    var workspace = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspace}/history", new { enabled = true });
    history.EnsureSuccessStatusCode();
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    var browserId = _view!["id"]!.GetValue<string>();
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    if (mode == "execute") await SetExecuteModeAsync("auto");
    await SendMessageAsync("agent browser fixture");
    await Page.Locator(".message.user .edit-message").First.ClickAsync();
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(0);
    await Expect(Page.Locator("#message-input")).ToHaveJSPropertyAsync("value", "agent browser fixture");
    Assert.AreNotEqual(_owner, await Page.EvaluateAsync<string>("state.browserSessionId"));
    Assert.AreEqual(_owner, await Page.EvaluateAsync<string>("agentBrowser.owner"));
    Assert.AreEqual(browserId, await Page.EvaluateAsync<string>("agentBrowser.view.id"));
    await Page.Locator("#approval-policy").SelectOptionAsync("ask");
    await StartMessageAsync("agent browser fixture");
    var approval = Page.Locator(".action-approval");
    await Expect(approval).ToBeVisibleAsync();
    Assert.AreEqual(1, site.Effects);
    await approval.GetByRole(AriaRole.Button, new() { Name = "Approve", Exact = true }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("Agent browser fixture finished");
    Assert.AreEqual(2, site.Effects);
    Assert.AreEqual(browserId, await Page.EvaluateAsync<string>("agentBrowser.view.id"));
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.every(e => e.type !== 'error')"));
  }

  [TestMethod]
  public async Task SelectingTheOpenBrowserRevalidatesAndRecreatesAClosedHostContext()
  {
    await OpenBrowserAsync();
    var before = _view!["id"]!.GetValue<string>();
    using var closed = await _environment.HttpClient.DeleteAsync($"api/agent-browser/{before}?browserSessionId={_owner}");
    closed.EnsureSuccessStatusCode();
    await Page.Locator("#new-conversation-tools").ClickAsync();
    await Page.Locator("#open-agent-browser").ClickAsync();
    await Page.WaitForFunctionAsync("previous => agentBrowser.view && agentBrowser.view.id !== previous", before);
    _view = JsonNode.Parse(await Page.EvaluateAsync<string>("JSON.stringify(agentBrowser.view)"))!.AsObject();
    await Expect(Page.Locator("#browser-retry")).ToBeHiddenAsync();
    await Expect(Page.Locator("#send-button")).ToBeEnabledAsync();
  }

  [TestMethod]
  public async Task ClosedLiveDisplayOffersReopeningBeforeModelInferenceAndClearsItsImage()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    var before = _view!["id"]!.GetValue<string>();
    var calls = _environment.FakeOllama.Requests.Count;
    using var closed = await _environment.HttpClient.DeleteAsync($"api/agent-browser/{before}?browserSessionId={_owner}");
    closed.EnsureSuccessStatusCode();
    await Expect(Page.Locator("#browser-retry")).ToBeVisibleAsync();
    await Expect(Page.Locator("#browser-screen")).ToBeHiddenAsync();
    await Expect(Page.Locator("#send-button")).ToBeDisabledAsync();
    Assert.HasCount(calls, _environment.FakeOllama.Requests);
    await Page.Locator("#browser-retry").ClickAsync();
    await Page.WaitForFunctionAsync("previous => agentBrowser.view && agentBrowser.view.id !== previous", before);
    _view = JsonNode.Parse(await Page.EvaluateAsync<string>("JSON.stringify(agentBrowser.view)"))!.AsObject();
    await Expect(Page.Locator("#send-button")).ToBeEnabledAsync();
  }

  [TestMethod]
  public async Task ClosingAndImmediatelyReopeningDoesNotReuseTheContextBeingClosed()
  {
    await OpenBrowserAsync();
    var before = _view!["id"]!.GetValue<string>();
    await Page.Locator("#close-agent-browser").ClickAsync();
    await OpenBrowserAsync(false);
    Assert.AreNotEqual(before, _view!["id"]!.GetValue<string>());
    using var live = await _environment.HttpClient.GetAsync($"api/agent-browser/{_view["id"]}?browserSessionId={_owner}");
    live.EnsureSuccessStatusCode();
  }

  [TestMethod]
  [DataRow("chat", false)]
  [DataRow("execute", false)]
  [DataRow("chat", true)]
  public async Task MalformedProviderToolCallReceivesOneCorrectionAndStillRequiresApproval(string mode, bool recipientError)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    if (mode == "execute") await SetExecuteModeAsync("ask");
    else await Page.Locator("#approval-policy").SelectOptionAsync("ask");
    await StartMessageAsync("agent browser fixture glimmer protocol" + (recipientError ? " recipient error" : ""));
    var approval = Page.Locator(".action-approval");
    await Expect(approval).ToBeVisibleAsync();
    Assert.AreEqual(0, site.Effects);
    await approval.GetByRole(AriaRole.Button, new() { Name = "Approve", Exact = true }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("Agent browser fixture finished");
    Assert.AreEqual(1, site.Effects);
    var repair = mode == "chat" ? "chat.tool-protocol-repair-requested" : "action.tool-protocol-repair-requested";
    Assert.AreEqual(1, await Page.EvaluateAsync<int>("type => state.history.at(-1).timeline.filter(e => e.type === type).length", repair));
    var requests = _environment.FakeOllama.Requests.Where(request => request.Messages.Any(message => message.Content.Contains("agent browser fixture glimmer protocol", StringComparison.Ordinal))).ToArray();
    Assert.AreEqual("qwen3-coder:30b", requests[0].Model);
    Assert.IsTrue(requests.All(request => request.Model == requests[0].Model));
    Assert.IsTrue(requests.Any(request => request.HasTools && request.Messages.Any(message => message.Content.StartsWith("TOOL_PROTOCOL_CORRECTION\n", StringComparison.Ordinal))));
    Assert.IsFalse(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'error')"));
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  public async Task RepeatedProviderToolProtocolFailureUsesTheExistingTextFallbackOnce(bool recipientError)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SendMessageAsync("agent browser fixture glimmer protocol persistent" + (recipientError ? " recipient error" : ""));
    await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("Browser fixture text fallback; browser interaction was not executed.");
    Assert.AreEqual(0, site.Effects);
    var requests = _environment.FakeOllama.Requests.Where(request => request.Messages.Any(message => message.Content.Contains("agent browser fixture glimmer protocol persistent", StringComparison.Ordinal))).ToArray();
    Assert.HasCount(3, requests);
    Assert.IsTrue(requests[0].HasTools && requests[1].HasTools && !requests[2].HasTools);
    Assert.IsTrue(requests[1].Messages.Any(message => message.Content.StartsWith("TOOL_PROTOCOL_CORRECTION\n", StringComparison.Ordinal)));
    Assert.IsTrue(requests[2].Messages.Any(message => message.Role == "system" && message.Content.Contains("HOST_TOOL_PROTOCOL_UNAVAILABLE_V1", StringComparison.Ordinal)));
    Assert.AreEqual(1, await Page.EvaluateAsync<int>("state.history.at(-1).timeline.filter(e => e.type === 'chat.workspace-read-tools-fallback').length"));
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  public async Task RollbackAfterProviderFailureKeepsTheBrowserAcrossModelChanges(bool historyEnabled)
  {
    var workspace = await ActiveWorkspaceIdAsync();
    using var history = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspace}/history", new { enabled = historyEnabled });
    history.EnsureSuccessStatusCode();
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    var browserId = _view!["id"]!.GetValue<string>();
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SendMessageAsync("agent browser fixture provider failure");
    Assert.AreEqual(0, site.Effects);
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'error')"));
    Assert.IsFalse(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type.includes('protocol-repair') || e.type.includes('tools-fallback'))"));
    for (var rewind = 0; rewind < 2; rewind++)
    {
      await Page.Locator(".message.user .edit-message").First.ClickAsync();
      await Expect(Page.Locator(".message.user")).ToHaveCountAsync(0);
      await Page.Locator("#model-selector").SelectOptionAsync(rewind == 0 ? "router:latest" : "qwen3-coder:30b");
      await SendMessageAsync("agent browser fixture");
      await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("Agent browser fixture finished");
      Assert.AreEqual(rewind + 1, site.Effects);
      Assert.AreEqual(browserId, await Page.EvaluateAsync<string>("agentBrowser.view.id"));
      Assert.AreEqual(_owner, await Page.EvaluateAsync<string>("agentBrowser.owner"));
      Assert.AreNotEqual(_owner, await Page.EvaluateAsync<string>("state.browserSessionId"));
    }
  }

  [TestMethod]
  [DataRow("chat", "qwen3-coder:30b")]
  [DataRow("execute", "qwen3-coder:30b")]
  [DataRow("execute", "alpha:latest")]
  public async Task SharedComposerUsesHostBrowserAndKeepsPagePayloadOutOfChatHistory(string mode, string model)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    if (mode == "execute") await SetExecuteModeAsync("auto");
    await SendMessageAsync("agent browser fixture");
    await Page.WaitForFunctionAsync("agentBrowser.view?.dom.includes('Counter: 1')");
    await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("Agent browser fixture finished");
    await Expect(Page.Locator("#browser-tool-output")).ToHaveCountAsync(0);
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'browser.updated')"));
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.every(e => !e.toolWindow)"));
  }

  [TestMethod]
  [DataRow(true, false, "chat")]
  [DataRow(false, false, "chat")]
  [DataRow(true, true, "chat")]
  [DataRow(true, false, "execute")]
  [DataRow(false, false, "execute")]
  [DataRow(true, true, "execute")]
  public async Task BrowserAskWaitsAndRechecksSnapshotAfterDecision(bool approve, bool change, string mode)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    if (mode == "execute") await SetExecuteModeAsync("ask");
    await Page.Locator("#approval-policy").SelectOptionAsync("ask");
    await StartMessageAsync("agent browser fixture");
    var approval = Page.Locator(".action-approval");
    await Expect(approval).ToBeVisibleAsync();
    Assert.AreEqual(0, site.Effects);
    if (change)
    {
      var before = await Page.EvaluateAsync<int>("agentBrowser.view.revision");
      await Page.Locator("#browser-refresh").ClickAsync();
      await Page.WaitForFunctionAsync("revision => agentBrowser.view.revision > revision", before);
    }
    await approval.GetByRole(AriaRole.Button, new() { Name = approve ? "Approve" : "Reject", Exact = true }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    await Page.WaitForFunctionAsync("text => agentBrowser.view?.dom.includes(text)", approve && !change ? "Counter: 1" : "Counter: 0");
    if (mode == "chat")
    {
      Assert.AreEqual(approve && !change ? 1 : 0, await Page.EvaluateAsync<int>("state.history.at(-1).timeline.findLast(e => e.chatSummary).chatSummary.browserActionCount"));
      Assert.AreEqual(approve && !change ? 0 : 1, await Page.EvaluateAsync<int>("state.history.at(-1).timeline.findLast(e => e.chatSummary).chatSummary.toolFailureCount"));
    }
    if (change) Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.localAction?.code === 'browser-snapshot-stale')"));
  }

  [TestMethod]
  public async Task ChatTimeBudgetExcludesTimeWaitingForBrowserApproval()
  {
    using var saved = await _environment.PutSettingsAsync(_environment.BaselineSettings with
    {
      Runtime = _environment.BaselineSettings.Runtime with
      { ChatConclusionAfterSeconds = 5, ChatResponseTimeoutSeconds = 8 }
    });
    saved.EnsureSuccessStatusCode();
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await Page.Locator("#approval-policy").SelectOptionAsync("ask");
    await StartMessageAsync("agent browser fixture");
    var approval = Page.Locator(".action-approval");
    await Expect(approval).ToBeVisibleAsync();
    await Task.Delay(TimeSpan.FromSeconds(9), TestContext.CancellationToken);
    await Expect(approval).ToBeVisibleAsync();
    await Expect(Page.Locator("[data-event-type='chat.conclusion-requested'], [data-event-type='error']")).ToHaveCountAsync(0);
    await approval.GetByRole(AriaRole.Button, new() { Name = "Approve", Exact = true }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    Assert.AreEqual(1, site.Effects);
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'response.completed')"));
  }

  [TestMethod]
  [DataRow("codex", "browser host bridge codex")]
  [DataRow("claude-code", "browser host bridge claude code")]
  [DataRow("opencode", "browser host bridge opencode")]
  [DataRow("qwen-code", "browser host bridge qwen code")]
  public async Task ExternalHarnessesInspectThroughTheCommonHostBrowser(string harness, string prompt)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    using var response = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
    {
      workspaceId = await ActiveWorkspaceIdAsync(),
      message = prompt,
      model = "qwen3.8:27b-gpu0",
      history = Array.Empty<object>(),
      interactionMode = "execute",
      executionStrategy = "direct",
      harness,
      approvalPolicy = "auto",
      browserSessionId = Guid.NewGuid().ToString("N"),
      toolWindow = new { toolId = "agent-browser", browserId = _view!["id"]!.GetValue<string>(), browserOwnerId = _owner, revision = Revision() }
    });
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    Assert.IsEmpty(events.Where(item => item["type"]!.GetValue<string>() == "error"), string.Join("\n", events.Select(item => item.ToJsonString())));
    Assert.IsTrue(events.Any(item => item["localAction"]?["tool"]?.GetValue<string>() == "browser_action"
      && item["localAction"]?["state"]?.GetValue<string>() == "completed"), string.Join("\n", events.Select(item => item.ToJsonString())));
    Assert.IsTrue(events.Any(item => item["toolWindow"]?["browser"]?["dom"]?.GetValue<string>().Contains("Counter: 0", StringComparison.Ordinal) == true));
    Assert.HasCount(1, events.Where(item => item["type"]!.GetValue<string>() == "response.completed"));
    var completed = events.Single(item => item["type"]!.GetValue<string>() == "response.completed");
    Assert.AreEqual("browser-result-verified", completed["executionSession"]!["completionStatus"]!.GetValue<string>());
  }

  [TestMethod]
  [DataRow("chat")]
  [DataRow("browser")]
  public async Task BrowserResponsesRemainInChatAfterTargetSelectionAndObservationEvents(string target)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SendMessageAsync($"agent browser fixture {target} target");
    await Page.WaitForFunctionAsync("agentBrowser.view?.dom.includes('Counter: 1')");
    await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("Agent browser fixture finished");
    await Expect(Page.Locator("#browser-tool-output")).ToHaveCountAsync(0);
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'tool-window.target-selected' && e.message.includes('chat'))"));
  }

  [TestMethod]
  public async Task ManualBrowsingTypesDirectlyAndScrollingDoesNotPolluteTheChat()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await Expect(Page.Locator("#browser-dom, #browser-element, #browser-text, #browser-fill, #browser-select, #browser-enter, #browser-tool-output")).ToHaveCountAsync(0);
    await Page.Locator("#browser-address").FillAsync(site.Url + "interaction");
    await Page.Locator("#browser-navigation button[type=submit]").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.view?.title === 'Direct interaction'");
    var screen = Page.Locator("#browser-screen");
    await WaitForBrowserFrameAsync();
    var bounds = (await screen.BoundingBoxAsync())!;
    await screen.ClickAsync(new() { Position = new() { X = 100 * bounds.Width / _view!["viewportWidth"]!.GetValue<int>(), Y = 55 * bounds.Height / _view["viewportHeight"]!.GetValue<int>() } });
    await Page.Keyboard.TypeAsync("Olá, navegação normal!");
    await Page.Keyboard.PressAsync("Backspace");
    await Page.Keyboard.PressAsync("Enter");
    await Page.WaitForFunctionAsync("agentBrowser.view?.dom.includes('Entered: Olá, navegação normal')");
    await screen.HoverAsync();
    for (var index = 0; index < 20; index++) await Page.Mouse.WheelAsync(0, 40);
    await Page.WaitForFunctionAsync("async () => { await agentBrowser.inputQueue; return !agentBrowser.busy && agentBrowser.scroll === 0; }");
    await Page.Locator("#browser-refresh").ClickAsync();
    await Page.WaitForFunctionAsync("/Scrolled: [1-9]/.test(agentBrowser.view?.dom)");
    await Expect(Page.Locator(".tool-workspace-activity, .message.assistant")).ToHaveCountAsync(0);
    await Page.Keyboard.PressAsync("Escape");
    await CaptureAsync("browser-clean-direct-interaction");
  }

  [TestMethod]
  public async Task RoutineAgentScrollingStaysInEvidenceWithoutVisibleActionCards()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SendMessageAsync("agent browser fixture routine scroll");
    await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("Agent browser fixture finished");
    await Expect(Page.Locator(".work-action")).ToHaveCountAsync(0);
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.localAction?.summary === 'Agent Browser: scroll' && e.localAction.state === 'completed')"));
  }

  [TestMethod]
  public async Task SupervisedTurnRetainsLiveBrowserContextAndToolDestination()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SendMessageAsync("agent browser fixture");
    await Page.Locator(".message.user .edit-message").First.ClickAsync();
    await Expect(Page.Locator(".message.user")).ToHaveCountAsync(0);
    Assert.AreNotEqual(_owner, await Page.EvaluateAsync<string>("state.browserSessionId"));
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("/supervisor supervision first pass success");
    Assert.IsFalse(string.IsNullOrWhiteSpace(await Page.Locator(".message.assistant .assistant-answer").Last.TextContentAsync()));
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'supervision.completed')"));
    await Expect(Page.Locator("#browser-tool-output")).ToHaveCountAsync(0);
    foreach (var marker in new[] { "AR_TOOL_WINDOW_CONTEXT_V1", "AR_TOOL_WINDOW_V1" })
      Assert.IsTrue(_environment.FakeOllama.Requests.Any(request => request.Messages.Any(message => message.Role == "system"
        && message.Content.Contains(marker, StringComparison.Ordinal) && message.Content.Contains("Browser fixture", StringComparison.Ordinal))));
  }

  [TestMethod]
  public async Task CancellationStopsPendingNavigationAndAllowsReopening()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    var id = _view!["id"]!.GetValue<string>();
    using var cancellation = new CancellationTokenSource();
    var pending = _environment.HttpClient.PostAsJsonAsync($"api/agent-browser/{id}/actions",
      new { browserSessionId = _owner, command = new { action = "navigate", revision = Revision(), url = site.Url + "slow" } }, cancellation.Token);
    await site.SlowRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
    cancellation.Cancel();
    await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => { using var response = await pending; });
    await Page.WaitForFunctionAsync("async url => (await fetch(url)).status === 404", $"/api/agent-browser/{id}?browserSessionId={_owner}");
    await Page.EvaluateAsync("refreshAgentBrowserAvailability()");
    await Expect(Page.Locator("#browser-screen")).ToBeHiddenAsync();
    await Page.Locator("#browser-retry").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.view !== null");
    _view = JsonNode.Parse(await Page.EvaluateAsync<string>("JSON.stringify(agentBrowser.view)"))!.AsObject();
    Assert.AreNotEqual(id, _view["id"]!.GetValue<string>());
  }

  [TestMethod]
  public async Task ReplacedDomElementIsRejectedAfterApprovalEvenWithoutANewSnapshot()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await Page.Locator("#approval-policy").SelectOptionAsync("ask");
    await StartMessageAsync("agent browser fixture");
    var approval = Page.Locator(".action-approval");
    await Expect(approval).ToBeVisibleAsync();
    using var changed = await _environment.HttpClient.PostAsync(site.Url + "replace", null);
    await site.DomChanged.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await approval.GetByRole(AriaRole.Button, new() { Name = "Approve", Exact = true }).ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true");
    Assert.AreEqual(0, site.Effects);
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.localAction?.code === 'browser-reference-stale')"));
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  public async Task ForeignBrowserContextIsRejectedBeforeModelInference(bool explicitOwner)
  {
    await OpenBrowserAsync();
    var before = _environment.FakeOllama.Requests.Count;
    using var response = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
    {
      workspaceId = await ActiveWorkspaceIdAsync(),
      message = "Inspect this browser",
      model = "qwen3-coder:30b",
      browserSessionId = explicitOwner ? _owner : "another-window",
      toolWindow = new { toolId = "agent-browser", browserId = _view!["id"]!.GetValue<string>(), browserOwnerId = explicitOwner ? "another-window" : null, revision = Revision() }
    });
    StringAssert.Contains(await response.Content.ReadAsStringAsync(), "browser-session-unavailable");
    Assert.HasCount(before, _environment.FakeOllama.Requests);
  }

  [TestMethod]
  public async Task HtmlModalObservationContainsItsControlsInsteadOfTheInertBackground()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await site.OpenModalAsync();
    await ActAsync(new { action = "snapshot" });
    StringAssert.Contains(_view!["dom"]!.GetValue<string>(), "Active reader");
    var names = _view["elements"]!.AsArray().Select(item => item!["name"]!.GetValue<string>()).ToArray();
    CollectionAssert.AreEqual(new[] { "Close reader" }, names);
    await Expect(Page.Locator("#browser-dialog")).ToBeHiddenAsync();
    await ActAsync(new { action = "click", revision = Revision(), @ref = Ref("Close reader") });
    await ActAsync(new { action = "click", revision = Revision(), @ref = Ref("Increment") });
    Assert.AreEqual(1, site.Effects);
  }

  [TestMethod]
  [DataRow("chat")]
  [DataRow("execute")]
  public async Task CoveredClickGetsFreshHostGuidanceAndRecoversWithoutAnUnchangedRetry(string mode)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    if (mode == "execute") await SetExecuteModeAsync("auto");
    var opened = 0;
    _environment.FakeOllama.BeforeChatResponse = async request =>
    {
      if (request.AvailableTools.Contains("browser_action")
        && request.Messages.Any(message => message.Role == "user" && message.Content.Contains("modal recovery", StringComparison.Ordinal))
        && Interlocked.Exchange(ref opened, 1) == 0) await site.OpenModalAsync();
    };
    try
    {
      await SendMessageAsync("agent browser fixture modal recovery");
      await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("Agent browser fixture finished");
      Assert.AreEqual(1, site.Effects);
      await Expect(Page.Locator("#browser-agent-pointer")).ToBeVisibleAsync();
      await Expect(Page.Locator("#browser-agent-pointer")).ToHaveAttributeAsync("data-sequence", "3");
      Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'action.failed' && e.localAction?.code === 'browser-action-timeout')"));
      Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'browser.recovery-observing')"));
      Assert.IsFalse(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'error')"));
      Assert.IsTrue(_environment.FakeOllama.Requests.Any(request => request.Messages.Any(message => message.Role == "tool"
        && message.Content.Contains("browser-action-timeout", StringComparison.Ordinal)
        && message.Content.Contains("Close reader", StringComparison.Ordinal)
        && message.Content.Contains("unknown", StringComparison.Ordinal)
        && message.Content.Contains("refreshed", StringComparison.Ordinal)
        && message.Content.Contains("workspaceRevision", StringComparison.Ordinal))));
    }
    finally { _environment.FakeOllama.BeforeChatResponse = null; }
  }

  [TestMethod]
  public async Task PageImageLoadsWhileAnExternalFontRemainsPending()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await ActAsync(new { action = "navigate", revision = Revision(), url = site.Url + "font" });
    await site.SlowFontRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await WaitForBrowserFrameAsync();
    await Expect(Page.Locator("#browser-screen")).ToBeVisibleAsync();
    using var image = await _environment.HttpClient.GetAsync($"api/agent-browser/{_view!["id"]}/screenshot?browserSessionId={_owner}");
    image.EnsureSuccessStatusCode();
    Assert.AreEqual("image/jpeg", image.Content.Headers.ContentType?.MediaType);
    Assert.IsGreaterThan(1000, (await image.Content.ReadAsByteArrayAsync()).Length);
    await CaptureAsync("browser-pending-font");
  }

  [TestMethod]
  public async Task LiveViewUpdatesWithoutCommandsAndPausesWhenTheToolIsHidden()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    await Page.Locator("#browser-address").FillAsync(site.Url + "animation");
    await Page.Locator("#browser-navigation button[type=submit]").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.view?.title === 'Live animation'");
    var commandMilliseconds = watch.ElapsedMilliseconds;
    await WaitForBrowserFrameAsync();
    var firstFrame = await Page.Locator("#browser-screen").GetAttributeAsync("src");
    var revision = await Page.EvaluateAsync<int>("agentBrowser.view.revision");
    await Page.WaitForFunctionAsync("old => document.getElementById('browser-screen').src !== old", firstFrame);
    Assert.AreEqual(revision, await Page.EvaluateAsync<int>("agentBrowser.view.revision"));
    Assert.AreEqual(0, await Page.EvaluateAsync<int>("performance.getEntriesByType('resource').filter(e => e.name.includes('/screenshot?')).length"));
    TestContext.WriteLine($"Manual navigate + DOM: {commandMilliseconds} ms; live image change observed by {watch.ElapsedMilliseconds} ms. No model was called.");
    await Expect(Page.Locator(".tool-workspace-activity, .message.assistant")).ToHaveCountAsync(0);
    await Page.Locator("#new-conversation-tools").ClickAsync();
    await Page.Locator("#open-story-tool").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.displaySocket === null");
    await Page.Locator("#browser-tool-tab").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.displaySocket?.readyState === WebSocket.OPEN");
    await Page.Locator("#close-agent-browser").ClickAsync();
    Assert.IsNull(await Page.Locator("#browser-screen").GetAttributeAsync("src"));
    Assert.IsTrue(await Page.EvaluateAsync<bool>("agentBrowser.displaySocket === null && agentBrowser.screenshotUrl === null"));
  }

  [TestMethod]
  public async Task DisplayTransfersPageFramesOverHttp2Connect()
  {
    await Page.GotoAsync("/");
    using var port = new TcpListener(IPAddress.Loopback, 0);
    port.Start();
    var h2 = new Uri($"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}");
    port.Stop();
    await using var host = await TestEnvironment.StartAsync(http2Endpoint: h2);
    var owner = Guid.NewGuid().ToString("N");
    using var opened = await host.HttpClient.PostAsJsonAsync("api/agent-browser", new { browserSessionId = owner });
    opened.EnsureSuccessStatusCode();
    var id = (await opened.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    var uri = new UriBuilder(h2) { Scheme = "ws", Path = $"/api/agent-browser/{id}/display", Query = $"browserSessionId={owner}" }.Uri;
    using var viewer = new ClientWebSocket();
    viewer.Options.HttpVersion = HttpVersion.Version20;
    viewer.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
    viewer.Options.SetRequestHeader("Origin", h2.GetLeftPart(UriPartial.Authority));
    using var transport = new HttpMessageInvoker(new SocketsHttpHandler { UseProxy = false });
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await viewer.ConnectAsync(uri, transport, timeout.Token);
    var buffer = new byte[4096];
    WebSocketReceiveResult frame;
    do { frame = await viewer.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token); }
    while (frame.MessageType == WebSocketMessageType.Text);
    Assert.AreEqual(WebSocketMessageType.Binary, frame.MessageType);
    Assert.IsTrue(frame.Count >= 2 && buffer[0] == 0xff && buffer[1] == 0xd8, "Expected a JPEG from the live browser.");
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  public async Task ClosedPanelAllowsSearchBrowserRecoveryAndOptionalPresentation(bool present)
  {
    await using var site = new BrowserFixtureSite();
    var prompt = $"Background source fixture {(present ? "present" : "inspect")} {site.Url}";
    if (!present)
    {
      var workspace = await ActiveWorkspaceIdAsync();
      using var history = await _environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspace}/history", new { enabled = true });
      history.EnsureSuccessStatusCode();
    }
    using var key = await _environment.HttpClient.PutAsJsonAsync("api/web-search/key", new { apiKey = "fake-background-browser" });
    key.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await Expect(Page.Locator("#agent-browser")).ToBeHiddenAsync();
    await SendMessageAsync(prompt);
    await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Verified fixture page");
    await Expect(Page.Locator("[data-event-type='web.search-completed']")).ToHaveCountAsync(1);
    await Expect(Page.Locator("[data-event-type='chat.browser-capability-corrected']")).ToHaveCountAsync(1);
    await Expect(Page.Locator(".assistant-answer").Last).Not.ToContainTextAsync("abrir");
    if (present) await Expect(Page.Locator("#agent-browser")).ToBeVisibleAsync();
    else
    {
      await Expect(Page.Locator("#agent-browser")).ToBeHiddenAsync();
      await OpenBrowserAsync(false);
    }
    await WaitForBrowserFrameAsync();
    await Expect(Page.Locator("#browser-address")).ToHaveValueAsync(site.Url);
    _owner = await Page.EvaluateAsync<string>("state.browserSessionId");
    var id = _view!["id"]!.GetValue<string>();
    await Page.GetByRole(AriaRole.Button, new() { Name = "Hide browser panel" }).ClickAsync();
    await Expect(Page.Locator("#agent-browser")).ToBeHiddenAsync();
    Assert.IsTrue(await Page.EvaluateAsync<bool>("agentBrowser.displaySocket === null"));
    if (!present)
    {
      await Page.Locator(".message.user .edit-message").First.ClickAsync();
      await Expect(Page.Locator(".message.user")).ToHaveCountAsync(0);
      Assert.AreNotEqual(_owner, await Page.EvaluateAsync<string>("state.browserSessionId"));
      await SendMessageAsync(prompt);
      await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Verified fixture page");
      await Expect(Page.Locator("#agent-browser")).ToBeHiddenAsync();
    }
    await OpenBrowserAsync(false);
    Assert.AreEqual(id, _view!["id"]!.GetValue<string>());
  }

  [TestMethod]
  public async Task RepeatedFalseBrowserDenialStopsAfterOneCorrection()
  {
    using var key = await _environment.HttpClient.PutAsJsonAsync("api/web-search/key", new { apiKey = "fake-background-browser" });
    key.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SendMessageAsync("Background source fixture persist");
    await Expect(Page.Locator(".assistant-answer.error").Last).ToContainTextAsync("specialist did not call");
    await Expect(Page.Locator("[data-event-type='chat.browser-capability-corrected']")).ToHaveCountAsync(1);
    await Expect(Page.Locator("#agent-browser")).ToBeHiddenAsync();
    Assert.IsTrue(await Page.EvaluateAsync<bool>("agentBrowser.view === null"));
  }

  [TestMethod]
  public async Task LiveDisplayRejectsForeignOwnershipAndCrossOriginConnections()
  {
    await OpenBrowserAsync();
    foreach (var foreignOwner in new[] { true, false })
    {
      using var socket = new ClientWebSocket();
      socket.Options.SetRequestHeader("Origin", foreignOwner ? _environment.BaseUri.GetLeftPart(UriPartial.Authority) : "https://foreign.example");
      var address = new UriBuilder(_environment.BaseUri)
      { Scheme = "ws", Path = $"/api/agent-browser/{_view!["id"]}/display", Query = "browserSessionId=" + (foreignOwner ? "another-window" : _owner) }.Uri;
      await Assert.ThrowsExactlyAsync<WebSocketException>(() => socket.ConnectAsync(address, CancellationToken.None));
    }
    await Page.WaitForFunctionAsync("agentBrowser.displaySocket?.readyState === WebSocket.OPEN");
    await Expect(Page.Locator("#browser-screen")).ToBeVisibleAsync();
  }

  [TestMethod]
  public async Task DisconnectedDisplayRetainsItsImageButBlocksStaleClicksUntilRefresh()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Expect(Page.Locator("#browser-screen")).ToBeVisibleAsync();
    using var secondViewer = new ClientWebSocket();
    secondViewer.Options.SetRequestHeader("Origin", _environment.BaseUri.GetLeftPart(UriPartial.Authority));
    var address = new UriBuilder(_environment.BaseUri)
    { Scheme = "ws", Path = $"/api/agent-browser/{_view!["id"]}/display", Query = "browserSessionId=" + _owner }.Uri;
    // A real second connection for this owner replaces the first display only;
    // the remote page and its browser context remain alive.
    await secondViewer.ConnectAsync(address, CancellationToken.None);
    await Expect(Page.Locator("#browser-status")).ToContainTextAsync("disconnected");
    await Expect(Page.Locator("#browser-screen")).ToBeVisibleAsync();
    await Expect(Page.Locator("#browser-screen")).ToHaveCSSAsync("pointer-events", "none");
    Assert.AreEqual(0, site.Effects);
    await Page.Locator("#browser-refresh").ClickAsync();
    await Expect(Page.Locator("#browser-screen")).ToHaveCSSAsync("pointer-events", "auto");
    Assert.AreEqual(_view["id"]!.GetValue<string>(), await Page.EvaluateAsync<string>("agentBrowser.view.id"));
  }

  [TestMethod]
  public async Task RemoteDialogIsObservedAndHandledExplicitly()
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await ActAsync(new { action = "click", revision = Revision(), @ref = Ref("Show dialog") });
    Assert.AreEqual("confirm", _view!["dialog"]!["type"]!.GetValue<string>());
    await ActAsync(new { action = "dialog", revision = Revision(), accept = false });
    StringAssert.Contains(_view!["dom"]!.GetValue<string>(), "Dialog rejected");
  }

  [TestMethod]
  [DataRow("qwen3-coder:30b", false, false)]
  [DataRow("alpha:latest", false, false)]
  [DataRow("qwen3-coder:30b", true, false)]
  [DataRow("qwen3-coder:30b", false, true)]
  public async Task BrowserPageVerificationDoesNotRequireOrRunWorkspaceValidation(string model, bool configured, bool workspaceValidationRequested)
  {
    await using var site = new BrowserFixtureSite();
    if (configured)
    {
      using var profile = await _environment.HttpClient.PutAsJsonAsync("api/workspace/validation-profile", new
      {
        name = "Must not run for browser",
        source = "user",
        steps = new[]
        { new { id = "workspace-check", label = "Workspace check", executable = "dotnet", arguments = new[] { "--version" }, workingDirectory = ".", timeoutSeconds = 10, required = true } }
      });
      profile.EnsureSuccessStatusCode();
      _validationProfileAdded = true;
    }
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("agent browser fixture browser verification fixture quero testar os campos e conferir o resultado na página; run tests on this page" + (workspaceValidationRequested ? "; rode os testes do projeto" : ""));
    Assert.AreEqual(1, site.Effects);
    Assert.AreEqual(workspaceValidationRequested ? "blocked-validation-not-configured" : "browser-result-verified", await Page.EvaluateAsync<string>("state.history.at(-1).timeline.findLast(e => e.executionSession).executionSession.completionStatus"));
    Assert.IsFalse(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type.startsWith('validation-'))"));
    var id = await Page.EvaluateAsync<string>("state.history.at(-1).timeline.findLast(e => e.executionSession).executionSession.id");
    var review = (await _environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/execution-sessions/{id}/review"))!;
    Assert.AreEqual("passed", review["browserVerification"]!["state"]!.GetValue<string>());
    CollectionAssert.AreEquivalent(new[] { "page-text", "page-url" }, review["browserVerification"]!["checks"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray());
    Assert.IsNull(review["validation"]);
    Assert.AreEqual(0, review["processes"]!.AsArray().Count);
    if (workspaceValidationRequested)
      await Expect(Page.Locator(".message.assistant .assistant-answer").Last).ToContainTextAsync("Workspace validation was explicitly requested");
    else
    {
      await Expect(Page.Locator(".message.assistant .assistant-answer").Last).Not.ToContainTextAsync("no validation profile");
      await Expect(Page.Locator(".message.assistant .assistant-answer").Last).Not.ToContainTextAsync("Validation: not-run");
    }
  }

  [TestMethod]
  [DataRow("text", "browser-verification-failed")]
  [DataRow("url", "browser-verification-failed")]
  [DataRow("file-url", "browser-url-invalid")]
  [DataRow("missing", "browser-arguments-invalid")]
  public async Task PageVerificationRejectsUnmetOrInvalidConditions(string condition, string code)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    // Assertions inspect the current page; unlike a click, they do not target
    // an element from an earlier revision and must not require that revision.
    var previousRevision = Revision();
    var passed = await ActAsync(new { action = "verify", expectText = "Counter: 0", expectUrl = site.Url });
    Assert.IsTrue(passed["effectVerified"]!.GetValue<bool>());
    Assert.AreEqual("passed", passed["verification"]!["state"]!.GetValue<string>());
    Assert.IsGreaterThan(previousRevision, passed["verification"]!["revision"]!.GetValue<int>());
    var command = new JsonObject { ["action"] = "verify", ["revision"] = Revision() };
    if (condition == "text") command["expectText"] = "Counter: 1";
    if (condition == "url") command["expectUrl"] = site.Url + "different";
    if (condition == "file-url") command["expectUrl"] = "file:///C:/outside-workspace.txt";
    using var rejected = await _environment.HttpClient.PostAsJsonAsync($"api/agent-browser/{_view!["id"]}/actions", new { browserSessionId = _owner, command });
    Assert.AreEqual(HttpStatusCode.Conflict, rejected.StatusCode);
    var failure = (await rejected.Content.ReadFromJsonAsync<JsonObject>())!;
    Assert.AreEqual(code, failure["code"]!.GetValue<string>());
    Assert.IsNull(failure["verification"]);
    Assert.AreEqual(0, site.Effects);
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  public async Task FailedPageAssertionMustPassANewCheckBeforeClaimingVerification(bool recover)
  {
    await using var site = new BrowserFixtureSite();
    await OpenBrowserAsync();
    await NavigateAsync(site.Url);
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("auto");
    await SendMessageAsync("agent browser fixture browser verification fixture failed assertion " + (recover ? "recover" : "terminal failure") + " quero testar o resultado da página");
    Assert.AreEqual(recover ? 1 : 0, site.Effects);
    Assert.AreEqual(recover ? "browser-result-verified" : "blocked-browser-verification-failed", await Page.EvaluateAsync<string>("state.history.at(-1).timeline.findLast(e => e.executionSession).executionSession.completionStatus"));
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.localAction?.code === 'browser-verification-failed')"));
    if (!recover) await Expect(Page.Locator(".message.assistant").Last).ToContainTextAsync("expected page result could not be verified");
  }

  private async Task WaitForBrowserFrameAsync()
  {
    await Page.WaitForFunctionAsync("""
      () => { const image = document.getElementById('browser-screen'); const viewport = document.querySelector('.browser-viewport');
        return agentBrowser.view && agentBrowser.view.viewportWidth === Math.min(4096, viewport.clientWidth)
          && agentBrowser.view.viewportHeight === Math.min(4096, viewport.clientHeight)
          && image.naturalWidth === agentBrowser.view.viewportWidth && image.naturalHeight === agentBrowser.view.viewportHeight
          && image.style.pointerEvents !== 'none' && image.getAttribute('aria-busy') === 'false'; }
      """);
    _view = JsonNode.Parse(await Page.EvaluateAsync<string>("JSON.stringify(agentBrowser.view)"))!.AsObject();
  }

  private async Task OpenBrowserAsync(bool navigate = true)
  {
    if (navigate) await Page.GotoAsync("/");
    await Page.Locator("#new-conversation-tools").ClickAsync();
    await Page.Locator("#open-agent-browser").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.view !== null", null, new() { Timeout = 30_000 });
    await WaitForBrowserFrameAsync();
    _owner = await Page.EvaluateAsync<string>("agentBrowser.owner");
    _view = JsonNode.Parse(await Page.EvaluateAsync<string>("JSON.stringify(agentBrowser.view)"))!.AsObject();
  }
  private async Task NavigateAsync(string url)
  {
    await Page.Locator("#browser-address").FillAsync(url);
    await Page.Locator("#browser-navigation button[type=submit]").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.view?.dom.includes('Increment')");
    _view = JsonNode.Parse(await Page.EvaluateAsync<string>("JSON.stringify(agentBrowser.view)"))!.AsObject();
  }
  private int Revision() => _view!["revision"]!.GetValue<int>();
  private string Ref(string name) => _view!["elements"]!.AsArray().First(item => item!["name"]!.GetValue<string>() == name)!["ref"]!.GetValue<string>();
  private async Task<JsonObject> ActAsync(object command)
  {
    using var response = await _environment.HttpClient.PostAsJsonAsync($"api/agent-browser/{_view!["id"]}/actions", new { browserSessionId = _owner, command });
    var body = await response.Content.ReadAsStringAsync();
    Assert.IsTrue(response.IsSuccessStatusCode, body);
    var result = JsonNode.Parse(body)!.AsObject();
    _view = result["view"]!.AsObject();
    await Page.EvaluateAsync("raw => receiveAgentBrowserView(JSON.parse(raw))", _view.ToJsonString());
    return result;
  }
  private async Task CaptureAsync(string name)
  {
    var directory = Path.Combine(_environment.RepositoryRoot, ".artifacts", "agent-browser");
    Directory.CreateDirectory(directory);
    await Page.ScreenshotAsync(new() { Path = Path.Combine(directory, name + ".png") });
  }
}

internal sealed class BrowserFixtureSite : IAsyncDisposable
{
  private readonly HttpListener _listener = new();
  private readonly CancellationTokenSource _lifetime = new();
  private readonly Task _server;
  private int _effects;
  public string Url { get; }
  public int Effects => Volatile.Read(ref _effects);
  public TaskCompletionSource SlowRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public TaskCompletionSource DomChanged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public TaskCompletionSource SlowFontRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly TaskCompletionSource _modalOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private int _modalRequested;
  private bool _replaceRequested;
  private HttpListenerResponse? _slowResponse;
  private HttpListenerResponse? _slowFontResponse;
  public async Task OpenModalAsync()
  {
    Volatile.Write(ref _modalRequested, 1);
    await _modalOpened.Task.WaitAsync(TimeSpan.FromSeconds(10));
  }
  public BrowserFixtureSite()
  {
    static int Port() { var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start(); var port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop(); return port; }
    Url = $"http://127.0.0.1:{Port()}/";
    var frameUrl = $"http://127.0.0.1:{Port()}/";
    _listener.Prefixes.Add(Url);
    _listener.Prefixes.Add(frameUrl);
    _listener.Start();
    _server = RunAsync(frameUrl);
  }
  private async Task RunAsync(string frameUrl)
  {
    try
    {
      while (!_lifetime.IsCancellationRequested)
      {
        var context = await _listener.GetContextAsync().WaitAsync(_lifetime.Token);
        var path = context.Request.Url!.AbsolutePath;
        if (path == "/slow") { _slowResponse = context.Response; SlowRequested.TrySetResult(); continue; }
        if (path == "/slow-font") { _slowFontResponse = context.Response; SlowFontRequested.TrySetResult(); continue; }
        if (path == "/modal-opened") { Interlocked.Exchange(ref _modalRequested, 0); _modalOpened.TrySetResult(); }
        if (path == "/replace") _replaceRequested = true;
        if (path == "/changed") DomChanged.TrySetResult();
        if (path == "/effect") Interlocked.Increment(ref _effects);
        var html = path == "/frame" ? "<button onclick=\"document.querySelector('p').textContent='Frame counter: 1'\">Frame increment</button><p>Frame counter: 0</p>"
          : path == "/interaction" ? """
            <!doctype html><title>Direct interaction</title><style>body{margin:0;height:2200px}form{position:absolute;left:40px;top:40px}input{width:300px;height:30px}p{position:absolute;top:120px}</style>
            <form onsubmit="event.preventDefault();document.querySelector('#result').textContent='Entered: '+document.querySelector('input').value"><input aria-label="Write here"><button>Submit</button></form>
            <p id="result"></p><p style="top:180px" id="scroll">Scrolled: 0</p><script>addEventListener('scroll',()=>document.querySelector('#scroll').textContent='Scrolled: '+Math.round(scrollY))</script>
            """
          : path == "/font" ? "<title>Pending font</title><style>@font-face{font-family:slow;src:url('/slow-font');font-display:swap}h1{font-family:slow,sans-serif}body{background:#346080}</style><h1>Readable while font loads</h1>"
          : path == "/animation" ? "<title>Live animation</title><h1>Continuous updates</h1><script>let i=0;setInterval(()=>{document.body.style.background=i++%2?'#346080':'#804060';document.querySelector('h1').textContent='Frame '+i},150)</script>"
          : path == "/modal-state" ? (Volatile.Read(ref _modalRequested) == 1 ? "open" : "wait")
          : path == "/state" ? (_replaceRequested ? "replace" : "wait")
          : path == "/second" ? "<title>Second page</title><h1>Second page</h1>"
          : $$$"""
            <!doctype html><title>Browser fixture</title><h1>Real browser fixture</h1>
            <button onclick="document.querySelector('#counter').textContent='Counter: 1';fetch('/effect',{method:'POST'})">Increment</button><p id="counter">Counter: 0</p>
            <form onsubmit="event.preventDefault();document.querySelector('#note-result').textContent=document.querySelector('#note').value"><label>Note<input id="note" aria-label="Note"></label><label>Choice<select aria-label="Choice"><option value="one">One</option><option value="two">Two</option></select></label><button>Submit</button></form><p id="note-result"></p>
            <button onclick="document.querySelector('#dialog-result').textContent=confirm('Choose explicitly')?'Dialog accepted':'Dialog rejected'">Show dialog</button><p id="dialog-result"></p>
            <iframe src="{{{frameUrl}}}frame" title="Cross-origin fixture"></iframe>
            <dialog id="reader"><h2>Active reader</h2><button onclick="this.closest('dialog').close()">Close reader</button></dialog>
            <script>setInterval(async()=>{if(await(await fetch('/modal-state')).text()==='open'){document.querySelector('#reader').showModal();await fetch('/modal-opened')}},50)</script>
            <script>const timer=setInterval(async()=>{if(await(await fetch('/state')).text()==='replace'){clearInterval(timer);const e=document.querySelector('button');e.replaceWith(e.cloneNode(true));await fetch('/changed')} },100)</script>
            """;
        context.Response.ContentType = "text/html; charset=utf-8";
        if (path == "/") { context.Response.Headers["X-Frame-Options"] = "DENY"; context.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'"; }
        await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(html), _lifetime.Token);
        context.Response.Close();
      }
    }
    catch (OperationCanceledException) { }
    catch (HttpListenerException) when (_lifetime.IsCancellationRequested) { }
  }
  public async ValueTask DisposeAsync()
  {
    _lifetime.Cancel();
    _slowResponse?.Abort();
    _slowFontResponse?.Abort();
    _listener.Close();
    await _server;
    _lifetime.Dispose();
  }
}
