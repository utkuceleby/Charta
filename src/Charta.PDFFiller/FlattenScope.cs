namespace Charta.PDFFiller;

/// <summary>
/// Which fields a save flattens: their widgets' normal appearances are drawn into the page content (ISO
/// 32000-2 §12.5.5) and the widgets and fields are removed, so the values can no longer be edited. Flattening rewrites
/// page content, so any scope other than <see cref="None"/> makes the save a full rewrite.
/// </summary>
/// <remarks>
/// A widget that is hidden (annotation flag Hidden or NoView, §12.5.3) is removed without being drawn. A widget without
/// the Print flag is still drawn: it was visible on screen, and once flattened it is page content, which prints. A
/// signature field is flattened only by <see cref="All"/> or when its own full name is listed; a signed one then loses
/// its signature, with a <see cref="FormDiagnosticCode.SignatureInvalidated"/> diagnostic.
/// </remarks>
public abstract class FlattenScope
{
    private protected FlattenScope(bool isNone, bool isAll, IReadOnlyList<string> fieldNames)
    {
        IsNone = isNone;
        IsAll = isAll;
        FieldNames = fieldNames;
    }

    /// <summary>Nothing is flattened (the default).</summary>
    public static FlattenScope None { get; } = new Scope(isNone: true, isAll: false, []);

    /// <summary>Every field is flattened, signature fields included; the /AcroForm dictionary goes when no field is left.</summary>
    public static FlattenScope All { get; } = new Scope(isNone: false, isAll: true, []);

    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone { get; }

    /// <summary>True for <see cref="All"/>.</summary>
    public bool IsAll { get; }

    /// <summary>The fully qualified names given to <see cref="Fields"/>; empty for <see cref="None"/> and <see cref="All"/>.</summary>
    public IReadOnlyList<string> FieldNames { get; }

    /// <summary>
    /// The fields with these fully qualified names, each with its descendants (a signature field among the descendants is
    /// left as it is). A name is matched as a whole against the full names of the form's fields: a dot in a field's own
    /// partial name is never read as a separator. Save throws <see cref="ArgumentException"/> when no name is given, when
    /// a name is null, and when a name selects no field it can flatten: it matches no field of the form, or only a
    /// parent whose descendants are all signature fields (a signature field is flattened only by its own full name or
    /// by <see cref="All"/>).
    /// </summary>
    public static FlattenScope Fields(params string[] fullNames)
    {
        ArgumentNullException.ThrowIfNull(fullNames);
        return new Scope(isNone: false, isAll: false, [.. fullNames]);
    }

    private sealed class Scope(bool isNone, bool isAll, IReadOnlyList<string> fieldNames) : FlattenScope(isNone, isAll, fieldNames);
}
