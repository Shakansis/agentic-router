using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgenticRouter.Api.Configuration;

internal sealed class OllamaRoleRuntimeSettingsJsonConverter : JsonConverter<OllamaRoleRuntimeSettings>
{
  public override OllamaRoleRuntimeSettings Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
  {
    var profile = JsonSerializer.Deserialize<ProfileDocument>(ref reader, options)
      ?? throw new JsonException("Expected a runtime role profile.");
    var defaults = new OllamaRoleRuntimeSettings();
    return OllamaRuntimeDefaults.ReadRoleProfile(
      defaults, profile.ContextTokens, profile.TargetContextTokens, profile.MaximumContextTokens,
      profile.MinimumContextTokens, profile.OutputTokenLimit ?? defaults.OutputTokenLimit,
      profile.KeepAlive ?? defaults.KeepAlive
    );
  }

  public override void Write(Utf8JsonWriter writer, OllamaRoleRuntimeSettings value, JsonSerializerOptions options)
  {
    writer.WriteStartObject();
    writer.WriteNumber("contextTokens", value.ContextTokens);
    writer.WriteNumber("outputTokenLimit", value.OutputTokenLimit);
    writer.WriteNumber("keepAlive", value.KeepAlive);
    writer.WriteEndObject();
  }

  private sealed record ProfileDocument(
    [property: JsonPropertyName("contextTokens")] int? ContextTokens,
    [property: JsonPropertyName("outputTokenLimit")] int? OutputTokenLimit,
    [property: JsonPropertyName("keepAlive")] int? KeepAlive,
    [property: JsonPropertyName("targetContextTokens")] int? TargetContextTokens,
    [property: JsonPropertyName("maximumContextTokens")] int? MaximumContextTokens,
    [property: JsonPropertyName("minimumContextTokens")] int? MinimumContextTokens
  );
}
