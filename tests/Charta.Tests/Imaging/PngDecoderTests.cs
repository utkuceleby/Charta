using Charta.Imaging;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Imaging;

public class PngDecoderTests
{
    // 2x2 RGB8: red, green / blue, white.
    private static readonly byte[] Rgb2X2 =
    [
        255, 0, 0, 0, 255, 0,
        0, 0, 255, 255, 255, 255,
    ];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Decode_RecoversPixels_ThroughEveryFilterType(byte filterType)
    {
        var png = PngFixtures.Build(2, 2, 8, colorType: 2, Rgb2X2, filterType);

        var decoded = PngDecoder.Decode(png);

        Assert.Equal(2, decoded.Width);
        Assert.Equal(2, decoded.Height);
        Assert.Equal(8, decoded.BitsPerComponent);
        Assert.Equal(PngColorSpace.Rgb, decoded.ColorSpace);
        Assert.Equal(Rgb2X2, decoded.PixelData);
        Assert.Null(decoded.Alpha);
    }

    [Fact]
    public void Decode_SplitsRgbaIntoColorAndSMask()
    {
        byte[] rgba =
        [
            255, 0, 0, 255, 0, 255, 0, 128,
            0, 0, 255, 0, 255, 255, 255, 64,
        ];
        var png = PngFixtures.Build(2, 2, 8, colorType: 6, rgba, filterType: 4);

        var decoded = PngDecoder.Decode(png);

        Assert.Equal(Rgb2X2, decoded.PixelData);
        Assert.Equal(new byte[] { 255, 128, 0, 64 }, decoded.Alpha);
    }

    [Fact]
    public void Decode_GrayscaleAlpha_SplitsChannels()
    {
        byte[] grayAlpha = [10, 255, 20, 0];
        var png = PngFixtures.Build(2, 1, 8, colorType: 4, grayAlpha);

        var decoded = PngDecoder.Decode(png);

        Assert.Equal(PngColorSpace.Gray, decoded.ColorSpace);
        Assert.Equal(new byte[] { 10, 20 }, decoded.PixelData);
        Assert.Equal(new byte[] { 255, 0 }, decoded.Alpha);
    }

    [Fact]
    public void Decode_SixteenBit_KeepsBigEndianSamples()
    {
        byte[] gray16 = [0x12, 0x34, 0xAB, 0xCD];
        var png = PngFixtures.Build(2, 1, 16, colorType: 0, gray16);

        var decoded = PngDecoder.Decode(png);

        Assert.Equal(16, decoded.BitsPerComponent);
        Assert.Equal(gray16, decoded.PixelData);
    }

    [Fact]
    public void Decode_IndexedWithTransparency_BuildsAlphaFromPalette()
    {
        // 4-bit indexed, 3x1: indices 0, 1, 2 packed into two bytes.
        byte[] indices = [0x01, 0x20];
        byte[] palette = [255, 0, 0, 0, 255, 0, 0, 0, 255];
        byte[] trns = [255, 0]; // index 0 opaque, index 1 transparent, index 2 defaults to opaque
        var png = PngFixtures.Build(3, 1, 4, colorType: 3, indices, palette: palette, transparency: trns);

        var decoded = PngDecoder.Decode(png);

        Assert.Equal(PngColorSpace.Indexed, decoded.ColorSpace);
        Assert.Equal(indices, decoded.PixelData); // stays packed for PDF
        Assert.Equal(palette, decoded.Palette);
        Assert.Equal(new byte[] { 255, 0, 255 }, decoded.Alpha);
    }

    [Fact]
    public void Decode_RejectsInterlacedPngs_WithClearMessage()
    {
        var png = PngFixtures.Build(2, 2, 8, colorType: 2, Rgb2X2, interlace: 1);

        var ex = Assert.Throws<ImageFormatException>(() => PngDecoder.Decode(png));
        Assert.Contains("Interlaced", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Decode_GarbageInput_ThrowsOnlyImageFormatException()
    {
        var valid = PngFixtures.Build(2, 2, 8, colorType: 2, Rgb2X2);
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            byte[] data;
            if (seed % 2 == 0)
            {
                data = (byte[])valid.Clone();
                for (var i = 0; i < 6; i++)
                {
                    data[random.Next(8, data.Length)] = (byte)random.Next(256); // keep the signature
                }
            }
            else
            {
                data = new byte[random.Next(0, 200)];
                random.NextBytes(data);
            }

            try
            {
                _ = PngDecoder.Decode(data);
            }
            catch (ImageFormatException)
            {
            }
        }
    }

    [Fact]
    public void Decode_MalformedZlibStream_ThrowsImageFormatException()
    {
        // Regression: a fuzz-found PNG whose IDAT is not valid zlib once raised a raw ZLibException.
        var data = Convert.FromHexString(
            "89504e470d0a1a0a0000000d4948445200000002000000010800000000000000000000000b" +
            "49444154787d016360e00200000d000b000000000000000049454e4400000000");

        Assert.Throws<ImageFormatException>(() => PngDecoder.Decode(data));
    }

    [Fact]
    public void Decode_WidthThatOverflowsRowBytes_ThrowsImageFormatExceptionCheaply()
    {
        var png = PngFixtures.BuildRaw(134_217_728, 1, 8, colorType: 6, Zlib(new byte[2]));

        var allocated = Allocated(() => Assert.Throws<ImageFormatException>(() => PngDecoder.Decode(png)));

        Assert.True(allocated < 16 * 1024 * 1024, $"Allocated {allocated} bytes.");
    }

    [Fact]
    public void Decode_RowBytesPastIntRange_IsRejectedBeforeInflating()
    {
        // 40,000,000 x 1 RGBA16 stays under the pixel budget, but width * bits per pixel exceeds int.
        var png = PngFixtures.BuildRaw(40_000_000, 1, 16, colorType: 6, Zlib(new byte[2]));

        var allocated = Allocated(() => Assert.Throws<ImageFormatException>(() => PngDecoder.Decode(png)));

        Assert.True(allocated < 16 * 1024 * 1024, $"Allocated {allocated} bytes.");
    }

    [Fact]
    public void Decode_MoreThan50Megapixels_IsRejectedBeforeInflating()
    {
        var png = PngFixtures.BuildRaw(10_000, 5_001, 8, colorType: 0, Zlib(new byte[2]));

        var allocated = Allocated(() => Assert.Throws<ImageFormatException>(() => PngDecoder.Decode(png)));

        Assert.True(allocated < 16 * 1024 * 1024, $"Allocated {allocated} bytes.");
    }

    [Fact]
    public void Decode_InflatedDataOver256MB_IsRejectedBeforeInflating()
    {
        // 49 megapixels of 16-bit RGBA is about 392 MB of raw scanlines.
        var png = PngFixtures.BuildRaw(7_000, 7_000, 16, colorType: 6, Zlib(new byte[2]));

        var allocated = Allocated(() => Assert.Throws<ImageFormatException>(() => PngDecoder.Decode(png)));

        Assert.True(allocated < 16 * 1024 * 1024, $"Allocated {allocated} bytes.");
    }

    [Fact]
    public void Decode_HeaderWithTooLittleImageData_IsRejectedBeforeInflating()
    {
        // 11,000 x 4,500 RGBA8 is within both budgets (about 198 MB of scanlines), but a few bytes of
        // compressed data can never inflate to that size.
        var png = PngFixtures.BuildRaw(11_000, 4_500, 8, colorType: 6, Zlib(new byte[2]));

        var allocated = Allocated(() => Assert.Throws<ImageFormatException>(() => PngDecoder.Decode(png)));

        Assert.True(allocated < 16 * 1024 * 1024, $"Allocated {allocated} bytes.");
    }

    [Fact]
    public void Decode_AtThePixelBudget_StillDecodes()
    {
        // 10,000 x 5,000 is exactly 50 megapixels; 1-bit gray keeps the buffers small.
        const int width = 10_000, height = 5_000;
        var rowBytes = (width + 7) / 8;
        var rows = new byte[height * (rowBytes + 1)];
        var png = PngFixtures.BuildRaw(width, height, 1, colorType: 0, Zlib(rows));

        var decoded = PngDecoder.Decode(png);

        Assert.Equal(width, decoded.Width);
        Assert.Equal(height, decoded.Height);
        Assert.Equal(rowBytes * height, decoded.PixelData.Length);
    }

    private static byte[] Zlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(output, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    private static long Allocated(Action action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}

public class JpegParserTests
{
    [Fact]
    public void Parse_ReadsFrameHeader()
    {
        var jpeg = PngFixtures.BuildJpegHeader(640, 480);

        var info = JpegParser.Parse(jpeg);

        Assert.Equal(640, info.Width);
        Assert.Equal(480, info.Height);
        Assert.Equal(3, info.Components);
        Assert.Equal(8, info.BitsPerComponent);
    }

    [Fact]
    public void Parse_GrayscaleSingleComponent()
    {
        var info = JpegParser.Parse(PngFixtures.BuildJpegHeader(10, 20, components: 1));

        Assert.Equal(1, info.Components);
    }

    [Fact]
    public void Parse_RejectsNonJpeg()
    {
        Assert.Throws<ImageFormatException>(() => JpegParser.Parse(new byte[] { 1, 2, 3, 4 }));
    }

    [Fact]
    public void Parse_FillBytesToEndOfFile_ThrowsImageFormatException()
    {
        // Regression: a fuzz-found JPEG whose marker fill bytes run to EOF once indexed past the end.
        var data = Convert.FromHexString("ffd8ffe000104a46de46000101ffff000000f9ffffffffffffffff");

        Assert.Throws<ImageFormatException>(() => JpegParser.Parse(data));
    }

    [Fact]
    public void Parse_GarbageInput_ThrowsOnlyImageFormatException()
    {
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            var data = new byte[random.Next(0, 100)];
            random.NextBytes(data);
            if (data.Length >= 2)
            {
                data[0] = 0xFF;
                data[1] = 0xD8; // force past the signature check half the time
            }

            try
            {
                _ = JpegParser.Parse(data);
            }
            catch (ImageFormatException)
            {
            }
        }
    }
}
