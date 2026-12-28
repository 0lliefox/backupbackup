namespace BackupBackup.App.Windows;

/// <summary>Where the app keeps its own files. This is outside the install folder, so updates and reinstalls leave it alone.</summary>
internal static class AppPaths
{
    public static string Folder { get; } = Environment.GetEnvironmentVariable("BACKUP_BACKUP_DATA") is { Length: > 0 } custom
        ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Backup Backup");

    public static string Settings => Path.Combine(Folder, "settings.json");

    public static string Alerts => Path.Combine(Folder, "alerts.json");

    /// <summary>What the chosen folders held at the last backup.</summary>
    public static string FileList => Path.Combine(Folder, "last backup.json");

    public static string LogFile => Path.Combine(Folder, "log.txt");

    /// <summary>Present while the app is starting. Finding it already there means the last start failed.</summary>
    public static string Starting => Path.Combine(Folder, "starting");

    public static string RecoveredFiles => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Recovered files");
}
