using Charta.Cos;

namespace Charta.PDFFiller.Appearance;

/// <summary>How a text field's value is laid out (ISO 32000-2 §12.7.5.3, Table 231).</summary>
/// <param name="Multiline">Wrap into lines, top down.</param>
/// <param name="CombCells">The number of comb cells (/MaxLen) for a comb field, else null.</param>
/// <param name="Quadding">/Q: 0 left, 1 centred, 2 right.</param>
/// <param name="FontSize">The font size in points; 0 for auto-size.</param>
/// <param name="Color">The text colour.</param>
internal sealed record TextFormat(bool Multiline, int? CombCells, int Quadding, double FontSize, ColorSpec Color);

/// <summary>
/// Builds the normal appearance of a text widget (ISO 32000-2 §12.7.4.3, §12.5.5): a form XObject whose
/// /BBox is the widget's box in its own rotated space, with /Matrix for /MK /R. The content draws the background and the
/// border, then the text inside <c>/Tx BMC … EMC</c>, clipped to the inside of the border:
/// <list type="bullet">
///   <item>The text box is the inside of the border less 2 pt of padding.</item>
///   <item>A single line is centred vertically; multiline text wraps and starts at the top.</item>
///   <item>Size 0 is auto-size: a single line fits the height and the width; multiline text starts at 12 pt and shrinks
///     in 0.5 pt steps until it fits. The minimum is 4 pt; text that does not fit then is clipped and reported.</item>
///   <item>A comb field has one character centred in each of its /MaxLen cells.</item>
/// </list>
/// </summary>
internal static class TextAppearance
{
    /// <summary>The padding between the border and the text, in points.</summary>
    internal const double Padding = 2;

    /// <summary>The smallest auto-size font size, in points.</summary>
    internal const double MinimumAutoSize = 4;

    /// <summary>The largest font size auto-size gives multiline text, in points.</summary>
    internal const double MultilineAutoStart = 12;

    /// <summary>The step by which auto-size shrinks multiline text, in points.</summary>
    internal const double AutoStep = 0.5;

    /// <summary>The smallest line pitch, in em (the line height of fonts whose ascent and descent are tighter).</summary>
    internal const double MinimumLineFactor = 1.15;

    /// <summary>
    /// The form XObject of one widget. <paramref name="overflow"/> is set when drawn text leaves the clip (the inside of
    /// the border) or comb characters have no cell. The fonts are bound through <paramref name="fonts"/> (a fallback
    /// font's object exists only once the save ends). <paramref name="pressed"/> draws the down appearance's background;
    /// <paramref name="markedContent"/> false leaves out the /Tx marked content (a push button's caption is not field text).
    /// </summary>
    internal static CosStream Build(WidgetGeometry geometry, TextLayout layout, FontPlan plan, TextFormat format, AppearanceFontProvider fonts, out bool overflow, bool pressed = false, bool markedContent = true)
    {
        var content = new ContentBuilder();
        geometry.DrawBackgroundAndBorder(content, background: pressed ? geometry.PressedBackground : null);
        if (markedContent)
        {
            content.BeginMarkedContentTx();
        }

        var used = new List<AppearanceFont>();
        overflow = false;
        var inner = geometry.Inner;
        var box = (X: inner.X + Padding, Y: inner.Y + Padding, Width: inner.Width - (2 * Padding), Height: inner.Height - (2 * Padding));
        if (plan.Text.Length > 0 && inner.Width > 0 && inner.Height > 0)
        {
            content.Save().Rectangle(inner.X, inner.Y, inner.Width, inner.Height).Clip();
            content.BeginText().SetFill(format.Color);
            var writer = new TextWriter(content, used);
            var (ascent, descent) = Extent(plan);
            if (format.CombCells is { } cells)
            {
                overflow = DrawComb(writer, layout, plan, format, inner, box, cells, ascent, descent);
            }
            else if (format.Multiline)
            {
                overflow = DrawMultiline(writer, layout, format, inner, box, ascent, descent);
            }
            else
            {
                overflow = DrawSingleLine(writer, layout, format, inner, box, ascent, descent);
            }

            content.EndText().Restore();
        }

        if (markedContent)
        {
            content.EndMarkedContent();
        }

        return FormXObject(content, geometry, used, fonts);
    }

    /// <summary>
    /// The form XObject of an appearance (§8.10, §12.5.5): the content, a /BBox of the widget's box, the /Matrix of
    /// /MK /R and the /Resources /Font of <paramref name="used"/>, bound through <paramref name="fonts"/>.
    /// </summary>
    internal static CosStream FormXObject(ContentBuilder content, WidgetGeometry geometry, IEnumerable<AppearanceFont> used, AppearanceFontProvider fonts)
    {
        var fontResources = new CosDictionary();
        foreach (var font in used.Distinct())
        {
            fonts.Bind(fontResources, font);
        }

        var stream = new CosStream(content.ToArray());
        var dict = stream.Dictionary;
        dict[CosNames.Type] = CosNames.XObject;
        dict[CosNames.Subtype] = FormSubtype;
        dict[BBox] = CosArray.OfReals(0, 0, geometry.Width, geometry.Height);
        if (geometry.Matrix is { } matrix)
        {
            dict[Matrix] = CosArray.OfReals(matrix);
        }

        dict[CosNames.Resources] = new CosDictionary { [CosNames.Font] = fontResources };
        return stream;
    }

    private static readonly CosName FormSubtype = CosName.Get("Form");
    private static readonly CosName BBox = CosName.Get("BBox");
    private static readonly CosName Matrix = CosName.Get("Matrix");

    /// <summary>The highest ascent and lowest descent (1/1000 em) of the fonts the text uses; the main font's for empty text.</summary>
    internal static (double Ascent, double Descent) Extent(FontPlan plan)
    {
        var fonts = plan.FontAt.Length == 0 ? [plan.Primary] : plan.FontAt.Distinct().ToArray();
        var ascent = fonts.Max(f => f.Ascent);
        var descent = fonts.Min(f => f.Descent);
        if (ascent - descent <= 0)
        {
            (ascent, descent) = (750, -250);
        }

        return (ascent, descent);
    }

    private static bool DrawSingleLine(
        TextWriter writer,
        TextLayout layout,
        TextFormat format,
        (double X, double Y, double Width, double Height) clip,
        (double X, double Y, double Width, double Height) box,
        double ascent,
        double descent)
    {
        var line = layout.Unwrapped()[0];
        var size = format.FontSize;
        if (size <= 0)
        {
            var byHeight = box.Height * 1000 / (ascent - descent);
            var byWidth = line.WidthEm > 0 ? box.Width * 1000 / line.WidthEm : double.PositiveInfinity;
            size = Math.Max(MinimumAutoSize, Math.Min(byHeight, byWidth));
        }

        var baseline = box.Y + (box.Height / 2) - ((ascent + descent) / 2 * size / 1000);
        var width = line.WidthEm * size / 1000;
        var x = Align(format.Quadding, box.X, box.Width, width);
        var runs = layout.VisualRuns(line);
        writer.Line(runs, x, baseline, size);
        return runs.Count > 0 && Outside(clip, x, width, baseline, ascent, descent, size);
    }

    private static bool DrawMultiline(
        TextWriter writer,
        TextLayout layout,
        TextFormat format,
        (double X, double Y, double Width, double Height) clip,
        (double X, double Y, double Width, double Height) box,
        double ascent,
        double descent)
    {
        var factor = Math.Max(MinimumLineFactor, (ascent - descent) / 1000);
        double Needed(int count, double size) => ((count - 1) * factor * size) + ((ascent - descent) * size / 1000);

        var size = format.FontSize;
        IReadOnlyList<TextLine> lines;
        if (size > 0)
        {
            lines = layout.Wrap(Math.Max(0, box.Width) * 1000 / size);
        }
        else
        {
            size = MultilineAutoStart;
            lines = layout.Wrap(Math.Max(0, box.Width) * 1000 / size);
            while (size > MinimumAutoSize && Needed(lines.Count, size) > box.Height)
            {
                size = Math.Max(MinimumAutoSize, size - AutoStep);
                lines = layout.Wrap(Math.Max(0, box.Width) * 1000 / size);
            }
        }

        var overflow = false;
        var baseline = box.Y + box.Height - (ascent * size / 1000);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];

            // A line whose top is below the clip is not visible, nor is any after it: they are not drawn, so the
            // appearance stays small however long the value is. Any text among them overflows.
            if (baseline + (ascent * size / 1000) < clip.Y)
            {
                for (var rest = i; rest < lines.Count && !overflow; rest++)
                {
                    overflow = layout.VisualRuns(lines[rest]).Count > 0;
                }

                break;
            }

            var width = line.WidthEm * size / 1000;
            var x = Align(format.Quadding, box.X, box.Width, width);
            var runs = layout.VisualRuns(line);
            writer.Line(runs, x, baseline, size);
            overflow |= runs.Count > 0 && Outside(clip, x, width, baseline, ascent, descent, size);
            baseline -= factor * size;
        }

        return overflow;
    }

    private static bool DrawComb(
        TextWriter writer,
        TextLayout layout,
        FontPlan plan,
        TextFormat format,
        (double X, double Y, double Width, double Height) inner,
        (double X, double Y, double Width, double Height) box,
        int cells,
        double ascent,
        double descent)
    {
        // One character (with its marks) per cell, in logical order; the cells span the inside of the border.
        var characters = new List<(int Start, int End)>();
        var text = plan.Text;
        for (var i = 0; i < text.Length;)
        {
            var end = i + System.Globalization.StringInfo.GetNextTextElementLength(text, i);
            characters.Add((i, end));
            i = end;
        }

        var cellWidth = inner.Width / cells;
        var size = format.FontSize;
        if (size <= 0)
        {
            var widest = characters.Count == 0 ? 0 : characters.Max(c => layout.MeasureEm(c.Start, c.End));
            var byHeight = box.Height * 1000 / (ascent - descent);
            var byWidth = widest > 0 ? cellWidth * 1000 / widest : double.PositiveInfinity;
            size = Math.Max(MinimumAutoSize, Math.Min(byHeight, byWidth));
        }

        // Characters past the last cell are not drawn at all.
        var overflow = characters.Count > cells;
        var baseline = box.Y + (box.Height / 2) - ((ascent + descent) / 2 * size / 1000);
        for (var cell = 0; cell < Math.Min(cells, characters.Count); cell++)
        {
            var (start, end) = characters[cell];
            var width = layout.MeasureEm(start, end) * size / 1000;
            var x = inner.X + (cell * cellWidth) + ((cellWidth - width) / 2);
            var runs = layout.VisualRuns(new TextLine(start, end, 0));
            writer.Line(runs, x, baseline, size);
            overflow |= runs.Count > 0 && Outside(inner, x, width, baseline, ascent, descent, size);
        }

        return overflow;
    }

    /// <summary>
    /// True when text drawn from (<paramref name="x"/>, <paramref name="baseline"/>), <paramref name="width"/> points
    /// wide and spanning the font's ascent and descent, leaves the clip rectangle: that part is cut off.
    /// </summary>
    private static bool Outside((double X, double Y, double Width, double Height) clip, double x, double width, double baseline, double ascent, double descent, double size)
    {
        const double tolerance = 0.001;
        return x < clip.X - tolerance
            || x + width > clip.X + clip.Width + tolerance
            || baseline + (descent * size / 1000) < clip.Y - tolerance
            || baseline + (ascent * size / 1000) > clip.Y + clip.Height + tolerance;
    }

    /// <summary>The x of a line of <paramref name="width"/> points by /Q (§12.7.4.3).</summary>
    internal static double Align(int quadding, double x, double boxWidth, double width) => quadding switch
    {
        1 => x + ((boxWidth - width) / 2),
        2 => x + boxWidth - width,
        _ => x,
    };

    /// <summary>Writes positioned glyph runs inside BT … ET, switching fonts only when needed.</summary>
    internal sealed class TextWriter(ContentBuilder content, List<AppearanceFont> used)
    {
        private double _x;
        private double _y;
        private AppearanceFont? _font;
        private double _size;

        /// <summary>Moves to (<paramref name="x"/>, <paramref name="baseline"/>) and shows the runs one after the other.</summary>
        internal void Line(IReadOnlyList<GlyphRun> runs, double x, double baseline, double size)
        {
            if (runs.Count == 0)
            {
                return;
            }

            content.MoveText(x - _x, baseline - _y);
            (_x, _y) = (x, baseline);
            foreach (var run in runs)
            {
                if (!ReferenceEquals(run.Font, _font) || size != _size)
                {
                    content.Font(run.Font.ResourceName, size);
                    (_font, _size) = (run.Font, size);
                    used.Add(run.Font);
                }

                if (run.Codes is { } codes)
                {
                    content.ShowBytes(codes);
                }
                else
                {
                    content.ShowShaped(run.Shaped!, size);
                }
            }
        }
    }
}
