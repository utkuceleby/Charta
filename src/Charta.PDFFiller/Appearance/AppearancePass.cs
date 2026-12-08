using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.Fonts;
using Charta.PDFFiller.Filling;
using Charta.PDFFiller.Model;

namespace Charta.PDFFiller.Appearance;

/// <summary>
/// Regenerates the appearances of the fields changed since opening, when the form is saved: every
/// widget of every changed field gets a new normal appearance, the fonts are embedded once at the end, and a field whose
/// /DA font could not draw its value gets its /DA switched to the font that did. The appearance streams are installed
/// on their widgets (and enter the form's object cache, <see cref="GeneratedObjects"/>) only after the fonts are bound
/// into their resources, so the cache never holds an incomplete stream; a pass that fails leaves the cache as it was
/// before the pass, and an unexpected <see cref="FontFormatException"/> from any font becomes
/// <see cref="PdfFormException"/>. In the protected mode (<see cref="ProtectedMode"/>) only the filled fields and their
/// widgets change.
/// <para>
/// The fields a save flattens (<see cref="Flattened"/>) are drawn too: the changed ones, and the others when
/// a widget has no normal appearance or the form says /NeedAppearances true. Their appearances are for this save's page
/// content only: they are not installed on the widgets (<see cref="FlattenedAppearances"/> holds them), no /DA is
/// switched and nothing goes into /DR, so the session keeps the form as it was.
/// </para>
/// </summary>
internal sealed class AppearancePass
{
    /// <summary>The /DA used when neither the field, its ancestors nor /AcroForm has one: Helvetica, auto-size, black.</summary>
    internal const string DefaultDa = "/Helv 0 Tf 0 g";

    private readonly PdfForm _form;
    private readonly PdfFormSaveOptions _options;
    private readonly ChangeMarker _marker;
    private readonly List<FormDiagnostic> _diagnostics = [];
    private readonly List<Action> _installs = [];
    private readonly Dictionary<CosDictionary, CosValue> _flattenedAppearances = new(ReferenceEqualityComparer.Instance);

    internal AppearancePass(PdfForm form, PdfFormSaveOptions options)
    {
        _form = form;
        _options = options;
        _marker = new ChangeMarker(form.Reader, form.Tree);
    }

    /// <summary>Embed every font, standard 14 text included (PDF/A); set by the save.</summary>
    internal bool ForceEmbedded { get; init; }

    /// <summary>
    /// The protected mode, set by an incremental save of a protected document: no edit of /AcroForm, its /DR
    /// or any field's /DA. A fallback font is referenced only from the appearance's own /Resources (embedded in full, so a
    /// later viewer still renders it), with <see cref="FormDiagnosticCode.FallbackNotEditable"/> for the field.
    /// </summary>
    internal bool ProtectedMode { get; init; }

    /// <summary>The fields the save flattens; set by the save.</summary>
    internal IReadOnlySet<FieldNode> Flattened { get; init; } = new HashSet<FieldNode>();

    /// <summary>True when /AcroForm /NeedAppearances is true: every flattened field is drawn from its value.</summary>
    internal bool NeedAppearances { get; init; }

    /// <summary>
    /// The normal appearance (the value an /AP /N entry would have: a form XObject reference or a state dictionary) the
    /// pass made for each widget of a flattened field, by widget dictionary; complete once <see cref="Run"/> returns.
    /// </summary>
    internal IReadOnlyDictionary<CosDictionary, CosValue> FlattenedAppearances => _flattenedAppearances;

    /// <summary>A test seam: runs after every appearance is built and before the fonts are emitted.</summary>
    internal Action? BeforeEmit { get; init; }

    /// <summary>The form being saved.</summary>
    internal PdfForm Form => _form;

    /// <summary>Marks the objects the pass edits.</summary>
    internal ChangeMarker Marker => _marker;

    /// <summary>The findings of the pass; the appearance builders add to it.</summary>
    internal List<FormDiagnostic> Diagnostics => _diagnostics;

    /// <summary>Generates the appearances of <see cref="PdfForm.DirtyFields"/> and returns what was found.</summary>
    internal IReadOnlyList<FormDiagnostic> Run()
    {
        var objects = _form.FontCache.Objects;
        var checkpoint = objects.Checkpoint();
        var done = false;
        try
        {
            var fonts = new AppearanceFontProvider(_form.Reader, _form.Tree, _form.FontCache, _options.FallbackFonts, _diagnostics, ProtectedMode)
            {
                ForceEmbedded = ForceEmbedded,
            };

            var buttons = new ButtonAppearance(this, fonts);
            var choices = new ChoiceAppearance(this, fonts);
            foreach (var node in FieldsToDraw())
            {
                fonts.ForFlattened = Flattened.Contains(node);
                switch (node.Kind)
                {
                    case FormFieldKind.Text:
                        TextField(node, fonts);
                        break;
                    case FormFieldKind.CheckBox or FormFieldKind.RadioGroup:
                        buttons.Toggle(node);
                        break;
                    case FormFieldKind.PushButton:
                        buttons.Push(node);
                        break;
                    case FormFieldKind.ComboBox:
                        choices.Combo(node);
                        break;
                    case FormFieldKind.ListBox:
                        choices.List(node);
                        break;
                }
            }

            fonts.ForFlattened = false;
            BeforeEmit?.Invoke();
            fonts.Emit();

            // Every stream's /Resources is complete now, so its content key is final.
            foreach (var install in _installs)
            {
                install();
            }

            done = true;
            return _diagnostics;
        }
        catch (FontFormatException e)
        {
            throw new PdfFormException($"A font could not be read while the appearances were generated: {e.Message}", e);
        }
        finally
        {
            if (!done)
            {
                objects.RollBack(checkpoint);
            }
        }
    }

    /// <summary>
    /// Queues <paramref name="appearance"/> (and a push button's <paramref name="down"/> appearance) for the widget; it is
    /// installed by <see cref="AppearanceWriter.Apply"/> once the fonts are bound, at the end of <see cref="Run"/>. For a
    /// flattened field the normal appearance is added as an object and kept in <see cref="FlattenedAppearances"/> instead.
    /// </summary>
    internal void Install(FieldNode node, WidgetInfo widget, CosStream appearance, CosStream? down = null)
    {
        if (Flattened.Contains(node))
        {
            _installs.Add(() => _flattenedAppearances[widget.Dict] = _form.FontCache.Objects.Add(_form.Reader, appearance));
            return;
        }

        _installs.Add(() => AppearanceWriter.Apply(_form.Reader, _form.FontCache.Objects, _marker, node, widget, appearance, down));
    }

    /// <summary>
    /// Sets a check box's or radio button's completed /AP (<paramref name="ap"/>) on the widget and marks it; for a
    /// flattened field its /N state dictionary is kept in <see cref="FlattenedAppearances"/> instead.
    /// </summary>
    internal void InstallStates(FieldNode node, WidgetInfo widget, CosDictionary ap)
    {
        if (Flattened.Contains(node))
        {
            _flattenedAppearances[widget.Dict] = ap.Get(FieldKeys.N)!;
            return;
        }

        widget.Dict[FieldKeys.AP] = ap;
        _marker.MarkField(node, widget);
    }

    /// <summary>
    /// The fields the pass draws: every changed field (in the order of the first change), then each flattened field that
    /// did not change but has a widget without a normal appearance, or every one when the form has /NeedAppearances true
    /// (its appearances are not to be trusted, §12.7.3), in tree order.
    /// </summary>
    private List<FieldNode> FieldsToDraw()
    {
        var fields = new List<FieldNode>(_form.DirtyFields);
        if (Flattened.Count == 0)
        {
            return fields;
        }

        var dirty = new HashSet<FieldNode>(_form.DirtyFields);
        foreach (var node in _form.Tree.Terminals)
        {
            if (Flattened.Contains(node) && !dirty.Contains(node) && (NeedAppearances || node.Widgets.Any(LacksNormalAppearance)))
            {
                fields.Add(node);
            }
        }

        return fields;
    }

    private bool LacksNormalAppearance(WidgetInfo widget) =>
        _form.Reader.Resolve(widget.Dict.Get(FieldKeys.AP) ?? CosNull.Instance) is not CosDictionary ap
        || _form.Reader.Resolve(ap.Get(FieldKeys.N) ?? CosNull.Instance) is not (CosStream or CosDictionary);

    /// <summary>The text a text field shows: '*' per character for a password, line breaks as spaces on a single line, tabs as spaces, no other control characters.</summary>
    internal static string DisplayText(string value, bool multiline, bool password)
    {
        if (password)
        {
            return new string('*', value.EnumerateRunes().Count());
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is '\r' or '\n')
            {
                if (!multiline)
                {
                    if (c == '\r' && i + 1 < value.Length && value[i + 1] == '\n')
                    {
                        i++;
                    }

                    sb.Append(' ');
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '\t')
            {
                sb.Append(' ');
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static string Describe(int codepoint) =>
        string.Create(CultureInfo.InvariantCulture, $"U+{codepoint:X4} '{char.ConvertFromUtf32(codepoint)}'");

    private void TextField(FieldNode node, AppearanceFontProvider fonts)
    {
        var name = node.FullName;
        var flags = node.Flags;
        var multiline = (flags & FieldFlags.Multiline) != 0;
        var password = (flags & FieldFlags.Password) != 0;
        int? comb = null;
        if ((flags & FieldFlags.Comb) != 0)
        {
            // Comb needs /MaxLen and excludes multiline, password and file select (§12.7.5.3, Table 231).
            var maxLen = CosValues.AsInt(node.Inherited(FieldKeys.MaxLen));
            if (maxLen is > 0 && !multiline && !password && (flags & FieldFlags.FileSelect) == 0)
            {
                comb = maxLen;
            }
            else
            {
                _diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.CombIgnored, name, "The comb flag needs /MaxLen and excludes multiline, password and file-select fields; the value was laid out normally."));
            }
        }

        var text = DisplayText(_form.TextOf(node.V) ?? string.Empty, multiline, password);
        DrawText(node, fonts, text, multiline, comb, _form.StyleOf(node));
    }

    /// <summary>
    /// Draws one line or block of text on every widget of <paramref name="node"/>: the /DA font (or the fallback), the
    /// field's /Q, size and colour (or the style override), clipped to the inside of the border. A text field and a combo
    /// box share it; a /DA font that cannot draw the text is replaced in the field's /DA by the font that did.
    /// </summary>
    internal void DrawText(FieldNode node, AppearanceFontProvider fonts, string text, bool multiline, int? comb, FieldStyleOptions? style)
    {
        var name = node.FullName;
        var daString = node.DA ?? DefaultDa;
        var da = ParseDa(node, daString);
        var format = new TextFormat(
            multiline,
            comb,
            Math.Clamp(node.Q, 0, 2),
            style?.FontSizePoints ?? da.Size,
            style?.TextColor is { } color ? ColorSpec.FromColor(color) : da.Color ?? ColorSpec.Black);

        var plan = fonts.Plan(name, text, da.FontResource, style);
        Report(name, [plan]);

        var layout = new TextLayout(plan, multiline);
        var overflow = false;
        foreach (var widget in node.Widgets)
        {
            var geometry = WidgetGeometry.Read(_form.Reader, widget);
            if (geometry.IsEmpty)
            {
                Skipped(node);
                continue;
            }

            var appearance = TextAppearance.Build(geometry, layout, plan, format, fonts, out var clipped);
            overflow |= clipped;
            Install(node, widget, appearance);
        }

        if (overflow)
        {
            _diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.AppearanceOverflow, name, "The value does not fit the widget at the font size used; it was clipped."));
        }

        SwitchDaFont(node, fonts, plan, daString);
    }

    /// <summary>
    /// Parses the /DA string <paramref name="daString"/> of <paramref name="node"/> (<see cref="DaParser.Parse"/>) and
    /// reports a font size over <see cref="DaParser.MaxFontSize"/>, which the appearance replaces by auto size.
    /// </summary>
    internal DefaultAppearance ParseDa(FieldNode node, string daString)
    {
        var da = DaParser.Parse(daString);
        if (da.RejectedSize is { } rejected)
        {
            _diagnostics.Add(DaParser.RejectedSizeDiagnostic(node.FullName, rejected));
        }

        return da;
    }

    /// <summary>Reports the characters no font had and the standard Helvetica last resort, once each, for the plans of one field.</summary>
    internal void Report(string name, IReadOnlyList<FontPlan> plans)
    {
        var missing = plans.SelectMany(p => p.Missing).Distinct().ToList();
        if (missing.Count > 0)
        {
            _diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.MissingGlyph, name, MissingMessage(missing, plans)));
        }

        if (plans.Any(p => p.UsedLastResort))
        {
            _diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.FontSubstituted,
                name,
                "The field's font cannot be used and no fallback font has the value's characters; they were drawn in standard Helvetica, which is not embedded."));
        }
    }

    /// <summary>
    /// What happened to the characters no usable font had. A missing character is drawn with the plan's main font. Only
    /// when every font must be embedded (PDF/A) can that be a standard font, the last resort when no fallback font is
    /// installed: it then draws the characters it has itself, not embedded, and the others as its .notdef.
    /// </summary>
    private string MissingMessage(List<int> missing, IReadOnlyList<FontPlan> plans)
    {
        var all = string.Join(", ", missing.Select(Describe));
        if (!ForceEmbedded)
        {
            return $"No font in the field's font or the fallback list has {all}; drawn as .notdef.";
        }

        var drawn = new List<int>();
        var standardNotdef = new List<int>();
        var notdef = new List<int>();
        string? standardName = null;
        foreach (var codepoint in missing)
        {
            var primary = plans.First(p => p.Missing.Contains(codepoint)).Primary;
            if (primary.Kind != AppearanceFontKind.Standard14)
            {
                notdef.Add(codepoint);
                continue;
            }

            standardName ??= primary.DisplayName;
            (primary.CanEncode(codepoint) ? drawn : standardNotdef).Add(codepoint);
        }

        var parts = new List<string>();
        if (drawn.Count > 0)
        {
            parts.Add($"{string.Join(", ", drawn.Select(Describe))} drawn in standard {standardName}, which is not embedded");
        }

        if (standardNotdef.Count > 0)
        {
            parts.Add($"{string.Join(", ", standardNotdef.Select(Describe))} drawn as the .notdef glyph of standard {standardName}, which is not embedded");
        }

        if (notdef.Count > 0)
        {
            parts.Add($"{string.Join(", ", notdef.Select(Describe))} drawn as .notdef");
        }

        return $"The document declares PDF/A, so every font must be embedded, but no embeddable font (the field's or the fallback list's) has {all}; {string.Join("; ", parts)}.";
    }

    /// <summary>
    /// Reports a widget of <paramref name="node"/> whose /Rect has no area: it gets no appearance. A flattened field's
    /// widget is reported by the flattening instead (<see cref="Saving.Flattener"/>), which also says that its value is
    /// not present in the output.
    /// </summary>
    internal void Skipped(FieldNode node)
    {
        if (!Flattened.Contains(node))
        {
            _diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.AppearanceSkipped, node.FullName, "A widget's /Rect has no area, so it got no appearance."));
        }
    }

    /// <summary>
    /// When the plan took a fallback font for the field's own /DA font, points /DA at it (a viewer that edits the field
    /// later lays the text out with the /DA font, so it must have the glyphs) and reports it. In the protected mode /DA
    /// stays as it is and <see cref="FormDiagnosticCode.FallbackNotEditable"/> says what that means for later editing.
    /// </summary>
    internal void SwitchDaFont(FieldNode node, AppearanceFontProvider fonts, FontPlan plan, string daString)
    {
        if (plan.Substitute is not { } substitute)
        {
            return;
        }

        if (Flattened.Contains(node))
        {
            // The field leaves the output; its drawing carries the font, and the session's /DA and /DR stay as they are.
            _diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.FontSubstituted,
                node.FullName,
                $"The field's font cannot show the value; it was drawn with '{substitute.DisplayName}' and flattened, so the font is embedded in the page content only."));
            return;
        }

        if (ProtectedMode)
        {
            _diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.FallbackNotEditable,
                node.FullName,
                $"The field's font cannot show the value, so it was drawn with '{substitute.DisplayName}', embedded in the appearance only: the document is protected, so the form's /DR and the field's /DA were not changed. A viewer that lets the field be edited lays the text out with the /DA font, which may lack these characters."));
            return;
        }

        fonts.Require(substitute);
        node.Dict[FieldKeys.DA] = PdfText.Encode(DaParser.WithFont(daString, substitute.ResourceName));
        _marker.MarkField(node, null);
        _diagnostics.Add(new FormDiagnostic(
            FormDiagnosticCode.FontSubstituted,
            node.FullName,
            $"The field's font cannot show the value; '{substitute.DisplayName}' was embedded as /{substitute.ResourceName.Value} and the field's /DA now names it."));
    }
}
