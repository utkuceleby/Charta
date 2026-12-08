namespace Charta.Fluent;

/// <summary>
/// Ambient flag scope active while a document description lambda runs, so descriptor calls like
/// TotalPages() can mark capabilities that change how generation works (a counting pre-pass).
/// </summary>
internal static class DescriptionScope
{
    [ThreadStatic]
    private static DocumentDescriptor? _current;

    public static IDisposable Begin(DocumentDescriptor descriptor)
    {
        var scope = new Scope(_current);
        _current = descriptor;
        return scope;
    }

    public static void MarkUsesTotalPages()
    {
        if (_current is not null)
        {
            _current.UsesTotalPages = true;
        }
    }

    // Restores the enclosing description, so a document generated while another is being described
    // (an add-on rendering into a scratch document, say) leaves the outer one's flags intact.
    private sealed class Scope(DocumentDescriptor? previous) : IDisposable
    {
        public void Dispose() => _current = previous;
    }
}
