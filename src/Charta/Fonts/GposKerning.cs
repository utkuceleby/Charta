using System.Buffers.Binary;

namespace Charta.Fonts;

/// <summary>
/// Pair-adjustment kerning from the GPOS table (OpenType 'kern' feature, lookup type 2, both
/// glyph-pair and class-based subtables, including type-9 extension wrappers). Script and language
/// systems are intentionally ignored — every 'kern' feature applies, the right default for the
/// simple shaper. Kerning is decoration: malformed GPOS data disables it instead of failing, and so does a table
/// with more than <see cref="MaxSubtables"/> distinct pair-adjustment subtables.
/// </summary>
internal sealed class GposKerning
{
    /// <summary>The most distinct pair-adjustment subtables a font may have before its kerning is ignored.</summary>
    internal const int MaxSubtables = 4096;

    /// <summary>
    /// The most records (feature lookup indices, lookup subtable entries, coverage and class ranges) read while
    /// collecting the subtables. A table that needs more is ignored like one with too many subtables: offsets that
    /// overlap each other escape the de-duplication, so the reading itself needs a bound.
    /// </summary>
    internal const int MaxRecordsRead = 262_144;

    private const ushort PairAdjustmentLookup = 2;
    private const ushort ExtensionLookup = 9;
    private const ushort XAdvanceFlag = 0x0004;

    private readonly ReadOnlyMemory<byte> _gpos;
    private readonly List<int> _pairPosSubtables;

    private GposKerning(ReadOnlyMemory<byte> gpos, List<int> pairPosSubtables)
    {
        _gpos = gpos;
        _pairPosSubtables = pairPosSubtables;
    }

    /// <summary>The number of distinct pair-adjustment subtables consulted per glyph pair.</summary>
    internal int SubtableCount => _pairPosSubtables.Count;

    /// <summary>Null when the font has no GPOS 'kern' feature (or the table is unreadable).</summary>
    public static GposKerning? TryCreate(SfntFont font) =>
        font.TryGetTable("GPOS", out var gpos) ? TryCreate(gpos) : null;

    /// <summary>Null when the table has no usable 'kern' feature, is unreadable, or is too large to read.</summary>
    internal static GposKerning? TryCreate(ReadOnlyMemory<byte> gpos)
    {
        try
        {
            var subtables = CollectPairPosSubtables(gpos);
            return subtables is null or { Count: 0 } ? null : new GposKerning(gpos, subtables);
        }
        catch (FontFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The pair-adjustment subtables of every 'kern' lookup, in order of first appearance. Features, lookups and
    /// subtables reached through several records are read once, and a subtable whose range-based coverage or class
    /// definitions are not sorted is left out (lookups binary-search them). Null when there are more than
    /// <see cref="MaxSubtables"/> subtables or reading them takes more than <see cref="MaxRecordsRead"/> records.
    /// </summary>
    private static List<int>? CollectPairPosSubtables(ReadOnlyMemory<byte> gpos)
    {
        var span = gpos.Span;
        var reader = new SfntReader(span) { Position = 6 };
        var featureListOffset = reader.ReadUInt16();
        var lookupListOffset = reader.ReadUInt16();
        var budget = MaxRecordsRead;

        // Collect the lookup indices of every 'kern' feature.
        var lookupIndices = new SortedSet<ushort>();
        var features = new HashSet<int>();
        reader.Position = featureListOffset;
        var featureCount = reader.ReadUInt16();
        for (var i = 0; i < featureCount; i++)
        {
            var tag = reader.ReadUInt32();
            var featureOffset = reader.ReadUInt16();
            if (tag != 0x6B65726E || !features.Add(featureOffset)) // 'kern', each feature table once
            {
                continue;
            }

            var feature = new SfntReader(span) { Position = featureListOffset + featureOffset + 2 };
            var indexCount = feature.ReadUInt16();
            if ((budget -= indexCount) < 0)
            {
                return null;
            }

            for (var j = 0; j < indexCount; j++)
            {
                lookupIndices.Add(feature.ReadUInt16());
            }
        }

        var subtables = new List<int>();
        var lookups = new HashSet<int>();
        var distinctSubtables = new HashSet<int>();
        var sortedRanges = new Dictionary<int, bool>();
        reader.Position = lookupListOffset;
        var lookupCount = reader.ReadUInt16();
        foreach (var index in lookupIndices)
        {
            if (index >= lookupCount)
            {
                continue;
            }

            reader.Position = lookupListOffset + 2 + index * 2;
            var lookupOffset = lookupListOffset + reader.ReadUInt16();
            if (!lookups.Add(lookupOffset))
            {
                continue;
            }

            var lookup = new SfntReader(span) { Position = lookupOffset };
            var lookupType = lookup.ReadUInt16();
            lookup.Skip(2); // lookupFlag
            var subtableCount = lookup.ReadUInt16();
            if ((budget -= subtableCount) < 0)
            {
                return null;
            }

            for (var s = 0; s < subtableCount; s++)
            {
                var subtableOffset = lookupOffset + lookup.ReadUInt16();
                int pairPos;
                if (lookupType == PairAdjustmentLookup)
                {
                    pairPos = subtableOffset;
                }
                else if (lookupType == ExtensionLookup)
                {
                    var extension = new SfntReader(span) { Position = subtableOffset + 2 };
                    var extensionType = extension.ReadUInt16();
                    var target = (long)subtableOffset + extension.ReadUInt32();
                    if (extensionType != PairAdjustmentLookup || target >= span.Length)
                    {
                        continue;
                    }

                    pairPos = (int)target;
                }
                else
                {
                    continue;
                }

                if (!distinctSubtables.Add(pairPos))
                {
                    continue;
                }

                if (distinctSubtables.Count > MaxSubtables)
                {
                    return null;
                }

                switch (HasSortedRanges(span, pairPos, sortedRanges, ref budget))
                {
                    case null:
                        return null;
                    case true:
                        subtables.Add(pairPos);
                        break;
                }
            }
        }

        return subtables;
    }

    /// <summary>
    /// Whether the subtable's format-2 coverage and class definitions list their ranges in ascending, non-overlapping
    /// order. False for an unreadable subtable too (it could never adjust anything); null once the budget runs out.
    /// Results are remembered per table offset, since subtables often share them.
    /// </summary>
    private static bool? HasSortedRanges(ReadOnlySpan<byte> span, int subtable, Dictionary<int, bool> known, ref int budget)
    {
        try
        {
            var reader = new SfntReader(span) { Position = subtable };
            var posFormat = reader.ReadUInt16();
            var coverageSorted = RangesSorted(span, subtable + reader.ReadUInt16(), known, ref budget);
            if (coverageSorted != true || posFormat != 2)
            {
                return coverageSorted;
            }

            reader.Skip(4); // valueFormat1, valueFormat2
            var classDef1 = subtable + reader.ReadUInt16();
            var classDef2 = subtable + reader.ReadUInt16();
            var class1Sorted = RangesSorted(span, classDef1, known, ref budget);
            return class1Sorted != true ? class1Sorted : RangesSorted(span, classDef2, known, ref budget);
        }
        catch (FontFormatException)
        {
            return false;
        }
    }

    /// <summary>Coverage and ClassDef format 2 share the layout: format, rangeCount, then (start, end, value) records.</summary>
    private static bool? RangesSorted(ReadOnlySpan<byte> span, int table, Dictionary<int, bool> known, ref int budget)
    {
        if (known.TryGetValue(table, out var sorted))
        {
            return sorted;
        }

        var reader = new SfntReader(span) { Position = table };
        sorted = true;
        if (reader.ReadUInt16() == 2)
        {
            var rangeCount = reader.ReadUInt16();
            if ((budget -= rangeCount) < 0)
            {
                return null;
            }

            var previousEnd = -1;
            for (var i = 0; i < rangeCount && sorted; i++)
            {
                var start = reader.ReadUInt16();
                var end = reader.ReadUInt16();
                reader.Skip(2);
                sorted = start > previousEnd && end >= start;
                previousEnd = end;
            }
        }

        known[table] = sorted;
        return sorted;
    }

    /// <summary>X-advance adjustment (font units) applied to <paramref name="left"/> when followed by <paramref name="right"/>.</summary>
    public int GetAdjustment(ushort left, ushort right)
    {
        foreach (var subtableOffset in _pairPosSubtables)
        {
            try
            {
                if (TryLookup(subtableOffset, left, right, out var adjustment))
                {
                    return adjustment;
                }
            }
            catch (FontFormatException)
            {
                // Malformed subtable: skip it; kerning silently degrades.
            }
        }

        return 0;
    }

    private bool TryLookup(int subtable, ushort left, ushort right, out int adjustment)
    {
        adjustment = 0;
        var span = _gpos.Span;
        var reader = new SfntReader(span) { Position = subtable };
        var posFormat = reader.ReadUInt16();
        var coverageOffset = reader.ReadUInt16();
        var valueFormat1 = reader.ReadUInt16();
        var valueFormat2 = reader.ReadUInt16();

        if ((valueFormat1 & XAdvanceFlag) == 0)
        {
            return false; // this subtable does not adjust the first glyph's advance
        }

        var coverageIndex = CoverageIndex(span, subtable + coverageOffset, left);
        if (coverageIndex < 0)
        {
            return false;
        }

        var value1Size = 2 * ushort.PopCount(valueFormat1);
        var value2Size = 2 * ushort.PopCount(valueFormat2);
        // Fields ahead of XAdvance inside ValueRecord: XPlacement (0x1), YPlacement (0x2).
        var xAdvancePosition = 2 * ushort.PopCount((ushort)(valueFormat1 & 0x0003));

        if (posFormat == 1)
        {
            var pairSetCount = reader.ReadUInt16();
            if (coverageIndex >= pairSetCount)
            {
                return false;
            }

            reader.Position = subtable + 10 + coverageIndex * 2;
            var pairSet = subtable + reader.ReadUInt16();

            var set = new SfntReader(span) { Position = pairSet };
            var pairCount = set.ReadUInt16();
            var recordSize = 2 + value1Size + value2Size;

            int lo = 0, hi = pairCount - 1;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                var recordStart = pairSet + 2 + mid * recordSize;
                var secondGlyph = BinaryPrimitives.ReadUInt16BigEndian(Slice(span, recordStart, 2));
                if (secondGlyph < right)
                {
                    lo = mid + 1;
                }
                else if (secondGlyph > right)
                {
                    hi = mid - 1;
                }
                else
                {
                    adjustment = BinaryPrimitives.ReadInt16BigEndian(Slice(span, recordStart + 2 + xAdvancePosition, 2));
                    return true;
                }
            }

            return false;
        }

        if (posFormat == 2)
        {
            var classDef1Offset = reader.ReadUInt16();
            var classDef2Offset = reader.ReadUInt16();
            var class1Count = reader.ReadUInt16();
            var class2Count = reader.ReadUInt16();

            var class1 = ClassOf(span, subtable + classDef1Offset, left);
            var class2 = ClassOf(span, subtable + classDef2Offset, right);
            if (class1 >= class1Count || class2 >= class2Count)
            {
                return false;
            }

            var recordSize = value1Size + value2Size;
            var recordStart = subtable + 16 + (class1 * class2Count + class2) * recordSize;
            adjustment = BinaryPrimitives.ReadInt16BigEndian(Slice(span, recordStart + xAdvancePosition, 2));
            return adjustment != 0; // class 0 pairs are usually "no kerning" — let later subtables try
        }

        return false;
    }

    private static int CoverageIndex(ReadOnlySpan<byte> span, int coverage, ushort glyph)
    {
        var reader = new SfntReader(span) { Position = coverage };
        var format = reader.ReadUInt16();
        var count = reader.ReadUInt16();

        if (format == 1)
        {
            int lo = 0, hi = count - 1;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                var candidate = BinaryPrimitives.ReadUInt16BigEndian(Slice(span, coverage + 4 + mid * 2, 2));
                if (candidate < glyph)
                {
                    lo = mid + 1;
                }
                else if (candidate > glyph)
                {
                    hi = mid - 1;
                }
                else
                {
                    return mid;
                }
            }

            return -1;
        }

        if (format == 2)
        {
            // Ranges were checked to be sorted when the subtable was collected.
            int lo = 0, hi = count - 1;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                var rangeStart = coverage + 4 + mid * 6;
                var start = BinaryPrimitives.ReadUInt16BigEndian(Slice(span, rangeStart, 2));
                var end = BinaryPrimitives.ReadUInt16BigEndian(Slice(span, rangeStart + 2, 2));
                if (glyph < start)
                {
                    hi = mid - 1;
                }
                else if (glyph > end)
                {
                    lo = mid + 1;
                }
                else
                {
                    var startCoverageIndex = BinaryPrimitives.ReadUInt16BigEndian(Slice(span, rangeStart + 4, 2));
                    return startCoverageIndex + glyph - start;
                }
            }

            return -1;
        }

        return -1;
    }

    private static int ClassOf(ReadOnlySpan<byte> span, int classDef, ushort glyph)
    {
        var reader = new SfntReader(span) { Position = classDef };
        var format = reader.ReadUInt16();

        if (format == 1)
        {
            var startGlyph = reader.ReadUInt16();
            var glyphCount = reader.ReadUInt16();
            if (glyph < startGlyph || glyph >= startGlyph + glyphCount)
            {
                return 0;
            }

            return BinaryPrimitives.ReadUInt16BigEndian(Slice(span, classDef + 6 + (glyph - startGlyph) * 2, 2));
        }

        if (format == 2)
        {
            // Ranges were checked to be sorted when the subtable was collected.
            int lo = 0, hi = reader.ReadUInt16() - 1;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                var rangeStart = classDef + 4 + mid * 6;
                var start = BinaryPrimitives.ReadUInt16BigEndian(Slice(span, rangeStart, 2));
                var end = BinaryPrimitives.ReadUInt16BigEndian(Slice(span, rangeStart + 2, 2));
                if (glyph < start)
                {
                    hi = mid - 1;
                }
                else if (glyph > end)
                {
                    lo = mid + 1;
                }
                else
                {
                    return BinaryPrimitives.ReadUInt16BigEndian(Slice(span, rangeStart + 4, 2));
                }
            }
        }

        return 0;
    }

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> span, int offset, int length)
    {
        if (offset < 0 || offset > span.Length - length)
        {
            throw new FontFormatException($"GPOS read at offset {offset} is out of bounds.");
        }

        return span.Slice(offset, length);
    }
}
