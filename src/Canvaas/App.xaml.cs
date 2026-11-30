using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace Canvaas;

public partial class App : Application
{
    /// <summary>
    /// Stores file path passed as command-line argument when launched via file association
    /// </summary>
    public static string? StartupFilePath { get; internal set; }

    public App()
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Handle command-line arguments (file paths passed when double-clicking .canvaas files)
        if (e.Args.Length > 0)
        {
            string filePath = e.Args[0];
            if (File.Exists(filePath))
            {
                StartupFilePath = filePath;
            }
        }
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ShowCrashMessage(e.Exception);
        e.Handled = true;
        Shutdown(1);
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            ShowCrashMessage(ex);
    }

    private void ShowCrashMessage(Exception ex)
    {
        string logPath = Path.Combine(Path.GetTempPath(), "canvaas_crash.txt");
        var sb = new StringBuilder();
        sb.AppendLine($"{DateTime.Now:o}");
        sb.AppendLine();
        int depth = 0;
        for (Exception? cur = ex; cur != null; cur = cur.InnerException, depth++)
        {
            sb.AppendLine($"--- Exception level {depth}: {cur.GetType().FullName} ---");
            sb.AppendLine(cur.Message);
            sb.AppendLine(cur.StackTrace);
            sb.AppendLine();
        }
        try
        {
            File.WriteAllText(logPath, sb.ToString(), Encoding.UTF8);
        }
        catch { }
        try
        {
            // Guaranteed-writable diagnostic copy next to the executable.
            string alt = Path.Combine(AppContext.BaseDirectory, "canvaas_crash_full.txt");
            File.WriteAllText(alt, sb.ToString(), Encoding.UTF8);
        }
        catch { }

        MessageBox.Show(
            $"Canvaas ran into a problem and needs to close.\n\n" +
            $"{ex.GetType().Name}: {ex.Message}\n\n" +
            $"A full report was saved to:\n{logPath}\n\n" +
            $"Please copy the contents of that file and send it.",
            "Canvaas — startup error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }
}