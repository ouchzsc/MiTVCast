using System.IO;
using System.Web.Script.Serialization;

namespace MiTVCast;

// The directory connection belongs to the chosen TV even when the cast menu changes.
internal sealed class FolderShare : IDisposable
{
    private readonly string settings;
    private readonly Func<LibraryVideo, Renderer, CancellationToken, Task> play;
    private Renderer[] available = Array.Empty<Renderer>();
    private CancellationTokenSource? session;
    private VideoLibrary? library;
    private string? deviceID;
    public string? Root => library?.Root;
    public string Address { get; private set; } = "";
    public string Status { get; private set; } = "";
    public bool Online { get; private set; }
    public Renderer? ConnectedReceiver { get; private set; }
    public event Action? Changed;

    private static string Endpoint(Renderer tv) => $"{tv.IP}:{tv.Control.Port}";

    public FolderShare(string settings, Func<LibraryVideo, Renderer, CancellationToken, Task> play)
    {
        this.settings = settings;
        this.play = play;
    }

    public void Update(IEnumerable<Renderer> devices) => available = devices.Where(d => d.IsReceiver).ToArray();

    public void Start(string root, Renderer target)
    {
        if (!target.IsReceiver) throw new IOException("请先选择 MiTVCast 电视端。");
        var folder = new VideoLibrary(root);
        Stop();
        Address = Endpoint(target);
        deviceID = target.ReceiverID;
        Connect(folder);
    }

    public void Restore()
    {
        if (Root != null || !File.Exists(settings)) return;
        try
        {
            var saved = new TVMessage(File.ReadAllText(settings));
            var folder = new VideoLibrary(saved.Text("root") ?? "");
            string? id = saved.Text("receiverID");
            if (!TVMessage.IsID(id) || folder.RootIdentity != saved.Text("identity"))
                throw new IOException();
            Address = saved.Text("address") ?? throw new IOException();
            deviceID = id;
            Connect(folder);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            Stop();
            throw new IOException("上次共享的目录已更改或不可用，请重新选择。", ex);
        }
    }

    private void Remember(VideoLibrary folder, string id, string address)
    {
        if (deviceID == id && address == Address && File.Exists(settings)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        string temp = settings + ".tmp";
        File.WriteAllText(temp, new JavaScriptSerializer().Serialize(new
        {
            root = folder.Root, identity = folder.RootIdentity, receiverID = id, address
        }));
        if (File.Exists(settings)) File.Replace(temp, settings, null);
        else File.Move(temp, settings);
        deviceID = id;
        Address = address;
    }

    private Renderer Target()
    {
        // Prefer the same installation even after a DHCP address change.
        var found = deviceID == null ? null : available.FirstOrDefault(r =>
            string.Equals(r.ReceiverID, deviceID, StringComparison.OrdinalIgnoreCase));
        var tv = found ?? available.FirstOrDefault(r => Endpoint(r) == Address)
            ?? ReceiverBrowser.Manual(Address);
        return deviceID == null ? tv : tv.WithID(deviceID);
    }

    private void Connect(VideoLibrary folder)
    {
        library = folder;
        session = new CancellationTokenSource();
        SetStatus("正在连接电视…");
        _ = ReconnectAsync(folder, session.Token);
    }

    private void SetStatus(string text, bool online = false)
    {
        Online = online;
        Status = text;
        Changed?.Invoke();
    }

    private async Task ReconnectAsync(VideoLibrary folder, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var target = Target();
                using var socket = new ReceiverSocket(true);
                await socket.ConnectAsync(target, token);
                token.ThrowIfCancellationRequested();
                // Verify identity before disclosing even the folder's display name.
                string id = socket.ReceiverID!;
                Remember(folder, id, Endpoint(target));
                var name = TVMessage.Clean(Path.GetFileName(folder.Root), "电脑视频");
                await socket.SendAsync(new { op = "library", name }, token);
                token.ThrowIfCancellationRequested();
                ConnectedReceiver = target.WithID(id);
                SetStatus("等待电视浏览目录");
                await ServeAsync(socket, folder, ConnectedReceiver, token);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                ConnectedReceiver = null;
                SetStatus(ex is IOException && ex.InnerException == null ? ex.Message : "等待电视打开 MiTVCast");
            }
            try { await Task.Delay(3000, token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ServeAsync(ReceiverSocket socket, VideoLibrary folder, Renderer tv, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var request = await socket.ReadAsync(token);
            token.ThrowIfCancellationRequested();
            if (request.Operation is "state" or "heartbeat") continue;
            string? id = request.Text("id");
            object reply;
            try
            {
                if (request.Operation == "browse" && id != null && (id == "" || TVMessage.IsID(id)) &&
                    request.Number("offset") is int offset)
                {
                    var page = await Task.Run(() => folder.Page(id, offset, token), token);
                    token.ThrowIfCancellationRequested();
                    if (!Online) SetStatus("电视已连接", true);
                    reply = new
                    {
                        op = "page", id = page.Id, offset = page.Offset, total = page.Total,
                        items = page.Items.Select(i => new
                        {
                            id = i.Id, name = TVMessage.Clean(i.Name, "未命名"), folder = i.Folder, size = i.Size
                        }).ToArray()
                    };
                }
                else if (request.Operation == "select" && id != null && TVMessage.IsID(id))
                {
                    var video = await Task.Run(() => folder.Video(id), token);
                    token.ThrowIfCancellationRequested();
                    await play(video, tv, token);
                    continue;
                }
                else reply = new { op = "libraryError", error = "无效的项目编号或页码。" };
            }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                // System exceptions may contain paths. Send only locally defined error strings.
                string error = ex is PlaybackBusyException ? "电脑正在投屏，请先停止当前播放。" :
                    "无法打开此项目，请刷新目录或在电脑上检查视频。";
                reply = new { op = "libraryError", error };
            }
            await socket.SendAsync(reply, token);
        }
    }

    public void Stop()
    {
        Dispose();
        library = null;
        deviceID = null;
        ConnectedReceiver = null;
        Address = "";
        SetStatus("");
        if (File.Exists(settings)) File.Delete(settings);
    }

    // Exiting disconnects but keeps the verified destination for the next launch.
    public void Dispose()
    {
        session?.Cancel();
        session?.Dispose();
        session = null;
    }
}

internal sealed class PlaybackBusyException : InvalidOperationException { }
