using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Providers.Cloud;
using AgenticRouter.Api.Providers.Ollama;

namespace AgenticRouter.Api.Runtime;

public sealed class StrataRuntime(
  ISettingsStore settings,
  IHttpClientFactory http,
  DirectModelResidency residency,
  ILogger<StrataRuntime> logger,
  string stateDirectory) : IHostedService
{
  internal const string HttpClientName = "strata-local";
  internal const string InferenceHttpClientName = "strata-local-inference";
  private const int FirstManagedPort = 37_000;
  private const int ManagedPorts = 1_000;
  private readonly SemaphoreSlim _discovery = new(1, 1);
  private readonly SemaphoreSlim _startup = new(1, 1);
  private readonly ConcurrentDictionary<string, Server> _servers = new(StringComparer.Ordinal);
  private ApplicationSettings? _catalogSettings;
  private DateTimeOffset _catalogExpires;
  private Profile[] _catalog = [];

  internal sealed record Profile(InstalledModel Model, string WireModel, Uri? ExternalEndpoint,
    string? ConfigPath = null, string? Backend = null, int? Gpu = null, long? MinimumVramBytes = null,
    string? Key = null, bool Lazy = false);

  internal sealed record Target(Profile Profile, Uri Endpoint, DirectModelResidency.ResidentEndpoint? Owned, string? Instance = null);

  internal sealed record InferenceLease(IAsyncDisposable Reservation, long? LoadNanoseconds) : IAsyncDisposable
  {
    public ValueTask DisposeAsync() => Reservation.DisposeAsync();
  }

  private sealed record Server(Uri Endpoint, Process? Process, string Instance, string? Key);

  public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  public async Task StopAsync(CancellationToken cancellationToken)
  {
    foreach (var server in _servers.Values)
    {
      if (server.Process is not { } process) continue;
      using (process)
      {
        StopChild(process);
        await process.WaitForExitAsync(cancellationToken);
      }
    }
    _servers.Clear();
  }

  internal async Task<IReadOnlyList<Profile>> GetProfilesAsync(CancellationToken cancellationToken)
  {
    var configured = await settings.GetAsync(cancellationToken);
    var cliPath = configured.StrataUrl.Length == 0 ? ResolveCliPath(configured) : null;
    if (configured.StrataUrl.Length == 0 && cliPath is null) return [];
    await _discovery.WaitAsync(cancellationToken);
    try
    {
      if (_catalogExpires > DateTimeOffset.UtcNow && _catalogSettings is { } cached
        && cached.StrataUrl == configured.StrataUrl && cached.StrataCliPath == configured.StrataCliPath
        && cached.StrataInstallDirectory == configured.StrataInstallDirectory) return _catalog;

      var profiles = new List<Profile>();
      if (cliPath is not null)
      {
        try { profiles.AddRange(await DiscoverInstalledAsync(cliPath, configured.StrataInstallDirectory, cancellationToken)); }
        catch (Exception failure) when (IsDiscoveryFailure(failure))
        {
          logger.LogWarning(failure, "Strata installed-model discovery failed.");
        }
      }
      if (Uri.TryCreate(configured.StrataUrl, UriKind.Absolute, out var endpoint))
      {
        try { profiles.AddRange(await DiscoverEndpointAsync(endpoint, cancellationToken)); }
        catch (Exception failure) when (IsDiscoveryFailure(failure))
        {
          logger.LogWarning(failure, "Strata endpoint discovery failed.");
        }
      }
      foreach (var profile in profiles)
        await ObserveProfileAsync(profile, cancellationToken);
      _catalog = profiles.ToArray();
      _catalogSettings = configured;
      _catalogExpires = DateTimeOffset.UtcNow.AddSeconds(5);
      return _catalog;
    }
    finally { _discovery.Release(); }
  }

  private async Task ObserveProfileAsync(Profile profile, CancellationToken cancellationToken)
  {
    if (profile.ExternalEndpoint is not null) return;

    var identity = ManagedIdentity(profile);
    if (_servers.ContainsKey(identity)) return;
    var endpoint = ManagedEndpoint(identity);
    var instance = await ReadReadyInstanceAsync(Path.Combine(stateDirectory, identity + ".json"), cancellationToken);
    if (instance is not null && await MatchesInstanceAsync(endpoint, profile, instance, cancellationToken))
    {
      _servers.TryAdd(identity, new(endpoint, null, instance, profile.Key));
      await residency.ObserveEndpointAsync(ResidentEndpoint(profile, endpoint, instance), cancellationToken);
    }
  }

  internal async Task<Profile> FindAsync(ProviderModelReference reference, CancellationToken cancellationToken)
    => (await GetProfilesAsync(cancellationToken)).FirstOrDefault(profile => profile.Model.Name == reference.Qualified)
      ?? throw Error("strata-model-unavailable", "The selected Strata model profile is unavailable.", 404);

  internal async Task<ProviderModelCapabilities> GetCapabilitiesAsync(
    ProviderModelReference reference, CancellationToken cancellationToken)
  {
    var profile = await FindAsync(reference, cancellationToken);
    if (profile.ExternalEndpoint is not null) return profile.Model.Capabilities!;
    if (_servers.TryGetValue(ManagedIdentity(profile), out var server) && server.Process?.HasExited != true)
    {
      return await ReadCapabilitiesAsync(server.Endpoint, server.Key, profile.Model.Capabilities!.ContextTokens, cancellationToken);
    }
    return profile.Model.Capabilities!;
  }

  internal async Task<string?> GetVersionAsync(ProviderModelReference reference, CancellationToken cancellationToken)
  {
    var profile = await FindAsync(reference, cancellationToken);
    var endpoint = profile.ExternalEndpoint ?? _servers.GetValueOrDefault(ManagedIdentity(profile))?.Endpoint;
    if (endpoint is null) return null;
    using var status = await GetJsonAsync(endpoint, "/v1/status", profile.Key, cancellationToken);
    return ReadString(status.RootElement, "engine");
  }

  internal async Task PrepareCapabilitiesAsync(ProviderModelReference reference, CancellationToken cancellationToken)
  {
    await ResolveAsync(reference, cancellationToken);
  }

  internal async Task<Uri> PlanEndpointAsync(ProviderModelReference reference, CancellationToken cancellationToken)
  {
    var profile = await FindAsync(reference, cancellationToken);
    return profile.ExternalEndpoint ?? ManagedEndpoint(ManagedIdentity(profile));
  }

  internal async Task<IReadOnlyList<LocalRuntimeModelStatus>> GetStatusAsync(CancellationToken cancellationToken)
  {
    var statuses = new List<LocalRuntimeModelStatus>();
    foreach (var profile in await GetProfilesAsync(cancellationToken))
    {
      var server = _servers.GetValueOrDefault(ManagedIdentity(profile));
      var endpoint = profile.ExternalEndpoint ?? (server?.Process?.HasExited != true ? server?.Endpoint : null);
      string? version = null;
      var context = profile.Model.Capabilities?.ContextTokens;
      var state = "installed";
      if (endpoint is not null)
      {
        try
        {
          using var status = await GetJsonAsync(endpoint, "/v1/status", profile.Key, cancellationToken);
          EnsureStatus(status.RootElement, profile.WireModel);
          version = ReadString(status.RootElement, "engine");
          context = ReadInt(status.RootElement, "cache_max_tokens") ?? context;
          state = ReadBool(status.RootElement, "loaded") ? "loaded" : "unloaded";
        }
        catch (OllamaProviderException) { state = "unavailable"; }
      }
      statuses.Add(new(profile.Model.Name, ModelProviderIds.Strata, version, state, context,
        profile.ExternalEndpoint is null));
    }
    return statuses;
  }

  internal async Task<Target> ResolveAsync(ProviderModelReference reference, CancellationToken cancellationToken)
  {
    var profile = await FindAsync(reference, cancellationToken);
    if (profile.ExternalEndpoint is { } external)
      return new(profile, external, null);

    await _startup.WaitAsync(cancellationToken);
    try
    {
      var identity = ManagedIdentity(profile);
      if (!_servers.TryGetValue(identity, out var server) || server.Process?.HasExited == true
        || (server.Process is null && !await MatchesInstanceAsync(server.Endpoint, profile, server.Instance, cancellationToken)))
      {
        _servers.TryRemove(identity, out _);
        server?.Process?.Dispose();
        server = await StartServerAsync(profile, await settings.GetAsync(cancellationToken), cancellationToken);
        _servers[identity] = server;
      }
      var owned = ResidentEndpoint(profile, server.Endpoint, server.Instance);
      await residency.ObserveEndpointAsync(owned, cancellationToken);
      return new(profile, server.Endpoint, owned, server.Instance);
    }
    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
    {
      throw Error("strata-start-failed", "The managed Strata profile or executable could not be opened.", 503, failure);
    }
    finally { _startup.Release(); }
  }

  internal async Task<InferenceLease> AcquireInferenceAsync(Target target, CancellationToken cancellationToken)
  {
    var profile = target.Profile;
    var reservation = await residency.ReserveAsync(target.Endpoint, profile.WireModel, target.Owned, cancellationToken);
    try
    {
      long? loadNanoseconds = null;
      using var status = await GetJsonAsync(target.Endpoint, "/v1/status", profile.Key, cancellationToken);
      EnsureStatus(status.RootElement, profile.WireModel);
      var loadedBefore = ReadBool(status.RootElement, "loaded");
      if (target.Owned is { } owned)
      {
        if (target.Instance is null || !await MatchesInstanceAsync(target.Endpoint, profile, target.Instance, cancellationToken))
          throw Error("strata-instance-changed", "The managed Strata instance changed before inference.", 409);
        if (loadedBefore) loadNanoseconds = 0;
        else
        {
          var attempted = new HashSet<(Uri, string)>();
          while (await residency.ReleaseIdleModelAsync(owned, profile.WireModel, profile.MinimumVramBytes ?? 0,
            attempted, cancellationToken)) { }
          while (true)
          {
            try
            {
              var loadStarted = Stopwatch.GetTimestamp();
              using var loaded = await ControlAsync(target.Endpoint, "/v1/load", profile, cancellationToken);
              if (ReadBool(loaded.RootElement, "loaded"))
              {
                loadNanoseconds = Stopwatch.GetElapsedTime(loadStarted).Ticks * 100;
                break;
              }
              throw Error("strata-load-unverified", "Strata did not confirm that the selected model loaded.", 409);
            }
            catch (OllamaProviderException failure) when (failure.IsMemoryPressure)
            {
              if (!await residency.ReleaseIdleModelAsync(owned, profile.WireModel, null, attempted, cancellationToken)) throw;
            }
            catch (OllamaProviderException failure) when (failure.HttpStatus == 409)
            {
              // Another request may have completed the load between status and POST.
              using var live = await GetJsonAsync(target.Endpoint, "/v1/status", profile.Key, cancellationToken);
              if (!ReadBool(live.RootElement, "loaded")) throw;
              break;
            }
          }
        }
      }
      else if (!loadedBefore && !ReadBool(status.RootElement, "auto_load"))
      {
        var started = Stopwatch.GetTimestamp();
        try
        {
          using var loaded = await ControlAsync(target.Endpoint, "/v1/load", profile, cancellationToken);
          EnsureStatus(loaded.RootElement, profile.WireModel);
          if (!ReadBool(loaded.RootElement, "loaded"))
            throw Error("strata-load-unverified", "Strata did not confirm that the selected model loaded.", 409);
        }
        catch (OllamaProviderException failure) when (failure.HttpStatus == 409)
        {
          using var live = await GetJsonAsync(target.Endpoint, "/v1/status", profile.Key, cancellationToken);
          EnsureStatus(live.RootElement, profile.WireModel);
          if (!ReadBool(live.RootElement, "loaded")) throw;
        }
        loadNanoseconds = Stopwatch.GetElapsedTime(started).Ticks * 100;
      }
      return new(reservation, loadNanoseconds);
    }
    catch
    {
      await reservation.DisposeAsync();
      throw;
    }
  }

  private static string? ResolveCliPath(ApplicationSettings configured)
  {
    if (configured.StrataCliPath.Length != 0) return configured.StrataCliPath;
    if (!OperatingSystem.IsWindows() || configured.StrataUrl.Length != 0) return null;

    var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA")
      ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    if (!Path.IsPathFullyQualified(localAppData)) return null;
    var terminalDirectory = Path.Combine(localAppData, "Strata", "terminal", "current");
    var cliPath = Path.Combine(terminalDirectory, "strata.py");
    var pythonPath = Path.Combine(terminalDirectory, "python", "python.exe");
    return File.Exists(cliPath) && File.Exists(pythonPath) ? cliPath : null;
  }

  private async Task<IReadOnlyList<Profile>> DiscoverInstalledAsync(string cliPath, string installDirectory, CancellationToken cancellationToken)
  {
    var start = Command(cliPath, "models", "list", "--installed", "--output", "json");
    if (installDirectory.Length != 0)
    {
      start.ArgumentList.Add("--install-dir");
      start.ArgumentList.Add(installDirectory);
    }
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(TimeSpan.FromSeconds(15));
    using var process = Process.Start(start) ?? throw Error("strata-cli-start", "Strata Terminal could not start.", 503);
    var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
    try
    {
      using var catalog = await ReadJsonAsync(process.StandardOutput.BaseStream, deadline.Token);
      await process.WaitForExitAsync(deadline.Token);
      await error;
      if (process.ExitCode != 0 || !catalog.RootElement.TryGetProperty("models", out var models)
        || models.ValueKind != JsonValueKind.Array)
        throw Error("strata-catalog-invalid", "Strata Terminal did not return a valid installed-model catalog.", 502);

      var output = new List<Profile>();
      foreach (var row in models.EnumerateArray())
      {
        var path = ReadString(row, "source_config");
        var id = ReadString(row, "id");
        if (id is null || path is null || !Path.IsPathFullyQualified(path) || !File.Exists(path)
          || ReadString(row, "component_status") != "present") continue;
        try
        {
          await using var configInput = File.OpenRead(path);
          using var document = await ReadJsonAsync(configInput, deadline.Token);
          var config = document.RootElement;
          var revision = ReadString(row, "source_sha256");
          var modelName = ReadString(config, "model_name") ?? ReadString(row, "alias") ?? ReadString(row, "name") ?? id;
          var canonicalPath = Path.GetFullPath(path);
          var identity = $"{id}@{Hash(OperatingSystem.IsWindows() ? canonicalPath.ToUpperInvariant() : canonicalPath)[..12]}";
          var reference = new ProviderModelReference(ModelProviderIds.Strata, identity);
          var backend = ReadString(config, "backend") ?? ReadString(row, "backend");
          var context = ReadInt(row, "context_tokens");
          var capabilities = new ProviderModelCapabilities(true, true, false, false, false,
            context, "strata-installed-profile", false,
            ContextLimit: context is > 0 ? new(context.Value, ProviderContextLimit.RuntimeWindow, "strata-installed-profile") : null);
          var displayName = ReadString(row, "name") ?? modelName;
          output.Add(new Profile(new InstalledModel(reference.Qualified, null, null, revision, ModelProviderIds.Strata,
            displayName == id ? displayName : $"{displayName} (Strata · {id})", capabilities), modelName, null, canonicalPath,
            backend == "hip" ? "rocm" : backend, ReadGpu(config), ReadInt(config, "min_free_vram_mib") * 1_048_576L,
            ReadString(config, "api_key"), Lazy: ReadBool(config, "lazy_load")));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException)
        {
          logger.LogDebug(failure, "One installed Strata profile could not be read.");
        }
      }
      return output.DistinctBy(profile => profile.Model.Name, StringComparer.Ordinal).ToArray();
    }
    catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
    {
      throw Error("strata-catalog-timeout", "Strata Terminal did not finish model discovery in time.", 504, failure);
    }
    finally
    {
      StopChild(process);
      try { await error; }
      catch (OperationCanceledException) { }
    }
  }

  internal async Task<IReadOnlyList<Profile>> DiscoverEndpointAsync(Uri endpoint, CancellationToken cancellationToken)
  {
    var key = Environment.GetEnvironmentVariable("AGENTIC_ROUTER_STRATA_API_KEY");
    using var status = await GetJsonAsync(endpoint, "/v1/status", key, cancellationToken);
    var wireModel = ReadString(status.RootElement, "model");
    if (string.IsNullOrWhiteSpace(wireModel) || ReadString(status.RootElement, "service") != "strata")
      throw Error("strata-protocol-invalid", "The endpoint did not identify itself as a Strata server with a model.", 502);
    var caps = await ReadCapabilitiesAsync(endpoint, key, ReadInt(status.RootElement, "cache_max_tokens"), cancellationToken);
    var reference = new ProviderModelReference(ModelProviderIds.Strata, wireModel);
    return [new(new InstalledModel(reference.Qualified, null, null, null, ModelProviderIds.Strata,
      $"{wireModel} (Strata)", caps), wireModel, endpoint, Key: key)];
  }

  private async Task<ProviderModelCapabilities> ReadCapabilitiesAsync(
    Uri endpoint, string? key, int? context, CancellationToken cancellationToken)
  {
    using var props = await GetJsonAsync(endpoint, "/props", key, cancellationToken);
    var root = props.RootElement;
    var template = Child(root, "chat_template_caps");
    var tools = ReadBool(template, "supports_tools") && ReadBool(template, "supports_tool_calls");
    var reasoning = ReadBool(template, "supports_preserve_reasoning");
    var vision = ReadBool(Child(root, "modalities"), "vision");
    var reported = ReadInt(Child(root, "default_generation_settings"), "n_ctx");
    var window = reported is > 0 ? reported : context;
    return new(true, true, tools, vision, false, window,
      "strata-serving-profile", true, StructuredOutput: true, Reasoning: reasoning,
      MaximumImageCount: vision ? CapabilityLimits.MaximumImageCount : 0,
      MaximumImageBytes: vision ? CapabilityLimits.MaximumImageBytes : 0,
      SupportedImageMimeTypes: vision ? CapabilityLimits.ImageMimeTypes : null,
      AdapterGenerationParameters: ["temperature", "topP", "topK", "minP", "repeatPenalty", "repeatLastN", "seed", "maximumOutputTokens"],
      ThinkingModes: reasoning ? ["disabled", "low", "medium", "high"] : [],
      ContextLimit: window is > 0 ? new(window.Value, ProviderContextLimit.RuntimeWindow,
        reported is > 0 ? "strata-props" : "strata-serving-profile") : null);
  }

  private async Task<Server> StartServerAsync(Profile profile, ApplicationSettings configured, CancellationToken cancellationToken)
  {
    var cliPath = ResolveCliPath(configured)
      ?? throw Error("strata-cli-missing", "The Strata Terminal entry point could not be found.", 503);
    await using (var config = File.OpenRead(profile.ConfigPath!))
    {
      var digest = Convert.ToHexString(await SHA256.HashDataAsync(config, cancellationToken));
      if (!string.Equals(digest, profile.Model.Digest, StringComparison.OrdinalIgnoreCase))
        throw Error("strata-profile-changed", "The installed Strata profile changed. Refresh the model catalog and retry.", 409);
    }
    var identity = ManagedIdentity(profile);
    var endpoint = ManagedEndpoint(identity);
    Directory.CreateDirectory(stateDirectory);
    var readyPath = Path.Combine(stateDirectory, identity + ".json");
    if (File.Exists(readyPath))
    {
      var instance = await ReadReadyInstanceAsync(readyPath, cancellationToken);
      if (instance is not null && await MatchesInstanceAsync(endpoint, profile, instance, cancellationToken))
        return new(endpoint, null, instance, profile.Key);
      File.Delete(readyPath);
    }
    if (_servers.Values.Any(server => server.Endpoint == endpoint && server.Process?.HasExited != true))
      throw Error("strata-port-occupied", "The managed Strata port is already assigned to another active profile.", 409);
    try { await ManagedRuntimePort.ReclaimAsync(endpoint.Port, "Strata", logger, cancellationToken); }
    catch (ManagedRuntimePortException failure) { throw Error("strata-port-occupied", failure.Message, 409, failure); }

    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(TimeSpan.FromMinutes(3));
    var owned = ResidentEndpoint(profile, endpoint, null);
    var attempted = new HashSet<(Uri, string)>();
    await using var reservation = await residency.ReserveAsync(endpoint, profile.WireModel, null, deadline.Token);
    while (!profile.Lazy && await residency.ReleaseIdleModelAsync(owned, profile.WireModel, profile.MinimumVramBytes ?? 0,
      attempted, deadline.Token)) { }

    var start = Command(cliPath, "serve", "--profile", profile.ConfigPath!, "--host", "127.0.0.1",
      "--port", endpoint.Port.ToString(CultureInfo.InvariantCulture), "--offline", "--quiet", "--ready-file", readyPath);
    // Strata refuses hook/MCP configurations in offline mode rather than executing them.
    var process = Process.Start(start) ?? throw Error("strata-start-failed", "The managed Strata server could not start.", 503);
    process.OutputDataReceived += (_, _) => { };
    process.ErrorDataReceived += (_, _) => { };
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    var accepted = false;
    try
    {
      while (!process.HasExited)
      {
        var instance = await ReadReadyInstanceAsync(readyPath, deadline.Token);
        if (instance is not null && await MatchesInstanceAsync(endpoint, profile, instance, deadline.Token))
        {
          accepted = true;
          return new(endpoint, process, instance, profile.Key);
        }
        await Task.Delay(100, deadline.Token);
      }
      throw Error("strata-start-failed", "Strata ended before becoming ready. Check the installed profile, GPU memory and engine.", 503);
    }
    catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
    {
      throw Error("strata-start-timeout", "Strata did not become ready in time.", 504, failure);
    }
    finally
    {
      // A successfully returned process is tracked by the caller.
      if (!accepted)
      {
        StopChild(process);
        process.Dispose();
      }
    }
  }

  private static async Task<string?> ReadReadyInstanceAsync(string path, CancellationToken cancellationToken)
  {
    if (!File.Exists(path)) return null;
    try
    {
      await using var input = File.OpenRead(path);
      using var ready = await ReadJsonAsync(input, cancellationToken);
      return ReadString(ready.RootElement, "instance_id");
    }
    catch (Exception failure) when (failure is IOException or JsonException) { return null; }
  }

  private DirectModelResidency.ResidentEndpoint ResidentEndpoint(Profile profile, Uri endpoint, string? instance) =>
    new(endpoint, profile.Backend, profile.Gpu, async cancellationToken =>
    {
      if (instance is null || !await MatchesInstanceAsync(endpoint, profile, instance, cancellationToken)) return [];
      using var status = await GetJsonAsync(endpoint, "/v1/status", profile.Key, cancellationToken);
      return ReadBool(status.RootElement, "loaded") ? [profile.WireModel] : [];
    }, async (_, cancellationToken) =>
    {
      if (instance is null || !await MatchesInstanceAsync(endpoint, profile, instance, cancellationToken))
        throw Error("strata-instance-changed", "The managed Strata instance changed before unload.", 409);
      using var unloaded = await ControlAsync(endpoint, "/v1/unload", profile, cancellationToken);
    });

  private async Task<bool> MatchesInstanceAsync(Uri endpoint, Profile profile, string instance, CancellationToken cancellationToken)
  {
    // A ready file can outlive a managed server. Avoid HTTP probes until its port has a listener.
    if (profile.ExternalEndpoint is null && !ManagedRuntimePort.HasListener(endpoint.Port)) return false;
    try
    {
      using var telemetry = await GetJsonAsync(endpoint, "/v1/telemetry", profile.Key, cancellationToken);
      if (ReadString(Child(telemetry.RootElement, "instance"), "id") != instance) return false;
      using var status = await GetJsonAsync(endpoint, "/v1/status", profile.Key, cancellationToken);
      return ReadString(status.RootElement, "service") == "strata" && ReadString(status.RootElement, "model") == profile.WireModel;
    }
    catch (OllamaProviderException) { return false; }
  }

  private static void EnsureStatus(JsonElement status, string model)
  {
    if (ReadString(status, "service") != "strata" || ReadString(status, "model") != model)
      throw Error("strata-instance-changed", "The Strata endpoint no longer serves the selected profile.", 409);
  }

  private async Task<JsonDocument> ControlAsync(Uri endpoint, string path, Profile profile, CancellationToken cancellationToken)
  {
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(TimeSpan.FromMinutes(3));
    try
    {
      return await SendAsync(endpoint, path, profile.Key, new { model = profile.WireModel }, deadline.Token);
    }
    catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
    {
      throw Error("strata-control-timeout", "Strata did not finish the model operation in time.", 504, failure);
    }
  }

  private Task<JsonDocument> GetJsonAsync(Uri endpoint, string path, string? key, CancellationToken cancellationToken) =>
    SendAsync(endpoint, path, key, null, cancellationToken);

  private async Task<JsonDocument> SendAsync(Uri endpoint, string path, string? key, object? body, CancellationToken cancellationToken)
  {
    using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(endpoint, path));
    if (key is not null) request.Headers.Authorization = new("Bearer", key);
    if (body is not null) request.Content = JsonContent.Create(body);
    using var client = http.CreateClient(path == "/v1/load" ? InferenceHttpClientName : HttpClientName);
    try
    {
      using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
      var payload = await ReadJsonAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken);
      if (response.IsSuccessStatusCode) return payload;
      using (payload)
      {
        var error = payload.RootElement.TryGetProperty("error", out var value) ? value : default;
        var message = ReadString(error, "message");
        var pressure = response.StatusCode == HttpStatusCode.ServiceUnavailable
          && message?.StartsWith("the GPU is in use by another program:", StringComparison.Ordinal) == true;
        throw Error(pressure ? "strata-vram-unavailable" : "strata-request-failed", pressure
          ? "Strata could not load the model with the available GPU memory."
          : $"Strata returned HTTP {(int)response.StatusCode} for its runtime API.", (int)response.StatusCode, memoryPressure: pressure);
      }
    }
    catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
    { throw Error("strata-runtime-timeout", "The Strata runtime did not respond in time.", 504, failure); }
    catch (Exception failure) when (failure is HttpRequestException or IOException or JsonException)
    { throw Error("strata-runtime-unavailable", "The Strata runtime is unreachable or returned an invalid response.", 502, failure); }
  }

  internal static ProcessStartInfo Command(string path, params string[] args)
  {
    if (OperatingSystem.IsWindows() && Path.GetExtension(path).Equals(".cmd", StringComparison.OrdinalIgnoreCase))
    {
      // The Terminal distribution installs a PATH launcher next to or one level below strata.py.
      var directory = Path.GetDirectoryName(path)!;
      path = new[] { Path.Combine(directory, "strata.py"), Path.GetFullPath(Path.Combine(directory, "..", "strata.py")) }
        .FirstOrDefault(File.Exists) ?? throw Error("strata-launcher-unsupported",
          "Select the packaged Strata launcher, its strata.py entry point, or a native executable.", 400);
    }
    var start = new ProcessStartInfo(path)
    {
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true
    };
    if (Path.GetExtension(path).Equals(".py", StringComparison.OrdinalIgnoreCase))
    {
      var folder = Path.GetDirectoryName(path)!;
      start.FileName = Path.Combine(folder, OperatingSystem.IsWindows() ? "python/python.exe" : "python/bin/python3");
      start.ArgumentList.Add(path);
    }
    foreach (var argument in args) start.ArgumentList.Add(argument);
    return start;
  }

  private static async Task<JsonDocument> ReadJsonAsync(Stream input, CancellationToken cancellationToken)
  {
    const int maximum = 2 * 1024 * 1024;
    using var output = new MemoryStream();
    var buffer = new byte[8_192];
    int count;
    while ((count = await input.ReadAsync(buffer, cancellationToken)) > 0)
    {
      if (output.Length + count > maximum) throw new JsonException("Strata response exceeds the supported size.");
      output.Write(buffer, 0, count);
    }
    output.Position = 0;
    return await JsonDocument.ParseAsync(output, cancellationToken: cancellationToken);
  }

  private static void StopChild(Process process)
  {
    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    catch (InvalidOperationException) { }
  }

  private static bool IsDiscoveryFailure(Exception failure) =>
    failure is OllamaProviderException or IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception;

  private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

  private static string ManagedIdentity(Profile profile) => Hash(profile.Model.Name + "\n" + profile.Model.Digest);

  private static Uri ManagedEndpoint(string identity) =>
    new($"http://127.0.0.1:{FirstManagedPort + Convert.ToUInt32(identity[..8], 16) % ManagedPorts}");

  private static int? ReadGpu(JsonElement config) => ReadInt(config, "gpu") ??
    (config.TryGetProperty("gpu", out var gpu) && gpu.ValueKind == JsonValueKind.Array && gpu.GetArrayLength() == 1
      && gpu[0].TryGetInt32(out var index) ? index : null);

  internal static string? ReadString(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object
    && value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

  private static bool ReadBool(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object
    && value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.True;

  private static int? ReadInt(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object
    && value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.Number
    && property.TryGetInt32(out var result) ? result : null;

  private static JsonElement Child(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object
    && value.TryGetProperty(key, out var child) ? child : default;

  internal static OllamaProviderException Error(string stage, string message, int status, Exception? cause = null,
    bool memoryPressure = false) => new(stage, message, message, status, true, cause, isMemoryPressure: memoryPressure);
}
