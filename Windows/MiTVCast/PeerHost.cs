using System.IO;
using System.Net;
using System.Text;
using System.Windows.Threading;

namespace MiTVCast;

internal enum PeerAccess { None, Control, Update }

internal sealed class PeerDevice
{
    public string Id { get; }
    public string ShortId => Id.Substring(0, 8).ToUpperInvariant();
    public string Name { get; set; }
    public string Platform { get; set; } = "";
    public IPAddress? Address { get; set; }
    public long LastSeen { get; set; }
    // The other computer advertises what we may request of it. Never use this for incoming commands.
    public PeerAccess RemoteAccess { get; set; }
    public bool Online => Address != null;
    public string Detail => $"{Platform}  ·  {ShortId}  ·  " + (!Online ? "离线" : RemoteAccess switch
    {
        PeerAccess.Update => "可更新",
        PeerAccess.Control => "可控制",
        _ => "在线"
    });
    public PeerDevice(string id, string name) { Id = id; Name = name; }
}

// The WPF dispatcher serializes discovery, local permissions and commands. All datagrams,
// including discovery, are signed; IDs are bound to public keys, never names or addresses.
internal sealed class PeerHost : IDisposable
{
    private readonly string file;
    private readonly Func<string, string, Task<string>> control;
    private readonly Action<string, IPAddress, LanRelease>? acceptLanUpdate;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<string, PeerDevice> devices = new();
    private readonly PeerHistory history = new();
    private readonly Dictionary<string, Pending> pending = new();
    private readonly IPeerLink link;
    private PeerSettings settings = new();
    private PeerIdentity? identity;
    private readonly HashSet<string> replies = new();
    private readonly HashSet<IPAddress> desktopProbes = new();
    private string? search;
    private long searchTime;
    private int generation;
    public event Action? Changed;
    public Func<string, IPAddress, string, Task<string>>? LibraryHandler { get; set; }
    public string? Failure { get; private set; }
    public bool Enabled => settings.Enabled && identity != null;
    public string Name { get; }
    public string ShortId => identity?.ShortId ?? "不可用";
    public IEnumerable<PeerDevice> Devices => devices.Values.OrderByDescending(d => d.Online)
        .ThenBy(d => d.Name).ThenBy(d => d.Id, StringComparer.Ordinal);

    private sealed class Pending
    {
        internal readonly string Id;
        internal readonly IPAddress Address;
        internal readonly bool Library;
        internal readonly TaskCompletionSource<PeerPacket> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Pending(string id, IPAddress address, bool library) { Id = id; Address = address; Library = library; }
    }

    public PeerHost(string file, Func<string, string, Task<string>> control, IPeerLink? transport = null,
        Action<string, IPAddress, LanRelease>? acceptLanUpdate = null, string? deviceName = null)
    {
        Name = deviceName ?? LocalDeviceName.Current;
        link = transport ?? new PeerLan();
        link.Received += Receive;
        this.file = file;
        this.control = control;
        this.acceptLanUpdate = acceptLanUpdate;
        timer.Tick += (_, _) => Discover();
    }

    // The helper and the first start of an upgrade must see the very same
    // local identity and permissions. Discovery starts only after this check.
    public void Restore(string? expectedProfile = null)
    {
        settings = PeerSettings.Read(file, requireExisting: expectedProfile != null);
        if (expectedProfile != null) UpgradeProfile.Verify(expectedProfile, ProfileToken());
        if (settings.Identity == "")
        {
            using var fresh = PeerIdentity.Generate();
            settings.Identity = fresh.Export();
            settings.Save(file);
        }
        identity = PeerIdentity.Import(settings.Identity);
        foreach (var limit in settings.Limits)
            devices[limit.Key] = new PeerDevice(limit.Key, limit.Value.Name) { Platform = limit.Value.Platform };
        if (Enabled) { timer.Start(); Discover(); }
    }

    internal string ProfileToken() => UpgradeProfile.Token(settings, DesktopNetwork.ReadSavedId());

    public void Enable(bool enabled)
    {
        if (identity == null) throw new IOException("无法读取电脑身份，请检查个人设置目录。");
        if (Enabled == enabled) return;
        settings.Enabled = enabled;
        try { settings.Save(file); }
        catch { settings.Enabled = !enabled; throw; }
        if (enabled) { timer.Start(); Discover(); }
        else { Shutdown(); Changed?.Invoke(); }
    }

    public PeerAccess Granted(string id) => settings.Limits.TryGetValue(id, out var limit) ?
        (limit.AllowControl ? PeerAccess.Control : PeerAccess.None) : PeerAccess.Update;

    // Default permissions are scoped to a live discovery challenge. A valid signature on
    // an unsolicited command, or a recent discovery from a different address, is insufficient.
    private bool Active(string id, IPAddress? ip = null) => Enabled && devices.TryGetValue(id, out var d) &&
        d.Address != null && (ip == null || d.Address.Equals(ip)) && PeerPacket.Now - d.LastSeen is >= 0 and <= 15;

    internal bool CanShareWith(string id, IPAddress address) =>
        Active(id, address) && devices[id].Platform == "Mac" && Granted(id) != PeerAccess.None;

    public bool AllowsLibrary(string id, IPAddress address) =>
        link.Ready && Active(id, address) && Granted(id) != PeerAccess.None;

    public bool AllowsUpdate(string id) => Active(id) && Granted(id) == PeerAccess.Update;

    internal bool AllowsLanUpdate(string id, IPAddress address) =>
        link.Ready && Active(id, address) && devices[id].Platform == "Mac" && Granted(id) == PeerAccess.Update;

    public void Grant(PeerDevice device, PeerAccess access)
    {
        var id = device.Id;
        if (!devices.TryGetValue(id, out var same) || same != device)
            throw new IOException("电脑列表已变化，请重新选择。");
        var previous = Granted(id);
        if (access == previous) return;
        if (previous == PeerAccess.Update && settings.Limits.Count >= 64)
            throw new IOException("已为 64 台电脑设置限制。如不再信任此网络，请先关闭局域网发现。");
        var updated = new Dictionary<string, PeerLimit>(settings.Limits);
        if (access == PeerAccess.Update) updated.Remove(id);
        else updated[id] = new PeerLimit { Name = device.Name, Platform = device.Platform, AllowControl = access == PeerAccess.Control };
        var original = settings.Limits;
        settings.Limits = updated;
        try { settings.Save(file); }
        catch { settings.Limits = original; throw; }
        history.ForgetReplies(id);
        if (!device.Online && access == PeerAccess.Update) devices.Remove(id);
        Changed?.Invoke();
    }

    public void Discover()
    {
        if (!Enabled) return;
        long now = PeerPacket.Now;
        foreach (var d in devices.Values.Where(d => now - d.LastSeen > 15 || d.LastSeen > now + 120).ToArray())
        {
            if (!settings.Limits.ContainsKey(d.Id)) devices.Remove(d.Id);
            d.Address = null;
            d.RemoteAccess = PeerAccess.None;
        }
        try
        {
            replies.Clear();
            desktopProbes.Clear();
            searchTime = now;
            search = PeerPacket.RandomHex();
            var probe = PeerPacket.Create(identity!, "*", search, "find", Name, "", now);
            link.Discover(probe);
            // Some access points filter broadcasts in only one direction.
            // Renew a recently seen Mac's challenge while the route is live.
            foreach (var ip in devices.Values.Where(d => d.Platform == "Mac" && Active(d.Id))
                         .Select(d => d.Address!).Distinct().Take(16).ToArray())
                link.Send(ip, probe);
            Failure = null;
        }
        catch (Exception e) { Failure = "互控连接未就绪，正在重试。" + e.Message; }
        Changed?.Invoke();
    }

    private void Receive(byte[] data, IPAddress sender)
    {
        if (!Enabled) return;
        var packet = PeerPacket.Parse(data, identity!.Id, PeerPacket.Now);
        if (packet != null) _ = HandleAsync(generation, packet, sender);
    }

    private void Seen(PeerPacket packet, IPAddress ip)
    {
        if (!devices.TryGetValue(packet.From, out var device))
        {
            if (devices.Count >= 128) return;
            devices[packet.From] = device = new PeerDevice(packet.From, packet.Name);
        }
        var platform = packet.Value.Split(',')[0];
        var access = (PeerAccess)(packet.Value[packet.Value.Length - 1] - '0');
        bool changed = device.RemoteAccess != access || !ip.Equals(device.Address) ||
            device.Name != packet.Name || device.Platform != platform;
        device.Name = packet.Name;
        device.Platform = platform;
        device.Address = ip;
        device.LastSeen = PeerPacket.Now;
        device.RemoteAccess = access;
        if (changed) Changed?.Invoke();
    }

    private async Task HandleAsync(int sourceGeneration, PeerPacket p, IPAddress ip)
    {
        if (p.Op == "find")
        {
            var offer = "Windows," + (int)Granted(p.From);
            link.Send(ip, PeerPacket.Create(identity!, p.From, p.Nonce, "here", Name, offer, PeerPacket.Now));
            return;
        }
        if (p.Op == "here")
        {
            if (p.Nonce == search && PeerPacket.Now - searchTime is >= 0 and <= 10 &&
                replies.Count < 256 && replies.Add(p.From)) Seen(p, ip);
            return;
        }
        if (p.Op is "ok" or "err")
        {
            if (pending.TryGetValue(p.Nonce, out var sent) && sent.Id == p.From && sent.Address.Equals(ip))
                sent.Result.TrySetResult(p);
            return;
        }
        if (!Active(p.From, ip))
        {
            // Never run a command on first contact. Ask the Mac to answer
            // our discovery challenge and wait for a signed request retry.
            if ((p.Op is "desk1" or "lib1") && search != null && PeerPacket.Now - searchTime is >= 0 and <= 4 &&
                desktopProbes.Count < 12 && desktopProbes.Add(ip))
                link.Send(ip, PeerPacket.Create(identity!, "*", search, "find", Name, "", PeerPacket.Now));
            return;
        }
        if (p.Op == "desk1" && devices[p.From].Platform != "Mac") return;
        var access = Granted(p.From);
        if (access == PeerAccess.None || (p.Op is "update" or "lanup1") && access != PeerAccess.Update)
        {
            string denied = access == PeerAccess.None ? "对方已关闭本机的控制权限。" : "对方已关闭本机的更新权限。";
            link.Send(ip, PeerPacket.Create(identity!, p.From, p.Nonce, "err", Name, denied, PeerPacket.Now));
            return;
        }
        long now = PeerPacket.Now;
        if (!history.Reserve(p, now, out var prior))
        {
            if (prior != null) link.Send(ip, prior);
            return;
        }
        foreach (var old in settings.Nonces.Where(r => r.Value < now).Select(r => r.Key).ToArray()) settings.Nonces.Remove(old);
        string index = p.From + p.Nonce;
        if (settings.Nonces.ContainsKey(index)) return;
        string op = "ok", text;
        try
        {
            // Persist mutating nonces before execution, including across update restarts.
            if (p.Op is not ("status" or "check") && !p.TransientLibraryRequest)
            {
                try
                {
                    if (settings.Nonces.Count >= 512) throw new IOException();
                    settings.Nonces[index] = now + 250;
                    settings.Save(file);
                }
                catch { throw new IOException("无法保存互控设置。"); }
            }
            if (p.Op == "lanup1")
            {
                // PeerLan checks the source IPv4, subnet and fixed MC2 source port.
                // Bind the offer to that same live, signed discovery identity.
                if (acceptLanUpdate == null || !AllowsLanUpdate(p.From, ip) ||
                    LanRelease.Parse(p.Value) is not { } release)
                    throw new IOException("请从已发现且有更新权限的 Mac 发起局域网更新。");
                acceptLanUpdate(p.From, ip, release);
                text = "LAN1";
            }
            else if (p.Op == "lib1")
            {
                if (!AllowsLibrary(p.From, ip) || LibraryHandler == null)
                    throw new IOException("对方尚未共享视频。");
                text = await LibraryHandler(p.From, ip, p.Value);
                if (Encoding.UTF8.GetByteCount(text) > 480 || !PeerPacket.SafeText(text) || text.Trim() != text)
                    throw new IOException("共享视频响应无效。");
            }
            else text = await control(p.From, p.Op);
        }
        catch (IOException ex) { op = "err"; text = ex.Message; }
        catch { op = "err"; text = "操作失败，请在对方电脑上查看。"; }
        if (generation != sourceGeneration || Granted(p.From) == PeerAccess.None) return;
        if (p.Op == "lib1" && !AllowsLibrary(p.From, ip)) return;
        if (Encoding.UTF8.GetByteCount(text) > 480 || !PeerPacket.SafeText(text)) text = op == "ok" ? "请求已处理" : "操作失败，请在对方电脑上查看。";
        var reply = PeerPacket.Create(identity!, p.From, p.Nonce, op, Name, text, PeerPacket.Now);
        history.Complete(p, reply);
        link.Send(ip, reply);
    }

    public Task<string> RequestAsync(PeerDevice device, string op) => RequestCoreAsync(device, op, "");

    public Task<string> LibraryRequestAsync(PeerDevice peer, string value, CancellationToken token = default) =>
        RequestCoreAsync(peer, "lib1", value, token);

    private async Task<string> RequestCoreAsync(PeerDevice device, string op, string value,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Active(device.Id) || !link.Ready || device.Address == null || !devices.TryGetValue(device.Id, out var same) || same != device)
            throw new IOException("电脑已离线。");
        if (device.RemoteAccess == PeerAccess.None) throw new IOException("对方已关闭本机的控制权限。");
        if (op == "update" && device.RemoteAccess != PeerAccess.Update) throw new IOException("对方已关闭本机的更新权限。");
        bool library = op == "lib1";
        if (library)
        {
            if (!PeerPacket.ValidLibraryRequest(value)) throw new IOException("共享视频请求无效。");
            if (pending.Values.Count(r => r.Library) >= 32) throw new IOException("共享视频请求过多，请稍后再试。");
        }
        else if (pending.Values.Any(r => !r.Library && r.Id == device.Id)) throw new IOException("正在等待对方回应。");
        var nonce = PeerPacket.RandomHex();
        var packet = PeerPacket.Create(identity!, device.Id, nonce, op, Name, value, PeerPacket.Now);
        string name = device.Name, platform = device.Platform;
        var request = pending[nonce] = new Pending(device.Id, device.Address, library);
        void CheckLibraryTarget()
        {
            if (library && (!link.Ready || !Active(device.Id, request.Address) || devices[device.Id] != device ||
                device.Name != name || device.Platform != platform || device.RemoteAccess == PeerAccess.None))
                throw new IOException("电脑地址或权限已变化，请重新选择。");
        }
        try
        {
            int attempts = op switch
            {
                "check" => 23, "play" => 15,
                "lib1" when value.StartsWith("cast,", StringComparison.Ordinal) => 15,
                _ => 7
            };
            for (int i = 0; i < attempts; i++)
            {
                token.ThrowIfCancellationRequested();
                CheckLibraryTarget();
                if (i < 5 || library && (i % 3 == 0 || i == attempts - 1)) link.Send(request.Address, packet);
                var completed = await Task.WhenAny(request.Result.Task, Task.Delay(i < 2 ? 600 : 1800, token));
                token.ThrowIfCancellationRequested();
                if (completed != request.Result.Task) continue;
                var reply = await request.Result.Task;
                if (!Enabled || !devices.TryGetValue(device.Id, out same) || same != device) throw new IOException("设备已移除。");
                CheckLibraryTarget();
                if (library && reply.Name != name) throw new IOException("电脑名称已变化，请重新选择。");
                if (reply.Op == "err") throw new IOException(reply.Value);
                return reply.Value;
            }
            throw new IOException(library ? "未收到共享视频回复，请确认对方在线且已更新 MiTVCast。" :
                "未收到回复，请确认双方在线、已授权且两端时间正确。");
        }
        finally { pending.Remove(nonce); }
    }

    private void Shutdown()
    {
        timer.Stop();
        generation++;
        link.Stop();
        search = null;
        foreach (var item in pending.Values) item.Result.TrySetCanceled();
        foreach (var d in devices.Values.ToArray())
        {
            d.Address = null;
            d.RemoteAccess = PeerAccess.None;
            if (!settings.Limits.ContainsKey(d.Id)) devices.Remove(d.Id);
        }
    }

    public void Dispose()
    {
        link.Received -= Receive;
        Shutdown();
        identity?.Dispose();
        identity = null;
    }
}
