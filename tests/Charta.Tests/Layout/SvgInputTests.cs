using System.Text;
using Charta.Cos;
using Charta.Smoke;
using Charta.Svg;
using Xunit;

namespace Charta.Tests.Layout;

public class SvgInputTests
{
    private static readonly PdfWriterOptions ClassicUncompressed = new()
    {
        XrefMode = XrefMode.Classic,
        CompressStreams = false,
    };

    static SvgInputTests() => FontManager.RegisterFont(SyntheticFont.Build());

    private static string Generate(Document document)
    {
        using var buffer = new MemoryStream();
        document.Generate(buffer, ClassicUncompressed, OverflowBehavior.Clip);
        return Encoding.ASCII.GetString(buffer.ToArray());
    }

    private static string Nested(int groups, string inner)
    {
        var builder = new StringBuilder("""<svg viewBox="0 0 100 100">""");
        builder.Insert(builder.Length, "<g>", groups);
        builder.Append(inner);
        builder.Insert(builder.Length, "</g>", groups);
        return builder.Append("</svg>").ToString();
    }

    [Fact]
    public void SvgParse_DeeplyNestedGroups_Throws()
    {
        var svg = Nested(20_000, string.Empty);

        var ex = Assert.Throws<SvgFormatException>(() => SvgImage.Parse(svg));
        Assert.Contains("64", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(65, """<rect width="10" height="10"/>""")]
    [InlineData(65, "<g/>")]
    [InlineData(66, "")]
    public void SvgParse_ElementInside65NestedGroups_Throws(int groups, string inner)
    {
        var svg = Nested(groups, inner);

        Assert.Throws<SvgFormatException>(() => SvgImage.Parse(svg));
    }

    [Fact]
    public void SvgParse_EmptyGroupInside64NestedGroups_IsAccepted()
    {
        var image = SvgImage.Parse(Nested(65, string.Empty));

        Assert.Equal(100, image.ViewWidth);
    }

    [Fact]
    public void SvgParse_64NestedGroups_IsAccepted()
    {
        var svg = Nested(64, """<rect x="10" y="10" width="30" height="30" fill="#00FF00"/>""");

        var image = SvgImage.Parse(svg);
        var canvas = new Charta.Layout.Elements.CanvasWriter(100, 100);
        image.Render(canvas);

        Assert.Contains("10 10 m", canvas.Content, StringComparison.Ordinal);
        Assert.Contains("0 1 0 rg", canvas.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void SvgParse_DocumentTypeDeclaration_IsSkipped()
    {
        var external = SvgImage.Parse(
            """<!DOCTYPE svg PUBLIC "-//W3C//DTD SVG 1.1//EN" "http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd"><svg width="20" height="10"/>""");
        var internalSubset = SvgImage.Parse("""<!DOCTYPE svg [<!ENTITY a "b">]><svg width="20" height="10"/>""");

        Assert.Equal(20, external.ViewWidth);
        Assert.Equal(20, internalSubset.ViewWidth);
    }

    [Fact]
    public void SvgParse_EntityDeclaredInDocumentType_IsNotExpanded()
    {
        Assert.Throws<SvgFormatException>(() =>
            SvgImage.Parse("""<!DOCTYPE svg [<!ENTITY w "100">]><svg width="&w;" height="10"/>"""));
    }

    [Fact]
    public void SvgParse_NestedEntityExpansion_ThrowsCheaply()
    {
        var dtd = new StringBuilder("<!DOCTYPE svg [<!ENTITY l0 \"lollollollollollollollollollol\">");
        for (var i = 1; i <= 9; i++)
        {
            dtd.Append("<!ENTITY l").Append(i).Append(" \"");
            dtd.Insert(dtd.Length, "&l" + (i - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + ";", 10);
            dtd.Append("\">");
        }

        var svg = dtd.Append("""]><svg width="10" height="10"><desc>&l9;</desc></svg>""").ToString();

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<SvgFormatException>(() => SvgImage.Parse(svg));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 16 * 1024 * 1024, $"Allocated {allocated} bytes.");
    }

    [Fact]
    public void Svg_NonFiniteNumbers_AreIgnored()
    {
        var svg = """
            <svg viewBox="0 0 100 100">
              <rect x="0" y="0" width="1e999" height="10"/>
              <path d="M0 0 L1e999 0"/>
              <g transform="scale(Infinity)"><rect width="10" height="10"/></g>
              <g transform="translate(1e999 5)"><circle r="1e999"/></g>
              <polyline points="0 0 1e999 1e999 5 5"/>
            </svg>
            """;
        var image = SvgImage.Parse(svg);
        var recorder = new RecordingCanvas();
        image.Render(recorder);

        Assert.NotEmpty(recorder.Values);
        Assert.All(recorder.Values, v => Assert.True(double.IsFinite(v), $"Canvas received {v}."));

        var pdf = Generate(Document.Create(doc => doc.Page(page => page.Content().Width(100).Svg(svg))));
        Assert.DoesNotContain("340000000000000000000000000000000000000", pdf, StringComparison.Ordinal);
    }

    [Fact]
    public void Svg_NonFiniteViewBox_IsRejected()
    {
        Assert.Throws<SvgFormatException>(() => SvgImage.Parse("""<svg viewBox="0 0 1e999 10"/>"""));
    }

    [Fact]
    public void Svg_NonFiniteColorComponent_IsNotAColor()
    {
        Assert.False(SvgColors.TryParse("rgb(1e999, 0, 0)", out _));
        Assert.False(SvgColors.TryParse("rgb(1e999%, 0%, 0%)", out _));
        Assert.True(SvgColors.TryParse("rgb(255, 0, 0)", out var red));
        Assert.Equal(new Color(255, 0, 0), red);
    }

    private sealed class RecordingCanvas : ICanvas
    {
        public List<double> Values { get; } = [];

        public double Width => 100;

        public double Height => 100;

        public ICanvas MoveTo(double x, double y) => Record(x, y);

        public ICanvas LineTo(double x, double y) => Record(x, y);

        public ICanvas CurveTo(double control1X, double control1Y, double control2X, double control2Y, double endX, double endY) =>
            Record(control1X, control1Y, control2X, control2Y, endX, endY);

        public ICanvas Rectangle(double x, double y, double width, double height) => Record(x, y, width, height);

        public ICanvas Circle(double centerX, double centerY, double radius) => Record(centerX, centerY, radius);

        public ICanvas Ellipse(double centerX, double centerY, double radiusX, double radiusY) =>
            Record(centerX, centerY, radiusX, radiusY);

        public ICanvas Close() => this;

        public void Fill(Color color)
        {
        }

        public void Stroke(Color color, double lineWidth = 1) => Record(lineWidth);

        public void FillAndStroke(Color fillColor, Color strokeColor, double lineWidth = 1) => Record(lineWidth);

        private RecordingCanvas Record(params double[] values)
        {
            Values.AddRange(values);
            return this;
        }
    }
}
