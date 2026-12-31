using System.Windows;

namespace MiTVCast;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (PeerUpdater.FinishUpdate(e.Args))
        {
            // The one-shot update helper has no window or network listener.
            Shutdown();
            return;
        }
        StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
        base.OnStartup(e);
    }
}
