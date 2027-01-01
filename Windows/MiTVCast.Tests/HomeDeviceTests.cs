using System.Net;

namespace MiTVCast.Tests;

internal static class HomeDeviceTests
{
    internal static void Run(Action<bool, string> check)
    {
        const string art = "pack://application:,,,/MiTVCast;component/DeviceArt/";
        HomeDevice Local(string name) => HomeDevice.Build(Array.Empty<PeerDevice>(), name).Single();
        var local = Local("Study");
        check(local.Kind == HomeDeviceKind.Local && local.Id == "" && local.Key == "local" &&
            local.Name == "Study" && local.DisplayName == local.Name && local.Caption == "Windows · 本机" &&
            local.Art == art + "win.png", "empty discovery shows only the actual local computer");

        var offline = new PeerDevice("offline", "Sleeping") { Platform = "Mac" };
        var mac = new PeerDevice("a", "Desk") { Platform = "Mac", Address = IPAddress.Parse("192.168.1.2") };
        var win = new PeerDevice("b", "Desk") { Platform = "Windows", Address = IPAddress.Parse("192.168.1.3") };
        var peers = new[] { win, offline, mac };
        Renderer TV(string name, string model, int host, bool receiver = false) =>
            new(name, "", model, IPAddress.Loopback, new Uri($"http://192.168.1.{host}/{model}"),
                receiver ? "MiTVCast/1" : "urn:schemas-upnp-org:service:AVTransport:1");
        var devices = new[] { TV("MiTVCast TV", "Receiver", 4, true), TV("Living room", "Other", 5),
            TV("Living room", "hyperDLNA", 4), TV("播放器", "QQLiveTV", 4) };
        var rows = HomeDevice.Build(peers, "Study");
        check(rows.Select(d => d.Key).SequenceEqual(new[] { "peer:a", "peer:b", "local" }),
            "only online peers precede the local computer, even with duplicate names");
        check(rows[0].Kind == HomeDeviceKind.Peer && rows[0].Id == mac.Id && rows[0].Caption == "macOS" &&
            rows[0].Art == art + "mac.png" && rows[1].Id == win.Id && rows[1].Caption == "Windows" &&
            rows[1].Art == art + "win.png", "peer identity and platform determine the card and artwork");
        var outputs = HomeDevice.Outputs(devices);
        check(outputs.Select(d => d.Key).SequenceEqual(new[] { "tv:192.168.1.4", "tv:192.168.1.5" }),
            "the output picker keeps one TV per address");
        check(outputs[0].Kind == HomeDeviceKind.TV && outputs[0].Id == "192.168.1.4" && outputs[0].Name == "Living room" &&
            outputs[0].Art == art + "tv.png" && outputs[0].Caption == "Android TV" && outputs[1].Caption == "DLNA",
            "TV name prefers rank zero and receiver capability is recognized across services");
        var reversed = HomeDevice.Build(peers.Reverse(), "Study").Concat(HomeDevice.Outputs(devices.Reverse()));
        check(rows.Concat(outputs).Select(d => (d.Key, d.Name, d.Caption)).SequenceEqual(reversed.Select(d => (d.Key, d.Name, d.Caption))),
            "discovery order does not affect computer cards or TV outputs");
        mac.Name = "Updated";
        win.Address = null;
        var refresh = HomeDevice.Build(peers, "Renamed");
        check(refresh.Length == 2 && refresh[0].Key == rows[0].Key && refresh[0].Name == mac.Name &&
            rows[0].Name == "Desk" && refresh[1].Key == local.Key, "refresh retains stable keys and removes disconnected devices");

        string full = "客厅" + new string('界', 50) + "-42";
        var longName = Local(full);
        check(longName.Name == full && longName.DisplayName.StartsWith("客厅", StringComparison.Ordinal) &&
            longName.DisplayName.EndsWith("-42", StringComparison.Ordinal) &&
            longName.DisplayName.Count(c => c == '…') == 1 && longName.DisplayName.Length < full.Length,
            "long display names preserve both ends and the unabridged device name");
        foreach (string element in new[] { "e\u0301", "🎞️", "👩🏽‍💻", "🇨🇳" })
        {
            var parts = Local(string.Concat(Enumerable.Repeat(element, 60))).DisplayName.Split('…');
            check(parts.Length == 2 && parts.All(part => part.Length > 0 && part.Replace(element, "").Length == 0),
                "middle truncation preserves complete text elements: " + element);
        }
    }
}
