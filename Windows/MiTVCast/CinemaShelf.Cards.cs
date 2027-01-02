using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiTVCast;

internal partial class CinemaShelf
{
    private sealed class Rail
    {
        public string Section { get; }
        public string Heading => Section == "我的" ? "继续观看" : "近期" + Section;
        public List<Card> Cards { get; }
        internal Rail(string section, List<Card> cards) => (Section, Cards) = (section, cards);
    }

    private sealed class Card : INotifyPropertyChanged
    {
        private readonly CinemaCollection collection;
        public CinemaTitle Item { get; }
        public string Title => Item.Title;
        public bool Detail { get; set; }
        public bool Ready { get; set; } = true;
        public bool History { get; set; }
        public bool Saved { get; set; }
        public bool Movie => Item.Section is "电影" or "纪录片";
        public bool Resume => Detail ? ResumeHere : Progress != null;
        public bool ResumeHere { get; set; }
        private CinemaCollection.Record? Progress => collection.Position(Item);
        public string PlayLabel => Resume ? "▶  继续播放" : Movie || Detail ? "▶  播放" : "☰  选集";
        public string SecondaryLabel => Detail ? "投电视" : "ⓘ  详情";
        public string FavoriteLabel => collection.Favorite(Item) ? "✓  已收藏" : "＋  收藏";
        public string FavoriteTip => collection.Favorite(Item) ? "取消收藏" : "加入我的收藏";
        public string RemoveLabel => History ? "移除记录" : "取消收藏";
        public string Rating => Item.Rating.HasValue ? $"★ 豆瓣 {Item.Rating:0.0}    " : "";
        private string Genre => Item.Genre.Length == 0 ? Item.Section : Item.Genre;
        public string Badge => string.Join("   ·   ", new[] { Item.Year?.ToString(), Genre, Item.Area, Item.Remarks }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        public string Subtitle => Item.Year.HasValue ? $"{Item.Year} · {Genre}" : Genre;
        public string Status => Progress?.Episode ?? Item.Remarks;
        public double Fraction => Progress is { Duration: > 0 } p ? p.Elapsed / (double)p.Duration : 0;
        public string SavedDescription => History && Progress is { } p ? $"{Subtitle}    {p.Episode}  ·  {Clock(p.Elapsed)}" : Subtitle;
        public BitmapSource? Art { get; private set; }
        public Brush? Wash => Art == null ? null : new ImageBrush(Art) { Stretch = Stretch.UniformToFill };
        internal bool Requested;
        public event PropertyChangedEventHandler? PropertyChanged;

        internal Card(CinemaTitle title, CinemaCollection collection) => (Item, this.collection) = (title, collection);

        internal void SetArt(BitmapSource? source)
        {
            Art = source;
            Notify();
        }

        internal void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    }

    private readonly HashSet<Button> cards = new();
    private readonly DispatcherTimer preview = new() { Interval = TimeSpan.FromMilliseconds(260) };
    private Button? hovering;
    private CinemaImages images = null!;
    private CancellationTokenSource? pictures;
    private bool queued;

    private void Resize(object sender, SizeChangedEventArgs e)
    {
        Showcase.Height = Math.Max(191, Math.Min(365, ActualHeight - 384));
        DetailFeature.Height = Math.Max(224, Math.Min(370, ActualHeight * 0.43));
        Episodes.Columns = Math.Max(1, (int)((ActualWidth - 65) / 162));
        QueuePictures();
    }

    private void MonitorCard(object sender, RoutedEventArgs e)
    {
        cards.Add((Button)sender);
        QueuePictures();
    }

    private void ReleaseCard(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        cards.Remove(button);
        if (button.DataContext is Card card && card != Showcase.Content)
        {
            card.SetArt(null);
            card.Requested = false;
        }
    }

    private void HomeScroll(object sender, ScrollChangedEventArgs e) => QueuePictures();

    private void QueuePictures()
    {
        if (queued || pictures == null) return;
        queued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            queued = false;
            if (pictures == null) return;
            foreach (var button in cards)
            {
                if (!button.IsVisible || button.DataContext is not Card card || card.Requested ||
                    !IsAncestorOf(button)) continue;
                var bounds = button.TransformToAncestor(this).TransformBounds(new Rect(button.RenderSize));
                if (bounds.IntersectsWith(new Rect(-150, -60, ActualWidth + 300, ActualHeight + 120)))
                    FetchPicture(card);
            }
        }));
    }

    private async void FetchPicture(Card card)
    {
        if (pictures == null || card.Requested) return;
        card.Requested = true;
        var token = pictures.Token;
        var catalog = browser;
        if (card.Saved && card.Item.Poster == null && catalog != null)
        {
            try
            {
                var resolved = await catalog.ResolveAsync(card.Item, token);
                if (token.IsCancellationRequested) return;
                card.Item.Merge(resolved);
                card.Notify();
            }
            catch (Exception) { return; }
        }
        if (card.Item.Poster is not { } url || token.IsCancellationRequested) return;
        var source = await images.GetAsync(url, token);
        if (!token.IsCancellationRequested && card.Requested) card.SetArt(source);
    }

    private void Feature(Card card)
    {
        Showcase.Visibility = Visibility.Visible;
        Showcase.Content = card;
        FetchPicture(card);
    }

    private void Hover(object sender, RoutedEventArgs e)
    {
        if (tab != "首页" || Detail.IsVisible) return;
        hovering = (Button)sender;
        preview.Stop();
        preview.Start();
    }

    private void Highlight(object? sender, EventArgs e)
    {
        preview.Stop();
        if (tab == "首页" && Home.IsVisible && hovering is { DataContext: Card card, IsVisible: true } button &&
            (button.IsMouseOver || button.IsKeyboardFocused)) Feature(card);
        hovering = null;
    }

    private void ShowAll(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Rail row }) Change(row.Section);
    }

    private void ShiftRail(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: ScrollViewer scroller } button) return;
        double shift = Math.Max(1, Math.Floor(scroller.ViewportWidth / 149) - 1) * 149;
        scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset + (button.Tag is "Left" ? -shift : shift));
    }

    private void RailWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroller || e.Delta == 0) return;
        if (Keyboard.Modifiers == ModifierKeys.Shift)
            scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset - Math.Sign(e.Delta) * 149);
        else Home.ScrollToVerticalOffset(Home.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    private void OpenCard(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Card card } button)
        {
            if (Explore.IsVisible) Results.SelectedItem = card;
            OpenDetail(card.Item, card.History, button);
        }
    }

    private void StartTitle(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Card card } button) return;
        if (!card.Detail) OpenDetail(card.Item, card.Movie || card.Resume, button);
        else if (Next != null) Play(Next);
    }

    private void SecondaryAction(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Card card } button) return;
        if (!card.Detail) OpenDetail(card.Item, false, button);
        else if (Next != null) Cast?.Invoke(Next);
    }

    private void FavoriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Card card }) return;
        library.ToggleFavorite(card.Item);
        card.Notify();
        RefreshSaved();
    }

    private void RemoveSaved(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Card card }) return;
        if (card.History) library.Forget(card.Item);
        else library.ToggleFavorite(card.Item);
        RefreshSaved();
    }

    private void RefreshSaved()
    {
        SaveWarning.Visibility = Show(library.Failed);
        (Showcase.Content as Card)?.Notify();
        foreach (var card in cards.Select(b => b.DataContext).OfType<Card>()) card.Notify();
        var recent = library.Titles(true).Select(item => new Card(item, library) { History = true, Saved = true }).ToList();
        ContinueRow.Content = recent.Count > 0 ? new Rail("我的", recent.Take(16).ToList()) : null;
        ContinueRow.Visibility = Show(recent.Count > 0);
        if (tab != "我的") return;
        Recent.ItemsSource = recent;
        Favorites.ItemsSource = library.Titles(false).Select(item => new Card(item, library) { Saved = true }).ToList();
        RecentLabel.Visibility = Show(recent.Count > 0);
        FavoritesLabel.Visibility = Show(Favorites.Items.Count > 0);
        EmptyMine.Visibility = Show(recent.Count + Favorites.Items.Count == 0);
    }
}
