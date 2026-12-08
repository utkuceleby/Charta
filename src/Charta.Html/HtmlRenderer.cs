using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Charta;
using Charta.Html.Css;
using Charta.Imaging;

namespace Charta.Html;

/// <summary>
/// Walks a parsed HTML tree and drives Charta's fluent API to lay it out. The cascade is resolved by
/// <see cref="StyleResolver"/>; anything outside the supported subset is reported through
/// <see cref="HtmlRenderOptions.OnUnsupported"/> and skipped — never thrown.
/// </summary>
internal sealed class HtmlRenderer
{
    private readonly HtmlRenderOptions _options;
    private readonly StyleResolver _resolver;
    private readonly Action<string> _report;
    private readonly HashSet<string> _linkSchemes;

    private static readonly string[] DefaultLinkSchemes = ["http", "https", "mailto"];

    // Deeper element trees are skipped: they would exhaust the stack long before they could be laid out.
    private const int MaxNestingDepth = 256;

    // Span and size limits of the HTML table model.
    private const int MaxColumnSpan = 1000;
    private const int MaxRowSpan = 65534;
    private const int MaxColumns = 1000;
    private const int MaxRows = 65534;

    // The width available to the current container's children, in points; null when unknown. Used to
    // resolve percentage widths. Saved and restored around each block that establishes a new width.
    private double? _basis;

    // How many element levels the walk is currently inside, block and inline alike.
    private int _depth;

    private HtmlRenderer(HtmlRenderOptions options, StyleResolver resolver, Action<string> report)
    {
        _options = options;
        _resolver = resolver;
        _report = report;
        _linkSchemes = new HashSet<string>(options.AllowedLinkSchemes ?? DefaultLinkSchemes, StringComparer.OrdinalIgnoreCase);
    }

    public static void Render(IContainer container, string html, HtmlRenderOptions options)
    {
        var document = new HtmlParser().ParseDocument(html);

        // One deduplicating sink shared by parse-time and resolve-time diagnostics.
        var reported = new HashSet<string>(StringComparer.Ordinal);
        void Report(string message)
        {
            if (options.OnUnsupported is { } sink && reported.Add(message))
            {
                sink(message);
            }
        }

        var order = 0;
        var rules = new List<CssRule>();
        var parseMessages = new List<string>();
        foreach (var styleEl in document.QuerySelectorAll("style"))
        {
            rules.AddRange(CssParser.Parse(styleEl.TextContent, order, parseMessages));
            order += 10_000;
        }

        foreach (var message in parseMessages)
        {
            Report(message);
        }

        var renderer = new HtmlRenderer(options, new StyleResolver(rules, Report), Report);

        var root = new ComputedStyle
        {
            Display = DisplayKind.Block,
            FontSize = options.BaseFontSize,
            FontFamily = options.BaseFontFamily,
            Color = options.BaseColor,
        };

        renderer._basis = options.ContentWidth;
        var body = (INode?)document.Body ?? document.DocumentElement;

        // The body is not a nesting level of its own; its children are the first.
        renderer.RenderNodes(container, body.ChildNodes, root);
    }

    /// <summary>Renders an element's content one nesting level deeper, or skips it past the depth limit.</summary>
    private void RenderContainerContent(IContainer container, IEnumerable<INode> children, ComputedStyle style)
    {
        _depth++;
        try
        {
            if (_depth > MaxNestingDepth)
            {
                ReportTooDeep();
                return;
            }

            RenderNodes(container, children, style);
        }
        finally
        {
            _depth--;
        }
    }

    /// <summary>Renders a node list into a container: a single text block if all inline, else a column.</summary>
    private void RenderNodes(IContainer container, IEnumerable<INode> children, ComputedStyle style)
    {
        if (AllInline(children))
        {
            RenderInlineBlock(container, children, style);
        }
        else
        {
            container.Column(col => RenderBlockFlow(col, children, style));
        }
    }

    private void RenderBlockFlow(IColumnDescriptor col, IEnumerable<INode> children, ComputedStyle parentStyle)
    {
        var inlineRun = new List<INode>();

        void FlushInline()
        {
            if (inlineRun.Any(HasVisibleInline))
            {
                var run = inlineRun.ToList();
                RenderInlineBlock(col.Item(), run, parentStyle);
            }

            inlineRun.Clear();
        }

        foreach (var node in children)
        {
            if (node is IElement element)
            {
                var style = _resolver.Resolve(element, parentStyle);
                if (style.Display == DisplayKind.None)
                {
                    continue;
                }

                if (IsBlockLevel(style.Display))
                {
                    FlushInline();
                    RenderBlockElement(col, element, style);
                    continue;
                }
            }

            inlineRun.Add(node);
        }

        FlushInline();
    }

    private void RenderBlockElement(IColumnDescriptor col, IElement element, ComputedStyle style)
    {
        ResolveWidth(style);
        var tag = element.LocalName.ToLowerInvariant();
        var box = ApplyBox(col.Item(), style);

        var savedBasis = _basis;
        _basis = ContentBasis(style);
        try
        {
            switch (style.Display)
            {
                case DisplayKind.Table:
                    RenderTable(box, element, style);
                    return;
                case DisplayKind.Flex:
                    RenderFlex(box, element, style);
                    return;
                case DisplayKind.ListItem:
                    // A stray list-item outside a list: render its content as a block.
                    RenderContainerContent(box, element.ChildNodes, style);
                    return;
            }

            switch (tag)
            {
                case "hr":
                    box.LineHorizontal(Math.Max(style.BorderThickness, 1), style.BorderColor);
                    return;
                case "ul" or "ol":
                    RenderList(box, element, style);
                    return;
                case "img":
                    RenderImage(box, element, style);
                    return;
                case "a" when element.GetAttribute("href") is { Length: > 0 } href && !href.StartsWith('#'):
                    if (IsAllowedLink(href))
                    {
                        RenderContainerContent(box.Hyperlink(href), element.ChildNodes, style);
                    }
                    else
                    {
                        Report($"link target \"{Truncate(href)}\" is not allowed; rendered as plain text");
                        RenderContainerContent(box, element.ChildNodes, style);
                    }

                    return;
            }

            RenderContainerContent(box, element.ChildNodes, style);
        }
        finally
        {
            _basis = savedBasis;
        }
    }

    private void RenderInlineBlock(IContainer container, IEnumerable<INode> nodes, ComputedStyle style)
    {
        // A run of inline content becomes one rich-text block; images inside are not representable here.
        container.Text(text =>
        {
            switch (style.TextAlign)
            {
                case TextAlign.Center: text.AlignCenter(); break;
                case TextAlign.Right: text.AlignRight(); break;
                case TextAlign.Justify: text.Justify(); break;
                default: text.AlignLeft(); break;
            }

            text.LineSpacing(style.LineHeight);
            var state = new InlineState();
            foreach (var node in nodes)
            {
                AppendInline(text, node, style, state);
            }

            if (!state.WroteAnything)
            {
                text.Span(" "); // never emit an empty text block
            }
        });
    }

    private void AppendInline(ITextContentDescriptor text, INode node, ComputedStyle style, InlineState state)
    {
        switch (node)
        {
            case IText textNode:
                // white-space: pre keeps runs of spaces and newlines; otherwise they collapse.
                var content = style.WhiteSpace == WhiteSpaceKind.Pre
                    ? textNode.Data
                    : CollapseWhitespace(textNode.Data, state);
                content = Transform(content, style.TextTransform);
                if (content.Length > 0)
                {
                    StyleSpan(text.Span(content), style);
                    state.WroteAnything = true;
                    if (style.WhiteSpace == WhiteSpaceKind.Pre)
                    {
                        state.AtLineStart = content[^1] == '\n';
                    }
                }

                break;

            case IElement element:
                _depth++;
                try
                {
                    if (_depth > MaxNestingDepth)
                    {
                        ReportTooDeep();
                        return;
                    }

                    AppendInlineElement(text, element, style, state);
                }
                finally
                {
                    _depth--;
                }

                break;

            default:
                break;
        }
    }

    private void AppendInlineElement(ITextContentDescriptor text, IElement element, ComputedStyle style, InlineState state)
    {
        var childStyle = _resolver.Resolve(element, style);
        if (childStyle.Display == DisplayKind.None)
        {
            return;
        }

        var tag = element.LocalName.ToLowerInvariant();
        if (tag == "br")
        {
            StyleSpan(text.Span("\n"), style);
            state.AtLineStart = true;
            return;
        }

        if (tag == "img")
        {
            Report("inline <img> is not supported; place it as a block-level element");
            return;
        }

        foreach (var child in element.ChildNodes)
        {
            AppendInline(text, child, childStyle, state);
        }
    }

    private static void StyleSpan(ITextSpanDescriptor span, ComputedStyle style)
    {
        if (MapFamily(style.FontFamily) is { } family)
        {
            span.FontFamily(family);
        }

        span.FontSize(style.FontSize).FontColor(style.Color);
        if (style.Weight >= 700)
        {
            span.Bold();
        }
        else if (style.Weight >= 600)
        {
            span.SemiBold();
        }

        if (style.Italic)
        {
            span.Italic();
        }

        if (style.Underline)
        {
            span.Underline();
        }

        if (style.LineThrough)
        {
            span.Strikethrough();
        }

        if (style.LetterSpacing != 0)
        {
            span.LetterSpacing(style.LetterSpacing);
        }

        switch (style.VerticalAlign)
        {
            case VerticalAlignKind.Super: span.Superscript(); break;
            case VerticalAlignKind.Sub: span.Subscript(); break;
            default: break;
        }
    }

    private void RenderList(IContainer container, IElement listElement, ComputedStyle style)
    {
        var ordered = listElement.LocalName.Equals("ol", StringComparison.OrdinalIgnoreCase);
        var markerWidth = style.FontSize * 1.7;

        container.Column(col =>
        {
            var index = 1;
            foreach (var child in listElement.Children)
            {
                if (!child.LocalName.Equals("li", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var itemStyle = _resolver.Resolve(child, style);
                if (itemStyle.Display == DisplayKind.None)
                {
                    continue;
                }

                var marker = MarkerText(itemStyle.ListStyleType, ordered, index);
                var body = child;
                col.Item().Row(row =>
                {
                    row.Spacing(2);
                    row.ConstantItem(markerWidth).Text(marker).FontSize(itemStyle.FontSize).FontColor(itemStyle.Color);
                    RenderContainerContent(row.RelativeItem(), body.ChildNodes, itemStyle);
                });
                index++;
            }
        });
    }

    private static string MarkerText(ListMarker marker, bool ordered, int index) => marker switch
    {
        ListMarker.None => string.Empty,
        ListMarker.Decimal => $"{index}.",
        ListMarker.Circle => "◦",
        ListMarker.Square => "▪",
        _ => ordered ? $"{index}." : "•",
    };

    /// <summary>
    /// Maps a flex container to a Charta Row (or Column for <c>flex-direction: column</c>). Items with
    /// an explicit width become fixed columns; the rest share the remaining space, weighted by
    /// <c>flex-grow</c> (defaulting to an equal share). When every item is fixed-width,
    /// <c>justify-content</c> distributes the free space with spacer items. Cross-axis alignment is
    /// not modeled.
    /// </summary>
    private void RenderFlex(IContainer container, IElement element, ComputedStyle style)
    {
        var items = new List<(IElement Element, ComputedStyle Style)>();
        foreach (var child in element.Children)
        {
            var childStyle = _resolver.Resolve(child, style);
            if (childStyle.Display != DisplayKind.None)
            {
                ResolveWidth(childStyle);
                items.Add((child, childStyle));
            }
        }

        if (items.Count == 0)
        {
            return;
        }

        if (style.FlexDirection == FlexDirection.Column)
        {
            container.Column(col =>
            {
                if (style.Gap > 0)
                {
                    col.Spacing(style.Gap);
                }

                foreach (var (child, childStyle) in items)
                {
                    RenderFlexItem(ApplyBox(col.Item(), childStyle), child, childStyle);
                }
            });
            return;
        }

        // justify-content only has room to act when no item grows to fill the row.
        var allFixed = items.TrueForAll(i => i.Style.Width is not null);
        var (lead, between, trail) = SpacerWeights(allFixed ? style.JustifyContent : JustifyContentKind.Start);

        container.Row(row =>
        {
            if (style.Gap > 0)
            {
                row.Spacing(style.Gap);
            }

            if (lead > 0)
            {
                row.RelativeItem(lead);
            }

            for (var i = 0; i < items.Count; i++)
            {
                var (child, childStyle) = items[i];
                // Width is already consumed by ConstantItem; don't reapply it in the box.
                var cell = childStyle.Width is { } w
                    ? row.ConstantItem(w)
                    : row.RelativeItem(childStyle.FlexGrow > 0 ? childStyle.FlexGrow : 1);
                RenderFlexItem(ApplyBox(cell, childStyle, applyWidth: false), child, childStyle);

                if (between > 0 && i < items.Count - 1)
                {
                    row.RelativeItem(between);
                }
            }

            if (trail > 0)
            {
                row.RelativeItem(trail);
            }
        });
    }

    /// <summary>Spacer weights (leading, between-items, trailing) that realize a justify-content value.</summary>
    private static (double Lead, double Between, double Trail) SpacerWeights(JustifyContentKind justify) => justify switch
    {
        JustifyContentKind.End => (1, 0, 0),
        JustifyContentKind.Center => (1, 0, 1),
        JustifyContentKind.SpaceBetween => (0, 1, 0),
        JustifyContentKind.SpaceAround => (1, 2, 1),
        JustifyContentKind.SpaceEvenly => (1, 1, 1),
        _ => (0, 0, 0),
    };

    private void RenderFlexItem(IContainer container, IElement element, ComputedStyle style)
    {
        var savedBasis = _basis;
        _basis = ContentBasis(style);
        try
        {
            RenderContainerContent(container, element.ChildNodes, style);
        }
        finally
        {
            _basis = savedBasis;
        }
    }

    private void RenderTable(IContainer container, IElement table, ComputedStyle style)
    {
        var captions = new List<(IElement Element, ComputedStyle Style)>();
        foreach (var child in table.Children)
        {
            if (child.LocalName == "caption"
                && _resolver.Resolve(child, style) is { Display: not DisplayKind.None } captionStyle)
            {
                captions.Add((child, captionStyle));
            }
        }

        var (headerRows, bodyRows) = CollectRows(table, e => _resolver.Resolve(e, style).Display, out var truncated);
        if (truncated)
        {
            Report($"table has more than {MaxRows} rows; the extra rows were dropped");
        }

        if (captions.Count == 0)
        {
            RenderTableGrid(container, headerRows, bodyRows, style);
            return;
        }

        // Captions sit above the grid, as with the default caption-side: top.
        container.Column(col =>
        {
            foreach (var (caption, captionStyle) in captions)
            {
                RenderContainerContent(ApplyBox(col.Item(), captionStyle), caption.ChildNodes, captionStyle);
            }

            if (headerRows.Count + bodyRows.Count > 0)
            {
                RenderTableGrid(col.Item(), headerRows, bodyRows, style);
            }
        });
    }

    private void RenderTableGrid(
        IContainer container,
        List<TableRowSource> headerRows,
        List<TableRowSource> bodyRows,
        ComputedStyle style)
    {
        if (headerRows.Count + bodyRows.Count == 0)
        {
            return;
        }

        var header = headerRows.ConvertAll(r => CollectCells(r.Nodes, style));
        var body = bodyRows.ConvertAll(r => CollectCells(r.Nodes, style));

        long widest = 0;
        foreach (var row in header.Concat(body))
        {
            long width = 0;
            foreach (var cell in row)
            {
                width += cell.ColumnSpan;
            }

            widest = Math.Max(widest, width);
        }

        if (widest > MaxColumns)
        {
            Report($"table has more than {MaxColumns} columns; the extra columns were dropped");
        }

        var columnCount = (int)Math.Clamp(widest, 1, MaxColumns);

        container.Table(t =>
        {
            t.ColumnsDefinition(cols =>
            {
                for (var i = 0; i < columnCount; i++)
                {
                    cols.RelativeColumn();
                }
            });

            if (header.Count > 0)
            {
                t.Header(h =>
                {
                    foreach (var row in header)
                    {
                        EmitRowCells(row, style, columnCount, () => h.Cell());
                    }
                });
            }

            foreach (var row in body)
            {
                EmitRowCells(row, style, columnCount, () => t.Cell());
            }
        });
    }

    /// <summary>
    /// The table's own rows, in document order: <c>thead</c> rows form the header; rows directly in the
    /// table, in <c>tbody</c> and in <c>tfoot</c> form the body. Rows of nested tables are not included.
    /// Display values are the user-agent defaults.
    /// </summary>
    internal static (List<TableRowSource> Header, List<TableRowSource> Body) CollectRows(IElement table) =>
        CollectRows(table, out _);

    /// <inheritdoc cref="CollectRows(IElement)"/>
    internal static (List<TableRowSource> Header, List<TableRowSource> Body) CollectRows(IElement table, out bool truncated)
    {
        var defaults = new StyleResolver([], _ => { });
        var root = new ComputedStyle();
        return CollectRows(table, e => defaults.Resolve(e, root).Display, out truncated);
    }

    /// <summary>
    /// Collects the rows of a table. Children that are neither rows nor row groups are not dropped:
    /// each run of them becomes an anonymous row, as in CSS 2.1 §17.2.1. At most <see cref="MaxRows"/>
    /// rows are kept; <paramref name="truncated"/> tells whether more were present.
    /// </summary>
    private static (List<TableRowSource> Header, List<TableRowSource> Body) CollectRows(
        IElement table,
        Func<IElement, DisplayKind> display,
        out bool truncated)
    {
        var header = new List<TableRowSource>();
        var body = new List<TableRowSource>();
        var dropped = false;

        void Add(List<TableRowSource> target, TableRowSource row)
        {
            if (header.Count + body.Count < MaxRows)
            {
                target.Add(row);
            }
            else
            {
                dropped = true;
            }
        }

        void Collect(INodeList nodes, List<TableRowSource> target, bool inTable)
        {
            var run = new List<INode>();

            void Flush()
            {
                if (run.Exists(HasVisibleInline))
                {
                    Add(target, new TableRowSource(null, run));
                    run = [];
                }
                else
                {
                    run.Clear();
                }
            }

            foreach (var node in nodes)
            {
                if (dropped)
                {
                    return;
                }

                if (node is IElement element)
                {
                    var part = Classify(element, display(element));
                    if (part == TablePart.Skip || (part == TablePart.Caption && inTable))
                    {
                        continue;
                    }

                    if (part == TablePart.Row)
                    {
                        Flush();
                        Add(target, new TableRowSource(element, element.ChildNodes));
                        continue;
                    }

                    if (part is TablePart.Header or TablePart.Group && inTable)
                    {
                        Flush();
                        Collect(element.ChildNodes, part == TablePart.Header ? header : body, inTable: false);
                        continue;
                    }
                }

                run.Add(node);
            }

            Flush();
        }

        Collect(table.ChildNodes, body, inTable: true);
        truncated = dropped;
        return (header, body);
    }

    /// <summary>
    /// The cells of a row. A run of content that is not a cell becomes one anonymous cell, so nothing
    /// inside a row is dropped.
    /// </summary>
    private List<TableCellSource> CollectCells(IEnumerable<INode> nodes, ComputedStyle tableStyle)
    {
        var cells = new List<TableCellSource>();
        var run = new List<INode>();

        void Flush()
        {
            if (run.Exists(HasVisibleInline))
            {
                cells.Add(new TableCellSource(tableStyle, run, 1, 1, Anonymous: true));
                run = [];
            }
            else
            {
                run.Clear();
            }
        }

        foreach (var node in nodes)
        {
            if (node is IElement element)
            {
                var cellStyle = _resolver.Resolve(element, tableStyle);
                var part = Classify(element, cellStyle.Display);
                if (part == TablePart.Skip)
                {
                    continue;
                }

                if (part == TablePart.Cell)
                {
                    Flush();
                    cells.Add(new TableCellSource(
                        cellStyle,
                        element.ChildNodes,
                        ParseSpan(element, "colspan", MaxColumnSpan),
                        ParseSpan(element, "rowspan", MaxRowSpan),
                        Anonymous: false));
                    continue;
                }
            }

            run.Add(node);
        }

        Flush();
        return cells;
    }

    /// <summary>The role of a table's descendant: by tag for HTML table elements, otherwise by display.</summary>
    private static TablePart Classify(IElement element, DisplayKind display)
    {
        if (element.LocalName is "script" or "style" or "template" or "colgroup" or "col"
            || display == DisplayKind.None)
        {
            return TablePart.Skip;
        }

        return element.LocalName switch
        {
            "thead" => TablePart.Header,
            "tbody" or "tfoot" => TablePart.Group,
            "tr" => TablePart.Row,
            "td" or "th" => TablePart.Cell,
            "caption" => TablePart.Caption,
            _ => display switch
            {
                DisplayKind.TableRowGroup => TablePart.Group,
                DisplayKind.TableRow => TablePart.Row,
                DisplayKind.TableCell => TablePart.Cell,
                _ => TablePart.Other,
            },
        };
    }

    private void EmitRowCells(List<TableCellSource> cells, ComputedStyle tableStyle, int columnCount, Func<ITableCellDescriptor> newCell)
    {
        var column = 0;
        foreach (var source in cells)
        {
            // Only a row wider than the column limit gets here: its extra cells are dropped rather than
            // wrapped onto a new row.
            if (column >= columnCount)
            {
                break;
            }

            var cell = newCell();
            var colspan = Math.Min(source.ColumnSpan, columnCount - column);
            column += colspan;
            if (colspan > 1)
            {
                cell.ColumnSpan(colspan);
            }

            if (source.RowSpan > 1)
            {
                cell.RowSpan(source.RowSpan);
            }

            if (source.Anonymous)
            {
                RenderContainerContent(cell.Padding(3), source.Nodes, tableStyle);
                continue;
            }

            // A default cell padding keeps text off the gridlines; author padding overrides it.
            var cellStyle = source.Style;
            IContainer content = cellStyle is { PaddingTop: 0, PaddingRight: 0, PaddingBottom: 0, PaddingLeft: 0 }
                ? cell.Padding(3)
                : cell;
            content = ApplyBox(content, cellStyle);
            RenderContainerContent(content, source.Nodes, cellStyle);
        }
    }

    private void RenderImage(IContainer container, IElement element, ComputedStyle style)
    {
        var src = element.GetAttribute("src");
        var alt = element.GetAttribute("alt");
        if (LoadImage(src) is not { } bytes)
        {
            Report($"could not load <img src=\"{Truncate(src)}\">");
            return;
        }

        if (!CanDecode(bytes))
        {
            Report($"could not decode <img src=\"{Truncate(src)}\">");
            return;
        }

        var target = style.Width is { } w ? container.Width(w) : container;
        target.Image(bytes, alt);
    }

    private byte[]? LoadImage(string? src)
    {
        if (string.IsNullOrWhiteSpace(src))
        {
            return null;
        }

        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = src.IndexOf(',', StringComparison.Ordinal);
            if (comma > 0 && src[..comma].Contains("base64", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    return Convert.FromBase64String(src[(comma + 1)..]);
                }
                catch (FormatException)
                {
                    return null;
                }
            }

            return null;
        }

        if (_options.ResourceResolver is { } resolve)
        {
            return resolve(src) is { LongLength: <= ContainedFileReader.MaxBytes } bytes ? bytes : null;
        }

        return ContainedFileReader.TryRead(_options.BasePath, src);
    }

    /// <summary>
    /// Decodes the image in a throwaway document, so bytes Charta cannot read are reported here
    /// instead of failing the whole document later.
    /// </summary>
    private static bool CanDecode(byte[] bytes)
    {
        try
        {
            Document.Create(d => d.Page(p => p.Content().Image(bytes)))
                .GeneratePdf(Stream.Null, new PdfSaveOptions { Compress = false });
            return true;
        }
        catch (ImageFormatException)
        {
            return false;
        }
    }

    /// <summary>Turns a percentage width into an absolute one against the current basis, if known.</summary>
    private void ResolveWidth(ComputedStyle style)
    {
        if (style.Width is not null || style.WidthPercent is not { } pct)
        {
            return;
        }

        if (_basis is { } basis)
        {
            style.Width = basis * pct / 100.0;
        }
        else
        {
            Report("percentage width needs HtmlRenderOptions.ContentWidth to resolve");
        }
    }

    /// <summary>The width available to an element's children: its own width (or the inherited basis) less padding.</summary>
    private double? ContentBasis(ComputedStyle style)
    {
        var outer = style.Width ?? _basis;
        if (outer is not { } width)
        {
            return null;
        }

        var inner = width - style.PaddingLeft - style.PaddingRight;
        if (style.Width is null)
        {
            // The element fills the basis, so its own margins reduce what is left for children.
            inner -= style.MarginLeft + style.MarginRight;
        }

        return Math.Max(0, inner);
    }

    /// <summary>Wraps a container with margin, width, background, border, and padding, innermost last.</summary>
    private static IContainer ApplyBox(IContainer container, ComputedStyle style, bool applyWidth = true)
    {
        var c = container;
        if (style.MarginTop != 0 || style.MarginRight != 0 || style.MarginBottom != 0 || style.MarginLeft != 0)
        {
            c = c.Padding(style.MarginLeft, style.MarginTop, style.MarginRight, style.MarginBottom);
        }

        if (applyWidth && style.Width is { } w)
        {
            c = c.Width(w);
        }

        if (style.BackgroundColor is { } bg)
        {
            c = c.Background(bg);
        }

        if (style.BorderThickness > 0)
        {
            c = c.Border(style.BorderThickness, style.BorderColor);
        }

        if (style.PaddingTop != 0 || style.PaddingRight != 0 || style.PaddingBottom != 0 || style.PaddingLeft != 0)
        {
            c = c.Padding(style.PaddingLeft, style.PaddingTop, style.PaddingRight, style.PaddingBottom);
        }

        return c;
    }

    private static bool IsBlockLevel(DisplayKind display) => display
        is DisplayKind.Block or DisplayKind.ListItem or DisplayKind.Table or DisplayKind.InlineBlock or DisplayKind.Flex;

    private static bool AllInline(IEnumerable<INode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is IElement)
            {
                // Elements are inspected lazily in block flow; treat presence of any element as "maybe block".
                return false;
            }
        }

        return true;
    }

    private static bool HasVisibleInline(INode node) => node switch
    {
        IText t => t.Data.Trim().Length > 0,
        IElement => true,
        _ => false,
    };

    /// <summary>A span attribute clamped to [1, <paramref name="max"/>]; missing or invalid values are 1.</summary>
    private static int ParseSpan(IElement element, string attribute, int max) =>
        int.TryParse(element.GetAttribute(attribute), out var n) && n > 0 ? Math.Min(n, max) : 1;

    private static string? MapFamily(string? family)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return null;
        }

        // Generic families have no portable mapping (Charta bundles no fonts); fall back to the
        // document's default font. Register a concrete family and name it for a specific look.
        return family.ToLowerInvariant() switch
        {
            "monospace" or "serif" or "sans-serif" or "cursive" or "fantasy"
                or "system-ui" or "ui-monospace" or "ui-sans-serif" or "ui-serif" => null,
            _ => family,
        };
    }

    /// <summary>Collapses runs of whitespace to single spaces (CSS <c>white-space: normal</c>).</summary>
    private static string CollapseWhitespace(string text, InlineState state)
    {
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = true;
                continue;
            }

            if (pendingSpace && (sb.Length > 0 || !state.AtLineStart))
            {
                sb.Append(' ');
            }

            pendingSpace = false;
            sb.Append(ch);
            state.AtLineStart = false;
        }

        if (pendingSpace && !state.AtLineStart && sb.Length >= 0)
        {
            // Preserve a single trailing space so adjacent inline elements stay separated.
            sb.Append(' ');
        }

        return sb.ToString();
    }

    private static string Transform(string text, TextTransformKind transform)
    {
        switch (transform)
        {
            case TextTransformKind.Uppercase:
                return text.ToUpperInvariant();
            case TextTransformKind.Lowercase:
                return text.ToLowerInvariant();
            case TextTransformKind.Capitalize:
                var chars = text.ToCharArray();
                var atStart = true;
                for (var i = 0; i < chars.Length; i++)
                {
                    if (char.IsWhiteSpace(chars[i]))
                    {
                        atStart = true;
                    }
                    else
                    {
                        if (atStart)
                        {
                            chars[i] = char.ToUpperInvariant(chars[i]);
                        }

                        atStart = false;
                    }
                }

                return new string(chars);
            default:
                return text;
        }
    }

    /// <summary>
    /// Whether <paramref name="href"/> is an absolute URI with an allowed scheme. Relative targets
    /// have nothing to resolve against in a PDF, so they are not linked either.
    /// </summary>
    private bool IsAllowedLink(string href) =>
        Uri.TryCreate(href, UriKind.Absolute, out var uri) && _linkSchemes.Contains(uri.Scheme);

    private void Report(string message) => _report(message);

    private void ReportTooDeep() => Report($"elements nested deeper than {MaxNestingDepth} levels were skipped");

    private static string Truncate(string? s) => s is null ? string.Empty : s.Length <= 40 ? s : s[..40] + "…";

    private sealed class InlineState
    {
        public bool AtLineStart = true;

        public bool WroteAnything;
    }

    /// <summary>A table row: a row element, or (with no element) an anonymous row around other content.</summary>
    internal sealed record TableRowSource(IElement? Element, IEnumerable<INode> Nodes);

    /// <summary>A table cell, or an anonymous cell around content that is not a cell.</summary>
    private sealed record TableCellSource(
        ComputedStyle Style,
        IEnumerable<INode> Nodes,
        int ColumnSpan,
        int RowSpan,
        bool Anonymous);

    private enum TablePart
    {
        Skip,
        Header,
        Group,
        Row,
        Cell,
        Caption,
        Other,
    }
}
