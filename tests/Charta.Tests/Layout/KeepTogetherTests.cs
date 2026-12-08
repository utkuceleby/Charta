using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.Layout;
using Charta.Layout.Elements;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Layout;

public class KeepTogetherTests
{
    private static readonly LayoutRect PageBounds = new(0, 0, 100, 700);

    private static readonly PdfWriterOptions ClassicUncompressed = new()
    {
        XrefMode = XrefMode.Classic,
        CompressStreams = false,
    };

    static KeepTogetherTests() => FontManager.RegisterFont(SyntheticFont.Build());

    private static FixedElement[] Blocks(int count, double height) =>
        Enumerable.Range(0, count).Select(_ => new FixedElement(10, height)).ToArray();

    private static MeasureResult RunPage(Element element)
    {
        var measured = element.Measure(LayoutTestHelpers.PageConstraints(100, 700));
        element.Draw(LayoutTestHelpers.CreateContext(), PageBounds);
        return measured;
    }

    [Fact]
    public void FreshPageHeight_DefaultsToUnknown()
    {
        Assert.True(double.IsNaN(LayoutTestHelpers.Constraints(1, 1).FreshPageHeight));
    }

    [Fact]
    public void FreshPageHeight_ColumnForwards_PaddingSubtracts_ConstrainedClamps()
    {
        var clamped = new ProbeElement();
        new ColumnElement([new PaddingElement(new ConstrainedElement(clamped, maxHeight: 300), 0, 10, 0, 20)])
            .Measure(LayoutTestHelpers.PageConstraints(100, 700));
        Assert.Equal(300, clamped.LastConstraints.FreshPageHeight);

        var padded = new ProbeElement();
        new ColumnElement([new PaddingElement(padded, 0, 10, 0, 20)])
            .Measure(LayoutTestHelpers.PageConstraints(100, 700));
        Assert.Equal(670, padded.LastConstraints.FreshPageHeight);
    }

    [Fact]
    public void KeepTogether_FitsRemainder_StaysOnCurrentPage()
    {
        var before = new FixedElement(10, 300);
        var kept = new FixedElement(10, 300);
        var column = new ColumnElement([before, new KeepTogetherElement(kept)]);

        Assert.Equal(LayoutVerdict.Complete, RunPage(column).Verdict);
        Assert.Equal(1, before.DrawCount);
        Assert.Equal(1, kept.DrawCount);
    }

    [Fact]
    public void KeepTogether_DoesNotFitRemainder_MovesWholeBlockToNextPage()
    {
        var inner = Blocks(2, 150);
        var column = new ColumnElement([new FixedElement(10, 500), new KeepTogetherElement(new ColumnElement(inner))]);

        var twinInner = Blocks(2, 150);
        var twin = new ColumnElement([new FixedElement(10, 500), new ColumnElement(twinInner)]);
        RunPage(twin);
        Assert.Equal(1, twinInner[0].DrawCount); // without the wrapper the block splits

        Assert.Equal(LayoutVerdict.Partial, RunPage(column).Verdict);
        Assert.Equal(0, inner[0].DrawCount);

        Assert.Equal(LayoutVerdict.Complete, RunPage(column).Verdict);
        Assert.Equal(1, inner[0].DrawCount);
        Assert.Equal(1, inner[1].DrawCount);
    }

    [Fact]
    public void KeepTogether_TallerThanFreshPage_SplitsImmediately()
    {
        var inner = Blocks(10, 100);
        var column = new ColumnElement([new FixedElement(10, 500), new KeepTogetherElement(new ColumnElement(inner))]);

        RunPage(column);

        Assert.Equal(1, inner[0].DrawCount);
        Assert.Equal(1, inner[1].DrawCount);
        Assert.Equal(0, inner[2].DrawCount);
    }

    [Fact]
    public void KeepTogether_TallerThanFreshPage_AtPageTop_SplitsWithoutEmpty()
    {
        var element = new KeepTogetherElement(new ColumnElement(Blocks(10, 100)));
        Assert.Equal(LayoutVerdict.Partial, element.Measure(LayoutTestHelpers.PageConstraints(100, 700)).Verdict);
    }

    [Fact]
    public void KeepTogether_UnknownFreshHeight_DelegatesToChild()
    {
        var element = new KeepTogetherElement(new ColumnElement(Blocks(2, 150)));
        Assert.Equal(LayoutVerdict.Partial, element.Measure(LayoutTestHelpers.Constraints(100, 200)).Verdict);
    }

    [Fact]
    public void KeepTogether_AfterStarting_NeverDefersAgain()
    {
        var inner = Blocks(10, 100);
        var element = new KeepTogetherElement(new ColumnElement(inner));

        Assert.Equal(LayoutVerdict.Partial, element.Measure(LayoutTestHelpers.PageConstraints(100, 300)).Verdict);
        element.Draw(LayoutTestHelpers.CreateContext(), new LayoutRect(0, 0, 100, 300));
        Assert.Equal(1, inner[2].DrawCount);
        Assert.Equal(0, inner[3].DrawCount);

        var next = element.Measure(LayoutTestHelpers.Constraints(100, 200) with { FreshPageHeight = 700 });
        Assert.Equal(LayoutVerdict.Partial, next.Verdict);
    }

    // Page 300x400, margin 0: a 300 pt spacer leaves 100 pt; the table (header + 5 rows of
    // Padding(4) + 10 pt text) is taller than 100 pt and much shorter than 400 pt.
    private static Document SpacerAndTable(bool keepTogether, int rows = 5, double paddingBottom = 0) => Document.Create(d => d.Page(p =>
    {
        p.Size(new PageSize(300, 400));
        p.Margin(0);
        p.Content().Column(col =>
        {
            col.Item().Height(300);
            var item = col.Item();
            if (paddingBottom > 0)
            {
                item = item.Padding(0, 0, 0, paddingBottom);
            }

            if (keepTogether)
            {
                item = item.KeepTogether();
            }

            item.Table(t =>
            {
                t.ColumnsDefinition(c =>
                {
                    c.RelativeColumn();
                    c.RelativeColumn();
                });
                t.Header(h =>
                {
                    h.Cell().Padding(4).Text("CA").FontSize(10);
                    h.Cell().Padding(4).Text("CB").FontSize(10);
                });
                for (var i = 0; i < rows; i++)
                {
                    t.Cell().Padding(4).Text("AB").FontSize(10);
                    t.Cell().Padding(4).Text("BA").FontSize(10);
                }
            });
        });
    }));

    private static (GenerationResult Result, string Pdf) Generate(Document document)
    {
        using var buffer = new MemoryStream();
        var result = document.Generate(buffer, ClassicUncompressed, OverflowBehavior.Clip);
        return (result, Encoding.ASCII.GetString(buffer.ToArray()));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    [Fact]
    public void KeepTogether_FluentTableWithHeader_MovesWholeTable()
    {
        var (result, pdf) = Generate(SpacerAndTable(keepTogether: true));

        Assert.Equal(2, result.PageCount);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(1, CountOccurrences(pdf, "<00030001>")); // header "CA" drawn once: not split, not repeated
    }

    [Fact]
    public void FluentTableWithHeader_WithoutKeepTogether_SplitsAndRepeatsHeader()
    {
        var (result, pdf) = Generate(SpacerAndTable(keepTogether: false));

        Assert.Equal(2, result.PageCount);
        Assert.Equal(2, CountOccurrences(pdf, "<00030001>"));
    }

    [Fact]
    public void Generate_KeepTogetherBlocks_PaginateAsWholes()
    {
        // A4 content box 756.89 pt. Unwrapped, these blocks fill two pages (500+150 | 150+300+300);
        // kept together, each block starts on the page where it fits whole (500 | 150+150 | 300+300).
        static Element Content(bool keepTogether)
        {
            Element Block(double height) => keepTogether
                ? new KeepTogetherElement(new ColumnElement([new FixedElement(10, height), new FixedElement(10, height)]))
                : new ColumnElement([new FixedElement(10, height), new FixedElement(10, height)]);
            return new ColumnElement([new FixedElement(10, 500), Block(150), Block(300)]);
        }

        var kept = new LayoutDocument { Content = Content(keepTogether: true) }.Generate(Stream.Null, ClassicUncompressed);
        var plain = new LayoutDocument { Content = Content(keepTogether: false) }.Generate(Stream.Null, ClassicUncompressed);

        Assert.Equal(3, kept.PageCount);
        Assert.Empty(kept.Diagnostics);
        Assert.Equal(2, plain.PageCount);
    }

    [Fact]
    public void Generate_KeepTogetherTallerThanPage_NoBlankPageNoStall()
    {
        var document = new LayoutDocument
        {
            Content = new ColumnElement([new KeepTogetherElement(new ColumnElement(Blocks(10, 100)))]),
        };

        var result = document.Generate(Stream.Null, ClassicUncompressed);

        Assert.Equal(2, result.PageCount); // 1000 pt over 756.89 pt pages
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void KeepTogether_FluentTableWithBottomPadding_MovesWholeTable()
    {
        var (result, pdf) = Generate(SpacerAndTable(keepTogether: true, paddingBottom: 18));

        Assert.Equal(2, result.PageCount);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(1, CountOccurrences(pdf, "<00030001>"));
    }

    [Fact]
    public void KeepTogether_FluentTableTallerThanPage_SplitsAndRepeatsHeader()
    {
        var (result, pdf) = Generate(SpacerAndTable(keepTogether: true, rows: 40));

        Assert.True(result.PageCount >= 3, $"Expected the table to span pages, got {result.PageCount}.");
        Assert.Empty(result.Diagnostics);
        Assert.Equal(result.PageCount, CountOccurrences(pdf, "<00030001>")); // starts on page 1, header on every page
    }

    [Fact]
    public void KeepTogether_AfterPageBreakWithSpacing_LeavesNoBlankPage()
    {
        // The page break leaves a zero-height item at the top of page 2. The spacing after it takes
        // 10 pt of that page, so a block of 395 pt on a 400 pt page splits there, as it would unwrapped,
        // instead of leaving page 2 blank.
        var black = new Color(0, 0, 0);
        var document = Document.Create(d => d.Page(p =>
        {
            p.Size(new PageSize(300, 400));
            p.Margin(0);
            p.Content().Column(col =>
            {
                col.Spacing(10);
                col.Item().Height(50).Background(black);
                col.Item().PageBreak();
                col.Item().KeepTogether().Column(c =>
                {
                    c.Item().Height(200).Background(black);
                    c.Item().Height(195).Background(black);
                });
            });
        }));

        var (result, pdf) = Generate(document);
        var paintedStreams = Regex.Matches(pdf, @"stream\r?\n(.*?)endstream", RegexOptions.Singleline)
            .Count(m => m.Groups[1].Value.Contains(" re f", StringComparison.Ordinal));

        Assert.Equal(3, result.PageCount);
        Assert.Equal(3, paintedStreams); // every page paints one block
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void KeepTogether_Nested_MovesWholeBlock()
    {
        var inner = Blocks(2, 150);
        var column = new ColumnElement(
            [new FixedElement(10, 500), new KeepTogetherElement(new KeepTogetherElement(new ColumnElement(inner)))]);

        Assert.Equal(LayoutVerdict.Partial, RunPage(column).Verdict);
        Assert.Equal(0, inner[0].DrawCount);

        Assert.Equal(LayoutVerdict.Complete, RunPage(column).Verdict);
        Assert.Equal(1, inner[0].DrawCount);
        Assert.Equal(1, inner[1].DrawCount);
    }

    [Fact]
    public void KeepTogether_InsideTallKeepTogether_MovesInnerBlockWhileOuterSplits()
    {
        var head = new FixedElement(10, 600);
        var inner = Blocks(2, 100);
        var element = new KeepTogetherElement(
            new ColumnElement([head, new KeepTogetherElement(new ColumnElement(inner))]));

        Assert.Equal(LayoutVerdict.Partial, RunPage(element).Verdict);
        Assert.Equal(1, head.DrawCount);
        Assert.Equal(0, inner[0].DrawCount);

        Assert.Equal(LayoutVerdict.Complete, RunPage(element).Verdict);
        Assert.Equal(1, inner[0].DrawCount);
        Assert.Equal(1, inner[1].DrawCount);
    }
}
