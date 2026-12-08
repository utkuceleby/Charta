using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Where flattening draws (ISO 32000-2 §12.5.5). The appearance's /BBox is
/// transformed by its /Matrix, the bounding box of the result is fitted onto /Rect, and pdfium (through
/// <see cref="CheckForms"/>) must find the ink inside the rectangle and none beyond a 2 pt margin, whatever the page's
/// /Rotate and the widget's /MK /R.
/// </summary>
public class FlattenGeometryTests
{
    private const double Margin = 2;

    private static readonly double[] Rect = [200, 300, 340, 330];

    [PythonTheory]
    [InlineData(0, 0)]
    [InlineData(0, 90)]
    [InlineData(90, 0)]
    [InlineData(90, 90)]
    [InlineData(180, 0)]
    [InlineData(180, 90)]
    [InlineData(270, 0)]
    [InlineData(270, 90)]
    public void Flatten_RotatedPageAndWidget_InkInsideRectOnly(int pageRotate, int widgetRotate)
    {
        var b = new TestFormBuilder(rotate: pageRotate);
        b.AddTextField("name", Rect, da: "/Helv 0 Tf 0 g", rawExtra: $"/MK << /R {widgetRotate.ToString(CultureInfo.InvariantCulture)} /BC [0 0 0] >>");

        var (output, _) = FlattenTests.Save(b.Build(), f => f.Text("name").SetValue("WMWMWM"), new PdfFormSaveOptions { Flatten = FlattenScope.All });

        using (var saved = PdfForm.Open(output))
        {
            Assert.Empty(saved.Fields);
            Assert.Equal(1, FlattenTests.DoCount(FlattenTests.PageContent(saved, 0)));
        }

        var path = CheckForms.Keep($"flatten-rotate-{pageRotate.ToString(CultureInfo.InvariantCulture)}-mk{widgetRotate.ToString(CultureInfo.InvariantCulture)}.pdf", output);
        var (inside, outside) = CheckForms.Probe(path, 0, Rect, Margin);
        Assert.True(inside > 0, "no ink inside the widget's rectangle");
        Assert.Equal(0, outside);
    }

    [Fact]
    public void Flatten_ApWithMatrix_PlacementMatrixPerSpec()
    {
        // /BBox [10 20 110 50] turned by /Matrix [0 1 -1 0 0 0] covers x -50..-20, y 10..110 (30 by 100); /Rect is 60 by
        // 200 at (200, 300): scale 2 both ways, then (-50, 10) onto (200, 300).
        var output = FlattenMatrixForm();

        using var saved = PdfForm.Open(output);
        Assert.Contains("2 0 0 2 300 280 cm", FlattenTests.PageContent(saved, 0), StringComparison.Ordinal);
    }

    [PythonFact]
    public void Flatten_ApWithMatrix_PlacedPerSpecAlgorithm()
    {
        var path = CheckForms.Keep("flatten-matrix.pdf", FlattenMatrixForm());

        // The appearance fills its whole /BBox, so it covers the rectangle and nothing else.
        var (inside, outside) = CheckForms.Probe(path, 0, [200, 300, 260, 500], Margin);
        Assert.True(inside > 0.95, $"the rectangle is only {inside:P0} covered");
        Assert.Equal(0, outside);
    }

    [PythonFact]
    public void Flatten_IrsW9_AllFieldsFlattened_RendersAndHasNoFields()
    {
        var w9 = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", "Reading", "irs-fw9.pdf"));
        using var form = PdfForm.Open(w9);
        var filled = new List<(string Name, int Page, double[] Rect)>();
        var count = 0;
        foreach (var field in form.Fields)
        {
            switch (field)
            {
                case TextField text:
                    var value = $"W9 {(++count).ToString(CultureInfo.InvariantCulture)}";
                    text.SetValue(text.MaxLength is { } max ? value[..Math.Min(value.Length, max)] : value);
                    break;
                case CheckBoxField box:
                    box.Check();
                    break;
                default:
                    continue;
            }

            foreach (var widget in field.Node.Widgets)
            {
                filled.Add((field.FullName, PageIndex(form, widget), widget.Rect));
            }
        }

        Assert.True(count >= 10, "the W-9 has many text fields");
        var output = FlattenTests.SaveBytes(form, new PdfFormSaveOptions { Flatten = FlattenScope.All }, out var result);

        // The W-9 carries usage rights: flattening rewrites the file and reports that they were removed.
        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        Assert.Contains(result.Diagnostics, d => d.Code == FormDiagnosticCode.UsageRightsRemoved);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is FormDiagnosticCode.MissingGlyph or FormDiagnosticCode.ObjectSkipped);
        using (var saved = PdfForm.Open(output))
        {
            Assert.Empty(saved.Fields);
            Assert.Null(saved.Reader.Catalog.Get(CosNames.AcroForm));
        }

        var path = CheckForms.Keep("flatten-irs-fw9.pdf", output);
        Assert.Equal(0, CheckForms.Count(path));
        Assert.False(CheckForms.HasAcroForm(path));
        foreach (var (name, page, rect) in filled)
        {
            Assert.True(CheckForms.Ink(path, page, [rect[0] + 1, rect[1] + 1, rect[2] - 1, rect[3] - 1]) > 0, $"{name}: no ink in {string.Join(',', rect)}");
        }
    }

    /// <summary>A form whose one field's appearance has an offset /BBox and a 90-degree /Matrix, flattened.</summary>
    private static byte[] FlattenMatrixForm()
    {
        var b = new TestFormBuilder();
        b.AddTextField("turned", [200, 300, 260, 500]);
        var input = FlattenTests.Edit(b.Build(), reader =>
        {
            var widgetRef = (CosReference)((CosArray)reader.Resolve(reader.Pages[0].Dictionary.Get(CosNames.Annots)!)).Items[0];
            var appearance = new CosStream(Encoding.ASCII.GetBytes("0 g 10 20 100 30 re f"));
            appearance.Dictionary[CosNames.Type] = CosNames.XObject;
            appearance.Dictionary[CosNames.Subtype] = CosName.Get("Form");
            appearance.Dictionary[CosName.Get("BBox")] = CosArray.OfReals(10, 20, 110, 50);
            appearance.Dictionary[CosName.Get("Matrix")] = CosArray.OfReals(0, 1, -1, 0, 0, 0);
            ((CosDictionary)reader.Resolve(widgetRef))[FieldKeys.AP] = new CosDictionary { [FieldKeys.N] = reader.Add(appearance) };
            reader.MarkChanged(widgetRef);
        });

        var output = FlattenTests.Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All }).Output;
        using var saved = PdfForm.Open(output);
        Assert.Empty(saved.Fields);
        return output;
    }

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
