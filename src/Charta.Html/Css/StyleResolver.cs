using AngleSharp.Dom;

namespace Charta.Html.Css;

/// <summary>
/// Resolves an element's computed style: user-agent defaults for its tag, then author rules ordered
/// by specificity and source order, then the inline <c>style</c> attribute — all layered over the
/// properties inherited from the parent.
/// </summary>
internal sealed class StyleResolver
{
    private readonly List<CssRule> _rules;
    private readonly Action<string> _report;

    // Rule positions bucketed by the most selective part of their selector: the id, else the rarest
    // class, else the type, else none. An element only needs the rules in its own buckets, so
    // resolving stays fast however many rules the stylesheets hold. The key comparisons are the
    // ones SimpleSelector.Matches uses.
    private readonly Dictionary<string, List<int>> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> _byClass = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> _byType = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<int> _universal = [];

    public StyleResolver(List<CssRule> rules, Action<string> report)
    {
        _rules = rules;
        _report = report;

        // A rule is filed under its least common class, so rules that share a class such as ".a.b0",
        // ".a.b1" spread out instead of piling into one bucket.
        var classCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            foreach (var cls in rule.Selector.Classes.Distinct(StringComparer.Ordinal))
            {
                classCounts[cls] = classCounts.GetValueOrDefault(cls) + 1;
            }
        }

        for (var i = 0; i < rules.Count; i++)
        {
            var selector = rules[i].Selector;
            if (selector.Id is { } id)
            {
                Bucket(_byId, id).Add(i);
            }
            else if (selector.Classes.Count > 0)
            {
                var rarest = selector.Classes[0];
                foreach (var cls in selector.Classes)
                {
                    if (classCounts[cls] < classCounts[rarest])
                    {
                        rarest = cls;
                    }
                }

                Bucket(_byClass, rarest).Add(i);
            }
            else if (selector.Type is { } type)
            {
                Bucket(_byType, type).Add(i);
            }
            else
            {
                _universal.Add(i);
            }
        }
    }

    public ComputedStyle Resolve(IElement element, ComputedStyle parent)
    {
        var style = parent.InheritForChild();
        ApplyUserAgentDefaults(element, style);

        var matched = Candidates(element)
            .Select(i => _rules[i])
            .Where(r => r.Selector.Matches(element))
            .OrderBy(r => r.Selector.Specificity)
            .ThenBy(r => r.Order)
            .ToList();

        foreach (var rule in matched)
        {
            Apply(rule.Declarations, style, parent);
        }

        if (element.GetAttribute("style") is { Length: > 0 } inline)
        {
            Apply(CssParser.ParseDeclarations(inline), style, parent);
        }

        return style;
    }

    private static List<int> Bucket(Dictionary<string, List<int>> buckets, string key)
    {
        if (!buckets.TryGetValue(key, out var bucket))
        {
            bucket = [];
            buckets[key] = bucket;
        }

        return bucket;
    }

    /// <summary>
    /// The positions of the rules that can match <paramref name="element"/>, ascending and without
    /// repeats, so the ordering in <see cref="Resolve"/> sees them as it would see the full list.
    /// </summary>
    private List<int> Candidates(IElement element)
    {
        var candidates = new List<int>(_universal);
        if (element.Id is { Length: > 0 } id && _byId.TryGetValue(id, out var byId))
        {
            candidates.AddRange(byId);
        }

        foreach (var cls in element.ClassList)
        {
            if (_byClass.TryGetValue(cls, out var byClass))
            {
                candidates.AddRange(byClass);
            }
        }

        if (_byType.TryGetValue(element.LocalName, out var byType))
        {
            candidates.AddRange(byType);
        }

        candidates.Sort();

        // A class listed twice on the element would otherwise add its rules twice.
        var count = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (count == 0 || candidates[i] != candidates[count - 1])
            {
                candidates[count++] = candidates[i];
            }
        }

        candidates.RemoveRange(count, candidates.Count - count);
        return candidates;
    }

    private static void ApplyUserAgentDefaults(IElement element, ComputedStyle style)
    {
        var tag = element.LocalName.ToLowerInvariant();
        switch (tag)
        {
            case "h1": Heading(style, 2.0); break;
            case "h2": Heading(style, 1.5); break;
            case "h3": Heading(style, 1.17); break;
            case "h4": Heading(style, 1.0); break;
            case "h5": Heading(style, 0.83); break;
            case "h6": Heading(style, 0.75); break;

            case "p":
                style.Display = DisplayKind.Block;
                style.MarginBottom = style.FontSize * 0.7;
                break;

            case "div" or "section" or "article" or "header" or "footer" or "main" or "nav" or "figure" or "form" or "fieldset":
                style.Display = DisplayKind.Block;
                break;

            case "blockquote":
                style.Display = DisplayKind.Block;
                style.MarginLeft = style.FontSize * 2;
                style.MarginBottom = style.FontSize * 0.5;
                break;

            case "ul" or "ol":
                style.Display = DisplayKind.Block;
                style.MarginBottom = style.FontSize * 0.5;
                style.ListStyleType = tag == "ol" ? ListMarker.Decimal : ListMarker.Disc;
                break;

            case "li":
                style.Display = DisplayKind.ListItem;
                break;

            case "table": style.Display = DisplayKind.Table; break;
            case "caption": style.TextAlign = TextAlign.Center; break;
            case "thead" or "tbody" or "tfoot": style.Display = DisplayKind.TableRowGroup; break;
            case "tr": style.Display = DisplayKind.TableRow; break;
            case "td": style.Display = DisplayKind.TableCell; break;
            case "th":
                style.Display = DisplayKind.TableCell;
                style.Weight = 700;
                style.TextAlign = TextAlign.Center;
                break;

            case "hr": style.Display = DisplayKind.Block; break;
            case "img": style.Display = DisplayKind.InlineBlock; break;

            case "b" or "strong": style.Weight = 700; break;
            case "i" or "em" or "cite" or "var": style.Italic = true; break;
            case "u" or "ins": style.Underline = true; break;
            case "s" or "del" or "strike": style.LineThrough = true; break;
            case "small": style.FontSize *= 0.83; break;
            case "sub": style.VerticalAlign = VerticalAlignKind.Sub; break;
            case "sup": style.VerticalAlign = VerticalAlignKind.Super; break;
            case "a":
                style.Underline = true;
                style.Color = new Charta.Color(0, 0, 238);
                break;
            case "code" or "kbd" or "samp": style.FontFamily = "monospace"; break;
            case "pre":
                style.Display = DisplayKind.Block;
                style.FontFamily = "monospace";
                style.WhiteSpace = WhiteSpaceKind.Pre;
                style.MarginBottom = style.FontSize * 0.5;
                break;
            default: break;
        }
    }

    private static void Heading(ComputedStyle style, double scale)
    {
        style.Display = DisplayKind.Block;
        style.Weight = 700;
        style.FontSize *= scale;
        style.MarginTop = style.FontSize * 0.35;
        style.MarginBottom = style.FontSize * 0.35;
    }

    private void Apply(IReadOnlyDictionary<string, string> declarations, ComputedStyle style, ComputedStyle parent)
    {
        foreach (var (name, value) in declarations)
        {
            ApplyOne(name, value, style, parent);
        }
    }

    private void ApplyOne(string name, string value, ComputedStyle style, ComputedStyle parent)
    {
        var em = style.FontSize;
        switch (name)
        {
            case "display":
                var display = value.ToLowerInvariant();
                if (display is "grid" or "inline-grid")
                {
                    // Grid is deliberately out of scope; fall back to block flow.
                    _report("CSS grid layout is not supported (use flexbox or tables)");
                    style.Display = DisplayKind.Block;
                    break;
                }

                style.Display = display switch
                {
                    "block" => DisplayKind.Block,
                    "inline" => DisplayKind.Inline,
                    "inline-block" => DisplayKind.InlineBlock,
                    "list-item" => DisplayKind.ListItem,
                    "flex" or "inline-flex" => DisplayKind.Flex,
                    "table" => DisplayKind.Table,
                    "table-row-group" or "table-header-group" or "table-footer-group" => DisplayKind.TableRowGroup,
                    "table-row" => DisplayKind.TableRow,
                    "table-cell" => DisplayKind.TableCell,
                    "none" => DisplayKind.None,
                    _ => style.Display,
                };
                break;

            case "font-size":
                if (CssValues.ParseLength(value, parent.FontSize, parent.FontSize) is { } fs)
                {
                    style.FontSize = fs;
                }

                break;

            case "font-family":
                style.FontFamily = FirstFamily(value);
                break;

            case "font-weight":
                style.Weight = value.ToLowerInvariant() switch
                {
                    "bold" => 700,
                    "normal" => 400,
                    "bolder" => Math.Min(900, style.Weight + 300),
                    "lighter" => Math.Max(100, style.Weight - 300),
                    _ => int.TryParse(value, out var w) ? Math.Clamp(w, 1, 1000) : style.Weight,
                };
                break;

            case "font-style":
                style.Italic = value.ToLowerInvariant() is "italic" or "oblique";
                break;

            case "font":
                _report("CSS 'font' shorthand is not supported; use the longhand properties");
                break;

            case "color":
                if (CssValues.ParseColor(value) is { } c)
                {
                    style.Color = c;
                }

                break;

            case "background-color" or "background":
                if (CssValues.ParseColor(value) is { } bg)
                {
                    style.BackgroundColor = bg;
                }
                else if (name == "background")
                {
                    _report("CSS 'background' shorthand supports only a solid color");
                }

                break;

            case "text-align":
                style.TextAlign = value.ToLowerInvariant() switch
                {
                    "center" => TextAlign.Center,
                    "right" or "end" => TextAlign.Right,
                    "justify" => TextAlign.Justify,
                    _ => TextAlign.Left,
                };
                break;

            case "text-decoration" or "text-decoration-line":
                var deco = value.ToLowerInvariant();
                style.Underline = deco.Contains("underline", StringComparison.Ordinal);
                style.LineThrough = deco.Contains("line-through", StringComparison.Ordinal);
                break;

            case "letter-spacing":
                style.LetterSpacing = value.Equals("normal", StringComparison.OrdinalIgnoreCase)
                    ? 0
                    : CssValues.ParseLength(value, em) ?? style.LetterSpacing;
                break;

            case "line-height":
                style.LineHeight = ParseLineHeight(value, em) ?? style.LineHeight;
                break;

            case "vertical-align":
                style.VerticalAlign = value.ToLowerInvariant() switch
                {
                    "super" => VerticalAlignKind.Super,
                    "sub" => VerticalAlignKind.Sub,
                    _ => VerticalAlignKind.Baseline,
                };
                break;

            case "width":
                style.Width = CssValues.ParseLength(value, em);
                // A percentage width is resolved later against the container width, if one is known.
                style.WidthPercent = style.Width is null && value.EndsWith('%') && CssValues.TryNumber(value.TrimEnd('%'), out var pct)
                    ? pct
                    : style.WidthPercent;
                break;

            case "justify-content":
                style.JustifyContent = value.ToLowerInvariant() switch
                {
                    "center" => JustifyContentKind.Center,
                    "flex-end" or "end" or "right" => JustifyContentKind.End,
                    "space-between" => JustifyContentKind.SpaceBetween,
                    "space-around" => JustifyContentKind.SpaceAround,
                    "space-evenly" => JustifyContentKind.SpaceEvenly,
                    _ => JustifyContentKind.Start,
                };
                break;

            case "align-items" or "align-self" or "align-content":
                _report($"CSS '{name}' (cross-axis alignment) is not supported");
                break;

            case "list-style-type" or "list-style":
                style.ListStyleType = value.ToLowerInvariant() switch
                {
                    var v when v.Contains("circle", StringComparison.Ordinal) => ListMarker.Circle,
                    var v when v.Contains("square", StringComparison.Ordinal) => ListMarker.Square,
                    var v when v.Contains("decimal", StringComparison.Ordinal) => ListMarker.Decimal,
                    var v when v.Contains("none", StringComparison.Ordinal) => ListMarker.None,
                    _ => ListMarker.Disc,
                };
                break;

            case "border" or "border-top" or "border-bottom" or "border-left" or "border-right":
                ApplyBorderShorthand(value, style);
                break;

            case "border-width": style.BorderThickness = CssValues.ParseLength(value, em) ?? style.BorderThickness; break;
            case "border-color": style.BorderColor = CssValues.ParseColor(value) ?? style.BorderColor; break;

            case "margin": ApplyBox(value, em, (t, r, b, l) => (style.MarginTop, style.MarginRight, style.MarginBottom, style.MarginLeft) = (t, r, b, l)); break;
            case "margin-top": style.MarginTop = CssValues.ParseLength(value, em) ?? style.MarginTop; break;
            case "margin-right": style.MarginRight = CssValues.ParseLength(value, em) ?? style.MarginRight; break;
            case "margin-bottom": style.MarginBottom = CssValues.ParseLength(value, em) ?? style.MarginBottom; break;
            case "margin-left": style.MarginLeft = CssValues.ParseLength(value, em) ?? style.MarginLeft; break;

            case "flex-direction":
                style.FlexDirection = value.StartsWith("column", StringComparison.OrdinalIgnoreCase) ? FlexDirection.Column : FlexDirection.Row;
                break;

            case "flex-grow":
                style.FlexGrow = CssValues.TryNumber(value, out var g) ? g : style.FlexGrow;
                break;

            case "flex":
                // Shorthand: the first number is flex-grow (e.g. "1", "1 1 0%").
                var firstToken = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (firstToken is not null && CssValues.TryNumber(firstToken, out var flexGrow))
                {
                    style.FlexGrow = flexGrow;
                }
                else if (value.Equals("auto", StringComparison.OrdinalIgnoreCase) || value.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    style.FlexGrow = value.Equals("auto", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                }

                break;

            case "gap" or "column-gap" or "row-gap":
                style.Gap = CssValues.ParseLength(value.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? value, em) ?? style.Gap;
                break;

            case "white-space":
                style.WhiteSpace = value.ToLowerInvariant() is "pre" or "pre-wrap" or "pre-line"
                    ? WhiteSpaceKind.Pre
                    : WhiteSpaceKind.Normal;
                break;

            case "text-transform":
                style.TextTransform = value.ToLowerInvariant() switch
                {
                    "uppercase" => TextTransformKind.Uppercase,
                    "lowercase" => TextTransformKind.Lowercase,
                    "capitalize" => TextTransformKind.Capitalize,
                    _ => TextTransformKind.None,
                };
                break;

            case "padding": ApplyBox(value, em, (t, r, b, l) => (style.PaddingTop, style.PaddingRight, style.PaddingBottom, style.PaddingLeft) = (t, r, b, l)); break;
            case "padding-top": style.PaddingTop = CssValues.ParseLength(value, em) ?? style.PaddingTop; break;
            case "padding-right": style.PaddingRight = CssValues.ParseLength(value, em) ?? style.PaddingRight; break;
            case "padding-bottom": style.PaddingBottom = CssValues.ParseLength(value, em) ?? style.PaddingBottom; break;
            case "padding-left": style.PaddingLeft = CssValues.ParseLength(value, em) ?? style.PaddingLeft; break;

            default:
                break;
        }
    }

    private static void ApplyBorderShorthand(string value, ComputedStyle style)
    {
        foreach (var token in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (CssValues.ParseLength(token, style.FontSize) is { } len)
            {
                style.BorderThickness = len;
            }
            else if (CssValues.ParseColor(token) is { } col)
            {
                style.BorderColor = col;
            }
        }

        if (style.BorderThickness == 0)
        {
            style.BorderThickness = 1; // "border: solid" with no width still draws a hairline.
        }
    }

    private static void ApplyBox(string value, double em, Action<double, double, double, double> set)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => CssValues.ParseLength(p, em) ?? 0)
            .ToArray();

        double t, r, b, l;
        switch (parts.Length)
        {
            case 1: t = r = b = l = parts[0]; break;
            case 2: t = b = parts[0]; r = l = parts[1]; break;
            case 3: t = parts[0]; r = l = parts[1]; b = parts[2]; break;
            case >= 4: t = parts[0]; r = parts[1]; b = parts[2]; l = parts[3]; break;
            default: return;
        }

        set(t, r, b, l);
    }

    private static double? ParseLineHeight(string value, double em)
    {
        if (value.Equals("normal", StringComparison.OrdinalIgnoreCase))
        {
            return 1.2;
        }

        // A unitless number is a direct multiplier; a length is divided by the font size.
        if (CssValues.TryNumber(value, out var mult))
        {
            return mult;
        }

        return CssValues.ParseLength(value, em) is { } len && em > 0 && double.IsFinite(len / em) ? len / em : null;
    }

    private static string FirstFamily(string value)
    {
        var first = value.Split(',')[0].Trim().Trim('"', '\'');
        return first;
    }
}
