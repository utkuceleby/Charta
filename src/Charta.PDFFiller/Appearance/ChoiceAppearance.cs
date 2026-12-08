using Charta.Cos;
using Charta.PDFFiller.Filling;
using Charta.PDFFiller.Model;

namespace Charta.PDFFiller.Appearance;

/// <summary>
/// The appearances of combo boxes and list boxes (ISO 32000-2 §12.7.5.4, §12.7.4.3). The text goes through
/// the same fonts, fallback and layout as a text field's.
/// <list type="bullet">
///   <item><b>Combo box.</b> The display text of the selected option (the /V export value's /Opt entry), or /V itself for
///     the free text of an editable box, as one line exactly as a text field lays it out (/Q, auto-size and the
///     overflow clip included).</item>
///   <item><b>List box.</b> The rows from /TI (the top index, default 0) down, one line each, as many as fit. A row is
///     <see cref="RowFactor"/> times the font size high; the font size is the /DA size, or
///     <see cref="ListAutoSize"/> when that is 0 (a list does not shrink to fit, as in the common viewers). Each
///     selected row, found through /V (else /I), is painted <see cref="Highlight"/> behind its text. A row wider than
///     the box is clipped.</item>
/// </list>
/// </summary>
internal sealed class ChoiceAppearance(AppearancePass pass, AppearanceFontProvider fonts)
{
    /// <summary>The font size of a list box whose /DA size is 0, in points.</summary>
    internal const double ListAutoSize = 12;

    /// <summary>The height of a list row in font sizes (the same factor as a text line's minimum pitch).</summary>
    internal const double RowFactor = TextAppearance.MinimumLineFactor;

    /// <summary>The colour behind a selected row: <c>0.600006 0.756866 0.854904 rg</c>, the common viewer convention.</summary>
    internal static readonly ColorSpec Highlight = new(ColorKind.Rgb, [0.600006, 0.756866, 0.854904]);

    /// <summary>Draws a combo box's selected text on each of its widgets.</summary>
    internal void Combo(FieldNode node)
    {
        var form = pass.Form;
        var options = ChoiceField.ReadOptions(form, node, null);
        var value = node.V is CosArray { Count: > 0 } array ? form.Reader.Resolve(array.Items[0]) : node.V;
        var text = form.TextOf(value) ?? string.Empty;

        // The export value's entry shows its display text; any other value (an editable box) shows itself.
        var index = options.FindIndex(o => string.Equals(o.ExportValue, text, StringComparison.Ordinal));
        var shown = index >= 0 ? options[index].DisplayText : text;
        pass.DrawText(node, fonts, AppearancePass.DisplayText(shown, multiline: false, password: false), multiline: false, comb: null, style: null);
    }

    /// <summary>Draws a list box's visible rows, the selected ones highlighted, on each of its widgets.</summary>
    internal void List(FieldNode node)
    {
        var form = pass.Form;
        var name = node.FullName;
        var options = ChoiceField.ReadOptions(form, node, null, out var rawIndices);
        var selected = Selected(node, options, rawIndices);

        // /TI numbers the raw /Opt array like /I does; the first shown option at or after it is the top row.
        var rawTop = CosValues.AsInt(node.Inherited(FieldKeys.TI)) ?? 0;
        var topPosition = rawIndices.FindIndex(raw => raw >= rawTop);
        var top = Math.Clamp(topPosition < 0 ? options.Count : topPosition, 0, Math.Max(0, options.Count - 1));
        var daString = node.DA ?? AppearancePass.DefaultDa;
        var da = pass.ParseDa(node, daString);
        var size = da.Size > 0 ? da.Size : ListAutoSize;
        var color = da.Color ?? ColorSpec.Black;
        var quadding = Math.Clamp(node.Q, 0, 2);
        var rowHeight = size * RowFactor;
        var rows = new Dictionary<int, (FontPlan Plan, TextLayout Layout)>();

        foreach (var widget in node.Widgets)
        {
            var geometry = WidgetGeometry.Read(form.Reader, widget);
            if (geometry.IsEmpty)
            {
                pass.Skipped(node);
                continue;
            }

            var content = new ContentBuilder();
            geometry.DrawBackgroundAndBorder(content);
            content.BeginMarkedContentTx();
            var used = new List<AppearanceFont>();
            var inner = geometry.Inner;
            if (options.Count > 0 && inner.Width > 0 && inner.Height > 0)
            {
                var visible = VisibleRows(top, options.Count, inner.Height, rowHeight);
                content.Save().Rectangle(inner.X, inner.Y, inner.Width, inner.Height).Clip();

                // The highlights are paths, so they come before the text object that draws every row.
                foreach (var row in visible.Where(selected.Contains))
                {
                    content.SetFill(Highlight).Rectangle(inner.X, RowBottom(inner, row - top, rowHeight), inner.Width, rowHeight).Fill();
                }

                content.BeginText().SetFill(color);
                var writer = new TextAppearance.TextWriter(content, used);
                foreach (var row in visible)
                {
                    if (!rows.TryGetValue(row, out var laidOut))
                    {
                        var text = AppearancePass.DisplayText(options[row].DisplayText, multiline: false, password: false);
                        var plan = fonts.Plan(name, text, da.FontResource, null);
                        laidOut = (plan, new TextLayout(plan, multiline: false));
                        rows[row] = laidOut;
                    }

                    var line = laidOut.Layout.Unwrapped()[0];
                    var (ascent, descent) = TextAppearance.Extent(laidOut.Plan);
                    var bottom = RowBottom(inner, row - top, rowHeight);
                    var baseline = bottom + (rowHeight / 2) - ((ascent + descent) / 2 * size / 1000);
                    var x = TextAppearance.Align(quadding, inner.X + TextAppearance.Padding, inner.Width - (2 * TextAppearance.Padding), line.WidthEm * size / 1000);
                    writer.Line(laidOut.Layout.VisualRuns(line), x, baseline, size);
                }

                content.EndText().Restore();
            }

            content.EndMarkedContent();
            pass.Install(node, widget, TextAppearance.FormXObject(content, geometry, used, fonts));
        }

        var plans = rows.Values.Select(r => r.Plan).ToList();
        pass.Report(name, plans);
        if (plans.FirstOrDefault(p => p.Substitute is not null) is { } substituted)
        {
            pass.SwitchDaFont(node, fonts, substituted, daString);
        }
    }

    /// <summary>The indices of the rows from <paramref name="top"/> that are at least partly inside a box <paramref name="height"/> high.</summary>
    private static List<int> VisibleRows(int top, int count, double height, double rowHeight)
    {
        var rows = new List<int>();
        for (var row = top; row < count && (row - top) * rowHeight < height; row++)
        {
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>The bottom edge of the <paramref name="position"/>-th row from the top of the box inside the border.</summary>
    private static double RowBottom((double X, double Y, double Width, double Height) inner, int position, double rowHeight) =>
        inner.Y + inner.Height - ((position + 1) * rowHeight);

    /// <summary>
    /// The indices of the selected options: each /V value's entry (export value first, then display text, the first entry
    /// of either), else the entries /I names when the field has no /V (it counts the raw /Opt array, so an index is
    /// translated through <paramref name="rawIndices"/>, the raw position of each option, in ascending order, so each
    /// lookup is a binary search).
    /// </summary>
    private HashSet<int> Selected(FieldNode node, List<ChoiceOption> options, List<int> rawIndices)
    {
        var form = pass.Form;
        var selected = new HashSet<int>();
        var value = node.V;
        if (value is null)
        {
            if (node.Inherited(FieldKeys.I) is CosArray indices)
            {
                foreach (var item in indices.Items)
                {
                    if (CosValues.AsInt(form.Reader.Resolve(item)) is { } raw && rawIndices.BinarySearch(raw) is var index and >= 0)
                    {
                        selected.Add(index);
                    }
                }
            }

            return selected;
        }

        var values = value is CosArray array
            ? array.Items.Select(i => form.TextOf(i)).ToList()
            : [form.TextOf(value)];
        var lookup = new ChoiceOptionIndex(options);
        foreach (var text in values)
        {
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            var index = lookup.IndexOf(text);
            if (index >= 0)
            {
                selected.Add(index);
            }
        }

        return selected;
    }
}
