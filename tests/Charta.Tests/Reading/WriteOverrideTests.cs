using System.Text;
using Charta.Cos;
using Charta.Reading;
using Xunit;

namespace Charta.Tests.Reading;

/// <summary>
/// The writers' write-time overrides: a value written in place of an indirect object for one save, without touching
/// the reader's graph (the filler's save-scoped edits: /Perms, /XFA and /NeedAppearances removal).
/// </summary>
public class WriteOverrideTests
{
    private const string Mark = "ChartaOverrideMark";

    private static readonly CosName MarkKey = CosName.Get("ChartaMark");

    private static byte[] Sample() => new TestPdfBuilder()
        .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
        .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
        .AddObject(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << /Font << /F1 4 0 R >> >> >>")
        .AddObject(4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
        .Build(XrefStyle.Classic);

    private static PdfDocumentReader Open(byte[] bytes, string? password = null) => PdfDocumentReader.Open(new MemoryStream(bytes), password);

    private static CosReference Root(PdfDocumentReader reader) => reader.CatalogReference!;

    /// <summary>A copy of the catalog with the marker string; the reader's catalog is not touched.</summary>
    private static Dictionary<CosReference, CosValue> MarkedCatalog(PdfDocumentReader reader)
    {
        var copy = new CosDictionary();
        foreach (var (key, value) in reader.Catalog.Entries)
        {
            copy[key] = value;
        }

        copy[MarkKey] = CosString.FromAscii(Mark);
        return new Dictionary<CosReference, CosValue> { [Root(reader)] = copy };
    }

    private static string? MarkOf(PdfDocumentReader reader) =>
        reader.Catalog.Get(MarkKey) is { } raw && reader.Resolve(raw) is CosString s ? Encoding.ASCII.GetString(s.Bytes) : null;

    private static byte[] Rewrite(PdfDocumentReader reader, IReadOnlyDictionary<CosReference, CosValue>? overrides)
    {
        using var output = new MemoryStream();
        FullRewriteWriter.Write(reader, output, PdfWriterOptions.Default, overrides);
        return output.ToArray();
    }

    private static byte[] Append(PdfDocumentReader reader, IReadOnlyDictionary<CosReference, CosValue>? overrides)
    {
        using var output = new MemoryStream();
        IncrementalUpdateWriter.Write(reader, output, overrides);
        return output.ToArray();
    }

    [Fact]
    public void FullRewrite_OverrideWrittenInPlace_ReaderUntouched()
    {
        using var reader = Open(Sample());

        var output = Rewrite(reader, MarkedCatalog(reader));

        using var reopened = Open(output);
        Assert.Equal(Mark, MarkOf(reopened));
        Assert.Single(reopened.Pages);
        Assert.Null(MarkOf(reader));
        Assert.Empty(reader.ChangedObjects);

        // Without the override the next save is as before.
        using var plain = Open(Rewrite(reader, null));
        Assert.Null(MarkOf(plain));
    }

    [Fact]
    public void FullRewrite_OverrideOfAReachableObject_IsFollowed()
    {
        using var reader = Open(Sample());
        var font = new CosDictionary { [CosNames.Type] = CosNames.Font, [CosNames.Subtype] = CosName.Get("Type1"), [CosNames.BaseFont] = CosName.Get("Courier") };

        var output = Rewrite(reader, new Dictionary<CosReference, CosValue> { [new CosReference(4)] = font });

        using var reopened = Open(output);
        var resources = (CosDictionary)reopened.Resolve(reopened.Pages[0].Dictionary.Get(CosNames.Resources)!);
        var fonts = (CosDictionary)reopened.Resolve(resources.Get(CosNames.Font)!);
        var f1 = (CosDictionary)reopened.Resolve(fonts.Get(CosName.Get("F1"))!);
        Assert.Equal(CosName.Get("Courier"), f1.Get(CosNames.BaseFont));
        Assert.Equal(CosName.Get("Helvetica"), ((CosDictionary)reader.GetObject(new CosReference(4))).Get(CosNames.BaseFont));
    }

    [Fact]
    public void Incremental_OverrideAppendedAsChange_ReaderUntouched()
    {
        var original = Sample();
        using var reader = Open(original);

        var output = Append(reader, MarkedCatalog(reader));

        Assert.True(output.Length > original.Length);
        Assert.True(output.AsSpan(0, original.Length).SequenceEqual(original));
        using var reopened = Open(output);
        Assert.Equal(Mark, MarkOf(reopened));
        Assert.Null(MarkOf(reader));
        Assert.Empty(reader.ChangedObjects);
        Assert.Equal(original, Append(reader, null));
    }

    [Fact]
    public void Incremental_OverrideWinsOverAChangedObject_WrittenOnce()
    {
        var original = Sample();
        using var reader = Open(original);
        var replaced = new CosDictionary();
        foreach (var (key, value) in reader.Catalog.Entries)
        {
            replaced[key] = value;
        }

        replaced[MarkKey] = CosString.FromAscii("replaced");
        reader.Replace(Root(reader), replaced);

        var output = Append(reader, MarkedCatalog(reader));

        using var reopened = Open(output);
        Assert.Equal(Mark, MarkOf(reopened));
        var tail = Encoding.Latin1.GetString(output, original.Length, output.Length - original.Length);
        Assert.Single(tail.Split('\n'), line => line == "1 0 obj");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Override_Encrypted_IsEncryptedWithTheFile(bool incremental)
    {
        var input = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", "Reading", "enc-aes-128.pdf"));
        using var reader = Open(input, "user");

        var output = incremental ? Append(reader, MarkedCatalog(reader)) : Rewrite(reader, MarkedCatalog(reader));

        Assert.DoesNotContain(Mark, Encoding.Latin1.GetString(output), StringComparison.Ordinal);
        using var reopened = Open(output, "user");
        Assert.NotNull(reopened.Security);
        Assert.Equal(Mark, MarkOf(reopened));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Override_OfAnUnusedNumber_Throws(bool incremental)
    {
        using var reader = Open(Sample());
        var overrides = new Dictionary<CosReference, CosValue> { [new CosReference(reader.NextObjectNumber)] = new CosDictionary() };

        Assert.Throws<ArgumentOutOfRangeException>(() => incremental ? Append(reader, overrides) : Rewrite(reader, overrides));
    }

    [Fact]
    public void Override_OfAnObjectStreamContainer_Throws()
    {
        // Like Replace: an object stream that holds other objects cannot be overridden (the writers do not emit it).
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .Build(XrefStyle.ObjectStreams);
        using var reader = Open(bytes);
        var container = new CosReference((int)reader.Xref.Entries.First(e => e.Value.Kind == XrefEntryKind.InObjectStream).Value.OffsetOrStreamNumber);
        var overrides = new Dictionary<CosReference, CosValue> { [container] = new CosDictionary() };

        Assert.Throws<InvalidOperationException>(() => Rewrite(reader, overrides));
        Assert.Throws<InvalidOperationException>(() => Append(reader, overrides));
    }
}
