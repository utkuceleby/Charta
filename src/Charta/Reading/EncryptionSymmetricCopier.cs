using Charta.Cos;
using Charta.Encryption;

namespace Charta.Reading;

/// <summary>
/// Copies a value loaded by <see cref="PdfDocumentReader"/> so that writing the copy through <see cref="PdfWriter"/>
/// with the document's own security handler encrypts exactly what the reader decrypted (ISO 32000-2 §7.6.2), and
/// nothing else. The reader's object graph is never modified; references are passed to <c>mapReference</c>
/// (with the current plain flag) so a writer can renumber them or keep them as they are.
/// </summary>
/// <remarks>
/// In a plain context (the /Encrypt dictionary, the objects it refers to, and the trailer) strings and streams are
/// written in the clear. A signature dictionary's /Contents is never encrypted (§7.6.2). A stream with a leading
/// /Crypt /Identity filter, or the metadata stream of a file with /EncryptMetadata false, stays unencrypted. A stream
/// with a leading named /Crypt filter (§7.4.10) was decrypted with that filter by the reader, so the /Crypt entry is
/// dropped and the stream is written under /StmF like any other.
/// </remarks>
internal sealed class EncryptionSymmetricCopier(PdfDocumentReader document, Func<CosReference, bool, CosValue> mapReference)
{
    /// <summary>
    /// A copy of <paramref name="value"/>. Recursion here follows only direct nesting, which the parser caps; it never
    /// follows a reference.
    /// </summary>
    public CosValue Copy(CosValue value, bool plain)
    {
        switch (value)
        {
            case CosReference reference:
                return mapReference(reference, plain);
            case CosString { Encrypt: true } s when plain:
                return new CosString(s.Bytes) { Encrypt = false };
            case CosArray array:
                var items = new CosArray();
                foreach (var item in array.Items)
                {
                    items.Add(Copy(item, plain));
                }

                return items;
            case CosDictionary dictionary:
                return CopyDictionary(dictionary, plain, skipLength: false);
            case CosStream stream:
                var crypt = LeadingCryptFilter(stream);
                // Parsed streams are PreEncoded (copied verbatim); a stream the caller created is not, so the writer
                // compresses it like any generated stream.
                var copy = new CosStream(stream.Data)
                {
                    PreEncoded = stream.PreEncoded,
                    AllowCompression = stream.AllowCompression,
                    Encrypt = stream.Encrypt && !plain && !IsUnencryptedStream(stream, crypt),
                };
                var copied = CopyDictionary(stream.Dictionary, plain, skipLength: true);
                if (crypt is not null and not "Identity")
                {
                    // The reader decrypted it with the named filter; it is written under /StmF like any stream.
                    DropLeadingCrypt(stream.Dictionary, copied);
                }

                foreach (var (key, entry) in copied.Entries)
                {
                    copy.Dictionary[key] = entry;
                }

                return copy;
            default:
                return value;
        }
    }

    private CosDictionary CopyDictionary(CosDictionary source, bool plain, bool skipLength)
    {
        var isSignature = StandardDecryptor.IsSignatureDictionary(source);
        var copy = new CosDictionary();
        foreach (var (key, value) in source.Entries)
        {
            if (skipLength && key.Equals(CosNames.Length))
            {
                continue; // rewritten by the stream itself
            }

            // A signature's /Contents is filled in after the byte ranges are hashed, so it is never encrypted.
            var keepPlain = plain || (isSignature && key.Value == "Contents");
            copy[key] = Copy(value, keepPlain);
        }

        return copy;
    }

    /// <summary>Streams the reader did not decrypt, so they must not be encrypted on the way out.</summary>
    private bool IsUnencryptedStream(CosStream stream, string? crypt) =>
        document.Security is { } security
        && ((stream.Dictionary.Get(CosNames.Type) is CosName { Value: "Metadata" } && !security.EncryptMetadata)
            || crypt == "Identity");

    /// <summary>The crypt filter named by a leading /Crypt stream filter (ISO 32000-2 §7.4.10), or null.</summary>
    private string? LeadingCryptFilter(CosStream stream)
    {
        if (document.Security is null)
        {
            return null;
        }

        var filter = document.Resolve(stream.Dictionary.Get(CosNames.Filter) ?? CosNull.Instance);
        var parms = document.Resolve(stream.Dictionary.Get(CosName.Get("DecodeParms")) ?? CosNull.Instance);
        if (filter is CosArray { Count: > 0 } filters)
        {
            filter = document.Resolve(filters[0]);
            parms = parms is CosArray { Count: > 0 } parmsArray ? document.Resolve(parmsArray[0]) : CosNull.Instance;
        }

        if (filter is not CosName { Value: "Crypt" })
        {
            return null;
        }

        return parms is CosDictionary p && document.Resolve(p.Get(CosName.Get("Name")) ?? CosNull.Instance) is CosName n
            ? n.Value
            : "Identity";
    }

    /// <summary>Removes the leading /Crypt entry from the copy's /Filter and its slot in /DecodeParms.</summary>
    private void DropLeadingCrypt(CosDictionary source, CosDictionary copy)
    {
        var filter = document.Resolve(source.Get(CosNames.Filter) ?? CosNull.Instance);
        var parmsKey = CosName.Get("DecodeParms");
        var parms = document.Resolve(source.Get(parmsKey) ?? CosNull.Instance);
        if (filter is not CosArray { Count: > 0 } filters)
        {
            copy.Remove(CosNames.Filter);
            copy.Remove(parmsKey);
            return;
        }

        var rest = new CosArray();
        for (var i = 1; i < filters.Count; i++)
        {
            rest.Add(Copy(filters[i], plain: false));
        }

        var restParms = new CosArray();
        var anyParms = false;
        if (parms is CosArray parmsArray)
        {
            for (var i = 1; i < filters.Count; i++)
            {
                var item = i < parmsArray.Count ? Copy(parmsArray[i], plain: false) : CosNull.Instance;
                anyParms |= item is not CosNull;
                restParms.Add(item);
            }
        }

        copy.Remove(CosNames.Filter);
        copy.Remove(parmsKey);
        if (rest.Count == 0)
        {
            return;
        }

        copy[CosNames.Filter] = rest.Count == 1 ? rest[0] : rest;
        if (anyParms)
        {
            copy[parmsKey] = restParms.Count == 1 ? restParms[0] : restParms;
        }
    }
}
