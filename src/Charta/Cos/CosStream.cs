using System.IO.Compression;

namespace Charta.Cos;

/// <summary>A PDF stream object (ISO 32000-2 §7.3.8): a dictionary plus raw data.</summary>
internal sealed class CosStream(byte[] data) : CosValue
{
    public CosDictionary Dictionary { get; } = new();

    public byte[] Data { get; } = data;

    /// <summary>Set to false for structures that must stay readable regardless of writer options (e.g. during debugging).</summary>
    public bool AllowCompression { get; init; } = true;

    /// <summary>Whether this stream is encrypted when the document is encrypted. False for the cross-reference stream.</summary>
    public bool Encrypt { get; init; } = true;

    /// <summary>
    /// True when <see cref="Data"/> is already filter-encoded (its /Filter entry is preset) and plaintext
    /// with respect to encryption: the writer neither compresses it nor touches /Filter.
    /// </summary>
    public bool PreEncoded { get; init; }

    public override void Write(PdfWriter writer)
    {
        var payload = Data;
        if (!PreEncoded && AllowCompression && writer.Options.CompressStreams)
        {
            payload = Compress(Data);
            Dictionary[CosNames.Filter] = CosNames.FlateDecode;
        }

        // Encryption is applied after filters, so the crypt filter wraps the compressed bytes.
        if (writer.Encryptor is { } encryptor && Encrypt)
        {
            payload = encryptor.EncryptData(payload, writer.CurrentObject.Number, writer.CurrentObject.Generation, isStream: true);
        }

        Dictionary[CosNames.Length] = new CosInteger(payload.Length);
        Dictionary.Write(writer);
        writer.WriteAscii("\nstream\n");
        writer.WriteRaw(payload);
        writer.WriteAscii("\nendstream");
    }

    private static byte[] Compress(byte[] data)
    {
        using var buffer = new MemoryStream();
        using (var zlib = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return buffer.ToArray();
    }
}
