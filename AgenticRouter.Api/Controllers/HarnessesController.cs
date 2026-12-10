using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;
using Microsoft.AspNetCore.Mvc;

namespace AgenticRouter.Api.Controllers;

[ApiController]
[Route("api/harnesses")]
public sealed class HarnessesController : ControllerBase
{
  private readonly IHarnessRegistry _harnesses;
  private readonly ActiveTurnSteering _steering;

  public HarnessesController(IHarnessRegistry harnesses, ActiveTurnSteering steering)
  {
    _harnesses = harnesses;
    _steering = steering;
  }

  [HttpGet]
  public async Task<ActionResult<IReadOnlyList<HarnessStatus>>> Get(
    CancellationToken cancellationToken
  )
  {
    return Ok(await _harnesses.DiscoverAsync(cancellationToken));
  }

  [HttpPost("{harnessId}/steer")]
  public async Task<ActionResult<HarnessSteerResult>> Steer(
    string harnessId,
    [FromBody] HarnessSteerInput input,
    CancellationToken cancellationToken
  )
  {
    if (
      string.IsNullOrWhiteSpace(input.SessionId)
      || string.IsNullOrWhiteSpace(input.Message)
      || string.IsNullOrWhiteSpace(input.MessageId)
    )
    {
      return BadRequest(new ProblemDetails
      {
        Title = "Invalid steering message",
        Detail = "SessionId, message, and messageId are required.",
        Status = StatusCodes.Status400BadRequest
      });
    }
    if (input.Message.Length > 16_384 || input.MessageId.Length > 128)
    {
      return BadRequest(new ProblemDetails
      {
        Title = "Invalid steering message",
        Detail = "Steering messages are limited to 16,384 characters and identifiers to 128 characters.",
        Status = StatusCodes.Status400BadRequest
      });
    }
    var active = _steering.FindBrowserTurn(input.SessionId, harnessId == "active" ? null : harnessId);
    var request = new HarnessSteerRequest(input.SessionId, input.Message.Trim(), input.MessageId);
    try
    {
      if (active is not null) return Ok(await active.Send(request, cancellationToken));
      if (harnessId == "active") throw NativeSteeringTurn.Stale();

      if (!_harnesses.TryGetDefinition(harnessId, out var definition)
        || !_harnesses.TryGetAdapter(harnessId, out var adapter))
      {
        return NotFound(new ProblemDetails
        {
          Title = "Harness not found",
          Detail = $"Harness '{harnessId}' is not registered.",
          Status = StatusCodes.Status404NotFound
        });
      }
      if (!definition.Capabilities.SupportsSteering || adapter is not IAgentHarnessSteeringTransport steering)
      {
        return Conflict(new ProblemDetails
        {
          Title = "Steering is unavailable",
          Detail = $"{definition.DisplayName} has no steerable turn in this session.",
          Status = StatusCodes.Status409Conflict
        });
      }

      return Ok(await steering.SteerTurnAsync(request, cancellationToken));
    }
    catch (HarnessException exception)
    {
      var problem = new ProblemDetails
      {
        Title = "Steering was not accepted",
        Detail = exception.Message,
        Status = StatusCodes.Status409Conflict
      };
      problem.Extensions["code"] = exception.Code;
      problem.Extensions["harnessId"] = exception.HarnessId;
      return Conflict(problem);
    }
  }
}
