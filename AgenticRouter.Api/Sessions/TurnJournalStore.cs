using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;

namespace AgenticRouter.Api.Sessions;

// Journal I/O is separate from the lock that reads, serializes and compresses whole conversations.
internal sealed class TurnJournalStore
{
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
  private static readonly byte[] NewLine = [(byte)'\n'];
  private readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

  private sealed record Checkpoint(ExecutionSessionReview? Review, ExecutionSessionPersistenceSnapshot? Snapshot);

  public bool Exists(string directory) => Directory.Exists(directory)
    && Directory.EnumerateFiles(directory).Any(IsJournalFile);

  public async Task AppendAsync(string directory, string turnId, IReadOnlyList<ChatStreamEvent> events,
    Action requireConversation, CancellationToken token)
  {
    if (events.Count == 0) return;
    var gate = Gate(directory);
    await gate.WaitAsync(token);
    try
    {
      requireConversation();
      Directory.CreateDirectory(directory);
      await using var stream = new FileStream(EventPath(directory, turnId), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.Read, bufferSize: 16_384, FileOptions.Asynchronous);
      var initialLength = await LastCompleteOffsetAsync(stream, token);
      if (initialLength != stream.Length) stream.SetLength(initialLength);
      stream.Position = initialLength;
      try
      {
        foreach (var item in events)
        {
          await JsonSerializer.SerializeAsync(stream, item, JsonOptions, token);
          await stream.WriteAsync(NewLine, token);
        }
        await stream.FlushAsync(token);
      }
      catch
      {
        // A retry must never append after a failed batch or leave a torn frame in the middle.
        stream.SetLength(initialLength);
        throw;
      }
    }
    finally { gate.Release(); }
  }

  public async Task WriteCheckpointAsync(string directory, string turnId, ExecutionSessionReview? review,
    ExecutionSessionPersistenceSnapshot? snapshot, Action requireConversation, CancellationToken token)
  {
    var gate = Gate(directory);
    await gate.WaitAsync(token);
    try
    {
      requireConversation();
      await HistoryContentStore.WriteJsonAsync(CheckpointPath(directory, turnId), new Checkpoint(review, snapshot), token);
    }
    finally { gate.Release(); }
  }

  public async Task<ConversationSessionRecord> MergeAsync(string directory, ConversationSessionRecord session,
    CancellationToken token)
  {
    if (!Directory.Exists(directory)) return session;

    var gate = Gate(directory);
    await gate.WaitAsync(token);
    try
    {
      var messages = session.Messages.ToArray();
      var assistantTurns = messages.Select((message, index) => (message, index))
        .Where(item => item.message.Role == "assistant" && item.message.TurnId is not null)
        .ToLookup(item => item.message.TurnId, item => item.index, StringComparer.Ordinal);

      for (var index = 0; index < messages.Length; index++)
      {
        if (messages[index] is not { Role: "user", TurnId: { Length: > 0 } turnId }) continue;
        var eventPath = EventPath(directory, turnId);
        var checkpointPath = CheckpointPath(directory, turnId);
        var hasEvents = File.Exists(eventPath);
        var hasCheckpoint = File.Exists(checkpointPath);
        if (!hasEvents && !hasCheckpoint) continue;

        var assistantIndex = assistantTurns[turnId].FirstOrDefault(-1);
        var target = assistantIndex >= 0 ? assistantIndex : index;
        var canonicalTimeline = messages[target].Timeline;
        // A completed atomic history commit wins if the process stopped before cleaning up its journal.
        if (canonicalTimeline?.Any(IsTerminal) == true)
        {
          if (target != index) messages[index] = messages[index] with { Timeline = null };
          continue;
        }

        if (hasEvents)
        {
          var draft = await ReadEventsAsync(eventPath, token);
          if (draft.Count > 0)
          {
            // The journal records the entire active turn, including its pre-inference prefix.
            // Replacing an already folded interim timeline also makes startup recovery idempotent.
            messages[target] = messages[target] with { Timeline = draft };
            if (target != index) messages[index] = messages[index] with { Timeline = null };
          }
        }

        if (!hasCheckpoint) continue;
        await using var stream = File.OpenRead(checkpointPath);
        var checkpoint = await JsonSerializer.DeserializeAsync<Checkpoint>(stream, JsonOptions, token);
        if (checkpoint?.Review is { } review)
          session = session with
          {
            ExecutionReviews = session.ExecutionReviews.Where(existing => existing.Summary.Id != review.Summary.Id)
              .Append(review).ToArray()
          };
        if (checkpoint is { Review: { } current, Snapshot: null }
          && session.ExecutionRollbacks is { } priorRollbacks
          && priorRollbacks.Any(existing => existing.Id == current.Summary.Id))
          session = session with
          {
            ExecutionRollbacks = priorRollbacks.Where(existing => existing.Id != current.Summary.Id).ToArray()
          };
        if (checkpoint?.Snapshot is { } snapshot)
          session = session with
          {
            ExecutionRollbacks = (session.ExecutionRollbacks ?? []).Where(existing => existing.Id != snapshot.Id)
              .Append(snapshot).ToArray()
          };
      }
      return session with { Messages = messages };
    }
    finally { gate.Release(); }
  }

  public async Task DeleteAsync(string directory, string? turnId, CancellationToken token)
  {
    var gate = Gate(directory);
    await gate.WaitAsync(token);
    try
    {
      if (!Directory.Exists(directory)) return;
      if (turnId is null)
      {
        foreach (var path in Directory.EnumerateFiles(directory)) File.Delete(path);
      }
      else
      {
        File.Delete(EventPath(directory, turnId));
        File.Delete(CheckpointPath(directory, turnId));
      }
      if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }
    finally { gate.Release(); }
  }

  private SemaphoreSlim Gate(string directory) =>
    _gates[(StringComparer.OrdinalIgnoreCase.GetHashCode(directory) & int.MaxValue) % _gates.Length];

  private static string TurnKey(string turnId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(turnId)));
  private static string EventPath(string directory, string turnId) => Path.Combine(directory, TurnKey(turnId) + ".jsonl");
  private static string CheckpointPath(string directory, string turnId) => Path.Combine(directory, TurnKey(turnId) + ".checkpoint");
  private static bool IsJournalFile(string path) => Path.GetExtension(path) is ".jsonl" or ".checkpoint";
  private static bool IsTerminal(ChatStreamEvent item) => item.Type is "response.completed" or "request.cancelled" or "error";

  private static async Task<long> LastCompleteOffsetAsync(FileStream stream, CancellationToken token)
  {
    var length = stream.Length;
    if (length == 0) return 0;
    var tail = new byte[1];
    stream.Position = length - 1;
    await stream.ReadExactlyAsync(tail, token);
    if (tail[0] == NewLine[0]) return length;

    var buffer = new byte[(int)Math.Min(4096, length - 1)];
    for (var end = length - 1; end > 0;)
    {
      var count = (int)Math.Min(buffer.Length, end);
      var start = end - count;
      stream.Position = start;
      await stream.ReadExactlyAsync(buffer.AsMemory(0, count), token);
      var newline = Array.LastIndexOf(buffer, NewLine[0], count - 1, count);
      if (newline >= 0) return start + newline + 1;
      end = start;
    }
    return 0;
  }

  private static async Task<IReadOnlyList<ChatStreamEvent>> ReadEventsAsync(string path, CancellationToken token)
  {
    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
      bufferSize: 16_384, FileOptions.Asynchronous);
    var end = await LastCompleteOffsetAsync(stream, token);
    if (end == 0) return [];

    var tornTail = end != stream.Length;
    stream.Position = 0;
    using var lines = new StreamReader(stream);
    var result = new List<ChatStreamEvent>();
    var line = await lines.ReadLineAsync(token);
    while (line is not null)
    {
      var next = await lines.ReadLineAsync(token);
      if (tornTail && next is null) break;
      result.Add(JsonSerializer.Deserialize<ChatStreamEvent>(line, JsonOptions)
        ?? throw new InvalidDataException("The active turn journal contains an empty event."));
      line = next;
    }
    return result;
  }
}
