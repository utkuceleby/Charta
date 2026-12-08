using System.Diagnostics;
using System.Text;
using Charta;
using Charta.Html;
using Charta.Smoke;
using Xunit;

namespace Charta.Html.Tests;

public sealed class ImageSourceTests : IDisposable
{
    private const string Embedded = "/Subtype /Image";

    private static readonly byte[] Png = PngFixtures.Build(
        2, 2, 8, colorType: 2, [255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255]);

    private readonly string _root;
    private readonly string _site;
    private readonly string _secret;

    public ImageSourceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "charta-img-" + Guid.NewGuid().ToString("N"));
        _site = Path.Combine(_root, "site");
        Directory.CreateDirectory(Path.Combine(_site, "img"));
        File.WriteAllBytes(Path.Combine(_site, "img", "ok.png"), Png);
        _secret = Path.Combine(_root, "secret.png");
        File.WriteAllBytes(_secret, Png);
    }

    public void Dispose()
    {
        try
        {
            // Links are removed first so deleting the tree never follows them.
            foreach (var entry in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories))
            {
                if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                {
                    if (Directory.Exists(entry))
                    {
                        Directory.Delete(entry);
                    }
                    else
                    {
                        File.Delete(entry);
                    }
                }
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private (string Pdf, List<string> Unsupported) Render(
        string src,
        string? basePath = "",
        Func<string, byte[]?>? resolver = null)
    {
        var unsupported = new List<string>();
        var options = new HtmlRenderOptions
        {
            BasePath = basePath == "" ? _site : basePath,
            ResourceResolver = resolver,
            OnUnsupported = unsupported.Add,
        };
        var html = $"<img src=\"{src.Replace("\"", "&quot;", StringComparison.Ordinal)}\">";
        var document = Document.Create(doc => doc.Page(page => page.Content().Html(html, options)));

        using var buffer = new MemoryStream();
        document.GeneratePdf(buffer, new PdfSaveOptions { Compress = false });
        return (Encoding.Latin1.GetString(buffer.ToArray()), unsupported);
    }

    private void AssertNotRead(string src, string? basePath = "")
    {
        var (pdf, unsupported) = Render(src, basePath);
        Assert.DoesNotContain(Embedded, pdf, StringComparison.Ordinal);
        Assert.Contains(unsupported, m => m.StartsWith("could not load <img", StringComparison.Ordinal));
    }

    private void AssertLoaded(string src, string? basePath = "")
    {
        var (pdf, unsupported) = Render(src, basePath);
        Assert.Contains(Embedded, pdf, StringComparison.Ordinal);
        Assert.Empty(unsupported);
    }

    [Fact]
    public void TraversalOutOfBasePath_IsNotRead()
    {
        AssertNotRead("../secret.png");
        AssertNotRead("img/../../secret.png");
        if (OperatingSystem.IsWindows())
        {
            AssertNotRead(@"..\secret.png");
        }
    }

    [Fact]
    public void AbsolutePath_IsNotRead()
    {
        AssertNotRead(_secret);
        AssertNotRead(_secret.Replace('\\', '/'));
        if (OperatingSystem.IsWindows())
        {
            // Drive-relative: "C:secret.png" resolves against the current directory of drive C.
            AssertNotRead(_secret[..2] + Path.GetFileName(_secret));
        }
    }

    [Fact]
    public void FileUriAndDevicePaths_AreNotRead()
    {
        AssertNotRead(new Uri(_secret).AbsoluteUri);
        AssertNotRead("file:///" + _secret);
        AssertNotRead("img/ok.png:stream");
        if (OperatingSystem.IsWindows())
        {
            AssertNotRead(@"\\?\" + _secret);
            AssertNotRead(@"\\.\" + _secret);
            AssertNotRead(@"\\?\UNC\127.0.0.1\share\x.png");
        }
    }

    [Fact]
    public void UncPath_IsNotRead()
    {
        foreach (var src in new[] { @"\\127.0.0.1\share\x.png", "//127.0.0.1/share/x.png", @"\\localhost\C$\x.png" })
        {
            // Refused by its form alone, before any file system or network access.
            Assert.Null(ContainedFileReader.Resolve(_site, src));
            AssertNotRead(src);
        }

        if (OperatingSystem.IsWindows())
        {
            // Through the administrative share, when this machine exposes one, the file is reachable.
            var share = @"\\localhost\" + _secret[0] + "$" + _secret[2..];
            if (File.Exists(share))
            {
                AssertNotRead(share);
            }
        }
    }

    [Fact]
    public void DeviceNamesAndWebUrls_AreNotRead()
    {
        foreach (var src in new[] { "CON", "CONIN$", "NUL", "img/NUL.png", "img/COM1", "https://example.com/x.png", "//example.com/x.png" })
        {
            AssertNotRead(src);
        }
    }

    [Fact]
    public void ExtendedLengthBasePath_StillContainsTraversal()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the \\?\ prefix exists only on Windows
        }

        var basePath = @"\\?\" + _site;
        AssertNotRead("../secret.png", basePath);
        AssertNotRead("img/../../secret.png", basePath);
        AssertLoaded("img/ok.png", basePath);
        AssertLoaded("img/../img/ok.png", basePath);
    }

    [Fact]
    public void WithoutBasePath_RelativePathIsNotRead()
    {
        // Relative to the current directory, which is where the file would be looked up if it were read.
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(_site, "img", "ok.png"));
        AssertNotRead(relative, basePath: null);
        AssertNotRead("ok.png", basePath: null);
    }

    [Fact]
    public void FileLargerThan50MB_IsNotRead()
    {
        using (var big = new FileStream(Path.Combine(_site, "img", "big.png"), FileMode.CreateNew))
        {
            big.SetLength(52_428_801);
        }

        AssertNotRead("img/big.png");
    }

    [Fact]
    public void FileOfExactly50MB_IsRead()
    {
        using (var limit = new FileStream(Path.Combine(_site, "img", "limit.png"), FileMode.CreateNew))
        {
            limit.SetLength(52_428_800);
        }

        // Zeros are not an image, so a file that was read is reported as undecodable.
        var (pdf, unsupported) = Render("img/limit.png");
        Assert.DoesNotContain(Embedded, pdf, StringComparison.Ordinal);
        Assert.Contains(unsupported, m => m.StartsWith("could not decode <img", StringComparison.Ordinal));
    }

    [Fact]
    public void ResolverBytesOver50MB_AreNotUsed()
    {
        var (pdf, unsupported) = Render("huge", resolver: _ => new byte[52_428_801]);
        Assert.DoesNotContain(Embedded, pdf, StringComparison.Ordinal);
        Assert.Contains(unsupported, m => m.StartsWith("could not load <img", StringComparison.Ordinal));

        (_, unsupported) = Render("limit", resolver: _ => new byte[52_428_800]);
        Assert.Contains(unsupported, m => m.StartsWith("could not decode <img", StringComparison.Ordinal));
    }

    [Fact]
    public void EmptyFile_IsNotRead()
    {
        File.WriteAllBytes(Path.Combine(_site, "img", "empty.png"), []);
        AssertNotRead("img/empty.png");
    }

    [Fact]
    public void Directory_IsNotRead()
    {
        AssertNotRead("img");
        AssertNotRead("img/");
    }

    [Fact]
    public void LinkOutOfBasePath_IsNotRead()
    {
        var link = Path.Combine(_site, "outside");
        if (OperatingSystem.IsWindows())
        {
            // A junction needs no privilege, unlike a directory symbolic link.
            var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{_root}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            })!;
            mklink.StandardOutput.ReadToEnd();
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, _root);
        }

        AssertNotRead("outside/secret.png");

        var fileLink = Path.Combine(_site, "img", "linked.png");
        try
        {
            File.CreateSymbolicLink(fileLink, _secret);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return; // file symbolic links need a privilege on Windows
        }

        AssertNotRead("img/linked.png");
    }

    [Fact]
    public void ResolverReceivesRawSource_AndNoFileIsRead()
    {
        var seen = new List<string>();
        byte[]? Resolve(string s)
        {
            seen.Add(s);
            return s == "logo" ? Png : null;
        }

        var (pdf, unsupported) = Render("logo", resolver: Resolve);
        Assert.Contains(Embedded, pdf, StringComparison.Ordinal);
        Assert.Empty(unsupported);

        (pdf, unsupported) = Render("img/ok.png", resolver: Resolve);
        Assert.DoesNotContain(Embedded, pdf, StringComparison.Ordinal);
        Assert.Contains(unsupported, m => m.StartsWith("could not load <img", StringComparison.Ordinal));
        Assert.Equal(["logo", "img/ok.png"], seen);
    }

    [Fact]
    public void ResolverIsNotCalledForDataUris()
    {
        var calls = 0;
        var (pdf, _) = Render("data:image/png;base64," + Convert.ToBase64String(Png), resolver: _ =>
        {
            calls++;
            return null;
        });

        Assert.Contains(Embedded, pdf, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ImageThatCannotBeDecoded_IsReportedNotThrown()
    {
        File.WriteAllBytes(Path.Combine(_site, "img", "bad.png"), Encoding.ASCII.GetBytes("GIF89a"));
        var notAnImage = "data:image/png;base64," + Convert.ToBase64String(Encoding.ASCII.GetBytes("not an image"));

        // A PNG signature followed by a cut-off IHDR chunk.
        var truncated = "data:image/png;base64," + Convert.ToBase64String(Png[..20]);

        foreach (var src in new[] { notAnImage, "img/bad.png", truncated })
        {
            var (pdf, unsupported) = Render(src);
            Assert.DoesNotContain(Embedded, pdf, StringComparison.Ordinal);
            Assert.Contains(unsupported, m => m.StartsWith("could not decode <img", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void RelativeImageForms_InsideBasePath_StillLoad()
    {
        var forms = new List<string> { "img/ok.png", "./img/ok.png", "img/../img/ok.png", "img//ok.png" };
        var bases = new List<string> { _site, _site + Path.DirectorySeparatorChar };
        if (OperatingSystem.IsWindows())
        {
            forms.Add(@"img\ok.png");
            forms.Add(@".\img\..\img\ok.png");
            forms.Add("IMG/OK.PNG");
            bases.Add(_site.ToUpperInvariant());
            bases.Add(_site.ToUpperInvariant() + "/");
        }

        foreach (var basePath in bases)
        {
            foreach (var src in forms)
            {
                AssertLoaded(src, basePath);
            }
        }
    }

    [Fact]
    public void RelativeBasePath_ResolvesAgainstCurrentDirectory()
    {
        var relativeBase = Path.GetRelativePath(Environment.CurrentDirectory, _site);
        AssertLoaded("img/ok.png", relativeBase);
    }

    [Fact]
    public void DriveRootBasePath_StillLoads()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // temporary directories sit below symbolic links on some Unix systems
        }

        var root = Path.GetPathRoot(_site)!;
        AssertLoaded(Path.GetRelativePath(root, Path.Combine(_site, "img", "ok.png")), root);
    }

    [Fact]
    public void OddDotSegments_DoNotEscapeBasePath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Windows path normalization trims trailing dots and spaces from segments
        }

        AssertNotRead(".. /secret.png");
        AssertNotRead("../. /secret.png");
        AssertNotRead("img/../.. /secret.png");
        AssertNotRead("img/.../../../secret.png");
    }

    [Fact]
    public void ImageFollowedByTotalPages_StillCountsPages()
    {
        var arialPath = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "arial.ttf")
            : null;
        if (arialPath is null || !File.Exists(arialPath))
        {
            return; // digits need a real font
        }

        FontManager.RegisterFontFile(arialPath);
        var html = "<img src=\"data:image/png;base64," + Convert.ToBase64String(Png) + "\">";

        string Generate(Action<ITextContentDescriptor> footer)
        {
            var document = Document.Create(doc => doc.Page(page =>
            {
                page.Content().Column(col =>
                {
                    col.Item().Html(html);
                    col.Item().Text(footer);
                });
            }));
            using var buffer = new MemoryStream();
            document.GeneratePdf(buffer, new PdfSaveOptions { Compress = false });
            return Encoding.Latin1.GetString(buffer.ToArray());
        }

        var counted = Generate(t => t.TotalPages().FontFamily("Arial"));
        var unresolved = Generate(t => t.Span("?").FontFamily("Arial"));
        Assert.NotEqual(unresolved, counted);
    }
}
