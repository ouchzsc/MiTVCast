using System.Windows;
using System.Windows.Controls;

namespace MiTVCast;

public sealed class DevicePanel : Panel
{
    // At the default window size, five choices fit without scrolling. Use equal
    // slots and center the final row without changing child layout properties.
    protected override Size MeasureOverride(Size availableSize) => LayoutRows(availableSize.Width, false);

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutRows(finalSize.Width, true);
        return finalSize;
    }

    private Size LayoutRows(double width, bool arrange)
    {
        var visible = InternalChildren.Cast<UIElement>().Where(c => c.Visibility != Visibility.Collapsed).ToList();
        if (visible.Count == 0) return new Size();
        int columns = Math.Min(5, visible.Count);
        while (columns > 1 && columns * 140 > width) columns--;
        double slot = Math.Min(284, Math.Floor(width / columns));
        double top = 0;
        for (int first = 0; first < visible.Count; first += columns)
        {
            int count = Math.Min(columns, visible.Count - first);
            double left = (width - slot * count) / 2;
            double height = 0;
            for (int i = 0; i < count; i++)
            {
                var child = visible[first + i];
                if (!arrange) child.Measure(new Size(slot, double.PositiveInfinity));
                var size = child.DesiredSize;
                height = Math.Max(height, size.Height);
                if (arrange) child.Arrange(new Rect(left + i * slot, top, slot, size.Height));
            }
            top += height;
        }
        return new Size(slot * columns, top);
    }
}
