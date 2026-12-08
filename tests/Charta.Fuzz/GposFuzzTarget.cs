using Charta.Fonts;

namespace Charta.Fuzz;

/// <summary>
/// The one exercise sequence of the <c>gpos</c> fuzz target: parse the input as an SFNT font, build its GPOS pair
/// kerning and query every glyph pair among the first 64 glyphs. Only <see cref="FontFormatException"/> from the
/// parse is swallowed; building and querying the kerning must never throw. Shared (linked) with the corpus replay
/// test, so it must not depend on SharpFuzz.
/// </summary>
internal static class GposFuzzTarget
{
    private const int MaxGlyphs = 64;

    public static void Run(ReadOnlyMemory<byte> data)
    {
        SfntFont font;
        try
        {
            font = SfntFont.Parse(data);
        }
        catch (FontFormatException)
        {
            return;
        }

        var kerning = GposKerning.TryCreate(font);
        if (kerning is null)
        {
            return;
        }

        var count = Math.Min((int)font.NumGlyphs, MaxGlyphs);
        for (var left = 0; left < count; left++)
        {
            for (var right = 0; right < count; right++)
            {
                _ = kerning.GetAdjustment((ushort)left, (ushort)right);
            }
        }
    }
}
