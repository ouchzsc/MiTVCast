using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast;

public partial class MainWindow
{
    private void ConfigureVodShare(string folder) =>
        Channels.Share = new VodShare(folder, () => _ = RefreshAsync());

    private void UpdateVodShare()
    {
        if (!lifetime.IsCancellationRequested)
            Channels.Share?.Update(devices, peers?.Enabled != false, searching);
    }
}

// Independent of local folder sharing, the selected playback destination and the
// lifetime of the online shelf. All mutations and Changed callbacks run on the UI thread.
internal sealed class VodShare : IDisposable
{
    private readonly string folder;
    private readonly string settings;
    private readonly Action refresh;
    private readonly OnlineSubscriptions subscriptions;
    private readonly Func<Uri, CancellationToken, Task<IReadOnlyList<OnlineEntry>>>? load;
    private CancellationTokenSource? session;
    private string? receiverID;
    private string address = "";
    private HashSet<string> grants = new();
    private bool initialized, disposed;

    internal bool Enabled => grants.Count > 0;
    internal bool Online { get; private set; }
    internal bool LanEnabled { get; private set; }
    internal bool Searching { get; private set; }
    internal string Status { get; private set; } = "";
    internal IReadOnlyList<Renderer> Targets { get; private set; } = Array.Empty<Renderer>();
    internal event Action? Changed;

    internal VodShare(string folder, Action refresh,
        Func<Uri, CancellationToken, Task<IReadOnlyList<OnlineEntry>>>? load = null)
    {
        this.folder = folder;
        this.refresh = refresh;
        this.load = load;
        settings = Path.Combine(folder, "vod-share.bin");
        subscriptions = new OnlineSubscriptions(folder, false);
        try { Restore(); }
        catch (Exception ex) when (OnlineSubscriptions.IsStorageError(ex))
        {
            Status = "无法读取电视选片设置，请重新选择。";
        }
    }

    internal static bool Eligible(OnlineSubscription source) =>
        source.Playlist == null && VodCatalog.IsApi(source.Url);

    internal void Refresh()
    {
        if (LanEnabled && !Searching && !disposed) refresh();
    }

    private static string Endpoint(Renderer tv) => $"{tv.IP}:{tv.Control.Port}";

    internal void Update(IEnumerable<Renderer> devices, bool lanEnabled, bool searching)
    {
        if (disposed) return;
        Targets = devices.Where(d => d.IsReceiver).ToArray();
        bool changed = !initialized || LanEnabled != lanEnabled;
        initialized = true;
        LanEnabled = lanEnabled;
        Searching = searching;
        var paired = receiverID == null ? null : Targets.FirstOrDefault(d =>
            string.Equals(d.ReceiverID, receiverID, StringComparison.OrdinalIgnoreCase));
        if (paired != null && address != Endpoint(paired))
        {
            address = Endpoint(paired);
            changed = true;
        }
        if (Enabled && (changed || session == null && lanEnabled)) ReloadSources();
        else Changed?.Invoke();
    }

    internal void Start(Renderer tv, IEnumerable<OnlineSubscription> sources)
    {
        if (disposed || Enabled) return;
        if (!LanEnabled) { SetStatus("请在本机设置中开启局域网互联。"); return; }
        if (!tv.IsReceiver || tv.ReceiverID != null && !TVMessage.IsID(tv.ReceiverID) ||
            !Targets.Any(d => d.Control == tv.Control && d.LocalIP.Equals(tv.LocalIP) &&
                string.Equals(d.ReceiverID, tv.ReceiverID, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus("电视已离线或更换，请重新搜索。");
            return;
        }
        var chosen = sources.Where(Eligible).Select(s => new VodSite(s).Source).ToArray();
        if (chosen.Length is < 1 or > 64) { SetStatus("请先选择支持的影视订阅。"); return; }
        address = Endpoint(tv);
        receiverID = tv.ReceiverID;
        grants = new HashSet<string>(chosen);
        ReloadSources();
    }

    // A changed or removed address loses its grant immediately. Newly added
    // subscriptions are never included by a saved "select all" preference.
    internal void ReloadSources()
    {
        if (!Enabled || disposed) return;
        Disconnect();
        VodSite[] sites;
        try
        {
            sites = subscriptions.Read().Where(Eligible).Select(s => new VodSite(s))
                .Where(site => grants.Contains(site.Source)).ToArray();
            if (sites.Length == 0)
            {
                Revoke("已共享的订阅已移除或更改，请重新选择。");
                return;
            }
            grants.IntersectWith(sites.Select(site => site.Source));
            if (receiverID != null) Remember();
        }
        catch (Exception ex) when (OnlineSubscriptions.IsStorageError(ex))
        {
            SetStatus("无法读取订阅或保存电视选片设置，共享已暂停。");
            return;
        }
        if (!LanEnabled) { SetStatus("局域网互联已关闭，共享已暂停。"); return; }
        session = new CancellationTokenSource();
        var token = session.Token;
        SetStatus("正在连接电视…");
        _ = ReconnectAsync(sites, token);
    }

    private void SetStatus(string value, bool online = false)
    {
        Online = online;
        Status = value;
        Changed?.Invoke();
    }

    private Renderer Target()
    {
        var tv = Targets.FirstOrDefault(d => Endpoint(d) == address) ?? ReceiverBrowser.Manual(address);
        return receiverID == null ? tv : tv.WithID(receiverID);
    }

    private async Task ReconnectAsync(VodSite[] sites, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var tv = Target();
                using var socket = new ReceiverSocket(false, catalog: true);
                // ReceiverSocket checks the pinned ID before any offer is sent.
                await socket.ConnectAsync(tv, token);
                token.ThrowIfCancellationRequested();
                if (!socket.SupportsVodCatalog || socket.ReceiverID == null)
                    throw new InvalidDataException();
                if (receiverID == null)
                {
                    receiverID = socket.ReceiverID;
                    try { Remember(); }
                    catch (Exception ex) when (OnlineSubscriptions.IsStorageError(ex))
                    {
                        Disconnect();
                        SetStatus("无法保存电视选片设置，共享已暂停。");
                        return;
                    }
                }
                string deviceId = FolderShare.InstallationId(folder);
                foreach (var site in sites)
                {
                    token.ThrowIfCancellationRequested();
                    await socket.SendAsync(new { op = "vodOffer", deviceId, source = site.Source, name = site.Name }, token);
                }
                token.ThrowIfCancellationRequested();
                SetStatus($"已向 {tv.IP} 共享 {sites.Length} 个影视订阅", true);
                await ServeAsync(socket, new VodCatalog(sites, load), token);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                SetStatus(ex is InvalidDataException ? "请将电视端 MiTVCast 升级到 1.22 或更高版本。" :
                    "等待电视打开 MiTVCast，请确认设备和网络。");
            }
            try { await Task.Delay(3000, token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static async Task ServeAsync(ReceiverSocket socket, VodCatalog catalog, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var message = await socket.ReadAsync(token).ConfigureAwait(false);
            if (message.Operation is "state" or "heartbeat") continue;
            if (message.Operation != "vodBrowse" || message.Text("requestId") is not string request ||
                !TVMessage.IsID(request) || message.Text("source") is not string source ||
                message.Text("id") is not string id) throw new IOException();
            var chunks = await catalog.PageAsync(source, id, request, token).ConfigureAwait(false);
            foreach (var chunk in chunks)
            {
                token.ThrowIfCancellationRequested();
                await socket.SendEncodedAsync(chunk, token).ConfigureAwait(false);
            }
        }
    }

    // Never store URLs, credentials or an unpaired manual IP. OnlineSubscriptions
    // enforces one entry per URL, so its exact SHA-256 also identifies the grant.
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("MiTVCast/1/vod-share.bin");

    private void Guard()
    {
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
            File.Exists(settings) && (File.GetAttributes(settings) & FileAttributes.ReparsePoint) != 0)
            throw new IOException();
    }

    private void Restore()
    {
        if (!File.Exists(settings)) return;
        Guard();
        if (new FileInfo(settings).Length > 16384) throw new IOException();
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(settings), Entropy, DataProtectionScope.CurrentUser);
        var values = Encoding.ASCII.GetString(bytes).Split('\n');
        if (values.Length is < 3 or > 66 || !TVMessage.IsID(values[0]) ||
            values.Skip(2).Any(hash => hash.Length != 64 || !hash.All(Uri.IsHexDigit)))
            throw new IOException();
        receiverID = values[0];
        address = values[1];
        grants = new HashSet<string>(values.Skip(2));
    }

    private void Remember()
    {
        Guard();
        var bytes = Encoding.ASCII.GetBytes(receiverID + "\n" + address + "\n" + string.Join("\n", grants));
        string stage = settings + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var data = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
                stream.Write(data, 0, data.Length);
            }
            if (File.Exists(settings)) File.Replace(stage, settings, null);
            else File.Move(stage, settings);
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    internal void Stop() => Revoke("");

    private void Revoke(string status)
    {
        Disconnect();
        receiverID = null;
        grants.Clear();
        address = "";
        try
        {
            if (File.Exists(settings)) { Guard(); File.Delete(settings); }
        }
        catch (Exception ex) when (OnlineSubscriptions.IsStorageError(ex))
        {
            status = "本次共享已停止，但未能删除自动重连设置。请检查文件权限。";
        }
        SetStatus(status);
    }

    private void Disconnect()
    {
        session?.Cancel();
        session?.Dispose();
        session = null;
        Online = false;
    }

    public void Dispose()
    {
        disposed = true;
        Disconnect();
    }
}
