using System.IO;
using System.Windows;
using MoneroMining.Mining;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace MoneroMining;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            base.OnStartup(e);

            // Register global crash handlers FIRST
            CrashLogger.RegisterGlobalHandlers();

            // Handle unobserved task exceptions on UI thread
            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
            {
                var ex = args.ExceptionObject as Exception;
                if (ex != null)
                {
                    CrashLogger.LogCrashAuto(ex);
                    MessageBox.Show($"Critical Error: {ex.Message}\n\nCheck crash logs in {CrashLogger.LogFolderPath}",
                        "Application Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };

            // Create and show the main window with error handling
            MainWindow = new MainWindow();
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            CrashLogger.LogCrash("App.OnStartup", ex);
            MessageBox.Show($"Critical Error: {ex.Message}\n\nCheck crash logs in {CrashLogger.LogFolderPath}",
                "Application Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}