using Charta.Cos;

namespace Charta.PDFFiller.Saving;

/// <summary>
/// The /XFA entry of a hybrid form at save (ISO 32000-2 §12.7.8). The fields are filled through the AcroForm
/// layer, so once a field changed, the XFA data (array of packets or a single stream) no longer matches them, and an
/// XFA-aware viewer would show the old values:
/// <list type="bullet">
///   <item>by default /XFA is removed from /AcroForm, with <see cref="FormDiagnosticCode.XfaRemoved"/>;</item>
///   <item><see cref="PdfFormSaveOptions.KeepXfa"/> keeps it, with <see cref="FormDiagnosticCode.XfaStale"/>;</item>
///   <item>an incremental save of a protected file keeps it too, with <see cref="FormDiagnosticCode.XfaStale"/>: removing
///     it would be a change a signature or the usage rights may not allow (the protected mode of a save leaves
///     /AcroForm alone).</item>
/// </list>
/// When no field changed, the XFA data is not stale and is kept without a diagnostic. The XFA datasets are not
/// synchronised with the filled values.
/// </summary>
internal static class XfaHandler
{
    /// <summary>The /XFA key of /AcroForm.</summary>
    internal static readonly CosName Xfa = CosName.Get("XFA");

    /// <summary>
    /// Decides whether the save removes /XFA from its output and adds the diagnostic; nothing is changed (the removal is
    /// a save-scoped edit, <see cref="SaveOverrides"/>). <paramref name="keepForProtection"/> is true for an incremental
    /// save of a protected file.
    /// </summary>
    internal static bool ShouldRemove(CosDictionary? acroForm, bool anyFieldChanged, bool keepXfa, bool keepForProtection, List<FormDiagnostic> diagnostics)
    {
        if (acroForm?.ContainsKey(Xfa) != true || !anyFieldChanged)
        {
            return false;
        }

        if (keepXfa || keepForProtection)
        {
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.XfaStale,
                null,
                keepXfa
                    ? "The XFA form data was kept as asked; it still holds the old values, which XFA-aware viewers such as Acrobat show instead of the filled fields."
                    : "The document is signed or has usage rights, so the XFA form data was kept; it still holds the old values, which XFA-aware viewers such as Acrobat show instead of the filled fields."));
            return false;
        }

        diagnostics.Add(new FormDiagnostic(
            FormDiagnosticCode.XfaRemoved,
            null,
            "The XFA form data was removed from the saved file so that viewers show the filled AcroForm fields; set KeepXfa to keep it."));
        return true;
    }

    /// <summary>
    /// Corrects the decision of <see cref="ShouldRemove"/> once flattening removed the whole /AcroForm: /XFA
    /// went with it, so a "kept" <see cref="FormDiagnosticCode.XfaStale"/> becomes <see cref="FormDiagnosticCode.XfaRemoved"/>.
    /// </summary>
    internal static void RemovedWithAcroForm(List<FormDiagnostic> diagnostics)
    {
        var stale = diagnostics.FindIndex(d => d.Code == FormDiagnosticCode.XfaStale);
        if (stale >= 0)
        {
            diagnostics[stale] = new FormDiagnostic(
                FormDiagnosticCode.XfaRemoved,
                null,
                "Every field was flattened, so the saved file has no /AcroForm; the XFA form data went with it, although KeepXfa was set.");
        }
    }
}
