using Charta.Cos;
using Charta.FontDiscovery;

namespace Charta.PDFFiller.Appearance;

/// <summary>Which font draws each character of a field's display text.</summary>
internal sealed class FontPlan(
    string text,
    AppearanceFont[] fontAt,
    AppearanceFont primary,
    AppearanceFont? substitute,
    IReadOnlyList<int> missing,
    bool usedLastResort)
{
    /// <summary>The display text.</summary>
    internal string Text { get; } = text;

    /// <summary>The font of each UTF-16 index of <see cref="Text"/> (both halves of a surrogate pair share one).</summary>
    internal AppearanceFont[] FontAt { get; } = fontAt;

    /// <summary>The field's main font: the line metrics and auto-size use it, and characters no font has are its .notdef.</summary>
    internal AppearanceFont Primary { get; } = primary;

    /// <summary>The embedded font the field's /DA should name because the /DA font could not draw the text, or null.</summary>
    internal AppearanceFont? Substitute { get; } = substitute;

    /// <summary>The characters no font has (drawn as .notdef).</summary>
    internal IReadOnlyList<int> Missing { get; } = missing;

    /// <summary>True when some characters were drawn in standard Helvetica because neither the /DA font nor a fallback font could be used.</summary>
    internal bool UsedLastResort { get; } = usedLastResort;
}

/// <summary>What the font provider keeps between saves of one form: the /DR names it gave and the fonts it parsed.</summary>
internal sealed class AppearanceFontCache
{
    /// <summary>The /DR /Font name each fallback face got, so a later save reuses it.</summary>
    internal Dictionary<FontFace, CosName> FallbackNames { get; } = [];

    /// <summary>The objects added to the document so far, so a later save of the form reuses them.</summary>
    internal GeneratedObjects Objects { get; } = new();

    /// <summary>The program and widths of each embedded /DR font examined (null when unusable); each stream is decoded once.</summary>
    internal Dictionary<CosDictionary, EmbeddedFont?> EmbeddedPrograms { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The embedded /DR fonts found unusable because their /W array is over the width budget (reported by every save).</summary>
    internal HashSet<CosDictionary> WidthsOverBudget { get; } = new(ReferenceEqualityComparer.Instance);
}
