using System.Globalization;
using System.IO.Compression;
using System.Text;
using Charta.Cos;
using Charta.Reading;
using Xunit;

namespace Charta.Tests.Reading;

/// <summary>
/// Runs its tests alone, after the parallel ones: some build decompression bombs or measure time and allocations, and
/// must neither slow down other classes' timing tests nor be slowed down by them.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialReadingTests
{
    public const string Name = "Serial reading tests";
}

/// <summary>Regression tests for corner cases of the reader: raw names, read budgets, repairs, incremental updates and decryption.</summary>
[Collection(SerialReadingTests.Name)]
public class ReaderHardeningTests
{
    private static PdfDocumentReader Open(byte[] bytes, string? password = null) =>
        PdfDocumentReader.Open(new MemoryStream(bytes), password);

    private static byte[] Rewrite(PdfDocumentReader reader, PdfWriterOptions? options = null)
    {
        using var output = new MemoryStream();
        FullRewriteWriter.Write(reader, output, options ?? PdfWriterOptions.Default);
        return output.ToArray();
    }

    private static byte[] SaveIncremental(PdfDocumentReader reader)
    {
        using var output = new MemoryStream();
        IncrementalUpdateWriter.Write(reader, output);
        return output.ToArray();
    }

    private static string Latin1(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    // ---------- Names keep their raw bytes; the reader does not intern ----------

    [Fact]
    public void Names_NonUtf8Bytes_RoundTripThroughFullRewrite_ByteExact()
    {
        const string content = "BT /F#E9 12 Tf 72 700 Td (Hello) Tj ET";
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F#E9 5 0 R >> >> >>")
            .AddObject(4, $"<< /Length {content.Length} >>\nstream\n{content}\nendstream")
            .AddObject(5, "<< /Type /Font /Subtype /Type1 /BaseFont /#CB#CE >>")
            .Build(XrefStyle.Classic);
        using var reader = Open(bytes);
        var output = Latin1(Rewrite(reader));

        Assert.Contains("/F#E9 ", output, StringComparison.Ordinal);
        Assert.Contains("/BaseFont /#CB#CE ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("#C3#A9", output, StringComparison.Ordinal);
        Assert.DoesNotContain("#C3#8B", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Names_DifferentRawBytes_NeverCompareEqual()
    {
        // /A#E9 (Latin-1 é) and /A#C3#A9 (UTF-8 é) are two different names (ISO 32000-2 §7.3.5 compares bytes).
        var dictionary = Assert.IsType<CosDictionary>(
            new PdfObjectParser(Encoding.ASCII.GetBytes("<< /A#E9 1 /A#C3#A9 2 >>")).ParseObjectAt(0));
        Assert.Equal(2, dictionary.Count);
        var keys = dictionary.Entries.Select(e => e.Key).ToList();
        Assert.False(keys[0].Equals(keys[1]));
    }

    [Fact]
    public void Names_ParsedNamesEqualWellKnownNames_ByValue()
    {
        var page = CosNames.Page; // interned before the parse, so the parser reuses that instance
        var dictionary = Assert.IsType<CosDictionary>(
            new PdfObjectParser(Encoding.ASCII.GetBytes("<< /Type /Pa#67e /Unusual#20Key 3 >>")).ParseObjectAt(0));
        Assert.Same(page, dictionary.Get(CosNames.Type));
        Assert.Equal(3, Assert.IsType<CosInteger>(dictionary.Get(CosName.Get("Unusual Key"))).Value);
    }

    [Fact]
    public void Names_ParsingManyUniqueNames_DoesNotGrowTheInternTable()
    {
        var text = new StringBuilder("[");
        for (var i = 0; i < 100_000; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $" /Unique{i}x{Guid.NewGuid():N}");
        }

        text.Append(" ]");
        var before = CosName.InternedCount;
        var array = Assert.IsType<CosArray>(new PdfObjectParser(Encoding.ASCII.GetBytes(text.ToString())).ParseObjectAt(0));
        Assert.Equal(100_000, array.Count);
        Assert.True(CosName.InternedCount - before < 100, $"intern table grew by {CosName.InternedCount - before}");
    }

    // ---------- Per-document read budget ----------

    /// <summary>
    /// A file whose in-file objects are <paramref name="objects"/> (raw bodies) and whose packed objects are listed in
    /// <paramref name="packed"/> (number, object stream number, index), indexed by one uncompressed cross-reference
    /// stream (/W [1 4 2]). Object 1 must be the catalog.
    /// </summary>
    private static byte[] RawPdf(
        IReadOnlyList<(int Num, byte[] Body)> objects, IReadOnlyList<(int Num, int Stream, int Index)> packed)
    {
        var buffer = new MemoryStream();
        void Text(string text) => buffer.Write(Encoding.Latin1.GetBytes(text));
        Text("%PDF-1.7\n%âãÏÓ\n");
        var entries = new SortedDictionary<int, (int Type, long A, int B)> { [0] = (0, 0, 65535) };
        foreach (var (num, body) in objects)
        {
            entries[num] = (1, buffer.Length, 0);
            Text(string.Create(CultureInfo.InvariantCulture, $"{num} 0 obj\n"));
            buffer.Write(body);
            Text("\nendobj\n");
        }

        foreach (var (num, stream, index) in packed)
        {
            entries[num] = (2, stream, index);
        }

        var xrefNum = entries.Keys.Max() + 1;
        var xrefOffset = buffer.Length;
        entries[xrefNum] = (1, xrefOffset, 0);
        var size = xrefNum + 1;
        var data = new byte[size * 7];
        for (var n = 0; n < size; n++)
        {
            var (type, a, b) = entries.TryGetValue(n, out var e) ? e : (0, 0L, 0);
            data[n * 7] = (byte)type;
            data[(n * 7) + 1] = (byte)(a >> 24);
            data[(n * 7) + 2] = (byte)(a >> 16);
            data[(n * 7) + 3] = (byte)(a >> 8);
            data[(n * 7) + 4] = (byte)a;
            data[(n * 7) + 5] = (byte)(b >> 8);
            data[(n * 7) + 6] = (byte)b;
        }

        Text(string.Create(CultureInfo.InvariantCulture,
            $"{xrefNum} 0 obj\n<< /Type /XRef /Size {size} /W [1 4 2] /Root 1 0 R /Length {data.Length} >>\nstream\n"));
        buffer.Write(data);
        Text(string.Create(CultureInfo.InvariantCulture, $"\nendstream\nendobj\nstartxref\n{xrefOffset}\n%%EOF\n"));
        return buffer.ToArray();
    }

    private static byte[] Body(string text) => Encoding.Latin1.GetBytes(text);

    private static byte[] StreamBody(string dictionaryEntries, byte[] data) =>
        [.. Body(string.Create(CultureInfo.InvariantCulture, $"<< {dictionaryEntries} /Length {data.Length} >>\nstream\n")),
            .. data, .. Body("\nendstream")];

    private static byte[] Zlib(byte[] data)
    {
        using var buffer = new MemoryStream();
        using (var zlib = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return buffer.ToArray();
    }

    /// <summary>An object stream body holding <paramref name="members"/>, followed by <paramref name="padding"/> spaces.</summary>
    private static (string Dictionary, byte[] Decoded) ObjectStream(IReadOnlyList<(int Num, string Body)> members, int padding = 0)
    {
        var header = new StringBuilder();
        var body = new StringBuilder();
        foreach (var (num, text) in members)
        {
            header.Append(CultureInfo.InvariantCulture, $"{num} {body.Length} ");
            body.Append(text).Append('\n');
        }

        var decoded = Body(header.ToString() + body + new string(' ', padding));
        return (string.Create(CultureInfo.InvariantCulture, $"/Type /ObjStm /N {members.Count} /First {header.Length}"), decoded);
    }

    private static readonly (int, byte[])[] CatalogAndPages =
    [
        (1, Body("<< /Type /Catalog /Pages 2 0 R >>")),
        (2, Body("<< /Type /Pages /Kids [] /Count 0 >>")),
    ];

    [Fact]
    public void Budget_DefaultLimits()
    {
        const long Mb = 1024 * 1024;
        Assert.Equal(64 * Mb, new ReadBudget(1000).MaxDecodedBytes);
        Assert.Equal(320 * Mb, new ReadBudget(10 * Mb).MaxDecodedBytes);
        Assert.Equal(1024 * Mb, new ReadBudget(100 * Mb).MaxDecodedBytes);
        Assert.Equal(8_388_607, new ReadBudget(1000).MaxXrefEntries);
    }

    [Fact]
    public void Budget_ObjectStreamCache_IsBounded_AndEvictedStreamsReload()
    {
        var objects = new List<(int, byte[])>(CatalogAndPages);
        var packed = new List<(int, int, int)>();
        for (var s = 0; s < 3; s++)
        {
            int a = 20 + (2 * s), b = 21 + (2 * s);
            var (dictionary, decoded) = ObjectStream(
                [(a, string.Create(CultureInfo.InvariantCulture, $"<< /Id {a} >>")), (b, string.Create(CultureInfo.InvariantCulture, $"<< /Id {b} >>"))],
                padding: 400 * 1024);
            objects.Add((10 + s, StreamBody(dictionary + " /Filter /FlateDecode", Zlib(decoded))));
            packed.Add((a, 10 + s, 0));
            packed.Add((b, 10 + s, 1));
        }

        var budget = new ReadBudget(64L * 1024 * 1024, ReadBudget.MaxObjectNumber, maxRetainedObjectStreamBytes: 1024 * 1024);
        using var reader = PdfDocumentReader.Open(new MemoryStream(RawPdf(objects, packed)), null, budget);
        foreach (var number in new[] { 20, 22, 24, 21, 23, 25 })
        {
            var value = Assert.IsType<CosDictionary>(reader.GetObject(new CosReference(number)));
            Assert.Equal(number, Assert.IsType<CosInteger>(value.Get(CosName.Get("Id"))).Value);
            Assert.True(reader.RetainedObjectStreamBytes <= 1024 * 1024, $"{reader.RetainedObjectStreamBytes} bytes retained");
        }

        Assert.Empty(reader.Diagnostics);
    }

    [Fact]
    public void Budget_IsChargedByDecodeStream()
    {
        var budget = new ReadBudget(1000, ReadBudget.MaxObjectNumber, maxRetainedObjectStreamBytes: 1000);
        var bytes = RawPdf(
            [.. CatalogAndPages, (5, StreamBody("/Filter /FlateDecode", Zlib(new byte[600]))), (6, StreamBody("/Filter /FlateDecode", Zlib(new byte[600])))],
            []);
        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), null, budget);
        var stream = Assert.IsType<CosStream>(reader.GetObject(new CosReference(5)));
        Assert.Equal(600, reader.DecodeStream(stream).Length);

        // Another stream instance with the same data is a new decode, and the budget is spent.
        var other = Assert.IsType<CosStream>(reader.GetObject(new CosReference(6)));
        Assert.Throws<PdfFormatException>(() => reader.DecodeStream(other));
    }

    [Fact]
    public void Budget_NestedFlateBombInObjectStream_IsSkipped()
    {
        // 72 MB of decoded data from a file of a few kilobytes; the default budget for it is 64 MB.
        var (dictionary, decoded) = ObjectStream([(20, "<< /Marker true >>")], padding: 72 * 1024 * 1024);
        var twice = Zlib(Zlib(decoded));
        var bytes = RawPdf(
            [.. CatalogAndPages, (10, StreamBody(dictionary + " /Filter [/FlateDecode /FlateDecode]", twice))],
            [(20, 10, 0)]);
        Assert.True(bytes.Length < 100_000);

        using var reader = Open(bytes);
        Assert.Same(CosNull.Instance, reader.GetObject(new CosReference(20)));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);
    }

    [Fact]
    public void Budget_XrefEntriesBeyondTheLimit_AreNotLoaded()
    {
        // An older section (reached by /Prev) declares 9 million one-byte rows (/W [1 0 0]), from ~9 KB of Flate data.
        var buffer = new MemoryStream();
        void Text(string text) => buffer.Write(Encoding.Latin1.GetBytes(text));
        Text("%PDF-1.7\n");
        var one = buffer.Length;
        Text("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        var two = buffer.Length;
        Text("2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n");
        var bombOffset = buffer.Length;
        var rows = Zlib(new byte[9_000_000]);
        Text(string.Create(CultureInfo.InvariantCulture,
            $"3 0 obj\n<< /Type /XRef /Size 9000000 /W [1 0 0] /Filter /FlateDecode /Length {rows.Length} >>\nstream\n"));
        buffer.Write(rows);
        Text("\nendstream\nendobj\n");
        var xref = buffer.Length;
        Text(string.Create(CultureInfo.InvariantCulture,
            $"xref\n0 3\n0000000000 65535 f \n{one:D10} 00000 n \n{two:D10} 00000 n \ntrailer\n<< /Size 3 /Root 1 0 R /Prev {bombOffset} >>\nstartxref\n{xref}\n%%EOF\n"));

        using var reader = Open(buffer.ToArray());
        Assert.True(reader.Xref.Entries.Count < 100, $"{reader.Xref.Entries.Count} entries loaded");
        Assert.IsType<CosDictionary>(reader.GetObject(new CosReference(1)));
    }

    [Fact]
    public void Budget_ObjectStreamCount_IsNotPreallocated()
    {
        // /N 1,000,000 over 1 MB of decoded data passes a plain "N <= length" check; the header holds no pairs at all.
        var decoded = Body(new string(' ', 1024 * 1024));
        var bytes = RawPdf(
            [.. CatalogAndPages, (10, StreamBody("/Type /ObjStm /N 1000000 /First 0 /Filter /FlateDecode", Zlib(decoded)))],
            [(20, 10, 0)]);
        using var reader = Open(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Same(CosNull.Instance, reader.GetObject(new CosReference(20)));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 8 * 1024 * 1024, $"{allocated} bytes allocated");
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);
    }

    [Fact]
    public void ObjectStream_WrongSlotIndices_StillResolveByNumber()
    {
        var (dictionary, decoded) = ObjectStream([(20, "<< /Id 20 >>"), (21, "<< /Id 21 >>"), (22, "<< /Id 22 >>")]);
        var bytes = RawPdf(
            [.. CatalogAndPages, (10, StreamBody(dictionary, decoded))],
            [(20, 10, 2), (21, 10, 0), (22, 10, 7)]);
        using var reader = Open(bytes);
        foreach (var number in new[] { 20, 21, 22 })
        {
            var value = Assert.IsType<CosDictionary>(reader.GetObject(new CosReference(number)));
            Assert.Equal(number, Assert.IsType<CosInteger>(value.Get(CosName.Get("Id"))).Value);
        }
    }

    // ---------- Untyped signature dictionaries ----------

    private static string DataPath(string file) => Path.Combine(AppContext.BaseDirectory, "Data", "Reading", file);

    /// <summary>The /Encrypt dictionary and /ID of a pypdf fixture, to place hand-built objects under a genuine handler.</summary>
    private static (string EncryptBody, string IdArray) BorrowSecurity(string fixture)
    {
        var text = Encoding.Latin1.GetString(File.ReadAllBytes(DataPath(fixture)));
        var encryptNumber = System.Text.RegularExpressions.Regex.Match(text, @"/Encrypt (\d+) 0 R").Groups[1].Value;
        var body = System.Text.RegularExpressions.Regex.Match(
            text, $@"\n{encryptNumber} 0 obj\s*(<<.*?>>)\s*endobj", System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value;
        var id = System.Text.RegularExpressions.Regex.Match(text, @"/ID \[ ?(<[0-9a-fA-F]+>) ?(<[0-9a-fA-F]+>) ?\]").Value[4..];
        Assert.NotEmpty(body);
        return (body, id);
    }

    [Fact]
    public void UntypedSignature_UnderAes_KeepsContents_OnReopenAndRewrite()
    {
        // /Type is optional in a signature dictionary (ISO 32000-2 Table 255); /ByteRange + /Contents identify it.
        var (encryptBody, id) = BorrowSecurity("enc-aes-128.pdf");
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R /SigRef 4 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(4, "<< /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /Contents <3082ABCD> /ByteRange [0 10 20 30] >>")
            .AddObject(9, encryptBody, gen: 1)
            .Build(XrefStyle.Classic, $"/Encrypt 9 1 R /ID {id}");

        using var reader = Open(bytes, "user");
        var signature = Assert.IsType<CosDictionary>(reader.Resolve(new CosReference(4)));
        Assert.Equal(Convert.FromHexString("3082ABCD"), Assert.IsType<CosString>(signature.Get(CosNames.Contents)).Bytes);
        Assert.Empty(reader.Diagnostics);

        var output = Rewrite(reader);
        Assert.Contains("<3082ABCD>", Latin1(output), StringComparison.Ordinal);
        using var reopened = Open(output, "user");
        var copy = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("SigRef"))!));
        Assert.Equal(Convert.FromHexString("3082ABCD"), Assert.IsType<CosString>(copy.Get(CosNames.Contents)).Bytes);
        Assert.Empty(reopened.Diagnostics);
    }

    [Fact]
    public void UntypedSignature_AddedToEncryptedFile_IsWrittenPlain()
    {
        using var reader = Open(File.ReadAllBytes(DataPath("enc-rc4-128.pdf")), "user");
        var signature = new CosDictionary
        {
            [CosName.Get("ByteRange")] = CosArray.OfIntegers(0, 10, 20, 30),
            [CosNames.Contents] = new CosString([9, 8, 7, 6]),
        };
        var reference = reader.Add(signature);
        reader.Catalog[CosName.Get("SigRef")] = reference;
        reader.MarkChanged(Assert.IsType<CosReference>(reader.Trailer.Get(CosNames.Root)));
        foreach (var output in new[] { Rewrite(reader), SaveIncremental(reader) })
        {
            Assert.Contains("<09080706>", Latin1(output), StringComparison.Ordinal);
            using var reopened = Open(output, "user");
            var copy = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("SigRef"))!));
            Assert.Equal(new byte[] { 9, 8, 7, 6 }, Assert.IsType<CosString>(copy.Get(CosNames.Contents)).Bytes);
        }
    }

    // ---------- Full rewrite of an R2–R4 file without /ID ----------

    private static readonly byte[] PasswordPadding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    private static byte[] Padded(string password) =>
        [.. Encoding.Latin1.GetBytes(password).Take(32), .. PasswordPadding.Take(32 - Math.Min(32, password.Length))];

    /// <summary>
    /// A revision 2 (RC4-40) /Encrypt dictionary computed for an empty /ID[0] (ISO 32000-1 §7.6.3.3 Algorithms 2, 3
    /// and 4), so the file key depends on the absent identifier being empty.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Revision 2 of the standard security handler is defined with MD5.")]
    private static string Revision2EncryptWithoutId(string user, string owner)
    {
        byte[] p = [0xD4, 0xFF, 0xFF, 0xFF]; // /P -44, low-order byte first
        var ownerKey = System.Security.Cryptography.MD5.HashData(Padded(owner))[..5];
        var o = Charta.Encryption.Rc4.Transform(ownerKey, Padded(user));
        byte[] keyInput = [.. Padded(user), .. o, .. p];
        var fileKey = System.Security.Cryptography.MD5.HashData(keyInput)[..5];
        var u = Charta.Encryption.Rc4.Transform(fileKey, PasswordPadding);
        return string.Create(CultureInfo.InvariantCulture,
            $"<< /Filter /Standard /V 1 /R 2 /Length 40 /P -44 /O <{Convert.ToHexString(o)}> /U <{Convert.ToHexString(u)}> >>");
    }

    [Fact]
    public void FullRewrite_EncryptedWithoutId_KeepsTheEmptyId_AndReopens()
    {
        var encrypt = Revision2EncryptWithoutId("user", "owner");
        TestPdfBuilder Base() => new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R /Secret 4 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(9, encrypt, gen: 1);
        byte[] cipher;
        using (var probe = Open(Base().AddObject(4, "<< >>").Build(XrefStyle.Classic, "/Encrypt 9 1 R"), "user"))
        {
            Assert.Empty(probe.FileId0);
            cipher = probe.Security!.EncryptData("secret text"u8, 4, 0, isStream: false);
        }

        var bytes = Base().AddObject(4, $"<< /S <{Convert.ToHexString(cipher)}> >>").Build(XrefStyle.Classic, "/Encrypt 9 1 R");
        using var reader = Open(bytes, "user");
        var output = Rewrite(reader);
        using var reopened = Open(output, "user");
        Assert.Empty(reopened.FileId0);
        var secret = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("Secret"))!));
        Assert.Equal("secret text"u8.ToArray(), Assert.IsType<CosString>(secret.Get(CosName.Get("S"))).Bytes);
    }

    // ---------- New streams are compressed ----------

    private static TestPdfBuilder Sample()
    {
        const string content = "BT /F1 12 Tf 72 700 Td (Hello) Tj ET";
        return new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>")
            .AddObject(4, $"<< /Length {content.Length} >>\nstream\n{content}\nendstream")
            .AddObject(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
    }

    [Fact]
    public void AddedStream_IsFlateCompressed_ByBothWriters()
    {
        var plain = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("0 0 m 100 100 l S\n", 200)));
        using var reader = Open(Sample().Build(XrefStyle.Classic));
        var added = reader.Add(new CosStream(plain));
        reader.Catalog[CosName.Get("NewStream")] = added;
        reader.MarkChanged(Assert.IsType<CosReference>(reader.Trailer.Get(CosNames.Root)));

        foreach (var output in new[] { Rewrite(reader), SaveIncremental(reader) })
        {
            using var reopened = Open(output);
            var stream = Assert.IsType<CosStream>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("NewStream"))!));
            Assert.Same(CosNames.FlateDecode, stream.Dictionary.Get(CosNames.Filter));
            Assert.True(stream.Data.Length < plain.Length);
            Assert.Equal(plain, reopened.DecodeStream(stream));
        }

        // The reader's own instance is untouched.
        Assert.Null(Assert.IsType<CosStream>(reader.GetObject(added)).Dictionary.Get(CosNames.Filter));
    }

    [Fact]
    public void CopiedStream_KeepsAllowCompressionFalse()
    {
        var plain = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("debug ", 200)));
        using var reader = Open(Sample().Build(XrefStyle.Classic));
        var added = reader.Add(new CosStream(plain) { AllowCompression = false });
        reader.Catalog[CosName.Get("NewStream")] = added;
        reader.MarkChanged(Assert.IsType<CosReference>(reader.Trailer.Get(CosNames.Root)));
        using var reopened = Open(Rewrite(reader));
        var stream = Assert.IsType<CosStream>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("NewStream"))!));
        Assert.Null(stream.Dictionary.Get(CosNames.Filter));
        Assert.Equal(plain, stream.Data);
    }

    // ---------- A wrong offset is corrected by scanning, not lost ----------

    /// <summary>Overwrites the classic-table entry of <paramref name="number"/> (single subsection from 0) with <paramref name="offset"/>.</summary>
    private static void SetClassicOffset(byte[] file, long xrefOffset, int number, long offset)
    {
        var text = Encoding.Latin1.GetString(file);
        var firstEntry = text.IndexOf('\n', text.IndexOf('\n', (int)xrefOffset) + 1) + 1;
        var digits = Encoding.ASCII.GetBytes(offset.ToString("D10", CultureInfo.InvariantCulture));
        digits.CopyTo(file, firstEntry + (20 * number));
    }

    [Fact]
    public void WrongXrefOffset_BeyondTheSpotCheck_IsCorrectedByScanning()
    {
        var builder = Sample()
            .AddObject(6, "<< /Marker (six) >>")
            .AddObject(7, "<< /Marker (seven) >>");
        var file = builder.Build(XrefStyle.Classic);
        var text = Encoding.Latin1.GetString(file);
        SetClassicOffset(file, builder.LastXrefOffset, 6, 3); // inside the header comment: no object there
        SetClassicOffset(file, builder.LastXrefOffset, 7, text.IndexOf("\n5 0 obj", StringComparison.Ordinal) + 1); // object 5's header

        using var reader = Open(file);
        Assert.DoesNotContain(reader.Diagnostics, d => d.Code is PdfReadDiagnosticCode.XrefRepaired or PdfReadDiagnosticCode.HeaderOffsetCorrected);
        foreach (var (number, marker) in new[] { (6, "six"), (7, "seven") })
        {
            var value = Assert.IsType<CosDictionary>(reader.GetObject(new CosReference(number)));
            Assert.Equal(marker, Encoding.ASCII.GetString(Assert.IsType<CosString>(value.Get(CosName.Get("Marker"))).Bytes));
        }

        Assert.Equal(2, reader.Diagnostics.Count(d => d.Code == PdfReadDiagnosticCode.ObjectOffsetCorrected));
        Assert.DoesNotContain(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);

        // Correcting one object's offset does not move any other, so an incremental save is still allowed.
        reader.Replace(new CosReference(6), new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("six*") });
        using var reopened = Open(SaveIncremental(reader));
        Assert.Equal("six*", Encoding.ASCII.GetString(Assert.IsType<CosString>(
            Assert.IsType<CosDictionary>(reopened.GetObject(new CosReference(6))).Get(CosName.Get("Marker"))).Bytes));
        Assert.IsType<CosDictionary>(reopened.GetObject(new CosReference(7)));
    }

    // ---------- The object-stream container check is not O(entries) per call ----------

    [Fact]
    public void ReplacingManyPackedObjects_IsNotQuadratic()
    {
        const int Packed = 200_000;
        var (dictionary, decoded) = ObjectStream([(20, "<< /Id 20 >>")]);
        var packed = new List<(int, int, int)>();
        for (var i = 0; i < Packed; i++)
        {
            packed.Add((20 + i, 10, i));
        }

        using var reader = Open(RawPdf([.. CatalogAndPages, (10, StreamBody(dictionary, decoded))], packed));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 10_000; i++)
        {
            reader.Replace(new CosReference(20 + i), CosBoolean.True);
        }

        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds < 6000, $"10,000 replaces took {watch.ElapsedMilliseconds} ms");
        Assert.Throws<InvalidOperationException>(() => reader.Replace(new CosReference(10), CosBoolean.True));
        Assert.Throws<InvalidOperationException>(() => reader.MarkChanged(new CosReference(10)));
    }

    // ---------- Incremental update edge cases ----------

    private static string MarkerOf(PdfDocumentReader reader, int number) =>
        Encoding.ASCII.GetString(Assert.IsType<CosString>(
            Assert.IsType<CosDictionary>(reader.GetObject(new CosReference(number))).Get(CosName.Get("Marker"))).Bytes);

    [Theory]
    [InlineData(XrefStyle.Classic)]
    [InlineData(XrefStyle.Stream)]
    [InlineData(XrefStyle.ObjectStreams)]
    public void Incremental_FillSaveRefill_SavesAgainOnTopOfTheFirstUpdate(XrefStyle style)
    {
        var original = Sample().AddObject(6, "<< /Marker (original) >>").Build(style);
        byte[] first;
        using (var reader = Open(original))
        {
            reader.Replace(new CosReference(6), new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("first") });
            first = SaveIncremental(reader);
        }

        byte[] second;
        using (var reader = Open(first))
        {
            Assert.Empty(reader.Diagnostics);
            Assert.True(reader.CanSaveIncrementally);
            Assert.Equal("first", MarkerOf(reader, 6));
            reader.Replace(new CosReference(6), new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("second") });
            var added = reader.Add(new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("added") });
            reader.Catalog[CosName.Get("Extra")] = added;
            reader.MarkChanged(reader.CatalogReference!);
            second = SaveIncremental(reader);
        }

        Assert.Equal(original, first.AsSpan(0, original.Length).ToArray());
        Assert.Equal(first, second.AsSpan(0, first.Length).ToArray());
        using var reopened = Open(second);
        Assert.Empty(reopened.Diagnostics);
        Assert.Equal("second", MarkerOf(reopened, 6));
        Assert.Equal("added", MarkerOf(reopened, Assert.IsType<CosReference>(reopened.Catalog.Get(CosName.Get("Extra"))).ObjectNumber));
        Assert.Single(reopened.Pages);
    }

    [Fact]
    public void Incremental_ChangedObjectWithGenerationInAnOlderSection_KeepsItsGeneration()
    {
        var builder = Sample().AddObject(7, "<< /Marker (seven) >>", gen: 2);
        builder.Build(XrefStyle.Classic);
        var updated = builder.AppendUpdate(new Dictionary<int, string> { [6] = "<< /Marker (six) >>" });
        using var reader = Open(updated);
        Assert.Equal(2, reader.Xref.Entries[7].GenerationOrIndex);
        var seven = Assert.IsType<CosDictionary>(reader.GetObject(new CosReference(7, 2)));
        seven[CosName.Get("Marker")] = CosString.FromAscii("seven*");
        reader.MarkChanged(new CosReference(7, 2));
        var output = SaveIncremental(reader);

        Assert.Contains("\n7 2 obj\n", "\n" + Latin1(output)[updated.Length..], StringComparison.Ordinal);
        using var reopened = Open(output);
        Assert.Equal(new XrefEntry(XrefEntryKind.InFile, reopened.Xref.Entries[7].OffsetOrStreamNumber, 2), reopened.Xref.Entries[7]);
        Assert.Equal("seven*", MarkerOf(reopened, 7));
        Assert.Equal("six", MarkerOf(reopened, 6));
        Assert.Empty(reopened.Diagnostics);
    }

    [Fact]
    public void Incremental_ReplacingAFreedObject_UsesTheNextGeneration()
    {
        var builder = Sample().AddObject(6, "<< /Marker (six) >>");
        builder.Build(XrefStyle.Classic);
        var updated = builder.AppendUpdate(new Dictionary<int, string>(), freed: [6]);
        using var reader = Open(updated);
        Assert.Equal(XrefEntryKind.Free, reader.Xref.Entries[6].Kind);
        Assert.Same(CosNull.Instance, reader.GetObject(new CosReference(6)));
        reader.Replace(new CosReference(6, 1), new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("reborn") });
        var output = SaveIncremental(reader);

        Assert.Contains("\n6 1 obj\n", "\n" + Latin1(output)[updated.Length..], StringComparison.Ordinal);
        using var reopened = Open(output);
        Assert.Equal(XrefEntryKind.InFile, reopened.Xref.Entries[6].Kind);
        Assert.Equal(1, reopened.Xref.Entries[6].GenerationOrIndex);
        Assert.Equal("reborn", MarkerOf(reopened, 6));
        Assert.Empty(reopened.Diagnostics);
    }

    // ---------- Reader API used by the form filler ----------

    [Fact]
    public void CatalogReference_IsTheTrailerRoot_AndReplaceRefreshesCatalog()
    {
        using var reader = Open(Sample().Build(XrefStyle.ObjectStreams));
        Assert.Equal(Assert.IsType<CosReference>(reader.Trailer.Get(CosNames.Root)), reader.CatalogReference);
        var replacement = new CosDictionary
        {
            [CosNames.Type] = CosNames.Catalog,
            [CosNames.Pages] = reader.Catalog.Get(CosNames.Pages)!,
            [CosName.Get("Fresh")] = CosBoolean.True,
        };
        reader.Replace(reader.CatalogReference!, replacement);
        Assert.Same(replacement, reader.Catalog);
        Assert.Single(reader.Pages);
    }

    [Fact]
    public void CanSaveIncrementally_FollowsTheRepairDiagnostics()
    {
        using (var intact = Open(Sample().Build(XrefStyle.Classic)))
        {
            Assert.True(intact.CanSaveIncrementally);
        }

        byte[] junk = [.. Encoding.ASCII.GetBytes("Content-Type: application/pdf\r\n\r\n"), .. Sample().Build(XrefStyle.Classic)];
        using (var withJunk = Open(junk))
        {
            Assert.Contains(withJunk.Diagnostics, d => d.Code == PdfReadDiagnosticCode.HeaderOffsetCorrected);
            Assert.False(withJunk.CanSaveIncrementally);
        }

        var builder = Sample();
        var bytes = builder.Build(XrefStyle.Classic);
        using (var repaired = Open(bytes[..(int)builder.LastXrefOffset]))
        {
            Assert.Contains(repaired.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
            Assert.False(repaired.CanSaveIncrementally);
            Assert.Throws<InvalidOperationException>(() => SaveIncremental(repaired));
        }
    }

    [Fact]
    public void MarkChanged_RebuildsThePages()
    {
        using var reader = Open(Sample().Build(XrefStyle.Classic));
        Assert.Single(reader.Pages);
        var newPage = reader.Add(new CosDictionary
        {
            [CosNames.Type] = CosNames.Page,
            [CosNames.Parent] = new CosReference(2),
            [CosNames.MediaBox] = CosArray.OfIntegers(0, 0, 300, 300),
        });
        var pages = Assert.IsType<CosDictionary>(reader.GetObject(new CosReference(2)));
        Assert.IsType<CosArray>(pages.Get(CosNames.Kids)).Add(newPage);
        pages[CosNames.Count] = new CosInteger(2);
        _ = reader.Pages; // built before the in-place edit is recorded
        reader.MarkChanged(new CosReference(2));
        Assert.Equal(2, reader.Pages.Count);
        Assert.Equal(300, reader.Pages[1].MediaBox[2]);
    }

    [Fact]
    public void PageWithoutResources_GetsAnEmptyDetachedDictionary()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>")
            .Build(XrefStyle.Classic);
        using var reader = Open(bytes);
        var page = Assert.Single(reader.Pages);
        Assert.Equal(0, page.Resources.Count);
        Assert.Null(page.Dictionary.Get(CosNames.Resources)); // not attached: the caller must attach it (documented)
    }

    // ---------- The update trailer keeps the previous trailer's keys ----------

    [Theory]
    [InlineData(XrefStyle.Classic)]
    [InlineData(XrefStyle.Stream)]
    [InlineData(XrefStyle.Hybrid)]
    public void IncrementalTrailer_KeepsCustomKeys_AndDropsSectionKeys(XrefStyle style)
    {
        var original = Sample().AddObject(6, "<< /Marker (six) >>").Build(style, "/MyKey (keep me) /MyRef 6 0 R");
        using var reader = Open(original);
        reader.Replace(new CosReference(6), new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("six*") });
        var output = SaveIncremental(reader);

        using var reopened = Open(output);
        Assert.Empty(reopened.Diagnostics);
        var trailer = reopened.Trailer;
        Assert.Equal("keep me", Encoding.ASCII.GetString(Assert.IsType<CosString>(trailer.Get(CosName.Get("MyKey"))).Bytes));
        Assert.Equal(new CosReference(6), trailer.Get(CosName.Get("MyRef")));
        Assert.Equal(reader.Xref.LastXrefOffset, Assert.IsType<CosInteger>(trailer.Get(CosNames.Prev)).Value);
        Assert.Null(trailer.Get(CosName.Get("XRefStm")));
        Assert.Null(trailer.Get(CosNames.Filter));
        Assert.Null(trailer.Get(CosName.Get("DecodeParms")));
        Assert.Equal("six*", MarkerOf(reopened, 6));
    }

    // ---------- Object numbers stop at the implementation limit ----------

    [Theory]
    [InlineData("2147483647")]
    [InlineData("9999999999999")]
    public void HugeTrailerSize_IsClampedToTheObjectNumberLimit(string size)
    {
        var text = Latin1(Sample().Build(XrefStyle.Classic)).Replace("/Size 6 ", $"/Size {size} ", StringComparison.Ordinal);
        using var reader = Open(Encoding.Latin1.GetBytes(text));
        Assert.Equal(8_388_608, reader.NextObjectNumber);
        Assert.Throws<InvalidOperationException>(() => reader.Add(CosBoolean.True));
    }

    [Fact]
    public void Add_StopsAfterTheLastObjectNumber()
    {
        var text = Latin1(Sample().Build(XrefStyle.Classic)).Replace("/Size 6 ", "/Size 8388607 ", StringComparison.Ordinal);
        using var reader = Open(Encoding.Latin1.GetBytes(text));
        Assert.Equal(8_388_607, reader.Add(CosBoolean.True).ObjectNumber);
        Assert.Throws<InvalidOperationException>(() => reader.Add(CosBoolean.False));
        Assert.Equal(8_388_608, reader.NextObjectNumber);
    }

    // ---------- Decode may return the stream's own array ----------

    [Fact]
    public void Decode_WithoutFilters_ReturnsTheStreamsOwnArray()
    {
        // Documented contract: callers must not mutate the result (it can be CosStream.Data itself).
        var stream = new CosStream([1, 2, 3]);
        Assert.Same(stream.Data, StreamFilters.Decode(stream, v => v));
        var crypt = new CosStream([4, 5]);
        crypt.Dictionary[CosNames.Filter] = CosName.Get("Crypt");
        Assert.Same(crypt.Data, StreamFilters.Decode(crypt, v => v));
    }

    // ---------- Indirect /CFM, lone-surrogate passwords ----------

    [Fact]
    public void IndirectCfm_InsideTheCryptFilter_IsResolved()
    {
        var (encryptBody, id) = BorrowSecurity("enc-aes-128.pdf");
        Assert.Contains("/CFM /AESV2", encryptBody, StringComparison.Ordinal);
        TestPdfBuilder Base(string encrypt) => new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(9, encrypt, gen: 1)
            .AddObject(10, "/AESV2", gen: 1);
        var trailer = $"/Encrypt 9 1 R /ID {id}";
        byte[] cipher;
        using (var probe = Open(Base(encryptBody).Build(XrefStyle.Classic, trailer), "user"))
        {
            cipher = probe.Security!.EncryptData("indirect cfm"u8, 4, 0, isStream: false);
        }

        var indirect = encryptBody.Replace("/CFM /AESV2", "/CFM 10 1 R", StringComparison.Ordinal);
        var bytes = Base(indirect).AddObject(4, $"<< /S <{Convert.ToHexString(cipher)}> >>").Build(XrefStyle.Classic, trailer);
        using var reader = Open(bytes, "user");
        var four = Assert.IsType<CosDictionary>(reader.Resolve(new CosReference(4)));
        Assert.Equal("indirect cfm"u8.ToArray(), Assert.IsType<CosString>(four.Get(CosName.Get("S"))).Bytes);
    }

    [Theory]
    [InlineData("enc-aes-256-r6.pdf")]
    [InlineData("enc-aes-256-r5.pdf")]
    public void LoneSurrogatePassword_ThrowsOnlyPasswordException(string file)
    {
        Assert.Throws<Charta.Reading.PdfPasswordException>(() => Open(File.ReadAllBytes(DataPath(file)), "a\uD800b"));
    }

    // ---------- Further corner cases of the topics above ----------

    /// <summary>Objects 1–6 (contiguous, so a classic table is one subsection from 0); 5 is a plain dictionary.</summary>
    private static TestPdfBuilder Contiguous(string objectSix) => new TestPdfBuilder()
        .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
        .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
        .AddObject(3, "<< /Marker (three) >>")
        .AddObject(4, "<< /Marker (four) >>")
        .AddObject(5, "<< /Marker (five) >>")
        .AddObject(6, objectSix);

    private static string StreamObject(string data) =>
        string.Create(CultureInfo.InvariantCulture, $"<< /Length {data.Length} >>\nstream\n{data}\nendstream");

    [Fact]
    public void ObjectOffsetRetry_MatchesGeneration_AndSkipsStreamBodies()
    {
        // Object 5's offset is wrong. Its real header is early in the file; later, the data of an uncompressed stream
        // holds a line that looks like "5 0 obj" (and would win as the "last" header if the stream body were scanned).
        var builder = Contiguous(StreamObject("data\n5 0 obj\n<< /Marker (fake) >>\nendobj\nmore"));
        var file = builder.Build(XrefStyle.Classic);
        SetClassicOffset(file, builder.LastXrefOffset, 5, 3);
        using (var reader = Open(file))
        {
            Assert.Equal("five", MarkerOf(reader, 5));
            Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.ObjectOffsetCorrected);
            Assert.DoesNotContain(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);
        }

        // Without the real header (same length, so no offset moves) only the text inside the stream is left: no object 5.
        var text = Latin1(file).Replace("\n5 0 obj\n<< /Marker (five)", "\nX 0 obj\n<< /Marker (five)", StringComparison.Ordinal);
        using var broken = Open(Encoding.Latin1.GetBytes(text));
        Assert.Same(CosNull.Instance, broken.GetObject(new CosReference(5)));
        Assert.Contains(broken.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);
        Assert.DoesNotContain(broken.Diagnostics, d => d.Code == PdfReadDiagnosticCode.ObjectOffsetCorrected);
    }

    [Fact]
    public void ObjectOffsetRetry_IgnoresOtherGeneration()
    {
        var builder = Contiguous("<< /Marker (six) >>");
        var file = builder.Build(XrefStyle.Classic);
        SetClassicOffset(file, builder.LastXrefOffset, 5, 3);

        // The cross-reference says generation 0; the only "5 N obj" header in the file says 1.
        var text = Latin1(file).Replace("\n5 0 obj\n", "\n5 1 obj\n", StringComparison.Ordinal);
        using var reader = Open(Encoding.Latin1.GetBytes(text));
        Assert.Same(CosNull.Instance, reader.GetObject(new CosReference(5)));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);
        Assert.DoesNotContain(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.ObjectOffsetCorrected);
    }

    [Fact]
    public void ObjectOffsetRetry_TakesTheLastHeaderOfTheRightGeneration()
    {
        // A later header of another generation of the same number must not hide the matching one.
        var builder = Contiguous("<< /Marker (six) >>").AddObject(7, "<< /Marker (other) >>");
        var file = builder.Build(XrefStyle.Classic);
        SetClassicOffset(file, builder.LastXrefOffset, 5, 3);
        var text = Latin1(file).Replace("\n7 0 obj\n", "\n5 1 obj\n", StringComparison.Ordinal);
        using var reader = Open(Encoding.Latin1.GetBytes(text));
        Assert.Equal("five", MarkerOf(reader, 5));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.ObjectOffsetCorrected);
    }

    [Fact]
    public void ObjectOffsetRetry_HostileHeaderLookingText_IsLinear()
    {
        // A string literal that never closes and holds 1 MB of header-looking lines: every one is a candidate for the
        // scan, none is a stream, and each is examined only within its own few bytes.
        var hostile = new StringBuilder("<< /A (");
        for (var n = 10; hostile.Length < 1_000_000; n++)
        {
            hostile.Append(CultureInfo.InvariantCulture, $"\n{n} 0 obj\n(\n");
        }

        var builder = Contiguous(hostile.ToString());
        var file = builder.Build(XrefStyle.Classic);
        SetClassicOffset(file, builder.LastXrefOffset, 5, 3);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var reader = Open(file);
        Assert.Equal("five", MarkerOf(reader, 5));
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"The scan took {watch.Elapsed}");
    }

    [Theory]
    [InlineData(XrefStyle.Classic)]
    [InlineData(XrefStyle.Stream)]
    public void Replace_AcceptsExistingNumberAboveCap(XrefStyle style)
    {
        // The trailer /Size is clamped to the object-number limit, but the cross-reference has an entry above it.
        const int Big = 9_000_000;
        var builder = Contiguous("<< /Marker (six) >>").AddObject(Big, "<< /Marker (big) >>");
        using var reader = Open(builder.Build(style));
        Assert.Equal(ReadBudget.MaxObjectNumber + 1, reader.NextObjectNumber);
        Assert.Equal("big", MarkerOf(reader, Big));

        var reference = new CosReference(Big);
        var replacement = new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("big*") };
        reader.Replace(reference, replacement);
        Assert.Same(replacement, reader.GetObject(reference));
        Assert.Contains(reader.ChangedObjects, r => r.ObjectNumber == Big);

        // A number without an entry is still refused, above or below the cap.
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Replace(new CosReference(Big + 100), replacement));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Replace(new CosReference(ReadBudget.MaxObjectNumber + 1), replacement));

        // The incremental update writes the object, and its /Size stays above every object number of the file.
        using var reopened = Open(SaveIncremental(reader));
        Assert.Equal("big*", MarkerOf(reopened, Big));
        Assert.True(
            Assert.IsType<CosInteger>(reopened.Trailer.Get(CosNames.Size)).Value > reopened.Xref.Entries.Keys.Max(),
            "/Size must be above every object number in the file");
        Assert.Empty(reopened.Diagnostics);
    }

    [Fact]
    public void DecodeStream_SameStreamTwice_ChargesBudgetOnce()
    {
        var budget = new ReadBudget(600, ReadBudget.MaxObjectNumber, maxRetainedObjectStreamBytes: 1000);
        var bytes = RawPdf([.. CatalogAndPages, (5, StreamBody("/Filter /FlateDecode", Zlib(new byte[600])))], []);
        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), null, budget);
        var stream = Assert.IsType<CosStream>(reader.GetObject(new CosReference(5)));

        var first = reader.DecodeStream(stream);
        Assert.Equal(600, first.Length);
        Assert.Same(first, reader.DecodeStream(stream));
        Assert.Equal(600, budget.DecodedBytes);
    }

    [Fact]
    public void DecodeStream_Cache_IsBoundedLru_AndSkipsOversizedOutput()
    {
        var budget = new ReadBudget(1_000_000, ReadBudget.MaxObjectNumber, maxRetainedObjectStreamBytes: 1000, maxCachedDecodedBytes: 1000);
        byte[] Flate(int length) => StreamBody("/Filter /FlateDecode", Zlib(new byte[length]));
        var bytes = RawPdf(
            [.. CatalogAndPages, (5, Flate(400)), (6, Flate(400)), (7, Flate(400)), (8, Flate(1500))], []);
        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), null, budget);
        CosStream Stream(int number) => Assert.IsType<CosStream>(reader.GetObject(new CosReference(number)));
        long Charged(int number)
        {
            var stream = Stream(number);
            var before = budget.DecodedBytes;
            reader.DecodeStream(stream);
            Assert.True(reader.CachedDecodedStreamBytes <= 1000, $"{reader.CachedDecodedStreamBytes} bytes cached");
            return budget.DecodedBytes - before;
        }

        Assert.Equal(400, Charged(5));
        Assert.Equal(400, Charged(6));
        Assert.Equal(0, Charged(5)); // a hit: 5 is now the most recently used
        Assert.Equal(400, Charged(7)); // 1200 bytes do not fit: 6, the least recently used, is evicted
        Assert.Equal(0, Charged(5));
        Assert.Equal(0, Charged(7));
        Assert.Equal(400, Charged(6)); // decoded again (and charged again); 5 is the one that goes now

        // 1500 bytes can never fit, so they are not cached (and evict nothing).
        Assert.Equal(1500, Charged(8));
        Assert.Equal(1500, Charged(8));
        Assert.Equal(0, Charged(7));
        Assert.Equal(0, Charged(6));
    }

    [Fact]
    public void DecodeStream_MarkChanged_DropsTheCachedOutput()
    {
        var budget = new ReadBudget(1_000_000, ReadBudget.MaxObjectNumber, maxRetainedObjectStreamBytes: 1000);
        var bytes = RawPdf([.. CatalogAndPages, (5, StreamBody("/Filter /FlateDecode", Zlib(new byte[600])))], []);
        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), null, budget);
        var reference = new CosReference(5);
        var stream = Assert.IsType<CosStream>(reader.GetObject(reference));
        Assert.Equal(600, reader.DecodeStream(stream).Length);
        Assert.Equal(600, reader.CachedDecodedStreamBytes);

        // An in-place edit of /Filter, reported with MarkChanged: the next decode reflects it.
        var filter = stream.Dictionary.Get(CosNames.Filter)!;
        stream.Dictionary.Remove(CosNames.Filter);
        reader.MarkChanged(reference);
        Assert.Equal(0, reader.CachedDecodedStreamBytes);
        Assert.Same(stream.Data, reader.DecodeStream(stream));

        // Putting the filter back and marking again decodes (and charges) afresh.
        stream.Dictionary[CosNames.Filter] = filter;
        reader.MarkChanged(reference);
        Assert.Equal(600, reader.DecodeStream(stream).Length);
        Assert.Equal(1200, budget.DecodedBytes);
    }

    [Fact]
    public void DecodeStream_Replace_DropsTheOldOutput()
    {
        var budget = new ReadBudget(1_000_000, ReadBudget.MaxObjectNumber, maxRetainedObjectStreamBytes: 1000);
        var bytes = RawPdf([.. CatalogAndPages, (5, StreamBody("/Filter /FlateDecode", Zlib(new byte[600])))], []);
        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), null, budget);
        var reference = new CosReference(5);
        var old = Assert.IsType<CosStream>(reader.GetObject(reference));
        Assert.Equal(600, reader.DecodeStream(old).Length);
        Assert.Equal(600, reader.CachedDecodedStreamBytes);

        var replacement = new CosStream(Zlib(new byte[300]));
        replacement.Dictionary[CosNames.Filter] = CosNames.FlateDecode;
        reader.Replace(reference, replacement);
        Assert.Equal(0, reader.CachedDecodedStreamBytes);
        Assert.Equal(300, reader.DecodeStream(Assert.IsType<CosStream>(reader.GetObject(reference))).Length);
        Assert.Equal(300, reader.CachedDecodedStreamBytes);
        Assert.Equal(900, budget.DecodedBytes);
    }

    [Fact]
    public void ObjectStreamCache_IsLru()
    {
        // Three object streams (A, B, C) of identical decoded size; the cache holds exactly two.
        var objects = new List<(int, byte[])>(CatalogAndPages);
        var packed = new List<(int, int, int)>();
        var length = 0;
        for (var s = 0; s < 3; s++)
        {
            var first = 20 + (10 * s);
            IReadOnlyList<(int Num, string Body)> members =
                [.. Enumerable.Range(first, 3).Select(n => (n, string.Create(CultureInfo.InvariantCulture, $"<< /Id {n} >>")))];
            var (dictionary, decoded) = ObjectStream(members, padding: 4000);
            length = decoded.Length;
            objects.Add((10 + s, StreamBody(dictionary + " /Filter /FlateDecode", Zlib(decoded))));
            for (var i = 0; i < 3; i++)
            {
                packed.Add((first + i, 10 + s, i));
            }
        }

        var budget = new ReadBudget(64L * 1024 * 1024, ReadBudget.MaxObjectNumber, maxRetainedObjectStreamBytes: 2L * length);
        using var reader = PdfDocumentReader.Open(new MemoryStream(RawPdf(objects, packed)), null, budget);
        void Load(int number) => Assert.IsType<CosDictionary>(reader.GetObject(new CosReference(number)));

        Load(20); // A decoded
        Load(30); // B decoded
        Load(21); // A again: a cache hit, so A is more recent than B
        Load(40); // C decoded: one of A and B must go, and it is B (FIFO would drop A)
        var before = budget.DecodedBytes;
        Load(22); // another member of A
        Assert.Equal(before, budget.DecodedBytes);
        Load(31); // B was evicted: decoded (and charged) again
        Assert.Equal(before + length, budget.DecodedBytes);
        Assert.True(reader.RetainedObjectStreamBytes <= 2L * length);
    }
}
