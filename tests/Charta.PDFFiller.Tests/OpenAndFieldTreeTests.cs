using System.Text;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>Opening a form, walking the field tree (ISO 32000-2 §12.7.4) and looking fields up by name.</summary>
public class OpenAndFieldTreeTests
{
    private static readonly double[] Box = [50, 700, 250, 720];

    private static PdfForm Open(TestFormBuilder builder, PdfFormOpenOptions? options = null) =>
        PdfForm.Open(builder.Build(), options);

    private static byte[] Fixture(string relative) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", relative));

    [Fact]
    public void Fields_ListTerminalFieldsWithFullNames()
    {
        var b = new TestFormBuilder();
        var a = b.AddNode("a");
        var ab = b.AddNode("b", parent: a);
        b.AddTextField("c", Box, parent: ab);
        b.AddTextField("two", Box, moreRects: [[50, 600, 250, 620]]);
        b.AddRadioGroup("choice", [("x", [10, 40, 24, 54]), ("y", [30, 40, 44, 54])]);
        b.AddCheckBox("tick", [10, 10, 24, 24]);

        using var form = Open(b);

        Assert.Equal(["a.b.c", "two", "choice", "tick"], form.Fields.Select(f => f.FullName).ToArray());
        Assert.Equal(["c", "two", "choice", "tick"], form.Fields.Select(f => f.PartialName).ToArray());

        // Kids without /T are widgets of their parent; a merged field/widget dictionary is both.
        Assert.Equal([1, 2, 2, 1], form.Fields.Select(f => f.WidgetCount).ToArray());
        Assert.Same(form.Fields[0], form.Text("a.b.c"));
        Assert.Empty(form.Diagnostics);
    }

    [Fact]
    public void NamelessIntermediateNode_IsSkippedInFullName()
    {
        var b = new TestFormBuilder();
        var p = b.AddNode("p");
        var nameless = b.AddRawField(null, string.Empty, parent: p);
        b.AddTextField("x", Box, parent: nameless);

        using var form = Open(b);

        var field = Assert.Single(form.Fields);
        Assert.Equal("p.x", field.FullName);
    }

    [Fact]
    public void PartialNameWithDot_IsNotSplit()
    {
        var b = new TestFormBuilder();
        var form1 = b.AddNode("form1");
        b.AddTextField("a.b", Box, parent: form1);

        using var form = Open(b);

        var field = Assert.Single(form.Fields);
        Assert.Equal("form1.a.b", field.FullName);
        Assert.Equal("a.b", field.PartialName);
        Assert.True(form.TryGetField("form1.a.b", out _));

        // The dots never create a hierarchy level.
        Assert.False(form.TryGetField("form1.a", out _));
        Assert.False(form.TryGetField("form1", out _));
    }

    [Fact]
    public void Utf16PartialName_Decodes()
    {
        var b = new TestFormBuilder();
        var p = b.AddNode("p");
        b.AddRawField(null, "/FT /Tx /T <FEFF00C70061>", Box, parent: p);
        b.AddTextField("Ağrı", Box);

        using var form = Open(b);

        Assert.Equal(["p.Ça", "Ağrı"], form.Fields.Select(f => f.FullName).ToArray());
        Assert.Equal("Ça", form.Fields[0].PartialName);
        Assert.IsType<TextField>(form.Text("Ağrı"));
    }

    [Fact]
    public void Utf8BomName_Decodes()
    {
        // PDF 2.0 allows a UTF-8 text string with the EF BB BF marker (§7.9.2.2).
        var b = new TestFormBuilder();
        var p = b.AddNode("p");
        b.AddRawField(null, "/FT /Tx /T <EFBBBFC387>", Box, parent: p);

        using var form = Open(b);

        Assert.Equal("p.Ç", Assert.Single(form.Fields).FullName);
    }

    [Fact]
    public void InheritedFlagsAndDa_Apply()
    {
        var b = new TestFormBuilder { DefaultAppearance = "/Helv 0 Tf 0 g" }
            .WithAcroFormEntry("/Q 1");
        var g = b.AddNode("g", ft: "Tx", ff: TestFormBuilder.Flags.ReadOnly | TestFormBuilder.Flags.Required | TestFormBuilder.Flags.NoExport, value: "inherited", da: "/Helv 9 Tf 0 g");
        b.AddRawField("c", "/Q 2", Box, parent: g);
        b.AddRawField("d", string.Empty, Box, parent: g);
        b.AddTextField("free", Box);

        using var form = Open(b);

        var c = form.Fields[0];
        Assert.Equal(FormFieldKind.Text, c.Kind);
        Assert.True(c.IsReadOnly);
        Assert.True(c.IsRequired);
        Assert.True(c.IsNoExport);
        Assert.Equal("inherited", c.Value);
        Assert.Equal("/Helv 9 Tf 0 g", c.Node.DA);
        Assert.Equal(2, c.Node.Q);
        Assert.Equal(1, form.Fields[1].Node.Q);
        Assert.Equal(TestFormBuilder.Flags.ReadOnly | TestFormBuilder.Flags.Required | TestFormBuilder.Flags.NoExport, form.Fields[1].Node.Flags);

        // Neither the field nor an ancestor has /DA or /Q: the AcroForm values apply.
        var free = form.Fields[2];
        Assert.False(free.IsReadOnly);
        Assert.Equal("/Helv 0 Tf 0 g", free.Node.DA);
        Assert.Equal(1, free.Node.Q);
        Assert.Null(free.Value);
    }

    [Fact]
    public void NoDaAnywhere_GivesNullDaAndLeftQuadding()
    {
        var b = new TestFormBuilder { DefaultAppearance = null };
        b.AddTextField("t", Box);

        using var form = Open(b);

        Assert.Null(form.Fields[0].Node.DA);
        Assert.Equal(0, form.Fields[0].Node.Q);
    }

    public static TheoryData<string, FormFieldKind, Type> KindCases() => new()
    {
        { "/FT /Tx", FormFieldKind.Text, typeof(TextField) },
        { "/FT /Btn", FormFieldKind.CheckBox, typeof(CheckBoxField) },
        { "/FT /Btn /Ff 32768", FormFieldKind.RadioGroup, typeof(RadioGroupField) },
        { "/FT /Btn /Ff 65536", FormFieldKind.PushButton, typeof(PushButtonField) },
        { "/FT /Btn /Ff 98304", FormFieldKind.PushButton, typeof(PushButtonField) },
        { "/FT /Ch /Ff 131072", FormFieldKind.ComboBox, typeof(ChoiceField) },
        { "/FT /Ch", FormFieldKind.ListBox, typeof(ChoiceField) },
        { "/FT /Sig", FormFieldKind.Signature, typeof(SignatureField) },
    };

    [Theory]
    [MemberData(nameof(KindCases))]
    public void Kinds_MapFromFtAndFf(string entries, FormFieldKind kind, Type type)
    {
        var b = new TestFormBuilder();
        b.AddRawField("f", entries, Box);

        using var form = Open(b);

        var field = Assert.Single(form.Fields);
        Assert.Equal(kind, field.Kind);
        Assert.IsType(type, field);
    }

    [Fact]
    public void Kinds_AreInheritedFromTheParent()
    {
        var b = new TestFormBuilder();
        var g = b.AddNode("g", ft: "Ch", ff: TestFormBuilder.Flags.Combo);
        b.AddRawField("k", string.Empty, Box, parent: g);

        using var form = Open(b);

        Assert.Equal(FormFieldKind.ComboBox, Assert.Single(form.Fields).Kind);
    }

    [Theory]
    [InlineData("/FT /Foo")]
    [InlineData("/Ff 0")]
    public void UnknownOrMissingFieldType_IsSkippedWithDiagnostic(string entries)
    {
        var b = new TestFormBuilder();
        b.AddRawField("weird", entries, Box);
        b.AddTextField("fine", Box);

        using var form = Open(b);

        Assert.Equal("fine", Assert.Single(form.Fields).FullName);
        var diagnostic = Assert.Single(form.Diagnostics);
        Assert.Equal(FormDiagnosticCode.ObjectSkipped, diagnostic.Code);
        Assert.Equal("weird", diagnostic.FieldName);
    }

    [Fact]
    public void CyclicKids_Skipped()
    {
        // One page: object 3 is the page, 4 the AcroForm, the nodes start at 5 in the order they are added.
        var b = new TestFormBuilder();
        b.AddRawField("a", "/FT /Tx");                                      // 5
        b.AddRawField("b", "/FT /Tx /Kids [5 0 R]", parent: "a");           // 6: kid of a, and a is its kid
        b.AddRawField("self", "/FT /Tx /Kids [7 0 R]");                     // 7: its own kid
        b.AddTextField("ok", Box);                                          // 8

        using var form = Open(b);

        Assert.Equal("ok", Assert.Single(form.Fields).FullName);
        Assert.Contains(form.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped);
        Assert.Equal(FormDiagnosticSeverity.Warning, form.Diagnostics[0].Severity);
    }

    [Fact]
    public void IrsW9_Opens_ListsAllFields()
    {
        using var form = PdfForm.Open(Fixture(Path.Combine("Reading", "irs-fw9.pdf")));

        // 23 terminal fields, counted independently with pypdf 6.14.2: walk /AcroForm /Fields, a field is terminal when
        // none of its /Kids carries /T or /Kids (pypdf's own get_fields() reports 27, because it also counts the 4
        // non-terminal nodes topmostSubform, Page1, Boxes3a-b_ReadOrder and Address_ReadOrder).
        Assert.Equal(23, form.Fields.Count);
        Assert.Equal(15, form.Fields.Count(f => f.Kind == FormFieldKind.Text));
        Assert.Equal(8, form.Fields.Count(f => f.Kind == FormFieldKind.CheckBox));
        Assert.Equal("topmostSubform[0].Page1[0].f1_01[0]", form.Fields[0].FullName);
        Assert.Equal("f1_01[0]", form.Fields[0].PartialName);
        Assert.All(form.Fields, f => Assert.True(f.WidgetCount >= 1));
        Assert.True(form.IsXfaForm);
        Assert.False(form.IsEncrypted);
        Assert.False(form.IsSigned);
        Assert.DoesNotContain(form.Diagnostics, d => d.Code == FormDiagnosticCode.XfaOnlyFormUnsupported);
        Assert.IsType<CheckBoxField>(form.CheckBox("topmostSubform[0].Page1[0].Boxes3a-b_ReadOrder[0].c1_1[0]"));
    }

    [Fact]
    public void Widgets_CarryPageAndNormalisedRect()
    {
        var b = new TestFormBuilder();
        var second = b.AddPage(300, 400);
        b.AddTextField("one", [250, 720, 50, 700]);
        b.AddTextField("two", [10, 20, 110, 20], page: second);

        using var form = Open(b);

        var one = Assert.Single(form.Fields[0].Node.Widgets);
        Assert.Equal([50.0, 700.0, 250.0, 720.0], one.Rect);
        Assert.Equal(form.Reader.Pages[0].Reference, one.Page!.Reference);
        Assert.NotNull(one.Ref);

        var two = Assert.Single(form.Fields[1].Node.Widgets);
        Assert.Equal([10.0, 20.0, 110.0, 20.0], two.Rect);
        Assert.Equal(form.Reader.Pages[1].Reference, two.Page!.Reference);
    }

    [Fact]
    public void ReadOnlyMembers_ReadTheDocument()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, value: "Dağı", maxLen: 20, tooltip: "Your name", flags: TestFormBuilder.Flags.Multiline | TestFormBuilder.Flags.Password | TestFormBuilder.Flags.Comb);
        b.AddCheckBox("on", [10, 10, 24, 24], onState: "Ja", isChecked: true);
        b.AddCheckBox("off", [10, 40, 24, 54], onState: "1");
        b.AddRadioGroup("r", [("a", [10, 70, 24, 84]), ("b", [30, 70, 44, 84])], selected: "b");
        b.AddRadioGroup("indexed", [("0", [10, 100, 24, 114]), ("1", [30, 100, 44, 114])], selected: "1", opt: ["left", "right"]);
        b.AddChoice("combo", Box, [("x", "Ex"), ("y", "Why")], combo: true, selected: ["y"], flags: TestFormBuilder.Flags.Edit);
        b.AddChoice("list", Box, ["p", "q", "r"], selected: ["q", "r"], flags: TestFormBuilder.Flags.MultiSelect);
        b.AddPushButton("go", Box, caption: "Go");
        b.AddSignatureField("sig", Box);
        b.AddSignatureField("signed", Box, signed: true);

        using var form = Open(b);

        var name = form.Text("name");
        Assert.Equal("Dağı", name.Value);
        Assert.Equal(20, name.MaxLength);
        Assert.True(name.IsMultiline);
        Assert.True(name.IsPassword);
        Assert.True(name.IsComb);
        Assert.Equal("Your name", name.ToolTip);

        var on = form.CheckBox("on");
        Assert.True(on.IsChecked);
        Assert.Equal("Ja", on.Value);
        Assert.Equal(["Ja"], on.OnStates.ToArray());
        var off = form.CheckBox("off");
        Assert.False(off.IsChecked);
        Assert.Equal("Off", off.Value);
        Assert.Equal(["1"], off.OnStates.ToArray());

        var r = form.RadioGroup("r");
        Assert.Equal(["a", "b"], r.Options.ToArray());
        Assert.Equal("b", r.SelectedValue);
        Assert.Equal("b", r.Value);
        var indexed = form.RadioGroup("indexed");
        Assert.Equal(["left", "right"], indexed.Options.ToArray());
        Assert.Equal("right", indexed.SelectedValue);

        var combo = form.Choice("combo");
        Assert.Equal(FormFieldKind.ComboBox, combo.Kind);
        Assert.Equal([new ChoiceOption("x", "Ex"), new ChoiceOption("y", "Why")], combo.Options.ToArray());
        Assert.Equal(["y"], combo.SelectedValues.ToArray());
        Assert.Equal("y", combo.Value);
        Assert.True(combo.IsEditable);
        Assert.False(combo.IsMultiSelect);
        var list = form.Choice("list");
        Assert.Equal(FormFieldKind.ListBox, list.Kind);
        Assert.Equal([new ChoiceOption("p", "p"), new ChoiceOption("q", "q"), new ChoiceOption("r", "r")], list.Options.ToArray());
        Assert.Equal(["q", "r"], list.SelectedValues.ToArray());
        Assert.Equal("q", list.Value);
        Assert.True(list.IsMultiSelect);

        Assert.Equal("Go", form.PushButton("go").Caption);
        Assert.False(form.Signature("sig").IsSigned);
        Assert.True(form.Signature("signed").IsSigned);
        Assert.True(form.IsSigned);
    }

    [Fact]
    public void UnsignedForm_IsNotSigned()
    {
        var b = new TestFormBuilder();
        b.AddSignatureField("sig", Box);

        using var form = Open(b);

        Assert.False(form.IsSigned);
    }

    [Fact]
    public void UnknownName_Throws_WithSuggestions()
    {
        var b = new TestFormBuilder();
        b.AddTextField("FirstName", Box);
        b.AddTextField("LastName", Box);
        b.AddTextField("Unrelated", Box);
        for (var i = 1; i <= 15; i++)
        {
            b.AddTextField($"Item{i:00}", Box);
        }

        using var form = Open(b);

        var error = Assert.Throws<KeyNotFoundException>(() => form.Text("firstname"));
        Assert.Contains("'firstname'", error.Message);
        Assert.Contains("FirstName", error.Message);
        Assert.DoesNotContain("Unrelated", error.Message);

        // At most 10 close names, in a deterministic order (closest first, then ordinal).
        var many = Assert.Throws<KeyNotFoundException>(() => form.CheckBox("Item"));
        Assert.Contains("Item01", many.Message);
        Assert.Contains("Item10", many.Message);
        Assert.DoesNotContain("Item11", many.Message);
        Assert.Equal(many.Message, Assert.Throws<KeyNotFoundException>(() => form.CheckBox("Item")).Message);

        Assert.False(form.TryGetField("nope", out var missing));
        Assert.Null(missing);
        Assert.Throws<KeyNotFoundException>(() => form.RadioGroup("x"));
        Assert.Throws<KeyNotFoundException>(() => form.Choice("x"));
        Assert.Throws<KeyNotFoundException>(() => form.PushButton("x"));
        Assert.Throws<KeyNotFoundException>(() => form.Signature("x"));
        Assert.Throws<ArgumentNullException>(() => form.Text(null!));
    }

    [Fact]
    public void WrongKind_Throws()
    {
        var b = new TestFormBuilder();
        b.AddTextField("t", Box);
        b.AddChoice("combo", Box, ["a"], combo: true);

        using var form = Open(b);

        var error = Assert.Throws<InvalidOperationException>(() => form.CheckBox("t"));
        Assert.Contains("'t'", error.Message);
        Assert.Contains("Text", error.Message);
        Assert.Contains("CheckBox", error.Message);
        Assert.Throws<InvalidOperationException>(() => form.RadioGroup("t"));
        Assert.Throws<InvalidOperationException>(() => form.PushButton("combo"));
        Assert.Throws<InvalidOperationException>(() => form.Text("combo"));
        Assert.True(form.TryGetField("t", out var field));
        Assert.IsType<TextField>(field);
        Assert.IsType<ChoiceField>(form.Choice("combo"));
    }

    [Fact]
    public void UserPasswordWithoutFillPermission_Throws()
    {
        var b = new TestFormBuilder().WithEncryptionFrom(Fixture("enc-rc4-128-nofill.pdf"), "user");
        b.AddTextField("t", Box);
        var bytes = b.Build();

        var error = Assert.Throws<PdfFormPasswordException>(() => PdfForm.Open(bytes, new PdfFormOpenOptions { Password = "user" }));
        Assert.Equal("owner password required to fill this form", error.Message);
    }

    [Theory]
    [InlineData("enc-rc4-128-annots.pdf")]
    [InlineData("enc-rc4-128-fillin.pdf")]
    public void UserPasswordWithBit6OrBit9_Opens(string fixture)
    {
        var b = new TestFormBuilder().WithEncryptionFrom(Fixture(fixture), "user");
        b.AddTextField("Ağrı", Box, value: "Dağı");

        using var form = PdfForm.Open(b.Build(), new PdfFormOpenOptions { Password = "user" });

        Assert.True(form.IsEncrypted);
        Assert.Equal("Dağı", form.Text("Ağrı").Value);
    }

    [Fact]
    public void OwnerPassword_OpensWithoutFillPermission()
    {
        var b = new TestFormBuilder().WithEncryptionFrom(Fixture("enc-rc4-128-nofill.pdf"), "owner");
        b.AddTextField("t", Box);

        using var form = PdfForm.Open(b.Build(), new PdfFormOpenOptions { Password = "owner" });

        Assert.True(form.IsEncrypted);
        Assert.Single(form.Fields);
    }

    [Fact]
    public void WrongPassword_ThrowsPasswordException()
    {
        var b = new TestFormBuilder().WithEncryptionFrom(Fixture("enc-rc4-128-fillin.pdf"), "user");
        b.AddTextField("t", Box);
        var bytes = b.Build();

        var error = Assert.Throws<PdfFormPasswordException>(() => PdfForm.Open(bytes, new PdfFormOpenOptions { Password = "wrong" }));
        Assert.NotNull(error.InnerException);
        Assert.Throws<PdfFormPasswordException>(() => PdfForm.Open(bytes));
    }

    [Fact]
    public void Garbage_ThrowsPdfFormException_WithInner()
    {
        var error = Assert.Throws<PdfFormException>(() => PdfForm.Open(Encoding.ASCII.GetBytes("this is not a pdf file at all")));
        Assert.NotNull(error.InnerException);
        Assert.IsNotType<PdfFormPasswordException>(error);
    }

    [Fact]
    public void RepairedFile_GivesFileRepairedWarning()
    {
        var bytes = new TestFormBuilder().Build();
        var text = Encoding.Latin1.GetString(bytes);
        var at = text.LastIndexOf("startxref\n", StringComparison.Ordinal) + "startxref\n".Length;
        var broken = Encoding.Latin1.GetBytes(text[..at] + "7" + text[text.IndexOf('\n', at)..]);

        using var form = PdfForm.Open(broken);

        var diagnostic = Assert.Single(form.Diagnostics, d => d.Code == FormDiagnosticCode.FileRepaired);
        Assert.Equal(FormDiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Null(diagnostic.FieldName);
    }

    [Fact]
    public void DocumentWithoutAcroForm_HasNoFields()
    {
        using var form = Open(new TestFormBuilder { IncludeAcroForm = false });

        Assert.Empty(form.Fields);
        Assert.False(form.IsXfaForm);
        Assert.Empty(form.Diagnostics);
    }

    [Fact]
    public void XfaOnly_HasNoFields_AndDiagnostic()
    {
        // /NeedsRendering true: the AcroForm fields (if any) are placeholders of a dynamic XFA form.
        var rendering = new TestFormBuilder().WithAcroFormEntry("/XFA [(template) (<xdp/>)]").WithCatalogEntry("/NeedsRendering true");
        rendering.AddTextField("placeholder", Box);
        using var withRendering = Open(rendering);
        Assert.Empty(withRendering.Fields);
        Assert.True(withRendering.IsXfaForm);
        var diagnostic = Assert.Single(withRendering.Diagnostics);
        Assert.Equal(FormDiagnosticCode.XfaOnlyFormUnsupported, diagnostic.Code);
        Assert.Equal(FormDiagnosticSeverity.Error, diagnostic.Severity);

        // No fields at all and an /XFA entry.
        using var noFields = Open(new TestFormBuilder().WithAcroFormEntry("/XFA [(template) (<xdp/>)]"));
        Assert.Empty(noFields.Fields);
        Assert.Equal(FormDiagnosticCode.XfaOnlyFormUnsupported, Assert.Single(noFields.Diagnostics).Code);

        // Strict mode throws on the Error diagnostic.
        Assert.Throws<PdfFormException>(() => PdfForm.Open(rendering.Build(), new PdfFormOpenOptions { Strict = true }));
    }

    [Fact]
    public void XfaWithAcroFormFields_ListsTheFields()
    {
        var b = new TestFormBuilder().WithAcroFormEntry("/XFA [(template) (<xdp/>)]");
        b.AddTextField("t", Box);

        using var form = Open(b);

        Assert.True(form.IsXfaForm);
        Assert.Single(form.Fields);
        Assert.Empty(form.Diagnostics);
    }

    [Fact]
    public void OpenOverloads_AgreeWithEachOther()
    {
        var b = new TestFormBuilder();
        b.AddTextField("t", Box);
        var bytes = b.Build();
        var path = Path.Combine(Path.GetTempPath(), $"charta-open-{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, bytes);
        try
        {
            using var fromPath = PdfForm.Open(path);
            using var stream = new MemoryStream(bytes);
            using var fromStream = PdfForm.Open(stream);
            using var fromBytes = PdfForm.Open(bytes);

            Assert.True(stream.CanRead, "the caller's stream stays open");
            Assert.Equal("t", Assert.Single(fromPath.Fields).FullName);
            Assert.Equal("t", Assert.Single(fromStream.Fields).FullName);
            Assert.Equal("t", Assert.Single(fromBytes.Fields).FullName);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
