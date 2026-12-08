using System.Globalization;

namespace Charta.Reading;

/// <summary>
/// Resource limits for reading one untrusted document: the total number of bytes produced by stream filters
/// (ISO 32000-2 §7.4), the total number of cross-reference entries declared by its sections (§7.5.4, §7.5.8), and the
/// decoded object-stream data (§7.5.7) and the decoded stream data kept in memory at once. A limit that is exceeded throws
/// <see cref="PdfFormatException"/>, so a decompression bomb or an absurd /Size fails like any other malformed input.
/// </summary>
internal sealed class ReadBudget
{
    /// <summary>
    /// The largest object number (the implementation limit of ISO 32000-1 Annex C, Table C.1, which every common
    /// reader keeps); also the cap on cross-reference entries.
    /// </summary>
    public const int MaxObjectNumber = 8_388_607;

    /// <summary>The smallest decoded-bytes allowance, however small the file.</summary>
    public const long MinDecodedBytes = 64L * 1024 * 1024;

    /// <summary>The decoded-bytes allowance never exceeds this, however large the file.</summary>
    public const long DecodedBytesCeiling = 1024L * 1024 * 1024;

    /// <summary>The allowance grows with the file: this many decoded bytes per input byte.</summary>
    public const int DecodedBytesPerInputByte = 32;

    /// <summary>Default cap on decoded object-stream data cached at once.</summary>
    public const long DefaultRetainedObjectStreamBytes = 64L * 1024 * 1024;

    /// <summary>Default cap on decoded stream data (<see cref="PdfDocumentReader.DecodeStream"/>) cached at once.</summary>
    public const long DefaultCachedDecodedBytes = 64L * 1024 * 1024;

    /// <summary>
    /// The default budget for a file of <paramref name="fileLength"/> bytes: max(64 MB, 32 × length) decoded bytes, at
    /// most 1 GB; <see cref="MaxObjectNumber"/> cross-reference entries; 64 MB of cached object-stream data;
    /// 64 MB of cached decoded stream data.
    /// </summary>
    public ReadBudget(long fileLength)
        : this(
            Math.Clamp(Math.Max(0, fileLength) * DecodedBytesPerInputByte, MinDecodedBytes, DecodedBytesCeiling),
            MaxObjectNumber,
            DefaultRetainedObjectStreamBytes)
    {
    }

    public ReadBudget(
        long maxDecodedBytes, long maxXrefEntries, long maxRetainedObjectStreamBytes,
        long maxCachedDecodedBytes = DefaultCachedDecodedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDecodedBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxXrefEntries);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetainedObjectStreamBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCachedDecodedBytes);
        MaxDecodedBytes = maxDecodedBytes;
        MaxXrefEntries = maxXrefEntries;
        MaxRetainedObjectStreamBytes = maxRetainedObjectStreamBytes;
        MaxCachedDecodedBytes = maxCachedDecodedBytes;
    }

    /// <summary>Total bytes all stream filters together may produce for the document.</summary>
    public long MaxDecodedBytes { get; }

    /// <summary>Bytes produced by stream filters so far.</summary>
    public long DecodedBytes { get; private set; }

    /// <summary>What filters may still produce before <see cref="ChargeDecoded"/> throws.</summary>
    public long RemainingDecodedBytes => Math.Max(0, MaxDecodedBytes - DecodedBytes);

    /// <summary>Total cross-reference entries all sections together may declare.</summary>
    public long MaxXrefEntries { get; }

    /// <summary>Cross-reference entries declared so far.</summary>
    public long XrefEntries { get; private set; }

    /// <summary>Decoded object-stream data the reader may keep cached at once; older streams are evicted beyond it.</summary>
    public long MaxRetainedObjectStreamBytes { get; }

    /// <summary>
    /// Decoded stream data the reader may keep cached at once, so decoding one stream again is not charged again;
    /// the least recently used output is evicted beyond it, and one output larger than the cap is not cached.
    /// </summary>
    public long MaxCachedDecodedBytes { get; }

    /// <summary>Records <paramref name="bytes"/> of filter output; throws when the total passes <see cref="MaxDecodedBytes"/>.</summary>
    public void ChargeDecoded(long bytes)
    {
        DecodedBytes += Math.Max(0, bytes);
        if (DecodedBytes > MaxDecodedBytes)
        {
            throw new PdfFormatException(
                string.Create(CultureInfo.InvariantCulture, $"Decoded stream data exceeds the document's {MaxDecodedBytes} byte budget"), 0);
        }
    }

    /// <summary>Records <paramref name="count"/> declared entries; throws when the total passes <see cref="MaxXrefEntries"/>.</summary>
    public void ChargeXrefEntries(long count)
    {
        XrefEntries += Math.Max(0, count);
        if (XrefEntries > MaxXrefEntries)
        {
            throw new PdfFormatException(
                string.Create(CultureInfo.InvariantCulture, $"Cross-reference data declares more than {MaxXrefEntries} entries"), 0);
        }
    }
}
