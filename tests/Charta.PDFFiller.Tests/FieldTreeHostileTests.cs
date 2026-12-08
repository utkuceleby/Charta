using System.Diagnostics;
using System.Globalization;
using System.Text;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Hostile or malformed field structures must give diagnostics (never silence, never a crash) and
/// a deep /Kids chain must not cost quadratic memory or time.
/// </summary>
public class FieldTreeHostileTests
{
    /// <summary>
    /// Writes a classic-xref PDF with object 1 = catalog, 2 = pages, 3 = one page, 4 = the AcroForm (<paramref name="acroFormBody"/>)
    /// and the objects 5, 6, 7 ... from <paramref name="nodeBodies"/>.
    /// </summary>
    private static byte[] BuildRaw(string acroFormBody, IEnumerable<string> nodeBodies)
    {
        var bodies = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << >> >>",
            acroFormBody,
        };
        bodies.AddRange(nodeBodies);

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

    private static PdfForm Open(string acroFormBody, params string[] nodes) => PdfForm.Open(BuildRaw(acroFormBody, nodes));

    [Fact]
    public void DeepKidsChain_IsCapped_WithDiagnostic_AndStaysFast()
    {
        const int Depth = 50_000;
        IEnumerable<string> Chain()
        {
            for (var i = 0; i < Depth; i++)
            {
                yield return $"<< /T (n) /Kids [{i + 6} 0 R] >>";
            }

            yield return "<< /T (leaf) /FT /Tx /Rect [0 0 10 10] >>";
        }

        var bytes = BuildRaw("<< /Fields [5 0 R] >>", Chain());
        var clock = Stopwatch.StartNew();
        using var form = PdfForm.Open(bytes);
        clock.Stop();

        Assert.Empty(form.Fields);
        var skipped = Assert.Single(form.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped);
        Assert.Contains("deep", skipped.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    [Fact]
    public void ChainWithinTheCap_Works()
    {
        const int Depth = 200;
        var nodes = new List<string>();
        for (var i = 0; i < Depth; i++)
        {
            nodes.Add($"<< /T (n) /FT /Tx /Kids [{i + 6} 0 R] >>");
        }

        nodes.Add("<< /T (leaf) /Rect [0 0 10 10] >>");
        using var form = PdfForm.Open(BuildRaw("<< /Fields [5 0 R] >>", nodes));

        var field = Assert.Single(form.Fields);
        Assert.Equal(string.Join('.', Enumerable.Repeat("n", Depth)) + ".leaf", field.FullName);
        Assert.Equal(FormFieldKind.Text, field.Kind);
        Assert.Empty(form.Diagnostics);
    }

    [Fact]
    public void KidsEntryThatIsNotADictionary_GivesDiagnostic()
    {
        using var form = Open("<< /Fields [5 0 R] >>", "<< /T (a) /FT /Tx /Rect [0 0 1 1] /Kids [42 (text)] >>");

        Assert.Equal("a", Assert.Single(form.Fields).FullName);
        var d = Assert.Single(form.Diagnostics);
        Assert.Equal(FormDiagnosticCode.ObjectSkipped, d.Code);
        Assert.Equal("a", d.FieldName);
        Assert.Contains("2 /Kids entries", d.Message);
    }

    [Fact]
    public void KidsThatIsNotAnArray_GivesDiagnostic()
    {
        using var form = Open("<< /Fields [5 0 R] >>", "<< /T (a) /FT /Tx /Rect [0 0 1 1] /Kids 7 >>");

        Assert.Equal("a", Assert.Single(form.Fields).FullName);
        var d = Assert.Single(form.Diagnostics);
        Assert.Equal(FormDiagnosticCode.ObjectSkipped, d.Code);
        Assert.Equal("a", d.FieldName);
    }

    [Fact]
    public void FieldsThatIsNotAnArray_GivesDiagnostic()
    {
        using var form = Open("<< /Fields 5 >>", "<< /T (a) /FT /Tx /Rect [0 0 1 1] >>");

        Assert.Empty(form.Fields);
        var d = Assert.Single(form.Diagnostics);
        Assert.Equal(FormDiagnosticCode.ObjectSkipped, d.Code);
        Assert.Null(d.FieldName);
    }

    [Fact]
    public void MixedKids_WidgetKidsAndOwnWidgetAreIgnored_WithDiagnostics()
    {
        // m has a field kid (x) and a widget kid, and is itself a merged widget: it is non-terminal, so the widgets are ignored (§12.7.4.1).
        using var form = Open(
            "<< /Fields [5 0 R] >>",
            "<< /T (m) /FT /Tx /Rect [0 0 5 5] /Kids [6 0 R 7 0 R] >>",
            "<< /T (x) /Parent 5 0 R /Rect [0 0 1 1] >>",
            "<< /Parent 5 0 R /Subtype /Widget /Rect [0 0 2 2] >>");

        var field = Assert.Single(form.Fields);
        Assert.Equal("m.x", field.FullName);
        Assert.Equal(2, form.Diagnostics.Count(d => d.Code == FormDiagnosticCode.ObjectSkipped && d.FieldName == "m"));
    }

    [Fact]
    public void NameThatIsNotAString_GivesDiagnostic_AndIsTreatedAsNameless()
    {
        using var form = Open("<< /Fields [5 0 R] >>", "<< /T 5 /FT /Tx /Rect [0 0 1 1] >>");

        var field = Assert.Single(form.Fields);
        Assert.Equal(string.Empty, field.PartialName);
        Assert.Equal(FormDiagnosticCode.ObjectSkipped, Assert.Single(form.Diagnostics).Code);
    }

    [Fact]
    public void DuplicateFullNames_FirstWinsForLookup_LaterOnesStayAndAreReported()
    {
        using var form = Open(
            "<< /Fields [5 0 R 6 0 R] >>",
            "<< /T (dup) /FT /Tx /V (first) /Rect [0 0 1 1] >>",
            "<< /T (dup) /FT /Tx /V (second) /Rect [0 0 1 1] >>");

        Assert.Equal(2, form.Fields.Count);
        Assert.Equal("first", form.Text("dup").Value);
        Assert.True(form.TryGetField("dup", out var found));
        Assert.Same(form.Fields[0], found);
        var d = Assert.Single(form.Diagnostics);
        Assert.Equal(FormDiagnosticCode.ObjectSkipped, d.Code);
        Assert.Equal("dup", d.FieldName);
    }

    [Fact]
    public void HugePartialName_ParentWithManyKids_IsSkippedWithItsSubtree_InBoundedTime()
    {
        // A parent /T far over the 32,768-character cap, with many kids, must not cost a full name per
        // kid. The node and its subtree are skipped with one diagnostic that names the parent ("top").
        const int Kids = 2_000;
        var huge = new string('a', 100_000);
        var nodes = new List<string>
        {
            "<< /T (top) /Kids [6 0 R] >>", // 5
            $"<< /T ({huge}) /Parent 5 0 R /Kids [{string.Join(' ', Enumerable.Range(8, Kids).Select(n => $"{n} 0 R"))}] >>", // 6
            "<< /T (sibling) /FT /Tx /Rect [0 0 1 1] >>", // 7
        };
        for (var i = 0; i < Kids; i++)
        {
            nodes.Add("<< /T (k) /FT /Tx /Parent 6 0 R /Rect [0 0 1 1] >>");
        }

        var bytes = BuildRaw("<< /Fields [5 0 R 7 0 R] >>", nodes);
        var clock = Stopwatch.StartNew();
        using var form = PdfForm.Open(bytes);
        clock.Stop();

        Assert.Equal("sibling", Assert.Single(form.Fields).FullName);
        var skipped = Assert.Single(form.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped);
        Assert.Equal("top", skipped.FieldName);
        Assert.Contains("partial name", skipped.Message, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    [Fact]
    public void FullNameOverTheCap_SkipsTheField_WithATruncatedParentName()
    {
        // Three partial names of 30,000 characters each are under the partial cap, but the full name (90,002) is over
        // the 65,536 cap: the field is skipped, and the diagnostic names the parent truncated.
        var part = new string('p', 30_000);
        using var form = Open(
            "<< /Fields [5 0 R] >>",
            $"<< /T ({part}) /Kids [6 0 R] >>",
            $"<< /T ({part}) /Parent 5 0 R /Kids [7 0 R] >>",
            $"<< /T ({part}) /FT /Tx /Parent 6 0 R /Rect [0 0 1 1] >>");

        Assert.Empty(form.Fields);
        var skipped = Assert.Single(form.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped);
        Assert.Contains("full name", skipped.Message, StringComparison.Ordinal);
        Assert.NotNull(skipped.FieldName);
        Assert.True(skipped.FieldName!.Length < 1_000, $"field name of {skipped.FieldName.Length} characters");
        Assert.StartsWith("ppp", skipped.FieldName, StringComparison.Ordinal);
    }

    [Fact]
    public void NamesJustUnderTheCaps_ManyKids_StopAtTheNameBudget_InBoundedTime()
    {
        // A parent /T just under the partial cap with many kids: each kid's full name is legal, but together they would
        // cost gigabytes. The walk stops at the total name budget with one diagnostic.
        const int Kids = 1_000;
        var nodes = new List<string>
        {
            $"<< /T ({new string('n', 32_000)}) /Kids [{string.Join(' ', Enumerable.Range(6, Kids).Select(n => $"{n} 0 R"))}] >>", // 5
        };
        for (var i = 0; i < Kids; i++)
        {
            nodes.Add($"<< /T (k{i}) /FT /Tx /Parent 5 0 R /Rect [0 0 1 1] >>");
        }

        var bytes = BuildRaw("<< /Fields [5 0 R] >>", nodes);
        var clock = Stopwatch.StartNew();
        using var form = PdfForm.Open(bytes);
        clock.Stop();

        Assert.InRange(form.Fields.Count, 1, Kids - 1);
        var skipped = Assert.Single(form.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped);
        Assert.Contains("budget", skipped.Message, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    [Fact]
    public void RepeatedVisit_DoesNotAllocateFullNameWork()
    {
        // The same field listed twice: one field, one diagnostic, and no failure.
        using var form = Open("<< /Fields [5 0 R 5 0 R] >>", "<< /T (a) /FT /Tx /Rect [0 0 1 1] >>");

        Assert.Single(form.Fields);
        Assert.Single(form.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped);
    }
}
