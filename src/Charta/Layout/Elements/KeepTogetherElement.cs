namespace Charta.Layout.Elements;

/// <summary>
/// Moves its content to the next page when it does not fit the rest of this page but fits a whole one.
/// Content taller than a page splits as usual.
/// </summary>
internal sealed class KeepTogetherElement(Element child) : ContainerElement(child)
{
    private const double Epsilon = 0.01;

    private bool _started;

    // Draw-time re-measures arrive without a fresh-page height; the last known one keeps their
    // decision equal to the measure pass.
    private double _freshHeight = double.NaN;

    public override MeasureResult Measure(in LayoutConstraints constraints)
    {
        if (IsKnown(constraints.FreshPageHeight))
        {
            _freshHeight = constraints.FreshPageHeight;
        }

        var result = Child.Measure(constraints);
        if (_started
            || result.Verdict == LayoutVerdict.Complete
            || !IsKnown(_freshHeight)
            || constraints.AvailableHeight >= _freshHeight - Epsilon)
        {
            return result;
        }

        // Probe with a bounded height only: an unbounded measure can disturb a nested table's page capacity.
        var probe = Child.Measure(constraints with { AvailableHeight = _freshHeight, FreshPageHeight = _freshHeight });
        return probe.Verdict == LayoutVerdict.Complete ? MeasureResult.Empty : result;
    }

    public override void Draw(DrawingContext context, in LayoutRect bounds)
    {
        _started = true;
        Child.Draw(context, bounds);
    }

    private static bool IsKnown(double height) => double.IsFinite(height) && height > 0;
}
