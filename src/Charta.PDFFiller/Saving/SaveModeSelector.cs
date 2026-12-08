using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Saving;

/// <summary>
/// Why a file cannot take an incremental update (ISO 32000-2 §7.5.6), with the two messages a save gives for it: the
/// exception of an explicit <see cref="SaveMode.Incremental"/>, and the reason <see cref="SaveMode.Auto"/> names when it
/// rewrites a protected file instead.
/// </summary>
/// <param name="ThrowMessage">The message of the <see cref="InvalidOperationException"/> of an explicit Incremental.</param>
/// <param name="AutoReason">The reason, completing "The document has ..., but ...; it was rewritten."</param>
internal sealed record IncrementalBlocker(string ThrowMessage, string AutoReason)
{
    /// <summary>The reader rebuilt the cross-reference, so appended offsets would not match the original sections.</summary>
    internal static IncrementalBlocker RebuiltXref { get; } = new(
        "The file cannot be saved incrementally: its cross-reference was rebuilt while reading, so appended offsets would not match the original sections. Save with SaveMode.FullRewrite or SaveMode.Auto.",
        "its cross-reference was rebuilt while reading, so it cannot be saved incrementally");

    /// <summary>
    /// /Root and /AcroForm are both direct dictionaries (§7.5.5 wants the catalog indirect; the reader accepts it
    /// anyway). Neither is an object an update could append a changed copy of, so the edits of the form dictionary (the
    /// /DR fonts of the generated appearances, /NeedAppearances) could not be saved that way.
    /// </summary>
    internal static IncrementalBlocker DirectCatalog { get; } = new(
        "The file cannot be saved incrementally: its /Root and /AcroForm are direct dictionaries in the trailer, which an update cannot change. Save with SaveMode.FullRewrite or SaveMode.Auto.",
        "its /Root and /AcroForm are direct dictionaries in the trailer, which an incremental update cannot change");

    /// <summary>What keeps the document from an incremental update, or null when it can take one.</summary>
    internal static IncrementalBlocker? Of(PdfDocumentReader reader, FieldTree tree)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(tree);
        if (reader.CatalogReference is null && tree.AcroForm is not null && reader.Catalog.Get(FieldKeys.AcroForm) is not CosReference)
        {
            return DirectCatalog;
        }

        return reader.CanSaveIncrementally ? null : RebuiltXref;
    }
}

/// <summary>
/// Chooses how a save writes the file:
/// <list type="bullet">
///   <item><b>Auto</b> appends an incremental update (ISO 32000-2 §7.5.6) when the document is protected
///     (<see cref="ProtectionInfo"/>: a signature, /Perms /UR3 or the legacy /UR, /Perms /DocMDP or /SigFlags
///     AppendOnly), so the signed bytes stay as they are;
///     otherwise it rewrites the file, which is smaller and drops garbage. When the file cannot take an update
///     (<see cref="IncrementalBlocker"/>: the reader rebuilt the cross-reference, or /Root and /AcroForm are both direct
///     dictionaries), Auto rewrites it, with <see cref="FormDiagnosticCode.IncrementalNotPossible"/> naming what protects
///     the document and why.</item>
///   <item><b>Incremental</b>, asked for explicitly on a file that cannot take one, throws.</item>
///   <item>Flattening (<see cref="PdfFormSaveOptions.Flatten"/>) rewrites page content, so any scope other than
///     <see cref="FlattenScope.None"/> forces a full rewrite, whatever the protection (Auto never appends an update that
///     flattens); with an explicit Incremental it is an invalid combination.</item>
///   <item>A full rewrite of a protected file reports what it breaks: <see cref="FormDiagnosticCode.SignatureInvalidated"/>
///     per signature (each once, the certification included) and <see cref="FormDiagnosticCode.UsageRightsRemoved"/>
///     for /UR3 or /UR. AppendOnly alone breaks nothing that exists, so it is not reported.</item>
/// </list>
/// </summary>
internal static class SaveModeSelector
{
    /// <summary>
    /// Throws <see cref="ArgumentException"/> for an invalid combination of save options (a programming error, so it is
    /// thrown whatever strict mode says): an undefined <see cref="SaveMode"/>, a null <see cref="PdfFormSaveOptions.Flatten"/>,
    /// and flattening with <see cref="SaveMode.Incremental"/> (flattening rewrites page content). The names of
    /// a <see cref="FlattenScope.Fields"/> scope are checked against the form by <see cref="Flattener.Select"/>.
    /// </summary>
    internal static void Validate(PdfFormSaveOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.Mode))
        {
            throw new ArgumentException($"Unknown save mode {options.Mode}.", nameof(options));
        }

        if (options.Flatten is null)
        {
            throw new ArgumentException("PdfFormSaveOptions.Flatten must not be null; use FlattenScope.None for no flattening.", nameof(options));
        }

        if (options.Mode == SaveMode.Incremental && !options.Flatten.IsNone)
        {
            throw new ArgumentException(
                "Flattening rewrites page content, so it cannot be saved as an incremental update; use SaveMode.Auto or SaveMode.FullRewrite with Flatten.",
                nameof(options));
        }
    }

    /// <summary>
    /// The mode the save uses for <paramref name="requested"/>, adding the diagnostics of the choice to
    /// <paramref name="diagnostics"/>. Throws <see cref="InvalidOperationException"/> for an explicit
    /// <see cref="SaveMode.Incremental"/> that a <paramref name="blocker"/> rules out (null when the file can take an
    /// update; see <see cref="IncrementalBlocker.Of"/>). A save that
    /// <paramref name="flattens"/> is always a full rewrite (<see cref="Validate"/> has ruled out an explicit Incremental);
    /// a signature whose signature dictionary is in <paramref name="flattenedSignatures"/> (its field is flattened) is
    /// reported once, saying so.
    /// </summary>
    internal static SaveMode Select(
        SaveMode requested,
        ProtectionInfo protection,
        IncrementalBlocker? blocker,
        List<FormDiagnostic> diagnostics,
        bool flattens = false,
        IReadOnlySet<CosDictionary>? flattenedSignatures = null)
    {
        SaveMode mode;
        switch (requested)
        {
            case not SaveMode.Incremental when flattens:
                mode = SaveMode.FullRewrite;
                break;
            case SaveMode.Incremental when blocker is not null:
                throw new InvalidOperationException(blocker.ThrowMessage);
            case SaveMode.Incremental:
                mode = SaveMode.Incremental;
                break;
            case SaveMode.Auto when protection.IsProtected && blocker is null:
                mode = SaveMode.Incremental;
                break;
            case SaveMode.Auto when protection.IsProtected:
                mode = SaveMode.FullRewrite;
                diagnostics.Add(new FormDiagnostic(
                    FormDiagnosticCode.IncrementalNotPossible,
                    null,
                    $"The document has {protection.Describe()}, but {blocker!.AutoReason}; it was rewritten."));
                break;
            default:
                mode = SaveMode.FullRewrite;
                break;
        }

        if (mode == SaveMode.FullRewrite)
        {
            ReportBroken(protection, diagnostics, flattenedSignatures);
        }

        return mode;
    }

    /// <summary>
    /// What a full rewrite breaks: each signature (§12.8.1, the byte range no longer matches) once, by its signature
    /// dictionary, saying when its field is also flattened; and the usage rights.
    /// </summary>
    private static void ReportBroken(ProtectionInfo protection, List<FormDiagnostic> diagnostics, IReadOnlySet<CosDictionary>? flattenedSignatures)
    {
        foreach (var signature in protection.Signatures)
        {
            var message = ReferenceEquals(signature, protection.Certification?.Signature)
                ? "The file is rewritten, so the bytes the certification (/Perms /DocMDP) signature covers change and it no longer validates."
                : "The file is rewritten, so the bytes this signature covers change and it no longer validates.";
            if (flattenedSignatures?.Contains(signature.SigValue) == true)
            {
                message += " Its signature field was flattened: its appearance is drawn into the page, and the field and its signature are no longer part of the form.";
            }

            diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.SignatureInvalidated, signature.FieldName, message));
        }

        if (protection.Certification is { Signature: null })
        {
            // A /DocMDP that is not a signature dictionary cannot be verified, but it still claims a certification.
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.SignatureInvalidated,
                null,
                "The file is rewritten; its certification (/Perms /DocMDP) is not a readable signature dictionary, and any certification it stands for no longer validates."));
        }

        if (protection.MayBeProtected)
        {
            // A signature the detection could not reach would be broken by the rewrite as well.
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.SignatureInvalidated,
                null,
                "The file is rewritten, but its signature detection was incomplete (damaged form structure); a signature may be invalidated."));
        }

        if (protection.HasUsageRights)
        {
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.UsageRightsRemoved,
                null,
                "The file is rewritten, so its Reader usage rights signature would no longer validate; the usage rights (/Perms /UR3 or /UR) were removed from the output."));
        }
    }
}
