using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.Fonts;
using Charta.PDFFiller.Appearance;
using Charta.PDFFiller.Model;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// The appearances of check boxes, radio buttons, push buttons, combo boxes and list boxes (ISO 32000-2 §12.7.5,
/// §12.5.5). Every test saves through <see cref="PdfForm.Save(Stream, PdfFormSaveOptions?)"/> and reads the result back;
/// the Python tests also read it with pypdf and render it with pdfium.
/// </summary>
public class ButtonChoiceAppearanceTests
{
    private const string Highlight = "0.600006 0.756866 0.854904 rg";

    private static readonly CosName N = CosName.Get("N");
    private static readonly CosName D = CosName.Get("D");
    private static readonly CosName Yes = CosName.Get("Yes");
    private static readonly CosName Off = CosName.Get("Off");
    private static readonly Regex Td = new(@"(-?[\d.]+) (-?[\d.]+) Td", RegexOptions.CultureInvariant);
    private static readonly Regex Tf = new(@"/ZaDb (-?[\d.]+) Tf", RegexOptions.CultureInvariant);

    // ---- Check boxes and radio buttons ----------------------------------------------------------------------------

    [Fact]
    public void CheckBox_ExistingAppearancesReused_OnlyAsChanges()
    {
        var b = new TestFormBuilder();
        b.AddCheckBox("agree", [100, 700, 118, 718]);
        using var form = PdfForm.Open(b.Build());
        var widget = form.CheckBox("agree").Node.Widgets[0];
        var before = StateReferences(form, widget);

        form.CheckBox("agree").Check();
        using var output = new MemoryStream();
        var result = form.Save(output);

        // The same appearance objects: nothing was regenerated, and none of them was marked changed.
        Assert.Equal(before, StateReferences(form, widget));
        Assert.Equal(4, before.Count);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is FormDiagnosticCode.AppearanceSkipped or FormDiagnosticCode.ConformanceNotGuaranteed);
        foreach (var (_, value) in before)
        {
            Assert.DoesNotContain((CosReference)value, form.Reader.ChangedObjects);
        }

        Assert.Contains(widget.Ref!, form.Reader.ChangedObjects);
        using var saved = PdfForm.Open(output.ToArray());
        Assert.Equal(Yes, saved.CheckBox("agree").Node.Widgets[0].Dict.Get(FieldKeys.AS));
        Assert.True(saved.CheckBox("agree").IsChecked);
    }

    [Fact]
    public void CheckBox_MissingAppearance_GeneratedFromMkCa()
    {
        // No /AP at all, /MK /CA is the cross (ZapfDingbats code 8), a border and a background.
        var b = new TestFormBuilder();
        b.AddRawField("opt", "/FT /Btn /V /Off /AS /Off /DA (/ZaDb 0 Tf 0 g) /MK << /CA (8) /BC [0] /BG [1] >> /BS << /W 1 >>", [100, 700, 120, 720]);
        var (output, _) = Fill(b, f => f.CheckBox("opt").Check());

        using var form = PdfForm.Open(output);
        var widget = form.CheckBox("opt").Node.Widgets[0];
        Assert.Equal(Yes, widget.Dict.Get(FieldKeys.AS));

        foreach (var (which, background) in new[] { (N, "1 g\n0 0 20 20 re\nf"), (D, "0.75 g\n0 0 20 20 re\nf") })
        {
            var states = States(form, widget, which);
            Assert.Equal(["Off", "Yes"], states.Entries.Select(e => e.Key.Value).Order(StringComparer.Ordinal).ToArray());

            var on = Content(form, states.Get(Yes));
            Assert.StartsWith(background, on, StringComparison.Ordinal);
            Assert.Contains("0 G\n1 w\n0.5 0.5 19 19 re\nS", on, StringComparison.Ordinal);
            Assert.Contains("(8) Tj", on, StringComparison.Ordinal);
            Assert.DoesNotContain("(4)", on, StringComparison.Ordinal);
            Assert.DoesNotContain("Tj", Content(form, states.Get(Off)), StringComparison.Ordinal);
            Assert.StartsWith(background, Content(form, states.Get(Off)), StringComparison.Ordinal);

            // The cross is centred by its AFM box and fills the inside less the 1 pt padding.
            AssertMarkCentred(on, (byte)'8', inner: [1, 1, 18, 18], fits: true);
        }

        var resources = (CosDictionary)form.Reader.Resolve(((CosStream)form.Reader.Resolve(States(form, widget, N).Get(Yes)!)).Dictionary.Get(CosNames.Resources)!);
        var font = (CosDictionary)form.Reader.Resolve(((CosDictionary)form.Reader.Resolve(resources.Get(CosNames.Font)!)).Get(CosName.Get("ZaDb"))!);
        Assert.Equal("ZapfDingbats", ((CosName)font.Get(CosNames.BaseFont)!).Value);
    }

    [Fact]
    public void CheckBox_NoMkCa_UsesTheCheck_AndFixedSizeIsKept()
    {
        var b = new TestFormBuilder();
        b.AddRawField("plain", "/FT /Btn /V /Off /AS /Off /DA (/ZaDb 10 Tf 0 0 1 rg)", [100, 700, 124, 724]);
        var (output, _) = Fill(b, f => f.CheckBox("plain").Check());

        using var form = PdfForm.Open(output);
        var on = Content(form, States(form, form.CheckBox("plain").Node.Widgets[0], N).Get(Yes));
        Assert.Contains("(4) Tj", on, StringComparison.Ordinal);
        Assert.Contains("0 0 1 rg", on, StringComparison.Ordinal);
        Assert.Contains("/ZaDb 10 Tf", on, StringComparison.Ordinal);
        AssertMarkCentred(on, (byte)'4', inner: [0, 0, 24, 24], fits: false);
    }

    [Fact]
    public void CheckBox_NoAppearance_GetsYesStates()
    {
        var b = new TestFormBuilder();
        b.AddRawField("ja", "/FT /Btn /V /Off /AS /Off /DA (/ZaDb 0 Tf 0 g)", [100, 700, 118, 718]);
        using var form = PdfForm.Open(b.Build());
        form.CheckBox("ja").Check();
        using var output = new MemoryStream();
        form.Save(output);

        // With no appearance the on-state is /Yes; the generated dictionaries carry it, and /AS names it.
        using var saved = PdfForm.Open(output.ToArray());
        var widget = saved.CheckBox("ja").Node.Widgets[0];
        Assert.Equal(["Off", "Yes"], States(saved, widget, N).Entries.Select(e => e.Key.Value).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["Yes"], saved.CheckBox("ja").OnStates);
    }

    [Fact]
    public void CheckBox_HalfCompleteAppearance_OnlyMissingStateAdded()
    {
        var b = new TestFormBuilder();
        b.AddCheckBox("half", [100, 700, 118, 718]);
        using var form = PdfForm.Open(b.Build());
        var widget = form.CheckBox("half").Node.Widgets[0];
        var normal = States(form, widget, N);
        var yes = normal.Get(Yes);
        normal.Remove(Off);
        form.Reader.MarkChanged(widget.Ref!);

        form.CheckBox("half").Check();
        using var output = new MemoryStream();
        form.Save(output);

        // The on-state stream is the one the producer wrote; only /Off (and nothing else in /N) is new.
        var after = States(form, widget, N);
        Assert.Equal(yes, after.Get(Yes));
        Assert.True(after.ContainsKey(Off));
        Assert.Equal(2, after.Count);
        Assert.DoesNotContain((CosReference)yes!, form.Reader.ChangedObjects);
    }

    [Fact]
    public void Radio_GeneratedDefaultCircle()
    {
        // Two buttons without appearances; the group's /Opt names the states by index.
        var b = new TestFormBuilder();
        b.AddNode("color", ft: "Btn", ff: TestFormBuilder.Flags.Radio, value: null, rawExtra: "/Opt [(red) (green)] /V /Off");
        b.AddRawField(null, "/AS /Off /DA (/ZaDb 0 Tf 0 g) /MK << /BC [0] /BG [1] >>", [100, 700, 120, 720], parent: "color");
        b.AddRawField(null, "/AS /Off /DA (/ZaDb 0 Tf 0 g) /MK << /BC [0] /BG [1] >>", [100, 660, 120, 680], parent: "color");
        var (output, _) = Fill(b, f => f.RadioGroup("color").Select("green"));

        using var form = PdfForm.Open(output);
        var widgets = form.RadioGroup("color").Node.Widgets;
        Assert.Equal(Off, widgets[0].Dict.Get(FieldKeys.AS));
        Assert.Equal(CosName.Get("1"), widgets[1].Dict.Get(FieldKeys.AS));

        var second = States(form, widgets[1], N);
        Assert.Equal(["1", "Off"], second.Entries.Select(e => e.Key.Value).Order(StringComparer.Ordinal).ToArray());
        var on = Content(form, second.Get(CosName.Get("1")));

        // The default radio mark is the filled circle (l), and the round button's background and border are circles.
        Assert.Contains("(l) Tj", on, StringComparison.Ordinal);
        Assert.Matches(@"(?s)^1 g\n20 10 m\n.* c\nh\nf\n", on);
        Assert.Contains("0 G\n1 w\n", on, StringComparison.Ordinal);
        AssertMarkCentred(on, (byte)'l', inner: [1, 1, 18, 18], fits: true);
        Assert.Equal(["0", "Off"], States(form, widgets[0], N).Entries.Select(e => e.Key.Value).Order(StringComparer.Ordinal).ToArray());
    }

    [PythonFact]
    public void GeneratedMarks_RenderWithPdfium()
    {
        var b = new TestFormBuilder();
        b.AddRawField("box", "/FT /Btn /V /Off /AS /Off /DA (/ZaDb 0 Tf 0 g) /MK << /BC [0] /BG [1] >>", [100, 700, 124, 724]);
        b.AddRawField("empty", "/FT /Btn /V /Off /AS /Off /DA (/ZaDb 0 Tf 0 g) /MK << /BC [0] /BG [1] >>", [200, 700, 224, 724]);
        var (output, _) = Fill(b, f => f.CheckBox("box").Check());
        var path = CheckForms.Keep("generated-marks.pdf", output);

        var checkedInk = CheckForms.Ink(path, 0, [100, 700, 124, 724]);
        var emptyInk = CheckForms.Ink(path, 0, [200, 700, 224, 724]);
        Assert.True(checkedInk > emptyInk + 0.05, $"{checkedInk} vs {emptyInk}");
        Assert.Equal("Yes", CheckForms.Values(path)["box"]);
    }

    [PythonFact]
    public void GeneratedRadio_RendersRoundButtons()
    {
        var b = new TestFormBuilder();
        b.AddNode("color", ft: "Btn", ff: TestFormBuilder.Flags.Radio, rawExtra: "/Opt [(red) (green)] /V /Off");
        b.AddRawField(null, "/AS /Off /DA (/ZaDb 0 Tf 0 g) /MK << /BC [0] /BG [1] >>", [100, 700, 124, 724], parent: "color");
        b.AddRawField(null, "/AS /Off /DA (/ZaDb 0 Tf 0 g) /MK << /BC [0] /BG [1] >>", [200, 700, 224, 724], parent: "color");
        var (output, _) = Fill(b, f => f.RadioGroup("color").Select("green"));
        var path = CheckForms.Keep("generated-radio.pdf", output);

        var off = CheckForms.Ink(path, 0, [100, 700, 124, 724]);
        var on = CheckForms.Ink(path, 0, [200, 700, 224, 724]);

        // The unselected round button is its circle only; the selected one adds the filled dot.
        Assert.True(on > off + 0.1, $"{on} vs {off}");
        Assert.True(off > 0.02, $"{off}");
    }

    [PythonFact]
    public void ReportLab_CheckBoxes_FillAndRender()
    {
        using var form = PdfForm.Open(Fixture("rl-checkbox.pdf"));
        form.CheckBox("agree").Check();
        form.CheckBox("subscribe").Uncheck();
        using var output = new MemoryStream();
        var result = form.Save(output);
        var path = CheckForms.Keep("rl-checkbox-filled.pdf", output.ToArray());

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity != FormDiagnosticSeverity.Info);
        var values = CheckForms.Values(path);
        Assert.Equal("Yes", values["agree"]);
        Assert.Equal("Off", values["subscribe"]);
        var agree = form.CheckBox("agree").Node.Widgets[0].Rect;
        var subscribe = form.CheckBox("subscribe").Node.Widgets[0].Rect;
        Assert.True(CheckForms.Ink(path, 0, agree) > CheckForms.Ink(path, 0, subscribe) + 0.02);
    }

    [PythonFact]
    public void ReportLab_Radio_FillAndRender()
    {
        using var form = PdfForm.Open(Fixture("rl-radio.pdf"));
        form.RadioGroup("color").Select("green");
        using var output = new MemoryStream();
        var result = form.Save(output);
        var path = CheckForms.Keep("rl-radio-filled.pdf", output.ToArray());

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity != FormDiagnosticSeverity.Info);
        Assert.Equal("green", CheckForms.Values(path)["color"]);
        var rects = form.RadioGroup("color").Node.Widgets.Select(w => w.Rect).ToList();
        var ink = rects.Select(r => CheckForms.Ink(path, 0, r)).ToList();
        Assert.True(ink[1] > ink[0] + 0.02 && ink[1] > ink[2] + 0.02, string.Join(", ", ink));
    }

    // ---- Combo boxes and list boxes -------------------------------------------------------------------------------

    [Fact]
    public void Combo_ShowsDisplayText()
    {
        var b = new TestFormBuilder();
        b.AddChoice("country", [100, 700, 300, 724], [("TR", "Turkey"), ("DE", "Germany")], combo: true, da: "/Helv 12 Tf 0 g");
        var (output, _) = Fill(b, f => f.Choice("country").Select("DE"));

        using var form = PdfForm.Open(output);
        var field = form.Choice("country");
        Assert.Equal(["DE"], field.SelectedValues);
        var content = Content(form, NormalAppearance(form, field.Node.Widgets[0]));
        Assert.Contains("/Tx BMC", content, StringComparison.Ordinal);
        Assert.Contains("(Germany) Tj", content, StringComparison.Ordinal);
        Assert.DoesNotContain("(DE)", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Combo_EditableFreeText_ShowsTheText()
    {
        var b = new TestFormBuilder();
        b.AddChoice("country", [100, 700, 300, 724], [("TR", "Turkey")], combo: true, da: "/Helv 12 Tf 0 g", flags: TestFormBuilder.Flags.Edit);
        var (output, _) = Fill(b, f => f.Choice("country").Select("Atlantis"));

        using var form = PdfForm.Open(output);
        Assert.Contains("(Atlantis) Tj", Content(form, NormalAppearance(form, form.Choice("country").Node.Widgets[0])), StringComparison.Ordinal);
    }

    [Fact]
    public void List_HighlightsSelectedRows_FromTopIndex()
    {
        var b = new TestFormBuilder();
        b.AddChoice("langs", [100, 600, 300, 660], ["Alpha", "Bravo", "Charlie", "Delta", "Echo", "Foxtrot"],
            da: "/Helv 10 Tf 0 g", flags: TestFormBuilder.Flags.MultiSelect, rawExtra: "/TI 2");
        var (output, _) = Fill(b, f => f.Choice("langs").Select("Charlie", "Echo"));

        using var form = PdfForm.Open(output);
        var content = Content(form, NormalAppearance(form, form.Choice("langs").Node.Widgets[0]));

        // Rows are 11.5 pt (10 x 1.15) from the top of the 60 pt box; the list starts at row 2 (Charlie), so Charlie is the
        // first row and Echo the third.
        Assert.Equal(2, Regex.Count(content, Regex.Escape(Highlight)));
        Assert.Contains(Highlight + "\n0 48.5 200 11.5 re\nf", content, StringComparison.Ordinal);
        Assert.Contains(Highlight + "\n0 25.5 200 11.5 re\nf", content, StringComparison.Ordinal);
        foreach (var shown in new[] { "Charlie", "Delta", "Echo", "Foxtrot" })
        {
            Assert.Contains($"({shown}) Tj", content, StringComparison.Ordinal);
        }

        foreach (var hidden in new[] { "Alpha", "Bravo" })
        {
            Assert.DoesNotContain($"({hidden})", content, StringComparison.Ordinal);
        }

        // The text is drawn after the highlights (a highlight is a path, which a text object cannot hold).
        Assert.True(content.LastIndexOf(Highlight, StringComparison.Ordinal) < content.IndexOf("BT", StringComparison.Ordinal));
    }

    [Fact]
    public void List_AutoSize_Uses12Pt_AndRowsStopAtTheBox()
    {
        var b = new TestFormBuilder();
        b.AddChoice("langs", [100, 600, 300, 628], ["Alpha", "Bravo", "Charlie", "Delta"], da: "/Helv 0 Tf 0 g");
        var (output, _) = Fill(b, f => f.Choice("langs").Select("Bravo"));

        using var form = PdfForm.Open(output);
        var content = Content(form, NormalAppearance(form, form.Choice("langs").Node.Widgets[0]));

        // 12 pt rows are 13.8 pt: a 28 pt box shows rows 0, 1 and 2 (the third one cut), not Delta.
        Assert.Contains("/Helv 12 Tf", content, StringComparison.Ordinal);
        Assert.Contains(Highlight + "\n0 0.4 200 13.8 re\nf", content, StringComparison.Ordinal);
        Assert.Contains("(Charlie) Tj", content, StringComparison.Ordinal);
        Assert.DoesNotContain("(Delta)", content, StringComparison.Ordinal);
    }

    [Fact]
    public void List_SelectionFromIndices_WhenNoValue()
    {
        var b = new TestFormBuilder();
        b.AddChoice("langs", [100, 600, 300, 660], ["Alpha", "Bravo", "Charlie"], da: "/Helv 10 Tf 0 g", flags: TestFormBuilder.Flags.MultiSelect, rawExtra: "/I [1]");
        using var form = PdfForm.Open(b.Build());
        form.Choice("langs").Select("Alpha");
        form.Choice("langs").Clear();
        using var output = new MemoryStream();
        form.Save(output);

        using var saved = PdfForm.Open(output.ToArray());
        Assert.DoesNotContain(Highlight, Content(saved, NormalAppearance(saved, saved.Choice("langs").Node.Widgets[0])), StringComparison.Ordinal);
    }

    [CoveringFontFact("Ağrı Dağı İş Şubesi", Python = true)]
    public void Combo_TurkishDisplayText_RendersThroughFallback()
    {
        var b = new TestFormBuilder();
        b.AddChoice("city", [100, 700, 300, 724], [("AG", "Ağrı Dağı İş Şubesi"), ("AN", "Ankara")], combo: true, da: "/Helv 12 Tf 0 g");
        var (output, result) = Fill(b, f => f.Choice("city").Select("AG"));
        var path = CheckForms.Keep("combo-turkish.pdf", output);

        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
        Assert.Equal("AG", CheckForms.Values(path)["city"]);
        Assert.True(CheckForms.Ink(path, 0, [101, 701, 299, 723]) > 0.01);
    }

    [PythonFact]
    public void ReportLab_Choices_FillAndRender()
    {
        using var form = PdfForm.Open(Fixture("rl-choice.pdf"));
        form.Choice("city").Select("Izmir");
        form.Choice("langs").Select("tr", "de");
        using var output = new MemoryStream();
        var result = form.Save(output);
        var path = CheckForms.Keep("rl-choice-filled.pdf", output.ToArray());

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity != FormDiagnosticSeverity.Info);
        var values = CheckForms.Values(path);
        Assert.Equal("Izmir", values["city"]);
        Assert.Equal("tr|de", values["langs"]);
        foreach (var name in new[] { "city", "langs" })
        {
            var rect = form.Choice(name).Node.Widgets[0].Rect;
            Assert.True(CheckForms.Ink(path, 0, [rect[0] + 3, rect[1] + 3, rect[2] - 3, rect[3] - 3]) > 0, name);
        }
    }

    // ---- Push buttons ---------------------------------------------------------------------------------------------

    [Fact]
    public void PushButton_Caption()
    {
        var b = new TestFormBuilder();
        b.AddRawField("go", "/FT /Btn /Ff 65536 /DA (/Helv 12 Tf 0 g) /MK << /CA (Old) /BG [0.8 0.8 0.8] /BC [0] >>", [100, 500, 200, 530]);
        var (output, _) = Fill(b, f => f.PushButton("go").SetCaption("Submit"));

        using var form = PdfForm.Open(output);
        var field = form.PushButton("go");
        Assert.Equal("Submit", field.Caption);
        var widget = field.Node.Widgets[0];
        var normal = Content(form, NormalAppearance(form, widget));
        var down = Content(form, States(form, widget, D, single: true));

        // Background first (0.8 grey), then the caption centred in the 100 x 30 box; no /Tx marked content on a button.
        Assert.StartsWith("0.8 0.8 0.8 rg\n0 0 100 30 re\nf\n", normal, StringComparison.Ordinal);
        Assert.DoesNotContain("BMC", normal, StringComparison.Ordinal);
        Assert.Contains("(Submit) Tj", normal, StringComparison.Ordinal);
        var x = double.Parse(Td.Match(normal).Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.Equal((100 - (Width("Submit") * 12 / 1000)) / 2, x, 2);
        var y = double.Parse(Td.Match(normal).Groups[2].Value, CultureInfo.InvariantCulture);
        Assert.InRange(y, 8, 12);

        // The pressed look: the same caption on a darker background; the old caption's rollover is gone.
        Assert.StartsWith("0.6 0.6 0.6 rg\n0 0 100 30 re\nf\n", down, StringComparison.Ordinal);
        Assert.Contains("(Submit) Tj", down, StringComparison.Ordinal);
        Assert.DoesNotContain("(Old)", normal + down, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void PushButton_IconLayoutWithoutIcon_DrawsTheCaption(int layout)
    {
        // /TP 2 to 6 without an /MK /I icon: there is nothing to preserve, so the caption-only appearance is generated.
        var b = new TestFormBuilder();
        b.AddRawField("pic", $"/FT /Btn /Ff 65536 /DA (/Helv 12 Tf 0 g) /MK << /CA (Old) /TP {layout} >>", [100, 500, 200, 530]);
        var (output, result) = Fill(b, f => f.PushButton("pic").SetCaption("New"));

        using var form = PdfForm.Open(output);
        Assert.Contains("(New) Tj", Content(form, NormalAppearance(form, form.PushButton("pic").Node.Widgets[0])), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceSkipped);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void PushButton_IconLayoutWithIcon_KeepsAppearance_OneInfoPerField(int layout)
    {
        var (form, widget, ap) = ButtonWithIcon(layout);
        using (form)
        {
            form.PushButton("pic").SetCaption("New");
            using var output = new MemoryStream();
            var result = form.Save(output);

            Assert.Same(ap, widget.Dict.Get(FieldKeys.AP));
            var skipped = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceSkipped);
            Assert.Equal(FormDiagnosticSeverity.Info, skipped.Severity);
            Assert.Equal("pic", skipped.FieldName);
            Assert.Contains("not visible until a viewer regenerates", skipped.Message, StringComparison.Ordinal);
            Assert.Equal("New", form.PushButton("pic").Caption);
        }
    }

    [Fact]
    public void PushButton_IconOnlyLayout_KeepsAppearance_SaysCaptionNotDrawn()
    {
        var (form, widget, ap) = ButtonWithIcon(1);
        using (form)
        {
            form.PushButton("pic").SetCaption("New");
            using var output = new MemoryStream();
            var result = form.Save(output);

            Assert.Same(ap, widget.Dict.Get(FieldKeys.AP));
            var skipped = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceSkipped);
            Assert.Equal(FormDiagnosticSeverity.Info, skipped.Severity);
            Assert.Contains("icon only", skipped.Message, StringComparison.Ordinal);
            Assert.Contains("caption is not drawn", skipped.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>A push button with an existing /AP /N, /MK /TP <paramref name="layout"/> and an /MK /I icon (an empty form XObject).</summary>
    private static (PdfForm Form, WidgetInfo Widget, CosValue? Ap) ButtonWithIcon(int layout)
    {
        var b = new TestFormBuilder();
        b.AddRawField("pic", $"/FT /Btn /Ff 65536 /DA (/Helv 12 Tf 0 g) /MK << /CA (Old) /TP {layout} >> /AP << /N 99 0 R >>", [100, 500, 200, 530]);
        var form = PdfForm.Open(b.Build());
        var widget = form.PushButton("pic").Node.Widgets[0];
        var mk = (CosDictionary)form.Reader.Resolve(widget.Dict.Get(FieldKeys.MK)!);
        mk[CosName.Get("I")] = form.Reader.Add(new CosStream([]));
        form.Reader.MarkChanged(widget.Ref!);
        return (form, widget, widget.Dict.Get(FieldKeys.AP));
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private static byte[] Fixture(string relative) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", relative));

    private static (byte[] Output, FormSaveResult Result) Fill(TestFormBuilder builder, Action<PdfForm> fill, PdfFormSaveOptions? options = null)
    {
        using var form = PdfForm.Open(builder.Build());
        fill(form);
        using var output = new MemoryStream();
        var result = form.Save(output, options);
        return (output.ToArray(), result);
    }

    private static CosDictionary Resolved(PdfForm form, CosValue? value) => (CosDictionary)form.Reader.Resolve(value!);

    /// <summary>The widget's /AP /N (or /D) as a state dictionary; with <paramref name="single"/> its stream itself.</summary>
    private static CosDictionary States(PdfForm form, WidgetInfo widget, CosName which) =>
        Resolved(form, Resolved(form, widget.Dict.Get(FieldKeys.AP)).Get(which));

    private static CosValue? States(PdfForm form, WidgetInfo widget, CosName which, bool single) =>
        single ? Resolved(form, widget.Dict.Get(FieldKeys.AP)).Get(which) : States(form, widget, which);

    /// <summary>The raw references of every state in the widget's /AP /N and /D.</summary>
    private static List<(string, CosValue)> StateReferences(PdfForm form, WidgetInfo widget) =>
    [
        .. new[] { N, D }.SelectMany(which => States(form, widget, which).Entries.Select(e => (which.Value + "/" + e.Key.Value, e.Value))),
    ];

    private static CosStream NormalAppearance(PdfForm form, WidgetInfo widget) =>
        (CosStream)form.Reader.Resolve(Resolved(form, widget.Dict.Get(FieldKeys.AP)).Get(N)!);

    private static string Content(PdfForm form, CosValue? stream) => Encoding.Latin1.GetString(form.Reader.DecodeStream((CosStream)form.Reader.Resolve(stream!)));

    /// <summary>
    /// Checks that the mark drawn (the size and origin in <paramref name="content"/>) has the centre of its AFM glyph box
    /// at the centre of <paramref name="inner"/> (x, y, width, height) and, with <paramref name="fits"/>, fills the inside
    /// less 1 pt on each side in its larger dimension without leaving it.
    /// </summary>
    private static void AssertMarkCentred(string content, byte code, double[] inner, bool fits)
    {
        Assert.True(Standard14Font.FromBaseFont("ZapfDingbats")!.TryGetGlyphBBox(code, out var box));
        var size = double.Parse(Tf.Match(content).Groups[1].Value, CultureInfo.InvariantCulture);
        var td = Td.Match(content);
        var x = double.Parse(td.Groups[1].Value, CultureInfo.InvariantCulture);
        var y = double.Parse(td.Groups[2].Value, CultureInfo.InvariantCulture);
        Assert.InRange(x + (((box.Left + box.Right) / 2) * size / 1000), inner[0] + (inner[2] / 2) - 0.01, inner[0] + (inner[2] / 2) + 0.01);
        Assert.InRange(y + (((box.Bottom + box.Top) / 2) * size / 1000), inner[1] + (inner[3] / 2) - 0.01, inner[1] + (inner[3] / 2) + 0.01);
        if (fits)
        {
            var width = (box.Right - box.Left) * size / 1000;
            var height = (box.Top - box.Bottom) * size / 1000;
            Assert.True(width <= inner[2] - 2 + 0.01 && height <= inner[3] - 2 + 0.01, $"{width} x {height}");
            Assert.True(Math.Abs(width - (inner[2] - 2)) < 0.01 || Math.Abs(height - (inner[3] - 2)) < 0.01, $"{width} x {height}");
        }
    }

    /// <summary>Helvetica advance of WinAnsi text, in 1/1000 em.</summary>
    private static double Width(string text)
    {
        Assert.True(SimpleEncodings.WinAnsi.TryEncode(text, out var codes));
        return Standard14Font.FromBaseFont("Helvetica")!.Width(codes);
    }
}
