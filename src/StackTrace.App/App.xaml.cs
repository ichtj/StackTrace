using System.Windows;

namespace StackTrace.Desktop;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);
        if (MainWindow is null) MainWindow = new MainWindow();
        if (!MainWindow.IsVisible) MainWindow.Show();
    }
}
