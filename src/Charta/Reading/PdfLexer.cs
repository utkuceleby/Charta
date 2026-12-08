using System.Globalization;
using System.Text;
using Charta.Cos;

namespace Charta.Reading;

/// <summary>Kinds of token produced by <see cref="PdfLexer"/> (ISO 32000-2 §7.2).</summary>
internal enum PdfTokenKind
{
    Eof,
    Integer,
    Real,
    Name,
    String,
    ArrayOpen,
    ArrayClose,
    DictOpen,
    DictClose,

    /// <summary>A bare word such as <c>obj</c>, <c>R</c>, <c>true</c>, <c>stream</c>.</summary>
    Keyword,

    /// <summary>A stray delimiter such as <c>{</c>, <c>}</c> or <c>)</c>.</summary>
    Other,
}

/// <summary>One lexical token. Keyword text stays a slice of the input so no string is allocated per token.</summary>
internal readonly struct PdfToken
{
    public PdfTokenKind Kind { get; init; }

    public long Start { get; init; }

    public long Integer { get; init; }

    public double Real { get; init; }

    /// <summary>String bytes (decoded) for <see cref="PdfTokenKind.String"/>.</summary>
    public byte[]? Bytes { get; init; }

    /// <summary>The name (raw bytes, <c>#xx</c> decoded) for <see cref="PdfTokenKind.Name"/>.</summary>
    public CosName? Name { get; init; }

    /// <summary>Raw bytes of a keyword or stray delimiter.</summary>
    public ReadOnlyMemory<byte> Raw { get; init; }

    public bool IsKeyword(ReadOnlySpan<byte> keyword) =>
        Kind == PdfTokenKind.Keyword && Raw.Span.SequenceEqual(keyword);
}

/// <summary>
/// Tokenizer over a byte buffer (ISO 32000-2 §7.2). Skips white space and comments, and decodes names,
/// literal and hexadecimal strings and numbers. Never throws anything but <see cref="PdfFormatException"/>.
/// </summary>
internal sealed class PdfLexer(ReadOnlyMemory<byte> data)
{
    private readonly ReadOnlyMemory<byte> _data = data;

    /// <summary>Current read position.</summary>
    public long Position { get; set; }

    public long Length => _data.Length;

    public ReadOnlyMemory<byte> Data => _data;

    /// <summary>White space characters per Table 1: NUL, HT, LF, FF, CR, SP.</summary>
    public static bool IsWhite(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    /// <summary>Delimiter characters per Table 2.</summary>
    public static bool IsDelimiter(byte b) =>
        b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}'
            or (byte)'/' or (byte)'%';

    private static bool IsRegular(byte b) => !IsWhite(b) && !IsDelimiter(b);

    /// <summary>Skips white space and comments.</summary>
    public void SkipWhiteAndComments()
    {
        var span = _data.Span;
        while (Position < span.Length)
        {
            var b = span[(int)Position];
            if (IsWhite(b))
            {
                Position++;
            }
            else if (b == (byte)'%')
            {
                while (Position < span.Length && span[(int)Position] is not (10 or 13))
                {
                    Position++;
                }
            }
            else
            {
                break;
            }
        }
    }

    /// <summary>Reads the next token, advancing <see cref="Position"/>.</summary>
    public PdfToken Next()
    {
        SkipWhiteAndComments();
        var span = _data.Span;
        var start = Position;
        if (start >= span.Length)
        {
            return new PdfToken { Kind = PdfTokenKind.Eof, Start = start };
        }

        var b = span[(int)start];
        switch (b)
        {
            case (byte)'[':
                Position++;
                return new PdfToken { Kind = PdfTokenKind.ArrayOpen, Start = start };
            case (byte)']':
                Position++;
                return new PdfToken { Kind = PdfTokenKind.ArrayClose, Start = start };
            case (byte)'<':
                if (start + 1 < span.Length && span[(int)start + 1] == (byte)'<')
                {
                    Position += 2;
                    return new PdfToken { Kind = PdfTokenKind.DictOpen, Start = start };
                }

                return new PdfToken { Kind = PdfTokenKind.String, Start = start, Bytes = ReadHexString() };
            case (byte)'>':
                if (start + 1 < span.Length && span[(int)start + 1] == (byte)'>')
                {
                    Position += 2;
                    return new PdfToken { Kind = PdfTokenKind.DictClose, Start = start };
                }

                Position++;
                return new PdfToken { Kind = PdfTokenKind.Other, Start = start, Raw = _data.Slice((int)start, 1) };
            case (byte)'(':
                return new PdfToken { Kind = PdfTokenKind.String, Start = start, Bytes = ReadLiteralString() };
            case (byte)'/':
                return new PdfToken { Kind = PdfTokenKind.Name, Start = start, Name = ReadName() };
            case (byte)')' or (byte)'{' or (byte)'}':
                Position++;
                return new PdfToken { Kind = PdfTokenKind.Other, Start = start, Raw = _data.Slice((int)start, 1) };
        }

        var end = start;
        while (end < span.Length && IsRegular(span[(int)end]))
        {
            end++;
        }

        Position = end;
        var word = _data.Slice((int)start, (int)(end - start));
        if (TryParseNumber(word.Span, out var integer, out var real, out var isReal))
        {
            return isReal
                ? new PdfToken { Kind = PdfTokenKind.Real, Start = start, Real = real, Raw = word }
                : new PdfToken { Kind = PdfTokenKind.Integer, Start = start, Integer = integer, Raw = word };
        }

        return new PdfToken { Kind = PdfTokenKind.Keyword, Start = start, Raw = word };
    }

    /// <summary>
    /// Parses a number (§7.3.3): optional sign(s), digits with at most one decimal point. Repeated
    /// signs (<c>--5</c>) as written by some producers are tolerated and read as the first sign.
    /// </summary>
    private static bool TryParseNumber(ReadOnlySpan<byte> word, out long integer, out double real, out bool isReal)
    {
        integer = 0;
        real = 0;
        isReal = false;
        var i = 0;
        var negative = false;
        if (i < word.Length && word[i] is (byte)'+' or (byte)'-')
        {
            negative = word[i] == (byte)'-';
            i++;
            while (i < word.Length && word[i] is (byte)'+' or (byte)'-')
            {
                i++;
            }
        }

        var digitsStart = i;
        var digits = 0;
        var seenDot = false;
        var intPart = 0UL;
        var overflow = false;
        for (; i < word.Length; i++)
        {
            var c = word[i];
            if (c is >= (byte)'0' and <= (byte)'9')
            {
                digits++;
                var d = c - (byte)'0';
                if (!seenDot)
                {
                    if (intPart > (long.MaxValue - (ulong)d) / 10)
                    {
                        overflow = true;
                    }
                    else
                    {
                        intPart = (intPart * 10) + (ulong)d;
                    }
                }
            }
            else if (c == (byte)'.' && !seenDot)
            {
                seenDot = true;
            }
            else
            {
                return false;
            }
        }

        if (digits == 0)
        {
            return false;
        }

        if (seenDot || overflow)
        {
            // Exact decimal conversion; a token too large for a double is not a number.
            var text = Encoding.ASCII.GetString(word[digitsStart..]);
            if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out real)
                || !double.IsFinite(real))
            {
                real = 0;
                return false;
            }

            isReal = true;
            if (negative)
            {
                real = -real;
            }

            return true;
        }

        integer = negative ? -(long)intPart : (long)intPart;
        return true;
    }

    private CosName ReadName()
    {
        var span = _data.Span;
        var pos = (int)Position + 1; // skip '/'
        var begin = pos;
        var hasEscape = false;
        while (pos < span.Length && IsRegular(span[pos]))
        {
            if (span[pos] == (byte)'#')
            {
                hasEscape = true;
            }

            pos++;
        }

        Position = pos;
        var raw = span[begin..pos];
        if (!hasEscape)
        {
            return CosName.FromBytes(raw);
        }

        var buffer = new byte[raw.Length];
        var n = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'#' && i + 2 < raw.Length && HexValue(raw[i + 1]) >= 0 && HexValue(raw[i + 2]) >= 0)
            {
                buffer[n++] = (byte)((HexValue(raw[i + 1]) << 4) | HexValue(raw[i + 2]));
                i += 2;
            }
            else
            {
                buffer[n++] = raw[i];
            }
        }

        return CosName.FromBytes(buffer.AsSpan(0, n));
    }

    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - (byte)'0',
        >= (byte)'a' and <= (byte)'f' => b - (byte)'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - (byte)'A' + 10,
        _ => -1,
    };

    private byte[] ReadHexString()
    {
        var span = _data.Span;
        var start = Position;
        var pos = (int)start + 1; // skip '<'
        var result = new List<byte>();
        var high = -1;
        while (pos < span.Length)
        {
            var c = span[pos++];
            if (c == (byte)'>')
            {
                if (high >= 0)
                {
                    result.Add((byte)(high << 4)); // odd length: pad with 0 (§7.3.4.3)
                }

                Position = pos;
                return result.ToArray();
            }

            var v = HexValue(c);
            if (v < 0)
            {
                continue; // white space and stray characters are ignored
            }

            if (high < 0)
            {
                high = v;
            }
            else
            {
                result.Add((byte)((high << 4) | v));
                high = -1;
            }
        }

        throw new PdfFormatException("Unterminated hexadecimal string", start);
    }

    private byte[] ReadLiteralString()
    {
        var span = _data.Span;
        var start = Position;
        var pos = (int)start + 1; // skip '('
        var depth = 1;
        var result = new List<byte>();
        while (pos < span.Length)
        {
            var c = span[pos++];
            switch (c)
            {
                case (byte)'(':
                    depth++;
                    result.Add(c);
                    break;
                case (byte)')':
                    depth--;
                    if (depth == 0)
                    {
                        Position = pos;
                        return result.ToArray();
                    }

                    result.Add(c);
                    break;
                case 13: // CR or CRLF read as a single LF (§7.3.4.2)
                    if (pos < span.Length && span[pos] == 10)
                    {
                        pos++;
                    }

                    result.Add(10);
                    break;
                case (byte)'\\':
                    if (pos >= span.Length)
                    {
                        goto unterminated;
                    }

                    var e = span[pos++];
                    switch (e)
                    {
                        case (byte)'n': result.Add(10); break;
                        case (byte)'r': result.Add(13); break;
                        case (byte)'t': result.Add(9); break;
                        case (byte)'b': result.Add(8); break;
                        case (byte)'f': result.Add(12); break;
                        case 13: // line continuation
                            if (pos < span.Length && span[pos] == 10)
                            {
                                pos++;
                            }

                            break;
                        case 10:
                            break;
                        case >= (byte)'0' and <= (byte)'7':
                            var value = e - (byte)'0';
                            for (var k = 0; k < 2 && pos < span.Length && span[pos] is >= (byte)'0' and <= (byte)'7'; k++)
                            {
                                value = (value << 3) | (span[pos++] - (byte)'0');
                            }

                            result.Add((byte)(value & 0xFF));
                            break;
                        default: // \( \) \\ and unknown escapes: the backslash is ignored
                            result.Add(e);
                            break;
                    }

                    break;
                default:
                    result.Add(c);
                    break;
            }
        }

    unterminated:
        throw new PdfFormatException("Unterminated literal string", start);
    }

    /// <summary>Formats a keyword for diagnostics.</summary>
    internal static string Describe(PdfToken token) => token.Kind switch
    {
        PdfTokenKind.Eof => "end of file",
        PdfTokenKind.Integer => token.Integer.ToString(CultureInfo.InvariantCulture),
        PdfTokenKind.Keyword or PdfTokenKind.Other => Encoding.Latin1.GetString(token.Raw.Span),
        _ => token.Kind.ToString(),
    };
}
