namespace AgenticRouter.Api.Configuration;

public sealed record SeppiaManagedSettings(
  string Executable = "", string Model = "", string Drafter = "", string Vision = "",
  int ContextTokens = 131072, int GpuIndex = 0, int MinimumVramMib = 0,
  string? EngineVersion = null, int IdleTimeoutSeconds = 900);

internal static class EngineConnectionSettings
{
  internal static bool TryParseEndpoint(string? value, out Uri endpoint)
  {
    if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
      && uri.Host.Length != 0 && uri.AbsolutePath == "/" && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "")
    {
      endpoint = uri;
      return true;
    }
    endpoint = null!;
    return false;
  }

  internal static bool IsAbsolutePath(string? path) =>
    !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.Contains('\0');
}
