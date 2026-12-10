using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;

namespace AgenticRouter.EndToEndTests;

[TestClass]
[DoNotParallelize]
public sealed class StrataEndToEndTests : ChatEndToEndTestBase<StrataEndToEndTests>
{
  private const string ContextRecoveryPrompt = "Create context-recovery.txt containing CONTEXT_RECOVERY_OK.";
  private const string SeppiaWireModel = "qwen4-35b-a3b-dflash2-hybrid";
  private const string SeppiaModel = "seppia::" + SeppiaWireModel;

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SetupVerifiesAnExecutableAndTestsBothServersWithoutInferenceOrPathChanges()
  {
    await using var strata = new StrataServer();
    await using var seppia = new StrataServer(seppia: true);
    await using var environment = await TestEnvironment.StartAsync(prepareDataDirectory: async data =>
    {
      await PrepareSeppiaAsync(data, seppia.BaseUrl);
      var fixtureDir = Path.Combine(data, "seppia-runtime");
      var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
      File.Copy(Path.Combine(fixtureDir, "FakeOllamaCli" + suffix), Path.Combine(fixtureDir, "seppia" + suffix));
    });
    await Page.GotoAsync(environment.BaseUri.ToString());
    await OpenSettingsAsync();
    var seppiaSection = Page.Locator("#settings-seppia");
    await seppiaSection.GetByText("Managed Seppia profile", new() { Exact = true }).ClickAsync();
    var executable = Path.Combine(environment.DataDirectory, "seppia-runtime",
      OperatingSystem.IsWindows() ? "seppia.exe" : "seppia");
    await seppiaSection.GetByLabel("Seppia executable").FillAsync(executable);
    await seppiaSection.GetByRole(AriaRole.Button, new() { Name = "Verify Seppia executable" }).ClickAsync();
    await Expect(seppiaSection.Locator("[data-engine-result='executable']")).ToHaveTextAsync(
      "Version 0.5.0. Directory is outside the user PATH.");
    if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
    {
      await seppiaSection.GetByRole(AriaRole.Button, new() { Name = "Add to user PATH" }).ClickAsync();
      await Expect(Page.Locator("#app-modal")).ToBeVisibleAsync();
      await Page.Locator("#app-modal-cancel").ClickAsync();
      await Expect(seppiaSection.Locator("[data-engine-result='executable']")).ToContainTextAsync("outside the user PATH");
      using var denied = await environment.HttpClient.PostAsJsonAsync("api/setup/engines/seppia/user-path",
        new { path = executable, confirmed = false });
      Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
    }

    await seppiaSection.GetByLabel("Seppia connection").SelectOptionAsync("external");
    await seppiaSection.GetByLabel("Seppia URL").FillAsync(seppia.BaseUrl);
    await seppiaSection.GetByLabel("Fallback context tokens").FillAsync("131072");
    await seppiaSection.GetByRole(AriaRole.Button, new() { Name = "Test Seppia server" }).ClickAsync();
    await Expect(seppiaSection.Locator("[data-engine-result='test']")).ToContainTextAsync(SeppiaModel + " · 500,000 tokens");
    var strataSection = Page.Locator("#settings-strata");
    await strataSection.GetByLabel("Strata connection").SelectOptionAsync("external");
    await strataSection.GetByLabel("Strata URL").FillAsync(strata.BaseUrl);
    await strataSection.GetByRole(AriaRole.Button, new() { Name = "Test Strata server" }).ClickAsync();
    await Expect(strataSection.Locator("[data-engine-result='test']")).ToContainTextAsync("strata::alpha:latest · 16,384 tokens");
    await Page.RunAndWaitForResponseAsync(() => Page.Locator("#save-settings").ClickAsync(),
      response => response.Request.Method == "PUT" && response.Url.EndsWith("/api/settings", StringComparison.Ordinal));
    var saved = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/settings"))!;
    Assert.AreEqual(seppia.BaseUrl, saved["seppiaUrl"]!.GetValue<string>());
    Assert.AreEqual(strata.BaseUrl, saved["strataUrl"]!.GetValue<string>());
    Assert.AreEqual(0, strata.GenerationCalls);
    Assert.AreEqual(0, seppia.GenerationCalls);
    Assert.AreEqual(0, strata.ResidencyMutations);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ExternalSeppiaRejectsOnlyIncompatibleContextOverridesAndKeepsTheWireModel()
  {
    await using var seppia = new StrataServer(seppia: true);
    var settings = await GetSettingsJsonAsync();
    settings["seppiaUrl"] = seppia.BaseUrl;
    settings["seppiaContextTokens"] = 131_072;
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync(SeppiaModel);
    await Page.Locator("#composer-options-toggle").ClickAsync();
    await Expect(Page.Locator("#context-window-slider")).ToBeDisabledAsync();
    await Expect(Page.Locator("#context-window-value")).ToHaveTextAsync("500,000 tokens");
    await Expect(Page.Locator("#context-window-default")).ToHaveTextAsync("Fixed by the Seppia server.");
    var workspace = (await _environment.HttpClient.GetFromJsonAsync<JsonObject>("api/workspaces"))!;
    async Task<JsonObject[]> Turn(int window, string message)
    {
      using var response = await _environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
      {
        workspaceId = workspace["activeWorkspaceId"]!.GetValue<string>(),
        model = SeppiaModel,
        message,
        harness = "native",
        interactionMode = "chat",
        contextWindowOverrideTokens = window
      });
      response.EnsureSuccessStatusCode();
      return ParseSseEvents(await response.Content.ReadAsStringAsync());
    }
    var rejected = await Turn(131_072, "Say ready.");
    Assert.AreEqual("error", rejected.Last()["type"]!.GetValue<string>());
    StringAssert.Contains(rejected.Last().ToJsonString(), "context-override-unavailable");
    Assert.AreEqual(0, seppia.GenerationCalls);
    var streamed = await Turn(500_000, "Say ready.");
    Assert.AreEqual("response.completed", streamed.Last()["type"]!.GetValue<string>());
    Assert.AreEqual(SeppiaWireModel, seppia.ModelOnWire);
    Assert.IsTrue(seppia.StreamOnWire);
    Assert.AreEqual(1, seppia.GenerationCalls);
    Assert.AreEqual(0, seppia.ResidencyMutations);

    var interrupted = await Turn(500_000, "SEPPIA_TRUNCATED_STREAM_FIXTURE");
    Assert.AreEqual("error", interrupted.Last()["type"]!.GetValue<string>());
    Assert.AreEqual("seppia-stream-incomplete", interrupted.Last()["error"]!["code"]!.GetValue<string>());
  }

  [TestMethod]
  [DataRow(true)]
  [DataRow(false)]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SelectsStrataWithoutChangingTheOllamaModelAndStreamsItsAnswer(bool loaded)
  {
    await using var strata = new StrataServer(loaded: loaded);
    var settings = await GetSettingsJsonAsync();
    settings["strataUrl"] = strata.BaseUrl;
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    await Expect(Page.Locator("#model-selector option[value='strata::alpha:latest']")).ToContainTextAsync("alpha:latest (Strata)");
    await Expect(Page.Locator("#model-selector option[value='alpha:latest']")).ToHaveCountAsync(1);
    Assert.AreEqual(0, strata.GenerationCalls);

    await Page.Locator("#model-selector").SelectOptionAsync("strata::alpha:latest");
    await Page.Locator("#composer-options-toggle").ClickAsync();
    await Expect(Page.Locator("#context-window-label")).ToHaveTextAsync("Runtime context window");
    await Expect(Page.Locator("#context-window-value")).ToHaveTextAsync("16,384 tokens");
    await Expect(Page.Locator("#context-window-slider")).ToBeDisabledAsync();
    await Page.Locator("#composer-options-toggle").ClickAsync();
    await SendMessageAsync("Report the selected runtime.");
    await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Answer streamed by Strata.");
    Assert.AreEqual("alpha:latest", strata.ModelOnWire);
    Assert.IsTrue(strata.StreamOnWire);
    Assert.AreEqual(1, strata.GenerationCalls);
    Assert.AreEqual(loaded ? 0 : 1, strata.ResidencyMutations,
      "An unloaded external model may be loaded through the provider API.");
    Assert.IsFalse(_environment.FakeOllama.Requests.Any(request => request.Messages.Any(message =>
      message.Content.Contains("Report the selected runtime.", StringComparison.Ordinal))));
  }

  [TestMethod]
  [DataRow("strata", "strata::alpha:latest", "native")]
  [DataRow("seppia", "seppia::qwen4-35b-a3b-dflash2-hybrid", "qwen-code")]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task SupervisionCheckpointRestoresLocalRuntimeWorkerAndCloudSupervisor(string provider, string model, string harness)
  {
    const string supervisor = "openai::gpt-6-sol";
    await using var server = new StrataServer();
    await using var environment = provider == "seppia"
      ? await TestEnvironment.StartAsync(prepareDataDirectory: data => PrepareSeppiaAsync(data, server.BaseUrl))
      : await TestEnvironment.StartAsync();
    using var key = await environment.HttpClient.PutAsJsonAsync("api/cloud-providers/openai/key",
      new { apiKey = "sk-local-runtime-checkpoint-test" });
    key.EnsureSuccessStatusCode();
    using var refreshed = await environment.HttpClient.PostAsync("api/cloud-providers/openai/models/refresh", null);
    Assert.AreEqual(HttpStatusCode.OK, refreshed.StatusCode, await refreshed.Content.ReadAsStringAsync());
    var settings = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/settings"))!;
    settings["supervisorModel"] = supervisor;
    if (provider == "strata") settings["strataUrl"] = server.BaseUrl;
    using var saved = await environment.HttpClient.PutAsJsonAsync("api/settings", settings);
    Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode, await saved.Content.ReadAsStringAsync());
    var workspace = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/workspaces"))!;
    var workspaceId = workspace["activeWorkspaceId"]!.GetValue<string>();
    using var history = await environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspaceId}/history", new { enabled = true });
    history.EnsureSuccessStatusCode();

    using var prepared = await environment.HttpClient.PostAsJsonAsync("api/supervision/runs/prepare", new
    {
      workspaceId,
      model,
      harness,
      objective = "Preserve the selected runtime and Supervisor in the checkpoint.",
      browserSessionId = Guid.NewGuid().ToString("N"),
      approvalPolicy = "ask",
      resumePolicy = "manual"
    });
    Assert.AreEqual(HttpStatusCode.Accepted, prepared.StatusCode, await prepared.Content.ReadAsStringAsync());
    var runId = (await prepared.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<string>();
    await environment.RestartApplicationAsync();

    var restored = (await environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/supervision/runs/{runId}"))!;
    var route = restored["route"]!;
    Assert.AreEqual(provider, (string?)route["provider"]);
    Assert.AreEqual(model, (string?)route["model"]);
    Assert.AreEqual(harness, (string?)route["harness"]);
    Assert.AreEqual(supervisor, (string?)route["supervisorModel"]);
    if (harness == "qwen-code") Assert.AreEqual("native", (string?)route["supervisorHarness"]);
    using var replay = await environment.HttpClient.GetAsync($"api/supervision/runs/{runId}/events?follow=false");
    replay.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await replay.Content.ReadAsStringAsync());
    Assert.IsTrue(events.Any(item => (string?)item["type"] == "supervision.recovery-eligible"), restored.ToJsonString());
    Assert.AreNotEqual("supervision-recovery-route-ineligible", (string?)restored["waitCode"]);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task OversizedResumeBodyOverHttp2ReturnsActionableJson()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var h2 = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
    listener.Stop();
    await using var environment = await TestEnvironment.StartAsync(http2Endpoint: h2);
    await Page.GotoAsync(environment.BaseUri.ToString());
    using var client = new HttpClient { BaseAddress = h2 };
    using var request = new HttpRequestMessage(HttpMethod.Post, $"api/supervision/runs/{Guid.NewGuid():N}/resume")
    {
      Version = HttpVersion.Version20,
      VersionPolicy = HttpVersionPolicy.RequestVersionExact,
      Content = new StringContent("{\"browserSessionId\":\"test\",\"history\":[{\"role\":\"user\",\"content\":\""
        + new string('x', 30_000_000) + "\"}]}", Encoding.UTF8, "application/json")
    };
    using var response = await client.SendAsync(request);
    Assert.AreEqual(HttpVersion.Version20, response.Version);
    Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    var error = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    Assert.AreEqual("request-body-too-large", (string?)error["code"]);
    StringAssert.Contains((string)error["message"]!, "Reduce the attachments or text");
    Assert.IsFalse(string.IsNullOrWhiteSpace((string?)error["traceId"]));
    Assert.HasCount(0, environment.FakeOllama.Requests);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task GeneralSettingsShowModelsAndRoutesUnderTheirLocalProvider()
  {
    await using var strata = new StrataServer();
    await using var seppia = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, seppia.BaseUrl));
    var settings = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/settings"))!;
    settings["strataUrl"] = strata.BaseUrl;
    settings["defaultModel"] = "strata::alpha:latest";
    settings["intentions"]!["software-development"]!["model"] = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    settings["intentions"]!["documentation"]!["model"] = "alpha:latest";
    using var saved = await environment.HttpClient.PutAsJsonAsync("api/settings", settings);
    Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode, await saved.Content.ReadAsStringAsync());

    await Page.GotoAsync(environment.BaseUri.ToString());
    await OpenSettingsAsync();

    var ollamaModels = Page.Locator("#model-diagnostics-list");
    await Expect(ollamaModels).ToContainTextAsync("documentation · primary");
    await Expect(ollamaModels).Not.ToContainTextAsync("strata::");
    await Expect(ollamaModels).Not.ToContainTextAsync("seppia::");

    var strataUrl = Page.GetByLabel("Strata URL");
    await Expect(strataUrl).ToBeVisibleAsync();
    await Expect(strataUrl).ToHaveValueAsync(strata.BaseUrl);
    await Expect(Page.Locator("#settings-strata > .settings-grid + .provider-health-heading"))
      .ToContainTextAsync("Models");
    await Expect(Page.Locator("#settings-strata summary")).ToHaveTextAsync("Installation paths");
    var strataDefault = Page.Locator("#strata-model-list .model-diagnostic-row", new() { HasText = "Default" });
    await Expect(strataDefault).ToContainTextAsync("alpha:latest");
    await Expect(strataDefault).ToContainTextAsync("Installed");
    await Expect(Page.Locator("#strata-model-list")).ToContainTextAsync("general-chat · primary");
    await Expect(Page.Locator("#strata-model-list li:not(.model-diagnostic-row)")).ToHaveCountAsync(0);

    var seppiaRoute = Page.Locator("#seppia-model-list .model-diagnostic-row",
      new() { HasText = "software-development · primary" });
    await Expect(seppiaRoute).ToContainTextAsync("Seppia DFlash2 Hybrid");
    await Expect(seppiaRoute).ToContainTextAsync("Installed");
    await Expect(Page.Locator("#seppia-model-list li")).ToHaveCountAsync(1);
    Assert.AreEqual(0, strata.GenerationCalls);
    Assert.AreEqual(0, seppia.GenerationCalls);
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task DiscoversAnUnloadedInstalledProfileAndStartsItsManagedEndpointOnSelection()
  {
    await using var strata = new StrataServer(loaded: false);
    var executableName = OperatingSystem.IsWindows() ? "FakeOllamaCli.exe" : "FakeOllamaCli";
    var source = Environment.GetEnvironmentVariable("AGENTIC_ROUTER_E2E_FAKE_OLLAMA_PATH")
      ?? Path.Combine(_environment.RepositoryRoot, "tests", "FakeOllamaCli", "bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net10.0", executableName);
    var directory = Path.Combine(_environment.DataDirectory, "strata-fixture");
    Directory.CreateDirectory(directory);
    foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!, "FakeOllamaCli*"))
      File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
    var executable = Path.Combine(directory, executableName);
    var path = Path.Combine(directory, "strata-test.json");
    var config = Encoding.UTF8.GetBytes("""{"model_name":"alpha:latest","backend":"cuda","gpu":0,"lazy_load":true}""");
    await File.WriteAllBytesAsync(path, config);
    await File.WriteAllTextAsync(Path.ChangeExtension(executable, ".forward-url"), strata.BaseUrl);
    await File.WriteAllTextAsync(Path.ChangeExtension(executable, ".strata-catalog.json"), JsonSerializer.Serialize(new
    {
      models = new[] { new { id = "test-profile", name = "Installed alpha", source_config = path,
        source_sha256 = Convert.ToHexString(SHA256.HashData(config)), component_status = "present", context_tokens = 16384 } }
    }));
    var settings = await GetSettingsJsonAsync();
    settings["strataCliPath"] = executable;
    settings["strataInstallDirectory"] = directory;
    using (var saved = await PutSettingsJsonAsync(settings)) saved.EnsureSuccessStatusCode();
    await Page.GotoAsync("/");
    var model = (await _environment.HttpClient.GetFromJsonAsync<JsonObject>("api/models"))!["models"]!.AsArray()
      .Single(item => item!["provider"]!.GetValue<string>() == "strata")!["name"]!.GetValue<string>();
    // Recreate a ready file left behind by a worker which has already exited.
    var digest = Convert.ToHexString(SHA256.HashData(config));
    var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(model + "\n" + digest)));
    var port = 37_000 + Convert.ToUInt32(identity[..8], 16) % 1_000;
    var stateDirectory = Path.Combine(_environment.DataDirectory, "strata-runtime");
    Directory.CreateDirectory(stateDirectory);
    await File.WriteAllTextAsync(Path.Combine(stateDirectory, identity + ".json"), """{"instance_id":"stale-worker"}""");
    await _environment.RestartApplicationAsync();
    await Page.GotoAsync("/");
    await Expect(Page.Locator("#model-selector option").Filter(new() { HasText = "Installed alpha" })).ToHaveCountAsync(1);
    await OpenSettingsAsync();
    var installedModels = Page.Locator("#strata-model-list li");
    await Expect(installedModels).ToHaveCountAsync(1);
    await Expect(installedModels).ToContainTextAsync("Installed alpha");
    await Expect(Page.Locator("#strata-cli-path")).ToBeHiddenAsync();
    await Expect(Page.Locator("#seppia-model-status")).ToHaveTextAsync("No Seppia models found.");
    var refresh = Page.GetByRole(AriaRole.Button, new() { Name = "Refresh Strata models" });
    await Expect(refresh).ToBeEnabledAsync();
    await Page.RunAndWaitForResponseAsync(() => refresh.ClickAsync(),
      response => response.Url.EndsWith("/api/models", StringComparison.Ordinal));
    await Expect(installedModels).ToContainTextAsync("Installed alpha");
    await Page.Locator("#close-settings").ClickAsync();
    Assert.AreEqual(0, strata.ResidencyMutations);
    Assert.AreEqual(0, strata.GenerationCalls);
    Assert.IsFalse(_environment.ApiOutput.Contains($"127.0.0.1:{port}/v1/telemetry", StringComparison.Ordinal),
      "Passive discovery must skip the ready file of a stopped worker.");
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    await SendMessageAsync("Run the installed model.");
    await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Answer streamed by Strata.");
    Assert.AreEqual(1, strata.ResidencyMutations);
    Assert.AreEqual(1, strata.GenerationCalls);
    Assert.IsTrue(strata.StreamOnWire);
  }

  [TestMethod]
  [DataRow("qwen-code", false)]
  [DataRow("codex", false)]
  [DataRow("claude-code", false)]
  [DataRow("opencode", false)]
  [DataRow("qwen-code", true)]
  [DataRow("codex", true)]
  [DataRow("claude-code", true)]
  [DataRow("opencode", true)]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task SeppiaUsesTheSelectedConnectionAndWindowThroughExternalHarness(string harness, bool externalServer)
  {
    var window = externalServer ? 500_000 : 196_608;
    await using var provider = new StrataServer(seppia: externalServer);
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, provider.BaseUrl),
      seppiaLoopbackPort: externalServer ? new Uri(provider.BaseUrl).Port : null);
    if (externalServer)
    {
      var settings = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/settings"))!;
      settings["seppiaUrl"] = provider.BaseUrl;
      using var saved = await environment.HttpClient.PutAsJsonAsync("api/settings", settings);
      saved.EnsureSuccessStatusCode();
    }
    await Page.GotoAsync(environment.BaseUri.ToString());
    await Page.Locator("#model-selector").SelectOptionAsync(SeppiaModel);
    await SetExecuteModeAsync("auto");
    await Page.Locator("#composer-options-toggle").ClickAsync();
    await Page.Locator("#harness-selector").SelectOptionAsync(harness);
    var slider = Page.Locator("#context-window-slider");
    if (externalServer) await Expect(slider).ToBeDisabledAsync();
    else
    {
      await Expect(slider).ToBeEnabledAsync();
      await slider.FillAsync(window.ToString());
      await Expect(slider).ToHaveAttributeAsync("aria-valuetext", "196,608 tokens");
    }
    await Page.Locator("#composer-options-toggle").ClickAsync();
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator("[data-send-strategy='direct']").ClickAsync();

    var stream = await Page.RunAndWaitForResponseAsync(async () =>
    {
      await Page.Locator("#message-input").FillAsync("Seppia harness context fixture. Describe the workspace briefly without changing files.");
      await Page.Locator("#send-button").ClickAsync();
      await Page.GetByRole(AriaRole.Button, new() { Name = "Continue without file rollback", Exact = true }).ClickAsync();
    }, response => response.Request.Method == "POST" && response.Url.EndsWith("/api/chat/stream", StringComparison.Ordinal));

    var events = ParseSseEvents(await stream.TextAsync());
    var last = events.Last();
    Assert.AreEqual("response.completed", last["type"]?.GetValue<string>(), last.ToJsonString());
    Assert.IsTrue(events.Any(item => item["type"]?.GetValue<string>() == "context.usage"
      && item["contextUsage"]?["effectiveLimitTokens"]?.GetValue<int>() == window));
    Assert.AreEqual(1, provider.GenerationCalls);
    var marker = Path.Combine(environment.DataDirectory, "seppia-runtime", "seppia-window.json");
    if (externalServer)
    {
      Assert.AreEqual(SeppiaWireModel, provider.ModelOnWire);
      Assert.IsFalse(File.Exists(marker), "An existing server must bypass the managed process path.");
    }
    else
    {
      StringAssert.StartsWith(provider.ModelOnWire!, "seppia-");
      var worker = JsonNode.Parse(await File.ReadAllTextAsync(marker))!;
      Assert.AreEqual(window, worker["tokens"]!.GetValue<int>());
    }
  }

  [TestMethod]
  [DataRow("chat")]
  [DataRow("execute")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SeppiaSendsComposerImagesLocallyWithoutCloudApproval(string mode)
  {
    const string model = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    await using var responses = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, responses.BaseUrl));
    await Page.GotoAsync(environment.BaseUri.ToString());
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    if (mode == "execute")
    {
      await SetExecuteModeAsync("auto");
      await Page.Locator("#send-strategy-toggle").ClickAsync();
      await Page.Locator("[data-send-strategy='direct']").ClickAsync();
    }

    var cloudApprovals = 0;
    Page.Request += (_, request) =>
    {
      if (request.Url.EndsWith("/api/privacy/cloud-images/approve", StringComparison.Ordinal))
        Interlocked.Increment(ref cloudApprovals);
    };
    await Expect(Page.Locator("#attach-image")).ToBeEnabledAsync();
    await Page.Locator("#image-input").SetInputFilesAsync(new FilePayload
    {
      Name = "seppia-vision.png",
      MimeType = "image/png",
      Buffer = Convert.FromBase64String(png)
    });
    await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Remove seppia-vision.png" })).ToBeVisibleAsync();

    var response = await Page.RunAndWaitForResponseAsync(async () =>
    {
      await Page.Locator("#message-input").FillAsync("Describe the attached image without writing files.");
      await Page.Locator("#send-button").ClickAsync();
      if (mode == "execute")
        await Page.GetByRole(AriaRole.Button, new() { Name = "Continue without file rollback", Exact = true }).ClickAsync();
    }, result => result.Request.Method == "POST" && result.Url.EndsWith("/api/chat/stream", StringComparison.Ordinal));

    var events = ParseSseEvents(await response.TextAsync());
    Assert.AreEqual("response.completed", events.Last()["type"]?.GetValue<string>(),
      events.Last()["message"]?.GetValue<string>());
    Assert.AreEqual($"data:image/png;base64,{png}", responses.ImageUrlOnWire);
    Assert.AreEqual(0, Volatile.Read(ref cloudApprovals));
    await Expect(Page.Locator("#app-modal")).ToBeHiddenAsync();
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public Task ExecuteRecoversFromSeppiaContextOverflow() =>
    AssertContextRecoveryAsync("seppia", "prompt has 143447 tokens; the model context is 131072", false, false);

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task SeppiaReportsHowMuchMandatoryInputExceedsTheWindowWithoutSendingIt()
  {
    await using var server = new StrataServer(scenario: new ContextScenario(null, false, false));
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, server.BaseUrl));
    var workspace = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/workspaces"))!;
    var settings = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/settings"))!;
    settings["context"]!["defaultContextTokens"] = 131_072;
    settings["context"]!["providerContextTokens"] = 131_072;
    using (var saved = await environment.HttpClient.PutAsJsonAsync("api/settings", settings))
      saved.EnsureSuccessStatusCode();

    using var response = await environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
    {
      workspaceId = workspace["activeWorkspaceId"]!.GetValue<string>(),
      model = "seppia::qwen4-35b-a3b-dflash2-hybrid",
      message = "Use this entire current input to write a summary. " + new string('x', 32_000),
      contextWindowOverrideTokens = 8_192,
      harness = "native",
      executionStrategy = "direct",
      interactionMode = "execute",
      approvalPolicy = "auto",
      browserSessionId = "browser-mandatory-context"
    });
    response.EnsureSuccessStatusCode();
    var events = ParseSseEvents(await response.Content.ReadAsStringAsync());
    var exhausted = events.SingleOrDefault(entry => entry["type"]?.GetValue<string>() == "request-context-exhausted");
    var terminalMessage = events.LastOrDefault()?["message"]?.GetValue<string>() ?? string.Empty;
    Assert.IsNotNull(exhausted, terminalMessage[..Math.Min(180, terminalMessage.Length)]);

    Assert.Contains("larger window or split the input", exhausted["message"]!.GetValue<string>());
    var fit = exhausted["incidentContextFit"]!;
    Assert.IsGreaterThan(fit["maximumContextTokens"]!.GetValue<int>(), fit["estimatedInputTokens"]!.GetValue<int>());
    Assert.IsFalse(events.Any(entry => entry["type"]?.GetValue<string>() == "request-context-compaction-retry"));
    Assert.AreEqual(0, server.GenerationCalls);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SeppiaSliderAndHostRespectTheModelsExactDeclaredWindow()
  {
    const string model = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    const int declaredWindow = 700001;
    var cancellationToken = TestContext.CancellationToken;
    await using var responses = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, responses.BaseUrl, declaredWindow));
    await Page.GotoAsync(environment.BaseUri.ToString());
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    await Page.Locator("#composer-options-toggle").ClickAsync();
    var slider = Page.Locator("#context-window-slider");
    await slider.PressAsync("End");
    await Expect(slider).ToHaveAttributeAsync("aria-valuetext", "700,001 tokens");
    await Expect(Page.Locator("#context-window-default")).ToContainTextAsync("Max 700,001");

    var workspace = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/workspaces", cancellationToken))!;
    using var rejected = await environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
    {
      model,
      workspaceId = workspace["activeWorkspaceId"]!.GetValue<string>(),
      message = "Report the context window.",
      contextWindowOverrideTokens = declaredWindow + 1
    }, cancellationToken);
    var events = ParseSseEvents(await rejected.Content.ReadAsStringAsync(cancellationToken));
    var error = events.Single(item => item["type"]?.GetValue<string>() == "error")["error"]!;
    Assert.AreEqual("context-override-out-of-range", error["stage"]?.GetValue<string>());
    Assert.AreEqual(0, responses.GenerationCalls);
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task ComposerRestoresSeppiaWindowAfterHostRestartAndKeepsUnsentChanges()
  {
    const string model = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    await using var server = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, server.BaseUrl));
    var workspace = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/workspaces"))!;
    var workspaceId = (string)workspace["activeWorkspaceId"]!;
    using var enabled = await environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspaceId}/history", new { enabled = true });
    enabled.EnsureSuccessStatusCode();

    await Page.GotoAsync(environment.BaseUri.ToString());
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    var options = Page.Locator("#composer-options-toggle");
    var slider = Page.Locator("#context-window-slider");
    await options.ClickAsync();
    await slider.FillAsync("705372");
    await options.ClickAsync();
    await SendMessageAsync("Keep my selected window in this conversation.");
    var id = await Page.EvaluateAsync<string>("() => state.conversationSessionId");
    var session = (await environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/sessions/{id}?workspaceId={workspaceId}"))!;
    Assert.AreEqual(705372, (int?)session["composerContextWindow"]?["tokens"]);
    await Page.EvaluateAsync("key => localStorage.removeItem(key)", $"agentic-router.context-window.{workspaceId}.{id}");

    async Task ReopenAsync()
    {
      await Page.ReloadAsync();
      await Page.Locator("#recent-sessions").EvaluateAsync("element => element.open = true");
      await Page.Locator($".session-entry[data-session-id='{id}'] .session-entry-content").ClickAsync();
      await Expect(Page.Locator("#model-selector")).ToHaveValueAsync(model);
      await options.ClickAsync();
    }

    await environment.RestartApplicationAsync();
    await ReopenAsync();
    await Expect(slider).ToHaveAttributeAsync("aria-valuetext", "705,372 tokens");
    await slider.FillAsync("680000");
    await ReopenAsync();
    await Expect(slider).ToHaveAttributeAsync("aria-valuetext", "680,000 tokens");
    await Page.Locator("#context-window-reset").ClickAsync();
    await ReopenAsync();
    await Expect(slider).ToHaveAttributeAsync("aria-valuetext", "131,072 tokens");
    await options.ClickAsync();
    await SendMessageAsync("Save the default for this conversation.");
    session = (await environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/sessions/{id}?workspaceId={workspaceId}"))!;
    Assert.AreEqual(model, (string?)session["composerContextWindow"]?["model"]);
    Assert.IsNull(session["composerContextWindow"]?["tokens"]);
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task ComposerRecoversAnOlderConversationsSeppiaWindowFromItsSupervisionRoute()
  {
    const string model = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    await using var server = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, server.BaseUrl));
    var workspace = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/workspaces"))!;
    var workspaceId = (string)workspace["activeWorkspaceId"]!;
    using var enabled = await environment.HttpClient.PutAsJsonAsync($"api/workspaces/{workspaceId}/history", new { enabled = true });
    enabled.EnsureSuccessStatusCode();

    var id = Guid.NewGuid().ToString("N");
    using var saved = await environment.HttpClient.PutAsJsonAsync("api/sessions/current", new
    {
      sessionId = id,
      messages = new[] { new { role = "user", content = "Keep the recovered context window." } },
      interactionMode = "execute",
      selectedModel = model,
      harness = "qwen-code",
      state = "completed"
    });
    saved.EnsureSuccessStatusCode();
    using var prepared = await environment.HttpClient.PostAsJsonAsync("api/supervision/runs/prepare", new
    {
      model,
      workspaceId,
      conversationSessionId = id,
      browserSessionId = Guid.NewGuid().ToString("N"),
      objective = "Keep the recovered context window.",
      harness = "qwen-code",
      contextWindowOverrideTokens = 705372
    });
    Assert.AreEqual(HttpStatusCode.Accepted, prepared.StatusCode, await prepared.Content.ReadAsStringAsync());

    await Page.GotoAsync(environment.BaseUri.ToString());
    await Page.Locator("#recent-sessions").EvaluateAsync("element => element.open = true");
    await Page.Locator($".session-entry[data-session-id='{id}'] .session-entry-content").ClickAsync();
    await Page.Locator("#composer-options-toggle").ClickAsync();
    await Expect(Page.Locator("#context-window-slider")).ToHaveAttributeAsync("aria-valuetext", "705,372 tokens");
    Assert.AreEqual(0, server.GenerationCalls);
  }

  [TestMethod]
  [Timeout(90_000, CooperativeCancellation = true)]
  public async Task ComposerOptionsApplySeppiaWindowToChatExecuteAndReset()
  {
    const string model = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    var cancellationToken = TestContext.CancellationToken;
    await using var responses = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, responses.BaseUrl));
    var marker = Path.Combine(environment.DataDirectory, "seppia-runtime", "seppia-window.json");
    async Task<(int Pid, int Tokens)> GetWorkerAsync()
    {
      var result = JsonNode.Parse(await File.ReadAllTextAsync(marker, cancellationToken))!;
      return (result["pid"]!.GetValue<int>(), result["tokens"]!.GetValue<int>());
    }

    var options = Page.Locator("#composer-options-toggle");
    var slider = Page.Locator("#context-window-slider");
    await Page.GotoAsync(environment.BaseUri.ToString());
    await Expect(Page.Locator("#context-window-badge")).ToBeHiddenAsync();
    await options.ClickAsync();
    await Expect(slider).ToBeVisibleAsync();
    await Expect(slider).ToBeDisabledAsync();
    await Expect(Page.Locator("#context-window-default")).ToContainTextAsync("Select a Seppia model");
    await options.ClickAsync();
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    await Expect(Page.Locator("#composer-harness-tag")).ToHaveTextAsync("Native");
    await Expect(slider).ToBeHiddenAsync();
    await SendMessageAsync("Start with the profile's normal window.");
    var original = await GetWorkerAsync();
    Assert.AreEqual(131072, original.Tokens);

    await options.ClickAsync();
    await Expect(Page.Locator("#harness-selector")).ToBeVisibleAsync();
    await Expect(slider).ToBeEnabledAsync();
    await Page.Locator("#thinking-selector").SelectOptionAsync("medium");
    await slider.PressAsync("End");
    await Expect(slider).ToHaveAttributeAsync("aria-valuetext", "1,048,576 tokens");
    await slider.EvaluateAsync("slider => { slider.value = '819200'; slider.dispatchEvent(new Event('input', { bubbles: true })); }");
    await Expect(slider).ToHaveAttributeAsync("aria-valuetext", "819,200 tokens");
    await Expect(Page.Locator("#composer-thinking-tag")).ToHaveTextAsync("Thinking · Medium");
    await options.ClickAsync();
    await SendMessageAsync("SEPPIA_WINDOW_HISTORY_MARKER " + new string('x', 431000));
    var expanded = await GetWorkerAsync();
    Assert.AreEqual(819200, expanded.Tokens);
    Assert.AreNotEqual(original.Pid, expanded.Pid);

    await SetExecuteModeAsync("auto");
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator("[data-send-strategy='direct']").ClickAsync();
    var execute = await Page.RunAndWaitForResponseAsync(async () =>
    {
      await Page.Locator("#message-input").FillAsync("Summarize the previous message without writing files.");
      await Page.Locator("#send-button").ClickAsync();
      await Page.GetByRole(AriaRole.Button, new() { Name = "Continue without file rollback", Exact = true }).ClickAsync();
    }, response => response.Request.Method == "POST" && response.Url.EndsWith("/api/chat/stream", StringComparison.Ordinal));
    var events = ParseSseEvents(await execute.TextAsync());
    Assert.IsTrue(events.Any(item => item["type"]?.GetValue<string>() == "response.completed"));
    Assert.IsTrue(events.Any(item => item["type"]?.GetValue<string>() == "context.usage"
      && item["contextUsage"]?["effectiveLimitTokens"]?.GetValue<int>() == 819200));
    Assert.IsTrue(responses.OverrideHistoryReachedExecute, "The Host must budget prior messages using the requested window.");
    Assert.AreEqual(expanded, await GetWorkerAsync());

    var workspace = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/workspaces", cancellationToken))!;
    using var prepared = await environment.HttpClient.PostAsJsonAsync("api/supervision/runs/prepare", new
    {
      model,
      workspaceId = workspace["activeWorkspaceId"]!.GetValue<string>(),
      browserSessionId = Guid.NewGuid().ToString("N"),
      objective = "Review the existing workspace in bounded steps.",
      harness = "native",
      contextWindowOverrideTokens = 819200
    }, cancellationToken);
    Assert.AreEqual(HttpStatusCode.Accepted, prepared.StatusCode);
    var runId = (await prepared.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))!["runId"]!.GetValue<string>();
    var run = (await environment.HttpClient.GetFromJsonAsync<JsonObject>($"api/supervision/runs/{runId}", cancellationToken))!;
    Assert.AreEqual(819200, run["route"]!["workerContextWindowOverrideTokens"]!.GetValue<int>());

    await options.ClickAsync();
    await Page.Locator("#context-window-reset").ClickAsync();
    await Expect(slider).ToHaveAttributeAsync("aria-valuetext", "131,072 tokens");
    await Page.Locator("button[data-mode='chat']").ClickAsync();
    await SendMessageAsync("Return to the profile default.");
    var reset = await GetWorkerAsync();
    Assert.AreEqual(131072, reset.Tokens);
    Assert.AreNotEqual(expanded.Pid, reset.Pid);
    await Page.Locator("#model-selector").SelectOptionAsync("alpha:latest");
    await options.ClickAsync();
    await Expect(slider).ToBeVisibleAsync();
    await Expect(slider).ToBeDisabledAsync();
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SeppiaStopsOnlyAfterInferenceBecomesIdleAndRestartsOnDemand()
  {
    const string model = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    var cancellationToken = TestContext.CancellationToken;
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var provider = new StrataServer { GenerationRelease = release.Task };
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, provider.BaseUrl, idleTimeoutSeconds: 1));
    try
    {
      await Page.GotoAsync(environment.BaseUri.ToString());
      await Page.Locator("#model-selector").SelectOptionAsync(model);
      await StartMessageAsync("Keep the inference active until the fixture releases it.");
      await WaitUntilAsync(() => provider.GenerationCalls == 1, TimeSpan.FromSeconds(15));
      var marker = Path.Combine(environment.DataDirectory, "seppia-runtime", "seppia-window.json");
      var workerInfo = JsonNode.Parse(await File.ReadAllTextAsync(marker, cancellationToken))!;
      using var worker = Process.GetProcessById(workerInfo["pid"]!.GetValue<int>());
      var firstWireModel = provider.ModelOnWire;
      await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
      Assert.IsFalse(worker.HasExited, "An active inference must outlive the configured idle timeout.");

      release.TrySetResult();
      await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Answer streamed by Strata.");
      using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      deadline.CancelAfter(TimeSpan.FromSeconds(8));
      await worker.WaitForExitAsync(deadline.Token);

      await SendMessageAsync("Load the idle model again.");
      await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Answer streamed by Strata.");
      Assert.AreEqual(2, provider.GenerationCalls);
      Assert.AreNotEqual(firstWireModel, provider.ModelOnWire);
    }
    finally { release.TrySetResult(); }
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SeppiaStopsWhenItsWindowsHostIsTerminatedWithoutItsTree()
  {
    if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Managed process cleanup uses a Windows Job Object.");
    var cancellationToken = TestContext.CancellationToken;
    await using var provider = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, provider.BaseUrl));
    await Page.GotoAsync(environment.BaseUri.ToString());
    await Page.Locator("#model-selector").SelectOptionAsync("seppia::qwen4-35b-a3b-dflash2-hybrid");
    await SendMessageAsync("Load the managed worker before the isolated test Host exits.");
    await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Answer streamed by Strata.");
    var marker = Path.Combine(environment.DataDirectory, "seppia-runtime", "seppia-window.json");
    var workerInfo = JsonNode.Parse(await File.ReadAllTextAsync(marker, cancellationToken))!;
    using var worker = Process.GetProcessById(workerInfo["pid"]!.GetValue<int>());
    using var host = Process.GetProcessById(environment.ApiProcessId);
    try
    {
      Assert.IsFalse(worker.HasExited);
      host.Kill();
      await host.WaitForExitAsync(cancellationToken);
      using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      deadline.CancelAfter(TimeSpan.FromSeconds(8));
      await worker.WaitForExitAsync(deadline.Token);
    }
    finally
    {
      if (!worker.HasExited) worker.Kill();
      await worker.WaitForExitAsync(CancellationToken.None);
    }
  }

  [TestMethod]
  [DataRow(true, DisplayName = "ReclaimsOrphanedSeppiaListener")]
  [DataRow(false, DisplayName = "ReclaimsUnrelatedListenerOnReservedSeppiaPort")]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SeppiaReclaimsItsReservedPortBeforeInference(bool orphanedSeppia)
  {
    if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Managed listener reclamation uses Windows TCP ownership.");
    const string model = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    var cancellationToken = TestContext.CancellationToken;
    using var available = new TcpListener(IPAddress.Loopback, 0);
    available.Start();
    var port = ((IPEndPoint)available.LocalEndpoint).Port;
    available.Stop();
    await using var provider = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, provider.BaseUrl), seppiaLoopbackPort: port);

    var runtimeDirectory = Path.Combine(environment.DataDirectory, "seppia-runtime");
    var occupantDirectory = runtimeDirectory;
    if (!orphanedSeppia)
    {
      occupantDirectory = Directory.CreateDirectory(Path.Combine(environment.DataDirectory, "unrelated-listener")).FullName;
      foreach (var file in Directory.EnumerateFiles(runtimeDirectory, "FakeOllamaCli*"))
        File.Copy(file, Path.Combine(occupantDirectory, Path.GetFileName(file)));
    }
    var occupant = new ProcessStartInfo(Path.Combine(occupantDirectory, "FakeOllamaCli.exe"))
    {
      UseShellExecute = false,
      CreateNoWindow = true
    };
    occupant.ArgumentList.Add("serve");
    var endpoint = $"http://127.0.0.1:{port}";
    if (orphanedSeppia)
    {
      foreach (var argument in new[] { "fake.gguf", "--port", port.ToString(), "--ctx", "131072", "--model-id", "orphaned-seppia" })
        occupant.ArgumentList.Add(argument);
    }
    else occupant.Environment["OLLAMA_HOST"] = endpoint;
    using var process = Process.Start(occupant)!;
    try
    {
      using var http = new HttpClient();
      var path = orphanedSeppia ? "/v1/models" : "/api/version";
      for (var attempt = 0; ; attempt++)
      {
        try
        {
          using var ready = await http.GetAsync(endpoint + path, cancellationToken);
          ready.EnsureSuccessStatusCode();
          if (orphanedSeppia) StringAssert.Contains(await ready.Content.ReadAsStringAsync(cancellationToken), "orphaned-seppia");
          break;
        }
        catch (HttpRequestException) when (attempt < 25) { await Task.Delay(100, cancellationToken); }
      }

      await Page.GotoAsync(environment.BaseUri.ToString());
      await Page.Locator("#model-selector").SelectOptionAsync(model);
      await SendMessageAsync("Report the selected runtime.");
      await Expect(Page.Locator(".assistant-answer").Last).ToContainTextAsync("Answer streamed by Strata.");
      Assert.IsTrue(process.HasExited, "The stale listener must exit before the new Seppia can answer.");
      Assert.AreEqual(1, provider.GenerationCalls);
      StringAssert.StartsWith(provider.ModelOnWire!, "seppia-");
    }
    finally
    {
      if (!process.HasExited) process.Kill();
      await process.WaitForExitAsync(CancellationToken.None);
    }
  }

  [TestMethod]
  [DataRow(false)]
  [DataRow(true)]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task SteeringSeppiaPrefillStopsItsWorkerAndReportsReplacementOutcome(bool startupFails)
  {
    const string model = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    const string steeringMessage = "Report the result now. SEPPIA_STEERING_REPLY_FIXTURE";
    var cancellationToken = TestContext.CancellationToken;
    await using var provider = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, provider.BaseUrl));
    await Page.GotoAsync(environment.BaseUri.ToString());
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    await SetExecuteModeAsync("auto");
    await Page.Locator("#send-strategy-toggle").ClickAsync();
    await Page.Locator("[data-send-strategy='direct']").ClickAsync();
    var target = await Page.RunAndWaitForResponseAsync(async () =>
    {
      await StartMessageAsync("Inspect the workspace. SEPPIA_LONG_PREFILL_FIXTURE");
      await Page.GetByRole(AriaRole.Button, new() { Name = "Continue without file rollback", Exact = true }).ClickAsync();
    }, response => response.Request.Method == "POST" && response.Url.EndsWith("/api/chat/stream", StringComparison.Ordinal));

    var marker = Path.Combine(environment.DataDirectory, "seppia-runtime", "seppia-prefill.pid");
    await WaitUntilAsync(() => File.Exists(marker), TimeSpan.FromSeconds(15));
    using var worker = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker, cancellationToken)));
    if (startupFails)
      await File.WriteAllTextAsync(Path.Combine(environment.DataDirectory, "seppia-runtime", "FakeOllamaCli.startup-failure"),
        "Controlled failure on Seppia replacement startup.", cancellationToken);
    await Page.Locator("#message-input").FillAsync(steeringMessage);
    await Page.Locator("#send-button").ClickAsync();
    var receipt = await Page.RunAndWaitForResponseAsync(
      () => Page.Locator(".message-buffer-action[data-action=steer]").ClickAsync(),
      response => response.Url.EndsWith("/api/harnesses/native/steer", StringComparison.Ordinal));

    Assert.IsTrue(worker.HasExited, "The preempted Seppia process must stop before the replacement generates.");
    if (startupFails)
    {
      Assert.AreEqual(409, receipt.Status);
      var failure = JsonNode.Parse(await receipt.TextAsync())!;
      Assert.AreEqual("seppia-start-exited", failure["code"]!.GetValue<string>());
      StringAssert.Contains(failure["detail"]!.GetValue<string>(), "Seppia exited during startup");
      var queued = Page.Locator(".message-buffer-item").Filter(new() { HasText = steeringMessage });
      await Expect(queued.Locator(".message-buffer-item-error")).ToContainTextAsync("Seppia exited during startup");
      Assert.AreEqual(0, provider.GenerationCalls);
      return;
    }

    Assert.AreEqual(200, receipt.Status, await receipt.TextAsync());
    Assert.AreEqual(1, provider.GenerationCalls);
    Assert.IsTrue(provider.SteeringReachedExecute);
    var events = ParseSseEvents(await target.TextAsync());
    Assert.AreEqual(1, events.Count(entry => entry["type"]?.GetValue<string>() == "response.completed"));
    Assert.IsFalse(events.Any(entry => entry["type"]?.GetValue<string>() is "request.cancelled" or "error"));
  }

  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task CancellingSeppiaPrefillStopsItsWorkerAndPreservesOtherTurns()
  {
    const string seppiaModel = "seppia::qwen4-35b-a3b-dflash2-hybrid";
    const string independentPrompt = "Report the INDEPENDENT_CANCELLATION_FIXTURE value.";
    var cancellationToken = TestContext.CancellationToken;
    await using var responses = new StrataServer();
    await using var environment = await TestEnvironment.StartAsync(
      prepareDataDirectory: data => PrepareSeppiaAsync(data, responses.BaseUrl));
    var workspace = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/workspaces", cancellationToken))!;
    var workspaceId = workspace["activeWorkspaceId"]!.GetValue<string>();
    var independentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseIndependent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    environment.FakeOllama.BeforeChatResponse = request =>
    {
      if (!request.Messages.Any(message => message.Content.Contains(independentPrompt, StringComparison.Ordinal)))
        return Task.CompletedTask;
      independentStarted.TrySetResult();
      return releaseIndependent.Task;
    };

    async Task<JsonObject[]> StartPeerAsync(string model, string message, string runId)
    {
      using var response = await environment.HttpClient.PostAsJsonAsync("api/chat/stream", new
      {
        workspaceId,
        model,
        message,
        interactionMode = "chat",
        browserSessionId = Guid.NewGuid().ToString("N"),
        chatRunId = runId
      }, cancellationToken);
      response.EnsureSuccessStatusCode();
      return ParseSseEvents(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    try
    {
      await Page.GotoAsync(environment.BaseUri.ToString());
      await Page.Locator("#model-selector").SelectOptionAsync(seppiaModel);
      await SetExecuteModeAsync("auto");
      await Page.Locator("#send-strategy-toggle").ClickAsync();
      await Page.Locator("[data-send-strategy='direct']").ClickAsync();
      var target = await Page.RunAndWaitForResponseAsync(async () =>
      {
        await StartMessageAsync("Inspect the workspace. SEPPIA_LONG_PREFILL_FIXTURE");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Continue without file rollback", Exact = true }).ClickAsync();
      }, response => response.Request.Method == "POST" && response.Url.EndsWith("/api/chat/stream", StringComparison.Ordinal));

      var marker = Path.Combine(environment.DataDirectory, "seppia-runtime", "seppia-prefill.pid");
      await WaitUntilAsync(() => File.Exists(marker), TimeSpan.FromSeconds(15));
      using var worker = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker, cancellationToken)));
      var queuedRunId = Guid.NewGuid().ToString("N");
      var queued = StartPeerAsync(seppiaModel, "Report the queued Seppia fixture result.", queuedRunId);
      var independent = StartPeerAsync("alpha:latest", independentPrompt, Guid.NewGuid().ToString("N"));
      await independentStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
      await WaitUntilAsync(async () =>
      {
        using var response = await environment.HttpClient.GetAsync($"api/chat/runs/{queuedRunId}", cancellationToken);
        return response.IsSuccessStatusCode;
      }, TimeSpan.FromSeconds(8));
      Assert.AreEqual(0, responses.GenerationCalls, "The queued turn cannot enter the worker that may need to stop.");

      var cancel = await Page.RunAndWaitForResponseAsync(() => Page.Locator("#cancel-request").ClickAsync(),
        response => response.Request.Method == "POST" && response.Url.EndsWith("/cancel", StringComparison.Ordinal));
      Assert.AreEqual(202, cancel.Status);
      var targetEvents = ParseSseEvents(await target.TextAsync());
      Assert.AreEqual(1, targetEvents.Count(entry => entry["type"]?.GetValue<string>() == "request.cancelled"));
      Assert.IsTrue(worker.HasExited, "The cancelled turn must not complete while its busy Seppia worker survives.");
      Assert.IsFalse(independent.IsCompleted, "Cancelling Seppia must preserve the running Ollama turn.");
      releaseIndependent.TrySetResult();

      var queuedEvents = await queued.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
      var independentEvents = await independent.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
      foreach (var events in new[] { queuedEvents, independentEvents })
      {
        Assert.AreEqual(1, events.Count(entry => entry["type"]?.GetValue<string>() == "response.completed"));
        Assert.IsFalse(events.Any(entry => entry["type"]?.GetValue<string>() is "request.cancelled" or "error"));
      }
      Assert.AreEqual(1, responses.GenerationCalls);
    }
    finally { releaseIndependent.TrySetResult(); }
  }

  [TestMethod]
  [DataRow("strata", "request exceeds the context window: prompt (143447 tokens) leaves no room to answer in the context (131072); requests are never truncated", false, false)]
  [DataRow("strata", "request exceeds the context window: prompt (126000 tokens) + max tokens (8192) exceeds the context (131072); requests are never truncated.", false, false)]
  [DataRow("strata", "request exceeds the context window: the prompt (130000 tokens) leaves 1064 of the 131072-token context, fewer than the 2048 an answer needs; Strata never truncates requests.", false, false)]
  [DataRow("strata", "Invalid max_tokens: expected an integer.", false, false)]
  [DataRow("strata", "request exceeds the context window: prompt (143447 tokens) leaves no room to answer in the context (131072); requests are never truncated", false, true)]
  [DataRow("strata", null, true, false)]
  [Timeout(90_000, CooperativeCancellation = true)]
  public Task ExecuteRecoversFromProviderContextOverflow(string provider, string? rejection, bool proactive, bool rejectRetry) =>
    AssertContextRecoveryAsync(provider, rejection, proactive, rejectRetry);

  private async Task AssertContextRecoveryAsync(string provider, string? rejection, bool proactive, bool rejectRetry)
  {
    var scenario = new ContextScenario(rejection, proactive, rejectRetry);
    await using var server = new StrataServer(scenario: scenario);
    await using var seppia = provider == "seppia"
      ? await TestEnvironment.StartAsync(prepareDataDirectory: data => PrepareSeppiaAsync(data, server.BaseUrl))
      : null;
    var environment = seppia ?? _environment;
    var settings = (await environment.HttpClient.GetFromJsonAsync<JsonObject>("api/settings"))!;
    if (seppia is null) settings["strataUrl"] = server.BaseUrl;
    settings["context"]!["defaultContextTokens"] = 131072;
    settings["context"]!["providerContextTokens"] = 131072;
    using (var saved = await environment.HttpClient.PutAsJsonAsync("api/settings", settings))
      saved.EnsureSuccessStatusCode();

    const string historyMarker = "OLDER_CONTEXT_FIXTURE";
    await Page.GotoAsync(environment.BaseUri.ToString());
    var model = seppia is null ? "strata::alpha:latest" : "seppia::qwen4-35b-a3b-dflash2-hybrid";
    await Page.Locator("#model-selector").SelectOptionAsync(model);
    await SendMessageAsync($"{historyMarker} {new string('x', 16000)}");
    await SetExecuteModeAsync("auto");
    var response = await Page.RunAndWaitForResponseAsync(async () =>
    {
      await StartMessageAsync(ContextRecoveryPrompt);
      var continueWithoutRollback = Page.GetByRole(AriaRole.Button, new() { Name = "Continue without file rollback", Exact = true });
      await Expect(continueWithoutRollback.Or(Page.Locator(".message.assistant").Nth(1)).First).ToBeVisibleAsync();
      if (await continueWithoutRollback.IsVisibleAsync()) await continueWithoutRollback.ClickAsync();
    },
      entry => entry.Request.Method == "POST" && entry.Url.EndsWith("/api/chat/stream", StringComparison.Ordinal));
    var events = ParseSseEvents(await response.TextAsync());
    int CountEvents(string type) => events.Count(entry => entry["type"]?.GetValue<string>() == type);

    await Expect(Page.Locator(".message.assistant")).ToHaveCountAsync(2);
    var turn = Page.Locator(".message.assistant").Last;
    await Expect(turn.Locator(".activity")).ToHaveAttributeAsync("data-terminal", "true", new() { Timeout = 45_000 });
    var isContextRejection = rejection is not null && !rejection.StartsWith("Invalid", StringComparison.Ordinal);
    Assert.AreEqual(proactive || isContextRejection ? 1 : 0, CountEvents("response.completed"), await turn.InnerTextAsync());
    Assert.AreEqual(isContextRejection ? 1 : 0, CountEvents("request-context-compaction-retry"));
    Assert.AreEqual(proactive ? 1 : 0, CountEvents("request-context-compacted"));
    Assert.AreEqual(rejectRetry ? 1 : 0, CountEvents("request-context-exhausted"));
    if (isContextRejection)
    {
      var retry = events.Single(entry => entry["type"]?.GetValue<string>() == "request-context-compaction-retry");
      var fit = retry["incidentContextFit"]!;
      var outputLimit = fit["reservedOutputTokens"]!.GetValue<int>();
      Assert.IsTrue(outputLimit > 0 && outputLimit <= 4_096);
      Assert.IsTrue(fit["requiredContextTokens"]!.GetValue<int>() <= fit["maximumContextTokens"]!.GetValue<int>());
      Assert.AreEqual(outputLimit, JsonNode.Parse(scenario.AfterCompaction)!["max_tokens"]!.GetValue<int>());
    }
    Assert.AreEqual(rejectRetry ? 2 : rejection is not null ? 1 : 0, scenario.Rejections);
    if (rejectRetry)
      await Expect(turn.Locator(".assistant-answer")).ToContainTextAsync("larger window or split the input");
    Assert.AreEqual(1, scenario.WriteCalls);
    Assert.AreEqual(proactive || (isContextRejection && !rejectRetry) ? 1 : 0, scenario.ReadCalls);
    Assert.AreEqual("CONTEXT_RECOVERY_OK", await File.ReadAllTextAsync(Path.Combine(environment.WorkspaceDirectory, "context-recovery.txt")));

    if (proactive || isContextRejection)
    {
      Assert.Contains(historyMarker, scenario.BeforeCompaction);
      Assert.DoesNotContain(historyMarker, scenario.AfterCompaction);
      Assert.Contains("APPLICATION_OWNED_EXECUTION_STATE_V1", scenario.AfterCompaction);
      Assert.Contains("context-recovery.txt", scenario.AfterCompaction);
      Assert.IsLessThan(scenario.BeforeCompaction.Length, scenario.AfterCompaction.Length);
    }
  }

  private static async Task PrepareSeppiaAsync(string data, string forwardUrl, int modelContextTokens = 1048576,
    int? idleTimeoutSeconds = null)
  {
    var executableName = OperatingSystem.IsWindows() ? "FakeOllamaCli.exe" : "FakeOllamaCli";
    var source = Environment.GetEnvironmentVariable("AGENTIC_ROUTER_E2E_FAKE_OLLAMA_PATH")
      ?? Path.Combine(_environment.RepositoryRoot, "tests", "FakeOllamaCli", "bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net10.0", executableName);
    var directory = Directory.CreateDirectory(Path.Combine(data, "seppia-runtime")).FullName;
    foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!, "FakeOllamaCli*"))
      File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
    var executable = Path.Combine(directory, executableName);
    await File.WriteAllTextAsync(Path.ChangeExtension(executable, ".forward-url"), forwardUrl);
    foreach (var name in new[] { "vision.gguf", "config.json", "model.safetensors" })
      await File.WriteAllTextAsync(Path.Combine(directory, name), "");
    using var metadata = new MemoryStream();
    using var writer = new BinaryWriter(metadata, Encoding.UTF8, leaveOpen: true);
    void WriteString(string value)
    {
      var bytes = Encoding.UTF8.GetBytes(value);
      writer.Write((ulong)bytes.Length);
      writer.Write(bytes);
    }
    writer.Write(0x46554747U);
    writer.Write(3U);
    writer.Write(0UL);
    writer.Write(4UL);
    WriteString("general.name");
    writer.Write(8U);
    WriteString("Fake Seppia model");
    WriteString("clip.context_length");
    writer.Write(4U);
    writer.Write(1048576U);
    WriteString("qwen4exp.context_length");
    writer.Write(10U);
    writer.Write((ulong)modelContextTokens);
    WriteString("general.architecture");
    writer.Write(8U);
    WriteString("qwen4exp");
    await File.WriteAllBytesAsync(Path.Combine(directory, "model.gguf"), metadata.ToArray());
    var profile = JsonSerializer.SerializeToNode(new
    {
      executable,
      model = Path.Combine(directory, "model.gguf"),
      vision = Path.Combine(directory, "vision.gguf"),
      drafter = directory,
      contextTokens = 131072,
      gpuIndex = 0,
      minimumVramMib = 0
    })!.AsObject();
    if (idleTimeoutSeconds is int seconds) profile["idleTimeoutSeconds"] = seconds;
    await File.WriteAllTextAsync(Path.Combine(directory, "profile.json"), profile.ToJsonString());
  }

  private sealed class ContextScenario(string? rejection, bool proactive, bool rejectRetry)
  {
    public int WriteCalls { get; private set; }
    public int ReadCalls { get; private set; }
    public int Rejections { get; private set; }
    public string BeforeCompaction { get; private set; } = "";
    public string AfterCompaction { get; private set; } = "";

    public (int Status, string Content) Respond(JsonElement request)
    {
      var payload = request.GetRawText();
      var compacted = payload.Contains("APPLICATION_OWNED_EXECUTION_STATE_V1", StringComparison.Ordinal);
      if (WriteCalls > 0)
      {
        if (compacted && AfterCompaction.Length == 0) AfterCompaction = payload;
        if (rejection is not null && (Rejections == 0 || rejectRetry
          || request.GetProperty("max_tokens").GetInt32() > 4_096))
        {
          if (Rejections == 0) BeforeCompaction = payload;
          Rejections++;
          return (400, JsonSerializer.Serialize(new { error = new { type = "invalid_request_error", message = rejection } }));
        }
        if (ReadCalls == 0)
        {
          ReadCalls++;
          return (200, Call("read_file", """{"path":"context-recovery.txt"}""", 8000));
        }
        return (200, Frames(new { content = "The requested file was created." }, "stop", 8000));
      }
      var tools = request.GetProperty("tools");
      var canWrite = tools.EnumerateArray().Any(tool => tool.GetProperty("function").GetProperty("name").GetString() == "create_file");
      if (!canWrite)
        return (200, Call("request_toolset", """{"tools":["create_file","read_file"],"reason":"Create and review the requested file."}""", 8000));

      BeforeCompaction = payload;
      WriteCalls++;
      return (200, Call("create_file", """{"path":"context-recovery.txt","content":"CONTEXT_RECOVERY_OK"}""",
        proactive ? 120000 : 8000));
    }

    private static string Call(string name, string arguments, int promptTokens) => Frames(new
    {
      content = "I will create the requested file in the workspace.",
      tool_calls = new[] { new { index = 0, id = "call_" + name, function = new { name, arguments } } }
    }, "tool_calls", promptTokens);

    private static string Frames(object delta, string finishReason, int promptTokens) =>
      $"data: {JsonSerializer.Serialize(new { choices = new[] { new { delta, finish_reason = finishReason } }, usage = new { prompt_tokens = promptTokens, completion_tokens = 30 } })}\n\n"
      + "data: [DONE]\n\n";
  }

  private sealed class StrataServer : IAsyncDisposable
  {
    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    private int _generationCalls;
    private int _residencyMutations;
    private bool _loaded;
    private readonly ContextScenario? _scenario;
    private readonly bool _seppia;

    public StrataServer(bool loaded = true, ContextScenario? scenario = null, bool seppia = false)
    {
      _loaded = loaded;
      _scenario = scenario;
      _seppia = seppia;
      using var socket = new TcpListener(IPAddress.Loopback, 0);
      socket.Start();
      BaseUrl = $"http://127.0.0.1:{((IPEndPoint)socket.LocalEndpoint).Port}";
      socket.Stop();
      _listener.Prefixes.Add(BaseUrl + "/");
      _listener.Start();
      _loop = ServeAsync();
    }

    public string BaseUrl { get; }
    public string? ModelOnWire { get; private set; }
    public bool StreamOnWire { get; private set; }
    public string? ImageUrlOnWire { get; private set; }
    public bool OverrideHistoryReachedExecute { get; private set; }
    public bool SteeringReachedExecute { get; private set; }
    public Task? GenerationRelease { get; init; }
    public int GenerationCalls => Volatile.Read(ref _generationCalls);
    public int ResidencyMutations => Volatile.Read(ref _residencyMutations);
    private volatile bool _stopping;

    private async Task ServeAsync()
    {
      while (_listener.IsListening)
      {
        HttpListenerContext context;
        try { context = await _listener.GetContextAsync(); }
        catch (HttpListenerException) when (_stopping) { break; }
        using var response = context.Response;
        response.ContentType = "application/json";
        string content;
        switch (context.Request.Url?.AbsolutePath)
        {
          case "/v1/models" when _seppia:
            content = JsonSerializer.Serialize(new
            {
              data = new[] { new { id = SeppiaWireModel, max_model_len = 500_000, input_modalities = new[] { "text", "image" } } }
            });
            break;
          case "/v1/status":
            content = JsonSerializer.Serialize(new
            {
              service = "strata",
              model = "alpha:latest",
              loaded = _loaded,
              engine = "0.1.74",
              cache_max_tokens = _scenario is null ? 16384 : 131072
            });
            break;
          case "/v1/telemetry":
            content = """{"instance":{"id":"strata-fixture-instance"}}""";
            break;
          case "/props":
            content = JsonSerializer.Serialize(new
            {
              chat_template_caps = new { supports_tools = _scenario is not null, supports_tool_calls = _scenario is not null }
            });
            break;
          case "/v1/load" or "/v1/unload":
            Interlocked.Increment(ref _residencyMutations);
            _loaded = context.Request.Url.AbsolutePath == "/v1/load";
            content = JsonSerializer.Serialize(new { service = "strata", model = "alpha:latest", loaded = _loaded });
            break;
          case "/v1/chat/completions":
            using (var body = await JsonDocument.ParseAsync(context.Request.InputStream))
            {
              ModelOnWire = body.RootElement.GetProperty("model").GetString();
              StreamOnWire = body.RootElement.GetProperty("stream").GetBoolean();
              foreach (var message in body.RootElement.GetProperty("messages").EnumerateArray())
              {
                if (message.GetProperty("role").GetString() != "user" ||
                    !message.TryGetProperty("content", out var parts) || parts.ValueKind != JsonValueKind.Array)
                  continue;
                foreach (var part in parts.EnumerateArray().Where(part => part.GetProperty("type").GetString() == "image_url"))
                  ImageUrlOnWire = part.GetProperty("image_url").GetProperty("url").GetString();
              }

              var payload = body.RootElement.GetRawText();
              if (body.RootElement.TryGetProperty("tools", out _))
                SteeringReachedExecute |= payload.Contains("SEPPIA_STEERING_REPLY_FIXTURE", StringComparison.Ordinal);
              if (payload.Contains("Summarize the previous message without writing files.", StringComparison.Ordinal))
                OverrideHistoryReachedExecute |= payload.Contains("SEPPIA_WINDOW_HISTORY_MARKER", StringComparison.Ordinal);
              if (_scenario is not null && body.RootElement.TryGetProperty("tools", out _)
                && payload.Contains(ContextRecoveryPrompt, StringComparison.Ordinal))
              {
                (response.StatusCode, content) = _scenario.Respond(body.RootElement);
                if (response.StatusCode == 200) response.ContentType = "text/event-stream";
              }
              else if (StreamOnWire && payload.Contains("SEPPIA_TRUNCATED_STREAM_FIXTURE", StringComparison.Ordinal))
              {
                response.ContentType = "text/event-stream";
                content = "data: {\"choices\":[{\"delta\":{\"content\":\"Interrupted\"}}]}\n\n";
              }
              else if (StreamOnWire)
              {
                response.ContentType = "text/event-stream";
                content = "data: {\"choices\":[{\"delta\":{\"content\":\"Answer streamed \"}}],\"usage\":null}\n\n"
                  + "data: {\"choices\":[{\"delta\":{\"content\":\"by Strata.\"}}]}\n\n"
                  + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":5,\"total_tokens\":13}}\n\n"
                  + "data: [DONE]\n\n";
              }
              else
              {
                content = """{"choices":[{"message":{"content":"Answer streamed by Strata."},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":5,"total_tokens":13}}""";
              }
            }
            Interlocked.Increment(ref _generationCalls);
            if (GenerationRelease is not null) await GenerationRelease;
            break;
          default:
            response.StatusCode = 404;
            content = "{}";
            break;
        }
        await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(content));
      }
    }

    public async ValueTask DisposeAsync()
    {
      _stopping = true;
      _listener.Stop();
      await _loop;
      _listener.Close();
    }
  }
}
