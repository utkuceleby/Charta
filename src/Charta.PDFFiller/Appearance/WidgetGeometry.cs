using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Appearance;

/// <summary>The border style of a widget (/BS /S, ISO 32000-2 Table 168).</summary>
internal enum BorderStyle
{
    Solid,
    Dashed,
    Beveled,
    Inset,
    Underline,
}

/// <summary>
/// Where a widget's appearance is drawn (ISO 32000-2 §12.5.5, §12.5.6.19): the form XObject's box in the widget's own
/// rotated space, the /Matrix that turns it by /MK /R, the border and the colours of /MK. The page's /Rotate plays no
/// part: it turns the page, not the widget's appearance.
/// </summary>
internal sealed class WidgetGeometry
{
    private static readonly CosName R = CosName.Get("R");
    private static readonly CosName BG = CosName.Get("BG");
    private static readonly CosName BC = CosName.Get("BC");
    private static readonly CosName BS = CosName.Get("BS");
    private static readonly CosName W = CosName.Get("W");
    private static readonly CosName S = CosName.Get("S");
    private static readonly CosName D = CosName.Get("D");
    private static readonly CosName B = CosName.Get("B");
    private static readonly CosName I = CosName.Get("I");
    private static readonly CosName U = CosName.Get("U");
    private static readonly CosName Border = CosName.Get("Border");

    private WidgetGeometry()
    {
    }

    /// <summary>The /MK /R rotation: 0, 90, 180 or 270 degrees counterclockwise.</summary>
    internal int Rotation { get; private init; }

    /// <summary>The width of the form XObject's /BBox (the rectangle's height when turned by 90 or 270 degrees).</summary>
    internal double Width { get; private init; }

    /// <summary>The height of the form XObject's /BBox.</summary>
    internal double Height { get; private init; }

    /// <summary>The /Matrix that maps the box onto the rectangle, or null when the widget is not rotated.</summary>
    internal double[]? Matrix { get; private init; }

    /// <summary>The background colour (/MK /BG), or null for none.</summary>
    internal ColorSpec? Background { get; private init; }

    /// <summary>The border colour (/MK /BC), or null for no border.</summary>
    internal ColorSpec? BorderColor { get; private init; }

    /// <summary>The border width drawn: /BS /W (else /Border's third entry, else 1) when there is a border colour, else 0.</summary>
    internal double BorderWidth { get; private init; }

    /// <summary>The border style.</summary>
    internal BorderStyle BorderStyle { get; private init; }

    /// <summary>The dash pattern of a dashed border (/BS /D, default [3]).</summary>
    internal IReadOnlyList<double> DashPattern { get; private init; } = [3];

    /// <summary>True when the rectangle has no area, so no appearance can be drawn.</summary>
    internal bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>
    /// The box inside the border: the border width in from each edge, twice that for the beveled and inset styles,
    /// which draw a second band inside the border (§12.5.4).
    /// </summary>
    internal (double X, double Y, double Width, double Height) Inner
    {
        get
        {
            var inset = BorderStyle is BorderStyle.Beveled or BorderStyle.Inset ? 2 * BorderWidth : BorderWidth;
            return (inset, inset, Math.Max(0, Width - (2 * inset)), Math.Max(0, Height - (2 * inset)));
        }
    }

    /// <summary>Reads the geometry of a widget; its /Rect is already normalised by the field model.</summary>
    internal static WidgetGeometry Read(PdfDocumentReader reader, WidgetInfo widget)
    {
        var dict = widget.Dict;
        var rectWidth = widget.Rect[2] - widget.Rect[0];
        var rectHeight = widget.Rect[3] - widget.Rect[1];
        if (!double.IsFinite(rectWidth) || !double.IsFinite(rectHeight))
        {
            rectWidth = rectHeight = 0;
        }

        var mk = reader.Resolve(dict.Get(FieldKeys.MK) ?? CosNull.Instance) as CosDictionary;
        var rotation = NormaliseRotation(CosValues.AsNumber(Resolve(reader, mk?.Get(R))));
        var turned = rotation is 90 or 270;
        var width = turned ? rectHeight : rectWidth;
        var height = turned ? rectWidth : rectHeight;

        var borderColor = ColorSpec.FromArray(Resolve(reader, mk?.Get(BC)) as CosArray, reader.Resolve);
        var bs = Resolve(reader, dict.Get(BS)) as CosDictionary;
        var styleName = Resolve(reader, bs?.Get(S)) as CosName;
        var style = styleName is null ? BorderStyle.Solid
            : styleName.Equals(D) ? BorderStyle.Dashed
            : styleName.Equals(B) ? BorderStyle.Beveled
            : styleName.Equals(I) ? BorderStyle.Inset
            : styleName.Equals(U) ? BorderStyle.Underline
            : BorderStyle.Solid;
        var borderWidth = CosValues.AsNumber(Resolve(reader, bs?.Get(W)))
            ?? (Resolve(reader, dict.Get(Border)) is CosArray { Count: >= 3 } border ? CosValues.AsNumber(Resolve(reader, border.Items[2])) : null)
            ?? 1;
        if (!double.IsFinite(borderWidth) || borderWidth < 0 || borderColor is null)
        {
            borderWidth = 0;
        }

        // A border can take at most a quarter of the smaller side, so the inside never inverts.
        borderWidth = Math.Min(borderWidth, Math.Max(0, Math.Min(width, height) / 4));

        return new WidgetGeometry
        {
            Rotation = rotation,
            Width = Math.Max(0, width),
            Height = Math.Max(0, height),
            Matrix = rotation switch
            {
                90 => [0, 1, -1, 0, rectWidth, 0],
                180 => [-1, 0, 0, -1, rectWidth, rectHeight],
                270 => [0, -1, 1, 0, 0, rectHeight],
                _ => null,
            },
            Background = ColorSpec.FromArray(Resolve(reader, mk?.Get(BG)) as CosArray, reader.Resolve),
            BorderColor = borderColor,
            BorderWidth = borderWidth,
            BorderStyle = style,
            DashPattern = DashOf(reader, bs),
        };
    }

    /// <summary>
    /// The background of a button's down appearance (/AP /D): the background colour darkened to three quarters, or light
    /// grey (0.75) when there is none; the convention of the common viewers.
    /// </summary>
    internal ColorSpec PressedBackground => Background?.Darker(0.75) ?? new ColorSpec(ColorKind.Gray, [0.75]);

    /// <summary>
    /// Draws the background and the border (§12.5.4, §12.5.6.19) into <paramref name="content"/>. With
    /// <paramref name="ellipse"/> (a round radio button) both follow the ellipse inscribed in the box, solid or dashed.
    /// <paramref name="background"/> replaces /MK /BG (the down appearance's).
    /// </summary>
    internal void DrawBackgroundAndBorder(ContentBuilder content, bool ellipse = false, ColorSpec? background = null)
    {
        background ??= Background;
        if (background is not null)
        {
            content.SetFill(background);
            if (ellipse)
            {
                content.Ellipse(Width / 2, Height / 2, Width / 2, Height / 2);
            }
            else
            {
                content.Rectangle(0, 0, Width, Height);
            }

            content.Fill();
        }

        if (BorderColor is not { } color || BorderWidth <= 0)
        {
            return;
        }

        var bw = BorderWidth;
        if (ellipse)
        {
            content.Save().SetStroke(color).LineWidth(bw);
            if (BorderStyle == BorderStyle.Dashed)
            {
                content.Dash(DashPattern);
            }

            content.Ellipse(Width / 2, Height / 2, Math.Max(0, (Width - bw) / 2), Math.Max(0, (Height - bw) / 2)).Stroke().Restore();
            return;
        }

        switch (BorderStyle)
        {
            case BorderStyle.Underline:
                content.SetStroke(color).LineWidth(bw).MoveTo(0, bw / 2).LineTo(Width, bw / 2).Stroke();
                return;
            case BorderStyle.Dashed:
                content.Save().SetStroke(color).LineWidth(bw).Dash(DashPattern)
                    .Rectangle(bw / 2, bw / 2, Width - bw, Height - bw).Stroke().Restore();
                return;
            default:
                content.SetStroke(color).LineWidth(bw).Rectangle(bw / 2, bw / 2, Width - bw, Height - bw).Stroke();
                break;
        }

        if (BorderStyle is BorderStyle.Beveled or BorderStyle.Inset)
        {
            // The band inside the border: light at the top left and dark at the bottom right for beveled, two greys for inset.
            var light = BorderStyle == BorderStyle.Beveled ? new ColorSpec(ColorKind.Gray, [1]) : new ColorSpec(ColorKind.Gray, [0.5]);
            var dark = BorderStyle == BorderStyle.Beveled
                ? background?.Darker(0.5) ?? new ColorSpec(ColorKind.Gray, [0.5])
                : new ColorSpec(ColorKind.Gray, [0.75]);
            double o = bw, i = 2 * bw, w = Width, h = Height;
            content.SetFill(light)
                .MoveTo(o, o).LineTo(o, h - o).LineTo(w - o, h - o).LineTo(w - i, h - i).LineTo(i, h - i).LineTo(i, i).ClosePath().Fill();
            content.SetFill(dark)
                .MoveTo(w - o, h - o).LineTo(w - o, o).LineTo(o, o).LineTo(i, i).LineTo(w - i, i).LineTo(w - i, h - i).ClosePath().Fill();
        }
    }

    private static CosValue? Resolve(PdfDocumentReader reader, CosValue? value) => value is null ? null : reader.Resolve(value);

    private static int NormaliseRotation(double? degrees)
    {
        if (degrees is not { } value || !double.IsFinite(value))
        {
            return 0;
        }

        // Only multiples of 90 are meaningful (§12.5.6.19); anything else is read as no rotation.
        var rounded = Math.Round(value);
        if (rounded != value || rounded % 90 != 0)
        {
            return 0;
        }

        return (int)(((rounded % 360) + 360) % 360);
    }

    private static double[] DashOf(PdfDocumentReader reader, CosDictionary? bs)
    {
        if (Resolve(reader, bs?.Get(D)) is CosArray { Count: > 0 } array)
        {
            var values = new List<double>(array.Count);
            foreach (var item in array.Items)
            {
                if (CosValues.AsNumber(reader.Resolve(item)) is { } n && double.IsFinite(n) && n >= 0)
                {
                    values.Add(n);
                }
            }

            if (values.Count > 0 && values.Any(v => v > 0))
            {
                return [.. values];
            }
        }

        return [3];
    }
}
