using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using AgenticRouter.Api.Execution;
using Microsoft.Playwright;

namespace AgenticRouter.Api.Browser;

public sealed record BrowserPointer(float X, float Y, long Sequence);
public sealed record BrowserDisplayFrame(byte[]? Image, BrowserPointer? Pointer);

public sealed partial class AgentBrowserService
{
  public void ValidateDisplaySession(string id, string owner) => _ = Require(id, owner);

  public async Task<AgentBrowserView> ResizeAsync(string id, string owner, int width, int height, CancellationToken token)
  {
    if (width is < 1 or > 4096 || height is < 1 or > 4096)
      throw Failure("browser-viewport-invalid", "Browser viewport dimensions must be between 1 and 4096 pixels.");
    var session = Require(id, owner);
    await session.Gate.WaitAsync(token);
    try
    {
      _ = Require(id, owner);
      if (session.Page!.ViewportSize is { } current && current.Width == width && current.Height == height)
        return session.View!;
      await session.Page.SetViewportSizeAsync(width, height).WaitAsync(token);
      return await ObserveAsync(session, token);
    }
    catch (PlaywrightException exception)
    { throw new LocalActionException("browser-resize-failed", "The browser viewport could not be resized. Refresh the view.", exception); }
    finally { session.Gate.Release(); }
  }

  public async IAsyncEnumerable<BrowserDisplayFrame> StreamDisplayAsync(string id, string owner,
    [EnumeratorCancellation] CancellationToken cancellationToken)
  {
    var session = Require(id, owner);
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var previous = Interlocked.Exchange(ref session.DisplayCancellation, lifetime);
    // An earlier connection may have completed between exchanging and cancelling it.
    try { previous?.Cancel(); }
    catch (ObjectDisposedException) { }
    var acquired = false;
    ICDPSession? display = null;
    EventHandler<JsonElement?>? onFrame = null;
    Action? onPointer = null;
    var updates = Channel.CreateBounded<BrowserDisplayFrame>(new BoundedChannelOptions(1)
    { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });
    try
    {
      await session.DisplayGate.WaitAsync(lifetime.Token);
      acquired = true;
      await session.Gate.WaitAsync(lifetime.Token);
      try
      {
        _ = Require(id, owner);
        if (session.Page?.Url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) == true)
          throw Failure("browser-url-invalid", "Browser file navigation does not grant filesystem access.");
        display = await session.Context.NewCDPSessionAsync(session.Page!);
      }
      catch (PlaywrightException exception)
      { throw new LocalActionException("browser-display-unavailable", "The live page view could not start. Use Refresh view.", exception); }
      finally { session.Gate.Release(); }

      var connection = display;
      onFrame = (_, payload) =>
      {
        if (payload is not { } frame) return;
        // ACK at receipt, regardless of a slow viewer. Only the newest pending
        // frame is retained; this never builds an image backlog or writes files.
        _ = AcknowledgeFrameAsync(connection, frame.GetProperty("sessionId").GetInt32());
        updates.Writer.TryWrite(new(Convert.FromBase64String(frame.GetProperty("data").GetString()!), session.Pointer));
      };
      onPointer = () => updates.Writer.TryWrite(new(null, session.Pointer));
      display.Event("Page.screencastFrame").OnEvent += onFrame;
      session.PointerChanged += onPointer;
      display.Close += (_, _) => updates.Writer.TryComplete();
      await StartDisplayAsync(display, lifetime.Token);
      // Chromium may emit no screencast frame until a blank/static page paints.
      // Prime this connection once; subsequent frames are pushed by Chromium.
      yield return new(await ScreenshotAsync(id, owner, lifetime.Token), session.Pointer);
      await foreach (var update in updates.Reader.ReadAllAsync(lifetime.Token)) yield return update;
    }
    finally
    {
      if (onPointer is not null) session.PointerChanged -= onPointer;
      if (display is not null)
      {
        if (onFrame is not null) display.Event("Page.screencastFrame").OnEvent -= onFrame;
        try
        {
          await display.SendAsync("Page.stopScreencast").WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
        { logger.LogDebug(exception, "The live browser display ended while its page closed."); }
        finally
        {
          try { await display.DetachAsync(); }
          catch (PlaywrightException exception) { logger.LogDebug(exception, "The browser display session was already detached."); }
        }
      }
      Interlocked.CompareExchange(ref session.DisplayCancellation, null, lifetime);
      if (acquired) session.DisplayGate.Release();
    }
  }

  private async Task StartDisplayAsync(ICDPSession display, CancellationToken token)
  {
    try
    {
      await display.SendAsync("Page.startScreencast", new Dictionary<string, object>
      { ["format"] = "jpeg", ["quality"] = 75, ["everyNthFrame"] = 2 })
        .WaitAsync(TimeSpan.FromSeconds(5), token);
    }
    catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
    { throw new LocalActionException("browser-display-unavailable", "The live page view could not start. Use Refresh view.", exception); }
  }

  private async Task AcknowledgeFrameAsync(ICDPSession display, int frame)
  {
    try { await display.SendAsync("Page.screencastFrameAck", new Dictionary<string, object> { ["sessionId"] = frame }); }
    catch (PlaywrightException exception) { logger.LogDebug(exception, "A frame acknowledgement ended with the browser display."); }
  }
}
