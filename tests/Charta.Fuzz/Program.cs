using Charta.Fonts;
using Charta.Fuzz;
using Charta.Imaging;
using SharpFuzz;

// Coverage-guided fuzz harness for Charta's parsers, driven by libfuzzer-dotnet + SharpFuzz.
// FUZZ_TARGET (sfnt|png|jpeg|pdf|form|svg|html|gpos) selects the target (form: the PDFFiller open, fill and save sequence; svg and html: render into a document; gpos: the GPOS pair kerning); seed corpora live under corpus/ in the repository.
// With file arguments the selected target runs once per file and the process exits, without libFuzzer.
//
// The contract each parser must uphold on any input: throw its own format exception or succeed —
// never any other exception, and never hang or run out of memory (libFuzzer's rss/time limits catch
// those). Only the expected format exception is swallowed; anything else escapes and is a finding.

var target = Environment.GetEnvironmentVariable("FUZZ_TARGET") ?? "sfnt";
Action<ReadOnlyMemory<byte>> run = target switch
{
    "png" => FuzzPng,
    "jpeg" => FuzzJpeg,
    "pdf" => FuzzPdf,
    "form" => FormFuzzTarget.Run,
    "svg" => SvgFuzzTarget.Run,
    "html" => HtmlFuzzTarget.Run,
    "gpos" => GposFuzzTarget.Run,
    _ => FuzzSfnt,
};

if (args.Length > 0)
{
    foreach (var path in args)
    {
        run(File.ReadAllBytes(path));
    }

    return 0;
}

Fuzzer.LibFuzzer.Run(data => run(data.ToArray()));
return 0;

static void FuzzSfnt(ReadOnlyMemory<byte> data)
{
    try
    {
        var font = SfntFont.Parse(data);
        // Exercise the tables the layout engine touches, so malformed offsets are hit too.
        for (ushort gid = 0; gid < font.NumGlyphs; gid++)
        {
            try
            {
                _ = font.GetGlyphData(gid);
            }
            catch (FontFormatException)
            {
            }
        }

        _ = font.MapCodepoint('A');
    }
    catch (FontFormatException)
    {
    }
}

static void FuzzPng(ReadOnlyMemory<byte> data)
{
    try
    {
        _ = PngDecoder.Decode(data);
    }
    catch (ImageFormatException)
    {
    }
}

static void FuzzJpeg(ReadOnlyMemory<byte> data)
{
    try
    {
        _ = JpegParser.Parse(data);
    }
    catch (ImageFormatException)
    {
    }
}

static void FuzzPdf(ReadOnlyMemory<byte> data) => PdfFuzzTarget.Run(data);
