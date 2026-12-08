using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// The protection rules an incremental fill is checked against beyond the field locks: the form rights of Reader usage
/// rights (ISO 32000-2 §12.8.2.3, Table 259 /Form) and the DocMDP entry of a signature's own /Reference (§12.8.2.2).
/// </summary>
public class ProtectionRulesTests
{
    private static readonly double[] Box = [50, 700, 250, 720];
    private static readonly double[] SigBox = [300, 100, 400, 130];

    private static byte[] UsageRightsForm(string transformParams)
    {
        var b = new TestFormBuilder().WithCatalogEntry(
            "/Perms << /UR3 << /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /Reference [<< /Type /SigRef /TransformMethod /UR3 "
            + transformParams + " >>] >> >>");
        b.AddTextField("name", Box);
        return b.Build();
    }

    [Theory]
    [InlineData("/TransformParams << /Type /TransformParams /Form [/Import /Export] /V /2.2 >>", true)]
    [InlineData("/TransformParams << /Type /TransformParams /Annots [/Create] /V /2.2 >>", true)]
    [InlineData("/TransformParams << /Type /TransformParams /Form [/FillIn /Import] /V /2.2 >>", false)]
    [InlineData("", false)]
    public void UsageRights_WithoutFillIn_FillIsNotPermitted(string transformParams, bool forbidden)
    {
        using var form = PdfForm.Open(UsageRightsForm(transformParams));
        form.Text("name").SetValue("Ada");
        using var output = new MemoryStream();

        var saved = form.Save(output);

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        var errors = saved.Diagnostics.Where(d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature).ToList();
        if (forbidden)
        {
            var error = Assert.Single(errors);
            Assert.Contains("usage rights do not permit form fill-in", error.Message, StringComparison.Ordinal);
            Assert.Equal(FormDiagnosticSeverity.Error, error.Severity);
        }
        else
        {
            Assert.Empty(errors);
        }
    }

    [Fact]
    public void UsageRights_WithoutFillIn_NoFieldChange_NothingReported()
    {
        using var form = PdfForm.Open(UsageRightsForm("/TransformParams << /Form [/Import] >>"));
        using var output = new MemoryStream();

        var saved = form.Save(output);

        Assert.DoesNotContain(saved.Diagnostics, d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void DocMdpInASignaturesReference_OutsidePerms_CountsAsCertification(int p, bool forbidden)
    {
        // An approval signature's /Reference carries a DocMDP entry, but /Perms has no /DocMDP: its /P still limits the
        // changes after it.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddSignatureField(
            "sig",
            SigBox,
            signed: true,
            signatureExtra: $"/Reference [<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /Type /TransformParams /P {p} /V /1.2 >> >>]");
        using var form = PdfForm.Open(b.Build());
        Assert.Null(form.Protection.Certification);
        form.Text("name").SetValue("after");
        using var output = new MemoryStream();

        var saved = form.Save(output);

        var errors = saved.Diagnostics.Where(d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature).ToList();
        if (forbidden)
        {
            var error = Assert.Single(errors);
            Assert.Contains("DocMDP", error.Message, StringComparison.Ordinal);
            Assert.Equal("sig", error.FieldName);
        }
        else
        {
            Assert.Empty(errors);
        }
    }

    [Fact]
    public void FullRewriteThenAuto_UnexpectedChange_SaysToReopenTheOutput()
    {
        // The full rewrite gives /DR the font of the new appearance in the session; the later incremental save of the same
        // session would write /AcroForm, and the diagnostic says why and what to do.
        var b = new TestFormBuilder { IncludeDefaultResources = false };
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        b.AddSignatureField("sig", SigBox, signed: true);
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("first");
        using (var rewritten = new MemoryStream())
        {
            Assert.Equal(SaveMode.FullRewrite, form.Save(rewritten, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite }).UsedMode);
        }

        form.Text("name").SetValue("second");
        using var output = new MemoryStream();
        var saved = form.Save(output);

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        var unexpected = saved.Diagnostics.Where(d => d.Message.Contains("unexpected change", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(unexpected);
        Assert.All(unexpected, d => Assert.Contains(
            "earlier full-rewrite save in this session changed shared form resources; reopen the saved output before saving incrementally",
            d.Message,
            StringComparison.Ordinal));
    }

    [Fact]
    public void UnexpectedChange_WithoutAnEarlierRewrite_HasNoReopenHint()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("after");
        form.Reader.MarkChanged(new Charta.Cos.CosReference(4));
        using var output = new MemoryStream();

        var saved = form.Save(output);

        var error = Assert.Single(saved.Diagnostics, d => d.Message.Contains("unexpected change", StringComparison.Ordinal));
        Assert.DoesNotContain("reopen", error.Message, StringComparison.Ordinal);
    }
}
