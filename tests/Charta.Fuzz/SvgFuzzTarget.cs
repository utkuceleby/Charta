using System.Text;
using Charta.Smoke;
using Charta.Svg;

namespace Charta.Fuzz;

/// <summary>
/// The one exercise sequence of the <c>svg</c> fuzz target: decode the input as UTF-8, parse it as an SVG image and
/// render it into a one-page document written to a null stream. Only <see cref="SvgFormatException"/> is
/// swallowed; anything else is a finding. Shared (linked) with the corpus replay test, so it must not depend on
/// SharpFuzz.
/// </summary>
internal static class SvgFuzzTarget
{
    static SvgFuzzTarget() => FontManager.RegisterFont(SyntheticFont.Build());

    public static void Run(ReadOnlyMemory<byte> data)
    {
        var svg = Encoding.UTF8.GetString(data.Span);
        try
        {
            var document = Document.Create(doc => doc.Page(page => page.Content().Svg(svg)));
            document.GeneratePdf(Stream.Null);
        }
        catch (SvgFormatException)
        {
        }
    }
}
