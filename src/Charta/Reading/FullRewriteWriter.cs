using System.Globalization;
using Charta.Cos;

namespace Charta.Reading;

/// <summary>
/// Writes an opened document (with any changes made through <see cref="PdfDocumentReader.Replace"/>,
/// <see cref="PdfDocumentReader.MarkChanged"/> and <see cref="PdfDocumentReader.Add"/>) as a brand-new file through
/// <see cref="PdfWriter"/> (ISO 32000-2 §7.5). Only objects reachable from the trailer /Root and /Info are written,
/// renumbered densely from 1; object streams are expanded into plain indirect objects. Streams read from the file
/// are copied verbatim (<see cref="CosStream.PreEncoded"/>); streams the caller created are compressed like generated
/// ones. The reader's own object graph is never modified: every written value is a
/// translated copy, so the reader stays usable (a second write, or further edits) afterwards.
/// </summary>
/// <remarks>
/// An encrypted input stays encrypted with its own security handler and /Encrypt dictionary (whose strings, and those
/// of the objects it refers to, are written in the clear) and its original /ID[0], which the revision 2 to 4 keys
/// depend on (§7.6.4.3.2). Which strings and streams stay unencrypted is decided by
/// <see cref="EncryptionSymmetricCopier"/>.
/// </remarks>
internal static class FullRewriteWriter
{
    private const int MaxReferenceChain = 32;
    private const int HeaderWindow = 1024;

    /// <summary>
    /// Writes the document. <paramref name="overrides"/> (see <see cref="WriteOverrides"/>) gives values written in place
    /// of some indirect objects for this write only; what they refer to is followed like any other reference.
    /// </summary>
    public static void Write(PdfDocumentReader document, Stream output, PdfWriterOptions options, IReadOnlyDictionary<CosReference, CosValue>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);
        var byNumber = WriteOverrides.Normalize(document, overrides);
        using var writer = new PdfWriter(output, options) { Encryptor = document.Security };
        new Job(document, writer, byNumber).Run();
    }

    private sealed class Job(PdfDocumentReader document, PdfWriter writer, Dictionary<int, CosValue> overrides)
    {
        private readonly Dictionary<int, CosReference> _map = [];
        private readonly Queue<(CosReference Target, CosValue Source, bool Plain)> _pending = new();
        private EncryptionSymmetricCopier? _copier;

        public void Run()
        {
            writer.WriteHeader(HeaderVersion(document.OriginalBytes.Span));

            var trailer = document.Trailer;
            var root = Enter(trailer.Get(CosNames.Root), plain: false)
                ?? throw new PdfFormatException("Trailer has no usable /Root catalog", 0);
            var infoValue = trailer.Get(CosNames.Info);
            var info = infoValue is not null && document.Resolve(infoValue) is CosDictionary ? Enter(infoValue, plain: false) : null;

            // Entered before anything is translated, so a dictionary that is also reachable another way is still written plain.
            CosReference? encrypt = null;
            if (document.Security is not null && trailer.Get(CosName.Get("Encrypt")) is { } encryptValue
                && document.Resolve(encryptValue) is CosDictionary)
            {
                encrypt = Enter(encryptValue, plain: true);
            }

            // Breadth-first over the reference graph with a work queue (no recursion across objects), so object
            // numbers are assigned and written in the same order.
            while (_pending.Count > 0)
            {
                var (target, source, plain) = _pending.Dequeue();
                writer.WriteObject(target, Translate(source, plain));
            }

            // An encrypted file keeps its /ID[0] even when it is empty: the R2–R4 file key depends on it (§7.6.4.3.2).
            var fileId0 = document.FileId0.Length > 0 || document.Security is not null ? document.FileId0 : null;
            writer.WriteTrailer(root, info, encrypt, fileId0);
        }

        /// <summary>
        /// Gives a value an object number in the output and queues it: a reference maps to the number of its final
        /// target (chains of references are flattened); a direct value gets a new object of its own. Null when the
        /// value is absent, free or broken.
        /// </summary>
        private CosReference? Enter(CosValue? value, bool plain)
        {
            switch (value)
            {
                case null or CosNull:
                    return null;
                case CosReference reference:
                    return EnterReference(reference, plain);
                default:
                    var created = writer.Allocate();
                    _pending.Enqueue((created, value, plain));
                    return created;
            }
        }

        private CosReference? EnterReference(CosReference reference, bool plain)
        {
            CosValue value = CosNull.Instance;
            for (var hops = 0; hops < MaxReferenceChain; hops++)
            {
                value = overrides.TryGetValue(reference.ObjectNumber, out var replacement) ? replacement : document.GetObject(reference);
                if (value is not CosReference next)
                {
                    break;
                }

                reference = next;
                value = CosNull.Instance;
            }

            if (value is CosNull)
            {
                return null;
            }

            if (_map.TryGetValue(reference.ObjectNumber, out var existing))
            {
                return existing;
            }

            var created = writer.Allocate();
            _map[reference.ObjectNumber] = created;
            _pending.Enqueue((created, value, plain));
            return created;
        }

        /// <summary>A copy of <paramref name="value"/> with references remapped (see <see cref="EncryptionSymmetricCopier"/>).</summary>
        private CosValue Translate(CosValue value, bool plain) =>
            (_copier ??= new EncryptionSymmetricCopier(document, Remap)).Copy(value, plain);

        private CosValue Remap(CosReference reference, bool plain) =>
            (CosValue?)EnterReference(reference, plain) ?? CosNull.Instance;
    }

    /// <summary>The input's header version when it is above 1.7 (that is, 2.0), otherwise "1.7".</summary>
    private static string HeaderVersion(ReadOnlySpan<byte> bytes)
    {
        var window = bytes[..Math.Min(bytes.Length, HeaderWindow)];
        var at = window.IndexOf("%PDF-"u8);
        if (at >= 0 && at + 8 <= window.Length
            && window[at + 5] is >= (byte)'0' and <= (byte)'9' && window[at + 6] == (byte)'.'
            && window[at + 7] is >= (byte)'0' and <= (byte)'9')
        {
            int major = window[at + 5] - '0';
            int minor = window[at + 7] - '0';
            if (major > 1 || (major == 1 && minor > 7))
            {
                return string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}");
            }
        }

        return "1.7";
    }
}
