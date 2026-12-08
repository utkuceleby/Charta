using System.Runtime.CompilerServices;
using Charta.Layout;
using Charta.Layout.Elements;

namespace Charta.Fluent;

/// <summary>The build-side implementation: wrappers applied outermost-first around a deferred source.</summary>
internal sealed class ContainerImpl : IContainer
{
    private readonly List<Func<BuildContext, Element, Element>> _wrappers = [];
    private Func<BuildContext, Element>? _source;

    public void AddWrapper(Func<BuildContext, Element, Element> wrapper) => _wrappers.Add(wrapper);

    public void SetSource(Func<BuildContext, Element> source)
    {
        if (_source is not null)
        {
            throw new InvalidOperationException(
                "This container already has content. Wrap multiple elements in a Column or Row.");
        }

        _source = source;
    }

    public Element Build(BuildContext context)
    {
        // The container's own element plus one per wrapper.
        var elements = _wrappers.Count + 1;
        context.Depth++;
        context.ElementDepth += elements;
        try
        {
            // Bounding the tree here bounds the Measure/Draw recursion that later follows it.
            if (context.Depth > BuildContext.MaxDepth ||
                context.ElementDepth > BuildContext.MaxElementDepth ||
                !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                context.DepthLimitReached = true;
                return new DepthLimitElement();
            }

            var element = _source?.Invoke(context) ?? (Element)EmptyElement.Instance;
            for (var i = _wrappers.Count - 1; i >= 0; i--)
            {
                element = _wrappers[i](context, element);
            }

            return element;
        }
        finally
        {
            context.Depth--;
            context.ElementDepth -= elements;
        }
    }
}
