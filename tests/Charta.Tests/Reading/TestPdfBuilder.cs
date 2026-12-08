using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Charta.Tests.Reading;

/// <summary>How <see cref="TestPdfBuilder.Build"/> lays out the cross-reference data.</summary>
public enum XrefStyle
{
    /// <summary>Classic <c>xref</c> table.</summary>
    Classic,

    /// <summary>Cross-reference stream (ISO 32000-2 §7.5.8).</summary>
    Stream,

    /// <summary>Cross-reference stream, with all non-stream objects packed into one object stream (§7.5.7).</summary>
    ObjectStreams,

    /// <summary>Classic table plus <c>/XRefStm</c> stream holding the object-stream objects (§7.5.8.4).</summary>
    Hybrid,
}

/// <summary>
/// Builds small test PDFs with exact byte control. Object 1 must be the catalog (<c>/Root 1 0 R</c>).
/// Bodies are raw PDF syntax; a body containing <c>stream</c> is never packed into an object stream.
/// Object 0 (the free-list head) is added automatically.
/// </summary>
internal sealed class TestPdfBuilder
{
    private readonly SortedDictionary<int, (string Body, int Gen)> _objects = [];
    private byte[] _lastFile = [];
    private readonly Dictionary<int, string> _overlap = [];
    private int _lastSize;

    /// <summary>Offset of the newest xref section (classic table or stream object) of the last build.</summary>
    public long LastXrefOffset { get; private set; }

    public TestPdfBuilder AddObject(int num, string body, int gen = 0)
    {
        _objects[num] = (body, gen);
        return this;
    }

    /// <summary>
    /// Hybrid style only: defines <paramref name="num"/> as an in-use classic-table object with
    /// <paramref name="tableBody"/> and also packs <paramref name="streamBody"/> in the /XRefStm object stream,
    /// so the same number is in use in both places.
    /// </summary>
    public TestPdfBuilder AddHybridOverlap(int num, string tableBody, string streamBody)
    {
        _objects[num] = (tableBody, 0);
        _overlap[num] = streamBody;
        return this;
    }

    public byte[] Build(XrefStyle style, string trailerExtras = "", string eol = "\n")
    {
        var buffer = new MemoryStream();
        Write(buffer, "%PDF-1.7" + eol + "%âãÏÓ" + eol);
        var packed = new List<int>();
        var overlap = new List<int>();
        var entries = new SortedDictionary<int, (int Type, long A, int B)> { [0] = (0, 0, 65535) };
        var usesObjStm = style is XrefStyle.ObjectStreams or XrefStyle.Hybrid;
        foreach (var (num, (body, gen)) in _objects)
        {
            if (style == XrefStyle.Hybrid && _overlap.ContainsKey(num))
            {
                entries[num] = (1, buffer.Length, gen);
                Write(buffer, string.Create(CultureInfo.InvariantCulture, $"{num} {gen} obj{eol}{body}{eol}endobj{eol}"));
                overlap.Add(num);
                continue;
            }

            if (usesObjStm && gen == 0 && num != 0 && !body.Contains("stream", StringComparison.Ordinal))
            {
                packed.Add(num);
                continue;
            }

            entries[num] = (1, buffer.Length, gen);
            Write(buffer, string.Create(CultureInfo.InvariantCulture, $"{num} {gen} obj{eol}{body}{eol}endobj{eol}"));
        }

        var size = _objects.Keys.Max() + 1;
        var streamEntries = new SortedDictionary<int, (int Type, long A, int B)>();
        if (packed.Count + overlap.Count > 0)
        {
            var streamNum = size++;
            entries[streamNum] = (1, buffer.Length, 0);
            var all = packed.Concat(overlap).ToList();
            WriteObjectStream(buffer, streamNum, all, eol);
            for (var i = 0; i < all.Count; i++)
            {
                streamEntries[all[i]] = (2, streamNum, i);
            }

            if (style != XrefStyle.Hybrid)
            {
                foreach (var (k, v) in streamEntries)
                {
                    entries[k] = v;
                }
            }
        }

        long xrefOffset;
        if (style == XrefStyle.Classic)
        {
            xrefOffset = buffer.Length;
            WriteClassic(buffer, entries, size, eol, trailerExtras, string.Empty);
        }
        else if (style == XrefStyle.Hybrid)
        {
            var hybridNum = size++;
            var inStream = streamEntries;
            var streamOffset = buffer.Length;
            WriteXrefStream(buffer, hybridNum, inStream, size, eol, string.Empty, withRoot: false);
            // Packed objects are listed as free in the table; /XRefStm supplies them (§7.5.8.4).
            var classic = new SortedDictionary<int, (int Type, long A, int B)>(entries);
            foreach (var key in packed)
            {
                classic[key] = (0, 0, 0);
            }

            xrefOffset = buffer.Length;
            WriteClassic(buffer, classic, size, eol, trailerExtras, string.Create(CultureInfo.InvariantCulture, $"/XRefStm {streamOffset}"));
        }
        else
        {
            var num = size++;
            xrefOffset = buffer.Length;
            entries[num] = (1, xrefOffset, 0);
            WriteXrefStream(buffer, num, entries, size, eol, trailerExtras, withRoot: true);
        }

        Write(buffer, string.Create(CultureInfo.InvariantCulture, $"startxref{eol}{xrefOffset}{eol}%%EOF{eol}"));
        LastXrefOffset = xrefOffset;
        _lastSize = size;
        _lastFile = buffer.ToArray();
        return _lastFile;
    }

    /// <summary>
    /// Appends an incremental update (classic section with <c>/Prev</c>) after the last built file.
    /// <paramref name="freed"/> lists object numbers to free. A <c>/Prev</c> inside
    /// <paramref name="trailerExtras"/> replaces the automatic one.
    /// </summary>
    public byte[] AppendUpdate(
        IReadOnlyDictionary<int, string> objects, IReadOnlyCollection<int>? freed = null,
        string trailerExtras = "", string eol = "\n")
    {
        var buffer = new MemoryStream();
        buffer.Write(_lastFile);
        var entries = new SortedDictionary<int, (int Type, long A, int B)>();
        var size = _lastSize;
        foreach (var (num, body) in objects.OrderBy(o => o.Key))
        {
            entries[num] = (1, buffer.Length, 0);
            Write(buffer, string.Create(CultureInfo.InvariantCulture, $"{num} 0 obj{eol}{body}{eol}endobj{eol}"));
            size = Math.Max(size, num + 1);
        }

        foreach (var num in freed ?? [])
        {
            entries[num] = (0, 0, 1);
        }

        var offset = buffer.Length;
        var prev = trailerExtras.Contains("/Prev", StringComparison.Ordinal)
            ? string.Empty
            : string.Create(CultureInfo.InvariantCulture, $"/Prev {LastXrefOffset}");
        WriteClassic(buffer, entries, size, eol, trailerExtras, prev);
        Write(buffer, string.Create(CultureInfo.InvariantCulture, $"startxref{eol}{offset}{eol}%%EOF{eol}"));
        LastXrefOffset = offset;
        _lastSize = size;
        _lastFile = buffer.ToArray();
        return _lastFile;
    }

    private static void Write(MemoryStream stream, string text) => stream.Write(Encoding.Latin1.GetBytes(text));

    private static List<(int First, int Count)> Runs(SortedDictionary<int, (int Type, long A, int B)> entries)
    {
        var runs = new List<(int, int)>();
        foreach (var key in entries.Keys)
        {
            if (runs.Count > 0 && runs[^1].Item1 + runs[^1].Item2 == key)
            {
                runs[^1] = (runs[^1].Item1, runs[^1].Item2 + 1);
            }
            else
            {
                runs.Add((key, 1));
            }
        }

        return runs;
    }

    private static void WriteClassic(
        MemoryStream buffer, SortedDictionary<int, (int Type, long A, int B)> entries, int size, string eol,
        string trailerExtras, string moreExtras)
    {
        Write(buffer, "xref" + eol);

        // Every entry is exactly 20 bytes: the EOL is padded to two bytes ("\n" -> " \n").
        var entryEol = eol == "\r\n" ? eol : " " + eol;
        foreach (var (first, count) in Runs(entries))
        {
            Write(buffer, string.Create(CultureInfo.InvariantCulture, $"{first} {count}{eol}"));
            for (var n = first; n < first + count; n++)
            {
                var (type, a, b) = entries[n];
                var line = type == 1
                    ? string.Create(CultureInfo.InvariantCulture, $"{a:D10} {b:D5} n")
                    : string.Create(CultureInfo.InvariantCulture, $"{0:D10} {b:D5} f");
                Write(buffer, line + entryEol);
            }
        }

        Write(buffer, string.Create(
            CultureInfo.InvariantCulture, $"trailer{eol}<< /Size {size} /Root 1 0 R {moreExtras} {trailerExtras} >>{eol}"));
    }

    private static void WriteXrefStream(
        MemoryStream buffer, int num, SortedDictionary<int, (int Type, long A, int B)> entries, int size, string eol,
        string trailerExtras, bool withRoot)
    {
        var data = new MemoryStream();
        var index = new StringBuilder();
        foreach (var (first, count) in Runs(entries))
        {
            index.Append(string.Create(CultureInfo.InvariantCulture, $"{first} {count} "));
            for (var n = first; n < first + count; n++)
            {
                var (type, a, b) = entries[n];
                data.WriteByte((byte)type);
                data.WriteByte((byte)(a >> 24));
                data.WriteByte((byte)(a >> 16));
                data.WriteByte((byte)(a >> 8));
                data.WriteByte((byte)a);
                data.WriteByte((byte)(b >> 8));
                data.WriteByte((byte)b);
            }
        }

        var payload = Deflate(data.ToArray());
        var root = withRoot ? "/Root 1 0 R" : string.Empty;
        Write(buffer, string.Create(
            CultureInfo.InvariantCulture,
            $"{num} 0 obj{eol}<< /Type /XRef /Size {size} /W [1 4 2] /Index [{index}] {root} /Filter /FlateDecode /Length {payload.Length} {trailerExtras} >>{eol}stream{eol}"));
        buffer.Write(payload);
        Write(buffer, eol + "endstream" + eol + "endobj" + eol);
    }

    private void WriteObjectStream(MemoryStream buffer, int streamNum, List<int> packed, string eol)
    {
        var header = new StringBuilder();
        var body = new StringBuilder();
        foreach (var num in packed)
        {
            header.Append(string.Create(CultureInfo.InvariantCulture, $"{num} {body.Length} "));
            body.Append(_overlap.TryGetValue(num, out var over) ? over : _objects[num].Body).Append('\n');
        }

        var first = header.Length;
        var payload = Deflate(Encoding.Latin1.GetBytes(header.ToString() + body));
        Write(buffer, string.Create(
            CultureInfo.InvariantCulture,
            $"{streamNum} 0 obj{eol}<< /Type /ObjStm /N {packed.Count} /First {first} /Filter /FlateDecode /Length {payload.Length} >>{eol}stream{eol}"));
        buffer.Write(payload);
        Write(buffer, eol + "endstream" + eol + "endobj" + eol);
    }

    private static byte[] Deflate(byte[] raw)
    {
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            z.Write(raw);
        }

        return compressed.ToArray();
    }
}
