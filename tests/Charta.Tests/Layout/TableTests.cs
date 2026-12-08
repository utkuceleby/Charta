using System.Text;
using Charta.Cos;
using Charta.Fluent;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Layout;

public class TableTests
{
    private static readonly PdfWriterOptions ClassicUncompressed = new()
    {
        XrefMode = XrefMode.Classic,
        CompressStreams = false,
    };

    static TableTests() => FontManager.RegisterFont(SyntheticFont.Build());

    private static (GenerationResult Result, string Pdf) Generate(Document document)
    {
        using var buffer = new MemoryStream();
        var result = document.Generate(buffer, ClassicUncompressed, OverflowBehavior.Clip);
        return (result, Encoding.ASCII.GetString(buffer.ToArray()));
    }

    [Fact]
    public void Table_BasicGrid_SinglePage()
    {
        var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
        {
            table.ColumnsDefinition(cols =>
            {
                cols.ConstantColumn(100);
                cols.RelativeColumn();
            });
            table.Cell().Text("AB");
            table.Cell().Text("BA");
            table.Cell().Text("CC");
            table.Cell().Text("AA");
        })));

        var (result, _) = Generate(document);

        Assert.Equal(1, result.PageCount);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Table_WithoutColumns_ThrowsWithGuidance()
    {
        var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
        {
            table.Cell().Text("AB");
        })));

        var ex = Assert.Throws<InvalidOperationException>(() => document.GeneratePdf(Stream.Null));
        Assert.Contains("ColumnsDefinition", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Table_LongBody_PaginatesRowByRow_AndRepeatsHeader()
    {
        var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
        {
            table.ColumnsDefinition(cols =>
            {
                cols.RelativeColumn();
                cols.RelativeColumn();
            });
            table.Header(header =>
            {
                header.Cell().Background(Color.FromHex(0xDDDDDD)).Padding(4).Text("CA").FontSize(10);
                header.Cell().Background(Color.FromHex(0xDDDDDD)).Padding(4).Text("CB").FontSize(10);
            });
            for (var i = 0; i < 120; i++)
            {
                table.Cell().Padding(4).Text("AB").FontSize(10);
                table.Cell().Padding(4).Text("BA").FontSize(10);
            }
        })));

        var (result, pdf) = Generate(document);

        Assert.True(result.PageCount >= 2, $"Expected pagination, got {result.PageCount} page(s).");
        Assert.Empty(result.Diagnostics);
        // Header text "CA" = gids <00030001>; must appear once per page.
        Assert.Equal(result.PageCount, CountOccurrences(pdf, "<00030001>"));
    }

    [Fact]
    public void Table_RowSpanBand_StaysTogetherAcrossPageBreak()
    {
        // 30 filler rows, then a 3-row band with a rowspan cell near the page boundary.
        var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
        {
            table.ColumnsDefinition(cols =>
            {
                cols.ConstantColumn(120);
                cols.RelativeColumn();
            });
            for (var i = 0; i < 30; i++)
            {
                table.Cell().Padding(8).Text("AB");
                table.Cell().Padding(8).Text("BA");
            }

            table.Cell().RowSpan(3).Background(Color.FromHex(0xEEEEFF)).Padding(4).Text("CC");
            for (var i = 0; i < 3; i++)
            {
                table.Cell().Padding(8).Text("AC");
            }
        })));

        var (result, pdf) = Generate(document);

        Assert.Empty(result.Diagnostics); // the band moved to a fresh page instead of clipping
        Assert.True(result.PageCount >= 2);

        // The rowspan cell background and all three sibling rows must be on the same page:
        // find the content stream containing the band color and count the sibling glyphs there.
        var pages = pdf.Split("stream\n");
        var bandPage = pages.Single(p => p.Contains("0.933333 0.933333 1 rg", StringComparison.Ordinal));
        Assert.Equal(3, CountOccurrences(bandPage, "<00010003>")); // the three sibling "AC" cells
    }

    [Fact]
    public void Table_ColumnSpan_CoversFullWidth()
    {
        var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
        {
            table.ColumnsDefinition(cols =>
            {
                cols.ConstantColumn(100);
                cols.ConstantColumn(100);
            });
            table.Cell().ColumnSpan(2).Background(Color.FromHex(0xFF0000)).Text("AB");
            table.Cell().Text("BA");
            table.Cell().Text("CC");
        })));

        var (result, pdf) = Generate(document);

        Assert.Empty(result.Diagnostics);
        // The spanning cell's background spans both columns: width 200.
        Assert.Contains("1 0 0 rg", pdf, StringComparison.Ordinal);
        Assert.Matches(@"1 0 0 rg\n[\d.]+ [\d.]+ 200 ", pdf);
    }

    [Fact]
    public void Table_BandTallerThanPage_ClipsAndContinues()
    {
        var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
        {
            table.ColumnsDefinition(cols => cols.RelativeColumn());
            table.Cell().Text("AB");
            table.Cell().Height(2000).Background(Color.FromHex(0x00FF00)).Text("BA"); // taller than any page
            table.Cell().Text("CC");
        })));

        var (result, _) = Generate(document);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Contains("clipped", diagnostic.Message, StringComparison.Ordinal);
        Assert.True(result.PageCount >= 2, "The row after the clipped band must still render.");
    }

    [Fact]
    public void Table_AutoPlacement_FlowsAroundSpans()
    {
        // Verified indirectly: build a table whose placement, if wrong, would stack text in one cell.
        var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
        {
            table.ColumnsDefinition(cols =>
            {
                cols.ConstantColumn(80);
                cols.ConstantColumn(80);
                cols.ConstantColumn(80);
            });
            table.Cell().RowSpan(2).Text("AB");   // (0,0)-(1,0)
            table.Cell().Text("BA");              // (0,1)
            table.Cell().Text("CC");              // (0,2)
            table.Cell().ColumnSpan(2).Text("AC");// (1,1)-(1,2), flowed around the rowspan
            table.Cell().Text("BB");              // (2,0)
        })));

        var (result, _) = Generate(document);

        Assert.Empty(result.Diagnostics);
        Assert.Equal(1, result.PageCount);
    }

    [Fact]
    public void Table_RandomSpans_AlwaysTerminate_NoLostCells()
    {
        // Property-style torture: random tables must generate without hanging and without
        // dropping cells (every cell's text must appear in the output).
        for (var seed = 0; seed < 25; seed++)
        {
            var random = new Random(seed);
            var columnCount = random.Next(1, 5);
            var cellCount = random.Next(1, 40);

            var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
            {
                table.ColumnsDefinition(cols =>
                {
                    for (var c = 0; c < columnCount; c++)
                    {
                        cols.RelativeColumn();
                    }
                });
                for (var i = 0; i < cellCount; i++)
                {
                    var cell = table.Cell();
                    if (random.Next(4) == 0)
                    {
                        cell = cell.RowSpan(random.Next(2, 4));
                    }

                    if (random.Next(4) == 0)
                    {
                        cell = cell.ColumnSpan(random.Next(2, columnCount + 2));
                    }

                    cell.Padding(2).Text("CA").FontSize(8); // C→A has no kern pair: plain Tj hex
                }
            })));

            var (result, pdf) = Generate(document);

            Assert.True(result.PageCount >= 1);
            Assert.Equal(cellCount, CountOccurrences(pdf, "<00030001>")); // every "CA" cell rendered once
        }
    }

    [Fact]
    public void HugeRowSpan_IsClampedInPlacement()
    {
        var huge = new TableCellDescriptor();
        huge.RowSpan(int.MaxValue);

        var placed = TableDescriptor.PlaceCells([huge, new TableCellDescriptor()], 2, out var rowCount);

        Assert.Equal(65534, placed[0].RowSpan);
        Assert.Equal((0, 1), (placed[1].Row, placed[1].Column));
        Assert.Equal(65534, rowCount);
    }

    [Fact]
    public void Placement_MatchesAScanFromTheFirstRow()
    {
        for (var seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            var columnCount = random.Next(1, 6);
            var cells = new List<TableCellDescriptor>();
            for (var i = random.Next(1, 80); i > 0; i--)
            {
                var cell = new TableCellDescriptor();
                if (random.Next(3) == 0)
                {
                    cell.RowSpan(random.Next(2, 5));
                }

                if (random.Next(3) == 0)
                {
                    cell.ColumnSpan(random.Next(2, columnCount + 2));
                }

                cells.Add(cell);
            }

            var placed = TableDescriptor.PlaceCells(cells, columnCount, out var rowCount);
            var expected = ReferencePlacement(cells, columnCount, out var expectedRowCount);

            Assert.Equal(expectedRowCount, rowCount);
            Assert.Equal(expected, placed.Select(p => (p.Row, p.Column, p.RowSpan, p.ColumnSpan)).ToList());
        }
    }

    /// <summary>Straightforward placement: every cell searches from the first row.</summary>
    private static List<(int Row, int Column, int RowSpan, int ColumnSpan)> ReferencePlacement(
        List<TableCellDescriptor> cells,
        int columnCount,
        out int rowCount)
    {
        var occupied = new List<bool[]>();
        var placed = new List<(int, int, int, int)>();
        foreach (var cell in cells)
        {
            var columnSpan = Math.Min(cell.Columns, columnCount);
            var (row, column) = (-1, -1);
            for (var r = 0; row < 0; r++)
            {
                while (occupied.Count <= r)
                {
                    occupied.Add(new bool[columnCount]);
                }

                for (var c = 0; c + columnSpan <= columnCount && row < 0; c++)
                {
                    if (Enumerable.Range(c, columnSpan).All(x => !occupied[r][x]))
                    {
                        (row, column) = (r, c);
                    }
                }
            }

            for (var r = row; r < row + cell.Rows; r++)
            {
                while (occupied.Count <= r)
                {
                    occupied.Add(new bool[columnCount]);
                }

                for (var c = column; c < column + columnSpan; c++)
                {
                    occupied[r][c] = true;
                }
            }

            placed.Add((row, column, cell.Rows, columnSpan));
        }

        rowCount = occupied.Count;
        return placed;
    }

    [Fact]
    public void TallHeader_IsNotRepeatedOnEveryPage()
    {
        // 40 header rows of 12pt (480pt) are more than half of the A4 content height (757pt).
        var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
        {
            table.ColumnsDefinition(cols => cols.RelativeColumn());
            table.Header(header =>
            {
                for (var i = 0; i < 40; i++)
                {
                    header.Cell().Text("H");
                }
            });
            for (var i = 0; i < 200; i++)
            {
                table.Cell().Text("b");
            }
        })));

        var (result, pdf) = Generate(document);

        Assert.True(result.PageCount >= 2);
        Assert.Equal(240, CountOccurrences(pdf, "BT\n"));
    }

    [Fact]
    public void ShortHeader_StillRepeatsOnEveryPage()
    {
        var document = Document.Create(doc => doc.Page(page => page.Content().Table(table =>
        {
            table.ColumnsDefinition(cols => cols.RelativeColumn());
            table.Header(header => header.Cell().Text("H"));
            for (var i = 0; i < 200; i++)
            {
                table.Cell().Text("b");
            }
        })));

        var (result, pdf) = Generate(document);

        Assert.True(result.PageCount >= 2);
        Assert.Equal(200 + result.PageCount, CountOccurrences(pdf, "BT\n"));
    }

    [Fact]
    public void HeaderOfExactlyHalfThePage_StillRepeatsOnEveryPage()
    {
        var document = Document.Create(doc => doc.Page(page =>
        {
            page.Size(new PageSize(300, 400));
            page.Margin(0);
            page.Content().Table(table =>
            {
                table.ColumnsDefinition(cols => cols.RelativeColumn());
                table.Header(header => header.Cell().Height(200).Text("H"));
                for (var i = 0; i < 40; i++)
                {
                    table.Cell().Text("b");
                }
            });
        }));

        var (result, pdf) = Generate(document);

        Assert.True(result.PageCount >= 2);
        Assert.Equal(40 + result.PageCount, CountOccurrences(pdf, "BT\n"));
    }

    [Fact]
    public void LargeTable_PlacesCellsInLinearTime()
    {
        var table = new TableDescriptor();
        table.ColumnsDefinition(cols =>
        {
            cols.RelativeColumn();
            cols.RelativeColumn();
        });
        for (var i = 0; i < 100_000; i++)
        {
            table.Cell();
        }

        table.Build(new BuildContext()); // warm-up

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var element = table.Build(new BuildContext());
        stopwatch.Stop();

        Assert.IsType<Charta.Layout.Elements.TableElement>(element);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Building 50,000 rows took {stopwatch.Elapsed}.");
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
