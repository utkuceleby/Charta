using Charta.Cos;
using Charta.Reading;
using Xunit;

namespace Charta.Tests.Reading;

public class PagesAndMutationTests
{
    private static PdfDocumentReader Open(byte[] bytes) => PdfDocumentReader.Open(new MemoryStream(bytes));

    private static CosName Name(string value) => CosName.Get(value);

    [Fact]
    public void Pages_InheritResourcesAndRotate()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /Rotate 90 /MediaBox [0 0 200 300] /Resources << /Font << /F1 5 0 R >> >> >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R >>")
            .AddObject(4, "<< /Type /Page /Parent 2 0 R /CropBox [10 10 100 100] >>")
            .AddObject(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .Build(XrefStyle.Classic);
        using var reader = Open(bytes);
        var pages = reader.Pages;
        Assert.Equal(2, pages.Count);
        Assert.Equal(3, pages[0].Reference.ObjectNumber);
        Assert.Equal(4, pages[1].Reference.ObjectNumber);
        foreach (var page in pages)
        {
            Assert.Equal(90, page.Rotate);
            Assert.Equal([0.0, 0.0, 200.0, 300.0], page.MediaBox);
            Assert.True(page.Resources.ContainsKey(CosNames.Font));
        }

        Assert.Equal([0.0, 0.0, 200.0, 300.0], pages[0].CropBox);
        Assert.Equal([10.0, 10.0, 100.0, 100.0], pages[1].CropBox);
        Assert.Same(pages[0].Resources, pages[1].Resources);
    }

    [Fact]
    public void Pages_MissingMediaBox_DefaultsToLetter_AndRotateNormalised()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>")
            .AddObject(3, "<< /Parent 2 0 R /Rotate -90 >>")
            .AddObject(4, "<< /Type /Page /Parent 2 0 R /Rotate 450 >>")
            .AddObject(5, "<< /Type /Page /Parent 2 0 R /Rotate 45 >>")
            .Build(XrefStyle.Classic);
        using var reader = Open(bytes);
        Assert.Equal([270, 90, 0], reader.Pages.Select(p => p.Rotate));
        Assert.All(reader.Pages, p => Assert.Equal([0.0, 0.0, 612.0, 792.0], p.MediaBox));
        Assert.All(reader.Pages, p => Assert.Empty(p.Resources.Entries));
    }

    [Fact]
    public void Pages_KidsCycle_IsCut()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R 2 0 R 4 0 R] /Count 2 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R >>")
            .AddObject(4, "<< /Type /Page /Parent 2 0 R >>")
            .Build(XrefStyle.Classic);
        using var reader = Open(bytes);
        Assert.Equal([3, 4], reader.Pages.Select(p => p.Reference.ObjectNumber));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);
    }

    [Fact]
    public void Pages_DeepNesting_DoesNotOverflow()
    {
        var builder = new TestPdfBuilder().AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>");
        const int depth = 20000;
        for (var i = 0; i < depth; i++)
        {
            builder.AddObject(2 + i, $"<< /Type /Pages /Kids [{3 + i} 0 R] /Count 1 >>");
        }

        builder.AddObject(2 + depth, "<< /Type /Page >>");
        using var reader = Open(builder.Build(XrefStyle.Classic));
        Assert.Single(reader.Pages);
    }

    [Fact]
    public void Add_AllocatesFromSize()
    {
        var builder = new TestPdfBuilder().AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        for (var i = 3; i <= 7; i++)
        {
            builder.AddObject(i, "<< >>");
        }

        using var reader = Open(builder.Build(XrefStyle.Classic));
        Assert.Equal(8, reader.NextObjectNumber);
        var a = reader.Add(new CosInteger(1));
        var b = reader.Add(new CosInteger(2));
        Assert.Equal(new CosReference(8), a);
        Assert.Equal(new CosReference(9), b);
        Assert.Equal(10, reader.NextObjectNumber);
        Assert.Equal(2, Assert.IsType<CosInteger>(reader.Resolve(b)).Value);
    }

    [Fact]
    public void ChangedObjects_TracksReplaceMarkAndAdd()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(3, "<< /A 1 >>")
            .AddObject(4, "<< /B 1 >>")
            .Build(XrefStyle.ObjectStreams);
        using var reader = Open(bytes);
        Assert.Empty(reader.ChangedObjects);

        var three = new CosReference(3);
        var four = new CosReference(4);
        var replacement = new CosDictionary { [Name("Z")] = new CosInteger(9) };
        reader.Replace(three, replacement);
        Assert.Same(replacement, reader.Resolve(three));

        var four0 = Assert.IsType<CosDictionary>(reader.Resolve(four));
        four0[Name("C")] = new CosInteger(2);
        reader.MarkChanged(four);
        reader.MarkChanged(four);
        var added = reader.Add(CosNull.Instance);

        Assert.Equal([three, four, added], reader.ChangedObjects);
    }

    [Fact]
    public void Replace_UnknownReference_BeyondNext_Throws()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .Build(XrefStyle.Classic);
        using var reader = Open(bytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Replace(new CosReference(50), CosNull.Instance));
        reader.Replace(new CosReference(reader.NextObjectNumber - 1), CosNull.Instance);
    }

    [Fact]
    public void Pages_AreRebuiltAfterReplace()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R >>")
            .Build(XrefStyle.Classic);
        using var reader = Open(bytes);
        Assert.Single(reader.Pages);
        var replacement = new CosDictionary { [CosNames.Type] = CosNames.Page, [CosNames.Parent] = new CosReference(2) };
        reader.Replace(new CosReference(3), replacement);
        Assert.Same(replacement, reader.Pages[0].Dictionary);
        var added = reader.Add(new CosDictionary { [CosNames.Type] = CosNames.Page });
        var root = Assert.IsType<CosDictionary>(reader.Resolve(new CosReference(2)));
        root[CosNames.Kids] = new CosArray(new CosReference(3), added);
        reader.Replace(new CosReference(2), root);
        Assert.Equal(2, reader.Pages.Count);
    }

    [Fact]
    public void Replace_PackedChild_LeavesUnloadedSiblingResolvable()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(3, "<< /A 1 >>")
            .AddObject(4, "<< /B 2 >>")
            .Build(XrefStyle.ObjectStreams);
        using var reader = Open(bytes);
        reader.Replace(new CosReference(3), new CosDictionary());
        var four = Assert.IsType<CosDictionary>(reader.Resolve(new CosReference(4)));
        Assert.Equal(2, Assert.IsType<CosInteger>(four.Get(Name("B"))).Value);
    }

    [Fact]
    public void ObjectStreamContainer_CannotBeReplacedOrMarked()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .Build(XrefStyle.ObjectStreams);
        using var reader = Open(bytes);
        var container = new CosReference(reader.Xref.Entries.First(e => e.Value.Kind == XrefEntryKind.InObjectStream).Value.OffsetOrStreamNumber is var n ? (int)n : 0);
        Assert.Throws<InvalidOperationException>(() => reader.Replace(container, CosNull.Instance));
        Assert.Throws<InvalidOperationException>(() => reader.MarkChanged(container));
    }

    [Fact]
    public void Pages_NonPageTypedLeaf_IsNotAPage()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Font /BaseFont /Helvetica >>")
            .AddObject(4, "<< /Type /Page >>")
            .Build(XrefStyle.Classic);
        using var reader = Open(bytes);
        Assert.Equal([4], reader.Pages.Select(p => p.Reference.ObjectNumber));
    }
}
