using System.Globalization;
using Charta.PDFFiller.Model;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Whole-path checks. A real form (the IRS W-9) filled in every field kind, repeated saves of one form, the
/// determinism of the output, read-only fields, and one combined form for five tricky cases (Turkish text in a /Helv
/// field, dots in partial names, degenerate and rotated widgets, unusual check box on-states, /Opt pairs). Each
/// filled file is read back by a second reader (pypdf) and rendered by a second renderer (pdfium) through
/// <see cref="CheckForms"/>.
/// </summary>
public class EndToEndTests
{
    private const string Turkish = "Ağrı Dağı İş Şubesi";

    private static readonly double[] Box = [50, 700, 250, 720];
    private static readonly double[] SigBox = [300, 100, 400, 130];

    // ---- Real-world form --------------------------------------------------------------------------------------------

    [CoveringFontFact(Turkish, Python = true, Weight = 700)]
    public void IrsW9_FillAllFieldKinds_ReopenAndRead()
    {
        var w9 = Fixture(Path.Combine("Reading", "irs-fw9.pdf"));
        using var form = PdfForm.Open(w9);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        var widgets = new List<(string Name, int Page, double[] Rect)>();
        var texts = 0;
        var boxes = 0;
        foreach (var field in form.Fields)
        {
            switch (field)
            {
                case TextField text:
                    // A Turkish-plus-Latin mix, each value different, cut to /MaxLen where the field has one.
                    var value = $"{Turkish} #{(++texts).ToString(CultureInfo.InvariantCulture)}";
                    if (text.MaxLength is { } max)
                    {
                        value = value[..Math.Min(value.Length, max)];
                    }

                    text.SetValue(value);
                    expected[text.FullName] = value;
                    break;
                case CheckBoxField box:
                    box.Check();
                    boxes++;
                    expected[box.FullName] = box.Value!;
                    break;
                default:
                    continue;
            }

            foreach (var widget in field.Node.Widgets)
            {
                widgets.Add((field.FullName, PageIndex(form, widget), widget.Rect));
            }
        }

        Assert.True(texts >= 10, "the W-9 has many text fields");
        Assert.True(boxes >= 5, "the W-9 has several check boxes");

        using var output = new MemoryStream();
        var result = form.Save(output); // Auto: the W-9 carries usage rights, so this is an incremental save
        var bytes = output.ToArray();
        var path = CheckForms.Keep("e2e-irs-fw9-all.pdf", bytes);

        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.True(StartsWith(bytes, w9));
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is FormDiagnosticCode.MissingGlyph or FormDiagnosticCode.UsageRightsRemoved);

        // Reopened with the filler: every value is there.
        using var reopened = PdfForm.Open(bytes);
        foreach (var (name, value) in expected)
        {
            Assert.True(reopened.TryGetField(name, out var field), name);
            Assert.Equal(value, field.Value);
            if (field is CheckBoxField box)
            {
                Assert.True(box.IsChecked, name);
            }
        }

        // Read by pypdf and drawn by pdfium: the same values, ink in every widget.
        var read = CheckForms.Values(path);
        foreach (var (name, value) in expected)
        {
            Assert.Equal(value, read[name]);
        }

        foreach (var (name, page, rect) in widgets)
        {
            Assert.True(CheckForms.Ink(path, page, [rect[0] + 1, rect[1] + 1, rect[2] - 1, rect[3] - 1]) > 0, $"{name}: no ink in {string.Join(',', rect)}");
        }
    }

    // ---- Repeated saves --------------------------------------------------------------------------------------------

    [Fact]
    public void FillSaveRefill_Incremental_Twice()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddTextField("city", [50, 660, 250, 680]);
        b.AddCheckBox("agree", [50, 620, 70, 640]);
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();

        using var first = PdfForm.Open(original);
        Assert.True(first.IsSigned);
        first.Text("name").SetValue("Ada");
        using var firstOutput = new MemoryStream();
        var firstResult = first.Save(firstOutput);
        var one = firstOutput.ToArray();

        Assert.Equal(SaveMode.Incremental, firstResult.UsedMode);
        Assert.True(StartsWith(one, original), "the signed original is the first output's prefix");

        // A second session over the first output: refill one field, add two more, save again.
        using var second = PdfForm.Open(one);
        Assert.True(second.IsSigned);
        Assert.Equal("Ada", second.Text("name").Value);
        second.Text("name").SetValue("Ada Lovelace");
        second.Text("city").SetValue("İstanbul");
        second.CheckBox("agree").Check();
        using var secondOutput = new MemoryStream();
        var secondResult = second.Save(secondOutput);
        var two = secondOutput.ToArray();
        var path = CheckForms.Keep("e2e-signed-refill.pdf", two);

        Assert.Equal(SaveMode.Incremental, secondResult.UsedMode);
        Assert.True(two.Length > one.Length);
        Assert.True(StartsWith(two, one), "the first output is the second output's prefix");
        Assert.True(StartsWith(two, original), "so the signed original still is");
        Assert.DoesNotContain(secondResult.Diagnostics, d => d.Code is FormDiagnosticCode.SignatureInvalidated or FormDiagnosticCode.IncrementalNotPossible);

        using var reopened = PdfForm.Open(two);
        Assert.True(reopened.IsSigned);
        Assert.Equal("Ada Lovelace", reopened.Text("name").Value);
        Assert.Equal("İstanbul", reopened.Text("city").Value);
        Assert.True(reopened.CheckBox("agree").IsChecked);
        if (CheckForms.Available)
        {
            var values = CheckForms.Values(path);
            Assert.Equal("Ada Lovelace", values["name"]);
            Assert.Equal("İstanbul", values["city"]);
            Assert.Equal("Yes", values["agree"]);
        }
    }

    [Fact]
    public void FillSaveRefill_SameSession_Twice()
    {
        // One session saved twice: the second output carries the first fill and the second one, and both stay readable.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddTextField("city", [50, 660, 250, 680]);
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();
        using var form = PdfForm.Open(original);

        form.Text("name").SetValue("Ada");
        var one = Save(form, out _);
        form.Text("city").SetValue("Ankara");
        var two = Save(form, out var result);

        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.True(StartsWith(one, original));
        Assert.True(StartsWith(two, original));
        using var reopened = PdfForm.Open(two);
        Assert.Equal("Ada", reopened.Text("name").Value);
        Assert.Equal("Ankara", reopened.Text("city").Value);
    }

    // ---- Determinism --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(SaveMode.FullRewrite)]
    [InlineData(SaveMode.Incremental)]
    public void SameInputSameOutput_Deterministic(SaveMode mode)
    {
        var input = DeterminismForm();
        var options = new PdfFormSaveOptions { Mode = mode };

        var a = FillDeterminismForm(input, options);
        var b = FillDeterminismForm(input, options);
        Assert.True(a.AsSpan().SequenceEqual(b), "two sessions, same fills: the same bytes");

        // The same session saved twice gives the same bytes as well.
        using var form = PdfForm.Open(input);
        FillAll(form, "Ada Lovelace");
        var first = Save(form, options, out _);
        var second = Save(form, options, out _);
        Assert.True(first.AsSpan().SequenceEqual(second), "one session, two saves: the same bytes");
        Assert.True(first.AsSpan().SequenceEqual(a), "and the same as the other sessions");
    }

    [CoveringFontFact(Turkish)]
    public void SameInputSameOutput_Deterministic_WithFallbackFont()
    {
        // The embedded fallback face (subset name, /ToUnicode, widths) must not depend on anything but the input.
        var input = DeterminismForm();
        var options = new PdfFormSaveOptions { Mode = SaveMode.FullRewrite };

        var a = FillDeterminismForm(input, options, Turkish);
        var b = FillDeterminismForm(input, options, Turkish);

        Assert.True(a.AsSpan().SequenceEqual(b));
        using var reopened = PdfForm.Open(a);
        Assert.Equal(Turkish, reopened.Text("name").Value);
    }

    [CoveringFontFact(Turkish)]
    public void SameSessionSavedTwice_Incremental_NoDeadObjects()
    {
        // A regression guard: every save used to build its appearances (and embed its fallback font) again, so a
        // second save of one session appended the first save's now unreachable copies and was not the first save's
        // bytes.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        b.AddChoice("pick", [50, 600, 250, 620], [("a", "Alpha"), ("b", "Beta")], combo: true);
        b.AddSignatureField("sig", SigBox, signed: true);
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue(Turkish);
        form.Choice("pick").Select("b");

        var first = Save(form, out var firstResult);
        var objectsAfterFirst = form.Reader.NextObjectNumber;
        var second = Save(form, out _);

        Assert.Equal(SaveMode.Incremental, firstResult.UsedMode);
        Assert.Equal(objectsAfterFirst, form.Reader.NextObjectNumber);
        Assert.True(first.AsSpan().SequenceEqual(second));
    }

    private static byte[] DeterminismForm()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        b.AddTextField("note", [50, 640, 250, 690], da: "/Helv 0 Tf 0 g", flags: TestFormBuilder.Flags.Multiline);
        b.AddCheckBox("agree", [50, 600, 70, 620]);
        b.AddRadioGroup("size", [("S", [50, 560, 62, 572]), ("L", [80, 560, 92, 572])]);
        b.AddChoice("pick", [50, 520, 250, 540], [("a", "Alpha"), ("b", "Beta")], combo: true);
        return b.Build();
    }

    private static byte[] FillDeterminismForm(byte[] input, PdfFormSaveOptions options, string name = "Ada Lovelace")
    {
        using var form = PdfForm.Open(input);
        FillAll(form, name);
        return Save(form, options, out _);
    }

    private static void FillAll(PdfForm form, string name)
    {
        form.Text("name").SetValue(name);
        form.Text("note").SetValue("one\ntwo");
        form.CheckBox("agree").Check();
        form.RadioGroup("size").Select("L");
        form.Choice("pick").Select("b");
    }

    // ---- Read-only fields --------------------------------------------------------------------------------------------

    [PythonFact]
    public void ReadOnlyField_Fillable()
    {
        // /Ff bit 1 is a hint for a viewer's user; the filler (the program) fills it, keeps the flag, and draws it.
        var b = new TestFormBuilder();
        b.AddTextField("locked", Box, da: "/Helv 12 Tf 0 g", flags: TestFormBuilder.Flags.ReadOnly);
        b.AddCheckBox("fixed", [50, 660, 70, 680], flags: TestFormBuilder.Flags.ReadOnly);
        b.AddChoice("fixedpick", [50, 620, 250, 640], [("a", "Alpha"), ("b", "Beta")], combo: true, flags: TestFormBuilder.Flags.ReadOnly);
        using var form = PdfForm.Open(b.Build());
        Assert.True(form.Text("locked").IsReadOnly);

        form.Text("locked").SetValue("Filled anyway");
        form.CheckBox("fixed").Check();
        form.Choice("fixedpick").Select("b");
        var bytes = Save(form, out var result);
        var path = CheckForms.Keep("e2e-readonly.pdf", bytes);

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        using var reopened = PdfForm.Open(bytes);
        Assert.True(reopened.Text("locked").IsReadOnly);
        Assert.True(reopened.CheckBox("fixed").IsReadOnly);
        Assert.Equal("Filled anyway", reopened.Text("locked").Value);
        Assert.True(reopened.CheckBox("fixed").IsChecked);
        Assert.Equal(["b"], reopened.Choice("fixedpick").SelectedValues);
        var values = CheckForms.Values(path);
        Assert.Equal("Filled anyway", values["locked"]);
        Assert.Equal("Yes", values["fixed"]);
        Assert.Equal("b", values["fixedpick"]);
        Assert.True(CheckForms.Ink(path, 0, Inner(Box)) > 0);
        Assert.True(CheckForms.Ink(path, 0, Inner([50, 660, 70, 680])) > 0);
        Assert.True(CheckForms.Ink(path, 0, Inner([50, 620, 250, 640])) > 0);
    }

    // ---- Five tricky cases, in one form --------------------------------------------------------------------------------

    [CoveringFontFact(Turkish + " Döndürülmüş", Python = true)]
    public void FiveTrickyCases_EndToEnd()
    {
        var b = new TestFormBuilder();
        var rotatedPage = b.AddPage(rotate: 90);

        // 1. Turkish in a /Helv field.
        b.AddTextField("kurum", [50, 740, 350, 760], da: "/Helv 12 Tf 0 g");

        // 2. Dots in partial names stay inside one name; the hierarchy comes only from /Kids; a Unicode /T is UTF-16BE.
        b.AddTextField("addr.line1", [50, 700, 350, 720], da: "/Helv 12 Tf 0 g");
        var yer = b.AddNode("yer");
        b.AddTextField("il.şehir", [50, 660, 350, 680], da: "/Helv 12 Tf 0 g", parent: yer);

        // 3. Reversed, zero-size and rotated-page widgets.
        b.AddTextField("ters", [350, 620, 50, 600], da: "/Helv 12 Tf 0 g");
        b.AddTextField("sifir", [100, 560, 100, 560], da: "/Helv 12 Tf 0 g");
        b.AddTextField("dik", [100, 400, 300, 420], da: "/Helv 12 Tf 0 g", page: rotatedPage);

        // 4. Check boxes whose on-state is not "Yes".
        b.AddCheckBox("k1", [50, 520, 70, 540], onState: "1");
        b.AddCheckBox("k2", [90, 520, 110, 540], onState: "On");
        b.AddCheckBox("k3", [130, 520, 150, 540], onState: "Ja");

        // 5. /Opt pairs: "a" is entry 0's display text and entry 1's export value.
        b.AddChoice("secim", [50, 480, 250, 500], [("b", "a"), ("a", "c")], combo: true);

        using var form = PdfForm.Open(b.Build());
        Assert.DoesNotContain(form.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);

        form.Text("kurum").SetValue(Turkish);
        form.Text("addr.line1").SetValue("Çankaya Mah. 12/3");
        form.Text("yer.il.şehir").SetValue("Şanlıurfa");
        form.Text("ters").SetValue("Ters dikdörtgen");
        form.Text("sifir").SetValue("Sıfır boyut");
        form.Text("dik").SetValue("Döndürülmüş sayfa");
        form.CheckBox("k1").Check();
        form.CheckBox("k2").Check();
        form.CheckBox("k3").Check();
        form.Choice("secim").Select("a");
        Assert.Throws<ArgumentException>(() => form.CheckBox("k1").SetExportValue("Off"));

        var bytes = Save(form, out var result);
        var again = Save(form, out _);
        var path = CheckForms.Keep("e2e-tricky-cases.pdf", bytes);

        Assert.True(bytes.AsSpan().SequenceEqual(again), "same session, same fills: the same bytes");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity is FormDiagnosticSeverity.Error);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);

        // Item 3: only the zero-size widget is skipped, with an Info diagnostic naming it.
        var skipped = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceSkipped);
        Assert.Equal(FormDiagnosticSeverity.Info, skipped.Severity);
        Assert.Equal("sifir", skipped.FieldName);

        // The names and values the filler reads back.
        using var reopened = PdfForm.Open(bytes);
        Assert.Equal(Turkish, reopened.Text("kurum").Value);
        Assert.Equal("Çankaya Mah. 12/3", reopened.Text("addr.line1").Value);
        Assert.Equal("Şanlıurfa", reopened.Text("yer.il.şehir").Value);
        Assert.False(reopened.TryGetField("addr", out _));
        Assert.False(reopened.TryGetField("yer.il", out _));
        Assert.Equal("Ters dikdörtgen", reopened.Text("ters").Value);
        Assert.Equal("Sıfır boyut", reopened.Text("sifir").Value);
        Assert.Equal("Döndürülmüş sayfa", reopened.Text("dik").Value);
        Assert.Equal(["1"], reopened.CheckBox("k1").OnStates);
        Assert.Equal("1", reopened.CheckBox("k1").Value);
        Assert.Equal("On", reopened.CheckBox("k2").Value);
        Assert.Equal("Ja", reopened.CheckBox("k3").Value);
        Assert.True(reopened.CheckBox("k1").IsChecked);
        Assert.True(reopened.CheckBox("k2").IsChecked);
        Assert.True(reopened.CheckBox("k3").IsChecked);
        Assert.Equal(["a"], reopened.Choice("secim").SelectedValues);
        Assert.Equal(("a", "c"), (reopened.Choice("secim").Options[1].ExportValue, reopened.Choice("secim").Options[1].DisplayText));

        // The second reader sees the same: names (dots, Unicode), exact strings, the on-state names, the export value.
        var read = CheckForms.Values(path);
        Assert.Equal(Turkish, read["kurum"]);
        Assert.Equal("Çankaya Mah. 12/3", read["addr.line1"]);
        Assert.Equal("Şanlıurfa", read["yer.il.şehir"]);
        Assert.Equal("Ters dikdörtgen", read["ters"]);
        Assert.Equal("Sıfır boyut", read["sifir"]);
        Assert.Equal("Döndürülmüş sayfa", read["dik"]);
        Assert.Equal("1", read["k1"]);
        Assert.Equal("On", read["k2"]);
        Assert.Equal("Ja", read["k3"]);
        Assert.Equal("a", read["secim"]);

        // The renderer draws every widget that got an appearance (the reversed one inside its normalised rectangle, the
        // rotated page's widget in the turned page), and nothing for the zero-size one.
        foreach (var (rect, page) in new (double[] Rect, int Page)[]
        {
            ([50, 740, 350, 760], 0), ([50, 700, 350, 720], 0), ([50, 660, 350, 680], 0), ([350, 620, 50, 600], 0),
            ([100, 400, 300, 420], 1), ([50, 520, 70, 540], 0), ([90, 520, 110, 540], 0), ([130, 520, 150, 540], 0),
            ([50, 480, 250, 500], 0),
        })
        {
            Assert.True(CheckForms.Ink(path, page, Inner(rect)) > 0, $"page {page}: no ink in {string.Join(',', rect)}");
        }

        // Fonts: no .notdef; the check boxes' on-states are the widgets' own names (checked by /AS on the widgets).
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.FontEmbeddingRestricted);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private static byte[] Fixture(string relative) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", relative));

    private static byte[] Save(PdfForm form, out FormSaveResult result) => Save(form, null, out result);

    private static byte[] Save(PdfForm form, PdfFormSaveOptions? options, out FormSaveResult result)
    {
        using var output = new MemoryStream();
        result = form.Save(output, options);
        return output.ToArray();
    }

    private static bool StartsWith(byte[] output, byte[] prefix) => output.Length >= prefix.Length && output.AsSpan(0, prefix.Length).SequenceEqual(prefix);

    /// <summary>The rectangle (any corner order) shrunk by one point on each side, so the widget's border is not counted.</summary>
    private static double[] Inner(double[] rect) =>
        [Math.Min(rect[0], rect[2]) + 1, Math.Min(rect[1], rect[3]) + 1, Math.Max(rect[0], rect[2]) - 1, Math.Max(rect[1], rect[3]) - 1];

    /// <summary>The 0-based index of the page that shows <paramref name="widget"/>.</summary>
    private static int PageIndex(PdfForm form, WidgetInfo widget)
    {
        var page = widget.Page ?? throw new InvalidOperationException("The widget is on no page.");
        for (var i = 0; i < form.Reader.Pages.Count; i++)
        {
            if (form.Reader.Pages[i].Reference.ObjectNumber == page.Reference.ObjectNumber)
            {
                return i;
            }
        }

        throw new InvalidOperationException("The widget's page is not in the page tree.");
    }
}
