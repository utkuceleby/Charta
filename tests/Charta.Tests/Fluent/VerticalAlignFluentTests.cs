using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Fluent;

public class VerticalAlignFluentTests
{
    private static readonly PdfWriterOptions ClassicUncompressed = new()
    {
        XrefMode = XrefMode.Classic,
        CompressStreams = false,
    };

    static VerticalAlignFluentTests() => FontManager.RegisterFont(SyntheticFont.Build());

    private static string Generate(Document document)
    {
        using var buffer = new MemoryStream();
        document.Generate(buffer, ClassicUncompressed, OverflowBehavior.Clip);
        return Encoding.ASCII.GetString(buffer.ToArray());
    }

    private static double TextBaselineY(string pdf)
    {
        var matches = Regex.Matches(pdf, @"(\S+) (\S+) Td");
        var match = Assert.Single(matches);
        return double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
    }

    private static Document RowDoc(Func<IContainer, IContainer> align) => Document.Create(d => d.Page(p => p.Content().Row(r =>
    {
        r.RelativeItem().Height(100);
        align(r.RelativeItem()).Text("AB").FontSize(10);
    })));

    private static Document TableDoc(Func<IContainer, IContainer> align) => Document.Create(d => d.Page(p => p.Content().Table(t =>
    {
        t.ColumnsDefinition(c =>
        {
            c.RelativeColumn();
            c.RelativeColumn();
        });
        t.Cell().Height(100);
        align(t.Cell().Padding(5)).Text("AB").FontSize(10);
    })));

    [Fact]
    public void VerticalAlign_RowItem_MiddleIsHalfwayBetweenTopAndBottom()
    {
        var top = TextBaselineY(Generate(RowDoc(c => c.AlignTop())));
        var mid = TextBaselineY(Generate(RowDoc(c => c.AlignMiddle())));
        var bottom = TextBaselineY(Generate(RowDoc(c => c.AlignBottom())));

        Assert.True(top > mid && mid > bottom);
        Assert.Equal((top + bottom) / 2, mid, precision: 3);
    }

    [Fact]
    public void VerticalAlign_TableCell_CentersInStretchedRow()
    {
        var top = TextBaselineY(Generate(TableDoc(c => c.AlignTop())));
        var mid = TextBaselineY(Generate(TableDoc(c => c.AlignMiddle())));
        var bottom = TextBaselineY(Generate(TableDoc(c => c.AlignBottom())));

        Assert.True(top > mid && mid > bottom);
        Assert.Equal((top + bottom) / 2, mid, precision: 3);
    }

    [Fact]
    public void VerticalAlign_Top_MatchesUnalignedBaseline()
    {
        Assert.Equal(
            TextBaselineY(Generate(RowDoc(c => c))),
            TextBaselineY(Generate(RowDoc(c => c.AlignTop()))),
            precision: 3);
    }
}
