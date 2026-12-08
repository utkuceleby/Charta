using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Appearance;

/// <summary>Installs a generated appearance on a widget (ISO 32000-2 §12.5.5).</summary>
internal static class AppearanceWriter
{
    private static readonly CosName D = CosName.Get("D");
    private static readonly CosName R = CosName.Get("R");

    /// <summary>
    /// Adds <paramref name="appearance"/> as an object (the one an earlier save of the form made, when its content is the
    /// same) and makes it the widget's only normal appearance:
    /// <c>/AP &lt;&lt; /N ref &gt;&gt;</c>. The down (/D) and rollover (/R) appearances are kept only for a button, whose
    /// states they hold; for any other field they would show the old value. A push button's <paramref name="down"/>
    /// appearance (its pressed look, regenerated with the caption) replaces the old /D, and the /R goes. The object holding
    /// the widget is marked changed. The streams must be complete (their font resources bound): their content is the
    /// cache key (<see cref="AppearancePass.Install"/> calls this once the fonts are emitted).
    /// </summary>
    internal static void Apply(PdfDocumentReader reader, GeneratedObjects objects, ChangeMarker marker, FieldNode node, WidgetInfo widget, CosStream appearance, CosStream? down = null)
    {
        var reference = objects.Add(reader, appearance);
        var ap = new CosDictionary { [FieldKeys.N] = reference };
        if (down is not null)
        {
            // A push button's regenerated down appearance replaces the old one (it would show the old caption); the
            // rollover appearance goes, for the same reason.
            ap[D] = objects.Add(reader, down);
        }
        else if (node.Kind is FormFieldKind.CheckBox or FormFieldKind.RadioGroup or FormFieldKind.PushButton
            && reader.Resolve(widget.Dict.Get(FieldKeys.AP) ?? CosNull.Instance) is CosDictionary existing)
        {
            foreach (var key in (ReadOnlySpan<CosName>)[D, R])
            {
                if (existing.Get(key) is { } value)
                {
                    ap[key] = value;
                }
            }
        }

        widget.Dict[FieldKeys.AP] = ap;
        marker.MarkField(node, widget);
    }
}
