using System.Collections.Concurrent;
using System.Text;
using System.Text.Unicode;

namespace Charta.Cos;

/// <summary>
/// A PDF name object (ISO 32000-2 §7.3.5), held as its raw bytes (after <c>#xx</c> decoding). Two names are equal
/// when their bytes are equal. Names made with <see cref="Get"/> (the generator's fixed names and the well-known
/// <see cref="CosNames"/>) are interned; names read from a file are made with <see cref="FromBytes"/>, and names that
/// vary per document with <see cref="FromString"/>. Both reuse an interned instance when one has the same bytes and
/// otherwise allocate a private one, so neither untrusted input nor generated names grow the process-wide table.
/// </summary>
internal sealed class CosName : CosValue, IEquatable<CosName>
{
    private static readonly ConcurrentDictionary<string, CosName> Interned = new(StringComparer.Ordinal);

    private readonly byte[] _bytes;
    private readonly int _hash;

    private CosName(string value, byte[] bytes)
    {
        Value = value;
        _bytes = bytes;
        var hash = default(HashCode);
        hash.AddBytes(bytes);
        _hash = hash.ToHashCode();
    }

    /// <summary>The name as text, for display and lookups: its bytes as UTF-8 when valid, otherwise as Latin-1.</summary>
    public string Value { get; }

    /// <summary>The raw bytes of the name (without the slash, <c>#xx</c> escapes decoded).</summary>
    public ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>Number of interned names (diagnostics and tests).</summary>
    internal static int InternedCount => Interned.Count;

    /// <summary>The interned name whose bytes are the UTF-8 encoding of <paramref name="value"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> contains a NUL character.</exception>
    public static CosName Get(string value)
    {
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("A name cannot contain a NUL character.", nameof(value));
        }

        return Interned.GetOrAdd(value, static v => new CosName(v, Encoding.UTF8.GetBytes(v)));
    }

    /// <summary>
    /// The name whose bytes are the UTF-8 encoding of <paramref name="value"/>, made as <see cref="FromBytes"/> makes
    /// it: never added to the intern table. For names that vary per document or come from input.
    /// </summary>
    public static CosName FromString(string value) => FromBytes(Encoding.UTF8.GetBytes(value));

    /// <summary>
    /// A name with exactly these raw bytes: the interned instance when one has the same bytes, otherwise a new
    /// instance that is not added to the intern table.
    /// </summary>
    public static CosName FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (!Utf8.IsValid(bytes))
        {
            return new CosName(Encoding.Latin1.GetString(bytes), bytes.ToArray());
        }

        var value = Encoding.UTF8.GetString(bytes);
        return Interned.TryGetValue(value, out var known) && known.Bytes.SequenceEqual(bytes)
            ? known
            : new CosName(value, bytes.ToArray());
    }

    public override void Write(PdfWriter writer)
    {
        var sb = new StringBuilder(_bytes.Length + 1);
        sb.Append('/');
        foreach (var b in _bytes)
        {
            // Regular characters may appear verbatim; everything else uses the #xx escape (§7.3.5).
            var isRegular = b is > 0x20 and < 0x7F && b is not ((byte)'#' or (byte)'/' or (byte)'(' or (byte)')'
                or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'%');
            if (isRegular)
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('#').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        writer.WriteAscii(sb.ToString());
    }

    public bool Equals(CosName? other) =>
        ReferenceEquals(this, other)
        || (other is not null && _hash == other._hash && _bytes.AsSpan().SequenceEqual(other._bytes));

    public override bool Equals(object? obj) => obj is CosName other && Equals(other);

    public override int GetHashCode() => _hash;

    public override string ToString() => "/" + Value;
}

/// <summary>Pre-interned names used throughout the writer.</summary>
internal static class CosNames
{
    public static readonly CosName Type = CosName.Get("Type");
    public static readonly CosName Subtype = CosName.Get("Subtype");
    public static readonly CosName Catalog = CosName.Get("Catalog");
    public static readonly CosName Pages = CosName.Get("Pages");
    public static readonly CosName Page = CosName.Get("Page");
    public static readonly CosName Kids = CosName.Get("Kids");
    public static readonly CosName Count = CosName.Get("Count");
    public static readonly CosName Parent = CosName.Get("Parent");
    public static readonly CosName MediaBox = CosName.Get("MediaBox");
    public static readonly CosName Contents = CosName.Get("Contents");
    public static readonly CosName Resources = CosName.Get("Resources");
    public static readonly CosName Font = CosName.Get("Font");
    public static readonly CosName BaseFont = CosName.Get("BaseFont");
    public static readonly CosName Encoding = CosName.Get("Encoding");
    public static readonly CosName Length = CosName.Get("Length");
    public static readonly CosName Filter = CosName.Get("Filter");
    public static readonly CosName FlateDecode = CosName.Get("FlateDecode");
    public static readonly CosName Root = CosName.Get("Root");
    public static readonly CosName Size = CosName.Get("Size");
    public static readonly CosName Id = CosName.Get("ID");
    public static readonly CosName XRef = CosName.Get("XRef");
    public static readonly CosName W = CosName.Get("W");
    public static readonly CosName Index = CosName.Get("Index");
    public static readonly CosName Type0 = CosName.Get("Type0");
    public static readonly CosName CidFontType2 = CosName.Get("CIDFontType2");
    public static readonly CosName IdentityH = CosName.Get("Identity-H");
    public static readonly CosName Identity = CosName.Get("Identity");
    public static readonly CosName DescendantFonts = CosName.Get("DescendantFonts");
    public static readonly CosName ToUnicode = CosName.Get("ToUnicode");
    public static readonly CosName CidSystemInfo = CosName.Get("CIDSystemInfo");
    public static readonly CosName Registry = CosName.Get("Registry");
    public static readonly CosName Ordering = CosName.Get("Ordering");
    public static readonly CosName Supplement = CosName.Get("Supplement");
    public static readonly CosName FontDescriptor = CosName.Get("FontDescriptor");
    public static readonly CosName FontName = CosName.Get("FontName");
    public static readonly CosName Flags = CosName.Get("Flags");
    public static readonly CosName FontBBox = CosName.Get("FontBBox");
    public static readonly CosName ItalicAngle = CosName.Get("ItalicAngle");
    public static readonly CosName Ascent = CosName.Get("Ascent");
    public static readonly CosName Descent = CosName.Get("Descent");
    public static readonly CosName CapHeight = CosName.Get("CapHeight");
    public static readonly CosName StemV = CosName.Get("StemV");
    public static readonly CosName FontFile2 = CosName.Get("FontFile2");
    public static readonly CosName Length1 = CosName.Get("Length1");
    public static readonly CosName DW = CosName.Get("DW");
    public static readonly CosName CidToGidMap = CosName.Get("CIDToGIDMap");
    public static readonly CosName XObject = CosName.Get("XObject");
    public static readonly CosName Image = CosName.Get("Image");
    public static readonly CosName Width = CosName.Get("Width");
    public static readonly CosName Height = CosName.Get("Height");
    public static readonly CosName BitsPerComponent = CosName.Get("BitsPerComponent");
    public static readonly CosName ColorSpace = CosName.Get("ColorSpace");
    public static readonly CosName DeviceGray = CosName.Get("DeviceGray");
    public static readonly CosName DeviceRgb = CosName.Get("DeviceRGB");
    public static readonly CosName DeviceCmyk = CosName.Get("DeviceCMYK");
    public static readonly CosName Indexed = CosName.Get("Indexed");
    public static readonly CosName DctDecode = CosName.Get("DCTDecode");
    public static readonly CosName SMask = CosName.Get("SMask");
    public static readonly CosName Annots = CosName.Get("Annots");
    public static readonly CosName Annot = CosName.Get("Annot");
    public static readonly CosName Link = CosName.Get("Link");
    public static readonly CosName Rect = CosName.Get("Rect");
    public static readonly CosName Border = CosName.Get("Border");
    public static readonly CosName A = CosName.Get("A");
    public static readonly CosName S = CosName.Get("S");
    public static readonly CosName Uri = CosName.Get("URI");
    public static readonly CosName Dest = CosName.Get("Dest");
    public static readonly CosName Names = CosName.Get("Names");
    public static readonly CosName Dests = CosName.Get("Dests");
    public static readonly CosName Outlines = CosName.Get("Outlines");
    public static readonly CosName First = CosName.Get("First");
    public static readonly CosName Last = CosName.Get("Last");
    public static readonly CosName Next = CosName.Get("Next");
    public static readonly CosName Prev = CosName.Get("Prev");
    public static readonly CosName Title = CosName.Get("Title");
    public static readonly CosName Xyz = CosName.Get("XYZ");
    public static readonly CosName Metadata = CosName.Get("Metadata");
    public static readonly CosName Xml = CosName.Get("XML");
    public static readonly CosName Info = CosName.Get("Info");
    public static readonly CosName Author = CosName.Get("Author");
    public static readonly CosName Subject = CosName.Get("Subject");
    public static readonly CosName Keywords = CosName.Get("Keywords");
    public static readonly CosName Creator = CosName.Get("Creator");
    public static readonly CosName Producer = CosName.Get("Producer");
    public static readonly CosName CreationDate = CosName.Get("CreationDate");
    public static readonly CosName AcroForm = CosName.Get("AcroForm");
    public static readonly CosName Fields = CosName.Get("Fields");
    public static readonly CosName SigFlags = CosName.Get("SigFlags");
    public static readonly CosName FT = CosName.Get("FT");
    public static readonly CosName Sig = CosName.Get("Sig");
    public static readonly CosName Widget = CosName.Get("Widget");
    public static readonly CosName T = CosName.Get("T");
    public static readonly CosName V = CosName.Get("V");
    public static readonly CosName ByteRange = CosName.Get("ByteRange");
    public static readonly CosName SubFilter = CosName.Get("SubFilter");
    public static readonly CosName AdobePpkLite = CosName.Get("Adobe.PPKLite");
    public static readonly CosName EtsiCadesDetached = CosName.Get("ETSI.CAdES.detached");
    public static readonly CosName Reason = CosName.Get("Reason");
    public static readonly CosName Location = CosName.Get("Location");
    public static readonly CosName ContactInfo = CosName.Get("ContactInfo");
    public static readonly CosName M = CosName.Get("M");
    public static readonly CosName Name = CosName.Get("Name");
    public static readonly CosName Ap = CosName.Get("AP");
    public static readonly CosName N = CosName.Get("N");
    public static readonly CosName P = CosName.Get("P");
    public static readonly CosName F = CosName.Get("F");
    public static readonly CosName OutputIntents = CosName.Get("OutputIntents");
    public static readonly CosName OutputIntent = CosName.Get("OutputIntent");
    public static readonly CosName GtsPdfA1 = CosName.Get("GTS_PDFA1");
    public static readonly CosName OutputConditionIdentifier = CosName.Get("OutputConditionIdentifier");
    public static readonly CosName DestOutputProfile = CosName.Get("DestOutputProfile");
}
