using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Fluent;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialSyntheticItalic
{
    public const string Name = "SyntheticItalic";
}

[Collection(SerialSyntheticItalic.Name)]
public sealed class SyntheticItalicTests : IDisposable
{
    private static readonly string[] Families = ["SI Upright", "SI Real", "SI Bold"];

    private static readonly PdfWriterOptions ClassicUncompressed = new()
    {
        XrefMode = XrefMode.Classic,
        CompressStreams = false,
    };

    public SyntheticItalicTests()
    {
        FontManager.RegisterFont(SyntheticFont.Build(familyName: "SI Upright"));
        FontManager.RegisterFont(SyntheticFont.Build(familyName: "SI Real"));
        FontManager.RegisterFont(SyntheticFont.Build(familyName: "SI Real", italic: true));
        FontManager.RegisterFont(SyntheticFont.Build(familyName: "SI Bold"));
        FontManager.RegisterFont(SyntheticFont.Build(familyName: "SI Bold", weightClass: 700));
    }

    public void Dispose()
    {
        foreach (var family in Families)
        {
            FontManager.Unregister(family);
        }
    }

    private static string Generate(Action<IContainer> content)
    {
        var document = Document.Create(doc => doc.Page(page => content(page.Content())));
        using var buffer = new MemoryStream();
        document.Generate(buffer, ClassicUncompressed, OverflowBehavior.Clip);
        return Encoding.ASCII.GetString(buffer.ToArray());
    }

    private static int Count(string text, string needle) =>
        Regex.Count(text, Regex.Escape(needle));

    [Fact]
    public void Italic_WithoutItalicFace_IsSkewed()
    {
        var pdf = Generate(c => c.Text("AB").FontFamily("SI Upright").Italic());

        Assert.Contains(" 0.212557 1 ", pdf, StringComparison.Ordinal);
        Assert.Contains("Tm", pdf, StringComparison.Ordinal);
    }

    [Fact]
    public void Italic_WithRealItalicFace_IsNotSkewed()
    {
        var pdf = Generate(c => c.Text("AB").FontFamily("SI Real").Italic());

        Assert.DoesNotContain("0.212557", pdf, StringComparison.Ordinal);
        Assert.Contains(" Td", pdf, StringComparison.Ordinal);
    }

    [Fact]
    public void RichText_OnlyItalicSpansAreSkewed()
    {
        var pdf = Generate(c => c.Text(t =>
        {
            t.Span("AB").FontFamily("SI Upright");
            t.Span("BA").FontFamily("SI Upright").Italic();
        }));

        Assert.Equal(1, Count(pdf, "0.212557 1 "));
        Assert.Equal(1, Count(pdf, " Td"));
    }

    [Fact]
    public void BoldItalic_WithoutItalicFace_SkewsBoldFace()
    {
        var pdf = Generate(c => c.Text(t =>
        {
            t.Span("AB").FontFamily("SI Bold").Bold().Italic();
            t.Span("BA").FontFamily("SI Bold");
        }));

        var skewed = Regex.Match(pdf, @"/(F\d+) [\d.]+ Tf\s+1 0 0\.212557 1 ");
        var upright = Regex.Match(pdf, @"/(F\d+) [\d.]+ Tf\s+[\d.]+ [\d.]+ Td");
        Assert.True(skewed.Success);
        Assert.True(upright.Success);
        Assert.NotEqual(skewed.Groups[1].Value, upright.Groups[1].Value); // bold face skewed, regular face upright
    }

    [Fact]
    public void UprightText_OutputUnchanged()
    {
        var pdf = Generate(c => c.Text("AB").FontFamily("SI Upright"));

        Assert.Contains(" Td", pdf, StringComparison.Ordinal);
        Assert.DoesNotContain("Tm", pdf, StringComparison.Ordinal);
    }
}
