using Charta.Fluent;
using Charta.Smoke;
using Xunit;

namespace Charta.Tests.Fluent;

public class DescriptionScopeTests
{
    static DescriptionScopeTests() => FontManager.RegisterFont(SyntheticFont.Build());

    [Fact]
    public void NestedScope_RestoresOuterOnDispose()
    {
        var outer = new DocumentDescriptor();
        var inner = new DocumentDescriptor();
        using (DescriptionScope.Begin(outer))
        {
            DescriptionScope.Begin(inner).Dispose();
            DescriptionScope.MarkUsesTotalPages();
        }

        Assert.True(outer.UsesTotalPages);
        Assert.False(inner.UsesTotalPages);
    }

    [Fact]
    public void TotalPages_AfterNestedBuild_StillTriggersCountingPass()
    {
        DocumentDescriptor? described = null;
        var document = Document.Create(doc =>
        {
            described = (DocumentDescriptor)doc;
            doc.Page(page => page.Content().Column(col =>
            {
                // A document generated while this one is being described, as an add-on might do.
                Document.Create(d => d.Page(p => p.Content().Text("scratch"))).GeneratePdf(Stream.Null);
                col.Item().Text(t => t.TotalPages());
            }));
        });

        document.GeneratePdf(Stream.Null);

        Assert.True(described!.UsesTotalPages);
    }
}
