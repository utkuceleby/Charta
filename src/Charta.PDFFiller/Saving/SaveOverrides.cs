using Charta.Cos;
using Charta.Reading;

namespace Charta.PDFFiller.Saving;

/// <summary>
/// The edits one save makes to its output only: /XFA and /NeedAppearances removed from /AcroForm, /UR3 and /UR removed
/// from the catalog's /Perms, and the page, field-tree and structure-tree copies of a flattening
/// (<see cref="Flattener"/>).
/// <para>
/// They never touch the session's object graph, so a later save of the same form still sees the document as it was
/// opened and filled (its protection, its XFA). Each edit is made on a copy of the dictionary's nearest indirect owner
/// (the /AcroForm or /Perms object, else the catalog), and the copies go to the writers as write-time overrides
/// (<see cref="WriteOverrides"/>, ISO 32000-2 §7.3.10).
/// </para>
/// <para>
/// The one case with no object to override is a catalog written directly in the trailer's /Root: its entries are edited
/// in place for the write and put back by <see cref="Restore"/>, which the caller runs in a finally after the writer.
/// </para>
/// </summary>
internal sealed class SaveOverrides(PdfDocumentReader reader)
{
    private static readonly CosName AcroForm = CosName.Get("AcroForm");

    private readonly Dictionary<CosReference, CosValue> _values = [];
    private readonly Dictionary<CosName, CosDictionary> _entries = [];
    private CosDictionary? _catalog;

    /// <summary>For a direct catalog: its entries, in order, as they were before the first edit.</summary>
    private List<KeyValuePair<CosName, CosValue>>? _original;

    /// <summary>The overrides for the writers: owner reference to its edited copy.</summary>
    internal IReadOnlyDictionary<CosReference, CosValue> Values => _values;

    /// <summary>Removes <paramref name="key"/> from /AcroForm in the output; nothing happens when it has no such entry.</summary>
    internal void RemoveFromAcroForm(CosName key) => RemoveFromCatalogEntry(AcroForm, [key]);

    /// <summary>Sets <paramref name="key"/> of /AcroForm in the output; nothing happens when the catalog has no /AcroForm dictionary.</summary>
    internal void SetInAcroForm(CosName key, CosValue value)
    {
        if (EntryCopy(AcroForm, null) is { } copy)
        {
            copy[key] = value;
        }
    }

    /// <summary>Removes /AcroForm (and with it /XFA, /DR and every other entry) from the output's catalog.</summary>
    internal void RemoveAcroForm() => RemoveCatalogEntry(AcroForm);

    /// <summary>Writes <paramref name="value"/> in place of the indirect object <paramref name="reference"/> in the output.</summary>
    internal void Set(CosReference reference, CosValue value) => _values[reference] = value;

    /// <summary>
    /// Puts an edited copy where the output needs it: an indirect <paramref name="raw"/> (the value its holder has) is its
    /// own owner, so <paramref name="edited"/> is written in its place and the holder, which still refers to it, is
    /// unchanged (<paramref name="raw"/> is returned). A direct one is part of its holder, so the holder's copy must take
    /// <paramref name="edited"/> (which is returned).
    /// </summary>
    internal CosValue Commit(CosValue raw, CosValue edited)
    {
        if (raw is CosReference reference)
        {
            Set(reference, edited);
            return raw;
        }

        return edited;
    }

    /// <summary>
    /// Removes the usage rights (/UR3, and the legacy /UR) from /Perms in the output, and /Perms itself when nothing else
    /// is left in it (§12.8.2.3).
    /// </summary>
    internal void RemoveUsageRights(IReadOnlyList<CosName> keys)
    {
        if (RemoveFromCatalogEntry(ProtectionKeys.Perms, keys) is { Count: 0 })
        {
            RemoveCatalogEntry(ProtectionKeys.Perms);
        }
    }

    /// <summary>
    /// Puts back the entries of a direct catalog that this save edited in place (nothing to do for an indirect catalog,
    /// whose edits are on copies), so the session's graph is as it was before the save.
    /// </summary>
    internal void Restore()
    {
        if (_original is null)
        {
            return;
        }

        var catalog = reader.Catalog;
        foreach (var (key, _) in catalog.Entries.ToList())
        {
            catalog.Remove(key);
        }

        foreach (var (key, value) in _original)
        {
            catalog[key] = value;
        }

        _original = null;
    }

    /// <summary>A shallow copy: the entries' values are shared with the original.</summary>
    internal static CosDictionary Copy(CosDictionary source)
    {
        var copy = new CosDictionary();
        foreach (var (key, value) in source.Entries)
        {
            copy[key] = value;
        }

        return copy;
    }

    /// <summary>
    /// The output's copy of the catalog dictionary <paramref name="entry"/> with <paramref name="keys"/> removed; null
    /// (and no copy) when the entry is not a dictionary or has none of the keys.
    /// </summary>
    private CosDictionary? RemoveFromCatalogEntry(CosName entry, IReadOnlyList<CosName> keys)
    {
        var copy = EntryCopy(entry, keys);
        if (copy is null)
        {
            return null;
        }

        foreach (var key in keys)
        {
            copy.Remove(key);
        }

        return copy;
    }

    /// <summary>
    /// The output's copy of the catalog's <paramref name="entry"/> dictionary, created on first use when it has one of
    /// <paramref name="keys"/> (or, with <paramref name="keys"/> null, whenever it is a dictionary).
    /// </summary>
    private CosDictionary? EntryCopy(CosName entry, IReadOnlyList<CosName>? keys)
    {
        if (_entries.TryGetValue(entry, out var known))
        {
            return known;
        }

        var raw = reader.Catalog.Get(entry);
        if (raw is null || reader.Resolve(raw) is not CosDictionary current || (keys is not null && !keys.Any(current.ContainsKey)))
        {
            return null;
        }

        var copy = Copy(current);
        if (raw is CosReference reference)
        {
            // An indirect dictionary is its own owner: its copy is written in its place.
            _values[reference] = copy;
        }
        else
        {
            // A direct one is part of the catalog: the catalog's copy holds the edited copy.
            SetCatalogEntry(entry, copy);
        }

        _entries[entry] = copy;
        return copy;
    }

    /// <summary>Sets <paramref name="key"/> of the output's catalog.</summary>
    internal void SetCatalogEntry(CosName key, CosValue value) => Catalog()[key] = value;

    private void RemoveCatalogEntry(CosName key) => Catalog().Remove(key);

    /// <summary>
    /// The output's copy of the catalog, written in place of the trailer's /Root. A direct /Root (which §7.5.5 does not
    /// allow, but the reader accepts) has no object to override, so the catalog dictionary itself is edited then.
    /// </summary>
    private CosDictionary Catalog()
    {
        if (_catalog is null)
        {
            if (reader.CatalogReference is { } root)
            {
                _catalog = Copy(reader.Catalog);
                _values[root] = _catalog;
            }
            else
            {
                _catalog = reader.Catalog;
                _original = [.. _catalog.Entries];
            }
        }

        return _catalog;
    }
}
