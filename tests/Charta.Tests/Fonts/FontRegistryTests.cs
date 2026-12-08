using Charta.FontDiscovery;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Fonts;

public class FontRegistryTests
{
    [Fact]
    public void Scanner_ReadsFamilyStyleAndOutlineFlavor()
    {
        var faces = FontScanner.Scan(SyntheticFont.Build());

        var face = Assert.Single(faces);
        Assert.Equal("Charta Test", face.FamilyName);
        Assert.Equal("ChartaTest", face.PostScriptName);
        Assert.False(face.IsBold);
        Assert.False(face.IsItalic);
        Assert.Equal(400, face.Weight);
        Assert.True(face.HasTrueTypeOutlines);
    }

    [Fact]
    public void Scanner_ReadsItalicFromMacStyle()
    {
        Assert.True(Assert.Single(FontScanner.Scan(SyntheticFont.Build(italic: true))).IsItalic);
        Assert.False(Assert.Single(FontScanner.Scan(SyntheticFont.Build())).IsItalic);
    }

    [Fact]
    public void Scanner_ReadsWeightClassFromOs2()
    {
        var face = Assert.Single(FontScanner.Scan(SyntheticFont.Build(weightClass: 600)));

        Assert.Equal(600, face.Weight);
    }

    [Fact]
    public void Scanner_ReturnsEmptyForGarbage()
    {
        Assert.Empty(FontScanner.Scan(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
        Assert.Empty(FontScanner.Scan(Array.Empty<byte>()));
    }

    [Fact]
    public void Registry_ResolvesRegisteredFamily_CaseInsensitive()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(SyntheticFont.Build());

        var face = registry.Resolve("charta test");

        Assert.NotNull(face);
        Assert.Equal("ChartaTest", face.PostScriptName);
        Assert.False(face.Load().IsEmpty);
    }

    [Fact]
    public void Registry_ReturnsNullForUnknownFamily()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(SyntheticFont.Build());

        Assert.Null(registry.Resolve("No Such Family"));
    }

    [Fact]
    public void Registry_PrefersStyleMatch_FallsBackAcrossStyles()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(SyntheticFont.Build());

        // Only a regular face exists; a bold request still resolves to it rather than failing.
        var face = registry.Resolve("Charta Test", weight: 700);

        Assert.NotNull(face);
        Assert.False(face.IsBold);
    }

    [Fact]
    public void Registry_ResolvesSemiBold_WhenThatWeightIsRegistered()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(SyntheticFont.Build());                     // weight 400
        registry.Register(SyntheticFont.Build(weightClass: 600));     // weight 600
        registry.Register(SyntheticFont.Build(weightClass: 700));     // weight 700

        var semiBold = registry.Resolve("Charta Test", weight: 600);

        Assert.NotNull(semiBold);
        Assert.Equal(600, semiBold.Weight);
    }

    [Fact]
    public void Registry_FallsBackToNearestWeight_WhenSemiBoldMissing()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(SyntheticFont.Build());                     // weight 400
        registry.Register(SyntheticFont.Build(weightClass: 700));     // weight 700

        // No 600 face exists; 700 is nearer to 600 than 400, so it wins.
        var face = registry.Resolve("Charta Test", weight: 600);

        Assert.NotNull(face);
        Assert.Equal(700, face.Weight);
    }

    [Fact]
    public void Registry_FindsSystemFontsWhenAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var registry = new FontRegistry();

        var regular = registry.Resolve("Arial");
        var bold = registry.Resolve("Arial", weight: 700);

        Assert.NotNull(regular);
        Assert.False(regular.IsBold);
        Assert.NotNull(bold);
        Assert.True(bold.IsBold);
        Assert.NotNull(regular.Path);
    }

    [Fact]
    public void Unregister_RemovesAFamily()
    {
        const string family = "Charta Unregister Test";
        FontManager.RegisterFont(SyntheticFont.Build(familyName: family));

        try
        {
            Assert.True(FontManager.Unregister("charta unregister test"));
            Assert.Null(FontManager.Resolve(family, 400, italic: false));
            Assert.False(FontManager.Unregister(family));
        }
        finally
        {
            FontManager.Unregister(family);
        }
    }

    [Fact]
    public void Unregister_ClearsCachedResolution_AndReRegisterRestoresIt()
    {
        const string family = "Charta Unregister Cache Test";
        var font = SyntheticFont.Build(familyName: family);
        FontManager.RegisterFont(font);

        try
        {
            Assert.NotNull(FontManager.ResolveCovering([family], 'A', 400, italic: false));

            Assert.True(FontManager.Unregister(family));
            Assert.Null(FontManager.ResolveCovering([family], 'A', 400, italic: false));

            FontManager.RegisterFont(font);
            var restored = FontManager.ResolveCovering([family], 'A', 400, italic: false);
            Assert.NotNull(restored);
            Assert.Equal(family, restored.FamilyName);
        }
        finally
        {
            FontManager.Unregister(family);
        }
    }

    [Fact]
    public void Registry_Unregister_LeavesOtherFamiliesRegistered()
    {
        var registry = new FontRegistry(useSystemFonts: false);
        registry.Register(SyntheticFont.Build());
        registry.Register(SyntheticFont.Build(weightClass: 700));
        registry.Register(SyntheticFont.Build(familyName: "Charta Other"));

        Assert.True(registry.Unregister("Charta Test"));

        Assert.Null(registry.Resolve("Charta Test"));
        Assert.Null(registry.Resolve("Charta Test", weight: 700));
        Assert.NotNull(registry.Resolve("Charta Other"));
    }

    [Fact]
    public void SystemScan_SkipsUnreadableSubdirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("charta-fontscan");
        var locked = Path.Combine(root.FullName, "locked");
        try
        {
            File.WriteAllBytes(Path.Combine(root.FullName, "visible.ttf"), SyntheticFont.Build());
            Directory.CreateDirectory(locked);
            File.WriteAllBytes(Path.Combine(locked, "hidden.ttf"), SyntheticFont.Build(familyName: "Charta Hidden"));
            File.SetUnixFileMode(locked, UnixFileMode.None);

            var faces = FontRegistry.ScanDirectories([root.FullName]);

            Assert.Contains(faces, face => face.FamilyName == "Charta Test");
        }
        finally
        {
            if (Directory.Exists(locked))
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void SystemScan_FindsLinkedFontFiles_ButDoesNotFollowLinkedDirectories()
    {
        var temp = Directory.CreateTempSubdirectory("charta-fontlinks");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(temp.FullName, "root")).FullName;
            var elsewhere = Directory.CreateDirectory(Path.Combine(temp.FullName, "elsewhere")).FullName;
            var target = Path.Combine(temp.FullName, "target.ttf");
            File.WriteAllBytes(target, SyntheticFont.Build(familyName: "Charta Linked File"));
            File.WriteAllBytes(Path.Combine(elsewhere, "inside.ttf"), SyntheticFont.Build(familyName: "Charta Linked Directory"));

            try
            {
                File.CreateSymbolicLink(Path.Combine(root, "linked.ttf"), target);
                Directory.CreateSymbolicLink(Path.Combine(root, "linked-dir"), elsewhere);
                Directory.CreateSymbolicLink(Path.Combine(root, "loop"), root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return; // creating links needs a privilege this machine does not grant
            }

            var faces = FontRegistry.ScanDirectories([root]);

            Assert.Single(faces, face => face.FamilyName == "Charta Linked File");
            Assert.DoesNotContain(faces, face => face.FamilyName == "Charta Linked Directory");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void SystemScan_StopsAtTheRecursionDepthLimit()
    {
        var temp = Directory.CreateTempSubdirectory("charta-fontdepth");
        try
        {
            var directory = temp.FullName;
            for (var depth = 1; depth <= 40; depth++)
            {
                directory = Directory.CreateDirectory(Path.Combine(directory, "d")).FullName;
                if (depth == 5)
                {
                    File.WriteAllBytes(Path.Combine(directory, "shallow.ttf"), SyntheticFont.Build(familyName: "Charta Shallow"));
                }
            }

            File.WriteAllBytes(Path.Combine(directory, "deep.ttf"), SyntheticFont.Build(familyName: "Charta Deep"));

            var faces = FontRegistry.ScanDirectories([temp.FullName]);

            Assert.Contains(faces, face => face.FamilyName == "Charta Shallow");
            Assert.DoesNotContain(faces, face => face.FamilyName == "Charta Deep");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
