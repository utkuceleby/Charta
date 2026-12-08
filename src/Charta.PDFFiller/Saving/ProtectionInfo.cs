using System.Globalization;
using System.Runtime.CompilerServices;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Saving;

/// <summary>The PDF names that describe a document's protection, defined once for the detection and the save.</summary>
internal static class ProtectionKeys
{
    /// <summary>The catalog's permissions dictionary (ISO 32000-2 §12.8.4, Table 263).</summary>
    internal static readonly CosName Perms = CosName.Get("Perms");

    /// <summary>The certification signature entry of /Perms (§12.8.2.2).</summary>
    internal static readonly CosName DocMDP = CosName.Get("DocMDP");

    /// <summary>The usage rights signature entry of /Perms (§12.8.2.3).</summary>
    internal static readonly CosName UR3 = CosName.Get("UR3");

    /// <summary>The legacy usage rights entry of PDF 1.5.</summary>
    internal static readonly CosName UR = CosName.Get("UR");

    /// <summary>The /AcroForm signature flags (§12.7.3, Table 225).</summary>
    internal static readonly CosName SigFlags = CosName.Get("SigFlags");

    /// <summary>A signature field's lock dictionary (§12.7.5.5, Table 236).</summary>
    internal static readonly CosName Lock = CosName.Get("Lock");

    /// <summary>A signature dictionary's signature reference array (§12.8.1, Table 255).</summary>
    internal static readonly CosName Reference = CosName.Get("Reference");

    internal static readonly CosName TransformMethod = CosName.Get("TransformMethod");
    internal static readonly CosName TransformParams = CosName.Get("TransformParams");
    internal static readonly CosName FieldMDP = CosName.Get("FieldMDP");
    internal static readonly CosName P = CosName.Get("P");
    internal static readonly CosName Action = CosName.Get("Action");
    internal static readonly CosName All = CosName.Get("All");
    internal static readonly CosName Include = CosName.Get("Include");
    internal static readonly CosName Exclude = CosName.Get("Exclude");

    /// <summary>The form rights of usage rights transform parameters (§12.8.2.3, Table 259).</summary>
    internal static readonly CosName Form = CosName.Get("Form");

    /// <summary>The form right to fill in fields (Table 259 /Form).</summary>
    internal static readonly CosName FillIn = CosName.Get("FillIn");

    /// <summary>The /Perms entries that carry Reader usage rights: /UR3 (§12.8.2.3) and the legacy /UR of PDF 1.5.</summary>
    internal static IReadOnlyList<CosName> UsageRights { get; } = [UR3, UR];
}

/// <summary>One signature of the document.</summary>
/// <param name="SigValue">The signature dictionary (§12.8.1, Table 255).</param>
/// <param name="FieldOrWidget">
/// The signature field (or the widget annotation, for a signature reachable only from a page's /Annots) whose /V is
/// <paramref name="SigValue"/>; null for a certification signature that only /Perms /DocMDP names.
/// </param>
/// <param name="FieldName">The fully qualified field name, or null when there is none.</param>
internal sealed record SignatureRef(CosDictionary SigValue, CosDictionary? FieldOrWidget, string? FieldName);

/// <summary>A certification (§12.8.2.2): the catalog's /Perms /DocMDP.</summary>
/// <param name="Signature">
/// The certification signature; null when /DocMDP is present but not a signature dictionary (a malformed
/// certification, still treated as protecting the document).
/// </param>
/// <param name="P">
/// The access permissions of its DocMDP transform parameters (Table 257): 1 no changes, 2 form filling and signing, 3
/// also annotations. Missing /TransformParams or a missing /P is the ISO default, 2. A /P that is present but not
/// exactly 1, 2 or 3, /TransformParams that is not a dictionary, and a malformed /DocMDP are read as the most
/// restrictive, 1. When several /Reference entries are DocMDP transforms, the smallest P wins, and so does the DocMDP
/// entry of any other signature's /Reference (see <see cref="ProtectionInfo.ReferenceDocMdp"/>).
/// </param>
internal sealed record DocMdp(SignatureRef? Signature, int P);

/// <summary>
/// The PDF 2.0 document permissions of an approval signature (ISO 32000-2 §12.7.5.5, Table 236 /P): the /P of its field's
/// /Lock dictionary, or of a FieldMDP entry of its /Reference (which records that lock, §12.8.2.4). It has the DocMDP
/// meanings (Table 257) for the changes made after the signature: 1 no changes, 2 form filling and signing, 3 also
/// annotations. A /P that is present but not exactly 1, 2 or 3 is read as the most restrictive, 1; a signature with
/// several such /P values keeps the smallest. A lock without /P has no permissions entry.
/// </summary>
/// <param name="Owner">The signature.</param>
/// <param name="P">Its permissions, 1 to 3.</param>
internal sealed record LockPermission(SignatureRef Owner, int P);

/// <summary>Which fields a FieldMDP lock covers (§12.8.2.4, Table 236 /Action).</summary>
internal enum LockAction
{
    /// <summary>Every field.</summary>
    All,

    /// <summary>Only the listed fields.</summary>
    Include,

    /// <summary>Every field except the listed ones.</summary>
    Exclude,
}

/// <summary>
/// The fully qualified names a lock lists (§12.8.2.4, Table 236 /Fields), in order, with a set for the lookup: one
/// instance per /Fields array, shared by every lock that names that array.
/// </summary>
internal sealed class LockedNames : IReadOnlyList<string>
{
    private readonly List<string> _names;
    private readonly HashSet<string> _set;

    internal LockedNames(List<string> names)
    {
        _names = names;
        _set = new HashSet<string>(names, StringComparer.Ordinal);
    }

    /// <summary>No names (the list of a lock of every field).</summary>
    internal static LockedNames Empty { get; } = new([]);

    /// <inheritdoc/>
    public int Count => _names.Count;

    /// <inheritdoc/>
    public string this[int index] => _names[index];

    /// <inheritdoc/>
    public IEnumerator<string> GetEnumerator() => _names.GetEnumerator();

    /// <inheritdoc/>
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// True when <paramref name="fullName"/> or one of its ancestors (each prefix that ends before a '.') is listed. The
    /// cost is the name's depth, never the length of the list.
    /// </summary>
    internal bool Covers(string fullName)
    {
        if (_set.Count == 0)
        {
            return false;
        }

        if (_set.Contains(fullName))
        {
            return true;
        }

        for (var dot = fullName.IndexOf('.', StringComparison.Ordinal); dot >= 0; dot = fullName.IndexOf('.', dot + 1))
        {
            if (_set.Contains(fullName[..dot]))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// The fields a signature locks (§12.8.2.4): a signed signature field's /Lock dictionary (Table 236) or a FieldMDP
/// entry of its signature's /Reference. A field named in <paramref name="Fields"/> is matched by its fully qualified
/// name, and so are its descendants (the names that continue it with '.').
/// </summary>
/// <param name="Action">Which fields the lock covers.</param>
/// <param name="Fields">The listed fully qualified names (empty for <see cref="LockAction.All"/>).</param>
/// <param name="Owner">The signature whose validity depends on the covered fields.</param>
internal sealed record FieldLock(LockAction Action, LockedNames Fields, SignatureRef Owner)
{
    /// <summary>True when a change to the field <paramref name="fullName"/> breaks this lock.</summary>
    internal bool Covers(string fullName) => Covers(Action, Fields, fullName);

    /// <summary>True when a lock with <paramref name="action"/> over <paramref name="fields"/> covers <paramref name="fullName"/>.</summary>
    internal static bool Covers(LockAction action, LockedNames fields, string fullName)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(fullName);
        return action switch
        {
            LockAction.All => true,
            LockAction.Include => fields.Covers(fullName),
            _ => !fields.Covers(fullName),
        };
    }
}

/// <summary>
/// What protects a document (a save never silently invalidates a signature, a certification or
/// usage rights). Built once at open from the untouched object graph, before anything is filled:
/// <list type="bullet">
///   <item><b>Signatures</b>, each once (by its signature dictionary): (a) the signature fields of /AcroForm /Fields
///     with a dictionary /V (§12.7.5.5), also those of an XFA-only form, whose fields are otherwise not listed; (b) the
///     widget annotations of the pages' /Annots with /FT /Sig (direct or inherited through /Parent) and a dictionary
///     /V that /Fields does not reach; (c) the certification signature, /Perms /DocMDP (§12.8.2.2).</item>
///   <item><b>Usage rights</b>: /Perms /UR3 (§12.8.2.3) or the legacy /UR, when not null, and whether their form
///     rights grant fill-in (<see cref="UsageRightsDenyFillIn"/>).</item>
///   <item><b>Certification</b>: any non-null /Perms /DocMDP, with its DocMDP /P (see <see cref="DocMdp"/>), lowered by
///     the DocMDP entries of the other signatures' /Reference (<see cref="ReferenceDocMdp"/>).</item>
///   <item><b>Field locks</b> (§12.8.2.4) of signed signatures only (an unsigned field's /Lock is a seed for a future
///     signer): the /Lock of every field whose /V is the signature (Table 236) and the FieldMDP entries of the
///     signature's /Reference. A lock that cannot be read is taken as locking every field. Identical locks of one
///     signature (the same action over the same /Fields array) are kept once; past <see cref="MaxFieldLocks"/> locks
///     in all, every signature that has a lock keeps a single lock of every field instead.</item>
///   <item><b>Lock permissions</b> (PDF 2.0, Table 236 /P): the smallest /P of each signed signature's locks (its
///     field's /Lock and its FieldMDP transform parameters), with the DocMDP meanings for the changes after it. A
///     signature's /Reference with more than <see cref="MaxFieldLocks"/> FieldMDP entries keeps only the lock of every
///     field, which already forbids changing any field.</item>
///   <item><b>AppendOnly</b>: bit 2 of /AcroForm /SigFlags (Table 225).</item>
///   <item><b>May be protected</b>: the field tree walk skipped part of the tree, so a signature may have been missed
///     (<see cref="MayBeProtected"/>).</item>
/// </list>
/// Every entry may be indirect; a null entry counts as absent (§7.3.9) and a wrongly typed one is read as described
/// above, never thrown on. The work is bounded on hostile files: each /Annots array and each annotation is looked at
/// once, each /Parent ancestor's inherited attributes are read once, each lock dictionary and /Fields array is decoded
/// once (into a set, so a lock check costs the field name's depth), and each /Reference array is read once.
/// </summary>
internal sealed class ProtectionInfo
{
    /// <summary>The most field locks kept; past it each signature with a lock keeps one lock of every field.</summary>
    internal const int MaxFieldLocks = 10_000;

    /// <summary>The AppendOnly bit of /SigFlags (bit position 2, value 2).</summary>
    private const int AppendOnlyFlag = 2;

    /// <summary>The DocMDP permissions when /TransformParams or its /P is missing (Table 257).</summary>
    private const int DefaultDocMdpP = 2;

    /// <summary>The DocMDP permissions when they are present but cannot be read: the most restrictive.</summary>
    private const int MalformedDocMdpP = 1;

    private ProtectionInfo(
        IReadOnlyList<SignatureRef> signatures,
        bool hasUsageRights,
        DocMdp? certification,
        IReadOnlyList<FieldLock> fieldLocks,
        IReadOnlyList<LockPermission> lockPermissions,
        bool appendOnly,
        bool mayBeProtected,
        IReadOnlyList<LockPermission> referenceDocMdp,
        bool usageRightsDenyFillIn)
    {
        MayBeProtected = mayBeProtected;
        ReferenceDocMdp = referenceDocMdp;
        UsageRightsDenyFillIn = usageRightsDenyFillIn;
        Signatures = signatures;
        HasUsageRights = hasUsageRights;
        Certification = certification;
        FieldLocks = fieldLocks;
        LockPermissions = lockPermissions;
        AppendOnly = appendOnly;
    }

    /// <summary>Every signature, in order: fields of /Fields, then orphan widgets by page, then the certification.</summary>
    internal IReadOnlyList<SignatureRef> Signatures { get; }

    /// <summary>True when /Perms has /UR3 or the legacy /UR.</summary>
    internal bool HasUsageRights { get; }

    /// <summary>
    /// The DocMDP entries (§12.8.2.2, Table 257) of the /Reference of signatures other than the certification signature
    /// of /Perms: one per such signature, with the smallest /P of its DocMDP entries (read as for <see cref="DocMdp"/>).
    /// A DocMDP transform outside /Perms still records the changes its signer permitted; its /P is also folded into
    /// <see cref="Certification"/> when there is one.
    /// </summary>
    internal IReadOnlyList<LockPermission> ReferenceDocMdp { get; }

    /// <summary>
    /// True when the Reader usage rights (/Perms /UR3 or /UR) do not grant form fill-in (§12.8.2.3, Table 259): a usage
    /// rights /Reference entry has transform parameters whose /Form array lacks /FillIn, or that have no /Form at all
    /// (no form rights), or whose /Form is not an array. A usage rights signature without transform parameters grants
    /// nothing that can be read, and is not counted.
    /// </summary>
    internal bool UsageRightsDenyFillIn { get; }

    /// <summary>The certification, or null when the document is not certified.</summary>
    internal DocMdp? Certification { get; }

    /// <summary>The FieldMDP locks of the signed signatures.</summary>
    internal IReadOnlyList<FieldLock> FieldLocks { get; }

    /// <summary>True when /SigFlags has the AppendOnly bit.</summary>
    internal bool AppendOnly { get; }

    /// <summary>The PDF 2.0 /Lock /P permissions of the signed signatures, one per signature that has any, in signature order.</summary>
    internal IReadOnlyList<LockPermission> LockPermissions { get; }

    /// <summary>
    /// True when the detection was incomplete, so a signature may exist that was not found: the field tree walk left
    /// part of the tree unread (<see cref="FieldTree.IsIncomplete"/>: an entry that is not a dictionary, /Fields or
    /// /Kids that is not an array, a repeat or cycle, a subtree past the depth or name caps, the total name budget).
    /// Skips that read past a node (a /T that is not a text string, a missing /FT, a repeated name) do not set it. The
    /// document is then treated as protected (see <see cref="IsProtected"/>), and a full rewrite reports that a
    /// signature may be invalidated. The page /Annots scan has no limit of its own, so it cannot leave the detection
    /// incomplete.
    /// </summary>
    internal bool MayBeProtected { get; }

    /// <summary>
    /// True when anything protects the document, or may (<see cref="MayBeProtected"/>): Auto then saves incrementally.
    /// </summary>
    internal bool IsProtected => Signatures.Count > 0 || HasUsageRights || Certification is not null || AppendOnly || MayBeProtected;

    /// <summary>Finds what protects the document; <paramref name="tree"/> is the field tree walked at open.</summary>
    internal static ProtectionInfo Build(PdfDocumentReader reader, FieldTree tree)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(tree);
        var builder = new Builder(reader);

        // (a) The signature fields of /Fields, recorded before an XFA-only form's fields are dropped.
        foreach (var node in tree.SignatureNodes)
        {
            if (node.V is CosDictionary sigValue)
            {
                builder.Add(sigValue, node.Dict, node.FullName.Length == 0 ? null : node.FullName, node.Own(ProtectionKeys.Lock));
            }
        }

        // (b) Signed signature widgets that only a page's /Annots reaches; each annotation once.
        var seen = new HashSet<CosDictionary>(ReferenceEqualityComparer.Instance);
        foreach (var item in FieldTree.PageAnnots(reader))
        {
            if (reader.Resolve(item) is CosDictionary widget && seen.Add(widget))
            {
                builder.AddOrphan(widget);
            }
        }

        // (c) The certification: any non-null /DocMDP claims one; only a dictionary is a signature to verify.
        var perms = builder.Resolve(reader.Catalog.Get(ProtectionKeys.Perms)) as CosDictionary;
        DocMdp? certification = builder.Resolve(perms?.Get(ProtectionKeys.DocMDP)) switch
        {
            null => null,
            CosDictionary docMdp => new DocMdp(builder.Add(docMdp, null, null, null), builder.DocMdpP(docMdp)),
            _ => new DocMdp(null, MalformedDocMdpP),
        };

        // The DocMDP entries of the other signatures' /Reference: their smallest /P lowers the certification's too.
        var referenceDocMdp = builder.ReferenceDocMdp(certification?.Signature);
        if (certification is not null && referenceDocMdp.Count > 0)
        {
            certification = certification with { P = Math.Min(certification.P, referenceDocMdp.Min(r => r.P)) };
        }

        var denyFillIn = perms is not null && builder.DeniesFillIn(perms);

        var usageRights = perms is not null && ProtectionKeys.UsageRights.Any(k => builder.Resolve(perms.Get(k)) is not null);
        var flags = CosValues.AsInt(builder.Resolve(tree.AcroForm?.Get(ProtectionKeys.SigFlags))) ?? 0;
        var incomplete = tree.IsIncomplete;
        return new ProtectionInfo(builder.Signatures, usageRights, certification, builder.Locks(), builder.LockPermissions(), (flags & AppendOnlyFlag) != 0, incomplete, referenceDocMdp, denyFillIn);
    }

    /// <summary>
    /// What protects the document, for a message: e.g. "a signature, Reader usage rights (/Perms /UR3 or /UR) and the
    /// AppendOnly flag (/SigFlags)". Empty when nothing does.
    /// </summary>
    internal string Describe()
    {
        var reasons = new List<string>();
        var signatures = Signatures.Count(s => !ReferenceEquals(s, Certification?.Signature));
        if (signatures > 0)
        {
            reasons.Add(signatures == 1 ? "a signature" : $"{signatures.ToString(CultureInfo.InvariantCulture)} signatures");
        }

        if (Certification is not null)
        {
            reasons.Add("a certification signature (/Perms /DocMDP)");
        }

        if (HasUsageRights)
        {
            reasons.Add("Reader usage rights (/Perms /UR3 or /UR)");
        }

        if (AppendOnly)
        {
            reasons.Add("the AppendOnly flag (/SigFlags)");
        }

        if (MayBeProtected)
        {
            reasons.Add("a damaged form structure that may hide a signature");
        }

        return reasons.Count <= 1
            ? string.Concat(reasons)
            : string.Join(", ", reasons.Take(reasons.Count - 1)) + " and " + reasons[^1];
    }

    /// <summary>A lock's action, names and PDF 2.0 /P, shared by every lock read from the same dictionary.</summary>
    private sealed class LockSpec(LockAction action, LockedNames fields, int? p = null)
    {
        /// <summary>The lock of every field without a /P (also what an unreadable lock is taken as).</summary>
        internal static readonly LockSpec All = new(LockAction.All, LockedNames.Empty);

        internal LockAction Action { get; } = action;

        internal LockedNames Fields { get; } = fields;

        /// <summary>The /P of the dictionary (Table 236), or null when it has none.</summary>
        internal int? P { get; } = p;
    }

    /// <summary>The attributes an annotation inherits through /Parent (§12.7.4.1), read once per dictionary.</summary>
    /// <param name="FieldType">The nearest /FT, or null.</param>
    /// <param name="V">The nearest /V (resolved), or null.</param>
    /// <param name="Lock">The nearest /Lock (resolved), or null.</param>
    /// <param name="Name">The fully qualified name ("" when nameless), or null when it is over the length caps.</param>
    private sealed record Inherited(CosName? FieldType, CosValue? V, CosValue? Lock, string? Name)
    {
        internal static readonly Inherited None = new(null, null, null, string.Empty);
    }

    /// <summary>Collects the signatures (each once) and their locks.</summary>
    private sealed class Builder(PdfDocumentReader reader)
    {
        private readonly Dictionary<CosDictionary, SignatureRef> _bySignature = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CosDictionary, Inherited> _inherited = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CosDictionary, LockSpec> _specByDictionary = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CosArray, LockedNames> _namesByArray = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CosArray, List<LockSpec>> _specsByReferences = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<(SignatureRef Owner, LockSpec Spec)> _lockKeys = new(OwnerAndSpecComparer.Instance);
        private readonly List<FieldLock> _locks = [];
        private readonly List<SignatureRef> _lockOwners = [];
        private readonly HashSet<SignatureRef> _lockOwnerSet = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SignatureRef, int> _lockP = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SignatureRef, int> _docMdpP = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CosArray, int?> _docMdpByReferences = new(ReferenceEqualityComparer.Instance);
        private bool _overflow;
        private long _nameBudget = FieldTree.MaxTotalNameLength;

        internal List<SignatureRef> Signatures { get; } = [];

        /// <summary>The locks found; past <see cref="MaxFieldLocks"/>, one lock of every field per signature that has a lock.</summary>
        internal List<FieldLock> Locks() =>
            _overflow ? _lockOwners.Select(owner => new FieldLock(LockAction.All, LockSpec.All.Fields, owner)).ToList() : _locks;

        /// <summary>The smallest /Lock /P of each signature that has one, in the order the signatures were found.</summary>
        internal List<LockPermission> LockPermissions() =>
            Signatures.Where(_lockP.ContainsKey).Select(s => new LockPermission(s, _lockP[s])).ToList();

        /// <summary>
        /// The smallest DocMDP /P of each signature's /Reference other than <paramref name="certification"/>, in the
        /// order the signatures were found.
        /// </summary>
        internal List<LockPermission> ReferenceDocMdp(SignatureRef? certification) =>
            Signatures.Where(s => !ReferenceEquals(s, certification) && _docMdpP.ContainsKey(s)).Select(s => new LockPermission(s, _docMdpP[s])).ToList();

        /// <summary>True when a usage rights signature of <paramref name="perms"/> does not grant form fill-in (see <see cref="UsageRightsDenyFillIn"/>).</summary>
        internal bool DeniesFillIn(CosDictionary perms)
        {
            foreach (var key in ProtectionKeys.UsageRights)
            {
                if (Resolve(perms.Get(key)) is not CosDictionary signature || Resolve(signature.Get(ProtectionKeys.Reference)) is not CosArray references)
                {
                    continue;
                }

                foreach (var item in references.Items)
                {
                    if (Resolve(item) is not CosDictionary reference
                        || !(IsMethod(reference, ProtectionKeys.UR3) || IsMethod(reference, ProtectionKeys.UR))
                        || Resolve(reference.Get(ProtectionKeys.TransformParams)) is not CosDictionary parameters)
                    {
                        continue;
                    }

                    if (Resolve(parameters.Get(ProtectionKeys.Form)) is not CosArray form
                        || !form.Items.Any(right => Resolve(right) is CosName name && name.Equals(ProtectionKeys.FillIn)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>The resolved value, or null when it is absent, null or a reference to nothing.</summary>
        internal CosValue? Resolve(CosValue? value)
        {
            if (value is null)
            {
                return null;
            }

            var resolved = reader.Resolve(value);
            return resolved is CosNull ? null : resolved;
        }

        /// <summary>
        /// Records the signature <paramref name="sigValue"/> (or finds the one already recorded) with the lock of its
        /// field's <paramref name="lockValue"/>, and, the first time, the locks of its /Reference FieldMDP entries.
        /// </summary>
        internal SignatureRef Add(CosDictionary sigValue, CosDictionary? fieldOrWidget, string? fieldName, CosValue? lockValue)
        {
            var known = _bySignature.TryGetValue(sigValue, out var signature);
            if (!known)
            {
                signature = new SignatureRef(sigValue, fieldOrWidget, fieldName);
                _bySignature.Add(sigValue, signature);
                Signatures.Add(signature);
            }

            // §12.7.5.5: a field's /Lock takes effect once the field is signed, which it is here; another field with
            // the same /V adds its own /Lock to the same signature.
            if (lockValue is not null)
            {
                AddLock(signature!, SpecOf(lockValue));
            }

            if (!known && ReferenceDocMdpP(sigValue) is { } docMdpP)
            {
                // §12.8.2.2: a DocMDP transform in the signature's own /Reference, wherever the signature is found.
                _docMdpP[signature!] = docMdpP;
            }

            if (!known)
            {
                // §12.8.2.4: the FieldMDP transforms the signature itself records. Once over the cap no detail is kept,
                // so the first spec only registers the owner (its lock of every field) and the rest are not walked.
                foreach (var spec in FieldMdpSpecs(sigValue))
                {
                    AddLock(signature!, spec);
                    if (_overflow)
                    {
                        break;
                    }
                }
            }

            return signature!;
        }

        /// <summary>
        /// Records the signature of a page annotation with an /FT /Sig and a dictionary /V (each read from the annotation
        /// or the nearest /Parent that has it). One already found through /Fields only gains the annotation's /Lock.
        /// </summary>
        internal void AddOrphan(CosDictionary widget)
        {
            var inherited = InheritedOf(widget);
            if (inherited.FieldType is { } fieldType && fieldType.Equals(FieldKeys.Sig) && inherited.V is CosDictionary sigValue)
            {
                Add(sigValue, widget, string.IsNullOrEmpty(inherited.Name) ? null : inherited.Name, inherited.Lock);
            }
        }

        /// <summary>
        /// The DocMDP /P of a certification signature (Table 257): the smallest over its /Reference DocMDP entries;
        /// the default when there is none.
        /// </summary>
        internal int DocMdpP(CosDictionary sigValue) => ReferenceDocMdpP(sigValue) ?? DefaultDocMdpP;

        /// <summary>
        /// The smallest /P of the DocMDP entries of a signature's /Reference, or null when it has none; read once per
        /// /Reference array.
        /// </summary>
        private int? ReferenceDocMdpP(CosDictionary sigValue)
        {
            if (Resolve(sigValue.Get(ProtectionKeys.Reference)) is not CosArray references)
            {
                return null;
            }

            if (_docMdpByReferences.TryGetValue(references, out var known))
            {
                return known;
            }

            int? p = null;
            foreach (var item in references.Items)
            {
                if (Resolve(item) is CosDictionary reference && IsMethod(reference, ProtectionKeys.DocMDP))
                {
                    var value = PermissionsOf(reference);
                    p = p is null ? value : Math.Min(p.Value, value);
                }
            }

            _docMdpByReferences.Add(references, p);
            return p;
        }

        /// <summary>One DocMDP entry's /P: the default when absent, 1 when present but not exactly 1, 2 or 3.</summary>
        private int PermissionsOf(CosDictionary reference)
        {
            var parameters = Resolve(reference.Get(ProtectionKeys.TransformParams));
            if (parameters is null)
            {
                return DefaultDocMdpP;
            }

            if (parameters is not CosDictionary dictionary)
            {
                return MalformedDocMdpP;
            }

            return PermissionsValue(dictionary) ?? DefaultDocMdpP;
        }

        /// <summary>
        /// The /P of a DocMDP transform parameters or a /Lock dictionary (Table 257, Table 236): null when absent, 1 when
        /// present but not exactly 1, 2 or 3.
        /// </summary>
        private int? PermissionsValue(CosDictionary dictionary) => Resolve(dictionary.Get(ProtectionKeys.P)) switch
        {
            null => null,
            CosInteger { Value: >= 1 and <= 3 } integer => (int)integer.Value,
            CosReal { Value: 1.0 or 2.0 or 3.0 } real => (int)real.Value,
            _ => MalformedDocMdpP,
        };

        private bool IsMethod(CosDictionary reference, CosName method) =>
            Resolve(reference.Get(ProtectionKeys.TransformMethod)) is CosName name && name.Equals(method);

        /// <summary>
        /// The distinct lock specifications of a signature's /Reference FieldMDP entries, read once per /Reference
        /// array; more than <see cref="MaxFieldLocks"/> of them collapse to the lock of every field.
        /// </summary>
        private List<LockSpec> FieldMdpSpecs(CosDictionary sigValue)
        {
            if (Resolve(sigValue.Get(ProtectionKeys.Reference)) is not CosArray references)
            {
                return [];
            }

            if (_specsByReferences.TryGetValue(references, out var cached))
            {
                return cached;
            }

            var specs = new List<LockSpec>();
            var distinct = new HashSet<LockSpec>(ReferenceEqualityComparer.Instance);
            foreach (var item in references.Items)
            {
                if (Resolve(item) is not CosDictionary reference || !IsMethod(reference, ProtectionKeys.FieldMDP))
                {
                    continue;
                }

                var parameters = Resolve(reference.Get(ProtectionKeys.TransformParams));
                var spec = parameters is null ? LockSpec.All : SpecOf(parameters);
                if (distinct.Add(spec))
                {
                    specs.Add(spec);
                    if (specs.Count > MaxFieldLocks)
                    {
                        // Over the cap on its own: no detail is kept for any signature (see AddLock).
                        specs = [LockSpec.All];
                        _overflow = true;
                        _locks.Clear();
                        _lockKeys.Clear();
                        break;
                    }
                }
            }

            _specsByReferences.Add(references, specs);
            return specs;
        }

        /// <summary>
        /// Adds one lock of <paramref name="owner"/>, once per distinct specification, up to the cap; its /P (kept apart,
        /// one per signature, so the cap never drops it) lowers the signature's permissions.
        /// </summary>
        private void AddLock(SignatureRef owner, LockSpec spec)
        {
            if (_lockOwnerSet.Add(owner))
            {
                _lockOwners.Add(owner);
            }

            if (spec.P is { } p)
            {
                _lockP[owner] = _lockP.TryGetValue(owner, out var known) ? Math.Min(known, p) : p;
            }

            if (_overflow || !_lockKeys.Add((owner, spec)))
            {
                return;
            }

            if (_locks.Count >= MaxFieldLocks)
            {
                // Past the cap no detail is kept: each owner gets the lock of every field (Locks).
                _overflow = true;
                _locks.Clear();
                _lockKeys.Clear();
                return;
            }

            _locks.Add(new FieldLock(spec.Action, spec.Fields, owner));
        }

        /// <summary>
        /// A lock or FieldMDP transform parameters dictionary (Table 236, Table 258), read once per dictionary. It is
        /// read conservatively: a value that is not a dictionary, a missing or unknown /Action, and an /Include or
        /// /Exclude without a /Fields array all lock every field. /Fields entries that are not text strings are skipped.
        /// </summary>
        private LockSpec SpecOf(CosValue value)
        {
            if (value is not CosDictionary parameters)
            {
                return LockSpec.All;
            }

            if (_specByDictionary.TryGetValue(parameters, out var known))
            {
                return known;
            }

            var action = Resolve(parameters.Get(ProtectionKeys.Action)) as CosName;
            var kind = action is null ? LockAction.All
                : action.Equals(ProtectionKeys.Include) ? LockAction.Include
                : action.Equals(ProtectionKeys.Exclude) ? LockAction.Exclude
                : LockAction.All;
            var p = PermissionsValue(parameters);
            var spec = kind != LockAction.All && Resolve(parameters.Get(FieldKeys.Fields)) is CosArray fields
                ? new LockSpec(kind, NamesOf(fields), p)
                : p is null ? LockSpec.All : new LockSpec(LockAction.All, LockedNames.Empty, p);
            _specByDictionary.Add(parameters, spec);
            return spec;
        }

        /// <summary>The text strings of a /Fields array, decoded (and put in a set) once per array.</summary>
        private LockedNames NamesOf(CosArray fields)
        {
            if (_namesByArray.TryGetValue(fields, out var known))
            {
                return known;
            }

            var names = new List<string>();
            foreach (var item in fields.Items)
            {
                if (Resolve(item) is CosString name)
                {
                    names.Add(PdfText.Decode(name));
                }
            }

            var locked = new LockedNames(names);
            _namesByArray.Add(fields, locked);
            return locked;
        }

        /// <summary>
        /// The inherited attributes of <paramref name="start"/>: /FT, /V and /Lock from the nearest dictionary of the
        /// /Parent chain that has them, and the full name. The walk is iterative and stops at a root, at a dictionary
        /// already computed, or at a cycle; it has no depth limit, since each dictionary's result is remembered and so
        /// computed once (a depth limit would make the result depend on where a walk started). Of a walk cut by a cycle
        /// only the dictionaries up to the cycle's entry are remembered: the others would see the rest of the cycle on a
        /// walk of their own.
        /// </summary>
        private Inherited InheritedOf(CosDictionary start)
        {
            if (_inherited.TryGetValue(start, out var memo))
            {
                return memo;
            }

            var chain = new List<CosDictionary>();
            var onChain = new HashSet<CosDictionary>(ReferenceEqualityComparer.Instance);
            Inherited? above = null;

            // How many dictionaries of the chain (from the start) may be remembered: all of a walk that ends at a root.
            var remembered = int.MaxValue;
            for (var dict = start; dict is not null;)
            {
                if (_inherited.TryGetValue(dict, out above))
                {
                    break;
                }

                if (!onChain.Add(dict))
                {
                    // Cut by a cycle: the dictionaries up to the one the cycle comes back to walk exactly this chain on
                    // their own; the later ones would see the earlier part of the cycle too.
                    remembered = chain.IndexOf(dict) + 1;
                    break;
                }

                chain.Add(dict);
                dict = Resolve(dict.Get(FieldKeys.Parent)) as CosDictionary;
            }

            var current = above ?? Inherited.None;
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                var dict = chain[i];
                current = new Inherited(
                    Resolve(dict.Get(FieldKeys.FT)) as CosName ?? current.FieldType,
                    Resolve(dict.Get(FieldKeys.V)) ?? current.V,
                    Resolve(dict.Get(ProtectionKeys.Lock)) ?? current.Lock,
                    FullName(dict, current.Name));

                // A walk cut by a cycle did not find the own result of the dictionaries after the cycle's entry
                // (A -> B -> A walked from A leaves B without A's attributes): only those whose own walk this was are
                // remembered.
                if (i < remembered)
                {
                    _inherited[dict] = current;
                }
            }

            return current;
        }

        /// <summary>
        /// The parent's full name extended by the dictionary's /T (§12.7.4.2); null past the name caps of the field tree
        /// (one partial name, one full name, and all full names built here together).
        /// </summary>
        private string? FullName(CosDictionary dict, string? parent)
        {
            if (parent is null)
            {
                return null;
            }

            var partial = Resolve(dict.Get(FieldKeys.T)) switch
            {
                CosString s => PdfText.Decode(s),
                CosName n => n.Value,
                _ => string.Empty,
            };
            if (partial.Length == 0)
            {
                return parent;
            }

            var length = parent.Length == 0 ? partial.Length : parent.Length + 1 + partial.Length;
            if (partial.Length > FieldTree.MaxPartialNameLength || length > FieldTree.MaxFullNameLength || (_nameBudget -= length) < 0)
            {
                return null;
            }

            return parent.Length == 0 ? partial : string.Concat(parent, ".", partial);
        }
    }

    /// <summary>
    /// Compares (owner, specification) pairs as locks: the same owner (by reference), the same action and the same names
    /// list (by reference, one per /Fields array). Two lock dictionaries that differ only in /P are one lock; their /P
    /// values are kept apart (see AddLock).
    /// </summary>
    private sealed class OwnerAndSpecComparer : IEqualityComparer<(SignatureRef Owner, LockSpec Spec)>
    {
        internal static readonly OwnerAndSpecComparer Instance = new();

        public bool Equals((SignatureRef Owner, LockSpec Spec) x, (SignatureRef Owner, LockSpec Spec) y) =>
            ReferenceEquals(x.Owner, y.Owner) && x.Spec.Action == y.Spec.Action && ReferenceEquals(x.Spec.Fields, y.Spec.Fields);

        public int GetHashCode((SignatureRef Owner, LockSpec Spec) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Owner), obj.Spec.Action, RuntimeHelpers.GetHashCode(obj.Spec.Fields));
    }
}
