using Charta.Cos;

namespace Charta.Reading;

/// <summary>
/// Recursive-descent parser that turns bytes into COS values (ISO 32000-2 §7.3) and indirect objects
/// (§7.3.10). Nesting is capped so hostile input cannot overflow the stack. Malformed input throws only
/// <see cref="PdfFormatException"/>.
/// </summary>
internal sealed class PdfObjectParser(ReadOnlyMemory<byte> data)
{
    /// <summary>Maximum array/dictionary nesting depth.</summary>
    internal const int MaxDepth = 512;

    /// <summary>Largest generation number (ISO 32000-2 §7.5.4); a larger second integer is not part of a reference.</summary>
    internal const long MaxGeneration = 65535;

    private static ReadOnlySpan<byte> Obj => "obj"u8;

    private static ReadOnlySpan<byte> EndObj => "endobj"u8;

    private static ReadOnlySpan<byte> Stream => "stream"u8;

    private static ReadOnlySpan<byte> EndStream => "endstream"u8;

    private readonly ReadOnlyMemory<byte> _data = data;
    private readonly PdfLexer _lexer = new(data);

    /// <summary>Called with the stream's data offset when a /Length was wrong, missing or unresolvable.</summary>
    public Action<long>? StreamLengthCorrected { get; set; }

    /// <summary>Position just after the last token read (used to find what follows a parsed value).</summary>
    public long Position => _lexer.Position;

    /// <summary>Parses a single direct value starting at <paramref name="offset"/>.</summary>
    public CosValue ParseObjectAt(long offset)
    {
        Seek(offset);
        return ParseValue(_lexer.Next(), 0);
    }

    /// <summary>
    /// Parses <c>N G obj … endobj</c> at <paramref name="offset"/>. For a stream, <paramref name="resolveLength"/>
    /// resolves an indirect /Length; returning null (or a length that does not lead to <c>endstream</c>)
    /// makes the parser search for the <c>endstream</c> keyword instead.
    /// </summary>
    public (CosReference Id, CosValue Value, long EndOffset) ParseIndirectObjectAt(
        long offset, Func<CosValue, long?> resolveLength)
    {
        Seek(offset);
        var number = _lexer.Next();
        var generation = _lexer.Next();
        var keyword = _lexer.Next();
        if (number.Kind != PdfTokenKind.Integer || generation.Kind != PdfTokenKind.Integer || !keyword.IsKeyword(Obj)
            || number.Integer is < 0 or > int.MaxValue || generation.Integer is < 0 or > MaxGeneration)
        {
            throw new PdfFormatException("Expected 'N G obj'", offset);
        }

        var id = new CosReference((int)number.Integer, (int)generation.Integer);
        var first = _lexer.Next();
        if (first.IsKeyword(EndObj))
        {
            return (id, CosNull.Instance, _lexer.Position);
        }

        var value = ParseValue(first, 0);
        var afterValue = _lexer.Position;
        var next = _lexer.Next();
        if (value is CosDictionary dictionary && next.IsKeyword(Stream))
        {
            var stream = ReadStream(dictionary, resolveLength);
            var afterStream = _lexer.Position;
            if (!_lexer.Next().IsKeyword(EndObj))
            {
                _lexer.Position = afterStream;
            }

            return (id, stream, _lexer.Position);
        }

        if (!next.IsKeyword(EndObj))
        {
            _lexer.Position = afterValue;
        }

        return (id, value, _lexer.Position);
    }

    private void Seek(long offset)
    {
        if (offset < 0 || offset > _data.Length)
        {
            throw new PdfFormatException("Offset outside the file", offset);
        }

        _lexer.Position = offset;
    }

    private CosValue ParseValue(PdfToken token, int depth)
    {
        switch (token.Kind)
        {
            case PdfTokenKind.Integer:
                return ParseIntegerOrReference(token);
            case PdfTokenKind.Real:
                return new CosReal(token.Real);
            case PdfTokenKind.String:
                return new CosString(token.Bytes!);
            case PdfTokenKind.Name:
                return token.Name!;
            case PdfTokenKind.ArrayOpen:
                return ParseArray(depth + 1, token.Start);
            case PdfTokenKind.DictOpen:
                return ParseDictionary(depth + 1, token.Start);
            case PdfTokenKind.Keyword when token.IsKeyword("true"u8):
                return CosBoolean.True;
            case PdfTokenKind.Keyword when token.IsKeyword("false"u8):
                return CosBoolean.False;
            case PdfTokenKind.Keyword when token.IsKeyword("null"u8):
                return CosNull.Instance;
            default:
                throw new PdfFormatException($"Unexpected {PdfLexer.Describe(token)}", token.Start);
        }
    }

    private CosValue ParseIntegerOrReference(PdfToken token)
    {
        if (token.Integer is >= 0 and <= int.MaxValue)
        {
            var saved = _lexer.Position;
            var generation = _lexer.Next();
            if (generation is { Kind: PdfTokenKind.Integer, Integer: >= 0 and <= MaxGeneration }
                && _lexer.Next().IsKeyword("R"u8))
            {
                return new CosReference((int)token.Integer, (int)generation.Integer);
            }

            _lexer.Position = saved;
        }

        return new CosInteger(token.Integer);
    }

    private CosArray ParseArray(int depth, long start)
    {
        if (depth > MaxDepth)
        {
            throw new PdfFormatException("Nesting too deep", start);
        }

        var array = new CosArray();
        while (true)
        {
            var token = _lexer.Next();
            switch (token.Kind)
            {
                case PdfTokenKind.ArrayClose:
                    return array;
                case PdfTokenKind.Eof:
                    throw new PdfFormatException("Unterminated array", start);
                default:
                    array.Add(ParseValue(token, depth));
                    break;
            }
        }
    }

    private CosDictionary ParseDictionary(int depth, long start)
    {
        if (depth > MaxDepth)
        {
            throw new PdfFormatException("Nesting too deep", start);
        }

        var dictionary = new CosDictionary();
        while (true)
        {
            var key = _lexer.Next();
            if (key.Kind == PdfTokenKind.DictClose)
            {
                return dictionary;
            }

            if (key.Kind == PdfTokenKind.Eof)
            {
                throw new PdfFormatException("Unterminated dictionary", start);
            }

            if (key.Kind != PdfTokenKind.Name)
            {
                throw new PdfFormatException("Dictionary key is not a name", key.Start);
            }

            var valueToken = _lexer.Next();
            if (valueToken.Kind == PdfTokenKind.Eof)
            {
                throw new PdfFormatException("Unterminated dictionary", start);
            }

            dictionary[key.Name!] = ParseValue(valueToken, depth);
        }
    }

    /// <summary>
    /// Reads stream data after the <c>stream</c> keyword (§7.3.8.1). The keyword is followed by CRLF or LF;
    /// a lone CR is tolerated. The data is copied verbatim (it is still filter-encoded and, if the file is
    /// encrypted, still ciphertext).
    /// </summary>
    private CosStream ReadStream(CosDictionary dictionary, Func<CosValue, long?> resolveLength)
    {
        var span = _data.Span;
        var pos = (int)_lexer.Position;
        var spaces = pos;
        while (spaces < span.Length && span[spaces] is 32 or 9)
        {
            spaces++;
        }

        if (spaces < span.Length && span[spaces] == 13)
        {
            pos = spaces + 1 < span.Length && span[spaces + 1] == 10 ? spaces + 2 : spaces + 1;
        }
        else if (spaces < span.Length && span[spaces] == 10)
        {
            pos = spaces + 1;
        }

        var dataStart = pos;
        long? length = null;
        if (dictionary.TryGetValue(CosNames.Length, out var lengthValue))
        {
            length = lengthValue is CosInteger integer ? integer.Value : resolveLength(lengthValue);
        }

        int dataEnd;
        var afterEndStream = -1;
        if (length is >= 0 && length <= span.Length - dataStart
            && EndStreamFollows(span, dataStart + (int)length.Value, out afterEndStream))
        {
            dataEnd = dataStart + (int)length.Value;
        }
        else
        {
            var found = span[dataStart..].IndexOf(EndStream);
            if (found < 0)
            {
                throw new PdfFormatException("Stream has no endstream", dataStart);
            }

            StreamLengthCorrected?.Invoke(dataStart);

            dataEnd = dataStart + found;
            afterEndStream = dataEnd + EndStream.Length;

            // Strip at most one EOL that belongs to the keyword line, not to the data.
            if (dataEnd > dataStart && span[dataEnd - 1] == 10)
            {
                dataEnd--;
                if (dataEnd > dataStart && span[dataEnd - 1] == 13)
                {
                    dataEnd--;
                }
            }
            else if (dataEnd > dataStart && span[dataEnd - 1] == 13)
            {
                dataEnd--;
            }
        }

        _lexer.Position = afterEndStream;
        var stream = new CosStream(span[dataStart..dataEnd].ToArray()) { PreEncoded = true };
        foreach (var (key, value) in dictionary.Entries)
        {
            stream.Dictionary[key] = value;
        }

        return stream;
    }

    private static bool EndStreamFollows(ReadOnlySpan<byte> span, int position, out int after)
    {
        var p = position;
        while (p < span.Length && PdfLexer.IsWhite(span[p]))
        {
            p++;
        }

        if (span[p..].StartsWith(EndStream))
        {
            after = p + EndStream.Length;
            return true;
        }

        after = -1;
        return false;
    }
}
