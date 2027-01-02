using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace MiTVCast;

// The list can contain 10,000 channels. Lay out only visible rows, retaining
// the ListBox's native selection, automation, focus and ScrollIntoView.
public sealed class OnlineGrid : VirtualizingPanel, IScrollInfo
{
    public bool Posters { get; set; }
    private double HeightWithGap => Posters ? Math.Round((stride - Gap) * 1.45) + 49 + Gap : 88;
    private double Gap => Posters ? 16 : 12;
    private double MinimumWidth => Posters ? 128 : 205;
    private int columns = 1;
    private double stride;

    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren;
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner == null) return default;
        int count = owner.Items.Count;
        var width = double.IsInfinity(available.Width) ? MinimumWidth : available.Width;
        var previousColumns = columns;
        var previousHeight = HeightWithGap;
        columns = Math.Max(1, (int)((width + Gap) / (MinimumWidth + Gap)));
        stride = (width + Gap) / columns;
        var total = ((count + columns - 1) / columns) * HeightWithGap;
        var height = Math.Min(available.Height, total);
        if (ExtentHeight != total || ViewportWidth != width || ViewportHeight != height)
        {
            if (columns != previousColumns || HeightWithGap != previousHeight)
            {
                // Keep the first visible item in view when resizing the window.
                var anchor = (int)(VerticalOffset / previousHeight) * previousColumns;
                VerticalOffset = (anchor / columns) * HeightWithGap;
            }
            ExtentHeight = total;
            ViewportWidth = width;
            ViewportHeight = height;
            VerticalOffset = Math.Min(VerticalOffset, total - height);
            ScrollOwner?.InvalidateScrollInfo();
        }

        int first = (int)(VerticalOffset / HeightWithGap) * columns;
        int limit = Math.Min(count, (int)Math.Ceiling((VerticalOffset + height) / HeightWithGap) * columns);
        var generator = ItemContainerGenerator;
        for (int child = children.Count - 1; child >= 0; child--)
        {
            var position = new GeneratorPosition(child, 0);
            int index = generator.IndexFromGeneratorPosition(position);
            if (index >= first && index < limit) continue;
            generator.Remove(position, 1);
            RemoveInternalChildRange(child, 1);
        }
        if (first < limit)
        {
            var position = generator.GeneratorPositionFromIndex(first);
            using var generation = generator.StartAt(position, GeneratorDirection.Forward, true);
            for (int index = first; index < limit; index++)
            {
                var card = (UIElement)generator.GenerateNext(out bool created);
                if (created)
                {
                    InsertInternalChild(index - first, card);
                    generator.PrepareItemContainer(card);
                }
                card.Measure(new Size(stride - Gap, HeightWithGap - Gap));
            }
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (int child = 0; child < InternalChildren.Count; child++)
        {
            int index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(child, 0));
            InternalChildren[child].Arrange(new Rect((index % columns) * stride,
                (index / columns) * HeightWithGap - VerticalOffset, stride - Gap, HeightWithGap - Gap));
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (args.ItemUICount > 0)
        {
            int start = args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move
                ? args.OldPosition.Index : args.Position.Index;
            if (start >= 0 && start < InternalChildren.Count)
                RemoveInternalChildRange(start, Math.Min(InternalChildren.Count - start, args.ItemUICount));
        }
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        double top = (index / columns) * HeightWithGap;
        if (top < VerticalOffset) SetVerticalOffset(top);
        else if (top + HeightWithGap - Gap > VerticalOffset + ViewportHeight)
            SetVerticalOffset(top + HeightWithGap - ViewportHeight);
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        var item = ItemsControl.ContainerFromElement(ItemsControl.GetItemsOwner(this), visual) as UIElement;
        if (item == null || !IsAncestorOf(item)) return Rect.Empty;
        int index = ItemsControl.GetItemsOwner(this).ItemContainerGenerator.IndexFromContainer(item);
        if (index >= 0) BringIndexIntoView(index);
        return visual.TransformToAncestor(this).TransformBounds(rectangle);
    }

    internal static bool Navigate(ListBox list, Key key)
    {
        if (key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End) ||
            list.Items.Count == 0 || Keyboard.Modifiers != ModifierKeys.None) return false;
        // Mouse scrolling may have virtualized the selected item.
        static OnlineGrid? FindGrid(DependencyObject parent)
        {
            if (parent is OnlineGrid grid) return grid;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (FindGrid(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
            return null;
        }
        if (FindGrid(list) is not { } panel) return false;
        int current = list.ItemContainerGenerator.ContainerFromIndex(Math.Max(0, list.SelectedIndex)) == null
            ? (int)(panel.VerticalOffset / panel.HeightWithGap) * panel.columns : Math.Max(0, list.SelectedIndex);
        int page = Math.Max(1, (int)(panel.ViewportHeight / panel.HeightWithGap)) * panel.columns;
        int target = key switch
        {
            Key.Up => current - panel.columns, Key.Down => current + panel.columns,
            Key.Left => current - 1, Key.Right => current + 1,
            Key.PageDown => current + page, Key.PageUp => current - page,
            Key.Home => 0, _ => list.Items.Count - 1
        };
        list.SelectedIndex = Math.Max(0, Math.Min(list.Items.Count - 1, target));
        panel.BringIndexIntoView(list.SelectedIndex);
        list.UpdateLayout();
        (list.ItemContainerGenerator.ContainerFromIndex(list.SelectedIndex) as ListBoxItem)?.Focus();
        return true;
    }

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => ViewportWidth;
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset => 0;
    public double VerticalOffset { get; private set; }
    public ScrollViewer? ScrollOwner { get; set; }
    public void LineDown() => SetVerticalOffset(VerticalOffset + HeightWithGap);
    public void LineUp() => SetVerticalOffset(VerticalOffset - HeightWithGap);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void MouseWheelDown() => LineDown();
    public void MouseWheelUp() => LineUp();
    public void SetVerticalOffset(double offset)
    {
        var next = Math.Max(0, Math.Min(offset, ExtentHeight - ViewportHeight));
        if (VerticalOffset == next) return;
        VerticalOffset = next;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageLeft() { }
    public void PageRight() { }
}
