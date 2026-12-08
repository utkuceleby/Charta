using Charta.PDFFiller.Saving;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// The save mode is decided in one place (<see cref="SaveModeSelector.Select"/>), for every reason an incremental update
/// is not possible: a rebuilt cross-reference, or a /Root and /AcroForm that are both direct dictionaries.
/// </summary>
public class SaveModeDecisionTests
{
    private static readonly double[] Box = [50, 700, 250, 720];

    private static byte[] DirectCatalogForm(bool signed)
    {
        var b = new TestFormBuilder { DirectRoot = true, DirectAcroForm = true };
        b.AddTextField("t", Box, da: "/Helv 12 Tf 0 g");
        if (signed)
        {
            b.AddSignatureField("sig", [50, 600, 250, 640], signed: true);
        }

        return b.Build();
    }

    [Fact]
    public void Coordinator_DirectCatalog_ExplicitIncremental_Throws()
    {
        using var form = PdfForm.Open(DirectCatalogForm(signed: false));
        form.Text("t").SetValue("x");

        var coordinator = new SaveCoordinator(form, new PdfFormSaveOptions { Mode = SaveMode.Incremental });
        var error = Assert.Throws<InvalidOperationException>(() => coordinator.Save());

        Assert.Contains("direct dictionaries", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Coordinator_DirectCatalog_AutoOnProtected_RewritesWithIncrementalNotPossible()
    {
        using var form = PdfForm.Open(DirectCatalogForm(signed: true));
        form.Text("t").SetValue("x");

        var (_, result) = new SaveCoordinator(form, new PdfFormSaveOptions()).Save();

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        var note = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.IncrementalNotPossible);
        Assert.Contains("direct dictionaries", note.Message, StringComparison.Ordinal);
        Assert.Contains(result.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_NamesTheBlockerItWasGiven(bool directCatalog)
    {
        var blocker = directCatalog ? IncrementalBlocker.DirectCatalog : IncrementalBlocker.RebuiltXref;
        using var form = PdfForm.Open(DirectCatalogForm(signed: true));
        var diagnostics = new List<FormDiagnostic>();

        var thrown = Assert.Throws<InvalidOperationException>(() => SaveModeSelector.Select(SaveMode.Incremental, form.Protection, blocker, diagnostics));
        Assert.Equal(blocker.ThrowMessage, thrown.Message);

        Assert.Equal(SaveMode.FullRewrite, SaveModeSelector.Select(SaveMode.Auto, form.Protection, blocker, diagnostics));
        var note = Assert.Single(diagnostics, d => d.Code == FormDiagnosticCode.IncrementalNotPossible);
        Assert.Contains(directCatalog ? "direct dictionaries" : "cross-reference was rebuilt", note.Message, StringComparison.Ordinal);

        diagnostics.Clear();
        Assert.Equal(SaveMode.Incremental, SaveModeSelector.Select(SaveMode.Auto, form.Protection, null, diagnostics));
        Assert.DoesNotContain(diagnostics, d => d.Code == FormDiagnosticCode.IncrementalNotPossible);
    }
}
