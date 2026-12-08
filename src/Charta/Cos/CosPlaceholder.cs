using System.Text;

namespace Charta.Cos;

/// <summary>
/// Writes a fixed ASCII fragment verbatim and records the byte offset it was written at — used for
/// signature placeholders (the ByteRange array and the Contents hex string) whose bytes are patched in
/// place after the document is written.
/// </summary>
internal sealed class CosPlaceholder(string ascii) : CosValue
{
    private readonly byte[] _bytes = Encoding.ASCII.GetBytes(ascii);

    public string Text { get; } = ascii;

    /// <summary>The ASCII bytes of <see cref="Text"/>, as written.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>The offset of the first byte of <see cref="Text"/> in the output; -1 until written.</summary>
    public long Offset { get; private set; } = -1;

    public override void Write(PdfWriter writer)
    {
        Offset = writer.Position;
        writer.WriteRaw(_bytes);
    }
}
