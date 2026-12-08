using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Charta.Cos;
using Charta.PDFFiller.Appearance;
using Charta.PDFFiller.Filling;
using Charta.PDFFiller.Model;
using Charta.PDFFiller.Saving;
using Charta.Reading;

namespace Charta.PDFFiller;

/// <summary>
/// An open PDF with an interactive form (ISO 32000-2 §12.7). Fill fields through the typed accessors, then save.
/// </summary>
public sealed class PdfForm : IDisposable
{
    private const int MaxSuggestions = 10;
    private const int MaxSuggestionDistance = 3;

    /// <summary>Bit 6 of /P: modify annotations (ISO 32000-2 Table 22; bits are 1-based).</summary>
    private const int ModifyAnnotationsPermission = 1 << 5;

    /// <summary>Bit 9 of /P: fill in existing interactive form fields (ISO 32000-2 Table 22).</summary>
    private const int FillInPermission = 1 << 8;

    private readonly List<FormField> _fields = [];
    private readonly Dictionary<string, FormField> _byName = new(StringComparer.Ordinal);
    private readonly List<FormDiagnostic> _diagnostics = [];

    private PdfForm(PdfDocumentReader reader)
    {
        Reader = reader;
        Tree = FieldTree.Build(reader);
        Protection = ProtectionInfo.Build(reader, Tree);
        Writer = new ValueWriter(reader, Tree);
    }

    /// <summary>The terminal fields, in document order.</summary>
    public IReadOnlyList<FormField> Fields => _fields;

    /// <summary>What was found while opening.</summary>
    public IReadOnlyList<FormDiagnostic> Diagnostics => _diagnostics;

    /// <summary>
    /// True when the open document carries XFA form data: its /AcroForm has an /XFA entry (§12.7.8). This describes the
    /// document being filled, not a particular saved file: a save that leaves /XFA out of its output (see
    /// <see cref="PdfFormSaveOptions.KeepXfa"/>) does not change it, and reopening that output gives false.
    /// </summary>
    public bool IsXfaForm => Tree.AcroForm?.ContainsKey(Saving.XfaHandler.Xfa) == true;

    /// <summary>
    /// True when the document carries a signature: a signed signature field (also one of an XFA-only form, or a signed
    /// signature widget that /AcroForm /Fields does not reach) or a certification signature (/Perms /DocMDP).
    /// </summary>
    public bool IsSigned => Protection.Signatures.Count > 0;

    /// <summary>True when the document is encrypted.</summary>
    public bool IsEncrypted => Reader.Security is not null;

    /// <summary>The core reader that holds the document's object graph.</summary>
    internal PdfDocumentReader Reader { get; }

    /// <summary>The field tree found at open time.</summary>
    internal FieldTree Tree { get; }

    /// <summary>What protects the document, found at open time from the untouched graph.</summary>
    internal ProtectionInfo Protection { get; }

    /// <summary>Writes the values; see <see cref="DirtyFields"/> and <see cref="PendingDiagnostics"/>.</summary>
    internal ValueWriter Writer { get; }

    /// <summary>The fields whose value was set since opening, in the order of their first change (for the appearance pass at save).</summary>
    internal IReadOnlyCollection<FieldNode> DirtyFields => Writer.Dirty;

    /// <summary>The diagnostics raised while filling; save returns them.</summary>
    internal IReadOnlyList<FormDiagnostic> PendingDiagnostics => Writer.Pending;

    /// <summary>
    /// True once a full rewrite (or a flattening) of this protected document ran its appearance pass in this session:
    /// that pass may change shared form resources (fonts added to /DR, a switched /DA), which a later incremental save
    /// of the same session would then write. The protected-save check names it as the likely cause.
    /// </summary>
    internal bool RewroteProtectedDocument { get; set; }

    /// <summary>The fonts the appearance passes of this form's saves gave /DR names to or parsed (kept between saves).</summary>
    internal AppearanceFontCache FontCache { get; } = new();

    /// <summary>The style override of the field's last <c>SetValue</c>, or null.</summary>
    internal FieldStyleOptions? StyleOf(FieldNode node) => Writer.StyleOf(node);

    /// <summary>Opens a form from a file.</summary>
    public static PdfForm Open(string path, PdfFormOpenOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var stream = File.OpenRead(path);
        return OpenCore(stream, options);
    }

    /// <summary>Opens a form from a stream; a non-seekable stream is buffered.</summary>
    public static PdfForm Open(Stream stream, PdfFormOpenOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return OpenCore(stream, options);
    }

    /// <summary>Opens a form from bytes.</summary>
    public static PdfForm Open(byte[] bytes, PdfFormOpenOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var stream = new MemoryStream(bytes, writable: false);
        return OpenCore(stream, options);
    }

    /// <summary>The text field with the given fully qualified name; throws when it is missing or of another kind.</summary>
    public TextField Text(string fullName) => Get<TextField>(fullName, "Text");

    /// <summary>The check box with the given fully qualified name; throws when it is missing or of another kind.</summary>
    public CheckBoxField CheckBox(string fullName) => Get<CheckBoxField>(fullName, "CheckBox");

    /// <summary>The radio group with the given fully qualified name; throws when it is missing or of another kind.</summary>
    public RadioGroupField RadioGroup(string fullName) => Get<RadioGroupField>(fullName, "RadioGroup");

    /// <summary>The combo or list box with the given fully qualified name; throws when it is missing or of another kind.</summary>
    public ChoiceField Choice(string fullName) => Get<ChoiceField>(fullName, "ComboBox or ListBox");

    /// <summary>The push button with the given fully qualified name; throws when it is missing or of another kind.</summary>
    public PushButtonField PushButton(string fullName) => Get<PushButtonField>(fullName, "PushButton");

    /// <summary>The signature field with the given fully qualified name; throws when it is missing or of another kind.</summary>
    public SignatureField Signature(string fullName) => Get<SignatureField>(fullName, "Signature");

    /// <summary>Looks a field up by its fully qualified name without throwing.</summary>
    public bool TryGetField(string fullName, [NotNullWhen(true)] out FormField? field)
    {
        if (fullName is null)
        {
            field = null;
            return false;
        }

        return _byName.TryGetValue(fullName, out field);
    }

    /// <summary>
    /// Saves to a file. Appearances are generated for every field changed since opening.
    /// <para>
    /// An explicit <see cref="SaveMode.Incremental"/> on a file that cannot take an update throws
    /// <see cref="InvalidOperationException"/>: a file whose /Root and /AcroForm are both direct dictionaries (an update
    /// cannot change them), or whose cross-reference was rebuilt. <see cref="SaveMode.Auto"/> rewrites such a file
    /// instead and reports <see cref="FormDiagnosticCode.IncrementalNotPossible"/> when it is protected.
    /// </para>
    /// <para>
    /// At most 1,000 diagnostics are returned; the rest are summarised in one final
    /// <see cref="FormDiagnosticCode.ObjectSkipped"/> warning. When strict mode finds an error,
    /// <see cref="PdfFormException"/> is thrown and nothing is written to the file. The appearance pass's edits to this
    /// session (new appearances, a field's switched /DA, fonts added to /DR) have already been applied by then, and they
    /// stay.
    /// </para>
    /// <para>
    /// Flattening (<see cref="PdfFormSaveOptions.Flatten"/>) changes the output only: the fields stay in this session,
    /// fillable and savable again.
    /// </para>
    /// </summary>
    public FormSaveResult Save(string path, PdfFormSaveOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        var (bytes, result) = SaveToMemory(options ?? new PdfFormSaveOptions());
        File.WriteAllBytes(path, bytes);
        return result;
    }

    /// <summary>
    /// Saves to a stream, which stays open. Everything else is as for <see cref="Save(string, PdfFormSaveOptions?)"/>:
    /// appearances are generated for every field changed since opening; an explicit <see cref="SaveMode.Incremental"/>
    /// that the file cannot take throws <see cref="InvalidOperationException"/> (<see cref="SaveMode.Auto"/> rewrites
    /// instead); at most 1,000 diagnostics are returned; and when strict mode finds an error,
    /// <see cref="PdfFormException"/> is thrown and nothing is written to the stream.
    /// </summary>
    public FormSaveResult Save(Stream output, PdfFormSaveOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        var (bytes, result) = SaveToMemory(options ?? new PdfFormSaveOptions());
        output.Write(bytes);
        return result;
    }

    /// <summary>Releases the document.</summary>
    public void Dispose() => Reader.Dispose();

    /// <summary>The text of a text string, a name or a text stream (ISO 32000-2 §7.9.2); null for any other value.</summary>
    internal string? TextOf(CosValue? value)
    {
        if (value is null)
        {
            return null;
        }

        try
        {
            return Reader.Resolve(value) switch
            {
                CosString s => PdfText.Decode(s),
                CosName n => n.Value,
                CosStream stream => PdfText.Decode(Reader.DecodeStream(stream)),
                _ => null,
            };
        }
        catch (PdfFormatException)
        {
            // A stream that cannot be decoded has no readable text.
            return null;
        }
    }

    /// <summary>
    /// Runs one save and returns the file with its result; the diagnostics of the result are capped (see
    /// <see cref="DiagnosticCap"/>). Every save-mode decision, a file that cannot take an incremental update included
    /// (<see cref="IncrementalBlocker"/>), is made by the coordinator through <see cref="SaveModeSelector.Select"/>.
    /// </summary>
    private (byte[] Bytes, FormSaveResult Result) SaveToMemory(PdfFormSaveOptions options)
    {
        var (bytes, saved) = new SaveCoordinator(this, options).Save();
        return (bytes, new FormSaveResult(saved.UsedMode, DiagnosticCap.Apply([.. saved.Diagnostics])));
    }

    private static PdfForm OpenCore(Stream stream, PdfFormOpenOptions? options)
    {
        PdfDocumentReader reader;
        try
        {
            reader = PdfDocumentReader.Open(stream, options?.Password);
        }
        catch (PdfPasswordException e)
        {
            throw new PdfFormPasswordException(e.Message, e);
        }
        catch (PdfFormatException e)
        {
            throw new PdfFormException(e.Message, e);
        }

        var ok = false;
        try
        {
            // A user-password open is limited by /P (§7.6.4.2): filling needs bit 9, or bit 6 (modify annotations).
            if (reader.Security is { IsOwner: false } security
                && (security.Permissions & (FillInPermission | ModifyAnnotationsPermission)) == 0)
            {
                throw new PdfFormPasswordException("owner password required to fill this form");
            }

            PdfForm form;
            try
            {
                form = new PdfForm(reader);
                form.Populate();
            }
            catch (PdfFormatException e)
            {
                throw new PdfFormException(e.Message, e);
            }

            if (options?.Strict == true && form._diagnostics.FirstOrDefault(d => d.Severity == FormDiagnosticSeverity.Error) is { } error)
            {
                throw new PdfFormException(error.ToString());
            }

            ok = true;
            return form;
        }
        finally
        {
            if (!ok)
            {
                reader.Dispose();
            }
        }
    }

    /// <summary>
    /// The form diagnostic of a reader diagnostic: a skipped broken object is <see cref="FormDiagnosticCode.ObjectSkipped"/>,
    /// every other repair (and any code the reader adds later) is <see cref="FormDiagnosticCode.FileRepaired"/>.
    /// </summary>
    internal static FormDiagnosticCode MapReaderDiagnostic(PdfReadDiagnosticCode code) => code switch
    {
        PdfReadDiagnosticCode.BrokenObjectSkipped => FormDiagnosticCode.ObjectSkipped,
        _ => FormDiagnosticCode.FileRepaired,
    };

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    private void Populate()
    {
        var duplicates = new List<FormDiagnostic>();
        foreach (var node in Tree.Terminals)
        {
            var field = CreateField(node);
            _fields.Add(field);
            if (!_byName.TryAdd(field.FullName, field))
            {
                // Lookup by name finds the first field of that name; the later ones stay in Fields.
                duplicates.Add(new FormDiagnostic(
                    FormDiagnosticCode.ObjectSkipped,
                    field.FullName,
                    "Another field has the same fully qualified name; lookup by name finds the first one."));
            }

        }

        // The reader's diagnostics (objects loaded while walking included), then what the walk itself found.
        foreach (var d in Reader.Diagnostics)
        {
            _diagnostics.Add(new FormDiagnostic(MapReaderDiagnostic(d.Code), null, d.Message));
        }

        _diagnostics.AddRange(Tree.Diagnostics);
        _diagnostics.AddRange(duplicates);

        // A pathological file cannot make the list unbounded; the rest is summarised (errors are kept first).
        var capped = DiagnosticCap.Apply(_diagnostics);
        if (!ReferenceEquals(capped, _diagnostics))
        {
            _diagnostics.Clear();
            _diagnostics.AddRange(capped);
        }
    }

    private FormField CreateField(FieldNode node) => node.Kind switch
    {
        FormFieldKind.Text => new TextField(this, node),
        FormFieldKind.CheckBox => new CheckBoxField(this, node),
        FormFieldKind.RadioGroup => new RadioGroupField(this, node),
        FormFieldKind.ComboBox => new ChoiceField(this, node, FormFieldKind.ComboBox),
        FormFieldKind.ListBox => new ChoiceField(this, node, FormFieldKind.ListBox),
        FormFieldKind.PushButton => new PushButtonField(this, node),
        FormFieldKind.Signature => new SignatureField(this, node),
        _ => throw new InvalidOperationException("The field tree only lists fields of a known kind."),
    };

    private T Get<T>(string fullName, string expected)
        where T : FormField
    {
        ArgumentNullException.ThrowIfNull(fullName);
        if (!_byName.TryGetValue(fullName, out var field))
        {
            throw new KeyNotFoundException(NotFoundMessage(fullName));
        }

        return field as T
            ?? throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"Field '{fullName}' is a {field.Kind} field, not a {expected} field."));
    }

    private string NotFoundMessage(string fullName)
    {
        var lowered = fullName.ToLowerInvariant();
        var close = new List<(int Distance, string Name)>();
        foreach (var name in _byName.Keys)
        {
            var contains = fullName.Length > 0
                && (name.Contains(fullName, StringComparison.OrdinalIgnoreCase) || fullName.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (!contains && Math.Abs(name.Length - fullName.Length) > MaxSuggestionDistance)
            {
                continue;
            }

            var distance = Distance(lowered, name.ToLowerInvariant());
            if (contains || distance <= MaxSuggestionDistance)
            {
                close.Add((distance, name));
            }
        }

        var names = close
            .OrderBy(c => c.Distance)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .Take(MaxSuggestions)
            .Select(c => $"'{c.Name}'")
            .ToList();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"No field named '{fullName}'.{(names.Count == 0 ? string.Empty : " Close names: " + string.Join(", ", names) + ".")}");
    }
}
