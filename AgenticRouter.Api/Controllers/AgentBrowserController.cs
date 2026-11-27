using System.Text.Json;
using System.Net.WebSockets;
using AgenticRouter.Api.Browser;
using AgenticRouter.Api.Execution;
using Microsoft.AspNetCore.Mvc;

namespace AgenticRouter.Api.Controllers;

public sealed record BrowserOwnerRequest(string BrowserSessionId);
public sealed record BrowserViewportRequest(string BrowserSessionId, int Width, int Height);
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
  [HttpPut("{id}/viewport")]
  public async Task<ActionResult<AgentBrowserView>> Resize(string id, BrowserViewportRequest request, CancellationToken token)
  {
    try { return Ok(await browser.ResizeAsync(id, request.BrowserSessionId, request.Width, request.Height, token)); }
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
  [AcceptVerbs("GET", "CONNECT", Route = "{id}/display")]
  public async Task<IActionResult> Display(string id, string browserSessionId, CancellationToken token)
  {
    if (!HttpContext.WebSockets.IsWebSocketRequest) return BadRequest(new { code = "browser-display-upgrade-required" });
    // Preserve the same-origin browser API boundary for the WebSocket upgrade.
    var origin = Request.Headers.Origin.ToString();
    if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
      || !string.Equals(uri.GetLeftPart(UriPartial.Authority), $"{Request.Scheme}://{Request.Host}", StringComparison.OrdinalIgnoreCase)))
      return StatusCode(403, new { code = "browser-display-origin-invalid" });
    try { browser.ValidateDisplaySession(id, browserSessionId); }
    catch (LocalActionException exception) { return Failure(exception); }
    using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
    var disconnected = WaitForDisplayDisconnectAsync(socket, lifetime);
    try
    {
      await foreach (var update in browser.StreamDisplayAsync(id, browserSessionId, lifetime.Token))
      {
        var pointer = JsonSerializer.SerializeToUtf8Bytes(new { type = "pointer", pointer = update.Pointer }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await socket.SendAsync(new ArraySegment<byte>(pointer), WebSocketMessageType.Text, true, lifetime.Token).WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
        if (update.Image is not null)
          await socket.SendAsync(new ArraySegment<byte>(update.Image), WebSocketMessageType.Binary, true, lifetime.Token).WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
      }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException exception) { logger.LogDebug(exception, "The browser display viewer disconnected."); }
    catch (TimeoutException exception) { logger.LogWarning(exception, "The browser display viewer stopped receiving frames."); }
    catch (LocalActionException exception)
    {
      logger.LogWarning(exception, "The live browser display failed: {Code}.", exception.Stage);
      if (socket.State == WebSocketState.Open)
      {
        try
        {
          var error = JsonSerializer.SerializeToUtf8Bytes(new { type = "error", code = exception.Stage, message = exception.Message });
          await socket.SendAsync(new ArraySegment<byte>(error), WebSocketMessageType.Text, true, lifetime.Token).WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
        }
        catch (Exception closed) when (closed is WebSocketException or OperationCanceledException or TimeoutException)
        { logger.LogDebug(closed, "The browser display closed before its error could be delivered."); }
      }
    }
    finally
    {
      lifetime.Cancel();
      socket.Abort();
      await disconnected;
    }
    return new EmptyResult();
  }

  private static async Task WaitForDisplayDisconnectAsync(WebSocket socket, CancellationTokenSource lifetime)
  {
    try
    {
      var buffer = new byte[1];
      // This connection only delivers display state. Inputs retain the existing
      // validated action API; no input command is accepted through the socket.
      while ((await socket.ReceiveAsync(new ArraySegment<byte>(buffer), lifetime.Token)).MessageType != WebSocketMessageType.Close) { }
    }
    catch (Exception exception) when (exception is WebSocketException or OperationCanceledException) { }
    finally { await lifetime.CancelAsync(); }
  }
  private ObjectResult Failure(LocalActionException exception)
  {
    logger.LogWarning(exception, "Agent Browser request failed: {Code}.", exception.Stage);
    return StatusCode(exception.Stage == "browser-session-unavailable" ? 404 : 409,
      new { code = exception.Stage, message = exception.Message, recoverable = true, traceId = HttpContext.TraceIdentifier });
  }
}
