using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Saving;

/// <summary>
/// Removes flattened fields from the field tree of the output (ISO 32000-2 §12.7.4): each one leaves the
/// /Kids array of its parent (or /AcroForm /Fields), a parent whose kids all went is pruned the same way, and when
/// /Fields ends up empty the whole /AcroForm goes from the catalog, its /XFA and /DR with it. A /CO (calculation order)
/// entry naming a removed field is dropped too. The edits are save-scoped copies (<see cref="SaveOverrides"/>): an edited
/// array or dictionary is written in place of its indirect object, or, when it is direct, its holder is copied in turn.
/// Only the ancestors of removed fields are walked, at most <see cref="FieldTree.MaxDepth"/> deep, each once.
/// </summary>
internal static class FieldTreePruner
{
    private static readonly CosName CO = CosName.Get("CO");

    /// <summary>
    /// Removes <paramref name="removed"/> from the field tree of the output; true when that emptied /Fields, so the output
    /// has no /AcroForm (and no /XFA) at all.
    /// </summary>
    internal static bool Prune(PdfDocumentReader reader, FieldTree tree, IReadOnlyList<FieldNode> removed, SaveOverrides overrides)
    {
        if (tree.AcroForm is not { } acroForm || removed.Count == 0)
        {
            return false;
        }

        var gone = new HashSet<CosDictionary>(removed.Select(n => n.Dict), ReferenceEqualityComparer.Instance);
        var ancestors = new HashSet<CosDictionary>(ReferenceEqualityComparer.Instance);
        foreach (var node in removed)
        {
            for (var parent = node.Parent; parent is not null && ancestors.Add(parent.Dict); parent = parent.Parent)
            {
            }
        }

        var walker = new Walker(reader, gone, ancestors, overrides);
        var fieldsRaw = acroForm.Get(FieldKeys.Fields);
        if (fieldsRaw is not null && reader.Resolve(fieldsRaw) is CosArray fields && walker.Array(fields, 0) is { } rebuilt)
        {
            if (rebuilt.Count == 0)
            {
                overrides.RemoveAcroForm();
                return true;
            }

            if (fieldsRaw is CosReference reference)
            {
                overrides.Set(reference, rebuilt);
            }
            else
            {
                overrides.SetInAcroForm(FieldKeys.Fields, rebuilt);
            }
        }

        // The calculation order lists fields; one that left the form must not be kept alive (and written) by it.
        var coRaw = acroForm.Get(CO);
        if (coRaw is not null && reader.Resolve(coRaw) is CosArray order && order.Items.Any(i => reader.Resolve(i) is CosDictionary d && gone.Contains(d)))
        {
            var kept = new CosArray([.. order.Items.Where(i => !(reader.Resolve(i) is CosDictionary d && gone.Contains(d)))]);
            if (coRaw is CosReference coReference)
            {
                overrides.Set(coReference, kept);
            }
            else
            {
                overrides.SetInAcroForm(CO, kept);
            }
        }

        return false;
    }

    private sealed class Walker(PdfDocumentReader reader, HashSet<CosDictionary> gone, HashSet<CosDictionary> ancestors, SaveOverrides overrides)
    {
        private readonly HashSet<CosDictionary> _visited = new(ReferenceEqualityComparer.Instance);

        /// <summary>The array without its removed entries (and with edited direct ones), or null when nothing changed.</summary>
        internal CosArray? Array(CosArray array, int depth)
        {
            List<CosValue>? kept = null;
            for (var i = 0; i < array.Items.Count; i++)
            {
                var item = array.Items[i];
                var next = Item(item, depth);
                if (kept is null && ReferenceEquals(next, item))
                {
                    continue;
                }

                kept ??= [.. array.Items.Take(i)];
                if (next is not null)
                {
                    kept.Add(next);
                }
            }

            return kept is null ? null : new CosArray([.. kept]);
        }

        /// <summary>
        /// What a /Kids or /Fields entry becomes: null when the field is removed (flattened, or a parent whose kids all
        /// went), the entry itself when it is unchanged in the output (or indirect and overridden), else an edited copy.
        /// </summary>
        private CosValue? Item(CosValue item, int depth)
        {
            if (reader.Resolve(item) is not CosDictionary dict)
            {
                return item;
            }

            if (gone.Contains(dict))
            {
                return null;
            }

            if (!ancestors.Contains(dict) || depth >= FieldTree.MaxDepth || !_visited.Add(dict))
            {
                return item;
            }

            var kidsRaw = dict.Get(FieldKeys.Kids);
            if (kidsRaw is null || reader.Resolve(kidsRaw) is not CosArray kids || Array(kids, depth + 1) is not { } rebuilt)
            {
                return item;
            }

            if (rebuilt.Count == 0)
            {
                return null;
            }

            if (kidsRaw is CosReference kidsReference)
            {
                overrides.Set(kidsReference, rebuilt);
                return item;
            }

            var copy = SaveOverrides.Copy(dict);
            copy[FieldKeys.Kids] = rebuilt;
            return overrides.Commit(item, copy);
        }
    }
}
