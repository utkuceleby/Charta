namespace Charta.PDFFiller.Filling;

/// <summary>
/// The style override of one <see cref="TextField.SetValue(string, Action{IFieldStyle})"/> call. It is only recorded
/// here; the appearance pass applies it on top of the field's /DA.
/// </summary>
internal sealed class FieldStyleOptions : IFieldStyle
{
    /// <summary>The fixed font size in points (0 = auto-size), or null for the field's own.</summary>
    internal double? FontSizePoints { get; private set; }

    /// <summary>The text color, or null for the field's own.</summary>
    internal Color? TextColor { get; private set; }

    /// <summary>The font family, or null for the field's own font.</summary>
    internal string? Family { get; private set; }

    /// <inheritdoc />
    public IFieldStyle FontSize(double points)
    {
        if (double.IsNaN(points) || double.IsInfinity(points) || points < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(points), points, "The font size must be a finite number of points, 0 or more (0 = auto-size).");
        }

        FontSizePoints = points;
        return this;
    }

    /// <inheritdoc />
    public IFieldStyle FontColor(Color color)
    {
        TextColor = color;
        return this;
    }

    /// <inheritdoc />
    public IFieldStyle FontFamily(string family)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(family);
        Family = family;
        return this;
    }
}
