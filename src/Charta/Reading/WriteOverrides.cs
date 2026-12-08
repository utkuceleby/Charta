using Charta.Cos;

namespace Charta.Reading;

/// <summary>
/// Write-time overrides of the writers (<see cref="FullRewriteWriter"/>, <see cref="IncrementalUpdateWriter"/>): a value
/// written in place of an indirect object for one save only. The reader's graph is not touched, so the next save sees
/// the document as it was (a caller's save-scoped edits, such as dropping an entry from the catalog in one output,
/// never leak into later saves). An override is keyed by object number; the generation of the key is ignored and the
/// object keeps the generation its cross-reference entry gives it.
/// </summary>
internal static class WriteOverrides
{
    /// <summary>
    /// The overrides by object number. Throws <see cref="ArgumentOutOfRangeException"/> for a number that is not in use
    /// (the rule of <see cref="PdfDocumentReader.Replace"/>), <see cref="InvalidOperationException"/> for an object stream
    /// that holds other objects (also like Replace) and <see cref="ArgumentNullException"/> for a null value.
    /// </summary>
    internal static Dictionary<int, CosValue> Normalize(PdfDocumentReader document, IReadOnlyDictionary<CosReference, CosValue>? overrides)
    {
        var byNumber = new Dictionary<int, CosValue>();
        if (overrides is null)
        {
            return byNumber;
        }

        foreach (var (reference, value) in overrides)
        {
            ArgumentNullException.ThrowIfNull(reference, nameof(overrides));
            ArgumentNullException.ThrowIfNull(value, nameof(overrides));
            var number = reference.ObjectNumber;
            if (number <= 0 || (number >= document.NextObjectNumber && !document.Xref.Entries.ContainsKey(number)))
            {
                throw new ArgumentOutOfRangeException(nameof(overrides), reference, "An override must name an object in use");
            }

            document.RejectObjectStreamContainer(reference);
            byNumber[number] = value;
        }

        return byNumber;
    }
}
