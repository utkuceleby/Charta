using System.Buffers.Binary;
using System.Text;
using Charta.Cos;
using Charta.Fonts;
using Charta.Reading;
using Charta.Smoke;
using Charta.Tests.Reading;
using Xunit;

namespace Charta.Tests.Fonts;

/// <summary>
/// <see cref="PdfFont.BuildObjects"/> into any object graph, full embedding (ISO 32000-2 §9.9) and the OS/2 fsType
/// embedding permission (ISO/IEC 14496-22, 'OS/2' table).
/// </summary>
public class PdfFontEmbeddingTests
{
    /// <summary>Builds the font objects into a list; reference N is the N-th value added.</summary>
    private static (List<CosValue> Objects, CosReference Type0) Capture(PdfFont font)
    {
        var objects = new List<CosValue>();
        var type0 = font.BuildObjects(value =>
        {
            objects.Add(value);
            return new CosReference(objects.Count);
        });
        return (objects, type0);
    }

    private static CosValue At(List<CosValue> objects, CosValue? reference) =>
        objects[Assert.IsType<CosReference>(reference).ObjectNumber - 1];

    private static (CosDictionary Type0, CosDictionary CidFont, CosDictionary Descriptor, CosStream FontFile) Graph(List<CosValue> objects, CosReference type0Ref)
    {
        var type0 = Assert.IsType<CosDictionary>(At(objects, type0Ref));
        var descendants = Assert.IsType<CosArray>(type0.Get(CosNames.DescendantFonts));
        var cidFont = Assert.IsType<CosDictionary>(At(objects, descendants.Items[0]));
        var descriptor = Assert.IsType<CosDictionary>(At(objects, cidFont.Get(CosNames.FontDescriptor)));
        var fontFile = Assert.IsType<CosStream>(At(objects, descriptor.Get(CosNames.FontFile2)));
        return (type0, cidFont, descriptor, fontFile);
    }

    [Fact]
    public void FullEmbedding_FontFile2EqualsOriginal()
    {
        var original = SyntheticFont.Build();
        var font = PdfFont.Parse(original, mode: EmbeddingMode.Full);
        Assert.Equal(EmbeddingMode.Full, font.Mode);
        font.Shape("CA");

        var (objects, type0Ref) = Capture(font);
        var (type0, cidFont, descriptor, fontFile) = Graph(objects, type0Ref);

        Assert.Equal(original, fontFile.Data);
        Assert.Equal(original.Length, Assert.IsType<CosInteger>(fontFile.Dictionary.Get(CosNames.Length1)).Value);

        // A full font is not a subset, so its name has no tag (ISO 32000-2 §9.9.2), and it keeps its cmap for editing.
        Assert.Equal(CosName.Get("ChartaTest"), type0.Get(CosNames.BaseFont));
        Assert.Equal(CosName.Get("ChartaTest"), cidFont.Get(CosNames.BaseFont));
        Assert.Equal(CosName.Get("ChartaTest"), descriptor.Get(CosNames.FontName));
        Assert.Equal(3, SfntFont.Parse(fontFile.Data).MapCodepoint('C'));

        Assert.Equal(CosNames.Identity, cidFont.Get(CosNames.CidToGidMap));
        Assert.Equal(CosNames.IdentityH, type0.Get(CosNames.Encoding));
        Assert.IsType<CosStream>(At(objects, type0.Get(CosNames.ToUnicode)));

        // W covers every glyph of the font (not only those used), so a viewer laying out new text while the user edits
        // gets the right widths: .notdef 500, then gids 1..3 all 600, compacted to a c_first c_last w range.
        var w = Assert.IsType<CosArray>(cidFont.Get(CosNames.W));
        Assert.Equal("[0 [500] 1 3 600]", Serialize(w));
    }

    [Theory]
    [InlineData(new[] { 500, 600, 600, 600 }, "[0 [500] 1 3 600]")]
    [InlineData(new[] { 500, 600, 700, 800, 800, 900 }, "[0 [500 600 700] 3 4 800 5 [900]]")]
    [InlineData(new[] { 250, 250, 250, 250, 250 }, "[0 4 250]")]
    [InlineData(new[] { 100, 200 }, "[0 [100 200]]")]
    [InlineData(new[] { 100 }, "[0 [100]]")]
    public void CompactWidths_RangesForEqualRuns_ArraysOtherwise(int[] widths, string expected)
    {
        Assert.Equal(expected, Serialize(PdfFont.CompactWidths(widths)));
    }

    [Fact]
    public void SubsetEmbedding_WidthsStayPerUsedGlyph()
    {
        var font = PdfFont.Parse(SyntheticFont.Build());
        font.Shape("CA");

        var (objects, type0Ref) = Capture(font);

        Assert.Equal("[0 [500 600] 3 [600]]", Serialize(Assert.IsType<CosArray>(Graph(objects, type0Ref).CidFont.Get(CosNames.W))));
    }

    [Fact]
    public void FullEmbedding_TtcFace_ExtractsAStandaloneFont()
    {
        var single = SyntheticFont.Build();
        var collection = WrapInCollection(single);
        var font = PdfFont.Parse(collection, 0, EmbeddingMode.Full);
        font.Shape("AB");

        var (objects, type0Ref) = Capture(font);
        var fontFile = Graph(objects, type0Ref).FontFile;

        Assert.Equal(0x00010000u, BinaryPrimitives.ReadUInt32BigEndian(fontFile.Data));
        var extracted = SfntFont.Parse(fontFile.Data);
        Assert.Equal(4, extracted.NumGlyphs);
        Assert.Equal(2, extracted.MapCodepoint('B'));
        Assert.True(extracted.TryGetTable("GPOS", out _));
        Assert.Equal(0xB1B0AFBAu, SfntAssembler.Checksum(fontFile.Data));
        Assert.Equal(fontFile.Data.Length, Assert.IsType<CosInteger>(fontFile.Dictionary.Get(CosNames.Length1)).Value);
    }

    [Fact]
    public void SubsetEmbedding_IsTheDefault_AndTagsTheName()
    {
        var font = PdfFont.Parse(SyntheticFont.Build());
        Assert.Equal(EmbeddingMode.Subset, font.Mode);
        font.Shape("A");

        var (objects, type0Ref) = Capture(font);
        var (type0, _, _, fontFile) = Graph(objects, type0Ref);

        Assert.Matches("^[A-Z]{6}\\+ChartaTest$", Assert.IsType<CosName>(type0.Get(CosNames.BaseFont)).Value);
        Assert.False(SfntFont.Parse(fontFile.Data).TryGetTable("cmap", out _));
    }

    [Fact]
    public void Mode_ChangedBeforeWriting_EmbedsTheTextShapedSoFarAsASubset()
    {
        // A filler decides at the end of a save whether a font created for full embedding is drawn only in flattened
        // content, which needs no editable font: the glyphs shaped while it was Full make up the subset.
        var font = PdfFont.Parse(SyntheticFont.Build(), mode: EmbeddingMode.Full);
        font.Shape("A");
        font.Mode = EmbeddingMode.Subset;

        var (objects, type0Ref) = Capture(font);
        var (type0, _, _, fontFile) = Graph(objects, type0Ref);

        Assert.Matches("^[A-Z]{6}\\+ChartaTest$", Assert.IsType<CosName>(type0.Get(CosNames.BaseFont)).Value);
        Assert.False(SfntFont.Parse(fontFile.Data).TryGetTable("cmap", out _));
        Assert.Throws<InvalidOperationException>(() => font.Mode = EmbeddingMode.Full);
    }

    [Fact]
    public void BuildObjects_AddsChildrenBeforeTheirParents()
    {
        var font = PdfFont.Parse(SyntheticFont.Build());
        font.Shape("CAB");

        var (objects, type0Ref) = Capture(font);

        Assert.Equal(5, objects.Count);
        Assert.Equal(5, type0Ref.ObjectNumber);
        for (var i = 0; i < objects.Count; i++)
        {
            foreach (var reference in References(objects[i]))
            {
                Assert.True(reference.ObjectNumber <= i, $"object {i + 1} refers forward to {reference.ObjectNumber}");
            }
        }
    }

    [Fact]
    public void BuildObjects_IntoReaderGraph_RewritesValid()
    {
        var input = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << >> >>")
            .Build(XrefStyle.Classic);

        byte[] rewritten;
        using (var reader = PdfDocumentReader.Open(new MemoryStream(input)))
        {
            var font = PdfFont.Parse(SyntheticFont.Build(), mode: EmbeddingMode.Full);
            font.Shape("CAB");
            var type0 = font.BuildObjects(reader.Add);

            var page = reader.Pages[0];
            page.Dictionary[CosNames.Resources] = new CosDictionary
            {
                [CosNames.Font] = new CosDictionary { [CosName.Get("F9")] = type0 },
            };
            reader.MarkChanged(page.Reference);

            using var output = new MemoryStream();
            FullRewriteWriter.Write(reader, output, PdfWriterOptions.Default);
            rewritten = output.ToArray();
        }

        using var reopened = PdfDocumentReader.Open(new MemoryStream(rewritten));
        Assert.Empty(reopened.Diagnostics);
        var fonts = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Pages[0].Resources.Get(CosNames.Font)!));
        var type0Dict = Assert.IsType<CosDictionary>(reopened.Resolve(fonts.Get(CosName.Get("F9"))!));
        Assert.Equal(CosNames.Type0, type0Dict.Get(CosNames.Subtype));
        var descendants = Assert.IsType<CosArray>(reopened.Resolve(type0Dict.Get(CosNames.DescendantFonts)!));
        var cidFont = Assert.IsType<CosDictionary>(reopened.Resolve(descendants.Items[0]));
        Assert.Equal(CosNames.CidFontType2, cidFont.Get(CosNames.Subtype));
        var descriptor = Assert.IsType<CosDictionary>(reopened.Resolve(cidFont.Get(CosNames.FontDescriptor)!));
        var fontFile = Assert.IsType<CosStream>(reopened.Resolve(descriptor.Get(CosNames.FontFile2)!));
        Assert.Equal(SyntheticFont.Build(), reopened.DecodeStream(fontFile));
        var toUnicode = Assert.IsType<CosStream>(reopened.Resolve(type0Dict.Get(CosNames.ToUnicode)!));
        Assert.Contains("<0003> <0043>", Encoding.ASCII.GetString(reopened.DecodeStream(toUnicode)), StringComparison.Ordinal);
    }

    [Fact]
    public void FullEmbedding_ToUnicodeCoversWholeCmap()
    {
        // Only "A" is shaped, but a viewer may later lay out B or C with the font (an editable field): every glyph the
        // cmap maps gets a ToUnicode entry (three, so not .notdef), the shaped text winning for the glyphs used.
        var font = PdfFont.Parse(SyntheticFont.Build('A'), mode: EmbeddingMode.Full);
        font.Shape("A");

        var (objects, type0Ref) = Capture(font);
        var (type0, _, _, _) = Graph(objects, type0Ref);
        var cmap = Encoding.ASCII.GetString(Assert.IsType<CosStream>(At(objects, type0.Get(CosNames.ToUnicode))).Data);

        Assert.Contains("3 beginbfchar", cmap, StringComparison.Ordinal);
        Assert.Contains("<0001> <0041>", cmap, StringComparison.Ordinal);
        Assert.Contains("<0002> <0042>", cmap, StringComparison.Ordinal);
        Assert.Contains("<0003> <0043>", cmap, StringComparison.Ordinal);
    }

    [Fact]
    public void SubsetEmbedding_ToUnicodeCoversOnlyShapedGlyphs()
    {
        var font = PdfFont.Parse(SyntheticFont.Build('A'));
        font.Shape("A");

        var (objects, type0Ref) = Capture(font);
        var (type0, _, _, _) = Graph(objects, type0Ref);
        var cmap = Encoding.ASCII.GetString(Assert.IsType<CosStream>(At(objects, type0.Get(CosNames.ToUnicode))).Data);

        Assert.Contains("1 beginbfchar", cmap, StringComparison.Ordinal);
        Assert.Contains("<0001> <0041>", cmap, StringComparison.Ordinal);
        Assert.DoesNotContain("<0002>", cmap, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildObjects_ThenShaping_Throws()
    {
        var font = PdfFont.Parse(SyntheticFont.Build());
        font.Shape("A");
        _ = Capture(font);

        Assert.Throws<InvalidOperationException>(() => font.Shape("B"));
    }

    [Theory]
    [InlineData(0x0000, (int)EmbeddingPermission.Installable)]
    [InlineData(0x0002, (int)EmbeddingPermission.Restricted)]
    [InlineData(0x0004, (int)EmbeddingPermission.PreviewPrint)]
    [InlineData(0x0008, (int)EmbeddingPermission.Editable)]
    [InlineData(0x0006, (int)EmbeddingPermission.PreviewPrint)] // several bits: the least restrictive wins
    [InlineData(0x000A, (int)EmbeddingPermission.Editable)]
    [InlineData(0x0302, (int)EmbeddingPermission.Restricted)]
    [InlineData(0x0100, (int)EmbeddingPermission.Installable)]  // no-subsetting alone does not restrict full embedding
    [InlineData(0x0200, (int)EmbeddingPermission.Restricted)]   // bitmap embedding only: no outline embedding
    [InlineData(0x0208, (int)EmbeddingPermission.Restricted)]   // bitmap-only overrides an editable usage bit
    public void FsType_MapsToEmbeddingPermission(int fsType, int expected)
    {
        var font = SfntFont.Parse(WithFsType(SyntheticFont.Build(weightClass: 400), (ushort)fsType));

        Assert.Equal((ushort)fsType, font.FsType);
        Assert.Equal((EmbeddingPermission)expected, font.Embedding);
    }

    [Fact]
    public void FsType_Restricted_Detected()
    {
        var font = SfntFont.Parse(WithFsType(SyntheticFont.Build(weightClass: 400), 0x0002));

        Assert.Equal(EmbeddingPermission.Restricted, font.Embedding);
    }

    [Fact]
    public void FsType_WithoutOs2_IsInstallable()
    {
        var font = SfntFont.Parse(SyntheticFont.Build());

        Assert.Equal(0, font.FsType);
        Assert.Equal(EmbeddingPermission.Installable, font.Embedding);
    }

    /// <summary>Patches OS/2 fsType (offset 8) in place; the table checksum is not checked by the parser.</summary>
    private static byte[] WithFsType(byte[] font, ushort fsType)
    {
        var patched = (byte[])font.Clone();
        var (offset, _) = FindTable(patched, "OS/2");
        BinaryPrimitives.WriteUInt16BigEndian(patched.AsSpan(offset + 8), fsType);
        return patched;
    }

    private static (int Offset, int Length) FindTable(byte[] font, string tag)
    {
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (var i = 0; i < numTables; i++)
        {
            var record = font.AsSpan(12 + i * 16);
            if (Encoding.ASCII.GetString(record[..4]) == tag)
            {
                return ((int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]), (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]));
            }
        }

        throw new InvalidOperationException($"No '{tag}' table");
    }

    /// <summary>A one-face TrueType collection: 'ttcf' header, then the font with every table offset moved by 16.</summary>
    private static byte[] WrapInCollection(byte[] font)
    {
        const int Header = 16;
        var collection = new byte[Header + font.Length];
        BinaryPrimitives.WriteUInt32BigEndian(collection, 0x74746366);              // 'ttcf'
        BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(4), 0x00010000);    // version 1.0
        BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(8), 1);             // numFonts
        BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(12), Header);       // table directory offset
        font.CopyTo(collection, Header);

        var numTables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (var i = 0; i < numTables; i++)
        {
            var offsetField = collection.AsSpan(Header + 12 + i * 16 + 8);
            BinaryPrimitives.WriteUInt32BigEndian(offsetField, BinaryPrimitives.ReadUInt32BigEndian(offsetField) + Header);
        }

        return collection;
    }

    private static IEnumerable<CosReference> References(CosValue value)
    {
        switch (value)
        {
            case CosReference r:
                yield return r;
                break;
            case CosArray array:
                foreach (var item in array.Items)
                {
                    foreach (var inner in References(item))
                    {
                        yield return inner;
                    }
                }

                break;
            case CosStream stream:
                foreach (var inner in References(stream.Dictionary))
                {
                    yield return inner;
                }

                break;
            case CosDictionary dict:
                foreach (var entry in dict.Entries)
                {
                    foreach (var inner in References(entry.Value))
                    {
                        yield return inner;
                    }
                }

                break;
        }
    }

    private static string Serialize(CosValue value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new PdfWriter(buffer))
        {
            value.Write(writer);
        }

        return Encoding.ASCII.GetString(buffer.ToArray());
    }
}
