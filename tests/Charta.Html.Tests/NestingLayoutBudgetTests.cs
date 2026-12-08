using System.Text;
using Charta;
using Charta.Html;
using Charta.Smoke;
using Xunit;

namespace Charta.Html.Tests;

public class NestingLayoutBudgetTests
{
    private const string LayoutClipped = "Content nested too deeply to lay out was clipped.";

    static NestingLayoutBudgetTests() => FontManager.RegisterFont(SyntheticFont.Build());

    // Each pattern opens elements up to the markup nesting limit of 256 (pairs open two per level).
    // Deeply nested display:table boxes shrink their content away, so only the clip is checked there.
    [Theory]
    [InlineData("<div style=\"margin:0.1px;padding:0.1px;border:0.1px solid #000;background:#eee;width:500px\">", "</div>", 256, true)]
    [InlineData("<div style=\"margin:0.1px;padding:0.1px;border:0.1px solid #000;background:#eee;text-align:center\">", "</div>", 256, true)]
    [InlineData("<blockquote style=\"margin:0.1px;border:0.1px solid #000;background:#eee\">", "</blockquote>", 256, true)]
    [InlineData("<ul style=\"margin:0;padding:0.1px;background:#eee\"><li style=\"border:0.1px solid #000\">", "</li></ul>", 128, true)]
    [InlineData("<div style=\"display:table;border:0.1px solid #000\"><div style=\"display:table-cell;padding:0.1px\">", "</div></div>", 128, false)]
    public void StyledMarkupAtTheNestingLimit_IsNotClippedByLayout(string open, string close, int levels, bool checkText)
    {
        var html = string.Concat(Enumerable.Repeat(open, levels)) + "x" + string.Concat(Enumerable.Repeat(close, levels));
        var unsupported = new List<string>();
        var document = Document.Create(doc => doc.Page(page =>
        {
            page.Size(new PageSize(4000, 4000));
            page.Content().Html(html, new HtmlRenderOptions { OnUnsupported = unsupported.Add });
        }));

        using var buffer = new MemoryStream();
        var result = document.GeneratePdf(buffer, new PdfSaveOptions { Compress = false });

        Assert.Empty(unsupported);
        Assert.DoesNotContain(result.Diagnostics, d => d.Message == LayoutClipped);
        if (checkText)
        {
            Assert.Contains("BT\n", Encoding.Latin1.GetString(buffer.ToArray()), StringComparison.Ordinal);
        }
    }
}
