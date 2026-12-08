using System.Text;
using Charta.Cos;
using Charta.FontDiscovery;
using Charta.Fonts;
using Charta.Text;

namespace Charta.PDFFiller.Appearance;

/// <summary>Where an <see cref="AppearanceFont"/> comes from.</summary>
internal enum AppearanceFontKind
{
    /// <summary>One of the standard 14 fonts, not embedded (ISO 32000-2 §9.6.2.2): single-byte codes.</summary>
    Standard14,

    /// <summary>A complete TrueType font already embedded in /DR as Type0/Identity-H (§9.7): glyph IDs, reused as is.</summary>
    Embedded,

    /// <summary>A font from the fallback list (or the style override), embedded in full when the save ends.</summary>
    Fallback,
}

/// <summary>One glyph run ready to draw: single-byte codes for a simple font, or shaped glyphs for a composite one.</summary>
/// <param name="Font">The font.</param>
/// <param name="Codes">The codes, for <see cref="AppearanceFontKind.Standard14"/>.</param>
/// <param name="Shaped">The glyphs, for the composite kinds.</param>
/// <param name="WidthEm">The advance in 1/1000 em.</param>
internal sealed record GlyphRun(AppearanceFont Font, byte[]? Codes, ShapedText? Shaped, double WidthEm);

/// <summary>
/// A font that an appearance stream can draw with, under <see cref="ResourceName"/> in the stream's /Resources /Font.
/// Measures and shapes text; a character the font lacks is drawn as its .notdef glyph.
/// </summary>
internal sealed class AppearanceFont
{
    private readonly Standard14Font? _standard;
    private readonly PdfFont? _pdf;
    private readonly byte _notdefCode;
    private EmbeddedFont? _embedded;

    private AppearanceFont(AppearanceFontKind kind, CosName resourceName, Standard14Font? standard, PdfFont? pdf, FontFace? face, string displayName)
    {
        Kind = kind;
        ResourceName = resourceName;
        _standard = standard;
        _pdf = pdf;
        Face = face;
        DisplayName = displayName;
        if (standard is not null)
        {
            // A code the encoding leaves undefined selects .notdef (§9.6.5.1); the lowest one is used.
            for (var code = 1; code < 256; code++)
            {
                if (standard.Encoding.ToUnicode((byte)code) < 0)
                {
                    _notdefCode = (byte)code;
                    break;
                }
            }
        }
    }

    /// <summary>The font's origin.</summary>
    internal AppearanceFontKind Kind { get; }

    /// <summary>The name in the appearance stream's /Resources /Font (and in /DR for the fonts added there).</summary>
    internal CosName ResourceName { get; }

    /// <summary>The face of a fallback font, else null.</summary>
    internal FontFace? Face { get; }

    /// <summary>The value the /Resources /Font entry gets: the /DR entry, a standard font dictionary, or (at the end of the save) the embedded fallback font.</summary>
    internal CosValue? Resource { get; set; }

    /// <summary>A name for diagnostics: the base font or family.</summary>
    internal string DisplayName { get; }

    /// <summary>The standard font, for <see cref="AppearanceFontKind.Standard14"/>; else null.</summary>
    internal Standard14Font? Standard => _standard;

    /// <summary>The composite font program for the fallback kind (emitted at the end of the save), else null.</summary>
    internal PdfFont? Program => Kind == AppearanceFontKind.Fallback ? _pdf : null;

    /// <summary>The typographic ascent in 1/1000 em.</summary>
    internal double Ascent => _standard?.Ascent ?? _pdf!.AscentRatio * 1000;

    /// <summary>The typographic descent in 1/1000 em (negative).</summary>
    internal double Descent => _standard?.Descent ?? _pdf!.DescentRatio * 1000;

    /// <summary>A standard 14 font under <paramref name="resourceName"/>; its /Resources value is set when it is first drawn.</summary>
    internal static AppearanceFont ForStandard14(CosName resourceName, Standard14Font font) =>
        new(AppearanceFontKind.Standard14, resourceName, font, null, null, font.BaseFontName);

    /// <summary>A composite font already in /DR, drawn with its own entry <paramref name="resource"/>.</summary>
    internal static AppearanceFont ForEmbedded(CosName resourceName, EmbeddedFont font, CosValue resource) =>
        new(AppearanceFontKind.Embedded, resourceName, null, PdfFont.FromParsed(font.Program), null, font.Program.PostScriptName)
        {
            Resource = resource,
            _embedded = font,
        };

    /// <summary>A fallback face, embedded in full (§9.9) when the save ends.</summary>
    internal static AppearanceFont ForFallback(CosName resourceName, FontFace face) =>
        new(AppearanceFontKind.Fallback, resourceName, null, PdfFont.FromParsed(face.GetParsedFont(), EmbeddingMode.Full), face, face.FamilyName);

    /// <summary>
    /// True when the font has a glyph for <paramref name="codepoint"/>; for a font reused from /DR, also one whose
    /// declared width is right (see <see cref="EmbeddedFont.DeclaresWidthOf"/>).
    /// </summary>
    internal bool CanEncode(int codepoint)
    {
        if (_standard is not null)
        {
            return _standard.Encoding.TryGetCode(codepoint, out _);
        }

        if (_embedded is { } embedded)
        {
            var glyph = embedded.Program.MapCodepoint(codepoint);
            return glyph != 0 && embedded.DeclaresWidthOf(glyph);
        }

        return _pdf!.CanMap(codepoint);
    }

    /// <summary>
    /// True when every glyph of <paramref name="shaped"/>, the output of shaping a run with this font, exists and has the
    /// width the PDF declares for it. Mirroring (a right-to-left run's brackets) and substitution (GSUB under a full
    /// shaper) change which glyphs a run draws, so <see cref="CanEncode"/> on the characters is not enough. Always true for
    /// a font that is not reused from /DR.
    /// </summary>
    internal bool DeclaresAllGlyphs(ShapedText shaped) =>
        _embedded is not { } embedded || shaped.Glyphs.All(g => g.GlyphId != 0 && embedded.DeclaresWidthOf(g.GlyphId));

    /// <summary>The advance of <paramref name="text"/> drawn left to right, in 1/1000 em.</summary>
    internal double MeasureEm(string text) => _standard is not null ? _standard.Width(Encode(text)) : _pdf!.Shape(text).Width;

    /// <summary>
    /// Shapes <paramref name="text"/> (logical order) for drawing. A right-to-left run comes back in visual order: the
    /// shaper reverses (and mirrors) it for a composite font; for a simple font the characters are reversed and mirrored
    /// here (UAX #9 rule L4).
    /// </summary>
    internal GlyphRun Shape(string text, bool rightToLeft)
    {
        if (_standard is not null)
        {
            var visual = rightToLeft ? ReverseMirrored(text) : text;
            var codes = Encode(visual);
            return new GlyphRun(this, codes, null, _standard.Width(codes));
        }

        var shaped = _pdf!.ShapeRun(text, rightToLeft ? ShaperDirection.RightToLeft : ShaperDirection.LeftToRight);
        return new GlyphRun(this, null, shaped, shaped.Width);
    }

    private static string ReverseMirrored(string text)
    {
        var runes = text.EnumerateRunes().Reverse();
        var sb = new StringBuilder(text.Length);
        foreach (var rune in runes)
        {
            sb.Append(char.ConvertFromUtf32(UnicodeBidi.GetMirror(rune.Value)));
        }

        return sb.ToString();
    }

    /// <summary>The single-byte codes of <paramref name="text"/>; a character without a code becomes the .notdef code.</summary>
    private byte[] Encode(string text)
    {
        var codes = new List<byte>(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            codes.Add(_standard!.Encoding.TryGetCode(rune.Value, out var code) ? code : _notdefCode);
        }

        return [.. codes];
    }
}
