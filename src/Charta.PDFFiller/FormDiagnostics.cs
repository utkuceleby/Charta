using System.Globalization;

namespace Charta.PDFFiller;

/// <summary>How serious a <see cref="FormDiagnostic"/> is. Strict mode throws <see cref="PdfFormException"/> on any <see cref="Error"/>.</summary>
public enum FormDiagnosticSeverity
{
    /// <summary>Informational: the result is correct, the note explains a choice that was made.</summary>
    Info,

    /// <summary>Something was repaired, skipped or approximated; the result is usable.</summary>
    Warning,

    /// <summary>The requested effect could not be achieved or a document guarantee was lost.</summary>
    Error,
}

/// <summary>Identifies what a <see cref="FormDiagnostic"/> reports.</summary>
public enum FormDiagnosticCode
{
    /// <summary>The input file was damaged and the reader repaired it.</summary>
    FileRepaired,

    /// <summary>
    /// An unreadable or invalid object was skipped (for example a part of the field tree), a field name was repeated
    /// (lookup by name finds the first field), or diagnostics were suppressed: past 1,000 diagnostics the rest are
    /// summarised in one final "N further diagnostics suppressed" warning.
    /// </summary>
    ObjectSkipped,

    /// <summary>A value was longer than the field's /MaxLen; it was stored untruncated.</summary>
    ValueExceedsMaxLen,

    /// <summary>A comb field could not be laid out as a comb (for example it has no /MaxLen).</summary>
    CombIgnored,

    /// <summary>Rich text (/RV) was removed because the plain value was changed.</summary>
    RichTextRemoved,

    /// <summary>No available font has a glyph for a character of the value.</summary>
    MissingGlyph,

    /// <summary>A fallback font was used for characters the field's own font lacks.</summary>
    FontSubstituted,

    /// <summary>A fallback font's embedding permissions restrict its use in the document.</summary>
    FontEmbeddingRestricted,

    /// <summary>The fallback font is embedded in the appearance only, so a viewer cannot edit the field with it.</summary>
    FallbackNotEditable,

    /// <summary>The text does not fit the widget even at the smallest font size.</summary>
    AppearanceOverflow,

    /// <summary>No appearance was generated for a widget (for example its rectangle has zero size).</summary>
    AppearanceSkipped,

    /// <summary>
    /// Saving rewrote a signed or certified document (a full rewrite, or flattening), which invalidates the signature or
    /// certification; also reported when damage kept the signature detection from being complete.
    /// </summary>
    SignatureInvalidated,

    /// <summary>Usage rights (/Perms /UR3, or the legacy /UR) were removed because the change invalidates them.</summary>
    UsageRightsRemoved,

    /// <summary>
    /// An incremental update makes a change that what protects the document does not permit: a certification with
    /// DocMDP /P 1, a signature's PDF 2.0 /Lock /P 1, a FieldMDP lock (/Lock or a /Reference entry) covering a filled
    /// field, usage rights that do not grant form fill-in, or an unexpected change to an object a fill does not touch.
    /// </summary>
    ChangeNotPermittedBySignature,

    /// <summary>The XFA data was removed from the saved file.</summary>
    XfaRemoved,

    /// <summary>The XFA data was kept but no longer matches the filled values.</summary>
    XfaStale,

    /// <summary>The form exists only as XFA, which is not supported.</summary>
    XfaOnlyFormUnsupported,

    /// <summary>The result might not conform to the PDF/A or PDF/UA profile of the input.</summary>
    ConformanceNotGuaranteed,

    /// <summary>
    /// <see cref="SaveMode.Auto"/> needed an incremental update for a protected document, but the file cannot take one
    /// (its cross-reference was rebuilt, or its /Root and /AcroForm are direct dictionaries); a full rewrite was used.
    /// An explicit <see cref="SaveMode.Incremental"/> throws instead.
    /// </summary>
    IncrementalNotPossible,

    /// <summary>
    /// /NeedAppearances was kept although <see cref="PdfFormSaveOptions.ClearNeedAppearances"/> asked to remove it: the
    /// document is protected, so its incremental update leaves /AcroForm as it is.
    /// </summary>
    NeedAppearancesKept,
}

/// <summary>
/// A problem or notable decision found while opening, filling or saving a form. Input problems become diagnostics;
/// they never throw unless strict mode is on.
/// </summary>
public sealed class FormDiagnostic
{
    internal FormDiagnostic(FormDiagnosticCode code, string? fieldName, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        Code = code;
        Severity = FormDiagnosticSeverities.For(code);
        FieldName = fieldName;
        Message = message;
    }

    /// <summary>What is reported.</summary>
    public FormDiagnosticCode Code { get; }

    /// <summary>How serious it is, derived from <see cref="Code"/>.</summary>
    public FormDiagnosticSeverity Severity { get; }

    /// <summary>The fully qualified name of the field concerned; null for a document-level diagnostic.</summary>
    public string? FieldName { get; }

    /// <summary>A human-readable description.</summary>
    public string Message { get; }

    /// <summary>Formats as <c>Severity Code [FieldName]: Message</c> (the bracketed part is omitted without a field).</summary>
    public override string ToString() =>
        $"{Severity} {Code}{(FieldName is null ? string.Empty : $" [{FieldName}]")}: {Message}";
}

/// <summary>The fixed mapping from <see cref="FormDiagnosticCode"/> to <see cref="FormDiagnosticSeverity"/>.</summary>
internal static class FormDiagnosticSeverities
{
    /// <summary>
    /// The severity of a code. Every code not listed here is <see cref="FormDiagnosticSeverity.Info"/>; the unit test
    /// enumerates the whole enum so a new member cannot be added without choosing its severity.
    /// </summary>
    internal static FormDiagnosticSeverity For(FormDiagnosticCode code) => code switch
    {
        FormDiagnosticCode.MissingGlyph or
        FormDiagnosticCode.SignatureInvalidated or
        FormDiagnosticCode.UsageRightsRemoved or
        FormDiagnosticCode.ChangeNotPermittedBySignature or
        FormDiagnosticCode.XfaOnlyFormUnsupported => FormDiagnosticSeverity.Error,

        FormDiagnosticCode.FileRepaired or
        FormDiagnosticCode.ObjectSkipped or
        FormDiagnosticCode.ValueExceedsMaxLen or
        FormDiagnosticCode.CombIgnored or
        FormDiagnosticCode.RichTextRemoved or
        FormDiagnosticCode.FontEmbeddingRestricted or
        FormDiagnosticCode.FallbackNotEditable or
        FormDiagnosticCode.AppearanceOverflow or
        FormDiagnosticCode.XfaRemoved or
        FormDiagnosticCode.XfaStale or
        FormDiagnosticCode.ConformanceNotGuaranteed or
        FormDiagnosticCode.IncrementalNotPossible => FormDiagnosticSeverity.Warning,

        _ => FormDiagnosticSeverity.Info,
    };
}

/// <summary>
/// Bounds the diagnostics one open or one save reports, so a hostile or pathological file cannot make the list grow
/// without limit (a form with a million duplicate names would otherwise report a million of them).
/// </summary>
internal static class DiagnosticCap
{
    /// <summary>The most diagnostics an open or a save reports before the rest are summarised.</summary>
    internal const int Limit = 1000;

    /// <summary>
    /// The list itself when it holds at most <see cref="Limit"/> diagnostics; otherwise <see cref="Limit"/> of them in
    /// their original order, followed by one <see cref="FormDiagnosticCode.ObjectSkipped"/> warning that counts the rest
    /// ("N further diagnostics suppressed"). Errors are kept in preference to the other severities, because an error
    /// reports a lost guarantee (a broken signature, a missing glyph) that must never be what gets suppressed.
    /// </summary>
    internal static List<FormDiagnostic> Apply(List<FormDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        if (diagnostics.Count <= Limit)
        {
            return diagnostics;
        }

        var keep = new bool[diagnostics.Count];
        var kept = 0;
        for (var i = 0; i < diagnostics.Count && kept < Limit; i++)
        {
            if (diagnostics[i].Severity == FormDiagnosticSeverity.Error)
            {
                keep[i] = true;
                kept++;
            }
        }

        for (var i = 0; i < diagnostics.Count && kept < Limit; i++)
        {
            if (!keep[i])
            {
                keep[i] = true;
                kept++;
            }
        }

        var result = new List<FormDiagnostic>(Limit + 1);
        for (var i = 0; i < diagnostics.Count; i++)
        {
            if (keep[i])
            {
                result.Add(diagnostics[i]);
            }
        }

        result.Add(new FormDiagnostic(
            FormDiagnosticCode.ObjectSkipped,
            null,
            string.Create(CultureInfo.InvariantCulture, $"{diagnostics.Count - Limit} further diagnostics suppressed")));
        return result;
    }
}
