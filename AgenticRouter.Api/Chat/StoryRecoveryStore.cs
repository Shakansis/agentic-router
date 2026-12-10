using System.Text.Json;

namespace AgenticRouter.Api.Chat;

public sealed record StoryRecoverySave(Guid? BaseVersion, Guid Version, StoryEditingState State);
public sealed record StoryRecoveryCopy(Guid Version, StoryEditingState State);
public sealed record StoryEditingState(int Schema, string Document, long Revision, string? Instruction, string? Name,
  StoryWorkspaceDocument? File, StoryUndo? Undo, StorySavedReview? Review, StorySavedProposal? Proposal,
  string? Replacement, string? ModelLabel, string[]? Ignored, string? Highlighted, string? Mode, bool Common,
  string? Distance, bool Repetitions, int[]? Selection, string? SelectedModel, string? Thinking,
  bool EditingProposal, bool ControlsHidden, bool Open, bool Active, bool Fullscreen, bool Comparison);
public sealed record StoryUndo(string Document, long Revision);
public sealed record StorySavedProposal(long Revision, int Start, int End, string Original, StorySentenceContext? Context,
  int? Seed, IReadOnlyList<StoryEditorAlternative>? Alternatives);
public sealed record StorySentenceContext(string Before, string After);
public sealed record StorySavedReview(StoryReviewedBlock[] Blocks, StoryReviewSettings Options, int? Seed,
  string? Model, string? SeedStatus, int Unverified);
public sealed record StoryReviewSettings(string Model, string? Thinking, string Profile, string? Instruction, string WorkspaceId);
public sealed record StoryReviewedBlock(string Text, StoryReviewedFinding[]? Spelling, StoryReviewedFinding[]? Context);
public sealed record StoryReviewedFinding(int Block, int Offset, string Quote, string Kind, string Reason,
  string? Replacement, StoryEvidence? Related, string Decision = "pending");

public sealed class StoryRecoveryStore(string dataDirectory)
{
  private readonly string _directory = Path.Combine(dataDirectory, "story-editor");
  private readonly SemaphoreSlim _writer = new(1, 1);
  private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

  public async Task<StoryRecoveryCopy?> ReadAsync(Guid id, CancellationToken token)
  {
    var path = Path.Combine(_directory, $"{id:N}.json");
    try
    {
      await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
        65536, FileOptions.Asynchronous);
      return await JsonSerializer.DeserializeAsync<StoryRecoveryCopy>(input, Json, token)
        ?? throw new JsonException("Empty editor recovery copy.");
    }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
    {
      throw new StoryEditorException("story-recovery-read-failed", "The Host could not read the editor recovery copy.", 503, innerException: e);
    }
  }

  public async Task SaveAsync(Guid id, StoryRecoverySave save, CancellationToken token)
  {
    var s = save.State;
    if (save.Version == Guid.Empty || s is not { Schema: 1, Document.Length: <= 200000, Revision: >= 0 }
      || s.Instruction?.Length > 2000 || s.Name?.Length > 120 || s.Replacement?.Length > 32000
      || s.Undo?.Document.Length > 200000 || s.File?.Document.Length > 200000
      || s.File is { } source && (Path.IsPathRooted(source.Path) || source.Path.Split('/', '\\').Contains(".."))
      || s.Selection is { Length: not 2 } || s.Review is { } review && (review.Blocks is null
        || review.Blocks.Any(b => b?.Text is null || b.Text.Length > 2400)
        || review.Blocks.Sum(b => (long)b.Text.Length) > 200000))
      throw new StoryEditorException("story-recovery-invalid", "Invalid editor recovery state.");
    await _writer.WaitAsync(token);
    try
    {
      var current = await ReadAsync(id, token);
      if (current?.Version == save.Version) return;
      if (current?.Version != save.BaseVersion)
        throw new StoryEditorException("story-recovery-conflict", "A newer editor recovery copy exists.", 409);
      Directory.CreateDirectory(_directory);
      var path = Path.Combine(_directory, $"{id:N}.json");
      var temp = path + ".tmp";
      try
      {
        await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
          65536, FileOptions.Asynchronous))
          await JsonSerializer.SerializeAsync(file, new StoryRecoveryCopy(save.Version, save.State), Json, token);
        File.Move(temp, path, true);
      }
      finally { File.Delete(temp); }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      throw new StoryEditorException("story-recovery-write-failed", "The Host could not save the editor recovery copy.", 503, innerException: e);
    }
    finally { _writer.Release(); }
  }
}
