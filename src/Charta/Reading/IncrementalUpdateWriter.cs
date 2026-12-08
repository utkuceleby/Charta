using Charta.Cos;

namespace Charta.Reading;

/// <summary>
/// Saves an opened document as an incremental update (ISO 32000-2 §7.5.6): the original bytes are kept as an exact
/// prefix and only the objects in <see cref="PdfDocumentReader.ChangedObjects"/> are appended, followed by a new
/// cross-reference section whose trailer links back with /Prev. Byte ranges covered by existing digital signatures
/// and usage-rights signatures therefore stay valid. The reader's own object graph is never modified.
/// </summary>
/// <remarks>
/// Each changed object keeps its number and the generation its current cross-reference entry gives it; an object
/// that was packed in an object stream (§7.5.7) is written as an ordinary indirect object with generation 0, and its
/// new type-1 entry supersedes the old type-2 one. Added objects use generation 0. References are not renumbered.
/// The new section has the style of the newest one in the file: a classic table after a classic table, a
/// cross-reference stream (§7.5.8) after a stream or a hybrid section. An encrypted file stays encrypted with its own
/// security handler, following the rules of <see cref="EncryptionSymmetricCopier"/>; the /Encrypt dictionary and the
/// objects it refers to are written in the clear. A file whose cross-reference was rebuilt or shifted by the reader
/// cannot be updated in place, because the appended offsets would not match the original section. Objects added in this
/// session that nothing written reaches are left out (see <see cref="WrittenObjects"/>).
/// </remarks>
internal static class IncrementalUpdateWriter
{
    private static readonly CosName EncryptKey = CosName.Get("Encrypt");

    /// <summary>
    /// Previous-trailer keys that are not carried into the update's trailer (ISO 32000-2 §7.5.6): those the new
    /// section sets itself (/Prev, /Size, /ID), the hybrid pointer /XRefStm, which describes only the old section, and
    /// the keys of a cross-reference stream's own stream dictionary (§7.5.8.2 and Table 5).
    /// </summary>
    private static readonly HashSet<CosName> SectionKeys =
    [
        CosNames.Prev, CosName.Get("XRefStm"), CosNames.Size, CosNames.Id,
        CosNames.Type, CosNames.W, CosNames.Index, CosNames.Filter, CosName.Get("DecodeParms"), CosNames.Length,
        CosNames.F, CosName.Get("FFilter"), CosName.Get("FDecodeParms"), CosName.Get("DL"),
    ];

    /// <summary>
    /// Writes the original bytes and the update. <paramref name="overrides"/> (see <see cref="WriteOverrides"/>) gives
    /// values written in place of some indirect objects for this write only; each is appended as a changed object,
    /// whether or not it is in <see cref="PdfDocumentReader.ChangedObjects"/>, after the changed objects.
    /// </summary>
    public static void Write(PdfDocumentReader document, Stream output, IReadOnlyDictionary<CosReference, CosValue>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        if (!document.CanSaveIncrementally)
        {
            throw new InvalidOperationException("incremental save requires an intact cross-reference");
        }

        var byNumber = WriteOverrides.Normalize(document, overrides);
        var numbers = WrittenNumbers(document, byNumber);
        var original = document.OriginalBytes.Span;
        output.Write(original);
        if (numbers.Count == 0)
        {
            output.Flush();
            return;
        }

        // The update must start on a line of its own, even after a missing final EOL or trailing garbage.
        long position = original.Length;
        if (original.Length == 0 || original[^1] is not ((byte)'\n' or (byte)'\r'))
        {
            output.WriteByte((byte)'\n');
            position++;
        }

        var plainObjects = EncryptReachable(document);
        var copier = new EncryptionSymmetricCopier(document, static (reference, _) => reference);
        var existingSize = document.Xref.Entries.Count == 0 ? 0L : document.Xref.Entries.Keys.Max() + 1L;

        // The next number (the /Size, and a cross-reference stream's own number) follows the highest added object that is
        // written: skipped added objects above it are not declared.
        var nextNumber = numbers.Where(document.IsAddedObject).Select(n => n + 1).Append(document.OpenedNextObjectNumber).Max();
        using var writer = new PdfWriter(output, PdfWriterOptions.Default, position, nextNumber)
        {
            Encryptor = document.Security,
            ExistingSize = existingSize,
        };
        foreach (var number in numbers)
        {
            var source = WrittenValue(document, byNumber, number);
            var value = copier.Copy(source, plainObjects.Contains(number));
            writer.WriteObject(new CosReference(number, Generation(document, number)), value);
        }

        // Every other key of the previous trailer is kept (/Root, /Info, /Encrypt and any private keys). Trailer values
        // are not part of any indirect object, so they are never encrypted.
        var trailer = new CosDictionary();
        foreach (var (key, value) in document.Trailer.Entries)
        {
            if (!SectionKeys.Contains(key) && value is not CosNull)
            {
                trailer[key] = copier.Copy(value, plain: true);
            }
        }

        // An encrypted file keeps its /ID[0] even when it is empty: the R2–R4 file key depends on it (§7.6.4.3.2).
        var fileId0 = document.FileId0.Length > 0 || document.Security is not null ? document.FileId0 : null;
        var asStream = document.Xref.LastSectionIsStream || document.Trailer.ContainsKey(CosName.Get("XRefStm"));
        writer.WriteIncrementalXref(trailer, document.Xref.LastXrefOffset, asStream, fileId0);
    }

    /// <summary>
    /// The objects <see cref="Write"/> appends for <paramref name="overrides"/>, in the order it writes them (see
    /// <see cref="WrittenNumbers(PdfDocumentReader, Dictionary{int, CosValue})"/>). Throws like <see cref="Write"/> for
    /// an invalid override.
    /// </summary>
    internal static IReadOnlyList<CosReference> WrittenObjects(PdfDocumentReader document, IReadOnlyDictionary<CosReference, CosValue>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        return [.. WrittenNumbers(document, WriteOverrides.Normalize(document, overrides)).Select(n => new CosReference(n, Generation(document, n)))];
    }

    /// <summary>
    /// The numbers of the objects the update appends: the changed objects in first-touched order, then the overridden
    /// ones that are not among them, by number. An object added in this session (<see cref="PdfDocumentReader.IsAddedObject"/>)
    /// is kept only when <see cref="ReachableAddedObjects"/> reaches it from the trailer or from the value written for
    /// an object of the file (a changed object, or its override); an added object nothing reaches any more, such as an
    /// intermediate value of an earlier save in the same session, is not written, and its number is a gap that the
    /// cross-reference subsections step over.
    /// </summary>
    private static List<int> WrittenNumbers(PdfDocumentReader document, Dictionary<int, CosValue> byNumber)
    {
        var numbers = document.ChangedObjects.Select(r => r.ObjectNumber).ToList();
        var changed = numbers.ToHashSet();
        numbers.AddRange(byNumber.Keys.Where(n => !changed.Contains(n)).Order());
        if (!numbers.Exists(document.IsAddedObject))
        {
            return numbers;
        }

        var roots = numbers.Where(n => !document.IsAddedObject(n)).Select(n => WrittenValue(document, byNumber, n)).Prepend(document.Trailer);
        var reached = ReachableAddedObjects(document, byNumber, roots);
        numbers.RemoveAll(n => document.IsAddedObject(n) && !reached.Contains(n));
        return numbers;
    }

    /// <summary>
    /// The value an update writes for object <paramref name="number"/>: its override in <paramref name="byNumber"/>
    /// (see <see cref="WriteOverrides.Normalize"/>), else the reader's current value.
    /// </summary>
    internal static CosValue WrittenValue(PdfDocumentReader document, IReadOnlyDictionary<int, CosValue> byNumber, int number) =>
        byNumber.TryGetValue(number, out var replacement) ? replacement : document.GetObject(new CosReference(number));

    /// <summary>
    /// The added objects (<see cref="PdfDocumentReader.IsAddedObject"/>) that <paramref name="roots"/> reach through
    /// added objects only, each taken with the value an update writes for it (<see cref="WrittenValue"/>): an object of
    /// the file is not entered (unless it is a root, what an unchanged one refers to is not written), and an added number
    /// that is neither changed nor overridden has no value. The walk is iterative and enters each object once. This is
    /// the one reachability rule of incremental updates: <see cref="Write"/> keeps exactly these added objects, and a
    /// caller that checks what an update writes (the filler's protected-change check) walks the same way.
    /// </summary>
    internal static HashSet<int> ReachableAddedObjects(PdfDocumentReader document, IReadOnlyDictionary<int, CosValue> byNumber, IEnumerable<CosValue> roots)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(byNumber);
        ArgumentNullException.ThrowIfNull(roots);
        var changed = document.ChangedObjects.Select(r => r.ObjectNumber).ToHashSet();
        var reached = new HashSet<int>();
        var pending = new Stack<CosValue>(roots);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case CosReference reference:
                    var target = reference.ObjectNumber;
                    if (document.IsAddedObject(target) && (changed.Contains(target) || byNumber.ContainsKey(target)) && reached.Add(target))
                    {
                        pending.Push(WrittenValue(document, byNumber, target));
                    }

                    break;
                case CosArray array:
                    foreach (var item in array.Items)
                    {
                        pending.Push(item);
                    }

                    break;
                case CosDictionary dictionary:
                    foreach (var (_, item) in dictionary.Entries)
                    {
                        pending.Push(item);
                    }

                    break;
                case CosStream stream:
                    pending.Push(stream.Dictionary);
                    break;
            }
        }

        return reached;
    }

    /// <summary>
    /// The generation of the current cross-reference entry: an in-file object's own, a free entry's next
    /// generation, and 0 for an object stream member or a number without an entry (an added object).
    /// </summary>
    private static int Generation(PdfDocumentReader document, int number) =>
        document.Xref.Entries.TryGetValue(number, out var entry) && entry.Kind != XrefEntryKind.InObjectStream
            ? (int)Math.Clamp(entry.GenerationOrIndex, 0, PdfObjectParser.MaxGeneration)
            : 0;

    /// <summary>
    /// Numbers of the indirect objects reachable from the trailer /Encrypt (the dictionary itself included). The
    /// reader reads them in the clear to authenticate, so they are written in the clear. Empty for an unencrypted file.
    /// </summary>
    private static HashSet<int> EncryptReachable(PdfDocumentReader document)
    {
        var reached = new HashSet<int>();
        if (document.Security is null || document.Trailer.Get(EncryptKey) is not { } start)
        {
            return reached;
        }

        // Iterative walk: no recursion across objects, and each object is visited once.
        var pending = new Stack<CosValue>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case CosReference reference:
                    if (reached.Add(reference.ObjectNumber))
                    {
                        pending.Push(document.GetObject(reference));
                    }

                    break;
                case CosArray array:
                    foreach (var item in array.Items)
                    {
                        pending.Push(item);
                    }

                    break;
                case CosDictionary dictionary:
                    foreach (var (_, item) in dictionary.Entries)
                    {
                        pending.Push(item);
                    }

                    break;
                case CosStream stream:
                    pending.Push(stream.Dictionary);
                    break;
            }
        }

        return reached;
    }
}
