using System.Buffers.Binary;
using System.Text;
using Charta.Fonts;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Fonts;

public class SfntFontTests
{
    private static SfntFont Parse() => SfntFont.Parse(SyntheticFont.Build());

    [Fact]
    public void Parse_ReadsHeaderTables()
    {
        var font = Parse();

        Assert.Equal(1000, font.UnitsPerEm);
        Assert.Equal(4, font.NumGlyphs);
        Assert.Equal(800, font.Ascender);
        Assert.Equal(-200, font.Descender);
        Assert.Equal("ChartaTest", font.PostScriptName);
        Assert.Equal(0, font.ItalicAngle);
    }

    [Theory]
    [InlineData('A', 1)]
    [InlineData('B', 2)]
    [InlineData('C', 3)]
    [InlineData('Z', 0)]
    [InlineData(' ', 0)]
    public void MapCodepoint_UsesCmapFormat4(char c, int expectedGid)
    {
        Assert.Equal(expectedGid, Parse().MapCodepoint(c));
    }

    [Theory]
    [InlineData(0, 500)]
    [InlineData(1, 600)]
    [InlineData(3, 600)]
    public void AdvanceWidth_ReadsHmtx(int gid, int expected)
    {
        Assert.Equal(expected, Parse().AdvanceWidth((ushort)gid));
    }

    [Fact]
    public void GetGlyphData_EmptyForNotdef_NonEmptyForOutlines()
    {
        var font = Parse();

        Assert.Equal(0, font.GetGlyphData(0).Length);
        Assert.True(font.GetGlyphData(1).Length > 0);
        Assert.Throws<FontFormatException>(() => font.GetGlyphData(4));
    }

    [Fact]
    public void Parse_RejectsCffFlavoredFonts()
    {
        var otto = new byte[] { 0x4F, 0x54, 0x54, 0x4F, 0, 0, 0, 0, 0, 0, 0, 0 };

        var ex = Assert.Throws<FontFormatException>(() => SfntFont.Parse(otto));
        Assert.Contains("CFF", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TruncatedHmtx_ThrowsFontFormatException()
    {
        // numberOfHMetrics is 4, so hmtx needs 16 bytes; cut to 6, a later AdvanceWidth(2) would read past the table.
        var font = SyntheticFont.Build();
        SetTableLength(font, "hmtx", 6);

        var ex = Assert.Throws<FontFormatException>(() => SfntFont.Parse(font));
        Assert.Contains("hmtx", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_HmtxWithoutTheLeftSideBearings_StillParses()
    {
        // maxp says 6 glyphs, hhea 4 metrics: a complete hmtx is 4*4 + 2*2 = 20 bytes, the font has 16. Only the metrics
        // array is read (AdvanceWidth), so a short left-side-bearing tail is harmless and many real fonts have one.
        var font = SyntheticFont.Build();
        var (maxp, _) = FindTable(font, "maxp");
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(maxp + 4), 6);

        var parsed = SfntFont.Parse(font);

        Assert.Equal(6, parsed.NumGlyphs);
        Assert.Equal(SfntFont.Parse(SyntheticFont.Build()).AdvanceWidth(2), parsed.AdvanceWidth(2));
        Assert.Equal(SfntFont.Parse(SyntheticFont.Build()).AdvanceWidth(5), parsed.AdvanceWidth(5));
    }

    private static void SetTableLength(byte[] font, string tag, uint length)
    {
        var record = FindRecord(font, tag);
        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 12), length);
    }

    private static (int Offset, int Length) FindTable(byte[] font, string tag)
    {
        var record = font.AsSpan(FindRecord(font, tag));
        return ((int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]), (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]));
    }

    private static int FindRecord(byte[] font, string tag)
    {
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (var i = 0; i < numTables; i++)
        {
            var record = 12 + (i * 16);
            if (Encoding.ASCII.GetString(font, record, 4) == tag)
            {
                return record;
            }
        }

        throw new InvalidOperationException($"No '{tag}' table");
    }

    [Fact]
    public void Parse_GarbageInput_ThrowsOnlyFontFormatException()
    {
        // Deterministic pseudo-fuzz: the parser contract is FontFormatException or success, never
        // any other exception type. The real fuzz harness extends this; this is the cheap CI floor.
        var valid = SyntheticFont.Build();
        for (var seed = 0; seed < 500; seed++)
        {
            var random = new Random(seed);
            var data = new byte[random.Next(0, valid.Length * 2)];
            random.NextBytes(data);

            // Half the corpus: valid font with a few corrupted bytes (more interesting paths).
            if (seed % 2 == 0)
            {
                data = (byte[])valid.Clone();
                for (var i = 0; i < 8; i++)
                {
                    data[random.Next(data.Length)] = (byte)random.Next(256);
                }
            }

            try
            {
                var font = SfntFont.Parse(data);
                for (ushort gid = 0; gid < font.NumGlyphs; gid++)
                {
                    try
                    {
                        _ = font.GetGlyphData(gid);
                    }
                    catch (FontFormatException)
                    {
                    }
                }

                _ = font.MapCodepoint('A');
            }
            catch (FontFormatException)
            {
            }
        }
    }

    [Fact]
    public void Reader_RejectsANegativePosition()
    {
        var reader = new SfntReader(new byte[8]) { Position = -4 };
        var rejected = false;
        try
        {
            reader.ReadUInt16();
        }
        catch (FontFormatException)
        {
            rejected = true;
        }

        Assert.True(rejected);
    }
}
