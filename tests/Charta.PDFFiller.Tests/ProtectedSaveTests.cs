using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.PDFFiller.Saving;
using Charta.PDFFiller.Tests.Signing;
using Charta.Reading;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// An incremental save of a protected document
/// changes only the filled fields' values and their widgets' appearances, never /AcroForm, /DR,
/// /NeedAppearances or a field's /DA; what it does change is checked against the certification (DocMDP /P, ISO 32000-2
/// §12.8.2.2), the FieldMDP locks (§12.8.2.4) and the PDF 2.0 /Lock /P (Table 236). Real signatures (made by the
/// <see cref="FixtureSigner"/>) are verified cryptographically after the fill.
/// </summary>
public class ProtectedSaveTests
{
    private const string Turkish = "Ağrı Dağı İş Şubesi";
    private static readonly double[] Box = [50, 700, 250, 720];
    private static readonly double[] Box2 = [50, 650, 250, 670];
    private static readonly double[] SigBox = [300, 100, 400, 130];

    // Builder numbering (one page): 1 catalog, 2 pages, 3 page, 4 /AcroForm, then the fields in the order added.
    private const int AcroFormNumber = 4;
    private const int NameNumber = 5;

    // ---- Protected mode: what the save touches --------------------------------------------------------------------

    [Fact]
    public void Protected_Fill_DoesNotTouchDrDaNeedAppearances()
    {
        // No /DR, so an unprotected save would add /Helv to /DR; /NeedAppearances true and ClearNeedAppearances asked.
        var b = new TestFormBuilder { IncludeDefaultResources = false, NeedAppearances = true }.SignWithRealSignature(FixtureSigner.Signer);
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        b.AddTextField("city", Box2, da: "/Helv 12 Tf 0 g");
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();
        int originalSize;
        FormSaveResult saved;
        byte[] bytes;
        using (var form = PdfForm.Open(original))
        {
            originalSize = form.Reader.NextObjectNumber;
            form.Text("name").SetValue("Ada");
            (bytes, saved) = Save(form, new PdfFormSaveOptions { ClearNeedAppearances = true });
        }

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        Assert.Contains(saved.Diagnostics, d => d.Code == FormDiagnosticCode.NeedAppearancesKept && d.Message.Contains("/NeedAppearances", StringComparison.Ordinal));

        // The exact written set: the filled field (a merged field/widget) and the new objects it reaches (its appearance
        // stream and the standard font dictionary of its /Resources); nothing else of the original file.
        var written = WrittenNumbers(bytes, original);
        Assert.Equal(new[] { NameNumber }, written.Where(n => n < originalSize).Order());
        Assert.Equal(2, written.Count(n => n >= originalSize));

        using var reopened = PdfForm.Open(bytes);
        var acroForm = reopened.Tree.AcroForm!;
        Assert.Null(acroForm.Get(CosName.Get("DR")));
        Assert.True(Assert.IsType<CosBoolean>(reopened.Reader.Resolve(acroForm.Get(CosName.Get("NeedAppearances"))!)).Value);
        Assert.Equal("/Helv 12 Tf 0 g", reopened.TextOf(Node(reopened, "name").Dict.Get(FieldKeys.DA)));
        Assert.Equal("Ada", reopened.Text("name").Value);
    }

    [CoveringFontFact(Turkish)]
    public void Protected_FallbackFont_OnlyInApResources_FallbackNotEditable()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();
        byte[] bytes;
        FormSaveResult saved;
        using (var form = PdfForm.Open(original))
        {
            form.Text("name").SetValue(Turkish);
            (bytes, saved) = Save(form);
        }

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        var notEditable = Assert.Single(saved.Diagnostics, d => d.Code == FormDiagnosticCode.FallbackNotEditable);
        Assert.Equal(FormDiagnosticSeverity.Warning, notEditable.Severity);
        Assert.Equal("name", notEditable.FieldName);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Message.Contains("/DA now names", StringComparison.Ordinal));
        Assert.DoesNotContain(saved.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        Assert.DoesNotContain(AcroFormNumber, WrittenNumbers(bytes, original));

        using var reopened = PdfForm.Open(bytes);
        Assert.Equal(Turkish, reopened.Text("name").Value);
        var node = Node(reopened, "name");
        Assert.Equal("/Helv 12 Tf 0 g", reopened.TextOf(node.Dict.Get(FieldKeys.DA)));
        var drFonts = (CosDictionary)reopened.Reader.Resolve(((CosDictionary)reopened.Reader.Resolve(reopened.Tree.AcroForm!.Get(CosName.Get("DR"))!)).Get(CosNames.Font)!);
        Assert.DoesNotContain(drFonts.Entries, e => e.Key.Value.StartsWith("ChartaF", StringComparison.Ordinal));

        // The fallback font is in the appearance's own /Resources, as an embedded Type0 font.
        var ap = (CosDictionary)reopened.Reader.Resolve(node.Dict.Get(FieldKeys.AP)!);
        var stream = (CosStream)reopened.Reader.Resolve(ap.Get(FieldKeys.N)!);
        var resources = (CosDictionary)reopened.Reader.Resolve(stream.Dictionary.Get(CosNames.Resources)!);
        var apFonts = (CosDictionary)reopened.Reader.Resolve(resources.Get(CosNames.Font)!);
        var fallback = Assert.Single(apFonts.Entries, e => e.Key.Value.StartsWith("ChartaF", StringComparison.Ordinal));
        var type0 = (CosDictionary)reopened.Reader.Resolve(fallback.Value);
        Assert.Equal(CosNames.Type0, type0.Get(CosNames.Subtype));
    }

    // ---- DocMDP ------------------------------------------------------------------------------------

    [Fact]
    public void DocMdpP1_Fill_ChangeNotPermitted_StrictThrows_OutputEmpty()
    {
        var original = BuildCertified(1);

        // Without strict mode the incremental output is written, with an Error that says Acrobat will flag it.
        using (var form = PdfForm.Open(original))
        {
            form.Text("name").SetValue("after");
            var (bytes, saved) = Save(form);

            Assert.Equal(SaveMode.Incremental, saved.UsedMode);
            var error = Assert.Single(saved.Diagnostics, d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature);
            Assert.Equal(FormDiagnosticSeverity.Error, error.Severity);
            Assert.Contains("Acrobat", error.Message, StringComparison.Ordinal);
            Assert.True(SaveTests.StartsWith(bytes, original));
            Assert.True(bytes.Length > original.Length);
            using var reopened = PdfForm.Open(bytes);
            Assert.Equal("after", reopened.Text("name").Value);
        }

        // Strict mode throws before anything is written.
        using (var form = PdfForm.Open(original))
        {
            form.Text("name").SetValue("after");
            using var output = new MemoryStream();
            var e = Assert.Throws<PdfFormException>(() => form.Save(output, new PdfFormSaveOptions { Strict = true }));
            Assert.Contains("ChangeNotPermittedBySignature", e.Message, StringComparison.Ordinal);
            Assert.Equal(0, output.Length);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void DocMdpP2_Fill_Allowed(int p)
    {
        var original = BuildCertified(p);
        using var form = PdfForm.Open(original);
        Assert.Equal(p, form.Protection.Certification!.P);
        form.Text("name").SetValue("after");
        form.Text("city").SetValue("Ankara");

        var (bytes, saved) = Save(form, new PdfFormSaveOptions { Strict = true });

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        var verified = SignatureVerifier.Verify(bytes, 0);
        Assert.True(verified.CoversWholeRevision);
        Assert.True(verified.CryptoValid, "the certification signature still verifies: " + verified.CryptoFailure);
    }

    // ---- FieldMDP and the PDF 2.0 /Lock /P ------------------------------------------------------------------------

    [Fact]
    public void FieldMdp_LockedFieldFill_Diagnosed_UnlockedAllowed()
    {
        // The field's /Lock and the identical FieldMDP entry of its signature's /Reference are two locks of one signature:
        // a fill of the locked field is reported once for that field and signature.
        const string Lock = "<< /Type /SigFieldLock /Action /Include /Fields [(name)] >>";
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddTextField("city", Box2);
        b.AddSignatureField(
            "sig",
            SigBox,
            signed: true,
            rawExtra: "/Lock " + Lock,
            signatureExtra: "/Reference [<< /Type /SigRef /TransformMethod /FieldMDP /TransformParams << /Type /TransformParams /Action /Include /Fields [(name)] /V /1.2 >> >>]");
        var original = b.Build();

        using (var form = PdfForm.Open(original))
        {
            Assert.Equal(2, form.Protection.FieldLocks.Count);
            form.Text("city").SetValue("Ankara");
            var (_, unlocked) = Save(form, new PdfFormSaveOptions { Strict = true });
            Assert.DoesNotContain(unlocked.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        }

        using (var form = PdfForm.Open(original))
        {
            form.Text("city").SetValue("Ankara");
            form.Text("name").SetValue("locked");
            var (_, locked) = Save(form);
            var error = Assert.Single(locked.Diagnostics, d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature);
            Assert.Equal("name", error.FieldName);
            Assert.Contains("'sig'", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("/P 1", true)]
    [InlineData("/P 1.0", true)]
    [InlineData("/P 9", true)]
    [InlineData("/P (2)", true)]
    [InlineData("/P 2", false)]
    [InlineData("/P 3", false)]
    [InlineData("", false)]
    public void LockP_ActsLikeDocMdp_ForChangesAfterTheSignature(string p, bool forbidden)
    {
        // PDF 2.0 (Table 236): an approval signature's /Lock /P has the DocMDP meanings for the changes after it; a /P that
        // is present but not exactly 1, 2 or 3 is read as the most restrictive, 1. The lock itself covers another field.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true, rawExtra: $"/Lock << /Type /SigFieldLock /Action /Include /Fields [(other)] {p} >>");
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("after");

        var (_, saved) = Save(form);

        var errors = saved.Diagnostics.Where(d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature).ToList();
        if (forbidden)
        {
            var error = Assert.Single(errors);
            Assert.Contains("/Lock /P", error.Message, StringComparison.Ordinal);
            Assert.Contains("Acrobat", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(errors);
        }
    }

    [Fact]
    public void LockP_FromFieldMdpTransformParams_AlsoCounts()
    {
        // The FieldMDP entry of the signature's /Reference records the lock it signed (§12.8.2.4), /P included.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddSignatureField(
            "sig",
            SigBox,
            signed: true,
            signatureExtra: "/Reference [<< /TransformMethod /FieldMDP /TransformParams << /Action /Include /Fields [(other)] /P 1 >> >>]");
        using var form = PdfForm.Open(b.Build());
        Assert.Equal(1, Assert.Single(form.Protection.LockPermissions).P);
        form.Text("name").SetValue("after");

        var (_, saved) = Save(form);

        Assert.Single(saved.Diagnostics, d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature);
    }

    // ---- Signatures still verify ------------------------------------------------------------------------------------

    [Fact]
    public void SignedForm_ProtectedFill_SignatureStillVerifies()
    {
        var b = new TestFormBuilder { IncludeDefaultResources = false, NeedAppearances = true }.SignWithRealSignature(FixtureSigner.Signer);
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        b.AddCheckBox("agree", [50, 600, 70, 620]);
        b.AddChoice("pick", [50, 560, 250, 580], [("a", "Alpha"), ("b", "Beta")], combo: true, da: "/Helv 10 Tf 0 g");
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();
        Assert.True(SignatureVerifier.Verify(original, 0).CryptoValid);

        using var form = PdfForm.Open(original);
        form.Text("name").SetValue("Ada Lovelace");
        form.CheckBox("agree").Check();
        form.Choice("pick").Select("b");
        var (bytes, saved) = Save(form, new PdfFormSaveOptions { Strict = true, ClearNeedAppearances = true });

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        Assert.DoesNotContain(AcroFormNumber, WrittenNumbers(bytes, original));
        var verified = SignatureVerifier.Verify(bytes, 0);
        Assert.True(verified.CoversWholeRevision);
        Assert.Equal(original.Length, verified.RevisionEnd);
        Assert.True(verified.CryptoValid, "the original signature still verifies over its /ByteRange: " + verified.CryptoFailure);

        using var reopened = PdfForm.Open(bytes);
        Assert.Equal("Ada Lovelace", reopened.Text("name").Value);
        Assert.True(reopened.CheckBox("agree").IsChecked);
        Assert.Equal("b", reopened.Choice("pick").Value);
    }

    [Fact]
    public void InheritedRichText_RemovedFromParent_IsAllowed_SignatureStillVerifies()
    {
        // The parent holds /RV, which the filled child inherits (§12.7.5.3): the fill removes it from the parent, so the
        // parent's object is a legitimate change of the fill, not an unexpected one.
        var b = new TestFormBuilder().SignWithRealSignature(FixtureSigner.Signer);
        var group = b.AddNode("group", rawExtra: "/RV (<p>old</p>)");
        b.AddTextField("child", Box, da: "/Helv 12 Tf 0 g", parent: group);
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();
        Assert.True(SignatureVerifier.Verify(original, 0).CryptoValid);

        using var form = PdfForm.Open(original);
        form.Text("group.child").SetValue("plain");
        var (bytes, saved) = Save(form, new PdfFormSaveOptions { Strict = true });

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        Assert.Contains(saved.Diagnostics, d => d.Code == FormDiagnosticCode.RichTextRemoved);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        var verified = SignatureVerifier.Verify(bytes, 0);
        Assert.True(verified.CryptoValid, "the original signature still verifies: " + verified.CryptoFailure);

        using var reopened = PdfForm.Open(bytes);
        Assert.Equal("plain", reopened.Text("group.child").Value);
        Assert.Null(reopened.Tree.Terminals.Single(n => n.FullName == "group.child").Inherited(FieldKeys.RV));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InheritedRichText_ParentAllowed_OnlyWhenNoLockCoversASibling(bool siblingLocked)
    {
        // Removing the parent's /RV also changes what its other child, P.b, inherits. When a FieldMDP lock covers P.b,
        // the parent's object is not a change the fill may make; without one it is.
        var b = new TestFormBuilder();
        var parent = b.AddNode("P", rawExtra: "/RV (<p>old</p>)");
        b.AddTextField("a", Box, da: "/Helv 12 Tf 0 g", parent: parent);
        b.AddTextField("b", Box2, da: "/Helv 12 Tf 0 g", parent: parent);
        b.AddSignatureField(
            "sig",
            SigBox,
            signed: true,
            rawExtra: siblingLocked ? "/Lock << /Type /SigFieldLock /Action /Include /Fields [(P.b)] >>" : null);
        using var form = PdfForm.Open(b.Build());
        form.Text("P.a").SetValue("plain");

        var (_, saved) = Save(form);

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        var errors = saved.Diagnostics.Where(d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature).ToList();
        if (siblingLocked)
        {
            var error = Assert.Single(errors);
            Assert.Contains("unexpected change", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(errors);
        }
    }

    // ---- The safety net -------------------------------------------------------------------------------------------

    [Fact]
    public void Validator_UnexpectedChange_IsReported()
    {
        // A change the protected mode never makes (here the /AcroForm object, marked directly) is caught.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("after");
        form.Reader.MarkChanged(new CosReference(AcroFormNumber));

        var (_, saved) = Save(form);

        var error = Assert.Single(saved.Diagnostics, d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"unexpected change to object {AcroFormNumber}"), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_WalksOverrideValues_LikeTheWriter()
    {
        // An added object that only the override of a filled field's object reaches is written (the writer walks the
        // override), so the validator must count it as reached from that allowed object too.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("after");
        var added = form.Reader.Add(CosString.FromAscii("only through the override"));
        var copy = new CosDictionary();
        foreach (var (key, value) in Node(form, "name").Dict.Entries)
        {
            copy[key] = value;
        }

        copy[CosName.Get("Extra")] = added;
        var overrides = new Dictionary<CosReference, CosValue> { [new CosReference(NameNumber)] = copy };

        var written = IncrementalUpdateWriter.WrittenObjects(form.Reader, overrides);
        var diagnostics = ProtectedChangeValidator.Validate(form.Reader, form.Protection, written, form.Tree, form.DirtyFields, overrides);

        Assert.Contains(written, r => r.ObjectNumber == added.ObjectNumber);
        Assert.DoesNotContain(diagnostics, d => d.Code == FormDiagnosticCode.ChangeNotPermittedBySignature);
    }

    [Fact]
    public void SameSessionRefill_EarlierApNotInOutput()
    {
        // The first save's appearance stream stays in the session, unreferenced once the field is filled again; the
        // second incremental save must not append it.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();
        using var form = PdfForm.Open(original);

        form.Text("name").SetValue("FIRSTFILL");
        var (one, _) = Save(form);
        form.Text("name").SetValue("SECONDFILL");
        var (two, saved) = Save(form);

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        Assert.Contains("FIRSTFILL", AllText(one), StringComparison.Ordinal);
        var text = AllText(two);
        Assert.Contains("SECONDFILL", text, StringComparison.Ordinal);
        Assert.DoesNotContain("FIRSTFILL", text, StringComparison.Ordinal);
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    /// <summary>A form with a real certification signature (DocMDP /P <paramref name="p"/>) and two text fields.</summary>
    private static byte[] BuildCertified(int p)
    {
        var b = new TestFormBuilder().SignWithRealSignature(FixtureSigner.Signer).CertifyWithDocMdp(p);
        b.AddTextField("name", Box, value: "before");
        b.AddTextField("city", Box2);
        b.AddSignatureField("sig", SigBox, signed: true);
        var pdf = b.Build();
        Assert.True(SignatureVerifier.Verify(pdf, 0).CryptoValid);
        return pdf;
    }

    private static (byte[] Bytes, FormSaveResult Result) Save(PdfForm form, PdfFormSaveOptions? options = null)
    {
        using var output = new MemoryStream();
        var result = form.Save(output, options);
        return (output.ToArray(), result);
    }

    private static FieldNode Node(PdfForm form, string name) => form.Tree.Terminals.Single(n => n.FullName == name);

    /// <summary>The object numbers an incremental save appended after <paramref name="original"/> (its xref stream aside).</summary>
    private static List<int> WrittenNumbers(byte[] output, byte[] original)
    {
        Assert.True(SaveTests.StartsWith(output, original));
        var appended = Encoding.Latin1.GetString(output, original.Length, output.Length - original.Length);
        return [.. Regex.Matches(appended, @"(?:^|\n)(\d+) \d+ obj\b").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))];
    }

    /// <summary>
    /// Every string and decoded stream of every object in the file, as Latin-1 text with each string also given as its
    /// hex digits, so text drawn as a literal or a hex string is found either way.
    /// </summary>
    private static string AllText(byte[] pdf)
    {
        using var reader = PdfDocumentReader.Open(new MemoryStream(pdf));
        var sb = new StringBuilder();
        var pending = new Stack<CosValue>();
        foreach (var number in reader.Xref.Entries.Keys)
        {
            pending.Push(reader.GetObject(new CosReference(number)));
        }

        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case CosString s:
                    sb.Append(Encoding.Latin1.GetString(s.Bytes)).Append('\n');
                    break;
                case CosArray array:
                    foreach (var item in array.Items)
                    {
                        pending.Push(item);
                    }

                    break;
                case CosDictionary dictionary:
                    foreach (var (_, item) in dictionary.Entries)
                    {
                        pending.Push(item);
                    }

                    break;
                case CosStream stream:
                    sb.Append(Encoding.Latin1.GetString(reader.DecodeStream(stream))).Append('\n');
                    pending.Push(stream.Dictionary);
                    break;
            }
        }

        var text = sb.ToString();

        // Hex strings in content streams ("<46495253...> Tj") are decoded too.
        return text + "\n" + Regex.Replace(text, "<([0-9A-Fa-f]+)>", m => m.Groups[1].Value.Length % 2 == 0
            ? Encoding.Latin1.GetString(Convert.FromHexString(m.Groups[1].Value))
            : m.Value);
    }
}
