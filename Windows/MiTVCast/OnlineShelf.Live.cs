using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MiTVCast;

public partial class OnlineShelf
{
    private readonly DispatcherTimer guideTimer = new();
    private CancellationTokenSource? guideRequest;
    private DateTimeOffset refreshSchedule;
    private (long Start, string Channel, string Title)[]? schedule;
    internal Func<Uri, CancellationToken, Task<byte[]>> FetchGuide { get; set; } = OnlineFeed.LiveGuideAsync;
    internal Action<Uri> OpenOfficial { get; set; } = url =>
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    private void GuideClick(object sender, RoutedEventArgs e)
    {
        Display(!GuidePage.IsVisible);
        (GuidePage.IsVisible ? GuideReload : GuideToggle).Focus();
    }

    private void ShowGuide(bool show)
    {
        Browser.Visibility = VisibleIf(!show && sources.Count > 0);
        if (GuidePage.Visibility == VisibleIf(show)) return;
        GuidePage.Visibility = VisibleIf(show);
        GuideToggle.Content = show ? "我的来源" : "CCTV · NBA";
        if (show)
        {
            GuideScroll.ScrollToTop();
            GamesInfo.Visibility = ProgramsInfo.Visibility = Visibility.Visible;
            GamesInfo.Text = ProgramsInfo.Text = "正在读取节目…";
            LoadGuide();
            return;
        }
        guideTimer.Stop();
        guideRequest?.Cancel();
        guideRequest = null;
        schedule = null;
        Programs.ItemsSource = Games.ItemsSource = Previews.ItemsSource = null;
        PreviewSection.Visibility = Visibility.Collapsed;
    }

    private async void LoadGuide(bool automatic = false)
    {
        if (guideRequest != null || GuidePage.Visibility != Visibility.Visible) return;
        guideTimer.Stop();
        GuideReload.IsEnabled = false;
        using var request = new CancellationTokenSource();
        guideRequest = request;
        var token = request.Token;
        var fetch = FetchGuide;
        GuideInfo.Text = Tools.Visibility == Visibility.Visible
            ? "在默认浏览器观看央视网直播。仅列出节目单标明免会员的频道。"
            : "无法读取本机订阅，请检查文件权限。仍可在浏览器观看央视网直播。";

        async Task<T[]?> Read<T>(Uri url, Func<byte[], T[]> parse)
        {
            try
            {
                var data = await fetch(url, token).ConfigureAwait(false);
                return await Task.Run(() => parse(data), token).ConfigureAwait(false);
            }
            catch (Exception) { return null; }
        }

        // Announcements can load independently of the current programme and never produce links.
        var programs = Read(LiveGuide.ProgramsUrl, bytes =>
            LiveGuide.Programs(bytes, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var upcoming = automatic && DateTimeOffset.UtcNow < refreshSchedule ? null :
            Task.WhenAll(LiveGuide.ScheduleUrls(DateTimeOffset.UtcNow).Select(url => Read(url, LiveGuide.Schedule)));
        var current = await programs;
        if (request != guideRequest) return;
        Programs.ItemsSource = current;
        Games.ItemsSource = current?.Where(s => s.IsGame).ToArray();
        GamesInfo.Visibility = VisibleIf(Games.Items.Count == 0);
        GamesInfo.Text = current == null ? "暂时无法确认 NBA 转播。" : "当前暂无可看的 NBA 直播。";
        ProgramsInfo.Visibility = VisibleIf(Programs.Items.Count == 0);
        ProgramsInfo.Text = current == null ? "无法读取央视节目，请检查网络后刷新。" : "暂时没有可确认免费的节目，请稍后刷新。";

        if (upcoming != null)
        {
            var days = await upcoming;
            if (request != guideRequest) return;
            schedule = days.All(day => day == null) ? null : days.Where(day => day != null).SelectMany(day => day!).ToArray();
            refreshSchedule = DateTimeOffset.UtcNow.AddMinutes(days.Any(day => day == null) ? 1 : 15);
        }
        var now = DateTimeOffset.UtcNow;
        Previews.ItemsSource = schedule == null ? null : LiveGuide.Previews(schedule, now);
        PreviewSection.Visibility = VisibleIf(Previews.Items.Count > 0);
        if (schedule == null && current != null) GamesInfo.Text = "当前暂无 NBA 直播，暂时无法读取转播预告。";
        guideRequest = null;
        GuideReload.IsEnabled = true;
        // Recheck near the next programme boundary and at least every minute on this page.
        var next = (current ?? Array.Empty<LiveShow>()).Select(p => p.End - now.ToUnixTimeSeconds())
            .DefaultIfEmpty(60).Min();
        guideTimer.Interval = TimeSpan.FromSeconds(Math.Max(2, Math.Min(60, next + 1)));
        guideTimer.Start();
    }

    private void OpenShow(object sender, RoutedEventArgs e)
    {
        if (!GuidePage.IsVisible || !PageContent.IsEnabled || sender is not Button { DataContext: LiveShow show } ||
            !Programs.Items.Contains(show)) return;
        if (!show.Current(DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
        {
            LoadGuide();
            GuideInfo.Text = "节目已切换，请重新选择。";
            return;
        }
        try { OpenOfficial(show.Url); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.Security.SecurityException)
        {
            GuideInfo.Text = "无法打开央视网，请检查默认浏览器设置。";
        }
    }
}
