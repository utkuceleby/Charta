using System.Buffers.Binary;
using System.Text;
using Charta.FontDiscovery;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Fonts;

/// <summary><see cref="FontRegistry.ResolveCovering"/>: the first family in list order that has a glyph for the codepoint.</summary>
public class FontCoverageTests
{
    private static FontRegistry TwoFamilies()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(SyntheticFont.Build('A', familyName: "Family ABC")); // A, B, C
        registry.Register(SyntheticFont.Build('X', familyName: "Family XYZ")); // X, Y, Z
        return registry;
    }

    [Fact]
    public void ResolveCovering_FirstFamilyThatHasGlyph()
    {
        var registry = TwoFamilies();
        string[] families = ["Missing Family", "Family ABC", "Family XYZ"];

        Assert.Equal("Family XYZ", registry.ResolveCovering(families, 'Y', 400, false)?.FamilyName);
        Assert.Equal("Family ABC", registry.ResolveCovering(families, 'B', 400, false)?.FamilyName);
    }

    [Fact]
    public void ResolveCovering_ListOrderWins()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(SyntheticFont.Build('A', familyName: "First"));
        registry.Register(SyntheticFont.Build('A', familyName: "Second"));

        Assert.Equal("Second", registry.ResolveCovering(["Second", "First"], 'A', 400, false)?.FamilyName);
        Assert.Equal("First", registry.ResolveCovering(["First", "Second"], 'A', 400, false)?.FamilyName);
    }

    [Fact]
    public void ResolveCovering_NoFamilyCovers_ReturnsNull()
    {
        var registry = TwoFamilies();

        Assert.Null(registry.ResolveCovering(["Family ABC", "Family XYZ"], 'Q', 400, false));
        Assert.Null(registry.ResolveCovering([], 'A', 400, false));
    }

    [Fact]
    public void ResolveCovering_SeesFontsRegisteredAfterAnEarlierMiss()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        Assert.Null(registry.ResolveCovering(["Late"], 'X', 400, false));

        registry.Register(SyntheticFont.Build('X', familyName: "Late"));

        Assert.Equal("Late", registry.ResolveCovering(["Late"], 'X', 400, false)?.FamilyName);
    }

    [Fact]
    public void ResolveCovering_HonoursWeight()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(SyntheticFont.Build('A', weightClass: 400, familyName: "Weighted"));
        registry.Register(SyntheticFont.Build('A', weightClass: 700, familyName: "Weighted"));

        Assert.Equal(700, registry.ResolveCovering(["Weighted"], 'A', 700, false)?.Weight);
        Assert.Equal(400, registry.ResolveCovering(["Weighted"], 'A', 400, false)?.Weight);
    }

    [Fact]
    public void ResolveCovering_FamilyNameIsCaseInsensitive_AndSharesTheCacheEntry()
    {
        var registry = TwoFamilies();

        var upper = registry.ResolveCovering(["FAMILY ABC"], 'A', 400, false);
        var lower = registry.ResolveCovering(["family abc"], 'A', 400, false);

        Assert.Equal("Family ABC", upper?.FamilyName);
        Assert.Same(upper, lower);
        Assert.Equal(1, registry.CachedResolutionCount);
    }

    [Fact]
    public void ResolveCovering_CacheIsBounded()
    {
        var registry = TwoFamilies();

        for (var i = 0; i < 1000; i++)
        {
            _ = registry.ResolveCovering([$"Family {i}"], 'A', 400, false);
        }

        Assert.Equal(FontRegistry.ResolutionCacheCapacity, registry.CachedResolutionCount);
        Assert.Equal(256, FontRegistry.ResolutionCacheCapacity);
        Assert.Equal("Family ABC", registry.ResolveCovering(["Family ABC"], 'A', 400, false)?.FamilyName);
    }

    [Fact]
    public void ResolveCovering_CorruptFace_DoesNotCover_AndTheNextFamilyWins()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(WithoutHmtx(SyntheticFont.Build('A', familyName: "Broken")));
        registry.Register(SyntheticFont.Build('A', familyName: "Good"));

        Assert.Equal("Good", registry.ResolveCovering(["Broken", "Good"], 'A', 400, false)?.FamilyName);
        Assert.Null(registry.ResolveCovering(["Broken"], 'A', 400, false));
    }

    [Fact]
    public void ResolveCovering_FaceThatFailedToLoad_IsNotRetried()
    {
        var directory = Path.Combine(Path.GetTempPath(), "charta-coverage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "late.ttf");
            var bytes = SyntheticFont.Build('A', familyName: "Late File");
            File.WriteAllBytes(path, bytes);
            var registry = new FontRegistry(useSystemFonts: false);
            registry.Register(path);

            // The face's bytes are read again at parse time; with the file gone, the first load fails.
            File.Delete(path);
            Assert.Null(registry.ResolveCovering(["Late File"], 'A', 400, false));

            // The file is back, but the failure is remembered for the face: no second load or parse is attempted.
            File.WriteAllBytes(path, bytes);
            Assert.Null(registry.ResolveCovering(["Late File"], 'A', 400, false));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Renames the 'hmtx' table: discovery (name/head/OS/2) still sees the face, but a full parse fails.</summary>
    private static byte[] WithoutHmtx(byte[] font)
    {
        var patched = (byte[])font.Clone();
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(patched.AsSpan(4));
        for (var i = 0; i < numTables; i++)
        {
            var record = patched.AsSpan(12 + i * 16, 4);
            if (Encoding.ASCII.GetString(record) == "hmtx")
            {
                Encoding.ASCII.GetBytes("xxxx").CopyTo(record);
            }
        }

        return patched;
    }
}
