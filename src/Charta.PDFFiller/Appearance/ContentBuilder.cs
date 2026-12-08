using System.Text;
using Charta.Cos;
using Charta.Fonts;

namespace Charta.PDFFiller.Appearance;

/// <summary>
/// Writes the operators of an appearance stream's content (ISO 32000-2 §8.2, Annex A): graphics state, paths, colour,
/// marked content and text. Numbers are written as <see cref="CosReal.Format"/> writes them, so output is deterministic.
/// One operator per line.
/// </summary>
internal sealed class ContentBuilder
{
    private readonly StringBuilder _sb = new();

    /// <summary><c>/Tx BMC</c>: begins the marked-content sequence viewers hand to their editor (§12.7.4.3).</summary>
    internal ContentBuilder BeginMarkedContentTx() => Line("/Tx BMC");

    /// <summary><c>EMC</c>.</summary>
    internal ContentBuilder EndMarkedContent() => Line("EMC");

    /// <summary><c>q</c>.</summary>
    internal ContentBuilder Save() => Line("q");

    /// <summary><c>Q</c>.</summary>
    internal ContentBuilder Restore() => Line("Q");

    /// <summary><c>x y w h re</c>.</summary>
    internal ContentBuilder Rectangle(double x, double y, double width, double height) =>
        Line($"{N(x)} {N(y)} {N(width)} {N(height)} re");

    /// <summary><c>x y m</c>.</summary>
    internal ContentBuilder MoveTo(double x, double y) => Line($"{N(x)} {N(y)} m");

    /// <summary><c>x y l</c>.</summary>
    internal ContentBuilder LineTo(double x, double y) => Line($"{N(x)} {N(y)} l");

    /// <summary><c>x1 y1 x2 y2 x3 y3 c</c>: a cubic Bézier curve from the current point.</summary>
    internal ContentBuilder CurveTo(double x1, double y1, double x2, double y2, double x3, double y3) =>
        Line($"{N(x1)} {N(y1)} {N(x2)} {N(y2)} {N(x3)} {N(y3)} c");

    /// <summary>An ellipse centred on (<paramref name="cx"/>, <paramref name="cy"/>) as four Bézier curves (closed subpath).</summary>
    internal ContentBuilder Ellipse(double cx, double cy, double rx, double ry)
    {
        // The usual four-curve approximation of a quarter ellipse: control points at 0.5523 of the radius.
        const double k = 0.5522847498;
        double ox = rx * k, oy = ry * k;
        return MoveTo(cx + rx, cy)
            .CurveTo(cx + rx, cy + oy, cx + ox, cy + ry, cx, cy + ry)
            .CurveTo(cx - ox, cy + ry, cx - rx, cy + oy, cx - rx, cy)
            .CurveTo(cx - rx, cy - oy, cx - ox, cy - ry, cx, cy - ry)
            .CurveTo(cx + ox, cy - ry, cx + rx, cy - oy, cx + rx, cy)
            .ClosePath();
    }

    /// <summary><c>h</c>: closes the subpath.</summary>
    internal ContentBuilder ClosePath() => Line("h");

    /// <summary><c>f</c>: fills the path (non-zero winding).</summary>
    internal ContentBuilder Fill() => Line("f");

    /// <summary><c>S</c>: strokes the path.</summary>
    internal ContentBuilder Stroke() => Line("S");

    /// <summary><c>W n</c>: intersects the clip with the path and ends it.</summary>
    internal ContentBuilder Clip() => Line("W").Line("n");

    /// <summary><c>n</c>: ends the path without painting.</summary>
    internal ContentBuilder EndPath() => Line("n");

    /// <summary>The fill colour: <c>g</c>, <c>rg</c> or <c>k</c>.</summary>
    internal ContentBuilder SetFill(ColorSpec color) => Color(color, stroke: false);

    /// <summary>The stroke colour: <c>G</c>, <c>RG</c> or <c>K</c>.</summary>
    internal ContentBuilder SetStroke(ColorSpec color) => Color(color, stroke: true);

    /// <summary><c>w</c>.</summary>
    internal ContentBuilder LineWidth(double width) => Line($"{N(width)} w");

    /// <summary><c>n J</c>: the line cap style (§8.4.3.3; 1 is round).</summary>
    internal ContentBuilder LineCap(int style) => Line($"{style.ToString(System.Globalization.CultureInfo.InvariantCulture)} J");

    /// <summary><c>n j</c>: the line join style (§8.4.3.4; 1 is round).</summary>
    internal ContentBuilder LineJoin(int style) => Line($"{style.ToString(System.Globalization.CultureInfo.InvariantCulture)} j");

    /// <summary><c>[d1 d2 …] phase d</c>.</summary>
    internal ContentBuilder Dash(IReadOnlyList<double> pattern, double phase = 0) =>
        Line($"[{string.Join(' ', pattern.Select(N))}] {N(phase)} d");

    /// <summary><c>BT</c>.</summary>
    internal ContentBuilder BeginText() => Line("BT");

    /// <summary><c>ET</c>.</summary>
    internal ContentBuilder EndText() => Line("ET");

    /// <summary><c>/name size Tf</c>.</summary>
    internal ContentBuilder Font(CosName resource, double size) => Line($"{DaParser.NameToken(resource)} {N(size)} Tf");

    /// <summary><c>x y Td</c>: moves to the start of the next line, relative to the current line start.</summary>
    internal ContentBuilder MoveText(double x, double y) => Line($"{N(x)} {N(y)} Td");

    /// <summary><c>(bytes) Tj</c> for a simple font's single-byte codes, as a literal string with escapes (§7.3.4.2).</summary>
    internal ContentBuilder ShowBytes(byte[] codes)
    {
        var sb = new StringBuilder("(");
        foreach (var b in codes)
        {
            switch (b)
            {
                case (byte)'(' or (byte)')' or (byte)'\\':
                    sb.Append('\\').Append((char)b);
                    break;
                case < 0x20 or > 0x7E:
                    sb.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
                    break;
                default:
                    sb.Append((char)b);
                    break;
            }
        }

        return Line(sb.Append(") Tj").ToString());
    }

    /// <summary>Shows shaped Identity-H glyphs: <c>&lt;hex&gt; Tj</c>, or a <c>TJ</c> array with kerning and mark offsets.</summary>
    internal ContentBuilder ShowShaped(ShapedText text, double size) => Line(text.ToTextOperator(size));

    /// <summary>The content bytes (ASCII).</summary>
    internal byte[] ToArray() => Encoding.ASCII.GetBytes(_sb.ToString());

    private static string N(double value) => CosReal.Format(value);

    private ContentBuilder Color(ColorSpec color, bool stroke)
    {
        var op = color.Kind switch
        {
            ColorKind.Gray => "g",
            ColorKind.Rgb => "rg",
            _ => "k",
        };
        return Line($"{string.Join(' ', color.Components.Select(N))} {(stroke ? op.ToUpperInvariant() : op)}");
    }

    private ContentBuilder Line(string op)
    {
        _sb.Append(op).Append('\n');
        return this;
    }
}
