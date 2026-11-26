using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Platform;
using AgenticRouter.Api.WorkspaceProfiles;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AgenticRouter.Api.Controllers;

public sealed class ExecutionWorkspaceFilter(
  IExecutionSessionStore sessions,
  IWorkspaceProfileService profiles,
  IWorkspaceExecutionContextAccessor context) : IAsyncActionFilter
{
  public async Task OnActionExecutionAsync(ActionExecutingContext action, ActionExecutionDelegate next)
  {
    var sessionId = action.RouteData.Values["executionSessionId"] as string;
    if (action.ActionArguments.TryGetValue("request", out var request))
      sessionId = request switch
      {
        ApprovalDecisionRequest decision => decision.ExecutionSessionId,
        ApprovalRevisionRequest revision => revision.ExecutionSessionId,
        _ => sessionId
      };
    if (sessionId is null || sessions.Get(sessionId) is not { } session)
    {
      if (request is ApprovalDecisionRequest { RememberForWorkspace: true })
      {
        action.Result = new NotFoundObjectResult(new { code = "execution-session-unavailable", message = "The execution session is unavailable." });
        return;
      }
      // Chat approvals use the turn ID. The coordinator verifies the pending action and its owner.
      await next();
      return;
    }
    var profile = await profiles.ResolveTargetAsync(session.WorkspaceId, action.HttpContext.RequestAborted);
    if (!string.Equals(Path.GetFullPath(profile.Path), session.WorkspacePath, FileSystemPathSemantics.Comparison)
      || (action.ActionArguments.TryGetValue("workspaceId", out var supplied) && supplied is string id && id != profile.Id))
    {
      action.Result = new ConflictObjectResult(new { code = "workspace-mismatch", message = "The execution workspace has changed." });
      return;
    }
    using var workspace = context.Push(profile);
    await next();
  }
}

public sealed class WorkspaceRequestExceptionFilter : IExceptionFilter
{
  public void OnException(ExceptionContext context)
  {
    if (context.Exception is not WorkspaceProfileException error) return;
    context.Result = new ObjectResult(new { code = error.Code, stage = error.Stage, message = error.Message, retryable = error.Retryable })
    {
      StatusCode = error.Code switch
      {
        "workspace-profile-unavailable" => StatusCodes.Status404NotFound,
        "duplicate-session-id" or "workspace-mismatch" => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status400BadRequest
      }
    };
  }
}
