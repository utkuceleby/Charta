namespace Charta.Encryption;

/// <summary>
/// The RC4 stream cipher used by the standard security handler for revisions 2 to 4 (ISO 32000-2 §7.6.3.2,
/// the "V2" crypt filter). Encryption and decryption are the same transform. Managed implementation; the BCL
/// has none.
/// </summary>
internal static class Rc4
{
    /// <summary>Encrypts or decrypts <paramref name="data"/> with <paramref name="key"/> (1 to 256 bytes).</summary>
    public static byte[] Transform(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        if (key.IsEmpty || key.Length > 256)
        {
            throw new ArgumentException("RC4 key must be 1 to 256 bytes.", nameof(key));
        }

        // Key-scheduling algorithm.
        Span<byte> s = stackalloc byte[256];
        for (var i = 0; i < 256; i++)
        {
            s[i] = (byte)i;
        }

        var j = 0;
        for (var i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }

        // Pseudo-random generation, XOR-ed with the input.
        var result = new byte[data.Length];
        int x = 0, y = 0;
        for (var k = 0; k < data.Length; k++)
        {
            x = (x + 1) & 0xFF;
            y = (y + s[x]) & 0xFF;
            (s[x], s[y]) = (s[y], s[x]);
            result[k] = (byte)(data[k] ^ s[(s[x] + s[y]) & 0xFF]);
        }

        return result;
    }
}
