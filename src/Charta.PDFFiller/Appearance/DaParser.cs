using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.Reading;

namespace Charta.PDFFiller.Appearance;

/// <summary>The colour space of a <see cref="ColorSpec"/>: DeviceGray, DeviceRGB or DeviceCMYK (ISO 32000-2 §8.6.4).</summary>
internal enum ColorKind
{
    Gray,
    Rgb,
    Cmyk,
}

/// <summary>A device colour: one, three or four components in 0..1.</summary>
internal sealed record ColorSpec(ColorKind Kind, double[] Components)
{
    /// <summary>Black in DeviceGray.</summary>
    internal static ColorSpec Black { get; } = new(ColorKind.Gray, [0]);

    /// <summary>
    /// The colour of an /MK /BG or /BC array (ISO 32000-2 Table 192): 1, 3 or 4 numbers give gray, RGB or CMYK; an empty
    /// or malformed array means transparent (null).
    /// </summary>
    internal static ColorSpec? FromArray(CosArray? array, Func<CosValue, CosValue> resolve)
    {
        if (array is null)
        {
            return null;
        }

        var kind = array.Count switch
        {
            1 => ColorKind.Gray,
            3 => ColorKind.Rgb,
            4 => ColorKind.Cmyk,
            _ => (ColorKind?)null,
        };
        if (kind is null)
        {
            return null;
        }

        var components = new double[array.Count];
        for (var i = 0; i < components.Length; i++)
        {
            switch (resolve(array.Items[i]))
            {
                case CosInteger n:
                    components[i] = Math.Clamp(n.Value, 0, 1);
                    break;
                case CosReal r when double.IsFinite(r.Value):
                    components[i] = Math.Clamp(r.Value, 0, 1);
                    break;
                default:
                    return null;
            }
        }

        return new ColorSpec(kind.Value, components);
    }

    /// <summary>An sRGB colour as DeviceRGB.</summary>
    internal static ColorSpec FromColor(Color color) => new(ColorKind.Rgb, [color.R / 255.0, color.G / 255.0, color.B / 255.0]);

    /// <summary>The colour scaled towards black by <paramref name="factor"/> (0..1), for the darker edge of a bevel.</summary>
    internal ColorSpec Darker(double factor) => Kind == ColorKind.Cmyk
        ? new ColorSpec(Kind, [.. Components.Take(3), 1 - ((1 - Components[3]) * factor)])
        : new ColorSpec(Kind, [.. Components.Select(c => c * factor)]);

    /// <inheritdoc />
    public bool Equals(ColorSpec? other) => other is not null && Kind == other.Kind && Components.AsSpan().SequenceEqual(other.Components);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Kind, Components.Length);
}

/// <summary>The parts of a /DA string the appearance uses.</summary>
/// <param name="FontResource">The font resource name of the last <c>Tf</c>, or null when there is none.</param>
/// <param name="Size">
/// The font size of the last <c>Tf</c>; 0 (auto-size) when there is none, and when it is over
/// <see cref="DaParser.MaxFontSize"/>.
/// </param>
/// <param name="Color">The colour of the last <c>g</c>, <c>rg</c> or <c>k</c>, or null when there is none.</param>
/// <param name="RejectedSize">
/// The size of the last <c>Tf</c> when it was over <see cref="DaParser.MaxFontSize"/> and auto-size was used instead
/// (see <see cref="DaParser.RejectedSizeDiagnostic"/>); otherwise null.
/// </param>
internal readonly record struct DefaultAppearance(CosName? FontResource, double Size, ColorSpec? Color, double? RejectedSize = null);

/// <summary>
/// Reads and rewrites the default appearance string of a variable-text field (ISO 32000-2 §12.7.4.3): the text font
/// operator <c>Tf</c> and the colour operators <c>g</c>, <c>rg</c> and <c>k</c>. Every other operator is ignored, and
/// malformed content ends the parse with what was read so far.
/// </summary>
internal static class DaParser
{
    /// <summary>
    /// The largest /DA font size used as given, in points; a larger one is read as auto-size (0). No widget is that
    /// large, and a huge size would only produce huge numbers in the appearance stream.
    /// </summary>
    internal const double MaxFontSize = 10_000;

    private static readonly byte[] Tf = "Tf"u8.ToArray();
    private static readonly byte[] G = "g"u8.ToArray();
    private static readonly byte[] Rg = "rg"u8.ToArray();
    private static readonly byte[] K = "k"u8.ToArray();

    /// <summary>Parses a /DA string; the last occurrence of each operator wins.</summary>
    internal static DefaultAppearance Parse(string da)
    {
        ArgumentNullException.ThrowIfNull(da);
        CosName? font = null;
        double size = 0;
        double? rejected = null;
        ColorSpec? color = null;
        var operands = new List<PdfToken>();
        var lexer = new PdfLexer(Bytes(da));
        try
        {
            for (var token = lexer.Next(); token.Kind != PdfTokenKind.Eof; token = lexer.Next())
            {
                if (token.Kind != PdfTokenKind.Keyword)
                {
                    operands.Add(token);
                    continue;
                }

                if (token.IsKeyword(Tf) && operands.Count >= 2 && operands[^2].Kind == PdfTokenKind.Name && Number(operands[^1]) is { } s)
                {
                    font = operands[^2].Name;
                    size = double.IsFinite(s) && s > 0 ? s : 0;
                    rejected = null;
                    if (size > MaxFontSize)
                    {
                        rejected = size;
                        size = 0;
                    }
                }
                else if (token.IsKeyword(G) && Numbers(operands, 1) is { } gray)
                {
                    color = new ColorSpec(ColorKind.Gray, gray);
                }
                else if (token.IsKeyword(Rg) && Numbers(operands, 3) is { } rgb)
                {
                    color = new ColorSpec(ColorKind.Rgb, rgb);
                }
                else if (token.IsKeyword(K) && Numbers(operands, 4) is { } cmyk)
                {
                    color = new ColorSpec(ColorKind.Cmyk, cmyk);
                }

                operands.Clear();
            }
        }
        catch (PdfFormatException)
        {
            // Malformed content: keep what was read.
        }

        return new DefaultAppearance(font, size, color, rejected);
    }

    /// <summary>
    /// The diagnostic of a /DA font size over <see cref="MaxFontSize"/> (<see cref="DefaultAppearance.RejectedSize"/>):
    /// the size cannot be drawn in any widget, so auto-size was used.
    /// </summary>
    internal static FormDiagnostic RejectedSizeDiagnostic(string? fieldName, double size) => new(
        FormDiagnosticCode.AppearanceOverflow,
        fieldName,
        string.Create(
            CultureInfo.InvariantCulture,
            $"The field's /DA font size of {size:0.##} pt is over the limit of 10,000 pt; the appearance uses auto size instead."));

    /// <summary>
    /// The /DA string with the font operand of its last <c>Tf</c> replaced by <paramref name="font"/>; everything else is
    /// kept. A string without <c>Tf</c> gets <c>/font size Tf</c> prepended (size 0, auto, when none is known).
    /// </summary>
    internal static string WithFont(string da, CosName font)
    {
        ArgumentNullException.ThrowIfNull(da);
        ArgumentNullException.ThrowIfNull(font);
        var bytes = Bytes(da);
        var lexer = new PdfLexer(bytes);
        var operands = new List<PdfToken>();
        (long Start, long End)? nameSpan = null;
        try
        {
            for (var token = lexer.Next(); token.Kind != PdfTokenKind.Eof; token = lexer.Next())
            {
                if (token.Kind != PdfTokenKind.Keyword)
                {
                    operands.Add(token);
                    continue;
                }

                if (token.IsKeyword(Tf) && operands.Count >= 2 && operands[^2].Kind == PdfTokenKind.Name)
                {
                    var start = operands[^2].Start;
                    nameSpan = (start, NameEnd(bytes, start));
                }

                operands.Clear();
            }
        }
        catch (PdfFormatException)
        {
            // Malformed tail: the last complete Tf found (if any) is replaced.
        }

        var name = NameToken(font);
        if (nameSpan is { } span)
        {
            return Text(bytes[..(int)span.Start]) + name + Text(bytes[(int)span.End..]);
        }

        var size = Parse(da).Size;
        return string.Create(CultureInfo.InvariantCulture, $"{name} {CosReal.Format(size)} Tf {da}").TrimEnd();
    }

    /// <summary>The PDF name token for <paramref name="name"/>, with <c>#xx</c> escapes for bytes outside the regular characters (§7.3.5).</summary>
    internal static string NameToken(CosName name)
    {
        var sb = new StringBuilder("/");
        foreach (var b in name.Bytes)
        {
            if (b is < 0x21 or > 0x7E or (byte)'#' || PdfLexer.IsDelimiter(b))
            {
                sb.Append('#').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append((char)b);
            }
        }

        return sb.ToString();
    }

    /// <summary>The end (exclusive) of the name token that starts with '/' at <paramref name="start"/>.</summary>
    private static long NameEnd(byte[] bytes, long start)
    {
        var end = start + 1;
        while (end < bytes.Length && !PdfLexer.IsWhite(bytes[end]) && !PdfLexer.IsDelimiter(bytes[end]))
        {
            end++;
        }

        return end;
    }

    /// <summary>The /DA text as bytes: its characters are PDFDocEncoding (ASCII in practice), one byte each.</summary>
    private static byte[] Bytes(string da) => Encoding.Latin1.GetBytes(da);

    private static string Text(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    private static double? Number(PdfToken token) => token.Kind switch
    {
        PdfTokenKind.Integer => token.Integer,
        PdfTokenKind.Real => token.Real,
        _ => null,
    };

    private static double[]? Numbers(List<PdfToken> operands, int count)
    {
        if (operands.Count < count)
        {
            return null;
        }

        var values = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (Number(operands[operands.Count - count + i]) is not { } value || !double.IsFinite(value))
            {
                return null;
            }

            values[i] = Math.Clamp(value, 0, 1);
        }

        return values;
    }
}
