using System.Diagnostics;
using Charta.Fonts;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Fonts;

public class GposKerningTests
{
    [Fact]
    public void TryCreate_ReturnsNullWithoutGpos()
    {
        // A subset drops GPOS, so it makes a convenient GPOS-free fixture.
        var font = SfntFont.Parse(SyntheticFont.Build());
        var subset = SfntFont.Parse(TrueTypeSubsetter.CreateSubset(font, GlyphClosure.Compute(font, [(ushort)1])));

        Assert.Null(GposKerning.TryCreate(subset));
    }

    [Fact]
    public void GetAdjustment_ReadsPairPosFormat1()
    {
        var font = SfntFont.Parse(SyntheticFont.Build());
        var kerning = GposKerning.TryCreate(font);

        Assert.NotNull(kerning);
        Assert.Equal(-40, kerning.GetAdjustment(1, 2)); // A followed by B
        Assert.Equal(0, kerning.GetAdjustment(2, 1));    // B followed by A: no pair
        Assert.Equal(0, kerning.GetAdjustment(1, 3));
        Assert.Equal(0, kerning.GetAdjustment(999, 2));  // out-of-range glyph
    }

    [Fact]
    public void Shape_AppliesKerningToWidthAndOperator()
    {
        var font = PdfFont.Parse(SyntheticFont.Build());

        var shaped = font.Shape("AB");

        Assert.Equal(1160, shaped.Width); // 600 + 600 - 40 kern
        Assert.Equal(-40, shaped.Glyphs[0].KernAfter);
        Assert.Equal("[<0001> 40 <0002>] TJ", shaped.ToTextOperator());
    }

    [Fact]
    public void Shape_UnkernedTextUsesPlainTj()
    {
        var font = PdfFont.Parse(SyntheticFont.Build());

        var shaped = font.Shape("BA"); // no kern pair in this direction

        Assert.Equal("<00020001> Tj", shaped.ToTextOperator());
    }

    [Fact]
    public void Arial_KernsAVPair()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "arial.ttf");
        if (!File.Exists(path))
        {
            return;
        }

        var font = SfntFont.Parse(File.ReadAllBytes(path));
        var kerning = GposKerning.TryCreate(font);
        if (kerning is null)
        {
            return; // some Arial builds ship kerning in the legacy 'kern' table only
        }

        // 'A' followed by 'V' is the canonical negative kern pair.
        var adjustment = kerning.GetAdjustment(font.MapCodepoint('A'), font.MapCodepoint('V'));

        Assert.True(adjustment < 0, $"Expected negative AV kerning, got {adjustment}.");
    }

    [Fact]
    public void BuiltTable_KernsTheSyntheticPair()
    {
        var kerning = GposKerning.TryCreate(GposBytes.Build(lookupIndexCount: 1, subtableEntryCount: 1));

        Assert.NotNull(kerning);
        Assert.Equal(1, kerning.SubtableCount);
        Assert.Equal(-40, kerning.GetAdjustment(1, 2));
    }

    [Fact]
    public void ReusedLookupAndSubtableOffsets_AreCountedOnce()
    {
        // 3,000 lookup indices that all reach the same lookup, which lists the same subtable 3,000 times.
        var gpos = GposBytes.Build(lookupIndexCount: 3000, subtableEntryCount: 3000);

        var kerning = GposKerning.TryCreate(gpos);

        Assert.NotNull(kerning);
        Assert.Equal(1, kerning.SubtableCount);
        Assert.Equal(-40, kerning.GetAdjustment(1, 2));
    }

    [Fact]
    public void ExactlyMaxSubtables_KeepsKerning()
    {
        var gpos = GposBytes.Build(lookupIndexCount: 1, subtableEntryCount: GposKerning.MaxSubtables, distinctSubtables: true);

        var kerning = GposKerning.TryCreate(gpos);

        Assert.NotNull(kerning);
        Assert.Equal(GposKerning.MaxSubtables, kerning.SubtableCount);
        Assert.Equal(-40, kerning.GetAdjustment(1, 2));
    }

    [Fact]
    public void MoreThan4096DistinctSubtables_DisableKerning()
    {
        var gpos = GposBytes.Build(lookupIndexCount: 1, subtableEntryCount: 4097, distinctSubtables: true);

        Assert.Null(GposKerning.TryCreate(gpos));
    }

    [Fact]
    public void ExtensionOffsetPastTheTable_IsIgnored()
    {
        // A type-9 lookup whose extension points 2 GB away: offset arithmetic must not wrap into the table.
        var extension = new BigEndianBuilder().U16(1).U16(2).U32(0x7FFFFFF0).ToArray();

        Assert.Null(GposKerning.TryCreate(GposBytes.OneLookup(9, [8], extension)));
    }

    [Fact]
    public void ExtensionSubtablesReachingOneSubtable_AreCountedOnce()
    {
        // Two extension subtables (at 10 and 18) that both wrap the PairPos subtable at 26.
        var body = new BigEndianBuilder()
            .U16(1).U16(2).U32(16)
            .U16(1).U16(2).U32(8)
            .Bytes(GposBytes.PairPosFormat1())
            .ToArray();

        var kerning = GposKerning.TryCreate(GposBytes.OneLookup(9, [10, 18], body));

        Assert.NotNull(kerning);
        Assert.Equal(1, kerning.SubtableCount);
        Assert.Equal(-40, kerning.GetAdjustment(1, 2));
    }

    [Fact]
    public void SharedKernFeatureTable_IsReadOnce()
    {
        // 1,000 'kern' records naming one feature table of 300 lookup indices: read once, well inside the read budget.
        var b = new BigEndianBuilder().U16(1).U16(0).U16(0).U16(10);
        const int records = 1000, indices = 300;
        var featureTable = 2 + (6 * records);
        var lookupList = 10 + featureTable + 4 + (2 * indices);
        b.U16(lookupList).U16(records);
        for (var i = 0; i < records; i++)
        {
            b.U32(0x6B65726E).U16(featureTable);
        }

        b.U16(0).U16(indices);
        for (var i = 0; i < indices; i++)
        {
            b.U16(i);
        }

        b.U16(indices);
        for (var i = 0; i < indices; i++)
        {
            b.U16(2 + (2 * indices));
        }

        b.U16(2).U16(0).U16(1).U16(8).Bytes(GposBytes.PairPosFormat1());

        var kerning = GposKerning.TryCreate(b.ToArray());

        Assert.NotNull(kerning);
        Assert.Equal(1, kerning.SubtableCount);
    }

    [Fact]
    public void OverlappingFeatureTables_StopAtTheReadBudget()
    {
        // 5,000 'kern' records at distinct but overlapping offsets inside a run of 0xFF bytes: each reads as a
        // feature table listing 65,535 lookup indices, and no two share an offset.
        const int records = 5000;
        var featureList = new BigEndianBuilder().U16(records);
        for (var i = 0; i < records; i++)
        {
            featureList.U32(0x6B65726E).U16(40000 + i);
        }

        var padding = 40000 - featureList.Length;
        featureList.Bytes(new byte[padding]);
        featureList.Bytes(Enumerable.Repeat((byte)0xFF, records + 4 + (2 * 65535)).ToArray());
        var gpos = new BigEndianBuilder().U16(1).U16(0).U16(0).U16(10).U16(10 + featureList.Length)
            .Bytes(featureList.ToArray())
            .U16(0)
            .ToArray();

        var stopwatch = Stopwatch.StartNew();
        var kerning = GposKerning.TryCreate(gpos);
        stopwatch.Stop();

        Assert.Null(kerning);
        Assert.True(stopwatch.ElapsedMilliseconds < 300, $"TryCreate took {stopwatch.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void Format2Coverage_FindsGlyphsInEveryRange()
    {
        var kerning = GposKerning.TryCreate(GposBytes.OneLookup(2, [8], CoverageFormat2Subtable(sorted: true)));

        Assert.NotNull(kerning);
        foreach (var left in new ushort[] { 10, 11, 12, 20, 30, 31 })
        {
            Assert.Equal(-40, kerning.GetAdjustment(left, 2));
        }

        foreach (var left in new ushort[] { 0, 9, 13, 19, 21, 29, 32, 1000 })
        {
            Assert.Equal(0, kerning.GetAdjustment(left, 2));
        }
    }

    [Fact]
    public void UnsortedFormat2Coverage_DropsTheSubtable()
    {
        Assert.Null(GposKerning.TryCreate(GposBytes.OneLookup(2, [8], CoverageFormat2Subtable(sorted: false))));
    }

    [Fact]
    public void Format2ClassDefinitions_FindGlyphsInEveryRange()
    {
        var kerning = GposKerning.TryCreate(GposBytes.OneLookup(2, [8], ClassFormat2Subtable(sorted: true)));

        Assert.NotNull(kerning);
        Assert.Equal(-30, kerning.GetAdjustment(5, 2));
        Assert.Equal(-30, kerning.GetAdjustment(6, 2));
        Assert.Equal(-30, kerning.GetAdjustment(10, 2));
        Assert.Equal(0, kerning.GetAdjustment(7, 2));
        Assert.Equal(0, kerning.GetAdjustment(10, 3));
    }

    [Fact]
    public void UnsortedFormat2ClassDefinitions_DropTheSubtable()
    {
        Assert.Null(GposKerning.TryCreate(GposBytes.OneLookup(2, [8], ClassFormat2Subtable(sorted: false))));
    }

    [Fact]
    public void ManySubtablesWithLargeFormat2Coverage_StayFastPerPair()
    {
        // 1,024 PairPos subtables sharing one coverage of 8,000 ranges (the even glyphs 0..15998) and one PairSet.
        const int subtables = 1024, ranges = 8000;
        var entries = new int[subtables];
        var body = new BigEndianBuilder();
        var bodyStart = 6 + (2 * subtables);
        for (var i = 0; i < subtables; i++)
        {
            entries[i] = bodyStart + (12 * i);
            var coverage = (12 * subtables) - (12 * i);
            body.U16(1).U16(coverage).U16(0x0004).U16(0).U16(1).U16(coverage + 4 + (6 * ranges));
        }

        body.U16(2).U16(ranges);
        for (var r = 0; r < ranges; r++)
        {
            body.U16(2 * r).U16(2 * r).U16(r);
        }

        body.U16(1).U16(2).S16(-40);

        var kerning = GposKerning.TryCreate(GposBytes.OneLookup(2, entries, body.ToArray()));
        Assert.NotNull(kerning);
        Assert.Equal(subtables, kerning.SubtableCount);
        Assert.Equal(-40, kerning.GetAdjustment(0, 2));

        // Odd glyphs are not covered, so every pair consults all 1,024 subtables.
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 200; i++)
        {
            Assert.Equal(0, kerning.GetAdjustment((ushort)((2 * i) + 1), 2));
        }

        stopwatch.Stop();
        Assert.True(stopwatch.ElapsedMilliseconds < 1500, $"200 lookups took {stopwatch.ElapsedMilliseconds} ms.");
    }

    /// <summary>PairPos format 1 with a format-2 coverage of glyphs 10-12, 20 and 30-31; every pair (x, gid 2) kerns -40.</summary>
    private static byte[] CoverageFormat2Subtable(bool sorted)
    {
        var b = new BigEndianBuilder().U16(1).U16(22).U16(0x0004).U16(0).U16(6);
        for (var i = 0; i < 6; i++)
        {
            b.U16(44);
        }

        b.U16(2).U16(3);
        if (sorted)
        {
            b.U16(10).U16(12).U16(0).U16(20).U16(20).U16(3);
        }
        else
        {
            b.U16(20).U16(20).U16(3).U16(10).U16(12).U16(0);
        }

        b.U16(30).U16(31).U16(4);
        return b.U16(1).U16(2).S16(-40).ToArray();
    }

    /// <summary>PairPos format 2: class 1 = glyphs 5-6 and 10 (format 2), class 2 = glyph 2; the pair (1, 1) kerns -30.</summary>
    private static byte[] ClassFormat2Subtable(bool sorted)
    {
        var b = new BigEndianBuilder()
            .U16(2).U16(24).U16(0x0004).U16(0).U16(34).U16(50).U16(2).U16(2)
            .S16(0).S16(0).S16(0).S16(-30)
            .U16(2).U16(1).U16(5).U16(10).U16(0)
            .U16(2).U16(2);
        if (sorted)
        {
            b.U16(5).U16(6).U16(1).U16(10).U16(10).U16(1);
        }
        else
        {
            b.U16(10).U16(10).U16(1).U16(5).U16(6).U16(1);
        }

        return b.U16(2).U16(1).U16(2).U16(2).U16(1).ToArray();
    }

    /// <summary>
    /// A minimal GPOS table: one 'kern' feature listing lookup indices 0..n-1, a LookupList whose n slots all point
    /// at one pair-adjustment lookup, and one PairPos format 1 subtable kerning (gid 1, gid 2) by -40.
    /// </summary>
    private static class GposBytes
    {
        private const int FeatureListOffset = 10;

        /// <param name="lookupIndexCount">How many lookup indices the 'kern' feature lists (all reach the same lookup).</param>
        /// <param name="subtableEntryCount">How many subtable offsets the lookup lists.</param>
        /// <param name="distinctSubtables">
        /// False: every entry points at the one PairPos subtable. True: every entry points at its own well-formed
        /// PairPos subtable (all kern the same pair).
        /// </param>
        public static byte[] Build(int lookupIndexCount, int subtableEntryCount, bool distinctSubtables = false)
        {
            var featureListSize = 2 + 6 + 4 + (2 * lookupIndexCount);
            var lookupListOffset = FeatureListOffset + featureListSize;
            var lookupOffset = 2 + (2 * lookupIndexCount); // relative to the LookupList
            var subtableOffset = 6 + (2 * subtableEntryCount); // relative to the lookup

            var b = new BigEndianBuilder()
                .U16(1).U16(0)          // version 1.0
                .U16(0)                 // ScriptList (unused)
                .U16(FeatureListOffset)
                .U16(lookupListOffset);

            // FeatureList: one 'kern' record, the feature table right after it.
            b.U16(1).U32(0x6B65726E).U16(8);
            b.U16(0).U16(lookupIndexCount);
            for (var i = 0; i < lookupIndexCount; i++)
            {
                b.U16(i);
            }

            // LookupList: every slot points at the same lookup.
            b.U16(lookupIndexCount);
            for (var i = 0; i < lookupIndexCount; i++)
            {
                b.U16(lookupOffset);
            }

            // Lookup: type 2 (pair adjustment), no flags.
            b.U16(2).U16(0).U16(subtableEntryCount);
            for (var i = 0; i < subtableEntryCount; i++)
            {
                b.U16(distinctSubtables ? subtableOffset + (12 * i) : subtableOffset);
            }

            if (!distinctSubtables)
            {
                return b.Bytes(PairPosFormat1()).ToArray();
            }

            // 12-byte PairPos headers that share one coverage [gid 1] and one PairSet (gid 2, -40) after them.
            for (var i = 0; i < subtableEntryCount; i++)
            {
                var coverage = 12 * (subtableEntryCount - i);
                b.U16(1).U16(coverage).U16(0x0004).U16(0).U16(1).U16(coverage + 6);
            }

            return b.U16(1).U16(1).U16(1).U16(1).U16(2).S16(-40).ToArray();
        }

        /// <summary>
        /// One 'kern' feature (lookup index 0) and one lookup of <paramref name="lookupType"/> whose subtable offsets
        /// are <paramref name="entries"/> (relative to the lookup); <paramref name="body"/> follows the entries, at
        /// lookup offset 6 + 2 x entries.
        /// </summary>
        public static byte[] OneLookup(int lookupType, int[] entries, byte[] body)
        {
            var b = new BigEndianBuilder()
                .U16(1).U16(0).U16(0).U16(FeatureListOffset).U16(24)
                .U16(1).U32(0x6B65726E).U16(8)
                .U16(0).U16(1).U16(0)
                .U16(1).U16(4)
                .U16(lookupType).U16(0).U16(entries.Length);
            foreach (var entry in entries)
            {
                b.U16(entry);
            }

            return b.Bytes(body).ToArray();
        }

        /// <summary>PairPos format 1: coverage [gid 1] at 12, one PairSet at 18 kerning gid 2 by -40 (XAdvance only).</summary>
        public static byte[] PairPosFormat1() => new BigEndianBuilder()
            .U16(1).U16(12).U16(0x0004).U16(0).U16(1).U16(18)
            .U16(1).U16(1).U16(1)
            .U16(1).U16(2).S16(-40)
            .ToArray();
    }
}
