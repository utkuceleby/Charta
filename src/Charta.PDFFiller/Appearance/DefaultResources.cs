using Charta.Cos;
using Charta.Fonts;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Appearance;

/// <summary>
/// The fonts of the form's default resources, /AcroForm /DR /Font (ISO 32000-2 §12.7.3): which of them the appearance
/// can draw with, and adding entries. Every edit marks the object that holds the edited dictionary. A font found
/// unusable for a reason the document should hear about is reported to <paramref name="diagnostics"/> when given. In
/// the protected mode of a save (<see cref="ReadOnly"/>) /DR is only read.
/// </summary>
internal sealed class DefaultResources(PdfDocumentReader reader, FieldTree tree, AppearanceFontCache cache, List<FormDiagnostic>? diagnostics = null)
{
    /// <summary>
    /// The most glyph widths one font's /W array may assign (each <c>c_first c_last w</c> entry assigns up to 65,536);
    /// past it the font is unusable, so a small hostile array cannot cost unbounded time.
    /// </summary>
    internal const int MaxWidthAssignments = 1_000_000;

    private static readonly CosName DR = CosName.Get("DR");
    private static readonly CosName FontFile = CosName.Get("FontFile");
    private static readonly CosName FontFile3 = CosName.Get("FontFile3");
    private static readonly CosName Type1 = CosName.Get("Type1");
    private static readonly CosName MMType1 = CosName.Get("MMType1");
    private static readonly CosName TrueType = CosName.Get("TrueType");

    private readonly ChangeMarker _marker = new(reader, tree);

    /// <summary>
    /// True in the protected mode of a save: /DR must not change, so <see cref="Add"/> is a programming error
    /// (the callers keep their fonts in the appearances' own resources instead).
    /// </summary>
    internal bool ReadOnly { get; init; }

    /// <summary>The /DR /Font dictionary, or null when the form has none.</summary>
    internal CosDictionary? Fonts =>
        Resolve(Resolve(tree.AcroForm?.Get(DR)) is CosDictionary dr ? dr.Get(CosNames.Font) : null) as CosDictionary;

    /// <summary>The raw /DR /Font entry <paramref name="name"/> (a reference or a direct dictionary), or null.</summary>
    internal CosValue? Entry(CosName name) => Fonts?.Get(name);

    /// <summary>The /BaseFont of the /DR /Font entry <paramref name="name"/>, or null.</summary>
    internal CosName? BaseFont(CosName name) =>
        Resolve(Entry(name)) is CosDictionary font ? Resolve(font.Get(CosNames.BaseFont)) as CosName : null;

    /// <summary>
    /// The standard 14 font a simple font dictionary (Type1, MMType1 or TrueType) stands for when it has no embedded
    /// program and its /BaseFont is a standard name or a common alias of one (§9.6.2.2); else null.
    /// </summary>
    internal Standard14Font? StandardOf(CosDictionary font)
    {
        var subtype = Resolve(font.Get(CosNames.Subtype)) as CosName;
        if (subtype is null || !(subtype.Equals(Type1) || subtype.Equals(TrueType) || subtype.Equals(MMType1)))
        {
            return null;
        }

        if (Resolve(font.Get(CosNames.FontDescriptor)) is CosDictionary descriptor
            && (descriptor.ContainsKey(FontFile) || descriptor.ContainsKey(CosNames.FontFile2) || descriptor.ContainsKey(FontFile3)))
        {
            return null;
        }

        return Resolve(font.Get(CosNames.BaseFont)) is CosName baseFont ? Standard14Font.FromBaseFont(baseFont.Value) : null;
    }

    /// <summary>
    /// The TrueType program and glyph widths of a Type0/Identity-H font (§9.7.4) whose descendant is a CIDFontType2 with
    /// an identity CID-to-glyph map and a complete FontFile2 (neither font name carries a subset tag, §9.9.2); null for
    /// anything else, including a program that does not parse (<see cref="FontFormatException"/>) and a /W array over
    /// <see cref="MaxWidthAssignments"/>, which is also reported (<see cref="FormDiagnosticCode.ObjectSkipped"/>, under
    /// <paramref name="resourceName"/> when given). Each program is decoded and parsed once per form.
    /// </summary>
    internal EmbeddedFont? EmbeddedProgram(CosDictionary font, CosName? resourceName = null)
    {
        if (cache.EmbeddedPrograms.TryGetValue(font, out var known))
        {
            if (known is null && cache.WidthsOverBudget.Contains(font))
            {
                ReportWidthsOverBudget(resourceName);
            }

            return known;
        }

        EmbeddedFont? embedded = null;
        if (Resolve(font.Get(CosNames.Subtype)) is CosName subtype && subtype.Equals(CosNames.Type0)
            && Resolve(font.Get(CosNames.Encoding)) is CosName encoding && encoding.Equals(CosNames.IdentityH)
            && !IsSubsetName(Resolve(font.Get(CosNames.BaseFont)) as CosName)
            && Resolve(font.Get(CosNames.DescendantFonts)) is CosArray { Count: > 0 } descendants
            && Resolve(descendants.Items[0]) is CosDictionary cidFont
            && Resolve(cidFont.Get(CosNames.Subtype)) is CosName cidType && cidType.Equals(CosNames.CidFontType2)
            && !IsSubsetName(Resolve(cidFont.Get(CosNames.BaseFont)) as CosName)
            && IsIdentityOrAbsent(Resolve(cidFont.Get(CosNames.CidToGidMap)))
            && Resolve(cidFont.Get(CosNames.FontDescriptor)) is CosDictionary descriptor
            && Resolve(descriptor.Get(CosNames.FontFile2)) is CosStream fontFile)
        {
            try
            {
                var program = SfntFont.Parse(reader.DecodeStream(fontFile));
                var defaultWidth = CosValues.AsNumber(Resolve(cidFont.Get(CosNames.DW))) ?? 1000;
                if (ReadWidths(Resolve(cidFont.Get(CosNames.W)) as CosArray) is { } widths)
                {
                    embedded = new EmbeddedFont(program, widths, defaultWidth);
                }
                else
                {
                    cache.WidthsOverBudget.Add(font);
                    ReportWidthsOverBudget(resourceName);
                }
            }
            catch (Exception e) when (e is FontFormatException or PdfFormatException)
            {
                embedded = null;
            }
        }

        cache.EmbeddedPrograms[font] = embedded;
        return embedded;
    }

    /// <summary>
    /// Sets /DR /Font /<paramref name="name"/>, creating /DR and its /Font when missing, and marks the holder changed.
    /// Throws <see cref="InvalidOperationException"/> when <see cref="ReadOnly"/>.
    /// </summary>
    internal void Add(CosName name, CosValue value)
    {
        if (ReadOnly)
        {
            throw new InvalidOperationException("The form's /DR must not change in the protected mode of a save.");
        }

        if (tree.AcroForm is not { } acroForm)
        {
            return;
        }

        var drRaw = acroForm.Get(DR);
        if (Resolve(drRaw) is not CosDictionary dr)
        {
            dr = new CosDictionary();
            acroForm[DR] = dr;
            drRaw = dr;
            _marker.MarkAcroForm();
        }

        var fontsRaw = dr.Get(CosNames.Font);
        if (Resolve(fontsRaw) is not CosDictionary fonts)
        {
            fonts = new CosDictionary();
            dr[CosNames.Font] = fonts;
            fontsRaw = fonts;
            _marker.MarkEntry(drRaw, _marker.MarkAcroForm);
        }

        fonts[name] = value;
        _marker.MarkEntry(fontsRaw, () => _marker.MarkEntry(drRaw, _marker.MarkAcroForm));
    }

    /// <summary>The resolved value, or null when it is absent, null or a dangling reference.</summary>
    internal CosValue? Resolve(CosValue? value)
    {
        if (value is null)
        {
            return null;
        }

        var resolved = reader.Resolve(value);
        return resolved is CosNull ? null : resolved;
    }

    private void ReportWidthsOverBudget(CosName? resourceName) =>
        diagnostics?.Add(new FormDiagnostic(
            FormDiagnosticCode.ObjectSkipped,
            null,
            $"The /W array of the embedded /DR font{(resourceName is null ? string.Empty : " /" + resourceName.Value)} assigns more than {MaxWidthAssignments} glyph widths; the font was not used, and the fallback fonts draw the text."));

    /// <summary>
    /// The widths a CIDFont /W array gives (§9.7.4.3): <c>c [w1 w2 ...]</c> and <c>c_first c_last w</c> entries, for
    /// glyph IDs 0..65535 (identity CIDs). A malformed entry ends the read. Null when the entries would assign more
    /// than <see cref="MaxWidthAssignments"/> widths.
    /// </summary>
    private Dictionary<int, double>? ReadWidths(CosArray? w)
    {
        var widths = new Dictionary<int, double>();
        if (w is null)
        {
            return widths;
        }

        var budget = MaxWidthAssignments;
        var items = w.Items;
        for (var i = 0; i + 1 < items.Count;)
        {
            if (CosValues.AsNumber(Resolve(items[i])) is not { } first || first < 0 || first > ushort.MaxValue)
            {
                break;
            }

            var cid = (int)first;
            if (Resolve(items[i + 1]) is CosArray list)
            {
                foreach (var item in list.Items)
                {
                    if (cid > ushort.MaxValue || CosValues.AsNumber(Resolve(item)) is not { } width)
                    {
                        break;
                    }

                    if (--budget < 0)
                    {
                        return null;
                    }

                    widths[cid++] = width;
                }

                i += 2;
            }
            else if (i + 2 < items.Count
                && CosValues.AsNumber(Resolve(items[i + 1])) is { } last
                && CosValues.AsNumber(Resolve(items[i + 2])) is { } width)
            {
                var end = (int)Math.Floor(Math.Clamp(last, -1, ushort.MaxValue));
                if (end >= cid)
                {
                    budget -= end - cid + 1;
                    if (budget < 0)
                    {
                        return null;
                    }
                }

                for (var c = cid; c <= end; c++)
                {
                    widths[c] = width;
                }

                i += 3;
            }
            else
            {
                break;
            }
        }

        return widths;
    }

    /// <summary>True for an absent /CIDToGIDMap or /Identity (§9.7.4.2: CIDs are glyph indices).</summary>
    private static bool IsIdentityOrAbsent(CosValue? map) => map is null || (map is CosName name && name.Equals(CosNames.Identity));

    /// <summary>True for a name with a subset tag: six uppercase letters and a plus sign (§9.9.2).</summary>
    private static bool IsSubsetName(CosName? name)
    {
        if (name is null)
        {
            return false;
        }

        var bytes = name.Bytes;
        if (bytes.Length < 8 || bytes[6] != (byte)'+')
        {
            return false;
        }

        for (var i = 0; i < 6; i++)
        {
            if (bytes[i] is < (byte)'A' or > (byte)'Z')
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>A complete TrueType font embedded in /DR, with the glyph widths its CIDFont declares (/W, else /DW).</summary>
internal sealed record EmbeddedFont(SfntFont Program, IReadOnlyDictionary<int, double> Widths, double DefaultWidth)
{
    /// <summary>
    /// True when the width the PDF declares for <paramref name="glyph"/> matches the program's advance within rounding,
    /// so the glyph advances by its real width when drawn or typed. Producers often write /W only for the glyphs they
    /// used; any other glyph would advance by /DW.
    /// </summary>
    internal bool DeclaresWidthOf(ushort glyph)
    {
        var actual = Widths.TryGetValue(glyph, out var width) ? width : DefaultWidth;
        return Math.Abs(actual - (Program.AdvanceWidth(glyph) * 1000.0 / Program.UnitsPerEm)) <= 1;
    }
}
