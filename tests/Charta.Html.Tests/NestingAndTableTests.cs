using System.Diagnostics;
using System.Text;
using AngleSharp.Html.Parser;
using Charta;
using Charta.Html;
using Charta.Smoke;
using Xunit;

namespace Charta.Html.Tests;

public class NestingAndTableTests
{
    private const string TooDeep = "elements nested deeper than 256 levels were skipped";

    static NestingAndTableTests() => FontManager.RegisterFont(SyntheticFont.Build());

    private static (string Pdf, GenerationResult Result, List<string> Unsupported) Render(string html)
    {
        var unsupported = new List<string>();
        var document = Document.Create(doc => doc.Page(page =>
            page.Content().Html(html, new HtmlRenderOptions { OnUnsupported = unsupported.Add })));

        using var buffer = new MemoryStream();
        var result = document.GeneratePdf(buffer, new PdfSaveOptions { Compress = false });
        return (Encoding.Latin1.GetString(buffer.ToArray()), result, unsupported);
    }

    private static int CountText(string pdf)
    {
        var count = 0;
        for (var i = pdf.IndexOf("BT\n", StringComparison.Ordinal); i >= 0; i = pdf.IndexOf("BT\n", i + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string Repeat(string s, int count) => string.Concat(Enumerable.Repeat(s, count));

    private static string Nested(string open, string close, int levels, string content) =>
        Repeat(open, levels) + content + Repeat(close, levels);

    private static AngleSharp.Dom.IElement ParseTable(string html) =>
        new HtmlParser().ParseDocument(html).QuerySelector("table")!;

    [Fact]
    public void DeeplyNestedBlocks_RenderWithDiagnostic()
    {
        var (_, result, unsupported) = Render(Nested("<div>", "</div>", 3_000, "x"));

        Assert.True(result.PageCount >= 1);
        Assert.Contains(TooDeep, unsupported);
    }

    [Fact]
    public void DeeplyNestedInlineTags_RenderWithDiagnostic()
    {
        var (_, result, unsupported) = Render("<p>" + Nested("<b>", "</b>", 6_000, "x") + "</p>");

        Assert.True(result.PageCount >= 1);
        Assert.Contains(TooDeep, unsupported);
    }

    [Fact]
    public void DeeplyNestedTableContainers_RenderWithDiagnostic()
    {
        var (_, result, unsupported) = Render(
            Nested("<div style=\"display:table\">", "</div>", 3_000, "x"));

        Assert.True(result.PageCount >= 1);
        Assert.Contains(TooDeep, unsupported);
    }

    [Fact]
    public void BlocksNested256Deep_Render()
    {
        var (pdf, _, unsupported) = Render(Nested("<div>", "</div>", 256, "x"));

        Assert.DoesNotContain(TooDeep, unsupported);
        Assert.Equal(1, CountText(pdf));
    }

    [Fact]
    public void BlocksNested257Deep_AreSkippedWithDiagnostic()
    {
        var (pdf, _, unsupported) = Render(Nested("<div>", "</div>", 257, "x"));

        Assert.Contains(TooDeep, unsupported);
        Assert.Equal(0, CountText(pdf));
    }

    [Fact]
    public void InlineTagsNested256Deep_Render()
    {
        // The paragraph is the first level, the 255 bold tags the rest.
        var (_, _, unsupported) = Render("<p>" + Nested("<b>", "</b>", 255, "x") + "</p>");

        Assert.DoesNotContain(TooDeep, unsupported);
    }

    [Fact]
    public void InlineTagsNested257Deep_AreSkippedWithDiagnostic()
    {
        var (_, _, unsupported) = Render("<p>" + Nested("<b>", "</b>", 256, "x") + "</p>");

        Assert.Contains(TooDeep, unsupported);
    }

    [Fact]
    public void ModeratelyNestedContent_RendersWithoutDiagnostics()
    {
        var (blockPdf, _, blockUnsupported) = Render(Nested("<div>", "</div>", 200, "x"));
        var (_, _, inlineUnsupported) = Render("<p>" + Nested("<i>", "</i>", 200, "x") + "</p>");

        Assert.Empty(blockUnsupported);
        Assert.Equal(1, CountText(blockPdf));
        Assert.Empty(inlineUnsupported);
    }

    [Fact]
    public void NestedTables_RenderEachCellOnce()
    {
        var (pdf, _, _) = Render(Nested("<table><tr><td>", "</td></tr></table>", 8, "x"));

        Assert.Equal(1, CountText(pdf));
    }

    [Fact]
    public void TableContainerAroundATable_RendersItsCellsOnce()
    {
        var (pdf, _, unsupported) = Render(
            "<div style=\"display:table\"><table><tr><td>a</td><td>b</td></tr></table></div>");

        Assert.Empty(unsupported);
        Assert.Equal(2, CountText(pdf));
    }

    [Fact]
    public void TableContainerWithPlainText_RendersIt()
    {
        var (pdf, _, unsupported) = Render("<div style=\"display:table\">plain</div>");

        Assert.Empty(unsupported);
        Assert.Equal(1, CountText(pdf));
    }

    [Fact]
    public void TableRowAndCellDisplays_RenderAsCells()
    {
        var (pdf, _, unsupported) = Render(
            "<div style=\"display:table\"><div style=\"display:table-row\">" +
            "<div style=\"display:table-cell\">q</div><div style=\"display:table-cell\">r</div>" +
            "</div></div>");

        Assert.Empty(unsupported);
        Assert.Equal(2, CountText(pdf));
    }

    [Fact]
    public void EmptyTableContainer_RendersNothing()
    {
        var (pdf, result, unsupported) = Render("<div style=\"display:table\">  </div>");

        Assert.Equal(1, result.PageCount);
        Assert.Empty(unsupported);
        Assert.Equal(0, CountText(pdf));
    }

    [Fact]
    public void Caption_IsRendered()
    {
        var (pdf, _, unsupported) = Render("<table><caption>title</caption><tr><td>a</td></tr></table>");

        Assert.Empty(unsupported);
        Assert.Equal(2, CountText(pdf));
    }

    [Fact]
    public void HugeColspan_IsClamped()
    {
        var (pdf, result, _) = Render("<table><tr><td colspan=\"100000000\">x</td></tr></table>");

        Assert.True(result.PageCount >= 1);
        Assert.Equal(1, CountText(pdf));
    }

    [Fact]
    public void HugeRowspan_IsClamped()
    {
        var (pdf, result, _) = Render("<table><tr><td rowspan=\"2147483647\">x</td></tr></table>");

        Assert.True(result.PageCount >= 1);
        Assert.Equal(1, CountText(pdf));
    }

    [Fact]
    public void RowspanCarriedIntoTheNextRow_KeepsEveryCell()
    {
        var (pdf, _, unsupported) = Render(
            "<table><tr><td rowspan=\"2\">a</td><td>b</td></tr><tr><td>c</td><td>d</td></tr></table>");

        Assert.Empty(unsupported);
        Assert.Equal(4, CountText(pdf));
    }

    [Fact]
    public void TableWithMoreThan1000Columns_ReportsAndClamps()
    {
        // Cells this narrow draw no text, so a missing image marks whether a cell was laid out at all.
        var (_, result, unsupported) = Render(
            "<table><tr>" + Repeat("<td></td>", 999) +
            "<td><img src=\"kept.png\"></td><td><img src=\"dropped.png\"></td></tr></table>");

        Assert.True(result.PageCount >= 1);
        Assert.Contains("table has more than 1000 columns; the extra columns were dropped", unsupported);
        Assert.Contains(unsupported, m => m.Contains("kept.png", StringComparison.Ordinal));
        Assert.DoesNotContain(unsupported, m => m.Contains("dropped.png", StringComparison.Ordinal));
    }

    [Fact]
    public void TableWithExactly1000Columns_ReportsNothing()
    {
        var (_, result, unsupported) = Render("<table><tr>" + Repeat("<td>c</td>", 1_000) + "</tr></table>");

        Assert.True(result.PageCount >= 1);
        Assert.Empty(unsupported);
    }

    [Fact]
    public void RowsAreCollectedFromDirectChildrenOnly()
    {
        var table = ParseTable(
            "<table>" +
            "<thead><tr><th>h</th></tr></thead>" +
            "<tbody><tr><td>a</td></tr>" +
            "<tr><td><table><tr><td>1</td></tr><tr><td>2</td></tr><tr><td>3</td></tr></table></td></tr></tbody>" +
            "<tfoot><tr><td>f</td></tr></tfoot>" +
            "</table>");

        var (h, b) = HtmlRenderer.CollectRows(table);

        Assert.Single(h);
        Assert.Equal(3, b.Count);
    }

    [Fact]
    public void RowsBeyond65534_AreDropped()
    {
        var table = ParseTable("<table>" + Repeat("<tr><td>x</td></tr>", 70_000) + "</table>");

        var (h, b) = HtmlRenderer.CollectRows(table, out var truncated);

        Assert.Equal(65534, h.Count + b.Count);
        Assert.True(truncated);
    }

    [Fact]
    public void Exactly65534Rows_AreAllKept()
    {
        var table = ParseTable("<table>" + Repeat("<tr><td>x</td></tr>", 65_534) + "</table>");

        var (h, b) = HtmlRenderer.CollectRows(table, out var truncated);

        Assert.Equal(65534, h.Count + b.Count);
        Assert.False(truncated);
    }

    [Fact]
    public void HeaderRowsStayInTheHeader()
    {
        var (pdf, result, unsupported) = Render(
            "<table><thead><tr><th>A</th><th>B</th></tr></thead>" +
            "<tbody><tr><td colspan=\"2\">wide</td></tr><tr><td>x</td><td>y</td></tr></tbody></table>");

        Assert.Equal(1, result.PageCount);
        Assert.Empty(unsupported);
        Assert.Equal(5, CountText(pdf));
    }

    [Fact]
    public void LargeTable_RendersInLinearTimeAndMemory()
    {
        var html = "<table>" + Repeat("<tr><td>x</td><td>y</td></tr>", 20_000) + "</table>";
        Render("<table><tr><td>warm</td></tr></table>");

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        var (_, result, unsupported) = Render(html);
        clock.Stop();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.Empty(unsupported);
        Assert.True(result.PageCount > 1);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(LargeTableSeconds), $"took {clock.Elapsed}");
        Assert.True(allocated < LargeTableBytes, $"allocated {allocated:N0} bytes");
    }

    // The table takes under a second and about 280 MB; the limits leave a wide margin and only catch
    // growth that is worse than linear.
    private const double LargeTableSeconds = 15;

    private const long LargeTableBytes = 4_608L * 1024 * 1024;
}
