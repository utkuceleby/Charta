using Charta.Cos;
using Charta.PDFFiller.Appearance;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Saving;

/// <summary>
/// Runs one save of a form. The file is written to memory first, so a save that fails (or that strict
/// mode stops) leaves the caller's output untouched. The steps, in order:
/// <list type="number">
///   <item>The options are checked (<see cref="SaveModeSelector.Validate"/>), and the names of the flatten scope
///     against the form (<see cref="Flattener.Select"/>).</item>
///   <item>Decisions that change nothing in the document: the save mode (<see cref="SaveModeSelector"/>, from the
///     protection found at open, <see cref="ProtectionInfo"/>, and what keeps the file from an update,
///     <see cref="IncrementalBlocker"/>; an explicit Incremental that is impossible throws here; flattening forces a
///     full rewrite), the XFA rule (<see cref="XfaHandler"/>) and the declared PDF/A or PDF/UA conformance
///     (<see cref="ConformanceDetector"/>). Strict mode throws on any error so far, before anything is changed: a full
///     rewrite of a signed file is stopped here.</item>
///   <item>The protected mode: an incremental save of a protected
///     document changes only the filled fields and their widgets. /XFA is kept, ClearNeedAppearances is ignored (with
///     <see cref="FormDiagnosticCode.NeedAppearancesKept"/>), and the appearance pass leaves /AcroForm, /DR and every /DA
///     alone.</item>
///   <item>The appearance pass, with every font embedded when the input declares PDF/A; it also draws the flattened
///     fields that need it, for this save only (<see cref="AppearancePass.Flattened"/>). Strict mode throws on any
///     error it found (a missing glyph), before anything is written; the pass's edits to the session (the new
///     appearances, a switched /DA, fonts added to /DR) stay applied.</item>
///   <item>The output-only edits the decisions call for (<see cref="SaveOverrides"/>): /NeedAppearances removed when
///     asked, /XFA removed, and the usage rights (/Perms /UR3 or /UR) removed on a full rewrite (Acrobat
///     then does not report usage rights that no longer validate). They are write-time overrides and never change
///     the session's graph, so a later save of the same form still finds the document's protection and XFA (a catalog
///     written directly in the trailer is edited in place for the write and restored in a finally). Flattening
///     (<see cref="Flattener"/>) adds its page, field-tree and structure-tree copies the same way; strict mode throws on
///     an error it reports.</item>
///   <item>In the protected mode, the objects the update will write are checked against the certification, the field
///     locks and the allowed changes (<see cref="ProtectedChangeValidator"/>); strict mode throws on an error there,
///     before anything is written.</item>
///   <item>The writer, with those overrides: <see cref="IncrementalUpdateWriter"/> (the original bytes, then the
///     changes; ISO 32000-2 §7.5.6) or <see cref="FullRewriteWriter"/>. Both keep the input's security handler.</item>
/// </list>
/// </summary>
internal sealed class SaveCoordinator(PdfForm form, PdfFormSaveOptions options)
{
    private static readonly CosName NeedAppearances = CosName.Get("NeedAppearances");

    /// <summary>A test seam: runs after the output-only edits are made and before the writer.</summary>
    internal Action? AfterOverrides { get; init; }

    /// <summary>Generates the appearances, writes the document and returns its bytes with the save's result.</summary>
    internal (byte[] Bytes, FormSaveResult Result) Save()
    {
        SaveModeSelector.Validate(options);
        var flattened = Flattener.Select(form.Tree, options);
        var reader = form.Reader;
        var diagnostics = new List<FormDiagnostic>(form.PendingDiagnostics);

        var protection = form.Protection;
        var flattenedSignatures = new HashSet<CosDictionary>(
            flattened.Where(n => n.Kind == FormFieldKind.Signature).Select(n => n.V).OfType<CosDictionary>(),
            ReferenceEqualityComparer.Instance);
        var mode = SaveModeSelector.Select(options.Mode, protection, IncrementalBlocker.Of(reader, form.Tree), diagnostics, flattens: !options.Flatten.IsNone, flattenedSignatures);
        var protectedMode = protection.IsProtected && mode == SaveMode.Incremental;
        var removeXfa = XfaHandler.ShouldRemove(
            form.Tree.AcroForm,
            form.DirtyFields.Count > 0 || flattened.Count > 0,
            options.KeepXfa,
            keepForProtection: protectedMode,
            diagnostics);
        var clearNeedAppearances = options.ClearNeedAppearances;
        if (clearNeedAppearances && protectedMode)
        {
            clearNeedAppearances = false;
            if (form.Tree.AcroForm?.Get(NeedAppearances) is { } needAppearances && reader.Resolve(needAppearances) is not CosNull)
            {
                diagnostics.Add(new FormDiagnostic(
                    FormDiagnosticCode.NeedAppearancesKept,
                    null,
                    $"ClearNeedAppearances was ignored: the document has {protection.Describe()}, so the incremental update leaves /AcroForm and its /NeedAppearances as they are."));
            }
        }

        var conformance = ConformanceDetector.Detect(reader);
        if (conformance.IsDeclared)
        {
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.ConformanceNotGuaranteed,
                null,
                conformance.IsPdfA
                    ? "The input declares PDF/A; every font of the new appearances is embedded, but the output is not checked against the standard."
                    : "The input declares PDF/UA; the output is not checked against the standard."));
        }

        ThrowIfStrict(diagnostics);

        var pass = new AppearancePass(form, options)
        {
            ForceEmbedded = conformance.IsPdfA,
            ProtectedMode = protectedMode,
            Flattened = new HashSet<FieldNode>(flattened),
            NeedAppearances = form.Tree.AcroForm?.Get(NeedAppearances) is { } flag && reader.Resolve(flag) is CosBoolean { Value: true },
        };
        if (protection.IsProtected && !protectedMode)
        {
            // Set before the pass: it edits the session's /DR and /DA from here on, also when a later step throws.
            form.RewroteProtectedDocument = true;
        }

        diagnostics.AddRange(pass.Run());
        ThrowIfStrict(diagnostics);

        using var buffer = new MemoryStream();
        var overrides = new SaveOverrides(reader);
        try
        {
            // Every override edit is inside the try: a direct /Root is edited in place, and the finally puts it back.
            if (clearNeedAppearances)
            {
                overrides.RemoveFromAcroForm(NeedAppearances);
            }

            if (removeXfa)
            {
                overrides.RemoveFromAcroForm(XfaHandler.Xfa);
            }

            if (mode == SaveMode.FullRewrite && protection.HasUsageRights)
            {
                overrides.RemoveUsageRights(ProtectionKeys.UsageRights);
            }

            if (flattened.Count > 0)
            {
                if (Flattener.Apply(form, flattened, pass.FlattenedAppearances, overrides, diagnostics))
                {
                    XfaHandler.RemovedWithAcroForm(diagnostics);
                }

                ThrowIfStrict(diagnostics);
            }

            AfterOverrides?.Invoke();
            if (protectedMode)
            {
                var written = IncrementalUpdateWriter.WrittenObjects(reader, overrides.Values);
                diagnostics.AddRange(ProtectedChangeValidator.Validate(reader, protection, written, form.Tree, form.DirtyFields, overrides.Values, form.Writer.EditedAncestors, form.RewroteProtectedDocument));
                ThrowIfStrict(diagnostics);
            }

            if (mode == SaveMode.Incremental)
            {
                IncrementalUpdateWriter.Write(reader, buffer, overrides.Values);
            }
            else
            {
                FullRewriteWriter.Write(reader, buffer, PdfWriterOptions.Default, overrides.Values);
            }
        }
        finally
        {
            // A direct /Root has no object to override; its edited entries go back so the session is untouched.
            overrides.Restore();
        }

        return (buffer.ToArray(), new FormSaveResult(mode, diagnostics));
    }

    /// <summary>Strict mode: the first error diagnostic stops the save.</summary>
    private void ThrowIfStrict(List<FormDiagnostic> diagnostics)
    {
        if (options.Strict && diagnostics.FirstOrDefault(d => d.Severity == FormDiagnosticSeverity.Error) is { } error)
        {
            throw new PdfFormException(error.ToString());
        }
    }
}
