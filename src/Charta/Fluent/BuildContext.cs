using Charta.FontDiscovery;
using Charta.Fonts;
using Charta.Imaging;

namespace Charta.Fluent;

/// <summary>
/// Per-generation state for turning the fluent description into an element tree. PdfFont instances
/// track glyph usage per document, so they are cached here — one per face per generation — and
/// images are deduplicated so a logo repeated on every page embeds once.
/// </summary>
internal sealed class BuildContext
{
    /// <summary>
    /// The families tried, in order, for the default font when no font is registered. The form filler
    /// (Charta.PDFFiller) reads it as its default fallback list instead of keeping a copy.
    /// </summary>
    internal static IReadOnlyList<string> DefaultFamilies { get; } =
        ["Segoe UI", "Arial", "Helvetica Neue", "Helvetica", "DejaVu Sans", "Liberation Sans", "Noto Sans"];

    private readonly Dictionary<FontFace, PdfFont> _fonts = [];
    private readonly Dictionary<object, PdfImage> _images = [];
    private FontChain? _defaultChain;

    /// <summary>
    /// The deepest container nesting built into the element tree. Measuring and drawing recurse along
    /// the tree, so deeper content is replaced by a placeholder that reports a diagnostic.
    /// </summary>
    internal const int MaxDepth = 512;

    /// <summary>
    /// The longest chain of elements, wrappers included, built into the element tree: one container
    /// can stack any number of wrappers, so the container limit alone does not bound the recursion.
    /// </summary>
    internal const int MaxElementDepth = 4096;

    /// <summary>The container nesting level currently being built.</summary>
    internal int Depth { get; set; }

    /// <summary>The number of elements, wrappers included, above the container currently being built.</summary>
    internal int ElementDepth { get; set; }

    /// <summary>Set once some content was replaced because it was nested too deeply.</summary>
    internal bool DepthLimitReached { get; set; }

    /// <summary>The page number repeating bands are currently being built for.</summary>
    public int CurrentPage { get; set; } = 1;

    /// <summary>Known only during the second pass of a TotalPages() document.</summary>
    public int? TotalPages { get; init; }

    public FontChain ResolveFonts(string? familyName, int weight, bool italic)
    {
        var isDefault = familyName is null && weight == 400 && !italic;
        if (isDefault && _defaultChain is not null)
        {
            return _defaultChain;
        }

        FontFace? face = null;
        if (familyName is not null)
        {
            face = FontManager.Resolve(familyName, weight, italic);
            if (face is null)
            {
                throw new InvalidOperationException(
                    $"Font family '{familyName}' was not found. Register it with FontManager.RegisterFont, or use a family installed on this system.");
            }
        }
        else
        {
            // Registered fonts win the default slot: explicit registration is the reproducible path.
            face = FontManager.ResolveDefault(weight, italic);
            if (face is null)
            {
                foreach (var candidate in DefaultFamilies)
                {
                    face = FontManager.Resolve(candidate, weight, italic);
                    if (face is not null)
                    {
                        break;
                    }
                }
            }

            if (face is null)
            {
                throw new InvalidOperationException(
                    "No usable default font was found on this system. Register one via FontManager.RegisterFont, or set an explicit installed family with .FontFamily(...).");
            }
        }

        var chain = new FontChain(GetFont(face)) { SyntheticItalic = italic && !face.IsItalic };
        if (isDefault)
        {
            _defaultChain = chain;
        }

        return chain;
    }

    private PdfFont GetFont(FontFace face)
    {
        if (!_fonts.TryGetValue(face, out var font))
        {
            font = PdfFont.FromParsed(face.GetParsedFont());
            _fonts[face] = font;
        }

        return font;
    }

    /// <summary>Returns one PdfImage per distinct source, so repeated placements share the XObject.</summary>
    public PdfImage GetImage(object key, ReadOnlyMemory<byte> data)
    {
        if (!_images.TryGetValue(key, out var image))
        {
            image = PdfImage.FromBytes(data);
            _images[key] = image;
        }

        return image;
    }
}
