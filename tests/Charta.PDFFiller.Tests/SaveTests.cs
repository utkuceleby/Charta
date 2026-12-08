using System.Text;
using Charta.Cos;
using Charta.PDFFiller.Appearance;
using Charta.PDFFiller.Model;
using Charta.PDFFiller.Saving;
using Charta.Smoke;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// The save modes, the hybrid XFA rules, PDF/A and PDF/UA input, /NeedAppearances and encryption at save.
/// </summary>
public class SaveTests
{
    private static readonly double[] Box = [50, 700, 250, 720];
    private static readonly double[] SigBox = [300, 100, 400, 130];
    private static readonly CosName Perms = CosName.Get("Perms");
    private static readonly CosName UR3 = CosName.Get("UR3");
    private static readonly CosName DocMDP = CosName.Get("DocMDP");
    private static readonly CosName Xfa = CosName.Get("XFA");
    private static readonly CosName NeedAppearances = CosName.Get("NeedAppearances");
    private static readonly CosName N = CosName.Get("N");
    private static readonly CosName Yes = CosName.Get("Yes");

    /// <summary>A usage-rights signature dictionary (§12.8.2.3); its content does not matter to the filler.</summary>
    private const string RightsSignature = "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /Reference [<< /Type /SigRef /TransformMethod /UR3 >>] >>";

    private const string DocMdpSignature = "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /Reference [<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /P 2 >> >>] >>";

    private const string W9Name = "topmostSubform[0].Page1[0].f1_01[0]";

    // ---- Save mode selection --------------------------------------------------------------------------------------

    [Fact]
    public void Auto_Unprotected_FullRewrite()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        var original = b.Build();

        var (output, result) = Fill(original, f => f.Text("name").SetValue("Ada"));

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        Assert.False(StartsWith(output, original));
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        using var saved = PdfForm.Open(output);
        Assert.Equal("Ada", saved.Text("name").Value);
    }

    [Fact]
    public void Auto_Signed_Incremental_PrefixIntact()
    {
        // SigFlags 1 (SignaturesExist only), so the signed field alone decides.
        var b = new TestFormBuilder { SigFlags = 1 };
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();

        var (output, result) = Fill(original, f => f.Text("name").SetValue("Ada"));

        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.True(output.Length > original.Length);
        Assert.True(StartsWith(output, original), "the original bytes must be the output's prefix");
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is FormDiagnosticCode.SignatureInvalidated or FormDiagnosticCode.UsageRightsRemoved or FormDiagnosticCode.IncrementalNotPossible);
        using var saved = PdfForm.Open(output);
        Assert.Equal("Ada", saved.Text("name").Value);
        Assert.True(saved.IsSigned);
    }

    [Theory]
    [InlineData("UR3", RightsSignature)]
    [InlineData("DocMDP", DocMdpSignature)]
    public void Auto_UR3_Incremental(string key, string signature)
    {
        var b = new TestFormBuilder().WithCatalogEntry($"/Perms << /{key} {signature} >>");
        b.AddTextField("name", Box);
        var original = b.Build();

        var (output, result) = Fill(original, f => f.Text("name").SetValue("Ada"));

        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.True(StartsWith(output, original));
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        using var saved = PdfForm.Open(output);
        Assert.True(Dict(saved, saved.Reader.Catalog.Get(Perms)).ContainsKey(CosName.Get(key)));
        Assert.Equal("Ada", saved.Text("name").Value);
    }

    [Fact]
    public void Auto_AppendOnly_Incremental()
    {
        var b = new TestFormBuilder { SigFlags = 2 };
        b.AddTextField("name", Box);
        var original = b.Build();

        var (output, result) = Fill(original, f => f.Text("name").SetValue("Ada"));

        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.True(StartsWith(output, original));
    }

    [Fact]
    public void Auto_SigFlagsWithoutAppendOnly_FullRewrite()
    {
        var b = new TestFormBuilder { SigFlags = 1 };
        b.AddTextField("name", Box);

        var (_, result) = Fill(b.Build(), f => f.Text("name").SetValue("Ada"));

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
    }

    [Fact]
    public void Auto_RepairedSignedFile_FallsBack_WithDiagnostics()
    {
        var b = new TestFormBuilder().WithCatalogEntry($"/Perms << /UR3 {RightsSignature} >>");
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);
        var broken = BreakStartXref(b.Build());

        using var form = PdfForm.Open(broken);
        Assert.Contains(form.Diagnostics, d => d.Code == FormDiagnosticCode.FileRepaired);
        form.Text("name").SetValue("Ada");
        using var output = new MemoryStream();
        var result = form.Save(output);

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        var fallback = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.IncrementalNotPossible);
        Assert.Equal(FormDiagnosticSeverity.Warning, fallback.Severity);
        var invalidated = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated);
        Assert.Equal(FormDiagnosticSeverity.Error, invalidated.Severity);
        Assert.Equal("sig", invalidated.FieldName);
        Assert.Equal(FormDiagnosticSeverity.Error, Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.UsageRightsRemoved).Severity);

        using var saved = PdfForm.Open(output.ToArray());
        Assert.Null(saved.Reader.Catalog.Get(Perms));
        Assert.Equal("Ada", saved.Text("name").Value);
    }

    [Fact]
    public void Auto_RepairedSignedFile_Strict_Throws_NothingWritten()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);

        using var form = PdfForm.Open(BreakStartXref(b.Build()));
        form.Text("name").SetValue("Ada");
        using var output = new MemoryStream();

        Assert.Throws<PdfFormException>(() => form.Save(output, new PdfFormSaveOptions { Strict = true }));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void ExplicitIncremental_OnRepaired_Throws()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);

        using var form = PdfForm.Open(BreakStartXref(b.Build()));
        form.Text("name").SetValue("Ada");
        var changed = form.Reader.ChangedObjects.Count;
        using var output = new MemoryStream();

        Assert.Throws<InvalidOperationException>(() => form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.Incremental }));
        Assert.Equal(0, output.Length);
        Assert.Equal(changed, form.Reader.ChangedObjects.Count);
    }

    [Fact]
    public void ExplicitIncremental_Unprotected_PrefixIntact()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        var original = b.Build();

        var (output, result) = Fill(original, f => f.Text("name").SetValue("Ada"), new PdfFormSaveOptions { Mode = SaveMode.Incremental });

        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.True(StartsWith(output, original));
        using var saved = PdfForm.Open(output);
        Assert.Equal("Ada", saved.Text("name").Value);
    }

    [Fact]
    public void FullRewrite_Signed_StrictThrows_BeforeWriting()
    {
        var b = new TestFormBuilder().WithCatalogEntry($"/Perms << /UR3 {RightsSignature} >>");
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);

        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("Ada");
        var changed = form.Reader.ChangedObjects.Count;
        using var output = new MemoryStream();

        var e = Assert.Throws<PdfFormException>(() => form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite, Strict = true }));

        Assert.Contains("SignatureInvalidated", e.Message, StringComparison.Ordinal);
        Assert.Equal(0, output.Length);

        // Nothing was mutated: no appearance was generated and /Perms /UR3 is still in the catalog.
        Assert.Equal(changed, form.Reader.ChangedObjects.Count);
        Assert.True(Dict(form, form.Reader.Catalog.Get(Perms)).ContainsKey(UR3));
    }

    [Fact]
    public void FullRewrite_Signed_NotStrict_Diagnoses()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);

        var (output, result) = Fill(b.Build(), f => f.Text("name").SetValue("Ada"), new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        var invalidated = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated);
        Assert.Equal(FormDiagnosticSeverity.Error, invalidated.Severity);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is FormDiagnosticCode.UsageRightsRemoved or FormDiagnosticCode.IncrementalNotPossible);
        using var saved = PdfForm.Open(output);
        Assert.Equal("Ada", saved.Text("name").Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullRewrite_UR3_Removed(bool indirectPerms)
    {
        var perms = $"<< /UR3 {RightsSignature} /DocMDP {DocMdpSignature} >>";
        var b = new TestFormBuilder();
        if (indirectPerms)
        {
            b.WithCatalogObject("Perms", perms);
        }
        else
        {
            b.WithCatalogEntry("/Perms " + perms);
        }

        b.AddTextField("name", Box);

        var (output, result) = Fill(b.Build(), f => f.Text("name").SetValue("Ada"), new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        Assert.Equal(FormDiagnosticSeverity.Error, Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.UsageRightsRemoved).Severity);

        // DocMDP: the certification signature is broken too.
        var invalidated = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated);
        Assert.Null(invalidated.FieldName);

        using var saved = PdfForm.Open(output);
        var savedPerms = Dict(saved, saved.Reader.Catalog.Get(Perms));
        Assert.False(savedPerms.ContainsKey(UR3));
        Assert.True(savedPerms.ContainsKey(DocMDP));
    }

    [Fact]
    public void Auto_LegacyUR_Incremental()
    {
        var b = new TestFormBuilder().WithCatalogEntry($"/Perms << /UR {RightsSignature} >>");
        b.AddTextField("name", Box);
        var original = b.Build();

        var (output, result) = Fill(original, f => f.Text("name").SetValue("Ada"));

        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.True(StartsWith(output, original));
    }

    [Fact]
    public void FullRewrite_LegacyUR_Removed()
    {
        var b = new TestFormBuilder().WithCatalogObject("Perms", $"<< /UR {RightsSignature} /UR3 {RightsSignature} >>");
        b.AddTextField("name", Box);

        var (output, result) = Fill(b.Build(), f => f.Text("name").SetValue("Ada"), new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });

        Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.UsageRightsRemoved);
        using var saved = PdfForm.Open(output);
        Assert.Null(saved.Reader.Catalog.Get(Perms));
        Assert.DoesNotContain("/UR", Encoding.Latin1.GetString(output), StringComparison.Ordinal);
    }

    // ---- Save-scoped edits never touch the session (two saves of one form) ------------------------------------------

    [Fact]
    public void SaveTwice_FullRewriteRemovesUR3_ThenAutoStillIncremental()
    {
        // Example A: the first save drops /UR3 from its output only; the second still finds the usage rights.
        var b = new TestFormBuilder().WithCatalogEntry($"/Perms << /UR3 {RightsSignature} >>");
        b.AddTextField("name", Box);
        var original = b.Build();
        using var form = PdfForm.Open(original);
        form.Text("name").SetValue("Ada");

        var first = SaveBytes(form, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite }, out var firstResult);
        Assert.Single(firstResult.Diagnostics, d => d.Code == FormDiagnosticCode.UsageRightsRemoved);
        AssertSessionUntouched(form);

        var second = SaveBytes(form, null, out var secondResult);

        Assert.Equal(SaveMode.Incremental, secondResult.UsedMode);
        Assert.True(StartsWith(second, original));
        using (var saved = PdfForm.Open(first))
        {
            Assert.Null(saved.Reader.Catalog.Get(Perms));
        }

        using (var saved = PdfForm.Open(second))
        {
            Assert.True(Dict(saved, saved.Reader.Catalog.Get(Perms)).ContainsKey(UR3));
        }
    }

    private static TestFormBuilder DirectRootWithUsageRights()
    {
        var b = new TestFormBuilder { DirectRoot = true };
        b.WithCatalogEntry($"/Perms << /UR3 {RightsSignature} >>");
        b.WithCatalogEntry("/ChartaTail true");
        b.AddTextField("name", Box);
        return b;
    }

    [Fact]
    public void SaveTwice_DirectRoot_FullRewriteRemovesUR3_SessionCatalogRestored()
    {
        // A catalog written directly in the trailer has no object to override: the save edits its entries in place and
        // puts them back, or the next save of the session would lose /Perms.
        using var form = PdfForm.Open(DirectRootWithUsageRights().Build());
        Assert.Null(form.Reader.CatalogReference);
        var catalog = form.Reader.Catalog;
        var keys = catalog.Entries.Select(e => e.Key).ToList();
        var perms = catalog.Get(Perms);
        form.Text("name").SetValue("Ada");

        var first = SaveBytes(form, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite }, out var firstResult);

        Assert.Contains(firstResult.Diagnostics, d => d.Code == FormDiagnosticCode.UsageRightsRemoved);
        using (var firstSaved = PdfForm.Open(first))
        {
            Assert.Null(firstSaved.Reader.Catalog.Get(Perms));
            Assert.Equal("Ada", firstSaved.Text("name").Value);
        }

        // The session's own catalog is as it was: same entries, same order, same /Perms value.
        Assert.Same(catalog, form.Reader.Catalog);
        Assert.Equal(keys, catalog.Entries.Select(e => e.Key).ToList());
        Assert.Same(perms, catalog.Get(Perms));

        var second = SaveBytes(form, new PdfFormSaveOptions { Mode = SaveMode.Incremental }, out _);

        using var secondSaved = PdfForm.Open(second);
        Assert.True(Dict(secondSaved, secondSaved.Reader.Catalog.Get(Perms)).ContainsKey(UR3));
        Assert.Equal("Ada", secondSaved.Text("name").Value);
    }

    [Fact]
    public void SaveOverrides_DirectRoot_RestoreIsComplete_AlsoForAPartialSave()
    {
        // The coordinator restores in a finally; a writer that failed halfway leaves the same state to restore.
        using var form = PdfForm.Open(DirectRootWithUsageRights().Build());
        var catalog = form.Reader.Catalog;
        var keys = catalog.Entries.Select(e => e.Key).ToList();
        var perms = catalog.Get(Perms);
        var overrides = new SaveOverrides(form.Reader);

        overrides.RemoveUsageRights(ProtectionKeys.UsageRights);

        Assert.Empty(overrides.Values);
        Assert.Null(catalog.Get(Perms)); // edited in place for the write
        overrides.Restore();
        Assert.Equal(keys, catalog.Entries.Select(e => e.Key).ToList());
        Assert.Same(perms, catalog.Get(Perms));
        overrides.Restore(); // idempotent
        Assert.Equal(keys, catalog.Entries.Select(e => e.Key).ToList());
    }

    [Fact]
    public void DirectAcroFormInDirectCatalog_FailureAfterTheOverrides_SessionCatalogRestored()
    {
        // /AcroForm written directly in a direct /Root is edited through the catalog itself
        // (SetCatalogEntry). Every override edit is inside the restore guarantee, so a failure after them leaves the
        // session's catalog as it was.
        var b = new TestFormBuilder { DirectRoot = true, IncludeAcroForm = false };
        b.WithCatalogEntry("/AcroForm << /Fields [4 0 R] /NeedAppearances true /DR << /Font << /Helv << /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >> >> >> >>");
        b.AddTextField("name", Box, da: "/Helv 0 Tf 0 g");
        using var form = PdfForm.Open(b.Build());
        Assert.Null(form.Reader.CatalogReference);
        var catalog = form.Reader.Catalog;
        var acroForm = Assert.IsType<CosDictionary>(catalog.Get(CosName.Get("AcroForm")));
        form.Text("name").SetValue("Ada");
        var options = new PdfFormSaveOptions { ClearNeedAppearances = true };

        var failing = new SaveCoordinator(form, options) { AfterOverrides = () => throw new InvalidOperationException("injected") };
        Assert.Throws<InvalidOperationException>(() => failing.Save());

        Assert.Same(acroForm, catalog.Get(CosName.Get("AcroForm")));
        Assert.True(acroForm.ContainsKey(NeedAppearances));

        var output = SaveBytes(form, options, out _);
        Assert.Same(acroForm, catalog.Get(CosName.Get("AcroForm")));
        Assert.True(acroForm.ContainsKey(NeedAppearances));
        using var saved = PdfForm.Open(output);
        Assert.Null(saved.Tree.AcroForm!.Get(NeedAppearances));
        Assert.Equal("Ada", saved.Text("name").Value);
    }

    [Fact]
    public void SaveTwice_FullRewriteRemovesUR3_ThenIncrementalKeepsPerms()
    {
        // Example B: an explicit incremental save after the full rewrite must not append a catalog without /Perms.
        var b = new TestFormBuilder().WithCatalogEntry($"/Perms << /UR3 {RightsSignature} >>");
        b.AddTextField("name", Box);
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("Ada");
        SaveBytes(form, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite }, out _);
        var changed = form.Reader.ChangedObjects.ToList();

        var second = SaveBytes(form, new PdfFormSaveOptions { Mode = SaveMode.Incremental }, out _);

        Assert.DoesNotContain(form.Reader.CatalogReference!, changed);
        using var saved = PdfForm.Open(second);
        Assert.True(Dict(saved, saved.Reader.Catalog.Get(Perms)).ContainsKey(UR3));
        Assert.Equal("Ada", saved.Text("name").Value);
    }

    [Fact]
    public void SaveTwice_FullRewriteRemovesXfa_ThenAutoKeepsIt()
    {
        // Example C: a signed hybrid form, rewritten (XFA dropped from that output), then saved with Auto.
        var b = new TestFormBuilder().WithAcroFormEntry("/XFA [(template) <3C74656D706C6174652F3E>]");
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();
        using var form = PdfForm.Open(original);
        form.Text("name").SetValue("Ada");

        var first = SaveBytes(form, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite }, out var firstResult);
        Assert.Single(firstResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaRemoved);
        Assert.True(form.IsXfaForm);
        AssertSessionUntouched(form);

        var second = SaveBytes(form, null, out var secondResult);

        Assert.Equal(SaveMode.Incremental, secondResult.UsedMode);
        Assert.Single(secondResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaStale);
        Assert.True(StartsWith(second, original));
        using (var saved = PdfForm.Open(first))
        {
            Assert.False(saved.IsXfaForm);
        }

        using (var saved = PdfForm.Open(second))
        {
            Assert.True(saved.IsXfaForm);
        }
    }

    [Fact]
    public void SaveTwice_ClearNeedAppearances_IsForThatSaveOnly()
    {
        var b = new TestFormBuilder { NeedAppearances = true };
        b.AddTextField("name", Box);
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("Ada");

        var cleared = SaveBytes(form, new PdfFormSaveOptions { ClearNeedAppearances = true }, out _);
        AssertSessionUntouched(form);
        var plain = SaveBytes(form, null, out _);

        using (var saved = PdfForm.Open(cleared))
        {
            Assert.Null(saved.Tree.AcroForm!.Get(NeedAppearances));
        }

        using (var saved = PdfForm.Open(plain))
        {
            Assert.Equal(CosBoolean.True, saved.Reader.Resolve(saved.Tree.AcroForm!.Get(NeedAppearances)!));
        }
    }

    [Fact]
    public void InvalidOptions_Throw()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        using var form = PdfForm.Open(b.Build());
        using var output = new MemoryStream();

        Assert.Throws<ArgumentException>(() => form.Save(output, new PdfFormSaveOptions { Mode = (SaveMode)42 }));
        Assert.Equal(0, output.Length);
    }

    // ---- XFA ------------------------------------------------------------------------------------------------------

    [Fact]
    public void HybridXfa_RemovedByDefault_KeptWithOption()
    {
        var b = new TestFormBuilder().WithAcroFormObject("XFA", "<< >>", Encoding.ASCII.GetBytes("<xdp:xdp xmlns:xdp=\"http://ns.adobe.com/xdp/\"/>"));
        b.AddTextField("name", Box);
        var original = b.Build();

        // Default: removed from the output; the open form (the session's document) still has it.
        byte[] removed;
        FormSaveResult result;
        using (var form = PdfForm.Open(original))
        {
            form.Text("name").SetValue("Ada");
            using var output = new MemoryStream();
            result = form.Save(output);
            removed = output.ToArray();
            Assert.True(form.IsXfaForm);
        }

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        Assert.Equal(FormDiagnosticSeverity.Warning, Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.XfaRemoved).Severity);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.XfaStale);
        using (var saved = PdfForm.Open(removed))
        {
            Assert.False(saved.IsXfaForm);
            Assert.Equal("Ada", saved.Text("name").Value);
        }

        // KeepXfa: kept, stale.
        var (kept, keptResult) = Fill(original, f => f.Text("name").SetValue("Ada"), new PdfFormSaveOptions { KeepXfa = true });
        Assert.Equal(FormDiagnosticSeverity.Warning, Assert.Single(keptResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaStale).Severity);
        Assert.DoesNotContain(keptResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaRemoved);
        using (var saved = PdfForm.Open(kept))
        {
            Assert.True(saved.IsXfaForm);
        }

        // Nothing changed: the XFA data is not stale, so it stays without a word.
        var (unchanged, unchangedResult) = Fill(original, _ => { });
        Assert.DoesNotContain(unchangedResult.Diagnostics, d => d.Code is FormDiagnosticCode.XfaRemoved or FormDiagnosticCode.XfaStale);
        using (var saved = PdfForm.Open(unchanged))
        {
            Assert.True(saved.IsXfaForm);
        }
    }

    [Fact]
    public void HybridXfa_ProtectedIncremental_KeptStale()
    {
        var b = new TestFormBuilder().WithAcroFormEntry("/XFA [(template) <3C74656D706C6174652F3E>]");
        b.AddTextField("name", Box);
        b.AddSignatureField("sig", SigBox, signed: true);
        var original = b.Build();

        var (output, result) = Fill(original, f => f.Text("name").SetValue("Ada"));

        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.XfaStale);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.XfaRemoved);
        using var saved = PdfForm.Open(output);
        Assert.True(saved.IsXfaForm);
    }

    [Fact]
    public void IrsW9_Hybrid_AutoKeepsXfaIncrementally_FullRewriteRemovesIt()
    {
        // The W-9 is a hybrid XFA form with Reader usage rights (/Perms /UR3), /SigFlags 2 and PDF/UA metadata.
        var w9 = Fixture(Path.Combine("Reading", "irs-fw9.pdf"));

        var (auto, autoResult) = Fill(w9, f => f.Text(W9Name).SetValue("Ada"));
        Assert.Equal(SaveMode.Incremental, autoResult.UsedMode);
        Assert.True(StartsWith(auto, w9));
        Assert.Single(autoResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaStale);
        Assert.Single(autoResult.Diagnostics, d => d.Code == FormDiagnosticCode.ConformanceNotGuaranteed);
        Assert.DoesNotContain(autoResult.Diagnostics, d => d.Code is FormDiagnosticCode.XfaRemoved or FormDiagnosticCode.UsageRightsRemoved);
        using (var saved = PdfForm.Open(auto))
        {
            Assert.True(saved.IsXfaForm);
            Assert.True(Dict(saved, saved.Reader.Catalog.Get(Perms)).ContainsKey(UR3));
            Assert.Equal("Ada", saved.Text(W9Name).Value);
        }

        var rewrite = new PdfFormSaveOptions { Mode = SaveMode.FullRewrite };
        var (removed, removedResult) = Fill(w9, f => f.Text(W9Name).SetValue("Ada"), rewrite);
        Assert.Single(removedResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaRemoved);
        Assert.Single(removedResult.Diagnostics, d => d.Code == FormDiagnosticCode.UsageRightsRemoved);
        using (var saved = PdfForm.Open(removed))
        {
            Assert.False(saved.IsXfaForm);
            Assert.Null(saved.Reader.Catalog.Get(Perms));
            Assert.Equal("Ada", saved.Text(W9Name).Value);
        }

        var (kept, keptResult) = Fill(w9, f => f.Text(W9Name).SetValue("Ada"), new PdfFormSaveOptions { Mode = SaveMode.FullRewrite, KeepXfa = true });
        Assert.Single(keptResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaStale);
        using (var saved = PdfForm.Open(kept))
        {
            Assert.True(saved.IsXfaForm);
        }
    }

    // ---- PDF/A and PDF/UA -----------------------------------------------------------------------------------------

    [Fact]
    public void PdfA_ForcesEmbedded_AndDiagnoses()
    {
        var family = TextFamily("Charta Filler PdfA");
        var b = PdfA(attributeForm: true);
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        b.AddRawField("check", "/FT /Btn /V /Off /AS /Off /DA (/ZaDb 0 Tf 0 g)", [100, 600, 120, 620]);

        var (output, result) = Fill(
            b.Build(),
            f =>
            {
                f.Text("name").SetValue("ABC");
                f.CheckBox("check").Check();
            },
            new PdfFormSaveOptions { FallbackFonts = [family] });

        var conformance = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.ConformanceNotGuaranteed);
        Assert.Equal(FormDiagnosticSeverity.Warning, conformance.Severity);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);

        using var saved = PdfForm.Open(output);

        // The Helvetica text is drawn with an embedded font.
        var text = NormalAppearance(saved, saved.Text("name").Node.Widgets[0]);
        var font = (CosDictionary)saved.Reader.Resolve(Assert.Single(FontResources(saved, text)!.Entries).Value);
        Assert.Equal(CosNames.Type0, font.Get(CosNames.Subtype));
        Assert.DoesNotContain("/Helv", Content(saved, text), StringComparison.Ordinal);

        // The check mark is a path, with no font at all.
        var on = OnAppearance(saved, saved.CheckBox("check").Node.Widgets[0]);
        Assert.Empty(FontResources(saved, on)?.Entries ?? []);
        var content = Content(saved, on);
        Assert.DoesNotContain("Tf", content, StringComparison.Ordinal);
        Assert.Contains("\nS\n", content, StringComparison.Ordinal);
    }

    [Fact]
    public void PdfA_ElementForm_Detected()
    {
        var b = PdfA(attributeForm: false);
        b.AddRawField("check", "/FT /Btn /V /Off /AS /Off /DA (/ZaDb 0 Tf 0 g)", [100, 600, 120, 620]);

        var (output, result) = Fill(b.Build(), f => f.CheckBox("check").Check());

        Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.ConformanceNotGuaranteed);
        using var saved = PdfForm.Open(output);
        Assert.DoesNotContain("Tf", Content(saved, OnAppearance(saved, saved.CheckBox("check").Node.Widgets[0])), StringComparison.Ordinal);
    }

    [Fact]
    public void PdfUa_Diagnoses_ButKeepsStandardFonts()
    {
        var b = new TestFormBuilder().WithCatalogObject("Metadata", "<< /Type /Metadata /Subtype /XML >>", Xmp(
            "xmlns:pdfuaid=\"http://www.aiim.org/pdfua/ns/id/\"", "<pdfuaid:part>1</pdfuaid:part>"));
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");

        var (output, result) = Fill(b.Build(), f => f.Text("name").SetValue("Hi"));

        Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.ConformanceNotGuaranteed);
        using var saved = PdfForm.Open(output);
        Assert.Contains("/Helv 12 Tf", Content(saved, NormalAppearance(saved, saved.Text("name").Node.Widgets[0])), StringComparison.Ordinal);
    }

    [Fact]
    public void NoConformanceClaim_NoDiagnostic()
    {
        var b = new TestFormBuilder().WithCatalogObject("Metadata", "<< /Type /Metadata /Subtype /XML >>", Xmp(
            "xmlns:dc=\"http://purl.org/dc/elements/1.1/\"", "<dc:format>application/pdf</dc:format>"));
        b.AddTextField("name", Box);

        var (_, result) = Fill(b.Build(), f => f.Text("name").SetValue("Hi"));

        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.ConformanceNotGuaranteed);
    }

    [Theory]
    [InlineData("pdfaid:part=\"2\"", "", 2, null)]
    [InlineData("pdfaid:part='3'", "", 3, null)]
    [InlineData("", "<pdfaid:part>1</pdfaid:part>", 1, null)]
    [InlineData("", "<pdfuaid:part>1</pdfuaid:part>", null, 1)]
    [InlineData("pdfuaid:part=\"2\"", "<pdfaid:part>4</pdfaid:part>", 4, 2)]
    [InlineData("", "<dc:title>pdfaid:part</dc:title>", null, null)]
    public void ConformanceDetector_ReadsXmpParts(string attributes, string elements, int? pdfA, int? pdfUa)
    {
        var b = new TestFormBuilder().WithCatalogObject("Metadata", "<< /Type /Metadata /Subtype /XML >>", Xmp(
            "xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\" xmlns:pdfuaid=\"http://www.aiim.org/pdfua/ns/id/\" " + attributes, elements));
        using var form = PdfForm.Open(b.Build());

        var conformance = ConformanceDetector.Detect(form.Reader);

        Assert.Equal(pdfA, conformance.PdfAPart);
        Assert.Equal(pdfUa, conformance.PdfUaPart);
    }

    [Theory]
    [InlineData("4", false)] // check
    [InlineData("3", false)] // check (a19)
    [InlineData("8", false)] // cross
    [InlineData("l", true)] // circle
    [InlineData("u", true)] // diamond
    [InlineData("n", true)] // square
    [InlineData("H", true)] // star
    [InlineData("A", false)] // any other glyph: the check
    public void PdfA_VectorMarks_StayInsideTheBox(string code, bool filled)
    {
        var b = PdfA(attributeForm: true);
        b.AddRawField("check", $"/FT /Btn /V /Off /AS /Off /DA (/ZaDb 0 Tf 0 0 1 rg) /MK << /CA ({code}) >>", [100, 600, 124, 624]);

        var (output, _) = Fill(b.Build(), f => f.CheckBox("check").Check());

        using var saved = PdfForm.Open(output);
        var content = Content(saved, OnAppearance(saved, saved.CheckBox("check").Node.Widgets[0]));
        Assert.DoesNotContain("Tf", content, StringComparison.Ordinal);
        Assert.Contains(filled ? "0 0 1 rg" : "0 0 1 RG", content, StringComparison.Ordinal);
        Assert.Contains(filled ? "\nf\n" : "\nS\n", content, StringComparison.Ordinal);

        // Every coordinate of the mark (after the colour operator) lies inside the widget less the 1 pt padding.
        var mark = content[content.IndexOf(filled ? "0 0 1 rg" : "0 0 1 RG", StringComparison.Ordinal)..];
        foreach (var line in mark.Split('\n').Where(l => l.EndsWith(" m", StringComparison.Ordinal) || l.EndsWith(" l", StringComparison.Ordinal) || l.EndsWith(" c", StringComparison.Ordinal)))
        {
            var numbers = line.Split(' ')[..^1].Select(s => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Assert.All(numbers, n => Assert.InRange(n, 1 - 0.01, 23 + 0.01));
        }
    }

    [Fact]
    public void ForceEmbedded_ZapfDingbatsIsNeverHandedOut()
    {
        using var form = PdfForm.Open(new TestFormBuilder().Build());
        var fonts = new AppearanceFontProvider(form.Reader, form.Tree, form.FontCache, null, []) { ForceEmbedded = true };

        Assert.Throws<InvalidOperationException>(() => fonts.ZapfDingbats);
    }

    [PythonFact]
    public void PdfA_VectorCheck_RendersInk()
    {
        var b = PdfA(attributeForm: true);
        b.AddRawField("check", "/FT /Btn /V /Off /AS /Off /DA (/ZaDb 0 Tf 0 g)", [100, 600, 124, 624]);
        b.AddRawField("radio", "/FT /Btn /V /Off /AS /Off /DA (/ZaDb 0 Tf 0 g) /MK << /CA (l) >>", [200, 600, 224, 624]);

        var (output, _) = Fill(b.Build(), f =>
        {
            f.CheckBox("check").Check();
            f.CheckBox("radio").Check();
        });

        var path = CheckForms.Keep("pdfa-vector-marks.pdf", output);
        Assert.True(CheckForms.Ink(path, 0, [102, 602, 122, 622]) > 0.02);
        Assert.True(CheckForms.Ink(path, 0, [202, 602, 222, 622]) > 0.1);
    }

    // ---- NeedAppearances and encryption ---------------------------------------------------------------------------

    [Fact]
    public void ClearNeedAppearances_Option()
    {
        var b = new TestFormBuilder { NeedAppearances = true };
        b.AddTextField("name", Box);
        var original = b.Build();

        var (kept, _) = Fill(original, f => f.Text("name").SetValue("Ada"));
        using (var saved = PdfForm.Open(kept))
        {
            Assert.Equal(CosBoolean.True, saved.Reader.Resolve(saved.Tree.AcroForm!.Get(NeedAppearances)!));
        }

        var (cleared, _) = Fill(original, f => f.Text("name").SetValue("Ada"), new PdfFormSaveOptions { ClearNeedAppearances = true });
        using (var saved = PdfForm.Open(cleared))
        {
            Assert.Null(saved.Tree.AcroForm!.Get(NeedAppearances));
        }
    }

    [Theory]
    [InlineData(SaveMode.Auto)]
    [InlineData(SaveMode.Incremental)]
    public void Encrypted_StaysEncrypted_AfterFill(SaveMode mode)
    {
        var b = new TestFormBuilder().WithEncryptionFrom(Fixture(Path.Combine("Reading", "enc-aes-128.pdf")), "user");
        b.AddTextField("name", Box);
        var original = b.Build();

        using var form = PdfForm.Open(original, new PdfFormOpenOptions { Password = "user" });
        form.Text("name").SetValue("Ağrı Dağı");
        using var output = new MemoryStream();
        var result = form.Save(output, new PdfFormSaveOptions { Mode = mode });

        Assert.Equal(mode == SaveMode.Auto ? SaveMode.FullRewrite : SaveMode.Incremental, result.UsedMode);
        Assert.Throws<PdfFormPasswordException>(() => PdfForm.Open(output.ToArray()));
        using var saved = PdfForm.Open(output.ToArray(), new PdfFormOpenOptions { Password = "user" });
        Assert.True(saved.IsEncrypted);
        Assert.Equal("Ağrı Dağı", saved.Text("name").Value);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private static byte[] Fixture(string relative) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", relative));

    private static (byte[] Output, FormSaveResult Result) Fill(byte[] pdf, Action<PdfForm> fill, PdfFormSaveOptions? options = null)
    {
        using var form = PdfForm.Open(pdf);
        fill(form);
        using var output = new MemoryStream();
        var result = form.Save(output, options);
        return (output.ToArray(), result);
    }

    private static byte[] SaveBytes(PdfForm form, PdfFormSaveOptions? options, out FormSaveResult result)
    {
        using var output = new MemoryStream();
        result = form.Save(output, options);
        return output.ToArray();
    }

    /// <summary>
    /// The save-scoped edits left the session's graph alone: the catalog and /AcroForm objects are not marked changed,
    /// and /AcroForm still has every entry the builder wrote.
    /// </summary>
    private static void AssertSessionUntouched(PdfForm form)
    {
        var changed = form.Reader.ChangedObjects;
        Assert.DoesNotContain(form.Reader.CatalogReference!, changed);
        if (form.Reader.Catalog.Get(CosName.Get("AcroForm")) is CosReference acroForm)
        {
            Assert.DoesNotContain(acroForm, changed);
        }
    }

    internal static bool StartsWith(byte[] output, byte[] original) =>
        output.Length >= original.Length && output.AsSpan(0, original.Length).SequenceEqual(original);

    /// <summary>The file with a wrong startxref offset, so the reader rebuilds the cross-reference (no incremental save).</summary>
    internal static byte[] BreakStartXref(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var at = text.LastIndexOf("startxref\n", StringComparison.Ordinal) + "startxref\n".Length;
        return Encoding.Latin1.GetBytes(text[..at] + "7" + text[text.IndexOf('\n', at)..]);
    }

    /// <summary>An XMP packet whose rdf:Description has <paramref name="attributes"/> and <paramref name="elements"/>.</summary>
    private static byte[] Xmp(string attributes, string elements) => Encoding.UTF8.GetBytes(
        "<?xpacket begin=\"﻿\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n"
        + "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
        + $"<rdf:Description rdf:about=\"\" {attributes}>{elements}</rdf:Description>"
        + "</rdf:RDF></x:xmpmeta>\n<?xpacket end=\"w\"?>");

    /// <summary>A builder whose catalog /Metadata declares PDF/A-2B, in the attribute or the element form.</summary>
    private static TestFormBuilder PdfA(bool attributeForm) =>
        new TestFormBuilder().WithCatalogObject("Metadata", "<< /Type /Metadata /Subtype /XML >>", attributeForm
            ? Xmp("xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\" pdfaid:part=\"2\" pdfaid:conformance=\"B\"", string.Empty)
            : Xmp("xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\"", "<pdfaid:part>2</pdfaid:part><pdfaid:conformance>B</pdfaid:conformance>"));

    /// <summary>Registers the synthetic font (it has 'A', 'B' and 'C') under <paramref name="family"/>.</summary>
    private static string TextFamily(string family)
    {
        FontManager.RegisterFont(SyntheticFont.Build('A', familyName: family));
        return family;
    }

    private static CosDictionary Dict(PdfForm form, CosValue? value) => Assert.IsType<CosDictionary>(form.Reader.Resolve(value!));

    private static CosStream NormalAppearance(PdfForm form, WidgetInfo widget) =>
        (CosStream)form.Reader.Resolve(Dict(form, widget.Dict.Get(FieldKeys.AP)).Get(N)!);

    private static CosStream OnAppearance(PdfForm form, WidgetInfo widget) =>
        (CosStream)form.Reader.Resolve(Dict(form, Dict(form, widget.Dict.Get(FieldKeys.AP)).Get(N)).Get(Yes)!);

    /// <summary>The appearance's /Resources /Font, or null when it has none.</summary>
    private static CosDictionary? FontResources(PdfForm form, CosStream ap)
    {
        if (ap.Dictionary.Get(CosNames.Resources) is not { } raw || form.Reader.Resolve(raw) is not CosDictionary resources)
        {
            return null;
        }

        return resources.Get(CosNames.Font) is { } fonts ? form.Reader.Resolve(fonts) as CosDictionary : null;
    }

    private static string Content(PdfForm form, CosStream stream) => Encoding.Latin1.GetString(form.Reader.DecodeStream(stream));
}
