using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CleanupUtility.Core;

namespace CleanupUtility.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            ActivityLog.Write("Unexpected error: " + ex.Exception);
            // Themed when possible; the stock box is the fallback if the themed one can't be drawn.
            try
            {
                Dialog.Show(MainWindow, ex.Exception.Message, "Reclaimer hit an unexpected error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (Exception)
            {
                MessageBox.Show(ex.Exception.Message, "Reclaimer hit an unexpected error");
            }
            ex.Handled = true;
        };

        // Tools page: the elevated copy that formats a drive or writes an ISO. No window; it reports
        // through a status file next to the job file, and the main window shows the progress.
        if (e.Args.Length == 2 && e.Args[0] == "--drive-job")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var job = e.Args[1];
            Task.Run(() => DriveJobs.Run(job)).ContinueWith(t => Dispatcher.Invoke(() => Shutdown(t.IsCompletedSuccessfully ? t.Result : 1)));
            return;
        }

        if (e.Args.Contains("--auto"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunAutoAsync();
            return;
        }

        var page = e.Args.SkipWhile(a => a != "--page").Skip(1).FirstOrDefault();
        ThemeManager.Apply(Settings.Load().Theme);
        new MainWindow(page).Show();
    }

    /// <summary>Scheduled run: no window. Cleans, then shows a notification you can click to undo.</summary>
    private async Task RunAutoAsync()
    {
        var settings = Settings.Load();
        AutoCleanResult? result = null;
        try
        {
            if (!settings.AutoCleanEnabled || !AutoClean.IsDue(settings))
            {
                Shutdown();
                return;
            }
            result = await Task.Run(() => AutoClean.Run(settings, null, CancellationToken.None));
        }
        catch (Exception ex)
        {
            ActivityLog.Write("Auto Clean failed: " + ex);
        }

        if (result == null || !settings.NotifyAfterAutoClean || result.FreedNow + result.Purged < (1 << 20))
        {
            Shutdown();
            return;
        }

        var icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application,
            Text = AppPaths.AppName,
            Visible = true,
        };
        void OpenSnapshots()
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--page snapshots") { UseShellExecute = true });
            icon.Visible = false;
            icon.Dispose();
            Shutdown();
        }
        icon.BalloonTipClicked += (_, _) => OpenSnapshots();
        icon.Click += (_, _) => OpenSnapshots();
        icon.ShowBalloonTip(10_000, $"Auto Clean freed {Fmt.Size(result.FreedNow + result.Purged)}",
            result.HeldInVault > 0
                ? $"{Fmt.Size(result.HeldInVault)} more is kept in the vault so you can undo. Click to see what was cleaned."
                : "Click to see what was cleaned.",
            System.Windows.Forms.ToolTipIcon.Info);

        // Keep the icon long enough for the notification to be seen and clicked.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            icon.Visible = false;
            icon.Dispose();
            Shutdown();
        };
        timer.Start();
    }
}
