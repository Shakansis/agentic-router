using System.Diagnostics;
using System.Net;
using AgenticRouter.Api.Recovery;

namespace AgenticRouter.Api.Providers;

public sealed class ManagedSearxng(IConfiguration configuration, SafeModeState safeMode,
  IHttpClientFactory clients, IHostApplicationLifetime lifetime, ILogger<ManagedSearxng> logger) : BackgroundService
{
  public const string Instance = "managed";
  private const string Runtime = ".local/share/agentic-router/searxng/v1";
  private readonly SemaphoreSlim _gate = new(1, 1);
  private Process? _server;
  private string? _url;
  public bool Running => Volatile.Read(ref _url) is not null;
  private static string WindowsMarker => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "AgenticRouter", "searxng", "v1-ubuntu.installed");
  public bool Supported => !safeMode.Enabled && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
    && configuration.GetValue("AgenticRouter:Searxng:ManageRuntime", true);
  public bool Installed => Supported && (OperatingSystem.IsWindows() ? File.Exists(WindowsMarker)
    : File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Runtime, "serve.py")));

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (!Installed) return;
    try { await EndpointAsync(stoppingToken); }
    catch (CapabilityException ex) { logger.LogWarning("SearXNG startup: {Code}. {Message}", ex.Code, ex.Message); }
  }

  public async Task InstallAsync(CancellationToken cancellationToken)
  {
    if (!Supported) throw Failure("unavailable", "Managed SearXNG is unavailable in this environment.");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
    timeout.CancelAfter(TimeSpan.FromMinutes(10));
    await _gate.WaitAsync(timeout.Token);
    try
    {
      using var process = Start("/bin/bash", ["-s"]);
      var script = Resource("install").Replace("__AR_SEARXNG_SERVER__", Resource("serve"), StringComparison.Ordinal);
      var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
      try
      {
        await process.StandardInput.WriteAsync(script.AsMemory(), timeout.Token);
        process.StandardInput.Close();
        await process.WaitForExitAsync(timeout.Token);
        var result = await output;
        if (process.ExitCode != 0)
          throw Failure("setup-failed", result.Contains("AR_SETUP missing-", StringComparison.Ordinal)
            ? "Install Git, flock, Python 3.12+ and python3-venv in Linux, then retry setup."
            : "SearXNG setup failed. Check the Linux runtime and access to GitHub and PyPI, then retry.");
        if (OperatingSystem.IsWindows())
        {
          Directory.CreateDirectory(Path.GetDirectoryName(WindowsMarker)!);
          await File.WriteAllTextAsync(WindowsMarker, "", timeout.Token);
        }
      }
      finally { await StopChildAsync(process); }
    }
    catch (IOException ex) { throw Failure("setup-failed", "Could not provision the local Linux runtime. On Windows, check the Ubuntu WSL distribution.", ex); }
    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested)
    { throw Failure("setup-timeout", "SearXNG installation exceeded ten minutes.", ex); }
    finally { _gate.Release(); }
    await EndpointAsync(cancellationToken);
  }

  public async Task<string> EndpointAsync(CancellationToken cancellationToken)
  {
    if (!Installed) throw Failure("not-installed", "Set up managed SearXNG in Settings → Providers.");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
    timeout.CancelAfter(TimeSpan.FromSeconds(45));
    await _gate.WaitAsync(timeout.Token);
    try
    {
      var activeUrl = Volatile.Read(ref _url);
      if (_server is { HasExited: false } && activeUrl is not null) return activeUrl;
      _server?.Dispose();
      _server = null;
      _url = null;
      var id = Guid.NewGuid().ToString("N");
      var process = Start($"{Runtime}/venv/bin/python", ["-I", "-u", $"{Runtime}/serve.py", id]);
      try
      {
        while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
        {
          if (!line.StartsWith("AR_READY ", StringComparison.Ordinal)
            || !int.TryParse(line.AsSpan(9), out var port) || port is < 1 or > 65535) continue;
          var url = $"http://127.0.0.1:{port}";
          using var client = clients.CreateClient(SearxngClient.ProviderId);
          // WSL loopback forwarding may become available just after the Linux socket binds.
          while (!process.HasExited)
          {
            try
            {
              if (await client.GetStringAsync(url + "/_ar/instance", timeout.Token) != id)
                throw Failure("port-conflict", "The loopback port belongs to another service.");
              _server = process;
              Volatile.Write(ref _url, url);
              process.Exited += (_, _) => Interlocked.CompareExchange(ref _url, null, url);
              process.EnableRaisingEvents = true;
              return url;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null)
            { await Task.Delay(150, timeout.Token); }
          }
          break;
        }
        throw Failure("start-failed", "SearXNG could not start. Check the Linux runtime or run setup again.");
      }
      finally
      {
        if (_server != process) { await StopChildAsync(process); process.Dispose(); }
      }
    }
    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested)
    { throw Failure("start-timeout", "SearXNG did not become ready on loopback in time.", ex); }
    catch (HttpRequestException ex)
    { throw Failure("identity-failed", "Could not verify the managed SearXNG loopback listener.", ex); }
    catch (IOException ex)
    { throw Failure("connection-lost", "The managed SearXNG process closed its startup pipe.", ex); }
    finally { _gate.Release(); }
  }

  public override async Task StopAsync(CancellationToken cancellationToken)
  {
    await base.StopAsync(cancellationToken);
    await _gate.WaitAsync(cancellationToken);
    try
    {
      if (_server is null) return;
      await StopChildAsync(_server);
      _server.Dispose();
      _server = null;
      _url = null;
    }
    finally { _gate.Release(); }
  }

  private static async Task StopChildAsync(Process process)
  {
    try { process.StandardInput.Close(); }
    catch (IOException) when (process.HasExited) { }
    if (process.HasExited) return;
    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    try { await process.WaitForExitAsync(wait.Token); }
    catch (OperationCanceledException) { if (!process.HasExited) process.Kill(true); }
  }

  private static Process Start(string command, string[] arguments)
  {
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var info = new ProcessStartInfo
    {
      FileName = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "wsl.exe")
        : Path.IsPathRooted(command) ? command : Path.Combine(home, command),
      WorkingDirectory = home,
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardInputEncoding = new System.Text.UTF8Encoding(false)
    };
    if (OperatingSystem.IsWindows())
      foreach (var part in new[] { "--distribution", "Ubuntu", "--cd", "~", "--exec", command }) info.ArgumentList.Add(part);
    foreach (var part in arguments) info.ArgumentList.Add(part);
    try
    {
      var process = Process.Start(info)!;
      // Upstream diagnostics may contain search terms. Drain without persisting them.
      process.BeginErrorReadLine();
      return process;
    }
    catch (System.ComponentModel.Win32Exception ex)
    { throw Failure("runtime-missing", "Could not launch Linux. On Windows, install the Ubuntu WSL distribution.", ex); }
  }

  private static string Resource(string name)
  {
    using var stream = typeof(ManagedSearxng).Assembly.GetManifestResourceStream("searxng." + name)!;
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd().ReplaceLineEndings("\n");
  }

  private static CapabilityException Failure(string code, string message, Exception? cause = null) =>
    new("searxng-" + code, "web-search", message, message, SearxngClient.ProviderId, null, (int)HttpStatusCode.ServiceUnavailable, false, cause);
}
