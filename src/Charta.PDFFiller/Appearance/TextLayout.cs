using System.Text;
using Charta.Text;

namespace Charta.PDFFiller.Appearance;

/// <summary>One laid-out line: the UTF-16 range of the display text and its advance without trailing white space.</summary>
internal readonly record struct TextLine(int Start, int End, double WidthEm);

/// <summary>
/// Measures, wraps and orders a field's display text. Lines break at the UAX #14 opportunities of
/// <see cref="LineBreaker"/>, greedily, and a word wider than the line is split between characters. Each line is drawn in
/// visual order: the UAX #9 levels of its paragraph (<see cref="BidiAlgorithm"/>) split it into runs of one level and one
/// font, which rule L2 orders and which are shaped in their own direction. Widths are in 1/1000 em, so one layout
/// serves every font size.
/// </summary>
internal sealed class TextLayout
{
    private readonly FontPlan _plan;
    private readonly string _text;
    private readonly List<(int Start, int End)> _paragraphs = [];
    private readonly int[] _codepointAt;
    private readonly byte[] _levels;
    private readonly Dictionary<(int Start, int End), double> _measured = [];

    /// <param name="plan">The fonts of the display text.</param>
    /// <param name="multiline">True to split paragraphs at line breaks (CR LF, CR, LF, U+2028, U+2029); otherwise the text is one paragraph.</param>
    internal TextLayout(FontPlan plan, bool multiline)
    {
        _plan = plan;
        _text = plan.Text;
        _codepointAt = new int[_text.Length + 1];
        var codepoints = new List<int>(_text.Length);
        for (var i = 0; i < _text.Length;)
        {
            Rune.DecodeFromUtf16(_text.AsSpan(i), out var rune, out var consumed);
            for (var j = 0; j < consumed; j++)
            {
                _codepointAt[i + j] = codepoints.Count;
            }

            codepoints.Add(rune.Value);
            i += consumed;
        }

        _codepointAt[_text.Length] = codepoints.Count;
        _levels = new byte[codepoints.Count];

        var start = 0;
        for (var i = 0; i <= _text.Length; i++)
        {
            if (i < _text.Length && !(multiline && IsLineBreak(_text[i])))
            {
                continue;
            }

            _paragraphs.Add((start, i));
            ResolveLevels(codepoints, start, i);
            if (i < _text.Length && _text[i] == '\r' && i + 1 < _text.Length && _text[i + 1] == '\n')
            {
                i++;
            }

            start = i + 1;
        }
    }

    /// <summary>The whole text as one line per paragraph, without wrapping.</summary>
    internal IReadOnlyList<TextLine> Unwrapped() => [.. _paragraphs.Select(p => new TextLine(p.Start, p.End, MeasureEm(p.Start, TrimEnd(p.Start, p.End))))];

    /// <summary>The lines of every paragraph wrapped to <paramref name="maxWidthEm"/> (1/1000 em), top down.</summary>
    internal IReadOnlyList<TextLine> Wrap(double maxWidthEm)
    {
        var lines = new List<TextLine>();
        foreach (var (start, end) in _paragraphs)
        {
            WrapParagraph(start, end, maxWidthEm, lines);
        }

        return lines;
    }

    /// <summary>The advance of [<paramref name="start"/>, <paramref name="end"/>) drawn left to right, in 1/1000 em; format characters draw nothing.</summary>
    internal double MeasureEm(int start, int end)
    {
        // Auto-size wraps the same ranges at several sizes; each range is shaped once.
        if (_measured.TryGetValue((start, end), out var known))
        {
            return known;
        }

        var width = 0.0;
        var sb = new StringBuilder();
        var i = start;
        while (i < end)
        {
            var font = _plan.FontAt[i];
            sb.Clear();
            while (i < end && ReferenceEquals(_plan.FontAt[i], font))
            {
                Rune.DecodeFromUtf16(_text.AsSpan(i), out var rune, out var consumed);
                if (!IsInvisible(rune))
                {
                    sb.Append(_text, i, consumed);
                }

                i += consumed;
            }

            if (sb.Length > 0)
            {
                width += font.MeasureEm(sb.ToString());
            }
        }

        _measured[(start, end)] = width;
        return width;
    }

    /// <summary>
    /// The glyph runs of a line in visual order (UAX #9 rules L1–L2 over runs of one level and one font; odd levels are
    /// shaped right to left). Trailing white space and removed (formatting) characters are not drawn.
    /// </summary>
    internal IReadOnlyList<GlyphRun> VisualRuns(TextLine line)
    {
        var end = TrimEnd(line.Start, line.End);
        var texts = new List<string>();
        var levels = new List<byte>();
        var fonts = new List<AppearanceFont>();
        var sb = new StringBuilder();
        for (var i = line.Start; i < end;)
        {
            Rune.DecodeFromUtf16(_text.AsSpan(i), out var rune, out var consumed);
            var level = _levels[_codepointAt[i]];
            var font = _plan.FontAt[i];
            if (level != BidiAlgorithm.RemovedLevel && !IsInvisible(rune))
            {
                if (sb.Length > 0 && (level != levels[^1] || !ReferenceEquals(font, fonts[^1])))
                {
                    texts.Add(sb.ToString());
                    sb.Clear();
                }

                if (sb.Length == 0)
                {
                    levels.Add(level);
                    fonts.Add(font);
                }

                sb.Append(_text, i, consumed);
            }

            i += consumed;
        }

        if (sb.Length > 0)
        {
            texts.Add(sb.ToString());
        }

        var runs = new List<GlyphRun>(texts.Count);
        foreach (var index in BidiAlgorithm.ReorderLine([.. levels], 0, levels.Count))
        {
            runs.Add(fonts[index].Shape(texts[index], levels[index] % 2 == 1));
        }

        return runs;
    }

    /// <summary>The end of [<paramref name="start"/>, <paramref name="end"/>) without its trailing white space.</summary>
    internal int TrimEnd(int start, int end)
    {
        while (end > start && char.IsWhiteSpace(_text[end - 1]))
        {
            end--;
        }

        return end;
    }

    private static bool IsLineBreak(char c) => c is '\r' or '\n' or '\u2028' or '\u2029';

    private static bool IsInvisible(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Control;

    /// <summary>The UAX #9 levels of the paragraph [start, end), with its direction taken from its first strong character (P2–P3).</summary>
    private void ResolveLevels(List<int> codepoints, int start, int end)
    {
        var first = _codepointAt[start];
        var count = _codepointAt[end] - first;
        if (count == 0)
        {
            return;
        }

        var span = codepoints.GetRange(first, count).ToArray();
        var classes = new BidiClass[count];
        for (var i = 0; i < count; i++)
        {
            classes[i] = UnicodeBidi.GetClass(span[i]);
        }

        var levels = BidiAlgorithm.ResolveLevels(classes, span, BidiAlgorithm.ResolveParagraphLevel(classes));
        levels.CopyTo(_levels, first);
    }

    private void WrapParagraph(int start, int end, double maxWidthEm, List<TextLine> lines)
    {
        if (start == end)
        {
            lines.Add(new TextLine(start, end, 0));
            return;
        }

        // Break opportunities are positions before which a line may end; the paragraph end is always one.
        var stops = LineBreaker.FindBreaks(_text[start..end]).Select(b => start + b.Position).Where(p => p > start && p < end).Distinct().ToList();
        stops.Add(end);

        var lineStart = start;
        var segmentStart = start;
        foreach (var stop in stops)
        {
            // Does the line still fit with this segment (its trailing white space hanging past the edge)?
            var withSegment = MeasureEm(lineStart, TrimEnd(lineStart, stop));
            if (withSegment <= maxWidthEm)
            {
                segmentStart = stop;
                continue;
            }

            if (lineStart < segmentStart)
            {
                lines.Add(Line(lineStart, segmentStart));
                lineStart = segmentStart;
            }

            if (MeasureEm(segmentStart, TrimEnd(segmentStart, stop)) > maxWidthEm)
            {
                // A word wider than the line: break it between characters.
                lineStart = SplitWord(segmentStart, stop, maxWidthEm, lines);
            }

            segmentStart = stop;
        }

        lines.Add(Line(lineStart, end));
    }

    /// <summary>Emits full lines of the characters of [start, end) and returns where the unfinished last line starts.</summary>
    private int SplitWord(int start, int end, double maxWidthEm, List<TextLine> lines)
    {
        var lineStart = start;
        for (var i = start; i < end;)
        {
            Rune.DecodeFromUtf16(_text.AsSpan(i), out _, out var consumed);
            if (i > lineStart && MeasureEm(lineStart, i + consumed) > maxWidthEm)
            {
                lines.Add(Line(lineStart, i));
                lineStart = i;
            }

            i += consumed;
        }

        return lineStart;
    }

    private TextLine Line(int start, int end) => new(start, end, MeasureEm(start, TrimEnd(start, end)));
}
