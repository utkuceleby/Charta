using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using Charta;
using Charta.Fonts;
using Charta.Shaping.HarfBuzz;
using Charta.Smoke;
using Xunit;

namespace Charta.Shaping.HarfBuzz.Tests;

/// <summary>
/// HarfBuzz shaping tests. Glyph-level assertions run against a system Arabic-capable font
/// (Windows-conditional); the loads-and-shapes test runs everywhere the native binary is present
/// (including Linux CI). These use the shapers directly, not the global registry, so they never
/// disturb other test assemblies.
/// </summary>
public class HarfBuzzShaperTests
{
    private static byte[]? ArabicFont()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "arial.ttf");
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private static SfntFont Parse(byte[] data) => SfntFont.Parse(data);

    [Fact]
    public void HarfBuzz_LoadsAndShapesLatin_Everywhere()
    {
        var data = ArabicFont() ?? (OperatingSystem.IsLinux() && File.Exists("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf")
            ? File.ReadAllBytes("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf")
            : null);
        if (data is null)
        {
            return;
        }

        var shaper = new HarfBuzzShaper();
        var glyphs = shaper.Shape(Parse(data), "Hello", ShaperDirection.LeftToRight);

        Assert.Equal(5, glyphs.Count);
        Assert.All(glyphs, g => Assert.NotEqual(0, g.GlyphId));
    }

    [Fact]
    public void Arabic_JoiningProducesContextualForms()
    {
        var data = ArabicFont();
        if (data is null)
        {
            return;
        }

        var font = Parse(data);
        var simple = new SimpleTextShaper();
        var harfbuzz = new HarfBuzzShaper();

        // Three connected beh letters. The simple shaper gives three identical isolated glyphs;
        // HarfBuzz gives initial, medial, and final forms — three DIFFERENT glyph ids.
        const string beh = "ببب";
        var simpleGlyphs = simple.Shape(font, beh, ShaperDirection.RightToLeft);
        var hbGlyphs = harfbuzz.Shape(font, beh, ShaperDirection.RightToLeft);

        Assert.Equal(3, simpleGlyphs.Count);
        Assert.Single(simpleGlyphs.Select(g => g.GlyphId).Distinct()); // simple: all the same isolated form

        Assert.Equal(3, hbGlyphs.Count);
        Assert.True(
            hbGlyphs.Select(g => g.GlyphId).Distinct().Count() >= 2,
            "HarfBuzz should produce distinct contextual (initial/medial/final) forms.");
    }

    [Fact]
    public void Arabic_LamAlef_FormsLigature()
    {
        var data = ArabicFont();
        if (data is null)
        {
            return;
        }

        var font = Parse(data);
        var harfbuzz = new HarfBuzzShaper();

        // Lam + Alef is a mandatory ligature in Arabic: two input codepoints → one glyph.
        var glyphs = harfbuzz.Shape(font, "لا", ShaperDirection.RightToLeft);

        Assert.Single(glyphs);
        Assert.Equal(0, glyphs[0].ClusterStart); // the ligature maps back to the whole source
        Assert.Equal(2, glyphs[0].ClusterLength);
    }

    [Fact]
    public void Register_SuppressesDiagnostic_AndGeneratesArabic()
    {
        var data = ArabicFont();
        if (data is null)
        {
            return;
        }

        ChartaHarfBuzz.Register();
        FontManager.RegisterFont(data);

        var document = Document.Create(doc => doc.Page(page =>
            page.Content().Text("مرحبا بالعالم").FontFamily("Arial")));

        using var buffer = new MemoryStream();
        var result = document.GeneratePdf(buffer);

        Assert.Equal(1, result.PageCount);
        Assert.Empty(result.Diagnostics); // no "needs shaping" diagnostic once HarfBuzz is active
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(buffer.ToArray(), 0, 4));
    }

    [Fact]
    public void CollectionFace_IsShapedWithItsOwnGlyphs()
    {
        var collection = BuildCollection(SyntheticFont.Build('A'), SyntheticFont.Build('K'));
        var face0 = SfntFont.Parse(collection, 0);
        var face1 = SfntFont.Parse(collection, 1);
        var shaper = new HarfBuzzShaper();

        Assert.Equal(face0.MapCodepoint('A'), shaper.Shape(face0, "A", ShaperDirection.LeftToRight)[0].GlyphId);
        Assert.NotEqual(0, face1.MapCodepoint('K'));
        Assert.Equal(face1.MapCodepoint('K'), shaper.Shape(face1, "K", ShaperDirection.LeftToRight)[0].GlyphId);
    }

    [Fact]
    public void Shaper_DoesNotKeepFontsAlive()
    {
        var shaper = new HarfBuzzShaper();
        var weak = ShapeWithFreshFont(shaper);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(weak.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ShapeWithFreshFont(HarfBuzzShaper shaper)
    {
        var font = SfntFont.Parse(SyntheticFont.Build());
        Assert.Single(shaper.Shape(font, "A", ShaperDirection.LeftToRight));
        return new WeakReference(font);
    }

    [Fact]
    public void LongCluster_LengthsCoverTheText()
    {
        var font = SfntFont.Parse(SyntheticFont.Build());
        var text = "e" + new string((char)0x0301, 20_000);
        var glyphs = new HarfBuzzShaper().Shape(font, text, ShaperDirection.LeftToRight);

        var total = 0;
        var previousStart = -1;
        foreach (var glyph in glyphs)
        {
            if (glyph.ClusterStart != previousStart)
            {
                total += glyph.ClusterLength;
                previousStart = glyph.ClusterStart;
            }
        }

        Assert.Equal(text.Length, total);
    }

    [Fact]
    public void DistinctClusters_EachGlyphCoversItsOwnText()
    {
        var font = SfntFont.Parse(SyntheticFont.Build());
        var glyphs = new HarfBuzzShaper().Shape(font, "ABC", ShaperDirection.LeftToRight);

        Assert.Equal([0, 1, 2], glyphs.Select(g => g.ClusterStart));
        Assert.All(glyphs, g => Assert.Equal(1, g.ClusterLength));
    }

    [Fact]
    public void ClusterEnds_LeftToRight_UsesTheNextDifferentCluster()
    {
        var infos = Infos(0, 0, 2, 4);

        Assert.Equal([2, 2, 4, 6], HarfBuzzShaper.ClusterEnds(infos, ShaperDirection.LeftToRight, 6));
    }

    [Fact]
    public void ClusterEnds_RightToLeft_UsesThePreviousDifferentCluster()
    {
        var infos = Infos(4, 4, 2, 0);

        Assert.Equal([6, 6, 4, 2], HarfBuzzShaper.ClusterEnds(infos, ShaperDirection.RightToLeft, 6));
    }

    private static global::HarfBuzzSharp.GlyphInfo[] Infos(params uint[] clusters) =>
        clusters.Select(c => new global::HarfBuzzSharp.GlyphInfo { Cluster = c }).ToArray();

    [Fact]
    public void FailedConstruction_DoesNotBreakFinalization()
    {
        var font = SfntFont.Parse(SyntheticFont.Build());

        AttemptFailingConstruction(font);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AttemptFailingConstruction(SfntFont font) =>
        Assert.Throws<InvalidOperationException>(() => new HarfBuzzShaper.HarfBuzzFont(font, () => throw new InvalidOperationException()));

    /// <summary>A TrueType collection ('ttcf' v1) of the given fonts, each font's table offsets moved to its place in the file.</summary>
    private static byte[] BuildCollection(params byte[][] fonts)
    {
        var header = 12 + 4 * fonts.Length;
        var total = header + fonts.Sum(f => f.Length);
        var collection = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(collection, 0x74746366);              // 'ttcf'
        BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(4), 0x00010000);    // version 1.0
        BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(8), (uint)fonts.Length);

        var position = header;
        for (var n = 0; n < fonts.Length; n++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(12 + 4 * n), (uint)position);
            fonts[n].CopyTo(collection, position);

            var numTables = BinaryPrimitives.ReadUInt16BigEndian(fonts[n].AsSpan(4));
            for (var i = 0; i < numTables; i++)
            {
                var offsetField = collection.AsSpan(position + 12 + i * 16 + 8);
                BinaryPrimitives.WriteUInt32BigEndian(offsetField, BinaryPrimitives.ReadUInt32BigEndian(offsetField) + (uint)position);
            }

            position += fonts[n].Length;
        }

        return collection;
    }
}
