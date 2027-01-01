using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MiTVCast.Tests;

internal static class DevicePanelTests
{
    public static void Run(Action<bool, string> check)
    {
        var panel = new DevicePanel();
        void Layout(double width)
        {
            panel.Measure(new Size(width, double.PositiveInfinity));
            panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));
        }

        Rect Slot(int index) => LayoutInformation.GetLayoutSlot((FrameworkElement)panel.Children[index]);

        void CheckRows(double width, params int[] rows)
        {
            Layout(width);
            bool fits = panel.DesiredSize.Height == rows.Length * 260;
            int index = 0;
            for (int row = 0; row < rows.Length; row++)
            {
                double left = (width - rows[row] * 284) / 2;
                for (int column = 0; column < rows[row]; column++)
                {
                    var slot = Slot(index++);
                    fits &= slot == new Rect(left + column * 284, row * 260, 284, 260);
                }
            }
            check(fits && index == panel.Children.Count,
                $"Center {index} device cards in rows of {string.Join("/", rows)} at width {width}");
        }

        foreach (int count in new[] { 1, 2, 3, 4, 7 })
        {
            while (panel.Children.Count < count)
                panel.Children.Add(new Border { Width = 268, Height = 244, Margin = new Thickness(8) });
            if (count <= 3) CheckRows(1200, count);
            else if (count == 4) CheckRows(1200, 3, 1);
            else CheckRows(1200, 3, 3, 1);
        }
        CheckRows(784, 2, 2, 2, 1);
        CheckRows(567, 1, 1, 1, 1, 1, 1, 1);
        CheckRows(852, 3, 3, 1);

        panel.Children.Clear();
        panel.Children.Add(new Border { Width = 210, Height = 190 });
        panel.Children.Add(new Border { Visibility = Visibility.Collapsed });
        panel.Children.Add(new Border { Width = 300, Height = 264 });
        panel.Children.Add(new Border { Width = 200, Height = 210 });
        panel.Children.Add(new Border { Width = 400, Height = 300 });
        Layout(784);
        check(Slot(0) == new Rect(37, 0, 210, 190) && Slot(2) == new Rect(247, 0, 300, 264) &&
              Slot(3) == new Rect(547, 0, 200, 210) && Slot(4) == new Rect(192, 264, 400, 300) &&
              panel.DesiredSize.Height == 564, "Device rows use measured widths and the tallest visible card");
    }
}
