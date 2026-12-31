using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using TurboCache.Core;

namespace TurboCache;

public partial class App : System.Windows.Application
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(-1); // Attach to parent terminal if launched from CLI
            int code = SelfTestRunner.Run();
            Environment.Exit(code);
            return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            LogCrash(ex.Exception);
            System.Windows.MessageBox.Show(ex.Exception.ToString(), "TurboCache Error", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
            Shutdown(1);
        };

        try
        {
            base.OnStartup(e);
            var main = new MainWindow();
            MainWindow = main;
            main.Show();
        }
        catch (Exception ex)
        {
            LogCrash(ex);
            throw;
        }
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            string logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TurboCache", "crash.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.WriteAllText(logPath, $"{DateTime.Now:O}\n{ex}\n");
        }
        catch { }
    }
}
