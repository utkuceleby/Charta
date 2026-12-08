using System.Globalization;
using Charta.Cos;
using Charta.Reading;

namespace Charta.PDFFiller.Model;

/// <summary>
/// One widget annotation that shows a field (ISO 32000-2 §12.5.6.19, §12.7.4.1).
/// </summary>
/// <param name="Ref">The widget's indirect reference, or null for a direct dictionary.</param>
/// <param name="Dict">The widget dictionary (the field dictionary itself for a merged field and widget).</param>
/// <param name="Page">The page that shows the widget, or null when no page lists it.</param>
/// <param name="Rect">The widget rectangle normalised to [left, bottom, right, top]; all zeros when /Rect is missing or malformed.</param>
internal sealed record WidgetInfo(CosReference? Ref, CosDictionary Dict, PdfPageInfo? Page, double[] Rect);

/// <summary>
/// Reads the appearance states of button widgets (ISO 32000-2 §12.5.5, §12.7.5.2.3). A state is identified by its
/// <see cref="CosName"/> (raw bytes); <see cref="CosName.Value"/> is only for display.
/// </summary>
internal static class WidgetStates
{
    /// <summary>The widget's on-state: the first key of /AP /N other than /Off, or null when it has none.</summary>
    internal static CosName? OnState(PdfDocumentReader reader, WidgetInfo widget)
    {
        if (reader.Resolve(widget.Dict.Get(FieldKeys.AP) ?? CosNull.Instance) is CosDictionary ap
            && reader.Resolve(ap.Get(FieldKeys.N) ?? CosNull.Instance) is CosDictionary normal)
        {
            foreach (var entry in normal.Entries)
            {
                if (!entry.Key.Equals(FieldKeys.Off))
                {
                    return entry.Key;
                }
            }
        }

        return null;
    }

    /// <summary>The distinct on-states of the widgets, in widget order.</summary>
    internal static List<CosName> OnStates(PdfDocumentReader reader, IReadOnlyList<WidgetInfo> widgets)
    {
        var states = new List<CosName>();
        var seen = new HashSet<CosName>();
        foreach (var widget in widgets)
        {
            if (OnState(reader, widget) is { } state && seen.Add(state))
            {
                states.Add(state);
            }
        }

        return states;
    }

    /// <summary>
    /// The state a /V or /AS value stands for: a name is the state; a string (some writers produce <c>(Yes)</c>) is the
    /// name with those bytes. A string that cannot be a state name (empty, or with a space or control character) and the
    /// empty name stand for /Off: a box whose /V is <c>()</c> is not checked. Null for anything else.
    /// </summary>
    internal static CosName? StateOf(CosValue? value) => value switch
    {
        CosName { Value.Length: 0 } => FieldKeys.Off,
        CosName name => name,
        CosString text when IsNameLike(text.Bytes) => CosName.FromBytes(text.Bytes),
        CosString => FieldKeys.Off,
        _ => null,
    };

    /// <summary>True for bytes that can spell a state name: at least one, and none of them a space or a control character.</summary>
    private static bool IsNameLike(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return false;
        }

        foreach (var b in bytes)
        {
            if (b <= 0x20 || b == 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The /AS of the first widget that has one, or null.</summary>
    internal static CosName? FirstAppearanceState(PdfDocumentReader reader, IReadOnlyList<WidgetInfo> widgets)
    {
        foreach (var widget in widgets)
        {
            if (reader.Resolve(widget.Dict.Get(FieldKeys.AS) ?? CosNull.Instance) is CosName state)
            {
                return state;
            }
        }

        return null;
    }

    /// <summary>
    /// The state of each widget of a radio group: its on-state, or (when the group has /Opt, whose entries the states
    /// index, §12.7.5.2.4) the widget's index as a name when it has no appearance. Null where there is none.
    /// </summary>
    internal static CosName?[] RadioStates(PdfDocumentReader reader, IReadOnlyList<WidgetInfo> widgets, bool hasOpt)
    {
        var states = new CosName?[widgets.Count];
        for (var i = 0; i < states.Length; i++)
        {
            states[i] = OnState(reader, widgets[i]) ?? (hasOpt ? CosName.FromString(i.ToString(CultureInfo.InvariantCulture)) : null);
        }

        return states;
    }

    /// <summary>The display strings of <paramref name="names"/>, without repeats (different raw names may show alike).</summary>
    internal static List<string> Display(IEnumerable<CosName> names) => names.Select(n => n.Value).Distinct(StringComparer.Ordinal).ToList();
}
