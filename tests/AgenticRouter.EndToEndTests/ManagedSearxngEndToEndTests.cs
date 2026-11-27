using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright.MSTest;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class ManagedSearxngEndToEndTests : PageTest
{
  [TestMethod]
  [Timeout(600_000, CooperativeCancellation = true)]
  public async Task InstalledSearxngStartsWithHostAndRestoresEngineSelection()
  {
    if (Environment.GetEnvironmentVariable("AGENTIC_ROUTER_TEST_MANAGED_SEARXNG") != "1")
      Assert.Inconclusive("Opt in to install the per-user SearXNG runtime and test automatic startup.");
    await using var environment = await TestEnvironment.StartAsync(managedSearxng: true);
    await Page.GotoAsync(environment.BaseUri.ToString());
    await Page.Locator("#open-settings").ClickAsync();
    await Page.Locator("[data-settings-target=providers]").ClickAsync();
    var panel = Page.Locator("section[data-provider=searxng]");
    if (await panel.Locator("[data-setup]").IsVisibleAsync())
    {
      await panel.Locator("[data-setup]").ClickAsync();
      await Expect(panel.Locator("[data-setup]")).ToBeHiddenAsync(new() { Timeout = 480_000 });
    }
    await Expect(Page.Locator("#save-settings")).ToBeDisabledAsync();
    await panel.Locator("[data-filter]").FillAsync("github");
    await panel.GetByRole(Microsoft.Playwright.AriaRole.Checkbox, new() { Name = "GitHub", Exact = true }).CheckAsync();
    await panel.Locator("[data-filter]").FillAsync("duckduckgo");
    await Expect(panel.Locator("[data-count]")).ToHaveTextAsync("1 buscador selecionado");
    await Expect(panel.Locator("[data-chips]")).ToHaveTextAsync("GitHub");
    await Page.Locator("#save-settings").ClickAsync();
    await Expect(panel.Locator("[data-source-note]")).ToContainTextAsync("usa o SearXNG");
    await Page.GotoAsync("about:blank");
    await environment.RestartApplicationAsync();
    // Poll status only. Loading the catalog here could mask a missing startup trigger.
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
    JsonObject status;
    do
    {
      status = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/web-search", timeout.Token))!;
      if ((bool)status["managedRunning"]!) break;
      await Task.Delay(200, timeout.Token);
    } while (true);
    Assert.AreEqual("managed", (string?)status["searxngBaseUrl"]);
    Assert.AreEqual("github", (string?)status["searxngEngines"]![0]);
    var catalog = await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/web-search/searxng/engines?baseUrl=managed");
    Assert.IsTrue(catalog!["engines"]!.AsArray().Any(engine => (string?)engine == "github"));
    Assert.IsFalse(environment.FakeCloud.Requests.Any(request => request.Path == "/ollama/api/web_search"));
  }
}
