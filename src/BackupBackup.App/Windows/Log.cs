namespace BackupBackup.App.Windows;

/// <summary>A plain text log kept on this PC for working out what went wrong. It is never sent anywhere.</summary>
internal static class Log
{
    private const long LargestLog = 2 * 1024 * 1024;
    private static readonly Lock Gate = new();

    public static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.Folder);
                if (File.Exists(AppPaths.LogFile) && new FileInfo(AppPaths.LogFile).Length > LargestLog)
                {
                    File.Move(AppPaths.LogFile, AppPaths.LogFile + ".old", overwrite: true);
                }

                File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Nowhere left to report this.
        }
    }

    public static void Write(string what, Exception e) => Write($"{what}: {e}");
}
