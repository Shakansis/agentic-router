using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Providers;

namespace AgenticRouter.Api.Setup;

internal static class EngineExecutables
{
  internal static bool Supported(string provider) => provider is ModelProviderIds.Seppia or ModelProviderIds.Strata;

  internal static IReadOnlyList<string> Find(string provider)
  {
    var names = provider == ModelProviderIds.Seppia
      ? OperatingSystem.IsWindows() ? new[] { "seppia.exe" } : ["seppia"]
      : OperatingSystem.IsWindows() ? ["strata.cmd", "strata.exe", "strata.py"] : ["strata", "strata.py"];
    var directories = UserPath.Split(UserPath.Read()).Concat(UserPath.Split(Environment.GetEnvironmentVariable("PATH")));
    return directories.Concat(KnownDirectories(provider))
      .Where(EngineConnectionSettings.IsAbsolutePath)
      .SelectMany(directory => names.Select(name => Path.Combine(directory, name)))
      .Where(File.Exists)
      .Distinct(UserPath.Comparer)
      .Take(24)
      .ToArray();
  }

  internal static bool IsExecutable(string provider, string path)
  {
    if (!EngineConnectionSettings.IsAbsolutePath(path) || !File.Exists(path)) return false;
    var name = Path.GetFileName(path);
    return provider == ModelProviderIds.Seppia
      ? UserPath.Comparer.Equals(name, OperatingSystem.IsWindows() ? "seppia.exe" : "seppia")
      : UserPath.Comparer.Equals(name, "strata.py")
        || (OperatingSystem.IsWindows() ? name.Equals("strata.cmd", StringComparison.OrdinalIgnoreCase)
          || name.Equals("strata.exe", StringComparison.OrdinalIgnoreCase) : name == "strata");
  }

  private static IEnumerable<string> KnownDirectories(string provider)
  {
    if (OperatingSystem.IsWindows())
    {
      var local = Environment.GetEnvironmentVariable("LOCALAPPDATA")
        ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
      if (provider == ModelProviderIds.Strata)
      {
        if (EngineConnectionSettings.IsAbsolutePath(local))
        {
          var terminal = Path.Combine(local, "Strata", "terminal", "current");
          yield return Path.Combine(terminal, "bin");
          yield return terminal;
        }
        yield break;
      }
      if (EngineConnectionSettings.IsAbsolutePath(local))
      {
        yield return Path.Combine(local, "Programs", "Seppia", "bin");
        yield return Path.Combine(local, "Programs", "Seppia");
      }
      var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
      if (EngineConnectionSettings.IsAbsolutePath(programFiles))
      {
        yield return Path.Combine(programFiles, "Seppia", "bin");
        yield return Path.Combine(programFiles, "Seppia");
      }
      foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed))
      {
        var root = Path.Combine(drive.Name, "LLM", "Seppia");
        foreach (var version in SeppiaVersions(root))
        {
          yield return Path.Combine(version, "windows", "bin");
          yield return Path.Combine(version, "bin");
        }
      }
      yield break;
    }

    yield return "/usr/local/bin";
    yield return "/usr/bin";
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    if (!EngineConnectionSettings.IsAbsolutePath(home)) yield break;
    yield return Path.Combine(home, ".local", "bin");
    if (provider == ModelProviderIds.Strata)
    {
      var terminal = Path.Combine(home, ".local", "share", "strata", "terminal", "current");
      yield return Path.Combine(terminal, "bin");
      yield return terminal;
    }
  }

  private static IReadOnlyList<string> SeppiaVersions(string root)
  {
    try
    {
      return Directory.Exists(root) ? Directory.GetDirectories(root, "v*")
        .Where(path => Version.TryParse(Path.GetFileName(path).AsSpan(1), out _))
        .OrderByDescending(path => Version.Parse(Path.GetFileName(path).AsSpan(1))).Take(12).ToArray() : [];
    }
    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { return []; }
  }
}
