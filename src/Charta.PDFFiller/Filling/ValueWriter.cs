using System.Globalization;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Filling;

/// <summary>
/// Writes field values into the reader's object graph (ISO 32000-2 §12.7.5): /V on the terminal field, /AS on the
/// button widgets, /I for choices, /MK /CA for push buttons. No appearance is generated here. Every edit is followed by
/// <see cref="PdfDocumentReader.MarkChanged"/> of the indirect object that holds the edited dictionary, and every
/// argument is checked before the first edit so a rejected call changes nothing. The fields touched are kept, in the
/// order of their first change, for the appearance pass at Save; the problems found are kept for Save to return.
/// </summary>
internal sealed class ValueWriter
{
    private readonly PdfDocumentReader _reader;
    private readonly ChangeMarker _marker;
    private readonly List<FieldNode> _dirty = [];
    private readonly HashSet<FieldNode> _dirtySet = [];
    private readonly Dictionary<FieldNode, FieldStyleOptions> _styles = [];
    private readonly List<FieldNode> _ancestors = [];
    private readonly HashSet<FieldNode> _ancestorSet = [];

    /// <summary>The diagnostics in the order raised; a slot is null once its report no longer holds.</summary>
    private readonly List<FormDiagnostic?> _pending = [];

    /// <summary>The slot of each field's current MaxLen report, so a later value replaces it without a scan.</summary>
    private readonly Dictionary<FieldNode, int> _maxLenSlot = [];

    internal ValueWriter(PdfDocumentReader reader, FieldTree tree)
    {
        _reader = reader;
        _marker = new ChangeMarker(reader, tree);
    }

    /// <summary>The fields whose value was set, in the order of their first change, without repeats.</summary>
    internal IReadOnlyCollection<FieldNode> Dirty => _dirty;

    /// <summary>
    /// The non-terminal fields a fill edited besides the filled fields themselves: the ancestors whose inherited /RV was
    /// removed (<see cref="SetText"/>). Their objects are legitimate changes of the fill, which the protected-save check
    /// allows (<see cref="Saving.ProtectedChangeValidator"/>).
    /// </summary>
    internal IReadOnlyCollection<FieldNode> EditedAncestors => _ancestors;

    /// <summary>The diagnostics raised while filling, in order; Save returns them.</summary>
    internal IReadOnlyList<FormDiagnostic> Pending => [.. _pending.OfType<FormDiagnostic>()];

    /// <summary>The style override recorded by the last <c>SetValue</c> of the field, or null.</summary>
    internal FieldStyleOptions? StyleOf(FieldNode node) => _styles.GetValueOrDefault(node);

    // ---- Text (§12.7.5.3) ---------------------------------------------------------------------------------------

    /// <summary>
    /// Sets a text field's /V. A single-line field gets each line break (CR, LF or CR LF) replaced by one space. A value
    /// over /MaxLen is stored whole and reported. A plain value removes /RV, which would otherwise show the old text.
    /// </summary>
    internal void SetText(TextField field, string value, Action<IFieldStyle>? style)
    {
        ArgumentNullException.ThrowIfNull(value);
        ThrowIfLoneSurrogate(value, nameof(value));
        FieldStyleOptions? options = null;
        if (style is not null)
        {
            options = new FieldStyleOptions();
            style(options);
        }

        var node = field.Node;
        var text = field.IsMultiline ? value : SingleLine(value);

        // A stale MaxLen report of an earlier value of this field no longer holds.
        if (_maxLenSlot.Remove(node, out var stale))
        {
            _pending[stale] = null;
        }

        if (field.MaxLength is { } max && text.EnumerateRunes().Count() > max)
        {
            _maxLenSlot[node] = _pending.Count;
            _pending.Add(new FormDiagnostic(
                FormDiagnosticCode.ValueExceedsMaxLen,
                node.FullName,
                string.Create(CultureInfo.InvariantCulture, $"The value has more than the field's /MaxLen of {max} characters; it was stored in full.")));
        }

        node.Dict[FieldKeys.V] = PdfText.Encode(text);
        if (RemoveRichText(node))
        {
            _pending.Add(new FormDiagnostic(FormDiagnosticCode.RichTextRemoved, node.FullName, "The field's rich text value (/RV) was removed because the plain value changed."));
        }

        MarkChanged(node, null);
        MarkDirty(node);
        if (options is null)
        {
            _styles.Remove(node);
        }
        else
        {
            _styles[node] = options;
        }
    }

    /// <summary>
    /// Removes /RV from the field and from every ancestor that holds one (it is inheritable, §12.7.5.3, so an ancestor's
    /// would still show the old text), marking each dictionary it changed. True when any was removed.
    /// </summary>
    private bool RemoveRichText(FieldNode node)
    {
        var removed = false;
        for (FieldNode? current = node; current is not null; current = current.Parent)
        {
            if (current.Dict.Remove(FieldKeys.RV))
            {
                removed = true;
                if (!ReferenceEquals(current, node))
                {
                    MarkChanged(current, null);
                    if (_ancestorSet.Add(current))
                    {
                        _ancestors.Add(current);
                    }
                }
            }
        }

        return removed;
    }

    // ---- CheckBox (§12.7.5.2.3) ---------------------------------------------------------------------------------

    /// <summary>
    /// Checks the box: /V is the first widget's on-state and each widget's /AS is its own on-state. A widget without an
    /// appearance takes /V's name; a box without any on-state uses /Yes.
    /// </summary>
    internal void CheckBoxOn(CheckBoxField field)
    {
        var node = field.Node;
        var chosen = OnStateNames(node)[0];
        WriteButton(node, chosen, widgetState: (own, _) => own ?? chosen);
    }

    /// <summary>Unchecks the box: /V and every /AS become /Off.</summary>
    internal void CheckBoxOff(CheckBoxField field) => WriteButton(field.Node, FieldKeys.Off, widgetState: (_, _) => FieldKeys.Off);

    /// <summary>
    /// Checks the box in the on-state whose display string is <paramref name="onState"/> (the first one in /AP /N order
    /// when several raw names display alike): /V is that name, a widget with that on-state (or none) is on, the others off.
    /// </summary>
    internal void CheckBoxExport(CheckBoxField field, string onState)
    {
        ArgumentNullException.ThrowIfNull(onState);
        var node = field.Node;
        var names = OnStateNames(node);
        var chosen = names.FirstOrDefault(n => string.Equals(n.Value, onState, StringComparison.Ordinal))
            ?? throw new ArgumentException(
                $"'{onState}' is not an on state of check box '{node.FullName}'. Its on states are: {string.Join(", ", WidgetStates.Display(names).Select(n => $"'{n}'"))} ('Off' is never one).",
                nameof(onState));
        WriteButton(node, chosen, widgetState: (own, _) => own is null || own.Equals(chosen) ? chosen : FieldKeys.Off);
    }

    /// <summary>The on-states of a check box: those of its widgets, or /Yes when none has an appearance (§12.7.5.2.3).</summary>
    internal List<CosName> OnStateNames(FieldNode node) =>
        WidgetStates.OnStates(_reader, node.Widgets) is { Count: > 0 } states ? states : [FieldKeys.Yes];

    // ---- RadioGroup (§12.7.5.2.4) -------------------------------------------------------------------------------

    /// <summary>
    /// Selects the button with the given export value: /V is its state name, its /AS is on and every other kid's is /Off.
    /// With /Opt the value is matched against /Opt and the state is the kid's at the same index; with radios in unison
    /// every kid sharing the state turns on, otherwise only the matched kid does.
    /// </summary>
    internal void SelectRadio(RadioGroupField field, string exportValue)
    {
        ArgumentNullException.ThrowIfNull(exportValue);
        var node = field.Node;
        var opt = node.Inherited(FieldKeys.Opt) as CosArray;
        var states = WidgetStates.RadioStates(_reader, node.Widgets, opt is not null);
        var target = -1;
        if (opt is not null)
        {
            for (var i = 0; i < opt.Items.Count && i < states.Length && target < 0; i++)
            {
                if (states[i] is not null && string.Equals(field.Form.TextOf(_reader.Resolve(opt.Items[i])), exportValue, StringComparison.Ordinal))
                {
                    target = i;
                }
            }
        }
        else
        {
            target = Array.FindIndex(states, s => s is not null && string.Equals(s.Value, exportValue, StringComparison.Ordinal));
        }

        if (target < 0)
        {
            throw new ArgumentException(
                $"'{exportValue}' is not a button of radio group '{node.FullName}'. Its buttons are: {string.Join(", ", field.Options.Select(o => $"'{o}'"))}.",
                nameof(exportValue));
        }

        var chosen = states[target]!;
        var unison = (node.Flags & FieldFlags.RadiosInUnison) != 0;
        WriteButton(node, chosen, widgetState: (_, i) => (unison ? chosen.Equals(states[i]) : i == target) ? chosen : FieldKeys.Off);
    }

    /// <summary>Deselects every button (/V and every /AS become /Off); not allowed with the no-toggle-to-off flag.</summary>
    internal void ClearRadio(RadioGroupField field)
    {
        var node = field.Node;
        if ((node.Flags & FieldFlags.NoToggleToOff) != 0)
        {
            throw new InvalidOperationException($"Radio group '{node.FullName}' has the no-toggle-to-off flag, so it cannot be cleared.");
        }

        WriteButton(node, FieldKeys.Off, widgetState: (_, _) => FieldKeys.Off);
    }

    // ---- Choice (§12.7.5.4) -------------------------------------------------------------------------------------

    /// <summary>
    /// Selects entries. Each value is matched against the export values first and the display texts second (the first
    /// entry wins). /V gets the export value (an array, in /Opt order, for a multi-select field) and /I the sorted indices
    /// of a multi-select field, counted in the raw /Opt array (a malformed entry is not shown but keeps its number); a
    /// single-select field has no /I. A value that is not in /Opt is only allowed for an editable combo box. An export
    /// value taken from /Opt is written with the /Opt string's own bytes (whatever their encoding), so /V matches the
    /// option byte for byte; only free text is encoded.
    /// </summary>
    internal void SelectChoice(ChoiceField field, string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var value in values)
        {
            ArgumentNullException.ThrowIfNull(value);
            ThrowIfLoneSurrogate(value, nameof(values));
        }

        var node = field.Node;
        if (values.Length == 0)
        {
            ClearChoice(field);
            return;
        }

        var multi = field.IsMultiSelect;
        if (values.Length > 1 && !multi)
        {
            throw new ArgumentException($"Choice field '{node.FullName}' does not allow multiple selection, but {values.Length.ToString(CultureInfo.InvariantCulture)} values were given.", nameof(values));
        }

        var (options, exportStrings, rawIndices) = field.ReadOptionsWithExportStrings();
        var lookup = new ChoiceOptionIndex(options);
        var picked = new SortedSet<int>();
        string? custom = null;
        foreach (var value in values)
        {
            var index = lookup.IndexOf(value);
            if (index >= 0)
            {
                picked.Add(index);
            }
            else if (!multi && field.IsEditable)
            {
                custom = value;
            }
            else
            {
                throw new ArgumentException(
                    $"'{value}' is not an option of choice field '{node.FullName}'. Its options are: {string.Join(", ", options.Select(o => $"'{o.ExportValue}'"))}.",
                    nameof(values));
            }
        }

        if (multi)
        {
            var v = new CosArray();
            var indices = new CosArray();
            foreach (var index in picked)
            {
                v.Add(OptionExport(options, exportStrings, index));
                indices.Add(new CosInteger(rawIndices[index]));
            }

            node.Dict[FieldKeys.V] = v;
            node.Dict[FieldKeys.I] = indices;
        }
        else
        {
            node.Dict[FieldKeys.V] = custom is not null ? PdfText.Encode(custom) : OptionExport(options, exportStrings, picked.Min);
            node.Dict.Remove(FieldKeys.I);
        }

        MarkChanged(node, null);
        MarkDirty(node);
    }

    /// <summary>
    /// Clears the selection: /V and /I are removed. A /V that the field only inherits is overridden by an explicit empty
    /// value, because removing the field's own entry would show the parent's.
    /// </summary>
    internal void ClearChoice(ChoiceField field)
    {
        var node = field.Node;
        node.Dict.Remove(FieldKeys.V);
        node.Dict.Remove(FieldKeys.I);
        if (node.Inherited(FieldKeys.V) is not null)
        {
            node.Dict[FieldKeys.V] = field.IsMultiSelect ? new CosArray() : PdfText.Encode(string.Empty);
        }

        MarkChanged(node, null);
        MarkDirty(node);
    }

    // ---- PushButton (§12.5.6.19 /MK) ----------------------------------------------------------------------------

    /// <summary>Sets /MK /CA on every widget (on the field's own dictionary when it has no widget).</summary>
    internal void SetCaption(PushButtonField field, string caption)
    {
        ArgumentNullException.ThrowIfNull(caption);
        ThrowIfLoneSurrogate(caption, nameof(caption));
        var node = field.Node;
        var text = PdfText.Encode(caption);
        if (node.Widgets.Count == 0)
        {
            SetCaption(node, node.Dict, null, text);
        }

        foreach (var widget in node.Widgets)
        {
            SetCaption(node, widget.Dict, widget, text);
        }

        MarkDirty(node);
    }

    private void SetCaption(FieldNode node, CosDictionary holder, WidgetInfo? widget, CosString text)
    {
        var raw = holder.Get(FieldKeys.MK);
        if (_reader.Resolve(raw ?? CosNull.Instance) is CosDictionary mk)
        {
            mk[FieldKeys.CA] = text;

            // An indirect /MK is its own object; a direct one is part of the widget.
            if (raw is CosReference mkReference)
            {
                _reader.MarkChanged(mkReference);
                return;
            }
        }
        else
        {
            holder[FieldKeys.MK] = new CosDictionary { [FieldKeys.CA] = text };
        }

        MarkChanged(node, widget);
    }

    // ---- Shared -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Throws <see cref="ArgumentException"/> for text with a UTF-16 surrogate that has no partner: it is not a character,
    /// so no PDF text string can hold it (encoding it would write a replacement character). A program that passes one has
    /// a bug, so this is not a diagnostic.
    /// </summary>
    private static void ThrowIfLoneSurrogate(string text, string parameterName)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"The text has an unpaired UTF-16 surrogate (U+{(int)text[i]:X4}) at index {i}; it is not valid text."),
                    parameterName);
            }
        }
    }

    private static string SingleLine(string value) =>
        value.Contains('\r', StringComparison.Ordinal) || value.Contains('\n', StringComparison.Ordinal)
            ? value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ')
            : value;

    /// <summary>The export value of option <paramref name="index"/>: a copy of its /Opt string's bytes, else its text encoded.</summary>
    private static CosString OptionExport(IReadOnlyList<ChoiceOption> options, IReadOnlyList<CosString?> exportStrings, int index) =>
        exportStrings[index] is { } original ? new CosString((byte[])original.Bytes.Clone()) : PdfText.Encode(options[index].ExportValue);


    /// <summary>Writes /V on the terminal field and /AS on each widget (<paramref name="widgetState"/> gets the widget's own on-state and its index).</summary>
    private void WriteButton(FieldNode node, CosName value, Func<CosName?, int, CosName> widgetState)
    {
        node.Dict[FieldKeys.V] = value;
        MarkChanged(node, null);
        for (var i = 0; i < node.Widgets.Count; i++)
        {
            var widget = node.Widgets[i];
            widget.Dict[FieldKeys.AS] = widgetState(WidgetStates.OnState(_reader, widget), i);
            MarkChanged(node, widget);
        }

        MarkDirty(node);
    }

    private void MarkDirty(FieldNode node)
    {
        if (_dirtySet.Add(node))
        {
            _dirty.Add(node);
        }
    }

    /// <summary>Marks the indirect object that holds the edited dictionary: the widget's (<paramref name="widget"/>) or the field's.</summary>
    private void MarkChanged(FieldNode node, WidgetInfo? widget) => _marker.MarkField(node, widget);
}

/// <summary>
/// Finds a choice field's entry by value (ISO 32000-2 §12.7.5.4): the first entry whose export value equals it, else the
/// first whose display text does (ordinal). Built once per call, so matching many values against many
/// options costs one pass over each.
/// </summary>
internal sealed class ChoiceOptionIndex
{
    private readonly Dictionary<string, int> _byExport = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _byDisplay = new(StringComparer.Ordinal);

    internal ChoiceOptionIndex(IReadOnlyList<ChoiceOption> options)
    {
        for (var i = 0; i < options.Count; i++)
        {
            _byExport.TryAdd(options[i].ExportValue, i);
            _byDisplay.TryAdd(options[i].DisplayText, i);
        }
    }

    /// <summary>The entry whose export value, else whose display text, equals <paramref name="value"/>; -1 when none.</summary>
    internal int IndexOf(string value) =>
        _byExport.TryGetValue(value, out var index) || _byDisplay.TryGetValue(value, out index) ? index : -1;
}
