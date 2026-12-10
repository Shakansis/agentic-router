using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Playwright;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class WindowsPythonAliasEndToEndTests : ChatEndToEndTestBase<WindowsPythonAliasEndToEndTests>
{
  [TestMethod]
  [Timeout(60_000, CooperativeCancellation = true)]
  public async Task StoreShortcutIsRejectedAndTheHostAllowsTheRecommendedPythonToRun()
  {
    if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Requires the Windows App Installer shortcut.");
    var cancellationToken = TestContext.CancellationToken;
    var alias = await ProbeAsync("python3", cancellationToken);
    if (alias is not { ExitCode: 9009 } || !alias.Value.Error.Contains("Microsoft Store", StringComparison.OrdinalIgnoreCase)
      || await ProbeAsync("python", cancellationToken) is not { ExitCode: 0 })
      Assert.Inconclusive("Requires python3 to resolve to the Microsoft Store shortcut.");

    await File.WriteAllTextAsync(Path.Combine(_environment.WorkspaceDirectory, "alias-recovery.py"),
      "print('PYTHON_FALLBACK_OK')\n", TestContext.CancellationToken);
    await Page.GotoAsync("/");
    await Page.Locator("#model-selector").SelectOptionAsync("qwen3-coder:30b");
    await SetExecuteModeAsync("ask");
    await StartMessageAsync("Run alias-recovery.py and recover after the Windows Python shortcut.");

    await Expect(Page.Locator("[data-event-type='action.validation-error']")).ToContainTextAsync("Retry with 'python'");
    var approval = Page.Locator(".action-approval").Last;
    await Expect(approval.GetByRole(AriaRole.Textbox, new() { Name = "Edit run_process command" }))
      .ToHaveValueAsync("python alias-recovery.py");
    await approval.GetByRole(AriaRole.Button, new() { Name = "Approve", Exact = true }).ClickAsync();
    await Expect(Page.Locator("[data-event-type='response.completed']")).ToHaveCountAsync(1);
    var results = _environment.FakeOllama.Requests.SelectMany(request => request.Messages)
      .Where(message => message.ToolName == "run_process").Select(message => message.Content).ToArray();
    Assert.IsTrue(results.Any(result => result.Contains("PROCESS_EXECUTABLE_UNAVAILABLE", StringComparison.Ordinal)));
    Assert.IsTrue(results.Any(result => result.Contains("PYTHON_FALLBACK_OK", StringComparison.Ordinal)));
  }

  private static async Task<(int ExitCode, string Error)?> ProbeAsync(string command, CancellationToken cancellationToken)
  {
    try
    {
      using var probe = Process.Start(new ProcessStartInfo(command, "--version")
      {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
      });
      if (probe is null) return null;
      await probe.WaitForExitAsync(cancellationToken);
      return (probe.ExitCode, await probe.StandardError.ReadToEndAsync(cancellationToken));
    }
    catch (Win32Exception) { return null; }
  }
}
