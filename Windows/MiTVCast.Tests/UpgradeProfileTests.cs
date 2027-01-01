using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast.Tests;

internal static class UpgradeProfileTests
{
    public static void Run(string folder, Action<bool, string> check)
    {
        void Reject(Action action, string why)
        {
            try { action(); }
            catch (IOException) { check(true, why); return; }
            throw new Exception(why);
        }

        string root = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        string file = Path.Combine(root, "MiTVCast", "peers.bin");
        string programs = Path.Combine(root, "Programs", "MiTVCast");
        string network = Guid.NewGuid().ToString("N") + ":" + Guid.NewGuid().ToString("N");
        string blocked = new('a', 32), restricted = new('b', 32);
        PeerSettings Existing() => PeerSettings.Read(file, requireExisting: true);
        try
        {
            Reject(() => Existing(), "No first-run fallback during an upgrade");
            using var id = PeerIdentity.Generate();
            using var other = PeerIdentity.Generate();
            var first = PeerSettings.Read(file);
            var concurrent = PeerSettings.Read(file);
            first.Identity = id.Export();
            first.Enabled = false;
            first.Limits[restricted] = new PeerLimit { AllowControl = true, Name = "Mac" };
            first.Limits[blocked] = new PeerLimit { AllowControl = false };
            first.Save(file);
            concurrent.Identity = other.Export();
            Reject(() => concurrent.Save(file), "A simultaneous first launch cannot replace an established identity");
            string expected = UpgradeProfile.Token(first, network);
            string current = Directory.CreateDirectory(Path.Combine(programs, "Current")).FullName;
            string next = Directory.CreateDirectory(Path.Combine(programs, "Next")).FullName;
            Directory.Move(current, Path.Combine(programs, "Previous"));
            Directory.Move(next, current);
            var loaded = Existing();
            using var restored = PeerIdentity.Import(loaded.Identity);
            check(restored.Id == id.Id && !loaded.Enabled && loaded.Limits[restricted].AllowControl &&
                !loaded.Limits[blocked].AllowControl && UpgradeProfile.Token(loaded, network) == expected,
                "Program replacement preserves the ID, disabled state, limits and network binding");
            loaded.Nonces[new string('c', 32)] = 1;
            loaded.Limits = loaded.Limits.Reverse().ToDictionary(p => p.Key, p => p.Value);
            loaded.Limits[restricted].Name = "Renamed";
            loaded.Save(file);
            UpgradeProfile.Verify(expected, UpgradeProfile.Token(Existing(), network));
            check(Existing().Nonces.Count == 1, "Replay counter changes do not invalidate an upgrade");
            void Mismatch(PeerSettings settings, string? saved, string why) =>
                Reject(() => UpgradeProfile.Verify(expected, UpgradeProfile.Token(settings, saved)), why);
            Mismatch(loaded, null, "A revoked grant is never silently reinstated");
            Mismatch(loaded, network.Substring(0, 33) + Guid.NewGuid().ToString("N"), "Reject changed adapter");
            loaded.Enabled = true;
            Mismatch(loaded, network, "Reject changed discovery permission");
            loaded = Existing();
            loaded.Limits[blocked].AllowControl = true;
            Mismatch(loaded, network, "Reject changed device access");
            loaded = Existing();
            loaded.Limits.Remove(restricted);
            Mismatch(loaded, network, "Reject missing access limit");
            loaded = Existing();
            loaded.Identity = concurrent.Identity;
            Mismatch(loaded, network, "Reject a different signing identity");
            check(UpgradeProfile.Token(first, null) == UpgradeProfile.Token(Existing(), null),
                "An installation with no desktop grant remains ungranted");
            File.Delete(file);
            Reject(() => first.Save(file), "A stale running process cannot recreate a deleted profile");
            Reject(() => Existing(), "Missing profile after staging stops the upgrade");
            check(!File.Exists(file), "Upgrade failure does not write a new identity");
            File.WriteAllBytes(file, ProtectedData.Protect(Encoding.UTF8.GetBytes(
                "{\"Enabled\":false,\"Trust\":{}}"), null, DataProtectionScope.CurrentUser));
            Reject(() => Existing(), "Legacy trust data cannot stand in for an existing MC2 identity");
            check(!PeerSettings.Read(file).Enabled, "No accidental enabling of a legacy disabled installation");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
