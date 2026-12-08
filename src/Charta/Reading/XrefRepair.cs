using Charta.Cos;

namespace Charta.Reading;

/// <summary>
/// Rebuilds cross-reference data by scanning the file for <c>N G obj</c> headers when the real cross-reference
/// data is missing or wrong (the recovery that ISO 32000-2 §7.5.4 leaves to readers). The last definition of an
/// object number wins, which matches incremental updates (§7.5.6).
/// </summary>
internal static class XrefRepair
{
    private const int MaxHeaderDigits = 10;
    private const int SpotCheckCount = 3;

    private static readonly CosName TypeKey = CosName.Get("Type");
    private static readonly CosName RootKey = CosName.Get("Root");
    private static readonly CosName SizeKey = CosName.Get("Size");
    private static readonly CosName EncryptKey = CosName.Get("Encrypt");
    private static readonly CosName[] InheritedKeys =
        [CosName.Get("Info"), CosName.Get("ID"), CosName.Get("Encrypt")];

    /// <summary>
    /// Scans <paramref name="data"/> and builds a cross-reference. The trailer is the last <c>trailer</c> or
    /// cross-reference-stream dictionary that has /Root; failing that it is synthesised from the first
    /// /Catalog object. Throws <see cref="PdfFormatException"/> when no catalog exists anywhere.
    /// </summary>
    /// <remarks>
    /// In an encrypted file, object streams are ciphertext until the password is authenticated (ISO 32000-2
    /// §7.6.2), so their members cannot be indexed yet. Without <paramref name="decryptStream"/>, a file whose
    /// trailer has /Encrypt therefore gets a cross-reference even when no catalog was found (its /Root may be
    /// unusable); the caller authenticates with that trailer's /Encrypt and /ID (never encrypted, never packed)
    /// and scans again with <paramref name="decryptStream"/>, which decrypts a stream given its object number
    /// and generation. Decoded object-stream data is charged to <paramref name="budget"/>.
    /// </remarks>
    public static CrossReference Rebuild(
        ReadOnlyMemory<byte> data, ReadBudget budget, Func<CosStream, int, int, CosStream>? decryptStream = null)
    {
        var span = data.Span;
        var entries = new Dictionary<int, XrefEntry>();
        var trailers = new List<CosDictionary>();
        var catalogNumber = -1;

        // Pass 1 (in the walker): one linear scan that only records where headers and trailer keywords start.
        // Pass 2: each candidate is parsed only within its own region (up to the next mark), so a header whose
        // object never terminates costs at most its own length and the whole rebuild stays linear.
        var scan = new ScanState(entries, trailers, decryptStream, budget);
        var walker = new MarkWalker(data);
        while (walker.Next(out var mark, out var limit))
        {
            var (position, number, generation, isTrailer) = mark;
            if (isTrailer)
            {
                try
                {
                    if (new PdfObjectParser(data[position..limit]).ParseObjectAt("trailer".Length) is CosDictionary trailer)
                    {
                        trailers.Add(trailer);
                    }
                }
                catch (PdfFormatException)
                {
                    // An unreadable trailer is simply not a candidate.
                }

                continue;
            }

            entries[number] = new XrefEntry(XrefEntryKind.InFile, position, generation);
            if (!Examine(new PdfObjectParser(data[position..limit]), number, generation, scan, ref catalogNumber)
                && TryStreamExtent(data, position, limit, out var end))
            {
                // The region was cut by a header-looking line inside stream data; the direct /Length gives the real end.
                Examine(new PdfObjectParser(data[position..end]), number, generation, scan, ref catalogNumber);
                walker.SkipTo(end);
            }
        }

        return FromScan(entries, trailers, catalogNumber, span.Length, allowMissingCatalog: decryptStream is null);
    }

    /// <summary>
    /// The byte offset of the last <c>N G obj</c> header of each (object number, generation) pair, from the same
    /// scan that <see cref="Rebuild"/> makes (the last definition wins, as in incremental updates, §7.5.6). Header-looking
    /// lines inside the data of a stream whose direct /Length is trustworthy are not objects and are left out.
    /// </summary>
    public static Dictionary<(int Number, int Generation), long> ScanObjectOffsets(ReadOnlyMemory<byte> data)
    {
        var offsets = new Dictionary<(int Number, int Generation), long>();
        var walker = new MarkWalker(data);
        while (walker.Next(out var mark, out var limit))
        {
            if (mark.IsTrailer)
            {
                continue;
            }

            offsets[(mark.Number, mark.Generation)] = mark.Position;
            if (TryStreamExtent(data, mark.Position, limit, out var end))
            {
                walker.SkipTo(end);
            }
        }

        return offsets;
    }

    /// <summary>One <c>N G obj</c> header, or the <c>trailer</c> keyword, at the start of a line.</summary>
    private readonly record struct Mark(int Position, int Number, int Generation, bool IsTrailer);

    /// <summary>
    /// Walks the marks of a file in order, leaving out those inside an object body the caller recognised with
    /// <see cref="SkipTo"/> (header-looking text in stream data is not an object). Each mark comes with the end of
    /// its region, the start of the next mark, so that the work for a candidate stays within its own bytes.
    /// </summary>
    private sealed class MarkWalker(ReadOnlyMemory<byte> data)
    {
        private readonly List<Mark> _marks = FindMarks(data.Span);
        private int _index = -1;
        private int _skipUntil;

        public bool Next(out Mark mark, out int limit)
        {
            while (++_index < _marks.Count)
            {
                if (_marks[_index].Position < _skipUntil)
                {
                    continue;
                }

                mark = _marks[_index];
                limit = _index + 1 < _marks.Count ? _marks[_index + 1].Position : data.Length;
                return true;
            }

            mark = default;
            limit = 0;
            return false;
        }

        public void SkipTo(int end) => _skipUntil = Math.Max(_skipUntil, end);
    }

    /// <summary>Where each line's <c>N G obj</c> header or <c>trailer</c> keyword starts, in file order.</summary>
    private static List<Mark> FindMarks(ReadOnlySpan<byte> span)
    {
        var marks = new List<Mark>();
        var lineStart = 0;
        while (lineStart < span.Length)
        {
            var p = lineStart;
            while (p < span.Length && span[p] is 32 or 9)
            {
                p++;
            }

            if (TryReadObjectHeader(span, p, out var number, out var generation))
            {
                marks.Add(new Mark(p, number, generation, false));
            }
            else if (span[p..].StartsWith("trailer"u8))
            {
                marks.Add(new Mark(p, 0, 0, true));
            }

            lineStart = NextLine(span, lineStart);
        }

        return marks;
    }

    /// <summary>True when <paramref name="position"/> holds an <c>N G obj</c> header (leading white space allowed).</summary>
    public static bool TryReadObjectHeader(ReadOnlySpan<byte> span, int position, out int number, out int generation)
    {
        number = 0;
        generation = 0;
        var p = position;
        while (p < span.Length && PdfLexer.IsWhite(span[p]))
        {
            p++;
        }

        if (!ReadDigits(span, ref p, out var n) || !SkipWhite(span, ref p) || !ReadDigits(span, ref p, out var g)
            || !SkipWhite(span, ref p) || !span[p..].StartsWith("obj"u8))
        {
            return false;
        }

        var after = p + 3;
        if (after < span.Length && !PdfLexer.IsWhite(span[after]) && !PdfLexer.IsDelimiter(span[after]))
        {
            return false;
        }

        if (n > int.MaxValue || g > PdfObjectParser.MaxGeneration)
        {
            return false;
        }

        number = (int)n;
        generation = (int)g;
        return true;
    }

    /// <summary>True when the first few in-file entries point at an <c>N G obj</c> header with the expected number.</summary>
    public static bool SpotCheck(ReadOnlyMemory<byte> data, CrossReference xref)
    {
        var span = data.Span;
        var checkedCount = 0;
        foreach (var number in xref.Entries.Keys.Order())
        {
            var entry = xref.Entries[number];
            if (entry.Kind != XrefEntryKind.InFile || number == 0)
            {
                continue;
            }

            if (entry.OffsetOrStreamNumber < 0 || entry.OffsetOrStreamNumber >= span.Length
                || !TryReadObjectHeader(span, (int)entry.OffsetOrStreamNumber, out var found, out _) || found != number)
            {
                return false;
            }

            if (++checkedCount == SpotCheckCount)
            {
                break;
            }
        }

        return true;
    }

    private static bool Examine(PdfObjectParser parser, int number, int generation, ScanState scan, ref int catalogNumber)
    {
        CosValue value;
        try
        {
            (_, value, _) = parser.ParseIndirectObjectAt(0, _ => null);
        }
        catch (PdfFormatException)
        {
            return false;
        }

        var dictionary = value switch
        {
            CosStream s => s.Dictionary,
            CosDictionary d => d,
            _ => null,
        };
        if (dictionary?.Get(TypeKey) is not CosName type)
        {
            return true;
        }

        switch (type.Value)
        {
            case "XRef" when dictionary.ContainsKey(RootKey):
                scan.Trailers.Add(dictionary);
                break;
            case "Catalog" when catalogNumber < 0:
                catalogNumber = number;
                break;
            case "ObjStm" when value is CosStream stream:
                IndexObjectStream(stream, number, generation, scan, ref catalogNumber);
                break;
            default:
                break;
        }

        return true;
    }

    /// <summary>
    /// For a stream object whose region was cut short, finds its end from a direct /Length: the data must be
    /// followed (after a little white space) by <c>endstream</c>. Constant work per call.
    /// </summary>
    private static bool TryStreamExtent(ReadOnlyMemory<byte> data, int position, int regionEnd, out int end)
    {
        end = 0;
        var span = data.Span;
        var headerEnd = span[position..regionEnd].IndexOf("obj"u8);
        if (headerEnd < 0)
        {
            return false;
        }

        var parser = new PdfObjectParser(data[position..regionEnd]);
        CosValue value;
        try
        {
            value = parser.ParseObjectAt(headerEnd + 3);
        }
        catch (PdfFormatException)
        {
            return false;
        }

        if (value is not CosDictionary { } dictionary || dictionary.Get(CosNames.Length) is not CosInteger { Value: >= 0 } length)
        {
            return false;
        }

        var p = position + (int)parser.Position;
        while (p < regionEnd && PdfLexer.IsWhite(span[p]))
        {
            p++;
        }

        if (!span[p..].StartsWith("stream"u8))
        {
            return false;
        }

        p += "stream".Length;
        while (p < span.Length && span[p] is 32 or 9)
        {
            p++;
        }

        if (p < span.Length && span[p] == 13)
        {
            p += p + 1 < span.Length && span[p + 1] == 10 ? 2 : 1;
        }
        else if (p < span.Length && span[p] == 10)
        {
            p++;
        }

        if (length.Value > span.Length - p)
        {
            return false;
        }

        p += (int)length.Value;
        var skipped = 0;
        while (p < span.Length && PdfLexer.IsWhite(span[p]) && skipped++ < 16)
        {
            p++;
        }

        if (!span[p..].StartsWith("endstream"u8))
        {
            return false;
        }

        p += "endstream".Length;
        var q = p;
        skipped = 0;
        while (q < span.Length && PdfLexer.IsWhite(span[q]) && skipped++ < 16)
        {
            q++;
        }

        end = span[q..].StartsWith("endobj"u8) ? q + "endobj".Length : p;
        return true;
    }

    private static void IndexObjectStream(
        CosStream stream, int streamNumber, int generation, ScanState scan, ref int catalogNumber)
    {
        var entries = scan.Entries;
        byte[] decoded;
        try
        {
            if (scan.DecryptStream is { } decrypt)
            {
                stream = decrypt(stream, streamNumber, generation);
            }

            decoded = StreamFilters.Decode(stream, v => v, scan.Budget);
        }
        catch (PdfFormatException)
        {
            return;
        }

        if (stream.Dictionary.Get(CosName.Get("N")) is not CosInteger { Value: >= 0 } n
            || stream.Dictionary.Get(CosName.Get("First")) is not CosInteger { Value: >= 0 } first
            || n.Value > decoded.Length / 4 || first.Value > decoded.Length)
        {
            // Each header pair takes at least four bytes ("N O "), which also bounds the loop below.
            return;
        }

        var lexer = new PdfLexer(decoded);
        var inner = new PdfObjectParser(decoded);
        for (var i = 0; i < n.Value; i++)
        {
            var num = lexer.Next();
            var off = lexer.Next();
            if (num.Kind != PdfTokenKind.Integer || off.Kind != PdfTokenKind.Integer
                || num.Integer is < 1 or > int.MaxValue || off.Integer < 0 || num.Integer == streamNumber)
            {
                return;
            }

            entries[(int)num.Integer] = new XrefEntry(XrefEntryKind.InObjectStream, streamNumber, i);
            if (catalogNumber >= 0 || off.Integer > decoded.Length - first.Value)
            {
                continue;
            }

            try
            {
                if (inner.ParseObjectAt(first.Value + off.Integer) is CosDictionary packed
                    && packed.Get(TypeKey) is CosName { Value: "Catalog" })
                {
                    catalogNumber = (int)num.Integer;
                }
            }
            catch (PdfFormatException)
            {
                // A broken packed object is reported when (if) it is resolved.
            }
        }
    }

    private static CrossReference FromScan(
        Dictionary<int, XrefEntry> entries, List<CosDictionary> trailers, int catalogNumber, int fileLength,
        bool allowMissingCatalog)
    {
        CosDictionary? main = null;
        for (var i = trailers.Count - 1; i >= 0 && main is null; i--)
        {
            if (trailers[i].ContainsKey(RootKey))
            {
                main = trailers[i];
            }
        }

        var rootUsable = main?.Get(RootKey) is CosReference r && entries.ContainsKey(r.ObjectNumber);
        if (!rootUsable)
        {
            var synthesised = new CosDictionary();
            if (main is not null)
            {
                foreach (var (key, value) in main.Entries)
                {
                    synthesised[key] = value;
                }
            }

            if (catalogNumber >= 0)
            {
                synthesised[RootKey] = new CosReference(catalogNumber);
            }
            else if (!allowMissingCatalog || !trailers.Exists(t => t.ContainsKey(EncryptKey)))
            {
                throw new PdfFormatException("No catalog found anywhere in the file", fileLength);
            }

            // Otherwise the file is encrypted and its catalog may be packed in a still-encrypted object stream;
            // the caller authenticates and scans again with decryption.
            main = synthesised;
        }

        var trailer = new CosDictionary();
        foreach (var (key, value) in main!.Entries)
        {
            trailer[key] = value;
        }

        foreach (var key in InheritedKeys)
        {
            for (var i = trailers.Count - 1; i >= 0 && !trailer.ContainsKey(key); i--)
            {
                if (trailers[i].Get(key) is { } value)
                {
                    trailer[key] = value;
                }
            }
        }

        if (trailer.Get(SizeKey) is not CosInteger)
        {
            trailer[SizeKey] = new CosInteger(entries.Count == 0 ? 1 : entries.Keys.Max() + 1L);
        }

        return CrossReference.FromScan(entries, trailer);
    }

    private sealed record ScanState(
        Dictionary<int, XrefEntry> Entries,
        List<CosDictionary> Trailers,
        Func<CosStream, int, int, CosStream>? DecryptStream,
        ReadBudget Budget);

    private static int NextLine(ReadOnlySpan<byte> span, int from)
    {
        var rest = span[from..];
        var eol = rest.IndexOfAny((byte)10, (byte)13);
        return eol < 0 ? span.Length : from + eol + 1;
    }

    private static bool ReadDigits(ReadOnlySpan<byte> span, ref int p, out long value)
    {
        value = 0;
        var start = p;
        while (p < span.Length && span[p] is >= (byte)'0' and <= (byte)'9' && p - start < MaxHeaderDigits)
        {
            value = (value * 10) + (span[p] - '0');
            p++;
        }

        return p > start && (p >= span.Length || span[p] is not (>= (byte)'0' and <= (byte)'9'));
    }

    private static bool SkipWhite(ReadOnlySpan<byte> span, ref int p)
    {
        var start = p;
        while (p < span.Length && PdfLexer.IsWhite(span[p]))
        {
            p++;
        }

        return p > start;
    }
}
