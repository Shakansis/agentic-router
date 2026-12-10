using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;

namespace AgenticRouter.Api.Runtime;

internal sealed class ManagedRuntimePortException(string message, Exception? inner = null) : Exception(message, inner);

internal static class ManagedRuntimePort
{
  private static readonly TimeSpan HandoffTimeout = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan HandoffInterval = TimeSpan.FromMilliseconds(150);

  internal static bool HasListener(int port) => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
    .Any(listener => listener.Port == port && (listener.Address.Equals(IPAddress.Loopback)
      || listener.Address.Equals(IPAddress.Any)));

  internal static async Task ReclaimAsync(int port, string runtime, ILogger logger, CancellationToken cancellationToken)
  {
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(HandoffTimeout);
    try
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!HasListener(port)) return;
      if (!OperatingSystem.IsWindows() || !WindowsTcpOwner.TryGetOwnerProcessId(port, out var pid)
        || pid == Environment.ProcessId)
        throw new ManagedRuntimePortException($"Managed {runtime} port {port} is occupied and has no verified replaceable listener.");

      using var process = OpenProcess(pid);
      if (process is not null && !process.HasExited)
      {
        if (!WindowsTcpOwner.TryGetOwnerProcessId(port, out var owner) || owner != process.Id)
        {
          if (!HasListener(port)) return;
          throw new ManagedRuntimePortException($"The listener on managed {runtime} port {port} changed during reclamation.");
        }

        deadline.Token.ThrowIfCancellationRequested();
        logger.LogInformation("Stopping listener PID {ProcessId} on managed {Runtime} port {Port}.", pid, runtime, port);
        try { process.Kill(); }
        catch (InvalidOperationException) when (process.HasExited) { }
        await process.WaitForExitAsync(deadline.Token);
      }

      // Allow Windows to release the socket after the listener exits.
      do { await Task.Delay(HandoffInterval, deadline.Token); } while (HasListener(port));
    }
    catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
    {
      throw new ManagedRuntimePortException($"Managed {runtime} port {port} did not become available within {HandoffTimeout.TotalSeconds:0} seconds.", failure);
    }
    catch (Exception failure) when (failure is Win32Exception or InvalidOperationException)
    {
      throw new ManagedRuntimePortException($"Could not reclaim managed {runtime} port {port}.", failure);
    }
  }

  private static Process? OpenProcess(int pid)
  {
    try { return Process.GetProcessById(pid); }
    catch (ArgumentException) { return null; }
  }
}
