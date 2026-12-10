using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace AgenticRouter.Api.Setup;

internal static class UserPath
{
  internal static StringComparer Comparer => OperatingSystem.IsWindows()
    ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

  internal static bool CanUpdate => OperatingSystem.IsWindows()
    || OperatingSystem.IsLinux() && Path.IsPathFullyQualified(ProfilePath);

  internal static IEnumerable<string> Split(string? path) => (path ?? "").Split(Path.PathSeparator,
    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(entry => Environment.ExpandEnvironmentVariables(entry.Trim('"')));

  internal static string? Read() => OperatingSystem.IsWindows()
    ? Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) : Environment.GetEnvironmentVariable("PATH");

  internal static bool Contains(string directory)
  {
    if (ContainsEntry(Read(), directory)) return true;
    return OperatingSystem.IsLinux() && File.Exists(ProfilePath)
      && File.ReadLines(ProfilePath).Contains(ProfileLine(directory), StringComparer.Ordinal);
  }

  private static bool ContainsEntry(string? path, string directory) =>
    Split(path).Any(entry => Comparer.Equals(Path.TrimEndingDirectorySeparator(entry), Path.TrimEndingDirectorySeparator(directory)));

  internal static void Add(string directory)
  {
    if (OperatingSystem.IsWindows()) AddWindows(directory);
    else if (OperatingSystem.IsLinux()) AddLinux(directory);
    else throw new PlatformNotSupportedException();
  }

  [SupportedOSPlatform("windows")]
  private static void AddWindows(string directory)
  {
    using var key = Registry.CurrentUser.CreateSubKey("Environment", writable: true);
    var value = key.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    if (value is not (null or string)) throw new InvalidDataException("The user PATH is not a string.");
    var path = (string?)value ?? "";
    if (ContainsEntry(path, directory)) return;
    var kind = value is null ? RegistryValueKind.ExpandString : key.GetValueKind("Path");
    var separator = path.Length == 0 || path.EndsWith(';') ? "" : ";";
    key.SetValue("Path", path + separator + directory, kind);
    SendMessageTimeout(new IntPtr(0xffff), 0x001A, IntPtr.Zero, "Environment", 2, 1000, out _);
  }

  private static string ProfilePath => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".profile");

  private static string ProfileLine(string directory) => $"export PATH=\"$PATH\":'{directory.Replace("'", "'\\''")}'";

  private static void AddLinux(string directory)
  {
    // Append to the login profile while preserving its existing bytes.
    using var profile = File.Open(ProfilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
    using var reader = new StreamReader(profile, leaveOpen: true);
    var line = ProfileLine(directory);
    string? existing;
    while ((existing = reader.ReadLine()) is not null)
      if (StringComparer.Ordinal.Equals(existing, line)) return;

    profile.Seek(0, SeekOrigin.End);
    profile.Write(Encoding.UTF8.GetBytes($"\n{line}\n"));
  }

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, string lParam,
    uint flags, uint timeout, out IntPtr result);
}
