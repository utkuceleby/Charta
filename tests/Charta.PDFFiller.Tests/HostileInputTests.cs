using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.PDFFiller.Saving;
using Charta.Reading;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Hostile inputs (an XMP scan bomb, quadratic loops over options, widgets, pages and pending diagnostics, a large
/// shared appearance stream) must finish in bounded time with only documented outcomes, and every reader diagnostic
/// code maps.
/// </summary>
public class HostileInputTests
{
    private const string PdfANs = "http://www.aiim.org/pdfa/ns/id/";

    // ---- XMP conformance scan (ConformanceDetector) ----------------------------------------------------------------

    [Theory]
    [InlineData("xmlns:pdfaid=\"http://example.com/other/\" pdfaid:part=\"2\"", "", null)] // customary prefix bound elsewhere
    [InlineData("xmlns:pdfaid=\"http://example.com/other/\"", "<pdfaid:part>2</pdfaid:part>", null)]
    [InlineData("pdfaid:part=\"1\"", "", 1)] // customary prefix, not bound at all
    [InlineData("xmlns:a=\"http://www.aiim.org/pdfa/ns/id/\" a:part=\"3\"", "", 3)]
    [InlineData("", "<part xmlns=\"http://www.aiim.org/pdfa/ns/id/\">2</part>", 2)] // default namespace on the element
    [InlineData("xmlns=\"http://www.aiim.org/pdfa/ns/id/\"", "<part>3</part>", 3)] // default namespace from an ancestor
    [InlineData("", "<part xmlns=\"http://example.com/other/\">2</part>", null)]
    [InlineData("", "<part>2</part>", null)]
    public void ConformanceDetector_PrefixRules(string attributes, string elements, int? pdfA)
    {
        var conformance = Detect(Xmp(attributes, elements));

        Assert.Equal(pdfA, conformance.PdfAPart);
    }

    [Fact]
    public void ConformanceDetector_PartBomb_StaysBounded()
    {
        // Many '<pdfaid:part' start tags with no '>' until the very end, where no number follows: each one used to scan
        // to the end of the text.
        var sb = new StringBuilder("<x:xmpmeta xmlns:pdfaid=\"" + PdfANs + "\">");
        for (var i = 0; i < 200_000; i++)
        {
            sb.Append("<pdfaid:part");
        }

        sb.Append(">x</pdfaid:part></x:xmpmeta>");
        var xmp = Encoding.UTF8.GetBytes(sb.ToString());

        var conformance = Bounded(TimeSpan.FromSeconds(5), () => Detect(xmp));

        Assert.Null(conformance.PdfAPart);
    }

    [Fact]
    public void ConformanceDetector_OneMillionNamespaceDeclarations_StaysBounded()
    {
        // Every declaration binds a new prefix to the PDF/A namespace; each prefix used to cost a full pass.
        var sb = new StringBuilder("<x:xmpmeta><rdf:Description ");
        for (var i = 0; i < 1_000_000; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"xmlns:p{i}=\"{PdfANs}\" ");
        }

        sb.Append("/></x:xmpmeta>");
        var xmp = Encoding.UTF8.GetBytes(sb.ToString());

        var conformance = Bounded(TimeSpan.FromSeconds(10), () => Detect(xmp));

        Assert.Null(conformance.PdfAPart);
    }

    // ---- Quadratic loops -------------------------------------------------------------------------------------------

    private const int Many = 50_000;

    [Fact]
    public void Choice_ManyOptions_SelectAllAndSave_StaysBounded()
    {
        var options = string.Join(' ', Enumerable.Range(0, Many).Select(i => $"(o{i})"));
        var bytes = Raw(0, [$"<< /T (list) /FT /Ch /Ff {1 << 21} /Opt [{options}] /DA (/Helv 0 Tf 0 g) /Rect [0 0 100 100] >>"]);
        using var form = PdfForm.Open(bytes);
        var values = Enumerable.Range(0, Many).Select(i => $"o{Many - 1 - i}").ToArray();

        var result = Bounded(TimeSpan.FromSeconds(5), () =>
        {
            form.Choice("list").Select(values);
            using var output = new MemoryStream();
            return form.Save(output);
        });

        Assert.Equal(Many, form.Choice("list").SelectedValues.Count);
        Assert.NotNull(result);
    }

    [Fact]
    public void CheckBox_ManyWidgetsWithDistinctOnStates_StaysBounded()
    {
        var nodes = new List<string> { $"<< /T (c) /FT /Btn /Kids [{string.Join(' ', Enumerable.Range(0, Many).Select(i => $"{i + 6} 0 R"))}] >>" };
        for (var i = 0; i < Many; i++)
        {
            nodes.Add($"<< /Subtype /Widget /Parent 5 0 R /Rect [0 0 10 10] /AP << /N << /S{i} null /Off null >> >> >>");
        }

        using var form = PdfForm.Open(Raw(0, nodes));

        var states = Bounded(TimeSpan.FromSeconds(10), () =>
        {
            var box = form.CheckBox("c");
            box.Check();
            return box.OnStates;
        });

        Assert.Equal(Many, states.Count);
    }

    [Fact]
    public void ManyTextFieldsOverMaxLen_SetValue_StaysBounded()
    {
        var nodes = Enumerable.Range(0, Many).Select(i => $"<< /T (t{i}) /FT /Tx /MaxLen 1 /Rect [0 0 10 10] >>").ToList();
        using var form = PdfForm.Open(Raw(0, nodes));

        Bounded(TimeSpan.FromSeconds(15), () =>
        {
            for (var i = 0; i < Many; i++)
            {
                form.Text($"t{i}").SetValue("too long");
            }

            // Setting a field again replaces its stale report.
            form.Text("t0").SetValue("still too long");
            return 0;
        });

        Assert.Equal(Many, form.PendingDiagnostics.Count(d => d.Code == FormDiagnosticCode.ValueExceedsMaxLen));
    }

    [Fact]
    public void ManyWidgetsFoundByTheirPEntry_OpenStaysBounded()
    {
        // No page lists the widgets in /Annots, so each is placed by its /P: that lookup used to walk every page.
        const int Pages = 2 * Many;
        var nodes = Enumerable.Range(0, Pages).Select(i => $"<< /T (w{i}) /FT /Tx /Rect [0 0 10 10] /P {3 + i} 0 R >>").ToList();
        var bytes = Raw(Pages, nodes);

        using var form = Bounded(TimeSpan.FromSeconds(30), () => PdfForm.Open(bytes));

        Assert.Equal(Pages, form.Fields.Count);
        Assert.Equal(form.Reader.Pages[Pages - 1].Reference, form.Text($"w{Pages - 1}").Node.Widgets[0].Page!.Reference);
    }

    [Fact]
    public void List_ManySelectedIndices_AppearanceStaysBounded()
    {
        // /I names the last of 400,000 options 1,000,000 times and the field has no /V: each index used to be looked up
        // by a linear scan of the options.
        const int Options = 400_000;
        var options = string.Join(' ', Enumerable.Range(0, Options).Select(i => $"(o{i})"));
        var indices = string.Join(' ', Enumerable.Repeat((Options - 1).ToString(CultureInfo.InvariantCulture), 1_000_000));
        var bytes = Raw(0, [$"<< /T (list) /FT /Ch /Ff {1 << 21} /Opt [{options}] /I [{indices}] /TI {Options - 1} /DA (/Helv 10 Tf 0 g) /Rect [0 0 100 100] >>"]);
        using var form = PdfForm.Open(bytes);
        var node = form.Choice("list").Node;

        // The widget has no appearance and its field is flattened, so the pass draws one from /I.
        var pass = new Appearance.AppearancePass(form, new PdfFormSaveOptions()) { Flattened = new HashSet<FieldNode> { node } };
        Bounded(TimeSpan.FromSeconds(15), pass.Run);

        var drawn = (CosStream)form.Reader.Resolve(pass.FlattenedAppearances[node.Widgets[0].Dict]);
        var content = Encoding.Latin1.GetString(form.Reader.DecodeStream(drawn));
        Assert.Contains("0.600006 0.756866 0.854904 rg", content, StringComparison.Ordinal);
        Assert.Contains($"(o{Options - 1}) Tj", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Flatten_ManyWidgetsSharingOneLargeAppearance_StaysBounded()
    {
        // One appearance stream that decodes to 16 MB (a few KB compressed) and has no /Subtype /Form is shared by 600
        // widgets: each widget used to decode it, scan it for fonts and serialise a new form XObject of its decoded size.
        // It is converted once per save.
        const int Widgets = 600;
        const int Decoded = 16 * 1024 * 1024;
        var b = new TestFormBuilder();
        for (var i = 0; i < Widgets; i++)
        {
            b.AddTextField($"t{i}", [10, 10 + i, 30, 11 + i]);
        }

        var data = new byte[Decoded];
        Array.Fill(data, (byte)' ');
        Encoding.ASCII.GetBytes("0 g 0 0 1 1 re f").CopyTo(data, 0);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(data);
        }

        // The stream is written by the builder as it is (a stream added through the reader would be compressed again).
        b.WithCatalogObject("ChartaSharedAppearance", "<< /Filter /FlateDecode /BBox [0 0 20 1] >>", compressed.ToArray());
        var input = FlattenTests.Edit(b.Build(), reader =>
        {
            var shared = reader.Catalog.Get(CosName.Get("ChartaSharedAppearance"))!;
            var annots = (CosArray)reader.Resolve(reader.Pages[0].Dictionary.Get(CosNames.Annots)!);
            foreach (var item in annots.Items)
            {
                var widgetRef = (CosReference)item;
                ((CosDictionary)reader.Resolve(widgetRef))[FieldKeys.AP] = new CosDictionary { [FieldKeys.N] = shared };
                reader.MarkChanged(widgetRef);
            }
        });

        var clock = Stopwatch.StartNew();
        var (output, result) = FlattenTests.Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });
        clock.Stop();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"flattening took {clock.Elapsed}");
        Assert.True(output.Length < input.Length + Decoded + (1024 * 1024), $"the output is {output.Length} bytes");
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceSkipped);
        using var saved = PdfForm.Open(output);
        Assert.Equal(Widgets, FlattenTests.DoCount(FlattenTests.PageContent(saved, 0)));
    }

    // ---- Reader diagnostics -----------------------------------------------------------------------------------------

    [Fact]
    public void EveryReaderDiagnosticCode_Maps()
    {
        foreach (var code in Enum.GetValues<PdfReadDiagnosticCode>())
        {
            Assert.True(Enum.IsDefined(PdfForm.MapReaderDiagnostic(code)));
        }

        // A code added to the reader later maps to FileRepaired instead of failing the open.
        Assert.Equal(FormDiagnosticCode.FileRepaired, PdfForm.MapReaderDiagnostic((PdfReadDiagnosticCode)999));
    }

    // ---- CheckForms ---------------------------------------------------------------------------------------------------

    [Fact]
    public void CheckForms_Execute_KillsAProcessThatOutlivesItsTimeout()
    {
        var (file, args) = OperatingSystem.IsWindows()
            ? ("ping", new[] { "-n", "60", "127.0.0.1" })
            : ("sleep", new[] { "60" });

        var clock = Stopwatch.StartNew();
        var error = Assert.Throws<TimeoutException>(() => CheckForms.Execute(file, args, TimeSpan.FromSeconds(1)));
        clock.Stop();

        Assert.Contains("killed", error.Message, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    /// <summary>Runs <paramref name="work"/> and fails when it does not finish within <paramref name="limit"/> (it then keeps running in the background).</summary>
    internal static T Bounded<T>(TimeSpan limit, Func<T> work)
    {
        var task = Task.Run(work);
        Assert.True(task.Wait(limit), $"did not finish within {limit}");
        return task.Result;
    }

    private static Conformance Detect(byte[] xmp)
    {
        var b = new TestFormBuilder().WithCatalogObject("Metadata", "<< /Type /Metadata /Subtype /XML >>", xmp);
        using var form = PdfForm.Open(b.Build());
        return ConformanceDetector.Detect(form.Reader);
    }

    /// <summary>An XMP packet whose rdf:Description has <paramref name="attributes"/> and <paramref name="elements"/>, with no PDF/A binding of its own.</summary>
    private static byte[] Xmp(string attributes, string elements) => Encoding.UTF8.GetBytes(
        "<?xpacket begin=\"\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n"
        + "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
        + $"<rdf:Description rdf:about=\"\" {attributes}>{elements}</rdf:Description>"
        + "</rdf:RDF></x:xmpmeta>\n<?xpacket end=\"w\"?>");

    /// <summary>
    /// A classic-xref PDF: 1 the catalog, 2 the page tree, then <paramref name="pages"/> pages (at least one) from object 3,
    /// then the AcroForm (whose /Fields lists every node that has a /T and no /Parent), then the <paramref name="nodes"/>.
    /// With one page, the nodes start at object 5.
    /// </summary>
    private static byte[] Raw(int pages, IReadOnlyList<string> nodes)
    {
        pages = Math.Max(pages, 1);
        var firstNode = 3 + pages + 1;
        var roots = nodes
            .Select((body, i) => (body, number: firstNode + i))
            .Where(n => n.body.Contains("/T ", StringComparison.Ordinal) && !n.body.Contains("/Parent", StringComparison.Ordinal))
            .Select(n => $"{n.number} 0 R");
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm " + (3 + pages) + " 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(3, pages).Select(n => $"{n} 0 R"))}] /Count {pages} >>",
        };
        bodies.AddRange(Enumerable.Range(0, pages).Select(_ => "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << >> >>"));
        bodies.Add($"<< /Fields [{string.Join(' ', roots)}] >>");
        bodies.AddRange(nodes);

        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < bodies.Count; i++)
        {
            offsets.Add(sb.Length);
            sb.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{bodies[i]}\nendobj\n");
        }

        var xref = sb.Length;
        sb.Append(CultureInfo.InvariantCulture, $"xref\n0 {bodies.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {bodies.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }
}
