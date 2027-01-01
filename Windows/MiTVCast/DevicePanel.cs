using System.Windows;
using System.Windows.Controls;

namespace MiTVCast;

public sealed class DevicePanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        // The scroll viewer needs the full height of every row, including margins.
        var constraint = new Size(availableSize.Width, double.PositiveInfinity);
        foreach (UIElement child in InternalChildren) child.Measure(constraint);
        return LayoutRows(availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutRows(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size LayoutRows(double width, bool arrange)
    {
        var children = InternalChildren;
        double widest = 0, top = 0;
        int start = 0;
        while (start < children.Count)
        {
            double rowWidth = 0, rowHeight = 0;
            int end = start, count = 0;
            while (end < children.Count && count < 3)
            {
                var child = children[end];
                if (child.Visibility != Visibility.Collapsed)
                {
                    var size = child.DesiredSize;
                    if (count > 0 && rowWidth + size.Width > width) break;
                    rowWidth += size.Width;
                    rowHeight = Math.Max(rowHeight, size.Height);
                    count++;
                }
                end++;
            }

            if (arrange)
            {
                double left = Math.Max(0, (width - rowWidth) / 2);
                for (int i = start; i < end; i++)
                {
                    var child = children[i];
                    child.Arrange(new Rect(new Point(left, top), child.DesiredSize));
                    left += child.DesiredSize.Width;
                }
            }
            widest = Math.Max(widest, rowWidth);
            top += rowHeight;
            start = end;
        }
        return new Size(widest, top);
    }
}
