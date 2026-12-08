using Charta.Cos;
using Charta.Reading;

namespace Charta.PDFFiller.Model;

/// <summary>
/// Finds the indirect object that holds an edited dictionary and records it with
/// <see cref="PdfDocumentReader.MarkChanged"/>, so the writers emit the edit (ISO 32000-2 §7.3.10: only indirect objects
/// are written separately; a direct dictionary is written as part of the object that contains it). A document whose
/// /Root is a direct dictionary and whose /AcroForm and fields are direct too (§7.5.5 forbids it, the reader accepts it)
/// has no object to mark: the edit is then part of the trailer, a full rewrite writes it as it is, and the marker does
/// nothing. The save never appends an update to such a file (see <see cref="PdfForm.Save(Stream, PdfFormSaveOptions?)"/>),
/// so nothing is lost.
/// </summary>
internal sealed class ChangeMarker(PdfDocumentReader reader, FieldTree tree)
{
    /// <summary>Marks the indirect object that holds the edited dictionary: the widget's (<paramref name="widget"/>) or the field's.</summary>
    internal void MarkField(FieldNode node, WidgetInfo? widget)
    {
        if (HolderOf(node, widget) is { } holder)
        {
            reader.MarkChanged(holder);
        }
    }

    /// <summary>
    /// The indirect object <see cref="MarkField"/> marks for an edit of the field's dictionary (<paramref name="widget"/>
    /// null) or of the widget's: the widget's own object, else the field's /Kids array when it is indirect, else the
    /// field's holder (see <see cref="OwnerOf"/>). Null when nothing in the chain is an object (see the class remarks).
    /// </summary>
    internal CosReference? HolderOf(FieldNode node, WidgetInfo? widget) =>
        widget is null || ReferenceEquals(widget.Dict, node.Dict) ? OwnerOf(node) : widget.Ref ?? KidsArrayOf(node) ?? OwnerOf(node);

    /// <summary>Marks the object that holds the /AcroForm dictionary: its own, else the catalog; nothing when there is neither.</summary>
    internal void MarkAcroForm()
    {
        if (AcroFormOwner() is { } owner)
        {
            reader.MarkChanged(owner);
        }
    }

    /// <summary>
    /// Marks the object that holds a dictionary stored under some key of a parent: <paramref name="entry"/> (the raw
    /// value of that key) when it is a reference, else the parent's holder (<paramref name="markParent"/>).
    /// </summary>
    internal void MarkEntry(CosValue? entry, Action markParent)
    {
        if (entry is CosReference reference)
        {
            reader.MarkChanged(reference);
        }
        else
        {
            markParent();
        }
    }

    /// <summary>The reference of the node's /Kids array when it is an indirect object, else null.</summary>
    private static CosReference? KidsArrayOf(FieldNode node) => node.Dict.Get(FieldKeys.Kids) as CosReference;

    /// <summary>The indirect object that holds /AcroForm: its own reference, else the catalog's; null for a direct /Root.</summary>
    private CosReference? AcroFormOwner() =>
        reader.Catalog.Get(FieldKeys.AcroForm) as CosReference
        ?? reader.CatalogReference;

    /// <summary>
    /// The indirect object that holds the field's dictionary: its own, else the indirect /Kids array that lists it, else
    /// the nearest ancestor's, and for a root field the indirect /Fields array, /AcroForm or the catalog (null when none
    /// of them is an object).
    /// </summary>
    private CosReference? OwnerOf(FieldNode node)
    {
        FieldNode? current = node;
        while (current is not null)
        {
            if (current.Ref is { } reference)
            {
                return reference;
            }

            if (current.Parent is { } parent && KidsArrayOf(parent) is { } kids)
            {
                return kids;
            }

            current = current.Parent;
        }

        if (tree.AcroForm?.Get(FieldKeys.Fields) is CosReference fields)
        {
            return fields;
        }

        return AcroFormOwner();
    }
}
