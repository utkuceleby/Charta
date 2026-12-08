using Charta.Cos;
using Charta.Encryption;

namespace Charta.Reading;

/// <summary>
/// Opens an existing PDF and resolves its indirect objects (ISO 32000-2 §7.5), including objects packed
/// in object streams (§7.5.7). Encrypted files are decrypted with the standard security handler (§7.6.4) as
/// objects load. Malformed input throws only <see cref="PdfFormatException"/>; a wrong password throws only
/// <see cref="PdfPasswordException"/>.
/// </summary>
internal sealed class PdfDocumentReader : IDisposable
{
    private const int MaxReferenceChain = 32;
    private const int MaxLengthDepth = 32;
    private const int MaxNesting = 64;
    private const int HeaderWindow = 1024;
    private int _lengthDepth;
    private int _nesting;
    private bool _rebuilt;
    private bool _handlerRejected;
    private int _encryptObjectNumber = -1;

    private readonly byte[] _bytes;
    private readonly ReadBudget _budget;
    private readonly PdfObjectParser _parser;
    private readonly List<PdfReadDiagnostic> _diagnostics = [];
    private readonly Dictionary<int, CosValue> _cache = [];
    private readonly HashSet<int> _loading = [];
    private readonly LruCache<int, ObjectStreamContents> _objectStreams;
    private readonly LruCache<CosStream, byte[]> _decodedStreams;
    private readonly List<CosReference> _changed = [];
    private readonly HashSet<int> _changedNumbers = [];
    private IReadOnlyList<PdfPageInfo>? _pages;
    private Dictionary<(int Number, int Generation), long>? _scannedOffsets;
    private CrossReference _xref;
    private HashSet<int>? _objectStreamContainers;
    private bool _disposed;

    private PdfDocumentReader(byte[] bytes, ReadBudget budget)
    {
        _bytes = bytes;
        _budget = budget;
        _objectStreams = new LruCache<int, ObjectStreamContents>(budget.MaxRetainedObjectStreamBytes);
        _decodedStreams = new LruCache<CosStream, byte[]>(budget.MaxCachedDecodedBytes, ReferenceEqualityComparer.Instance);
        _parser = new PdfObjectParser(bytes) { StreamLengthCorrected = OnStreamLengthCorrected };
        Xref = LoadCrossReference();
    }

    /// <summary>The merged cross-reference data.</summary>
    public CrossReference Xref
    {
        get => _xref;
        [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(_xref))]
        private set
        {
            _xref = value;
            _objectStreamContainers = null; // rebuilt from the new entries on first use
        }
    }

    /// <summary>The newest trailer dictionary.</summary>
    public CosDictionary Trailer => Xref.Trailer;

    /// <summary>
    /// The document catalog (the trailer's /Root). After <see cref="Replace"/> of <see cref="CatalogReference"/> it is
    /// the replacement (an empty dictionary when the replacement is not a dictionary).
    /// </summary>
    public CosDictionary Catalog { get; private set; } = new();

    /// <summary>
    /// The trailer's /Root reference, for replacing or marking the catalog. Null only when /Root is a direct
    /// dictionary, which ISO 32000-2 §7.5.5 does not allow (it must be an indirect reference).
    /// </summary>
    public CosReference? CatalogReference { get; private set; }

    /// <summary>
    /// False when the reader rebuilt the cross-reference or shifted every offset (<see cref="PdfReadDiagnosticCode.XrefRepaired"/>,
    /// <see cref="PdfReadDiagnosticCode.HeaderOffsetCorrected"/>): offsets appended to the original bytes would not
    /// match the original sections, so only a full rewrite is possible. Other repairs, including
    /// <see cref="PdfReadDiagnosticCode.ObjectOffsetCorrected"/>, leave incremental saving allowed.
    /// </summary>
    public bool CanSaveIncrementally =>
        !_diagnostics.Exists(d => d.Code is PdfReadDiagnosticCode.XrefRepaired or PdfReadDiagnosticCode.HeaderOffsetCorrected);

    /// <summary>
    /// The trailer's /Size (or one past the highest number in the cross-reference, when larger): the next unused object
    /// number. Never above <see cref="ReadBudget.MaxObjectNumber"/> + 1; a larger /Size is clamped.
    /// </summary>
    public int NextObjectNumber { get; private set; }

    /// <summary>
    /// <see cref="NextObjectNumber"/> as it was when the document was opened: the first number <see cref="Add"/> gave out.
    /// </summary>
    internal int OpenedNextObjectNumber { get; private set; }

    /// <summary>
    /// True for the number of an object added in this session: from <see cref="OpenedNextObjectNumber"/> on and without a
    /// cross-reference entry (a file whose numbers go past the clamped /Size keeps those as its own).
    /// </summary>
    internal bool IsAddedObject(int number) => number >= OpenedNextObjectNumber && !Xref.Entries.ContainsKey(number);

    /// <summary>Problems that were repaired while reading.</summary>
    public IReadOnlyList<PdfReadDiagnostic> Diagnostics => _diagnostics;

    /// <summary>The file exactly as read.</summary>
    public ReadOnlyMemory<byte> OriginalBytes => _bytes;

    /// <summary>The security handler of an encrypted file; null when the file is not encrypted.</summary>
    public StandardDecryptor? Security { get; private set; }

    /// <summary>The first element of the trailer /ID (empty when absent); it feeds the R2–R4 key derivation.</summary>
    public byte[] FileId0 { get; private set; } = [];

    /// <summary>Decoded object-stream data currently cached (bounded by the read budget, see <see cref="ReadBudget"/>).</summary>
    public long RetainedObjectStreamBytes => _objectStreams.TotalSize;

    /// <summary>Decoded stream data currently cached by <see cref="DecodeStream"/> (bounded by <see cref="ReadBudget.MaxCachedDecodedBytes"/>).</summary>
    public long CachedDecodedStreamBytes => _decodedStreams.TotalSize;

    /// <summary>
    /// Opens a document. A non-seekable stream is buffered first. For an encrypted file the password is tried
    /// as the user password, then as the owner password; a null password is tried as the empty string, so
    /// files with an empty user password open without one.
    /// </summary>
    public static PdfDocumentReader Open(Stream input, string? password = null) => Open(input, password, null);

    /// <summary>
    /// Opens a document under an explicit <paramref name="budget"/>; null gives the default budget for the file's
    /// length (see <see cref="ReadBudget(long)"/>).
    /// </summary>
    internal static PdfDocumentReader Open(Stream input, string? password, ReadBudget? budget)
    {
        ArgumentNullException.ThrowIfNull(input);
        password ??= string.Empty;
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var reader = new PdfDocumentReader(bytes, budget ?? new ReadBudget(bytes.Length));
        try
        {
            reader.InitializeSecurity(password);
            reader.Initialize();
        }
        catch (PdfFormatException) when (!reader._rebuilt && !reader._handlerRejected)
        {
            // The cross-reference looked fine but leads nowhere usable: scan the file instead.
            reader.RebuildCrossReference("Trailer /Root is unusable");
            reader.InitializeSecurity(password);
            reader.Initialize();
        }

        return reader;
    }

    /// <summary>Follows references until a direct value is reached; free or missing objects give <see cref="CosNull"/>.</summary>
    public CosValue Resolve(CosValue value)
    {
        for (var i = 0; i < MaxReferenceChain; i++)
        {
            if (value is not CosReference reference)
            {
                return value;
            }

            value = GetObject(reference);
        }

        return CosNull.Instance;
    }

    /// <summary>
    /// Applies a stream's filters (see <see cref="StreamFilters.Decode"/>), charging the output to this document's
    /// read budget; past the budget it throws <see cref="PdfFormatException"/>. The output is cached per stream
    /// instance (least recently used first out, at most <see cref="ReadBudget.MaxCachedDecodedBytes"/> in all), so
    /// decoding the same stream again returns the same array and is not charged again; an output larger than the
    /// cache is not kept. <see cref="MarkChanged"/> and <see cref="Replace"/> drop the cached output of that object, so
    /// an in-place edit of a stream's /Filter or /DecodeParms must be followed by <see cref="MarkChanged"/> before the
    /// stream is decoded again (otherwise the earlier output is returned).
    /// The result may be the stream's own data array, and later calls may return it again: callers must not mutate it.
    /// </summary>
    public byte[] DecodeStream(CosStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_decodedStreams.TryGet(stream, out var cached))
        {
            return cached;
        }

        var decoded = StreamFilters.Decode(stream, Resolve, _budget);

        // A stream without filters returns its own data: nothing was charged and caching it would add nothing.
        if (!ReferenceEquals(decoded, stream.Data) && decoded.Length <= _budget.MaxCachedDecodedBytes)
        {
            _decodedStreams.Add(stream, decoded, decoded.Length);
        }

        return decoded;
    }

    /// <summary>Loads (and caches) one indirect object.</summary>
    public CosValue GetObject(CosReference reference)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var number = reference.ObjectNumber;
        if (_cache.TryGetValue(number, out var cached))
        {
            return cached;
        }

        if (!Xref.Entries.TryGetValue(number, out var entry) || entry.Kind == XrefEntryKind.Free)
        {
            return CosNull.Instance;
        }

        // A /Length that refers to its own stream would otherwise recurse forever.
        if (!_loading.Add(number))
        {
            return CosNull.Instance;
        }

        // Loading one object can load others (object streams, /Length, filter parameters); the depth cap keeps
        // a long acyclic chain from overflowing the stack. The object is then treated as broken, uncached.
        if (_nesting >= MaxNesting)
        {
            _loading.Remove(number);
            _diagnostics.Add(new PdfReadDiagnostic(
                PdfReadDiagnosticCode.BrokenObjectSkipped, $"Object {number} is nested too deeply"));
            return CosNull.Instance;
        }

        _nesting++;
        try
        {
            var value = entry.Kind == XrefEntryKind.InFile ? LoadFromFile(number, entry) : LoadFromObjectStream(number, entry);
            _cache[number] = value;
            return value;
        }
        catch (PdfFormatException e)
        {
            _diagnostics.Add(new PdfReadDiagnostic(
                PdfReadDiagnosticCode.BrokenObjectSkipped, $"Object {number} skipped: {e.Message}"));
            _cache[number] = CosNull.Instance;
            return CosNull.Instance;
        }
        finally
        {
            _nesting--;
            _loading.Remove(number);
        }
    }

    /// <summary>
    /// The pages in document order (ISO 32000-2 §7.7.3), with inheritable attributes resolved. Built on first use and
    /// rebuilt after <see cref="Replace"/>, <see cref="MarkChanged"/> or <see cref="Add"/>.
    /// A node reached twice is cut with <see cref="PdfReadDiagnosticCode.BrokenObjectSkipped"/>.
    /// </summary>
    public IReadOnlyList<PdfPageInfo> Pages => _pages ??= BuildPages();

    /// <summary>Objects that were replaced, marked changed or added, in first-touched order, without duplicates.</summary>
    public IReadOnlyCollection<CosReference> ChangedObjects => _changed;

    /// <summary>
    /// Records that the caller mutated the resolved object in place. An object packed in an object stream is
    /// allowed; the writers emit it as an ordinary indirect object.
    /// </summary>
    public void MarkChanged(CosReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_cache.ContainsKey(reference.ObjectNumber) && !Xref.Entries.ContainsKey(reference.ObjectNumber))
        {
            throw new ArgumentOutOfRangeException(nameof(reference), reference, "The object does not exist");
        }

        RejectObjectStreamContainer(reference);

        // Load it so the in-place edits the caller made are on the cached instance that is written.
        GetObject(reference);
        ForgetDecoded(reference.ObjectNumber); // the edit may have changed /Filter or /DecodeParms
        _pages = null; // the edit may have changed the page tree
        Record(reference);
    }

    /// <summary>
    /// Replaces an object's value; later reads return the new value. A number that has no cross-reference entry
    /// is accepted only when it is below <see cref="NextObjectNumber"/> (then it acts like an add at that number);
    /// a number that has an entry is always accepted, even above <see cref="ReadBudget.MaxObjectNumber"/> (where
    /// <see cref="NextObjectNumber"/> is clamped).
    /// </summary>
    public void Replace(CosReference reference, CosValue value)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(value);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var number = reference.ObjectNumber;
        if (number <= 0 || (number >= NextObjectNumber && !Xref.Entries.ContainsKey(number)))
        {
            throw new ArgumentOutOfRangeException(nameof(reference), reference, "The object number is not in use or reserved");
        }

        RejectObjectStreamContainer(reference);
        ForgetDecoded(number);
        _cache[number] = value;
        _pages = null;
        if (CatalogReference is { } root && number == root.ObjectNumber)
        {
            Catalog = value as CosDictionary ?? new CosDictionary();
        }

        Record(reference);
    }

    /// <summary>
    /// Adds a new indirect object, numbered from <see cref="NextObjectNumber"/> (generation 0). Throws
    /// <see cref="InvalidOperationException"/> once <see cref="ReadBudget.MaxObjectNumber"/> has been used.
    /// </summary>
    public CosReference Add(CosValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (NextObjectNumber > ReadBudget.MaxObjectNumber)
        {
            throw new InvalidOperationException(
                $"No object number is left: {ReadBudget.MaxObjectNumber} is the largest object number a PDF may use");
        }

        var reference = new CosReference(NextObjectNumber);
        NextObjectNumber++;
        _cache[reference.ObjectNumber] = value;
        _pages = null;
        Record(reference);
        return reference;
    }

    public void Dispose() => _disposed = true;

    /// <summary>Throws for an object stream that holds other objects: the writers do not emit it, so it cannot be replaced, marked or overridden.</summary>
    internal void RejectObjectStreamContainer(CosReference reference)
    {
        if (_objectStreamContainers is null)
        {
            _objectStreamContainers = [];
            foreach (var entry in Xref.Entries.Values)
            {
                if (entry.Kind == XrefEntryKind.InObjectStream && entry.OffsetOrStreamNumber is >= 0 and <= int.MaxValue)
                {
                    _objectStreamContainers.Add((int)entry.OffsetOrStreamNumber);
                }
            }
        }

        if (_objectStreamContainers.Contains(reference.ObjectNumber))
        {
            throw new InvalidOperationException(
                $"Object {reference.ObjectNumber} is an object stream that holds other objects; it cannot be replaced or marked");
        }
    }

    /// <summary>Drops the cached decoded output of the stream currently loaded as object <paramref name="number"/>.</summary>
    private void ForgetDecoded(int number)
    {
        if (_cache.TryGetValue(number, out var loaded) && loaded is CosStream stream)
        {
            _decodedStreams.Remove(stream);
        }
    }

    private void Record(CosReference reference)
    {
        if (_changedNumbers.Add(reference.ObjectNumber))
        {
            _changed.Add(reference);
        }
    }

    private sealed record PageNode(CosReference Reference, CosValue? Resources, double[]? MediaBox, double[]? CropBox, CosValue? Rotate);

    private List<PdfPageInfo> BuildPages()
    {
        var pages = new List<PdfPageInfo>();
        if (Catalog.Get(CosNames.Pages) is not CosReference root)
        {
            Skip("Catalog /Pages is not an indirect reference");
            return pages;
        }

        // Iterative walk: the page tree depth is attacker-controlled. Inherited attributes travel down with each
        // node (equivalent to following /Parent upward, but safe against a bad /Parent chain).
        var visited = new HashSet<int>();
        var stack = new Stack<PageNode>();
        stack.Push(new PageNode(root, null, null, null, null));
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!visited.Add(node.Reference.ObjectNumber))
            {
                Skip($"Page tree node {node.Reference.ObjectNumber} is reached twice");
                continue;
            }

            if (GetObject(node.Reference) is not CosDictionary dictionary)
            {
                Skip($"Page tree node {node.Reference.ObjectNumber} is not a dictionary");
                continue;
            }

            var resources = dictionary.Get(CosNames.Resources) ?? node.Resources;
            var mediaBox = ReadBox(dictionary.Get(CosNames.MediaBox)) ?? node.MediaBox;
            var cropBox = ReadBox(dictionary.Get(CosName.Get("CropBox"))) ?? node.CropBox;
            var rotate = dictionary.Get(CosName.Get("Rotate")) ?? node.Rotate;
            var type = Resolve(dictionary.Get(CosNames.Type) ?? CosNull.Instance) as CosName;
            var kids = Resolve(dictionary.Get(CosNames.Kids) ?? CosNull.Instance) as CosArray;
            var isLeaf = type?.Value == "Page" || (type is null && kids is null);
            if (isLeaf)
            {
                var media = mediaBox ?? [0, 0, 612, 792];
                pages.Add(new PdfPageInfo(
                    node.Reference,
                    dictionary,
                    Resolve(resources ?? CosNull.Instance) as CosDictionary ?? new CosDictionary(),
                    media,
                    cropBox ?? media,
                    NormalizeRotate(Resolve(rotate ?? CosNull.Instance))));
                continue;
            }

            if (kids is null)
            {
                continue;
            }

            for (var i = kids.Count - 1; i >= 0; i--)
            {
                if (kids[i] is CosReference kid)
                {
                    stack.Push(new PageNode(kid, resources, mediaBox, cropBox, rotate));
                }
                else
                {
                    Skip($"Page tree node {node.Reference.ObjectNumber} has a /Kids entry that is not a reference");
                }
            }
        }

        return pages;
    }

    private void Skip(string message) =>
        _diagnostics.Add(new PdfReadDiagnostic(PdfReadDiagnosticCode.BrokenObjectSkipped, message));

    /// <summary>A rectangle as [llx lly urx ury] (corners normalised); null when it is not four numbers.</summary>
    private double[]? ReadBox(CosValue? value)
    {
        if (value is null || Resolve(value) is not CosArray { Count: 4 } array)
        {
            return null;
        }

        var v = new double[4];
        for (var i = 0; i < 4; i++)
        {
            switch (Resolve(array[i]))
            {
                case CosInteger integer:
                    v[i] = integer.Value;
                    break;
                case CosReal real when double.IsFinite(real.Value):
                    v[i] = real.Value;
                    break;
                default:
                    return null;
            }
        }

        return [Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3])];
    }

    private static int NormalizeRotate(CosValue value)
    {
        var degrees = value switch
        {
            CosInteger integer => integer.Value,
            CosReal real when double.IsFinite(real.Value) && Math.Abs(real.Value) < long.MaxValue => (long)real.Value,
            _ => 0,
        };
        var mod = (int)(((degrees % 360) + 360) % 360);
        return mod % 90 == 0 ? mod : 0;
    }

    private void OnStreamLengthCorrected(long offset) =>
        _diagnostics.Add(new PdfReadDiagnostic(
            PdfReadDiagnosticCode.StreamLengthCorrected, $"Stream at byte {offset} has a wrong or missing /Length"));

    private CrossReference LoadCrossReference()
    {
        var header = _bytes.AsSpan(0, Math.Min(_bytes.Length, HeaderWindow)).IndexOf("%PDF-"u8);
        var shifts = header > 0 ? new[] { header, 0 } : new[] { 0 };
        foreach (var shift in shifts)
        {
            try
            {
                var xref = CrossReference.Load(_bytes.AsMemory(shift), _budget);
                xref.ShiftOffsets(shift);
                if (!XrefRepair.SpotCheck(_bytes, xref))
                {
                    continue;
                }

                if (shift > 0)
                {
                    _diagnostics.Add(new PdfReadDiagnostic(
                        PdfReadDiagnosticCode.HeaderOffsetCorrected, $"Offsets shifted by {shift} bytes of leading data"));
                }

                return xref;
            }
            catch (PdfFormatException)
            {
                // Try the next candidate, then fall back to scanning.
            }
        }

        return Rebuild("Cross-reference data is missing or invalid");
    }

    private CrossReference Rebuild(string reason)
    {
        var xref = XrefRepair.Rebuild(_bytes, _budget);
        _rebuilt = true;
        _diagnostics.Add(new PdfReadDiagnostic(PdfReadDiagnosticCode.XrefRepaired, $"{reason}; rebuilt by scanning the file"));
        return xref;
    }

    private void RebuildCrossReference(string reason)
    {
        Xref = Rebuild(reason);
        _cache.Clear();
        ClearStreamCaches();
    }

    /// <summary>
    /// Reads the trailer /ID and /Encrypt and, for an encrypted file, authenticates the password. Objects cached
    /// while reading /Encrypt are dropped so every later load is decrypted.
    /// </summary>
    private void InitializeSecurity(string password)
    {
        Security = null;
        _encryptObjectNumber = -1;
        FileId0 = Trailer.Get(CosNames.Id) is CosArray { Count: > 0 } ids && Resolve(ids[0]) is CosString id0 ? id0.Bytes : [];
        var encryptValue = Trailer.Get(CosName.Get("Encrypt"));
        if (encryptValue is null or CosNull)
        {
            return;
        }

        if (encryptValue is CosReference encryptReference)
        {
            _encryptObjectNumber = encryptReference.ObjectNumber;
        }

        if (Resolve(encryptValue) is not CosDictionary encrypt)
        {
            throw new PdfFormatException("Trailer /Encrypt is not a dictionary", 0);
        }

        try
        {
            // Depth 3 reaches /Encrypt → /CF → each crypt filter dictionary → its entries (an indirect /CFM included).
            Security = StandardDecryptor.Authenticate(ResolveEntries(encrypt, 3), FileId0, password);
        }
        catch (PdfFormatException)
        {
            // An unsupported or unusable handler is not cross-reference damage; rebuilding would not help.
            _handlerRejected = true;
            throw;
        }

        if (_rebuilt)
        {
            // The scan could not see inside object streams while they were still ciphertext: scan again,
            // decrypting each object stream with its own number and generation, so packed objects are indexed.
            Xref = XrefRepair.Rebuild(_bytes, _budget, DecryptScannedStream);
        }

        _cache.Clear();
        ClearStreamCaches();
    }

    private CosStream DecryptScannedStream(CosStream stream, int number, int generation) =>
        (CosStream)Security!.DecryptObject(stream, number, generation, v => v);

    /// <summary>A copy of <paramref name="dictionary"/> with its values (and nested dictionaries' values) resolved.</summary>
    private CosDictionary ResolveEntries(CosDictionary dictionary, int depth)
    {
        var copy = new CosDictionary();
        foreach (var (key, value) in dictionary.Entries)
        {
            var resolved = Resolve(value);
            copy[key] = depth > 1 && resolved is CosDictionary nested ? ResolveEntries(nested, depth - 1) : resolved;
        }

        return copy;
    }

    private void Initialize()
    {
        if (Resolve(Trailer.Get(CosName.Get("Root")) ?? CosNull.Instance) is not CosDictionary catalog)
        {
            throw new PdfFormatException("Trailer has no usable /Root catalog", 0);
        }

        Catalog = catalog;
        CatalogReference = Trailer.Get(CosNames.Root) as CosReference;
        // Computed in long and clamped, so neither a huge /Size nor an entry numbered int.MaxValue can overflow.
        const long Limit = ReadBudget.MaxObjectNumber + 1L;
        var size = Resolve(Trailer.Get(CosName.Get("Size")) ?? CosNull.Instance) is CosInteger { Value: > 0 } s ? s.Value : 0;
        var highest = Xref.Entries.Count == 0 ? 0 : Xref.Entries.Keys.Max() + 1L;
        NextObjectNumber = (int)Math.Min(Math.Max(size, highest), Limit);
        OpenedNextObjectNumber = NextObjectNumber;
    }

    private CosValue LoadFromFile(int number, XrefEntry entry)
    {
        CosReference id;
        CosValue value;
        try
        {
            (id, value) = ParseNumberedObjectAt(number, entry.OffsetOrStreamNumber);
        }
        catch (PdfFormatException)
        {
            // One wrong offset (an editor that miscounted) must not lose the object: find its header by scanning the
            // file once, and read it there. Only a header with the entry's own generation counts: another generation
            // is a different (freed and reused) object. Other offsets stay as they are, so incremental saving is still allowed.
            _scannedOffsets ??= XrefRepair.ScanObjectOffsets(_bytes);
            if (!_scannedOffsets.TryGetValue((number, entry.GenerationOrIndex), out var scanned)
                || scanned == entry.OffsetOrStreamNumber)
            {
                throw;
            }

            (id, value) = ParseNumberedObjectAt(number, scanned);
            _diagnostics.Add(new PdfReadDiagnostic(
                PdfReadDiagnosticCode.ObjectOffsetCorrected,
                $"Object {number} is at byte {scanned}, not at {entry.OffsetOrStreamNumber} as the cross-reference says"));
        }

        // Strings and streams of an indirect object are encrypted with its number and generation (§7.6.2);
        // the /Encrypt dictionary itself never is. Objects inside an object stream are not decrypted
        // individually: the object stream was decrypted when it loaded here.
        if (Security is { } security && number != _encryptObjectNumber)
        {
            value = security.DecryptObject(value, number, id.Generation, Resolve);
        }

        return value;
    }

    /// <summary>Parses the indirect object at <paramref name="offset"/>, which must be object <paramref name="number"/>.</summary>
    private (CosReference Id, CosValue Value) ParseNumberedObjectAt(int number, long offset)
    {
        if (offset < 0 || offset >= _bytes.Length)
        {
            throw new PdfFormatException($"Object {number} offset is outside the file", offset);
        }

        var (id, value, _) = _parser.ParseIndirectObjectAt(offset, ResolveLength);
        if (id.ObjectNumber != number)
        {
            throw new PdfFormatException($"Cross-reference points at object {id.ObjectNumber}, expected {number}", offset);
        }

        return (id, value);
    }

    private long? ResolveLength(CosValue value)
    {
        // An indirect /Length may itself be a stream whose /Length is indirect, and so on; past the cap the
        // length is treated as unknown (endstream search) instead of recursing further.
        if (value is CosInteger direct)
        {
            return direct.Value >= 0 ? direct.Value : null;
        }

        if (_lengthDepth >= MaxLengthDepth)
        {
            return null;
        }

        _lengthDepth++;
        try
        {
            return Resolve(value) is CosInteger { Value: >= 0 } i ? i.Value : null;
        }
        finally
        {
            _lengthDepth--;
        }
    }

    private CosValue LoadFromObjectStream(int number, XrefEntry entry)
    {
        var streamNumber = entry.OffsetOrStreamNumber;
        if (streamNumber is <= 0 or > int.MaxValue || streamNumber == number
            || !Xref.Entries.TryGetValue((int)streamNumber, out var streamEntry) || streamEntry.Kind != XrefEntryKind.InFile)
        {
            throw new PdfFormatException($"Object {number} names an invalid object stream", 0);
        }

        var contents = GetObjectStream((int)streamNumber);
        var slot = contents.SlotOf(number, entry.GenerationOrIndex);
        if (slot < 0)
        {
            return CosNull.Instance;
        }

        var objectOffset = contents.Offsets[slot];
        if (objectOffset < 0 || objectOffset > contents.Length - contents.First)
        {
            throw new PdfFormatException($"Object {number} offset is outside object stream {streamNumber}", objectOffset);
        }

        return contents.Parser.ParseObjectAt(contents.First + objectOffset);
    }

    private ObjectStreamContents GetObjectStream(int streamNumber)
    {
        if (_objectStreams.TryGet(streamNumber, out var cached))
        {
            return cached;
        }

        if (GetObject(new CosReference(streamNumber)) is not CosStream stream
            || stream.Dictionary.Get(CosNames.Type) is not CosName { Value: "ObjStm" })
        {
            throw new PdfFormatException($"Object {streamNumber} is not an object stream", 0);
        }

        var decoded = StreamFilters.Decode(stream, Resolve, _budget);
        var n = Resolve(stream.Dictionary.Get(CosName.Get("N")) ?? CosNull.Instance) as CosInteger;
        var first = Resolve(stream.Dictionary.Get(CosName.Get("First")) ?? CosNull.Instance) as CosInteger;

        // Each header pair takes at least four bytes ("N O "), so a larger /N cannot be genuine.
        if (n is not { Value: >= 0 } || first is not { Value: >= 0 } || first.Value > decoded.Length || n.Value > decoded.Length / 4)
        {
            throw new PdfFormatException($"Object stream {streamNumber} has invalid /N or /First", 0);
        }

        // The arrays grow with the pairs actually read; /N alone never sizes an allocation.
        var lexer = new PdfLexer(decoded);
        var numbers = new List<int>();
        var offsets = new List<long>();
        for (var i = 0; i < n.Value; i++)
        {
            var num = lexer.Next();
            var off = lexer.Next();
            if (num.Kind != PdfTokenKind.Integer || off.Kind != PdfTokenKind.Integer
                || num.Integer is < 0 or > int.MaxValue || off.Integer < 0)
            {
                throw new PdfFormatException($"Object stream {streamNumber} has a malformed header", num.Start);
            }

            numbers.Add((int)num.Integer);
            offsets.Add(off.Integer);
        }

        var contents = new ObjectStreamContents(
            new PdfObjectParser(decoded), [.. numbers], [.. offsets], first.Value, decoded.Length);

        // The least recently used streams are evicted so the cached data stays within
        // ReadBudget.MaxRetainedObjectStreamBytes (a single stream larger than that is still kept, alone). An evicted
        // stream is decoded again, and charged again, if one of its other members is loaded later.
        _objectStreams.Add(streamNumber, contents, contents.Length);
        return contents;
    }

    private void ClearStreamCaches()
    {
        _objectStreams.Clear();
        _decodedStreams.Clear();
    }

    /// <summary>A decoded object stream: its parser and header (member numbers and offsets).</summary>
    private sealed class ObjectStreamContents(PdfObjectParser parser, int[] numbers, long[] offsets, long first, long length)
    {
        private Dictionary<int, int>? _slots;

        public PdfObjectParser Parser => parser;

        public long[] Offsets => offsets;

        public long First => first;

        public long Length => length;

        /// <summary>
        /// The slot of <paramref name="number"/>: <paramref name="hint"/> (the cross-reference index) when it is right,
        /// otherwise the first slot holding that number, found through a map built once; -1 when absent.
        /// </summary>
        public int SlotOf(int number, int hint)
        {
            if (hint >= 0 && hint < numbers.Length && numbers[hint] == number)
            {
                return hint;
            }

            if (_slots is null)
            {
                _slots = new Dictionary<int, int>(numbers.Length);
                for (var i = 0; i < numbers.Length; i++)
                {
                    _slots.TryAdd(numbers[i], i);
                }
            }

            return _slots.TryGetValue(number, out var slot) ? slot : -1;
        }
    }
}
