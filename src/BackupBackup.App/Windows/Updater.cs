using Velopack;
using Velopack.Sources;

namespace BackupBackup.App.Windows;

/// <summary>
/// Keeps the app up to date from GitHub releases. Updates download quietly and are only installed when nothing
/// is happening. No failure here ever gets in the way of a backup.
/// </summary>
internal sealed class Updater
{
    private const string Repository = "https://github.com/0lliefox/backupbackup";
    private readonly UpdateManager _manager = new(Environment.GetEnvironmentVariable("BACKUP_BACKUP_UPDATES") is { Length: > 0 } folder
        ? new SimpleFileSource(new DirectoryInfo(folder))
        : new GithubSource(Repository, null, prerelease: false));

    private readonly SemaphoreSlim _gate = new(1, 1);
    private UpdateInfo? _ready;

    public static string Version { get; } = typeof(Updater).Assembly.GetName().Version!.ToString(3);

    public bool IsReady => _ready is not null;

    public bool IsInstalled => _manager.IsInstalled;

    public string? ReadyVersion => _ready?.TargetFullRelease.Version.ToString();

    /// <summary>Looks for a newer version and downloads it. Returns whether one is ready to install.</summary>
    public async Task<bool> PrepareAsync(CancellationToken cancel = default)
    {
        if (!_manager.IsInstalled)
        {
            return false;
        }

        if (IsReady)
        {
            return true;
        }

        await _gate.WaitAsync(cancel);
        try
        {
            if (await _manager.CheckForUpdatesAsync().WaitAsync(cancel) is { } update)
            {
                await _manager.DownloadUpdatesAsync(update, cancelToken: cancel);
                _ready = update;
                Log.Write($"Update {update.TargetFullRelease.Version} is ready");
            }
        }
        catch (Exception e)
        {
            // Offline, GitHub unavailable, or a damaged download. Tomorrow's check will try again.
            Log.Write($"Couldn't check for updates: {e.Message}");
        }
        finally
        {
            _gate.Release();
        }

        return IsReady;
    }

    /// <summary>Installs a downloaded update and starts the app again. Only returns if there was nothing to install.</summary>
    public void InstallAndRestart(params string[] arguments)
    {
        if (_ready is { } update)
        {
            // Stopping to update isn't a failed start.
            StartedWell();
            _manager.ApplyUpdatesAndRestart(update, arguments);
        }
    }

    /// <summary>
    /// If the last start failed, a newer version may already have the fix. This runs before anything else in the
    /// app is loaded, so a bad release can still be replaced.
    /// </summary>
    public static void RepairIfLastStartFailed()
    {
        try
        {
            var failed = File.Exists(AppPaths.Starting);
            Directory.CreateDirectory(AppPaths.Folder);
            File.WriteAllText(AppPaths.Starting, "");
            if (failed)
            {
                Log.Write("The last start didn't finish, so checking for a newer version first");
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var updater = new Updater();
                if (Task.Run(() => updater.PrepareAsync(limit.Token)).Wait(TimeSpan.FromSeconds(50)))
                {
                    updater.InstallAndRestart();
                }
            }
        }
        catch (Exception e)
        {
            Log.Write("Couldn't check for a repair", e);
        }
    }

    public static void StartedWell()
    {
        try
        {
            File.Delete(AppPaths.Starting);
        }
        catch (IOException)
        {
            // At worst, the next start checks for an update first.
        }
    }
}
