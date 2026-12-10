using AgenticRouter.Api.Chat;
using AgenticRouter.Api.WorkspaceProfiles;
using Microsoft.AspNetCore.Mvc;

namespace AgenticRouter.Api.Controllers;

[ApiController]
[TypeFilter<WorkspaceRequestExceptionFilter>]
[Route("api/story-editor")]
public sealed class StoryEditorController(StoryEditorService editor, StoryWorkspaceFiles files, StoryRecoveryStore recovery,
  IWorkspaceProfileService profiles, IWorkspaceExecutionContextAccessor context, ILogger<StoryEditorController> logger) : ControllerBase
{
  [HttpGet("recovery/{id:guid}")]
  public async Task<ActionResult<StoryRecoveryCopy>> Recovery(Guid id, CancellationToken token)
  {
    try
    {
      var copy = await recovery.ReadAsync(id, token);
      return copy is null ? NoContent() : Ok(copy);
    }
    catch (StoryEditorException exception) { return Failure(exception); }
  }

  [HttpPut("recovery/{id:guid}")]
  [RequestSizeLimit(16 * 1024 * 1024)]
  public async Task<IActionResult> SaveRecovery(Guid id, StoryRecoverySave request, CancellationToken token)
  {
    try { await recovery.SaveAsync(id, request, token); return NoContent(); }
    catch (StoryEditorException exception) { return Failure(exception); }
  }

  [HttpPost("prose")]
  public IActionResult Prose(StoryEditorPreviewRequest request)
  {
    try { return Ok(editor.Prose(request.Document)); }
    catch (StoryEditorException exception) { return Failure(exception); }
  }

  [HttpPost("review")]
  public async Task<ActionResult<StoryReviewResult>> Review(StoryReviewRequest request, CancellationToken token)
  {
    using var workspace = context.Push(await profiles.ResolveTargetAsync(request.WorkspaceId, token));
    try { return Ok(await editor.ReviewAsync(request, token)); }
    catch (StoryEditorException exception) { return Failure(exception); }
  }

  [HttpGet("files")]
  public async Task<ActionResult<StoryFileList>> Files(string workspaceId, string? directory, CancellationToken token)
  {
    try { return Ok(await files.ListAsync(workspaceId, directory, token)); }
    catch (StoryEditorException exception) { return Failure(exception); }
  }

  [HttpGet("file")]
  public async Task<ActionResult<StoryWorkspaceDocument>> OpenFile(string workspaceId, string path, CancellationToken token)
  {
    try { return Ok(await files.OpenAsync(workspaceId, path, token)); }
    catch (StoryEditorException exception) { return Failure(exception); }
  }

  [HttpPut("file")]
  public async Task<ActionResult<StoryWorkspaceDocument>> SaveFile(StoryWorkspaceSave request, CancellationToken token)
  {
    try { return Ok(await files.SaveAsync(request, token)); }
    catch (StoryEditorException exception) { return Failure(exception); }
  }

  [HttpPost("preview")]
  public ActionResult<StoryEditorPreview> Preview(StoryEditorPreviewRequest request)
  {
    try { return Ok(editor.Preview(request)); }
    catch (StoryEditorException exception) { return Failure(exception); }
  }

  [HttpPost("proposals")]
  public async Task<ActionResult<StoryEditorProposal>> Propose(StoryEditorRequest request, CancellationToken token)
  {
    using var workspace = context.Push(await profiles.ResolveTargetAsync(request.WorkspaceId, token));
    try { return Ok(await editor.ProposeAsync(request, token)); }
    catch (StoryEditorException exception)
    {
      return Failure(exception);
    }
  }

  private ObjectResult Failure(StoryEditorException exception)
  {
    logger.LogWarning(exception, "Story editor request failed: {Code}", exception.Code);
    return StatusCode(exception.StatusCode, new
    {
      message = exception.Message,
      code = exception.Code,
      traceId = HttpContext.TraceIdentifier,
      recoverable = exception.Recoverable
    });
  }
}
