using Xunit;

namespace Charta.PDFFiller.Tests;

public class FormDiagnosticTests
{
    /// <summary>Every code with its severity, copied from the locked severity mapping. A new enum member fails the count test.</summary>
    private static readonly Dictionary<FormDiagnosticCode, FormDiagnosticSeverity> Expected = new()
    {
        [FormDiagnosticCode.MissingGlyph] = FormDiagnosticSeverity.Error,
        [FormDiagnosticCode.SignatureInvalidated] = FormDiagnosticSeverity.Error,
        [FormDiagnosticCode.UsageRightsRemoved] = FormDiagnosticSeverity.Error,
        [FormDiagnosticCode.ChangeNotPermittedBySignature] = FormDiagnosticSeverity.Error,
        [FormDiagnosticCode.XfaOnlyFormUnsupported] = FormDiagnosticSeverity.Error,

        [FormDiagnosticCode.FileRepaired] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.ObjectSkipped] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.ValueExceedsMaxLen] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.CombIgnored] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.RichTextRemoved] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.FontEmbeddingRestricted] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.FallbackNotEditable] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.AppearanceOverflow] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.XfaRemoved] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.XfaStale] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.ConformanceNotGuaranteed] = FormDiagnosticSeverity.Warning,
        [FormDiagnosticCode.IncrementalNotPossible] = FormDiagnosticSeverity.Warning,

        [FormDiagnosticCode.FontSubstituted] = FormDiagnosticSeverity.Info,
        [FormDiagnosticCode.AppearanceSkipped] = FormDiagnosticSeverity.Info,
        [FormDiagnosticCode.NeedAppearancesKept] = FormDiagnosticSeverity.Info,
    };

    [Fact]
    public void SeverityTable_CoversEveryCode()
    {
        // A new FormDiagnosticCode must be added to the table above (with a deliberate severity).
        Assert.Equal(Enum.GetValues<FormDiagnosticCode>().Length, Expected.Count);
    }

    [Fact]
    public void Severity_MatchesTheLockedMappingForEveryCode()
    {
        foreach (var code in Enum.GetValues<FormDiagnosticCode>())
        {
            Assert.True(Expected.TryGetValue(code, out var severity), $"{code} is missing from the expected table");
            Assert.Equal(severity, FormDiagnosticSeverities.For(code));
            Assert.Equal(severity, new FormDiagnostic(code, null, "m").Severity);
        }
    }

    [Fact]
    public void ToString_WithoutField_OmitsTheBrackets()
    {
        var diagnostic = new FormDiagnostic(FormDiagnosticCode.FileRepaired, null, "Cross-reference rebuilt.");
        Assert.Equal("Warning FileRepaired: Cross-reference rebuilt.", diagnostic.ToString());
    }

    [Fact]
    public void ToString_WithField_IncludesTheName()
    {
        var diagnostic = new FormDiagnostic(FormDiagnosticCode.MissingGlyph, "a.b", "No glyph for U+0131.");
        Assert.Equal("Error MissingGlyph [a.b]: No glyph for U+0131.", diagnostic.ToString());
        Assert.Equal("a.b", diagnostic.FieldName);
        Assert.Equal(FormDiagnosticCode.MissingGlyph, diagnostic.Code);
    }

    [Fact]
    public void FormSaveResult_ExposesWhatItWasBuiltWith()
    {
        var diagnostics = new[] { new FormDiagnostic(FormDiagnosticCode.FontSubstituted, "f", "Fallback used.") };
        var result = new FormSaveResult(SaveMode.Incremental, diagnostics);
        Assert.Equal(SaveMode.Incremental, result.UsedMode);
        Assert.Same(diagnostics, result.Diagnostics);
    }
}
