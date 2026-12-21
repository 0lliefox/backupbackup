namespace BackupBackup.App;

internal static class Background
{
    /// <summary>
    /// Lets work carry on without waiting for it. Unlike discarding the task, an error still reaches
    /// the app's error handler, so it's shown and reported rather than lost.
    /// </summary>
    public static async void Forget(this Task task) => await task;
}
