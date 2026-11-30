using System.Windows;
using ArmajetLauncher.Services;

namespace ArmajetLauncher;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--check", StringComparison.OrdinalIgnoreCase)))
        {
            int code = 0;
            try
            {
                Task.Run(() => LauncherCore.RunCliCheckAsync(e.Args)).GetAwaiter().GetResult();
            }
            catch
            {
                code = 1;
            }
            Shutdown(code);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }
}
