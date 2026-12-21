using BackupBackup.App.Windows;
using Velopack;

namespace BackupBackup.App;

internal static class Program
{
    private const string InstanceName = "BackupBackup.Running";
    private const string ShowName = "BackupBackup.Show";

    [STAThread]
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"Stopped by an error: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) => Log.Write("Background error", e.Exception);

        // Handles being run by the installer or updater, which exits here.
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => Computer.StartWithWindows(false))
            .Run();

        using var running = new Mutex(false, InstanceName);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowName);
        if (!TryOwn(running, args.Contains("--updated") ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(500)))
        {
            // Already running: bring that one forward instead of starting a second.
            show.Set();
            return 0;
        }

        try
        {
            Log.Write($"Started version {Updater.Version}");
            Updater.RepairIfLastStartFailed();
            return new App(args.Contains("--background"), show).Run();
        }
        finally
        {
            running.ReleaseMutex();
        }
    }

    private static bool TryOwn(Mutex mutex, TimeSpan wait)
    {
        try
        {
            return mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            // The last run crashed. This one takes over.
            return true;
        }
    }
}
