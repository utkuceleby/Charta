using Charta.Layout;
using Charta.Layout.Elements;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Layout;

public class LayoutDepthTests
{
    static LayoutDepthTests() => FontManager.RegisterFont(SyntheticFont.Build());

    [Fact]
    public void DeepFluentNesting_IsClippedWithDiagnostic()
    {
        // The description is written iteratively so only the library recurses over the nesting.
        var document = Document.Create(doc => doc.Page(page =>
        {
            var container = page.Content();
            for (var level = 0; level < 5000; level++)
            {
                IContainer? next = null;
                container.Padding(1).Column(col => next = col.Item());
                container = next!;
            }

            container.Text("x");
        }));

        var result = RunWithStack(() => document.GeneratePdf(Stream.Null), 1024 * 1024);

        Assert.Single(result.Diagnostics, d => d.Message == DepthLimitElement.Message);
    }

    [Fact]
    public void NestingBelowTheLimit_LaysOutOnASmallStack()
    {
        var document = Document.Create(doc => doc.Page(page =>
        {
            page.Size(new PageSize(1200, 1200));
            page.Margin(0);
            var container = page.Content();
            for (var level = 0; level < 500; level++)
            {
                IContainer? next = null;
                container.Padding(1).Column(col => next = col.Item());
                container = next!;
            }

            container.Text("x");
        }));

        var result = RunWithStack(() => document.GeneratePdf(Stream.Null), 1024 * 1024);

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void DeepNestingInsideTableHeader_IsClippedWithDiagnostic()
    {
        // Header cells are rebuilt on every page; they still count the depth of the table around them.
        var document = Document.Create(doc => doc.Page(page =>
        {
            var container = page.Content();
            for (var level = 0; level < 400; level++)
            {
                IContainer? next = null;
                container.Column(col => next = col.Item());
                container = next!;
            }

            container.Table(table =>
            {
                table.ColumnsDefinition(cols => cols.RelativeColumn());
                table.Header(header =>
                {
                    var cell = (IContainer)header.Cell();
                    for (var level = 0; level < 200; level++)
                    {
                        IContainer? next = null;
                        cell.Column(col => next = col.Item());
                        cell = next!;
                    }

                    cell.Text("H");
                });
                table.Cell().Text("b");
            });
        }));

        var result = document.GeneratePdf(Stream.Null);

        Assert.Contains(result.Diagnostics, d => d.Message == DepthLimitElement.Message);
    }

    [Fact]
    public void LongWrapperChain_IsClippedWithDiagnostic()
    {
        // One container, many wrappers: the container count stays at one, the element chain does not.
        var document = Document.Create(doc => doc.Page(page =>
        {
            var container = page.Content();
            for (var i = 0; i < 20_000; i++)
            {
                container = container.Background(Color.White);
            }

            container.Text("x");
        }));

        var result = RunWithStack(() => document.GeneratePdf(Stream.Null), 1024 * 1024);

        Assert.Single(result.Diagnostics, d => d.Message == DepthLimitElement.Message);
    }

    [Fact]
    public void WrappedNestingAtTheContainerLimit_LaysOutOnASmallStack()
    {
        // Five wrappers per level, as styled markup produces, up to the container limit.
        var document = Document.Create(doc => doc.Page(page =>
        {
            var container = page.Content();
            for (var level = 0; level < 5000; level++)
            {
                IContainer? next = null;
                container.Padding(0).Background(Color.White).Border(0.1, Color.Black).Padding(0).MinHeight(0)
                    .Column(col => next = col.Item());
                container = next!;
            }

            container.Text("x");
        }));

        var result = RunWithStack(() => document.GeneratePdf(Stream.Null), 1024 * 1024);

        Assert.Single(result.Diagnostics, d => d.Message == DepthLimitElement.Message);
    }

    [Fact]
    public void DepthLimitPlaceholder_ReportsOnceWhenDrawn()
    {
        var diagnostics = new List<LayoutDiagnostic>();
        var context = LayoutTestHelpers.CreateContext(diagnostics);
        var element = new DepthLimitElement();

        var measured = element.Measure(LayoutTestHelpers.Constraints(100, 100));
        element.Draw(context, new LayoutRect(0, 0, 0, 0));
        element.Draw(context, new LayoutRect(0, 0, 0, 0));

        Assert.Equal(LayoutVerdict.Complete, measured.Verdict);
        Assert.Equal(0, measured.Size.Height);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("Layout", diagnostic.ElementPath);
        Assert.Equal("Content nested too deeply to lay out was clipped.", diagnostic.Message);
    }

    private static T RunWithStack<T>(Func<T> action, int stackSize)
    {
        T? value = default;
        Exception? failure = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    value = action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            },
            stackSize);
        thread.Start();

        Assert.True(thread.Join(TimeSpan.FromMinutes(1)), "Generation did not finish.");
        Assert.Null(failure);
        return value!;
    }
}
