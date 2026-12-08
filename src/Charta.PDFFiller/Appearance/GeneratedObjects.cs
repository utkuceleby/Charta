using System.Security.Cryptography;
using Charta.Cos;
using Charta.Reading;

namespace Charta.PDFFiller.Appearance;

/// <summary>
/// The objects the filler adds to a document (appearance streams, embedded fonts), one per distinct content for the life
/// of a form. A second save of the same session builds the same objects again; this gives back the references the first
/// save made, so the session does not collect unreachable copies, an incremental update does not append them, and
/// the same input and fills give the same bytes however often a form is saved (ISO 32000-2 §7.5.6, §7.3.10).
/// </summary>
internal sealed class GeneratedObjects
{
    private static readonly PdfWriterOptions Plain = new() { CompressStreams = false };

    private readonly Dictionary<string, CosReference> _byContent = new(StringComparer.Ordinal);

    /// <summary>The keys in the order they were added, so a failed pass can take its own back (<see cref="RollBack"/>).</summary>
    private readonly List<string> _added = [];

    /// <summary>The number of distinct objects added so far.</summary>
    internal int Count => _byContent.Count;

    /// <summary>A mark of the current state, for <see cref="RollBack"/>.</summary>
    internal int Checkpoint() => _added.Count;

    /// <summary>
    /// Forgets every object added since <paramref name="checkpoint"/>, so a later save does not reuse what a failed pass
    /// made (the objects stay in the reader, unreferenced by this cache).
    /// </summary>
    internal void RollBack(int checkpoint)
    {
        for (var i = _added.Count - 1; i >= checkpoint; i--)
        {
            _byContent.Remove(_added[i]);
        }

        _added.RemoveRange(checkpoint, _added.Count - checkpoint);
    }

    /// <summary>
    /// Adds <paramref name="value"/> to <paramref name="reader"/> unless an object with the same serialisation (stream
    /// data included) was added through this instance before; returns its reference. References inside the value are
    /// compared as written, so objects that point at the same earlier object match.
    /// </summary>
    internal CosReference Add(PdfDocumentReader reader, CosValue value)
    {
        var key = KeyOf(value);
        if (!_byContent.TryGetValue(key, out var reference))
        {
            reference = reader.Add(value);
            _byContent[key] = reference;
            _added.Add(key);
        }

        return reference;
    }

    private static string KeyOf(CosValue value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new PdfWriter(buffer, Plain))
        {
            value.Write(writer);
        }

        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }
}
