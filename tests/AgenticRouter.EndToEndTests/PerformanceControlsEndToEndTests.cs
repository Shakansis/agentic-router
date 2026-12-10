using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;

namespace AgenticRouter.EndToEndTests;

[TestClass]
[DoNotParallelize]
public sealed class PerformanceControlsEndToEndTests : ChatEndToEndTestBase<PerformanceControlsEndToEndTests>
{
  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ModelTestUsesUnsavedDraftAndDisplaysMeasuredThroughput()
  {
    await Page.GotoAsync("/");
    await OpenSettingsAsync();
    var before = await _environment.HttpClient.GetStringAsync("api/settings");
    await Page.Locator("[data-settings-target=inference]").ClickAsync();
    await Page.Locator("#inference-profile-selector").SelectOptionAsync("general-chat");
    await Page.Locator("#inference-temperature").FillAsync("0.37");
    await Page.Locator("#inference-thinking").SelectOptionAsync("disabled");
    await Page.Locator("[data-settings-target=ollama-context]").ClickAsync();
    await Page.Locator("#runtime-performance-model").SelectOptionAsync("qwen3.8:27b-gpu0");
    await Page.Locator("#runtime-draft-mode").SelectOptionAsync("custom");
    await Page.Locator("#runtime-draft-value").FillAsync("4");
    await Page.Locator("#runtime-batch-mode").SelectOptionAsync("custom");
    await Page.Locator("#runtime-batch-value").FillAsync("256");
    await Page.Locator("[data-settings-target=general]").ClickAsync();
    await Page.Locator("#model-test-selector").SelectOptionAsync("qwen3.8:27b-gpu0");
    _environment.FakeOllama.Reset();
    _environment.FakeOllama.DelayNextModelTestResponse(TimeSpan.FromSeconds(3));
    var response = await Page.RunAndWaitForResponseAsync(
      () => Page.Locator("#test-model").ClickAsync(),
      response => response.Url.EndsWith("/api/models/test/stream", StringComparison.Ordinal));
    await Expect(Page.Locator(".model-test-stages [aria-current=step]")).ToHaveTextAsync("Loading model / processing input");
    await Expect(Page.Locator("#model-test-result")).ToContainTextAsync("Waiting for the first generated token");
    await Expect(Page.Locator("#model-test-result")).ToContainTextAsync("1 s elapsed");
    await Expect(Page.Locator("#model-test-result")).ToContainTextAsync("tok/s");
    await Expect(Page.Locator("#model-test-result")).ToContainTextAsync("Selected settings (not saved)");
    await Expect(Page.Locator(".model-test-metrics > div")).ToHaveCountAsync(8);
    var events = (await response.TextAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
      .Select(block => JsonNode.Parse(block[6..])!).ToArray();
    CollectionAssert.AreEqual(new[] { "preparing", "loading-prefill", "generating", "collecting" },
      events.Where(item => item["type"]!.GetValue<string>() == "progress")
        .Select(item => item["progress"]!["stage"]!.GetValue<string>()).Distinct().ToArray());
    Assert.AreEqual("result", events.Last()["type"]!.GetValue<string>());
    var call = _environment.FakeOllama.Requests.Single();
    Assert.AreEqual(0.37, call.Temperature);
    Assert.AreEqual("false", call.Think?.ToLowerInvariant());
    Assert.AreEqual(8192, call.PredictTokens);
    Assert.AreEqual(4, call.DraftTokens);
    Assert.AreEqual(256, call.BatchSize);
    Assert.IsNotNull(call.KeepAlive);
    Assert.IsGreaterThanOrEqualTo(14, await Page.Locator("#model-test-result").EvaluateAsync<double>("el => parseFloat(getComputedStyle(el).fontSize)"));
    Assert.AreEqual(before, await _environment.HttpClient.GetStringAsync("api/settings"));
    await Expect(Page.Locator(".message")).ToHaveCountAsync(0);
    await Page.Locator("#model-test-result").ScreenshotAsync(new()
    {
      Path = Path.Combine(_environment.RepositoryRoot,
      "tests/AgenticRouter.EndToEndTests/TestResults/model-test-progress/model-test.png")
    });
  }

  [TestMethod]
  [DataRow("role")]
  [DataRow("override")]
  [DataRow("provider")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ModelTestExplainsInsufficientSelectedContextWithoutChangingIt(string scope)
  {
    if (scope == "provider")
    {
      var baseline = _environment.BaselineSettings;
      using var configured = await _environment.PutSettingsAsync(baseline with
      {
        Context = baseline.Context with { DefaultContextTokens = 8192, ProviderContextTokens = 8192 },
        Execution = baseline.Execution with { MaxToolOutputTokens = 4096 },
        OllamaRuntime = baseline.OllamaRuntime with
        {
          RoleDefaults = baseline.OllamaRuntime.RoleDefaults.ToDictionary(pair => pair.Key, pair => pair.Value with
          {
            ContextTokens = 8192,
            OutputTokenLimit = Math.Min(4096, pair.Value.OutputTokenLimit)
          })
        }
      });
      configured.EnsureSuccessStatusCode();
    }
    await Page.GotoAsync("/");
    await OpenSettingsAsync();
    var before = await _environment.HttpClient.GetStringAsync("api/settings");
    await Page.Locator("[data-settings-target=ollama-context]").ClickAsync();
    await Page.Locator("#runtime-role-modelTest-contextTokens").FillAsync(scope == "override" ? "16384" : "8192");
    await Page.Locator("#runtime-role-modelTest-outputTokenLimit").FillAsync("512");
    var field = "runtime-role-modelTest-contextTokens";
    if (scope == "override")
    {
      await Page.Locator("#runtime-override-model").EvaluateAsync("element => element.closest('details').open = true");
      await Page.Locator("#runtime-override-model").SelectOptionAsync("qwen3.8:27b-gpu0");
      await Page.Locator("#runtime-override-role").SelectOptionAsync("modelTest");
      await Page.Locator("#runtime-override-context").FillAsync("8192");
      await Page.Locator("#runtime-override-output").FillAsync("512");
      await Page.Locator("#save-runtime-override").ClickAsync();
      field = "runtime-override-context";
    }
    if (scope == "provider")
    {
      await Page.Locator("[data-settings-target=harnesses]").ClickAsync();
      await Page.Locator("#default-context-tokens").FillAsync("8192");
      await Page.Locator("#provider-context-tokens").FillAsync("8192");
      field = "provider-context-tokens";
    }
    await Page.Locator("[data-settings-target=general]").ClickAsync();
    await Page.Locator("#model-test-selector").SelectOptionAsync("qwen3.8:27b-gpu0");
    _environment.FakeOllama.Reset();
    await Page.Locator("#test-model").ClickAsync();
    await Expect(Page.Locator("#model-test-result")).ToContainTextAsync("selected maximum is 8192");
    await Expect(Page.Locator("#model-test-result")).ToContainTextAsync("test again without saving");
    Assert.IsEmpty(_environment.FakeOllama.Requests);
    Assert.AreEqual(before, await _environment.HttpClient.GetStringAsync("api/settings"));
    await Page.Locator("[data-model-test-settings]").ClickAsync();
    await Expect(Page.Locator($"#{field}")).ToBeFocusedAsync();
    await Expect(Page.Locator($"#{field}")).ToHaveValueAsync("8192");
    await Expect(Page.Locator("#runtime-role-modelTest-outputTokenLimit")).ToHaveValueAsync("512");
    Assert.AreEqual(before, await _environment.HttpClient.GetStringAsync("api/settings"));
    await Page.Locator($"#{field}").FillAsync("16384");
    if (scope == "override") await Page.Locator("#save-runtime-override").ClickAsync();
    await Page.Locator("[data-settings-target=general]").ClickAsync();
    await Page.Locator("#test-model").ClickAsync();
    if (scope == "provider")
    {
      // Both ceilings initially match: after raising the provider, the role is the remaining limit.
      await Expect(Page.Locator("#model-test-result")).ToContainTextAsync("selected maximum is 8192");
      await Page.Locator("[data-model-test-settings]").ClickAsync();
      await Expect(Page.Locator("#runtime-role-modelTest-contextTokens")).ToBeFocusedAsync();
      await Page.Locator("#runtime-role-modelTest-contextTokens").FillAsync("16384");
      await Page.Locator("[data-settings-target=general]").ClickAsync();
      await Page.Locator("#test-model").ClickAsync();
    }
    await Expect(Page.Locator("#model-test-result")).ToContainTextAsync("Completed");
    Assert.IsNotEmpty(_environment.FakeOllama.Requests);
    Assert.AreEqual(before, await _environment.HttpClient.GetStringAsync("api/settings"));
    await Expect(Page.Locator("[data-model-test-settings]")).ToHaveCountAsync(0);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ModelTestTimeoutNavigatesToTheSelectedDraftWithoutSaving()
  {
    await Page.GotoAsync("/");
    await OpenSettingsAsync();
    var before = await _environment.HttpClient.GetStringAsync("api/settings");
    await Page.Locator("[data-settings-target=harnesses]").ClickAsync();
    await Page.Locator("#generation-timeout-seconds").FillAsync("1");
    await Page.Locator("[data-settings-target=general]").ClickAsync();
    _environment.FakeOllama.DelayNextModelTestResponse(TimeSpan.FromSeconds(16));
    await Page.Locator("#test-model").ClickAsync();
    await Expect(Page.Locator("#model-test-result")).ToContainTextAsync("exceeded the selected generation timeout");
    await Page.Locator("[data-model-test-settings]").ClickAsync();
    await Expect(Page.Locator("#generation-timeout-seconds")).ToBeFocusedAsync();
    await Expect(Page.Locator("#generation-timeout-seconds")).ToHaveValueAsync("1");
    Assert.AreEqual(before, await _environment.HttpClient.GetStringAsync("api/settings"));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ModelTestCanBeCancelledWhileLoadingWithoutSaving()
  {
    await Page.GotoAsync("/");
    await OpenSettingsAsync();
    var before = await _environment.HttpClient.GetStringAsync("api/settings");
    _environment.FakeOllama.DelayNextModelTestResponse(TimeSpan.FromSeconds(16));
    await Page.Locator("#test-model").ClickAsync();
    await Expect(Page.Locator(".model-test-stages [aria-current=step]")).ToHaveTextAsync("Loading model / processing input");
    await Page.Locator("#close-settings").ClickAsync();
    await OpenSettingsAsync();
    await Expect(Page.Locator(".model-test-stages [aria-current=step]")).ToHaveTextAsync("Loading model / processing input");
    await Page.GetByRole(AriaRole.Button, new() { Name = "Cancel test", Exact = true }).ClickAsync();
    await Expect(Page.Locator("#model-test-result")).ToHaveTextAsync("Model test cancelled.");
    await Expect(Page.Locator("[data-model-test-settings]")).ToHaveCountAsync(0);
    await Expect(Page.Locator("#test-model")).ToBeEnabledAsync();
    Assert.AreEqual(before, await _environment.HttpClient.GetStringAsync("api/settings"));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ComposerControlsShareOneRowAtMaximumWidthAndWrapOnNarrowScreens()
  {
    await Page.SetViewportSizeAsync(1600, 1000);
    await Page.GotoAsync("/");
    foreach (var mode in new[] { "chat", "execute" })
    {
      await Page.Locator($"button[data-mode={mode}]").ClickAsync();
      var model = (await Page.Locator("#model-selector").BoundingBoxAsync())!;
      foreach (var selector in new[] { "#approval-policy", "#composer-options-toggle", "#send-button" })
      {
        var box = (await Page.Locator(selector).BoundingBoxAsync())!;
        Assert.IsLessThan(5f, Math.Abs(model.Y + model.Height / 2 - box.Y - box.Height / 2), selector);
      }
    }
    await Page.Locator(".composer-shell").ScreenshotAsync(new()
    {
      Path = Path.Combine(_environment.RepositoryRoot, "tests/AgenticRouter.EndToEndTests/TestResults/model-test-progress/composer-wide.png")
    });
    await Page.SetViewportSizeAsync(450, 900);
    var modelPicker = (await Page.Locator("#model-selector").BoundingBoxAsync())!;
    var optionsButton = (await Page.Locator("#composer-options-toggle").BoundingBoxAsync())!;
    Assert.IsLessThan(10f, Math.Abs(optionsButton.X - modelPicker.X - modelPicker.Width));
    Assert.IsLessThan(5f, Math.Abs(optionsButton.Y + optionsButton.Height / 2 - modelPicker.Y - modelPicker.Height / 2));
    await Expect(Page.Locator("#thinking-selector")).ToBeHiddenAsync();
    await Page.Locator("#composer-options-toggle").ClickAsync();
    await Expect(Page.Locator("#thinking-selector")).ToBeVisibleAsync();
    await Expect(Page.Locator("#harness-selector")).ToBeVisibleAsync();
    await Expect(Page.Locator("#composer-thinking-tag")).ToHaveCSSAsync("display", "none");
    var popover = (await Page.Locator(".composer-options-popover").BoundingBoxAsync())!;
    Assert.IsTrue(popover.X >= 0 && popover.X + popover.Width <= 450);
    Assert.IsTrue(popover.Y + popover.Height < optionsButton.Y);
    Assert.IsTrue(await Page.Locator(".composer").EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth"));
    await Page.Locator(".composer-shell").ScreenshotAsync(new()
    {
      Path = Path.Combine(_environment.RepositoryRoot, "tests/AgenticRouter.EndToEndTests/TestResults/model-test-progress/composer-narrow.png")
    });
  }

  [TestMethod]
  [DataRow("none", "false")]
  [DataRow("low", "true")]
  [DataRow("medium", "true")]
  [DataRow("high", "true")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ComposerThinkingUsesBooleanModelControl(string effort, string sent)
  {
    _environment.FakeOllama.BooleanThinkingForQwen = true;
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3.8:27b-gpu0");
    await Page.SelectComposerOptionAsync("#thinking-selector", effort);
    _environment.FakeOllama.Reset();
    await SendMessageAsync("Hello");
    var calls = _environment.FakeOllama.Requests.Where(call => call.Model == "qwen3.8:27b-gpu0" && call.Messages.Any(message => message.Role == "user" && message.Content == "Hello")).ToArray();
    Assert.IsNotEmpty(calls);
    Assert.IsTrue(calls.All(call => call.Think?.ToLowerInvariant() == sent));
    await Expect(Page.Locator("#harness-selector")).Not.ToContainTextAsync("Experimental");
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task NonePhaseEffortsSaveAndRoundTrip()
  {
    await Page.GotoAsync("/");
    await OpenSettingsAsync();
    await Page.Locator("[data-settings-target=general]").ClickAsync();
    foreach (var phase in new[] { "plan", "verify", "complete", "recovery" })
      await Page.Locator($"#phase-effort-{phase}").SelectOptionAsync("none");
    await Page.Locator("#save-settings").ClickAsync();
    await Expect(Page.Locator("#save-status")).ToHaveTextAsync("Saved");
    var settings = (await _environment.HttpClient.GetFromJsonAsync<JsonObject>("api/settings"))!;
    foreach (var phase in new[] { "plan", "verify", "complete", "recovery" })
      Assert.AreEqual("none", settings["execution"]!["phaseEffort"]![phase]!.GetValue<string>());
  }
}
