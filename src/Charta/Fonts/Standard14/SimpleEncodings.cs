using System.Text;

namespace Charta.Fonts;

/// <summary>
/// A single-byte character encoding: each of the 256 codes maps to one Unicode character or is undefined
/// (ISO 32000-2 §9.6.5 and Annex D). Encoding goes the other way and fails when a character has no code.
/// </summary>
internal sealed class SimpleEncoding
{
    private readonly int[] _toUnicode;
    private readonly string?[]? _glyphNames;
    private readonly Dictionary<int, byte> _fromUnicode = [];

    /// <param name="name">A name for diagnostics, e.g. "WinAnsiEncoding".</param>
    /// <param name="toUnicode">256 entries: the Unicode value of each code, or -1 when the code is undefined.</param>
    /// <param name="glyphNames">Optional: the glyph name of each code (null when undefined).</param>
    /// <param name="extraUnicode">Further Unicode values that encode to an already defined code (encode direction only).</param>
    internal SimpleEncoding(string name, int[] toUnicode, string?[]? glyphNames = null, IEnumerable<(int Unicode, byte Code)>? extraUnicode = null)
    {
        if (toUnicode.Length != 256 || glyphNames is { Length: not 256 })
        {
            throw new ArgumentException("A simple encoding has exactly 256 codes.", nameof(toUnicode));
        }

        Name = name;
        _toUnicode = toUnicode;
        _glyphNames = glyphNames;
        for (var code = 0; code < 256; code++)
        {
            if (toUnicode[code] >= 0)
            {
                _fromUnicode.TryAdd(toUnicode[code], (byte)code);
            }
        }

        if (extraUnicode is not null)
        {
            foreach (var (unicode, code) in extraUnicode)
            {
                _fromUnicode.TryAdd(unicode, code);
            }
        }
    }

    public string Name { get; }

    /// <summary>The Unicode value of <paramref name="code"/>; -1 when the encoding does not define the code.</summary>
    public int ToUnicode(byte code) => _toUnicode[code];

    /// <summary>The glyph name of <paramref name="code"/>, or null when undefined or when this encoding has no names.</summary>
    public string? GlyphName(byte code) => _glyphNames?[code];

    /// <summary>The code of a Unicode character; false when the encoding has none.</summary>
    public bool TryGetCode(int codepoint, out byte code) => _fromUnicode.TryGetValue(codepoint, out code);

    /// <summary>Encodes <paramref name="text"/>; false (and an empty array) when any character has no code.</summary>
    public bool TryEncode(string text, out byte[] codes)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = new byte[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            if (!_fromUnicode.TryGetValue(text[i], out result[i]))
            {
                codes = [];
                return false;
            }
        }

        codes = result;
        return true;
    }

    /// <summary>
    /// Decodes bytes to text. An undefined code is read leniently as the Latin-1 character with the same value, so no
    /// byte is lost (a strict reader has nothing better to show).
    /// </summary>
    public string Decode(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length);
        foreach (var code in bytes)
        {
            var unicode = _toUnicode[code];
            sb.Append(unicode >= 0 ? (char)unicode : (char)code);
        }

        return sb.ToString();
    }
}

/// <summary>
/// The simple encodings Charta writes: WinAnsiEncoding for the Standard-14 text fonts, PDFDocEncoding for text strings
/// outside content streams, and the Symbol font's built-in encoding (ISO 32000-2 Annex D, Tables D.1 and D.2).
/// ZapfDingbats' built-in encoding is on <see cref="Standard14Font"/>.
/// </summary>
internal static class SimpleEncodings
{
    // The tables come first: static initializers run in textual order, and the encodings below are built from them.

    /// <summary>WinAnsi 0x80–0x9F (Table D.2): Unicode value and glyph name; -1/null where undefined.</summary>
    private static readonly (int Unicode, string? Name)[] WinAnsiHigh =
    [
        (0x20AC, "Euro"), (-1, null), (0x201A, "quotesinglbase"), (0x0192, "florin"),
        (0x201E, "quotedblbase"), (0x2026, "ellipsis"), (0x2020, "dagger"), (0x2021, "daggerdbl"),
        (0x02C6, "circumflex"), (0x2030, "perthousand"), (0x0160, "Scaron"), (0x2039, "guilsinglleft"),
        (0x0152, "OE"), (-1, null), (0x017D, "Zcaron"), (-1, null),
        (-1, null), (0x2018, "quoteleft"), (0x2019, "quoteright"), (0x201C, "quotedblleft"),
        (0x201D, "quotedblright"), (0x2022, "bullet"), (0x2013, "endash"), (0x2014, "emdash"),
        (0x02DC, "tilde"), (0x2122, "trademark"), (0x0161, "scaron"), (0x203A, "guilsinglright"),
        (0x0153, "oe"), (-1, null), (0x017E, "zcaron"), (0x0178, "Ydieresis"),
    ];

    /// <summary>Glyph names of 0x20–0x7E (Table D.2; 0x27 is quotesingle and 0x60 grave in WinAnsiEncoding).</summary>
    private static readonly string[] AsciiNames =
    [
        "space", "exclam", "quotedbl", "numbersign", "dollar", "percent", "ampersand", "quotesingle",
        "parenleft", "parenright", "asterisk", "plus", "comma", "hyphen", "period", "slash",
        "zero", "one", "two", "three", "four", "five", "six", "seven",
        "eight", "nine", "colon", "semicolon", "less", "equal", "greater", "question",
        "at", "A", "B", "C", "D", "E", "F", "G",
        "H", "I", "J", "K", "L", "M", "N", "O",
        "P", "Q", "R", "S", "T", "U", "V", "W",
        "X", "Y", "Z", "bracketleft", "backslash", "bracketright", "asciicircum", "underscore",
        "grave", "a", "b", "c", "d", "e", "f", "g",
        "h", "i", "j", "k", "l", "m", "n", "o",
        "p", "q", "r", "s", "t", "u", "v", "w",
        "x", "y", "z", "braceleft", "bar", "braceright", "asciitilde",
    ];

    /// <summary>Glyph names of 0xA0–0xFF in WinAnsiEncoding (Table D.2; 0xA0 is space and 0xAD hyphen).</summary>
    private static readonly string[] Latin1Names =
    [
        "space", "exclamdown", "cent", "sterling", "currency", "yen", "brokenbar", "section",
        "dieresis", "copyright", "ordfeminine", "guillemotleft", "logicalnot", "hyphen", "registered", "macron",
        "degree", "plusminus", "twosuperior", "threesuperior", "acute", "mu", "paragraph", "periodcentered",
        "cedilla", "onesuperior", "ordmasculine", "guillemotright", "onequarter", "onehalf", "threequarters", "questiondown",
        "Agrave", "Aacute", "Acircumflex", "Atilde", "Adieresis", "Aring", "AE", "Ccedilla",
        "Egrave", "Eacute", "Ecircumflex", "Edieresis", "Igrave", "Iacute", "Icircumflex", "Idieresis",
        "Eth", "Ntilde", "Ograve", "Oacute", "Ocircumflex", "Otilde", "Odieresis", "multiply",
        "Oslash", "Ugrave", "Uacute", "Ucircumflex", "Udieresis", "Yacute", "Thorn", "germandbls",
        "agrave", "aacute", "acircumflex", "atilde", "adieresis", "aring", "ae", "ccedilla",
        "egrave", "eacute", "ecircumflex", "edieresis", "igrave", "iacute", "icircumflex", "idieresis",
        "eth", "ntilde", "ograve", "oacute", "ocircumflex", "otilde", "odieresis", "divide",
        "oslash", "ugrave", "uacute", "ucircumflex", "udieresis", "yacute", "thorn", "ydieresis",
    ];

    /// <summary>PDFDocEncoding 0x18–0x1F (Table D.2): breve, caron, circumflex, dotaccent, hungarumlaut, ogonek, ring, tilde.</summary>
    private static readonly int[] PdfDocAccents = [0x02D8, 0x02C7, 0x02C6, 0x02D9, 0x02DD, 0x02DB, 0x02DA, 0x02DC];

    /// <summary>
    /// PDFDocEncoding 0x80–0x9F (Table D.2): bullet, dagger, daggerdbl, ellipsis, emdash, endash, florin, fraction,
    /// guilsinglleft, guilsinglright, minus, perthousand, quotedblbase, quotedblleft, quotedblright, quoteleft,
    /// quoteright, quotesinglbase, trademark, fi, fl, Lslash, OE, Scaron, Ydieresis, Zcaron, dotlessi, lslash, oe,
    /// scaron, zcaron; 0x9F undefined.
    /// </summary>
    private static readonly int[] PdfDocHigh =
    [
        0x2022, 0x2020, 0x2021, 0x2026, 0x2014, 0x2013, 0x0192, 0x2044,
        0x2039, 0x203A, 0x2212, 0x2030, 0x201E, 0x201C, 0x201D, 0x2018,
        0x2019, 0x201A, 0x2122, 0xFB01, 0xFB02, 0x0141, 0x0152, 0x0160,
        0x0178, 0x017D, 0x0131, 0x0142, 0x0153, 0x0161, 0x017E, -1,
    ];

    /// <summary>
    /// WinAnsiEncoding (Annex D.2, Table D.2 column WIN): Windows code page 1252 for the defined codes. 0xA0 is a second
    /// code for space and 0xAD for hyphen (Annex D notes 5 and 6); 0x81, 0x8D, 0x8F, 0x90 and 0x9D and the control codes
    /// are undefined.
    /// </summary>
    public static SimpleEncoding WinAnsi { get; } = BuildWinAnsi();

    /// <summary>
    /// PDFDocEncoding (Annex D.3, Table D.2 column PDF): Latin-1 for most codes, but 0x18–0x1F are spacing accents,
    /// 0x80–0x9E typographic characters and Latin extensions, 0xA0 the Euro; 0x7F, 0x9F, 0xAD and the control codes
    /// except tab, line feed and carriage return are undefined.
    /// </summary>
    public static SimpleEncoding PdfDoc { get; } = BuildPdfDoc();

    /// <summary>The Symbol font's built-in encoding (Annex D.5), with the Unicode values of Adobe's Symbol table.</summary>
    public static SimpleEncoding Symbol { get; } = FromTable("Symbol", Standard14Metrics.SymbolUnicode, Standard14Metrics.SymbolCodes);

    /// <summary>The ZapfDingbats font's built-in encoding (Annex D.6), with the Unicode values of Adobe's table.</summary>
    internal static SimpleEncoding ZapfDingbats { get; } = FromTable("ZapfDingbats", Standard14Metrics.ZapfDingbatsUnicode, Standard14Metrics.ZapfDingbatsCodes);

    private static SimpleEncoding BuildWinAnsi()
    {
        var unicode = new int[256];
        var names = new string?[256];
        Array.Fill(unicode, -1);
        for (var code = 0x20; code <= 0x7E; code++)
        {
            unicode[code] = code;
            names[code] = AsciiNames[code - 0x20];
        }

        for (var code = 0x80; code <= 0x9F; code++)
        {
            (unicode[code], names[code]) = WinAnsiHigh[code - 0x80];
        }

        for (var code = 0xA0; code <= 0xFF; code++)
        {
            unicode[code] = code;
            names[code] = Latin1Names[code - 0xA0];
        }

        return new SimpleEncoding("WinAnsiEncoding", unicode, names);
    }

    private static SimpleEncoding BuildPdfDoc()
    {
        var unicode = new int[256];
        Array.Fill(unicode, -1);
        unicode['\t'] = '\t';
        unicode['\n'] = '\n';
        unicode['\r'] = '\r';
        for (var code = 0x18; code <= 0x1F; code++)
        {
            unicode[code] = PdfDocAccents[code - 0x18];
        }

        for (var code = 0x20; code <= 0x7E; code++)
        {
            unicode[code] = code;
        }

        for (var code = 0x80; code <= 0x9F; code++)
        {
            unicode[code] = PdfDocHigh[code - 0x80];
        }

        unicode[0xA0] = 0x20AC;
        for (var code = 0xA1; code <= 0xFF; code++)
        {
            unicode[code] = code == 0xAD ? -1 : code;
        }

        return new SimpleEncoding("PDFDocEncoding", unicode);
    }

    /// <summary>Builds a font-specific encoding from (Unicode, code) pairs; the first pair of each code is its primary value.</summary>
    private static SimpleEncoding FromTable(string name, ReadOnlySpan<int> unicodes, ReadOnlySpan<byte> codes)
    {
        var unicode = new int[256];
        Array.Fill(unicode, -1);
        var extra = new List<(int, byte)>();
        for (var i = 0; i < unicodes.Length; i++)
        {
            if (unicode[codes[i]] < 0)
            {
                unicode[codes[i]] = unicodes[i];
            }
            else
            {
                extra.Add((unicodes[i], codes[i]));
            }
        }

        return new SimpleEncoding(name, unicode, extraUnicode: extra);
    }
}
