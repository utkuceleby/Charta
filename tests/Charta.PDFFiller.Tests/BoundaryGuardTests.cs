using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Charta.Cos;
using Charta.PDFFiller.Appearance;
using Charta.PDFFiller.Model;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>Values at the edge of what an appearance can use: a /DA font size past 10,000 pt (ISO 32000-2 §12.7.4.3).</summary>
public class BoundaryGuardTests
{
    [Theory]
    [InlineData("/Helv 50000 Tf 0 g", 0, 50000.0)]
    [InlineData("/Helv 100000000000000000000 Tf", 0, 1e20)]
    [InlineData("/Helv 10000 Tf", 10000, null)]
    [InlineData("/Helv 12 Tf", 12, null)]
    [InlineData("/Helv 0 Tf", 0, null)]
    public void DaParser_FontSizeOver10000_IsAutoSize(string da, double size, double? rejected)
    {
        var parsed = DaParser.Parse(da);

        Assert.Equal(size, parsed.Size);
        Assert.Equal(rejected, parsed.RejectedSize);
    }

    [Fact]
    public void DaParser_RejectedSize_HasADiagnostic()
    {
        var diagnostic = DaParser.RejectedSizeDiagnostic("name", 50000);

        Assert.Equal(FormDiagnosticCode.AppearanceOverflow, diagnostic.Code);
        Assert.Equal("name", diagnostic.FieldName);
        Assert.Contains("10,000", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("list")]
    [InlineData("button")]
    public void OversizedDaSize_IsReported_AndTheAppearanceUsesAutoSize(string kind)
    {
        const string Da = "/Helv 50000 Tf 0 g";
        var b = new TestFormBuilder();
        switch (kind)
        {
            case "text":
                b.AddTextField("f", [50, 700, 250, 720], da: Da);
                break;
            case "list":
                b.AddChoice("f", [50, 600, 250, 680], ["a", "b"], da: Da);
                break;
            default:
                b.AddPushButton("f", [50, 500, 150, 530], caption: "Go", da: Da);
                break;
        }

        using var form = PdfForm.Open(b.Build());
        switch (kind)
        {
            case "text":
                form.Text("f").SetValue("hello");
                break;
            case "list":
                form.Choice("f").Select("a");
                break;
            default:
                form.PushButton("f").SetCaption("Go");
                break;
        }

        using var output = new MemoryStream();
        var saved = form.Save(output);

        var warning = Assert.Single(saved.Diagnostics, d => d.Message.Contains("10,000 pt", StringComparison.Ordinal));
        Assert.Equal(FormDiagnosticCode.AppearanceOverflow, warning.Code);
        Assert.Equal("f", warning.FieldName);
        using var reopened = PdfForm.Open(output.ToArray());
        var node = reopened.Tree.Terminals.Single(n => n.FullName == "f");
        var ap = (CosDictionary)reopened.Reader.Resolve(node.Widgets[0].Dict.Get(FieldKeys.AP)!);
        var stream = (CosStream)reopened.Reader.Resolve(ap.Get(FieldKeys.N)!);
        var content = Encoding.Latin1.GetString(reopened.Reader.DecodeStream(stream));
        Assert.DoesNotContain("50000", content, StringComparison.Ordinal);
        Assert.Contains(" Tf", content, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultResources_ReadOnly_IsInitOnly_AndTheProviderTakesTheProtectedMode()
    {
        var setter = typeof(DefaultResources).GetProperty("ReadOnly", BindingFlags.Instance | BindingFlags.NonPublic)!.SetMethod!;
        Assert.Contains(typeof(IsExternalInit), setter.ReturnParameter.GetRequiredCustomModifiers());

        var b = new TestFormBuilder();
        b.AddTextField("f", [50, 700, 250, 720]);
        using var form = PdfForm.Open(b.Build());
        Assert.True(new AppearanceFontProvider(form.Reader, form.Tree, form.FontCache, null, [], protectedMode: true).ProtectedMode);
        Assert.False(new AppearanceFontProvider(form.Reader, form.Tree, form.FontCache, null, []).ProtectedMode);
    }
}
