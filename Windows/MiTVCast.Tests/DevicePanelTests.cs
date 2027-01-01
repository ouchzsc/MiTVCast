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
                double cell = Math.Min(284, Math.Floor(width / rows[0]));
                double left = (width - rows[row] * cell) / 2;
                for (int column = 0; column < rows[row]; column++)
                {
                    var slot = Slot(index++);
                    fits &= slot == new Rect(left + column * cell, row * 260, cell, 260);
                }
            }
            check(fits && index == panel.Children.Count,
                $"Center {index} device cards in rows of {string.Join("/", rows)} at width {width}");
        }

        foreach (int count in new[] { 1, 2, 3, 4, 5, 7 })
        {
            while (panel.Children.Count < count)
                panel.Children.Add(new Border { Height = 244, Margin = new Thickness(8) });
            if (count <= 5) CheckRows(1200, count);
            else CheckRows(1200, 5, 2);
        }
        CheckRows(784, 5, 2);
        CheckRows(567, 4, 3);
        CheckRows(852, 5, 2);

        panel.Children.Clear();
        panel.Children.Add(new Border { Height = 190 });
        panel.Children.Add(new Border { Visibility = Visibility.Collapsed });
        panel.Children.Add(new Border { Height = 264 });
        panel.Children.Add(new Border { Height = 210 });
        panel.Children.Add(new Border { Height = 300 });
        Layout(540);
        check(Slot(0) == new Rect(0, 0, 180, 190) && Slot(2) == new Rect(180, 0, 180, 264) &&
              Slot(3) == new Rect(360, 0, 180, 210) && Slot(4) == new Rect(180, 264, 180, 300) &&
              panel.DesiredSize.Height == 564, "Device rows share equal slots and use the tallest visible card");
    }
}
