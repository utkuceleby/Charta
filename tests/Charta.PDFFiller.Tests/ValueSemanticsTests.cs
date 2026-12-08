using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// What each setter writes into the field and widget dictionaries (ISO 32000-2 §12.7.5), asserted on the
/// reader's object graph, plus the dirty list and the pending diagnostics that Save will use. No appearances yet.
/// </summary>
public class ValueSemanticsTests
{
    private const int RadiosInUnison = 1 << 25;

    private static readonly double[] Box = [50, 700, 250, 720];
    private static readonly CosName V = CosName.Get("V");
    private static readonly CosName I = CosName.Get("I");
    private static readonly CosName AS = CosName.Get("AS");
    private static readonly CosName RV = CosName.Get("RV");
    private static readonly CosName MK = CosName.Get("MK");
    private static readonly CosName CA = CosName.Get("CA");
    private static readonly CosName Off = CosName.Get("Off");

    private static PdfForm Open(TestFormBuilder builder) => PdfForm.Open(builder.Build());

    /// <summary>The field dictionary as the reader holds it now (a fresh read of its indirect reference).</summary>
    private static CosDictionary Fresh(PdfForm form, FormField field) => (CosDictionary)form.Reader.Resolve(field.Node.Ref!);

    private static CosDictionary FreshWidget(PdfForm form, FormField field, int index) =>
        (CosDictionary)form.Reader.Resolve(field.Node.Widgets[index].Ref!);

    /// <summary>The objects marked changed are exactly <paramref name="expected"/> (a forgotten MarkChanged would lose the edit at save).</summary>
    private static void AssertChanged(PdfForm form, params CosReference[] expected) =>
        Assert.Equal(expected.OrderBy(r => r.ObjectNumber).ToArray(), form.Reader.ChangedObjects.OrderBy(r => r.ObjectNumber).ToArray());

    private static byte[] BytesOf(CosValue? value) => Assert.IsType<CosString>(value).Bytes;

    /// <summary>A classic-xref PDF: 1 catalog, 2 pages, 3 one page, 4 the AcroForm, then 5, 6, 7 ... from <paramref name="nodeBodies"/>.</summary>
    private static PdfForm OpenRaw(string acroFormBody, params string[] nodeBodies)
    {
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << >> >>",
            acroFormBody,
        };
        bodies.AddRange(nodeBodies);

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
        return PdfForm.Open(Encoding.Latin1.GetBytes(sb.ToString()));
    }

    // ---- Text ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Text_SetValue_WritesV_ReturnsThis_MarksChanged_AndIsDirty()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, value: "old");
        using var form = Open(b);
        var field = form.Text("name");

        var returned = field.SetValue("Hello");

        Assert.Same(field, returned);
        Assert.Equal("Hello"u8.ToArray(), BytesOf(Fresh(form, field).Get(V)));
        Assert.Equal("Hello", field.Value);
        Assert.Contains(field.Node.Ref!, form.Reader.ChangedObjects);
        Assert.Same(field.Node, Assert.Single(form.DirtyFields));
        Assert.Empty(form.PendingDiagnostics);
    }

    [Fact]
    public void Text_Utf16WhenNeeded_PdfDocWhenPossible()
    {
        var b = new TestFormBuilder();
        b.AddTextField("a", Box);
        b.AddTextField("b", Box);
        using var form = Open(b);

        form.Text("a").SetValue("Plain ASCII 123");
        form.Text("b").SetValue("Ωmega");

        // Printable ASCII is identical in PDFDocEncoding: one byte per character, no byte-order mark.
        Assert.Equal(Encoding.ASCII.GetBytes("Plain ASCII 123"), BytesOf(Fresh(form, form.Text("a")).Get(V)));

        // Anything else is UTF-16BE with a byte-order mark (§7.9.2.2).
        Assert.Equal([0xFE, 0xFF, 0x03, 0xA9, 0x00, 0x6D, 0x00, 0x65, 0x00, 0x67, 0x00, 0x61], BytesOf(Fresh(form, form.Text("b")).Get(V)));
        Assert.Equal("Ωmega", form.Text("b").Value);
    }

    [Fact]
    public void PdfText_LatinChar_UsesPdfDocByte()
    {
        Assert.Equal(new byte[] { 0xE9 }, PdfText.Encode("é").Bytes);

        // PDFDocEncoding differs from Latin-1: the Euro is 0xA0 and the dotless i is 0x9A (ISO 32000-2 Annex D).
        Assert.Equal(new byte[] { 0xA0, 0x9A }, PdfText.Encode("€ı").Bytes);
        Assert.Equal("€ı", PdfText.Decode([0xA0, 0x9A]));
        Assert.Equal("˘", PdfText.Decode([0x18]));

        // One character without a PDFDocEncoding code sends the whole string to UTF-16BE.
        Assert.Equal(new byte[] { 0xFE, 0xFF, 0x00, 0xE9, 0x01, 0x1F }, PdfText.Encode("éğ").Bytes);
    }

    [Fact]
    public void Text_Turkish_RoundTripsInV()
    {
        const string Value = "Ağrı Dağı İş Şubesi";
        var b = new TestFormBuilder();
        b.AddTextField("t", Box);
        using var form = Open(b);

        form.Text("t").SetValue(Value);

        var bytes = BytesOf(Fresh(form, form.Text("t")).Get(V));
        Assert.Equal([0xFE, 0xFF], bytes[..2]);
        Assert.Equal(Value, PdfText.Decode(bytes));
        Assert.Equal(Value, form.Text("t").Value);
    }

    [Fact]
    public void Text_SingleLine_NewlinesBecomeSpaces_Multiline_KeepsThem()
    {
        var b = new TestFormBuilder();
        b.AddTextField("one", Box);
        b.AddTextField("many", Box, flags: TestFormBuilder.Flags.Multiline);
        using var form = Open(b);

        form.Text("one").SetValue("a\r\nb\nc\rd");
        form.Text("many").SetValue("a\r\nb\nc");

        Assert.Equal("a b c d", form.Text("one").Value);
        Assert.Equal("a\r\nb\nc", form.Text("many").Value);
    }

    [Fact]
    public void MaxLen_StoredUntruncated_WithDiagnostic()
    {
        var b = new TestFormBuilder();
        b.AddTextField("short", Box, maxLen: 5);
        using var form = Open(b);
        var field = form.Text("short");

        field.SetValue("12345");
        Assert.Empty(form.PendingDiagnostics);

        field.SetValue("1234567");

        Assert.Equal("1234567", field.Value);
        var diagnostic = Assert.Single(form.PendingDiagnostics);
        Assert.Equal(FormDiagnosticCode.ValueExceedsMaxLen, diagnostic.Code);
        Assert.Equal("short", diagnostic.FieldName);

        // The report belongs to the value that was too long: a later value that fits clears it.
        field.SetValue("12");
        Assert.Empty(form.PendingDiagnostics);
    }

    [Fact]
    public void MaxLen_CountsCharacters_NotUtf16Units()
    {
        var b = new TestFormBuilder();
        b.AddTextField("t", Box, maxLen: 2);
        using var form = Open(b);

        // Two characters (one of them outside the BMP) fit a /MaxLen of 2.
        form.Text("t").SetValue("a\U0001F600");

        Assert.Empty(form.PendingDiagnostics);
    }

    [Fact]
    public void Text_PlainValue_RemovesRichText_WithDiagnostic()
    {
        var b = new TestFormBuilder();
        b.AddTextField("rich", Box, rawExtra: "/RV (<body><p>x</p></body>)");
        b.AddTextField("plain", Box);
        using var form = Open(b);

        form.Text("rich").SetValue("new");
        form.Text("plain").SetValue("new");

        Assert.False(Fresh(form, form.Text("rich")).ContainsKey(RV));
        var diagnostic = Assert.Single(form.PendingDiagnostics);
        Assert.Equal(FormDiagnosticCode.RichTextRemoved, diagnostic.Code);
        Assert.Equal("rich", diagnostic.FieldName);
    }

    [Fact]
    public void Text_SetValueWithStyle_RecordsTheOverride()
    {
        var b = new TestFormBuilder();
        b.AddTextField("t", Box);
        b.AddTextField("u", Box);
        using var form = Open(b);

        form.Text("t").SetValue("x", s => s.FontSize(14).FontColor(new Color(1, 2, 3)).FontFamily("Courier"));
        form.Text("u").SetValue("y");

        var style = form.StyleOf(form.Text("t").Node);
        Assert.NotNull(style);
        Assert.Equal(14, style.FontSizePoints);
        Assert.Equal(new Color(1, 2, 3), style.TextColor);
        Assert.Equal("Courier", style.Family);
        Assert.Null(form.StyleOf(form.Text("u").Node));

        // A later plain SetValue drops the override.
        form.Text("t").SetValue("z");
        Assert.Null(form.StyleOf(form.Text("t").Node));
    }

    [Fact]
    public void Text_NullArguments_Throw()
    {
        var b = new TestFormBuilder();
        b.AddTextField("t", Box);
        using var form = Open(b);

        Assert.Throws<ArgumentNullException>(() => form.Text("t").SetValue(null!));
        Assert.Throws<ArgumentNullException>(() => form.Text("t").SetValue("x", null!));
        Assert.Empty(form.DirtyFields);
    }

    [Fact]
    public void ReadOnlyFields_AreFillable()
    {
        var b = new TestFormBuilder();
        b.AddTextField("ro", Box, flags: TestFormBuilder.Flags.ReadOnly);
        b.AddCheckBox("rocb", [10, 10, 24, 24], flags: TestFormBuilder.Flags.ReadOnly);
        using var form = Open(b);

        form.Text("ro").SetValue("filled");
        form.CheckBox("rocb").Check();

        Assert.Equal("filled", form.Text("ro").Value);
        Assert.True(form.CheckBox("rocb").IsChecked);
    }

    [Fact]
    public void Text_FieldWithWidgetKids_WritesVOnTheFieldNotTheWidgets()
    {
        var b = new TestFormBuilder();
        b.AddTextField("two", Box, moreRects: [[50, 600, 250, 620]]);
        using var form = Open(b);
        var field = form.Text("two");

        field.SetValue("shared");

        Assert.Equal("shared", PdfText.Decode(BytesOf(Fresh(form, field).Get(V))));
        Assert.False(FreshWidget(form, field, 0).ContainsKey(V));
        Assert.False(FreshWidget(form, field, 1).ContainsKey(V));
    }

    [Fact]
    public void Text_InheritedValue_IsOverriddenOnTheTerminalField()
    {
        var b = new TestFormBuilder();
        var group = b.AddNode("g", ft: "Tx", value: "inherited");
        b.AddRawField("leaf", string.Empty, Box, parent: group);
        using var form = Open(b);
        var field = form.Text("g.leaf");
        Assert.Equal("inherited", field.Value);

        field.SetValue("own");

        Assert.Equal("own", field.Value);
        Assert.Equal("inherited", PdfText.Decode(BytesOf(form.Reader.Resolve(field.Node.Parent!.Ref!) is CosDictionary parent ? parent.Get(V) : null)));
    }

    [Fact]
    public void DirtyFields_KeepInsertionOrder_WithoutDuplicates()
    {
        var b = new TestFormBuilder();
        b.AddTextField("a", Box);
        b.AddTextField("b", Box);
        b.AddTextField("c", Box);
        using var form = Open(b);

        form.Text("c").SetValue("1");
        form.Text("a").SetValue("2");
        form.Text("c").SetValue("3");

        Assert.Equal(["c", "a"], form.DirtyFields.Select(n => n.FullName).ToArray());
    }

    [Fact]
    public void DirectFieldInsideIndirectParentKids_MarksTheParentChanged()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /T (p) /Kids [ << /T (x) /FT /Tx /Subtype /Widget /Rect [0 0 10 10] >> ] >>");
        var field = form.Text("p.x");
        Assert.Null(field.Node.Ref);

        field.SetValue("direct");

        Assert.Equal("direct", field.Value);
        Assert.Contains(new CosReference(5), form.Reader.ChangedObjects);
    }

    [Fact]
    public void DirectFieldInsideIndirectKidsArray_MarksTheArrayChanged()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /T (p) /Kids 6 0 R >>",
            "[ << /T (x) /FT /Tx /Subtype /Widget /Rect [0 0 10 10] >> ]");
        var field = form.Text("p.x");

        field.SetValue("v");

        Assert.Contains(new CosReference(6), form.Reader.ChangedObjects);
    }

    [Fact]
    public void DirectRootFieldInAcroFormFields_MarksTheAcroFormChanged()
    {
        using var form = OpenRaw("<< /Fields [ << /T (x) /FT /Tx /Subtype /Widget /Rect [0 0 10 10] >> ] >>");

        form.Text("x").SetValue("v");

        Assert.Contains(new CosReference(4), form.Reader.ChangedObjects);
    }

    // ---- CheckBox -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("1")]
    [InlineData("On")]
    [InlineData("Ja")]
    [InlineData("Yes")]
    public void CheckBox_NonYesOnState_Used(string onState)
    {
        var b = new TestFormBuilder();
        b.AddCheckBox("cb", [10, 10, 24, 24], onState: onState);
        using var form = Open(b);
        var field = form.CheckBox("cb");
        Assert.Equal([onState], field.OnStates);

        var returned = field.Check();

        Assert.Same(field, returned);
        Assert.Equal(CosName.Get(onState), Fresh(form, field).Get(V));
        Assert.Equal(CosName.Get(onState), FreshWidget(form, field, 0).Get(AS));
        Assert.True(field.IsChecked);
        Assert.Equal(onState, field.Value);
        Assert.Same(field.Node, Assert.Single(form.DirtyFields));

        field.Uncheck();

        Assert.Equal(Off, Fresh(form, field).Get(V));
        Assert.Equal(Off, FreshWidget(form, field, 0).Get(AS));
        Assert.False(field.IsChecked);
        Assert.Equal("Off", field.Value);
    }

    [Fact]
    public void CheckBox_WithoutAppearance_UsesYes()
    {
        var b = new TestFormBuilder();
        b.AddRawField("cb", "/FT /Btn", [10, 10, 24, 24]);
        using var form = Open(b);
        var field = form.CheckBox("cb");
        Assert.Equal(["Yes"], field.OnStates);

        field.Check();

        Assert.Equal(CosName.Get("Yes"), Fresh(form, field).Get(V));
        Assert.Equal(CosName.Get("Yes"), Fresh(form, field).Get(AS));
        Assert.True(field.IsChecked);
    }

    [Fact]
    public void CheckBox_SetChecked_Delegates()
    {
        var b = new TestFormBuilder();
        b.AddCheckBox("cb", [10, 10, 24, 24], onState: "Ja");
        using var form = Open(b);
        var field = form.CheckBox("cb");

        Assert.Same(field, field.SetChecked(true));
        Assert.True(field.IsChecked);
        Assert.Same(field, field.SetChecked(false));
        Assert.False(field.IsChecked);
    }

    [Fact]
    public void CheckBox_SetExportValue_RequiresAnOnState()
    {
        var b = new TestFormBuilder();
        b.AddCheckBox("cb", [10, 10, 24, 24], onState: "Ja");
        using var form = Open(b);
        var field = form.CheckBox("cb");

        var wrong = Assert.Throws<ArgumentException>(() => field.SetExportValue("Nein"));
        Assert.Contains("Ja", wrong.Message);
        var off = Assert.Throws<ArgumentException>(() => field.SetExportValue("Off"));
        Assert.Contains("Ja", off.Message);
        Assert.Empty(form.DirtyFields);

        field.SetExportValue("Ja");

        Assert.Equal(CosName.Get("Ja"), Fresh(form, field).Get(V));
        Assert.Equal(CosName.Get("Ja"), FreshWidget(form, field, 0).Get(AS));
    }

    [Fact]
    public void CheckBox_StringV_IsAcceptedAsTheState()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R 6 0 R] >>",
            "<< /T (on) /FT /Btn /V (Yes) /Subtype /Widget /Rect [0 0 10 10] /AP << /N << /Yes 7 0 R /Off 7 0 R >> >> >>",
            "<< /T (off) /FT /Btn /V (Off) /Subtype /Widget /Rect [0 0 10 10] /AP << /N << /Yes 7 0 R /Off 7 0 R >> >> >>",
            "<< >>");

        Assert.True(form.CheckBox("on").IsChecked);
        Assert.Equal("Yes", form.CheckBox("on").Value);
        Assert.False(form.CheckBox("off").IsChecked);

        // Writing replaces the string with the proper name.
        form.CheckBox("on").Uncheck();
        Assert.False(form.CheckBox("on").IsChecked);
        Assert.Equal(Off, form.Reader.Resolve(new CosReference(5)) is CosDictionary d ? d.Get(V) : null);
    }

    [Fact]
    public void CheckBox_OnStateIdentity_UsesRawNameBytes()
    {
        // /#C3#A9 is UTF-8 "é"; /#E9 is the single byte E9, shown as "é" too. They are different names.
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /T (cb) /FT /Btn /Kids [6 0 R 7 0 R] >>",
            "<< /Parent 5 0 R /Subtype /Widget /Rect [0 0 10 10] /AS /Off /AP << /N << /#C3#A9 8 0 R /Off 8 0 R >> >> >>",
            "<< /Parent 5 0 R /Subtype /Widget /Rect [20 0 30 10] /AS /Off /AP << /N << /#E9 8 0 R /Off 8 0 R >> >> >>",
            "<< >>");
        var field = form.CheckBox("cb");
        var first = CosName.FromBytes([0xC3, 0xA9]);
        var second = CosName.FromBytes([0xE9]);
        Assert.NotEqual(first, second);
        Assert.Equal(first.Value, second.Value);

        // Equal display strings collapse in the public list.
        Assert.Equal(["é"], field.OnStates);

        // The first one in /AP /N order wins, and the widget with the other name stays off.
        field.SetExportValue("é");

        Assert.Equal(first, Fresh(form, field).Get(V));
        Assert.Equal(first, FreshWidget(form, field, 0).Get(AS));
        Assert.Equal(Off, FreshWidget(form, field, 1).Get(AS));
    }

    [Fact]
    public void CheckBox_Check_GivesEachWidgetItsOwnOnState()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /T (cb) /FT /Btn /Kids [6 0 R 7 0 R] >>",
            "<< /Parent 5 0 R /Subtype /Widget /Rect [0 0 10 10] /AS /Off /AP << /N << /A 8 0 R /Off 8 0 R >> >> >>",
            "<< /Parent 5 0 R /Subtype /Widget /Rect [20 0 30 10] /AS /Off /AP << /N << /B 8 0 R /Off 8 0 R >> >> >>",
            "<< >>");
        var field = form.CheckBox("cb");
        Assert.Equal(["A", "B"], field.OnStates);

        field.Check();

        Assert.Equal(CosName.Get("A"), Fresh(form, field).Get(V));
        Assert.Equal(CosName.Get("A"), FreshWidget(form, field, 0).Get(AS));
        Assert.Equal(CosName.Get("B"), FreshWidget(form, field, 1).Get(AS));
        Assert.Contains(new CosReference(6), form.Reader.ChangedObjects);
        Assert.Contains(new CosReference(7), form.Reader.ChangedObjects);
    }

    // ---- RadioGroup ---------------------------------------------------------------------------------------------

    private static TestFormBuilder RadioForm(out IReadOnlyList<(string, double[])> buttons, int flags = 0, string? selected = null, string[]? opt = null, params string[] states)
    {
        var names = states.Length == 0 ? ["red", "green", "blue"] : states;
        buttons = names.Select((n, i) => (n, new double[] { 10 + (i * 30), 40, 24 + (i * 30), 54 })).ToList();
        var b = new TestFormBuilder();
        b.AddRadioGroup("color", buttons, selected, flags, opt: opt);
        return b;
    }

    [Fact]
    public void Radio_Select_SetsVAndEveryKidsAs()
    {
        using var form = Open(RadioForm(out _, selected: "red"));
        var field = form.RadioGroup("color");
        Assert.Equal("red", field.SelectedValue);

        var returned = field.Select("green");

        Assert.Same(field, returned);
        Assert.Equal(CosName.Get("green"), Fresh(form, field).Get(V));
        Assert.Equal(Off, FreshWidget(form, field, 0).Get(AS));
        Assert.Equal(CosName.Get("green"), FreshWidget(form, field, 1).Get(AS));
        Assert.Equal(Off, FreshWidget(form, field, 2).Get(AS));
        Assert.Equal("green", field.SelectedValue);
        Assert.Same(field.Node, Assert.Single(form.DirtyFields));
        AssertChanged(form, field.Node.Ref!, field.Node.Widgets[0].Ref!, field.Node.Widgets[1].Ref!, field.Node.Widgets[2].Ref!);
    }

    [Fact]
    public void Radio_UnknownValue_Throws_AndChangesNothing()
    {
        using var form = Open(RadioForm(out _));
        var field = form.RadioGroup("color");

        var e = Assert.Throws<ArgumentException>(() => field.Select("purple"));
        Assert.Contains("red", e.Message);
        Assert.Throws<ArgumentException>(() => field.Select("Off"));
        Assert.Empty(form.DirtyFields);
        Assert.Empty(form.Reader.ChangedObjects);
    }

    [Fact]
    public void Radio_OptIndices()
    {
        using var form = Open(RadioForm(out _, opt: ["Alpha", "Beta", "Gamma"], states: ["0", "1", "2"]));
        var field = form.RadioGroup("color");
        Assert.Equal(["Alpha", "Beta", "Gamma"], field.Options);

        field.Select("Beta");

        // /V and /AS carry the kid's on-state name (the index), never the /Opt text.
        Assert.Equal(CosName.Get("1"), Fresh(form, field).Get(V));
        Assert.Equal(Off, FreshWidget(form, field, 0).Get(AS));
        Assert.Equal(CosName.Get("1"), FreshWidget(form, field, 1).Get(AS));
        Assert.Equal("Beta", field.SelectedValue);
        AssertChanged(form, field.Node.Ref!, field.Node.Widgets[0].Ref!, field.Node.Widgets[1].Ref!, field.Node.Widgets[2].Ref!);

        // The state names are not export values once /Opt exists.
        Assert.Throws<ArgumentException>(() => field.Select("1"));
    }

    [Fact]
    public void Radio_RadiosInUnison_TurnsEveryKidWithTheStateOn()
    {
        using var form = Open(RadioForm(out _, flags: RadiosInUnison, states: ["x", "x", "y"]));
        var field = form.RadioGroup("color");

        field.Select("x");

        Assert.Equal(CosName.Get("x"), FreshWidget(form, field, 0).Get(AS));
        Assert.Equal(CosName.Get("x"), FreshWidget(form, field, 1).Get(AS));
        Assert.Equal(Off, FreshWidget(form, field, 2).Get(AS));
        AssertChanged(form, field.Node.Ref!, field.Node.Widgets[0].Ref!, field.Node.Widgets[1].Ref!, field.Node.Widgets[2].Ref!);
    }

    [Fact]
    public void Radio_WithoutUnison_OnlyTheFirstKidWithTheStateTurnsOn()
    {
        using var form = Open(RadioForm(out _, states: ["x", "x", "y"]));
        var field = form.RadioGroup("color");

        field.Select("x");

        Assert.Equal(CosName.Get("x"), FreshWidget(form, field, 0).Get(AS));
        Assert.Equal(Off, FreshWidget(form, field, 1).Get(AS));
        Assert.Equal(Off, FreshWidget(form, field, 2).Get(AS));
    }

    [Fact]
    public void Radio_Clear_TurnsEverythingOff()
    {
        using var form = Open(RadioForm(out _, selected: "blue"));
        var field = form.RadioGroup("color");

        var returned = field.Clear();

        Assert.Same(field, returned);
        Assert.Equal(Off, Fresh(form, field).Get(V));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(Off, FreshWidget(form, field, i).Get(AS));
        }

        Assert.Null(field.SelectedValue);
        AssertChanged(form, field.Node.Ref!, field.Node.Widgets[0].Ref!, field.Node.Widgets[1].Ref!, field.Node.Widgets[2].Ref!);
    }

    [Fact]
    public void Radio_Clear_NoToggleToOff_Throws()
    {
        using var form = Open(RadioForm(out _, flags: TestFormBuilder.Flags.NoToggleToOff, selected: "blue"));
        var field = form.RadioGroup("color");

        Assert.Throws<InvalidOperationException>(() => field.Clear());

        Assert.Equal("blue", field.SelectedValue);
        Assert.Empty(form.DirtyFields);
    }

    // ---- Choice -------------------------------------------------------------------------------------------------

    [Fact]
    public void Choice_ExportBeatsDisplay()
    {
        // Entry 0: export x shown as y. Entry 1: export y shown as z. "y" is entry 0's display and entry 1's export.
        var b = new TestFormBuilder();
        b.AddChoice("c", Box, [("x", "y"), ("y", "z")], combo: true);
        using var form = Open(b);
        var field = form.Choice("c");

        field.Select("y");
        Assert.Equal(["y"], field.SelectedValues);
        Assert.Equal("y", PdfText.Decode(BytesOf(Fresh(form, field).Get(V))));

        // Deterministic: the same call gives the same result, and the display-text route still works for "z".
        field.Select("y");
        Assert.Equal(["y"], field.SelectedValues);
        field.Select("z");
        Assert.Equal(["y"], field.SelectedValues);
    }

    [Fact]
    public void Choice_DisplayMatch_StoresTheExportValue()
    {
        var b = new TestFormBuilder();
        b.AddChoice("c", Box, [("TR", "Türkiye"), ("DE", "Almanya")], combo: true);
        using var form = Open(b);

        form.Choice("c").Select("Almanya");

        Assert.Equal("DE", PdfText.Decode(BytesOf(Fresh(form, form.Choice("c")).Get(V))));
        Assert.Equal(["DE"], form.Choice("c").SelectedValues);
        Assert.Same(form.Choice("c").Node, Assert.Single(form.DirtyFields));
        AssertChanged(form, form.Choice("c").Node.Ref!);
    }

    [Fact]
    public void Choice_Single_WritesStringV_AndRemovesI()
    {
        var b = new TestFormBuilder();
        b.AddChoice("c", Box, ["a", "b", "c"], selected: ["a"]);
        using var form = Open(b);
        Assert.True(Fresh(form, form.Choice("c")).ContainsKey(I));

        var returned = form.Choice("c").Select("c");

        Assert.Same(form.Choice("c"), returned);
        Assert.Equal("c", PdfText.Decode(BytesOf(Fresh(form, form.Choice("c")).Get(V))));
        Assert.False(Fresh(form, form.Choice("c")).ContainsKey(I));
        AssertChanged(form, form.Choice("c").Node.Ref!);
    }

    [Fact]
    public void Choice_MultiSelect_WritesArrayV_AndSortedI()
    {
        var b = new TestFormBuilder();
        b.AddChoice("list", Box, ["a", "b", "c", "d"], flags: TestFormBuilder.Flags.MultiSelect);
        using var form = Open(b);

        form.Choice("list").Select("d", "b");

        var dict = Fresh(form, form.Choice("list"));
        var v = Assert.IsType<CosArray>(dict.Get(V));
        Assert.Equal(["b", "d"], v.Items.Select(x => PdfText.Decode(BytesOf(x))).ToArray());
        var indices = Assert.IsType<CosArray>(dict.Get(I));
        Assert.Equal([1L, 3L], indices.Items.Select(x => Assert.IsType<CosInteger>(x).Value).ToArray());
        Assert.Equal(["b", "d"], form.Choice("list").SelectedValues);
        Assert.Equal("b", form.Choice("list").Value);
        AssertChanged(form, form.Choice("list").Node.Ref!);

        // A single value on a multi-select field is still an array.
        form.Choice("list").Select("c");
        Assert.IsType<CosArray>(Fresh(form, form.Choice("list")).Get(V));
    }

    [Fact]
    public void Choice_NotInOpt_ListBox_Throws()
    {
        var b = new TestFormBuilder();
        b.AddChoice("list", Box, ["a", "b"]);
        b.AddChoice("fixed", Box, ["a", "b"], combo: true);
        using var form = Open(b);

        var e = Assert.Throws<ArgumentException>(() => form.Choice("list").Select("zzz"));
        Assert.Contains("zzz", e.Message);
        Assert.Throws<ArgumentException>(() => form.Choice("fixed").Select("zzz"));
        Assert.Empty(form.DirtyFields);
    }

    [Fact]
    public void Choice_NotInOpt_EditableCombo_IsAllowed_WithoutI()
    {
        var b = new TestFormBuilder();
        b.AddChoice("free", Box, ["a", "b"], combo: true, flags: TestFormBuilder.Flags.Edit, selected: ["a"]);
        using var form = Open(b);

        form.Choice("free").Select("custom text");

        Assert.Equal("custom text", PdfText.Decode(BytesOf(Fresh(form, form.Choice("free")).Get(V))));
        Assert.False(Fresh(form, form.Choice("free")).ContainsKey(I));
        Assert.Equal(["custom text"], form.Choice("free").SelectedValues);
        AssertChanged(form, form.Choice("free").Node.Ref!);
    }

    [Fact]
    public void Choice_MoreThanOneValue_OnSingleSelect_Throws()
    {
        var b = new TestFormBuilder();
        b.AddChoice("c", Box, ["a", "b"], combo: true);
        using var form = Open(b);

        Assert.Throws<ArgumentException>(() => form.Choice("c").Select("a", "b"));
        Assert.Empty(form.DirtyFields);
    }

    [Fact]
    public void Choice_OptExport_NonUtf8LatinBytes_CopiedIntoVByteIdentical()
    {
        // Export value bytes E9 AD 41: 0xE9 is é in PDFDocEncoding, 0xAD has no PDFDocEncoding character, so decoding and
        // re-encoding would not give these bytes back. /V must carry the /Opt string's own bytes.
        byte[] export = [0xE9, 0xAD, 0x41];
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /FT /Ch /T (c) /Ff 131072 /Opt [ [<E9AD41> (Shown)] (b) ] /Subtype /Widget /Rect [0 0 10 10] >>");
        var field = form.Choice("c");

        field.Select("Shown");

        Assert.Equal(export, BytesOf(Fresh(form, field).Get(V)));
        field.Select(field.Options[0].ExportValue);
        Assert.Equal(export, BytesOf(Fresh(form, field).Get(V)));
    }

    [Fact]
    public void Choice_OptExport_MultiSelect_ArrayItemsKeepOptBytes()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /FT /Ch /T (l) /Ff 2097152 /Opt [ <E9AD41> (b) <FEFF011F> ] /Subtype /Widget /Rect [0 0 10 10] >>");
        var field = form.Choice("l");

        field.Select("b", field.Options[0].ExportValue, "ğ");

        var v = Assert.IsType<CosArray>(Fresh(form, field).Get(V));
        Assert.Equal(new byte[] { 0xE9, 0xAD, 0x41 }, BytesOf(v.Items[0]));
        Assert.Equal("b"u8.ToArray(), BytesOf(v.Items[1]));
        Assert.Equal(new byte[] { 0xFE, 0xFF, 0x01, 0x1F }, BytesOf(v.Items[2]));
    }

    [Fact]
    public void Choice_EditableCombo_FreeText_IsStillEncoded()
    {
        var b = new TestFormBuilder();
        b.AddChoice("free", Box, ["a", "b"], combo: true, flags: TestFormBuilder.Flags.Edit);
        using var form = Open(b);

        form.Choice("free").Select("é");

        Assert.Equal(new byte[] { 0xE9 }, BytesOf(Fresh(form, form.Choice("free")).Get(V)));
    }

    [Fact]
    public void Choice_Clear_RemovesVAndI()
    {
        var b = new TestFormBuilder();
        b.AddChoice("c", Box, ["a", "b"], selected: ["b"]);
        using var form = Open(b);

        var returned = form.Choice("c").Clear();

        Assert.Same(form.Choice("c"), returned);
        var dict = Fresh(form, form.Choice("c"));
        Assert.False(dict.ContainsKey(V));
        Assert.False(dict.ContainsKey(I));
        Assert.Empty(form.Choice("c").SelectedValues);
        Assert.Null(form.Choice("c").Value);
        AssertChanged(form, form.Choice("c").Node.Ref!);
    }

    [Fact]
    public void Choice_Clear_WithInheritedV_WritesAnExplicitEmptyValue()
    {
        var b = new TestFormBuilder();
        var group = b.AddNode("g", ft: "Ch", value: "inh");
        b.AddRawField("c", "/Opt [(a) (b)]", Box, parent: group);
        using var form = Open(b);
        Assert.Equal(["inh"], form.Choice("g.c").SelectedValues);

        form.Choice("g.c").Clear();

        Assert.Empty(form.Choice("g.c").SelectedValues);
        AssertChanged(form, form.Choice("g.c").Node.Ref!);
    }

    // ---- PushButton ---------------------------------------------------------------------------------------------

    [Fact]
    public void PushButton_SetCaption_SetsMkCaOnTheWidget()
    {
        var b = new TestFormBuilder();
        b.AddPushButton("go", Box, caption: "Old");
        b.AddPushButton("bare", Box);
        using var form = Open(b);

        var returned = form.PushButton("go").SetCaption("Gönder");
        form.PushButton("bare").SetCaption("Send");

        Assert.Same(form.PushButton("go"), returned);
        var mk = Assert.IsType<CosDictionary>(Fresh(form, form.PushButton("go")).Get(MK));
        Assert.Equal("Gönder", PdfText.Decode(BytesOf(mk.Get(CA))));
        Assert.Equal("Gönder", form.PushButton("go").Caption);
        Assert.Equal("Send", form.PushButton("bare").Caption);
        Assert.Contains(form.PushButton("go").Node.Ref!, form.Reader.ChangedObjects);
        Assert.Equal(["go", "bare"], form.DirtyFields.Select(n => n.FullName).ToArray());
    }

    [Fact]
    public void PushButton_SetCaption_AppliesToEveryWidget_AndEditsAnIndirectMkInPlace()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /T (go) /FT /Btn /Ff 65536 /Kids [6 0 R 7 0 R] >>",
            "<< /Parent 5 0 R /Subtype /Widget /Rect [0 0 10 10] /MK 8 0 R >>",
            "<< /Parent 5 0 R /Subtype /Widget /Rect [20 0 30 10] >>",
            "<< /BC [0] >>");
        var field = form.PushButton("go");

        field.SetCaption("Hi");

        var first = Assert.IsType<CosDictionary>(form.Reader.Resolve(new CosReference(8)));
        Assert.Equal("Hi", PdfText.Decode(BytesOf(first.Get(CA))));
        Assert.True(first.ContainsKey(CosName.Get("BC")));
        var secondWidget = (CosDictionary)form.Reader.Resolve(new CosReference(7));
        var secondMk = Assert.IsType<CosDictionary>(secondWidget.Get(MK));
        Assert.Equal("Hi", PdfText.Decode(BytesOf(secondMk.Get(CA))));
        Assert.Contains(new CosReference(8), form.Reader.ChangedObjects);
        Assert.Contains(new CosReference(7), form.Reader.ChangedObjects);
    }

    // ---- Direct widget dictionaries: the owner that holds them is the object to mark ----------------------------

    private const string DirectCheckWidget = "<< /Subtype /Widget /Rect [0 0 10 10] /AS /Off /AP << /N << /Yes 9 0 R /Off 9 0 R >> >> >>";

    [Fact]
    public void CheckBox_DirectWidgetsInIndirectKidsArray_MarksTheFieldAndTheArray()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /T (cb) /FT /Btn /Kids 6 0 R >>",
            $"[ {DirectCheckWidget} ]",
            "<< >>", "<< >>", "<< >>");
        var field = form.CheckBox("cb");
        Assert.Null(field.Node.Widgets[0].Ref);

        field.Check();

        var widget = (CosDictionary)Assert.IsType<CosArray>(form.Reader.Resolve(new CosReference(6))).Items[0];
        Assert.Equal(CosName.Get("Yes"), widget.Get(AS));
        AssertChanged(form, new CosReference(5), new CosReference(6));
    }

    [Fact]
    public void CheckBox_DirectWidgetsInDirectKids_MarksTheField()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            $"<< /T (cb) /FT /Btn /Kids [ {DirectCheckWidget} ] >>",
            "<< >>", "<< >>", "<< >>", "<< >>");
        var field = form.CheckBox("cb");

        field.Check();

        Assert.Equal(CosName.Get("Yes"), field.Node.Widgets[0].Dict.Get(AS));
        AssertChanged(form, new CosReference(5));
    }

    [Fact]
    public void Radio_DirectWidgetsInIndirectKidsArray_MarksTheFieldAndTheArray()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /T (r) /FT /Btn /Ff 32768 /Kids 6 0 R >>",
            "[ << /Subtype /Widget /Rect [0 0 10 10] /AS /Off /AP << /N << /a 9 0 R /Off 9 0 R >> >> >> << /Subtype /Widget /Rect [20 0 30 10] /AS /Off /AP << /N << /b 9 0 R /Off 9 0 R >> >> >> ]",
            "<< >>", "<< >>", "<< >>");
        var field = form.RadioGroup("r");

        field.Select("b");

        Assert.Equal(CosName.Get("b"), field.Node.Widgets[1].Dict.Get(AS));
        Assert.Equal("b", field.SelectedValue);
        AssertChanged(form, new CosReference(5), new CosReference(6));
    }

    [Fact]
    public void PushButton_DirectWidgetWithDirectMk_MarksTheKidsArray()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /T (go) /FT /Btn /Ff 65536 /Kids 6 0 R >>",
            "[ << /Subtype /Widget /Rect [0 0 10 10] /MK << /BC [0] >> >> << /Subtype /Widget /Rect [20 0 30 10] >> ]");
        var field = form.PushButton("go");

        field.SetCaption("Hi");

        var widgets = Assert.IsType<CosArray>(form.Reader.Resolve(new CosReference(6)));
        var first = Assert.IsType<CosDictionary>(Assert.IsType<CosDictionary>(widgets.Items[0]).Get(MK));
        Assert.Equal("Hi", PdfText.Decode(BytesOf(first.Get(CA))));
        Assert.True(first.ContainsKey(CosName.Get("BC")));
        var second = Assert.IsType<CosDictionary>(Assert.IsType<CosDictionary>(widgets.Items[1]).Get(MK));
        Assert.Equal("Hi", PdfText.Decode(BytesOf(second.Get(CA))));
        AssertChanged(form, new CosReference(6));
    }

    [Fact]
    public void PushButton_MergedWidgetWithDirectMk_MarksTheField()
    {
        using var form = OpenRaw(
            "<< /Fields [5 0 R] >>",
            "<< /T (go) /FT /Btn /Ff 65536 /Subtype /Widget /Rect [0 0 10 10] /MK << /CA (Old) >> >>");
        var field = form.PushButton("go");

        field.SetCaption("New");

        Assert.Equal("New", field.Caption);
        AssertChanged(form, new CosReference(5));
    }
}
