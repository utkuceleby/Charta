using Charta.Cos;
using Charta.Reading;

namespace Charta.PDFFiller.Saving;

/// <summary>
/// Removes the flattened widgets from the structure tree of a tagged document (ISO 32000-2 §14.7): every
/// object reference (/OBJR, §14.7.5.3) whose /Obj is one of them leaves the /K of its structure element, and each
/// widget's /StructParent key leaves the /ParentTree number tree (§7.9.7, its /Nums and /Kids; a leaf that keeps keys
/// gets its /Limits recomputed). So no reference to a removed widget is left (it would otherwise be written as an
/// orphan). The drawn content is not re-tagged; that is deferred. The edits are save-scoped copies
/// (<see cref="SaveOverrides"/>). The walk visits each dictionary and walks each array once (a shared or cyclic /K, /Kids
/// or /Nums array costs its items once), at most <see cref="MaxDepth"/> deep and <see cref="MaxVisits"/> nodes and array
/// items in all; past either limit the rest is left as it is, with an
/// <see cref="FormDiagnosticCode.ObjectSkipped"/> diagnostic.
/// </summary>
internal static class StructureTreeCleaner
{
    /// <summary>The deepest structure (or number tree) nesting walked.</summary>
    internal const int MaxDepth = 256;

    /// <summary>The most structure and number tree nodes, and array items, walked in one save.</summary>
    internal const int MaxVisits = 1_000_000;

    private static readonly CosName StructTreeRoot = CosName.Get("StructTreeRoot");
    private static readonly CosName StructParent = CosName.Get("StructParent");
    private static readonly CosName ParentTree = CosName.Get("ParentTree");
    private static readonly CosName K = CosName.Get("K");
    private static readonly CosName Obj = CosName.Get("Obj");
    private static readonly CosName Nums = CosName.Get("Nums");
    private static readonly CosName Limits = CosName.Get("Limits");

    /// <summary>Removes the references to <paramref name="widgets"/> from the output's structure tree.</summary>
    internal static void Clean(PdfDocumentReader reader, IEnumerable<CosDictionary> widgets, SaveOverrides overrides, List<FormDiagnostic> diagnostics)
    {
        var rootRaw = reader.Catalog.Get(StructTreeRoot);
        if (rootRaw is null || reader.Resolve(rootRaw) is not CosDictionary root)
        {
            return;
        }

        var gone = new HashSet<CosDictionary>(widgets, ReferenceEqualityComparer.Instance);
        var keys = new HashSet<long>();
        foreach (var widget in gone)
        {
            if (reader.Resolve(widget.Get(StructParent) ?? CosNull.Instance) is CosInteger key)
            {
                keys.Add(key.Value);
            }
        }

        var walker = new Walker(reader, gone, keys, overrides);
        CosDictionary? copy = null;
        if (root.Get(K) is { } kRaw)
        {
            var next = walker.Kid(kRaw, 0);
            if (!ReferenceEquals(next, kRaw))
            {
                copy = SaveOverrides.Copy(root);
                SetOrRemove(copy, K, next);
            }
        }

        if (keys.Count > 0 && root.Get(ParentTree) is { } treeRaw)
        {
            var next = walker.NumberTree(treeRaw, 0);
            if (!ReferenceEquals(next, treeRaw))
            {
                copy ??= SaveOverrides.Copy(root);
                copy[ParentTree] = next;
            }
        }

        if (copy is not null && !ReferenceEquals(overrides.Commit(rootRaw, copy), rootRaw))
        {
            overrides.SetCatalogEntry(StructTreeRoot, copy);
        }

        if (walker.Truncated)
        {
            diagnostics.Add(new FormDiagnostic(
                FormDiagnosticCode.ObjectSkipped,
                null,
                $"The structure tree is nested deeper than {MaxDepth} levels or has more than {MaxVisits} nodes and array items; the rest of it was left as it is, so it may still refer to flattened widgets."));
        }
    }

    private static void SetOrRemove(CosDictionary dict, CosName key, CosValue? value)
    {
        if (value is null)
        {
            dict.Remove(key);
        }
        else
        {
            dict[key] = value;
        }
    }

    private sealed class Walker(PdfDocumentReader reader, HashSet<CosDictionary> gone, HashSet<long> keys, SaveOverrides overrides)
    {
        private readonly HashSet<CosValue> _visited = new(ReferenceEqualityComparer.Instance);

        /// <summary>The rebuilt value of each /K or /Kids array walked (null: unchanged), so a shared array is walked once.</summary>
        private readonly Dictionary<CosArray, CosArray?> _arrays = new(ReferenceEqualityComparer.Instance);

        /// <summary>The filtered value (null: unchanged) and kept keys of each /Nums array walked.</summary>
        private readonly Dictionary<CosArray, (CosArray? Filtered, List<long> Remaining)> _nums = new(ReferenceEqualityComparer.Instance);

        private long _visits;

        /// <summary>True when a limit cut the walk short.</summary>
        internal bool Truncated { get; private set; }

        /// <summary>
        /// What a /K value (a structure element, an /OBJR or /MCR dictionary, a marked-content id or an array of them)
        /// becomes: null when it is an /OBJR of a removed widget, the value itself when unchanged (or indirect and
        /// overridden), else an edited copy.
        /// </summary>
        internal CosValue? Kid(CosValue raw, int depth)
        {
            var value = reader.Resolve(raw);
            if (value is CosDictionary objr && objr.Get(Obj) is { } target && !objr.ContainsKey(CosNames.S))
            {
                // An object reference (§14.7.5.3): it goes with its widget.
                return reader.Resolve(target) is CosDictionary dict && gone.Contains(dict) ? null : raw;
            }

            if (value is CosArray array)
            {
                return Walked(array, depth, Array) is { } rebuilt ? overrides.Commit(raw, rebuilt) : raw;
            }

            if (value is not CosDictionary element || !Enter(element, depth) || element.Get(K) is not { } kRaw)
            {
                return raw;
            }

            var next = Kid(kRaw, depth + 1);
            if (ReferenceEquals(next, kRaw))
            {
                return raw;
            }

            var copy = SaveOverrides.Copy(element);
            SetOrRemove(copy, K, next);
            return overrides.Commit(raw, copy);
        }

        /// <summary>
        /// The number tree node without the removed keys in its /Nums (and in its /Kids, recursively): the node itself
        /// when unchanged (or indirect and overridden), else an edited copy.
        /// </summary>
        internal CosValue NumberTree(CosValue raw, int depth)
        {
            if (reader.Resolve(raw) is not CosDictionary node || !Enter(node, depth))
            {
                return raw;
            }

            CosDictionary? copy = null;
            var numsRaw = node.Get(Nums);
            if (numsRaw is not null && reader.Resolve(numsRaw) is CosArray nums && FilteredNums(nums, depth) is { Filtered: { } filtered } result)
            {
                if (numsRaw is CosReference numsReference)
                {
                    overrides.Set(numsReference, filtered);
                }
                else
                {
                    copy = SaveOverrides.Copy(node);
                    copy[Nums] = filtered;
                }

                if (node.ContainsKey(Limits) && result.Remaining.Count > 0)
                {
                    copy ??= SaveOverrides.Copy(node);
                    copy[Limits] = CosArray.OfIntegers(result.Remaining.Min(), result.Remaining.Max());
                }
            }

            var kidsRaw = node.Get(CosNames.Kids);
            if (kidsRaw is not null && reader.Resolve(kidsRaw) is CosArray kids && Walked(kids, depth, NumberTreeKids) is { } rebuilt)
            {
                if (kidsRaw is CosReference kidsReference)
                {
                    overrides.Set(kidsReference, rebuilt);
                }
                else
                {
                    copy ??= SaveOverrides.Copy(node);
                    copy[CosNames.Kids] = rebuilt;
                }
            }

            return copy is null ? raw : overrides.Commit(raw, copy);
        }

        /// <summary>
        /// The rebuilt <paramref name="array"/> (null: unchanged), walked by <paramref name="walk"/> the first time only: a
        /// shared or cyclic array costs its items once. Its items count toward <see cref="MaxVisits"/>.
        /// </summary>
        private CosArray? Walked(CosArray array, int depth, Func<CosArray, int, CosArray?> walk)
        {
            if (_arrays.TryGetValue(array, out var known))
            {
                return known;
            }

            if (!EnterArray(array, depth))
            {
                return null;
            }

            // Marked before the walk, so an array that (through its items) contains itself is not walked again.
            _arrays[array] = null;
            var rebuilt = walk(array, depth);
            _arrays[array] = rebuilt;
            return rebuilt;
        }

        private CosArray? Array(CosArray array, int depth)
        {
            List<CosValue>? kept = null;
            for (var i = 0; i < array.Items.Count; i++)
            {
                var item = array.Items[i];
                var next = Kid(item, depth + 1);
                if (kept is null && ReferenceEquals(next, item))
                {
                    continue;
                }

                kept ??= [.. array.Items.Take(i)];
                if (next is not null)
                {
                    kept.Add(next);
                }
            }

            return kept is null ? null : new CosArray([.. kept]);
        }

        private CosArray? NumberTreeKids(CosArray kids, int depth)
        {
            List<CosValue>? rebuilt = null;
            for (var i = 0; i < kids.Items.Count; i++)
            {
                var kid = kids.Items[i];
                var next = NumberTree(kid, depth + 1);
                if (rebuilt is null && ReferenceEquals(next, kid))
                {
                    continue;
                }

                rebuilt ??= [.. kids.Items.Take(i)];
                rebuilt.Add(next);
            }

            return rebuilt is null ? null : new CosArray([.. rebuilt]);
        }

        /// <summary>The /Nums pairs whose key is not removed (null: none is), with the kept keys; each array is filtered once.</summary>
        private (CosArray? Filtered, List<long> Remaining)? FilteredNums(CosArray nums, int depth)
        {
            if (_nums.TryGetValue(nums, out var known))
            {
                return known;
            }

            if (!EnterArray(nums, depth))
            {
                return null;
            }

            var remaining = new List<long>();
            var kept = new List<CosValue>(nums.Count);
            var changed = false;
            for (var i = 0; i + 1 < nums.Items.Count; i += 2)
            {
                if (reader.Resolve(nums.Items[i]) is CosInteger key)
                {
                    if (keys.Contains(key.Value))
                    {
                        changed = true;
                        continue;
                    }

                    remaining.Add(key.Value);
                }

                kept.Add(nums.Items[i]);
                kept.Add(nums.Items[i + 1]);
            }

            var result = (changed ? new CosArray([.. kept]) : null, remaining);
            _nums[nums] = result;
            return result;
        }

        /// <summary>Counts a visit; false (and the walk cut, reported) past a limit, and for a node already visited.</summary>
        private bool Enter(CosValue node, int depth)
        {
            if (depth >= MaxDepth || _visits >= MaxVisits)
            {
                Truncated = true;
                return false;
            }

            _visits++;
            return _visited.Add(node);
        }

        /// <summary>Counts an array's items as visits; false (and the walk cut, reported) when that passes a limit.</summary>
        private bool EnterArray(CosArray array, int depth)
        {
            if (depth >= MaxDepth || _visits + array.Count > MaxVisits)
            {
                Truncated = true;
                return false;
            }

            _visits += array.Count;
            return true;
        }
    }
}
