using System.Text;
using Charta.Cos;
using Charta.Fonts;

namespace Charta.PDFFiller.Model;

/// <summary>Decoding and encoding of PDF text strings (ISO 32000-2 §7.9.2.2).</summary>
internal static class PdfText
{
    /// <summary>
    /// Decodes a text string: UTF-16BE after the FE FF byte-order mark, UTF-8 after the EF BB BF mark (PDF 2.0), and
    /// otherwise PDFDocEncoding (Annex D). A byte that PDFDocEncoding leaves undefined is read as the Latin-1 character
    /// of the same value.
    /// </summary>
    internal static string Decode(CosString value) => Decode(value.Bytes);

    /// <summary>
    /// Encodes a text string: the bytes are PDFDocEncoding when every character has a code there, otherwise UTF-16BE
    /// after the FE FF byte-order mark.
    /// </summary>
    internal static CosString Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (SimpleEncodings.PdfDoc.TryEncode(text, out var pdfDoc))
        {
            return new CosString(pdfDoc);
        }

        var bytes = new byte[2 + Encoding.BigEndianUnicode.GetByteCount(text)];
        bytes[0] = 0xFE;
        bytes[1] = 0xFF;
        Encoding.BigEndianUnicode.GetBytes(text, bytes.AsSpan(2));
        return new CosString(bytes);
    }

    /// <summary>Decodes the bytes of a text string; see <see cref="Decode(CosString)"/>.</summary>
    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes[3..]);
        }

        return SimpleEncodings.PdfDoc.Decode(bytes);
    }
}
