using Charta.Cos;
using Charta.PDFFiller.Model;

namespace Charta.PDFFiller;

/// <summary>The kind of an interactive form field (ISO 32000-2 §12.7.5).</summary>
public enum FormFieldKind
{
    /// <summary>A text field (/FT /Tx).</summary>
    Text,

    /// <summary>A check box (/FT /Btn without the radio and push-button flags).</summary>
    CheckBox,

    /// <summary>A radio-button group (/FT /Btn with the radio flag).</summary>
    RadioGroup,

    /// <summary>A combo box (/FT /Ch with the combo flag).</summary>
    ComboBox,

    /// <summary>A list box (/FT /Ch without the combo flag).</summary>
    ListBox,

    /// <summary>A push button (/FT /Btn with the push-button flag).</summary>
    PushButton,

    /// <summary>A signature field (/FT /Sig).</summary>
    Signature,
}

/// <summary>A terminal form field. Obtain one from <see cref="PdfForm"/>.</summary>
public abstract class FormField
{
    internal FormField(PdfForm form, FieldNode node, FormFieldKind kind)
    {
        Form = form;
        Node = node;
        Kind = kind;
    }

    /// <summary>The fully qualified name: the partial names from the root to this field, joined with dots (§12.7.4.2).</summary>
    public string FullName => Node.FullName;

    /// <summary>The field's own partial name (/T).</summary>
    public string PartialName => Node.PartialName;

    /// <summary>The field's kind.</summary>
    public FormFieldKind Kind { get; }

    /// <summary>True when the read-only flag is set.</summary>
    public bool IsReadOnly => (Node.Flags & FieldFlags.ReadOnly) != 0;

    /// <summary>True when the required flag is set.</summary>
    public bool IsRequired => (Node.Flags & FieldFlags.Required) != 0;

    /// <summary>True when the no-export flag is set.</summary>
    public bool IsNoExport => (Node.Flags & FieldFlags.NoExport) != 0;

    /// <summary>The tooltip (/TU), or null.</summary>
    public string? ToolTip => Form.TextOf(Node.Own(FieldKeys.TU));

    /// <summary>
    /// The field's value as text, or null when it has none. A check box gives its on-state name or "Off"; a multi-select
    /// choice gives its first selected export value (all of them are in <see cref="ChoiceField.SelectedValues"/>).
    /// </summary>
    public string? Value => ReadValue();

    /// <summary>The number of widget annotations that show the field.</summary>
    public int WidgetCount => Node.Widgets.Count;

    /// <summary>The document the field belongs to.</summary>
    internal PdfForm Form { get; }

    /// <summary>The field's node in the field tree.</summary>
    internal FieldNode Node { get; }

    /// <summary>The field's value as text (see <see cref="Value"/>).</summary>
    internal abstract string? ReadValue();
}

/// <summary>Styling applied to the appearance generated for one <see cref="TextField.SetValue(string, Action{IFieldStyle})"/> call.</summary>
public interface IFieldStyle
{
    /// <summary>Uses a fixed font size in points instead of the field's default (0 means auto-size).</summary>
    IFieldStyle FontSize(double points);

    /// <summary>Sets the text color.</summary>
    IFieldStyle FontColor(Color color);

    /// <summary>Sets the font family.</summary>
    IFieldStyle FontFamily(string family);
}

/// <summary>A text field (/FT /Tx).</summary>
public sealed class TextField : FormField
{
    internal TextField(PdfForm form, FieldNode node)
        : base(form, node, FormFieldKind.Text)
    {
    }

    /// <summary>The maximum number of characters (/MaxLen), or null.</summary>
    public int? MaxLength => CosValues.AsInt(Node.Inherited(FieldKeys.MaxLen)) is > 0 and var length ? length : null;

    /// <summary>True for a multi-line field.</summary>
    public bool IsMultiline => (Node.Flags & FieldFlags.Multiline) != 0;

    /// <summary>True when the comb flag is set (it only has an effect with a /MaxLen on a single-line field).</summary>
    public bool IsComb => (Node.Flags & FieldFlags.Comb) != 0;

    /// <summary>True for a password field.</summary>
    public bool IsPassword => (Node.Flags & FieldFlags.Password) != 0;

    /// <summary>
    /// Sets the value (/V, §12.7.5.3). It is stored as a text string: PDFDocEncoding when every character has a code there,
    /// otherwise UTF-16BE. A single-line field gets each line break replaced by a space; a value over <see cref="MaxLength"/>
    /// is stored whole and reported as <see cref="FormDiagnosticCode.ValueExceedsMaxLen"/>; a rich text value (/RV) is removed.
    /// The appearance is regenerated at save.
    /// </summary>
    public TextField SetValue(string value)
    {
        Form.Writer.SetText(this, value, null);
        return this;
    }

    /// <summary>Sets the value as <see cref="SetValue(string)"/> does and applies the style to the appearance generated at save.</summary>
    public TextField SetValue(string value, Action<IFieldStyle> style)
    {
        ArgumentNullException.ThrowIfNull(style);
        Form.Writer.SetText(this, value, style);
        return this;
    }

    internal override string? ReadValue() => Form.TextOf(Node.V);
}

/// <summary>A check box.</summary>
public sealed class CheckBoxField : FormField
{
    internal CheckBoxField(PdfForm form, FieldNode node)
        : base(form, node, FormFieldKind.CheckBox)
    {
    }

    /// <summary>True when the check box is in an on state.</summary>
    public bool IsChecked => State() is { } state && !state.Equals(FieldKeys.Off);

    /// <summary>The on-state names the widgets define (never "Off"); a check box without appearance streams has the single state "Yes".</summary>
    public IReadOnlyList<string> OnStates => WidgetStates.Display(Form.Writer.OnStateNames(Node));

    /// <summary>Checks the box: /V and each widget's /AS become that widget's own on-state (/Yes when there is no appearance).</summary>
    public CheckBoxField Check()
    {
        Form.Writer.CheckBoxOn(this);
        return this;
    }

    /// <summary>Unchecks the box (/V and /AS become /Off).</summary>
    public CheckBoxField Uncheck()
    {
        Form.Writer.CheckBoxOff(this);
        return this;
    }

    /// <summary>Checks or unchecks the box.</summary>
    public CheckBoxField SetChecked(bool value) => value ? Check() : Uncheck();

    /// <summary>
    /// Checks the box in the given on state, which must be one of <see cref="OnStates"/>; "Off" is never a valid on state.
    /// Throws <see cref="ArgumentException"/> listing the states otherwise.
    /// </summary>
    public CheckBoxField SetExportValue(string onState)
    {
        Form.Writer.CheckBoxExport(this, onState);
        return this;
    }

    internal override string? ReadValue() => State()?.Value ?? "Off";

    /// <summary>The field's /V (a name, or a string some writers produce), else the first widget's /AS; null when neither is set (ISO 32000-2 §12.7.5.2.3).</summary>
    private CosName? State() => WidgetStates.StateOf(Node.V) ?? WidgetStates.FirstAppearanceState(Form.Reader, Node.Widgets);
}

/// <summary>A radio-button group.</summary>
public sealed class RadioGroupField : FormField
{
    internal RadioGroupField(PdfForm form, FieldNode node)
        : base(form, node, FormFieldKind.RadioGroup)
    {
    }

    /// <summary>The export values of the buttons, in widget order.</summary>
    public IReadOnlyList<string> Options => Node.Inherited(FieldKeys.Opt) is CosArray opt
        ? opt.Items.Select(item => Form.TextOf(Form.Reader.Resolve(item)) ?? string.Empty).ToList()
        : WidgetStates.Display(WidgetStates.OnStates(Form.Reader, Node.Widgets));

    /// <summary>The selected export value, or null when no button is selected.</summary>
    public string? SelectedValue => ReadValue();

    /// <summary>
    /// Selects the button with the given export value (an entry of /Opt when the group has one, else the on-state name):
    /// /V and the matching kid's /AS get its state name and every other kid's /AS becomes /Off. Throws
    /// <see cref="ArgumentException"/> for a value that is not one of <see cref="Options"/>.
    /// </summary>
    public RadioGroupField Select(string exportValue)
    {
        Form.Writer.SelectRadio(this, exportValue);
        return this;
    }

    /// <summary>Deselects every button; throws <see cref="InvalidOperationException"/> when the group has the no-toggle-to-off flag.</summary>
    public RadioGroupField Clear()
    {
        Form.Writer.ClearRadio(this);
        return this;
    }

    internal override string? ReadValue()
    {
        var state = WidgetStates.StateOf(Node.V) ?? WidgetStates.FirstAppearanceState(Form.Reader, Node.Widgets);
        if (state is null || state.Equals(FieldKeys.Off))
        {
            return null;
        }

        // With /Opt the state names are indices into it: the export value is the entry at the position of the first
        // widget in that state.
        if (Node.Inherited(FieldKeys.Opt) is CosArray opt)
        {
            var states = WidgetStates.RadioStates(Form.Reader, Node.Widgets, hasOpt: true);
            for (var i = 0; i < states.Length && i < opt.Items.Count; i++)
            {
                if (state.Equals(states[i]) && Form.TextOf(Form.Reader.Resolve(opt.Items[i])) is { } exportValue)
                {
                    return exportValue;
                }
            }
        }

        return state.Value;
    }
}

/// <summary>One entry of a choice field's /Opt array (ISO 32000-2 §12.7.5.4).</summary>
/// <param name="ExportValue">The value stored in /V when the entry is selected.</param>
/// <param name="DisplayText">The text shown to the user.</param>
public readonly record struct ChoiceOption(string ExportValue, string DisplayText);

/// <summary>A combo box or list box (/FT /Ch).</summary>
public sealed class ChoiceField : FormField
{
    internal ChoiceField(PdfForm form, FieldNode node, FormFieldKind kind)
        : base(form, node, kind)
    {
    }

    /// <summary>The options, in document order.</summary>
    public IReadOnlyList<ChoiceOption> Options => ReadOptions(Form, Node, null);

    /// <summary>The export values currently selected.</summary>
    public IReadOnlyList<string> SelectedValues => ReadSelected();

    /// <summary>True when more than one entry may be selected.</summary>
    public bool IsMultiSelect => (Node.Flags & FieldFlags.MultiSelect) != 0;

    /// <summary>True for an editable combo box.</summary>
    public bool IsEditable => Kind == FormFieldKind.ComboBox && (Node.Flags & FieldFlags.Edit) != 0;

    /// <summary>
    /// Selects the entries with the given values. Each value is matched against the export values first and the display
    /// texts second; /V gets the export value (an array for a multi-select field). Throws <see cref="ArgumentException"/> for
    /// a value that is not an option (an editable combo box accepts one), or for several values on a single-select field.
    /// No value clears the selection.
    /// </summary>
    public ChoiceField Select(params string[] values)
    {
        Form.Writer.SelectChoice(this, values);
        return this;
    }

    /// <summary>Clears the selection.</summary>
    public ChoiceField Clear()
    {
        Form.Writer.ClearChoice(this);
        return this;
    }

    internal override string? ReadValue() => ReadSelected() is { Count: > 0 } selected ? selected[0] : null;

    /// <summary>
    /// The options together with the string object each export value was read from (null when it was not a string, for
    /// example a name or a text stream), index for index: /V then reuses the document's own bytes for a selected entry.
    /// The third list gives each option's position in the raw /Opt array, which /I counts.
    /// </summary>
    internal (IReadOnlyList<ChoiceOption> Options, IReadOnlyList<CosString?> ExportStrings, IReadOnlyList<int> RawIndices) ReadOptionsWithExportStrings()
    {
        var exportStrings = new List<CosString?>();
        var options = ReadOptions(Form, Node, exportStrings, out var rawIndices);
        return (options, exportStrings, rawIndices);
    }

    /// <summary>
    /// The /Opt entries (§12.7.5.4): a text string is both export value and display text; an array is [export display].
    /// When <paramref name="exportStrings"/> is given it receives each option's export string object. Static so the
    /// appearance pass, which holds field nodes, reads the options the same way.
    /// </summary>
    internal static List<ChoiceOption> ReadOptions(PdfForm form, FieldNode node, List<CosString?>? exportStrings) =>
        ReadOptions(form, node, exportStrings, out _);

    /// <summary>
    /// <see cref="ReadOptions(PdfForm, FieldNode, List{CosString?})"/> that also gives, for each option returned, the
    /// position of its entry in the raw /Opt array. An entry that is not a text string or a usable pair is skipped for
    /// display, but /I and /TI number the raw array (§12.7.5.4), so they have to be translated through these positions.
    /// </summary>
    internal static List<ChoiceOption> ReadOptions(PdfForm form, FieldNode node, List<CosString?>? exportStrings, out List<int> rawIndices)
    {
        var options = new List<ChoiceOption>();
        rawIndices = [];
        if (node.Inherited(FieldKeys.Opt) is not CosArray opt)
        {
            return options;
        }

        for (var position = 0; position < opt.Items.Count; position++)
        {
            var entry = form.Reader.Resolve(opt.Items[position]);
            if (entry is CosArray { Count: >= 1 } pair)
            {
                var exportValue = form.Reader.Resolve(pair.Items[0]);
                var export = form.TextOf(exportValue);
                var display = pair.Count >= 2 ? form.TextOf(form.Reader.Resolve(pair.Items[1])) : export;
                if (export is not null)
                {
                    options.Add(new ChoiceOption(export, display ?? export));
                    exportStrings?.Add(exportValue as CosString);
                    rawIndices.Add(position);
                }
            }
            else if (form.TextOf(entry) is { } text)
            {
                options.Add(new ChoiceOption(text, text));
                exportStrings?.Add(entry as CosString);
                rawIndices.Add(position);
            }
        }

        return options;
    }

    private List<string> ReadSelected()
    {
        var selected = new List<string>();
        switch (Node.V)
        {
            case CosArray array:
                foreach (var item in array.Items)
                {
                    if (Form.TextOf(Form.Reader.Resolve(item)) is { } text)
                    {
                        selected.Add(text);
                    }
                }

                break;
            case { } single when Form.TextOf(single) is { Length: > 0 } one:
                selected.Add(one);
                break;
        }

        return selected;
    }
}

/// <summary>A push button.</summary>
public sealed class PushButtonField : FormField
{
    internal PushButtonField(PdfForm form, FieldNode node)
        : base(form, node, FormFieldKind.PushButton)
    {
    }

    /// <summary>The caption (/MK /CA), or null.</summary>
    public string? Caption
    {
        get
        {
            var holder = Node.Widgets.Count > 0 ? Node.Widgets[0].Dict : Node.Dict;
            return Form.Reader.Resolve(holder.Get(FieldKeys.MK) ?? CosNull.Instance) is CosDictionary mk
                ? Form.TextOf(Form.Reader.Resolve(mk.Get(FieldKeys.CA) ?? CosNull.Instance))
                : null;
        }
    }

    /// <summary>Sets the caption (/MK /CA) of every widget; the appearance is regenerated at save.</summary>
    public PushButtonField SetCaption(string caption)
    {
        Form.Writer.SetCaption(this, caption);
        return this;
    }

    internal override string? ReadValue() => null;
}

/// <summary>A signature field. It cannot be filled; it is only inspected.</summary>
public sealed class SignatureField : FormField
{
    internal SignatureField(PdfForm form, FieldNode node)
        : base(form, node, FormFieldKind.Signature)
    {
    }

    /// <summary>True when the field holds a signature value.</summary>
    public bool IsSigned => Node.V is CosDictionary;

    internal override string? ReadValue() => null;
}
