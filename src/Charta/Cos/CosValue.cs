namespace Charta.Cos;

/// <summary>Base of the COS (Carousel Object System) value model defined in ISO 32000-2 §7.3.</summary>
internal abstract class CosValue
{
    public abstract void Write(PdfWriter writer);
}

internal sealed class CosNull : CosValue
{
    public static readonly CosNull Instance = new();

    private CosNull()
    {
    }

    public override void Write(PdfWriter writer) => writer.WriteAscii("null");
}

internal sealed class CosBoolean : CosValue
{
    public static readonly CosBoolean True = new(true);
    public static readonly CosBoolean False = new(false);

    private CosBoolean(bool value) => Value = value;

    public bool Value { get; }

    public static CosBoolean Of(bool value) => value ? True : False;

    public override void Write(PdfWriter writer) => writer.WriteAscii(Value ? "true" : "false");
}

internal sealed class CosInteger(long value) : CosValue
{
    public long Value { get; } = value;

    public override void Write(PdfWriter writer) => writer.WriteAscii(Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

internal sealed class CosReal(double value) : CosValue
{
    public double Value { get; } = value;

    public override void Write(PdfWriter writer) => writer.WriteAscii(Format(Value));

    /// <summary>The largest magnitude a real may have (ISO 32000-2 Annex C, Table C.1: about ±3.403 × 10^38).</summary>
    internal const double MaxMagnitude = 3.4e38;

    /// <summary>
    /// Formats with capped precision and no exponent so output stays deterministic across platforms. A magnitude past
    /// <see cref="MaxMagnitude"/> is clamped to it, so the token stays a valid PDF real of bounded length; a value that is
    /// not finite is written as 0, never as "NaN" or "Infinity".
    /// </summary>
    internal static string Format(double value)
    {
        var safe = double.IsFinite(value) ? Math.Clamp(value, -MaxMagnitude, MaxMagnitude) : 0;
        return safe.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
    }
}
