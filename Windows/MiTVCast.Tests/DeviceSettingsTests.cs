using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiTVCast.Tests;

// Only unbound controls and synthetic data. No window, peer host or saved permissions.
internal static class DeviceSettingsTests
{
    internal static void Run(string folder, Action<bool, string> check)
    {
        var local = new DeviceSettings();
        var overlay = new DeviceSettings { Visibility = Visibility.Collapsed };
        var scene = new Grid { Children = { local, overlay } };
        var requests = new List<DeviceSettings.Option>();
        int confirmed = 0;

        void Preview(string filename)
        {
            var size = new Size(956, 612);
            scene.Measure(size);
            scene.Arrange(new Rect(size));
            scene.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(scene);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(folder, filename));
            png.Save(output);
        }

        static void Click(ButtonBase button)
        {
            // A real check box toggles its value immediately before raising the click event.
            if (button is CheckBox toggle) toggle.IsChecked = toggle.IsChecked != true;
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }

        local.Open(false, requests.Add);
        local.RenderLocal("书房电脑", @"D:\家庭影片", @"D:\电视节目", true, "尚未授权其他设备访问本机桌面。");
        Preview("device-settings.png");
        check(local.MachineName.Text == "书房电脑" && local.FolderInfo.Text.Contains("家庭影片") &&
              local.FolderInfo.Text.Contains("电视节目") && local.Lan.IsChecked == true &&
              local.Shade.Visibility == Visibility.Collapsed && requests.Count == 0,
              "Local settings show separate shares without changing access");
        Click(local.Lan);
        check(local.Lan.IsChecked == true && requests.SequenceEqual(new[] { DeviceSettings.Option.Link }),
              "LAN switch requests a change and keeps its prior state pending confirmation");
        local.RenderLocal("书房电脑", null, null, false, "尚未授权其他设备访问本机桌面。");
        check(local.Lan.IsChecked == false && !local.FolderInfo.Text.Contains("家庭影片") && requests.Count == 1,
              "Refreshing a disabled link does not send another toggle request");

        void Ask() => local.ShowPrompt("允许访问你的 Windows 桌面？", "示例网络", "请仅在信任的网络中开启。",
            ("允许此网络控制桌面", () => { confirmed++; local.Back(); }));
        Ask();
        check(!local.Page.IsEnabled && local.Shade.Visibility == Visibility.Visible &&
              local.Caution.Visibility == Visibility.Visible && !local.Accept.IsDefault && confirmed == 0,
              "Showing a warning does not grant access or make approval the default action");
        Click(local.Cancel);
        Ask();
        local.Back();
        check(local.Page.IsEnabled && local.Shade.Visibility == Visibility.Collapsed && confirmed == 0,
              "Cancel and Back both discard the pending confirmation");
        Ask();
        Click(local.Accept);
        check(confirmed == 1 && local.Shade.Visibility == Visibility.Collapsed,
              "Only explicit approval invokes the simulated permission callback");

        requests.Clear();
        local.RenderLocal("书房电脑", @"D:\家庭影片", null, true, "尚未授权其他设备访问本机桌面。");
        var peer = new PeerDevice("12345678ABCD", "随身 MacBook")
            { Platform = "Mac", Address = IPAddress.Parse("192.0.2.3"), RemoteAccess = PeerAccess.None };
        overlay.Open(true, requests.Add);
        overlay.RenderPeer(peer, true, PeerAccess.Update);
        Preview("device-permissions.png");
        check(overlay.Page.Visibility == Visibility.Collapsed && overlay.PopupTitle.Text == peer.Name &&
              overlay.Description.Text.Contains(peer.ShortId) && overlay.ControlGrant.IsChecked == true &&
              overlay.UpdateGrant.IsChecked == true && requests.Count == 0,
              "Peer details display local grants independently of advertised remote access");
        overlay.RenderPeer(peer, true, PeerAccess.Control);
        Click(overlay.UpdateGrant);
        check(overlay.UpdateGrant.IsChecked == false && requests.SequenceEqual(new[] { DeviceSettings.Option.Update }),
              "An update request does not grant itself permission");
        overlay.RenderPeer(peer, true, PeerAccess.None);
        Click(overlay.ControlGrant);
        check(overlay.ControlGrant.IsChecked == false && overlay.UpdateRow.Visibility == Visibility.Collapsed &&
              !overlay.UpdateGrant.IsEnabled && requests.Count == 2 && requests.Last() == DeviceSettings.Option.Control,
              "Control remains denied while consent is pending and updates require control");
        overlay.RenderPeer(peer, false, PeerAccess.Update);
        check(!overlay.ControlGrant.IsEnabled && !overlay.UpdateGrant.IsEnabled && !overlay.PeerAdvanced.IsEnabled &&
              overlay.Description.Text.Contains("已离线") && requests.Count == 2,
              "A departed peer cannot receive new grants or commands");
        Click(overlay.ClosePopup);
        check(overlay.Visibility == Visibility.Collapsed && local.Visibility == Visibility.Visible &&
              requests.Last() == DeviceSettings.Option.ClosePeer, "Closing peer details preserves the underlying page");
    }
}
