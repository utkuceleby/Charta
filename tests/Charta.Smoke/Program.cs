using System.Security.Cryptography;
using Charta;
using Charta.Cos;
using Charta.Fonts;
using Charta.Imaging;
using Charta.Smoke;

// AOT/JIT parity smoke tool: writes the scaffolding documents and prints their SHA-256 hashes.
// CI publishes this with NativeAOT, runs both variants, and compares the hashes byte for byte.
// Also serves as the golden-file generator: pass a target directory to (re)write the golden PDFs.

var targetDirectory = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
Directory.CreateDirectory(targetDirectory);

var classicUncompressed = new PdfWriterOptions { XrefMode = XrefMode.Classic, CompressStreams = false };
var streamUncompressed = new PdfWriterOptions { XrefMode = XrefMode.Stream, CompressStreams = false };
var streamCompressed = new PdfWriterOptions { XrefMode = XrefMode.Stream, CompressStreams = true };

Emit("hello-classic.pdf", stream => HelloPdf.Write(stream, classicUncompressed));
Emit("hello-xrefstream.pdf", stream => HelloPdf.Write(stream, streamUncompressed));
Emit("hello-compressed.pdf", stream => HelloPdf.Write(stream, streamCompressed), golden: false);

var font = SyntheticFont.Build();
Emit("font-sample.pdf", stream => FontSampleDocument.Write(stream, font, "CAB", classicUncompressed));
Emit("font-sample-compressed.pdf", stream => FontSampleDocument.Write(stream, font, "CAB", streamCompressed), golden: false);

// 2x2 RGBA PNG (red, semi-green / blue, translucent white) — exercises decode, SMask, and placement.
byte[] rgbaPixels =
[
    255, 0, 0, 255, 0, 255, 0, 128,
    0, 0, 255, 255, 255, 255, 255, 64,
];
var png = PngFixtures.Build(2, 2, 8, colorType: 6, rgbaPixels, filterType: 4);
Emit("image-sample.pdf", stream => ImageSampleDocument.Write(stream, png, classicUncompressed));

Emit("layout-sample.pdf", stream => LayoutSample.Build().Generate(stream, classicUncompressed));
Emit("layout-sample-compressed.pdf", stream => LayoutSample.Build().Generate(stream, streamCompressed), golden: false);

Charta.FontManager.RegisterFont(font);
Emit("fluent-sample.pdf", stream => FluentSample.Build().Generate(stream, classicUncompressed, Charta.OverflowBehavior.Clip));
Emit("fluent-sample-compressed.pdf", stream => FluentSample.Build().GeneratePdf(stream), golden: false);

// A PDF/A-2b sample for the veraPDF compliance gate (never golden).
Emit(
    "pdfa-sample.pdf",
    // The synthetic font maps only A/B/C, so the text uses only those — PDF/A forbids showing the
    // .notdef glyph, which any unmapped character (including a space) would produce.
    stream => Charta.Document.Create(d =>
    {
        d.Metadata(m => m.Title("Charta PDF/A sample").Author("Charta"));
        d.Page(page => page.Content().Text("CABCABCAB").FontSize(12));
    }).GeneratePdf(stream, new Charta.PdfSaveOptions { Conformance = Charta.PdfConformance.PdfA2b }),
    golden: false);

// A PDF/UA-1 (tagged, accessible) sample for the veraPDF ua1 gate (never golden). A title is
// mandatory for UA; the synthetic font maps only A/B/C so text stays within that set, and the
// canvas figure carries alternate text.
Emit(
    "ua-sample.pdf",
    stream => Charta.Document.Create(d =>
    {
        d.Metadata(m => m.Title("Charta PDF/UA sample").Author("Charta"));
        d.Page(page => page.Content().Column(col =>
        {
            col.Item().Text("ABC").FontSize(20).Heading(1);
            col.Item().Text("CABCABCAB").FontSize(12);
            col.Item().Canvas(60, 40, c => c.Rectangle(0, 0, 60, 40).Fill(Charta.Color.Black), altText: "A black rectangle.");
        }));
    }).GeneratePdf(stream, new Charta.PdfSaveOptions { Conformance = Charta.PdfConformance.PdfUA1, Language = "en-US" }),
    golden: false);

// Charta.PDFFiller under NativeAOT: fills a tiny form and saves it as a full rewrite. The output is deterministic, so
// the JIT and AOT hashes must match (never golden).
Emit("form-fill.pdf", FormFillSample.Write, golden: false);

if (MultiScriptSample.Build() is { } multiScript)
{
    Emit("multiscript-sample.pdf", stream => multiScript.GeneratePdf(stream), golden: false);
}

// Optional second argument: a real font file to exercise the pipeline with (system-dependent, never golden).
if (args.Length > 1)
{
    var realFont = File.ReadAllBytes(args[1]);
    Emit(
        "real-font-sample.pdf",
        stream => FontSampleDocument.Write(stream, realFont, "Merhaba Charta 0123456789", streamCompressed),
        golden: false);
}

void Emit(string fileName, Action<Stream> write, bool golden = true)
{
    // Non-golden variants still exercise the writer under AOT and feed the qpdf CI check.
    var path = Path.Combine(targetDirectory, fileName);
    using (var file = File.Create(path))
    {
        write(file);
    }

    var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    Console.WriteLine($"{fileName} {hash}{(golden ? string.Empty : " (not golden)")}");
}
