using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace MiTVCast;

internal enum HomeDeviceKind { Peer, TV, Local, Live, Vod }

internal sealed class HomeDevice
{
    private static readonly Typeface CardFont = new(new FontFamily("Segoe UI, Microsoft YaHei UI"),
        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public string Key { get; }
    public string Name { get; }
    public string DisplayName { get; }
    public string Caption { get; private set; }
    public string Art { get; }
    public HomeDeviceKind Kind { get; }
    public string Id { get; }

    private HomeDevice(HomeDeviceKind kind, string id, string name, string caption, string art)
    {
        Kind = kind;
        Id = id;
        Key = kind switch
        {
            HomeDeviceKind.Peer => "peer:" + id, HomeDeviceKind.TV => "tv:" + id,
            HomeDeviceKind.Local => "local", _ => id
        };
        Name = name;
        DisplayName = FitName(name);
        Caption = caption;
        Art = "pack://application:,,,/MiTVCast;component/DeviceArt/" + art;
    }

    // Only the home screen gets these entries. They are never a device, TV source or peer.
    internal static readonly HomeDevice Live = new(HomeDeviceKind.Live, "live", "电视直播", "CCTV · NBA", "live.png");
    internal static readonly HomeDevice Vod = new(HomeDeviceKind.Vod, "vod", "在线影视", "电影 · 剧集", "vod.png");

    internal static HomeDevice[] Build(IEnumerable<PeerDevice> peers, string localName)
    {
        var cards = new List<HomeDevice>();
        foreach (var peer in peers.Where(p => p.Online)
                     .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal))
        {
            bool mac = peer.Platform is "Mac" or "macOS";
            cards.Add(new HomeDevice(HomeDeviceKind.Peer, peer.Id, peer.Name,
                mac ? "macOS" : "Windows", mac ? "mac.png" : "win.png"));
        }

        cards.Add(new HomeDevice(HomeDeviceKind.Local, "", localName, "Windows · 本机", "win.png"));
        return DistinguishNames(cards);
    }

    // TVs are destinations in the playback picker, never sources on the home screen.
    internal static HomeDevice[] Outputs(IEnumerable<Renderer> devices)
    {
        // Match the TV picker: prefer the native renderer's name, but show the
        // receiver capability even if it was advertised by a different service.
        var screens = devices.GroupBy(d => d.IP, StringComparer.Ordinal).Select(group =>
        {
            var tv = group.OrderByDescending(d => d.Rank == 0).ThenBy(d => d.Rank)
                .ThenBy(d => d.Name, StringComparer.Ordinal).First();
            return new HomeDevice(HomeDeviceKind.TV, tv.IP, tv.Name,
                group.Any(d => d.IsReceiver) ? "Android TV" : "DLNA", "tv.png");
        });
        return DistinguishNames(screens.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Id, StringComparer.Ordinal));
    }

    private static HomeDevice[] DistinguishNames(IEnumerable<HomeDevice> devices)
    {
        var cards = devices.ToArray();
        // Distinguish identical labels, including different names with the same middle truncation.
        foreach (var group in cards.GroupBy(d => (d.DisplayName, d.Caption)).Where(g => g.Count() > 1))
            foreach (var card in group)
                card.Caption += " · " + (card.Kind == HomeDeviceKind.TV ? card.Id :
                    card.Id.Substring(0, Math.Min(8, card.Id.Length)).ToUpperInvariant());
        return cards;
    }

    private static string FitName(string name)
    {
        // Never pass an entire, arbitrarily long DLNA name to the formatter.
        bool Fits(string text) => text.Length <= 256 && new FormattedText(text, CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, CardFont, 19, Brushes.Black, 1.0).WidthIncludingTrailingWhitespace <= 235;
        name = name.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ')
            .Replace('\u2028', ' ').Replace('\u2029', ' ').Trim();
        if (Fits(name)) return name;

        // .NET Framework groups surrogate pairs and combining marks, but splits
        // joined emoji, skin tones, subdivision tags and regional flag pairs.
        var starts = new List<int>();
        int flags = 0;
        foreach (int i in StringInfo.ParseCombiningCharacters(name))
        {
            int c = char.IsSurrogatePair(name, i) ? char.ConvertToUtf32(name, i) : name[i];
            bool flag = c is >= 0x1f1e6 and <= 0x1f1ff;
            bool joined = c is 0x200d or 0xfe0f or >= 0x1f3fb and <= 0x1f3ff or >= 0xe0020 and <= 0xe007f ||
                (flag && flags % 2 == 1) || (i > 0 && name[i - 1] == '\u200d');
            if (!joined || i == 0) starts.Add(i);
            flags = flag ? flags + 1 : 0;
        }

        string best = "…";
        int low = 2, high = Math.Min(starts.Count - 1, 256);
        while (low <= high)
        {
            int keep = (low + high) / 2;
            string candidate = name.Substring(0, starts[(keep + 1) / 2]).TrimEnd() + "…" +
                name.Substring(starts[starts.Count - keep / 2]).TrimStart();
            if (Fits(candidate)) { best = candidate; low = keep + 1; }
            else high = keep - 1;
        }
        return best;
    }
}
