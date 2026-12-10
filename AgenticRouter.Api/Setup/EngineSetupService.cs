using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Runtime;

namespace AgenticRouter.Api.Setup;

public sealed partial class EngineSetupService(SeppiaConnection seppia, StrataRuntime strata, ILogger<EngineSetupService> logger)
{
  private readonly SemaphoreSlim _pathUpdate = new(1, 1);

  internal IReadOnlyList<EngineExecutableInfo> Find(string provider) =>
    EngineExecutables.Find(provider).Select(path => Describe(path)).ToArray();

  internal async Task<EngineExecutableInfo> VerifyAsync(string provider, string? path, CancellationToken cancellationToken)
  {
    if (path is null || !EngineExecutables.IsExecutable(provider, path))
      throw new SetupException("engine-executable-invalid", "Select an existing executable or a supported launcher for this engine.");
    var info = provider == ModelProviderIds.Strata ? StrataRuntime.Command(path, "--version") : new ProcessStartInfo(path)
    {
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      ArgumentList = { "--version" }
    };
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(TimeSpan.FromSeconds(10));
    try
    {
      using var process = Process.Start(info) ?? throw new Win32Exception("The version command did not start.");
      var stdout = process.StandardOutput.ReadLineAsync(deadline.Token).AsTask();
      var stderr = process.StandardError.ReadLineAsync(deadline.Token).AsTask();
      try
      {
        await process.WaitForExitAsync(deadline.Token);
        var output = await stdout ?? await stderr ?? "";
        var version = EngineVersion().Match(output);
        if (process.ExitCode != 0 || !version.Success || version.Groups[1].Value != provider)
          throw new SetupException("engine-version-invalid", "The executable did not report the expected engine version.");
        return Describe(path) with { Version = version.Groups[2].Value };
      }
      finally
      {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
      }
    }
    catch (Exception failure) when (failure is IOException or Win32Exception or UnauthorizedAccessException
      || failure is OperationCanceledException && !cancellationToken.IsCancellationRequested)
    {
      logger.LogDebug(failure, "Engine version check failed for {Provider}.", provider);
      throw new SetupException("engine-version-unavailable", "The engine version command could not run or timed out.", failure);
    }
  }

  internal async Task<EngineExecutableInfo> AddToUserPathAsync(string provider, string? path, bool confirmed,
    CancellationToken cancellationToken)
  {
    if (!confirmed)
      throw new SetupException("engine-path-confirmation-required", "Confirm the user PATH change first.");
    var verified = await VerifyAsync(provider, path, cancellationToken);
    var directory = Path.GetDirectoryName(verified.Path)!;
    if (!verified.CanAddToUserPath)
      throw new SetupException("engine-path-unavailable", "This executable's directory cannot be added to the user PATH automatically.");
    await _pathUpdate.WaitAsync(cancellationToken);
    try
    {
      if (!UserPath.Contains(directory)) UserPath.Add(directory);
      if (!UserPath.Contains(directory))
        throw new SetupException("engine-path-unverified", "The addition to the user PATH could not be verified.");
      return verified with { InUserPath = true };
    }
    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.SecurityException)
    {
      logger.LogDebug(failure, "User PATH update failed for {Provider}.", provider);
      throw new SetupException("engine-path-unavailable", "The host could not write the user PATH.", failure);
    }
    finally { _pathUpdate.Release(); }
  }

  internal async Task<IReadOnlyList<EngineEndpointModel>> TestEndpointAsync(string provider, string? url, int? context,
    CancellationToken cancellationToken)
  {
    if (!EngineConnectionSettings.TryParseEndpoint(url, out var endpoint))
      throw new SetupException("engine-endpoint-invalid", "Enter an HTTP or HTTPS server address without /v1.");
    if (context is <= 0)
      throw new SetupException("engine-context-invalid", "Enter a positive fallback context window in tokens.");

    var models = provider == ModelProviderIds.Seppia ? await seppia.ProbeAsync(endpoint, context, cancellationToken)
      : (await strata.DiscoverEndpointAsync(endpoint, cancellationToken)).Select(profile => profile.Model).ToArray();
    return models.Select(model => new EngineEndpointModel(model.Name, model.Capabilities?.ContextTokens,
      model.Capabilities?.ContextLimit?.Source, model.Capabilities?.Vision == true)).ToArray();
  }

  private static EngineExecutableInfo Describe(string path)
  {
    var directory = Path.GetDirectoryName(path)!;
    return new(path, UserPath.Contains(directory), UserPath.CanUpdate && !directory.Contains(Path.PathSeparator)
      && (!OperatingSystem.IsWindows() || !directory.Contains('%'))
      && directory.IndexOfAny(['\r', '\n']) < 0 && Path.GetExtension(path) != ".py", null);
  }

  [GeneratedRegex(@"\A(seppia|strata)\s+v?([0-9]+(?:\.[0-9]+)+(?:[-+][0-9a-zA-Z.-]+)?)\b")]
  private static partial Regex EngineVersion();
}

public sealed record EngineExecutableInfo(string Path, bool InUserPath, bool CanAddToUserPath, string? Version);

public sealed record EngineEndpointModel(string Name, int? ContextTokens, string? ContextSource, bool Vision);
