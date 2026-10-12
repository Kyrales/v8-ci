using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public sealed class StageLanePanel : Panel
{
    private const double Gap = 12;
    private static bool IsTestLane(UIElement child) => child is FrameworkElement { DataContext: StageNode { Parent: "tests" } };

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        var height = Layout(width, arrange: false);
        return new(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, arrange: true);
        return finalSize;
    }

    private double Layout(double width, bool arrange)
    {
        double y = 0;
        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var first = InternalChildren[index];
            var paired = width >= 760 && IsTestLane(first) && index + 1 < InternalChildren.Count && IsTestLane(InternalChildren[index + 1]);
            var itemWidth = paired ? Math.Max(0, (width - Gap) / 2) : width;
            if (!arrange) first.Measure(new Size(itemWidth, double.PositiveInfinity));
            var height = first.DesiredSize.Height;
            if (paired)
            {
                var second = InternalChildren[++index];
                if (!arrange) second.Measure(new Size(itemWidth, double.PositiveInfinity));
                height = Math.Max(height, second.DesiredSize.Height);
                if (arrange) second.Arrange(new Rect(itemWidth + Gap, y, itemWidth, height));
            }
            if (arrange) first.Arrange(new Rect(0, y, itemWidth, height));
            y += height;
        }
        return y;
    }
}
