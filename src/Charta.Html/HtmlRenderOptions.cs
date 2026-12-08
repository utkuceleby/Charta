namespace Charta.Html;

/// <summary>Options controlling how <see cref="HtmlExtensions.Html"/> renders a fragment.</summary>
public sealed class HtmlRenderOptions
{
    /// <summary>The root font size in points, inherited by elements that do not set their own. Default: 12.</summary>
    public double BaseFontSize { get; init; } = 12;

    /// <summary>The root font family. When null, Charta's default font resolution applies.</summary>
    public string? BaseFontFamily { get; init; }

    /// <summary>The root text color. Default: black.</summary>
    public Color BaseColor { get; init; } = Color.Black;

    /// <summary>
    /// Directory that relative <c>&lt;img src&gt;</c> paths are resolved under. Paths that leave it
    /// (absolute, rooted, UNC, device, <c>file:</c> or <c>..</c> escapes) are not read, nor are files
    /// over 50 MB. Without it no file is read. Data URIs always work.
    /// </summary>
    /// <remarks>
    /// A <c>src</c> that starts with <c>\</c> or <c>/</c> or contains <c>:</c> is refused on every OS.
    /// Symbolic links, junctions and other reparse points below this directory are not followed (this
    /// includes OneDrive files-on-demand placeholders; use <see cref="ResourceResolver"/> for those),
    /// and empty files are skipped. On Windows the containment check ignores letter case; directories
    /// with per-directory case sensitivity enabled are not distinguished. An image that is not read is
    /// reported through <see cref="OnUnsupported"/> as <c>could not load</c>, whatever the reason.
    /// Ignored when <see cref="ResourceResolver"/> is set.
    /// </remarks>
    public string? BasePath { get; init; }

    /// <summary>
    /// Supplies the bytes for <c>&lt;img src&gt;</c> values that are not data URIs. When set, every
    /// such <c>src</c> is passed to it verbatim and its bytes are used (null = not found); Charta then
    /// reads no files. When null, only relative paths under <see cref="BasePath"/> are read; without
    /// <see cref="BasePath"/> no file is read.
    /// </summary>
    /// <remarks>
    /// Results over 50 MB are not used and are reported as <c>could not load</c>. The resolver is
    /// called once per <c>&lt;img&gt;</c> each time the document is generated, with no caching, so
    /// repeated sources should be cached by the resolver. Exceptions it throws are not caught and
    /// propagate out of document generation.
    /// </remarks>
    public Func<string, byte[]?>? ResourceResolver { get; init; }

    /// <summary>
    /// The URI schemes an <c>&lt;a href&gt;</c> may link to, matched without regard to case. When null,
    /// <c>http</c>, <c>https</c> and <c>mailto</c> are allowed.
    /// </summary>
    public IReadOnlyCollection<string>? AllowedLinkSchemes { get; init; }

    /// <summary>
    /// The width available to the content, in points — usually the page width minus its margins. When
    /// set, percentage widths (<c>width: 50%</c>) resolve against it (and against resolved parent
    /// widths when nested); when null, percentage widths are reported as unsupported.
    /// </summary>
    public double? ContentWidth { get; init; }

    /// <summary>
    /// Invoked once per distinct unsupported feature encountered (an unknown CSS property value, a
    /// selector combinator, an inline image, and so on). Rendering never throws for these — the
    /// feature is skipped and reported here.
    /// </summary>
    public Action<string>? OnUnsupported { get; init; }
}
