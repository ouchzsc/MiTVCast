using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MiTVCast;

// Presentation only. Opening an unbound control never reads or changes network or sharing state.
public partial class DeviceSettings : UserControl
{
    internal enum Option { Home, Help, Folders, Desktop, Link, Advanced, Control, Update, PeerAdvanced, ClosePeer }
    private Action<Option>? request;
    private Action? approve;
    private IInputElement? previousFocus;
    private bool peerOnly;

    public DeviceSettings()
    {
        InitializeComponent();
        ReturnHome.Click += (_, _) => Back();
        ClosePopup.Click += (_, _) => Back();
        Cancel.Click += (_, _) => Back();
        Accept.Click += (_, _) => Run(approve);
        HelpButton.Click += (_, _) => Request(Option.Help);
        Advanced.Click += (_, _) => Request(Option.Advanced);
        PeerAdvanced.Click += (_, _) => Request(Option.PeerAdvanced);
        Folders.Click += (_, _) => Request(Option.Folders);
        Desktop.Click += (_, _) => Request(Option.Desktop);
        Lan.Click += (_, _) => Toggle(Lan, Option.Link);
        ControlGrant.Click += (_, _) => Toggle(ControlGrant, Option.Control);
        UpdateGrant.Click += (_, _) => Toggle(UpdateGrant, Option.Update);
    }

    private void Toggle(CheckBox source, Option option)
    {
        // Show the saved state while the user is reviewing a confirmation.
        source.IsChecked = source.IsChecked != true;
        Request(option);
    }

    private void Request(Option option) => Run(() => request?.Invoke(option));

    private void Run(Action? action)
    {
        if (action == null) return;
        Report("");
        try { action(); }
        catch (Exception ex) { Report(ex.Message); }
    }

    internal void Report(string message)
    {
        var label = Shade.Visibility == Visibility.Visible ? PopupStatus : PageStatus;
        label.Text = message;
        label.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (message.Length != 0) label.BringIntoView();
    }

    internal void Open(bool details, Action<Option> handler)
    {
        request = handler;
        previousFocus = Keyboard.FocusedElement;
        peerOnly = details;
        approve = null;
        Page.Visibility = details ? Visibility.Collapsed : Visibility.Visible;
        Page.IsEnabled = !details;
        Shade.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        Report("");
        if (!details)
        {
            PageScroll.ScrollToTop();
            if (Window.GetWindow(this)?.IsActive == true) ReturnHome.Focus();
        }
    }

    internal void Back()
    {
        if (peerOnly)
        {
            Visibility = Visibility.Collapsed;
            Request(Option.ClosePeer);
            if (Window.GetWindow(this)?.IsActive == true && previousFocus is UIElement { IsVisible: true, IsEnabled: true } origin) origin.Focus();
        }
        else if (Shade.Visibility == Visibility.Visible)
        {
            approve = null;
            Options.Children.Clear();
            Shade.Visibility = Visibility.Collapsed;
            Page.IsEnabled = true;
            if (Window.GetWindow(this)?.IsActive == true && previousFocus is UIElement { IsVisible: true, IsEnabled: true } origin) origin.Focus();
        }
        else Request(Option.Home);
    }

    private void ClickShade(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource != Shade) return;
        e.Handled = true;
        Back();
    }

    internal void RenderLocal(string name, string? computerRoot, string? tvRoot, bool connected, string desktopStatus)
    {
        static string FolderName(string path)
        {
            string leaf = Path.GetFileName(path.TrimEnd('\\'));
            return string.IsNullOrEmpty(leaf) ? path : leaf;
        }
        MachineName.Text = name;
        MachineName.ToolTip = name;
        Folders.Content = computerRoot == null && tvRoot == null ? "选择文件夹" : "管理共享";
        var shared = new List<string>();
        if (computerRoot != null) shared.Add($"电脑「{FolderName(computerRoot)}」");
        if (tvRoot != null) shared.Add($"电视「{FolderName(tvRoot)}」");
        FolderInfo.Text = shared.Count == 0 ? "选择文件夹，允许其他电脑或电视浏览和播放里面的视频。" :
            (connected ? "共享目录　" : "共享已暂停　") + string.Join("　·　", shared);
        DesktopInfo.Text = desktopStatus;
        Lan.IsChecked = connected;
        LanInfo.Text = connected ? "同网电脑默认可控制投屏、访问已共享的视频和请求更新。仅在信任的网络开启。" :
            "互联已关闭。开启后，同一局域网的电脑可以发现本机。";
    }

    internal void RenderPeer(PeerDevice device, bool online, PeerAccess access)
    {
        bool opening = Shade.Visibility != Visibility.Visible;
        peerOnly = true;
        Page.Visibility = Visibility.Collapsed;
        Page.IsEnabled = false;
        Permissions.Visibility = Shade.Visibility = Visibility.Visible;
        Caution.Visibility = Actions.Visibility = Visibility.Collapsed;
        PopupTitle.Text = device.Name;
        PopupTitle.ToolTip = device.Name;
        string platform = device.Platform == "Mac" ? "macOS" : device.Platform;
        Description.Text = $"{platform}  ·  ID {device.ShortId}  ·  " + (online ? device.Address?.ToString() : "已离线");
        Description.ToolTip = device.Id;
        ControlGrant.IsChecked = access != PeerAccess.None;
        UpdateGrant.IsChecked = access == PeerAccess.Update;
        UpdateRow.Visibility = access == PeerAccess.None ? Visibility.Collapsed : Visibility.Visible;
        ControlGrant.IsEnabled = PeerAdvanced.IsEnabled = online;
        UpdateGrant.IsEnabled = online && access != PeerAccess.None;
        if (!opening) return;
        Options.Children.Clear();
        Report("");
        DialogScroll.ScrollToTop();
        if (Window.GetWindow(this)?.IsActive == true) ClosePopup.Focus();
    }

    internal void ShowPrompt(string title, string description, string? warning,
        (string title, Action apply)? primary, params (string title, Action apply)[] options)
    {
        if (Shade.Visibility != Visibility.Visible) previousFocus = Keyboard.FocusedElement;
        Page.IsEnabled = false;
        Permissions.Visibility = Visibility.Collapsed;
        Shade.Visibility = Visibility.Visible;
        PopupTitle.Text = title;
        PopupTitle.ToolTip = title;
        Description.Text = description;
        Description.ToolTip = null;
        Warning.Text = warning ?? "";
        Caution.Visibility = warning == null ? Visibility.Collapsed : Visibility.Visible;
        approve = primary?.apply;
        Accept.Content = primary?.title;
        Actions.Visibility = primary == null ? Visibility.Collapsed : Visibility.Visible;
        Options.Children.Clear();
        foreach (var option in options)
        {
            var button = new Button { Content = option.title, Margin = new Thickness(0, 7, 0, 0) };
            button.Click += (_, _) => Run(option.apply);
            Options.Children.Add(button);
        }
        Report("");
        DialogScroll.ScrollToTop();
        // Enter must not accept an authorization when the panel first opens.
        if (Window.GetWindow(this)?.IsActive == true) ClosePopup.Focus();
    }
}
