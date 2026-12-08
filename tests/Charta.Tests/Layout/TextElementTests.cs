using Charta.Fonts;
using Charta.Layout;
using Charta.Layout.Elements;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Layout;

public class TextElementTests
{
    // Synthetic font: every mapped glyph advances 600/1000 em; space is unmapped (.notdef, 500/1000).
    // At size 10: mapped char = 6pt, space = 5pt. Line height = (800 + 200) / 1000 × 10 = 10pt.
    private static TextStyle Style(double size = 10) => new()
    {
        Fonts = new FontChain(PdfFont.Parse(SyntheticFont.Build())),
        FontSize = size,
    };

    [Fact]
    public void Measure_SingleLine_UsesNaturalWidth()
    {
        var text = new TextElement("ABC", Style());

        var result = text.Measure(LayoutTestHelpers.Constraints(200, 100));

        Assert.Equal(LayoutVerdict.Complete, result.Verdict);
        Assert.Equal(10, result.Size.Height, 3);
        Assert.Equal(17.6, result.Size.Width, 1); // 3 glyphs × 6pt minus the A→B kern (0.4pt at size 10)
    }

    [Fact]
    public void Measure_WrapsAtWordBoundaries()
    {
        // "AB AB AB": word 12pt (kerned: 11.6), space 5pt. Width 30 → two words per line.
        var text = new TextElement("AB AB AB", Style());

        var result = text.Measure(LayoutTestHelpers.Constraints(30, 100));

        Assert.Equal(LayoutVerdict.Complete, result.Verdict);
        Assert.Equal(20, result.Size.Height, 3); // two lines
    }

    [Fact]
    public void Measure_HardLineBreaks()
    {
        var text = new TextElement("AB\nAB\nAB", Style());

        var result = text.Measure(LayoutTestHelpers.Constraints(500, 100));

        Assert.Equal(30, result.Size.Height, 3);
    }

    [Fact]
    public void Pagination_DrawsLinesAcrossPages()
    {
        var text = new TextElement("AB\nAB\nAB\nAB\nAB", Style()); // 5 lines à 10pt
        var constraints = LayoutTestHelpers.Constraints(500, 25); // 2 lines per page
        var context = LayoutTestHelpers.CreateContext();

        var first = text.Measure(constraints);
        Assert.Equal(LayoutVerdict.Partial, first.Verdict);
        Assert.Equal(20, first.Size.Height, 3);
        text.Draw(context, new LayoutRect(0, 0, 500, 20));

        var second = text.Measure(constraints);
        Assert.Equal(LayoutVerdict.Partial, second.Verdict);
        text.Draw(context, new LayoutRect(0, 0, 500, 20));

        var third = text.Measure(constraints);
        Assert.Equal(LayoutVerdict.Complete, third.Verdict);
        Assert.Equal(10, third.Size.Height, 3); // one line left
        text.Draw(context, new LayoutRect(0, 0, 500, 10));

        Assert.Equal(LayoutVerdict.Complete, text.Measure(constraints).Verdict);
        Assert.Equal(0, text.Measure(constraints).Size.Height);
    }

    [Fact]
    public void Measure_NoRoomForOneLine_ReportsEmpty()
    {
        var text = new TextElement("AB", Style());

        Assert.Equal(LayoutVerdict.Empty, text.Measure(LayoutTestHelpers.Constraints(500, 5)).Verdict);
    }

    [Fact]
    public void Measure_NoBreakSpacePreventsWrapping()
    {
        // U+00A0 is class GL: "AB AB" has no break opportunity, unlike "AB AB".
        var glued = new TextElement("AB\u00A0AB", Style());
        var spaced = new TextElement("AB AB", Style());

        Assert.Equal(10, glued.Measure(LayoutTestHelpers.Constraints(20, 100)).Size.Height, 3);   // one (overflowing) line
        Assert.Equal(20, spaced.Measure(LayoutTestHelpers.Constraints(20, 100)).Size.Height, 3);  // wraps to two
    }

    [Fact]
    public void DrawText_WithSkew_EmitsShearedTextMatrix()
    {
        var context = LayoutTestHelpers.CreateContext();
        var font = PdfFont.Parse(SyntheticFont.Build());

        context.DrawText(font, font.ShapeRun("AB", ShaperDirection.LeftToRight), 10, 26, 12, LayoutColor.Black, 0, DrawingContext.SyntheticItalicSkew);

        var content = context.GetContent();
        Assert.Contains("1 0 0.212557 1 10 774 Tm", content, StringComparison.Ordinal);
        Assert.DoesNotContain("Td", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Measure_BreaksAfterHyphen()
    {
        // '-' is class HY: a break opportunity exists after it even without spaces.
        var text = new TextElement("AB-AB", Style());

        var result = text.Measure(LayoutTestHelpers.Constraints(20, 100));

        Assert.Equal(20, result.Size.Height, 3); // two lines: "AB-" / "AB"
    }

    [Fact]
    public void Draw_EmitsTextOperators()
    {
        var context = LayoutTestHelpers.CreateContext();
        var text = new TextElement("AB", Style(size: 20));

        text.Measure(LayoutTestHelpers.Constraints(500, 100));
        text.Draw(context, new LayoutRect(10, 10, 500, 20));

        var content = context.GetContent();
        Assert.Contains("BT", content, StringComparison.Ordinal);
        Assert.Contains("/F1 20 Tf", content, StringComparison.Ordinal);
        // Baseline: y(10) + ascent(0.8 × 20 = 16) → PDF y = 800 - 26 = 774.
        Assert.Contains("10 774 Td", content, StringComparison.Ordinal);
        Assert.Contains("TJ", content, StringComparison.Ordinal); // A→B kern pair emits a TJ array
    }

    [Fact]
    public void ManySpans_MeasureInLinearTime()
    {
        FontManager.RegisterFont(SyntheticFont.Build());
        var document = Document.Create(doc => doc.Page(page => page.Content().Text(text =>
        {
            for (var i = 0; i < 40_000; i++)
            {
                var span = text.Span("x ");
                if (i % 2 == 1)
                {
                    span.Bold();
                }
            }
        })));

        document.GeneratePdf(Stream.Null); // warm-up

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = document.GeneratePdf(Stream.Null);
        stopwatch.Stop();

        Assert.True(result.PageCount >= 1);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"40,000 spans took {stopwatch.Elapsed}.");
    }

    [Fact]
    public void ManySpans_SliceLikeOneSpan()
    {
        // The same text split into many spans of one style must break into the same lines.
        var style = Style();
        var whole = new TextElement(string.Concat(Enumerable.Repeat("AB ", 200)), style);
        var pieces = new TextElement(
            [.. Enumerable.Range(0, 600).Select(i => new StyledSpan(i % 3 == 0 ? "AB" : i % 3 == 1 ? string.Empty : " ", style))]);

        var expected = whole.Measure(LayoutTestHelpers.Constraints(100, double.PositiveInfinity));
        var actual = pieces.Measure(LayoutTestHelpers.Constraints(100, double.PositiveInfinity));

        Assert.Equal(expected.Size.Height, actual.Size.Height, 3);
        Assert.Equal(expected.Size.Width, actual.Size.Width, 3);
    }
}
