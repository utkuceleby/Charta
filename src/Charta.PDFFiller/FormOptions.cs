namespace Charta.PDFFiller;

/// <summary>Options for <see cref="PdfForm.Open(string, PdfFormOpenOptions?)"/>.</summary>
public sealed class PdfFormOpenOptions
{
    /// <summary>The password of an encrypted file (user or owner); null tries the empty password.</summary>
    public string? Password { get; init; }

    /// <summary>When true, any <see cref="FormDiagnosticSeverity.Error"/> diagnostic throws <see cref="PdfFormException"/>.</summary>
    public bool Strict { get; init; }
}

/// <summary>How <see cref="PdfForm.Save(Stream, PdfFormSaveOptions?)"/> writes the file.</summary>
public enum SaveMode
{
    /// <summary>
    /// Incremental only when the document is protected (a signed signature field, /Perms /UR3 or the legacy /UR, /Perms
    /// /DocMDP, or /SigFlags AppendOnly), so its signatures and usage rights stay valid; otherwise a full rewrite. A
    /// protected file whose cross-reference had to be rebuilt is rewritten, with a diagnostic.
    /// </summary>
    Auto,

    /// <summary>
    /// Append the changes after the original bytes (ISO 32000-2 §7.5.6); keeps existing signatures byte-valid. Saving
    /// throws <see cref="InvalidOperationException"/> for a file that cannot take an update: one whose cross-reference
    /// had to be rebuilt, or whose /Root and /AcroForm are both direct dictionaries in the trailer.
    /// </summary>
    Incremental,

    /// <summary>Write a new file containing the whole document.</summary>
    FullRewrite,
}

/// <summary>Options for <see cref="PdfForm.Save(Stream, PdfFormSaveOptions?)"/>.</summary>
public sealed class PdfFormSaveOptions
{
    private SaveMode _mode = SaveMode.Auto;

    /// <summary>How the file is written.</summary>
    public SaveMode Mode
    {
        get => _mode;
        init => _mode = value;
    }

    /// <summary>When true, any <see cref="FormDiagnosticSeverity.Error"/> diagnostic throws <see cref="PdfFormException"/>.</summary>
    public bool Strict { get; init; }

    /// <summary>Keep the XFA data instead of removing it (it may then be stale).</summary>
    public bool KeepXfa { get; init; }

    /// <summary>Remove /NeedAppearances from the AcroForm dictionary once the appearances are generated.</summary>
    public bool ClearNeedAppearances { get; init; }

    /// <summary>Font families tried, in order, for characters the field's font lacks; null uses the default list.</summary>
    public IReadOnlyList<string>? FallbackFonts { get; init; }

    /// <summary>
    /// The fields whose appearances are drawn into the page content and removed from the form. Any scope
    /// other than <see cref="FlattenScope.None"/> makes the save a full rewrite: combined with
    /// <see cref="SaveMode.Incremental"/> it throws <see cref="ArgumentException"/>, and on a signed file or one with
    /// usage rights it breaks them, which the save reports.
    /// </summary>
    public FlattenScope Flatten { get; init; } = FlattenScope.None;

    /// <summary>
    /// A copy of these options with another <see cref="Mode"/>. It copies the whole object, so an option added later is
    /// carried over without being listed here (a test pins that every public property survives).
    /// </summary>
    internal PdfFormSaveOptions WithMode(SaveMode mode)
    {
        var copy = (PdfFormSaveOptions)MemberwiseClone();
        copy._mode = mode;
        return copy;
    }
}

/// <summary>The outcome of a save.</summary>
public sealed class FormSaveResult
{
    internal FormSaveResult(SaveMode usedMode, IReadOnlyList<FormDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        UsedMode = usedMode;
        Diagnostics = diagnostics;
    }

    /// <summary>The mode actually used: <see cref="SaveMode.Incremental"/> or <see cref="SaveMode.FullRewrite"/>.</summary>
    public SaveMode UsedMode { get; }

    /// <summary>What happened while saving.</summary>
    public IReadOnlyList<FormDiagnostic> Diagnostics { get; }
}
