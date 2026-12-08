using System.Text;
using Charta.Cos;
using Charta.Reading;
using Xunit;

namespace Charta.Tests.Reading;

public class ObjectParserTests
{
    private static PdfObjectParser ParserFor(string text) => new(Encoding.Latin1.GetBytes(text));

    private static CosValue Parse(string text) => ParserFor(text).ParseObjectAt(0);

    [Fact]
    public void ParsesAllDirectTypes()
    {
        var dict = Assert.IsType<CosDictionary>(
            Parse(@"<< /A 1 /B -2.5 /C (x\)y) /D <414> /E [true null /N#20x] /F 3 0 R >>"));

        Assert.Equal(1, Assert.IsType<CosInteger>(dict.Get(CosName.Get("A"))).Value);
        Assert.Equal(-2.5, Assert.IsType<CosReal>(dict.Get(CosName.Get("B"))).Value);
        Assert.Equal("x)y", Encoding.ASCII.GetString(Assert.IsType<CosString>(dict.Get(CosName.Get("C"))).Bytes));
        Assert.Equal(new byte[] { 0x41, 0x40 }, Assert.IsType<CosString>(dict.Get(CosName.Get("D"))).Bytes);
        var array = Assert.IsType<CosArray>(dict.Get(CosName.Get("E")));
        Assert.True(Assert.IsType<CosBoolean>(array[0]).Value);
        Assert.Same(CosNull.Instance, array[1]);
        Assert.Equal("N x", Assert.IsType<CosName>(array[2]).Value);
        Assert.Equal(new CosReference(3, 0), Assert.IsType<CosReference>(dict.Get(CosName.Get("F"))));
    }

    [Fact]
    public void Numbers_SignsAndLeadingDot()
    {
        var array = Assert.IsType<CosArray>(Parse("[--5 +7 .5 -.25 4.]"));
        Assert.Equal(-5, Assert.IsType<CosInteger>(array[0]).Value);
        Assert.Equal(7, Assert.IsType<CosInteger>(array[1]).Value);
        Assert.Equal(0.5, Assert.IsType<CosReal>(array[2]).Value);
        Assert.Equal(-0.25, Assert.IsType<CosReal>(array[3]).Value);
        Assert.Equal(4.0, Assert.IsType<CosReal>(array[4]).Value);
    }

    [Fact]
    public void LiteralString_OctalAndContinuation()
    {
        // (a\101\<LF>\nb): octal escape, line continuation, \n escape.
        var s = Assert.IsType<CosString>(Parse("(a\\101\\\n\\nb)"));
        Assert.Equal("aA\nb"u8.ToArray(), s.Bytes);
    }

    [Fact]
    public void LiteralString_NestedParensAndEolNormalisation()
    {
        var s = Assert.IsType<CosString>(Parse("(a(b)c\r\nd\re)"));
        Assert.Equal("a(b)c\nd\ne"u8.ToArray(), s.Bytes);
    }

    [Fact]
    public void Comments_AreSkipped()
    {
        var array = Assert.IsType<CosArray>(Parse("[1 % comment ) ]\r 2]"));
        Assert.Equal(2, array.Count);
    }

    [Fact]
    public void IndirectStream_CrLfAfterKeyword()
    {
        var parser = ParserFor("5 0 obj << /Length 3 >> stream\r\nabc\r\nendstream endobj");
        var (id, value, _) = parser.ParseIndirectObjectAt(0, _ => null);
        Assert.Equal(new CosReference(5, 0), id);
        var stream = Assert.IsType<CosStream>(value);
        Assert.Equal("abc"u8.ToArray(), stream.Data);
        Assert.True(stream.PreEncoded);
        Assert.Equal(3, Assert.IsType<CosInteger>(stream.Dictionary.Get(CosNames.Length)).Value);
    }

    [Fact]
    public void IndirectStream_CrOnlyEndobj()
    {
        var parser = ParserFor("5 0 obj\r<< /Length 3 >>\rstream\rabc\rendstream\rendobj");
        var (id, value, end) = parser.ParseIndirectObjectAt(0, _ => null);
        Assert.Equal(new CosReference(5, 0), id);
        Assert.Equal("abc"u8.ToArray(), Assert.IsType<CosStream>(value).Data);
        Assert.Equal("5 0 obj\r<< /Length 3 >>\rstream\rabc\rendstream\rendobj".Length, end);
    }

    [Fact]
    public void IndirectStream_LfOnly()
    {
        var parser = ParserFor("5 0 obj\n<< /Length 3 >>\nstream\nabc\nendstream\nendobj\n");
        var (_, value, _) = parser.ParseIndirectObjectAt(0, _ => null);
        Assert.Equal("abc"u8.ToArray(), Assert.IsType<CosStream>(value).Data);
    }

    [Fact]
    public void IndirectStream_IndirectLengthResolved()
    {
        var parser = ParserFor("5 0 obj << /Length 9 0 R >> stream\nabc\nendstream endobj");
        var (_, value, _) = parser.ParseIndirectObjectAt(0, v =>
            v is CosReference { ObjectNumber: 9 } ? 3 : null);
        Assert.Equal("abc"u8.ToArray(), Assert.IsType<CosStream>(value).Data);
    }

    [Fact]
    public void IndirectStream_WrongOrUnknownLength_SearchesEndstream()
    {
        foreach (var length in new[] { "99", "1", "9 0 R" })
        {
            var parser = ParserFor($"5 0 obj << /Length {length} >> stream\r\nabc\r\nendstream endobj");
            var (_, value, _) = parser.ParseIndirectObjectAt(0, _ => null);
            Assert.Equal("abc"u8.ToArray(), Assert.IsType<CosStream>(value).Data);
        }
    }

    [Fact]
    public void IndirectObject_NonStream()
    {
        var parser = ParserFor("7 2 obj\n(hi)\nendobj\n");
        var (id, value, _) = parser.ParseIndirectObjectAt(0, _ => null);
        Assert.Equal(new CosReference(7, 2), id);
        Assert.IsType<CosString>(value);
    }

    [Fact]
    public void Malformed_ThrowsPdfFormatException()
    {
        var ex = Assert.Throws<PdfFormatException>(() => Parse("<< /A"));
        Assert.True(ex.Offset >= 0);
        Assert.Contains(ex.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("(abc")]
    [InlineData("<41")]
    [InlineData("[1 2")]
    [InlineData("<< 1 2 >>")]
    [InlineData("foo")]
    [InlineData("")]
    public void Malformed_Variants(string text) =>
        Assert.Throws<PdfFormatException>(() => Parse(text));

    [Fact]
    public void OffsetOutOfRange_Throws() =>
        Assert.Throws<PdfFormatException>(() => ParserFor("1").ParseObjectAt(50));

    [Fact]
    public void DeepNesting_IsBounded() =>
        Assert.Throws<PdfFormatException>(() => Parse(new string('[', 10_000)));

    [Fact]
    public void NestingWithinCap_Parses() => Assert.IsType<CosArray>(Parse(new string('[', 500) + new string(']', 500)));

    [Fact]
    public void Reals_AreExactDecimals()
    {
        var array = Assert.IsType<CosArray>(Parse("[0.3 0.7 -12.345 000.5]"));
        Assert.Equal(0.3, Assert.IsType<CosReal>(array[0]).Value);
        Assert.Equal(0.7, Assert.IsType<CosReal>(array[1]).Value);
        Assert.Equal(-12.345, Assert.IsType<CosReal>(array[2]).Value);
        Assert.Equal(0.5, Assert.IsType<CosReal>(array[3]).Value);
    }

    [Fact]
    public void HugeNumber_IsRejectedNotInfinity() =>
        Assert.Throws<PdfFormatException>(() => Parse("[" + new string('9', 400) + "]"));

    [Fact]
    public void HugeIntegerWithinDouble_BecomesFiniteReal()
    {
        var array = Assert.IsType<CosArray>(Parse("[99999999999999999999]"));
        Assert.True(double.IsFinite(Assert.IsType<CosReal>(array[0]).Value));
    }

    [Fact]
    public void GenerationAbove65535_IsNotAReference()
    {
        // Documented choice: "1 65536 R" is not a reference, so the stray R is a parse error.
        Assert.Throws<PdfFormatException>(() => Parse("[1 65536 R]"));
        Assert.Equal(65535, Assert.IsType<CosReference>(Assert.IsType<CosArray>(Parse("[1 65535 R]"))[0]).Generation);
    }

    [Fact]
    public void IndirectHeader_GenerationAbove65535_Throws() =>
        Assert.Throws<PdfFormatException>(() => ParserFor("1 65536 obj null endobj").ParseIndirectObjectAt(0, _ => null));
}
