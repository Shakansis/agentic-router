using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AgenticRouter.Api.Contracts;

namespace AgenticRouter.Api.Sessions;

// Use one converter per session file. The tables span turns, while legacy event
// objects remain readable and every compact event retains its original position.
internal sealed class StoredTimelineJsonConverter : JsonConverter<ChatStreamEvent>
{
  internal const int FormatVersion = 1;
  private static readonly JsonSerializerOptions PlainOptions = new(JsonSerializerDefaults.Web);
  private readonly JsonSerializerOptions _eventOptions = CreateEventOptions();

  public override ChatStreamEvent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
  {
    if (reader.TokenType == JsonTokenType.StartObject)
      return JsonSerializer.Deserialize<ChatStreamEvent>(ref reader, PlainOptions)
        ?? throw new JsonException("The saved timeline event is empty.");

    if (reader.TokenType != JsonTokenType.StartArray || !reader.Read()
      || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var format) || format != FormatVersion
      || !reader.Read() || reader.TokenType != JsonTokenType.StartObject)
      throw new JsonException("The saved timeline event format is invalid.");

    var value = JsonSerializer.Deserialize<ChatStreamEvent>(ref reader, _eventOptions);
    if (value is null || !reader.Read() || reader.TokenType != JsonTokenType.EndArray)
      throw new JsonException("The saved timeline event is incomplete.");
    return value;
  }

  public override void Write(Utf8JsonWriter writer, ChatStreamEvent value, JsonSerializerOptions options)
  {
    writer.WriteStartArray();
    writer.WriteNumberValue(FormatVersion);
    JsonSerializer.Serialize(writer, value, _eventOptions);
    writer.WriteEndArray();
  }

  private static JsonSerializerOptions CreateEventOptions()
  {
    var strings = new StringTable();
    var workItems = new WorkItemTable();
    var metrics = new InferenceMetricsTable();
    var resolver = new DefaultJsonTypeInfoResolver();
    resolver.Modifiers.Add(type =>
    {
      if (type.Type != typeof(ChatStreamEvent) && type.Type != typeof(SupervisionProgressView)
        && type.Type != typeof(LocalActionEvent) && type.Type != typeof(SupervisionWorkItemProgressView))
        return;

      foreach (var property in type.Properties)
      {
        if (property.PropertyType == typeof(string))
          property.CustomConverter = strings;
        else if (property.PropertyType == typeof(IReadOnlyList<SupervisionWorkItemProgressView>))
          property.CustomConverter = workItems;
        else if (property.PropertyType == typeof(ExecutionInferenceMetrics))
          property.CustomConverter = metrics;

        // An absent tool resolution source would restore the constructor's non-null default.
        if (type.Type != typeof(LocalActionEvent) || property.Name != "toolResolutionSource")
          property.ShouldSerialize = static (_, value) => value is not null;
      }
    });
    return new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = resolver };
  }

  private abstract class ValueTable<T, TKey>(IEqualityComparer<TKey>? comparer = null)
    : JsonConverter<T> where T : class where TKey : notnull
  {
    private readonly Dictionary<TKey, int> _written = new(comparer);
    private readonly List<T> _read = [];

    protected abstract T ReadLiteral(ref Utf8JsonReader reader, JsonSerializerOptions options);
    protected abstract void WriteLiteral(Utf8JsonWriter writer, T value, TKey key, JsonSerializerOptions options);
    protected abstract TKey Key(T value);

    public sealed override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
      if (reader.TokenType == JsonTokenType.Number)
      {
        if (!reader.TryGetInt32(out var index) || (uint)index >= (uint)_read.Count)
          throw new JsonException("The saved timeline contains an invalid value reference.");
        return _read[index];
      }

      var value = ReadLiteral(ref reader, options);
      _read.Add(value);
      return value;
    }

    public sealed override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
      var key = Key(value);
      if (_written.TryGetValue(key, out var index))
      {
        writer.WriteNumberValue(index);
        return;
      }

      _written.Add(key, _written.Count);
      WriteLiteral(writer, value, key, options);
    }
  }

  private sealed class StringTable() : ValueTable<string, string>(StringComparer.Ordinal)
  {
    protected override string Key(string value) => value;
    protected override string ReadLiteral(ref Utf8JsonReader reader, JsonSerializerOptions options) =>
      reader.TokenType == JsonTokenType.String && reader.GetString() is { } value
        ? value : throw new JsonException("The saved timeline contains an invalid string literal.");
    protected override void WriteLiteral(Utf8JsonWriter writer, string value, string key, JsonSerializerOptions options) =>
      writer.WriteStringValue(value);

  }

  private sealed class WorkItemTable()
    : ValueTable<IReadOnlyList<SupervisionWorkItemProgressView>, IReadOnlyList<SupervisionWorkItemProgressView>>(
      new WorkItemComparer())
  {
    protected override IReadOnlyList<SupervisionWorkItemProgressView> Key(IReadOnlyList<SupervisionWorkItemProgressView> value) =>
      value;

    protected override IReadOnlyList<SupervisionWorkItemProgressView> ReadLiteral(ref Utf8JsonReader reader,
      JsonSerializerOptions options) => JsonSerializer.Deserialize<SupervisionWorkItemProgressView[]>(ref reader, options)
        ?? throw new JsonException("The saved timeline work items are invalid.");

    protected override void WriteLiteral(Utf8JsonWriter writer, IReadOnlyList<SupervisionWorkItemProgressView> value,
      IReadOnlyList<SupervisionWorkItemProgressView> key, JsonSerializerOptions options)
    {
      writer.WriteStartArray();
      foreach (var item in value)
        JsonSerializer.Serialize(writer, item, options);
      writer.WriteEndArray();
    }
  }

  private sealed class WorkItemComparer : IEqualityComparer<IReadOnlyList<SupervisionWorkItemProgressView>>
  {
    public bool Equals(IReadOnlyList<SupervisionWorkItemProgressView>? left, IReadOnlyList<SupervisionWorkItemProgressView>? right) =>
      ReferenceEquals(left, right) || (left is not null && right is not null && left.SequenceEqual(right));

    public int GetHashCode(IReadOnlyList<SupervisionWorkItemProgressView> value)
    {
      var hash = new HashCode();
      foreach (var item in value)
        hash.Add(item);
      return hash.ToHashCode();
    }
  }

  private sealed class InferenceMetricsTable() : ValueTable<ExecutionInferenceMetrics, string>(StringComparer.Ordinal)
  {
    // Compare the stored representation, including the original timestamp offset.
    protected override string Key(ExecutionInferenceMetrics value) => JsonSerializer.Serialize(value, PlainOptions);
    protected override ExecutionInferenceMetrics ReadLiteral(ref Utf8JsonReader reader, JsonSerializerOptions options) =>
      JsonSerializer.Deserialize<ExecutionInferenceMetrics>(ref reader, PlainOptions)
        ?? throw new JsonException("The saved timeline inference metrics are invalid.");
    protected override void WriteLiteral(Utf8JsonWriter writer, ExecutionInferenceMetrics value, string key,
      JsonSerializerOptions options) => writer.WriteRawValue(key, skipInputValidation: true);
  }
}
