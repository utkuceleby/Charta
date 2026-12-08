using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.FontDiscovery;
using Charta.Fonts;
using Charta.PDFFiller.Filling;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Appearance;

/// <summary>
/// Chooses the fonts of the text appearances of one save (ISO 32000-2 §12.7.4.3). The /DA font is used when
/// it is a standard 14 font (single-byte WinAnsi codes) or a complete TrueType font embedded as Type0/Identity-H
/// (§9.7.4) whose cmap has the character. A /DA name that /DR lacks maps to a standard font by the Acrobat
/// resource-name conventions (/Helv, /HeBo, /TiRo, /TiBo, /Cour, /CoBo, /ZaDb, /Symb). Every other character takes the
/// first family of the fallback list whose cmap has it, skipping fonts whose licence forbids editable embedding; a
/// character no font has is drawn as .notdef. Fallback fonts are embedded in full when the save ends
/// (<see cref="Emit"/>) and added to /DR under fresh names (/ChartaF1, /ChartaF2, …). In the protected mode of a save
/// (<see cref="ProtectedMode"/>) /DR is never changed: a fallback font, and a standard font that /DR lacks, is
/// referenced only from the /Resources of the appearances that draw it. For the fields a save flattens
/// (<see cref="ForFlattened"/>) nothing goes into /DR, and a fallback font that only their
/// appearances draw is embedded as a subset (§9.9.2): the drawing is page content that no viewer edits. A fallback font
/// that an unflattened field also uses stays complete, and the flattened drawing shares it.
/// </summary>
internal sealed class AppearanceFontProvider
{
    private const string FreshNamePrefix = "ChartaF";

    private static readonly CosName LastResortName = CosName.Get("ChartaHelv");

    /// <summary>The Acrobat resource-name conventions for the standard fonts.</summary>
    private static readonly Dictionary<CosName, string> AcrobatNames = new()
    {
        [CosName.Get("Helv")] = "Helvetica",
        [CosName.Get("HeBo")] = "Helvetica-Bold",
        [CosName.Get("TiRo")] = "Times-Roman",
        [CosName.Get("TiBo")] = "Times-Bold",
        [CosName.Get("Cour")] = "Courier",
        [CosName.Get("CoBo")] = "Courier-Bold",
        [CosName.Get("ZaDb")] = "ZapfDingbats",
        [CosName.Get("Symb")] = "Symbol",
    };

    private readonly PdfDocumentReader _reader;
    private readonly DefaultResources _dr;
    private readonly AppearanceFontCache _cache;
    private readonly IReadOnlyList<string>[] _families;
    private readonly List<FormDiagnostic> _diagnostics;
    private readonly Dictionary<CosName, AppearanceFont?> _daFonts = [];
    private readonly Dictionary<string, CosReference> _standardDictionaries = new(StringComparer.Ordinal);
    private readonly List<AppearanceFont> _fallbacks = [];
    private readonly Dictionary<FontFace, AppearanceFont> _fallbackByFace = [];
    private readonly Dictionary<(int Codepoint, int Weight, bool Italic), AppearanceFont?> _covering = [];
    private readonly HashSet<FontFace> _refused = [];
    private readonly List<(CosDictionary Resources, AppearanceFont Font)> _pendingResources = [];
    private readonly HashSet<AppearanceFont> _required = [];
    private readonly HashSet<AppearanceFont> _requiredFlattened = [];
    private readonly HashSet<CosName> _conventionNotInDr = [];
    private AppearanceFont? _lastResort;
    private AppearanceFont? _zapfDingbats;

    internal AppearanceFontProvider(
        PdfDocumentReader reader,
        FieldTree tree,
        AppearanceFontCache cache,
        IReadOnlyList<string>? fallbackFamilies,
        List<FormDiagnostic> diagnostics,
        bool protectedMode = false)
    {
        _reader = reader;
        _dr = new DefaultResources(reader, tree, cache, diagnostics) { ReadOnly = protectedMode };
        _cache = cache;
        _families = [.. (fallbackFamilies ?? DefaultFamilies).Select(f => (IReadOnlyList<string>)[f])];
        _diagnostics = diagnostics;
    }

    /// <summary>
    /// The default fallback list: the core's default families, followed by "Noto Sans" when the core's list
    /// does not already end with it.
    /// </summary>
    internal static IReadOnlyList<string> DefaultFamilies { get; } =
        Charta.Fluent.BuildContext.DefaultFamilies.Contains("Noto Sans", StringComparer.OrdinalIgnoreCase)
            ? Charta.Fluent.BuildContext.DefaultFamilies
            : [.. Charta.Fluent.BuildContext.DefaultFamilies, "Noto Sans"];

    /// <summary>
    /// When true, no standard 14 font is used without embedding: their text takes an embedded fallback font (PDF/A;
    /// set by the save when the input declares PDF/A).
    /// </summary>
    internal bool ForceEmbedded { get; init; }

    /// <summary>
    /// The protected mode of a save (given by the appearance pass at construction, and fixed for the provider's
    /// lifetime): /AcroForm /DR is left as it is, so fonts go only into the appearances' own /Resources.
    /// </summary>
    internal bool ProtectedMode => _dr.ReadOnly;

    /// <summary>
    /// True while the appearances of a field the save flattens are built (set by the pass per field): their fonts are
    /// bound into the appearances only, never into /DR.
    /// </summary>
    internal bool ForFlattened { get; set; }

    /// <summary>
    /// Chooses the font of every character of <paramref name="text"/>:
    /// <list type="bullet">
    ///   <item>With a style override family (when usable): that family, then the /DA font, then the fallback list, per
    ///     character.</item>
    ///   <item>Otherwise the /DA font <paramref name="daFont"/> when it can draw every character. When it cannot, the
    ///     first fallback family whose face has every character draws the whole value, so one word never mixes two
    ///     fonts. Only when no single face has them all is the font chosen per character: the
    ///     /DA font, then the fallback list, then (unless <see cref="ForceEmbedded"/>) standard Helvetica.</item>
    /// </list>
    /// Characters no font has are listed in <see cref="FontPlan.Missing"/> and drawn as the main font's .notdef.
    /// </summary>
    internal FontPlan Plan(string fieldName, string text, CosName? daFont, FieldStyleOptions? style)
    {
        var da = daFont is null ? null : ResolveDaFont(daFont);
        var (weight, italic) = StyleOf(daFont, da);
        var preferred = style?.Family is { } family ? ResolvePreferred(fieldName, family, weight, italic) : null;
        if (da is not { Kind: AppearanceFontKind.Embedded })
        {
            return PlanWith(fieldName, text, da, preferred, weight, italic);
        }

        try
        {
            // A font reused from /DR must also be right for what the runs shape to (mirrored RTL brackets, GSUB output);
            // on any glyph it does not declare, the value goes to the fallback as if the font could not be used.
            var plan = PlanWith(fieldName, text, da, preferred, weight, italic);
            return Array.IndexOf(plan.FontAt, da) >= 0 && !ShapesToDeclaredGlyphs(plan, da)
                ? PlanWith(fieldName, text, null, preferred, weight, italic)
                : plan;
        }
        catch (FontFormatException)
        {
            // The document's own font failed while it was measured or shaped: it is unusable for the rest of the save.
            _daFonts[daFont!] = null;
            return PlanWith(fieldName, text, null, preferred, weight, italic);
        }
    }

    /// <summary>True when every run the plan draws with the reused font <paramref name="embedded"/> shapes to glyphs it declares widths for.</summary>
    private static bool ShapesToDeclaredGlyphs(FontPlan plan, AppearanceFont embedded)
    {
        // Paragraphs are split at line breaks whatever the field kind; each is shaped as the drawing will shape it.
        var layout = new TextLayout(plan, multiline: true);
        foreach (var line in layout.Unwrapped())
        {
            foreach (var run in layout.VisualRuns(line))
            {
                if (ReferenceEquals(run.Font, embedded) && run.Shaped is { } shaped && !embedded.DeclaresAllGlyphs(shaped))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private FontPlan PlanWith(string fieldName, string text, AppearanceFont? da, AppearanceFont? preferred, int weight, bool italic)
    {
        var whole = preferred is null ? WholeValueFont(fieldName, text, da, weight, italic) : null;
        var usedLastResort = false;

        var fonts = new AppearanceFont?[text.Length];
        var missing = new List<int>();
        AppearanceFont? previous = null;
        AppearanceFont? firstComposite = null;
        for (var i = 0; i < text.Length;)
        {
            Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed);
            var cp = rune.Value;
            AppearanceFont? font;
            if (IsInvisible(rune))
            {
                // Controls and format characters draw nothing; they take the font around them.
                font = null;
            }
            else if (whole is not null)
            {
                font = whole;
            }
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark
                && previous is not null && previous.CanEncode(cp))
            {
                font = previous;
            }
            else
            {
                font = preferred is not null && preferred.CanEncode(cp) ? preferred
                    : da is not null && da.CanEncode(cp) ? da
                    : Covering(fieldName, cp, weight, italic)
                    ?? (da is null && !ForceEmbedded && LastResort.CanEncode(cp) ? LastResort : null);
                usedLastResort |= font is not null && ReferenceEquals(font, _lastResort);
                if (font is null)
                {
                    missing.Add(cp);
                }
            }

            for (var j = 0; j < consumed; j++)
            {
                fonts[i + j] = font;
            }

            if (font is not null)
            {
                previous = font;
                if (font.Kind == AppearanceFontKind.Fallback)
                {
                    firstComposite ??= font;
                }
            }

            i += consumed;
        }

        var primary = preferred ?? da ?? firstComposite ?? (ForceEmbedded ? Covering(fieldName, ' ', weight, italic) : null) ?? LastResort;
        var resolved = new AppearanceFont[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            resolved[i] = fonts[i] ?? primary;
        }

        // The /DA font must be one that can show what the field holds, for a viewer that edits it later.
        var substitute = preferred is not null && resolved.Contains(preferred) ? preferred : firstComposite;
        if (substitute is not null && da is not null && ReferenceEquals(substitute, da))
        {
            substitute = null;
        }

        return new FontPlan(text, resolved, primary, substitute, missing, usedLastResort);
    }

    /// <summary>
    /// The fallback font that draws the whole value: null when the /DA font can draw every visible character, else the
    /// first family (list order) with an embeddable TrueType face that has all of them, else null.
    /// </summary>
    private AppearanceFont? WholeValueFont(string fieldName, string text, AppearanceFont? da, int weight, bool italic)
    {
        var visible = text.EnumerateRunes().Where(r => !IsInvisible(r)).Select(r => r.Value).Distinct().ToList();
        if (visible.Count == 0 || (da is not null && visible.All(da.CanEncode)))
        {
            return null;
        }

        foreach (var family in _families)
        {
            var face = FontManager.ResolveCovering(family, visible[0], weight, italic);
            if (face is { HasTrueTypeOutlines: true } && CoversAll(face, visible) && !Refused(fieldName, face))
            {
                return Fallback(face);
            }
        }

        return null;
    }

    private static bool CoversAll(FontFace face, List<int> codepoints)
    {
        try
        {
            var program = face.GetParsedFont();
            return codepoints.TrueForAll(cp => program.MapCodepoint(cp) != 0);
        }
        catch (Exception e) when (e is FontFormatException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Puts <paramref name="font"/> into an appearance's /Resources /Font dictionary: now for a font whose object
    /// exists, at <see cref="Emit"/> for a fallback font.
    /// </summary>
    internal void Bind(CosDictionary fontResources, AppearanceFont font)
    {
        if (font.Kind != AppearanceFontKind.Fallback)
        {
            fontResources[font.ResourceName] = ResourceOf(font);
        }
        else
        {
            _pendingResources.Add((fontResources, font));
            (ForFlattened ? _requiredFlattened : _required).Add(font);
        }
    }

    /// <summary>Makes sure a fallback font is embedded and in /DR even when no appearance draws it (a field's /DA names it).</summary>
    internal void Require(AppearanceFont font)
    {
        if (font.Kind == AppearanceFontKind.Fallback)
        {
            _required.Add(font);
        }
    }

    /// <summary>
    /// Ends the save's font work: embeds each fallback font that an appearance draws or a /DA names once (§9.9), in the
    /// order of first use; fills the appearance resources that wait for it; and, unless <see cref="ProtectedMode"/>,
    /// adds it to /AcroForm /DR /Font under its name. A font that only the appearances of flattened fields draw is
    /// embedded as a subset and stays out of /DR, unless its OS/2 fsType forbids subsetting (bit 0x0100); any other is
    /// embedded in full.
    /// </summary>
    internal void Emit()
    {
        foreach (var font in _fallbacks.Where(f => _required.Contains(f) || _requiredFlattened.Contains(f)))
        {
            var editable = _required.Contains(font);
            if (!editable && !ForbidsSubsetting(font))
            {
                font.Program!.Mode = EmbeddingMode.Subset;
            }

            var reference = font.Program!.BuildObjects(value => _cache.Objects.Add(_reader, value));
            font.Resource = reference;
            if (editable && !ProtectedMode)
            {
                _dr.Add(font.ResourceName, reference);
            }
        }

        foreach (var (resources, font) in _pendingResources)
        {
            resources[font.ResourceName] = font.Resource!;
        }

        _pendingResources.Clear();
    }

    /// <summary>
    /// The weight and slant the fallback should match, guessed from the /DA font's base font name (the /DR entry's
    /// /BaseFont, or the standard font a convention name stands for): "Bold" gives 700, "Italic" or "Oblique" italic.
    /// </summary>
    private (int Weight, bool Italic) StyleOf(CosName? daFont, AppearanceFont? da)
    {
        var name = da is { Kind: AppearanceFontKind.Standard14 } ? da.DisplayName
            : daFont is null ? null
            : _dr.BaseFont(daFont)?.Value;
        if (name is null)
        {
            return (400, false);
        }

        return (name.Contains("Bold", StringComparison.OrdinalIgnoreCase) ? 700 : 400,
            name.Contains("Italic", StringComparison.OrdinalIgnoreCase) || name.Contains("Oblique", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsInvisible(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format;

    /// <summary>The standard font a resource name stands for by the Acrobat conventions, or null.</summary>
    private static Standard14Font? AcrobatStandard(CosName name) =>
        AcrobatNames.TryGetValue(name, out var baseFont) ? Standard14Font.FromBaseFont(baseFont) : null;

    /// <summary>The font that draws text in standard 14 Helvetica when the /DA font cannot be used and no fallback has the character.</summary>
    private AppearanceFont LastResort
    {
        get
        {
            if (_lastResort is null)
            {
                _lastResort = AppearanceFont.ForStandard14(LastResortName, Standard14Font.FromBaseFont("Helvetica")!);
            }

            return _lastResort;
        }
    }

    /// <summary>
    /// ZapfDingbats (§9.6.2.2), not embedded, under /ZaDb: the font of a check box's or radio button's mark (/MK /CA is a
    /// ZapfDingbats code). The form's own /DR /ZaDb entry is used when it is that font, else a new standard font
    /// dictionary. Under <see cref="ForceEmbedded"/> there is no such font: a standard font is never embedded, so the
    /// marks are drawn as paths (<see cref="VectorMark"/>) and asking for it is a programming error.
    /// </summary>
    internal AppearanceFont ZapfDingbats
    {
        get
        {
            if (ForceEmbedded)
            {
                throw new InvalidOperationException("ZapfDingbats is not embedded and cannot be used when every font must be embedded (PDF/A); draw the mark with VectorMark.");
            }

            if (_zapfDingbats is null)
            {
                var name = CosName.Get("ZaDb");
                _zapfDingbats = AppearanceFont.ForStandard14(name, Standard14Font.FromBaseFont("ZapfDingbats")!);
                var raw = _dr.Entry(name);
                if (raw is not null && _dr.Resolve(raw) is CosDictionary dict
                    && string.Equals(_dr.StandardOf(dict)?.BaseFontName, "ZapfDingbats", StringComparison.Ordinal))
                {
                    _zapfDingbats.Resource = raw;
                }
            }

            return _zapfDingbats;
        }
    }

    /// <summary>The /DA font, if it can be used (see the class summary); resolved once per name per save.</summary>
    private AppearanceFont? ResolveDaFont(CosName name)
    {
        if (_daFonts.TryGetValue(name, out var known))
        {
            AddConventionFontToDr(name, known);
            return known;
        }

        AppearanceFont? font = null;

        // A font this form's earlier save added is drawn the same way again (and embedded again, with this save's text).
        var ours = _cache.FallbackNames.FirstOrDefault(p => p.Value.Equals(name)).Key;
        var raw = _dr.Entry(name);
        if (ours is not null)
        {
            font = Fallback(ours);
        }
        else if (_dr.Resolve(raw) is CosDictionary dict)
        {
            if (_dr.StandardOf(dict) is { } standard)
            {
                font = ForceEmbedded ? null : AppearanceFont.ForStandard14(name, standard);
            }
            else if (_dr.EmbeddedProgram(dict, name) is { } program)
            {
                try
                {
                    font = AppearanceFont.ForEmbedded(name, program, raw!);
                }
                catch (FontFormatException)
                {
                    // A document's font that cannot be prepared for drawing is unusable: the fallback takes over.
                    font = null;
                }
            }
        }
        else if (!ForceEmbedded && AcrobatStandard(name) is { } standard)
        {
            // Not in /DR: the Acrobat name convention gives the standard font, which then goes into /DR;
            // in the protected mode, and for a flattened field, only into the appearances' /Resources (Bind).
            font = AppearanceFont.ForStandard14(name, standard);
            _conventionNotInDr.Add(name);
        }

        _daFonts[name] = font;
        AddConventionFontToDr(name, font);
        return font;
    }

    /// <summary>
    /// Adds a standard font that the Acrobat name convention gave for a /DA name to /DR, once, when an unflattened
    /// field of an unprotected save draws with it (an editing viewer then finds it under its /DA name).
    /// </summary>
    private void AddConventionFontToDr(CosName name, AppearanceFont? font)
    {
        if (font is not null && !ProtectedMode && !ForFlattened && _conventionNotInDr.Remove(name))
        {
            _dr.Add(name, ResourceOf(font));
        }
    }

    /// <summary>The style override's family, when it resolves to an embeddable TrueType face; else null with a diagnostic.</summary>
    private AppearanceFont? ResolvePreferred(string fieldName, string family, int weight, bool italic)
    {
        var face = FontManager.Resolve(family, weight, italic);
        if (face is null || !face.HasTrueTypeOutlines)
        {
            _diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.FontSubstituted,
                fieldName,
                $"Font family '{family}' was not found as a TrueType font; the field's own font and the fallback list were used."));
            return null;
        }

        return Refused(fieldName, face) ? null : Fallback(face);
    }

    /// <summary>The first fallback family (list order) with an embeddable face that has <paramref name="codepoint"/>, or null.</summary>
    private AppearanceFont? Covering(string fieldName, int codepoint, int weight, bool italic)
    {
        if (_covering.TryGetValue((codepoint, weight, italic), out var known))
        {
            return known;
        }

        AppearanceFont? found = null;
        foreach (var family in _families)
        {
            var face = FontManager.ResolveCovering(family, codepoint, weight, italic);

            // Only TrueType outlines can be embedded (PdfFont); a CFF face is passed over.
            if (face is { HasTrueTypeOutlines: true } && !Refused(fieldName, face))
            {
                found = Fallback(face);
                break;
            }
        }

        _covering[(codepoint, weight, italic)] = found;
        return found;
    }

    /// <summary>
    /// True when the fallback font's OS/2 fsType has bit 0x0100 (no subsetting, ISO/IEC 14496-22 'OS/2' table): the font
    /// may be embedded only in full.
    /// </summary>
    private static bool ForbidsSubsetting(AppearanceFont font)
    {
        try
        {
            return font.Face is { } face && (face.GetParsedFont().FsType & 0x0100) != 0;
        }
        catch (Exception e) when (e is FontFormatException or IOException or UnauthorizedAccessException)
        {
            // The face was read when the font was chosen; a font that cannot be read now is embedded in full.
            return true;
        }
    }

    /// <summary>
    /// True when the face's OS/2 fsType forbids embedding it in an editable document (restricted, or preview and print
    /// only); reported once per face per save.
    /// </summary>
    private bool Refused(string fieldName, FontFace face)
    {
        EmbeddingPermission permission;
        try
        {
            permission = face.GetParsedFont().Embedding;
        }
        catch (Exception e) when (e is FontFormatException or IOException or UnauthorizedAccessException)
        {
            return true;
        }

        if (permission is not (EmbeddingPermission.Restricted or EmbeddingPermission.PreviewPrint))
        {
            return false;
        }

        if (_refused.Add(face))
        {
            _diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.FontEmbeddingRestricted,
                fieldName,
                $"Font '{face.FamilyName}' ({face.PostScriptName}) does not allow editable embedding ({permission}); the next font in the list was tried."));
        }

        return true;
    }

    /// <summary>The fallback font of a face for this save, created (with its /DR name) on first use.</summary>
    private AppearanceFont Fallback(FontFace face)
    {
        if (_fallbackByFace.TryGetValue(face, out var known))
        {
            return known;
        }

        if (!_cache.FallbackNames.TryGetValue(face, out var name))
        {
            name = FreshName();
            _cache.FallbackNames[face] = name;
        }

        var font = AppearanceFont.ForFallback(name, face);
        _fallbackByFace[face] = font;
        _fallbacks.Add(font);
        return font;
    }

    /// <summary>The first /ChartaF<i>n</i> that neither /DR /Font nor an earlier fallback uses.</summary>
    private CosName FreshName()
    {
        var existing = _dr.Fonts;
        for (var n = 1; ; n++)
        {
            var name = CosName.FromString(FreshNamePrefix + n.ToString(CultureInfo.InvariantCulture));
            if (existing?.ContainsKey(name) != true && !_cache.FallbackNames.ContainsValue(name))
            {
                return name;
            }
        }
    }

    /// <summary>The /Resources value of a font that is not a fallback font: its /DR entry, or a standard font dictionary.</summary>
    private CosValue ResourceOf(AppearanceFont font) => font.Resource ??= StandardDictionary(font.Standard!);

    /// <summary>A new standard font dictionary (WinAnsiEncoding for the text fonts), added once per font per save.</summary>
    private CosReference StandardDictionary(Standard14Font font)
    {
        if (!_standardDictionaries.TryGetValue(font.BaseFontName, out var reference))
        {
            reference = _cache.Objects.Add(_reader, font.BuildFontDictionary());
            _standardDictionaries[font.BaseFontName] = reference;
        }

        return reference;
    }
}
