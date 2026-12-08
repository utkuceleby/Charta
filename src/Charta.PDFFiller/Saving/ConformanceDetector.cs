using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.Reading;

namespace Charta.PDFFiller.Saving;

/// <summary>The conformance an input declares in its XMP metadata; null parts are not declared.</summary>
/// <param name="PdfAPart">The PDF/A part (ISO 19005-n), from <c>pdfaid:part</c>.</param>
/// <param name="PdfUaPart">The PDF/UA part (ISO 14289-n), from <c>pdfuaid:part</c>.</param>
internal readonly record struct Conformance(int? PdfAPart, int? PdfUaPart)
{
    /// <summary>True when the input declares PDF/A: every font of a generated appearance must be embedded.</summary>
    internal bool IsPdfA => PdfAPart is not null;

    /// <summary>True when the input declares PDF/A or PDF/UA, which v1 does not guarantee to preserve.</summary>
    internal bool IsDeclared => PdfAPart is not null || PdfUaPart is not null;
}

/// <summary>
/// Reads the PDF/A and PDF/UA identification from the catalog's /Metadata XMP stream (ISO 32000-2 §14.3.2). The
/// <c>part</c> property is accepted in both RDF forms: the attribute form (<c>pdfaid:part="2"</c>) and the element form
/// (<c>&lt;pdfaid:part&gt;2&lt;/pdfaid:part&gt;</c>). The prefixes tried are the customary one (<c>pdfaid</c>,
/// <c>pdfuaid</c>) unless the packet binds it to another namespace, and the first <see cref="MaxBoundPrefixes"/> prefixes
/// the packet binds to the schema's namespace (<c>http://www.aiim.org/pdfa/ns/id/</c>,
/// <c>http://www.aiim.org/pdfua/ns/id/</c>). An unprefixed <c>part</c> element is in the schema when the default
/// namespace declared on it, or else the nearest one declared before it, is the schema's.
/// It is a text scan, not an XML parse: a damaged packet still gives what it can, and nothing throws. Only the first
/// <see cref="MaxScanBytes"/> bytes are read, and every scan stops where no later match is possible, so a hostile packet
/// costs linear time.
/// </summary>
internal static class ConformanceDetector
{
    /// <summary>The most bytes of the decoded metadata stream that are scanned.</summary>
    internal const int MaxScanBytes = 1024 * 1024;

    /// <summary>The most prefixes bound to a schema's namespace that are tried.</summary>
    internal const int MaxBoundPrefixes = 8;

    private const string PdfANamespace = "http://www.aiim.org/pdfa/ns/id/";
    private const string PdfUaNamespace = "http://www.aiim.org/pdfua/ns/id/";
    private const string Part = "part";

    private static readonly CosName Metadata = CosName.Get("Metadata");
    private static readonly char[] TagDelimiters = ['<', '>'];

    /// <summary>The conformance the document's catalog /Metadata declares; nothing when it has none or it cannot be read.</summary>
    internal static Conformance Detect(PdfDocumentReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.Catalog.Get(Metadata) is not { } raw || reader.Resolve(raw) is not CosStream stream)
        {
            return default;
        }

        byte[] bytes;
        try
        {
            bytes = reader.DecodeStream(stream);
        }
        catch (PdfFormatException)
        {
            return default;
        }

        var text = Decode(bytes.AsSpan(0, Math.Min(bytes.Length, MaxScanBytes)));
        var declarations = Declarations(text);
        return new Conformance(
            PartOf(text, declarations, PdfANamespace, "pdfaid"),
            PartOf(text, declarations, PdfUaNamespace, "pdfuaid"));
    }

    /// <summary>The packet's text: UTF-16 or UTF-32 by byte order mark or leading zero bytes (XMP allows them), else UTF-8.</summary>
    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes is [0, 0, 0xFE, 0xFF, ..] or [0, 0, 0, not 0, ..])
        {
            return new UTF32Encoding(bigEndian: true, byteOrderMark: true).GetString(bytes);
        }

        if (bytes is [0xFF, 0xFE, 0, 0, ..] or [not 0, 0, 0, 0, ..])
        {
            return Encoding.UTF32.GetString(bytes);
        }

        if (bytes is [0xFE, 0xFF, ..] or [0, not 0, ..])
        {
            return Encoding.BigEndianUnicode.GetString(bytes);
        }

        if (bytes is [0xFF, 0xFE, ..] or [not 0, 0, ..])
        {
            return Encoding.Unicode.GetString(bytes);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// The value of the first <c>part</c> property in the schema <paramref name="ns"/>: under the customary prefix
    /// (unless the packet binds it elsewhere), under each prefix bound to <paramref name="ns"/>, then as an unprefixed
    /// element in the default namespace <paramref name="ns"/>.
    /// </summary>
    private static int? PartOf(string text, List<Declaration> declarations, string ns, string customary)
    {
        var prefixes = new List<string>();
        var customaryElsewhere = false;
        foreach (var declaration in declarations)
        {
            if (declaration.Prefix is not { } prefix)
            {
                continue;
            }

            if (string.Equals(declaration.Value, ns, StringComparison.Ordinal))
            {
                if (prefixes.Count < MaxBoundPrefixes && !prefixes.Contains(prefix, StringComparer.Ordinal))
                {
                    prefixes.Add(prefix);
                }
            }
            else if (string.Equals(prefix, customary, StringComparison.Ordinal))
            {
                customaryElsewhere = true;
            }
        }

        if (!customaryElsewhere && !prefixes.Contains(customary, StringComparer.Ordinal))
        {
            prefixes.Insert(0, customary);
        }

        foreach (var prefix in prefixes)
        {
            if (PartValue(text, prefix + ":" + Part, null) is { } part)
            {
                return part;
            }
        }

        // An unprefixed element is in the default namespace; an unprefixed attribute is in no namespace (XML Namespaces §6.2).
        var defaults = declarations.Where(d => d.Prefix is null).ToList();
        return defaults.Count == 0 ? null : PartValue(text, Part, end => InDefaultNamespace(defaults, end, ns));
    }

    /// <summary>
    /// True when the default namespace of the start tag that ends at <paramref name="end"/> is <paramref name="ns"/>: the
    /// last default declaration before the tag's '&gt;' (one on the tag itself, else the nearest one before it).
    /// </summary>
    private static bool InDefaultNamespace(List<Declaration> defaults, int end, string ns)
    {
        // The declarations are in text order: a binary search finds the last one before the tag's end.
        int lo = 0, hi = defaults.Count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (defaults[mid].Position < end)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return found >= 0 && string.Equals(defaults[found].Value, ns, StringComparison.Ordinal);
    }

    /// <summary>
    /// The positive integer of the first <paramref name="property"/> attribute (<c>name="n"</c>) or element
    /// (<c>&lt;name&gt;n&lt;</c>). With <paramref name="elementFilter"/>, only elements whose start tag passes it (given
    /// the position of the tag's '&gt;') count, and attributes do not.
    /// </summary>
    private static int? PartValue(string text, string property, Func<int, bool>? elementFilter)
    {
        for (var at = text.IndexOf(property, StringComparison.Ordinal); at >= 0; at = text.IndexOf(property, at + 1, StringComparison.Ordinal))
        {
            // The name must stand alone: an attribute follows white space, an element's start tag follows '<'.
            var before = at > 0 ? text[at - 1] : '\0';
            var i = at + property.Length;
            if (i < text.Length && (IsNameChar(text[i]) || text[i] == ':'))
            {
                continue;
            }

            if (before == '<')
            {
                // The start tag ends at the next '>'; a '<' first means it is broken. Stopping at either keeps every
                // element match to the text before the next one, so the scan stays linear.
                var close = text.IndexOfAny(TagDelimiters, i);
                if (close < 0)
                {
                    break;
                }

                if (text[close] == '<' || text[close - 1] == '/' || (elementFilter is not null && !elementFilter(close)))
                {
                    continue;
                }

                var end = text.IndexOf('<', close + 1);
                if (end < 0)
                {
                    break;
                }

                if (Positive(text.AsSpan(close + 1, end - close - 1)) is { } part)
                {
                    return part;
                }
            }
            else if (elementFilter is null && char.IsWhiteSpace(before))
            {
                i = SkipSpace(text, i);
                if (i < text.Length && text[i] == '=' && TryQuoted(text, SkipSpace(text, i + 1), out var value)
                    && Positive(value) is { } part)
                {
                    return part;
                }
            }
        }

        return null;
    }

    private static int? Positive(ReadOnlySpan<char> value) =>
        int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var part) && part > 0 ? part : null;

    /// <summary>
    /// The namespace declarations of the packet, in text order: <c>xmlns:prefix="ns"</c> (with its prefix) and
    /// <c>xmlns="ns"</c> (the default namespace, prefix null), each standing as an attribute after white space.
    /// </summary>
    private static List<Declaration> Declarations(string text)
    {
        const string Xmlns = "xmlns";
        var declarations = new List<Declaration>();
        for (var at = text.IndexOf(Xmlns, StringComparison.Ordinal); at >= 0; at = text.IndexOf(Xmlns, at + 1, StringComparison.Ordinal))
        {
            if (at == 0 || !char.IsWhiteSpace(text[at - 1]))
            {
                continue;
            }

            var i = at + Xmlns.Length;
            string? prefix = null;
            if (i < text.Length && text[i] == ':')
            {
                var start = ++i;
                while (i < text.Length && IsNameChar(text[i]))
                {
                    i++;
                }

                if (i == start)
                {
                    continue;
                }

                prefix = text[start..i];
            }
            else if (i < text.Length && IsNameChar(text[i]))
            {
                continue;
            }

            i = SkipSpace(text, i);
            if (i < text.Length && text[i] == '=' && TryQuoted(text, SkipSpace(text, i + 1), out var value))
            {
                declarations.Add(new Declaration(at, prefix, value.ToString()));
            }
        }

        return declarations;
    }

    /// <summary>
    /// The text between the quotes (' or ") that start at <paramref name="i"/>; false when there is none. The search for
    /// the closing quote stops at the next quote of that kind, so consecutive calls cover the text once.
    /// </summary>
    private static bool TryQuoted(string text, int i, out ReadOnlySpan<char> value)
    {
        value = default;
        if (i >= text.Length || text[i] is not ('"' or '\''))
        {
            return false;
        }

        var end = text.IndexOf(text[i], i + 1);
        if (end < 0)
        {
            return false;
        }

        value = text.AsSpan(i + 1, end - i - 1);
        return true;
    }

    private static int SkipSpace(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        return i;
    }

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.';

    /// <summary>One namespace declaration: where it is, its prefix (null for the default namespace) and its namespace.</summary>
    private readonly record struct Declaration(int Position, string? Prefix, string Value);
}
