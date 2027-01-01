using Identity = MiTVCast.UpgradeContext.Identity;

namespace MiTVCast.Tests;

internal static class UpgradeContextTests
{
    public static void Run(Action<bool, string> check)
    {
        static Identity Context(int session = 2, string? sid = "S-1-5-21-1", int elevated = 0,
            int status = 15700, string name = "", int? length = null) =>
            new(session, sid, elevated, status, name, length ?? name.Length + 1);

        var plain = Context();
        var packaged = Context(status: 0, name: "Example_abc123");
        check(plain.Matches(Context()) && packaged.Matches(Context(status: 0, name: "Example_abc123")),
            "Upgrade accepts matching users, sessions and known package states");
        check(!plain.Matches(packaged) && !packaged.Matches(plain) &&
            !packaged.Matches(Context(status: 0, name: "Other_abc123")),
            "Upgrade rejects different package families or packaged and unpackaged contexts");
        check(!plain.Matches(Context(session: 1)) && !plain.Matches(Context(sid: "S-1-5-21-2")) &&
            !Context(sid: null).Matches(Context(sid: null)) && !default(Identity).Matches(default),
            "Upgrade requires a known SID and the same Windows session");
        check(!plain.Matches(Context(elevated: 1)) && !Context(elevated: 1).Matches(plain) &&
            !Context(elevated: 1).Matches(Context(elevated: 1)), "Neither upgrade process may be elevated");
        foreach (var invalid in new[] { Context(status: 5), Context(status: 122),
            Context(status: 0), Context(status: 0, name: "Example_abc123", length: 1) })
            check(!invalid.Matches(invalid) && !invalid.Matches(plain) && !packaged.Matches(invalid),
                "Package query errors and incomplete results never establish a match");
    }
}
