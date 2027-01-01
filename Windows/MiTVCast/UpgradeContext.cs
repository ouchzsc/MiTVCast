using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace MiTVCast;

internal static class UpgradeContext
{
    private const int QueryLimitedInformation = 0x1000, Synchronize = 0x00100000, WaitTimeout = 258;
    private const int TokenQuery = 0x0008, TokenSessionId = 12, TokenElevation = 20;
    private const int NoPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE

    // Process.SafeHandle can ask for PROCESS_ALL_ACCESS on .NET Framework.
    // Only query process metadata and check that the target is still alive.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int id);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int WaitForSingleObject(SafeProcessHandle process, int milliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref int length, [Out] StringBuilder name);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, int access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        out int value, int length, out int returned);

    internal static bool Matches(Process other)
    {
        try
        {
            if (other.MachineName != ".") return false;
            using var self = Process.GetCurrentProcess();
            using var current = OpenProcess(QueryLimitedInformation, false, self.Id);
            using var target = OpenProcess(QueryLimitedInformation | Synchronize, false, other.Id);
            if (current.IsInvalid || target.IsInvalid || WaitForSingleObject(target, 0) != WaitTimeout) return false;
            return Read(current).Matches(Read(target)) && WaitForSingleObject(target, 0) == WaitTimeout;
        }
        catch (Exception) { return false; } // A missing API or inaccessible token cannot establish continuity.
    }

    private static Identity Read(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token)) return default;
        using (token)
        {
            if (!GetTokenInformation(token, TokenSessionId, out int session, sizeof(int), out int size) ||
                size != sizeof(int) || !GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out size) ||
                size != sizeof(int)) return default;
            using var owner = new WindowsIdentity(token.DangerousGetHandle());
            var family = new StringBuilder(256);
            int length = family.Capacity;
            int result = GetPackageFamilyName(process, ref length, family);
            return new Identity(session, owner.User?.Value, elevated, result, family.ToString(), length);
        }
    }

    internal readonly struct Identity
    {
        private readonly int session, elevated;
        private readonly string? sid, family;

        internal Identity(int session, string? sid, int elevated, int status, string name, int length)
        {
            this.session = session;
            this.sid = sid;
            this.elevated = elevated;
            // Empty identifies an explicitly unpackaged process. Null means unknown.
            family = status == NoPackage ? string.Empty :
                status == 0 && !string.IsNullOrWhiteSpace(name) && length == name.Length + 1 ? name : null;
        }

        internal bool Matches(Identity other) =>
            session >= 0 && session == other.session && elevated == 0 && other.elevated == 0 &&
            !string.IsNullOrEmpty(sid) && sid == other.sid && family != null &&
            string.Equals(family, other.family, StringComparison.OrdinalIgnoreCase);
    }
}
