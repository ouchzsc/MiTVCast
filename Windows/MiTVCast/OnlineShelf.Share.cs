using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace MiTVCast;

public partial class OnlineShelf
{
    private VodShare? share;
    internal VodShare? Share
    {
        get => share;
        set
        {
            if (share != null) share.Changed -= UpdateShare;
            share = value;
            if (share != null) share.Changed += UpdateShare;
            UpdateShare();
        }
    }

    private void OpenShare(object sender, RoutedEventArgs e)
    {
        if (live || share == null) return;
        PageContent.IsEnabled = false;
        SharePanel.Visibility = Visibility.Visible;
        ShareClose.Focus();
        foreach (var source in sources.Where(VodShare.Eligible))
        {
            var option = new CheckBox
            {
                IsChecked = true, Tag = source, Cursor = System.Windows.Input.Cursors.Hand,
                Margin = new Thickness(0, 5, 12, 5), VerticalContentAlignment = VerticalAlignment.Center,
                Content = new TextBlock
                {
                    Text = source.Name, ToolTip = source.Name, Foreground = Brushes.White,
                    TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 306, Margin = new Thickness(4, 0, 0, 0)
                }
            };
            AutomationProperties.SetName(option, source.Name);
            option.Checked += InclusionChanged;
            option.Unchecked += InclusionChanged;
            ShareSources.Children.Add(option);
        }
        UpdateShare();
    }

    private void CloseShare()
    {
        SharePanel.Visibility = Visibility.Collapsed;
        ShareSources.Children.Clear();
        ShareTargets.Children.Clear();
        PageContent.IsEnabled = true;
    }

    private IEnumerable<OnlineSubscription> Included =>
        ShareSources.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (OnlineSubscription)c.Tag);

    private void InclusionChanged(object sender, RoutedEventArgs e) => ShareTargets.IsEnabled = Included.Any();

    private void UpdateShare()
    {
        if (share == null || live || storage == null)
        {
            Cinema.ShareButton.Visibility = ShareButton.Visibility = Visibility.Collapsed;
            return;
        }
        Cinema.ShareButton.Visibility = ShareButton.Visibility = VisibleIf(share.Enabled || sources.Any(VodShare.Eligible));
        ShareLabel.Text = share.Online ? "电视选片已连接" : share.Enabled ? "电视选片待连接" : "电视选片";
        Cinema.ShareButton.Foreground = share.Enabled ? (Brush)FindResource("Sea") : Brushes.White;
        Cinema.ShareButton.ToolTip = ShareButton.ToolTip = share.Enabled ? share.Status : "电视选片 · 让电视通过这台电脑读取点播目录";
        if (SharePanel.Visibility != Visibility.Visible) return;
        ShareStatus.Visibility = VisibleIf(share.Status.Length > 0);
        ShareStatus.Text = share.Status;
        ShareStatus.Foreground = share.Online ? (Brush)FindResource("Sea") : Brushes.White;
        ShareStop.Visibility = VisibleIf(share.Enabled);
        ShareOptions.Visibility = VisibleIf(!share.Enabled && share.LanEnabled);
        ShareHint.Text = share.Enabled
            ? "在电视的「在线影视」中打开相同订阅，选择用电脑读取（电视 1.22 显示为「用 Mac 读取」）。请保持这台电脑开机并运行 MiTVCast。\n\n如需更换电视或订阅，请先停用。已在播放的视频不受影响。"
            : !share.LanEnabled ? "请在本机设置中开启局域网互联。"
            : "这台电脑为电视读取以下订阅的目录、海报和分集。电视须已保存相同地址，视频仍由电视直接播放。";
        ShareRefresh.Content = share.Searching ? "正在搜索…" : "重新搜索";
        ShareRefresh.IsEnabled = !share.Searching;
        ShareTargets.Children.Clear();
        NoTargets.Visibility = VisibleIf(!share.Searching && share.Targets.Count == 0);
        if (share.Enabled || !share.LanEnabled) return;
        ShareTargets.IsEnabled = Included.Any();
        foreach (var tv in share.Targets)
        {
            var row = new DockPanel();
            var name = TVMessage.Clean(tv.Name, "MiTVCast TV", 32);
            var ip = new TextBlock { Text = tv.IP.ToString(), Foreground = (Brush)FindResource("Soft"),
                FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            DockPanel.SetDock(ip, Dock.Right);
            row.Children.Add(ip);
            row.Children.Add(new TextBlock { Text = name, ToolTip = name, TextTrimming = TextTrimming.CharacterEllipsis });
            var target = new Button
            {
                Content = row, Background = (Brush)FindResource("Card"), Height = 43,
                Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(0, 10, 0, 0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(target, name + " " + ip.Text);
            target.Click += (_, _) =>
            {
                if (SharePanel.IsVisible && Included.Any()) share?.Start(tv, Included.ToArray());
            };
            ShareTargets.Children.Add(target);
        }
    }

    private void SearchTargets(object sender, RoutedEventArgs e) => share?.Refresh();
    private void StopShare(object sender, RoutedEventArgs e) => share?.Stop();
}
