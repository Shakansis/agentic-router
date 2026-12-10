using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Providers.Ollama;

namespace AgenticRouter.Api.Runtime;

public sealed partial class SeppiaRuntime(SeppiaHttp http, ISettingsStore settings, DirectModelResidency residency,
  ILogger<SeppiaRuntime> logger, string profilePath, int loopbackPort) : BackgroundService
{
  internal const string ModelId = "qwen4-35b-a3b-dflash2-hybrid";
  internal Uri Endpoint { get; } = new UriBuilder(Uri.UriSchemeHttp, "127.0.0.1", loopbackPort).Uri;
  private const int MinimumContextTokens = 4096;
  private const int MaximumRuntimeContextTokens = 1048576;
  private static readonly ProviderModelReference Reference = new(ModelProviderIds.Seppia, ModelId);
  private readonly SemaphoreSlim _lifecycle = new(1, 1);
  private readonly SemaphoreSlim _inference = new(1, 1);
  private readonly SemaphoreSlim _profiles = new(1, 1);
  private readonly object _timingGate = new();
  private readonly Dictionary<string, Timing> _timings = new(StringComparer.Ordinal);
  private readonly Queue<string> _timingOrder = new();
  private ProfileState? _profileState;
  private SeppiaManagedSettings? _legacy;
  private bool _legacyRead;
  private volatile bool _loaded;
  private Server? _server;
  private WindowsProcessJob? _processJob;
  private long _lastInferenceEnded;

  private sealed record ProfileState(SeppiaManagedSettings? Configured, SeppiaManagedSettings? Profile, InstalledModel? Model);
  private sealed record Server(Process Process, string WireModel, int ContextTokens, SeppiaManagedSettings Profile)
  {
    public bool StopRequired { get; set; }
  }
  internal sealed record Timing(int Prefilled, int Reused, int Generated, long PrefillNanoseconds, long DecodeNanoseconds);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
    while (await timer.WaitForNextTickAsync(stoppingToken))
    {
      if (Volatile.Read(ref _server) is not { } idleCandidate || !await _inference.WaitAsync(0, stoppingToken))
        continue;
      try
      {
        var idleSeconds = idleCandidate.Profile.IdleTimeoutSeconds;
        if (Stopwatch.GetElapsedTime(_lastInferenceEnded) < TimeSpan.FromSeconds(idleSeconds)) continue;
        await _lifecycle.WaitAsync(stoppingToken);
        try
        {
          if (!ReferenceEquals(_server, idleCandidate)) continue;
          var processId = idleCandidate.Process.Id;
          idleCandidate.StopRequired = true;
          await StopServerAsync();
          logger.LogInformation("Stopped owned Seppia process {ProcessId} after {IdleTimeoutSeconds} seconds of inactivity.",
            processId, idleSeconds);
        }
        finally { _lifecycle.Release(); }
      }
      catch (Exception failure) when (!stoppingToken.IsCancellationRequested
        && failure is InvalidOperationException or Win32Exception or OperationCanceledException)
      {
        logger.LogWarning(failure, "Could not confirm that the idle Seppia process stopped.");
      }
      finally { _inference.Release(); }
    }
  }

  internal async Task<InstalledModel?> GetModelAsync(SeppiaManagedSettings? configured, CancellationToken cancellationToken) =>
    (await GetProfileAsync(configured, cancellationToken)).Model;

  private async Task<ProfileState> GetProfileAsync(SeppiaManagedSettings? configured, CancellationToken cancellationToken)
  {
    await _profiles.WaitAsync(cancellationToken);
    try
    {
      if (_profileState is { } state && state.Configured == configured) return state;
      if (!_legacyRead && string.IsNullOrEmpty(configured?.Model))
      {
        _legacy = await ReadLegacyProfileAsync(cancellationToken);
        _legacyRead = true;
      }
      var profile = string.IsNullOrEmpty(configured?.Model) ? _legacy : configured;
      if (profile is not null && !string.IsNullOrEmpty(configured?.Executable))
        profile = profile with { Executable = configured.Executable };
      else if (profile is not null && string.IsNullOrEmpty(profile.Executable))
        profile = profile with { Executable = Setup.EngineExecutables.Find(ModelProviderIds.Seppia).FirstOrDefault() ?? "" };
      var validated = await ValidateProfileAsync(configured, profile, cancellationToken);
      Volatile.Write(ref _profileState, validated);
      return validated;
    }
    finally { _profiles.Release(); }
  }

  private async Task<SeppiaManagedSettings?> ReadLegacyProfileAsync(CancellationToken cancellationToken)
  {
    try
    {
      if (!File.Exists(profilePath)) return null;
      await using var stream = File.OpenRead(profilePath);
      return await JsonSerializer.DeserializeAsync<SeppiaManagedSettings>(stream, JsonSerializerOptions.Web, cancellationToken);
    }
    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException)
    {
      logger.LogWarning(failure, "Seppia profile could not be read.");
      return null;
    }
  }

  private async Task<ProfileState> ValidateProfileAsync(SeppiaManagedSettings? configured,
    SeppiaManagedSettings? profile, CancellationToken cancellationToken)
  {
    if (profile is null) return new(configured, null, null);
    try
    {
      if (!ValidFile(profile.Executable) || !ValidFile(profile.Model) || !ValidFile(profile.Vision)
        || !ValidFile(Path.Combine(profile.Drafter ?? "", "config.json"))
        || !ValidFile(Path.Combine(profile.Drafter ?? "", "model.safetensors"))
        || profile.ContextTokens is < MinimumContextTokens or > MaximumRuntimeContextTokens || profile.GpuIndex < 0 || profile.MinimumVramMib < 0)
        throw new InvalidDataException("The Seppia profile contains invalid paths or runtime parameters.");
      if (profile.IdleTimeoutSeconds <= 0)
        throw new InvalidDataException("The Seppia profile idle timeout must be a positive number of seconds.");
      int? declaredContext = null;
      try { declaredContext = await GgufModelMetadata.ReadContextLengthAsync(profile.Model, cancellationToken); }
      catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
      {
        logger.LogWarning(failure, "The Seppia model's declared context window could not be read.");
      }
      if (declaredContext is < MinimumContextTokens)
        throw new InvalidDataException("The Seppia model's declared context is below the minimum supported by the runtime.");
      var limits = declaredContext is int maximum
        ? new ProviderContextOverrideLimits(MinimumContextTokens, Math.Min(maximum, MaximumRuntimeContextTokens)) : null;
      if (limits is not null && profile.ContextTokens > limits.MaximumTokens)
      {
        logger.LogWarning("Seppia profile context {Requested} reduced to the model limit of {Maximum} tokens.",
          profile.ContextTokens, limits.MaximumTokens);
        profile = profile with { ContextTokens = limits.MaximumTokens };
      }
      var capabilities = SeppiaConnection.Capabilities(profile.ContextTokens, "seppia-installed-profile", true) with
      {
        ContextOverrideLimits = limits,
        ContextLimit = declaredContext is int tokens ? new(tokens, ProviderContextLimit.ModelWindow, "gguf-context-length") : null
      };
      var model = new InstalledModel(Reference.Qualified, null, null, Provider: ModelProviderIds.Seppia,
        DisplayName: "Qwen4-35B-A3B · Seppia DFlash2 Hybrid", Capabilities: capabilities);
      return new(configured, profile, model);
    }
    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException
      or ArgumentException or InvalidDataException)
    {
      logger.LogWarning(failure, "Seppia profile could not be read.");
      return new(configured, null, null);
    }
  }

  internal string? EngineVersion => Volatile.Read(ref _profileState)?.Profile?.EngineVersion;

  internal LocalRuntimeModelStatus? Status => Volatile.Read(ref _profileState) is { Model: { } model } state
    ? new(model.Name, ModelProviderIds.Seppia, state.Profile?.EngineVersion, _loaded ? "loaded" : "installed",
      (_loaded ? Volatile.Read(ref _server)?.ContextTokens : null) ?? model.Capabilities!.ContextTokens, true)
    : null;

  internal async ValueTask<LocalInferenceLease> AcquireAsync(ProviderModelReference reference,
    int? contextWindowOverrideTokens, CancellationToken cancellationToken)
  {
    var configured = await settings.GetAsync(cancellationToken);
    if (configured.SeppiaUrl.Length != 0)
      throw Error("endpoint-changed", "The configured Seppia connection changed before inference.", 409);
    var managed = await GetProfileAsync(configured.SeppiaManaged, cancellationToken);
    if (reference != Reference || managed.Profile is not { } profile || managed.Model?.Capabilities is not { } capabilities)
      throw Error("model-unavailable", "The Seppia model profile is unavailable.", 404);
    var contextTokens = contextWindowOverrideTokens ?? profile.ContextTokens;
    if (contextWindowOverrideTokens is not null && capabilities.ContextOverrideLimits?.Includes(contextTokens) != true)
      throw Error("context-override-out-of-range", "The requested Seppia context window is out of range.", 400);
    var owned = new DirectModelResidency.ResidentEndpoint(Endpoint, "cuda", profile.GpuIndex,
      _ => Task.FromResult<IReadOnlyList<string>>(_loaded ? [ModelId] : []),
      (_, token) => StopWorkerAsync(token));
    // Seppia has one active worker and no request-scoped abort. Keep the queue
    // at the Host so cancellation can retire this worker without cancelling a peer.
    await _inference.WaitAsync(cancellationToken);
    IAsyncDisposable? reservation = null;
    try
    {
      reservation = await residency.ReserveAsync(Endpoint, ModelId, owned, cancellationToken);
      if (Volatile.Read(ref _server) is { } existing
        && (existing.StopRequired || existing.ContextTokens != contextTokens || existing.Profile != profile))
      {
        logger.LogInformation("Recycling owned Seppia process {ProcessId}: context {OldContextTokens} -> {NewContextTokens}, pending stop {StopRequired}.",
          existing.Process.Id, existing.ContextTokens, contextTokens, existing.StopRequired);
        await StopWorkerAsync(cancellationToken);
      }

      if (Volatile.Read(ref _server) is not { Process.HasExited: false })
      {
        try { await ManagedRuntimePort.ReclaimAsync(Endpoint.Port, "Seppia", logger, cancellationToken); }
        catch (ManagedRuntimePortException failure) { throw Error("port-occupied", failure.Message, 409, failure); }

        // Residency eviction can stop another endpoint while holding
        // the residency gate. Do not acquire that gate under a lifecycle lock.
        var attempted = new HashSet<(Uri, string)>();
        while (await residency.ReleaseIdleModelAsync(owned, ModelId, profile.MinimumVramMib * 1_048_576L,
          attempted, cancellationToken)) { }
      }

      await _lifecycle.WaitAsync(cancellationToken);
      try
      {
        if (_server is { Process.HasExited: false } server)
        {
          if (!await HasIdentityAsync(server.WireModel, cancellationToken))
            throw Error("instance-changed", "The managed Seppia listener changed before inference.", 409);
          return CreateInferenceLease(reservation, server, 0);
        }

        _loaded = false;
        if (_server is { Process.HasExited: true } exited)
          logger.LogWarning("Owned Seppia process {ProcessId} exited with code {ExitCode}; loading it again for inference.",
            exited.Process.Id, exited.Process.ExitCode);
        await StopServerAsync();
        var started = Stopwatch.GetTimestamp();
        server = await StartServerAsync(profile, contextTokens, cancellationToken);
        _server = server;
        _loaded = !server.Process.HasExited;
        logger.LogInformation("Started owned Seppia process {ProcessId} with context {ContextTokens} on port {Port}.",
          server.Process.Id, server.ContextTokens, Endpoint.Port);
        return CreateInferenceLease(reservation, server, Stopwatch.GetElapsedTime(started).Ticks * 100);
      }
      finally { _lifecycle.Release(); }
    }
    catch
    {
      try { if (reservation is not null) await reservation.DisposeAsync(); }
      finally { _inference.Release(); }
      throw;
    }
  }

  private LocalInferenceLease CreateInferenceLease(IAsyncDisposable reservation, Server server, long loadNanoseconds) =>
    new(new InferenceReservation(reservation, this), server.WireModel, loadNanoseconds,
      () => CancelInferenceAsync(server));

  private sealed class InferenceReservation(IAsyncDisposable residencyLease, SeppiaRuntime runtime) : IAsyncDisposable
  {
    public async ValueTask DisposeAsync()
    {
      try { await residencyLease.DisposeAsync(); }
      finally
      {
        runtime._lastInferenceEnded = Stopwatch.GetTimestamp();
        runtime._inference.Release();
      }
    }
  }

  private async ValueTask CancelInferenceAsync(Server server)
  {
    await _lifecycle.WaitAsync();
    try
    {
      if (!ReferenceEquals(_server, server)) return;
      server.StopRequired = true;
      var processId = server.Process.Id;
      await StopServerAsync();
      logger.LogInformation("Stopped owned Seppia process {ProcessId} after inference cancellation.", processId);
    }
    catch (Exception failure) when (failure is InvalidOperationException or Win32Exception or OperationCanceledException)
    {
      logger.LogWarning(failure, "Could not confirm Seppia stopped after inference cancellation. The worker must stop before reuse.");
    }
    finally { _lifecycle.Release(); }
  }

  private async Task<Server> StartServerAsync(SeppiaManagedSettings profile, int contextTokens, CancellationToken cancellationToken)
  {
    var wireModel = $"seppia-{Guid.NewGuid():N}";
    var info = new ProcessStartInfo(profile.Executable)
    {
      WorkingDirectory = Path.GetDirectoryName(profile.Executable)!,
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true
    };
    foreach (var argument in new[]
    {
      "serve", profile.Model, "--host", Endpoint.Host, "--port", Endpoint.Port.ToString(CultureInfo.InvariantCulture),
      "--model-id", wireModel, "--ctx", contextTokens.ToString(CultureInfo.InvariantCulture), "--embed-host",
      "--quant", "kv=seal2,vision=w4a8", "--kv-disk", "off", "--drafter", "hybrid", "--drafter-path", profile.Drafter,
      "--vram-budget", "auto", "--vision", profile.Vision
    }) info.ArgumentList.Add(argument);
    info.Environment["CUDA_VISIBLE_DEVICES"] = profile.GpuIndex.ToString(CultureInfo.InvariantCulture);
    const int startupTimeoutMinutes = 4;
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(TimeSpan.FromMinutes(startupTimeoutMinutes));
    var process = new Process { StartInfo = info, EnableRaisingEvents = true };
    process.OutputDataReceived += (_, data) => CaptureTiming(data.Data);
    process.ErrorDataReceived += (_, data) => CaptureTiming(data.Data);
    process.Exited += (_, _) =>
    {
      if (Volatile.Read(ref _server)?.Process == process) _loaded = false;
    };
    var ready = false;
    var launched = false;
    try
    {
      launched = process.Start();
      if (!launched) throw Error("start-failed", "Could not launch Seppia.", 503);
      if (OperatingSystem.IsWindows())
      {
        _processJob ??= WindowsProcessJob.Create();
        _processJob.Add(process);
      }
      logger.LogInformation("Loading owned Seppia process {ProcessId} with context {ContextTokens}; waiting for port {Port}.",
        process.Id, contextTokens, Endpoint.Port);
      process.BeginOutputReadLine();
      process.BeginErrorReadLine();
      while (!process.HasExited)
      {
        if (OperatingSystem.IsWindows() && WindowsTcpOwner.TryGetOwnerProcessId(Endpoint.Port, out var owner) && owner != process.Id)
          throw Error("port-occupied", $"Another process took managed Seppia port {Endpoint.Port} during startup.", 409);
        if (await HasIdentityAsync(wireModel, deadline.Token, SeppiaHttp.StartupClientName))
        {
          ready = true;
          return new(process, wireModel, contextTokens, profile);
        }
        await Task.Delay(400, deadline.Token);
      }
      throw Error("start-exited", $"Seppia exited during startup (code {process.ExitCode}).", 503);
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
      throw Error("start-timeout",
        FormattableString.Invariant($"Seppia did not become ready on loopback within {startupTimeoutMinutes} minutes (requested context: {contextTokens} tokens)."),
        503);
    }
    catch (Exception failure) when (failure is IOException or Win32Exception or UnauthorizedAccessException)
    {
      throw Error("start-failed", "Could not launch the installed Seppia executable.", 503, failure);
    }
    finally
    {
      if (!ready)
      {
        try { if (launched) await StopProcessAsync(process); }
        finally { process.Dispose(); }
      }
    }
  }

  private async Task<bool> HasIdentityAsync(string wireModel, CancellationToken cancellationToken,
    string clientName = SeppiaHttp.CatalogClientName)
  {
    try
    {
      var models = await http.ReadModelsAsync(Endpoint, cancellationToken, clientName);
      return models.Any(model => model.Id == wireModel);
    }
    catch (OllamaProviderException) { return false; }
  }

  internal async ValueTask<Timing?> ReadTimingAsync(string? requestId, CancellationToken cancellationToken)
  {
    if (requestId is null) return null;
    var started = Stopwatch.GetTimestamp();
    do
    {
      lock (_timingGate)
        if (_timings.TryGetValue(requestId, out var timing)) return timing;
      await Task.Delay(25, cancellationToken);
    } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(600));
    return null;
  }

  private void CaptureTiming(string? line)
  {
    if (line is null || !line.StartsWith("request id=", StringComparison.Ordinal)) return;
    var match = TimingLine().Match(line);
    if (!match.Success || !int.TryParse(match.Groups[2].Value, out var reused)
      || !int.TryParse(match.Groups[3].Value, out var prefilled) || !int.TryParse(match.Groups[4].Value, out var generated)
      || !double.TryParse(match.Groups[5].Value, CultureInfo.InvariantCulture, out var prefill)
      || !double.TryParse(match.Groups[6].Value, CultureInfo.InvariantCulture, out var decode)
      || prefill is < 0 or > 3600 || decode is < 0 or > 3600) return;
    var id = match.Groups[1].Value;
    lock (_timingGate)
    {
      if (_timings.TryAdd(id, new(prefilled, reused, generated, (long)(prefill * 1e9), (long)(decode * 1e9))))
        _timingOrder.Enqueue(id);
      if (_timingOrder.Count > 64) _timings.Remove(_timingOrder.Dequeue());
    }
  }

  [GeneratedRegex(@"^request id=(chatcmpl-[0-9a-f]+) reuse=\w+ reused=(\d+) prefilled=(\d+) generated=(\d+) prefill_s=(\d+(?:\.\d+)?) decode_s=(\d+(?:\.\d+)?)\s*$",
    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
  private static partial Regex TimingLine();

  public override async Task StopAsync(CancellationToken cancellationToken)
  {
    await base.StopAsync(cancellationToken);
    await StopWorkerAsync(cancellationToken);
  }

  public override void Dispose()
  {
    base.Dispose();
    Interlocked.Exchange(ref _processJob, null)?.Dispose();
  }

  private async Task StopWorkerAsync(CancellationToken cancellationToken)
  {
    await _lifecycle.WaitAsync(cancellationToken);
    try { await StopServerAsync(); }
    finally { _lifecycle.Release(); }
  }

  private async Task StopServerAsync()
  {
    if (_server is { } server)
    {
      await StopProcessAsync(server.Process);
      server.Process.Dispose();
      _server = null;
    }
    _loaded = false;
  }

  private static async Task StopProcessAsync(Process process)
  {
    if (process.HasExited) return;
    try { process.Kill(entireProcessTree: true); }
    catch (InvalidOperationException) when (process.HasExited) { }
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await process.WaitForExitAsync(deadline.Token);
  }

  private static bool ValidFile(string? path) => path is not null && Path.IsPathFullyQualified(path) && File.Exists(path);

  private static OllamaProviderException Error(string code, string message, int status, Exception? failure = null) =>
    new($"seppia-{code}", message, message, status, true, failure);
}
