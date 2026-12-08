using System.Globalization;

namespace Charta.Svg;

/// <summary>Number parsing shared by the SVG attribute readers: invariant culture, finite values only.</summary>
internal static class SvgNumber
{
    /// <summary>Parses a finite number; on failure <paramref name="value"/> is 0.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out double value)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value))
        {
            return true;
        }

        value = 0;
        return false;
    }
}
