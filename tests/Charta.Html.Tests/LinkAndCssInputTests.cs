using System.Diagnostics;
using System.Text;
using AngleSharp.Html.Parser;
using Charta;
using Charta.Html;
using Charta.Html.Css;
using Charta.Smoke;
using Xunit;

namespace Charta.Html.Tests;

public class LinkAndCssInputTests
{
    static LinkAndCssInputTests() => FontManager.RegisterFont(SyntheticFont.Build());

    private static (string Pdf, GenerationResult Result, List<string> Unsupported) Render(
        string html, IReadOnlyCollection<string>? allowedLinkSchemes = null)
    {
        var unsupported = new List<string>();
        var document = Document.Create(doc => doc.Page(page =>
            page.Content().Html(html, new HtmlRenderOptions
            {
                OnUnsupported = unsupported.Add,
                AllowedLinkSchemes = allowedLinkSchemes,
            })));

        using var buffer = new MemoryStream();
        var result = document.GeneratePdf(buffer, new PdfSaveOptions { Compress = false });
        return (Encoding.Latin1.GetString(buffer.ToArray()), result, unsupported);
    }

    private static string Link(string href) =>
        $"<a style=\"display:block\" href=\"{href}\">link text</a>";

    private static ComputedStyle Resolve(StyleResolver resolver, AngleSharp.Dom.IElement element) =>
        resolver.Resolve(element, new ComputedStyle { Display = DisplayKind.Block, FontSize = 12 });

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData(@"\\host\share\x")]
    [InlineData("smb://h/s")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData(" javascript:alert(1)")]
    [InlineData("java\tscript:alert(1)")]
    [InlineData("&#106;avascript:alert(1)")]
    public void DisallowedLinkSchemes_RenderAsText(string href)
    {
        var (pdf, _, unsupported) = Render(Link(href));

        Assert.DoesNotContain("/S /URI", pdf, StringComparison.Ordinal);
        Assert.Contains(unsupported, m => m.StartsWith("link target \"", StringComparison.Ordinal));
        Assert.Contains("BT", pdf, StringComparison.Ordinal); // the link text is still drawn
    }

    [Fact]
    public void AllowedSchemes_StillLink()
    {
        var (pdf, _, unsupported) = Render(Link("https://ok.example/"));

        Assert.Contains("/URI (https://ok.example/)", pdf, StringComparison.Ordinal);
        Assert.Empty(unsupported);
    }

    [Fact]
    public void LinkSchemes_AreMatchedCaseInsensitively_AndRelativeLinksBecomeText()
    {
        var (mailto, _, mailtoUnsupported) = Render(Link("MAILTO:a@b.c"));
        Assert.Contains("/URI (MAILTO:a@b.c)", mailto, StringComparison.Ordinal);
        Assert.Empty(mailtoUnsupported);

        var (relative, _, relativeUnsupported) = Render(Link("page.html"));
        Assert.DoesNotContain("/S /URI", relative, StringComparison.Ordinal);
        Assert.Contains("link target \"page.html\" is not allowed; rendered as plain text", relativeUnsupported);
        Assert.Contains("BT", relative, StringComparison.Ordinal);

        var (fragment, _, fragmentUnsupported) = Render(Link("#top"));
        Assert.DoesNotContain("/S /URI", fragment, StringComparison.Ordinal);
        Assert.Empty(fragmentUnsupported);
        Assert.Contains("BT", fragment, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomAllowedSchemes_ReplaceTheDefault()
    {
        var (ftp, _, ftpUnsupported) = Render(Link("ftp://f/x"), ["ftp"]);
        Assert.Contains("/URI (ftp://f/x)", ftp, StringComparison.Ordinal);
        Assert.Empty(ftpUnsupported);

        var (https, _, httpsUnsupported) = Render(Link("https://ok.example/"), ["ftp"]);
        Assert.DoesNotContain("/S /URI", https, StringComparison.Ordinal);
        Assert.Contains("link target \"https://ok.example/\" is not allowed; rendered as plain text", httpsUnsupported);
    }

    [Theory]
    [InlineData("Infinitypt")]
    [InlineData("NaNpt")]
    [InlineData("1e999pt")]
    [InlineData("-Infinitypx")]
    [InlineData("1e308in")]
    public void NonFiniteLengths_AreRejected(string value) =>
        Assert.Null(CssValues.ParseLength(value, 12));

    [Fact]
    public void NonFiniteStyleValues_AreIgnored()
    {
        var (pdf, result, _) = Render(
            "<p style=\"padding:Infinitypt;line-height:NaN;font-size:1e999pt\">visible</p>");

        Assert.Empty(result.Diagnostics);
        Assert.Contains("BT", pdf, StringComparison.Ordinal);
    }

    [Fact]
    public void NonFiniteNumbers_AreNotParsed()
    {
        Assert.False(CssValues.TryNumber("Infinity", out _));
        Assert.False(CssValues.TryNumber("NaN", out _));
        Assert.False(CssValues.TryNumber("1e999", out _));
        Assert.True(CssValues.TryNumber(" 1.5 ", out var n));
        Assert.Equal(1.5, n);
    }

    [Fact]
    public void CascadeOrder_IsUnchangedByRuleIndexing()
    {
        var element = new HtmlParser().ParseDocument("<p id=\"x\" class=\"a b\">text</p>").QuerySelector("p")!;
        Color ResolveWith(params string[] css)
        {
            var rules = CssParser.Parse(string.Join(' ', css), 0, new List<string>());
            return Resolve(new StyleResolver(rules, _ => { }), element).Color;
        }

        string[] all =
        [
            "*{color:#010101}", "p{color:#020202}", ".b{color:#030303}", ".a{color:#040404}",
            "#x{color:#050505}", "p.a{color:#060606}",
        ];

        Assert.Equal(new Color(5, 5, 5), ResolveWith(all));
        Assert.Equal(new Color(6, 6, 6), ResolveWith(all.Where(r => !r.StartsWith('#')).ToArray()));
        Assert.Equal(
            new Color(4, 4, 4),
            ResolveWith(all.Where(r => !r.StartsWith('#') && !r.StartsWith("p.", StringComparison.Ordinal)).ToArray()));
        Assert.Equal(new Color(2, 2, 2), ResolveWith("*{color:#010101}", "p{color:#020202}"));
        Assert.Equal(new Color(1, 1, 1), ResolveWith("*{color:#010101}", "div{color:#020202}"));
    }

    [Fact]
    public void TypeSelectors_MatchRegardlessOfCase()
    {
        var element = new HtmlParser().ParseDocument("<p class=\"A\">text</p>").QuerySelector("p")!;
        var rules = CssParser.Parse("P{color:#020202} .a{color:#030303}", 0, new List<string>());

        // Type names ignore case; class names do not.
        Assert.Equal(new Color(2, 2, 2), Resolve(new StyleResolver(rules, _ => { }), element).Color);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void RandomRulesAndElements_ResolveLikeAFullScan(int seed)
    {
        var random = new Random(seed);
        string[] types = ["p", "div", "span", "P", "DIV"];
        string[] classes = ["a", "b", "c", "A"];
        string[] ids = ["x", "y", "X"];
        string[] properties = ["color", "margin-top", "padding-left", "font-weight"];

        string Pick(string[] from) => from[random.Next(from.Length)];

        var value = 0;
        string Block(int ruleCount)
        {
            var css = new StringBuilder();
            for (var r = 0; r < ruleCount; r++)
            {
                var selector = new StringBuilder();
                if (random.Next(3) == 0)
                {
                    selector.Append(Pick(types));
                }

                for (var c = random.Next(3); c > 0; c--)
                {
                    selector.Append('.').Append(Pick(classes));
                }

                if (random.Next(4) == 0)
                {
                    selector.Append('#').Append(Pick(ids));
                }

                css.Append(selector.Length == 0 ? "*" : selector.ToString());
                if (random.Next(5) == 0)
                {
                    css.Append(", ").Append(Pick(types));
                }

                css.Append('{');
                foreach (var property in properties.Where(_ => random.Next(2) == 0).DefaultIfEmpty("color"))
                {
                    value++;
                    css.Append(property).Append(':').Append(property switch
                    {
                        "color" => $"#{value % 256:x2}{value / 256 % 256:x2}01",
                        "font-weight" => (value % 1000 + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        _ => $"{value}pt",
                    }).Append(';');
                }

                css.Append('}');
            }

            return css.ToString();
        }

        // Both blocks start at the same order, so rules from different blocks tie on order and only
        // their position in the list decides between them.
        var rules = CssParser.Parse(Block(300), 0, new List<string>());
        rules.AddRange(CssParser.Parse(Block(300), 0, new List<string>()));

        var html = new StringBuilder();
        for (var e = 0; e < 300; e++)
        {
            var tag = Pick(types);
            html.Append('<').Append(tag);
            if (random.Next(2) == 0)
            {
                html.Append(" id=\"").Append(Pick(ids)).Append('"');
            }

            // Includes repeated tokens such as class="a a".
            var tokens = Enumerable.Range(0, random.Next(4)).Select(_ => Pick(classes)).ToList();
            if (tokens.Count > 0)
            {
                html.Append(" class=\"").Append(string.Join(' ', tokens)).Append('"');
            }

            html.Append("></").Append(tag).Append('>');
        }

        var resolver = new StyleResolver(rules, _ => { });
        var elements = new HtmlParser().ParseDocument("<body>" + html + "</body>").Body!.QuerySelectorAll("*");
        Assert.True(elements.Length > 100);

        foreach (var element in elements)
        {
            var parent = new ComputedStyle { Display = DisplayKind.Block, FontSize = 12 };
            var reference = new StyleResolver([], _ => { });
            var actual = Resolve(resolver, element);

            // The reference applies every rule of the full list that matches, in cascade order.
            var scanned = rules
                .Where(r => r.Selector.Matches(element))
                .OrderBy(r => r.Selector.Specificity)
                .ThenBy(r => r.Order)
                .SelectMany(r => r.Declarations)
                .Select(d => $"{d.Key}:{d.Value}");
            var inline = string.Join(';', scanned);
            var probe = new HtmlParser().ParseDocument($"<{element.LocalName} style=\"{inline}\"></{element.LocalName}>")
                .Body!.FirstElementChild!;
            var wanted = Resolve(reference, probe);

            Assert.Equal(wanted.Color, actual.Color);
            Assert.Equal(wanted.MarginTop, actual.MarginTop);
            Assert.Equal(wanted.PaddingLeft, actual.PaddingLeft);
            Assert.Equal(wanted.Weight, actual.Weight);
        }
    }

    [Fact]
    public void ManyRulesAndElements_ResolveInLinearTime()
    {
        const int count = 30_000;
        var css = new StringBuilder();
        var html = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            css.Append(".c").Append(i).Append("{color:red}");
            html.Append("<span class=\"c").Append(i).Append("\">x</span>");
        }

        var rules = CssParser.Parse(css.ToString(), 0, new List<string>());
        var spans = new HtmlParser().ParseDocument(html.ToString()).QuerySelectorAll("span");
        var resolver = new StyleResolver(rules, _ => { });

        var sw = Stopwatch.StartNew();
        foreach (var span in spans)
        {
            Assert.Equal(new Color(255, 0, 0), Resolve(resolver, span).Color);
        }

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"resolving took {sw.Elapsed}");
    }

    [Fact]
    public void RulesSharingACommonClass_ResolveInLinearTime()
    {
        const int count = 30_000;
        var css = new StringBuilder();
        var html = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            css.Append(".a.b").Append(i).Append("{color:red}");
            html.Append("<span class=\"a b").Append(i).Append("\">x</span>");
        }

        var rules = CssParser.Parse(css.ToString(), 0, new List<string>());
        var spans = new HtmlParser().ParseDocument(html.ToString()).QuerySelectorAll("span");
        var resolver = new StyleResolver(rules, _ => { });

        var sw = Stopwatch.StartNew();
        foreach (var span in spans)
        {
            Assert.Equal(new Color(255, 0, 0), Resolve(resolver, span).Color);
        }

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"resolving took {sw.Elapsed}");
    }
}
