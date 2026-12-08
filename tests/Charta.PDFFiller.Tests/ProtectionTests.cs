using System.Globalization;
using System.Text;
using Charta.PDFFiller.Saving;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// What protects a document, found once at open from the untouched graph
/// (<see cref="ProtectionInfo"/>): signatures from every source, the certification's DocMDP permissions (ISO 32000-2
/// §12.8.2.2), the FieldMDP locks (§12.8.2.4, Table 236), the usage rights and /SigFlags AppendOnly (Table 225).
/// </summary>
public class ProtectionTests
{
    private static readonly double[] Box = [50, 700, 250, 720];
    private static readonly double[] Box2 = [50, 650, 250, 670];
    private static readonly double[] Box3 = [50, 600, 250, 620];
    private static readonly double[] SigBox = [300, 100, 400, 130];
    private static readonly double[] SigBox2 = [300, 150, 400, 180];

    /// <summary>A signature dictionary without a /Reference; the filler never checks its bytes.</summary>
    private const string SigDict = "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 0 0 0] /Contents <00> >>";

    private const string RightsSignature = "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /Reference [<< /Type /SigRef /TransformMethod /UR3 >>] >>";

    private const string DocMdpSignature = "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /Reference [<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /P 2 >> >>] >>";

    // ---- Signature sources ----------------------------------------------------------------------------------------

    [Fact]
    public void XfaOnlySignedForm_IsProtected_AutoIncremental()
    {
        // /NeedsRendering true: an XFA-only form, whose AcroForm fields are not listed. Its signature still protects it.
        var b = new TestFormBuilder { SigFlags = 1 }.WithAcroFormEntry("/XFA [(template) (<xdp/>)]").WithCatalogEntry("/NeedsRendering true");
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();

        using var form = PdfForm.Open(original);

        Assert.Empty(form.Fields);
        Assert.True(form.IsSigned);
        Assert.True(form.Protection.IsProtected);
        Assert.Equal("sig", Assert.Single(form.Protection.Signatures).FieldName);

        using var output = new MemoryStream();
        var result = form.Save(output);
        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.True(SaveTests.StartsWith(output.ToArray(), original));

        // A forced full rewrite names the signature it breaks.
        using var rewritten = new MemoryStream();
        var forced = form.Save(rewritten, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });
        Assert.Equal("sig", Assert.Single(forced.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated).FieldName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WidgetOnlySigAnnotation_IsProtected(bool inheritedFromParent)
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        if (inheritedFromParent)
        {
            b.AddOrphanWidget(string.Empty, SigBox, $"<< /FT /Sig /T (orphan) /V {SigDict} >>");
        }
        else
        {
            b.AddOrphanWidget($"/FT /Sig /T (orphan) /V {SigDict}", SigBox);
        }

        var original = b.Build();

        using (var form = PdfForm.Open(original))
        {
            Assert.Equal(["name"], form.Fields.Select(f => f.FullName).ToArray());
            Assert.True(form.IsSigned);
            Assert.True(form.Protection.IsProtected);
            Assert.Equal("orphan", Assert.Single(form.Protection.Signatures).FieldName);

            form.Text("name").SetValue("Ada");
            using var output = new MemoryStream();
            var result = form.Save(output);
            Assert.Equal(SaveMode.Incremental, result.UsedMode);
            Assert.True(SaveTests.StartsWith(output.ToArray(), original));
        }

        using (var form = PdfForm.Open(original))
        {
            form.Text("name").SetValue("Ada");
            using var output = new MemoryStream();
            var result = form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });
            Assert.Equal("orphan", Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated).FieldName);
        }
    }

    [Theory]
    [InlineData("/FT /Sig /T (orphan)")]
    [InlineData("/FT /Sig /T (orphan) /V (not a dictionary)")]
    [InlineData("/FT /Tx /T (orphan) /V " + SigDict)]
    public void OrphanWidget_NotSigned_NotProtected(string entries)
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddOrphanWidget(entries, SigBox);

        using var form = PdfForm.Open(b.Build());

        Assert.False(form.IsSigned);
        Assert.False(form.Protection.IsProtected);
    }

    [Fact]
    public void SignedField_AndItsWidgetInAnnots_CountedOnce()
    {
        var b = new TestFormBuilder { SigFlags = 1 };
        b.AddSignatureField("sig", SigBox, signed: true);

        using var form = PdfForm.Open(b.Build());

        Assert.Equal("sig", Assert.Single(form.Protection.Signatures).FieldName);
    }

    // ---- Robust reads --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("indirect-perms", true, null, false, null)]
    [InlineData("perms-null", false, null, false, null)]
    [InlineData("perms-not-dictionary", false, null, false, null)]
    [InlineData("ur3-null", false, 2, false, null)]
    [InlineData("ur3-missing-object", false, null, false, null)]
    [InlineData("legacy-ur", true, null, false, null)]
    [InlineData("sigflags-indirect", false, null, true, null)]
    [InlineData("sigflags-real", false, null, true, null)]
    [InlineData("sigflags-name", false, null, false, null)]
    [InlineData("docmdp-indirect-perms", false, 1, false, null)]
    [InlineData("docmdp-not-dictionary", false, 1, false, null)]
    [InlineData("reference-not-array", false, 2, false, null)]
    [InlineData("lock-not-dictionary", false, null, false, "All")]
    [InlineData("lock-null", false, null, false, null)]
    [InlineData("lock-action-missing", false, null, false, "All")]
    [InlineData("lock-include-without-fields", false, null, false, "All")]
    [InlineData("lock-exclude-fields-not-array", false, null, false, "All")]
    public void IndirectAndNullPermsShapes_Detected(string shape, bool usageRights, int? certificationP, bool appendOnly, string? onlyLock)
    {
        var b = new TestFormBuilder { SigFlags = 0 };
        b.AddTextField("name", Box);
        var signed = false;
        switch (shape)
        {
            case "indirect-perms":
                b.WithCatalogObject("Perms", $"<< /UR3 {RightsSignature} >>");
                break;
            case "perms-null":
                b.WithCatalogEntry("/Perms null");
                break;
            case "perms-not-dictionary":
                b.WithCatalogEntry("/Perms [/UR3 /DocMDP]");
                break;
            case "ur3-null":
                b.WithCatalogEntry($"/Perms << /UR3 null /DocMDP {DocMdpSignature} >>");
                break;
            case "ur3-missing-object":
                b.WithCatalogEntry("/Perms << /UR3 999 0 R >>");
                break;
            case "legacy-ur":
                b.WithCatalogEntry($"/Perms << /UR {RightsSignature} >>");
                break;
            case "sigflags-indirect":
                b.SigFlags = null;
                b.WithAcroFormObject("SigFlags", "2");
                break;
            case "sigflags-real":
                b.SigFlags = null;
                b.WithAcroFormEntry("/SigFlags 3.0");
                break;
            case "sigflags-name":
                b.SigFlags = null;
                b.WithAcroFormEntry("/SigFlags /AppendOnly");
                break;
            case "docmdp-indirect-perms":
                b.WithCatalogObject("Perms", "<< /DocMDP << /Type /Sig /Reference [<< /TransformMethod /DocMDP /TransformParams << /P 1 >> >>] >> >>");
                break;
            case "docmdp-not-dictionary":
                b.WithCatalogEntry("/Perms << /DocMDP 5 >>");
                break;
            case "reference-not-array":
                b.WithCatalogEntry("/Perms << /DocMDP << /Type /Sig /Reference 7 >> >>");
                break;
            case "lock-not-dictionary":
                signed = true;
                b.AddSignatureField("sig", SigBox, signed: true, rawExtra: "/Lock 5");
                break;
            case "lock-null":
                signed = true;
                b.AddSignatureField("sig", SigBox, signed: true, rawExtra: "/Lock null");
                break;
            case "lock-action-missing":
                signed = true;
                b.AddSignatureField("sig", SigBox, signed: true, rawExtra: "/Lock << /Type /SigFieldLock /Fields [(name)] >>");
                break;
            case "lock-include-without-fields":
                signed = true;
                b.AddSignatureField("sig", SigBox, signed: true, rawExtra: "/Lock << /Action /Include >>");
                break;
            case "lock-exclude-fields-not-array":
                signed = true;
                b.AddSignatureField("sig", SigBox, signed: true, rawExtra: "/Lock << /Action /Exclude /Fields (name) >>");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape));
        }

        using var form = PdfForm.Open(b.Build());
        var protection = form.Protection;

        Assert.Equal(usageRights, protection.HasUsageRights);
        Assert.Equal(certificationP, protection.Certification?.P);
        Assert.Equal(appendOnly, protection.AppendOnly);
        Assert.Equal(onlyLock, protection.FieldLocks.SingleOrDefault()?.Action.ToString());
        Assert.Equal(usageRights || certificationP is not null || appendOnly || signed, protection.IsProtected);
    }

    // ---- DocMDP --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("/Reference [<< /Type /SigRef /TransformMethod /DocMDP >>]")]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /Type /TransformParams /V /1.2 >> >>]")]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P null >> >>]")]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams null >>]")]
    [InlineData("")]
    public void DocMdpP_DefaultsTo2_WhenTransformParamsOrPMissing(string reference) => AssertCertification(reference, 2);

    [Theory]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams 4 >>]")]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 7 >> >>]")]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 0 >> >>]")]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P (2) >> >>]")]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 2.5 >> >>]")]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P /Two >> >>]")]
    public void DocMdpP_PresentButInvalid_IsMostRestrictive1(string reference) => AssertCertification(reference, 1);

    [Theory]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 1 >> >>]", 1)]
    [InlineData("/Reference [<< /TransformMethod /FieldMDP /TransformParams << /Action /All >> >> << /TransformMethod /DocMDP /TransformParams << /P 3 >> >>]", 3)]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 2.0 >> >>]", 2)]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 3 >> >> << /TransformMethod /DocMDP /TransformParams << /P 1 >> >>]", 1)]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 2 >> >> << /TransformMethod /DocMDP /TransformParams << /P 3 >> >>]", 2)]
    [InlineData("/Reference [<< /TransformMethod /DocMDP /TransformParams << /P 3 >> >> << /TransformMethod /DocMDP >>]", 2)]
    public void DocMdpP_ValidValues_SeveralEntriesTakeTheMinimum(string reference, int p) => AssertCertification(reference, p);

    [Fact]
    public void MalformedDocMdp_IsProtected_AutoIncremental()
    {
        // A /DocMDP that is not a signature dictionary still claims a certification: incremental, with P read as 1.
        var b = new TestFormBuilder().WithCatalogEntry("/Perms << /DocMDP 5 >>");
        b.AddTextField("name", Box);
        var original = b.Build();

        using var form = PdfForm.Open(original);
        var certification = Assert.IsType<DocMdp>(form.Protection.Certification);
        Assert.Null(certification.Signature);
        Assert.Equal(1, certification.P);
        Assert.True(form.Protection.IsProtected);

        form.Text("name").SetValue("Ada");
        using var output = new MemoryStream();
        Assert.Equal(SaveMode.Incremental, form.Save(output).UsedMode);
        Assert.True(SaveTests.StartsWith(output.ToArray(), original));

        // A forced full rewrite still says that the certification breaks.
        using var rewritten = new MemoryStream();
        var forced = form.Save(rewritten, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });
        Assert.Null(Assert.Single(forced.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated).FieldName);
    }

    [Fact]
    public void DocMdp_SameSignatureAsField_CountedOnce_WithFieldName()
    {
        // Objects: 1 catalog, 2 pages, 3 page, 4 AcroForm, 5 the signature field, 6 its /V (the first object allocated).
        var b = new TestFormBuilder { SigFlags = 1 }.WithCatalogEntry("/Perms << /DocMDP 6 0 R >>");
        b.AddSignatureField(
            "cert",
            SigBox,
            signed: true,
            signatureExtra: "/Reference [<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /P 1 >> >>]");

        using var form = PdfForm.Open(b.Build());

        var signature = Assert.Single(form.Protection.Signatures);
        Assert.Equal("cert", signature.FieldName);
        Assert.NotNull(signature.FieldOrWidget);
        var certification = Assert.IsType<DocMdp>(form.Protection.Certification);
        Assert.Same(signature, certification.Signature);
        Assert.Equal(1, certification.P);
    }

    // ---- FieldMDP ------------------------------------------------------------------------------------------------

    [Fact]
    public void FieldMdp_FromLockAndFromReference_BothCollected()
    {
        var b = new TestFormBuilder { SigFlags = 1 };
        b.AddTextField("a", Box);
        b.AddTextField("b", Box2);
        b.AddTextField("c", Box3);

        // The /Lock names are text strings: one PDFDocEncoding, one UTF-16BE with a BOM ("ç").
        b.AddSignatureField(
            "sig",
            SigBox,
            signed: true,
            rawExtra: "/Lock << /Type /SigFieldLock /Action /Include /Fields [(a) <FEFF00E7>] >>",
            signatureExtra: "/Reference [<< /Type /SigRef /TransformMethod /FieldMDP /TransformParams << /Type /TransformParams /Action /Exclude /Fields [(c)] /V /1.2 >> >>]");
        b.AddSignatureField(
            "sig2",
            SigBox2,
            signed: true,
            signatureExtra: "/Reference [7 << /TransformMethod /FieldMDP /TransformParams << /Action /All >> >>]");

        using var form = PdfForm.Open(b.Build());
        var locks = form.Protection.FieldLocks;

        Assert.Equal(3, locks.Count);

        Assert.Equal(LockAction.Include, locks[0].Action);
        Assert.Equal(["a", "ç"], locks[0].Fields.ToArray());
        Assert.Equal("sig", locks[0].Owner.FieldName);
        Assert.True(locks[0].Covers("a"));
        Assert.True(locks[0].Covers("ç"));
        Assert.True(locks[0].Covers("a.kid")); // a lock on a field covers its descendants
        Assert.False(locks[0].Covers("b"));
        Assert.False(locks[0].Covers("ab"));

        Assert.Equal(LockAction.Exclude, locks[1].Action);
        Assert.Equal(["c"], locks[1].Fields.ToArray());
        Assert.Same(locks[0].Owner, locks[1].Owner);
        Assert.False(locks[1].Covers("c"));
        Assert.False(locks[1].Covers("c.kid"));
        Assert.True(locks[1].Covers("b"));

        Assert.Equal(LockAction.All, locks[2].Action);
        Assert.Empty(locks[2].Fields);
        Assert.Equal("sig2", locks[2].Owner.FieldName);
        Assert.True(locks[2].Covers("anything"));
    }

    [Fact]
    public void UnsignedLock_Ignored()
    {
        // An unsigned field's /Lock is a seed for a future signer: it locks nothing yet.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, rawExtra: "/Lock << /Type /SigFieldLock /Action /All >>");

        using var form = PdfForm.Open(b.Build());

        Assert.Empty(form.Protection.FieldLocks);
        Assert.Empty(form.Protection.Signatures);
        Assert.False(form.Protection.IsProtected);
        form.Text("name").SetValue("Ada");
        using var output = new MemoryStream();
        Assert.Equal(SaveMode.FullRewrite, form.Save(output).UsedMode);
    }

    [Fact]
    public void SecondFieldSharingSignatureValue_LockCollected()
    {
        // Two signature fields whose /V is the same signature dictionary (object 7): one signature, and the second
        // field's /Lock still applies to it.
        var bytes = Raw(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>",
            "<< /Fields [5 0 R 6 0 R 8 0 R] /SigFlags 1 >>",
            "<< /FT /Sig /T (first) /V 7 0 R >>",
            "<< /FT /Sig /T (second) /V 7 0 R /Lock << /Action /Include /Fields [(x)] >> >>",
            "<< /Type /Sig /Filter /Adobe.PPKLite >>",
            "<< /FT /Tx /T (x) >>");

        using var form = PdfForm.Open(bytes);

        var signature = Assert.Single(form.Protection.Signatures);
        Assert.Equal("first", signature.FieldName);
        var fieldLock = Assert.Single(form.Protection.FieldLocks);
        Assert.Equal(LockAction.Include, fieldLock.Action);
        Assert.Equal(["x"], fieldLock.Fields.ToArray());
        Assert.Same(signature, fieldLock.Owner);
    }

    // ---- Hostile input -------------------------------------------------------------------------------------------

    [Fact]
    public void SharedAnnotsArray_DeepParentChain_OpenStaysBounded()
    {
        // 2,000 pages share one /Annots array that repeats one widget 5,000 times. The widget sits under a 255-deep
        // /Parent chain whose top is a signed signature field missing from /Fields. Each annotation and each /Annots
        // array is looked at once, and each ancestor's inherited attributes are read once.
        const int Pages = 2_000;
        const int Repeats = 5_000;
        const int Depth = 255;
        var annots = 3 + Pages;
        var widget = annots + 1;
        var chain = widget + 1;
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] >> >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(3, Pages).Select(n => $"{n} 0 R"))}] /Count {Pages} >>",
        };
        bodies.AddRange(Enumerable.Range(0, Pages).Select(_ => $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots {annots} 0 R >>"));
        bodies.Add("[" + string.Join(' ', Enumerable.Repeat($"{widget} 0 R", Repeats)) + "]");
        bodies.Add($"<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /Parent {chain} 0 R >>");
        for (var i = 0; i < Depth - 1; i++)
        {
            bodies.Add($"<< /T (n{i}) /Parent {chain + i + 1} 0 R >>");
        }

        bodies.Add($"<< /FT /Sig /T (top) /V {SigDict} >>");
        var bytes = Raw([.. bodies]);

        using var form = HostileInputTests.Bounded(TimeSpan.FromSeconds(5), () => PdfForm.Open(bytes));

        Assert.Single(form.Protection.Signatures);
        Assert.True(form.Protection.IsProtected);
    }

    [Fact]
    public void SharedFieldMdpParams_LocksCollapsed_InBoundedTime()
    {
        // 50 signatures share one /Reference array of 1,000 FieldMDP entries, all naming one /TransformParams whose
        // /Fields lists 100 names: one lock per signature, and the names are decoded once.
        const int Signatures = 50;
        const int References = 1_000;
        const int Names = 100;
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>",
            $"<< /Fields [{string.Join(' ', Enumerable.Range(0, Signatures).Select(i => $"{8 + (2 * i)} 0 R"))}] /SigFlags 1 >>",
            "[" + string.Join(' ', Enumerable.Range(0, Names).Select(i => $"(f{i})")) + "]",
            "<< /Action /Include /Fields 5 0 R >>",
            "[" + string.Join(' ', Enumerable.Repeat("<< /TransformMethod /FieldMDP /TransformParams 6 0 R >>", References)) + "]",
        };
        for (var i = 0; i < Signatures; i++)
        {
            bodies.Add($"<< /FT /Sig /T (s{i}) /V {9 + (2 * i)} 0 R >>");
            bodies.Add("<< /Type /Sig /Reference 7 0 R >>");
        }

        var bytes = Raw([.. bodies]);

        using var form = HostileInputTests.Bounded(TimeSpan.FromSeconds(5), () => PdfForm.Open(bytes));

        var locks = form.Protection.FieldLocks;
        Assert.Equal(Signatures, locks.Count);
        Assert.All(locks, l => Assert.Equal(LockAction.Include, l.Action));
        Assert.All(locks, l => Assert.Same(locks[0].Fields, l.Fields));
        Assert.Equal(Names, locks[0].Fields.Count);
        Assert.Equal(Signatures, locks.Select(l => l.Owner).Distinct(ReferenceEqualityComparer.Instance).Count());
    }

    [Fact]
    public void TooManyLocks_FallBackToOneAllLockPerOwner()
    {
        // 12,000 distinct FieldMDP entries are over the lock cap: each owner keeps one conservative All lock.
        const int References = 12_000;
        var entries = string.Join(' ', Enumerable.Range(0, References).Select(i => $"<< /TransformMethod /FieldMDP /TransformParams << /Action /Include /Fields [(f{i})] >> >>"));
        var b = new TestFormBuilder { SigFlags = 1 };
        b.AddSignatureField("big", SigBox, signed: true, signatureExtra: $"/Reference [{entries}]");
        b.AddSignatureField("small", SigBox2, signed: true, rawExtra: "/Lock << /Action /Include /Fields [(x)] >>");
        var bytes = b.Build();

        using var form = HostileInputTests.Bounded(TimeSpan.FromSeconds(5), () => PdfForm.Open(bytes));

        var locks = form.Protection.FieldLocks;
        Assert.Equal(2, locks.Count);
        Assert.All(locks, l => Assert.Equal(LockAction.All, l.Action));
        Assert.Equal(["big", "small"], locks.Select(l => l.Owner.FieldName!).ToArray());
    }

    [Fact]
    public void ManySignaturesSharingAnOverCapReferenceArray_OpenStaysBounded()
    {
        // 100,000 signature dictionaries share one /Reference array of 10,000 distinct FieldMDP entries. The first
        // signature fills the lock cap and the second goes over it. After that, each signature only registers as a lock
        // owner: it does not walk the 10,000 cached entries again.
        const int Signatures = 100_000;
        const int References = ProtectionInfo.MaxFieldLocks;
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>",
            $"<< /Fields [{string.Join(' ', Enumerable.Range(0, Signatures).Select(i => $"{6 + i} 0 R"))}] /SigFlags 1 >>",
            "[" + string.Join(' ', Enumerable.Range(0, References).Select(i => $"<< /TransformMethod /FieldMDP /TransformParams << /Action /Include /Fields [(f{i})] >> >>")) + "]",
        };
        bodies.AddRange(Enumerable.Range(0, Signatures).Select(i => $"<< /FT /Sig /T (s{i}) /V << /Type /Sig /Reference 5 0 R >> >>"));
        var bytes = Raw([.. bodies]);

        using var form = HostileInputTests.Bounded(TimeSpan.FromSeconds(30), () => PdfForm.Open(bytes));

        var locks = form.Protection.FieldLocks;
        Assert.Equal(Signatures, locks.Count);
        Assert.All(locks, l => Assert.Equal(LockAction.All, l.Action));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeepChain_InheritanceDoesNotDependOnWalkOrder(bool middleFirst)
    {
        // A 400-deep /Parent chain (deeper than the field tree walks) with /FT /Sig and /V at its top. Two widgets are
        // listed: one at the bottom, one halfway up. The walk has no depth limit, so both reach the top whichever comes
        // first, and the bottom widget's /Lock is collected.
        const int Depth = 400;
        const int Chain = 6;
        var middle = Chain + (Depth / 2);
        var annots = middleFirst ? "[5 0 R 4 0 R]" : "[4 0 R 5 0 R]";
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots {annots} >>",
            $"<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /Lock << /Action /All >> /Parent {Chain} 0 R >>",
            $"<< /Type /Annot /Subtype /Widget /Rect [0 20 10 30] /Parent {middle} 0 R >>",
        };
        for (var i = 0; i < Depth - 1; i++)
        {
            bodies.Add($"<< /T (n{i}) /Parent {Chain + i + 1} 0 R >>");
        }

        bodies.Add($"<< /FT /Sig /T (top) /V {SigDict} >>");

        using var form = PdfForm.Open(Raw([.. bodies]));

        var signature = Assert.Single(form.Protection.Signatures);
        Assert.Same(signature, Assert.Single(form.Protection.FieldLocks).Owner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParentCycle_InheritanceDoesNotDependOnWalkOrder(bool bFirst)
    {
        // A and B are each other's /Parent. A has /FT /Sig, /V and a /Lock on (a); B has only a /Lock on (b). Whichever
        // annotation is walked first, B inherits A's /FT and /V, so B's /Lock is a second lock of the same signature.
        var annots = bFirst ? "[5 0 R 4 0 R]" : "[4 0 R 5 0 R]";
        var bytes = Raw(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots {annots} >>",
            $"<< /Type /Annot /Subtype /Widget /Rect [0 0 10 10] /FT /Sig /T (a) /V {SigDict} /Lock << /Action /Include /Fields [(a)] >> /Parent 5 0 R >>",
            "<< /Type /Annot /Subtype /Widget /Rect [0 20 10 30] /Lock << /Action /Include /Fields [(b)] >> /Parent 4 0 R >>");

        using var form = PdfForm.Open(bytes);

        var signature = Assert.Single(form.Protection.Signatures);
        var locks = form.Protection.FieldLocks;
        Assert.Equal(2, locks.Count);
        Assert.All(locks, l => Assert.Same(signature, l.Owner));
        Assert.Equal(["a", "b"], locks.SelectMany(l => l.Fields).Order(StringComparer.Ordinal).ToArray());
    }

    // ---- The IncrementalNotPossible message ----------------------------------------------------------------------

    [Theory]
    [InlineData("append-only", "AppendOnly", new[] { "signature", "usage rights", "certification" })]
    [InlineData("usage-rights", "usage rights", new[] { "signature", "AppendOnly", "certification" })]
    [InlineData("signed", "signature", new[] { "usage rights", "AppendOnly", "certification" })]
    [InlineData("certified", "certification", new[] { "usage rights", "AppendOnly" })]
    public void IncrementalNotPossible_MessageNamesActualReason(string shape, string named, string[] notNamed)
    {
        var b = new TestFormBuilder { SigFlags = shape == "append-only" ? 2 : 1 };
        b.AddTextField("name", Box);
        switch (shape)
        {
            case "usage-rights":
                b.WithCatalogEntry($"/Perms << /UR3 {RightsSignature} >>");
                break;
            case "signed":
                b.AddSignatureField("sig", SigBox, signed: true);
                break;
            case "certified":
                b.WithCatalogEntry($"/Perms << /DocMDP {DocMdpSignature} >>");
                break;
        }

        using var form = PdfForm.Open(SaveTests.BreakStartXref(b.Build()));
        form.Text("name").SetValue("Ada");
        using var output = new MemoryStream();
        var result = form.Save(output);

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        var message = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.IncrementalNotPossible).Message;
        Assert.Contains(named, message, StringComparison.Ordinal);
        Assert.All(notNamed, n => Assert.DoesNotContain(n, message, StringComparison.Ordinal));
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    /// <summary>Checks that a form whose /Perms /DocMDP has <paramref name="reference"/> is certified with DocMDP /P <paramref name="p"/>.</summary>
    private static void AssertCertification(string reference, int p)
    {
        var b = new TestFormBuilder().WithCatalogEntry($"/Perms << /DocMDP << /Type /Sig /Filter /Adobe.PPKLite {reference} >> >>");
        b.AddTextField("name", Box);

        using var form = PdfForm.Open(b.Build());

        var certification = Assert.IsType<DocMdp>(form.Protection.Certification);
        Assert.Equal(p, certification.P);
        Assert.True(form.IsSigned);
        Assert.True(form.Protection.IsProtected);

        // A certification signature without a signature field is still one signature, with no field name.
        var signature = Assert.Single(form.Protection.Signatures);
        Assert.Same(signature, certification.Signature);
        Assert.Null(signature.FieldName);
        Assert.Null(signature.FieldOrWidget);
    }

    /// <summary>A classic-xref PDF whose objects are <paramref name="bodies"/>, numbered from 1; object 1 is the catalog.</summary>
    private static byte[] Raw(params string[] bodies)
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
