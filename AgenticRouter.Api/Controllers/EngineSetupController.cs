using System.Net;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Setup;
using Microsoft.AspNetCore.Mvc;

namespace AgenticRouter.Api.Controllers;

[ApiController]
[Route("api/setup/engines/{provider}")]
public sealed class EngineSetupController(EngineSetupService setup) : ControllerBase
{
  [HttpGet("executables")]
  public IActionResult Find(string provider)
  {
    if (!OnLocalHost()) return StatusCode(403);
    if (!EngineExecutables.Supported(provider)) return NotFound();
    return Ok(setup.Find(provider));
  }

  [HttpPost("verify")]
  public Task<IActionResult> Verify(string provider, ExecutableRequest request, CancellationToken cancellationToken) =>
    RunAsync(provider, () => setup.VerifyAsync(provider, request.Path, cancellationToken));

  [HttpPost("user-path")]
  public Task<IActionResult> AddPath(string provider, ExecutableRequest request, CancellationToken cancellationToken) =>
    RunAsync(provider, () => setup.AddToUserPathAsync(provider, request.Path, request.Confirmed, cancellationToken));

  [HttpPost("test")]
  public Task<IActionResult> Test(string provider, EndpointRequest request, CancellationToken cancellationToken) =>
    RunAsync(provider, () => setup.TestEndpointAsync(provider, request.Url, request.ContextTokens, cancellationToken));

  private bool OnLocalHost() => HttpContext.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)
    && (Request.Host.Host == "localhost" || IPAddress.TryParse(Request.Host.Host, out var host) && IPAddress.IsLoopback(host));

  private async Task<IActionResult> RunAsync<T>(string provider, Func<Task<T>> action)
  {
    if (!OnLocalHost()) return StatusCode(403);
    if (!EngineExecutables.Supported(provider)) return NotFound();
    try { return Ok(await action()); }
    catch (SetupException failure) { return Failure(failure.Code, failure.Message, 400); }
    catch (OllamaProviderException failure) { return Failure(failure.Stage, failure.Message, failure.HttpStatus ?? 502); }
  }

  private ObjectResult Failure(string code, string message, int status) =>
    Problem(statusCode: status, detail: message, extensions: new Dictionary<string, object?> { ["code"] = code });

  public sealed record ExecutableRequest(string? Path, bool Confirmed = false);

  public sealed record EndpointRequest(string? Url, int? ContextTokens);
}
