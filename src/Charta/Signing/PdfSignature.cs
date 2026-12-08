using System.Globalization;
using System.Text;
using Charta.Cos;

namespace Charta.Signing;

/// <summary>
/// A signing request threaded through generation. <paramref name="reserveBytes"/> is the signer's
/// <see cref="IPdfSigner.ReserveBytes"/>, read once and validated by the caller, so the placeholder size cannot
/// change between validation and writing.
/// </summary>
internal sealed class SigningRequest(IPdfSigner signer, SignatureInfo info, int reserveBytes)
{
    public IPdfSigner Signer { get; } = signer;

    public SignatureInfo Info { get; } = info;

    public int ReserveBytes { get; } = reserveBytes;

    /// <summary>The ByteRange placeholder, set when the signature dictionary is written.</summary>
    public CosPlaceholder? ByteRange { get; set; }

    /// <summary>The Contents placeholder, set when the signature dictionary is written.</summary>
    public CosPlaceholder? Contents { get; set; }
}

/// <summary>
/// Builds the PDF signature structures (an invisible signature field, its widget on the first page,
/// the AcroForm, and the signature value dictionary with ByteRange/Contents placeholders) and, after
/// the document is written to a seekable buffer, computes the byte range, invokes the signer, and
/// patches the placeholders in place at the offsets recorded while writing. This is the standard two-pass
/// approach — nothing is parsed or searched.
/// </summary>
internal static class PdfSignature
{
    /// <summary>The largest signature container a signer may reserve space for (1 MB).</summary>
    internal const int MaxReserveBytes = 1024 * 1024;

    private const string ByteRangePlaceholder = "[0 0000000000 0000000000 0000000000]";

    private const string PlaceholdersMissing = "The signature placeholders were not found at their recorded offsets.";

    /// <summary>
    /// Emits the signature value dictionary with placeholders, which are stored on <paramref name="request"/> so
    /// their offsets can be found again. Returns its reference.
    /// </summary>
    public static CosReference WriteSignatureValue(PdfWriter writer, SigningRequest request)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(request.ReserveBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.ReserveBytes, MaxReserveBytes);
        var contentsHexLength = request.ReserveBytes * 2;
        request.ByteRange = new CosPlaceholder(ByteRangePlaceholder);
        request.Contents = new CosPlaceholder("<" + new string('0', contentsHexLength) + ">");

        var sig = new CosDictionary
        {
            [CosNames.Type] = CosNames.Sig,
            [CosNames.Filter] = CosNames.AdobePpkLite,
            [CosNames.SubFilter] = CosNames.EtsiCadesDetached,
            [CosNames.ByteRange] = request.ByteRange,
            [CosNames.Contents] = request.Contents,
        };

        var info = request.Info;
        if (info.Reason is { } reason)
        {
            sig[CosNames.Reason] = CosString.FromText(reason);
        }

        if (info.Location is { } location)
        {
            sig[CosNames.Location] = CosString.FromText(location);
        }

        if (info.ContactInfo is { } contact)
        {
            sig[CosNames.ContactInfo] = CosString.FromText(contact);
        }

        if (info.Name is { } name)
        {
            sig[CosNames.Name] = CosString.FromText(name);
        }

        if (info.SigningTime is { } time)
        {
            sig[CosNames.M] = CosString.FromAscii(FormatDate(time));
        }

        var sigRef = writer.Allocate();
        writer.WriteObject(sigRef, sig);
        return sigRef;
    }

    /// <summary>The signature field, merged with its widget annotation on the first page.</summary>
    public static CosDictionary BuildSignatureField(CosReference sigValueRef, CosReference pageRef)
    {
        return new CosDictionary
        {
            [CosNames.Type] = CosNames.Annot,
            [CosNames.Subtype] = CosNames.Widget,
            [CosNames.FT] = CosNames.Sig,
            [CosNames.T] = CosString.FromText("Signature1"),
            [CosNames.V] = sigValueRef,
            [CosNames.P] = pageRef,
            [CosNames.Rect] = CosArray.OfReals(0, 0, 0, 0), // invisible
            [CosNames.F] = new CosInteger(132),             // Print + Locked; no appearance needed
        };
    }

    /// <summary>The AcroForm dictionary referencing the signature field.</summary>
    public static CosDictionary BuildAcroForm(CosReference fieldRef) => new()
    {
        [CosNames.Fields] = new CosArray(fieldRef),
        [CosNames.SigFlags] = new CosInteger(3), // SignaturesExist | AppendOnly
    };

    /// <summary>
    /// Patches the ByteRange and Contents placeholders in a fully written document buffer, at the offsets
    /// recorded on <paramref name="request"/>: computes the byte range around the Contents hole, signs it,
    /// and writes the DER container as hex.
    /// </summary>
    public static void PatchSignature(byte[] pdf, SigningRequest request)
    {
        if (request.ByteRange is not { } byteRange || request.Contents is not { } contents
            || !IsAtOffset(pdf, byteRange) || !IsAtOffset(pdf, contents))
        {
            throw new InvalidOperationException(PlaceholdersMissing);
        }

        var contentsStart = (int)contents.Offset;                     // points at '<'
        var contentsEnd = contentsStart + contents.Text.Length - 1;    // points at '>'

        // ByteRange covers everything except the Contents value (including its < > delimiters).
        var range1Length = contentsStart;
        var range2Offset = contentsEnd + 1;
        var range2Length = pdf.Length - range2Offset;

        PatchByteRange(pdf, (int)byteRange.Offset, range1Length, range2Offset, range2Length);

        // The signed content is the two ranges concatenated.
        var content = new byte[range1Length + range2Length];
        Array.Copy(pdf, 0, content, 0, range1Length);
        Array.Copy(pdf, range2Offset, content, range1Length, range2Length);

        var container = request.Signer.SignContent(content);
        var hex = Convert.ToHexString(container);
        var capacity = contentsEnd - contentsStart - 1; // characters between < and >
        if (hex.Length > capacity)
        {
            throw new InvalidOperationException(
                $"The signature container ({hex.Length / 2} bytes) exceeds the reserved space ({capacity / 2} bytes). Increase IPdfSigner.ReserveBytes.");
        }

        // Write hex then zero-fill the remainder of the placeholder.
        var hexBytes = Encoding.ASCII.GetBytes(hex);
        Array.Copy(hexBytes, 0, pdf, contentsStart + 1, hexBytes.Length);
        for (var i = contentsStart + 1 + hexBytes.Length; i < contentsEnd; i++)
        {
            pdf[i] = (byte)'0';
        }
    }

    private static void PatchByteRange(byte[] pdf, int offset, int length1, int offset2, int length2)
    {
        var patched = string.Create(CultureInfo.InvariantCulture, $"[0 {length1:D10} {offset2:D10} {length2:D10}]");
        var bytes = Encoding.ASCII.GetBytes(patched);
        Array.Copy(bytes, 0, pdf, offset, bytes.Length);
    }

    /// <summary>Whether the placeholder's text is still at its recorded offset in <paramref name="pdf"/>.</summary>
    private static bool IsAtOffset(byte[] pdf, CosPlaceholder placeholder)
    {
        var offset = placeholder.Offset;
        var bytes = placeholder.Bytes;
        if (offset < 0 || offset > pdf.Length - bytes.Length)
        {
            return false;
        }

        return pdf.AsSpan((int)offset, bytes.Length).SequenceEqual(bytes);
    }

    private static string FormatDate(DateTimeOffset date)
    {
        var offset = date.Offset;
        var sign = offset >= TimeSpan.Zero ? '+' : '-';
        return string.Create(
            CultureInfo.InvariantCulture,
            $"D:{date:yyyyMMddHHmmss}{sign}{Math.Abs(offset.Hours):00}'{Math.Abs(offset.Minutes):00}'");
    }
}
