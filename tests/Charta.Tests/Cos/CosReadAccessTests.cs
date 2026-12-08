using System.Text;
using Charta.Cos;
using Xunit;

namespace Charta.Tests.Cos;

public class CosReadAccessTests
{
    private sealed class RecordingEncryptor : IStreamEncryptor
    {
        public List<(int Number, int Generation)> Calls { get; } = [];

        public List<bool> IsStream { get; } = [];

        public byte[] EncryptData(ReadOnlySpan<byte> data, int objectNumber, int generation, bool isStream)
        {
            Calls.Add((objectNumber, generation));
            IsStream.Add(isStream);
            return data.ToArray();
        }
    }

    private static string Serialize(CosValue value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new PdfWriter(buffer))
        {
            value.Write(writer);
        }

        return Encoding.Latin1.GetString(buffer.ToArray());
    }

    [Fact]
    public void Dictionary_TryGetValue_Remove_Entries()
    {
        var dict = new CosDictionary
        {
            [CosName.Get("A")] = new CosInteger(1),
            [CosName.Get("B")] = new CosInteger(2),
        };

        Assert.True(dict.TryGetValue(CosName.Get("A"), out var a));
        Assert.Equal(1, Assert.IsType<CosInteger>(a).Value);
        Assert.Null(dict.Get(CosName.Get("Missing")));
        Assert.True(dict.Remove(CosName.Get("A")));
        Assert.False(dict.Remove(CosName.Get("A")));
        Assert.Equal(1, dict.Count);
        Assert.Equal([CosName.Get("B")], dict.Entries.Select(e => e.Key).ToArray());
    }

    [Fact]
    public void Array_Indexer_And_RemoveAt()
    {
        var array = CosArray.OfIntegers(1, 2, 3);
        array[1] = new CosInteger(9);
        Assert.Equal(9, Assert.IsType<CosInteger>(array[1]).Value);
        array.RemoveAt(0);
        Assert.Equal(2, array.Count);
        Assert.Equal([9L, 3L], array.Items.Select(i => ((CosInteger)i).Value).ToArray());
    }

    [Fact]
    public void Boolean_ExposesValue()
    {
        Assert.True(CosBoolean.Of(true).Value);
        Assert.False(CosBoolean.Of(false).Value);
    }

    [Fact]
    public void Reference_WritesGeneration()
    {
        Assert.Equal("12 3 R", Serialize(new CosReference(12, 3)));
        Assert.Equal("12 0 R", Serialize(new CosReference(12)));
        Assert.Equal(new CosReference(12, 3), new CosReference(12, 3));
        Assert.NotEqual(new CosReference(12, 3), new CosReference(12, 4));
        Assert.Equal(new CosReference(12, 3).GetHashCode(), new CosReference(12, 3).GetHashCode());
    }

    [Fact]
    public void PreEncodedStream_IsWrittenVerbatim()
    {
        byte[] data = [0x78, 0x9C, 0x01, 0x02, 0x03, 0xFE];
        var stream = new CosStream(data) { PreEncoded = true };
        stream.Dictionary[CosNames.Filter] = CosNames.FlateDecode;

        using var buffer = new MemoryStream();
        using (var writer = new PdfWriter(buffer, new PdfWriterOptions { CompressStreams = true }))
        {
            stream.Write(writer);
        }

        var bytes = buffer.ToArray();
        var text = Encoding.Latin1.GetString(bytes);
        Assert.Contains(Encoding.Latin1.GetString(data), text);
        Assert.Equal(1, text.Split("/Filter").Length - 1);
        Assert.Contains("/Length 6", text);
    }

    [Fact]
    public void Encryptor_ReceivesObjectNumber()
    {
        var encryptor = new RecordingEncryptor();
        using var buffer = new MemoryStream();
        using (var writer = new PdfWriter(buffer) { Encryptor = encryptor })
        {
            CosReference reference = null!;
            for (var i = 0; i < 7; i++)
            {
                reference = writer.Allocate();
            }

            writer.WriteObject(reference, CosString.FromAscii("hi"));
        }

        Assert.Equal([(7, 0)], encryptor.Calls);
    }

    [Fact]
    public void Encryptor_ReceivesStringOrStreamKind()
    {
        var encryptor = new RecordingEncryptor();
        using var buffer = new MemoryStream();
        using (var writer = new PdfWriter(buffer) { Encryptor = encryptor })
        {
            writer.WriteObject(writer.Allocate(), CosString.FromAscii("hi"));
            writer.WriteObject(writer.Allocate(), new CosStream([1, 2, 3]) { AllowCompression = false });
        }

        Assert.Equal([false, true], encryptor.IsStream);
    }
}
