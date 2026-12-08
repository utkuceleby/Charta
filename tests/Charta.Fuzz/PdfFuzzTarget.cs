using Charta.Cos;
using Charta.Reading;

namespace Charta.Fuzz;

/// <summary>
/// The one exercise sequence of the <c>pdf</c> fuzz target: open, resolve every cross-reference entry, walk the
/// pages and decode each page's content streams. Decoded bytes are bounded by the reader's own read budget
/// (<see cref="PdfDocumentReader.DecodeStream"/>); the harness bounds only the number of entries, pages and content
/// items it visits. Only <see cref="PdfFormatException"/> and
/// <see cref="PdfPasswordException"/> are swallowed; anything else is a finding. Shared (linked) with the
/// corpus replay test, so it must not depend on SharpFuzz.
/// </summary>
internal static class PdfFuzzTarget
{
    // A harness must not hang: bound the work done per input.
    private const int MaxEntries = 100_000;
    private const int MaxContents = 1_000;
    private const int MaxPages = 1_000;

    public static void Run(ReadOnlyMemory<byte> data)
    {
        try
        {
            using var reader = PdfDocumentReader.Open(new MemoryStream(data.ToArray()));

            var resolved = 0;
            foreach (var number in reader.Xref.Entries.Keys.ToArray())
            {
                if (++resolved > MaxEntries)
                {
                    break;
                }

                _ = reader.GetObject(new CosReference(number));
            }

            var items = 0;
            foreach (var page in reader.Pages.Take(MaxPages))
            {
                var contents = reader.Resolve(page.Dictionary.Get(CosName.Get("Contents")) ?? CosNull.Instance);
                var values = contents is CosArray array ? array.Items : [contents];
                foreach (var item in values)
                {
                    // Every item counts, streams or not, so a huge /Contents array of junk is bounded too.
                    if (++items > MaxContents)
                    {
                        return;
                    }

                    if (reader.Resolve(item) is CosStream stream)
                    {
                        _ = reader.DecodeStream(stream);
                    }
                }
            }
        }
        catch (PdfFormatException)
        {
        }
        catch (PdfPasswordException)
        {
        }
    }
}
