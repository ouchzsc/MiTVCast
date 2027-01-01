using System.Windows;

namespace MiTVCast;

public partial class App : Application
{
    internal static string? ExpectedProfile { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (PeerUpdater.FinishUpdate(e.Args))
        {
            // The one-shot update helper has no window or network listener.
            Shutdown();
            return;
        }
        // Check before showing any UI. A mismatch is a failed launch, not
        // a first run. The parent can still put the previous files back.
        if (e.Args.Length == 3 && e.Args[0] == "--updated" ||
            e.Args.Length == 2 && e.Args[0] == "--setup-peers")
        {
            ExpectedProfile = e.Args[e.Args.Length - 1];
            try { UpgradeProfile.Verify(ExpectedProfile, UpgradeProfile.Capture()); }
            catch { Shutdown(1); return; }
        }
        StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
        base.OnStartup(e);
    }
}
