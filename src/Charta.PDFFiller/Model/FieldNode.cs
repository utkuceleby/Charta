using Charta.Cos;
using Charta.Reading;

namespace Charta.PDFFiller.Model;

/// <summary>
/// A node of the field tree (ISO 32000-2 §12.7.4.2): one field dictionary with its place in the hierarchy. The
/// inheritable attributes (V, DV, DA, Q, and anything else through <see cref="Inherited"/>) are read
/// through the parent chain on every access, so a later change to a dictionary is seen; FT and Ff never change while
/// filling and are read once. The tree stops at <see cref="FieldTree.MaxDepth"/> levels, which bounds every chain walk.
/// </summary>
internal sealed class FieldNode
{
    private readonly PdfDocumentReader _reader;
    private readonly CosDictionary? _acroForm;

    private string? _partialName;
    private string? _fullName;
    private CosName? _fieldType;
    private bool _fieldTypeRead;
    private int? _flags;

    internal FieldNode(PdfDocumentReader reader, CosDictionary? acroForm, CosReference? reference, CosDictionary dict, FieldNode? parent)
    {
        _reader = reader;
        _acroForm = acroForm;
        Ref = reference;
        Dict = dict;
        Parent = parent;
        Depth = parent is null ? 1 : parent.Depth + 1;
    }

    /// <summary>The field's indirect reference, or null for a direct dictionary.</summary>
    internal CosReference? Ref { get; }

    /// <summary>The field dictionary.</summary>
    internal CosDictionary Dict { get; }

    /// <summary>The parent in the tree, or null for a root field.</summary>
    internal FieldNode? Parent { get; }

    /// <summary>The nesting level: 1 for a root field.</summary>
    internal int Depth { get; }

    /// <summary>The partial name (/T); empty for a nameless node or a /T that is not a text string.</summary>
    internal string PartialName => _partialName ??= _reader.Resolve(Dict.Get(FieldKeys.T) ?? CosNull.Instance) switch
    {
        CosString s => PdfText.Decode(s),
        CosName n => n.Value,
        _ => string.Empty,
    };

    /// <summary>
    /// The ancestors' partial names and this node's, joined with '.'; nameless nodes are skipped (§12.7.4.2). Computed
    /// on first use, once per node, from the parent's full name; a nameless node shares its parent's string. The tree
    /// caps its length (<see cref="FieldTree.MaxFullNameLength"/>).
    /// </summary>
    internal string FullName => _fullName ??= BuildFullName();

    /// <summary>The widgets that show this field; set once for a terminal field.</summary>
    internal IReadOnlyList<WidgetInfo> Widgets { get; set; } = [];

    /// <summary>The inherited /FT, or null.</summary>
    internal CosName? FieldType
    {
        get
        {
            // The field type never changes while filling, so the walk over the parents happens once.
            if (!_fieldTypeRead)
            {
                _fieldType = Inherited(FieldKeys.FT) as CosName;
                _fieldTypeRead = true;
            }

            return _fieldType;
        }
    }

    /// <summary>The inherited /Ff field flags (0 when none).</summary>
    internal int Flags => _flags ??= CosValues.AsInt(Inherited(FieldKeys.Ff)) ?? 0;

    /// <summary>The inherited /V, resolved, or null.</summary>
    internal CosValue? V => Inherited(FieldKeys.V);

    /// <summary>The inherited /DV, resolved, or null.</summary>
    internal CosValue? DV => Inherited(FieldKeys.DV);

    /// <summary>The inherited /DA, falling back to the AcroForm's /DA; null when there is none.</summary>
    internal string? DA =>
        (Inherited(FieldKeys.DA) ?? Resolve(_acroForm?.Get(FieldKeys.DA))) is CosString s ? PdfText.Decode(s) : null;

    /// <summary>The inherited /Q quadding, falling back to the AcroForm's /Q (0 = left, 1 = centre, 2 = right).</summary>
    internal int Q => CosValues.AsInt(Inherited(FieldKeys.Q) ?? Resolve(_acroForm?.Get(FieldKeys.Q))) ?? 0;

    /// <summary>The field kind from /FT and /Ff, or null when /FT is missing or not one of Tx, Btn, Ch, Sig (§12.7.5).</summary>
    internal FormFieldKind? Kind
    {
        get
        {
            var ft = FieldType;
            var flags = Flags;
            if (ft is null)
            {
                return null;
            }

            if (ft.Equals(FieldKeys.Tx))
            {
                return FormFieldKind.Text;
            }

            if (ft.Equals(FieldKeys.Btn))
            {
                return (flags & FieldFlags.PushButton) != 0 ? FormFieldKind.PushButton
                    : (flags & FieldFlags.Radio) != 0 ? FormFieldKind.RadioGroup
                    : FormFieldKind.CheckBox;
            }

            if (ft.Equals(FieldKeys.Ch))
            {
                return (flags & FieldFlags.Combo) != 0 ? FormFieldKind.ComboBox : FormFieldKind.ListBox;
            }

            return ft.Equals(FieldKeys.Sig) ? FormFieldKind.Signature : null;
        }
    }

    /// <summary>The resolved value of <paramref name="key"/> on this node or the nearest ancestor that has it (null counts as absent).</summary>
    internal CosValue? Inherited(CosName key)
    {
        for (var node = this; node is not null; node = node.Parent)
        {
            var value = Resolve(node.Dict.Get(key));
            if (value is not null)
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>The resolved value of <paramref name="key"/> on this node's own dictionary, or null.</summary>
    internal CosValue? Own(CosName key) => Resolve(Dict.Get(key));

    /// <summary>The resolved <paramref name="value"/>, or null when it is absent or null.</summary>
    private CosValue? Resolve(CosValue? value)
    {
        if (value is null)
        {
            return null;
        }

        var resolved = _reader.Resolve(value);
        return resolved is CosNull ? null : resolved;
    }

    /// <summary>The length <see cref="FullName"/> has, computed without building it.</summary>
    internal int FullNameLength
    {
        get
        {
            var parent = Parent?.FullName.Length ?? 0;
            var partial = PartialName.Length;
            return partial == 0 ? parent : parent == 0 ? partial : parent + 1 + partial;
        }
    }

    private string BuildFullName()
    {
        var parent = Parent?.FullName ?? string.Empty;
        var partial = PartialName;
        return partial.Length == 0 ? parent
            : parent.Length == 0 ? partial
            : string.Concat(parent, ".", partial);
    }
}

/// <summary>Field flag bits (ISO 32000-2 §12.7.5.1 Table 226 and the per-type tables); bit 1 is the value 1.</summary>
internal static class FieldFlags
{
    internal const int ReadOnly = 1;
    internal const int Required = 1 << 1;
    internal const int NoExport = 1 << 2;
    internal const int Multiline = 1 << 12;
    internal const int Password = 1 << 13;
    internal const int NoToggleToOff = 1 << 14;
    internal const int Radio = 1 << 15;
    internal const int PushButton = 1 << 16;
    internal const int Combo = 1 << 17;
    internal const int Edit = 1 << 18;
    internal const int FileSelect = 1 << 20;
    internal const int MultiSelect = 1 << 21;
    internal const int Comb = 1 << 24;
    internal const int RadiosInUnison = 1 << 25;
}

/// <summary>PDF names used by the field model.</summary>
internal static class FieldKeys
{
    internal static readonly CosName FT = CosName.Get("FT");
    internal static readonly CosName Ff = CosName.Get("Ff");
    internal static readonly CosName T = CosName.Get("T");
    internal static readonly CosName TU = CosName.Get("TU");
    internal static readonly CosName V = CosName.Get("V");
    internal static readonly CosName DV = CosName.Get("DV");
    internal static readonly CosName DA = CosName.Get("DA");
    internal static readonly CosName Q = CosName.Get("Q");
    internal static readonly CosName Opt = CosName.Get("Opt");
    internal static readonly CosName MaxLen = CosName.Get("MaxLen");
    internal static readonly CosName Kids = CosName.Get("Kids");
    internal static readonly CosName Parent = CosName.Get("Parent");
    internal static readonly CosName Rect = CosName.Get("Rect");
    internal static readonly CosName Subtype = CosName.Get("Subtype");
    internal static readonly CosName P = CosName.Get("P");
    internal static readonly CosName AS = CosName.Get("AS");
    internal static readonly CosName AP = CosName.Get("AP");
    internal static readonly CosName N = CosName.Get("N");
    internal static readonly CosName MK = CosName.Get("MK");
    internal static readonly CosName CA = CosName.Get("CA");
    internal static readonly CosName Widget = CosName.Get("Widget");
    internal static readonly CosName Off = CosName.Get("Off");
    internal static readonly CosName Tx = CosName.Get("Tx");
    internal static readonly CosName Btn = CosName.Get("Btn");
    internal static readonly CosName Ch = CosName.Get("Ch");
    internal static readonly CosName Sig = CosName.Get("Sig");
    internal static readonly CosName I = CosName.Get("I");
    internal static readonly CosName RV = CosName.Get("RV");
    internal static readonly CosName TI = CosName.Get("TI");
    internal static readonly CosName Yes = CosName.Get("Yes");
    internal static readonly CosName Fields = CosName.Get("Fields");
    internal static readonly CosName AcroForm = CosName.Get("AcroForm");
}
