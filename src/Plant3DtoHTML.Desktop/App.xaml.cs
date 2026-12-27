using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Plant3DtoHTML.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        string? initialFile = null;
        foreach (string arg in e.Args)
        {
            string candidate = arg.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            if (candidate.StartsWith("--", StringComparison.Ordinal) && !File.Exists(candidate))
                continue;

            initialFile = candidate;
            break;
        }

        var mainWindow = new MainWindow(initialFile);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"An unexpected error occurred:\n\n{e.Exception.Message}",
            "Plant 3D Offline Viewer",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
