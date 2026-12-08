using System.Text;
using Charta.Html;
using Charta.Smoke;

namespace Charta.Fuzz;

/// <summary>
/// The one exercise sequence of the <c>html</c> fuzz target: decode the input as UTF-8 and render it as an HTML
/// fragment into a one-page document written to a null stream, collecting unsupported-markup reports into nowhere.
/// No exception may escape, whatever the markup. Shared (linked) with the corpus replay test, so it must not depend
/// on SharpFuzz.
/// </summary>
internal static class HtmlFuzzTarget
{
    static HtmlFuzzTarget() => FontManager.RegisterFont(SyntheticFont.Build());

    public static void Run(ReadOnlyMemory<byte> data)
    {
        var html = Encoding.UTF8.GetString(data.Span);
        var options = new HtmlRenderOptions { OnUnsupported = _ => { } };
        var document = Document.Create(doc => doc.Page(page => page.Content().Html(html, options)));
        document.GeneratePdf(Stream.Null);
    }
}
