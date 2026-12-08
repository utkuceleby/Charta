using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;
using System.Text.RegularExpressions;

namespace Charta.PDFFiller.Tests.Signing;

/// <summary>What <see cref="SignatureVerifier.Verify"/> found for one signature; each stage is reported on its own.</summary>
/// <param name="CoversWholeRevision">The /ByteRange is <c>[0 a b c]</c>, its gap is exactly the /Contents hex string, and <c>b + c</c> is the end of the revision that holds the signature.</param>
/// <param name="GapIsContents">The bytes <c>[a, b)</c> of the file are exactly a hex string (angle brackets included) that follows the /Contents key.</param>
/// <param name="CryptoValid">The CMS found at the /Contents nearest the /ByteRange verifies (signature only, no chain) over the ranges as detached content. Independent of <paramref name="GapIsContents"/>: the ranges are clamped to the file and applied to whatever bytes are there.</param>
/// <param name="RevisionEnd">The end of that revision: just after its <c>%%EOF</c> and the end-of-line that follows it; -1 when the file has none after the signature.</param>
/// <param name="CryptoFailure">Null when <paramref name="CryptoValid"/>; otherwise the stage that failed: <c>contents</c> (no /Contents hex string found), <c>decode</c> (not a CMS) or <c>signature</c> (the CMS decoded but the signature or digest does not verify).</param>
internal readonly record struct VerifyResult(bool CoversWholeRevision, bool GapIsContents, bool CryptoValid, long RevisionEnd, string? CryptoFailure);

/// <summary>
/// Test-only check of a PDF signature (ISO 32000-2 §12.8.1, Table 255): reads the n-th /ByteRange of the file, requires
/// the gap between the two ranges to be exactly the /Contents hex string (angle brackets included), and verifies the
/// BER/DER CMS SignedData of /Contents with <see cref="SignedCms"/> over the concatenated ranges.
/// <para>
/// Signatures are found by a raw scan for <c>/ByteRange [0 a b c]</c> in file order. That is sound for real signatures,
/// whose dictionaries are never in an object stream (the signed bytes must be literal) and are never encrypted
/// (§7.6.2). A dummy signature with <c>[0 0 0 0]</c> also counts as an index.
/// </para>
/// <para>
/// Only the signature is verified (<c>verifySignatureOnly</c>), not the certificate chain: the Adobe root is not trusted
/// locally and the fixture certificate is self-signed.
/// </para>
/// </summary>
internal static class SignatureVerifier
{
    private static readonly Regex ContentsPattern = new(@"/Contents\s*<([0-9A-Fa-f]*)>", RegexOptions.CultureInvariant);

    private static readonly Regex ByteRangePattern = new(@"/ByteRange\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]", RegexOptions.CultureInvariant);

    /// <summary>Verifies the <paramref name="signatureIndex"/>-th signature (0-based, in file order).</summary>
    public static VerifyResult Verify(byte[] pdf, int signatureIndex)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var matches = ByteRangePattern.Matches(text);
        if (signatureIndex < 0 || signatureIndex >= matches.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(signatureIndex), $"The file has {matches.Count.ToString(CultureInfo.InvariantCulture)} /ByteRange entries.");
        }

        var m = matches[signatureIndex];
        var offset = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var a = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        var b = long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        var c = long.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);

        var revisionEnd = RevisionEndAfter(text, b);
        var inFile = offset == 0 && a <= b && b + c <= pdf.Length;
        var gapIsContents = inFile && GapIsContentsHexString(text, a, b);
        var covers = gapIsContents && b + c == revisionEnd;
        var failure = CryptoCheck(pdf, text, m.Index, offset, a, b, c);
        return new VerifyResult(covers, gapIsContents, failure is null, revisionEnd, failure);
    }

    /// <summary>The end of the revision that holds offset <paramref name="position"/>: after the first <c>%%EOF</c> at or beyond it, plus its end-of-line.</summary>
    private static long RevisionEndAfter(string text, long position)
    {
        if (position > text.Length)
        {
            return -1;
        }

        var eof = text.IndexOf("%%EOF", (int)position, StringComparison.Ordinal);
        if (eof < 0)
        {
            return -1;
        }

        var end = eof + "%%EOF".Length;
        if (end < text.Length && text[end] == '\r')
        {
            end++;
        }

        if (end < text.Length && text[end] == '\n')
        {
            end++;
        }

        return end;
    }

    /// <summary>True when bytes [a, b) are <c>&lt;hex digits&gt;</c> and the token before them is the /Contents key.</summary>
    private static bool GapIsContentsHexString(string text, long a, long b)
    {
        if (b - a < 2 || text[(int)a] != '<' || text[(int)(b - 1)] != '>')
        {
            return false;
        }

        for (var i = (int)a + 1; i < b - 1; i++)
        {
            if (!Uri.IsHexDigit(text[i]))
            {
                return false;
            }
        }

        var from = (int)Math.Max(0, a - 32);
        return Regex.IsMatch(text[from..(int)a], @"/Contents\s*$", RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// The CMS check. The /Contents hex string is the one nearest the /ByteRange (so a file that moved the dictionary,
    /// such as a full rewrite, is still checked), and the ranges are clamped to the file, so the check runs and fails on
    /// the signature itself rather than on a layout problem. Returns null when it verifies, else the failed stage.
    /// </summary>
    private static string? CryptoCheck(byte[] pdf, string text, int byteRangeAt, long offset, long a, long b, long c)
    {
        var nearest = NearestContents(text, byteRangeAt);
        if (nearest is null || nearest.Groups[1].Length % 2 != 0)
        {
            return "contents";
        }

        var first = ClampedRange(pdf, offset, a);
        var second = ClampedRange(pdf, b, c);
        var covered = new byte[first.Length + second.Length];
        first.CopyTo(covered);
        second.CopyTo(covered.AsSpan(first.Length));

        SignedCms cms;
        try
        {
            cms = new SignedCms(new ContentInfo(covered), detached: true);
            cms.Decode(TrimToEncodedValue(Convert.FromHexString(nearest.Groups[1].Value)));
        }
        catch (CryptographicException)
        {
            return "decode";
        }

        try
        {
            cms.CheckSignature(verifySignatureOnly: true);
            return cms.SignerInfos.Count > 0 ? null : "signature";
        }
        catch (CryptographicException)
        {
            return "signature";
        }
    }

    private static Match? NearestContents(string text, int byteRangeAt)
    {
        Match? nearest = null;
        foreach (Match hex in ContentsPattern.Matches(text))
        {
            if (nearest is null || Math.Abs(hex.Index - byteRangeAt) < Math.Abs(nearest.Index - byteRangeAt))
            {
                nearest = hex;
            }
        }

        return nearest;
    }

    /// <summary>The raw /Contents bytes (CMS plus zero padding) of the <paramref name="signatureIndex"/>-th /ByteRange, or null when the file has none or no hex string.</summary>
    public static byte[]? ContentsOf(byte[] pdf, int signatureIndex)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var matches = ByteRangePattern.Matches(text);
        if (signatureIndex < 0 || signatureIndex >= matches.Count)
        {
            return null;
        }

        var nearest = NearestContents(text, matches[signatureIndex].Index);
        return nearest is null || nearest.Groups[1].Length % 2 != 0 ? null : TrimToEncodedValue(Convert.FromHexString(nearest.Groups[1].Value));
    }

    private static ReadOnlySpan<byte> ClampedRange(byte[] pdf, long start, long count)
    {
        var from = (int)Math.Min(start, pdf.Length);
        var take = (int)Math.Min(count, pdf.Length - from);
        return take <= 0 ? default : pdf.AsSpan(from, take);
    }

    /// <summary>Cuts the zero padding that follows the CMS in /Contents (§12.8.1); falls back to trimming trailing zero bytes.</summary>
    private static byte[] TrimToEncodedValue(byte[] contents)
    {
        try
        {
            AsnDecoder.ReadEncodedValue(contents, AsnEncodingRules.BER, out _, out _, out var consumed);
            return contents[..consumed];
        }
        catch (AsnContentException)
        {
            var end = contents.Length;
            while (end > 0 && contents[end - 1] == 0)
            {
                end--;
            }

            return contents[..end];
        }
    }
}
