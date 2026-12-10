using AgenticRouter.Api.Devices;
using AgenticRouter.Api.Providers.Ollama;

namespace AgenticRouter.Api.Runtime;

// All admission and eviction goes through the same gate. A reservation lasts until
// the response has been consumed, including cancellation and stream disposal.
public sealed class DirectModelResidency(IGpuMemoryMetricsProvider memory, IGpuDiscoveryService devices,
  ILogger<DirectModelResidency> logger)
{
  private readonly SemaphoreSlim _gate = new(1, 1);
  private readonly Dictionary<(Uri Endpoint, string Model), int> _active = [];
  private readonly Dictionary<Uri, ResidentEndpoint> _endpoints = [];

  internal sealed record ResidentEndpoint(
    Uri Endpoint,
    string? Backend,
    int? Index,
    Func<CancellationToken, Task<IReadOnlyList<string>>> List,
    Func<string, CancellationToken, Task> Unload,
    string? DeviceName = null);

  internal async Task ObserveEndpointAsync(ResidentEndpoint owned, CancellationToken cancellationToken)
  {
    await _gate.WaitAsync(cancellationToken);
    try { _endpoints[owned.Endpoint] = owned; }
    finally { _gate.Release(); }
  }

  internal async Task<IAsyncDisposable> ReserveAsync(
    Uri endpoint, string model, ResidentEndpoint? owned, CancellationToken cancellationToken)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      if (owned is not null) _endpoints[endpoint] = owned;
      var key = (endpoint, model);
      _active[key] = _active.GetValueOrDefault(key) + 1;
      return new Reservation(this, key);
    }
    finally { _gate.Release(); }
  }

  internal async Task<bool> ReleaseIdleModelAsync(
    ResidentEndpoint target, string selected, long? requiredBytes,
    HashSet<(Uri, string)> attempted, CancellationToken cancellationToken)
  {
    if ((target.Backend is null || target.Index is null) && target.DeviceName is null) return false;
    await _gate.WaitAsync(cancellationToken);
    try
    {
      var inventory = await devices.DiscoverAsync(cancellationToken);
      var before = memory.GetStatus().Devices;
      var gpuId = MatchDevice(target, inventory);
      var available = FreeBytes(gpuId, before, inventory);
      if (available is null || requiredBytes <= available) return false;

      foreach (var candidate in _endpoints.Values.OrderBy(entry => entry.Endpoint.AbsoluteUri, StringComparer.Ordinal))
      {
        if (MatchDevice(candidate, inventory) != gpuId) continue;
        IReadOnlyList<string> running;
        try { running = await candidate.List(cancellationToken); }
        catch (OllamaProviderException) { continue; }
        foreach (var model in running.Order(StringComparer.Ordinal))
        {
          var key = (candidate.Endpoint, model);
          if ((SameListener(candidate.Endpoint, target.Endpoint) && model == selected)
            || _active.Keys.Any(active => active.Model == model && SameListener(active.Endpoint, candidate.Endpoint))
            || !attempted.Add(key)) continue;

          using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
          deadline.CancelAfter(TimeSpan.FromSeconds(10));
          try
          {
            try { await candidate.Unload(model, deadline.Token); }
            catch (OllamaProviderException failure) when (failure.HttpStatus == 409) { continue; }
            while ((await candidate.List(deadline.Token)).Contains(model, StringComparer.Ordinal))
              await Task.Delay(100, deadline.Token);
            // The backend may release the allocation after reporting it unloaded.
            while (FreeBytes(gpuId, memory.GetStatus().Devices, inventory) is not long free || free <= available)
              await Task.Delay(100, deadline.Token);
            logger.LogInformation("Released idle model {Model} from managed loopback port {Port} under GPU memory pressure.",
              model, candidate.Endpoint.Port);
            return true;
          }
          catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
          {
            throw new OllamaProviderException("model-unload-unverified",
              "The runtime could not verify release of GPU memory after unloading.",
              "The model or its dedicated GPU allocation remained visible after unload.", 409, true);
          }
        }
      }
      return false;
    }
    finally { _gate.Release(); }
  }

  private static bool SameListener(Uri left, Uri right) => left == right
    || (left.IsLoopback && right.IsLoopback && left.Port == right.Port);

  private static string? MatchDevice(ResidentEndpoint endpoint, AgenticRouter.Api.Contracts.DevicesResponse inventory)
  {
    var physical = inventory.Devices.Where(device => device.Available && !device.IsAuto);
    var matches = (endpoint.DeviceName is { } name
      ? physical.Where(device => string.Equals(device.Name, name, StringComparison.OrdinalIgnoreCase))
      : physical.Where(device => endpoint.Backend is not null && endpoint.Index is not null
        && device.Backend == endpoint.Backend && device.BackendIndex == endpoint.Index))
      .DistinctBy(device => device.Id).ToArray();
    return matches.Length == 1 ? matches[0].Id : null;
  }

  private static long? FreeBytes(string? id, IReadOnlyList<AgenticRouter.Api.Contracts.GpuMemoryStatus> samples,
    AgenticRouter.Api.Contracts.DevicesResponse inventory)
  {
    if (id is null) return null;
    var device = samples.FirstOrDefault(sample => sample.Id == id);
    if (device is null && inventory.Devices.FirstOrDefault(item => item.Id == id) is { } physical)
    {
      var matches = samples.Where(sample => string.Equals(sample.Name, physical.Name, StringComparison.OrdinalIgnoreCase)
        && string.Equals(sample.Manufacturer, physical.Manufacturer, StringComparison.OrdinalIgnoreCase)).ToArray();
      if (matches.Length == 1 && inventory.Devices.Where(item => !item.IsAuto && item.Name == physical.Name)
        .Select(item => item.BackendIndex).Distinct().Count() == 1) device = matches[0];
    }
    return device is { Status: "available", TotalDedicatedMemoryBytes: long total, UsedDedicatedMemoryBytes: long used }
      && total >= used ? total - used : null;
  }

  private sealed class Reservation(DirectModelResidency owner, (Uri, string) key) : IAsyncDisposable
  {
    public async ValueTask DisposeAsync()
    {
      await owner._gate.WaitAsync();
      try
      {
        if (--owner._active[key] == 0) owner._active.Remove(key);
      }
      finally { owner._gate.Release(); }
    }
  }
}
