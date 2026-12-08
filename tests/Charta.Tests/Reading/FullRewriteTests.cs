using System.IO.Compression;
using System.Text;
using Charta.Cos;
using Charta.Encryption;
using Charta.Reading;
using Xunit;

namespace Charta.Tests.Reading;

public class FullRewriteTests
{
    private static readonly PdfWriterOptions Classic = new() { XrefMode = XrefMode.Classic };

    private static string DataPath(string file) => Path.Combine(AppContext.BaseDirectory, "Data", "Reading", file);

    private static string OutputPath(string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "reading-out");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    public static TheoryData<string> Inputs() =>
    [
        "golden:fluent-sample.pdf",
        "golden:font-sample.pdf",
        "golden:hello-classic.pdf",
        "golden:hello-xrefstream.pdf",
        "golden:image-sample.pdf",
        "golden:layout-sample.pdf",
        "style:Classic",
        "style:Stream",
        "style:ObjectStreams",
        "style:Hybrid",
        "data:irs-fw9.pdf",
    ];

    public static TheoryData<string> EncryptedInputs() =>
    [
        "enc-rc4-40.pdf",
        "enc-rc4-128.pdf",
        "enc-aes-128.pdf",
        "enc-aes-256-r6.pdf",
        "enc-aes-256-r5.pdf",
        "enc-empty-user.pdf",
    ];

    private static byte[] Load(string input)
    {
        var (kind, name) = (input[..input.IndexOf(':')], input[(input.IndexOf(':') + 1)..]);
        return kind switch
        {
            "golden" => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", name)),
            "data" => File.ReadAllBytes(DataPath(name)),
            _ => Sample(Enum.Parse<XrefStyle>(name)),
        };
    }

    private static byte[] Sample(XrefStyle style)
    {
        const string content = "BT /F1 12 Tf 72 700 Td (Hello) Tj ET";
        return new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>")
            .AddObject(4, $"<< /Length {content.Length} >>\nstream\n{content}\nendstream")
            .AddObject(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .AddObject(6, "<< /Orphan true >>")
            .Build(style);
    }

    private static PdfDocumentReader Open(byte[] bytes, string? password = null) =>
        PdfDocumentReader.Open(new MemoryStream(bytes), password);

    private static byte[] Rewrite(PdfDocumentReader reader, PdfWriterOptions? options = null)
    {
        using var output = new MemoryStream();
        FullRewriteWriter.Write(reader, output, options ?? PdfWriterOptions.Default);
        return output.ToArray();
    }

    private static List<byte[]> PageContents(PdfDocumentReader reader)
    {
        var result = new List<byte[]>();
        foreach (var page in reader.Pages)
        {
            var contents = reader.Resolve(page.Dictionary.Get(CosNames.Contents) ?? CosNull.Instance);
            var parts = contents is CosArray array ? array.Items.Select(reader.Resolve).ToList() : [contents];
            var bytes = new List<byte>();
            foreach (var part in parts.OfType<CosStream>())
            {
                bytes.AddRange(StreamFilters.Decode(part, reader.Resolve));
            }

            result.Add([.. bytes]);
        }

        return result;
    }

    private static CosDictionary EncryptDictionary(PdfDocumentReader reader) =>
        Assert.IsType<CosDictionary>(reader.Resolve(reader.Trailer.Get(CosName.Get("Encrypt"))!));

    [Theory]
    [MemberData(nameof(Inputs))]
    public void RoundTrip_PreservesContent(string input)
    {
        using var original = Open(Load(input));
        var bytes = Rewrite(original);
        File.WriteAllBytes(OutputPath(input.Replace(':', '-') + (input.EndsWith(".pdf", StringComparison.Ordinal) ? "" : ".pdf")), bytes);

        using var reopened = Open(bytes);
        Assert.Equal(original.Pages.Count, reopened.Pages.Count);
        Assert.Equal(PageContents(original), PageContents(reopened));
        Assert.Empty(reopened.Diagnostics);
        Assert.Null(reopened.Security);
    }

    [Fact]
    public void RoundTrip_ClassicXref_Works()
    {
        using var original = Open(Sample(XrefStyle.ObjectStreams));
        var bytes = Rewrite(original, Classic);
        Assert.Contains("\nxref\n", Encoding.Latin1.GetString(bytes));
        using var reopened = Open(bytes);
        Assert.Equal(PageContents(original), PageContents(reopened));
    }

    [Theory]
    [MemberData(nameof(EncryptedInputs))]
    public void RoundTrip_Encrypted_StaysEncrypted(string file)
    {
        var password = file == "enc-empty-user.pdf" ? null : "user";
        var input = File.ReadAllBytes(DataPath(file));
        using var original = Open(input, password);
        var bytes = Rewrite(original);
        File.WriteAllBytes(OutputPath(file), bytes);

        using var reopened = Open(bytes, password);
        Assert.NotNull(reopened.Security);
        var before = EncryptDictionary(original);
        var after = EncryptDictionary(reopened);
        Assert.Equal(Integer(before, "V"), Integer(after, "V"));
        Assert.Equal(Integer(before, "R"), Integer(after, "R"));
        Assert.Equal(original.FileId0, reopened.FileId0);
        Assert.Equal(original.Pages.Count, reopened.Pages.Count);
        Assert.Equal(PageContents(original), PageContents(reopened));
        Assert.Empty(reopened.Diagnostics);

        // The content must not appear in the clear.
        Assert.DoesNotContain("Hello", Encoding.Latin1.GetString(bytes));
        if (password is not null)
        {
            Assert.Throws<PdfPasswordException>(() => Open(bytes, "wrong"));
        }
    }

    private static long? Integer(CosDictionary dictionary, string key) =>
        dictionary.Get(CosName.Get(key)) is CosInteger i ? i.Value : null;

    [Fact]
    public void Rewrite_DropsUnreachable()
    {
        using var original = Open(Sample(XrefStyle.Classic));
        Assert.IsType<CosDictionary>(original.GetObject(new CosReference(6)));
        var bytes = Rewrite(original, Classic);
        Assert.DoesNotContain("Orphan", Encoding.Latin1.GetString(bytes));
        using var reopened = Open(bytes);
        Assert.Equal(6, reopened.NextObjectNumber); // objects 1 to 5, dense (no object 6)
    }

    [Fact]
    public void Rewrite_AppliesReplace()
    {
        using var original = Open(Sample(XrefStyle.Classic));
        original.Replace(new CosReference(4), CosString.FromAscii("changed"));
        var bytes = Rewrite(original);
        using var reopened = Open(bytes);
        var page = Assert.Single(reopened.Pages);
        var contents = reopened.Resolve(page.Dictionary.Get(CosNames.Contents)!);
        Assert.Equal("changed", Encoding.ASCII.GetString(Assert.IsType<CosString>(contents).Bytes));
    }

    [Fact]
    public void Rewrite_AddedObjectsAreIncluded()
    {
        using var original = Open(Sample(XrefStyle.Classic));
        var added = original.Add(CosString.FromAscii("added"));
        original.Catalog[CosName.Get("Extra")] = added;
        original.MarkChanged(new CosReference(1));
        var bytes = Rewrite(original);
        using var reopened = Open(bytes);
        var extra = reopened.Resolve(reopened.Catalog.Get(CosName.Get("Extra"))!);
        Assert.Equal("added", Encoding.ASCII.GetString(Assert.IsType<CosString>(extra).Bytes));
    }

    [Fact]
    public void Rewrite_TwiceGivesIdenticalBytes_AndLeavesReaderUntouched()
    {
        using var original = Open(Sample(XrefStyle.ObjectStreams));
        var before = original.OriginalBytes.ToArray();
        var first = Rewrite(original);
        var second = Rewrite(original);
        Assert.Equal(first, second);
        Assert.Equal(before, original.OriginalBytes.ToArray());
        Assert.Empty(original.ChangedObjects);

        // The reader's own graph still holds the original numbers and references.
        Assert.Equal(1, Assert.IsType<CosReference>(original.Trailer.Get(CosNames.Root)).ObjectNumber);
        Assert.Equal(3, Assert.Single(original.Pages).Reference.ObjectNumber);
        Assert.IsType<CosReference>(original.Pages[0].Dictionary.Get(CosNames.Contents));
    }

    [Fact]
    public void Rewrite_RenumbersDensely()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 20 0 R >>")
            .AddObject(20, "<< /Type /Pages /Kids [300 0 R] /Count 1 >>")
            .AddObject(300, "<< /Type /Page /Parent 20 0 R /MediaBox [0 0 10 10] >>")
            .AddObject(4000, "<< /Orphan true >>")
            .Build(XrefStyle.Classic);
        using var original = Open(bytes);
        var output = Rewrite(original, Classic);
        using var reopened = Open(output);
        Assert.Equal(4, reopened.NextObjectNumber);
        Assert.Equal(
            [1, 2, 3], reopened.Xref.Entries.Where(e => e.Value.Kind != XrefEntryKind.Free).Select(e => e.Key).Order());
        Assert.Single(reopened.Pages);
    }

    [Fact]
    public void Rewrite_BrokenReference_BecomesNull()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R /Dangling 99 0 R /List [99 0 R 2 0 R] >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R >>")
            .Build(XrefStyle.Classic);
        using var original = Open(bytes);
        var output = Rewrite(original, Classic);
        var text = Encoding.Latin1.GetString(output);
        Assert.DoesNotContain("99 0 R", text);
        using var reopened = Open(output);
        Assert.IsType<CosNull>(reopened.Catalog.Get(CosName.Get("Dangling")));
        Assert.IsType<CosNull>(Assert.IsType<CosArray>(reopened.Catalog.Get(CosName.Get("List")))[0]);
    }

    [Fact]
    public void Rewrite_LongReferenceChain_DoesNotOverflow()
    {
        const int length = 30000;
        var builder = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R /Chain 10 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R >>");
        for (var i = 0; i < length; i++)
        {
            builder.AddObject(10 + i, i == length - 1 ? "<< /End true >>" : $"<< /Next {11 + i} 0 R >>");
        }

        using var original = Open(builder.Build(XrefStyle.Classic));
        var output = Rewrite(original, Classic);
        using var reopened = Open(output);
        Assert.Equal(length + 3, reopened.NextObjectNumber - 1);
    }

    [Fact]
    public void Rewrite_PreservesInfoAndFileId()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R >>")
            .AddObject(4, "<< /Title (Doc) >>")
            .Build(XrefStyle.Classic, trailerExtras: "/Info 4 0 R /ID [<0102030405060708090A0B0C0D0E0F10> <AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA>]");
        using var original = Open(bytes);
        var output = Rewrite(original, Classic);
        using var reopened = Open(output);
        Assert.Equal(original.FileId0, reopened.FileId0);
        var info = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Trailer.Get(CosName.Get("Info"))!));
        Assert.Equal("Doc", Encoding.ASCII.GetString(Assert.IsType<CosString>(info.Get(CosName.Get("Title"))).Bytes));
        var ids = Assert.IsType<CosArray>(reopened.Trailer.Get(CosNames.Id));
        Assert.NotEqual(Assert.IsType<CosString>(ids[0]).Bytes, Assert.IsType<CosString>(ids[1]).Bytes);
    }

    [Fact]
    public void Rewrite_Pdf20Header_IsKept_AndOlderBecomes17()
    {
        var sample = Sample(XrefStyle.Classic);
        var v20 = (byte[])sample.Clone();
        v20[5] = (byte)'2';
        v20[7] = (byte)'0';
        using (var reader = Open(v20))
        {
            Assert.StartsWith("%PDF-2.0\n", Encoding.Latin1.GetString(Rewrite(reader)));
        }

        var v14 = (byte[])sample.Clone();
        v14[5] = (byte)'1';
        v14[7] = (byte)'4';
        using (var reader = Open(v14))
        {
            Assert.StartsWith("%PDF-1.7\n", Encoding.Latin1.GetString(Rewrite(reader)));
        }
    }

    [Fact]
    public void Rewrite_SignatureContents_StayUnencrypted()
    {
        // Place a signature dictionary under the genuine /Encrypt of an AES fixture; its /Contents is read as written.
        using var original = Open(File.ReadAllBytes(DataPath("enc-aes-128.pdf")), "user");
        var signature = new CosDictionary();
        signature[CosNames.Type] = CosName.Get("Sig");
        signature[CosName.Get("Contents")] = new CosString([1, 2, 3, 4, 5, 6, 7, 8]);
        signature[CosName.Get("Name")] = CosString.FromAscii("Signer");
        var reference = original.Add(signature);
        original.Catalog[CosName.Get("Sig")] = reference;
        original.MarkChanged(new CosReference(Assert.IsType<CosReference>(original.Trailer.Get(CosNames.Root)).ObjectNumber));
        var bytes = Rewrite(original);
        Assert.Contains("<0102030405060708>", Encoding.Latin1.GetString(bytes));
        using var reopened = Open(bytes, "user");
        var sig = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("Sig"))!));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], Assert.IsType<CosString>(sig.Get(CosName.Get("Contents"))).Bytes);
        Assert.Equal("Signer", Encoding.ASCII.GetString(Assert.IsType<CosString>(sig.Get(CosName.Get("Name"))).Bytes));
    }

    /// <summary>
    /// A document under Charta's own R6 handler (password "pw"). <paramref name="body"/> writes extra objects and sets
    /// catalog entries; <paramref name="tweakEncrypt"/> may change the /Encrypt dictionary.
    /// </summary>
    private static byte[] BuildEncrypted(
        Action<PdfWriter, CosDictionary> body, Action<PdfWriter, CosDictionary>? tweakEncrypt = null)
    {
        var handler = new StandardSecurityHandler("pw", null, PdfPermissions.Print);
        using var buffer = new MemoryStream();
        using (var writer = new PdfWriter(buffer, new PdfWriterOptions { XrefMode = XrefMode.Classic, CompressStreams = false }))
        {
            writer.Encryptor = handler;
            var catalogRef = writer.Allocate();
            var pagesRef = writer.Allocate();
            writer.WriteHeader();
            var catalog = new CosDictionary
            {
                [CosNames.Type] = CosNames.Catalog,
                [CosNames.Pages] = pagesRef,
            };
            body(writer, catalog);
            writer.WriteObject(catalogRef, catalog);
            writer.WriteObject(pagesRef, new CosDictionary
            {
                [CosNames.Type] = CosNames.Pages,
                [CosNames.Kids] = new CosArray(),
                [CosNames.Count] = new CosInteger(0),
            });
            var encrypt = handler.BuildDictionary();
            tweakEncrypt?.Invoke(writer, encrypt);
            var encryptRef = writer.Allocate();
            writer.WriteObject(encryptRef, encrypt);
            writer.WriteTrailer(catalogRef, null, encryptRef);
        }

        return buffer.ToArray();
    }

    private static byte[] Zlib(string text)
    {
        using var buffer = new MemoryStream();
        using (var zlib = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(Encoding.ASCII.GetBytes(text));
        }

        return buffer.ToArray();
    }

    private static CosStream CatalogStream(PdfDocumentReader reader, string key) =>
        Assert.IsType<CosStream>(reader.Resolve(reader.Catalog.Get(CosName.Get(key))!));

    [Fact]
    public void Rewrite_NamedCryptFilter_IsDroppedAndReencryptedWithStmF()
    {
        // /Ident (CFM /None) differs from /StmF (AESV3): the reader sees the stream as stored (plaintext).
        var input = BuildEncrypted(
            (w, catalog) =>
            {
                var data = new CosStream(Zlib("crypt me")) { PreEncoded = true, Encrypt = false };
                data.Dictionary[CosNames.Filter] = new CosArray(CosName.Get("Crypt"), CosNames.FlateDecode);
                data.Dictionary[CosName.Get("DecodeParms")] = new CosArray(
                    new CosDictionary { [CosName.Get("Name")] = CosName.Get("Ident") }, CosNull.Instance);
                var reference = w.Allocate();
                w.WriteObject(reference, data);
                catalog[CosName.Get("Data")] = reference;
            },
            (_, encrypt) =>
            {
                var cf = Assert.IsType<CosDictionary>(encrypt.Get(CosName.Get("CF")));
                cf[CosName.Get("Ident")] = new CosDictionary { [CosName.Get("CFM")] = CosName.Get("None") };
            });
        using var original = Open(input, "pw");
        Assert.Equal("crypt me"u8.ToArray(), StreamFilters.Decode(CatalogStream(original, "Data"), original.Resolve));

        var output = Rewrite(original);
        using var reopened = Open(output, "pw");
        var stream = CatalogStream(reopened, "Data");
        Assert.Equal("crypt me"u8.ToArray(), StreamFilters.Decode(stream, reopened.Resolve));
        Assert.Equal("FlateDecode", Assert.IsType<CosName>(stream.Dictionary.Get(CosNames.Filter)).Value);
        Assert.Null(stream.Dictionary.Get(CosName.Get("DecodeParms")));
        Assert.Empty(reopened.Diagnostics);
        // The reader's own copy keeps its /Crypt entry.
        Assert.IsType<CosArray>(CatalogStream(original, "Data").Dictionary.Get(CosNames.Filter));
    }

    [Fact]
    public void Rewrite_EncryptMetadataFalse_KeepsMetadataPlaintext()
    {
        var input = BuildEncrypted(
            (w, catalog) =>
            {
                var metadata = new CosStream("<x:xmpmeta/>"u8.ToArray()) { Encrypt = false, AllowCompression = false };
                metadata.Dictionary[CosNames.Type] = CosName.Get("Metadata");
                metadata.Dictionary[CosNames.Subtype] = CosName.Get("XML");
                var reference = w.Allocate();
                w.WriteObject(reference, metadata);
                catalog[CosName.Get("Metadata")] = reference;
                var data = new CosStream("secret data"u8.ToArray()) { AllowCompression = false };
                var dataRef = w.Allocate();
                w.WriteObject(dataRef, data);
                catalog[CosName.Get("Data")] = dataRef;
            },
            (_, encrypt) => encrypt[CosName.Get("EncryptMetadata")] = CosBoolean.False);
        using var original = Open(input, "pw");
        var output = Rewrite(original);
        var text = Encoding.Latin1.GetString(output);
        Assert.Contains("<x:xmpmeta/>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret data", text, StringComparison.Ordinal);
        using var reopened = Open(output, "pw");
        Assert.Equal("<x:xmpmeta/>"u8.ToArray(), CatalogStream(reopened, "Metadata").Data);
        Assert.Equal("secret data"u8.ToArray(), CatalogStream(reopened, "Data").Data);
    }

    [Fact]
    public void Rewrite_CryptIdentityStream_StaysPlaintext()
    {
        var input = BuildEncrypted((w, catalog) =>
        {
            var data = new CosStream("identity data"u8.ToArray()) { PreEncoded = true, Encrypt = false };
            data.Dictionary[CosNames.Filter] = CosName.Get("Crypt");
            data.Dictionary[CosName.Get("DecodeParms")] = new CosDictionary { [CosName.Get("Name")] = CosNames.Identity };
            var reference = w.Allocate();
            w.WriteObject(reference, data);
            catalog[CosName.Get("Data")] = reference;
        });
        using var original = Open(input, "pw");
        var output = Rewrite(original);
        Assert.Contains("identity data", Encoding.Latin1.GetString(output), StringComparison.Ordinal);
        using var reopened = Open(output, "pw");
        var stream = CatalogStream(reopened, "Data");
        Assert.Equal("identity data"u8.ToArray(), stream.Data);
        Assert.Equal("Crypt", Assert.IsType<CosName>(stream.Dictionary.Get(CosNames.Filter)).Value);
    }

    [Fact]
    public void Rewrite_DocTimeStampContents_StayUnencrypted()
    {
        var input = BuildEncrypted((w, catalog) =>
        {
            var stamp = new CosDictionary
            {
                [CosNames.Type] = CosName.Get("DocTimeStamp"),
                [CosName.Get("Contents")] = new CosString([9, 8, 7, 6, 5, 4, 3, 2]) { Encrypt = false },
                [CosName.Get("Name")] = CosString.FromAscii("Stamper"),
            };
            var reference = w.Allocate();
            w.WriteObject(reference, stamp);
            catalog[CosName.Get("Stamp")] = reference;
        });
        using var original = Open(input, "pw");
        var output = Rewrite(original);
        Assert.Contains("<0908070605040302>", Encoding.Latin1.GetString(output), StringComparison.Ordinal);
        using var reopened = Open(output, "pw");
        var stamp = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("Stamp"))!));
        Assert.Equal([9, 8, 7, 6, 5, 4, 3, 2], Assert.IsType<CosString>(stamp.Get(CosName.Get("Contents"))).Bytes);
        Assert.Equal("Stamper"u8.ToArray(), Assert.IsType<CosString>(stamp.Get(CosName.Get("Name"))).Bytes);
    }

    [Fact]
    public void Rewrite_EncryptDictionaryWithIndirectReferents_Reopens()
    {
        var input = BuildEncrypted(
            (w, catalog) =>
            {
                var data = new CosStream("payload"u8.ToArray()) { AllowCompression = false };
                var reference = w.Allocate();
                w.WriteObject(reference, data);
                catalog[CosName.Get("Data")] = reference;
            },
            (w, encrypt) =>
            {
                var cfRef = w.Allocate();
                w.WriteObject(cfRef, Assert.IsType<CosDictionary>(encrypt.Get(CosName.Get("CF"))));
                encrypt[CosName.Get("CF")] = cfRef;
            });
        using var original = Open(input, "pw");
        var output = Rewrite(original);
        using var reopened = Open(output, "pw");
        Assert.Equal("payload"u8.ToArray(), CatalogStream(reopened, "Data").Data);
        Assert.IsType<CosReference>(EncryptDictionary(reopened).Get(CosName.Get("CF")));
        Assert.Empty(reopened.Diagnostics);
    }
}
