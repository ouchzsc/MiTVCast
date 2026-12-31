using System.IO;
using System.Net;
using System.Text;

namespace MiTVCast.Tests;

internal static class ReceiverBrowserTests
{
    private const string Id = "417f9a9f-6837-4077-a0ec-449e78341ce7";
    private const string Name = "MiTVCast TV · 客厅";

    public static void Run(Action<bool, string> check)
    {
        var local = IPAddress.Parse("192.168.1.3");
        var peer = IPAddress.Parse("192.168.1.20");
        var mask = IPAddress.Parse("255.255.255.0");
        var lan = new[] { (local, mask) };
        var manual = ReceiverBrowser.Manual(" 192.168.1.20 ", lan);
        check(manual.IsReceiver && manual.Control.AbsoluteUri == "ws://192.168.1.20:18765/player" &&
            manual.LocalIP.Equals(local) && ReceiverBrowser.Manual("192.168.1.20:22222", lan).Control.Port == 22222,
            "manual receiver address, source interface and custom port");
        bool Invalid(string input)
        {
            try { ReceiverBrowser.Manual(input, lan); return false; }
            catch (IOException) { return true; }
        }
        check(new[] { "localhost", "127.0.0.1", "192.168.1.3", "192.168.1.0", "192.168.1.255", "192.168.2.20",
            "192.168.1.20:0", "192.168.1.20:65536", "192.168.1.20:-1", "192.168.1.20:80/other",
            "192.168.1.20\0x", "::1", "192.168.1.020", "192.168.1.20:80:90" }.All(Invalid),
            "reject non-host, off-subnet, malformed and out-of-range receiver addresses");
        bool Allowed(string prefix) => ReceiverBrowser.IsLanHost(
            IPAddress.Parse(prefix + ".1"), IPAddress.Parse(prefix + ".2"), mask);
        check(Allowed("10.0.0") && Allowed("172.16.0") && Allowed("172.31.0") &&
            !Allowed("172.32.0") && !Allowed("192.169.1") && !Allowed("8.8.8"), "only private IPv4 ranges");

        var cache = new ReceiverBrowser.Answers(peer);
        var reply = Reply();
        for (int i = 0; i < reply.Length; i++) cache.Add(reply.Take(i).ToArray());
        var loop = (byte[])reply.Clone();
        loop[12] = 0xc0;
        loop[13] = 12;
        cache.Add(loop);
        check(!cache.Devices(local).Any() && !cache.Missing().Any(), "truncated and cyclic mDNS packets ignored atomically");
        cache.Add(Reply(onlyPtr: true));
        check(!cache.Devices(local).Any() && cache.Missing().Count() == 2, "PTR-only mDNS asks for SRV and TXT");
        cache.Add(Reply(includePtr: false));
        var tv = cache.Devices(local).Single();
        cache.Add(reply);
        check(tv.Name == Name && tv.Control == manual.Control && tv.ReceiverID == Id && tv.IsReceiver &&
            cache.Devices(local).Count() == 1 && !cache.Missing().Any(),
            "split, compressed and duplicated DNS-SD records, UTF-8 title and receiver ID");
        cache.Add(Reply(onlyPtr: true, expired: true));
        check(!cache.Devices(local).Any(), "mDNS goodbye removes the receiver");
        var wrongSource = new ReceiverBrowser.Answers(IPAddress.Parse("192.168.1.22"));
        wrongSource.Add(reply);
        check(!wrongSource.Devices(local).Any() && wrongSource.Missing().Count() == 1, "ignore A records that point away from sender");
    }

    // The initial PTR response can omit additional records. Subsequent packets have
    // independent compression offsets and may include the cache-flush bit on SRV/TXT.
    private static byte[] Reply(bool onlyPtr = false, bool includePtr = true, bool expired = false)
    {
        var bytes = new List<byte>();
        void U16(int value) { bytes.Add((byte)(value >> 8)); bytes.Add((byte)value); }
        void Label(string text)
        {
            var encoded = Encoding.UTF8.GetBytes(text);
            bytes.Add((byte)encoded.Length);
            bytes.AddRange(encoded);
        }
        void Record(int type, Action body)
        {
            U16(type); U16(type == 12 ? 1 : 0x8001); U16(0); U16(expired ? 0 : 120);
            int length = bytes.Count;
            U16(0);
            body();
            bytes[length + 1] = (byte)(bytes.Count - length - 2);
        }
        U16(0); U16(0x8400); U16(1); U16(includePtr ? 1 : 0); U16(0); U16(onlyPtr ? 0 : 3);
        Label("_mitvcast"); Label("_tcp");
        int local = bytes.Count;
        Label("local"); bytes.Add(0); U16(12); U16(1);
        int instance = -1, host = -1;
        void Instance()
        {
            if (instance >= 0) { U16(0xc000 | instance); return; }
            instance = bytes.Count;
            Label(Name); U16(0xc00c);
        }
        if (includePtr) { U16(0xc00c); Record(12, Instance); }
        if (onlyPtr) return bytes.ToArray();
        Instance();
        Record(33, () =>
        {
            U16(0); U16(0); U16(18765);
            host = bytes.Count;
            Label("television"); U16(0xc000 | local);
        });
        Instance();
        Record(16, () => Label("receiverID=" + Id));
        U16(0xc000 | host);
        Record(1, () => bytes.AddRange(new byte[] { 192, 168, 1, 20 }));
        return bytes.ToArray();
    }
}
