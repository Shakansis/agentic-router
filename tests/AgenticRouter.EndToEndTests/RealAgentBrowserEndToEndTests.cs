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
  public async Task LocalModelInteractsWithTheHostBrowserThroughSharedComposer()
  {
    var endpoint = Environment.GetEnvironmentVariable("AR_TOOL_REAL_OLLAMA_URL");
    var model = Environment.GetEnvironmentVariable("AR_TOOL_REAL_MODEL");
    var output = Environment.GetEnvironmentVariable("AR_TOOL_REAL_OUTPUT");
    if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(output))
      Assert.Inconclusive("Requires explicit local-model authorization, endpoint, installed model and output directory.");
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
          ["minimumContextTokens"] = 4096,
          ["targetContextTokens"] = 32768,
          ["maximumContextTokens"] = 32768,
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
    await Page.Locator("#thinking-selector").SelectOptionAsync("none");
    await Page.Locator("#new-conversation-tools").ClickAsync();
    await Page.Locator("#open-agent-browser").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.view !== null", null, new() { Timeout = 30_000 });
    await Page.Locator("#browser-address").FillAsync(site.Url);
    await Page.Locator("#browser-navigation button[type=submit]").ClickAsync();
    await Page.WaitForFunctionAsync("agentBrowser.view?.dom.includes('Counter: 0')");
    await Page.Locator("#message-input").FillAsync("Na pagina aberta do Agent Browser, clique uma unica vez no botao Increment usando browser_action com a referencia DOM observada. Verifique na observacao que Counter: 1 apareceu e informe o resultado. Nao altere arquivos nem use outros browsers.");
    await Page.Locator("#send-button").ClickAsync();
    await Expect(Page.Locator(".message.assistant .activity").Last).ToHaveAttributeAsync("data-terminal", "true", new() { Timeout = 300_000 });
    Directory.CreateDirectory(output);
    var diagnostic = JsonNode.Parse(await Page.EvaluateAsync<string>("""
      () => { const last = state.history.at(-1); return JSON.stringify({
        terminalState: last.diagnostic?.terminalState,
        protocolCorrections: last.timeline.filter(e => e.type === 'chat.tool-protocol-repair-requested').length,
        textFallbacks: last.timeline.filter(e => e.type === 'chat.workspace-read-tools-fallback').length,
        errors: last.timeline.filter(e => e.type === 'error').map(e => ({stage:e.error?.stage,code:e.error?.code,httpStatus:e.error?.httpStatus,technicalMessage:e.error?.technicalMessage?.slice(0,1000)})),
        browserActions: last.timeline.filter(e => e.localAction?.tool === 'browser_action').map(e => ({type:e.type,state:e.localAction.state,code:e.localAction.code})),
        answer: document.querySelector('.message.assistant:last-child .assistant-answer')?.textContent?.slice(0,4000)
      }); }
      """))!.AsObject();
    diagnostic["remoteEffectCount"] = site.Effects;
    await File.WriteAllTextAsync(Path.Combine(output, "browser-diagnostic.json"), diagnostic.ToJsonString(new() { WriteIndented = true }));
    await Page.ScreenshotAsync(new() { Path = Path.Combine(output, "agent-browser-real-model.png") });
    await Page.WaitForFunctionAsync("agentBrowser.view?.dom.includes('Counter: 1')");
    await Expect(Page.Locator("#browser-tool-output")).ToHaveCountAsync(0);
    Assert.IsFalse(string.IsNullOrWhiteSpace(await Page.Locator(".message.assistant .assistant-answer").Last.TextContentAsync()));
    Assert.AreEqual(1, site.Effects);
    Assert.IsTrue(await Page.EvaluateAsync<bool>("state.history.at(-1).timeline.some(e => e.localAction?.tool === 'browser_action' && e.localAction.state === 'completed')"));
    await File.WriteAllTextAsync(Path.Combine(output, "browser-acceptance.json"), new JsonObject
    {
      ["model"] = model,
      ["verifiedPageEffect"] = true,
      ["remoteEffectCount"] = site.Effects,
      ["chatActivityAndChatResponseVerified"] = true
    }.ToJsonString(new() { WriteIndented = true }));
  }
}
