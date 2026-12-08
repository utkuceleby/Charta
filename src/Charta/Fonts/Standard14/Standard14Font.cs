using Charta.Cos;

namespace Charta.Fonts;

/// <summary>
/// Metrics of one Standard-14 font as read from its Adobe AFM file (generated into <see cref="Standard14Metrics"/>):
/// glyph widths by glyph name in 1/1000 em, the built-in encoding code of each glyph (-1 when unencoded), and the
/// font-wide values a font descriptor would carry (ISO 32000-2 §9.8).
/// </summary>
internal sealed class Standard14FontMetrics(
    string name,
    int[] fontBBox,
    int ascender,
    int descender,
    int capHeight,
    double italicAngle,
    bool isFixedPitch,
    int stdVW,
    string[] glyphNames,
    short[] widths,
    short[] codes,
    short[]? glyphBBoxes = null)
{
    public string Name { get; } = name;

    /// <summary>[llx lly urx ury] in 1/1000 em.</summary>
    public int[] FontBBox { get; } = fontBBox;

    /// <summary>The AFM Ascender; the bounding box top for Symbol and ZapfDingbats, whose AFMs have none.</summary>
    public int Ascender { get; } = ascender;

    /// <summary>The AFM Descender (negative); the bounding box bottom for Symbol and ZapfDingbats.</summary>
    public int Descender { get; } = descender;

    /// <summary>The AFM CapHeight; the bounding box top for Symbol and ZapfDingbats.</summary>
    public int CapHeight { get; } = capHeight;

    public double ItalicAngle { get; } = italicAngle;

    public bool IsFixedPitch { get; } = isFixedPitch;

    public int StdVW { get; } = stdVW;

    public IReadOnlyList<string> GlyphNames { get; } = glyphNames;

    public IReadOnlyList<short> Widths { get; } = widths;

    /// <summary>The code of each glyph in the font's built-in encoding (AFM "C"), -1 when it has none.</summary>
    public IReadOnlyList<short> Codes { get; } = codes;

    /// <summary>
    /// The AFM glyph bounding boxes ("B": llx lly urx ury in 1/1000 em), four values per glyph in <see cref="GlyphNames"/>
    /// order; only Symbol and ZapfDingbats carry them (a form field draws their marks centred by box), else null.
    /// </summary>
    public IReadOnlyList<short>? GlyphBBoxes { get; } = glyphBBoxes;
}

/// <summary>
/// One of the 14 standard Type 1 fonts every PDF processor provides (ISO 32000-2 §9.6.2.2). Used without embedding:
/// text is encoded as single bytes (WinAnsiEncoding for the 12 text fonts, the built-in encoding for Symbol and
/// ZapfDingbats) and measured with the Adobe Core 14 AFM widths.
/// </summary>
/// <remarks>
/// PDF 2.0 deprecates non-embedded standard fonts for new documents, and PDF/A forbids them; callers that need either
/// embed a TrueType font instead. Form fields use them because their /DA names them (the Acrobat /Helv convention).
/// </remarks>
internal sealed class Standard14Font
{
    private static readonly CosName Type1 = CosName.Get("Type1");
    private static readonly CosName WinAnsiEncoding = CosName.Get("WinAnsiEncoding");
    private static readonly Dictionary<string, string> Aliases = BuildAliases();
    private static readonly Standard14Font?[] Cache = new Standard14Font?[Standard14Metrics.FontNames.Length];

    private readonly Standard14FontMetrics _metrics;
    private readonly SimpleEncoding _encoding;
    private readonly double[] _widthByCode = new double[256];

    private Standard14Font(Standard14FontMetrics metrics)
    {
        _metrics = metrics;
        IsSymbolic = metrics.Name is "Symbol" or "ZapfDingbats";
        _encoding = metrics.Name switch
        {
            "Symbol" => SimpleEncodings.Symbol,
            "ZapfDingbats" => SimpleEncodings.ZapfDingbats,
            _ => SimpleEncodings.WinAnsi,
        };

        if (IsSymbolic)
        {
            // The built-in encoding is the AFM's own code assignment.
            for (var i = 0; i < metrics.Codes.Count; i++)
            {
                if (metrics.Codes[i] is >= 0 and <= 255)
                {
                    _widthByCode[metrics.Codes[i]] = metrics.Widths[i];
                }
            }
        }
        else
        {
            var byName = new Dictionary<string, short>(metrics.GlyphNames.Count, StringComparer.Ordinal);
            for (var i = 0; i < metrics.GlyphNames.Count; i++)
            {
                byName[metrics.GlyphNames[i]] = metrics.Widths[i];
            }

            for (var code = 0; code < 256; code++)
            {
                if (_encoding.GlyphName((byte)code) is { } glyph && byName.TryGetValue(glyph, out var width))
                {
                    _widthByCode[code] = width;
                }
            }
        }
    }

    /// <summary>The standard name, e.g. "Helvetica-Bold" (also the /BaseFont written).</summary>
    public string BaseFontName => _metrics.Name;

    /// <summary>True for Symbol and ZapfDingbats, which use their built-in encodings instead of WinAnsiEncoding.</summary>
    public bool IsSymbolic { get; }

    /// <summary>The AFM metrics behind this font.</summary>
    public Standard14FontMetrics Metrics => _metrics;

    /// <summary>The encoding <see cref="TryEncode"/> uses.</summary>
    public SimpleEncoding Encoding => _encoding;

    /// <summary>Ascent in 1/1000 em.</summary>
    public double Ascent => _metrics.Ascender;

    /// <summary>Descent in 1/1000 em (negative).</summary>
    public double Descent => _metrics.Descender;

    /// <summary>Cap height in 1/1000 em.</summary>
    public double CapHeight => _metrics.CapHeight;

    /// <summary>
    /// The font for a /BaseFont name: one of the 14 names (ISO 32000-2 §9.6.2.2), or a common alias that PDF processors
    /// substitute with one of them — Arial (and ArialMT) for Helvetica, TimesNewRoman (TimesNewRomanPSMT) for
    /// Times-Roman, CourierNew (CourierNewPSMT) for Courier, with their ",Bold", ",Italic" and ",BoldItalic" (also
    /// spelled "-Bold", "-Italic" and "-BoldItalic") and the PostScript "-Bold…MT" style variants. Null for
    /// anything else, including subset-tagged names (those are embedded) and resource names such as /Helv (those are
    /// keys, not font names).
    /// </summary>
    public static Standard14Font? FromBaseFont(string baseFontName)
    {
        ArgumentNullException.ThrowIfNull(baseFontName);
        if (!Aliases.TryGetValue(baseFontName, out var standard))
        {
            return null;
        }

        var index = Array.IndexOf(Standard14Metrics.FontNames, standard);
        lock (Cache)
        {
            return Cache[index] ??= new Standard14Font(Standard14Metrics.Create(index));
        }
    }

    /// <summary>Encodes <paramref name="text"/> in this font's encoding; false when any character has no code.</summary>
    public bool TryEncode(string text, out byte[] codes) => _encoding.TryEncode(text, out codes);

    /// <summary>Advance width of a code in 1/1000 em; 0 for a code the encoding leaves undefined.</summary>
    public double Width(byte code) => _widthByCode[code];

    /// <summary>
    /// The AFM bounding box of the glyph a code selects (llx, lly, urx, ury in 1/1000 em), for Symbol and ZapfDingbats;
    /// false for a code without a glyph and for the text fonts, whose metrics do not carry boxes.
    /// </summary>
    public bool TryGetGlyphBBox(byte code, out (double Left, double Bottom, double Right, double Top) box)
    {
        box = default;
        if (_metrics.GlyphBBoxes is not { } boxes)
        {
            return false;
        }

        for (var i = 0; i < _metrics.Codes.Count; i++)
        {
            if (_metrics.Codes[i] == code)
            {
                box = (boxes[4 * i], boxes[(4 * i) + 1], boxes[(4 * i) + 2], boxes[(4 * i) + 3]);
                return true;
            }
        }

        return false;
    }

    /// <summary>Total advance of encoded bytes in 1/1000 em.</summary>
    public double Width(ReadOnlySpan<byte> codes)
    {
        var total = 0.0;
        foreach (var code in codes)
        {
            total += _widthByCode[code];
        }

        return total;
    }

    /// <summary>
    /// A new simple font dictionary (ISO 32000-2 §9.6.2): /Type /Font /Subtype /Type1 /BaseFont, plus
    /// /Encoding /WinAnsiEncoding for the text fonts. Symbol and ZapfDingbats keep their built-in encodings.
    /// </summary>
    public CosDictionary BuildFontDictionary()
    {
        var dict = new CosDictionary
        {
            [CosNames.Type] = CosNames.Font,
            [CosNames.Subtype] = Type1,
            [CosNames.BaseFont] = CosName.Get(_metrics.Name),
        };
        if (!IsSymbolic)
        {
            dict[CosNames.Encoding] = WinAnsiEncoding;
        }

        return dict;
    }

    private static Dictionary<string, string> BuildAliases()
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Standard14Metrics.FontNames)
        {
            aliases[name] = name;
        }

        // (alias family, PostScript name prefix, then the standard regular, bold, italic and bold italic fonts). The
        // PostScript names are ArialMT / Arial-BoldMT, TimesNewRomanPSMT / TimesNewRomanPS-BoldMT, CourierNewPSMT / ....
        (string Family, string PostScript, string Regular, string Bold, string Italic, string BoldItalic)[] families =
        [
            ("Arial", "Arial", "Helvetica", "Helvetica-Bold", "Helvetica-Oblique", "Helvetica-BoldOblique"),
            ("TimesNewRoman", "TimesNewRomanPS", "Times-Roman", "Times-Bold", "Times-Italic", "Times-BoldItalic"),
            ("CourierNew", "CourierNewPS", "Courier", "Courier-Bold", "Courier-Oblique", "Courier-BoldOblique"),
        ];

        foreach (var (family, postScript, regular, bold, italic, boldItalic) in families)
        {
            aliases[family] = regular;
            aliases[family + ",Bold"] = bold;
            aliases[family + ",Italic"] = italic;
            aliases[family + ",BoldItalic"] = boldItalic;
            aliases[family + "-Bold"] = bold;
            aliases[family + "-Italic"] = italic;
            aliases[family + "-BoldItalic"] = boldItalic;
            aliases[postScript + "MT"] = regular;
            aliases[postScript + "-BoldMT"] = bold;
            aliases[postScript + "-ItalicMT"] = italic;
            aliases[postScript + "-BoldItalicMT"] = boldItalic;
        }

        // The comma style suffixes on the standard family name itself, as some producers write them.
        aliases["Helvetica,Bold"] = "Helvetica-Bold";
        aliases["Helvetica,Italic"] = "Helvetica-Oblique";
        aliases["Helvetica,BoldItalic"] = "Helvetica-BoldOblique";
        return aliases;
    }
}
