using Charta.Cos;
using Charta.Reading;

namespace Charta.PDFFiller.Model;

/// <summary>
/// The terminal fields of a document, found by walking /AcroForm /Fields (ISO 32000-2 §12.7.4). The walk is iterative
/// and visits every dictionary once; a repeat visit is skipped and reported. The hierarchy comes from /Kids only: a dot
/// in a partial name never splits it. Names are bounded so that a small hostile file cannot cost unbounded memory: a
/// partial name over <see cref="MaxPartialNameLength"/> skips its field and subtree, a full name over
/// <see cref="MaxFullNameLength"/> skips its field (and subtree), and the walk stops once the full names built so far
/// reach <see cref="MaxTotalNameLength"/> characters; each is reported as <see cref="FormDiagnosticCode.ObjectSkipped"/>.
/// </summary>
internal sealed class FieldTree
{
    /// <summary>The deepest /Kids nesting that is walked; anything below is skipped (a hostile chain must not cost memory or time).</summary>
    internal const int MaxDepth = 256;

    /// <summary>The longest decoded partial name (/T) accepted, in UTF-16 code units.</summary>
    internal const int MaxPartialNameLength = 32_768;

    /// <summary>The longest fully qualified name accepted, in UTF-16 code units.</summary>
    internal const int MaxFullNameLength = 65_536;

    /// <summary>
    /// The most characters the full names of one document may take together (each named node builds its own); past it
    /// the walk stops. Many fields with names just under the caps would otherwise still cost gigabytes.
    /// </summary>
    internal const long MaxTotalNameLength = 16L * 1024 * 1024;

    /// <summary>The longest field name a diagnostic quotes; a longer one is cut and ends with "...".</summary>
    private const int MaxQuotedNameLength = 200;

    private static readonly CosName AcroFormKey = CosName.Get("AcroForm");
    private static readonly CosName XfaKey = CosName.Get("XFA");
    private static readonly CosName NeedsRenderingKey = CosName.Get("NeedsRendering");
    private static readonly CosName FieldsKey = CosName.Get("Fields");
    private static readonly CosName AnnotsKey = CosName.Get("Annots");

    private FieldTree(CosDictionary? acroForm, List<FieldNode> terminals, List<FieldNode> signatureNodes, List<FormDiagnostic> diagnostics, bool xfaOnly, bool isIncomplete)
    {
        IsIncomplete = isIncomplete;
        AcroForm = acroForm;
        Terminals = terminals;
        SignatureNodes = signatureNodes;
        Diagnostics = diagnostics;
        IsXfaOnly = xfaOnly;
    }

    /// <summary>The AcroForm dictionary, or null when the document has none.</summary>
    internal CosDictionary? AcroForm { get; }

    /// <summary>The terminal fields with a known kind, in document order. Empty for an XFA-only form.</summary>
    internal IReadOnlyList<FieldNode> Terminals { get; }

    /// <summary>
    /// The terminal signature fields (§12.7.5.5) the walk found, in document order. Unlike <see cref="Terminals"/> they
    /// are kept for an XFA-only form, whose signatures still protect it (<see cref="Saving.ProtectionInfo"/>).
    /// </summary>
    internal IReadOnlyList<FieldNode> SignatureNodes { get; }

    /// <summary>What was found while walking: skipped nodes and the XFA-only notice.</summary>
    internal IReadOnlyList<FormDiagnostic> Diagnostics { get; }

    /// <summary>
    /// True when the walk left part of the tree unread, so a field (a signature among them) may not be listed: an entry
    /// of /Fields or /Kids that is not a dictionary, a /Fields or /Kids that is not an array, a subtree below
    /// <see cref="MaxDepth"/>, a name over the caps, or the total name budget. The other skips do not set it: a repeat
    /// or cycle (the repeated subtree was already walked), and those that read past the node (a /T that is not a text
    /// string, a missing or unknown /FT, ignored widget kids or an ignored own widget).
    /// </summary>
    internal bool IsIncomplete { get; }

    /// <summary>True for a form that exists only as XFA: /XFA present and /NeedsRendering true or no fields at all.</summary>
    internal bool IsXfaOnly { get; }

    /// <summary>Walks the document's field tree.</summary>
    internal static FieldTree Build(PdfDocumentReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var diagnostics = new List<FormDiagnostic>();
        var acroForm = reader.Resolve(reader.Catalog.Get(AcroFormKey) ?? CosNull.Instance) as CosDictionary;
        if (acroForm is null)
        {
            return new FieldTree(null, [], [], diagnostics, false, false);
        }

        var isXfa = acroForm.ContainsKey(XfaKey);
        var fieldsValue = reader.Resolve(acroForm.Get(FieldsKey) ?? CosNull.Instance);
        var roots = fieldsValue as CosArray;
        var incomplete = false;
        if (roots is null && fieldsValue is not CosNull)
        {
            incomplete = true;
            diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, null, "The AcroForm /Fields entry is not an array; no fields were read."));
        }

        var terminals = new List<FieldNode>();
        var signatureNodes = new List<FieldNode>();
        var anyField = false;

        var pageOfWidget = new Lazy<Dictionary<CosReference, PdfPageInfo>>(() => MapAnnotsToPages(reader));
        var pageByReference = new Lazy<Dictionary<CosReference, PdfPageInfo>>(() => MapPages(reader));
        var nameBudget = MaxTotalNameLength;
        var visited = new HashSet<CosDictionary>(ReferenceEqualityComparer.Instance);

        // Depth-first in document order: the kids are pushed reversed so the first kid is visited next.
        var stack = new Stack<(CosValue Item, FieldNode? Parent)>();
        if (roots is not null)
        {
            for (var i = roots.Items.Count - 1; i >= 0; i--)
            {
                stack.Push((roots.Items[i], null));
            }
        }

        while (stack.Count > 0)
        {
            var (item, parent) = stack.Pop();
            if (reader.Resolve(item) is not CosDictionary dict)
            {
                incomplete = true;
                diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, NameOrNull(parent), "A field entry is not a dictionary and was skipped."));
                continue;
            }

            // Checked before anything is allocated for the repeat.
            // A repeat (also a cycle) is not a gap: the dictionary and its subtree were already walked.
            if (!visited.Add(dict))
            {
                diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, NameOrNull(parent), "A field is reachable more than once (a cycle or a repeated entry); the repeat was skipped."));
                continue;
            }

            if (parent is not null && parent.Depth >= MaxDepth)
            {
                incomplete = true;
                diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, NameOrNull(parent), $"The field tree is nested too deep (more than {MaxDepth} levels); the subtree was skipped."));
                continue;
            }

            var node = new FieldNode(reader, acroForm, item as CosReference, dict, parent);
            if (reader.Resolve(dict.Get(FieldKeys.T) ?? CosNull.Instance) is not (CosString or CosName or CosNull))
            {
                diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, NameOrNull(parent), "A field's /T is not a text string; the field is treated as nameless."));
            }

            if (node.PartialName.Length > MaxPartialNameLength)
            {
                incomplete = true;
                diagnostics.Add(new FormDiagnostic(
                    FormDiagnosticCode.ObjectSkipped,
                    Quoted(NameOrNull(parent)),
                    $"A field's partial name (/T) is longer than {MaxPartialNameLength} characters; the field and its subtree were skipped."));
                continue;
            }

            // Every descendant's full name contains this one, so a name over the cap skips the whole subtree.
            var fullNameLength = node.FullNameLength;
            if (fullNameLength > MaxFullNameLength)
            {
                incomplete = true;
                diagnostics.Add(new FormDiagnostic(
                    FormDiagnosticCode.ObjectSkipped,
                    Quoted(NameOrNull(parent)),
                    $"A field's full name is longer than {MaxFullNameLength} characters; the field and its subtree were skipped."));
                continue;
            }

            if (node.PartialName.Length > 0)
            {
                // A named node builds a full name of its own; a nameless one shares its parent's string.
                nameBudget -= fullNameLength;
                if (nameBudget < 0)
                {
                    incomplete = true;
                    diagnostics.Add(new FormDiagnostic(
                        FormDiagnosticCode.ObjectSkipped,
                        Quoted(NameOrNull(parent)),
                        $"The fields' full names together exceed the budget of {MaxTotalNameLength} characters; the rest of the field tree was skipped."));
                    stack.Clear();
                    break;
                }
            }

            anyField = true;
            var kids = FieldKids(reader, node, diagnostics, out var widgetKids, ref incomplete);
            if (kids.Count > 0)
            {
                // A node with field kids is non-terminal (§12.7.4.1): widget kids and its own widget dictionary do not count.
                if (widgetKids.Count > 0)
                {
                    diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, NameOrNull(node), "A field has both field kids and widget kids; the widget kids were ignored."));
                }

                if (IsMergedWidget(reader, dict))
                {
                    diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, NameOrNull(node), "A field with field kids is also a widget; its own widget was ignored."));
                }

                for (var i = kids.Count - 1; i >= 0; i--)
                {
                    stack.Push((kids[i], node));
                }

                continue;
            }

            if (node.Kind is null)
            {
                diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, NameOrNull(node), "A field has a missing or unknown /FT and was skipped."));
                continue;
            }

            node.Widgets = BuildWidgets(reader, node, widgetKids, pageOfWidget, pageByReference);
            terminals.Add(node);
            if (node.Kind == FormFieldKind.Signature)
            {
                signatureNodes.Add(node);
            }
        }

        var xfaOnly = isXfa && (!anyField || IsTrue(reader, reader.Catalog.Get(NeedsRenderingKey)) || IsTrue(reader, acroForm.Get(NeedsRenderingKey)));
        if (xfaOnly)
        {
            // The signature fields stay in SignatureNodes: what protects the document does not depend on listing them.
            terminals.Clear();
            diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.XfaOnlyFormUnsupported, null, "The form exists only as XFA, which is not supported; no fields are listed."));
        }

        return new FieldTree(acroForm, terminals, signatureNodes, diagnostics, xfaOnly, incomplete);
    }

    private static string? NameOrNull(FieldNode? node) => node is null || node.FullName.Length == 0 ? null : node.FullName;

    /// <summary>The name as a diagnostic quotes it: cut to <see cref="MaxQuotedNameLength"/> characters and "...".</summary>
    private static string? Quoted(string? name) =>
        name is null || name.Length <= MaxQuotedNameLength ? name : string.Concat(name.AsSpan(0, MaxQuotedNameLength), "...");

    private static bool IsTrue(PdfDocumentReader reader, CosValue? value) =>
        value is not null && reader.Resolve(value) is CosBoolean { Value: true };

    /// <summary>
    /// The /Kids that are fields (a kid with /T, or a nameless intermediate node with /Kids of its own); the other kids
    /// are the widgets of the node (§12.7.4.1: a kid without /T is a widget of its parent). A /Kids that is not an array,
    /// and kids that are not dictionaries, are reported, and set <paramref name="incomplete"/>.
    /// </summary>
    private static List<CosValue> FieldKids(PdfDocumentReader reader, FieldNode node, List<FormDiagnostic> diagnostics, out List<CosValue> widgetKids, ref bool incomplete)
    {
        var fields = new List<CosValue>();
        widgetKids = [];
        var kidsValue = reader.Resolve(node.Dict.Get(FieldKeys.Kids) ?? CosNull.Instance);
        if (kidsValue is not CosArray kids)
        {
            if (kidsValue is not CosNull)
            {
                incomplete = true;
                diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, NameOrNull(node), "A field's /Kids is not an array and was ignored."));
            }

            return fields;
        }

        var invalid = 0;
        foreach (var kid in kids.Items)
        {
            if (reader.Resolve(kid) is not CosDictionary kidDict)
            {
                invalid++;
                continue;
            }

            if (kidDict.ContainsKey(FieldKeys.T) || kidDict.ContainsKey(FieldKeys.Kids))
            {
                fields.Add(kid);
            }
            else
            {
                widgetKids.Add(kid);
            }
        }

        if (invalid > 0)
        {
            incomplete = true;
            diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.ObjectSkipped, NameOrNull(node), $"{invalid} /Kids entries of a field are not dictionaries and were skipped."));
        }

        return fields;
    }

    private static bool IsMergedWidget(PdfDocumentReader reader, CosDictionary dict) =>
        dict.ContainsKey(FieldKeys.Rect)
        || (reader.Resolve(dict.Get(FieldKeys.Subtype) ?? CosNull.Instance) is CosName subtype && subtype.Equals(FieldKeys.Widget));

    private static List<WidgetInfo> BuildWidgets(
        PdfDocumentReader reader,
        FieldNode node,
        List<CosValue> widgetKids,
        Lazy<Dictionary<CosReference, PdfPageInfo>> pageOfWidget,
        Lazy<Dictionary<CosReference, PdfPageInfo>> pageByReference)
    {
        var widgets = new List<WidgetInfo>();

        // A merged field and widget dictionary is both (§12.7.4.1).
        if (IsMergedWidget(reader, node.Dict))
        {
            widgets.Add(MakeWidget(reader, node.Ref, node.Dict, pageOfWidget, pageByReference));
        }

        foreach (var kid in widgetKids)
        {
            widgets.Add(MakeWidget(reader, kid as CosReference, (CosDictionary)reader.Resolve(kid), pageOfWidget, pageByReference));
        }

        return widgets;
    }

    private static WidgetInfo MakeWidget(
        PdfDocumentReader reader,
        CosReference? reference,
        CosDictionary dict,
        Lazy<Dictionary<CosReference, PdfPageInfo>> pageOfWidget,
        Lazy<Dictionary<CosReference, PdfPageInfo>> pageByReference)
    {
        // /P is optional and often wrong: page membership by /Annots wins, /P is the fallback.
        PdfPageInfo? page = null;
        if (reference is not null && pageOfWidget.Value.TryGetValue(reference, out var owner))
        {
            page = owner;
        }
        else if (dict.Get(FieldKeys.P) is CosReference pageRef)
        {
            page = pageByReference.Value.GetValueOrDefault(pageRef);
        }

        return new WidgetInfo(reference, dict, page, NormalisedRect(reader, dict));
    }

    private static double[] NormalisedRect(PdfDocumentReader reader, CosDictionary dict)
    {
        if (reader.Resolve(dict.Get(FieldKeys.Rect) ?? CosNull.Instance) is not CosArray { Count: >= 4 } array)
        {
            return [0, 0, 0, 0];
        }

        var n = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (CosValues.AsNumber(reader.Resolve(array.Items[i])) is not { } value)
            {
                return [0, 0, 0, 0];
            }

            n[i] = value;
        }

        return [Math.Min(n[0], n[2]), Math.Min(n[1], n[3]), Math.Max(n[0], n[2]), Math.Max(n[1], n[3])];
    }

    /// <summary>Each page by its reference (the first page wins for a reference listed twice).</summary>
    private static Dictionary<CosReference, PdfPageInfo> MapPages(PdfDocumentReader reader)
    {
        var map = new Dictionary<CosReference, PdfPageInfo>();
        foreach (var page in reader.Pages)
        {
            map.TryAdd(page.Reference, page);
        }

        return map;
    }

    /// <summary>
    /// The entries of every page's /Annots array (ISO 32000-2 §12.5.2), page by page, unresolved; a page whose /Annots is
    /// missing or not an array has none. An array that several pages share is listed once, for the first of them (a
    /// hostile file must not cost pages times entries).
    /// </summary>
    internal static IEnumerable<CosValue> PageAnnots(PdfDocumentReader reader) =>
        PageAnnotsWithPage(reader).Select(entry => entry.Item);

    private static IEnumerable<(PdfPageInfo Page, CosValue Item)> PageAnnotsWithPage(PdfDocumentReader reader)
    {
        var seen = new HashSet<CosArray>(ReferenceEqualityComparer.Instance);
        foreach (var page in reader.Pages)
        {
            if (reader.Resolve(page.Dictionary.Get(AnnotsKey) ?? CosNull.Instance) is not CosArray annots || !seen.Add(annots))
            {
                continue;
            }

            foreach (var item in annots.Items)
            {
                yield return (page, item);
            }
        }
    }

    private static Dictionary<CosReference, PdfPageInfo> MapAnnotsToPages(PdfDocumentReader reader)
    {
        var map = new Dictionary<CosReference, PdfPageInfo>();
        foreach (var (page, item) in PageAnnotsWithPage(reader))
        {
            if (item is CosReference reference)
            {
                map.TryAdd(reference, page);
            }
        }

        return map;
    }
}
