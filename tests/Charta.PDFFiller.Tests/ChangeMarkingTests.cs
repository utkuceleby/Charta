using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Every edit the save makes outside the field's value is recorded on the indirect object that holds the edited
/// dictionary (<c>PdfDocumentReader.ChangedObjects</c>), which an incremental save writes: /DR and /DR /Font
/// creation or entries, the widget's new /AP and the field's rewritten /DA. The /NeedAppearances removal is a
/// save-scoped edit: it reaches the output through a write-time override and is never recorded in the session.
/// </summary>
public class ChangeMarkingTests
{
    private const string Page = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << >> /Annots [4 0 R] >>";
    private const string Field = "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [100 700 300 720] /P 3 0 R /DA (/Helv 12 Tf 0 g) >>";
    private const string ZapfDingbats = "<< /Type /Font /Subtype /Type1 /BaseFont /ZapfDingbats >>";

    [Fact]
    public void DrCreated_InIndirectAcroForm_MarksAcroForm()
    {
        // No /DR: the /Helv convention font goes into a new /DR inside the indirect /AcroForm.
        var b = new TestFormBuilder { IncludeDefaultResources = false };
        b.AddTextField("name", [100, 700, 300, 720], da: "/Helv 12 Tf 0 g");
        using var form = PdfForm.Open(b.Build());

        Fill(form);

        Assert.Contains(AcroFormNumber(form), Changed(form));
        Assert.NotNull(form.Tree.AcroForm!.Get(CosName.Get("DR")));
    }

    [Fact]
    public void FontDictCreated_InDirectDr_MarksAcroForm()
    {
        var b = new TestFormBuilder { IncludeDefaultResources = false }.WithAcroFormEntry("/DR << >>");
        b.AddTextField("name", [100, 700, 300, 720], da: "/Helv 12 Tf 0 g");
        using var form = PdfForm.Open(b.Build());

        Fill(form);

        Assert.Contains(AcroFormNumber(form), Changed(form));
    }

    [Fact]
    public void EntryAdded_ToDirectFontsOfDirectDr_MarksAcroForm()
    {
        var b = new TestFormBuilder { IncludeDefaultResources = false }.WithAcroFormEntry($"/DR << /Font << /ZaDb {ZapfDingbats} >> >>");
        b.AddTextField("name", [100, 700, 300, 720], da: "/Helv 12 Tf 0 g");
        using var form = PdfForm.Open(b.Build());

        Fill(form);

        Assert.Contains(AcroFormNumber(form), Changed(form));
    }

    [Fact]
    public void EntryAdded_ToDirectFontsOfIndirectDr_MarksDr()
    {
        using var form = OpenRaw("<< /Fields [4 0 R] /DR 6 0 R >>", Field, $"<< /Font << /ZaDb {ZapfDingbats} >> >>");

        Fill(form);

        Assert.Contains(6, Changed(form));
        Assert.DoesNotContain(5, Changed(form));
    }

    [Fact]
    public void FontDictCreated_InIndirectDr_MarksDr()
    {
        using var form = OpenRaw("<< /Fields [4 0 R] /DR 6 0 R >>", Field, "<< >>");

        Fill(form);

        Assert.Contains(6, Changed(form));
        Assert.DoesNotContain(5, Changed(form));
    }

    [Fact]
    public void EntryAdded_ToIndirectFonts_MarksFontDict()
    {
        using var form = OpenRaw("<< /Fields [4 0 R] /DR 6 0 R >>", Field, "<< /Font 7 0 R >>", $"<< /ZaDb {ZapfDingbats} >>");

        Fill(form);

        Assert.Contains(7, Changed(form));
        Assert.DoesNotContain(6, Changed(form));
        Assert.DoesNotContain(5, Changed(form));
    }

    [Fact]
    public void DrCreated_InDirectAcroForm_MarksCatalog()
    {
        using var form = OpenRaw(null, Field);

        Fill(form);

        Assert.Contains(1, Changed(form));
    }

    [Fact]
    public void NeedAppearancesRemoved_InTheOutputOnly_AcroFormAppended()
    {
        // The removal is a save-scoped edit: an incremental save appends the edited /AcroForm, while the
        // session's /AcroForm keeps the entry and is not marked changed.
        var b = new TestFormBuilder { NeedAppearances = true };
        b.AddTextField("name", [100, 700, 300, 720], da: "/Helv 12 Tf 0 g");
        var original = b.Build();
        using var form = PdfForm.Open(original);

        var output = Fill(form, new PdfFormSaveOptions { ClearNeedAppearances = true, Mode = SaveMode.Incremental });

        Assert.DoesNotContain(AcroFormNumber(form), Changed(form));
        Assert.True(form.Tree.AcroForm!.ContainsKey(NeedAppearancesKey));
        Assert.Contains($"\n{AcroFormNumber(form)} 0 obj", Appended(output, original), StringComparison.Ordinal);
        using var saved = PdfForm.Open(output);
        Assert.False(saved.Tree.AcroForm!.ContainsKey(NeedAppearancesKey));
    }

    [Fact]
    public void NeedAppearancesRemoved_FromDirectAcroForm_CatalogAppended()
    {
        // /Helv is in /DR, so the only edit of the catalog's direct /AcroForm is the /NeedAppearances removal.
        var original = RawBytes(null, Field, null, null, $"/DR << /Font << /Helv << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> /NeedAppearances true");
        using var form = PdfForm.Open(original);

        var output = Fill(form, new PdfFormSaveOptions { ClearNeedAppearances = true, Mode = SaveMode.Incremental });

        Assert.DoesNotContain(1, Changed(form));
        Assert.True(form.Tree.AcroForm!.ContainsKey(NeedAppearancesKey));
        Assert.Contains("\n1 0 obj", Appended(output, original), StringComparison.Ordinal);
        using var saved = PdfForm.Open(output);
        Assert.False(saved.Tree.AcroForm!.ContainsKey(NeedAppearancesKey));
    }

    [Fact]
    public void WidgetAppearance_MarksEachWidget()
    {
        // A field with two kid widgets: setting the value marks the field; the appearances mark the widgets.
        var b = new TestFormBuilder();
        b.AddTextField("name", [100, 700, 300, 720], da: "/Helv 12 Tf 0 g", moreRects: [[100, 600, 300, 620]]);
        using var form = PdfForm.Open(b.Build());
        var widgets = form.Text("name").Node.Widgets;
        Assert.Equal(2, widgets.Count);

        Fill(form);

        Assert.All(widgets, w => Assert.Contains(w.Ref!.ObjectNumber, Changed(form)));
    }

    [Fact]
    public void DaRewrite_MarksField()
    {
        // The value needs a fallback font, so the field's /DA is rewritten on the field dictionary (which the value
        // write marks too: the two marks land on the same object).
        var family = "Charta Filler Marking";
        FontManager.RegisterFont(Charta.Smoke.SyntheticFont.Build('ğ', familyName: family));
        var b = new TestFormBuilder();
        b.AddTextField("name", [100, 700, 300, 720], da: "/Helv 12 Tf 0 g", moreRects: [[100, 600, 300, 620]]);
        using var form = PdfForm.Open(b.Build());
        var field = form.Text("name").Node;

        form.Text("name").SetValue("ğ");
        using var output = new MemoryStream();
        form.Save(output, new PdfFormSaveOptions { FallbackFonts = [family] });

        Assert.StartsWith("/ChartaF1 ", field.DA, StringComparison.Ordinal);
        Assert.Contains(field.Ref!.ObjectNumber, Changed(form));
    }

    private static byte[] Fill(PdfForm form, PdfFormSaveOptions? options = null)
    {
        form.Text("name").SetValue("Value");
        using var output = new MemoryStream();
        form.Save(output, options);
        return output.ToArray();
    }

    private static readonly CosName NeedAppearancesKey = CosName.Get("NeedAppearances");

    /// <summary>The bytes an incremental save appended after <paramref name="original"/>.</summary>
    private static string Appended(byte[] output, byte[] original)
    {
        Assert.True(output.AsSpan(0, original.Length).SequenceEqual(original));
        return Encoding.Latin1.GetString(output, original.Length, output.Length - original.Length);
    }

    private static List<int> Changed(PdfForm form) => [.. form.Reader.ChangedObjects.Select(r => r.ObjectNumber)];

    private static int AcroFormNumber(PdfForm form) => ((CosReference)form.Reader.Catalog.Get(FieldKeys.AcroForm)!).ObjectNumber;

    /// <summary>
    /// A classic-xref PDF: 1 catalog, 2 pages, 3 the page, 4 <paramref name="field"/>, 5 the indirect AcroForm
    /// (<paramref name="acroForm"/>; null puts /AcroForm directly in the catalog, with <paramref name="directAcroFormExtra"/>),
    /// then 6 and 7.
    /// </summary>
    private static PdfForm OpenRaw(string? acroForm, string field, string? six = null, string? seven = null, string? directAcroFormExtra = null) =>
        PdfForm.Open(RawBytes(acroForm, field, six, seven, directAcroFormExtra));

    /// <summary>The bytes <see cref="OpenRaw"/> opens.</summary>
    private static byte[] RawBytes(string? acroForm, string field, string? six = null, string? seven = null, string? directAcroFormExtra = null)
    {
        var catalog = acroForm is null
            ? $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] {directAcroFormExtra} >> >>"
            : "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>";
        var bodies = new List<string> { catalog, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>", Page, field, acroForm ?? "<< >>" };
        if (six is not null)
        {
            bodies.Add(six);
        }

        if (seven is not null)
        {
            bodies.Add(seven);
        }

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
