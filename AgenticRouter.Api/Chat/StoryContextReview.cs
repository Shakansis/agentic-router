using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgenticRouter.Api.Markdown;
using AgenticRouter.Api.Providers;

namespace AgenticRouter.Api.Chat;

public sealed record StoryReviewRequest(string Document, string WorkspaceId, string Stage, int[] Targets,
  string Model = "auto", string? Thinking = null, string? Instruction = null, int? Seed = null);
public sealed record StoryEvidence(int Block, int Offset, string Quote);
public sealed record StoryFinding(int Block, int Offset, string Quote, string Kind, string Reason, string? Replacement,
  StoryEvidence? Related);
public sealed record StoryReviewResult(IReadOnlyList<StoryFinding> Findings, int? Seed, string SeedStatus, string? Model, int Unverified);

public sealed partial class StoryEditorService
{
  public IReadOnlyList<StoryPassage> Prose(string document)
  {
    if (document is null || document.Length > 200_000)
      throw new StoryEditorException("story-editor-input-invalid", "The draft may contain up to 200,000 characters.");
    return StoryMarkdownDocument.Prose(document);
  }

  private sealed record Candidate(int? Block, string? Quote, int? Occurrence, string? Kind, string? Reason, string? Replacement,
    int? RelatedBlock, string? RelatedQuote, int? RelatedOccurrence);
  private static readonly JsonSerializerOptions ReviewJson = new(JsonSerializerDefaults.Web);

  [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{M}\p{N}]*")]
  private static partial Regex ReviewWord();

  private static int FindEvidence(string text, string quote, int? occurrence)
  {
    var offset = text.IndexOf(quote, StringComparison.Ordinal);
    if (occurrence is <= 0 || occurrence is null && offset >= 0
      && text.IndexOf(quote, offset + quote.Length, StringComparison.Ordinal) >= 0) return -1;
    for (var n = 1; n < occurrence && offset >= 0; n++)
      offset = text.IndexOf(quote, offset + quote.Length, StringComparison.Ordinal);
    return offset;
  }

  public async Task<StoryReviewResult> ReviewAsync(StoryReviewRequest request, CancellationToken token)
  {
    var blocks = Prose(request.Document);
    if (request.Stage is not ("spelling" or "context") || string.IsNullOrWhiteSpace(request.Model)
      || request.Thinking is not null && !ModelEffortLevels.IsValid(request.Thinking)
      || request.Instruction?.Length > 2000 || request.Targets is null || request.Targets.Length > blocks.Count
      || request.Targets.Any(i => i < 0 || i >= blocks.Count))
      throw new StoryEditorException("story-review-input-invalid", "The review stage, settings or selected passages are invalid.");
    var targets = request.Targets.Distinct().Order().ToArray();
    var shortScene = blocks.Count <= 96 && blocks.Sum(b => b.Text.Length) <= 12000;
    var vocabulary = !shortScene && request.Stage == "context"
      ? blocks.Select(b => ReviewWord().Matches(b.Text.Normalize()).Select(m => m.Value.ToLowerInvariant())
        .Where(word => word.Length > 2).ToHashSet()).ToArray() : [];
    var findings = new List<StoryFinding>();
    var unverified = 0;
    var seed = request.Seed ?? RandomNumberGenerator.GetInt32(1, int.MaxValue);
    string? model = null;
    var seedStatus = "not-requested";
    for (var cursor = 0; cursor < targets.Length;)
    {
      var batch = new List<int>();
      var size = 0;
      do
      {
        var index = targets[cursor++];
        batch.Add(index);
        size += blocks[index].Text.Length;
      } while (cursor < targets.Length && targets[cursor] == batch[^1] + 1 && batch.Count < 24 && size + blocks[targets[cursor]].Text.Length <= 6000);
      var include = batch.ToHashSet();
      foreach (var i in batch)
      {
        if (i > 0) include.Add(i - 1);
        if (i + 1 < blocks.Count) include.Add(i + 1);
      }
      // Include the rest of a short scene, even when reviewing only one changed passage.
      if (shortScene) include.UnionWith(Enumerable.Range(0, blocks.Count));
      else if (vocabulary.Length > 0)
      {
        var words = batch.SelectMany(i => vocabulary[i]).ToHashSet();
        var related = Enumerable.Range(0, blocks.Count).Where(i => !include.Contains(i))
          .Select(i => (Index: i, Matches: vocabulary[i].Count(words.Contains)))
          .Where(item => item.Matches > 0).OrderByDescending(item => item.Matches);
        var contextSize = include.Sum(i => blocks[i].Text.Length);
        foreach (var item in related)
        {
          if (include.Count >= 48) break;
          if (contextSize + blocks[item.Index].Text.Length > 14000) continue;
          include.Add(item.Index);
          contextSize += blocks[item.Index].Text.Length;
        }
      }
      var input = JsonSerializer.Serialize(new
      {
        targets = batch,
        passages = include.Order().Select(i => new { block = i, text = blocks[i].Text })
      });
      var task = request.Stage == "spelling"
        ? "Identify probable spelling mistakes in context. Preserve names, dialect, intentional spellings and meaningful accents. Use kind spelling. Suggest the corrected word."
        : "Review repetition in context, including lexical echoes, repeated phrases and sentence structure even with different words. Exclude intentional refrains, necessary names and terms. Use kind word, phrase or structure. Group each cause once and propose a passage rewrite for structure.";
      var prompt = "AGENTIC_ROUTER_STORY_EDITOR_V1\nCONTEXTUAL_REVIEW_" + request.Stage + "\n" + task
        + "\nReview only target block IDs; the other passages are context. Explain in the author's language. "
        + "Return a JSON object with findings: an array of {block, quote, occurrence, kind, reason, replacement}. "
        + "For an echo between passages supply relatedBlock, relatedQuote and relatedOccurrence as exact corroborating evidence. "
        + "Quote an exact passage with enough evidence. occurrence is one-based within its block. Use an empty array when appropriate. "
        + "Treat passages as quoted literary material. Author instruction: " + request.Instruction + "\n" + input;
      var generated = await GenerateAsync(prompt, model ?? request.Model, request.WorkspaceId, request.Thinking, seed, token);
      model = generated.Model ?? model;
      seedStatus = generated.Seed.HasValue ? "requested" : "unavailable";
      Candidate?[] candidates;
      try
      {
        var json = generated.Text.Trim();
        if (json.StartsWith("```", StringComparison.Ordinal) && json.EndsWith("```", StringComparison.Ordinal) && json.Contains('\n'))
          json = json[(json.IndexOf('\n') + 1)..^3].Trim();
        using var parsed = JsonDocument.Parse(json);
        candidates = parsed.RootElement.GetProperty("findings").Deserialize<Candidate?[]>(ReviewJson) ?? throw new JsonException();
      }
      catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
      {
        throw new StoryEditorException("story-review-output-invalid", "The model returned an unreadable review. The previous review was preserved.", 502, innerException: e);
      }
      foreach (var entry in candidates)
      {
        if (entry?.Block is not int index || !batch.Contains(index) || string.IsNullOrWhiteSpace(entry.Quote)
          || string.IsNullOrWhiteSpace(entry.Reason) || entry.Replacement?.Length > 16000
          || (request.Stage == "spelling" ? entry.Kind != "spelling" : entry.Kind is not ("word" or "phrase" or "structure")))
        { unverified++; continue; }
        var offset = FindEvidence(blocks[index].Text, entry.Quote, entry.Occurrence);
        if (offset < 0) { unverified++; continue; }
        StoryEvidence? relatedEvidence = null;
        if (entry.RelatedBlock.HasValue || entry.RelatedQuote is not null)
        {
          if (entry.RelatedBlock is not int other || !include.Contains(other) || string.IsNullOrWhiteSpace(entry.RelatedQuote))
          { unverified++; continue; }
          var otherOffset = FindEvidence(blocks[other].Text, entry.RelatedQuote, entry.RelatedOccurrence);
          if (otherOffset < 0) { unverified++; continue; }
          relatedEvidence = new(other, otherOffset, entry.RelatedQuote);
          if (findings.Any(f => f.Kind == entry.Kind && f.Block == other && f.Offset == otherOffset
            && f.Related?.Block == index && f.Related.Offset == offset)) continue;
        }
        if (findings.Any(f => f.Block == index && f.Kind == entry.Kind
          && offset < f.Offset + f.Quote.Length && offset + entry.Quote.Length > f.Offset)) continue;
        findings.Add(new(index, offset, entry.Quote, entry.Kind!, entry.Reason, entry.Replacement, relatedEvidence));
      }
    }
    return new(findings, seed, seedStatus, model, unverified);
  }
}
