using System.Globalization;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Saving;

/// <summary>
/// Checks what an incremental save of a protected document changes against what protects it.
/// <para>
/// It runs on the objects the update will write, before anything is written, so strict mode can stop the save. Charta
/// does not validate signatures or revisions (use an external PDF signature validator for that); it reports the
/// changes it knows a signature does not permit, each as <see cref="FormDiagnosticCode.ChangeNotPermittedBySignature"/>
/// (an Error):
/// </para>
/// <list type="bullet">
///   <item>A certification with DocMDP /P 1 (ISO 32000-2 §12.8.2.2, Table 257), also one recorded only in a
///     signature's /Reference, or an approval signature whose PDF 2.0 /Lock /P is 1 (Table 236): no change at all is
///     permitted after it. /P 2 and 3 permit form filling.</item>
///   <item>Usage rights (/Perms /UR3 or /UR, §12.8.2.3) whose /Form rights lack /FillIn, when fields are filled.</item>
///   <item>A FieldMDP lock (§12.8.2.4) that covers a filled field: once per field and signature, however many locks of
///     that signature (its field's /Lock and its /Reference FieldMDP entries) cover the field.</item>
///   <item>Any written object other than the allowed ones: "unexpected change to object N". The protected mode of the
///     appearance pass should make this impossible; it is the safety net. After a full rewrite of the same document in
///     the same session, the message says to reopen the saved output.</item>
/// </list>
/// <para>
/// The allowed objects are those the filling legitimately touches:
/// </para>
/// <list type="bullet">
///   <item>the objects <see cref="ChangeMarker"/> marks for the filled fields' dictionaries and their widgets'
///     dictionaries (their own objects, an indirect /Kids array, or the nearest indirect owner of a direct one);</item>
///   <item>the same for the ancestors whose inherited /RV the fill removed, unless a FieldMDP lock covers another
///     terminal field below them (whose inherited value the removal changes);</item>
///   <item>a filled push button's indirect /MK (its caption);</item>
///   <item>the objects added in this session (<see cref="PdfDocumentReader.IsAddedObject"/>) that those reach, by the
///     writer's own reachability rule (<see cref="IncrementalUpdateWriter.ReachableAddedObjects"/>): new appearance
///     streams and fonts.</item>
/// </list>
/// </summary>
internal static class ProtectedChangeValidator
{
    /// <summary>The most "unexpected change" objects reported one by one; the rest are counted in one more diagnostic.</summary>
    internal const int MaxUnexpectedReported = 20;

    /// <summary>
    /// The diagnostics of an incremental update that writes <paramref name="written"/> on a document protected by
    /// <paramref name="protection"/>, after the fields <paramref name="filled"/> of <paramref name="tree"/> were filled;
    /// <paramref name="overrides"/> are the write-time overrides the update is written with (the same the writer gets),
    /// and <paramref name="editedAncestors"/> the ancestors of filled fields that the fill edited too (an inherited /RV
    /// removed, <see cref="Filling.ValueWriter.EditedAncestors"/>). <paramref name="afterRewrite"/> says that an earlier
    /// full rewrite of this protected document ran in the same session (<see cref="PdfForm.RewroteProtectedDocument"/>):
    /// an unexpected change then names it as the likely cause. Empty when nothing is written.
    /// </summary>
    internal static IReadOnlyList<FormDiagnostic> Validate(
        PdfDocumentReader reader,
        ProtectionInfo protection,
        IReadOnlyCollection<CosReference> written,
        FieldTree tree,
        IReadOnlyCollection<FieldNode> filled,
        IReadOnlyDictionary<CosReference, CosValue>? overrides,
        IReadOnlyCollection<FieldNode>? editedAncestors = null,
        bool afterRewrite = false)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(protection);
        ArgumentNullException.ThrowIfNull(written);
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(filled);
        var diagnostics = new List<FormDiagnostic>();
        if (written.Count == 0)
        {
            return diagnostics;
        }

        NoChangesPermitted(protection, diagnostics);
        if (protection.UsageRightsDenyFillIn && filled.Count > 0)
        {
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.ChangeNotPermittedBySignature,
                null,
                "The document's usage rights do not permit form fill-in (/Perms /UR3 or /UR without /FillIn in its /Form rights, ISO 32000-2 §12.8.2.3, Table 259); this incremental update fills fields, so Acrobat will flag the usage rights."));
        }

        LockedFields(protection, filled, diagnostics);
        Unexpected(reader, protection, written, tree, filled, editedAncestors ?? [], overrides, afterRewrite, diagnostics);
        return diagnostics;
    }

    /// <summary>DocMDP /P 1 and the PDF 2.0 /Lock /P 1: the update changes the document, which they do not permit at all.</summary>
    private static void NoChangesPermitted(ProtectionInfo protection, List<FormDiagnostic> diagnostics)
    {
        var certification = protection.Certification;
        if (certification is { P: 1 })
        {
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.ChangeNotPermittedBySignature,
                null,
                "The document is certified with no changes permitted (DocMDP /P 1 in /Perms /DocMDP or in a signature's /Reference, or a /P that cannot be read, ISO 32000-2 §12.8.2.2); this incremental update changes it, so the certification no longer holds and Acrobat will flag it."));
        }
        else
        {
            foreach (var docMdp in protection.ReferenceDocMdp)
            {
                if (docMdp.P == 1)
                {
                    diagnostics.Add(new FormDiagnostic(
                        FormDiagnosticCode.ChangeNotPermittedBySignature,
                        docMdp.Owner.FieldName,
                        $"{Capitalized(Describe(docMdp.Owner, protection))} records a DocMDP transform with no changes permitted (/P 1, or a /P that cannot be read, ISO 32000-2 §12.8.2.2); this incremental update changes the document, so Acrobat will flag that signature."));
                }
            }
        }

        foreach (var permission in protection.LockPermissions)
        {
            if (permission.P != 1 || (certification is { P: 1 } && ReferenceEquals(permission.Owner, certification.Signature)))
            {
                continue;
            }

            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.ChangeNotPermittedBySignature,
                permission.Owner.FieldName,
                $"{Capitalized(Describe(permission.Owner, protection))} permits no changes after it (/Lock /P 1, or a /P that cannot be read, ISO 32000-2 Table 236); this incremental update changes the document, so Acrobat will flag that signature."));
        }
    }

    /// <summary>A FieldMDP lock covering a filled field, once per (field, signature).</summary>
    private static void LockedFields(ProtectionInfo protection, IReadOnlyCollection<FieldNode> filled, List<FormDiagnostic> diagnostics)
    {
        if (protection.FieldLocks.Count == 0)
        {
            return;
        }

        var reported = new HashSet<(string Field, SignatureRef Owner)>();
        var covers = new Dictionary<(LockAction Action, LockedNames Names), bool>();
        foreach (var node in filled)
        {
            // Locks over the same names list share one lookup per field, however many signatures hold them.
            var name = node.FullName;
            covers.Clear();
            foreach (var fieldLock in protection.FieldLocks)
            {
                var key = (fieldLock.Action, fieldLock.Fields);
                if (!covers.TryGetValue(key, out var covered))
                {
                    covered = fieldLock.Covers(name);
                    covers.Add(key, covered);
                }

                if (covered && reported.Add((name, fieldLock.Owner)))
                {
                    diagnostics.Add(new FormDiagnostic(
                        FormDiagnosticCode.ChangeNotPermittedBySignature,
                        name,
                        $"The field is locked by {Describe(fieldLock.Owner, protection)} (FieldMDP, ISO 32000-2 §12.8.2.4); changing it is not permitted by that signature, and Acrobat will flag it."));
                }
            }
        }
    }

    /// <summary>The written objects that are not the allowed ones (see the class summary).</summary>
    private static void Unexpected(
        PdfDocumentReader reader,
        ProtectionInfo protection,
        IReadOnlyCollection<CosReference> written,
        FieldTree tree,
        IReadOnlyCollection<FieldNode> filled,
        IReadOnlyCollection<FieldNode> editedAncestors,
        IReadOnlyDictionary<CosReference, CosValue>? overrides,
        bool afterRewrite,
        List<FormDiagnostic> diagnostics)
    {
        var hint = afterRewrite
            ? " An earlier full-rewrite save in this session changed shared form resources; reopen the saved output before saving incrementally."
            : string.Empty;
        var allowed = Allowed(reader, protection, tree, filled, editedAncestors, WriteOverrides.Normalize(reader, overrides));
        var unexpected = written.Select(r => r.ObjectNumber).Where(n => !allowed.Contains(n)).ToList();
        foreach (var number in unexpected.Take(MaxUnexpectedReported))
        {
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.ChangeNotPermittedBySignature,
                null,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The incremental update makes an unexpected change to object {number}: on a document with {protection.Describe()}, a fill changes only the filled fields and their widgets, so this change may not be permitted and Acrobat may flag the signatures.{hint}")));
        }

        if (unexpected.Count > MaxUnexpectedReported)
        {
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.ChangeNotPermittedBySignature,
                null,
                string.Create(CultureInfo.InvariantCulture, $"The incremental update makes unexpected changes to {unexpected.Count - MaxUnexpectedReported} more objects.{hint}")));
        }
    }

    /// <summary>
    /// The numbers of the objects the filling may write: the holders of the filled fields and widgets, the holders of
    /// the ancestors the fill edited (an inherited /RV removed) unless a FieldMDP lock covers another terminal field
    /// below them (see <see cref="LockedDescendant"/>), a filled push button's indirect /MK, and the added objects
    /// those reach (<see cref="IncrementalUpdateWriter.ReachableAddedObjects"/>, from the values the update writes: an
    /// override's value when there is one).
    /// </summary>
    private static HashSet<int> Allowed(
        PdfDocumentReader reader,
        ProtectionInfo protection,
        FieldTree tree,
        IReadOnlyCollection<FieldNode> filled,
        IReadOnlyCollection<FieldNode> editedAncestors,
        IReadOnlyDictionary<int, CosValue> byNumber)
    {
        var marker = new ChangeMarker(reader, tree);
        var allowed = new HashSet<int>();

        // A holder is null only for a direct /Root with a direct /AcroForm, which is never saved as an update.
        void AddHolder(CosReference? holder)
        {
            if (holder is { } reference)
            {
                allowed.Add(reference.ObjectNumber);
            }
        }

        foreach (var node in filled)
        {
            AddHolder(marker.HolderOf(node, null));
            foreach (var widget in node.Widgets)
            {
                AddHolder(marker.HolderOf(node, widget));
            }

            if (node.Kind == FormFieldKind.PushButton)
            {
                // The caption (/MK /CA) is written in place; an indirect /MK is its own object (ValueWriter.SetCaption).
                IEnumerable<CosDictionary> holders = node.Widgets.Count == 0 ? [node.Dict] : node.Widgets.Select(w => w.Dict);
                foreach (var holder in holders)
                {
                    if (holder.Get(FieldKeys.MK) is CosReference mk)
                    {
                        allowed.Add(mk.ObjectNumber);
                    }
                }
            }
        }

        var locked = LockedDescendant(protection, tree, filled, editedAncestors);
        foreach (var ancestor in editedAncestors)
        {
            // An ancestor whose change reaches a locked field stays out, so its object is reported as unexpected.
            if (!locked.Contains(ancestor))
            {
                AddHolder(marker.HolderOf(ancestor, null));
            }
        }

        // The added objects those reach, walked exactly as the writer walks them (its override values included).
        var roots = allowed.Select(n => IncrementalUpdateWriter.WrittenValue(reader, byNumber, n)).ToList();
        allowed.UnionWith(IncrementalUpdateWriter.ReachableAddedObjects(reader, byNumber, roots));
        return allowed;
    }

    /// <summary>
    /// The edited ancestors with a terminal descendant that was not filled and that a FieldMDP lock covers: removing
    /// the ancestor's /RV changes what that field inherits (§12.7.5.3), which the lock does not permit. Each terminal's
    /// /Parent chain is walked once, and only a terminal below an edited ancestor is matched against the locks (once
    /// per distinct action and names list, however many signatures hold them).
    /// </summary>
    private static HashSet<FieldNode> LockedDescendant(
        ProtectionInfo protection,
        FieldTree tree,
        IReadOnlyCollection<FieldNode> filled,
        IReadOnlyCollection<FieldNode> editedAncestors)
    {
        var locked = new HashSet<FieldNode>();
        if (editedAncestors.Count == 0 || protection.FieldLocks.Count == 0)
        {
            return locked;
        }

        var edited = new HashSet<FieldNode>(editedAncestors);
        var filledSet = new HashSet<FieldNode>(filled);
        var locks = protection.FieldLocks.Select(l => (l.Action, l.Fields)).Distinct().ToList();
        var above = new List<FieldNode>();
        foreach (var terminal in tree.Terminals)
        {
            if (filledSet.Contains(terminal))
            {
                continue;
            }

            above.Clear();
            for (var ancestor = terminal.Parent; ancestor is not null; ancestor = ancestor.Parent)
            {
                if (edited.Contains(ancestor) && !locked.Contains(ancestor))
                {
                    above.Add(ancestor);
                }
            }

            if (above.Count > 0 && locks.Any(l => FieldLock.Covers(l.Action, l.Fields, terminal.FullName)))
            {
                locked.UnionWith(above);
            }
        }

        return locked;
    }

    /// <summary>"signature 'name'", else "the certification signature" or "an unnamed signature".</summary>
    private static string Describe(SignatureRef signature, ProtectionInfo protection) =>
        signature.FieldName is { } name ? $"signature '{name}'"
        : ReferenceEquals(signature, protection.Certification?.Signature) ? "the certification signature"
        : "an unnamed signature";

    private static string Capitalized(string text) => string.Concat(char.ToUpperInvariant(text[0]).ToString(), text.AsSpan(1));
}
