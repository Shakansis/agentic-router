using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgenticRouter.EndToEndTests;

internal sealed class TestEnvironment : IAsyncDisposable
{
  private Process _apiProcess;
  private readonly FakeOllamaServer _fakeOllama;
  private readonly FakeCloudProviderServer _fakeCloud;
  private readonly string _temporaryRoot;
  private readonly StringBuilder _apiOutput;

  private TestEnvironment(
    string repositoryRoot,
    string temporaryRoot,
    string dataDirectory,
    string workspaceDirectory,
    string settingsPath,
    Uri baseUri,
    TestApplicationSettings baselineSettings,
    FakeOllamaServer fakeOllama,
    FakeCloudProviderServer fakeCloud,
    string fakeCodexExecutablePath,
    string fakeClaudeCodeExecutablePath,
    string fakeOpenCodeExecutablePath,
    string fakeQwenCodeExecutablePath,
    Process apiProcess,
    StringBuilder apiOutput
  )
  {
    RepositoryRoot = repositoryRoot;
    _temporaryRoot = temporaryRoot;
    DataDirectory = dataDirectory;
    WorkspaceDirectory = workspaceDirectory;
    SettingsPath = settingsPath;
    BaseUri = baseUri;
    BaselineSettings = baselineSettings;
    _fakeOllama = fakeOllama;
    _fakeCloud = fakeCloud;
    FakeCodexExecutablePath = fakeCodexExecutablePath;
    FakeClaudeCodeExecutablePath = fakeClaudeCodeExecutablePath;
    FakeOpenCodeExecutablePath = fakeOpenCodeExecutablePath;
    FakeQwenCodeExecutablePath = fakeQwenCodeExecutablePath;
    _apiProcess = apiProcess;
    _apiOutput = apiOutput;
    HttpClient = new HttpClient
    {
      BaseAddress = baseUri,
      Timeout = TimeSpan.FromSeconds(
        10
      )
    };
  }

  public string RepositoryRoot { get; }

  public int ApiProcessId => _apiProcess.Id;

  public string DataDirectory { get; }

  public string WorkspaceDirectory { get; }

  public string SettingsPath { get; }

  public Uri BaseUri { get; }

  public TestApplicationSettings BaselineSettings { get; }

  public HttpClient HttpClient { get; }

  public FakeOllamaServer FakeOllama => _fakeOllama;

  public FakeCloudProviderServer FakeCloud => _fakeCloud;

  public string FakeCodexExecutablePath { get; }

  public string FakeClaudeCodeExecutablePath { get; }

  public string FakeOpenCodeExecutablePath { get; }

  public string FakeQwenCodeExecutablePath { get; }

  public string ApiOutput => _apiOutput.ToString();

  public static async Task<TestEnvironment> StartAsync(Uri? openAiBaseUri = null, bool managedSearxng = false,
    Uri? http2Endpoint = null, Func<string, Task>? prepareDataDirectory = null, int? seppiaLoopbackPort = null)
  {
    var repositoryRoot = FindRepositoryRoot();
    var temporaryRoot = Path.Combine(
      Path.GetTempPath(),
      "agentic-router-e2e",
      Guid.NewGuid().ToString(
        "N"
      )
    );
    var dataDirectory = Path.Combine(
      temporaryRoot,
      "data"
    );
    var settingsPath = Path.Combine(
      dataDirectory,
      "settings.json"
    );
    Directory.CreateDirectory(
      dataDirectory
    );
    var workspaceDirectory = Path.Combine(
      temporaryRoot,
      "workspace"
    );
    Directory.CreateDirectory(
      workspaceDirectory
    );

    var fakeOllama = FakeOllamaServer.Start();
    var fakeCloud = FakeCloudProviderServer.Start();
    var baselineSettings = TestApplicationSettings.Create(
      fakeOllama.BaseUrl,
      workspaceDirectory
    );
    await File.WriteAllTextAsync(
      settingsPath,
      baselineSettings.ToJson()
    );
    if (prepareDataDirectory is not null) await prepareDataDirectory(dataDirectory);

    var port = GetAvailablePort();
    var baseUri = new Uri(
      $"http://127.0.0.1:{port}",
      UriKind.Absolute
    );
    var configuration = new DirectoryInfo(
      AppContext.BaseDirectory
    ).Parent?.Name ?? "Debug";
    var executablePath = Environment.GetEnvironmentVariable(
      "AGENTIC_ROUTER_E2E_API_PATH"
    );

    if (string.IsNullOrWhiteSpace(
      executablePath
    ))
    {
      executablePath = Path.Combine(
        repositoryRoot,
        "AgenticRouter.Api",
        "bin",
        configuration,
        "net10.0",
        OperatingSystem.IsWindows()
          ? "AgenticRouter.Api.exe"
          : "AgenticRouter.Api"
      );
    }
    else
    {
      executablePath = Path.GetFullPath(
        executablePath
      );
    }
    var apiOutput = new StringBuilder();
    var processStartInfo = new ProcessStartInfo
    {
      FileName = executablePath,
      Arguments = $"--urls {baseUri}",
      WorkingDirectory = Path.Combine(
        repositoryRoot,
        "AgenticRouter.Api"
      ),
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true
    };
    processStartInfo.Environment["AgenticRouter__DataDirectory"] = dataDirectory;
    if (File.Exists(Path.Combine(dataDirectory, "seppia-runtime", "profile.json")))
      processStartInfo.Environment["AgenticRouter__Seppia__LoopbackPort"] = (seppiaLoopbackPort ?? GetAvailablePort()).ToString();
    processStartInfo.Environment["LOCALAPPDATA"] = Path.Combine(dataDirectory, "local-app-data");
    if (http2Endpoint is not null)
    {
      processStartInfo.Environment["Kestrel__Endpoints__Browser__Url"] = baseUri.ToString();
      processStartInfo.Environment["Kestrel__Endpoints__Display__Url"] = http2Endpoint.ToString();
      processStartInfo.Environment["Kestrel__Endpoints__Display__Protocols"] = "Http2";
    }
    processStartInfo.Environment["AgenticRouter__Searxng__ManageRuntime"] = managedSearxng.ToString();
    var fakeGpuTools = PrepareFakeGpuTools(
      repositoryRoot,
      temporaryRoot,
      configuration
    );
    processStartInfo.Environment["AGENTIC_ROUTER_NVIDIA_SMI_PATH"] = Path.Combine(
      fakeGpuTools,
      OperatingSystem.IsWindows() ? "nvidia-smi.exe" : "nvidia-smi"
    );
    var pathKey = processStartInfo.Environment.Keys.FirstOrDefault(key =>
      string.Equals(key, "PATH", StringComparison.OrdinalIgnoreCase)
    ) ?? "PATH";
    processStartInfo.Environment[pathKey] = fakeGpuTools
      + Path.PathSeparator
      + Environment.GetEnvironmentVariable("PATH");
    processStartInfo.Environment["AgenticRouter__Providers__GroqBaseUrl"] =
      $"{fakeCloud.BaseUrl}/groq/openai/v1/";
    processStartInfo.Environment["AgenticRouter__Providers__OpenAiBaseUrl"] =
      openAiBaseUri?.AbsoluteUri ?? $"{fakeCloud.BaseUrl}/openai/v1/";
    processStartInfo.Environment[
      "AgenticRouter__Providers__GoogleAiStudioBaseUrl"
    ] = $"{fakeCloud.BaseUrl}/gemini/v1beta/";
    processStartInfo.Environment["AgenticRouter__Providers__CerebrasBaseUrl"] =
      $"{fakeCloud.BaseUrl}/cerebras/v1/";
    processStartInfo.Environment[
      "AgenticRouter__Providers__CerebrasPublicBaseUrl"
    ] = $"{fakeCloud.BaseUrl}/cerebras/public/v1/";
    processStartInfo.Environment[
      "AgenticRouter__Providers__OllamaWebSearchBaseUrl"
    ] = $"{fakeCloud.BaseUrl}/ollama/";
    var fakeCodexExecutablePath = Environment.GetEnvironmentVariable(
      "AGENTIC_ROUTER_E2E_FAKE_CODEX_PATH"
    );
    if (string.IsNullOrWhiteSpace(fakeCodexExecutablePath))
    {
      fakeCodexExecutablePath = Path.Combine(
        repositoryRoot,
        "tests",
        "FakeCodexAppServer",
        "bin",
        configuration,
        "net10.0",
        OperatingSystem.IsWindows()
          ? "FakeCodexAppServer.exe"
          : "FakeCodexAppServer"
      );
    }
    else
    {
      fakeCodexExecutablePath = Path.GetFullPath(fakeCodexExecutablePath);
    }
    processStartInfo.Environment[
      "AgenticRouter__Codex__ExecutablePath"
    ] = fakeCodexExecutablePath;
    var fakeClaudeCodeExecutablePath = Environment.GetEnvironmentVariable(
      "AGENTIC_ROUTER_E2E_FAKE_CLAUDE_CODE_PATH"
    );
    if (string.IsNullOrWhiteSpace(fakeClaudeCodeExecutablePath))
    {
      fakeClaudeCodeExecutablePath = Path.Combine(
        repositoryRoot,
        "tests",
        "FakeClaudeCodeCli",
        "bin",
        configuration,
        "net10.0",
        OperatingSystem.IsWindows()
          ? "FakeClaudeCodeCli.exe"
          : "FakeClaudeCodeCli"
      );
    }
    else
    {
      fakeClaudeCodeExecutablePath = Path.GetFullPath(fakeClaudeCodeExecutablePath);
    }
    processStartInfo.Environment[
      "AgenticRouter__ClaudeCode__ExecutablePath"
    ] = fakeClaudeCodeExecutablePath;
    processStartInfo.Environment["CLAUDE_CODE_USE_BEDROCK"] = "1";
    processStartInfo.Environment["CLAUDE_CODE_USE_VERTEX"] = "1";
    processStartInfo.Environment["CLAUDE_CODE_USE_FOUNDRY"] = "1";
    var fakeOpenCodeExecutablePath = Environment.GetEnvironmentVariable(
      "AGENTIC_ROUTER_E2E_FAKE_OPENCODE_PATH"
    );
    if (string.IsNullOrWhiteSpace(fakeOpenCodeExecutablePath))
    {
      fakeOpenCodeExecutablePath = Path.Combine(
        repositoryRoot,
        "tests",
        "FakeOpenCodeServer",
        "bin",
        configuration,
        "net10.0",
        OperatingSystem.IsWindows()
          ? "FakeOpenCodeServer.exe"
          : "FakeOpenCodeServer"
      );
    }
    else
    {
      fakeOpenCodeExecutablePath = Path.GetFullPath(fakeOpenCodeExecutablePath);
    }
    processStartInfo.Environment[
      "AgenticRouter__OpenCode__ExecutablePath"
    ] = fakeOpenCodeExecutablePath;
    var fakeQwenCodeExecutablePath = Environment.GetEnvironmentVariable(
      "AGENTIC_ROUTER_E2E_FAKE_QWEN_CODE_PATH"
    );
    if (string.IsNullOrWhiteSpace(fakeQwenCodeExecutablePath))
    {
      fakeQwenCodeExecutablePath = Path.Combine(
        repositoryRoot,
        "tests",
        "FakeQwenCodeServer",
        "bin",
        configuration,
        "net10.0",
        OperatingSystem.IsWindows()
          ? "FakeQwenCodeServer.exe"
          : "FakeQwenCodeServer"
      );
    }
    else
    {
      fakeQwenCodeExecutablePath = Path.GetFullPath(fakeQwenCodeExecutablePath);
    }
    processStartInfo.Environment[
      "AgenticRouter__QwenCode__ExecutablePath"
    ] = fakeQwenCodeExecutablePath;
    var apiProcess = new Process
    {
      StartInfo = processStartInfo,
      EnableRaisingEvents = true
    };
    apiProcess.OutputDataReceived += (
      _,
      eventArgs
    ) =>
    {
      if (eventArgs.Data is not null)
      {
        apiOutput.AppendLine(
          eventArgs.Data
        );
      }
    };
    apiProcess.ErrorDataReceived += (
      _,
      eventArgs
    ) =>
    {
      if (eventArgs.Data is not null)
      {
        apiOutput.AppendLine(
          eventArgs.Data
        );
      }
    };

    if (!apiProcess.Start())
    {
      await fakeOllama.DisposeAsync();
      await fakeCloud.DisposeAsync();
      throw new InvalidOperationException(
        "The E2E API process could not be started."
      );
    }

    apiProcess.BeginOutputReadLine();
    apiProcess.BeginErrorReadLine();

    var environment = new TestEnvironment(
      repositoryRoot,
      temporaryRoot,
      dataDirectory,
      workspaceDirectory,
      settingsPath,
      baseUri,
      baselineSettings,
      fakeOllama,
      fakeCloud,
      fakeCodexExecutablePath,
      fakeClaudeCodeExecutablePath,
      fakeOpenCodeExecutablePath,
      fakeQwenCodeExecutablePath,
      apiProcess,
      apiOutput
    );

    try
    {
      await environment.WaitUntilReadyAsync();
      return environment;
    }
    catch
    {
      await environment.DisposeAsync();
      throw;
    }
  }

  public async Task ResetSettingsAsync()
  {
    // Closing a test page is now a detach, not cancellation. Settle only this
    // fixture Host's surviving runs before changing its workspace/settings.
    using (var active = await HttpClient.GetAsync("api/chat/runs"))
    {
      active.EnsureSuccessStatusCode();
      var runs = JsonNode.Parse(await active.Content.ReadAsStringAsync())!.AsArray();
      foreach (var run in runs)
      {
        var id = run!["id"]!.GetValue<string>();
        using var cancel = await HttpClient.PostAsync($"api/chat/runs/{id}/cancel", null);
        cancel.EnsureSuccessStatusCode();
        using var settled = await HttpClient.GetAsync($"api/chat/runs/{id}/stream?afterSequence={long.MaxValue}");
        settled.EnsureSuccessStatusCode();
      }
    }
    _fakeOllama.Reset();
    _fakeCloud.Reset();

    var modelOrganizationPath = Path.Combine(
      DataDirectory,
      "model-organization.json"
    );

    if (File.Exists(
      modelOrganizationPath
    ))
    {
      File.Delete(
        modelOrganizationPath
      );
    }

    foreach (var entry in new DirectoryInfo(
      WorkspaceDirectory
    ).EnumerateFileSystemInfos())
    {
      if (entry is DirectoryInfo directory)
      {
        NormalizeDeletionAttributes(
          directory.FullName
        );
        directory.Delete(
          true
        );
      }
      else
      {
        entry.Attributes = FileAttributes.Normal;
        entry.Delete();
      }
    }

    var secretsDirectory = Path.Combine(
      DataDirectory,
      "secrets"
    );
    if (Directory.Exists(secretsDirectory))
    {
      foreach (var secretFile in Directory.EnumerateFiles(
        secretsDirectory,
        "secret-*.bin",
        SearchOption.TopDirectoryOnly
      ))
      {
        File.Delete(secretFile);
      }
    }
    using var profilesResponse = await HttpClient.GetAsync(
      "api/workspaces"
    );
    profilesResponse.EnsureSuccessStatusCode();
    using var profilesDocument = JsonDocument.Parse(
      await profilesResponse.Content.ReadAsStringAsync()
    );
    var activeWorkspaceId = profilesDocument.RootElement.GetProperty(
      "activeWorkspaceId"
    ).GetString();
    var profiles = profilesDocument.RootElement
      .GetProperty(
        "profiles"
      )
      .EnumerateArray()
      .ToArray();
    var baselineProfile = profiles.FirstOrDefault(
      profile => string.Equals(
        Path.GetFullPath(profile.GetProperty("path").GetString()!),
        Path.GetFullPath(WorkspaceDirectory),
        StringComparison.OrdinalIgnoreCase
      )
    );
    if (baselineProfile.ValueKind == JsonValueKind.Object)
    {
      var baselineId = baselineProfile.GetProperty("id").GetString()!;
      if (!string.Equals(activeWorkspaceId, baselineId, StringComparison.Ordinal))
      {
        using var activated = await HttpClient.PostAsync(
          $"api/workspaces/{baselineId}/activate",
          null
        );
        activated.EnsureSuccessStatusCode();
        activeWorkspaceId = baselineId;
      }
    }

    foreach (var profile in profiles)
    {
      var id = profile.GetProperty(
        "id"
      ).GetString()!;
      var path = profile.GetProperty(
        "path"
      ).GetString()!;

      if (!string.Equals(
        Path.GetFullPath(
          path
        ),
        Path.GetFullPath(
          WorkspaceDirectory
        ),
        StringComparison.OrdinalIgnoreCase
      ))
      {
        await RemoveWorkspaceProfileForResetAsync(
          id
        );
        continue;
      }

      if (!string.Equals(activeWorkspaceId, id, StringComparison.Ordinal))
      {
        using var activated = await HttpClient.PostAsync(
          $"api/workspaces/{id}/activate",
          null
        );
        activated.EnsureSuccessStatusCode();
        activeWorkspaceId = id;
      }
      using var history = await HttpClient.PutAsJsonAsync(
        $"api/workspaces/{id}/history",
        new
        {
          enabled = false
        }
      );
      history.EnsureSuccessStatusCode();
      using var knowledge = await HttpClient.PutAsJsonAsync(
        $"api/workspaces/{id}/knowledge",
        new
        {
          enabled = false,
          providerId = "anythingllm",
          libraryIds = Array.Empty<string>()
        }
      );
      knowledge.EnsureSuccessStatusCode();
      foreach (var permission in profile.GetProperty(
        "processPermissions"
      ).EnumerateArray())
      {
        var permissionId = permission.GetProperty(
          "id"
        ).GetString()!;
        using var revoked = await HttpClient.DeleteAsync(
          $"api/workspaces/{id}/process-permissions/{permissionId}"
        );
        revoked.EnsureSuccessStatusCode();
      }
      using var modelProfile = await HttpClient.PutAsJsonAsync(
        $"api/model-organization/workspaces/{id}/preferred-profile",
        new
        {
          profileId = (string?)null
        }
      );
      modelProfile.EnsureSuccessStatusCode();
    }

    using var response = await HttpClient.PutAsJsonAsync(
      "api/settings",
      BaselineSettings,
      TestJson.Options
    );
    if (!response.IsSuccessStatusCode)
    {
      throw new HttpRequestException(
        $"Baseline settings reset failed with {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}"
      );
    }

    using var deletedSessions = await HttpClient.DeleteAsync(
      "api/sessions?confirmed=true"
    );
    deletedSessions.EnsureSuccessStatusCode();
    using var purgedUsage = await HttpClient.DeleteAsync(
      "api/usage?confirmed=true"
    );
    purgedUsage.EnsureSuccessStatusCode();
  }

  private async Task RemoveWorkspaceProfileForResetAsync(
    string workspaceId
  )
  {
    using var removed = await HttpClient.DeleteAsync(
      $"api/workspaces/{workspaceId}?confirmed=true"
    );
    if (removed.IsSuccessStatusCode)
    {
      return;
    }

    var failure = await removed.Content.ReadAsStringAsync();
    if (
      removed.StatusCode == HttpStatusCode.BadRequest
      && failure.Contains(
        "workspace-activation-blocked",
        StringComparison.Ordinal
      )
    )
    {
      await RestartApplicationAsync();
      using var retried = await HttpClient.DeleteAsync(
        $"api/workspaces/{workspaceId}?confirmed=true"
      );
      if (retried.IsSuccessStatusCode)
      {
        return;
      }

      throw new HttpRequestException(
        $"Workspace reset retry failed with {(int)retried.StatusCode}: {await retried.Content.ReadAsStringAsync()}"
      );
    }

    throw new HttpRequestException(
      $"Workspace reset failed with {(int)removed.StatusCode}: {failure}"
    );
  }

  public string CreateWorkspaceDirectory(
    string name
  )
  {
    var path = Path.Combine(
      _temporaryRoot,
      name
    );
    Directory.CreateDirectory(
      path
    );
    return path;
  }

  public async Task RestartApplicationAsync(
    Func<Task>? whileStopped = null
  )
  {
    var startInfo = _apiProcess.StartInfo;

    if (!_apiProcess.HasExited && !string.Equals(
      _apiProcess.MainModule?.FileName,
      Path.GetFullPath(startInfo.FileName),
      OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
    ))
    {
      throw new InvalidOperationException(
        $"Refusing to restart unexpected process {_apiProcess.ProcessName}."
      );
    }

    if (!_apiProcess.HasExited)
    {
      _apiProcess.Kill(true);
      await _apiProcess.WaitForExitAsync();
    }

    _apiProcess.Dispose();
    _apiOutput.Clear();
    ExceptionDispatchInfo? stoppedActionFailure = null;
    if (whileStopped is not null)
    {
      try
      {
        await whileStopped();
      }
      catch (Exception exception)
      {
        stoppedActionFailure = ExceptionDispatchInfo.Capture(
          exception
        );
      }
    }
    _apiProcess = new Process
    {
      StartInfo = startInfo,
      EnableRaisingEvents = true
    };
    _apiProcess.OutputDataReceived += (
      _,
      eventArgs
    ) =>
    {
      if (eventArgs.Data is not null)
      {
        _apiOutput.AppendLine(
          eventArgs.Data
        );
      }
    };
    _apiProcess.ErrorDataReceived += (
      _,
      eventArgs
    ) =>
    {
      if (eventArgs.Data is not null)
      {
        _apiOutput.AppendLine(
          eventArgs.Data
        );
      }
    };

    if (!_apiProcess.Start())
    {
      throw new InvalidOperationException(
        "The E2E API process could not be restarted."
      );
    }

    _apiProcess.BeginOutputReadLine();
    _apiProcess.BeginErrorReadLine();
    await WaitUntilReadyAsync();
    stoppedActionFailure?.Throw();
  }

  public async Task SetCodexExecutableAndRestartAsync(
    string executablePath
  )
  {
    _apiProcess.StartInfo.Environment[
      "AgenticRouter__Codex__ExecutablePath"
    ] = executablePath;
    await RestartApplicationAsync();
  }

  public async Task SetManagedOllamaAndRestartAsync(
    string? executablePath,
    int portOffset = 1_000,
    int attemptTimeoutSeconds = 120,
    int recoveryTimeoutSeconds = 600
  )
  {
    var environment = _apiProcess.StartInfo.Environment;
    environment["AgenticRouter__ManagedOllama__ExecutablePath"] = executablePath;
    environment["AgenticRouter__ManagedOllama__PortOffset"] = portOffset.ToString(System.Globalization.CultureInfo.InvariantCulture);
    environment["AgenticRouter__ManagedOllama__AttemptTimeoutSeconds"] = attemptTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
    environment["AgenticRouter__ManagedOllama__RecoveryTimeoutSeconds"] = recoveryTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
    await RestartApplicationAsync();
  }

  public async Task SetClaudeCodeExecutableAndRestartAsync(
    string executablePath
  )
  {
    _apiProcess.StartInfo.Environment[
      "AgenticRouter__ClaudeCode__ExecutablePath"
    ] = executablePath;
    await RestartApplicationAsync();
  }

  public async Task SetOpenCodeExecutableAndRestartAsync(
    string executablePath
  )
  {
    _apiProcess.StartInfo.Environment[
      "AgenticRouter__OpenCode__ExecutablePath"
    ] = executablePath;
    await RestartApplicationAsync();
  }

  public async Task SetQwenCodeExecutableAndRestartAsync(
    string executablePath
  )
  {
    _apiProcess.StartInfo.Environment[
      "AgenticRouter__QwenCode__ExecutablePath"
    ] = executablePath;
    await RestartApplicationAsync();
  }

  public async Task UseManagedCodexInstallAndRestartAsync(bool packagedLayout = false)
  {
    var managedRoot = Path.Combine(
      _temporaryRoot,
      packagedLayout ? "managed-codex-packaged" : "managed-codex"
    );
    var managedVersion = Path.Combine(
      managedRoot,
      "current-test-version"
    );
    if (packagedLayout) managedVersion = Path.Combine(managedVersion, "bin");
    Directory.CreateDirectory(managedVersion);
    var sourceDirectory = Path.GetDirectoryName(FakeCodexExecutablePath)
      ?? throw new InvalidOperationException(
        "The fake Codex executable has no parent directory."
      );

    foreach (var source in Directory.EnumerateFiles(sourceDirectory))
    {
      File.Copy(
        source,
        Path.Combine(managedVersion, Path.GetFileName(source)),
        true
      );
    }

    File.Copy(
      FakeCodexExecutablePath,
      Path.Combine(
        managedVersion,
        OperatingSystem.IsWindows() ? "codex.exe" : "codex"
      ),
      true
    );
    _apiProcess.StartInfo.Environment.Remove(
      "AgenticRouter__Codex__ExecutablePath"
    );
    _apiProcess.StartInfo.Environment[
      "AgenticRouter__Codex__ManagedInstallRoot"
    ] = managedRoot;
    await RestartApplicationAsync();
  }

  public async Task<HttpResponseMessage> PutSettingsAsync(
    TestApplicationSettings settings
  )
  {
    return await HttpClient.PutAsJsonAsync(
      "api/settings",
      settings,
      TestJson.Options
    );
  }

  private static string PrepareFakeGpuTools(
    string repositoryRoot,
    string temporaryRoot,
    string configuration
  )
  {
    var configuredExecutable = Environment.GetEnvironmentVariable(
      "AGENTIC_ROUTER_E2E_FAKE_OLLAMA_PATH"
    );
    var sourceDirectory = string.IsNullOrWhiteSpace(configuredExecutable)
      ? Path.Combine(
        repositoryRoot,
        "tests",
        "FakeOllamaCli",
        "bin",
        configuration,
        "net10.0"
      )
      : Path.GetDirectoryName(Path.GetFullPath(configuredExecutable))!;
    var toolsDirectory = Path.Combine(temporaryRoot, "fake-tools");
    Directory.CreateDirectory(toolsDirectory);
    foreach (var source in Directory.EnumerateFiles(sourceDirectory, "FakeOllamaCli*"))
    {
      File.Copy(
        source,
        Path.Combine(toolsDirectory, Path.GetFileName(source)),
        true
      );
    }
    var sourceExecutable = string.IsNullOrWhiteSpace(configuredExecutable)
      ? Path.Combine(
        sourceDirectory,
        OperatingSystem.IsWindows() ? "FakeOllamaCli.exe" : "FakeOllamaCli"
      )
      : Path.GetFullPath(configuredExecutable);
    var targetExecutable = Path.Combine(
      toolsDirectory,
      OperatingSystem.IsWindows() ? "nvidia-smi.exe" : "nvidia-smi"
    );
    File.Copy(sourceExecutable, targetExecutable, true);
    if (!OperatingSystem.IsWindows())
    {
      File.SetUnixFileMode(
        targetExecutable,
        UnixFileMode.UserRead
          | UnixFileMode.UserWrite
          | UnixFileMode.UserExecute
      );
    }
    return toolsDirectory;
  }

  public async ValueTask DisposeAsync()
  {
    HttpClient.Dispose();

    if (!_apiProcess.HasExited)
    {
      _apiProcess.Kill(
        true
      );
      await _apiProcess.WaitForExitAsync();
    }

    _apiProcess.Dispose();
    await _fakeOllama.DisposeAsync();
    await _fakeCloud.DisposeAsync();

    if (Directory.Exists(
      _temporaryRoot
    ))
    {
      NormalizeDeletionAttributes(
        _temporaryRoot
      );
      Directory.Delete(
        _temporaryRoot,
        true
      );
    }
  }

  private async Task WaitUntilReadyAsync()
  {
    using var startupClient = new HttpClient
    {
      BaseAddress = BaseUri,
      Timeout = TimeSpan.FromSeconds(
        1
      )
    };
    using var timeout = new CancellationTokenSource(
      TimeSpan.FromSeconds(
        20
      )
    );

    while (!timeout.IsCancellationRequested)
    {
      if (_apiProcess.HasExited)
      {
        throw new InvalidOperationException(
          $"The E2E API process exited during startup.{Environment.NewLine}{_apiOutput}"
        );
      }

      try
      {
        using var response = await startupClient.GetAsync(
          "api/settings",
          timeout.Token
        );

        if (response.StatusCode == HttpStatusCode.OK)
        {
          return;
        }
      }
      catch (HttpRequestException)
      {
      }
      catch (TaskCanceledException) when (!timeout.IsCancellationRequested)
      {
      }

      await Task.Delay(
        100,
        timeout.Token
      );
    }

    throw new TimeoutException(
      $"The E2E API did not become ready.{Environment.NewLine}{_apiOutput}"
    );
  }

  internal static string FindRepositoryRoot()
  {
    var configuredRoot = Environment.GetEnvironmentVariable(
      "AGENTIC_ROUTER_REPOSITORY_ROOT"
    );
    IReadOnlyList<string> startPaths = string.IsNullOrWhiteSpace(
      configuredRoot
    )
      ?
      [
        Environment.CurrentDirectory,
        AppContext.BaseDirectory
      ]
      :
      [
        configuredRoot,
        Environment.CurrentDirectory,
        AppContext.BaseDirectory
      ];

    foreach (var startPath in startPaths)
    {
      var directory = new DirectoryInfo(
        startPath
      );

      while (directory is not null)
      {
        if (File.Exists(
          Path.Combine(
            directory.FullName,
            "AgenticRouter.slnx"
          )
        ))
        {
          return directory.FullName;
        }

        directory = directory.Parent;
      }
    }

    throw new DirectoryNotFoundException(
      "Could not locate the Agentic Router repository root."
    );
  }

  private static int GetAvailablePort()
  {
    var listener = new TcpListener(
      IPAddress.Loopback,
      0
    );
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
  }

  private static void NormalizeDeletionAttributes(
    string root
  )
  {
    foreach (var path in Directory.EnumerateFileSystemEntries(
      root,
      "*",
      SearchOption.AllDirectories
    ))
    {
      try
      {
        File.SetAttributes(
          path,
          FileAttributes.Normal
        );
      }
      catch (
        IOException
      )
      {
      }
      catch (
        UnauthorizedAccessException
      )
      {
      }
    }

    File.SetAttributes(
      root,
      FileAttributes.Normal
    );
  }
}
