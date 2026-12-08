using System.Globalization;
using System.Text;
using Charta.PDFFiller.Saving;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Hostile input against the protection checks (<see cref="ProtectionInfo"/>, <see cref="ProtectedChangeValidator"/>):
/// the FieldMDP lookup stays bounded however many locks share however long a /Fields list (ISO 32000-2 §12.8.2.4).
/// </summary>
public class ProtectionHostileTests
{
    private const int Names = 1_000_000;

    [Fact]
    public void TenThousandLocks_SharingOneMillionNames_FillAndSaveStayBounded()
    {
        // 10,000 signatures share one /Reference whose FieldMDP entry lists 1,000,000 names. Each signature keeps its own
        // lock, so the check of a filled field must not walk the list once per lock.
        const int Signatures = 10_000;
        const int FirstSignature = 8;
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [7 0 R] >>",
            $"<< /Fields [7 0 R {string.Join(' ', Enumerable.Range(0, Signatures).Select(i => $"{FirstSignature + i} 0 R"))}] /SigFlags 1 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> >>",
            NameArray(Names),
            "[<< /TransformMethod /FieldMDP /TransformParams << /Action /Include /Fields 5 0 R >> >>]",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (x) /Rect [50 700 250 720] /P 3 0 R >>",
        };
        bodies.AddRange(Enumerable.Range(0, Signatures).Select(i => $"<< /FT /Sig /T (s{i}) /V << /Type /Sig /Reference 6 0 R >> >>"));
        var bytes = Raw([.. bodies]);

        var saved = HostileInputTests.Bounded(TimeSpan.FromSeconds(30), () =>
        {
            using var form = PdfForm.Open(bytes);
            Assert.Equal(Signatures, form.Protection.FieldLocks.Count);
            form.Text("x").SetValue("free");
            using var output = new MemoryStream();
            return form.Save(output);
        });

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature);
    }

    [Fact]
    public void ManyFieldMdpEntries_SharingOneNamesList_AreOneLock()
    {
        // One signature's /Reference has 10,000 FieldMDP entries, each with its own /TransformParams but all naming the
        // same /Fields array: they are one lock of that signature, found by name in the 1,000,000 names.
        const int Entries = 10_000;
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [7 0 R] >>",
            "<< /Fields [7 0 R 8 0 R] /SigFlags 1 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> >>",
            NameArray(Names),
            "[" + string.Join(' ', Enumerable.Repeat("<< /TransformMethod /FieldMDP /TransformParams << /Action /Include /Fields 5 0 R >> >>", Entries)) + "]",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (f999999) /Rect [50 700 250 720] /P 3 0 R >>",
            "<< /FT /Sig /T (sig) /V << /Type /Sig /Reference 6 0 R >> >>",
        };
        var bytes = Raw([.. bodies]);

        var saved = HostileInputTests.Bounded(TimeSpan.FromSeconds(30), () =>
        {
            using var form = PdfForm.Open(bytes);
            var fieldLock = Assert.Single(form.Protection.FieldLocks);
            Assert.Equal(Names, fieldLock.Fields.Count);
            Assert.True(fieldLock.Covers("f999999"));
            Assert.True(fieldLock.Covers("f0.kid"));
            Assert.False(fieldLock.Covers("f0kid"));
            form.Text("f999999").SetValue("locked");
            using var output = new MemoryStream();
            return form.Save(output);
        });

        var error = Assert.Single(saved.Diagnostics, d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature);
        Assert.Equal("f999999", error.FieldName);
    }

    [Fact]
    public void TruncatedFieldTree_SignatureBeyondTheDepthCap_MayBeProtected()
    {
        // A signed signature field 300 levels down the /Kids tree (deeper than the walk goes), on no page's /Annots and
        // with no /Perms or /SigFlags: the detection cannot see it, so it must not call the document unprotected.
        const int Depth = 300;
        const int FirstNode = 6;
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [5 0 R] >>",
            $"<< /Fields [5 0 R {FirstNode} 0 R] /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [50 700 250 720] /P 3 0 R >>",
        };
        for (var i = 0; i < Depth; i++)
        {
            bodies.Add($"<< /T (n{i}) /Kids [{FirstNode + i + 1} 0 R] >>");
        }

        bodies.Add("<< /FT /Sig /T (hidden) /V << /Type /Sig /Filter /Adobe.PPKLite /ByteRange [0 0 0 0] /Contents <00> >> >>");
        var bytes = Raw([.. bodies]);

        using var form = PdfForm.Open(bytes);
        Assert.Empty(form.Protection.Signatures);
        Assert.True(form.Protection.MayBeProtected);
        Assert.True(form.Protection.IsProtected);
        form.Text("name").SetValue("Ada");

        using var auto = new MemoryStream();
        Assert.Equal(SaveMode.Incremental, form.Save(auto).UsedMode);
        Assert.True(SaveTests.StartsWith(auto.ToArray(), bytes));

        using var rewritten = new MemoryStream();
        var forced = form.Save(rewritten, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });
        var error = Assert.Single(forced.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated);
        Assert.Equal(FormDiagnosticSeverity.Error, error.Severity);
        Assert.Contains("signature detection was incomplete (damaged form structure); a signature may be invalidated", error.Message, StringComparison.Ordinal);

        Assert.Throws<PdfFormException>(() => form.Save(new MemoryStream(), new PdfFormSaveOptions { Mode = SaveMode.FullRewrite, Strict = true }));
    }

    [Fact]
    public void CompleteFieldTree_IsNotMayBeProtected()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", [50, 700, 250, 720]);
        using var form = PdfForm.Open(b.Build());

        Assert.False(form.Protection.MayBeProtected);
        Assert.False(form.Protection.IsProtected);
    }

    [Theory]
    [InlineData("<< /FT /Tx /T 42 /Rect [50 600 250 620] >>")] // a /T that is not a text string
    [InlineData("<< /T (nofT) /Rect [50 600 250 620] >>")] // a terminal without /FT
    [InlineData("<< /FT /Tx /T (dup) /Rect [50 600 250 620] >>")] // a second field named like the first
    [InlineData("<< /T (p) /Kids [5 0 R] >>")] // the first field listed in /Fields and again in a parent's /Kids
    [InlineData("<< /T (p) /Kids [6 0 R] >>")] // a parent that is its own kid (a cycle)
    public void BenignSkips_DoNotMakeTheDocumentMayBeProtected(string extra)
    {
        var bytes = Raw(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>",
            "<< /Fields [5 0 R 6 0 R] /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> >>",
            "<< /FT /Tx /T (dup) /Rect [50 700 250 720] >>",
            extra);

        using var form = PdfForm.Open(bytes);
        Assert.Contains(form.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped);
        Assert.False(form.Protection.MayBeProtected);
        Assert.False(form.Protection.IsProtected);
        form.Text("dup").SetValue("Ada");
        using var output = new MemoryStream();

        var saved = form.Save(output);

        Assert.Equal(SaveMode.FullRewrite, saved.UsedMode);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("<< /Fields [5 0 R 6 0 R] >>", "(not a dictionary)")] // a /Fields entry that is not a dictionary
    [InlineData("<< /Fields [5 0 R 6 0 R] >>", "<< /T (p) /Kids 7 >>")] // a /Kids that is not an array
    [InlineData("<< /Fields [5 0 R 6 0 R] >>", "<< /T (p) /Kids [(junk)] >>")] // a kid that is not a dictionary
    [InlineData("<< /Fields 9 >>", "<< >>")] // /Fields that is not an array
    public void TruncatingSkips_MakeTheDocumentMayBeProtected(string acroForm, string sixth)
    {
        var bytes = Raw(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>",
            acroForm,
            "<< /FT /Tx /T (name) /Rect [50 700 250 720] >>",
            sixth);

        using var form = PdfForm.Open(bytes);

        Assert.True(form.Protection.MayBeProtected);
        Assert.True(form.Protection.IsProtected);
    }

    /// <summary>An array of <paramref name="count"/> literal strings f0, f1, ...</summary>
    internal static string NameArray(int count)
    {
        var sb = new StringBuilder("[");
        for (var i = 0; i < count; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"(f{i}) ");
        }

        return sb.Append(']').ToString();
    }

    /// <summary>A classic-xref PDF whose objects are <paramref name="bodies"/>, numbered from 1; object 1 is the catalog.</summary>
    internal static byte[] Raw(params string[] bodies)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < bodies.Length; i++)
        {
            offsets.Add(sb.Length);
            sb.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{bodies[i]}\nendobj\n");
        }

        var xref = sb.Length;
        sb.Append(CultureInfo.InvariantCulture, $"xref\n0 {bodies.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {bodies.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }
}
