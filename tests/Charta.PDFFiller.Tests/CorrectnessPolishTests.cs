using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Corner cases found while hardening the 1.0 release: each test pins one behaviour of the field readers, the value
/// writer, the change marker or the diagnostics cap.
/// </summary>
public class CorrectnessPolishTests
{
    private static readonly double[] Box = [50, 700, 250, 720];
    private static readonly CosName I = CosName.Get("I");
    private static readonly CosName RV = CosName.Get("RV");

    // ---- /I stays aligned with /Opt ---------------------------------------------------------------------------------

    [Fact]
    public void Choice_MalformedOptEntry_IsSkippedForDisplayButKeepsTheIndexNumbering()
    {
        // /Opt entry 1 is an integer: it has no text, so Options skips it, but /I counts it (§12.7.5.4: indices into /Opt).
        var b = new TestFormBuilder();
        b.AddRawField("l", "/FT /Ch /Ff 2097152 /Opt [(a) 5 (b) (c)]", Box);
        using var form = PdfForm.Open(b.Build());
        var field = form.Choice("l");

        Assert.Equal(["a", "b", "c"], field.Options.Select(o => o.ExportValue).ToArray());
        field.Select("c", "a");

        var dict = (CosDictionary)form.Reader.Resolve(field.Node.Ref!);
        var indices = Assert.IsType<CosArray>(dict.Get(I));
        Assert.Equal([0L, 3L], indices.Items.Select(item => ((CosInteger)item).Value).ToArray());
        Assert.Equal(["a", "c"], field.SelectedValues.ToArray());
    }

    [Fact]
    public void List_IndicesAndTopIndex_UseTheRawOptNumbering_InTheAppearance()
    {
        // /I [3] means the fourth /Opt entry, "c", and /TI 2 the third, "b", although the malformed second entry is not
        // shown: the list starts at "b" and highlights its second row, "c".
        var b = new TestFormBuilder();
        b.AddRawField("l", "/FT /Ch /Ff 2097152 /DA (/Helv 10 Tf 0 g) /Opt [(a) 5 (b) (c) (d)] /I [3] /TI 2", [0, 0, 100, 60]);
        var input = b.Build();
        using (var form = PdfForm.Open(input))
        {
            var options = ChoiceField.ReadOptions(form, form.Choice("l").Node, null, out var rawIndices);

            Assert.Equal(["a", "b", "c", "d"], options.Select(o => o.ExportValue).ToArray());
            Assert.Equal([0, 2, 3, 4], rawIndices.ToArray());
        }

        // The widget has no appearance, so flattening draws one from /I and /TI (the field has no /V).
        var (output, _) = FlattenTests.Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        using var saved = PdfForm.Open(output);
        var drawn = FlattenTests.DrawnXObject(saved, 0, FlattenTests.PageContent(saved, 0));
        var content = Encoding.Latin1.GetString(saved.Reader.DecodeStream(drawn));
        const string highlight = "0.600006 0.756866 0.854904 rg";

        // Rows are 11.5 pt (10 x 1.15) from the top of the 60 pt box: the second row's bottom is 60 - 2 x 11.5 = 37.
        Assert.Equal(1, Regex.Count(content, Regex.Escape(highlight)));
        Assert.Contains(highlight + "\n0 37 100 11.5 re\nf", content, StringComparison.Ordinal);
        Assert.Contains("(b) Tj", content, StringComparison.Ordinal);
        Assert.Contains("(c) Tj", content, StringComparison.Ordinal);
        Assert.DoesNotContain("(a)", content, StringComparison.Ordinal);
    }

    // ---- Empty or odd /V on a check box -----------------------------------------------------------------------------

    [Theory]
    [InlineData("()")]
    [InlineData("( )")]
    [InlineData("(Ye s)")]
    [InlineData("/")]
    public void CheckBox_ValueThatIsNoStateName_ReadsAsUnchecked(string rawValue)
    {
        var b = new TestFormBuilder();
        b.AddRawField("cb", "/FT /Btn /V " + rawValue + " /AS /Off", Box);
        using var form = PdfForm.Open(b.Build());

        Assert.False(form.CheckBox("cb").IsChecked);
        Assert.Equal("Off", form.CheckBox("cb").Value);
    }

    [Fact]
    public void CheckBox_StringValueThatIsAStateName_StillReadsAsChecked()
    {
        var b = new TestFormBuilder();
        b.AddRawField("cb", "/FT /Btn /V (Yes) /AS /Yes", Box);
        using var form = PdfForm.Open(b.Build());

        Assert.True(form.CheckBox("cb").IsChecked);
    }

    [Fact]
    public void RadioGroup_EmptyStringValue_HasNoSelection()
    {
        var b = new TestFormBuilder();
        b.AddRawField("rg", "/FT /Btn /Ff 32768 /V ()", Box);
        using var form = PdfForm.Open(b.Build());

        Assert.Null(form.RadioGroup("rg").SelectedValue);
    }

    // ---- Inherited /RV ----------------------------------------------------------------------------------------------

    [Fact]
    public void SetValue_RemovesAnInheritedRichTextValueFromTheAncestor_ThroughTheChangeMarker()
    {
        var b = new TestFormBuilder();
        var group = b.AddNode("g", ft: "Tx", rawExtra: "/RV (<body>old</body>)");
        b.AddRawField("t", string.Empty, Box, parent: group);
        using var form = PdfForm.Open(b.Build());
        var field = form.Text("g.t");
        var ancestor = field.Node.Parent!;
        Assert.True(ancestor.Dict.ContainsKey(RV));

        field.SetValue("plain");

        Assert.False(ancestor.Dict.ContainsKey(RV));
        Assert.Contains(ancestor.Ref!, form.Reader.ChangedObjects);
        Assert.Contains(form.PendingDiagnostics, d => d.Code == FormDiagnosticCode.RichTextRemoved && d.FieldName == "g.t");

        // The removal survives a save: the reopened ancestor has no /RV.
        using var output = new MemoryStream();
        form.Save(output);
        using var saved = PdfForm.Open(output.ToArray());
        Assert.False(saved.Text("g.t").Node.Parent!.Dict.ContainsKey(RV));
    }

    // ---- Lone surrogates --------------------------------------------------------------------------------------------

    [Fact]
    public void SetValue_LoneSurrogate_ThrowsArgumentException_AndChangesNothing()
    {
        // Not a Theory: a lone surrogate does not survive a test runner's argument serialization.
        var b = new TestFormBuilder();
        b.AddTextField("t", Box);
        using var form = PdfForm.Open(b.Build());

        foreach (var value in new[] { "\uD800", "abc\uDC00", "\uD83Dx", "\uDC00\uD800" })
        {
            Assert.Throws<ArgumentException>(() => form.Text("t").SetValue(value));
            Assert.Throws<ArgumentException>(() => form.Text("t").SetValue(value, style => style.FontSize(9)));
        }

        Assert.Empty(form.DirtyFields);
        Assert.Empty(form.Reader.ChangedObjects);
    }

    [Fact]
    public void SetValue_ValidSurrogatePair_IsAccepted()
    {
        var b = new TestFormBuilder();
        b.AddTextField("t", Box);
        using var form = PdfForm.Open(b.Build());

        form.Text("t").SetValue("a\U0001F600b");

        Assert.Equal("a\U0001F600b", form.Text("t").Value);
    }

    [Fact]
    public void Select_LoneSurrogate_ThrowsArgumentException()
    {
        var b = new TestFormBuilder();
        b.AddChoice("free", Box, ["a", "b"], combo: true, flags: TestFormBuilder.Flags.Edit);
        using var form = PdfForm.Open(b.Build());

        Assert.Throws<ArgumentException>(() => form.Choice("free").Select("\uD800"));
        Assert.Empty(form.DirtyFields);
    }

    [Fact]
    public void SetCaption_LoneSurrogate_ThrowsArgumentException()
    {
        var b = new TestFormBuilder();
        b.AddPushButton("go", Box, caption: "Go");
        using var form = PdfForm.Open(b.Build());

        Assert.Throws<ArgumentException>(() => form.PushButton("go").SetCaption("Go\uDBFF"));
        Assert.Empty(form.DirtyFields);
        Assert.Equal("Go", form.PushButton("go").Caption);
    }

    // ---- A direct /Root with a direct /AcroForm ---------------------------------------------------------------------

    private static TestFormBuilder DirectCatalogForm(bool signed = false)
    {
        // No /DR: the appearance pass has to create it, which is an edit of the direct /AcroForm.
        var b = new TestFormBuilder { DirectRoot = true, DirectAcroForm = true, IncludeDefaultResources = false };
        b.AddTextField("t", Box, da: "/Helv 12 Tf 0 g");
        if (signed)
        {
            b.AddSignatureField("sig", [50, 600, 250, 640], signed: true);
        }

        return b;
    }

    [Fact]
    public void DirectCatalog_FullRewrite_FillsWithoutAMark()
    {
        using var form = PdfForm.Open(DirectCatalogForm().Build());
        form.Text("t").SetValue("hello");

        using var output = new MemoryStream();
        var result = form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        using var saved = PdfForm.Open(output.ToArray());
        Assert.Equal("hello", saved.Text("t").Value);
    }

    [Fact]
    public void DirectCatalog_Auto_UnprotectedForm_IsAFullRewrite()
    {
        using var form = PdfForm.Open(DirectCatalogForm().Build());
        form.Text("t").SetValue("hello");

        using var output = new MemoryStream();
        var result = form.Save(output);

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.IncrementalNotPossible);
    }

    [Fact]
    public void DirectCatalog_Auto_ProtectedForm_FallsBackToFullRewrite_WithIncrementalNotPossible()
    {
        using var form = PdfForm.Open(DirectCatalogForm(signed: true).Build());
        form.Text("t").SetValue("hello");

        using var output = new MemoryStream();
        var result = form.Save(output);

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        var note = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.IncrementalNotPossible);
        Assert.Equal(FormDiagnosticSeverity.Warning, note.Severity);
        Assert.Contains("direct", note.Message, StringComparison.Ordinal);
        Assert.Contains(result.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated);
        using var saved = PdfForm.Open(output.ToArray());
        Assert.Equal("hello", saved.Text("t").Value);
    }

    [Fact]
    public void DirectCatalog_ExplicitIncremental_ThrowsInvalidOperation_BeforeAnythingIsWritten()
    {
        using var form = PdfForm.Open(DirectCatalogForm().Build());
        form.Text("t").SetValue("hello");

        using var output = new MemoryStream();
        var e = Assert.Throws<InvalidOperationException>(() => form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.Incremental }));

        Assert.Contains("direct", e.Message, StringComparison.Ordinal);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void DirectCatalog_ExplicitIncrementalWithFlatten_IsStillTheArgumentError()
    {
        using var form = PdfForm.Open(DirectCatalogForm().Build());

        Assert.Throws<ArgumentException>(() => form.Save(
            new MemoryStream(),
            new PdfFormSaveOptions { Mode = SaveMode.Incremental, Flatten = FlattenScope.All }));
    }

    [Fact]
    public void ChangeMarker_NoCatalogObject_IsANoOpAndNeverThrows()
    {
        using var form = PdfForm.Open(DirectCatalogForm().Build());
        var marker = new ChangeMarker(form.Reader, form.Tree);

        marker.MarkAcroForm();
        marker.MarkField(form.Text("t").Node, null);

        Assert.DoesNotContain(form.Reader.ChangedObjects, r => r.ObjectNumber == 1);
    }

    // ---- The diagnostics cap ----------------------------------------------------------------------------------------

    [Fact]
    public void Open_MoreThanAThousandDiagnostics_AreCappedWithOneSummary()
    {
        // 1200 fields with five-character names; every name is then rewritten to the same text (same length, so the
        // cross-reference offsets still hold).
        var b = new TestFormBuilder();
        for (var n = 0; n < 1200; n++)
        {
            b.AddTextField(n.ToString("D5", CultureInfo.InvariantCulture), [10, 10, 60, 30]);
        }

        var text = Encoding.Latin1.GetString(b.Build());
        text = Regex.Replace(text, @"/T <[0-9A-F]{10}>", "/T <5341414D45>");
        using var form = PdfForm.Open(Encoding.Latin1.GetBytes(text));

        // 1199 fields repeat the first one's name: 1000 are kept, 199 are summarised.
        Assert.Equal(1001, form.Diagnostics.Count);
        var summary = form.Diagnostics[^1];
        Assert.Equal(FormDiagnosticCode.ObjectSkipped, summary.Code);
        Assert.Equal(FormDiagnosticSeverity.Warning, summary.Severity);
        Assert.Equal("199 further diagnostics suppressed", summary.Message);
        Assert.Null(summary.FieldName);
        Assert.Equal(1200, form.Fields.Count);
    }

    [Fact]
    public void Save_MoreThanAThousandDiagnostics_AreCappedWithOneSummary()
    {
        var b = new TestFormBuilder();
        for (var n = 0; n < 1100; n++)
        {
            b.AddTextField("f" + n.ToString(CultureInfo.InvariantCulture), [10, 10, 60, 30], maxLen: 1);
        }

        using var form = PdfForm.Open(b.Build());
        foreach (var field in form.Fields.OfType<TextField>())
        {
            field.SetValue("ab");
        }

        var result = form.Save(new MemoryStream());

        Assert.Equal(1001, result.Diagnostics.Count);
        var summary = result.Diagnostics[^1];
        Assert.Equal(FormDiagnosticCode.ObjectSkipped, summary.Code);
        Assert.Equal(FormDiagnosticSeverity.Warning, summary.Severity);
        Assert.Equal("100 further diagnostics suppressed", summary.Message);
    }

    [Fact]
    public void Cap_UnderTheLimit_ReturnsTheListUnchanged()
    {
        var list = Enumerable.Range(0, 1000).Select(n => Warning(n)).ToList();

        var capped = DiagnosticCap.Apply(list);

        Assert.Equal(list, capped);
    }

    [Fact]
    public void Cap_KeepsEveryErrorInOrder_AndDropsTheLatestWarnings()
    {
        var list = Enumerable.Range(0, 1500).Select(n => Warning(n)).ToList();
        var error = new FormDiagnostic(FormDiagnosticCode.SignatureInvalidated, "sig", "broken");
        list.Add(error);

        var capped = DiagnosticCap.Apply(list);

        Assert.Equal(1001, capped.Count);
        Assert.Contains(error, capped);
        Assert.Equal("501 further diagnostics suppressed", capped[^1].Message);

        // The kept diagnostics are in their original order.
        var kept = capped.Take(1000).ToList();
        Assert.Equal(kept.OrderBy(d => list.IndexOf(d)).ToList(), kept);
        Assert.Equal(error, kept[^1]);
    }

    private static FormDiagnostic Warning(int n) =>
        new(FormDiagnosticCode.ValueExceedsMaxLen, "f" + n.ToString(CultureInfo.InvariantCulture), "too long");

    // ---- Copying the save options ---------------------------------------------------------------------------------------

    [Fact]
    public void SaveOptions_WithMode_CopiesEveryPublicProperty()
    {
        // Every public property gets a value that is not its default; a new property of a type this test cannot fill
        // fails here, so it cannot be added without the copy being checked.
        var options = new PdfFormSaveOptions();
        foreach (var property in typeof(PdfFormSaveOptions).GetProperties())
        {
            property.SetValue(options, NonDefaultValue(property));
        }

        var copy = options.WithMode(SaveMode.FullRewrite);

        Assert.Equal(SaveMode.FullRewrite, copy.Mode);
        Assert.Equal(SaveMode.Incremental, options.Mode);
        foreach (var property in typeof(PdfFormSaveOptions).GetProperties().Where(p => p.Name != nameof(PdfFormSaveOptions.Mode)))
        {
            Assert.True(
                Equals(property.GetValue(options), property.GetValue(copy)),
                $"WithMode did not copy {property.Name}.");
        }
    }

    private static object NonDefaultValue(System.Reflection.PropertyInfo property)
    {
        var type = property.PropertyType;
        if (type == typeof(bool))
        {
            return true;
        }

        if (type == typeof(SaveMode))
        {
            return SaveMode.Incremental;
        }

        if (type == typeof(FlattenScope))
        {
            return FlattenScope.All;
        }

        if (type == typeof(IReadOnlyList<string>))
        {
            return new[] { "Noto Sans" };
        }

        throw new NotSupportedException($"Teach this test to fill {property.Name} ({type}).");
    }
}
