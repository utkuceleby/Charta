using System.Text;
using Charta.Cos;
using Charta.Reading;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>Self-test: whatever the builder writes must open with the core reader, repair-free, and read back as built.</summary>
public class TestFormBuilderTests
{
    private static readonly double[] Box = [50, 700, 250, 720];

    private static byte[] EncryptedFixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", "Reading", name));

    public static TheoryData<string> Names() => [.. Cases.Keys];

    private static readonly Dictionary<string, Func<byte[]>> Cases = new()
    {
        ["empty form"] = () => new TestFormBuilder().Build(),
        ["no acroform"] = () => new TestFormBuilder { IncludeAcroForm = false }.Build(),
        ["text"] = () =>
        {
            var b = new TestFormBuilder();
            b.AddTextField("name", Box, value: "Ada", maxLen: 20, tooltip: "Your name");
            return b.Build();
        },
        ["all kinds"] = () =>
        {
            var b = new TestFormBuilder { NeedAppearances = true };
            b.AddTextField("t", Box, da: "/Helv 12 Tf 0 g", flags: TestFormBuilder.Flags.Multiline);
            b.AddCheckBox("c", [10, 10, 24, 24], onState: "Ja", isChecked: true);
            b.AddRadioGroup("r", [("a", [10, 40, 24, 54]), ("b", [30, 40, 44, 54])], selected: "b");
            b.AddChoice("combo", Box, ["x", "y"], combo: true, selected: ["y"]);
            b.AddChoice("list", Box, [("1", "one"), ("2", "two")], selected: ["2"], flags: TestFormBuilder.Flags.MultiSelect);
            b.AddPushButton("push", Box, caption: "Go");
            b.AddSignatureField("sig", Box);
            b.AddSignatureField("signed", Box, signed: true);
            return b.Build();
        },
        ["hierarchy and dotted names"] = () =>
        {
            var b = new TestFormBuilder();
            var form = b.AddNode("form1", ft: "Tx", da: "/Helv 10 Tf 0 g");
            var section = b.AddNode("a.b", parent: form);
            b.AddTextField("c", Box, parent: section);
            b.AddRawField("raw", "/FT /Tx", Box);
            return b.Build();
        },
        ["unicode names"] = () =>
        {
            var b = new TestFormBuilder();
            b.AddTextField("Ağrı", Box, value: "Dağı");
            return b.Build();
        },
        ["pages, rotation, reversed rect"] = () =>
        {
            var b = new TestFormBuilder(595, 842, 90);
            var second = b.AddPage(300, 400, 270);
            b.AddTextField("one", [250, 720, 50, 700]);
            b.AddTextField("two", Box, page: second);
            b.AddTextField("multi", Box, moreRects: [[50, 600, 250, 620]]);
            return b.Build();
        },
        ["no DR, no DA"] = () =>
        {
            var b = new TestFormBuilder { IncludeDefaultResources = false, DefaultAppearance = null };
            b.AddTextField("t", Box, da: "/Helv 0 Tf 0 g");
            return b.Build();
        },
        ["xfa and perms"] = () =>
        {
            var b = new TestFormBuilder()
                .WithCatalogEntry("/Perms << /UR3 6 0 R >>")
                .WithAcroFormEntry("/XFA [(template) 6 0 R]");
            b.AddTextField("t", Box);
            return b.Build();
        },
        ["rc4-128"] = () => EncryptedForm("enc-rc4-128.pdf", "user"),
        ["aes-128"] = () => EncryptedForm("enc-aes-128.pdf", "user"),
        ["aes-256-r6"] = () => EncryptedForm("enc-aes-256-r6.pdf", "user"),
    };

    private static byte[] EncryptedForm(string fixture, string password)
    {
        var b = new TestFormBuilder().WithEncryptionFrom(EncryptedFixture(fixture), password);
        b.AddTextField("Ağrı", Box, value: "İş Şubesi");
        b.AddCheckBox("check", [10, 10, 24, 24]);
        return b.Build();
    }

    private static PdfDocumentReader Open(byte[] pdf, string? password = null) =>
        PdfDocumentReader.Open(new MemoryStream(pdf), password);

    private static CosDictionary Dict(PdfDocumentReader reader, CosValue? value) =>
        Assert.IsType<CosDictionary>(reader.Resolve(value ?? throw new InvalidOperationException("missing")));

    private static string Text(PdfDocumentReader reader, CosValue? value)
    {
        var bytes = Assert.IsType<CosString>(reader.Resolve(value ?? throw new InvalidOperationException("missing"))).Bytes;
        return bytes is [0xFE, 0xFF, ..] ? Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2) : Encoding.ASCII.GetString(bytes);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Output_OpensWithoutDiagnostics(string name)
    {
        var pdf = Cases[name]();
        var password = name is "rc4-128" or "aes-128" or "aes-256-r6" ? "user" : null;

        using var reader = Open(pdf, password);

        // Objects load lazily: resolve every one so a bad string or stream surfaces as a diagnostic or a null.
        for (var n = 1; n < reader.NextObjectNumber; n++)
        {
            Assert.False(reader.Resolve(new CosReference(n, 0)) is CosNull, $"object {n} did not load");
        }

        Assert.Empty(reader.Diagnostics);
        Assert.True(reader.CanSaveIncrementally);
        Assert.NotEmpty(reader.Pages);
        Assert.Equal(name.StartsWith("no acroform", StringComparison.Ordinal), reader.Catalog.Get(CosName.Get("AcroForm")) is null);
    }

    [Fact]
    public void Offsets_AreRealAndTheTailIsAWellFormedXref()
    {
        var pdf = new TestFormBuilder().Build();
        var text = Encoding.Latin1.GetString(pdf);
        var startxref = int.Parse(text[(text.LastIndexOf("startxref\n", StringComparison.Ordinal) + 10)..].Split('\n')[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.StartsWith("xref", text[startxref..], StringComparison.Ordinal);
        Assert.EndsWith("%%EOF\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Fields_AreReachableThroughTheAcroForm()
    {
        var b = new TestFormBuilder();
        var group = b.AddNode("grp");
        b.AddTextField("a", Box, value: "Dağı", maxLen: 5, parent: group);
        b.AddCheckBox("tick", [0, 0, 12, 12], onState: "1", isChecked: true);
        using var reader = Open(b.Build());

        var acro = Dict(reader, reader.Catalog.Get(CosName.Get("AcroForm")));
        var fields = Assert.IsType<CosArray>(reader.Resolve(acro.Get(CosName.Get("Fields"))!));
        Assert.Equal(2, fields.Count);

        var grp = Dict(reader, fields[0]);
        Assert.Equal("grp", Text(reader, grp.Get(CosName.Get("T"))));
        var kid = Dict(reader, Assert.IsType<CosArray>(reader.Resolve(grp.Get(CosName.Get("Kids"))!))[0]);
        Assert.Equal("a", Text(reader, kid.Get(CosName.Get("T"))));
        Assert.Equal("Dağı", Text(reader, kid.Get(CosName.Get("V"))));
        Assert.IsType<CosInteger>(kid.Get(CosName.Get("MaxLen")));

        var tick = Dict(reader, fields[1]);
        Assert.Equal("1", Assert.IsType<CosName>(tick.Get(CosName.Get("AS"))).Value);
        var normal = Dict(reader, Dict(reader, tick.Get(CosName.Get("AP"))).Get(CosName.Get("N")));
        Assert.True(normal.ContainsKey(CosName.Get("1")));
        Assert.True(normal.ContainsKey(CosName.Get("Off")));
    }

    [Fact]
    public void RadioGroup_HasOneWidgetPerButtonWithItsOwnOnState()
    {
        var b = new TestFormBuilder();
        b.AddRadioGroup("plan", [("monthly", [0, 0, 10, 10]), ("yearly", [20, 0, 30, 10])], selected: "yearly");
        using var reader = Open(b.Build());

        var acro = Dict(reader, reader.Catalog.Get(CosName.Get("AcroForm")));
        var group = Dict(reader, Assert.IsType<CosArray>(reader.Resolve(acro.Get(CosName.Get("Fields"))!))[0]);
        Assert.NotEqual(0, (int)Assert.IsType<CosInteger>(group.Get(CosName.Get("Ff"))).Value & TestFormBuilder.Flags.Radio);
        var kids = Assert.IsType<CosArray>(reader.Resolve(group.Get(CosName.Get("Kids"))!));
        Assert.Equal(2, kids.Count);
        Assert.Equal("Off", Assert.IsType<CosName>(Dict(reader, kids[0]).Get(CosName.Get("AS"))).Value);
        Assert.Equal("yearly", Assert.IsType<CosName>(Dict(reader, kids[1]).Get(CosName.Get("AS"))).Value);
    }

    [Fact]
    public void SignedField_PointsAtASigDictionaryAndSetsSigFlags()
    {
        var b = new TestFormBuilder();
        b.AddSignatureField("sig", Box, signed: true);
        using var reader = Open(b.Build());

        var acro = Dict(reader, reader.Catalog.Get(CosName.Get("AcroForm")));
        Assert.Equal(3, Assert.IsType<CosInteger>(acro.Get(CosName.Get("SigFlags"))).Value);
        var field = Dict(reader, Assert.IsType<CosArray>(reader.Resolve(acro.Get(CosName.Get("Fields"))!))[0]);
        var signature = Dict(reader, field.Get(CosName.Get("V")));
        Assert.Equal("Sig", Assert.IsType<CosName>(signature.Get(CosName.Get("Type"))).Value);
        Assert.IsType<CosArray>(signature.Get(CosName.Get("ByteRange")));
        Assert.IsType<CosString>(signature.Get(CosName.Get("Contents")));
    }

    [Theory]
    [InlineData("enc-rc4-128.pdf")]
    [InlineData("enc-aes-128.pdf")]
    [InlineData("enc-aes-256-r6.pdf")]
    public void EncryptionPassthrough_StringsAndStreamsDecryptToWhatWasWritten(string fixture)
    {
        using var reader = Open(EncryptedForm(fixture, "user"), "user");

        Assert.NotNull(reader.Security);
        var acro = Dict(reader, reader.Catalog.Get(CosName.Get("AcroForm")));
        Assert.Equal("/Helv 0 Tf 0 g", Text(reader, acro.Get(CosName.Get("DA"))));
        var fields = Assert.IsType<CosArray>(reader.Resolve(acro.Get(CosName.Get("Fields"))!));
        var text = Dict(reader, fields[0]);
        Assert.Equal("Ağrı", Text(reader, text.Get(CosName.Get("T"))));
        Assert.Equal("İş Şubesi", Text(reader, text.Get(CosName.Get("V"))));

        var check = Dict(reader, fields[1]);
        var onStream = Assert.IsType<CosStream>(reader.Resolve(Dict(reader, Dict(reader, check.Get(CosName.Get("AP"))).Get(CosName.Get("N"))).Get(CosName.Get("Yes"))!));
        Assert.Contains("ZaDb", Encoding.ASCII.GetString(reader.DecodeStream(onStream)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.4")]
    [InlineData("2.0")]
    public void Version_IsWrittenToTheHeader(string version)
    {
        var pdf = new TestFormBuilder { Version = version }.Build();
        Assert.StartsWith($"%PDF-{version}\n", Encoding.Latin1.GetString(pdf), StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownParent_Throws()
    {
        var b = new TestFormBuilder();
        Assert.Throws<ArgumentException>(() => b.AddTextField("x", Box, parent: "missing"));
    }

    [Fact]
    public void DuplicateName_Throws()
    {
        var b = new TestFormBuilder();
        b.AddTextField("x", Box);
        Assert.Throws<ArgumentException>(() => b.AddTextField("x", Box));
    }
}
