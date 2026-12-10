using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright.MSTest;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class RealAgentBrowserEndToEndTests : PageTest
{
  [TestMethod]
  [TestCategory("RealModels")]
  [DoNotParallelize]
  [Timeout(600_000, CooperativeCancellation = true)]
  [DataRow("chat")]
  [DataRow("execute")]
  [DataRow("admin")]
  [DataRow("story")]
  public async Task LocalModelInteractsWithTheHostBrowserThroughSharedComposer(string mode)
  {
    var endpoint = Environment.GetEnvironmentVariable("AR_TOOL_REAL_OLLAMA_URL");
    var model = Environment.GetEnvironmentVariable("AR_TOOL_REAL_MODEL");
    var output = Environment.GetEnvironmentVariable("AR_TOOL_REAL_OUTPUT");
    var modal = Environment.GetEnvironmentVariable("AR_TOOL_REAL_MODAL") == "1";
    var admin = mode == "admin";
    var adminUrl = Environment.GetEnvironmentVariable("AR_TOOL_REAL_ADMIN_URL");
    var story = mode == "story";
    var storyUrl = Environment.GetEnvironmentVariable("AR_TOOL_REAL_STORY_URL");
    if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(output))
      Assert.Inconclusive("Requires explicit local-model authorization, endpoint, installed model and output directory.");
    if (admin && string.IsNullOrWhiteSpace(adminUrl)) Assert.Inconclusive("Requires an explicitly authorized external admin page and invalid-login test.");
    if (story && string.IsNullOrWhiteSpace(storyUrl)) Assert.Inconclusive("Requires an explicitly authorized external story page.");
    output = Path.Combine(output, mode);
    await using var environment = await TestEnvironment.StartAsync();
    var settings = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/settings"))!;
    settings["ollamaUrl"] = endpoint;
    settings["defaultModel"] = model;
    settings["coordinatorModel"] = model;
    settings["defaultGpu"] = "auto";
    settings["modelGpuAffinities"] = new JsonObject();
    settings["runtime"]!["generationTimeoutSeconds"] = 240;
    foreach (var intention in settings["intentions"]!.AsObject())
    {
      intention.Value!["model"] = "default";
      intention.Value["fallbackModel"] = "none";
      intention.Value["gpu"] = "default";
    }
    settings["ollamaRuntime"] = new JsonObject
    {
      ["modelOverrides"] = new JsonArray(),
      ["roleDefaults"] = new JsonObject(new[] { "router", "residentCoordinator", "specialist", "primary", "fallback", "benchmark", "modelTest", "webSearchSynthesis", "visionRequest" }
        .Select(role => KeyValuePair.Create<string, JsonNode?>(role, new JsonObject
        {
          ["contextTokens"] = 32768,
          ["outputTokenLimit"] = 2048,
          ["keepAlive"] = 300
        })))
    };
    using var saved = await environment.HttpClient.PutAsJsonAsync("api/settings", settings);
    Assert.IsTrue(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
    await using var site = new BrowserFixtureSite();
    await Page.SetViewportSizeAsync(1600, 1000);
    await Page.GotoAsync(environment.BaseUri.ToString());
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    await Page.SelectComposerOptionAsync("#thinking-selector", "none");
    if (mode is "execute" or "admin") await Page.Locator("[data-mode=execute]").ClickAsync();
    await Page.Locator("#new-conversation-tools").ClickAsync();
    await Page.Locator("#open-agent-browser").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.view !== null", null, new() { Timeout = 30_000 });
    await Page.Locator("#approval-policy").SelectOptionAsync("auto");
    await Page.Locator("#browser-address").FillAsync(admin ? adminUrl! : story ? storyUrl! : site.Url);
    await Page.Locator("#browser-navigation button[type=submit]").ClickAsync();
    await Page.WaitForFunctionAsync(admin ? "agentBrowser.view?.elements.some(e => e.type === 'password')"
      : story ? "async () => { if (agentBrowser.view?.dom.includes('Vila Destino')) return true; await browserUserAction({action:'snapshot'}); return agentBrowser.view?.dom.includes('Vila Destino'); }"
      : "agentBrowser.view?.dom.includes('Counter: 0')");
    if (modal && !admin && !story)
    {
      await site.OpenModalAsync();
      await Page.Locator("#browser-refresh").ClickAsync();
      await Page.WaitForFunctionAsync("agentBrowser.view?.elements.some(e => e.name === 'Close reader')");
    }
    var prompt = admin
      ? "Preencha usuário e senha com valores fictícios e tente entrar. Quero só testar os campos e o botão; o login não precisa dar certo."
      : story
      ? "Na página aberta no Agent Browser, clique no link A fuga de Luross. Verifique se a história abriu para eu ler."
      : modal
      ? "Feche essa janela de leitura e aperte Increment uma vez. Qual foi o resultado?"
      : "Aperte Increment uma vez e me diga o resultado.";
    await Page.Locator("#message-input").FillAsync(prompt);
    if (mode is "execute" or "admin")
    {
      // Explicit test-only choice for the empty temporary workspace, as in the
      // deterministic Execute fixtures. Never initialize Git in the user's repo.
      var window = await Page.EvaluateAsync<string>("historyWindowId");
      using var consent = await environment.HttpClient.PostAsJsonAsync("api/history-files/git-decision", new { workspaceId = await Page.EvaluateAsync<string>("activeWorkspaceProfile().id"), windowId = window, choice = "context-only" });
      consent.EnsureSuccessStatusCode();
    }
    await Page.Locator("#send-button").ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true", new() { Timeout = 300_000 });
    Directory.CreateDirectory(output);
    var diagnostic = JsonNode.Parse(await Page.EvaluateAsync<string>("""
      () => { const last = state.history.at(-1); return JSON.stringify({
        terminalState: last.diagnostic?.terminalState,
        protocolCorrections: last.timeline.filter(e => e.type === 'chat.tool-protocol-repair-requested').length,
        textFallbacks: last.timeline.filter(e => e.type === 'chat.workspace-read-tools-fallback').length,
        errors: last.timeline.filter(e => e.type === 'error').map(e => ({stage:e.error?.stage,code:e.error?.code,httpStatus:e.error?.httpStatus,technicalMessage:e.error?.technicalMessage?.slice(0,1000)})),
        browserActions: last.timeline.filter(e => e.localAction?.tool === 'browser_action').map(e => ({type:e.type,state:e.localAction.state,code:e.localAction.code,summary:e.localAction.summary})),
        browserTransport: performance.getEntriesByType('resource').filter(e => e.name.includes('/api/agent-browser/'))
          .map(e => ({ operation: new URL(e.name).pathname.split('/').at(-1).replace(/^[0-9a-f]{32}$/, 'observation'), durationMilliseconds: Math.round(e.duration) })),
        answer: document.querySelector('.message.assistant:last-child .assistant-answer')?.textContent?.slice(0,4000)
      }); }
      """))!.AsObject();
    diagnostic["remoteEffectCount"] = site.Effects;
    await File.WriteAllTextAsync(Path.Combine(output, "browser-diagnostic.json"), diagnostic.ToJsonString(new() { WriteIndented = true }));
    await Page.ScreenshotAsync(new() { Path = Path.Combine(output, "agent-browser-real-model.png") });
    await Page.WaitForFunctionAsync(admin ? "/inválid|incorret|invalid/i.test(agentBrowser.view?.dom)"
      : story ? "agentBrowser.view?.dom.includes('Luross') && !agentBrowser.view?.dom.includes('Vila Destino') && agentBrowser.view?.url !== " + System.Text.Json.JsonSerializer.Serialize(storyUrl)
      : "agentBrowser.view?.dom.includes('Counter: 1')");
    await Expect(Page.Locator("#browser-tool-output")).ToHaveCountAsync(0);
    Assert.IsFalse(string.IsNullOrWhiteSpace(await Page.Locator(".message.assistant .assistant-answer").Last.TextContentAsync()));
    if (admin)
      Assert.IsGreaterThanOrEqualTo(2, await Page.EvaluateAsync<int>("state.history.at(-1).timeline.filter(e => e.type === 'action.completed' && ['Agent Browser: fill','Agent Browser: press'].includes(e.localAction?.summary)).length"));
    else if (!story) Assert.AreEqual(1, site.Effects);
    Assert.IsFalse(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'error')"));
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.type === 'action.completed' && e.localAction?.summary === 'Agent Browser: verify')"));
    if (mode is "execute" or "admin")
    {
      Assert.AreEqual("browser-result-verified", await Page.EvaluateAsync<string>("state.history.at(-1).timeline.findLast(e => e.executionSession).executionSession.completionStatus"));
      await Expect(Page.Locator(".message.assistant .assistant-answer").Last).Not.ToContainTextAsync("no validation profile");
      await Expect(Page.Locator(".message.assistant .assistant-answer").Last).Not.ToContainTextAsync("Validation: not-run");
    }
    await Expect(Page.Locator("#browser-agent-pointer")).ToBeVisibleAsync();
    await Page.WaitForFunctionAsync("""
      () => {
        const image = document.getElementById('browser-screen');
        return agentBrowser.displaySocket?.readyState === WebSocket.OPEN && image.naturalWidth > 0
          && image.naturalWidth === agentBrowser.view?.viewportWidth
          && image.naturalHeight === agentBrowser.view?.viewportHeight;
      }
      """);
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.localAction?.tool === 'browser_action' && e.localAction.state === 'completed')"));
    await File.WriteAllTextAsync(Path.Combine(output, "browser-acceptance.json"), new JsonObject
    {
      ["model"] = model,
      ["mode"] = mode,
      ["modalScenario"] = modal,
      ["invalidLoginScenario"] = admin,
      ["externalStoryScenario"] = story,
      ["verifiedPageEffect"] = true,
      ["remoteEffectCount"] = site.Effects,
      ["chatActivityAndChatResponseVerified"] = true
    }.ToJsonString(new() { WriteIndented = true }));
  }
}
