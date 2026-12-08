using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.Reading;
using Xunit;

namespace Charta.Tests.Reading;

/// <summary>Serial: <see cref="Rebuild_HostileUnterminatedObjects_IsLinear"/> measures time, and parallel classes skew it.</summary>
[Collection(SerialReadingTests.Name)]
public class RepairTests
{
    private static TestPdfBuilder Basic() => new TestPdfBuilder()
        .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
        .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
        .AddObject(4, "<< /Marker /Four >>")
        .AddObject(5, "<< /Marker /Five >>");

    private static PdfDocumentReader OpenBytes(byte[] bytes) => PdfDocumentReader.Open(new MemoryStream(bytes));

    private static string Marker(CosValue value) =>
        Assert.IsType<CosName>(Assert.IsType<CosDictionary>(value).Get(CosName.Get("Marker"))).Value;

    private static bool Has(PdfDocumentReader reader, PdfReadDiagnosticCode code) =>
        reader.Diagnostics.Any(d => d.Code == code);

    [Fact]
    public void MissingXref_IsRebuilt()
    {
        var builder = Basic();
        var bytes = builder.Build(XrefStyle.Classic);
        var stripped = bytes[..(int)builder.LastXrefOffset];
        using var reader = OpenBytes(stripped);
        Assert.Equal("Four", Marker(reader.Resolve(new CosReference(4))));
        Assert.Single(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
    }

    [Fact]
    public void WrongOffsets_AreRebuilt()
    {
        var bytes = Basic().Build(XrefStyle.Classic);
        var text = Encoding.Latin1.GetString(bytes);
        text = Regex.Replace(
            text,
            @"(\d{10}) (\d{5}) n",
            m => string.Create(
                CultureInfo.InvariantCulture,
                $"{long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) + 7:D10} {m.Groups[2].Value} n"));
        using var reader = OpenBytes(Encoding.Latin1.GetBytes(text));
        Assert.Equal("Five", Marker(reader.Resolve(new CosReference(5))));
        Assert.Single(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
    }

    [Theory]
    [InlineData(XrefStyle.Classic)]
    [InlineData(XrefStyle.Stream)]
    [InlineData(XrefStyle.ObjectStreams)]
    public void JunkBeforeHeader_Opens(XrefStyle style)
    {
        var junk = new StringBuilder("Content-Type: application/pdf\r\n");
        while (junk.Length < 300)
        {
            junk.Append("X-Padding: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\r\n");
        }

        var prefix = Encoding.Latin1.GetBytes(junk.ToString(0, 300));
        var bytes = prefix.Concat(Basic().Build(style)).ToArray();
        using var reader = OpenBytes(bytes);
        Assert.Equal("Four", Marker(reader.Resolve(new CosReference(4))));
        Assert.True(Has(reader, PdfReadDiagnosticCode.HeaderOffsetCorrected));
        Assert.False(Has(reader, PdfReadDiagnosticCode.XrefRepaired));
    }

    [Fact]
    public void ObjectStreamFile_WithMissingXref_IsRebuilt()
    {
        var builder = Basic();
        var bytes = builder.Build(XrefStyle.ObjectStreams);
        var stripped = bytes[..(int)builder.LastXrefOffset];
        using var reader = OpenBytes(stripped);
        Assert.Equal("Five", Marker(reader.Resolve(new CosReference(5))));
        Assert.Equal("Catalog", Assert.IsType<CosName>(reader.Catalog.Get(CosName.Get("Type"))).Value);
    }

    [Fact]
    public void WrongStreamLength_IsCorrected()
    {
        var bytes = Basic().AddObject(6, "<< /Length 999 >>\nstream\nabc\nendstream").Build(XrefStyle.Classic);
        using var reader = OpenBytes(bytes);
        var stream = Assert.IsType<CosStream>(reader.Resolve(new CosReference(6)));
        Assert.Equal("abc"u8.ToArray(), stream.Data);
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.StreamLengthCorrected);
    }

    [Fact]
    public void MissingStreamLength_IsCorrected()
    {
        var bytes = Basic().AddObject(6, "<< /Foo /Bar >>\nstream\nabc\nendstream").Build(XrefStyle.Classic);
        using var reader = OpenBytes(bytes);
        var stream = Assert.IsType<CosStream>(reader.Resolve(new CosReference(6)));
        Assert.Equal("abc"u8.ToArray(), stream.Data);
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.StreamLengthCorrected);
    }

    [Theory]
    [InlineData("<< /A (unterminated")]
    [InlineData("<< /A >>")]
    public void BrokenObject_ResolvesNull(string body)
    {
        var bytes = Basic().AddObject(6, body).Build(XrefStyle.Classic);
        using var reader = OpenBytes(bytes);
        Assert.IsType<CosNull>(reader.Resolve(new CosReference(6)));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);
        Assert.Equal("Four", Marker(reader.Resolve(new CosReference(4))));
    }

    [Fact]
    public void NoCatalogAnywhere_Throws()
    {
        var builder = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Pages >>")
            .AddObject(2, "<< /Marker /Two >>");
        var bytes = builder.Build(XrefStyle.Classic);
        var stripped = bytes[..(int)builder.LastXrefOffset];
        Assert.Throws<PdfFormatException>(() => OpenBytes(stripped));
    }

    [Fact]
    public void LongObjectStreamChain_DoesNotOverflowTheStack()
    {
        const int Chain = 5000;
        const int PackedBase = 10000;
        const int StreamBase = 100;
        var size = PackedBase + Chain + 1;
        var buffer = new MemoryStream();
        var entries = new (int Type, long A, int B)[size];
        entries[0] = (0, 0, 65535);

        void Put(string text) => buffer.Write(Encoding.Latin1.GetBytes(text));

        Put("%PDF-1.7\n");
        entries[1] = (1, buffer.Length, 0);
        Put("1 0 obj\n<< /Type /Catalog >>\nendobj\n");
        for (var k = 0; k < Chain; k++)
        {
            // S_k's /N is a reference to an integer packed in the next object stream S_(k+1).
            var header = k == 0 ? "6 0 " : string.Create(CultureInfo.InvariantCulture, $"{PackedBase + k - 1} 0 ");
            var body = k == 0 ? "<< /Marker /Deep >>" : "1";
            var count = k == Chain - 1 ? "1" : string.Create(CultureInfo.InvariantCulture, $"{PackedBase + k} 0 R");
            var payload = header + body;
            var number = StreamBase + k;
            entries[number] = (1, buffer.Length, 0);
            Put(string.Create(
                CultureInfo.InvariantCulture,
                $"{number} 0 obj\n<< /Type /ObjStm /N {count} /First {header.Length} /Length {payload.Length} >>\nstream\n{payload}\nendstream\nendobj\n"));
            entries[k == 0 ? 6 : PackedBase + k - 1] = (2, number, 0);
        }

        var xrefNumber = size - 1;
        var xrefOffset = buffer.Length;
        entries[xrefNumber] = (1, xrefOffset, 0);
        var data = new MemoryStream();
        foreach (var (type, a, b) in entries)
        {
            data.WriteByte((byte)type);
            data.WriteByte((byte)(a >> 24));
            data.WriteByte((byte)(a >> 16));
            data.WriteByte((byte)(a >> 8));
            data.WriteByte((byte)a);
            data.WriteByte((byte)(b >> 8));
            data.WriteByte((byte)b);
        }

        Put(string.Create(
            CultureInfo.InvariantCulture,
            $"{xrefNumber} 0 obj\n<< /Type /XRef /Size {size} /W [1 4 2] /Root 1 0 R /Length {data.Length} >>\nstream\n"));
        buffer.Write(data.ToArray());
        Put(string.Create(CultureInfo.InvariantCulture, $"\nendstream\nendobj\nstartxref\n{xrefOffset}\n%%EOF\n"));

        using var reader = OpenBytes(buffer.ToArray());
        Assert.IsType<CosNull>(reader.Resolve(new CosReference(6)));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);
    }

    [Fact]
    public void Rebuild_HostileUnterminatedObjects_IsLinear()
    {
        var text = new StringBuilder("%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\n");
        for (var n = 2; text.Length < 1_000_000; n++)
        {
            text.Append(CultureInfo.InvariantCulture, $"{n} 0 obj\n(\n");
        }

        var bytes = Encoding.Latin1.GetBytes(text.ToString());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var reader = OpenBytes(bytes);
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Rebuild took {watch.Elapsed}");
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
    }

    [Fact]
    public void Rebuild_ObjectStreamMemberOffsetLongMaxValue_DoesNotOverflow()
    {
        var header = "4 9223372036854775807 ";
        var objStm = string.Create(
            CultureInfo.InvariantCulture,
            $"2 0 obj\n<< /Type /ObjStm /N 1 /First {header.Length} /Length {header.Length + 4} >>\nstream\n{header}null\nendstream\nendobj\n");
        var text = "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\n" + objStm;
        using var reader = OpenBytes(Encoding.Latin1.GetBytes(text));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
        Assert.IsType<CosNull>(reader.Resolve(new CosReference(4)));
    }

    [Fact]
    public void Rebuild_HeaderLookingTextInsideStreamData_DoesNotSplitTheStream()
    {
        const string Payload = "AAAA\n7 0 obj\nBBBB";
        var builder = Basic()
            .AddObject(7, "<< /Marker /Seven >>")
            .AddObject(8, "<< /Length 17 >>\nstream\n" + Payload + "\nendstream");
        var bytes = builder.Build(XrefStyle.Classic);
        var stripped = bytes[..(int)builder.LastXrefOffset];
        using var reader = OpenBytes(stripped);
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
        Assert.Equal("Seven", Marker(reader.Resolve(new CosReference(7))));
        var stream = Assert.IsType<CosStream>(reader.Resolve(new CosReference(8)));
        Assert.Equal(Encoding.Latin1.GetBytes(Payload), stream.Data);
    }
}
