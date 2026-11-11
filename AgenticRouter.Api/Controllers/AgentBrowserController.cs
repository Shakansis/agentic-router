using System.Text.Json;
using AgenticRouter.Api.Browser;
using AgenticRouter.Api.Execution;
using Microsoft.AspNetCore.Mvc;

namespace AgenticRouter.Api.Controllers;

public sealed record BrowserOwnerRequest(string BrowserSessionId);
public sealed record BrowserUserActionRequest(string BrowserSessionId, JsonElement Command);

[ApiController]
[Route("api/agent-browser")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AgentBrowserController(AgentBrowserService browser, ILogger<AgentBrowserController> logger) : ControllerBase
{
  [HttpPost]
  public async Task<ActionResult<AgentBrowserView>> Open(BrowserOwnerRequest request, CancellationToken token)
  {
    try { return Ok(await browser.OpenAsync(request.BrowserSessionId, token)); }
    catch (LocalActionException exception) { return Failure(exception); }
  }
  [HttpGet("{id}")]
  public async Task<ActionResult<AgentBrowserView>> Read(string id, string browserSessionId, CancellationToken token)
  {
    try { return Ok(await browser.ReadAsync(id, browserSessionId, token)); }
    catch (LocalActionException exception) { return Failure(exception); }
  }
  [HttpPost("{id}/actions")]
  public async Task<ActionResult<BrowserActionResult>> Act(string id, BrowserUserActionRequest request, CancellationToken token)
  {
    try
    {
      var plan = await browser.PrepareAsync(id, request.BrowserSessionId, request.Command, token);
      return Ok(await browser.ExecuteAsync(id, request.BrowserSessionId, plan.Command, token));
    }
    catch (LocalActionException exception) { return Failure(exception); }
  }
  [HttpGet("{id}/screenshot")]
  public async Task<IActionResult> Screenshot(string id, string browserSessionId, CancellationToken token)
  {
    Response.Headers.CacheControl = "no-store";
    try { return File(await browser.ScreenshotAsync(id, browserSessionId, token), "image/jpeg"); }
    catch (LocalActionException exception) { return Failure(exception); }
  }
  [HttpDelete("{id}")]
  public async Task<IActionResult> Close(string id, string browserSessionId, CancellationToken token)
  {
    try { await browser.CloseAsync(id, browserSessionId, token); return NoContent(); }
    catch (LocalActionException exception) { return Failure(exception); }
  }
  private ObjectResult Failure(LocalActionException exception)
  {
    logger.LogWarning(exception, "Agent Browser request failed: {Code}.", exception.Stage);
    return StatusCode(exception.Stage == "browser-session-unavailable" ? 404 : 409,
      new { code = exception.Stage, message = exception.Message, recoverable = true, traceId = HttpContext.TraceIdentifier });
  }
}
