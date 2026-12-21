namespace BackupBackup.App.Windows;

/// <summary>Puts the log on the Desktop, for the person to pass on if they choose to.</summary>
internal static class ProblemReport
{
    public static string? Save()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"Backup Backup report {DateTime.Now:yyyy-MM-dd HH.mm}.txt");
            var log = File.Exists(AppPaths.LogFile) ? File.ReadAllText(AppPaths.LogFile) : "The log is empty.";
            File.WriteAllText(path, $"Backup Backup {Updater.Version}{Environment.NewLine}{Environment.OSVersion}{Environment.NewLine}{Environment.NewLine}{log}");
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Couldn't save a report", e);
            return null;
        }
    }
}
