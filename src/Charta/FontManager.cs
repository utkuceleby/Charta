using Charta.FontDiscovery;

namespace Charta;

/// <summary>
/// Global font registration. Registering fonts explicitly is the recommended path — it makes output
/// reproducible across machines and containers. When a family is not registered, Charta falls back
/// to scanning the operating system's font directories.
/// </summary>
public static class FontManager
{
    private static readonly FontRegistry Registry = new();

    /// <summary>Registers every face in the given font data (TTF or TTC).</summary>
    public static void RegisterFont(byte[] fontData)
    {
        ArgumentNullException.ThrowIfNull(fontData);
        Registry.Register(fontData);
    }

    /// <summary>Registers every face in the given font stream (TTF or TTC).</summary>
    public static void RegisterFont(Stream fontStream)
    {
        ArgumentNullException.ThrowIfNull(fontStream);
        using var buffer = new MemoryStream();
        fontStream.CopyTo(buffer);
        Registry.Register(buffer.ToArray());
    }

    /// <summary>Registers every face in the given font file (TTF or TTC).</summary>
    public static void RegisterFontFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Registry.Register(path);
    }

    /// <summary>
    /// Removes every registered face of the family, matched case-insensitively as resolution matches it. Documents
    /// built afterwards resolve the family again, from the operating system's fonts when it is installed there.
    /// Returns whether any face was removed.
    /// </summary>
    public static bool Unregister(string familyName)
    {
        ArgumentNullException.ThrowIfNull(familyName);
        return Registry.Unregister(familyName);
    }

    internal static FontFace? Resolve(string familyName, int weight, bool italic) =>
        Registry.Resolve(familyName, weight, italic);

    internal static FontFace? ResolveDefault(int weight, bool italic) =>
        Registry.ResolveAnyRegistered(weight, italic);

    /// <summary>The first family, in list order, whose face maps the codepoint (see <see cref="FontRegistry.ResolveCovering"/>).</summary>
    internal static FontFace? ResolveCovering(IReadOnlyList<string> families, int codepoint, int weight, bool italic) =>
        Registry.ResolveCovering(families, codepoint, weight, italic);
}
