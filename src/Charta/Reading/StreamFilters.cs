using System.Globalization;
using System.IO.Compression;
using Charta.Cos;

namespace Charta.Reading;

/// <summary>
/// Decode-only implementation of the PDF stream filters (ISO 32000-2 §7.4) and the PNG/TIFF
/// predictors (§7.4.4.4). Malformed input throws only <see cref="PdfFormatException"/>; a truncated
/// Flate stream returns the bytes decoded so far.
/// </summary>
internal static class StreamFilters
{
    /// <summary>Upper bound on any decoded output; guards against decompression bombs.</summary>
    internal const int MaxOutputBytes = 256 * 1024 * 1024;

    /// <summary>Applies the stream's /Filter chain (with /DecodeParms) to its raw bytes.</summary>
    /// <remarks>
    /// The result may be <see cref="CosStream.Data"/> itself (no filter, empty data, or a /Crypt pass-through), so
    /// callers must not mutate the returned array; copy it first. With a <paramref name="budget"/>, every filter's
    /// output counts against the document's decoded-bytes allowance and no filter may produce more than what is left
    /// of it (nor more than <see cref="MaxOutputBytes"/>).
    /// </remarks>
    public static byte[] Decode(CosStream stream, Func<CosValue, CosValue> resolve, ReadBudget? budget = null)
    {
        var dict = stream.Dictionary;
        var filterValue = Lookup(dict, resolve, "Filter", "F");
        if (filterValue is null or CosNull)
        {
            return stream.Data;
        }

        var parmsValue = Lookup(dict, resolve, "DecodeParms", "DP");
        if (filterValue is CosName single)
        {
            return Stage(single.Value, stream.Data, ParmsAt(parmsValue, 0, resolve), resolve, budget);
        }

        if (filterValue is not CosArray filters)
        {
            throw new PdfFormatException("Stream /Filter is neither a name nor an array", 0);
        }

        var data = stream.Data;
        for (var i = 0; i < filters.Count; i++)
        {
            if (resolve(filters[i]) is not CosName name)
            {
                throw new PdfFormatException("Stream /Filter array entry is not a name", 0);
            }

            data = Stage(name.Value, data, ParmsAt(parmsValue, i, resolve), resolve, budget);
        }

        return data;
    }

    /// <summary>One filter of the chain, limited by (and charged to) the budget.</summary>
    private static byte[] Stage(
        string name, byte[] data, CosDictionary? parms, Func<CosValue, CosValue> resolve, ReadBudget? budget)
    {
        var limit = budget is null ? MaxOutputBytes : Math.Min(MaxOutputBytes, budget.RemainingDecodedBytes);
        var output = ApplyFilter(name, data, parms, resolve, limit);
        if (!ReferenceEquals(output, data))
        {
            budget?.ChargeDecoded(output.Length);
        }

        return output;
    }

    private static CosValue? Lookup(CosDictionary dict, Func<CosValue, CosValue> resolve, string key, string abbreviated)
    {
        var value = dict.Get(CosName.Get(key)) ?? dict.Get(CosName.Get(abbreviated));
        return value is null ? null : resolve(value);
    }

    private static CosDictionary? ParmsAt(CosValue? parms, int index, Func<CosValue, CosValue> resolve) => parms switch
    {
        CosDictionary d when index == 0 => d,
        CosArray a when index < a.Count => resolve(a[index]) as CosDictionary,
        _ => null,
    };

    private static byte[] ApplyFilter(
        string name, byte[] data, CosDictionary? parms, Func<CosValue, CosValue> resolve, long limit)
    {
        // Real files carry empty streams (/Length 0); every filter maps empty input to empty output.
        if (data.Length == 0)
        {
            return data;
        }

        switch (name)
        {
            case "FlateDecode":
            case "Fl":
                return Predict(Flate(data, limit), parms, resolve, limit);
            case "LZWDecode":
            case "LZW":
                return Predict(Lzw(data, IntParm(parms, resolve, "EarlyChange", 1) != 0, limit), parms, resolve, limit);
            case "ASCIIHexDecode":
            case "AHx":
                return AsciiHex(data, limit);
            case "ASCII85Decode":
            case "A85":
                return Ascii85(data, limit);
            case "RunLengthDecode":
            case "RL":
                return RunLength(data, limit);
            case "Crypt":
                return Crypt(data);
            case "DCTDecode":
            case "DCT":
            case "JPXDecode":
            case "CCITTFaxDecode":
            case "CCF":
            case "JBIG2Decode":
                throw new PdfFormatException($"image filter not decodable: /{name}", 0);
            default:
                throw new PdfFormatException($"Unknown stream filter /{name}", 0);
        }
    }

    /// <summary>
    /// The /Crypt filter (ISO 32000-2 §7.4.10) is a pass-through whatever its /Name: the reader applies the named
    /// crypt filter when the stream's object is loaded (see <c>StandardDecryptor.DecryptObject</c>), so the data
    /// reaching the decode chain is already plaintext.
    /// </summary>
    private static byte[] Crypt(byte[] data) => data;

    private static long IntParm(CosDictionary? parms, Func<CosValue, CosValue> resolve, string key, long fallback)
    {
        if (parms?.Get(CosName.Get(key)) is not { } raw)
        {
            return fallback;
        }

        return resolve(raw) switch
        {
            CosInteger i => i.Value,
            CosReal r => (long)r.Value,
            _ => fallback,
        };
    }

    private static PdfFormatException Bomb(long limit) =>
        new(string.Create(CultureInfo.InvariantCulture, $"Decoded stream exceeds the {limit} byte limit"), 0);

    /// <summary>Growable output buffer that refuses to grow past its limit (at most <see cref="MaxOutputBytes"/>).</summary>
    private sealed class Sink(long limit)
    {
        private byte[] _buffer = new byte[256];

        public int Length { get; private set; }

        public void Add(byte value)
        {
            if (Length == _buffer.Length)
            {
                Grow(Length + 1L);
            }

            _buffer[Length++] = value;
        }

        public void Add(ReadOnlySpan<byte> bytes)
        {
            var needed = Length + (long)bytes.Length;
            if (needed > _buffer.Length)
            {
                Grow(needed);
            }

            bytes.CopyTo(_buffer.AsSpan(Length));
            Length += bytes.Length;
        }

        /// <summary>The output; the buffer itself when it is exactly full, so the peak is not doubled by a copy.</summary>
        public byte[] ToArray() => Length == _buffer.Length ? _buffer : _buffer.AsSpan(0, Length).ToArray();

        private void Grow(long needed)
        {
            if (needed > limit)
            {
                throw Bomb(limit);
            }

            var size = (int)Math.Max(needed, Math.Min((long)_buffer.Length * 2, limit));
            Array.Resize(ref _buffer, size);
        }
    }

    // ---------- Flate (§7.4.4) ----------

    private static byte[] Flate(byte[] data, long limit)
    {
        var sink = new Sink(limit);
        var chunk = new byte[81920];
        try
        {
            using var input = new MemoryStream(data, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            int read;
            while ((read = zlib.Read(chunk, 0, chunk.Length)) > 0)
            {
                sink.Add(chunk.AsSpan(0, read));
            }
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        {
            // Corrupt or truncated tail: keep what was decoded so far. Nothing decoded means the
            // data was never Flate at all.
            if (sink.Length == 0)
            {
                throw new PdfFormatException("Invalid FlateDecode data", 0);
            }
        }

        return sink.ToArray();
    }

    // ---------- ASCIIHexDecode (§7.4.2) ----------

    private static byte[] AsciiHex(byte[] data, long limit)
    {
        var result = new Sink(limit);
        var high = -1;
        foreach (var b in data)
        {
            if (b == '>')
            {
                break;
            }

            if (IsWhite(b))
            {
                continue;
            }

            var digit = HexValue(b);
            if (digit < 0)
            {
                throw new PdfFormatException(string.Create(CultureInfo.InvariantCulture, $"Invalid ASCIIHexDecode digit 0x{b:X2}"), 0);
            }

            if (high < 0)
            {
                high = digit;
            }
            else
            {
                result.Add((byte)((high << 4) | digit));
                high = -1;
            }
        }

        if (high >= 0)
        {
            result.Add((byte)(high << 4));
        }

        return result.ToArray();
    }

    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1,
    };

    private static bool IsWhite(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    // ---------- ASCII85Decode (§7.4.3) ----------

    private static byte[] Ascii85(byte[] data, long limit)
    {
        var result = new Sink(limit);
        Span<byte> group = stackalloc byte[5];
        var count = 0;
        var i = data.Length >= 2 && data[0] == '<' && data[1] == '~' ? 2 : 0;

        for (; i < data.Length; i++)
        {
            var b = data[i];
            if (b == '~')
            {
                break;
            }

            if (IsWhite(b))
            {
                continue;
            }

            if (b == 'z')
            {
                if (count != 0)
                {
                    throw new PdfFormatException("ASCII85 'z' inside a group", 0);
                }

                result.Add(new byte[4]);
                continue;
            }

            if (b is < (byte)'!' or > (byte)'u')
            {
                throw new PdfFormatException(string.Create(CultureInfo.InvariantCulture, $"Invalid ASCII85 character 0x{b:X2}"), 0);
            }

            group[count++] = (byte)(b - '!');
            if (count == 5)
            {
                EmitGroup(result, group, 4);
                count = 0;
            }
        }

        if (count == 1)
        {
            throw new PdfFormatException("ASCII85 final group has a single character", 0);
        }

        if (count > 1)
        {
            for (var k = count; k < 5; k++)
            {
                group[k] = 84; // 'u' padding
            }

            EmitGroup(result, group, count - 1);
        }

        return result.ToArray();
    }

    private static void EmitGroup(Sink result, ReadOnlySpan<byte> group, int outputBytes)
    {
        long value = 0;
        for (var k = 0; k < 5; k++)
        {
            value = (value * 85) + group[k];
        }

        if (value > uint.MaxValue)
        {
            throw new PdfFormatException("ASCII85 group out of range", 0);
        }

        Span<byte> bytes =
        [
            (byte)(value >> 24),
            (byte)(value >> 16),
            (byte)(value >> 8),
            (byte)value,
        ];
        result.Add(bytes[..outputBytes]);
    }

    // ---------- RunLengthDecode (§7.4.5) ----------

    private static byte[] RunLength(byte[] data, long limit)
    {
        var result = new Sink(limit);
        var i = 0;
        while (i < data.Length)
        {
            int length = data[i++];
            if (length == 128)
            {
                break;
            }

            if (length < 128)
            {
                var n = Math.Min(length + 1, data.Length - i);
                result.Add(data.AsSpan(i, n));
                i += n;
            }
            else
            {
                if (i >= data.Length)
                {
                    break;
                }

                var value = data[i++];
                var run = new byte[257 - length];
                Array.Fill(run, value);
                result.Add(run);
            }
        }

        return result.ToArray();
    }

    // ---------- LZWDecode (§7.4.4.2) ----------

    private static byte[] Lzw(byte[] data, bool earlyChange, long limit)
    {
        const int Clear = 256;
        const int Eod = 257;
        var early = earlyChange ? 1 : 0;
        var prefix = new int[4096];
        var suffix = new byte[4096];
        var lengths = new int[4096];
        for (var c = 0; c < 256; c++)
        {
            suffix[c] = (byte)c;
            prefix[c] = -1;
            lengths[c] = 1;
        }

        var result = new Sink(limit);
        var next = 258;
        var width = 9;
        var previous = -1;
        var bitBuffer = 0;
        var bitCount = 0;
        var pos = 0;
        var scratch = new byte[4097];

        while (true)
        {
            while (bitCount < width && pos < data.Length)
            {
                bitBuffer = (bitBuffer << 8) | data[pos++];
                bitCount += 8;
            }

            if (bitCount < width)
            {
                break;
            }

            var code = (bitBuffer >> (bitCount - width)) & ((1 << width) - 1);
            bitCount -= width;
            bitBuffer &= (1 << bitCount) - 1;

            if (code == Eod)
            {
                break;
            }

            if (code == Clear)
            {
                next = 258;
                width = 9;
                previous = -1;
                continue;
            }

            int length;
            if (code < next)
            {
                length = lengths[code];
                var p = code;
                for (var k = length - 1; k >= 0; k--)
                {
                    scratch[k] = suffix[p];
                    p = prefix[p];
                }
            }
            else if (code == next && previous >= 0)
            {
                length = lengths[previous] + 1;
                var p = previous;
                for (var k = length - 2; k >= 0; k--)
                {
                    scratch[k] = suffix[p];
                    p = prefix[p];
                }

                scratch[length - 1] = scratch[0];
            }
            else
            {
                throw new PdfFormatException(string.Create(CultureInfo.InvariantCulture, $"LZW code {code} out of range"), 0);
            }

            result.Add(scratch.AsSpan(0, length));

            if (previous >= 0 && next < 4096)
            {
                prefix[next] = previous;
                suffix[next] = scratch[0];
                lengths[next] = lengths[previous] + 1;
                next++;
            }

            previous = code;
            var threshold = next + early;
            width = threshold >= 2048 ? 12 : threshold >= 1024 ? 11 : threshold >= 512 ? 10 : 9;
        }

        return result.ToArray();
    }

    // ---------- Predictors (§7.4.4.4) ----------

    private static byte[] Predict(byte[] data, CosDictionary? parms, Func<CosValue, CosValue> resolve, long limit)
    {
        var predictor = IntParm(parms, resolve, "Predictor", 1);
        if (predictor <= 1)
        {
            return data;
        }

        var colors = IntParm(parms, resolve, "Colors", 1);
        var bpc = IntParm(parms, resolve, "BitsPerComponent", 8);
        var columns = IntParm(parms, resolve, "Columns", 1);
        if (colors is < 1 or > 256 || columns < 1 || columns > int.MaxValue / 4096 || bpc is not (1 or 2 or 4 or 8 or 16))
        {
            throw new PdfFormatException("Invalid predictor parameters", 0);
        }

        var rowBytes = (int)(((colors * bpc * columns) + 7) / 8);
        if (predictor == 2)
        {
            return TiffPredict(data, (int)colors, (int)bpc, (int)columns, rowBytes);
        }

        if (predictor is >= 10 and <= 15)
        {
            return PngPredict(data, rowBytes, (int)Math.Max(1, colors * bpc / 8), limit);
        }

        throw new PdfFormatException(string.Create(CultureInfo.InvariantCulture, $"Unsupported /Predictor {predictor}"), 0);
    }

    private static byte[] PngPredict(byte[] data, int rowBytes, int bpp, long limit)
    {
        var stride = rowBytes + 1;
        var rows = (data.Length + stride - 1) / stride;
        var total = (long)rows * rowBytes;
        if (total > limit)
        {
            throw Bomb(limit);
        }

        var output = new byte[total];
        var written = 0;
        for (var r = 0; r < rows; r++)
        {
            var src = r * stride;
            var tag = data[src];
            if (tag > 4)
            {
                throw new PdfFormatException(string.Create(CultureInfo.InvariantCulture, $"Invalid PNG predictor row tag {tag}"), 0);
            }

            var available = Math.Min(rowBytes, data.Length - src - 1); // last row may be short
            var dst = r * rowBytes;
            var prior = r > 0 ? dst - rowBytes : -1;
            for (var x = 0; x < available; x++)
            {
                var raw = data[src + 1 + x];
                var left = x >= bpp ? output[dst + x - bpp] : 0;
                var up = prior >= 0 ? output[prior + x] : 0;
                var upLeft = prior >= 0 && x >= bpp ? output[prior + x - bpp] : 0;
                output[dst + x] = tag switch
                {
                    0 => raw,
                    1 => (byte)(raw + left),
                    2 => (byte)(raw + up),
                    3 => (byte)(raw + ((left + up) >> 1)),
                    _ => (byte)(raw + Paeth(left, up, upLeft)),
                };
            }

            written = dst + available;
        }

        return written == output.Length ? output : output.AsSpan(0, written).ToArray();
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static byte[] TiffPredict(byte[] data, int colors, int bpc, int columns, int rowBytes)
    {
        var output = (byte[])data.Clone();
        var rows = (output.Length + rowBytes - 1) / rowBytes;
        for (var r = 0; r < rows; r++)
        {
            var start = r * rowBytes;
            var length = Math.Min(rowBytes, output.Length - start);
            var row = output.AsSpan(start, length);
            switch (bpc)
            {
                case 8:
                    for (var x = colors; x < length; x++)
                    {
                        row[x] += row[x - colors];
                    }

                    break;
                case 16:
                    var step = colors * 2;
                    for (var x = step; x + 1 < length; x += 2)
                    {
                        var sum = ((row[x] << 8) | row[x + 1]) + ((row[x - step] << 8) | row[x - step + 1]);
                        row[x] = (byte)(sum >> 8);
                        row[x + 1] = (byte)sum;
                    }

                    break;
                default:
                    TiffSubByte(row, colors, bpc, columns);
                    break;
            }
        }

        return output;
    }

    private static void TiffSubByte(Span<byte> row, int colors, int bpc, int columns)
    {
        var mask = (1 << bpc) - 1;
        var samples = Math.Min(colors * columns, row.Length * 8 / bpc);
        for (var s = colors; s < samples; s++)
        {
            var value = GetBits(row, s, bpc) + GetBits(row, s - colors, bpc);
            SetBits(row, s, bpc, value & mask);
        }
    }

    private static int GetBits(ReadOnlySpan<byte> row, int index, int bpc)
    {
        var bit = index * bpc;
        return (row[bit >> 3] >> (8 - bpc - (bit & 7))) & ((1 << bpc) - 1);
    }

    private static void SetBits(Span<byte> row, int index, int bpc, int value)
    {
        var bit = index * bpc;
        var shift = 8 - bpc - (bit & 7);
        var mask = ((1 << bpc) - 1) << shift;
        row[bit >> 3] = (byte)((row[bit >> 3] & ~mask) | (value << shift));
    }
}
