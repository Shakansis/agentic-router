namespace AgenticRouter.Api.Markdown;

public sealed record StoryTextSpan(int Offset, int Length, int Start, int End)
{
  internal StoryTextSpan Clip(int from, int to)
  {
    var left = Math.Max(Offset, from);
    var right = Math.Min(Offset + Length, to);
    var literal = End - Start == Length;
    return new(left - from, right - left, literal ? Start + left - Offset : Start,
      literal ? Start + right - Offset : End);
  }
}

public sealed record StoryPassage(string Text, IReadOnlyList<StoryTextSpan> Spans, IReadOnlyList<StoryTextSpan> Formatting);
