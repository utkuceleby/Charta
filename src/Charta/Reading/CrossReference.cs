using Charta.Cos;

namespace Charta.Reading;

/// <summary>Kind of a cross-reference entry (ISO 32000-2 §7.5.4, §7.5.8.3).</summary>
internal enum XrefEntryKind
{
    /// <summary>Free object (type 0 / <c>f</c>).</summary>
    Free,

    /// <summary>Object stored at a byte offset (type 1 / <c>n</c>).</summary>
    InFile,

    /// <summary>Object stored in an object stream (type 2).</summary>
    InObjectStream,
}

/// <summary>
/// One cross-reference entry. For <see cref="XrefEntryKind.InFile"/> the first value is the byte offset and
/// the second the generation; for <see cref="XrefEntryKind.InObjectStream"/> they are the stream's object
/// number and the object's index within it; for <see cref="XrefEntryKind.Free"/> they are the next free
/// object number and the generation.
/// </summary>
internal readonly record struct XrefEntry(XrefEntryKind Kind, long OffsetOrStreamNumber, int GenerationOrIndex);

/// <summary>
/// The merged cross-reference information of a file (ISO 32000-2 §7.5.4–§7.5.8): classic tables and
/// cross-reference streams, linked by <c>/Prev</c> (newest section wins) and hybrid <c>/XRefStm</c>.
/// Malformed data throws only <see cref="PdfFormatException"/>.
/// </summary>
internal sealed class CrossReference
{
    private const int StartXrefWindow = 1024;

    private CrossReference(CosDictionary trailer)
    {
        Trailer = trailer;
    }

    /// <summary>Merged entries; a freed entry in a newer section shadows an older in-use one.</summary>
    public Dictionary<int, XrefEntry> Entries { get; } = [];

    /// <summary>The newest trailer (with /Root, /Info, /ID and /Encrypt filled from older ones when missing).</summary>
    public CosDictionary Trailer { get; private set; }

    /// <summary>Offset of the newest section, as given by the last <c>startxref</c>.</summary>
    public long LastXrefOffset { get; private set; }

    /// <summary>True when the newest section is a cross-reference stream.</summary>
    public bool LastSectionIsStream { get; private set; }

    /// <summary>Wraps entries and a trailer found by scanning the file (see <see cref="XrefRepair"/>).</summary>
    internal static CrossReference FromScan(Dictionary<int, XrefEntry> entries, CosDictionary trailer)
    {
        var result = new CrossReference(trailer);
        foreach (var (number, entry) in entries)
        {
            result.Entries[number] = entry;
        }

        return result;
    }

    /// <summary>
    /// Adds <paramref name="delta"/> to every byte offset, for a file whose <c>%PDF-</c> header is not at byte 0
    /// (offsets are relative to the header, §7.5.2 / Annex H note).
    /// </summary>
    internal void ShiftOffsets(long delta)
    {
        foreach (var (number, entry) in Entries.ToArray())
        {
            if (entry.Kind == XrefEntryKind.InFile)
            {
                Entries[number] = entry with { OffsetOrStreamNumber = entry.OffsetOrStreamNumber + delta };
            }
        }

        LastXrefOffset += delta;
    }

    /// <summary>
    /// Loads the cross-reference chain starting at the last <c>startxref</c>. Decoded stream data and the number of
    /// declared entries are charged to <paramref name="budget"/>.
    /// </summary>
    public static CrossReference Load(ReadOnlyMemory<byte> data, ReadBudget budget)
    {
        var start = FindStartXref(data);
        var parser = new PdfObjectParser(data);
        var result = new CrossReference(new CosDictionary()) { LastXrefOffset = start };
        var visited = new HashSet<long>();
        long? next = start;
        var first = true;
        while (next is { } offset && visited.Add(offset))
        {
            var (entries, trailer, isStream) = ReadSection(data, parser, offset, budget);
            if (first)
            {
                result.Trailer = trailer;
                result.LastSectionIsStream = isStream;
                first = false;
            }
            else
            {
                foreach (var key in InheritedKeys)
                {
                    if (!result.Trailer.ContainsKey(key) && trailer.Get(key) is { } value)
                    {
                        result.Trailer[key] = value;
                    }
                }
            }

            foreach (var (number, entry) in entries)
            {
                result.Entries.TryAdd(number, entry);
            }

            next = trailer.Get(CosName.Get("Prev")) switch
            {
                CosInteger i when i.Value >= 0 => i.Value,
                CosReal r when r.Value >= 0 && r.Value < long.MaxValue => (long)r.Value,
                _ => null,
            };
        }

        return result;
    }

    private static readonly CosName[] InheritedKeys =
        [CosName.Get("Root"), CosName.Get("Info"), CosName.Get("ID"), CosName.Get("Encrypt")];

    private static long FindStartXref(ReadOnlyMemory<byte> data)
    {
        var span = data.Span;
        var from = Math.Max(0, span.Length - StartXrefWindow);
        var index = span[from..].LastIndexOf("startxref"u8);
        if (index < 0)
        {
            throw new PdfFormatException("startxref not found", span.Length);
        }

        var lexer = new PdfLexer(data) { Position = from + index + "startxref".Length };
        var token = lexer.Next();
        if (token.Kind != PdfTokenKind.Integer || token.Integer < 0 || token.Integer >= span.Length)
        {
            throw new PdfFormatException("startxref offset is invalid", from + index);
        }

        return token.Integer;
    }

    private static (Dictionary<int, XrefEntry> Entries, CosDictionary Trailer, bool IsStream) ReadSection(
        ReadOnlyMemory<byte> data, PdfObjectParser parser, long offset, ReadBudget budget)
    {
        var lexer = new PdfLexer(data) { Position = offset };
        var token = lexer.Next();
        if (token.IsKeyword("xref"u8))
        {
            var entries = new Dictionary<int, XrefEntry>();
            var trailer = ReadClassicTable(lexer, parser, entries, budget);
            if (trailer.Get(CosName.Get("XRefStm")) is CosInteger { Value: >= 0 } xrefStm)
            {
                // Hybrid file (§7.5.8.4): the target must be a stream section (no recursion into
                // classic sections, so a cyclic /XRefStm cannot loop). In-use table entries win;
                // stream entries fill numbers that are absent or free in this section.
                var (hybrid, _, _) = ReadXrefStream(parser, xrefStm.Value, budget);
                foreach (var (number, entry) in hybrid)
                {
                    if (!entries.TryGetValue(number, out var existing) || existing.Kind == XrefEntryKind.Free)
                    {
                        entries[number] = entry;
                    }
                }
            }

            return (entries, trailer, false);
        }

        if (token.Kind != PdfTokenKind.Integer)
        {
            throw new PdfFormatException("Expected 'xref' or a cross-reference stream", offset);
        }

        return ReadXrefStream(parser, offset, budget);
    }

    private static CosDictionary ReadClassicTable(
        PdfLexer lexer, PdfObjectParser parser, Dictionary<int, XrefEntry> entries, ReadBudget budget)
    {
        while (true)
        {
            var token = lexer.Next();
            if (token.IsKeyword("trailer"u8))
            {
                break;
            }

            var count = lexer.Next();
            if (token.Kind != PdfTokenKind.Integer || count.Kind != PdfTokenKind.Integer
                || token.Integer < 0 || count.Integer < 0 || token.Integer + count.Integer > int.MaxValue)
            {
                throw new PdfFormatException("Malformed cross-reference subsection header", token.Start);
            }

            budget.ChargeXrefEntries(count.Integer);

            for (var i = 0; i < count.Integer; i++)
            {
                var offset = lexer.Next();
                var generation = lexer.Next();
                var kind = lexer.Next();
                if (offset.Kind != PdfTokenKind.Integer || generation.Kind != PdfTokenKind.Integer
                    || kind.Kind != PdfTokenKind.Keyword || generation.Integer is < 0 or > PdfObjectParser.MaxGeneration)
                {
                    throw new PdfFormatException("Malformed cross-reference entry", offset.Start);
                }

                var number = (int)(token.Integer + i);
                if (kind.IsKeyword("n"u8))
                {
                    entries[number] = new XrefEntry(XrefEntryKind.InFile, offset.Integer, (int)generation.Integer);
                }
                else if (kind.IsKeyword("f"u8))
                {
                    entries[number] = new XrefEntry(XrefEntryKind.Free, offset.Integer, (int)generation.Integer);
                }
                else
                {
                    throw new PdfFormatException("Cross-reference entry is neither 'n' nor 'f'", kind.Start);
                }
            }
        }

        if (parser.ParseObjectAt(lexer.Position) is not CosDictionary trailer)
        {
            throw new PdfFormatException("Trailer is not a dictionary", lexer.Position);
        }

        return trailer;
    }

    private static (Dictionary<int, XrefEntry> Entries, CosDictionary Trailer, bool IsStream) ReadXrefStream(
        PdfObjectParser parser, long offset, ReadBudget budget)
    {
        var (_, value, _) = parser.ParseIndirectObjectAt(offset, _ => null);
        if (value is not CosStream stream)
        {
            throw new PdfFormatException("Cross-reference stream expected", offset);
        }

        var dict = stream.Dictionary;
        var decoded = StreamFilters.Decode(stream, v => v, budget);
        if (dict.Get(CosName.Get("W")) is not CosArray { Count: >= 3 } w
            || w[0] is not CosInteger w0 || w[1] is not CosInteger w1 || w[2] is not CosInteger w2
            || w0.Value is < 0 or > 8 || w1.Value is < 0 or > 8 || w2.Value is < 0 or > 8)
        {
            throw new PdfFormatException("Cross-reference stream has an invalid /W", offset);
        }

        var widths = new[] { (int)w0.Value, (int)w1.Value, (int)w2.Value };
        var rowWidth = widths[0] + widths[1] + widths[2];
        if (rowWidth == 0)
        {
            throw new PdfFormatException("Cross-reference stream has an empty /W", offset);
        }

        var size = dict.Get(CosName.Get("Size")) is CosInteger s ? s.Value : 0;
        var index = new List<long>();
        if (dict.Get(CosName.Get("Index")) is CosArray indexArray)
        {
            foreach (var item in indexArray.Items)
            {
                index.Add(item is CosInteger i ? i.Value : throw new PdfFormatException("/Index entry is not an integer", offset));
            }
        }
        else
        {
            index.AddRange([0L, size]);
        }

        var entries = new Dictionary<int, XrefEntry>();
        var position = 0;
        for (var p = 0; p + 1 < index.Count; p += 2)
        {
            var first = index[p];
            var count = index[p + 1];
            if (first < 0 || count < 0 || first + count > int.MaxValue)
            {
                throw new PdfFormatException("/Index range is invalid", offset);
            }

            budget.ChargeXrefEntries(count);

            for (var k = 0; k < count; k++)
            {
                if (position + rowWidth > decoded.Length)
                {
                    throw new PdfFormatException("Cross-reference stream data is truncated", offset);
                }

                var type = widths[0] == 0 ? 1 : ReadField(decoded, position, widths[0]);
                var f2 = ReadField(decoded, position + widths[0], widths[1]);
                var f3 = ReadField(decoded, position + widths[0] + widths[1], widths[2]);
                position += rowWidth;
                var number = (int)(first + k);
                switch (type)
                {
                    case 0:
                        entries[number] = new XrefEntry(XrefEntryKind.Free, f2, (int)Math.Min(f3, int.MaxValue));
                        break;
                    case 1:
                        entries[number] = new XrefEntry(XrefEntryKind.InFile, f2, (int)Math.Min(f3, int.MaxValue));
                        break;
                    case 2:
                        entries[number] = new XrefEntry(XrefEntryKind.InObjectStream, f2, (int)Math.Min(f3, int.MaxValue));
                        break;
                    default:
                        // Unknown types are treated as null references (§7.5.8.3).
                        break;
                }
            }
        }

        return (entries, dict, true);
    }

    private static long ReadField(byte[] data, int position, int width)
    {
        long value = 0;
        for (var i = 0; i < width; i++)
        {
            value = unchecked((value << 8) | data[position + i]);
        }

        return value < 0 ? long.MaxValue : value;
    }
}
