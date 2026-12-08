using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.Fonts;
using Charta.PDFFiller.Appearance;
using Charta.PDFFiller.Model;
using Charta.Reading;
using Charta.Smoke;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Text-field appearances (ISO 32000-2 §12.7.4.3, §12.5.5), the font provider and its fallback, and
/// the minimal save. Every test saves through <see cref="PdfForm.Save(Stream, PdfFormSaveOptions?)"/> and reads the
/// result back with a fresh <see cref="PdfForm"/>; the Python tests also read it with pypdf and render it with pdfium.
/// </summary>
public class TextAppearanceTests
{
    /// <summary>WinAnsi has none of ğ, ı, İ, Ş.</summary>
    private const string Turkish = "Ağrı Dağı İş Şubesi";

    private static readonly double[] Box = [72, 700, 372, 724];
    private static readonly CosName N = CosName.Get("N");
    private static readonly CosName DR = CosName.Get("DR");
    private static readonly CosName BBox = CosName.Get("BBox");
    private static readonly CosName Matrix = CosName.Get("Matrix");
    private static readonly CosName FontFile2 = CosName.Get("FontFile2");

    // ---- DA parsing -------------------------------------------------------------------------------------------------

    [Fact]
    public void PerRunFallback_WhenNoSingleFontCoversAll()
    {
        // ğ is only in one fallback face and İ only in another, so no face draws the whole value: per run, A stays in
        // Helvetica, ğ and İ take their faces; nothing is missing.
        var withG = RegisterSynthetic("Charta Filler PerRun G", '\u011F');
        var withI = RegisterSynthetic("Charta Filler PerRun I", '\u0130');
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");

        var (output, result) = Fill(b, f => f.Text("name").SetValue("Ağİ"), new PdfFormSaveOptions { FallbackFonts = [withG, withI] });

        using var form = PdfForm.Open(output);
        Assert.Equal(2, AddedType0Fonts(form).Count);
        var content = Content(form, NormalAppearance(form, Widget(form, "name")));
        Assert.Contains("/Helv 12 Tf\n(A) Tj\n/ChartaF1 12 Tf\n<0001> Tj\n/ChartaF2 12 Tf\n<0001> Tj", content, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
        Assert.StartsWith("/ChartaF1 12 Tf", form.Text("name").Node.DA, StringComparison.Ordinal);
    }

    [Fact]
    public void Refill_AfterReopen_ToUnicodeHasNewCharacter()
    {
        // The first save embeds the fallback in full having drawn only ğ; a new session reuses that /DR font for ġ. The
        // font's ToUnicode covers its whole cmap, so ġ (glyph 3) extracts although the first save never drew it.
        var family = RegisterSynthetic("Charta Filler Refill", '\u011F');
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        var options = new PdfFormSaveOptions { FallbackFonts = [family] };
        var (first, _) = Fill(b, f => f.Text("name").SetValue("ğ"), options);

        byte[] second;
        using (var form = PdfForm.Open(first))
        {
            Assert.StartsWith("/ChartaF1 ", form.Text("name").Node.DA, StringComparison.Ordinal);
            form.Text("name").SetValue("ġ");
            using var output = new MemoryStream();
            var result = form.Save(output, options);
            Assert.DoesNotContain(result.Diagnostics, d => d.Code is FormDiagnosticCode.FontSubstituted or FormDiagnosticCode.MissingGlyph);
            second = output.ToArray();
        }

        using var saved = PdfForm.Open(second);
        var (name, type0) = Assert.Single(AddedType0Fonts(saved));
        Assert.Equal("ChartaF1", name.Value);
        Assert.Contains("<0003> Tj", Content(saved, NormalAppearance(saved, Widget(saved, "name"))), StringComparison.Ordinal);
        var toUnicode = (CosStream)saved.Reader.Resolve(type0.Get(CosNames.ToUnicode)!);
        Assert.Contains("<0003> <0121>", Encoding.ASCII.GetString(saved.Reader.DecodeStream(toUnicode)), StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedDrFont_CompleteWidths_Reused()
    {
        var family = RegisterSynthetic("Charta Filler Dr Complete", 'A');
        var (output, result) = FillEmbeddedDrFont(partialWidths: false, family);

        using var form = PdfForm.Open(output);
        var ap = NormalAppearance(form, Widget(form, "name"));
        Assert.Equal("F1", Assert.Single(FontResources(form, ap).Entries).Key.Value);
        Assert.Contains("/F1 12 Tf", Content(form, ap), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.FontSubstituted);
        Assert.Equal("/F1 12 Tf 0 g", form.Text("name").Node.DA);
    }

    [Fact]
    public void EmbeddedDrFont_PartialWidths_FallsBack()
    {
        // /W declares glyph 1 (A) only; B would advance by /DW 1000 instead of its 600, so the font is not reused.
        var family = RegisterSynthetic("Charta Filler Dr Partial", 'A');
        var (output, result) = FillEmbeddedDrFont(partialWidths: true, family);

        using var form = PdfForm.Open(output);
        var ap = NormalAppearance(form, Widget(form, "name"));
        Assert.Equal("ChartaF1", Assert.Single(FontResources(form, ap).Entries).Key.Value);
        Assert.Contains(result.Diagnostics, d => d.Code == FormDiagnosticCode.FontSubstituted);
        Assert.StartsWith("/ChartaF1 12 Tf", form.Text("name").Node.DA, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedDrFont_RtlMirroredBracket_ShapedGlyphUndeclared_FallsBack()
    {
        // The font maps ( ) * to glyphs 1 2 3; /W declares glyph 1 only. A right-to-left run draws "(" as its mirror, glyph 2
        // (")"), which /W does not cover although the cmap glyph of "(" is declared: the value goes to the fallback.
        var family = RegisterSynthetic("Charta Filler Dr Rtl Partial", '(');
        var (output, result) = FillEmbeddedDrFont(partialWidths: true, family, '(', "\u200F(");

        using var form = PdfForm.Open(output);
        var ap = NormalAppearance(form, Widget(form, "name"));
        Assert.Equal("ChartaF1", Assert.Single(FontResources(form, ap).Entries).Key.Value);
        Assert.Contains(result.Diagnostics, d => d.Code == FormDiagnosticCode.FontSubstituted);
        Assert.StartsWith("/ChartaF1 12 Tf", form.Text("name").Node.DA, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedDrFont_RtlMirroredBracket_AllWidthsDeclared_Reused()
    {
        var family = RegisterSynthetic("Charta Filler Dr Rtl Complete", '(');
        var (output, result) = FillEmbeddedDrFont(partialWidths: false, family, '(', "\u200F(");

        using var form = PdfForm.Open(output);
        var ap = NormalAppearance(form, Widget(form, "name"));
        Assert.Equal("F1", Assert.Single(FontResources(form, ap).Entries).Key.Value);
        Assert.Contains("<0002> Tj", Content(form, ap), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.FontSubstituted);
        Assert.Equal("/F1 12 Tf 0 g", form.Text("name").Node.DA);
    }

    [Fact]
    public void Overflow_OnlyWhenDrawnTextLeavesClip()
    {
        var b = new TestFormBuilder();
        b.AddTextField("fits", [100, 500, 300, 511], da: "/Helv 9 Tf 0 g");
        b.AddTextField("tall", [100, 400, 300, 408], da: "/Helv 12 Tf 0 g");
        b.AddTextField("wide", [100, 300, 140, 320], da: "/Helv 12 Tf 0 g");

        var (_, result) = Fill(b, f =>
        {
            // 9 pt Helvetica spans 8.3 pt: more than the 7 pt padded box, but inside the 11 pt clip.
            f.Text("fits").SetValue("Fits");
            f.Text("tall").SetValue("Tall");
            f.Text("wide").SetValue("Much too wide");
        });

        var flagged = result.Diagnostics.Where(d => d.Code == FormDiagnosticCode.AppearanceOverflow).Select(d => d.FieldName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal("tall,wide", string.Join(',', flagged));
    }

    [Fact]
    public void LastResortHelvetica_ReportsFontSubstituted()
    {
        // /F9 is neither in /DR nor an Acrobat name, and no fallback family exists: Latin text is drawn in standard
        // Helvetica, and the substitution is reported.
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/F9 12 Tf 0 g");

        var (output, result) = Fill(b, f => f.Text("name").SetValue("Hello"), new PdfFormSaveOptions { FallbackFonts = ["Charta No Such Family"] });

        var substituted = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.FontSubstituted);
        Assert.Contains("Helvetica", substituted.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
        using var form = PdfForm.Open(output);
        Assert.Contains("/ChartaHelv 12 Tf\n(Hello) Tj", Content(form, NormalAppearance(form, Widget(form, "name"))), StringComparison.Ordinal);
        Assert.Equal("/F9 12 Tf 0 g", form.Text("name").Node.DA);
    }

    [Fact]
    public void LastResortHelvetica_NotUsedWhenForceEmbedded()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/F9 12 Tf 0 g");
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("Hi");

        var diagnostics = new AppearancePass(form, new PdfFormSaveOptions { FallbackFonts = ["Charta No Such Family"] }) { ForceEmbedded = true }.Run();

        var missing = Assert.Single(diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
        Assert.Contains("U+0048", missing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(diagnostics, d => d.Code == FormDiagnosticCode.FontSubstituted);

        // The message says what is drawn. Helvetica has H and i, so they are drawn in it, not
        // embedded (no .notdef), although the document needs embedded fonts.
        Assert.Equal(FormDiagnosticSeverity.Error, missing.Severity);
        Assert.Contains("Helvetica", missing.Message, StringComparison.Ordinal);
        Assert.Contains("not embedded", missing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(".notdef", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ForceEmbedded_NoFallback_CharacterHelveticaLacks_IsReportedAsNotdef()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/F9 12 Tf 0 g");
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("Hğ");

        var diagnostics = new AppearancePass(form, new PdfFormSaveOptions { FallbackFonts = ["Charta No Such Family"] }) { ForceEmbedded = true }.Run();

        var missing = Assert.Single(diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
        Assert.Contains("U+0048", missing.Message, StringComparison.Ordinal);
        Assert.Contains("U+011F", missing.Message, StringComparison.Ordinal);
        Assert.Contains("not embedded", missing.Message, StringComparison.Ordinal);
        Assert.Contains(".notdef", missing.Message, StringComparison.Ordinal);
    }

    // ---- Hostile /DR fonts, the appearance pass's failure guarantees --------------------------------------------

    [Fact]
    public void EmbeddedDrFont_HugeWidthRanges_FontUnusable_FallsBack_InBoundedTime()
    {
        // Each "0 65535 600" entry assigns 65,536 widths; 2,000 of them used to cost 131 million assignments.
        var family = RegisterSynthetic("Charta Filler Dr Width Bomb", 'A');
        var widths = new CosArray();
        for (var i = 0; i < 2_000; i++)
        {
            widths.Add(new CosInteger(0));
            widths.Add(new CosInteger(65535));
            widths.Add(new CosInteger(600));
        }

        var (output, result) = HostileInputTests.Bounded(TimeSpan.FromSeconds(5), () => FillEmbeddedDrFont(partialWidths: false, family, widths: widths));

        var skipped = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped);
        Assert.Equal(FormDiagnosticSeverity.Warning, skipped.Severity);
        Assert.Contains("/W", skipped.Message, StringComparison.Ordinal);
        using var form = PdfForm.Open(output);
        Assert.Equal("ChartaF1", Assert.Single(FontResources(form, NormalAppearance(form, Widget(form, "name"))).Entries).Key.Value);
    }

    [Fact]
    public void EmbeddedDrFont_TruncatedHmtx_SaveSucceeds_WithTheFallback()
    {
        // The hmtx table is cut to 6 bytes: glyph 2 (B) has no advance width. The font is unusable, never an exception.
        var family = RegisterSynthetic("Charta Filler Dr Short Hmtx", 'A');
        var (output, result) = FillEmbeddedDrFont(partialWidths: false, family, patchProgram: program => SetTableLength(program, "hmtx", 6));

        Assert.Contains(result.Diagnostics, d => d.Code == FormDiagnosticCode.FontSubstituted);
        using var form = PdfForm.Open(output);
        Assert.Equal("ChartaF1", Assert.Single(FontResources(form, NormalAppearance(form, Widget(form, "name"))).Entries).Key.Value);
        Assert.Equal("AB", form.Text("name").Value);
    }

    [Fact]
    public void AppearancePass_UnexpectedFontFormatException_BecomesPdfFormException()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("Hi");
        var pass = new AppearancePass(form, new PdfFormSaveOptions()) { BeforeEmit = () => throw new FontFormatException("injected") };

        var error = Assert.Throws<PdfFormException>(() => pass.Run());

        Assert.IsType<FontFormatException>(error.InnerException);
    }

    [Fact]
    public void AppearancePass_FailingBeforeTheFontsAreBound_LeavesTheObjectCacheUnchanged()
    {
        // The fallback font's resources are bound at the end of the pass. A pass that fails before then must not leave
        // appearance streams in the per-form cache, or the next save would reuse a stream with no /Font resources.
        var family = RegisterSynthetic("Charta Filler Poison", 'ğ');
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("ğ");
        var options = new PdfFormSaveOptions { FallbackFonts = [family] };
        var before = form.FontCache.Objects.Count;

        var failing = new AppearancePass(form, options) { BeforeEmit = () => throw new InvalidOperationException("injected") };
        Assert.Throws<InvalidOperationException>(() => failing.Run());
        Assert.Equal(before, form.FontCache.Objects.Count);

        using var output = new MemoryStream();
        form.Save(output, options);
        using var saved = PdfForm.Open(output.ToArray());
        var ap = NormalAppearance(saved, Widget(saved, "name"));
        Assert.Equal("ChartaF1", Assert.Single(FontResources(saved, ap).Entries).Key.Value);
        Assert.Contains("/ChartaF1 12 Tf", Content(saved, ap), StringComparison.Ordinal);
    }

    [Fact]
    public void DaParser_AllColorForms()
    {
        var gray = DaParser.Parse("/Helv 12 Tf 0.5 g");
        Assert.Equal(CosName.Get("Helv"), gray.FontResource);
        Assert.Equal(12, gray.Size);
        Assert.Equal(new ColorSpec(ColorKind.Gray, [0.5]), gray.Color);

        var rgb = DaParser.Parse("0 0 1 rg /F1 0 Tf");
        Assert.Equal(CosName.Get("F1"), rgb.FontResource);
        Assert.Equal(0, rgb.Size);
        Assert.Equal(new ColorSpec(ColorKind.Rgb, [0, 0, 1]), rgb.Color);

        var cmyk = DaParser.Parse("/Cour 9.5 Tf 0 0 0 1 k");
        Assert.Equal(new ColorSpec(ColorKind.Cmyk, [0, 0, 0, 1]), cmyk.Color);
        Assert.Equal(9.5, cmyk.Size);

        // Unknown operators are ignored, the last operator wins, a name with #xx escapes is decoded.
        var mixed = DaParser.Parse("/Tx BMC 2 Tz 1 g /A#20B 7 Tf 0.25 0.5 0.75 rg");
        Assert.Equal(CosName.FromBytes("A B"u8), mixed.FontResource);
        Assert.Equal(7, mixed.Size);
        Assert.Equal(new ColorSpec(ColorKind.Rgb, [0.25, 0.5, 0.75]), mixed.Color);

        // No Tf: no font, auto-size; no colour; malformed content keeps what was read.
        var none = DaParser.Parse("0 g");
        Assert.Null(none.FontResource);
        Assert.Equal(0, none.Size);
        Assert.Null(DaParser.Parse("/Helv 12 Tf").Color);
        Assert.Equal(CosName.Get("Helv"), DaParser.Parse("/Helv 12 Tf ) ( 0 g").FontResource);

        // The font operand is rewritten in place; without Tf one is prepended.
        Assert.Equal("/ChartaF1 12 Tf 0 g", DaParser.WithFont("/Helv 12 Tf 0 g", CosName.Get("ChartaF1")));
        Assert.Equal("/ChartaF1 0 Tf 0 g", DaParser.WithFont("0 g", CosName.Get("ChartaF1")));
    }

    // ---- Standard 14 --------------------------------------------------------------------------------------------------

    [Fact]
    public void SingleLine_Helv_UsesStandard14_NoEmbedding()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");

        var (output, result) = Fill(b, f => f.Text("name").SetValue("Hello (World)"));

        using var form = PdfForm.Open(output);
        var widget = Widget(form, "name");
        var ap = NormalAppearance(form, widget);
        var font = Assert.IsType<CosDictionary>(form.Reader.Resolve(FontResources(form, ap).Get(CosName.Get("Helv"))!));
        Assert.Equal(CosName.Get("Type1"), font.Get(CosNames.Subtype));
        Assert.Equal(CosName.Get("Helvetica"), font.Get(CosNames.BaseFont));
        Assert.Equal(CosName.Get("WinAnsiEncoding"), font.Get(CosNames.Encoding));

        var content = Content(form, ap);
        Assert.Contains("/Tx BMC", content, StringComparison.Ordinal);
        Assert.Contains("/Helv 12 Tf", content, StringComparison.Ordinal);
        Assert.Contains(@"(Hello \(World\)) Tj", content, StringComparison.Ordinal);
        Assert.EndsWith("EMC\n", content, StringComparison.Ordinal);

        // No font program anywhere, /DA untouched, no font-related diagnostics.
        Assert.DoesNotContain("FontFile2", Encoding.Latin1.GetString(output), StringComparison.Ordinal);
        Assert.Equal("/Helv 12 Tf 0 g", form.Text("name").Node.DA);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is FormDiagnosticCode.FontSubstituted or FormDiagnosticCode.MissingGlyph);
        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
    }

    [Fact]
    public void Helv_MissingFromDr_MapsToStandard14_AndIsAddedToDr()
    {
        // /Helv without a /DR entry is Helvetica by the Acrobat convention.
        var b = new TestFormBuilder { IncludeDefaultResources = false };
        b.AddTextField("name", Box, da: "/Helv 10 Tf 0 g");

        var (output, _) = Fill(b, f => f.Text("name").SetValue("Plain"));

        using var form = PdfForm.Open(output);
        var dr = (CosDictionary)form.Reader.Resolve(form.Tree.AcroForm!.Get(DR)!);
        var fonts = (CosDictionary)form.Reader.Resolve(dr.Get(CosNames.Font)!);
        var helv = (CosDictionary)form.Reader.Resolve(fonts.Get(CosName.Get("Helv"))!);
        Assert.Equal(CosName.Get("Helvetica"), helv.Get(CosNames.BaseFont));
        Assert.Contains("(Plain) Tj", Content(form, NormalAppearance(form, Widget(form, "name"))), StringComparison.Ordinal);
    }

    // ---- Fallback ------------------------------------------------------------------------------------

    [CoveringFontFact(Turkish)]
    public void Turkish_WholeValueFallback_DrFontAndDa()
    {
        var b = new TestFormBuilder();
        b.AddTextField("city", Box, da: "/Helv 12 Tf 0 g");

        var (output, result) = Fill(b, f => f.Text("city").SetValue(Turkish));

        using var form = PdfForm.Open(output);
        var field = form.Text("city");
        Assert.Equal(Turkish, field.Value);

        // A Type0 font was added to /DR under a fresh name, embedded in full, and the field's /DA now names it.
        var (name, type0) = Assert.Single(AddedType0Fonts(form));
        Assert.Equal("ChartaF1", name.Value);
        Assert.Equal(CosNames.IdentityH, type0.Get(CosNames.Encoding));
        var baseFont = ((CosName)type0.Get(CosNames.BaseFont)!).Value;
        Assert.DoesNotMatch("^[A-Z]{6}\\+", baseFont);
        Assert.StartsWith("/ChartaF1 12 Tf", field.Node.DA, StringComparison.Ordinal);

        // The embedded program covers every character of the value.
        var program = SfntFont.Parse(form.Reader.DecodeStream(FontProgram(form, type0)));
        Assert.All(Turkish.Where(c => c != ' '), c => Assert.NotEqual(0, program.MapCodepoint(c)));

        // One font draws the whole value (no word mixes Helvetica and the fallback); nothing is .notdef.
        var ap = NormalAppearance(form, Widget(form, "city"));
        var content = Content(form, ap);
        Assert.Equal("ChartaF1", Assert.Single(FontResources(form, ap).Entries).Key.Value);
        Assert.Equal(1, Regex.Count(content, " Tf"));
        Assert.Contains("/ChartaF1 12 Tf", content, StringComparison.Ordinal);
        Assert.DoesNotContain("/Helv", content, StringComparison.Ordinal);
        Assert.DoesNotContain("<0000", content, StringComparison.Ordinal);

        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
        var substituted = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.FontSubstituted);
        Assert.Equal("city", substituted.FieldName);
        Assert.Equal(FormDiagnosticSeverity.Info, substituted.Severity);
    }

    [CoveringFontFact(Turkish, Python = true)]
    public void Turkish_FallsBackPerRun_RendersAllGlyphs()
    {
        var b = new TestFormBuilder();
        b.AddTextField("city", Box, da: "/Helv 12 Tf 0 g");
        var (output, result) = Fill(b, f => f.Text("city").SetValue(Turkish));
        var path = CheckForms.Keep("turkish-helv.pdf", output);

        using (var form = PdfForm.Open(output))
        {
            Assert.Single(AddedType0Fonts(form));
            Assert.StartsWith("/ChartaF1 ", form.Text("city").Node.DA, StringComparison.Ordinal);
        }

        Assert.Equal(Turkish, CheckForms.Values(path)["city"]);
        Assert.True(CheckForms.Ink(path, 0, Box) > 0.02, "the rendered field shows the text");
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
    }

    [Fact]
    public void NoFontCovers_MissingGlyph_StrictThrows()
    {
        var family = RegisterSynthetic("Charta Filler Missing", 'A');
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        var options = new PdfFormSaveOptions { FallbackFonts = [family] };

        using (var form = PdfForm.Open(b.Build()))
        {
            form.Text("name").SetValue("Ağ");
            using var output = new MemoryStream();
            var result = form.Save(output, options);
            var missing = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
            Assert.Equal(FormDiagnosticSeverity.Error, missing.Severity);
            Assert.Contains("U+011F", missing.Message, StringComparison.Ordinal);
            Assert.True(output.Length > 0);
        }

        using (var form = PdfForm.Open(b.Build()))
        {
            form.Text("name").SetValue("Ağ");
            using var output = new MemoryStream();
            var e = Assert.Throws<PdfFormException>(() => form.Save(output, new PdfFormSaveOptions { FallbackFonts = [family], Strict = true }));
            Assert.Contains("MissingGlyph", e.Message, StringComparison.Ordinal);
            Assert.Equal(0, output.Length);
        }
    }

    [Fact]
    public void RestrictedFont_Skipped()
    {
        var restricted = RegisterSynthetic("Charta Filler Restricted", 'ğ', fsType: 0x0002);
        var preview = RegisterSynthetic("Charta Filler Preview", 'ğ', fsType: 0x0004);
        var allowed = RegisterSynthetic("Charta Filler Allowed", 'ğ', fsType: 0x0008);
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");

        var (output, result) = Fill(b, f => f.Text("name").SetValue("ğ"), new PdfFormSaveOptions { FallbackFonts = [restricted, preview, allowed] });

        // Restricted and preview-and-print fonts are passed over (editable output), each reported once.
        var refused = result.Diagnostics.Where(d => d.Code == FormDiagnosticCode.FontEmbeddingRestricted).ToList();
        Assert.Equal(2, refused.Count);
        Assert.Contains(refused, d => d.Message.Contains(restricted, StringComparison.Ordinal));
        Assert.Contains(refused, d => d.Message.Contains(preview, StringComparison.Ordinal));
        Assert.All(refused, d => Assert.Equal(FormDiagnosticSeverity.Warning, d.Severity));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);

        using var form = PdfForm.Open(output);
        var (_, type0) = Assert.Single(AddedType0Fonts(form));
        var program = SfntFont.Parse(form.Reader.DecodeStream(FontProgram(form, type0)));
        Assert.Equal(EmbeddingPermission.Editable, program.Embedding);
    }

    [Fact]
    public void ForceEmbedded_Standard14Text_UsesEmbeddedFallback()
    {
        // With the flag (set for PDF/A input) Helvetica text is drawn with an embedded font instead.
        var family = RegisterSynthetic("Charta Filler Embedded", 'A');
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        using var form = PdfForm.Open(b.Build());
        form.Text("name").SetValue("ABC");

        var diagnostics = new AppearancePass(form, new PdfFormSaveOptions { FallbackFonts = [family] }) { ForceEmbedded = true }.Run();

        Assert.DoesNotContain(diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
        using var output = new MemoryStream();
        FullRewriteWriter.Write(form.Reader, output, PdfWriterOptions.Default);
        using var saved = PdfForm.Open(output.ToArray());
        var ap = NormalAppearance(saved, Widget(saved, "name"));
        var fonts = FontResources(saved, ap);
        var only = Assert.Single(fonts.Entries);
        var type0 = (CosDictionary)saved.Reader.Resolve(only.Value);
        Assert.Equal(CosNames.Type0, type0.Get(CosNames.Subtype));
        Assert.DoesNotContain("/Helv", Content(saved, ap), StringComparison.Ordinal);
    }

    [CoveringFontFact(Turkish + "İzmir Şehri")]
    public void SaveTwice_ReusesFallbackName()
    {
        var b = new TestFormBuilder();
        b.AddTextField("city", Box, da: "/Helv 12 Tf 0 g");
        using var form = PdfForm.Open(b.Build());
        form.Text("city").SetValue(Turkish);
        using (var first = new MemoryStream())
        {
            form.Save(first);
        }

        form.Text("city").SetValue("İzmir Şehri");
        using var second = new MemoryStream();
        var result = form.Save(second);

        using var saved = PdfForm.Open(second.ToArray());
        var (name, _) = Assert.Single(AddedType0Fonts(saved));
        Assert.Equal("ChartaF1", name.Value);
        Assert.Equal("İzmir Şehri", saved.Text("city").Value);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
    }

    // ---- Layout -------------------------------------------------------------------------------------------------------

    [Fact]
    public void AutoSize_ShrinksToFit_Min4()
    {
        var b = new TestFormBuilder();
        b.AddTextField("short", [72, 700, 372, 720], da: "/Helv 0 Tf 0 g");
        b.AddTextField("long", [72, 650, 172, 670], da: "/Helv 0 Tf 0 g");
        b.AddTextField("huge", [72, 600, 92, 620], da: "/Helv 0 Tf 0 g");
        b.AddTextField("notes", [72, 400, 272, 440], da: "/Helv 0 Tf 0 g", flags: TestFormBuilder.Flags.Multiline);
        var longText = "A rather long value that must shrink";
        var notes = string.Join(' ', Enumerable.Repeat("several words of multiline text", 6));

        var (output, result) = Fill(b, f =>
        {
            f.Text("short").SetValue("Hi");
            f.Text("long").SetValue(longText);
            f.Text("huge").SetValue(new string('W', 60));
            f.Text("notes").SetValue(notes);
        });

        using var form = PdfForm.Open(output);

        // A short value fits the height: 16 pt box (20 less 2 x 2 padding) over Helvetica's 925/1000 em extent.
        var shortSize = Sizes(Content(form, NormalAppearance(form, Widget(form, "short")))).Single();
        Assert.Equal(16 * 1000 / 925.0, shortSize, 3);

        // A long value fits the width: its Helvetica advance at that size is the 96 pt text box.
        var longSize = Sizes(Content(form, NormalAppearance(form, Widget(form, "long")))).Single();
        var helvetica = Standard14Font.FromBaseFont("Helvetica")!;
        SimpleEncodings.WinAnsi.TryEncode(longText, out var codes);
        Assert.Equal(96, helvetica.Width(codes) * longSize / 1000, 3);
        Assert.True(longSize < shortSize);

        // Too long even at 4 pt: 4 pt, clipped, reported.
        Assert.Equal(4, Sizes(Content(form, NormalAppearance(form, Widget(form, "huge")))).Single());
        var overflow = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceOverflow);
        Assert.Equal("huge", overflow.FieldName);

        // Multiline shrinks from 12 pt until every line fits.
        var multiSize = Sizes(Content(form, NormalAppearance(form, Widget(form, "notes")))).Distinct().Single();
        Assert.InRange(multiSize, 4, 11.5);
    }

    [Fact]
    public void Multiline_Wraps_TopDown()
    {
        var b = new TestFormBuilder();
        b.AddTextField("notes", [100, 500, 300, 600], da: "/Helv 10 Tf 0 g", flags: TestFormBuilder.Flags.Multiline);

        var (output, result) = Fill(b, f => f.Text("notes").SetValue("The quick brown fox jumps over the lazy dog and keeps running far away\nSecond paragraph"));

        using var form = PdfForm.Open(output);
        var content = Content(form, NormalAppearance(form, Widget(form, "notes")));
        var moves = Regex.Matches(content, @"(-?[\d.]+) (-?[\d.]+) Td").Select(m => (X: Num(m.Groups[1].Value), Y: Num(m.Groups[2].Value))).ToList();
        var shown = Regex.Matches(content, @"\((.*?)\) Tj").Select(m => m.Groups[1].Value).ToList();

        // First baseline: box top (100 - 2 padding) less Helvetica's ascent at 10 pt; then 11.5 pt (1.15 em) per line.
        Assert.Equal(2, moves[0].X, 3);
        Assert.Equal(98 - 7.18, moves[0].Y, 3);
        Assert.True(moves.Count >= 3);
        Assert.All(moves.Skip(1), m => Assert.Equal(-11.5, m.Y, 3));
        Assert.Equal("The quick brown fox jumps over the lazy", shown[0]);
        Assert.Equal("Second paragraph", shown[^1]);
        Assert.All(shown, line => Assert.True(Width(line) * 10 / 1000 <= 196 + 0.001, line));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceOverflow);
    }

    [Fact]
    public void Comb_OneGlyphPerCell()
    {
        var b = new TestFormBuilder();
        b.AddTextField("code", [100, 500, 220, 520], da: "/Helv 12 Tf 0 g", flags: TestFormBuilder.Flags.Comb, maxLen: 6);

        var (output, _) = Fill(b, f => f.Text("code").SetValue("A1B2C3"));

        using var form = PdfForm.Open(output);
        var content = Content(form, NormalAppearance(form, Widget(form, "code")));
        var shown = Regex.Matches(content, @"\((.*?)\) Tj").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal("A1B2C3", string.Concat(shown));
        Assert.Equal(6, shown.Count);

        // Each glyph is centred in its 20 pt cell: absolute x = cell start + (20 - advance) / 2.
        var x = 0.0;
        var moves = Regex.Matches(content, @"(-?[\d.]+) (-?[\d.]+) Td").Select(m => Num(m.Groups[1].Value)).ToList();
        for (var i = 0; i < 6; i++)
        {
            x += moves[i];
            var advance = Width(shown[i]) * 12 / 1000;
            Assert.Equal((i * 20) + ((20 - advance) / 2), x, 3);
        }
    }

    [Fact]
    public void Comb_WithoutMaxLen_Ignored()
    {
        var b = new TestFormBuilder();
        b.AddTextField("code", Box, da: "/Helv 12 Tf 0 g", flags: TestFormBuilder.Flags.Comb);

        var (_, result) = Fill(b, f => f.Text("code").SetValue("123"));

        Assert.Equal(FormDiagnosticSeverity.Warning, Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.CombIgnored).Severity);
    }

    [Fact]
    public void Rotated90_HasMatrix()
    {
        var b = new TestFormBuilder(rotate: 90);
        b.AddTextField("side", [100, 100, 130, 300], da: "/Helv 12 Tf 0 g", rawExtra: "/MK << /R 90 /BC [0 0 1] /BG [1 1 0] >> /BS << /W 2 /S /D >>");

        var (output, _) = Fill(b, f => f.Text("side").SetValue("Vertical"));

        using var form = PdfForm.Open(output);
        var ap = NormalAppearance(form, Widget(form, "side"));

        // The box is the widget's own rotated space: 200 wide, 30 high; the matrix turns it 90 degrees onto /Rect.
        // The page's /Rotate plays no part.
        Assert.Equal(new double[] { 0, 0, 200, 30 }, Numbers(form, ap.Dictionary.Get(BBox)));
        Assert.Equal(new double[] { 0, 1, -1, 0, 30, 0 }, Numbers(form, ap.Dictionary.Get(Matrix)));
        var content = Content(form, ap);
        Assert.StartsWith("1 1 0 rg\n0 0 200 30 re\nf\n", content, StringComparison.Ordinal);
        Assert.Contains("0 0 1 RG\n2 w\n[3] 0 d\n1 1 198 28 re\nS", content, StringComparison.Ordinal);
        Assert.Contains("2 2 196 26 re\nW\nn", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Password_Masked()
    {
        var b = new TestFormBuilder();
        b.AddTextField("pin", Box, da: "/Helv 12 Tf 0 g", flags: TestFormBuilder.Flags.Password);

        var (output, _) = Fill(b, f => f.Text("pin").SetValue("s3cr€t"));

        using var form = PdfForm.Open(output);
        Assert.Equal("s3cr€t", form.Text("pin").Value);
        var content = Content(form, NormalAppearance(form, Widget(form, "pin")));
        Assert.Contains("(******) Tj", content, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr", content, StringComparison.Ordinal);
    }

    [Fact]
    public void QuaddingAndStyleOverride()
    {
        var b = new TestFormBuilder();
        b.AddTextField("right", [100, 500, 300, 520], da: "/Helv 12 Tf 0 g", rawExtra: "/Q 2");
        b.AddTextField("styled", [100, 400, 300, 420], da: "/Helv 12 Tf 0 g");

        var (output, _) = Fill(b, f =>
        {
            f.Text("right").SetValue("Total");
            f.Text("styled").SetValue("Red", s => s.FontSize(9).FontColor(new Color(255, 0, 0)));
        });

        using var form = PdfForm.Open(output);
        var right = Content(form, NormalAppearance(form, Widget(form, "right")));
        var x = Num(Regex.Match(right, @"(-?[\d.]+) -?[\d.]+ Td").Groups[1].Value);
        Assert.Equal(198 - (Width("Total") * 12 / 1000), x, 3);

        var styled = Content(form, NormalAppearance(form, Widget(form, "styled")));
        Assert.Contains("1 0 0 rg", styled, StringComparison.Ordinal);
        Assert.Contains("/Helv 9 Tf", styled, StringComparison.Ordinal);
    }

    [CoveringFontFact("\u05E9\u05DC\u05D5\u05DD abc", Python = true)]
    public void Bidi_RtlRunReordered()
    {
        var b = new TestFormBuilder();
        b.AddTextField("mixed", Box, da: "/Helv 12 Tf 0 g");
        const string hebrew = "שלום";

        var (output, result) = Fill(b, f => f.Text("mixed").SetValue(hebrew + " abc"));
        var path = CheckForms.Keep("bidi.pdf", output);

        using var form = PdfForm.Open(output);
        var (_, type0) = Assert.Single(AddedType0Fonts(form));
        var program = SfntFont.Parse(form.Reader.DecodeStream(FontProgram(form, type0)));
        var content = Content(form, NormalAppearance(form, Widget(form, "mixed")));

        // A right-to-left paragraph: "abc" is drawn first (leftmost), then the Hebrew word with the space before it,
        // letters reversed; one fallback face draws the whole value.
        string Hex(IEnumerable<char> text) => string.Concat(text.Select(c => program.MapCodepoint(c).ToString("X4", CultureInfo.InvariantCulture)));
        var latin = content.IndexOf("<" + Hex("abc") + ">", StringComparison.Ordinal);
        var rtl = content.IndexOf("<" + Hex(" ") + Hex(hebrew.Reverse()) + ">", StringComparison.Ordinal);
        Assert.True(latin >= 0 && rtl > latin, content);
        Assert.DoesNotContain("/Helv", content, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.MissingGlyph);
        Assert.Equal(hebrew + " abc", CheckForms.Values(path)["mixed"]);
        Assert.True(CheckForms.Ink(path, 0, Box) > 0.01);
    }

    // ---- Rotation -----------------------------------------------------------------------------------------------

    [Fact]
    public void Multiline_HugeValue_LinesBelowTheClipAreNotDrawn()
    {
        // 20,000 lines in a 24 pt high box: only the lines that reach into the box are drawn, so the appearance stays
        // small however long the value is; the rest is reported as clipped.
        var b = new TestFormBuilder();
        b.AddTextField("notes", Box, da: "/Helv 12 Tf 0 g", flags: TestFormBuilder.Flags.Multiline);
        var value = string.Join("\n", Enumerable.Range(0, 20_000).Select(i => $"line {i}"));

        var (output, result) = Fill(b, f => f.Text("notes").SetValue(value));

        Assert.Contains(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceOverflow);
        using var form = PdfForm.Open(output);
        var content = Content(form, NormalAppearance(form, Widget(form, "notes")));
        Assert.True(content.Length < 2_000, $"the appearance content is {content.Length} bytes");
        Assert.Contains("(line 0) Tj", content, StringComparison.Ordinal);
        Assert.Contains("(line 1) Tj", content, StringComparison.Ordinal);
        Assert.DoesNotContain("(line 5)", content, StringComparison.Ordinal);
    }

    [Fact]
    public void ZeroSizeRect_Skipped()
    {
        var b = new TestFormBuilder();
        b.AddTextField("flat", [100, 100, 100, 120], da: "/Helv 12 Tf 0 g");

        var (output, result) = Fill(b, f => f.Text("flat").SetValue("Nothing"));

        var skipped = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceSkipped);
        Assert.Equal(FormDiagnosticSeverity.Info, skipped.Severity);
        using var form = PdfForm.Open(output);
        Assert.Null(Widget(form, "flat").Dict.Get(FieldKeys.AP));
        Assert.Equal("Nothing", form.Text("flat").Value);
    }

    [Fact]
    public void ReversedRect_Normalised()
    {
        var b = new TestFormBuilder();
        b.AddTextField("back", [300, 120, 100, 100], da: "/Helv 12 Tf 0 g");

        var (output, result) = Fill(b, f => f.Text("back").SetValue("Fine"));

        using var form = PdfForm.Open(output);
        var ap = NormalAppearance(form, Widget(form, "back"));
        Assert.Equal(new double[] { 0, 0, 200, 20 }, Numbers(form, ap.Dictionary.Get(BBox)));
        Assert.Null(ap.Dictionary.Get(Matrix));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceSkipped);
    }

    [Fact]
    public void TextWidget_DropsDownAndRolloverAppearances_ClearNeedAppearances()
    {
        var b = new TestFormBuilder { NeedAppearances = true };
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g", rawExtra: "/AP << /N 1 0 R /D 1 0 R /R 1 0 R >>");

        var (output, _) = Fill(b, f => f.Text("name").SetValue("New"), new PdfFormSaveOptions { ClearNeedAppearances = true });

        using var form = PdfForm.Open(output);
        var ap = (CosDictionary)form.Reader.Resolve(Widget(form, "name").Dict.Get(FieldKeys.AP)!);
        Assert.Equal(N, Assert.Single(ap.Entries).Key);
        Assert.False(form.Tree.AcroForm!.ContainsKey(CosName.Get("NeedAppearances")));
    }

    // ---- Real producers -----------------------------------------------------------------------------------------------

    [CoveringFontFact("Birinci satır açıklama İkinci Ğğ Şş İı Utku Çelebi", Python = true)]
    public void ReportLab_TextFields_FillAndRender()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["name"] = "Utku Çelebi",
            ["notes"] = "Birinci satır uzun bir açıklama ile devam eder.\nİkinci satır: Ğğ Şş İı",
            ["code"] = "TR3406",
            ["amount"] = "1.234,56 TL",
            ["auto"] = "Otomatik boyut",
            ["rotated"] = "Dikey",
        };

        using var form = PdfForm.Open(Fixture("rl-text.pdf"));
        foreach (var (name, value) in values)
        {
            form.Text(name).SetValue(value);
        }

        using var output = new MemoryStream();
        var result = form.Save(output);
        var path = CheckForms.Keep("rl-text-filled.pdf", output.ToArray());

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        Assert.Equal(values, CheckForms.Values(path));
        foreach (var name in values.Keys)
        {
            var rect = form.Text(name).Node.Widgets[0].Rect;
            var inner = new[] { rect[0] + 3, rect[1] + 3, rect[2] - 3, rect[3] - 3 };
            Assert.True(CheckForms.Ink(path, 0, inner) > 0, name);
        }
    }

    [CoveringFontFact("Utku Çelebi — Ağrı Dağı İş Şubesi", Python = true, Weight = 700)]
    public void IrsW9_FillName_RendersInk()
    {
        using var form = PdfForm.Open(Fixture(Path.Combine("Reading", "irs-fw9.pdf")));
        var field = form.Text("topmostSubform[0].Page1[0].f1_01[0]");
        field.SetValue("Utku Çelebi — Ağrı Dağı İş Şubesi");

        using var output = new MemoryStream();
        var result = form.Save(output);
        var path = CheckForms.Keep("irs-fw9-name.pdf", output.ToArray());

        Assert.DoesNotContain(result.Diagnostics, d => d.Code is FormDiagnosticCode.MissingGlyph or FormDiagnosticCode.AppearanceOverflow);
        Assert.Equal("Utku Çelebi — Ağrı Dağı İş Şubesi", CheckForms.Values(path)[field.FullName]);
        var rect = field.Node.Widgets[0].Rect;
        Assert.True(CheckForms.Ink(path, 0, [rect[0] + 1, rect[1] + 1, rect[2] - 1, rect[3] - 1]) > 0.01);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private static byte[] Fixture(string relative) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", relative));

    private static (byte[] Output, FormSaveResult Result) Fill(TestFormBuilder builder, Action<PdfForm> fill, PdfFormSaveOptions? options = null)
    {
        using var form = PdfForm.Open(builder.Build());
        fill(form);
        using var output = new MemoryStream();
        var result = form.Save(output, options);
        return (output.ToArray(), result);
    }

    /// <summary>
    /// A form whose /DR /F1 is a complete Type0 font (the synthetic font embedded in full, as another producer could have
    /// written it), with /W for every glyph or, with <paramref name="partialWidths"/>, for glyph 1 only; the field's
    /// /DA names /F1 and gets "AB".
    /// </summary>
    private static (byte[] Output, FormSaveResult Result) FillEmbeddedDrFont(
        bool partialWidths,
        string fallbackFamily,
        char firstChar = 'A',
        string value = "AB",
        CosArray? widths = null,
        Action<byte[]>? patchProgram = null)
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/F1 12 Tf 0 g");
        byte[] input;
        using (var reader = PdfDocumentReader.Open(new MemoryStream(b.Build())))
        {
            var font = PdfFont.Parse(SyntheticFont.Build(firstChar, familyName: "Charta Filler Producer"), mode: EmbeddingMode.Full);
            font.Shape("A");
            var type0Ref = font.BuildObjects(reader.Add);
            var type0 = (CosDictionary)reader.Resolve(type0Ref);
            var cidFont = (CosDictionary)reader.Resolve(((CosArray)type0.Get(CosNames.DescendantFonts)!).Items[0]);
            if (partialWidths)
            {
                cidFont[CosNames.W] = new CosArray(new CosInteger(1), new CosArray(new CosInteger(600)));
            }

            if (widths is not null)
            {
                cidFont[CosNames.W] = widths;
            }

            if (patchProgram is not null)
            {
                // The program's bytes are patched in place: same length, so /Length1 stays right.
                var descriptor = (CosDictionary)reader.Resolve(cidFont.Get(CosNames.FontDescriptor)!);
                patchProgram(((CosStream)reader.Resolve(descriptor.Get(FontFile2)!)).Data);
            }

            var acroFormRef = (CosReference)reader.Catalog.Get(FieldKeys.AcroForm)!;
            var dr = (CosDictionary)((CosDictionary)reader.Resolve(acroFormRef)).Get(DR)!;
            ((CosDictionary)dr.Get(CosNames.Font)!)[CosName.Get("F1")] = type0Ref;
            reader.MarkChanged(acroFormRef);
            using var rewritten = new MemoryStream();
            FullRewriteWriter.Write(reader, rewritten, PdfWriterOptions.Default);
            input = rewritten.ToArray();
        }

        using var form = PdfForm.Open(input);
        form.Text("name").SetValue(value);
        using var output = new MemoryStream();
        var result = form.Save(output, new PdfFormSaveOptions { FallbackFonts = [fallbackFamily] });
        return (output.ToArray(), result);
    }

    private static WidgetInfo Widget(PdfForm form, string name) => form.Text(name).Node.Widgets[0];

    /// <summary>Sets the length of table <paramref name="tag"/> in an SFNT table directory, in place.</summary>
    private static void SetTableLength(byte[] font, string tag, uint length)
    {
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (var i = 0; i < numTables; i++)
        {
            var record = 12 + (16 * i);
            if (Encoding.ASCII.GetString(font, record, 4) == tag)
            {
                BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 12), length);
                return;
            }
        }

        throw new InvalidOperationException($"No '{tag}' table.");
    }

    private static CosStream NormalAppearance(PdfForm form, WidgetInfo widget)
    {
        var ap = Assert.IsType<CosDictionary>(form.Reader.Resolve(widget.Dict.Get(FieldKeys.AP)!));
        return Assert.IsType<CosStream>(form.Reader.Resolve(ap.Get(N)!));
    }

    private static CosDictionary FontResources(PdfForm form, CosStream ap)
    {
        var resources = (CosDictionary)form.Reader.Resolve(ap.Dictionary.Get(CosNames.Resources)!);
        return (CosDictionary)form.Reader.Resolve(resources.Get(CosNames.Font)!);
    }

    private static string Content(PdfForm form, CosStream ap) => Encoding.Latin1.GetString(form.Reader.DecodeStream(ap));

    /// <summary>The Type0 fonts in /AcroForm /DR /Font.</summary>
    private static List<(CosName Name, CosDictionary Font)> AddedType0Fonts(PdfForm form)
    {
        var dr = (CosDictionary)form.Reader.Resolve(form.Tree.AcroForm!.Get(DR)!);
        var fonts = (CosDictionary)form.Reader.Resolve(dr.Get(CosNames.Font)!);
        return fonts.Entries
            .Select(e => (e.Key, Font: (CosDictionary)form.Reader.Resolve(e.Value)))
            .Where(e => CosNames.Type0.Equals(e.Font.Get(CosNames.Subtype)))
            .ToList();
    }

    private static CosStream FontProgram(PdfForm form, CosDictionary type0)
    {
        var descendants = (CosArray)form.Reader.Resolve(type0.Get(CosNames.DescendantFonts)!);
        var cidFont = (CosDictionary)form.Reader.Resolve(descendants.Items[0]);
        var descriptor = (CosDictionary)form.Reader.Resolve(cidFont.Get(CosNames.FontDescriptor)!);
        return (CosStream)form.Reader.Resolve(descriptor.Get(FontFile2)!);
    }

    private static double[] Numbers(PdfForm form, CosValue? array) =>
        [.. ((CosArray)form.Reader.Resolve(array!)).Items.Select(i => CosValues.AsNumber(form.Reader.Resolve(i))!.Value)];

    private static List<double> Sizes(string content) => [.. Regex.Matches(content, @" (-?[\d.]+) Tf").Select(m => Num(m.Groups[1].Value))];

    private static double Num(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    /// <summary>Helvetica advance of WinAnsi text, in 1/1000 em.</summary>
    private static double Width(string text)
    {
        Assert.True(SimpleEncodings.WinAnsi.TryEncode(text, out var codes));
        return Standard14Font.FromBaseFont("Helvetica")!.Width(codes);
    }

    /// <summary>Registers a synthetic TrueType font (three glyphs from <paramref name="firstChar"/>) under a unique family; returns the family.</summary>
    private static string RegisterSynthetic(string family, char firstChar, ushort? fsType = null)
    {
        var bytes = SyntheticFont.Build(firstChar, weightClass: fsType is null ? null : 400, familyName: family);
        if (fsType is { } type)
        {
            // OS/2 fsType is at offset 8 of the table; the parser does not check the table checksum.
            var numTables = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4));
            for (var i = 0; i < numTables; i++)
            {
                var record = 12 + (16 * i);
                if (Encoding.ASCII.GetString(bytes, record, 4) == "OS/2")
                {
                    var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(record + 8));
                    BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset + 8), type);
                }
            }
        }

        FontManager.RegisterFont(bytes);
        return family;
    }
}
