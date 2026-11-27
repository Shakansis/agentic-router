using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Providers;
using AgenticRouter.Api.Providers.Cloud;
using AgenticRouter.Api.Providers.Ollama;
using Microsoft.AspNetCore.Mvc;

namespace AgenticRouter.Api.Controllers;

[ApiController]
[Route("api/capabilities")]
public sealed class CapabilitiesController : ControllerBase
{
  private readonly IOllamaClient _providers;
  private readonly ISettingsStore _settingsStore;
  private readonly IToolNameResolver _toolNames;
  private readonly IHostWebSearchService _webSearch;
  private readonly IHarnessRegistry _harnesses;

  public CapabilitiesController(
    IOllamaClient providers,
    ISettingsStore settingsStore,
    IToolNameResolver toolNames,
    IHostWebSearchService webSearch,
    IHarnessRegistry harnesses
  )
  {
    _providers = providers;
    _settingsStore = settingsStore;
    _toolNames = toolNames;
    _webSearch = webSearch;
    _harnesses = harnesses;
  }

  [HttpGet("tool-names")]
  public IActionResult GetToolNames()
  {
    return Ok(
      new ToolNameRegistryView(
        "ordinal-ignore-case",
        true,
        _toolNames.CanonicalTools,
        _toolNames.Aliases,
        _toolNames.Registrations
      )
    );
  }

  [HttpGet("model")]
  public async Task<IActionResult> GetModel(
    [FromQuery] string model,
    [FromQuery] string? interactionMode,
    [FromQuery] string? harness,
    CancellationToken cancellationToken
  )
  {
    if (string.IsNullOrWhiteSpace(
      model
    ))
    {
      return BadRequest(
        Error(
          "model-required",
          "model-capabilities",
          null,
          null,
          "Select a model before inspecting capabilities.",
          false
        )
      );
    }

    var reference = ProviderModelReference.Parse(
      model
    );

    try
    {
      var settings = await _settingsStore.GetAsync(
        cancellationToken
      );
      var capabilities = await _providers.GetProviderModelCapabilitiesAsync(
        new Uri(
          settings.OllamaUrl,
          UriKind.Absolute
        ),
        model,
        cancellationToken
      );
      var externalHarnessRoute = string.Equals(
          interactionMode,
          "execute",
          StringComparison.Ordinal
        )
        && !string.Equals(
          harness,
          HarnessIds.Native,
          StringComparison.OrdinalIgnoreCase
        );
      IAgentHarness? selectedHarness = null;
      if (externalHarnessRoute && harness is not null)
      {
        _harnesses.TryGetAdapter(harness, out selectedHarness!);
      }
      var harnessNativeWebSearch = selectedHarness?.Definition.Capabilities.SupportsNativeWebSearch
        ?? false;
      capabilities = await WebSearchCapability.ForRouteAsync(capabilities,
        interactionMode == "execute", selectedHarness?.Definition, _webSearch, cancellationToken);
      var webSource = WebSearchCapability.Source(capabilities, harnessNativeWebSearch);
      var isFallback = settings.Intentions.Values.Any(
        intent => string.Equals(
          intent.FallbackModel,
          model,
          StringComparison.Ordinal
        )
      );

      return Ok(
        new ModelCapabilityView(
          model,
          reference.ProviderId,
          ModelProviderIds.DisplayName(
            reference.ProviderId
          ),
          isFallback
            ? "fallback"
            : "primary",
          capabilities,
          capabilities.WebSearch,
          capabilities.WebSearch
            ? null
            : "The effective model, provider, harness, and configured integrations do not expose an authorized web-search path.",
          webSource
        )
      );
    }
    catch (CapabilityException exception)
    {
      return BadRequest(
        Error(
          exception.Code,
          exception.Stage,
          exception.Provider,
          exception.Model,
          exception.Message,
          exception.Recoverable,
          exception.TraceId
        )
      );
    }
    catch (OllamaProviderException exception)
    {
      return BadRequest(
        Error(
          "provider-unavailable",
          exception.Stage,
          reference.ProviderId,
          reference.ModelId,
          exception.Message,
          exception.Recoverable
        )
      );
    }
  }

  private static object Error(
    string code,
    string stage,
    string? provider,
    string? model,
    string message,
    bool retryable,
    string? traceId = null
  )
  {
    return new
    {
      code,
      stage,
      provider,
      model,
      message,
      retryable,
      traceId = traceId ?? Guid.NewGuid().ToString(
        "N"
      )
    };
  }
}

[ApiController]
[Route("api/privacy/cloud-images")]
public sealed class CloudImagePrivacyController : ControllerBase
{
  private readonly ICloudImageApprovalStore _approvals;

  public CloudImagePrivacyController(
    ICloudImageApprovalStore approvals
  )
  {
    _approvals = approvals;
  }

  [HttpPost("approve")]
  public IActionResult Approve(
    [FromBody] CloudImageApprovalRequest request
  )
  {
    if (
      string.IsNullOrWhiteSpace(
        request.BrowserSessionId
      )
      || request.BrowserSessionId.Length > 128
      || !ModelProviderIds.Cloud.Contains(
        request.Provider
      )
    )
    {
      return BadRequest(
        new
        {
          code = "cloud-image-approval-invalid",
          stage = "cloud-image-privacy",
          provider = request.Provider,
          model = (string?)null,
          message = "The browser session or cloud provider is invalid.",
          retryable = false,
          traceId = Guid.NewGuid().ToString(
            "N"
          )
        }
      );
    }

    _approvals.Approve(
      request.BrowserSessionId,
      request.Provider
    );
    return Ok(
      new CloudImageApprovalView(
        request.BrowserSessionId,
        request.Provider,
        true
      )
    );
  }

  [HttpPost("reset")]
  public IActionResult Reset(
    [FromBody] CloudImageApprovalResetRequest request
  )
  {
    if (string.IsNullOrWhiteSpace(
      request.BrowserSessionId
    ) || request.BrowserSessionId.Length > 128)
    {
      return BadRequest();
    }

    _approvals.Reset(
      request.BrowserSessionId
    );
    return NoContent();
  }
}

[ApiController]
[Route("api/web-search")]
public sealed class WebSearchController : ControllerBase
{
  public sealed record SearxngSelection(string BaseUrl, string[] Engines);
  private readonly ManagedSearxng _managed;
  private readonly IProtectedSecretStore _secretStore;
  private readonly ISettingsStore _settingsStore;

  public WebSearchController(
    IProtectedSecretStore secretStore,
    ISettingsStore settingsStore,
    ManagedSearxng managed
  )
  {
    _secretStore = secretStore;
    _managed = managed;
    _settingsStore = settingsStore;
  }

  [HttpGet]
  public async Task<IActionResult> Get(
    CancellationToken cancellationToken
  )
  {
    var settings = await _settingsStore.GetAsync(
      cancellationToken
    );
    var local = settings.WebSearch.SearxngBaseUrl.Length > 0;
    var hasKey = !local && await _secretStore.ExistsAsync(
      HostWebSearchService.SecretProviderId,
      settings.WebSearch.OllamaSecretReference,
      cancellationToken
    );

    return Ok(
      new
      {
        provider = local ? SearxngClient.ProviderId : HostWebSearchService.SecretProviderId,
        displayName = local ? "SearXNG" : "Ollama Web Search",
        enabled = local || settings.WebSearch.OllamaEnabled,
        settings.WebSearch.SearxngBaseUrl,
        settings.WebSearch.SearxngEngines,
        managedSupported = _managed.Supported,
        managedInstalled = _managed.Installed,
        managedRunning = _managed.Running,
        hasKey,
        state = local || settings.WebSearch.OllamaEnabled && hasKey
          ? "available"
          : "unavailable",
        settings.WebSearch.MaxResults,
        settings.WebSearch.TimeoutSeconds,
        diagnostic = local || settings.WebSearch.OllamaEnabled && hasKey
          ? (string?)null
          : "Configure local SearXNG or a separate Ollama Web Search key."
      }
    );
  }

  [HttpGet("searxng/engines")]
  public async Task<IActionResult> Engines([FromQuery] string baseUrl, [FromServices] SearxngClient client, CancellationToken cancellationToken)
  {
    try
    {
      return Ok(new { engines = await client.ListEnginesAsync(baseUrl, cancellationToken) });
    }
    catch (CapabilityException ex)
    {
      return StatusCode(ex.HttpStatus ?? 400, new { code = ex.Code, message = ex.Message });
    }
    catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException
      || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
    {
      return StatusCode(502, new { code = "searxng-catalog-unavailable", message = "Could not read the engine catalog from the local SearXNG instance." });
    }
  }

  [HttpPost("searxng/setup")]
  [Consumes("application/json")]
  public async Task<IActionResult> SetupSearxng([FromBody] System.Text.Json.JsonElement request, CancellationToken cancellationToken)
  {
    if (request.ValueKind != System.Text.Json.JsonValueKind.Object) return BadRequest();
    try { await _managed.InstallAsync(cancellationToken); return await Get(cancellationToken); }
    catch (CapabilityException ex)
    { return StatusCode(ex.HttpStatus ?? 503, new { code = ex.Code, message = ex.Message }); }
  }

  [HttpPut("searxng")]
  public async Task<IActionResult> ConfigureSearxng(SearxngSelection selection, CancellationToken cancellationToken)
  {
    var settings = await _settingsStore.GetAsync(cancellationToken);
    var saved = await _settingsStore.SaveAsync(settings with
    {
      WebSearch = settings.WebSearch with
      {
        SearxngBaseUrl = selection.BaseUrl.Trim(),
        SearxngEngines = selection.Engines.Distinct(StringComparer.Ordinal).ToArray(),
        OllamaEnabled = false
      }
    }, cancellationToken);
    if (!saved.IsValid)
      return BadRequest(new { code = "searxng-invalid-settings", message = "Choose a loopback instance and at least one engine.", errors = saved.Errors });
    return await Get(cancellationToken);
  }

  [HttpPut("key")]
  public async Task<IActionResult> SaveKey(
    [FromBody] SaveCloudProviderKeyRequest request,
    CancellationToken cancellationToken
  )
  {
    if (
      string.IsNullOrWhiteSpace(
        request.ApiKey
      )
      || request.ApiKey.Length > 16_384
    )
    {
      return BadRequest(
        Error(
          "web-search-key-invalid",
          "Enter a valid Ollama Web Search API key."
        )
      );
    }

    string? newReference = null;
    var settings = await _settingsStore.GetAsync(
      cancellationToken
    );

    try
    {
      newReference = await _secretStore.StoreAsync(
        HostWebSearchService.SecretProviderId,
        request.ApiKey,
        cancellationToken
      );
      var saved = await _settingsStore.SaveAsync(
        settings with
        {
          WebSearch = settings.WebSearch with
          {
            OllamaEnabled = true,
            OllamaSecretReference = newReference
          }
        },
        cancellationToken
      );

      if (!saved.IsValid)
      {
        await _secretStore.DeleteAsync(
          HostWebSearchService.SecretProviderId,
          newReference,
          CancellationToken.None
        );
        return BadRequest(
          new
          {
            code = "web-search-settings-invalid",
            stage = "web-search-settings",
            provider = HostWebSearchService.SecretProviderId,
            model = (string?)null,
            message = "The protected key was not attached because settings are invalid.",
            retryable = false,
            traceId = Guid.NewGuid().ToString(
              "N"
            ),
            errors = saved.Errors
          }
        );
      }

      await _secretStore.DeleteAsync(
        HostWebSearchService.SecretProviderId,
        settings.WebSearch.OllamaSecretReference,
        CancellationToken.None
      );
      return await Get(
        cancellationToken
      );
    }
    catch (Exception exception) when (
      exception is SecretStorageException
      or IOException
    )
    {
      if (newReference is not null)
      {
        await _secretStore.DeleteAsync(
          HostWebSearchService.SecretProviderId,
          newReference,
          CancellationToken.None
        );
      }

      return BadRequest(
        Error(
          "web-search-key-storage-failed",
          exception.Message
        )
      );
    }
  }

  [HttpDelete("key")]
  public async Task<IActionResult> RemoveKey(
    [FromQuery] bool confirmed,
    CancellationToken cancellationToken
  )
  {
    if (!confirmed)
    {
      return BadRequest(
        Error(
          "confirmation-required",
          "Confirm removal of the protected Ollama Web Search key."
        )
      );
    }

    var settings = await _settingsStore.GetAsync(
      cancellationToken
    );
    var saved = await _settingsStore.SaveAsync(
      settings with
      {
        WebSearch = settings.WebSearch with
        {
          OllamaEnabled = false,
          OllamaSecretReference = null
        }
      },
      cancellationToken
    );

    if (!saved.IsValid)
    {
      return BadRequest(
        Error(
          "web-search-settings-invalid",
          "The key was not removed because settings are invalid."
        )
      );
    }

    await _secretStore.DeleteAsync(
      HostWebSearchService.SecretProviderId,
      settings.WebSearch.OllamaSecretReference,
      cancellationToken
    );
    return await Get(
      cancellationToken
    );
  }

  private static object Error(
    string code,
    string message
  )
  {
    return new
    {
      code,
      stage = "web-search-settings",
      provider = HostWebSearchService.SecretProviderId,
      model = (string?)null,
      message,
      retryable = false,
      traceId = Guid.NewGuid().ToString(
        "N"
      )
    };
  }
}
