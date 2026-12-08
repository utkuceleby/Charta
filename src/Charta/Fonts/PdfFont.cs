using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Charta.Cos;

namespace Charta.Fonts;

/// <summary>How much of a TrueType font program is embedded (ISO 32000-2 §9.9).</summary>
internal enum EmbeddingMode
{
    /// <summary>Only the glyphs used (retain-GID, no cmap), with a subset tag on the name (§9.9.2). The default.</summary>
    Subset,

    /// <summary>The whole font file, cmap included, so a viewer can lay out new text with it (editable form fields).</summary>
    Full,
}

/// <summary>
/// A font prepared for PDF embedding. Tracks which glyphs the document uses, then writes a
/// Type0/Identity-H composite font (ISO 32000-2 §9.7): fonts are always embedded and always composite —
/// a single code path that PDF/A and PDF/UA both accept. The font program is a subset by default, or the whole
/// font with <see cref="EmbeddingMode.Full"/>.
/// </summary>
internal sealed class PdfFont
{
    private readonly SfntFont _font;
    private readonly SortedSet<ushort> _usedGlyphs = [0];
    private readonly SortedDictionary<ushort, string> _glyphText = [];
    private bool _written;
    private EmbeddingMode _mode;

    private PdfFont(SfntFont font) => _font = font;

    public static PdfFont Parse(ReadOnlyMemory<byte> fontData, int ttcIndex = 0, EmbeddingMode mode = EmbeddingMode.Subset) =>
        new(SfntFont.Parse(fontData, ttcIndex)) { Mode = mode };

    /// <summary>Wraps an already-parsed font: the parse is shared, the usage tracking is per document.</summary>
    public static PdfFont FromParsed(SfntFont font, EmbeddingMode mode = EmbeddingMode.Subset) => new(font) { Mode = mode };

    /// <summary>
    /// Subset (the default) or full embedding of the font program. It may change until the font is written (the glyphs
    /// shaped so far are tracked in either mode); changing it afterwards throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public EmbeddingMode Mode
    {
        get => _mode;
        set
        {
            if (_written)
            {
                throw new InvalidOperationException("The font has already been written; its embedding mode can no longer change.");
            }

            _mode = value;
        }
    }

    public int UnitsPerEm => _font.UnitsPerEm;

    /// <summary>Typographic ascent as a fraction of the em size.</summary>
    public double AscentRatio => (double)_font.Ascender / _font.UnitsPerEm;

    /// <summary>Typographic descent as a fraction of the em size (negative below the baseline).</summary>
    public double DescentRatio => (double)_font.Descender / _font.UnitsPerEm;

    /// <summary>True when the font's cmap covers the codepoint (used by fallback chains).</summary>
    public bool CanMap(int codepoint) => _font.MapCodepoint(codepoint) != 0;

    /// <summary>Glyph ID of the space character (0 when unmapped) — the stretch point for justification.</summary>
    public ushort SpaceGlyphId => _font.MapCodepoint(' ');

    /// <summary>Shapes left-to-right text (the common path; also used by the fallback chain).</summary>
    public ShapedText Shape(string text) => ShapeRun(text, ShaperDirection.LeftToRight);

    /// <summary>
    /// Shapes a run in the given direction through the registered shaper (simple by default, HarfBuzz
    /// when the add-on is present), records glyph usage for subsetting, and builds the ToUnicode
    /// mapping from the shaper's cluster information (so ligatures still extract to their source text).
    /// </summary>
    public ShapedText ShapeRun(string text, ShaperDirection direction)
    {
        if (_written)
        {
            throw new InvalidOperationException("The font has already been written; no further text can be shaped with it.");
        }

        var shaped = TextShaperRegistry.Current.Shape(_font, text, direction);
        var glyphs = new List<ShapedGlyph>(shaped.Count);
        long widthFontUnits = 0;

        foreach (var glyph in shaped)
        {
            glyphs.Add(new ShapedGlyph(glyph.GlyphId, glyph.AdvanceDelta, glyph.XOffset, glyph.YOffset));
            widthFontUnits += _font.AdvanceWidth(glyph.GlyphId) + glyph.AdvanceDelta;
            _usedGlyphs.Add(glyph.GlyphId);

            if (glyph.GlyphId != 0 && glyph.ClusterLength > 0)
            {
                var end = Math.Min(glyph.ClusterStart + glyph.ClusterLength, text.Length);
                if (glyph.ClusterStart >= 0 && glyph.ClusterStart < end)
                {
                    _glyphText.TryAdd(glyph.GlyphId, text[glyph.ClusterStart..end]);
                }
            }
        }

        return new ShapedText(glyphs, widthFontUnits * 1000.0 / _font.UnitsPerEm, _font.UnitsPerEm);
    }

    /// <summary>
    /// Writes the font object graph through <paramref name="writer"/>; <paramref name="fontReference"/> (allocated by
    /// the caller) becomes the Type0 font. The CIDFont, descriptor, font file and ToUnicode numbers are allocated here,
    /// in that order, and the objects are written font file first — the layout the golden files pin.
    /// </summary>
    public void Write(PdfWriter writer, CosReference fontReference)
    {
        var cidFontRef = writer.Allocate();
        var descriptorRef = writer.Allocate();
        var fontFileRef = writer.Allocate();
        var toUnicodeRef = writer.Allocate();

        // BuildObjects adds in the order font file, descriptor, CIDFont, ToUnicode, Type0.
        var targets = new Queue<CosReference>([fontFileRef, descriptorRef, cidFontRef, toUnicodeRef, fontReference]);
        _ = BuildObjects(value =>
        {
            var reference = targets.Dequeue();
            writer.WriteObject(reference, value);
            return reference;
        });
    }

    /// <summary>
    /// Emits the font's objects into any object graph through <paramref name="add"/> (for example
    /// <c>PdfDocumentReader.Add</c>, or a writer-backed delegate) and returns the Type0 font's reference. Each object is
    /// added after the objects it refers to, always in this order: FontFile2 stream, FontDescriptor, CIDFontType2
    /// dictionary, ToUnicode CMap stream, Type0 dictionary (ISO 32000-2 §9.7.4, §9.8, §9.10.3). No text can be shaped
    /// with the font afterwards.
    /// </summary>
    public CosReference BuildObjects(Func<CosValue, CosReference> add)
    {
        ArgumentNullException.ThrowIfNull(add);
        _written = true;

        byte[] program;
        CosName baseFont;
        if (Mode == EmbeddingMode.Full)
        {
            // The whole font, cmap included; not a subset, so the name carries no tag (§9.9.2).
            program = _font.ToStandaloneFont();
            baseFont = CosName.FromString(_font.PostScriptName);
        }
        else
        {
            program = TrueTypeSubsetter.CreateSubset(_font, GlyphClosure.Compute(_font, _usedGlyphs));
            baseFont = CosName.FromString(SubsetTag(program) + "+" + _font.PostScriptName);
        }

        var fontFile = new CosStream(program);
        fontFile.Dictionary[CosNames.Length1] = new CosInteger(program.Length);
        var fontFileRef = add(fontFile);

        var scale = 1000.0 / _font.UnitsPerEm;
        var descriptor = new CosDictionary
        {
            [CosNames.Type] = CosNames.FontDescriptor,
            [CosNames.FontName] = baseFont,
            // Symbolic: the font's built-in encoding is used (standard for Identity-H CID fonts).
            [CosNames.Flags] = new CosInteger(4),
            [CosNames.FontBBox] = CosArray.OfIntegers(
                Scaled(_font.XMin), Scaled(_font.YMin), Scaled(_font.XMax), Scaled(_font.YMax)),
            [CosNames.ItalicAngle] = new CosReal(_font.ItalicAngle),
            [CosNames.Ascent] = new CosInteger(Scaled(_font.Ascender)),
            [CosNames.Descent] = new CosInteger(Scaled(_font.Descender)),
            [CosNames.CapHeight] = new CosInteger(Scaled(_font.CapHeight)),
            [CosNames.StemV] = new CosInteger(EstimateStemV(_font.WeightClass)),
            [CosNames.FontFile2] = fontFileRef,
        };
        var descriptorRef = add(descriptor);

        var cidSystemInfo = new CosDictionary
        {
            [CosNames.Registry] = CosString.FromAscii("Adobe"),
            [CosNames.Ordering] = CosString.FromAscii("Identity"),
            [CosNames.Supplement] = new CosInteger(0),
        };
        var cidFont = new CosDictionary
        {
            [CosNames.Type] = CosNames.Font,
            [CosNames.Subtype] = CosNames.CidFontType2,
            [CosNames.BaseFont] = baseFont,
            [CosNames.CidSystemInfo] = cidSystemInfo,
            [CosNames.FontDescriptor] = descriptorRef,
            [CosNames.DW] = new CosInteger(1000),
            [CosNames.W] = BuildWidths(scale),
            [CosNames.CidToGidMap] = CosNames.Identity,
        };
        var cidFontRef = add(cidFont);

        var toUnicodeRef = add(new CosStream(ToUnicodeCmap.Build(Mode == EmbeddingMode.Full ? FullGlyphText() : _glyphText)));

        var type0 = new CosDictionary
        {
            [CosNames.Type] = CosNames.Font,
            [CosNames.Subtype] = CosNames.Type0,
            [CosNames.BaseFont] = baseFont,
            [CosNames.Encoding] = CosNames.IdentityH,
            [CosNames.DescendantFonts] = new CosArray(cidFontRef),
            [CosNames.ToUnicode] = toUnicodeRef,
        };
        return add(type0);

        int Scaled(int fontUnits) => (int)Math.Round(fontUnits * scale);
    }

    /// <summary>
    /// The ToUnicode mapping of a fully embedded font: the text the shaper recorded for each glyph used, and for every
    /// other glyph the lowest codepoint the cmap maps to it, so text that a viewer later lays out with the font (an
    /// editable form field) extracts correctly (ISO 32000-2 §9.10.3).
    /// </summary>
    private SortedDictionary<ushort, string> FullGlyphText()
    {
        var text = new SortedDictionary<ushort, string>(_glyphText);
        foreach (var (glyph, codepoint) in _font.ReverseCmap())
        {
            text.TryAdd(glyph, char.ConvertFromUtf32(codepoint));
        }

        return text;
    }

    /// <summary>
    /// The CIDFont /W array (ISO 32000-2 §9.7.4.3). Full mode covers every glyph of the font, so a viewer that lays out
    /// new text in an editable field finds the right widths; subset mode covers the glyphs used, as runs of consecutive
    /// glyph IDs: [ first [w w ...] first [w] ... ].
    /// </summary>
    private CosArray BuildWidths(double scale)
    {
        if (Mode == EmbeddingMode.Full)
        {
            var all = new int[_font.NumGlyphs];
            for (var gid = 0; gid < all.Length; gid++)
            {
                all[gid] = (int)Math.Round(_font.AdvanceWidth((ushort)gid) * scale);
            }

            return CompactWidths(all);
        }

        var w = new CosArray();
        var gids = _usedGlyphs.ToList();
        var i = 0;
        while (i < gids.Count)
        {
            var runStart = i;
            while (i + 1 < gids.Count && gids[i + 1] == gids[i] + 1)
            {
                i++;
            }

            w.Add(new CosInteger(gids[runStart]));
            var widths = new CosArray();
            for (var j = runStart; j <= i; j++)
            {
                widths.Add(new CosInteger((int)Math.Round(_font.AdvanceWidth(gids[j]) * scale)));
            }

            w.Add(widths);
            i++;
        }

        return w;
    }

    /// <summary>
    /// A compact /W array for the widths of CIDs 0..n-1 (§9.7.4.3): a run of two or more equal widths becomes
    /// <c>c_first c_last w</c>; everything between such runs is grouped as <c>c [w1 w2 ...]</c>. Fonts with many
    /// same-width glyphs (CJK, monospaced) stay small.
    /// </summary>
    internal static CosArray CompactWidths(IReadOnlyList<int> widths)
    {
        var w = new CosArray();
        var i = 0;
        while (i < widths.Count)
        {
            var runEnd = i;
            while (runEnd + 1 < widths.Count && widths[runEnd + 1] == widths[i])
            {
                runEnd++;
            }

            if (runEnd > i)
            {
                w.Add(new CosInteger(i));
                w.Add(new CosInteger(runEnd));
                w.Add(new CosInteger(widths[i]));
                i = runEnd + 1;
                continue;
            }

            // Collect widths until the next run of equal widths starts.
            var start = i;
            var group = new CosArray();
            do
            {
                group.Add(new CosInteger(widths[i]));
                i++;
            }
            while (i < widths.Count && !(i + 1 < widths.Count && widths[i + 1] == widths[i]));

            w.Add(new CosInteger(start));
            w.Add(group);
        }

        return w;
    }

    /// <summary>Six uppercase letters derived from the subset bytes — unique per subset yet deterministic.</summary>
    private static string SubsetTag(byte[] subset)
    {
        Span<byte> hash = stackalloc byte[32];
        _ = SHA256.HashData(subset, hash);
        Span<char> tag = stackalloc char[6];
        for (var i = 0; i < 6; i++)
        {
            tag[i] = (char)('A' + hash[i] % 26);
        }

        return new string(tag);
    }

    /// <summary>Common heuristic: no free font exposes real stem widths, so estimate from the weight class.</summary>
    private static int EstimateStemV(ushort weightClass) => 10 + 220 * (Math.Clamp(weightClass, (ushort)100, (ushort)900) - 50) / 900;
}

/// <summary>
/// One positioned glyph: its ID, the advance adjustment (font units) applied after it, and mark
/// offsets that shift the glyph without moving the pen. Offsets are always zero from the simple
/// shaper, so the left-to-right fast path stays byte-identical.
/// </summary>
internal readonly record struct ShapedGlyph(ushort GlyphId, int KernAfter, int XOffset = 0, int YOffset = 0);

/// <summary>Result of shaping a text run: glyphs in visual order and the total advance in 1/1000 em.</summary>
internal sealed class ShapedText(IReadOnlyList<ShapedGlyph> glyphs, double width, int unitsPerEm)
{
    public IReadOnlyList<ShapedGlyph> Glyphs { get; } = glyphs;

    public double Width { get; } = width;

    /// <summary>Number of occurrences of the given glyph (used to count stretchable spaces).</summary>
    public int CountGlyph(ushort glyphId)
    {
        var count = 0;
        foreach (var glyph in Glyphs)
        {
            if (glyph.GlyphId == glyphId)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// A copy with extra advance after every occurrence of <paramref name="spaceGlyph"/> —
    /// justification for composite fonts, where the PDF word-spacing operator does not apply.
    /// </summary>
    public ShapedText WithExtraSpaceAdvance(ushort spaceGlyph, double extraFontUnitsPerSpace)
    {
        var adjusted = new ShapedGlyph[Glyphs.Count];
        var added = 0.0;
        for (var i = 0; i < Glyphs.Count; i++)
        {
            var glyph = Glyphs[i];
            if (glyph.GlyphId == spaceGlyph)
            {
                var extra = (int)Math.Round(extraFontUnitsPerSpace);
                glyph = glyph with { KernAfter = glyph.KernAfter + extra };
                added += extra;
            }

            adjusted[i] = glyph;
        }

        return new ShapedText(adjusted, Width + added * 1000.0 / unitsPerEm, unitsPerEm);
    }

    /// <summary>Identity-H character codes as a PDF hex string, e.g. &lt;00010002&gt;.</summary>
    public string ToHexString()
    {
        var sb = new StringBuilder(Glyphs.Count * 4 + 2);
        sb.Append('<');
        foreach (var glyph in Glyphs)
        {
            sb.Append(glyph.GlyphId.ToString("X4", CultureInfo.InvariantCulture));
        }

        sb.Append('>');
        return sb.ToString();
    }

    /// <summary>
    /// The text-showing operator: plain Tj when unkerned, otherwise a TJ array whose numbers are the
    /// kerning adjustments in thousandths of an em (TJ subtracts, so the sign flips).
    /// </summary>
    public string ToTextOperator()
    {
        var kerned = false;
        foreach (var glyph in Glyphs)
        {
            if (glyph.KernAfter != 0)
            {
                kerned = true;
                break;
            }
        }

        if (!kerned)
        {
            return ToHexString() + " Tj";
        }

        var sb = new StringBuilder(Glyphs.Count * 5 + 8);
        sb.Append("[<");
        foreach (var glyph in Glyphs)
        {
            sb.Append(glyph.GlyphId.ToString("X4", CultureInfo.InvariantCulture));
            if (glyph.KernAfter != 0)
            {
                var adjustment = (int)Math.Round(-glyph.KernAfter * 1000.0 / unitsPerEm);
                sb.Append("> ").Append(adjustment.ToString(CultureInfo.InvariantCulture)).Append(" <");
            }
        }

        sb.Append(">] TJ");
        return sb.ToString();
    }

    /// <summary>
    /// Size-aware emission that also honors mark offsets. Falls back to the size-independent
    /// <see cref="ToTextOperator()"/> when there are none, so glyphs without offsets stay
    /// byte-identical. X-offsets ride inside the TJ array; Y-offsets break it around a text-rise
    /// (Ts) operator, whose operand depends on the font size.
    /// </summary>
    public string ToTextOperator(double fontSize)
    {
        var hasOffset = false;
        foreach (var glyph in Glyphs)
        {
            if (glyph.XOffset != 0 || glyph.YOffset != 0)
            {
                hasOffset = true;
                break;
            }
        }

        if (!hasOffset)
        {
            return ToTextOperator();
        }

        var sb = new StringBuilder(Glyphs.Count * 8 + 16);
        var openArray = false;
        var openString = false;
        var currentRise = 0;

        void CloseString()
        {
            if (openString)
            {
                sb.Append('>');
                openString = false;
            }
        }

        void CloseArray()
        {
            if (openArray)
            {
                CloseString();
                sb.Append("] TJ\n");
                openArray = false;
            }
        }

        void EmitNumber(int value)
        {
            CloseString();
            sb.Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).Append(' ');
        }

        void EmitHex(ushort gid)
        {
            if (!openString)
            {
                sb.Append('<');
                openString = true;
            }

            sb.Append(gid.ToString("X4", CultureInfo.InvariantCulture));
        }

        foreach (var glyph in Glyphs)
        {
            var rise = (int)Math.Round(glyph.YOffset * fontSize / unitsPerEm);
            if (rise != currentRise)
            {
                CloseArray();
                sb.Append(rise.ToString(CultureInfo.InvariantCulture)).Append(" Ts\n");
                currentRise = rise;
            }

            if (!openArray)
            {
                sb.Append('[');
                openArray = true;
            }

            if (glyph.XOffset != 0)
            {
                EmitNumber((int)Math.Round(-glyph.XOffset * 1000.0 / unitsPerEm));
            }

            EmitHex(glyph.GlyphId);

            var after = (int)Math.Round((glyph.XOffset - glyph.KernAfter) * 1000.0 / unitsPerEm);
            if (after != 0)
            {
                EmitNumber(after);
            }
        }

        CloseArray();
        if (currentRise != 0)
        {
            sb.Append("0 Ts");
        }

        return sb.ToString().TrimEnd('\n');
    }
}
