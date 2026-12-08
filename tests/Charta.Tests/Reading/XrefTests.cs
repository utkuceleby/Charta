using Charta.Cos;
using Charta.Reading;
using Xunit;

namespace Charta.Tests.Reading;

public class XrefTests
{
    private static TestPdfBuilder Basic() => new TestPdfBuilder()
        .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
        .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
        .AddObject(4, "<< /Marker /Four >>")
        .AddObject(5, "<< /Marker /Five >>");

    private static PdfDocumentReader OpenBytes(byte[] bytes) => PdfDocumentReader.Open(new MemoryStream(bytes));

    private static CosName Marker(CosValue value) =>
        Assert.IsType<CosName>(Assert.IsType<CosDictionary>(value).Get(CosName.Get("Marker")));

    [Theory]
    [InlineData("hello-classic.pdf")]
    [InlineData("hello-xrefstream.pdf")]
    public void Opens_ChartaGoldens(string file)
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Golden", file));
        using var reader = PdfDocumentReader.Open(stream);
        Assert.Equal("Catalog", Assert.IsType<CosName>(reader.Catalog.Get(CosName.Get("Type"))).Value);
        Assert.Empty(reader.Diagnostics);
    }

    [Theory]
    [InlineData(XrefStyle.Classic)]
    [InlineData(XrefStyle.Stream)]
    [InlineData(XrefStyle.ObjectStreams)]
    [InlineData(XrefStyle.Hybrid)]
    public void Opens_EveryXrefStyle(XrefStyle style)
    {
        using var reader = OpenBytes(Basic().Build(style));
        Assert.Equal("Four", Marker(reader.Resolve(new CosReference(4))).Value);
        Assert.Equal("Catalog", Assert.IsType<CosName>(reader.Catalog.Get(CosName.Get("Type"))).Value);
        Assert.Empty(reader.Diagnostics);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    public void XrefEntries_TolerateEolVariants(string eol)
    {
        using var reader = OpenBytes(Basic().Build(XrefStyle.Classic, eol: eol));
        Assert.Equal("Five", Marker(reader.Resolve(new CosReference(5))).Value);
        Assert.Empty(reader.Diagnostics);
    }

    [Fact]
    public void Update_NewestDefinitionWins_FreedIsNull()
    {
        var builder = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(4, "<< /Marker /old >>")
            .AddObject(5, "<< /Marker /gone >>");
        builder.Build(XrefStyle.Classic);
        var bytes = builder.AppendUpdate(
            new Dictionary<int, string> { [4] = "<< /Marker /new >>" }, freed: [5]);
        using var reader = OpenBytes(bytes);
        Assert.Equal("new", Marker(reader.Resolve(new CosReference(4))).Value);
        Assert.Same(CosNull.Instance, reader.Resolve(new CosReference(5)));
        Assert.Same(CosNull.Instance, reader.Resolve(new CosReference(99)));
    }

    [Fact]
    public void Update_OverStreamBase_NewestWins()
    {
        var builder = Basic();
        builder.Build(XrefStyle.ObjectStreams);
        var bytes = builder.AppendUpdate(new Dictionary<int, string> { [4] = "<< /Marker /new >>" });
        using var reader = OpenBytes(bytes);
        Assert.Equal("new", Marker(reader.Resolve(new CosReference(4))).Value);
        Assert.Equal("Five", Marker(reader.Resolve(new CosReference(5))).Value);
    }

    [Fact]
    public void PrevLoop_DoesNotHang()
    {
        var builder = Basic();
        builder.Build(XrefStyle.Classic);
        var bytes = builder.AppendUpdate(
            new Dictionary<int, string> { [1] = "<< /Type /Catalog /Pages 2 0 R >>", [4] = "<< /Marker /Four >>" },
            trailerExtras: "/Prev 0");
        // Point /Prev at the update's own xref offset.
        var text = System.Text.Encoding.Latin1.GetString(bytes);
        var self = builder.LastXrefOffset;
        text = text.Replace("/Prev 0", "/Prev " + self, StringComparison.Ordinal);
        using var reader = OpenBytes(System.Text.Encoding.Latin1.GetBytes(text));
        Assert.Equal("Four", Marker(reader.Resolve(new CosReference(4))).Value);
    }

    [Fact]
    public void NonSeekableInput_IsBuffered()
    {
        var bytes = Basic().Build(XrefStyle.Classic);
        using var reader = PdfDocumentReader.Open(new ForwardOnlyStream(bytes));
        Assert.Equal("Four", Marker(reader.Resolve(new CosReference(4))).Value);
        Assert.Equal(bytes.Length, reader.OriginalBytes.Length);
    }

    [Fact]
    public void MissingStartXref_ThrowsFormatException()
    {
        var bytes = System.Text.Encoding.Latin1.GetBytes("%PDF-1.7\n1 0 obj\n<< >>\nendobj\n");
        Assert.Throws<PdfFormatException>(() => OpenBytes(bytes));
    }

    [Fact]
    public void Hybrid_PackedObjectMarkedFreeInTable_ResolvesFromXRefStm()
    {
        using var reader = OpenBytes(Basic().Build(XrefStyle.Hybrid));
        Assert.Equal(XrefEntryKind.InObjectStream, reader.Xref.Entries[4].Kind);
        Assert.Equal("Four", Marker(reader.Resolve(new CosReference(4))).Value);
    }

    [Fact]
    public void Hybrid_InUseInBothTableAndStream_TableWins()
    {
        var builder = Basic().AddHybridOverlap(4, "<< /Marker /table >>", "<< /Marker /stream >>");
        using var reader = OpenBytes(builder.Build(XrefStyle.Hybrid));
        Assert.Equal(XrefEntryKind.InFile, reader.Xref.Entries[4].Kind);
        Assert.Equal("table", Marker(reader.Resolve(new CosReference(4))).Value);
        Assert.Equal("Five", Marker(reader.Resolve(new CosReference(5))).Value);
    }

    [Fact]
    public void Hybrid_UpdateRedefiningPackedObject_UpdateWins()
    {
        var builder = Basic();
        builder.Build(XrefStyle.Hybrid);
        var bytes = builder.AppendUpdate(new Dictionary<int, string> { [4] = "<< /Marker /new >>" });
        using var reader = OpenBytes(bytes);
        Assert.Equal("new", Marker(reader.Resolve(new CosReference(4))).Value);
        Assert.Equal("Five", Marker(reader.Resolve(new CosReference(5))).Value);
    }

    [Fact]
    public void Hybrid_XRefStmPointingAtClassicSection_IsRepaired()
    {
        var builder = Basic();
        var bytes = builder.Build(XrefStyle.Hybrid);
        var text = System.Text.Encoding.Latin1.GetString(bytes);
        var table = text.LastIndexOf("\nxref\n", StringComparison.Ordinal) + 1;
        var patched = System.Text.RegularExpressions.Regex.Replace(text, @"/XRefStm \d+", "/XRefStm " + table);
        using var reader = OpenBytes(System.Text.Encoding.Latin1.GetBytes(patched));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
        Assert.Equal("Four", Marker(reader.Resolve(new CosReference(4))).Value);
    }

    [Fact]
    public void ClassicEntry_NegativeOffset_IsRepaired()
    {
        var head = "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\n";
        var file = head + "xref\n0 2\n0000000000 65535 f \n-000000005 00000 n \ntrailer\n<< /Size 2 /Root 1 0 R >>\n"
            + "startxref\n" + head.Length + "\n%%EOF\n";
        using var reader = OpenBytes(System.Text.Encoding.Latin1.GetBytes(file));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("9223372036854775807")]
    [InlineData("100000")]
    public void ObjectStream_BadMemberOffset_ThrowsFormatException(string memberOffset)
    {
        // Uncompressed object stream (obj 2) holding object 1; xref stream (obj 3) is uncompressed too.
        var header = "1 " + memberOffset + " ";
        var objStm = $"2 0 obj\n<< /Type /ObjStm /N 1 /First {header.Length} /Length {header.Length + 20} >>\nstream\n"
            + header + "<< /Type /Catalog >>      \nendstream\nendobj\n";
        var prefix = "%PDF-1.7\n";
        var xrefOffset = prefix.Length + objStm.Length;
        var rows = new byte[]
        {
            0, 0, 0, 255,
            2, 0, 2, 0,
            1, 0, (byte)prefix.Length, 0,
            1, (byte)(xrefOffset >> 8), (byte)xrefOffset, 0,
        };
        var xref = $"3 0 obj\n<< /Type /XRef /Size 4 /W [1 2 1] /Root 1 0 R /Length {rows.Length} >>\nstream\n";
        using var ms = new MemoryStream();
        ms.Write(System.Text.Encoding.Latin1.GetBytes(prefix + objStm + xref));
        ms.Write(rows);
        ms.Write(System.Text.Encoding.Latin1.GetBytes("\nendstream\nendobj\nstartxref\n" + xrefOffset + "\n%%EOF\n"));
        Assert.Throws<PdfFormatException>(() => OpenBytes(ms.ToArray()));
    }

    [Fact]
    public void LongIndirectLengthChain_DoesNotRecurseUnbounded()
    {
        const int count = 6000;
        var builder = new TestPdfBuilder().AddObject(1, "<< /Type /Catalog >>");
        for (var i = 0; i < count; i++)
        {
            var length = i == count - 1 ? "1" : $"{10 + i + 1} 0 R";
            builder.AddObject(10 + i, $"<< /Length {length} >>\nstream\nx\nendstream");
        }

        using var reader = OpenBytes(builder.Build(XrefStyle.Classic));
        Assert.IsType<CosStream>(reader.Resolve(new CosReference(10)));
    }

    private sealed class ForwardOnlyStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
