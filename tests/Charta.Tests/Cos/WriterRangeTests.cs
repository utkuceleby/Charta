using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.Reading;
using Xunit;

namespace Charta.Tests.Cos;

/// <summary>
/// Values at the edge of what the writer can express: offsets past 4 GB in an incremental cross-reference stream
/// (ISO 32000-2 §7.5.8.2) and reals outside the range of ISO 32000-2 Annex C.
/// </summary>
public class WriterRangeTests
{
    [Fact]
    public void IncrementalXrefStream_OffsetPast4GB_WidensTheOffsetField()
    {
        // The writer starts after a (pretended) 5 GB file, so every new offset is over uint.MaxValue.
        const long Start = 5_000_000_000L;
        using var buffer = new MemoryStream();
        var writer = new PdfWriter(buffer, PdfWriterOptions.Default, Start, 10);
        var reference = writer.Allocate();
        writer.WriteObject(reference, new CosInteger(42));

        writer.WriteIncrementalXref(new CosDictionary { [CosNames.Root] = new CosReference(1) }, prevXref: 1234, asStream: true);

        var text = Encoding.Latin1.GetString(buffer.ToArray());
        Assert.Contains("/W [1 8 2]", text, StringComparison.Ordinal);
        var data = buffer.ToArray().AsSpan(text.IndexOf("stream\n", StringComparison.Ordinal) + "stream\n".Length);
        Assert.Equal(1, data[0]);
        Assert.Equal(Start, (long)BinaryPrimitives.ReadUInt64BigEndian(data[1..9]));
    }

    [Fact]
    public void IncrementalXrefStream_SmallOffsets_KeepTheFourByteField()
    {
        using var buffer = new MemoryStream();
        var writer = new PdfWriter(buffer, PdfWriterOptions.Default, 1000, 10);
        writer.WriteObject(writer.Allocate(), new CosInteger(42));

        writer.WriteIncrementalXref(new CosDictionary { [CosNames.Root] = new CosReference(1) }, prevXref: 500, asStream: true);

        Assert.Contains("/W [1 4 2]", Encoding.Latin1.GetString(buffer.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public void FullXrefStream_OffsetPast4GB_WidensTheOffsetField()
    {
        // The writer is placed after a (pretended) 5 GB prefix, so the object's offset is over uint.MaxValue.
        const long Start = 5_000_000_000L;
        using var buffer = new MemoryStream();
        var options = new PdfWriterOptions { XrefMode = XrefMode.Stream, CompressStreams = false };
        var writer = new PdfWriter(buffer, options) { StartPosition = Start };
        var root = writer.Allocate();
        writer.WriteObject(root, new CosDictionary { [CosNames.Type] = CosName.Get("Catalog") });

        writer.WriteTrailer(root);

        var bytes = buffer.ToArray();
        var text = Encoding.Latin1.GetString(bytes);
        Assert.Contains("/W [1 8 2]", text, StringComparison.Ordinal);
        var data = bytes.AsSpan(text.IndexOf("stream\n", StringComparison.Ordinal) + "stream\n".Length);

        // Entry 0: the free-list head (type 0, generation 65535); entry 1: the catalog at the start position.
        Assert.Equal(0, data[0]);
        Assert.Equal(0xFF, data[9]);
        Assert.Equal(0xFF, data[10]);
        Assert.Equal(1, data[11]);
        Assert.Equal(Start, (long)BinaryPrimitives.ReadUInt64BigEndian(data[12..20]));
    }

    [Fact]
    public void Reader_ReadsAnXrefStreamWithEightByteOffsets()
    {
        // A small file whose cross-reference stream uses /W [1 8 2] (ISO 32000-2 §7.5.8.2): the reader takes the field
        // widths from /W, so it resolves every object without a repair.
        var sb = new StringBuilder("%PDF-1.7\n");
        string[] bodies =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>",
        ];
        var offsets = new List<long>();
        for (var i = 0; i < bodies.Length; i++)
        {
            offsets.Add(sb.Length);
            sb.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{bodies[i]}\nendobj\n");
        }

        var xrefOffset = sb.Length;
        offsets.Add(xrefOffset);
        var rows = new byte[5 * 11];
        rows[9] = 0xFF;
        rows[10] = 0xFF;
        for (var i = 0; i < offsets.Count; i++)
        {
            var row = rows.AsSpan((i + 1) * 11, 11);
            row[0] = 1;
            BinaryPrimitives.WriteUInt64BigEndian(row[1..9], (ulong)offsets[i]);
        }

        sb.Append(CultureInfo.InvariantCulture, $"4 0 obj\n<< /Type /XRef /Size 5 /W [1 8 2] /Root 1 0 R /Length {rows.Length} >>\nstream\n");
        var tail = string.Create(CultureInfo.InvariantCulture, $"\nendstream\nendobj\nstartxref\n{xrefOffset}\n%%EOF\n");
        var pdf = Encoding.Latin1.GetBytes(sb.ToString()).Concat(rows).Concat(Encoding.Latin1.GetBytes(tail)).ToArray();

        using var reader = PdfDocumentReader.Open(new MemoryStream(pdf));

        Assert.Empty(reader.Diagnostics);
        Assert.True(reader.CanSaveIncrementally);
        Assert.Single(reader.Pages);
        var page = Assert.IsType<CosDictionary>(reader.GetObject(new CosReference(3)));
        Assert.Equal(CosName.Get("Page"), page.Get(CosNames.Type));
    }

    [Theory]
    [InlineData(1e300, "340000000000000000000000000000000000000")]
    [InlineData(-1e39, "-340000000000000000000000000000000000000")]
    [InlineData(3.4e38, "340000000000000000000000000000000000000")]
    [InlineData(1.5, "1.5")]
    public void CosReal_OutOfRange_IsClampedToTheAnnexCLimit(double value, string expected)
    {
        Assert.Equal(expected, CosReal.Format(value));
    }
}
