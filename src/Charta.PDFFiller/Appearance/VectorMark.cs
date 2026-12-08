namespace Charta.PDFFiller.Appearance;

/// <summary>
/// The mark of a check box or radio button drawn as a path, with no font: used when the input
/// declares PDF/A, where the ZapfDingbats glyph cannot be used because the standard font is not embedded (ISO 19005
/// requires every font to be embedded). The /MK /CA codes of the usual styles (ISO 32000-2 §12.5.6.19 Table 192; the
/// codes Acrobat writes) map to these shapes:
/// <list type="bullet">
///   <item><c>4</c> and <c>3</c> (check): a stroked tick;</item>
///   <item><c>5</c> to <c>8</c> (cross): two stroked diagonals;</item>
///   <item><c>l</c> (circle): a filled circle of four Bézier curves;</item>
///   <item><c>u</c> (diamond), <c>n</c> (square) and <c>H</c> (star): filled polygons;</item>
///   <item>any other code: the tick.</item>
/// </list>
/// The shape fills the glyph's ink box as the mark placement sized and centred it, so it has the size and position the
/// glyph would have had; strokes are inset by half their width so nothing leaves the box.
/// </summary>
internal static class VectorMark
{
    /// <summary>The stroke width as a share of the box's smaller side.</summary>
    private const double StrokeShare = 0.15;

    private enum Shape
    {
        Check,
        Cross,
        Circle,
        Diamond,
        Square,
        Star,
    }

    /// <summary>Draws the shape for <paramref name="code"/> into the box (x, y, width, height) in <paramref name="color"/>.</summary>
    internal static void Draw(ContentBuilder content, byte code, (double X, double Y, double Width, double Height) box, ColorSpec color)
    {
        var (x, y, width, height) = box;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var shape = ShapeOf(code);
        content.Save();
        switch (shape)
        {
            case Shape.Check or Shape.Cross:
                var lineWidth = Math.Min(width, height) * StrokeShare;
                var inset = lineWidth / 2;
                double x0 = x + inset, y0 = y + inset, w = width - lineWidth, h = height - lineWidth;
                content.SetStroke(color).LineWidth(lineWidth).LineCap(1).LineJoin(1);
                if (shape == Shape.Check)
                {
                    content.MoveTo(x0, y0 + (0.5 * h)).LineTo(x0 + (0.36 * w), y0).LineTo(x0 + w, y0 + h);
                }
                else
                {
                    content.MoveTo(x0, y0).LineTo(x0 + w, y0 + h).MoveTo(x0, y0 + h).LineTo(x0 + w, y0);
                }

                content.Stroke();
                break;
            case Shape.Circle:
                var radius = Math.Min(width, height) / 2;
                content.SetFill(color).Ellipse(x + (width / 2), y + (height / 2), radius, radius).Fill();
                break;
            case Shape.Diamond:
                content.SetFill(color);
                Polygon(content, [(x + (width / 2), y + height), (x + width, y + (height / 2)), (x + (width / 2), y), (x, y + (height / 2))]);
                content.Fill();
                break;
            case Shape.Square:
                content.SetFill(color);
                Polygon(content, [(x, y), (x + width, y), (x + width, y + height), (x, y + height)]);
                content.Fill();
                break;
            default:
                content.SetFill(color);
                Polygon(content, StarPoints(x + (width / 2), y + (height / 2), Math.Min(width, height) / 2));
                content.Fill();
                break;
        }

        content.Restore();
    }

    private static Shape ShapeOf(byte code) => code switch
    {
        (byte)'5' or (byte)'6' or (byte)'7' or (byte)'8' => Shape.Cross,
        (byte)'l' => Shape.Circle,
        (byte)'u' => Shape.Diamond,
        (byte)'n' => Shape.Square,
        (byte)'H' => Shape.Star,
        _ => Shape.Check,
    };

    private static void Polygon(ContentBuilder content, (double X, double Y)[] points)
    {
        content.MoveTo(points[0].X, points[0].Y);
        for (var i = 1; i < points.Length; i++)
        {
            content.LineTo(points[i].X, points[i].Y);
        }

        content.ClosePath();
    }

    /// <summary>A five-pointed star (a regular pentagram's outline, inner radius 0.382 of the outer) pointing up.</summary>
    private static (double X, double Y)[] StarPoints(double cx, double cy, double radius)
    {
        const double InnerShare = 0.381966;
        var points = new (double X, double Y)[10];
        for (var i = 0; i < 10; i++)
        {
            var r = i % 2 == 0 ? radius : radius * InnerShare;
            var angle = (Math.PI / 2) + (i * Math.PI / 5);
            points[i] = (cx + (r * Math.Cos(angle)), cy + (r * Math.Sin(angle)));
        }

        return points;
    }
}
