using System.Globalization;
using System.Text;
using Charta.Cos;
using Charta.Reading;
using Xunit;

namespace Charta.Tests.Reading;

public class IncrementalTests
{
    private const string Mark = "ChartaIncrementalMark";

    private static string DataPath(string file) => Path.Combine(AppContext.BaseDirectory, "Data", "Reading", file);

    private static string OutputPath(string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "reading-out");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    public static TheoryData<string> Inputs() =>
    [
        "style:Classic",
        "style:Stream",
        "style:ObjectStreams",
        "style:Hybrid",
        "data:irs-fw9.pdf",
    ];

    public static TheoryData<string> EncryptedInputs() =>
    [
        "enc-rc4-40.pdf",
        "enc-rc4-128.pdf",
        "enc-aes-128.pdf",
        "enc-aes-256-r6.pdf",
        "enc-aes-256-r5.pdf",
        "enc-empty-user.pdf",
    ];

    private static byte[] Load(string input)
    {
        var (kind, name) = (input[..input.IndexOf(':')], input[(input.IndexOf(':') + 1)..]);
        return kind == "data" ? File.ReadAllBytes(DataPath(name)) : Sample(Enum.Parse<XrefStyle>(name));
    }

    private static string OutputName(string input) =>
        "incr-" + input.Replace(':', '-') + (input.EndsWith(".pdf", StringComparison.Ordinal) ? "" : ".pdf");

    private static TestPdfBuilder SampleBuilder()
    {
        const string content = "BT /F1 12 Tf 72 700 Td (Hello) Tj ET";
        return new TestPdfBuilder()
            .AddObject(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .AddObject(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .AddObject(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>")
            .AddObject(4, $"<< /Length {content.Length} >>\nstream\n{content}\nendstream")
            .AddObject(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
            .AddObject(6, "<< /Orphan true >>");
    }

    private static byte[] Sample(XrefStyle style) => SampleBuilder().Build(style);

    private static PdfDocumentReader Open(byte[] bytes, string? password = null) =>
        PdfDocumentReader.Open(new MemoryStream(bytes), password);

    private static byte[] Save(PdfDocumentReader reader)
    {
        using var output = new MemoryStream();
        IncrementalUpdateWriter.Write(reader, output);
        return output.ToArray();
    }

    private static CosReference RootReference(PdfDocumentReader reader) =>
        Assert.IsType<CosReference>(reader.Trailer.Get(CosNames.Root));

    /// <summary>Replaces the catalog with a copy that carries a marker string (the reader's own catalog is not touched).</summary>
    private static CosReference ReplaceCatalogWithMark(PdfDocumentReader reader)
    {
        var copy = new CosDictionary();
        foreach (var (key, value) in reader.Catalog.Entries)
        {
            copy[key] = value;
        }

        copy[CosName.Get("ChartaMark")] = CosString.FromAscii(Mark);
        var root = RootReference(reader);
        reader.Replace(root, copy);
        return root;
    }

    private static string MarkOf(PdfDocumentReader reader) =>
        Encoding.ASCII.GetString(Assert.IsType<CosString>(reader.Resolve(reader.Catalog.Get(CosName.Get("ChartaMark"))!)).Bytes);

    private static string Tail(byte[] output, int originalLength) => Encoding.Latin1.GetString(output, originalLength, output.Length - originalLength);

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Output_StartsWithOriginalBytes(string input)
    {
        var original = Load(input);
        using var reader = Open(original);
        ReplaceCatalogWithMark(reader);
        var output = Save(reader);
        File.WriteAllBytes(OutputPath(OutputName(input)), output);

        Assert.True(output.Length > original.Length);
        Assert.True(output.AsSpan(0, original.Length).SequenceEqual(original));
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Reopen_SeesChange_And_Prev(string input)
    {
        var original = Load(input);
        using var reader = Open(original);
        ReplaceCatalogWithMark(reader);
        var output = Save(reader);

        using var reopened = Open(output);
        Assert.Equal(Mark, MarkOf(reopened));
        var prev = Assert.IsType<CosInteger>(reopened.Trailer.Get(CosNames.Prev));
        Assert.Equal(reader.Xref.LastXrefOffset, prev.Value);
        Assert.True(reopened.Xref.LastXrefOffset >= original.Length);
        Assert.Equal(reader.Pages.Count, reopened.Pages.Count);
        Assert.Empty(reopened.Diagnostics);
        if (reader.FileId0.Length > 0)
        {
            Assert.Equal(reader.FileId0, reopened.FileId0);
        }

        var ids = Assert.IsType<CosArray>(reopened.Trailer.Get(CosNames.Id));
        Assert.Equal(2, ids.Count);
        Assert.Equal(reopened.NextObjectNumber, Assert.IsType<CosInteger>(reopened.Trailer.Get(CosNames.Size)).Value);
    }

    [Theory]
    [InlineData(XrefStyle.Classic, false)]
    [InlineData(XrefStyle.Stream, true)]
    [InlineData(XrefStyle.ObjectStreams, true)]
    [InlineData(XrefStyle.Hybrid, true)]
    public void SectionStyle_MatchesLast(XrefStyle style, bool expectStream)
    {
        var original = Sample(style);
        using var reader = Open(original);
        ReplaceCatalogWithMark(reader);
        var output = Save(reader);
        var tail = Tail(output, original.Length);

        using var reopened = Open(output);
        Assert.Equal(expectStream, reopened.Xref.LastSectionIsStream);
        Assert.Equal(!expectStream, tail.Contains("\nxref\n", StringComparison.Ordinal));
        Assert.Equal(expectStream, tail.Contains("/Type /XRef", StringComparison.Ordinal));
        Assert.DoesNotContain("/XRefStm", tail, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(EncryptedInputs))]
    public void Encrypted_ChangedObjectReadableWithSamePassword(string file)
    {
        var password = file == "enc-empty-user.pdf" ? null : "user";
        var original = File.ReadAllBytes(DataPath(file));
        using var reader = Open(original, password);
        ReplaceCatalogWithMark(reader);
        var output = Save(reader);
        File.WriteAllBytes(OutputPath("incr-" + file), output);

        Assert.True(output.AsSpan(0, original.Length).SequenceEqual(original));
        Assert.DoesNotContain(Mark, Tail(output, original.Length), StringComparison.Ordinal);

        using var reopened = Open(output, password);
        Assert.NotNull(reopened.Security);
        Assert.Equal(Mark, MarkOf(reopened));
        Assert.Equal(reader.FileId0, reopened.FileId0);
        Assert.Equal(reader.Pages.Count, reopened.Pages.Count);
        Assert.Empty(reopened.Diagnostics);
        if (password is not null)
        {
            Assert.Throws<PdfPasswordException>(() => Open(output, "wrong"));
        }
    }

    [Theory]
    [InlineData("no-final-newline")]
    [InlineData("garbage-after-eof")]
    public void NoTrailingNewline_And_TrailingGarbage(string variant)
    {
        var sample = Sample(XrefStyle.Classic);
        byte[] original;
        if (variant == "no-final-newline")
        {
            Assert.Equal((byte)'\n', sample[^1]);
            original = sample[..^1];
        }
        else
        {
            var garbage = new byte[50];
            for (var i = 0; i < garbage.Length; i++)
            {
                garbage[i] = (byte)(0x80 + (i * 7 % 120));
            }

            garbage[^1] = (byte)'X';
            original = [.. sample, .. garbage];
        }

        Assert.NotEqual((byte)'\n', original[^1]);
        using var reader = Open(original);
        var root = ReplaceCatalogWithMark(reader);
        var output = Save(reader);
        File.WriteAllBytes(OutputPath($"incr-{variant}.pdf"), output);

        Assert.True(output.AsSpan(0, original.Length).SequenceEqual(original));
        var tail = Tail(output, original.Length);
        Assert.StartsWith(string.Create(CultureInfo.InvariantCulture, $"\n{root.ObjectNumber} 0 obj\n"), tail, StringComparison.Ordinal);

        using var reopened = Open(output);
        Assert.Equal(Mark, MarkOf(reopened));
        Assert.Empty(reopened.Diagnostics);
    }

    [Fact]
    public void FinalCarriageReturn_IsAnEol()
    {
        var sample = Sample(XrefStyle.Classic);
        byte[] original = [.. sample[..^1], (byte)'\r'];
        using var reader = Open(original);
        var root = ReplaceCatalogWithMark(reader);
        var output = Save(reader);
        Assert.StartsWith(
            string.Create(CultureInfo.InvariantCulture, $"{root.ObjectNumber} 0 obj\n"), Tail(output, original.Length), StringComparison.Ordinal);
        using var reopened = Open(output);
        Assert.Equal(Mark, MarkOf(reopened));
    }

    [Fact]
    public void RepairedFile_Throws()
    {
        var builder = SampleBuilder();
        var bytes = builder.Build(XrefStyle.Classic);
        using var reader = Open(bytes[..(int)builder.LastXrefOffset]);
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.XrefRepaired);
        ReplaceCatalogWithMark(reader);
        var e = Assert.Throws<InvalidOperationException>(() => Save(reader));
        Assert.Equal("incremental save requires an intact cross-reference", e.Message);
    }

    [Fact]
    public void HeaderOffsetCorrectedFile_Throws()
    {
        var junk = Encoding.Latin1.GetBytes("Content-Type: application/pdf\r\n\r\n");
        using var reader = Open([.. junk, .. Sample(XrefStyle.Classic)]);
        Assert.Contains(reader.Diagnostics, d => d.Code == PdfReadDiagnosticCode.HeaderOffsetCorrected);
        ReplaceCatalogWithMark(reader);
        var e = Assert.Throws<InvalidOperationException>(() => Save(reader));
        Assert.Equal("incremental save requires an intact cross-reference", e.Message);
    }

    [Fact]
    public void OnlyChangedAndAddedObjectsAreAppended_WithTheirGenerations()
    {
        var original = SampleBuilder()
            .AddObject(7, "<< /Old (seven) >>", gen: 3)
            .Build(XrefStyle.Classic);
        using var reader = Open(original);
        var added = reader.Add(CosString.FromAscii("added value"));
        Assert.Equal(8, added.ObjectNumber);
        reader.Catalog[CosName.Get("Extra")] = added;
        reader.MarkChanged(new CosReference(1));
        reader.Replace(new CosReference(7, 3), new CosDictionary { [CosName.Get("New")] = CosString.FromAscii("seven") });
        var output = Save(reader);
        var tail = "\n" + Tail(output, original.Length);

        Assert.Contains("\n1 0 obj\n", tail, StringComparison.Ordinal);
        Assert.Contains("\n7 3 obj\n", tail, StringComparison.Ordinal);
        Assert.Contains("\n8 0 obj\n", tail, StringComparison.Ordinal);
        Assert.DoesNotContain(" 0 obj\n<< /Type /Pages", tail, StringComparison.Ordinal);
        Assert.Contains("xref\n1 1\n", tail, StringComparison.Ordinal);
        Assert.Contains("7 2\n", tail, StringComparison.Ordinal);
        Assert.Contains(" 00003 n \n", tail, StringComparison.Ordinal);

        using var reopened = Open(output);
        Assert.Equal("added value", Encoding.ASCII.GetString(Assert.IsType<CosString>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("Extra"))!)).Bytes));
        Assert.Equal(3, reopened.Xref.Entries[7].GenerationOrIndex);
        Assert.NotNull(Assert.IsType<CosDictionary>(reopened.GetObject(new CosReference(7, 3))).Get(CosName.Get("New")));
        Assert.Equal(9, reopened.NextObjectNumber);
        Assert.Empty(reopened.Diagnostics);
    }

    [Fact]
    public void Incremental_UnreachableAddedObjects_NotWritten()
    {
        // Added objects (numbers from the original /Size) are written only when a written object or the trailer reaches
        // them: an intermediate value that nothing refers to any more never leaks into the update.
        var original = Sample(XrefStyle.Classic);
        using var reader = Open(original);
        var size = reader.NextObjectNumber;
        var orphan = reader.Add(new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("orphan") });
        var orphanChild = reader.Add(CosString.FromAscii("orphan child"));
        ((CosDictionary)reader.GetObject(orphan))[CosName.Get("Child")] = orphanChild;
        var kept = reader.Add(new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("kept") });
        var keptChild = reader.Add(CosString.FromAscii("kept child"));
        ((CosDictionary)reader.GetObject(kept))[CosName.Get("Child")] = keptChild;
        reader.Catalog[CosName.Get("Extra")] = kept;
        reader.MarkChanged(RootReference(reader));

        var output = Save(reader);
        var tail = "\n" + Tail(output, original.Length);

        Assert.Equal(original, output.AsSpan(0, original.Length).ToArray());
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"\n{kept.ObjectNumber} 0 obj\n"), tail, StringComparison.Ordinal);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"\n{keptChild.ObjectNumber} 0 obj\n"), tail, StringComparison.Ordinal);
        Assert.DoesNotContain(string.Create(CultureInfo.InvariantCulture, $"\n{orphan.ObjectNumber} 0 obj\n"), tail, StringComparison.Ordinal);
        Assert.DoesNotContain(string.Create(CultureInfo.InvariantCulture, $"\n{orphanChild.ObjectNumber} 0 obj\n"), tail, StringComparison.Ordinal);
        Assert.DoesNotContain("orphan", tail, StringComparison.Ordinal);
        Assert.Equal(size, orphan.ObjectNumber);

        // The skipped numbers are gaps the cross-reference subsections step over.
        using var reopened = Open(output);
        Assert.Empty(reopened.Diagnostics);
        Assert.False(reopened.Xref.Entries.ContainsKey(orphan.ObjectNumber));
        Assert.False(reopened.Xref.Entries.ContainsKey(orphanChild.ObjectNumber));
        var extra = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("Extra"))!));
        Assert.Equal("kept child", Encoding.ASCII.GetString(Assert.IsType<CosString>(reopened.Resolve(extra.Get(CosName.Get("Child"))!)).Bytes));
        Assert.Equal(reader.NextObjectNumber, reopened.NextObjectNumber);
    }

    [Theory]
    [InlineData(XrefStyle.Classic)]
    [InlineData(XrefStyle.Stream)]
    public void Incremental_SkippedHighestAddedObjects_SizeFollowsTheHighestWritten(XrefStyle style)
    {
        // The highest added numbers are the skipped ones: /Size (and a cross-reference stream's own number) follow the
        // highest object actually written, not the session's next number.
        var original = Sample(style);
        using var reader = Open(original);
        var kept = reader.Add(new CosDictionary { [CosName.Get("Marker")] = CosString.FromAscii("kept") });
        var orphan = reader.Add(CosString.FromAscii("orphan"));
        var orphan2 = reader.Add(CosString.FromAscii("orphan 2"));
        reader.Catalog[CosName.Get("Extra")] = kept;
        reader.MarkChanged(RootReference(reader));

        using var reopened = Open(Save(reader));

        var size = Assert.IsType<CosInteger>(reopened.Trailer.Get(CosNames.Size)).Value;
        Assert.Equal(reopened.Xref.Entries.Keys.Max() + 1L, size);
        Assert.Equal(kept.ObjectNumber + (style == XrefStyle.Stream ? 2L : 1L), size);
        if (style == XrefStyle.Stream)
        {
            // The first skipped number is free in the output, so the cross-reference stream takes it.
            Assert.Equal(reopened.Xref.LastXrefOffset, reopened.Xref.Entries[orphan.ObjectNumber].OffsetOrStreamNumber);
        }
        else
        {
            Assert.False(reopened.Xref.Entries.ContainsKey(orphan.ObjectNumber));
        }

        Assert.False(reopened.Xref.Entries.ContainsKey(orphan2.ObjectNumber));
        Assert.Empty(reopened.Diagnostics);
    }

    [Fact]
    public void Incremental_AddedObjectReachableOnlyThroughAnOverride_IsWritten()
    {
        var original = Sample(XrefStyle.Classic);
        using var reader = Open(original);
        var added = reader.Add(CosString.FromAscii("through the override"));
        var copy = new CosDictionary();
        foreach (var (key, value) in reader.Catalog.Entries)
        {
            copy[key] = value;
        }

        copy[CosName.Get("Extra")] = added;
        using var output = new MemoryStream();
        IncrementalUpdateWriter.Write(reader, output, new Dictionary<CosReference, CosValue> { [RootReference(reader)] = copy });

        Assert.Null(reader.Catalog.Get(CosName.Get("Extra")));
        using var reopened = Open(output.ToArray());
        Assert.Equal("through the override", Encoding.ASCII.GetString(Assert.IsType<CosString>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("Extra"))!)).Bytes));
    }

    [Fact]
    public void Incremental_AddedObjectReachableOnlyThroughTheTrailer_IsWritten()
    {
        var original = Sample(XrefStyle.Classic);
        using var reader = Open(original);
        var info = reader.Add(new CosDictionary { [CosName.Get("Title")] = CosString.FromAscii("through the trailer") });
        reader.Trailer[CosName.Get("Info")] = info;

        using var reopened = Open(Save(reader));

        var written = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Trailer.Get(CosName.Get("Info"))!));
        Assert.Equal("through the trailer", Encoding.ASCII.GetString(Assert.IsType<CosString>(written.Get(CosName.Get("Title"))).Bytes));
    }

    [Fact]
    public void PackedObject_IsWrittenAsPlainIndirectObject_WithGenerationZero()
    {
        var original = Sample(XrefStyle.ObjectStreams);
        using var reader = Open(original);
        Assert.Equal(XrefEntryKind.InObjectStream, reader.Xref.Entries[5].Kind);
        reader.Replace(new CosReference(5), new CosDictionary
        {
            [CosNames.Type] = CosNames.Font,
            [CosNames.Subtype] = CosName.Get("Type1"),
            [CosNames.BaseFont] = CosName.Get("Courier"),
        });
        var output = Save(reader);
        using var reopened = Open(output);
        Assert.Equal(new XrefEntry(XrefEntryKind.InFile, reopened.Xref.Entries[5].OffsetOrStreamNumber, 0), reopened.Xref.Entries[5]);
        var font = Assert.IsType<CosDictionary>(reopened.GetObject(new CosReference(5)));
        Assert.Equal("Courier", Assert.IsType<CosName>(font.Get(CosNames.BaseFont)).Value);
        Assert.Equal(XrefEntryKind.InObjectStream, reopened.Xref.Entries[2].Kind);
    }

    [Fact]
    public void XrefStreamUpdate_TakesTheNextNumber()
    {
        var original = Sample(XrefStyle.Stream);
        using var reader = Open(original);
        var next = reader.NextObjectNumber;
        var added = reader.Add(new CosDictionary { [CosName.Get("Added")] = CosBoolean.True });
        reader.Catalog[CosName.Get("Extra")] = added; // reachable, so written (an unreachable added object is not)
        ReplaceCatalogWithMark(reader);
        var output = Save(reader);
        var tail = Tail(output, original.Length);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"\n{next + 1} 0 obj\n<<"), tail, StringComparison.Ordinal);

        using var reopened = Open(output);
        Assert.Equal(next + 2, reopened.NextObjectNumber);
        Assert.Equal(XrefEntryKind.InFile, reopened.Xref.Entries[added.ObjectNumber].Kind);
        Assert.Equal(reopened.Xref.LastXrefOffset, reopened.Xref.Entries[next + 1].OffsetOrStreamNumber);
    }

    [Fact]
    public void NothingChanged_GivesTheOriginalBytes()
    {
        var original = Sample(XrefStyle.Classic);
        using var reader = Open(original);
        Assert.Equal(original, Save(reader));
    }

    [Fact]
    public void Save_TwiceGivesIdenticalBytes_AndLeavesReaderUntouched()
    {
        using var reader = Open(Sample(XrefStyle.ObjectStreams));
        var originalCatalog = reader.Catalog;
        ReplaceCatalogWithMark(reader);
        var first = Save(reader);
        var second = Save(reader);
        Assert.Equal(first, second);
        Assert.Single(reader.ChangedObjects);
        Assert.IsType<CosReference>(reader.Catalog.Get(CosNames.Pages));
        var replaced = Assert.IsType<CosDictionary>(reader.GetObject(RootReference(reader)));
        Assert.IsType<CosString>(replaced.Get(CosName.Get("ChartaMark")));
        Assert.Same(replaced, reader.Catalog); // Replace of the root refreshes Catalog
        Assert.Null(originalCatalog.Get(CosName.Get("ChartaMark")));
    }

    [Fact]
    public void Encrypted_SignatureContents_StayUnencrypted()
    {
        var original = File.ReadAllBytes(DataPath("enc-aes-128.pdf"));
        using var reader = Open(original, "user");
        var signature = new CosDictionary
        {
            [CosNames.Type] = CosNames.Sig,
            [CosName.Get("Contents")] = new CosString([1, 2, 3, 4, 5, 6, 7, 8]),
            [CosNames.Name] = CosString.FromAscii("Signer"),
        };
        var reference = reader.Add(signature);
        reader.Catalog[CosName.Get("Sig")] = reference;
        reader.MarkChanged(RootReference(reader));
        var output = Save(reader);
        var tail = Tail(output, original.Length);
        Assert.Contains("<0102030405060708>", tail, StringComparison.Ordinal);
        Assert.DoesNotContain("Signer", tail, StringComparison.Ordinal);

        using var reopened = Open(output, "user");
        var sig = Assert.IsType<CosDictionary>(reopened.Resolve(reopened.Catalog.Get(CosName.Get("Sig"))!));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], Assert.IsType<CosString>(sig.Get(CosName.Get("Contents"))).Bytes);
        Assert.Equal("Signer", Encoding.ASCII.GetString(Assert.IsType<CosString>(sig.Get(CosNames.Name)).Bytes));
    }

    [Fact]
    public void Encrypted_ChangedEncryptDictionary_IsWrittenPlain()
    {
        var original = File.ReadAllBytes(DataPath("enc-rc4-128.pdf"));
        using var reader = Open(original, "user");
        var encryptRef = Assert.IsType<CosReference>(reader.Trailer.Get(CosName.Get("Encrypt")));
        reader.MarkChanged(encryptRef);
        ReplaceCatalogWithMark(reader);
        var output = Save(reader);
        using var reopened = Open(output, "user");
        Assert.Equal(Mark, MarkOf(reopened));
        Assert.True(reopened.Xref.Entries[encryptRef.ObjectNumber].OffsetOrStreamNumber >= original.Length);
    }
}
