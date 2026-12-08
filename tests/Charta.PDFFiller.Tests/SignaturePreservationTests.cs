using Charta.PDFFiller.Saving;
using Charta.PDFFiller.Tests.Signing;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// A save never invalidates a signature it could keep, checked against real signatures. A form signed with a real CMS (<see cref="FixtureSigner"/>) and the
/// IRS W-9's Adobe usage-rights signature are checked cryptographically over their /ByteRange (<see cref="SignatureVerifier"/>),
/// before and after a fill, so "the signature still verifies" and "the diagnostic is truthful" are tested, not assumed.
/// </summary>
public class SignaturePreservationTests
{
    private static readonly double[] Box = [50, 700, 250, 720];
    private static readonly double[] Box2 = [50, 650, 250, 670];
    private static readonly double[] SigBox = [300, 100, 400, 130];

    private static byte[] BuildSigned()
    {
        var b = new TestFormBuilder().SignWithRealSignature(FixtureSigner.Signer);
        b.AddTextField("name", Box, value: "before");
        b.AddTextField("city", Box2);
        b.AddSignatureField("sig", SigBox, signed: true);
        return b.Build();
    }

    [Fact]
    public void RealSignedForm_VerifiesBeforeFill()
    {
        var pdf = BuildSigned();

        var result = SignatureVerifier.Verify(pdf, 0);

        Assert.True(result.CoversWholeRevision);
        Assert.True(result.CryptoValid);
        Assert.Equal(pdf.Length, result.RevisionEnd);
    }

    [Fact]
    public void Verifier_RejectsTamperedBytes()
    {
        var pdf = BuildSigned();
        var tampered = (byte[])pdf.Clone();
        var at = System.Text.Encoding.Latin1.GetString(tampered).IndexOf("/Type /Catalog", StringComparison.Ordinal);
        Assert.True(at >= 0, "the catalog marker is in the built file");
        tampered[at + 1] ^= 0x20; // a covered byte

        var result = SignatureVerifier.Verify(tampered, 0);

        Assert.True(result.CoversWholeRevision);
        Assert.False(result.CryptoValid);
        Assert.Equal("signature", result.CryptoFailure);
    }

    [Fact]
    public void RealSignedForm_FillAuto_OriginalSignatureStillVerifies()
    {
        var original = BuildSigned();

        using var form = PdfForm.Open(original);
        Assert.True(form.IsSigned);
        ((TextField)form.Fields.Single(f => f.FullName == "name")).SetValue("after");
        ((TextField)form.Fields.Single(f => f.FullName == "city")).SetValue("Istanbul");
        using var output = new MemoryStream();
        var saved = form.Save(output);
        var bytes = output.ToArray();

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        Assert.True(SaveTests.StartsWith(bytes, original), "the signed revision is a byte-identical prefix");
        Assert.True(bytes.Length > original.Length);

        var verified = SignatureVerifier.Verify(bytes, 0);
        Assert.True(verified.CoversWholeRevision);
        Assert.Equal(original.Length, verified.RevisionEnd);
        Assert.True(verified.CryptoValid, "the original signature still verifies over its /ByteRange");

        using var reopened = PdfForm.Open(bytes);
        Assert.Equal("after", reopened.Fields.Single(f => f.FullName == "name").Value);
        Assert.Equal("Istanbul", reopened.Fields.Single(f => f.FullName == "city").Value);
        Assert.True(reopened.IsSigned);
    }

    [Fact]
    public void IrsW9_UsageRightsSignature_StructureHolds_AfterFill()
    {
        // The platform-independent part of the W-9 check: the usage-rights signature still covers exactly its revision.
        var w9 = ReadW9();
        var before = SignatureVerifier.Verify(w9, 0);
        Assert.True(before.GapIsContents);
        Assert.True(before.CoversWholeRevision, "the UR3 /ByteRange ends at the first revision's %%EOF");

        var bytes = FillW9(w9, out var saved);

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        Assert.True(SaveTests.StartsWith(bytes, w9));
        var after = SignatureVerifier.Verify(bytes, 0);
        Assert.True(after.GapIsContents);
        Assert.True(after.CoversWholeRevision);
        Assert.Equal(before.RevisionEnd, after.RevisionEnd);
    }

    /// <summary>The Adobe CMS of the W-9 is legacy; a non-Windows platform may refuse its algorithms (skipped with that reason, the structure test above still runs).</summary>
    [W9CryptoFact]
    public void IrsW9_UsageRightsSignature_StillVerifiesAfterFill()
    {
        var w9 = ReadW9();
        var before = SignatureVerifier.Verify(w9, 0);
        Assert.True(before.CoversWholeRevision);
        Assert.True(before.CryptoValid, "the Adobe CMS verifies over its ranges (signature only, no chain): " + before.CryptoFailure);

        var bytes = FillW9(w9, out var saved);

        Assert.Equal(SaveMode.Incremental, saved.UsedMode);
        Assert.DoesNotContain(saved.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        Assert.True(SaveTests.StartsWith(bytes, w9));
        var after = SignatureVerifier.Verify(bytes, 0);
        Assert.True(after.CoversWholeRevision);
        Assert.Equal(before.RevisionEnd, after.RevisionEnd);
        Assert.True(after.CryptoValid, "the usage-rights signature still verifies after the fill: " + after.CryptoFailure);
    }

    internal static byte[] ReadW9() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", "Reading", "irs-fw9.pdf"));

    private static byte[] FillW9(byte[] w9, out FormSaveResult saved)
    {
        using var form = PdfForm.Open(w9);
        form.Fields.OfType<TextField>().First(f => !f.IsReadOnly).SetValue("Charta");
        using var output = new MemoryStream();
        saved = form.Save(output);
        return output.ToArray();
    }

    [Fact]
    public void RealSignedForm_FullRewrite_SignatureNoLongerVerifies_AndDiagnosed()
    {
        var original = BuildSigned();

        using var form = PdfForm.Open(original);
        ((TextField)form.Fields.Single(f => f.FullName == "name")).SetValue("after");
        using var output = new MemoryStream();
        var saved = form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });
        var bytes = output.ToArray();

        // The Error diagnostic is truthful: the rewritten file no longer carries a valid signature over any whole revision.
        Assert.Contains(saved.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated && d.Severity == FormDiagnosticSeverity.Error);
        var verified = SignatureVerifier.Verify(bytes, 0);
        Assert.False(verified.CoversWholeRevision, "the old /ByteRange no longer describes a whole revision of the rewritten file");
        Assert.False(verified.CryptoValid, "the old ranges applied to the rewritten bytes no longer hash to what was signed");
        // The CMS check really ran (the original /Contents was found and decoded) and failed on the signature itself.
        Assert.Equal("signature", verified.CryptoFailure);
    }

    // ---- The verifier says no: each way a /ByteRange can fail to protect a revision ---------------------------------

    [Fact]
    public void Verifier_RangeShortenedByOne_NoLongerCoversRevision()
    {
        var pdf = PatchByteRange(BuildSigned(), (a, b, c) => (a, b, c - 1));

        var result = SignatureVerifier.Verify(pdf, 0);

        Assert.True(result.GapIsContents);
        Assert.False(result.CoversWholeRevision);
        Assert.False(result.CryptoValid, "a different covered range is a different digest");
        Assert.Equal("signature", result.CryptoFailure);
    }

    [Fact]
    public void Verifier_GapShiftedByOne_IsNotTheContentsString()
    {
        var pdf = PatchByteRange(BuildSigned(), (a, b, c) => (a + 1, b, c));

        var result = SignatureVerifier.Verify(pdf, 0);

        Assert.False(result.GapIsContents, "the gap then starts inside the hex string, after the opening bracket");
        Assert.False(result.CoversWholeRevision);
        Assert.False(result.CryptoValid);
        Assert.Equal("signature", result.CryptoFailure);
    }

    [Fact]
    public void Verifier_RangeBeyondRevisionEnd_IsNotTheWholeRevision()
    {
        var original = BuildSigned();
        byte[] pdf = [.. original, (byte)'\n'];
        pdf = PatchByteRange(pdf, (a, b, c) => (a, b, c + 1)); // b + c is now one byte past the %%EOF line

        var result = SignatureVerifier.Verify(pdf, 0);

        Assert.True(result.GapIsContents);
        Assert.Equal(original.Length, result.RevisionEnd);
        Assert.False(result.CoversWholeRevision);
        Assert.False(result.CryptoValid);
    }

    [Fact]
    public void Verifier_RangeExtendedOverLaterRevision_IsNotTheSignedRevision()
    {
        // A fill appended a revision; stretching the signature's range to the new end of file is not "the revision it signed".
        var original = BuildSigned();
        using var form = PdfForm.Open(original);
        ((TextField)form.Fields.Single(f => f.FullName == "name")).SetValue("after");
        using var output = new MemoryStream();
        form.Save(output);
        var filled = output.ToArray();
        var stretched = PatchByteRange(filled, (a, b, c) => (a, b, filled.Length - b));

        var result = SignatureVerifier.Verify(stretched, 0);

        Assert.True(result.GapIsContents);
        Assert.Equal(original.Length, result.RevisionEnd);
        Assert.False(result.CoversWholeRevision);
        Assert.False(result.CryptoValid);
    }

    [Fact]
    public void Verifier_RangeBeyondFile_DoesNotThrow()
    {
        var pdf = PatchByteRange(BuildSigned(), (a, b, c) => (a, b, c + 5000));

        var result = SignatureVerifier.Verify(pdf, 0);

        Assert.False(result.GapIsContents);
        Assert.False(result.CoversWholeRevision);
        Assert.False(result.CryptoValid);
    }

    /// <summary>Rewrites the first /ByteRange in place (same width, so nothing else moves).</summary>
    private static byte[] PatchByteRange(byte[] pdf, Func<long, long, long, (long A, long B, long C)> change)
    {
        var text = System.Text.Encoding.Latin1.GetString(pdf);
        var m = System.Text.RegularExpressions.Regex.Match(text, @"/ByteRange \[0 (\d{10}) (\d{10}) (\d{10})\]");
        Assert.True(m.Success, "the file has a fixed-width /ByteRange");
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var (a, b, c) = change(long.Parse(m.Groups[1].Value, inv), long.Parse(m.Groups[2].Value, inv), long.Parse(m.Groups[3].Value, inv));
        var patched = string.Create(inv, $"/ByteRange [0 {a:D10} {b:D10} {c:D10}]");
        Assert.Equal(m.Length, patched.Length);
        var copy = (byte[])pdf.Clone();
        System.Text.Encoding.Latin1.GetBytes(patched).CopyTo(copy, m.Index);
        return copy;
    }

    [Fact]
    public void RealSignature_InEncryptedForm_Verifies()
    {
        // /Contents and /ByteRange are never encrypted (ISO 32000-2 section 7.6.2); the signature covers the final bytes.
        var encrypted = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", "enc-rc4-128-fillin.pdf"));
        var b = new TestFormBuilder().WithEncryptionFrom(encrypted, "user").SignWithRealSignature(FixtureSigner.Signer);
        b.AddTextField("name", Box, value: "secret");
        b.AddSignatureField("sig", SigBox, signed: true);
        var pdf = b.Build();

        var result = SignatureVerifier.Verify(pdf, 0);

        Assert.True(result.CoversWholeRevision);
        Assert.True(result.CryptoValid);
        using var form = PdfForm.Open(pdf, new PdfFormOpenOptions { Password = "user" });
        Assert.Equal("secret", form.Fields.Single(f => f.FullName == "name").Value);
    }
}
