using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.PDFFiller.Appearance;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Saving;

/// <summary>
/// Flattening: the normal appearance of every visible widget of the flattened fields is drawn into its page
/// as a form XObject, placed by the algorithm of ISO 32000-2 §12.5.5, and the widgets and fields are removed. Everything
/// is a save-scoped edit (<see cref="SaveOverrides"/>): each page that draws is written as a copy with a new /Contents
/// and its own /Resources, and each /Annots array that lists a flattened widget is written filtered, so the session's
/// graph is never changed; the new content streams are added
/// objects, reachable only through those copies (flattening is always a full rewrite, which writes reachable objects
/// only). The field tree is pruned by <see cref="FieldTreePruner"/> and the structure tree of a tagged document cleaned
/// by <see cref="StructureTreeCleaner"/>.
/// <list type="bullet">
///   <item>The appearance is /AP /N, or for a state dictionary its /AS entry; an appearance the save generated for the
///     field (<see cref="AppearancePass.FlattenedAppearances"/>) takes the place of the widget's own.</item>
///   <item>A widget whose annotation flags (§12.5.3) say Hidden or NoView is removed without being drawn. One without
///     Print is drawn: it was visible on screen.</item>
///   <item>A widget is drawn only on a page whose /Annots lists it (a viewer shows no other). An /Annots array that several
///     pages share is filtered once and written once in its own place, and its widgets are drawn on the first of those
///     pages only (as <see cref="FieldTree"/> reads it), so a hostile file cannot cost pages times entries.</item>
///   <item>The page content becomes <c>[q, the original contents…, Q and the drawings]</c>: the original content cannot
///     leave a changed graphics state for the drawings, each drawn as <c>q a b c d e f cm /CFlatN Do Q</c>. The
///     /XObject names skip those the page's resources already have.</item>
///   <item>A widget with optional content (/OC, §8.11.3.3) is drawn inside <c>/OC /CFlatOCN BDC … EMC</c>, the name mapped
///     to its group or membership dictionary in the page's /Properties, so the drawing shows exactly when the widget
///     did.</item>
///   <item>An appearance stream that several widgets share is converted to a form XObject once per save, however many
///     widgets draw it.</item>
/// </list>
/// The NoRotate and NoZoom flags are not honoured: the drawing is page content and turns and scales with the page.
/// </summary>
internal static partial class Flattener
{
    /// <summary>Annotation flag Hidden (bit 2, ISO 32000-2 Table 167).</summary>
    private const int HiddenFlag = 1 << 1;

    /// <summary>Annotation flag NoView (bit 6).</summary>
    private const int NoViewFlag = 1 << 5;

    /// <summary>The longest field name an exception message quotes.</summary>
    private const int MaxQuotedNameLength = 200;

    private const string NamePrefix = "CFlat";

    private static readonly CosName F = CosName.Get("F");
    private static readonly CosName BBox = CosName.Get("BBox");
    private static readonly CosName Matrix = CosName.Get("Matrix");
    private static readonly CosName Form = CosName.Get("Form");
    private static readonly CosName DecodeParms = CosName.Get("DecodeParms");
    private static readonly CosName OC = CosName.Get("OC");
    private static readonly CosName Properties = CosName.Get("Properties");
    private static readonly CosName DR = CosName.Get("DR");

    /// <summary>
    /// The terminal fields the save's <see cref="PdfFormSaveOptions.Flatten"/> scope flattens, in tree order.
    /// <see cref="FlattenScope.All"/> is every field. A <see cref="FlattenScope.Fields"/> name is compared as a whole with
    /// the full names of the fields and their ancestors (never split at its dots); a field is flattened
    /// when its own full name is listed, or, unless it is a signature field, an ancestor's is. Throws
    /// <see cref="ArgumentException"/> (parameter <c>options</c>) for a scope without names, a null name, a name no field
    /// or ancestor has, and a name that flattens nothing (an ancestor of signature fields only).
    /// </summary>
    internal static IReadOnlyList<FieldNode> Select(FieldTree tree, PdfFormSaveOptions options)
    {
        var scope = options.Flatten;
        if (scope.IsNone)
        {
            return [];
        }

        if (scope.IsAll)
        {
            return [.. tree.Terminals];
        }

        if (scope.FieldNames.Count == 0)
        {
            throw new ArgumentException("FlattenScope.Fields needs at least one field name.", nameof(options));
        }

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in scope.FieldNames)
        {
            if (name is null)
            {
                throw new ArgumentException("A field name given to FlattenScope.Fields is null.", nameof(options));
            }

            wanted.Add(name);
        }

        var matched = new HashSet<string>(StringComparer.Ordinal);
        var selecting = new HashSet<string>(StringComparer.Ordinal);
        var selected = new List<FieldNode>();
        foreach (var node in tree.Terminals)
        {
            var select = false;
            if (wanted.Contains(node.FullName))
            {
                matched.Add(node.FullName);
                selecting.Add(node.FullName);
                select = true;
            }

            for (var parent = node.Parent; parent is not null; parent = parent.Parent)
            {
                if (wanted.Contains(parent.FullName))
                {
                    matched.Add(parent.FullName);

                    // A signature field is flattened only by its own name (or by All).
                    if (node.Kind != FormFieldKind.Signature)
                    {
                        selecting.Add(parent.FullName);
                        select = true;
                    }
                }
            }

            if (select)
            {
                selected.Add(node);
            }
        }

        if (wanted.FirstOrDefault(name => !matched.Contains(name)) is { } unknown)
        {
            throw new ArgumentException($"FlattenScope.Fields names '{Quoted(unknown)}', but the form has no field with that full name.", nameof(options));
        }

        if (wanted.FirstOrDefault(name => !selecting.Contains(name)) is { } idle)
        {
            throw new ArgumentException(
                $"FlattenScope.Fields names '{Quoted(idle)}', whose descendants are all signature fields; a signature field is flattened only by its own full name or by FlattenScope.All.",
                nameof(options));
        }

        return selected;
    }

    /// <summary>
    /// Flattens <paramref name="fields"/> into <paramref name="overrides"/> (see the class summary), with
    /// <paramref name="generated"/> the appearances the save made for them, and adds what it finds to
    /// <paramref name="diagnostics"/>: a signed signature field that is flattened, and a widget whose appearance cannot
    /// be drawn. Returns true when the output has no /AcroForm left (every field was removed).
    /// </summary>
    internal static bool Apply(
        PdfForm form,
        IReadOnlyList<FieldNode> fields,
        IReadOnlyDictionary<CosDictionary, CosValue> generated,
        SaveOverrides overrides,
        List<FormDiagnostic> diagnostics)
    {
        if (fields.Count == 0)
        {
            return false;
        }

        var widgets = new Dictionary<CosDictionary, (FieldNode Node, WidgetInfo Widget)>(ReferenceEqualityComparer.Instance);
        foreach (var node in fields)
        {
            foreach (var widget in node.Widgets)
            {
                widgets.TryAdd(widget.Dict, (node, widget));
            }

            // A signature the protection lists was reported once, by the forced full rewrite (SaveModeSelector), with
            // its flattening; only one it does not list is reported here.
            if (node.Kind == FormFieldKind.Signature && node.V is CosDictionary value
                && !form.Protection.Signatures.Any(s => ReferenceEquals(s.SigValue, value)))
            {
                diagnostics.Add(new FormDiagnostic(
                    FormDiagnosticCode.SignatureInvalidated,
                    node.FullName,
                    "The signed signature field was flattened: its appearance is drawn into the page, and the field and its signature are no longer part of the form."));
            }
        }

        DrawPages(form, widgets, generated, overrides, diagnostics);
        var acroFormRemoved = FieldTreePruner.Prune(form.Reader, form.Tree, fields, overrides);
        StructureTreeCleaner.Clean(form.Reader, widgets.Keys, overrides, diagnostics);
        return acroFormRemoved;
    }

    /// <summary>
    /// The matrix that §12.5.5 concatenates (before the form's own /Matrix, which <c>Do</c> applies) to paint an
    /// appearance onto <paramref name="rect"/>: the /BBox corners transformed by /Matrix, their bounding box, and the
    /// translation and scale that map its lower-left and upper-right corners onto the rectangle's. Null when the /BBox is
    /// missing or malformed, or either box has no area.
    /// </summary>
    internal static double[]? Placement(PdfDocumentReader reader, CosDictionary appearance, double[] rect)
    {
        if (Numbers(reader, appearance.Get(BBox), 4) is not { } box)
        {
            return null;
        }

        var m = Numbers(reader, appearance.Get(Matrix), 6) ?? [1, 0, 0, 1, 0, 0];
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var (x, y) in new[] { (box[0], box[1]), (box[2], box[1]), (box[0], box[3]), (box[2], box[3]) })
        {
            var tx = (m[0] * x) + (m[2] * y) + m[4];
            var ty = (m[1] * x) + (m[3] * y) + m[5];
            minX = Math.Min(minX, tx);
            minY = Math.Min(minY, ty);
            maxX = Math.Max(maxX, tx);
            maxY = Math.Max(maxY, ty);
        }

        double width = maxX - minX, height = maxY - minY;
        double rectWidth = rect[2] - rect[0], rectHeight = rect[3] - rect[1];
        if (!(width > 0 && height > 0 && rectWidth > 0 && rectHeight > 0) || !double.IsFinite(width) || !double.IsFinite(height))
        {
            return null;
        }

        var sx = rectWidth / width;
        var sy = rectHeight / height;
        double[] placement = [sx, 0, 0, sy, rect[0] - (minX * sx), rect[1] - (minY * sy)];
        return placement.All(double.IsFinite) ? placement : null;
    }

    /// <summary>
    /// Removes the flattened widgets from every page's /Annots and draws the visible ones (see the class summary). Each
    /// distinct /Annots array is filtered once: an indirect one is written once in its own place (every page that refers
    /// to it keeps doing so), a direct one belongs to its page and goes into that page's copy.
    /// </summary>
    private static void DrawPages(
        PdfForm form,
        Dictionary<CosDictionary, (FieldNode Node, WidgetInfo Widget)> widgets,
        IReadOnlyDictionary<CosDictionary, CosValue> generated,
        SaveOverrides overrides,
        List<FormDiagnostic> diagnostics)
    {
        var reader = form.Reader;

        // The filtered array of each /Annots array met so far; null when it lists no flattened widget.
        var filtered = new Dictionary<CosArray, CosArray?>(ReferenceEqualityComparer.Instance);
        var formFonts = reader.Resolve(form.Tree.AcroForm?.Get(DR) ?? CosNull.Instance) is CosDictionary dr
            ? reader.Resolve(dr.Get(CosNames.Font) ?? CosNull.Instance) as CosDictionary
            : null;

        // The form XObject of each appearance stream converted so far (null: it cannot be drawn), shared by every page.
        var converted = new Dictionary<CosStream, CosReference?>(ReferenceEqualityComparer.Instance);

        // A snapshot: adding the content streams makes the reader rebuild its page list.
        foreach (var page in reader.Pages.ToList())
        {
            var annotsRaw = page.Dictionary.Get(CosNames.Annots);
            if (annotsRaw is null || reader.Resolve(annotsRaw) is not CosArray annots)
            {
                continue;
            }

            var toDraw = new List<(FieldNode Node, WidgetInfo Widget)>();
            if (!filtered.TryGetValue(annots, out var kept))
            {
                // The first page that lists the array draws its widgets; the others only refer to the filtered array.
                kept = Filter(reader, annots, widgets, toDraw);
                filtered[annots] = kept;
                if (kept is not null && annotsRaw is CosReference annotsReference)
                {
                    overrides.Set(annotsReference, kept);
                }
            }

            if (kept is null || (annotsRaw is CosReference && toDraw.Count == 0))
            {
                continue;
            }

            var copy = SaveOverrides.Copy(page.Dictionary);
            if (annotsRaw is not CosReference)
            {
                if (kept.Count == 0)
                {
                    copy.Remove(CosNames.Annots);
                }
                else
                {
                    copy[CosNames.Annots] = kept;
                }
            }

            Draw(form, page, copy, toDraw, generated, formFonts, converted, diagnostics);
            overrides.Set(page.Reference, copy);
        }
    }

    /// <summary>
    /// The /Annots array without the flattened widgets, or null when it lists none; the visible ones are added to
    /// <paramref name="toDraw"/>, each once.
    /// </summary>
    private static CosArray? Filter(
        PdfDocumentReader reader,
        CosArray annots,
        Dictionary<CosDictionary, (FieldNode Node, WidgetInfo Widget)> widgets,
        List<(FieldNode Node, WidgetInfo Widget)> toDraw)
    {
        var kept = new CosArray();
        var seen = new HashSet<CosDictionary>(ReferenceEqualityComparer.Instance);
        var removed = false;
        foreach (var item in annots.Items)
        {
            if (reader.Resolve(item) is CosDictionary dict && widgets.TryGetValue(dict, out var entry))
            {
                removed = true;
                if (seen.Add(dict) && IsVisible(reader, dict))
                {
                    toDraw.Add(entry);
                }

                continue;
            }

            kept.Add(item);
        }

        return removed ? kept : null;
    }

    /// <summary>
    /// Draws <paramref name="toDraw"/> on the page copy <paramref name="copy"/>: a per-page copy of the page's (possibly
    /// inherited or shared) /Resources with the new /XObject (and /Properties) entries, and the new /Contents. Each
    /// appearance stream goes through <paramref name="converted"/>, so a stream that many widgets share is decoded,
    /// scanned and wrapped once; <paramref name="formFonts"/> is /AcroForm /DR /Font.
    /// </summary>
    private static void Draw(
        PdfForm form,
        PdfPageInfo page,
        CosDictionary copy,
        List<(FieldNode Node, WidgetInfo Widget)> toDraw,
        IReadOnlyDictionary<CosDictionary, CosValue> generated,
        CosDictionary? formFonts,
        Dictionary<CosStream, CosReference?> converted,
        List<FormDiagnostic> diagnostics)
    {
        var reader = form.Reader;
        var objects = form.FontCache.Objects;
        var resources = SaveOverrides.Copy(page.Resources);
        var xobjects = reader.Resolve(resources.Get(CosNames.XObject) ?? CosNull.Instance) is CosDictionary existing
            ? SaveOverrides.Copy(existing)
            : new CosDictionary();
        CosDictionary? properties = null;
        var groups = new Dictionary<CosDictionary, CosName>(ReferenceEqualityComparer.Instance);
        var paint = new StringBuilder("Q\n");
        var next = 1;
        var nextGroup = 1;
        var drawn = 0;
        foreach (var (node, widget) in toDraw)
        {
            if (NormalAppearance(reader, generated, widget) is not { } appearance)
            {
                // Nothing to draw. A field without a value loses nothing; one with a value is reported.
                if (node.V is not null)
                {
                    diagnostics.Add(new FormDiagnostic(
                        FormDiagnosticCode.AppearanceSkipped,
                        node.FullName,
                        "A widget of the flattened field has no normal appearance to draw (its /Rect has no area, or it has no /AP); the widget was removed, so the field's value is not present in the flattened output."));
                }

                continue;
            }

            var (reference, stream) = appearance;
            var placement = Placement(reader, stream.Dictionary, widget.Rect);
            CosReference? xobject = null;
            if (placement is not null && !converted.TryGetValue(stream, out xobject))
            {
                xobject = AsFormXObject(reader, objects, reference, stream, formFonts);
                converted[stream] = xobject;
            }

            if (placement is null || xobject is null)
            {
                diagnostics.Add(new FormDiagnostic(
                    FormDiagnosticCode.AppearanceSkipped,
                    node.FullName,
                    "A widget of the flattened field has a normal appearance that cannot be drawn (its /BBox or /Rect has no area, or its stream cannot be read); the widget was removed without being drawn, so the field's value is not present in the flattened output."));
                continue;
            }

            CosName name;
            do
            {
                name = CosName.FromString(NamePrefix + (next++).ToString(CultureInfo.InvariantCulture));
            }
            while (xobjects.ContainsKey(name));

            xobjects[name] = xobject;

            // Optional content: the drawing is marked content of the widget's group (§8.11.3.2), named in /Properties.
            CosName? group = null;
            if (widget.Dict.Get(OC) is { } ocRaw && reader.Resolve(ocRaw) is CosDictionary ocDict)
            {
                properties ??= reader.Resolve(resources.Get(Properties) ?? CosNull.Instance) is CosDictionary existingProperties
                    ? SaveOverrides.Copy(existingProperties)
                    : new CosDictionary();
                if (!groups.TryGetValue(ocDict, out var known))
                {
                    do
                    {
                        known = CosName.FromString(NamePrefix + "OC" + (nextGroup++).ToString(CultureInfo.InvariantCulture));
                    }
                    while (properties.ContainsKey(known));

                    properties[known] = ocRaw;
                    groups[ocDict] = known;
                }

                group = known;
                paint.Append("/OC ").Append(DaParser.NameToken(known)).Append(" BDC\n");
            }

            paint.Append("q ").Append(string.Join(' ', placement.Select(CosReal.Format))).Append(" cm ")
                .Append(DaParser.NameToken(name)).Append(" Do Q\n");
            if (group is not null)
            {
                paint.Append("EMC\n");
            }

            drawn++;
        }

        if (drawn == 0)
        {
            return;
        }

        resources[CosNames.XObject] = xobjects;
        if (properties is not null)
        {
            resources[Properties] = properties;
        }

        copy[CosNames.Resources] = resources;
        var contents = new CosArray(objects.Add(reader, new CosStream(Encoding.ASCII.GetBytes("q\n"))));
        var original = page.Dictionary.Get(CosNames.Contents);
        switch (original is null ? null : reader.Resolve(original))
        {
            case CosArray array:
                foreach (var item in array.Items)
                {
                    contents.Add(item);
                }

                break;
            case CosStream:
                contents.Add(original!);
                break;
        }

        contents.Add(objects.Add(reader, new CosStream(Encoding.ASCII.GetBytes(paint.ToString()))));
        copy[CosNames.Contents] = contents;
    }

    /// <summary>
    /// The widget's normal appearance stream and its reference: the one the save generated, else /AP /N; for a state
    /// dictionary the entry of the widget's /AS. Null when there is none.
    /// </summary>
    private static (CosReference Reference, CosStream Stream)? NormalAppearance(
        PdfDocumentReader reader,
        IReadOnlyDictionary<CosDictionary, CosValue> generated,
        WidgetInfo widget)
    {
        var normal = generated.TryGetValue(widget.Dict, out var made)
            ? made
            : reader.Resolve(widget.Dict.Get(FieldKeys.AP) ?? CosNull.Instance) is CosDictionary ap ? ap.Get(FieldKeys.N) : null;
        var raw = normal is null ? null : reader.Resolve(normal) switch
        {
            CosStream => normal,
            CosDictionary states => reader.Resolve(widget.Dict.Get(FieldKeys.AS) ?? CosNull.Instance) is CosName state ? states.Get(state) : null,
            _ => null,
        };

        return raw is CosReference reference && reader.Resolve(reference) is CosStream stream ? (reference, stream) : null;
    }

    /// <summary>
    /// The appearance as a form XObject (§8.10) that <c>Do</c> paints, with the fonts its text needs: the stream itself
    /// when its /Subtype is /Form and its own /Resources /Font has every font its content selects (<c>Tf</c>). Otherwise
    /// a new form XObject with its decoded content, /BBox, /Matrix and /Resources, its /Subtype set to /Form (viewers draw
    /// a widget appearance without it, but <c>Do</c> does not), and the fonts it selects but lacks taken from
    /// /AcroForm /DR /Font (<paramref name="formFonts"/>): a viewer falls back on /DR for a widget, page content cannot,
    /// and /DR may leave with /AcroForm. Null when its content cannot be decoded and a new one is needed.
    /// </summary>
    private static CosReference? AsFormXObject(PdfDocumentReader reader, GeneratedObjects objects, CosReference reference, CosStream stream, CosDictionary? formFonts)
    {
        var isForm = reader.Resolve(stream.Dictionary.Get(CosNames.Subtype) ?? CosNull.Instance) is CosName subtype && subtype.Equals(Form);
        byte[]? content = null;
        if (!isForm || formFonts is { Count: > 0 })
        {
            try
            {
                content = reader.DecodeStream(stream);
            }
            catch (PdfFormatException)
            {
                // Unreadable content: a form XObject is still painted as it is (a viewer meets the same error).
            }
        }

        var resources = reader.Resolve(stream.Dictionary.Get(CosNames.Resources) ?? CosNull.Instance) as CosDictionary;
        var ownFonts = reader.Resolve(resources?.Get(CosNames.Font) ?? CosNull.Instance) as CosDictionary;
        var missing = content is null || formFonts is null ? [] : MissingFonts(content, ownFonts, formFonts);
        if (isForm && missing.Count == 0)
        {
            return reference;
        }

        if (content is null)
        {
            return null;
        }

        var wrapper = new CosStream(content);
        foreach (var (key, value) in stream.Dictionary.Entries)
        {
            if (!key.Equals(CosNames.Filter) && !key.Equals(DecodeParms) && !key.Equals(CosNames.Length))
            {
                wrapper.Dictionary[key] = value;
            }
        }

        wrapper.Dictionary[CosNames.Type] = CosNames.XObject;
        wrapper.Dictionary[CosNames.Subtype] = Form;
        if (missing.Count > 0)
        {
            var fonts = ownFonts is null ? new CosDictionary() : SaveOverrides.Copy(ownFonts);
            foreach (var (name, font) in missing)
            {
                fonts[name] = font;
            }

            var merged = resources is null ? new CosDictionary() : SaveOverrides.Copy(resources);
            merged[CosNames.Font] = fonts;
            wrapper.Dictionary[CosNames.Resources] = merged;
        }

        return objects.Add(reader, wrapper);
    }

    /// <summary>
    /// The fonts the content selects with <c>Tf</c> that <paramref name="ownFonts"/> lacks and /DR has, in order of first
    /// use. A name's <c>#XX</c> escapes (§7.3.5) are decoded.
    /// </summary>
    private static List<(CosName Name, CosValue Font)> MissingFonts(byte[] content, CosDictionary? ownFonts, CosDictionary formFonts)
    {
        var missing = new List<(CosName, CosValue)>();
        var seen = new HashSet<CosName>();
        foreach (System.Text.RegularExpressions.Match match in FontSelection().Matches(Encoding.Latin1.GetString(content)))
        {
            var name = DecodeName(match.Groups[1].Value);
            if (seen.Add(name) && ownFonts?.ContainsKey(name) != true && formFonts.Get(name) is { } font)
            {
                missing.Add((name, font));
            }
        }

        return missing;
    }

    /// <summary>A name token's text (Latin-1, without the slash) with its <c>#XX</c> escapes decoded (§7.3.5).</summary>
    private static CosName DecodeName(string token)
    {
        if (!token.Contains('#', StringComparison.Ordinal))
        {
            return CosName.FromString(token);
        }

        var bytes = new List<byte>(token.Length);
        for (var i = 0; i < token.Length; i++)
        {
            if (token[i] == '#' && i + 2 < token.Length && Uri.IsHexDigit(token[i + 1]) && Uri.IsHexDigit(token[i + 2]))
            {
                bytes.Add(byte.Parse(token.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                i += 2;
            }
            else
            {
                bytes.Add((byte)token[i]);
            }
        }

        return CosName.FromBytes(bytes.ToArray());
    }

    /// <summary>A <c>/Name size Tf</c> operation (§9.3.1): the font resource name is group 1.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"/([^\s/\[\]()<>{}%]+)\s+[-+]?(?:\d+\.?\d*|\.\d+)\s+Tf(?![^\s/\[\]()<>{}%])")]
    private static partial System.Text.RegularExpressions.Regex FontSelection();

    private static string Quoted(string name) =>
        name.Length <= MaxQuotedNameLength ? name : string.Concat(name.AsSpan(0, MaxQuotedNameLength), "...");

    /// <summary>False for a widget whose /F has the Hidden or NoView flag.</summary>
    private static bool IsVisible(PdfDocumentReader reader, CosDictionary widget) =>
        ((CosValues.AsInt(reader.Resolve(widget.Get(F) ?? CosNull.Instance)) ?? 0) & (HiddenFlag | NoViewFlag)) == 0;

    /// <summary>The <paramref name="count"/> finite numbers of an array, or null.</summary>
    private static double[]? Numbers(PdfDocumentReader reader, CosValue? value, int count)
    {
        if (value is null || reader.Resolve(value) is not CosArray array || array.Count < count)
        {
            return null;
        }

        var numbers = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (CosValues.AsNumber(reader.Resolve(array.Items[i])) is not { } n || !double.IsFinite(n))
            {
                return null;
            }

            numbers[i] = n;
        }

        if (count == 4)
        {
            // A rectangle may be given by any two opposite corners (§7.9.5).
            return [Math.Min(numbers[0], numbers[2]), Math.Min(numbers[1], numbers[3]), Math.Max(numbers[0], numbers[2]), Math.Max(numbers[1], numbers[3])];
        }

        return numbers;
    }
}
