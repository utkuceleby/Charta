using System.Security.Cryptography;
using System.Text;

namespace Charta.Cos;

/// <summary>
/// Encrypts a single string or stream payload. The owning object's number and generation are passed because
/// RC4 and AES-128 derive a per-object key (ISO 32000-2 §7.6.3.3); <c>isStream</c> is passed because a
/// handler may use different crypt filters for strings (/StrF) and streams (/StmF) (§7.6.6).
/// </summary>
internal interface IStreamEncryptor
{
    byte[] EncryptData(ReadOnlySpan<byte> data, int objectNumber, int generation, bool isStream);
}

/// <summary>
/// Streaming PDF serializer. Objects are written and flushed as they arrive; only their byte offsets are
/// retained, so memory stays proportional to the largest single object, not the document.
/// All output goes through <see cref="WriteRaw"/>, which tracks the byte offset (the target stream does not
/// need to be seekable) and feeds a running hash used to derive the file identifier deterministically.
/// In appending mode (<see cref="PdfWriter(Stream, PdfWriterOptions, long, int)"/>) it writes an incremental update
/// after existing file bytes instead (ISO 32000-2 §7.5.6).
/// </summary>
internal sealed class PdfWriter : IDisposable
{
    private const long UnwrittenOffset = -1;

    private readonly Stream _stream;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly List<long> _offsets = [UnwrittenOffset]; // index 0 is the reserved free entry

    /// <summary>The object number of <c>_offsets[0]</c>: 0 normally, the first number this session allocates when appending.</summary>
    private readonly int _firstNumber;

    /// <summary>Appending mode only: every object written in this session, by number, with its offset and generation.</summary>
    private readonly SortedDictionary<int, (long Offset, int Generation)>? _appended;

    /// <summary>Appending mode only: the highest object number written in this session.</summary>
    private int _highestAppended;
    private long _position;
    private bool _disposed;

    public PdfWriterOptions Options { get; }

    /// <summary>When set, string and stream payloads are encrypted as they are written (except those opted out).</summary>
    public IStreamEncryptor? Encryptor { get; set; }

    /// <summary>
    /// Appending mode only: one past the highest object number of the existing file. The new section's /Size covers it
    /// even when the writer was started below it (the reader clamps the next free number at its object-number limit).
    /// </summary>
    public long ExistingSize { get; init; }

    /// <summary>
    /// Writing mode only: the offset the first byte this writer writes will have, as if a prefix of that many bytes came
    /// before it (0 by default). Every offset the cross-reference section records counts from it. It lets a test reach
    /// offsets past 4 GB without writing them.
    /// </summary>
    internal long StartPosition
    {
        get => _position;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    /// <summary>The offset the next byte written will have.</summary>
    internal long Position => _position;

    /// <summary>The object being written, valid for the duration of <see cref="WriteObject"/>; (0, 0) otherwise.</summary>
    internal (int Number, int Generation) CurrentObject { get; private set; }

    public PdfWriter(Stream stream, PdfWriterOptions? options = null)
    {
        _stream = stream;
        Options = options ?? PdfWriterOptions.Default;
    }

    /// <summary>
    /// Appending mode, for an incremental update (ISO 32000-2 §7.5.6). The caller has already written
    /// <paramref name="startPosition"/> bytes of the existing file to <paramref name="stream"/>, so offsets are absolute.
    /// Numbers below <paramref name="nextObjectNumber"/> belong to the existing file and may be written (once each)
    /// through <see cref="WriteObject"/> with their own generation; <see cref="Allocate"/> continues from
    /// <paramref name="nextObjectNumber"/>. Finish with <see cref="WriteIncrementalXref"/>.
    /// </summary>
    public PdfWriter(Stream stream, PdfWriterOptions options, long startPosition, int nextObjectNumber)
        : this(stream, options)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startPosition);
        ArgumentOutOfRangeException.ThrowIfLessThan(nextObjectNumber, 1);
        _position = startPosition;
        _firstNumber = nextObjectNumber;
        _offsets.Clear();
        _appended = [];
    }

    public void WriteRaw(ReadOnlySpan<byte> bytes)
    {
        _stream.Write(bytes);
        _hash.AppendData(bytes);
        _position += bytes.Length;
    }

    public void WriteAscii(string text)
    {
        Span<byte> buffer = text.Length <= 256 ? stackalloc byte[text.Length] : new byte[text.Length];
        var written = Encoding.ASCII.GetBytes(text, buffer);
        WriteRaw(buffer[..written]);
    }

    /// <summary>Reserves an object number so objects can reference each other before being written.</summary>
    public CosReference Allocate()
    {
        _offsets.Add(UnwrittenOffset);
        return new CosReference(_firstNumber + _offsets.Count - 1);
    }

    /// <summary>Writes the header line; <paramref name="version"/> is the "major.minor" text (default 1.7).</summary>
    public void WriteHeader(string version = "1.7")
    {
        WriteAscii($"%PDF-{version}\n%");
        // Four bytes above 127 mark the file as binary for transfer tools (ISO 32000-2 §7.5.2).
        WriteRaw([0xC2, 0xA9, 0xC2, 0xA9]);
        WriteAscii("\n");
    }

    public void WriteObject(CosReference reference, CosValue value)
    {
        var number = reference.ObjectNumber;
        if (_appended is not null)
        {
            if (number < 1 || _appended.ContainsKey(number))
            {
                throw new InvalidOperationException($"Object {number} is invalid or has already been written.");
            }

            _appended[number] = (_position, reference.Generation);
            _highestAppended = Math.Max(_highestAppended, number);
        }

        // In appending mode a number this session did not allocate belongs to the existing file even when it is above
        // _firstNumber (the reader clamps that number at its object-number limit); only the cross-reference section
        // records it, and /Size covers it (IncrementalSize).
        if (number >= _firstNumber && (_appended is null || number - _firstNumber < _offsets.Count))
        {
            if (_offsets[number - _firstNumber] != UnwrittenOffset)
            {
                throw new InvalidOperationException($"Object {number} has already been written.");
            }

            _offsets[number - _firstNumber] = _position;
        }

        WriteAscii(string.Create(
            System.Globalization.CultureInfo.InvariantCulture, $"{reference.ObjectNumber} {reference.Generation} obj\n"));
        CurrentObject = (reference.ObjectNumber, reference.Generation);
        try
        {
            value.Write(this);
        }
        finally
        {
            CurrentObject = default;
        }

        WriteAscii("\nendobj\n");
    }

    /// <summary>
    /// Writes the cross-reference data, trailer, and end-of-file marker, then flushes. When <paramref name="fileId0"/>
    /// is given it becomes /ID[0] as it is, even when empty (the original identifier, which the R2–R4 encryption keys
    /// depend on), and only /ID[1] is computed (ISO 32000-2 §14.4); when it is null both are computed.
    /// </summary>
    public void WriteTrailer(CosReference root, CosReference? info = null, CosReference? encrypt = null, byte[]? fileId0 = null)
    {
        if (_appended is not null)
        {
            throw new InvalidOperationException("An appending writer finishes with WriteIncrementalXref.");
        }

        var fileId = new FileIdentifier(fileId0 ?? ComputeFileId(), ComputeFileId());
        switch (Options.XrefMode)
        {
            case XrefMode.Classic:
                WriteClassicXref(root, fileId, info, encrypt);
                break;
            case XrefMode.Stream:
                WriteXrefStream(root, fileId, info, encrypt);
                break;
            default:
                throw new InvalidOperationException($"Unknown xref mode {Options.XrefMode}.");
        }

        _stream.Flush();
    }

    private void WriteClassicXref(CosReference root, FileIdentifier fileId, CosReference? info, CosReference? encrypt)
    {
        EnsureAllObjectsWritten();

        var xrefOffset = _position;
        var count = _offsets.Count;
        var sb = new StringBuilder();
        sb.Append("xref\n0 ").Append(count).Append('\n');
        sb.Append("0000000000 65535 f \n");
        for (var i = 1; i < count; i++)
        {
            sb.Append(_offsets[i].ToString("D10", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" 00000 n \n");
        }

        WriteAscii(sb.ToString());

        var trailer = new CosDictionary
        {
            [CosNames.Size] = new CosInteger(count),
            [CosNames.Root] = root,
            [CosNames.Id] = FileIdArray(fileId),
        };
        if (info is not null)
        {
            trailer[CosNames.Info] = info;
        }

        if (encrypt is not null)
        {
            trailer[CosName.Get("Encrypt")] = encrypt;
        }

        WriteAscii("trailer\n");
        trailer.Write(this);
        WriteAscii($"\nstartxref\n{xrefOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n%%EOF\n");
    }

    private void WriteXrefStream(CosReference root, FileIdentifier fileId, CosReference? info, CosReference? encrypt)
    {
        var xrefRef = Allocate();
        EnsureAllObjectsWritten(skipObjectNumber: xrefRef.ObjectNumber);

        var xrefOffset = _position;
        _offsets[xrefRef.ObjectNumber] = xrefOffset;

        // Field widths: 1 byte type, 4 bytes offset (8 once an offset is past 4 GB), 2 bytes generation
        // (ISO 32000-2 §7.5.8.2).
        var count = _offsets.Count;
        var offsetWidth = _offsets.Max() > uint.MaxValue ? 8 : 4;
        var rowWidth = 1 + offsetWidth + 2;
        var data = new byte[count * rowWidth];
        for (var i = 1; i < count; i++)
        {
            var entry = data.AsSpan(i * rowWidth, rowWidth);
            entry[0] = 1;
            if (offsetWidth == 8)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(entry[1..9], (ulong)_offsets[i]);
            }
            else
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(entry[1..5], (uint)_offsets[i]);
            }
        }

        // Entry 0: the free-list head with generation 65535.
        data[rowWidth - 2] = 0xFF;
        data[rowWidth - 1] = 0xFF;

        // The cross-reference stream itself is never encrypted (ISO 32000-2 §7.6.2).
        var xref = new CosStream(data) { AllowCompression = false, Encrypt = false };
        xref.Dictionary[CosNames.Type] = CosNames.XRef;
        xref.Dictionary[CosNames.Size] = new CosInteger(count);
        xref.Dictionary[CosNames.W] = CosArray.OfIntegers(1, offsetWidth, 2);
        xref.Dictionary[CosNames.Root] = root;
        xref.Dictionary[CosNames.Id] = FileIdArray(fileId);
        if (info is not null)
        {
            xref.Dictionary[CosNames.Info] = info;
        }

        if (encrypt is not null)
        {
            xref.Dictionary[CosName.Get("Encrypt")] = encrypt;
        }

        _offsets[xrefRef.ObjectNumber] = UnwrittenOffset; // WriteObject records the real offset
        WriteObject(xrefRef, xref);
        WriteAscii($"startxref\n{xrefOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n%%EOF\n");
    }

    /// <summary>
    /// Writes an incremental-update cross-reference section (ISO 32000-2 §7.5.6) listing only the objects written in
    /// this session, as subsections of consecutive numbers, followed by <c>startxref</c> and <c>%%EOF</c>, then
    /// flushes. <paramref name="trailer"/> supplies the copied entries (/Root, /Info, /Encrypt and any other kept
    /// keys); /Size, /Prev and /ID are set here. /ID is [<paramref name="fileId0"/>, a new identifier]; a null <paramref name="fileId0"/> is
    /// replaced by the new identifier too. With <paramref name="asStream"/> the section is a cross-reference stream
    /// (§7.5.8) that takes the next free object number and is never encrypted; otherwise it is a classic table.
    /// </summary>
    public void WriteIncrementalXref(CosDictionary trailer, long prevXref, bool asStream, byte[]? fileId0 = null)
    {
        ArgumentNullException.ThrowIfNull(trailer);
        if (_appended is null)
        {
            throw new InvalidOperationException("WriteIncrementalXref needs a writer in appending mode.");
        }

        var dictionary = new CosDictionary();
        foreach (var (key, value) in trailer.Entries)
        {
            dictionary[key] = value;
        }

        var computed = ComputeFileId();
        dictionary[CosNames.Prev] = new CosInteger(prevXref);
        dictionary[CosNames.Id] = FileIdArray(new FileIdentifier(fileId0 ?? computed, computed));
        if (asStream)
        {
            WriteIncrementalXrefStream(dictionary);
        }
        else
        {
            WriteIncrementalClassicXref(dictionary);
        }

        _stream.Flush();
    }

    private void WriteIncrementalClassicXref(CosDictionary trailer)
    {
        EnsureAllObjectsWritten();

        var xrefOffset = _position;
        var sb = new StringBuilder("xref\n");
        foreach (var (first, count) in Subsections(_appended!.Keys))
        {
            sb.Append(first.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(' ')
                .Append(count.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            for (var number = first; number < first + count; number++)
            {
                var (offset, generation) = _appended[number];
                sb.Append(offset.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(' ')
                    .Append(generation.ToString("D5", System.Globalization.CultureInfo.InvariantCulture)).Append(" n \n");
            }
        }

        WriteAscii(sb.ToString());
        trailer[CosNames.Size] = new CosInteger(IncrementalSize());
        WriteAscii("trailer\n");
        trailer.Write(this);
        WriteAscii($"\nstartxref\n{xrefOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n%%EOF\n");
    }

    private void WriteIncrementalXrefStream(CosDictionary trailer)
    {
        var xrefRef = Allocate();
        EnsureAllObjectsWritten(skipObjectNumber: xrefRef.ObjectNumber);

        var xrefOffset = _position;
        var entries = new SortedDictionary<int, (long Offset, int Generation)>(_appended!)
        {
            [xrefRef.ObjectNumber] = (xrefOffset, 0),
        };

        // Field widths: 1 byte type, 4 bytes offset (8 once an offset is past 4 GB), 2 bytes generation
        // (ISO 32000-2 §7.5.8.2). Offsets are never negative and generations never exceed 65535 (§7.3.10).
        var offsetWidth = entries.Values.Max(e => e.Offset) > uint.MaxValue ? 8 : 4;
        var rowWidth = 1 + offsetWidth + 2;
        var data = new byte[entries.Count * rowWidth];
        var row = 0;
        foreach (var (offset, generation) in entries.Values)
        {
            var entry = data.AsSpan(row++ * rowWidth, rowWidth);
            entry[0] = 1;
            if (offsetWidth == 8)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(entry[1..9], (ulong)offset);
            }
            else
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(entry[1..5], (uint)offset);
            }

            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(entry[(1 + offsetWidth)..], (ushort)Math.Clamp(generation, 0, ushort.MaxValue));
        }

        var index = new CosArray();
        foreach (var (first, count) in Subsections(entries.Keys))
        {
            index.Add(new CosInteger(first));
            index.Add(new CosInteger(count));
        }

        // The cross-reference stream itself is never encrypted (ISO 32000-2 §7.6.2).
        var xref = new CosStream(data) { AllowCompression = false, Encrypt = false };
        xref.Dictionary[CosNames.Type] = CosNames.XRef;
        xref.Dictionary[CosNames.Size] = new CosInteger(IncrementalSize());
        xref.Dictionary[CosNames.Index] = index;
        xref.Dictionary[CosNames.W] = CosArray.OfIntegers(1, offsetWidth, 2);
        foreach (var (key, value) in trailer.Entries)
        {
            xref.Dictionary[key] = value;
        }

        WriteObject(xrefRef, xref);
        WriteAscii($"startxref\n{xrefOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n%%EOF\n");
    }

    /// <summary>
    /// The /Size of an incremental section: one past the highest object number of the file so far (ISO 32000-2 §7.5.5),
    /// which is the next number this session would allocate unless the existing file (<see cref="ExistingSize"/>) or an
    /// object written here goes higher.
    /// </summary>
    private long IncrementalSize() =>
        Math.Max(Math.Max((long)_firstNumber + _offsets.Count, (long)_highestAppended + 1), ExistingSize);

    /// <summary>Runs of consecutive numbers, as (first, count) cross-reference subsections.</summary>
    private static List<(int First, int Count)> Subsections(IEnumerable<int> sortedNumbers)
    {
        var runs = new List<(int First, int Count)>();
        foreach (var number in sortedNumbers)
        {
            if (runs.Count > 0 && runs[^1].First + runs[^1].Count == number)
            {
                runs[^1] = (runs[^1].First, runs[^1].Count + 1);
            }
            else
            {
                runs.Add((number, 1));
            }
        }

        return runs;
    }

    /// <summary>Checks that every object allocated by this writer (in this session, when appending) was written.</summary>
    private void EnsureAllObjectsWritten(int skipObjectNumber = 0)
    {
        for (var i = _firstNumber == 0 ? 1 : 0; i < _offsets.Count; i++)
        {
            var number = _firstNumber + i;
            if (number != skipObjectNumber && _offsets[i] == UnwrittenOffset)
            {
                throw new InvalidOperationException($"Object {number} was allocated but never written.");
            }
        }
    }

    /// <summary>First 16 bytes of the SHA-256 over everything written so far. Deterministic for identical content.</summary>
    private byte[] ComputeFileId() => _hash.GetCurrentHash().AsSpan(0, 16).ToArray();

    /// <summary>The trailer /ID pair. Never encrypted, even in an encrypted document.</summary>
    private static CosArray FileIdArray(FileIdentifier fileId) =>
        new(new CosString(fileId.First) { Encrypt = false }, new CosString(fileId.Second) { Encrypt = false });

    private readonly record struct FileIdentifier(byte[] First, byte[] Second);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hash.Dispose();
        _stream.Flush();
    }
}
