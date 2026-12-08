using Charta.Fluent;
using Charta.Layout;
using Charta.Layout.Elements;

namespace Charta;

/// <summary>The element vocabulary. Style methods chain (each wraps the next); content methods fill the slot.</summary>
public static class ContainerExtensions
{
    private static ContainerImpl Impl(IContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);
        return container switch
        {
            ContainerImpl impl => impl,
            TableCellDescriptor cell => cell.Container,
            _ => throw new ArgumentException($"Unsupported container implementation: {container.GetType().Name}.", nameof(container)),
        };
    }

    /// <summary>Insets the content on all four sides, in points.</summary>
    public static IContainer Padding(this IContainer container, double all) =>
        container.Padding(all, all, all, all);

    /// <summary>Insets the content per side, in points.</summary>
    public static IContainer Padding(this IContainer container, double left, double top, double right, double bottom)
    {
        Impl(container).AddWrapper((_, e) => new PaddingElement(e, left, top, right, bottom));
        return container;
    }

    /// <summary>Insets the content left and right, in points.</summary>
    public static IContainer PaddingHorizontal(this IContainer container, double value) =>
        container.Padding(value, 0, value, 0);

    /// <summary>Insets the content top and bottom, in points.</summary>
    public static IContainer PaddingVertical(this IContainer container, double value) =>
        container.Padding(0, value, 0, value);

    /// <summary>Fills the container's bounds with a color behind the content.</summary>
    public static IContainer Background(this IContainer container, Color color)
    {
        Impl(container).AddWrapper((_, e) => new BackgroundElement(e, color.ToLayout()));
        return container;
    }

    /// <summary>Strokes a border around the container's bounds.</summary>
    public static IContainer Border(this IContainer container, double thickness) =>
        container.Border(thickness, Color.Black);

    /// <summary>Strokes a colored border around the container's bounds.</summary>
    public static IContainer Border(this IContainer container, double thickness, Color color)
    {
        Impl(container).AddWrapper((_, e) => new BorderElement(e, thickness, color.ToLayout()));
        return container;
    }

    /// <summary>Left-aligns the content within the available width.</summary>
    public static IContainer AlignLeft(this IContainer container) => Align(container, HorizontalAlignment.Left);

    /// <summary>Centers the content within the available width.</summary>
    public static IContainer AlignCenter(this IContainer container) => Align(container, HorizontalAlignment.Center);

    /// <summary>Right-aligns the content within the available width.</summary>
    public static IContainer AlignRight(this IContainer container) => Align(container, HorizontalAlignment.Right);

    /// <summary>Places the content at the top of the available height (the natural position).</summary>
    public static IContainer AlignTop(this IContainer container) => VerticalAlign(container, VerticalAlignment.Top);

    /// <summary>Places the content at the vertical middle of the available height (table cells, row items, fixed-height containers).</summary>
    public static IContainer AlignMiddle(this IContainer container) => VerticalAlign(container, VerticalAlignment.Middle);

    /// <summary>Places the content at the bottom of the available height (table cells, row items, fixed-height containers).</summary>
    public static IContainer AlignBottom(this IContainer container) => VerticalAlign(container, VerticalAlignment.Bottom);

    private static IContainer VerticalAlign(IContainer container, VerticalAlignment alignment)
    {
        Impl(container).AddWrapper((_, e) => new VerticalAlignElement(e, alignment));
        return container;
    }

    private static IContainer Align(IContainer container, HorizontalAlignment alignment)
    {
        Impl(container).AddWrapper((_, e) => new AlignElement(e, alignment));
        return container;
    }

    /// <summary>Forces an exact width in points.</summary>
    public static IContainer Width(this IContainer container, double value) =>
        Constrain(container, minWidth: value, maxWidth: value);

    /// <summary>Caps the width in points.</summary>
    public static IContainer MaxWidth(this IContainer container, double value) =>
        Constrain(container, maxWidth: value);

    /// <summary>Requires at least this width in points.</summary>
    public static IContainer MinWidth(this IContainer container, double value) =>
        Constrain(container, minWidth: value);

    /// <summary>Forces an exact height in points.</summary>
    public static IContainer Height(this IContainer container, double value) =>
        Constrain(container, minHeight: value, maxHeight: value);

    /// <summary>Caps the height in points.</summary>
    public static IContainer MaxHeight(this IContainer container, double value) =>
        Constrain(container, maxHeight: value);

    /// <summary>Requires at least this height in points.</summary>
    public static IContainer MinHeight(this IContainer container, double value) =>
        Constrain(container, minHeight: value);

    private static IContainer Constrain(
        IContainer container,
        double? minWidth = null,
        double? maxWidth = null,
        double? minHeight = null,
        double? maxHeight = null)
    {
        Impl(container).AddWrapper((_, e) => new ConstrainedElement(e, minWidth, maxWidth, minHeight, maxHeight));
        return container;
    }

    /// <summary>Fills the slot with a vertical stack that paginates across pages.</summary>
    public static void Column(this IContainer container, Action<IColumnDescriptor> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var descriptor = new ColumnDescriptor();
        content(descriptor);
        Impl(container).SetSource(descriptor.Build);
    }

    /// <summary>Fills the slot with a horizontal arrangement (rows do not paginate).</summary>
    public static void Row(this IContainer container, Action<IRowDescriptor> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var descriptor = new RowDescriptor();
        content(descriptor);
        Impl(container).SetSource(descriptor.Build);
    }

    /// <summary>Fills the slot with a text block. Style it via the returned descriptor.</summary>
    public static ITextDescriptor Text(this IContainer container, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var descriptor = new TextDescriptor(text);
        Impl(container).SetSource(descriptor.Build);
        return descriptor;
    }

    /// <summary>
    /// Fills the slot with a rich text block: styled spans, page numbers, and block alignment.
    /// </summary>
    public static void Text(this IContainer container, Action<ITextContentDescriptor> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var descriptor = new TextContentDescriptor();
        content(descriptor);
        Impl(container).SetSource(descriptor.Build);
    }

    /// <summary>Fills the slot with a PNG or JPEG image scaled to the available width. Pass <paramref name="altText"/> for a PDF/UA alternate description.</summary>
    public static void Image(this IContainer container, byte[] imageData, string? altText = null)
    {
        ArgumentNullException.ThrowIfNull(imageData);
        Impl(container).SetSource(ctx => new ImageElement(ctx.GetImage(imageData, imageData), altText));
    }

    /// <summary>Fills the slot with an image loaded from a file. Pass <paramref name="altText"/> for a PDF/UA alternate description.</summary>
    public static void Image(this IContainer container, string filePath, string? altText = null)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        var data = File.ReadAllBytes(filePath);
        Impl(container).SetSource(ctx => new ImageElement(ctx.GetImage(data, data), altText));
    }

    /// <summary>Fills the slot with a horizontal rule.</summary>
    public static void LineHorizontal(this IContainer container, double thickness) =>
        container.LineHorizontal(thickness, Color.Black);

    /// <summary>Fills the slot with a colored horizontal rule.</summary>
    public static void LineHorizontal(this IContainer container, double thickness, Color color) =>
        Impl(container).SetSource(_ => new LineElement(thickness, color.ToLayout()));

    /// <summary>Fills the slot with a forced page break.</summary>
    public static void PageBreak(this IContainer container) =>
        Impl(container).SetSource(_ => new PageBreakElement());

    /// <summary>Composes a reusable fragment into this container.</summary>
    public static void Component(this IContainer container, IComponent component)
    {
        ArgumentNullException.ThrowIfNull(component);
        component.Compose(container);
    }

    /// <summary>Makes the content a clickable link to an external URL.</summary>
    public static IContainer Hyperlink(this IContainer container, string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        Impl(container).AddWrapper((_, e) => new HyperlinkElement(e, url));
        return container;
    }

    /// <summary>Marks the content's position as a named target for <see cref="SectionLink"/>.</summary>
    public static IContainer Section(this IContainer container, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        Impl(container).AddWrapper((_, e) => new SectionElement(e, name, bookmarkTitle: null));
        return container;
    }

    /// <summary>Makes the content a clickable link to a <see cref="Section"/> in the same document.</summary>
    public static IContainer SectionLink(this IContainer container, string sectionName)
    {
        ArgumentNullException.ThrowIfNull(sectionName);
        Impl(container).AddWrapper((_, e) => new SectionLinkElement(e, sectionName));
        return container;
    }

    /// <summary>Adds the content's position to the PDF outline (bookmarks panel).</summary>
    public static IContainer Bookmark(this IContainer container, string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        Impl(container).AddWrapper((_, e) => new SectionElement(e, "bookmark:" + title, title));
        return container;
    }

    /// <summary>Stretches the content to fill the remaining space. Use as the last item of a column.</summary>
    public static IContainer Extend(this IContainer container)
    {
        Impl(container).AddWrapper((_, e) => new ExtendElement(e));
        return container;
    }

    /// <summary>
    /// Keeps the content on one page: moves it to the next page when it does not fit the rest of this one
    /// but fits a whole page; content taller than a page splits as usual.
    /// </summary>
    public static IContainer KeepTogether(this IContainer container)
    {
        Impl(container).AddWrapper((_, e) => new KeepTogetherElement(e));
        return container;
    }

    /// <summary>Fills the slot with stacked layers: watermarks and backgrounds below, stamps above.</summary>
    public static void Layers(this IContainer container, Action<ILayersDescriptor> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var descriptor = new LayersDescriptor();
        content(descriptor);
        Impl(container).SetSource(descriptor.Build);
    }

    /// <summary>
    /// Fills the slot with a fixed-size vector drawing. The callback draws onto a canvas of the given
    /// size in points, with a top-left origin. Content is clipped to the canvas bounds.
    /// </summary>
    public static void Canvas(this IContainer container, double width, double height, Action<ICanvas> draw, string? altText = null)
    {
        ArgumentNullException.ThrowIfNull(draw);
        Impl(container).SetSource(_ => new CanvasElement(width, height, draw, altText));
    }

    /// <summary>Fills the slot with an SVG image, scaled to the available width preserving aspect ratio. Pass <paramref name="altText"/> for a PDF/UA alternate description.</summary>
    public static void Svg(this IContainer container, string svgContent, string? altText = null)
    {
        ArgumentNullException.ThrowIfNull(svgContent);
        var image = Charta.Svg.SvgImage.Parse(svgContent);
        Impl(container).SetSource(_ => new SvgElement(image, altText));
    }

    /// <summary>Fills the slot with an SVG image loaded from a file.</summary>
    public static void SvgFile(this IContainer container, string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        container.Svg(File.ReadAllText(filePath));
    }

    /// <summary>Fills the slot with a table: defined columns, an optional repeating header, and cells.</summary>
    public static void Table(this IContainer container, Action<ITableDescriptor> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var descriptor = new TableDescriptor();
        content(descriptor);
        Impl(container).SetSource(descriptor.Build);
    }
}
