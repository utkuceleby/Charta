using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.Encryption;
using Charta.Reading;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Reading;

public class DecryptionTests
{
    static DecryptionTests() => FontManager.RegisterFont(SyntheticFont.Build());

    private static string DataPath(string file) => Path.Combine(AppContext.BaseDirectory, "Data", "Reading", file);

    private static PdfDocumentReader OpenFile(string path, string? password = null)
    {
        using var stream = File.OpenRead(path);
        return PdfDocumentReader.Open(stream, password);
    }

    private static byte[] FirstPageContent(PdfDocumentReader reader)
    {
        var pages = Assert.IsType<CosDictionary>(reader.Resolve(reader.Catalog.Get(CosName.Get("Pages"))!));
        var kids = Assert.IsType<CosArray>(reader.Resolve(pages.Get(CosName.Get("Kids"))!));
        var page = Assert.IsType<CosDictionary>(reader.Resolve(kids[0]));
        var contents = reader.Resolve(page.Get(CosName.Get("Contents"))!);
        var parts = contents is CosArray array ? array.Items.Select(reader.Resolve).ToList() : [contents];
        var result = new List<byte>();
        foreach (var part in parts)
        {
            result.AddRange(StreamFilters.Decode(Assert.IsType<CosStream>(part), reader.Resolve));
        }

        return [.. result];
    }

    private static byte[] GoldenContent()
    {
        using var reader = OpenFile(Path.Combine(AppContext.BaseDirectory, "Golden", "hello-classic.pdf"));
        Assert.Null(reader.Security);
        return FirstPageContent(reader);
    }

    /// <summary>
    /// Copies the /Encrypt dictionary and /ID of a pypdf fixture into a hand-built file, so a test can place its
    /// own (plaintext or self-encrypted) objects under a genuine, independently generated security handler.
    /// The /Encrypt object gets generation 1 so <see cref="TestPdfBuilder"/> never packs it in an object stream.
    /// </summary>
    private static (string EncryptBody, string IdArray) BorrowSecurity(string fixture)
    {
        var text = Encoding.Latin1.GetString(File.ReadAllBytes(DataPath(fixture)));
        var encryptNumber = Regex.Match(text, @"/Encrypt (\d+) 0 R").Groups[1].Value;
        var body = Regex.Match(text, $@"\n{encryptNumber} 0 obj\s*(<<.*?>>)\s*endobj", RegexOptions.Singleline).Groups[1].Value;
        var id = Regex.Match(text, @"/ID \[ ?(<[0-9a-fA-F]+>) ?(<[0-9a-fA-F]+>) ?\]").Value[4..];
        Assert.NotEmpty(body);
        return (body, id);
    }

    [Theory]
    [InlineData("enc-rc4-40.pdf", "user", 2)]
    [InlineData("enc-rc4-40.pdf", "owner", 2)]
    [InlineData("enc-rc4-128.pdf", "user", 3)]
    [InlineData("enc-rc4-128.pdf", "owner", 3)]
    [InlineData("enc-aes-128.pdf", "user", 4)]
    [InlineData("enc-aes-128.pdf", "owner", 4)]
    [InlineData("enc-aes-256-r6.pdf", "user", 6)]
    [InlineData("enc-aes-256-r6.pdf", "owner", 6)]
    [InlineData("enc-aes-256-r5.pdf", "user", 5)]
    [InlineData("enc-aes-256-r5.pdf", "owner", 5)]
    public void DecryptsAllAlgorithms(string file, string password, int revision)
    {
        using var reader = OpenFile(DataPath(file), password);
        var security = Assert.IsType<StandardDecryptor>(reader.Security);
        Assert.Equal(revision, security.Revision);
        Assert.Equal(password == "owner", security.IsOwner);
        Assert.Equal(GoldenContent(), FirstPageContent(reader));
        Assert.Empty(reader.Diagnostics);
    }

    [Theory]
    [InlineData("enc-rc4-40.pdf")]
    [InlineData("enc-rc4-128.pdf")]
    [InlineData("enc-aes-128.pdf")]
    [InlineData("enc-aes-256-r6.pdf")]
    [InlineData("enc-aes-256-r5.pdf")]
    public void WrongPassword_Throws(string file)
    {
        Assert.Throws<PdfPasswordException>(() => OpenFile(DataPath(file), "wrong"));
        Assert.Throws<PdfPasswordException>(() => OpenFile(DataPath(file)));
    }

    [Fact]
    public void EmptyUserPassword_OpensWithoutPassword()
    {
        using var reader = OpenFile(DataPath("enc-empty-user.pdf"));
        var security = Assert.IsType<StandardDecryptor>(reader.Security);
        Assert.False(security.IsOwner);
        Assert.Equal(GoldenContent(), FirstPageContent(reader));
        Assert.Empty(reader.Diagnostics);
    }

    [Fact]
    public void EmptyUserPassword_OwnerPasswordStillGivesOwner()
    {
        using var reader = OpenFile(DataPath("enc-empty-user.pdf"), "owner");
        Assert.True(reader.Security!.IsOwner);
        Assert.Equal(GoldenContent(), FirstPageContent(reader));
    }

    [Fact]
    public void EncryptedFile_WithBrokenXref_IsRebuiltAndDecrypted()
    {
        // Point startxref at garbage: the reader rebuilds the cross-reference by scanning, then authenticates
        // against the rebuilt trailer's /Encrypt and /ID.
        var bytes = File.ReadAllBytes(DataPath("enc-aes-128.pdf"));
        var text = Encoding.Latin1.GetString(bytes);
        for (var at = text.LastIndexOf("startxref", StringComparison.Ordinal) + "startxref".Length + 1;
             char.IsAsciiDigit(text[at]); at++)
        {
            bytes[at] = (byte)'1';
        }

        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), "user");
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
        Assert.Equal(GoldenContent(), FirstPageContent(reader));
    }

    [Fact]
    public void EncryptedObjectStreams_WithBrokenXref_AreRebuiltAndDecrypted()
    {
        // Acrobat-style layout: AES-128, xref stream, catalog packed in an encrypted object stream. The ObjStm is
        // AES-encrypted after building (its length changes, which also invalidates every later offset) and
        // startxref is pointed at offset 0, so the reader must rebuild by scanning. Packed objects can only be
        // indexed once the password has been authenticated.
        var (encryptBody, id) = BorrowSecurity("enc-aes-128.pdf");
        StandardDecryptor security;
        using (var fixture = OpenFile(DataPath("enc-aes-128.pdf"), "user"))
        {
            security = fixture.Security!;
        }

        var plain = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(4, "<< /Marker /Four /Text (packed plaintext) >>")
            .AddObject(9, encryptBody, gen: 1)
            .Build(XrefStyle.ObjectStreams, $"/Encrypt 9 1 R /ID {id}");

        // Object 10 is the object stream (the object after the highest added one).
        var text = Encoding.Latin1.GetString(plain);
        var header = text.IndexOf("10 0 obj", StringComparison.Ordinal);
        var lengthMatch = Regex.Match(text[header..], @"/Length (\d+)");
        var length = int.Parse(lengthMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        var start = text.IndexOf("stream\n", header, StringComparison.Ordinal) + "stream\n".Length;
        var cipher = security.EncryptData(plain.AsSpan(start, length), 10, 0, isStream: true);
        var lengthAt = header + lengthMatch.Index;
        var startxref = text.LastIndexOf("startxref", StringComparison.Ordinal);
        var rebuilt = text[..lengthAt] + $"/Length {cipher.Length}" + text[(lengthAt + lengthMatch.Length)..start]
            + Encoding.Latin1.GetString(cipher) + text[(start + length)..startxref] + "startxref\n0\n%%EOF\n";

        using var reader = PdfDocumentReader.Open(new MemoryStream(Encoding.Latin1.GetBytes(rebuilt)), "user");
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
        Assert.Equal("Catalog", Assert.IsType<CosName>(reader.Catalog.Get(CosNames.Type)).Value);
        var four = Assert.IsType<CosDictionary>(reader.Resolve(new CosReference(4)));
        Assert.Equal("packed plaintext"u8.ToArray(), Assert.IsType<CosString>(four.Get(CosName.Get("Text"))).Bytes);
    }

    [Fact]
    public void EncryptedFile_WithBrokenXref_AndNoCatalog_ThrowsFormatException()
    {
        // /Root 1 0 R names an object that does not exist. The first scan tolerates the missing catalog only
        // because /Encrypt is present; once the decrypting scan still finds none, opening fails with
        // PdfFormatException (never another exception type).
        var (encryptBody, id) = BorrowSecurity("enc-aes-128.pdf");
        var text = Encoding.Latin1.GetString(new TestPdfBuilder()
            .AddObject(3, "<< /Type /NotACatalog >>")
            .AddObject(9, encryptBody, gen: 1)
            .Build(XrefStyle.Classic, $"/Encrypt 9 1 R /ID {id}"));
        var broken = text[..text.LastIndexOf("startxref", StringComparison.Ordinal)] + "startxref\n0\n%%EOF\n";
        Assert.Throws<PdfFormatException>(() => PdfDocumentReader.Open(new MemoryStream(Encoding.Latin1.GetBytes(broken)), "user"));
    }

    [Fact]
    public void IrsForm_Opens()
    {
        using var reader = OpenFile(DataPath("irs-fw9.pdf"));
        var acroForm = Assert.IsType<CosDictionary>(reader.Resolve(reader.Catalog.Get(CosName.Get("AcroForm"))!));
        var fields = Assert.IsType<CosArray>(reader.Resolve(acroForm.Get(CosName.Get("Fields"))!));
        Assert.NotEmpty(fields.Items);
    }

    [Fact]
    public void Rc4_KnownVector()
    {
        var cipher = Rc4.Transform("Key"u8, "Plaintext"u8);
        Assert.Equal(Convert.FromHexString("BBF316E8D940AF0AD3"), cipher);
        Assert.Equal("Plaintext"u8.ToArray(), Rc4.Transform("Key"u8, cipher));
    }

    [Fact]
    public void UnsupportedSecurityHandler_ThrowsFormatException()
    {
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(3, "<< /Filter /Adobe.PubSec /SubFilter /adbe.pkcs7.s5 /V 4 /R 4 >>")
            .Build(XrefStyle.Classic, "/Encrypt 3 0 R /ID [<00112233445566778899AABBCCDDEEFF><00112233445566778899AABBCCDDEEFF>]");
        var e = Assert.Throws<PdfFormatException>(() => PdfDocumentReader.Open(new MemoryStream(bytes)));
        Assert.Contains("security handler not supported: Adobe.PubSec", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChartaAes256Output_RoundTripsStrings(bool xrefStream)
    {
        // Charta's own R6 writer: the /Info /Title string and the content stream are AES-256 encrypted; the
        // xref stream (Stream mode) is not and must not be decrypted.
        var document = Document.Create(doc =>
        {
            doc.Metadata(m => m.Title("TopSecretTitle"));
            doc.Page(page => page.Content().Text("CAB"));
        });
        using var buffer = new MemoryStream();
        document.Generate(buffer, new PdfWriterOptions { XrefMode = xrefStream ? XrefMode.Stream : XrefMode.Classic }, OverflowBehavior.Clip,
            encryption: new PdfEncryption { UserPassword = "pw", OwnerPassword = "boss" });

        buffer.Position = 0;
        using var reader = PdfDocumentReader.Open(buffer, "pw");
        Assert.Equal(6, reader.Security!.Revision);
        var info = Assert.IsType<CosDictionary>(reader.Resolve(reader.Trailer.Get(CosName.Get("Info"))!));
        Assert.Equal("TopSecretTitle"u8.ToArray(), Assert.IsType<CosString>(info.Get(CosNames.Title)).Bytes);
        Assert.NotEmpty(FirstPageContent(reader));
        Assert.Empty(reader.Diagnostics);
    }

    [Fact]
    public void EncryptMetadataFalse_LeavesMetadataStreamPlaintext()
    {
        var handler = new StandardSecurityHandler("pw", null, PdfPermissions.Print);
        using var buffer = new MemoryStream();
        using (var writer = new PdfWriter(buffer, new PdfWriterOptions { XrefMode = XrefMode.Classic, CompressStreams = false }))
        {
            writer.Encryptor = handler;
            var catalogRef = writer.Allocate();
            var pagesRef = writer.Allocate();
            var metadataRef = writer.Allocate();
            var dataRef = writer.Allocate();
            var encryptRef = writer.Allocate();
            writer.WriteHeader();
            writer.WriteObject(catalogRef, new CosDictionary
            {
                [CosNames.Type] = CosName.Get("Catalog"),
                [CosName.Get("Pages")] = pagesRef,
                [CosName.Get("Metadata")] = metadataRef,
                [CosName.Get("Data")] = dataRef,
            });
            writer.WriteObject(pagesRef, new CosDictionary
            {
                [CosNames.Type] = CosName.Get("Pages"),
                [CosName.Get("Kids")] = new CosArray(),
                [CosName.Get("Count")] = new CosInteger(0),
            });
            var metadata = new CosStream("<x:xmpmeta/>"u8.ToArray()) { Encrypt = false, AllowCompression = false };
            metadata.Dictionary[CosNames.Type] = CosName.Get("Metadata");
            metadata.Dictionary[CosName.Get("Subtype")] = CosName.Get("XML");
            writer.WriteObject(metadataRef, metadata);
            writer.WriteObject(dataRef, new CosStream("secret data"u8.ToArray()) { AllowCompression = false });
            var encrypt = handler.BuildDictionary();
            encrypt[CosName.Get("EncryptMetadata")] = CosBoolean.False;
            writer.WriteObject(encryptRef, encrypt);
            writer.WriteTrailer(catalogRef, null, encryptRef);
        }

        Assert.Contains("<x:xmpmeta/>", Encoding.Latin1.GetString(buffer.ToArray()), StringComparison.Ordinal);
        Assert.DoesNotContain("secret data", Encoding.Latin1.GetString(buffer.ToArray()), StringComparison.Ordinal);
        buffer.Position = 0;
        using var reader = PdfDocumentReader.Open(buffer, "pw");
        var metadataStream = Assert.IsType<CosStream>(reader.Resolve(reader.Catalog.Get(CosName.Get("Metadata"))!));
        Assert.Equal("<x:xmpmeta/>"u8.ToArray(), metadataStream.Data);
        var dataStream = Assert.IsType<CosStream>(reader.Resolve(reader.Catalog.Get(CosName.Get("Data"))!));
        Assert.Equal("secret data"u8.ToArray(), dataStream.Data);
    }

    [Fact]
    public void ObjectStream_IsDecryptedAsAWhole_NotPerObject()
    {
        // Borrow a genuine RC4-128 handler; RC4 keeps the length, so the object stream can be encrypted in place.
        var (encryptBody, id) = BorrowSecurity("enc-rc4-128.pdf");
        StandardDecryptor security;
        using (var fixture = OpenFile(DataPath("enc-rc4-128.pdf"), "user"))
        {
            security = fixture.Security!;
        }

        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(4, "<< /Marker /Four /Text (packed plaintext) >>")
            .AddObject(9, encryptBody, gen: 1)
            .Build(XrefStyle.ObjectStreams, $"/Encrypt 9 1 R /ID {id}");

        // The object stream is the object after the highest added one: number 10.
        var text = Encoding.Latin1.GetString(bytes);
        var header = text.IndexOf("10 0 obj", StringComparison.Ordinal);
        var length = int.Parse(Regex.Match(text[header..], @"/Length (\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        var start = text.IndexOf("stream\n", header, StringComparison.Ordinal) + "stream\n".Length;
        security.EncryptData(bytes.AsSpan(start, length), 10, 0, isStream: true).CopyTo(bytes.AsSpan(start));

        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), "user");
        var four = Assert.IsType<CosDictionary>(reader.Resolve(new CosReference(4)));
        Assert.Equal("Four", Assert.IsType<CosName>(four.Get(CosName.Get("Marker"))).Value);
        Assert.Equal("packed plaintext"u8.ToArray(), Assert.IsType<CosString>(four.Get(CosName.Get("Text"))).Bytes);
        Assert.Empty(reader.Diagnostics);
    }

    [Fact]
    public void BadAesCiphertext_SkipsOnlyThatObject()
    {
        // Under a genuine AES-128 handler, a 5-byte string cannot be AES ciphertext: that object is skipped.
        var (encryptBody, id) = BorrowSecurity("enc-aes-128.pdf");
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(4, "<< /Bad (short) >>")
            .AddObject(5, "<< /Marker /Five >>")
            .AddObject(9, encryptBody, gen: 1)
            .Build(XrefStyle.Classic, $"/Encrypt 9 1 R /ID {id}");

        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), "user");
        Assert.Same(CosNull.Instance, reader.Resolve(new CosReference(4)));
        Assert.IsType<CosDictionary>(reader.Resolve(new CosReference(5)));
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.BrokenObjectSkipped);
    }

    [Fact]
    public void SignatureContents_IsNotDecrypted()
    {
        var (encryptBody, id) = BorrowSecurity("enc-aes-128.pdf");
        var bytes = new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(4, "<< /Type /Sig /Filter /Adobe.PPKLite /Contents <3082ABCD> /ByteRange [0 10 20 30] >>")
            .AddObject(9, encryptBody, gen: 1)
            .Build(XrefStyle.Classic, $"/Encrypt 9 1 R /ID {id}");

        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), "user");
        var signature = Assert.IsType<CosDictionary>(reader.Resolve(new CosReference(4)));
        Assert.Equal(Convert.FromHexString("3082ABCD"), Assert.IsType<CosString>(signature.Get(CosName.Get("Contents"))).Bytes);
        Assert.Empty(reader.Diagnostics);
    }

    [Fact]
    public void Aes_BadPadding_ThrowsFormatException()
    {
        using var fixture = OpenFile(DataPath("enc-aes-128.pdf"), "user");
        var security = fixture.Security!;
        // 16 zero bytes encrypt to IV + two blocks (the second is pure padding). Dropping the padding block
        // leaves a final plaintext byte of 0x00, which is not valid PKCS#7 padding.
        var valid = security.EncryptData(new byte[16], 7, 0, isStream: true);
        Assert.Equal(new byte[16], security.DecryptData(valid, 7, 0, isStream: true));
        Assert.Throws<PdfFormatException>(() => security.DecryptData(valid.AsSpan(0, 32), 7, 0, isStream: true));
        Assert.Throws<PdfFormatException>(() => security.DecryptData(new byte[20], 7, 0, isStream: false));
    }

    [Theory]
    [InlineData("enc-rc4-40.pdf")]
    [InlineData("enc-rc4-128.pdf")]
    [InlineData("enc-aes-128.pdf")]
    [InlineData("enc-aes-256-r6.pdf")]
    public void EncryptData_RoundTripsThroughDecryptData(string file)
    {
        using var reader = OpenFile(DataPath(file), "owner");
        var security = reader.Security!;
        var plain = "Re-encrypted with the input's handler"u8.ToArray();
        foreach (var isStream in new[] { false, true })
        {
            var cipher = security.EncryptData(plain, 12, 0, isStream);
            Assert.NotEqual(plain, cipher);
            Assert.Equal(plain, security.DecryptData(cipher, 12, 0, isStream));
        }
    }

    [Theory]
    [InlineData("RC4CF")]
    [InlineData("Identity")]
    public void MixedStmFStrF_RoundTripsStringAndStream(string strF)
    {
        // A genuine V4/R4 handler (pypdf AES-128) with a second crypt filter added: streams stay AESV2 (/StdCF)
        // while strings use /StrF. Authentication (Algorithm 2) does not depend on the crypt filters, and the
        // AESV2 stream filter keeps the 128-bit key, so the borrowed /O and /U still match.
        var (encryptBody, id) = BorrowSecurity("enc-aes-128.pdf");
        encryptBody = encryptBody
            .Replace("/CF <<", "/CF << /RC4CF << /CFM /V2 /Length 16 >>", StringComparison.Ordinal)
            .Replace("/StrF /StdCF", $"/StrF /{strF}", StringComparison.Ordinal);
        TestPdfBuilder Base() => new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [] /Count 0 >>")
            .AddObject(9, encryptBody, gen: 1);
        var trailer = $"/Encrypt 9 1 R /ID {id}";

        StandardDecryptor security;
        using (var probe = PdfDocumentReader.Open(new MemoryStream(Base().Build(XrefStyle.Classic, trailer)), "user"))
        {
            security = probe.Security!;
        }

        var text = "mixed string"u8.ToArray();
        var data = "mixed stream data"u8.ToArray();
        var stringCipher = security.EncryptData(text, 4, 0, isStream: false);
        var streamCipher = security.EncryptData(data, 5, 0, isStream: true);

        // Different methods: AES adds an IV and padding; RC4 keeps the length; Identity is the plaintext.
        Assert.Equal(16 + 32, streamCipher.Length);
        Assert.Equal(text.Length, stringCipher.Length);
        Assert.Equal(strF == "Identity", stringCipher.AsSpan().SequenceEqual(text));

        var bytes = Base()
            .AddObject(4, $"<< /S <{Convert.ToHexString(stringCipher)}> >>")
            .AddObject(5, $"<< /Length {streamCipher.Length} >>\nstream\n{Encoding.Latin1.GetString(streamCipher)}\nendstream")
            .Build(XrefStyle.Classic, trailer);
        using var reader = PdfDocumentReader.Open(new MemoryStream(bytes), "user");
        var four = Assert.IsType<CosDictionary>(reader.Resolve(new CosReference(4)));
        Assert.Equal(text, Assert.IsType<CosString>(four.Get(CosName.Get("S"))).Bytes);
        Assert.Equal(data, Assert.IsType<CosStream>(reader.Resolve(new CosReference(5))).Data);
        Assert.Empty(reader.Diagnostics);
    }

    [Fact]
    public void UnencryptedFile_HasNoSecurity()
    {
        using var reader = OpenFile(Path.Combine(AppContext.BaseDirectory, "Golden", "hello-classic.pdf"), "ignored");
        Assert.Null(reader.Security);
        Assert.NotEmpty(reader.FileId0);
    }
}
