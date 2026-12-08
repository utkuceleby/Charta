using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.Signing;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Fluent;

public class SignedOutputTests
{
    private const string Hostile = "https://e.x/?q=/Contents <AA> and /ByteRange [1 2 3 4]";

    static SignedOutputTests() => FontManager.RegisterFont(SyntheticFont.Build());

    /// <summary>Reserves a small placeholder and always returns the same four-byte container.</summary>
    private sealed class FixedSigner(int reserveBytes = 64) : IPdfSigner
    {
        public int ReserveBytes { get; } = reserveBytes;

        public byte[] SignContent(ReadOnlySpan<byte> content) => [0xDE, 0xAD, 0xBE, 0xEF];
    }

    /// <summary>Reserves 64 bytes on the first read of <see cref="ReserveBytes"/> and a different amount afterwards.</summary>
    private sealed class ChangingReserveSigner(int later) : IPdfSigner
    {
        public int Reads { get; private set; }

        public int ReserveBytes => Reads++ == 0 ? 64 : later;

        public byte[] SignContent(ReadOnlySpan<byte> content) => [0xDE, 0xAD, 0xBE, 0xEF];
    }

    private static Document LinkedDocument(bool withNavigation = false) => Document.Create(doc =>
    {
        if (withNavigation)
        {
            doc.Metadata(m => m.Title("Signed"));
        }

        doc.Page(page => page.Content().Column(col =>
        {
            if (withNavigation)
            {
                col.Item().Bookmark("Terms").Text("AB");
            }

            col.Item().Hyperlink(Hostile).Text("pay");
        }));
    });

    /// <summary>Checks the signature dictionary's own ByteRange and Contents and returns its Contents value.</summary>
    private static string AssertSignatureDictionaryPatched(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var sigStart = text.IndexOf("/Type /Sig", StringComparison.Ordinal);
        Assert.True(sigStart >= 0, "Signature dictionary not found");

        var match = new Regex(@"/ByteRange \[0 (\d+) (\d+) (\d+)\]").Match(text, sigStart);
        Assert.True(match.Success, "ByteRange not found");
        var a = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var b = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var c = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);

        Assert.Equal('<', (char)pdf[a]);
        Assert.Equal('>', (char)pdf[b - 1]);
        Assert.Equal(pdf.Length, b + c);

        var contentsKey = text.IndexOf("/Contents ", sigStart, StringComparison.Ordinal) + "/Contents ".Length;
        Assert.Equal(a, contentsKey);
        Assert.Contains("(" + Hostile + ")", text, StringComparison.Ordinal);
        return text[a..b];
    }

    [Fact]
    public void LinkTextResemblingPlaceholders_DoesNotCaptureTheSignature()
    {
        using var buffer = new MemoryStream();
        LinkedDocument().GenerateSignedPdf(buffer, new FixedSigner());

        var contentsValue = AssertSignatureDictionaryPatched(buffer.ToArray());

        Assert.StartsWith("<DEADBEEF", contentsValue, StringComparison.Ordinal);
    }

    [Fact]
    public void SignedPdfA_WithLinks_PatchesOnlyTheSignatureDictionary()
    {
        var request = new SigningRequest(new FixedSigner(), new SignatureInfo { Reason = "Approval" }, 64);
        using var buffer = new MemoryStream();
        LinkedDocument(withNavigation: true).Generate(
            buffer,
            new PdfWriterOptions { CompressStreams = true },
            OverflowBehavior.Clip,
            request,
            conformance: PdfConformance.PdfA2b);
        var pdf = buffer.ToArray();
        var unpatched = buffer.ToArray();

        PdfSignature.PatchSignature(pdf, request);

        var byteRange = request.ByteRange!;
        var contents = request.Contents!;
        for (var i = 0; i < pdf.Length; i++)
        {
            if (pdf[i] != unpatched[i])
            {
                var inByteRange = i >= byteRange.Offset && i < byteRange.Offset + byteRange.Text.Length;
                var inContents = i >= contents.Offset && i < contents.Offset + contents.Text.Length;
                Assert.True(inByteRange || inContents, $"Byte {i} changed outside the signature placeholders");
            }
        }

        var text = Encoding.Latin1.GetString(pdf);
        Assert.Contains("/OutputIntents [", text, StringComparison.Ordinal);
        Assert.Contains("/Type /Outlines", text, StringComparison.Ordinal);
        Assert.Contains("/Type /Metadata", text, StringComparison.Ordinal);
        Assert.Contains("/FlateDecode", text, StringComparison.Ordinal);
        var contentsValue = AssertSignatureDictionaryPatched(pdf);
        Assert.StartsWith("<DEADBEEF", contentsValue, StringComparison.Ordinal);
    }

    [Fact]
    public void ShiftedBuffer_IsRejectedInsteadOfPatched()
    {
        var request = new SigningRequest(new FixedSigner(), new SignatureInfo(), 64);
        using var buffer = new MemoryStream();
        LinkedDocument().Generate(buffer, new PdfWriterOptions(), OverflowBehavior.Clip, request);
        byte[] shifted = [(byte)' ', .. buffer.ToArray()];

        var error = Assert.Throws<InvalidOperationException>(() => PdfSignature.PatchSignature(shifted, request));

        Assert.Contains("recorded offsets", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public void ReserveBytes_IsReadOnce(int later)
    {
        var signer = new ChangingReserveSigner(later);
        using var buffer = new MemoryStream();
        LinkedDocument().GenerateSignedPdf(buffer, signer);

        var contentsValue = AssertSignatureDictionaryPatched(buffer.ToArray());

        Assert.Equal(1, signer.Reads);
        Assert.Equal((64 * 2) + 2, contentsValue.Length);
        Assert.StartsWith("<DEADBEEF", contentsValue, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1_048_577)]
    public void ReserveBytesOutsideRange_IsRejected(int n)
    {
        var doc = LinkedDocument();

        Assert.Throws<ArgumentOutOfRangeException>(() => doc.GenerateSignedPdf(Stream.Null, new FixedSigner(n)));
    }
}
