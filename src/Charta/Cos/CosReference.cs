namespace Charta.Cos;

/// <summary>
/// An indirect object reference (ISO 32000-2 §7.3.10). Generation is 0 in freshly generated files; read
/// files may carry other generations. Equality is by (object number, generation).
/// </summary>
internal sealed class CosReference(int objectNumber, int generation = 0) : CosValue, IEquatable<CosReference>
{
    public int ObjectNumber { get; } = objectNumber;

    public int Generation { get; } = generation;

    public override void Write(PdfWriter writer) =>
        writer.WriteAscii(string.Create(
            System.Globalization.CultureInfo.InvariantCulture, $"{ObjectNumber} {Generation} R"));

    public bool Equals(CosReference? other) =>
        other is not null && other.ObjectNumber == ObjectNumber && other.Generation == Generation;

    public override bool Equals(object? obj) => Equals(obj as CosReference);

    public override int GetHashCode() => HashCode.Combine(ObjectNumber, Generation);
}
