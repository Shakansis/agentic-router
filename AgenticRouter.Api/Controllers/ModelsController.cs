using System.Diagnostics;
using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Models;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Providers.Ollama;
using AgenticRouter.Api.Runtime;
using AgenticRouter.Api.Usage;
using Microsoft.AspNetCore.Mvc;

namespace AgenticRouter.Api.Controllers;

[ApiController]
[Route("api/models")]
public sealed class ModelsController : ControllerBase
{
  private readonly ISettingsStore _settingsStore;
  private readonly IOllamaClient _ollamaClient;
  private readonly IModelDiagnosticService _diagnostics;
  private readonly IToolProtocolConformanceService _toolConformance;
  private readonly ILogger<ModelsController> _logger;

  public ModelsController(
    ISettingsStore settingsStore,
    IOllamaClient ollamaClient,
    IModelDiagnosticService diagnostics,
    IToolProtocolConformanceService toolConformance,
    ILogger<ModelsController> logger
  )
  {
    _settingsStore = settingsStore;
    _ollamaClient = ollamaClient;
    _diagnostics = diagnostics;
    _toolConformance = toolConformance;
    _logger = logger;
  }

  [HttpGet]
  public async Task<ActionResult<ModelsResponse>> Get(
    CancellationToken cancellationToken
  )
  {
    try
    {
      var settings = await _settingsStore.GetAsync(
        cancellationToken
      );
      var models = await _ollamaClient.GetModelsAsync(
        new Uri(
          settings.OllamaUrl,
          UriKind.Absolute
        ),
        cancellationToken
      );

      return Ok(
        new ModelsResponse(
          "provider-registry",
          true,
          models,
          null
        )
      );
    }
    catch (OllamaProviderException exception)
    {
      _logger.LogWarning(
        "Model discovery unavailable at {Stage}: {Message}",
        exception.Stage,
        exception.Message
      );
      _logger.LogDebug(exception, "Model discovery failure cause.");
      var error = new ProviderError(
        exception.Stage,
        exception.Message,
        exception.TechnicalMessage,
        HttpContext.TraceIdentifier,
        exception is RoutedProviderException routed
          ? routed.Provider
          : ModelProviderIds.OllamaLocal,
        exception is RoutedProviderException routedModel
          ? routedModel.Model
          : null,
        null,
        exception.HttpStatus,
        exception.Recoverable
      );

      return Ok(
        new ModelsResponse(
          "ollama",
          false,
          [],
          error
        )
      );
    }
  }

  [HttpGet("diagnostics")]
  public async Task<ActionResult<ModelDiagnosticsResponse>> GetDiagnostics(
    CancellationToken cancellationToken
  )
  {
    return Ok(
      await _diagnostics.GetAsync(
        cancellationToken
      )
    );
  }

  [HttpPost("test")]
  [HttpPost("test/stream")]
  public async Task<ActionResult<ModelTestResult>> Test(
    [FromBody] ModelTestRequest request,
    [FromServices] ISettingsValidator validator,
    CancellationToken cancellationToken
  )
  {
    if (request.Settings is { } draft)
    {
      var errors = validator.Validate(draft);
      if (errors.Count > 0) return BadRequest(new ValidationErrorsResponse("The selected settings are invalid.", errors));
    }
    if (!InferenceProfileDefaults.Names.Contains(request.Profile, StringComparer.Ordinal))
      return BadRequest(new ValidationErrorsResponse("Select a valid inference profile.",
        new Dictionary<string, string[]> { ["profile"] = ["Unknown inference profile."] }));
    if (Request.Path.Value?.EndsWith("/stream", StringComparison.Ordinal) == true)
    {
      Response.ContentType = "text/event-stream";
      Response.Headers.CacheControl = "no-cache";
      var jsonOptions = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
      async Task WriteEventAsync(object value)
      {
        await Response.WriteAsync($"data: {System.Text.Json.JsonSerializer.Serialize(value, jsonOptions)}\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
      }
      var result = await _diagnostics.TestAsync(request, HttpContext.TraceIdentifier, cancellationToken,
        progress => WriteEventAsync(new { type = "progress", progress }));
      await WriteEventAsync(new { type = "result", result });
      return new EmptyResult();
    }
    return Ok(
      await _diagnostics.TestAsync(
        request,
        HttpContext.TraceIdentifier,
        cancellationToken
      )
    );
  }

  [HttpPost("test/web-search")]
  public async Task<IActionResult> TestWebSearch(ModelWebSearchTestRequest request,
    [FromServices] ModelWebSearchTest test, [FromServices] ISettingsValidator validator, CancellationToken cancellationToken)
  {
    var errors = validator.Validate(request.Settings);
    if (errors.Count > 0) return BadRequest(new ValidationErrorsResponse("Revise as configurações em edição.", errors));
    try { return Ok(await test.RunAsync(request, HttpContext.TraceIdentifier, cancellationToken)); }
    catch (CapabilityException ex)
    { return StatusCode(ex.HttpStatus ?? 400, new { code = ex.Code, message = ex.Message, traceId = HttpContext.TraceIdentifier }); }
    catch (OllamaProviderException ex)
    { return StatusCode(ex.HttpStatus ?? 502, new { code = "model-test-provider-error", message = ex.Message, traceId = HttpContext.TraceIdentifier }); }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    { return StatusCode(504, new { code = "model-test-timeout", message = "O teste excedeu o tempo configurado.", traceId = HttpContext.TraceIdentifier }); }
  }

  [HttpPost("conformance")]
  public async Task<IActionResult> Conformance(
    [FromBody] ModelConformanceBenchmarkRequest request,
    CancellationToken cancellationToken
  )
  {
    if (string.IsNullOrWhiteSpace(
      request.Model
    ))
    {
      return BadRequest(
        new ValidationErrorsResponse(
          "The protocol conformance probe could not start.",
          new Dictionary<string, string[]>
          {
            ["model"] =
            [
              "A model must be selected."
            ]
          }
        )
      );
    }

    if (!CoordinationConformanceProfiles.IsKnown(
      request.Profile
    ))
    {
      return BadRequest(
        new ValidationErrorsResponse(
          "The protocol conformance probe could not start.",
          new Dictionary<string, string[]>
          {
            ["profile"] =
            [
              "Profile must be native-strict, native-adaptive, structured-action, or guidance-only."
            ]
          }
        )
      );
    }

    var settings = await _settingsStore.GetAsync(
      cancellationToken
    );
    var baseUri = new Uri(
      settings.OllamaUrl,
      UriKind.Absolute
    );
    var reference = ProviderModelReference.Parse(
      request.Model
    );

    if (
      !reference.IsLocal
      && !request.ExternalProviderPermissionGranted
    )
    {
      return BadRequest(
        new ValidationErrorsResponse(
          "The cloud protocol conformance probe requires explicit permission.",
          new Dictionary<string, string[]>
          {
            ["externalProviderPermissionGranted"] =
            [
              "Confirm that this conformance probe may make real provider calls and consume quota."
            ]
          }
        )
      );
    }
    IReadOnlyList<InstalledModel> installed;

    try
    {
      installed = await _ollamaClient.GetModelsAsync(
        baseUri,
        cancellationToken
      );
    }
    catch (OllamaProviderException exception)
    {
      return StatusCode(
        StatusCodes.Status503ServiceUnavailable,
        new ProviderError(
          exception.Stage,
          exception.Message,
          exception.TechnicalMessage,
          HttpContext.TraceIdentifier,
          "ollama",
          request.Model,
          null,
          exception.HttpStatus,
          exception.Recoverable
        )
      );
    }

    var selected = installed.FirstOrDefault(
      model => string.Equals(
        model.Name,
        request.Model,
        StringComparison.OrdinalIgnoreCase
      )
    );

    if (selected is null)
    {
      return BadRequest(
        new ValidationErrorsResponse(
          "The protocol conformance probe could not start.",
          new Dictionary<string, string[]>
          {
            ["model"] =
            [
              $"Model '{request.Model}' is unavailable in the configured provider registry."
            ]
          }
        )
      );
    }

    var stopwatch = Stopwatch.StartNew();
    var result = await _toolConformance.VerifyPathAsync(
      baseUri,
      selected.Name,
      selected.Digest,
      request.Profile,
      new ProviderCallContext(
        null,
        null,
        HttpContext.TraceIdentifier,
        null,
        UsageModelRoles.Benchmark,
        "tool-protocol-conformance",
        selected.Digest
      ),
      cancellationToken
    );

    return Ok(
      new ModelConformanceBenchmarkResult(
        result.Passed,
        result.Model,
        result.Digest,
        result.OllamaVersion,
        stopwatch.ElapsedMilliseconds,
        result.Failure,
        result.Profile,
        result.Status,
        result.Provider,
        result.AdapterVersion,
        result.ProbeVersion,
        result.Identity
      )
    );
  }
}
