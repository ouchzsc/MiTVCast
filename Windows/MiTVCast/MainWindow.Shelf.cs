using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace MiTVCast;

public partial class MainWindow
{
    // Entry TV controls the back route. The output may be changed independently.
    private HomeDevice? selectedTV, outputTV, shelfSource;
    private LibraryPage? visiblePage;
    private readonly Stack<(string Id, string Name, int Offset, bool Series)> parents = new();
    private (string Id, string Name, int Offset, bool Series) folder;
    private int browseVersion;
    private bool? pausedLibrary;
    private bool offline, denied;
    private Action? acceptDialog;
    private IInputElement? dialogOrigin;
    private readonly SemaphoreSlim thumbnails = new(1, 1);
    private readonly SemaphoreSlim backdrops = new(1, 1);
    private CancellationTokenSource? shelfImages;

    internal void AttachLibrary(DesktopLibrary library) => desktopLibrary = library;

    private int InvalidateShelf()
    {
        // Invalidate callbacks before cancellation can wake a waiting preview.
        int version = ++browseVersion;
        var previous = shelfImages;
        shelfImages = null;
        previous?.Cancel();
        previous?.Dispose();
        return version;
    }

    private void BindLibraryPages()
    {
        Shelf.Back += ShelfBack;
        Shelf.PickComputer += key =>
        {
            if (cards.FirstOrDefault(c => c.Key == key && c.Kind != HomeDeviceKind.TV) is { } source)
                Browse(source);
        };
        Shelf.PickItem += PickItem;
        Shelf.Manage += OpenLocalSettings;
        Shelf.ChooseFolder += PickLocalFolder;
        Shelf.Details += () =>
        {
            if (shelfSource?.Kind == HomeDeviceKind.Local) LocalShelfOptions();
            else if (ShelfPeer is { } peer) OpenDeviceDetails(peer);
            else Notice("设备已离线", "请返回全部设备并重新搜索这台电脑。");
        };
        Shelf.Help += ShowHelpOverlay;
        Shelf.Retry += RetryShelf;
        Shelf.Page += offset => { folder.Offset = offset; LoadShelf(); };
        Shelf.ChooseOutput += ChooseOutput;
        Shelf.Classic += ClassicFromTV;
        Viewer.Back += ViewerBack;
        Viewer.StopRequested += () => ControlScreen("stop");
        Viewer.ToggleRequested += () => ControlScreen(screenPaused ? "resume" : "pause");
        Viewer.SeekRequested += seconds => ControlScreen("seek", seconds);
        Viewer.Failed += text => { ViewerBack(); Notice("无法播放", text); };
    }

    private void SetLibraryPaused(bool paused)
    {
        if (pausedLibrary == paused || lifetime.IsCancellationRequested) return;
        // Sharing raises Changed synchronously. Latch first so a nested render is idempotent.
        pausedLibrary = paused;
        if (paused)
        {
            StopDesktop();
            CloseLibraryPages();
            Sharing.Pause();
            ReleaseSelection(libraryMovie);
            if (Viewer.Visibility == Visibility.Visible || Shelf.Visibility == Visibility.Visible) GoHome(this, new RoutedEventArgs());
        }
        else
        {
            try
            {
                Sharing.Resume();
                Sharing.Restore();
            }
            catch (Exception ex) { Message(ex.Message); }
        }
        RenderHomeState();
    }

    private PeerDevice? ShelfPeer => shelfSource?.Kind == HomeDeviceKind.Peer ?
        computers.FirstOrDefault(p => p.Id == shelfSource.Id && p.Online) : null;

    private string BackLabel => parents.Count > 0 ? parents.Peek().Name : selectedTV?.Name ?? "全部设备";

    private void ShowSources()
    {
        if (selectedTV == null) return;
        InvalidateShelf();
        shelfSource = outputTV = null;
        visiblePage = null;
        parents.Clear();
        ShowPage(Shelf);
        Shelf.ShowSources(selectedTV, cards, desktopLibrary?.BrowseRoot != null || Sharing.Root != null);
    }

    private void ClassicFromTV()
    {
        if (selectedTV == null) return;
        var row = TVs.Items.OfType<Renderer>().FirstOrDefault(d => d.IP == selectedTV.Id);
        if (row == null) { Notice("电视已离线", "请返回全部设备重新搜索。"); return; }
        if (playback != null && Target?.IP != row.IP) { Notice("正在投屏", "请先停止当前投屏，再选择另一台电视。"); return; }
        if (playback == null) TVs.SelectedItem = row;
        OpenCast(this, new RoutedEventArgs());
    }

    private void Browse(HomeDevice source)
    {
        shelfSource = source;
        outputTV = selectedTV;
        ShowPage(Shelf);
        LoadShelfRoot();
    }

    private void LoadShelfRoot()
    {
        folder = ("", shelfSource?.Kind == HomeDeviceKind.Local ? "本机片库" : "共享视频", 0, false);
        parents.Clear();
        LoadShelf();
    }

    private void LocalShelfOptions()
    {
        OpenDialog("本机片库", desktopLibrary?.BrowseRoot ?? "", null, null);
        AddOption("选择本机文件夹…", PickLocalFolder);
        if (desktopLibrary?.Root is { } shared && desktopLibrary.BrowseRoot != shared)
            AddOption("回到电脑共享目录", () => ChangeLocalFolder(null));
        AddOption("本机设置", OpenLocalSettings);
    }

    private void PickLocalFolder()
    {
        if (shelfSource?.Kind != HomeDeviceKind.Local || desktopLibrary == null) return;
        using var picker = new Forms.FolderBrowserDialog
        {
            Description = "仅在本次运行中浏览此文件夹，不更改电脑或电视共享设置。",
            ShowNewFolderButton = false,
            SelectedPath = desktopLibrary.BrowseRoot ?? Sharing.Root ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };
        if (picker.ShowDialog(new DialogOwner(this)) == Forms.DialogResult.OK && !lifetime.IsCancellationRequested)
            ChangeLocalFolder(picker.SelectedPath);
    }

    private void ChangeLocalFolder(string? path)
    {
        if (screening is { Peer: null }) { Notice("正在投屏", "请先结束本机投屏，再切换片库。"); return; }
        try
        {
            desktopLibrary.SelectLocalFolder(path);
            LoadShelfRoot();
        }
        catch (IOException) { Notice("无法打开文件夹", "请确认所选文件夹位于本地磁盘且可以访问。"); }
    }

    private void ShelfBack()
    {
        if (startingMovie) return;
        if (parents.Count > 0)
        {
            folder = parents.Pop();
            LoadShelf();
        }
        else if (selectedTV != null && shelfSource != null) ShowSources();
        else GoHome(this, new RoutedEventArgs());
    }

    private void RetryShelf()
    {
        if (shelfSource != null) LoadShelf();
        else { RefreshHome(this, new RoutedEventArgs()); ShowSources(); }
    }

    private void RefreshShelfIdentity(bool changed = false)
    {
        if (peers != null && pausedLibrary.HasValue && pausedLibrary.Value == peers.Enabled)
            SetLibraryPaused(!peers.Enabled);
        if (localStream?.Peer is { } playing && (playing.RemoteAccess == PeerAccess.None ||
            !playing.Online || !computers.Contains(playing)))
        {
            Viewer.Reset();
            ViewerBack();
            Notice("共享已断开", "请确认片源电脑在线，并已允许本机访问。");
        }
        if (Shelf.Visibility != Visibility.Visible || startingMovie) return;
        if (shelfSource == null)
        {
            if (changed) ShowSources();
            return;
        }
        if (shelfSource.Kind == HomeDeviceKind.Local) return;
        bool blocked = ShelfPeer?.RemoteAccess == PeerAccess.None;
        if ((ShelfPeer == null || blocked) == offline && blocked == denied) return;
        CloseDialog();
        LoadShelf();
    }

    private async void LoadShelf()
    {
        var source = shelfSource;
        if (source == null || lifetime.IsCancellationRequested) return;
        int version = InvalidateShelf();
        visiblePage = null;
        var peer = ShelfPeer;
        bool local = source.Kind == HomeDeviceKind.Local;
        denied = peer?.RemoteAccess == PeerAccess.None;
        offline = source.Kind == HomeDeviceKind.Peer && (peer == null || denied);
        if (local && desktopLibrary != null && screening is not { Peer: null })
        {
            // Browsing a TV folder locally never grants it to other computers.
            try { desktopLibrary.UseLocalDefault(Sharing.Root); }
            catch (IOException) { /* If unavailable, offer a local folder picker below. */ }
        }
        if (offline || desktopLibrary == null || local && desktopLibrary.BrowseRoot == null)
        {
            Shelf.ShowMessage(source, BackLabel, offline ? (peer == null ? "这台电脑已离线。" : "对方未允许本机访问。") :
                local ? "选择视频文件夹，即可在这台电脑上观看。不会自动开启共享。" : "暂时无法读取对方的共享视频。", local);
            if (offline) Shelf.Status.Text = peer == null ? "离线" : "未授权";
            return;
        }
        Shelf.ShowMessage(source, BackLabel, local ? "正在读取本机片库…" : "正在读取共享视频…", false);
        try
        {
            var page = await desktopLibrary.PageAsync(peer, folder.Id, folder.Offset);
            if (version != browseVersion || lifetime.IsCancellationRequested) return;
            shelfImages = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var token = shelfImages.Token;
            visiblePage = page;
            folder.Offset = page.Offset;
            Shelf.ShowVideos(source, BackLabel, folder.Name, outputTV?.Name ?? "这台电脑", page.Total, page.Offset,
                page.Items, folder.Series);
            // Keep the fast previews in order. Only the featured tile gets a separate
            // full-size request, which must not block the rest of the grid.
            foreach (var item in page.Items.Where(i => LibraryShelf.Displayable(i) && (!i.Folder || i.Episodes != null))
                         .OrderByDescending(i => i.Id == Shelf.FeaturedId))
            {
                if (version != browseVersion || token.IsCancellationRequested) return;
                await thumbnails.WaitAsync(token);
                try
                {
                    if (version != browseVersion || token.IsCancellationRequested) return;
                    var preview = await desktopLibrary.PreviewAsync(peer, item.Id, token);
                    if (version == browseVersion && !token.IsCancellationRequested)
                        Shelf.SetPreview(item.Id, preview.Image, preview.Duration);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception) { /* A missing preview must not make the movie inaccessible. */ }
                finally { thumbnails.Release(); }
                if (version == browseVersion && !token.IsCancellationRequested &&
                    item.Id == Shelf.FeaturedId && page.OffersBackdrop(item.Id))
                    _ = LoadBackdropAsync(desktopLibrary, peer, page, item.Id, version, token);
            }
        }
        catch (Exception ex)
        {
            if (version == browseVersion && !lifetime.IsCancellationRequested)
                Shelf.ShowMessage(source, BackLabel, ex is IOException ? ex.Message : "无法读取共享视频，请检查连接后重试。", false);
        }
    }

    private async Task LoadBackdropAsync(DesktopLibrary library, PeerDevice? peer, LibraryPage page, string id,
        int version, CancellationToken token)
    {
        try
        {
            await backdrops.WaitAsync(token);
            try
            {
                if (version != browseVersion || token.IsCancellationRequested) return;
                var bitmap = await library.BackdropAsync(peer, page, id, token);
                if (bitmap != null && version == browseVersion && !token.IsCancellationRequested)
                    Shelf.SetBackdrop(id, bitmap);
            }
            finally { backdrops.Release(); }
        }
        catch (Exception) { /* The small preview remains usable even when the HD source disappears. */ }
    }

    private void PickItem(string id)
    {
        if (startingMovie || visiblePage?.Items.FirstOrDefault(i => i.Id == id) is not { } item || shelfSource == null) return;
        if (item.Folder)
        {
            parents.Push(folder);
            folder = (item.Id, item.Name, 0, item.Episodes > 0);
            LoadShelf();
            return;
        }
        if (!LibraryShelf.Displayable(item)) return;
        if (screening != null && screening.TV != outputTV?.Id)
        {
            OpenDialog("已有投屏在进行", "请先返回播放并结束当前投屏。", "返回播放", () =>
            {
                if (screening != null) ShowPage(Viewer);
            });
            return;
        }
        if (outputTV == null) { StartLibraryMovie(item, null); return; }
        var target = TargetFor(outputTV);
        if (target == null) { Notice("电视已离线", "请重新选择播放位置。"); return; }
        int version = browseVersion;
        var previous = screening;
        OpenDialog("在" + outputTV.Name + "上播放？",
            $"将用「{shelfSource.Name}」上的《{Path.GetFileNameWithoutExtension(item.Name)}》替换电视当前播放的内容。",
            "在电视上播放", () =>
            {
                var current = outputTV == null ? null : TargetFor(outputTV);
                if (version != browseVersion || previous != screening || current == null || current.Control != target.Control ||
                    current.ReceiverID != target.ReceiverID || current.Name != target.Name)
                {
                    Notice("设备已变化", "请重新选择片源和电视。");
                    return;
                }
                StartLibraryMovie(item, current);
            });
    }

    private Renderer? TargetFor(HomeDevice card) => devices.FirstOrDefault(d => d.IP == card.Id);

    private void ChooseOutput()
    {
        if (startingMovie) return;
        OpenDialog("在哪里播放？", "", null, null);
        void Pick(HomeDevice? destination)
        {
            if (destination != null && TargetFor(destination) == null)
            {
                Notice("电视已离线", "请重新选择播放位置。");
                return;
            }
            outputTV = destination;
            Shelf.SetOutput(destination?.Name ?? "这台电脑");
        }
        AddOption("这台电脑", () => Pick(null), outputTV == null);
        foreach (var tv in cards.Where(c => c.Kind == HomeDeviceKind.TV))
            AddOption(tv.Name + (tv.Caption.Contains(" · ") ? "  ·  " + tv.Id : ""), () => Pick(tv), outputTV?.Key == tv.Key);
    }

    private void ShowHelpOverlay()
    {
        OpenDialog("找不到设备？", "确认电脑和电视都已连接到同一个局域网，并在每台设备上打开 MiTVCast。\n\n如果仍然找不到，请检查应用的本地网络访问权限和设备的互联设置。",
            "重新搜索", () => { GoHome(this, new RoutedEventArgs()); RefreshHome(this, new RoutedEventArgs()); });
        if (playback == null) AddOption("输入电视地址", () => OpenAddress(this, new RoutedEventArgs()));
        AddOption("本地文件投屏", () => OpenCast(this, new RoutedEventArgs()));
        AddOption("电脑互控设置", () => ShowPeers(this, new RoutedEventArgs()));
    }

    private void Notice(string title, string body) => OpenDialog(title, body, null, null);

    private void OpenDialog(string title, string body, string? ok, Action? action)
    {
        dialogOrigin = Keyboard.FocusedElement;
        DialogTitle.Text = title;
        DialogCopy.Text = body;
        DialogCopy.Visibility = Show(body.Length > 0);
        DialogActions.Visibility = Show(ok != null);
        DialogAccept.Content = ok;
        acceptDialog = action;
        DialogOptions.Children.Clear();
        DialogShade.Visibility = Visibility.Visible;
        if (IsActive) Dismiss.Focus();
    }

    private void AddOption(string label, Action select, bool chosen = false)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = label, MaxWidth = 304, TextTrimming = TextTrimming.CharacterEllipsis },
            ToolTip = label, Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(12, 10, 12, 10),
            Background = chosen ? new SolidColorBrush(Color.FromRgb(88, 21, 29)) : Brushes.Transparent,
            Foreground = chosen ? new SolidColorBrush(Color.FromRgb(255, 105, 115)) : Brushes.White
        };
        if (chosen) ((TextBlock)button.Content).Text = "✓   " + label;
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        button.Click += (_, _) => { CloseDialog(); select(); };
        DialogOptions.Children.Add(button);
    }

    private void CloseDialog()
    {
        if (DialogShade.Visibility != Visibility.Visible) return;
        acceptDialog = null;
        DialogShade.Visibility = Visibility.Collapsed;
        DialogOptions.Children.Clear();
        if (IsActive && dialogOrigin is UIElement { IsEnabled: true, IsVisible: true } previous) previous.Focus();
        dialogOrigin = null;
    }

    private void DismissShade(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == DialogShade) CloseDialog();
    }

    private void DismissDialog(object sender, RoutedEventArgs e) => CloseDialog();

    private void AcceptDialog(object sender, RoutedEventArgs e)
    {
        var action = acceptDialog;
        CloseDialog();
        action?.Invoke();
    }
}
