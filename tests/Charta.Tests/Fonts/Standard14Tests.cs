using Charta.Cos;
using Charta.Fonts;
using Xunit;

namespace Charta.Tests.Fonts;

/// <summary>Standard-14 metrics from the Adobe Core 14 AFM files, and the simple encodings of ISO 32000-2 Annex D.</summary>
public class Standard14Tests
{
    private static readonly string[] AllFourteen =
    [
        "Helvetica", "Helvetica-Bold", "Helvetica-Oblique", "Helvetica-BoldOblique",
        "Times-Roman", "Times-Bold", "Times-Italic", "Times-BoldItalic",
        "Courier", "Courier-Bold", "Courier-Oblique", "Courier-BoldOblique",
        "Symbol", "ZapfDingbats",
    ];

    [Theory]
    [InlineData((byte)'4', 36, -14, 811, 705)] // a20, the check
    [InlineData((byte)'l', 35, -14, 757, 705)] // a71, the filled circle
    [InlineData((byte)'8', 36, -13, 642, 705)] // a24, the cross
    public void ZapfDingbats_GlyphBBox_MatchesTheAfm(byte code, double left, double bottom, double right, double top)
    {
        var font = Assert.IsType<Standard14Font>(Standard14Font.FromBaseFont("ZapfDingbats"));

        Assert.True(font.TryGetGlyphBBox(code, out var box));
        Assert.Equal((left, bottom, right, top), box);
    }

    [Fact]
    public void GlyphBBox_TextFontOrUnencodedCode_ReturnsFalse()
    {
        // Only Symbol and ZapfDingbats carry glyph boxes; a code ZapfDingbats leaves undefined has none either.
        Assert.False(Assert.IsType<Standard14Font>(Standard14Font.FromBaseFont("Helvetica")).TryGetGlyphBBox((byte)'A', out _));
        Assert.False(Assert.IsType<Standard14Font>(Standard14Font.FromBaseFont("ZapfDingbats")).TryGetGlyphBBox(0x01, out _));
    }

    [Fact]
    public void Helvetica_WidthOfA_Is667()
    {
        var font = Assert.IsType<Standard14Font>(Standard14Font.FromBaseFont("Helvetica"));

        Assert.Equal(667, font.Width((byte)'A'));
        Assert.Equal(278, font.Width((byte)' '));
        Assert.Equal(718, font.Ascent);
        Assert.Equal(-207, font.Descent);
        Assert.Equal(718, font.CapHeight);
    }

    [Fact]
    public void Helvetica_TryEncode_FailsForGbreve()
    {
        var font = Standard14Font.FromBaseFont("Helvetica")!;

        Assert.False(font.TryEncode("Ağrı", out _));
        Assert.True(font.TryEncode("Café €5", out var codes));
        Assert.Equal(new byte[] { 0x43, 0x61, 0x66, 0xE9, 0x20, 0x80, 0x35 }, codes);
    }

    [Fact]
    public void ZapfDingbats_Check4_HasWidth()
    {
        var font = Assert.IsType<Standard14Font>(Standard14Font.FromBaseFont("ZapfDingbats"));

        Assert.Equal(846, font.Width((byte)'4')); // a20, the check mark Acrobat uses for check boxes
        Assert.True(font.TryEncode("✔", out var codes));
        Assert.Equal(new byte[] { 0x34 }, codes);
        Assert.False(font.TryEncode("A", out _));
    }

    [Fact]
    public void Symbol_UsesItsBuiltInEncoding()
    {
        var font = Standard14Font.FromBaseFont("Symbol")!;

        Assert.True(font.TryEncode("α", out var codes));
        Assert.Equal(new byte[] { 0x61 }, codes);
        Assert.Equal(631, font.Width(0x61));
        Assert.Null(font.BuildFontDictionary().Get(CosNames.Encoding));
    }

    [Fact]
    public void AllFourteen_LoadWithMetrics()
    {
        foreach (var name in AllFourteen)
        {
            var font = Assert.IsType<Standard14Font>(Standard14Font.FromBaseFont(name));
            Assert.Equal(name, font.BaseFontName);
            Assert.True(font.Width((byte)' ') > 0, name);
            Assert.True(font.Ascent > 0, name);
            Assert.True(font.Descent < 0, name);
            Assert.True(font.CapHeight > 0, name);
        }
    }

    [Theory]
    [InlineData("Arial", "Helvetica")]
    [InlineData("ArialMT", "Helvetica")]
    [InlineData("Arial,Bold", "Helvetica-Bold")]
    [InlineData("Arial-BoldItalicMT", "Helvetica-BoldOblique")]
    [InlineData("Arial-Bold", "Helvetica-Bold")]
    [InlineData("Arial-Italic", "Helvetica-Oblique")]
    [InlineData("Arial-BoldItalic", "Helvetica-BoldOblique")]
    [InlineData("Arial,Italic", "Helvetica-Oblique")]
    [InlineData("Arial,BoldItalic", "Helvetica-BoldOblique")]
    [InlineData("TimesNewRoman,Bold", "Times-Bold")]
    [InlineData("TimesNewRoman,BoldItalic", "Times-BoldItalic")]
    [InlineData("TimesNewRoman-Bold", "Times-Bold")]
    [InlineData("TimesNewRoman-Italic", "Times-Italic")]
    [InlineData("TimesNewRoman-BoldItalic", "Times-BoldItalic")]
    [InlineData("CourierNew,Bold", "Courier-Bold")]
    [InlineData("CourierNew,Italic", "Courier-Oblique")]
    [InlineData("CourierNew-Bold", "Courier-Bold")]
    [InlineData("CourierNew-Italic", "Courier-Oblique")]
    [InlineData("CourierNew-BoldItalic", "Courier-BoldOblique")]
    [InlineData("TimesNewRoman", "Times-Roman")]
    [InlineData("TimesNewRoman,Italic", "Times-Italic")]
    [InlineData("TimesNewRomanPS-BoldMT", "Times-Bold")]
    [InlineData("CourierNew", "Courier")]
    [InlineData("CourierNew,BoldItalic", "Courier-BoldOblique")]
    [InlineData("Courier-BoldOblique", "Courier-BoldOblique")]
    public void FromBaseFont_MapsAliases(string baseFont, string expected)
    {
        Assert.Equal(expected, Standard14Font.FromBaseFont(baseFont)?.BaseFontName);
    }

    [Theory]
    [InlineData("Helv")]
    [InlineData("ABCDEF+Helvetica")]
    [InlineData("helvetica")]
    [InlineData("Calibri")]
    [InlineData("")]
    public void FromBaseFont_UnknownNamesAreNull(string baseFont)
    {
        Assert.Null(Standard14Font.FromBaseFont(baseFont));
    }

    [Fact]
    public void BuildFontDictionary_TextFontIsWinAnsiType1()
    {
        var dict = Standard14Font.FromBaseFont("Arial,Bold")!.BuildFontDictionary();

        Assert.Equal(CosNames.Font, dict.Get(CosNames.Type));
        Assert.Equal(CosName.Get("Type1"), dict.Get(CosNames.Subtype));
        Assert.Equal(CosName.Get("Helvetica-Bold"), dict.Get(CosNames.BaseFont));
        Assert.Equal(CosName.Get("WinAnsiEncoding"), dict.Get(CosNames.Encoding));
    }

    [Fact]
    public void BuildFontDictionary_ZapfDingbatsHasNoEncoding()
    {
        var dict = Standard14Font.FromBaseFont("ZapfDingbats")!.BuildFontDictionary();

        Assert.Equal(CosName.Get("ZapfDingbats"), dict.Get(CosNames.BaseFont));
        Assert.Null(dict.Get(CosNames.Encoding));
    }

    [Fact]
    public void WinAnsi_Annex_D_Specials()
    {
        var winAnsi = SimpleEncodings.WinAnsi;

        Assert.Equal(0x20AC, winAnsi.ToUnicode(0x80));  // Euro
        Assert.Equal(0x0160, winAnsi.ToUnicode(0x8A));  // Scaron
        Assert.Equal(0x00A0, winAnsi.ToUnicode(0xA0));  // the second code of space
        Assert.Equal(-1, winAnsi.ToUnicode(0x81));
        Assert.Equal(-1, winAnsi.ToUnicode(0x7F));
        Assert.Equal(-1, winAnsi.ToUnicode(0x1F));
        Assert.False(winAnsi.TryEncode("ı", out _));
    }

    [Fact]
    public void PdfDoc_RoundTrip_AllMappedBytes()
    {
        var pdfDoc = SimpleEncodings.PdfDoc;
        var mapped = 0;
        for (var code = 0; code < 256; code++)
        {
            if (pdfDoc.ToUnicode((byte)code) < 0)
            {
                continue;
            }

            mapped++;
            var text = pdfDoc.Decode([(byte)code]);
            Assert.True(pdfDoc.TryEncode(text, out var bytes), $"0x{code:X2}");
            Assert.Equal(new[] { (byte)code }, bytes);
        }

        // 256 codes minus the undefined ones: 0x00–0x08, 0x0B, 0x0C, 0x0E–0x17, 0x7F, 0x9F, 0xAD.
        Assert.Equal(256 - 9 - 2 - 10 - 3, mapped);
    }

    [Fact]
    public void PdfDoc_Annex_D_DiffersFromLatin1()
    {
        var pdfDoc = SimpleEncodings.PdfDoc;

        Assert.Equal(0x02D8, pdfDoc.ToUnicode(0x18));  // breve
        Assert.Equal(0x02DC, pdfDoc.ToUnicode(0x1F));  // small tilde
        Assert.Equal(0x2022, pdfDoc.ToUnicode(0x80));  // bullet
        Assert.Equal(0x0131, pdfDoc.ToUnicode(0x9A));  // dotless i
        Assert.Equal(0x20AC, pdfDoc.ToUnicode(0xA0));  // Euro
        Assert.Equal(0x00E9, pdfDoc.ToUnicode(0xE9));
        Assert.Equal(-1, pdfDoc.ToUnicode(0x9F));
        Assert.Equal(-1, pdfDoc.ToUnicode(0xAD));
        Assert.Equal(-1, pdfDoc.ToUnicode(0x7F));
        Assert.Equal("\n\r\t", pdfDoc.Decode([0x0A, 0x0D, 0x09]));

        Assert.True(pdfDoc.TryEncode("ı€é", out var bytes));
        Assert.Equal(new byte[] { 0x9A, 0xA0, 0xE9 }, bytes);
        Assert.False(pdfDoc.TryEncode("ğ", out _));
        Assert.False(pdfDoc.TryEncode(" ", out _)); // 0xA0 is the Euro, not the no-break space
    }

    [Fact]
    public void PdfDoc_Decode_UndefinedByteKeepsItsLatin1Value()
    {
        Assert.Equal("A\u009FB", SimpleEncodings.PdfDoc.Decode([0x41, 0x9F, 0x42]));
    }
}
